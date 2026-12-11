using System;

namespace XmlWeave;

/// <summary>Streaming resource limits. Total document length is independent of buffer sizes.</summary>
public sealed class XmlWeaveOptions
{
    internal static readonly XmlWeaveOptions Default = new();
    /// <summary>Maximum serialized UTF-16 characters, including markup.</summary>
    public long MaxCharacters { get; init; } = long.MaxValue;
    /// <summary>Maximum element depth.</summary>
    public int MaxDepth { get; init; } = 64;
    /// <summary>Maximum characters in an XML name.</summary>
    public int MaxNameCharacters { get; init; } = 1024;
    /// <summary>Maximum live names and namespace metadata, independent of text size.</summary>
    public int MaxMetadataCharacters { get; init; } = 65536;
    /// <summary>Maximum attributes on one element.</summary>
    public int MaxAttributesPerElement { get; init; } = 256;
    /// <summary>Maximum materialized string or converter value; does not limit chunked text.</summary>
    public int MaxValueCharacters { get; init; } = int.MaxValue;
    /// <summary>Maximum built-in or custom scalar lexical length.</summary>
    public int MaxScalarCharacters { get; init; } = 4096;
    /// <summary>Decoded text chunk size.</summary>
    public int TextChunkCharacters { get; init; } = 4096;
    /// <summary>Flush after approximately this many bytes; bounded markup may exceed it.</summary>
    public int FlushThresholdBytes { get; init; } = 16384;
    /// <summary>Insert newlines between elements.</summary>
    public bool NewLineOnElements { get; init; }
    /// <summary>Indent formatting lines.</summary>
    public bool Indent { get; init; }
    /// <summary>Insert newlines before attributes.</summary>
    public bool NewLineOnAttributes { get; init; }
    /// <summary>Spaces or tabs used for indentation.</summary>
    public string IndentChars { get; init; } = "  ";
    /// <summary>XML line separator.</summary>
    public string NewLineChars { get; init; } = "\n";
    /// <summary>Validate all limits before touching input or output.</summary>
    public void Validate()
    {
        if (MaxCharacters <= 0 || MaxDepth <= 0 || MaxNameCharacters <= 0 || MaxMetadataCharacters < MaxNameCharacters
            || MaxAttributesPerElement <= 0 || MaxValueCharacters <= 0 || MaxScalarCharacters <= 0
            || TextChunkCharacters < 8 || TextChunkCharacters > 1048576 || FlushThresholdBytes < 32)
            throw new ArgumentOutOfRangeException(nameof(XmlWeaveOptions));
        ArgumentNullException.ThrowIfNull(IndentChars);
        foreach (char c in IndentChars)
            if (c is not (' ' or '\t')) throw new ArgumentException("Indentation must contain spaces or tabs.");
        if (IndentChars.Length > MaxNameCharacters) throw new ArgumentException("Indentation is too long.");
        if (NewLineChars is not ("\n" or "\r" or "\r\n")) throw new ArgumentException("Invalid newline.");
    }
}
