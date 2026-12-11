using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace XmlWeave;

/// <summary>Optional text-block presentation for existing XML trees; does not clone or mutate the input on write.</summary>
public sealed partial class XmlWeaveTextFormatter
{
    /// <summary>Write an existing XML tree, preserving its comments and optional layout without cloning it.</summary>
    public void Write(Stream output, XContainer root, bool omitXmlDeclaration = true, bool preserveDocumentWhitespace = false)
    {
        var settings = new XmlWriterSettings
        {
            Encoding = new UTF8Encoding(false),
            OmitXmlDeclaration = omitXmlDeclaration,
            Indent = true,
            IndentChars = this.options.IndentChars,
            NewLineChars = "\n",
            NewLineOnAttributes = true,
            NewLineHandling = NewLineHandling.Entitize
        };
        using (var writer = XmlWriter.Create(output, settings))
        {
            if (root is XElement element)
            {
                WriteElement(writer, element, this.CreateContext(element, null), preserveDocumentWhitespace);
            }
            else if (root is XDocument document)
            {
                foreach (var node in document.Nodes())
                {
                    WriteNode(writer, node, null, preserveDocumentWhitespace);
                }
            }
            else
            {
                throw new ArgumentException("Only XML documents and elements are supported.", nameof(root));
            }
        }
    }

    private void WriteNode(XmlWriter writer, XNode node, XmlWeaveTextElement? parent, bool preserveWhitespace)
    {
        if (node is XElement element)
        {
            WriteElement(writer, element, this.CreateContext(element, parent), preserveWhitespace);
        }
        else
        {
            node.WriteTo(writer);
        }
    }

    private void WriteElement(XmlWriter writer, XElement element, XmlWeaveTextElement context, bool preserveWhitespace)
    {
        var prefix = element.GetPrefixOfNamespace(element.Name.Namespace);
        writer.WriteStartElement(prefix, element.Name.LocalName, element.Name.NamespaceName);
        foreach (var attribute in element.Attributes())
        {
            if (attribute.IsNamespaceDeclaration)
            {
                if (attribute.Name.LocalName == "xmlns")
                {
                    writer.WriteAttributeString("xmlns", attribute.Value);
                }
                else
                {
                    writer.WriteAttributeString("xmlns", attribute.Name.LocalName, XNamespace.Xmlns.NamespaceName, attribute.Value);
                }
            }
            else
            {
                var attributePrefix = element.GetPrefixOfNamespace(attribute.Name.Namespace);
                writer.WriteAttributeString(attributePrefix, attribute.Name.LocalName, attribute.Name.NamespaceName, attribute.Value);
            }
        }
        if (this.SelectsText(element, context))
        {
            WriteBlock(writer, element.Value, context.Depth);
        }
        else
        {
            var skipWhitespace = !preserveWhitespace && element.HasElements
                && !element.Nodes().OfType<XText>().Any(text => !string.IsNullOrWhiteSpace(text.Value));
            foreach (var node in element.Nodes())
            {
                if (skipWhitespace && node is XText text && string.IsNullOrWhiteSpace(text.Value))
                {
                    continue;
                }
                WriteNode(writer, node, context, preserveWhitespace);
            }
        }
        if (element.IsEmpty)
        {
            writer.WriteEndElement();
        }
        else
        {
            writer.WriteFullEndElement();
        }
    }

    private void WriteBlock(XmlWriter writer, string value, int depth)
    {
        if (depth < 0 || depth >= this.options.MaxDepth)
        {
            throw new ArgumentOutOfRangeException(nameof(depth));
        }
        if (value.Length == 0)
        {
            return;
        }
        var indent = string.Concat(Enumerable.Repeat(this.options.IndentChars, depth + 1));
        var closingIndent = string.Concat(Enumerable.Repeat(this.options.IndentChars, depth));
        writer.WriteString(this.padding);
        writer.WriteString(indent);
        var buffer = new char[4097];
        var used = 0;
        for (var index = 0; index < value.Length; index++)
        {
            var character = value[index];
            if (character == '\r')
            {
                if (index + 1 < value.Length && value[index + 1] == '\n')
                {
                    index++;
                }
                character = '\n';
            }
            buffer[used++] = character;
            if ((used >= 4096 && !char.IsHighSurrogate(character)) || character == '\n')
            {
                writer.WriteChars(buffer, 0, used);
                used = 0;
            }
            if (character == '\n')
            {
                writer.WriteString(indent);
            }
        }
        if (used > 0)
        {
            writer.WriteChars(buffer, 0, used);
        }
        writer.WriteString(this.padding);
        writer.WriteString(closingIndent);
    }

    /// <summary>Restore selected values in an explicitly supplied XML tree.</summary>
    public void RestoreText(XElement root)
    {
        this.VisitText(root, this.ParentContext(root), restore: true);
    }

    /// <summary>Detect selected values that still contain CRLF or CR line endings.</summary>
    public bool HasNonNormalizedNewlines(XElement root)
    {
        return this.VisitText(root, this.ParentContext(root), restore: false);
    }


    private string RestoreBlock(string value)
    {
        ArgumentNullException.ThrowIfNull(value);

        value = NormalizeLineEndings(value);
        var padding = this.padding;
        if (!value.StartsWith(padding, StringComparison.Ordinal))
        {
            return value;
        }
        var footer = value.LastIndexOf(padding, StringComparison.Ordinal);
        if (footer < padding.Length)
        {
            return value;
        }
        var closingIndent = value.Substring(footer + padding.Length);
        foreach (var character in closingIndent)
        {
            if (character is not (' ' or '\t'))
            {
                return value;
            }
        }
        var prefix = closingIndent + this.options.IndentChars;
        var result = new StringBuilder(footer - padding.Length);
        var position = padding.Length;
        while (position < footer)
        {
            if (!value.AsSpan(position, footer - position).StartsWith(prefix.AsSpan(), StringComparison.Ordinal))
            {
                return value;
            }
            position += prefix.Length;
            while (position < footer)
            {
                var character = value[position++];
                result.Append(character);
                if (character != '\n')
                {
                    continue;
                }
                break;
            }
        }
        return result.ToString();
    }

}
