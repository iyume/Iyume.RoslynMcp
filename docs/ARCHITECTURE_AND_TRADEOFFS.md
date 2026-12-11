# Architecture & Tooling Trade-offs

This document captures the problem analysis, empirical benchmarks on a **220-project enterprise .NET monorepo**, and architectural decisions behind `roslyn-mcp-daemon`.

---

## 1. The Core Problem

When AI coding agents write C# in large repositories with heavy internal NuGet packages, pure text-based tools (`grep`, `glob`, `read`) hit a hard ceiling:

1. **Invisible NuGet Packages**: External and private NuGet packages ship compiled `.dll` + `.xml` files outside the repository. `grep` cannot see their namespaces, types, or method signatures.
2. **C# Extension Methods**: Calling `services.AddXxx()` or `str.ToYyy()` depends on a static class in another namespace (or another NuGet package) that is not yet in `using`. Regex search across a monorepo is slow and misses compiled packages completely.
3. **Expensive Feedback Loops**: Falling back to `dotnet build` just to discover a missing `using` (`CS0246`) or wrong method name (`CS1061`) wastes seconds to minutes per iteration.

---

## 2. Empirical Benchmarks (220-Project Enterprise Monorepo)

All measurements were taken on the same Windows workstation (.NET 10 SDK) targeting a real 220-project `.sln` containing multi-targeted (`net461` / `net8.0` / `net9.0`) projects and private NuGet packages:

| Approach | Scope | Cold Start to First Valid Query | Warm Query Latency | NuGet XML Docs & Namespace | Notes |
|---|---|---:|---:|---|---|
| **`csharp-ls` 0.28.0** | 1 Web `.csproj` + transitive refs | **~63.4s** (58.5s load + 4.95s first hover) | `4ms` | Partial (ctor signature only; no XML docs in hover) | Latest `0.29.0` requires .NET 11 SDK; `workspace/symbol` took `827ms` |
| **Microsoft `roslyn-language-server`** (`dotnet dnx --stdio --autoLoadProjects`) | 1 Web `.csproj` | **11.5s – 13.6s** | `5ms` | **Full** (namespace + overload count + XML docs) | `workspace/symbol` took `138ms`; ~5x faster cold start than `csharp-ls` |
| **Microsoft `roslyn-language-server`** | Full `.sln` (220 `.csproj`) | **56.8s** (first hover) / **70.3s** (all 220 loaded) | `~5ms` (once idle) | **Full** | Auto-triggered `Restoring solution` on unrestored legacy projects; `workspace/symbol` took `13.8s` |
| **`roslyn-mcp-daemon`** (this project) | Lazy per-`.csproj` (shared daemon) | **One-time per edited `.csproj`** | **~5ms** | **Full + direct NuGet symbol/extension search** | Never loads unused projects; never triggers implicit `dotnet restore` |

---

## 3. Architectural Decisions & Trade-offs

### Decision 1: Project-Level Persistent Daemon vs. Session-Level LSP

Many agent harnesses (e.g., Claude Code plugins, Copilot CLI plugins) attach LSP servers at the **session level**.

- **Why Session-Level Fails on Large Repos**:
  - Opening a new chat session, switching threads, or spawning subagents repeats a 15–70s cold start and duplicates hundreds of MB of Roslyn workspaces in RAM.
  - Some harnesses (e.g., OpenCode V2) intentionally removed built-in LSP hosting in favor of MCP servers and CLI tools.
- **Why Project-Level Daemon Wins**:
  - Cold start is amortized **once** across all sessions, subagents, and even different AI clients on the same machine.
  - A `FileSystemWatcher` keeps the in-memory `Compilation` synchronized with disk edits independently of any client session lifecycle.
- **Trade-off Accepted**:
  - Requires keeping a long-lived local process running (either started once via HTTP or auto-launched via a thin stdio proxy).
  - Bulk file changes (e.g., `git checkout`) require either debounced invalidation or an explicit `reload_project` call.

### Decision 2: Native Roslyn MCP vs. Wrapping an LSP Server (`LSP-to-MCP` Bridge)

We considered wrapping `roslyn-language-server` or `csharp-ls` behind an LSP-to-MCP bridge (e.g., `cclsp`, `serena`).

| Dimension | LSP-to-MCP Bridge | Native Roslyn MCP (`roslyn-mcp-daemon`) |
|---|---|---|
| **Primary Mental Model** | Cursor-centric (`file`, `line`, `column`) | **Question-centric** (*"What namespace has `Foo`?"*, *"What extension methods work on `T`?"*) |
| **Unimported NuGet Symbols** | Weak — standard `workspace/symbol` usually skips external metadata DLLs | **First-class** — enumerates `ReferencedAssemblySymbols` with XML docs |
| **Extension Method Discovery** | Not exposed as a standalone LSP request | **First-class** — `MightContainExtensionMethods` + `ReduceExtensionMethod` |
| **Implicit Restore Risk** | High on full `.sln` (observed triggering `dotnet restore`) | **Zero** — opens individual `.csproj` with `DesignTimeBuild=true` |
| **Go-to-Definition / Rename Refactoring** | Strong out of the box | Requires explicit implementation (planned on roadmap) |

**Decision**: Build a native Roslyn MCP first to solve the highest-frequency AI coding bottlenecks (namespace discovery, NuGet inspection, extension methods, fast single-file diagnostics).

### Decision 3: Lazy `.csproj` Loading vs. Full `.sln` Loading

- **Full `.sln` loading** wastes memory and startup time on archived modules, legacy `.NET Framework` tools, and unrelated microservices.
- **Lazy `.csproj` loading** (with automatic upward `.csproj` discovery from any `.cs` file path) loads only the project being edited and its transitive `ProjectReferences` + `MetadataReferences`.
- **Trade-off Accepted**: Cross-solution reverse reference search (finding callers in an unrelated project that hasn't been loaded yet) requires loading that caller project first or preloading a `.slnf`.

### Decision 4: `MSBuildWorkspace` vs. Pure `System.Reflection.Metadata`

- **Pure `System.Reflection.Metadata`** (reading `obj/project.assets.json` + `.dll` / `.xml` directly):
  - *Pros*: Sub-second cold start, tens of MB of RAM, zero MSBuild dependency.
  - *Cons*: Cannot compute C# semantic diagnostics (`CS0246`, `CS1061`), cannot resolve source-only symbols or Roslyn type conversions (`ClassifyConversion` / `ReduceExtensionMethod`).
- **`MSBuildWorkspace` (chosen as primary engine)**:
  - Gives full Roslyn compiler fidelity (exact accessibility checks, extension method type reduction, incremental single-file diagnostics).
  - *Future Enhancement*: Combine both—use `System.Reflection.Metadata` as an instant (<500ms) fallback while `MSBuildWorkspace` warms up in the background.

### Decision 5: Streamable HTTP First, Stdio Second

- **Streamable HTTP (`/mcp`)** is the default because it naturally supports **one daemon → many sessions/clients** with zero extra IPC layer.
- **Stdio (`--transport stdio`)** is retained for compatibility with clients that only spawn local stdio MCP servers.

---

## 4. Known Limitations & Mitigations

| Limitation | Mitigation in `roslyn-mcp-daemon` |
|---|---|
| Target project must already be restored | Documented prerequisite; intentionally avoids implicit `dotnet restore` to stay safe with private corporate NuGet feeds |
| Multi-targeted projects (e.g., `net461;net8.0`) | MSBuild evaluates the project's default TFM; explicit TFM selection can be added as a future parameter |
| Branch switches (`git checkout`) modifying dozens of `.csproj` files | `FileSystemWatcher` marks `.csproj` / `project.assets.json` changes for full reload + `reload_project` tool available |
| `MSBuildLocator` JIT ordering trap | `MSBuildLocator.RegisterDefaults()` runs in top-level `Program.cs` before entering `DaemonBootstrap.RunAsync`, guaranteeing Roslyn assemblies resolve against the installed .NET SDK |
| `LoadMetadataForReferencedProjects = true` cold-start trap | Benchmark showed setting it to `true` cut RAM (`1119 MB` -> `844 MB`) but slowed cold start from `67s` to `436s` when transitive projects lacked pre-built outputs. Kept `false` by default; opt-in via `--metadata-project-refs`. |
| Large reference graphs (~50k types across ~800 assemblies) | `SymbolIndex` caches `TypesByName`, `ExtensionContainers`, and `ExtensionMethodsByName` per `Compilation` snapshot, cutting warm `get_type_members` from `4080ms` to `52ms` (**78x faster**) and `find_extension_methods` from `2756ms` to `641ms` (**4.3x faster**). |
