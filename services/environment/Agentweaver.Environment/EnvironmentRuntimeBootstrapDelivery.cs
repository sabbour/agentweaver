using Agentweaver.Abstractions;
using Agentweaver.Identity;

namespace Agentweaver.Environment;

/// <summary>Owner service addresses used for runtime registration, configuration delivery, and event reads.</summary>
public sealed record EnvironmentRuntimeBootstrapDeliveryOptions(
    Uri OrchestratorOwnerAddress, Uri BrokerOwnerAddress)
{
    public Uri? EventsOwnerAddress { get; init; }
}

/// <summary>
/// Coordinates runtime host configuration and credential delivery with current registration and Sandbox placement.
/// </summary>
public sealed partial class EnvironmentRuntimeBootstrapDelivery(
    HttpClient client,
    EnvironmentRuntimeBootstrapDeliveryOptions options,
    EnvironmentRuntimePlacementReader placements,
    EnvironmentRuntimeBootstrapProfileRegistry profiles,
    TimeProvider timeProvider,
    IEnvironmentRuntimeResumeBootstrapStore? resumeBootstraps = null,
    IEnvironmentRuntimeBootstrapProfileReplacementStore? profileReplacements = null,
    IHttpClientFactory? httpClientFactory = null)
{
    public const string FirstActivationHttpClientName = "EnvironmentRuntimeFirstActivation";
    internal const string HostReadinessHttpClientName = "EnvironmentRuntimeHostReadiness";
    internal static readonly TimeSpan SharedTransportTimeout = TimeSpan.FromSeconds(20);
    internal static readonly TimeSpan FirstActivationTransportTimeout = TimeSpan.FromSeconds(600);
    internal static readonly TimeSpan HostReadinessRelayTimeout = TimeSpan.FromSeconds(30);

    private static readonly IReadOnlySet<string> HostNotReadyFailureCodes =
        new HashSet<string>(StringComparer.Ordinal)
        {
            "runtime_host_not_ready",
            "runtime_placement_not_ready"
        };

    private static readonly IReadOnlySet<string> CheckpointRecoveryActivationFailureCodes =
        new HashSet<string>(StringComparer.Ordinal)
        {
            "runtime_delivery_unavailable",
            "runtime_receiver_unavailable",
            "runtime_source_credential_unavailable",
            "runtime_configuration_conflict",
            "runtime_operation_conflict",
            "runtime_owner_unavailable",
            "runtime_owner_timeout"
        };

    private readonly RuntimeRegistrationHttpClient _owner = new(
        client, options.OrchestratorOwnerAddress);
    private readonly HttpClient _firstActivationClient =
        httpClientFactory?.CreateClient(FirstActivationHttpClientName) ?? client;
    private readonly HttpClient _hostReadinessClient =
        httpClientFactory?.CreateClient(HostReadinessHttpClientName) ?? client;

    /// <summary>
    /// Activates the current runtime host and validates its readiness receipt against current registration and placement.
    /// Resume activation additionally requires the exact accepted resume bootstrap request.
    /// </summary>
    public async Task<RuntimeHostReadinessReceipt> ActivateAsync(
        RuntimeHostConfigureRequest request, RuntimeActorAuthorization actor, CancellationToken cancellationToken)
    {
        if (request.ContractVersion != 1)
            throw new RuntimeAuthorizationException("runtime_configuration_invalid");
        if (request.ResumeBootstrap is { } resume)
        {
            resume.Validate();
            if (RuntimeContractValidation.RegistrationHash(resume.Registration) !=
                    RuntimeContractValidation.RegistrationHash(request.Registration) ||
                request.Configuration.ValueKind is not (System.Text.Json.JsonValueKind.Null or
                    System.Text.Json.JsonValueKind.Undefined))
                throw new RuntimeAuthorizationException("runtime_resume_configuration_caller_input_denied");
            await RequireCurrentResumeBootstrapAsync(resume, actor, cancellationToken).ConfigureAwait(false);
        }
        var registration = await ReadCurrentAsync(
            request.Registration.RuntimeInstanceId, actor, cancellationToken,
            request.CheckpointRecoveryOperationId)
            .ConfigureAwait(false);
        if (!RuntimeContractValidation.SameRegistration(registration, request.Registration))
            throw new RuntimeAuthorizationException("runtime_registration_stale");
        var placement = await ReadPlacementAsync(
            registration, actor, cancellationToken, request.CheckpointRecoveryOperationId).ConfigureAwait(false);
        if (request.McpServer is { IsValid: false } ||
            request.McpServer is not null && request.McpServer != placement.McpServer)
            throw new RuntimeAuthorizationException("runtime_mcp_server_binding_invalid");
        var endpoint = placement.ConfigureEndpoint;
        if (endpoint.AbsolutePath != "/runtime/v1/configure")
            throw new RuntimeAuthorizationException("runtime_configuration_version_unavailable");
        if (request.ResumeBootstrap is { } beforeDelivery)
            await RequireCurrentResumeBootstrapAsync(beforeDelivery, actor, cancellationToken).ConfigureAwait(false);
        var plainFirstActivation = IsPlainFirstActivation(request);
        RuntimeHostReadinessReceipt receipt;
        try
        {
            receipt = await SendToHostAsync<RuntimeHostReadinessReceipt>(
                placement,
                endpoint.AbsolutePath + "/activate", actor,
                request with { McpServer = placement.McpServer },
                cancellationToken,
                request.CheckpointRecoveryOperationId is null
                    ? null
                    : CheckpointRecoveryActivationFailureCodes,
                preserveServiceUnavailable: plainFirstActivation,
                hostClient: plainFirstActivation ? _firstActivationClient : null).ConfigureAwait(false);
        }
        catch (HttpRequestException failure)
            when (plainFirstActivation &&
                RuntimeOwnerHttpTransport.IsPreservedServiceUnavailable(failure))
        {
            throw new RuntimeHostActivationUnavailableException();
        }
        var currentPlacement = await ReadPlacementAsync(
            registration, actor, cancellationToken, request.CheckpointRecoveryOperationId).ConfigureAwait(false);
        var current = await ReadCurrentAsync(
            registration.RuntimeInstanceId, actor, cancellationToken, request.CheckpointRecoveryOperationId)
            .ConfigureAwait(false);
        if (!RuntimeContractValidation.SameRegistration(current, registration) || placement != currentPlacement ||
            receipt.ContractVersion != 1 || receipt.RuntimeInstanceId != registration.RuntimeInstanceId ||
            receipt.RegistrationRevision != registration.Revision ||
            receipt.ExecutionFence != registration.Binding.ExecutionFence || receipt.Image != registration.Binding.Image ||
            receipt.StartupPhases.IsDefault || receipt.StartupPhases.Length != 5 ||
            receipt.StartupPhases.Select(phase => phase.Phase).Distinct().Count() != 5 ||
            receipt.SourceGrant.Purpose != RuntimeCredentialPurpose.Observe ||
            receipt.SourceGrant.State != RuntimeCredentialState.Active ||
            receipt.SourceGrant.RuntimeInstanceId != registration.RuntimeInstanceId ||
            receipt.SourceGrant.RegistrationRevision != registration.Revision ||
            receipt.SourceGrant.ExpiresAt > registration.ExpiresAt || !actor.Bearer.IsUsable())
            throw new RuntimeAuthorizationException("runtime_activation_receipt_invalid");
        cancellationToken.ThrowIfCancellationRequested();
        // Resume authority can change while the Host call runs, so check the same request again.
        if (request.ResumeBootstrap is { } verifiedResume)
        {
            if (receipt.SourceGrant.ExpiresAt <= timeProvider.GetUtcNow())
                throw new RuntimeAuthorizationException("runtime_resume_source_grant_expired");
            (receipt.ResumeCache ?? throw new RuntimeAuthorizationException("runtime_resume_cache_receipt_missing"))
                .ValidateFor(verifiedResume);
            await RequireCurrentResumeBootstrapAsync(verifiedResume, actor, cancellationToken).ConfigureAwait(false);
        }
        return receipt;
    }

    internal static bool IsPlainFirstActivation(RuntimeHostConfigureRequest request) =>
        request.ResumeBootstrap is null &&
        request.ReplacementRecovery is null &&
        request.CheckpointRecoveryOperationId is null;

    /// <summary>Delivers a short-lived configuration credential only while its broker grant and placement remain current.</summary>
    public async Task<RuntimeBootstrapDeliveryReceipt> DeliverAsync(
        RuntimeBootstrapDeliveryRequest request,
        RuntimeActorAuthorization actor,
        CancellationToken cancellationToken)
    {
        RuntimeContractValidation.ValidateHash(request.ConfigurationHash);
        RuntimeContractValidation.ValidateHash(request.CredentialValue);
        if (request.OperationId == Guid.Empty || request.GrantId == Guid.Empty)
            throw new RuntimeAuthorizationException("runtime_delivery_invalid");
        var registration = await ReadCurrentAsync(
            request.RuntimeInstanceId, actor, cancellationToken, request.CheckpointRecoveryOperationId)
            .ConfigureAwait(false);
        using var lifetime = new CredentialLifetime(
            new SecretCredential(request.CredentialValue, request.CredentialExpiresAt, timeProvider));
        var proof = new RuntimeCredentialProof(
            request.GrantId, request.RuntimeInstanceId, 1, RuntimeCredentialPurpose.Configure,
            registration.Binding.ConfigureEndpoint, request.ConfigurationHash, lifetime.Credential)
        {
            CheckpointRecoveryOperationId = request.CheckpointRecoveryOperationId
        };
        var verifier = new RuntimePendingBootstrapHttpClient(client, options.BrokerOwnerAddress, actor);
        RequireGrant(await verifier.VerifyPendingBootstrapDeliveryAsync(
            proof, request.OperationId, cancellationToken).ConfigureAwait(false), registration);
        var placement = await ReadPlacementAsync(
            registration, actor, cancellationToken, request.CheckpointRecoveryOperationId).ConfigureAwait(false);
        var before = await ReadCurrentAsync(
            request.RuntimeInstanceId, actor, cancellationToken, request.CheckpointRecoveryOperationId)
            .ConfigureAwait(false);
        if (!RuntimeContractValidation.SameRegistration(before, registration))
            throw new RuntimeAuthorizationException("runtime_registration_stale");
        var endpoint = placement.ConfigureEndpoint;
        var receipt = await SendToHostAsync<RuntimeBootstrapDeliveryReceipt>(
            placement,
            endpoint.AbsolutePath, actor, request, cancellationToken).ConfigureAwait(false);
        // Recheck the grant and placement because either can change during the Host call.
        var currentPlacement = await ReadPlacementAsync(
            registration, actor, cancellationToken, request.CheckpointRecoveryOperationId).ConfigureAwait(false);
        RequireGrant(await verifier.VerifyPendingBootstrapDeliveryAsync(
            proof, request.OperationId, cancellationToken).ConfigureAwait(false), registration);
        var after = await ReadCurrentAsync(
            request.RuntimeInstanceId, actor, cancellationToken, request.CheckpointRecoveryOperationId)
            .ConfigureAwait(false);
        if (!RuntimeContractValidation.SameRegistration(after, registration) ||
            currentPlacement != placement || !lifetime.Credential.IsUsable())
            throw new RuntimeAuthorizationException("runtime_delivery_stale");
        var binding = registration.Binding;
        if (receipt.OperationId != request.OperationId || receipt.GrantId != request.GrantId ||
            receipt.RuntimeInstanceId != registration.RuntimeInstanceId ||
            receipt.RegistrationRevision != registration.Revision ||
            receipt.PlacementUid != binding.PlacementUid || receipt.PlacementGeneration != binding.PlacementGeneration ||
            receipt.ExecutionFence != binding.ExecutionFence ||
            receipt.EnvironmentCurrentFencingGeneration != binding.EnvironmentCurrentFencingGeneration ||
            receipt.EnvironmentProviderFencingGeneration != binding.EnvironmentProviderFencingGeneration ||
            receipt.ConfigurationHash != request.ConfigurationHash ||
            receipt.DeliveredAt > timeProvider.GetUtcNow() || receipt.DeliveredAt >= request.CredentialExpiresAt)
            throw new RuntimeAuthorizationException("runtime_delivery_binding_invalid");
        cancellationToken.ThrowIfCancellationRequested();
        return receipt;
    }

    /// <summary>Reads an active, unexpired registration and requires its actor credential to remain usable.</summary>
    private async Task<RuntimeRegistration> ReadCurrentAsync(
        Guid runtimeInstanceId, RuntimeActorAuthorization actor, CancellationToken token,
        Guid? checkpointRecoveryOperationId = null)
    {
        var registration = checkpointRecoveryOperationId is { } operationId
            ? await _owner.ReadCurrentForCheckpointRecoveryAsync(
                runtimeInstanceId, operationId, actor, token).ConfigureAwait(false)
            : await _owner.ReadCurrentAsync(runtimeInstanceId, actor, token).ConfigureAwait(false);
        if (registration.State != RuntimeRegistrationState.Active ||
            registration.ExpiresAt <= timeProvider.GetUtcNow() || !actor.Bearer.IsUsable())
            throw new RuntimeAuthorizationException("runtime_registration_unavailable");
        return registration;
    }

    /// <summary>Resolves and compares all current placement, lease, profile, image, and endpoint bindings.</summary>
    private async Task<EnvironmentRuntimeBootstrapContext> ReadPlacementAsync(
        RuntimeRegistration registration, RuntimeActorAuthorization actor, CancellationToken token,
        Guid? checkpointRecoveryOperationId = null,
        bool requireRuntimeEndpoint = false)
    {
        var binding = registration.Binding;
        var placement = (requireRuntimeEndpoint
            ? await placements.GetBootstrapContextWithEndpointAsync(
                actor, binding.ProjectId, binding.RunId, binding.SessionId, binding.EnvironmentId, binding.ProfileId,
                profiles, token, profileReplacements).ConfigureAwait(false)
            : await placements.GetBootstrapContextAsync(
                actor, binding.ProjectId, binding.RunId, binding.SessionId, binding.EnvironmentId, binding.ProfileId,
                profiles, token, profileReplacements, checkpointRecoveryOperationId).ConfigureAwait(false))
            ?? throw new RuntimeAuthorizationException("runtime_delivery_unavailable");
        if (placement.TenantId != binding.TenantId || placement.ProjectId != binding.ProjectId ||
            placement.RunId != binding.RunId || placement.EnvironmentId != binding.EnvironmentId ||
            placement.Resource.Seam != ProviderSeam.Sandbox ||
            placement.Resource.ProviderId != binding.PlacementProviderId ||
            placement.Resource.ResourceId != binding.PlacementUid ||
            placement.Resource.Generation != binding.PlacementGeneration ||
            placement.LifecycleGeneration != binding.EnvironmentLifecycleGeneration ||
            placement.LeaseRevision != binding.EnvironmentLeaseRevision ||
            placement.CurrentFencingGeneration != binding.EnvironmentCurrentFencingGeneration ||
            placement.ProviderFencingGeneration != binding.EnvironmentProviderFencingGeneration ||
            placement.LeaseExpiresAt != registration.ExpiresAt ||
            placement.ProfileId != binding.ProfileId ||
            placement.Image != binding.Image ||
            placement.ConfigureEndpoint != binding.ConfigureEndpoint ||
            placement.ObservationEndpoint != binding.ObservationEndpoint)
            throw new RuntimeAuthorizationException("runtime_placement_stale");
        return placement;
    }

    internal async Task<RuntimeHostReadinessReceipt> ReadHostReadinessAsync(
        Guid runtimeInstanceId,
        long revision,
        string expectedPodUid,
        RuntimeActorAuthorization actor,
        CancellationToken cancellationToken)
    {
        if (runtimeInstanceId == Guid.Empty || revision < 1 || string.IsNullOrWhiteSpace(expectedPodUid))
            throw new RuntimeAuthorizationException("runtime_start_readiness_stale");
        RuntimeContractValidation.ValidateIdentifier(expectedPodUid);

        using var relayTimer = new CancellationTokenSource(HostReadinessRelayTimeout, timeProvider);
        using var relayDeadline = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken, relayTimer.Token);
        var token = relayDeadline.Token;
        try
        {
            var registration = await ReadCurrentAsync(runtimeInstanceId, actor, token).ConfigureAwait(false);
            if (registration.Revision != revision)
                throw new RuntimeAuthorizationException("runtime_registration_stale");

            var placement = await ReadPlacementAsync(
                registration, actor, token, requireRuntimeEndpoint: true).ConfigureAwait(false);
            var (endpoint, configureEndpoint) = RequireVerifiedHostEndpoint(
                placement, registration, expectedPodUid);

            var receipt = await SendHostReadinessGetAsync(
                endpoint, configureEndpoint, actor, token).ConfigureAwait(false);

            var currentPlacement = await ReadPlacementAsync(
                registration, actor, token, requireRuntimeEndpoint: true).ConfigureAwait(false);
            var current = await ReadCurrentAsync(
                registration.RuntimeInstanceId, actor, token).ConfigureAwait(false);
            if (!RuntimeContractValidation.SameRegistration(current, registration) ||
                current.Revision != revision ||
                placement != currentPlacement ||
                currentPlacement.RuntimeEndpoint != endpoint ||
                currentPlacement.RuntimeEndpoint?.PodUid != expectedPodUid ||
                !actor.Bearer.IsUsable())
                throw new RuntimeAuthorizationException("runtime_placement_stale");
            token.ThrowIfCancellationRequested();
            return receipt;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new RuntimeAuthorizationException("runtime_owner_timeout");
        }
    }

    private static (SandboxRuntimeHttpsEndpoint Endpoint, Uri ConfigureEndpoint) RequireVerifiedHostEndpoint(
        EnvironmentRuntimeBootstrapContext placement,
        RuntimeRegistration registration,
        string expectedPodUid)
    {
        if (placement.RuntimeEndpoint is not { } endpoint)
            throw new RuntimeAuthorizationException("runtime_sandbox_endpoint_invalid");
        endpoint.Validate();
        var configureEndpoint = endpoint.ReceiverConfigureEndpoint
            ?? throw new RuntimeAuthorizationException("runtime_sandbox_endpoint_invalid");
        try
        {
            endpoint.ValidateForConfigureEndpoint(configureEndpoint);
        }
        catch (ArgumentException)
        {
            throw new RuntimeAuthorizationException("runtime_sandbox_endpoint_invalid");
        }
        if (placement.ConfigureEndpoint != configureEndpoint ||
            registration.Binding.ConfigureEndpoint != configureEndpoint)
            throw new RuntimeAuthorizationException("runtime_sandbox_endpoint_invalid");
        if (endpoint.PodUid != expectedPodUid)
            throw new RuntimeAuthorizationException("runtime_start_readiness_stale");
        return (endpoint, configureEndpoint);
    }

    private async Task<RuntimeHostReadinessReceipt> SendHostReadinessGetAsync(
        SandboxRuntimeHttpsEndpoint endpoint,
        Uri configureEndpoint,
        RuntimeActorAuthorization actor,
        CancellationToken cancellationToken)
    {
        var receiverOwner = RuntimeOwnerHttpTransport.RequireOwnerAddress(
            new Uri(configureEndpoint.GetLeftPart(UriPartial.Authority) + "/"));
        return await RuntimeOwnerHttpTransport.SendBoundedHostReadinessAsync<RuntimeHostReadinessReceipt>(
                _hostReadinessClient,
                receiverOwner,
                "/runtime/v1/readiness",
                actor,
                SessionMaterialValidation.MaximumBytes,
                cancellationToken,
                endpoint,
                HostNotReadyFailureCodes).ConfigureAwait(false)
            ?? throw new RuntimeAuthorizationException("runtime_host_unavailable");
    }

    /// <summary>Requires a broker grant to remain within the registration's revision and expiry bounds.</summary>
    private static void RequireGrant(RuntimeGrantReceipt grant, RuntimeRegistration registration)
    {
        if (grant.RegistrationRevision != registration.Revision || grant.ExpiresAt > registration.ExpiresAt)
            throw new RuntimeAuthorizationException("runtime_delivery_binding_invalid");
    }

    /// <summary>Invalidates the temporary runtime credential when the delivery scope exits.</summary>
    private sealed class CredentialLifetime(SecretCredential credential) : IDisposable
    {
        public SecretCredential Credential { get; } = credential;
        /// <summary>Invalidates the short-lived credential when the owning delivery scope is disposed.</summary>
        public void Dispose() => Credential.Invalidate();
    }
}

internal sealed class RuntimeHostActivationUnavailableException : Exception;
