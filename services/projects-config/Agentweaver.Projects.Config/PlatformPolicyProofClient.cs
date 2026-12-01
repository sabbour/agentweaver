using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Agentweaver.Abstractions;
using Agentweaver.Identity;
using Agentweaver.Policy.Acs;

namespace Agentweaver.Projects.Config;

public sealed record PlatformPolicyProofTriggerRequest(
    Guid PreparationId,
    string PolicyId,
    long NextRevision,
    NativeAcsArtifact Artifact,
    string IdempotencyKey);

public sealed record PlatformPolicyProofTriggerClientResult(
    long RegistryRevision,
    Guid FreezeId,
    string TargetId,
    Guid ReceiptId,
    long SourceEpoch,
    bool Replayed);

public sealed record PlatformPolicyReconcileTriggerRequest(
    string PolicyId,
    long Revision,
    string ContentSha256,
    NativeAcsArtifact? Artifact,
    string? AdmissionCheckpoint);

public sealed record PlatformPolicyReconcileTriggerClientResult(
    string Outcome,
    string? Code,
    long? Generation,
    string? IntentHash,
    string? SourceHash,
    bool DriftCorrected);

public interface IPlatformPolicyProofClient
{
    Task<PlatformPolicyProofTriggerClientResult> ProvePreparationAsync(
        PlatformPolicyProofTriggerRequest request,
        CancellationToken cancellationToken);

    Task<PlatformPolicyReconcileTriggerClientResult> ReconcileCommittedAsync(
        PlatformPolicyReconcileTriggerRequest request,
        CancellationToken cancellationToken);
}

internal sealed class HttpPlatformPolicyProofClient(
    IHttpClientFactory httpClientFactory,
    RuntimeServiceTlsIdentity tlsIdentity) : IPlatformPolicyProofClient
{
    internal const string ChannelKey = "PlatformPolicyProof";
    internal const string SectionName = "ProjectsConfig:PlatformPolicyProof:Tls";
    private const int MaximumResponseBytes = 64 * 1024;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    public async Task<PlatformPolicyProofTriggerClientResult> ProvePreparationAsync(
        PlatformPolicyProofTriggerRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        return await PostInternalAsync<PlatformPolicyProofTriggerRequest, PlatformPolicyProofTriggerClientResult>(
            "/internal/egress/platform-policy/prove",
            request,
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<PlatformPolicyReconcileTriggerClientResult> ReconcileCommittedAsync(
        PlatformPolicyReconcileTriggerRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        return await PostInternalAsync<PlatformPolicyReconcileTriggerRequest, PlatformPolicyReconcileTriggerClientResult>(
            "/internal/egress/platform-policy/reconcile",
            request,
            cancellationToken).ConfigureAwait(false);
    }

    private async Task<TResponse> PostInternalAsync<TRequest, TResponse>(
        string route,
        TRequest payload,
        CancellationToken cancellationToken)
    {
        try
        {
            using var httpRequest = new HttpRequestMessage(
                HttpMethod.Post,
                new Uri(tlsIdentity.PeerOwnerAddress, route))
            {
                Content = JsonContent.Create(payload, options: Json),
            };
            using var response = await httpClientFactory
                .CreateClient(ChannelKey)
                .SendAsync(httpRequest, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);

            if ((int)response.StatusCode is >= 300 and < 400 ||
                response.Headers.CacheControl?.NoStore != true)
            {
                throw new ProjectConfigException(
                    "policy_fence_unavailable",
                    "Environment returned an invalid protocol response.",
                    StatusCodes.Status503ServiceUnavailable);
            }

            await response.Content.LoadIntoBufferAsync(MaximumResponseBytes, cancellationToken)
                .ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                var error = await TryReadErrorAsync(response.Content, cancellationToken).ConfigureAwait(false);
                var code = error?.Code ?? "policy_fence_unavailable";
                var message = error?.Message ?? "Environment Platform Policy proof failed.";
                throw response.StatusCode switch
                {
                    HttpStatusCode.BadRequest => ProjectConfigException.Invalid(code, message),
                    HttpStatusCode.Conflict => new ProjectConfigException(
                        code, message, StatusCodes.Status409Conflict),
                    HttpStatusCode.UnprocessableEntity => new ProjectConfigException(
                        code, message, StatusCodes.Status422UnprocessableEntity),
                    _ => new ProjectConfigException(
                        code, message, StatusCodes.Status503ServiceUnavailable),
                };
            }

            var result = await response.Content.ReadFromJsonAsync<TResponse>(Json, cancellationToken)
                .ConfigureAwait(false);
            if (result is null)
            {
                throw new ProjectConfigException(
                    "policy_fence_unavailable",
                    "Environment returned an empty proof response.",
                    StatusCodes.Status503ServiceUnavailable);
            }
            return result;
        }
        catch (ProjectConfigException)
        {
            throw;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (exception is HttpRequestException or JsonException or OperationCanceledException)
        {
            throw new ProjectConfigException(
                "policy_fence_unavailable",
                "Environment Platform Policy proof service is unavailable.",
                StatusCodes.Status503ServiceUnavailable);
        }
    }

    private static async Task<ProofErrorPayload?> TryReadErrorAsync(
        HttpContent content,
        CancellationToken cancellationToken)
    {
        try
        {
            return await content.ReadFromJsonAsync<ProofErrorPayload>(Json, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private sealed record ProofErrorPayload(string? Code, string? Message);
}
