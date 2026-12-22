using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Xml.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Evariops.Kubernetes.SourceGeneration.Crds;

/// <summary>
/// The OpenAPI v3 schema of a type, computed from its symbols as SimdJson serializes it (PLAN L6): the members it writes,
/// under the names it writes them, with the facets, descriptions, defaults and required members the code declares.
/// No reflection: the generator reads the compilation.
/// </summary>
internal sealed class SchemaBuilder
{
    private const int MaxDepth = 12;
    private const string Manifests = "Evariops.Kubernetes.Manifests.";
    private const string DataAnnotations = "System.ComponentModel.DataAnnotations.";
    private const string Serialization = "System.Text.Json.Serialization.";

    // CEL's reserved words, which the API server's environment escapes as __word__.
    private static readonly HashSet<string> CelReserved =
    [
        "true", "false", "null", "in", "as", "break", "const", "continue", "else", "for", "function", "if",
        "import", "let", "loop", "package", "namespace", "return", "var", "void", "while",
    ];

    private readonly Compilation _compilation;
    private readonly List<DiagnosticInfo> _diagnostics;
    private readonly LocationInfo? _location;
    private readonly int _assemblyNamingPolicy;
    private readonly HashSet<string> _excluded = new(StringComparer.Ordinal);

    public SchemaBuilder(Compilation compilation, List<DiagnosticInfo> diagnostics, LocationInfo? location)
    {
        _compilation = compilation;
        _diagnostics = diagnostics;
        _location = location;
        _assemblyNamingPolicy = NamingPolicyOf(compilation.Assembly) ?? 0;
    }

    /// <summary>The JSON names marked [ExcludeFromStatusHash] met during the walk.</summary>
    public IReadOnlyCollection<string> ExcludedFromStatusHash => _excluded;

    public bool HasErrors { get; private set; }

    private void Report(DiagnosticDescriptor descriptor, ISymbol? at, params string[] arguments)
    {
        LocationInfo? location = at is null ? _location : LocationInfo.From(at.Locations.FirstOrDefault(l => l.IsInSource)) ?? _location;
        _diagnostics.Add(new DiagnosticInfo(descriptor.Id, location, new EquatableArray<string>(arguments)));
        HasErrors |= descriptor.DefaultSeverity == DiagnosticSeverity.Error;
    }

    /// <summary>The schema of an object type: its members, the rules on it.</summary>
    public JsonObject Object(ITypeSymbol type, int depth, HashSet<ITypeSymbol> stack)
    {
        if (Has(type, Manifests + "PreserveUnknownFieldsAttribute"))
        {
            return new JsonObject().Set("type", "object").Set("x-kubernetes-preserve-unknown-fields", true);
        }
        if (depth > MaxDepth || !stack.Add(type))
        {
            Report(Diagnostics.Collapsed, type, Display(type), depth > MaxDepth ? $"deeper than {MaxDepth} levels" : "recursive");
            return new JsonObject().Set("type", "object").Set("x-kubernetes-preserve-unknown-fields", true);
        }
        try
        {
            var properties = new JsonObject();
            var required = new List<object>();
            var rules = new List<object>();
            foreach (IPropertySymbol property in Members(type))
            {
                string name = JsonName(property);
                JsonObject schema = Property(property, depth, stack);
                properties.Set(name, schema);
                if (IsRequired(property))
                {
                    required.Add(name);
                }
                if (ImmutabilityRule(property, name) is { } rule)
                {
                    rules.Add(rule);
                }
                if (Has(property, Manifests + "ExcludeFromStatusHashAttribute"))
                {
                    _excluded.Add(name);
                }
            }
            rules.AddRange(CelRules(type));
            var result = new JsonObject().Set("type", "object");
            if (properties.Count > 0)
            {
                result.Set("properties", properties);
            }
            if (required.Count > 0)
            {
                result.Set("required", required);
            }
            if (rules.Count > 0)
            {
                result.Set("x-kubernetes-validations", rules);
            }
            return result;
        }
        finally
        {
            stack.Remove(type);
        }
    }

    /// <summary>The schema of a member: its type's, with the facets, the description and the default the member declares.</summary>
    private JsonObject Property(IPropertySymbol property, int depth, HashSet<ITypeSymbol> stack)
    {
        JsonObject schema = Has(property, Manifests + "PreserveUnknownFieldsAttribute")
            ? new JsonObject().Set("type", "object").Set("x-kubernetes-preserve-unknown-fields", true)
            : Type(property.Type, property, depth + 1, stack);
        if (Describe(property) is { Length: > 0 } description)
        {
            schema.Set("description", description);
        }
        Facets(property, schema);
        if (!IsRequired(property) && DefaultValue(property, schema) is { } value)
        {
            schema.Set("default", value);
        }
        Nulls(property, schema);
        List<object> rules = CelRules(property);
        if (rules.Count > 0)
        {
            var existing = schema.Get("x-kubernetes-validations") as List<object> ?? [];
            existing.AddRange(rules);
            schema.Set("x-kubernetes-validations", existing);
        }
        return schema;
    }

    /// <summary>
    /// A member that may be null: left out of the JSON it is optional; written as <c>null</c>, on purpose, it is nullable
    /// in the schema; without either word, the API server refuses the object.
    /// </summary>
    private void Nulls(IPropertySymbol property, JsonObject schema)
    {
        bool nullable = property.Type.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T
            || (property.Type.IsReferenceType && property.NullableAnnotation == NullableAnnotation.Annotated);
        // Without a type, the schema takes a null as it takes anything.
        if (!nullable || (schema.Get("type") is null && schema.Get("x-kubernetes-int-or-string") is null))
        {
            return;
        }
        switch (IgnoreCondition(property))
        {
            case 0: // Never
                schema.Set("nullable", true);
                break;
            case null when !IsRequired(property):
                Report(Diagnostics.NullWritten, property, property.Name, Display(property.ContainingType));
                break;
        }
    }

    /// <summary>The schema of a type, where a member uses it.</summary>
    public JsonObject Type(ITypeSymbol type, IPropertySymbol? member, int depth, HashSet<ITypeSymbol> stack)
    {
        if (type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullable)
        {
            type = nullable.TypeArguments[0];
        }
        switch (type.SpecialType)
        {
            case SpecialType.System_String:
            case SpecialType.System_Char:
                return new JsonObject().Set("type", "string");
            case SpecialType.System_Boolean:
                return new JsonObject().Set("type", "boolean");
            case SpecialType.System_Byte:
            case SpecialType.System_SByte:
            case SpecialType.System_Int16:
            case SpecialType.System_UInt16:
            case SpecialType.System_Int32:
                return new JsonObject().Set("type", "integer").Set("format", "int32");
            case SpecialType.System_UInt32:
            case SpecialType.System_Int64:
            case SpecialType.System_UInt64:
                return new JsonObject().Set("type", "integer").Set("format", "int64");
            case SpecialType.System_Single:
            case SpecialType.System_Double:
            case SpecialType.System_Decimal:
                return new JsonObject().Set("type", "number");
            case SpecialType.System_DateTime:
                return new JsonObject().Set("type", "string").Set("format", "date-time");
            case SpecialType.System_Object:
                return new JsonObject().Set("x-kubernetes-preserve-unknown-fields", true);
        }
        if (type is IArrayTypeSymbol array)
        {
            return array.ElementType.SpecialType == SpecialType.System_Byte
                ? new JsonObject().Set("type", "string").Set("format", "byte")
                : List(array.ElementType, member, depth, stack);
        }
        switch (type.OriginalDefinition.ToDisplayString())
        {
            case "System.DateTimeOffset":
            case "Evariops.Kubernetes.Models.KubeTime":
            case "Evariops.Kubernetes.Models.MicroTime":
                return new JsonObject().Set("type", "string").Set("format", "date-time");
            case "System.DateOnly":
                return new JsonObject().Set("type", "string").Set("format", "date");
            case "System.Guid":
            case "System.Uri":
            case "System.TimeSpan":
            case "System.TimeOnly":
                return new JsonObject().Set("type", "string");
            case "Evariops.Kubernetes.Models.IntOrString":
                return IntOrString();
            case "Evariops.Kubernetes.Models.ResourceQuantity":
                return IntOrString().Set("pattern",
                    "^(\\+|-)?(([0-9]+(\\.[0-9]*)?)|(\\.[0-9]+))(([KMGTPE]i)|[numkMGTPE]|([eE](\\+|-)?(([0-9]+(\\.[0-9]*)?)|(\\.[0-9]+))))?$");
            case "Evariops.Kubernetes.Models.RawJson":
            case "System.Text.Json.JsonElement":
            case "System.Text.Json.Nodes.JsonNode":
            case "System.Text.Json.Nodes.JsonObject":
                return new JsonObject().Set("x-kubernetes-preserve-unknown-fields", true);
            case "Evariops.Kubernetes.Models.V1Condition":
                return Condition();
        }
        if (type.TypeKind == TypeKind.Enum)
        {
            return Enum((INamedTypeSymbol)type, member);
        }
        if (DictionaryValue(type) is { } entry)
        {
            if (entry.Key.SpecialType != SpecialType.System_String)
            {
                Report(Diagnostics.UnsupportedMember, member, member?.Name ?? Display(type), Display(member?.ContainingType ?? type),
                    "a map's keys are strings in JSON");
                return new JsonObject().Set("type", "object");
            }
            return new JsonObject().Set("type", "object").Set("additionalProperties", Type(entry.Value, null, depth + 1, stack));
        }
        if (ElementType(type) is { } element)
        {
            return List(element, member, depth, stack);
        }
        if (type.TypeKind is TypeKind.Class or TypeKind.Struct)
        {
            return Object(type, depth, stack);
        }
        Report(Diagnostics.UnsupportedMember, member, member?.Name ?? Display(type), Display(member?.ContainingType ?? type),
            $"'{Display(type)}' has no JSON shape the generator knows");
        return new JsonObject().Set("x-kubernetes-preserve-unknown-fields", true);
    }

    private JsonObject List(ITypeSymbol element, IPropertySymbol? member, int depth, HashSet<ITypeSymbol> stack)
    {
        JsonObject items = Type(element, null, depth + 1, stack);
        var list = new JsonObject().Set("type", "array").Set("items", items);
        if (element.OriginalDefinition.ToDisplayString() == "Evariops.Kubernetes.Models.V1Condition")
        {
            // Conditions are a map keyed by type, as in every built-in resource: server-side apply merges them.
            list.Set("x-kubernetes-list-type", "map").Set("x-kubernetes-list-map-keys", new List<object> { "type" });
        }
        return list;
    }

    private static JsonObject IntOrString() => new JsonObject()
        .Set("anyOf", new List<object> { new JsonObject().Set("type", "integer"), new JsonObject().Set("type", "string") })
        .Set("x-kubernetes-int-or-string", true);

    /// <summary>metav1.Condition's schema, as the API server's own types have it.</summary>
    private static JsonObject Condition() => new JsonObject()
        .Set("type", "object")
        .Set("properties", new JsonObject()
            .Set("lastTransitionTime", new JsonObject().Set("type", "string").Set("format", "date-time"))
            .Set("message", new JsonObject().Set("type", "string").Set("maxLength", 32768))
            .Set("observedGeneration", new JsonObject().Set("type", "integer").Set("format", "int64").Set("minimum", 0))
            .Set("reason", new JsonObject().Set("type", "string").Set("maxLength", 1024).Set("minLength", 1)
                .Set("pattern", "^[A-Za-z]([A-Za-z0-9_,:]*[A-Za-z0-9_])?$"))
            .Set("status", new JsonObject().Set("type", "string").Set("enum", new List<object> { "True", "False", "Unknown" }))
            .Set("type", new JsonObject().Set("type", "string").Set("maxLength", 316)
                .Set("pattern", "^([a-z0-9]([-a-z0-9]*[a-z0-9])?(\\.[a-z0-9]([-a-z0-9]*[a-z0-9])?)*/)?(([A-Za-z0-9][-A-Za-z0-9_.]*)?[A-Za-z0-9])$")))
        .Set("required", new List<object> { "lastTransitionTime", "message", "reason", "status", "type" });

    /// <summary>An enum: its names when written as names (JsonStringEnumConverter), else an integer.</summary>
    private JsonObject Enum(INamedTypeSymbol type, IPropertySymbol? member)
    {
        if (!WrittenAsNames(type, member))
        {
            Report(Diagnostics.EnumAsNumber, member ?? (ISymbol)type, type.Name);
            return new JsonObject().Set("type", "integer").Set("format", "int32");
        }
        var names = new List<object>();
        foreach (IFieldSymbol field in type.GetMembers().OfType<IFieldSymbol>().Where(f => f.HasConstantValue))
        {
            names.Add(EnumName(field));
        }
        return new JsonObject().Set("type", "string").Set("enum", names);
    }

    private static bool WrittenAsNames(INamedTypeSymbol type, IPropertySymbol? member)
    {
        foreach (ISymbol symbol in new ISymbol?[] { member, type }.Where(s => s is not null)!)
        {
            foreach (AttributeData attribute in symbol.GetAttributes())
            {
                if (attribute.AttributeClass?.ToDisplayString() == Serialization + "JsonConverterAttribute"
                    && attribute.ConstructorArguments.FirstOrDefault().Value is INamedTypeSymbol converter
                    && converter.OriginalDefinition.ToDisplayString() is Serialization + "JsonStringEnumConverter"
                        or Serialization + "JsonStringEnumConverter<TEnum>")
                {
                    return true;
                }
            }
        }
        return false;
    }

    private static string EnumName(IFieldSymbol field)
        => Attribute(field, Serialization + "JsonStringEnumMemberNameAttribute")?.ConstructorArguments.FirstOrDefault().Value as string ?? field.Name;

    private static KeyValuePair<ITypeSymbol, ITypeSymbol>? DictionaryValue(ITypeSymbol type)
    {
        foreach (INamedTypeSymbol candidate in Self(type).Concat(type.AllInterfaces))
        {
            string name = candidate.OriginalDefinition.ToDisplayString();
            if (name is "System.Collections.Generic.IDictionary<TKey, TValue>" or "System.Collections.Generic.IReadOnlyDictionary<TKey, TValue>")
            {
                return new KeyValuePair<ITypeSymbol, ITypeSymbol>(candidate.TypeArguments[0], candidate.TypeArguments[1]);
            }
        }
        return null;
    }

    private static ITypeSymbol? ElementType(ITypeSymbol type)
    {
        if (type.SpecialType == SpecialType.System_String)
        {
            return null;
        }
        foreach (INamedTypeSymbol candidate in Self(type).Concat(type.AllInterfaces))
        {
            if (candidate.OriginalDefinition.SpecialType == SpecialType.System_Collections_Generic_IEnumerable_T)
            {
                return candidate.TypeArguments[0];
            }
        }
        return null;
    }

    private static IEnumerable<INamedTypeSymbol> Self(ITypeSymbol type)
        => type is INamedTypeSymbol named ? [named] : [];

    // ---- Members, as SimdJson writes them. ----

    /// <summary>The public instance properties SimdJson writes, base types first, in their JsonPropertyOrder.</summary>
    private static List<IPropertySymbol> Members(ITypeSymbol type)
    {
        var chain = new List<ITypeSymbol>();
        for (ITypeSymbol? current = type; current is not null && current.SpecialType != SpecialType.System_Object && current.SpecialType != SpecialType.System_ValueType; current = current.BaseType)
        {
            chain.Insert(0, current);
        }
        var byName = new Dictionary<string, int>(StringComparer.Ordinal);
        var members = new List<IPropertySymbol>();
        foreach (ITypeSymbol declaring in chain)
        {
            foreach (IPropertySymbol property in declaring.GetMembers().OfType<IPropertySymbol>())
            {
                if (property.IsStatic || property.IsIndexer || property.DeclaredAccessibility != Accessibility.Public
                    || property.GetMethod is not { DeclaredAccessibility: Accessibility.Public } || property.ExplicitInterfaceImplementations.Length > 0
                    || IgnoredAlways(property))
                {
                    continue;
                }
                if (byName.TryGetValue(property.Name, out int index))
                {
                    members[index] = property; // an override, or a new member hiding the base's
                }
                else
                {
                    byName[property.Name] = members.Count;
                    members.Add(property);
                }
            }
        }
        return [.. members.Select((m, i) => (Member: m, Index: i)).OrderBy(x => Order(x.Member)).ThenBy(x => x.Index).Select(x => x.Member)];
    }

    private static int Order(IPropertySymbol property)
        => Attribute(property, Serialization + "JsonPropertyOrderAttribute")?.ConstructorArguments.FirstOrDefault().Value is int order ? order : 0;

    private static bool IgnoredAlways(IPropertySymbol property) => IgnoreCondition(property) == 1;

    /// <summary>The JsonIgnoreCondition of a member, <c>Always</c> (1) when the attribute gives none; null without the attribute.</summary>
    private static int? IgnoreCondition(IPropertySymbol property)
    {
        AttributeData? ignore = Attribute(property, Serialization + "JsonIgnoreAttribute");
        if (ignore is null)
        {
            return null;
        }
        foreach (KeyValuePair<string, TypedConstant> argument in ignore.NamedArguments)
        {
            if (argument.Key == "Condition" && argument.Value.Value is int condition)
            {
                return condition;
            }
        }
        return 1;
    }

    /// <summary>The member's JSON name: [JsonPropertyName], else the naming policy of its type, of its assembly, or its own.</summary>
    public string JsonName(IPropertySymbol property)
    {
        if (Attribute(property, Serialization + "JsonPropertyNameAttribute")?.ConstructorArguments.FirstOrDefault().Value is string name)
        {
            return name;
        }
        int policy = NamingPolicyOf(property.ContainingType) ?? (SymbolEqualityComparer.Default.Equals(property.ContainingAssembly, _compilation.Assembly)
            ? _assemblyNamingPolicy
            : NamingPolicyOf(property.ContainingAssembly) ?? 0);
        switch (policy)
        {
            case 0:
                return property.Name;
            case 1:
                return CamelCase(property.Name);
            default:
                Report(Diagnostics.UnsupportedNamingPolicy, property.ContainingType, Display(property.ContainingType), PolicyName(policy));
                return property.Name;
        }
    }

    private static string PolicyName(int policy) => policy switch
    {
        2 => "SnakeCaseLower",
        3 => "SnakeCaseUpper",
        4 => "KebabCaseLower",
        5 => "KebabCaseUpper",
        _ => policy.ToString(CultureInfo.InvariantCulture),
    };

    private static int? NamingPolicyOf(ISymbol symbol)
    {
        AttributeData? serializable = Attribute(symbol, "Evariops.Formats.SimdJson.SimdJsonSerializableAttribute");
        if (serializable is null)
        {
            return null;
        }
        foreach (KeyValuePair<string, TypedConstant> argument in serializable.NamedArguments)
        {
            if (argument.Key == "PropertyNamingPolicy" && argument.Value.Value is int policy)
            {
                return policy;
            }
        }
        return null;
    }

    /// <summary>System.Text.Json's camel case: the leading capitals lowered, but the last one before a lower letter.</summary>
    internal static string CamelCase(string name)
    {
        if (name.Length == 0 || !char.IsUpper(name[0]))
        {
            return name;
        }
        char[] chars = name.ToCharArray();
        for (int i = 0; i < chars.Length; i++)
        {
            if (i == 1 && !char.IsUpper(chars[i]))
            {
                break;
            }
            bool hasNext = i + 1 < chars.Length;
            if (i > 0 && hasNext && !char.IsUpper(chars[i + 1]))
            {
                if (chars[i + 1] == ' ')
                {
                    chars[i] = char.ToLowerInvariant(chars[i]);
                }
                break;
            }
            chars[i] = char.ToLowerInvariant(chars[i]);
        }
        return new string(chars);
    }

    // ---- Required members and defaults. ----

    /// <summary>
    /// Required: C# <c>required</c>, [Required], [JsonRequired], or a non-nullable reference with no value of its own,
    /// which only the manifest can give.
    /// </summary>
    private static bool IsRequired(IPropertySymbol property)
    {
        if (property.IsRequired || Has(property, DataAnnotations + "RequiredAttribute") || Has(property, Serialization + "JsonRequiredAttribute"))
        {
            return true;
        }
        if (!property.Type.IsReferenceType || property.NullableAnnotation != NullableAnnotation.NotAnnotated || property.SetMethod is null)
        {
            return false;
        }
        PropertyDeclarationSyntax? declaration = Declaration(property);
        if (declaration is null || declaration.ExpressionBody is not null)
        {
            return false;
        }
        return declaration.Initializer is null || IsNullValue(declaration.Initializer.Value);
    }

    private static bool IsNullValue(ExpressionSyntax value) => value switch
    {
        PostfixUnaryExpressionSyntax { RawKind: (int)SyntaxKind.SuppressNullableWarningExpression } suppressed => IsNullValue(suppressed.Operand),
        LiteralExpressionSyntax literal => literal.IsKind(SyntaxKind.NullLiteralExpression) || literal.IsKind(SyntaxKind.DefaultLiteralExpression),
        DefaultExpressionSyntax => true,
        _ => false,
    };

    private static PropertyDeclarationSyntax? Declaration(IPropertySymbol property)
        => property.DeclaringSyntaxReferences.Select(r => r.GetSyntax()).OfType<PropertyDeclarationSyntax>().FirstOrDefault();

    /// <summary>
    /// A constant initializer of a scalar, unless it is a time, or an empty string: that one is how a model avoids a null,
    /// not a value it asks for. A zero or a <c>false</c> written out is one: it tells the member that has it from the one
    /// that has none.
    /// </summary>
    private object? DefaultValue(IPropertySymbol property, JsonObject schema)
    {
        if (schema.Get("type") is not ("string" or "integer" or "number" or "boolean") || schema.Get("format") is "date-time" or "date")
        {
            return null;
        }
        if (Declaration(property)?.Initializer?.Value is not { } value)
        {
            return null;
        }
        SemanticModel model = _compilation.GetSemanticModel(value.SyntaxTree);
        ITypeSymbol type = property.Type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullable
            ? nullable.TypeArguments[0]
            : property.Type;
        if (type.TypeKind == TypeKind.Enum)
        {
            if (model.GetSymbolInfo(value).Symbol is IFieldSymbol { HasConstantValue: true } field)
            {
                return schema.Get("type") as string == "string" ? EnumName(field) : System.Convert.ToInt64(field.ConstantValue, CultureInfo.InvariantCulture);
            }
            return null;
        }
        Optional<object?> constant = model.GetConstantValue(value);
        if (!constant.HasValue || constant.Value is null)
        {
            return null;
        }
        return constant.Value switch
        {
            string text => text.Length == 0 ? null : text,
            bool flag => flag,
            char c => c == '\0' ? null : c.ToString(),
            float or double or decimal => System.Convert.ToDouble(constant.Value, CultureInfo.InvariantCulture),
            _ => System.Convert.ToInt64(constant.Value, CultureInfo.InvariantCulture),
        };
    }

    // ---- Facets and rules. ----

    private void Facets(IPropertySymbol property, JsonObject schema)
    {
        string kind = schema.Get("type") as string ?? "";
        bool map = kind == "object" && schema.Get("additionalProperties") is not null;
        foreach (AttributeData attribute in property.GetAttributes())
        {
            string name = attribute.AttributeClass?.ToDisplayString() ?? "";
            ImmutableArgs args = new(attribute);
            switch (name)
            {
                case Manifests + "PatternAttribute":
                case DataAnnotations + "RegularExpressionAttribute":
                    if (kind != "string")
                    {
                        Misplaced(attribute, property, "a pattern applies to a string");
                        break;
                    }
                    schema.Set("pattern", args.String(0));
                    break;
                case Manifests + "RangeAttribute":
                case DataAnnotations + "RangeAttribute":
                    if (kind is not ("integer" or "number"))
                    {
                        Misplaced(attribute, property, "a range applies to a number");
                        break;
                    }
                    // DataAnnotations' Range(Type, string, string) puts its bounds after the type.
                    int first = attribute.ConstructorArguments.Length == 3 ? 1 : 0;
                    if (args.Double(first) is { } minimum && args.Double(first + 1) is { } maximum)
                    {
                        // An infinite bound is no bound: the range is open on that side.
                        if (!double.IsInfinity(minimum))
                        {
                            schema.Set("minimum", Number(minimum, kind));
                        }
                        if (!double.IsInfinity(maximum))
                        {
                            schema.Set("maximum", Number(maximum, kind));
                        }
                    }
                    else
                    {
                        Misplaced(attribute, property, "its bounds must be numbers");
                    }
                    if (args.Named("ExclusiveMinimum") is true || args.Named("MinimumIsExclusive") is true)
                    {
                        schema.Set("exclusiveMinimum", true);
                    }
                    if (args.Named("ExclusiveMaximum") is true || args.Named("MaximumIsExclusive") is true)
                    {
                        schema.Set("exclusiveMaximum", true);
                    }
                    break;
                case Manifests + "LengthAttribute":
                    Length(attribute, property, schema, kind, map, args.Named("Min") as int?, args.Named("Max") as int?);
                    break;
                case DataAnnotations + "MaxLengthAttribute":
                    Length(attribute, property, schema, kind, map, null, args.Int(0));
                    break;
                case DataAnnotations + "MinLengthAttribute":
                    Length(attribute, property, schema, kind, map, args.Int(0), null);
                    break;
                case DataAnnotations + "StringLengthAttribute":
                    Length(attribute, property, schema, kind, map, args.Named("MinimumLength") as int?, args.Int(0));
                    break;
                case DataAnnotations + "LengthAttribute":
                    Length(attribute, property, schema, kind, map, args.Int(0), args.Int(1));
                    break;
                case Manifests + "AllowedValuesAttribute":
                case DataAnnotations + "AllowedValuesAttribute":
                    AllowedValues(attribute, property, schema, kind);
                    break;
                case Manifests + "ListMapAttribute":
                    ListMap(attribute, property, schema, kind, args.Strings());
                    break;
            }
        }
    }

    private static object Number(double value, string kind)
        => kind == "integer" && value == Math.Floor(value) ? (object)(long)value : value;

    private void Length(AttributeData attribute, IPropertySymbol property, JsonObject schema, string kind, bool map, int? min, int? max)
    {
        string prefix = kind switch
        {
            "string" => "Length",
            "array" => "Items",
            "object" when map => "Properties",
            _ => "",
        };
        if (prefix.Length == 0)
        {
            Misplaced(attribute, property, "a length applies to a string, a list or a map");
            return;
        }
        if (min is >= 0)
        {
            schema.Set("min" + prefix, min.Value);
        }
        if (max is >= 0)
        {
            schema.Set("max" + prefix, max.Value);
        }
    }

    private void AllowedValues(AttributeData attribute, IPropertySymbol property, JsonObject schema, string kind)
    {
        if (schema.Get("enum") is not null)
        {
            Misplaced(attribute, property, "an enum's values are its type's");
            return;
        }
        var values = new List<object>();
        foreach (TypedConstant value in attribute.ConstructorArguments.SelectMany(a => a.Kind == TypedConstantKind.Array ? a.Values : [a]))
        {
            if (value.IsNull)
            {
                continue;   // A member left out is always allowed.
            }
            object? allowed = value.Value switch
            {
                string text when kind == "string" => text,
                int or long or short or byte when kind is "integer" or "number" => System.Convert.ToInt64(value.Value, CultureInfo.InvariantCulture),
                float or double when kind == "number" => System.Convert.ToDouble(value.Value, CultureInfo.InvariantCulture),
                _ => null,
            };
            if (allowed is null)
            {
                Misplaced(attribute, property, "its values are of the member's type, a string or a number");
                return;
            }
            values.Add(allowed);
        }
        if (values.Count == 0)
        {
            Misplaced(attribute, property, "it needs a value");
            return;
        }
        schema.Set("enum", values);
    }

    private void ListMap(AttributeData attribute, IPropertySymbol property, JsonObject schema, string kind, List<string> keys)
    {
        if (kind != "array" || schema.Get("items") is not JsonObject items || items.Get("properties") is not JsonObject itemProperties)
        {
            Misplaced(attribute, property, "a list map is a list of objects");
            return;
        }
        if (keys.Count == 0 || keys.Any(k => itemProperties.Get(k) is null))
        {
            Misplaced(attribute, property, $"its keys ({string.Join(", ", keys)}) must be members of the items");
            return;
        }
        schema.Set("x-kubernetes-list-type", "map").Set("x-kubernetes-list-map-keys", keys.Cast<object>().ToList());
        // The API server refuses a list map whose keys are neither required nor defaulted.
        var required = items.Get("required") as List<object> ?? [];
        foreach (string key in keys.Where(k => !required.Contains(k)))
        {
            required.Add(key);
        }
        items.Set("required", required);
    }

    private void Misplaced(AttributeData attribute, IPropertySymbol property, string why)
    {
        string name = attribute.AttributeClass?.Name ?? "";
        Report(Diagnostics.MisplacedFacet, property, name.EndsWith("Attribute", StringComparison.Ordinal) ? name.Substring(0, name.Length - 9) : name,
            $"{Display(property.ContainingType)}.{property.Name}", why);
    }

    /// <summary>The CEL rule of [Immutable] or [ImmutablePresence], on the enclosing object.</summary>
    private static JsonObject? ImmutabilityRule(IPropertySymbol property, string name)
    {
        string field = CelField(name);
        if (Attribute(property, Manifests + "ImmutableAttribute") is { } immutable)
        {
            return new JsonObject()
                .Set("rule", $"has(self.{field}) == has(oldSelf.{field}) && (!has(self.{field}) || self.{field} == oldSelf.{field})")
                .Set("message", new ImmutableArgs(immutable).Named("Reason") as string ?? $"{name} is immutable");
        }
        if (Attribute(property, Manifests + "ImmutablePresenceAttribute") is { } presence)
        {
            return new JsonObject()
                .Set("rule", $"has(self.{field}) == has(oldSelf.{field})")
                .Set("message", new ImmutableArgs(presence).Named("Reason") as string ?? $"{name} cannot be added or removed");
        }
        return null;
    }

    /// <summary>A member's name in a CEL expression: the API server escapes reserved words and some characters.</summary>
    internal static string CelField(string name)
    {
        if (CelReserved.Contains(name))
        {
            return "__" + name + "__";
        }
        var escaped = new StringBuilder(name.Length);
        for (int i = 0; i < name.Length; i++)
        {
            if (name[i] == '_' && i + 1 < name.Length && name[i + 1] == '_')
            {
                escaped.Append("__underscores__");
                i++;
                continue;
            }
            escaped.Append(name[i] switch
            {
                '.' => "__dot__",
                '-' => "__dash__",
                '/' => "__slash__",
                _ => name[i].ToString(),
            });
        }
        return escaped.ToString();
    }

    private static List<object> CelRules(ISymbol symbol)
    {
        var rules = new List<object>();
        foreach (AttributeData attribute in symbol.GetAttributes())
        {
            if (attribute.AttributeClass?.ToDisplayString() != Manifests + "CelRuleAttribute")
            {
                continue;
            }
            var args = new ImmutableArgs(attribute);
            var rule = new JsonObject().Set("rule", args.String(0));
            rule.Set("message", args.Named("Message") as string);
            rule.Set("messageExpression", args.Named("MessageExpression") as string);
            rule.Set("reason", args.Named("Reason") as string);
            rule.Set("fieldPath", args.Named("FieldPath") as string);
            if (args.Named("OptionalOldSelf") is true)
            {
                rule.Set("optionalOldSelf", true);
            }
            rules.Add(rule);
        }
        return rules;
    }

    // ---- Descriptions. ----

    /// <summary>[Description], else the summary of the documentation comment, on one line, its references as plain words.</summary>
    public static string? Describe(ISymbol symbol)
    {
        if (Attribute(symbol, "System.ComponentModel.DescriptionAttribute")?.ConstructorArguments.FirstOrDefault().Value is string described)
        {
            return described;
        }
        string? xml = symbol.GetDocumentationCommentXml(CultureInfo.InvariantCulture, expandIncludes: true);
        if (string.IsNullOrWhiteSpace(xml))
        {
            return null;
        }
        try
        {
            XElement? summary = XElement.Parse(xml).Element("summary");
            if (summary is null)
            {
                return null;
            }
            var text = new StringBuilder();
            Flatten(summary, text);
            return string.Join(" ", text.ToString().Split([' ', '\n', '\r', '\t'], StringSplitOptions.RemoveEmptyEntries));
        }
        catch (System.Xml.XmlException)
        {
            return null;
        }
    }

    private static void Flatten(XElement element, StringBuilder text)
    {
        foreach (XNode node in element.Nodes())
        {
            switch (node)
            {
                case XText plain:
                    text.Append(plain.Value);
                    break;
                case XElement { Name.LocalName: "see" or "seealso" } see:
                    string? reference = (string?)see.Attribute("cref") ?? (string?)see.Attribute("langword") ?? (string?)see.Attribute("href");
                    if (see.Nodes().Any())
                    {
                        Flatten(see, text);
                    }
                    else if (reference is not null)
                    {
                        text.Append(ShortName(reference));
                    }
                    break;
                case XElement { Name.LocalName: "paramref" or "typeparamref" } parameter:
                    text.Append((string?)parameter.Attribute("name"));
                    break;
                case XElement { Name.LocalName: "para" or "br" } paragraph:
                    text.Append(' ');
                    Flatten(paragraph, text);
                    text.Append(' ');
                    break;
                case XElement other:
                    Flatten(other, text);
                    break;
            }
        }
    }

    private static string ShortName(string cref)
    {
        string name = cref.Length > 2 && cref[1] == ':' ? cref.Substring(2) : cref;
        int paren = name.IndexOf('(');
        if (paren >= 0)
        {
            name = name.Substring(0, paren);
        }
        int tick = name.IndexOf('`');
        if (tick >= 0)
        {
            name = name.Substring(0, tick);
        }
        int dot = name.LastIndexOf('.');
        return dot >= 0 ? name.Substring(dot + 1) : name;
    }

    // ---- Attributes. ----

    private static AttributeData? Attribute(ISymbol symbol, string fullName)
    {
        foreach (AttributeData attribute in symbol.GetAttributes())
        {
            if (attribute.AttributeClass?.ToDisplayString() == fullName)
            {
                return attribute;
            }
        }
        return null;
    }

    private static bool Has(ISymbol symbol, string fullName) => Attribute(symbol, fullName) is not null;

    private static string Display(ISymbol symbol) => symbol.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat);

    /// <summary>The arguments of an attribute, read without reflection.</summary>
    private readonly struct ImmutableArgs(AttributeData attribute)
    {
        public string? String(int index) => index < attribute.ConstructorArguments.Length ? attribute.ConstructorArguments[index].Value as string : null;

        public int? Int(int index) => index < attribute.ConstructorArguments.Length && attribute.ConstructorArguments[index].Value is int value ? value : null;

        public double? Double(int index)
        {
            if (index >= attribute.ConstructorArguments.Length)
            {
                return null;
            }
            object? value = attribute.ConstructorArguments[index].Value;
            return value switch
            {
                int or long or double or float or short or byte => System.Convert.ToDouble(value, CultureInfo.InvariantCulture),
                string text when double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed) => parsed,
                _ => null,
            };
        }

        public List<string> Strings()
        {
            var values = new List<string>();
            foreach (TypedConstant argument in attribute.ConstructorArguments)
            {
                if (argument.Kind == TypedConstantKind.Array)
                {
                    values.AddRange(argument.Values.Select(v => v.Value as string).Where(v => v is not null)!);
                }
                else if (argument.Value is string single)
                {
                    values.Add(single);
                }
            }
            return values;
        }

        public object? Named(string name)
        {
            foreach (KeyValuePair<string, TypedConstant> argument in attribute.NamedArguments)
            {
                if (argument.Key == name)
                {
                    return argument.Value.Value;
                }
            }
            return null;
        }
    }
}
