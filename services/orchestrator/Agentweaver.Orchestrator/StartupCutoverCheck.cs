using System.Data;
using System.Text.RegularExpressions;
using Npgsql;

namespace Agentweaver.Orchestrator;

internal sealed record StartupCutoverCensus(
    string OrchestratorSchema,
    string EnvironmentSchema,
    long UnresolvedRootContinuations,
    long UnresolvedChildContinuations,
    long UnresolvedProviderAttempts,
    long UnresolvedLateCleanups,
    long UnresolvedNonReadyLeases,
    long HealthyReadyPlacements,
    long SettledHistory)
{
    public bool IsReady =>
        UnresolvedRootContinuations == 0 &&
        UnresolvedChildContinuations == 0 &&
        UnresolvedProviderAttempts == 0 &&
        UnresolvedLateCleanups == 0 &&
        UnresolvedNonReadyLeases == 0;

    public string FormatMarker() =>
        $"STARTUP_CUTOVER_CHECK_RESULT status={(IsReady ? "ready" : "blocked")} " +
        $"orchestratorSchema={OrchestratorSchema} environmentSchema={EnvironmentSchema} " +
        $"unresolvedRootContinuations={UnresolvedRootContinuations} " +
        $"unresolvedChildContinuations={UnresolvedChildContinuations} " +
        $"unresolvedProviderAttempts={UnresolvedProviderAttempts} " +
        $"unresolvedLateCleanups={UnresolvedLateCleanups} " +
        $"unresolvedNonReadyLeases={UnresolvedNonReadyLeases} " +
        $"healthyReadyPlacements={HealthyReadyPlacements} " +
        $"settledHistory={SettledHistory}";
}

/// <summary>
/// Reads Orchestrator and Environment startup persistence in one REPEATABLE READ READ ONLY snapshot
/// to prove whether any unfinished starts, Active-lease continuations, or startup cleanups remain.
/// </summary>
internal static class StartupCutoverCheck
{
    private static readonly Regex SchemaPattern = new(
        "^[a-z][a-z0-9_]{0,62}\\z", RegexOptions.CultureInvariant);

    private static readonly string[] RequiredOrchestratorTables =
    [
        "coordination_schema_migrations",
        "accepted_runs",
        "coordination_sessions",
        "coordination_execution_operations",
        "session_consistency_manifests",
        "runtime_run_start_intents",
        "runtime_registration_heads",
        "runtime_registration_revisions",
        "runtime_replacement_operations",
    ];

    private static readonly string[] RequiredEnvironmentTables =
    [
        "__ef_migrations_history",
        "owners",
        "sandbox_leases",
        "sandbox_provider_attempts",
        "sandbox_late_resource_cleanups",
    ];

    public static async Task<StartupCutoverCensus> RunAsync(
        NpgsqlDataSource dataSource,
        string orchestratorSchema,
        string environmentSchema,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(dataSource);
        ValidateSchema(orchestratorSchema, nameof(orchestratorSchema));
        ValidateSchema(environmentSchema, nameof(environmentSchema));

        var o = Quote(orchestratorSchema);
        var e = Quote(environmentSchema);

        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(
            IsolationLevel.RepeatableRead, cancellationToken).ConfigureAwait(false);
        await using (var readOnly = new NpgsqlCommand("SET TRANSACTION READ ONLY", connection, transaction))
            await readOnly.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

        foreach (var table in RequiredOrchestratorTables)
            await RequireTableAsync(connection, transaction, orchestratorSchema, table, cancellationToken).ConfigureAwait(false);
        foreach (var table in RequiredEnvironmentTables)
            await RequireTableAsync(connection, transaction, environmentSchema, table, cancellationToken).ConfigureAwait(false);

        await using var command = new NpgsqlCommand($$"""
            WITH startup_leases AS (
                SELECT l.*
                FROM {{e}}.sandbox_leases l
                WHERE l.provision_idempotency_key ~ '^coordinator-start-[0-9a-f]{64}:sandbox:[0-9a-f]{32}$'
                   OR EXISTS (
                       SELECT 1 FROM {{o}}.runtime_run_start_intents i
                       WHERE i.tenant_id = l.tenant_id AND i.project_id = l.project_id
                         AND i.run_id = l.run_id AND i.environment_id = l.environment_id
                   )
            ),
            intent_status AS (
                SELECT
                    i.tenant_id,
                    i.project_id,
                    i.run_id,
                    i.environment_id,
                    (i.receipt_links -> 'placement' ->> 'sandboxOperationId') AS operation_id_text,
                    (i.receipt_links ? 'childStart') AS is_child,
                    (
                        (
                            (i.state = 'cleanup_complete' AND i.cleanup_obligation = TRUE)
                            OR (
                                i.state = 'ready'
                                AND i.cleanup_obligation = FALSE
                                AND i.runtime_instance_id IS NOT NULL
                                AND EXISTS (
                                    SELECT 1 FROM {{o}}.coordination_execution_operations op
                                    JOIN {{o}}.session_consistency_manifests m
                                      ON m.project_id = op.project_id
                                     AND m.run_id = op.run_id
                                     AND m.session_id = op.session_id
                                     AND m.operation_id = op.operation_id
                                    WHERE op.project_id = i.project_id
                                      AND op.run_id = i.run_id
                                      AND op.session_id = i.root_session_id
                                      AND op.operation_kind = 'suspend'
                                      AND op.operation_phase = 'placement_released'
                                      AND op.owner_execution_fence = i.execution_fence
                                      AND m.manifest_state = 'suspended'
                                      AND m.owner_execution_fence = i.execution_fence
                                      AND m.claimed_execution_fence = i.execution_fence
                                )
                                AND EXISTS (
                                    SELECT 1 FROM {{o}}.runtime_registration_heads h
                                    JOIN {{o}}.runtime_registration_revisions v
                                      ON v.runtime_instance_id = h.runtime_instance_id
                                     AND v.revision = h.current_revision
                                    WHERE h.runtime_instance_id = i.runtime_instance_id
                                      AND v.state = 1
                                )
                            )
                        )
                        AND NOT EXISTS (
                            SELECT 1 FROM {{e}}.sandbox_leases l
                            WHERE l.tenant_id = i.tenant_id AND l.project_id = i.project_id
                              AND l.run_id = i.run_id AND l.environment_id = i.environment_id
                              AND l.is_current = TRUE
                              AND l.lease_state NOT IN ('Released', 'Failed')
                        )
                        AND NOT EXISTS (
                            SELECT 1 FROM {{e}}.sandbox_provider_attempts pa
                            WHERE pa.tenant_id = i.tenant_id AND pa.project_id = i.project_id
                              AND pa.run_id = i.run_id AND pa.environment_id = i.environment_id
                              AND pa.attempt_state IN ('InProgress', 'ResultRecorded', 'Unknown', 'LegacyUnknown')
                        )
                        AND NOT EXISTS (
                            SELECT 1 FROM {{e}}.sandbox_late_resource_cleanups lrc
                            WHERE lrc.tenant_id = i.tenant_id AND lrc.project_id = i.project_id
                              AND lrc.run_id = i.run_id AND lrc.environment_id = i.environment_id
                              AND lrc.release_receipt_json IS NULL
                        )
                        AND NOT EXISTS (
                            SELECT 1 FROM {{o}}.runtime_replacement_operations ro
                            WHERE ro.tenant_id = i.tenant_id AND ro.project_id = i.project_id
                              AND ro.run_id = i.run_id AND ro.root_session_id = i.root_session_id
                              AND ro.state IN ('pending', 'cleanup_pending')
                        )
                    ) AS is_settled_history,
                    (
                        i.state = 'ready'
                        AND i.cleanup_obligation = FALSE
                        AND i.environment_id IS NOT NULL
                        AND i.runtime_instance_id IS NOT NULL
                        AND (i.receipt_links ? 'placement')
                        AND (i.receipt_links ? 'registration')
                        AND (i.receipt_links ? 'readiness')
                        AND jsonb_typeof(i.receipt_links -> 'placement') = 'object'
                        AND jsonb_typeof(i.receipt_links -> 'registration') = 'object'
                        AND jsonb_typeof(i.receipt_links -> 'readiness') = 'object'
                        AND jsonb_typeof(i.receipt_links -> 'readiness' -> 'placement') = 'object'
                        AND (i.receipt_links -> 'registration' ->> 'runtimeInstanceId') = i.runtime_instance_id::text
                        AND EXISTS (
                            SELECT 1 FROM {{o}}.accepted_runs r
                            WHERE r.tenant_id = i.tenant_id AND r.project_id = i.project_id
                              AND r.run_id = i.run_id
                              AND r.execution_state NOT IN ('completed', 'failed', 'indeterminate', 'cancelled')
                              AND r.completed_at IS NULL
                              AND r.execution_fence = i.execution_fence
                              AND r.accepted_selection_hash = i.accepted_selection_hash
                        )
                        AND EXISTS (
                            SELECT 1 FROM {{o}}.coordination_sessions s
                            WHERE s.project_id = i.project_id AND s.run_id = i.run_id
                              AND s.session_id = i.root_session_id
                              AND s.lifecycle_state = 'active'
                              AND s.execution_fence = i.execution_fence
                        )
                        AND EXISTS (
                            SELECT 1 FROM {{e}}.owners ow
                            JOIN {{e}}.sandbox_leases l
                              ON l.tenant_id = ow.tenant_id AND l.project_id = ow.project_id
                             AND l.run_id = ow.run_id AND l.environment_id = ow.environment_id
                            JOIN {{o}}.runtime_registration_heads h
                              ON h.runtime_instance_id = i.runtime_instance_id
                            JOIN {{o}}.runtime_registration_revisions v
                              ON v.runtime_instance_id = h.runtime_instance_id
                             AND v.revision = h.current_revision
                            WHERE ow.tenant_id = i.tenant_id AND ow.project_id = i.project_id
                              AND ow.run_id = i.run_id AND ow.environment_id = i.environment_id
                              AND ow.state = 'Active'
                              AND ow.lifecycle_generation = l.lifecycle_generation
                              AND l.is_current = TRUE
                              AND l.lease_state = 'Active'
                              AND l.operation_id::text = (i.receipt_links -> 'placement' ->> 'sandboxOperationId')
                              AND (i.receipt_links -> 'placement' ->> 'environmentId') = i.environment_id
                              AND (i.receipt_links -> 'placement' ->> 'sandboxIdempotencyKey') = l.provision_idempotency_key
                              AND (i.receipt_links -> 'placement' ->> 'lifecycleGeneration') ~ '^[1-9][0-9]*$'
                              AND (i.receipt_links -> 'placement' ->> 'lifecycleGeneration')::bigint = l.lifecycle_generation
                              AND (i.receipt_links -> 'placement' ->> 'leaseRevision') ~ '^[1-9][0-9]*$'
                              AND (i.receipt_links -> 'placement' ->> 'leaseRevision')::bigint = l.lease_revision
                              AND (i.receipt_links -> 'placement' ->> 'currentFencingGeneration') ~ '^[1-9][0-9]*$'
                              AND (i.receipt_links -> 'placement' ->> 'currentFencingGeneration')::bigint = l.current_fencing_generation
                              AND (i.receipt_links -> 'placement' ->> 'providerFencingGeneration') ~ '^[1-9][0-9]*$'
                              AND (i.receipt_links -> 'placement' ->> 'providerFencingGeneration')::bigint = l.provider_fencing_generation
                              AND (i.receipt_links -> 'readiness' -> 'placement' ->> 'environmentId') = i.environment_id
                              AND (i.receipt_links -> 'readiness' -> 'placement' ->> 'lifecycleGeneration') ~ '^[1-9][0-9]*$'
                              AND (i.receipt_links -> 'readiness' -> 'placement' ->> 'lifecycleGeneration')::bigint = l.lifecycle_generation
                              AND (i.receipt_links -> 'readiness' -> 'placement' ->> 'leaseRevision') ~ '^[1-9][0-9]*$'
                              AND (i.receipt_links -> 'readiness' -> 'placement' ->> 'leaseRevision')::bigint = l.lease_revision
                              AND (i.receipt_links -> 'readiness' -> 'placement' ->> 'currentFencingGeneration') ~ '^[1-9][0-9]*$'
                              AND (i.receipt_links -> 'readiness' -> 'placement' ->> 'currentFencingGeneration')::bigint = l.current_fencing_generation
                              AND (i.receipt_links -> 'readiness' -> 'placement' ->> 'providerFencingGeneration') ~ '^[1-9][0-9]*$'
                              AND (i.receipt_links -> 'readiness' -> 'placement' ->> 'providerFencingGeneration')::bigint = l.provider_fencing_generation
                              AND v.state = 0
                              AND v.binding_json ~ '^\s*\{'
                              AND (v.binding_json::jsonb ->> 'TenantId') = i.tenant_id
                              AND (v.binding_json::jsonb ->> 'ProjectId') = i.project_id
                              AND (v.binding_json::jsonb ->> 'RunId') = i.run_id
                              AND (v.binding_json::jsonb ->> 'SessionId') = i.root_session_id
                              AND (v.binding_json::jsonb ->> 'EnvironmentId') = i.environment_id
                              AND (v.binding_json::jsonb ->> 'AcceptedSelectionHash') = i.accepted_selection_hash
                              AND (v.binding_json::jsonb ->> 'ExecutionFence') ~ '^[1-9][0-9]*$'
                              AND (v.binding_json::jsonb ->> 'ExecutionFence')::bigint = i.execution_fence
                              AND (v.binding_json::jsonb ->> 'EnvironmentLifecycleGeneration') ~ '^[1-9][0-9]*$'
                              AND (v.binding_json::jsonb ->> 'EnvironmentLifecycleGeneration')::bigint = l.lifecycle_generation
                              AND (v.binding_json::jsonb ->> 'EnvironmentLeaseRevision') ~ '^[1-9][0-9]*$'
                              AND (v.binding_json::jsonb ->> 'EnvironmentLeaseRevision')::bigint = l.lease_revision
                              AND (v.binding_json::jsonb ->> 'EnvironmentCurrentFencingGeneration') ~ '^[1-9][0-9]*$'
                              AND (v.binding_json::jsonb ->> 'EnvironmentCurrentFencingGeneration')::bigint = l.current_fencing_generation
                              AND (v.binding_json::jsonb ->> 'EnvironmentProviderFencingGeneration') ~ '^[1-9][0-9]*$'
                              AND (v.binding_json::jsonb ->> 'EnvironmentProviderFencingGeneration')::bigint = l.provider_fencing_generation
                        )
                        AND NOT EXISTS (
                            SELECT 1 FROM {{e}}.sandbox_provider_attempts pa
                            WHERE pa.tenant_id = i.tenant_id AND pa.project_id = i.project_id
                              AND pa.run_id = i.run_id AND pa.environment_id = i.environment_id
                              AND pa.attempt_state IN ('InProgress', 'ResultRecorded', 'Unknown', 'LegacyUnknown')
                        )
                        AND NOT EXISTS (
                            SELECT 1 FROM {{e}}.sandbox_late_resource_cleanups lrc
                            WHERE lrc.tenant_id = i.tenant_id AND lrc.project_id = i.project_id
                              AND lrc.run_id = i.run_id AND lrc.environment_id = i.environment_id
                              AND lrc.release_receipt_json IS NULL
                        )
                        AND NOT EXISTS (
                            SELECT 1 FROM {{o}}.runtime_replacement_operations ro
                            WHERE ro.tenant_id = i.tenant_id AND ro.project_id = i.project_id
                              AND ro.run_id = i.run_id AND ro.root_session_id = i.root_session_id
                              AND ro.state IN ('pending', 'cleanup_pending')
                        )
                    ) AS is_healthy_ready
                FROM {{o}}.runtime_run_start_intents i
            )
            SELECT
                (SELECT COUNT(*)::bigint FROM intent_status
                 WHERE NOT is_child AND NOT is_settled_history AND NOT is_healthy_ready),
                (SELECT COUNT(*)::bigint FROM intent_status
                 WHERE is_child AND NOT is_settled_history AND NOT is_healthy_ready),
                (SELECT COUNT(*)::bigint FROM {{e}}.sandbox_provider_attempts pa
                 JOIN startup_leases l
                   ON l.tenant_id = pa.tenant_id AND l.project_id = pa.project_id
                  AND l.run_id = pa.run_id AND l.environment_id = pa.environment_id
                  AND l.resource_generation = pa.resource_generation
                 WHERE pa.attempt_state IN ('InProgress', 'ResultRecorded', 'Unknown', 'LegacyUnknown')),
                (SELECT COUNT(*)::bigint FROM {{e}}.sandbox_late_resource_cleanups lrc
                 JOIN startup_leases l
                   ON l.tenant_id = lrc.tenant_id AND l.project_id = lrc.project_id
                  AND l.run_id = lrc.run_id AND l.environment_id = lrc.environment_id
                  AND l.resource_generation = lrc.resource_generation
                 WHERE lrc.release_receipt_json IS NULL),
                (SELECT COUNT(*)::bigint FROM startup_leases l
                 WHERE l.is_current = TRUE
                   AND (
                       l.lease_state IN ('Provisioning', 'Releasing', 'ReconciliationRequired')
                       OR (
                           l.lease_state = 'Active'
                           AND NOT EXISTS (
                               SELECT 1 FROM intent_status hl
                               WHERE hl.is_healthy_ready
                                 AND hl.tenant_id = l.tenant_id AND hl.project_id = l.project_id
                                 AND hl.run_id = l.run_id AND hl.environment_id = l.environment_id
                                 AND hl.operation_id_text = l.operation_id::text
                           )
                       )
                   )),
                (SELECT COUNT(*)::bigint FROM intent_status WHERE is_healthy_ready),
                (SELECT COUNT(*)::bigint FROM intent_status WHERE is_settled_history)
            """, connection, transaction);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            throw new InvalidOperationException("Startup cutover census returned no result.");

        return new StartupCutoverCensus(
            orchestratorSchema,
            environmentSchema,
            reader.GetInt64(0),
            reader.GetInt64(1),
            reader.GetInt64(2),
            reader.GetInt64(3),
            reader.GetInt64(4),
            reader.GetInt64(5),
            reader.GetInt64(6));
    }

    private static async Task RequireTableAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        string schema,
        string table,
        CancellationToken cancellationToken)
    {
        await using var check = new NpgsqlCommand(
            "SELECT to_regclass(@relation) IS NOT NULL", connection, transaction);
        check.Parameters.AddWithValue("relation", $"{Quote(schema)}.{Quote(table)}");
        var exists = (bool)(await check.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
        if (!exists)
            throw new InvalidOperationException(
                $"Required startup cutover table '{schema}.{table}' is missing.");
    }

    private static void ValidateSchema(string schema, string paramName)
    {
        if (string.IsNullOrWhiteSpace(schema) || !SchemaPattern.IsMatch(schema))
            throw new ArgumentException("The PostgreSQL schema name is invalid.", paramName);
    }

    private static string Quote(string identifier) => $"\"{identifier}\"";
}
