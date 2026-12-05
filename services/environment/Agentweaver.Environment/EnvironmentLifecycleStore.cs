using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Agentweaver.Abstractions;
using Npgsql;
using NpgsqlTypes;

namespace Agentweaver.Environment;

/// <summary>Reports a coded Environment lifecycle rejection and may include a Sandbox provider attempt receipt.</summary>
public sealed class EnvironmentLifecycleException(
    string code,
    string message,
    SandboxProviderAttemptReceipt? providerAttempt = null) : Exception(message)
{
    public string Code { get; } = code;
    public SandboxProviderAttemptReceipt? ProviderAttempt { get; } = providerAttempt;
}

/// <summary>
/// Persists Environment lifecycle generations, provider-effect reservations, Sandbox leases, and workspace-volume state.
/// Owner-scoped transactions serialize conflicting changes and make completed operations replayable.
/// </summary>
public sealed class EnvironmentLifecycleStore(
    NpgsqlDataSource dataSource,
    TimeProvider timeProvider) : IEnvironmentLifecycleStore, IEnvironmentWorkspaceRecoveryStore,
        IEnvironmentFirstStartNetworkEffectStore
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private const string Schema = "\"environment\"";
    private const string Owners = $"{Schema}.\"owners\"";
    private const string LifecycleOperations = $"{Schema}.\"lifecycle_operations\"";
    private const string OwnerEffects = $"{Schema}.\"owner_effects\"";
    private const string WorkspaceVolumeCleanup = $"{Schema}.\"workspace_volume_cleanup\"";
    private const string SandboxLeases = $"{Schema}.\"sandbox_leases\"";
    private const string SandboxProviderAttempts = $"{Schema}.\"sandbox_provider_attempts\"";
    private const string SandboxLateResourceCleanups = $"{Schema}.\"sandbox_late_resource_cleanups\"";

    /// <summary>Reads the lifecycle snapshot for the complete tenant/project/run/Environment owner key.</summary>
    public async Task<EnvironmentLifecycleSnapshot?> GetAsync(
        EnvironmentOwnerIdentity owner,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(owner);
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        return await ReadOwnerAsync(connection, null, owner, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<EnvironmentRunSummary>> ListRunEnvironmentsAsync(
        string tenantId,
        string projectId,
        string runId,
        string afterEnvironmentId,
        int take,
        CancellationToken cancellationToken)
    {
        ValidateRecoveryPage(tenantId, projectId, runId, afterEnvironmentId, take);
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        // The recovery flag also covers uncertain Sandbox attempts and volume cleanup.
        await using var command = new NpgsqlCommand($"""
            SELECT owner.environment_id, owner.lifecycle_generation, owner.state,
                   policy.policy_generation, policy.effect_state,
                   sandbox.operation_id, sandbox.lease_state,
                   EXISTS (
                       SELECT 1 FROM {SandboxLateResourceCleanups} AS cleanup
                       WHERE cleanup.tenant_id = owner.tenant_id
                         AND cleanup.project_id = owner.project_id
                         AND cleanup.run_id = owner.run_id
                         AND cleanup.environment_id = owner.environment_id
                         AND cleanup.release_receipt_json IS NULL
                   ) OR EXISTS (
                       SELECT 1 FROM {SandboxProviderAttempts} AS attempt
                       WHERE attempt.tenant_id = owner.tenant_id
                         AND attempt.project_id = owner.project_id
                         AND attempt.run_id = owner.run_id
                         AND attempt.environment_id = owner.environment_id
                         AND attempt.attempt_state IN ('InProgress', 'ResultRecorded', 'Unknown', 'LegacyUnknown')
                   ) OR EXISTS (
                       SELECT 1 FROM {WorkspaceVolumeCleanup} AS cleanup
                       WHERE cleanup.tenant_id = owner.tenant_id
                         AND cleanup.project_id = owner.project_id
                         AND cleanup.run_id = owner.run_id
                         AND cleanup.environment_id = owner.environment_id
                         AND cleanup.state <> 'Completed'
                   )
            FROM {Owners} AS owner
            LEFT JOIN LATERAL (
                SELECT policy_generation, effect_state
                FROM {OwnerEffects}
                WHERE tenant_id = owner.tenant_id AND project_id = owner.project_id
                  AND run_id = owner.run_id AND environment_id = owner.environment_id
                  AND effect_kind = 'NetworkPolicy'
                ORDER BY policy_generation DESC
                LIMIT 1
            ) AS policy ON TRUE
            LEFT JOIN LATERAL (
                SELECT operation_id, lease_state
                FROM {SandboxLeases}
                WHERE tenant_id = owner.tenant_id AND project_id = owner.project_id
                  AND run_id = owner.run_id AND environment_id = owner.environment_id
                ORDER BY is_current DESC, resource_generation DESC
                LIMIT 1
            ) AS sandbox ON TRUE
            WHERE owner.tenant_id = @tenant_id AND owner.project_id = @project_id
              AND owner.run_id = @run_id AND owner.environment_id > @after_id
            ORDER BY owner.environment_id
            LIMIT @take
            """, connection);
        command.Parameters.AddWithValue("tenant_id", NpgsqlDbType.Text, tenantId);
        command.Parameters.AddWithValue("project_id", NpgsqlDbType.Text, projectId);
        command.Parameters.AddWithValue("run_id", NpgsqlDbType.Text, runId);
        command.Parameters.AddWithValue("after_id", NpgsqlDbType.Text, afterEnvironmentId);
        command.Parameters.AddWithValue("take", NpgsqlDbType.Integer, take);
        var summaries = new List<EnvironmentRunSummary>(take);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            summaries.Add(new(
                projectId,
                runId,
                reader.GetString(0),
                reader.GetInt64(1),
                Enum.Parse<EnvironmentLifecycleState>(reader.GetString(2), ignoreCase: false),
                reader.IsDBNull(3) ? null : reader.GetInt64(3),
                reader.IsDBNull(4) ? null : reader.GetString(4),
                reader.IsDBNull(5) ? null : reader.GetGuid(5),
                reader.IsDBNull(6) ? null : reader.GetString(6),
                reader.GetBoolean(7)));
        return summaries;
    }

    public async Task<IReadOnlyList<EnvironmentWorkspaceVolumeStatus>> ListWorkspaceVolumesAsync(
        EnvironmentGenerationFence fence,
        string afterVolumeId,
        int take,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(fence);
        ValidateRecoveryPage(
            fence.Owner.TenantId,
            fence.Owner.ProjectId,
            fence.Owner.RunId,
            afterVolumeId,
            take);
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        // Rebuild each volume from its latest completed state and its original Create specification.
        await using var command = new NpgsqlCommand($"""
            WITH volume_ids AS (
                SELECT DISTINCT resource_id AS volume_id
                FROM {OwnerEffects}
                WHERE tenant_id = @tenant_id AND project_id = @project_id
                  AND run_id = @run_id AND environment_id = @environment_id
                  AND effect_kind = 'WorkspaceVolume' AND operation = 'Create'
                  AND effect_state = 'Completed' AND resource_id > @after_id
            )
            SELECT ids.volume_id,
                   current.lifecycle_generation,
                   current.target_transition_revision, current.target_resource_generation,
                   current.target_data_generation, current.target_volume_state, current.operation,
                   current.target_provider_seam, current.target_provider_id,
                   current.target_provider_resource_id, current.target_provider_binding_json,
                   created.specification_json,
                   pending.operation_id, pending.operation, pending.idempotency_key,
                   pending.expected_transition_revision, pending.expected_resource_generation,
                   pending.expected_data_generation
            FROM volume_ids AS ids
            JOIN LATERAL (
                SELECT lifecycle_generation, target_transition_revision, target_resource_generation,
                       target_data_generation, target_volume_state, operation, target_provider_seam,
                       target_provider_id, target_provider_resource_id, target_provider_binding_json
                FROM {OwnerEffects}
                WHERE tenant_id = @tenant_id AND project_id = @project_id
                  AND run_id = @run_id AND environment_id = @environment_id
                  AND effect_kind = 'WorkspaceVolume' AND resource_id = ids.volume_id
                  AND effect_state = 'Completed'
                ORDER BY lifecycle_generation DESC, target_transition_revision DESC
                LIMIT 1
            ) AS current ON TRUE
            JOIN LATERAL (
                SELECT specification_json
                FROM {OwnerEffects}
                WHERE tenant_id = @tenant_id AND project_id = @project_id
                  AND run_id = @run_id AND environment_id = @environment_id
                  AND effect_kind = 'WorkspaceVolume' AND resource_id = ids.volume_id
                  AND operation = 'Create' AND effect_state = 'Completed'
                ORDER BY lifecycle_generation, target_transition_revision
                LIMIT 1
            ) AS created ON TRUE
            LEFT JOIN LATERAL (
                SELECT operation_id, operation, idempotency_key,
                       expected_transition_revision, expected_resource_generation, expected_data_generation
                FROM {OwnerEffects}
                WHERE tenant_id = @tenant_id AND project_id = @project_id
                  AND run_id = @run_id AND environment_id = @environment_id
                  AND lifecycle_generation = @lifecycle_generation
                  AND effect_kind = 'WorkspaceVolume' AND resource_id = ids.volume_id
                  AND effect_state IN ('Reserved', 'ReconciliationRequired')
                ORDER BY created_at DESC
                LIMIT 1
            ) AS pending ON TRUE
            JOIN {Owners} AS owner
              ON owner.tenant_id = @tenant_id AND owner.project_id = @project_id
             AND owner.run_id = @run_id AND owner.environment_id = @environment_id
             AND owner.lifecycle_generation = @lifecycle_generation
            ORDER BY ids.volume_id
            LIMIT @take
            """, connection);
        AddOwnerParameters(command, fence.Owner);
        command.Parameters.AddWithValue(
            "lifecycle_generation", NpgsqlDbType.Bigint, fence.LifecycleGeneration);
        command.Parameters.AddWithValue("after_id", NpgsqlDbType.Text, afterVolumeId);
        command.Parameters.AddWithValue("take", NpgsqlDbType.Integer, take);
        var results = new List<EnvironmentWorkspaceVolumeStatus>(take);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var resource = ReadProviderResource(
                reader, 7, 8, 9, reader.GetInt64(3), "discovered volume");
            var binding = ReadProviderBinding(reader, 10, resource);
            var specification = JsonSerializer.Deserialize<WorkspaceVolumeSpec>(
                reader.GetString(11), JsonOptions)
                ?? throw new EnvironmentLifecycleException(
                    "environment_volume_specification_corrupt",
                    "The immutable workspace-volume specification is invalid.");
            var pending = reader.IsDBNull(12)
                ? null
                : new EnvironmentWorkspaceVolumeRetryDescriptor(
                    reader.GetGuid(12),
                    Enum.Parse<EnvironmentWorkspaceVolumeOperation>(reader.GetString(13), ignoreCase: false),
                    reader.GetString(14),
                    reader.GetInt64(15),
                    reader.GetInt64(16),
                    reader.GetInt64(17));
            results.Add(EnvironmentWorkspaceVolumeProjection.FromValues(
                new EnvironmentGenerationFence(fence.Owner, reader.GetInt64(1)),
                reader.GetString(0),
                reader.GetInt64(2),
                reader.GetInt64(3),
                reader.GetInt64(4),
                Enum.Parse<EnvironmentWorkspaceVolumeState>(reader.GetString(5), ignoreCase: false),
                Enum.Parse<EnvironmentWorkspaceVolumeOperation>(reader.GetString(6), ignoreCase: false),
                specification,
                resource,
                binding,
                pending));
        }
        return results;
    }

    public async Task<EnvironmentWorkspaceVolumeStatus?> GetWorkspaceVolumeStatusAsync(
        EnvironmentGenerationFence currentFence,
        string volumeId,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(currentFence);
        ValidateVolumeId(volumeId);
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand($"""
            SELECT current.lifecycle_generation, current.target_transition_revision,
                   current.target_resource_generation, current.target_data_generation,
                   current.target_volume_state, current.operation, current.target_provider_seam,
                   current.target_provider_id, current.target_provider_resource_id,
                   current.target_provider_binding_json, created.specification_json,
                   pending.operation_id, pending.operation, pending.idempotency_key,
                   pending.expected_transition_revision, pending.expected_resource_generation,
                   pending.expected_data_generation
            FROM (
                SELECT lifecycle_generation, target_transition_revision, target_resource_generation,
                       target_data_generation, target_volume_state, operation, target_provider_seam,
                       target_provider_id, target_provider_resource_id, target_provider_binding_json
                FROM {OwnerEffects}
                WHERE tenant_id = @tenant_id AND project_id = @project_id
                  AND run_id = @run_id AND environment_id = @environment_id
                  AND effect_kind = 'WorkspaceVolume' AND resource_id = @volume_id
                  AND effect_state = 'Completed'
                ORDER BY lifecycle_generation DESC, target_transition_revision DESC
                LIMIT 1
            ) AS current
            JOIN LATERAL (
                SELECT specification_json
                FROM {OwnerEffects}
                WHERE tenant_id = @tenant_id AND project_id = @project_id
                  AND run_id = @run_id AND environment_id = @environment_id
                  AND effect_kind = 'WorkspaceVolume' AND resource_id = @volume_id
                  AND operation = 'Create' AND effect_state = 'Completed'
                ORDER BY lifecycle_generation, target_transition_revision
                LIMIT 1
            ) AS created ON TRUE
            LEFT JOIN LATERAL (
                SELECT operation_id, operation, idempotency_key,
                       expected_transition_revision, expected_resource_generation, expected_data_generation
                FROM {OwnerEffects}
                WHERE tenant_id = @tenant_id AND project_id = @project_id
                  AND run_id = @run_id AND environment_id = @environment_id
                  AND lifecycle_generation = @lifecycle_generation
                  AND effect_kind = 'WorkspaceVolume' AND resource_id = @volume_id
                  AND effect_state IN ('Reserved', 'ReconciliationRequired')
                ORDER BY created_at DESC
                LIMIT 1
            ) AS pending ON TRUE
            JOIN {Owners} AS owner
              ON owner.tenant_id = @tenant_id AND owner.project_id = @project_id
             AND owner.run_id = @run_id AND owner.environment_id = @environment_id
             AND owner.lifecycle_generation = @lifecycle_generation
            """, connection);
        AddOwnerParameters(command, currentFence.Owner);
        command.Parameters.AddWithValue(
            "lifecycle_generation", NpgsqlDbType.Bigint, currentFence.LifecycleGeneration);
        command.Parameters.AddWithValue("volume_id", NpgsqlDbType.Text, volumeId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            return null;
        var resource = ReadProviderResource(
            reader, 6, 7, 8, reader.GetInt64(2), "discovered volume");
        var binding = ReadProviderBinding(reader, 9, resource);
        var specification = JsonSerializer.Deserialize<WorkspaceVolumeSpec>(
            reader.GetString(10), JsonOptions)
            ?? throw new EnvironmentLifecycleException(
                "environment_volume_specification_corrupt",
                "The immutable workspace-volume specification is invalid.");
        var pending = reader.IsDBNull(11)
            ? null
            : new EnvironmentWorkspaceVolumeRetryDescriptor(
                reader.GetGuid(11),
                Enum.Parse<EnvironmentWorkspaceVolumeOperation>(reader.GetString(12), ignoreCase: false),
                reader.GetString(13),
                reader.GetInt64(14),
                reader.GetInt64(15),
                reader.GetInt64(16));
        return EnvironmentWorkspaceVolumeProjection.FromValues(
            new EnvironmentGenerationFence(currentFence.Owner, reader.GetInt64(0)),
            volumeId,
            reader.GetInt64(1),
            reader.GetInt64(2),
            reader.GetInt64(3),
            Enum.Parse<EnvironmentWorkspaceVolumeState>(reader.GetString(4), ignoreCase: false),
            Enum.Parse<EnvironmentWorkspaceVolumeOperation>(reader.GetString(5), ignoreCase: false),
            specification,
            resource,
            binding,
            pending);
    }
    public async Task<EnvironmentWorkspaceVolumeRetryDescriptor?> GetPendingWorkspaceVolumeTransitionAsync(
        EnvironmentGenerationFence fence,
        string volumeId,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(fence);
        ValidateVolumeId(volumeId);
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand($"""
            SELECT operation_id, operation, idempotency_key, expected_transition_revision,
                   expected_resource_generation, expected_data_generation
            FROM {OwnerEffects}
            WHERE tenant_id = @tenant_id AND project_id = @project_id
              AND run_id = @run_id AND environment_id = @environment_id
              AND lifecycle_generation = @lifecycle_generation
              AND effect_kind = 'WorkspaceVolume' AND resource_id = @volume_id
              AND effect_state IN ('Reserved', 'ReconciliationRequired')
            ORDER BY created_at DESC
            LIMIT 1
            """, connection);
        AddOwnerParameters(command, fence.Owner);
        command.Parameters.AddWithValue(
            "lifecycle_generation", NpgsqlDbType.Bigint, fence.LifecycleGeneration);
        command.Parameters.AddWithValue("volume_id", NpgsqlDbType.Text, volumeId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
            ? new EnvironmentWorkspaceVolumeRetryDescriptor(
                reader.GetGuid(0),
                Enum.Parse<EnvironmentWorkspaceVolumeOperation>(reader.GetString(1), ignoreCase: false),
                reader.GetString(2),
                reader.GetInt64(3),
                reader.GetInt64(4),
                reader.GetInt64(5))
            : null;
    }

    /// <summary>Requires the exact Environment owner to be active at the supplied lifecycle generation.</summary>
    /// <exception cref="EnvironmentLifecycleException">The owner is missing, released, or at a different generation.</exception>
    public async Task<EnvironmentLifecycleSnapshot> RequireActiveAsync(
        EnvironmentGenerationFence fence,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(fence);
        var current = await GetAsync(fence.Owner, cancellationToken).ConfigureAwait(false);
        if (current is null)
            throw new EnvironmentLifecycleException(
                "environment_unknown",
                "The exact Environment owner tuple is not registered.");
        if (current.State == EnvironmentLifecycleState.Released)
            throw new EnvironmentLifecycleException(
                "environment_released",
                "A released Environment cannot accept provider operations.");
        if (current.Fence != fence)
            throw new EnvironmentLifecycleException(
                "environment_fence_stale",
                "The Environment lifecycle fence is stale.");
        return current;
    }

    /// <summary>
    /// Applies a lifecycle transition under an owner lock and records its idempotency result in the same transaction.
    /// The optional authority check runs before commit, including on exact replays.
    /// </summary>
    public Task<EnvironmentLifecycleTransitionResult> TransitionAsync(
        EnvironmentLifecycleTransitionRequest request,
        CancellationToken cancellationToken,
        Func<CancellationToken, Task>? beforeCommitCheck = null) =>
        TransitionCoreAsync(request, cancellationToken, beforeCommitCheck, p1Binding: null);

    /// <summary>Registers a P1 Environment and records its binding and exact operation in the owner transaction.</summary>
    public Task<EnvironmentLifecycleTransitionResult> TransitionP1Async(
        EnvironmentLifecycleTransitionRequest request,
        P1InvocationBinding binding,
        CancellationToken cancellationToken,
        Func<CancellationToken, Task> beforeCommitCheck)
    {
        ArgumentNullException.ThrowIfNull(beforeCommitCheck);
        return TransitionCoreAsync(request, cancellationToken, beforeCommitCheck, binding);
    }

    private async Task<EnvironmentLifecycleTransitionResult> TransitionCoreAsync(
        EnvironmentLifecycleTransitionRequest request,
        CancellationToken cancellationToken,
        Func<CancellationToken, Task>? beforeCommitCheck,
        P1InvocationBinding? p1Binding)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (p1Binding is not null &&
            (request.ExpectedLifecycleGeneration != 0 ||
             request.TargetState != EnvironmentLifecycleState.Active ||
             p1Binding.ContractVersion != 1 ||
             p1Binding.TenantId != request.Owner.TenantId ||
             p1Binding.ProjectId != request.Owner.ProjectId ||
             p1Binding.RunId != request.Owner.RunId ||
             p1Binding.CoreInvocationId == Guid.Empty ||
             p1Binding.ExecutionFence < 1))
            throw new EnvironmentLifecycleException(
                "p1_invocation_binding_mismatch",
                "A P1 binding can only be consumed by the exact initial Environment registration.");
        var fingerprint = LifecycleFingerprint(request);
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await AcquireOwnerLockAsync(connection, transaction, request.Owner, cancellationToken).ConfigureAwait(false);

        var previous = await ReadLifecycleOperationAsync(
            connection,
            transaction,
            request.Owner,
            request.IdempotencyKey,
            cancellationToken).ConfigureAwait(false);
        if (previous is not null)
        {
            // A replay must keep the original request and the exact saved invocation binding, when present.
            if (!string.Equals(previous.Value.Fingerprint, fingerprint, StringComparison.Ordinal))
                throw new EnvironmentLifecycleException(
                    "environment_idempotency_conflict",
                    "The Environment lifecycle idempotency key was already used for a different transition.");
            if (beforeCommitCheck is not null)
                await beforeCommitCheck(cancellationToken).ConfigureAwait(false);
            if (p1Binding is not null)
                await EnvironmentP1CreationLinkStore.RequireSameBindingAsync(
                    connection,
                    transaction,
                    request.Owner,
                    previous.Value.OperationId,
                    "Environment",
                    request.Owner.EnvironmentId,
                    previous.Value.Generation,
                    p1Binding,
                    cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return new(
                new EnvironmentLifecycleSnapshot(
                    new EnvironmentGenerationFence(request.Owner, previous.Value.Generation),
                    previous.Value.State),
                Replayed: true)
            {
                OperationId = previous.Value.OperationId
            };
        }

        if (request.TargetState == EnvironmentLifecycleState.Released)
            await EnsureOwnerResourcesReleasedAsync(
                connection,
                transaction,
                request.Owner,
                cancellationToken).ConfigureAwait(false);
        else if (request.ExpectedLifecycleGeneration > 0)
            await EnsureSandboxReleasedBeforeFenceAdvanceAsync(
                connection,
                transaction,
                request.Owner,
                cancellationToken).ConfigureAwait(false);

        if (p1Binding is not null)
            // Check authority before writing the bound lifecycle result and again before commit.
            await beforeCommitCheck!(cancellationToken).ConfigureAwait(false);

        var now = timeProvider.GetUtcNow();
        EnvironmentLifecycleSnapshot snapshot;
        if (request.ExpectedLifecycleGeneration == 0)
        {
            await using var insert = new NpgsqlCommand($"""
                INSERT INTO {Owners}
                    (tenant_id, project_id, run_id, environment_id, lifecycle_generation, state, updated_at)
                VALUES
                    (@tenant_id, @project_id, @run_id, @environment_id, 1, 'Active', @updated_at)
                ON CONFLICT (tenant_id, project_id, run_id, environment_id) DO NOTHING
                RETURNING lifecycle_generation, state
                """, connection, transaction);
            AddOwnerParameters(insert, request.Owner);
            insert.Parameters.AddWithValue("updated_at", NpgsqlDbType.TimestampTz, now);
            await using var reader = await insert.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                await reader.DisposeAsync().ConfigureAwait(false);
                await ThrowOwnerConflictAsync(
                    connection, transaction, request.Owner, cancellationToken).ConfigureAwait(false);
                throw new InvalidOperationException("Unreachable Environment owner conflict.");
            }
            snapshot = Snapshot(request.Owner, reader.GetInt64(0), reader.GetString(1));
        }
        else
        {
            await using var update = new NpgsqlCommand($"""
                UPDATE {Owners}
                SET lifecycle_generation = lifecycle_generation + 1,
                    state = @state,
                    updated_at = @updated_at
                WHERE tenant_id = @tenant_id
                  AND project_id = @project_id
                  AND run_id = @run_id
                  AND environment_id = @environment_id
                  AND lifecycle_generation = @expected_generation
                  AND state = 'Active'
                RETURNING lifecycle_generation, state
                """, connection, transaction);
            AddOwnerParameters(update, request.Owner);
            update.Parameters.AddWithValue("state", NpgsqlDbType.Text, request.TargetState.ToString());
            update.Parameters.AddWithValue("updated_at", NpgsqlDbType.TimestampTz, now);
            update.Parameters.AddWithValue(
                "expected_generation",
                NpgsqlDbType.Bigint,
                request.ExpectedLifecycleGeneration);
            await using var reader = await update.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                await reader.DisposeAsync().ConfigureAwait(false);
                await ThrowOwnerConflictAsync(
                    connection, transaction, request.Owner, cancellationToken).ConfigureAwait(false);
                throw new InvalidOperationException("Unreachable Environment lifecycle conflict.");
            }
            snapshot = Snapshot(request.Owner, reader.GetInt64(0), reader.GetString(1));
        }

        var operationId = Guid.NewGuid();
        await using (var operation = new NpgsqlCommand($"""
            INSERT INTO {LifecycleOperations}
                (operation_id, tenant_id, project_id, run_id, environment_id, idempotency_key,
                 request_fingerprint, expected_lifecycle_generation, result_lifecycle_generation,
                 result_state, created_at)
            VALUES
                (@operation_id, @tenant_id, @project_id, @run_id, @environment_id, @idempotency_key,
                 @request_fingerprint, @expected_generation, @result_generation, @result_state, @created_at)
            """, connection, transaction))
        {
            operation.Parameters.AddWithValue("operation_id", NpgsqlDbType.Uuid, operationId);
            AddOwnerParameters(operation, request.Owner);
            operation.Parameters.AddWithValue("idempotency_key", NpgsqlDbType.Text, request.IdempotencyKey);
            operation.Parameters.AddWithValue("request_fingerprint", NpgsqlDbType.Text, fingerprint);
            operation.Parameters.AddWithValue(
                "expected_generation",
                NpgsqlDbType.Bigint,
                request.ExpectedLifecycleGeneration);
            operation.Parameters.AddWithValue(
                "result_generation",
                NpgsqlDbType.Bigint,
                snapshot.Fence.LifecycleGeneration);
            operation.Parameters.AddWithValue("result_state", NpgsqlDbType.Text, snapshot.State.ToString());
            operation.Parameters.AddWithValue("created_at", NpgsqlDbType.TimestampTz, now);
            await operation.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        if (p1Binding is not null)
            await EnvironmentP1CreationLinkStore.InsertEnvironmentAsync(
                connection,
                transaction,
                request.Owner,
                operationId,
                snapshot.Fence.LifecycleGeneration,
                p1Binding,
                now,
                cancellationToken).ConfigureAwait(false);
        if (beforeCommitCheck is not null)
            await beforeCommitCheck(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return new(snapshot, Replayed: false) { OperationId = operationId };
    }

    /// <summary>Reserves one generation-fenced network effect, replaying only an identical idempotency request.</summary>
    public Task<EnvironmentNetworkEffectReservation> ReserveNetworkEffectAsync(
        EnvironmentGenerationFence fence,
        string resourceId,
        long policyGeneration,
        long expectedPreviousPolicyGeneration,
        EnvironmentNetworkEffectKind kind,
        string idempotencyKey,
        CancellationToken cancellationToken) =>
        ReserveNetworkEffectCoreAsync(
            fence, resourceId, policyGeneration, expectedPreviousPolicyGeneration, kind, idempotencyKey,
            reuseFailed: false, cancellationToken);

    /// <summary>Reserves a first-start network effect and re-arms a matching effect that failed before any provider call.</summary>
    public Task<EnvironmentNetworkEffectReservation> ReserveFirstStartNetworkEffectAsync(
        EnvironmentGenerationFence fence,
        string resourceId,
        long policyGeneration,
        long expectedPreviousPolicyGeneration,
        EnvironmentNetworkEffectKind kind,
        string idempotencyKey,
        CancellationToken cancellationToken) =>
        ReserveNetworkEffectCoreAsync(
            fence, resourceId, policyGeneration, expectedPreviousPolicyGeneration, kind, idempotencyKey,
            reuseFailed: true, cancellationToken);

    private async Task<EnvironmentNetworkEffectReservation> ReserveNetworkEffectCoreAsync(
        EnvironmentGenerationFence fence,
        string resourceId,
        long policyGeneration,
        long expectedPreviousPolicyGeneration,
        EnvironmentNetworkEffectKind kind,
        string idempotencyKey,
        bool reuseFailed,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(fence);
        ValidatePolicyEffect(
            resourceId,
            policyGeneration,
            expectedPreviousPolicyGeneration,
            kind,
            idempotencyKey);
        var fingerprint = NetworkEffectFingerprint(
            fence,
            resourceId,
            policyGeneration,
            expectedPreviousPolicyGeneration,
            kind);
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await AcquireOwnerLockAsync(connection, transaction, fence.Owner, cancellationToken).ConfigureAwait(false);
        await RequireActiveInTransactionAsync(connection, transaction, fence, cancellationToken).ConfigureAwait(false);

        var existing = await ReadNetworkEffectByIdempotencyAsync(
            connection, transaction, fence.Owner, idempotencyKey, cancellationToken).ConfigureAwait(false);
        if (existing is not null)
        {
            if (!string.Equals(existing.Value.Fingerprint, fingerprint, StringComparison.Ordinal))
                throw new EnvironmentLifecycleException(
                    "environment_effect_idempotency_conflict",
                    "The Environment effect idempotency key was already used for a different policy operation.");
            var prior = existing.Value.Reservation;
            if (reuseFailed &&
                prior.State == EnvironmentNetworkEffectState.Failed &&
                prior.Fence == fence)
            {
                var (verifiedGeneration, unresolved) = await ReadNetworkPolicyStateAsync(
                    connection, transaction, fence.Owner, resourceId, cancellationToken).ConfigureAwait(false);
                if (!unresolved && verifiedGeneration == expectedPreviousPolicyGeneration)
                {
                    await using var rearm = new NpgsqlCommand($"""
                        UPDATE {OwnerEffects}
                        SET effect_state = 'Reserved', completed_at = NULL
                        WHERE operation_id = @operation_id
                          AND effect_kind = 'NetworkPolicy' AND effect_state = 'Failed'
                        """, connection, transaction);
                    rearm.Parameters.AddWithValue("operation_id", NpgsqlDbType.Uuid, prior.OperationId);
                    if (await rearm.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) != 1)
                        throw new EnvironmentLifecycleException(
                            "environment_effect_completion_conflict",
                            "The failed provider operation changed while it was re-armed.");
                    await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                    return prior with { State = EnvironmentNetworkEffectState.Reserved, Replayed = false };
                }
            }
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return prior with { Replayed = true };
        }

        var (currentPolicyGeneration, hasUnresolvedEffect) = await ReadNetworkPolicyStateAsync(
            connection, transaction, fence.Owner, resourceId, cancellationToken).ConfigureAwait(false);
        if (hasUnresolvedEffect)
            throw new EnvironmentLifecycleException(
                "environment_effect_reconciliation_required",
                "A pending or unresolved provider effect blocks this network-policy resource.");
        if (expectedPreviousPolicyGeneration != currentPolicyGeneration)
            throw new EnvironmentLifecycleException(
                "stale_policy_generation",
                "The expected previous Cilium policy generation does not match the Environment owner's last verified applied generation.");

        await using (var insert = new NpgsqlCommand($"""
            INSERT INTO {OwnerEffects}
                (operation_id, tenant_id, project_id, run_id, environment_id, lifecycle_generation,
                 effect_kind, resource_id, policy_generation, expected_previous_policy_generation,
                 operation, idempotency_key, request_fingerprint, effect_state, created_at)
            VALUES
                (@operation_id, @tenant_id, @project_id, @run_id, @environment_id, @lifecycle_generation,
                 'NetworkPolicy', @resource_id, @policy_generation, @expected_previous_policy_generation,
                 @operation, @idempotency_key, @request_fingerprint, 'Reserved', @created_at)
            """, connection, transaction))
        {
            var operationId = Guid.NewGuid();
            insert.Parameters.AddWithValue("operation_id", NpgsqlDbType.Uuid, operationId);
            AddOwnerParameters(insert, fence.Owner);
            insert.Parameters.AddWithValue(
                "lifecycle_generation",
                NpgsqlDbType.Bigint,
                fence.LifecycleGeneration);
            insert.Parameters.AddWithValue("resource_id", NpgsqlDbType.Text, resourceId);
            insert.Parameters.AddWithValue("policy_generation", NpgsqlDbType.Bigint, policyGeneration);
            insert.Parameters.AddWithValue(
                "expected_previous_policy_generation",
                NpgsqlDbType.Bigint,
                expectedPreviousPolicyGeneration);
            insert.Parameters.AddWithValue("operation", NpgsqlDbType.Text, kind.ToString());
            insert.Parameters.AddWithValue("idempotency_key", NpgsqlDbType.Text, idempotencyKey);
            insert.Parameters.AddWithValue("request_fingerprint", NpgsqlDbType.Text, fingerprint);
            insert.Parameters.AddWithValue("created_at", NpgsqlDbType.TimestampTz, timeProvider.GetUtcNow());
            await insert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return new(
                operationId,
                fence,
                resourceId,
                policyGeneration,
                expectedPreviousPolicyGeneration,
                kind,
                EnvironmentNetworkEffectState.Reserved,
                Replayed: false);
        }
    }

    /// <summary>Reads a network reservation only when its operation ID and Environment owner match.</summary>
    public async Task<EnvironmentNetworkEffectReservation> GetNetworkEffectAsync(
        Guid operationId,
        EnvironmentGenerationFence currentFence,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(currentFence);
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await AcquireOwnerLockAsync(connection, transaction, currentFence.Owner, cancellationToken)
            .ConfigureAwait(false);
        await RequireActiveInTransactionAsync(connection, transaction, currentFence, cancellationToken)
            .ConfigureAwait(false);
        var reservation = await ReadNetworkEffectByIdAsync(
            connection,
            transaction,
            operationId,
            currentFence.Owner,
            cancellationToken).ConfigureAwait(false)
            ?? throw new EnvironmentLifecycleException(
                "environment_effect_unknown",
                "The exact Environment provider operation was not reserved by this owner.");
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return reservation;
    }

    /// <summary>Requires the latest verified policy generation for a resource while taking the owner lock.</summary>
    public Task RequireVerifiedNetworkPolicyGenerationAsync(
        EnvironmentGenerationFence fence,
        string resourceId,
        long policyGeneration,
        CancellationToken cancellationToken) =>
        VerifyNetworkPolicyGenerationAsync(fence, resourceId, policyGeneration,
            acquireOwnerLock: true, cancellationToken);

    /// <summary>Reads the verified policy generation without taking the Environment owner lock.</summary>
    public Task ReadVerifiedNetworkPolicyGenerationAsync(
        EnvironmentGenerationFence fence,
        string resourceId,
        long policyGeneration,
        CancellationToken cancellationToken) =>
        VerifyNetworkPolicyGenerationAsync(fence, resourceId, policyGeneration,
            acquireOwnerLock: false, cancellationToken);

    /// <summary>Checks the latest completed policy effect and rejects unresolved effects before trusting a generation.</summary>
    private async Task VerifyNetworkPolicyGenerationAsync(
        EnvironmentGenerationFence fence,
        string resourceId,
        long policyGeneration,
        bool acquireOwnerLock,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(fence);
        if (string.IsNullOrWhiteSpace(resourceId) || policyGeneration < 1)
            throw new ArgumentException("A policy resource and positive generation are required.");
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        if (acquireOwnerLock)
            await AcquireOwnerLockAsync(connection, transaction, fence.Owner, cancellationToken).ConfigureAwait(false);
        await RequireActiveInTransactionAsync(connection, transaction, fence, cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand($"""
            SELECT COALESCE((
                SELECT policy_generation
                FROM {OwnerEffects}
                WHERE tenant_id = @tenant_id AND project_id = @project_id
                  AND run_id = @run_id AND environment_id = @environment_id
                  AND effect_kind = 'NetworkPolicy' AND resource_id = @resource_id
                  AND effect_state IN ('Completed', 'Reconciled')
                ORDER BY policy_generation DESC
                LIMIT 1
            ), 0),
            EXISTS (
                SELECT 1 FROM {OwnerEffects}
                WHERE tenant_id = @tenant_id AND project_id = @project_id
                  AND run_id = @run_id AND environment_id = @environment_id
                  AND effect_kind = 'NetworkPolicy' AND resource_id = @resource_id
                  AND effect_state IN ('Reserved', 'ReconciliationRequired')
            )
            """, connection, transaction);
        AddOwnerParameters(command, fence.Owner);
        command.Parameters.AddWithValue("resource_id", NpgsqlDbType.Text, resourceId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
        var currentGeneration = reader.GetInt64(0);
        var hasUnresolvedEffect = reader.GetBoolean(1);
        await reader.DisposeAsync().ConfigureAwait(false);
        if (hasUnresolvedEffect)
            throw new EnvironmentLifecycleException(
                "environment_effect_reconciliation_required",
                "A pending or unresolved provider effect blocks network-policy verification.");
        if (currentGeneration != policyGeneration)
            throw new EnvironmentLifecycleException(
                "environment_policy_generation_untracked",
                "The requested policy generation is not the Environment owner's latest verified generation.");
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Records whether a reserved network effect completed, may have applied, or requires reconciliation.</summary>
    public async Task<EnvironmentNetworkEffectReservation> CompleteNetworkEffectAsync(
        Guid operationId,
        EnvironmentGenerationFence fence,
        bool effectMayHaveApplied,
        bool exactGenerationVerified,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(fence);
        if (exactGenerationVerified && !effectMayHaveApplied)
            throw new ArgumentException(
                "A generation cannot be verified when the provider effect did not occur.",
                nameof(exactGenerationVerified));
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await AcquireOwnerLockAsync(connection, transaction, fence.Owner, cancellationToken).ConfigureAwait(false);
        var reservation = await ReadNetworkEffectByIdAsync(
            connection, transaction, operationId, fence.Owner, cancellationToken).ConfigureAwait(false)
            ?? throw new EnvironmentLifecycleException(
                "environment_effect_unknown",
                "The exact Environment provider operation was not reserved by the owner.");
        if (reservation.Fence != fence)
            throw new EnvironmentLifecycleException(
                "environment_effect_fence_mismatch",
                "The provider operation belongs to a different Environment lifecycle generation.");
        if (reservation.State != EnvironmentNetworkEffectState.Reserved)
        {
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return reservation with { Replayed = true };
        }

        var current = await ReadOwnerAsync(connection, transaction, fence.Owner, cancellationToken)
            .ConfigureAwait(false);
        var ownerCurrent = current is { State: EnvironmentLifecycleState.Active } && current.Fence == fence;
        var state = ownerCurrent
            ? exactGenerationVerified
                ? EnvironmentNetworkEffectState.Completed
                : effectMayHaveApplied
                    ? EnvironmentNetworkEffectState.ReconciliationRequired
                    : EnvironmentNetworkEffectState.Failed
            : effectMayHaveApplied
                ? EnvironmentNetworkEffectState.ReconciliationRequired
                : EnvironmentNetworkEffectState.Stale;
        await using (var update = new NpgsqlCommand($"""
            UPDATE {OwnerEffects}
            SET effect_state = @state, completed_at = @completed_at
            WHERE operation_id = @operation_id
              AND effect_kind = 'NetworkPolicy' AND effect_state = 'Reserved'
            """, connection, transaction))
        {
            update.Parameters.AddWithValue("state", NpgsqlDbType.Text, state.ToString());
            update.Parameters.AddWithValue("completed_at", NpgsqlDbType.TimestampTz, timeProvider.GetUtcNow());
            update.Parameters.AddWithValue("operation_id", NpgsqlDbType.Uuid, operationId);
            if (await update.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) != 1)
                throw new EnvironmentLifecycleException(
                    "environment_effect_completion_conflict",
                    "The provider operation was concurrently finalized by the Environment owner.");
        }
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return reservation with
        {
            State = state,
            Replayed = false
        };
    }

    /// <summary>Marks a provider effect reconciled after its external policy state is checked against the reservation.</summary>
    public async Task<EnvironmentNetworkEffectReservation> MarkNetworkEffectReconciledAsync(
        Guid operationId,
        EnvironmentGenerationFence currentFence,
        EnvironmentNetworkEffectObservation observation,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(currentFence);
        ArgumentNullException.ThrowIfNull(observation);
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await AcquireOwnerLockAsync(connection, transaction, currentFence.Owner, cancellationToken).ConfigureAwait(false);
        await RequireActiveInTransactionAsync(connection, transaction, currentFence, cancellationToken)
            .ConfigureAwait(false);
        var reservation = await ReadNetworkEffectByIdAsync(
            connection, transaction, operationId, currentFence.Owner, cancellationToken).ConfigureAwait(false)
            ?? throw new EnvironmentLifecycleException(
                "environment_effect_unknown",
                "The exact Environment provider operation was not reserved by the owner.");
        if (!observation.ObjectVerified ||
            observation.AppliedIntentGeneration != reservation.PolicyGeneration ||
            observation.Revoked != (reservation.Kind == EnvironmentNetworkEffectKind.Revoke) ||
            !IsSha256Hash(observation.IntentHash))
            throw new EnvironmentLifecycleException(
                "environment_effect_observation_mismatch",
                "Reconciliation requires an exact provider observation of this operation's policy generation and effect.");
        if (reservation.State == EnvironmentNetworkEffectState.Reconciled)
        {
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return reservation with { Replayed = true };
        }
        if (reservation.State != EnvironmentNetworkEffectState.ReconciliationRequired)
            throw new EnvironmentLifecycleException(
                "environment_effect_not_reconcilable",
                "Only an owner-recorded stale or unverified provider effect can be reconciled.");

        await using (var update = new NpgsqlCommand($"""
            UPDATE {OwnerEffects}
            SET effect_state = 'Reconciled', completed_at = @completed_at
            WHERE operation_id = @operation_id
              AND effect_kind = 'NetworkPolicy' AND effect_state = 'ReconciliationRequired'
            """, connection, transaction))
        {
            update.Parameters.AddWithValue("completed_at", NpgsqlDbType.TimestampTz, timeProvider.GetUtcNow());
            update.Parameters.AddWithValue("operation_id", NpgsqlDbType.Uuid, operationId);
            if (await update.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) != 1)
                throw new EnvironmentLifecycleException(
                    "environment_effect_reconciliation_conflict",
                    "The provider effect changed while its reconciliation was being recorded.");
        }
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return reservation with { State = EnvironmentNetworkEffectState.Reconciled, Replayed = false };
    }

    private static bool IsSha256Hash(string? value) =>
        value is { Length: 64 } &&
        value.All(character => character is >= '0' and <= '9' or >= 'a' and <= 'f');

    /// <summary>Reads the current workspace-volume snapshot for one owner and volume identifier.</summary>
    public async Task<EnvironmentWorkspaceVolumeSnapshot?> GetWorkspaceVolumeAsync(
        EnvironmentGenerationFence environmentFence,
        string volumeId,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(environmentFence);
        ValidateVolumeId(volumeId);
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await AcquireOwnerLockAsync(connection, transaction, environmentFence.Owner, cancellationToken)
            .ConfigureAwait(false);
        var snapshot = await ReadWorkspaceVolumeInTransactionAsync(
            connection, transaction, environmentFence, volumeId, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return snapshot;
    }

    /// <summary>Reads a volume snapshot on the caller's connection after checking its owner lifecycle fence.</summary>
    internal static async Task<EnvironmentWorkspaceVolumeSnapshot?> ReadWorkspaceVolumeInTransactionAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction,
        EnvironmentGenerationFence environmentFence, string volumeId, CancellationToken cancellationToken)
    {
        ValidateVolumeId(volumeId);
        var owner = await ReadOwnerAsync(
            connection,
            transaction,
            environmentFence.Owner,
            cancellationToken).ConfigureAwait(false);
        if (owner is null)
            throw new EnvironmentLifecycleException(
                "environment_unknown",
                "The exact Environment owner tuple is not registered.");
        if (owner.Fence != environmentFence)
            throw new EnvironmentLifecycleException(
                "environment_fence_stale",
                "The Environment lifecycle fence is stale.");
        // The latest completed effect supplies state; the first completed Create keeps the original specification.
        await using var command = new NpgsqlCommand($"""
            SELECT o.lifecycle_generation, latest.target_transition_revision,
                   latest.target_resource_generation, latest.target_data_generation,
                   latest.target_volume_state, latest.operation, latest.target_provider_seam,
                   latest.target_provider_id, latest.target_provider_resource_id,
                   latest.target_provider_binding_json, spec.specification_json
            FROM {Owners} AS o
            JOIN LATERAL (
                SELECT target_transition_revision, target_resource_generation,
                       target_data_generation, target_volume_state, operation, target_provider_seam,
                       target_provider_id, target_provider_resource_id, target_provider_binding_json
                FROM {OwnerEffects}
                WHERE tenant_id = o.tenant_id AND project_id = o.project_id
                  AND run_id = o.run_id AND environment_id = o.environment_id
                  AND effect_kind = 'WorkspaceVolume'
                  AND resource_id = @volume_id
                  AND effect_state = 'Completed'
                ORDER BY target_transition_revision DESC
                LIMIT 1
            ) AS latest ON TRUE
            JOIN LATERAL (
                SELECT specification_json
                FROM {OwnerEffects}
                WHERE tenant_id = o.tenant_id AND project_id = o.project_id
                  AND run_id = o.run_id AND environment_id = o.environment_id
                  AND effect_kind = 'WorkspaceVolume'
                  AND resource_id = @volume_id
                  AND operation = 'Create'
                  AND effect_state = 'Completed'
                ORDER BY target_transition_revision
                LIMIT 1
            ) AS spec ON TRUE
            WHERE o.tenant_id = @tenant_id AND o.project_id = @project_id
              AND o.run_id = @run_id AND o.environment_id = @environment_id
              AND o.lifecycle_generation = @lifecycle_generation
            """, connection, transaction);
        AddOwnerParameters(command, environmentFence.Owner);
        command.Parameters.AddWithValue(
            "lifecycle_generation",
            NpgsqlDbType.Bigint,
            environmentFence.LifecycleGeneration);
        command.Parameters.AddWithValue("volume_id", NpgsqlDbType.Text, volumeId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var snapshot = await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
            ? new EnvironmentWorkspaceVolumeSnapshot(
                environmentFence,
                volumeId,
                reader.GetInt64(1),
                reader.GetInt64(2),
                reader.GetInt64(3),
                Enum.Parse<EnvironmentWorkspaceVolumeState>(reader.GetString(4), ignoreCase: false),
                Enum.Parse<EnvironmentWorkspaceVolumeOperation>(reader.GetString(5), ignoreCase: false),
                ParseSpecification(reader.GetString(10)),
                ReadProviderResource(reader, 6, 7, 8, reader.GetInt64(2), "snapshot target"),
                ReadProviderBinding(reader, 9, ReadProviderResource(reader, 6, 7, 8, reader.GetInt64(2), "snapshot target")))
            : null;
        return snapshot;
    }

    /// <summary>Records the initial volume state and immutable specification under the owner fence.</summary>
    public async Task<EnvironmentWorkspaceVolumeSnapshot> CreateWorkspaceVolumeAsync(
        EnvironmentGenerationFence environmentFence,
        string volumeId,
        JsonElement specification,
        string idempotencyKey,
        CancellationToken cancellationToken)
    {
        if (specification.ValueKind != JsonValueKind.Object)
            throw new ArgumentException(
                "Create requires the immutable workspace-volume specification as a JSON object.",
                nameof(specification));
        var reservation = await ReserveWorkspaceVolumeOperationAsync(
            environmentFence,
            volumeId,
            expectedTransitionRevision: 0,
            expectedResourceGeneration: 0,
            expectedDataGeneration: 0,
            nextDataGeneration: null,
            EnvironmentWorkspaceVolumeOperation.Create,
            idempotencyKey,
            specification.GetRawText(),
            cancellationToken).ConfigureAwait(false);
        return new(
            environmentFence,
            volumeId,
            reservation.TargetTransitionRevision,
            reservation.TargetResourceGeneration,
            reservation.TargetDataGeneration,
            reservation.TargetPhase,
            EnvironmentWorkspaceVolumeOperation.Create,
            specification.Clone(),
            reservation.CurrentResource,
            reservation.CurrentProviderBinding);
    }

    /// <summary>Creates P1 volume metadata and retains its exact binding in the owner transaction.</summary>
    public async Task<EnvironmentWorkspaceVolumeSnapshot> CreateP1WorkspaceVolumeAsync(
        EnvironmentGenerationFence environmentFence,
        string volumeId,
        JsonElement specification,
        string idempotencyKey,
        P1InvocationBinding binding,
        CancellationToken cancellationToken,
        Func<CancellationToken, Task> beforeCommitCheck)
    {
        ArgumentNullException.ThrowIfNull(binding);
        ArgumentNullException.ThrowIfNull(beforeCommitCheck);
        if (specification.ValueKind != JsonValueKind.Object)
            throw new ArgumentException(
                "Create requires the immutable workspace-volume specification as a JSON object.",
                nameof(specification));
        var reservation = await ReserveWorkspaceVolumeOperationAsync(
            environmentFence,
            volumeId,
            expectedTransitionRevision: 0,
            expectedResourceGeneration: 0,
            expectedDataGeneration: 0,
            nextDataGeneration: null,
            EnvironmentWorkspaceVolumeOperation.Create,
            idempotencyKey,
            specification.GetRawText(),
            cancellationToken,
            binding,
            beforeCommitCheck).ConfigureAwait(false);
        return new(
            environmentFence,
            volumeId,
            reservation.TargetTransitionRevision,
            reservation.TargetResourceGeneration,
            reservation.TargetDataGeneration,
            reservation.TargetPhase,
            EnvironmentWorkspaceVolumeOperation.Create,
            specification.Clone(),
            reservation.CurrentResource,
            reservation.CurrentProviderBinding);
    }

    /// <summary>Reserves a provision operation against the current volume revision before calling the storage provider.</summary>
    public Task<EnvironmentWorkspaceVolumeTransitionReservation> ReserveWorkspaceVolumeProvisionAsync(
        EnvironmentGenerationFence environmentFence,
        string volumeId,
        long expectedTransitionRevision,
        long expectedResourceGeneration,
        long expectedDataGeneration,
        string idempotencyKey,
        CancellationToken cancellationToken) =>
        ReserveWorkspaceVolumeOperationAsync(
            environmentFence,
            volumeId,
            expectedTransitionRevision,
            expectedResourceGeneration,
            expectedDataGeneration,
            nextDataGeneration: null,
            EnvironmentWorkspaceVolumeOperation.Provision,
            idempotencyKey,
            specificationJson: null,
            cancellationToken);

    /// <summary>Reserves the P1 provider write and records the exact binding before any storage effect.</summary>
    public Task<EnvironmentWorkspaceVolumeTransitionReservation> ReserveP1WorkspaceVolumeProvisionAsync(
        EnvironmentGenerationFence environmentFence,
        string volumeId,
        long expectedTransitionRevision,
        long expectedResourceGeneration,
        long expectedDataGeneration,
        string idempotencyKey,
        P1InvocationBinding binding,
        CancellationToken cancellationToken,
        Func<CancellationToken, Task> beforeCommitCheck)
    {
        ArgumentNullException.ThrowIfNull(binding);
        ArgumentNullException.ThrowIfNull(beforeCommitCheck);
        return ReserveWorkspaceVolumeTransitionCoreAsync(
            new WorkspaceVolumeTransitionCommand(
                environmentFence,
                volumeId,
                expectedTransitionRevision,
                expectedResourceGeneration,
                expectedDataGeneration,
                NextDataGeneration: null,
                EnvironmentWorkspaceVolumeOperation.Provision,
                idempotencyKey,
                SpecificationJson: null),
            cancellationToken,
            binding,
            beforeCommitCheck);
    }

    /// <summary>Records the provider resource after checking the provision reservation and owner fence.</summary>
    public Task<EnvironmentWorkspaceVolumeTransitionResult> CompleteWorkspaceVolumeProvisionAsync(
        Guid operationId,
        EnvironmentGenerationFence environmentFence,
        bool effectMayHaveApplied,
        ProviderResourceRef? providerResource,
        WorkspaceVolumeProviderBindingSnapshot? providerBinding,
        bool effectVerified,
        CancellationToken cancellationToken) =>
        CompleteWorkspaceVolumeTransitionCoreAsync(
            operationId,
            environmentFence,
            EnvironmentWorkspaceVolumeOperation.Provision,
            effectMayHaveApplied,
            providerResource,
            providerBinding,
            effectVerified,
            durableFlushVerified: false,
            cancellationToken);

    /// <summary>Records the provider resource, optionally reconciling an ambiguous non-P1 provision.</summary>
    public Task<EnvironmentWorkspaceVolumeTransitionResult> CompleteWorkspaceVolumeProvisionAsync(
        Guid operationId,
        EnvironmentGenerationFence environmentFence,
        bool effectMayHaveApplied,
        ProviderResourceRef? providerResource,
        WorkspaceVolumeProviderBindingSnapshot? providerBinding,
        bool effectVerified,
        bool allowProvisionReconciliation,
        CancellationToken cancellationToken) =>
        CompleteWorkspaceVolumeTransitionCoreAsync(
            operationId,
            environmentFence,
            EnvironmentWorkspaceVolumeOperation.Provision,
            effectMayHaveApplied,
            providerResource,
            providerBinding,
            effectVerified,
            durableFlushVerified: false,
            cancellationToken,
            allowProvisionReconciliation: allowProvisionReconciliation);

    /// <summary>Commits the provider result with its invocation link; verified results require an authority recheck.</summary>
    public Task<EnvironmentWorkspaceVolumeTransitionResult> CompleteP1WorkspaceVolumeProvisionAsync(
        Guid operationId,
        EnvironmentGenerationFence environmentFence,
        bool effectMayHaveApplied,
        ProviderResourceRef? providerResource,
        WorkspaceVolumeProviderBindingSnapshot? providerBinding,
        bool effectVerified,
        P1InvocationBinding binding,
        CancellationToken cancellationToken,
        Func<CancellationToken, Task>? beforeCommitCheck = null) =>
        effectVerified && beforeCommitCheck is null
            ? throw new ArgumentNullException(nameof(beforeCommitCheck))
            : CompleteWorkspaceVolumeTransitionCoreAsync(
            operationId,
            environmentFence,
            EnvironmentWorkspaceVolumeOperation.Provision,
            effectMayHaveApplied,
            providerResource,
            providerBinding,
            effectVerified,
            durableFlushVerified: false,
            cancellationToken,
            beforeCommitCheck: beforeCommitCheck,
            p1Binding: binding);

    /// <summary>Marks a provision operation as reconciled under its Environment owner fence.</summary>
    public Task<EnvironmentWorkspaceVolumeTransitionResult> MarkWorkspaceVolumeProvisionReconciledAsync(
        Guid operationId,
        EnvironmentGenerationFence environmentFence,
        CancellationToken cancellationToken) =>
        MarkWorkspaceVolumeTransitionReconciledCoreAsync(
            operationId,
            environmentFence,
            EnvironmentWorkspaceVolumeOperation.Provision,
            cancellationToken);

    /// <summary>Reserves a replacement generation before provisioning the replacement storage resource.</summary>
    public Task<EnvironmentWorkspaceVolumeTransitionReservation> ReserveWorkspaceVolumeReplaceAsync(
        EnvironmentGenerationFence environmentFence,
        string volumeId,
        long expectedTransitionRevision,
        long expectedResourceGeneration,
        long expectedDataGeneration,
        string idempotencyKey,
        CancellationToken cancellationToken) =>
        ReserveWorkspaceVolumeOperationAsync(
            environmentFence,
            volumeId,
            expectedTransitionRevision,
            expectedResourceGeneration,
            expectedDataGeneration,
            nextDataGeneration: null,
            EnvironmentWorkspaceVolumeOperation.Replace,
            idempotencyKey,
            specificationJson: null,
            cancellationToken);

    /// <summary>Records the replacement resource and tracks cleanup of the resource it superseded.</summary>
    public Task<EnvironmentWorkspaceVolumeTransitionResult> CompleteWorkspaceVolumeReplaceAsync(
        Guid operationId,
        EnvironmentGenerationFence environmentFence,
        bool effectMayHaveApplied,
        ProviderResourceRef? providerResource,
        WorkspaceVolumeProviderBindingSnapshot? providerBinding,
        bool effectVerified,
        CancellationToken cancellationToken) =>
        CompleteWorkspaceVolumeTransitionCoreAsync(
            operationId,
            environmentFence,
            EnvironmentWorkspaceVolumeOperation.Replace,
            effectMayHaveApplied,
            providerResource,
            providerBinding,
            effectVerified,
            durableFlushVerified: false,
            cancellationToken);

    /// <summary>Marks a replacement operation as reconciled under its Environment owner fence.</summary>
    public Task<EnvironmentWorkspaceVolumeTransitionResult> MarkWorkspaceVolumeReplaceReconciledAsync(
        Guid operationId,
        EnvironmentGenerationFence environmentFence,
        CancellationToken cancellationToken) =>
        MarkWorkspaceVolumeTransitionReconciledCoreAsync(
            operationId,
            environmentFence,
            EnvironmentWorkspaceVolumeOperation.Replace,
            cancellationToken);

    /// <summary>Reserves binding of a provisioned volume to the Environment workspace.</summary>
    public Task<EnvironmentWorkspaceVolumeTransitionReservation> ReserveWorkspaceVolumeBindAsync(
        EnvironmentGenerationFence environmentFence,
        string volumeId,
        long expectedTransitionRevision,
        long expectedResourceGeneration,
        long expectedDataGeneration,
        string idempotencyKey,
        CancellationToken cancellationToken) =>
        ReserveWorkspaceVolumeOperationAsync(
            environmentFence,
            volumeId,
            expectedTransitionRevision,
            expectedResourceGeneration,
            expectedDataGeneration,
            nextDataGeneration: null,
            EnvironmentWorkspaceVolumeOperation.Bind,
            idempotencyKey,
            specificationJson: null,
            cancellationToken);

    /// <summary>Completes a volume bind only when its reservation and expected provider binding still match.</summary>
    public Task<EnvironmentWorkspaceVolumeTransitionResult> CompleteWorkspaceVolumeBindAsync(
        Guid operationId,
        EnvironmentGenerationFence environmentFence,
        bool effectMayHaveApplied,
        ProviderResourceRef? providerResource,
        bool effectVerified,
        CancellationToken cancellationToken) =>
        CompleteWorkspaceVolumeTransitionCoreAsync(
            operationId,
            environmentFence,
            EnvironmentWorkspaceVolumeOperation.Bind,
            effectMayHaveApplied,
            providerResource,
            providerBinding: null,
            effectVerified,
            durableFlushVerified: false,
            cancellationToken);

    /// <summary>Marks a bind operation as reconciled under its Environment owner fence.</summary>
    public Task<EnvironmentWorkspaceVolumeTransitionResult> MarkWorkspaceVolumeBindReconciledAsync(
        Guid operationId,
        EnvironmentGenerationFence environmentFence,
        CancellationToken cancellationToken) =>
        MarkWorkspaceVolumeTransitionReconciledCoreAsync(
            operationId,
            environmentFence,
            EnvironmentWorkspaceVolumeOperation.Bind,
            cancellationToken);

    /// <summary>Reserves unbinding of the volume from its current workspace attachment.</summary>
    public Task<EnvironmentWorkspaceVolumeTransitionReservation> ReserveWorkspaceVolumeUnbindAsync(
        EnvironmentGenerationFence environmentFence,
        string volumeId,
        long expectedTransitionRevision,
        long expectedResourceGeneration,
        long expectedDataGeneration,
        string idempotencyKey,
        CancellationToken cancellationToken) =>
        ReserveWorkspaceVolumeOperationAsync(
            environmentFence,
            volumeId,
            expectedTransitionRevision,
            expectedResourceGeneration,
            expectedDataGeneration,
            nextDataGeneration: null,
            EnvironmentWorkspaceVolumeOperation.Unbind,
            idempotencyKey,
            specificationJson: null,
            cancellationToken);

    /// <summary>Reserves unbinding of a disposable run-start volume under terminal cleanup verification.</summary>
    public Task<EnvironmentWorkspaceVolumeTransitionReservation> ReserveWorkspaceVolumeUnbindAsync(
        EnvironmentGenerationFence environmentFence,
        string volumeId,
        long expectedTransitionRevision,
        long expectedResourceGeneration,
        long expectedDataGeneration,
        string idempotencyKey,
        DisposableWorkspaceCleanupGuard disposableCleanupGuard,
        Func<CancellationToken, Task> beforeCommitCheck,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(disposableCleanupGuard);
        ArgumentNullException.ThrowIfNull(beforeCommitCheck);
        return ReserveWorkspaceVolumeTransitionCoreAsync(
            new WorkspaceVolumeTransitionCommand(
                environmentFence,
                volumeId,
                expectedTransitionRevision,
                expectedResourceGeneration,
                expectedDataGeneration,
                NextDataGeneration: null,
                EnvironmentWorkspaceVolumeOperation.Unbind,
                idempotencyKey,
                SpecificationJson: null),
            cancellationToken,
            beforeCommitCheck: beforeCommitCheck,
            disposableCleanupGuard: disposableCleanupGuard);
    }

    /// <summary>Records that the exact workspace volume attachment has been removed.</summary>
    public Task<EnvironmentWorkspaceVolumeTransitionResult> CompleteWorkspaceVolumeUnbindAsync(
        Guid operationId,
        EnvironmentGenerationFence environmentFence,
        bool effectMayHaveApplied,
        ProviderResourceRef? providerResource,
        bool effectVerified,
        CancellationToken cancellationToken) =>
        CompleteWorkspaceVolumeTransitionCoreAsync(
            operationId,
            environmentFence,
            EnvironmentWorkspaceVolumeOperation.Unbind,
            effectMayHaveApplied,
            providerResource,
            providerBinding: null,
            effectVerified,
            durableFlushVerified: false,
            cancellationToken);

    /// <summary>Marks an unbind operation as reconciled under its Environment owner fence.</summary>
    public Task<EnvironmentWorkspaceVolumeTransitionResult> MarkWorkspaceVolumeUnbindReconciledAsync(
        Guid operationId,
        EnvironmentGenerationFence environmentFence,
        CancellationToken cancellationToken) =>
        MarkWorkspaceVolumeTransitionReconciledCoreAsync(
            operationId,
            environmentFence,
            EnvironmentWorkspaceVolumeOperation.Unbind,
            cancellationToken);

    /// <summary>Reserves attachment of the workspace volume to a particular Sandbox placement.</summary>
    public Task<EnvironmentWorkspaceVolumeTransitionReservation> ReserveWorkspaceVolumeAttachAsync(
        EnvironmentGenerationFence environmentFence,
        string volumeId,
        long expectedTransitionRevision,
        long expectedResourceGeneration,
        long expectedDataGeneration,
        string idempotencyKey,
        CancellationToken cancellationToken) =>
        ReserveWorkspaceVolumeOperationAsync(
            environmentFence,
            volumeId,
            expectedTransitionRevision,
            expectedResourceGeneration,
            expectedDataGeneration,
            nextDataGeneration: null,
            EnvironmentWorkspaceVolumeOperation.Attach,
            idempotencyKey,
            specificationJson: null,
            cancellationToken);

    /// <summary>Completes an attachment only when the expected volume and Sandbox generations match.</summary>
    public Task<EnvironmentWorkspaceVolumeTransitionResult> CompleteWorkspaceVolumeAttachAsync(
        Guid operationId,
        EnvironmentGenerationFence environmentFence,
        bool effectMayHaveApplied,
        ProviderResourceRef? providerResource,
        bool effectVerified,
        CancellationToken cancellationToken) =>
        CompleteWorkspaceVolumeTransitionCoreAsync(
            operationId,
            environmentFence,
            EnvironmentWorkspaceVolumeOperation.Attach,
            effectMayHaveApplied,
            providerResource,
            providerBinding: null,
            effectVerified,
            durableFlushVerified: false,
            cancellationToken);

    /// <summary>Marks an attach operation as reconciled under its Environment owner fence.</summary>
    public Task<EnvironmentWorkspaceVolumeTransitionResult> MarkWorkspaceVolumeAttachReconciledAsync(
        Guid operationId,
        EnvironmentGenerationFence environmentFence,
        CancellationToken cancellationToken) =>
        MarkWorkspaceVolumeTransitionReconciledCoreAsync(
            operationId,
            environmentFence,
            EnvironmentWorkspaceVolumeOperation.Attach,
            cancellationToken);

    /// <summary>Reserves detachment from the current Sandbox placement.</summary>
    public Task<EnvironmentWorkspaceVolumeTransitionReservation> ReserveWorkspaceVolumeDetachAsync(
        EnvironmentGenerationFence environmentFence,
        string volumeId,
        long expectedTransitionRevision,
        long expectedResourceGeneration,
        long expectedDataGeneration,
        string idempotencyKey,
        CancellationToken cancellationToken) =>
        ReserveWorkspaceVolumeDetachAsync(
            environmentFence,
            volumeId,
            expectedTransitionRevision,
            expectedResourceGeneration,
            expectedDataGeneration,
            idempotencyKey,
            releaseGuard: null,
            cancellationToken);

    /// <summary>Reserves detachment after verifying an Unknown Sandbox release guard under the owner lock.</summary>
    public Task<EnvironmentWorkspaceVolumeTransitionReservation> ReserveWorkspaceVolumeDetachAsync(
        EnvironmentGenerationFence environmentFence,
        string volumeId,
        long expectedTransitionRevision,
        long expectedResourceGeneration,
        long expectedDataGeneration,
        string idempotencyKey,
        SandboxReleaseDetachGuard? releaseGuard,
        CancellationToken cancellationToken) =>
        ReserveWorkspaceVolumeOperationAsync(
            environmentFence,
            volumeId,
            expectedTransitionRevision,
            expectedResourceGeneration,
            expectedDataGeneration,
            nextDataGeneration: null,
            EnvironmentWorkspaceVolumeOperation.Detach,
            idempotencyKey,
            specificationJson: null,
            cancellationToken,
            releaseGuard: releaseGuard);

    /// <summary>Records the detach result for the exact Sandbox and volume generations.</summary>
    public Task<EnvironmentWorkspaceVolumeTransitionResult> CompleteWorkspaceVolumeDetachAsync(
        Guid operationId,
        EnvironmentGenerationFence environmentFence,
        bool effectMayHaveApplied,
        ProviderResourceRef? providerResource,
        bool effectVerified,
        CancellationToken cancellationToken,
        Func<CancellationToken, Task>? beforeCommitCheck = null) =>
        CompleteWorkspaceVolumeDetachAsync(
            operationId,
            environmentFence,
            effectMayHaveApplied,
            providerResource,
            effectVerified,
            releaseGuard: null,
            cancellationToken,
            beforeCommitCheck);

    /// <summary>Records the detach result after verifying an Unknown Sandbox release guard under the owner lock.</summary>
    public Task<EnvironmentWorkspaceVolumeTransitionResult> CompleteWorkspaceVolumeDetachAsync(
        Guid operationId,
        EnvironmentGenerationFence environmentFence,
        bool effectMayHaveApplied,
        ProviderResourceRef? providerResource,
        bool effectVerified,
        SandboxReleaseDetachGuard? releaseGuard,
        CancellationToken cancellationToken,
        Func<CancellationToken, Task>? beforeCommitCheck = null) =>
        CompleteWorkspaceVolumeTransitionCoreAsync(
            operationId,
            environmentFence,
            EnvironmentWorkspaceVolumeOperation.Detach,
            effectMayHaveApplied,
            providerResource,
            providerBinding: null,
            effectVerified,
            durableFlushVerified: false,
            cancellationToken,
            beforeCommitCheck: beforeCommitCheck,
            releaseGuard: releaseGuard);

    /// <summary>Marks a detach operation as reconciled under its Environment owner fence.</summary>
    public Task<EnvironmentWorkspaceVolumeTransitionResult> MarkWorkspaceVolumeDetachReconciledAsync(
        Guid operationId,
        EnvironmentGenerationFence environmentFence,
        CancellationToken cancellationToken) =>
        MarkWorkspaceVolumeTransitionReconciledCoreAsync(
            operationId,
            environmentFence,
            EnvironmentWorkspaceVolumeOperation.Detach,
            cancellationToken);

    /// <summary>Reserves a workspace data flush before external work and binds it to the current data generation.</summary>
    public Task<EnvironmentWorkspaceVolumeTransitionReservation> ReserveWorkspaceVolumeFlushAsync(
        EnvironmentGenerationFence environmentFence,
        string volumeId,
        long expectedTransitionRevision,
        long expectedResourceGeneration,
        long expectedDataGeneration,
        long nextDataGeneration,
        string idempotencyKey,
        CancellationToken cancellationToken) =>
        ReserveWorkspaceVolumeOperationAsync(
            environmentFence,
            volumeId,
            expectedTransitionRevision,
            expectedResourceGeneration,
            expectedDataGeneration,
            nextDataGeneration,
            EnvironmentWorkspaceVolumeOperation.Flush,
            idempotencyKey,
            specificationJson: null,
            cancellationToken);

    /// <summary>Records the flush result and advances the data generation only on verified completion.</summary>
    public Task<EnvironmentWorkspaceVolumeTransitionResult> CompleteWorkspaceVolumeFlushAsync(
        Guid operationId,
        EnvironmentGenerationFence environmentFence,
        bool effectMayHaveApplied,
        ProviderResourceRef? providerResource,
        bool effectVerified,
        bool durableFlushVerified,
        CancellationToken cancellationToken) =>
        CompleteWorkspaceVolumeTransitionCoreAsync(
            operationId,
            environmentFence,
            EnvironmentWorkspaceVolumeOperation.Flush,
            effectMayHaveApplied,
            providerResource,
            providerBinding: null,
            effectVerified,
            durableFlushVerified,
            cancellationToken);

    /// <summary>Records the flush result and any validated producer evidence for later resume checks.</summary>
    public Task<EnvironmentWorkspaceVolumeTransitionResult> CompleteWorkspaceVolumeFlushAsync(
        Guid operationId,
        EnvironmentGenerationFence environmentFence,
        bool effectMayHaveApplied,
        WorkspaceVolumeFlushEvidence? evidence,
        bool effectVerified,
        CancellationToken cancellationToken,
        Func<CancellationToken, Task>? beforeCommitCheck = null)
    {
        if (effectVerified && evidence is null)
            throw new ArgumentException("A verified workspace flush requires its complete producer evidence.",
                nameof(evidence));
        return CompleteWorkspaceVolumeTransitionCoreAsync(
            operationId, environmentFence, EnvironmentWorkspaceVolumeOperation.Flush,
            effectMayHaveApplied, evidence?.Receipt.Resource, providerBinding: null,
            effectVerified, durableFlushVerified: effectVerified, cancellationToken, evidence, beforeCommitCheck);
    }

    /// <summary>Marks a flush operation as reconciled under its Environment owner fence.</summary>
    public Task<EnvironmentWorkspaceVolumeTransitionResult> MarkWorkspaceVolumeFlushReconciledAsync(
        Guid operationId,
        EnvironmentGenerationFence environmentFence,
        CancellationToken cancellationToken) =>
        MarkWorkspaceVolumeTransitionReconciledCoreAsync(
            operationId,
            environmentFence,
            EnvironmentWorkspaceVolumeOperation.Flush,
            cancellationToken);

    /// <summary>Reserves release only after the caller has satisfied the volume's detach and flush requirements.</summary>
    public Task<EnvironmentWorkspaceVolumeTransitionReservation> ReserveWorkspaceVolumeReleaseAsync(
        EnvironmentGenerationFence environmentFence,
        string volumeId,
        long expectedTransitionRevision,
        long expectedResourceGeneration,
        long expectedDataGeneration,
        string idempotencyKey,
        CancellationToken cancellationToken) =>
        ReserveWorkspaceVolumeOperationAsync(
            environmentFence,
            volumeId,
            expectedTransitionRevision,
            expectedResourceGeneration,
            expectedDataGeneration,
            nextDataGeneration: null,
            EnvironmentWorkspaceVolumeOperation.Release,
            idempotencyKey,
            specificationJson: null,
            cancellationToken);

    /// <summary>Reserves release of a disposable run-start volume under terminal cleanup verification.</summary>
    public Task<EnvironmentWorkspaceVolumeTransitionReservation> ReserveWorkspaceVolumeReleaseAsync(
        EnvironmentGenerationFence environmentFence,
        string volumeId,
        long expectedTransitionRevision,
        long expectedResourceGeneration,
        long expectedDataGeneration,
        string idempotencyKey,
        DisposableWorkspaceCleanupGuard disposableCleanupGuard,
        Func<CancellationToken, Task> beforeCommitCheck,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(disposableCleanupGuard);
        ArgumentNullException.ThrowIfNull(beforeCommitCheck);
        return ReserveWorkspaceVolumeTransitionCoreAsync(
            new WorkspaceVolumeTransitionCommand(
                environmentFence,
                volumeId,
                expectedTransitionRevision,
                expectedResourceGeneration,
                expectedDataGeneration,
                NextDataGeneration: null,
                EnvironmentWorkspaceVolumeOperation.Release,
                idempotencyKey,
                SpecificationJson: null),
            cancellationToken,
            beforeCommitCheck: beforeCommitCheck,
            disposableCleanupGuard: disposableCleanupGuard);
    }

    /// <summary>Reads the flush evidence recorded for a particular volume transition revision.</summary>
    public Task<WorkspaceVolumeFlushEvidence?> GetWorkspaceVolumeFlushEvidenceAsync(
        EnvironmentGenerationFence environmentFence,
        string volumeId,
        long targetTransitionRevision,
        CancellationToken cancellationToken) =>
        GetRetainedWorkspaceVolumeFlushEvidenceAsync(
            environmentFence, environmentFence, volumeId, targetTransitionRevision, cancellationToken);

    /// <summary>Reads retained flush evidence for a source Environment lifecycle generation.</summary>
    public async Task<WorkspaceVolumeFlushEvidence?> GetRetainedWorkspaceVolumeFlushEvidenceAsync(
        EnvironmentGenerationFence currentFence,
        EnvironmentGenerationFence sourceFence,
        string volumeId,
        long targetTransitionRevision,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(currentFence);
        ArgumentNullException.ThrowIfNull(sourceFence);
        if (sourceFence.Owner != currentFence.Owner ||
            sourceFence.LifecycleGeneration > currentFence.LifecycleGeneration)
            throw new ArgumentException("Retained workspace evidence must belong to the current Environment owner.");
        ArgumentException.ThrowIfNullOrWhiteSpace(volumeId);
        if (targetTransitionRevision < 1)
            throw new ArgumentOutOfRangeException(nameof(targetTransitionRevision));
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await AcquireOwnerLockAsync(connection, transaction, currentFence.Owner, cancellationToken)
            .ConfigureAwait(false);
        await RequireActiveInTransactionAsync(connection, transaction, currentFence, cancellationToken)
            .ConfigureAwait(false);
        WorkspaceVolumeOperation? operation;
        await using (var command = new NpgsqlCommand($"""
            SELECT effect_kind, operation_id, lifecycle_generation, resource_id,
                   expected_transition_revision, expected_resource_generation, expected_data_generation,
                   target_transition_revision, target_resource_generation, target_data_generation,
                   target_volume_state, operation, idempotency_key, request_fingerprint,
                   effect_state, created_at, completed_at, specification_json,
                   expected_provider_seam, expected_provider_id, expected_provider_resource_id,
                   target_provider_seam, target_provider_id, target_provider_resource_id,
                   expected_provider_binding_json, target_provider_binding_json, flush_evidence_json
            FROM {OwnerEffects}
            WHERE tenant_id = @tenant_id AND project_id = @project_id
              AND run_id = @run_id AND environment_id = @environment_id
              AND lifecycle_generation = @lifecycle_generation
              AND effect_kind = 'WorkspaceVolume' AND operation = 'Flush' AND effect_state = 'Completed'
              AND resource_id = @volume_id AND target_transition_revision = @target_transition_revision
            """, connection, transaction))
        {
            AddOwnerParameters(command, currentFence.Owner);
            command.Parameters.AddWithValue("lifecycle_generation", sourceFence.LifecycleGeneration);
            command.Parameters.AddWithValue("volume_id", volumeId);
            command.Parameters.AddWithValue("target_transition_revision", targetTransitionRevision);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            operation = await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
                ? ReadWorkspaceVolumeOperation(reader, currentFence.Owner) : null;
        }
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return operation?.FlushEvidence;
    }

    /// <summary>Records the provider's Release result after checking the exact reservation.</summary>
    public Task<EnvironmentWorkspaceVolumeTransitionResult> CompleteWorkspaceVolumeReleaseAsync(
        Guid operationId,
        EnvironmentGenerationFence environmentFence,
        bool effectMayHaveApplied,
        bool releaseVerified,
        CancellationToken cancellationToken) =>
        CompleteWorkspaceVolumeTransitionCoreAsync(
            operationId,
            environmentFence,
            EnvironmentWorkspaceVolumeOperation.Release,
            effectMayHaveApplied,
            providerResource: null,
            providerBinding: null,
            releaseVerified,
            durableFlushVerified: false,
            cancellationToken);

    /// <summary>Marks a release operation as reconciled under its Environment owner fence.</summary>
    public Task<EnvironmentWorkspaceVolumeTransitionResult> MarkWorkspaceVolumeReleaseReconciledAsync(
        Guid operationId,
        EnvironmentGenerationFence environmentFence,
        CancellationToken cancellationToken) =>
        MarkWorkspaceVolumeTransitionReconciledCoreAsync(
            operationId,
            environmentFence,
            EnvironmentWorkspaceVolumeOperation.Release,
            cancellationToken);

    /// <summary>Claims pending or expired cleanup with a bounded lease so only one worker processes it at a time.</summary>
    public async Task<EnvironmentWorkspaceVolumeCleanupLease?> ClaimWorkspaceVolumeCleanupAsync(
        EnvironmentGenerationFence environmentFence,
        Guid? sourceReplaceOperationId,
        TimeSpan leaseDuration,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(environmentFence);
        if (sourceReplaceOperationId == Guid.Empty)
            throw new ArgumentException("A source replace operation ID cannot be empty.", nameof(sourceReplaceOperationId));
        if (leaseDuration <= TimeSpan.Zero || leaseDuration > TimeSpan.FromMinutes(5))
            throw new ArgumentOutOfRangeException(nameof(leaseDuration));

        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await AcquireOwnerLockAsync(connection, transaction, environmentFence.Owner, cancellationToken)
            .ConfigureAwait(false);
        await RequireActiveInTransactionAsync(connection, transaction, environmentFence, cancellationToken)
            .ConfigureAwait(false);

        var leaseId = Guid.NewGuid();
        // Do not clean an old resource while the latest completed state still uses its generation.
        await using var command = new NpgsqlCommand($"""
            WITH candidate AS (
                SELECT work.work_id
                FROM {WorkspaceVolumeCleanup} AS work
                JOIN {Owners} AS owner
                  ON owner.tenant_id = work.tenant_id
                 AND owner.project_id = work.project_id
                 AND owner.run_id = work.run_id
                 AND owner.environment_id = work.environment_id
                WHERE work.tenant_id = @tenant_id AND work.project_id = @project_id
                  AND work.run_id = @run_id AND work.environment_id = @environment_id
                  AND owner.lifecycle_generation = @lifecycle_generation
                  AND owner.state = 'Active'
                  AND (@source_replace_operation_id IS NULL
                       OR work.source_replace_operation_id = @source_replace_operation_id)
                  AND (work.state = 'Pending'
                       OR (work.state = 'Leased' AND work.lease_expires_at <= clock_timestamp()))
                  AND NOT EXISTS (
                      SELECT 1
                      FROM {OwnerEffects} AS latest
                      WHERE latest.tenant_id = work.tenant_id
                        AND latest.project_id = work.project_id
                        AND latest.run_id = work.run_id
                        AND latest.environment_id = work.environment_id
                        AND latest.effect_kind = 'WorkspaceVolume'
                        AND latest.resource_id = work.volume_id
                        AND latest.effect_state = 'Completed'
                        AND latest.target_transition_revision = (
                            SELECT max(current_effect.target_transition_revision)
                            FROM {OwnerEffects} AS current_effect
                            WHERE current_effect.tenant_id = work.tenant_id
                              AND current_effect.project_id = work.project_id
                              AND current_effect.run_id = work.run_id
                              AND current_effect.environment_id = work.environment_id
                              AND current_effect.effect_kind = 'WorkspaceVolume'
                              AND current_effect.resource_id = work.volume_id
                              AND current_effect.effect_state = 'Completed')
                        AND latest.target_resource_generation = work.resource_generation
                        AND latest.target_volume_state <> 'Released')
                ORDER BY work.created_at, work.work_id
                LIMIT 1
                FOR UPDATE OF work SKIP LOCKED
            )
            UPDATE {WorkspaceVolumeCleanup} AS work
            SET state = 'Leased',
                lease_revision = work.lease_revision + 1,
                lease_id = @lease_id,
                lease_expires_at = clock_timestamp() + @lease_duration,
                updated_at = clock_timestamp()
            FROM candidate
            WHERE work.work_id = candidate.work_id
            RETURNING work.work_id, work.lifecycle_generation,
                      work.source_replace_operation_id, work.volume_id,
                      work.resource_generation, work.release_request_json,
                      work.lease_revision, work.lease_id, work.lease_expires_at
            """, connection, transaction);
        AddOwnerParameters(command, environmentFence.Owner);
        command.Parameters.AddWithValue(
            "lifecycle_generation",
            NpgsqlDbType.Bigint,
            environmentFence.LifecycleGeneration);
        command.Parameters.AddWithValue(
            "source_replace_operation_id",
            NpgsqlDbType.Uuid,
            (object?)sourceReplaceOperationId ?? DBNull.Value);
        command.Parameters.AddWithValue("lease_id", NpgsqlDbType.Uuid, leaseId);
        command.Parameters.AddWithValue("lease_duration", NpgsqlDbType.Interval, leaseDuration);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            await reader.DisposeAsync().ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return null;
        }
        var releaseRequest = JsonSerializer.Deserialize<WorkspaceVolumeReleaseRequest>(
            reader.GetString(5),
            JsonOptions)
            ?? throw new EnvironmentLifecycleException(
                "environment_volume_cleanup_corrupt",
                "The persisted workspace-volume cleanup release request is empty.");
        var lease = new EnvironmentWorkspaceVolumeCleanupLease(
            reader.GetGuid(0),
            environmentFence,
            reader.GetGuid(2),
            reader.GetInt64(1),
            reader.GetString(3),
            reader.GetInt64(4),
            releaseRequest,
            reader.GetInt64(6),
            reader.GetGuid(7),
            reader.GetFieldValue<DateTimeOffset>(8)).Validate();
        await reader.DisposeAsync().ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return lease;
    }

    /// <summary>Completes released cleanup or blocks retained work using the supplied lease.</summary>
    public async Task<EnvironmentWorkspaceVolumeCleanupStatus> CompleteWorkspaceVolumeCleanupAsync(
        EnvironmentWorkspaceVolumeCleanupLease lease,
        WorkspaceVolumeReleaseReceipt receipt,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(lease);
        ArgumentNullException.ThrowIfNull(receipt);
        lease.Validate();
        _ = receipt.ValidateFor(lease.ReleaseRequest);
        var cleanupState = receipt.Disposition switch
        {
            WorkspaceVolumeReleaseDisposition.Released => EnvironmentWorkspaceVolumeCleanupState.Completed,
            WorkspaceVolumeReleaseDisposition.Retained => EnvironmentWorkspaceVolumeCleanupState.Blocked,
            _ => throw new ArgumentOutOfRangeException(nameof(receipt), "Cleanup requires a verified release or retain receipt.")
        };
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await AcquireOwnerLockAsync(connection, transaction, lease.Fence.Owner, cancellationToken)
            .ConfigureAwait(false);
        await using var command = new NpgsqlCommand($"""
            UPDATE {WorkspaceVolumeCleanup} AS work
            SET state = @state,
                lease_id = NULL,
                lease_expires_at = NULL,
                completed_at = CASE WHEN @state = 'Completed' THEN clock_timestamp() ELSE NULL END,
                updated_at = clock_timestamp()
            FROM {Owners} AS owner
            WHERE work.work_id = @work_id
              AND work.tenant_id = @tenant_id AND work.project_id = @project_id
              AND work.run_id = @run_id AND work.environment_id = @environment_id
              AND work.source_replace_operation_id = @source_replace_operation_id
              AND work.lifecycle_generation = @source_lifecycle_generation
              AND work.resource_generation = @resource_generation
              AND work.state = 'Leased'
              AND work.lease_revision = @lease_revision
              AND work.lease_id = @lease_id
              AND work.lease_expires_at > clock_timestamp()
              AND work.release_request_json = @release_request_json
              AND owner.tenant_id = work.tenant_id AND owner.project_id = work.project_id
              AND owner.run_id = work.run_id AND owner.environment_id = work.environment_id
              AND owner.lifecycle_generation = @lifecycle_generation
              AND owner.state = 'Active'
            RETURNING work.work_id, work.source_replace_operation_id, work.volume_id,
                      work.resource_generation, work.state, work.lease_revision,
                      work.lease_expires_at
            """, connection, transaction);
        AddCleanupLeaseParameters(command, lease);
        command.Parameters.AddWithValue("state", NpgsqlDbType.Text, cleanupState.ToString());
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            throw new EnvironmentLifecycleException(
                "environment_volume_cleanup_lease_stale",
                "The workspace-volume cleanup lease is stale, expired, or no longer owner-authorized.");
        var status = ReadCleanupStatus(reader);
        await reader.DisposeAsync().ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return status;
    }

    /// <summary>Returns a cleanup claim to the pending queue when its worker cannot finish processing it.</summary>
    public async Task ReleaseWorkspaceVolumeCleanupLeaseAsync(
        EnvironmentWorkspaceVolumeCleanupLease lease,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(lease);
        lease.Validate();
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await AcquireOwnerLockAsync(connection, transaction, lease.Fence.Owner, cancellationToken)
            .ConfigureAwait(false);
        await using var command = new NpgsqlCommand($"""
            UPDATE {WorkspaceVolumeCleanup} AS work
            SET state = 'Pending',
                lease_id = NULL,
                lease_expires_at = NULL,
                updated_at = clock_timestamp()
            FROM {Owners} AS owner
            WHERE work.work_id = @work_id
              AND work.tenant_id = @tenant_id AND work.project_id = @project_id
              AND work.run_id = @run_id AND work.environment_id = @environment_id
              AND work.source_replace_operation_id = @source_replace_operation_id
              AND work.lifecycle_generation = @source_lifecycle_generation
              AND work.resource_generation = @resource_generation
              AND work.state = 'Leased'
              AND work.lease_revision = @lease_revision
              AND work.lease_id = @lease_id
              AND work.lease_expires_at > clock_timestamp()
              AND owner.tenant_id = work.tenant_id AND owner.project_id = work.project_id
              AND owner.run_id = work.run_id AND owner.environment_id = work.environment_id
              AND owner.lifecycle_generation = @lifecycle_generation
              AND owner.state = 'Active'
            """, connection, transaction);
        AddCleanupLeaseParameters(command, lease);
        if (await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) != 1)
            throw new EnvironmentLifecycleException(
                "environment_volume_cleanup_lease_stale",
                "The workspace-volume cleanup lease is stale, expired, or no longer owner-authorized.");
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Reads cleanup status for one owner, returning null when no matching cleanup exists.</summary>
    public async Task<EnvironmentWorkspaceVolumeCleanupStatus?> GetWorkspaceVolumeCleanupStatusAsync(
        EnvironmentGenerationFence environmentFence,
        Guid sourceReplaceOperationId,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(environmentFence);
        if (sourceReplaceOperationId == Guid.Empty)
            throw new ArgumentException(
                "A source replace operation ID cannot be empty.",
                nameof(sourceReplaceOperationId));
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        // Cleanup records stay visible to the active owner after their source generation ends.
        await using var command = new NpgsqlCommand($"""
            SELECT work_id, source_replace_operation_id, volume_id, resource_generation,
                   work.state, lease_revision, lease_expires_at
            FROM {WorkspaceVolumeCleanup} AS work
            JOIN {Owners} AS owner
              ON owner.tenant_id = work.tenant_id AND owner.project_id = work.project_id
             AND owner.run_id = work.run_id AND owner.environment_id = work.environment_id
            WHERE work.tenant_id = @tenant_id AND work.project_id = @project_id
              AND work.run_id = @run_id AND work.environment_id = @environment_id
              AND owner.lifecycle_generation = @lifecycle_generation AND owner.state = 'Active'
              AND work.lifecycle_generation <= @lifecycle_generation
              AND work.source_replace_operation_id = @source_replace_operation_id
            """, connection);
        AddOwnerParameters(command, environmentFence.Owner);
        command.Parameters.AddWithValue(
            "lifecycle_generation",
            NpgsqlDbType.Bigint,
            environmentFence.LifecycleGeneration);
        command.Parameters.AddWithValue(
            "source_replace_operation_id",
            NpgsqlDbType.Uuid,
            sourceReplaceOperationId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
            ? ReadCleanupStatus(reader)
            : null;
    }

    /// <summary>Builds the transition command and reserves it under the current Environment owner fence.</summary>
    private Task<EnvironmentWorkspaceVolumeTransitionReservation> ReserveWorkspaceVolumeOperationAsync(
        EnvironmentGenerationFence environmentFence,
        string volumeId,
        long expectedTransitionRevision,
        long expectedResourceGeneration,
        long expectedDataGeneration,
        long? nextDataGeneration,
        EnvironmentWorkspaceVolumeOperation operation,
        string idempotencyKey,
        string? specificationJson,
        CancellationToken cancellationToken,
        P1InvocationBinding? p1Binding = null,
        Func<CancellationToken, Task>? beforeCommitCheck = null,
        SandboxReleaseDetachGuard? releaseGuard = null) =>
        ReserveWorkspaceVolumeTransitionCoreAsync(
            new WorkspaceVolumeTransitionCommand(
                environmentFence,
                volumeId,
                expectedTransitionRevision,
                expectedResourceGeneration,
                expectedDataGeneration,
                nextDataGeneration,
                operation,
                idempotencyKey,
                specificationJson),
            cancellationToken,
            p1Binding,
            beforeCommitCheck,
            releaseGuard);

    /// <summary>Locks the owner, validates expected volume revisions, and records an idempotent provider reservation.</summary>
    private async Task<EnvironmentWorkspaceVolumeTransitionReservation> ReserveWorkspaceVolumeTransitionCoreAsync(
        WorkspaceVolumeTransitionCommand request,
        CancellationToken cancellationToken,
        P1InvocationBinding? p1Binding = null,
        Func<CancellationToken, Task>? beforeCommitCheck = null,
        SandboxReleaseDetachGuard? releaseGuard = null,
        DisposableWorkspaceCleanupGuard? disposableCleanupGuard = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        ValidateWorkspaceVolumeCommand(request);
        var fingerprint = WorkspaceVolumeFingerprint(request);
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await AcquireOwnerLockAsync(connection, transaction, request.EnvironmentFence.Owner, cancellationToken)
            .ConfigureAwait(false);
        await RequireActiveInTransactionAsync(connection, transaction, request.EnvironmentFence, cancellationToken)
            .ConfigureAwait(false);
        if (releaseGuard is not null)
            await RequireSandboxUnknownReleaseGuardAsync(
                connection,
                transaction,
                request.EnvironmentFence.Owner,
                request.EnvironmentFence.LifecycleGeneration,
                releaseGuard,
                cancellationToken).ConfigureAwait(false);
        if (p1Binding is not null)
        {
            await EnvironmentP1CreationLinkStore.RequireRetainedResourceLinkAsync(
                connection,
                transaction,
                request.EnvironmentFence.Owner,
                "Environment",
                request.EnvironmentFence.Owner.EnvironmentId,
                request.EnvironmentFence.LifecycleGeneration,
                p1Binding,
                cancellationToken).ConfigureAwait(false);
            if (request.Operation != EnvironmentWorkspaceVolumeOperation.Create)
                await EnvironmentP1CreationLinkStore.RequireRetainedResourceLinkAsync(
                    connection,
                    transaction,
                    request.EnvironmentFence.Owner,
                    "WorkspaceVolumeMetadata",
                    request.VolumeId,
                    request.EnvironmentFence.LifecycleGeneration,
                    p1Binding,
                    cancellationToken).ConfigureAwait(false);
        }

        var current = await ReadWorkspaceVolumeStateAsync(
            connection,
            transaction,
            request.EnvironmentFence.Owner,
            request.VolumeId,
            cancellationToken).ConfigureAwait(false);
        var createSpecification = request.Operation is EnvironmentWorkspaceVolumeOperation.Replace or
            EnvironmentWorkspaceVolumeOperation.Unbind or
            EnvironmentWorkspaceVolumeOperation.Release
            ? await ReadWorkspaceVolumeCreateSpecificationAsync(
                connection, transaction, request.EnvironmentFence.Owner, request.VolumeId, cancellationToken)
                .ConfigureAwait(false)
            : null;
        if (request.Operation == EnvironmentWorkspaceVolumeOperation.Replace &&
            createSpecification is not null &&
            createSpecification.IsDisposableRunStartProfile())
            throw new EnvironmentLifecycleException(
                "environment_volume_replace_unsupported",
                "Disposable run-owned workspace volumes do not support generic storage-generation replacement.");

        var previous = await ReadWorkspaceVolumeOperationByIdempotencyAsync(
            connection,
            transaction,
            request.EnvironmentFence.Owner,
            request.VolumeId,
            request.IdempotencyKey,
            cancellationToken).ConfigureAwait(false);
        if (previous is not null)
        {
            if (!string.Equals(previous.Value.Fingerprint, fingerprint, StringComparison.Ordinal))
                throw new EnvironmentLifecycleException(
                    "environment_volume_idempotency_conflict",
                    "The workspace-volume idempotency key was already used for a different owner transition.");
            if (request.Operation is EnvironmentWorkspaceVolumeOperation.Unbind or
                    EnvironmentWorkspaceVolumeOperation.Release &&
                createSpecification is not null &&
                createSpecification.IsDisposableRunStartProfile())
                await RequireDisposableWorkspaceCleanupGuardAsync(
                    connection,
                    transaction,
                    request.EnvironmentFence,
                    request.VolumeId,
                    request.Operation,
                    request.ExpectedResourceGeneration,
                    createSpecification,
                    current,
                    previous.Value.Operation,
                    disposableCleanupGuard,
                    beforeCommitCheck,
                    cancellationToken).ConfigureAwait(false);
            if (p1Binding is not null)
                await EnvironmentP1CreationLinkStore.RequireSameBindingAsync(
                    connection,
                    transaction,
                    request.EnvironmentFence.Owner,
                    previous.Value.Operation.OperationId,
                    previous.Value.Operation.Operation == EnvironmentWorkspaceVolumeOperation.Create
                        ? "WorkspaceVolumeMetadata"
                        : "WorkspaceVolume",
                    request.VolumeId,
                    request.EnvironmentFence.LifecycleGeneration,
                    p1Binding,
                    cancellationToken).ConfigureAwait(false);
            if (beforeCommitCheck is not null)
                await beforeCommitCheck(cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return ToVolumeReservation(previous.Value.Operation, replayed: true);
        }

        if (request.Operation is EnvironmentWorkspaceVolumeOperation.Unbind or
                EnvironmentWorkspaceVolumeOperation.Release &&
            createSpecification is not null &&
            createSpecification.IsDisposableRunStartProfile())
            await RequireDisposableWorkspaceCleanupGuardAsync(
                connection,
                transaction,
                request.EnvironmentFence,
                request.VolumeId,
                request.Operation,
                request.ExpectedResourceGeneration,
                createSpecification,
                current,
                replayedOperation: null,
                disposableCleanupGuard,
                beforeCommitCheck,
                cancellationToken).ConfigureAwait(false);

        var transitionTarget = ValidateWorkspaceVolumeTransition(request, current);
        await using (var pending = new NpgsqlCommand($"""
            SELECT EXISTS (
                SELECT 1 FROM {OwnerEffects}
                WHERE tenant_id = @tenant_id AND project_id = @project_id
                  AND run_id = @run_id AND environment_id = @environment_id
                  AND effect_kind = 'WorkspaceVolume'
                  AND resource_id = @volume_id
                  AND effect_state IN ('Reserved', 'ReconciliationRequired'))
            """, connection, transaction))
        {
            AddOwnerParameters(pending, request.EnvironmentFence.Owner);
            pending.Parameters.AddWithValue("volume_id", NpgsqlDbType.Text, request.VolumeId);
            if (await pending.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is true)
                throw new EnvironmentLifecycleException(
                    "environment_volume_transition_busy",
                    "Another owner-fenced workspace-volume transition is in progress or requires reconciliation.");
        }

        var now = timeProvider.GetUtcNow();
        // Create metadata and release of an unprovisioned request need no provider call.
        var ownerOnlyTransition = request.Operation == EnvironmentWorkspaceVolumeOperation.Create ||
            (request.Operation == EnvironmentWorkspaceVolumeOperation.Release &&
             request.ExpectedResourceGeneration == 0);
        var expectedResource = current?.Resource;
        var targetResource = request.Operation is EnvironmentWorkspaceVolumeOperation.Create or
            EnvironmentWorkspaceVolumeOperation.Provision or
            EnvironmentWorkspaceVolumeOperation.Replace or
            EnvironmentWorkspaceVolumeOperation.Release
                ? null
                : current?.Resource;
        var expectedProviderBinding = current?.ProviderBinding;
        var targetProviderBinding = request.Operation is EnvironmentWorkspaceVolumeOperation.Create or
            EnvironmentWorkspaceVolumeOperation.Provision or
            EnvironmentWorkspaceVolumeOperation.Replace or
            EnvironmentWorkspaceVolumeOperation.Release
                ? null
                : current?.ProviderBinding;
        var operation = new WorkspaceVolumeOperation(
            Guid.NewGuid(),
            request.EnvironmentFence.Owner,
            request.EnvironmentFence.LifecycleGeneration,
            request.VolumeId,
            request.ExpectedTransitionRevision,
            request.ExpectedResourceGeneration,
            request.ExpectedDataGeneration,
            checked(request.ExpectedTransitionRevision + 1),
            transitionTarget.ResourceGeneration,
            transitionTarget.DataGeneration,
            transitionTarget.State,
            request.Operation,
            request.IdempotencyKey,
            fingerprint,
            ownerOnlyTransition
                ? EnvironmentWorkspaceVolumeTransitionState.Completed
                : EnvironmentWorkspaceVolumeTransitionState.Reserved,
            now,
            ownerOnlyTransition ? now : null,
            request.SpecificationJson,
            expectedResource,
            targetResource,
            expectedProviderBinding,
            targetProviderBinding);
        if (p1Binding is not null)
            await beforeCommitCheck!(cancellationToken).ConfigureAwait(false);
        await InsertWorkspaceVolumeOwnerEffectAsync(
            connection, transaction, operation, cancellationToken).ConfigureAwait(false);
        if (p1Binding is not null)
        {
            if (request.Operation == EnvironmentWorkspaceVolumeOperation.Create)
                await EnvironmentP1CreationLinkStore.InsertCompletedWorkspaceVolumeMetadataAsync(
                    connection,
                    transaction,
                    request.EnvironmentFence.Owner,
                    operation.OperationId,
                    request.VolumeId,
                    request.EnvironmentFence.LifecycleGeneration,
                    operation.TargetTransitionRevision,
                    p1Binding,
                    now,
                    cancellationToken).ConfigureAwait(false);
            else
                await EnvironmentP1CreationLinkStore.InsertPendingAsync(
                    connection,
                    transaction,
                    request.EnvironmentFence.Owner,
                    operation.OperationId,
                    "WorkspaceVolume",
                    request.VolumeId,
                    request.EnvironmentFence.LifecycleGeneration,
                    operation.TargetResourceGeneration,
                    providerFencingGeneration: null,
                    operation.TargetTransitionRevision,
                    p1Binding,
                    now,
                    cancellationToken).ConfigureAwait(false);
        }
        if (beforeCommitCheck is not null)
            await beforeCommitCheck(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return ToVolumeReservation(operation, replayed: false);
    }

    /// <summary>Completes or fences a reserved volume operation and updates owner effects in the same transaction.</summary>
    private async Task<EnvironmentWorkspaceVolumeTransitionResult> CompleteWorkspaceVolumeTransitionCoreAsync(
        Guid operationId,
        EnvironmentGenerationFence fence,
        EnvironmentWorkspaceVolumeOperation expectedOperation,
        bool effectMayHaveApplied,
        ProviderResourceRef? providerResource,
        WorkspaceVolumeProviderBindingSnapshot? providerBinding,
        bool effectVerified,
        bool durableFlushVerified,
        CancellationToken cancellationToken,
        WorkspaceVolumeFlushEvidence? flushEvidence = null,
        Func<CancellationToken, Task>? beforeCommitCheck = null,
        P1InvocationBinding? p1Binding = null,
        SandboxReleaseDetachGuard? releaseGuard = null,
        bool allowProvisionReconciliation = false)
    {
        ArgumentNullException.ThrowIfNull(fence);
        if (expectedOperation == EnvironmentWorkspaceVolumeOperation.Flush && effectVerified && flushEvidence is null)
            throw new ArgumentException("A verified workspace flush requires its complete producer evidence.",
                nameof(flushEvidence));
        if (effectVerified && !effectMayHaveApplied)
            throw new ArgumentException(
                "A provider effect cannot be verified when it did not occur.",
                nameof(effectVerified));
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await AcquireOwnerLockAsync(connection, transaction, fence.Owner, cancellationToken).ConfigureAwait(false);
        if (releaseGuard is not null)
            await RequireSandboxUnknownReleaseGuardAsync(
                connection,
                transaction,
                fence.Owner,
                fence.LifecycleGeneration,
                releaseGuard,
                cancellationToken).ConfigureAwait(false);
        var operation = await ReadWorkspaceVolumeOperationByIdAsync(
            connection, transaction, operationId, fence.Owner, cancellationToken).ConfigureAwait(false)
            ?? throw new EnvironmentLifecycleException(
                "environment_volume_operation_unknown",
                "The exact workspace-volume transition was not reserved by the Environment owner.");
        if (operation.Fence != fence)
            throw new EnvironmentLifecycleException(
                "environment_volume_fence_mismatch",
                "The workspace-volume transition belongs to a different Environment lifecycle generation.");
        if (operation.Operation != expectedOperation)
            throw new EnvironmentLifecycleException(
                "environment_volume_operation_mismatch",
                "The reserved workspace-volume operation does not match the typed completion method.");
        if (p1Binding is not null)
            await EnvironmentP1CreationLinkStore.RequireSameBindingAsync(
                connection,
                transaction,
                fence.Owner,
                operationId,
                "WorkspaceVolume",
                operation.ResourceId,
                operation.Fence.LifecycleGeneration,
                p1Binding,
                cancellationToken)
                .ConfigureAwait(false);
        if (flushEvidence is not null)
        {
            flushEvidence = flushEvidence.Validate();
            var receipt = flushEvidence.Receipt;
            if (expectedOperation != EnvironmentWorkspaceVolumeOperation.Flush ||
                receipt.EnvironmentFence != operation.Fence ||
                receipt.Volume.VolumeId != operation.ResourceId ||
                receipt.Volume.ResourceGeneration != operation.ExpectedResourceGeneration ||
                receipt.Resource != operation.ExpectedResource ||
                receipt.ExpectedDataGeneration != operation.ExpectedDataGeneration ||
                receipt.DataGeneration != operation.TargetDataGeneration ||
                receipt.IdempotencyKey != operation.IdempotencyKey ||
                operation.FlushEvidence is { } saved &&
                    !JsonElement.DeepEquals(
                        JsonSerializer.SerializeToElement(saved, JsonOptions),
                        JsonSerializer.SerializeToElement(flushEvidence, JsonOptions)))
                throw new EnvironmentLifecycleException(
                    "environment_volume_flush_evidence_conflict",
                    "The flush evidence does not match the exact reserved operation or its saved receipt.");
        }
        var provisionRetry = allowProvisionReconciliation &&
            p1Binding is null &&
            expectedOperation == EnvironmentWorkspaceVolumeOperation.Provision &&
            effectVerified &&
            operation.State == EnvironmentWorkspaceVolumeTransitionState.ReconciliationRequired;
        var releaseRetry = expectedOperation == EnvironmentWorkspaceVolumeOperation.Release &&
            operation.State == EnvironmentWorkspaceVolumeTransitionState.ReconciliationRequired;
        var flushRetry = expectedOperation == EnvironmentWorkspaceVolumeOperation.Flush &&
            flushEvidence is not null && effectVerified &&
            operation.State == EnvironmentWorkspaceVolumeTransitionState.ReconciliationRequired;
        var metadataRetry = (expectedOperation is EnvironmentWorkspaceVolumeOperation.Bind or
                EnvironmentWorkspaceVolumeOperation.Unbind) &&
            operation.State == EnvironmentWorkspaceVolumeTransitionState.ReconciliationRequired;
        // Only Provision (with verified read-only inspection), Release, Flush, Bind, and Unbind can complete a reconciliation-required operation.
        if (beforeCommitCheck is not null)
            await beforeCommitCheck(cancellationToken).ConfigureAwait(false);
        if (operation.State != EnvironmentWorkspaceVolumeTransitionState.Reserved &&
            !provisionRetry && !releaseRetry && !flushRetry && !metadataRetry)
        {
            if (beforeCommitCheck is not null)
                await beforeCommitCheck(cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return ToVolumeResult(operation, replayed: true);
        }
        if (releaseRetry && !effectMayHaveApplied)
            throw new EnvironmentLifecycleException(
                "environment_volume_release_retry_unverified",
                "A reconciled Release retry must record that its provider effect may have applied.");
        if (durableFlushVerified &&
            (operation.Operation != EnvironmentWorkspaceVolumeOperation.Flush ||
             !effectVerified ||
             !effectMayHaveApplied))
            throw new ArgumentException(
                "Durability verification requires a verified provider Flush effect.",
                nameof(durableFlushVerified));

        var currentOwner = await ReadOwnerAsync(connection, transaction, fence.Owner, cancellationToken)
            .ConfigureAwait(false);
        var ownerCurrent = currentOwner is { State: EnvironmentLifecycleState.Active } &&
            currentOwner.Fence == fence;
        var resourceMatchesTarget = operation.Operation switch
        {
            EnvironmentWorkspaceVolumeOperation.Provision or
                EnvironmentWorkspaceVolumeOperation.Replace =>
                IsValidStorageResource(providerResource, operation.TargetResourceGeneration),
            EnvironmentWorkspaceVolumeOperation.Release => providerResource is null,
            _ => providerResource == operation.ExpectedResource
        };
        var bindingMatchesTarget = operation.Operation switch
        {
            EnvironmentWorkspaceVolumeOperation.Provision or
                EnvironmentWorkspaceVolumeOperation.Replace =>
                IsValidProviderBinding(providerBinding, providerResource),
            _ => providerBinding is null
        };
        var operationVerified = effectVerified &&
            resourceMatchesTarget &&
            bindingMatchesTarget &&
            (operation.Operation != EnvironmentWorkspaceVolumeOperation.Flush || durableFlushVerified);
        var complete = ownerCurrent && effectMayHaveApplied && operationVerified;
        var operationState = complete
            ? EnvironmentWorkspaceVolumeTransitionState.Completed
            : effectMayHaveApplied
                ? EnvironmentWorkspaceVolumeTransitionState.ReconciliationRequired
                : ownerCurrent
                    ? EnvironmentWorkspaceVolumeTransitionState.Failed
                    : EnvironmentWorkspaceVolumeTransitionState.Stale;

        // Keep a possible provider effect reconcilable when its owner fence is no longer current.
        if (!complete)
        {
            await UpdateWorkspaceVolumeEffectStateAsync(
                connection,
                transaction,
                operationId,
                operation.State,
                operationState,
                operation.TargetResource,
                operation.TargetProviderBinding,
                timeProvider.GetUtcNow(),
                cancellationToken,
                flushEvidence).ConfigureAwait(false);
        }
        if (complete)
        {
            await UpdateWorkspaceVolumeEffectStateAsync(
                connection,
                transaction,
                operationId,
                operation.State,
                EnvironmentWorkspaceVolumeTransitionState.Completed,
                providerResource,
                operation.Operation is EnvironmentWorkspaceVolumeOperation.Provision or
                    EnvironmentWorkspaceVolumeOperation.Replace
                    ? providerBinding
                    : operation.TargetProviderBinding,
                timeProvider.GetUtcNow(),
                cancellationToken,
                flushEvidence).ConfigureAwait(false);
            if (operation.Operation == EnvironmentWorkspaceVolumeOperation.Replace)
                await InsertWorkspaceVolumeCleanupAsync(
                    connection,
                    transaction,
                    operation,
                    timeProvider.GetUtcNow(),
                    cancellationToken).ConfigureAwait(false);
        }
        if (p1Binding is not null)
            await EnvironmentP1CreationLinkStore.CompleteAsync(
                connection,
                transaction,
                fence.Owner,
                operationId,
                "WorkspaceVolume",
                operation.ResourceId,
                operation.Fence.LifecycleGeneration,
                p1Binding,
                complete
                    ? "Completed"
                    : effectMayHaveApplied ? "Uncertain" : "Failed",
                operation.TargetResourceGeneration,
                providerFencingGeneration: null,
                operation.TargetTransitionRevision,
                leaseRevision: null,
                providerResource,
                providerBinding,
                timeProvider.GetUtcNow(),
                cancellationToken).ConfigureAwait(false);
        if (beforeCommitCheck is not null)
            await beforeCommitCheck(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return ToVolumeResult(
            operation with
            {
                State = operationState,
                CompletedAt = timeProvider.GetUtcNow(),
                TargetResource = complete ? providerResource : operation.TargetResource,
                FlushEvidence = flushEvidence ?? operation.FlushEvidence
            },
            replayed: false);
    }

    /// <summary>Marks a reconciliation-required operation as reconciled under its Environment owner fence.</summary>
    private async Task<EnvironmentWorkspaceVolumeTransitionResult> MarkWorkspaceVolumeTransitionReconciledCoreAsync(
        Guid operationId,
        EnvironmentGenerationFence fence,
        EnvironmentWorkspaceVolumeOperation expectedOperation,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(fence);
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await AcquireOwnerLockAsync(connection, transaction, fence.Owner, cancellationToken).ConfigureAwait(false);
        var operation = await ReadWorkspaceVolumeOperationByIdAsync(
            connection, transaction, operationId, fence.Owner, cancellationToken).ConfigureAwait(false)
            ?? throw new EnvironmentLifecycleException(
                "environment_volume_operation_unknown",
                "The exact workspace-volume transition was not reserved by the Environment owner.");
        if (operation.Fence != fence)
            throw new EnvironmentLifecycleException(
                "environment_volume_fence_mismatch",
                "The workspace-volume transition belongs to a different Environment lifecycle generation.");
        if (operation.Operation != expectedOperation)
            throw new EnvironmentLifecycleException(
                "environment_volume_operation_mismatch",
                "The reserved workspace-volume operation does not match the typed reconciliation method.");
        if (operation.State == EnvironmentWorkspaceVolumeTransitionState.Reconciled)
        {
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return ToVolumeResult(operation, replayed: true);
        }
        if (operation.State != EnvironmentWorkspaceVolumeTransitionState.ReconciliationRequired)
            throw new EnvironmentLifecycleException(
                "environment_volume_not_reconcilable",
                "Only an owner-recorded stale or unverified provider effect can be reconciled.");
        await UpdateWorkspaceVolumeEffectStateAsync(
            connection,
            transaction,
            operationId,
            EnvironmentWorkspaceVolumeTransitionState.ReconciliationRequired,
            EnvironmentWorkspaceVolumeTransitionState.Reconciled,
            operation.TargetResource,
            operation.TargetProviderBinding,
            timeProvider.GetUtcNow(),
            cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return ToVolumeResult(
            operation with
            {
                State = EnvironmentWorkspaceVolumeTransitionState.Reconciled,
                CompletedAt = timeProvider.GetUtcNow()
            },
            replayed: false);
    }

    private static async Task InsertWorkspaceVolumeCleanupAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        WorkspaceVolumeOperation operation,
        DateTimeOffset createdAt,
        CancellationToken cancellationToken)
    {
        // Cleanup uses the old provider binding and the immutable Create policy.
        var oldResource = operation.ExpectedResource
            ?? throw new EnvironmentLifecycleException(
                "environment_volume_cleanup_source_missing",
                "A replacement has no exact previous provider resource to clean up.");
        var oldBinding = operation.ExpectedProviderBinding
            ?? throw new EnvironmentLifecycleException(
                "environment_volume_cleanup_binding_missing",
                "A replacement has no exact previous provider binding to clean up.");
        if (oldResource.Generation != operation.ExpectedResourceGeneration)
            throw new EnvironmentLifecycleException(
                "environment_volume_cleanup_source_mismatch",
                "The previous provider resource does not match its owner-recorded generation.");

        await using var specificationCommand = new NpgsqlCommand($"""
            SELECT specification_json
            FROM {OwnerEffects}
            WHERE tenant_id = @tenant_id AND project_id = @project_id
              AND run_id = @run_id AND environment_id = @environment_id
              AND effect_kind = 'WorkspaceVolume'
              AND resource_id = @volume_id
              AND operation = 'Create'
              AND effect_state = 'Completed'
            ORDER BY target_transition_revision
            LIMIT 1
            """, connection, transaction);
        AddOwnerParameters(specificationCommand, operation.Owner);
        specificationCommand.Parameters.AddWithValue("volume_id", NpgsqlDbType.Text, operation.ResourceId);
        var specificationJson = await specificationCommand.ExecuteScalarAsync(cancellationToken)
            .ConfigureAwait(false) as string;
        if (specificationJson is null)
            throw new EnvironmentLifecycleException(
                "environment_volume_specification_missing",
                "The immutable Create specification is unavailable for replacement cleanup.");

        var specification = JsonSerializer.Deserialize<WorkspaceVolumeSpec>(specificationJson, JsonOptions)
            ?? throw new EnvironmentLifecycleException(
                "environment_volume_specification_corrupt",
                "The immutable Create specification is invalid.");
        if (!string.Equals(specification.VolumeId, operation.ResourceId, StringComparison.Ordinal) ||
            !string.Equals(specification.ProjectId, operation.Owner.ProjectId, StringComparison.Ordinal))
            throw new EnvironmentLifecycleException(
                "environment_volume_specification_mismatch",
                "The immutable Create specification does not match the replacement owner.");

        var releaseRequest = new WorkspaceVolumeReleaseRequest(
            new WorkspaceVolumeReference(
                specification.ProjectId,
                specification.VolumeId,
                operation.ExpectedResourceGeneration),
            oldResource,
            specification.BindingMode,
            specification.GetEffectiveReleasePolicy(),
            specification.OwnerDeletionPolicy,
            oldBinding.ValidateFor(oldResource),
            $"replace-cleanup:{operation.OperationId:N}").Validate();
        var sharedDelete = specification.BindingMode == WorkspaceVolumeBindingMode.Shared &&
            specification.ReclaimPolicy == WorkspaceVolumeReclaimPolicy.Delete;
        // Shared Delete stays blocked because Environment has no authoritative reference registry.
        var workId = Guid.NewGuid();
        await using var insert = new NpgsqlCommand($"""
            INSERT INTO {WorkspaceVolumeCleanup}
                (work_id, tenant_id, project_id, run_id, environment_id, lifecycle_generation,
                 source_replace_operation_id, volume_id, resource_generation, release_request_json,
                 state, block_reason, lease_revision, lease_id, lease_expires_at,
                 created_at, updated_at, completed_at)
            VALUES
                (@work_id, @tenant_id, @project_id, @run_id, @environment_id, @lifecycle_generation,
                 @source_replace_operation_id, @volume_id, @resource_generation, @release_request_json,
                 @state, @block_reason, 0, NULL, NULL, @created_at, @created_at, NULL)
            """, connection, transaction);
        insert.Parameters.AddWithValue("work_id", NpgsqlDbType.Uuid, workId);
        AddOwnerParameters(insert, operation.Owner);
        insert.Parameters.AddWithValue(
            "lifecycle_generation",
            NpgsqlDbType.Bigint,
            operation.LifecycleGeneration);
        insert.Parameters.AddWithValue(
            "source_replace_operation_id",
            NpgsqlDbType.Uuid,
            operation.OperationId);
        insert.Parameters.AddWithValue("volume_id", NpgsqlDbType.Text, operation.ResourceId);
        insert.Parameters.AddWithValue(
            "resource_generation",
            NpgsqlDbType.Bigint,
            operation.ExpectedResourceGeneration);
        insert.Parameters.AddWithValue(
            "release_request_json",
            NpgsqlDbType.Jsonb,
            JsonSerializer.Serialize(releaseRequest, JsonOptions));
        insert.Parameters.AddWithValue(
            "state",
            NpgsqlDbType.Text,
            sharedDelete ? "Blocked" : "Pending");
        insert.Parameters.AddWithValue(
            "block_reason",
            NpgsqlDbType.Text,
            sharedDelete ? "SharedDeleteRequiresReferenceRegistry" : DBNull.Value);
        insert.Parameters.AddWithValue("created_at", NpgsqlDbType.TimestampTz, createdAt);
        await insert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task<WorkspaceVolumeState?> ReadWorkspaceVolumeStateAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        EnvironmentOwnerIdentity owner,
        string volumeId,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand($"""
            SELECT target_transition_revision, target_resource_generation,
                   target_data_generation, target_volume_state, operation, target_provider_seam,
                   target_provider_id, target_provider_resource_id, target_provider_binding_json
            FROM {OwnerEffects}
            WHERE tenant_id = @tenant_id AND project_id = @project_id
              AND run_id = @run_id AND environment_id = @environment_id
              AND effect_kind = 'WorkspaceVolume'
              AND resource_id = @volume_id
              AND effect_state = 'Completed'
            ORDER BY target_transition_revision DESC
            LIMIT 1
            """, connection, transaction);
        AddOwnerParameters(command, owner);
        command.Parameters.AddWithValue("volume_id", NpgsqlDbType.Text, volumeId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
            ? new WorkspaceVolumeState(
                reader.GetInt64(0),
                reader.GetInt64(1),
                reader.GetInt64(2),
                Enum.Parse<EnvironmentWorkspaceVolumeState>(reader.GetString(3), ignoreCase: false),
                Enum.Parse<EnvironmentWorkspaceVolumeOperation>(reader.GetString(4), ignoreCase: false),
                ReadProviderResource(reader, 5, 6, 7, reader.GetInt64(1), "current target"),
                ReadProviderBinding(reader, 8, ReadProviderResource(reader, 5, 6, 7, reader.GetInt64(1), "current target")))
            : null;
    }

    private static async Task<(string Fingerprint, WorkspaceVolumeOperation Operation)?>
        ReadWorkspaceVolumeOperationByIdempotencyAsync(
            NpgsqlConnection connection,
            NpgsqlTransaction transaction,
            EnvironmentOwnerIdentity owner,
            string volumeId,
            string idempotencyKey,
            CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand($"""
            SELECT effect_kind, operation_id, lifecycle_generation, resource_id,
                   expected_transition_revision, expected_resource_generation, expected_data_generation,
                   target_transition_revision, target_resource_generation, target_data_generation,
                   target_volume_state, operation, idempotency_key, request_fingerprint,
                   effect_state, created_at, completed_at, specification_json,
                   expected_provider_seam, expected_provider_id, expected_provider_resource_id,
                   target_provider_seam, target_provider_id, target_provider_resource_id,
                   expected_provider_binding_json, target_provider_binding_json, flush_evidence_json
            FROM {OwnerEffects}
            WHERE tenant_id = @tenant_id AND project_id = @project_id
              AND run_id = @run_id AND environment_id = @environment_id
              AND idempotency_key = @idempotency_key
            """, connection, transaction);
        AddOwnerParameters(command, owner);
        command.Parameters.AddWithValue("idempotency_key", NpgsqlDbType.Text, idempotencyKey);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            return null;
        if (!string.Equals(reader.GetString(0), "WorkspaceVolume", StringComparison.Ordinal))
            throw new EnvironmentLifecycleException(
                "environment_effect_idempotency_conflict",
                "The Environment owner idempotency key is already used by another effect kind.");
        var operation = ReadWorkspaceVolumeOperation(reader, owner);
        if (!string.Equals(operation.ResourceId, volumeId, StringComparison.Ordinal))
            throw new EnvironmentLifecycleException(
                "environment_volume_idempotency_conflict",
                "The workspace-volume idempotency key was already used for another resource.");
        return (operation.RequestFingerprint, operation);
    }

    private static async Task<WorkspaceVolumeOperation?> ReadWorkspaceVolumeOperationByIdAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid operationId,
        EnvironmentOwnerIdentity owner,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand($"""
            SELECT effect_kind, operation_id, lifecycle_generation, resource_id,
                   expected_transition_revision, expected_resource_generation, expected_data_generation,
                   target_transition_revision, target_resource_generation, target_data_generation,
                   target_volume_state, operation, idempotency_key, request_fingerprint,
                   effect_state, created_at, completed_at, specification_json,
                   expected_provider_seam, expected_provider_id, expected_provider_resource_id,
                   target_provider_seam, target_provider_id, target_provider_resource_id,
                   expected_provider_binding_json, target_provider_binding_json, flush_evidence_json
            FROM {OwnerEffects}
            WHERE operation_id = @operation_id
              AND tenant_id = @tenant_id AND project_id = @project_id
              AND run_id = @run_id AND environment_id = @environment_id
            """, connection, transaction);
        command.Parameters.AddWithValue("operation_id", NpgsqlDbType.Uuid, operationId);
        AddOwnerParameters(command, owner);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            return null;
        if (!string.Equals(reader.GetString(0), "WorkspaceVolume", StringComparison.Ordinal))
            return null;
        return ReadWorkspaceVolumeOperation(reader, owner);
    }

    private static WorkspaceVolumeOperation ReadWorkspaceVolumeOperation(
        NpgsqlDataReader reader,
        EnvironmentOwnerIdentity owner) =>
        new(
            reader.GetGuid(1),
            owner,
            reader.GetInt64(2),
            reader.GetString(3),
            reader.GetInt64(4),
            reader.GetInt64(5),
            reader.GetInt64(6),
            reader.GetInt64(7),
            reader.GetInt64(8),
            reader.GetInt64(9),
            Enum.Parse<EnvironmentWorkspaceVolumeState>(reader.GetString(10), ignoreCase: false),
            Enum.Parse<EnvironmentWorkspaceVolumeOperation>(reader.GetString(11), ignoreCase: false),
            reader.GetString(12),
            reader.GetString(13),
            Enum.Parse<EnvironmentWorkspaceVolumeTransitionState>(reader.GetString(14), ignoreCase: false),
            reader.GetFieldValue<DateTimeOffset>(15),
            reader.IsDBNull(16) ? null : reader.GetFieldValue<DateTimeOffset>(16),
            reader.IsDBNull(17) ? null : reader.GetString(17),
            ReadProviderResource(reader, 18, 19, 20, reader.GetInt64(5), "expected"),
            ReadProviderResource(reader, 21, 22, 23, reader.GetInt64(8), "target"),
            ReadProviderBinding(
                reader,
                24,
                ReadProviderResource(reader, 18, 19, 20, reader.GetInt64(5), "expected")),
            ReadProviderBinding(
                reader,
                25,
                ReadProviderResource(reader, 21, 22, 23, reader.GetInt64(8), "target")))
        {
            FlushEvidence = ReadFlushEvidence(reader, 26)
        };

    private static WorkspaceVolumeFlushEvidence? ReadFlushEvidence(NpgsqlDataReader reader, int ordinal)
    {
        if (reader.IsDBNull(ordinal))
            return null;
        try
        {
            return (JsonSerializer.Deserialize<WorkspaceVolumeFlushEvidence>(reader.GetString(ordinal), JsonOptions) ??
                throw new JsonException("The saved workspace flush evidence is empty.")).Validate();
        }
        catch (Exception exception) when (exception is JsonException or ArgumentException)
        {
            throw new EnvironmentLifecycleException(
                "environment_volume_flush_evidence_corrupt",
                $"The saved workspace flush evidence is invalid ({exception.GetType().Name}).");
        }
    }

    private static async Task RequireSandboxUnknownReleaseGuardAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        EnvironmentOwnerIdentity owner,
        long lifecycleGeneration,
        SandboxReleaseDetachGuard guard,
        CancellationToken cancellationToken)
    {
        await using (var pendingLateCleanup = new NpgsqlCommand($"""
            SELECT 1
            FROM {SandboxLateResourceCleanups}
            WHERE tenant_id = @tenant_id AND project_id = @project_id
              AND run_id = @run_id AND environment_id = @environment_id
              AND release_receipt_json IS NULL
            LIMIT 1
            """, connection, transaction))
        {
            AddOwnerParameters(pendingLateCleanup, owner);
            if (await pendingLateCleanup.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not null)
                throw new EnvironmentLifecycleException(
                    "sandbox_late_cleanup_pending",
                    "A late Sandbox resource must be cleaned up before another provider effect can begin.");
        }

        await using (var activeLease = new NpgsqlCommand($"""
            SELECT 1
            FROM {SandboxLeases}
            WHERE tenant_id = @tenant_id AND project_id = @project_id
              AND run_id = @run_id AND environment_id = @environment_id
              AND lifecycle_generation = @lifecycle_generation
              AND resource_generation = @resource_generation
              AND provider_fencing_generation = @provider_fencing_generation
              AND current_fencing_generation = @current_fencing_generation
              AND operation_id = @operation_id
              AND lease_state = 'Releasing' AND is_current = TRUE
            LIMIT 1
            """, connection, transaction))
        {
            AddOwnerParameters(activeLease, owner);
            activeLease.Parameters.AddWithValue("lifecycle_generation", NpgsqlDbType.Bigint, lifecycleGeneration);
            activeLease.Parameters.AddWithValue("resource_generation", NpgsqlDbType.Bigint, guard.ResourceGeneration);
            activeLease.Parameters.AddWithValue("provider_fencing_generation", NpgsqlDbType.Bigint, guard.ProviderFencingGeneration);
            activeLease.Parameters.AddWithValue("current_fencing_generation", NpgsqlDbType.Bigint, guard.CurrentFencingGeneration);
            activeLease.Parameters.AddWithValue("operation_id", NpgsqlDbType.Uuid, guard.SandboxOperationId);
            if (await activeLease.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is null)
                throw new EnvironmentLifecycleException(
                    "sandbox_fence_stale",
                    "The Sandbox lease is no longer the exact current retiring resource.");
        }

        await using (var attemptCheck = new NpgsqlCommand($"""
            SELECT
                EXISTS (
                    SELECT 1
                    FROM {SandboxProviderAttempts}
                    WHERE tenant_id = @tenant_id AND project_id = @project_id
                      AND run_id = @run_id AND environment_id = @environment_id
                      AND lifecycle_generation = @lifecycle_generation
                      AND resource_generation = @resource_generation
                      AND provider_fencing_generation = @provider_fencing_generation
                      AND operation_id = @operation_id
                      AND effect_kind = 'Release'
                      AND attempt_id = @attempt_id
                      AND request_fingerprint = @request_fingerprint
                      AND attempt_state = 'Unknown'
                ),
                EXISTS (
                    SELECT 1
                    FROM {SandboxProviderAttempts}
                    WHERE tenant_id = @tenant_id AND project_id = @project_id
                      AND run_id = @run_id AND environment_id = @environment_id
                      AND attempt_state IN ('InProgress', 'LegacyUnknown')
                )
            """, connection, transaction))
        {
            AddOwnerParameters(attemptCheck, owner);
            attemptCheck.Parameters.AddWithValue("lifecycle_generation", NpgsqlDbType.Bigint, lifecycleGeneration);
            attemptCheck.Parameters.AddWithValue("resource_generation", NpgsqlDbType.Bigint, guard.ResourceGeneration);
            attemptCheck.Parameters.AddWithValue("provider_fencing_generation", NpgsqlDbType.Bigint, guard.ProviderFencingGeneration);
            attemptCheck.Parameters.AddWithValue("operation_id", NpgsqlDbType.Uuid, guard.SandboxOperationId);
            attemptCheck.Parameters.AddWithValue("attempt_id", NpgsqlDbType.Uuid, guard.AttemptId);
            attemptCheck.Parameters.AddWithValue("request_fingerprint", NpgsqlDbType.Text, guard.RequestFingerprint);
            await using var reader = await attemptCheck.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ||
                !reader.GetBoolean(0) ||
                reader.GetBoolean(1))
                throw new EnvironmentLifecycleException(
                    "sandbox_provider_attempt_unresolved",
                    "A prior Sandbox release attempt has no durable result; another release call was not started.");
        }
    }

    private static async Task<WorkspaceVolumeSpec?> ReadWorkspaceVolumeCreateSpecificationAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        EnvironmentOwnerIdentity owner,
        string volumeId,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand($"""
            SELECT specification_json
            FROM {OwnerEffects}
            WHERE tenant_id = @tenant_id AND project_id = @project_id
              AND run_id = @run_id AND environment_id = @environment_id
              AND effect_kind = 'WorkspaceVolume'
              AND resource_id = @volume_id
              AND operation = 'Create'
              AND effect_state = 'Completed'
            ORDER BY target_transition_revision
            LIMIT 1
            """, connection, transaction);
        AddOwnerParameters(command, owner);
        command.Parameters.AddWithValue("volume_id", NpgsqlDbType.Text, volumeId);
        if (await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not string json)
            return null;
        return JsonSerializer.Deserialize<WorkspaceVolumeSpec>(json, JsonOptions);
    }

    private static async Task RequireDisposableWorkspaceCleanupGuardAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        EnvironmentGenerationFence fence,
        string volumeId,
        EnvironmentWorkspaceVolumeOperation operation,
        long expectedResourceGeneration,
        WorkspaceVolumeSpec specification,
        WorkspaceVolumeState? current,
        WorkspaceVolumeOperation? replayedOperation,
        DisposableWorkspaceCleanupGuard? guard,
        Func<CancellationToken, Task>? beforeCommitCheck,
        CancellationToken cancellationToken)
    {
        if (guard is null || beforeCommitCheck is null)
            throw new EnvironmentLifecycleException(
                "environment_volume_disposable_cleanup_required",
                "Disposable run-owned workspace unbind or release requires verified version 2 terminal cleanup.");
        var owner = fence.Owner;
        if (!string.Equals(guard.TenantId, owner.TenantId, StringComparison.Ordinal) ||
            !string.Equals(guard.ProjectId, owner.ProjectId, StringComparison.Ordinal) ||
            !string.Equals(guard.RunId, owner.RunId, StringComparison.Ordinal) ||
            !string.Equals(guard.EnvironmentId, owner.EnvironmentId, StringComparison.Ordinal) ||
            !string.Equals(guard.VolumeId, volumeId, StringComparison.Ordinal) ||
            guard.IntentId == Guid.Empty ||
            !specification.IsDisposableRunStartProfile() ||
            !string.Equals(specification.VolumeId, volumeId, StringComparison.Ordinal) ||
            !string.Equals(specification.ProjectId, owner.ProjectId, StringComparison.Ordinal) ||
            !string.Equals(specification.EnvironmentId, owner.EnvironmentId, StringComparison.Ordinal) ||
            specification.Owner.Kind != WorkspaceVolumeOwnerKind.Run ||
            !string.Equals(specification.Owner.Id, owner.RunId, StringComparison.Ordinal))
            throw new EnvironmentLifecycleException(
                "environment_volume_disposable_cleanup_mismatch",
                "The disposable workspace cleanup guard does not match the exact workspace owner.");

        if (replayedOperation is null ||
            replayedOperation.State is EnvironmentWorkspaceVolumeTransitionState.Reserved or
                EnvironmentWorkspaceVolumeTransitionState.ReconciliationRequired)
        {
            if (current is null)
                throw new EnvironmentLifecycleException(
                    "environment_volume_unknown",
                    "The disposable workspace volume record is missing.");
            var validPhase = operation == EnvironmentWorkspaceVolumeOperation.Unbind
                ? current.State == EnvironmentWorkspaceVolumeState.Bound
                : current.State is EnvironmentWorkspaceVolumeState.Requested or
                    EnvironmentWorkspaceVolumeState.Ready;
            if (!validPhase)
                throw new EnvironmentLifecycleException(
                    "environment_volume_transition_invalid",
                    "The disposable workspace cannot be unbound or released while consumers or attachments remain.");
            if (expectedResourceGeneration > 0 &&
                (current.Resource is null ||
                 current.Resource.Generation != expectedResourceGeneration ||
                 current.ProviderBinding is null))
                throw new EnvironmentLifecycleException(
                    "environment_volume_resource_mismatch",
                    "The disposable workspace resource or generation does not match the owner record.");
        }

        await using var check = new NpgsqlCommand($"""
            SELECT
                EXISTS (
                    SELECT 1 FROM {SandboxLeases}
                    WHERE tenant_id = @tenant_id AND project_id = @project_id
                      AND run_id = @run_id AND environment_id = @environment_id
                      AND lease_state NOT IN ('Released', 'Failed')
                ),
                EXISTS (
                    SELECT 1 FROM {SandboxLateResourceCleanups}
                    WHERE tenant_id = @tenant_id AND project_id = @project_id
                      AND run_id = @run_id AND environment_id = @environment_id
                      AND release_receipt_json IS NULL
                ),
                EXISTS (
                    SELECT 1 FROM {SandboxProviderAttempts}
                    WHERE tenant_id = @tenant_id AND project_id = @project_id
                      AND run_id = @run_id AND environment_id = @environment_id
                      AND attempt_state IN ('InProgress', 'Unknown', 'LegacyUnknown')
                ),
                EXISTS (
                    SELECT 1 FROM {OwnerEffects}
                    WHERE tenant_id = @tenant_id AND project_id = @project_id
                      AND run_id = @run_id AND environment_id = @environment_id
                      AND effect_kind = 'WorkspaceVolume'
                      AND resource_id = @volume_id
                      AND effect_state IN ('Reserved', 'ReconciliationRequired')
                      AND (@replayed_operation_id IS NULL OR operation_id <> @replayed_operation_id)
                ),
                EXISTS (
                    SELECT 1 FROM {WorkspaceVolumeCleanup}
                    WHERE tenant_id = @tenant_id AND project_id = @project_id
                      AND run_id = @run_id AND environment_id = @environment_id
                      AND volume_id = @volume_id
                      AND state NOT IN ('Completed', 'Blocked')
                )
            """, connection, transaction);
        AddOwnerParameters(check, owner);
        check.Parameters.AddWithValue("volume_id", NpgsqlDbType.Text, volumeId);
        check.Parameters.AddWithValue(
            "replayed_operation_id",
            NpgsqlDbType.Uuid,
            (object?)replayedOperation?.OperationId ?? DBNull.Value);
        await using var reader = await check.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            throw new EnvironmentLifecycleException(
                "environment_volume_disposable_cleanup_unavailable",
                "Could not verify Sandbox and provider quiescence for disposable workspace cleanup.");
        if (reader.GetBoolean(0))
            throw new EnvironmentLifecycleException(
                "environment_volume_sandbox_active",
                "Disposable workspace cleanup requires Sandbox absence across all generations.");
        if (reader.GetBoolean(1))
            throw new EnvironmentLifecycleException(
                "sandbox_late_cleanup_pending",
                "A late Sandbox resource must be cleaned up before disposable workspace cleanup.");
        if (reader.GetBoolean(2))
            throw new EnvironmentLifecycleException(
                "sandbox_provider_attempt_unresolved",
                "An unresolved Sandbox provider attempt must finish before disposable workspace cleanup.");
        if (reader.GetBoolean(3))
            throw new EnvironmentLifecycleException(
                "environment_volume_transition_busy",
                "Another workspace-volume transition is in progress or requires reconciliation.");
        if (reader.GetBoolean(4))
            throw new EnvironmentLifecycleException(
                "environment_volume_cleanup_pending",
                "Pending workspace-volume cleanup work must finish before disposable workspace release.");
    }

    private static ProviderResourceRef? ReadProviderResource(
        NpgsqlDataReader reader,
        int seamOrdinal,
        int providerIdOrdinal,
        int resourceIdOrdinal,
        long generation,
        string fieldName)
    {
        var seamIsNull = reader.IsDBNull(seamOrdinal);
        var providerIsNull = reader.IsDBNull(providerIdOrdinal);
        var resourceIsNull = reader.IsDBNull(resourceIdOrdinal);
        if (seamIsNull && providerIsNull && resourceIsNull)
            return null;
        if (seamIsNull || providerIsNull || resourceIsNull)
            throw new EnvironmentLifecycleException(
                "environment_volume_resource_corrupt",
                $"The persisted workspace-volume {fieldName} provider reference is incomplete.");

        var seamValue = reader.GetString(seamOrdinal);
        if (!string.Equals(seamValue, nameof(ProviderSeam.Storage), StringComparison.Ordinal))
            throw new EnvironmentLifecycleException(
                "environment_volume_resource_corrupt",
                $"The persisted workspace-volume {fieldName} provider reference has an invalid seam.");
        var resource = new ProviderResourceRef(
            ProviderSeam.Storage,
            reader.GetString(providerIdOrdinal),
            reader.GetString(resourceIdOrdinal),
            generation);
        if (!IsValidStorageResource(resource, generation))
            throw new EnvironmentLifecycleException(
                "environment_volume_resource_corrupt",
                $"The persisted workspace-volume {fieldName} provider reference is invalid.");
        return resource;
    }

    private static WorkspaceVolumeProviderBindingSnapshot? ReadProviderBinding(
        NpgsqlDataReader reader,
        int ordinal,
        ProviderResourceRef? resource)
    {
        if (reader.IsDBNull(ordinal))
        {
            if (resource is not null)
                throw new EnvironmentLifecycleException(
                    "environment_volume_binding_missing",
                    "The persisted workspace-volume generation has no provider binding snapshot.");
            return null;
        }

        try
        {
            var binding = JsonSerializer.Deserialize<WorkspaceVolumeProviderBindingSnapshot>(
                reader.GetString(ordinal),
                JsonOptions);
            return binding is null || resource is null
                ? throw new InvalidOperationException("The persisted binding does not match a provider resource.")
                : binding.ValidateFor(resource);
        }
        catch (Exception exception) when (exception is JsonException or ArgumentException or InvalidOperationException)
        {
            throw new EnvironmentLifecycleException(
                "environment_volume_binding_corrupt",
                "The persisted workspace-volume provider binding is invalid.");
        }
    }

    private static void AddProviderResourceParameters(
        NpgsqlCommand command,
        string prefix,
        ProviderResourceRef? resource)
    {
        command.Parameters.AddWithValue(
            $"{prefix}_provider_seam",
            NpgsqlDbType.Text,
            (object?)resource?.Seam.ToString() ?? DBNull.Value);
        command.Parameters.AddWithValue(
            $"{prefix}_provider_id",
            NpgsqlDbType.Text,
            (object?)resource?.ProviderId ?? DBNull.Value);
        command.Parameters.AddWithValue(
            $"{prefix}_provider_resource_id",
            NpgsqlDbType.Text,
            (object?)resource?.ResourceId ?? DBNull.Value);
    }

    private static async Task InsertWorkspaceVolumeOwnerEffectAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        WorkspaceVolumeOperation operation,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand($"""
            INSERT INTO {OwnerEffects}
                (operation_id, tenant_id, project_id, run_id, environment_id, lifecycle_generation,
                 effect_kind, resource_id, expected_provider_seam, expected_provider_id,
                 expected_provider_resource_id, target_provider_seam, target_provider_id,
                 target_provider_resource_id, expected_transition_revision, expected_resource_generation,
                 expected_data_generation, target_transition_revision, target_resource_generation,
                 target_data_generation, target_volume_state, operation, idempotency_key,
                 request_fingerprint, effect_state, created_at, completed_at, specification_json,
                 expected_provider_binding_json, target_provider_binding_json)
            VALUES
                (@operation_id, @tenant_id, @project_id, @run_id, @environment_id, @lifecycle_generation,
                 'WorkspaceVolume', @resource_id, @expected_provider_seam, @expected_provider_id,
                 @expected_provider_resource_id, @target_provider_seam, @target_provider_id,
                 @target_provider_resource_id, @expected_transition_revision, @expected_resource_generation,
                 @expected_data_generation, @target_transition_revision, @target_resource_generation,
                 @target_data_generation, @target_volume_state, @operation, @idempotency_key,
                 @request_fingerprint, @effect_state, @created_at, @completed_at, @specification_json,
                 @expected_provider_binding_json, @target_provider_binding_json)
            """, connection, transaction);
        command.Parameters.AddWithValue("operation_id", NpgsqlDbType.Uuid, operation.OperationId);
        AddOwnerParameters(command, operation.Owner);
        command.Parameters.AddWithValue("lifecycle_generation", NpgsqlDbType.Bigint, operation.LifecycleGeneration);
        command.Parameters.AddWithValue("resource_id", NpgsqlDbType.Text, operation.ResourceId);
        AddProviderResourceParameters(command, "expected", operation.ExpectedResource);
        AddProviderResourceParameters(command, "target", operation.TargetResource);
        command.Parameters.AddWithValue(
            "expected_transition_revision",
            NpgsqlDbType.Bigint,
            operation.ExpectedTransitionRevision);
        command.Parameters.AddWithValue(
            "expected_resource_generation",
            NpgsqlDbType.Bigint,
            operation.ExpectedResourceGeneration);
        command.Parameters.AddWithValue(
            "expected_data_generation",
            NpgsqlDbType.Bigint,
            operation.ExpectedDataGeneration);
        command.Parameters.AddWithValue(
            "target_transition_revision",
            NpgsqlDbType.Bigint,
            operation.TargetTransitionRevision);
        command.Parameters.AddWithValue(
            "target_resource_generation",
            NpgsqlDbType.Bigint,
            operation.TargetResourceGeneration);
        command.Parameters.AddWithValue(
            "target_data_generation",
            NpgsqlDbType.Bigint,
            operation.TargetDataGeneration);
        command.Parameters.AddWithValue("target_volume_state", NpgsqlDbType.Text, operation.TargetState.ToString());
        command.Parameters.AddWithValue("operation", NpgsqlDbType.Text, operation.Operation.ToString());
        command.Parameters.AddWithValue("idempotency_key", NpgsqlDbType.Text, operation.IdempotencyKey);
        command.Parameters.AddWithValue("request_fingerprint", NpgsqlDbType.Text, operation.RequestFingerprint);
        command.Parameters.AddWithValue("effect_state", NpgsqlDbType.Text, operation.State.ToString());
        command.Parameters.AddWithValue("created_at", NpgsqlDbType.TimestampTz, operation.CreatedAt);
        command.Parameters.AddWithValue(
            "completed_at",
            NpgsqlDbType.TimestampTz,
            (object?)operation.CompletedAt ?? DBNull.Value);
        command.Parameters.AddWithValue(
            "specification_json",
            NpgsqlDbType.Jsonb,
            (object?)operation.SpecificationJson ?? DBNull.Value);
        command.Parameters.AddWithValue(
            "expected_provider_binding_json",
            NpgsqlDbType.Jsonb,
            operation.ExpectedProviderBinding is null
                ? DBNull.Value
                : JsonSerializer.Serialize(operation.ExpectedProviderBinding, JsonOptions));
        command.Parameters.AddWithValue(
            "target_provider_binding_json",
            NpgsqlDbType.Jsonb,
            operation.TargetProviderBinding is null
                ? DBNull.Value
                : JsonSerializer.Serialize(operation.TargetProviderBinding, JsonOptions));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task UpdateWorkspaceVolumeEffectStateAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid operationId,
        EnvironmentWorkspaceVolumeTransitionState expectedState,
        EnvironmentWorkspaceVolumeTransitionState state,
        ProviderResourceRef? targetResource,
        WorkspaceVolumeProviderBindingSnapshot? targetProviderBinding,
        DateTimeOffset completedAt,
        CancellationToken cancellationToken,
        WorkspaceVolumeFlushEvidence? flushEvidence = null)
    {
        await using var command = new NpgsqlCommand($"""
            UPDATE {OwnerEffects}
            SET effect_state = @state, completed_at = @completed_at,
                target_provider_seam = @target_provider_seam,
                target_provider_id = @target_provider_id,
                target_provider_resource_id = @target_provider_resource_id,
                target_provider_binding_json = @target_provider_binding_json,
                flush_evidence_json = COALESCE(@flush_evidence_json, flush_evidence_json)
            WHERE operation_id = @operation_id
              AND effect_kind = 'WorkspaceVolume'
              AND effect_state = @expected_state
            """, connection, transaction);
        command.Parameters.AddWithValue("state", NpgsqlDbType.Text, state.ToString());
        command.Parameters.AddWithValue("expected_state", NpgsqlDbType.Text, expectedState.ToString());
        command.Parameters.AddWithValue("completed_at", NpgsqlDbType.TimestampTz, completedAt);
        AddProviderResourceParameters(command, "target", targetResource);
        command.Parameters.AddWithValue(
            "target_provider_binding_json",
            NpgsqlDbType.Jsonb,
            targetProviderBinding is null
                ? DBNull.Value
                : JsonSerializer.Serialize(targetProviderBinding, JsonOptions));
        command.Parameters.AddWithValue("operation_id", NpgsqlDbType.Uuid, operationId);
        command.Parameters.AddWithValue("flush_evidence_json", NpgsqlDbType.Jsonb,
            flushEvidence is null ? DBNull.Value : JsonSerializer.Serialize(flushEvidence, JsonOptions));
        if (await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) != 1)
            throw new EnvironmentLifecycleException(
                "environment_volume_transition_conflict",
                "The owner-fenced workspace-volume operation changed before its result was recorded.");
    }

    /// <summary>Computes the target volume phase and revisions allowed for the requested operation.</summary>
    private static WorkspaceVolumeTarget ValidateWorkspaceVolumeTransition(
        WorkspaceVolumeTransitionCommand request,
        WorkspaceVolumeState? current)
    {
        if (current is null)
        {
            if (request.Operation != EnvironmentWorkspaceVolumeOperation.Create ||
                request.ExpectedTransitionRevision != 0 ||
                request.ExpectedResourceGeneration != 0 ||
                request.ExpectedDataGeneration != 0)
                throw new EnvironmentLifecycleException(
                    "environment_volume_unknown",
                    "Only an explicit Create transition can register an unknown workspace volume.");
            return new(
                1,
                0,
                request.TargetDataGeneration,
                EnvironmentWorkspaceVolumeState.Requested);
        }

        if (current.TransitionRevision != request.ExpectedTransitionRevision ||
            current.ResourceGeneration != request.ExpectedResourceGeneration ||
            current.DataGeneration != request.ExpectedDataGeneration)
            throw new EnvironmentLifecycleException(
                "environment_volume_generation_conflict",
                "The expected workspace-volume transition, resource, or data generation is stale.");
        if (current.State == EnvironmentWorkspaceVolumeState.Released)
            throw new EnvironmentLifecycleException(
                "environment_volume_released",
                "A released workspace volume cannot be revived.");

        var targetState = request.Operation switch
        {
            EnvironmentWorkspaceVolumeOperation.Provision
                when current.State == EnvironmentWorkspaceVolumeState.Requested &&
                     current.ResourceGeneration == 0 =>
                EnvironmentWorkspaceVolumeState.Ready,
            EnvironmentWorkspaceVolumeOperation.Replace
                when current.State == EnvironmentWorkspaceVolumeState.Ready &&
                     current.ResourceGeneration > 0 =>
                EnvironmentWorkspaceVolumeState.Ready,
            EnvironmentWorkspaceVolumeOperation.Bind
                when current.State == EnvironmentWorkspaceVolumeState.Ready =>
                EnvironmentWorkspaceVolumeState.Bound,
            EnvironmentWorkspaceVolumeOperation.Unbind
                when current.State == EnvironmentWorkspaceVolumeState.Bound =>
                EnvironmentWorkspaceVolumeState.Ready,
            EnvironmentWorkspaceVolumeOperation.Attach
                when current.State == EnvironmentWorkspaceVolumeState.Bound =>
                EnvironmentWorkspaceVolumeState.Attached,
            EnvironmentWorkspaceVolumeOperation.Detach
                when current.State == EnvironmentWorkspaceVolumeState.Attached =>
                EnvironmentWorkspaceVolumeState.Bound,
            EnvironmentWorkspaceVolumeOperation.Flush
                when current.State is EnvironmentWorkspaceVolumeState.Ready or
                    EnvironmentWorkspaceVolumeState.Bound or
                    EnvironmentWorkspaceVolumeState.Attached =>
                current.State,
            EnvironmentWorkspaceVolumeOperation.Release
                when current.State is EnvironmentWorkspaceVolumeState.Requested or
                    EnvironmentWorkspaceVolumeState.Ready =>
                EnvironmentWorkspaceVolumeState.Released,
            _ => throw new EnvironmentLifecycleException(
                "environment_volume_transition_invalid",
                "The workspace-volume operation is not valid for its current owner-recorded state.")
        };
        // Only Provision and Replace advance the resource generation; Flush advances the data generation.
        var targetResourceGeneration = request.Operation switch
        {
            EnvironmentWorkspaceVolumeOperation.Provision or EnvironmentWorkspaceVolumeOperation.Replace =>
                checked(current.ResourceGeneration + 1),
            _ => current.ResourceGeneration
        };
        return new(
            checked(current.TransitionRevision + 1),
            targetResourceGeneration,
            request.TargetDataGeneration,
            targetState);
    }

    private static void ValidateWorkspaceVolumeCommand(WorkspaceVolumeTransitionCommand request)
    {
        ArgumentNullException.ThrowIfNull(request.EnvironmentFence);
        ValidateVolumeId(request.VolumeId);
        if (request.ExpectedTransitionRevision < 0)
            throw new ArgumentOutOfRangeException(nameof(request.ExpectedTransitionRevision));
        if (request.ExpectedResourceGeneration < 0)
            throw new ArgumentOutOfRangeException(nameof(request.ExpectedResourceGeneration));
        if (request.ExpectedDataGeneration < 0)
            throw new ArgumentOutOfRangeException(nameof(request.ExpectedDataGeneration));
        if (!Enum.IsDefined(request.Operation))
            throw new ArgumentOutOfRangeException(nameof(request.Operation));
        ArgumentException.ThrowIfNullOrWhiteSpace(request.IdempotencyKey);
        if (request.IdempotencyKey.Length > 128 || request.IdempotencyKey.Any(char.IsControl))
            throw new ArgumentException(
                "Idempotency keys must be bounded and contain no control characters.",
                nameof(request.IdempotencyKey));

        if (request.Operation == EnvironmentWorkspaceVolumeOperation.Create)
        {
            if (request.ExpectedTransitionRevision != 0 ||
                request.ExpectedResourceGeneration != 0 ||
                request.ExpectedDataGeneration != 0 ||
                request.NextDataGeneration is not null)
                throw new ArgumentException(
                    "Create requires zero expected counters and no next data generation.",
                    nameof(request));
            if (request.SpecificationJson is null)
                throw new ArgumentException(
                    "Create requires the immutable workspace-volume specification.",
                    nameof(request));
            using var specification = JsonDocument.Parse(request.SpecificationJson);
            if (specification.RootElement.ValueKind != JsonValueKind.Object)
                throw new ArgumentException(
                    "Create requires the immutable workspace-volume specification as a JSON object.",
                    nameof(request));
        }
        else
        {
            if (request.ExpectedTransitionRevision == 0)
                throw new ArgumentOutOfRangeException(
                    nameof(request.ExpectedTransitionRevision),
                    "Only explicit volume creation may start at transition revision zero.");
            if (request.SpecificationJson is not null)
                throw new ArgumentException(
                    "Only Create may include a workspace-volume specification.",
                    nameof(request));
        }

        if (request.Operation == EnvironmentWorkspaceVolumeOperation.Provision &&
            request.ExpectedResourceGeneration != 0)
            throw new ArgumentOutOfRangeException(
                nameof(request.ExpectedResourceGeneration),
                "Initial provisioning requires no current provider resource generation.");
        if (request.Operation == EnvironmentWorkspaceVolumeOperation.Replace &&
            request.ExpectedResourceGeneration == 0)
            throw new ArgumentOutOfRangeException(
                nameof(request.ExpectedResourceGeneration),
                "Resource replacement requires an existing provider resource generation.");
        if (request.Operation is not (EnvironmentWorkspaceVolumeOperation.Create or
            EnvironmentWorkspaceVolumeOperation.Provision or
            EnvironmentWorkspaceVolumeOperation.Release) &&
            request.ExpectedResourceGeneration == 0)
            throw new ArgumentOutOfRangeException(
                nameof(request.ExpectedResourceGeneration),
                "This operation requires an existing provider resource generation.");

        if (request.Operation == EnvironmentWorkspaceVolumeOperation.Flush)
        {
            if (request.ExpectedDataGeneration == long.MaxValue)
                throw new ArgumentOutOfRangeException(
                    nameof(request.ExpectedDataGeneration),
                    "The requested flush would overflow the data generation.");
            if (request.NextDataGeneration != request.ExpectedDataGeneration + 1)
                throw new ArgumentException(
                    "Flush must request exactly the next data generation.",
                    nameof(request.NextDataGeneration));
        }
        else if (request.NextDataGeneration is not null)
        {
            throw new ArgumentException(
                "Only Flush may request a next data generation.",
                nameof(request.NextDataGeneration));
        }

        if (((request.Operation is EnvironmentWorkspaceVolumeOperation.Provision or
                  EnvironmentWorkspaceVolumeOperation.Replace) &&
              request.ExpectedResourceGeneration == long.MaxValue) ||
            request.ExpectedTransitionRevision == long.MaxValue)
            throw new ArgumentOutOfRangeException(
                nameof(request.ExpectedTransitionRevision),
                "The requested transition would overflow a generation counter.");
    }

    private static EnvironmentWorkspaceVolumeTransitionReservation ToVolumeReservation(
        WorkspaceVolumeOperation operation,
        bool replayed) =>
        new(
            operation.OperationId,
            operation.Fence,
            operation.ResourceId,
            operation.ExpectedTransitionRevision,
            operation.ExpectedResourceGeneration,
            operation.ExpectedDataGeneration,
            operation.ExpectedResource,
            operation.ExpectedProviderBinding,
            operation.TargetTransitionRevision,
            operation.TargetResourceGeneration,
            operation.TargetDataGeneration,
            operation.TargetState,
            operation.Operation,
            operation.State,
            replayed)
        {
            FlushEvidence = operation.FlushEvidence,
            TargetResource = operation.TargetResource
        };

    private static EnvironmentWorkspaceVolumeTransitionResult ToVolumeResult(
        WorkspaceVolumeOperation operation,
        bool replayed) =>
        new(
            operation.OperationId,
            operation.Fence,
            operation.ResourceId,
            operation.ExpectedTransitionRevision,
            operation.ExpectedResourceGeneration,
            operation.ExpectedDataGeneration,
            operation.ExpectedResource,
            operation.TargetTransitionRevision,
            operation.TargetResourceGeneration,
            operation.TargetDataGeneration,
            operation.TargetResource,
            operation.TargetState,
            operation.Operation,
            operation.State,
            replayed)
        {
            FlushEvidence = operation.FlushEvidence
        };

    /// <summary>Blocks Environment release while provider effects, leases, or cleanup remain unresolved.</summary>
    private static async Task EnsureOwnerResourcesReleasedAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        EnvironmentOwnerIdentity owner,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand($"""
            SELECT
                EXISTS (
                    SELECT 1 FROM {OwnerEffects}
                    WHERE tenant_id = @tenant_id AND project_id = @project_id
                      AND run_id = @run_id AND environment_id = @environment_id
                      AND effect_state IN ('Reserved', 'ReconciliationRequired')
                )
                OR EXISTS (
                    SELECT 1 FROM (
                        SELECT DISTINCT ON (resource_id) resource_id, target_volume_state
                        FROM {OwnerEffects}
                        WHERE tenant_id = @tenant_id AND project_id = @project_id
                          AND run_id = @run_id AND environment_id = @environment_id
                          AND effect_kind = 'WorkspaceVolume' AND effect_state = 'Completed'
                        ORDER BY resource_id, target_transition_revision DESC
                    ) AS volumes
                    WHERE volumes.target_volume_state <> 'Released'
                )
                OR EXISTS (
                    SELECT 1 FROM (
                        SELECT DISTINCT ON (resource_id) resource_id, operation, effect_state
                        FROM {OwnerEffects}
                        WHERE tenant_id = @tenant_id AND project_id = @project_id
                          AND run_id = @run_id AND environment_id = @environment_id
                          AND effect_kind = 'NetworkPolicy'
                          AND effect_state IN ('Completed', 'Reconciled')
                        ORDER BY resource_id, policy_generation DESC
                    ) AS policies
                    WHERE policies.operation <> 'Revoke'
                       OR policies.effect_state NOT IN ('Completed', 'Reconciled')
                )
                OR EXISTS (
                    SELECT 1 FROM {WorkspaceVolumeCleanup}
                    WHERE tenant_id = @tenant_id AND project_id = @project_id
                      AND run_id = @run_id AND environment_id = @environment_id
                      AND state <> 'Completed'
                )
                OR EXISTS (
                    SELECT 1 FROM {SandboxLeases}
                    WHERE tenant_id = @tenant_id AND project_id = @project_id
                      AND run_id = @run_id AND environment_id = @environment_id
                      AND lease_state NOT IN ('Released', 'Failed')
                )
                OR EXISTS (
                    SELECT 1 FROM {SandboxProviderAttempts}
                    WHERE tenant_id = @tenant_id AND project_id = @project_id
                      AND run_id = @run_id AND environment_id = @environment_id
                      AND attempt_state IN ('InProgress', 'ResultRecorded', 'Unknown', 'LegacyUnknown')
                )
                OR EXISTS (
                    SELECT 1 FROM {SandboxLateResourceCleanups}
                    WHERE tenant_id = @tenant_id AND project_id = @project_id
                      AND run_id = @run_id AND environment_id = @environment_id
                      AND release_receipt_json IS NULL
                )
            """, connection, transaction);
        AddOwnerParameters(command, owner);
        if (await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is true)
            throw new EnvironmentLifecycleException(
                "environment_resources_not_released",
                "Environment release requires every owner-recorded provider effect to be released or reconciled first.");
    }

    /// <summary>Blocks a lifecycle generation advance while prior Sandbox resources or cleanup remain unresolved.</summary>
    private static async Task EnsureSandboxReleasedBeforeFenceAdvanceAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        EnvironmentOwnerIdentity owner,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand($"""
            SELECT EXISTS (
                SELECT 1 FROM {SandboxLeases}
                WHERE tenant_id = @tenant_id AND project_id = @project_id
                 AND run_id = @run_id AND environment_id = @environment_id
                 AND lease_state NOT IN ('Released', 'Failed')
            )
            OR EXISTS (
                SELECT 1 FROM {SandboxProviderAttempts}
                WHERE tenant_id = @tenant_id AND project_id = @project_id
                  AND run_id = @run_id AND environment_id = @environment_id
                  AND attempt_state IN ('InProgress', 'ResultRecorded', 'Unknown', 'LegacyUnknown')
            )
            OR EXISTS (
                SELECT 1 FROM {SandboxLateResourceCleanups}
                WHERE tenant_id = @tenant_id AND project_id = @project_id
                  AND run_id = @run_id AND environment_id = @environment_id
                  AND release_receipt_json IS NULL
            )
            """, connection, transaction);
        AddOwnerParameters(command, owner);
        if (await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is true)
            throw new EnvironmentLifecycleException(
                "environment_sandbox_lease_active",
                "Environment lifecycle generation cannot advance while a Sandbox lease is not fully retired.");
    }

    private static async Task<EnvironmentLifecycleSnapshot?> ReadOwnerAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction? transaction,
        EnvironmentOwnerIdentity owner,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand($"""
            SELECT lifecycle_generation, state
            FROM {Owners}
            WHERE tenant_id = @tenant_id AND project_id = @project_id
              AND run_id = @run_id AND environment_id = @environment_id
            """, connection, transaction);
        AddOwnerParameters(command, owner);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
            ? Snapshot(owner, reader.GetInt64(0), reader.GetString(1))
            : null;
    }

    /// <summary>Checks owner state and generation within the caller's transaction before committing an effect.</summary>
    private static async Task RequireActiveInTransactionAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        EnvironmentGenerationFence fence,
        CancellationToken cancellationToken)
    {
        var current = await ReadOwnerAsync(connection, transaction, fence.Owner, cancellationToken)
            .ConfigureAwait(false);
        if (current is null)
            throw new EnvironmentLifecycleException(
                "environment_unknown",
                "The exact Environment owner tuple is not registered.");
        if (current.State == EnvironmentLifecycleState.Released)
            throw new EnvironmentLifecycleException(
                "environment_released",
                "A released Environment cannot accept provider operations.");
        if (current.Fence != fence)
            throw new EnvironmentLifecycleException(
                "environment_fence_stale",
                "The Environment lifecycle fence is stale.");
    }

    /// <summary>Reports whether a failed insert/update reflects a missing, released, or stale owner fence.</summary>
    private static async Task ThrowOwnerConflictAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        EnvironmentOwnerIdentity owner,
        CancellationToken cancellationToken)
    {
        var current = await ReadOwnerAsync(connection, transaction, owner, cancellationToken)
            .ConfigureAwait(false);
        if (current is null)
            throw new EnvironmentLifecycleException(
                "environment_unknown",
                "The Environment owner tuple is not registered at the expected lifecycle generation.");
        if (current.State == EnvironmentLifecycleState.Released)
            throw new EnvironmentLifecycleException(
                "environment_released",
                "A released Environment cannot be revived.");
        throw new EnvironmentLifecycleException(
            "environment_generation_conflict",
            "The expected Environment lifecycle generation is stale.");
    }

    /// <summary>
    /// Takes a transaction-scoped advisory lock derived from all length-prefixed owner fields.
    /// Callers use it to serialize independent lifecycle and provider mutations for the same Environment.
    /// </summary>
    internal static async Task AcquireOwnerLockAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        EnvironmentOwnerIdentity owner,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            "SELECT pg_advisory_xact_lock(hashtextextended(@owner_lock, 0))",
            connection,
            transaction);
        var ownerKey = string.Concat(
            owner.TenantId.Length, ":", owner.TenantId,
            owner.ProjectId.Length, ":", owner.ProjectId,
            owner.RunId.Length, ":", owner.RunId,
            owner.EnvironmentId.Length, ":", owner.EnvironmentId);
        command.Parameters.AddWithValue("owner_lock", NpgsqlDbType.Text, ownerKey);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task<(string Fingerprint, long Generation, EnvironmentLifecycleState State, Guid OperationId)?>
        ReadLifecycleOperationAsync(
            NpgsqlConnection connection,
            NpgsqlTransaction transaction,
            EnvironmentOwnerIdentity owner,
            string idempotencyKey,
            CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand($"""
            SELECT request_fingerprint, result_lifecycle_generation, result_state, operation_id
            FROM {LifecycleOperations}
            WHERE tenant_id = @tenant_id AND project_id = @project_id
              AND run_id = @run_id AND environment_id = @environment_id
              AND idempotency_key = @idempotency_key
            """, connection, transaction);
        AddOwnerParameters(command, owner);
        command.Parameters.AddWithValue("idempotency_key", NpgsqlDbType.Text, idempotencyKey);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
            ? (reader.GetString(0), reader.GetInt64(1), ParseLifecycleState(reader.GetString(2)), reader.GetGuid(3))
            : null;
    }

    private static async Task<(long VerifiedGeneration, bool HasUnresolvedEffect)> ReadNetworkPolicyStateAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        EnvironmentOwnerIdentity owner,
        string resourceId,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand($"""
            SELECT COALESCE((
                SELECT policy_generation
                FROM {OwnerEffects}
                WHERE tenant_id = @tenant_id AND project_id = @project_id
                  AND run_id = @run_id AND environment_id = @environment_id
                  AND effect_kind = 'NetworkPolicy'
                  AND resource_id = @resource_id
                  AND effect_state IN ('Completed', 'Reconciled')
                ORDER BY policy_generation DESC
                LIMIT 1
            ), 0),
            EXISTS (
                SELECT 1 FROM {OwnerEffects}
                WHERE tenant_id = @tenant_id AND project_id = @project_id
                  AND run_id = @run_id AND environment_id = @environment_id
                  AND effect_kind = 'NetworkPolicy'
                  AND resource_id = @resource_id
                  AND effect_state IN ('Reserved', 'ReconciliationRequired')
            )
            """, connection, transaction);
        AddOwnerParameters(command, owner);
        command.Parameters.AddWithValue("resource_id", NpgsqlDbType.Text, resourceId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
        return (reader.GetInt64(0), reader.GetBoolean(1));
    }

    private static async Task<(string Fingerprint, EnvironmentNetworkEffectReservation Reservation)?>
        ReadNetworkEffectByIdempotencyAsync(
            NpgsqlConnection connection,
            NpgsqlTransaction transaction,
            EnvironmentOwnerIdentity owner,
            string idempotencyKey,
            CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand($"""
            SELECT operation_id, lifecycle_generation, resource_id, policy_generation,
                   expected_previous_policy_generation, operation, effect_state, request_fingerprint
            FROM {OwnerEffects}
            WHERE tenant_id = @tenant_id AND project_id = @project_id
              AND run_id = @run_id AND environment_id = @environment_id
              AND effect_kind = 'NetworkPolicy'
              AND idempotency_key = @idempotency_key
            """, connection, transaction);
        AddOwnerParameters(command, owner);
        command.Parameters.AddWithValue("idempotency_key", NpgsqlDbType.Text, idempotencyKey);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
            ? (reader.GetString(7), ReadNetworkEffectReservation(reader, owner, replayed: false))
            : null;
    }

    private static async Task<EnvironmentNetworkEffectReservation?> ReadNetworkEffectByIdAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid operationId,
        EnvironmentOwnerIdentity owner,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand($"""
            SELECT operation_id, lifecycle_generation, resource_id, policy_generation,
                   expected_previous_policy_generation, operation, effect_state, request_fingerprint
            FROM {OwnerEffects}
            WHERE operation_id = @operation_id
              AND tenant_id = @tenant_id AND project_id = @project_id
              AND run_id = @run_id AND environment_id = @environment_id
              AND effect_kind = 'NetworkPolicy'
            """, connection, transaction);
        command.Parameters.AddWithValue("operation_id", NpgsqlDbType.Uuid, operationId);
        AddOwnerParameters(command, owner);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
            ? ReadNetworkEffectReservation(reader, owner, replayed: false)
            : null;
    }

    private static EnvironmentNetworkEffectReservation ReadNetworkEffectReservation(
        NpgsqlDataReader reader,
        EnvironmentOwnerIdentity owner,
        bool replayed) =>
        new(
            reader.GetGuid(0),
            new EnvironmentGenerationFence(owner, reader.GetInt64(1)),
            reader.GetString(2),
            reader.GetInt64(3),
            reader.GetInt64(4),
            Enum.Parse<EnvironmentNetworkEffectKind>(reader.GetString(5), ignoreCase: false),
            Enum.Parse<EnvironmentNetworkEffectState>(reader.GetString(6), ignoreCase: false),
            replayed);

    private static void AddOwnerParameters(NpgsqlCommand command, EnvironmentOwnerIdentity owner)
    {
        command.Parameters.AddWithValue("tenant_id", NpgsqlDbType.Text, owner.TenantId);
        command.Parameters.AddWithValue("project_id", NpgsqlDbType.Text, owner.ProjectId);
        command.Parameters.AddWithValue("run_id", NpgsqlDbType.Text, owner.RunId);
        command.Parameters.AddWithValue("environment_id", NpgsqlDbType.Text, owner.EnvironmentId);
    }

    private static void AddCleanupLeaseParameters(
        NpgsqlCommand command,
        EnvironmentWorkspaceVolumeCleanupLease lease)
    {
        command.Parameters.AddWithValue("work_id", NpgsqlDbType.Uuid, lease.WorkId);
        AddOwnerParameters(command, lease.Fence.Owner);
        command.Parameters.AddWithValue(
            "lifecycle_generation",
            NpgsqlDbType.Bigint,
            lease.Fence.LifecycleGeneration);
        command.Parameters.AddWithValue(
            "source_replace_operation_id",
            NpgsqlDbType.Uuid,
            lease.SourceReplaceOperationId);
        command.Parameters.AddWithValue(
            "source_lifecycle_generation",
            NpgsqlDbType.Bigint,
            lease.SourceLifecycleGeneration);
        command.Parameters.AddWithValue("resource_generation", NpgsqlDbType.Bigint, lease.ResourceGeneration);
        command.Parameters.AddWithValue("lease_revision", NpgsqlDbType.Bigint, lease.LeaseRevision);
        command.Parameters.AddWithValue("lease_id", NpgsqlDbType.Uuid, lease.LeaseId);
        command.Parameters.AddWithValue(
            "release_request_json",
            NpgsqlDbType.Jsonb,
            JsonSerializer.Serialize(lease.ReleaseRequest, JsonOptions));
    }

    private static EnvironmentWorkspaceVolumeCleanupStatus ReadCleanupStatus(NpgsqlDataReader reader) =>
        new(
            reader.GetGuid(0),
            reader.GetGuid(1),
            reader.GetString(2),
            reader.GetInt64(3),
            Enum.Parse<EnvironmentWorkspaceVolumeCleanupState>(reader.GetString(4), ignoreCase: false),
            reader.GetInt64(5),
            reader.IsDBNull(6) ? null : reader.GetFieldValue<DateTimeOffset>(6));

    private static EnvironmentLifecycleSnapshot Snapshot(
        EnvironmentOwnerIdentity owner,
        long generation,
        string state) =>
        new(
            new EnvironmentGenerationFence(owner, generation),
            ParseLifecycleState(state));

    private static EnvironmentLifecycleState ParseLifecycleState(string state) =>
        Enum.Parse<EnvironmentLifecycleState>(state, ignoreCase: false);

    private static string LifecycleFingerprint(EnvironmentLifecycleTransitionRequest request) =>
        Fingerprint(string.Join('\0',
            "lifecycle",
            request.Owner.TenantId,
            request.Owner.ProjectId,
            request.Owner.RunId,
            request.Owner.EnvironmentId,
            request.ExpectedLifecycleGeneration.ToString(System.Globalization.CultureInfo.InvariantCulture),
            request.TargetState.ToString()));

    private static string NetworkEffectFingerprint(
        EnvironmentGenerationFence fence,
        string resourceId,
        long policyGeneration,
        long expectedPreviousPolicyGeneration,
        EnvironmentNetworkEffectKind kind) =>
        Fingerprint(string.Join('\0',
            "network",
            fence.Owner.TenantId,
            fence.Owner.ProjectId,
            fence.Owner.RunId,
            fence.Owner.EnvironmentId,
            fence.LifecycleGeneration.ToString(System.Globalization.CultureInfo.InvariantCulture),
            resourceId,
            policyGeneration.ToString(System.Globalization.CultureInfo.InvariantCulture),
            expectedPreviousPolicyGeneration.ToString(System.Globalization.CultureInfo.InvariantCulture),
            kind.ToString()));

    private static string WorkspaceVolumeFingerprint(
        WorkspaceVolumeTransitionCommand request) =>
        Fingerprint(string.Join('\0',
            "workspace-volume",
            request.EnvironmentFence.Owner.TenantId,
            request.EnvironmentFence.Owner.ProjectId,
            request.EnvironmentFence.Owner.RunId,
            request.EnvironmentFence.Owner.EnvironmentId,
            request.EnvironmentFence.LifecycleGeneration.ToString(System.Globalization.CultureInfo.InvariantCulture),
            request.VolumeId,
            request.ExpectedTransitionRevision.ToString(System.Globalization.CultureInfo.InvariantCulture),
            request.ExpectedResourceGeneration.ToString(System.Globalization.CultureInfo.InvariantCulture),
            request.ExpectedDataGeneration.ToString(System.Globalization.CultureInfo.InvariantCulture),
            request.TargetDataGeneration.ToString(System.Globalization.CultureInfo.InvariantCulture),
            request.SpecificationJson ?? string.Empty,
            request.Operation.ToString()));

    private static JsonElement ParseSpecification(string specificationJson)
    {
        using var document = JsonDocument.Parse(specificationJson);
        // Clone the value so it remains valid after its JsonDocument is disposed.
        return document.RootElement.Clone();
    }

    // The callers use NUL separators so distinct field boundaries stay distinct.
    private static string Fingerprint(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    private static void ValidatePolicyEffect(
        string resourceId,
        long policyGeneration,
        long expectedPreviousPolicyGeneration,
        EnvironmentNetworkEffectKind kind,
        string idempotencyKey)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(resourceId, nameof(resourceId));
        if (resourceId.Length > 512 || resourceId.Any(char.IsControl))
            throw new ArgumentException(
                "Network policy resource IDs must be bounded and contain no control characters.",
                nameof(resourceId));
        if (policyGeneration <= 0 || expectedPreviousPolicyGeneration < 0 ||
            policyGeneration <= expectedPreviousPolicyGeneration)
            throw new ArgumentOutOfRangeException(
                nameof(policyGeneration),
                "Policy generation must be positive and greater than its explicit expected previous generation.");
        if (!Enum.IsDefined(kind))
            throw new ArgumentOutOfRangeException(nameof(kind));
        ArgumentException.ThrowIfNullOrWhiteSpace(idempotencyKey, nameof(idempotencyKey));
        if (idempotencyKey.Length > 128 || idempotencyKey.Any(char.IsControl))
            throw new ArgumentException("Idempotency keys must be bounded and contain no control characters.", nameof(idempotencyKey));
    }

    private static void ValidateVolumeId(string volumeId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(volumeId);
        if (volumeId.Length > 256 || volumeId.Any(char.IsControl))
            throw new ArgumentException(
                "Workspace volume IDs must be bounded and contain no control characters.",
                nameof(volumeId));
    }

    private static void ValidateRecoveryPage(
        string tenantId,
        string projectId,
        string runId,
        string afterId,
        int take)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        _ = new EnvironmentOwnerIdentity(tenantId, projectId, runId, "environment-validation");
        ArgumentNullException.ThrowIfNull(afterId);
        if (afterId.Length > 256 || afterId.Any(char.IsControl) || take is < 2 or > 101)
            throw new ArgumentOutOfRangeException(nameof(take), "Recovery pages must request 2 through 101 records.");
    }

    private static bool IsValidStorageResource(ProviderResourceRef? resource, long generation) =>
        resource is { Seam: ProviderSeam.Storage } &&
        resource.Generation == generation &&
        !string.IsNullOrWhiteSpace(resource.ProviderId) &&
        resource.ProviderId.Length <= 256 &&
        !resource.ProviderId.Any(char.IsControl) &&
        !string.IsNullOrWhiteSpace(resource.ResourceId) &&
        resource.ResourceId.Length <= 512 &&
        !resource.ResourceId.Any(char.IsControl);

    private static bool IsValidProviderBinding(
        WorkspaceVolumeProviderBindingSnapshot? binding,
        ProviderResourceRef? resource)
    {
        if (binding is null || resource is null)
            return false;
        try
        {
            _ = binding.ValidateFor(resource);
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    /// <summary>Validated request fields used to reserve or complete one workspace-volume transition.</summary>
    private sealed record WorkspaceVolumeTransitionCommand(
        EnvironmentGenerationFence EnvironmentFence,
        string VolumeId,
        long ExpectedTransitionRevision,
        long ExpectedResourceGeneration,
        long ExpectedDataGeneration,
        long? NextDataGeneration,
        EnvironmentWorkspaceVolumeOperation Operation,
        string IdempotencyKey,
        string? SpecificationJson)
    {
        public long TargetDataGeneration => NextDataGeneration ?? ExpectedDataGeneration;
    }

    /// <summary>Current persisted volume lifecycle, resource, transition revision, and data generation.</summary>
    private sealed record WorkspaceVolumeState(
        long TransitionRevision,
        long ResourceGeneration,
        long DataGeneration,
        EnvironmentWorkspaceVolumeState State,
        EnvironmentWorkspaceVolumeOperation LastOperation,
        ProviderResourceRef? Resource,
        WorkspaceVolumeProviderBindingSnapshot? ProviderBinding);

    /// <summary>Target volume state computed for a transition before it is written to storage.</summary>
    private sealed record WorkspaceVolumeTarget(
        long TransitionRevision,
        long ResourceGeneration,
        long DataGeneration,
        EnvironmentWorkspaceVolumeState State);

    /// <summary>Persisted result fields for an in-flight workspace-volume provider operation.</summary>
    private sealed record WorkspaceVolumeOperation(
        Guid OperationId,
        EnvironmentOwnerIdentity Owner,
        long LifecycleGeneration,
        string ResourceId,
        long ExpectedTransitionRevision,
        long ExpectedResourceGeneration,
        long ExpectedDataGeneration,
        long TargetTransitionRevision,
        long TargetResourceGeneration,
        long TargetDataGeneration,
        EnvironmentWorkspaceVolumeState TargetState,
        EnvironmentWorkspaceVolumeOperation Operation,
        string IdempotencyKey,
        string RequestFingerprint,
        EnvironmentWorkspaceVolumeTransitionState State,
        DateTimeOffset CreatedAt,
        DateTimeOffset? CompletedAt,
        string? SpecificationJson,
        ProviderResourceRef? ExpectedResource,
        ProviderResourceRef? TargetResource,
        WorkspaceVolumeProviderBindingSnapshot? ExpectedProviderBinding,
        WorkspaceVolumeProviderBindingSnapshot? TargetProviderBinding)
    {
        /// <summary>Combines the owner identity and lifecycle generation used to fence this operation.</summary>
        public EnvironmentGenerationFence Fence => new(Owner, LifecycleGeneration);

        /// <summary>Verified provider receipt retained for a flush so reconciliation can check the exact result.</summary>
        public WorkspaceVolumeFlushEvidence? FlushEvidence { get; init; }
    }
}
