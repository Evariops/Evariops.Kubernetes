# Analyzers

The packages bring Roslyn analyzers with them: the client's rules come with `Evariops.Kubernetes.Client` (and so with
every package above it), the operator's with `Evariops.Kubernetes`. They flag risks seen in the operators this library
replaces; none imposes a naming or domain convention (see [boundary](boundary.md), F8). They are warnings: raise them to
errors with `dotnet_diagnostic.EVKUBE0xx.severity = error` in `.editorconfig`, or lower one where a project means it, with
the reason next to it.

## The client's use (`Evariops.Kubernetes.Usage`)

| Rule | Flags | Why | The way out |
|---|---|---|---|
| EVKUBE020 | `ReplaceAsync` / `ReplaceOrCreateAsync` of a custom resource | A PUT sends every field this model knows and erases those it does not: a newer version's, another writer's. | Patch or apply what you own (`OptimisticUpdateAsync` keeps what the model does not know, in the items of a list too); `[ObjectOwner(typeof(T))]` on the one type that owns the whole object. |
| EVKUBE021 | An assignment to a `[FactOwner(typeof(W))]` member, or to a member of a `[StatusSection(typeof(W))]` type, outside `W` | One fact, one writer: two writers take turns overwriting it. | Write it in `W` (its nested types and lambdas count), or move the fact. |
| EVKUBE022 | `ReplaceStatusAsync` of a custom resource | A PUT of the status erases every field another writer set. | `StatusWriter`, `ApplyStatusAsync`, `OptimisticUpdateStatusAsync`; or `[FullStatusOwner(typeof(T))]` on the one type that owns the whole status. |
| EVKUBE023 | A catch of `OperationCanceledException`, or of every exception around an await given a token, with no filter, after which the work goes on (a `continue`, or more statements) | A stop that was asked for goes on as if nothing happened: a shutdown that hangs, a loop that spins. | Rethrow, return, or filter: `when (!cancellationToken.IsCancellationRequested)`, `when (e is not OperationCanceledException)`. |
| EVKUBE024 | A `JsonPatchBuilder` path or `KubernetesPatch.FromJson` JSON built from an interpolation, a concatenation or `string.Format` | A key holding `/` or `~` moves the pointer elsewhere; a value holding `"` rewrites the document. | `JsonPointer.Of(...)` (it escapes each segment), `JsonPointer.Label`/`Annotation`, `JsonPatchBuilder`, `MergePatch.Diff`. |

```csharp
public sealed class PlacementStatus
{
    [FactOwner(typeof(Placer))] public string? Node { get; set; }       // only Placer writes it
}

[StatusSection(typeof(Prober))]
public sealed class HealthSection { public bool? Alive { get; set; } } // only Prober writes any of it

[FullStatusOwner(typeof(Gizmo))]
public sealed class GizmoStatusStore(KubernetesApi api) { /* the one place that replaces Gizmo's whole status */ }
```

## An operator's code (`Evariops.Kubernetes.Operators`)

| Rule | Flags | Why | The way out |
|---|---|---|---|
| EVKUBE201 | In an override of `Reconciler.Decide`: a read of the API, a log, a `TimeProvider`, a service provider, the environment, a file; a write to the reconciler's own state | A decision comes from its observation alone, so that it is tested alone and replayed the same. | Read it in `ObserveAsync` and carry it in the observation; delegate to a static function. |
| EVKUBE202 | A `switch` with a default over a reconciler's `TAction` or `TBlocker` (an enum, or an abstract class and its subclasses) that does not name each member | The default decides a new member without anyone deciding it. | Name each one; keep the default for what cannot happen. A `switch` statement with no default is a filter, and not checked. |
| EVKUBE203 | In a controller, a finalizer or a reconciler: `DateTime.Now`/`UtcNow`, `Stopwatch`, `Environment.TickCount`, `Task.Delay` or a timer without a `TimeProvider` | A test's manual clock does not move them: the test waits for real, or never sees the requeue. | The `TimeProvider` the runtime is given. |
| EVKUBE204 | A mutable collection (not concurrent, immutable, frozen or read-only) in a field or auto-property of a controller, a finalizer or a reconciler | The library resolves a controller once and passes of different resources run at once; registered scoped instead, it is emptied at each pass (Garnet's O-18). | Locals for a pass, the status for a resource, a thread-safe store keyed by resource that forgets deleted ones. |
| EVKUBE205 | A finalizer identifier that is not a constant: given to `Finalizers`, or returned by `IEntityFinalizer.Identifier` | A resource keeps the identifier it was given; one computed at run time can change, and resources wait for a finalizer nobody removes. | A constant; former identifiers in `LegacyIdentifiers`. |
| EVKUBE206 | A `LeaderGatedService` or `ILeaderScopedService` whose type never calls `LeaderScope.Beat` | Its heartbeat probe cannot tell a loop that works from one that hangs. | Beat at each round of its work. A beat in a helper of another type is not seen: suppress with the reason. |

## Limits

- The analyzers see the code of the compilation. EVKUBE201 does not follow calls out of `Decide`, and EVKUBE206 does not
  follow the scope into another type: both are shallow on purpose.
- EVKUBE023 does not flag an empty catch at the very end of a method: ending the method is how a loop honours its stop,
  though a caller that then continues as if the work were done is beyond what it sees.
- Tests often play another writer on purpose: the library's own tests keep EVKUBE020 and EVKUBE022 as suggestions
  (`tests/.editorconfig`).

## The resources and their schemas (`Evariops.Kubernetes`, `Evariops.Kubernetes.Schema`)

The generators say what they cannot write (an error: nothing is generated) and what they write with less than the model
says (a warning).

| Rule | Severity | Flags | The way out |
|---|---|---|---|
| EVKUBE001 to 005 | Error | A `[KubernetesResource]` class that is not partial, does not derive from `CustomResource<…>`, has a shape or a descriptor that cannot be one, or a spec or status without a codec | The message says which |
| EVKUBE101 | Warning | A CRD without descriptions: the compiler does not read the comments | `<GenerateDocumentationFile>true</GenerateDocumentationFile>` |
| EVKUBE102 | Warning | A spec or a status from another assembly: its descriptions, defaults and required members are not seen | Declare it in the assembly of the resource |
| EVKUBE103, 104 | Error | A member without a JSON shape; a validation attribute on a member it does not apply to | The message says why |
| EVKUBE105 | Warning | A recursive or too deep type, kept without validation | `[PreserveUnknownFields]` says it is meant |
| EVKUBE106, 107 | Error | Versions of a CRD that disagree; a naming policy the generator does not apply | The message says which |
| EVKUBE108 | Warning | An enum written as a number: a manifest cannot name its values, and reordering them changes what is stored | `[JsonConverter(typeof(JsonStringEnumConverter<T>))]` |
| EVKUBE109 | Warning | A nullable member written as `null` when it has no value: the API server refuses the object | `[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]`; `JsonIgnoreCondition.Never` when a null means something, which makes the member `nullable` in the schema |
| EVKUBE110 | Error | A `scale` subresource that reads a member the schema does not have, or not as a number: `/scale` would fail on every object | `[ScalePaths]` names its members |
