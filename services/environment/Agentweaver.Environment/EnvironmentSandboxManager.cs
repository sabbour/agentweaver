using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Agentweaver.Abstractions;
using Agentweaver.Identity;
using Agentweaver.Providers;
using Agentweaver.Providers.Sandbox.AgentSandbox;
using Agentweaver.Providers.Storage.AzureFiles;
using Npgsql;

namespace Agentweaver.Environment;

/// <summary>Input for provisioning a Sandbox against a workspace-volume and verified network-policy generation.</summary>
public sealed record SandboxProvisionApiRequest(
    string VolumeId,
    long VolumeResourceGeneration,
    long DataGeneration,
    string MountPath,
    bool ReadOnly,
    long NetworkPolicyGeneration,
    string IdempotencyKey)
{
    /// <summary>Exact Core invocation expected for this P1-specific Sandbox provider creation.</summary>
    public P1InvocationBindingExpectation? P1Binding { get; init; }

    /// <summary>
    /// Rejects invalid request identity and generations before lease reservation; mount validity is checked
    /// during attachment negotiation.
    /// </summary>
    public SandboxProvisionApiRequest Validate()
    {
        _ = new WorkspaceVolumeReference("project", VolumeId, VolumeResourceGeneration).Validate();
        P1Binding?.Validate();
        if (DataGeneration < 0 || NetworkPolicyGeneration < 1 ||
            string.IsNullOrWhiteSpace(IdempotencyKey) ||
            IdempotencyKey.Length > 128 ||
            IdempotencyKey.Any(char.IsControl))
            throw new ArgumentException("The Sandbox provision request is invalid.");
        return this;
    }
}

/// <summary>Input for abandoning a Sandbox at an exact resource and provider-fencing generation.</summary>
public sealed record SandboxAbandonApiRequest(
    long ResourceGeneration,
    long ProviderFencingGeneration,
    string IdempotencyKey)
{
    /// <summary>Requires positive resource and fence generations and a bounded idempotency key.</summary>
    public SandboxAbandonApiRequest Validate()
    {
        if (ResourceGeneration < 1 || ProviderFencingGeneration < 1 ||
            string.IsNullOrWhiteSpace(IdempotencyKey) ||
            IdempotencyKey.Length > 128 ||
            IdempotencyKey.Any(char.IsControl))
            throw new ArgumentException("The Sandbox abandonment request is invalid.");
        return this;
    }
}

/// <summary>Summarizes Sandbox lifecycle state, placement evidence, and whether it is ready for dispatch.</summary>
public sealed record EnvironmentSandboxResult(
    Guid OperationId,
    SandboxLeaseState State,
    long ResourceGeneration,
    long ProviderFencingGeneration,
    long CurrentFencingGeneration,
    ProviderResourceRef? Resource,
    SandboxEndpointReference? Endpoint,
    SandboxPlacementReference? Placement,
    ImmutableArray<SandboxStartupPhaseObservation> StartupPhases,
    SandboxRetirementReason? RetirementReason,
    SandboxObservationSummary? Observation,
    bool ReadyForDispatch)
{
    [JsonIgnore]
    internal bool AllowInitialSandboxStatusObservation { get; init; }
}

/// <summary>Current owner-scoped Sandbox placement projected for runtime and workspace consumers.</summary>
public sealed record EnvironmentSandboxPlacementProjectionV1(
    int ContractVersion,
    string TenantId,
    string ProjectId,
    string RunId,
    string EnvironmentId,
    long LifecycleGeneration,
    long CurrentFencingGeneration,
    long ProviderFencingGeneration,
    long LeaseRevision,
    DateTimeOffset LeaseExpiresAt,
    bool IsCurrent,
    SandboxLeaseState State,
    ProviderResourceRef Resource,
    SandboxEndpointReference Endpoint,
    SandboxPlacementReference Placement)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SandboxImageIdentity? Image { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public EnvironmentRuntimeReadinessEvidence? RuntimeReadiness { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public EnvironmentRuntimeWorkspaceEvidence? RuntimeWorkspace { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public EnvironmentSandboxConsumerPinV1? ProviderPin { get; init; }
    [JsonIgnore]
    public RuntimeWorkspaceResumeRequest? RuntimeResume { get; init; }
}

/// <summary>Pins the Sandbox provider registration, resource generation, and negotiated capabilities.</summary>
public sealed record EnvironmentSandboxConsumerPinV1(
    int ContractVersion,
    string ProviderId,
    string AdapterVersion,
    int OptionsSchemaVersion,
    string OptionsRevision,
    ProviderResourceRef Resource,
    ImmutableHashSet<string> NegotiatedCapabilities);

/// <summary>Host startup observations and budgets used to determine runtime readiness for a placement.</summary>
public sealed record EnvironmentRuntimeReadinessEvidence(
    DateTimeOffset LeaseCreatedAt,
    SandboxObservation Observation,
    SandboxStartupTimeBudgets StartupBudgets,
    string WorkspaceMountPath)
{
    [JsonIgnore]
    internal bool RequiresPinnedHostRoute { get; init; }
}

/// <summary>Persisted workspace attachment negotiation and its volume transition revision.</summary>
public sealed record EnvironmentRuntimeWorkspaceEvidence(
    WorkspaceVolumeAttachmentNegotiation Workspace,
    long TransitionRevision);

/// <summary>
/// Coordinates Sandbox provider operations with lifecycle, workspace, egress, and lease state.
/// A provider result is exposed as current only after owner and generation checks succeed.
/// </summary>
public sealed class EnvironmentSandboxManager(
    IProjectsConfigClient projects,
    IEnvironmentLifecycleStore lifecycleStore,
    ISandboxLeaseStore leaseStore,
    ISandboxProvider sandboxProvider,
    AgentSandboxOptions sandboxOptions,
    KubernetesAgentSandboxClient kubernetesClient,
    CiliumEgressProviderOptions ciliumOptions,
    EnvironmentEgressManager egressManager,
    EnvironmentRuntimeSuspendReleaseAuthority? suspendReleaseAuthority = null,
    TimeProvider? timeProvider = null,
    IEnvironmentP1InvocationBindingReader? p1BindingReader = null,
    IEnvironmentEgressAuditStore? egressAuditStore = null,
    Func<SandboxDescribeRequest, CancellationToken,
        Task<(SandboxObservation Observation, string? SandboxUid, string? PodUid, bool Reobserve)>>?
        firstStartObserver = null)
{
    private static readonly JsonSerializerOptions JsonOptions = CreateJsonOptions();
    internal TimeSpan StartupPollInterval => TimeSpan.FromMilliseconds(sandboxOptions.PollIntervalMilliseconds);

    /// <summary>Authorizes and provisions the current Sandbox for one project run and Environment.</summary>
    public Task<EnvironmentSandboxResult> ProvisionAsync(
        CurrentCallerRequest caller,
        string projectId,
        string runId,
        string environmentId,
        SandboxProvisionApiRequest request,
        CancellationToken cancellationToken,
        RuntimeActorAuthorization? actor = null) =>
        ProvisionCoreAsync(caller, projectId, runId, environmentId, request, cancellationToken, actor: actor);

    internal async Task<EnvironmentSandboxResult> ProvisionCoordinatorFirstStartAsync(
        CurrentCallerRequest caller,
        RuntimeOwnerContext expectedOwner,
        SandboxProvisionApiRequest request,
        Func<CancellationToken, Task> requireCurrent,
        CancellationToken cancellationToken) =>
        await ProvisionCoordinatorRootAsync(
            caller, expectedOwner, request, requireCurrent, cancellationToken,
            firstStartOwner: expectedOwner, isChild: false).ConfigureAwait(false);

    internal async Task<EnvironmentSandboxResult> ProvisionChildFirstStartAsync(
        CurrentCallerRequest caller,
        RuntimeOwnerContext expectedOwner,
        SandboxProvisionApiRequest request,
        Func<CancellationToken, Task> requireCurrent,
        CancellationToken cancellationToken)
    {
        // A child needs its own turn and step identity; the coordinator root identity cannot authorize it.
        if (expectedOwner.AgentId == RuntimeActionContract.CoordinatorRootStepId ||
            expectedOwner.LogicalTurnOrdinal < 1 ||
            string.IsNullOrWhiteSpace(expectedOwner.WorkflowStepId))
            throw new RuntimeAuthorizationException("runtime_start_owner_context_stale");
        return await ProvisionCoordinatorRootAsync(
            caller, expectedOwner, request, requireCurrent, cancellationToken,
            firstStartOwner: expectedOwner, isChild: true).ConfigureAwait(false);
    }

    internal Task<EnvironmentSandboxResult> ProvisionCoordinatorReplacementAsync(
        CurrentCallerRequest caller,
        RuntimeReplacementPlacementRequest request,
        SandboxProvisionApiRequest provision,
        Func<CancellationToken, Task> requireCurrent,
        CancellationToken cancellationToken)
    {
        request.Validate();
        // Replacement may use only the workspace and network pins from the placement it replaces.
        if (provision.VolumeId != request.PreviousPlacement.WorkspaceVolumeId ||
            provision.VolumeResourceGeneration != request.PreviousPlacement.WorkspaceResourceGeneration ||
            provision.DataGeneration != request.PreviousPlacement.WorkspaceDataGeneration ||
            provision.NetworkPolicyGeneration != request.PreviousPlacement.NetworkPolicyGeneration ||
            provision.IdempotencyKey != RuntimeRunStartKeys.SandboxIdempotencyKey(
                request.Owner, request.BootstrapOperationId))
            throw new RuntimeAuthorizationException("runtime_replacement_request_invalid");
        return ProvisionCoordinatorRootAsync(
            caller, request.Owner, provision, requireCurrent, cancellationToken);
    }

    private async Task<EnvironmentSandboxResult> ProvisionCoordinatorRootAsync(
        CurrentCallerRequest caller,
        RuntimeOwnerContext expectedOwner,
        SandboxProvisionApiRequest request,
        Func<CancellationToken, Task> requireCurrent,
        CancellationToken cancellationToken,
        RuntimeOwnerContext? firstStartOwner = null,
        bool isChild = false)
    {
        var owner = new EnvironmentOwnerIdentity(
            expectedOwner.TenantId, expectedOwner.ProjectId, expectedOwner.RunId,
            EnvironmentLifecycleManager.CreateEnvironmentId(
                expectedOwner.TenantId, expectedOwner.ProjectId, expectedOwner.RunId,
                RuntimeRunStartKeys.IdempotencyKey(expectedOwner)));
        var selection = await egressManager.GetAuthorizedRunEnvironmentSelectionAsync(
            caller, owner, cancellationToken).ConfigureAwait(false);
        var networkSelection = selection.RunSelection;
        // Recheck actor and run-selection state before reserving a lease.
        if (selection.Authorization.TenantId != expectedOwner.TenantId ||
            selection.Authorization.Issuer != expectedOwner.ActorIssuer ||
            selection.Authorization.ActorId != expectedOwner.ActorId ||
            networkSelection.ProjectId != expectedOwner.ProjectId ||
            networkSelection.RunId != expectedOwner.RunId ||
            networkSelection.ProjectRevision != expectedOwner.ProjectRevision ||
            networkSelection.ProjectConfigurationRevision != expectedOwner.ProjectConfigurationRevision ||
            networkSelection.PlatformRuntimeRevision != expectedOwner.PlatformRuntimeRevision ||
            networkSelection.ContextRevision != expectedOwner.ContextRevision)
            throw new RuntimeAuthorizationException("runtime_start_owner_context_stale");
        var lifecycle = await lifecycleStore.GetAsync(owner, cancellationToken).ConfigureAwait(false)
            ?? throw new EnvironmentLifecycleException("environment_unknown", "The first-start Environment is not registered.");
        await lifecycleStore.RequireActiveAsync(lifecycle.Fence, cancellationToken).ConfigureAwait(false);
        var context = new AuthorizedSandboxContext(
            lifecycle.Fence, selection, RequiresRunBoundReadSelection: true,
            FirstStartOwner: firstStartOwner, IsChildFirstStart: isChild);
        return await ProvisionCoreAsync(
            caller, owner.ProjectId, owner.RunId, owner.EnvironmentId, request, cancellationToken,
            requireCurrent: requireCurrent, firstStartContext: context).ConfigureAwait(false);
    }

    /// <summary>Provisions a resume Sandbox while rechecking the exact accepted resume request.</summary>
    internal Task<EnvironmentSandboxResult> ProvisionResumeAsync(
        CurrentCallerRequest caller,
        SandboxProvisionApiRequest request,
        RuntimeWorkspaceResumeRequest resume,
        Func<CancellationToken, Task> requireCurrent,
        CancellationToken cancellationToken)
    {
        resume.Validate();
        var owner = resume.SourceManifest.EnvironmentFence!.Owner;
        return ProvisionCoreAsync(caller, owner.ProjectId, owner.RunId, owner.EnvironmentId,
            request, cancellationToken, resume, requireCurrent);
    }

    /// <summary>Reserves the lease, verifies workspace and egress, invokes the provider, then records observed readiness.</summary>
    private async Task<EnvironmentSandboxResult> ProvisionCoreAsync(
        CurrentCallerRequest caller,
        string projectId,
        string runId,
        string environmentId,
        SandboxProvisionApiRequest request,
        CancellationToken cancellationToken,
        RuntimeWorkspaceResumeRequest? resume = null,
        Func<CancellationToken, Task>? requireCurrent = null,
        RuntimeActorAuthorization? actor = null,
        AuthorizedSandboxContext? firstStartContext = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        request = request.Validate();
        sandboxOptions.Validate();
        var context = firstStartContext ?? await AuthorizeAsync(
                caller,
                projectId,
                runId,
                environmentId,
                cancellationToken,
                requireRunBoundReadSelection: request.P1Binding is not null).ConfigureAwait(false);
        if (context.Fence.Owner.ProjectId != projectId ||
            context.Fence.Owner.RunId != runId ||
            context.Fence.Owner.EnvironmentId != environmentId)
            throw new RuntimeAuthorizationException("runtime_start_owner_context_stale");
        var candidate = ResolveSandboxCandidate(context.Selection.RunSelection);
        var workspace = await ReadWorkspaceAsync(
            context.Fence, context.Selection.RunSelection, request, cancellationToken).ConfigureAwait(false);
        _ = await egressManager.VerifyNetworkForSandboxAsync(
            caller,
            context.Fence,
            context.Selection,
            request.NetworkPolicyGeneration,
            cancellationToken,
            runBoundRead: context.RequiresRunBoundReadSelection,
            firstStartOwner: context.FirstStartOwner,
            isChild: context.IsChildFirstStart).ConfigureAwait(false);

        P1InvocationBinding? p1Binding = null;
        if (request.P1Binding is { } p1Expectation)
        {
            p1Binding = await EnvironmentP1InvocationBindingVerifier.ReadAndValidateAsync(
                p1BindingReader ??
                    throw new RuntimeAuthorizationException("p1_invocation_binding_unavailable"),
                actor,
                context.Fence.Owner,
                context.Selection.Authorization,
                p1Expectation,
                cancellationToken).ConfigureAwait(false);
        }
        else if (actor is not null)
        {
            throw new RuntimeAuthorizationException("p1_invocation_binding_request_invalid");
        }

        async Task CheckP1BindingAsync(CancellationToken token)
        {
            if (p1Binding is null)
                return;
            try
            {
                await EnsureP1AuthorizationUnchangedAsync(caller, context, token).ConfigureAwait(false);
                var current = await EnvironmentP1InvocationBindingVerifier.ReadAndValidateAsync(
                    p1BindingReader ??
                        throw new RuntimeAuthorizationException("p1_invocation_binding_unavailable"),
                    actor,
                    context.Fence.Owner,
                    context.Selection.Authorization,
                    request.P1Binding!,
                    token).ConfigureAwait(false);
                if (current != p1Binding)
                    throw new RuntimeAuthorizationException("p1_invocation_binding_changed");
            }
            catch (RuntimeAuthorizationException)
            {
                throw;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception exception)
            {
                throw new RuntimeAuthorizationException(
                    "p1_invocation_binding_unavailable", null, exception);
            }
        }

        var optionsSnapshot = JsonSerializer.SerializeToElement(sandboxOptions, JsonOptions);
        var intent = new SandboxLeaseProvisionIntent(
            candidate.ProviderId,
            candidate.AdapterVersion.ToString(),
            candidate.OptionsSchemaVersion,
            candidate.OptionsRevision,
            optionsSnapshot,
            JsonSerializer.SerializeToElement(context.Selection.RunSelection, JsonOptions),
            JsonSerializer.SerializeToElement(request, JsonOptions));
        if (requireCurrent is not null)
            await requireCurrent(cancellationToken).ConfigureAwait(false);
        var reservation = p1Binding is null
            ? await leaseStore.ReserveProvisionAsync(
                context.Fence,
                request.IdempotencyKey,
                request.VolumeId,
                intent,
                cancellationToken).ConfigureAwait(false)
            : await leaseStore.ReserveP1ProvisionAsync(
                context.Fence,
                request.IdempotencyKey,
                request.VolumeId,
                intent,
                p1Binding,
                cancellationToken,
                CheckP1BindingAsync).ConfigureAwait(false);
        var lease = reservation.Lease;
        Task<SandboxLeaseSnapshot> CompleteProvisionOwnerAsync(
            SandboxProvisionedResource? resource,
            bool effectMayHaveApplied,
            CancellationToken token,
            Guid? attemptId = null,
            string? errorCode = null,
            bool revalidateP1 = false,
            bool p1BindingCurrent = false) =>
            p1Binding is null
                ? leaseStore.CompleteProvisionAsync(
                    lease.OperationId,
                    context.Fence,
                    resource,
                    effectMayHaveApplied,
                    token,
                    attemptId,
                    errorCode)
                : leaseStore.CompleteP1ProvisionAsync(
                    lease.OperationId,
                    context.Fence,
                    resource,
                    effectMayHaveApplied,
                    p1Binding,
                    token,
                    attemptId,
                    errorCode,
                    revalidateP1 ? CheckP1BindingAsync : null,
                    p1BindingCurrent);

        if (lease.State != SandboxLeaseState.Provisioning)
        {
            if (requireCurrent is not null)
                await requireCurrent(cancellationToken).ConfigureAwait(false);
            if (lease.State == SandboxLeaseState.Active && lease.IsCurrent)
            {
                await (egressAuditStore ?? throw new InvalidOperationException(
                    "The Environment egress audit store is not configured."))
                    .RegisterOwnerAsync(context.Fence.Owner, cancellationToken).ConfigureAwait(false);
                return await ObserveAsync(
                    caller,
                    context,
                    lease,
                    request.NetworkPolicyGeneration,
                    cancellationToken).ConfigureAwait(false);
            }
            return ToResult(lease);
        }

        var providerCallStarted = false;
        var providerAttemptStarted = false;
        Guid? providerAttemptId = null;
        var workspaceAttachmentAttempted = false;
        long? workspaceAttachmentTransitionRevision = null;
        SandboxProvisionedResource? provisioned = null;
        try
        {
            if (requireCurrent is not null)
                await requireCurrent(cancellationToken).ConfigureAwait(false);
            var plannedResource = SandboxResourceIdentity.CreatePlannedReference(
                candidate.ProviderId,
                candidate.OptionsRevision,
                context.Fence,
                lease.ResourceGeneration,
                lease.ProviderFencingGeneration,
                lease.OperationId);
            var workspaceAttachment = NegotiateWorkspace(
                context.Fence,
                request,
                workspace,
                plannedResource);
            workspaceAttachmentTransitionRevision = GetWorkspaceAttachmentTransitionRevision(workspace.Snapshot);
            var selector = CreateEgressSelector(context.Fence, context.Selection);
            var provisionRequest = new SandboxProvisionRequest(
                context.Fence,
                candidate,
                lease.ResourceGeneration,
                lease.ProviderFencingGeneration,
                lease.OperationId,
                selector.MatchLabels,
                workspaceAttachment).Validate();
            var recoveryIntent = JsonSerializer.SerializeToElement(
                new SandboxProviderRecoveryIntent(
                    1,
                    request,
                    provisionRequest.Workspace,
                    selector.MatchLabels,
                    workspaceAttachmentTransitionRevision.Value)
                {
                    RuntimeResume = resume
                },
                JsonOptions);
            if (requireCurrent is not null)
                await requireCurrent(cancellationToken).ConfigureAwait(false);
            await CheckP1BindingAsync(cancellationToken).ConfigureAwait(false);
            lease = await leaseStore.SaveProviderRequestAsync(
                lease.OperationId,
                context.Fence,
                recoveryIntent,
                cancellationToken).ConfigureAwait(false);
            if (lease.State != SandboxLeaseState.Provisioning)
                return ToResult(lease);

            if (requireCurrent is not null)
                await requireCurrent(cancellationToken).ConfigureAwait(false);
            await CheckP1BindingAsync(cancellationToken).ConfigureAwait(false);
            workspaceAttachmentAttempted = true;
            await AttachWorkspaceForSandboxAsync(
                context.Fence,
                lease.OperationId,
                workspace.Snapshot,
                workspaceAttachmentTransitionRevision.Value,
                cancellationToken).ConfigureAwait(false);
            await EnsureUnchangedAsync(caller, context, cancellationToken).ConfigureAwait(false);
            await lifecycleStore.RequireActiveAsync(context.Fence, cancellationToken).ConfigureAwait(false);
            _ = await egressManager.VerifyNetworkForSandboxAsync(
                caller,
                context.Fence,
                context.Selection,
                request.NetworkPolicyGeneration,
                cancellationToken,
                runBoundRead: context.RequiresRunBoundReadSelection,
                firstStartOwner: context.FirstStartOwner,
                isChild: context.IsChildFirstStart,
                sandboxPodLabels: AgentSandboxProvider.BuildSandboxPodLabels(
                    context.Fence.Owner,
                    context.Fence.LifecycleGeneration,
                    lease.ResourceGeneration,
                    lease.ProviderFencingGeneration,
                    lease.OperationId,
                    selector.MatchLabels,
                    includeAgentHostLabels: sandboxOptions.AgentHost is not null)).ConfigureAwait(false);
            var latestWorkspace = await ReadWorkspaceAsync(
                context.Fence, context.Selection.RunSelection, request, cancellationToken).ConfigureAwait(false);
            if (!SameWorkspace(workspace, latestWorkspace) ||
                latestWorkspace.Snapshot.Phase != EnvironmentWorkspaceVolumeState.Attached ||
                latestWorkspace.Snapshot.TransitionRevision != workspaceAttachmentTransitionRevision.Value)
                throw new EnvironmentLifecycleException(
                    "workspace_generation_changed",
                    "The exact Workspace resource or data generation changed before Sandbox provisioning.");

            await EnsureUnchangedAsync(caller, context, cancellationToken).ConfigureAwait(false);
            await lifecycleStore.RequireActiveAsync(context.Fence, cancellationToken).ConfigureAwait(false);
            if (requireCurrent is not null)
                await requireCurrent(cancellationToken).ConfigureAwait(false);
            await CheckP1BindingAsync(cancellationToken).ConfigureAwait(false);
            await VerifyWorkspaceClusterIdentityAsync(latestWorkspace, cancellationToken).ConfigureAwait(false);
            await CheckP1BindingAsync(cancellationToken).ConfigureAwait(false);
            if (egressManager.IsCanonicalModeEnabled)
            {
                await egressManager.VerifyNetworkForSandboxAsync(
                    caller,
                    context.Fence,
                    context.Selection,
                    request.NetworkPolicyGeneration,
                    cancellationToken,
                    runBoundRead: context.RequiresRunBoundReadSelection,
                    firstStartOwner: context.FirstStartOwner,
                    isChild: context.IsChildFirstStart,
                    sandboxPodLabels: AgentSandboxProvider.BuildSandboxPodLabels(
                        context.Fence.Owner,
                        context.Fence.LifecycleGeneration,
                        lease.ResourceGeneration,
                        lease.ProviderFencingGeneration,
                        lease.OperationId,
                        selector.MatchLabels,
                        includeAgentHostLabels: sandboxOptions.AgentHost is not null)).ConfigureAwait(false);
            }
            await (egressAuditStore ?? throw new InvalidOperationException(
                "The Environment egress audit store is not configured."))
                .RegisterOwnerAsync(context.Fence.Owner, cancellationToken).ConfigureAwait(false);
            providerAttemptStarted = true;
            var attemptReservation = await leaseStore.BeginProviderAttemptAsync(
                SandboxProviderAttemptRequest.ForProvision(lease),
                cancellationToken).ConfigureAwait(false);
            if (attemptReservation.Replayed ||
                attemptReservation.Attempt.State != SandboxProviderAttemptState.InProgress)
                throw new EnvironmentLifecycleException(
                    "sandbox_provider_attempt_unresolved",
                    "A durable Sandbox provider attempt already exists; another provision call was not started.",
                    SandboxProviderAttemptReceipt.From(attemptReservation.Attempt));
            providerAttemptId = attemptReservation.Attempt.AttemptId;
            await CheckP1BindingAsync(cancellationToken).ConfigureAwait(false);
            providerCallStarted = true;
            provisioned = await sandboxProvider.ProvisionAsync(
                provisionRequest, cancellationToken).ConfigureAwait(false);
        }
        catch (SandboxProviderException exception)
        {
            _ = await CompleteProvisionOwnerAsync(
                resource: null,
                exception.EffectMayHaveApplied,
                CancellationToken.None,
                providerAttemptId,
                exception.Code).ConfigureAwait(false);
            throw;
        }
        catch (OperationCanceledException)
        {
            if (!providerCallStarted && workspaceAttachmentAttempted)
                await EnsureWorkspaceAttachmentReleasedAsync(
                    context.Fence,
                    lease.OperationId,
                    workspace.Snapshot,
                    workspaceAttachmentTransitionRevision!.Value,
                    CancellationToken.None).ConfigureAwait(false);
            if (providerAttemptId is not null)
                _ = await CompleteProvisionOwnerAsync(
                    resource: null,
                    effectMayHaveApplied: true,
                    CancellationToken.None,
                    providerAttemptId,
                    errorCode: "provider_cancelled").ConfigureAwait(false);
            else if (!providerAttemptStarted)
                _ = await CompleteProvisionOwnerAsync(
                    resource: null,
                    effectMayHaveApplied: false,
                    CancellationToken.None).ConfigureAwait(false);
            throw;
        }
        catch (Exception exception) when (
            providerCallStarted && exception is (ArgumentException or InvalidOperationException or JsonException))
        {
            _ = await CompleteProvisionOwnerAsync(
                resource: null,
                effectMayHaveApplied: true,
                CancellationToken.None,
                providerAttemptId,
                errorCode: "provider_invalid_result").ConfigureAwait(false);
            throw;
        }
        catch (Exception exception) when (
            providerCallStarted && exception is (IOException or HttpRequestException or TimeoutException))
        {
            _ = await CompleteProvisionOwnerAsync(
                resource: null,
                effectMayHaveApplied: true,
                CancellationToken.None,
                providerAttemptId,
                errorCode: "provider_transport_unknown").ConfigureAwait(false);
            throw;
        }
        catch (Exception exception) when (
            !providerAttemptStarted && exception is (ArgumentException or
                InvalidOperationException or
                NotSupportedException or
                RuntimeAuthorizationException or
                ProjectsConfigApiException or
                EnvironmentLifecycleException or
                CiliumPolicyException or
                HttpRequestException or
                NpgsqlException))
        {
            if (workspaceAttachmentAttempted)
                await EnsureWorkspaceAttachmentReleasedAsync(
                    context.Fence,
                    lease.OperationId,
                    workspace.Snapshot,
                    workspaceAttachmentTransitionRevision!.Value,
                    CancellationToken.None).ConfigureAwait(false);
            _ = await CompleteProvisionOwnerAsync(
                resource: null,
                effectMayHaveApplied: false,
                CancellationToken.None).ConfigureAwait(false);
            throw;
        }

        var exactResource = provisioned ?? throw new InvalidOperationException(
            "The Sandbox provider returned no resource.");
        try
        {
            if (firstStartContext is not null && requireCurrent is not null)
                await requireCurrent(cancellationToken).ConfigureAwait(false);
            lease = await CompleteProvisionOwnerAsync(
                exactResource,
                effectMayHaveApplied: true,
                CancellationToken.None,
                providerAttemptId,
                revalidateP1: p1Binding is not null,
                p1BindingCurrent: true).ConfigureAwait(false);
        }
        catch (RuntimeAuthorizationException) when (p1Binding is not null)
        {
            _ = await CompleteProvisionOwnerAsync(
                exactResource,
                effectMayHaveApplied: true,
                CancellationToken.None,
                providerAttemptId,
                errorCode: "p1_invocation_binding_changed",
                p1BindingCurrent: false).ConfigureAwait(false);
            throw;
        }
        catch (RuntimeAuthorizationException) when (firstStartContext is not null)
        {
            // Authority loss does not make a returned provider effect a failed provider attempt.
            _ = await CompleteProvisionOwnerAsync(
                exactResource,
                effectMayHaveApplied: true,
                CancellationToken.None,
                providerAttemptId).ConfigureAwait(false);
            throw;
        }
        await EnsureUnchangedAsync(caller, context, cancellationToken).ConfigureAwait(false);
        if (requireCurrent is not null)
            await requireCurrent(cancellationToken).ConfigureAwait(false);
        if (lease.State != SandboxLeaseState.Active)
            return ToResult(lease);
        if (firstStartContext is { FirstStartOwner: not null })
            return ToResult(lease) with { AllowInitialSandboxStatusObservation = true };
        return await ObserveAsync(
            caller,
            context,
            lease,
            request.NetworkPolicyGeneration,
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Reads the current Sandbox state after validating project and run read authority.</summary>
    public async Task<EnvironmentSandboxResult?> InspectAsync(
        CurrentCallerRequest caller,
        string projectId,
        string runId,
        string environmentId,
        long networkPolicyGeneration,
        CancellationToken cancellationToken)
    {
        var context = await AuthorizeAsync(
            caller, projectId, runId, environmentId, cancellationToken).ConfigureAwait(false);
        if (networkPolicyGeneration < 1)
            throw new ArgumentOutOfRangeException(nameof(networkPolicyGeneration));
        var lease = await leaseStore.GetCurrentAsync(context.Fence, cancellationToken).ConfigureAwait(false);
        if (lease is null)
            return null;
        if (lease.ProvisionedResource is null ||
            lease.State is SandboxLeaseState.Provisioning or SandboxLeaseState.ReconciliationRequired)
            return ToResult(lease);
        return await ObserveAsync(
            caller,
            context,
            lease,
            networkPolicyGeneration,
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Reads the placement after requiring current WriteProjects authority for its project and run.</summary>
    public Task<EnvironmentSandboxPlacementProjectionV1?> GetCurrentPlacementAsync(
        CurrentCallerRequest caller,
        string projectId,
        string runId,
        string environmentId,
        CancellationToken cancellationToken) =>
        GetCurrentPlacementCoreAsync(
            caller, projectId, runId, environmentId, runBoundRead: false,
            (projection, _) => Task.FromResult(projection), cancellationToken);

    /// <summary>Reads placement using the stricter read grant bound to the exact project and run.</summary>
    internal Task<EnvironmentSandboxPlacementProjectionV1?> GetCurrentRunBoundPlacementAsync(
        CurrentCallerRequest caller,
        string projectId,
        string runId,
        string environmentId,
        CancellationToken cancellationToken,
        bool includeRuntimeReadiness = false,
        bool includeRuntimeEndpoint = false,
        RuntimeOwnerContext? firstStartOwner = null,
        bool isChildFirstStart = false) =>
        GetCurrentPlacementCoreAsync(
            caller, projectId, runId, environmentId, runBoundRead: true,
            (projection, _) => Task.FromResult(projection), cancellationToken,
            includeRuntimeReadiness: includeRuntimeReadiness,
            includeRuntimeEndpoint: includeRuntimeEndpoint,
            firstStartOwner: firstStartOwner,
            isChildFirstStart: isChildFirstStart);

    internal Task<EnvironmentSandboxPlacementProjectionV1?> GetCurrentRunBoundPlacementForFirstStartAsync(
        CurrentCallerRequest caller,
        string projectId,
        string runId,
        string environmentId,
        CancellationToken cancellationToken,
        EnvironmentRuntimePlacementIdentity identity,
        RuntimeOwnerContext firstStartOwner,
        bool isChildFirstStart)
    {
        async Task<SandboxObservation> ObserveAsync(
            SandboxDescribeRequest request,
            CancellationToken token)
        {
            if (sandboxProvider is AgentSandboxProvider provider)
            {
                var result = await provider.DescribeStartupOnceAsync(
                    request, identity.SandboxUid, identity.PodUid, token,
                    identity.AllowInitialSandboxStatusObservation).ConfigureAwait(false);
                identity.Pin(
                    result.SandboxUid,
                    result.PodUid,
                    result.Observation.RuntimeEndpoint,
                    result.Reobserve);
                return result.Observation;
            }
            if (firstStartObserver is not null)
            {
                var result = await firstStartObserver(request, token).ConfigureAwait(false);
                identity.Pin(
                    result.SandboxUid, result.PodUid, result.Observation.RuntimeEndpoint,
                    result.Reobserve);
                return result.Observation;
            }

            var observation = (await sandboxProvider.DescribeAsync(request, token).ConfigureAwait(false))
                .ValidateFor(request);
            identity.Pin(
                observation.PodObservation?.SandboxUid,
                observation.PodObservation?.PodUid,
                observation.RuntimeEndpoint);
            return observation;
        }

        return GetCurrentPlacementCoreAsync(
            caller, projectId, runId, environmentId, runBoundRead: true,
            (projection, _) => Task.FromResult(projection), cancellationToken,
            includeRuntimeReadiness: true,
            includeRuntimeEndpoint: true,
            firstStartOwner: firstStartOwner,
            isChildFirstStart: isChildFirstStart,
            observe: ObserveAsync);
    }

    /// <summary>
    /// Reads placement under either project-control or exact run-bound read authority, then rechecks that authority.
    /// Runtime evidence is returned only through the stricter run-bound path.
    /// </summary>
    internal async Task<TResult> GetCurrentPlacementCoreAsync<TResult>(
        CurrentCallerRequest caller,
        string projectId,
        string runId,
        string environmentId,
        bool runBoundRead,
        Func<EnvironmentSandboxPlacementProjectionV1?, CancellationToken, Task<TResult>> project,
        CancellationToken cancellationToken,
        bool includeRuntimeReadiness = false,
        bool includeRuntimeWorkspace = false,
        bool includeRuntimeEndpoint = false,
        Func<EnvironmentSandboxPlacementProjectionV1, bool>? requireEndpointWhen = null,
        RuntimeOwnerContext? firstStartOwner = null,
        bool isChildFirstStart = false,
        Func<SandboxDescribeRequest, CancellationToken, Task<SandboxObservation>>? observe = null,
        bool allowPodStatusReread = false,
        bool includeHostRoute = false)
    {
        if ((includeRuntimeReadiness || includeRuntimeWorkspace || includeRuntimeEndpoint ||
                includeHostRoute || requireEndpointWhen is not null) && !runBoundRead)
            throw new ArgumentException("Runtime evidence requires run-bound placement-read authority.");
        if (firstStartOwner is not null && !runBoundRead)
            throw new ArgumentException("First-start owner verification requires run-bound placement-read authority.");
        var authorization = runBoundRead
            ? await egressManager.GetAuthorizedRunEnvironmentPlacementReadAsync(
                caller, projectId, runId, environmentId, cancellationToken).ConfigureAwait(false)
            : await egressManager.GetAuthorizedRunEnvironmentControlAsync(
                caller, projectId, runId, environmentId, cancellationToken).ConfigureAwait(false);
        var lifecycle = await lifecycleStore.GetAsync(authorization.Owner, cancellationToken).ConfigureAwait(false)
            ?? throw new EnvironmentLifecycleException(
                "environment_unknown",
                "The exact Environment owner tuple is not registered.");
        await lifecycleStore.RequireActiveAsync(lifecycle.Fence, cancellationToken).ConfigureAwait(false);
        var lease = await leaseStore.GetCurrentAsync(lifecycle.Fence, cancellationToken).ConfigureAwait(false);
        await lifecycleStore.RequireActiveAsync(lifecycle.Fence, cancellationToken).ConfigureAwait(false);
        if (runBoundRead)
            await egressManager.EnsureRunEnvironmentPlacementReadAuthorizationUnchangedAsync(
                caller, authorization.Owner, authorization.Authorization, cancellationToken).ConfigureAwait(false);
        else
            await egressManager.EnsureRunEnvironmentControlAuthorizationUnchangedAsync(
                caller, authorization.Owner, authorization.Authorization, cancellationToken).ConfigureAwait(false);
        if (includeRuntimeWorkspace && lease is not null)
            return await leaseStore.GetCurrentWithWorkspaceAsync(
                lifecycle.Fence, ReadProvisionRequest(lease).VolumeId,
                ProjectAsync, cancellationToken).ConfigureAwait(false);
        return await leaseStore.GetCurrentAsync(
            lifecycle.Fence, (currentLease, token) => ProjectAsync(currentLease, null, token),
            cancellationToken).ConfigureAwait(false);

        async Task<TResult> ProjectAsync(
            SandboxLeaseSnapshot? currentLease,
            EnvironmentWorkspaceVolumeSnapshot? workspace,
            CancellationToken callbackCancellationToken)
        {
            if (!SameCurrentPlacementLease(lease, currentLease))
                throw new EnvironmentLifecycleException(
                    "sandbox_lease_stale",
                    "The current Sandbox lease changed while its placement was being authorized.");
            if (runBoundRead)
                await egressManager.EnsureRunEnvironmentPlacementReadAuthorizationUnchangedAsync(
                    caller,
                    authorization.Owner,
                    authorization.Authorization,
                    callbackCancellationToken).ConfigureAwait(false);
            else
                await egressManager.EnsureRunEnvironmentControlAuthorizationUnchangedAsync(
                    caller,
                    authorization.Owner,
                    authorization.Authorization,
                    callbackCancellationToken).ConfigureAwait(false);
            var projection = currentLease is null
                ? null
                : ProjectCurrentPlacement(
                    authorization.Owner,
                    lifecycle.Fence,
                    currentLease,
                    (timeProvider ?? TimeProvider.System).GetUtcNow());
            if (projection is not null && includeRuntimeWorkspace)
                projection = projection with
                {
                    RuntimeWorkspace = ProjectRuntimeWorkspace(lifecycle.Fence, currentLease!, workspace)
                };
            var requireRuntimeEndpoint = projection is not null &&
                (includeRuntimeEndpoint || projection.RuntimeResume is not null ||
                 requireEndpointWhen?.Invoke(projection) == true);
            if (projection is not null && (includeRuntimeReadiness || requireRuntimeEndpoint || includeHostRoute))
            {
                var pinnedLease = currentLease!;
                var pinnedOptions = pinnedLease.ProvisionIntent.OptionsSnapshot
                    .Deserialize<AgentSandboxOptions>(JsonOptions)
                    ?? throw new EnvironmentLifecycleException(
                        "sandbox_provider_binding_invalid", "The retained Sandbox options are missing.");
                pinnedOptions.Validate();
                var requiresPinnedHostRoute = pinnedOptions.AgentHost is not null;
                var describeEndpoint = requireRuntimeEndpoint || (includeHostRoute && requiresPinnedHostRoute);
                var selection = pinnedLease.ProvisionIntent.SelectionSnapshot
                    .Deserialize<EffectiveNetworkPolicySelection>(JsonOptions)
                    ?? throw new EnvironmentLifecycleException(
                        "sandbox_selection_unavailable", "The Sandbox lease has no retained run selection.");
                var provision = ReadProvisionRequest(pinnedLease);
                if (selection.ProjectId != projectId || selection.RunId != runId)
                    throw new EnvironmentLifecycleException(
                        "sandbox_selection_stale", "The retained Sandbox selection has a different owner.");
                var selected = new EnvironmentEgressManager.AuthorizedSelection(
                    authorization.Authorization, selection);
                await egressManager.VerifyNetworkForSandboxAsync(
                    caller, lifecycle.Fence, selected, provision.NetworkPolicyGeneration,
                    callbackCancellationToken, runBoundRead, ownerLockAlreadyHeld: runBoundRead,
                    firstStartOwner: firstStartOwner, isChild: isChildFirstStart)
                    .ConfigureAwait(false);
                var describe = CreateDescribeRequest(pinnedLease) with
                {
                    RequireRuntimeEndpoint = describeEndpoint,
                    AllowPodStatusReread = allowPodStatusReread &&
                        describeEndpoint &&
                        projection.RuntimeResume is null
                };
                var observation = ((observe is null
                        ? await sandboxProvider.DescribeAsync(describe, callbackCancellationToken)
                            .ConfigureAwait(false)
                        : await observe(describe, callbackCancellationToken).ConfigureAwait(false)))
                    .ValidateFor(describe);
                await egressManager.VerifyNetworkForSandboxAsync(
                    caller, lifecycle.Fence, selected, provision.NetworkPolicyGeneration,
                    callbackCancellationToken, runBoundRead, ownerLockAlreadyHeld: runBoundRead,
                    firstStartOwner: firstStartOwner, isChild: isChildFirstStart)
                    .ConfigureAwait(false);
                if (observation.State is not (SandboxObservedState.Finished or SandboxObservedState.Absent))
                    observation = observation with { VerifiedNetworkGeneration = provision.NetworkPolicyGeneration };
                projection = projection with
                {
                    RuntimeReadiness = new(describe.LeaseCreatedAt, observation.ValidateFor(describe),
                        pinnedOptions.StartupBudgets.ToContract(), provision.MountPath)
                    {
                        RequiresPinnedHostRoute = requiresPinnedHostRoute
                    }
                };
            }
            var result = await project(projection, callbackCancellationToken).ConfigureAwait(false);
            if (runBoundRead)
                await egressManager.EnsureRunEnvironmentPlacementReadAuthorizationUnchangedAsync(
                    caller, authorization.Owner, authorization.Authorization, callbackCancellationToken)
                    .ConfigureAwait(false);
            else
                await egressManager.EnsureRunEnvironmentControlAuthorizationUnchangedAsync(
                    caller, authorization.Owner, authorization.Authorization, callbackCancellationToken)
                    .ConfigureAwait(false);
            if (currentLease is not null)
                _ = ProjectCurrentPlacement(
                    authorization.Owner, lifecycle.Fence, currentLease,
                    (timeProvider ?? TimeProvider.System).GetUtcNow());
            return result;
        }
    }

    /// <summary>Releases a suspended placement only after the orchestrator confirms current release authority.</summary>
    public async Task<RuntimeSuspendPlacementReleaseReceipt> ReleaseSuspendPlacementAsync(
        CurrentCallerRequest caller,
        RuntimeSuspendPlacementReleaseRequest request,
        CancellationToken cancellationToken)
    {
        request.Validate();
        var host = request.HostReceipt;
        var binding = host.Registration.Binding;
        var context = await AuthorizeAsync(
            caller, binding.ProjectId, binding.RunId, binding.EnvironmentId, cancellationToken).ConfigureAwait(false);
        var lease = await leaseStore.GetAsync(
            context.Fence, binding.PlacementGeneration, cancellationToken).ConfigureAwait(false)
            ?? throw new EnvironmentLifecycleException("sandbox_lease_unknown", "The suspended Sandbox is missing.");
        var detach = await ReadWorkspaceDetachmentAsync(context.Fence, lease, cancellationToken).ConfigureAwait(false);
        if (detach.SuspendRelease is null ||
            !JsonElement.DeepEquals(
                JsonSerializer.SerializeToElement(detach.SuspendRelease, JsonOptions),
                JsonSerializer.SerializeToElement(request, JsonOptions)))
            throw new RuntimeAuthorizationException("runtime_suspend_release_evidence_mismatch");
        await RequireSuspendReleaseAsync(caller, detach.SuspendRelease, cancellationToken).ConfigureAwait(false);
        var result = await AbandonAsync(
            caller, binding.ProjectId, binding.RunId, binding.EnvironmentId,
            new(binding.PlacementGeneration, binding.EnvironmentProviderFencingGeneration,
                $"suspend-release-{host.OperationId:D}-{host.ManifestId:D}"),
            cancellationToken).ConfigureAwait(false);
        var volume = await lifecycleStore.GetWorkspaceVolumeAsync(
            context.Fence, host.WorkspaceFlush!.Volume.VolumeId, cancellationToken).ConfigureAwait(false)
            ?? throw new EnvironmentLifecycleException("workspace_volume_unknown", "The suspended Workspace is missing.");
        if (volume.Phase != EnvironmentWorkspaceVolumeState.Bound || volume.Resource is null)
            throw new RuntimeAuthorizationException("runtime_suspend_release_detachment_incomplete");
        await EnsureUnchangedAsync(caller, context, cancellationToken).ConfigureAwait(false);
        await RequireSuspendReleaseAsync(caller, request, cancellationToken).ConfigureAwait(false);
        return new RuntimeSuspendPlacementReleaseReceipt(
            1, host.OperationId, host.ManifestId, context.Fence,
            result.Resource ?? throw new RuntimeAuthorizationException("runtime_suspend_release_resource_missing"),
            result.ProviderFencingGeneration, result.State, host.WorkspaceFlush.Volume, volume.Resource,
            volume.DataGeneration, volume.TransitionRevision).ValidateFor(request);
    }

    /// <summary>Abandons a Sandbox at the expected resource and fencing generations.</summary>
    public async Task<EnvironmentSandboxResult> AbandonAsync(
        CurrentCallerRequest caller,
        string projectId,
        string runId,
        string environmentId,
        SandboxAbandonApiRequest request,
        CancellationToken cancellationToken,
        Func<CancellationToken, Task>? beforeCommitCheck = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        request = request.Validate();
        var context = await AuthorizeAsync(
            caller, projectId, runId, environmentId, cancellationToken).ConfigureAwait(false);
        var lease = await leaseStore.GetAsync(
                context.Fence, request.ResourceGeneration, cancellationToken).ConfigureAwait(false)
            ?? throw new EnvironmentLifecycleException("sandbox_lease_unknown", "No current Sandbox lease exists.");
        if (lease.ResourceGeneration != request.ResourceGeneration ||
            lease.ProviderFencingGeneration != request.ProviderFencingGeneration)
            throw new EnvironmentLifecycleException(
                "sandbox_fence_stale",
                "The requested Sandbox resource generation or provider fence is stale.");
        if (lease.ProvisionedResource is not null)
        {
            var detach = await ReadWorkspaceDetachmentAsync(context.Fence, lease, cancellationToken)
                .ConfigureAwait(false);
            await RequireSuspendReleaseAsync(caller, detach.SuspendRelease, cancellationToken).ConfigureAwait(false);
        }
        if (beforeCommitCheck is not null)
            await beforeCommitCheck(cancellationToken).ConfigureAwait(false);
        var authorization = new SandboxRetirementAuthorization(
            context.Selection.Authorization.Issuer,
            context.Selection.Authorization.ActorId,
            context.Selection.Authorization.MembershipRevision);
        lease = await leaseStore.BeginRetirementAsync(
            context.Fence,
            request.ResourceGeneration,
            request.ProviderFencingGeneration,
            SandboxRetirementReason.AuthorizedAbandon,
            request.IdempotencyKey,
            authorization,
            terminalEvidence: null,
            cancellationToken).ConfigureAwait(false);
        await EnsureUnchangedAsync(caller, context, cancellationToken).ConfigureAwait(false);
        if (beforeCommitCheck is not null)
            await beforeCommitCheck(cancellationToken).ConfigureAwait(false);
        return await ReleaseRetiringLeaseAsync(
            caller, context, lease, cancellationToken, beforeCommitCheck).ConfigureAwait(false);
    }

    internal Task<EnvironmentSandboxResult> RetireCoordinatorFirstStartAsync(
        CurrentCallerRequest caller,
        RuntimeRunStartRetirementRequest request,
        Func<CancellationToken, Task> requireCurrent,
        CancellationToken cancellationToken) =>
        RetireCoordinatorPlacementAsync(caller, request, requireCurrent, cancellationToken);

    internal Task<EnvironmentSandboxResult> RetireCoordinatorReplacementAsync(
        CurrentCallerRequest caller,
        RuntimeReplacementRetirementRequest request,
        Func<CancellationToken, Task> requireCurrent,
        CancellationToken cancellationToken)
    {
        request.Validate();
        return RetireCoordinatorPlacementAsync(
            caller, request.Retirement, requireCurrent, cancellationToken, request.IntentId);
    }

    private async Task<EnvironmentSandboxResult> RetireCoordinatorPlacementAsync(
        CurrentCallerRequest caller,
        RuntimeRunStartRetirementRequest request,
        Func<CancellationToken, Task> requireCurrent,
        CancellationToken cancellationToken,
        Guid? cleanupIntentId = null)
    {
        request.Validate();
        var owner = new EnvironmentOwnerIdentity(
            request.Owner.TenantId,
            request.Owner.ProjectId,
            request.Owner.RunId,
            request.Placement.EnvironmentId);
        var placement = request.Placement;
        if (placement.SandboxIdempotencyKey !=
            RuntimeRunStartKeys.SandboxIdempotencyKey(request.Owner, request.BootstrapOperationId))
            throw new RuntimeAuthorizationException("runtime_start_retirement_request_invalid");

        await requireCurrent(cancellationToken).ConfigureAwait(false);
        var selection = await egressManager.GetAuthorizedRunEnvironmentSelectionAsync(
            caller, owner, cancellationToken).ConfigureAwait(false);
        var networkSelection = selection.RunSelection;
        if (selection.Authorization.TenantId != request.Owner.TenantId ||
            selection.Authorization.Issuer != request.Owner.ActorIssuer ||
            selection.Authorization.ActorId != request.Owner.ActorId ||
            networkSelection.ProjectId != request.Owner.ProjectId ||
            networkSelection.RunId != request.Owner.RunId ||
            networkSelection.ProjectRevision != request.Owner.ProjectRevision ||
            networkSelection.ProjectConfigurationRevision != request.Owner.ProjectConfigurationRevision ||
            networkSelection.PlatformRuntimeRevision != request.Owner.PlatformRuntimeRevision ||
            networkSelection.ContextRevision != request.Owner.ContextRevision)
            throw new RuntimeAuthorizationException("runtime_start_owner_context_stale");

        var lifecycle = await lifecycleStore.GetAsync(owner, cancellationToken).ConfigureAwait(false)
            ?? throw new RuntimeAuthorizationException("runtime_start_retirement_lease_missing");
        await lifecycleStore.RequireActiveAsync(lifecycle.Fence, cancellationToken).ConfigureAwait(false);
        var lease = await leaseStore.GetAsync(
                lifecycle.Fence, placement.SandboxResource.Generation, cancellationToken).ConfigureAwait(false)
            ?? throw new RuntimeAuthorizationException("runtime_start_retirement_lease_missing");
        var recovery = JsonSerializer.Deserialize<SandboxProviderRecoveryIntent>(
            lease.ProvisionIntent.ProviderRequest.GetRawText(), JsonOptions);
        var attachment = recovery?.Workspace.Negotiation;
        var releaseKey = cleanupIntentId is { } intentId
            ? $"coordinator-release-{intentId:N}"
            : $"coordinator-bootstrap-retire-{request.BootstrapOperationId:N}";
        var advancedRetirementFence =
            lease.State is SandboxLeaseState.Releasing or SandboxLeaseState.Released &&
            lease.ReleaseIdempotencyKey == releaseKey &&
            lease.RetirementReason == SandboxRetirementReason.AuthorizedAbandon &&
            placement.CurrentFencingGeneration < long.MaxValue &&
            lease.CurrentFencingGeneration == placement.CurrentFencingGeneration + 1;
        if (lease.Fence != lifecycle.Fence ||
            lease.OperationId != placement.SandboxOperationId ||
            lease.ResourceGeneration != placement.SandboxResource.Generation ||
            lease.ProviderFencingGeneration != placement.ProviderFencingGeneration ||
            lease.CurrentFencingGeneration != placement.CurrentFencingGeneration && !advancedRetirementFence ||
            lease.ProvisionIntent.ProviderId != placement.SandboxResource.ProviderId ||
            lease.ProvisionedResource?.Resource != placement.SandboxResource ||
            recovery is null ||
            recovery.Request.IdempotencyKey != placement.SandboxIdempotencyKey ||
            recovery.Request.VolumeId != RuntimeRunStartKeys.WorkspaceVolumeId(request.Owner) ||
            recovery.Request.MountPath != "/workspace" ||
            attachment is null ||
            attachment.ProjectId != request.Owner.ProjectId ||
            attachment.RunId != request.Owner.RunId ||
            attachment.EnvironmentFence != lifecycle.Fence ||
            attachment.Volume.VolumeId != recovery.Request.VolumeId ||
            attachment.MountPath != "/workspace" ||
            attachment.ReadOnly ||
            attachment.SandboxResource != SandboxResourceIdentity.CreatePlannedReference(
                lease.ProvisionIntent.ProviderId,
                lease.ProvisionIntent.OptionsRevision,
                lifecycle.Fence,
                lease.ResourceGeneration,
                lease.ProviderFencingGeneration,
                lease.OperationId))
            throw new RuntimeAuthorizationException("runtime_start_retirement_placement_stale");

        var context = new AuthorizedSandboxContext(
            lifecycle.Fence, new EnvironmentEgressManager.AuthorizedSelection(
                selection.Authorization, selection.RunSelection), RequiresRunBoundReadSelection: true);
        if (lease.State == SandboxLeaseState.Released)
        {
            if (lease.ReleaseIdempotencyKey != releaseKey)
                throw new RuntimeAuthorizationException("runtime_start_retirement_placement_stale");
            await ReconcileNextLateResourceCleanupAsync(
                caller, context, cancellationToken, lease.OperationId, lease.ResourceGeneration,
                requireCurrent, revalidateRunSelection: true).ConfigureAwait(false);
            if (await leaseStore.HasOutstandingLateResourceCleanupAsync(
                    lifecycle.Fence, lease.OperationId, lease.ResourceGeneration, cancellationToken)
                .ConfigureAwait(false))
                return ToResult(lease) with { State = SandboxLeaseState.Releasing };
            return ToResult(lease);
        }
        if (lease.State == SandboxLeaseState.Releasing)
        {
            if (lease.ReleaseIdempotencyKey != releaseKey)
                throw new RuntimeAuthorizationException("runtime_start_retirement_placement_stale");
        }
        else
        {
            await requireCurrent(cancellationToken).ConfigureAwait(false);
            lease = await leaseStore.BeginRetirementAsync(
                lifecycle.Fence,
                lease.ResourceGeneration,
                lease.ProviderFencingGeneration,
                SandboxRetirementReason.AuthorizedAbandon,
                releaseKey,
                new SandboxRetirementAuthorization(
                    selection.Authorization.Issuer,
                    selection.Authorization.ActorId,
                    selection.Authorization.MembershipRevision),
                terminalEvidence: null,
                cancellationToken).ConfigureAwait(false);
        }
        await requireCurrent(cancellationToken).ConfigureAwait(false);
        return await ReconcileCurrentLeaseAsync(
            caller, context, networkPolicyGeneration: null, cancellationToken,
            lease.OperationId, lease.ResourceGeneration, requireCurrent, revalidateRunSelection: true,
            allowUnknownReleaseConfirmation: egressManager.IsCanonicalModeEnabled)
            .ConfigureAwait(false)
            ?? throw new RuntimeAuthorizationException("runtime_start_retirement_lease_missing");
    }

    internal async Task<EnvironmentSandboxResult?> AbandonCoordinatorFirstStartAsync(
        CurrentCallerRequest caller,
        RuntimeRunStartCleanupProjection projection,
        RuntimeRunStartPlacementReceipt? placement,
        Func<CancellationToken, Task> requireCurrent,
        CancellationToken cancellationToken)
    {
        projection.Validate();
        if (projection.CleanupDisposition != "cleanup_pending" ||
            projection.TenantId.Length == 0)
            throw new RuntimeAuthorizationException("runtime_start_cleanup_binding_invalid");

        var expectedEnvironmentId = RuntimeRunStartKeys.EnvironmentId(
            projection.TenantId, projection.ProjectId, projection.RunId,
            projection.RootSessionId, projection.AcceptedSelectionHash);
        if (projection.EnvironmentId is not null && projection.EnvironmentId != expectedEnvironmentId ||
            placement is not null &&
            (placement.EnvironmentId != expectedEnvironmentId ||
             placement.SandboxResource.Generation < 1))
            throw new RuntimeAuthorizationException("runtime_start_cleanup_binding_invalid");
        var owner = new EnvironmentOwnerIdentity(
            projection.TenantId, projection.ProjectId, projection.RunId, expectedEnvironmentId);
        var lifecycle = await lifecycleStore.GetAsync(owner, cancellationToken).ConfigureAwait(false);
        if (lifecycle is null)
        {
            if (placement is not null || projection.ReceiptLinks.TryGetProperty("cleanupAttempt", out _))
                throw new RuntimeAuthorizationException("runtime_start_cleanup_binding_missing");
            await requireCurrent(cancellationToken).ConfigureAwait(false);
            return null;
        }
        var fence = lifecycle.Fence;
        if (lifecycle.State != EnvironmentLifecycleState.Active ||
            placement is not null && fence.LifecycleGeneration != placement.LifecycleGeneration)
            throw new RuntimeAuthorizationException("runtime_start_cleanup_fence_stale");
        var sandboxIdempotencyKey = RuntimeRunStartKeys.SandboxIdempotencyKey(
            projection.TenantId, projection.ProjectId, projection.RunId,
            projection.RootSessionId, projection.AcceptedSelectionHash,
            projection.BootstrapOperationId);
        RuntimeRunStartCleanupAttempt? savedCleanupAttempt = null;
        if (projection.ReceiptLinks.TryGetProperty("cleanupAttempt", out var savedCleanupAttemptElement))
        {
            savedCleanupAttempt = savedCleanupAttemptElement.Deserialize<RuntimeRunStartCleanupAttempt>(JsonOptions)
                ?? throw new RuntimeAuthorizationException("runtime_start_cleanup_attempt_invalid");
            savedCleanupAttempt.Validate();
            if (savedCleanupAttempt.SandboxIdempotencyKey != sandboxIdempotencyKey)
                throw new RuntimeAuthorizationException("runtime_start_cleanup_attempt_stale");
        }
        if (placement is not null && placement.SandboxIdempotencyKey != sandboxIdempotencyKey)
            throw new RuntimeAuthorizationException("runtime_start_cleanup_attempt_stale");
        var lease = placement is null
            ? await leaseStore.GetByProvisionIdempotencyKeyAsync(
                fence, sandboxIdempotencyKey, cancellationToken)
                .ConfigureAwait(false)
            : await leaseStore.GetAsync(
                fence, placement.SandboxResource.Generation, cancellationToken).ConfigureAwait(false);
        if (lease is null)
        {
            if (placement is not null || savedCleanupAttempt is not null)
                throw new RuntimeAuthorizationException("runtime_start_cleanup_attempt_missing");
            await requireCurrent(cancellationToken).ConfigureAwait(false);
            return null;
        }
        var recovery = JsonSerializer.Deserialize<SandboxProviderRecoveryIntent>(
            lease.ProvisionIntent.ProviderRequest.GetRawText(), JsonOptions);
        if (savedCleanupAttempt is not null &&
            (lease.OperationId != savedCleanupAttempt.SandboxOperationId ||
             lease.ResourceGeneration != savedCleanupAttempt.ResourceGeneration ||
             lease.ProviderFencingGeneration != savedCleanupAttempt.ProviderFencingGeneration ||
             savedCleanupAttempt.SandboxResource is not null &&
                savedCleanupAttempt.SandboxResource != lease.ProvisionedResource?.Resource ||
             recovery?.Request.IdempotencyKey != savedCleanupAttempt.SandboxIdempotencyKey))
            throw new RuntimeAuthorizationException("runtime_start_cleanup_attempt_stale");
        var attachment = recovery?.Workspace.Negotiation;
        var releaseKey = $"coordinator-release-{projection.IntentId:N}";
        // A root bootstrap retirement whose reply was lost already owns the release; continue it.
        var retirementKey = $"coordinator-bootstrap-retire-{projection.BootstrapOperationId:N}";
        var ownedRelease = lease.ReleaseIdempotencyKey == releaseKey ||
            lease.ReleaseIdempotencyKey == retirementKey && lease.RetirementReason == SandboxRetirementReason.AuthorizedAbandon;
        var advancedRetirementFence = placement is not null &&
            (lease.State is SandboxLeaseState.Releasing or SandboxLeaseState.Released) &&
            ownedRelease &&
            lease.RetirementReason == SandboxRetirementReason.AuthorizedAbandon &&
            placement.CurrentFencingGeneration < long.MaxValue &&
            lease.CurrentFencingGeneration == placement.CurrentFencingGeneration + 1;
        if (lease.Fence != fence ||
            placement is not null &&
            (lease.OperationId != placement.SandboxOperationId ||
             lease.ResourceGeneration != placement.SandboxResource.Generation ||
             lease.ProviderFencingGeneration != placement.ProviderFencingGeneration ||
             lease.CurrentFencingGeneration != placement.CurrentFencingGeneration && !advancedRetirementFence ||
             lease.ProvisionIntent.ProviderId != placement.SandboxResource.ProviderId) ||
            recovery is null || attachment is null ||
            recovery!.Request.IdempotencyKey != sandboxIdempotencyKey ||
            recovery.Request.VolumeId != RuntimeRunStartKeys.WorkspaceVolumeId(
                projection.TenantId, projection.ProjectId, projection.RunId,
                projection.RootSessionId, projection.AcceptedSelectionHash) ||
            recovery.Request.MountPath != "/workspace" ||
            attachment.ProjectId != projection.ProjectId ||
            attachment.RunId != projection.RunId ||
            attachment.EnvironmentFence != fence ||
            attachment.Volume.VolumeId != recovery.Request.VolumeId ||
            attachment.MountPath != "/workspace" ||
            attachment.ReadOnly ||
            attachment.SandboxResource != SandboxResourceIdentity.CreatePlannedReference(
                lease.ProvisionIntent.ProviderId,
                lease.ProvisionIntent.OptionsRevision,
                fence,
                lease.ResourceGeneration,
                lease.ProviderFencingGeneration,
                lease.OperationId) ||
            lease.ProvisionedResource is { } resource &&
                placement is not null && resource.Resource != placement.SandboxResource)
            throw new RuntimeAuthorizationException("runtime_start_cleanup_attempt_stale");

        if (projection.ReceiptLinks.TryGetProperty("registration", out var savedRegistration))
        {
            var registration = savedRegistration.Deserialize<RuntimeRegistration>(JsonOptions)
                ?? throw new RuntimeAuthorizationException("runtime_start_cleanup_attempt_invalid");
            var binding = registration.Binding;
            var registeredResource = lease.ProvisionedResource?.Resource;
            if (registeredResource is null || binding.TenantId != projection.TenantId ||
                binding.ProjectId != projection.ProjectId || binding.RunId != projection.RunId ||
                binding.SessionId != projection.RootSessionId ||
                binding.AcceptedSelectionHash != projection.AcceptedSelectionHash ||
                binding.ExecutionFence != projection.ExecutionFence ||
                binding.EnvironmentId != expectedEnvironmentId ||
                binding.EnvironmentLifecycleGeneration != fence.LifecycleGeneration ||
                binding.EnvironmentProviderFencingGeneration != lease.ProviderFencingGeneration ||
                binding.PlacementProviderId != registeredResource.ProviderId ||
                binding.PlacementUid != registeredResource.ResourceId ||
                binding.PlacementGeneration != registeredResource.Generation)
                throw new RuntimeAuthorizationException("runtime_start_cleanup_attempt_stale");
        }

        if (lease.State is SandboxLeaseState.Released or SandboxLeaseState.Failed)
        {
            if (lease.State == SandboxLeaseState.Released && ownedRelease)
            {
                var cleanupCancellationAuthorization = await egressManager.GetAuthorizedRunCancellationContextAsync(
                    caller, owner, cancellationToken).ConfigureAwait(false);
                var cleanupSavedSelection = lease.ProvisionIntent.SelectionSnapshot
                    .Deserialize<EffectiveNetworkPolicySelection>(JsonOptions)
                    ?? throw new RuntimeAuthorizationException("runtime_start_cleanup_attempt_invalid");
                var cleanupContext = new AuthorizedSandboxContext(
                    fence, new EnvironmentEgressManager.AuthorizedSelection(
                        cleanupCancellationAuthorization, cleanupSavedSelection));
                var lateCleanup = await ReconcileNextLateResourceCleanupAsync(
                    caller, cleanupContext, cancellationToken, lease.OperationId, lease.ResourceGeneration,
                    requireCurrent, revalidateRunSelection: false)
                    .ConfigureAwait(false);
                if (await leaseStore.HasOutstandingLateResourceCleanupAsync(
                        fence, lease.OperationId, lease.ResourceGeneration, cancellationToken)
                    .ConfigureAwait(false))
                    return ToResult(lease) with { State = SandboxLeaseState.Releasing };
                return lateCleanup ?? ToResult(lease);
            }
            throw new RuntimeAuthorizationException("runtime_start_cleanup_attempt_stale");
        }
        var cancellationAuthorization = await egressManager.GetAuthorizedRunCancellationContextAsync(
            caller, owner, cancellationToken).ConfigureAwait(false);
        var savedSelection = lease.ProvisionIntent.SelectionSnapshot
            .Deserialize<EffectiveNetworkPolicySelection>(JsonOptions)
            ?? throw new RuntimeAuthorizationException("runtime_start_cleanup_attempt_invalid");
        if (savedSelection.ProjectId != projection.ProjectId || savedSelection.RunId != projection.RunId)
            throw new RuntimeAuthorizationException("runtime_start_cleanup_attempt_stale");
        var context = new AuthorizedSandboxContext(
            fence, new EnvironmentEgressManager.AuthorizedSelection(cancellationAuthorization, savedSelection));
        if (lease.State == SandboxLeaseState.Releasing)
        {
            if (!ownedRelease)
                throw new RuntimeAuthorizationException("runtime_start_cleanup_attempt_stale");
        }
        else
        {
            await requireCurrent(cancellationToken).ConfigureAwait(false);
            lease = await leaseStore.BeginRetirementAsync(
                fence,
                lease.ResourceGeneration,
                lease.ProviderFencingGeneration,
                SandboxRetirementReason.AuthorizedAbandon,
                releaseKey,
                new SandboxRetirementAuthorization(
                    cancellationAuthorization.Issuer,
                    cancellationAuthorization.ActorId,
                    cancellationAuthorization.MembershipRevision),
                terminalEvidence: null,
                cancellationToken).ConfigureAwait(false);
        }
        await requireCurrent(cancellationToken).ConfigureAwait(false);
        var reconciled = await ReconcileCurrentLeaseAsync(
            caller, context, networkPolicyGeneration: null, cancellationToken,
            lease.OperationId, lease.ResourceGeneration, requireCurrent, revalidateRunSelection: false,
            allowUnknownReleaseConfirmation: egressManager.IsCanonicalModeEnabled)
            .ConfigureAwait(false);
        var lateResource = await ReconcileNextLateResourceCleanupAsync(
            caller, context, cancellationToken, lease.OperationId, lease.ResourceGeneration,
            requireCurrent, revalidateRunSelection: false)
            .ConfigureAwait(false);
        if (await leaseStore.HasOutstandingLateResourceCleanupAsync(
                fence, lease.OperationId, lease.ResourceGeneration, cancellationToken)
            .ConfigureAwait(false))
            return (reconciled ?? ToResult(lease)) with { State = SandboxLeaseState.Releasing };
        return lateResource ?? reconciled ?? ToResult(lease);
    }

    /// <summary>Reads bounded provider-attempt history after checking run-bound placement-read authority.</summary>
    public async Task<SandboxProviderAttemptReadResponseV1> GetProviderAttemptsAsync(
        CurrentCallerRequest caller,
        string projectId,
        string runId,
        string environmentId,
        Guid operationId,
        CancellationToken cancellationToken)
    {
        if (operationId == Guid.Empty)
            throw new ArgumentException("A Sandbox operation ID is required.", nameof(operationId));
        var context = await AuthorizeAsync(
            caller, projectId, runId, environmentId, cancellationToken).ConfigureAwait(false);
        var attempts = await leaseStore.GetProviderAttemptsAsync(
            context.Fence, operationId, cancellationToken).ConfigureAwait(false);
        await EnsureUnchangedAsync(caller, context, cancellationToken).ConfigureAwait(false);
        return new(
            1,
            context.Fence,
            operationId,
            attempts.Select(SandboxProviderAttemptReceipt.From).ToImmutableArray());
    }

    /// <summary>Reads bounded late-resource cleanup history for the current Environment owner.</summary>
    public async Task<SandboxLateResourceCleanupReadResponseV1> GetLateResourceCleanupsAsync(
        CurrentCallerRequest caller,
        string projectId,
        string runId,
        string environmentId,
        CancellationToken cancellationToken)
    {
        var context = await AuthorizeAsync(
            caller, projectId, runId, environmentId, cancellationToken).ConfigureAwait(false);
        var (items, hasMore) = await leaseStore.GetLateResourceCleanupRecordsAsync(
            context.Fence, cancellationToken).ConfigureAwait(false);
        await EnsureUnchangedAsync(caller, context, cancellationToken).ConfigureAwait(false);
        return new(
            1,
            context.Fence,
            items.Select(item => item.Receipt).ToImmutableArray(),
            hasMore);
    }

    /// <summary>Reconciles an uncertain Sandbox provider operation using durable attempt and lease evidence.</summary>
    public async Task<EnvironmentSandboxResult?> ReconcileAsync(
        CurrentCallerRequest caller,
        string projectId,
        string runId,
        string environmentId,
        long? networkPolicyGeneration,
        CancellationToken cancellationToken)
    {
        var context = await AuthorizeAsync(
            caller, projectId, runId, environmentId, cancellationToken).ConfigureAwait(false);
        var result = await ReconcileCurrentLeaseAsync(
            caller, context, networkPolicyGeneration, cancellationToken).ConfigureAwait(false);
        var lateCleanupResult = await ReconcileNextLateResourceCleanupAsync(
            caller, context, cancellationToken).ConfigureAwait(false);
        return result ?? lateCleanupResult;
    }

    /// <summary>Reconciles a non-terminal lease using its durable provider intent and recorded attempt history.</summary>
    private async Task<EnvironmentSandboxResult?> ReconcileCurrentLeaseAsync(
        CurrentCallerRequest caller,
        AuthorizedSandboxContext context,
        long? networkPolicyGeneration,
        CancellationToken cancellationToken,
        Guid? expectedOperationId = null,
        long? expectedResourceGeneration = null,
        Func<CancellationToken, Task>? beforeCommitCheck = null,
        bool revalidateRunSelection = true,
        bool allowUnknownReleaseConfirmation = false)
    {
        async Task RevalidateOwnerAsync(CancellationToken token)
        {
            if (revalidateRunSelection)
                await EnsureUnchangedAsync(caller, context, token).ConfigureAwait(false);
            else
                await lifecycleStore.RequireActiveAsync(context.Fence, token).ConfigureAwait(false);
            if (beforeCommitCheck is not null)
                await beforeCommitCheck(token).ConfigureAwait(false);
        }

        var lease = await leaseStore.GetCurrentAsync(context.Fence, cancellationToken).ConfigureAwait(false);
        if (lease is null)
            return null;
        if ((expectedOperationId is null) != (expectedResourceGeneration is null) ||
            expectedOperationId is { } operationId &&
            (lease.OperationId != operationId || lease.ResourceGeneration != expectedResourceGeneration))
            throw new EnvironmentLifecycleException(
                "sandbox_recovery_attempt_stale",
                "The current Sandbox lease is not the exact saved operation and generation.");

        if (lease.State == SandboxLeaseState.Active && lease.ProvisionedResource is not null)
        {
            var describeRequest = CreateDescribeRequest(lease);
            var observation = (await sandboxProvider.DescribeAsync(describeRequest, cancellationToken)
                .ConfigureAwait(false)).ValidateFor(describeRequest);
            await EnsureUnchangedAsync(caller, context, cancellationToken).ConfigureAwait(false);
            if (observation.State == SandboxObservedState.Finished && observation.TerminalEvidence is { } evidence)
            {
                var detach = await ReadWorkspaceDetachmentAsync(context.Fence, lease, cancellationToken)
                    .ConfigureAwait(false);
                await RequireSuspendReleaseAsync(caller, detach.SuspendRelease, cancellationToken).ConfigureAwait(false);
                lease = await leaseStore.BeginRetirementAsync(
                    context.Fence,
                    lease.ResourceGeneration,
                    lease.ProviderFencingGeneration,
                    SandboxRetirementReason.Finished,
                    "finished-" + lease.OperationId.ToString("N"),
                    authorization: null,
                    evidence,
                    cancellationToken).ConfigureAwait(false);
                return await ReleaseRetiringLeaseAsync(caller, context, lease, cancellationToken)
                    .ConfigureAwait(false);
            }
            if (networkPolicyGeneration is > 0)
                return await ObserveAsync(
                    caller,
                    context,
                    lease,
                    networkPolicyGeneration.Value,
                    cancellationToken).ConfigureAwait(false);
            return ToResult(lease, observation);
        }

        if (lease.ProvisionedResource is null &&
            lease.ProviderRequestFingerprint is null &&
            lease.State is (SandboxLeaseState.Provisioning or SandboxLeaseState.Releasing))
        {
            lease = await leaseStore.CompleteProvisionAsync(
                lease.OperationId,
                context.Fence,
                provisionedResource: null,
                effectMayHaveApplied: false,
                cancellationToken).ConfigureAwait(false);
            await RevalidateOwnerAsync(cancellationToken).ConfigureAwait(false);
            return ToResult(lease);
        }

        if (lease.ProvisionedResource is null &&
            lease.ProviderRequestFingerprint is not null &&
            lease.State is (SandboxLeaseState.Provisioning or
                SandboxLeaseState.Releasing or
                SandboxLeaseState.ReconciliationRequired))
        {
            var owned = await sandboxProvider.ListOwnedAsync(
                new SandboxListOwnedRequest(
                    context.Fence,
                    lease.ProviderFencingGeneration,
                    lease.ProvisionIntent,
                    lease.CreatedAt ?? throw new EnvironmentLifecycleException(
                        "sandbox_lease_created_at_missing",
                        "The Sandbox lease has no persisted creation timestamp for startup budgets.")),
                cancellationToken).ConfigureAwait(false);
            var recovered = owned.Where(observation =>
                    observation.ProvisionOperationId == lease.OperationId &&
                    observation.FencingGeneration == lease.ProviderFencingGeneration &&
                    observation.Resource.Generation == lease.ResourceGeneration &&
                    observation.ProvisionedResource is not null)
                .ToArray();
            if (recovered.Length == 1)
            {
                var recoveredResource = recovered[0].ProvisionedResource!;
                _ = recovered[0].ValidateFor(new SandboxDescribeRequest(
                    context.Fence,
                    recovered[0].Resource,
                    lease.ProviderFencingGeneration,
                    recoveredResource.ProviderBinding,
                    lease.CreatedAt ?? throw new EnvironmentLifecycleException(
                        "sandbox_lease_created_at_missing",
                        "The Sandbox lease has no persisted creation timestamp for startup budgets.")));
                var providerAttemptId = await RequireProvisionAttemptIdAsync(
                    context.Fence, lease, cancellationToken).ConfigureAwait(false);
                lease = await leaseStore.CompleteProvisionAsync(
                    lease.OperationId,
                    context.Fence,
                    recoveredResource,
                    effectMayHaveApplied: true,
                    cancellationToken: CancellationToken.None,
                    providerAttemptId).ConfigureAwait(false);
                await RevalidateOwnerAsync(cancellationToken).ConfigureAwait(false);
                if (lease.State == SandboxLeaseState.Releasing)
                    return await ReleaseRetiringLeaseAsync(
                        caller, context, lease, cancellationToken, beforeCommitCheck, revalidateRunSelection,
                        allowUnknownReleaseConfirmation)
                        .ConfigureAwait(false);
                if (lease.State == SandboxLeaseState.Active && networkPolicyGeneration is > 0)
                    return await ObserveAsync(
                        caller,
                        context,
                        lease,
                        networkPolicyGeneration.Value,
                        cancellationToken).ConfigureAwait(false);
                return ToResult(lease);
            }
            if (recovered.Length > 1)
                throw new EnvironmentLifecycleException(
                    "sandbox_recovery_ambiguous",
                    "More than one exact Sandbox claim matches the durable owner operation.");
            if (recovered.Length == 0 &&
                lease.RetirementReason == SandboxRetirementReason.AuthorizedAbandon)
                return await ReleasePartialRetiringLeaseAsync(
                    caller, context, lease, cancellationToken, beforeCommitCheck, revalidateRunSelection)
                    .ConfigureAwait(false);
            if (recovered.Length == 0 &&
                lease.RetirementReason is null &&
                (lease.State is SandboxLeaseState.Provisioning or SandboxLeaseState.ReconciliationRequired) &&
                lease.IsCurrent &&
                lease.CurrentFencingGeneration == lease.ProviderFencingGeneration)
                return await ResumeProvisioningAsync(
                    caller, context, lease, cancellationToken).ConfigureAwait(false);
        }

        if (lease.State == SandboxLeaseState.Releasing)
            return await ReleaseRetiringLeaseAsync(
                caller, context, lease, cancellationToken, beforeCommitCheck, revalidateRunSelection,
                allowUnknownReleaseConfirmation)
                .ConfigureAwait(false);
        return ToResult(lease);
    }

    /// <summary>Claims and processes one due late-resource cleanup without changing the current Sandbox lease.</summary>
    private async Task<EnvironmentSandboxResult?> ReconcileNextLateResourceCleanupAsync(
        CurrentCallerRequest caller,
        AuthorizedSandboxContext context,
        CancellationToken cancellationToken,
        Guid? expectedOperationId = null,
        long? expectedResourceGeneration = null,
        Func<CancellationToken, Task>? beforeCommitCheck = null,
        bool revalidateRunSelection = true)
    {
        async Task RevalidateOwnerAsync(CancellationToken token)
        {
            if (revalidateRunSelection)
                await EnsureUnchangedAsync(caller, context, token).ConfigureAwait(false);
            else
                await lifecycleStore.RequireActiveAsync(context.Fence, token).ConfigureAwait(false);
            if (beforeCommitCheck is not null)
                await beforeCommitCheck(token).ConfigureAwait(false);
        }

        var cleanup = await leaseStore.ClaimNextLateResourceCleanupAsync(
            context.Fence,
            cancellationToken,
            expectedOperationId,
            expectedResourceGeneration).ConfigureAwait(false);
        if (cleanup is null)
            return null;

        await RevalidateOwnerAsync(cancellationToken).ConfigureAwait(false);
        (long TransitionRevision, long DataGeneration, RuntimeSuspendPlacementReleaseRequest? SuspendRelease)?
            detachment = null;
        if (cleanup.Lease.Fence == context.Fence)
        {
            detachment = await ReadWorkspaceDetachmentAsync(
                context.Fence, cleanup.Lease, cancellationToken).ConfigureAwait(false);
            await RequireSuspendReleaseAsync(caller, detachment.Value.SuspendRelease, cancellationToken)
                .ConfigureAwait(false);
        }
        var request = new SandboxReleaseRequest(
            cleanup.Lease.Fence,
            cleanup.ProvisionedResource.Resource,
            cleanup.Lease.ProviderFencingGeneration,
            cleanup.ProvisionedResource.ProviderBinding,
            cleanup.IdempotencyKey).Validate();
        var attemptReservation = await leaseStore.BeginProviderAttemptAsync(
            SandboxProviderAttemptRequest.ForLateResourceRelease(cleanup),
            context.Fence,
            cancellationToken).ConfigureAwait(false);
        if (attemptReservation.Attempt.State is not (
                SandboxProviderAttemptState.InProgress or SandboxProviderAttemptState.ResultRecorded) ||
            attemptReservation.Attempt.State == SandboxProviderAttemptState.InProgress &&
                attemptReservation.Replayed)
            throw new EnvironmentLifecycleException(
                "sandbox_provider_attempt_unresolved",
                "A prior late Sandbox cleanup attempt has no durable result; another release call was not started.",
                SandboxProviderAttemptReceipt.From(attemptReservation.Attempt));

        SandboxReleaseReceipt receipt;
        if (attemptReservation.Replayed)
        {
            receipt = attemptReservation.Attempt.Outcome is { } savedOutcome
                ? JsonSerializer.Deserialize<SandboxReleaseReceipt>(savedOutcome.GetRawText(), JsonOptions)
                    ?? throw new InvalidOperationException("The saved late Sandbox release outcome is empty.")
                : throw new EnvironmentLifecycleException(
                    "sandbox_provider_attempt_outcome_missing",
                    "The recorded late Sandbox release attempt has no receipt outcome.",
                    SandboxProviderAttemptReceipt.From(attemptReservation.Attempt));
        }
        else
        {
            try
            {
                await CheckLateCleanupAuthorityAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception authorityException) when (
                authorityException is ProjectsConfigApiException or
                    EnvironmentLifecycleException or
                    RuntimeAuthorizationException or
                    OperationCanceledException)
            {
                try
                {
                    await RecordLateCleanupFailureAsync(
                        new { errorCode = "late_cleanup_precondition_failed", effectMayHaveApplied = false },
                        effectMayHaveApplied: false,
                        failureCode: "late_cleanup_precondition_failed").ConfigureAwait(false);
                }
                catch (Exception recordException)
                {
                    throw new InvalidOperationException(
                        "The late Sandbox release was not started, but its no-effect result could not be durably recorded.",
                        new AggregateException(authorityException, recordException));
                }
                throw;
            }

            try
            {
                receipt = await sandboxProvider.ReleaseAsync(request, cancellationToken).ConfigureAwait(false);
            }
            catch (SandboxProviderException exception)
            {
                await RecordLateCleanupFailureAsync(
                    new { errorCode = exception.Code, effectMayHaveApplied = exception.EffectMayHaveApplied },
                    exception.EffectMayHaveApplied,
                    exception.Code).ConfigureAwait(false);
                throw;
            }
            catch (OperationCanceledException)
            {
                await RecordLateCleanupFailureAsync(
                    new { errorCode = "provider_cancelled", effectMayHaveApplied = true },
                    effectMayHaveApplied: true,
                    failureCode: "provider_cancelled").ConfigureAwait(false);
                throw;
            }
            catch (Exception exception) when (
                exception is IOException or HttpRequestException or TimeoutException or
                    ArgumentException or InvalidOperationException or JsonException)
            {
                await RecordLateCleanupFailureAsync(
                    new { errorCode = "provider_result_unknown", effectMayHaveApplied = true },
                    effectMayHaveApplied: true,
                    failureCode: "provider_result_unknown").ConfigureAwait(false);
                throw;
            }

            try
            {
                receipt = receipt.ValidateFor(request);
            }
            catch (ArgumentException)
            {
                await RecordLateCleanupFailureAsync(
                    JsonSerializer.SerializeToElement(receipt, JsonOptions),
                    effectMayHaveApplied: true,
                    failureCode: "provider_invalid_receipt").ConfigureAwait(false);
                throw;
            }
            await leaseStore.RecordProviderAttemptOutcomeAsync(
                attemptReservation.Attempt.AttemptId,
                cleanup.Lease.Fence,
                JsonSerializer.SerializeToElement(receipt, JsonOptions),
                effectMayHaveApplied: true,
                failureCode: null,
                CancellationToken.None).ConfigureAwait(false);
        }
        receipt = receipt.ValidateFor(request);
        if (detachment is { } currentDetachment)
        {
            await RevalidateOwnerAsync(cancellationToken).ConfigureAwait(false);
            await RequireSuspendReleaseAsync(caller, currentDetachment.SuspendRelease, cancellationToken)
                .ConfigureAwait(false);
            await DetachWorkspaceAfterSandboxReleaseAsync(
                context.Fence,
                cleanup.Lease,
                cancellationToken,
                beforeCommitCheck: CheckLateCleanupAuthorityAsync).ConfigureAwait(false);
        }
        await CheckLateCleanupAuthorityAsync(cancellationToken).ConfigureAwait(false);
        await leaseStore.CompleteLateResourceCleanupAsync(
            context.Fence,
            cleanup,
            receipt,
            CancellationToken.None,
            attemptReservation.Attempt.AttemptId).ConfigureAwait(false);
        return ToResult(cleanup.Lease);

        Task<SandboxProviderAttemptSnapshot> RecordLateCleanupFailureAsync<T>(
            T outcome,
            bool effectMayHaveApplied,
            string failureCode) =>
            leaseStore.RecordProviderAttemptOutcomeAsync(
                attemptReservation.Attempt.AttemptId,
                cleanup.Lease.Fence,
                JsonSerializer.SerializeToElement(outcome, JsonOptions),
                effectMayHaveApplied,
                failureCode,
                CancellationToken.None);

        async Task CheckLateCleanupAuthorityAsync(CancellationToken token)
        {
            await RevalidateOwnerAsync(token).ConfigureAwait(false);
            if (detachment is { } currentDetachment)
                await RequireSuspendReleaseAsync(caller, currentDetachment.SuspendRelease, token)
                    .ConfigureAwait(false);
        }
    }

    /// <summary>Continues a reserved provision operation after checking its provider attempt and exact saved request.</summary>
    private async Task<EnvironmentSandboxResult> ResumeProvisioningAsync(
        CurrentCallerRequest caller,
        AuthorizedSandboxContext context,
        SandboxLeaseSnapshot lease,
        CancellationToken cancellationToken)
    {
        lease = await RequireCurrentLeaseAsync(context.Fence, lease, cancellationToken).ConfigureAwait(false);
        var recovery = ReadProviderRecoveryIntent(lease);
        if (!JsonNode.DeepEquals(
                JsonNode.Parse(lease.ProvisionIntent.SelectionSnapshot.GetRawText()),
                JsonSerializer.SerializeToNode(context.Selection.RunSelection, JsonOptions)))
            throw new EnvironmentLifecycleException(
                "sandbox_recovery_selection_changed",
                "The current run selection differs from the immutable Sandbox provision selection.");
        var candidate = ResolveSandboxCandidate(context.Selection.RunSelection);
        if (candidate.Seam != ProviderSeam.Sandbox ||
            !string.Equals(candidate.ProviderId, lease.ProvisionIntent.ProviderId, StringComparison.Ordinal) ||
            !string.Equals(
                candidate.AdapterVersion.ToString(),
                lease.ProvisionIntent.AdapterVersion,
                StringComparison.Ordinal) ||
            candidate.OptionsSchemaVersion != lease.ProvisionIntent.OptionsSchemaVersion ||
            !string.Equals(candidate.OptionsRevision, lease.ProvisionIntent.OptionsRevision, StringComparison.Ordinal))
            throw new EnvironmentLifecycleException(
                "sandbox_recovery_binding_unavailable",
                "The exact selected Sandbox provider revision is unavailable for recovery.");
        var provisionRequest = new SandboxProvisionRequest(
            context.Fence,
            candidate,
            lease.ResourceGeneration,
            lease.ProviderFencingGeneration,
            lease.OperationId,
            recovery.EgressSelectorLabels,
            recovery.Workspace).Validate();
        var currentContext = await EnsureUnchangedAsync(caller, context, cancellationToken).ConfigureAwait(false);
        await lifecycleStore.RequireActiveAsync(context.Fence, cancellationToken).ConfigureAwait(false);
        var resumePodLabels = AgentSandboxProvider.BuildSandboxPodLabels(
            context.Fence.Owner,
            context.Fence.LifecycleGeneration,
            lease.ResourceGeneration,
            lease.ProviderFencingGeneration,
            lease.OperationId,
            recovery.EgressSelectorLabels,
            includeAgentHostLabels: sandboxOptions.AgentHost is not null);
        _ = await egressManager.VerifyNetworkForSandboxAsync(
            caller,
            context.Fence,
            currentContext.Selection,
            recovery.Request.NetworkPolicyGeneration,
            cancellationToken,
            runBoundRead: currentContext.RequiresRunBoundReadSelection,
            sandboxPodLabels: resumePodLabels).ConfigureAwait(false);
        await EnsureSandboxWorkspaceAttachedAsync(
            context,
            recovery,
            provisionRequest,
            cancellationToken).ConfigureAwait(false);
        currentContext = await EnsureUnchangedAsync(caller, context, cancellationToken).ConfigureAwait(false);
        await lifecycleStore.RequireActiveAsync(context.Fence, cancellationToken).ConfigureAwait(false);
        _ = await egressManager.VerifyNetworkForSandboxAsync(
            caller,
            context.Fence,
            currentContext.Selection,
            recovery.Request.NetworkPolicyGeneration,
            cancellationToken,
            runBoundRead: currentContext.RequiresRunBoundReadSelection,
            sandboxPodLabels: resumePodLabels).ConfigureAwait(false);
        lease = await RequireCurrentLeaseAsync(context.Fence, lease, cancellationToken).ConfigureAwait(false);

        SandboxProvisionedResource provisioned;
        await (egressAuditStore ?? throw new InvalidOperationException(
            "The Environment egress audit store is not configured."))
            .RegisterOwnerAsync(context.Fence.Owner, cancellationToken).ConfigureAwait(false);
        var attemptReservation = await leaseStore.BeginProviderAttemptAsync(
            SandboxProviderAttemptRequest.ForProvision(lease),
            cancellationToken).ConfigureAwait(false);
        if (attemptReservation.Replayed ||
            attemptReservation.Attempt.State != SandboxProviderAttemptState.InProgress)
            throw new EnvironmentLifecycleException(
                "sandbox_provider_attempt_unresolved",
                "A durable Sandbox provider attempt already exists; another provision call was not started.",
                SandboxProviderAttemptReceipt.From(attemptReservation.Attempt));
        var providerAttemptId = attemptReservation.Attempt.AttemptId;
        try
        {
            provisioned = await sandboxProvider.ProvisionAsync(
                provisionRequest, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (
            exception is SandboxProviderException or IOException or HttpRequestException or TimeoutException)
        {
            _ = await leaseStore.CompleteProvisionAsync(
                lease.OperationId,
                context.Fence,
                provisionedResource: null,
                effectMayHaveApplied: true,
                cancellationToken: CancellationToken.None,
                providerAttemptId,
                providerErrorCode: exception is SandboxProviderException providerException
                    ? providerException.Code
                    : "provider_result_unknown").ConfigureAwait(false);
            throw;
        }

        lease = await leaseStore.CompleteProvisionAsync(
            lease.OperationId,
            context.Fence,
            provisioned,
            effectMayHaveApplied: true,
            cancellationToken: CancellationToken.None,
            providerAttemptId).ConfigureAwait(false);
        await EnsureUnchangedAsync(caller, context, cancellationToken).ConfigureAwait(false);
        if (lease.State == SandboxLeaseState.Releasing)
            return await ReleaseRetiringLeaseAsync(caller, context, lease, cancellationToken).ConfigureAwait(false);
        if (lease.State == SandboxLeaseState.Active && lease.IsCurrent && recovery.Request.NetworkPolicyGeneration > 0)
            return await ObserveAsync(
                caller,
                context,
                lease,
                recovery.Request.NetworkPolicyGeneration,
                cancellationToken).ConfigureAwait(false);
        return ToResult(lease);
    }

    /// <summary>Requires the persisted workspace attachment to match the Sandbox resource and volume generations.</summary>
    private async Task EnsureSandboxWorkspaceAttachedAsync(
        AuthorizedSandboxContext context,
        SandboxProviderRecoveryIntent recovery,
        SandboxProvisionRequest provisionRequest,
        CancellationToken cancellationToken)
    {
        var plannedResource = SandboxResourceIdentity.CreatePlannedReference(
            provisionRequest.Candidate.ProviderId,
            provisionRequest.Candidate.OptionsRevision,
            context.Fence,
            provisionRequest.ResourceGeneration,
            provisionRequest.FencingGeneration,
            provisionRequest.OperationId);
        var workspace = await ReadWorkspaceAsync(
            context.Fence,
            context.Selection.RunSelection,
            recovery.Request,
            cancellationToken).ConfigureAwait(false);
        await VerifyWorkspaceClusterIdentityAsync(workspace, cancellationToken).ConfigureAwait(false);
        var expectedAttachment = NegotiateWorkspace(
            context.Fence, recovery.Request, workspace, plannedResource);
        if (!SameSandboxWorkspaceAttachment(expectedAttachment, provisionRequest.Workspace))
            throw new EnvironmentLifecycleException(
                "sandbox_recovery_intent_invalid",
                "The current Workspace does not match the immutable Sandbox attachment request.");

        var targetRevision = recovery.WorkspaceAttachmentTransitionRevision;
        if (workspace.Snapshot.Phase == EnvironmentWorkspaceVolumeState.Bound &&
            workspace.Snapshot.TransitionRevision + 1 == targetRevision)
        {
            await AttachWorkspaceForSandboxAsync(
                context.Fence,
                provisionRequest.OperationId,
                workspace.Snapshot,
                targetRevision,
                cancellationToken).ConfigureAwait(false);
        }
        else if (workspace.Snapshot.Phase != EnvironmentWorkspaceVolumeState.Attached ||
                 workspace.Snapshot.TransitionRevision != targetRevision)
        {
            throw new EnvironmentLifecycleException(
                "workspace_attachment_state_invalid",
                "The Workspace is not at the exact persisted Sandbox attachment revision.");
        }

        var attached = await ReadWorkspaceAsync(
            context.Fence,
            context.Selection.RunSelection,
            recovery.Request,
            cancellationToken).ConfigureAwait(false);
        if (attached.Snapshot.Phase != EnvironmentWorkspaceVolumeState.Attached ||
            attached.Snapshot.TransitionRevision != targetRevision ||
            !SameSandboxWorkspaceAttachment(
                NegotiateWorkspace(context.Fence, recovery.Request, attached, plannedResource),
                provisionRequest.Workspace))
            throw new EnvironmentLifecycleException(
                "workspace_attachment_completion_invalid",
                "The Workspace owner did not preserve the exact Sandbox attachment during recovery.");
    }

    /// <summary>Records partial retirement while retaining unresolved Sandbox or workspace cleanup for reconciliation.</summary>
    private async Task<EnvironmentSandboxResult> ReleasePartialRetiringLeaseAsync(
        CurrentCallerRequest caller,
        AuthorizedSandboxContext context,
        SandboxLeaseSnapshot lease,
        CancellationToken cancellationToken,
        Func<CancellationToken, Task>? beforeCommitCheck = null,
        bool revalidateRunSelection = true)
    {
        async Task RevalidateOwnerAsync(CancellationToken token)
        {
            if (revalidateRunSelection)
                await EnsureUnchangedAsync(caller, context, token).ConfigureAwait(false);
            else
                await lifecycleStore.RequireActiveAsync(context.Fence, token).ConfigureAwait(false);
            if (beforeCommitCheck is not null)
                await beforeCommitCheck(token).ConfigureAwait(false);
        }

        lease = await RequireCurrentLeaseAsync(context.Fence, lease, cancellationToken).ConfigureAwait(false);
        var request = new SandboxPartialReleaseRequest(context.Fence, lease).Validate();
        await RevalidateOwnerAsync(cancellationToken).ConfigureAwait(false);
        var attemptReservation = await leaseStore.BeginProviderAttemptAsync(
            SandboxProviderAttemptRequest.ForPartialRelease(lease),
            cancellationToken).ConfigureAwait(false);
        if (attemptReservation.Attempt.State is not (
                SandboxProviderAttemptState.InProgress or SandboxProviderAttemptState.ResultRecorded) ||
            attemptReservation.Attempt.State == SandboxProviderAttemptState.InProgress &&
                attemptReservation.Replayed)
            throw new EnvironmentLifecycleException(
                "sandbox_provider_attempt_unresolved",
                "A prior Sandbox partial-release attempt has no durable result; another call was not started.",
                SandboxProviderAttemptReceipt.From(attemptReservation.Attempt));

        SandboxPartialReleaseReceipt receipt;
        if (attemptReservation.Replayed)
        {
            receipt = attemptReservation.Attempt.Outcome is { } savedOutcome
                ? JsonSerializer.Deserialize<SandboxPartialReleaseReceipt>(
                    savedOutcome.GetRawText(), JsonOptions)
                    ?? throw new InvalidOperationException("The saved Sandbox partial-release outcome is empty.")
                : throw new EnvironmentLifecycleException(
                    "sandbox_provider_attempt_outcome_missing",
                    "The recorded Sandbox partial-release attempt has no receipt outcome.",
                    SandboxProviderAttemptReceipt.From(attemptReservation.Attempt));
        }
        else
        {
            try
            {
                receipt = await sandboxProvider.ReleasePartialAsync(request, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (SandboxProviderException exception)
            {
                await RecordPartialReleaseFailureAsync(
                    new { errorCode = exception.Code, effectMayHaveApplied = exception.EffectMayHaveApplied },
                    exception.EffectMayHaveApplied,
                    exception.Code).ConfigureAwait(false);
                throw;
            }
            catch (OperationCanceledException)
            {
                await RecordPartialReleaseFailureAsync(
                    new { errorCode = "provider_cancelled", effectMayHaveApplied = true },
                    effectMayHaveApplied: true,
                    failureCode: "provider_cancelled").ConfigureAwait(false);
                throw;
            }
            catch (Exception exception) when (
                exception is IOException or HttpRequestException or TimeoutException or
                    ArgumentException or InvalidOperationException or JsonException)
            {
                await RecordPartialReleaseFailureAsync(
                    new { errorCode = "provider_result_unknown", effectMayHaveApplied = true },
                    effectMayHaveApplied: true,
                    failureCode: "provider_result_unknown").ConfigureAwait(false);
                throw;
            }

            try
            {
                receipt = receipt.ValidateFor(request);
            }
            catch (ArgumentException)
            {
                await RecordPartialReleaseFailureAsync(
                    JsonSerializer.SerializeToElement(receipt, JsonOptions),
                    effectMayHaveApplied: true,
                    failureCode: "provider_invalid_receipt").ConfigureAwait(false);
                throw;
            }
            await leaseStore.RecordProviderAttemptOutcomeAsync(
                attemptReservation.Attempt.AttemptId,
                context.Fence,
                JsonSerializer.SerializeToElement(receipt, JsonOptions),
                effectMayHaveApplied: true,
                failureCode: null,
                CancellationToken.None).ConfigureAwait(false);
        }
        receipt = receipt.ValidateFor(request);
        await RevalidateOwnerAsync(cancellationToken).ConfigureAwait(false);
        var current = await RequireCurrentLeaseAsync(context.Fence, lease, cancellationToken).ConfigureAwait(false);
        _ = receipt.ValidateFor(new SandboxPartialReleaseRequest(context.Fence, current));
        await DetachWorkspaceAfterSandboxReleaseAsync(
            context.Fence,
            current,
            cancellationToken,
            allowUnprovisionedResource: true).ConfigureAwait(false);
        await RevalidateOwnerAsync(cancellationToken).ConfigureAwait(false);
        _ = await RequireCurrentLeaseAsync(context.Fence, lease, cancellationToken).ConfigureAwait(false);
        var released = await leaseStore.CompletePartialReleaseAsync(
            new SandboxPartialReleaseCompletionRequest(context.Fence, receipt)
            {
                ProviderAttemptId = attemptReservation.Attempt.AttemptId
            },
            CancellationToken.None).ConfigureAwait(false);
        if (await leaseStore.HasOutstandingLateResourceCleanupAsync(
                context.Fence, released.OperationId, released.ResourceGeneration, cancellationToken)
            .ConfigureAwait(false))
            return ToResult(released) with { State = SandboxLeaseState.Releasing };
        return ToResult(released);

        Task<SandboxProviderAttemptSnapshot> RecordPartialReleaseFailureAsync<T>(
            T outcome,
            bool effectMayHaveApplied,
            string failureCode) =>
            leaseStore.RecordProviderAttemptOutcomeAsync(
                attemptReservation.Attempt.AttemptId,
                context.Fence,
                JsonSerializer.SerializeToElement(outcome, JsonOptions),
                effectMayHaveApplied,
                failureCode,
                CancellationToken.None);
    }

    /// <summary>Requires the lease revision, provider fence, resource, and owner generation to remain current.</summary>
    private async Task<SandboxLeaseSnapshot> RequireCurrentLeaseAsync(
        EnvironmentGenerationFence fence,
        SandboxLeaseSnapshot expected,
        CancellationToken cancellationToken)
    {
        var current = await leaseStore.GetCurrentAsync(fence, cancellationToken).ConfigureAwait(false);
        if (current is null ||
            current.OperationId != expected.OperationId ||
            current.ResourceGeneration != expected.ResourceGeneration ||
            current.State != expected.State ||
            current.CurrentFencingGeneration != expected.CurrentFencingGeneration ||
            current.ProviderFencingGeneration != expected.ProviderFencingGeneration ||
            current.LeaseRevision != expected.LeaseRevision)
            throw new EnvironmentLifecycleException(
                "sandbox_fence_stale",
                "The Sandbox lease changed before its recovery effect could proceed.");
        return current;
    }

    /// <summary>Reads provider readiness and verifies workspace and network evidence before marking dispatch ready.</summary>
    private async Task<EnvironmentSandboxResult> ObserveAsync(
        CurrentCallerRequest caller,
        AuthorizedSandboxContext context,
        SandboxLeaseSnapshot lease,
        long networkPolicyGeneration,
        CancellationToken cancellationToken)
    {
        _ = await egressManager.VerifyNetworkForSandboxAsync(
            caller, context.Fence, context.Selection, networkPolicyGeneration, cancellationToken,
            runBoundRead: context.RequiresRunBoundReadSelection,
            firstStartOwner: context.FirstStartOwner,
            isChild: context.IsChildFirstStart)
            .ConfigureAwait(false);
        var describeRequest = CreateDescribeRequest(lease);
        var observation = (await sandboxProvider.DescribeAsync(
            describeRequest, cancellationToken).ConfigureAwait(false)).ValidateFor(describeRequest);
        var currentContext = await EnsureUnchangedAsync(caller, context, cancellationToken).ConfigureAwait(false);
        var currentLease = await leaseStore.GetCurrentAsync(context.Fence, cancellationToken).ConfigureAwait(false);
        if (currentLease is null ||
            currentLease.OperationId != lease.OperationId ||
            currentLease.CurrentFencingGeneration != lease.CurrentFencingGeneration ||
            currentLease.State != lease.State)
            throw new EnvironmentLifecycleException(
                "sandbox_fence_stale",
                "The Sandbox lease changed during provider observation.");
        _ = await egressManager.VerifyNetworkForSandboxAsync(
            caller, context.Fence, currentContext.Selection, networkPolicyGeneration, cancellationToken,
            runBoundRead: currentContext.RequiresRunBoundReadSelection,
            firstStartOwner: currentContext.FirstStartOwner,
            isChild: currentContext.IsChildFirstStart)
            .ConfigureAwait(false);
        if (observation.State is not (SandboxObservedState.Finished or SandboxObservedState.Absent))
            observation = observation with { VerifiedNetworkGeneration = networkPolicyGeneration };
        observation = observation.ValidateFor(CreateDescribeRequest(lease));
        return ToResult(currentLease, observation);
    }

    /// <summary>Deletes the retiring resource, detaches its workspace, and commits release under the current fence.</summary>
    private async Task<EnvironmentSandboxResult> ReleaseRetiringLeaseAsync(
        CurrentCallerRequest caller,
        AuthorizedSandboxContext context,
        SandboxLeaseSnapshot lease,
        CancellationToken cancellationToken,
        Func<CancellationToken, Task>? beforeCommitCheck = null,
        bool revalidateRunSelection = true,
        bool allowUnknownReleaseConfirmation = false)
    {
        if (lease.State != SandboxLeaseState.Releasing || lease.ProvisionedResource is null)
            return ToResult(lease);
        async Task RevalidateAsync(CancellationToken token)
        {
            if (revalidateRunSelection)
                await EnsureUnchangedAsync(caller, context, token).ConfigureAwait(false);
            else
                await lifecycleStore.RequireActiveAsync(context.Fence, token).ConfigureAwait(false);
            if (beforeCommitCheck is not null)
                await beforeCommitCheck(token).ConfigureAwait(false);
        }

        var expectedResource = lease.ProvisionedResource.Resource;
        var currentLease = await leaseStore.GetCurrentAsync(context.Fence, cancellationToken).ConfigureAwait(false);
        if (currentLease is null ||
            currentLease.OperationId != lease.OperationId ||
            currentLease.State != SandboxLeaseState.Releasing ||
            currentLease.ResourceGeneration != lease.ResourceGeneration ||
            currentLease.ProviderFencingGeneration != lease.ProviderFencingGeneration ||
            currentLease.CurrentFencingGeneration != lease.CurrentFencingGeneration ||
            currentLease.ProvisionedResource?.Resource != expectedResource)
            throw new EnvironmentLifecycleException(
                "sandbox_fence_stale",
                "The Sandbox lease is no longer the exact current retiring resource.");
        lease = currentLease;
        await RevalidateAsync(cancellationToken).ConfigureAwait(false);
        var detachment = await ReadWorkspaceDetachmentAsync(
            context.Fence, lease, cancellationToken).ConfigureAwait(false);
        await RequireSuspendReleaseAsync(caller, detachment.SuspendRelease, cancellationToken).ConfigureAwait(false);
        var provisionedResource = lease.ProvisionedResource
            ?? throw new EnvironmentLifecycleException(
                "sandbox_resource_unknown",
                "The retiring Sandbox lease no longer has its exact provider resource.");
        var releaseRequest = new SandboxReleaseRequest(
            context.Fence,
            provisionedResource.Resource,
            lease.ProviderFencingGeneration,
            provisionedResource.ProviderBinding,
            lease.ReleaseIdempotencyKey
                ?? throw new EnvironmentLifecycleException(
                    "sandbox_release_intent_missing",
                    "The retiring Sandbox lease is missing its durable release idempotency key.")).Validate();
        var expectedAttemptRequest = SandboxProviderAttemptRequest.ForRelease(lease, provisionedResource);
        Guid attemptId;
        SandboxReleaseReceipt receipt;
        var recoveredUnknownAttempt = false;
        try
        {
            var attemptReservation = await leaseStore.BeginProviderAttemptAsync(
                expectedAttemptRequest,
                cancellationToken).ConfigureAwait(false);
            if (attemptReservation.Attempt.State is not (
                    SandboxProviderAttemptState.InProgress or SandboxProviderAttemptState.ResultRecorded) ||
                attemptReservation.Attempt.State == SandboxProviderAttemptState.InProgress &&
                    attemptReservation.Replayed)
                throw new EnvironmentLifecycleException(
                    "sandbox_provider_attempt_unresolved",
                    "A prior Sandbox release attempt has no durable result; another release call was not started.",
                    SandboxProviderAttemptReceipt.From(attemptReservation.Attempt));

            attemptId = attemptReservation.Attempt.AttemptId;
            if (attemptReservation.Replayed)
            {
                receipt = attemptReservation.Attempt.Outcome is { } savedOutcome
                    ? JsonSerializer.Deserialize<SandboxReleaseReceipt>(savedOutcome.GetRawText(), JsonOptions)
                        ?? throw new InvalidOperationException("The saved Sandbox release outcome is empty.")
                    : throw new EnvironmentLifecycleException(
                        "sandbox_provider_attempt_outcome_missing",
                        "The recorded Sandbox release attempt has no receipt outcome.",
                        SandboxProviderAttemptReceipt.From(attemptReservation.Attempt));
            }
            else
            {
                try
                {
                    await RevalidateAsync(cancellationToken).ConfigureAwait(false);
                    receipt = await sandboxProvider.ReleaseAsync(releaseRequest, cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (SandboxProviderException exception)
                {
                    await RecordReleaseFailureAsync(
                        attemptId,
                        new { errorCode = exception.Code, effectMayHaveApplied = exception.EffectMayHaveApplied },
                        exception.EffectMayHaveApplied,
                        exception.Code).ConfigureAwait(false);
                    throw;
                }
                catch (OperationCanceledException)
                {
                    await RecordReleaseFailureAsync(
                        attemptId,
                        new { errorCode = "provider_cancelled", effectMayHaveApplied = true },
                        effectMayHaveApplied: true,
                        failureCode: "provider_cancelled").ConfigureAwait(false);
                    throw;
                }
                catch (Exception exception) when (
                    exception is IOException or HttpRequestException or TimeoutException or
                        ArgumentException or InvalidOperationException or JsonException)
                {
                    await RecordReleaseFailureAsync(
                        attemptId,
                        new { errorCode = "provider_result_unknown", effectMayHaveApplied = true },
                        effectMayHaveApplied: true,
                        failureCode: "provider_result_unknown").ConfigureAwait(false);
                    throw;
                }

                try
                {
                    receipt = receipt.ValidateFor(releaseRequest);
                }
                catch (ArgumentException)
                {
                    await RecordReleaseFailureAsync(
                        attemptId,
                        JsonSerializer.SerializeToElement(receipt, JsonOptions),
                        effectMayHaveApplied: true,
                        failureCode: "provider_invalid_receipt").ConfigureAwait(false);
                    throw;
                }
                await leaseStore.RecordProviderAttemptOutcomeAsync(
                    attemptId,
                    lease.Fence,
                    JsonSerializer.SerializeToElement(receipt, JsonOptions),
                    effectMayHaveApplied: true,
                    failureCode: null,
                    CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch (EnvironmentLifecycleException exception)
            when (allowUnknownReleaseConfirmation && exception.Code == "sandbox_provider_attempt_unresolved")
        {
            var recovered = await TryRecoverUnknownReleaseAttemptAsync(
                caller,
                context,
                lease,
                detachment.SuspendRelease,
                releaseRequest,
                expectedAttemptRequest,
                exception,
                RevalidateAsync,
                cancellationToken).ConfigureAwait(false);
            if (recovered is null)
                throw;
            attemptId = recovered.Value.AttemptId;
            receipt = recovered.Value.Receipt;
            recoveredUnknownAttempt = true;
        }
        receipt = receipt.ValidateFor(releaseRequest);
        var current = await leaseStore.GetCurrentAsync(context.Fence, cancellationToken).ConfigureAwait(false);
        if (current is null ||
            current.OperationId != lease.OperationId ||
            current.State != SandboxLeaseState.Releasing ||
            current.CurrentFencingGeneration != lease.CurrentFencingGeneration)
            throw new EnvironmentLifecycleException(
                "sandbox_fence_stale",
                "The Sandbox lease changed during provider release; the receipt was not accepted.");
        if (recoveredUnknownAttempt)
            await EnsureNoPendingLateCleanupAsync(context.Fence, cancellationToken).ConfigureAwait(false);
        await RevalidateAsync(cancellationToken).ConfigureAwait(false);
        await RequireSuspendReleaseAsync(caller, detachment.SuspendRelease, cancellationToken).ConfigureAwait(false);
        var detachGuard = recoveredUnknownAttempt
            ? new SandboxReleaseDetachGuard(
                lease.OperationId,
                lease.ResourceGeneration,
                lease.ProviderFencingGeneration,
                lease.CurrentFencingGeneration,
                attemptId,
                expectedAttemptRequest.RequestFingerprint)
            : null;
        await DetachWorkspaceAfterSandboxReleaseAsync(
            context.Fence,
            lease,
            cancellationToken,
            beforeCommitCheck: CheckReleaseAuthorityAsync,
            releaseGuard: detachGuard).ConfigureAwait(false);
        await RevalidateAsync(cancellationToken).ConfigureAwait(false);
        await RequireSuspendReleaseAsync(caller, detachment.SuspendRelease, cancellationToken).ConfigureAwait(false);
        current = await leaseStore.GetCurrentAsync(context.Fence, cancellationToken).ConfigureAwait(false);
        if (current is null ||
            current.OperationId != lease.OperationId ||
            current.State != SandboxLeaseState.Releasing ||
            current.CurrentFencingGeneration != lease.CurrentFencingGeneration)
            throw new EnvironmentLifecycleException(
                "sandbox_fence_stale",
                "The Sandbox lease changed while its Workspace attachment was being released.");
        var released = await leaseStore.CompleteReleaseAsync(
            lease.OperationId,
            context.Fence,
            lease.ProviderFencingGeneration,
            receipt,
            CancellationToken.None,
            CheckReleaseAuthorityAsync,
            attemptId).ConfigureAwait(false);
        return ToResult(released);

        async Task CheckReleaseAuthorityAsync(CancellationToken token)
        {
            await RevalidateAsync(token).ConfigureAwait(false);
            await RequireSuspendReleaseAsync(caller, detachment.SuspendRelease, token).ConfigureAwait(false);
        }

        Task<SandboxProviderAttemptSnapshot> RecordReleaseFailureAsync<T>(
            Guid attemptId,
            T outcome,
            bool effectMayHaveApplied,
            string failureCode) =>
            leaseStore.RecordProviderAttemptOutcomeAsync(
                attemptId,
                lease.Fence,
                JsonSerializer.SerializeToElement(outcome, JsonOptions),
                effectMayHaveApplied,
                failureCode,
                CancellationToken.None);
    }

    private async Task<(Guid AttemptId, SandboxReleaseReceipt Receipt)?> TryRecoverUnknownReleaseAttemptAsync(
        CurrentCallerRequest caller,
        AuthorizedSandboxContext context,
        SandboxLeaseSnapshot lease,
        RuntimeSuspendPlacementReleaseRequest? suspendRelease,
        SandboxReleaseRequest releaseRequest,
        SandboxProviderAttemptRequest expectedAttemptRequest,
        EnvironmentLifecycleException unresolvedException,
        Func<CancellationToken, Task> revalidateAsync,
        CancellationToken cancellationToken)
    {
        if (unresolvedException.ProviderAttempt is { } rejected)
        {
            if (rejected.State != SandboxProviderAttemptState.Unknown ||
                rejected.OperationId != lease.OperationId ||
                rejected.LifecycleGeneration != context.Fence.LifecycleGeneration ||
                rejected.ResourceGeneration != lease.ResourceGeneration ||
                rejected.ProviderFencingGeneration != lease.ProviderFencingGeneration ||
                rejected.EffectKind != SandboxProviderEffectKind.Release ||
                !string.Equals(
                    rejected.RequestFingerprint,
                    expectedAttemptRequest.RequestFingerprint,
                    StringComparison.Ordinal))
                return null;
        }

        var attempts = await leaseStore.GetProviderAttemptsAsync(
            context.Fence,
            lease.OperationId,
            cancellationToken).ConfigureAwait(false);
        if (attempts.Any(attempt =>
                attempt.State is SandboxProviderAttemptState.InProgress or
                    SandboxProviderAttemptState.LegacyUnknown))
            return null;

        SandboxProviderAttemptSnapshot? recoveredAttempt = null;
        foreach (var attempt in attempts)
        {
            if (attempt.State == SandboxProviderAttemptState.Unknown)
            {
                if (attempt.Request != expectedAttemptRequest ||
                    (unresolvedException.ProviderAttempt is { } rejectedAttempt &&
                     attempt.AttemptId != rejectedAttempt.AttemptId) ||
                    recoveredAttempt is not null)
                    return null;
                recoveredAttempt = attempt;
            }
        }
        if (recoveredAttempt is null)
            return null;

        await EnsureNoPendingLateCleanupAsync(context.Fence, cancellationToken).ConfigureAwait(false);
        await revalidateAsync(cancellationToken).ConfigureAwait(false);
        await RequireSuspendReleaseAsync(caller, suspendRelease, cancellationToken).ConfigureAwait(false);

        var confirmedReceipt = await sandboxProvider.ConfirmReleaseAbsentAsync(
            releaseRequest,
            cancellationToken).ConfigureAwait(false);
        if (confirmedReceipt is null)
            return null;

        confirmedReceipt = confirmedReceipt.ValidateFor(releaseRequest);
        if (confirmedReceipt.Disposition != SandboxReleaseDisposition.KnownOwnedAbsent)
            throw new EnvironmentLifecycleException(
                "sandbox_release_receipt_mismatch",
                "Confirmed Sandbox absence must return a KnownOwnedAbsent receipt.");

        return (recoveredAttempt.AttemptId, confirmedReceipt);
    }

    private async Task EnsureNoPendingLateCleanupAsync(
        EnvironmentGenerationFence fence,
        CancellationToken cancellationToken)
    {
        var lateCleanups = await leaseStore.GetLateResourceCleanupRecordsAsync(fence, cancellationToken)
            .ConfigureAwait(false);
        if (lateCleanups.Items.Any(item => item.Receipt.ReleaseReceipt is null))
            throw new EnvironmentLifecycleException(
                "sandbox_late_cleanup_pending",
                "A late Sandbox resource must be cleaned up before another provider effect can begin.");
    }

    /// <summary>Reads the exact run selection, confirms authorization is stable, and requires an active Environment.</summary>
    private async Task<AuthorizedSandboxContext> AuthorizeAsync(
        CurrentCallerRequest caller,
        string projectId,
        string runId,
        string environmentId,
        CancellationToken cancellationToken,
        bool requireRunBoundReadSelection = false)
    {
        ArgumentNullException.ThrowIfNull(caller);
        EnvironmentOwnerIdentity owner;
        EnvironmentEgressManager.AuthorizedSelection selection;
        if (requireRunBoundReadSelection)
        {
            var runBound = await egressManager.GetAuthorizedRunEnvironmentPlacementReadAsync(
                caller, projectId, runId, environmentId, cancellationToken).ConfigureAwait(false);
            owner = runBound.Owner;
            selection = await egressManager.GetAuthorizedRunEnvironmentSelectionAsync(
                caller, owner, cancellationToken).ConfigureAwait(false);
            if (!EnvironmentEgressManager.SameAuthorizationContext(
                    runBound.Authorization, selection.Authorization))
                throw new ProjectsConfigApiException(
                    "authorization_changed",
                    "Projects authorization changed while the run-bound Sandbox owner was resolved.");
        }
        else
        {
            var initialAuthorization = await projects.GetAuthorizationContextAsync(
                caller, cancellationToken).ConfigureAwait(false);
            owner = new EnvironmentOwnerIdentity(
                initialAuthorization.TenantId,
                projectId,
                runId,
                environmentId);
            selection = await egressManager.GetAuthorizedRunSelectionAsync(
                caller, owner, cancellationToken).ConfigureAwait(false);
            if (!EnvironmentEgressManager.SameAuthorizationContext(
                    initialAuthorization, selection.Authorization))
                throw new ProjectsConfigApiException(
                    "authorization_changed",
                    "Projects authorization changed while the Sandbox owner was resolved.");
        }
        var lifecycle = await lifecycleStore.GetAsync(owner, cancellationToken).ConfigureAwait(false)
            ?? throw new EnvironmentLifecycleException(
                "environment_unknown",
                "The exact Environment owner tuple is not registered.");
        await lifecycleStore.RequireActiveAsync(lifecycle.Fence, cancellationToken).ConfigureAwait(false);
        return new(lifecycle.Fence, selection, requireRunBoundReadSelection);
    }

    private async Task<AuthorizedSandboxContext> EnsureP1AuthorizationUnchangedAsync(
        CurrentCallerRequest caller,
        AuthorizedSandboxContext context,
        CancellationToken cancellationToken)
    {
        var latest = await egressManager.GetAuthorizedRunEnvironmentSelectionAsync(
            caller, context.Fence.Owner, cancellationToken).ConfigureAwait(false);
        if (!EnvironmentEgressManager.SameAuthorizationContext(
                context.Selection.Authorization,
                latest.Authorization) ||
            !JsonNode.DeepEquals(
                JsonSerializer.SerializeToNode(context.Selection.RunSelection, JsonOptions),
                JsonSerializer.SerializeToNode(latest.RunSelection, JsonOptions)))
            throw new ProjectsConfigApiException(
                "authorization_changed",
                "The run-bound ReadRunSelection authority or immutable run selection changed during P1 Sandbox creation.");
        return context with { Selection = latest };
    }

    /// <summary>Reads the volume and requires a strict-consistency workspace specification for this Environment.</summary>
    private async Task<WorkspaceContext> ReadWorkspaceAsync(
        EnvironmentGenerationFence fence,
        EffectiveNetworkPolicySelection selection,
        SandboxProvisionApiRequest request,
        CancellationToken cancellationToken)
    {
        var snapshot = await lifecycleStore.GetWorkspaceVolumeAsync(
            fence, request.VolumeId, cancellationToken).ConfigureAwait(false)
            ?? throw new EnvironmentLifecycleException(
                "workspace_volume_unknown",
                "The exact owner-scoped Workspace volume does not exist.");
        if (snapshot.ResourceGeneration != request.VolumeResourceGeneration ||
            snapshot.DataGeneration != request.DataGeneration ||
            snapshot.Phase is not (EnvironmentWorkspaceVolumeState.Bound or
                EnvironmentWorkspaceVolumeState.Attached) ||
            snapshot.Resource is null ||
            snapshot.ProviderBinding is null)
            throw new EnvironmentLifecycleException(
                "workspace_generation_mismatch",
                "The requested Workspace resource or data generation is not the current ready owner generation.");

        var spec = JsonSerializer.Deserialize<WorkspaceVolumeSpec>(snapshot.Specification, JsonOptions)
            ?? throw new EnvironmentLifecycleException(
                "workspace_specification_invalid",
                "The stored Workspace volume specification is invalid.");
        if (spec.ProjectId != fence.Owner.ProjectId ||
            spec.VolumeId != request.VolumeId ||
            !spec.AllowsEnvironment(fence.Owner.ProjectId, fence.Owner.EnvironmentId) ||
            spec.Consistency != WorkspaceVolumeConsistency.Strict)
            throw new NotSupportedException(
                "The selected Workspace volume is not authorized for this Environment or is unsupported.");

        var storageSelection = GetExclusiveCandidate(selection, ProviderSeam.Storage);
        var binding = snapshot.ProviderBinding.ValidateFor(snapshot.Resource);
        if (storageSelection.ProviderId != snapshot.Resource.ProviderId ||
            storageSelection.ProviderId != AzureFilesCsiProviderMetadata.ProviderId ||
            storageSelection.AdapterVersion != binding.AdapterVersion ||
            storageSelection.OptionsSchemaVersion != binding.OptionsSchemaVersion ||
            storageSelection.OptionsRevision != binding.OptionsRevision)
            throw new NotSupportedException(
                "The current immutable run selection does not match the pinned Workspace Storage provider.");

        var storageOptions = JsonSerializer.Deserialize<AzureFilesCsiOptions>(
                binding.OptionsSnapshot,
                JsonOptions)
            ?? throw new EnvironmentLifecycleException(
                "workspace_provider_binding_invalid",
                "The pinned Workspace Storage options are invalid.");
        storageOptions.Validate();
        var registration = AzureFilesCsiProviderMetadata.CreateRegistration(storageOptions);
        var advertised = storageSelection.AdvertisedCapabilities.ToImmutableHashSet(StringComparer.Ordinal);
        if (storageSelection.Hosting != registration.Descriptor.Hosting ||
            storageSelection.AdapterVersion != registration.Descriptor.AdapterVersion.ToString() ||
            storageSelection.OptionsSchemaVersion != registration.OptionsSchemaVersion ||
            !advertised.SetEquals(registration.Descriptor.AdvertisedCapabilities) ||
            !storageSelection.RequiredCapabilities.All(advertised.Contains))
            throw new NotSupportedException(
                "The current immutable run selection does not match the registered Workspace Storage provider.");

        var capabilities = ImmutableHashSet.Create(
            StringComparer.Ordinal,
            WorkspaceVolumeCapabilities.ForAccessMode(spec.AccessMode),
            WorkspaceVolumeCapabilities.ReadOnlyMount);
        var storageResource = new WorkspaceVolumeResource(
            snapshot.Resource,
            capabilities,
            binding).Validate();
        var releaseDescriptor = binding.ReleaseDescriptor;
        var clusterIdentity = RequiredJsonString(releaseDescriptor, "clusterIdentity");
        var claim = new AgentSandboxPersistentVolumeClaimAttachment(
            1,
            binding.ProviderId,
            RequiredJsonString(releaseDescriptor, "namespace"),
            RequiredJsonString(releaseDescriptor, "claimName"),
            RequiredJsonString(releaseDescriptor, "claimUid"));
        if (!string.Equals(storageOptions.Namespace, sandboxOptions.Namespace, StringComparison.Ordinal) ||
            !string.Equals(claim.Namespace, storageOptions.Namespace, StringComparison.Ordinal))
            throw new NotSupportedException(
                "The Workspace PVC provider binding targets a different Kubernetes cluster or namespace.");
        return new(snapshot, spec, storageResource, claim, clusterIdentity);
    }

    /// <summary>Checks the stored Workspace pin against the CA after caller authorization is revalidated.</summary>
    private async Task VerifyWorkspaceClusterIdentityAsync(
        WorkspaceContext workspace,
        CancellationToken cancellationToken)
    {
        // Check the cluster pin only after owner and resume authorization checks.
        var currentClusterIdentity = await kubernetesClient.GetClusterIdentityAsync(cancellationToken)
            .ConfigureAwait(false);
        if (!string.Equals(workspace.ClusterIdentity, currentClusterIdentity, StringComparison.Ordinal))
            throw new NotSupportedException(
                "The Workspace PVC provider binding targets a different Kubernetes cluster.");
    }

    /// <summary>Reserves, performs, and records the volume attachment to the exact Sandbox resource generation.</summary>
    private async Task AttachWorkspaceForSandboxAsync(
        EnvironmentGenerationFence fence,
        Guid sandboxOperationId,
        EnvironmentWorkspaceVolumeSnapshot workspace,
        long targetTransitionRevision,
        CancellationToken cancellationToken)
    {
        var resource = workspace.Resource
            ?? throw new EnvironmentLifecycleException(
                "workspace_generation_mismatch",
                "The Workspace volume has no pinned Storage resource.");
        if (workspace.Phase is not (EnvironmentWorkspaceVolumeState.Bound or
                EnvironmentWorkspaceVolumeState.Attached) ||
            targetTransitionRevision < 2)
            throw new EnvironmentLifecycleException(
                "workspace_attachment_state_invalid",
                "The Workspace volume is not in the owner-bound state required for Sandbox attachment.");

        var reservation = await lifecycleStore.ReserveWorkspaceVolumeAttachAsync(
            fence,
            workspace.VolumeId,
            targetTransitionRevision - 1,
            workspace.ResourceGeneration,
            workspace.DataGeneration,
            WorkspaceAttachmentIdempotencyKey("attach", sandboxOperationId),
            cancellationToken).ConfigureAwait(false);
        if (reservation.EnvironmentFence != fence ||
            reservation.VolumeId != workspace.VolumeId ||
            reservation.Operation != EnvironmentWorkspaceVolumeOperation.Attach ||
            reservation.ExpectedTransitionRevision != targetTransitionRevision - 1 ||
            reservation.TargetTransitionRevision != targetTransitionRevision ||
            reservation.ExpectedResourceGeneration != workspace.ResourceGeneration ||
            reservation.ExpectedDataGeneration != workspace.DataGeneration ||
            reservation.CurrentResource != resource)
            throw new EnvironmentLifecycleException(
                "workspace_attachment_reservation_invalid",
                "The Workspace attachment reservation does not match the exact Sandbox mount.");

        var completed = await lifecycleStore.CompleteWorkspaceVolumeAttachAsync(
            reservation.OperationId,
            fence,
            effectMayHaveApplied: true,
            resource,
            effectVerified: true,
            cancellationToken).ConfigureAwait(false);
        if (completed.EnvironmentFence != fence ||
            completed.VolumeId != workspace.VolumeId ||
            completed.Operation != EnvironmentWorkspaceVolumeOperation.Attach ||
            completed.TargetTransitionRevision != targetTransitionRevision ||
            completed.TargetResourceGeneration != workspace.ResourceGeneration ||
            completed.TargetDataGeneration != workspace.DataGeneration ||
            completed.TargetResource != resource ||
            completed.TargetPhase != EnvironmentWorkspaceVolumeState.Attached ||
            completed.TransitionState != EnvironmentWorkspaceVolumeTransitionState.Completed)
            throw new EnvironmentLifecycleException(
                "workspace_attachment_completion_invalid",
                "The Workspace owner did not commit the exact Sandbox attachment.");
    }

    /// <summary>Requires detachment evidence before a retiring Sandbox lease can be fully released.</summary>
    private async Task EnsureWorkspaceAttachmentReleasedAsync(
        EnvironmentGenerationFence fence,
        Guid sandboxOperationId,
        EnvironmentWorkspaceVolumeSnapshot workspace,
        long targetTransitionRevision,
        CancellationToken cancellationToken)
    {
        await AttachWorkspaceForSandboxAsync(
            fence,
            sandboxOperationId,
            workspace,
            targetTransitionRevision,
            cancellationToken).ConfigureAwait(false);
        await DetachWorkspaceAttachmentAsync(
            fence,
            sandboxOperationId,
            new WorkspaceVolumeReference(fence.Owner.ProjectId, workspace.VolumeId, workspace.ResourceGeneration),
            workspace.Resource
                ?? throw new EnvironmentLifecycleException(
                    "workspace_generation_mismatch",
                    "The Workspace volume has no pinned Storage resource."),
            workspace.DataGeneration,
            targetTransitionRevision,
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Detaches a volume only after Sandbox release and validates the provider's recorded attachment receipt.</summary>
    private async Task DetachWorkspaceAfterSandboxReleaseAsync(
        EnvironmentGenerationFence fence,
        SandboxLeaseSnapshot lease,
        CancellationToken cancellationToken,
        bool allowUnprovisionedResource = false,
        Func<CancellationToken, Task>? beforeCommitCheck = null,
        SandboxReleaseDetachGuard? releaseGuard = null)
    {
        var detach = await ReadWorkspaceDetachmentAsync(
            fence, lease, cancellationToken, allowUnprovisionedResource).ConfigureAwait(false);
        var negotiation = ReadProviderRecoveryIntent(lease).Workspace.Negotiation;
        await DetachWorkspaceAttachmentAsync(
            fence, lease.OperationId, negotiation.Volume, negotiation.StorageResource,
            detach.DataGeneration, detach.TransitionRevision, cancellationToken, beforeCommitCheck,
            releaseGuard)
            .ConfigureAwait(false);
    }

    /// <summary>Requires the orchestrator's current suspend-release authority before retiring a suspended placement.</summary>
    private Task RequireSuspendReleaseAsync(
        CurrentCallerRequest caller, RuntimeSuspendPlacementReleaseRequest? request,
        CancellationToken cancellationToken) =>
        request is null ? Task.CompletedTask :
        (suspendReleaseAuthority ?? throw new RuntimeAuthorizationException(
            "runtime_suspend_release_owner_unavailable")).RequireCurrentAsync(caller, request, cancellationToken);

    /// <summary>Reads persisted workspace detachment and retained flush evidence for one retiring Sandbox lease.</summary>
    private async Task<(long TransitionRevision, long DataGeneration,
        RuntimeSuspendPlacementReleaseRequest? SuspendRelease)> ReadWorkspaceDetachmentAsync(
        EnvironmentGenerationFence fence, SandboxLeaseSnapshot lease, CancellationToken cancellationToken,
        bool allowUnprovisionedResource = false)
    {
        var recovery = ReadProviderRecoveryIntent(lease);
        var negotiation = recovery.Workspace.Negotiation;
        var current = await lifecycleStore.GetWorkspaceVolumeAsync(fence, negotiation.Volume.VolumeId, cancellationToken)
            .ConfigureAwait(false) ??
            throw new EnvironmentLifecycleException("workspace_volume_unknown", "The retiring workspace is missing.");
        var evidence = await lifecycleStore.GetWorkspaceVolumeFlushEvidenceAsync(
            fence, negotiation.Volume.VolumeId, checked(recovery.WorkspaceAttachmentTransitionRevision + 1),
            cancellationToken).ConfigureAwait(false);
        return ResolveWorkspaceDetachment(fence, lease, current, evidence, allowUnprovisionedResource);
    }

    /// <summary>Checks that release evidence belongs to the exact persisted volume and Sandbox attachment.</summary>
    internal static (long TransitionRevision, long DataGeneration,
        RuntimeSuspendPlacementReleaseRequest? SuspendRelease) ResolveWorkspaceDetachment(
        EnvironmentGenerationFence fence, SandboxLeaseSnapshot lease,
        EnvironmentWorkspaceVolumeSnapshot current, WorkspaceVolumeFlushEvidence? evidence,
        bool allowUnprovisionedResource = false)
    {
        var recovery = ReadProviderRecoveryIntent(lease);
        var negotiation = recovery.Workspace.Negotiation;
        var resource = lease.ProvisionedResource?.Resource;
        var plannedResource = SandboxResourceIdentity.CreatePlannedReference(
            lease.ProvisionIntent.ProviderId,
            lease.ProvisionIntent.OptionsRevision,
            fence,
            lease.ResourceGeneration,
            lease.ProviderFencingGeneration,
            lease.OperationId);
        var exactResource = resource is null
            ? allowUnprovisionedResource
            : resource.Generation == negotiation.SandboxResource.Generation &&
              string.Equals(resource.ProviderId, negotiation.SandboxResource.ProviderId, StringComparison.Ordinal);
        if (negotiation.EnvironmentFence != fence ||
            negotiation.Volume.ProjectId != fence.Owner.ProjectId ||
            negotiation.Volume.VolumeId != recovery.Request.VolumeId ||
            negotiation.Volume.ResourceGeneration != recovery.Request.VolumeResourceGeneration ||
            negotiation.DataGeneration != recovery.Request.DataGeneration ||
            negotiation.StorageResource.Generation != recovery.Request.VolumeResourceGeneration ||
            negotiation.SandboxResource.Generation != lease.ResourceGeneration ||
            !string.Equals(negotiation.SandboxResource.ProviderId, lease.ProvisionIntent.ProviderId, StringComparison.Ordinal) ||
            negotiation.SandboxResource != plannedResource ||
            !exactResource ||
            lease.Fence != fence ||
            current.EnvironmentFence != fence ||
            current.VolumeId != negotiation.Volume.VolumeId ||
            current.ResourceGeneration != negotiation.Volume.ResourceGeneration ||
            current.Resource != negotiation.StorageResource ||
            recovery.WorkspaceAttachmentTransitionRevision < 2)
            throw new EnvironmentLifecycleException(
                "sandbox_recovery_intent_invalid",
                "The retiring Sandbox lease does not contain its exact Workspace attachment receipt.");

        var detachRevision = recovery.WorkspaceAttachmentTransitionRevision;
        var detachDataGeneration = negotiation.DataGeneration;
        RuntimeSuspendPlacementReleaseRequest? release = null;
        if (evidence is not null)
        {
            evidence.Validate();
            var host = evidence.RuntimeHostReceipt is { } saved
                ? saved.Deserialize<RuntimeHostSuspendReceipt>(JsonOptions) : null;
            var flush = evidence.Receipt;
            if (flush is null || host is null || host.WorkspaceFlush != flush ||
                host.Registration.Binding.TenantId != fence.Owner.TenantId ||
                host.Registration.Binding.ProjectId != fence.Owner.ProjectId ||
                host.Registration.Binding.RunId != fence.Owner.RunId ||
                host.Registration.Binding.EnvironmentId != fence.Owner.EnvironmentId ||
                host.Registration.Binding.EnvironmentLifecycleGeneration != fence.LifecycleGeneration ||
                host.Registration.Binding.PlacementUid != resource?.ResourceId ||
                host.Registration.Binding.PlacementGeneration != lease.ResourceGeneration ||
                host.Registration.Binding.PlacementProviderId != lease.ProvisionIntent.ProviderId ||
                host.Registration.Binding.EnvironmentProviderFencingGeneration != lease.ProviderFencingGeneration ||
                host.Registration.Binding.EnvironmentCurrentFencingGeneration !=
                    (lease.RetirementReason is null ? lease.CurrentFencingGeneration :
                        checked(lease.CurrentFencingGeneration - 1)) ||
                flush.EnvironmentFence != fence || flush.Volume != negotiation.Volume ||
                flush.Resource != negotiation.StorageResource ||
                flush.ExpectedDataGeneration != negotiation.DataGeneration ||
                flush.DataGeneration != checked(negotiation.DataGeneration + 1))
                throw new EnvironmentLifecycleException(
                    "workspace_detachment_flush_evidence_invalid",
                    "The changed workspace counters have no exact trusted suspend flush for this retiring lease.");
            detachRevision = checked(detachRevision + 1);
            detachDataGeneration = flush.DataGeneration;
            release = new RuntimeSuspendPlacementReleaseRequest(host, detachRevision).Validate();
        }
        if (current.DataGeneration != detachDataGeneration ||
            !(current.Phase == EnvironmentWorkspaceVolumeState.Attached &&
                current.TransitionRevision == detachRevision ||
              current.Phase == EnvironmentWorkspaceVolumeState.Bound &&
                current.TransitionRevision == checked(detachRevision + 1)))
            throw new EnvironmentLifecycleException(
                "workspace_detachment_flush_evidence_invalid",
                "The retiring Workspace is not the exact attachment or its completed detach replay.");
        return (detachRevision, detachDataGeneration, release);
    }

    /// <summary>Detaches the exact workspace attachment through a reserved transition and commits its provider result.</summary>
    private async Task DetachWorkspaceAttachmentAsync(
        EnvironmentGenerationFence fence,
        Guid sandboxOperationId,
        WorkspaceVolumeReference volume,
        ProviderResourceRef storageResource,
        long dataGeneration,
        long attachmentTransitionRevision,
        CancellationToken cancellationToken,
        Func<CancellationToken, Task>? beforeCommitCheck = null,
        SandboxReleaseDetachGuard? releaseGuard = null)
    {
        var reservation = await lifecycleStore.ReserveWorkspaceVolumeDetachAsync(
            fence,
            volume.VolumeId,
            attachmentTransitionRevision,
            volume.ResourceGeneration,
            dataGeneration,
            WorkspaceAttachmentIdempotencyKey("detach", sandboxOperationId),
            releaseGuard,
            cancellationToken).ConfigureAwait(false);
        if (reservation.EnvironmentFence != fence ||
            reservation.VolumeId != volume.VolumeId ||
            reservation.Operation != EnvironmentWorkspaceVolumeOperation.Detach ||
            reservation.ExpectedTransitionRevision != attachmentTransitionRevision ||
            reservation.TargetTransitionRevision != attachmentTransitionRevision + 1 ||
            reservation.ExpectedResourceGeneration != volume.ResourceGeneration ||
            reservation.ExpectedDataGeneration != dataGeneration ||
            reservation.CurrentResource != storageResource)
            throw new EnvironmentLifecycleException(
                "workspace_detachment_reservation_invalid",
                "The Workspace detachment reservation does not match the exact Sandbox mount.");

        var completed = await lifecycleStore.CompleteWorkspaceVolumeDetachAsync(
            reservation.OperationId,
            fence,
            effectMayHaveApplied: true,
            storageResource,
            effectVerified: true,
            releaseGuard,
            cancellationToken,
            beforeCommitCheck).ConfigureAwait(false);
        if (completed.EnvironmentFence != fence ||
            completed.VolumeId != volume.VolumeId ||
            completed.Operation != EnvironmentWorkspaceVolumeOperation.Detach ||
            completed.TargetTransitionRevision != attachmentTransitionRevision + 1 ||
            completed.TargetResourceGeneration != volume.ResourceGeneration ||
            completed.TargetDataGeneration != dataGeneration ||
            completed.TargetResource != storageResource ||
            completed.TargetPhase != EnvironmentWorkspaceVolumeState.Bound ||
            completed.TransitionState != EnvironmentWorkspaceVolumeTransitionState.Completed)
            throw new EnvironmentLifecycleException(
                "workspace_detachment_completion_invalid",
                "The Workspace owner did not commit the exact Sandbox detachment.");
    }

    /// <summary>Reconstructs the originally accepted Sandbox provisioning request from its persisted lease record.</summary>
    internal static SandboxProvisionApiRequest ReadProvisionRequest(SandboxLeaseSnapshot lease) =>
        ReadProviderRecoveryIntent(lease).Request;

    /// <summary>Projects the current provider attachment into runtime workspace evidence.</summary>
    internal static EnvironmentRuntimeWorkspaceEvidence ProjectRuntimeWorkspace(
        EnvironmentGenerationFence fence, SandboxLeaseSnapshot lease,
        EnvironmentWorkspaceVolumeSnapshot? snapshot)
    {
        var recovery = ReadProviderRecoveryIntent(lease);
        var attachment = recovery.Workspace.Negotiation;
        var request = recovery.Request;
        if (snapshot is null)
            throw new EnvironmentLifecycleException(
                "workspace_volume_unknown", "The exact Sandbox Workspace volume does not exist.");
        if (lease.Fence != fence || attachment.EnvironmentFence != fence ||
            lease.ProvisionedResource is null ||
            attachment.SandboxResource != SandboxResourceIdentity.CreatePlannedReference(
                lease.ProvisionIntent.ProviderId, lease.ProvisionIntent.OptionsRevision, fence,
                lease.ResourceGeneration, lease.ProviderFencingGeneration, lease.OperationId) ||
            snapshot.EnvironmentFence != fence || snapshot.VolumeId != request.VolumeId ||
            attachment.Volume != new WorkspaceVolumeReference(
                fence.Owner.ProjectId, request.VolumeId, request.VolumeResourceGeneration) ||
            attachment.DataGeneration != request.DataGeneration ||
            attachment.MountPath != request.MountPath || attachment.ReadOnly != request.ReadOnly ||
            snapshot.Phase != EnvironmentWorkspaceVolumeState.Attached ||
            snapshot.TransitionRevision != recovery.WorkspaceAttachmentTransitionRevision ||
            snapshot.ResourceGeneration != request.VolumeResourceGeneration ||
            snapshot.DataGeneration != request.DataGeneration ||
            snapshot.Resource != attachment.StorageResource || snapshot.ProviderBinding is null)
            throw new EnvironmentLifecycleException(
                "workspace_attachment_stale", "The Workspace no longer matches the exact Sandbox attachment.");
        var spec = snapshot.Specification.Deserialize<WorkspaceVolumeSpec>(JsonOptions)
            ?? throw new EnvironmentLifecycleException(
                "workspace_specification_invalid", "The stored Workspace volume specification is invalid.");
        if (spec.ProjectId != fence.Owner.ProjectId || spec.VolumeId != request.VolumeId ||
            !spec.AllowsEnvironment(fence.Owner.ProjectId, fence.Owner.EnvironmentId) ||
            spec.Consistency != WorkspaceVolumeConsistency.Strict)
            throw new EnvironmentLifecycleException(
                "workspace_attachment_stale", "The Workspace specification does not match the Sandbox owner.");
        var binding = snapshot.ProviderBinding.ValidateFor(attachment.StorageResource);
        var descriptor = binding.ReleaseDescriptor;
        var currentAttachment = new SandboxWorkspaceAttachment(
            attachment, JsonSerializer.SerializeToElement(new AgentSandboxPersistentVolumeClaimAttachment(
                1, binding.ProviderId, RequiredJsonString(descriptor, "namespace"),
                RequiredJsonString(descriptor, "claimName"), RequiredJsonString(descriptor, "claimUid")), JsonOptions));
        if (!SameSandboxWorkspaceAttachment(currentAttachment, recovery.Workspace))
            throw new EnvironmentLifecycleException(
                "workspace_attachment_stale", "The pinned Workspace provider attachment has changed.");
        return new(attachment, snapshot.TransitionRevision);
    }

    /// <summary>Deserializes and validates the immutable recovery intent stored with a Sandbox lease.</summary>
    internal static SandboxProviderRecoveryIntent ReadProviderRecoveryIntent(SandboxLeaseSnapshot lease)
    {
        SandboxProviderRecoveryIntent recovery;
        try
        {
            recovery = JsonSerializer.Deserialize<SandboxProviderRecoveryIntent>(
                    lease.ProvisionIntent.ProviderRequest,
                    JsonOptions)
                ?? throw new JsonException("The stored Sandbox recovery intent is empty.");
        }
        catch (JsonException)
        {
            throw new EnvironmentLifecycleException(
                "sandbox_recovery_intent_invalid",
                "The stored Sandbox recovery intent is invalid.");
        }

        _ = recovery.Request.Validate();
        _ = recovery.Workspace.Validate();
        if (recovery.ContractVersion != 1 ||
            recovery.WorkspaceAttachmentTransitionRevision < 2)
            throw new EnvironmentLifecycleException(
                "sandbox_recovery_intent_invalid",
                "The stored Sandbox recovery intent does not match its current contract.");
        return recovery;
    }

    /// <summary>Returns true when the attachments have equal JSON structure and values; otherwise, false.</summary>
    private static bool SameSandboxWorkspaceAttachment(
        SandboxWorkspaceAttachment left,
        SandboxWorkspaceAttachment right) =>
        JsonNode.DeepEquals(
            JsonSerializer.SerializeToNode(left, JsonOptions),
            JsonSerializer.SerializeToNode(right, JsonOptions));

    private static long GetWorkspaceAttachmentTransitionRevision(
        EnvironmentWorkspaceVolumeSnapshot workspace) =>
        workspace.Phase switch
        {
            EnvironmentWorkspaceVolumeState.Bound =>
                checked(workspace.TransitionRevision + 1),
            EnvironmentWorkspaceVolumeState.Attached => workspace.TransitionRevision,
            _ => throw new EnvironmentLifecycleException(
                "workspace_attachment_state_invalid",
                "Sandbox attachment requires an owner-bound Workspace volume.")
        };

    private static string WorkspaceAttachmentIdempotencyKey(string operation, Guid sandboxOperationId) =>
        $"sandbox-{operation}-{sandboxOperationId:N}";

    /// <summary>Negotiates the selected storage provider's attachment contract for the exact Sandbox and volume.</summary>
    private SandboxWorkspaceAttachment NegotiateWorkspace(
        EnvironmentGenerationFence fence,
        SandboxProvisionApiRequest request,
        WorkspaceContext workspace,
        ProviderResourceRef plannedResource)
    {
        var reference = new WorkspaceVolumeReference(
            fence.Owner.ProjectId,
            request.VolumeId,
            request.VolumeResourceGeneration);
        var mount = new WorkspaceVolumeMountDeclaration(reference, request.MountPath, request.ReadOnly);
        var manifest = new WorkspaceVolumeMountManifest([mount]);
        var sandboxProfile = new WorkspaceSandboxAttachmentProfile(
            plannedResource,
            Enum.GetValues<WorkspaceVolumeAccessMode>().ToImmutableHashSet(),
            ImmutableHashSet.Create(WorkspaceVolumeAttachmentProtocol.PersistentVolumeClaim),
            ImmutableHashSet.Create(StringComparer.Ordinal, sandboxOptions.WorkspaceStorageProviderId),
            SupportsReadOnlyMounts: true);
        var negotiation = WorkspaceVolumeAttachmentNegotiator.Negotiate(
            fence.Owner.ProjectId,
            fence.Owner.EnvironmentId,
            fence.Owner.RunId,
            workspace.Specification,
            workspace.StorageResource,
            manifest,
            mount,
            plannedResource,
            fence,
            request.DataGeneration,
            sandboxProfile,
            WorkspaceVolumeAttachmentProtocol.PersistentVolumeClaim);
        return new SandboxWorkspaceAttachment(
            negotiation,
            JsonSerializer.SerializeToElement(workspace.ClaimAttachment, JsonOptions)).Validate();
    }

    /// <summary>Requires one selected Sandbox provider whose registration matches the local provider configuration.</summary>
    private ProviderCandidate ResolveSandboxCandidate(EffectiveNetworkPolicySelection selection)
    {
        if (!string.Equals(sandboxOptions.Namespace, ciliumOptions.Namespace, StringComparison.Ordinal))
            throw new NotSupportedException(
                "Sandbox and Network Policy must use the same Kubernetes namespace for endpoint selection.");
        var effective = GetExclusiveCandidate(selection, ProviderSeam.Sandbox);
        var registration = AgentSandboxProviderMetadata.CreateRegistration(sandboxOptions);
        if (effective.ProviderId != registration.Descriptor.Id ||
            effective.AdapterVersion != registration.Descriptor.AdapterVersion.ToString() ||
            effective.OptionsSchemaVersion != registration.OptionsSchemaVersion ||
            effective.OptionsRevision != registration.OptionsRevision ||
            effective.Hosting != registration.Descriptor.Hosting ||
            !effective.AdvertisedCapabilities.ToImmutableHashSet(StringComparer.Ordinal)
                .SetEquals(registration.Descriptor.AdvertisedCapabilities))
            throw new NotSupportedException(
                "The selected Sandbox adapter or options revision is not installed; no fallback is permitted.");

        var required = effective.RequiredCapabilities.ToImmutableHashSet(StringComparer.Ordinal)
            .Union(
            [
                SandboxCapabilities.VmIsolation,
                SandboxCapabilities.WorkspacePersistentVolumeClaim
            ]);
        var catalog = ProviderCatalog.Create(
            [registration],
            [new ProviderSelection(ProviderSeam.Sandbox, registration.Descriptor.Id)],
            []);
        if (!catalog.IsSuccess)
            throw new InvalidOperationException(catalog.Error?.Message ?? "Sandbox provider registration is invalid.");
        var result = new ProviderResolver(catalog.Value!).Resolve(new ProviderResolutionRequest(
            ProviderSeam.Sandbox,
            null,
            registration.Descriptor.AdapterVersion,
            registration.OptionsSchemaVersion,
            required));
        if (!result.IsSuccess || result.Value?.Candidate is null)
            throw new NotSupportedException(
                result.Error?.Message ?? "The selected Sandbox capabilities are unavailable.");
        return result.Value.Candidate;
    }

    /// <summary>Rechecks accepted authorization and run selection after provider work before accepting its result.</summary>
    private async Task<AuthorizedSandboxContext> EnsureUnchangedAsync(
        CurrentCallerRequest caller,
        AuthorizedSandboxContext context,
        CancellationToken cancellationToken)
    {
        await lifecycleStore.RequireActiveAsync(context.Fence, cancellationToken).ConfigureAwait(false);
        var latest = context.RequiresRunBoundReadSelection
            ? await egressManager.GetAuthorizedRunEnvironmentSelectionAsync(
                caller, context.Fence.Owner, cancellationToken).ConfigureAwait(false)
            : await egressManager.GetAuthorizedRunSelectionAsync(
                caller, context.Fence.Owner, cancellationToken).ConfigureAwait(false);
        if (!EnvironmentEgressManager.SameAuthorizationContext(
                context.Selection.Authorization,
                latest.Authorization) ||
            !JsonNode.DeepEquals(
                JsonSerializer.SerializeToNode(context.Selection.RunSelection, JsonOptions),
                JsonSerializer.SerializeToNode(latest.RunSelection, JsonOptions)))
            throw new ProjectsConfigApiException(
                "authorization_changed",
                "The current Projects authorization or immutable run selection changed during the Sandbox operation.");
        return context with { Selection = latest };
    }

    private EnvironmentEgressSelector CreateEgressSelector(
        EnvironmentGenerationFence fence,
        EnvironmentEgressManager.AuthorizedSelection selection) =>
        EnvironmentEgressSelector.Create(
            fence.Owner.EnvironmentId,
            selection.TenantId,
            fence.Owner.ProjectId,
            fence.Owner.RunId,
            ciliumOptions.Namespace);

    /// <summary>Requires exactly one provider candidate with exclusive cardinality for the requested seam.</summary>
    private static EffectiveProviderCandidate GetExclusiveCandidate(
        EffectiveNetworkPolicySelection selection,
        ProviderSeam seam)
    {
        var matches = selection.Providers.Where(provider => provider.Seam == seam).ToArray();
        if (matches.Length != 1 ||
            matches[0].Cardinality != ProviderCardinality.Exclusive ||
            matches[0].Candidates.IsDefaultOrEmpty ||
            matches[0].Candidates.Length != 1 ||
            matches[0].Candidates[0].Seam != seam)
            throw new NotSupportedException(
                $"The immutable run selection does not contain exactly one exclusive {seam} provider.");
        return matches[0].Candidates[0];
    }

    private static SandboxDescribeRequest CreateDescribeRequest(SandboxLeaseSnapshot lease) =>
        new(
            lease.Fence,
            lease.ProvisionedResource?.Resource
                ?? throw new EnvironmentLifecycleException(
                    "sandbox_resource_unknown",
                    "The Sandbox lease has no pinned provider resource."),
            lease.ProviderFencingGeneration,
            lease.ProvisionedResource.ProviderBinding,
            lease.CreatedAt ?? throw new EnvironmentLifecycleException(
                "sandbox_lease_created_at_missing",
                "The Sandbox lease has no persisted creation timestamp for startup budgets."));

    /// <summary>Finds the durable provider attempt associated with this lease or rejects an untracked provider result.</summary>
    private async Task<Guid> RequireProvisionAttemptIdAsync(
        EnvironmentGenerationFence fence,
        SandboxLeaseSnapshot lease,
        CancellationToken cancellationToken)
    {
        var attempts = await leaseStore.GetProviderAttemptsAsync(
            fence, lease.OperationId, cancellationToken).ConfigureAwait(false);
        var candidates = attempts.Where(attempt =>
                attempt.Request.EffectKind == SandboxProviderEffectKind.Provision &&
                attempt.Request.ResourceGeneration == lease.ResourceGeneration &&
                attempt.Request.Fence == lease.Fence &&
                attempt.State is SandboxProviderAttemptState.InProgress or
                    SandboxProviderAttemptState.ResultRecorded or
                    SandboxProviderAttemptState.Unknown or
                    SandboxProviderAttemptState.LegacyUnknown)
            .ToArray();
        if (candidates.Length != 1)
            throw new EnvironmentLifecycleException(
                "sandbox_provider_attempt_unknown",
                "The recovered Sandbox resource does not have exactly one unresolved durable provision attempt.");
        return candidates[0].AttemptId;
    }

    private static string RequiredJsonString(JsonElement document, string name)
    {
        if (document.ValueKind != JsonValueKind.Object ||
            !document.TryGetProperty(name, out var value) ||
            value.ValueKind != JsonValueKind.String ||
            string.IsNullOrWhiteSpace(value.GetString()))
            throw new EnvironmentLifecycleException(
                "workspace_provider_binding_invalid",
                "The pinned Workspace provider descriptor is missing a required identity.");
        return value.GetString()!;
    }

    /// <summary>
    /// Returns true when resource references and resource/data generations match and both snapshots have
    /// equal non-null provider bindings; otherwise, false.
    /// </summary>
    private static bool SameWorkspace(WorkspaceContext left, WorkspaceContext right) =>
        left.Snapshot.Resource == right.Snapshot.Resource &&
        left.Snapshot.ResourceGeneration == right.Snapshot.ResourceGeneration &&
        left.Snapshot.DataGeneration == right.Snapshot.DataGeneration &&
        left.Snapshot.ProviderBinding is not null &&
        right.Snapshot.ProviderBinding is not null &&
        JsonNode.DeepEquals(
            JsonSerializer.SerializeToNode(left.Snapshot.ProviderBinding, JsonOptions),
            JsonSerializer.SerializeToNode(right.Snapshot.ProviderBinding, JsonOptions));

    private static EnvironmentSandboxResult ToResult(
        SandboxLeaseSnapshot lease,
        SandboxObservation? observation = null)
    {
        var resource = lease.ProvisionedResource;
        var summary = observation is null
            ? null
            : new SandboxObservationSummary(
                observation.Resource,
                observation.State,
                observation.FencingGeneration,
                observation.VmIsolationVerified,
                observation.WorkspaceAttachmentVerified,
                observation.VerifiedNetworkGeneration,
                observation.StartupPhases,
                observation.TerminalEvidence,
                observation.StartupFailure);
        var phases = observation?.StartupPhases ??
            resource?.StartupPhases ??
            ImmutableArray<SandboxStartupPhaseObservation>.Empty;
        var ready = lease.State == SandboxLeaseState.Active &&
            observation?.State == SandboxObservedState.Ready;
        return new(
            lease.OperationId,
            lease.State,
            lease.ResourceGeneration,
            lease.ProviderFencingGeneration,
            lease.CurrentFencingGeneration,
            resource?.Resource,
            resource?.Endpoint,
            resource?.Placement,
            phases,
            lease.RetirementReason,
            summary,
            ready);
    }

    /// <summary>Builds a consumer projection only from an active lease with valid current placement bindings.</summary>
    internal static EnvironmentSandboxPlacementProjectionV1 ProjectCurrentPlacement(
        EnvironmentOwnerIdentity owner,
        EnvironmentGenerationFence fence,
        SandboxLeaseSnapshot lease,
        DateTimeOffset now)
    {
        if (lease.Fence != fence ||
            lease.Fence.Owner != owner ||
            !lease.IsCurrent ||
            lease.ProviderFencingGeneration != lease.CurrentFencingGeneration)
            throw new EnvironmentLifecycleException(
                "sandbox_lease_stale",
                "The current Sandbox lease does not match the active Environment owner fence.");
        if (lease.LeaseExpiresAt is not { } expiresAt || expiresAt <= now)
            throw new EnvironmentLifecycleException(
                "sandbox_lease_expired",
                "The current Sandbox lease is expired.");
        if (lease.State != SandboxLeaseState.Active ||
            lease.ProvisionedResource is not { } provisionedResource)
            throw new EnvironmentLifecycleException(
                "sandbox_placement_unavailable",
                "The current Sandbox lease has no active provisioned placement.");

        _ = lease.Validate();
        _ = provisionedResource.Validate();
        if (provisionedResource.Resource.Generation != lease.ResourceGeneration ||
            !string.Equals(
                provisionedResource.Resource.ProviderId,
                lease.ProvisionIntent.ProviderId,
                StringComparison.Ordinal))
            throw new EnvironmentLifecycleException(
                "sandbox_lease_stale",
                "The current Sandbox placement does not match its recorded lease.");

        SandboxImageIdentity? image = null;
        var binding = provisionedResource.ProviderBinding;
        if (binding.ProviderId == AgentSandboxProviderMetadata.ProviderId && binding.OptionsSchemaVersion >= 2)
        {
            var options = binding.OptionsSnapshot.Deserialize<AgentSandboxOptions>(JsonOptions)
                ?? throw new EnvironmentLifecycleException(
                    "sandbox_provider_binding_invalid", "The provisioned Sandbox options are missing.");
            options.Validate();
            if (options.OptionsSchemaVersion != binding.OptionsSchemaVersion ||
                options.OptionsRevision != binding.OptionsRevision)
                throw new EnvironmentLifecycleException(
                    "sandbox_provider_binding_invalid", "The provisioned Sandbox options do not match their binding.");
            image = new SandboxImageIdentity(options.ContainerImageDigest, options.ContainerImagePlatform,
                options.ContainerImageCompressedPullBytes).Validate();
        }

        return new(
            ContractVersion: 1,
            owner.TenantId,
            owner.ProjectId,
            owner.RunId,
            owner.EnvironmentId,
            fence.LifecycleGeneration,
            lease.CurrentFencingGeneration,
            lease.ProviderFencingGeneration,
            lease.LeaseRevision,
            expiresAt,
            lease.IsCurrent,
            lease.State,
            provisionedResource.Resource,
            provisionedResource.Endpoint,
            provisionedResource.Placement)
        {
            Image = image,
            RuntimeResume = ReadRuntimeResume(lease),
            ProviderPin = new(1, binding.ProviderId, binding.AdapterVersion,
                binding.OptionsSchemaVersion, binding.OptionsRevision, provisionedResource.Resource,
                provisionedResource.NegotiatedCapabilities)
        };
    }

    /// <summary>
    /// Returns true when both leases are null, or when their operation ID, owner fence, resource generation,
    /// lease revision, current and provider fencing generations, state, current flag, and expiry are equal;
    /// otherwise, false.
    /// </summary>
    internal static bool SameCurrentPlacementLease(
        SandboxLeaseSnapshot? left,
        SandboxLeaseSnapshot? right) =>
        left is null
            ? right is null
            : right is not null &&
              left.OperationId == right.OperationId &&
              left.Fence == right.Fence &&
              left.ResourceGeneration == right.ResourceGeneration &&
              left.LeaseRevision == right.LeaseRevision &&
              left.CurrentFencingGeneration == right.CurrentFencingGeneration &&
              left.ProviderFencingGeneration == right.ProviderFencingGeneration &&
              left.State == right.State &&
              left.IsCurrent == right.IsCurrent &&
              left.LeaseExpiresAt == right.LeaseExpiresAt;

    private static JsonSerializerOptions CreateJsonOptions()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        options.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase));
        return options;
    }

    /// <summary>Validated workspace snapshot, storage pin, and PVC attachment used for Sandbox placement.</summary>
    private sealed record WorkspaceContext(
        EnvironmentWorkspaceVolumeSnapshot Snapshot,
        WorkspaceVolumeSpec Specification,
        WorkspaceVolumeResource StorageResource,
        AgentSandboxPersistentVolumeClaimAttachment ClaimAttachment,
        string ClusterIdentity);

    /// <summary>Persisted provider intent needed to reconcile an uncertain Sandbox operation.</summary>
    internal sealed record SandboxProviderRecoveryIntent(
        int ContractVersion,
        SandboxProvisionApiRequest Request,
        SandboxWorkspaceAttachment Workspace,
        ImmutableDictionary<string, string> EgressSelectorLabels,
        long WorkspaceAttachmentTransitionRevision)
    {
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public RuntimeWorkspaceResumeRequest? RuntimeResume { get; init; }
    }

    /// <summary>Reads the accepted resume request from the lease intent, returning null for ordinary provisioning.</summary>
    private static RuntimeWorkspaceResumeRequest? ReadRuntimeResume(SandboxLeaseSnapshot lease)
    {
        var request = lease.ProvisionIntent.ProviderRequest;
        if (request.ValueKind != JsonValueKind.Object ||
            !request.TryGetProperty("runtimeResume", out var resume) || resume.ValueKind == JsonValueKind.Null)
            return null;
        try
        {
            return (resume.Deserialize<RuntimeWorkspaceResumeRequest>(JsonOptions)
                ?? throw new JsonException("The retained resume request is empty.")).Validate();
        }
        catch (JsonException exception)
        {
            throw new EnvironmentLifecycleException("sandbox_resume_binding_invalid", exception.Message);
        }
    }

    /// <summary>Bundles the accepted caller authority, Environment fence, and run selection for Sandbox operations.</summary>
    private sealed record AuthorizedSandboxContext(
        EnvironmentGenerationFence Fence,
        EnvironmentEgressManager.AuthorizedSelection Selection,
        bool RequiresRunBoundReadSelection = false,
        RuntimeOwnerContext? FirstStartOwner = null,
        bool IsChildFirstStart = false);
}
