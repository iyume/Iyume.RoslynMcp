using System.Reflection;
using Microsoft.Build.Locator;
using ModelContextProtocol.Server;
using Iyume.RoslynMcp.Tools;
using Iyume.RoslynMcp.Workspace;

// MSBuildLocator MUST run before any method referencing Microsoft.CodeAnalysis is JIT-compiled.
if (!MSBuildLocator.IsRegistered)
{
    MSBuildLocator.RegisterDefaults();
}

await DaemonBootstrap.RunAsync(args);

/// <summary>
/// Isolated entry helper so Roslyn assemblies are only loaded after <see cref="MSBuildLocator"/> registration.
/// </summary>
internal static class DaemonBootstrap
{
    private static readonly string ServerVersion =
        typeof(DaemonBootstrap).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            .Split('+')[0]
        ?? "0.1.0";

    public static async Task RunAsync(string[] args)
    {
        var options = ParseOptions(args);

        if (options.ShowHelp)
        {
            PrintUsage();
            return;
        }

        if (string.Equals(options.Transport, "stdio", StringComparison.OrdinalIgnoreCase))
        {
            await RunStdioAsync(options);
        }
        else
        {
            await RunHttpDaemonAsync(options);
        }
    }

    private static async Task RunHttpDaemonAsync(DaemonOptions options)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls($"http://{options.Host}:{options.Port}");
        builder.Logging.ClearProviders();
        builder.Logging.AddSimpleConsole(c =>
        {
            c.SingleLine = true;
            c.TimestampFormat = "HH:mm:ss ";
        });

        builder.Services.AddSingleton(new WorkspaceOptions(LoadMetadataForReferencedProjects: options.MetadataProjectRefs));
        builder.Services.AddSingleton<ProjectWorkspaceManager>();
        builder.Services.AddSingleton<SymbolQueryService>();
        builder.Services
            .AddMcpServer(o =>
            {
                o.ServerInfo = new() { Name = "Iyume.RoslynMcp", Version = ServerVersion };
            })
            .WithHttpTransport()
            .WithTools<RoslynSemanticTools>();

        var app = builder.Build();

        app.MapGet("/health", (ProjectWorkspaceManager manager) => Results.Ok(new
        {
            status = "ok",
            loadedProjects = manager.GetStatus().Count
        }));

        app.MapMcp("/mcp");

        PreloadProjectsInBackground(app.Services, options.PreloadProjects, app.Lifetime.ApplicationStopping);

        app.Logger.LogInformation("Iyume.RoslynMcp listening on http://{Host}:{Port}/mcp", options.Host, options.Port);
        await app.RunAsync();
    }

    private static async Task RunStdioAsync(DaemonOptions options)
    {
        var builder = Host.CreateApplicationBuilder();
        // Stdio transport owns stdout; route all logs strictly to stderr.
        builder.Logging.ClearProviders();
        builder.Logging.AddConsole(o => o.LogToStandardErrorThreshold = LogLevel.Trace);

        builder.Services.AddSingleton(new WorkspaceOptions(LoadMetadataForReferencedProjects: options.MetadataProjectRefs));
        builder.Services.AddSingleton<ProjectWorkspaceManager>();
        builder.Services.AddSingleton<SymbolQueryService>();
        builder.Services
            .AddMcpServer(o =>
            {
                o.ServerInfo = new() { Name = "Iyume.RoslynMcp", Version = ServerVersion };
            })
            .WithStdioServerTransport()
            .WithTools<RoslynSemanticTools>();

        var host = builder.Build();
        PreloadProjectsInBackground(host.Services, options.PreloadProjects, CancellationToken.None);
        await host.RunAsync();
    }

    private static void PreloadProjectsInBackground(IServiceProvider services, List<string> projects, CancellationToken ct)
    {
        if (projects.Count == 0)
        {
            return;
        }

        var manager = services.GetRequiredService<ProjectWorkspaceManager>();
        var logger = services.GetRequiredService<ILoggerFactory>().CreateLogger("Preload");

        _ = Task.Run(async () =>
        {
            foreach (var projectPath in projects)
            {
                try
                {
                    await manager.GetProjectAsync(projectPath, ct).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "Failed to preload project {ProjectPath}", projectPath);
                }
            }
        }, ct);
    }

    private static DaemonOptions ParseOptions(string[] args)
    {
        var options = new DaemonOptions();
        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--help" or "-h":
                    options.ShowHelp = true;
                    break;
                case "--transport" when i + 1 < args.Length:
                    options.Transport = args[++i];
                    break;
                case "--host" when i + 1 < args.Length:
                    options.Host = args[++i];
                    break;
                case "--port" when i + 1 < args.Length && int.TryParse(args[i + 1], out var port):
                    options.Port = port;
                    i++;
                    break;
                case "--preload" when i + 1 < args.Length:
                    options.PreloadProjects.Add(args[++i]);
                    break;
                case "--metadata-project-refs":
                    options.MetadataProjectRefs = true;
                    break;
            }
        }

        return options;
    }

    private static void PrintUsage()
    {
        Console.WriteLine("""
            roslyn-mcpd - Project-level persistent Roslyn semantic daemon (MCP)

            Usage:
              roslyn-mcpd [options]

            Options:
              --transport <http|stdio>   Transport mode (default: http)
              --host <address>           Bind address for HTTP mode (default: 127.0.0.1)
              --port <port>              Port for HTTP mode (default: 5188)
              --preload <path>           Optional .csproj path to warm up on startup (repeatable)
              --metadata-project-refs    Enable MSBuildWorkspace.LoadMetadataForReferencedProjects (saves RAM, but can be much slower if referenced projects are not pre-built)
              -h, --help                 Show this help
            """);
    }

    private sealed class DaemonOptions
    {
        public string Transport { get; set; } = "http";
        public string Host { get; set; } = "127.0.0.1";
        public int Port { get; set; } = 5188;
        public List<string> PreloadProjects { get; } = [];
        public bool MetadataProjectRefs { get; set; }
        public bool ShowHelp { get; set; }
    }
}
