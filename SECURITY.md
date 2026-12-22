# Security policy

## Reporting a vulnerability

Report it privately: open the repository's **Security** tab and choose **Report a vulnerability**. This creates an advisory that only you and the maintainers can see. Please do not open a public issue, which cannot be taken back.

Say which package and version, what the API server or the caller sends, and what happens. Leave out what belongs to your cluster: tokens, certificates, the content of a Secret.

## What counts as a vulnerability

The library holds a pod's credentials, and answers the API server on webhooks and probes. Any of these is a bug, and is treated as one:

- a token, a client key or the value of a Secret written to a log, an exception, an Event, a metric or a trace;
- a request sent to a server whose certificate the configuration does not vouch for, or credentials sent before it is checked;
- an endpoint that answers what it should refuse: an admission review whose handler fails and that is allowed, a drain that another host than the pod's own asks for, a leader-only request on a pod that no longer leads;
- a certificate signed for a name or a usage the signer was not told to accept;
- a name, a label or a patch built from an object's content that reaches another object or another path than the one meant;
- an answer of the API server, a manifest or a kubeconfig, whatever it holds, that ends in a hang, a stack overflow, or memory beyond the documented limits;
- two leaders whose terms both pass for current, within the clock drift `LeaderElectorOptions` documents.

## What the library asks of your cluster

Nothing by itself: it creates no role, no namespace and no CRD that the application did not ask for. The rights an operator needs are generated from its code as RBAC manifests, to be reviewed and applied by whoever runs the cluster ([docs/boundary.md](docs/boundary.md)).

## Checking a package

Each release attests the run and the commit that built its packages, with their bill of materials (SPDX):

```sh
gh attestation verify Evariops.Kubernetes.0.1.0.nupkg --repo Evariops/Evariops.Kubernetes
```

Use the package from GitHub Packages, or the `attested-packages` artifact of the release run, kept 90 days: nuget.org adds its own signature to a package, which changes its digest.

## Supported versions

The last release receives the fixes.
