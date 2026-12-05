using System.Collections.Immutable;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Agentweaver.Abstractions;
using Agentweaver.Identity;
using Agentweaver.Providers;
using Agentweaver.Providers.Sandbox.AgentSandbox;

namespace Agentweaver.Environment;

/// <summary>Input for applying an egress policy with a required predecessor generation.</summary>
public sealed record ApplyEnvironmentEgressRequest(
    EnvironmentGenerationFence Fence,
    long PolicyGeneration,
    long ExpectedPreviousPolicyGeneration,
    string IdempotencyKey);

/// <summary>Input that identifies one reserved egress effect for reconciliation.</summary>
public sealed record ReconcileEnvironmentEgressRequest(
    EnvironmentGenerationFence Fence,
    Guid OperationId);

/// <summary>Reports policy readiness, revocation, observed state, pinned binding, or a coded failure.</summary>
public sealed record EnvironmentEgressOperationResult(
    bool ReadyForDispatch,
    bool Revoked,
    CiliumPolicyObservation? AppliedState,
    PinnedNetworkPolicyBinding? Binding,
    string? FailureCode,
    string? FailureMessage);

/// <summary>
/// Authorizes each run's egress selection and coordinates generation-fenced policy effects with Cilium.
/// Readiness is returned only after the exact policy and the caller's current authority are verified.
/// </summary>
public sealed class EnvironmentEgressManager
{
    private readonly IProjectsConfigClient projects;
    private readonly CiliumEgressPolicyAdapter cilium;
    private readonly CiliumEgressProviderOptions providerOptions;
    private readonly IEnvironmentLifecycleStore lifecycleStore;
    private readonly CiliumPlatformEgressOptions? platformOptions;
    private readonly IPlatformPolicySourceReader? policySource;
    private readonly IKubernetesPolicyInventorySource? inventorySource;
    private readonly CanonicalPlatformEgressCeilingOptions _canonicalCeiling;

    public EnvironmentEgressManager(
        IProjectsConfigClient projects,
        CiliumEgressPolicyAdapter cilium,
        CiliumEgressProviderOptions providerOptions,
        IEnvironmentLifecycleStore lifecycleStore)
        : this(projects, cilium, providerOptions, lifecycleStore, null, null, null, null)
    {
    }

    internal EnvironmentEgressManager(
        IProjectsConfigClient projects,
        CiliumEgressPolicyAdapter cilium,
        CiliumEgressProviderOptions providerOptions,
        IEnvironmentLifecycleStore lifecycleStore,
        CiliumPlatformEgressOptions? platformOptions,
        CanonicalPlatformEgressCeilingOptions? canonicalCeilingOptions,
        IPlatformPolicySourceReader? policySource,
        IKubernetesPolicyInventorySource? inventorySource = null)
    {
        this.projects = projects;
        this.cilium = cilium;
        this.providerOptions = providerOptions;
        this.lifecycleStore = lifecycleStore;
        this.platformOptions = platformOptions;
        this.policySource = policySource;
        this.inventorySource = inventorySource;
        _canonicalCeiling = ValidateCanonicalCeiling(canonicalCeilingOptions, platformOptions, policySource);
    }

    internal bool IsCanonicalModeEnabled => _canonicalCeiling.Enabled;

    private static CanonicalPlatformEgressCeilingOptions ValidateCanonicalCeiling(
        CanonicalPlatformEgressCeilingOptions? options,
        CiliumPlatformEgressOptions? ciliumPlatformOptions,
        IPlatformPolicySourceReader? source)
    {
        var resolved = options ?? CanonicalPlatformEgressCeilingOptions.Disabled;
        if (resolved.Enabled && (resolved.Pin is null || ciliumPlatformOptions is null || source is null))
            throw new InvalidOperationException(
                "Canonical platform egress mode requires a complete pin, Cilium platform options, and an authenticated Policy source reader.");
        return resolved;
    }

    private Task<CompiledEgressIntent> EnforceCanonicalCeilingAsync(
        CompiledEgressIntent intent,
        CancellationToken cancellationToken,
        RuntimeOwnerContext? firstStartOwner = null) =>
        CanonicalPlatformEgressCeilingEvaluator.EvaluateAsync(
            intent, firstStartOwner, _canonicalCeiling, platformOptions, policySource, cancellationToken);

    private Task<(CompiledEgressIntent Intent, SystemOnlyPolicyCeiling? SystemCeiling)>
        EnforceCanonicalCeilingWithSystemCeilingAsync(
            CompiledEgressIntent intent,
            CancellationToken cancellationToken,
            RuntimeOwnerContext? firstStartOwner = null) =>
        CanonicalPlatformEgressCeilingEvaluator.EvaluateWithCeilingAsync(
            intent, firstStartOwner, _canonicalCeiling, platformOptions, policySource, cancellationToken);
    /// <summary>
    /// Reserves, applies, and verifies a policy generation; known provider and authority failures return a not-ready result.
    /// </summary>
    public Task<EnvironmentEgressOperationResult> ApplyAndVerifyAsync(
        CurrentCallerRequest caller,
        ApplyEnvironmentEgressRequest request,
        CancellationToken cancellationToken,
        Func<CancellationToken, Task>? requireCurrent = null) =>
        ApplyAndVerifyCoreAsync(caller, request, cancellationToken, requireCurrent, firstStartOwner: null, isChild: false);

    internal Task<EnvironmentEgressOperationResult> ApplyCoordinatorFirstStartAndVerifyAsync(
        CurrentCallerRequest caller,
        RuntimeOwnerContext expectedOwner,
        ApplyEnvironmentEgressRequest request,
        CancellationToken cancellationToken,
        Func<CancellationToken, Task>? requireCurrent = null) =>
        ApplyAndVerifyCoreAsync(caller, request, cancellationToken, requireCurrent, expectedOwner, isChild: false);

    internal Task<EnvironmentEgressOperationResult> ApplyChildFirstStartAndVerifyAsync(
        CurrentCallerRequest caller,
        RuntimeOwnerContext expectedOwner,
        ApplyEnvironmentEgressRequest request,
        CancellationToken cancellationToken,
        Func<CancellationToken, Task>? requireCurrent = null) =>
        ApplyAndVerifyCoreAsync(caller, request, cancellationToken, requireCurrent, expectedOwner, isChild: true);

    private async Task<EnvironmentEgressOperationResult> ApplyAndVerifyCoreAsync(
        CurrentCallerRequest caller,
        ApplyEnvironmentEgressRequest request,
        CancellationToken cancellationToken,
        Func<CancellationToken, Task>? requireCurrent,
        RuntimeOwnerContext? firstStartOwner,
        bool isChild)
    {
        try
        {
            ValidateRequest(request);
            var trace = TraceOperation("apply", request.PolicyGeneration);
            await lifecycleStore.RequireActiveAsync(request.Fence, cancellationToken).ConfigureAwait(false);
            var selection = firstStartOwner is null
                ? await GetAuthorizedSelectionAsync(
                    caller, request.Fence.Owner, cancellationToken).ConfigureAwait(false)
                : await GetAuthorizedRunEnvironmentSelectionAsync(
                    caller, request.Fence.Owner, cancellationToken).ConfigureAwait(false);
            if (firstStartOwner is not null)
                RequireFirstStartOwnerSelection(firstStartOwner, request.Fence.Owner, selection, isChild);
            var intent = Compile(selection);
            var network = ResolveNetworkProvider(selection, providerOptions, cilium, intent);
            TraceProviderResolution(trace, network.Resolution);
            var effectiveIntent = await EnforceCanonicalCeilingAsync(intent, cancellationToken, firstStartOwner)
                .ConfigureAwait(false);
            var selector = EnvironmentEgressSelector.Create(
                request.Fence.Owner.EnvironmentId,
                selection.TenantId,
                request.Fence.Owner.ProjectId,
                request.Fence.Owner.RunId,
                providerOptions.Namespace);
            var resourceId = $"{selector.Namespace}/{selector.PolicyName}";
            var effectKey = EffectIdempotencyKey(request.IdempotencyKey, EnvironmentNetworkEffectKind.Apply);
            // Only first-start opts in to re-arm a Failed effect; other stores keep the non-reusable result.
            var reservation = firstStartOwner is not null &&
                lifecycleStore is IEnvironmentFirstStartNetworkEffectStore firstStartStore
                ? await firstStartStore.ReserveFirstStartNetworkEffectAsync(
                    request.Fence,
                    resourceId,
                    request.PolicyGeneration,
                    request.ExpectedPreviousPolicyGeneration,
                    EnvironmentNetworkEffectKind.Apply,
                    effectKey,
                    cancellationToken).ConfigureAwait(false)
                : await lifecycleStore.ReserveNetworkEffectAsync(
                    request.Fence,
                    resourceId,
                    request.PolicyGeneration,
                    request.ExpectedPreviousPolicyGeneration,
                    EnvironmentNetworkEffectKind.Apply,
                    effectKey,
                    cancellationToken).ConfigureAwait(false);
            // The first-start owner pins the selection revisions, so a replayed uncertain apply has the same intent.
            // A re-drive repeats every guard below; the adapter accepts only an identical live object.
            var redrive = firstStartOwner is not null && reservation.Replayed &&
                reservation.State is EnvironmentNetworkEffectState.ReconciliationRequired or
                    EnvironmentNetworkEffectState.Reconciled;
            if (!redrive && reservation.State is EnvironmentNetworkEffectState.ReconciliationRequired or
                EnvironmentNetworkEffectState.Reconciled)
                return Failure(
                    "environment_effect_reconciliation_required",
                    "The Environment owner has a prior unresolved network-policy effect; no new policy may be applied.");
            if (reservation.State is EnvironmentNetworkEffectState.Failed or EnvironmentNetworkEffectState.Stale)
                return Failure(
                    "environment_effect_not_reusable",
                    "The Environment owner recorded this network-policy operation as non-reusable.");

            var providerCallStarted = false;
            CiliumPolicyObservation? observed = null;
            try
            {
                await lifecycleStore.RequireActiveAsync(request.Fence, cancellationToken).ConfigureAwait(false);
                await EnsureApplyAuthorizationUnchangedAsync(
                    caller, request.Fence.Owner, selection, firstStartOwner, isChild, cancellationToken)
                    .ConfigureAwait(false);

                if (requireCurrent is not null)
                    await requireCurrent(cancellationToken).ConfigureAwait(false);
                effectiveIntent = await EnforceCanonicalCeilingAsync(intent, cancellationToken, firstStartOwner)
                    .ConfigureAwait(false);
                providerCallStarted = true;
                await cilium.ApplyAsync(
                    selector,
                    effectiveIntent,
                    request.PolicyGeneration,
                    request.ExpectedPreviousPolicyGeneration,
                    cancellationToken).ConfigureAwait(false);
                observed = await cilium.VerifyAsync(
                    selector,
                    effectiveIntent,
                    request.PolicyGeneration,
                    cancellationToken).ConfigureAwait(false);
                TracePolicyObservation(trace, observed);
                try
                {
                    effectiveIntent = await EnforceCanonicalCeilingAsync(intent, cancellationToken, firstStartOwner)
                        .ConfigureAwait(false);
                }
                catch (CanonicalPlatformEgressCeilingException exception)
                {
                    if (!redrive)
                    {
                        await lifecycleStore.CompleteNetworkEffectAsync(
                            reservation.OperationId,
                            request.Fence,
                            effectMayHaveApplied: true,
                            exactGenerationVerified: false,
                            CancellationToken.None).ConfigureAwait(false);
                    }
                    return new(false, false, observed, null, exception.Code, exception.Message);
                }
                if (redrive)
                {
                    if (!observed.ObjectVerified)
                        return new(
                            false,
                            false,
                            observed,
                            null,
                            "policy_generation_unverified",
                            "The exact Cilium policy object was not observed after apply; the environment is not ready.");
                    var reconciled = await lifecycleStore.MarkNetworkEffectReconciledAsync(
                        reservation.OperationId,
                        request.Fence,
                        new EnvironmentNetworkEffectObservation(
                            observed.ObjectVerified,
                            observed.AppliedIntentGeneration,
                            observed.Revoked,
                            observed.IntentHash),
                        cancellationToken).ConfigureAwait(false);
                    if (reconciled.State != EnvironmentNetworkEffectState.Reconciled)
                        return new(
                            false,
                            false,
                            observed,
                            null,
                            "environment_effect_reconciliation_conflict",
                            "The Environment owner did not accept the exact observed provider result.");
                }
                else
                {
                    var completed = await lifecycleStore.CompleteNetworkEffectAsync(
                        reservation.OperationId,
                        request.Fence,
                        effectMayHaveApplied: true,
                        exactGenerationVerified: observed.ObjectVerified,
                        cancellationToken).ConfigureAwait(false);
                    if (!observed.ObjectVerified)
                        return new(
                            false,
                            false,
                            observed,
                            null,
                            "policy_generation_unverified",
                            "The exact Cilium policy object was not observed after apply; the environment is not ready.");
                    if (completed.State != EnvironmentNetworkEffectState.Completed)
                        return new(
                            false,
                            false,
                            observed,
                            null,
                            "environment_fence_changed",
                            "The Environment owner fence changed during policy apply; readiness is withheld pending owner reconciliation.");
                }

                try
                {
                    await lifecycleStore.RequireActiveAsync(request.Fence, cancellationToken).ConfigureAwait(false);
                    await EnsureApplyAuthorizationUnchangedAsync(
                        caller, request.Fence.Owner, selection, firstStartOwner, isChild, cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (ProjectsConfigApiException exception)
                {
                    return new(
                        false,
                        false,
                        observed,
                        null,
                        GetPostcheckFailureCode(exception),
                        exception.Message);
                }
                catch (EnvironmentLifecycleException exception)
                {
                    return new(false, false, observed, null, exception.Code, exception.Message);
                }
                var pin = PinNetworkPolicy(
                    network.Resolver,
                    network.Resolution,
                    selector,
                    effectiveIntent,
                    observed,
                    request.PolicyGeneration);
                if (!pin.IsSuccess)
                    return new(false, false, observed, null, pin.Error!.Code.ToString(), pin.Error.Message);
                return new(true, false, observed, pin.Value, null, null);
            }
            catch (Exception providerException)
            {
                try
                {
                    await lifecycleStore.CompleteNetworkEffectAsync(
                        reservation.OperationId,
                        request.Fence,
                        effectMayHaveApplied: providerCallStarted,
                        exactGenerationVerified: providerCallStarted && observed?.ObjectVerified == true,
                        CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception completionException) when (completionException is not OutOfMemoryException)
                {
                    throw new AggregateException(
                        "The provider operation failed and the Environment owner could not record its outcome.",
                        providerException,
                        completionException);
                }
                throw;
            }
        }
        catch (ProjectsConfigApiException exception)
        {
            return Failure(exception.Code, exception.Message);
        }
        catch (EnvironmentLifecycleException exception)
        {
            return Failure(exception.Code, exception.Message);
        }
        catch (EgressCompilationException exception)
        {
            return Failure(exception.Code, exception.Message);
        }
        catch (CanonicalPlatformEgressCeilingException exception)
        {
            return Failure(exception.Code, exception.Message);
        }
        catch (CiliumPolicyException exception)
        {
            return Failure(exception.Code, exception.Message);
        }
        catch (ArgumentException exception)
        {
            return Failure("invalid_environment_request", exception.Message);
        }
        catch (HttpRequestException)
        {
            return Failure(
                "upstream_unavailable",
                "Projects & Config or Kubernetes is unavailable; the environment remains not ready.");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return Failure(
                "upstream_timeout",
                "Projects & Config or Kubernetes did not complete the operation; the environment remains not ready.");
        }
    }

    private async Task EnsureApplyAuthorizationUnchangedAsync(
        CurrentCallerRequest caller,
        EnvironmentOwnerIdentity owner,
        AuthorizedSelection original,
        RuntimeOwnerContext? firstStartOwner,
        bool isChild,
        CancellationToken cancellationToken)
    {
        if (firstStartOwner is null)
        {
            await EnsureAuthorizationUnchangedAsync(
                caller, owner, original.Authorization, requireRunSelection: true, cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        var current = await GetAuthorizedRunEnvironmentSelectionAsync(
            caller, owner, cancellationToken).ConfigureAwait(false);
        RequireFirstStartOwnerSelection(firstStartOwner, owner, current, isChild);
        if (!SameAuthorizationContext(original.Authorization, current.Authorization))
            throw new ProjectsConfigApiException(
                "authorization_changed",
                "The run-bound Environment authority changed while the first-start policy was applied.");
    }

    /// <summary>Checks that the caller, run selection, and root or child turn match the first-start owner context.</summary>
    private static void RequireFirstStartOwnerSelection(
        RuntimeOwnerContext expectedOwner,
        EnvironmentOwnerIdentity environmentOwner,
        AuthorizedSelection selection,
        bool isChild)
    {
        var run = selection.RunSelection;
        var authorization = selection.Authorization;
        if (expectedOwner.ContractVersion != 1 ||
            (isChild
                ? expectedOwner.AgentId == RuntimeActionContract.CoordinatorRootStepId ||
                  expectedOwner.LogicalTurnOrdinal < 1 || string.IsNullOrWhiteSpace(expectedOwner.WorkflowStepId)
                : expectedOwner.AgentId != RuntimeActionContract.CoordinatorRootStepId ||
                  expectedOwner.LogicalTurnOrdinal != 0) ||
            expectedOwner.ExecutionFence < 1 ||
            RuntimeRunStartKeys.EnvironmentId(expectedOwner) != environmentOwner.EnvironmentId ||
            expectedOwner.TenantId != environmentOwner.TenantId ||
            expectedOwner.ProjectId != environmentOwner.ProjectId ||
            expectedOwner.RunId != environmentOwner.RunId ||
            authorization.TenantId != expectedOwner.TenantId ||
            authorization.Issuer != expectedOwner.ActorIssuer ||
            authorization.ActorId != expectedOwner.ActorId ||
            run.ProjectId != expectedOwner.ProjectId ||
            run.RunId != expectedOwner.RunId ||
            run.ProjectRevision != expectedOwner.ProjectRevision ||
            run.ProjectConfigurationRevision != expectedOwner.ProjectConfigurationRevision ||
            run.PlatformRuntimeRevision != expectedOwner.PlatformRuntimeRevision ||
            run.ContextRevision != expectedOwner.ContextRevision)
            throw new RuntimeAuthorizationException("runtime_start_owner_context_stale");
    }

    /// <summary>Checks whether the exact owner-recorded policy generation and current authorization remain valid.</summary>
    public async Task<EnvironmentEgressOperationResult> VerifyAsync(
        CurrentCallerRequest caller,
        ApplyEnvironmentEgressRequest request,
        CancellationToken cancellationToken)
    {
        try
        {
            ValidateRequest(request);
            var trace = TraceOperation("verify", request.PolicyGeneration);
            await lifecycleStore.RequireActiveAsync(request.Fence, cancellationToken).ConfigureAwait(false);
            var selection = await GetAuthorizedSelectionAsync(
                caller, request.Fence.Owner, cancellationToken).ConfigureAwait(false);
            var intent = Compile(selection);
            var network = ResolveNetworkProvider(selection, providerOptions, cilium, intent);
            TraceProviderResolution(trace, network.Resolution);
            var selector = EnvironmentEgressSelector.Create(
                request.Fence.Owner.EnvironmentId,
                selection.TenantId,
                request.Fence.Owner.ProjectId,
                request.Fence.Owner.RunId,
                providerOptions.Namespace);
            await lifecycleStore.RequireVerifiedNetworkPolicyGenerationAsync(
                request.Fence,
                $"{selector.Namespace}/{selector.PolicyName}",
                request.PolicyGeneration,
                cancellationToken).ConfigureAwait(false);
            await EnforceCanonicalCeilingAsync(intent, cancellationToken).ConfigureAwait(false);
            var observed = await cilium.VerifyAsync(
                selector,
                intent,
                request.PolicyGeneration,
                cancellationToken).ConfigureAwait(false);
            TracePolicyObservation(trace, observed);
            if (!observed.ObjectVerified)
                return new(
                    false,
                    false,
                    observed,
                    null,
                    "policy_generation_unverified",
                    "The exact Cilium policy generation is not present; the environment is not ready.");

            await lifecycleStore.RequireActiveAsync(request.Fence, cancellationToken).ConfigureAwait(false);
            try
            {
                await EnsureAuthorizationUnchangedAsync(
                    caller,
                    request.Fence.Owner,
                    selection.Authorization,
                    requireRunSelection: true,
                    cancellationToken).ConfigureAwait(false);
                await EnforceCanonicalCeilingAsync(intent, cancellationToken).ConfigureAwait(false);
            }
            catch (ProjectsConfigApiException exception)
            {
                return new(
                    false,
                    false,
                    observed,
                    null,
                    GetPostcheckFailureCode(exception),
                    exception.Message);
            }
            catch (CanonicalPlatformEgressCeilingException exception)
            {
                return new(false, false, observed, null, exception.Code, exception.Message);
            }
            var pin = PinNetworkPolicy(
                network.Resolver,
                network.Resolution,
                selector,
                intent,
                observed,
                request.PolicyGeneration);
            if (!pin.IsSuccess)
                return new(false, false, observed, null, pin.Error!.Code.ToString(), pin.Error.Message);
            return new(true, false, observed, pin.Value, null, null);
        }
        catch (ProjectsConfigApiException exception)
        {
            return Failure(exception.Code, exception.Message);
        }
        catch (EnvironmentLifecycleException exception)
        {
            return Failure(exception.Code, exception.Message);
        }
        catch (EgressCompilationException exception)
        {
            return Failure(exception.Code, exception.Message);
        }
        catch (CanonicalPlatformEgressCeilingException exception)
        {
            return Failure(exception.Code, exception.Message);
        }
        catch (CiliumPolicyException exception)
        {
            return Failure(exception.Code, exception.Message);
        }
        catch (ArgumentException exception)
        {
            return Failure("invalid_environment_request", exception.Message);
        }
        catch (HttpRequestException)
        {
            return Failure(
                "upstream_unavailable",
                "Projects & Config or Kubernetes is unavailable; the environment remains not ready.");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return Failure(
                "upstream_timeout",
                "Projects & Config or Kubernetes did not complete the operation; the environment remains not ready.");
        }
    }

    /// <summary>Returns read-only current egress evidence bound to the requested fence and selection revision.</summary>
    public async Task<RuntimeEgressVerificationResponse> VerifyCurrentAsync(
        CurrentCallerRequest caller,
        RuntimeEgressVerificationRequest request,
        CancellationToken cancellationToken)
    {
        try
        {
            request.Validate();
            // Check the complete owner fence before reading authorization or provider state.
            await lifecycleStore.RequireActiveAsync(request.Fence, cancellationToken).ConfigureAwait(false);
            var selection = await GetAuthorizedRunEnvironmentSelectionAsync(
                caller, request.Fence.Owner, cancellationToken).ConfigureAwait(false);
            if (!string.Equals(
                    selection.RunSelection.ContextRevision, request.ContextRevision, StringComparison.Ordinal))
                return VerificationFailure(
                    RuntimeEgressVerificationFailureCodes.SelectionChanged,
                    "The admitted run selection no longer has the requested context revision.");

            var intent = Compile(selection);
            _ = ResolveNetworkProvider(selection, providerOptions, cilium, intent);
            var selector = EnvironmentEgressSelector.Create(
                request.Fence.Owner.EnvironmentId,
                selection.TenantId,
                request.Fence.Owner.ProjectId,
                request.Fence.Owner.RunId,
                providerOptions.Namespace);
            var expectedIntentHash = EgressIntentCompiler.Hash(intent, selector);

            // A readback cannot authorize an unrecorded or incomplete policy generation.
            await lifecycleStore.RequireVerifiedNetworkPolicyGenerationAsync(
                request.Fence,
                $"{selector.Namespace}/{selector.PolicyName}",
                request.PolicyGeneration,
                cancellationToken).ConfigureAwait(false);
            await EnforceCanonicalCeilingAsync(intent, cancellationToken).ConfigureAwait(false);
            var observed = await cilium.VerifyAsync(
                selector, intent, request.PolicyGeneration, cancellationToken).ConfigureAwait(false);
            if (!observed.ObjectVerified ||
                observed.AppliedIntentGeneration != request.PolicyGeneration ||
                !string.Equals(observed.IntentHash, expectedIntentHash, StringComparison.Ordinal))
                return VerificationFailure(
                    RuntimeEgressVerificationFailureCodes.GenerationUnverified,
                    "The requested policy generation is not verified for the compiled egress intent.");

            // Refresh both authority and selection after provider I/O so an intervening change cannot produce a receipt.
            await lifecycleStore.RequireActiveAsync(request.Fence, cancellationToken).ConfigureAwait(false);
            var current = await GetAuthorizedRunEnvironmentSelectionAsync(
                caller, request.Fence.Owner, cancellationToken).ConfigureAwait(false);
            if (!SameAuthorizationContext(selection.Authorization, current.Authorization))
                return VerificationFailure(
                    RuntimeEgressVerificationFailureCodes.AuthorizationChanged,
                    "The caller's effective Environment authorization changed while egress was being verified.");
            if (!string.Equals(
                    current.RunSelection.ContextRevision, request.ContextRevision, StringComparison.Ordinal))
                return VerificationFailure(
                    RuntimeEgressVerificationFailureCodes.SelectionChanged,
                    "The admitted run selection changed while egress was being verified.");
            var currentIntent = Compile(current);
            var currentIntentHash = EgressIntentCompiler.Hash(currentIntent, selector);
            if (!string.Equals(currentIntentHash, observed.IntentHash, StringComparison.Ordinal))
                return VerificationFailure(
                    RuntimeEgressVerificationFailureCodes.SelectionChanged,
                    "The current egress intent differs from the provider observation.");

            // Recheck both owner fences after all upstream reads so a concurrent lifecycle or policy advance is not receipted.
            await EnforceCanonicalCeilingAsync(currentIntent, cancellationToken).ConfigureAwait(false);
            await lifecycleStore.RequireVerifiedNetworkPolicyGenerationAsync(
                request.Fence,
                $"{selector.Namespace}/{selector.PolicyName}",
                request.PolicyGeneration,
                cancellationToken).ConfigureAwait(false);
            await lifecycleStore.RequireActiveAsync(request.Fence, cancellationToken).ConfigureAwait(false);

            return RuntimeEgressVerificationResponse.Success(new RuntimeEgressVerificationReceipt(
                1,
                request.Fence,
                request.PolicyGeneration,
                current.RunSelection.ContextRevision,
                observed.IntentHash!));
        }
        catch (ProjectsConfigApiException exception)
        {
            var code = exception.Code switch
            {
                "upstream_unavailable" or "upstream_timeout" or
                    "projects_config_request_failed" or "projects_config_redirect_rejected" or
                    "invalid_projects_config_response" or "cache_policy_missing" =>
                    RuntimeEgressVerificationFailureCodes.Unavailable,
                "invalid_run_selection" => RuntimeEgressVerificationFailureCodes.SelectionChanged,
                _ => RuntimeEgressVerificationFailureCodes.AuthorizationChanged
            };
            return VerificationFailure(code, exception.Message);
        }
        catch (EnvironmentLifecycleException exception)
        {
            var code = exception.Code switch
            {
                "environment_unknown" => RuntimeEgressVerificationFailureCodes.Missing,
                "environment_fence_stale" or "environment_released" =>
                    RuntimeEgressVerificationFailureCodes.StaleFence,
                "stale_policy_generation" or "policy_generation_unverified" or
                    "environment_policy_generation_untracked" or "environment_effect_reconciliation_required" =>
                    RuntimeEgressVerificationFailureCodes.GenerationUnverified,
                _ => RuntimeEgressVerificationFailureCodes.Unavailable
            };
            return VerificationFailure(code, exception.Message);
        }
        catch (EgressCompilationException exception)
        {
            return VerificationFailure(
                RuntimeEgressVerificationFailureCodes.SelectionChanged, exception.Message);
        }
        catch (CanonicalPlatformEgressCeilingException exception)
        {
            return VerificationFailure(
                exception.SourceUnavailable
                    ? RuntimeEgressVerificationFailureCodes.Unavailable
                    : RuntimeEgressVerificationFailureCodes.SelectionChanged,
                exception.Message);
        }
        catch (CiliumPolicyException exception)
        {
            var code = exception.Code == "policy_generation_unverified"
                ? RuntimeEgressVerificationFailureCodes.GenerationUnverified
                : RuntimeEgressVerificationFailureCodes.Unavailable;
            return VerificationFailure(code, exception.Message);
        }
        catch (HttpRequestException)
        {
            return VerificationFailure(
                RuntimeEgressVerificationFailureCodes.Unavailable,
                "Environment or an authorization dependency is unavailable; egress verification is withheld.");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return VerificationFailure(
                RuntimeEgressVerificationFailureCodes.Unavailable,
                "Environment or an authorization dependency timed out; egress verification is withheld.");
        }
    }

    /// <summary>Reads lifecycle metadata after checking fresh ReadProjects authority before and after the read.</summary>
    public async Task<EnvironmentLifecycleSnapshot?> InspectLifecycleAsync(
        CurrentCallerRequest caller,
        string projectId,
        string runId,
        string environmentId,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(caller);
        var initial = await projects.GetAuthorizationContextAsync(caller, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(initial.TenantId) ||
            initial.ContractVersion != ProjectAuthorizationContextContract.CurrentVersion ||
            initial.MembershipRevision < 1 ||
            (initial.BoundProjectId is not null &&
                !string.Equals(initial.BoundProjectId, projectId, StringComparison.Ordinal)) ||
            (initial.BoundRunId is not null &&
                !string.Equals(initial.BoundRunId, runId, StringComparison.Ordinal)))
            throw new ProjectsConfigApiException(
                "authorization_context_mismatch",
                "The fresh Projects & Config context does not match the requested project/run.");
        RequirePermission(
            initial,
            projectId,
            ProjectAuthorizationPermission.ReadProjects,
            "project_read_not_authorized",
            "The current caller lacks fresh ReadProjects authority for this project.");

        var owner = new EnvironmentOwnerIdentity(initial.TenantId, projectId, runId, environmentId);
        var validated = await ReadCurrentAuthorizationContextAsync(caller, owner, cancellationToken)
            .ConfigureAwait(false);
        if (!SameAuthorizationContext(initial, validated) ||
            !HasPermission(validated, projectId, ProjectAuthorizationPermission.ReadProjects))
            throw new ProjectsConfigApiException(
                "authorization_changed",
                "The current caller's project authority changed during the metadata read.");
        var snapshot = await lifecycleStore.GetAsync(owner, cancellationToken).ConfigureAwait(false);
        var postcheck = await ReadCurrentAuthorizationContextAsync(caller, owner, cancellationToken)
            .ConfigureAwait(false);
        if (!SameAuthorizationContext(validated, postcheck) ||
            !HasPermission(postcheck, projectId, ProjectAuthorizationPermission.ReadProjects))
            throw new ProjectsConfigApiException(
                "authorization_changed",
                "The current caller's project authority changed during the metadata read.");
        return snapshot;
    }

    /// <summary>Writes and verifies a generation-bound deny-all tombstone for the Environment policy.</summary>
    public async Task<EnvironmentEgressOperationResult> RevokeAsync(
        CurrentCallerRequest caller,
        ApplyEnvironmentEgressRequest request,
        CancellationToken cancellationToken)
    {
        try
        {
            ValidateRequest(request);
            var trace = TraceOperation("revoke", request.PolicyGeneration);
            await lifecycleStore.RequireActiveAsync(request.Fence, cancellationToken).ConfigureAwait(false);
            var authorization = await GetAuthorizedProjectContextAsync(
                caller, request.Fence.Owner, cancellationToken).ConfigureAwait(false);
            var selector = EnvironmentEgressSelector.Create(
                request.Fence.Owner.EnvironmentId,
                request.Fence.Owner.TenantId,
                request.Fence.Owner.ProjectId,
                request.Fence.Owner.RunId,
                providerOptions.Namespace);
            var reservation = await lifecycleStore.ReserveNetworkEffectAsync(
                request.Fence,
                $"{selector.Namespace}/{selector.PolicyName}",
                request.PolicyGeneration,
                request.ExpectedPreviousPolicyGeneration,
                EnvironmentNetworkEffectKind.Revoke,
                EffectIdempotencyKey(request.IdempotencyKey, EnvironmentNetworkEffectKind.Revoke),
                cancellationToken).ConfigureAwait(false);
            if (reservation.State is EnvironmentNetworkEffectState.ReconciliationRequired or
                EnvironmentNetworkEffectState.Reconciled)
                return Failure(
                    "environment_effect_reconciliation_required",
                    "The Environment owner has a prior unresolved network-policy effect; no revoke may be started.");
            if (reservation.State is EnvironmentNetworkEffectState.Failed or EnvironmentNetworkEffectState.Stale)
                return Failure(
                    "environment_effect_not_reusable",
                    "The Environment owner recorded this network-policy operation as non-reusable.");

            var providerCallStarted = false;
            CiliumPolicyObservation? observed = null;
            try
            {
                await lifecycleStore.RequireActiveAsync(request.Fence, cancellationToken).ConfigureAwait(false);
                await EnsureAuthorizationUnchangedAsync(
                    caller,
                    request.Fence.Owner,
                    authorization,
                    requireRunSelection: false,
                    cancellationToken).ConfigureAwait(false);

                TraceProvider(
                    trace,
                    NetworkPolicyLayer.L3L4,
                    CiliumEgressPolicyAdapter.ProviderId,
                    providerOptions.AdapterVersion);
                providerCallStarted = true;
                observed = await cilium.RevokeAsync(
                    selector,
                    request.PolicyGeneration,
                    request.ExpectedPreviousPolicyGeneration,
                    cancellationToken).ConfigureAwait(false);
                TracePolicyObservation(trace, observed);
                var verified = observed.Exists && observed.ObjectVerified && observed.Revoked;
                var completed = await lifecycleStore.CompleteNetworkEffectAsync(
                    reservation.OperationId,
                    request.Fence,
                    effectMayHaveApplied: true,
                    exactGenerationVerified: verified,
                    cancellationToken).ConfigureAwait(false);
                if (!verified)
                    return new(
                        false,
                        observed.Revoked && observed.ObjectVerified,
                        observed,
                        null,
                        "policy_revoke_unverified",
                        "The generation-bound deny-all Cilium tombstone was not observed after revoke.");
                if (completed.State != EnvironmentNetworkEffectState.Completed)
                    return new(
                        false,
                        true,
                        observed,
                        null,
                        "environment_fence_changed",
                        "The Environment owner fence changed during revoke; the observed tombstone is retained and owner reconciliation is required.");

                try
                {
                    await lifecycleStore.RequireActiveAsync(request.Fence, cancellationToken).ConfigureAwait(false);
                    await EnsureAuthorizationUnchangedAsync(
                        caller,
                        request.Fence.Owner,
                        authorization,
                        requireRunSelection: false,
                        cancellationToken).ConfigureAwait(false);
                }
                catch (ProjectsConfigApiException exception)
                {
                    return new(
                        false,
                        true,
                        observed,
                        null,
                        GetPostcheckFailureCode(exception),
                        exception.Message);
                }
                catch (EnvironmentLifecycleException exception)
                {
                    return new(false, true, observed, null, exception.Code, exception.Message);
                }
                return new(false, true, observed, null, null, null);
            }
            catch (Exception providerException)
            {
                try
                {
                    await lifecycleStore.CompleteNetworkEffectAsync(
                        reservation.OperationId,
                        request.Fence,
                        effectMayHaveApplied: providerCallStarted,
                        exactGenerationVerified: providerCallStarted &&
                            observed is { ObjectVerified: true, Revoked: true },
                        CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception completionException) when (completionException is not OutOfMemoryException)
                {
                    throw new AggregateException(
                        "The provider operation failed and the Environment owner could not record its outcome.",
                        providerException,
                        completionException);
                }
                throw;
            }
        }
        catch (ProjectsConfigApiException exception)
        {
            return Failure(exception.Code, exception.Message);
        }
        catch (EnvironmentLifecycleException exception)
        {
            return Failure(exception.Code, exception.Message);
        }
        catch (EgressCompilationException exception)
        {
            return Failure(exception.Code, exception.Message);
        }
        catch (CiliumPolicyException exception)
        {
            return Failure(exception.Code, exception.Message);
        }
        catch (ArgumentException exception)
        {
            return Failure("invalid_environment_request", exception.Message);
        }
        catch (HttpRequestException)
        {
            return Failure(
                "upstream_unavailable",
                "Projects & Config or Kubernetes is unavailable; revoke state is unknown.");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return Failure(
                "upstream_timeout",
                "Projects & Config or Kubernetes did not complete revoke; revoke state is unknown.");
        }
    }

    /// <summary>Reconciles only an unresolved effect already recorded for this active Environment owner.</summary>
    public async Task<EnvironmentEgressOperationResult> ReconcileAsync(
        CurrentCallerRequest caller,
        ReconcileEnvironmentEgressRequest request,
        CancellationToken cancellationToken)
    {
        try
        {
            ArgumentNullException.ThrowIfNull(request);
            ArgumentNullException.ThrowIfNull(request.Fence);
            if (request.OperationId == Guid.Empty)
                throw new ArgumentException("A provider operation ID is required.", nameof(request));
            var trace = TraceOperation("reconcile");
            await lifecycleStore.RequireActiveAsync(request.Fence, cancellationToken).ConfigureAwait(false);
            var authorization = await GetAuthorizedProjectContextAsync(
                caller, request.Fence.Owner, cancellationToken).ConfigureAwait(false);
            var reservation = await lifecycleStore.GetNetworkEffectAsync(
                request.OperationId,
                request.Fence,
                cancellationToken).ConfigureAwait(false);
            TraceRequestedGeneration(trace, reservation.PolicyGeneration);
            if (reservation.State is not (EnvironmentNetworkEffectState.ReconciliationRequired or
                EnvironmentNetworkEffectState.Reconciled))
                return Failure(
                    "environment_effect_not_reconcilable",
                    "Only an owner-recorded unresolved provider effect can be reconciled.");

            if (reservation.Kind == EnvironmentNetworkEffectKind.Revoke)
            {
                var revokeSelector = EnvironmentEgressSelector.Create(
                    request.Fence.Owner.EnvironmentId,
                    request.Fence.Owner.TenantId,
                    request.Fence.Owner.ProjectId,
                    request.Fence.Owner.RunId,
                    providerOptions.Namespace);
                var expectedRevokeResourceId = $"{revokeSelector.Namespace}/{revokeSelector.PolicyName}";
                if (!string.Equals(reservation.ResourceId, expectedRevokeResourceId, StringComparison.Ordinal))
                    return Failure(
                        "environment_effect_owner_mismatch",
                        "The unresolved operation is not bound to this exact Environment policy resource.");

                TraceProvider(
                    trace,
                    NetworkPolicyLayer.L3L4,
                    CiliumEgressPolicyAdapter.ProviderId,
                    providerOptions.AdapterVersion);
                var observedRevocation = await cilium.VerifyRevocationAsync(
                    revokeSelector,
                    reservation.PolicyGeneration,
                    cancellationToken).ConfigureAwait(false);
                TracePolicyObservation(trace, observedRevocation);
                if (!observedRevocation.Exists ||
                    !observedRevocation.ObjectVerified ||
                    !observedRevocation.Revoked)
                    return new(
                        false,
                        false,
                        observedRevocation,
                        null,
                        "environment_effect_observation_mismatch",
                        "The current provider object does not exactly match the owner-recorded operation; reconciliation is withheld.");

                try
                {
                    await lifecycleStore.RequireActiveAsync(request.Fence, cancellationToken).ConfigureAwait(false);
                    await EnsureAuthorizationUnchangedAsync(
                        caller,
                        request.Fence.Owner,
                        authorization,
                        requireRunSelection: false,
                        cancellationToken).ConfigureAwait(false);
                }
                catch (ProjectsConfigApiException exception)
                {
                    return new(
                        false,
                        observedRevocation.Revoked,
                        observedRevocation,
                        null,
                        GetPostcheckFailureCode(exception),
                        exception.Message);
                }
                catch (EnvironmentLifecycleException exception)
                {
                    return new(
                        false,
                        observedRevocation.Revoked,
                        observedRevocation,
                        null,
                        exception.Code,
                        exception.Message);
                }

                var reconciledRevoke = await lifecycleStore.MarkNetworkEffectReconciledAsync(
                    reservation.OperationId,
                    request.Fence,
                    new EnvironmentNetworkEffectObservation(
                        observedRevocation.ObjectVerified,
                        observedRevocation.AppliedIntentGeneration,
                        observedRevocation.Revoked,
                        observedRevocation.IntentHash),
                    cancellationToken).ConfigureAwait(false);
                if (reconciledRevoke.State != EnvironmentNetworkEffectState.Reconciled)
                    return new(
                        false,
                        observedRevocation.Revoked,
                        observedRevocation,
                        null,
                        "environment_effect_reconciliation_conflict",
                        "The Environment owner did not accept the exact observed provider result.");
                return new(false, true, observedRevocation, null, null, null);
            }

            var selection = await GetAuthorizedSelectionWithContextAsync(
                caller, request.Fence.Owner, authorization, cancellationToken).ConfigureAwait(false);

            var intent = Compile(selection);
            var network = ResolveNetworkProvider(selection, providerOptions, cilium, intent);
            TraceProviderResolution(trace, network.Resolution);
            var selector = EnvironmentEgressSelector.Create(
                request.Fence.Owner.EnvironmentId,
                selection.TenantId,
                request.Fence.Owner.ProjectId,
                request.Fence.Owner.RunId,
                providerOptions.Namespace);
            var expectedResourceId = $"{selector.Namespace}/{selector.PolicyName}";
            if (!string.Equals(reservation.ResourceId, expectedResourceId, StringComparison.Ordinal))
                return Failure(
                    "environment_effect_owner_mismatch",
                    "The unresolved operation is not bound to this exact Environment policy resource.");

            await EnforceCanonicalCeilingAsync(intent, cancellationToken).ConfigureAwait(false);
            var observed = await cilium.VerifyAsync(
                selector,
                intent,
                reservation.PolicyGeneration,
                cancellationToken).ConfigureAwait(false);
            TracePolicyObservation(trace, observed);
            if (!observed.ObjectVerified)
                return new(
                    false,
                    false,
                    observed,
                    null,
                    "environment_effect_observation_mismatch",
                    "The current provider object does not exactly match the owner-recorded operation; reconciliation is withheld.");

            try
            {
                await lifecycleStore.RequireActiveAsync(request.Fence, cancellationToken).ConfigureAwait(false);
                await EnsureAuthorizationUnchangedAsync(
                    caller,
                    request.Fence.Owner,
                    selection.Authorization,
                    requireRunSelection: true,
                    cancellationToken).ConfigureAwait(false);
                await EnforceCanonicalCeilingAsync(intent, cancellationToken).ConfigureAwait(false);
            }
            catch (ProjectsConfigApiException exception)
            {
                return new(
                    false,
                    observed.Revoked,
                    observed,
                    null,
                    GetPostcheckFailureCode(exception),
                    exception.Message);
            }
            catch (EnvironmentLifecycleException exception)
            {
                return new(false, observed.Revoked, observed, null, exception.Code, exception.Message);
            }
            catch (CanonicalPlatformEgressCeilingException exception)
            {
                return new(false, observed.Revoked, observed, null, exception.Code, exception.Message);
            }

            var reconciled = await lifecycleStore.MarkNetworkEffectReconciledAsync(
                reservation.OperationId,
                request.Fence,
                new EnvironmentNetworkEffectObservation(
                    observed.ObjectVerified,
                    observed.AppliedIntentGeneration,
                    observed.Revoked,
                    observed.IntentHash),
                cancellationToken).ConfigureAwait(false);
            if (reconciled.State != EnvironmentNetworkEffectState.Reconciled)
                return new(
                    false,
                    observed.Revoked,
                    observed,
                    null,
                    "environment_effect_reconciliation_conflict",
                    "The Environment owner did not accept the exact observed provider result.");

            var pin = PinNetworkPolicy(
                network.Resolver,
                network.Resolution,
                selector,
                intent,
                observed,
                reservation.PolicyGeneration);
            if (!pin.IsSuccess)
                return new(false, false, observed, null, pin.Error!.Code.ToString(), pin.Error.Message);
            return new(true, false, observed, pin.Value, null, null);
        }
        catch (ProjectsConfigApiException exception)
        {
            return Failure(exception.Code, exception.Message);
        }
        catch (EnvironmentLifecycleException exception)
        {
            return Failure(exception.Code, exception.Message);
        }
        catch (EgressCompilationException exception)
        {
            return Failure(exception.Code, exception.Message);
        }
        catch (CanonicalPlatformEgressCeilingException exception)
        {
            return Failure(exception.Code, exception.Message);
        }
        catch (CiliumPolicyException exception)
        {
            return Failure(exception.Code, exception.Message);
        }
        catch (ArgumentException exception)
        {
            return Failure("invalid_environment_request", exception.Message);
        }
        catch (HttpRequestException)
        {
            return Failure(
                "upstream_unavailable",
                "Projects & Config or Kubernetes is unavailable; the environment remains not ready.");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return Failure(
                "upstream_timeout",
                "Projects & Config or Kubernetes did not complete reconciliation; the environment remains not ready.");
        }
    }

    /// <summary>Reads current project authority and the immutable run selection, then confirms both still match.</summary>
    private async Task<AuthorizedSelection> GetAuthorizedSelectionAsync(
        CurrentCallerRequest caller,
        EnvironmentOwnerIdentity owner,
        CancellationToken cancellationToken)
    {
        var authorization = await GetAuthorizedProjectContextAsync(
            caller, owner, cancellationToken).ConfigureAwait(false);
        return await GetAuthorizedSelectionWithContextAsync(
            caller, owner, authorization, cancellationToken).ConfigureAwait(false);
    }

    private async Task<AuthorizedSelection> GetAuthorizedSelectionWithContextAsync(
        CurrentCallerRequest caller,
        EnvironmentOwnerIdentity owner,
        ProjectAuthorizationContextResponse authorization,
        CancellationToken cancellationToken)
    {
        RequirePermission(
            authorization,
            owner.ProjectId,
            ProjectAuthorizationPermission.ReadRunSelection,
            "run_selection_not_authorized",
            "The current caller lacks the separately granted permission to read the admitted project/run selection.");

        var selection = await projects.GetRunSelectionAsync(
            caller, owner.ProjectId, owner.RunId, cancellationToken).ConfigureAwait(false);
        if (!string.Equals(selection.ProjectId, owner.ProjectId, StringComparison.Ordinal) ||
            !string.Equals(selection.RunId, owner.RunId, StringComparison.Ordinal) ||
            selection.ProjectRevision < 1 ||
            selection.ProjectConfigurationRevision < 1 ||
            selection.PlatformRuntimeRevision < 1 ||
            string.IsNullOrWhiteSpace(selection.ContextRevision) ||
            selection.ProjectConfiguration?.RunWorkspaceReclaimPolicy is { } reclaimPolicy &&
            !Enum.IsDefined(reclaimPolicy))
            throw new ProjectsConfigApiException(
                "invalid_run_selection",
                "Projects & Config returned an incomplete or mismatched immutable run selection.");
        await EnsureAuthorizationUnchangedAsync(
            caller,
            owner,
            authorization,
            requireRunSelection: true,
            cancellationToken).ConfigureAwait(false);
        return new AuthorizedSelection(authorization, selection);
    }

    /// <summary>Exposes a checked authorization context and run selection to Environment lifecycle coordinators.</summary>
    internal Task<AuthorizedSelection> GetAuthorizedRunSelectionAsync(
        CurrentCallerRequest caller,
        EnvironmentOwnerIdentity owner,
        CancellationToken cancellationToken) =>
        GetAuthorizedSelectionAsync(caller, owner, cancellationToken);

    /// <summary>Checks the run-bound read grant before and after reading the accepted selection.</summary>
    internal async Task<AuthorizedSelection> GetAuthorizedRunEnvironmentSelectionAsync(
        CurrentCallerRequest caller,
        EnvironmentOwnerIdentity owner,
        CancellationToken cancellationToken)
    {
        var authorization = await GetAuthorizedRunEnvironmentPlacementReadContextAsync(
            caller, owner.ProjectId, owner.RunId, cancellationToken).ConfigureAwait(false);
        if (!string.Equals(authorization.TenantId, owner.TenantId, StringComparison.Ordinal))
            throw new ProjectsConfigApiException(
                "authorization_context_mismatch",
                "The run-bound ReadRunSelection authority belongs to a different tenant.");
        var selection = await projects.GetRunSelectionAsync(
            caller, owner.ProjectId, owner.RunId, cancellationToken).ConfigureAwait(false);
        ValidateAuthorizedRunSelection(selection, owner);
        var current = await GetAuthorizedRunEnvironmentPlacementReadContextAsync(
            caller, owner.ProjectId, owner.RunId, cancellationToken).ConfigureAwait(false);
        if (!SameAuthorizationContext(authorization, current))
            throw new ProjectsConfigApiException(
                "authorization_changed",
                "The run-bound ReadRunSelection authority changed while the accepted selection was read.");
        return new AuthorizedSelection(current, selection);
    }

    internal async Task<ProjectAuthorizationContextResponse> GetAuthorizedRunCancellationContextAsync(
        CurrentCallerRequest caller,
        EnvironmentOwnerIdentity owner,
        CancellationToken cancellationToken)
    {
        var authorization = await ReadCurrentAuthorizationContextAsync(
            caller, owner, cancellationToken).ConfigureAwait(false);
        if (authorization.BoundProjectId is not null ||
            authorization.BoundRunId is not null ||
            !HasRunCancellationPermission(authorization, owner))
            throw new ProjectsConfigApiException(
                "run_cancel_permission_denied",
                "A fresh unbound cancelRun authority is required for first-start cleanup.");

        var current = await ReadCurrentAuthorizationContextAsync(
            caller, owner, cancellationToken).ConfigureAwait(false);
        if (!SameAuthorizationContext(authorization, current) ||
            current.BoundProjectId is not null ||
            current.BoundRunId is not null ||
            !HasRunCancellationPermission(current, owner))
            throw new ProjectsConfigApiException(
                "authorization_changed",
                "The caller's cancelRun authority changed during first-start cleanup.");
        return current;
    }

    private static void ValidateAuthorizedRunSelection(
        EffectiveNetworkPolicySelection selection,
        EnvironmentOwnerIdentity owner)
    {
        if (!string.Equals(selection.ProjectId, owner.ProjectId, StringComparison.Ordinal) ||
            !string.Equals(selection.RunId, owner.RunId, StringComparison.Ordinal) ||
            selection.ProjectRevision < 1 ||
            selection.ProjectConfigurationRevision < 1 ||
            selection.PlatformRuntimeRevision < 1 ||
            string.IsNullOrWhiteSpace(selection.ContextRevision) ||
            selection.ProjectConfiguration?.RunWorkspaceReclaimPolicy is { } reclaimPolicy &&
            !Enum.IsDefined(reclaimPolicy))
            throw new ProjectsConfigApiException(
                "invalid_run_selection",
                "Projects & Config returned an incomplete or mismatched immutable run selection.");
    }

    internal async Task<(EnvironmentOwnerIdentity Owner, ProjectAuthorizationContextResponse Authorization)>
        GetAuthorizedRunEnvironmentControlAsync(
            CurrentCallerRequest caller,
            string projectId,
            string runId,
            string environmentId,
            CancellationToken cancellationToken)
    {
        var authorization = await GetAuthorizedRunEnvironmentControlContextAsync(
            caller, projectId, runId, cancellationToken).ConfigureAwait(false);
        return (
            new EnvironmentOwnerIdentity(authorization.TenantId, projectId, runId, environmentId),
            authorization);
    }

    /// <summary>Returns fresh authority for a run-bound Environment control operation after requiring WriteProjects.</summary>
    internal async Task<ProjectAuthorizationContextResponse> GetAuthorizedRunEnvironmentControlContextAsync(
        CurrentCallerRequest caller,
        string projectId,
        string runId,
        CancellationToken cancellationToken)
    {
        var authorization = await ReadCurrentAuthorizationContextAsync(
            caller, projectId, runId, tenantId: null, cancellationToken).ConfigureAwait(false);
        RequirePermission(
            authorization,
            projectId,
            ProjectAuthorizationPermission.WriteProjects,
            "project_write_not_authorized",
            "The current caller lacks fresh WriteProjects authority for this target project.");
        return authorization;
    }

    /// <summary>Rechecks that project-control authority is unchanged before an operation is accepted.</summary>
    internal Task EnsureRunEnvironmentControlAuthorizationUnchangedAsync(
        CurrentCallerRequest caller,
        EnvironmentOwnerIdentity owner,
        ProjectAuthorizationContextResponse authorization,
        CancellationToken cancellationToken) =>
        EnsureAuthorizationUnchangedAsync(
            caller, owner, authorization, requireRunSelection: false, cancellationToken);

    internal async Task<(EnvironmentOwnerIdentity Owner, ProjectAuthorizationContextResponse Authorization)>
        GetAuthorizedRunEnvironmentPlacementReadAsync(
            CurrentCallerRequest caller,
            string projectId,
            string runId,
            string environmentId,
            CancellationToken cancellationToken)
    {
        var authorization = await GetAuthorizedRunEnvironmentPlacementReadContextAsync(
            caller, projectId, runId, cancellationToken).ConfigureAwait(false);
        return (
            new EnvironmentOwnerIdentity(authorization.TenantId, projectId, runId, environmentId),
            authorization);
    }

    internal async Task<ProjectAuthorizationContextResponse> GetAuthorizedRunEnvironmentPlacementReadContextAsync(
        CurrentCallerRequest caller,
        string projectId,
        string runId,
        CancellationToken cancellationToken)
    {
        var authorization = await ReadCurrentAuthorizationContextAsync(
            caller, projectId, runId, tenantId: null, cancellationToken).ConfigureAwait(false);
        if (!HasRunBoundPlacementReadAuthority(authorization, projectId, runId))
            throw new ProjectsConfigApiException(
                "run_selection_not_authorized",
                "The current caller must have ReadRunSelection authority bound to this exact project and run.");
        return authorization;
    }

    /// <summary>Requires the caller's run-bound placement-read grant to remain unchanged after resolving placement.</summary>
    internal async Task EnsureRunEnvironmentPlacementReadAuthorizationUnchangedAsync(
        CurrentCallerRequest caller,
        EnvironmentOwnerIdentity owner,
        ProjectAuthorizationContextResponse authorization,
        CancellationToken cancellationToken)
    {
        var current = await ReadCurrentAuthorizationContextAsync(
            caller, owner, cancellationToken).ConfigureAwait(false);
        if (!SameAuthorizationContext(authorization, current) ||
            !HasRunBoundPlacementReadAuthority(current, owner.ProjectId, owner.RunId))
            throw new ProjectsConfigApiException(
                "authorization_changed",
                "The current caller's run-bound read authority changed during placement resolution.");
    }

    /// <summary>Verifies Cilium policy state for Sandbox readiness while respecting an existing owner-lock scope.</summary>
    internal async Task<CiliumPolicyObservation> VerifyNetworkForSandboxAsync(
        CurrentCallerRequest caller,
        EnvironmentGenerationFence fence,
        AuthorizedSelection selection,
        long policyGeneration,
        CancellationToken cancellationToken,
        bool runBoundRead = false,
        bool ownerLockAlreadyHeld = false,
        RuntimeOwnerContext? firstStartOwner = null,
        bool isChild = false,
        IReadOnlyDictionary<string, string>? sandboxPodLabels = null)
    {
        ArgumentNullException.ThrowIfNull(caller);
        ArgumentNullException.ThrowIfNull(fence);
        ArgumentNullException.ThrowIfNull(selection);
        if (policyGeneration < 1 ||
            selection.Authorization.TenantId != fence.Owner.TenantId ||
            selection.ProjectId != fence.Owner.ProjectId ||
            selection.RunId != fence.Owner.RunId)
            throw new ArgumentException("Sandbox Network verification scope is invalid.");

        await lifecycleStore.RequireActiveAsync(fence, cancellationToken).ConfigureAwait(false);
        if (firstStartOwner is not null)
            RequireFirstStartOwnerSelection(firstStartOwner, fence.Owner, selection, isChild);
        CompiledEgressIntent intent;
        try
        {
            intent = Compile(selection);
        }
        catch (EgressCompilationException exception)
        {
            throw new CiliumPolicyException(exception.Code, exception.Message);
        }
        _ = ResolveNetworkProvider(selection, providerOptions, cilium, intent);
        var selector = EnvironmentEgressSelector.Create(
            fence.Owner.EnvironmentId,
            selection.TenantId,
            fence.Owner.ProjectId,
            fence.Owner.RunId,
            providerOptions.Namespace);
        // Runtime reads already retain this owner's lease lock; taking it again would deadlock.
        if (ownerLockAlreadyHeld)
            await lifecycleStore.ReadVerifiedNetworkPolicyGenerationAsync(
                fence, $"{selector.Namespace}/{selector.PolicyName}", policyGeneration,
                cancellationToken).ConfigureAwait(false);
        else
            await lifecycleStore.RequireVerifiedNetworkPolicyGenerationAsync(
                fence, $"{selector.Namespace}/{selector.PolicyName}", policyGeneration,
                cancellationToken).ConfigureAwait(false);
        CompiledEgressIntent effectiveIntent;
        SystemOnlyPolicyCeiling? systemCeiling;
        try
        {
            (effectiveIntent, systemCeiling) = await EnforceCanonicalCeilingWithSystemCeilingAsync(
                intent, cancellationToken, firstStartOwner).ConfigureAwait(false);
        }
        catch (CanonicalPlatformEgressCeilingException exception)
        {
            throw new CiliumPolicyException(exception.Code, exception.Message);
        }
        var observation = await cilium.VerifyAsync(
            selector, effectiveIntent, policyGeneration, cancellationToken).ConfigureAwait(false);
        if (!observation.ObjectVerified)
            throw new CiliumPolicyException(
                "policy_generation_unverified",
                "The exact Cilium policy generation is not present; Sandbox readiness is withheld.");
        if (_canonicalCeiling.Enabled)
        {
            var policies = await ReadApplicablePolicyInventoryAsync(
                selector.Namespace, cancellationToken).ConfigureAwait(false);
            var ownPolicyRecord = policies.FirstOrDefault(policy =>
                string.Equals(policy.Kind, "CiliumNetworkPolicy", StringComparison.Ordinal) &&
                string.Equals(policy.Namespace, selector.Namespace, StringComparison.Ordinal) &&
                string.Equals(policy.Name, selector.PolicyName, StringComparison.Ordinal));
            var inventoryObservation = cilium.VerifyInventoryRecord(
                ownPolicyRecord, selector, effectiveIntent, policyGeneration);
            if (!inventoryObservation.ObjectVerified)
                throw new CiliumPolicyException(
                    "policy_generation_unverified",
                    "The exact Cilium policy generation in the inventory no longer matches the expected intent; Sandbox readiness is withheld.");
            var resolvedPodLabels = sandboxPodLabels ?? AgentSandboxProvider.BuildSandboxBasePodLabels(
                fence.Owner,
                fence.LifecycleGeneration,
                selector.MatchLabels,
                includeAgentHostLabels: true);
            try
            {
                SystemOnlyPolicySetEvaluator.VerifySandboxApplicablePolicies(
                    policies,
                    selector.Namespace,
                    selector.PolicyName,
                    resolvedPodLabels,
                    systemCeiling!);
            }
            catch (PlatformPolicyProofException exception)
            {
                throw new CiliumPolicyException(
                    exception.Code == "policy_inventory_unavailable"
                        ? "policy_inventory_unavailable"
                        : "unexpected_overlapping_egress_policy",
                    exception.Message);
            }
        }
        await lifecycleStore.RequireActiveAsync(fence, cancellationToken).ConfigureAwait(false);
        if (runBoundRead)
            await EnsureRunEnvironmentPlacementReadAuthorizationUnchangedAsync(
                caller, fence.Owner, selection.Authorization, cancellationToken).ConfigureAwait(false);
        else
            await EnsureAuthorizationUnchangedAsync(
                caller, fence.Owner, selection.Authorization, requireRunSelection: true,
                cancellationToken).ConfigureAwait(false);
        CompiledEgressIntent postReadbackIntent;
        try
        {
            postReadbackIntent = await EnforceCanonicalCeilingAsync(
                intent, cancellationToken, firstStartOwner).ConfigureAwait(false);
        }
        catch (CanonicalPlatformEgressCeilingException exception)
        {
            throw new CiliumPolicyException(exception.Code, exception.Message);
        }
        if (!string.Equals(
                EgressIntentCompiler.Hash(postReadbackIntent, selector),
                observation.IntentHash,
                StringComparison.Ordinal))
            throw new CiliumPolicyException(
                "policy_generation_unverified",
                "The exact Cilium policy generation no longer matches the current egress intent; Sandbox readiness is withheld.");
        return observation;
    }

    internal async Task VerifyBuildTestCanonicalAsync(
        string @namespace,
        string expectedPolicyName,
        IReadOnlyDictionary<string, string> buildTestPodLabels,
        Action<CiliumNetworkPolicyDocument> validateOwnPolicy,
        CancellationToken cancellationToken)
    {
        if (!_canonicalCeiling.Enabled)
            return;

        try
        {
            await CanonicalPlatformEgressCeilingEvaluator.VerifyPinnedApprovalAsync(
                _canonicalCeiling, platformOptions, policySource, cancellationToken).ConfigureAwait(false);
        }
        catch (CanonicalPlatformEgressCeilingException exception)
        {
            throw new CiliumPolicyException(exception.Code, exception.Message);
        }

        var policies = await ReadApplicablePolicyInventoryAsync(@namespace, cancellationToken).ConfigureAwait(false);
        var ownRecord = policies.FirstOrDefault(policy =>
            string.Equals(policy.Kind, "CiliumNetworkPolicy", StringComparison.Ordinal) &&
            string.Equals(policy.Namespace, @namespace, StringComparison.Ordinal) &&
            string.Equals(policy.Name, expectedPolicyName, StringComparison.Ordinal));
        if (ownRecord is null)
            throw new CiliumPolicyException(
                "policy_generation_unverified",
                $"The exact BuildTest deny-all Cilium policy '{expectedPolicyName}' is missing from the inventory.");
        CiliumNetworkPolicyDocument? ownDoc;
        try
        {
            ownDoc = ownRecord.Content.Deserialize<CiliumNetworkPolicyDocument>(
                KubernetesCiliumPolicyResourceStore.WireJsonOptions);
        }
        catch (JsonException)
        {
            throw new CiliumPolicyException(
                "policy_generation_unverified",
                $"The BuildTest deny-all Cilium policy '{expectedPolicyName}' in the inventory is malformed.");
        }
        if (ownDoc is null)
            throw new CiliumPolicyException(
                "policy_generation_unverified",
                $"The BuildTest deny-all Cilium policy '{expectedPolicyName}' in the inventory is empty.");
        validateOwnPolicy(ownDoc);

        try
        {
            SystemOnlyPolicySetEvaluator.VerifyBuildTestApplicablePolicies(
                policies,
                @namespace,
                expectedPolicyName,
                buildTestPodLabels);
        }
        catch (PlatformPolicyProofException exception)
        {
            throw new CiliumPolicyException(
                exception.Code == "policy_inventory_unavailable"
                    ? "policy_inventory_unavailable"
                    : "unexpected_overlapping_egress_policy",
                exception.Message);
        }

        try
        {
            await CanonicalPlatformEgressCeilingEvaluator.VerifyPinnedApprovalAsync(
                _canonicalCeiling, platformOptions, policySource, cancellationToken).ConfigureAwait(false);
        }
        catch (CanonicalPlatformEgressCeilingException exception)
        {
            throw new CiliumPolicyException(exception.Code, exception.Message);
        }
    }

    private async Task<ImmutableArray<KubernetesPlatformPolicyRecord>> ReadApplicablePolicyInventoryAsync(
        string @namespace,
        CancellationToken cancellationToken)
    {
        if (inventorySource is null)
            throw new CiliumPolicyException(
                "policy_inventory_unavailable",
                "The complete Kubernetes policy inventory reader is not configured.");
        try
        {
            return await inventorySource.ListAllPoliciesAsync(@namespace, cancellationToken).ConfigureAwait(false);
        }
        catch (PlatformPolicyProofException exception)
        {
            throw new CiliumPolicyException("policy_inventory_unavailable", exception.Message);
        }
        catch (HttpRequestException exception)
        {
            throw new CiliumPolicyException(
                "policy_inventory_unavailable",
                $"Kubernetes policy inventory access failed: {exception.Message}");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new CiliumPolicyException(
                "policy_inventory_unavailable",
                "Kubernetes policy inventory read timed out.");
        }
    }

    private async Task<ProjectAuthorizationContextResponse> GetAuthorizedProjectContextAsync(
        CurrentCallerRequest caller,
        EnvironmentOwnerIdentity owner,
        CancellationToken cancellationToken)
    {
        var authorization = await ReadCurrentAuthorizationContextAsync(
            caller, owner, cancellationToken).ConfigureAwait(false);
        RequirePermission(
            authorization,
            owner.ProjectId,
            ProjectAuthorizationPermission.WriteProjects,
            "project_write_not_authorized",
            "The current caller lacks fresh WriteProjects authority for this target project.");
        return authorization;
    }

    /// <summary>Re-reads current write authority and optional run-selection permission and rejects any change.</summary>
    internal async Task EnsureAuthorizationUnchangedAsync(
        CurrentCallerRequest caller,
        EnvironmentOwnerIdentity owner,
        ProjectAuthorizationContextResponse original,
        bool requireRunSelection,
        CancellationToken cancellationToken)
    {
        var current = await ReadCurrentAuthorizationContextAsync(
            caller, owner, cancellationToken).ConfigureAwait(false);
        if (!SameAuthorizationContext(original, current) ||
            !HasPermission(
                current,
                owner.ProjectId,
                ProjectAuthorizationPermission.WriteProjects) ||
            (requireRunSelection &&
                !HasPermission(
                    current,
                    owner.ProjectId,
                    ProjectAuthorizationPermission.ReadRunSelection)))
            throw new ProjectsConfigApiException(
                "authorization_changed",
                "The current caller's project authority changed during the operation; the result is not accepted.");
    }

    private async Task<ProjectAuthorizationContextResponse> ReadCurrentAuthorizationContextAsync(
        CurrentCallerRequest caller,
        EnvironmentOwnerIdentity owner,
        CancellationToken cancellationToken) =>
        await ReadCurrentAuthorizationContextAsync(
            caller,
            owner.ProjectId,
            owner.RunId,
            owner.TenantId,
            cancellationToken).ConfigureAwait(false);

    private async Task<ProjectAuthorizationContextResponse> ReadCurrentAuthorizationContextAsync(
        CurrentCallerRequest caller,
        string projectId,
        string runId,
        string? tenantId,
        CancellationToken cancellationToken)
    {
        var authorization = await projects.GetAuthorizationContextAsync(caller, cancellationToken)
            .ConfigureAwait(false);
        var boundProjectMatches = authorization.BoundProjectId is null ||
            string.Equals(authorization.BoundProjectId, projectId, StringComparison.Ordinal);
        var boundRunMatches = authorization.BoundRunId is null ||
            string.Equals(authorization.BoundRunId, runId, StringComparison.Ordinal);
        var bindingIsConsistent = authorization.BoundRunId is null ||
            string.Equals(authorization.BoundProjectId, projectId, StringComparison.Ordinal);
        if (authorization.ContractVersion != ProjectAuthorizationContextContract.CurrentVersion ||
            string.IsNullOrWhiteSpace(authorization.Issuer) ||
            string.IsNullOrWhiteSpace(authorization.ActorId) ||
            string.IsNullOrWhiteSpace(authorization.TenantId) ||
            (tenantId is not null &&
                !string.Equals(authorization.TenantId, tenantId, StringComparison.Ordinal)) ||
            authorization.MembershipRevision < 1 ||
            authorization.EffectiveAuthority.IsDefault ||
            authorization.EffectiveAuthority.Any(resource =>
                resource is null ||
                !Enum.IsDefined(resource.ResourceType) ||
                string.IsNullOrWhiteSpace(resource.ResourceId) ||
                resource.Permissions.IsDefault ||
                resource.Permissions.Any(grant =>
                    grant is null ||
                    !Enum.IsDefined(grant.Permission) ||
                    grant.RoleRevision < 1)) ||
            !boundProjectMatches ||
            !boundRunMatches ||
            !bindingIsConsistent ||
            (caller.TenantSelector is not null &&
                !string.Equals(caller.TenantSelector, authorization.TenantId, StringComparison.Ordinal)))
            throw new ProjectsConfigApiException(
                "authorization_context_mismatch",
                "The fresh Projects & Config context does not match the current tenant/project/run owner.");
        return authorization;
    }

    private static void RequirePermission(
        ProjectAuthorizationContextResponse authorization,
        string projectId,
        ProjectAuthorizationPermission permission,
        string failureCode,
        string failureMessage)
    {
        if (!HasPermission(authorization, projectId, permission))
            throw new ProjectsConfigApiException(failureCode, failureMessage);
    }

    private static bool HasPermission(
        ProjectAuthorizationContextResponse authorization,
        string projectId,
        ProjectAuthorizationPermission permission) =>
        authorization.EffectiveAuthority.Any(resource =>
            resource.ResourceType == ProjectAuthorityResourceType.Project &&
            string.Equals(resource.ResourceId, projectId, StringComparison.Ordinal) &&
            resource.Permissions.Any(grant =>
                grant.Permission == permission && grant.RoleRevision > 0));

    private static bool HasRunCancellationPermission(
        ProjectAuthorizationContextResponse authorization,
        EnvironmentOwnerIdentity owner) =>
        authorization.EffectiveAuthority.Any(resource =>
            (resource.ResourceType == ProjectAuthorityResourceType.Project &&
             string.Equals(resource.ResourceId, owner.ProjectId, StringComparison.Ordinal) ||
             resource.ResourceType == ProjectAuthorityResourceType.Tenant &&
             string.Equals(resource.ResourceId, owner.TenantId, StringComparison.Ordinal)) &&
            resource.Permissions.Any(grant =>
                grant.Permission == ProjectAuthorizationPermission.CancelRun &&
                grant.RoleRevision > 0));

    private static bool HasRunBoundPlacementReadAuthority(
        ProjectAuthorizationContextResponse authorization,
        string projectId,
        string runId) =>
        string.Equals(authorization.BoundProjectId, projectId, StringComparison.Ordinal) &&
        string.Equals(authorization.BoundRunId, runId, StringComparison.Ordinal) &&
        HasPermission(
            authorization,
            projectId,
            ProjectAuthorizationPermission.ReadRunSelection);

    private static string GetPostcheckFailureCode(ProjectsConfigApiException exception) =>
        exception.Code is "authorization_context_mismatch" or
            "authorization_context_denied" or
            "project_write_not_authorized" or
            "run_selection_not_authorized"
            ? "authorization_changed"
            : exception.Code;

    /// <summary>Compares caller identity, tenant, revision, project/run binding, and effective permissions.</summary>
    internal static bool SameAuthorizationContext(
        ProjectAuthorizationContextResponse left,
        ProjectAuthorizationContextResponse right)
    {
        if (left.ContractVersion != right.ContractVersion ||
            !string.Equals(left.Issuer, right.Issuer, StringComparison.Ordinal) ||
            !string.Equals(left.ActorId, right.ActorId, StringComparison.Ordinal) ||
            !string.Equals(left.TenantId, right.TenantId, StringComparison.Ordinal) ||
            left.MembershipRevision != right.MembershipRevision ||
            !string.Equals(left.BoundProjectId, right.BoundProjectId, StringComparison.Ordinal) ||
            !string.Equals(left.BoundRunId, right.BoundRunId, StringComparison.Ordinal) ||
            left.EffectiveAuthority.Length != right.EffectiveAuthority.Length)
            return false;

        var leftAuthority = left.EffectiveAuthority
            .OrderBy(resource => resource.ResourceType)
            .ThenBy(resource => resource.ResourceId, StringComparer.Ordinal)
            .ToArray();
        var rightAuthority = right.EffectiveAuthority
            .OrderBy(resource => resource.ResourceType)
            .ThenBy(resource => resource.ResourceId, StringComparer.Ordinal)
            .ToArray();
        for (var index = 0; index < leftAuthority.Length; index++)
        {
            var leftResource = leftAuthority[index];
            var rightResource = rightAuthority[index];
            if (leftResource.ResourceType != rightResource.ResourceType ||
                !string.Equals(leftResource.ResourceId, rightResource.ResourceId, StringComparison.Ordinal) ||
                leftResource.Permissions.Length != rightResource.Permissions.Length)
                return false;

            var leftPermissions = leftResource.Permissions
                .OrderBy(grant => grant.Permission)
                .ThenBy(grant => grant.RoleRevision)
                .ToArray();
            var rightPermissions = rightResource.Permissions
                .OrderBy(grant => grant.Permission)
                .ThenBy(grant => grant.RoleRevision)
                .ToArray();
            if (!leftPermissions.SequenceEqual(rightPermissions))
                return false;
        }

        return true;
    }

    /// <summary>Compiles an accepted selection and preserves the compiler's failure code for API handling.</summary>
    private static CompiledEgressIntent Compile(AuthorizedSelection selection)
    {
        var result = EgressIntentCompiler.Compile(selection.RunSelection);
        if (!result.IsSuccess)
            throw new EgressCompilationException(result.Failure!.Code, result.Failure.Message);
        return result.Intent!;
    }

    /// <summary>
    /// Resolves the selected L3/L4 candidate, checks its options, and rejects unsupported layers or capabilities.
    /// </summary>
    private static (ProviderResolver Resolver, NetworkPolicyResolution Resolution) ResolveNetworkProvider(
        AuthorizedSelection selection,
        CiliumEgressProviderOptions options,
        CiliumEgressPolicyAdapter cilium,
        CompiledEgressIntent intent)
    {
        var providerSelections = selection.RunSelection.Providers
            .Where(provider => provider.Seam == ProviderSeam.NetworkPolicy)
            .ToArray();
        if (providerSelections.Length != 1 ||
            providerSelections[0].Cardinality != ProviderCardinality.Layered ||
            providerSelections[0].Candidates.IsDefaultOrEmpty)
            throw new CiliumPolicyException(
                "network_provider_unavailable",
                "The admitted run selection has no layered Network Policy provider.");

        var candidates = providerSelections[0].Candidates;
        if (candidates.Any(candidate => candidate.Layer == NetworkPolicyLayer.L7))
            throw new CiliumPolicyException(
                "l7_provider_unavailable",
                "The selected Layer 7 provider is not available in this Cilium-only adapter slice.");
        var l3 = candidates.Where(candidate => candidate.Layer == NetworkPolicyLayer.L3L4).ToArray();
        if (l3.Length != 1)
            throw new CiliumPolicyException(
                "invalid_network_provider_selection",
                "The admitted run selection must contain exactly one L3/L4 Network Policy provider.");
        _ = cilium.ValidateOptions(l3[0]);
        var requiredCapabilities = CiliumEgressPolicyAdapter.GetVerifiedCapabilities(intent);
        var advertisedCapabilities = l3[0].AdvertisedCapabilities.ToImmutableHashSet(StringComparer.Ordinal);
        if (!requiredCapabilities.IsSubsetOf(advertisedCapabilities))
            throw new CiliumPolicyException(
                "network_provider_capability_unavailable",
                "The selected Cilium provider does not advertise every capability required by the compiled egress intent.");

        var registrations = candidates.Select(candidate =>
        {
            if (candidate.Layer is null || candidate.Seam != ProviderSeam.NetworkPolicy ||
                !Version.TryParse(candidate.AdapterVersion, out var version))
                throw new CiliumPolicyException(
                    "invalid_network_provider_selection",
                    "The admitted Network Policy candidate is missing its layer or valid adapter version.");
            var descriptor = new ProviderDescriptor(
                candidate.Seam,
                candidate.ProviderId,
                version,
                candidate.OptionsSchemaVersion,
                candidate.Hosting,
                candidate.AdvertisedCapabilities.ToImmutableHashSet(StringComparer.Ordinal));
            return new ProviderRegistration(
                descriptor,
                true,
                candidate.OptionsRevision,
                candidate.OptionsSchemaVersion);
        }).ToArray();
        var layerSelections = candidates.Select(candidate =>
            new ProviderLayerSelection(candidate.Layer!.Value, candidate.ProviderId)).ToArray();
        var catalogResult = ProviderCatalog.Create(
            registrations,
            [],
            [],
            layerSelections: layerSelections);
        if (!catalogResult.IsSuccess)
            throw new CiliumPolicyException(
                "invalid_network_provider_catalog",
                $"The selected Network Policy catalog is invalid: {catalogResult.Error!.Code}.");

        var resolver = new ProviderResolver(catalogResult.Value!);
        var l3Candidate = l3[0];
        if (!Version.TryParse(l3Candidate.AdapterVersion, out var requiredVersion))
            throw new CiliumPolicyException(
                "invalid_network_provider_selection",
                "The admitted L3/L4 adapter version is invalid.");
        var resolution = resolver.ResolveNetworkPolicy(new NetworkPolicyResolutionRequest(
            requiredVersion,
            l3Candidate.OptionsSchemaVersion,
            l3Candidate.RequiredCapabilities.ToImmutableHashSet(StringComparer.Ordinal),
            ImmutableHashSet<string>.Empty.WithComparer(StringComparer.Ordinal)));
        if (!resolution.IsSuccess)
            throw new CiliumPolicyException(
                "network_provider_resolution_failed",
                $"The admitted Network Policy provider failed capability resolution: {resolution.Error!.Code}.");
        return (resolver, resolution.Value!);
    }

    /// <summary>Returns a provider binding only for an observed object verified against the exact policy generation.</summary>
    private static ProviderResult<PinnedNetworkPolicyBinding> PinNetworkPolicy(
        ProviderResolver resolver,
        NetworkPolicyResolution resolution,
        EnvironmentEgressSelector selector,
        CompiledEgressIntent intent,
        CiliumPolicyObservation observed,
        long generation)
    {
        if (!observed.ObjectVerified || observed.ResourceGeneration is not > 0)
            return ProviderResult<PinnedNetworkPolicyBinding>.Failure(
                ProviderErrorCode.InvalidNegotiation,
                "A verified Kubernetes resource generation is required before network-policy pinning.");
        var candidate = resolution.Layers.Single(layer => layer.Layer == NetworkPolicyLayer.L3L4).Candidate;
        var resourceId = $"{selector.Namespace}/{selector.PolicyName}";
        var capabilities = CiliumEgressPolicyAdapter.GetVerifiedCapabilities(intent);
        return resolver.PinNetworkPolicy(
            intent.RunId,
            resolution,
            [
                new ProviderPinInput(
                    resourceId,
                    new ResourceNegotiation(
                        new ProviderResourceRef(
                            ProviderSeam.NetworkPolicy,
                            candidate.ProviderId,
                            resourceId,
                            observed.ResourceGeneration.Value),
                        capabilities))
            ],
            generation,
            observed.AppliedIntentGeneration ?? 0);
    }

    /// <summary>Builds a not-ready result with a stable failure code and explanation.</summary>
    private static EnvironmentEgressOperationResult Failure(string code, string message) =>
        new(false, false, null, null, code, message);

    /// <summary>Creates a sanitized failure response for a read-only egress verification.</summary>
    private static RuntimeEgressVerificationResponse VerificationFailure(string code, string message) =>
        RuntimeEgressVerificationResponse.Failure(code, message);

    /// <summary>Starts a trace span for an egress operation and records the requested generation when available.</summary>
    private static Activity? TraceOperation(string operation, long? requestedGeneration = null)
    {
        var activity = Activity.Current;
        activity?.SetTag("agentweaver.network_policy.operation", operation);
        if (requestedGeneration is { } generation)
            TraceRequestedGeneration(activity, generation);
        return activity;
    }

    private static void TraceRequestedGeneration(Activity? activity, long generation) =>
        activity?.SetTag("agentweaver.network_policy.requested_intent_generation", generation);

    private static void TraceProviderResolution(
        Activity? activity,
        NetworkPolicyResolution resolution)
    {
        for (var index = 0; index < resolution.Layers.Length; index++)
        {
            var layer = resolution.Layers[index];
            TraceProvider(
                activity,
                layer.Layer,
                layer.Candidate.ProviderId,
                layer.Candidate.AdapterVersion);
        }
    }

    private static void TraceProvider(
        Activity? activity,
        NetworkPolicyLayer layer,
        string providerId,
        Version adapterVersion)
    {
        if (activity is null)
            return;
        var prefix = $"agentweaver.network_policy.layer.{layer}";
        activity.SetTag($"{prefix}.name", layer.ToString());
        activity.SetTag($"{prefix}.provider_id", providerId);
        activity.SetTag($"{prefix}.adapter_version", adapterVersion.ToString());
    }

    private static void TracePolicyObservation(Activity? activity, CiliumPolicyObservation observation)
    {
        activity?.SetTag("agentweaver.network_policy.object_verified", observation.ObjectVerified);
        activity?.SetTag("agentweaver.network_policy.revoked", observation.Revoked);
        if (observation.AppliedIntentGeneration is { } intentGeneration)
            activity?.SetTag("agentweaver.network_policy.applied_intent_generation", intentGeneration);
        if (observation.ResourceGeneration is { } resourceGeneration)
            activity?.SetTag("agentweaver.network_policy.resource_generation", resourceGeneration);
    }

    /// <summary>Checks that an apply request has a valid owner fence and strictly increasing policy generation.</summary>
    private static void ValidateRequest(ApplyEnvironmentEgressRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Fence);
        ArgumentNullException.ThrowIfNull(request.Fence.Owner);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.IdempotencyKey, nameof(request.IdempotencyKey));
        if (request.IdempotencyKey.Length > 128 || request.IdempotencyKey.Any(char.IsControl))
            throw new ArgumentException(
                "Network-policy idempotency keys must be bounded and contain no control characters.",
                nameof(request.IdempotencyKey));
    }

    /// <summary>Separates idempotency keys by effect kind so apply and revoke cannot alias one another.</summary>
    private static string EffectIdempotencyKey(
        string requestIdempotencyKey,
        EnvironmentNetworkEffectKind kind) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            $"{kind}\0{requestIdempotencyKey}"))).ToLowerInvariant();

    /// <summary>Pairs the accepted authorization context with the exact authorized run selection.</summary>
    internal sealed record AuthorizedSelection(
        ProjectAuthorizationContextResponse Authorization,
        EffectiveNetworkPolicySelection RunSelection)
    {
        public string TenantId => Authorization.TenantId;
        public string ProjectId => RunSelection.ProjectId;
        public string RunId => RunSelection.RunId;
    }

    /// <summary>Carries a stable egress compilation code through orchestration to the API result.</summary>
    private sealed class EgressCompilationException(string code, string message) : Exception(message)
    {
        public string Code { get; } = code;
    }
}
