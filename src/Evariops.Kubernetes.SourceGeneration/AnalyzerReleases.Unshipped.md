; Unshipped analyzer release
; https://github.com/dotnet/roslyn-analyzers/blob/main/src/Microsoft.CodeAnalysis.Analyzers/ReleaseTrackingAnalyzers.Help.md

### New Rules

Rule ID | Category | Severity | Notes
--------|----------|----------|-------
EVKUBE101 | Evariops.Kubernetes.Schema | Warning | The CRD has no descriptions
EVKUBE102 | Evariops.Kubernetes.Schema | Warning | A spec or status comes from another assembly
EVKUBE103 | Evariops.Kubernetes.Schema | Error | A member has no schema
EVKUBE104 | Evariops.Kubernetes.Schema | Error | A validation attribute does not apply to the member
EVKUBE105 | Evariops.Kubernetes.Schema | Warning | A type is kept without a schema
EVKUBE106 | Evariops.Kubernetes.Schema | Error | The versions of a CRD disagree
EVKUBE107 | Evariops.Kubernetes.Schema | Error | The naming policy is not supported
EVKUBE108 | Evariops.Kubernetes.Schema | Warning | An enum is written as a number
EVKUBE109 | Evariops.Kubernetes.Schema | Warning | A member without a value is written as null
EVKUBE110 | Evariops.Kubernetes.Schema | Error | The scale subresource reads a member that is not there
EVKUBE199 | Evariops.Kubernetes.Schema | Error | The CRD generator failed
EVKUBE201 | Evariops.Kubernetes.Operators | Warning | Decide is not a function of its observation
EVKUBE202 | Evariops.Kubernetes.Operators | Warning | A switch on an action or a blocker does not name each one
EVKUBE203 | Evariops.Kubernetes.Operators | Warning | Reconciliation code reads the wall clock
EVKUBE204 | Evariops.Kubernetes.Operators | Warning | A controller keeps a collection in a field
EVKUBE205 | Evariops.Kubernetes.Operators | Warning | A finalizer identifier is not a constant
EVKUBE206 | Evariops.Kubernetes.Operators | Warning | A leader service never beats
