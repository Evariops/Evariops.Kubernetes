using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace Evariops.Kubernetes.SourceGeneration;

/// <summary>
/// Makes a <c>[KubernetesResource]</c> class a resource: its <c>ResourceDescriptor</c>, and its
/// <c>ISimdJsonSerializable</c> implementation, which delegates to the hand-written codec of
/// <c>CustomResource&lt;TSpec, TStatus&gt;</c> or <c>CustomResource&lt;TSpec&gt;</c>. It never relies on SimdJson's generator, whose output it cannot see
/// (PLAN §3.4): the spec's and the status's codecs are reached through generic constraints.
/// </summary>
[Generator(LanguageNames.CSharp)]
public sealed class KubernetesResourceGenerator : IIncrementalGenerator
{
    internal const string AttributeName = "Evariops.Kubernetes.KubernetesResourceAttribute";

    /// <summary>The name of the step that builds the models (for the caching tests).</summary>
    internal const string ModelsStep = "Models";

    private static readonly Regex Version = new("^v[1-9][0-9]*((alpha|beta)[1-9][0-9]*)?$", RegexOptions.CultureInvariant);
    private static readonly Regex DnsLabel = new("^[a-z]([-a-z0-9]*[a-z0-9])?$", RegexOptions.CultureInvariant);
    private static readonly Regex DnsSubdomain = new("^[a-z0-9]([-a-z0-9]*[a-z0-9])?(\\.[a-z0-9]([-a-z0-9]*[a-z0-9])?)+$", RegexOptions.CultureInvariant);
    private static readonly Regex Kind = new("^[A-Z][A-Za-z0-9]*$", RegexOptions.CultureInvariant);

    /// <inheritdoc/>
    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        IncrementalValuesProvider<ResourceModel> models = context.SyntaxProvider.ForAttributeWithMetadataName(
            AttributeName,
            predicate: static (node, _) => node is ClassDeclarationSyntax,
            transform: static (context, cancellationToken) => Build(context, cancellationToken))
            .WithTrackingName(ModelsStep);
        context.RegisterSourceOutput(models, static (output, model) => Generate(output, model));
    }

    internal static ResourceModel Build(GeneratorAttributeSyntaxContext context, CancellationToken cancellationToken)
    {
        var type = (INamedTypeSymbol)context.TargetSymbol;
        var declaration = (ClassDeclarationSyntax)context.TargetNode;
        LocationInfo? location = LocationInfo.From(declaration.Identifier.GetLocation());
        string display = type.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat);
        var diagnostics = new List<DiagnosticInfo>();
        void Report(DiagnosticDescriptor descriptor, params string[] arguments)
            => diagnostics.Add(new DiagnosticInfo(descriptor.Id, location, new EquatableArray<string>(arguments)));

        bool canGenerate = true;
        if (!declaration.Modifiers.Any(SyntaxKind.PartialKeyword))
        {
            Report(Diagnostics.NotPartial, display);
            canGenerate = false;
        }
        if (type.ContainingType is not null)
        {
            Report(Diagnostics.UnsupportedShape, display, "a nested class is not supported; declare it at the top level of a namespace");
            canGenerate = false;
        }
        if (type.TypeParameters.Length > 0)
        {
            Report(Diagnostics.UnsupportedShape, display, "a generic class has no single descriptor");
            canGenerate = false;
        }
        if (type.IsAbstract)
        {
            Report(Diagnostics.UnsupportedShape, display, "an abstract class cannot be read: the codec creates instances");
            canGenerate = false;
        }
        if (!DerivesFromCustomResource(type))
        {
            Report(Diagnostics.NotCustomResource, display);
            canGenerate = false;
        }
        else if (!type.InstanceConstructors.Any(c => c.Parameters.Length == 0 && c.DeclaredAccessibility is Accessibility.Public or Accessibility.Internal or Accessibility.ProtectedOrInternal))
        {
            Report(Diagnostics.UnsupportedShape, display, "the codec needs a public or internal constructor without parameters");
            canGenerate = false;
        }
        cancellationToken.ThrowIfCancellationRequested();

        string group = "", version = "", kind = type.Name, plural = "";
        bool hasStatus = HasStatus(type);
        int scope = 0, subresources = hasStatus ? 1 : 0;
        foreach (KeyValuePair<string, TypedConstant> argument in context.Attributes[0].NamedArguments)
        {
            switch (argument.Key)
            {
                case "Group": group = argument.Value.Value as string ?? ""; break;
                case "Version": version = argument.Value.Value as string ?? ""; break;
                case "Kind" when argument.Value.Value is string { Length: > 0 } given: kind = given; break;
                case "Plural": plural = argument.Value.Value as string ?? ""; break;
                case "Scope": scope = argument.Value.Value is int s ? s : 0; break;
                case "Subresources": subresources = argument.Value.Value is int r ? r : 1; break;
            }
        }
        if (!DnsSubdomain.IsMatch(group))
        {
            Report(Diagnostics.InvalidDescriptor, display, "Group", $"'{group}' is not a lowercase DNS subdomain with at least one dot, as a CRD's group must be");
            canGenerate = false;
        }
        if (!Version.IsMatch(version))
        {
            Report(Diagnostics.InvalidDescriptor, display, "Version", $"'{version}' is not a Kubernetes version (v1, v1alpha1, v2beta3)");
            canGenerate = false;
        }
        if (!Kind.IsMatch(kind))
        {
            Report(Diagnostics.InvalidDescriptor, display, "Kind", $"'{kind}' is not a kind in CamelCase");
            canGenerate = false;
        }
        if (!DnsLabel.IsMatch(plural))
        {
            Report(Diagnostics.InvalidDescriptor, display, "Plural", plural.Length == 0
                ? "it is required, since English plurals are not guessed (garnetclusters, policies)"
                : $"'{plural}' is not a lowercase DNS label");
            canGenerate = false;
        }
        if (scope is not (0 or 1))
        {
            Report(Diagnostics.InvalidDescriptor, display, "Scope", $"{scope} is not a ResourceScope");
            canGenerate = false;
        }
        if ((subresources & ~3) != 0)
        {
            Report(Diagnostics.InvalidDescriptor, display, "Subresources", $"{subresources} is not a combination of ResourceSubresources");
            canGenerate = false;
        }

        if (!hasStatus && (subresources & 1) != 0)
        {
            Report(Diagnostics.InvalidDescriptor, display, "Subresources", "it has the status subresource and no status: derive from CustomResource<TSpec, TStatus>");
            canGenerate = false;
        }

        string? ns = type.ContainingNamespace.IsGlobalNamespace ? null : type.ContainingNamespace.ToDisplayString();
        return new ResourceModel(ns, type.Name, group, version, kind, plural, scope, subresources, canGenerate,
            new EquatableArray<DiagnosticInfo>([.. diagnostics]));
    }

    internal static bool DerivesFromCustomResource(INamedTypeSymbol type)
    {
        for (INamedTypeSymbol? current = type.BaseType; current is not null; current = current.BaseType)
        {
            if (IsCustomResource(current))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>Whether the resource has a status: it derives from the base with two parameters.</summary>
    private static bool HasStatus(INamedTypeSymbol type)
    {
        for (INamedTypeSymbol? current = type.BaseType; current is not null; current = current.BaseType)
        {
            if (IsCustomResource(current))
            {
                return current.Arity == 2;
            }
        }
        return true; // not a custom resource, which is reported as such
    }

    internal static bool IsCustomResource(INamedTypeSymbol type)
        => type.OriginalDefinition is { Name: "CustomResource", Arity: 1 or 2, ContainingNamespace: { Name: "Kubernetes", ContainingNamespace: { Name: "Evariops", ContainingNamespace.IsGlobalNamespace: true } } };

    private static void Generate(SourceProductionContext output, ResourceModel model)
    {
        foreach (DiagnosticInfo diagnostic in model.Diagnostics)
        {
            output.ReportDiagnostic(diagnostic.ToDiagnostic());
        }
        if (!model.CanGenerate)
        {
            return;
        }
        try
        {
            string hint = (model.Namespace is null ? "" : model.Namespace + ".") + model.Name + ".KubernetesResource.g.cs";
            output.AddSource(hint, SourceText.From(Emit(model), Encoding.UTF8));
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            output.ReportDiagnostic(Diagnostic.Create(Diagnostics.GeneratorFailure, Location.None, model.Name, e.GetType().Name + ": " + e.Message));
        }
    }

    internal static string Emit(ResourceModel model)
    {
        string scope = model.Scope == 1 ? "Cluster" : "Namespaced";
        string subresources = model.Subresources switch
        {
            0 => "global::Evariops.Kubernetes.ResourceSubresources.None",
            1 => "global::Evariops.Kubernetes.ResourceSubresources.Status",
            2 => "global::Evariops.Kubernetes.ResourceSubresources.Scale",
            _ => "global::Evariops.Kubernetes.ResourceSubresources.Status | global::Evariops.Kubernetes.ResourceSubresources.Scale",
        };
        string name = model.Name;
        var code = new StringBuilder();
        code.Append("// <auto-generated/>\n");
        code.Append("// Generated by Evariops.Kubernetes.Client from [KubernetesResource]: do not edit.\n");
        code.Append("#nullable enable\n\n");
        string indent = "";
        if (model.Namespace is not null)
        {
            code.Append("namespace ").Append(model.Namespace).Append("\n{\n");
            indent = "    ";
        }
        code.Append(indent).Append("partial class ").Append(name).Append(" : global::Evariops.Kubernetes.IKubernetesResource<").Append(name).Append(">\n");
        code.Append(indent).Append("{\n");
        code.Append(indent).Append("    /// <summary>The group, version, kind, plural, scope and subresources of ").Append(name).Append(".</summary>\n");
        code.Append(indent).Append("    public static global::Evariops.Kubernetes.ResourceDescriptor Descriptor { get; } = new(\"")
            .Append(model.Group).Append("\", \"").Append(model.Version).Append("\", \"").Append(model.Kind).Append("\", \"").Append(model.Plural)
            .Append("\", global::Evariops.Kubernetes.ResourceScope.").Append(scope).Append(", ").Append(subresources).Append(");\n\n");
        code.Append(indent).Append("    static bool global::Evariops.Formats.SimdJson.ISimdJsonSerializable<").Append(name)
            .Append(">.TryReadJson(ref global::Evariops.Formats.SimdJson.SimdJsonReader reader, out ").Append(name).Append("? value)\n");
        code.Append(indent).Append("        => ReadJson<").Append(name).Append(">(ref reader, out value);\n\n");
        code.Append(indent).Append("    static void global::Evariops.Formats.SimdJson.ISimdJsonSerializable<").Append(name)
            .Append(">.WriteJson(ref global::Evariops.Formats.SimdJson.SimdJsonWriter writer, ").Append(name).Append("? value)\n");
        code.Append(indent).Append("        => WriteJson(ref writer, value, Descriptor);\n");
        code.Append(indent).Append("}\n");
        if (model.Namespace is not null)
        {
            code.Append("}\n");
        }
        return code.ToString();
    }
}
