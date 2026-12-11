using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.CodeAnalysis;

namespace Iyume.RoslynMcp.Workspace;

/// <summary>
/// Formats Roslyn symbols into concise, token-efficient text suitable for AI coding agents.
/// </summary>
public static partial class SymbolFormatter
{
    private static readonly SymbolDisplayFormat SignatureFormat = new(
        globalNamespaceStyle: SymbolDisplayGlobalNamespaceStyle.Omitted,
        typeQualificationStyle: SymbolDisplayTypeQualificationStyle.NameAndContainingTypes,
        genericsOptions: SymbolDisplayGenericsOptions.IncludeTypeParameters | SymbolDisplayGenericsOptions.IncludeTypeConstraints,
        memberOptions: SymbolDisplayMemberOptions.IncludeParameters
            | SymbolDisplayMemberOptions.IncludeType
            | SymbolDisplayMemberOptions.IncludeModifiers
            | SymbolDisplayMemberOptions.IncludeExplicitInterface,
        parameterOptions: SymbolDisplayParameterOptions.IncludeParamsRefOut
            | SymbolDisplayParameterOptions.IncludeType
            | SymbolDisplayParameterOptions.IncludeName
            | SymbolDisplayParameterOptions.IncludeDefaultValue
            | SymbolDisplayParameterOptions.IncludeExtensionThis,
        propertyStyle: SymbolDisplayPropertyStyle.ShowReadWriteDescriptor,
        miscellaneousOptions: SymbolDisplayMiscellaneousOptions.UseSpecialTypes
            | SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier);

    /// <summary>
    /// Returns the full dotted namespace of a symbol, or "&lt;global&gt;" if it lives in the global namespace.
    /// </summary>
    public static string GetNamespace(ISymbol symbol)
    {
        var ns = symbol.ContainingNamespace;
        return ns is null || ns.IsGlobalNamespace ? "<global>" : ns.ToDisplayString();
    }

    /// <summary>
    /// Returns the owning assembly name for a symbol (useful for identifying NuGet packages).
    /// </summary>
    public static string GetAssemblyName(ISymbol symbol) =>
        symbol.ContainingAssembly?.Name ?? "<unknown>";

    /// <summary>
    /// Formats a symbol's concise declaration signature.
    /// </summary>
    public static string FormatSignature(ISymbol symbol) =>
        symbol.ToDisplayString(SignatureFormat);

    /// <summary>
    /// Extracts the plain-text XML &lt;summary&gt; comment for a symbol, truncated to <paramref name="maxLength"/>.
    /// </summary>
    public static string? ExtractSummary(ISymbol symbol, int maxLength = 180)
    {
        var xml = symbol.GetDocumentationCommentXml();
        if (string.IsNullOrWhiteSpace(xml))
        {
            return null;
        }

        try
        {
            var doc = XDocument.Parse($"<root>{xml}</root>");
            var summary = doc.Descendants("summary").FirstOrDefault();
            if (summary is null)
            {
                return null;
            }

            // Preserve <see cref="T:Foo.Bar"/> type names as readable text.
            foreach (var see in summary.Descendants("see").ToList())
            {
                var cref = see.Attribute("cref")?.Value;
                if (!string.IsNullOrWhiteSpace(cref))
                {
                    var cleaned = cref.Length > 2 && cref[1] == ':' ? cref[2..] : cref;
                    see.ReplaceWith(cleaned);
                }
            }

            var text = WhitespaceRegex().Replace(summary.Value, " ").Trim();
            if (string.IsNullOrEmpty(text))
            {
                return null;
            }

            return text.Length <= maxLength ? text : string.Concat(text.AsSpan(0, maxLength - 3), "...");
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Returns the source file location if defined in source, or "[metadata]" for external assemblies.
    /// </summary>
    public static string FormatLocation(ISymbol symbol)
    {
        var sourceLoc = symbol.Locations.FirstOrDefault(l => l.IsInSource);
        if (sourceLoc is null)
        {
            return "[metadata]";
        }

        var span = sourceLoc.GetLineSpan();
        return $"{span.Path}:{span.StartLinePosition.Line + 1}";
    }

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhitespaceRegex();
}
