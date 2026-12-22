using System.Text.Json.Serialization;
using Evariops.Formats.SimdJson;
using Evariops.Kubernetes.Models;

namespace Evariops.Kubernetes.Admission;

// admission.k8s.io/v1 is not an API resource: it is not in the OpenAPI the models come from, and is written here.

/// <summary>The envelope of an admission webhook's request and response (admission.k8s.io/v1).</summary>
[SimdJsonSerializable]
public sealed partial class AdmissionReview
{
    /// <summary><c>admission.k8s.io/v1</c>.</summary>
    [JsonPropertyName("apiVersion")]
    public string? ApiVersion { get; set; } = "admission.k8s.io/v1";

    /// <summary><c>AdmissionReview</c>.</summary>
    [JsonPropertyName("kind")]
    public string? Kind { get; set; } = "AdmissionReview";

    /// <summary>The request, from the API server.</summary>
    [JsonPropertyName("request")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AdmissionRequest? Request { get; set; }

    /// <summary>The response, to the API server.</summary>
    [JsonPropertyName("response")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AdmissionResponse? Response { get; set; }
}

/// <summary>A group, a version and a kind.</summary>
[SimdJsonSerializable]
public sealed partial class AdmissionKind
{
    /// <summary>The group; empty for the core group.</summary>
    [JsonPropertyName("group")]
    public string? Group { get; set; }

    /// <summary>The version.</summary>
    [JsonPropertyName("version")]
    public string? Version { get; set; }

    /// <summary>The kind.</summary>
    [JsonPropertyName("kind")]
    public string? Kind { get; set; }
}

/// <summary>A group, a version and a resource.</summary>
[SimdJsonSerializable]
public sealed partial class AdmissionResource
{
    /// <summary>The group; empty for the core group.</summary>
    [JsonPropertyName("group")]
    public string? Group { get; set; }

    /// <summary>The version.</summary>
    [JsonPropertyName("version")]
    public string? Version { get; set; }

    /// <summary>The resource's plural.</summary>
    [JsonPropertyName("resource")]
    public string? Resource { get; set; }
}

/// <summary>What the API server asks an admission webhook about.</summary>
[SimdJsonSerializable]
public sealed partial class AdmissionRequest
{
    /// <summary>The request's identifier, echoed in the response.</summary>
    [JsonPropertyName("uid")]
    public string? Uid { get; set; }

    /// <summary>The kind of the object.</summary>
    [JsonPropertyName("kind")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AdmissionKind? Kind { get; set; }

    /// <summary>The resource.</summary>
    [JsonPropertyName("resource")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AdmissionResource? Resource { get; set; }

    /// <summary>The subresource: <c>status</c>, <c>scale</c>.</summary>
    [JsonPropertyName("subResource")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SubResource { get; set; }

    /// <summary>The object's name; empty on a create by <c>generateName</c>.</summary>
    [JsonPropertyName("name")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Name { get; set; }

    /// <summary>The object's namespace.</summary>
    [JsonPropertyName("namespace")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Namespace { get; set; }

    /// <summary><c>CREATE</c>, <c>UPDATE</c>, <c>DELETE</c> or <c>CONNECT</c>.</summary>
    [JsonPropertyName("operation")]
    public string? Operation { get; set; }

    /// <summary>Who asks.</summary>
    [JsonPropertyName("userInfo")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public V1UserInfo? UserInfo { get; set; }

    /// <summary>The object after the operation; absent on a delete.</summary>
    [JsonPropertyName("object")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public RawJson? Object { get; set; }

    /// <summary>The object before the operation, on an update and a delete.</summary>
    [JsonPropertyName("oldObject")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public RawJson? OldObject { get; set; }

    /// <summary>Whether the operation is a dry run: a webhook with side effects does nothing then.</summary>
    [JsonPropertyName("dryRun")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? DryRun { get; set; }
}

/// <summary>What an admission webhook answers.</summary>
[SimdJsonSerializable]
public sealed partial class AdmissionResponse
{
    /// <summary>The request's identifier.</summary>
    [JsonPropertyName("uid")]
    public string? Uid { get; set; }

    /// <summary>Whether the operation is allowed.</summary>
    [JsonPropertyName("allowed")]
    public bool Allowed { get; set; }

    /// <summary>Why it is refused.</summary>
    [JsonPropertyName("status")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public V1Status? Status { get; set; }

    /// <summary>A JSON patch of the object, base64 in JSON.</summary>
    [JsonPropertyName("patch")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public byte[]? Patch { get; set; }

    /// <summary><c>JSONPatch</c> when there is a patch.</summary>
    [JsonPropertyName("patchType")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PatchType { get; set; }

    /// <summary>Warnings shown to the client.</summary>
    [JsonPropertyName("warnings")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? Warnings { get; set; }
}
