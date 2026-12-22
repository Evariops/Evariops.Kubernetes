using Evariops.Kubernetes.SourceGeneration.Operators;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Evariops.Kubernetes.SourceGeneration.Tests;

/// <summary>
/// The analyzers of an operator's code (PLAN L9): each rule flags what it is about, at the place marked <c>/*!*/</c> in
/// the source, and nothing else.
/// </summary>
public sealed class OperatorAnalyzerTests
{
    private const string Prelude = """
        using System;
        using System.Collections.Concurrent;
        using System.Collections.Generic;
        using System.Collections.Immutable;
        using System.Diagnostics;
        using System.IO;
        using System.Threading;
        using System.Threading.Tasks;
        using Evariops.Kubernetes;
        using Evariops.Kubernetes.Coordination;
        using Evariops.Kubernetes.Diagnostics;
        using Evariops.Kubernetes.Hosting;
        using Evariops.Kubernetes.Operators;
        using Shapes;

        namespace App;

        [KubernetesResource(Group = "a.example.com", Version = "v1", Plural = "widgets")]
        public sealed partial class Widget : CustomResource<Spec, Status>;

        public readonly record struct Observed(int Size, DateTimeOffset Now);

        public enum Move { Grow, Shrink, Hold }

        public enum Blocker { Settled, Waiting, Broken }

        public abstract class Step;

        public sealed class Create : Step;

        public sealed class Delete : Step;

        public abstract class Repair : Step;

        public sealed class Rebuild : Repair;

        """;

    private static string[] Marked(string id, string source)
    {
        var expected = new List<string>();
        string[] lines = source.Split('\n');
        for (int line = 0; line < lines.Length; line++)
        {
            for (int column = lines[line].IndexOf("/*!*/", StringComparison.Ordinal); column >= 0;
                column = lines[line].IndexOf("/*!*/", column + 1, StringComparison.Ordinal))
            {
                expected.Add($"{id} {line + 1}:{column + 6}");
            }
        }
        return [.. expected];
    }

    private static async Task Check(DiagnosticAnalyzer analyzer, string id, string body)
    {
        string source = Prelude + body;
        Assert.Equal(Marked(id, source), await GeneratorHarness.AnalyzeAsync(analyzer, source, GeneratorHarness.Codecs));
    }

    [Fact]
    public Task Decide_reaching_the_api_a_log_a_clock_or_its_own_state_is_flagged() => Check(new DecideAnalyzer(), "EVKUBE201", """
        public sealed class Sizer(KubernetesApi api, IKubernetesLog log, TimeProvider time) : Reconciler<string, Observed, Move, Blocker>("sizer")
        {
            private int _decisions;
            private readonly int _limit = 3;

            protected override ValueTask<Observed> ObserveAsync(string key, CancellationToken ct) => new(new Observed(api.Options.Server.Port, time.GetUtcNow()));

            protected override Verdict<Move, Blocker> Decide(in Observed observation)
            {
                _ = /*!*/api.Options;
                /*!*/log.Write(KubernetesLogLevel.Information, "c", "m", null);
                _ = /*!*/time.GetUtcNow();
                /*!*/_decisions++;
                _ = /*!*/File.Exists("/tmp/x");
                _ = /*!*/Guid.NewGuid();
                int size = observation.Size;
                size++;
                return size > _limit ? Verdict<Move, Blocker>.Act(Move.Shrink) : Pure(observation);
            }

            private static Verdict<Move, Blocker> Pure(Observed observation) => Verdict<Move, Blocker>.NoOp(Blocker.Settled);

            protected override ValueTask<ActionResult> ActAsync(string key, Move action, CancellationToken ct) => new(ActionResult.Applied);

            protected override bool IsSettled(Blocker blocker) => blocker == Blocker.Settled;
        }
        """);

    [Fact]
    public Task A_switch_with_a_default_must_name_each_action_and_blocker() => Check(new VerdictSwitchAnalyzer(), "EVKUBE202", """
        public sealed class Mover() : Reconciler<string, Observed, Move, Blocker>("mover")
        {
            protected override ValueTask<Observed> ObserveAsync(string key, CancellationToken ct) => default;

            protected override Verdict<Move, Blocker> Decide(in Observed observation) => Verdict<Move, Blocker>.NoOp(Blocker.Waiting);

            protected override ValueTask<ActionResult> ActAsync(string key, Move action, CancellationToken ct)
            {
                /*!*/switch (action)
                {
                    case Move.Grow:
                        break;
                    default:
                        throw new InvalidOperationException();
                }
                switch (action)
                {
                    case Move.Grow or Move.Shrink:
                    case Move.Hold:
                        break;
                    default:
                        throw new InvalidOperationException();
                }
                switch (action)
                {
                    case Move.Grow:
                        break;
                }
                return new(ActionResult.Applied);
            }

            protected override bool IsSettled(Blocker blocker) => blocker /*!*/switch
            {
                Blocker.Settled => true,
                _ => false,
            };

            private static bool Named(Blocker blocker) => blocker switch
            {
                Blocker.Settled => true,
                Blocker.Waiting or Blocker.Broken => false,
                _ => throw new ArgumentOutOfRangeException(nameof(blocker)),
            };

            private static int Unrelated(DayOfWeek day) => day switch
            {
                DayOfWeek.Monday => 1,
                _ => 0,
            };
        }

        public static class Steps
        {
            public static Verdict<Step, Blocker> Plan(int size) => Verdict<Step, Blocker>.Act(new Create());

            public static string Describe(Step step) => step /*!*/switch
            {
                Create => "create",
                Repair => "repair",
                _ => "other",
            };

            public static string All(Step step) => step switch
            {
                Create => "create",
                Delete => "delete",
                Rebuild => "rebuild",
                _ => throw new InvalidOperationException(),
            };
        }
        """);

    [Fact]
    public Task Reconciliation_code_reading_the_wall_clock_is_flagged() => Check(new WallClockAnalyzer(), "EVKUBE203", """
        public sealed class Clocked(TimeProvider time) : IEntityController<Widget>
        {
            public async ValueTask<ReconcileResult> ReconcileAsync(Widget entity, ReconcileContext context)
            {
                _ = /*!*/DateTime.UtcNow;
                _ = /*!*/DateTimeOffset.Now;
                _ = /*!*/Stopwatch.GetTimestamp();
                _ = Stopwatch.GetElapsedTime(1, 2);
                await /*!*/Task.Delay(10, context.CancellationToken);
                await Task.Delay(TimeSpan.FromSeconds(1), time, context.CancellationToken);
                using var deadline = /*!*/new CancellationTokenSource(TimeSpan.FromSeconds(5));
                using var injected = new CancellationTokenSource(TimeSpan.FromSeconds(5), time);
                Func<long> later = () => /*!*/Environment.TickCount64;
                _ = time.GetUtcNow();
                return ReconcileResult.Done;
            }
        }

        public static class Elsewhere
        {
            public static DateTime Now() => DateTime.UtcNow;
        }
        """);

    [Fact]
    public Task A_controller_keeping_a_mutable_collection_in_a_field_is_flagged() => Check(new ControllerStateAnalyzer(), "EVKUBE204", """
        public sealed class Stateful(IReadOnlyList<string> names) : IEntityController<Widget>, IEntityFinalizer<Widget>
        {
            private readonly Dictionary<string, int> /*!*/_attempts = new();
            private readonly List<string> /*!*/_seen = [];
            private readonly ConcurrentDictionary<string, int> _memory = new();
            private readonly ImmutableArray<string> _fixed = [];
            private readonly IReadOnlyList<string> _names = names;
            private readonly string[] _array = ["a"];
            private int _count;
            private static readonly HashSet<string> Known = [];

            public HashSet<string> /*!*/Pending { get; } = [];

            public IReadOnlyCollection<string> View => _seen;

            public string Identifier => "a.example.com/cleanup";

            public ValueTask<ReconcileResult> ReconcileAsync(Widget entity, ReconcileContext context) => new(ReconcileResult.Done);

            public ValueTask<ReconcileResult> FinalizeAsync(Widget entity, ReconcileContext context) => new(ReconcileResult.Done);
        }

        public sealed class NotAController
        {
            private readonly List<string> _free = [];
        }
        """);

    [Fact]
    public Task A_finalizer_identifier_that_is_not_a_constant_is_flagged() => Check(new FinalizerIdentifierAnalyzer(), "EVKUBE205", """
        public sealed class Constant : IEntityFinalizer<Widget>
        {
            public const string Name = "a.example.com/cleanup";

            public string Identifier => Name;

            public ValueTask<ReconcileResult> FinalizeAsync(Widget entity, ReconcileContext context) => new(ReconcileResult.Done);

            public async Task Use(KubernetesApi api, Widget widget, string version)
            {
                _ = Finalizers.Has(widget, Name);
                _ = Finalizers.Has(widget, Identifier);
                _ = Finalizers.Has(widget, "a.example.com/" + "cleanup");
                _ = Finalizers.Has(widget, /*!*/"a.example.com/cleanup-" + version);
                await Finalizers.EnsureAsync(api, widget, /*!*/$"a.example.com/{version}");
            }
        }

        public sealed class Computed(string group) : IEntityFinalizer<Widget>
        {
            public string Identifier => /*!*/group + "/cleanup";

            public ValueTask<ReconcileResult> FinalizeAsync(Widget entity, ReconcileContext context) => new(ReconcileResult.Done);
        }

        public sealed class FromBody : IEntityFinalizer<Widget>
        {
            private readonly string _name = "x";

            public string Identifier
            {
                get { return /*!*/_name; }
            }

            public ValueTask<ReconcileResult> FinalizeAsync(Widget entity, ReconcileContext context) => new(ReconcileResult.Done);
        }

        public sealed class SetLater(string name) : IEntityFinalizer<Widget>
        {
            public string Identifier { get; } = /*!*/name;

            public ValueTask<ReconcileResult> FinalizeAsync(Widget entity, ReconcileContext context) => new(ReconcileResult.Done);
        }

        public sealed class Assigned : IEntityFinalizer<Widget>
        {
            public Assigned(string name) => Identifier = name;

            public string /*!*/Identifier { get; }

            public ValueTask<ReconcileResult> FinalizeAsync(Widget entity, ReconcileContext context) => new(ReconcileResult.Done);
        }

        public sealed class Initialized : IEntityFinalizer<Widget>
        {
            public string Identifier { get; } = "a.example.com/cleanup";

            public ValueTask<ReconcileResult> FinalizeAsync(Widget entity, ReconcileContext context) => new(ReconcileResult.Done);
        }
        """);

    [Fact]
    public Task A_leader_service_that_never_beats_is_flagged() => Check(new LeaderHeartbeatAnalyzer(), "EVKUBE206", """
        public sealed class /*!*/Silent : ILeaderScopedService
        {
            public Task RunAsync(LeaderScope scope, CancellationToken leading) => Task.Delay(Timeout.Infinite, leading);
        }

        public sealed class Beating : ILeaderScopedService
        {
            public async Task RunAsync(LeaderScope scope, CancellationToken leading)
            {
                while (!leading.IsCancellationRequested)
                {
                    scope.Beat();
                    await Task.Delay(1000, leading);
                }
            }
        }

        public sealed class BeatsInALambda : ILeaderScopedService
        {
            public Task RunAsync(LeaderScope scope, CancellationToken leading) => Task.Run(() => scope.Beat(), leading);
        }

        public sealed class /*!*/Gated(ILeadership leadership) : LeaderGatedService("gated", leadership)
        {
            protected override Task RunLeadingAsync(LeaderScope scope, CancellationToken leading) => Task.CompletedTask;
        }

        public abstract class Base(ILeadership leadership) : LeaderGatedService("base", leadership)
        {
            protected void Tick(LeaderScope scope) => scope.Beat();
        }

        public sealed class Derived(ILeadership leadership) : Base(leadership)
        {
            protected override Task RunLeadingAsync(LeaderScope scope, CancellationToken leading)
            {
                Tick(scope);
                return Task.CompletedTask;
            }
        }
        """);
}
