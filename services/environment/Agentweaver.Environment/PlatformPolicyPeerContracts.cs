using System.Collections.Immutable;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Agentweaver.Abstractions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Agentweaver.Environment;

public sealed record PlatformPolicyRoleIdentity(
    string RoleName,
    string Namespace,
    string ServiceAccountName,
    string TokenFilePath)
{
    public string ExpectedUsername => $"system:serviceaccount:{Namespace}:{ServiceAccountName}";
}

public sealed record PlatformPolicyClusterAttestation(
    string ClusterId,
    string PhysicalTarget,
    string Namespace,
    string NamespaceUid,
    string GuardDigest,
    long SealEpoch,
    string ProfileDigest,
    string SignatureBase64);

public static class PlatformPolicyClusterAttestationVerifier
{
    public static void Verify(
        PlatformPolicyClusterAttestation attestation,
        string pinnedPublicKeyPem,
        PlatformPolicyProofFrozenTarget target)
    {
        ArgumentNullException.ThrowIfNull(attestation);
        ArgumentNullException.ThrowIfNull(target);
        if (string.IsNullOrWhiteSpace(pinnedPublicKeyPem) ||
            string.IsNullOrWhiteSpace(attestation.ClusterId) ||
            string.IsNullOrWhiteSpace(attestation.SignatureBase64))
        {
            throw new PlatformPolicyProofException(
                "policy_fence_unavailable", "The cluster-to-guard attestation is missing.");
        }

        if (attestation.PhysicalTarget != target.PhysicalTarget ||
            attestation.Namespace != target.Namespace ||
            attestation.NamespaceUid != target.NamespaceUid ||
            attestation.GuardDigest != target.GuardDigest ||
            attestation.SealEpoch != target.SealEpoch ||
            attestation.ProfileDigest != target.ProfileDigest)
        {
            throw new PlatformPolicyProofException(
                "policy_fence_unavailable", "The cluster-to-guard attestation does not match the sealed target.");
        }

        byte[] signature;
        try
        {
            signature = Convert.FromBase64String(attestation.SignatureBase64);
        }
        catch (FormatException)
        {
            throw new PlatformPolicyProofException(
                "policy_fence_unavailable", "The cluster-to-guard attestation signature is malformed.");
        }

        var payload = Encoding.UTF8.GetBytes(
            $"{attestation.ClusterId}\n{attestation.PhysicalTarget}\n{attestation.Namespace}\n" +
            $"{attestation.NamespaceUid}\n{attestation.GuardDigest}\n{attestation.SealEpoch}\n{attestation.ProfileDigest}");

        try
        {
            using var ecdsa = ECDsa.Create();
            ecdsa.ImportFromPem(pinnedPublicKeyPem);
            if (!ecdsa.VerifyData(payload, signature, HashAlgorithmName.SHA256))
            {
                throw new PlatformPolicyProofException(
                    "policy_fence_unavailable", "The cluster-to-guard attestation signature failed verification.");
            }
        }
        catch (PlatformPolicyProofException)
        {
            throw;
        }
        catch (Exception)
        {
            throw new PlatformPolicyProofException(
                "policy_fence_unavailable", "The cluster-to-guard attestation public key or signature is invalid.");
        }
    }
}

public sealed class KubernetesSelfSubjectReviewClient
{
    private readonly HttpClient _httpClient;
    private readonly PlatformPolicyRoleIdentity _identity;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private string? _verifiedTokenHash;

    public KubernetesSelfSubjectReviewClient(HttpClient httpClient, PlatformPolicyRoleIdentity identity)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _identity = identity ?? throw new ArgumentNullException(nameof(identity));
    }

    public async Task EnsureVerifiedAsync(CancellationToken cancellationToken)
    {
        if (string.Equals(_identity.ServiceAccountName, "environment", StringComparison.Ordinal))
        {
            throw new PlatformPolicyProofException(
                "policy_fence_conflict", "Ordinary environment service account cannot perform single-role proof work.");
        }

        string currentTokenHash;
        try
        {
            var tokenBytes = await File.ReadAllBytesAsync(_identity.TokenFilePath, cancellationToken)
                .ConfigureAwait(false);
            if (tokenBytes.Length == 0)
                throw new PlatformPolicyProofException(
                    "policy_fence_unavailable", $"The {_identity.RoleName} projected token is empty.");
            currentTokenHash = Convert.ToHexString(SHA256.HashData(tokenBytes));
        }
        catch (PlatformPolicyProofException)
        {
            throw;
        }
        catch (Exception)
        {
            throw new PlatformPolicyProofException(
                "policy_fence_unavailable", $"The {_identity.RoleName} projected token is unavailable.");
        }

        if (string.Equals(_verifiedTokenHash, currentTokenHash, StringComparison.Ordinal))
            return;

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (string.Equals(_verifiedTokenHash, currentTokenHash, StringComparison.Ordinal))
                return;

            using var request = new HttpRequestMessage(
                HttpMethod.Post, "apis/authentication.k8s.io/v1/selfsubjectreviews")
            {
                Content = new StringContent(
                    """{"apiVersion":"authentication.k8s.io/v1","kind":"SelfSubjectReview"}""",
                    Encoding.UTF8,
                    "application/json"),
            };
            using var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (EnvironmentHttpTransport.IsRedirect(response) || !response.IsSuccessStatusCode)
            {
                throw new PlatformPolicyProofException(
                    "policy_fence_unavailable",
                    $"Kubernetes SelfSubjectReview failed for {_identity.RoleName}.");
            }

            var bytes = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
            using var doc = PlatformPolicyDocumentGuard.ParseStrict(bytes, "policy_fence_unavailable");
            if (!doc.RootElement.TryGetProperty("status", out var status) ||
                !status.TryGetProperty("userInfo", out var userInfo) ||
                !userInfo.TryGetProperty("username", out var usernameEl) ||
                usernameEl.ValueKind != JsonValueKind.String)
            {
                throw new PlatformPolicyProofException(
                    "policy_fence_unavailable",
                    $"Kubernetes SelfSubjectReview returned an incomplete identity for {_identity.RoleName}.");
            }

            var actualUsername = usernameEl.GetString() ?? string.Empty;
            if (!string.Equals(actualUsername, _identity.ExpectedUsername, StringComparison.Ordinal))
            {
                throw new PlatformPolicyProofException(
                    "policy_fence_conflict",
                    $"Kubernetes SelfSubjectReview returned '{actualUsername}', expected '{_identity.ExpectedUsername}'.");
            }

            _verifiedTokenHash = currentTokenHash;
        }
        finally
        {
            _gate.Release();
        }
    }
}

public sealed record PlatformPolicyReadEvidenceRequest(
    string PhysicalTarget,
    KubernetesPlatformPolicyCapture Capture,
    string PolicyName);

public sealed record PlatformPolicyReadEvidenceResult(
    KubernetesPlatformPolicyInventory Inventory,
    KubernetesPlatformPolicyRecord NamedPolicy);

public sealed record PlatformPolicyReadNamedRequest(
    string Namespace,
    string ExpectedNamespaceUid,
    string PolicyName);

public sealed record PlatformPolicyReadNamedResult(
    string NamespaceUid,
    KubernetesPlatformPolicyRecord? NamedPolicy);

public sealed record PlatformPolicyReadPeerRequest(
    PlatformPolicyReadEvidenceRequest? Evidence,
    PlatformPolicyReadNamedRequest? Named);

public sealed record PlatformPolicyReadPeerResult(
    PlatformPolicyReadEvidenceResult? Evidence,
    PlatformPolicyReadNamedResult? Named);

public enum PlatformPolicySavedOperationKind
{
    ReservedUpdate = 1,
    AbortMarker = 2,
    CommittedReconcile = 3,
}

public sealed record PlatformPolicyApplySavedOperationRequest(
    PlatformPolicySavedOperationKind Kind,
    string TargetId,
    string Namespace,
    string PolicyName,
    PlatformEgressApplyReservation? Reservation,
    byte[]? GuardedPayloadBytes,
    PlatformPolicyAbortHandoffRecord? AbortHandoff,
    PlatformEgressPolicy? CommittedPolicy = null,
    string? ExpectedObjectUid = null,
    string? ExpectedResourceVersion = null,
    long? SourceEpoch = null);

public sealed record PlatformPolicyApplySavedOperationResult(
    bool Applied,
    PlatformEgressStatus? Status,
    string? ErrorCode);

public interface IPlatformPolicyReaderPeer
{
    Task<PlatformPolicyReadEvidenceResult> ReadEvidenceAsync(
        PlatformPolicyReadEvidenceRequest request,
        CancellationToken cancellationToken);

    Task<PlatformPolicyReadNamedResult> ReadNamedRawAsync(
        PlatformPolicyReadNamedRequest request,
        CancellationToken cancellationToken);
}

public interface IPlatformPolicyWriterPeer
{
    Task<PlatformPolicyApplySavedOperationResult> ApplySavedOperationAsync(
        PlatformPolicyApplySavedOperationRequest request,
        CancellationToken cancellationToken);
}

internal sealed class LocalPlatformPolicyReaderPeer(
    KubernetesPlatformPolicyInventoryReader reader,
    KubernetesSelfSubjectReviewClient? identityCheck = null) : IPlatformPolicyReaderPeer
{
    public async Task<PlatformPolicyReadEvidenceResult> ReadEvidenceAsync(
        PlatformPolicyReadEvidenceRequest request,
        CancellationToken cancellationToken)
    {
        if (identityCheck is not null)
            await identityCheck.EnsureVerifiedAsync(cancellationToken).ConfigureAwait(false);
        var inventory = await reader.CaptureAsync(
            request.PhysicalTarget, request.Capture, cancellationToken).ConfigureAwait(false);
        var named = await reader.GetNamedAsync(
            request.Capture.Namespace, request.PolicyName, cancellationToken).ConfigureAwait(false);
        return new PlatformPolicyReadEvidenceResult(inventory, named);
    }

    public async Task<PlatformPolicyReadNamedResult> ReadNamedRawAsync(
        PlatformPolicyReadNamedRequest request,
        CancellationToken cancellationToken)
    {
        if (identityCheck is not null)
            await identityCheck.EnsureVerifiedAsync(cancellationToken).ConfigureAwait(false);
        var uid = await reader.GetNamespaceUidAsync(request.Namespace, cancellationToken).ConfigureAwait(false);
        if (!string.Equals(uid, request.ExpectedNamespaceUid, StringComparison.Ordinal))
        {
            throw new PlatformPolicyProofException(
                "policy_fence_unavailable", "The target namespace UID does not match the frozen target.");
        }
        var named = await reader.TryGetNamedAsync(
            request.Namespace, request.PolicyName, cancellationToken).ConfigureAwait(false);
        return new PlatformPolicyReadNamedResult(uid, named);
    }
}

internal sealed class LocalPlatformPolicyWriterPeer(
    CiliumPlatformEgressProvider provider,
    KubernetesCiliumPolicyResourceStore? rawStore,
    KubernetesSelfSubjectReviewClient? identityCheck = null,
    PlatformPolicyProofStore? proofStore = null) : IPlatformPolicyWriterPeer
{
    public async Task<PlatformPolicyApplySavedOperationResult> ApplySavedOperationAsync(
        PlatformPolicyApplySavedOperationRequest request,
        CancellationToken cancellationToken)
    {
        if (identityCheck is not null)
            await identityCheck.EnsureVerifiedAsync(cancellationToken).ConfigureAwait(false);

        if (request.Kind == PlatformPolicySavedOperationKind.ReservedUpdate)
        {
            if (request.Reservation is null)
                return new PlatformPolicyApplySavedOperationResult(false, null, "invalid_apply_reservation");
            if (request.GuardedPayloadBytes is not { Length: > 0 } || rawStore is null)
                return new PlatformPolicyApplySavedOperationResult(false, null, "policy_readback_mismatch");

            try
            {
                PlatformPolicyPinnedPayloadDigests? pinnedClaim = null;
                if (proofStore is not null)
                {
                    pinnedClaim = await proofStore.ReadDurablePinnedClaimForWriterAsync(
                        request.TargetId, request.Reservation.ReservationId, cancellationToken)
                        .ConfigureAwait(false);
                    if (pinnedClaim is null)
                        return new PlatformPolicyApplySavedOperationResult(
                            false, null, "policy_fence_conflict");
                }

                var raw = await rawStore.GetRawAsync(
                    request.Namespace, request.PolicyName, cancellationToken).ConfigureAwait(false);
                if (raw is null)
                    return new PlatformPolicyApplySavedOperationResult(false, null, "policy_object_missing");
                var baseline = JsonSerializer.Deserialize<CiliumNetworkPolicyDocument>(
                    raw.Value.GetRawText(), KubernetesCiliumPolicyResourceStore.WireJsonOptions);
                if (baseline is null)
                    return new PlatformPolicyApplySavedOperationResult(false, null, "policy_readback_mismatch");

                string? clearAbortMarker = null;
                if (proofStore is not null &&
                    baseline.Metadata.Annotations is not null &&
                    baseline.Metadata.Annotations.TryGetValue(
                        PlatformPolicyDocumentGuard.AbortHandoffAnnotation, out var marker) &&
                    await proofStore.IsKnownConvergedAbortMarkerAsync(
                        request.TargetId, marker, cancellationToken).ConfigureAwait(false))
                {
                    clearAbortMarker = marker;
                }

                var rendered = provider.RenderForProof(
                    baseline, request.Reservation.Policy, request.Reservation.SourceEpoch, clearAbortMarker);
                rendered = rendered with
                {
                    Metadata = rendered.Metadata with
                    {
                        Uid = request.Reservation.ObjectUid,
                        ResourceVersion = request.Reservation.ResourceVersion,
                    },
                };
                var expected = PlatformPolicyDocumentGuard.SerializeAndGuardReservedRequest(
                    raw.Value,
                    rendered,
                    request.Reservation.Generation,
                    request.Reservation.SourceEpoch,
                    request.Reservation.Policy.IntentHash,
                    request.Reservation.Policy.SourceHash,
                    KubernetesCiliumPolicyResourceStore.WireJsonOptions,
                    clearAbortMarker: clearAbortMarker);
                if (!expected.ValidatedBytes.AsSpan().SequenceEqual(request.GuardedPayloadBytes))
                    return new PlatformPolicyApplySavedOperationResult(
                        false, null, "policy_readback_mismatch");
                if (pinnedClaim is not null &&
                    (expected.PreWriteDigest != pinnedClaim.PreWriteDigest ||
                     expected.ExpectedRequestDigest != pinnedClaim.ExpectedRequestDigest ||
                     expected.ExpectedOldWriteReadbackDigest != pinnedClaim.ExpectedOldWriteReadbackDigest))
                    return new PlatformPolicyApplySavedOperationResult(
                        false, null, "policy_fence_conflict");

                var status = await provider.ApplyReservedBytesAsync(
                    request.Reservation, request.GuardedPayloadBytes, rawStore, cancellationToken)
                    .ConfigureAwait(false);
                var applied = status.State is PlatformEgressApplyState.Accepted or PlatformEgressApplyState.Enforced;
                return new PlatformPolicyApplySavedOperationResult(applied, status, applied ? null : status.Message);
            }
            catch (PlatformPolicyProofException exception)
            {
                return new PlatformPolicyApplySavedOperationResult(false, null, exception.Code);
            }
            catch (CiliumPolicyException exception)
            {
                return new PlatformPolicyApplySavedOperationResult(false, null, exception.Code);
            }
        }

        if (request.Kind == PlatformPolicySavedOperationKind.AbortMarker)
        {
            if (request.AbortHandoff is null || rawStore is null)
                return new PlatformPolicyApplySavedOperationResult(false, null, "policy_readback_mismatch");

            try
            {
                var handoff = request.AbortHandoff;
                if (proofStore is not null)
                {
                    var durable = await proofStore.ReadPendingAbortHandoffAsync(
                        request.AbortHandoff.HandoffId, cancellationToken).ConfigureAwait(false);
                    if (durable is null ||
                        durable.TargetId != request.TargetId ||
                        durable.Namespace != request.Namespace ||
                        durable.ReservationId != request.AbortHandoff.ReservationId ||
                        durable.AbortGeneration != request.AbortHandoff.AbortGeneration ||
                        durable.SealEpoch != request.AbortHandoff.SealEpoch ||
                        durable.HandoffMarkerValue != request.AbortHandoff.HandoffMarkerValue ||
                        durable.ObjectUid != request.AbortHandoff.ObjectUid ||
                        durable.SavedResourceVersion != request.AbortHandoff.SavedResourceVersion)
                        return new PlatformPolicyApplySavedOperationResult(false, null, "policy_fence_conflict");
                    handoff = durable;
                }

                var currentRaw = await rawStore.GetRawAsync(request.Namespace, request.PolicyName, cancellationToken)
                    .ConfigureAwait(false);
                if (currentRaw is null)
                    return new PlatformPolicyApplySavedOperationResult(false, null, "policy_object_missing");

                string? expectedPriorAbortMarker = null;
                if (currentRaw.Value.TryGetProperty("metadata", out var metaEl) &&
                    metaEl.ValueKind == JsonValueKind.Object &&
                    metaEl.TryGetProperty("annotations", out var annEl) &&
                    annEl.ValueKind == JsonValueKind.Object &&
                    annEl.TryGetProperty(PlatformPolicyDocumentGuard.AbortHandoffAnnotation, out var priorEl) &&
                    priorEl.ValueKind == JsonValueKind.String)
                {
                    var priorMarker = priorEl.GetString();
                    if (proofStore is not null &&
                        !string.IsNullOrWhiteSpace(priorMarker) &&
                        await proofStore.IsKnownConvergedAbortMarkerAsync(
                            request.TargetId, priorMarker, cancellationToken).ConfigureAwait(false))
                    {
                        expectedPriorAbortMarker = priorMarker;
                    }
                }

                var markerBytes = PlatformPolicyDocumentGuard.BuildAndGuardAbortMarkerPut(
                    currentRaw.Value,
                    handoff.Namespace,
                    request.PolicyName,
                    handoff.ObjectUid,
                    handoff.SavedResourceVersion,
                    handoff.HandoffMarkerValue,
                    expectedPriorAbortMarker);

                await rawStore.PutRawMarkerAsync(
                    request.Namespace, request.PolicyName, markerBytes, cancellationToken).ConfigureAwait(false);
                return new PlatformPolicyApplySavedOperationResult(true, null, null);
            }
            catch (PlatformPolicyProofException exception)
            {
                return new PlatformPolicyApplySavedOperationResult(false, null, exception.Code);
            }
            catch (CiliumPolicyException exception)
            {
                return new PlatformPolicyApplySavedOperationResult(false, null, exception.Code);
            }
        }

        if (request.Kind == PlatformPolicySavedOperationKind.CommittedReconcile)
        {
            if (request.CommittedPolicy is null ||
                string.IsNullOrWhiteSpace(request.ExpectedObjectUid) ||
                string.IsNullOrWhiteSpace(request.ExpectedResourceVersion) ||
                request.SourceEpoch is not > 0 ||
                rawStore is null)
            {
                return new PlatformPolicyApplySavedOperationResult(false, null, "policy_readback_mismatch");
            }

            try
            {
                if (proofStore is null)
                    return new PlatformPolicyApplySavedOperationResult(false, null, "policy_fence_unavailable");

                var enrolled = await proofStore.ReadEnrolledTargetAsync(cancellationToken)
                    .ConfigureAwait(false);
                if (enrolled is null ||
                    !string.Equals(enrolled.TargetId, request.TargetId, StringComparison.Ordinal) ||
                    !string.Equals(enrolled.Namespace, request.Namespace, StringComparison.Ordinal))
                {
                    return new PlatformPolicyApplySavedOperationResult(false, null, "policy_fence_conflict");
                }

                var raw = await rawStore.GetRawAsync(request.Namespace, request.PolicyName, cancellationToken)
                    .ConfigureAwait(false);
                if (raw is null)
                    return new PlatformPolicyApplySavedOperationResult(false, null, "policy_object_missing");

                var baseline = JsonSerializer.Deserialize<CiliumNetworkPolicyDocument>(
                    raw.Value.GetRawText(), KubernetesCiliumPolicyResourceStore.WireJsonOptions);
                if (baseline is null ||
                    !string.Equals(baseline.Metadata.Uid, request.ExpectedObjectUid, StringComparison.Ordinal) ||
                    !string.Equals(baseline.Metadata.ResourceVersion, request.ExpectedResourceVersion, StringComparison.Ordinal))
                {
                    return new PlatformPolicyApplySavedOperationResult(false, null, "policy_readback_mismatch");
                }

                var status = await provider.ApplyCommittedAsync(
                    request.CommittedPolicy,
                    request.SourceEpoch.Value,
                    request.ExpectedObjectUid,
                    request.ExpectedResourceVersion,
                    cancellationToken).ConfigureAwait(false);
                var applied = status.State is PlatformEgressApplyState.Accepted or PlatformEgressApplyState.Enforced;
                return new PlatformPolicyApplySavedOperationResult(applied, status, applied ? null : status.Message);
            }
            catch (PlatformPolicyProofException exception)
            {
                return new PlatformPolicyApplySavedOperationResult(false, null, exception.Code);
            }
            catch (CiliumPolicyException exception)
            {
                return new PlatformPolicyApplySavedOperationResult(false, null, exception.Code);
            }
        }

        return new PlatformPolicyApplySavedOperationResult(false, null, "policy_fence_conflict");
    }
}

public static class PlatformPolicyPeerEndpoints
{
    public const string ReadEvidencePath = "/internal/platform-policy/reader/read";
    public const string ReadNamedPath = ReadEvidencePath;
    public const string ApplySavedOperationPath = "/internal/platform-policy/writer/apply-saved-operation";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public static IEndpointRouteBuilder MapPlatformPolicyReaderPeer(
        this IEndpointRouteBuilder endpoints,
        IPlatformPolicyReaderPeer readerPeer,
        Func<HttpContext, bool> authorizeWorkerPeer)
    {
        endpoints.MapPost(ReadEvidencePath, async (HttpContext context, CancellationToken ct) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            if (!authorizeWorkerPeer(context) || context.Request.Headers.ContainsKey("Authorization"))
                return Results.StatusCode(StatusCodes.Status403Forbidden);

            var request = await JsonSerializer.DeserializeAsync<PlatformPolicyReadPeerRequest>(
                context.Request.Body, JsonOptions, ct).ConfigureAwait(false);
            if (request is null ||
                (request.Evidence is null) == (request.Named is null))
                return Results.BadRequest(new { code = "policy_source_request_invalid" });

            var result = request.Evidence is not null
                ? new PlatformPolicyReadPeerResult(
                    await readerPeer.ReadEvidenceAsync(request.Evidence, ct).ConfigureAwait(false), null)
                : new PlatformPolicyReadPeerResult(
                    null, await readerPeer.ReadNamedRawAsync(request.Named!, ct).ConfigureAwait(false));
            return Results.Ok(result);
        });

        return endpoints;
    }

    public static IEndpointRouteBuilder MapPlatformPolicyWriterPeer(
        this IEndpointRouteBuilder endpoints,
        IPlatformPolicyWriterPeer writerPeer,
        Func<HttpContext, bool> authorizeWorkerPeer)
    {
        endpoints.MapPost(ApplySavedOperationPath, async (HttpContext context, CancellationToken ct) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            if (!authorizeWorkerPeer(context) || context.Request.Headers.ContainsKey("Authorization"))
                return Results.StatusCode(StatusCodes.Status403Forbidden);

            var request = await JsonSerializer.DeserializeAsync<PlatformPolicyApplySavedOperationRequest>(
                context.Request.Body, JsonOptions, ct).ConfigureAwait(false);
            if (request is null)
                return Results.BadRequest(new { code = "policy_source_request_invalid" });

            var result = await writerPeer.ApplySavedOperationAsync(request, ct).ConfigureAwait(false);
            return Results.Ok(result);
        });

        return endpoints;
    }
}

public sealed class HttpPlatformPolicyReaderPeer(HttpClient httpClient) : IPlatformPolicyReaderPeer
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public async Task<PlatformPolicyReadEvidenceResult> ReadEvidenceAsync(
        PlatformPolicyReadEvidenceRequest request,
        CancellationToken cancellationToken)
    {
        using var message = new HttpRequestMessage(HttpMethod.Post, PlatformPolicyPeerEndpoints.ReadEvidencePath)
        {
            Content = JsonContent.Create(new PlatformPolicyReadPeerRequest(request, null), options: JsonOptions),
        };
        using var response = await httpClient.SendAsync(message, cancellationToken).ConfigureAwait(false);
        if (EnvironmentHttpTransport.IsRedirect(response) || !response.IsSuccessStatusCode)
            throw new PlatformPolicyProofException("policy_inventory_unavailable", "Reader peer call failed.");
        var result = await response.Content.ReadFromJsonAsync<PlatformPolicyReadPeerResult>(
            JsonOptions, cancellationToken).ConfigureAwait(false);
        return result?.Evidence
            ?? throw new PlatformPolicyProofException("policy_inventory_unavailable", "Reader peer returned empty evidence.");
    }

    public async Task<PlatformPolicyReadNamedResult> ReadNamedRawAsync(
        PlatformPolicyReadNamedRequest request,
        CancellationToken cancellationToken)
    {
        using var message = new HttpRequestMessage(HttpMethod.Post, PlatformPolicyPeerEndpoints.ReadNamedPath)
        {
            Content = JsonContent.Create(new PlatformPolicyReadPeerRequest(null, request), options: JsonOptions),
        };
        using var response = await httpClient.SendAsync(message, cancellationToken).ConfigureAwait(false);
        if (EnvironmentHttpTransport.IsRedirect(response) || !response.IsSuccessStatusCode)
            throw new PlatformPolicyProofException("policy_inventory_unavailable", "Reader peer named read failed.");
        var result = await response.Content.ReadFromJsonAsync<PlatformPolicyReadPeerResult>(
            JsonOptions, cancellationToken).ConfigureAwait(false);
        return result?.Named
            ?? throw new PlatformPolicyProofException("policy_inventory_unavailable", "Reader peer returned empty named read.");
    }
}

public sealed class HttpPlatformPolicyWriterPeer(HttpClient httpClient) : IPlatformPolicyWriterPeer
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public async Task<PlatformPolicyApplySavedOperationResult> ApplySavedOperationAsync(
        PlatformPolicyApplySavedOperationRequest request,
        CancellationToken cancellationToken)
    {
        using var message = new HttpRequestMessage(HttpMethod.Post, PlatformPolicyPeerEndpoints.ApplySavedOperationPath)
        {
            Content = JsonContent.Create(request, options: JsonOptions),
        };
        using var response = await httpClient.SendAsync(message, cancellationToken).ConfigureAwait(false);
        if (EnvironmentHttpTransport.IsRedirect(response) || !response.IsSuccessStatusCode)
            throw new PlatformPolicyProofException("policy_fence_unavailable", "Writer peer call failed.");
        return await response.Content.ReadFromJsonAsync<PlatformPolicyApplySavedOperationResult>(JsonOptions, cancellationToken)
            .ConfigureAwait(false)
            ?? throw new PlatformPolicyProofException("policy_fence_unavailable", "Writer peer returned empty result.");
    }
}
