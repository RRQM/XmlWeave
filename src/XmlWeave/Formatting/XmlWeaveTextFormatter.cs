using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipelines;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using System.Xml.Linq;

namespace XmlWeave;

/// <summary>Opt-in multiline text presentation. Selection remains application policy; XML copying and restoration belong to the library.</summary>
public sealed partial class XmlWeaveTextFormatter
{
    private static readonly XName NilName = XName.Get("nil", "urn:xmlweave:null");
    private readonly XmlWeaveTextFormattingOptions options;
    private readonly string padding;

    /// <summary>Create an immutable, reusable formatting policy.</summary>
    public XmlWeaveTextFormatter(XmlWeaveTextFormattingOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        this.options = options;
        this.padding = new string('\n', options.SurroundingLineBreaks);
    }

    /// <summary>Convert a stream without closing it or buffering the whole document.</summary>
    public void Transform(Stream input, Stream output, XmlWeaveTextFormattingMode mode)
    {
        this.TransformAsync(input, output, mode).AsTask().GetAwaiter().GetResult();
    }

    /// <summary>Convert caller-owned pipes. The caller retains responsibility for completing them.</summary>
    public ValueTask TransformAsync(PipeReader input, PipeWriter output, XmlWeaveTextFormattingMode mode,
        CancellationToken cancellationToken = default)
    {
        return new ValueTask(Task.Run(() => this.TransformPipesAsync(input, output, mode, cancellationToken).AsTask(), CancellationToken.None));
    }

    private async ValueTask TransformPipesAsync(PipeReader input, PipeWriter output, XmlWeaveTextFormattingMode mode,
        CancellationToken cancellationToken)
    {
        using var source = input.AsStream(leaveOpen: true);
        using var destination = output.AsStream(leaveOpen: true);
        await this.TransformAsync(source, destination, mode, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Copy XML incrementally. Only a selected restored value is materialized; ordinary text and attributes are copied in chunks.</summary>
    public async ValueTask TransformAsync(Stream input, Stream output, XmlWeaveTextFormattingMode mode,
        CancellationToken cancellationToken = default)
    {
        if (!Enum.IsDefined(mode))
        {
            throw new ArgumentOutOfRangeException(nameof(mode));
        }
        using var source = new XmlWeaveCancellationStream(input, cancellationToken);
        using var destination = new XmlWeaveCancellationStream(output, cancellationToken);
        var readerSettings = new XmlReaderSettings
        {
            Async = true, DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null,
            MaxCharactersInDocument = 0, CloseInput = false
        };
        var format = mode == XmlWeaveTextFormattingMode.Format;
        var writerSettings = new XmlWriterSettings
        {
            Async = true, Encoding = new UTF8Encoding(false), OmitXmlDeclaration = true,
            Indent = format, IndentChars = this.options.IndentChars, NewLineChars = "\n",
            NewLineOnAttributes = true, NewLineHandling = NewLineHandling.Entitize, CloseOutput = false
        };
        using var reader = XmlReader.Create(source, readerSettings);
        using var writer = XmlWriter.Create(destination, writerSettings);
        var ancestors = new List<XmlWeaveTextElement>();
        var buffer = new char[4096];
        await reader.ReadAsync().ConfigureAwait(false);
        while (!reader.EOF)
        {
            cancellationToken.ThrowIfCancellationRequested();
            switch (reader.NodeType)
            {
                case XmlNodeType.Element:
                    if (ancestors.Count >= this.options.MaxDepth)
                    {
                        throw new InvalidDataException("Maximum XML formatting depth exceeded.");
                    }
                    var parent = ancestors.Count == 0 ? null : ancestors[^1];
                    var context = await this.CreateContextAsync(reader, parent, buffer).ConfigureAwait(false);
                    var block = !context.HasNilAttribute && this.options.SelectIndentedText(context);
                    var empty = reader.IsEmptyElement;
                    await writer.WriteStartElementAsync(reader.Prefix, reader.LocalName, reader.NamespaceURI).ConfigureAwait(false);
                    await CopyAttributesAsync(reader, writer, buffer).ConfigureAwait(false);
                    if (empty)
                    {
                        await writer.WriteEndElementAsync().ConfigureAwait(false);
                        await reader.ReadAsync().ConfigureAwait(false);
                    }
                    else if (block)
                    {
                        if (format)
                        {
                            await this.WriteStreamBlockAsync(reader, writer, context.Depth, buffer).ConfigureAwait(false);
                        }
                        else
                        {
                            var value = await reader.ReadElementContentAsStringAsync().ConfigureAwait(false);
                            var restored = this.RestoreBlock(value);
                            await writer.WriteStringAsync(restored).ConfigureAwait(false);
                        }
                        await writer.WriteFullEndElementAsync().ConfigureAwait(false);
                    }
                    else
                    {
                        ancestors.Add(context);
                        await reader.ReadAsync().ConfigureAwait(false);
                    }
                    break;
                case XmlNodeType.EndElement:
                    await writer.WriteFullEndElementAsync().ConfigureAwait(false);
                    ancestors.RemoveAt(ancestors.Count - 1);
                    await reader.ReadAsync().ConfigureAwait(false);
                    break;
                case XmlNodeType.Text:
                case XmlNodeType.CDATA:
                case XmlNodeType.Whitespace:
                case XmlNodeType.SignificantWhitespace:
                    if (ancestors.Count > 0)
                    {
                        await CopyValueAsync(reader, writer, buffer).ConfigureAwait(false);
                    }
                    await reader.ReadAsync().ConfigureAwait(false);
                    break;
                case XmlNodeType.Comment:
                case XmlNodeType.ProcessingInstruction:
                    await writer.WriteNodeAsync(reader, false).ConfigureAwait(false);
                    break;
                default:
                    await reader.ReadAsync().ConfigureAwait(false);
                    break;
            }
        }
        await writer.FlushAsync().ConfigureAwait(false);
    }

    private async ValueTask<XmlWeaveTextElement> CreateContextAsync(XmlReader reader, XmlWeaveTextElement? parent, char[] buffer)
    {
        var name = reader.LocalName;
        var namespaceName = reader.NamespaceURI;
        var attributes = new Dictionary<string, string>(StringComparer.Ordinal);
        var nil = reader.MoveToAttribute("nil", "urn:xmlweave:null");
        reader.MoveToElement();
        foreach (var attributeName in this.options.ContextAttributeNames)
        {
            if (!reader.MoveToAttribute(attributeName))
            {
                continue;
            }
            var value = new StringBuilder();
            int read;
            while ((read = await reader.ReadValueChunkAsync(buffer, 0, buffer.Length).ConfigureAwait(false)) > 0)
            {
                if (read > this.options.MaxContextAttributeCharacters - value.Length)
                {
                    throw new InvalidDataException("Formatting context attribute is too large.");
                }
                value.Append(buffer, 0, read);
            }
            attributes.Add(attributeName, value.ToString());
            reader.MoveToElement();
        }
        return new XmlWeaveTextElement(name, namespaceName, parent, attributes, nil);
    }

    private static async ValueTask CopyAttributesAsync(XmlReader reader, XmlWriter writer, char[] buffer)
    {
        if (!reader.MoveToFirstAttribute())
        {
            return;
        }
        do
        {
            writer.WriteStartAttribute(reader.Prefix, reader.LocalName, reader.NamespaceURI);
            await CopyValueAsync(reader, writer, buffer).ConfigureAwait(false);
            writer.WriteEndAttribute();
        }
        while (reader.MoveToNextAttribute());
        reader.MoveToElement();
    }

    private static async ValueTask CopyValueAsync(XmlReader reader, XmlWriter writer, char[] buffer)
    {
        int count;
        while ((count = await reader.ReadValueChunkAsync(buffer, 0, buffer.Length).ConfigureAwait(false)) > 0)
        {
            await writer.WriteCharsAsync(buffer, 0, count).ConfigureAwait(false);
        }
    }

    private async ValueTask WriteStreamBlockAsync(XmlReader reader, XmlWriter writer, int depth, char[] buffer)
    {
        var indent = string.Concat(Enumerable.Repeat(this.options.IndentChars, depth + 1));
        var closing = string.Concat(Enumerable.Repeat(this.options.IndentChars, depth));
        var normalized = new char[4097];
        var used = 0;
        var started = false;
        var previousCr = false;
        await reader.ReadAsync().ConfigureAwait(false);
        while (reader.NodeType != XmlNodeType.EndElement)
        {
            if (reader.NodeType is XmlNodeType.Comment or XmlNodeType.ProcessingInstruction)
            {
                await reader.ReadAsync().ConfigureAwait(false);
                continue;
            }
            if (reader.EOF || reader.NodeType is not (XmlNodeType.Text or XmlNodeType.CDATA or XmlNodeType.Whitespace or XmlNodeType.SignificantWhitespace))
            {
                throw new InvalidDataException("An indented text block cannot contain child elements.");
            }
            int count;
            while ((count = await reader.ReadValueChunkAsync(buffer, 0, buffer.Length).ConfigureAwait(false)) > 0)
            {
                if (!started)
                {
                    await writer.WriteStringAsync(this.padding).ConfigureAwait(false);
                    await writer.WriteStringAsync(indent).ConfigureAwait(false);
                    started = true;
                }
                for (var index = 0; index < count; index++)
                {
                    var character = buffer[index];
                    if (previousCr && character == '\n')
                    {
                        previousCr = false;
                        continue;
                    }
                    previousCr = character == '\r';
                    if (previousCr)
                    {
                        character = '\n';
                    }
                    normalized[used++] = character;
                    if ((used >= 4096 && !char.IsHighSurrogate(character)) || character == '\n')
                    {
                        await writer.WriteCharsAsync(normalized, 0, used).ConfigureAwait(false);
                        used = 0;
                    }
                    if (character == '\n')
                    {
                        await writer.WriteStringAsync(indent).ConfigureAwait(false);
                    }
                }
            }
            await reader.ReadAsync().ConfigureAwait(false);
        }
        if (used > 0)
        {
            await writer.WriteCharsAsync(normalized, 0, used).ConfigureAwait(false);
        }
        if (started)
        {
            await writer.WriteStringAsync(this.padding).ConfigureAwait(false);
            await writer.WriteStringAsync(closing).ConfigureAwait(false);
        }
        await reader.ReadAsync().ConfigureAwait(false);
    }

    private XmlWeaveTextElement CreateContext(XElement element, XmlWeaveTextElement? parent)
    {
        if (parent is not null && parent.Depth + 1 >= this.options.MaxDepth)
        {
            throw new InvalidDataException("Maximum XML formatting depth exceeded.");
        }
        var attributes = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var name in this.options.ContextAttributeNames)
        {
            if (element.Attribute(name) is { } attribute)
            {
                if (attribute.Value.Length > this.options.MaxContextAttributeCharacters)
                {
                    throw new InvalidDataException("Formatting context attribute is too large.");
                }
                attributes.Add(name, attribute.Value);
            }
        }
        return new XmlWeaveTextElement(element.Name.LocalName, element.Name.NamespaceName, parent,
            attributes, element.Attribute(NilName) is not null);
    }

    private XmlWeaveTextElement? ParentContext(XElement element)
    {
        XmlWeaveTextElement? context = null;
        foreach (var ancestor in element.Ancestors().Reverse())
        {
            context = this.CreateContext(ancestor, context);
        }
        return context;
    }

    private bool SelectsText(XElement element, XmlWeaveTextElement context)
    {
        return !element.HasElements && !context.HasNilAttribute && this.options.SelectIndentedText(context);
    }

    private bool VisitText(XElement element, XmlWeaveTextElement? parent, bool restore)
    {
        var context = this.CreateContext(element, parent);
        if (this.SelectsText(element, context))
        {
            if (!restore)
            {
                return element.Value.Contains('\r');
            }
            var restored = this.RestoreBlock(element.Value);
            if (restored != element.Value)
            {
                element.Value = restored;
            }
        }
        foreach (var child in element.Elements())
        {
            if (this.VisitText(child, context, restore))
            {
                return true;
            }
        }
        return false;
    }

    private static string NormalizeLineEndings(string value)
    {
        return value.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
    }
}
