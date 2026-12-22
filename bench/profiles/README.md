# Profiling scenarios

The scenarios of the profiling phase (PLAN LP), each a verb of this program, run under
[evprof](https://github.com/Evariops/profile-line) in Native AOT on .NET 11 (a .NET 10 AOT binary carries no file or
line). They run against handlers in the process that answer with bytes rendered once: a profile shows the library, not
a fake server. The last, `operator`, runs samples/AotOperator against a real API server. Their results are in
[docs/performance.md](../../docs/performance.md).

| Scenario | Operations | One operation |
|---|--:|---|
| `watch-storm` | 200,000 | A MODIFIED event of one of 10,000 pods in rotation, read, cached, indexed, given to a subscriber |
| `idle-passes` | 2,000,000 | A pass of an Observe → Decide → Act reconciler that does nothing and asks to come back at once, four workers |
| `status-unchanged` | 500,000 | A status write whose status did not change |
| `status-changed` | 200,000 | A status write whose status changed: a merge patch |
| `lease-renewals` | 200,000 | A renewal of a lease on a resource |
| `paged-list` | 30 | A whole list of 10,000 pods, in pages bounded in bytes |
| `events-deduplicated` | 1,000,000 | An Event aggregated in its window |
| `events-distinct` | 100,000 | A new Event (the writer writes what its rate allows and drops the least, Normal first) |
| `operator` | 2 × 1,000 | samples/AotOperator against a real API server (`operator.sh`): a reconcile of a greeting, in two windows, `create` (500 greetings) and `update` (each changed); a window's passes include those queued again by the operator's own ConfigMap writes |

```sh
tools/evprof/pack-local.sh                                     # evprof, from a checkout of profile-line beside this one
dotnet evprof run bench/profiles --aot -f net11.0 -- watch-storm 200000
dotnet evprof top --by bytes                                   # then summary, tree, method, callers, source
bench/profiles/check.sh                                        # every scenario against its reference (the nightly run)
bench/profiles/check.sh record watch-storm                     # a new reference, after a change that is meant
bench/profiles/operator.sh 500                                 # the operator alone: a throwaway API server, three windows
```

`operator.sh` starts an API server with `tools/apiserver` (downloaded once, about 180 MB), runs samples/AotOperator under
evprof with `KUBECONFIG` naming that server only, and drives it with this program's `greetings` verb, which refuses
any server that is not local. Its pace is the client's default rate limit, so a run takes about three minutes.

`reference/` holds each scenario's trace, without its allocation sites and CPU stacks (a run of its own gives them).
`check.sh` fails when a scenario's bytes grow by more than 10 %, or its CPU doubles: bytes are exact and the same from one
machine to the next; CPU is not.
