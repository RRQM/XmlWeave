using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipelines;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Running;
using XmlWeave;

BenchmarkSwitcher.FromAssembly(typeof(Program).Assembly).Run(args);

[XmlWeaveRoot]
public class Record
{
    public int Id { get; set; }
    public decimal Price { get; set; }
    public string Text { get; set; } = "";
}

/// <summary>Same model and XML lexical form; includes fixed per-operation session cost and owned result strings.</summary>
[MemoryDiagnoser]
public class ModelBenchmarks
{
    [Params(64, 1048576)] public int TextLength { get; set; }
    private Record _model = null!;
    private byte[] _xml = null!;
    private readonly CountingWriter _output = new();
    private readonly NullStream _null = new();
    private readonly XmlWriterSettings _settings = new() { Encoding = new UTF8Encoding(false), OmitXmlDeclaration = true, CloseOutput = false };
    [GlobalSetup]
    public void Setup()
    {
        _model = new() { Id = 42, Price = 12.34m, Text = new string('x', TextLength - 6) + "中文😀<&" };
        using var stream = new MemoryStream();
        using (var writer = XmlWriter.Create(stream, _settings)) WriteXml(writer);
        _xml = stream.ToArray();
    }
    private void WriteXml(XmlWriter writer)
    {
        writer.WriteStartElement("Record"); writer.WriteAttributeString("Id", "42"); writer.WriteAttributeString("Price", "12.34");
        writer.WriteAttributeString("Text", _model.Text); writer.WriteEndElement();
    }
    [Benchmark] public void WritePipeline() => RecordXmlSerializer.SerializeAsync(_output, _model).GetAwaiter().GetResult();
    [Benchmark] public void WriteXmlWriter() { using var writer = XmlWriter.Create(_null, _settings); WriteXml(writer); }
    [Benchmark] public Record ReadPipeline() => RecordXmlSerializer.DeserializeAsync(new Input(_xml)).GetAwaiter().GetResult();
    [Benchmark] public Record ReadXmlReader()
    {
        using var stream = new MemoryStream(_xml, false);
        using var reader = XmlReader.Create(stream, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
        reader.MoveToContent();
        return new() { Id = XmlConvert.ToInt32(reader.GetAttribute("Id")!), Price = XmlConvert.ToDecimal(reader.GetAttribute("Price")!), Text = reader.GetAttribute("Text")! };
    }
    [Benchmark] public long TokenizePipeline()
    {
        using var reader = new XmlWeaveReader(new Input(_xml));
        while (reader.ReadAsync().GetAwaiter().GetResult()) { }
        return reader.BytesConsumed;
    }
}

[MemoryDiagnoser]
public class StreamingBenchmarks
{
    [Params(1000, 100000)] public int ItemCount { get; set; }
    private readonly CountingWriter _output = new();
    private readonly Items _items = new();
    private readonly string _text = new('x', 65536);
    private readonly byte[] _textStart = "<Text>"u8.ToArray(), _textBlock = Encoding.ASCII.GetBytes(new string('x', 65536)), _textEnd = "</Text>"u8.ToArray();
    private readonly byte[] _itemsStart = "<Items>"u8.ToArray(), _item = "<Item Id='42' Price='12.34' Text='中文😀&lt;&amp;'/>"u8.ToArray(), _itemsEnd = "</Items>"u8.ToArray();
    [GlobalSetup] public void Setup() => _items.Count = ItemCount;
    [Benchmark] public void WriteItems() => RecordXmlSerializer.SerializeItemsAsync(_output, _items).GetAwaiter().GetResult();
    [Benchmark] public int ReadItems()
    {
        var input = new RepeatingInput(_itemsStart, _item, ItemCount, _itemsEnd);
        var items = RecordXmlSerializer.DeserializeItemsAsync(input).GetAsyncEnumerator(); int count = 0;
        try { while (items.MoveNextAsync().GetAwaiter().GetResult()) count++; }
        finally { items.DisposeAsync().GetAwaiter().GetResult(); }
        return count;
    }
    [Benchmark] public long Read16MiBText()
    {
        var input = new RepeatingInput(_textStart, _textBlock, 256, _textEnd);
        var chunks = XmlWeaveSerializer.ReadTextAsync(input, "Text").GetAsyncEnumerator(); long count = 0;
        try { while (chunks.MoveNextAsync().GetAwaiter().GetResult()) count += chunks.Current.Length; }
        finally { chunks.DisposeAsync().GetAwaiter().GetResult(); }
        return count;
    }
    [Benchmark] public long Write16MiBText()
    {
        using var writer = new XmlWeaveWriter(_output); writer.StartElement("Text");
        for (int i = 0; i < 256; i++) { writer.Text(_text); writer.DrainAsync().GetAwaiter().GetResult(); }
        writer.EndElement("Text"); writer.FlushAsync().GetAwaiter().GetResult(); return writer.BytesWritten;
    }
    private sealed class Items : IAsyncEnumerable<Record>, IAsyncEnumerator<Record>
    {
        public int Count; private int _position; public Record Current { get; } = new() { Text = "中文😀<&>" };
        public IAsyncEnumerator<Record> GetAsyncEnumerator(CancellationToken cancellationToken = default) { _position = 0; return this; }
        public ValueTask<bool> MoveNextAsync() { Current.Id = _position; return new(_position++ < Count); }
        public ValueTask DisposeAsync() => default;
    }
}

internal sealed class RepeatingInput(byte[] prefix, byte[] block, int repetitions, byte[] suffix) : PipeReader
{
    private long _position;
    private ReadOnlySequence<byte> _current;
    public override void AdvanceTo(SequencePosition consumed) => AdvanceTo(consumed, consumed);
    public override void AdvanceTo(SequencePosition consumed, SequencePosition examined) => _position += _current.Slice(0, consumed).Length;
    public override void CancelPendingRead() { }
    public override void Complete(Exception? exception = null) { }
    public override bool TryRead(out ReadResult result)
    {
        long offset = _position - prefix.Length; ReadOnlyMemory<byte> memory; bool complete = false;
        if (offset < 0) memory = prefix.AsMemory((int)_position);
        else if (offset < (long)block.Length * repetitions) memory = block.AsMemory((int)(offset % block.Length));
        else { memory = suffix.AsMemory((int)(offset - (long)block.Length * repetitions)); complete = true; }
        _current = new ReadOnlySequence<byte>(memory); result = new(_current, false, complete); return true;
    }
    public override ValueTask<ReadResult> ReadAsync(CancellationToken cancellationToken = default) { cancellationToken.ThrowIfCancellationRequested(); TryRead(out var result); return new(result); }
}

/// <summary>One MiB of logical UTF-16 text; isolates ASCII, Unicode and XML escaping workloads.</summary>
[MemoryDiagnoser]
public class TextContentBenchmarks
{
    [Params("Ascii", "Unicode", "Escaped")] public string Content { get; set; } = "Ascii";
    private string _text = "";
    private byte[] _xml = Array.Empty<byte>();
    private readonly CountingWriter _output = new();
    [GlobalSetup]
    public void Setup()
    {
        string unit = Content switch { "Unicode" => "中文😀", "Escaped" => "<&>\r\n\t\"", _ => "abcdefgh" };
        var builder = new StringBuilder(1048576);
        while (builder.Length + unit.Length <= 1048576) builder.Append(unit);
        builder.Append('x', 1048576 - builder.Length); _text = builder.ToString();
        using var stream = new MemoryStream();
        using (var writer = XmlWriter.Create(stream, new XmlWriterSettings { Encoding = new UTF8Encoding(false), OmitXmlDeclaration = true, NewLineHandling = NewLineHandling.Entitize }))
        { writer.WriteStartElement("Text"); writer.WriteString(_text); writer.WriteEndElement(); }
        _xml = stream.ToArray();
        if (ReadChunks() != _text.Length) throw new InvalidOperationException("Benchmark text was not preserved.");
    }
    [Benchmark] public long WriteChunks()
    {
        using var writer = new XmlWeaveWriter(_output); writer.StartElement("Text"); writer.Text(_text);
        writer.DrainAsync().GetAwaiter().GetResult(); writer.EndElement("Text"); writer.FlushAsync().GetAwaiter().GetResult();
        return writer.BytesWritten;
    }
    [Benchmark] public long ReadChunks()
    {
        var chunks = XmlWeaveSerializer.ReadTextAsync(new Input(_xml), "Text").GetAsyncEnumerator(); long count = 0;
        try { while (chunks.MoveNextAsync().GetAwaiter().GetResult()) count += chunks.Current.Length; }
        finally { chunks.DisposeAsync().GetAwaiter().GetResult(); }
        return count;
    }
}

internal sealed class CountingWriter : PipeWriter
{
    private readonly byte[] _buffer = new byte[16384];
    public override void Advance(int bytes) { }
    public override Memory<byte> GetMemory(int sizeHint = 0) => sizeHint <= _buffer.Length ? _buffer : throw new InvalidOperationException("Unbounded buffer request.");
    public override Span<byte> GetSpan(int sizeHint = 0) => GetMemory(sizeHint).Span;
    public override ValueTask<FlushResult> FlushAsync(CancellationToken cancellationToken = default) => new(default(FlushResult));
    public override void CancelPendingFlush() { }
    public override void Complete(Exception? exception = null) { }
}
internal sealed class Input(byte[] bytes) : PipeReader
{
    public override void AdvanceTo(SequencePosition consumed) { }
    public override void AdvanceTo(SequencePosition consumed, SequencePosition examined) { }
    public override void CancelPendingRead() { }
    public override void Complete(Exception? exception = null) { }
    public override bool TryRead(out ReadResult result) { result = new(new ReadOnlySequence<byte>(bytes), false, true); return true; }
    public override ValueTask<ReadResult> ReadAsync(CancellationToken cancellationToken = default) { TryRead(out var result); return new(result); }
}
internal sealed class NullStream : Stream
{
    public override bool CanRead => false; public override bool CanSeek => false; public override bool CanWrite => true;
    public override long Length => 0; public override long Position { get => 0; set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override void Write(byte[] buffer, int offset, int count) { }
    public override void Write(ReadOnlySpan<byte> buffer) { }
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
}
