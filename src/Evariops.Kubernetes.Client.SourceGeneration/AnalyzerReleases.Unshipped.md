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
EVKUBE020 | Evariops.Kubernetes.Usage | Warning | A custom resource's whole object is replaced outside its owner
EVKUBE021 | Evariops.Kubernetes.Usage | Warning | A fact is written outside its writer
EVKUBE022 | Evariops.Kubernetes.Usage | Warning | A custom resource's whole status is replaced outside its owner
EVKUBE023 | Evariops.Kubernetes.Usage | Warning | A cancellation is swallowed
EVKUBE024 | Evariops.Kubernetes.Usage | Warning | A JSON pointer or a patch is built from strings
EVKUBE999 | Evariops.Kubernetes | Error | The resource generator failed
