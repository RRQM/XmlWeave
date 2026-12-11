using System;
using System.IO.Pipelines;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;

namespace XmlWeave;

/// <summary>Bridge generated model serialization and explicitly required XML trees through bounded pipes.</summary>
public static class XmlWeaveTreeSerializer
{
    /// <summary>Create a tree directly from generated output, without a temporary file or complete byte buffer.</summary>
    public static XElement Serialize<T>(T value,
        Func<PipeWriter, T, XmlWeaveOptions?, CancellationToken, ValueTask> serialize, XmlWeaveOptions? options = null)
    {
        var operation = XmlWeavePipe.RunPipelineAsync(
            (reader, token) => ReadTreeAsync(reader, token),
            (writer, token) => serialize(writer, value, options, token), CancellationToken.None);
        return operation.AsTask().GetAwaiter().GetResult();
    }

    private static ValueTask<XElement> ReadTreeAsync(PipeReader reader, CancellationToken cancellationToken)
    {
        using var source = reader.AsStream(leaveOpen: true);
        using var cancellable = new XmlWeaveCancellationStream(source, cancellationToken);
        return ValueTask.FromResult(XmlWeaveDocument.ReadElement(cancellable));
    }

    /// <summary>Consume a caller-owned tree through the generated deserializer, without copying the tree.</summary>
    public static T Deserialize<T>(XElement element,
        Func<PipeReader, XmlWeaveOptions?, CancellationToken, ValueTask<T>> deserialize, XmlWeaveOptions? options = null)
    {
        var operation = XmlWeavePipe.RunPipelineAsync(
            (reader, token) => deserialize(reader, options, token),
            (writer, token) => WriteTreeAsync(writer, element, token), CancellationToken.None);
        return operation.AsTask().GetAwaiter().GetResult();
    }

    private static ValueTask WriteTreeAsync(PipeWriter writer, XElement element, CancellationToken cancellationToken)
    {
        using var destination = writer.AsStream(leaveOpen: true);
        using var cancellable = new XmlWeaveCancellationStream(destination, cancellationToken);
        XmlWeaveDocument.Write(cancellable, element, indent: false);
        return ValueTask.CompletedTask;
    }
}
