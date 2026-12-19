; Unshipped analyzer release
; https://github.com/dotnet/roslyn-analyzers/blob/main/src/Microsoft.CodeAnalysis.Analyzers/ReleaseTrackingAnalyzers.Help.md

### New Rules

Rule ID | Category | Severity | Notes
--------|----------|----------|-------
EVKUBE001 | Evariops.Kubernetes | Error | A Kubernetes resource must be partial
EVKUBE002 | Evariops.Kubernetes | Error | A Kubernetes resource derives from CustomResource<TSpec, TStatus>
EVKUBE003 | Evariops.Kubernetes | Error | The class cannot be a Kubernetes resource
EVKUBE004 | Evariops.Kubernetes | Error | The resource's descriptor is invalid
EVKUBE005 | Evariops.Kubernetes | Error | A spec or status has no codec
EVKUBE999 | Evariops.Kubernetes | Error | The resource generator failed
