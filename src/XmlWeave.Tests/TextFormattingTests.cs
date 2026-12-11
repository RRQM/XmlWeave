using System;
using System.IO;
using System.IO.Pipelines;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using System.Xml.Linq;
using Xunit;

namespace XmlWeave.Tests;

public sealed class TextFormattingTests
{
    private static XmlWeaveTextFormatter BodyFormatter() => new(new XmlWeaveTextFormattingOptions(element => element.NamespaceName.Length == 0 && element.Name == "Body"));

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(4096)]
    public async Task GeneratedModelsRoundTripWithOptInBodyFormatting(int chunk)
    {
        var formatter = BodyFormatter();
        var model = PipelineTests.Make();
        model.Body = "\n\t// 中文 <>&\r\nline2\rline3\n\n";
        var xml = await TestPipes.Serialize(writer => formatter.SerializeAsync(writer, model, DocumentModelXmlSerializer.SerializeAsync));
        Assert.Contains("<Body>\n\n", xml);
        var first = XElement.Parse(xml, LoadOptions.PreserveWhitespace);
        Assert.StartsWith("\n\n        ", first.Element("Body")!.Value);
        var copy = await TestPipes.Parse(xml, reader => formatter.DeserializeAsync(reader, DocumentModelXmlSerializer.DeserializeAsync), chunk);
        Assert.Equal(model.Body.Replace("\r\n", "\n").Replace('\r', '\n'), copy.Body);
        Assert.Equal(model.Script, copy.Script);
        Assert.Equal(model.Names, copy.Names);
        var repeated = await TestPipes.Serialize(writer => formatter.SerializeAsync(writer, copy, DocumentModelXmlSerializer.SerializeAsync));
        Assert.Equal(xml, repeated);
    }

    [Theory]
    [InlineData("")]
    [InlineData(" \t ")]
    [InlineData("\n\n")]
    [InlineData("\r")]
    [InlineData("\n\n        raw source\n\n    trailing")]
    [InlineData("\t<&> ]]> 😀\r\n\tsecond\n")]
    public async Task EmptyWhitespaceAndUnformattedValuesKeepTheirOwnContent(string content)
    {
        var formatter = BodyFormatter();
        var model = PipelineTests.Make();
        model.Body = content;
        var xml = await TestPipes.Serialize(writer => formatter.SerializeAsync(writer, model, DocumentModelXmlSerializer.SerializeAsync));
        var copy = await TestPipes.Parse(xml, reader => formatter.DeserializeAsync(reader, DocumentModelXmlSerializer.DeserializeAsync), 3);
        Assert.Equal(content.Replace("\r\n", "\n").Replace('\r', '\n'), copy.Body);
    }

    [Fact]
    public async Task LargeAttributesAndValuesUseBackpressureAndPreserveUnicode()
    {
        var formatter = BodyFormatter();
        var model = PipelineTests.Make();
        model.Script = new string('中', 350000) + "😀<&>\r\n";
        model.Body = new string('x', 4095) + "😀\r\n" + new string('y', 1000000);
        var xml = await TestPipes.Serialize(writer => formatter.SerializeAsync(writer, model, DocumentModelXmlSerializer.SerializeAsync));
        var copy = await TestPipes.Parse(xml, reader => formatter.DeserializeAsync(reader, DocumentModelXmlSerializer.DeserializeAsync), 32768);
        Assert.Equal(model.Script, copy.Script);
        Assert.Equal(model.Body.Replace("\r\n", "\n"), copy.Body);
    }

    [Fact]
    public void MetadataSelectionPreservesOrdinaryTextNullsCommentsAndNamespaces()
    {
        var formatter = new XmlWeaveTextFormatter(new XmlWeaveTextFormattingOptions(element =>
            element.Name == "value" && element.NamespaceName.Length == 0
            && element.Parent?.Name == "Value" && element.Parent.GetAttribute("kind") == "String"
            && element.Parent.Parent?.GetAttribute("name") == "query")
        {
            ContextAttributeNames = new[] { "kind", "name" }
        });
        var root = XElement.Parse("<Root xmlns:p='urn:xmlweave:null' xmlns:x='urn:other'><!--keep--><Item name='query'><Value kind='String'><value>first&#xD;\nsecond</value></Value></Item><Item name='ordinary'><Value kind='String'><value> \n\t </value></Value></Item><x:Body x:flag='yes'/><Body p:nil='true'/></Root>", LoadOptions.PreserveWhitespace);
        var before = root.ToString(SaveOptions.DisableFormatting);
        using var output = new MemoryStream();
        formatter.Write(output, root, preserveDocumentWhitespace: true);
        Assert.Equal(before, root.ToString(SaveOptions.DisableFormatting));
        Assert.True(output.CanWrite);
        output.Position = 0;
        var restored = XElement.Load(output, LoadOptions.PreserveWhitespace);
        formatter.RestoreText(restored);
        Assert.Equal("first\nsecond", restored.Descendants("Item").First().Element("Value")!.Element("value")!.Value);
        Assert.Equal(" \n\t ", restored.Descendants("Item").Last().Element("Value")!.Element("value")!.Value);
        Assert.Single(restored.DescendantNodes().OfType<XComment>());
        Assert.Equal("yes", restored.Element(XName.Get("Body", "urn:other"))!.Attribute(XName.Get("flag", "urn:other"))!.Value);
        Assert.Equal("true", restored.Element("Body")!.Attribute(XName.Get("nil", "urn:xmlweave:null"))!.Value);
    }

    [Fact]
    public async Task ConditionalMetadataAlsoSelectsCorrectlyInTheStreamingPath()
    {
        var formatter = new XmlWeaveTextFormatter(new XmlWeaveTextFormattingOptions(element =>
            element.Name == "value" && element.Parent?.GetAttribute("kind") == "String"
            && element.Parent.Parent?.GetAttribute("name") == "query")
        {
            ContextAttributeNames = new[] { "name", "kind" }
        });
        var xml = "<Root><Item name='query'><Value kind='String'><value>line1&#xD;line2</value></Value></Item><Item name='other'><Value kind='String'><value> &#xD; </value></Value></Item></Root>";
        using var input = new MemoryStream(Encoding.UTF8.GetBytes(xml));
        using var formatted = new MemoryStream();
        await formatter.TransformAsync(input, formatted, XmlWeaveTextFormattingMode.Format);
        Assert.True(input.CanRead);
        Assert.True(formatted.CanWrite);
        formatted.Position = 0;
        using var normalized = new MemoryStream();
        await formatter.TransformAsync(formatted, normalized, XmlWeaveTextFormattingMode.Restore);
        normalized.Position = 0;
        var root = XElement.Load(normalized, LoadOptions.PreserveWhitespace);
        Assert.Equal("line1\nline2", root.Descendants("value").First().Value);
        Assert.Equal(" \r ", root.Descendants("value").Last().Value);
    }

    [Fact]
    public async Task EarlyConsumerFailureCancelsTheOtherStageAndKeepsTheOriginalError()
    {
        var formatter = BodyFormatter();
        var xml = "<Wrong><Body>" + new string('x', 500000) + "</Body></Wrong>";
        var error = await Assert.ThrowsAsync<XmlWeaveException>(() => TestPipes.Parse(xml,
            reader => formatter.DeserializeAsync(reader, BufferModelXmlSerializer.DeserializeAsync)));
        Assert.Contains("Root name", error.Message);
    }

    [Fact]
    public async Task CancellationWakesPendingReadsAndBlockedOutputFlushes()
    {
        var formatter = BodyFormatter();
        var input = new Pipe();
        using var readCancellation = new CancellationTokenSource();
        var reading = formatter.DeserializeAsync(input.Reader, BufferModelXmlSerializer.DeserializeAsync,
            cancellationToken: readCancellation.Token).AsTask();
        readCancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await reading.WaitAsync(TimeSpan.FromSeconds(5)));
        await input.Reader.CompleteAsync();
        await input.Writer.CompleteAsync();
        var output = new Pipe(new PipeOptions(pauseWriterThreshold: 64, resumeWriterThreshold: 32));
        using var writeCancellation = new CancellationTokenSource();
        var model = PipelineTests.Make();
        model.Body = new string('x', 200000);
        var writing = formatter.SerializeAsync(output.Writer, model, DocumentModelXmlSerializer.SerializeAsync,
            cancellationToken: writeCancellation.Token).AsTask();
        var pendingOutput = await output.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(pendingOutput.Buffer.Length > 0);
        output.Reader.AdvanceTo(pendingOutput.Buffer.Start, pendingOutput.Buffer.End);
        Assert.False(writing.IsCompleted);
        writeCancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await writing.WaitAsync(TimeSpan.FromSeconds(5)));
        await output.Reader.CompleteAsync();
        await output.Writer.CompleteAsync();
    }

    [Fact]
    public async Task CallerOwnedOutputPipeIsNotCompleted()
    {
        var formatter = BodyFormatter();
        var output = new CountingPipeWriter();
        await formatter.SerializeAsync(output, PipelineTests.Make(), DocumentModelXmlSerializer.SerializeAsync);
        Assert.False(output.Completed);
        Assert.True(output.Count > 0);
    }

    [Fact]
    public async Task OneFormattingPolicySupportsConcurrentSessions()
    {
        var formatter = BodyFormatter();
        var sessions = Enumerable.Range(0, 20).Select(async index =>
        {
            var model = PipelineTests.Make();
            model.Body = "session " + index + "\r\nvalue";
            var xml = await TestPipes.Serialize(writer => formatter.SerializeAsync(writer, model, DocumentModelXmlSerializer.SerializeAsync));
            var copy = await TestPipes.Parse(xml, reader => formatter.DeserializeAsync(reader, DocumentModelXmlSerializer.DeserializeAsync), 3);
            Assert.Equal("session " + index + "\nvalue", copy.Body);
        });
        await Task.WhenAll(sessions);
    }

    [Fact]
    public async Task ContextLimitsApplyToRequestedMetadataInsteadOfDocumentLength()
    {
        var formatter = new XmlWeaveTextFormatter(new XmlWeaveTextFormattingOptions(_ => false)
        {
            ContextAttributeNames = new[] { "kind" }, MaxContextAttributeCharacters = 8
        });
        using var input = new MemoryStream(Encoding.UTF8.GetBytes("<r ordinary='" + new string('x', 100000) + "' kind='too-long-value'/>"));
        using var output = new MemoryStream();
        await Assert.ThrowsAsync<InvalidDataException>(async () => await formatter.TransformAsync(input, output, XmlWeaveTextFormattingMode.Restore));
        Assert.Throws<ArgumentException>(() => new XmlWeaveTextFormatter(new XmlWeaveTextFormattingOptions(_ => true) { IndentChars = "x" }));
    }

    [Theory]
    [InlineData("<!DOCTYPE Root [<!ENTITY external SYSTEM 'file:///secret'>]><Root><Body>&external;</Body></Root>")]
    [InlineData("<Root/><Other/>")]
    public async Task FormattingRetainsXmlValidation(string xml)
    {
        var formatter = BodyFormatter();
        using var input = new MemoryStream(Encoding.UTF8.GetBytes(xml));
        using var output = new MemoryStream();
        await Assert.ThrowsAsync<XmlException>(async () => await formatter.TransformAsync(input, output, XmlWeaveTextFormattingMode.Restore));
        Assert.True(input.CanRead);
        Assert.True(output.CanWrite);
    }
}
