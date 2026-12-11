# roslyn-mcp-daemon

A **project-level persistent Roslyn semantic daemon & MCP server** built for AI coding agents working on medium-to-large C# / .NET repositories.

> **Why another C# semantic tool?**
> Text search (`grep` / `ripgrep`) cannot see inside NuGet packages, resolve C# extension methods, or tell an agent which `using` directive is missing. Meanwhile, session-scoped LSP servers pay a 15–70s cold-start penalty on every new chat session or subagent in large monorepos.
>
> `roslyn-mcp-daemon` runs **once** as a lightweight background daemon, loads `.csproj` workspaces **lazily on demand**, keeps compilations warm across all agent sessions, and exposes AI-native Roslyn queries over **Streamable HTTP MCP** (or Stdio).

---

## Key Features

- **Project-Level Persistent Daemon** — Start once, share across multiple OpenCode / Claude Code / Cursor sessions and subagents with **~5ms warm queries** and zero repeated cold starts.
- **Lazy `.csproj`-Granular Loading** — Never blocks for 70s loading a 200-project `.sln` up front. Pass any `.cs` file path and it automatically resolves the nearest `.csproj`.
- **NuGet & Private Package Visibility (`includeMetadata: true`)** — Searches compiled `MetadataReferences` alongside source code, returning exact namespaces, owning assembly names, method signatures, and XML documentation comments.
- **C# Extension Method Discovery** — Dedicated `find_extension_methods` tool using Roslyn's `MightContainExtensionMethods` + `ReduceExtensionMethod`, grouped by required `using` namespace.
- **Incremental File Sync** — Watches `.cs` edits via `FileSystemWatcher` and applies in-memory `Document.WithText(...)` updates without triggering `dotnet restore` or full reloads.
- **Dual Transport** — Streamable HTTP (`/mcp`, recommended for shared daemon mode) and Stdio (`--transport stdio`).

---

## MCP Tools

| Tool | Purpose | Solves |
|---|---|---|
| `search_symbols` | Search types, methods, extension methods, or properties across source & NuGet DLLs | *"Where does `FooHelper` / `XxxAttribute` live? Which namespace & package?"* |
| `resolve_using` | Return exact `using Namespace;` candidates (handles `Attribute` suffix automatically) | *"I got `CS0246`, what `using` do I add?"* |
| `find_extension_methods` | List all applicable extension methods for a receiver type, grouped by `using` | *"What extension methods exist on `IServiceCollection` / `HttpClient`?"* |
| `get_type_members` | Inspect constructors, properties, and methods of any source or NuGet type | *"What methods & parameters does this internal NuGet class expose?"* |
| `get_diagnostics` | Fast Roslyn semantic diagnostics for a single `.cs` file | *"Did my edit introduce `CS0246` / `CS1061`?"* without running full `dotnet build` |
| `workspace_status` | Show loaded projects, load durations, reference counts, and memory usage | Observability & debugging |
| `reload_project` | Force reload a project (or all projects) | Clean recovery after `git checkout` or NuGet updates |

---

## Quick Start

### Prerequisites

- [.NET 10 SDK](https://dotnet.microsoft.com/download) (can analyze projects targeting older TFMs such as `net8.0`, `net9.0`, `net461`, etc.)
- Target projects must already be restored (`dotnet restore`). This daemon intentionally avoids running implicit NuGet restores.

### 1. Install as a `.NET` Global Tool (Recommended)

Once published to NuGet.org:

```bash
dotnet tool install -g roslyn-mcp-daemon
roslyn-mcp-daemon --port 5188
```

Or run directly without installing (.NET 10+):

```bash
dotnet dnx roslyn-mcp-daemon --yes -- --port 5188
```

### 2. Build & Run from Source

```bash
dotnet build -c Release src/RoslynMcpDaemon/RoslynMcpDaemon.csproj
dotnet run -c Release --project src/RoslynMcpDaemon -- --transport http --port 5188
```

To pack and publish your own NuGet tool package:

```bash
dotnet pack -c Release src/RoslynMcpDaemon/RoslynMcpDaemon.csproj -o ./nupkg
dotnet nuget push ./nupkg/roslyn-mcp-daemon.*.nupkg --api-key <YOUR_NUGET_API_KEY> --source https://api.nuget.org/v3/index.json
```

Optionally pre-warm one or more frequently edited projects on startup:

```bash
dotnet run --project src/RoslynMcpDaemon -- --port 5188 \
  --preload /path/to/MyApp.Api.csproj \
  --preload /path/to/MyApp.Domain.csproj
```

Verify health:

```bash
curl http://127.0.0.1:5188/health
```

### 3. Connect Your Coding Agent

#### OpenCode (`~/.config/opencode/opencode.jsonc`)

```jsonc
{
  "$schema": "https://opencode.ai/config.json",
  "mcp": {
    "servers": {
      "roslyn": {
        "type": "remote",
        "url": "http://127.0.0.1:5188/mcp",
        "oauth": false
      }
    }
  }
}
```

#### Claude Code / Cursor / Any Stdio MCP Client

If your client prefers Stdio (currently session-scoped; a planned thin stdio-to-daemon proxy mode will auto-start and reuse the shared background HTTP daemon):

```json
{
  "mcpServers": {
    "roslyn": {
      "command": "dotnet",
      "args": [
        "run",
        "--project",
        "/path/to/roslyn-mcp-daemon/src/RoslynMcpDaemon/RoslynMcpDaemon.csproj",
        "--",
        "--transport",
        "stdio"
      ]
    }
  }
}
```

---

## Architecture & Tooling Trade-offs

We evaluated `grep`/text search, `csharp-ls`, Microsoft's `roslyn-language-server` (`dotnet dnx`), session-scoped LSP integrations, reflection-only metadata scanners, and a native Roslyn MCP daemon on a real 220-project enterprise `.NET` monorepo.

See **[docs/ARCHITECTURE_AND_TRADEOFFS.md](docs/ARCHITECTURE_AND_TRADEOFFS.md)** for the full benchmark numbers, design rationale, and Architecture Decision Records (ADRs).

---

## Roadmap

- [ ] **Thin Stdio-to-Daemon Proxy (Planned)** — Expose standard stdio to MCP clients while automatically launching and reusing a single shared background HTTP daemon across sessions/subagents, with idle auto-shutdown (similar in process model to `roslyn-language-server --daemon-mode`)
- [ ] Solution Filter (`.slnf`) preload support
- [ ] Optional `System.Reflection.Metadata` fast-path index from `obj/project.assets.json` for sub-second cold lookups before MSBuild finishes
- [ ] Find references & Go-to-definition across loaded projects
- [ ] Publish as a `.NET` global tool (`dotnet tool install -g roslyn-mcp-daemon`)

---

## License

[MIT](LICENSE)
