using System.Text;
using Evariops.Kubernetes;
using Evariops.Kubernetes.Admission;
using Evariops.Kubernetes.Models;
using Evariops.Kubernetes.Operators;

namespace AotOperator;

/// <summary>Writes each greeting to a ConfigMap it owns, then its status.</summary>
public sealed class GreetingController(KubernetesApi api) : IEntityController<Greeting>
{
    /// <summary>The field manager of every write.</summary>
    public const string FieldManager = "greetings-operator";

    private readonly StatusWriter<Greeting> _status = new(api, new StatusWriterOptions { FieldManager = FieldManager });

    /// <inheritdoc/>
    public async ValueTask<ReconcileResult> ReconcileAsync(Greeting entity, ReconcileContext context)
    {
        GreetingSpec spec = entity.Spec ?? throw new InvalidOperationException("A greeting without its spec.");
        var text = new StringBuilder(spec.Message);
        for (int i = 1; i < (spec.Times ?? 1); i++)
        {
            text.Append(' ').Append(spec.Message);
        }
        var map = new V1ConfigMap
        {
            Metadata = new V1ObjectMeta
            {
                Name = entity.Metadata!.Name,
                Namespace = entity.Metadata.Namespace,
                OwnerReferences = [OwnerReferences.ControllerReferenceTo(entity)],
            },
            Data = new Dictionary<string, string> { ["greeting"] = text.ToString() },
        };
        // Only the leader writes: a follower that thinks it leads is stopped here.
        context.EnsureLeader();
        await context.Api.ApplyAsync(map, FieldManager, force: true, cancellationToken: context.CancellationToken);

        var written = new Greeting
        {
            Metadata = entity.Metadata,
            Spec = entity.Spec,
            Status = new GreetingStatus { Phase = "Written", ObservedGeneration = entity.Metadata.Generation },
        };
        StatusWriteResult<Greeting> write = await _status.WriteAsync(entity, written, context.CancellationToken);
        // Another wrote the status meanwhile: a change of the status alone wakes no pass, so this one asks for the next.
        return write.Outcome == StatusWrite.Conflict ? ReconcileResult.Success(TimeSpan.FromSeconds(1)) : ReconcileResult.Done;
    }

    /// <summary>The validating webhook: a greeting does not shout.</summary>
    public static AdmissionValidator<Greeting> Validate => static (request, _) =>
        new(request.Object?.Spec?.Message is { } message && message.Contains('!', StringComparison.Ordinal)
            ? AdmissionVerdict.Deny("a greeting does not shout: no '!'", 422)
            : AdmissionVerdict.Allow());

    /// <summary>The mutating webhook: a greeting said once unless told otherwise.</summary>
    public static AdmissionMutator<Greeting> Default => static (_, greeting, _) =>
    {
        if (greeting.Spec is { } spec)
        {
            spec.Times ??= 1;
        }
        return new(AdmissionVerdict.Allow());
    };
}
