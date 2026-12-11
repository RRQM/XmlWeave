using System.Collections.Generic;

namespace XmlWeave;

/// <summary>Metadata for selecting a text element; only the active ancestor chain is retained.</summary>
public sealed class XmlWeaveTextElement
{
    private readonly IReadOnlyDictionary<string, string> attributes;

    internal XmlWeaveTextElement(string name, string namespaceName, XmlWeaveTextElement? parent,
        IReadOnlyDictionary<string, string> attributes, bool hasNilAttribute)
    {
        this.Name = name;
        this.NamespaceName = namespaceName;
        this.Parent = parent;
        this.attributes = attributes;
        this.HasNilAttribute = hasNilAttribute;
        this.Depth = parent is null ? 0 : parent.Depth + 1;
    }

    /// <summary>Local element name.</summary>
    public string Name { get; }
    /// <summary>Resolved element namespace.</summary>
    public string NamespaceName { get; }
    /// <summary>Parent metadata, without its content or siblings.</summary>
    public XmlWeaveTextElement? Parent { get; }
    /// <summary>Zero-based XML depth.</summary>
    public int Depth { get; }
    /// <summary>Whether the canonical null-marker attribute is present.</summary>
    public bool HasNilAttribute { get; }
    /// <summary>Read an attribute explicitly requested by the formatting options.</summary>
    public string? GetAttribute(string name)
    {
        return this.attributes.TryGetValue(name, out var value) ? value : null;
    }
}
