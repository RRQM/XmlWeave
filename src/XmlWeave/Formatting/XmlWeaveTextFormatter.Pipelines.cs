using System;
using System.IO.Pipelines;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;

namespace XmlWeave;

public sealed partial class XmlWeaveTextFormatter
{
    /// <summary>Serialize and format concurrently through a bounded pipe, without a document buffer or temporary file.</summary>
    public async ValueTask SerializeAsync<T>(PipeWriter output, T value,
        Func<PipeWriter, T, XmlWeaveOptions?, CancellationToken, ValueTask> serialize,
        XmlWeaveOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(serialize);
        await XmlWeavePipe.RunPipelineAsync(
            (reader, token) => this.FormatOutputAsync(reader, output, token),
            (writer, token) => serialize(writer, value, options, token),
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Restore selected text and deserialize concurrently; caller owns the input pipe and returned model.</summary>
    public ValueTask<T> DeserializeAsync<T>(PipeReader input,
        Func<PipeReader, XmlWeaveOptions?, CancellationToken, ValueTask<T>> deserialize,
        XmlWeaveOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(deserialize);
        return XmlWeavePipe.RunPipelineAsync(
            (reader, token) => deserialize(reader, options, token),
            (writer, token) => this.TransformPipesAsync(input, writer, XmlWeaveTextFormattingMode.Restore, token),
            cancellationToken);
    }

    private async ValueTask<bool> FormatOutputAsync(PipeReader input, PipeWriter output, CancellationToken cancellationToken)
    {
        await this.TransformPipesAsync(input, output, XmlWeaveTextFormattingMode.Format, cancellationToken).ConfigureAwait(false);
        return true;
    }

}
