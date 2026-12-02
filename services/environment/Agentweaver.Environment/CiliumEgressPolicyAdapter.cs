using System.Collections.Immutable;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Agentweaver.Abstractions;

namespace Agentweaver.Environment;

/// <summary>Capabilities that the Cilium provider can advertise for managed egress policies.</summary>
public static class CiliumEgressCapabilities
{
    public const string L3L4 = "networkpolicy.l3l4";
    public const string Fqdn = "networkpolicy.fqdn";
    public const string Cidr = "networkpolicy.cidr";
    public const string Dns = "networkpolicy.dns";
}

/// <summary>Versioned Cilium provider settings, including the Kubernetes namespace and exact service selectors.</summary>
/// <param name="Namespace">Kubernetes namespace that owns the managed egress policies.</param>
/// <param name="AdapterVersion">Adapter version advertised in the NetworkPolicy provider registration.</param>
/// <param name="OptionsSchemaVersion">Provider options contract version; must equal version 1.</param>
/// <param name="OptionsRevision">Revision used to match the configured provider with its registration.</param>
/// <param name="EndpointSelectors">Exact namespace/service selectors; every selector must pin the target namespace with a non-wildcard label.</param>
public sealed record CiliumEgressProviderOptions(
    string Namespace,
    Version AdapterVersion,
    int OptionsSchemaVersion,
    string OptionsRevision,
    ImmutableDictionary<string, ImmutableDictionary<string, string>> EndpointSelectors)
{
    /// <summary>
    /// Requires a valid namespace and adapter version, schema version 1, a nonempty revision,
    /// and service selectors in <c>namespace/name</c> form with exact labels that pin the
    /// selected namespace.
    /// </summary>
    public CiliumEgressProviderOptions Validate()
    {
        if (!IsDnsLabel(Namespace) || AdapterVersion is null ||
            OptionsSchemaVersion != 1 || string.IsNullOrWhiteSpace(OptionsRevision) ||
            EndpointSelectors is null)
            throw new CiliumPolicyException(
                "invalid_provider_options",
                "Cilium adapter options require a valid namespace, versioned schema, revision, and endpoint selectors.");

        foreach (var (service, labels) in EndpointSelectors)
        {
            var split = service.Split('/');
            if (split.Length != 2 || !IsDnsLabel(split[0]) || !IsDnsLabel(split[1]) ||
                labels is null || labels.Count == 0 ||
                labels.Any(pair => string.IsNullOrWhiteSpace(pair.Key) ||
                    string.IsNullOrWhiteSpace(pair.Value) || pair.Value == "*"))
                throw new CiliumPolicyException(
                    "invalid_provider_options",
                    "Cilium service selectors must use exact namespace/name identities and nonempty match labels.");
            var namespaceLabel = labels.FirstOrDefault(pair =>
                pair.Key == "k8s:io.kubernetes.pod.namespace");
            if (namespaceLabel.Value != split[0])
                throw new CiliumPolicyException(
                    "invalid_provider_options",
                    "Each Cilium service selector must pin the target namespace.");
        }

        return this;
    }

    /// <summary>Returns the provider registration that matches the validated Cilium adapter configuration.</summary>
    public ProviderRegistration CreateRegistration()
    {
        Validate();
        return new ProviderRegistration(
            new ProviderDescriptor(
                ProviderSeam.NetworkPolicy,
                CiliumEgressPolicyAdapter.ProviderId,
                AdapterVersion,
                OptionsSchemaVersion,
                ProviderHostingPattern.KubernetesController,
                ImmutableHashSet.Create(
                    StringComparer.Ordinal,
                    CiliumEgressCapabilities.L3L4,
                    CiliumEgressCapabilities.Fqdn,
                    CiliumEgressCapabilities.Cidr,
                    CiliumEgressCapabilities.Dns)),
            true,
            OptionsRevision,
            OptionsSchemaVersion);
    }

    private static bool IsDnsLabel(string value) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= 63 &&
        value[0] is >= 'a' and <= 'z' or >= '0' and <= '9' &&
        value[^1] is >= 'a' and <= 'z' or >= '0' and <= '9' &&
        value.All(character => character is >= 'a' and <= 'z' or >= '0' and <= '9' or '-');
}

    /// <summary>Builds hashed labels and a policy name that bind Kubernetes policy objects to one Environment owner.</summary>
public sealed class EnvironmentEgressSelector
{
    private EnvironmentEgressSelector(
        string @namespace,
        string environmentIdHash,
        string ownerHash,
        string policyName)
    {
        Namespace = @namespace;
        EnvironmentLabel = environmentIdHash;
        OwnerLabel = ownerHash;
        PolicyName = policyName;
    }

    public string Namespace { get; }
    public string EnvironmentLabel { get; }
    public string OwnerLabel { get; }
    public string PolicyName { get; }
    public ImmutableDictionary<string, string> MatchLabels =>
        ImmutableDictionary.CreateRange(StringComparer.Ordinal,
        [
            new KeyValuePair<string, string>("agentweaver.dev/managed-environment", "true"),
            new KeyValuePair<string, string>("agentweaver.dev/environment-id", EnvironmentLabel),
            new KeyValuePair<string, string>("agentweaver.dev/environment-owner", OwnerLabel),
        ]);

    /// <summary>Validates owner identifiers and derives stable non-reversible labels for a namespaced policy.</summary>
    public static EnvironmentEgressSelector Create(
        string environmentId,
        string tenantId,
        string projectId,
        string runId,
        string @namespace)
    {
        ValidateIdentifier(environmentId, nameof(environmentId));
        ValidateIdentifier(tenantId, nameof(tenantId));
        ValidateIdentifier(projectId, nameof(projectId));
        ValidateIdentifier(runId, nameof(runId));
        if (!IsNamespace(@namespace))
            throw new CiliumPolicyException("invalid_environment_selector", "Environment namespace is invalid.");

        var environmentHash = HashLabel(environmentId);
        var ownerHash = HashLabel(string.Join('\0', tenantId, projectId, runId));
        var policyHash = HashLabel(string.Join('\0', environmentId, tenantId, projectId, runId));
        return new EnvironmentEgressSelector(
            @namespace,
            environmentHash,
            ownerHash,
            $"aw-egress-{policyHash[..20]}");
    }

    private static string HashLabel(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant()[..32];

    private static bool IsNamespace(string value) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= 63 &&
        value[0] is >= 'a' and <= 'z' or >= '0' and <= '9' &&
        value[^1] is >= 'a' and <= 'z' or >= '0' and <= '9' &&
        value.All(character => character is >= 'a' and <= 'z' or >= '0' and <= '9' or '-');

    private static void ValidateIdentifier(string value, string name)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 256 ||
            value.Any(character => !char.IsAsciiLetterOrDigit(character) &&
                character is not ('.' or '_' or '-' or ':')))
            throw new CiliumPolicyException(
                "invalid_environment_selector",
                $"Environment {name} is invalid.");
    }
}

/// <summary>Metadata fields used when reading or writing a Cilium policy object.</summary>
public sealed record CiliumPolicyMetadata(
    string Name,
    string Namespace,
    ImmutableDictionary<string, string> Labels,
    ImmutableDictionary<string, string> Annotations,
    string? ResourceVersion = null,
    long? Generation = null,
    string? Uid = null);

/// <summary>JSON representation of the endpoint label selector in a Cilium policy.</summary>
public sealed record CiliumEndpointSelector(ImmutableDictionary<string, string> MatchLabels)
{
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? AdditionalProperties { get; init; }
}

/// <summary>JSON representation of a Cilium DNS name or wildcard selector.</summary>
public sealed record CiliumFqdnSelector(string? MatchName = null, string? MatchPattern = null)
{
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? AdditionalProperties { get; init; }
}

/// <summary>JSON representation of a Cilium CIDR destination selector with optional excluded ranges.</summary>
public sealed record CiliumCidrSelector(string Cidr, ImmutableArray<string>? Except = null)
{
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? AdditionalProperties { get; init; }
}

/// <summary>JSON representation of an egress port and transport protocol.</summary>
public sealed record CiliumPort(string Port, string Protocol)
{
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? AdditionalProperties { get; init; }
}

/// <summary>JSON representation of an allowed DNS query pattern or exact name.</summary>
public sealed record CiliumDnsRule(string? MatchPattern = null, string? MatchName = null)
{
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? AdditionalProperties { get; init; }
}

/// <summary>Combines permitted ports with optional DNS query rules for a Cilium egress rule.</summary>
public sealed record CiliumPortRules(
    ImmutableArray<CiliumPort> Ports,
    CiliumDnsRuleCollection? Rules = null)
{
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? AdditionalProperties { get; init; }
}

/// <summary>Wraps the DNS selector collection used by the Cilium policy API.</summary>
public sealed record CiliumDnsRuleCollection(ImmutableArray<CiliumDnsRule> Dns)
{
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? AdditionalProperties { get; init; }
}

/// <summary>JSON shape for one Cilium egress rule targeting endpoints, FQDNs, CIDRs, and ports.</summary>
public sealed record CiliumEgressRuleDocument(
    ImmutableArray<CiliumEndpointSelector>? ToEndpoints = null,
    [property: JsonPropertyName("toFQDNs")] ImmutableArray<CiliumFqdnSelector>? ToFqDns = null,
    [property: JsonPropertyName("toCIDRSet")] ImmutableArray<CiliumCidrSelector>? ToCidrSet = null,
    ImmutableArray<CiliumPortRules>? ToPorts = null)
{
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? AdditionalProperties { get; init; }
}

/// <summary>Declares whether the policy enables Cilium's default ingress or egress denial.</summary>
public sealed record CiliumDefaultDeny(bool Ingress, bool Egress)
{
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? AdditionalProperties { get; init; }
}

/// <summary>Policy selectors, allowed egress rules, optional explicit denies, and default-deny behavior.</summary>
public sealed record CiliumPolicySpec(
    CiliumEndpointSelector EndpointSelector,
    ImmutableArray<CiliumEgressRuleDocument> Egress,
    ImmutableArray<CiliumEgressRuleDocument>? EgressDeny = null,
    CiliumDefaultDeny? EnableDefaultDeny = null)
{
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? AdditionalProperties { get; init; }
}

/// <summary>Serialized Kubernetes CiliumNetworkPolicy object handled by the adapter.</summary>
public sealed record CiliumNetworkPolicyDocument(
    string ApiVersion,
    string Kind,
    CiliumPolicyMetadata Metadata,
    CiliumPolicySpec Spec)
{
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? AdditionalProperties { get; init; }
}

/// <summary>Failure code and message for invalid or stale Cilium policy operations.</summary>
public sealed class CiliumPolicyException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

/// <summary>Observed Cilium policy object state and the generation/hash evidence available to the service.</summary>
public sealed record CiliumPolicyObservation(
    bool Exists,
    bool ObjectVerified,
    long? AppliedIntentGeneration,
    long? ResourceGeneration,
    string? ResourceVersion,
    string? IntentHash,
    bool DatapathEnforcementVerified,
    bool Revoked = false);

/// <summary>Provides create, read, replace, and delete operations for namespaced Cilium policy objects.</summary>
public interface ICiliumPolicyResourceStore
{
    /// <summary>Returns a stable opaque binding for one Kubernetes API object.</summary>
    string GetTargetId(string @namespace, string name) =>
        throw new CiliumPolicyException("provider_target_identity_unavailable", "The Kubernetes target identity is unavailable.");

    /// <summary>Reads one policy by namespace and name, returning null when it is absent.</summary>
    Task<CiliumNetworkPolicyDocument?> GetAsync(
        string @namespace,
        string name,
        CancellationToken cancellationToken);

    /// <summary>Creates a new policy object and returns the server's representation.</summary>
    Task<CiliumNetworkPolicyDocument> CreateAsync(
        CiliumNetworkPolicyDocument policy,
        CancellationToken cancellationToken);

    /// <summary>Replaces a policy only at the expected Kubernetes resource version.</summary>
    Task<CiliumNetworkPolicyDocument> ReplaceAsync(
        CiliumNetworkPolicyDocument policy,
        string expectedResourceVersion,
        CancellationToken cancellationToken);

    /// <summary>Replaces a policy only when its UID and resourceVersion match the observed object.</summary>
    Task<CiliumNetworkPolicyDocument> ReplaceAsync(
        CiliumNetworkPolicyDocument policy,
        string expectedUid,
        string expectedResourceVersion,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(expectedUid) || policy.Metadata.Uid != expectedUid)
            throw new CiliumPolicyException(
                "stale_object_uid",
                "Cilium policy replacement must use the observed Kubernetes object UID.");
        return ReplaceAsync(policy, expectedResourceVersion, cancellationToken);
    }

    /// <summary>Deletes a policy only at the expected Kubernetes resource version.</summary>
    Task DeleteAsync(
        string @namespace,
        string name,
        string expectedResourceVersion,
        CancellationToken cancellationToken);
}

/// <summary>Renders, applies, verifies, and revokes owner-scoped Cilium network policy objects.</summary>
public sealed class CiliumEgressPolicyAdapter(
    ICiliumPolicyResourceStore store,
    CiliumEgressProviderOptions options)
{
    public const string ProviderId = "cilium";
    public const string IntentGenerationAnnotation = "agentweaver.dev/egress-generation";
    public const string IntentHashAnnotation = "agentweaver.dev/egress-intent-sha256";
    public const string IntentRevokedAnnotation = "agentweaver.dev/egress-revoked";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    /// <summary>Requires the selected network provider candidate to match the configured Cilium adapter revision.</summary>
    public CiliumEgressPolicyAdapter ValidateOptions(EffectiveProviderCandidate candidate)
    {
        options.Validate();
        if (candidate.Seam != ProviderSeam.NetworkPolicy ||
            candidate.Layer != NetworkPolicyLayer.L3L4 ||
            candidate.ProviderId != ProviderId ||
            !Version.TryParse(candidate.AdapterVersion, out var version) ||
            version != options.AdapterVersion ||
            candidate.OptionsSchemaVersion != options.OptionsSchemaVersion ||
            candidate.OptionsRevision != options.OptionsRevision ||
            candidate.Hosting != ProviderHostingPattern.KubernetesController)
            throw new CiliumPolicyException(
                "provider_options_mismatch",
                "Cilium adapter options do not match the selected provider version, layer, schema, and revision.");
        return this;
    }

    /// <summary>
    /// Applies a rendered policy using generation checks and Kubernetes resource-version compare-and-swap.
    /// A repeated generation is accepted only when its content is identical.
    /// </summary>
    public async Task<CiliumNetworkPolicyDocument> ApplyAsync(
        EnvironmentEgressSelector selector,
        CompiledEgressIntent intent,
        long generation,
        long expectedPreviousGeneration,
        CancellationToken cancellationToken)
    {
        if (generation < 1 || expectedPreviousGeneration < 0 ||
            generation <= expectedPreviousGeneration)
            throw new CiliumPolicyException(
                "invalid_generation",
                "Policy generation must be positive and greater than the expected prior generation.");

        var desired = Render(selector, intent, generation);
        var desiredHash = desired.Metadata.Annotations[IntentHashAnnotation];
        var current = await store.GetAsync(selector.Namespace, selector.PolicyName, cancellationToken)
            .ConfigureAwait(false);
        if (current is null)
        {
            if (expectedPreviousGeneration != 0)
                throw new CiliumPolicyException(
                    "stale_generation",
                    "A first policy generation must start with expected generation 0.");
            return await store.CreateAsync(desired, cancellationToken).ConfigureAwait(false);
        }

        EnsureSameOwner(selector, current);
        var currentGeneration = ReadIntentGeneration(current);
        var currentHash = current.Metadata.Annotations.GetValueOrDefault(IntentHashAnnotation);
        if (currentGeneration == generation)
        {
            if (currentHash == desiredHash &&
                HasOnlyExpectedRootFields(current) &&
                SameSpec(current.Spec, desired.Spec))
                return current;
            throw new CiliumPolicyException(
                "generation_conflict",
                "The requested generation already exists with different policy content.");
        }
        if (currentGeneration != expectedPreviousGeneration || generation <= currentGeneration)
            throw new CiliumPolicyException(
                "stale_generation",
                "The applied policy generation no longer matches the expected predecessor.");

        if (string.IsNullOrWhiteSpace(current.Metadata.Uid))
            throw new CiliumPolicyException(
                "invalid_object_uid",
                "Kubernetes returned a policy without an object UID.");
        if (string.IsNullOrWhiteSpace(current.Metadata.ResourceVersion))
            throw new CiliumPolicyException(
                "invalid_resource_version",
                "Kubernetes returned a policy without a resource version.");
        var replacement = desired with
        {
            Metadata = desired.Metadata with
            {
                Uid = current.Metadata.Uid,
                ResourceVersion = current.Metadata.ResourceVersion
            }
        };
        return await store.ReplaceAsync(
            replacement,
            current.Metadata.Uid,
            current.Metadata.ResourceVersion,
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Compares the live policy object with the exact expected generation, hash, labels, and rules.</summary>
    public async Task<CiliumPolicyObservation> VerifyAsync(
        EnvironmentEgressSelector selector,
        CompiledEgressIntent intent,
        long generation,
        CancellationToken cancellationToken)
    {
        var actual = await store.GetAsync(selector.Namespace, selector.PolicyName, cancellationToken)
            .ConfigureAwait(false);
        return VerifyDocument(actual, selector, intent, generation);
    }

    internal CiliumPolicyObservation VerifyInventoryRecord(
        KubernetesPlatformPolicyRecord? record,
        EnvironmentEgressSelector selector,
        CompiledEgressIntent intent,
        long generation)
    {
        if (record is null ||
            !string.Equals(record.Kind, "CiliumNetworkPolicy", StringComparison.Ordinal) ||
            !string.Equals(record.Namespace, selector.Namespace, StringComparison.Ordinal) ||
            !string.Equals(record.Name, selector.PolicyName, StringComparison.Ordinal))
            return new(false, false, null, null, null, null, false);

        CiliumNetworkPolicyDocument? doc;
        try
        {
            doc = record.Content.Deserialize<CiliumNetworkPolicyDocument>(JsonOptions);
        }
        catch (JsonException)
        {
            return new(true, false, null, null, record.ResourceVersion, null, false);
        }
        return VerifyDocument(doc, selector, intent, generation);
    }

    internal CiliumPolicyObservation VerifyDocument(
        CiliumNetworkPolicyDocument? actual,
        EnvironmentEgressSelector selector,
        CompiledEgressIntent intent,
        long generation)
    {
        if (actual is null)
            return new(false, false, null, null, null, null, false);
        if (actual.Metadata.Annotations is null || actual.Metadata.Labels is null)
            return new(true, false, null, actual.Metadata.Generation, actual.Metadata.ResourceVersion, null, false);

        var expected = Render(selector, intent, generation);
        var actualGeneration = ReadIntentGeneration(actual);
        var actualHash = actual.Metadata.Annotations.GetValueOrDefault(IntentHashAnnotation);
        var verified = actualGeneration == generation &&
            actualHash == expected.Metadata.Annotations[IntentHashAnnotation] &&
            !IsRevoked(actual) &&
            actual.Metadata.Namespace == selector.Namespace &&
            actual.Metadata.Name == selector.PolicyName &&
            HasOnlyExpectedRootFields(actual) &&
            LabelsMatch(selector, actual.Metadata.Labels) &&
            SameSpec(actual.Spec, expected.Spec);
        return new(
            true,
            verified,
            actualGeneration,
            actual.Metadata.Generation,
            actual.Metadata.ResourceVersion,
            actualHash,
            false);
    }

    /// <summary>Writes a generation-fenced revocation tombstone and reads back the resulting object state.</summary>
    public async Task<CiliumPolicyObservation> RevokeAsync(
        EnvironmentEgressSelector selector,
        long generation,
        long expectedPreviousGeneration,
        CancellationToken cancellationToken)
    {
        if (generation < 1 || expectedPreviousGeneration < 0 ||
            generation <= expectedPreviousGeneration)
            throw new CiliumPolicyException(
                "invalid_generation",
                "Revoke generation must be positive and greater than its expected predecessor.");
        var current = await store.GetAsync(selector.Namespace, selector.PolicyName, cancellationToken)
            .ConfigureAwait(false);
        if (current is null)
        {
            if (expectedPreviousGeneration != 0)
                throw new CiliumPolicyException(
                    "stale_generation",
                    "A revocation fence without prior Kubernetes state must start with expected generation 0.");
            var firstTombstone = RenderRevocation(selector, generation);
            _ = await store.CreateAsync(firstTombstone, cancellationToken).ConfigureAwait(false);
            return ObserveRevocation(
                selector,
                generation,
                await store.GetAsync(selector.Namespace, selector.PolicyName, cancellationToken)
                    .ConfigureAwait(false));
        }
        EnsureSameOwner(selector, current);
        var currentGeneration = ReadIntentGeneration(current);
        var expectedTombstone = RenderRevocation(selector, generation);
        if (currentGeneration == generation && IsRevoked(current))
            return ObserveRevocation(selector, generation, current);
        if (currentGeneration != expectedPreviousGeneration)
            throw new CiliumPolicyException(
                "stale_generation",
                "Revoke predecessor does not match the currently applied policy generation.");
        if (string.IsNullOrWhiteSpace(current.Metadata.Uid))
            throw new CiliumPolicyException(
                "invalid_object_uid",
                "Kubernetes returned a policy without an object UID.");
        if (string.IsNullOrWhiteSpace(current.Metadata.ResourceVersion))
            throw new CiliumPolicyException(
                "invalid_resource_version",
                "Kubernetes returned a policy without a resource version.");

        var replacement = expectedTombstone with
        {
            Metadata = expectedTombstone.Metadata with
            {
                Uid = current.Metadata.Uid,
                ResourceVersion = current.Metadata.ResourceVersion
            }
        };
        _ = await store.ReplaceAsync(
            replacement,
            current.Metadata.Uid,
            current.Metadata.ResourceVersion,
            cancellationToken).ConfigureAwait(false);
        var afterReplace = await store.GetAsync(selector.Namespace, selector.PolicyName, cancellationToken)
            .ConfigureAwait(false);
        return ObserveRevocation(selector, generation, afterReplace);
    }

    /// <summary>Reads back and checks that the expected revocation generation is present.</summary>
    public async Task<CiliumPolicyObservation> VerifyRevocationAsync(
        EnvironmentEgressSelector selector,
        long generation,
        CancellationToken cancellationToken)
    {
        if (generation < 1)
            throw new CiliumPolicyException(
                "invalid_generation",
                "Revocation generation must be positive.");
        var actual = await store.GetAsync(selector.Namespace, selector.PolicyName, cancellationToken)
            .ConfigureAwait(false);
        return ObserveRevocation(selector, generation, actual);
    }

    /// <summary>Returns only the Cilium capabilities required by rules in the compiled intent.</summary>
    public static ImmutableHashSet<string> GetVerifiedCapabilities(CompiledEgressIntent intent)
    {
        var capabilities = ImmutableHashSet.CreateBuilder<string>(StringComparer.Ordinal);
        capabilities.Add(CiliumEgressCapabilities.L3L4);
        if (intent.Rules.Any(rule => rule.DestinationKind == NetworkEgressDestinationKind.Fqdn))
            capabilities.Add(CiliumEgressCapabilities.Fqdn);
        if (intent.Rules.Any(rule => rule.DestinationKind == NetworkEgressDestinationKind.Cidr))
            capabilities.Add(CiliumEgressCapabilities.Cidr);
        if (intent.Rules.Any(rule => rule.Purpose == NetworkEgressPurpose.DnsResolver))
            capabilities.Add(CiliumEgressCapabilities.Dns);
        return capabilities.ToImmutable();
    }

    /// <summary>Renders the compiled intent with owner labels, generation/hash annotations, and default-deny behavior.</summary>
    private CiliumNetworkPolicyDocument Render(
        EnvironmentEgressSelector selector,
        CompiledEgressIntent intent,
        long generation)
    {
        options.Validate();
        if (intent.RequiresL7Mediation)
            throw new CiliumPolicyException(
                "l7_provider_required",
                "Cilium L3/L4 cannot mediate public HTTPS or remote MCP requests at Layer 7.");
        var hash = EgressIntentCompiler.Hash(intent, selector);
        var labels = ImmutableDictionary.CreateRange(StringComparer.Ordinal,
        [
            new KeyValuePair<string, string>("app.kubernetes.io/managed-by", "agentweaver-environment"),
            new KeyValuePair<string, string>("agentweaver.dev/managed-environment", "true"),
            new KeyValuePair<string, string>("agentweaver.dev/managed-egress", "true"),
            new KeyValuePair<string, string>("agentweaver.dev/environment-id", selector.EnvironmentLabel),
            new KeyValuePair<string, string>("agentweaver.dev/environment-owner", selector.OwnerLabel),
        ]);
        var annotations = ImmutableDictionary.CreateRange(StringComparer.Ordinal,
        [
            new KeyValuePair<string, string>(IntentGenerationAnnotation, generation.ToString(
                System.Globalization.CultureInfo.InvariantCulture)),
            new KeyValuePair<string, string>(IntentHashAnnotation, hash),
            new KeyValuePair<string, string>(IntentRevokedAnnotation, "false"),
            new KeyValuePair<string, string>(
                "agentweaver.dev/egress-purposes",
                string.Join(",", intent.PurposeGroups.Select(group => group.Purpose.ToString()))),
        ]);
        var egress = ImmutableArray.CreateBuilder<CiliumEgressRuleDocument>();
        foreach (var group in intent.Rules
            .GroupBy(rule => (rule.Purpose, rule.DestinationKind, rule.Port, rule.Protocol))
            .OrderBy(group => group.Key.Purpose)
            .ThenBy(group => group.Key.DestinationKind)
            .ThenBy(group => group.Key.Port)
            .ThenBy(group => group.Key.Protocol))
        {
            var ports = ImmutableArray.Create(new CiliumPortRules(
                [
                    new CiliumPort(
                        group.Key.Port.ToString(System.Globalization.CultureInfo.InvariantCulture),
                        group.Key.Protocol.ToString().ToUpperInvariant())
                ],
                group.Key.Purpose == NetworkEgressPurpose.DnsResolver
                    ? new CiliumDnsRuleCollection([new CiliumDnsRule("*")])
                    : null));

            switch (group.Key.DestinationKind)
            {
                case NetworkEgressDestinationKind.Fqdn:
                    egress.Add(new CiliumEgressRuleDocument(
                        ToFqDns: group.Select(rule => rule.Destination)
                            .Distinct(StringComparer.Ordinal)
                            .Order(StringComparer.Ordinal)
                            .Select(ToFqdnSelector)
                            .ToImmutableArray(),
                        ToPorts: ports));
                    break;
                case NetworkEgressDestinationKind.Cidr:
                    egress.Add(new CiliumEgressRuleDocument(
                        ToCidrSet: group.Select(rule => new CiliumCidrSelector(rule.Destination))
                            .Distinct()
                            .OrderBy(rule => rule.Cidr, StringComparer.Ordinal)
                            .ToImmutableArray(),
                        ToPorts: ports));
                    break;
                case NetworkEgressDestinationKind.KubernetesService:
                    var selectors = group.Select(rule => rule.Destination)
                        .Distinct(StringComparer.Ordinal)
                        .Order(StringComparer.Ordinal)
                        .Select(ServiceSelector)
                        .ToImmutableArray();
                    egress.Add(new CiliumEgressRuleDocument(
                        ToEndpoints: selectors,
                        ToPorts: ports));
                    break;
                default:
                    throw new CiliumPolicyException(
                        "unexpressible_destination",
                        "The selected egress destination cannot be expressed by Cilium.");
            }
        }

        var policyEgress = egress.ToImmutable();
        ImmutableArray<CiliumEgressRuleDocument>? egressDeny = policyEgress.IsEmpty
            ? ImmutableArray.Create(new CiliumEgressRuleDocument())
            : null;
        return new CiliumNetworkPolicyDocument(
            "cilium.io/v2",
            "CiliumNetworkPolicy",
            new CiliumPolicyMetadata(
                selector.PolicyName,
                selector.Namespace,
                labels,
                annotations),
            new CiliumPolicySpec(
                new CiliumEndpointSelector(selector.MatchLabels),
                policyEgress,
                egressDeny,
                new CiliumDefaultDeny(Ingress: false, Egress: true)));
    }

    /// <summary>Creates a generation-pinned deny-all tombstone for this Environment selector.</summary>
    /// <remarks>The hash binds the selector and generation, so an older tombstone cannot verify as current.</remarks>
    private static CiliumNetworkPolicyDocument RenderRevocation(
        EnvironmentEgressSelector selector,
        long generation)
    {
        var generationText = generation.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var hashMaterial = string.Join('\n', "revoked", selector.Namespace, selector.EnvironmentLabel,
            selector.OwnerLabel, generationText);
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(hashMaterial))).ToLowerInvariant();
        var labels = ImmutableDictionary.CreateRange(StringComparer.Ordinal,
        [
            new KeyValuePair<string, string>("app.kubernetes.io/managed-by", "agentweaver-environment"),
            new KeyValuePair<string, string>("agentweaver.dev/managed-environment", "true"),
            new KeyValuePair<string, string>("agentweaver.dev/managed-egress", "true"),
            new KeyValuePair<string, string>("agentweaver.dev/environment-id", selector.EnvironmentLabel),
            new KeyValuePair<string, string>("agentweaver.dev/environment-owner", selector.OwnerLabel),
        ]);
        var annotations = ImmutableDictionary.CreateRange(StringComparer.Ordinal,
        [
            new KeyValuePair<string, string>(IntentGenerationAnnotation, generationText),
            new KeyValuePair<string, string>(IntentHashAnnotation, hash),
            new KeyValuePair<string, string>(IntentRevokedAnnotation, "true"),
            new KeyValuePair<string, string>("agentweaver.dev/egress-purposes", "revoked"),
        ]);
        return new CiliumNetworkPolicyDocument(
            "cilium.io/v2",
            "CiliumNetworkPolicy",
            new CiliumPolicyMetadata(
                selector.PolicyName,
                selector.Namespace,
                labels,
                annotations),
            new CiliumPolicySpec(
                new CiliumEndpointSelector(selector.MatchLabels),
                ImmutableArray<CiliumEgressRuleDocument>.Empty,
                ImmutableArray.Create(new CiliumEgressRuleDocument()),
                new CiliumDefaultDeny(Ingress: false, Egress: true)));
    }

    /// <summary>Verifies that a live policy is the exact owner-scoped revocation tombstone for the requested generation.</summary>
    private static CiliumPolicyObservation ObserveRevocation(
        EnvironmentEgressSelector selector,
        long generation,
        CiliumNetworkPolicyDocument? actual)
    {
        if (actual is null)
            return new(false, false, null, null, null, null, false);
        var expected = RenderRevocation(selector, generation);
        var actualGeneration = ReadIntentGeneration(actual);
        var actualHash = actual.Metadata.Annotations.GetValueOrDefault(IntentHashAnnotation);
        var verified = actualGeneration == generation &&
            actualHash == expected.Metadata.Annotations[IntentHashAnnotation] &&
            IsRevoked(actual) &&
            actual.Metadata.Namespace == selector.Namespace &&
            actual.Metadata.Name == selector.PolicyName &&
            HasOnlyExpectedRootFields(actual) &&
            LabelsMatch(selector, actual.Metadata.Labels) &&
            SameSpec(actual.Spec, expected.Spec);
        return new(
            true,
            verified,
            actualGeneration,
            actual.Metadata.Generation,
            actual.Metadata.ResourceVersion,
            actualHash,
            false,
            verified);
    }

    /// <summary>Checks the explicit revocation annotation on a stored policy object.</summary>
    private static bool IsRevoked(CiliumNetworkPolicyDocument policy) =>
        policy.Metadata.Annotations.GetValueOrDefault(IntentRevokedAnnotation) == "true";

    /// <summary>Resolves an admitted Kubernetes service to the exact configured namespace and pod labels.</summary>
    private CiliumEndpointSelector ServiceSelector(string service)
    {
        if (!options.EndpointSelectors.TryGetValue(service, out var labels))
            throw new CiliumPolicyException(
                "unconfigured_service_selector",
                $"Kubernetes egress service '{service}' has no exact platform-owned Cilium selector.");
        return new CiliumEndpointSelector(labels);
    }

    private static CiliumFqdnSelector ToFqdnSelector(string name) =>
        name.StartsWith("*.", StringComparison.Ordinal)
            ? new CiliumFqdnSelector(MatchPattern: name)
            : new CiliumFqdnSelector(MatchName: name);

    /// <summary>Rejects a live policy whose labels or namespace bind it to a different owner selector.</summary>
    private static void EnsureSameOwner(
        EnvironmentEgressSelector selector,
        CiliumNetworkPolicyDocument current)
    {
        if (!LabelsMatch(selector, current.Metadata.Labels) ||
            current.Metadata.Namespace != selector.Namespace ||
            current.Metadata.Name != selector.PolicyName)
            throw new CiliumPolicyException(
                "policy_owner_mismatch",
                "The existing Cilium policy is not owned by this environment selector.");
    }

    private static bool LabelsMatch(
        EnvironmentEgressSelector selector,
        ImmutableDictionary<string, string> labels) =>
        selector.MatchLabels.All(pair =>
            labels.TryGetValue(pair.Key, out var value) && value == pair.Value);

    /// <summary>Parses the positive intent generation from the policy annotation or fails closed.</summary>
    private static long ReadIntentGeneration(CiliumNetworkPolicyDocument policy)
    {
        var value = policy.Metadata.Annotations.GetValueOrDefault(IntentGenerationAnnotation);
        return long.TryParse(
            value,
            System.Globalization.NumberStyles.None,
            System.Globalization.CultureInfo.InvariantCulture,
            out var generation) && generation > 0
            ? generation
            : throw new CiliumPolicyException(
                "invalid_applied_generation",
                "The stored Cilium policy has no valid intent generation.");
    }

    /// <summary>Compares canonical policy specs so JSON property ordering does not affect idempotency checks.</summary>
    internal static bool SameSpec(CiliumPolicySpec left, CiliumPolicySpec right) =>
        string.Equals(CanonicalJson(left), CanonicalJson(right), StringComparison.Ordinal);

    /// <summary>Allows Kubernetes status data but rejects other fields outside the desired policy object.</summary>
    private static bool HasOnlyExpectedRootFields(CiliumNetworkPolicyDocument policy) =>
        policy.AdditionalProperties is null ||
        policy.AdditionalProperties.Keys.All(key => string.Equals(key, "status", StringComparison.Ordinal));

    private static string CanonicalJson<T>(T value)
    {
        using var document = JsonDocument.Parse(JsonSerializer.Serialize(value, JsonOptions));
        return Canonicalize(document.RootElement);
    }

    /// <summary>Sorts JSON object properties recursively while preserving array order for stable policy comparison.</summary>
    private static string Canonicalize(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.Object => "{" + string.Join(",", element.EnumerateObject()
            .OrderBy(property => property.Name, StringComparer.Ordinal)
            .Select(property => JsonSerializer.Serialize(property.Name) + ":" + Canonicalize(property.Value))) + "}",
        JsonValueKind.Array => "[" + string.Join(",", element.EnumerateArray().Select(Canonicalize)) + "]",
        _ => element.GetRawText()
    };
}

/// <summary>HTTP implementation of Cilium policy resource operations against the Kubernetes API.</summary>
public sealed class KubernetesCiliumPolicyResourceStore(HttpClient httpClient) : ICiliumPolicyResourceStore
{
    internal Uri? BaseAddress => httpClient.BaseAddress;
    private const string CollectionPath = "apis/cilium.io/v2/namespaces";
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    public string GetTargetId(string @namespace, string name)
    {
        _ = ItemPath(@namespace, name);
        var baseAddress = httpClient.BaseAddress;
        if (baseAddress is null || !baseAddress.IsAbsoluteUri || baseAddress.UserInfo.Length > 0 ||
            baseAddress.Query.Length > 0 || baseAddress.Fragment.Length > 0)
            throw new CiliumPolicyException(
                "provider_target_identity_unavailable",
                "The Kubernetes API origin is not a valid absolute URI.");
        var origin = baseAddress.GetComponents(
            UriComponents.SchemeAndServer | UriComponents.Path, UriFormat.UriEscaped).TrimEnd('/');
        var target = $"{origin}\n{@namespace}\n{name}";
        return "k8s:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(target))).ToLowerInvariant();
    }

    /// <summary>Reads the namespaced policy and returns null when Kubernetes reports that it is absent.</summary>
    public Task<CiliumNetworkPolicyDocument?> GetAsync(
        string @namespace,
        string name,
        CancellationToken cancellationToken) =>
        SendAsync(HttpMethod.Get, ItemPath(@namespace, name), null, cancellationToken, allowNotFound: true);

    /// <summary>Creates a policy and requires Kubernetes to return the stored object.</summary>
    public async Task<CiliumNetworkPolicyDocument> CreateAsync(
        CiliumNetworkPolicyDocument policy,
        CancellationToken cancellationToken)
    {
        var response = await SendAsync(HttpMethod.Post, NamespacePath(policy.Metadata.Namespace), policy,
            cancellationToken).ConfigureAwait(false);
        return response ?? throw new CiliumPolicyException(
            "kubernetes_api_invalid_response",
            "Kubernetes accepted Cilium policy creation without returning the applied object.");
    }

    /// <summary>Replaces a policy only when its resource version matches the version observed by the caller.</summary>
    public async Task<CiliumNetworkPolicyDocument> ReplaceAsync(
        CiliumNetworkPolicyDocument policy,
        string expectedResourceVersion,
        CancellationToken cancellationToken) =>
        await ReplaceAsync(policy, policy.Metadata.Uid ?? string.Empty, expectedResourceVersion, cancellationToken)
            .ConfigureAwait(false);

    internal static JsonSerializerOptions WireJsonOptions => JsonOptions;

    /// <summary>Sends pre-validated raw UTF-8 JSON bytes for a guarded reserved replacement without reserializing.</summary>
    internal async Task<CiliumNetworkPolicyDocument> ReplaceRawBytesAsync(
        string @namespace,
        string name,
        byte[] validatedJsonBytes,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Put, ItemPath(@namespace, name))
        {
            Content = new ByteArrayContent(validatedJsonBytes),
        };
        request.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
        using var response = await httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        RejectRedirect(response);
        if (!response.IsSuccessStatusCode)
            ThrowForStatus(response.StatusCode);
        try
        {
            return await response.Content.ReadFromJsonAsync<CiliumNetworkPolicyDocument>(
                    JsonOptions,
                    cancellationToken).ConfigureAwait(false) ??
                throw new CiliumPolicyException(
                    "kubernetes_api_invalid_response",
                    "Kubernetes returned an empty Cilium policy response.");
        }
        catch (JsonException)
        {
            throw new CiliumPolicyException(
                "kubernetes_api_invalid_response",
                "Kubernetes returned malformed Cilium policy JSON.");
        }
    }

    /// <summary>Sends a pre-validated raw JSON abort handoff marker PUT without typed deserialization.</summary>
    internal async Task PutRawMarkerAsync(
        string @namespace,
        string name,
        byte[] validatedMarkerJsonBytes,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Put, ItemPath(@namespace, name))
        {
            Content = new ByteArrayContent(validatedMarkerJsonBytes),
        };
        request.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
        using var response = await httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        RejectRedirect(response);
        if (!response.IsSuccessStatusCode)
            ThrowForStatus(response.StatusCode);
    }

    /// <summary>Reads the named Cilium policy as bounded raw JSON without typed projection.</summary>
    internal async Task<JsonElement?> GetRawAsync(
        string @namespace,
        string name,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, ItemPath(@namespace, name));
        using var response = await httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        RejectRedirect(response);
        if (response.StatusCode == HttpStatusCode.NotFound)
            return null;
        if (!response.IsSuccessStatusCode)
            ThrowForStatus(response.StatusCode);
        var bytes = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
        if (bytes.Length > KubernetesPlatformPolicyInventoryReader.MaxBytes)
            throw new CiliumPolicyException(
                "kubernetes_api_invalid_response",
                "Kubernetes returned an oversized Cilium policy response.");
        try
        {
            using var doc = PlatformPolicyDocumentGuard.ParseStrict(bytes, "kubernetes_api_invalid_response");
            return doc.RootElement.Clone();
        }
        catch (PlatformPolicyProofException)
        {
            throw new CiliumPolicyException(
                "kubernetes_api_invalid_response",
                "Kubernetes returned malformed Cilium policy JSON.");
        }
    }

    /// <summary>Replaces a policy only when both Kubernetes object identity fields match the observed object.</summary>
    public async Task<CiliumNetworkPolicyDocument> ReplaceAsync(
        CiliumNetworkPolicyDocument policy,
        string expectedUid,
        string expectedResourceVersion,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(expectedUid) || policy.Metadata.Uid != expectedUid)
            throw new CiliumPolicyException(
                "stale_object_uid",
                "Cilium policy replacement must use the observed Kubernetes object UID.");
        if (policy.Metadata.ResourceVersion != expectedResourceVersion)
            throw new CiliumPolicyException(
                "stale_resource_version",
                "Cilium policy replacement must use the observed Kubernetes resource version.");
        var response = await SendAsync(HttpMethod.Put,
            ItemPath(policy.Metadata.Namespace, policy.Metadata.Name), policy, cancellationToken)
            .ConfigureAwait(false);
        return response ?? throw new CiliumPolicyException(
            "kubernetes_api_invalid_response",
            "Kubernetes accepted Cilium policy replacement without returning the applied object.");
    }

    /// <summary>Deletes a policy with a Kubernetes resource-version precondition; absence is treated as complete.</summary>
    public async Task DeleteAsync(
        string @namespace,
        string name,
        string expectedResourceVersion,
        CancellationToken cancellationToken)
    {
        var request = new HttpRequestMessage(HttpMethod.Delete, ItemPath(@namespace, name))
        {
            Content = JsonContent.Create(new
            {
                apiVersion = "v1",
                kind = "DeleteOptions",
                preconditions = new { resourceVersion = expectedResourceVersion }
            })
        };
        using var response = await httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        RejectRedirect(response);
        if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.OK or
            HttpStatusCode.NoContent or HttpStatusCode.Accepted)
            return;
        ThrowForStatus(response.StatusCode);
    }

    /// <summary>Sends one Kubernetes API request, rejects redirects, and validates the returned policy JSON.</summary>
    private async Task<CiliumNetworkPolicyDocument?> SendAsync(
        HttpMethod method,
        string path,
        CiliumNetworkPolicyDocument? policy,
        CancellationToken cancellationToken,
        bool allowNotFound = false)
    {
        using var request = new HttpRequestMessage(method, path);
        if (policy is not null)
            request.Content = JsonContent.Create(policy, options: JsonOptions);
        using var response = await httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        RejectRedirect(response);
        if (allowNotFound && response.StatusCode == HttpStatusCode.NotFound)
            return null;
        if (!response.IsSuccessStatusCode)
            ThrowForStatus(response.StatusCode);
        try
        {
            return await response.Content.ReadFromJsonAsync<CiliumNetworkPolicyDocument>(
                    JsonOptions,
                    cancellationToken).ConfigureAwait(false) ??
                throw new CiliumPolicyException(
                    "kubernetes_api_invalid_response",
                    "Kubernetes returned an empty Cilium policy response.");
        }
        catch (JsonException)
        {
            throw new CiliumPolicyException(
                "kubernetes_api_invalid_response",
                "Kubernetes returned malformed Cilium policy JSON.");
        }
    }

    /// <summary>Maps Kubernetes conflict and failure statuses to stable Cilium policy error codes.</summary>
    private static void ThrowForStatus(HttpStatusCode statusCode) =>
        throw new CiliumPolicyException(
            statusCode == HttpStatusCode.Conflict ? "kubernetes_conflict" : "kubernetes_api_failure",
            $"Kubernetes Cilium policy operation failed with HTTP {(int)statusCode}.");

    /// <summary>Rejects redirects so authenticated Kubernetes requests cannot be forwarded to another endpoint.</summary>
    private static void RejectRedirect(HttpResponseMessage response)
    {
        if (EnvironmentHttpTransport.IsRedirect(response))
            throw new CiliumPolicyException(
                "kubernetes_redirect_rejected",
                "Kubernetes API redirects are not permitted for authenticated requests.");
    }

    private static string NamespacePath(string @namespace) =>
        $"{CollectionPath}/{Uri.EscapeDataString(@namespace)}/ciliumnetworkpolicies";

    private static string ItemPath(string @namespace, string name) =>
        $"{NamespacePath(@namespace)}/{Uri.EscapeDataString(name)}";
}
