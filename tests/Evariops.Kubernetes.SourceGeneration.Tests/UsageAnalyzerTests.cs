using Microsoft.CodeAnalysis.Diagnostics;

namespace Evariops.Kubernetes.SourceGeneration.Tests;

/// <summary>
/// The analyzers of the client's use (PLAN L9): each rule flags what it is about, at the place marked <c>/*!*/</c> in the
/// source, and nothing else: the way to say a write is meant, and the safe forms, pass.
/// </summary>
public sealed class UsageAnalyzerTests
{
    private const string Resources = """
        using System;
        using System.Threading;
        using System.Threading.Tasks;
        using Evariops.Kubernetes;
        using Evariops.Kubernetes.Models;
        using Shapes;

        namespace App;

        [KubernetesResource(Group = "a.example.com", Version = "v1", Plural = "widgets")]
        public sealed partial class Widget : CustomResource<Spec, Status>;

        """;

    // Every place marked /*!*/, as "ID line:column" of what follows the mark.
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
        string source = Resources + body;
        Assert.Equal(Marked(id, source), await GeneratorHarness.AnalyzeAsync(analyzer, source, GeneratorHarness.Codecs));
    }

    [Fact]
    public Task A_whole_object_replace_of_a_custom_resource_is_flagged_outside_its_declared_owner() => Check(new WriteOwnershipAnalyzer(), "EVKUBE020", """
        public sealed class Anyone(KubernetesApi api)
        {
            public async Task Write(Widget widget, V1ConfigMap map)
            {
                await /*!*/api.ReplaceAsync(widget);
                await /*!*/api.ReplaceOrCreateAsync(widget);
                await api.ReplaceAsync(map);
                await api.ApplyAsync(widget, "app");
            }
        }

        [ObjectOwner(typeof(Widget))]
        public sealed class WidgetStore(KubernetesApi api)
        {
            public async Task Save(Widget widget) => await api.ReplaceAsync(widget);

            private sealed class Nested(KubernetesApi api)
            {
                public async Task Save(Widget widget) => await api.ReplaceAsync(widget);
            }
        }

        [ObjectOwner(typeof(V1ConfigMap))]
        public sealed class OtherStore(KubernetesApi api)
        {
            [ObjectOwner(typeof(Widget))]
            public async Task Owned(Widget widget) => await api.ReplaceAsync(widget);

            public async Task NotOwned(Widget widget) => await /*!*/api.ReplaceAsync(widget);
        }
        """);

    [Fact]
    public Task A_whole_status_replace_is_flagged_outside_its_declared_owner_and_apply_is_not() => Check(new WriteOwnershipAnalyzer(), "EVKUBE022", """
        public sealed class Anyone(KubernetesApi api)
        {
            public async Task Write(Widget widget)
            {
                await /*!*/api.ReplaceStatusAsync(widget);
                await api.ApplyStatusAsync(widget, "app");
            }
        }

        [FullStatusOwner(typeof(Widget))]
        public sealed class StatusOwner(KubernetesApi api)
        {
            public async Task Write(Widget widget) => await api.ReplaceStatusAsync(widget);
        }
        """);

    [Fact]
    public Task A_fact_or_a_section_is_flagged_when_written_outside_its_writer() => Check(new WriteOwnershipAnalyzer(), "EVKUBE021", """
        public sealed class Placement
        {
            [FactOwner(typeof(Placer))]
            public string? Node { get; set; }

            [FactOwner(typeof(Placer))]
            public int Moves { get; set; }

            public string? Free { get; set; }

            public Placement() => Node = "none";
        }

        [StatusSection(typeof(Prober))]
        public sealed class Health
        {
            public bool Alive { get; set; }
        }

        public sealed class Placer
        {
            public void Place(Placement placement)
            {
                placement.Node = "node-1";
                placement.Moves += 1;
                Action later = () => placement.Node = "node-2";
                _ = new Placement { Node = "node-3" };
            }
        }

        public sealed class Prober
        {
            public Health Probe() => new() { Alive = true };
        }

        public sealed class Intruder
        {
            public void Meddle(Placement placement, Health health)
            {
                /*!*/placement.Node = "elsewhere";
                /*!*/placement.Moves += 1;
                placement.Free = "anyone";
                _ = new Placement { /*!*/Node = "here" };
                /*!*/health.Alive = false;
            }
        }
        """);

    [Fact]
    public Task A_cancellation_caught_without_a_filter_or_a_rethrow_is_flagged() => Check(new CancellationAnalyzer(), "EVKUBE023", """
        public sealed class Loops
        {
            public async Task Swallows(CancellationToken ct)
            {
                while (true)
                {
                    try { await Task.Delay(1, ct); } /*!*/catch (OperationCanceledException) { }
                    try { await Task.Delay(1, ct); } /*!*/catch (TaskCanceledException) { }
                    try { await Task.Delay(1, ct); } /*!*/catch (Exception) { }
                    try { await Task.Delay(1, ct); } /*!*/catch { }
                    try { await Task.Delay(1, ct); } /*!*/catch (Exception) { Action a = () => throw new InvalidOperationException(); }
                    try { await Task.Delay(1, ct); } /*!*/catch (OperationCanceledException) { continue; }
                }
            }

            public async Task GoesOnAfter(CancellationToken ct)
            {
                try { await Task.Delay(1, ct); } /*!*/catch (OperationCanceledException) { }
                Console.WriteLine("as if nothing happened");
            }

            public async Task Ends(CancellationToken ct)
            {
                while (true)
                {
                    try { await Task.Delay(1, ct); } catch (OperationCanceledException) { return; }
                    try { await Task.Delay(1, ct); } catch (OperationCanceledException) { break; }
                    try { await Task.Delay(1, ct); } catch (OperationCanceledException) { throw; }
                }
            }

            public async Task EndsWithTheMethod(CancellationToken ct)
            {
                try { await Task.Delay(1, ct); } catch (OperationCanceledException) { }
            }

            public async Task Decides(CancellationToken ct)
            {
                try { await Task.Delay(1, ct); } catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
                try { await Task.Delay(1, ct); } catch (OperationCanceledException) { throw; }
                try { await Task.Delay(1, ct); } catch (Exception e) when (e is not OperationCanceledException) { }
                try { await Task.Delay(1, ct); } catch (Exception) { ct.ThrowIfCancellationRequested(); }
                try { await Task.Delay(1, ct); } catch (OperationCanceledException) { throw; } catch (Exception) { }
                try { await Task.Delay(1, ct); } catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; } catch (Exception) { }
                try { await Task.Delay(1, ct); } catch (TaskCanceledException) { throw; } /*!*/catch (Exception) { }
                try { await Task.Delay(1, ct); } /*!*/catch (OperationCanceledException) { } catch (Exception) { }
                try { await Task.Delay(1); } catch (Exception) { }
                try { Thread.Sleep(1); ct.ThrowIfCancellationRequested(); } catch (InvalidOperationException) { }
            }
        }
        """);

    [Fact]
    public Task A_pointer_or_a_patch_built_from_strings_is_flagged() => Check(new PatchConstructionAnalyzer(), "EVKUBE024", """"
        public sealed class Patches
        {
            private const string Prefix = "/metadata/labels/";

            public void Build(string key, string value)
            {
                using var builder = new JsonPatchBuilder();
                builder.Remove(/*!*/$"/metadata/labels/{key}");
                builder.Add(/*!*/"/metadata/annotations/" + key, value);
                builder.Test(/*!*/string.Format("/spec/{0}", key), value);
                builder.Remove(JsonPointer.Label(key));
                builder.Remove(JsonPointer.Of("metadata", "labels", $"{key}-x"));
                builder.Remove(Prefix + "app");
                builder.Remove("/spec/size");
                _ = KubernetesPatch.FromJson(PatchType.Merge, /*!*/$$$"""{"spec":{"owner":"{{{value}}}"}}""");
                _ = KubernetesPatch.FromJson(PatchType.Merge, "{\"spec\":{\"size\":1}}");
            }
        }
        """");
}
