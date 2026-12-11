using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace XmlWeave;

/// <summary>Explicit XML tree and document adapters for callers whose contracts require an existing tree.</summary>
/// <remarks>Streams remain caller-owned. Tree-returning methods materialize the requested tree; EnumerateElements materializes one matched subtree at a time.</remarks>
public static class XmlWeaveDocument
{
    /// <summary>The null marker used by generated model contracts.</summary>
    public static readonly XName NilAttributeName = XName.Get("nil", "urn:xmlweave:null");

    /// <summary>Create a null element without a model round trip.</summary>
    public static XElement CreateNullElement(string name) => new(name, new XAttribute(NilAttributeName, true));

    /// <summary>Test the contract's explicit null marker.</summary>
    public static bool IsNullElement(XElement element) => (string?)element.Attribute(NilAttributeName) is "true" or "1";

    /// <summary>Create a borrowed-stream reader with DTD/external resolution disabled and no document size cap.</summary>
    public static XmlReader CreateReader(Stream input, bool ignoreWhitespace = false) => XmlReader.Create(input, ReaderSettings(ignoreWhitespace));

    /// <summary>Create a borrowed-text reader with the same document validation policy.</summary>
    public static XmlReader CreateReader(TextReader input, bool ignoreWhitespace = false) => XmlReader.Create(input, ReaderSettings(ignoreWhitespace));

    private static XmlReaderSettings ReaderSettings(bool ignoreWhitespace) => new()
    {
        DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 0,
        CloseInput = false, IgnoreWhitespace = ignoreWhitespace
    };

    /// <summary>Create a UTF-8 writer without a BOM; leave the output stream open.</summary>
    public static XmlWriter CreateWriter(Stream output, bool omitXmlDeclaration = true, bool indent = true,
        string indentChars = "    ", bool newLineOnAttributes = true)
        => XmlWriter.Create(output, WriterSettings(omitXmlDeclaration, indent, indentChars, newLineOnAttributes));

    private static XmlWriterSettings WriterSettings(bool omitDeclaration, bool indent, string indentChars, bool attributeLines) => new()
    {
        Encoding = new UTF8Encoding(false), OmitXmlDeclaration = omitDeclaration, Indent = indent,
        IndentChars = indentChars, NewLineChars = "\n", NewLineOnAttributes = attributeLines,
        NewLineHandling = NewLineHandling.Entitize, CloseOutput = false
    };

    /// <summary>Read one document root and validate all trailing input.</summary>
    public static XElement ReadElement(Stream input, LoadOptions options = LoadOptions.PreserveWhitespace)
    {
        using var reader = CreateReader(input);
        var element = XElement.Load(reader, options);
        EnsureEnd(reader);
        return element;
    }

    /// <summary>Read a document including comments and its declaration.</summary>
    public static XDocument ReadDocument(Stream input, LoadOptions options = LoadOptions.PreserveWhitespace)
    {
        using var reader = CreateReader(input);
        return ReadDocument(reader, options);
    }

    /// <summary>Read a document through an already configured cursor and validate trailing input.</summary>
    public static XDocument ReadDocument(XmlReader reader, LoadOptions options = LoadOptions.PreserveWhitespace)
    {
        var document = XDocument.Load(reader, options);
        EnsureEnd(reader);
        return document;
    }

    /// <summary>Parse an explicitly supplied in-memory XML string.</summary>
    public static XElement ParseElement(string text, LoadOptions options = LoadOptions.PreserveWhitespace)
    {
        using var input = new StringReader(text);
        using var reader = CreateReader(input);
        var element = XElement.Load(reader, options);
        EnsureEnd(reader);
        return element;
    }

    /// <summary>Validate text without creating a document tree.</summary>
    public static void Validate(string text)
    {
        using var input = new StringReader(text);
        using var reader = CreateReader(input);
        var root = false;
        while (reader.Read())
        {
            root |= reader.NodeType == XmlNodeType.Element;
        }
        if (!root)
        {
            throw new XmlException("The XML document has no root element.");
        }
    }

    /// <summary>Write a caller-provided tree directly to the stream without a document string or byte array.</summary>
    public static void Write(Stream output, XContainer root, bool omitXmlDeclaration = true, bool indent = true,
        string indentChars = "    ", bool newLineOnAttributes = true)
    {
        using var writer = CreateWriter(output, omitXmlDeclaration, indent, indentChars, newLineOnAttributes);
        root.WriteTo(writer);
    }

    /// <summary>Atomically write a UTF-8 tree to disk; unchanged bytes retain the existing file and timestamp.</summary>
    public static bool WriteFile(string path, XContainer root, bool omitXmlDeclaration = true)
    {
        path = Path.GetFullPath(path);
        var pending = path + "." + Guid.NewGuid().ToString("N") + ".saving";
        try
        {
            using (var output = new FileStream(pending, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
            {
                Write(output, root, omitXmlDeclaration);
                output.Flush(true);
                if (File.Exists(path))
                {
                    using var previous = File.OpenRead(path);
                    output.Position = 0;
                    if (EqualStreams(previous, output))
                    {
                        return false;
                    }
                }
            }
            File.Move(pending, path, overwrite: true);
            return true;
        }
        finally
        {
            if (File.Exists(pending))
            {
                File.Delete(pending);
            }
        }
    }

    private static bool EqualStreams(Stream left, Stream right)
    {
        if (left.Length != right.Length)
        {
            return false;
        }
        Span<byte> buffer = stackalloc byte[8192];
        Span<byte> other = stackalloc byte[8192];
        int count;
        while ((count = left.Read(buffer)) > 0)
        {
            right.ReadExactly(other[..count]);
            if (!buffer[..count].SequenceEqual(other[..count]))
            {
                return false;
            }
        }
        return true;
    }

    /// <summary>Produce text only when the caller explicitly needs a string.</summary>
    public static string ToText(XNode node, bool indent = true)
    {
        using var text = new StringWriter(CultureInfo.InvariantCulture);
        using (var writer = XmlWriter.Create(text, WriterSettings(true, indent, "  ", false)))
        {
            node.WriteTo(writer);
        }
        return text.ToString();
    }

    /// <summary>Format/minify an editor string by copying nodes incrementally, without a DOM.</summary>
    public static string FormatText(string text, bool indent = true)
    {
        using var input = new StringReader(text);
        using var output = new StringWriter(CultureInfo.InvariantCulture);
        using var reader = CreateReader(input, ignoreWhitespace: true);
        using (var writer = XmlWriter.Create(output, WriterSettings(true, indent, "  ", false)))
        {
            var root = false;
            reader.Read();
            while (!reader.EOF)
            {
                if (reader.NodeType == XmlNodeType.XmlDeclaration)
                {
                    reader.Read();
                    continue;
                }
                root |= reader.NodeType == XmlNodeType.Element;
                writer.WriteNode(reader, false);
            }
            if (!root)
            {
                throw new XmlException("The XML document has no root element.");
            }
        }
        return output.ToString();
    }

    /// <summary>Read matching subtrees sequentially; the caller owns each returned tree.</summary>
    public static IEnumerable<XElement> EnumerateElements(Stream input, XName name)
    {
        using var reader = CreateReader(input);
        reader.Read();
        while (!reader.EOF)
        {
            if (reader.NodeType == XmlNodeType.Element && reader.LocalName == name.LocalName && reader.NamespaceURI == name.NamespaceName)
            {
                yield return ReadCurrentElement(reader);
            }
            else
            {
                reader.Read();
            }
        }
    }

    /// <summary>Read only the current element, leaving the cursor at the next node.</summary>
    public static XElement ReadCurrentElement(XmlReader reader) => (XElement)XNode.ReadFrom(reader);

    /// <summary>Materialize the current element's names and attributes, without its body.</summary>
    public static XElement ReadAttributes(XmlReader reader)
    {
        var element = new XElement(XName.Get(reader.LocalName, reader.NamespaceURI));
        if (reader.MoveToFirstAttribute())
        {
            do
            {
                var name = reader.Name == "xmlns" ? XName.Get("xmlns") : XName.Get(reader.LocalName, reader.NamespaceURI);
                element.Add(new XAttribute(name, reader.Value));
            }
            while (reader.MoveToNextAttribute());
            reader.MoveToElement();
        }
        return element;
    }

    /// <summary>Validate that only permitted trailing document nodes remain.</summary>
    public static void EnsureEnd(XmlReader reader)
    {
        if (reader.MoveToContent() != XmlNodeType.None)
        {
            throw new InvalidDataException("Unexpected content after the XML root element.");
        }
    }
}
