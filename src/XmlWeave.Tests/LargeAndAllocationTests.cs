using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO.Pipelines;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace XmlWeave.Tests;

public class LargeAndAllocationTests
{
    // These allocation measurements intentionally require synchronous completion, keeping the
    // measured work on one thread. Never block an incomplete ValueTask in a test.
    private static void Completed(ValueTask task) { if (!task.IsCompletedSuccessfully) throw new InvalidOperationException("Expected synchronous completion."); task.GetAwaiter().GetResult(); }
    private static T Completed<T>(ValueTask<T> task) { if (!task.IsCompletedSuccessfully) throw new InvalidOperationException("Expected synchronous completion."); return task.GetAwaiter().GetResult(); }
    [Fact]
    public void WarmTextEncodingAndTokenizationDoNotAllocatePerChunkOrToken()
    {
        var sink = new CountingPipeWriter(); string text = "中文😀<&>\r\n" + new string('a', 8192);
        using (var writer = new XmlWeaveWriter(sink))
        {
            writer.StartElement("r");
            for (int i = 0; i < 500; i++) { writer.Text(text); Completed(writer.DrainAsync()); }
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 1000; i++) { writer.Text(text); Completed(writer.DrainAsync()); }
            Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
            writer.EndElement("r"); Completed(writer.FlushAsync());
        }
        byte[] xml = Encoding.UTF8.GetBytes("<r xmlns:n='urn:xmlweave:null'>" + string.Concat(System.Linq.Enumerable.Repeat("<i a='&#x1F600;'>中文&amp;<![CDATA[x]]></i>", 10000)) + "</r>");
        ReadAll(xml);
        using var reader = new XmlWeaveReader(new SequencePipeReader(new ReadOnlySequence<byte>(xml)));
        long start = GC.GetAllocatedBytesForCurrentThread(); int tokens = 0;
        while (Completed(reader.ReadAsync())) tokens++;
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - start); Assert.True(tokens > 50000);
        static void ReadAll(byte[] bytes) { using var r = new XmlWeaveReader(new SequencePipeReader(new ReadOnlySequence<byte>(bytes))); while (Completed(r.ReadAsync())) { } }
    }
    [Fact]
    public void GeneratedItemWritingHasConstantAllocationRegardlessOfItemCount()
    {
        var sink = new CountingPipeWriter(); var items = new ReusedItems();
        long Run(int count)
        {
            items.Total = count; long before = GC.GetAllocatedBytesForCurrentThread();
            Completed(BufferModelXmlSerializer.SerializeItemsAsync(sink, items));
            return GC.GetAllocatedBytesForCurrentThread() - before;
        }
        for (int i = 0; i < 100; i++) Run(10);
        long one = Run(1), many = Run(10000);
        Assert.Equal(one, many); Assert.InRange(many, 0, 1024);
    }
    [Fact]
    [Trait("Category", "Large")]
    public async Task MoreThanTwoGiBOfTextIsReadWithoutMaterialization()
    {
        long length = (long)int.MaxValue + 65537;
        var input = new RepeatingPipeReader("<Text>", length, "</Text>"); long count = 0;
        await foreach (var chunk in XmlWeaveSerializer.ReadTextAsync(input, "Text", new() { MaxValueCharacters = 8 })) count += chunk.Length;
        Assert.Equal(length, count); Assert.Equal(length + 13, input.Consumed); Assert.Equal(65536, input.MaximumRead);
    }
    [Fact]
    [Trait("Category", "Large")]
    public async Task MoreThanTwoGiBIsWrittenWithBoundedBufferRequests()
    {
        var sink = new CountingPipeWriter(); string chunk = new('x', 65536); long total = 0;
        using var writer = new XmlWeaveWriter(sink);
        writer.StartElement("r");
        while (total <= int.MaxValue) { writer.Text(chunk); await writer.DrainAsync(); total += chunk.Length; }
        writer.EndElement("r"); await writer.FlushAsync();
        Assert.Equal(total + 7, sink.Count); Assert.Equal(total + 7, writer.BytesWritten);
        Assert.InRange(sink.MaximumHint, 1, 3072); Assert.True(sink.Flushes > 100000);
    }
    private sealed class ReusedItems : IAsyncEnumerable<BufferModel>, IAsyncEnumerator<BufferModel>
    {
        public int Total; private int _index;
        public BufferModel Current { get; } = new() { Flag = true };
        public IAsyncEnumerator<BufferModel> GetAsyncEnumerator(CancellationToken cancellationToken = default) { _index = 0; return this; }
        public ValueTask<bool> MoveNextAsync() { Current.Number = _index; return new(_index++ < Total); }
        public ValueTask DisposeAsync() => default;
    }
}

internal sealed class RepeatingPipeReader : PipeReader
{
    private readonly byte[] _prefix, _suffix, _block = new byte[65536];
    private readonly long _length;
    private ReadOnlySequence<byte> _current;
    public long Consumed { get; private set; }
    public int MaximumRead { get; private set; }
    public RepeatingPipeReader(string prefix, long length, string suffix)
    { _prefix = Encoding.UTF8.GetBytes(prefix); _suffix = Encoding.UTF8.GetBytes(suffix); _length = length; Array.Fill(_block, (byte)'x'); }
    public override void AdvanceTo(SequencePosition consumed) => AdvanceTo(consumed, consumed);
    public override void AdvanceTo(SequencePosition consumed, SequencePosition examined) => Consumed += _current.Slice(0, consumed).Length;
    public override void CancelPendingRead() { }
    public override void Complete(Exception? exception = null) { }
    public override bool TryRead(out ReadResult result)
    {
        long position = Consumed; ReadOnlyMemory<byte> memory; bool complete = false;
        if (position < _prefix.Length) memory = _prefix.AsMemory((int)position);
        else if (position - _prefix.Length < _length) memory = _block.AsMemory(0, (int)Math.Min(_block.Length, _length - (position - _prefix.Length)));
        else { memory = _suffix.AsMemory((int)(position - _prefix.Length - _length)); complete = true; }
        MaximumRead = Math.Max(MaximumRead, memory.Length); _current = new ReadOnlySequence<byte>(memory); result = new(_current, false, complete); return true;
    }
    public override ValueTask<ReadResult> ReadAsync(CancellationToken cancellationToken = default) { cancellationToken.ThrowIfCancellationRequested(); TryRead(out var result); return new(result); }
}
