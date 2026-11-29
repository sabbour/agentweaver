using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Agentweaver.Environment;

internal static class PlatformPolicyDocumentGuard
{
    internal const string AbortHandoffAnnotation = "agentweaver.io/egress-abort-handoff";

    private static readonly JsonDocumentOptions StrictJsonDocumentOptions = new()
    {
        AllowTrailingCommas = false,
        CommentHandling = JsonCommentHandling.Disallow,
    };

    private sealed record ReservedWirePolicyDocument(
        string ApiVersion,
        string Kind,
        ReservedWirePolicyMetadata Metadata,
        CiliumPolicySpec Spec)
    {
        [JsonExtensionData]
        public Dictionary<string, JsonElement>? AdditionalProperties { get; init; }
    }

    private sealed record ReservedWirePolicyMetadata(
        string Name,
        string Namespace,
        IReadOnlyDictionary<string, string> Labels,
        IReadOnlyDictionary<string, string> Annotations,
        string? ResourceVersion = null,
        long? Generation = null,
        string? Uid = null)
    {
        [JsonExtensionData]
        public Dictionary<string, JsonElement>? AdditionalProperties { get; init; }
    }

    internal sealed record GuardedReservedPayload(
        byte[] ValidatedBytes,
        string PreWriteDigest,
        string ExpectedRequestDigest,
        string ExpectedOldWriteReadbackDigest);

    internal static GuardedReservedPayload SerializeAndGuardReservedRequest(
        JsonElement rawBaseline,
        CiliumNetworkPolicyDocument rendered,
        long generation,
        long sourceEpoch,
        string intentHash,
        string sourceHash,
        JsonSerializerOptions wireOptions,
        bool excludeManagedFields = false,
        string? clearAbortMarker = null)
    {
        ValidateNoDuplicateProperties(rawBaseline);

        var expectedRequestNode = BuildExpectedRequestNode(
            rawBaseline, rendered.Spec, generation, sourceEpoch, intentHash, sourceHash, wireOptions, clearAbortMarker);

        var wireDoc = BuildReservedWireDocument(rawBaseline, rendered);
        var serializedBytes = JsonSerializer.SerializeToUtf8Bytes(wireDoc, wireOptions);

        using var serializedJson = ParseStrict(serializedBytes, "policy_readback_mismatch");
        using var expectedJson = ParseStrict(
            Encoding.UTF8.GetBytes(expectedRequestNode.ToJsonString()), "policy_readback_mismatch");

        if (!JsonTreesEqual(serializedJson.RootElement, expectedJson.RootElement))
        {
            throw new PlatformPolicyProofException(
                "policy_readback_mismatch",
                "The serialized reserved policy request does not match the expected baseline and render.");
        }

        var specChanged = !rawBaseline.TryGetProperty("spec", out var baselineSpec) ||
            !JsonTreesEqual(baselineSpec, expectedJson.RootElement.GetProperty("spec"));

        var preWriteDigest = ComputePreWriteDigest(rawBaseline, excludeManagedFields);
        var expectedRequestDigest = Sha256(CanonicalJsonBytes(expectedJson.RootElement));
        var expectedOldWriteReadbackDigest = ComputeExpectedOldWriteReadbackDigest(
            expectedJson.RootElement, specChanged, excludeManagedFields);

        return new GuardedReservedPayload(
            serializedBytes,
            preWriteDigest,
            expectedRequestDigest,
            expectedOldWriteReadbackDigest);
    }

    internal static string ComputePreWriteDigest(JsonElement rawBaseline, bool excludeManagedFields = false)
    {
        ValidateNoDuplicateProperties(rawBaseline);
        var node = JsonNode.Parse(rawBaseline.GetRawText())!.AsObject();
        if (node["metadata"] is JsonObject metadata)
        {
            metadata.Remove("resourceVersion");
            if (excludeManagedFields)
                metadata.Remove("managedFields");
        }
        CanonicalizeEmptyAnnotations(node);
        using var normalized = ParseStrict(Encoding.UTF8.GetBytes(node.ToJsonString()), "policy_readback_mismatch");
        return Sha256(CanonicalJsonBytes(normalized.RootElement));
    }

    internal static string ComputeExpectedOldWriteReadbackDigest(
        JsonElement expectedRequestDocument,
        bool specChanged,
        bool excludeManagedFields = false)
    {
        var node = JsonNode.Parse(expectedRequestDocument.GetRawText())!.AsObject();
        if (node["metadata"] is not JsonObject metadata)
            throw new PlatformPolicyProofException(
                "policy_readback_mismatch", "The expected policy document is missing metadata.");

        metadata.Remove("resourceVersion");
        if (excludeManagedFields)
            metadata.Remove("managedFields");

        if (!metadata.TryGetPropertyValue("generation", out var genNode) ||
            genNode is not JsonValue genVal ||
            !genVal.TryGetValue<long>(out var currentGen) ||
            currentGen < 0)
        {
            throw new PlatformPolicyProofException(
                "policy_readback_mismatch", "The policy document is missing a valid metadata.generation.");
        }

        if (specChanged)
        {
            long nextGen;
            try
            {
                nextGen = checked(currentGen + 1L);
            }
            catch (OverflowException)
            {
                throw new PlatformPolicyProofException(
                    "policy_readback_mismatch", "The expected policy metadata.generation overflowed.");
            }
            metadata["generation"] = nextGen;
        }

        CanonicalizeEmptyAnnotations(node);
        using var normalized = ParseStrict(Encoding.UTF8.GetBytes(node.ToJsonString()), "policy_readback_mismatch");
        return Sha256(CanonicalJsonBytes(normalized.RootElement));
    }

    internal static bool VerifyOldWriteReadback(
        JsonElement rawReadback,
        string expectedOldWriteReadbackDigest,
        bool excludeManagedFields = false)
    {
        ValidateNoDuplicateProperties(rawReadback);
        var node = JsonNode.Parse(rawReadback.GetRawText())!.AsObject();
        if (node["metadata"] is not JsonObject metadata)
            return false;
        metadata.Remove("resourceVersion");
        if (excludeManagedFields)
            metadata.Remove("managedFields");
        CanonicalizeEmptyAnnotations(node);
        using var normalized = JsonDocument.Parse(node.ToJsonString(), StrictJsonDocumentOptions);
        var actualDigest = Sha256(CanonicalJsonBytes(normalized.RootElement));
        return string.Equals(actualDigest, expectedOldWriteReadbackDigest, StringComparison.Ordinal);
    }

    internal static bool VerifyMarkerReadback(
        JsonElement rawReadback,
        string expectedMarkerValue,
        string preWriteDigest,
        bool excludeManagedFields = false,
        string? expectedPriorAbortMarker = null)
    {
        ValidateNoDuplicateProperties(rawReadback);
        var node = JsonNode.Parse(rawReadback.GetRawText())!.AsObject();
        if (node["metadata"] is not JsonObject metadata)
            return false;
        if (metadata["annotations"] is not JsonObject annotations ||
            !annotations.TryGetPropertyValue(AbortHandoffAnnotation, out var markerNode) ||
            markerNode is not JsonValue markerVal ||
            !markerVal.TryGetValue<string>(out var actualMarker) ||
            !string.Equals(actualMarker, expectedMarkerValue, StringComparison.Ordinal))
        {
            return false;
        }

        if (expectedPriorAbortMarker is not null)
            annotations[AbortHandoffAnnotation] = expectedPriorAbortMarker;
        else
            annotations.Remove(AbortHandoffAnnotation);
        metadata.Remove("resourceVersion");
        if (excludeManagedFields)
            metadata.Remove("managedFields");
        CanonicalizeEmptyAnnotations(node);
        using var normalized = JsonDocument.Parse(node.ToJsonString(), StrictJsonDocumentOptions);
        var actualDigest = Sha256(CanonicalJsonBytes(normalized.RootElement));
        return string.Equals(actualDigest, preWriteDigest, StringComparison.Ordinal);
    }

    internal static byte[] BuildAndGuardAbortMarkerPut(
        JsonElement rawBaseline,
        string expectedNamespace,
        string expectedName,
        string expectedUid,
        string expectedResourceVersion,
        string markerValue,
        string? expectedPriorAbortMarker = null)
    {
        ValidateNoDuplicateProperties(rawBaseline);
        if (rawBaseline.ValueKind != JsonValueKind.Object)
            throw new PlatformPolicyProofException("policy_readback_mismatch", "The raw policy object is malformed.");

        if (!rawBaseline.TryGetProperty("apiVersion", out var apiVer) || apiVer.GetString() != "cilium.io/v2" ||
            !rawBaseline.TryGetProperty("kind", out var kind) || kind.GetString() != "CiliumNetworkPolicy" ||
            !rawBaseline.TryGetProperty("metadata", out var metaEl) || metaEl.ValueKind != JsonValueKind.Object)
        {
            throw new PlatformPolicyProofException(
                "policy_readback_mismatch", "The raw policy object does not match the expected Cilium policy.");
        }

        if (!metaEl.TryGetProperty("namespace", out var nsEl) || nsEl.GetString() != expectedNamespace ||
            !metaEl.TryGetProperty("name", out var nameEl) || nameEl.GetString() != expectedName ||
            !metaEl.TryGetProperty("uid", out var uidEl) || uidEl.GetString() != expectedUid ||
            !metaEl.TryGetProperty("resourceVersion", out var rvEl) ||
            string.IsNullOrWhiteSpace(rvEl.GetString()) ||
            rvEl.GetString() != expectedResourceVersion)
        {
            throw new PlatformPolicyProofException(
                "policy_readback_mismatch", "The raw policy metadata does not match the saved target and reservation.");
        }

        var baselineNode = JsonNode.Parse(rawBaseline.GetRawText())!.AsObject();
        var metaNode = baselineNode["metadata"]!.AsObject();
        if (metaNode.TryGetPropertyValue("annotations", out var existingAnnotations))
        {
            if (existingAnnotations is not JsonObject)
                throw new PlatformPolicyProofException(
                    "policy_readback_mismatch", "The raw policy annotations map is invalid.");
        }
        else
        {
            metaNode["annotations"] = new JsonObject();
        }

        metaNode["annotations"]!.AsObject()[AbortHandoffAnnotation] = markerValue;
        var bytes = Encoding.UTF8.GetBytes(baselineNode.ToJsonString());

        using var outgoingDoc = ParseStrict(bytes, "policy_readback_mismatch");
        if (!OnlyMarkerChanged(rawBaseline, outgoingDoc.RootElement, markerValue, expectedPriorAbortMarker))
        {
            throw new PlatformPolicyProofException(
                "policy_readback_mismatch", "The abort marker request altered fields outside the handoff annotation.");
        }

        return bytes;
    }

    private static bool OnlyMarkerChanged(
        JsonElement baseline,
        JsonElement outgoing,
        string markerValue,
        string? expectedPriorAbortMarker = null)
    {
        var baseNode = JsonNode.Parse(baseline.GetRawText())!.AsObject();
        var outNode = JsonNode.Parse(outgoing.GetRawText())!.AsObject();
        if (outNode["metadata"] is not JsonObject outMeta ||
            outMeta["annotations"] is not JsonObject outAnn ||
            outAnn[AbortHandoffAnnotation]?.GetValue<string>() != markerValue)
            return false;

        if (baseNode["metadata"] is JsonObject baseMeta &&
            baseMeta["annotations"] is JsonObject baseAnn &&
            baseAnn.TryGetPropertyValue(AbortHandoffAnnotation, out var priorNode))
        {
            if (expectedPriorAbortMarker is null ||
                priorNode is not JsonValue priorVal ||
                !priorVal.TryGetValue<string>(out var actualPrior) ||
                !string.Equals(actualPrior, expectedPriorAbortMarker, StringComparison.Ordinal))
            {
                return false;
            }
            baseAnn.Remove(AbortHandoffAnnotation);
        }
        else if (expectedPriorAbortMarker is not null)
        {
            return false;
        }

        outAnn.Remove(AbortHandoffAnnotation);
        if (baseNode["metadata"] is JsonObject baseMetaNoAnn && !baseMetaNoAnn.ContainsKey("annotations"))
        {
            if (outAnn.Count != 0)
                return false;
            outMeta.Remove("annotations");
        }

        using var baseDoc = JsonDocument.Parse(baseNode.ToJsonString());
        using var outDoc = JsonDocument.Parse(outNode.ToJsonString());
        return JsonTreesEqual(baseDoc.RootElement, outDoc.RootElement);
    }

    private static JsonObject BuildExpectedRequestNode(
        JsonElement rawBaseline,
        CiliumPolicySpec renderedSpec,
        long generation,
        long sourceEpoch,
        string intentHash,
        string sourceHash,
        JsonSerializerOptions wireOptions,
        string? clearAbortMarker = null)
    {
        var root = JsonNode.Parse(rawBaseline.GetRawText())!.AsObject();
        if (root["metadata"] is not JsonObject metadata)
            throw new PlatformPolicyProofException(
                "policy_readback_mismatch", "The baseline policy is missing metadata.");

        JsonObject annotations;
        if (metadata.TryGetPropertyValue("annotations", out var existingAnnotations))
        {
            if (existingAnnotations is not JsonObject obj)
                throw new PlatformPolicyProofException(
                    "policy_readback_mismatch", "The baseline policy annotations map is malformed.");
            annotations = obj;
        }
        else
        {
            annotations = new JsonObject();
            metadata["annotations"] = annotations;
        }

        annotations[CiliumPlatformEgressProvider.GenerationAnnotation] =
            generation.ToString(CultureInfo.InvariantCulture);
        annotations[CiliumPlatformEgressProvider.SourceEpochAnnotation] =
            sourceEpoch.ToString(CultureInfo.InvariantCulture);
        annotations[CiliumPlatformEgressProvider.IntentHashAnnotation] = intentHash;
        annotations[CiliumPlatformEgressProvider.SourceHashAnnotation] = sourceHash;
        if (clearAbortMarker is not null &&
            annotations.TryGetPropertyValue(AbortHandoffAnnotation, out var markerNode) &&
            markerNode is JsonValue markerVal &&
            markerVal.TryGetValue<string>(out var existingMarker) &&
            string.Equals(existingMarker, clearAbortMarker, StringComparison.Ordinal))
        {
            annotations.Remove(AbortHandoffAnnotation);
        }

        var specBytes = JsonSerializer.SerializeToUtf8Bytes(renderedSpec, wireOptions);
        root["spec"] = JsonNode.Parse(specBytes)!;
        return root;
    }

    private static ReservedWirePolicyDocument BuildReservedWireDocument(
        JsonElement rawBaseline,
        CiliumNetworkPolicyDocument rendered)
    {
        Dictionary<string, JsonElement>? rootExtra = null;
        foreach (var prop in rawBaseline.EnumerateObject())
        {
            if (prop.Name is "apiVersion" or "kind" or "metadata" or "spec")
                continue;
            rootExtra ??= new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            rootExtra[prop.Name] = prop.Value.Clone();
        }

        Dictionary<string, JsonElement>? metaExtra = null;
        if (rawBaseline.TryGetProperty("metadata", out var metaEl) && metaEl.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in metaEl.EnumerateObject())
            {
                if (prop.Name is "name" or "namespace" or "labels" or "annotations" or
                    "resourceVersion" or "generation" or "uid")
                    continue;
                metaExtra ??= new Dictionary<string, JsonElement>(StringComparer.Ordinal);
                metaExtra[prop.Name] = prop.Value.Clone();
            }
        }

        var meta = new ReservedWirePolicyMetadata(
            rendered.Metadata.Name,
            rendered.Metadata.Namespace,
            rendered.Metadata.Labels,
            rendered.Metadata.Annotations,
            rendered.Metadata.ResourceVersion,
            rendered.Metadata.Generation,
            rendered.Metadata.Uid)
        {
            AdditionalProperties = metaExtra,
        };

        return new ReservedWirePolicyDocument(
            rendered.ApiVersion,
            rendered.Kind,
            meta,
            rendered.Spec)
        {
            AdditionalProperties = rootExtra,
        };
    }

    private static void CanonicalizeEmptyAnnotations(JsonObject root)
    {
        if (root["metadata"] is JsonObject metadata &&
            metadata.TryGetPropertyValue("annotations", out var ann) &&
            ann is JsonObject annObj &&
            annObj.Count == 0)
        {
            metadata.Remove("annotations");
        }
    }

    internal static bool JsonTreesEqual(JsonElement left, JsonElement right)
    {
        if (left.ValueKind != right.ValueKind)
            return false;
        switch (left.ValueKind)
        {
            case JsonValueKind.Object:
            {
                var leftProps = left.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal).ToArray();
                var rightProps = right.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal).ToArray();
                if (leftProps.Length != rightProps.Length)
                    return false;
                for (var i = 0; i < leftProps.Length; i++)
                {
                    if (!string.Equals(leftProps[i].Name, rightProps[i].Name, StringComparison.Ordinal) ||
                        !JsonTreesEqual(leftProps[i].Value, rightProps[i].Value))
                        return false;
                }
                return true;
            }
            case JsonValueKind.Array:
            {
                if (left.GetArrayLength() != right.GetArrayLength())
                    return false;
                using var leftEnum = left.EnumerateArray();
                using var rightEnum = right.EnumerateArray();
                while (leftEnum.MoveNext() && rightEnum.MoveNext())
                {
                    if (!JsonTreesEqual(leftEnum.Current, rightEnum.Current))
                        return false;
                }
                return true;
            }
            case JsonValueKind.String:
                return string.Equals(left.GetString(), right.GetString(), StringComparison.Ordinal);
            case JsonValueKind.Number:
                return string.Equals(left.GetRawText(), right.GetRawText(), StringComparison.Ordinal);
            case JsonValueKind.True:
            case JsonValueKind.False:
            case JsonValueKind.Null:
                return true;
            default:
                return false;
        }
    }

    internal static JsonDocument ParseStrict(byte[] bytes, string errorCode)
    {
        try
        {
            var doc = JsonDocument.Parse(bytes, StrictJsonDocumentOptions);
            try
            {
                ValidateNoDuplicateProperties(doc.RootElement);
            }
            catch
            {
                doc.Dispose();
                throw;
            }
            return doc;
        }
        catch (JsonException)
        {
            throw new PlatformPolicyProofException(errorCode, "Policy JSON is malformed or contains duplicate keys.");
        }
    }

    internal static void ValidateNoDuplicateProperties(JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
            {
                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (var prop in element.EnumerateObject())
                {
                    if (!seen.Add(prop.Name))
                        throw new JsonException($"Duplicate property '{prop.Name}'.");
                    ValidateNoDuplicateProperties(prop.Value);
                }
                break;
            }
            case JsonValueKind.Array:
            {
                foreach (var item in element.EnumerateArray())
                    ValidateNoDuplicateProperties(item);
                break;
            }
        }
    }

    private static byte[] CanonicalJsonBytes(JsonElement element) =>
        Encoding.UTF8.GetBytes(CanonicalJson(element));

    internal static string CanonicalJson(JsonElement element) =>
        element.ValueKind switch
        {
            JsonValueKind.Object => "{" + string.Join(",", element.EnumerateObject()
                .OrderBy(property => property.Name, StringComparer.Ordinal)
                .Select(property => JsonSerializer.Serialize(property.Name) + ":" + CanonicalJson(property.Value))) + "}",
            JsonValueKind.Array => "[" + string.Join(",", element.EnumerateArray().Select(CanonicalJson)) + "]",
            _ => element.GetRawText(),
        };

    internal static string Sha256(byte[] value) =>
        Convert.ToHexString(SHA256.HashData(value)).ToLowerInvariant();
}
