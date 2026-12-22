using System.Text;
using Evariops.Formats.SimdJson;

namespace Evariops.Kubernetes.Manifests;

/// <summary>
/// The drift between the manifests kept in a repository and those the code generates (PLAN L6, MS-6, GA-13): the code is
/// the source of truth, the versioned files follow it. A test of the application calls it; a variable of the
/// application's choosing (PLAN F2) turns on <c>accept</c>, which writes the generated files instead.
/// </summary>
public static class ManifestDrift
{
    /// <summary>Compares each generated file with the file of the same name in <paramref name="directory"/>, by meaning.</summary>
    /// <param name="directory">The versioned manifests.</param>
    /// <param name="generated">The generated files: relative path, YAML (several documents allowed).</param>
    /// <param name="accept">Writes the generated files over the versioned ones, and reports nothing.</param>
    /// <param name="options">What the comparison leaves out.</param>
    /// <returns>The differences, each path prefixed with the file and the document: <c>crds/a.yaml: CustomResourceDefinition/a: spec…</c>.</returns>
    public static IReadOnlyList<ManifestDifference> Compare(string directory, IReadOnlyDictionary<string, string> generated, bool accept = false,
        ManifestComparisonOptions? options = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(directory);
        ArgumentNullException.ThrowIfNull(generated);
        var differences = new List<ManifestDifference>();
        foreach (KeyValuePair<string, string> file in generated)
        {
            string path = Path.Combine(directory, file.Key);
            if (accept)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, file.Value, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
                continue;
            }
            if (!File.Exists(path))
            {
                differences.Add(new ManifestDifference(file.Key, null, "generated", "the file is not versioned"));
                continue;
            }
            CompareFile(file.Key, File.ReadAllText(path), file.Value, options, differences);
        }
        return differences;
    }

    /// <summary>The differences between two YAML streams, document by document, matched by kind, name and namespace.</summary>
    /// <param name="name">The name the paths start with.</param>
    /// <param name="versioned">The reference stream.</param>
    /// <param name="generated">The other.</param>
    /// <param name="options">What the comparison leaves out.</param>
    /// <returns>The differences.</returns>
    public static IReadOnlyList<ManifestDifference> CompareYaml(string name, string versioned, string generated, ManifestComparisonOptions? options = null)
    {
        var differences = new List<ManifestDifference>();
        CompareFile(name, versioned, generated, options, differences);
        return differences;
    }

    private static void CompareFile(string name, string versioned, string generated, ManifestComparisonOptions? options, List<ManifestDifference> differences)
    {
        Dictionary<string, byte[]> mine = Documents(versioned);
        Dictionary<string, byte[]> theirs = Documents(generated);
        foreach (KeyValuePair<string, byte[]> document in mine)
        {
            if (!theirs.TryGetValue(document.Key, out byte[]? other))
            {
                differences.Add(new ManifestDifference($"{name}: {document.Key}", "versioned", null, "the code no longer generates it"));
                continue;
            }
            foreach (ManifestDifference difference in CrdComparison.CompareJson(document.Value, other, options))
            {
                differences.Add(difference with { Path = $"{name}: {document.Key}: {difference.Path}" });
            }
        }
        foreach (string key in theirs.Keys)
        {
            if (!mine.ContainsKey(key))
            {
                differences.Add(new ManifestDifference($"{name}: {key}", null, "generated", "the document is not versioned"));
            }
        }
    }

    /// <summary>The documents of a stream by their identity: kind/namespace/name.</summary>
    private static Dictionary<string, byte[]> Documents(string yaml)
    {
        var documents = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        var parser = new SimdJsonParser();
        int index = 0;
        foreach (byte[] json in YamlManifests.ToJson(yaml))
        {
            SimdJsonElement root = parser.Parse(json);
            string kind = String(root, "kind") ?? "document";
            string? ns = null;
            string? name = null;
            if (root.ValueKind == SimdJsonValueKind.Object && root.TryGetProperty("metadata"u8, out SimdJsonElement metadata))
            {
                ns = String(metadata, "namespace");
                name = String(metadata, "name");
            }
            string key = $"{kind}/{(ns is null ? "" : ns + "/")}{name ?? index.ToString(System.Globalization.CultureInfo.InvariantCulture)}";
            documents[key] = json;
            index++;
        }
        return documents;
    }

    private static string? String(SimdJsonElement value, string name)
        => value.ValueKind == SimdJsonValueKind.Object && value.TryGetProperty(name, out SimdJsonElement member) && member.ValueKind == SimdJsonValueKind.String
            ? member.GetString()
            : null;
}
