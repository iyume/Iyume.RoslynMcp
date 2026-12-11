using System.Collections.Concurrent;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.MSBuild;
using Microsoft.CodeAnalysis.Text;

namespace Iyume.RoslynMcp.Workspace;

public sealed record WorkspaceOptions(bool LoadMetadataForReferencedProjects = false);

/// <summary>
/// Manages lazily loaded Roslyn <see cref="MSBuildWorkspace"/> instances keyed by normalized .csproj path.
/// Keeps compilations warm across MCP sessions and applies incremental text updates on file changes.
/// </summary>
public sealed class ProjectWorkspaceManager : IDisposable
{
    private readonly ConcurrentDictionary<string, ProjectSlot> _projects = new(StringComparer.OrdinalIgnoreCase);
    private readonly WorkspaceOptions _options;
    private readonly ILogger<ProjectWorkspaceManager> _logger;
    private bool _disposed;

    public ProjectWorkspaceManager(ILogger<ProjectWorkspaceManager> logger, WorkspaceOptions? options = null)
    {
        _logger = logger;
        _options = options ?? new WorkspaceOptions();
    }

    /// <summary>
    /// Resolves a .csproj path from either a direct .csproj path, a .cs file path, or a directory
    /// by walking upward to the nearest directory containing a .csproj file.
    /// </summary>
    public static string ResolveProjectPath(string pathOrFile)
    {
        if (string.IsNullOrWhiteSpace(pathOrFile))
        {
            throw new ArgumentException("Project or file path must not be empty.", nameof(pathOrFile));
        }

        var fullPath = Path.GetFullPath(pathOrFile);
        if (File.Exists(fullPath) && fullPath.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
        {
            return fullPath;
        }

        var dir = File.Exists(fullPath) ? Path.GetDirectoryName(fullPath) : fullPath;
        while (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
        {
            var candidates = Directory.GetFiles(dir, "*.csproj", SearchOption.TopDirectoryOnly);
            if (candidates.Length == 1)
            {
                return candidates[0];
            }

            if (candidates.Length > 1)
            {
                throw new InvalidOperationException(
                    $"Multiple .csproj files found in '{dir}': {string.Join(", ", candidates.Select(Path.GetFileName))}. Please specify the exact .csproj path.");
            }

            dir = Directory.GetParent(dir)?.FullName;
        }

        throw new FileNotFoundException($"Could not locate a .csproj file from '{pathOrFile}'.");
    }

    /// <summary>
    /// Returns the cached Roslyn <see cref="Project"/> and <see cref="Compilation"/> for the given project or source file,
    /// loading it lazily on first access and applying any pending file updates.
    /// </summary>
    public async Task<LoadedProjectSnapshot> GetProjectAsync(string projectOrFilePath, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        var csprojPath = ResolveProjectPath(projectOrFilePath);
        var slot = _projects.GetOrAdd(csprojPath, path => new ProjectSlot(path, _options, _logger));
        return await slot.GetOrLoadAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Forces a full reload of a specific project (or all loaded projects when <paramref name="projectOrFilePath"/> is null).
    /// Useful after branch switches or NuGet package updates.
    /// </summary>
    public async Task<IReadOnlyList<string>> ReloadAsync(string? projectOrFilePath = null, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (!string.IsNullOrWhiteSpace(projectOrFilePath))
        {
            var csprojPath = ResolveProjectPath(projectOrFilePath);
            if (_projects.TryGetValue(csprojPath, out var slot))
            {
                await slot.ReloadAsync(cancellationToken).ConfigureAwait(false);
                return [csprojPath];
            }

            // Not loaded yet: load it now.
            await GetProjectAsync(csprojPath, cancellationToken).ConfigureAwait(false);
            return [csprojPath];
        }

        var reloaded = new List<string>();
        foreach (var (path, slot) in _projects)
        {
            await slot.ReloadAsync(cancellationToken).ConfigureAwait(false);
            reloaded.Add(path);
        }

        return reloaded;
    }

    /// <summary>
    /// Returns diagnostic status information for all projects currently held in memory.
    /// </summary>
    public IReadOnlyList<ProjectStatusInfo> GetStatus() =>
        _projects.Values.Select(s => s.GetStatus()).OrderBy(s => s.ProjectPath, StringComparer.OrdinalIgnoreCase).ToList();

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        foreach (var slot in _projects.Values)
        {
            slot.Dispose();
        }

        _projects.Clear();
    }

    private sealed class ProjectSlot : IDisposable
    {
        private readonly string _csprojPath;
        private readonly WorkspaceOptions _options;
        private readonly ILogger _logger;
        private readonly SemaphoreSlim _gate = new(1, 1);
        private readonly ConcurrentDictionary<string, byte> _dirtySourceFiles = new(StringComparer.OrdinalIgnoreCase);

        private MSBuildWorkspace? _workspace;
        private ProjectId? _rootProjectId;
        private Compilation? _cachedCompilation;
        private SymbolIndex? _cachedIndex;
        private FileSystemWatcher? _watcher;
        private volatile bool _requiresFullReload;
        private DateTimeOffset? _loadedAt;
        private TimeSpan _lastLoadDuration;
        private int _workspaceDiagnosticCount;

        public ProjectSlot(string csprojPath, WorkspaceOptions options, ILogger logger)
        {
            _csprojPath = csprojPath;
            _options = options;
            _logger = logger;
        }

        public async Task<LoadedProjectSnapshot> GetOrLoadAsync(CancellationToken ct)
        {
            await _gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (_workspace is null || _rootProjectId is null || _requiresFullReload)
                {
                    await LoadInternalAsync(ct).ConfigureAwait(false);
                }
                else if (!_dirtySourceFiles.IsEmpty)
                {
                    await ApplyDirtyFilesInternalAsync(ct).ConfigureAwait(false);
                }

                var project = _workspace!.CurrentSolution.GetProject(_rootProjectId!)
                    ?? throw new InvalidOperationException($"Project '{_csprojPath}' disappeared from workspace.");

                if (_cachedCompilation is null)
                {
                    _cachedCompilation = await project.GetCompilationAsync(ct).ConfigureAwait(false)
                        ?? throw new InvalidOperationException($"Failed to build compilation for '{_csprojPath}'.");
                    _cachedIndex = null;
                }

                _cachedIndex ??= SymbolIndex.Build(_cachedCompilation, ct);

                return new LoadedProjectSnapshot(_csprojPath, project, _cachedCompilation, _cachedIndex);
            }
            finally
            {
                _gate.Release();
            }
        }

        public async Task ReloadAsync(CancellationToken ct)
        {
            await _gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                await LoadInternalAsync(ct).ConfigureAwait(false);
            }
            finally
            {
                _gate.Release();
            }
        }

        public ProjectStatusInfo GetStatus()
        {
            var project = _workspace is not null && _rootProjectId is not null
                ? _workspace.CurrentSolution.GetProject(_rootProjectId)
                : null;

            return new ProjectStatusInfo(
                ProjectPath: _csprojPath,
                ProjectName: project?.Name ?? Path.GetFileNameWithoutExtension(_csprojPath),
                IsLoaded: project is not null,
                LoadedAt: _loadedAt,
                LastLoadDurationMs: (long)_lastLoadDuration.TotalMilliseconds,
                DocumentCount: project?.DocumentIds.Count ?? 0,
                MetadataReferenceCount: project?.MetadataReferences.Count ?? 0,
                ProjectReferenceCount: project?.ProjectReferences.Count() ?? 0,
                IndexedTypeCount: _cachedIndex?.AllTypes.Count ?? 0,
                IndexBuildDurationMs: _cachedIndex?.BuildDurationMs ?? 0,
                PendingSourceUpdates: _dirtySourceFiles.Count,
                RequiresFullReload: _requiresFullReload,
                WorkspaceDiagnostics: _workspaceDiagnosticCount);
        }

        private async Task LoadInternalAsync(CancellationToken ct)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            _logger.LogInformation("Loading Roslyn project: {ProjectPath} (metadataRefsForProjRefs={FastMode})", _csprojPath, _options.LoadMetadataForReferencedProjects);

            DisposeWorkspace();
            _dirtySourceFiles.Clear();
            _requiresFullReload = false;
            _workspaceDiagnosticCount = 0;

            var properties = new Dictionary<string, string>
            {
                // Avoid triggering implicit NuGet restores during design-time evaluation.
                ["DesignTimeBuild"] = "true",
                ["SkipCompilerExecution"] = "true",
                ["ProvideCommandLineArgs"] = "true"
            };

            var workspace = MSBuildWorkspace.Create(properties);
            workspace.LoadMetadataForReferencedProjects = _options.LoadMetadataForReferencedProjects;
            workspace.RegisterWorkspaceFailedHandler(args =>
            {
                Interlocked.Increment(ref _workspaceDiagnosticCount);
                if (args.Diagnostic.Kind == WorkspaceDiagnosticKind.Failure)
                {
                    _logger.LogWarning("Workspace diagnostic ({Project}): {Message}", _csprojPath, args.Diagnostic.Message);
                }
            });

            var project = await workspace.OpenProjectAsync(_csprojPath, cancellationToken: ct).ConfigureAwait(false);
            var compilation = await project.GetCompilationAsync(ct).ConfigureAwait(false);

            _workspace = workspace;
            _rootProjectId = project.Id;
            _cachedCompilation = compilation;
            _loadedAt = DateTimeOffset.UtcNow;
            sw.Stop();
            _lastLoadDuration = sw.Elapsed;

            EnsureWatcher();
            _logger.LogInformation(
                "Loaded {ProjectName} in {ElapsedMs}ms ({Docs} docs, {MetaRefs} metadata refs, {ProjRefs} project refs)",
                project.Name,
                sw.ElapsedMilliseconds,
                project.DocumentIds.Count,
                project.MetadataReferences.Count,
                project.ProjectReferences.Count());
        }

        private async Task ApplyDirtyFilesInternalAsync(CancellationToken ct)
        {
            if (_workspace is null || _rootProjectId is null)
            {
                return;
            }

            var solution = _workspace.CurrentSolution;
            var changed = false;

            foreach (var filePath in _dirtySourceFiles.Keys.ToList())
            {
                _dirtySourceFiles.TryRemove(filePath, out _);

                var docIds = solution.GetDocumentIdsWithFilePath(filePath);
                if (docIds.IsDefaultOrEmpty)
                {
                    // Newly created .cs file: require a reload so MSBuild globs pick it up cleanly.
                    if (File.Exists(filePath))
                    {
                        _requiresFullReload = true;
                        await LoadInternalAsync(ct).ConfigureAwait(false);
                        return;
                    }

                    continue;
                }

                if (!File.Exists(filePath))
                {
                    foreach (var docId in docIds)
                    {
                        solution = solution.RemoveDocument(docId);
                        changed = true;
                    }

                    continue;
                }

                var content = await File.ReadAllTextAsync(filePath, ct).ConfigureAwait(false);
                var sourceText = SourceText.From(content);
                foreach (var docId in docIds)
                {
                    solution = solution.WithDocumentText(docId, sourceText);
                    changed = true;
                }
            }

            if (changed)
            {
                _workspace.TryApplyChanges(solution);
                _cachedCompilation = null;
                _cachedIndex = null;
            }
        }

        private void EnsureWatcher()
        {
            if (_watcher is not null)
            {
                return;
            }

            var projectDir = Path.GetDirectoryName(_csprojPath);
            if (string.IsNullOrEmpty(projectDir) || !Directory.Exists(projectDir))
            {
                return;
            }

            var watcher = new FileSystemWatcher(projectDir)
            {
                IncludeSubdirectories = true,
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.CreationTime
            };

            watcher.Changed += OnFileEvent;
            watcher.Created += OnFileEvent;
            watcher.Deleted += OnFileEvent;
            watcher.Renamed += OnRenamedEvent;
            watcher.EnableRaisingEvents = true;
            _watcher = watcher;
        }

        private void OnFileEvent(object sender, FileSystemEventArgs e) => HandlePathChange(e.FullPath);

        private void OnRenamedEvent(object sender, RenamedEventArgs e)
        {
            HandlePathChange(e.OldFullPath);
            HandlePathChange(e.FullPath);
        }

        private void HandlePathChange(string fullPath)
        {
            if (IsIgnoredPath(fullPath))
            {
                return;
            }

            if (fullPath.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
            {
                _dirtySourceFiles[fullPath] = 0;
            }
            else if (fullPath.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)
                || fullPath.EndsWith("project.assets.json", StringComparison.OrdinalIgnoreCase))
            {
                _requiresFullReload = true;
            }
        }

        private static bool IsIgnoredPath(string path)
        {
            // Keep obj/project.assets.json observable, ignore transient build artifacts.
            if (path.EndsWith("project.assets.json", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            return path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase)
                || path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase)
                || path.Contains($"{Path.DirectorySeparatorChar}.git{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase);
        }

        private void DisposeWorkspace()
        {
            _cachedCompilation = null;
            _cachedIndex = null;
            _rootProjectId = null;
            _workspace?.Dispose();
            _workspace = null;
        }

        public void Dispose()
        {
            _watcher?.Dispose();
            _watcher = null;
            DisposeWorkspace();
            _gate.Dispose();
        }
    }
}

public sealed record LoadedProjectSnapshot(
    string ProjectPath,
    Project Project,
    Compilation Compilation,
    SymbolIndex Index);

public sealed record ProjectStatusInfo(
    string ProjectPath,
    string ProjectName,
    bool IsLoaded,
    DateTimeOffset? LoadedAt,
    long LastLoadDurationMs,
    int DocumentCount,
    int MetadataReferenceCount,
    int ProjectReferenceCount,
    int IndexedTypeCount,
    long IndexBuildDurationMs,
    int PendingSourceUpdates,
    bool RequiresFullReload,
    int WorkspaceDiagnostics);
