using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipelines;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using Xunit;

namespace XmlWeave.Tests;

public class BaseModel { public int Inherited { get; set; } }
[XmlWeaveRoot(Name = "Document")]
public class DocumentModel : BaseModel
{
    public string Script { get; set; } = "";
    public string? Optional { get; set; }
    public decimal Amount { get; set; }
    public int? Count { get; set; }
    public Mode Mode { get; set; }
    public DateTime Timestamp { get; set; }
    public Guid Id { get; set; }
    [XmlWeaveMember(Representation = XmlWeaveRepresentation.Element)]
    public string Body { get; set; } = "";
    public List<string?> Names { get; set; } = new();
    public int?[] Values { get; set; } = Array.Empty<int?>();
    public Dictionary<string, Child?> Lookup { get; set; } = new();
    public Child? Child { get; set; }
    public Converted Converted { get; set; } = new();
    [XmlWeaveIgnore] public object? Ignored { get; set; }
}
public enum Mode : ulong { Huge = ulong.MaxValue }
public class Child { public int Value { get; set; } public Child? Next { get; set; } }
public class DerivedChild : Child { public string Extra { get; set; } = ""; }
[XmlWeaveConverter(typeof(ConvertedConverter))]
public class Converted { public string Value { get; set; } = ""; }
public class ConvertedConverter : IXmlWeaveConverter<Converted>
{
    public bool TryFormat(Converted value, Span<char> destination, out int written)
    { written = value.Value.Length; return value.Value.AsSpan().TryCopyTo(destination); }
    public Converted Parse(ReadOnlySpan<char> value) => new() { Value = value.ToString() };
}
[XmlWeaveRoot]
public class BufferModel { public int Number { get; set; } public bool Flag { get; set; } }
[XmlWeaveRoot]
public class ScalarsModel
{
    public bool Boolean { get; set; } public byte Byte { get; set; } public sbyte SByte { get; set; }
    public short Int16 { get; set; } public ushort UInt16 { get; set; } public int Int32 { get; set; }
    public uint UInt32 { get; set; } public long Int64 { get; set; } public ulong UInt64 { get; set; }
    public float Single { get; set; } public double Double { get; set; } public char Character { get; set; }
    public DateTimeOffset Offset { get; set; } public DateOnly Date { get; set; } public TimeOnly Time { get; set; }
    public TimeSpan Duration { get; set; }
}

public class PipelineTests
{
    internal static DocumentModel Make() => new()
    {
        Script = "第一行\r\n第二行\r第三行\n\t<&>\"' 😀", Body = "\r\n\r\t\n<&>", Amount = 123.456m,
        Mode = Mode.Huge, Timestamp = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc),
        Id = Guid.Parse("4a067c17-e38a-4b3a-964f-d84106186265"), Inherited = 7,
        Names = new() { null, "", "\r\n\t" }, Values = new int?[] { null, 0, int.MaxValue },
        Lookup = new() { ["\r\n\t<&>"] = new Child { Value = 42 }, [""] = null },
        Converted = new() { Value = "custom\r\n\t<&>" }
    };
    [Theory]
    [InlineData(1)] [InlineData(2)] [InlineData(3)] [InlineData(7)] [InlineData(16)] [InlineData(4096)]
    public async Task ModelsRoundTripWithRealAsyncFragmentation(int chunk)
    {
        DocumentModel model = Make();
        string xml = await TestPipes.Serialize(w => DocumentModelXmlSerializer.SerializeAsync(w, model));
        DocumentModel copy = await TestPipes.Parse(xml, r => DocumentModelXmlSerializer.DeserializeAsync(r), chunk);
        Assert.Equal(model.Script, copy.Script); Assert.Equal(model.Body, copy.Body);
        Assert.Null(copy.Optional); Assert.Null(copy.Count); Assert.Null(copy.Child);
        Assert.Equal(model.Amount, copy.Amount); Assert.Equal(model.Mode, copy.Mode);
        Assert.Equal(model.Timestamp, copy.Timestamp); Assert.Equal(model.Timestamp.Kind, copy.Timestamp.Kind);
        Assert.Equal(model.Id, copy.Id); Assert.Equal(model.Inherited, copy.Inherited);
        Assert.Equal(model.Names, copy.Names); Assert.Equal(model.Values, copy.Values);
        Assert.Equal(42, copy.Lookup["\r\n\t<&>"]!.Value); Assert.Null(copy.Lookup[""]);
        Assert.Equal(model.Converted.Value, copy.Converted.Value);
        Assert.Null(XElement.Parse(xml).Attribute("Optional"));
    }
    [Fact]
    public async Task EveryByteBoundaryInSegmentedSequenceIsHandled()
    {
        string xml = "\uFEFF<?xml version='1.0' encoding='UTF-8'?><!--😀--><r a='a&#x1F600;&amp;\r\n\t'>中😀<![CDATA[<&>]]>\r\nx</r><?done?>";
        byte[] bytes = Encoding.UTF8.GetBytes(xml);
        for (int split = 1; split < bytes.Length; split++)
        {
            var first = new Segment(bytes.AsMemory(0, split)); var last = first.Add(bytes.AsMemory(split));
            var input = new SequencePipeReader(new ReadOnlySequence<byte>(first, 0, last, last.Memory.Length));
            using var reader = new XmlWeaveReader(input, new() { TextChunkCharacters = 8 });
            var attribute = new StringBuilder(); var text = new StringBuilder();
            while (await reader.ReadAsync())
            {
                if (reader.Token == XmlWeaveToken.AttributeValue) attribute.Append(reader.Value.Span);
                if (reader.Token == XmlWeaveToken.Text) text.Append(reader.Value.Span);
            }
            Assert.Equal("a😀&  ", attribute.ToString()); Assert.Equal("中😀<&>\nx", text.ToString());
        }
    }
    [Fact]
    public async Task AllBuiltInScalarModelsRoundTrip()
    {
        var model = new ScalarsModel
        {
            Boolean = true, Byte = byte.MaxValue, SByte = sbyte.MinValue, Int16 = short.MinValue, UInt16 = ushort.MaxValue,
            Int32 = int.MinValue, UInt32 = uint.MaxValue, Int64 = long.MinValue, UInt64 = ulong.MaxValue,
            Single = float.NaN, Double = double.PositiveInfinity, Character = '\0',
            Offset = new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.FromHours(8)), Date = new(2026, 1, 2),
            Time = new TimeOnly(3, 4, 5).Add(TimeSpan.FromTicks(123)), Duration = TimeSpan.MinValue
        };
        string xml = await TestPipes.Serialize(w => ScalarsModelXmlSerializer.SerializeAsync(w, model));
        var copy = await TestPipes.Parse(xml, r => ScalarsModelXmlSerializer.DeserializeAsync(r), 1);
        Assert.Equal(xml, await TestPipes.Serialize(w => ScalarsModelXmlSerializer.SerializeAsync(w, copy)));
    }
    [Theory]
    [InlineData(false, false, false)] [InlineData(true, false, false)] [InlineData(false, true, false)]
    [InlineData(false, false, true)] [InlineData(true, true, true)]
    public async Task FormattingPreservesValuesAndCountsOutput(bool elements, bool indent, bool attributes)
    {
        var options = new XmlWeaveOptions { NewLineOnElements = elements, Indent = indent, NewLineOnAttributes = attributes, NewLineChars = "\r\n" };
        string xml = await TestPipes.Serialize(w => DocumentModelXmlSerializer.SerializeAsync(w, Make(), options));
        var copy = await TestPipes.Parse(xml, r => DocumentModelXmlSerializer.DeserializeAsync(r), 2);
        Assert.Equal(Make().Body, copy.Body); Assert.Equal(Make().Script, copy.Script);
        await Assert.ThrowsAsync<XmlWeaveException>(() => TestPipes.Serialize(w => DocumentModelXmlSerializer.SerializeAsync(w, Make(), new() { MaxCharacters = xml.Length - 1, NewLineOnElements = elements, Indent = indent, NewLineOnAttributes = attributes, NewLineChars = "\r\n" })));
    }
    [Theory]
    [InlineData("<BufferModel Number='1' Flag='true' unknown='x'/>")]
    [InlineData("<BufferModel Number='1' Number='2' Flag='true'/>")]
    [InlineData("<BufferModel Flag='true'/>")]
    [InlineData("<BufferModel Number='1' Flag='true'><Unknown/></BufferModel>")]
    [InlineData("<BufferModel Number='1' Flag='True'/>")]
    [InlineData("<BufferModel Number='2147483648' Flag='true'/>")]
    [InlineData("<BufferModel Number='1' Flag='true'>x</BufferModel>")]
    [InlineData("<BufferModel xmlns='urn:other' Number='1' Flag='true'/>")]
    [InlineData("<BufferModel xmlns:p='urn:xmlweave:null' p:nil='true'/>")]
    public async Task InvalidModelContractsAreRejected(string xml)
        => await Assert.ThrowsAsync<XmlWeaveException>(() => TestPipes.Parse(xml, r => BufferModelXmlSerializer.DeserializeAsync(r), 1));

    [Theory]
    [InlineData("")] [InlineData("<r>")] [InlineData("<r a='x")] [InlineData("<r a='x' a='y'/>")]
    [InlineData("<r></x>")] [InlineData("<r/><x/>")] [InlineData("x<r/>")] [InlineData("<r/>x")]
    [InlineData("<!DOCTYPE r><r/>")] [InlineData("<!ENTITY a 'x'><r/>")]
    [InlineData("<r>&unknown;</r>")] [InlineData("<r>&#0;</r>")] [InlineData("<r>&#xD800;</r>")]
    [InlineData("<r>&#x110000;</r>")] [InlineData("<r>&#;</r>")] [InlineData("<r>&#x;</r>")]
    [InlineData("<r>]]></r>")] [InlineData("<r><!--a--b--></r>")] [InlineData("<r><!--a---></r>")]
    [InlineData("<r><![CDATA[unterminated</r>")] [InlineData("<![CDATA[x]]><r/>")]
    [InlineData("<r a='<'/>")] [InlineData("<r a=x/>")] [InlineData("<r a='x'b='y'/>")]
    [InlineData("<p:r/>")] [InlineData("<r p:a='x'/>")] [InlineData("<r xmlns:p=''/>")]
    [InlineData("<r xmlns:xml='wrong'/>")] [InlineData("<r xmlns:p='http://www.w3.org/XML/1998/namespace'/>")]
    [InlineData("<r xmlns:xmlns='x'/>")] [InlineData("<r xmlns='http://www.w3.org/2000/xmlns/'/>")]
    [InlineData("<r xmlns:a='urn:x' xmlns:b='urn:x' a:x='1' b:x='2'/>")]
    [InlineData("<:r/>")] [InlineData("<r:/>")] [InlineData("<r:a:b/>")] [InlineData("<r:1/>")]
    [InlineData("<1r/>")] [InlineData("<r>\u0001</r>")]
    [InlineData(" <?xml version='1.0'?><r/>")] [InlineData("<r/><?xml version='1.0'?>")]
    [InlineData("<?XML version='1.0'?><r/>")] [InlineData("<?xml version='1.1'?><r/>")]
    [InlineData("<?xml version='1.0' encoding='UTF-16'?><r/>")]
    public async Task MalformedXmlIsRejectedAcrossAsyncReads(string xml)
        => await Assert.ThrowsAsync<XmlWeaveException>(() => TestPipes.Parse(xml, Consume, 1));

    [Theory]
    [InlineData("<?xml version='1.0'?><r/>")]
    [InlineData("\uFEFF<?xml version='1.0' encoding='uTf-8' standalone='yes'?><r/>")]
    [InlineData("<?pi data?><!--a--><r xmlns:p='urn:a'><p:s p:x='x'/></r>")]
    [InlineData("<r a='' b='&#000000000000000000000000000000000000000000065;'>x&amp;y</r>")]
    public async Task ValidXmlAndNamespacesAreAccepted(string xml) => await TestPipes.Parse(xml, Consume, 1);

    [Fact]
    public async Task InvalidUtf8AndTruncatedCodepointsAreRejected()
    {
        foreach (byte[] bytes in new[] { new byte[] { 0xff }, new byte[] { 0xc0, 0x80 }, new byte[] { 0xe0, 0x80, 0x80 }, new byte[] { 0xed, 0xa0, 0x80 }, new byte[] { 0xf4, 0x90, 0x80, 0x80 }, new byte[] { 0xe4, 0xb8 } })
        {
            using var r = new XmlWeaveReader(new SequencePipeReader(new ReadOnlySequence<byte>(bytes)));
            await Assert.ThrowsAsync<XmlWeaveException>(async () => { while (await r.ReadAsync()) { } });
            byte[] inner = "<r>"u8.ToArray().Concat(bytes).Concat("</r>"u8.ToArray()).ToArray();
            using var inside = new XmlWeaveReader(new SequencePipeReader(new ReadOnlySequence<byte>(inner)));
            await Assert.ThrowsAsync<XmlWeaveException>(async () => { while (await inside.ReadAsync()) { } });
        }
    }
    [Fact]
    public async Task MetadataDepthAndValueLimitsAreIndependentOfDocumentLength()
    {
        await Assert.ThrowsAsync<XmlWeaveException>(() => TestPipes.Parse("<r><s/></r>", r => Consume(r, new() { MaxDepth = 1 })));
        await Assert.ThrowsAsync<XmlWeaveException>(() => TestPipes.Parse("<long/>", r => Consume(r, new() { MaxNameCharacters = 3 })));
        await Assert.ThrowsAsync<XmlWeaveException>(() => TestPipes.Parse("<r a='1' b='2'/>", r => Consume(r, new() { MaxAttributesPerElement = 1 })));
        await Assert.ThrowsAsync<XmlWeaveException>(() => TestPipes.Parse("<r xmlns='123456789'/>", r => Consume(r, new() { MaxNameCharacters = 8, MaxMetadataCharacters = 8 })));
        await Assert.ThrowsAsync<XmlWeaveException>(() => TestPipes.Parse("<BufferModel Number='12345' Flag='true'/>", r => BufferModelXmlSerializer.DeserializeAsync(r, new() { MaxScalarCharacters = 4 })));
        var options = new XmlWeaveOptions { MaxValueCharacters = 8, TextChunkCharacters = 8 };
        long count = await TestPipes.Parse("<r>" + new string('x', 100000) + "</r>", async r => { long n = 0; await foreach (var chunk in XmlWeaveSerializer.ReadTextAsync(r, "r", options)) { Assert.InRange(chunk.Length, 1, 8); n += chunk.Length; } return n; });
        Assert.Equal(100000, count);
    }
    [Fact]
    public async Task WriterRejectsCyclesPolymorphismAndInvalidText()
    {
        var m = Make(); m.Child = new DerivedChild();
        await Assert.ThrowsAsync<XmlWeaveException>(() => TestPipes.Serialize(w => DocumentModelXmlSerializer.SerializeAsync(w, m)));
        m.Child = new Child(); m.Child.Next = m.Child;
        await Assert.ThrowsAsync<XmlWeaveException>(() => TestPipes.Serialize(w => DocumentModelXmlSerializer.SerializeAsync(w, m)));
        m.Child = null; m.Body = "\ud800";
        await Assert.ThrowsAsync<XmlWeaveException>(() => TestPipes.Serialize(w => DocumentModelXmlSerializer.SerializeAsync(w, m)));
        m.Body = "ok"; m.Lookup = new(StringComparer.OrdinalIgnoreCase);
        await Assert.ThrowsAsync<XmlWeaveException>(() => TestPipes.Serialize(w => DocumentModelXmlSerializer.SerializeAsync(w, m)));
    }
    [Fact]
    public async Task MillionCharacterAttributeAndElementDoNotRequireFullInputBuffer()
    {
        var m = Make(); m.Script = new string('中', 350000) + "😀<&>"; m.Body = new string('x', 1000000);
        string xml = await TestPipes.Serialize(w => DocumentModelXmlSerializer.SerializeAsync(w, m, new() { FlushThresholdBytes = 128 }));
        var copy = await TestPipes.Parse(xml, r => DocumentModelXmlSerializer.DeserializeAsync(r), 32768);
        Assert.Equal(m.Script, copy.Script); Assert.Equal(m.Body, copy.Body);
    }
    [Fact]
    public async Task ItemsAreDeliveredBeforeTheContainerCompletes()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var pipe = new Pipe(new PipeOptions(pauseWriterThreshold: 128, resumeWriterThreshold: 64));
        await using var items = BufferModelXmlSerializer.DeserializeItemsAsync(pipe.Reader, cancellationToken: cts.Token).GetAsyncEnumerator();
        Task<bool> first = items.MoveNextAsync().AsTask();
        await pipe.Writer.WriteAsync("<Items><Item Number='1' Flag='true'/>"u8.ToArray(), cts.Token);
        Assert.True(await first.WaitAsync(cts.Token)); Assert.Equal(1, items.Current.Number);
        Task<bool> second = items.MoveNextAsync().AsTask(); Assert.False(second.IsCompleted);
        await pipe.Writer.WriteAsync("<Item Number='2' Flag='false'/></Items>"u8.ToArray(), cts.Token); await pipe.Writer.CompleteAsync();
        Assert.True(await second.WaitAsync(cts.Token)); Assert.Equal(2, items.Current.Number);
        Assert.False(await items.MoveNextAsync()); await items.DisposeAsync(); await pipe.Reader.CompleteAsync();
    }
    [Fact]
    public async Task LazyItemProducerAndConsumerShareBoundedBackpressure()
    {
        const int total = 10000; var pipe = new Pipe(new PipeOptions(pauseWriterThreshold: 128, resumeWriterThreshold: 64));
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        Task writing = Write(); int count = 0;
        await foreach (var item in BufferModelXmlSerializer.DeserializeItemsAsync(pipe.Reader, cancellationToken: cts.Token)) Assert.Equal(count++, item.Number);
        await pipe.Reader.CompleteAsync(); await writing; Assert.Equal(total, count);
        async Task Write() { try { await BufferModelXmlSerializer.SerializeItemsAsync(pipe.Writer, Items(), options: new() { FlushThresholdBytes = 64 }, cancellationToken: cts.Token); } finally { await pipe.Writer.CompleteAsync(); } }
        static async IAsyncEnumerable<BufferModel> Items() { for (int i = 0; i < total; i++) { yield return new() { Number = i, Flag = true }; if ((i & 255) == 0) await Task.Yield(); } }
    }
    [Fact]
    public async Task TextProducerMaySplitSurrogatesAndUsesBackpressureInsideOneValue()
    {
        var pipe = new Pipe(new PipeOptions(pauseWriterThreshold: 64, resumeWriterThreshold: 32));
        Task writing = Write(); var text = new StringBuilder();
        await foreach (var chunk in XmlWeaveSerializer.ReadTextAsync(pipe.Reader, "Text", new() { TextChunkCharacters = 8 })) text.Append(chunk.Span);
        await pipe.Reader.CompleteAsync(); await writing; Assert.Equal("😀" + new string('&', 10000), text.ToString());
        async Task Write() { try { await XmlWeaveSerializer.WriteTextAsync(pipe.Writer, "Text", Chunks(), new() { FlushThresholdBytes = 32 }); } finally { await pipe.Writer.CompleteAsync(); } }
        static async IAsyncEnumerable<ReadOnlyMemory<char>> Chunks() { yield return "\ud83d".AsMemory(); await Task.Yield(); yield return ReadOnlyMemory<char>.Empty; yield return "\ude00".AsMemory(); yield return new string('&', 10000).AsMemory(); }
    }
    [Fact]
    public async Task CancellationWorksForPendingReadsAndPendingFlushes()
    {
        var pipe = new Pipe(); using var cts = new CancellationTokenSource();
        using (var r = new XmlWeaveReader(pipe.Reader))
        { var pending = r.ReadAsync(cts.Token); Assert.False(pending.IsCompleted); cts.Cancel(); await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await pending); }
        await pipe.Reader.CompleteAsync(); await pipe.Writer.CompleteAsync();
        pipe = new Pipe(new PipeOptions(pauseWriterThreshold: 32, resumeWriterThreshold: 16)); using var writeCts = new CancellationTokenSource();
        using (var w = new XmlWeaveWriter(pipe.Writer, new() { FlushThresholdBytes = 32 }))
        { w.StartElement("r"); w.Text(new string('x', 100000)); var pending = w.DrainAsync(writeCts.Token); Assert.False(pending.IsCompleted); writeCts.Cancel(); await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await pending); }
        await pipe.Reader.CompleteAsync(); await pipe.Writer.CompleteAsync();
    }
    [Fact]
    public async Task ReaderCompletionStopsWritingAndBorrowedPipesStayOpen()
    {
        var pipe = new Pipe(); await pipe.Reader.CompleteAsync();
        await Assert.ThrowsAsync<IOException>(async () => await BufferModelXmlSerializer.SerializeAsync(pipe.Writer, new())); await pipe.Writer.CompleteAsync();
        var sink = new CountingPipeWriter(); await BufferModelXmlSerializer.SerializeAsync(sink, new()); Assert.False(sink.Completed);
        var input = new SequencePipeReader(new ReadOnlySequence<byte>("<BufferModel Number='1' Flag='true'/>"u8.ToArray()));
        await BufferModelXmlSerializer.DeserializeAsync(input); Assert.False(input.Completed); Assert.True(input.Advanced);
    }
    [Fact]
    public async Task ErrorsCarryPathAndIncrementalLinePosition()
    {
        var error = await Assert.ThrowsAsync<XmlWeaveException>(() => TestPipes.Parse("<r>\r\n<s>\r\n&#0;</s></r>", Consume, 1));
        Assert.Equal("/r/s", error.Path); Assert.Equal(3, error.Line); Assert.True(error.Column > 1);
    }
    private static async ValueTask<int> Consume(PipeReader input) => await Consume(input, null);
    private static async ValueTask<int> Consume(PipeReader input, XmlWeaveOptions? options)
    { using var r = new XmlWeaveReader(input, options); int count = 0; while (await r.ReadAsync()) count++; return count; }
}

internal static class TestPipes
{
    public static async Task<T> Parse<T>(string xml, Func<PipeReader, ValueTask<T>> read, int chunk = 4096)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(xml); var pipe = new Pipe(new PipeOptions(pauseWriterThreshold: 65536, resumeWriterThreshold: 32768));
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30)); Task writing = Feed();
        try { return await read(pipe.Reader).AsTask().WaitAsync(cts.Token); }
        finally { await pipe.Reader.CompleteAsync(); try { await writing; } catch (OperationCanceledException) { } }
        async Task Feed()
        {
            try { for (int i = 0; i < bytes.Length; i += chunk) { var result = await pipe.Writer.WriteAsync(bytes.AsMemory(i, Math.Min(chunk, bytes.Length - i)), cts.Token); if (result.IsCompleted) break; await Task.Yield(); } }
            finally { await pipe.Writer.CompleteAsync(); }
        }
    }
    public static async Task<string> Serialize(Func<PipeWriter, ValueTask> write)
    {
        var pipe = new Pipe(new PipeOptions(pauseWriterThreshold: 65536, resumeWriterThreshold: 32768)); Task<byte[]> reading = Collect();
        try { await write(pipe.Writer); }
        finally { await pipe.Writer.CompleteAsync(); }
        return Encoding.UTF8.GetString(await reading);
        async Task<byte[]> Collect()
        {
            using var stream = new MemoryStream();
            try { while (true) { var result = await pipe.Reader.ReadAsync(); foreach (var segment in result.Buffer) stream.Write(segment.Span); pipe.Reader.AdvanceTo(result.Buffer.End); if (result.IsCompleted) return stream.ToArray(); } }
            finally { await pipe.Reader.CompleteAsync(); }
        }
    }
}
internal sealed class Segment : ReadOnlySequenceSegment<byte>
{
    public Segment(ReadOnlyMemory<byte> memory) { Memory = memory; }
    public Segment Add(ReadOnlyMemory<byte> memory) { var next = new Segment(memory) { RunningIndex = RunningIndex + Memory.Length }; Next = next; return next; }
}

internal sealed class SequencePipeReader(ReadOnlySequence<byte> sequence) : PipeReader
{
    private readonly ReadOnlySequence<byte> _sequence = sequence;
    public bool Completed, Advanced;
    public override void AdvanceTo(SequencePosition consumed) => AdvanceTo(consumed, consumed);
    public override void AdvanceTo(SequencePosition consumed, SequencePosition examined) { Advanced = true; }
    public override void CancelPendingRead() { }
    public override void Complete(Exception? exception = null) => Completed = true;
    public override ValueTask<ReadResult> ReadAsync(CancellationToken cancellationToken = default) { cancellationToken.ThrowIfCancellationRequested(); return new(new ReadResult(_sequence, false, true)); }
    public override bool TryRead(out ReadResult result) { result = new(_sequence, false, true); return true; }
}
internal sealed class CountingPipeWriter : PipeWriter
{
    private byte[] _buffer = new byte[16384];
    public long Count; public bool Completed; public int Flushes; public int MaximumHint;
    public override void Advance(int bytes) => Count += bytes;
    public override Memory<byte> GetMemory(int sizeHint = 0) { MaximumHint = Math.Max(MaximumHint, sizeHint); if (sizeHint > _buffer.Length) Array.Resize(ref _buffer, sizeHint); return _buffer; }
    public override Span<byte> GetSpan(int sizeHint = 0) => GetMemory(sizeHint).Span;
    public override void CancelPendingFlush() { }
    public override void Complete(Exception? exception = null) => Completed = true;
    public override ValueTask<FlushResult> FlushAsync(CancellationToken cancellationToken = default) { cancellationToken.ThrowIfCancellationRequested(); Flushes++; return new(default(FlushResult)); }
}
