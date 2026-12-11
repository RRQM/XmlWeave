using System;
using System.IO;
using System.IO.Pipelines;
using System.Threading;
using System.Threading.Tasks;

namespace XmlWeave;

/// <summary>Adapt explicitly supplied synchronous seekable-stream codecs to pipes, using caller-defined staging storage.</summary>
/// <remarks>Useful for compatibility with external codecs. Synchronous callbacks must return before cancellation can be observed.</remarks>
public sealed class XmlWeaveSeekableAdapter<T>
{
    private readonly Action<Stream, T, XmlWeaveOptions?> serialize;
    private readonly Func<Stream, XmlWeaveOptions?, T> deserialize;
    private readonly Func<Stream> createStaging;

    /// <summary>The staging factory transfers ownership of a fresh readable, writable, seekable stream for each operation.</summary>
    public XmlWeaveSeekableAdapter(Action<Stream, T, XmlWeaveOptions?> serialize,
        Func<Stream, XmlWeaveOptions?, T> deserialize, Func<Stream> createStaging)
    {
        ArgumentNullException.ThrowIfNull(serialize);
        ArgumentNullException.ThrowIfNull(deserialize);
        ArgumentNullException.ThrowIfNull(createStaging);
        this.serialize = serialize;
        this.deserialize = deserialize;
        this.createStaging = createStaging;
    }

    /// <summary>Stage and validate the legacy document, then copy it incrementally to the borrowed output pipe.</summary>
    public async ValueTask SerializeAsync(PipeWriter output, T value, XmlWeaveOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var staging = this.createStaging();
        this.serialize(staging, value, options);
        cancellationToken.ThrowIfCancellationRequested();
        staging.Position = 0;
        _ = this.deserialize(staging, options);
        cancellationToken.ThrowIfCancellationRequested();
        staging.Position = 0;
        using var destination = output.AsStream(leaveOpen: true);
        await staging.CopyToAsync(destination, cancellationToken).ConfigureAwait(false);
        await destination.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Copy a borrowed input pipe incrementally to staging before invoking a seekable-stream reader.</summary>
    public async ValueTask<T> DeserializeAsync(PipeReader input, XmlWeaveOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var staging = this.createStaging();
        await input.CopyToAsync(staging, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        staging.Position = 0;
        return this.deserialize(staging, options);
    }
}
