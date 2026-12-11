using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace XmlWeave.SourceGenerator;

/// <summary>为显式标记的模型生成不使用运行时反射的 XML 读写代码。</summary>
[Generator(LanguageNames.CSharp)]
public sealed partial class XmlWeaveGenerator : IIncrementalGenerator
{
    private static readonly DiagnosticDescriptor Unsupported = new DiagnosticDescriptor(
        "XW001", "不支持的 XML 模型", "{0}", "XmlWeave", DiagnosticSeverity.Error, true);
    private static readonly SymbolDisplayFormat TypeFormat = SymbolDisplayFormat.FullyQualifiedFormat
        .WithMiscellaneousOptions(SymbolDisplayMiscellaneousOptions.EscapeKeywordIdentifiers |
            SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier |
            SymbolDisplayMiscellaneousOptions.UseSpecialTypes);

    /// <summary>注册按根类型增量生成的处理流程。</summary>
    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var roots = context.SyntaxProvider.ForAttributeWithMetadataName("XmlWeave.XmlWeaveRootAttribute",
            (node, _) => node is ClassDeclarationSyntax,
            (ctx, _) => (INamedTypeSymbol)ctx.TargetSymbol);
        context.RegisterSourceOutput(roots, (production, root) =>
        {
            try
            {
                var builder = new Builder(root);
                var source = builder.Build();
                production.AddSource(builder.HintName, SourceText.From(source, Encoding.UTF8));
            }
            catch (ModelException error)
            {
                production.ReportDiagnostic(Diagnostic.Create(Unsupported,
                    error.Symbol.Locations.FirstOrDefault(), error.Message));
            }
        });
    }

    private sealed class ModelException : Exception
    {
        public ModelException(ISymbol symbol, string message) : base(message) { Symbol = symbol; }
        public ISymbol Symbol { get; }
    }

    private sealed class Member
    {
        public ISymbol Symbol = null!;
        public ITypeSymbol Type = null!;
        public string Name = "";
        public bool Attribute;
    }

    private sealed partial class Builder
    {
        private readonly INamedTypeSymbol root;
        private readonly List<ITypeSymbol> types = new List<ITypeSymbol>();
        private readonly Dictionary<ITypeSymbol, int> ids = new Dictionary<ITypeSymbol, int>(SymbolEqualityComparer.IncludeNullability);
        private readonly Dictionary<ITypeSymbol, List<Member>> members = new Dictionary<ITypeSymbol, List<Member>>(SymbolEqualityComparer.Default);
        private readonly StringBuilder code = new StringBuilder();
        public Builder(INamedTypeSymbol root) { this.root = root; }
        public string HintName
        {
            get
            {
                var name = root.Name.Length > 32 ? root.Name.Substring(0, 32) : root.Name;
                using (var sha256 = SHA256.Create())
                {
                    var hash = sha256.ComputeHash(Encoding.UTF8.GetBytes(root.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)));
                    var suffix = string.Concat(hash.Take(16).Select(b => b.ToString("x2", CultureInfo.InvariantCulture)));
                    return name + "." + suffix + ".g.cs";
                }
            }
        }
        private static string Type(ITypeSymbol type) => type.ToDisplayString(TypeFormat);
        private static string Literal(string value) => SymbolDisplay.FormatLiteral(value, true);
        private static AttributeData? Attribute(ISymbol symbol, string name) => symbol.GetAttributes().FirstOrDefault(a => a.AttributeClass?.ToDisplayString() == "XmlWeave." + name);
        private static string? NameOverride(AttributeData? attr) => attr?.NamedArguments.FirstOrDefault(p => p.Key == "Name").Value.Value as string;
        private static void Fail(ISymbol symbol, string message) => throw new ModelException(symbol, symbol.ToDisplayString() + "：" + message);
        private static bool Accessible(ISymbol symbol) => symbol.DeclaredAccessibility == Accessibility.Public || symbol.DeclaredAccessibility == Accessibility.Internal || symbol.DeclaredAccessibility == Accessibility.ProtectedOrInternal;
        private static bool NullableValue(ITypeSymbol type) => type is INamedTypeSymbol n && n.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T;
        private static bool CanNull(ITypeSymbol type) => NullableValue(type) || type.IsReferenceType && type.NullableAnnotation != NullableAnnotation.NotAnnotated;
        private static ITypeSymbol Underlying(ITypeSymbol type) => NullableValue(type) ? ((INamedTypeSymbol)type).TypeArguments[0] : type;
        private static string Identity(ITypeSymbol type) => type.WithNullableAnnotation(NullableAnnotation.NotAnnotated).ToDisplayString();
        private static INamedTypeSymbol? Converter(ITypeSymbol type)
            => Attribute(type, "XmlWeaveConverterAttribute")?.ConstructorArguments.FirstOrDefault().Value as INamedTypeSymbol;
        private static bool Scalar(ITypeSymbol type)
        {
            type = Underlying(type);
            if (Converter(type) != null || type.TypeKind == TypeKind.Enum) return true;
            switch (type.SpecialType)
            {
                case SpecialType.System_String: case SpecialType.System_Boolean: case SpecialType.System_Byte:
                case SpecialType.System_SByte: case SpecialType.System_Int16: case SpecialType.System_UInt16:
                case SpecialType.System_Int32: case SpecialType.System_UInt32: case SpecialType.System_Int64:
                case SpecialType.System_UInt64: case SpecialType.System_Single: case SpecialType.System_Double:
                case SpecialType.System_Decimal: case SpecialType.System_Char: case SpecialType.System_DateTime: return true;
            }
            return Identity(type) == "System.Guid" || Identity(type) == "System.TimeSpan" || Identity(type) == "System.DateTimeOffset" || Identity(type) == "System.DateOnly" || Identity(type) == "System.TimeOnly";
        }
        private static int Kind(ITypeSymbol type)
        {
            if (type is IArrayTypeSymbol) return 1;
            if (type is INamedTypeSymbol n)
            {
                var name = n.OriginalDefinition.ToDisplayString();
                if (name == "System.Collections.Generic.List<T>") return 2;
                if (name == "System.Collections.Generic.Dictionary<TKey, TValue>") return 3;
            }
            return 0;
        }
        private static ITypeSymbol Item(ITypeSymbol type) => type is IArrayTypeSymbol a ? a.ElementType : ((INamedTypeSymbol)type).TypeArguments[0];
        private int Add(ITypeSymbol type)
        {
            if (ids.TryGetValue(type, out var existing)) return existing;
            var index = types.Count; ids.Add(type, index); types.Add(type);
            if (NullableValue(type)) { Add(Underlying(type)); return index; }
            if (Converter(type) is INamedTypeSymbol converter)
            {
                var contract = converter.AllInterfaces.Any(i => i.OriginalDefinition.ToDisplayString() == "XmlWeave.IXmlWeaveConverter<T>" && SymbolEqualityComparer.Default.Equals(i.TypeArguments[0], type));
                if (!contract || converter.IsAbstract || converter.IsGenericType || !Accessible(converter) || !converter.InstanceConstructors.Any(c => c.Parameters.Length == 0 && Accessible(c)))
                    Fail(type, "转换器必须实现 IXmlWeaveConverter<T>，并且可访问、非抽象且具有可访问的无参构造函数。");
                return index;
            }
            if (Scalar(type)) return index;
            var kind = Kind(type);
            if (kind != 0)
            {
                if (type is IArrayTypeSymbol array && array.Rank != 1) Fail(type, "仅支持一维数组。");
                Add(Item(type));
                if (kind == 3)
                {
                    if (!Scalar(Item(type)) || CanNull(Item(type))) Fail(type, "字典键必须是非空标量。");
                    Add(((INamedTypeSymbol)type).TypeArguments[1]);
                }
                return index;
            }
            if (type.SpecialType != SpecialType.None || (type.ContainingNamespace.ToDisplayString() == "System" || type.ContainingNamespace.ToDisplayString().StartsWith("System.", StringComparison.Ordinal)) || type is not INamedTypeSymbol model || model.TypeKind != TypeKind.Class || model.IsAbstract || model.IsGenericType || model.IsStatic || !Accessible(model) || model.ContainingType != null)
                Fail(type, "仅支持可访问的非抽象顶级非泛型类、已知标量、List<T>、一维数组和 Dictionary<TKey,TValue>；其他类型请使用转换器。");
            var named = (INamedTypeSymbol)type;
            if (!named.InstanceConstructors.Any(c => c.Parameters.Length == 0 && Accessible(c))) Fail(type, "模型需要可访问的无参构造函数。");
            var list = new List<Member>();
            var clrNames = new HashSet<string>(StringComparer.Ordinal);
            var overridden = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
            var xmlNames = new HashSet<string>(StringComparer.Ordinal);
            for (INamedTypeSymbol? current = named; current != null && current.SpecialType != SpecialType.System_Object; current = current.BaseType)
            {
                foreach (var member in current.GetMembers())
                {
                    if (member.IsStatic || member.IsImplicitlyDeclared || member.DeclaredAccessibility != Accessibility.Public || Attribute(member, "XmlWeaveIgnoreAttribute") != null) continue;
                    ITypeSymbol memberType;
                    if (member is IPropertySymbol property)
                    {
                        if (overridden.Contains(property)) continue;
                        for (var ancestor = property.OverriddenProperty; ancestor != null; ancestor = ancestor.OverriddenProperty) overridden.Add(ancestor);
                        if (property.IsIndexer || property.GetMethod == null || property.SetMethod == null || property.GetMethod.DeclaredAccessibility != Accessibility.Public || property.SetMethod.DeclaredAccessibility != Accessibility.Public || property.SetMethod.IsInitOnly || property.IsRequired)
                            Fail(member, "公开属性必须有公开 getter/setter，不能是索引器、init 或 required；可使用 XmlWeaveIgnore 显式忽略。");
                        memberType = property.Type;
                    }
                    else if (member is IFieldSymbol field)
                    {
                        if (field.IsReadOnly || field.IsRequired) Fail(member, "公开字段不能是 readonly 或 required。");
                        memberType = field.Type;
                    }
                    else continue;
                    if (!clrNames.Add(member.Name)) Fail(member, "不支持隐藏继承成员。");
                    var attr = Attribute(member, "XmlWeaveMemberAttribute");
                    var name = NameOverride(attr) ?? member.Name;
                    CheckName(member, name);
                    if (!xmlNames.Add(name)) Fail(member, "XML 名称冲突：" + name);
                    var representation = attr?.NamedArguments.FirstOrDefault(p => p.Key == "Representation").Value.Value;
                    var value = representation is int v ? v : 0;
                    if (value < 0 || value > 2) Fail(member, "未知表示形式。");
                    var asAttribute = value == 1 || value == 0 && Scalar(memberType);
                    if (asAttribute && !Scalar(memberType)) Fail(member, "复杂成员不能表示为属性。");
                    list.Add(new Member { Symbol = member, Type = memberType, Name = name, Attribute = asAttribute });
                    Add(memberType);
                }
            }
            members[type] = list;
            return index;
        }

        private static void CheckName(ISymbol symbol, string name)
        {
            // 不依赖运行时 XML 程序集，在编译阶段限制到可移植的 NCName 子集。
            if (name.Length == 0 || !(char.IsLetter(name[0]) || name[0] == '_') || name.Any(c => !(char.IsLetterOrDigit(c) || c == '_' || c == '-' || c == '.')) || name == "xmlns")
                Fail(symbol, "XML 名称必须是无命名空间的有效名称（字母/下划线开头，其后可含数字、短横线和点）。");
        }

    }
}
