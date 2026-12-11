using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Xml;
using System.Xml.Linq;

namespace XmlWeave;

/// <summary>用显式属性契约读写 XML 标量，不依赖反射，并拒绝未声明的属性。</summary>
public class XmlWeaveAttributeMap
{
    private readonly HashSet<XName> names;

    /// <summary>Map a string attribute.</summary>
    public void Value(string name, string value, Action<string> assign)
        => this.Map(name, value, assign, text => text, text => text);

    /// <summary>Map a finite floating point attribute.</summary>
    public void Value(string name, double value, Action<double> assign)
        => this.Map(name, value, assign, text =>
        {
            var number = XmlConvert.ToDouble(text);
            return double.IsFinite(number) ? number : throw new FormatException("A finite number is required.");
        }, number => double.IsFinite(number) ? XmlConvert.ToString(number) : throw new FormatException("A finite number is required."));

    /// <summary>Map a signed integer attribute.</summary>
    public void Value(string name, int value, Action<int> assign)
        => this.Map(name, value, assign, XmlConvert.ToInt32, XmlConvert.ToString);

    /// <summary>按十进制无损保存数值编辑器的值和范围。</summary>
    public void Value(string name, decimal value, Action<decimal> assign)
        => this.Map(name, value, assign, XmlConvert.ToDecimal, XmlConvert.ToString);

    /// <summary>空字符串显式表示空数值，不与零混淆。</summary>
    public void Value(string name, decimal? value, Action<decimal?> assign)
        => this.Map(name, value, assign, text => text.Length == 0 ? null : XmlConvert.ToDecimal(text), number => number.HasValue ? XmlConvert.ToString(number.Value) : string.Empty);

    /// <summary>Map an XML boolean attribute.</summary>
    public void Value(string name, bool value, Action<bool> assign)
        => this.Map(name, value, assign, XmlConvert.ToBoolean, XmlConvert.ToString);

    /// <summary>Map a declared enum name, rejecting undefined values and numeric strings.</summary>
    public void EnumValue<T>(string name, T value, Action<T> assign) where T : struct, Enum
        => this.Map(name, value, assign, text =>
        {
            if (Enum.TryParse<T>(text, out var result) && Enum.GetName(result) == text)
            {
                return result;
            }

            throw new FormatException("A declared enum name is required.");
        }, item => Enum.GetName(item) ?? throw new FormatException("Invalid enum value."));

    /// <summary>Read a required nonempty attribute.</summary>
    public string Required(string name)
    {
        this.names.Add(name);
        return (string?)this._element.Attribute(name) is { Length: > 0 } text
            ? text : throw this.CreateError(XmlWeaveAttributeError.Missing, name, null);
    }

    /// <summary>Reject attributes not explicitly mapped or required.</summary>
    public void Complete()
    {
        var unknown = this._element.Attributes().FirstOrDefault(attribute => !this.names.Contains(attribute.Name));
        if (unknown is not null)
        {
            throw this.CreateError(XmlWeaveAttributeError.Unknown, unknown.Name.ToString(), null);
        }
    }

    private void Map<T>(string name, T value, Action<T> assign, Func<string, T> parse, Func<T, string> format)
    {
        this.names.Add(name);
        try
        {
            if (this._writing)
            {
                this._element.SetAttributeValue(name, format(value));
            }
            else if (this._element.Attribute(name) is { } attribute)
            {
                assign(parse(attribute.Value));
            }
        }
        catch (Exception error) when (error is FormatException or OverflowException)
        {
            throw this.CreateError(XmlWeaveAttributeError.Invalid, name, error);
        }
    }

    private readonly Func<XmlWeaveAttributeError, string, Exception?, Exception>? createError;
    private Exception CreateError(XmlWeaveAttributeError kind, string name, Exception? error) => this.createError?.Invoke(kind, name, error) ?? new InvalidDataException($"{this._element.Name}: {kind} attribute '{name}'.", error);

    private readonly XElement _element;
    private bool _writing;
    /// <summary>Create an explicit read/write attribute contract with optional localized diagnostics.</summary>
    public XmlWeaveAttributeMap(XElement element, bool writing, Func<XmlWeaveAttributeError, string, Exception?, Exception>? createError = null)
    {
        ArgumentNullException.ThrowIfNull(element);
        this.createError = createError;
        this._element = element;
        this._writing = writing;
        this.names = [];
    }
}
