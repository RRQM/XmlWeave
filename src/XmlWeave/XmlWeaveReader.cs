using System;
using System.Buffers;
using System.IO.Pipelines;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Unicode;
using System.Threading;
using System.Threading.Tasks;

namespace XmlWeave;

/// <summary>Incremental XML events. Values may consist of multiple chunks, including inside attributes.</summary>
public enum XmlWeaveToken
{
    /// <summary>No event yet.</summary>
    None,
    /// <summary>Opening name, before attributes.</summary>
    StartElement,
    /// <summary>Attribute name, before value chunks.</summary>
    Attribute,
    /// <summary>Decoded attribute value chunk.</summary>
    AttributeValue,
    /// <summary>Attribute value is complete, including empty values.</summary>
    EndAttribute,
    /// <summary>Opening tag and namespace validation are complete.</summary>
    EndStartElement,
    /// <summary>Decoded text or CDATA chunk.</summary>
    Text,
    /// <summary>Closing tag, including synthetic empty-tag closing.</summary>
    EndElement,
    /// <summary>Validated end of document.</summary>
    EndDocument
}

/// <summary>
/// A single-consumer UTF-8 XML 1.0 tokenizer. Names and values are borrowed until the next ReadAsync.
/// Input is released as it is parsed; Dispose does not complete the caller-owned PipeReader.
/// Namespace validation completes at EndStartElement, after all declarations have arrived.
/// </summary>
public sealed class XmlWeaveReader : IDisposable
{
    // Printable ASCII excluding XML delimiters. SearchValues uses SIMD for long plain runs.
    private static readonly SearchValues<byte> PlainAscii = SearchValues.Create(" !#$%()*+,-./0123456789:;=?@ABCDEFGHIJKLMNOPQRSTUVWXYZ[\\^_`abcdefghijklmnopqrstuvwxyz{|}~"u8);
    private enum State { Content, Markup, Bang, StartName, Tag, AttributeName, Equals, Quote, Value,
        EmptyEnd, EndName, EndSpace, Comment, CData, PiName, PiBody }
    private struct Frame { public int Name, Length, ArenaBase, BindingBase; }
    private struct AttributeInfo { public int Name, Length; }
    private struct Binding { public int Prefix, PrefixLength, Uri, UriLength; }
    private readonly PipeReader _input;
    private readonly XmlWeaveOptions _options;
    private ReadOnlySequence<byte> _remaining;
    private bool _hasRead, _completed, _disposed, _rootSeen, _rootClosed, _pop, _empty, _space;
    private State _state;
    private char[] _arena, _name, _value;
    private Frame[] _frames;
    private AttributeInfo[] _attributes;
    private Binding[] _bindings;
    private int _arenaLength, _nameLength, _valueLength, _depth, _attributeCount, _bindingCount;
    private int _eventName, _eventLength, _quote, _replay = -1, _bangIndex, _tail;
    private bool _namespaceValue, _piDeclaration, _piSpace, _previousCr, _bom;
    private int _namespaceStart, _piLength;
    private int _utf8Remaining, _utf8Scalar, _utf8Minimum;
    private bool _entity, _numeric, _hex;
    private int _entityLength, _entityScalar, _entityDigits;
    [InlineArray(5)]
    private struct EntityName { private char _element; }
    private EntityName _entityName;
    private long _characters, _bytes;
    private int _line = 1, _column = 1;
    private bool _attributeEndPending;
    private long _markupOffset;

    /// <summary>Create a tokenizer over a caller-owned pipe.</summary>
    public XmlWeaveReader(PipeReader input, XmlWeaveOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(input);
        _options = options ?? XmlWeaveOptions.Default;
        _options.Validate(); _input = input;
        _arena = ArrayPool<char>.Shared.Rent(Math.Min(1024, _options.MaxMetadataCharacters));
        _name = ArrayPool<char>.Shared.Rent(Math.Min(128, _options.MaxNameCharacters));
        _value = ArrayPool<char>.Shared.Rent(_options.TextChunkCharacters);
        _frames = ArrayPool<Frame>.Shared.Rent(Math.Min(16, _options.MaxDepth));
        _attributes = ArrayPool<AttributeInfo>.Shared.Rent(Math.Min(16, _options.MaxAttributesPerElement));
        _bindings = ArrayPool<Binding>.Shared.Rent(16);
    }
    /// <summary>Current event.</summary>
    public XmlWeaveToken Token { get; private set; }
    /// <summary>Current raw qualified name, borrowed until the next read.</summary>
    public ReadOnlySpan<char> Name => _arena.AsSpan(_eventName, _eventLength);
    /// <summary>Current decoded value chunk, borrowed until the next read.</summary>
    public ReadOnlyMemory<char> Value => _value.AsMemory(0, _valueLength);
    /// <summary>Total bytes consumed; uses 64-bit positions.</summary>
    public long BytesConsumed => _bytes;
    /// <summary>Element depth of the current event.</summary>
    public int Depth => _depth;
    /// <summary>Whether the current attribute declares a namespace.</summary>
    public bool IsNamespaceDeclaration => Name.SequenceEqual("xmlns") || Name.StartsWith("xmlns:");
    /// <summary>Whether the current raw attribute could be the nil marker; resolve at EndStartElement.</summary>
    public bool IsNilCandidate => Name.IndexOf(':') > 0 && Name.EndsWith(":nil");
    /// <summary>Resolved nil attribute, valid at EndStartElement.</summary>
    public bool HasNilAttribute { get; private set; }
    /// <summary>Whether the current element has no namespace, valid at EndStartElement.</summary>
    public bool IsUnqualifiedElement { get; private set; }
    /// <summary>Compare the raw name without allocating.</summary>
    public bool NameEquals(string name) => Name.SequenceEqual(name);

    /// <summary>Read one event, awaiting only when more input is required.</summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public async ValueTask<bool> ReadAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        cancellationToken.ThrowIfCancellationRequested();
        if (Token == XmlWeaveToken.EndDocument) return false;
        _valueLength = 0;
        if (_pop) Pop();
        if (_attributeEndPending) { _attributeEndPending = false; Token = XmlWeaveToken.EndAttribute; return true; }
        if (_empty) { _empty = false; End(); return true; }
        while (true)
        {
            if (_replay >= 0)
            {
                int c = _replay; _replay = -1;
                if (Process(c)) return true;
                continue;
            }
            int used = 0;
            bool emitted = false;
            if (!_remaining.IsEmpty)
            {
                // Ref-like locals are confined to this synchronous block, never carried across await.
                var sequence = new SequenceReader<byte>(_remaining);
                while (used < 16384 && !sequence.End)
                {
                    int plain = Plain(ref sequence, 16384 - used);
                    if (plain != 0)
                    {
                        used += plain;
                        if (_valueLength >= _options.TextChunkCharacters - 4) { emitted = ValueEvent(); break; }
                        continue;
                    }
                    if (!sequence.TryRead(out byte b)) break;
                    used++; _bytes = checked(_bytes + 1);
                    if (Byte(b)) { emitted = true; break; }
                    if (_valueLength >= _options.TextChunkCharacters - 4 && !_entity) { emitted = ValueEvent(); break; }
                    if (_replay >= 0) break;
                }
                _remaining = _remaining.Slice(sequence.Position);
            }
            if (emitted) return true;
            if (_replay >= 0) continue;
            cancellationToken.ThrowIfCancellationRequested();
            if (!_remaining.IsEmpty) continue;
            if (_valueLength != 0 && ValueEvent()) return true;
            if (_completed)
            {
                if (_utf8Remaining != 0 || _entity || _state != State.Content || _depth != 0 || !_rootClosed)
                    throw Error("Unexpected end of XML input.");
                Token = XmlWeaveToken.EndDocument; return true;
            }
            if (_hasRead) { _input.AdvanceTo(_remaining.Start, _remaining.End); _hasRead = false; }
            ReadResult result = await _input.ReadAsync(cancellationToken).ConfigureAwait(false);
            _remaining = result.Buffer; _hasRead = true; _completed = result.IsCompleted;
            if (result.IsCanceled) throw new OperationCanceledException(cancellationToken);
        }
    }

    private int Plain(ref SequenceReader<byte> sequence, int budget)
    {
        if (_entity || _utf8Remaining != 0 || !(_state == State.Content && _depth > 0 || _state == State.Value && !_namespaceValue)) return 0;
        ReadOnlySpan<byte> span = sequence.UnreadSpan;
        int capacity = Math.Min(budget, _options.TextChunkCharacters - 4 - _valueLength);
        if (capacity <= 0) return 0;
        if (!span.IsEmpty && span[0] >= 128)
        {
            span = span[..Math.Min(span.Length, budget)];
            int ascii = span.IndexOfAnyInRange((byte)0, (byte)127);
            if (ascii >= 0) span = span[..ascii];
            Span<char> destination = _value.AsSpan(_valueLength, capacity);
            OperationStatus status = Utf8.ToUtf16(span, destination, out int consumed, out int written, replaceInvalidSequences: false, isFinalBlock: false);
            int invalid = destination[..written].IndexOfAny('\ufffe', '\uffff');
            if (invalid >= 0) { written = invalid; consumed = Encoding.UTF8.GetByteCount(destination[..written]); }
            if (written > _options.MaxCharacters - _characters) throw Error("Maximum XML character count exceeded.");
            _valueLength += written; _characters += written; _bytes = checked(_bytes + consumed);
            _column = (int)Math.Min(int.MaxValue, (long)_column + written);
            if (written != 0) { _previousCr = false; _tail = 0; }
            sequence.Advance(consumed);
            if (invalid >= 0 || status == OperationStatus.InvalidData) throw Error("Invalid UTF-8 or XML character.");
            return consumed;
        }
        span = span[..Math.Min(span.Length, capacity)];
        int count = span.IndexOfAnyExcept(PlainAscii);
        if (count < 0) count = span.Length;
        if (count == 0) return 0;
        if (count > _options.MaxCharacters - _characters) throw Error("Maximum XML character count exceeded.");
        Encoding.UTF8.GetChars(span[..count], _value.AsSpan(_valueLength, count));
        _valueLength += count; _characters += count; _bytes = checked(_bytes + count);
        _column = (int)Math.Min(int.MaxValue, (long)_column + count); _previousCr = false; _tail = 0;
        sequence.Advance(count); return count;
    }

    private bool Byte(byte b)
    {
        int scalar;
        if (_utf8Remaining != 0)
        {
            if ((b & 0xc0) != 0x80) throw Error("Invalid UTF-8 continuation.");
            _utf8Scalar = (_utf8Scalar << 6) | (b & 63);
            if (--_utf8Remaining != 0) return false;
            scalar = _utf8Scalar;
            if (scalar < _utf8Minimum) throw Error("Overlong UTF-8.");
        }
        else if (b < 0x80) scalar = b;
        else
        {
            if (b is >= 0xc2 and <= 0xdf) { _utf8Remaining = 1; _utf8Scalar = b & 31; _utf8Minimum = 0x80; }
            else if (b is >= 0xe0 and <= 0xef) { _utf8Remaining = 2; _utf8Scalar = b & 15; _utf8Minimum = 0x800; }
            else if (b is >= 0xf0 and <= 0xf4) { _utf8Remaining = 3; _utf8Scalar = b & 7; _utf8Minimum = 0x10000; }
            else throw Error("Invalid UTF-8 lead byte.");
            return false;
        }
        if (!IsXmlCharacter(scalar)) throw Error("Invalid XML character.");
        int count = scalar > 0xffff ? 2 : 1;
        if (count > _options.MaxCharacters - _characters) throw Error("Maximum XML character count exceeded.");
        _characters += count;
        if (_characters == 1 && scalar == 0xfeff) { _bom = true; return false; }
        bool skip = scalar == 10 && _previousCr;
        _previousCr = scalar == 13;
        if (scalar == 13 || scalar == 10 && !skip) { if (_line != int.MaxValue) _line++; _column = 1; }
        else if (!skip) _column = _column > int.MaxValue - count ? int.MaxValue : _column + count;
        if (skip) return false;
        return Process(scalar == 13 ? 10 : scalar);
    }

    private bool Process(int c)
    {
        if (_entity) { Entity(c); return false; }
        switch (_state)
        {
            case State.Content:
                if (c == '<') { _markupOffset = _bytes; _state = State.Markup; _tail = 0; if (_valueLength != 0) return ValueEvent(); }
                else
                {
                    if (_depth == 0) { if (!Space(c)) throw Error("Text outside root element."); }
                    else if (c == '&') BeginEntity();
                    else { if (c == '>' && _tail >= 2) throw Error("]] > without whitespace is forbidden in text."); _tail = c == ']' ? Math.Min(2, _tail + 1) : 0; AppendValue(c); }
                }
                break;
            case State.Markup:
                if (c == '/') { _state = State.EndName; _nameLength = 0; }
                else if (c == '!') { _state = State.Bang; _bangIndex = 0; }
                else if (c == '?') { _state = State.PiName; _nameLength = 0; }
                else { _state = State.StartName; _nameLength = 0; AddName(c); }
                break;
            case State.Bang:
                string pattern = _bangIndex < 0 ? "[CDATA[" : "--";
                int index = _bangIndex < 0 ? -_bangIndex - 1 : _bangIndex;
                if (index == 0 && c == '[') { _bangIndex = -2; break; }
                if (index >= pattern.Length || c != pattern[index]) throw Error("DTD and unsupported declarations are prohibited.");
                index++;
                if (index == pattern.Length)
                {
                    _state = _bangIndex < 0 ? State.CData : State.Comment; _tail = 0;
                    if (_state == State.CData && _depth == 0) throw Error("CDATA outside root element.");
                }
                else _bangIndex = _bangIndex < 0 ? -index - 1 : index;
                break;
            case State.StartName:
                if (NameCharacter(c, _nameLength == 0)) AddName(c);
                else
                {
                    ValidateName();
                    if (_rootClosed) throw Error("Multiple root elements.");
                    if (_depth >= _options.MaxDepth) throw Error("Maximum XML depth exceeded.");
                    Grow(ref _frames, _depth + 1, _options.MaxDepth);
                    int start = _arenaLength; StoreName();
                    _frames[_depth++] = new Frame { Name = _eventName, Length = _eventLength, ArenaBase = start, BindingBase = _bindingCount };
                    _rootSeen = true; _attributeCount = 0; _state = State.Tag; _space = false; _replay = c;
                    Token = XmlWeaveToken.StartElement; return true;
                }
                break;
            case State.Tag:
                if (Space(c)) { _space = true; break; }
                if (c == '>') { _state = State.Content; Header(); return true; }
                if (c == '/') { _state = State.EmptyEnd; break; }
                if (!_space) throw Error("Attributes require whitespace.");
                _nameLength = 0; AddName(c); _state = State.AttributeName; _space = false;
                break;
            case State.AttributeName:
                if (NameCharacter(c, false)) AddName(c);
                else
                {
                    ValidateName(); StoreName();
                    if (_attributeCount >= _options.MaxAttributesPerElement) throw Error("Too many attributes.");
                    Grow(ref _attributes, _attributeCount + 1, _options.MaxAttributesPerElement);
                    for (int i = 0; i < _attributeCount; i++)
                        if (Name.SequenceEqual(_arena.AsSpan(_attributes[i].Name, _attributes[i].Length))) throw Error("Duplicate attribute.");
                    _attributes[_attributeCount++] = new AttributeInfo { Name = _eventName, Length = _eventLength };
                    _namespaceValue = IsNamespaceDeclaration; _namespaceStart = _arenaLength;
                    _state = State.Equals; _replay = c; Token = XmlWeaveToken.Attribute; return true;
                }
                break;
            case State.Equals:
                if (Space(c)) break;
                if (c != '=') throw Error("Expected attribute equals sign.");
                _state = State.Quote; break;
            case State.Quote:
                if (Space(c)) break;
                if (c is not ('\'' or '"')) throw Error("Expected quoted attribute value.");
                _quote = c; _state = State.Value; break;
            case State.Value:
                if (c == _quote)
                {
                    _state = State.Tag; _space = false;
                    if (_namespaceValue) AddBinding();
                    if (_valueLength != 0) { _attributeEndPending = true; return ValueEvent(true); }
                    Token = XmlWeaveToken.EndAttribute; return true;
                }
                if (c == '<') throw Error("Literal < in attribute.");
                if (c == '&') BeginEntity(); else AppendValue(Space(c) ? ' ' : c);
                break;
            case State.EmptyEnd:
                if (c != '>') throw Error("Expected />.");
                _state = State.Content; _empty = true; Header(); return true;
            case State.EndName:
                if (NameCharacter(c, _nameLength == 0)) AddName(c);
                else
                {
                    ValidateName();
                    if (_depth == 0 || !_name.AsSpan(0, _nameLength).SequenceEqual(_arena.AsSpan(_frames[_depth - 1].Name, _frames[_depth - 1].Length))) throw Error("Mismatched end element.");
                    _state = State.EndSpace; _replay = c;
                }
                break;
            case State.EndSpace:
                if (Space(c)) break;
                if (c != '>') throw Error("Expected closing >.");
                _state = State.Content; End(); return true;
            case State.Comment:
                if (_tail == 2) { if (c != '>') throw Error("-- is forbidden inside comments."); _state = State.Content; _tail = 0; }
                else _tail = c == '-' ? _tail + 1 : 0;
                break;
            case State.CData:
                if (c == ']') { if (_tail == 2) AppendValue(']'); else _tail++; }
                else if (c == '>' && _tail == 2) { _tail = 0; _state = State.Content; }
                else { while (_tail > 0) { AppendValue(']'); _tail--; } AppendValue(c); }
                break;
            case State.PiName:
                if (NameCharacter(c, _nameLength == 0)) AddName(c);
                else
                {
                    ValidateName();
                    _piDeclaration = _name.AsSpan(0, _nameLength).SequenceEqual("xml");
                    if (!_piDeclaration && _name.AsSpan(0, _nameLength).Equals("xml", StringComparison.OrdinalIgnoreCase)) throw Error("Reserved PI target.");
                    if (_piDeclaration && (_rootSeen || _markupOffset != (_bom ? 4 : 1))) throw Error("XML declaration must be first.");
                    if (!Space(c) && c != '?') throw Error("Invalid processing instruction.");
                    _piLength = 0; _piSpace = Space(c); _tail = c == '?' ? 1 : 0; _state = State.PiBody;
                }
                break;
            case State.PiBody:
                if (c == '>' && _tail == 1)
                {
                    if (_piDeclaration) Declaration();
                    _state = State.Content; _tail = 0; break;
                }
                if (_piDeclaration)
                {
                    if (_tail == 1) AddPi('?');
                    if (c != '?') AddPi(c);
                }
                _tail = c == '?' ? 1 : 0;
                break;
        }
        return false;
    }

    private bool ValueEvent(bool attribute = false)
    {
        if (_valueLength == 0) return false;
        Token = attribute || _state == State.Value ? XmlWeaveToken.AttributeValue : XmlWeaveToken.Text;
        return true;
    }
    private void AppendValue(int c)
    {
        if (c <= 0xffff) AddChar((char)c);
        else { c -= 0x10000; AddChar((char)(0xd800 + (c >> 10))); AddChar((char)(0xdc00 + (c & 1023))); }
    }
    private void AddChar(char c)
    {
        _value[_valueLength++] = c;
        if (_state == State.Value && _namespaceValue) Arena(c);
    }
    private void BeginEntity() { _entity = true; _numeric = _hex = false; _entityLength = _entityScalar = _entityDigits = 0; _tail = 0; }
    private void Entity(int c)
    {
        if (_entityLength == 0 && c == '#') { _numeric = true; _entityLength++; return; }
        if (_numeric && _entityLength == 1 && c == 'x') { _hex = true; _entityLength++; return; }
        if (c == ';')
        {
            int scalar;
            if (_numeric) { if (_entityDigits == 0 || !IsXmlCharacter(_entityScalar)) throw Error("Invalid character reference."); scalar = _entityScalar; }
            else
            {
                ReadOnlySpan<char> name = _entityName[.._entityLength];
                scalar = name switch { "amp" => '&', "lt" => '<', "gt" => '>', "quot" => '"', "apos" => '\'', _ => throw Error("Unknown entity reference.") };
            }
            _entity = false; AppendValue(scalar); return;
        }
        if (_numeric)
        {
            int digit = c is >= '0' and <= '9' ? c - '0' : _hex && c is >= 'a' and <= 'f' ? c - 'a' + 10 : _hex && c is >= 'A' and <= 'F' ? c - 'A' + 10 : -1;
            int radix = _hex ? 16 : 10;
            if (digit < 0 || digit >= radix || _entityScalar > (0x10ffff - digit) / radix) throw Error("Invalid character reference.");
            _entityScalar = _entityScalar * radix + digit; _entityDigits = 1; _entityLength = 3;
        }
        else { if (_entityLength == 5 || c > 127) throw Error("Unknown entity reference."); _entityName[_entityLength++] = (char)c; }
    }
    private void AddName(int c)
    {
        if (!NameCharacter(c, _nameLength == 0)) throw Error("Invalid XML name.");
        int count = c > 0xffff ? 2 : 1;
        if (count > _options.MaxNameCharacters - _nameLength) throw Error("XML name too long.");
        Grow(ref _name, _nameLength + count, _options.MaxNameCharacters);
        if (count == 1) _name[_nameLength++] = (char)c;
        else { c -= 0x10000; _name[_nameLength++] = (char)(0xd800 + (c >> 10)); _name[_nameLength++] = (char)(0xdc00 + (c & 1023)); }
    }
    private void ValidateName()
    {
        ReadOnlySpan<char> name = _name.AsSpan(0, _nameLength);
        int colon = name.IndexOf(':');
        if (name.IsEmpty || colon == 0 || colon == name.Length - 1) throw Error("Invalid qualified XML name.");
        int local = colon < 0 ? 0 : colon + 1;
        Rune.DecodeFromUtf16(name[local..], out Rune first, out _);
        if (!NameStart(first.Value) || colon >= 0 && name[(colon + 1)..].IndexOf(':') >= 0)
            throw Error("Invalid qualified XML name.");
    }
    private void StoreName()
    {
        _eventName = _arenaLength; _eventLength = _nameLength;
        for (int i = 0; i < _nameLength; i++) Arena(_name[i]);
    }
    private void Arena(char c)
    {
        if (_arenaLength >= _options.MaxMetadataCharacters) throw Error("Maximum live XML metadata exceeded.");
        Grow(ref _arena, _arenaLength + 1, _options.MaxMetadataCharacters); _arena[_arenaLength++] = c;
    }
    private void AddBinding()
    {
        AttributeInfo a = _attributes[_attributeCount - 1];
        int prefix = a.Name + (a.Length == 5 ? 5 : 6), length = a.Length == 5 ? 0 : a.Length - 6;
        ReadOnlySpan<char> p = _arena.AsSpan(prefix, length), uri = _arena.AsSpan(_namespaceStart, _arenaLength - _namespaceStart);
        if (p.SequenceEqual("xmlns") || uri.SequenceEqual("http://www.w3.org/2000/xmlns/")
            || p.SequenceEqual("xml") != uri.SequenceEqual("http://www.w3.org/XML/1998/namespace") || length != 0 && uri.IsEmpty)
            throw Error("Invalid namespace binding.");
        Grow(ref _bindings, _bindingCount + 1, _options.MaxMetadataCharacters);
        _bindings[_bindingCount++] = new Binding { Prefix = prefix, PrefixLength = length, Uri = _namespaceStart, UriLength = uri.Length };
    }
    private ReadOnlySpan<char> Resolve(ReadOnlySpan<char> prefix)
    {
        if (prefix.SequenceEqual("xml")) return "http://www.w3.org/XML/1998/namespace";
        if (prefix.SequenceEqual("xmlns")) throw Error("Reserved xmlns prefix.");
        for (int i = _bindingCount - 1; i >= 0; i--)
        {
            Binding b = _bindings[i];
            if (prefix.SequenceEqual(_arena.AsSpan(b.Prefix, b.PrefixLength))) return _arena.AsSpan(b.Uri, b.UriLength);
        }
        if (!prefix.IsEmpty) throw Error("Undeclared namespace prefix.");
        return default;
    }
    private ReadOnlySpan<char> Namespace(ReadOnlySpan<char> name, bool attribute)
    {
        int colon = name.IndexOf(':');
        return colon < 0 ? attribute ? default : Resolve(default) : Resolve(name[..colon]);
    }
    private void Header()
    {
        Frame f = _frames[_depth - 1]; _eventName = f.Name; _eventLength = f.Length;
        ReadOnlySpan<char> elementNamespace = Namespace(Name, false);
        IsUnqualifiedElement = Name.IndexOf(':') < 0 && elementNamespace.IsEmpty;
        HasNilAttribute = false;
        for (int i = 0; i < _attributeCount; i++)
        {
            AttributeInfo a = _attributes[i]; ReadOnlySpan<char> name = _arena.AsSpan(a.Name, a.Length);
            if (name.SequenceEqual("xmlns") || name.StartsWith("xmlns:")) continue;
            ReadOnlySpan<char> ns = Namespace(name, true), local = name[(name.IndexOf(':') + 1)..];
            if (local.SequenceEqual("nil") && ns.SequenceEqual("urn:xmlweave:null")) HasNilAttribute = true;
            for (int j = 0; j < i; j++)
            {
                AttributeInfo other = _attributes[j]; ReadOnlySpan<char> n = _arena.AsSpan(other.Name, other.Length);
                if (n.SequenceEqual("xmlns") || n.StartsWith("xmlns:")) continue;
                if (local.SequenceEqual(n[(n.IndexOf(':') + 1)..]) && ns.SequenceEqual(Namespace(n, true))) throw Error("Duplicate expanded attribute.");
            }
        }
        Token = XmlWeaveToken.EndStartElement;
    }
    private void End()
    {
        Frame f = _frames[_depth - 1]; _eventName = f.Name; _eventLength = f.Length;
        _pop = true; Token = XmlWeaveToken.EndElement;
    }
    private void Pop()
    {
        Frame f = _frames[--_depth]; _arenaLength = f.ArenaBase; _bindingCount = f.BindingBase; _pop = false;
        if (_depth == 0) _rootClosed = true;
    }
    private void AddPi(int c)
    {
        if (_piLength >= _options.MaxNameCharacters) throw Error("XML declaration too long.");
        Grow(ref _name, _piLength + 2, _options.MaxNameCharacters); _name[_piLength++] = (char)c;
    }
    private void Declaration()
    {
        if (!_piSpace) throw Error("XML declaration requires version.");
        ReadOnlySpan<char> s = _name.AsSpan(0, _piLength); int i = 0;
        DeclarationField(s, ref i, "version", "1.0", null);
        Skip(s, ref i);
        if (s[i..].StartsWith("encoding")) { DeclarationField(s, ref i, "encoding", "UTF-8", "utf-8"); Skip(s, ref i); }
        if (s[i..].StartsWith("standalone")) { DeclarationField(s, ref i, "standalone", "yes", "no"); Skip(s, ref i); }
        if (i != s.Length) throw Error("Invalid XML declaration.");
    }
    private void DeclarationField(ReadOnlySpan<char> s, ref int i, string name, string expected, string? alternative)
    {
        Skip(s, ref i);
        if (!s[i..].StartsWith(name)) throw Error("Invalid XML declaration."); i += name.Length; Skip(s, ref i);
        if (i >= s.Length || s[i++] != '=') throw Error("Invalid XML declaration."); Skip(s, ref i);
        if (i >= s.Length || s[i] is not ('\'' or '"')) throw Error("Invalid XML declaration.");
        char q = s[i++]; int start = i; while (i < s.Length && s[i] != q) i++;
        if (i == s.Length || !(s[start..i].Equals(expected, name == "encoding" ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal) || alternative != null && s[start..i].SequenceEqual(alternative))) throw Error("Unsupported XML declaration.");
        i++;
        if (i < s.Length && !Space(s[i])) throw Error("Declaration fields require whitespace.");
    }
    private static void Skip(ReadOnlySpan<char> s, ref int i) { while (i < s.Length && Space(s[i])) i++; }
    private static bool Space(int c) => c is 9 or 10 or 13 or 32;
    internal static bool IsXmlCharacter(int c) => c is 9 or 10 or 13 || c >= 0x20 && c <= 0xd7ff || c >= 0xe000 && c <= 0xfffd || c >= 0x10000 && c <= 0x10ffff;
    private static bool NameStart(int c) => c == '_' || c is >= 'A' and <= 'Z' || c is >= 'a' and <= 'z'
        || c is >= 0xc0 and <= 0xd6 || c is >= 0xd8 and <= 0xf6 || c is >= 0xf8 and <= 0x2ff || c is >= 0x370 and <= 0x37d
        || c is >= 0x37f and <= 0x1fff || c is >= 0x200c and <= 0x200d || c is >= 0x2070 and <= 0x218f
        || c is >= 0x2c00 and <= 0x2fef || c is >= 0x3001 and <= 0xd7ff || c is >= 0xf900 and <= 0xfdcf
        || c is >= 0xfdf0 and <= 0xfffd || c is >= 0x10000 and <= 0xeffff;
    private static bool NameCharacter(int c, bool first) => NameStart(c) || c == ':' || !first && (c is '-' or '.' or 0xb7 || c is >= '0' and <= '9' || c is >= 0x300 and <= 0x36f || c is >= 0x203f and <= 0x2040);
    internal static void Grow<T>(ref T[] array, int count, int limit)
    {
        if (count <= array.Length) return;
        T[] next = ArrayPool<T>.Shared.Rent((int)Math.Min(limit, Math.Max(count, (long)array.Length * 2)));
        array.AsSpan().CopyTo(next); ArrayPool<T>.Shared.Return(array, RuntimeHelpers.IsReferenceOrContainsReferences<T>()); array = next;
    }
    /// <summary>Create a format exception using the current structural path and position.</summary>
    public XmlWeaveException Error(string message, Exception? inner = null)
    {
        var path = new StringBuilder();
        for (int i = 0; i < _depth; i++) path.Append('/').Append(_arena.AsSpan(_frames[i].Name, _frames[i].Length));
        return new XmlWeaveException(message, path.Length == 0 ? "/" : path.ToString(), _line, _column, inner);
    }
    /// <summary>Return pooled storage and release the active read; leave the pipe open.</summary>
    public void Dispose()
    {
        if (_disposed) return; _disposed = true;
        try { if (_hasRead) _input.AdvanceTo(_remaining.Start, _remaining.Start); }
        finally
        {
            ArrayPool<char>.Shared.Return(_arena); ArrayPool<char>.Shared.Return(_name); ArrayPool<char>.Shared.Return(_value);
            ArrayPool<Frame>.Shared.Return(_frames); ArrayPool<AttributeInfo>.Shared.Return(_attributes); ArrayPool<Binding>.Shared.Return(_bindings);
            _remaining = default;
        }
    }
}
