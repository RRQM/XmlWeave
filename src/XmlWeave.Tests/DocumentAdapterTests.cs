using System;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using System.Xml;
using System.Xml.Linq;
using Xunit;

namespace XmlWeave.Tests;

public sealed class DocumentAdapterTests
{
    [Fact]
    public async Task SeekableCompatibilityAdapterOwnsStagingAndKeepsCallerPipesOpen()
    {
        MemoryStream? staging = null;
        var adapter = new XmlWeaveSeekableAdapter<string>(
            (output, value, options) => XmlWeaveDocument.Write(output, new XElement("Legacy", value)),
            (input, options) => XmlWeaveDocument.ReadElement(input).Value,
            () => staging = new MemoryStream());
        var value = "中文😀\r\n" + new string('x', 100000);
        var xml = await TestPipes.Serialize(writer => adapter.SerializeAsync(writer, value));
        Assert.NotNull(staging);
        Assert.False(staging.CanRead);
        var copy = await TestPipes.Parse(xml, reader => adapter.DeserializeAsync(reader));
        Assert.Equal(value, copy);
        Assert.False(staging.CanRead);
    }

    [Fact]
    public async Task SeekableValidationFailureDoesNotWriteOrCompleteTheOutput()
    {
        var adapter = new XmlWeaveSeekableAdapter<string>(
            (output, value, options) => XmlWeaveDocument.Write(output, new XElement("Legacy", value)),
            (input, options) => throw new InvalidDataException("legacy validation failed"),
            () => new MemoryStream());
        var output = new CountingPipeWriter();
        var error = await Assert.ThrowsAsync<InvalidDataException>(async () => await adapter.SerializeAsync(output, "value"));
        Assert.Equal("legacy validation failed", error.Message);
        Assert.Equal(0, output.Count);
        Assert.False(output.Completed);
    }

    [Fact]
    public async Task GeneratedModelsAndTreesUseBoundedPipesWithoutClosingStreams()
    {
        var model = PipelineTests.Make();
        model.Body = new string('中', 250000) + "😀\r\n<&>";
        model.Script = new string('x', 200000);
        var tree = await Task.Run(() => XmlWeaveTreeSerializer.Serialize(model, DocumentModelXmlSerializer.SerializeAsync)).WaitAsync(TimeSpan.FromSeconds(10));
        var copy = await Task.Run(() => XmlWeaveTreeSerializer.Deserialize(tree, DocumentModelXmlSerializer.DeserializeAsync)).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(model.Body, copy.Body);
        Assert.Equal(model.Script, copy.Script);
        using var output = new MemoryStream();
        await XmlWeaveStreamSerializer.SerializeAsync(output, model, DocumentModelXmlSerializer.SerializeAsync);
        Assert.True(output.CanWrite);
        output.Position = 0;
        copy = await XmlWeaveStreamSerializer.DeserializeAsync(output, DocumentModelXmlSerializer.DeserializeAsync);
        Assert.True(output.CanRead);
        Assert.Equal(model.Body, copy.Body);
    }

    [Fact]
    public async Task EarlyTreeConsumerFailureWakesABlockedProducer()
    {
        var tree = new XElement("Wrong", new XElement("Body", new string('x', 500000)));
        var reading = Task.Run(() => XmlWeaveTreeSerializer.Deserialize(tree, BufferModelXmlSerializer.DeserializeAsync));
        var error = await Assert.ThrowsAsync<XmlWeaveException>(async () => await reading.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Contains("Root name", error.Message);
    }

    [Theory]
    [InlineData("<?xml version='1.0'?><r xmlns:x='urn:x' x:a='&amp;'><p>hello <b>world</b> !</p><!-- keep --></r>")]
    [InlineData("<r xml:space='preserve'> \n  <x/>\n </r>")]
    [InlineData("<r value='a&#xD;&#xA;b'>x&#xD;y<![CDATA[<raw>]]></r>")]
    public void TextFormattingPreservesDocumentValuesAndMixedContent(string text)
    {
        var original = XDocument.Parse(text);
        var pretty = XmlWeaveDocument.FormatText(text);
        var compact = XmlWeaveDocument.FormatText(pretty, indent: false);
        Assert.True(XNode.DeepEquals(original, XDocument.Parse(pretty)));
        Assert.True(XNode.DeepEquals(original, XDocument.Parse(compact)));
        XmlWeaveDocument.Validate(compact);
    }

    [Theory]
    [InlineData("")]
    [InlineData("<!--only comment-->")]
    [InlineData("<r/><second/>")]
    [InlineData("<!DOCTYPE r [<!ENTITY e SYSTEM 'file:///secret'>]><r>&e;</r>")]
    public void TextAdaptersRejectInvalidDocuments(string xml)
    {
        Assert.Throws<XmlException>(() => XmlWeaveDocument.FormatText(xml));
        Assert.Throws<XmlException>(() => XmlWeaveDocument.Validate(xml));
    }

    [Fact]
    public void SubtreeEnumerationPreservesNamespaceMetadataAndValidatesTheTail()
    {
        using var input = new MemoryStream(Encoding.UTF8.GetBytes("<doc xmlns:q='urn:q'><members><member name='A' q:flag='yes'><summary>first</summary></member><member name='B'/></members></doc>"));
        using var elements = XmlWeaveDocument.EnumerateElements(input, "member").GetEnumerator();
        Assert.True(elements.MoveNext());
        Assert.Equal("A", (string?)elements.Current.Attribute("name"));
        Assert.Equal("yes", (string?)elements.Current.Attribute(XName.Get("flag", "urn:q")));
        Assert.True(elements.MoveNext());
        Assert.Equal("B", (string?)elements.Current.Attribute("name"));
        Assert.False(elements.MoveNext());
        Assert.True(input.CanRead);
        using var invalid = new MemoryStream(Encoding.UTF8.GetBytes("<doc><member name='ok'/></doc><other/>"));
        Assert.Throws<XmlException>(() => { foreach (var element in XmlWeaveDocument.EnumerateElements(invalid, "member")) { } });
    }

    [Fact]
    public void AtomicTreeFileWriteRetainsUnchangedFilesAndPreservesOldDataOnFailure()
    {
        var path = Path.Combine(Path.GetTempPath(), "xmlweave-" + Guid.NewGuid().ToString("N") + ".xml");
        try
        {
            var tree = new XElement("Root", new XAttribute("Name", "中文😀"));
            Assert.True(XmlWeaveDocument.WriteFile(path, tree));
            File.SetLastWriteTimeUtc(path, new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc));
            Assert.False(XmlWeaveDocument.WriteFile(path, tree));
            Assert.Equal(2020, File.GetLastWriteTimeUtc(path).Year);
            Assert.Throws<ArgumentException>(() => XmlWeaveDocument.WriteFile(path, new XElement("Root", "\u0001")));
            using var input = File.OpenRead(path);
            Assert.Equal("中文😀", (string?)XmlWeaveDocument.ReadElement(input).Attribute("Name"));
            Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(path)!, Path.GetFileName(path) + ".*.saving"));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void ExplicitAttributeContractsPreserveDefaultsPrecisionAndStrictness()
    {
        var tree = new XElement("Root", new XAttribute("Value", "0.1234567890123456789012345678"), new XAttribute("Enabled", "1"));
        var map = new XmlWeaveAttributeMap(tree, writing: false);
        decimal value = 0;
        var enabled = false;
        var absent = 42;
        map.Value("Value", value, result => value = result);
        map.Value("Enabled", enabled, result => enabled = result);
        map.Value("Absent", absent, result => absent = result);
        map.Complete();
        Assert.Equal(0.1234567890123456789012345678m, value);
        Assert.True(enabled);
        Assert.Equal(42, absent);
        Assert.Throws<InvalidDataException>(() => new XmlWeaveAttributeMap(tree, false).Complete());
        Assert.Throws<InvalidDataException>(() => new XmlWeaveAttributeMap(tree, false).Required("Missing"));
        var invalid = new XmlWeaveAttributeMap(new XElement("Root", new XAttribute("Number", "NaN")), false);
        Assert.Throws<InvalidDataException>(() => invalid.Value("Number", 0d, _ => { }));
    }
}
