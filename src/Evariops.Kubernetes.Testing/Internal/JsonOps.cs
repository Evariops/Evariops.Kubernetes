using System.Text.Json.Nodes;

namespace Evariops.Kubernetes.Testing.Internal;

/// <summary>The patch algorithms of the fake API server, on System.Text.Json's DOM.</summary>
internal static class JsonOps
{
    /// <summary>Removes the members whose value is null, at any depth.</summary>
    public static void RemoveNulls(JsonNode? node)
    {
        if (node is JsonObject members)
        {
            foreach (KeyValuePair<string, JsonNode?> member in (KeyValuePair<string, JsonNode?>[])[.. members])
            {
                if (member.Value is null)
                {
                    members.Remove(member.Key);
                }
                else
                {
                    RemoveNulls(member.Value);
                }
            }
        }
        else if (node is JsonArray items)
        {
            foreach (JsonNode? item in items)
            {
                RemoveNulls(item);
            }
        }
    }

    /// <summary>Applies a JSON merge patch (RFC 7386): <c>null</c> removes a member, objects merge, the rest replaces.</summary>
    public static JsonNode? MergePatch(JsonNode? target, JsonNode? patch)
    {
        if (patch is not JsonObject patchObject)
        {
            return patch?.DeepClone();
        }
        JsonObject result = target as JsonObject is { } existing ? existing : new JsonObject();
        foreach (KeyValuePair<string, JsonNode?> member in patchObject)
        {
            if (member.Value is null)
            {
                result.Remove(member.Key);
            }
            else
            {
                JsonNode? current = result[member.Key];
                result.Remove(member.Key);
                result[member.Key] = MergePatch(current?.DeepClone(), member.Value);
            }
        }
        return result;
    }

    /// <summary>Applies a JSON patch (RFC 6902). Throws <see cref="JsonPatchException"/> as the API server's library does.</summary>
    public static JsonNode ApplyJsonPatch(JsonNode document, JsonArray operations)
    {
        JsonNode root = document.DeepClone();
        foreach (JsonNode? operationNode in operations)
        {
            if (operationNode is not JsonObject operation)
            {
                throw new JsonPatchException("an operation is not an object");
            }
            string op = (string?)operation["op"] ?? throw new JsonPatchException("an operation has no op");
            string path = (string?)operation["path"] ?? throw new JsonPatchException("an operation has no path");
            switch (op)
            {
                case "add":
                    root = Add(root, path, Value(operation));
                    break;
                case "remove":
                    root = Remove(root, path, out _);
                    break;
                case "replace":
                    root = Remove(root, path, out _);
                    root = Add(root, path, Value(operation));
                    break;
                case "test":
                    JsonNode? actual = Resolve(root, path);
                    if (!JsonNode.DeepEquals(actual, operation["value"]))
                    {
                        throw new JsonPatchException($"testing value {path} failed: test failed");
                    }
                    break;
                case "move":
                {
                    string from = (string?)operation["from"] ?? throw new JsonPatchException("move has no from");
                    root = Remove(root, from, out JsonNode? moved);
                    root = Add(root, path, moved);
                    break;
                }
                case "copy":
                {
                    string from = (string?)operation["from"] ?? throw new JsonPatchException("copy has no from");
                    root = Add(root, path, Resolve(root, from)?.DeepClone());
                    break;
                }
                default:
                    throw new JsonPatchException($"unknown operation {op}");
            }
        }
        return root;
    }

    private static JsonNode? Value(JsonObject operation)
    {
        if (!operation.ContainsKey("value"))
        {
            throw new JsonPatchException("an operation has no value");
        }
        return operation["value"]?.DeepClone();
    }

    public static JsonNode? Resolve(JsonNode? root, string path)
    {
        if (path.Length == 0)
        {
            return root;
        }
        JsonNode? current = root;
        foreach (string segment in Segments(path))
        {
            current = current switch
            {
                JsonObject obj => obj.TryGetPropertyValue(segment, out JsonNode? child) ? child : throw new JsonPatchException($"path {path} does not exist"),
                JsonArray array when int.TryParse(segment, out int index) && index >= 0 && index < array.Count => array[index],
                _ => throw new JsonPatchException($"path {path} does not exist"),
            };
        }
        return current;
    }

    private static JsonNode Add(JsonNode root, string path, JsonNode? value)
    {
        if (path.Length == 0)
        {
            return value ?? throw new JsonPatchException("cannot replace the root with null");
        }
        (JsonNode? parent, string last) = Parent(root, path);
        switch (parent)
        {
            case JsonObject obj:
                obj.Remove(last);
                obj[last] = value;
                break;
            case JsonArray array:
                if (last == "-")
                {
                    array.Add(value);
                }
                else if (int.TryParse(last, out int index) && index >= 0 && index <= array.Count)
                {
                    array.Insert(index, value);
                }
                else
                {
                    throw new JsonPatchException($"add operation does not apply: doc is missing path: {path}");
                }
                break;
            default:
                throw new JsonPatchException($"add operation does not apply: doc is missing path: {path}");
        }
        return root;
    }

    private static JsonNode Remove(JsonNode root, string path, out JsonNode? removed)
    {
        (JsonNode? parent, string last) = Parent(root, path);
        switch (parent)
        {
            case JsonObject obj when obj.TryGetPropertyValue(last, out removed):
                obj.Remove(last);
                return root;
            case JsonArray array when int.TryParse(last, out int index) && index >= 0 && index < array.Count:
                removed = array[index];
                array.RemoveAt(index);
                return root;
            default:
                throw new JsonPatchException($"remove operation does not apply: doc is missing path: {path}");
        }
    }

    private static (JsonNode? Parent, string Last) Parent(JsonNode root, string path)
    {
        List<string> segments = Segments(path);
        JsonNode? parent = root;
        for (int i = 0; i < segments.Count - 1; i++)
        {
            parent = parent switch
            {
                JsonObject obj => obj.TryGetPropertyValue(segments[i], out JsonNode? child) ? child : throw new JsonPatchException($"doc is missing path: {path}"),
                JsonArray array when int.TryParse(segments[i], out int index) && index >= 0 && index < array.Count => array[index],
                _ => throw new JsonPatchException($"doc is missing path: {path}"),
            };
        }
        return (parent, segments[^1]);
    }

    private static List<string> Segments(string path)
    {
        if (path[0] != '/')
        {
            throw new JsonPatchException($"invalid JSON pointer {path}");
        }
        var segments = new List<string>();
        foreach (string raw in path[1..].Split('/'))
        {
            segments.Add(raw.Replace("~1", "/", StringComparison.Ordinal).Replace("~0", "~", StringComparison.Ordinal));
        }
        return segments;
    }
}

/// <summary>A JSON patch that does not apply.</summary>
internal sealed class JsonPatchException(string message) : Exception(message);
