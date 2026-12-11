using System;
using System.Buffers;
using System.IO.Pipelines;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;

namespace XmlWeave;

/// <summary>
/// Single-consumer UTF-8 XML writer. Queue one operation, then await DrainAsync before the next.
/// Text memory is borrowed until DrainAsync completes. The caller owns and completes the pipe.
/// </summary>
public sealed class XmlWeaveWriter : IDisposable
{
    private static readonly SearchValues<char> PlainAscii = SearchValues.Create(" !#$%()*+,-./0123456789:;=?@ABCDEFGHIJKLMNOPQRSTUVWXYZ[\\]^_`abcdefghijklmnopqrstuvwxyz{|}~");
    private readonly PipeWriter _output;
    private readonly XmlWeaveOptions _options;
    private ReadOnlyMemory<char> _pending;
    private bool _attribute, _closeQuote, _startOpen, _disposed;
    private long _characters, _bytes, _flushed;
    private int _depth, _activeCount;
    private object[] _active;
    private byte[] _content;
    private string?[] _names;
    /// <summary>Create a writer over a caller-owned pipe.</summary>
    public XmlWeaveWriter(PipeWriter output, XmlWeaveOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(output);
        _options = options ?? XmlWeaveOptions.Default; _options.Validate(); _output = output;
        int capacity = Math.Min(16, _options.MaxDepth);
        _active = ArrayPool<object>.Shared.Rent(capacity);
        _content = ArrayPool<byte>.Shared.Rent(capacity);
        _names = ArrayPool<string?>.Shared.Rent(capacity);
    }
    /// <summary>Total UTF-8 bytes written.</summary>
    public long BytesWritten => _bytes;
    /// <summary>Reusable scalar formatting storage, returned on disposal.</summary>
    public Span<char> ScalarBuffer
    {
        get { Check(); _scalar ??= ArrayPool<char>.Shared.Rent(_options.MaxScalarCharacters); return _scalar.AsSpan(0, _options.MaxScalarCharacters); }
    }
    private char[]? _scalar;
    private void Check()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_pending.IsEmpty || _closeQuote) throw Error("Drain the pending operation first.");
    }
    /// <summary>Open an element. XML names are validated before writing.</summary>
    public void StartElement(string name)
    {
        Check(); XmlConvert.VerifyName(name);
        if (name.Length > _options.MaxNameCharacters || _depth >= _options.MaxDepth) throw Error("Maximum XML structure size exceeded.");
        CloseStart();
        if (_options.NewLineOnElements && _depth > 0)
        {
            if ((_content[_depth - 1] & 1) == 0) Line(_depth);
            _content[_depth - 1] |= 2;
        }
        XmlWeaveReader.Grow(ref _content, _depth + 1, _options.MaxDepth);
        XmlWeaveReader.Grow(ref _names, _depth + 1, _options.MaxDepth);
        _content[_depth] = 0; _names[_depth++] = name;
        Raw("<"); Raw(name); _startOpen = true;
    }
    /// <summary>Finish the current opening tag.</summary>
    public void EndStartElement() { Check(); if (!_startOpen) throw Error("No open start tag."); CloseStart(); }
    /// <summary>Close the current element, checking its name.</summary>
    public void EndElement(string name)
    {
        Check();
        if (_depth == 0 || _names[_depth - 1] != name) throw Error("Mismatched end element.");
        CloseStart();
        if (_options.NewLineOnElements && _content[_depth - 1] == 2) Line(_depth - 1);
        Raw("</"); Raw(name); Raw(">"); _names[--_depth] = null;
    }
    private void BeginAttribute(string name)
    {
        Check(); XmlConvert.VerifyName(name);
        if (name.Length > _options.MaxNameCharacters || !_startOpen) throw Error("Invalid attribute position or name length.");
        if (_options.NewLineOnAttributes) Line(_depth); else Raw(" ");
        Raw(name); Raw("=\"");
    }
    /// <summary>Queue a string attribute without copying it.</summary>
    public void Attribute(string name, string value)
    {
        ArgumentNullException.ThrowIfNull(value); BeginAttribute(name);
        _pending = value.AsMemory(); _attribute = true; _closeQuote = true;
    }
    /// <summary>Write a bounded scalar attribute synchronously. Drain before another operation.</summary>
    public void Attribute(string name, ReadOnlySpan<char> value)
    {
        if (value.Length > _options.MaxScalarCharacters) throw Error("Scalar too large; use chunked text.");
        BeginAttribute(name); Escaped(value, true); Raw("\"");
    }
    private void BeginText()
    {
        Check(); if (_depth == 0) throw Error("Text requires an element."); CloseStart(); _content[_depth - 1] |= 1;
    }
    /// <summary>Queue arbitrary text. Memory must remain valid until DrainAsync completes.</summary>
    public void Text(ReadOnlyMemory<char> value) { BeginText(); _pending = value; _attribute = false; }
    /// <summary>Queue a string without copying.</summary>
    public void Text(string value) { ArgumentNullException.ThrowIfNull(value); Text(value.AsMemory()); }
    /// <summary>Write bounded scalar text.</summary>
    public void ScalarText(ReadOnlySpan<char> value)
    {
        if (value.Length > _options.MaxScalarCharacters) throw Error("Scalar too large.");
        BeginText(); Escaped(value, false);
    }
    internal void Surrogate(char high, char low)
    {
        BeginText(); Span<char> pair = stackalloc char[2] { high, low }; Escaped(pair, false);
    }
    /// <summary>Write the canonical null marker.</summary>
    public void NullElement(string name)
    {
        StartElement(name);
        BeginAttribute("xmlns:p"); Raw("urn:xmlweave:null"); Raw("\"");
        BeginAttribute("p:nil"); Raw("true"); Raw("\"");
        EndElement(name);
    }
    /// <summary>Track the current object reference path without allocating a hash set.</summary>
    public void Enter(object value)
    {
        Check();
        for (int i = 0; i < _activeCount; i++) if (ReferenceEquals(_active[i], value)) throw Error("Object reference cycle.");
        if (_activeCount >= _options.MaxDepth) throw Error("Maximum object depth exceeded.");
        XmlWeaveReader.Grow(ref _active, _activeCount + 1, _options.MaxDepth); _active[_activeCount++] = value;
    }
    /// <summary>Leave the current object reference path.</summary>
    public void Exit() { Check(); if (_activeCount == 0) throw Error("No active object."); _active[--_activeCount] = null!; }
    /// <summary>Finish queued text, flushing and awaiting backpressure at bounded intervals.</summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    public async ValueTask DrainAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        cancellationToken.ThrowIfCancellationRequested();
        while (!_pending.IsEmpty)
        {
            int length = Math.Min(_pending.Length, Math.Min(_options.TextChunkCharacters, Math.Max(2, _options.FlushThresholdBytes / 6)));
            if (length < _pending.Length && char.IsHighSurrogate(_pending.Span[length - 1])) length--;
            Escaped(_pending.Span[..length], _attribute); _pending = _pending[length..];
            if (_bytes - _flushed >= _options.FlushThresholdBytes) await FlushCoreAsync(cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
        }
        if (_closeQuote) { Raw("\""); _closeQuote = false; }
        if (_bytes - _flushed >= _options.FlushThresholdBytes) await FlushCoreAsync(cancellationToken).ConfigureAwait(false);
    }
    /// <summary>Drain and publish all bytes. Does not complete the pipe.</summary>
    public async ValueTask FlushAsync(CancellationToken cancellationToken = default)
    {
        await DrainAsync(cancellationToken).ConfigureAwait(false);
        await FlushCoreAsync(cancellationToken).ConfigureAwait(false);
    }
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private async ValueTask FlushCoreAsync(CancellationToken cancellationToken)
    {
        FlushResult result = await _output.FlushAsync(cancellationToken).ConfigureAwait(false);
        if (result.IsCanceled) throw new OperationCanceledException(cancellationToken);
        if (result.IsCompleted) throw new System.IO.IOException("The output reader completed before serialization finished.");
        _flushed = _bytes;
    }
    private void CloseStart() { if (_startOpen) { Raw(">"); _startOpen = false; } }
    private void Line(int depth)
    {
        Raw(_options.NewLineChars);
        if (_options.Indent) for (int i = 0; i < depth; i++) Raw(_options.IndentChars);
    }
    private void Escaped(ReadOnlySpan<char> value, bool attribute)
    {
        int start = 0;
        for (int i = 0; i < value.Length; i++)
        {
            if (value[i] <= 127)
            {
                int plain = value[i..].IndexOfAnyExcept(PlainAscii);
                if (plain < 0) break;
                i += plain;
            }
            char c = value[i];
            ReadOnlySpan<byte> escaped = c switch { '&' => "&amp;"u8, '<' => "&lt;"u8, '>' => "&gt;"u8,
                '"' when attribute => "&quot;"u8, '\r' => "&#xD;"u8, '\n' when attribute => "&#xA;"u8, '\t' when attribute => "&#x9;"u8, _ => default };
            if (!escaped.IsEmpty)
            {
                Raw(value[start..i]);
                if (escaped.Length > _options.MaxCharacters - _characters) throw Error("Maximum XML character count exceeded.");
                _characters += escaped.Length; escaped.CopyTo(_output.GetSpan(escaped.Length)); _output.Advance(escaped.Length);
                _bytes = checked(_bytes + escaped.Length); start = i + 1;
            }
            else if (char.IsHighSurrogate(c))
            {
                if (i + 1 >= value.Length || !char.IsLowSurrogate(value[i + 1])) throw Error("Invalid UTF-16 surrogate."); i++;
            }
            else if (!XmlWeaveReader.IsXmlCharacter(c)) throw Error("Invalid XML character.");
        }
        Raw(value[start..]);
    }
    private void Raw(ReadOnlySpan<char> value)
    {
        if (value.Length > _options.MaxCharacters - _characters) throw Error("Maximum XML character count exceeded.");
        _characters += value.Length;
        while (!value.IsEmpty)
        {
            int length = Math.Min(value.Length, 1024);
            if (length < value.Length && char.IsHighSurrogate(value[length - 1])) length--;
            Span<byte> bytes = _output.GetSpan(Encoding.UTF8.GetByteCount(value[..length]));
            int count = Encoding.UTF8.GetBytes(value[..length], bytes);
            _output.Advance(count); _bytes = checked(_bytes + count); value = value[length..];
        }
    }
    private static XmlWeaveException Error(string message) => new(message, "/", 0, 0);
    /// <summary>Release state without flushing or completing the caller's pipe.</summary>
    public void Dispose()
    {
        if (_disposed) return; _disposed = true;
        ArrayPool<object>.Shared.Return(_active, true); ArrayPool<string?>.Shared.Return(_names, true); ArrayPool<byte>.Shared.Return(_content);
        if (_scalar != null) ArrayPool<char>.Shared.Return(_scalar);
        _pending = default;
    }
}
