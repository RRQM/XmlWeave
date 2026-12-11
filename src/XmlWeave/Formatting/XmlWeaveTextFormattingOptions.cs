using System;
using System.Collections.Generic;

namespace XmlWeave;

/// <summary>Opt-in presentation of selected multiline element values; does not change model serialization defaults.</summary>
public sealed class XmlWeaveTextFormattingOptions
{
    /// <summary>Declare which pure-text elements use the indented block representation.</summary>
    public XmlWeaveTextFormattingOptions(Func<XmlWeaveTextElement, bool> selectIndentedText)
    {
        ArgumentNullException.ThrowIfNull(selectIndentedText);
        this.SelectIndentedText = selectIndentedText;
    }

    /// <summary>Selection policy. It must not retain the borrowed context or change options during a session; shared policies must be thread-safe.</summary>
    public Func<XmlWeaveTextElement, bool> SelectIndentedText { get; }
    /// <summary>Attribute names needed by the selection policy; other values are copied in bounded chunks.</summary>
    public IReadOnlyList<string> ContextAttributeNames { get; init; } = Array.Empty<string>();
    /// <summary>Spaces or tabs added per XML depth.</summary>
    public string IndentChars { get; init; } = "    ";
    /// <summary>LF characters surrounding a nonempty text block.</summary>
    public int SurroundingLineBreaks { get; init; } = 2;
    /// <summary>Maximum active element depth, independent of total document size.</summary>
    public int MaxDepth { get; init; } = 256;
    /// <summary>Maximum characters materialized for one requested context attribute.</summary>
    public int MaxContextAttributeCharacters { get; init; } = 65536;

    internal void Validate()
    {
        ArgumentNullException.ThrowIfNull(this.IndentChars);
        ArgumentNullException.ThrowIfNull(this.ContextAttributeNames);
        if (this.SurroundingLineBreaks is < 1 or > 16 || this.MaxDepth < 1 || this.MaxContextAttributeCharacters < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(XmlWeaveTextFormattingOptions));
        }
        foreach (var character in this.IndentChars)
        {
            if (character is not (' ' or '\t'))
            {
                throw new ArgumentException("Indentation must contain only spaces or tabs.");
            }
        }
        foreach (var name in this.ContextAttributeNames)
        {
            System.Xml.XmlConvert.VerifyNCName(name);
        }
    }
}
