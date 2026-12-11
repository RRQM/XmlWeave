using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO.Pipelines;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using Xunit;

namespace XmlWeave.Tests;

[XmlWeaveRoot]
public class CollectionsModel
{
    public List<int>? NullList { get; set; }
    public Child?[]? NullArray { get; set; }
    public Dictionary<int, List<Child?>> Map { get; set; } = new();
    public List<Dictionary<string, int?[]?>> Nested { get; set; } = new();
}

public class ContractTests
{
    [Fact]
    public async Task DenseUnicodeWithSplitCodepointsAndForbiddenNoncharactersIsHandled()
    {
        string text = string.Concat(Enumerable.Repeat("中文😀𐀀", 10000));
        foreach (int chunkSize in new[] { 7, 4096, 32768 })
        {
            string actual = await TestPipes.Parse("<r>" + text + "</r>", async input =>
            {
                var result = new StringBuilder();
                await foreach (var chunk in XmlWeaveSerializer.ReadTextAsync(input, "r", new() { TextChunkCharacters = 9 })) result.Append(chunk.Span);
                return result.ToString();
            }, chunkSize);
            Assert.Equal(text, actual);
        }
        foreach (string invalid in new[] { "中文\ufffe", "😀\uffff" })
        {
            await Assert.ThrowsAsync<XmlWeaveException>(() => TestPipes.Parse("<r>" + invalid + "</r>", async input => { using var reader = new XmlWeaveReader(input); while (await reader.ReadAsync()) { } return 0; }));
        }
        await Assert.ThrowsAsync<XmlWeaveException>(() => TestPipes.Serialize(async output => { using var writer = new XmlWeaveWriter(output); writer.StartElement("r"); writer.Text(text + "\ud800"); await writer.DrainAsync(); }));
    }
    [Fact]
    public async Task SeededXmlValuesMatchFrameworkNormalization()
    {
        var random = new Random(12345);
        string[] parts = { "\r\n", "\r", "\n", "\t", "中文", "😀", "𐀀", "<", ">", "&", "'", "\"", "]", "]]>", "a", " " };
        for (int n = 0; n < 100; n++)
        {
            string value = string.Concat(Enumerable.Range(0, 100).Select(_ => parts[random.Next(parts.Length)]));
            string xml = new XElement("r", new XAttribute("a", value), new XText(value)).ToString(SaveOptions.DisableFormatting);
            XElement expected = XElement.Parse(xml, LoadOptions.PreserveWhitespace);
            var actual = await TestPipes.Parse(xml, async input =>
            {
                using var r = new XmlWeaveReader(input, new() { TextChunkCharacters = 8 });
                var a = new StringBuilder(); var t = new StringBuilder();
                while (await r.ReadAsync()) { if (r.Token == XmlWeaveToken.AttributeValue) a.Append(r.Value.Span); if (r.Token == XmlWeaveToken.Text) t.Append(r.Value.Span); }
                return (Attribute: a.ToString(), Text: t.ToString());
            }, random.Next(1, 32));
            Assert.Equal(expected.Attribute("a")!.Value, actual.Attribute); Assert.Equal(expected.Value, actual.Text);
        }
    }
    [Fact]
    public async Task NamesAndNamespacesSurviveImmediatelyRecycledInputBuffers()
    {
        string xml = "<CollectionsModel xmlns:p='urn:xmlweave:null'><NullList p:nil='true'/><NullArray/><Map><Entry><Key>42</Key><Value><Item Value='7'><Next p:nil='true'/></Item></Value></Entry></Map><Nested/></CollectionsModel>";
        var input = new RecyclingReader(Encoding.UTF8.GetBytes(xml));
        var model = await CollectionsModelXmlSerializer.DeserializeAsync(input);
        Assert.Null(model.NullList); Assert.Equal(7, model.Map[42][0]!.Value);
        Assert.Equal((Encoding.UTF8.GetByteCount(xml) + 6) / 7, input.Reads);
    }
    [Fact]
    public async Task NullMetadataAndSplitUnicodeDoNotUseTheScalarValueLimit()
    {
        var sink = new CountingPipeWriter();
        using var writer = new XmlWeaveWriter(sink, new() { MaxScalarCharacters = 1 });
        writer.NullElement("r"); await writer.FlushAsync();
        Assert.True(sink.Count > 10);
        static async IAsyncEnumerable<ReadOnlyMemory<char>> Chunks() { yield return "\ud83d".AsMemory(); await Task.Yield(); yield return "\ude00".AsMemory(); }
        string xml = await TestPipes.Serialize(w => XmlWeaveSerializer.WriteTextAsync(w, "r", Chunks(), new() { MaxScalarCharacters = 1 }));
        Assert.Equal("😀", XElement.Parse(xml).Value);
    }
    [Fact]
    public async Task MoreThan64MembersAreTrackedIndependently()
    {
        string attrs = string.Join(" ", Enumerable.Range(0, 70).Select(i => $"P{i}='{i}'"));
        var value = await TestPipes.Parse("<WideModel " + attrs + "/>", r => WideModelXmlSerializer.DeserializeAsync(r), 1);
        Assert.Equal(69, value.P69); Assert.Equal(64, value.P64);
        await Assert.ThrowsAsync<XmlWeaveException>(() => TestPipes.Parse("<WideModel " + attrs.Replace("P65='65'", "") + "/>", r => WideModelXmlSerializer.DeserializeAsync(r)));
    }
    [Fact]
    public async Task NestedCollectionsAndNullArraysRoundTrip()
    {
        var model = new CollectionsModel
        {
            Map = new() { [42] = new() { null, new() { Value = 7 } } },
            Nested = new() { new() { ["empty"] = Array.Empty<int?>(), ["null"] = null, ["values"] = new int?[] { null, 42 } } }
        };
        string xml = await TestPipes.Serialize(w => CollectionsModelXmlSerializer.SerializeAsync(w, model));
        var copy = await TestPipes.Parse(xml, r => CollectionsModelXmlSerializer.DeserializeAsync(r), 1);
        Assert.Null(copy.NullArray); Assert.Null(copy.NullList); Assert.Null(copy.Map[42][0]); Assert.Equal(7, copy.Map[42][1]!.Value);
        Assert.Empty(copy.Nested[0]["empty"]!); Assert.Null(copy.Nested[0]["null"]); Assert.Equal(new int?[] { null, 42 }, copy.Nested[0]["values"]);
    }
    [Fact]
    public async Task PooledStructuralStacksGrowAndAreReusableAfterFailures()
    {
        var model = PipelineTests.Make(); model.Child = new(); Child current = model.Child;
        for (int i = 0; i < 70; i++) { current.Next = new() { Value = i }; current = current.Next; }
        var options = new XmlWeaveOptions { MaxDepth = 160, MaxMetadataCharacters = 100000 };
        string xml = await TestPipes.Serialize(w => DocumentModelXmlSerializer.SerializeAsync(w, model, options));
        var copy = await TestPipes.Parse(xml, r => DocumentModelXmlSerializer.DeserializeAsync(r, options));
        int depth = 0; for (current = copy.Child!; current.Next != null; current = current.Next) depth++;
        Assert.Equal(70, depth);
        await Assert.ThrowsAsync<XmlWeaveException>(() => TestPipes.Parse(xml, r => DocumentModelXmlSerializer.DeserializeAsync(r)));
        copy = await TestPipes.Parse(xml, r => DocumentModelXmlSerializer.DeserializeAsync(r, options)); Assert.NotNull(copy.Child);
    }
    [Theory]
    [InlineData("<CollectionsModel><NullList xmlns:z='urn:xmlweave:null' z:nil='true'/><NullArray xmlns:z='urn:xmlweave:null' z:nil='true'/><Map><Entry><Key>1</Key><Value/></Entry><Entry><Key>1</Key><Value/></Entry></Map><Nested/></CollectionsModel>")]
    [InlineData("<CollectionsModel><NullList/><NullArray/><Map><Entry><Key>1</Key></Entry></Map><Nested/></CollectionsModel>")]
    [InlineData("<CollectionsModel><NullList/><NullArray/><Map><Entry><Key>1</Key><Key>2</Key><Value/></Entry></Map><Nested/></CollectionsModel>")]
    [InlineData("<CollectionsModel><NullList xmlns:z='urn:wrong' z:nil='true'/><NullArray/><Map/><Nested/></CollectionsModel>")]
    [InlineData("<CollectionsModel><NullList z:nil='true' xmlns:z='urn:xmlweave:null'> </NullList><NullArray/><Map/><Nested/></CollectionsModel>")]
    [InlineData("<CollectionsModel><NullList z:nil='false' xmlns:z='urn:xmlweave:null'/><NullArray/><Map/><Nested/></CollectionsModel>")]
    public async Task DictionaryAndNilContractsAreStrict(string xml)
        => await Assert.ThrowsAsync<XmlWeaveException>(() => TestPipes.Parse(xml, r => CollectionsModelXmlSerializer.DeserializeAsync(r), 1));

    [Fact]
    public async Task NamespaceDeclarationsMayFollowNilAndAttributes()
    {
        string xml = "<CollectionsModel><NullList z:nil='true' xmlns:z='urn:xmlweave:null'/><NullArray/><Map/><Nested/></CollectionsModel>";
        var model = await TestPipes.Parse(xml, r => CollectionsModelXmlSerializer.DeserializeAsync(r), 1);
        Assert.Null(model.NullList); Assert.Empty(model.NullArray!);
    }
    [Fact]
    public async Task EarlyEnumeratorDisposalReleasesTheReadWithoutCompletingThePipe()
    {
        var pipe = new Pipe(new PipeOptions(pauseWriterThreshold: 0));
        await pipe.Writer.WriteAsync("<Items><Item Number='1' Flag='true'/><Item Number='2' Flag='false'/></Items>"u8.ToArray());
        await pipe.Writer.CompleteAsync();
        var enumerator = BufferModelXmlSerializer.DeserializeItemsAsync(pipe.Reader).GetAsyncEnumerator();
        Assert.True(await enumerator.MoveNextAsync()); await enumerator.DisposeAsync();
        ReadResult remainder = await pipe.Reader.ReadAsync(); Assert.True(remainder.Buffer.Length > 0);
        Assert.StartsWith("<Item Number='2'", Encoding.UTF8.GetString(remainder.Buffer.ToArray()));
        pipe.Reader.AdvanceTo(remainder.Buffer.End); await pipe.Reader.CompleteAsync();
    }
    [Fact]
    public async Task CancelPendingReadAndFlushResultsAreHandled()
    {
        var pipe = new Pipe();
        using (var reader = new XmlWeaveReader(pipe.Reader))
        {
            var pending = reader.ReadAsync(); pipe.Reader.CancelPendingRead();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await pending);
        }
        await pipe.Reader.CompleteAsync(); await pipe.Writer.CompleteAsync();
        pipe = new Pipe(new PipeOptions(pauseWriterThreshold: 32, resumeWriterThreshold: 16));
        using (var writer = new XmlWeaveWriter(pipe.Writer, new() { FlushThresholdBytes = 32 }))
        {
            writer.StartElement("r"); writer.Text(new string('x', 10000));
            var pending = writer.DrainAsync(); pipe.Writer.CancelPendingFlush();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await pending);
        }
        await pipe.Reader.CompleteAsync(); await pipe.Writer.CompleteAsync();
    }
    [Fact]
    public async Task DecodedTextIsReturnedBeforeAnEntityOrUtf8SequenceCompletes()
    {
        var pipe = new Pipe(new PipeOptions(pauseWriterThreshold: 0));
        await using var text = XmlWeaveSerializer.ReadTextAsync(pipe.Reader, "r").GetAsyncEnumerator();
        var first = text.MoveNextAsync().AsTask();
        await pipe.Writer.WriteAsync("<r>available&#x1F"u8.ToArray());
        Assert.True(await first.WaitAsync(TimeSpan.FromSeconds(5))); Assert.Equal("available", text.Current.ToString());
        var second = text.MoveNextAsync().AsTask(); await pipe.Writer.WriteAsync("600;</r>"u8.ToArray()); await pipe.Writer.CompleteAsync();
        Assert.True(await second); Assert.Equal("😀", text.Current.ToString()); Assert.False(await text.MoveNextAsync());
        await text.DisposeAsync(); await pipe.Reader.CompleteAsync();
    }
    [Theory]
    [InlineData("   <?xml version='1.0'?><r/>")]
    [InlineData("<?xml version='1.0'encoding='UTF-8'?><r/>")]
    [InlineData("<?xml version='1.0' standalone='maybe'?><r/>")]
    [InlineData("<r>]]</r>x")]
    public async Task InvalidDeclarationOrTrailingDataIsRejected(string xml)
        => await Assert.ThrowsAsync<XmlWeaveException>(() => TestPipes.Parse(xml, async r => { using var reader = new XmlWeaveReader(r); while (await reader.ReadAsync()) { } return 0; }, 1));
}

internal sealed class RecyclingReader(byte[] source) : PipeReader
{
    private readonly byte[] _buffer = new byte[7];
    private ReadOnlySequence<byte> _current;
    private int _position;
    private bool _outstanding;
    public int Reads;
    public override void AdvanceTo(SequencePosition consumed) => AdvanceTo(consumed, consumed);
    public override void AdvanceTo(SequencePosition consumed, SequencePosition examined)
    {
        if (!_outstanding) throw new InvalidOperationException("Unbalanced AdvanceTo.");
        _position += (int)_current.Slice(0, consumed).Length; _outstanding = false; Array.Fill(_buffer, (byte)0xff);
    }
    public override bool TryRead(out ReadResult result)
    {
        if (_outstanding) throw new InvalidOperationException("Unreleased input.");
        int count = Math.Min(_buffer.Length, source.Length - _position); source.AsSpan(_position, count).CopyTo(_buffer);
        _current = new ReadOnlySequence<byte>(_buffer.AsMemory(0, count)); _outstanding = true; Reads++;
        result = new(_current, false, _position + count == source.Length); return true;
    }
    public override ValueTask<ReadResult> ReadAsync(CancellationToken cancellationToken = default) { TryRead(out var result); return new(result); }
    public override void CancelPendingRead() { }
    public override void Complete(Exception? exception = null) { }
}
