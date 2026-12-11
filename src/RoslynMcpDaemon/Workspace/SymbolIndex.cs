using Microsoft.CodeAnalysis;

namespace RoslynMcpDaemon.Workspace;

/// <summary>
/// Precomputed in-memory symbol index tied to a single Roslyn <see cref="Compilation"/> snapshot.
/// Turns repeated symbol/type/extension lookups across hundreds of metadata assemblies from seconds into milliseconds.
/// </summary>
public sealed class SymbolIndex
{
    public IReadOnlyList<INamedTypeSymbol> AllTypes { get; }
    public IReadOnlyList<INamedTypeSymbol> SourceTypes { get; }
    public IReadOnlyDictionary<string, List<INamedTypeSymbol>> TypesByName { get; }
    public IReadOnlyList<INamedTypeSymbol> ExtensionContainers { get; }
    public IReadOnlyDictionary<string, List<IMethodSymbol>> ExtensionMethodsByName { get; }
    public long BuildDurationMs { get; }

    private SymbolIndex(
        List<INamedTypeSymbol> allTypes,
        List<INamedTypeSymbol> sourceTypes,
        Dictionary<string, List<INamedTypeSymbol>> typesByName,
        List<INamedTypeSymbol> extensionContainers,
        Dictionary<string, List<IMethodSymbol>> extensionMethodsByName,
        long buildDurationMs)
    {
        AllTypes = allTypes;
        SourceTypes = sourceTypes;
        TypesByName = typesByName;
        ExtensionContainers = extensionContainers;
        ExtensionMethodsByName = extensionMethodsByName;
        BuildDurationMs = buildDurationMs;
    }

    /// <summary>
    /// Builds an in-memory index of all accessible types and extension methods visible to <paramref name="compilation"/>.
    /// </summary>
    public static SymbolIndex Build(Compilation compilation, CancellationToken ct = default)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();

        var allTypes = new List<INamedTypeSymbol>(4096);
        var sourceTypes = new List<INamedTypeSymbol>(512);
        var typesByName = new Dictionary<string, List<INamedTypeSymbol>>(4096, StringComparer.OrdinalIgnoreCase);
        var extensionContainers = new List<INamedTypeSymbol>(256);
        var extensionMethodsByName = new Dictionary<string, List<IMethodSymbol>>(1024, StringComparer.OrdinalIgnoreCase);

        var visitedAssemblies = new HashSet<IAssemblySymbol>(SymbolEqualityComparer.Default);
        var assemblies = new List<IAssemblySymbol> { compilation.Assembly };
        assemblies.AddRange(compilation.SourceModule.ReferencedAssemblySymbols);

        foreach (var assembly in assemblies)
        {
            if (!visitedAssemblies.Add(assembly))
            {
                continue;
            }

            var isSourceAssembly = assembly.Locations.Any(l => l.IsInSource);
            IndexNamespace(
                assembly.GlobalNamespace,
                compilation,
                isSourceAssembly,
                allTypes,
                sourceTypes,
                typesByName,
                extensionContainers,
                extensionMethodsByName,
                ct);
        }

        sw.Stop();
        return new SymbolIndex(allTypes, sourceTypes, typesByName, extensionContainers, extensionMethodsByName, sw.ElapsedMilliseconds);
    }

    private static void IndexNamespace(
        INamespaceSymbol ns,
        Compilation compilation,
        bool isSourceAssembly,
        List<INamedTypeSymbol> allTypes,
        List<INamedTypeSymbol> sourceTypes,
        Dictionary<string, List<INamedTypeSymbol>> typesByName,
        List<INamedTypeSymbol> extensionContainers,
        Dictionary<string, List<IMethodSymbol>> extensionMethodsByName,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        foreach (var type in ns.GetTypeMembers())
        {
            IndexType(type, compilation, isSourceAssembly, allTypes, sourceTypes, typesByName, extensionContainers, extensionMethodsByName);
        }

        foreach (var childNs in ns.GetNamespaceMembers())
        {
            IndexNamespace(childNs, compilation, isSourceAssembly, allTypes, sourceTypes, typesByName, extensionContainers, extensionMethodsByName, ct);
        }
    }

    private static void IndexType(
        INamedTypeSymbol type,
        Compilation compilation,
        bool isSourceAssembly,
        List<INamedTypeSymbol> allTypes,
        List<INamedTypeSymbol> sourceTypes,
        Dictionary<string, List<INamedTypeSymbol>> typesByName,
        List<INamedTypeSymbol> extensionContainers,
        Dictionary<string, List<IMethodSymbol>> extensionMethodsByName)
    {
        if (!compilation.IsSymbolAccessibleWithin(type, compilation.Assembly))
        {
            return;
        }

        allTypes.Add(type);
        if (isSourceAssembly)
        {
            sourceTypes.Add(type);
        }

        if (!typesByName.TryGetValue(type.Name, out var bucket))
        {
            bucket = new List<INamedTypeSymbol>(2);
            typesByName[type.Name] = bucket;
        }
        bucket.Add(type);

        if (type.MightContainExtensionMethods)
        {
            extensionContainers.Add(type);
            foreach (var member in type.GetMembers())
            {
                if (member is IMethodSymbol { IsExtensionMethod: true } method
                    && compilation.IsSymbolAccessibleWithin(method, compilation.Assembly))
                {
                    if (!extensionMethodsByName.TryGetValue(method.Name, out var extBucket))
                    {
                        extBucket = new List<IMethodSymbol>(2);
                        extensionMethodsByName[method.Name] = extBucket;
                    }
                    extBucket.Add(method);
                }
            }
        }

        foreach (var nested in type.GetTypeMembers())
        {
            IndexType(nested, compilation, isSourceAssembly, allTypes, sourceTypes, typesByName, extensionContainers, extensionMethodsByName);
        }
    }
}
