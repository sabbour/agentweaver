using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Agentweaver.Abstractions;
using Agentweaver.Identity;
using Agentweaver.Policy.Acs;
using Microsoft.AspNetCore.Http.Features;

namespace Agentweaver.Environment;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record PlatformPolicyProofTriggerRequest
{
    public required Guid PreparationId { get; init; }
    public required string PolicyId { get; init; }
    [JsonRequired]
    public required long NextRevision { get; init; }
    public required NativeAcsArtifact Artifact { get; init; }
    public required string IdempotencyKey { get; init; }
}

public sealed record PlatformPolicyProofTriggerResponse(
    long RegistryRevision,
    Guid FreezeId,
    string TargetId,
    Guid ReceiptId,
    long SourceEpoch,
    bool Replayed);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record PlatformPolicyReconcileTriggerRequest
{
    public required string PolicyId { get; init; }
    [JsonRequired]
    public required long Revision { get; init; }
    public required string ContentSha256 { get; init; }
    public NativeAcsArtifact? Artifact { get; init; }
    public string? AdmissionCheckpoint { get; init; }
}

public sealed record PlatformPolicyReconcileTriggerResponse(
    string Outcome,
    string? Code,
    long? Generation,
    string? IntentHash,
    string? SourceHash,
    bool DriftCorrected);

public interface IPlatformPolicyProofOrchestrator
{
    Task<PlatformPolicyProofTriggerResponse> ProvePreparationAsync(
        PlatformPolicyProofTriggerRequest request,
        CancellationToken cancellationToken);

    Task<PlatformPolicyReconcileTriggerResponse> ReconcileCommittedAsync(
        PlatformPolicyReconcileTriggerRequest request,
        CancellationToken cancellationToken);
}

internal sealed class PlatformPolicySourceAdapter(
    IPlatformPolicySourceReader sourceClient,
    CiliumPlatformEgressOptions options) : IPlatformEgressPolicySource
{
    public async Task<PlatformEgressPolicySnapshot?> GetAdmittedAsync(CancellationToken cancellationToken)
    {
        var read = await sourceClient.ReadAsync(cancellationToken).ConfigureAwait(false);
        if (!read.IsSuccess || read.Observation is null)
            return null;

        var obs = read.Observation;
        var checkpoint = $"projects-config:platform:default:{obs.PolicyId}:r{obs.Revision.ToString(CultureInfo.InvariantCulture)}";
        var compilation = PlatformPolicyCompilationHelper.CompileWithDeployHosts(
            obs.Artifact,
            obs.SourceId,
            obs.SourceRevision,
            checkpoint,
            options.ValidatedDeployTimeModelHosts());
        return compilation.IsSuccess ? compilation.Snapshot : null;
    }
}

internal static class PlatformPolicyCompilationHelper
{
    internal static PlatformEgressCandidateCompilationResult CompileCandidate(
        NativeAcsArtifact artifact,
        string sourceId,
        string sourceRevision) =>
        NativeAcsComposableDomainsProfile.IsCandidate(artifact)
            ? PlatformEgressAcsCompiler.CompileComposedCandidate(artifact, sourceId, sourceRevision)
            : PlatformEgressAcsCompiler.CompileCandidate(artifact, sourceId, sourceRevision);

    internal static PlatformEgressCandidateCompilationResult CompileSystemOnlyCandidate(
        NativeAcsArtifact artifact,
        string sourceId,
        string sourceRevision) =>
        NativeAcsComposableDomainsProfile.IsCandidate(artifact)
            ? PlatformEgressAcsCompiler.CompileComposedSystemOnlyCandidate(artifact, sourceId, sourceRevision)
            : PlatformEgressAcsCompiler.CompileSystemOnlyCandidate(artifact, sourceId, sourceRevision);

    internal static PlatformEgressCompilationResult CompileWithDeployHosts(
        NativeAcsArtifact artifact,
        string sourceId,
        string sourceRevision,
        string admissionCheckpoint,
        ImmutableArray<PlatformEgressDestination> deployTimeModelHosts) =>
        NativeAcsComposableDomainsProfile.IsCandidate(artifact)
            ? PlatformEgressAcsCompiler.CompileComposed(
                artifact, sourceId, sourceRevision, admissionCheckpoint, deployTimeModelHosts)
            : PlatformEgressAcsCompiler.Compile(
                artifact, sourceId, sourceRevision, admissionCheckpoint, deployTimeModelHosts);
}

internal sealed class PlatformPolicyProofOrchestrator(
    CiliumPlatformEgressOptions ciliumOptions,
    IConfiguration configuration,
    PlatformPolicyProofStore? proofStore = null,
    PlatformPolicyProofCoordinator? coordinator = null,
    IPlatformPolicyReaderPeer? readerPeer = null,
    IPlatformPolicyWriterPeer? writerPeer = null,
    CiliumPlatformEgressProvider? egressProvider = null,
    IPlatformPolicySourceReader? sourceClient = null,
    KubernetesSelfSubjectReviewClient? workerIdentityCheck = null) : IPlatformPolicyProofOrchestrator
{
    public async Task<PlatformPolicyProofTriggerResponse> ProvePreparationAsync(
        PlatformPolicyProofTriggerRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.PreparationId == Guid.Empty ||
            request.NextRevision <= 0 ||
            string.IsNullOrWhiteSpace(request.PolicyId) ||
            string.IsNullOrWhiteSpace(request.IdempotencyKey) ||
            request.Artifact is null)
        {
            throw new PlatformPolicyProofException(
                "policy_source_invalid", "The Platform Policy proof request is incomplete.");
        }

        string computedHash;
        try
        {
            computedHash = NativeAcsArtifactHash.Compute(request.Artifact);
        }
        catch (ArgumentException)
        {
            throw new PlatformPolicyProofException(
                "policy_source_invalid", "The Platform Policy artifact failed its integrity check.");
        }

        if (!string.Equals(computedHash, request.Artifact.ContentSha256, StringComparison.Ordinal))
        {
            throw new PlatformPolicyProofException(
                "policy_source_invalid", "The Platform Policy artifact hash does not match its content.");
        }

        if (CanonicalPlatformEgressCeilingOptions.Read(configuration).Enabled)
        {
            throw new PlatformPolicyProofException(
                "canonical_shared_reconcile_disabled",
                "Shared platform policy proof and additive reconciliation writes are disabled in closed canonical mode.");
        }

        var sourceId = $"projects-config:platform:default:{request.PolicyId}";
        var sourceRevision = request.NextRevision.ToString(CultureInfo.InvariantCulture);
        var systemOnly = PlatformPolicyCompilationHelper.CompileSystemOnlyCandidate(
            request.Artifact, sourceId, sourceRevision);
        if (!systemOnly.IsSuccess || systemOnly.Candidate is not { } candidate)
        {
            throw new PlatformPolicyProofException(
                "policy_semantics_unsupported",
                $"The Platform Policy artifact cannot be compiled ({systemOnly.Failure?.Code ?? "invalid"}).");
        }

        if (proofStore is null || coordinator is null || readerPeer is null ||
            writerPeer is null || egressProvider is null || sourceClient is null ||
            workerIdentityCheck is null)
        {
            throw new PlatformPolicyProofException(
                "policy_fence_unavailable",
                "The Platform Policy Worker proof dependencies are not configured.");
        }

        await workerIdentityCheck.EnsureVerifiedAsync(cancellationToken).ConfigureAwait(false);

        var sourceRead = await sourceClient.ReadAsync(cancellationToken).ConfigureAwait(false);
        if (sourceRead.IsSuccess && sourceRead.Observation is { } currentObs)
        {
            if (!string.Equals(currentObs.PolicyId, request.PolicyId, StringComparison.Ordinal) ||
                request.NextRevision != checked(currentObs.Revision + 1L))
            {
                throw new PlatformPolicyProofException(
                    "policy_fence_conflict",
                    "The Platform Policy proof request does not match the next revision of the committed head.");
            }
        }
        else if (string.Equals(sourceRead.FailureCode, "native_acs_policy_not_found", StringComparison.Ordinal))
        {
            if (request.NextRevision != 1L)
            {
                throw new PlatformPolicyProofException(
                    "policy_fence_conflict",
                    "The first Platform Policy revision must be 1 when no committed head exists.");
            }
        }
        else
        {
            throw new PlatformPolicyProofException(
                "policy_source_unavailable",
                $"The authoritative Platform Policy source is unavailable ({sourceRead.FailureCode ?? "unavailable"}).");
        }

        var enrolled = await proofStore.ReadEnrolledTargetAsync(cancellationToken).ConfigureAwait(false)
            ?? throw new PlatformPolicyProofException(
                "policy_fence_unavailable", "No enrolled Platform Policy target is registered.");

        var attestation = ReadAttestation(configuration);
        var existingFreeze = await proofStore.ReadFreezeForPreparationAsync(
            request.PreparationId, cancellationToken).ConfigureAwait(false);

        PlatformPolicyFreezeState freeze;
        if (existingFreeze is not null)
        {
            if (existingFreeze.State != "Active" ||
                existingFreeze.RegistryRevision != enrolled.RegistryRevision ||
                existingFreeze.PolicyId != request.PolicyId ||
                existingFreeze.NextRevision != request.NextRevision ||
                existingFreeze.ArtifactHash != request.Artifact.ContentSha256 ||
                existingFreeze.Claims.Length != 1 ||
                existingFreeze.Claims[0].TargetId != enrolled.TargetId ||
                existingFreeze.Claims[0].Reservation.IdempotencyKey != request.IdempotencyKey)
            {
                throw new PlatformPolicyProofException(
                    "policy_fence_conflict", "The preparation freeze does not match the current enrolled target or request.");
            }
            freeze = existingFreeze;
        }
        else
        {
            var ceiling = SystemOnlyPolicyCeiling.Create(candidate.SystemDestinations);
            var capture = new KubernetesPlatformPolicyCapture(
                enrolled.Namespace,
                enrolled.NamespaceUid,
                enrolled.SealEpoch,
                enrolled.GuardDigest,
                enrolled.ProfileDigest,
                SystemOnlyPolicySetEvaluation.Version,
                SystemOnlyPolicyCeiling.Version,
                ceiling.Hash());

            var evidence = await readerPeer.ReadEvidenceAsync(
                new PlatformPolicyReadEvidenceRequest(
                    enrolled.PhysicalTarget,
                    capture,
                    CiliumPlatformEgressProvider.PolicyName),
                cancellationToken).ConfigureAwait(false);

            var namedDoc = JsonSerializer.Deserialize<CiliumNetworkPolicyDocument>(
                evidence.NamedPolicy.Content,
                KubernetesCiliumPolicyResourceStore.WireJsonOptions)
                ?? throw new PlatformPolicyProofException(
                    "policy_readback_mismatch", "The current CiliumNetworkPolicy document could not be parsed.");

            var observedGeneration = CiliumPlatformEgressProvider.ReadGeneration(namedDoc)
                ?? throw new PlatformPolicyProofException(
                    "policy_readback_mismatch",
                    "The current CiliumNetworkPolicy egress generation annotation is invalid.");
            var observedSourceEpoch = CiliumPlatformEgressProvider.ReadSourceEpoch(namedDoc)
                ?? throw new PlatformPolicyProofException(
                    "policy_readback_mismatch",
                    "The current CiliumNetworkPolicy egress source epoch annotation is invalid.");
            var nextGeneration = checked(observedGeneration + 1L);
            var barrierPolicy = PlatformEgressPolicy.Create(
                nextGeneration,
                PlatformEgressMode.Allowlist,
                candidate.SystemDestinations,
                request.Artifact.ContentSha256);

            freeze = await proofStore.FreezeEnrolledTargetAsync(
                new PlatformPolicyEnrolledFreezeRequest(
                    Guid.NewGuid(),
                    request.PreparationId,
                    enrolled.RegistryRevision,
                    request.PolicyId,
                    request.NextRevision,
                    request.Artifact.ContentSha256,
                    evidence.NamedPolicy.Uid,
                    evidence.NamedPolicy.ResourceVersion,
                    observedGeneration,
                    observedSourceEpoch,
                    request.IdempotencyKey,
                    barrierPolicy,
                    attestation),
                cancellationToken).ConfigureAwait(false);
        }

        if (freeze.Claims.Length != 1)
        {
            throw new PlatformPolicyProofException(
                "policy_fence_conflict", "The frozen enrolled target claim count is invalid.");
        }

        var claim = freeze.Claims[0];
        var preparation = new PlatformPolicyProofPreparation(
            request.PreparationId.ToString("D"),
            freeze.RegistryRevision,
            request.PolicyId,
            request.NextRevision,
            request.Artifact.ContentSha256,
            candidate.CompilerVersion,
            candidate.SystemDestinations);

        var frozenTarget = new PlatformPolicyProofFrozenTarget(
            claim.HoldId ?? Guid.NewGuid(),
            claim.TargetId,
            claim.PhysicalTarget,
            enrolled.Namespace,
            claim.NamespaceUid,
            claim.SealEpoch,
            claim.GuardDigest,
            claim.ProfileDigest);

        var receipt = await coordinator.ProveAsync(
            preparation,
            frozenTarget,
            claim.Reservation,
            cancellationToken).ConfigureAwait(false);

        return new PlatformPolicyProofTriggerResponse(
            freeze.RegistryRevision,
            freeze.FreezeId,
            claim.TargetId,
            receipt.ReceiptId,
            receipt.SourceEpoch,
            receipt.Replayed);
    }

    public async Task<PlatformPolicyReconcileTriggerResponse> ReconcileCommittedAsync(
        PlatformPolicyReconcileTriggerRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.PolicyId) ||
            request.Revision <= 0 ||
            string.IsNullOrWhiteSpace(request.ContentSha256))
        {
            throw new PlatformPolicyProofException(
                "policy_source_invalid", "The Platform Policy reconcile request is incomplete.");
        }

        if (CanonicalPlatformEgressCeilingOptions.Read(configuration).Enabled)
        {
            throw new PlatformPolicyProofException(
                "canonical_shared_reconcile_disabled",
                "Shared platform policy proof and additive reconciliation writes are disabled in closed canonical mode.");
        }

        if (sourceClient is null)
        {
            throw new PlatformPolicyProofException(
                "policy_source_unavailable", "The authoritative Platform Policy source client is not configured.");
        }

        var sourceRead = await sourceClient.ReadAsync(cancellationToken).ConfigureAwait(false);
        if (!sourceRead.IsSuccess || sourceRead.Observation is not { } observation)
        {
            throw new PlatformPolicyProofException(
                "policy_source_unavailable",
                $"The authoritative Platform Policy source is unavailable ({sourceRead.FailureCode ?? "unavailable"}).");
        }

        if (!string.Equals(observation.PolicyId, request.PolicyId, StringComparison.Ordinal) ||
            observation.Revision != request.Revision ||
            !string.Equals(observation.ContentSha256, request.ContentSha256, StringComparison.Ordinal))
        {
            throw new PlatformPolicyProofException(
                "policy_fence_conflict",
                "The committed Platform Policy head does not match the reconcile request.");
        }

        if (proofStore is null || readerPeer is null || writerPeer is null || egressProvider is null)
        {
            throw new PlatformPolicyProofException(
                "policy_fence_unavailable", "The Platform Policy writer or proof store is not configured.");
        }

        var enrolled = await proofStore.ReadEnrolledTargetAsync(cancellationToken).ConfigureAwait(false)
            ?? throw new PlatformPolicyProofException(
                "policy_fence_unavailable", "No enrolled Platform Policy target is registered.");

        var checkpoint = string.IsNullOrWhiteSpace(request.AdmissionCheckpoint)
            ? $"projects-config:platform:default:{observation.PolicyId}:r{observation.Revision.ToString(CultureInfo.InvariantCulture)}"
            : request.AdmissionCheckpoint;

        var compilation = PlatformPolicyCompilationHelper.CompileWithDeployHosts(
            observation.Artifact,
            observation.SourceId,
            observation.SourceRevision,
            checkpoint,
            ciliumOptions.ValidatedDeployTimeModelHosts());
        if (!compilation.IsSuccess || compilation.Snapshot is not { } snapshot || snapshot.Validate() is not null)
        {
            return new PlatformPolicyReconcileTriggerResponse(
                nameof(PlatformEgressReconcileOutcome.Failed),
                compilation.Failure?.Code ?? "policy_source_invalid",
                null,
                null,
                null,
                false);
        }

        if (!PlatformEgressCapabilities.CanApply(egressProvider.Descriptor.AdvertisedCapabilities, snapshot.Mode))
        {
            return new PlatformPolicyReconcileTriggerResponse(
                nameof(PlatformEgressReconcileOutcome.Failed),
                "capability_unavailable",
                null,
                null,
                null,
                false);
        }

        var intentHash = PlatformEgressPolicy.ComputeIntentHash(snapshot.Mode, snapshot.Destinations);
        var namedBefore = await readerPeer.ReadNamedRawAsync(
            new PlatformPolicyReadNamedRequest(
                enrolled.Namespace,
                enrolled.NamespaceUid,
                CiliumPlatformEgressProvider.PolicyName),
            cancellationToken).ConfigureAwait(false);
        if (namedBefore.NamedPolicy is null)
        {
            return new PlatformPolicyReconcileTriggerResponse(
                nameof(PlatformEgressReconcileOutcome.Failed),
                "policy_object_missing",
                null,
                null,
                null,
                false);
        }

        var beforeDoc = JsonSerializer.Deserialize<CiliumNetworkPolicyDocument>(
            namedBefore.NamedPolicy.Content,
            KubernetesCiliumPolicyResourceStore.WireJsonOptions);
        if (beforeDoc is null)
        {
            return new PlatformPolicyReconcileTriggerResponse(
                nameof(PlatformEgressReconcileOutcome.Failed),
                "policy_readback_mismatch",
                null,
                null,
                null,
                false);
        }

        var currentStatus = egressProvider.ObserveDocument(beforeDoc);
        if (currentStatus.Matches(intentHash, snapshot.SourceHash))
        {
            return new PlatformPolicyReconcileTriggerResponse(
                nameof(PlatformEgressReconcileOutcome.Converged),
                null,
                currentStatus.Generation,
                currentStatus.IntentHash,
                currentStatus.SourceHash,
                false);
        }

        if (CiliumPlatformEgressProvider.ReadGeneration(beforeDoc) is not { } observedGeneration ||
            CiliumPlatformEgressProvider.ReadSourceEpoch(beforeDoc) is not { } observedSourceEpoch)
        {
            return new PlatformPolicyReconcileTriggerResponse(
                nameof(PlatformEgressReconcileOutcome.Failed),
                "policy_readback_mismatch",
                null,
                null,
                null,
                false);
        }
        var sourceEpoch = observedSourceEpoch > 0 ? observedSourceEpoch : 1L;
        var drift = observedGeneration > 0 &&
            string.Equals(currentStatus.SourceHash, snapshot.SourceHash, StringComparison.Ordinal);
        var desiredPolicy = PlatformEgressPolicy.Create(
            checked(observedGeneration + 1L),
            snapshot.Mode,
            snapshot.Destinations,
            snapshot.SourceHash);

        // Recheck authoritative source immediately before the writer effect boundary.
        var recheckSource = await sourceClient.ReadAsync(cancellationToken).ConfigureAwait(false);
        if (!recheckSource.IsSuccess || recheckSource.Observation is not { } recheckObs)
        {
            throw new PlatformPolicyProofException(
                "policy_source_unavailable",
                $"The authoritative Platform Policy source is unavailable ({recheckSource.FailureCode ?? "unavailable"}).");
        }
        if (!string.Equals(recheckObs.PolicyId, request.PolicyId, StringComparison.Ordinal) ||
            recheckObs.Revision != request.Revision ||
            !string.Equals(recheckObs.ContentSha256, request.ContentSha256, StringComparison.Ordinal))
        {
            throw new PlatformPolicyProofException(
                "policy_fence_conflict",
                "The committed Platform Policy head changed before reconcile write.");
        }

        var applyResult = await writerPeer.ApplySavedOperationAsync(
            new PlatformPolicyApplySavedOperationRequest(
                PlatformPolicySavedOperationKind.CommittedReconcile,
                enrolled.TargetId,
                enrolled.Namespace,
                CiliumPlatformEgressProvider.PolicyName,
                Reservation: null,
                GuardedPayloadBytes: null,
                AbortHandoff: null,
                CommittedPolicy: desiredPolicy,
                ExpectedObjectUid: namedBefore.NamedPolicy.Uid,
                ExpectedResourceVersion: namedBefore.NamedPolicy.ResourceVersion,
                SourceEpoch: sourceEpoch),
            cancellationToken).ConfigureAwait(false);

        if (!applyResult.Applied)
        {
            return new PlatformPolicyReconcileTriggerResponse(
                nameof(PlatformEgressReconcileOutcome.Failed),
                applyResult.ErrorCode ?? "apply_failed",
                applyResult.Status?.Generation,
                applyResult.Status?.IntentHash,
                applyResult.Status?.SourceHash,
                false);
        }

        var namedAfter = await readerPeer.ReadNamedRawAsync(
            new PlatformPolicyReadNamedRequest(
                enrolled.Namespace,
                enrolled.NamespaceUid,
                CiliumPlatformEgressProvider.PolicyName),
            cancellationToken).ConfigureAwait(false);
        if (namedAfter.NamedPolicy is null)
        {
            return new PlatformPolicyReconcileTriggerResponse(
                nameof(PlatformEgressReconcileOutcome.Failed),
                "policy_readback_mismatch",
                null,
                null,
                null,
                false);
        }

        var afterDoc = JsonSerializer.Deserialize<CiliumNetworkPolicyDocument>(
            namedAfter.NamedPolicy.Content,
            KubernetesCiliumPolicyResourceStore.WireJsonOptions);
        if (afterDoc is null)
        {
            return new PlatformPolicyReconcileTriggerResponse(
                nameof(PlatformEgressReconcileOutcome.Failed),
                "policy_readback_mismatch",
                null,
                null,
                null,
                false);
        }

        var readbackStatus = egressProvider.ObserveDocument(afterDoc);
        if (!readbackStatus.Matches(intentHash, snapshot.SourceHash))
        {
            return new PlatformPolicyReconcileTriggerResponse(
                nameof(PlatformEgressReconcileOutcome.Failed),
                "policy_readback_mismatch",
                readbackStatus.Generation,
                readbackStatus.IntentHash,
                readbackStatus.SourceHash,
                false);
        }

        return new PlatformPolicyReconcileTriggerResponse(
            nameof(PlatformEgressReconcileOutcome.Applied),
            null,
            readbackStatus.Generation,
            readbackStatus.IntentHash,
            readbackStatus.SourceHash,
            drift);
    }

    private static PlatformPolicyClusterAttestation ReadAttestation(IConfiguration configuration)
    {
        var section = configuration.GetSection("Environment:PlatformPolicyProof");
        var path = section["AttestationFilePath"];
        var json = !string.IsNullOrWhiteSpace(path)
            ? (Path.IsPathFullyQualified(path)
                ? File.ReadAllText(path)
                : throw new PlatformPolicyProofException(
                    "policy_fence_unavailable",
                    "Environment:PlatformPolicyProof:AttestationFilePath must be an absolute path."))
            : section["Attestation"];

        if (string.IsNullOrWhiteSpace(json))
        {
            throw new PlatformPolicyProofException(
                "policy_fence_unavailable", "The cluster-to-guard attestation is not configured.");
        }

        try
        {
            return JsonSerializer.Deserialize<PlatformPolicyClusterAttestation>(
                json, new JsonSerializerOptions(JsonSerializerDefaults.Web))
                ?? throw new PlatformPolicyProofException(
                    "policy_fence_unavailable", "The cluster-to-guard attestation JSON is null.");
        }
        catch (JsonException)
        {
            throw new PlatformPolicyProofException(
                "policy_fence_unavailable", "The cluster-to-guard attestation JSON is invalid.");
        }
    }
}

internal static class PlatformPolicyProofInternalEndpoints
{
    private const long MaximumInternalBodyBytes = 5L * 1024 * 1024;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    public static IEndpointRouteBuilder MapPlatformPolicyProofInternalEndpoints(
        this IEndpointRouteBuilder endpoints,
        bool enabled)
    {
        if (!enabled)
            return endpoints;

        endpoints.MapPost("/internal/egress/platform-policy/prove", async (
            HttpContext context,
            IPlatformPolicyProofOrchestrator orchestrator,
            CancellationToken cancellationToken) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            if (!TryRequireWorkerProjectsPeer(context, out var denied))
                return denied!;
            if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } sizeFeature)
                sizeFeature.MaxRequestBodySize = MaximumInternalBodyBytes;

            PlatformPolicyProofTriggerRequest? request;
            try
            {
                request = await JsonSerializer.DeserializeAsync<PlatformPolicyProofTriggerRequest>(
                    context.Request.Body, Json, cancellationToken).ConfigureAwait(false);
            }
            catch (JsonException)
            {
                return Results.BadRequest(new { code = "policy_source_invalid" });
            }
            if (request is null)
                return Results.BadRequest(new { code = "policy_source_invalid" });

            try
            {
                var response = await orchestrator.ProvePreparationAsync(request, cancellationToken)
                    .ConfigureAwait(false);
                return Results.Json(response, Json, statusCode: StatusCodes.Status200OK);
            }
            catch (PlatformPolicyProofException exception)
            {
                return ToErrorResult(exception);
            }
        }).ExcludeFromDescription();

        endpoints.MapPost("/internal/egress/platform-policy/reconcile", async (
            HttpContext context,
            IPlatformPolicyProofOrchestrator orchestrator,
            CancellationToken cancellationToken) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            if (!TryRequireWorkerProjectsPeer(context, out var denied))
                return denied!;
            if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } sizeFeature)
                sizeFeature.MaxRequestBodySize = MaximumInternalBodyBytes;

            PlatformPolicyReconcileTriggerRequest? request;
            try
            {
                request = await JsonSerializer.DeserializeAsync<PlatformPolicyReconcileTriggerRequest>(
                    context.Request.Body, Json, cancellationToken).ConfigureAwait(false);
            }
            catch (JsonException)
            {
                return Results.BadRequest(new { code = "policy_source_invalid" });
            }
            if (request is null)
                return Results.BadRequest(new { code = "policy_source_invalid" });

            try
            {
                var response = await orchestrator.ReconcileCommittedAsync(request, cancellationToken)
                    .ConfigureAwait(false);
                return Results.Json(response, Json, statusCode: StatusCodes.Status200OK);
            }
            catch (PlatformPolicyProofException exception)
            {
                return ToErrorResult(exception);
            }
        }).ExcludeFromDescription();

        return endpoints;
    }

    private static bool TryRequireWorkerProjectsPeer(HttpContext context, out IResult? denied)
    {
        try
        {
            IssueSyncServiceTransport.RequirePeer(context, PlatformPolicyPeerComposition.ProjectsChannelKey);
            denied = null;
            return true;
        }
        catch (RuntimeAuthorizationException)
        {
            denied = Results.Json(
                new { code = "policy_fence_conflict", message = "Caller is not an authorized Projects peer." },
                Json,
                statusCode: StatusCodes.Status403Forbidden);
            return false;
        }
    }

    private static IResult ToErrorResult(PlatformPolicyProofException exception)
    {
        var statusCode = exception.Code switch
        {
            "policy_source_invalid" => StatusCodes.Status400BadRequest,
            "policy_fence_conflict" => StatusCodes.Status409Conflict,
            "policy_semantics_unsupported" or "policy_readback_mismatch" => StatusCodes.Status422UnprocessableEntity,
            _ => StatusCodes.Status503ServiceUnavailable,
        };
        return Results.Json(new { code = exception.Code, message = exception.Message }, Json, statusCode: statusCode);
    }
}
