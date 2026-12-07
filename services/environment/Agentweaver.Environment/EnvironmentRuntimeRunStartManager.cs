using System.Collections.Immutable;
using System.Net.Sockets;
using System.Text.Json;
using Agentweaver.Abstractions;
using Agentweaver.Identity;
using Agentweaver.Providers.Storage.AzureFiles;

namespace Agentweaver.Environment;

internal sealed class EnvironmentRuntimeRunStartManager(
    EnvironmentLifecycleManager lifecycle,
    IEnvironmentLifecycleStore lifecycleStore,
    EnvironmentEgressManager egress,
    WorkspaceVolumeService workspaceVolumes,
    EnvironmentSandboxManager sandboxes,
    EnvironmentRuntimeOwnerContextClient ownerContexts,
    EnvironmentRuntimeBootstrapProfileRegistry profiles,
    AzureFilesCsiOptions storageOptions,
    EnvironmentRuntimeEndpointVerifier endpointVerifier,
    TimeProvider timeProvider)
{
    private const long FirstStartCapacityGiB = 1;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public async Task<RuntimeRunStartPlacementReceipt> ProvisionAsync(
        RuntimeRunStartPlacementRequest request,
        RuntimeActorAuthorization actor,
        CancellationToken cancellationToken)
    {
        request.Validate();
        var owner = request.Owner
            ?? throw new RuntimeAuthorizationException("runtime_start_owner_context_stale");
        if (request.Cleanup is not null)
            throw new RuntimeAuthorizationException("runtime_start_cleanup_request_invalid");
        if (!actor.Bearer.IsUsable())
            throw new RuntimeAuthorizationException("runtime_start_actor_expired");
        var caller = new CurrentCallerRequest(actor.Bearer.GetValue(), actor.TenantSelector);
        var isChild = request.ContractVersion == 2;
        var lifecycleResult = await (isChild
            ? lifecycle.RegisterChildStartAsync(actor, owner, cancellationToken)
            : lifecycle.RegisterCoordinatorRootFirstStartAsync(actor, owner, cancellationToken))
            .ConfigureAwait(false);
        var fence = lifecycleResult.Snapshot.Fence;
        if (fence.Owner.EnvironmentId != EnvironmentLifecycleManager.CreateEnvironmentId(
                owner.TenantId, owner.ProjectId, owner.RunId, RuntimeRunStartKeys.IdempotencyKey(owner)))
            throw new RuntimeAuthorizationException("runtime_start_environment_binding_invalid");

        // The initial registration can become stale, so guarded stages re-read the owner and selection.
        async Task RequireCurrentAsync(CancellationToken token)
        {
            if (!actor.Bearer.IsUsable())
                throw new RuntimeAuthorizationException("runtime_start_actor_expired");
            var current = await ownerContexts.ReadAsync(
                actor, owner.ProjectId, owner.RunId, owner.SessionId, token).ConfigureAwait(false);
            if (!RuntimeContractValidation.SameOwnerContext(current, owner))
                throw new RuntimeAuthorizationException("runtime_start_owner_context_stale");
            var selection = await egress.GetAuthorizedRunEnvironmentSelectionAsync(
                caller, fence.Owner, token).ConfigureAwait(false);
            if (selection.Authorization.TenantId != owner.TenantId ||
                selection.Authorization.Issuer != owner.ActorIssuer ||
                selection.Authorization.ActorId != owner.ActorId ||
                selection.RunSelection.ProjectRevision != owner.ProjectRevision ||
                selection.RunSelection.ProjectConfigurationRevision != owner.ProjectConfigurationRevision ||
                selection.RunSelection.PlatformRuntimeRevision != owner.PlatformRuntimeRevision ||
                selection.RunSelection.ContextRevision != owner.ContextRevision)
                throw new RuntimeAuthorizationException("runtime_start_owner_context_stale");
            await lifecycleStore.RequireActiveAsync(fence, token).ConfigureAwait(false);
        }

        if (storageOptions.MaximumCapacityGiB < FirstStartCapacityGiB)
            throw new RuntimeAuthorizationException("runtime_start_workspace_capacity_unavailable");

        // The Sandbox request pins this applied policy generation, so verify it before provisioning.
        var networkRequest = new ApplyEnvironmentEgressRequest(
            fence, 1, 0, RuntimeRunStartKeys.IdempotencyKey(owner) + ":network");
        var egressResult = await (isChild
            ? egress.ApplyChildFirstStartAndVerifyAsync(
                caller, owner, networkRequest, cancellationToken, RequireCurrentAsync)
            : egress.ApplyCoordinatorFirstStartAndVerifyAsync(
                caller, owner, networkRequest, cancellationToken, RequireCurrentAsync)).ConfigureAwait(false);
        if (!egressResult.ReadyForDispatch ||
            egressResult.Binding?.AppliedIntentGeneration != 1)
            throw new RuntimeAuthorizationException(
                egressResult.FailureCode ?? "runtime_start_network_unavailable");

        var selection = await egress.GetAuthorizedRunEnvironmentSelectionAsync(
            caller, fence.Owner, cancellationToken).ConfigureAwait(false);
        var reclaimPolicy = selection.RunSelection.GetRunWorkspaceReclaimPolicy();
        var ownerDeletionPolicy = reclaimPolicy == WorkspaceVolumeReclaimPolicy.Delete
            ? WorkspaceVolumeOwnerDeletionPolicy.Delete
            : WorkspaceVolumeOwnerDeletionPolicy.Retain;
        var volumeId = RuntimeRunStartKeys.WorkspaceVolumeId(owner);
        var spec = new WorkspaceVolumeSpec(
            volumeId,
            owner.ProjectId,
            new WorkspaceVolumeOwner(WorkspaceVolumeOwnerKind.Run, owner.RunId),
            fence.Owner.EnvironmentId,
            WorkspaceVolumeBindingMode.Environment,
            WorkspaceVolumeAccessMode.ReadWriteMany,
            FirstStartCapacityGiB,
            storageOptions.StorageClassName,
            WorkspaceVolumeConsistency.Strict,
            reclaimPolicy,
            ownerDeletionPolicy,
            ImmutableArray<string>.Empty);
        if (spec.CapacityGiB != FirstStartCapacityGiB ||
            !spec.IsRunOwnedPrivateWorkspaceProfile())
            throw new RuntimeAuthorizationException("runtime_start_workspace_spec_invalid");

        await RequireCurrentAsync(cancellationToken).ConfigureAwait(false);
        var volume = await workspaceVolumes.CreateAsync(
            fence,
            new WorkspaceVolumeTransitionRequest(
                volumeId, WorkspaceVolumeTransitionKind.Create, 0, 0, 0, null,
                RuntimeRunStartKeys.IdempotencyKey(owner) + ":workspace-create", spec),
            cancellationToken,
            RequireCurrentAsync).ConfigureAwait(false);
        if (volume.VolumeId != volumeId ||
            !HasFirstStartWorkspaceSpec(volume.Specification, spec) ||
            volume.Phase is not (EnvironmentWorkspaceVolumeState.Requested or
                EnvironmentWorkspaceVolumeState.Ready or EnvironmentWorkspaceVolumeState.Bound or
                EnvironmentWorkspaceVolumeState.Attached))
            throw new RuntimeAuthorizationException("runtime_start_workspace_invalid");
        if (volume.Phase == EnvironmentWorkspaceVolumeState.Requested)
        {
            _ = await workspaceVolumes.ProvisionAsync(
                fence,
                new WorkspaceVolumeTransitionRequest(
                    volumeId, WorkspaceVolumeTransitionKind.Provision,
                    volume.TransitionRevision, volume.ResourceGeneration, volume.DataGeneration, null,
                    RuntimeRunStartKeys.IdempotencyKey(owner) + ":workspace-provision"),
                cancellationToken,
                RequireCurrentAsync).ConfigureAwait(false);
        }
        var currentVolume = await lifecycleStore.GetWorkspaceVolumeAsync(
            fence, volumeId, cancellationToken).ConfigureAwait(false)
            ?? throw new RuntimeAuthorizationException("runtime_start_workspace_unavailable");
        // A first start accepts only untouched data; replacement follows the saved resource and data generations.
        if (currentVolume.Phase is not (EnvironmentWorkspaceVolumeState.Ready or
                EnvironmentWorkspaceVolumeState.Bound or EnvironmentWorkspaceVolumeState.Attached) ||
            currentVolume.Resource is null ||
            !HasFirstStartWorkspaceSpec(currentVolume.Specification, spec) ||
            currentVolume.DataGeneration != 0)
            throw new RuntimeAuthorizationException("runtime_start_workspace_unavailable");
        if (currentVolume.Phase == EnvironmentWorkspaceVolumeState.Ready)
        {
            await RequireCurrentAsync(cancellationToken).ConfigureAwait(false);
            _ = await workspaceVolumes.BindAsync(
                fence,
                new WorkspaceVolumeTransitionRequest(
                    volumeId,
                    WorkspaceVolumeTransitionKind.Bind,
                    currentVolume.TransitionRevision,
                    currentVolume.ResourceGeneration,
                    currentVolume.DataGeneration,
                    null,
                    RuntimeRunStartKeys.IdempotencyKey(owner) + ":workspace-bind"),
                cancellationToken,
                RequireCurrentAsync).ConfigureAwait(false);
            currentVolume = await lifecycleStore.GetWorkspaceVolumeAsync(
                fence, volumeId, cancellationToken).ConfigureAwait(false)
                ?? throw new RuntimeAuthorizationException("runtime_start_workspace_unavailable");
        }
        if (currentVolume.Phase is not (EnvironmentWorkspaceVolumeState.Bound or
                EnvironmentWorkspaceVolumeState.Attached) ||
            currentVolume.Resource is null ||
            !HasFirstStartWorkspaceSpec(currentVolume.Specification, spec) ||
            currentVolume.DataGeneration != 0)
            throw new RuntimeAuthorizationException("runtime_start_workspace_unavailable");

        var sandboxRequest = new SandboxProvisionApiRequest(
                volumeId,
                currentVolume.ResourceGeneration,
                currentVolume.DataGeneration,
                "/workspace",
                ReadOnly: false,
                egressResult.Binding.AppliedIntentGeneration,
                RuntimeRunStartKeys.SandboxIdempotencyKey(owner, request.BootstrapOperationId));
        var sandbox = await (isChild
            ? sandboxes.ProvisionChildFirstStartAsync(
                caller, owner, sandboxRequest, RequireCurrentAsync, cancellationToken)
            : sandboxes.ProvisionCoordinatorFirstStartAsync(
                caller, owner, sandboxRequest, RequireCurrentAsync, cancellationToken)).ConfigureAwait(false);
        if (sandbox.Resource is null || sandbox.Resource.Seam != ProviderSeam.Sandbox ||
                sandbox.State != SandboxLeaseState.Active)
                throw new RuntimeAuthorizationException("runtime_start_sandbox_unavailable");
        var placementIdentity = new EnvironmentRuntimePlacementIdentity
        {
            AllowInitialSandboxStatusObservation = sandbox.AllowInitialSandboxStatusObservation
        };
        EnvironmentSandboxPlacementProjectionV1 placement;
        SandboxRuntimeHttpsEndpoint endpoint;
        while (true)
        {
            await RequireCurrentAsync(cancellationToken).ConfigureAwait(false);
            placement = await sandboxes.GetCurrentRunBoundPlacementForFirstStartAsync(
                    caller, owner.ProjectId, owner.RunId, fence.Owner.EnvironmentId, cancellationToken,
                    placementIdentity, owner, isChild)
                    .ConfigureAwait(false)
                ?? throw new RuntimeAuthorizationException("runtime_start_placement_unavailable");
            var now = timeProvider.GetUtcNow();
            var observation = placement.RuntimeReadiness?.Observation;
            if (!IsValidFirstStartPendingPlacement(
                    placement, owner, sandbox.Resource, egressResult.Binding.AppliedIntentGeneration,
                    now) ||
                observation is null)
            {
                if (IsValidFirstStartSchedulingTimeout(
                        placement, owner, sandbox.Resource, egressResult.Binding.AppliedIntentGeneration,
                        now, placementIdentity))
                {
                    await RequireCurrentAsync(cancellationToken).ConfigureAwait(false);
                    throw new RuntimeAuthorizationException("runtime_startup_time_budget_exceeded");
                }
                throw new RuntimeAuthorizationException("runtime_start_placement_stale");
            }
            if (placementIdentity.Reobserve)
            {
                await Task.Delay(sandboxes.StartupPollInterval, timeProvider, cancellationToken)
                    .ConfigureAwait(false);
                continue;
            }
            var runtimeEndpoint = observation.RuntimeEndpoint?.Validate();
            if (runtimeEndpoint is not null && HasFirstStartPhases(observation))
            {
                await RequireCurrentAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    await endpointVerifier.VerifyLiveAsync(runtimeEndpoint, cancellationToken).ConfigureAwait(false);
                    endpoint = runtimeEndpoint;
                    break;
                }
                catch (HttpRequestException exception) when (IsConnectionRefused(exception))
                {
                }
            }
            await Task.Delay(sandboxes.StartupPollInterval, timeProvider, cancellationToken)
                .ConfigureAwait(false);
        }

        // A liveness response can outlast the placement snapshot, so compare fresh evidence before returning.
        EnvironmentSandboxPlacementProjectionV1? currentPlacement;
        while (true)
        {
            await RequireCurrentAsync(cancellationToken).ConfigureAwait(false);
            currentPlacement = await sandboxes.GetCurrentRunBoundPlacementForFirstStartAsync(
                    caller, owner.ProjectId, owner.RunId, fence.Owner.EnvironmentId, cancellationToken,
                    placementIdentity, owner, isChild).ConfigureAwait(false);
            if (currentPlacement is null || !placementIdentity.Reobserve)
                break;
            await Task.Delay(sandboxes.StartupPollInterval, timeProvider, cancellationToken)
                .ConfigureAwait(false);
        }
        if (currentPlacement is null ||
                !IsUsableFirstStartPlacement(
                    currentPlacement, owner, sandbox.Resource, egressResult.Binding.AppliedIntentGeneration,
                    timeProvider.GetUtcNow()) ||
                currentPlacement.LifecycleGeneration != placement.LifecycleGeneration ||
                currentPlacement.LeaseRevision != placement.LeaseRevision ||
                currentPlacement.Resource != placement.Resource ||
                currentPlacement.Endpoint != placement.Endpoint ||
                currentPlacement.Placement != placement.Placement ||
                currentPlacement.CurrentFencingGeneration != placement.CurrentFencingGeneration ||
                currentPlacement.ProviderFencingGeneration != placement.ProviderFencingGeneration ||
                currentPlacement.LeaseExpiresAt != placement.LeaseExpiresAt ||
                currentPlacement.RuntimeReadiness?.Observation.RuntimeEndpoint != endpoint)
                throw new RuntimeAuthorizationException("runtime_start_placement_stale");

        return new RuntimeRunStartPlacementReceipt(
            1,
            fence.Owner.EnvironmentId,
            profiles.DefaultSourceProfileId,
            volumeId,
            RuntimeRunStartKeys.SandboxIdempotencyKey(owner, request.BootstrapOperationId),
            currentVolume.ResourceGeneration,
            currentVolume.DataGeneration,
            egressResult.Binding.AppliedIntentGeneration,
            sandbox.OperationId,
            currentPlacement.Resource,
            currentPlacement.LifecycleGeneration,
            currentPlacement.LeaseRevision,
            currentPlacement.CurrentFencingGeneration,
            currentPlacement.ProviderFencingGeneration,
            currentPlacement.LeaseExpiresAt)
        {
            PodUid = endpoint.PodUid
        }.Validate();
    }

    public async Task<RuntimeRunStartPlacementReceipt> ProvisionReplacementAsync(
        RuntimeReplacementPlacementRequest request,
        RuntimeActorAuthorization actor,
        CancellationToken cancellationToken)
    {
        request.Validate();
        if (!actor.Bearer.IsUsable())
            throw new RuntimeAuthorizationException("runtime_start_actor_expired");
        var owner = request.Owner;
        var previous = request.PreviousPlacement;
        var caller = new CurrentCallerRequest(actor.Bearer.GetValue(), actor.TenantSelector);
        var lifecycleResult = request.ContractVersion == 2
            ? await lifecycle.RegisterChildStartAsync(
                actor, owner, cancellationToken, request.CheckpointRecoveryOperationId).ConfigureAwait(false)
            : await lifecycle.RegisterCoordinatorRootAsync(
                actor, owner, cancellationToken, request.CheckpointRecoveryOperationId).ConfigureAwait(false);
        var fence = lifecycleResult.Snapshot.Fence;
        if (fence.Owner.EnvironmentId != RuntimeRunStartKeys.EnvironmentId(owner))
            throw new RuntimeAuthorizationException("runtime_start_environment_binding_invalid");

        async Task RequireCurrentAsync(CancellationToken token)
        {
            if (!actor.Bearer.IsUsable())
                throw new RuntimeAuthorizationException("runtime_start_actor_expired");
            var current = request.CheckpointRecoveryOperationId is { } recoveryOperationId
                ? await ownerContexts.ReadCheckpointRecoveryAsync(
                    actor, owner.ProjectId, owner.RunId, owner.SessionId, recoveryOperationId, token)
                    .ConfigureAwait(false)
                : await ownerContexts.ReadAsync(
                    actor, owner.ProjectId, owner.RunId, owner.SessionId, token).ConfigureAwait(false);
            // Recovery may advance these owner-state versions, but every other owner field must still match.
            var expected = request.CheckpointRecoveryOperationId is null
                ? owner
                : owner with
                {
                    OwnerStateVersion = current.OwnerStateVersion,
                    DecisionStateVersion = current.DecisionStateVersion
                };
            if (!RuntimeContractValidation.SameOwnerContext(current, expected))
                throw new RuntimeAuthorizationException("runtime_start_owner_context_stale");
            var selection = await egress.GetAuthorizedRunEnvironmentSelectionAsync(
                caller, fence.Owner, token).ConfigureAwait(false);
            if (selection.Authorization.TenantId != owner.TenantId ||
                selection.Authorization.Issuer != owner.ActorIssuer ||
                selection.Authorization.ActorId != owner.ActorId ||
                selection.RunSelection.ProjectRevision != owner.ProjectRevision ||
                selection.RunSelection.ProjectConfigurationRevision != owner.ProjectConfigurationRevision ||
                selection.RunSelection.PlatformRuntimeRevision != owner.PlatformRuntimeRevision ||
                selection.RunSelection.ContextRevision != owner.ContextRevision)
                throw new RuntimeAuthorizationException("runtime_start_owner_context_stale");
            await lifecycleStore.RequireActiveAsync(fence, token).ConfigureAwait(false);
        }

        // The Sandbox request pins this applied policy generation, so verify it before provisioning.
        var networkRequest = new ApplyEnvironmentEgressRequest(
            fence, 1, 0, RuntimeRunStartKeys.IdempotencyKey(owner) + ":network");
        var egressResult = await (request.ContractVersion == 2
            ? egress.ApplyChildFirstStartAndVerifyAsync(
                caller, owner, networkRequest, cancellationToken, RequireCurrentAsync)
            : egress.ApplyCoordinatorFirstStartAndVerifyAsync(
                caller, owner, networkRequest, cancellationToken, RequireCurrentAsync)).ConfigureAwait(false);
        if (!egressResult.ReadyForDispatch ||
            egressResult.Binding?.AppliedIntentGeneration != previous.NetworkPolicyGeneration)
            throw new RuntimeAuthorizationException("runtime_start_network_unavailable");

        var selection = await egress.GetAuthorizedRunEnvironmentSelectionAsync(
            caller, fence.Owner, cancellationToken).ConfigureAwait(false);
        var reclaimPolicy = selection.RunSelection.GetRunWorkspaceReclaimPolicy();
        var ownerDeletionPolicy = reclaimPolicy == WorkspaceVolumeReclaimPolicy.Delete
            ? WorkspaceVolumeOwnerDeletionPolicy.Delete
            : WorkspaceVolumeOwnerDeletionPolicy.Retain;
        var currentVolume = await lifecycleStore.GetWorkspaceVolumeAsync(
            fence, previous.WorkspaceVolumeId, cancellationToken).ConfigureAwait(false)
            ?? throw new RuntimeAuthorizationException("runtime_start_workspace_unavailable");
        var expectedSpec = new WorkspaceVolumeSpec(
            previous.WorkspaceVolumeId,
            owner.ProjectId,
            new WorkspaceVolumeOwner(WorkspaceVolumeOwnerKind.Run, owner.RunId),
            fence.Owner.EnvironmentId,
            WorkspaceVolumeBindingMode.Environment,
            WorkspaceVolumeAccessMode.ReadWriteMany,
            FirstStartCapacityGiB,
            storageOptions.StorageClassName,
            WorkspaceVolumeConsistency.Strict,
            reclaimPolicy,
            ownerDeletionPolicy,
            ImmutableArray<string>.Empty);
        if (currentVolume.Phase is not (EnvironmentWorkspaceVolumeState.Bound or
                EnvironmentWorkspaceVolumeState.Attached) ||
            currentVolume.Resource is null ||
            currentVolume.ResourceGeneration != previous.WorkspaceResourceGeneration ||
            currentVolume.DataGeneration != previous.WorkspaceDataGeneration ||
            !HasFirstStartWorkspaceSpec(currentVolume.Specification, expectedSpec))
            throw new RuntimeAuthorizationException("runtime_start_workspace_stale");

        var sandbox = await sandboxes.ProvisionCoordinatorReplacementAsync(
            caller,
            request,
            new SandboxProvisionApiRequest(
                previous.WorkspaceVolumeId,
                previous.WorkspaceResourceGeneration,
                previous.WorkspaceDataGeneration,
                "/workspace",
                ReadOnly: false,
                previous.NetworkPolicyGeneration,
                RuntimeRunStartKeys.SandboxIdempotencyKey(owner, request.BootstrapOperationId)),
            RequireCurrentAsync,
            cancellationToken).ConfigureAwait(false);
        if (sandbox.Resource is null || sandbox.Resource.Seam != ProviderSeam.Sandbox ||
            sandbox.State != SandboxLeaseState.Active)
            throw new RuntimeAuthorizationException("runtime_start_sandbox_unavailable");
        var placement = await sandboxes.GetCurrentRunBoundPlacementAsync(
                caller, owner.ProjectId, owner.RunId, fence.Owner.EnvironmentId, cancellationToken,
                includeRuntimeReadiness: true,
                includeRuntimeEndpoint: true)
                .ConfigureAwait(false)
            ?? throw new RuntimeAuthorizationException("runtime_start_placement_unavailable");
        var endpoint = placement.RuntimeReadiness?.Observation.RuntimeEndpoint?.Validate();
        if (!IsUsableFirstStartPlacement(
                placement, owner, sandbox.Resource, previous.NetworkPolicyGeneration,
                timeProvider.GetUtcNow()) ||
            endpoint is null)
            throw new RuntimeAuthorizationException("runtime_start_placement_stale");
        await endpointVerifier.VerifyLiveAsync(endpoint, cancellationToken).ConfigureAwait(false);
        // Recheck the workspace and placement after live endpoint verification before issuing a receipt.
        await RequireCurrentAsync(cancellationToken).ConfigureAwait(false);
        var verifiedVolume = await lifecycleStore.GetWorkspaceVolumeAsync(
            fence, previous.WorkspaceVolumeId, cancellationToken).ConfigureAwait(false);
        var currentPlacement = await sandboxes.GetCurrentRunBoundPlacementAsync(
                caller, owner.ProjectId, owner.RunId, fence.Owner.EnvironmentId, cancellationToken,
                includeRuntimeReadiness: true,
                includeRuntimeEndpoint: true).ConfigureAwait(false);
        if (verifiedVolume is null ||
            verifiedVolume.Phase != EnvironmentWorkspaceVolumeState.Attached ||
            verifiedVolume.ResourceGeneration != previous.WorkspaceResourceGeneration ||
            verifiedVolume.DataGeneration != previous.WorkspaceDataGeneration ||
            currentPlacement is null ||
            !IsUsableFirstStartPlacement(
                currentPlacement, owner, sandbox.Resource, previous.NetworkPolicyGeneration,
                timeProvider.GetUtcNow()) ||
            currentPlacement.LifecycleGeneration != placement.LifecycleGeneration ||
            currentPlacement.LeaseRevision != placement.LeaseRevision ||
            currentPlacement.Resource != placement.Resource ||
            currentPlacement.Endpoint != placement.Endpoint ||
            currentPlacement.Placement != placement.Placement ||
            currentPlacement.CurrentFencingGeneration != placement.CurrentFencingGeneration ||
            currentPlacement.ProviderFencingGeneration != placement.ProviderFencingGeneration ||
            currentPlacement.LeaseExpiresAt != placement.LeaseExpiresAt ||
            currentPlacement.RuntimeReadiness?.Observation.RuntimeEndpoint != endpoint)
            throw new RuntimeAuthorizationException("runtime_start_placement_stale");

        return new RuntimeRunStartPlacementReceipt(
            1,
            fence.Owner.EnvironmentId,
            profiles.DefaultSourceProfileId,
            previous.WorkspaceVolumeId,
            RuntimeRunStartKeys.SandboxIdempotencyKey(owner, request.BootstrapOperationId),
            previous.WorkspaceResourceGeneration,
            previous.WorkspaceDataGeneration,
            previous.NetworkPolicyGeneration,
            sandbox.OperationId,
            currentPlacement.Resource,
            currentPlacement.LifecycleGeneration,
            currentPlacement.LeaseRevision,
            currentPlacement.CurrentFencingGeneration,
            currentPlacement.ProviderFencingGeneration,
            currentPlacement.LeaseExpiresAt)
        {
            PodUid = endpoint.PodUid
        }.Validate();
    }

    public async Task<RuntimeRunStartCleanupReceipt> CleanupAsync(
        RuntimeRunStartPlacementRequest request,
        RuntimeActorAuthorization actor,
        CancellationToken cancellationToken)
    {
        request.Validate();
        var projection = request.Cleanup
            ?? throw new RuntimeAuthorizationException("runtime_start_cleanup_request_invalid");
        if (!actor.Bearer.IsUsable())
            throw new RuntimeAuthorizationException("runtime_start_actor_expired");
        var current = await ownerContexts.ReadCleanupAsync(
            actor, projection.ProjectId, projection.RunId, projection.RootSessionId, cancellationToken,
            projection.ContractVersion)
            .ConfigureAwait(false);
        projection.ValidateFor(current);
        if (projection.CleanupDisposition == "cleanup_complete")
        {
            if (!projection.ReceiptLinks.TryGetProperty("cleanup", out var savedCleanup) ||
                savedCleanup.Deserialize<RuntimeRunStartCleanupReceipt>(JsonOptions) is not { } cleanup ||
                cleanup.IntentId != projection.IntentId ||
                cleanup.LeaseState != "absent" &&
                cleanup.SandboxIdempotencyKey != RuntimeRunStartKeys.SandboxIdempotencyKey(
                    projection.TenantId, projection.ProjectId, projection.RunId,
                    projection.RootSessionId, projection.AcceptedSelectionHash,
                    projection.BootstrapOperationId))
                throw new RuntimeAuthorizationException("runtime_start_cleanup_receipt_missing");
            return cleanup.Validate();
        }

        RuntimeRunStartPlacementReceipt? placement = null;
        if (projection.ReceiptLinks.TryGetProperty("placement", out var savedPlacement))
        {
            placement = savedPlacement.Deserialize<RuntimeRunStartPlacementReceipt>(JsonOptions)
                ?? throw new RuntimeAuthorizationException("runtime_start_cleanup_attempt_invalid");
            placement.Validate();
        }
        var sandboxIdempotencyKey = RuntimeRunStartKeys.SandboxIdempotencyKey(
            projection.TenantId, projection.ProjectId, projection.RunId,
            projection.RootSessionId, projection.AcceptedSelectionHash,
            projection.BootstrapOperationId);
        if (placement is not null && placement.SandboxIdempotencyKey != sandboxIdempotencyKey)
            throw new RuntimeAuthorizationException("runtime_start_cleanup_attempt_stale");
        if (projection.ReceiptLinks.TryGetProperty("cleanupAttempt", out var cleanupAttemptElement))
        {
            var cleanupAttempt = cleanupAttemptElement.Deserialize<RuntimeRunStartCleanupAttempt>(JsonOptions)
                ?? throw new RuntimeAuthorizationException("runtime_start_cleanup_attempt_invalid");
            cleanupAttempt.Validate();
            if (cleanupAttempt.SandboxIdempotencyKey != sandboxIdempotencyKey ||
                placement is not null &&
                (cleanupAttempt.SandboxOperationId != placement.SandboxOperationId ||
                 cleanupAttempt.ResourceGeneration != placement.SandboxResource.Generation ||
                 cleanupAttempt.ProviderFencingGeneration != placement.ProviderFencingGeneration ||
                 cleanupAttempt.SandboxResource is not null &&
                    cleanupAttempt.SandboxResource != placement.SandboxResource))
                throw new RuntimeAuthorizationException("runtime_start_cleanup_attempt_stale");
        }

        var caller = new CurrentCallerRequest(actor.Bearer.GetValue(), actor.TenantSelector);
        async Task RequireCurrentAsync(CancellationToken token)
        {
            if (!actor.Bearer.IsUsable())
                throw new RuntimeAuthorizationException("runtime_start_actor_expired");
            var latest = await ownerContexts.ReadCleanupAsync(
                actor, projection.ProjectId, projection.RunId, projection.RootSessionId, token,
                projection.ContractVersion)
                .ConfigureAwait(false);
            projection.ValidateFor(latest);
        }

        var result = await sandboxes.AbandonCoordinatorFirstStartAsync(
            caller, projection, placement, RequireCurrentAsync, cancellationToken).ConfigureAwait(false);
        if (projection.ContractVersion == 1)
        {
            if (result is null)
                // No retained lease means there is no Sandbox resource to release.
                return new RuntimeRunStartCleanupReceipt(
                    projection.ContractVersion, projection.IntentId, Guid.Empty, 0, 0, null,
                    "absent", "cleanup_complete").Validate();
            var v1Disposition = result.State == SandboxLeaseState.Released
                ? "cleanup_complete"
                : "cleanup_pending";
            return new RuntimeRunStartCleanupReceipt(
                projection.ContractVersion,
                projection.IntentId,
                result.OperationId,
                result.ResourceGeneration,
                result.ProviderFencingGeneration,
                sandboxIdempotencyKey,
                JsonNamingPolicy.CamelCase.ConvertName(result.State.ToString()),
                v1Disposition).Validate();
        }

        var sandboxComplete = result is null || result.State == SandboxLeaseState.Released;
        if (sandboxComplete)
        {
            var expectedEnvironmentId = RuntimeRunStartKeys.EnvironmentId(
                projection.TenantId, projection.ProjectId, projection.RunId,
                projection.RootSessionId, projection.AcceptedSelectionHash);
            var workspaceOwner = new EnvironmentOwnerIdentity(
                projection.TenantId, projection.ProjectId, projection.RunId, expectedEnvironmentId);
            var workspaceVolumeId = RuntimeRunStartKeys.WorkspaceVolumeId(
                projection.TenantId, projection.ProjectId, projection.RunId,
                projection.RootSessionId, projection.AcceptedSelectionHash);
            var workspaceOutcome = await workspaceVolumes.CleanupDisposableRunStartWorkspaceAsync(
                workspaceOwner,
                workspaceVolumeId,
                projection,
                RequireCurrentAsync,
                cancellationToken).ConfigureAwait(false);
            if (workspaceOutcome == WorkspaceVolumeService.DisposableWorkspaceCleanupOutcome.Pending)
                throw new EnvironmentLifecycleException(
                    "environment_volume_cleanup_pending",
                    "Disposable workspace cleanup is still pending.");
        }

        if (result is null)
            return new RuntimeRunStartCleanupReceipt(
                projection.ContractVersion, projection.IntentId, Guid.Empty, 0, 0, null,
                "absent", "cleanup_complete").Validate();
        var disposition = result.State == SandboxLeaseState.Released
            ? "cleanup_complete"
            : "cleanup_pending";
        return new RuntimeRunStartCleanupReceipt(
            projection.ContractVersion,
            projection.IntentId,
            result.OperationId,
            result.ResourceGeneration,
            result.ProviderFencingGeneration,
            sandboxIdempotencyKey,
            JsonNamingPolicy.CamelCase.ConvertName(result.State.ToString()),
            disposition)
        {
            SandboxResource = result.Resource
        }.Validate();
    }

    public async Task<RuntimeRunStartRetirementReceipt> RetireFailedBootstrapAsync(
        RuntimeRunStartRetirementRequest request,
        RuntimeActorAuthorization actor,
        CancellationToken cancellationToken)
    {
        request.Validate();
        if (!actor.Bearer.IsUsable())
            throw new RuntimeAuthorizationException("runtime_start_actor_expired");
        var caller = new CurrentCallerRequest(actor.Bearer.GetValue(), actor.TenantSelector);

        async Task RequireCurrentAsync(CancellationToken token)
        {
            if (!actor.Bearer.IsUsable())
                throw new RuntimeAuthorizationException("runtime_start_actor_expired");
            var current = await ownerContexts.ReadAsync(
                actor,
                request.Owner.ProjectId,
                request.Owner.RunId,
                request.Owner.SessionId,
                token).ConfigureAwait(false);
            if (current != request.Owner)
                throw new RuntimeAuthorizationException("runtime_start_owner_context_stale");
        }

        await RequireCurrentAsync(cancellationToken).ConfigureAwait(false);
        var placement = request.Placement;
        var result = await sandboxes.RetireCoordinatorFirstStartAsync(
            caller, request, RequireCurrentAsync, cancellationToken).ConfigureAwait(false);
        if (result.OperationId != placement.SandboxOperationId ||
            result.ResourceGeneration != placement.SandboxResource.Generation ||
            result.ProviderFencingGeneration != placement.ProviderFencingGeneration ||
            result.Resource != placement.SandboxResource)
            throw new RuntimeAuthorizationException("runtime_start_retirement_receipt_invalid");
        return new RuntimeRunStartRetirementReceipt(
            request.ContractVersion,
            request.BootstrapOperationId,
            request.RuntimeInstanceId,
            request.RegistrationRevision,
            result.OperationId,
            result.ResourceGeneration,
            result.ProviderFencingGeneration,
            placement.SandboxIdempotencyKey,
            result.State == SandboxLeaseState.Released ? "released" : "pending")
            .ValidateFor(request);
    }

    public async Task<RuntimeRunStartRetirementReceipt> RetireReplacementAsync(
        RuntimeReplacementRetirementRequest request,
        RuntimeActorAuthorization actor,
        CancellationToken cancellationToken)
    {
        request.Validate();
        if (!actor.Bearer.IsUsable())
            throw new RuntimeAuthorizationException("runtime_start_actor_expired");
        var retirement = request.Retirement;
        var caller = new CurrentCallerRequest(actor.Bearer.GetValue(), actor.TenantSelector);
        async Task RequireCurrentAsync(CancellationToken token)
        {
            if (!actor.Bearer.IsUsable())
                throw new RuntimeAuthorizationException("runtime_start_actor_expired");
            var current = request.CheckpointRecoveryOperationId is { } recoveryOperationId
                ? await ownerContexts.ReadCheckpointRecoveryAsync(
                    actor, retirement.Owner.ProjectId, retirement.Owner.RunId,
                    retirement.Owner.SessionId, recoveryOperationId, token).ConfigureAwait(false)
                : await ownerContexts.ReadAsync(
                    actor, retirement.Owner.ProjectId, retirement.Owner.RunId,
                    retirement.Owner.SessionId, token).ConfigureAwait(false);
            // Recovery may advance these owner-state versions, but every other owner field must still match.
            var expected = request.CheckpointRecoveryOperationId is null
                ? retirement.Owner
                : retirement.Owner with
                {
                    OwnerStateVersion = current.OwnerStateVersion,
                    DecisionStateVersion = current.DecisionStateVersion
                };
            if (!RuntimeContractValidation.SameOwnerContext(current, expected))
                throw new RuntimeAuthorizationException("runtime_start_owner_context_stale");
        }

        await RequireCurrentAsync(cancellationToken).ConfigureAwait(false);
        var result = await sandboxes.RetireCoordinatorReplacementAsync(
            caller, request, RequireCurrentAsync, cancellationToken).ConfigureAwait(false);
        if (result.OperationId != retirement.Placement.SandboxOperationId ||
            result.ResourceGeneration != retirement.Placement.SandboxResource.Generation ||
            result.ProviderFencingGeneration != retirement.Placement.ProviderFencingGeneration ||
            result.Resource != retirement.Placement.SandboxResource)
            throw new RuntimeAuthorizationException("runtime_start_retirement_receipt_invalid");
        return new RuntimeRunStartRetirementReceipt(
            request.ContractVersion,
            retirement.BootstrapOperationId,
            retirement.RuntimeInstanceId,
            retirement.RegistrationRevision,
            result.OperationId,
            result.ResourceGeneration,
            result.ProviderFencingGeneration,
            retirement.Placement.SandboxIdempotencyKey,
            result.State == SandboxLeaseState.Released ? "released" : "pending")
            .ValidateFor(retirement);
    }

    /// <summary>
    /// Returns true when <c>VolumeId</c>, <c>ProjectId</c>, <c>Owner.Kind</c>, <c>Owner.Id</c>, <c>EnvironmentId</c>, and
    /// <c>StorageClass</c> match <paramref name="expected"/>. Fixed requirements are <c>BindingMode</c> = <c>Environment</c>,
    /// <c>AccessMode</c> = <c>ReadWriteMany</c>, <c>CapacityGiB</c> = <c>FirstStartCapacityGiB</c>, <c>Consistency</c> = <c>Strict</c>,
    /// <c>ReclaimPolicy</c> = <c>Retain</c>, <c>OwnerDeletionPolicy</c> = <c>Retain</c>, and <c>AuthorizedEnvironmentIds</c> is empty.
    /// It returns false if the spec is missing or any check fails; invalid JSON can throw.
    /// </summary>
    private static bool HasFirstStartWorkspaceSpec(JsonElement value, WorkspaceVolumeSpec expected)
    {
        var saved = value.Deserialize<WorkspaceVolumeSpec>(JsonOptions);
        return saved is not null &&
            expected.IsRunOwnedPrivateWorkspaceProfile() &&
            saved.IsRunOwnedPrivateWorkspaceProfile() &&
            saved.VolumeId == expected.VolumeId &&
            saved.ProjectId == expected.ProjectId &&
            saved.Owner.Kind == expected.Owner.Kind &&
            saved.Owner.Id == expected.Owner.Id &&
            saved.EnvironmentId == expected.EnvironmentId &&
            saved.CapacityGiB == FirstStartCapacityGiB &&
            saved.StorageClass == expected.StorageClass &&
            saved.ReclaimPolicy == expected.ReclaimPolicy &&
            saved.OwnerDeletionPolicy == expected.OwnerDeletionPolicy;
    }

    /// <summary>
    /// Returns true only for a current, active, unexpired v1 placement with matching owner, resource, fences, and network generation; it also requires a runtime endpoint and startup evidence. Returns false otherwise.
    /// </summary>
    private static bool IsUsableFirstStartPlacement(
        EnvironmentSandboxPlacementProjectionV1 placement,
        RuntimeOwnerContext owner,
        ProviderResourceRef expectedResource,
        long expectedNetworkGeneration,
        DateTimeOffset now)
    {
        var readiness = placement.RuntimeReadiness;
        var observation = readiness?.Observation;
        return IsValidFirstStartPendingPlacement(
                placement, owner, expectedResource, expectedNetworkGeneration, now) &&
            observation is not null &&
            HasFirstStartPhases(observation) &&
            observation.RuntimeEndpoint is not null;
    }

    private static bool HasValidFirstStartPlacementBase(
        EnvironmentSandboxPlacementProjectionV1 placement,
        RuntimeOwnerContext owner,
        ProviderResourceRef expectedResource,
        long expectedNetworkGeneration,
        DateTimeOffset now)
    {
        var observation = placement.RuntimeReadiness?.Observation;
        return placement.ContractVersion == 1 &&
            placement.TenantId == owner.TenantId &&
            placement.ProjectId == owner.ProjectId &&
            placement.RunId == owner.RunId &&
            placement.EnvironmentId == RuntimeRunStartKeys.EnvironmentId(owner) &&
            placement.IsCurrent &&
            placement.State == SandboxLeaseState.Active &&
            placement.Resource == expectedResource &&
            placement.LeaseExpiresAt > now &&
            placement.CurrentFencingGeneration == placement.ProviderFencingGeneration &&
            observation is not null &&
            observation.VerifiedNetworkGeneration == expectedNetworkGeneration;
    }

    private static bool IsValidFirstStartPendingPlacement(
        EnvironmentSandboxPlacementProjectionV1 placement,
        RuntimeOwnerContext owner,
        ProviderResourceRef expectedResource,
        long expectedNetworkGeneration,
        DateTimeOffset now)
    {
        var observation = placement.RuntimeReadiness?.Observation;
        return HasValidFirstStartPlacementBase(
                placement, owner, expectedResource, expectedNetworkGeneration, now) &&
            observation is not null &&
            observation.State is SandboxObservedState.Pending or SandboxObservedState.Ready &&
            observation.StartupFailure is null &&
            (observation.PodObservation is null ||
             observation.VmIsolationVerified && observation.WorkspaceAttachmentVerified);
    }

    private static bool IsValidFirstStartSchedulingTimeout(
        EnvironmentSandboxPlacementProjectionV1 placement,
        RuntimeOwnerContext owner,
        ProviderResourceRef expectedResource,
        long expectedNetworkGeneration,
        DateTimeOffset now,
        EnvironmentRuntimePlacementIdentity placementIdentity)
    {
        if (placementIdentity.Reobserve || placement.RuntimeReadiness is not { } readiness)
            return false;
        var observation = readiness.Observation;
        return HasValidFirstStartPlacementBase(
                placement, owner, expectedResource, expectedNetworkGeneration, now) &&
            observation.State == SandboxObservedState.Failed &&
            observation.StartupFailure is
            {
                Kind: SandboxStartupBudgetFailureKind.PhaseExceeded,
                Phase: SandboxStartupPhase.Scheduled
            } failure &&
            failure.BudgetSeconds == readiness.StartupBudgets.ScheduledSeconds &&
            failure.Deadline == readiness.LeaseCreatedAt.AddSeconds(readiness.StartupBudgets.ScheduledSeconds) &&
            observation.VmIsolationVerified &&
            observation.WorkspaceAttachmentVerified &&
            observation.PodObservation is { WorkspaceAttachment: not null } pod &&
            pod.IsolationConfigurationVerified &&
            pod.PodPhase is "Pending" or "Running" &&
            pod.EnvironmentFence == new EnvironmentGenerationFence(
                new(placement.TenantId, placement.ProjectId, placement.RunId, placement.EnvironmentId),
                placement.LifecycleGeneration) &&
            pod.Resource == placement.Resource &&
            pod.FencingGeneration == placement.ProviderFencingGeneration &&
            pod.ObservedAt >= readiness.LeaseCreatedAt &&
            pod.ObservedAt <= now &&
            pod.WorkspaceAttachment.MountPath == readiness.WorkspaceMountPath &&
            !string.IsNullOrEmpty(placementIdentity.SandboxUid) &&
            pod.SandboxUid == placementIdentity.SandboxUid &&
            !string.IsNullOrEmpty(placementIdentity.PodUid) &&
            pod.PodUid == placementIdentity.PodUid &&
            (observation.RuntimeEndpoint is null || observation.RuntimeEndpoint.PodUid == pod.PodUid);
    }

    private static bool HasFirstStartPhases(SandboxObservation observation) =>
        observation.StartupPhases.Any(phase => phase.Phase == SandboxStartupPhase.Scheduled) &&
        observation.StartupPhases.Any(phase => phase.Phase == SandboxStartupPhase.ImageReady) &&
        observation.StartupPhases.Any(phase => phase.Phase == SandboxStartupPhase.Started);

    private static bool IsConnectionRefused(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is SocketException socket &&
                socket.SocketErrorCode == SocketError.ConnectionRefused)
                return true;
        }
        return false;
    }
}
