using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Xml.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using XmlWeave.SourceGenerator;
using Xunit;

namespace XmlWeave.Tests;

public class GeneratorTests
{
    [Theory]
    [InlineData("public object Value { get; set; }", "已知标量")]
    [InlineData("public int Value { get; }", "getter/setter")]
    [InlineData("public int Value { get; init; }", "getter/setter")]
    [InlineData("public readonly int Value;", "readonly")]
    [InlineData("[XmlWeaveMember(Representation = XmlWeaveRepresentation.Attribute)] public Model Value { get; set; }", "复杂成员")]
    [InlineData("[XmlWeaveMember(Name = \"bad:name\")] public int Value { get; set; }", "XML 名称")]
    [InlineData("public int[,] Value { get; set; }", "一维数组")]
    public void UnsupportedMembersProduceActionableDiagnostics(string member, string message)
    {
        var result = Run("#nullable enable\nusing XmlWeave; [XmlWeaveRoot] public class Model { " + member + " }");
        var diagnostic = Assert.Single(result.Diagnostics.Where(d => d.Id == "XW001"));
        Assert.Contains(message, diagnostic.GetMessage()); Assert.Empty(result.GeneratedTrees);
    }

    [Fact]
    public void RecursionAndIdenticalNamesInDifferentNamespacesCompile()
    {
        var source = "#nullable enable\nusing XmlWeave; namespace A { [XmlWeaveRoot] public class Model { public Model? Next {get;set;} } } namespace B { [XmlWeaveRoot] public class Model { public int Value {get;set;} } }";
        var compilation = Compilation(source);
        GeneratorDriver driver = CSharpGeneratorDriver.Create(new XmlWeaveGenerator().AsSourceGenerator());
        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out var output, out var errors);
        Assert.Empty(errors.Where(d => d.Severity == DiagnosticSeverity.Error));
        Assert.Empty(output.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error));
        Assert.Equal(2, driver.GetRunResult().GeneratedTrees.Length);
    }

    [Fact]
    public void GeneratedFileNamesAreShortReadableUniqueAndStable()
    {
        var longName = new string('M', 200);
        var source = "using XmlWeave; namespace " + new string('N', 200) +
            " { [XmlWeaveRoot] public class " + longName + " {} }" +
            " namespace A { [XmlWeaveRoot] public class Model {} }" +
            " namespace B { [XmlWeaveRoot] public class Model {} }" +
            " namespace 示例 { [XmlWeaveRoot] public class 模型 {} }";
        var result = Run(source);
        Assert.Empty(result.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error));
        var names = result.Results.Single().GeneratedSources.Select(s => s.HintName).ToArray();
        Assert.Equal(4, names.Length);
        Assert.Equal(4, names.Distinct().Count());
        Assert.All(names, name => Assert.True(name.Length <= 70, name));
        Assert.Matches("^" + new string('M', 32) + @"\.[0-9a-f]{32}\.g\.cs$", names[0]);
        Assert.All(names.Skip(1).Take(2), name => Assert.Matches(@"^Model\.[0-9a-f]{32}\.g\.cs$", name));
        Assert.StartsWith("模型.", names[3]);
        var reordered = Run(source.Replace("namespace A", "namespace Temp").Replace("namespace B", "namespace A").Replace("namespace Temp", "namespace B"));
        Assert.Equal(names.OrderBy(n => n), reordered.Results.Single().GeneratedSources.Select(s => s.HintName).OrderBy(n => n));
        Assert.Equal(names, Run(source).Results.Single().GeneratedSources.Select(s => s.HintName).ToArray());
    }

    [Theory]
    [InlineData("public class Base { public virtual int Value {get;set;} } [XmlWeaveRoot] public class Model : Base { public override int Value {get;set;} }")]
    [InlineData("[XmlWeaveRoot] internal class Model { public int Value {get;set;} }")]
    public void SupportedAccessibilityAndOverridesCompile(string source)
    {
        GeneratorDriver driver = CSharpGeneratorDriver.Create(new XmlWeaveGenerator().AsSourceGenerator());
        driver.RunGeneratorsAndUpdateCompilation(Compilation("using XmlWeave; " + source), out var output, out var errors);
        Assert.Empty(errors.Where(d => d.Severity == DiagnosticSeverity.Error));
        Assert.Empty(output.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error));
    }

    [Fact]
    public void SerializerNameCollisionIsDiagnosed()
    {
        var result = Run("using XmlWeave; [XmlWeaveRoot] public class Model {} public class ModelXmlSerializer {}");
        Assert.Contains(result.Diagnostics, d => d.Id == "XW001" && d.GetMessage().Contains("名称与现有类型冲突"));
    }

    [Fact]
    public void GeneratedFastPathUsesBuffersRatherThanXmlTrees()
    {
        var result = Run("using XmlWeave; [XmlWeaveRoot] public class Model { public int Value {get;set;} }");
        var source = Assert.Single(result.GeneratedTrees).GetText().ToString();
        Assert.Contains("PipeWriter", source);
        Assert.Contains("PipeReader", source);
        Assert.Contains("ReadOnlySpan<char>", source);
        Assert.Contains("WriteState", source);
        Assert.Contains("ReadState", source);
        Assert.DoesNotContain("XElement", source);
        Assert.DoesNotContain("XmlWeaveDocument", source);
        Assert.DoesNotContain("HashSet", source);
    }

    [Fact]
    public void UnmarkedModelsGenerateNothing() => Assert.Empty(Run("public class Model { public int Value {get;set;} }").GeneratedTrees);

    private static GeneratorDriverRunResult Run(string source)
    {
        GeneratorDriver driver = CSharpGeneratorDriver.Create(new XmlWeaveGenerator().AsSourceGenerator());
        return driver.RunGenerators(Compilation(source)).GetRunResult();
    }

    private static CSharpCompilation Compilation(string source)
    {
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Select(path => MetadataReference.CreateFromFile(path)).ToList();
        references.Add(MetadataReference.CreateFromFile(typeof(XmlWeaveRootAttribute).Assembly.Location));
        return CSharpCompilation.Create("GeneratedTest", new[] { CSharpSyntaxTree.ParseText(source) }, references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
    }
}
