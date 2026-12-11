using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Iyume.RoslynMcp.Workspace;

/// <summary>
/// High-level semantic queries over a cached Roslyn <see cref="Compilation"/> and <see cref="SymbolIndex"/>,
/// covering both source code and referenced metadata assemblies (NuGet packages).
/// </summary>
public sealed class SymbolQueryService
{
    private static readonly Dictionary<string, string> KeywordAliases = new(StringComparer.Ordinal)
    {
        ["bool"] = "System.Boolean",
        ["byte"] = "System.Byte",
        ["sbyte"] = "System.SByte",
        ["char"] = "System.Char",
        ["decimal"] = "System.Decimal",
        ["double"] = "System.Double",
        ["float"] = "System.Single",
        ["int"] = "System.Int32",
        ["uint"] = "System.UInt32",
        ["long"] = "System.Int64",
        ["ulong"] = "System.UInt64",
        ["short"] = "System.Int16",
        ["ushort"] = "System.UInt16",
        ["object"] = "System.Object",
        ["string"] = "System.String"
    };

    private readonly ProjectWorkspaceManager _workspaceManager;

    public SymbolQueryService(ProjectWorkspaceManager workspaceManager)
    {
        _workspaceManager = workspaceManager;
    }

    /// <summary>
    /// Searches types, methods, extension methods, or properties across source and (optionally) NuGet metadata.
    /// </summary>
    public async Task<string> SearchSymbolsAsync(
        string query,
        string projectOrFilePath,
        bool includeMetadata = true,
        string kind = "all",
        int maxResults = 30,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return "Error: query must not be empty.";
        }

        maxResults = Math.Clamp(maxResults, 1, 100);
        var snapshot = await _workspaceManager.GetProjectAsync(projectOrFilePath, ct).ConfigureAwait(false);
        var compilation = snapshot.Compilation;
        var index = snapshot.Index;
        var normalizedKind = kind.Trim().ToLowerInvariant();

        var matches = new List<(int Priority, ISymbol Symbol)>();
        var seen = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
        var typesToScan = includeMetadata ? index.AllTypes : index.SourceTypes;

        if (normalizedKind == "extension")
        {
            foreach (var (methodName, methods) in index.ExtensionMethodsByName)
            {
                if (!IsNameMatch(methodName, query, out var score))
                {
                    continue;
                }

                foreach (var method in methods)
                {
                    if (!includeMetadata && !method.Locations.Any(l => l.IsInSource))
                    {
                        continue;
                    }

                    if (seen.Add(method))
                    {
                        matches.Add((ComputePriority(method, score), method));
                    }
                }
            }
        }
        else
        {
            foreach (var type in typesToScan)
            {
                ct.ThrowIfCancellationRequested();

                if (normalizedKind is "all" or "type")
                {
                    if (IsNameMatch(type.Name, query, out var score) && seen.Add(type))
                    {
                        matches.Add((ComputePriority(type, score), type));
                    }
                }

                if (normalizedKind is "all" or "method" or "property")
                {
                    foreach (var member in type.GetMembers())
                    {
                        if (member.IsImplicitlyDeclared || !compilation.IsSymbolAccessibleWithin(member, compilation.Assembly))
                        {
                            continue;
                        }

                        var kindMatches = normalizedKind switch
                        {
                            "method" => member is IMethodSymbol { MethodKind: MethodKind.Ordinary },
                            "property" => member is IPropertySymbol,
                            "all" => member is IMethodSymbol { MethodKind: MethodKind.Ordinary } or IPropertySymbol,
                            _ => false
                        };

                        if (kindMatches && IsNameMatch(member.Name, query, out var memberScore) && seen.Add(member))
                        {
                            matches.Add((ComputePriority(member, memberScore), member));
                        }
                    }
                }
            }
        }

        if (matches.Count == 0)
        {
            return $"No symbols matching '{query}' (kind={normalizedKind}, includeMetadata={includeMetadata}) in {snapshot.Project.Name}.";
        }

        var ordered = matches
            .OrderBy(m => m.Priority)
            .ThenBy(m => m.Symbol.Name, StringComparer.OrdinalIgnoreCase)
            .Take(maxResults)
            .ToList();

        var sb = new StringBuilder();
        sb.AppendLine($"Project: {snapshot.Project.Name} | Matches: {ordered.Count} (of {matches.Count} total)");
        foreach (var (_, symbol) in ordered)
        {
            sb.Append("- [").Append(symbol.Kind).Append("] ");
            sb.Append(SymbolFormatter.FormatSignature(symbol));
            sb.Append(" | ns: ").Append(SymbolFormatter.GetNamespace(symbol));
            sb.Append(" | asm: ").Append(SymbolFormatter.GetAssemblyName(symbol));
            sb.Append(" | ").AppendLine(SymbolFormatter.FormatLocation(symbol));

            var summary = SymbolFormatter.ExtractSummary(symbol);
            if (!string.IsNullOrEmpty(summary))
            {
                sb.Append("    // ").AppendLine(summary);
            }
        }

        return sb.ToString();
    }

    /// <summary>
    /// Resolves candidate <c>using Namespace;</c> directives for an unresolved symbol or attribute name in O(1) index lookup.
    /// </summary>
    public async Task<string> ResolveUsingAsync(
        string symbolName,
        string projectOrFilePath,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(symbolName))
        {
            return "Error: symbolName must not be empty.";
        }

        var snapshot = await _workspaceManager.GetProjectAsync(projectOrFilePath, ct).ConfigureAwait(false);
        var index = snapshot.Index;
        var cleanName = symbolName.Trim();
        var attributeCandidate = cleanName.EndsWith("Attribute", StringComparison.Ordinal)
            ? null
            : cleanName + "Attribute";

        var candidates = new List<ISymbol>();
        if (index.TypesByName.TryGetValue(cleanName, out var exactTypes))
        {
            candidates.AddRange(exactTypes);
        }

        if (attributeCandidate is not null && index.TypesByName.TryGetValue(attributeCandidate, out var attrTypes))
        {
            candidates.AddRange(attrTypes);
        }

        if (index.ExtensionMethodsByName.TryGetValue(cleanName, out var extMethods))
        {
            candidates.AddRange(extMethods);
        }

        if (candidates.Count == 0)
        {
            return $"No accessible types or extension methods named '{cleanName}' found in {snapshot.Project.Name} or its referenced packages.";
        }

        var grouped = candidates
            .GroupBy(SymbolFormatter.GetNamespace)
            .OrderBy(g => IsSystemOrMicrosoftNamespace(g.Key) ? 1 : 0)
            .ThenBy(g => g.Key, StringComparer.Ordinal);

        var sb = new StringBuilder();
        sb.AppendLine($"Candidates for '{cleanName}' in {snapshot.Project.Name}:");
        foreach (var group in grouped)
        {
            var sample = group.First();
            var assemblies = string.Join(", ", group.Select(SymbolFormatter.GetAssemblyName).Distinct());
            sb.AppendLine($"- using {group.Key};  // {sample.Kind}: {sample.Name} ({assemblies})");
            var summary = SymbolFormatter.ExtractSummary(sample);
            if (!string.IsNullOrEmpty(summary))
            {
                sb.AppendLine($"    {summary}");
            }
        }

        return sb.ToString();
    }

    /// <summary>
    /// Finds all accessible extension methods applicable to a target type (including interfaces and base types),
    /// grouped by the namespace required to bring them into scope.
    /// </summary>
    public async Task<string> FindExtensionMethodsAsync(
        string targetTypeName,
        string projectOrFilePath,
        string? nameFilter = null,
        int maxResults = 40,
        bool includeUniversalExtensions = false,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(targetTypeName))
        {
            return "Error: targetTypeName must not be empty.";
        }

        maxResults = Math.Clamp(maxResults, 1, 120);
        var snapshot = await _workspaceManager.GetProjectAsync(projectOrFilePath, ct).ConfigureAwait(false);
        var compilation = snapshot.Compilation;
        var index = snapshot.Index;

        var targetTypes = ResolveNamedTypes(compilation, index, targetTypeName);
        if (targetTypes.Count == 0)
        {
            return $"Type '{targetTypeName}' was not found in {snapshot.Project.Name} or its referenced assemblies.";
        }

        var targetType = targetTypes[0];
        var isTargetObject = targetType.SpecialType == SpecialType.System_Object;
        var results = new List<IMethodSymbol>();

        foreach (var container in index.ExtensionContainers)
        {
            ct.ThrowIfCancellationRequested();

            foreach (var member in container.GetMembers())
            {
                if (member is not IMethodSymbol { IsExtensionMethod: true } method)
                {
                    continue;
                }

                if (!compilation.IsSymbolAccessibleWithin(method, compilation.Assembly))
                {
                    continue;
                }

                if (!string.IsNullOrWhiteSpace(nameFilter)
                    && !method.Name.Contains(nameFilter, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (!includeUniversalExtensions && !isTargetObject && IsUniversalReceiver(method))
                {
                    continue;
                }

                if (IsExtensionApplicable(compilation, method, targetType))
                {
                    results.Add(method);
                }
            }
        }

        if (results.Count == 0)
        {
            return $"No extension methods found for '{targetType.ToDisplayString()}'"
                + (string.IsNullOrWhiteSpace(nameFilter) ? "." : $" matching '{nameFilter}'.");
        }

        var selected = results
            .OrderBy(m => IsSystemOrMicrosoftNamespace(SymbolFormatter.GetNamespace(m)) ? 1 : 0)
            .ThenBy(SymbolFormatter.GetNamespace, StringComparer.Ordinal)
            .ThenBy(m => m.Name, StringComparer.OrdinalIgnoreCase)
            .Take(maxResults)
            .ToList();

        var sb = new StringBuilder();
        sb.AppendLine($"Target: {targetType.ToDisplayString()} | Showing {selected.Count} of {results.Count} extension methods");
        if (targetTypes.Count > 1)
        {
            sb.AppendLine($"Note: {targetTypes.Count} types matched '{targetTypeName}'; showing results for '{targetType.ToDisplayString()}'. Pass full type name to disambiguate.");
        }

        foreach (var group in selected.GroupBy(SymbolFormatter.GetNamespace))
        {
            sb.AppendLine($"\nusing {group.Key};");
            foreach (var method in group)
            {
                sb.Append("  - ").Append(SymbolFormatter.FormatSignature(method));
                sb.Append("  [").Append(SymbolFormatter.GetAssemblyName(method)).AppendLine("]");
                var summary = SymbolFormatter.ExtractSummary(method);
                if (!string.IsNullOrEmpty(summary))
                {
                    sb.Append("      // ").AppendLine(summary);
                }
            }
        }

        return sb.ToString();
    }

    /// <summary>
    /// Lists accessible constructors, properties, and methods of a type (source or NuGet metadata).
    /// </summary>
    public async Task<string> GetTypeMembersAsync(
        string typeName,
        string projectOrFilePath,
        bool includeInherited = false,
        string? memberFilter = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(typeName))
        {
            return "Error: typeName must not be empty.";
        }

        var snapshot = await _workspaceManager.GetProjectAsync(projectOrFilePath, ct).ConfigureAwait(false);
        var compilation = snapshot.Compilation;
        var matchedTypes = ResolveNamedTypes(compilation, snapshot.Index, typeName);
        if (matchedTypes.Count == 0)
        {
            return $"Type '{typeName}' was not found in {snapshot.Project.Name} or its referenced assemblies.";
        }

        var type = matchedTypes[0];
        var sb = new StringBuilder();
        sb.AppendLine($"Type: {type.TypeKind} {type.ToDisplayString()}");
        sb.AppendLine($"Namespace: {SymbolFormatter.GetNamespace(type)}");
        sb.AppendLine($"Assembly: {SymbolFormatter.GetAssemblyName(type)}");
        sb.AppendLine($"Location: {SymbolFormatter.FormatLocation(type)}");

        if (type.BaseType is { SpecialType: not SpecialType.System_Object })
        {
            sb.AppendLine($"BaseType: {type.BaseType.ToDisplayString()}");
        }

        if (type.Interfaces.Length > 0)
        {
            sb.AppendLine($"Interfaces: {string.Join(", ", type.Interfaces.Select(i => i.ToDisplayString()))}");
        }

        var typeSummary = SymbolFormatter.ExtractSummary(type, maxLength: 300);
        if (!string.IsNullOrEmpty(typeSummary))
        {
            sb.AppendLine($"Summary: {typeSummary}");
        }

        if (matchedTypes.Count > 1)
        {
            sb.AppendLine($"Other matching types: {string.Join(", ", matchedTypes.Skip(1).Take(5).Select(t => t.ToDisplayString()))}");
        }

        var members = CollectMembers(compilation, type, includeInherited, memberFilter);
        sb.AppendLine($"\nMembers ({members.Count}):");
        foreach (var member in members.Take(100))
        {
            sb.Append("- ").AppendLine(SymbolFormatter.FormatSignature(member));
            var summary = SymbolFormatter.ExtractSummary(member);
            if (!string.IsNullOrEmpty(summary))
            {
                sb.Append("    // ").AppendLine(summary);
            }
        }

        if (members.Count > 100)
        {
            sb.AppendLine($"... ({members.Count - 100} more members omitted; pass memberFilter to narrow results)");
        }

        return sb.ToString();
    }

    /// <summary>
    /// Returns Roslyn compiler diagnostics (errors and optionally warnings) for a single C# source file.
    /// </summary>
    public async Task<string> GetDiagnosticsAsync(
        string filePath,
        string? projectPath = null,
        bool includeWarnings = false,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return "Error: filePath must not be empty.";
        }

        var fullFilePath = Path.GetFullPath(filePath);
        if (!File.Exists(fullFilePath))
        {
            return $"Error: File '{fullFilePath}' does not exist.";
        }

        var snapshot = await _workspaceManager.GetProjectAsync(projectPath ?? fullFilePath, ct).ConfigureAwait(false);
        var document = snapshot.Project.Documents.FirstOrDefault(
            d => string.Equals(d.FilePath, fullFilePath, StringComparison.OrdinalIgnoreCase));

        if (document is null)
        {
            return $"File '{fullFilePath}' is not part of project '{snapshot.Project.Name}'. Try reload_project if it was recently added.";
        }

        var semanticModel = await document.GetSemanticModelAsync(ct).ConfigureAwait(false);
        if (semanticModel is null)
        {
            return $"Unable to obtain semantic model for '{fullFilePath}'.";
        }

        var minSeverity = includeWarnings ? DiagnosticSeverity.Warning : DiagnosticSeverity.Error;
        var diagnostics = semanticModel.GetDiagnostics(cancellationToken: ct)
            .Where(d => d.Severity >= minSeverity)
            .OrderBy(d => d.Location.SourceSpan.Start)
            .ToList();

        if (diagnostics.Count == 0)
        {
            return $"No {(includeWarnings ? "errors or warnings" : "errors")} in {Path.GetFileName(fullFilePath)} ({snapshot.Project.Name}).";
        }

        var sb = new StringBuilder();
        sb.AppendLine($"Diagnostics for {fullFilePath} ({diagnostics.Count}):");
        foreach (var diag in diagnostics.Take(60))
        {
            var span = diag.Location.GetLineSpan();
            var line = span.StartLinePosition.Line + 1;
            var col = span.StartLinePosition.Character + 1;
            sb.AppendLine($"- [{diag.Severity}] {diag.Id} ({line}:{col}): {diag.GetMessage()}");
        }

        return sb.ToString();
    }

    private static List<ISymbol> CollectMembers(
        Compilation compilation,
        INamedTypeSymbol type,
        bool includeInherited,
        string? memberFilter)
    {
        var list = new List<ISymbol>();
        var current = type;
        while (current is not null && current.SpecialType != SpecialType.System_Object)
        {
            foreach (var member in current.GetMembers())
            {
                if (member.IsImplicitlyDeclared || !compilation.IsSymbolAccessibleWithin(member, compilation.Assembly))
                {
                    continue;
                }

                if (member is IMethodSymbol { MethodKind: not (MethodKind.Ordinary or MethodKind.Constructor) })
                {
                    continue;
                }

                if (!string.IsNullOrWhiteSpace(memberFilter)
                    && !member.Name.Contains(memberFilter, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                list.Add(member);
            }

            if (!includeInherited)
            {
                break;
            }

            current = current.BaseType;
        }

        return list;
    }

    private static List<INamedTypeSymbol> ResolveNamedTypes(Compilation compilation, SymbolIndex index, string typeName)
    {
        var clean = typeName.Trim();
        if (KeywordAliases.TryGetValue(clean, out var mapped))
        {
            clean = mapped;
        }

        var exact = compilation.GetTypeByMetadataName(clean);
        if (exact is not null)
        {
            return [exact];
        }

        // Strip generic arity syntax like List<T> -> List and namespace prefix if present.
        var genericIdx = clean.IndexOf('<');
        var withoutGeneric = genericIdx > 0 ? clean[..genericIdx] : clean;
        var lastDot = withoutGeneric.LastIndexOf('.');
        var shortName = lastDot >= 0 ? withoutGeneric[(lastDot + 1)..] : withoutGeneric;

        if (!index.TypesByName.TryGetValue(shortName, out var bucket))
        {
            return [];
        }

        var matches = lastDot >= 0
            ? bucket.Where(t => string.Equals(t.ToDisplayString(), clean, StringComparison.OrdinalIgnoreCase)
                || t.ToDisplayString().StartsWith(withoutGeneric, StringComparison.OrdinalIgnoreCase)).ToList()
            : bucket.ToList();

        return matches
            .OrderBy(t => IsSystemOrMicrosoftNamespace(SymbolFormatter.GetNamespace(t)) ? 1 : 0)
            .ThenBy(t => t.TypeParameters.Length)
            .ToList();
    }

    /// <summary>
    /// Detects overly broad extension receivers like <c>this object</c> or unconstrained <c>this T</c>
    /// that match virtually every type and add noise to extension method results.
    /// </summary>
    private static bool IsUniversalReceiver(IMethodSymbol method)
    {
        if (method.Parameters.Length == 0)
        {
            return false;
        }

        var receiver = method.Parameters[0].Type;
        if (receiver.SpecialType == SpecialType.System_Object)
        {
            return true;
        }

        if (receiver is ITypeParameterSymbol tp
            && tp.ConstraintTypes.Length == 0
            && !tp.HasValueTypeConstraint
            && !tp.HasUnmanagedTypeConstraint)
        {
            return true;
        }

        return false;
    }

    private static bool IsExtensionApplicable(Compilation compilation, IMethodSymbol method, INamedTypeSymbol targetType)
    {
        if (method.Parameters.Length == 0)
        {
            return false;
        }

        // Exact or reduced extension match via Roslyn's built-in reducer.
        if (method.ReduceExtensionMethod(targetType) is not null)
        {
            return true;
        }

        // Handle open generic target types (e.g. IEnumerable<T> queried as IEnumerable).
        var receiver = method.Parameters[0].Type;
        if (receiver is INamedTypeSymbol receiverNamed && targetType.OriginalDefinition is not null)
        {
            if (SymbolEqualityComparer.Default.Equals(receiverNamed.OriginalDefinition, targetType.OriginalDefinition))
            {
                return true;
            }

            if (targetType.AllInterfaces.Any(i =>
                SymbolEqualityComparer.Default.Equals(i.OriginalDefinition, receiverNamed.OriginalDefinition)))
            {
                return true;
            }
        }

        var conversion = compilation.ClassifyConversion(targetType, receiver);
        return conversion.IsImplicit && conversion.IsReference;
    }

    private static bool IsNameMatch(string name, string query, out int matchScore)
    {
        if (string.Equals(name, query, StringComparison.OrdinalIgnoreCase))
        {
            matchScore = 0;
            return true;
        }

        if (name.StartsWith(query, StringComparison.OrdinalIgnoreCase))
        {
            matchScore = 1;
            return true;
        }

        if (name.Contains(query, StringComparison.OrdinalIgnoreCase))
        {
            matchScore = 2;
            return true;
        }

        matchScore = int.MaxValue;
        return false;
    }

    private static int ComputePriority(ISymbol symbol, int matchScore)
    {
        var isSource = symbol.Locations.Any(l => l.IsInSource) ? 0 : 10;
        var isBcl = IsSystemOrMicrosoftNamespace(SymbolFormatter.GetNamespace(symbol)) ? 20 : 0;
        return matchScore * 100 + isSource + isBcl;
    }

    private static bool IsSystemOrMicrosoftNamespace(string ns) =>
        ns.StartsWith("System", StringComparison.Ordinal)
        || ns.StartsWith("Microsoft.", StringComparison.Ordinal);
}
