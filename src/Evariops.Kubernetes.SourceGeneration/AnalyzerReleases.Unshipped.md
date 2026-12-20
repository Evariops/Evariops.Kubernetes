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
EVKUBE199 | Evariops.Kubernetes.Schema | Error | The CRD generator failed
