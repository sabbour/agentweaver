using System.Collections.Immutable;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Agentweaver.Abstractions;

namespace Agentweaver.Environment;

public sealed record PlatformPolicyProofPreparation(
    string PreparationId,
    long RegistryRevision,
    string SourceId,
    long SourceRevision,
    string SourceHash,
    string CompilerId,
    ImmutableArray<PlatformEgressDestination> SystemDestinations);

public sealed record PlatformPolicyProofFrozenTarget(
    Guid HoldId,
    string TargetId,
    string PhysicalTarget,
    string Namespace,
    string NamespaceUid,
    long SealEpoch,
    string GuardDigest,
    string ProfileDigest)
{
    internal KubernetesPlatformPolicyCapture Capture(
        SystemOnlyPolicyCeiling ceiling) =>
        new(
            Namespace,
            NamespaceUid,
            SealEpoch,
            GuardDigest,
            ProfileDigest,
            SystemOnlyPolicySetEvaluation.Version,
            SystemOnlyPolicyCeiling.Version,
            ceiling.Hash());
}

public sealed class PlatformPolicyProofCoordinator
{
    private readonly KubernetesPlatformPolicyInventoryReader? inventory;
    private readonly CiliumPlatformEgressProvider provider;
    private readonly PlatformPolicyProofStore store;
    private readonly TimeProvider timeProvider;
    private readonly IPlatformPolicyReaderPeer readerPeer;
    private readonly IPlatformPolicyWriterPeer writerPeer;
    private readonly KubernetesSelfSubjectReviewClient? workerIdentityCheck;

    internal PlatformPolicyProofCoordinator(
        KubernetesPlatformPolicyInventoryReader inventory,
        CiliumPlatformEgressProvider provider,
        PlatformPolicyProofStore store,
        TimeProvider timeProvider,
        IPlatformPolicyReaderPeer? readerPeer = null,
        IPlatformPolicyWriterPeer? writerPeer = null,
        KubernetesSelfSubjectReviewClient? workerIdentityCheck = null)
    {
        this.inventory = inventory;
        this.provider = provider;
        this.store = store;
        this.timeProvider = timeProvider;
        this.readerPeer = readerPeer ?? new LocalPlatformPolicyReaderPeer(
            inventory ?? throw new ArgumentNullException(nameof(inventory)));
        this.writerPeer = writerPeer ?? new LocalPlatformPolicyWriterPeer(provider, null);
        this.workerIdentityCheck = workerIdentityCheck;
    }

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    public async Task<PlatformPolicyProofReceipt> ProveAsync(
        PlatformPolicyProofPreparation preparation,
        PlatformPolicyProofFrozenTarget target,
        PlatformEgressApplyReservation reservation,
        CancellationToken cancellationToken,
        bool excludeManagedFields = false)
    {
        Validate(preparation, target, reservation);
        if (workerIdentityCheck is not null)
            await workerIdentityCheck.EnsureVerifiedAsync(cancellationToken).ConfigureAwait(false);
        var ceiling = SystemOnlyPolicyCeiling.Create(preparation.SystemDestinations);
        if (inventory is not null)
        {
            string providerTarget;
            try
            {
                providerTarget = provider.GetProofTargetId();
            }
            catch (CiliumPolicyException)
            {
                throw new PlatformPolicyProofException(
                    "policy_fence_unavailable", "The provider target identity is unavailable.");
            }
            if (string.IsNullOrWhiteSpace(providerTarget))
                throw new PlatformPolicyProofException(
                    "policy_fence_unavailable", "The provider target identity is unavailable.");
            if (providerTarget != target.TargetId || providerTarget != reservation.TargetId ||
                provider.ProofNamespace != target.Namespace)
                throw new PlatformPolicyProofException(
                    "policy_fence_conflict", "The provider and reservation targets do not agree.");
            if (provider.ProofBaseAddress is not null)
            {
                var readerAddress = RequireProofOrigin(inventory.BaseAddress);
                var writerAddress = RequireProofOrigin(provider.ProofBaseAddress);
                if (readerAddress != writerAddress)
                    throw new PlatformPolicyProofException(
                        "policy_fence_conflict", "The policy reader and writer targets do not agree.");
            }
        }
        reservation = await store.AcquireProofHoldAsync(
            new(
                target.HoldId,
                target.TargetId,
                target.PhysicalTarget,
                target.Namespace,
                target.NamespaceUid,
                target.SealEpoch,
                target.GuardDigest,
                target.ProfileDigest,
                preparation.RegistryRevision,
                preparation.PreparationId,
                reservation.ReservationId),
            reservation, cancellationToken).ConfigureAwait(false);

        var currentReceipt = await store.ReadCurrentReceiptAsync(
            target.TargetId, target.HoldId, cancellationToken).ConfigureAwait(false);
        if (currentReceipt is not null)
        {
            if (currentReceipt.ReservationId != reservation.ReservationId ||
                currentReceipt.SourceEpoch != reservation.SourceEpoch ||
                currentReceipt.SourceRevision != preparation.SourceRevision ||
                currentReceipt.SourceId != preparation.SourceId ||
                currentReceipt.SourceHash != preparation.SourceHash ||
                currentReceipt.IntentHash != reservation.Policy.IntentHash ||
                currentReceipt.CompilerId != preparation.CompilerId ||
                currentReceipt.EvaluatorVersion != SystemOnlyPolicySetEvaluation.Version ||
                currentReceipt.CeilingVersion != SystemOnlyPolicyCeiling.Version ||
                currentReceipt.ReceiptEligibilityVersion != SystemOnlyPolicySetEvaluation.ReceiptEligibilityVersion ||
                currentReceipt.ProfileDigest != target.ProfileDigest ||
                currentReceipt.GuardDigest != target.GuardDigest ||
                currentReceipt.PolicyGeneration != reservation.Generation)
                throw new PlatformPolicyProofException(
                    "policy_fence_conflict", "The hold was proven for different policy input.");
            return currentReceipt with { Replayed = true };
        }

        var savedPins = await store.ReadPinnedPayloadDigestsAsync(
            target.TargetId, target.HoldId, cancellationToken).ConfigureAwait(false);

        var beforeEvidence = await readerPeer.ReadEvidenceAsync(
            new PlatformPolicyReadEvidenceRequest(
                target.PhysicalTarget,
                target.Capture(ceiling),
                CiliumPlatformEgressProvider.PolicyName),
            cancellationToken).ConfigureAwait(false);
        var before = beforeEvidence.Inventory;
        _ = PlatformPolicyProofSnapshot.Serialize(before);
        var named = beforeEvidence.NamedPolicy;

        PlatformPolicyReadEvidenceResult afterEvidence;
        if (savedPins is not null)
        {
            if (named.Uid == reservation.ObjectUid &&
                !string.IsNullOrWhiteSpace(named.ResourceVersion) &&
                named.ResourceVersion != reservation.ResourceVersion &&
                PlatformPolicyDocumentGuard.VerifyOldWriteReadback(
                    named.Content, savedPins.ExpectedOldWriteReadbackDigest, excludeManagedFields))
            {
                // The reserved Kubernetes PUT already succeeded before receipt persistence.
                afterEvidence = beforeEvidence;
            }
            else if (named.Uid == reservation.ObjectUid &&
                named.ResourceVersion == reservation.ResourceVersion &&
                PlatformPolicyDocumentGuard.ComputePreWriteDigest(
                    named.Content, excludeManagedFields) == savedPins.PreWriteDigest)
            {
                var typedNamed = DeserializePolicy(named);
                var clearAbortMarker = await ResolveClearAbortMarkerAsync(
                    target.TargetId, typedNamed, cancellationToken).ConfigureAwait(false);
                var rendered = provider.RenderForProof(
                    typedNamed, reservation.Policy, reservation.SourceEpoch, clearAbortMarker);
                var candidate = ToRecord(rendered);
                var candidateInventory = before.Replace(candidate);
                SystemOnlyPolicySetEvaluator.EvaluateForReceipt(candidateInventory, ceiling);
                var listed = before.Policies.SingleOrDefault(policy =>
                    KubernetesPlatformPolicyInventory.SameIdentity(policy, candidate));
                _ = PlatformPolicyProofSnapshot.Serialize(before.Replace(
                    IncludeRetainedMetadata(candidate, named, listed)));

                var guarded = PlatformPolicyDocumentGuard.SerializeAndGuardReservedRequest(
                    named.Content,
                    rendered with
                    {
                        Metadata = rendered.Metadata with
                        {
                            Uid = reservation.ObjectUid,
                            ResourceVersion = reservation.ResourceVersion,
                        },
                    },
                    reservation.Generation,
                    reservation.SourceEpoch,
                    reservation.Policy.IntentHash,
                    reservation.Policy.SourceHash,
                    KubernetesCiliumPolicyResourceStore.WireJsonOptions,
                    excludeManagedFields,
                    clearAbortMarker);
                if (guarded.PreWriteDigest != savedPins.PreWriteDigest ||
                    guarded.ExpectedRequestDigest != savedPins.ExpectedRequestDigest ||
                    guarded.ExpectedOldWriteReadbackDigest != savedPins.ExpectedOldWriteReadbackDigest)
                {
                    throw new PlatformPolicyProofException(
                        "policy_fence_conflict", "The re-rendered payload does not match the saved claim pins.");
                }

                var applyRequest = new PlatformPolicyApplySavedOperationRequest(
                    PlatformPolicySavedOperationKind.ReservedUpdate,
                    target.TargetId,
                    target.Namespace,
                    CiliumPlatformEgressProvider.PolicyName,
                    reservation,
                    guarded.ValidatedBytes,
                    null);
                afterEvidence = await ApplyAndReadBackReservedWriteAsync(
                    target, ceiling, reservation, guarded, applyRequest, excludeManagedFields, cancellationToken)
                    .ConfigureAwait(false);
            }
            else
            {
                throw new PlatformPolicyProofException(
                    "policy_readback_mismatch",
                    "The observed policy matches neither the saved pre-write nor expected-old-write pin.");
            }
        }
        else
        {
            var typedNamed = DeserializePolicy(named);
            var clearAbortMarker = await ResolveClearAbortMarkerAsync(
                target.TargetId, typedNamed, cancellationToken).ConfigureAwait(false);
            var rendered = provider.RenderForProof(
                typedNamed, reservation.Policy, reservation.SourceEpoch, clearAbortMarker);
            var candidate = ToRecord(rendered);
            var candidateInventory = before.Replace(candidate);
            SystemOnlyPolicySetEvaluator.EvaluateForReceipt(candidateInventory, ceiling);
            var listed = before.Policies.SingleOrDefault(policy =>
                KubernetesPlatformPolicyInventory.SameIdentity(policy, candidate));
            _ = PlatformPolicyProofSnapshot.Serialize(before.Replace(
                IncludeRetainedMetadata(candidate, named, listed)));

            var guarded = PlatformPolicyDocumentGuard.SerializeAndGuardReservedRequest(
                named.Content,
                rendered with
                {
                    Metadata = rendered.Metadata with
                    {
                        Uid = reservation.ObjectUid,
                        ResourceVersion = reservation.ResourceVersion,
                    },
                },
                reservation.Generation,
                reservation.SourceEpoch,
                reservation.Policy.IntentHash,
                reservation.Policy.SourceHash,
                KubernetesCiliumPolicyResourceStore.WireJsonOptions,
                excludeManagedFields,
                clearAbortMarker);
            await store.PinReservedPayloadAsync(
                target.TargetId,
                target.HoldId,
                guarded.PreWriteDigest,
                guarded.ExpectedRequestDigest,
                guarded.ExpectedOldWriteReadbackDigest,
                cancellationToken).ConfigureAwait(false);

            var applyRequest = new PlatformPolicyApplySavedOperationRequest(
                PlatformPolicySavedOperationKind.ReservedUpdate,
                target.TargetId,
                target.Namespace,
                CiliumPlatformEgressProvider.PolicyName,
                reservation,
                guarded.ValidatedBytes,
                null);
            afterEvidence = await ApplyAndReadBackReservedWriteAsync(
                target, ceiling, reservation, guarded, applyRequest, excludeManagedFields, cancellationToken)
                .ConfigureAwait(false);
        }
        var after = afterEvidence.Inventory;
        var namedAfter = afterEvidence.NamedPolicy;
        var listedAfter = after.Policies.SingleOrDefault(policy =>
            policy.Kind == "CiliumNetworkPolicy" &&
            policy.Namespace == target.Namespace &&
            policy.Name == CiliumPlatformEgressProvider.PolicyName)
            ?? throw new PlatformPolicyProofException(
                "policy_readback_mismatch", "The full inventory does not contain the reserved policy.");
        if (namedAfter.Uid != reservation.ObjectUid ||
            namedAfter.ResourceVersion != listedAfter.ResourceVersion ||
            namedAfter.Uid != listedAfter.Uid ||
            namedAfter.CanonicalContent != listedAfter.CanonicalContent)
            throw new PlatformPolicyProofException(
                "policy_readback_mismatch", "The named read and policy list disagree.");

        SystemOnlyPolicySetEvaluator.EvaluateForReceipt(after, ceiling);
        var typedAfter = DeserializePolicy(namedAfter);
        if (ReadAnnotation(typedAfter, CiliumPlatformEgressProvider.GenerationAnnotation) !=
                reservation.Generation.ToString(CultureInfo.InvariantCulture) ||
            ReadAnnotation(typedAfter, CiliumPlatformEgressProvider.SourceEpochAnnotation) !=
                reservation.SourceEpoch.ToString(CultureInfo.InvariantCulture) ||
            ReadAnnotation(typedAfter, CiliumPlatformEgressProvider.IntentHashAnnotation) !=
                reservation.Policy.IntentHash ||
            ReadAnnotation(typedAfter, CiliumPlatformEgressProvider.SourceHashAnnotation) !=
                reservation.Policy.SourceHash)
            throw new PlatformPolicyProofException(
                "policy_readback_mismatch", "The observed policy lost its reserved source and intent binding.");

        var snapshotJson = PlatformPolicyProofSnapshot.Serialize(after);
        var specDigest = Sha256(JsonSerializer.SerializeToUtf8Bytes(typedAfter.Spec, JsonOptions));
        return await store.PersistReceiptAsync(
            new(
                target.HoldId,
                target.HoldId,
                target.TargetId,
                reservation.ReservationId,
                reservation.SourceEpoch,
                preparation.SourceRevision,
                preparation.SourceId,
                preparation.SourceHash,
                reservation.Policy.IntentHash,
                preparation.CompilerId,
                SystemOnlyPolicySetEvaluation.Version,
                SystemOnlyPolicyCeiling.Version,
                target.ProfileDigest,
                target.GuardDigest,
                after.SnapshotId,
                specDigest,
                namedAfter.ResourceVersion,
                namedAfter.Uid,
                reservation.Generation,
                snapshotJson,
                timeProvider.GetUtcNow()),
            cancellationToken).ConfigureAwait(false);
    }

    private async Task<PlatformPolicyReadEvidenceResult> ApplyAndReadBackReservedWriteAsync(
        PlatformPolicyProofFrozenTarget target,
        SystemOnlyPolicyCeiling ceiling,
        PlatformEgressApplyReservation reservation,
        PlatformPolicyDocumentGuard.GuardedReservedPayload guarded,
        PlatformPolicyApplySavedOperationRequest request,
        bool excludeManagedFields,
        CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                var applyResult = await writerPeer.ApplySavedOperationAsync(request, cancellationToken).ConfigureAwait(false);
                if (!applyResult.Applied && applyResult.ErrorCode is not null)
                {
                    if (applyResult.ErrorCode is "policy_fence_conflict" or "stale_apply_reservation")
                        throw new PlatformPolicyProofException("policy_fence_conflict", applyResult.ErrorCode);
                    if (applyResult.ErrorCode is "invalid_apply_reservation" or "capability_unavailable" or
                        "apply_reservation_store_unavailable")
                        throw new PlatformPolicyProofException("policy_readback_mismatch", applyResult.ErrorCode);
                    // Stale/conflict/readback error codes proceed to the independent reader check below.
                }
            }
            catch (HttpRequestException)
            {
                // A lost response is resolved by the independent reader.
            }
            catch (CiliumPolicyException exception) when (exception.Code == "kubernetes_conflict")
            {
                // A stale conditional write is resolved by exact readback.
            }

            var evidence = await readerPeer.ReadEvidenceAsync(
                new PlatformPolicyReadEvidenceRequest(
                    target.PhysicalTarget,
                    target.Capture(ceiling),
                    CiliumPlatformEgressProvider.PolicyName),
                cancellationToken).ConfigureAwait(false);
            var observed = evidence.NamedPolicy;
            if (observed.Uid == reservation.ObjectUid &&
                !string.IsNullOrWhiteSpace(observed.ResourceVersion) &&
                observed.ResourceVersion != reservation.ResourceVersion &&
                PlatformPolicyDocumentGuard.VerifyOldWriteReadback(
                    observed.Content,
                    guarded.ExpectedOldWriteReadbackDigest,
                    excludeManagedFields))
            {
                return evidence;
            }

            if (observed.Uid != reservation.ObjectUid ||
                observed.ResourceVersion != reservation.ResourceVersion ||
                PlatformPolicyDocumentGuard.ComputePreWriteDigest(
                    observed.Content, excludeManagedFields) != guarded.PreWriteDigest)
            {
                throw new PlatformPolicyProofException(
                    "policy_readback_mismatch",
                    "The reserved Kubernetes write converged to neither pinned outcome.");
            }
        }

        throw new PlatformPolicyProofException(
            "policy_readback_mismatch", "The reserved Kubernetes write did not reach the pinned result.");
    }

    public async Task<PlatformPolicyAbortHandoffRecord> ReconcileAbortHandoffAsync(
        PlatformPolicyAbortHandoffRecord handoff,
        CancellationToken cancellationToken,
        bool excludeManagedFields = false)
    {
        ArgumentNullException.ThrowIfNull(handoff);
        if (workerIdentityCheck is not null)
            await workerIdentityCheck.EnsureVerifiedAsync(cancellationToken).ConfigureAwait(false);
        if (handoff.State == "Converged")
            return handoff;

        var read = await readerPeer.ReadNamedRawAsync(
            new PlatformPolicyReadNamedRequest(
                handoff.Namespace,
                handoff.NamespaceUid,
                CiliumPlatformEgressProvider.PolicyName),
            cancellationToken).ConfigureAwait(false);

        if (read.NamedPolicy is null)
            return handoff;

        var priorMarkers = await store.ReadConvergedAbortMarkersBeforeAsync(
            handoff.TargetId, handoff.AbortGeneration, cancellationToken).ConfigureAwait(false);

        var outcome = ClassifyHandoffOutcome(handoff, read.NamedPolicy, excludeManagedFields, priorMarkers);
        if (outcome is not null)
        {
            await store.RecordHandoffConvergenceAsync(
                handoff.HandoffId,
                handoff.AbortGeneration,
                handoff.ReservationId,
                handoff.SealEpoch,
                read.NamedPolicy.ResourceVersion,
                outcome,
                cancellationToken).ConfigureAwait(false);
            return handoff with
            {
                State = "Converged",
                ObservedResourceVersion = read.NamedPolicy.ResourceVersion,
                Outcome = outcome,
            };
        }

        if (read.NamedPolicy.Uid == handoff.ObjectUid &&
            read.NamedPolicy.ResourceVersion == handoff.SavedResourceVersion &&
            PlatformPolicyDocumentGuard.ComputePreWriteDigest(
                read.NamedPolicy.Content, excludeManagedFields) == handoff.PreWriteDigest)
        {
            try
            {
                await writerPeer.ApplySavedOperationAsync(
                    new PlatformPolicyApplySavedOperationRequest(
                        PlatformPolicySavedOperationKind.AbortMarker,
                        handoff.TargetId,
                        handoff.Namespace,
                        CiliumPlatformEgressProvider.PolicyName,
                        null,
                        null,
                        handoff),
                    cancellationToken).ConfigureAwait(false);
            }
            catch (CiliumPolicyException ex) when (ex.Code == "kubernetes_conflict")
            {
                // Marker conflicted with old PUT; re-read independently below.
            }
            catch (HttpRequestException)
            {
                // Lost response; re-read independently below.
            }

            var reread = await readerPeer.ReadNamedRawAsync(
                new PlatformPolicyReadNamedRequest(
                    handoff.Namespace,
                    handoff.NamespaceUid,
                    CiliumPlatformEgressProvider.PolicyName),
                cancellationToken).ConfigureAwait(false);
            if (reread.NamedPolicy is not null)
            {
                var rereadOutcome = ClassifyHandoffOutcome(
                    handoff, reread.NamedPolicy, excludeManagedFields, priorMarkers);
                if (rereadOutcome is not null)
                {
                    await store.RecordHandoffConvergenceAsync(
                        handoff.HandoffId,
                        handoff.AbortGeneration,
                        handoff.ReservationId,
                        handoff.SealEpoch,
                        reread.NamedPolicy.ResourceVersion,
                        rereadOutcome,
                        cancellationToken).ConfigureAwait(false);
                    return handoff with
                    {
                        State = "Converged",
                        ObservedResourceVersion = reread.NamedPolicy.ResourceVersion,
                        Outcome = rereadOutcome,
                    };
                }
            }
        }

        return handoff;
    }

    private static string? ClassifyHandoffOutcome(
        PlatformPolicyAbortHandoffRecord handoff,
        KubernetesPlatformPolicyRecord observed,
        bool excludeManagedFields,
        ImmutableArray<string> priorMarkers)
    {
        if (observed.Uid != handoff.ObjectUid ||
            string.IsNullOrWhiteSpace(observed.ResourceVersion) ||
            observed.ResourceVersion == handoff.SavedResourceVersion)
            return null;

        if (PlatformPolicyDocumentGuard.VerifyOldWriteReadback(
            observed.Content, handoff.ExpectedOldWriteReadbackDigest, excludeManagedFields))
            return "OldWriteApplied";

        if (PlatformPolicyDocumentGuard.VerifyMarkerReadback(
            observed.Content, handoff.HandoffMarkerValue, handoff.PreWriteDigest, excludeManagedFields))
            return "MarkerApplied";

        foreach (var priorMarker in priorMarkers)
        {
            if (PlatformPolicyDocumentGuard.VerifyMarkerReadback(
                observed.Content, handoff.HandoffMarkerValue, handoff.PreWriteDigest, excludeManagedFields, priorMarker))
                return "MarkerApplied";
        }

        return null;
    }

    public Task<PlatformPolicyProofReceipt?> ReadCurrentReceiptAsync(
        string targetId,
        Guid holdId,
        CancellationToken cancellationToken) =>
        store.ReadCurrentReceiptAsync(targetId, holdId, cancellationToken);

    public Task<PlatformPolicyProofReceipt?> ReadHistoricalReceiptAsync(
        string targetId,
        Guid holdId,
        CancellationToken cancellationToken) =>
        store.ReadHistoricalReceiptAsync(targetId, holdId, cancellationToken);

    public Task RequireAllTargetsAsync(
        long registryRevision,
        string preparationId,
        IEnumerable<string> targetIds,
        CancellationToken cancellationToken) =>
        store.RequireAllTargetsAsync(
            registryRevision, preparationId, targetIds, cancellationToken);

    internal static KubernetesPlatformPolicyRecord ToRecord(CiliumNetworkPolicyDocument policy)
    {
        using var document = JsonDocument.Parse(JsonSerializer.SerializeToUtf8Bytes(policy, JsonOptions));
        return new(
            policy.ApiVersion,
            policy.Kind,
            policy.Metadata.Namespace,
            policy.Metadata.Name,
            policy.Metadata.Uid ?? string.Empty,
            policy.Metadata.ResourceVersion ?? string.Empty,
            CanonicalJson(document.RootElement),
            document.RootElement.Clone());
    }

    private static KubernetesPlatformPolicyRecord IncludeRetainedMetadata(
        KubernetesPlatformPolicyRecord candidate,
        KubernetesPlatformPolicyRecord named,
        KubernetesPlatformPolicyRecord? listed)
    {
        var root = JsonNode.Parse(candidate.Content.GetRawText())!.AsObject();
        var metadata = root["metadata"]!.AsObject();
        var renderedFields = metadata.Select(property => property.Key).ToHashSet(StringComparer.Ordinal);
        foreach (var source in new[] { named, listed })
        {
            if (source is null)
                continue;
            foreach (var property in source.Content.GetProperty("metadata").EnumerateObject())
            {
                if (renderedFields.Contains(property.Name))
                    continue;
                var value = JsonNode.Parse(property.Value.GetRawText());
                if (!metadata.TryGetPropertyValue(property.Name, out var existing) ||
                    EncodedSize(value) > EncodedSize(existing))
                    metadata[property.Name] = value;
            }
        }
        using var document = JsonDocument.Parse(root.ToJsonString());
        return candidate with
        {
            CanonicalContent = CanonicalJson(document.RootElement),
            Content = document.RootElement.Clone(),
        };
    }

    private static int EncodedSize(JsonNode? value) =>
        Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(value?.ToJsonString() ?? "null"));

    private static CiliumNetworkPolicyDocument DeserializePolicy(KubernetesPlatformPolicyRecord record)
    {
        if (record.ApiVersion != "cilium.io/v2" ||
            record.Kind != "CiliumNetworkPolicy")
            throw new PlatformPolicyProofException(
                "policy_readback_mismatch", "The reserved target is not the expected Cilium object.");
        return JsonSerializer.Deserialize<CiliumNetworkPolicyDocument>(
                record.Content.GetRawText(), JsonOptions) ??
            throw new PlatformPolicyProofException(
                "policy_inventory_unavailable", "The named policy is malformed.");
    }

    private async Task<string?> ResolveClearAbortMarkerAsync(
        string targetId,
        CiliumNetworkPolicyDocument typedNamed,
        CancellationToken cancellationToken)
    {
        if (typedNamed.Metadata.Annotations is null ||
            !typedNamed.Metadata.Annotations.TryGetValue(
                PlatformPolicyDocumentGuard.AbortHandoffAnnotation, out var marker) ||
            string.IsNullOrWhiteSpace(marker))
            return null;
        return await store.IsKnownConvergedAbortMarkerAsync(targetId, marker, cancellationToken)
            .ConfigureAwait(false)
            ? marker
            : null;
    }

    private static string ReadAnnotation(CiliumNetworkPolicyDocument policy, string key) =>
        policy.Metadata.Annotations.GetValueOrDefault(key) ?? string.Empty;

    private static string CanonicalJson(JsonElement element) =>
        element.ValueKind switch
        {
            JsonValueKind.Object => "{" + string.Join(",", element.EnumerateObject()
                .OrderBy(property => property.Name, StringComparer.Ordinal)
                .Select(property => JsonSerializer.Serialize(property.Name) + ":" + CanonicalJson(property.Value))) + "}",
            JsonValueKind.Array => "[" + string.Join(",", element.EnumerateArray().Select(CanonicalJson)) + "]",
            _ => element.GetRawText(),
        };

    private static string Sha256(byte[] value) =>
        Convert.ToHexString(SHA256.HashData(value)).ToLowerInvariant();

    internal static Uri RequireProofOrigin(Uri? address)
    {
        try
        {
            var origin = EnvironmentHttpTransport.RequireTrustedHttpsBaseUri(
                address?.OriginalString ?? string.Empty, "Kubernetes:ApiServer");
            if (origin.AbsolutePath != "/")
                throw new InvalidOperationException();
            return origin;
        }
        catch (InvalidOperationException)
        {
            throw new PlatformPolicyProofException(
                "policy_fence_unavailable", "The Kubernetes proof origin must be an absolute HTTPS root.");
        }
    }

    private static void Validate(
        PlatformPolicyProofPreparation preparation,
        PlatformPolicyProofFrozenTarget target,
        PlatformEgressApplyReservation reservation)
    {
        ArgumentNullException.ThrowIfNull(preparation);
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(reservation);
        if (target.HoldId == Guid.Empty ||
            string.IsNullOrWhiteSpace(target.TargetId) ||
            string.IsNullOrWhiteSpace(target.PhysicalTarget) ||
            string.IsNullOrWhiteSpace(target.Namespace) ||
            !IsSha256(target.GuardDigest) ||
            !IsSha256(target.ProfileDigest))
            throw new PlatformPolicyProofException(
                "policy_fence_unavailable", "The frozen target does not prove a valid sealed epoch.");
        if (preparation.SystemDestinations.IsDefault ||
            string.IsNullOrWhiteSpace(preparation.SourceId) ||
            string.IsNullOrWhiteSpace(preparation.CompilerId) ||
            preparation.CompilerId != PlatformEgressAcsCompiler.CompilerVersion ||
            !IsSha256(preparation.SourceHash) ||
            reservation.Policy is null ||
            reservation.Policy.Destinations.IsDefault)
            throw new PlatformPolicyProofException(
                "policy_semantics_unsupported", "The preparation is not in the supported System-only profile.");
        if (preparation.RegistryRevision <= 0 ||
            preparation.SourceRevision <= 0 ||
            !preparation.SystemDestinations.SequenceEqual(reservation.Policy.Destinations) ||
            preparation.SourceHash != reservation.Policy.SourceHash ||
            preparation.SourceId != reservation.SourceId ||
            preparation.SourceRevision != reservation.SourceRevision)
            throw new PlatformPolicyProofException(
                "policy_fence_conflict", "The frozen target, preparation, and reservation do not agree.");
        if (reservation.TargetId != target.TargetId)
            throw new PlatformPolicyProofException(
                "policy_fence_conflict", "The reservation is bound to another target.");
    }

    private static bool IsSha256(string? value) =>
        value is { Length: 64 } && value.All(character =>
            char.IsAsciiDigit(character) || character is >= 'a' and <= 'f');
}
