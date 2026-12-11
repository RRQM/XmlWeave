using System;
using System.Collections.Generic;
using System.IO.Pipelines;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

namespace XmlWeave;

/// <summary>Contract implemented by generated typed read state machines.</summary>
public interface IXmlWeaveReadState<T> : IDisposable
{
    /// <summary>Reset for a document or item, reusing owned buffers.</summary>
    void Initialize(XmlWeaveOptions options, string rootName);
    /// <summary>Consume one borrowed token.</summary>
    void Accept(XmlWeaveReader reader);
    /// <summary>Whether a complete root value has been read.</summary>
    bool IsComplete { get; }
    /// <summary>Materialized result.</summary>
    T Result { get; }
}
/// <summary>Contract implemented by generated typed write state machines.</summary>
public interface IXmlWeaveWriteState<T> : IDisposable
{
    /// <summary>Reset for a document or item, reusing owned buffers.</summary>
    void Initialize(T value, XmlWeaveOptions options, string rootName);
    /// <summary>Emit one bounded operation. Return false when complete.</summary>
    bool Step(XmlWeaveWriter writer);
}

/// <summary>Shared async drivers; generated code performs synchronous work in resumable batches.</summary>
public static class XmlWeaveSerializer
{
    /// <summary>Read one complete document. Caller owns and completes the pipe.</summary>
    public static async ValueTask<T> DeserializeAsync<T, TState>(PipeReader input, string rootName, XmlWeaveOptions? options = null, CancellationToken cancellationToken = default)
        where TState : struct, IXmlWeaveReadState<T>
    {
        options ??= XmlWeaveOptions.Default; options.Validate();
        TState state = default;
        try
        {
            using var reader = new XmlWeaveReader(input, options);
            state.Initialize(options, rootName);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) state.Accept(reader);
            if (!state.IsComplete) throw reader.Error("Incomplete model.");
            return state.Result;
        }
        finally { state.Dispose(); }
    }
    /// <summary>Write one document. Caller owns and completes the pipe.</summary>
    public static async ValueTask SerializeAsync<T, TState>(PipeWriter output, T value, string rootName, XmlWeaveOptions? options = null, CancellationToken cancellationToken = default)
        where TState : struct, IXmlWeaveWriteState<T>
    {
        options ??= XmlWeaveOptions.Default; options.Validate();
        TState state = default;
        try
        {
            using var writer = new XmlWeaveWriter(output, options);
            state.Initialize(value, options, rootName);
            while (state.Step(writer)) await writer.DrainAsync(cancellationToken).ConfigureAwait(false);
            await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        finally { state.Dispose(); }
    }
    /// <summary>Read Item children of one container, yielding before subsequent items arrive. Items are owned results.</summary>
    public static async IAsyncEnumerable<T> DeserializeItemsAsync<T, TState>(PipeReader input, string containerName = "Items", XmlWeaveOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        where TState : struct, IXmlWeaveReadState<T>
    {
        options ??= XmlWeaveOptions.Default; options.Validate();
        TState state = default;
        try
        {
            using var reader = new XmlWeaveReader(input, options);
            await OpenContainer(reader, containerName, cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                if (reader.Token == XmlWeaveToken.Text) { Whitespace(reader); continue; }
                if (reader.Token == XmlWeaveToken.EndElement) break;
                if (reader.Token != XmlWeaveToken.StartElement || !reader.NameEquals("Item")) throw reader.Error("Expected Item.");
                state.Initialize(options, "Item"); state.Accept(reader);
                while (!state.IsComplete && await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) state.Accept(reader);
                if (!state.IsComplete) throw reader.Error("Incomplete item.");
                yield return state.Result;
            }
            await Finish(reader, cancellationToken).ConfigureAwait(false);
        }
        finally { state.Dispose(); }
    }
    /// <summary>Write Item children from a lazy producer without constructing a collection.</summary>
    public static async ValueTask SerializeItemsAsync<T, TState>(PipeWriter output, IAsyncEnumerable<T> items, string containerName = "Items", XmlWeaveOptions? options = null, CancellationToken cancellationToken = default)
        where TState : struct, IXmlWeaveWriteState<T>
    {
        ArgumentNullException.ThrowIfNull(items);
        options ??= XmlWeaveOptions.Default; options.Validate(); TState state = default;
        try
        {
            using var writer = new XmlWeaveWriter(output, options);
            writer.StartElement(containerName); writer.EndStartElement(); await writer.DrainAsync(cancellationToken).ConfigureAwait(false);
            await foreach (T item in items.WithCancellation(cancellationToken).ConfigureAwait(false))
            {
                state.Initialize(item, options, "Item");
                while (state.Step(writer)) await writer.DrainAsync(cancellationToken).ConfigureAwait(false);
            }
            writer.EndElement(containerName); await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        finally { state.Dispose(); }
    }
    /// <summary>Read a scalar element as decoded chunks. Each chunk is valid only until the next MoveNextAsync.</summary>
    public static async IAsyncEnumerable<ReadOnlyMemory<char>> ReadTextAsync(PipeReader input, string elementName, XmlWeaveOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        using var reader = new XmlWeaveReader(input, options);
        await OpenContainer(reader, elementName, cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            if (reader.Token == XmlWeaveToken.EndElement) break;
            if (reader.Token != XmlWeaveToken.Text) throw reader.Error("Expected text only.");
            yield return reader.Value;
        }
        await Finish(reader, cancellationToken).ConfigureAwait(false);
    }
    /// <summary>Write lazy text chunks. UTF-16 surrogate pairs may cross producer chunk boundaries.</summary>
    public static async ValueTask WriteTextAsync(PipeWriter output, string elementName, IAsyncEnumerable<ReadOnlyMemory<char>> chunks, XmlWeaveOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(chunks);
        using var writer = new XmlWeaveWriter(output, options);
        writer.StartElement(elementName); writer.EndStartElement(); await writer.DrainAsync(cancellationToken).ConfigureAwait(false);
        char high = '\0';
        await foreach (ReadOnlyMemory<char> original in chunks.WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            ReadOnlyMemory<char> chunk = original;
            if (chunk.IsEmpty) continue;
            if (high != 0)
            {
                if (!char.IsLowSurrogate(chunk.Span[0])) throw new XmlWeaveException("Invalid split UTF-16 surrogate.", "/", 0, 0);
                writer.Surrogate(high, chunk.Span[0]);
                await writer.DrainAsync(cancellationToken).ConfigureAwait(false); high = '\0'; chunk = chunk[1..];
            }
            if (!chunk.IsEmpty && char.IsHighSurrogate(chunk.Span[^1])) { high = chunk.Span[^1]; chunk = chunk[..^1]; }
            writer.Text(chunk); await writer.DrainAsync(cancellationToken).ConfigureAwait(false);
        }
        if (high != 0) throw new XmlWeaveException("Unterminated UTF-16 surrogate.", "/", 0, 0);
        writer.EndElement(elementName); await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
    }
    private static async ValueTask OpenContainer(XmlWeaveReader reader, string name, CancellationToken cancellationToken)
    {
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false) || reader.Token != XmlWeaveToken.StartElement || !reader.NameEquals(name)) throw reader.Error("Root name mismatch.");
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            if (reader.Token == XmlWeaveToken.EndStartElement)
            {
                if (!reader.IsUnqualifiedElement) throw reader.Error("Namespaces are not mapped to models."); return;
            }
            if (reader.Token == XmlWeaveToken.Attribute && !reader.IsNamespaceDeclaration) throw reader.Error("Unexpected container attribute.");
        }
        throw reader.Error("Incomplete opening element.");
    }
    private static async ValueTask Finish(XmlWeaveReader reader, CancellationToken cancellationToken)
    {
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false) || reader.Token != XmlWeaveToken.EndDocument) throw reader.Error("Expected end of document.");
    }
    /// <summary>Validate model/container whitespace without materializing it.</summary>
    public static void Whitespace(XmlWeaveReader reader)
    {
        foreach (char c in reader.Value.Span) if (c is not (' ' or '\t' or '\r' or '\n')) throw reader.Error("Unexpected text.");
    }
}
