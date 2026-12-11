using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace XmlWeave;

/// <summary>Propagate the session token through BCL XML async operations while retaining the borrowed stream.</summary>
internal sealed class XmlWeaveCancellationStream : Stream
{
    private readonly Stream source;
    private readonly CancellationToken cancellationToken;

    public XmlWeaveCancellationStream(Stream source, CancellationToken cancellationToken)
    {
        this.source = source;
        this.cancellationToken = cancellationToken;
    }

    public override bool CanRead => this.source.CanRead;
    public override bool CanSeek => this.source.CanSeek;
    public override bool CanWrite => this.source.CanWrite;
    public override long Length => this.source.Length;
    public override long Position { get => this.source.Position; set => this.source.Position = value; }
    public override void Flush() { this.cancellationToken.ThrowIfCancellationRequested(); this.source.Flush(); }
    public override Task FlushAsync(CancellationToken token) => this.source.FlushAsync(this.Token(token));
    public override int Read(byte[] buffer, int offset, int count) { this.cancellationToken.ThrowIfCancellationRequested(); return this.source.Read(buffer, offset, count); }
    public override int Read(Span<byte> buffer) { this.cancellationToken.ThrowIfCancellationRequested(); return this.source.Read(buffer); }
    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken token) => this.source.ReadAsync(buffer, offset, count, this.Token(token));
    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default) => this.source.ReadAsync(buffer, this.Token(token));
    public override void Write(byte[] buffer, int offset, int count) { this.cancellationToken.ThrowIfCancellationRequested(); this.source.Write(buffer, offset, count); }
    public override void Write(ReadOnlySpan<byte> buffer) { this.cancellationToken.ThrowIfCancellationRequested(); this.source.Write(buffer); }
    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken token) => this.source.WriteAsync(buffer, offset, count, this.Token(token));
    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken token = default) => this.source.WriteAsync(buffer, this.Token(token));
    public override long Seek(long offset, SeekOrigin origin) => this.source.Seek(offset, origin);
    public override void SetLength(long value) => this.source.SetLength(value);
    private CancellationToken Token(CancellationToken token) => this.cancellationToken.CanBeCanceled ? this.cancellationToken : token;
}
