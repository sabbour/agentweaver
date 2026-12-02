using System.Collections.Immutable;
using System.Globalization;
using Agentweaver.Abstractions;

namespace Agentweaver.Environment;

internal sealed record CanonicalPlatformEgressPin(
    string PolicyId,
    long Revision,
    string ContentSha256);

internal sealed record CanonicalPlatformEgressCeilingOptions(
    bool Enabled,
    CanonicalPlatformEgressPin? Pin)
{
    internal const string SectionName = "Environment:PlatformEgress";
    internal const string PinSectionName = SectionName + ":Pin";

    public static CanonicalPlatformEgressCeilingOptions Disabled { get; } = new(false, null);

    internal void EnsureWorkloadStartAllowed()
    {
        if (Enabled)
            throw new CiliumPolicyException(
                "canonical_egress_activation_required",
                "Canonical egress workload starts remain closed until guarded activation and live verification are implemented.");
    }

    internal static CanonicalPlatformEgressCeilingOptions Read(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var section = configuration.GetSection(SectionName);
        if (!section.Exists())
            return Disabled;

        var allowedKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "Mode",
            "Source",
            "Pin",
        };
        if (section.GetChildren().Any(child => !allowedKeys.Contains(child.Key)))
            throw new InvalidOperationException(
                "Environment:PlatformEgress contains an unsupported configuration key.");

        var modeValue = section["Mode"];
        if (modeValue is null)
        {
            if (configuration.GetSection(PinSectionName).Exists())
                throw new InvalidOperationException(
                    "Environment:PlatformEgress:Pin requires Environment:PlatformEgress:Mode=canonical.");
            return Disabled;
        }

        if (string.Equals(modeValue, "legacy", StringComparison.Ordinal))
        {
            if (configuration.GetSection(PinSectionName).Exists())
                throw new InvalidOperationException(
                    "Environment:PlatformEgress:Pin is not allowed when Environment:PlatformEgress:Mode=legacy.");
            return Disabled;
        }

        if (!string.Equals(modeValue, "canonical", StringComparison.Ordinal))
            throw new InvalidOperationException(
                "Environment:PlatformEgress:Mode must be 'legacy' or 'canonical'.");

        if (!PlatformPolicySourceClientTls.IsEnabled(configuration))
            throw new InvalidOperationException(
                "Environment:PlatformEgress:Source:Enabled must be true when Environment:PlatformEgress:Mode=canonical.");

        var pinSection = configuration.GetSection(PinSectionName);
        if (!pinSection.Exists())
            throw new InvalidOperationException(
                "Environment:PlatformEgress:Pin is required when Environment:PlatformEgress:Mode=canonical.");

        var allowedPinKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "PolicyId",
            "Revision",
            "ContentSha256",
        };
        if (pinSection.GetChildren().Any(child => !allowedPinKeys.Contains(child.Key)))
            throw new InvalidOperationException(
                "Environment:PlatformEgress:Pin contains an unsupported configuration key.");

        var policyId = pinSection["PolicyId"];
        if (string.IsNullOrEmpty(policyId) || !PlatformPolicySourceHttpClient.IsPolicyId(policyId))
            throw new InvalidOperationException(
                "Environment:PlatformEgress:Pin:PolicyId must be a valid policy identifier.");

        var revisionText = pinSection["Revision"];
        if (string.IsNullOrEmpty(revisionText) ||
            !long.TryParse(revisionText, NumberStyles.None, CultureInfo.InvariantCulture, out var revision) ||
            revision <= 0)
            throw new InvalidOperationException(
                "Environment:PlatformEgress:Pin:Revision must be a positive integer.");

        var contentSha256 = pinSection["ContentSha256"];
        if (!IsLowercaseSha256(contentSha256))
            throw new InvalidOperationException(
                "Environment:PlatformEgress:Pin:ContentSha256 must be 64 lowercase hexadecimal characters.");

        return new CanonicalPlatformEgressCeilingOptions(
            Enabled: true,
            Pin: new CanonicalPlatformEgressPin(policyId, revision, contentSha256!));
    }

    private static bool IsLowercaseSha256(string? value) =>
        value is { Length: 64 } &&
        value.All(character => character is (>= '0' and <= '9') or (>= 'a' and <= 'f'));
}

internal interface ICanonicalPlatformPolicySourceReader : IPlatformPolicySourceReader;

internal sealed class SerializedCanonicalPlatformPolicySourceReader(
    Uri projectsBaseAddress,
    PlatformPolicySourceClientTlsIdentity tlsIdentity) : ICanonicalPlatformPolicySourceReader, IDisposable
{
    private readonly PlatformPolicySourceHttpClient _client = new(projectsBaseAddress, tlsIdentity);
    private readonly SemaphoreSlim _gate = new(1, 1);

    public async Task<PlatformPolicySourceReadResult> ReadAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await _client.ReadAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Dispose() => _gate.Dispose();
}

internal sealed class CanonicalPlatformEgressCeilingException(
    string code,
    string message,
    bool sourceUnavailable = false) : Exception(message)
{
    public string Code { get; } = code;
    public bool SourceUnavailable { get; } = sourceUnavailable;
}

internal static class CanonicalPlatformEgressCeilingEvaluator
{
    public static async Task EvaluateAsync(
        CompiledEgressIntent intent,
        CanonicalPlatformEgressCeilingOptions ceilingOptions,
        CiliumPlatformEgressOptions? platformOptions,
        IPlatformPolicySourceReader? policySource,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(intent);
        ArgumentNullException.ThrowIfNull(ceilingOptions);
        if (!ceilingOptions.Enabled)
            return;

        if (ceilingOptions.Pin is not { } pin || platformOptions is null || policySource is null)
            throw new CanonicalPlatformEgressCeilingException(
                "platform_policy_ceiling_unconfigured",
                "Canonical platform egress ceiling dependencies are not configured.",
                sourceUnavailable: true);

        PlatformPolicySourceReadResult read;
        try
        {
            read = await policySource.ReadAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            throw new CanonicalPlatformEgressCeilingException(
                "policy_source_unavailable",
                "The authoritative Platform Policy source is unavailable.",
                sourceUnavailable: true);
        }

        if (!read.IsSuccess || read.Observation is not { } observation)
            throw new CanonicalPlatformEgressCeilingException(
                read.FailureCode ?? "policy_source_unavailable",
                $"The authoritative Platform Policy source is unavailable ({read.FailureCode ?? "unavailable"}).",
                sourceUnavailable: true);

        if (!string.Equals(observation.PolicyId, pin.PolicyId, StringComparison.Ordinal) ||
            observation.Revision != pin.Revision ||
            !string.Equals(observation.ContentSha256, pin.ContentSha256, StringComparison.Ordinal))
            throw new CanonicalPlatformEgressCeilingException(
                "platform_policy_pin_mismatch",
                "The current Platform Policy head does not match the approved pin.");

        // Compile the unadmitted candidate directly so deploy-time hosts are not treated as policy approval.
        var candidateResult = PlatformPolicyCompilationHelper.CompileCandidate(
            observation.Artifact,
            observation.SourceId,
            observation.SourceRevision);
        if (!candidateResult.IsSuccess || candidateResult.Candidate is not { } candidate)
            throw new CanonicalPlatformEgressCeilingException(
                "platform_policy_ceiling_invalid",
                $"The pinned Platform Policy artifact could not be compiled ({candidateResult.Failure?.Code ?? "invalid"}).");

        if (candidate.Mode != PlatformEgressMode.Allowlist)
            throw new CanonicalPlatformEgressCeilingException(
                "platform_policy_ceiling_mode_unsupported",
                "Canonical fresh-install ceiling requires an Allowlist Platform Policy.");

        if (candidate.SystemDestinations.IsDefaultOrEmpty)
            throw new CanonicalPlatformEgressCeilingException(
                "platform_policy_ceiling_invalid",
                "The pinned Platform Policy artifact is missing its System destination catalog.");

        ImmutableArray<PlatformEgressDestination> deployHosts;
        try
        {
            deployHosts = platformOptions.ValidatedDeployTimeModelHosts();
        }
        catch (ArgumentException exception)
        {
            throw new CanonicalPlatformEgressCeilingException(
                "deploy_model_host_invalid",
                exception.Message);
        }

        var approvedSet = candidate.ApprovedDestinations.ToHashSet();
        foreach (var host in deployHosts)
        {
            if (!approvedSet.Contains(host))
                throw new CanonicalPlatformEgressCeilingException(
                    "deploy_model_host_outside_policy",
                    $"Configured deployment model host '{host.Host}:{host.Port}' is outside the approved Platform Policy ceiling.");
        }

        var effectiveModelCeiling = deployHosts.ToHashSet();
        var hasNonSystemGrant = false;
        foreach (var rule in intent.Rules)
        {
            switch (rule.Purpose)
            {
                case NetworkEgressPurpose.DnsResolver:
                    if (rule.DestinationKind != NetworkEgressDestinationKind.KubernetesService ||
                        !string.Equals(rule.Destination, "kube-system/kube-dns", StringComparison.Ordinal) ||
                        rule.Port != 53 ||
                        rule.Protocol is not (EgressProtocol.Tcp or EgressProtocol.Udp))
                        throw new CanonicalPlatformEgressCeilingException(
                            "unsupported_egress_rule_for_ceiling",
                            "DNS resolver rules must target kube-system/kube-dns on port 53.");
                    break;

                case NetworkEgressPurpose.ControlPlane:
                    if (rule.DestinationKind != NetworkEgressDestinationKind.KubernetesService)
                        throw new CanonicalPlatformEgressCeilingException(
                            "unsupported_egress_rule_for_ceiling",
                            "Control-plane egress rules under the canonical ceiling must target Kubernetes services.");
                    break;

                case NetworkEgressPurpose.ModelEndpoint:
                    if (rule.DestinationKind != NetworkEgressDestinationKind.Fqdn ||
                        rule.Port != PlatformEgressHostValidator.HttpsPort ||
                        rule.Protocol != EgressProtocol.Tcp ||
                        rule.Destination.Contains('*', StringComparison.Ordinal) ||
                        PlatformEgressHostValidator.Validate(rule.Destination, rule.Port) is not null)
                        throw new CanonicalPlatformEgressCeilingException(
                            "unsupported_egress_rule_for_ceiling",
                            $"Model egress rule '{rule.Destination}:{rule.Port}' cannot be represented safely as an exact TCP/443 host.");

                    if (!effectiveModelCeiling.Contains(new PlatformEgressDestination(rule.Destination, rule.Port)))
                        throw new CanonicalPlatformEgressCeilingException(
                            "model_destination_outside_ceiling",
                            $"Model egress destination '{rule.Destination}:{rule.Port}' is outside the approved policy and deployment ceiling.");
                    hasNonSystemGrant = true;
                    break;

                default:
                    throw new CanonicalPlatformEgressCeilingException(
                        "unsupported_egress_rule_for_ceiling",
                        $"Egress purpose '{rule.Purpose}' is not permitted under the canonical fresh-install ceiling.");
            }
        }

        if (hasNonSystemGrant)
            throw new CanonicalPlatformEgressCeilingException(
                "canonical_non_system_grant_unverified",
                "Canonical non-System egress grant writes are refused until scoped private-range protection and guarded activation are verified.");
    }
}
