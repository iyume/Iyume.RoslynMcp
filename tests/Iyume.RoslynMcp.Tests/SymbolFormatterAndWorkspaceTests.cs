using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Iyume.RoslynMcp.Workspace;
using Xunit;

namespace Iyume.RoslynMcp.Tests;

public sealed class SymbolFormatterAndWorkspaceTests
{
    [Fact]
    public void ResolveProjectPath_FromSourceFile_WalksUpToCsproj()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "roslyn-mcp-test-" + Guid.NewGuid().ToString("N"));
        var nestedDir = Path.Combine(tempRoot, "Controllers", "V1");
        Directory.CreateDirectory(nestedDir);

        var csprojPath = Path.Combine(tempRoot, "Sample.csproj");
        var csFilePath = Path.Combine(nestedDir, "OrderController.cs");
        File.WriteAllText(csprojPath, "<Project Sdk=\"Microsoft.NET.Sdk\" />");
        File.WriteAllText(csFilePath, "namespace Sample;");

        try
        {
            var resolved = ProjectWorkspaceManager.ResolveProjectPath(csFilePath);
            Assert.Equal(Path.GetFullPath(csprojPath), resolved, ignoreCase: true);
        }
        finally
        {
            Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public void SymbolFormatter_ExtractsNamespaceSignatureAndXmlSummary()
    {
        const string source = """
            namespace Demo.Services;

            public static class StringExtensions
            {
                /// <summary>
                /// Normalizes whitespace using <see cref="System.String"/> helpers.
                /// </summary>
                public static string NormalizeSpaces(this string input, bool trim = true) => input;
            }
            """;

        var tree = CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(documentationMode: DocumentationMode.Parse));
        var compilation = CSharpCompilation.Create(
            "Demo.Assembly",
            [tree],
            [MetadataReference.CreateFromFile(typeof(object).Assembly.Location)]);

        var type = compilation.GetTypeByMetadataName("Demo.Services.StringExtensions")!;
        var method = type.GetMembers("NormalizeSpaces").Single();

        Assert.Equal("Demo.Services", SymbolFormatter.GetNamespace(method));
        Assert.Equal("Demo.Assembly", SymbolFormatter.GetAssemblyName(method));
        Assert.Contains("this string input", SymbolFormatter.FormatSignature(method));
        Assert.Equal("Normalizes whitespace using System.String helpers.", SymbolFormatter.ExtractSummary(method));
    }

    [Fact]
    public void SymbolIndex_IndexesTypesAndExtensionMethodsInOnePass()
    {
        const string source = """
            namespace Demo.Ext;

            public class MyWidget { }

            public static class WidgetExtensions
            {
                public static void Activate(this MyWidget widget) { }
            }
            """;

        var tree = CSharpSyntaxTree.ParseText(source);
        var compilation = CSharpCompilation.Create(
            "Demo.IndexTest",
            [tree],
            [MetadataReference.CreateFromFile(typeof(object).Assembly.Location)]);

        var index = SymbolIndex.Build(compilation);

        Assert.True(index.TypesByName.ContainsKey("MyWidget"));
        Assert.True(index.ExtensionMethodsByName.ContainsKey("Activate"));
        Assert.Contains(index.ExtensionContainers, c => c.Name == "WidgetExtensions");
    }
}
