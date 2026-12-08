using System.Security.Cryptography;
using System.Text;
using Agentweaver.Abstractions;
using Agentweaver.Identity;

namespace Agentweaver.Environment;

/// <summary>Builds runtime delivery and workspace contexts from current Sandbox placement and owner evidence.</summary>
public sealed class EnvironmentRuntimePlacementReader(
    EnvironmentSandboxManager placements,
    EnvironmentRuntimeOwnerContextClient runtimeOwner,
    TimeProvider timeProvider)
{
    /// <summary>Resolves the new Sandbox placement for a resume and validates retained source-release evidence.</summary>
    public Task<EnvironmentRuntimeWorkspaceContext?> GetResumeWorkspaceContextAsync(
        RuntimeActorAuthorization actor,
        RuntimeWorkspaceResumeRequest request,
        EnvironmentRuntimeBootstrapProfileRegistry profiles,
        Func<CancellationToken, Task> requireCurrent,
        CancellationToken cancellationToken,
        IEnvironmentRuntimeBootstrapProfileReplacementStore? profileReplacements = null)
    {
        request.Validate();
        var owner = request.SourceManifest.EnvironmentFence!.Owner;
        return placements.GetCurrentPlacementCoreAsync<EnvironmentRuntimeWorkspaceContext?>(
            new(actor.Bearer.GetValue(), actor.TenantSelector), owner.ProjectId, owner.RunId, owner.EnvironmentId,
            runBoundRead: true, async (placement, token) =>
            {
                await requireCurrent(token).ConfigureAwait(false);
                if (placement is null)
                    return null;
                var saved = placement.RuntimeResume
                    ?? throw new RuntimeAuthorizationException("runtime_resume_binding_unavailable");
                if (saved.OperationId != request.OperationId ||
                    !SameJson(saved.SourceManifest, request.SourceManifest) ||
                    !SameJson(saved.SourceRelease, request.SourceRelease))
                    throw new RuntimeAuthorizationException("runtime_resume_binding_changed");
                var evidence = placement.RuntimeWorkspace
                    ?? throw new RuntimeAuthorizationException("runtime_resume_workspace_unavailable");
                var readiness = placement.RuntimeReadiness
                    ?? throw new RuntimeAuthorizationException("runtime_resume_placement_unavailable");
                if (readiness.Observation.State is not (SandboxObservedState.Pending or SandboxObservedState.Ready) ||
                    !readiness.Observation.VmIsolationVerified || !readiness.Observation.WorkspaceAttachmentVerified ||
                    readiness.Observation.StartupFailure is not null ||
                    !readiness.Observation.StartupPhases.Any(phase => phase.Phase == SandboxStartupPhase.Scheduled) ||
                    !readiness.Observation.StartupPhases.Any(phase => phase.Phase == SandboxStartupPhase.ImageReady) ||
                    !readiness.Observation.StartupPhases.Any(phase => phase.Phase == SandboxStartupPhase.Started))
                    throw new RuntimeAuthorizationException("runtime_resume_placement_unavailable");
                var sourceBinding = saved.SourceRelease.HostReceipt.Registration.Binding;
                var bootstrap = await ProjectBootstrapProfileAsync(
                    placement, sourceBinding.ProfileId, profiles, profileReplacements, token,
                    sourceBinding: sourceBinding).ConfigureAwait(false);
                if (bootstrap.LeaseExpiresAt <= timeProvider.GetUtcNow() || !actor.Bearer.IsUsable())
                    throw new RuntimeAuthorizationException("runtime_resume_placement_stale");
                var context = new EnvironmentRuntimeWorkspaceContext(
                    1, bootstrap, evidence.Workspace, evidence.TransitionRevision);
                new RuntimeWorkspaceResumePlacementReceipt(
                    1, request.OperationId, request.SourceManifest.ManifestId, context).ValidateFor(request);
                await requireCurrent(token).ConfigureAwait(false);
                return context;
            }, cancellationToken, includeRuntimeReadiness: true, includeRuntimeWorkspace: true);
    }

    /// <summary>Resolves a runtime bootstrap context only for the current owner, profile, and placement.</summary>
    public Task<EnvironmentRuntimeBootstrapContext?> GetBootstrapContextAsync(
        RuntimeActorAuthorization actor, string projectId, string runId, string sessionId, string environmentId,
        string profileId, EnvironmentRuntimeBootstrapProfileRegistry profiles,
        CancellationToken cancellationToken,
        IEnvironmentRuntimeBootstrapProfileReplacementStore? profileReplacements = null,
        Guid? checkpointRecoveryOperationId = null) =>
        GetBootstrapContextCoreAsync(
            actor, projectId, runId, sessionId, environmentId, profileId, profiles,
            cancellationToken, profileReplacements, checkpointRecoveryOperationId,
            requireRuntimeEndpoint: false);

    internal Task<EnvironmentRuntimeBootstrapContext?> GetBootstrapContextWithEndpointAsync(
        RuntimeActorAuthorization actor, string projectId, string runId, string sessionId, string environmentId,
        string profileId, EnvironmentRuntimeBootstrapProfileRegistry profiles,
        CancellationToken cancellationToken,
        IEnvironmentRuntimeBootstrapProfileReplacementStore? profileReplacements = null) =>
        GetBootstrapContextCoreAsync(
            actor, projectId, runId, sessionId, environmentId, profileId, profiles,
            cancellationToken, profileReplacements, checkpointRecoveryOperationId: null,
            requireRuntimeEndpoint: true);

    private Task<EnvironmentRuntimeBootstrapContext?> GetBootstrapContextCoreAsync(
        RuntimeActorAuthorization actor, string projectId, string runId, string sessionId, string environmentId,
        string profileId, EnvironmentRuntimeBootstrapProfileRegistry profiles,
        CancellationToken cancellationToken,
        IEnvironmentRuntimeBootstrapProfileReplacementStore? profileReplacements,
        Guid? checkpointRecoveryOperationId,
        bool requireRuntimeEndpoint)
    {
        RuntimeContractValidation.ValidateIdentifier(sessionId);
        return placements.GetCurrentPlacementCoreAsync<EnvironmentRuntimeBootstrapContext?>(
            new(actor.Bearer.GetValue(), actor.TenantSelector), projectId, runId, environmentId,
            runBoundRead: true, (placement, token) => placement is null
                ? Task.FromResult<EnvironmentRuntimeBootstrapContext?>(null)
                : ProjectBootstrapAsync(
                    actor, placement, sessionId, profileId, profiles, profileReplacements, token,
                    checkpointRecoveryOperationId),
            cancellationToken,
            includeRuntimeEndpoint: requireRuntimeEndpoint,
            requireEndpointWhen: projection =>
                RequiresReplacementEndpoint(projection, profileId, profiles),
            allowPodStatusReread: !requireRuntimeEndpoint && checkpointRecoveryOperationId is null);
    }

    /// <summary>Combines the current bootstrap context with host readiness evidence for one session.</summary>
    public Task<EnvironmentRuntimeReadinessContext?> GetReadinessContextAsync(
        RuntimeActorAuthorization actor, string projectId, string runId, string sessionId, string environmentId,
        string profileId, EnvironmentRuntimeBootstrapProfileRegistry profiles,
        CancellationToken cancellationToken,
        IEnvironmentRuntimeBootstrapProfileReplacementStore? profileReplacements = null,
        Guid? checkpointRecoveryOperationId = null) =>
        GetReadinessContextCoreAsync(
            actor, projectId, runId, sessionId, environmentId, profileId, profiles,
            (context, _) => Task.FromResult(context), cancellationToken, profileReplacements,
            checkpointRecoveryOperationId);

    internal Task<EnvironmentRuntimeReadinessContext?> GetReadinessContextWithEndpointAsync(
        RuntimeActorAuthorization actor, string projectId, string runId, string sessionId, string environmentId,
        string profileId, EnvironmentRuntimeBootstrapProfileRegistry profiles,
        CancellationToken cancellationToken,
        IEnvironmentRuntimeBootstrapProfileReplacementStore? profileReplacements = null) =>
        GetReadinessContextCoreAsync(
            actor, projectId, runId, sessionId, environmentId, profileId, profiles,
            (context, _) => Task.FromResult(context), cancellationToken, profileReplacements,
            checkpointRecoveryOperationId: null,
            includeRuntimeEndpoint: true);

    internal Task<EnvironmentRuntimeReadinessContext?> GetReadinessContextWithHostRouteAsync(
        RuntimeActorAuthorization actor, string projectId, string runId, string sessionId, string environmentId,
        string profileId, EnvironmentRuntimeBootstrapProfileRegistry profiles,
        CancellationToken cancellationToken,
        IEnvironmentRuntimeBootstrapProfileReplacementStore? profileReplacements = null,
        bool includeRuntimeEndpoint = false) =>
        GetReadinessContextCoreAsync(
            actor, projectId, runId, sessionId, environmentId, profileId, profiles,
            (context, _) => Task.FromResult(context), cancellationToken, profileReplacements,
            checkpointRecoveryOperationId: null,
            includeRuntimeEndpoint: includeRuntimeEndpoint,
            includeHostRoute: true);

    private Task<TResult> GetReadinessContextCoreAsync<TResult>(
        RuntimeActorAuthorization actor, string projectId, string runId, string sessionId, string environmentId,
        string profileId, EnvironmentRuntimeBootstrapProfileRegistry profiles,
        Func<EnvironmentRuntimeReadinessContext?, CancellationToken, Task<TResult>> project,
        CancellationToken cancellationToken,
        IEnvironmentRuntimeBootstrapProfileReplacementStore? profileReplacements,
        Guid? checkpointRecoveryOperationId = null,
        bool includeRuntimeEndpoint = false,
        bool includeHostRoute = false)
    {
        RuntimeContractValidation.ValidateIdentifier(sessionId);
        return placements.GetCurrentPlacementCoreAsync(
            new(actor.Bearer.GetValue(), actor.TenantSelector), projectId, runId, environmentId,
            runBoundRead: true, async (placement, token) =>
            {
                if (placement is null)
                    return await project(null, token).ConfigureAwait(false);
                var evidence = placement.RuntimeReadiness
                    ?? throw new RuntimeAuthorizationException("runtime_readiness_unavailable");
                var bootstrap = await ProjectBootstrapAsync(
                    actor, placement, sessionId, profileId, profiles, profileReplacements, token,
                    checkpointRecoveryOperationId).ConfigureAwait(false)
                    ?? throw new RuntimeAuthorizationException("runtime_placement_unavailable");
                RuntimeHostRoute? hostRoute = null;
                if (includeHostRoute)
                {
                    if (evidence.RequiresPinnedHostRoute)
                    {
                        var endpoint = evidence.Observation.RuntimeEndpoint?.Validate()
                            ?? throw new RuntimeAuthorizationException("runtime_host_route_unavailable");
                        if (endpoint.ReceiverConfigureEndpoint != bootstrap.ConfigureEndpoint ||
                            evidence.Observation.PodObservation is { } pod && pod.PodUid != endpoint.PodUid)
                            throw new RuntimeAuthorizationException("runtime_host_route_unavailable");
                        hostRoute = new RuntimeHostRoute(1, RuntimeHostRouteMode.PinnedPod)
                        {
                            Endpoint = endpoint
                        }.Validate();
                    }
                    else
                    {
                        if (evidence.Observation.RuntimeEndpoint is not null)
                            throw new RuntimeAuthorizationException("runtime_host_route_invalid");
                        hostRoute = new RuntimeHostRoute(1, RuntimeHostRouteMode.Direct).Validate();
                    }
                }
                var context = new EnvironmentRuntimeReadinessContext(
                    1, bootstrap, evidence.LeaseCreatedAt, evidence.Observation,
                    evidence.StartupBudgets, evidence.WorkspaceMountPath)
                {
                    HostRoute = hostRoute
                };
                return await project(context, token).ConfigureAwait(false);
            }, cancellationToken, includeRuntimeReadiness: true,
            includeRuntimeEndpoint: includeRuntimeEndpoint,
            includeHostRoute: includeHostRoute,
            requireEndpointWhen: projection => RequiresReplacementEndpoint(projection, profileId, profiles));
    }

    /// <summary>
    /// Requires a complete current Pod configuration observation through the same owner-locked,
    /// run-bound authorization path as readiness. It does not attest invocation ownership or Host mounts.
    /// </summary>
    public Task<SandboxPodObservation> GetPodObservationAsync(
        RuntimeActorAuthorization actor, string projectId, string runId, string sessionId, string environmentId,
        string profileId, EnvironmentRuntimeBootstrapProfileRegistry profiles,
        CancellationToken cancellationToken,
        IEnvironmentRuntimeBootstrapProfileReplacementStore? profileReplacements = null) =>
        GetPodObservationAsync(
            actor, projectId, runId, sessionId, environmentId, profileId, profiles,
            (_, pod, _) => Task.FromResult(pod), cancellationToken, profileReplacements);

    /// <summary>
    /// Runs a bounded owner-receipt verifier under the placement's owner lock and current authorization.
    /// The callback must not perform effects, recurse through placement APIs, or reacquire the owner lock.
    /// </summary>
    public Task<TResult> GetPodObservationAsync<TResult>(
        RuntimeActorAuthorization actor, string projectId, string runId, string sessionId, string environmentId,
        string profileId, EnvironmentRuntimeBootstrapProfileRegistry profiles,
        Func<EnvironmentRuntimeReadinessContext, SandboxPodObservation, CancellationToken, Task<TResult>> verifyAndProject,
        CancellationToken cancellationToken,
        IEnvironmentRuntimeBootstrapProfileReplacementStore? profileReplacements = null)
    {
        ArgumentNullException.ThrowIfNull(verifyAndProject);
        return GetReadinessContextCoreAsync(
            actor, projectId, runId, sessionId, environmentId, profileId, profiles,
            async (context, token) =>
            {
                var pod = RequirePodObservation(context, timeProvider.GetUtcNow());
                var result = await verifyAndProject(context!, pod, token).ConfigureAwait(false);
                var expected = context!.Placement.RuntimeOwnerContext
                    ?? throw new RuntimeAuthorizationException("runtime_owner_context_stale");
                await RequireSameOwnerContextAsync(
                    actor, expected, pod.EnvironmentFence.Owner, projectId, runId, sessionId, token)
                    .ConfigureAwait(false);
                _ = RequirePodObservation(context, timeProvider.GetUtcNow());
                return result;
            }, cancellationToken, profileReplacements);
    }

    internal static SandboxPodObservation RequirePodObservation(
        EnvironmentRuntimeReadinessContext? context, DateTimeOffset now)
    {
        if (context?.Observation.PodObservation is not { WorkspaceAttachment: not null } pod ||
            !pod.IsolationConfigurationVerified ||
            pod.EnvironmentFence != new EnvironmentGenerationFence(
                new(context.Placement.TenantId, context.Placement.ProjectId, context.Placement.RunId,
                    context.Placement.EnvironmentId), context.Placement.LifecycleGeneration) ||
            pod.Resource != context.Placement.Resource ||
            pod.FencingGeneration != context.Placement.ProviderFencingGeneration ||
            context.Placement.CurrentFencingGeneration != context.Placement.ProviderFencingGeneration ||
            context.Placement.LeaseExpiresAt <= now ||
            pod.ObservedAt < context.LeaseCreatedAt || pod.ObservedAt > now ||
            pod.WorkspaceAttachment.MountPath != context.WorkspaceMountPath ||
            context.Observation.RuntimeEndpoint is { } endpoint && endpoint.PodUid != pod.PodUid)
            throw new RuntimeAuthorizationException("runtime_pod_observation_unavailable");
        return pod;
    }

    /// <summary>Combines current host placement with the persisted workspace binding for one session.</summary>
    public Task<EnvironmentRuntimeWorkspaceContext?> GetWorkspaceContextAsync(
        RuntimeActorAuthorization actor, string projectId, string runId, string sessionId, string environmentId,
        string profileId, EnvironmentRuntimeBootstrapProfileRegistry profiles,
        CancellationToken cancellationToken,
        IEnvironmentRuntimeBootstrapProfileReplacementStore? profileReplacements = null)
    {
        RuntimeContractValidation.ValidateIdentifier(sessionId);
        return placements.GetCurrentPlacementCoreAsync<EnvironmentRuntimeWorkspaceContext?>(
            new(actor.Bearer.GetValue(), actor.TenantSelector), projectId, runId, environmentId,
            runBoundRead: true, async (placement, token) =>
            {
                if (placement is null)
                    return null;
                var workspace = placement.RuntimeWorkspace
                    ?? throw new RuntimeAuthorizationException("runtime_workspace_unavailable");
                var bootstrap = await ProjectBootstrapAsync(
                    actor, placement, sessionId, profileId, profiles, profileReplacements, token).ConfigureAwait(false)
                    ?? throw new RuntimeAuthorizationException("runtime_placement_unavailable");
                return new(1, bootstrap, workspace.Workspace, workspace.TransitionRevision);
            }, cancellationToken, includeRuntimeWorkspace: true,
            requireEndpointWhen: projection => RequiresReplacementEndpoint(projection, profileId, profiles));
    }

    /// <summary>
    /// Replaces a stale profile only after current owner context and live endpoint checks succeed.
    /// The saved replacement is bound to the accepted actor, selection, and lease version.
    /// </summary>
    public Task<RuntimeBootstrapProfileResolveReceipt> ResolveCurrentProfileAsync(
        RuntimeActorAuthorization actor,
        string projectId,
        string runId,
        string sessionId,
        string environmentId,
        string sourceProfileId,
        EnvironmentRuntimeBootstrapProfileRegistry profiles,
        IEnvironmentRuntimeBootstrapProfileReplacementStore replacements,
        EnvironmentRuntimeEndpointVerifier endpointVerifier,
        CancellationToken cancellationToken,
        Guid? checkpointRecoveryOperationId = null)
    {
        RuntimeContractValidation.ValidateIdentifier(sessionId);
        RuntimeContractValidation.ValidateIdentifier(sourceProfileId);
        return placements.GetCurrentPlacementCoreAsync(
            new(actor.Bearer.GetValue(), actor.TenantSelector),
            projectId,
            runId,
            environmentId,
            runBoundRead: true,
            async (placement, token) =>
            {
                if (placement is null || placement.LeaseExpiresAt <= timeProvider.GetUtcNow())
                    throw new RuntimeAuthorizationException("runtime_placement_unavailable");
                var owner = new EnvironmentOwnerIdentity(
                    placement.TenantId, placement.ProjectId, placement.RunId, placement.EnvironmentId);
                var ownerContext = await ReadOwnerContextAsync(
                    actor, owner, projectId, runId, sessionId, token, checkpointRecoveryOperationId)
                    .ConfigureAwait(false);
                var runtimeEndpoint = placement.RuntimeReadiness?.Observation.RuntimeEndpoint?.Validate()
                    ?? throw new RuntimeAuthorizationException("runtime_bootstrap_profile_endpoint_unavailable");
                var configureEndpoint = runtimeEndpoint.ReceiverConfigureEndpoint
                    ?? throw new RuntimeAuthorizationException("runtime_bootstrap_profile_endpoint_unavailable");
                _ = runtimeEndpoint.ValidateForConfigureEndpoint(configureEndpoint);
                await endpointVerifier.VerifyLiveAsync(runtimeEndpoint, token).ConfigureAwait(false);
                await RequireSameOwnerContextAsync(
                    actor, ownerContext, owner, projectId, runId, sessionId, token,
                    checkpointRecoveryOperationId).ConfigureAwait(false);

                EnvironmentRuntimeBootstrapProfileReplacement? sourceReplacement = null;
                EnvironmentRuntimeBootstrapProfileRegistration? sourceRegistration;
                if (!profiles.TryResolveSource(
                    owner, sourceProfileId, placement.Resource, runtimeEndpoint, out sourceRegistration))
                {
                    sourceReplacement = await replacements.ReadAsync(owner, sourceProfileId, token)
                        .ConfigureAwait(false);
                    if (sourceReplacement is not null &&
                        (!sourceReplacement.MatchesOwnerContext(ownerContext) ||
                         !profiles.TryResolveSource(owner, sourceReplacement.SourceProfileId,
                             placement.Resource, runtimeEndpoint, out sourceRegistration) ||
                         !sourceReplacement.MatchesSourceProfile(sourceRegistration!, sourceProfileId)))
                        throw new RuntimeAuthorizationException("runtime_bootstrap_profile_replacement_conflict");
                }
                if (sourceRegistration is null ||
                    sourceRegistration.Owner != owner ||
                    sourceRegistration.Profile.ProfileId !=
                        (sourceReplacement?.SourceProfileId ?? sourceProfileId))
                    throw new RuntimeAuthorizationException("runtime_delivery_unavailable");

                var sourceProfileConfigurationHash =
                    EnvironmentRuntimeBootstrapProfileReplacement.ConfigurationHash(sourceRegistration.Profile);
                if (sourceReplacement is { } existing &&
                    existing.MatchesCurrentPlacement(placement) &&
                    existing.RuntimeEndpoint == runtimeEndpoint &&
                    existing.Registration.Profile.ConfigureEndpoint == configureEndpoint)
                    return new RuntimeBootstrapProfileResolveReceipt(1, sourceProfileId, sourceProfileId)
                        .ValidateFor(sourceProfileId);

                var replacementProfileId = CreateReplacementProfileId(
                    owner, sourceProfileId, sourceRegistration.Profile.ProfileId,
                    ownerContext.ActorIssuer, ownerContext.ActorId, ownerContext.AcceptedSelectionHash,
                    placement, runtimeEndpoint);
                if (profiles.TryResolveSource(owner, replacementProfileId, out _))
                    throw new RuntimeAuthorizationException("runtime_bootstrap_profile_replacement_conflict");
                var registration = new EnvironmentRuntimeBootstrapProfileRegistration(
                    owner,
                    sourceRegistration.Profile with
                    {
                        ProfileId = replacementProfileId,
                        ConfigureEndpoint = configureEndpoint
                    },
                    placement.Resource).Validate();
                var replacement = new EnvironmentRuntimeBootstrapProfileReplacement(
                    1,
                    sourceRegistration.Profile.ProfileId,
                    sourceProfileId,
                    ownerContext.ActorIssuer,
                    ownerContext.ActorId,
                    ownerContext.AcceptedSelectionHash,
                    sourceProfileConfigurationHash,
                    EnvironmentRuntimeBootstrapProfileReplacement.ConfigurationHash(registration.Profile),
                    registration,
                    placement.LifecycleGeneration,
                    placement.CurrentFencingGeneration,
                    placement.ProviderFencingGeneration,
                    placement.LeaseRevision,
                    placement.LeaseExpiresAt,
                    runtimeEndpoint).Validate();
                if (!replacement.MatchesOwnerContext(ownerContext) ||
                    !replacement.MatchesSourceProfile(sourceRegistration, replacementProfileId))
                    throw new RuntimeAuthorizationException("runtime_bootstrap_profile_replacement_conflict");
                var saved = await replacements.AppendAsync(
                    replacement,
                    async currentToken =>
                    {
                        if (!replacement.MatchesOwnerContext(ownerContext) ||
                            !replacement.MatchesSourceProfile(sourceRegistration, replacementProfileId))
                            throw new RuntimeAuthorizationException(
                                "runtime_bootstrap_profile_replacement_conflict");
                        await RequireSameOwnerContextAsync(
                            actor, ownerContext, owner, projectId, runId, sessionId, currentToken)
                            .ConfigureAwait(false);
                    },
                    token).ConfigureAwait(false);
                if (saved != replacement ||
                    !saved.MatchesOwnerContext(ownerContext) ||
                    !saved.MatchesSourceProfile(sourceRegistration, replacementProfileId))
                    throw new RuntimeAuthorizationException("runtime_bootstrap_profile_replacement_conflict");
                await RequireSameOwnerContextAsync(
                    actor, ownerContext, owner, projectId, runId, sessionId, token).ConfigureAwait(false);
                return new RuntimeBootstrapProfileResolveReceipt(
                    1, sourceProfileId, saved.Registration.Profile.ProfileId).ValidateFor(sourceProfileId);
            },
            cancellationToken,
            includeRuntimeEndpoint: true,
            allowPodStatusReread: checkpointRecoveryOperationId is null);
    }

    private async Task<EnvironmentRuntimeBootstrapContext?> ProjectBootstrapAsync(
        RuntimeActorAuthorization actor, EnvironmentSandboxPlacementProjectionV1 placement,
        string sessionId, string profileId, EnvironmentRuntimeBootstrapProfileRegistry profiles,
        IEnvironmentRuntimeBootstrapProfileReplacementStore? profileReplacements,
        CancellationToken token,
        Guid? checkpointRecoveryOperationId = null)
    {
        var ownerContext = checkpointRecoveryOperationId is { } operationId
            ? await runtimeOwner.ReadCheckpointRecoveryAsync(
                actor, placement.ProjectId, placement.RunId, sessionId, operationId, token).ConfigureAwait(false)
            : await runtimeOwner.ReadAsync(
                actor, placement.ProjectId, placement.RunId, sessionId, token).ConfigureAwait(false);
        if (ownerContext.ContractVersion != 1 || ownerContext.TenantId != placement.TenantId ||
            ownerContext.ProjectId != placement.ProjectId || ownerContext.RunId != placement.RunId ||
            ownerContext.SessionId != sessionId || !actor.Bearer.IsUsable() ||
            placement.LeaseExpiresAt <= timeProvider.GetUtcNow())
            throw new RuntimeAuthorizationException("runtime_owner_context_stale");
        var bootstrap = await ProjectBootstrapProfileAsync(
            placement, profileId, profiles, profileReplacements, token, ownerContext: ownerContext)
            .ConfigureAwait(false);
        // Reject the result if owner context changed while placement and profile data were read.
        await RequireSameOwnerContextAsync(
            actor,
            ownerContext,
            new(placement.TenantId, placement.ProjectId, placement.RunId, placement.EnvironmentId),
            placement.ProjectId,
            placement.RunId,
            sessionId,
            token,
            checkpointRecoveryOperationId).ConfigureAwait(false);
        return bootstrap with { RuntimeOwnerContext = ownerContext };
    }

    private async Task<RuntimeOwnerContext> ReadOwnerContextAsync(
        RuntimeActorAuthorization actor,
        EnvironmentOwnerIdentity owner,
        string projectId,
        string runId,
        string sessionId,
        CancellationToken cancellationToken,
        Guid? checkpointRecoveryOperationId = null)
    {
        var context = checkpointRecoveryOperationId is { } operationId
            ? await runtimeOwner.ReadCheckpointRecoveryAsync(
                actor, projectId, runId, sessionId, operationId, cancellationToken).ConfigureAwait(false)
            : await runtimeOwner.ReadAsync(
                actor, projectId, runId, sessionId, cancellationToken).ConfigureAwait(false);
        if (context.ContractVersion != 1 || context.TenantId != owner.TenantId ||
            context.ProjectId != projectId || context.RunId != runId ||
            context.SessionId != sessionId || !actor.Bearer.IsUsable())
            throw new RuntimeAuthorizationException("runtime_owner_context_stale");
        return context;
    }

    private async Task RequireSameOwnerContextAsync(
        RuntimeActorAuthorization actor,
        RuntimeOwnerContext expected,
        EnvironmentOwnerIdentity owner,
        string projectId,
        string runId,
        string sessionId,
        CancellationToken cancellationToken,
        Guid? checkpointRecoveryOperationId = null)
    {
        if (await ReadOwnerContextAsync(
                actor, owner, projectId, runId, sessionId, cancellationToken, checkpointRecoveryOperationId)
                .ConfigureAwait(false) != expected)
            throw new RuntimeAuthorizationException("runtime_owner_context_stale");
    }

    internal async Task<EnvironmentRuntimeBootstrapContext> ProjectBootstrapProfileAsync(
        EnvironmentSandboxPlacementProjectionV1 placement,
        string profileId,
        EnvironmentRuntimeBootstrapProfileRegistry profiles,
        IEnvironmentRuntimeBootstrapProfileReplacementStore? profileReplacements,
        CancellationToken cancellationToken,
        RuntimeOwnerContext? ownerContext = null,
        RuntimeBinding? sourceBinding = null)
    {
        var target = GetProfileTarget(placement, profileId);
        if (profiles.TryResolve(target.Owner, profileId, target.Resource, out var configured))
            return ProjectBootstrapProfile(placement, profileId, configured!);

        var replacement = profileReplacements is null
            ? null
            : await profileReplacements.ReadAsync(target.Owner, profileId, cancellationToken).ConfigureAwait(false);
        if (replacement is null || replacement.Registration.Placement != target.Resource)
            throw new RuntimeAuthorizationException("runtime_delivery_unavailable");
        var identityMatches = ownerContext is not null
            ? replacement.MatchesOwnerContext(ownerContext)
            : sourceBinding is not null && replacement.MatchesRuntimeBinding(sourceBinding);
        if (!identityMatches ||
            !profiles.TryResolveSource(target.Owner, replacement.SourceProfileId,
                target.Resource, target.RuntimeEndpoint, out var sourceRegistration) ||
            !replacement.MatchesSourceProfile(sourceRegistration!, profileId))
            throw new RuntimeAuthorizationException("runtime_bootstrap_profile_replacement_conflict");

        // The saved source profile targets its old lease; a replacement profile must match the new lease.
        if (placement.RuntimeResume is { } resume)
        {
            var binding = resume.SourceRelease.HostReceipt.Registration.Binding;
            if (profileId == binding.ProfileId)
            {
                if (replacement.LifecycleGeneration != binding.EnvironmentLifecycleGeneration ||
                    replacement.CurrentFencingGeneration != binding.EnvironmentCurrentFencingGeneration ||
                    replacement.ProviderFencingGeneration != binding.EnvironmentProviderFencingGeneration ||
                    replacement.LeaseRevision != binding.EnvironmentLeaseRevision ||
                    replacement.Registration.Profile.ConfigureEndpoint != binding.ConfigureEndpoint)
                    throw new RuntimeAuthorizationException("runtime_resume_profile_stale");
            }
            else if (replacement.RequestedSourceProfileId != binding.ProfileId ||
                     !replacement.MatchesCurrentPlacement(placement) ||
                     replacement.RuntimeEndpoint != target.RuntimeEndpoint ||
                     replacement.Registration.Profile.ConfigureEndpoint != binding.ConfigureEndpoint)
                throw new RuntimeAuthorizationException("runtime_resume_profile_stale");
        }
        else
        {
            if (!replacement.MatchesCurrentPlacement(placement) ||
                placement.RuntimeReadiness?.Observation.RuntimeEndpoint != replacement.RuntimeEndpoint)
                throw new RuntimeAuthorizationException("runtime_delivery_unavailable");
        }
        return ProjectBootstrapProfile(placement, profileId, replacement.Registration);
    }

    /// <summary>Projects a registered profile into the current placement context.</summary>
    internal static EnvironmentRuntimeBootstrapContext ProjectBootstrapProfile(
        EnvironmentSandboxPlacementProjectionV1 placement,
        string profileId,
        EnvironmentRuntimeBootstrapProfileRegistry profiles)
    {
        var target = GetProfileTarget(placement, profileId);
        var registration = profiles.Resolve(target.Owner, profileId, target.Resource);
        return ProjectBootstrapProfile(placement, profileId, new EnvironmentRuntimeBootstrapProfileRegistration(
            target.Owner, registration, target.Resource));
    }

    /// <summary>Builds a validated bootstrap context from the matching profile registration and runtime endpoint.</summary>
    private static EnvironmentRuntimeBootstrapContext ProjectBootstrapProfile(
        EnvironmentSandboxPlacementProjectionV1 placement,
        string profileId,
        EnvironmentRuntimeBootstrapProfileRegistration registration)
    {
        var target = GetProfileTarget(placement, profileId);
        if (registration.Owner != target.Owner ||
            registration.Profile.ProfileId != profileId ||
            registration.Placement != target.Resource)
            throw new RuntimeAuthorizationException("runtime_delivery_unavailable");
        var profile = registration.Profile;
        var endpoint = target.RuntimeEndpoint;
        var configureEndpoint = endpoint?.ReceiverConfigureEndpoint ?? profile.ConfigureEndpoint;
        if (endpoint is not null)
            _ = endpoint.ValidateForConfigureEndpoint(configureEndpoint);
        return new EnvironmentRuntimeBootstrapContext(
            1, placement.TenantId, placement.ProjectId, placement.RunId, placement.EnvironmentId,
            placement.LifecycleGeneration, placement.CurrentFencingGeneration,
            placement.ProviderFencingGeneration, placement.LeaseRevision, placement.LeaseExpiresAt,
            placement.Resource, placement.Endpoint, placement.Placement,
            profile.ProfileId,
            configureEndpoint,
            profile.ObservationEndpoint)
        {
            Image = placement.Image,
            McpServer = profile.McpServer,
            RuntimeEndpoint = endpoint
        };
    }

    /// <summary>Identifies the correct owner and resource when resolving an active or resume placement.</summary>
    private static ProfileTarget GetProfileTarget(
        EnvironmentSandboxPlacementProjectionV1 placement,
        string profileId)
    {
        var owner = new EnvironmentOwnerIdentity(
            placement.TenantId, placement.ProjectId, placement.RunId, placement.EnvironmentId);
        var profileResource = placement.Resource;
        var endpoint = placement.RuntimeReadiness?.Observation.RuntimeEndpoint?.Validate();
        if (placement.RuntimeResume is { } resume)
        {
            var binding = resume.SourceRelease.HostReceipt.Registration.Binding;
            if (resume.SourceManifest.EnvironmentFence!.Owner != owner ||
                placement.LifecycleGeneration != checked(resume.SourceManifest.EnvironmentFence.LifecycleGeneration + 1))
                throw new RuntimeAuthorizationException("runtime_resume_profile_stale");
            // The original profile still names the saved Sandbox; replacement profiles use this placement.
            profileResource = profileId == binding.ProfileId
                ? new(ProviderSeam.Sandbox, binding.PlacementProviderId!,
                    binding.PlacementUid, binding.PlacementGeneration)
                : placement.Resource;
            endpoint = placement.RuntimeReadiness?.Observation.RuntimeEndpoint?.Validate()
                ?? throw new RuntimeAuthorizationException("runtime_resume_endpoint_unavailable");
        }
        return new(owner, profileResource, endpoint);
    }

    /// <summary>Checks whether the requested profile needs a persisted replacement endpoint before projection.</summary>
    private static bool RequiresReplacementEndpoint(
        EnvironmentSandboxPlacementProjectionV1 placement,
        string profileId,
        EnvironmentRuntimeBootstrapProfileRegistry profiles)
    {
        var owner = new EnvironmentOwnerIdentity(
            placement.TenantId, placement.ProjectId, placement.RunId, placement.EnvironmentId);
        return !profiles.TryResolve(owner, profileId, placement.Resource, out _);
    }

    /// <summary>Derives a deterministic replacement profile ID from actor, selection, placement, and endpoint data.</summary>
    internal static string CreateReplacementProfileId(
        EnvironmentOwnerIdentity owner,
        string requestedSourceProfileId,
        string sourceProfileId,
        string actorIssuer,
        string actorId,
        string acceptedSelectionHash,
        EnvironmentSandboxPlacementProjectionV1 placement,
        SandboxRuntimeHttpsEndpoint endpoint)
    {
        var identity = string.Join('\0',
            owner.TenantId,
            owner.ProjectId,
            owner.RunId,
            owner.EnvironmentId,
            requestedSourceProfileId,
            sourceProfileId,
            actorIssuer,
            actorId,
            acceptedSelectionHash,
            placement.Resource.ProviderId,
            placement.Resource.ResourceId,
            placement.Resource.Generation.ToString(System.Globalization.CultureInfo.InvariantCulture),
            placement.LifecycleGeneration.ToString(System.Globalization.CultureInfo.InvariantCulture),
            placement.CurrentFencingGeneration.ToString(System.Globalization.CultureInfo.InvariantCulture),
            placement.ProviderFencingGeneration.ToString(System.Globalization.CultureInfo.InvariantCulture),
            placement.LeaseRevision.ToString(System.Globalization.CultureInfo.InvariantCulture),
            placement.LeaseExpiresAt.UtcTicks.ToString(System.Globalization.CultureInfo.InvariantCulture),
            endpoint.Address.AbsoluteUri,
            endpoint.PodUid,
            endpoint.ServiceUid);
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(identity)))[..24];
        return $"{requestedSourceProfileId[..Math.Min(requestedSourceProfileId.Length, 220)]}.r.{hash}";
    }

    /// <summary>Bundles the owner, exact Sandbox resource, and optional runtime endpoint used for profile resolution.</summary>
    private sealed record ProfileTarget(
        EnvironmentOwnerIdentity Owner,
        ProviderResourceRef Resource,
        SandboxRuntimeHttpsEndpoint? RuntimeEndpoint);

    private static bool SameJson<T>(T left, T right) =>
        System.Text.Json.JsonElement.DeepEquals(
            System.Text.Json.JsonSerializer.SerializeToElement(left, new System.Text.Json.JsonSerializerOptions(
                System.Text.Json.JsonSerializerDefaults.Web)),
            System.Text.Json.JsonSerializer.SerializeToElement(right, new System.Text.Json.JsonSerializerOptions(
                System.Text.Json.JsonSerializerDefaults.Web)));
}
