using System.Collections.Immutable;
using System.Globalization;
using Agentweaver.Abstractions;
using Agentweaver.AgentRuntime;
using Agentweaver.Identity;

namespace Agentweaver.Environment;

internal sealed record CanonicalPlatformEgressPin(
    string PolicyId,
    long Revision,
    string ContentSha256,
    long? SourceEpoch = null,
    string? ReceiptId = null);

internal sealed record CanonicalPlatformEgressCeilingOptions(
    bool Enabled,
    CanonicalPlatformEgressPin? Pin)
{
    internal const string SectionName = "Environment:PlatformEgress";
    internal const string PinSectionName = SectionName + ":Pin";

    public static CanonicalPlatformEgressCeilingOptions Disabled { get; } = new(false, null);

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
            "SourceEpoch",
            "ReceiptId",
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

        long? sourceEpoch = null;
        var sourceEpochText = pinSection["SourceEpoch"];
        if (sourceEpochText is not null)
        {
            if (string.IsNullOrEmpty(sourceEpochText) ||
                !long.TryParse(sourceEpochText, NumberStyles.None, CultureInfo.InvariantCulture, out var parsedEpoch) ||
                parsedEpoch < 0)
                throw new InvalidOperationException(
                    "Environment:PlatformEgress:Pin:SourceEpoch must be a non-negative integer.");
            sourceEpoch = parsedEpoch;
        }

        var receiptId = pinSection["ReceiptId"];
        if (receiptId is not null && !PlatformPolicySourceHttpClient.IsValidReceiptId(receiptId))
            throw new InvalidOperationException(
                "Environment:PlatformEgress:Pin:ReceiptId must be a valid receipt identifier.");

        return new CanonicalPlatformEgressCeilingOptions(
            Enabled: true,
            Pin: new CanonicalPlatformEgressPin(policyId, revision, contentSha256!, sourceEpoch, receiptId));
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
            return await _client.ReadApprovedAsync(cancellationToken).ConfigureAwait(false);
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
    public static Task<CompiledEgressIntent> EvaluateAsync(
        CompiledEgressIntent intent,
        CanonicalPlatformEgressCeilingOptions ceilingOptions,
        CiliumPlatformEgressOptions? platformOptions,
        IPlatformPolicySourceReader? policySource,
        CancellationToken cancellationToken) =>
        EvaluateAsync(
            intent,
            firstStartOwner: null,
            ceilingOptions,
            platformOptions,
            policySource,
            cancellationToken);

    public static async Task<CompiledEgressIntent> EvaluateAsync(
        CompiledEgressIntent intent,
        RuntimeOwnerContext? firstStartOwner,
        CanonicalPlatformEgressCeilingOptions ceilingOptions,
        CiliumPlatformEgressOptions? platformOptions,
        IPlatformPolicySourceReader? policySource,
        CancellationToken cancellationToken)
    {
        var (effectiveIntent, _) = await EvaluateWithCeilingAsync(
            intent, firstStartOwner, ceilingOptions, platformOptions, policySource, cancellationToken)
            .ConfigureAwait(false);
        return effectiveIntent;
    }

    public static async Task VerifyPinnedApprovalAsync(
        CanonicalPlatformEgressCeilingOptions ceilingOptions,
        CiliumPlatformEgressOptions? platformOptions,
        IPlatformPolicySourceReader? policySource,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(ceilingOptions);
        if (!ceilingOptions.Enabled)
            return;
        _ = await ReadAndValidatePinnedCandidateAsync(
            ceilingOptions, platformOptions, policySource, cancellationToken).ConfigureAwait(false);
    }

    public static async Task<(CompiledEgressIntent Intent, SystemOnlyPolicyCeiling? SystemCeiling)> EvaluateWithCeilingAsync(
        CompiledEgressIntent intent,
        RuntimeOwnerContext? firstStartOwner,
        CanonicalPlatformEgressCeilingOptions ceilingOptions,
        CiliumPlatformEgressOptions? platformOptions,
        IPlatformPolicySourceReader? policySource,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(intent);
        ArgumentNullException.ThrowIfNull(ceilingOptions);
        if (!ceilingOptions.Enabled)
            return (intent, null);

        PlatformEgressDestination? projectedDestination = null;
        if (firstStartOwner is not null)
            projectedDestination = ProjectWorkloadModelDestination(firstStartOwner);

        var (candidate, deployHosts) = await ReadAndValidatePinnedCandidateAsync(
            ceilingOptions, platformOptions, policySource, cancellationToken).ConfigureAwait(false);

        var approvedSet = candidate.ApprovedDestinations.ToHashSet();
        var effectiveModelCeiling = deployHosts.ToHashSet();
        var effectiveIntent = firstStartOwner is null
            ? intent
            : ProjectFirstStartIntent(intent, projectedDestination, approvedSet, effectiveModelCeiling);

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

        var systemCeiling = SystemOnlyPolicyCeiling.Create(candidate.SystemDestinations);
        return (effectiveIntent, systemCeiling);
    }

    private static async Task<(PlatformEgressCompilationCandidate Candidate, ImmutableArray<PlatformEgressDestination> DeployHosts)>
        ReadAndValidatePinnedCandidateAsync(
            CanonicalPlatformEgressCeilingOptions ceilingOptions,
            CiliumPlatformEgressOptions? platformOptions,
            IPlatformPolicySourceReader? policySource,
            CancellationToken cancellationToken)
    {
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

        if (!string.Equals(observation.AdmissionState, "approved", StringComparison.Ordinal) ||
            observation.AdmissionCheckpoint is not { } observedEpoch ||
            observedEpoch < 0 ||
            !PlatformPolicySourceHttpClient.IsValidReceiptId(observation.ApprovalReceiptId))
            throw new CanonicalPlatformEgressCeilingException(
                "platform_policy_not_approved",
                "The Platform Policy observation is not an approved decision.");

        if (!string.Equals(observation.PolicyId, pin.PolicyId, StringComparison.Ordinal) ||
            observation.Revision != pin.Revision ||
            !string.Equals(observation.ContentSha256, pin.ContentSha256, StringComparison.Ordinal) ||
            (pin.SourceEpoch is { } expectedEpoch && observedEpoch != expectedEpoch) ||
            (pin.ReceiptId is { } expectedReceiptId &&
             !string.Equals(observation.ApprovalReceiptId, expectedReceiptId, StringComparison.Ordinal)))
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

        return (candidate, deployHosts);
    }

    internal static CompiledEgressIntent ProjectFirstStartIntent(
        CompiledEgressIntent runIntent,
        PlatformEgressDestination? projectedDestination,
        IReadOnlySet<PlatformEgressDestination> approvedSet,
        IReadOnlySet<PlatformEgressDestination> effectiveModelCeiling)
    {
        ArgumentNullException.ThrowIfNull(runIntent);
        ArgumentNullException.ThrowIfNull(approvedSet);
        ArgumentNullException.ThrowIfNull(effectiveModelCeiling);

        NetworkEgressRule? expectedModelRule = null;
        if (projectedDestination is { } directDestination)
        {
            if (!approvedSet.Contains(directDestination) || !effectiveModelCeiling.Contains(directDestination))
                throw new CanonicalPlatformEgressCeilingException(
                    "model_destination_outside_ceiling",
                    $"Workload model egress destination '{directDestination.Host}:{directDestination.Port}' is outside the approved policy and deployment ceiling.");

            expectedModelRule = new NetworkEgressRule(
                NetworkEgressPurpose.ModelEndpoint,
                NetworkEgressDestinationKind.Fqdn,
                directDestination.Host,
                directDestination.Port,
                EgressProtocol.Tcp);
            if (!runIntent.Rules.Contains(expectedModelRule))
                throw new CanonicalPlatformEgressCeilingException(
                    "workload_model_destination_not_admitted",
                    $"Workload model egress destination '{directDestination.Host}:{directDestination.Port}' is not in the admitted run intent.");
        }

        var projectedRules = runIntent.Rules
            .Where(rule => rule.Purpose != NetworkEgressPurpose.ModelEndpoint ||
                (expectedModelRule is not null && rule == expectedModelRule))
            .ToImmutableArray();

        if (projectedRules.Any(rule => rule.Purpose == NetworkEgressPurpose.DnsResolver) &&
            (!projectedRules.Contains(DnsRule(EgressProtocol.Tcp)) ||
             !projectedRules.Contains(DnsRule(EgressProtocol.Udp))))
            throw new CanonicalPlatformEgressCeilingException(
                "incomplete_dns",
                "DNS egress requires both TCP/53 and UDP/53 to kube-system/kube-dns.");

        if (projectedRules.Any(rule => rule.DestinationKind == NetworkEgressDestinationKind.Fqdn) &&
            (!projectedRules.Contains(DnsRule(EgressProtocol.Tcp)) ||
             !projectedRules.Contains(DnsRule(EgressProtocol.Udp))))
            throw new CanonicalPlatformEgressCeilingException(
                "missing_dns_resolver",
                "FQDN egress requires admitted TCP/53 and UDP/53 DNS resolver rules.");

        var projectedGroups = projectedRules
            .GroupBy(rule => rule.Purpose)
            .OrderBy(group => group.Key)
            .Select(group => new EgressPurposeGroup(group.Key, group.ToImmutableArray()))
            .ToImmutableArray();

        return runIntent with
        {
            Rules = projectedRules,
            PurposeGroups = projectedGroups,
            RequiresL7Mediation = projectedRules.Any(rule => rule.Purpose is
                NetworkEgressPurpose.RemoteMcp or NetworkEgressPurpose.PublicHttps),
        };
    }

    private static NetworkEgressRule DnsRule(EgressProtocol protocol) =>
        new(NetworkEgressPurpose.DnsResolver,
            NetworkEgressDestinationKind.KubernetesService,
            "kube-system/kube-dns",
            53,
            protocol);

    internal static PlatformEgressDestination? ProjectWorkloadModelDestination(RuntimeOwnerContext owner)
    {
        ArgumentNullException.ThrowIfNull(owner);
        try
        {
            RuntimeContractValidation.ValidateIdentifier(owner.ModelSelectionReference);
        }
        catch (RuntimeAuthorizationException)
        {
            throw new CanonicalPlatformEgressCeilingException(
                "workload_model_route_invalid",
                "The authenticated owner context has an invalid model selection reference.");
        }

        if (!ModelReasoningEfforts.IsSupported(owner.ReasoningEffort))
            throw new CanonicalPlatformEgressCeilingException(
                "workload_model_route_invalid",
                "The authenticated owner context has an unsupported reasoning effort.");

        if (owner.ModelSourceMode is null)
            throw new CanonicalPlatformEgressCeilingException(
                "workload_model_source_mode_missing",
                "The authenticated owner context is missing a model source mode.");

        if (!Enum.IsDefined(owner.ModelSourceMode.Value))
            throw new CanonicalPlatformEgressCeilingException(
                "workload_model_route_invalid",
                "The authenticated owner context has an invalid model source mode.");

        if (owner.ModelSourceMode.Value == ModelSourceMode.HostedCopilot)
        {
            if (owner.ProviderBindingRevision is not null ||
                owner.ModelCredentialReference is not null ||
                owner.ModelCredentialIdentity is not null ||
                owner.RuntimeRateCardAdmission is not null)
                throw new CanonicalPlatformEgressCeilingException(
                    "workload_model_route_mismatch",
                    "Hosted model routes must not carry direct BYOK provider or credential bindings.");

            if (owner.ModelConnectionId is { } connectionId)
            {
                if (connectionId == Guid.Empty ||
                    owner.ModelConnectionScope is not (ProjectAuthorityResourceType.Project or
                        ProjectAuthorityResourceType.Platform))
                    throw new CanonicalPlatformEgressCeilingException(
                        "workload_model_route_invalid",
                        "The authenticated owner context has an invalid hosted model connection.");
            }
            else if (owner.ModelConnectionScope is not null)
            {
                throw new CanonicalPlatformEgressCeilingException(
                    "workload_model_route_invalid",
                    "The authenticated owner context has a model connection scope without a connection identifier.");
            }

            if (owner.ModelBindingPin is { } hostedPin)
            {
                try
                {
                    RuntimeModelBindingsResolver.ValidatePin(hostedPin);
                }
                catch (RuntimeAuthorizationException)
                {
                    throw new CanonicalPlatformEgressCeilingException(
                        "workload_model_pin_invalid",
                        "The authenticated owner context has a malformed model binding pin.");
                }

                if (hostedPin.SourceMode != ModelSourceMode.HostedCopilot ||
                    !string.Equals(hostedPin.ModelSelectionReference, owner.ModelSelectionReference, StringComparison.Ordinal) ||
                    !string.Equals(hostedPin.ReasoningEffort, owner.ReasoningEffort, StringComparison.Ordinal))
                    throw new CanonicalPlatformEgressCeilingException(
                        "workload_model_pin_mismatch",
                        "The authenticated owner context model binding pin does not match the hosted workload route.");
            }

            return null;
        }

        if (owner.ModelConnectionId is not null || owner.ModelConnectionScope is not null)
            throw new CanonicalPlatformEgressCeilingException(
                "workload_model_route_mismatch",
                "Direct BYOK model routes must not carry a hosted model connection.");

        if (owner.ProviderBindingRevision is not { } providerBinding)
            throw new CanonicalPlatformEgressCeilingException(
                "workload_model_binding_missing",
                "Direct BYOK model routes require an owner-verified provider binding revision.");

        try
        {
            RuntimeModelBindingsResolver.ValidateProviderBinding(providerBinding);
        }
        catch (RuntimeAuthorizationException)
        {
            throw new CanonicalPlatformEgressCeilingException(
                "workload_model_binding_invalid",
                "The authenticated owner context carries an invalid provider binding revision.");
        }

        if (!string.Equals(providerBinding.ProviderId, owner.ModelSelectionReference, StringComparison.Ordinal) ||
            !providerBinding.ReasoningEfforts.Contains(owner.ReasoningEffort, StringComparer.Ordinal) ||
            (providerBinding.Scope == ModelProviderBindingScope.Project &&
                !string.Equals(providerBinding.ProjectId, owner.ProjectId, StringComparison.Ordinal)) ||
            owner.ModelCredentialReference != providerBinding.CredentialReference ||
            owner.ModelCredentialIdentity != providerBinding.CredentialIdentity)
            throw new CanonicalPlatformEgressCeilingException(
                "workload_model_binding_mismatch",
                "The authenticated owner context provider binding does not match the workload route or project.");

        if (owner.ModelBindingPin is not { } byokPin)
            throw new CanonicalPlatformEgressCeilingException(
                "workload_model_pin_missing",
                "Direct BYOK model routes require an immutable model binding pin.");

        try
        {
            RuntimeModelBindingsResolver.ValidatePin(byokPin);
        }
        catch (RuntimeAuthorizationException)
        {
            throw new CanonicalPlatformEgressCeilingException(
                "workload_model_pin_invalid",
                "The authenticated owner context has a malformed model binding pin.");
        }

        if (byokPin != RuntimeModelBindingsResolver.Pin(providerBinding, owner.ReasoningEffort))
            throw new CanonicalPlatformEgressCeilingException(
                "workload_model_pin_mismatch",
                "The authenticated owner context model binding pin does not match the provider binding revision.");

        if (owner.RuntimeRateCardAdmission is { } rateCardAdmission)
        {
            if (rateCardAdmission.CostBinding is not { } costBinding ||
                !RuntimeModelBindingsResolver.ProviderBindingsEqual(
                    rateCardAdmission.ProviderBindingRevision, providerBinding) ||
                rateCardAdmission.ModelBindingPin != byokPin ||
                costBinding.RuntimeByokIdentity !=
                    RuntimeByokCostBindingIdentity.From(byokPin, providerBinding) ||
                costBinding.MeterSource != SdkMeterSources.ByokTokens ||
                providerBinding.RateCardPin is not { } providerRateCardPin ||
                costBinding.RuntimeRateCardPin is not { } admittedRateCardPin ||
                costBinding.RateCard is null ||
                admittedRateCardPin.Provenance is null ||
                !string.Equals(admittedRateCardPin.RateCardId, providerRateCardPin.RateCardId, StringComparison.Ordinal) ||
                !string.Equals(admittedRateCardPin.RateCardVersion, providerRateCardPin.RateCardVersion, StringComparison.Ordinal) ||
                !string.Equals(admittedRateCardPin.ContentHash, providerRateCardPin.ContentHash, StringComparison.Ordinal))
                throw new CanonicalPlatformEgressCeilingException(
                    "workload_model_binding_mismatch",
                    "The authenticated owner context rate-card admission does not match the provider binding revision.");

            bool matchesPin;
            try
            {
                matchesPin = RuntimeRateCardReadContract.MatchesPin(
                    new(RuntimeRateCardReadContract.CurrentSchemaVersion,
                        costBinding.RateCard, admittedRateCardPin.Provenance),
                    providerRateCardPin);
            }
            catch (ArgumentException)
            {
                matchesPin = false;
            }

            if (!matchesPin)
                throw new CanonicalPlatformEgressCeilingException(
                    "workload_model_binding_mismatch",
                    "The authenticated owner context rate-card admission does not match the provider binding revision.");
        }

        if (!Uri.TryCreate(providerBinding.BaseUrl, UriKind.Absolute, out var baseUri) ||
            !string.Equals(baseUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
            baseUri.Port != PlatformEgressHostValidator.HttpsPort ||
            !string.IsNullOrEmpty(baseUri.UserInfo) ||
            !string.IsNullOrEmpty(baseUri.Query) ||
            !string.IsNullOrEmpty(baseUri.Fragment))
            throw new CanonicalPlatformEgressCeilingException(
                "workload_model_destination_invalid",
                "The direct BYOK provider endpoint must use HTTPS on port 443.");

        var host = baseUri.IdnHost.ToLowerInvariant();
        if (PlatformEgressHostValidator.Validate(host, PlatformEgressHostValidator.HttpsPort) is not null)
            throw new CanonicalPlatformEgressCeilingException(
                "workload_model_destination_invalid",
                "The direct BYOK provider endpoint host is not a valid egress destination.");

        return new PlatformEgressDestination(host, PlatformEgressHostValidator.HttpsPort);
    }
}
