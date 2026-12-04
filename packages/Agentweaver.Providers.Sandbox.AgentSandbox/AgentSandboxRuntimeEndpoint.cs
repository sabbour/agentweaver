using System.Text.Json;
using Agentweaver.Abstractions;

namespace Agentweaver.Providers.Sandbox.AgentSandbox;

/// <summary>
/// Resolves the verified in-cluster AgentHost endpoint from the exact Sandbox, Pod, and service resources.
/// </summary>
public sealed partial class AgentSandboxProvider
{
    /// <summary>
    /// Reads and validates the HTTPS endpoint only when the caller's pinned profile enables AgentHost.
    /// </summary>
    /// <param name="sandbox">The Sandbox resource that owns the workload.</param>
    /// <param name="pod">The Pod whose identity and address are being verified.</param>
    /// <param name="namespace">Kubernetes namespace containing the resources.</param>
    /// <param name="options">The pinned provider options and AgentHost profile.</param>
    /// <param name="cancellationToken">Cancels Kubernetes reads.</param>
    /// <returns>A validated endpoint, whether the exact Pod has no IP yet, and the Service selector labels.</returns>
    /// <exception cref="SandboxProviderException">The profile, service, selector, or endpoint configuration is unavailable or invalid.</exception>
    private async Task<(SandboxRuntimeHttpsEndpoint Endpoint, bool AddressPending, IReadOnlyDictionary<string, string> ServiceSelector)> ReadRuntimeEndpointAsync(
        JsonElement sandbox,
        JsonElement pod,
        string @namespace,
        AgentSandboxOptions options,
        CancellationToken cancellationToken)
    {
        if (options.AgentHost is null)
            throw RuntimeEndpointUnavailable();
        var serviceName = ReadOptionalString(sandbox, "status", "service");
        var fqdn = ReadOptionalString(sandbox, "status", "serviceFQDN");
        var podAddress = ReadPodAddress(pod);
        if (string.IsNullOrWhiteSpace(serviceName) || string.IsNullOrWhiteSpace(fqdn) ||
            serviceName.Length > 63 ||
            serviceName.Split('.').Any(label => !IsRuntimeDnsLabel(label)) ||
            fqdn.Length > 253 ||
            !fqdn.StartsWith($"{serviceName}.{@namespace}.svc.", StringComparison.Ordinal) ||
            fqdn.Split('.').Any(label => !IsRuntimeDnsLabel(label)))
            throw RuntimeEndpointUnavailable();
        var service = await _client.GetAsync(
            string.Empty, "services", @namespace, serviceName, cancellationToken).ConfigureAwait(false)
            ?? throw RuntimeEndpointUnavailable();
        var metadata = RequiredObject(service, "metadata");
        var sandboxUid = RequiredString(RequiredObject(sandbox, "metadata"), "uid");
        var podUid = RequiredString(RequiredObject(pod, "metadata"), "uid");
        var spec = RequiredObject(service, "spec");
        var selector = ReadStringDictionary(spec, "selector");
        var owners = RequiredArray(metadata, "ownerReferences");
        var ports = RequiredArray(spec, "ports");
        if (RequiredString(metadata, "name") != serviceName ||
            RequiredString(metadata, "namespace") != @namespace ||
            metadata.TryGetProperty("deletionTimestamp", out var deleted) &&
                deleted.ValueKind != JsonValueKind.Null ||
            ReadOptionalString(spec, "type") != "ClusterIP" ||
            ports.GetArrayLength() != 1 ||
            !IsAgentHostServicePort(ports[0]) ||
            !owners.EnumerateArray().Any(owner =>
                ReadOptionalString(owner, "kind") == "Sandbox" &&
                ReadOptionalString(owner, "uid") == sandboxUid &&
                TryGetBoolean(owner, "controller", out var controller) && controller) ||
            selector.Count == 0 ||
            selector.Any(pair => !ReadLabels(pod).TryGetValue(pair.Key, out var value) || value != pair.Value))
            throw RuntimeEndpointUnavailable();
        var selectedPods = await _client.ListAsync(
            string.Empty, "pods", @namespace, selector, cancellationToken).ConfigureAwait(false);
        if (selectedPods.Count != 1 ||
            RequiredString(RequiredObject(selectedPods[0], "metadata"), "uid") != podUid)
            throw RuntimeEndpointUnavailable();
        var selectedAddress = ReadPodAddress(selectedPods[0]);
        if (!string.IsNullOrEmpty(podAddress) && selectedAddress != podAddress)
            throw RuntimeEndpointUnavailable();
        try
        {
            var address = new Uri($"https://{fqdn}:8443/");
            var configureEndpoint = await ReadReceiverConfigureEndpointAsync(
                @namespace, options.AgentHost, cancellationToken).ConfigureAwait(false);
            var serviceUid = RequiredString(metadata, "uid");
            var addressPending = string.IsNullOrEmpty(podAddress);
            // Validate receiver configuration without exposing the placeholder as a placement endpoint.
            var endpoint = new SandboxRuntimeHttpsEndpoint(
                address, addressPending ? (string.IsNullOrEmpty(selectedAddress) ? "192.0.2.1" : selectedAddress) : podAddress!,
                podUid, serviceUid)
            {
                ReceiverConfigureEndpoint = configureEndpoint
            };
            return (endpoint.ValidateForConfigureEndpoint(configureEndpoint), addressPending, selector);
        }
        catch (ArgumentException exception)
        {
            throw new SandboxProviderException(
                "sandbox_runtime_endpoint_invalid", exception.Message, effectMayHaveApplied: false, exception);
        }
    }

    private static string? ReadPodAddress(JsonElement pod)
    {
        if (!pod.TryGetProperty("status", out var status) || status.ValueKind == JsonValueKind.Null)
            return null;
        if (status.ValueKind != JsonValueKind.Object)
            throw RuntimeEndpointUnavailable();
        if (!status.TryGetProperty("podIP", out var address) || address.ValueKind == JsonValueKind.Null)
            return null;
        if (address.ValueKind != JsonValueKind.String)
            throw RuntimeEndpointUnavailable();
        return address.GetString();
    }

    /// <summary>Returns true only for a port named https on TCP 8443 whose target is https or 8443; otherwise false. A malformed non-object port can throw.</summary>
    private static bool IsAgentHostServicePort(JsonElement port) =>
        ReadOptionalString(port, "name") == "https" &&
        TryGetInt64(port, "port", out var servicePort) &&
        servicePort == 8443 &&
        ReadOptionalString(port, "protocol") == "TCP" &&
        (ReadOptionalString(port, "targetPort") == "https" ||
         TryGetInt64(port, "targetPort", out var targetPort) && targetPort == 8443);

    /// <summary>Returns true for a 1-to-63 character lower-case ASCII DNS label that starts and ends with a letter or digit; otherwise false. Null input throws.</summary>
    private static bool IsRuntimeDnsLabel(string label) =>
        label.Length is > 0 and <= 63 &&
        label[0] is >= 'a' and <= 'z' or >= '0' and <= '9' &&
        label[^1] is >= 'a' and <= 'z' or >= '0' and <= '9' &&
        label.All(character => character is >= 'a' and <= 'z' or >= '0' and <= '9' or '-');

    /// <summary>
    /// Reads the immutable AgentHost configuration and requires its configure endpoint and audience to agree.
    /// </summary>
    private async Task<Uri> ReadReceiverConfigureEndpointAsync(
        string @namespace, AgentSandboxOptions.AgentSandboxAgentHostProfile? host,
        CancellationToken cancellationToken)
    {
        if (host is null)
            throw RuntimeEndpointUnavailable();
        var configMap = await _client.GetAsync(
            string.Empty, "configmaps", @namespace, host.ConfigurationMapName, cancellationToken)
            .ConfigureAwait(false);
        if (configMap is null ||
            ReadOptionalString(configMap.Value, "metadata", "name") != host.ConfigurationMapName ||
            ReadOptionalString(configMap.Value, "metadata", "namespace") != @namespace ||
            !TryGetBoolean(configMap.Value, "immutable", out var immutable) || !immutable)
            throw RuntimeEndpointUnavailable();

        var appSettings = ReadOptionalString(configMap.Value, "data", "appsettings.json")
            ?? throw RuntimeEndpointUnavailable();
        try
        {
            using var document = JsonDocument.Parse(appSettings);
            var root = document.RootElement;
            var configure = ReadOptionalString(root, "AgentHost", "ConfigureEndpoint");
            var audience = ReadOptionalString(root, "AgentHost", "Authentication", "Audience");
            if (!Uri.TryCreate(configure, UriKind.Absolute, out var configureEndpoint) ||
                configureEndpoint.Scheme != Uri.UriSchemeHttps ||
                !string.IsNullOrEmpty(configureEndpoint.UserInfo) ||
                !string.IsNullOrEmpty(configureEndpoint.Fragment) ||
                !string.IsNullOrEmpty(configureEndpoint.Query) ||
                configureEndpoint.AbsolutePath != "/runtime/v1/configure" ||
                !Uri.TryCreate(audience, UriKind.Absolute, out var audienceEndpoint) ||
                audienceEndpoint.Scheme != Uri.UriSchemeHttps ||
                !string.IsNullOrEmpty(audienceEndpoint.UserInfo) ||
                !string.IsNullOrEmpty(audienceEndpoint.Fragment) ||
                !string.IsNullOrEmpty(audienceEndpoint.Query))
                throw RuntimeEndpointUnavailable();
            return configureEndpoint;
        }
        catch (JsonException exception)
        {
            throw new SandboxProviderException(
                "sandbox_runtime_configuration_invalid",
                "The immutable AgentHost configuration is invalid.",
                effectMayHaveApplied: false,
                exception);
        }
    }

    /// <summary>Creates the fail-closed error used when the exact runtime endpoint cannot be established.</summary>
    private static SandboxProviderException RuntimeEndpointUnavailable() =>
        new("sandbox_runtime_endpoint_unavailable",
            "The exact Sandbox Pod and its owned HTTPS service are not available.", effectMayHaveApplied: false);
}
