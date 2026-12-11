using System;

namespace XmlWeave;

/// <summary>Invariant scalar conversion without intermediate strings. Instances must be thread safe.</summary>
public interface IXmlWeaveConverter<T>
{
    /// <summary>Format decoded text; return false if storage is too small. XmlWeave supplies escaping.</summary>
    bool TryFormat(T value, Span<char> destination, out int written);
    /// <summary>Parse decoded XML text borrowed for this call only.</summary>
    T Parse(ReadOnlySpan<char> value);
}
