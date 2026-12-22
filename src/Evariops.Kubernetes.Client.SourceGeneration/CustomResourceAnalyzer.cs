using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Evariops.Kubernetes.SourceGeneration;

/// <summary>
/// Names the spec or status of a custom resource that has no codec. The compiler would only say that the type does
/// not satisfy a constraint; this says what to write (PLAN L1.4).
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class CustomResourceAnalyzer : DiagnosticAnalyzer
{
    /// <inheritdoc/>
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } = [Diagnostics.NoCodec];

    /// <inheritdoc/>
    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterSymbolAction(Analyze, SymbolKind.NamedType);
    }

    private static void Analyze(SymbolAnalysisContext context)
    {
        var type = (INamedTypeSymbol)context.Symbol;
        // The base with a status derives from the one without: it is no resource of its own.
        if (type.BaseType is not { } baseType || !KubernetesResourceGenerator.IsCustomResource(baseType) || KubernetesResourceGenerator.IsCustomResource(type))
        {
            return;
        }
        Location location = type.Locations.Length > 0 ? type.Locations[0] : Location.None;
        Check(context, baseType.TypeArguments[0], "spec", type, location);
        if (baseType.Arity == 2)
        {
            Check(context, baseType.TypeArguments[1], "status", type, location);
        }
    }

    private static void Check(SymbolAnalysisContext context, ITypeSymbol argument, string role, INamedTypeSymbol resource, Location location)
    {
        if (argument is not INamedTypeSymbol named || named.TypeKind == TypeKind.Error)
        {
            return;
        }
        foreach (AttributeData attribute in named.GetAttributes())
        {
            if (attribute.AttributeClass?.ToDisplayString() == "Evariops.Formats.SimdJson.SimdJsonSerializableAttribute")
            {
                return;
            }
        }
        foreach (INamedTypeSymbol implemented in named.AllInterfaces)
        {
            if (implemented.OriginalDefinition.ToDisplayString() == "Evariops.Formats.SimdJson.ISimdJsonSerializable<TSelf>"
                && SymbolEqualityComparer.Default.Equals(implemented.TypeArguments[0], named))
            {
                return;
            }
        }
        context.ReportDiagnostic(Diagnostic.Create(Diagnostics.NoCodec, location,
            named.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat), role, resource.Name));
    }
}
