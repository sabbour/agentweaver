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
    internal Guid? DiagnosticRootIntentId { get; init; }
    internal string? DiagnosticIntentState { get; init; }
    internal string? DiagnosticIntentStep { get; init; }
    public StartupCutoverDiagnostic? Diagnostic { get; init; }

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

    public string? FormatDiagnosticMarker() => Diagnostic?.FormatMarker();
}

internal sealed record StartupCutoverDiagnostic(
    string IntentState,
    string IntentStep,
    string RunCancellation,
    string Work,
    string Environment)
{
    public string FormatMarker() =>
        "STARTUP_CUTOVER_BLOCKER_DIAGNOSTIC version=1 unresolvedRoots=1 " +
        $"intentState={IntentState} intentStep={IntentStep} " +
        $"runCancellation={RunCancellation} work={Work} environment={Environment}";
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

    private static readonly HashSet<string> DiagnosticIntentStates =
        ["pending", "ready", "blocked", "cleanup_pending", "cleanup_complete"];

    private static readonly HashSet<string> DiagnosticIntentSteps =
    [
        "accepted",
        "placement",
        "registration",
        "bootstrap",
        "activation",
        "readiness",
        "ready",
        "retirement",
        "cleanup",
        "replacement-retirement",
        "replacement-placement",
        "replacement-registration",
        "replacement-bootstrap",
        "replacement-activation",
        "replacement-readiness",
        "child-recovery-unavailable",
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

        var optionalTables = await ReadOptionalTableSupportAsync(
            connection, transaction, orchestratorSchema, environmentSchema, cancellationToken).ConfigureAwait(false);
        var retainedWorkspaceSettled = optionalTables.WorkspaceCleanup
            ? $$"""
                NOT EXISTS (
                    SELECT 1 FROM {{e}}.workspace_volume_cleanup w
                    WHERE w.tenant_id = i.tenant_id AND w.project_id = i.project_id
                      AND w.run_id = i.run_id AND w.environment_id = i.environment_id
                      AND w.state <> 'Completed'
                )
                """
            : "FALSE";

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
            active_runtime_binding_input AS (
                SELECT
                    v.runtime_instance_id,
                    CASE
                        WHEN pg_input_is_valid(v.binding_json, 'jsonb')
                           THEN v.binding_json::jsonb
                    END AS parsed_binding
                FROM {{o}}.runtime_registration_heads h
                JOIN {{o}}.runtime_registration_revisions v
                  ON v.runtime_instance_id = h.runtime_instance_id
                 AND v.revision = h.current_revision
                WHERE v.state = 0
            ),
            active_runtime_bindings AS (
                SELECT
                    runtime_instance_id,
                    CASE
                        WHEN jsonb_typeof(parsed_binding) = 'object'
                             AND jsonb_typeof(parsed_binding -> 'TenantId') = 'string'
                             AND jsonb_typeof(parsed_binding -> 'ProjectId') = 'string'
                             AND jsonb_typeof(parsed_binding -> 'RunId') = 'string'
                             AND jsonb_typeof(parsed_binding -> 'SessionId') = 'string'
                             AND jsonb_typeof(parsed_binding -> 'EnvironmentId') = 'string'
                             AND jsonb_typeof(parsed_binding -> 'AcceptedSelectionHash') = 'string'
                             AND jsonb_typeof(parsed_binding -> 'ExecutionFence') = 'number'
                            THEN parsed_binding
                    END AS binding_json
                FROM active_runtime_binding_input
            ),
            retained_cancelled_matches AS (
                SELECT
                    i.tenant_id,
                    i.project_id,
                    i.run_id,
                    i.environment_id,
                    i.intent_id,
                    l.operation_id
                FROM {{o}}.runtime_run_start_intents i
                JOIN {{o}}.accepted_runs r
                  ON r.tenant_id = i.tenant_id AND r.project_id = i.project_id AND r.run_id = i.run_id
                JOIN {{o}}.coordination_sessions s
                  ON s.project_id = i.project_id AND s.run_id = i.run_id
                 AND s.session_id = i.root_session_id
                JOIN {{e}}.sandbox_leases l
                  ON l.tenant_id = i.tenant_id AND l.project_id = i.project_id
                 AND l.run_id = i.run_id AND l.environment_id = i.environment_id
                JOIN {{e}}.owners ow
                  ON ow.tenant_id = l.tenant_id AND ow.project_id = l.project_id
                 AND ow.run_id = l.run_id AND ow.environment_id = l.environment_id
                WHERE NOT (i.receipt_links ? 'childStart')
                  AND i.state = 'cleanup_pending'
                  AND i.cleanup_obligation = TRUE
                  AND r.execution_state = 'cancelled'
                  AND r.completed_at IS NOT NULL
                  AND r.execution_fence > i.execution_fence
                  AND r.accepted_selection_hash ~ '^[0123456789ABCDEFabcdef]{64}$'
                  AND i.accepted_selection_hash ~ '^[0123456789ABCDEFabcdef]{64}$'
                  AND lower(r.accepted_selection_hash) = lower(i.accepted_selection_hash)
                  AND s.node_kind = 'coordinator'
                  AND s.lifecycle_state IN ('cancelled', 'archived')
                  AND s.execution_fence = r.execution_fence
                  AND l.is_current = TRUE
                  AND l.lease_state = 'Active'
                  AND (i.receipt_links -> 'placement' -> 'sandboxOperationId')
                      = to_jsonb(l.operation_id::text)
                  AND jsonb_typeof(i.receipt_links -> 'placement' -> 'environmentId') = 'string'
                  AND NULLIF(btrim(i.receipt_links -> 'placement' ->> 'environmentId'), '')
                      IS NOT NULL
                  AND (i.receipt_links -> 'placement' -> 'environmentId') = to_jsonb(i.environment_id)
                  AND jsonb_typeof(i.receipt_links -> 'placement' -> 'sandboxIdempotencyKey') = 'string'
                  AND NULLIF(btrim(i.receipt_links -> 'placement' ->> 'sandboxIdempotencyKey'), '')
                      IS NOT NULL
                  AND (i.receipt_links -> 'placement' -> 'sandboxIdempotencyKey')
                      = to_jsonb(l.provision_idempotency_key)
                  AND (i.receipt_links -> 'placement' -> 'lifecycleGeneration')
                      = to_jsonb(l.lifecycle_generation)
                  AND (i.receipt_links -> 'placement' -> 'leaseRevision')
                      = to_jsonb(l.lease_revision)
                  AND (i.receipt_links -> 'placement' -> 'currentFencingGeneration')
                      = to_jsonb(l.current_fencing_generation)
                  AND (i.receipt_links -> 'placement' -> 'providerFencingGeneration')
                      = to_jsonb(l.provider_fencing_generation)
                  AND ow.state = 'Active'
                  AND ow.lifecycle_generation = l.lifecycle_generation
                  AND jsonb_typeof(i.receipt_links -> 'placement' -> 'sandboxResource') = 'object'
                  AND (i.receipt_links -> 'placement' -> 'sandboxResource' -> 'seam') = '2'::jsonb
                  AND jsonb_typeof(i.receipt_links -> 'placement' -> 'sandboxResource' -> 'resourceId')
                      = 'string'
                  AND NULLIF(
                          btrim(i.receipt_links -> 'placement' -> 'sandboxResource' ->> 'resourceId'),
                          '') IS NOT NULL
                  AND (i.receipt_links -> 'placement' -> 'sandboxResource' -> 'resourceId')
                      = (l.resource_json -> 'resource' -> 'resourceId')
                  AND jsonb_typeof(i.receipt_links -> 'placement' -> 'sandboxResource' -> 'providerId')
                      = 'string'
                  AND NULLIF(
                          btrim(i.receipt_links -> 'placement' -> 'sandboxResource' ->> 'providerId'),
                          '') IS NOT NULL
                  AND (i.receipt_links -> 'placement' -> 'sandboxResource' -> 'providerId')
                      = (l.resource_json -> 'resource' -> 'providerId')
                  AND (i.receipt_links -> 'placement' -> 'sandboxResource' -> 'generation')
                      = to_jsonb(l.resource_generation)
                  AND (l.resource_json -> 'resource' -> 'generation')
                      = to_jsonb(l.resource_generation)
                  AND jsonb_typeof(l.resource_json -> 'resource' -> 'seam') = 'string'
                  AND (l.resource_json -> 'resource' ->> 'seam') = 'sandbox'
                  AND jsonb_typeof(l.resource_json -> 'resource' -> 'resourceId') = 'string'
                  AND NULLIF(btrim(l.resource_json -> 'resource' ->> 'resourceId'), '') IS NOT NULL
                  AND jsonb_typeof(l.resource_json -> 'resource' -> 'providerId') = 'string'
                  AND (l.resource_json -> 'resource' -> 'providerId') = to_jsonb(l.provider_id)
                  AND jsonb_typeof(l.resource_json -> 'providerBinding') = 'object'
                  AND (l.resource_json -> 'providerBinding' -> 'providerId') = to_jsonb(l.provider_id)
                  AND jsonb_typeof(l.resource_json -> 'providerBinding' -> 'adapterVersion') = 'string'
                  AND (l.resource_json -> 'providerBinding' -> 'adapterVersion')
                      = to_jsonb(l.adapter_version)
                  AND (l.resource_json -> 'providerBinding' -> 'optionsSchemaVersion')
                      = to_jsonb(l.options_schema_version)
                  AND jsonb_typeof(l.resource_json -> 'providerBinding' -> 'optionsRevision') = 'string'
                  AND (l.resource_json -> 'providerBinding' -> 'optionsRevision')
                      = to_jsonb(l.options_revision)
                  AND (l.resource_json -> 'providerBinding' -> 'optionsSnapshot') = l.options_snapshot_json
                  AND jsonb_typeof(l.options_snapshot_json -> 'startupBudgets') = 'object'
                  AND jsonb_typeof(l.options_snapshot_json -> 'startupBudgets' -> 'scheduledSeconds')
                      = 'number'
                  AND (l.options_snapshot_json -> 'startupBudgets' ->> 'scheduledSeconds')
                      ~ '^[1-9][0-9]*$'
                  AND (l.options_snapshot_json -> 'startupBudgets' -> 'scheduledSeconds')
                      <= '2147483647'::jsonb
                  AND jsonb_typeof(l.options_snapshot_json -> 'startupBudgets' -> 'imageReadySeconds')
                      = 'number'
                  AND (l.options_snapshot_json -> 'startupBudgets' ->> 'imageReadySeconds')
                      ~ '^[1-9][0-9]*$'
                  AND (l.options_snapshot_json -> 'startupBudgets' -> 'imageReadySeconds')
                      <= '2147483647'::jsonb
                  AND jsonb_typeof(l.options_snapshot_json -> 'startupBudgets' -> 'startedSeconds')
                      = 'number'
                  AND (l.options_snapshot_json -> 'startupBudgets' ->> 'startedSeconds')
                      ~ '^[1-9][0-9]*$'
                  AND (l.options_snapshot_json -> 'startupBudgets' -> 'startedSeconds')
                      <= '2147483647'::jsonb
                  AND jsonb_typeof(l.options_snapshot_json -> 'startupBudgets' -> 'configuredSeconds')
                      = 'number'
                  AND (l.options_snapshot_json -> 'startupBudgets' ->> 'configuredSeconds')
                      ~ '^[1-9][0-9]*$'
                  AND (l.options_snapshot_json -> 'startupBudgets' -> 'configuredSeconds')
                      <= '2147483647'::jsonb
                  AND jsonb_typeof(l.options_snapshot_json -> 'startupBudgets' -> 'readySeconds')
                      = 'number'
                  AND (l.options_snapshot_json -> 'startupBudgets' ->> 'readySeconds')
                      ~ '^[1-9][0-9]*$'
                  AND (l.options_snapshot_json -> 'startupBudgets' -> 'readySeconds')
                      <= '2147483647'::jsonb
                  AND jsonb_typeof(l.options_snapshot_json -> 'startupBudgets' -> 'totalSeconds')
                      = 'number'
                  AND (l.options_snapshot_json -> 'startupBudgets' ->> 'totalSeconds')
                      ~ '^[1-9][0-9]*$'
                  AND (l.options_snapshot_json -> 'startupBudgets' -> 'totalSeconds')
                      <= '2147483647'::jsonb
                  AND NOT EXISTS (
                      SELECT 1 FROM active_runtime_bindings active
                      WHERE active.binding_json IS NULL
                  )
                  AND NOT EXISTS (
                      SELECT 1 FROM active_runtime_bindings active
                      WHERE ((
                          active.binding_json -> 'TenantId' = to_jsonb(i.tenant_id)
                          AND active.binding_json -> 'ProjectId' = to_jsonb(i.project_id)
                          AND active.binding_json -> 'RunId' = to_jsonb(i.run_id)
                      ) OR active.runtime_instance_id = i.runtime_instance_id)
                      AND (
                          i.runtime_instance_id IS NULL
                          OR active.runtime_instance_id <> i.runtime_instance_id
                          OR active.binding_json -> 'TenantId'
                              IS DISTINCT FROM to_jsonb(i.tenant_id)
                          OR active.binding_json -> 'ProjectId'
                              IS DISTINCT FROM to_jsonb(i.project_id)
                          OR active.binding_json -> 'RunId'
                              IS DISTINCT FROM to_jsonb(i.run_id)
                          OR active.binding_json -> 'SessionId'
                              IS DISTINCT FROM to_jsonb(i.root_session_id)
                          OR active.binding_json -> 'EnvironmentId'
                              IS DISTINCT FROM to_jsonb(i.environment_id)
                          OR active.binding_json -> 'AcceptedSelectionHash'
                              IS DISTINCT FROM to_jsonb(i.accepted_selection_hash)
                          OR active.binding_json -> 'ExecutionFence'
                              IS DISTINCT FROM to_jsonb(i.execution_fence)
                          OR i.execution_fence >= r.execution_fence
                      )
                  )
                  AND (
                      SELECT COUNT(*)
                      FROM active_runtime_bindings active
                      WHERE (
                          active.binding_json -> 'TenantId' = to_jsonb(i.tenant_id)
                          AND active.binding_json -> 'ProjectId' = to_jsonb(i.project_id)
                          AND active.binding_json -> 'RunId' = to_jsonb(i.run_id)
                      )
                      OR active.runtime_instance_id = i.runtime_instance_id
                  ) <= 1
                  AND NOT EXISTS (
                      SELECT 1 FROM {{o}}.coordination_sessions child
                      JOIN {{o}}.runtime_run_start_intents ci
                        ON ci.project_id = child.project_id AND ci.run_id = child.run_id
                       AND ci.root_session_id = child.session_id AND ci.receipt_links ? 'childStart'
                      WHERE child.project_id = i.project_id AND child.run_id = i.run_id
                        AND child.root_session_id = i.root_session_id
                        AND child.node_kind = 'child_work'
                        AND NOT (ci.cleanup_obligation AND ci.state = 'cleanup_complete')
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
                  AND {{retainedWorkspaceSettled}}
            ),
            retained_cancelled AS (
                SELECT tenant_id, project_id, run_id, environment_id, intent_id,
                       MIN(operation_id::text)::uuid AS operation_id
                FROM retained_cancelled_matches
                GROUP BY tenant_id, project_id, run_id, environment_id, intent_id
                HAVING COUNT(*) = 1
            ),
            intent_status AS (
                SELECT
                    i.tenant_id,
                    i.project_id,
                    i.run_id,
                    i.environment_id,
                    i.intent_id,
                    i.state AS intent_state,
                    i.current_step AS intent_step,
                    (i.receipt_links -> 'placement' ->> 'sandboxOperationId') AS operation_id_text,
                    (i.receipt_links ? 'childStart') AS is_child,
                    EXISTS (
                        SELECT 1 FROM retained_cancelled rc
                        WHERE rc.intent_id = i.intent_id
                    ) AS is_retained_cancelled,
                    (
                        (
                            (
                                i.state = 'cleanup_complete'
                                AND i.cleanup_obligation = TRUE
                            )
                            OR EXISTS (
                                SELECT 1 FROM retained_cancelled rc
                                WHERE rc.intent_id = i.intent_id
                            )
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
                              AND NOT EXISTS (
                                  SELECT 1 FROM retained_cancelled rc
                                  WHERE rc.intent_id = i.intent_id
                                    AND rc.operation_id = l.operation_id
                              )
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
                              AND r.accepted_selection_hash ~ '^[0123456789ABCDEFabcdef]{64}$'
                              AND i.accepted_selection_hash ~ '^[0123456789ABCDEFabcdef]{64}$'
                              AND lower(r.accepted_selection_hash) = lower(i.accepted_selection_hash)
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
            ),
            unresolved_roots AS (
                SELECT *
                FROM intent_status
                WHERE NOT is_child AND NOT is_settled_history AND NOT is_healthy_ready
            )
            SELECT
                (SELECT COUNT(*)::bigint FROM unresolved_roots),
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
                               WHERE (hl.is_healthy_ready OR hl.is_retained_cancelled)
                                 AND hl.tenant_id = l.tenant_id AND hl.project_id = l.project_id
                                 AND hl.run_id = l.run_id AND hl.environment_id = l.environment_id
                                 AND hl.operation_id_text = l.operation_id::text
                           )
                       )
                   )),
                (SELECT COUNT(*)::bigint FROM intent_status WHERE is_healthy_ready),
                (SELECT COUNT(*)::bigint FROM intent_status WHERE is_settled_history),
                CASE WHEN (SELECT COUNT(*) FROM unresolved_roots) = 1
                    THEN (SELECT intent_id FROM unresolved_roots) END,
                CASE WHEN (SELECT COUNT(*) FROM unresolved_roots) = 1
                    THEN (SELECT intent_state FROM unresolved_roots) END,
                CASE WHEN (SELECT COUNT(*) FROM unresolved_roots) = 1
                    THEN (SELECT intent_step FROM unresolved_roots) END
            """, connection, transaction);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            throw new InvalidOperationException("Startup cutover census returned no result.");

        var census = new StartupCutoverCensus(
            orchestratorSchema,
            environmentSchema,
            reader.GetInt64(0),
            reader.GetInt64(1),
            reader.GetInt64(2),
            reader.GetInt64(3),
            reader.GetInt64(4),
            reader.GetInt64(5),
            reader.GetInt64(6))
        {
            DiagnosticRootIntentId = reader.IsDBNull(7) ? null : reader.GetGuid(7),
            DiagnosticIntentState = reader.IsDBNull(8) ? null : reader.GetString(8),
            DiagnosticIntentStep = reader.IsDBNull(9) ? null : reader.GetString(9),
        };
        await reader.DisposeAsync().ConfigureAwait(false);
        if (census.DiagnosticRootIntentId is not null)
            census = census with
            {
                Diagnostic = await ReadDiagnosticAsync(
                    connection,
                    transaction,
                    orchestratorSchema,
                    environmentSchema,
                    census.DiagnosticRootIntentId.Value,
                    census.DiagnosticIntentState,
                    census.DiagnosticIntentStep,
                    cancellationToken).ConfigureAwait(false),
            };
        return census;
    }

    private static async Task<StartupCutoverDiagnostic> ReadDiagnosticAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        string orchestratorSchema,
        string environmentSchema,
        Guid rootIntentId,
        string? intentState,
        string? intentStep,
        CancellationToken cancellationToken)
    {
        var allowedState = MapAllowed(intentState, DiagnosticIntentStates);
        var allowedStep = MapAllowed(intentStep, DiagnosticIntentSteps);
        var fallback = new StartupCutoverDiagnostic(
            allowedState, allowedStep, "unknown", "unknown", "unknown");

        try
        {
            await using (var savepoint = new NpgsqlCommand(
                "SAVEPOINT startup_cutover_blocker_diagnostic", connection, transaction))
                await savepoint.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            await using (var timeout = new NpgsqlCommand(
                "SET LOCAL statement_timeout = '2000ms'", connection, transaction))
                await timeout.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

            var optionalTables = await ReadOptionalTableSupportAsync(
                connection,
                transaction,
                orchestratorSchema,
                environmentSchema,
                cancellationToken).ConfigureAwait(false);
            var o = Quote(orchestratorSchema);
            var e = Quote(environmentSchema);
            var nativeSupported = optionalTables.Dispatches &&
                optionalTables.RootAdmissions && optionalTables.NativeReceipts;
            var nativeJobs = optionalTables.WorkflowJobs
                ? $$"""
                    OR EXISTS (
                        SELECT 1 FROM {{o}}.workflow_generation_jobs j
                        WHERE j.project_id = i.project_id AND j.run_id = i.run_id
                          AND j.execution_phase = 'send-admitted'
                          AND j.status IN ('running', 'cancelled', 'failed')
                    )
                    """
                : string.Empty;
            var jobsQuiesced = optionalTables.WorkflowJobs
                ? $$"""
                    AND NOT EXISTS (
                        SELECT 1 FROM {{o}}.workflow_generation_jobs j
                        WHERE j.project_id = a.project_id AND j.run_id = a.run_id
                          AND j.native_request_id = a.request_id AND j.execution_phase = 'quiesced'
                    )
                    """
                : string.Empty;
            var nativeEvidence = nativeSupported
                ? $$"""
                    EXISTS (
                        SELECT 1 FROM {{o}}.maf_execution_dispatches d
                        WHERE d.project_id = i.project_id AND d.run_id = i.run_id
                          AND d.dispatch_state IN ('sending', 'terminal_pending_accounting', 'indeterminate')
                    )
                    OR EXISTS (
                        SELECT 1 FROM {{o}}.maf_root_model_turn_admissions a
                        WHERE a.project_id = i.project_id AND a.run_id = i.run_id
                          AND NOT EXISTS (
                              SELECT 1 FROM {{o}}.maf_runtime_evidence_receipts e
                              WHERE e.project_id = a.project_id AND e.run_id = a.run_id
                                AND e.attempt_id = a.request_id
                                AND e.receipt_kind IN ('native-root-turn-completion', 'numeric-limit-native-no-send')
                          )
                          {{jobsQuiesced}}
                    )
                    {{nativeJobs}}
                    """
                : "NULL";
            var workspaceEvidence = optionalTables.WorkspaceCleanup
                ? $$"""
                    EXISTS (
                        SELECT 1 FROM {{e}}.workspace_volume_cleanup w
                        WHERE w.tenant_id = i.tenant_id AND w.project_id = i.project_id
                          AND w.run_id = i.run_id AND w.environment_id = i.environment_id
                          AND w.state <> 'Completed'
                    )
                    """
                : "NULL";

            await using var command = new NpgsqlCommand($$"""
                WITH root AS (
                    SELECT
                        i.*,
                        CASE
                            WHEN jsonb_typeof(i.receipt_links -> 'placement') = 'object'
                                 AND (i.receipt_links -> 'placement' ->> 'environmentId') = i.environment_id
                                 AND (i.receipt_links -> 'placement' ->> 'sandboxOperationId')
                                     ~ '^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$'
                                THEN (i.receipt_links -> 'placement' ->> 'sandboxOperationId')
                            ELSE NULL
                        END AS saved_sandbox_operation_id,
                        CASE
                            WHEN jsonb_typeof(i.receipt_links -> 'placement') = 'object'
                                 AND (i.receipt_links -> 'placement' ->> 'sandboxIdempotencyKey')
                                     ~ '^coordinator-start-[0-9a-f]{64}:sandbox:[0-9a-f]{32}$'
                                THEN (i.receipt_links -> 'placement' ->> 'sandboxIdempotencyKey')
                            ELSE NULL
                        END AS saved_sandbox_idempotency_key
                    FROM {{o}}.runtime_run_start_intents i
                    WHERE i.intent_id = @intentId
                ),
                exact_leases AS (
                    SELECT l.*
                    FROM {{e}}.sandbox_leases l
                    JOIN root i
                      ON i.tenant_id = l.tenant_id AND i.project_id = l.project_id
                     AND i.run_id = l.run_id AND i.environment_id = l.environment_id
                     AND i.saved_sandbox_operation_id = l.operation_id::text
                     AND (
                         i.saved_sandbox_idempotency_key IS NULL
                         OR i.saved_sandbox_idempotency_key = l.provision_idempotency_key
                     )
                ),
                exact_lease_counts AS (
                    SELECT i.intent_id, COUNT(el.operation_id) AS matching_count
                    FROM root i
                    LEFT JOIN exact_leases el ON TRUE
                    GROUP BY i.intent_id
                )
                SELECT
                    CASE
                        WHEN r.tenant_id IS DISTINCT FROM i.tenant_id
                             OR r.accepted_selection_hash IS NULL
                             OR i.accepted_selection_hash IS NULL
                             OR r.accepted_selection_hash !~ '^[0123456789ABCDEFabcdef]{64}$'
                             OR i.accepted_selection_hash !~ '^[0123456789ABCDEFabcdef]{64}$'
                             OR lower(r.accepted_selection_hash) IS DISTINCT FROM lower(i.accepted_selection_hash)
                            THEN 'unknown'
                        WHEN r.execution_state = 'cancelled' AND r.execution_fence > i.execution_fence
                            THEN 'cancelled_newer_fence'
                        WHEN r.execution_state = 'cancelled' AND r.execution_fence = i.execution_fence
                            THEN 'cancelled_same_fence'
                        WHEN r.execution_state IN ('completed', 'failed', 'indeterminate')
                             AND r.execution_fence > i.execution_fence
                            THEN 'terminal_newer_fence'
                        WHEN r.execution_state IN ('completed', 'failed', 'indeterminate')
                             AND r.execution_fence = i.execution_fence
                            THEN 'terminal_same_fence'
                        WHEN r.execution_state IN ('idle', 'active', 'blocked')
                             AND r.execution_fence > i.execution_fence
                            THEN 'nonterminal_newer_fence'
                        WHEN r.execution_state IN ('idle', 'active', 'blocked')
                             AND r.execution_fence = i.execution_fence
                            THEN 'nonterminal_same_fence'
                        ELSE 'unknown'
                    END,
                    {{nativeEvidence}},
                    (
                        EXISTS (
                            SELECT 1 FROM {{o}}.coordination_sessions s
                            JOIN {{o}}.runtime_run_start_intents ci
                              ON ci.project_id = s.project_id AND ci.run_id = s.run_id
                             AND ci.root_session_id = s.session_id AND ci.receipt_links ? 'childStart'
                            WHERE s.project_id = i.project_id AND s.run_id = i.run_id
                              AND s.root_session_id = i.root_session_id
                              AND s.node_kind = 'child_work'
                              AND NOT (ci.cleanup_obligation AND ci.state = 'cleanup_complete')
                        )
                        OR EXISTS (
                            SELECT 1 FROM {{o}}.runtime_registration_heads h
                            JOIN {{o}}.runtime_registration_revisions v
                              ON v.runtime_instance_id = h.runtime_instance_id
                             AND v.revision = h.current_revision
                            WHERE v.state = 0
                              AND (v.binding_json::jsonb ->> 'TenantId') = i.tenant_id
                              AND (v.binding_json::jsonb ->> 'ProjectId') = i.project_id
                              AND (v.binding_json::jsonb ->> 'RunId') = i.run_id
                              AND (v.binding_json::jsonb ->> 'SessionId') IS DISTINCT FROM i.root_session_id
                        )
                    ),
                    EXISTS (
                        SELECT 1 FROM {{o}}.runtime_registration_heads h
                        JOIN {{o}}.runtime_registration_revisions v
                          ON v.runtime_instance_id = h.runtime_instance_id
                         AND v.revision = h.current_revision
                        WHERE v.state = 0
                          AND (v.binding_json::jsonb ->> 'TenantId') = i.tenant_id
                          AND (v.binding_json::jsonb ->> 'ProjectId') = i.project_id
                          AND (v.binding_json::jsonb ->> 'RunId') = i.run_id
                          AND (v.binding_json::jsonb ->> 'SessionId') = i.root_session_id
                    ),
                    EXISTS (
                        SELECT 1 FROM {{o}}.runtime_replacement_operations ro
                        WHERE ro.tenant_id = i.tenant_id AND ro.project_id = i.project_id
                          AND ro.run_id = i.run_id AND ro.root_session_id = i.root_session_id
                          AND ro.state IN ('pending', 'cleanup_pending')
                    ),
                    CASE WHEN lc.matching_count <> 1 THEN NULL ELSE EXISTS (
                        SELECT 1 FROM exact_leases l
                        WHERE l.is_current = TRUE
                          AND (
                              l.lease_state IN ('Provisioning', 'Releasing', 'ReconciliationRequired')
                              OR l.lease_state = 'Active'
                          )
                    ) END,
                    CASE WHEN lc.matching_count <> 1 THEN NULL ELSE EXISTS (
                        SELECT 1 FROM {{e}}.sandbox_provider_attempts pa
                        JOIN exact_leases l
                          ON l.tenant_id = pa.tenant_id AND l.project_id = pa.project_id
                         AND l.run_id = pa.run_id AND l.environment_id = pa.environment_id
                         AND l.resource_generation = pa.resource_generation
                        WHERE pa.attempt_state IN ('InProgress', 'ResultRecorded', 'Unknown', 'LegacyUnknown')
                    ) END,
                    CASE WHEN lc.matching_count <> 1 THEN NULL ELSE EXISTS (
                        SELECT 1 FROM {{e}}.sandbox_late_resource_cleanups lrc
                        JOIN exact_leases l
                          ON l.tenant_id = lrc.tenant_id AND l.project_id = lrc.project_id
                         AND l.run_id = lrc.run_id AND l.environment_id = lrc.environment_id
                         AND l.resource_generation = lrc.resource_generation
                        WHERE lrc.release_receipt_json IS NULL
                    ) END,
                    CASE WHEN lc.matching_count <> 1 THEN NULL ELSE {{workspaceEvidence}} END
                FROM root i
                LEFT JOIN {{o}}.accepted_runs r
                  ON r.project_id = i.project_id AND r.run_id = i.run_id
                JOIN exact_lease_counts lc
                  ON lc.intent_id = i.intent_id
                """, connection, transaction);
            command.Parameters.AddWithValue("intentId", rootIntentId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                return fallback;

            var runCancellation = reader.IsDBNull(0) ? "unknown" : MapAllowed(
                reader.GetString(0),
                [
                    "cancelled_newer_fence",
                    "cancelled_same_fence",
                    "terminal_newer_fence",
                    "terminal_same_fence",
                    "nonterminal_newer_fence",
                    "nonterminal_same_fence",
                ]);
            var work = FormatEvidence(
                ["native", "child", "registration", "replacement"],
                Enumerable.Range(1, 4).Select(index =>
                    reader.IsDBNull(index) ? (bool?)null : reader.GetBoolean(index)).ToArray(),
                !(nativeSupported && optionalTables.WorkflowJobs));
            var environment = FormatEvidence(
                ["lease", "provider", "late", "workspace"],
                Enumerable.Range(5, 4).Select(index =>
                    reader.IsDBNull(index) ? (bool?)null : reader.GetBoolean(index)).ToArray());
            var diagnostic = new StartupCutoverDiagnostic(
                allowedState, allowedStep, runCancellation, work, environment);
            await reader.DisposeAsync().ConfigureAwait(false);
            await using (var release = new NpgsqlCommand(
                "RELEASE SAVEPOINT startup_cutover_blocker_diagnostic", connection, transaction))
                await release.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            return diagnostic;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            try
            {
                await using var rollback = new NpgsqlCommand(
                    "ROLLBACK TO SAVEPOINT startup_cutover_blocker_diagnostic",
                    connection, transaction);
                await rollback.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
                await using var release = new NpgsqlCommand(
                    "RELEASE SAVEPOINT startup_cutover_blocker_diagnostic",
                    connection, transaction);
                await release.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch
            {
                // The required census is already in memory. A failed optional read is never a gate.
            }
            return fallback;
        }
    }

    private static async Task<(
        bool Dispatches,
        bool RootAdmissions,
        bool NativeReceipts,
        bool WorkflowJobs,
        bool WorkspaceCleanup)> ReadOptionalTableSupportAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        string orchestratorSchema,
        string environmentSchema,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            SELECT
                to_regclass(@dispatches) IS NOT NULL,
                to_regclass(@admissions) IS NOT NULL,
                to_regclass(@receipts) IS NOT NULL,
                to_regclass(@jobs) IS NOT NULL,
                to_regclass(@workspace) IS NOT NULL
            """, connection, transaction);
        command.Parameters.AddWithValue("dispatches", $"{Quote(orchestratorSchema)}.maf_execution_dispatches");
        command.Parameters.AddWithValue("admissions", $"{Quote(orchestratorSchema)}.maf_root_model_turn_admissions");
        command.Parameters.AddWithValue("receipts", $"{Quote(orchestratorSchema)}.maf_runtime_evidence_receipts");
        command.Parameters.AddWithValue("jobs", $"{Quote(orchestratorSchema)}.workflow_generation_jobs");
        command.Parameters.AddWithValue("workspace", $"{Quote(environmentSchema)}.workspace_volume_cleanup");
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            throw new InvalidOperationException("Optional startup cutover table support returned no result.");
        return (
            reader.GetBoolean(0),
            reader.GetBoolean(1),
            reader.GetBoolean(2),
            reader.GetBoolean(3),
            reader.GetBoolean(4));
    }

    private static string MapAllowed(string? value, IReadOnlyCollection<string> allowed) =>
        value is not null && allowed.Contains(value) ? value : "unknown";

    private static string FormatEvidence(
        IReadOnlyList<string> categories,
        IReadOnlyList<bool?> evidence,
        bool additionalUnknown = false)
    {
        var present = categories
            .Where((_, index) => evidence[index] is true)
            .ToList();
        var hasUnknown = additionalUnknown || evidence.Any(value => value is null);
        if (hasUnknown) present.Add("unknown");
        return present.Count == 0 ? "none" : string.Join(',', present);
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
