# Iyume.RoslynMcp

[![NuGet](https://img.shields.io/nuget/v/Iyume.RoslynMcp.svg)](https://www.nuget.org/packages/Iyume.RoslynMcp)
[![CI](https://github.com/iyume/Iyume.RoslynMcp/actions/workflows/ci.yml/badge.svg)](https://github.com/iyume/Iyume.RoslynMcp/actions/workflows/ci.yml)
[![License: MIT](https://img.shields.io/badge/License-MIT-blue.svg)](LICENSE)

A lightweight, **project-level persistent Roslyn semantic daemon & MCP server** built for AI coding agents working on medium-to-large C# / .NET repositories.

> **Why `Iyume.RoslynMcp`?**
> Text search (`grep` / `ripgrep`) cannot see inside NuGet packages, resolve C# extension methods, or tell an agent which `using` directive is missing. Meanwhile, solution-wide or session-scoped LSP/Roslyn servers pay a 15–70s cold-start penalty on every new chat session or subagent in large monorepos.
>
> `Iyume.RoslynMcp` (CLI: `roslyn-mcpd`) runs **once** as a lightweight background daemon, loads `.csproj` workspaces **lazily on demand**, keeps compilations warm across all agent sessions, and exposes focused AI-native Roslyn queries over **Streamable HTTP MCP** (or Stdio).

---

## Key Features

- **Project-Level Persistent Daemon** — Start once, share across multiple OpenCode / Claude Code / Cursor sessions and subagents with **~5ms warm queries** and zero repeated cold starts.
- **Lazy `.csproj`-Granular Loading** — Never blocks for 70s loading a 200-project `.sln` up front. Pass any `.cs` file path and it automatically resolves the nearest `.csproj`.
- **NuGet & Private Package Visibility (`includeMetadata: true`)** — Searches compiled `MetadataReferences` alongside source code, returning exact namespaces, owning assembly names, method signatures, and XML documentation comments.
- **C# Extension Method Discovery** — Dedicated `find_extension_methods` tool using Roslyn's `MightContainExtensionMethods` + `ReduceExtensionMethod`, grouped by required `using` namespace.
- **Incremental File Sync** — Watches `.cs` edits via `FileSystemWatcher` and applies in-memory `Document.WithText(...)` updates without triggering `dotnet restore` or full reloads.
- **Dual Transport** — Streamable HTTP (`/mcp`, recommended for shared daemon mode) and Stdio (`--transport stdio`).

---

## Why Not ...?

There are several great tools in the C# / .NET ecosystem. `Iyume.RoslynMcp` is intentionally focused on a specific sweet spot: **low-overhead, `.csproj`-granular semantic lookups and NuGet visibility in medium-to-large repositories**.

| Alternative | Strengths | Where `Iyume.RoslynMcp` Differs |
|---|---|---|
| **`grep` / `ripgrep` + `dotnet build`** | Zero setup, instant text search, authoritative full build | Text search cannot see inside compiled NuGet / private `.dll` packages or resolve C# extension methods; running `dotnet build` just to catch a missing `using` (`CS0246`) or typo (`CS1061`) is slow. |
| **LSP Servers (`roslyn-language-server`, `csharp-ls`) & LSP-to-MCP Bridges (`cclsp`, `serena`)** | Mature IDE navigation (hover, go-to-definition, rename) | LSP is cursor-centric (`file:line:col`) rather than question-centric (*"which `using` for `X`?"*, *"what extension methods exist on `T`?"*). Session-scoped LSPs pay a 15–70s cold start per session/subagent; full-`.sln` loading can trigger implicit `dotnet restore`; standard `workspace/symbol` typically skips unimported NuGet metadata. |
| **Full-Featured Solution-Level Roslyn MCPs (e.g., [Roslynk](https://github.com/mrpmorris/Roslynk))** | Rich IDE-grade read/write suite (25+ tools: refactoring, rename, code fixes, call graphs, dead-code detection, Razor support, OTLP) | Solution-first (`open_solution`) loading is heavier on 200+ project monorepos and exposes a larger tool surface. `Iyume.RoslynMcp` stays lightweight (7 read-only/diagnostic tools, .NET 10 SDK), loads only the edited `.csproj` lazily on demand, and puts NuGet metadata search, `resolve_using`, and `find_extension_methods` first. |
| **Pure `System.Reflection.Metadata` / DLL Scanners** | Sub-second cold start, minimal RAM, no MSBuild dependency | Cannot run Roslyn semantic diagnostics (`CS0246`, `CS1061`), cannot inspect unsaved/source-only symbols, and cannot accurately resolve generic C# extension methods. |

**Rule of thumb:**
- Pick **[Roslynk](https://github.com/mrpmorris/Roslynk)** (or a full LSP) if you want an all-in-one, solution-wide read/write refactoring engine (including Razor) and are on .NET 11 SDK.
- Pick **`Iyume.RoslynMcp`** if you work in a large `.NET` monorepo or NuGet-heavy codebase and want a minimal, always-warm, `.csproj`-scoped semantic companion with a tiny MCP tool footprint.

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

### 1. Install & Run (`.NET` Global Tool)

```bash
dotnet tool install -g Iyume.RoslynMcp
roslyn-mcpd --port 5188
```

Or run directly without installing (.NET 10+):

```bash
dotnet dnx Iyume.RoslynMcp --yes -- --port 5188
```

Optionally pre-warm one or more frequently edited projects on startup:

```bash
roslyn-mcpd --port 5188 \
  --preload /path/to/MyApp.Api.csproj \
  --preload /path/to/MyApp.Domain.csproj
```

Verify health:

```bash
curl http://127.0.0.1:5188/health
```

### 2. Connect Your Coding Agent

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

For clients that prefer Stdio (currently session-scoped; a planned thin stdio-to-daemon proxy mode will auto-start and reuse the shared background HTTP daemon):

```json
{
  "mcpServers": {
    "roslyn": {
      "command": "roslyn-mcpd",
      "args": ["--transport", "stdio"]
    }
  }
}
```

Or via `dnx` without global installation:

```json
{
  "mcpServers": {
    "roslyn": {
      "command": "dnx",
      "args": ["Iyume.RoslynMcp", "--yes", "--", "--transport", "stdio"]
    }
  }
}
```

### 3. Build & Run from Source

```bash
dotnet build -c Release src/Iyume.RoslynMcp/Iyume.RoslynMcp.csproj
dotnet run -c Release --project src/Iyume.RoslynMcp -- --transport http --port 5188
```

---

## Agent Prompt Tip

Add a short rule to your `AGENTS.md` / `CLAUDE.md` so your coding agent reaches for `Iyume.RoslynMcp` instead of guessing namespaces or running full `dotnet build`:

> When working on C# files, prefer the `roslyn` MCP tools over `grep` or full `dotnet build` for semantic lookups:
> - Use `resolve_using` to find the exact `using` directive for missing types/attributes (`CS0246`).
> - Use `find_extension_methods` to discover extension methods (including from NuGet packages) on a target type.
> - Use `search_symbols` / `get_type_members` (with `includeMetadata: true`) to inspect NuGet or referenced assembly APIs.
> - Use `get_diagnostics` on edited `.cs` files to verify compiler errors quickly.

---

## Architecture & Tooling Trade-offs

We evaluated `grep`/text search, `csharp-ls`, Microsoft's `roslyn-language-server` (`dotnet dnx`), session-scoped LSP integrations, reflection-only metadata scanners, and a native Roslyn MCP daemon on a real 220-project enterprise `.NET` monorepo.

See **[docs/ARCHITECTURE_AND_TRADEOFFS.md](docs/ARCHITECTURE_AND_TRADEOFFS.md)** for the full benchmark numbers, design rationale, and Architecture Decision Records (ADRs).

---

## Roadmap

- [x] Publish as a `.NET` global tool (`dotnet tool install -g Iyume.RoslynMcp`)
- [ ] **Thin Stdio-to-Daemon Proxy** — Expose standard stdio to MCP clients while automatically launching and reusing a single shared background HTTP daemon across sessions/subagents, with idle auto-shutdown (similar in process model to `roslyn-language-server --daemon-mode`)
- [ ] Idle project eviction & configurable response size budgets
- [ ] Ready-to-install Agent Skill (`skills/iyume-roslyn-mcp`)
- [ ] Solution Filter (`.slnf`) preload support
- [ ] Optional `System.Reflection.Metadata` fast-path index from `obj/project.assets.json` for sub-second cold lookups before MSBuild finishes
- [ ] Find references & Go-to-definition across loaded projects

---

## License

[MIT](LICENSE)
