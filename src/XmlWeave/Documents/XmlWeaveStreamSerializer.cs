using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.IO.Pipelines;

namespace XmlWeave;

/// <summary>将应用持有的 Stream 接到 XmlWeave 管线；适配器负责完成 pipe，保留底层流。</summary>
public static class XmlWeaveStreamSerializer
{
    /// <summary>Serialize directly to a caller-owned stream.</summary>
    public static void Serialize<T>(Stream output, T value,
        Func<PipeWriter, T, XmlWeaveOptions?, CancellationToken, ValueTask> serialize,
        XmlWeaveOptions? options = null)
    {
        var operation = SerializeAsync(output, value, serialize, options);
        operation.AsTask().GetAwaiter().GetResult();
    }

    /// <summary>Deserialize directly from a caller-owned stream.</summary>
    public static T Deserialize<T>(Stream input,
        Func<PipeReader, XmlWeaveOptions?, CancellationToken, ValueTask<T>> deserialize,
        XmlWeaveOptions? options = null)
    {
        var operation = DeserializeAsync(input, deserialize, options);
        return operation.AsTask().GetAwaiter().GetResult();
    }

    /// <summary>Serialize asynchronously, completing only the stream adapter's own pipe.</summary>
    public static async ValueTask SerializeAsync<T>(Stream output, T value,
        Func<PipeWriter, T, XmlWeaveOptions?, CancellationToken, ValueTask> serialize,
        XmlWeaveOptions? options = null, CancellationToken cancellationToken = default)
    {
        var settings = new StreamPipeWriterOptions(leaveOpen: true);
        var writer = PipeWriter.Create(output, settings);
        Exception? failure = null;
        try
        {
            await serialize(writer, value, options, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            failure = error;
            throw;
        }
        finally
        {
            await writer.CompleteAsync(failure).ConfigureAwait(false);
        }
    }

    /// <summary>Deserialize asynchronously, preserving stream ownership.</summary>
    public static async ValueTask<T> DeserializeAsync<T>(Stream input,
        Func<PipeReader, XmlWeaveOptions?, CancellationToken, ValueTask<T>> deserialize,
        XmlWeaveOptions? options = null, CancellationToken cancellationToken = default)
    {
        var settings = new StreamPipeReaderOptions(leaveOpen: true);
        var reader = PipeReader.Create(input, settings);
        Exception? failure = null;
        try
        {
            return await deserialize(reader, options, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            failure = error;
            throw;
        }
        finally
        {
            await reader.CompleteAsync(failure).ConfigureAwait(false);
        }
    }
}
