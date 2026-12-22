using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Text;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace Evariops.Kubernetes.SourceGeneration.Crds;

/// <summary>
/// Writes the CustomResourceDefinition of each <c>[KubernetesResource]</c> class at build time, in an assembly marked
/// <c>[assembly: GenerateCustomResourceDefinitions]</c> (PLAN L6, F3): the schema of
/// its spec and status, its names, scope, subresources, printer columns, and its versions when several classes share a
/// group and a plural. Each resource class gets <c>CustomResourceDefinition()</c> and <c>ExcludedFromStatusHash</c>; the
/// assembly gets <c>Evariops.Kubernetes.Generated.CustomResourceDefinitions.All()</c>. No reflection, at build time or at
/// run time.
/// </summary>
[Generator(LanguageNames.CSharp)]
public sealed class CustomResourceDefinitionGenerator : IIncrementalGenerator
{
    internal const string AttributeName = "Evariops.Kubernetes.KubernetesResourceAttribute";
    private const string Manifests = "Evariops.Kubernetes.Manifests.";

    /// <summary>The name of the step that builds the models (for the caching tests).</summary>
    internal const string ModelsStep = "Versions";

    /// <inheritdoc/>
    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        IncrementalValuesProvider<VersionModel> versions = context.SyntaxProvider.ForAttributeWithMetadataName(
            AttributeName,
            predicate: static (node, _) => node is ClassDeclarationSyntax,
            transform: static (context, cancellationToken) => Build(context, cancellationToken))
            .WithTrackingName(ModelsStep);
        context.RegisterSourceOutput(versions.Collect(), static (output, all) => Generate(output, all));
    }

    internal static VersionModel Build(GeneratorAttributeSyntaxContext context, CancellationToken cancellationToken)
    {
        var type = (INamedTypeSymbol)context.TargetSymbol;
        var declaration = (ClassDeclarationSyntax)context.TargetNode;
        LocationInfo? location = LocationInfo.From(declaration.Identifier.GetLocation());
        var diagnostics = new List<DiagnosticInfo>();
        bool asked = Has(context.SemanticModel.Compilation.Assembly, Manifests + "GenerateCustomResourceDefinitionsAttribute")
            && !Has(type, Manifests + "NotOwnedAttribute");
        AttributeData attribute = context.Attributes[0];
        string group = Named<string>(attribute, "Group") ?? "";
        string version = Named<string>(attribute, "Version") ?? "";
        string kind = Named<string>(attribute, "Kind") is { Length: > 0 } k ? k : type.Name;
        string plural = Named<string>(attribute, "Plural") ?? "";
        bool cluster = Named<int?>(attribute, "Scope") == 1;
        INamedTypeSymbol? resource = CustomResourceBase(type);
        bool hasStatus = resource is not { Arity: 1 };
        int subresources = Named<int?>(attribute, "Subresources") ?? (hasStatus ? 1 : 0);

        // The resource generator reports the shapes it refuses; this one only stays out of them.
        bool canGenerate = asked && declaration.Modifiers.Any(SyntaxKind.PartialKeyword) && type.ContainingType is null
            && type.TypeParameters.Length == 0 && !type.IsAbstract && group.Length > 0 && version.Length > 0 && plural.Length > 0;
        if (resource is null || (!hasStatus && (subresources & 1) != 0))
        {
            canGenerate = false;
        }

        string versionJson = "";
        var excluded = new List<string>();
        if (canGenerate)
        {
            try
            {
                versionJson = VersionBody(context.SemanticModel.Compilation, type, resource!, subresources, diagnostics, location, excluded, cancellationToken);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                diagnostics.Add(new DiagnosticInfo(Diagnostics.GeneratorFailure.Id, location, new EquatableArray<string>([type.Name, exception.Message])));
                canGenerate = false;
            }
            if (diagnostics.Any(d => Diagnostics.Get(d.Id).DefaultSeverity == DiagnosticSeverity.Error))
            {
                canGenerate = false;
            }
        }
        if (canGenerate && context.SemanticModel.SyntaxTree.Options.DocumentationMode == DocumentationMode.None)
        {
            diagnostics.Add(new DiagnosticInfo(Diagnostics.NoDocumentation.Id, location, new EquatableArray<string>([type.Name])));
        }

        return new VersionModel(
            type.ContainingNamespace.IsGlobalNamespace ? null : type.ContainingNamespace.ToDisplayString(),
            type.Name,
            group,
            plural,
            kind,
            cluster,
            version,
            Has(type, Manifests + "StorageVersionAttribute"),
            Has(type, Manifests + "DeprecatedVersionAttribute"),
            Named<string>(Attribute(type, Manifests + "DeprecatedVersionAttribute"), "Warning"),
            versionJson,
            new EquatableArray<string>([.. Strings(Attribute(type, Manifests + "ShortNamesAttribute"))]),
            new EquatableArray<string>([.. Strings(Attribute(type, Manifests + "CategoriesAttribute"))]),
            new EquatableArray<string>([.. excluded.OrderBy(e => e, StringComparer.Ordinal)]),
            canGenerate,
            new EquatableArray<DiagnosticInfo>([.. diagnostics]),
            location);
    }

    /// <summary>
    /// The members of a version after its name, served and storage flags: its schema, subresources and printer columns.
    /// </summary>
    private static string VersionBody(Compilation compilation, INamedTypeSymbol type, INamedTypeSymbol resource, int subresources,
        List<DiagnosticInfo> diagnostics, LocationInfo? location, List<string> excluded, CancellationToken cancellationToken)
    {
        var builder = new SchemaBuilder(compilation, diagnostics, location);
        var properties = new JsonObject()
            .Set("apiVersion", new JsonObject().Set("type", "string"))
            .Set("kind", new JsonObject().Set("type", "string"))
            .Set("metadata", new JsonObject().Set("type", "object"));
        string[] parts = ["spec", "status"];
        for (int i = 0; i < resource.TypeArguments.Length; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ITypeSymbol part = resource.TypeArguments[i];
            if (!SymbolEqualityComparer.Default.Equals(part.ContainingAssembly, compilation.Assembly)
                && !part.ContainingNamespace.ToDisplayString().StartsWith("Evariops.Kubernetes", StringComparison.Ordinal))
            {
                diagnostics.Add(new DiagnosticInfo(Diagnostics.ForeignType.Id, location,
                    new EquatableArray<string>([type.Name, parts[i], part.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat)])));
            }
            JsonObject schema = builder.Type(part, null, 1, new HashSet<ITypeSymbol>(SymbolEqualityComparer.Default));
            if (SchemaBuilder.Describe(part) is { Length: > 0 } description)
            {
                schema.Set("description", description);
            }
            properties.Set(parts[i], schema);
            if (i == 1)
            {
                // Only the status's excluded members matter to the status writer.
                excluded.AddRange(builder.ExcludedFromStatusHash);
            }
            builder = new SchemaBuilder(compilation, diagnostics, location);
        }

        var root = new JsonObject();
        if (SchemaBuilder.Describe(type) is { Length: > 0 } summary)
        {
            root.Set("description", summary);
        }
        root.Set("type", "object").Set("properties", properties);
        if ((properties.Get("spec") as JsonObject)?.Get("required") is List<object> { Count: > 0 })
        {
            // An object without its spec would be one without the members the spec cannot do without.
            root.Set("required", new List<object> { "spec" });
        }

        var body = new JsonObject().Set("schema", new JsonObject().Set("openAPIV3Schema", root));
        var subresourceJson = new JsonObject();
        if ((subresources & 1) != 0)
        {
            subresourceJson.Set("status", new JsonObject());
        }
        if ((subresources & 2) != 0)
        {
            subresourceJson.Set("scale", ScalePaths(type, properties, diagnostics, location));
        }
        else if (Has(type, Manifests + "ScalePathsAttribute"))
        {
            diagnostics.Add(new DiagnosticInfo(Diagnostics.ScalePath.Id, location,
                new EquatableArray<string>([type.Name, "[ScalePaths] says where it reads, and Subresources does not have ResourceSubresources.Scale"])));
        }
        if (subresourceJson.Count > 0)
        {
            body.Set("subresources", subresourceJson);
        }
        var columns = new List<object>();
        foreach (AttributeData column in type.GetAttributes().Where(a => a.AttributeClass?.ToDisplayString() == Manifests + "PrinterColumnAttribute"))
        {
            var json = new JsonObject()
                .Set("name", column.ConstructorArguments[0].Value as string)
                .Set("type", Named<string>(column, "Type") ?? "string")
                .Set("jsonPath", column.ConstructorArguments[1].Value as string);
            json.Set("format", Named<string>(column, "Format"));
            json.Set("description", Named<string>(column, "Description"));
            if (Named<int?>(column, "Priority") is int priority and not 0)
            {
                json.Set("priority", priority);
            }
            columns.Add(json);
        }
        if (columns.Count > 0)
        {
            body.Set("additionalPrinterColumns", columns);
        }
        string text = JsonText.Write(body);
        return text.Substring(1, text.Length - 2);
    }

    /// <summary>The scale subresource: its paths, each one of a member the schema has, or <c>/scale</c> would answer an error on every object.</summary>
    private static JsonObject ScalePaths(INamedTypeSymbol type, JsonObject properties, List<DiagnosticInfo> diagnostics, LocationInfo? location)
    {
        AttributeData? paths = Attribute(type, Manifests + "ScalePathsAttribute");
        string specReplicas = Named<string>(paths, "SpecReplicas") ?? ".spec.replicas";
        string statusReplicas = Named<string>(paths, "StatusReplicas") ?? ".status.replicas";
        string? labelSelector = Named<string>(paths, "LabelSelector");
        Check(specReplicas, "integer", ".spec.");
        Check(statusReplicas, "integer", ".status.");
        var scale = new JsonObject().Set("specReplicasPath", specReplicas).Set("statusReplicasPath", statusReplicas);
        if (labelSelector is not null)
        {
            Check(labelSelector, "string", ".spec.", ".status.");
            scale.Set("labelSelectorPath", labelSelector);
        }
        return scale;

        void Check(string path, string kind, params string[] roots)
        {
            string? problem = null;
            if (!roots.Any(r => path.StartsWith(r, StringComparison.Ordinal)))
            {
                problem = $"'{path}' is not under {string.Join(" nor ", roots.Select(r => r.TrimEnd('.')))}";
            }
            else if (path.IndexOf('[') >= 0)
            {
                problem = $"'{path}' goes through a list or a map by its key, which the API server does not take here";
            }
            else
            {
                JsonObject? schema = new JsonObject().Set("properties", properties);
                foreach (string name in path.Substring(1).Split('.'))
                {
                    if (schema.Get("x-kubernetes-preserve-unknown-fields") is true)
                    {
                        return; // kept as written: nothing says what is in it
                    }
                    schema = schema.Get("additionalProperties") as JsonObject ?? (schema.Get("properties") as JsonObject)?.Get(name) as JsonObject;
                    if (schema is null)
                    {
                        break;
                    }
                }
                if (schema is null)
                {
                    problem = $"no member is at '{path}'";
                }
                else if (schema.Get("type") is string found && found != kind)
                {
                    problem = $"'{path}' is of type {found}, not {kind}";
                }
            }
            if (problem is not null)
            {
                diagnostics.Add(new DiagnosticInfo(Diagnostics.ScalePath.Id, location, new EquatableArray<string>([type.Name, problem])));
            }
        }
    }

    private static INamedTypeSymbol? CustomResourceBase(INamedTypeSymbol type)
    {
        for (INamedTypeSymbol? current = type.BaseType; current is not null; current = current.BaseType)
        {
            if (current.OriginalDefinition.ToDisplayString() is "Evariops.Kubernetes.CustomResource<TSpec, TStatus>" or "Evariops.Kubernetes.CustomResource<TSpec>")
            {
                return current;
            }
        }
        return null;
    }

    // ---- Output. ----

    private static void Generate(SourceProductionContext output, ImmutableArray<VersionModel> all)
    {
        foreach (VersionModel model in all)
        {
            foreach (DiagnosticInfo diagnostic in model.Diagnostics)
            {
                output.ReportDiagnostic(diagnostic.ToDiagnostic());
            }
        }
        var definitions = new List<(VersionModel Owner, string Name)>();
        foreach (IGrouping<string, VersionModel> crd in all.Where(m => m.CanGenerate).GroupBy(m => m.Plural + "." + m.Group).OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            VersionModel[] versions = [.. crd.OrderBy(v => v.Version, StringComparer.Ordinal)];
            if (Validate(crd.Key, versions) is { } problem)
            {
                output.ReportDiagnostic(Diagnostic.Create(Diagnostics.InconsistentVersions, versions[0].Location?.ToLocation(), crd.Key, problem));
                continue;
            }
            string json = Definition(crd.Key, versions);
            foreach (VersionModel version in versions)
            {
                output.AddSource($"{version.Namespace}.{version.ClassName}.CustomResourceDefinition.g.cs", SourceText.From(Partial(version, json), Encoding.UTF8));
            }
            definitions.Add((versions.FirstOrDefault(v => v.Storage) ?? versions[0], crd.Key));
        }
        if (definitions.Count > 0)
        {
            output.AddSource("Evariops.Kubernetes.Generated.CustomResourceDefinitions.g.cs", SourceText.From(Registry(definitions), Encoding.UTF8));
        }
    }

    private static string? Validate(string name, VersionModel[] versions)
    {
        if (versions.Select(v => v.Kind).Distinct().Count() > 1)
        {
            return "its versions have different kinds";
        }
        if (versions.Select(v => v.ClusterScoped).Distinct().Count() > 1)
        {
            return "its versions have different scopes";
        }
        if (versions.Select(v => v.Version).Distinct().Count() != versions.Length)
        {
            return $"two classes declare the same version";
        }
        int storage = versions.Count(v => v.Storage);
        if (versions.Length > 1 && storage != 1)
        {
            return storage == 0 ? "with several versions, mark the stored one [StorageVersion]" : "only one version is [StorageVersion]";
        }
        return null;
    }

    private static string Definition(string name, VersionModel[] versions)
    {
        VersionModel first = versions[0];
        var names = new JsonObject()
            .Set("kind", first.Kind)
            .Set("listKind", first.Kind + "List")
            .Set("plural", first.Plural)
            .Set("singular", first.Kind.ToLowerInvariant());
        string[] shortNames = [.. versions.SelectMany(v => v.ShortNames).Distinct(StringComparer.Ordinal)];
        if (shortNames.Length > 0)
        {
            names.Set("shortNames", shortNames.Cast<object>().ToList());
        }
        string[] categories = [.. versions.SelectMany(v => v.Categories).Distinct(StringComparer.Ordinal)];
        if (categories.Length > 0)
        {
            names.Set("categories", categories.Cast<object>().ToList());
        }
        var text = new StringBuilder();
        text.Append("{\"apiVersion\":\"apiextensions.k8s.io/v1\",\"kind\":\"CustomResourceDefinition\",\"metadata\":{\"name\":\"").Append(name)
            .Append("\"},\"spec\":{\"group\":\"").Append(first.Group).Append("\",\"names\":").Append(JsonText.Write(names))
            .Append(",\"scope\":\"").Append(first.ClusterScoped ? "Cluster" : "Namespaced").Append("\",\"versions\":[");
        for (int i = 0; i < versions.Length; i++)
        {
            VersionModel version = versions[i];
            bool storage = versions.Length == 1 || version.Storage;
            text.Append(i == 0 ? "" : ",").Append("{\"name\":\"").Append(version.Version).Append("\",\"served\":true,\"storage\":")
                .Append(storage ? "true" : "false");
            if (version.Deprecated)
            {
                text.Append(",\"deprecated\":true");
                if (version.DeprecationWarning is { } warning)
                {
                    text.Append(",\"deprecationWarning\":").Append(JsonText.Write(warning));
                }
            }
            text.Append(',').Append(version.VersionJson).Append('}');
        }
        return text.Append("]}}").ToString();
    }

    private static string Partial(VersionModel version, string json)
    {
        int quotes = 3;
        for (int run = 0, i = 0; i < json.Length; i++)
        {
            run = json[i] == '"' ? run + 1 : 0;
            quotes = Math.Max(quotes, run + 1);
        }
        string delimiter = new('"', quotes);
        var text = new StringBuilder();
        text.AppendLine("// <auto-generated/>").AppendLine("#nullable enable").AppendLine();
        if (version.Namespace is not null)
        {
            text.Append("namespace ").Append(version.Namespace).AppendLine(";").AppendLine();
        }
        text.Append("partial class ").AppendLine(version.ClassName).AppendLine("{");
        text.AppendLine("    /// <summary>The CustomResourceDefinition of this resource, every version, as JSON (generated at build time).</summary>");
        text.Append("    public static global::System.ReadOnlySpan<byte> CustomResourceDefinitionJson => ").Append(delimiter).Append(json).Append(delimiter).AppendLine("u8;");
        text.AppendLine();
        text.AppendLine("    /// <summary>A new copy of the CustomResourceDefinition of this resource (generated at build time).</summary>");
        text.AppendLine("    public static global::Evariops.Kubernetes.Models.V1CustomResourceDefinition CustomResourceDefinition()");
        text.AppendLine("        => global::Evariops.Formats.SimdJson.SimdJsonSerializer.Deserialize<global::Evariops.Kubernetes.Models.V1CustomResourceDefinition>(CustomResourceDefinitionJson)!;");
        text.AppendLine();
        text.AppendLine("    /// <summary>The status members marked [ExcludeFromStatusHash], for StatusWriterOptions.ExcludedFromHash.</summary>");
        text.Append("    public static global::System.Collections.Generic.IReadOnlyList<string> ExcludedFromStatusHash { get; } = [");
        text.Append(string.Join(", ", version.ExcludedFromStatusHash.Select(n => JsonText.Write(n)))).AppendLine("];");
        text.AppendLine("}");
        return text.ToString();
    }

    private static string Registry(List<(VersionModel Owner, string Name)> definitions)
    {
        var text = new StringBuilder();
        text.AppendLine("// <auto-generated/>").AppendLine("#nullable enable").AppendLine();
        text.AppendLine("namespace Evariops.Kubernetes.Generated;").AppendLine();
        text.AppendLine("/// <summary>The CustomResourceDefinitions of the resources of this assembly (generated at build time).</summary>");
        text.AppendLine("internal static class CustomResourceDefinitions");
        text.AppendLine("{");
        text.AppendLine("    /// <summary>The names of the CRDs, in the order of <see cref=\"All\"/>.</summary>");
        text.Append("    public static global::System.Collections.Generic.IReadOnlyList<string> Names { get; } = [");
        text.Append(string.Join(", ", definitions.Select(d => JsonText.Write(d.Name)))).AppendLine("];");
        text.AppendLine();
        text.AppendLine("    /// <summary>A new copy of each CRD, for a <c>CrdInstaller</c> or the manifests.</summary>");
        text.AppendLine("    public static global::System.Collections.Generic.IReadOnlyList<global::Evariops.Kubernetes.Models.V1CustomResourceDefinition> All() =>");
        text.AppendLine("    [");
        foreach ((VersionModel owner, string _) in definitions)
        {
            text.Append("        global::").Append(owner.Namespace is null ? "" : owner.Namespace + ".").Append(owner.ClassName).AppendLine(".CustomResourceDefinition(),");
        }
        text.AppendLine("    ];");
        text.AppendLine("}");
        return text.ToString();
    }

    // ---- Attribute arguments. ----

    private static AttributeData? Attribute(ISymbol symbol, string fullName)
        => symbol.GetAttributes().FirstOrDefault(a => a.AttributeClass?.ToDisplayString() == fullName);

    private static bool Has(ISymbol symbol, string fullName) => Attribute(symbol, fullName) is not null;

    private static T? Named<T>(AttributeData? attribute, string name)
    {
        if (attribute is null)
        {
            return default;
        }
        foreach (KeyValuePair<string, TypedConstant> argument in attribute.NamedArguments)
        {
            if (argument.Key == name && argument.Value.Value is T value)
            {
                return value;
            }
        }
        return default;
    }

    private static IEnumerable<string> Strings(AttributeData? attribute)
    {
        if (attribute is null)
        {
            yield break;
        }
        foreach (TypedConstant argument in attribute.ConstructorArguments)
        {
            if (argument.Kind == TypedConstantKind.Array)
            {
                foreach (TypedConstant value in argument.Values)
                {
                    if (value.Value is string text)
                    {
                        yield return text;
                    }
                }
            }
        }
    }
}
