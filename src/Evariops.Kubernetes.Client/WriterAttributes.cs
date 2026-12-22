namespace Evariops.Kubernetes;

/// <summary>
/// Declares the one type that replaces the whole object of a custom resource (<c>ReplaceAsync</c>): the analyzer
/// EVKUBE020 accepts the replace there. A replace sends every field this model knows and erases those it does not, a
/// newer version's or another writer's; elsewhere, patch or apply what you own.
/// </summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct | AttributeTargets.Method, AllowMultiple = true, Inherited = false)]
public sealed class ObjectOwnerAttribute(Type resource) : Attribute
{
    /// <summary>The custom resource whose whole object the type writes.</summary>
    public Type Resource { get; } = resource;
}

/// <summary>
/// Declares the one type that replaces the whole status of a custom resource (<c>ReplaceStatusAsync</c>): the analyzer
/// EVKUBE022 accepts the replace there. A replace of the status erases every field another writer set.
/// </summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct | AttributeTargets.Method, AllowMultiple = true, Inherited = false)]
public sealed class FullStatusOwnerAttribute(Type resource) : Attribute
{
    /// <summary>The custom resource whose whole status the type writes.</summary>
    public Type Resource { get; } = resource;
}

/// <summary>
/// One fact, one writer: the member is assigned only inside <see cref="Writer"/> (its nested types and lambdas included),
/// which the analyzer EVKUBE021 checks. Two writers of a fact take turns overwriting it.
/// </summary>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Field, Inherited = false)]
public sealed class FactOwnerAttribute(Type writer) : Attribute
{
    /// <summary>The type that writes the fact.</summary>
    public Type Writer { get; } = writer;
}

/// <summary>
/// One section of a status, one writer: every member of the type is assigned only inside <see cref="Writer"/>, which the
/// analyzer EVKUBE021 checks; <see cref="FactOwnerAttribute"/> for a single member.
/// </summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct, Inherited = false)]
public sealed class StatusSectionAttribute(Type writer) : Attribute
{
    /// <summary>The type that writes the section.</summary>
    public Type Writer { get; } = writer;
}
