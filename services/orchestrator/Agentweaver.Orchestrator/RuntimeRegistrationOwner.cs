using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;
using Agentweaver.Abstractions;
using Agentweaver.AgentRuntime;
using Agentweaver.Identity;
using Microsoft.AspNetCore.Authentication;
using OpenIddict.Abstractions;

namespace Agentweaver.Orchestrator;

/// <summary>
/// Configures the owner used to resolve environment bootstrap profiles.
/// </summary>
public sealed record RuntimeRegistrationOwnerOptions(Uri EnvironmentOwnerAddress);

/// <summary>
/// Identifies the requested environment and profile for a runtime registration.
/// </summary>
public sealed record RegisterRuntimeRequest(string EnvironmentId, string ProfileId);

/// <summary>
/// Reads profile resolution receipts and runtime bootstrap context from the environment owner.
/// </summary>
internal sealed class RuntimeEnvironmentContextClient(
    HttpClient client, RuntimeRegistrationOwnerOptions options)
{
    /// <summary>
    /// Resolves a source profile to the canonical profile ID for this runtime placement.
    /// </summary>
    /// <exception cref="RuntimeAuthorizationException">Thrown when the environment owner response is unavailable or invalid.</exception>
    public async Task<string> ResolveProfileIdAsync(
        RuntimeActorAuthorization actor,
        string projectId,
        string runId,
        string sessionId,
        string environmentId,
        string sourceProfileId,
        CancellationToken cancellationToken,
        Guid? checkpointRecoveryOperationId = null)
    {
        var path = $"/internal/projects/{Uri.EscapeDataString(projectId)}/runs/{Uri.EscapeDataString(runId)}" +
            $"/environments/{Uri.EscapeDataString(environmentId)}/coordination/sessions/{Uri.EscapeDataString(sessionId)}" +
            $"/runtime-bootstrap/profiles/{Uri.EscapeDataString(sourceProfileId)}/resolve";
        if (checkpointRecoveryOperationId is { } operationId)
            path += $"?checkpointRecoveryOperationId={operationId:D}";
        var receipt = await RuntimeOwnerHttpTransport.SendAsync<RuntimeBootstrapProfileResolveReceipt>(
            client, options.EnvironmentOwnerAddress, path,
            actor, new RuntimeBootstrapProfileResolveRequest(1), cancellationToken).ConfigureAwait(false);
        return receipt.ValidateFor(sourceProfileId).ProfileId;
    }

    /// <summary>
    /// Reads the bootstrap placement and owner context for a selected environment profile.
    /// </summary>
    public Task<EnvironmentRuntimeBootstrapContext> ReadAsync(
        RuntimeActorAuthorization actor, string projectId, string runId, string sessionId,
        string environmentId, string profileId, CancellationToken cancellationToken,
        Guid? checkpointRecoveryOperationId = null) =>
        RuntimeOwnerHttpTransport.SendAsync<EnvironmentRuntimeBootstrapContext>(
            client, options.EnvironmentOwnerAddress,
            $"/internal/projects/{Uri.EscapeDataString(projectId)}/runs/{Uri.EscapeDataString(runId)}" +
            $"/environments/{Uri.EscapeDataString(environmentId)}/coordination/sessions/{Uri.EscapeDataString(sessionId)}" +
            $"/runtime-bootstrap/profiles/{Uri.EscapeDataString(profileId)}" +
            (checkpointRecoveryOperationId is { } operationId
                ? $"?checkpointRecoveryOperationId={operationId:D}" : string.Empty),
            actor, null, cancellationToken);

    /// <summary>Reads the current owner-locked placement and its observed network generation.</summary>
    public Task<EnvironmentRuntimeReadinessContext> ReadReadinessAsync(
        RuntimeActorAuthorization actor, string projectId, string runId, string sessionId,
        string environmentId, string profileId, CancellationToken cancellationToken,
        Guid? checkpointRecoveryOperationId = null,
        bool includeRuntimeEndpoint = false,
        bool includeHostRoute = false)
    {
        var query = new List<string>(3);
        if (checkpointRecoveryOperationId is { } operationId)
            query.Add($"checkpointRecoveryOperationId={operationId:D}");
        if (includeRuntimeEndpoint)
            query.Add("includeRuntimeEndpoint=true");
        if (includeHostRoute)
            query.Add("includeHostRoute=true");
        var suffix = query.Count == 0 ? string.Empty : "?" + string.Join("&", query);
        return RuntimeOwnerHttpTransport.SendRuntimeRunStartAsync<EnvironmentRuntimeReadinessContext>(
            client, options.EnvironmentOwnerAddress,
            $"/internal/projects/{Uri.EscapeDataString(projectId)}/runs/{Uri.EscapeDataString(runId)}" +
            $"/environments/{Uri.EscapeDataString(environmentId)}/coordination/sessions/{Uri.EscapeDataString(sessionId)}" +
            $"/runtime-bootstrap/profiles/{Uri.EscapeDataString(profileId)}/readiness" +
            suffix,
            actor, null, cancellationToken);
    }

    private static readonly JsonSerializerOptions ReadinessJsonOptions = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 16,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };

    /// <summary>Relays the current Host readiness read through Environment's pinned Pod transport.</summary>
    public async Task<RuntimeHostReadinessReceipt> ReadHostReadinessAsync(
        HttpClient relayClient,
        RuntimeActorAuthorization actor,
        Guid runtimeInstanceId,
        long revision,
        string expectedPodUid,
        CancellationToken cancellationToken)
    {
        var owner = RuntimeOwnerHttpTransport.RequireOwnerAddress(options.EnvironmentOwnerAddress);
        var path = $"/internal/runtime/v1/readiness/{runtimeInstanceId:D}/{revision}" +
            $"?expectedPodUid={Uri.EscapeDataString(expectedPodUid)}";
        var endpoint = new Uri(owner, path);
        using var request = new HttpRequestMessage(HttpMethod.Get, endpoint);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", actor.Bearer.GetValue());
        request.Headers.CacheControl = new CacheControlHeaderValue { NoStore = true, NoCache = true };
        if (actor.TenantSelector is not null)
            request.Headers.Add("X-Agentweaver-Tenant", actor.TenantSelector);

        using var response = await relayClient.SendAsync(
            request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        if ((int)response.StatusCode is >= 300 and <= 399 ||
            response.RequestMessage?.RequestUri != endpoint)
            throw new RuntimeAuthorizationException("runtime_owner_redirect_rejected");
        if (response.Headers.CacheControl?.NoStore != true)
            throw new RuntimeAuthorizationException("runtime_owner_cache_contract_invalid");

        if (response.StatusCode == HttpStatusCode.Forbidden)
        {
            var code = await ReadErrorCodeAsync(response, cancellationToken).ConfigureAwait(false);
            if (code is "runtime_host_not_ready" or "runtime_placement_not_ready")
                throw new RuntimeAuthorizationException(code);
            if (!string.IsNullOrWhiteSpace(code) &&
                code is not ("runtime_owner_unavailable" or "runtime_owner_timeout"))
                throw new RuntimeAuthorizationException(code);
            throw new RuntimeAuthorizationException("runtime_owner_denied");
        }
        if (response.StatusCode == HttpStatusCode.Unauthorized)
            throw new RuntimeAuthorizationException("runtime_owner_denied");
        if (response.StatusCode == HttpStatusCode.Conflict)
            throw new RuntimeAuthorizationException("runtime_owner_binding_changed");
        if ((int)response.StatusCode >= 500)
        {
            var code = await ReadErrorCodeAsync(response, cancellationToken).ConfigureAwait(false);
            throw new RuntimeAuthorizationException(
                code is "runtime_owner_unavailable" or "runtime_owner_timeout"
                    ? code
                    : "runtime_owner_unavailable");
        }
        if (response.StatusCode != HttpStatusCode.OK)
            throw new RuntimeAuthorizationException("runtime_start_readiness_receipt_invalid");

        if (response.Content.Headers.ContentType?.MediaType != "application/json" ||
            response.Content.Headers.ContentLength is { } length &&
                (length <= 0 || length > SessionMaterialValidation.MaximumBytes))
            throw new RuntimeAuthorizationException("runtime_start_readiness_receipt_invalid");

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var bytes = new MemoryStream();
        var buffer = new byte[8192];
        int count;
        while ((count = await stream.ReadAsync(
                   buffer.AsMemory(0, (int)Math.Min(buffer.Length, SessionMaterialValidation.MaximumBytes - bytes.Length + 1)),
                   cancellationToken).ConfigureAwait(false)) != 0)
        {
            if (bytes.Length + count > SessionMaterialValidation.MaximumBytes)
                throw new RuntimeAuthorizationException("runtime_start_readiness_receipt_invalid");
            bytes.Write(buffer, 0, count);
        }

        try
        {
            return JsonSerializer.Deserialize<RuntimeHostReadinessReceipt>(
                    bytes.GetBuffer().AsSpan(0, (int)bytes.Length), ReadinessJsonOptions)
                ?? throw new RuntimeAuthorizationException("runtime_start_readiness_receipt_invalid");
        }
        catch (JsonException)
        {
            throw new RuntimeAuthorizationException("runtime_start_readiness_receipt_invalid");
        }
    }

    private static async Task<string?> ReadErrorCodeAsync(
        HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        const int maximumBytes = 4096;
        if (response.Content.Headers.ContentType?.MediaType != "application/json" ||
            response.Content.Headers.ContentLength is > maximumBytes)
            return null;
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var bytes = new MemoryStream();
        var buffer = new byte[1024];
        int count;
        while ((count = await stream.ReadAsync(
                   buffer.AsMemory(0, (int)Math.Min(buffer.Length, maximumBytes - bytes.Length + 1)),
                   cancellationToken).ConfigureAwait(false)) != 0)
        {
            if (bytes.Length + count > maximumBytes)
                return null;
            bytes.Write(buffer, 0, count);
        }
        try
        {
            using var document = JsonDocument.Parse(bytes.GetBuffer().AsMemory(0, (int)bytes.Length));
            return document.RootElement.ValueKind == JsonValueKind.Object &&
                document.RootElement.TryGetProperty("code", out var code) &&
                code.ValueKind == JsonValueKind.String
                ? code.GetString()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

/// <summary>
/// Creates and validates runtime registrations from current orchestrator, Projects, and environment-owner state.
/// Registration writes are bounded by repeated authority derivation to close changes across the owner calls.
/// </summary>
internal sealed class RuntimeRegistrationOwner(
    OrchestratorOptions options,
    ProjectsRunSelectionClient projects,
    CoordinationOwnerStore sessions,
    CoordinatorDecisionOwnerStore decisions,
    CoordinatorRunSelectionContextStore selectionContexts,
    PostgresMafCheckpointStore checkpoints,
    RuntimeRegistrationStore registrations,
    RuntimeEnvironmentContextClient environment,
    TimeProvider timeProvider)
{
    internal RuntimeEnvironmentContextClient EnvironmentClient => environment;
    private const int MaximumRegistrationCandidatesPerSession = 64;

    /// <summary>
    /// Resolves the profile, derives a current server-side binding, and registers it after authority revalidation.
    /// </summary>
    /// <exception cref="RuntimeAuthorizationException">Thrown when actor, selection, placement, registration, or expiry checks fail.</exception>
    public async Task<RuntimeRegistration> RegisterAsync(
        HttpContext context, string projectId, string runId, string sessionId,
        RegisterRuntimeRequest request, CancellationToken cancellationToken)
    {
        RuntimeContractValidation.ValidateIdentifier(request.EnvironmentId);
        RuntimeContractValidation.ValidateIdentifier(request.ProfileId);
        var resolvedRequest = request with
        {
            ProfileId = await ResolveProfileIdAsync(
                context, projectId, runId, sessionId, request, cancellationToken).ConfigureAwait(false)
        };
        var derived = await DeriveCurrentBindingAsync(
            context, projectId, runId, sessionId, resolvedRequest, cancellationToken).ConfigureAwait(false);
        var registration = await registrations.RegisterAsync(
            derived.Binding, derived.ExpiresAt, cancellationToken,
            async token =>
            {
                var current = await DeriveCurrentBindingAsync(
                    context, projectId, runId, sessionId, resolvedRequest, token).ConfigureAwait(false);
                RequireSame(derived, current);
            }).ConfigureAwait(false);
        var final = await DeriveCurrentBindingAsync(
            context, projectId, runId, sessionId, resolvedRequest, cancellationToken).ConfigureAwait(false);
        RequireSame(derived, final);
        return registration;
    }

    internal async Task<RuntimeRegistration> RegisterAsync(
        RuntimeActorAuthorization actor,
        RuntimeOwnerContext expectedOwner,
        string environmentId,
        string sourceProfileId,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(actor);
        ArgumentNullException.ThrowIfNull(expectedOwner);
        if (expectedOwner.ContractVersion != 1 ||
            expectedOwner.AgentId != CoordinationEndpoints.CoordinatorRuntimeAgentId ||
            expectedOwner.LogicalTurnOrdinal != 0 ||
            expectedOwner.ExecutionFence <= 0 ||
            !actor.Bearer.IsUsable())
            throw new RuntimeAuthorizationException("runtime_owner_context_stale");
        return await RegisterFirstStartCoreAsync(
            actor, expectedOwner, environmentId, sourceProfileId, cancellationToken).ConfigureAwait(false);
    }

    internal async Task<RuntimeRegistration> RegisterChildStartAsync(
        RuntimeActorAuthorization actor,
        RuntimeOwnerContext expectedOwner,
        string environmentId,
        string sourceProfileId,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(actor);
        ArgumentNullException.ThrowIfNull(expectedOwner);
        if (expectedOwner.ContractVersion != 1 ||
            expectedOwner.AgentId == CoordinationEndpoints.CoordinatorRuntimeAgentId ||
            expectedOwner.LogicalTurnOrdinal < 1 ||
            string.IsNullOrWhiteSpace(expectedOwner.WorkflowStepId) ||
            expectedOwner.ExecutionFence <= 0 ||
            !actor.Bearer.IsUsable())
            throw new RuntimeAuthorizationException("runtime_owner_context_stale");
        return await RegisterFirstStartCoreAsync(
            actor, expectedOwner, environmentId, sourceProfileId, cancellationToken).ConfigureAwait(false);
    }

    private async Task<RuntimeRegistration> RegisterFirstStartCoreAsync(
        RuntimeActorAuthorization actor,
        RuntimeOwnerContext expectedOwner,
        string environmentId,
        string sourceProfileId,
        CancellationToken cancellationToken)
    {
        RuntimeContractValidation.ValidateIdentifier(environmentId);
        RuntimeContractValidation.ValidateIdentifier(sourceProfileId);
        var request = new RegisterRuntimeRequest(environmentId,
            await environment.ResolveProfileIdAsync(
                actor, expectedOwner.ProjectId, expectedOwner.RunId, expectedOwner.SessionId,
                environmentId, sourceProfileId, cancellationToken).ConfigureAwait(false));
        var derived = await DeriveCurrentBindingAsync(
            actor, expectedOwner, request, cancellationToken).ConfigureAwait(false);
        var registration = await registrations.RegisterAsync(
            derived.Binding, derived.ExpiresAt, cancellationToken,
            async token =>
            {
                var current = await DeriveCurrentBindingAsync(
                    actor, expectedOwner, request, token).ConfigureAwait(false);
                RequireSame(derived, current);
            }).ConfigureAwait(false);
        var final = await DeriveCurrentBindingAsync(
            actor, expectedOwner, request, cancellationToken).ConfigureAwait(false);
        RequireSame(derived, final);
        return registration;
    }

    /// <summary>
    /// Revokes a registration after the environment placement has been released.
    /// </summary>
    /// <exception cref="RuntimeAuthorizationException">Thrown when the expected registration is invalid or stale.</exception>
    internal async Task<RuntimeRegistration> RevokeAfterPlacementReleaseAsync(
        RuntimeRegistration expected,
        CancellationToken cancellationToken)
    {
        RuntimeContractValidation.Validate(expected);
        if (expected.State != RuntimeRegistrationState.Active ||
            expected.Revision == long.MaxValue)
            throw new RuntimeAuthorizationException("runtime_registration_stale");

        return await registrations.RevokeAsync(
            expected.RuntimeInstanceId, expected.Revision, cancellationToken).ConfigureAwait(false);
    }

    internal Task<RuntimeRegistration?> ReadAsync(
        Guid runtimeInstanceId,
        CancellationToken cancellationToken) =>
        registrations.ReadAsync(runtimeInstanceId, cancellationToken);

    internal async Task<IReadOnlyList<RuntimeRegistration>> ReadCleanupCandidatesAsync(
        string projectId,
        string runId,
        string sessionId,
        CancellationToken cancellationToken)
    {
        var candidates = new List<RuntimeRegistration>();
        Guid? after = null;
        while (true)
        {
            var ids = await registrations.ReadCandidateRuntimeIdsPageAsync(
                projectId, runId, sessionId, after, RuntimeRegistrationStore.MaximumCandidateIdPageSize,
                cancellationToken).ConfigureAwait(false);
            if (candidates.Count + ids.Count > MaximumRegistrationCandidatesPerSession)
                throw new RuntimeAuthorizationException("runtime_registration_candidate_limit_exceeded");
            foreach (var id in ids)
            {
                var candidate = await registrations.ReadAsync(id, cancellationToken).ConfigureAwait(false);
                if (candidate is not null)
                    candidates.Add(candidate);
            }
            if (ids.Count < RuntimeRegistrationStore.MaximumCandidateIdPageSize)
                return candidates;
            after = ids[^1];
        }
    }

    /// <summary>
    /// Replaces a released registration after resume, requiring the execution fence to advance exactly once.
    /// </summary>
    /// <exception cref="RuntimeAuthorizationException">Thrown when the released registration or replacement binding is stale.</exception>
    internal async Task<RuntimeRegistration> ReplaceAfterResumeFenceAsync(
        HttpContext context,
        RuntimeRegistration releasedRegistration,
        Guid operationId,
        string projectId,
        string runId,
        string sessionId,
        RegisterRuntimeRequest request,
        CancellationToken cancellationToken,
        CheckpointRecoveryRegistrationAuthorization? checkpointRecoveryRegistration = null)
    {
        RuntimeContractValidation.Validate(releasedRegistration);
        if (operationId == Guid.Empty ||
            releasedRegistration.State != RuntimeRegistrationState.Active ||
            releasedRegistration.Revision == long.MaxValue ||
            releasedRegistration.Binding.ExecutionFence == long.MaxValue ||
            releasedRegistration.Binding.ProjectId != projectId ||
            releasedRegistration.Binding.RunId != runId ||
            releasedRegistration.Binding.SessionId != sessionId)
            throw new RuntimeAuthorizationException("runtime_registration_stale");

        var expectedExecutionFence = checked(releasedRegistration.Binding.ExecutionFence + 1);
        var resolvedRequest = request with
        {
            ProfileId = await ResolveProfileIdAsync(
                context, projectId, runId, sessionId, request, cancellationToken,
                checkpointRecoveryRegistration).ConfigureAwait(false)
        };
        var derived = await DeriveCurrentBindingAsync(
            context, projectId, runId, sessionId, resolvedRequest, cancellationToken,
            checkpointRecoveryRegistration: checkpointRecoveryRegistration).ConfigureAwait(false);
        RequireNextFenceReplacement(releasedRegistration, derived.Binding, expectedExecutionFence);
        var replacement = await registrations.ReplaceAsync(
            releasedRegistration, operationId, derived.Binding, derived.ExpiresAt, cancellationToken,
            async token =>
            {
                var current = await DeriveCurrentBindingAsync(
                    context, projectId, runId, sessionId, resolvedRequest, token,
                    checkpointRecoveryRegistration: checkpointRecoveryRegistration).ConfigureAwait(false);
                RequireSame(derived, current);
            }).ConfigureAwait(false);
        var final = await DeriveCurrentBindingAsync(
            context, projectId, runId, sessionId, resolvedRequest, cancellationToken,
            checkpointRecoveryRegistration: checkpointRecoveryRegistration).ConfigureAwait(false);
        RequireSame(derived, final);
        return replacement;
    }

    internal async Task<RuntimeRegistration> ReplaceAfterCheckpointRecoveryFenceAsync(
        HttpContext context,
        CheckpointRecoveryRegistrationAuthorization authorization,
        string projectId,
        string runId,
        string sessionId,
        CancellationToken cancellationToken)
    {
        var previousRuntimeInstanceId = authorization.Member?.PreviousRuntimeInstanceId
            ?? authorization.Status.PreviousRuntimeInstanceId;
        var previousRegistrationRevision = authorization.Member?.PreviousRegistrationRevision
            ?? authorization.Status.PreviousRegistrationRevision;
        if (previousRuntimeInstanceId == Guid.Empty || previousRegistrationRevision < 1 ||
            authorization.Member is { } member && member.SessionId != sessionId)
            throw new RuntimeAuthorizationException("checkpoint_recovery_registration_stale");
        var current = await registrations.ReadAsync(
            previousRuntimeInstanceId, cancellationToken).ConfigureAwait(false)
            ?? throw new RuntimeAuthorizationException("runtime_registration_unknown");
        var released = RestoreReleasedRegistrationForRecovery(
            current, previousRegistrationRevision);
        return await ReplaceAfterResumeFenceAsync(
            context,
            released,
            authorization.OperationId,
            projectId,
            runId,
            sessionId,
            new(released.Binding.EnvironmentId, released.Binding.ProfileId),
            cancellationToken,
            authorization).ConfigureAwait(false);
    }

    internal async Task<RuntimeRegistration> ReadSavedRegistrationForCheckpointRecoveryAsync(
        CoordinationActor actor,
        string projectId,
        string runId,
        string sessionId,
        Guid operationId,
        Guid runtimeInstanceId,
        CancellationToken cancellationToken)
    {
        var authorization = await sessions.ReadCheckpointRecoveryRegistrationAuthorizationAsync(
            actor, projectId, runId, sessionId, operationId, cancellationToken).ConfigureAwait(false);
        if (authorization.Member is not { } member ||
            member.SessionId != sessionId ||
            member.PreviousRuntimeInstanceId != runtimeInstanceId)
            throw new RuntimeAuthorizationException("checkpoint_recovery_registration_stale");
        var registration = await registrations.ReadAsync(runtimeInstanceId, cancellationToken)
            .ConfigureAwait(false)
            ?? throw new RuntimeAuthorizationException("runtime_registration_unknown");
        if (registration.State != RuntimeRegistrationState.Active ||
            registration.Revision != member.PreviousRegistrationRevision ||
            registration.Binding.ProjectId != projectId ||
            registration.Binding.RunId != runId ||
            registration.Binding.SessionId != sessionId ||
            registration.Binding.ExecutionFence != member.SourceExecutionFence)
            throw new RuntimeAuthorizationException("checkpoint_recovery_registration_stale");
        return registration;
    }

    internal static RuntimeRegistration RestoreReleasedRegistrationForRecovery(
        RuntimeRegistration current, long previousRegistrationRevision)
    {
        if (previousRegistrationRevision < 1 || previousRegistrationRevision == long.MaxValue)
            throw new RuntimeAuthorizationException("runtime_registration_stale");
        return current switch
        {
            { State: RuntimeRegistrationState.Active } registration
                when registration.Revision == previousRegistrationRevision => registration,
            { State: RuntimeRegistrationState.Revoked } registration
                when registration.Revision == previousRegistrationRevision + 1 =>
                registration with
                {
                    Revision = previousRegistrationRevision,
                    State = RuntimeRegistrationState.Active
                },
            _ => throw new RuntimeAuthorizationException("runtime_registration_stale")
        };
    }

    internal async Task<RuntimeRegistration> ReplaceOrdinaryAsync(
        RuntimeActorAuthorization actor,
        RuntimeRegistration releasedRegistration,
        Guid operationId,
        RuntimeOwnerContext owner,
        string environmentId,
        string sourceProfileId,
        CancellationToken cancellationToken)
    {
        RuntimeContractValidation.Validate(releasedRegistration);
        if (operationId == Guid.Empty ||
            releasedRegistration.State != RuntimeRegistrationState.Active ||
            releasedRegistration.Revision == long.MaxValue ||
            releasedRegistration.Binding.ProjectId != owner.ProjectId ||
            releasedRegistration.Binding.RunId != owner.RunId ||
            releasedRegistration.Binding.SessionId != owner.SessionId ||
            releasedRegistration.Binding.ExecutionFence != owner.ExecutionFence)
            throw new RuntimeAuthorizationException("runtime_registration_stale");

        var profileId = await environment.ResolveProfileIdAsync(
            actor, owner.ProjectId, owner.RunId, owner.SessionId,
            environmentId, sourceProfileId, cancellationToken).ConfigureAwait(false);
        var request = new RegisterRuntimeRequest(environmentId, profileId);
        var derived = await DeriveCurrentBindingAsync(
            actor, owner, request, cancellationToken).ConfigureAwait(false);
        RequireOrdinaryReplacement(releasedRegistration.Binding, owner, derived.Binding);
        var replacement = await registrations.ReplaceAsync(
            releasedRegistration, operationId, derived.Binding, derived.ExpiresAt, cancellationToken,
            async token =>
            {
                var current = await DeriveCurrentBindingAsync(
                    actor, owner, request, token).ConfigureAwait(false);
                RequireSame(derived, current);
                RequireOrdinaryReplacement(releasedRegistration.Binding, owner, current.Binding);
            }).ConfigureAwait(false);
        var final = await DeriveCurrentBindingAsync(
            actor, owner, request, cancellationToken).ConfigureAwait(false);
        RequireSame(derived, final);
        RequireOrdinaryReplacement(releasedRegistration.Binding, owner, final.Binding);
        return replacement;
    }

    /// <summary>
    /// Reads the current registration after rederiving and validating its owner binding.
    /// </summary>
    public async Task<RuntimeRegistration> ReadCurrentAsync(
        HttpContext context, Guid runtimeInstanceId, CancellationToken cancellationToken) =>
        await ExecuteCurrentAsync(context, runtimeInstanceId,
            (current, _) => Task.FromResult(current), cancellationToken).ConfigureAwait(false);

    internal async Task<RuntimeRegistration> ReadCurrentForCheckpointRecoveryAsync(
        HttpContext context, Guid runtimeInstanceId, Guid operationId, CancellationToken cancellationToken)
        => await ExecuteCurrentForCheckpointRecoveryAsync(
            context, runtimeInstanceId, operationId,
            (registration, _) => Task.FromResult(registration), cancellationToken).ConfigureAwait(false);

    internal async Task<T> ExecuteCurrentForCheckpointRecoveryAsync<T>(
        HttpContext context,
        Guid runtimeInstanceId,
        Guid operationId,
        Func<RuntimeRegistration, CancellationToken, Task<T>> action,
        CancellationToken cancellationToken)
    {
        if (operationId == Guid.Empty)
            throw new RuntimeAuthorizationException("checkpoint_recovery_registration_stale");
        var current = await registrations.ReadAsync(runtimeInstanceId, cancellationToken).ConfigureAwait(false)
            ?? throw new RuntimeAuthorizationException("runtime_registration_unknown");
        var binding = current.Binding;
        var actor = CoordinationIdentity.RequireActor(context.User, options.Issuer);
        var authorization = await sessions.ReadCheckpointRecoveryRegistrationAuthorizationAsync(
            actor, binding.ProjectId, binding.RunId, binding.SessionId, operationId, cancellationToken)
            .ConfigureAwait(false);
        return await ExecuteCurrentAsync(
            context, runtimeInstanceId, action, cancellationToken, authorization).ConfigureAwait(false);
    }

    /// <summary>
    /// Finds the single current registration for a session from bounded candidate pages.
    /// </summary>
    /// <exception cref="CoordinationException">Thrown when no unique current registration can be identified or owner state changes.</exception>
    public Task<RuntimeRegistration> ReadCurrentForSessionAsync(
        HttpContext context,
        string projectId,
        string runId,
        string sessionId,
        CancellationToken cancellationToken) =>
        ReadCurrentForSessionCoreAsync(
            context,
            projectId,
            runId,
            sessionId,
            (_, runtimeInstanceId, token) => ExecuteCurrentAsync(
                context, runtimeInstanceId, (current, _) => Task.FromResult(current), token),
            cancellationToken);

    internal Task<RuntimeRegistration> ReadCurrentForSessionAsync(
        HttpContext context,
        RuntimeActorAuthorization runtimeActor,
        string projectId,
        string runId,
        string sessionId,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(runtimeActor);
        if (!runtimeActor.Bearer.IsUsable())
            throw new RuntimeAuthorizationException("runtime_actor_expired");
        return ReadCurrentForSessionCoreAsync(
            context,
            projectId,
            runId,
            sessionId,
            (authorizedOwner, runtimeInstanceId, token) =>
            {
                if (runtimeActor.TenantSelector is not null &&
                    !string.Equals(runtimeActor.TenantSelector, authorizedOwner.TenantId, StringComparison.Ordinal))
                    throw new RuntimeAuthorizationException("runtime_owner_context_stale");
                return ExecuteCurrentAsync(
                    runtimeActor,
                    authorizedOwner,
                    runtimeInstanceId,
                    (current, _) => Task.FromResult(current),
                    token);
            },
            cancellationToken);
    }

    private async Task<RuntimeRegistration> ReadCurrentForSessionCoreAsync(
        HttpContext context,
        string projectId,
        string runId,
        string sessionId,
        Func<RuntimeOwnerContext, Guid, CancellationToken, Task<RuntimeRegistration>> readCandidateAsync,
        CancellationToken cancellationToken)
    {
        var authorizedOwner = await ReadOwnerAsync(
            context, projectId, runId, sessionId, cancellationToken).ConfigureAwait(false);
        var candidateIds = new List<Guid>();
        Guid? afterRuntimeInstanceId = null;
        while (true)
        {
            var page = await registrations.ReadCandidateRuntimeIdsPageAsync(
                authorizedOwner.ProjectId,
                authorizedOwner.RunId,
                authorizedOwner.SessionId,
                afterRuntimeInstanceId,
                RuntimeRegistrationStore.MaximumCandidateIdPageSize,
                cancellationToken).ConfigureAwait(false);
            if (candidateIds.Count + page.Count > MaximumRegistrationCandidatesPerSession)
                throw new CoordinationException(
                    "runtime_registration_candidate_limit_exceeded", StatusCodes.Status409Conflict);
            candidateIds.AddRange(page);
            if (page.Count < RuntimeRegistrationStore.MaximumCandidateIdPageSize)
                break;
            afterRuntimeInstanceId = page[^1];
        }

        var currentMatches = new List<RuntimeRegistration>();
        foreach (var runtimeInstanceId in candidateIds)
        {
            try
            {
                currentMatches.Add(await readCandidateAsync(
                    authorizedOwner, runtimeInstanceId, cancellationToken).ConfigureAwait(false));
            }
            catch (RuntimeAuthorizationException exception) when (IsStaleCandidate(exception))
            {
                // Historical registrations are expected; other authorization failures must still surface.
            }
        }

        if (!RuntimeContractValidation.SameOwnerContext(
                await ReadOwnerAsync(context, projectId, runId, sessionId, cancellationToken)
                    .ConfigureAwait(false),
                authorizedOwner))
            throw new CoordinationException("runtime_owner_context_stale", StatusCodes.Status409Conflict);
        if (currentMatches.Count == 0)
            throw new CoordinationException(
                "runtime_registration_unavailable", StatusCodes.Status409Conflict);
        if (currentMatches.Count > 1)
            throw new CoordinationException(
                "runtime_registration_ambiguous", StatusCodes.Status409Conflict);

        try
        {
            // Revalidate the sole match after scanning; another registration may have replaced it.
            var selected = await readCandidateAsync(
                authorizedOwner,
                currentMatches[0].RuntimeInstanceId,
                cancellationToken).ConfigureAwait(false);
            if (!RuntimeContractValidation.SameOwnerContext(
                    await ReadOwnerAsync(context, projectId, runId, sessionId, cancellationToken)
                        .ConfigureAwait(false),
                    authorizedOwner))
                throw new CoordinationException("runtime_owner_context_stale", StatusCodes.Status409Conflict);
            return selected;
        }
        catch (RuntimeAuthorizationException exception) when (IsStaleCandidate(exception))
        {
            throw new CoordinationException(
                "runtime_registration_unavailable", StatusCodes.Status409Conflict);
        }
    }

    internal async Task<T> ExecuteCurrentAsync<T>(
        RuntimeActorAuthorization actor,
        RuntimeOwnerContext expectedOwner,
        Guid runtimeInstanceId,
        Func<RuntimeRegistration, CancellationToken, Task<T>> action,
        CancellationToken cancellationToken)
    {
        T result = default!;
        var registration = await registrations.ReadAsync(
            runtimeInstanceId, cancellationToken, async (current, token) =>
            {
                RequireActive(current);
                var binding = current.Binding;
                var request = new RegisterRuntimeRequest(binding.EnvironmentId, binding.ProfileId);
                var derived = await DeriveCurrentBindingAsync(
                    actor, expectedOwner, request, token,
                    requireMatchingOwnerSnapshot: false).ConfigureAwait(false);
                RequireRegistrationMatches(current, derived);
                result = await action(current, token).ConfigureAwait(false);
            }).ConfigureAwait(false)
            ?? throw new RuntimeAuthorizationException("runtime_registration_unknown");
        RequireActive(registration);
        return result;
    }

    /// <summary>
    /// Reads a registration under its current database lock and executes an action only after binding revalidation.
    /// </summary>
    /// <exception cref="RuntimeAuthorizationException">Thrown when the registration is unknown, inactive, expired, or stale.</exception>
    internal async Task<T> ExecuteCurrentAsync<T>(
        HttpContext context, Guid runtimeInstanceId,
        Func<RuntimeRegistration, CancellationToken, Task<T>> action,
        CancellationToken cancellationToken,
        CheckpointRecoveryRegistrationAuthorization? checkpointRecoveryRegistration = null)
    {
        T result = default!;
        var registration = await registrations.ReadAsync(
            runtimeInstanceId, cancellationToken, async (current, token) =>
            {
                RequireActive(current);
                var binding = current.Binding;
                var request = new RegisterRuntimeRequest(binding.EnvironmentId, binding.ProfileId);
                var derived = await DeriveCurrentBindingAsync(
                    context, binding.ProjectId, binding.RunId, binding.SessionId, request, token,
                    requireInitialOwnerSnapshot: false,
                    checkpointRecoveryRegistration: checkpointRecoveryRegistration).ConfigureAwait(false);
                RequireRegistrationMatches(current, derived);
                result = await action(current, token).ConfigureAwait(false);
            }).ConfigureAwait(false)
            ?? throw new RuntimeAuthorizationException("runtime_registration_unknown");
        RequireActive(registration);
        return result;
    }

    /// <summary>
    /// Derives the runtime binding from authenticated caller, owner context, current placement, and accepted selection.
    /// </summary>
    /// <exception cref="RuntimeAuthorizationException">Thrown when caller credentials or owner/placement evidence is invalid.</exception>
    private async Task<DerivedBinding> DeriveCurrentBindingAsync(
        HttpContext context, string projectId, string runId, string sessionId,
        RegisterRuntimeRequest request, CancellationToken cancellationToken,
        bool requireInitialOwnerSnapshot = true,
        CheckpointRecoveryRegistrationAuthorization? checkpointRecoveryRegistration = null)
    {
        var firstOwner = requireInitialOwnerSnapshot
            ? await ReadOwnerAsync(
                context, projectId, runId, sessionId, cancellationToken, checkpointRecoveryRegistration)
                .ConfigureAwait(false)
            : null;
        var authenticated = await context.AuthenticateAsync().ConfigureAwait(false);
        var expiresAt = context.User.GetExpirationDate() ?? authenticated.Properties?.ExpiresUtc;
        if (!authenticated.Succeeded || expiresAt is null || expiresAt <= timeProvider.GetUtcNow())
            throw new RuntimeAuthorizationException("runtime_actor_expired");
        var credential = new SecretCredential(
            CoordinationIdentity.RequireBearer(context).Parameter!, expiresAt.Value, timeProvider);
        try
        {
            var actor = new RuntimeActorAuthorization(
                credential, CoordinationIdentity.ReadTenantSelector(context));
            var placement = await environment.ReadAsync(
                actor, projectId, runId, sessionId, request.EnvironmentId, request.ProfileId, cancellationToken,
                checkpointRecoveryRegistration?.OperationId)
                .ConfigureAwait(false);
            var owner = placement.RuntimeOwnerContext
                ?? throw new RuntimeAuthorizationException("runtime_owner_context_unavailable");
            var actorIdentity = CoordinationIdentity.RequireActor(context.User, options.Issuer);
            if (owner.ActorIssuer != actorIdentity.Issuer || owner.ActorId != actorIdentity.Subject ||
                owner.ProjectId != projectId || owner.RunId != runId || owner.SessionId != sessionId)
                throw new RuntimeAuthorizationException("runtime_owner_context_stale");
            if ((firstOwner is not null && !RuntimeContractValidation.SameOwnerContext(owner, firstOwner)) ||
                !credential.IsUsable())
                throw new RuntimeAuthorizationException("runtime_owner_context_stale");
            ValidatePlacement(owner, request, placement);
            return CreateDerivedBinding(owner, placement);
        }

        finally
        {
            credential.Invalidate();
        }
    }

    private async Task<DerivedBinding> DeriveCurrentBindingAsync(
        RuntimeActorAuthorization actor,
        RuntimeOwnerContext expectedOwner,
        RegisterRuntimeRequest request,
        CancellationToken cancellationToken,
        CheckpointRecoveryRegistrationAuthorization? checkpointRecoveryRegistration = null,
        bool requireMatchingOwnerSnapshot = true)
    {
        if (!actor.Bearer.IsUsable())
            throw new RuntimeAuthorizationException("runtime_actor_expired");
        var placement = await environment.ReadAsync(
            actor, expectedOwner.ProjectId, expectedOwner.RunId, expectedOwner.SessionId,
            request.EnvironmentId, request.ProfileId, cancellationToken).ConfigureAwait(false);
        var owner = placement.RuntimeOwnerContext
            ?? throw new RuntimeAuthorizationException("runtime_owner_context_unavailable");
        var ownerMatches = requireMatchingOwnerSnapshot
            ? RuntimeContractValidation.SameOwnerContext(owner, expectedOwner)
            : owner.ActorIssuer == expectedOwner.ActorIssuer &&
              owner.ActorId == expectedOwner.ActorId &&
              owner.TenantId == expectedOwner.TenantId &&
              owner.ProjectId == expectedOwner.ProjectId &&
              owner.RunId == expectedOwner.RunId &&
              owner.SessionId == expectedOwner.SessionId &&
              owner.ExecutionFence == expectedOwner.ExecutionFence &&
              owner.AcceptedSelectionHash == expectedOwner.AcceptedSelectionHash;
        if (!ownerMatches || !actor.Bearer.IsUsable())
            throw new RuntimeAuthorizationException("runtime_owner_context_stale");
        ValidatePlacement(owner, request, placement);
        return CreateDerivedBinding(owner, placement);
    }

    private DerivedBinding CreateDerivedBinding(
        RuntimeOwnerContext owner, EnvironmentRuntimeBootstrapContext placement)
    {
        var binding = new RuntimeBinding(
            owner.ActorIssuer, owner.ActorId, owner.TenantId, owner.ProjectId, owner.RunId, owner.SessionId,
            owner.AgentId, owner.TurnId, owner.ProjectRevision, owner.ProjectConfigurationRevision,
            owner.PlatformRuntimeRevision, owner.ContextRevision, owner.AcceptedSelectionHash,
            owner.ExecutionFence, placement.EnvironmentId, placement.Resource.ResourceId,
            placement.Resource.Generation, placement.ProfileId,
            placement.ConfigureEndpoint, placement.ObservationEndpoint)
        {
            WorkflowStepId = owner.WorkflowStepId,
            ModelSelectionReference = owner.ModelSelectionReference,
            ModelCredentialReference = owner.ModelCredentialReference,
            ModelCredentialIdentity = owner.ModelCredentialIdentity,
            ModelSourceMode = owner.ModelSourceMode,
            ReasoningEffort = owner.ReasoningEffort,
            ModelBindingPin = owner.ModelBindingPin,
            ProviderBindingRevision = owner.ProviderBindingRevision,
            RuntimeRateCardAdmission = owner.RuntimeRateCardAdmission,
            ModelConnectionId = owner.ModelConnectionId,
            ModelConnectionScope = owner.ModelConnectionScope,
            MaxModelTurns = owner.MaxModelTurns,
            MaxToolCalls = owner.MaxToolCalls,
            MaxPromptTokens = owner.MaxPromptTokens,
            MaxRevisionAttempts = owner.MaxRevisionAttempts,
            CopilotSoftCreditLimit = owner.CopilotSoftCreditLimit,
            CopilotHardCreditLimit = owner.CopilotHardCreditLimit,
            PlacementProviderId = placement.Resource.ProviderId,
            EnvironmentLifecycleGeneration = placement.LifecycleGeneration,
            EnvironmentLeaseRevision = placement.LeaseRevision,
            EnvironmentCurrentFencingGeneration = placement.CurrentFencingGeneration,
            EnvironmentProviderFencingGeneration = placement.ProviderFencingGeneration,
            Image = placement.Image
        };
        // PostgreSQL timestamps have microsecond precision; compare using the stored precision.
        var expiry = new DateTimeOffset(
            placement.LeaseExpiresAt.UtcTicks - placement.LeaseExpiresAt.UtcTicks % 10, TimeSpan.Zero);
        return new(binding, expiry);
    }

    /// <summary>
    /// Resolves the environment profile using a short-lived credential derived from the authenticated request.
    /// </summary>
    private async Task<string> ResolveProfileIdAsync(
        HttpContext context,
        string projectId,
        string runId,
        string sessionId,
        RegisterRuntimeRequest request,
        CancellationToken cancellationToken,
        CheckpointRecoveryRegistrationAuthorization? checkpointRecoveryRegistration = null)
    {
        var authenticated = await context.AuthenticateAsync().ConfigureAwait(false);
        var expiresAt = context.User.GetExpirationDate() ?? authenticated.Properties?.ExpiresUtc;
        if (!authenticated.Succeeded || expiresAt is null || expiresAt <= timeProvider.GetUtcNow())
            throw new RuntimeAuthorizationException("runtime_actor_expired");
        var credential = new SecretCredential(
            CoordinationIdentity.RequireBearer(context).Parameter!, expiresAt.Value, timeProvider);
        try
        {
            var actor = new RuntimeActorAuthorization(
                credential, CoordinationIdentity.ReadTenantSelector(context));
            return await environment.ResolveProfileIdAsync(
                actor, projectId, runId, sessionId, request.EnvironmentId, request.ProfileId, cancellationToken,
                checkpointRecoveryRegistration?.OperationId)
                .ConfigureAwait(false);
        }
        finally
        {
            credential.Invalidate();
        }
    }

    /// <summary>
    /// Reads the current orchestrator owner context for a session.
    /// </summary>
    private Task<RuntimeOwnerContext> ReadOwnerAsync(
        HttpContext context,
        string projectId,
        string runId,
        string sessionId,
        CancellationToken cancellationToken,
        CheckpointRecoveryRegistrationAuthorization? checkpointRecoveryRegistration = null) =>
        CoordinationEndpoints.ReadRuntimeOwnerContextCoreAsync(
            projectId, runId, sessionId, context, options, projects, sessions, decisions,
            selectionContexts, checkpoints, cancellationToken, allowCoordinatorRoot: true,
            checkpointRecoveryRegistration: checkpointRecoveryRegistration);

    /// <summary>
    /// Validates the environment owner's bootstrap response and placement against the requested owner context.
    /// </summary>
    /// <exception cref="RuntimeAuthorizationException">Thrown when placement identity, lease, fencing, resource, or endpoint evidence is invalid.</exception>
    private void ValidatePlacement(
        RuntimeOwnerContext owner, RegisterRuntimeRequest request, EnvironmentRuntimeBootstrapContext placement)
    {
        if (placement.ContractVersion != 1 || placement.TenantId != owner.TenantId ||
            placement.ProjectId != owner.ProjectId || placement.RunId != owner.RunId ||
            placement.EnvironmentId != request.EnvironmentId || placement.ProfileId != request.ProfileId ||
            placement.LifecycleGeneration <= 0 || placement.LeaseRevision <= 0 ||
            placement.CurrentFencingGeneration <= 0 ||
            placement.CurrentFencingGeneration != placement.ProviderFencingGeneration ||
            placement.LeaseExpiresAt <= timeProvider.GetUtcNow() ||
            placement.Resource is not { Seam: ProviderSeam.Sandbox, Generation: > 0 } ||
            !RuntimeContractValidation.IsHttpsEndpoint(placement.ConfigureEndpoint) ||
            !RuntimeContractValidation.IsHttpsEndpoint(placement.ObservationEndpoint))
            throw new RuntimeAuthorizationException("runtime_placement_invalid");
        RuntimeContractValidation.ValidateIdentifier(placement.Resource.ProviderId);
        RuntimeContractValidation.ValidateIdentifier(placement.Resource.ResourceId);
        if (placement.Endpoint is null || placement.Placement is null)
            throw new RuntimeAuthorizationException("runtime_placement_invalid");
        placement.Endpoint.Validate();
        placement.Placement.Validate();
    }

    /// <summary>
    /// Rejects authority drift between the initially derived binding and its later revalidation.
    /// </summary>
    private static void RequireSame(DerivedBinding expected, DerivedBinding current)
    {
        if (!RuntimeContractValidation.SameBinding(current.Binding, expected.Binding) ||
            current.ExpiresAt != expected.ExpiresAt)
            throw new RuntimeAuthorizationException("runtime_registration_stale");
    }

    /// <summary>
    /// Requires a replacement registration to preserve identity and selection while advancing the execution fence once.
    /// </summary>
    private static void RequireNextFenceReplacement(
        RuntimeRegistration released,
        RuntimeBinding replacement,
        long expectedExecutionFence)
    {
        var source = released.Binding;
        if (replacement.ExecutionFence != expectedExecutionFence ||
            replacement.ActorIssuer != source.ActorIssuer ||
            replacement.ActorId != source.ActorId ||
            replacement.TenantId != source.TenantId ||
            replacement.ProjectId != source.ProjectId ||
            replacement.RunId != source.RunId ||
            replacement.SessionId != source.SessionId ||
            replacement.AcceptedSelectionHash != source.AcceptedSelectionHash)
            throw new RuntimeAuthorizationException("runtime_registration_stale");
    }

    internal static void RequireOrdinaryReplacement(
        RuntimeBinding previous,
        RuntimeOwnerContext owner,
        RuntimeBinding current)
    {
        if (previous.ActorIssuer != owner.ActorIssuer || previous.ActorId != owner.ActorId ||
            previous.TenantId != owner.TenantId || previous.ProjectId != owner.ProjectId ||
            previous.RunId != owner.RunId || previous.SessionId != owner.SessionId ||
            previous.AgentId != owner.AgentId || previous.TurnId != owner.TurnId ||
            previous.ProjectRevision != owner.ProjectRevision ||
            previous.ProjectConfigurationRevision != owner.ProjectConfigurationRevision ||
            previous.PlatformRuntimeRevision != owner.PlatformRuntimeRevision ||
            previous.ContextRevision != owner.ContextRevision ||
            previous.AcceptedSelectionHash != owner.AcceptedSelectionHash ||
            previous.ExecutionFence != owner.ExecutionFence ||
            previous.WorkflowStepId != owner.WorkflowStepId ||
            previous.ModelSelectionReference != owner.ModelSelectionReference ||
            previous.ModelCredentialReference != owner.ModelCredentialReference ||
            previous.ModelCredentialIdentity != owner.ModelCredentialIdentity ||
            !RuntimeModelBindingsResolver.ProviderBindingsEqual(
                previous.ProviderBindingRevision, owner.ProviderBindingRevision) ||
            previous.ModelSourceMode != owner.ModelSourceMode ||
            previous.ModelConnectionId != owner.ModelConnectionId ||
            previous.ModelConnectionScope != owner.ModelConnectionScope ||
            previous.ReasoningEffort != owner.ReasoningEffort ||
            previous.MaxPromptTokens != owner.MaxPromptTokens ||
            current.ActorIssuer != previous.ActorIssuer || current.ActorId != previous.ActorId ||
            current.TenantId != previous.TenantId || current.ProjectId != previous.ProjectId ||
            current.RunId != previous.RunId || current.SessionId != previous.SessionId ||
            current.AgentId != previous.AgentId || current.TurnId != previous.TurnId ||
            current.ProjectRevision != previous.ProjectRevision ||
            current.ProjectConfigurationRevision != previous.ProjectConfigurationRevision ||
            current.PlatformRuntimeRevision != previous.PlatformRuntimeRevision ||
            current.ContextRevision != previous.ContextRevision ||
            current.AcceptedSelectionHash != previous.AcceptedSelectionHash ||
            current.ExecutionFence != previous.ExecutionFence ||
            current.WorkflowStepId != previous.WorkflowStepId ||
            current.ModelSelectionReference != previous.ModelSelectionReference ||
            current.ModelCredentialReference != previous.ModelCredentialReference ||
            current.ModelCredentialIdentity != previous.ModelCredentialIdentity ||
            !RuntimeModelBindingsResolver.ProviderBindingsEqual(
                current.ProviderBindingRevision, previous.ProviderBindingRevision) ||
            current.ModelSourceMode != previous.ModelSourceMode ||
            current.ModelConnectionId != previous.ModelConnectionId ||
            current.ModelConnectionScope != previous.ModelConnectionScope ||
            current.ReasoningEffort != previous.ReasoningEffort ||
            current.MaxPromptTokens != previous.MaxPromptTokens ||
            current.EnvironmentId != previous.EnvironmentId ||
            current.PlacementUid == previous.PlacementUid ||
            current.PlacementGeneration == previous.PlacementGeneration ||
            current.EnvironmentCurrentFencingGeneration == previous.EnvironmentCurrentFencingGeneration ||
            current.EnvironmentProviderFencingGeneration == previous.EnvironmentProviderFencingGeneration)
            throw new RuntimeAuthorizationException("runtime_registration_replacement_stale");
    }

    /// <summary>
    /// Requires a stored registration to match its newly derived binding and expiry.
    /// </summary>
    private void RequireRegistrationMatches(RuntimeRegistration registration, DerivedBinding derived)
    {
        RequireActive(registration);
        if (!RuntimeContractValidation.SameBinding(registration.Binding, derived.Binding) ||
            registration.ExpiresAt != derived.ExpiresAt)
            throw new RuntimeAuthorizationException("runtime_registration_stale");
    }

    /// <summary>
    /// Validates a registration and requires it to remain active and unexpired.
    /// </summary>
    /// <exception cref="RuntimeAuthorizationException">Thrown when the registration is invalid, inactive, or expired.</exception>
    private void RequireActive(RuntimeRegistration registration)
    {
        RuntimeContractValidation.Validate(registration);
        if (registration.State != RuntimeRegistrationState.Active ||
            registration.ExpiresAt <= timeProvider.GetUtcNow())
            throw new RuntimeAuthorizationException("runtime_registration_unavailable");
    }

    /// <summary>
    /// Identifies stale or expired registration candidates that can be skipped during bounded lookup.
    /// </summary>
    private static bool IsStaleCandidate(RuntimeAuthorizationException exception) =>
        exception.Code is "runtime_registration_stale" or "runtime_registration_unavailable";

    /// <summary>
    /// Holds a server-derived runtime binding and its placement-bound expiration time.
    /// </summary>
    private sealed record DerivedBinding(RuntimeBinding Binding, DateTimeOffset ExpiresAt);
}
