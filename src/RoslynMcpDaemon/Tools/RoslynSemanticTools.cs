using System.ComponentModel;
using System.Text;
using ModelContextProtocol.Server;
using RoslynMcpDaemon.Workspace;

namespace RoslynMcpDaemon.Tools;

/// <summary>
/// MCP tool surface exposing Roslyn semantic intelligence backed by the persistent project daemon.
/// </summary>
[McpServerToolType]
public sealed class RoslynSemanticTools
{
    private readonly SymbolQueryService _queryService;
    private readonly ProjectWorkspaceManager _workspaceManager;

    public RoslynSemanticTools(SymbolQueryService queryService, ProjectWorkspaceManager workspaceManager)
    {
        _queryService = queryService;
        _workspaceManager = workspaceManager;
    }

    [McpServerTool(Name = "search_symbols"), Description(
        "Search C# types, methods, extension methods, or properties across source code and referenced NuGet packages. " +
        "Returns exact namespace, assembly name, declaration signature, location, and XML doc summary.")]
    public Task<string> SearchSymbolsAsync(
        [Description("Symbol name or substring to search for (case-insensitive).")] string query,
        [Description("Path to a .csproj file, a .cs file inside the project, or a project directory.")] string projectPath,
        [Description("Include symbols from referenced NuGet packages and framework assemblies (default: true).")] bool includeMetadata = true,
        [Description("Filter by symbol kind: all, type, method, extension, or property (default: all).")] string kind = "all",
        [Description("Maximum number of results to return (1-100, default: 30).")] int maxResults = 30,
        CancellationToken ct = default) =>
        _queryService.SearchSymbolsAsync(query, projectPath, includeMetadata, kind, maxResults, ct);

    [McpServerTool(Name = "resolve_using"), Description(
        "Resolve candidate 'using Namespace;' directives for an unresolved C# type, attribute (with or without 'Attribute' suffix), or extension method.")]
    public Task<string> ResolveUsingAsync(
        [Description("Unresolved symbol name (e.g. 'JsonConvert', 'HttpGet', 'Authorize').")] string symbolName,
        [Description("Path to a .csproj file, a .cs file inside the project, or a project directory.")] string projectPath,
        CancellationToken ct = default) =>
        _queryService.ResolveUsingAsync(symbolName, projectPath, ct);

    [McpServerTool(Name = "find_extension_methods"), Description(
        "Find all accessible C# extension methods applicable to a target type (including base types and interfaces), " +
        "grouped by the 'using' namespace required to call them. Filters out noisy 'this object' / unconstrained 'this T' extensions by default.")]
    public Task<string> FindExtensionMethodsAsync(
        [Description("Target receiver type name (e.g. 'IServiceCollection', 'HttpClient', 'string', or full name).")] string targetType,
        [Description("Path to a .csproj file, a .cs file inside the project, or a project directory.")] string projectPath,
        [Description("Optional substring filter on extension method name.")] string? nameFilter = null,
        [Description("Maximum number of extension methods to return (1-120, default: 40).")] int maxResults = 40,
        [Description("Include universal 'this object' and unconstrained 'this T' extensions (default: false).")] bool includeUniversalExtensions = false,
        CancellationToken ct = default) =>
        _queryService.FindExtensionMethodsAsync(targetType, projectPath, nameFilter, maxResults, includeUniversalExtensions, ct);

    [McpServerTool(Name = "get_type_members"), Description(
        "Inspect all accessible constructors, properties, and methods of a C# type—including types defined in external or private NuGet packages.")]
    public Task<string> GetTypeMembersAsync(
        [Description("Type short name or full metadata name.")] string typeName,
        [Description("Path to a .csproj file, a .cs file inside the project, or a project directory.")] string projectPath,
        [Description("Include inherited members from base classes (default: false).")] bool includeInherited = false,
        [Description("Optional substring filter on member name.")] string? memberFilter = null,
        CancellationToken ct = default) =>
        _queryService.GetTypeMembersAsync(typeName, projectPath, includeInherited, memberFilter, ct);

    [McpServerTool(Name = "get_diagnostics"), Description(
        "Get Roslyn compiler diagnostics (CS0246 missing using, CS1061 missing member, type mismatches, etc.) for a C# file in milliseconds without running a full dotnet build.")]
    public Task<string> GetDiagnosticsAsync(
        [Description("Absolute path to the .cs file to diagnose.")] string filePath,
        [Description("Optional .csproj path. When omitted, automatically resolves the nearest .csproj upward from filePath.")] string? projectPath = null,
        [Description("Include compiler warnings in addition to errors (default: false).")] bool includeWarnings = false,
        CancellationToken ct = default) =>
        _queryService.GetDiagnosticsAsync(filePath, projectPath, includeWarnings, ct);

    [McpServerTool(Name = "workspace_status"), Description(
        "Show all projects currently loaded and kept warm in the Roslyn daemon, including load times, reference counts, and process memory usage.")]
    public string GetWorkspaceStatus()
    {
        var statuses = _workspaceManager.GetStatus();
        var memoryMb = System.Diagnostics.Process.GetCurrentProcess().WorkingSet64 / (1024.0 * 1024.0);
        var sb = new StringBuilder();
        sb.AppendLine($"Roslyn MCP Daemon | Process Memory: {memoryMb:F1} MB | Loaded Projects: {statuses.Count}");

        foreach (var s in statuses)
        {
            sb.AppendLine(
                $"- {s.ProjectName} ({s.ProjectPath}) | load={s.LastLoadDurationMs}ms | index={s.IndexedTypeCount} types ({s.IndexBuildDurationMs}ms) | docs={s.DocumentCount} | metaRefs={s.MetadataReferenceCount} | projRefs={s.ProjectReferenceCount} | pendingUpdates={s.PendingSourceUpdates} | reloadNeeded={s.RequiresFullReload}");
        }

        return sb.ToString();
    }

    [McpServerTool(Name = "reload_project"), Description(
        "Force reload of a specific project (or all loaded projects when projectPath is omitted). Use after git branch switches or NuGet package changes.")]
    public async Task<string> ReloadProjectAsync(
        [Description("Optional .csproj or .cs path. Omit to reload all currently loaded projects.")] string? projectPath = null,
        CancellationToken ct = default)
    {
        var reloaded = await _workspaceManager.ReloadAsync(projectPath, ct).ConfigureAwait(false);
        return reloaded.Count == 0
            ? "No projects are currently loaded."
            : $"Reloaded {reloaded.Count} project(s):\n" + string.Join("\n", reloaded.Select(p => $"- {p}"));
    }
}
