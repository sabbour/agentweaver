using Agentweaver.Persistence.Postgres;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Agentweaver.Environment;

/// <summary>Runs explicit Environment database migrations and validates runtime schema authority.</summary>
public static class EnvironmentMigrator
{
    private const string LockName = "agentweaver.environment.migrate";
    private const int CurrentSchemaVersion = 22;
    private static readonly string[] SupportedMigrationIds =
    [
        "20261006150000_InitialEnvironmentLifecycle",
        "20261006160000_WorkspaceVolumeCleanup",
        "20261006170000_SandboxLeases",
        "20261010041000_SandboxBuildTestCommands",
        "20261010135714_AddRemoteMcpConnections",
        "20261010151941_ProviderLifecycleReports",
        "20261011133000_WorkspaceFlushEvidence",
        "20261011222000_RuntimeResumeBootstrap",
        "20261013190000_RuntimeBootstrapProfileReplacements",
        "20261014160000_SandboxProviderAttempts",
        "20261023074226_AddRemoteMcpConnectionAdapterPin",
        "20261027123000_EnvironmentP1CreationLinks",
        "20261117145425_PlatformEgressApplyReservations",
        "20261117221544_EnvironmentSandboxEgressAudit",
        "20261119034552_PlatformPolicyProofReceipts",
        "20261119050000_PlatformPolicyHoldReservationFence",
        "20261123100433_RemoteMcpCatalogScanEvidence",
        "20261125000200_AddPlatformEgressDestinationsAndHostRequests",
        "20261128203353_PlatformPolicyActiveClaimsAndFence",
        "20261201130000_PlatformPolicyEnrolledTargets",
        "20261201140000_GuardPlatformPolicyFreezeCommitTransition",
        "20261201195640_AddSandboxEgressIngestionCursor",
    ];

    /// <summary>Ordered versions assigned to the EF migration history for maintenance planning.</summary>
    public static IReadOnlyList<int> SupportedVersions { get; } =
        Array.AsReadOnly(Enumerable.Range(1, CurrentSchemaVersion).ToArray());

    /// <summary>Checks that EF's migration catalog matches the reviewed Environment version map.</summary>
    public static IReadOnlyList<int> ValidateMigrationCatalog(DbContextOptions<EnvironmentDbContext> options)
    {
        ArgumentNullException.ThrowIfNull(options);
        using var context = new EnvironmentDbContext(options);
        var migrations = context.Database.GetMigrations().ToArray();
        // EF uses timestamp IDs; maintenance uses their fixed source order as numeric versions.
        if (SupportedMigrationIds.Length != CurrentSchemaVersion ||
            !migrations.SequenceEqual(SupportedMigrationIds, StringComparer.Ordinal))
            throw new InvalidOperationException(
                "The Environment migration catalog differs from the reviewed schema version map.");
        return SupportedVersions;
    }

    /// <summary>Fails startup when the schema, required tables, migration history, or migration state is incomplete.</summary>
    public static async Task VerifyMigrationsAppliedAsync(
        NpgsqlDataSource dataSource,
        DbContextOptions<EnvironmentDbContext> options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(dataSource);
        ArgumentNullException.ThrowIfNull(options);
        ValidateMigrationCatalog(options);

        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var schemaCheck = new NpgsqlCommand(
            """
            SELECT pg_catalog.to_regnamespace('environment') IS NOT NULL
               AND pg_catalog.to_regclass('"environment"."__ef_migrations_history"') IS NOT NULL
               AND pg_catalog.to_regclass('"environment"."owners"') IS NOT NULL
               AND pg_catalog.to_regclass('"environment"."lifecycle_operations"') IS NOT NULL
               AND pg_catalog.to_regclass('"environment"."owner_effects"') IS NOT NULL
               AND pg_catalog.to_regclass('"environment"."sandbox_leases"') IS NOT NULL
               AND pg_catalog.to_regclass('"environment"."sandbox_provider_attempts"') IS NOT NULL
               AND pg_catalog.to_regclass('"environment"."sandbox_late_resource_cleanups"') IS NOT NULL
               AND pg_catalog.to_regclass('"environment"."remote_mcp_connections"') IS NOT NULL
               AND pg_catalog.to_regclass('"environment"."remote_mcp_connection_configurations"') IS NOT NULL
               AND pg_catalog.to_regclass('"environment"."remote_mcp_catalog_snapshots"') IS NOT NULL
               AND pg_catalog.to_regclass('"environment"."remote_mcp_connection_idempotency"') IS NOT NULL
               AND pg_catalog.to_regclass('"environment"."p1_creation_links"') IS NOT NULL
               AND pg_catalog.to_regclass('"environment"."platform_policy_apply_reservations"') IS NOT NULL
               AND pg_catalog.to_regclass('"environment"."platform_policy_proof_holds"') IS NOT NULL
               AND pg_catalog.to_regclass('"environment"."platform_policy_proof_receipts"') IS NOT NULL
               AND pg_catalog.to_regclass('"environment"."platform_policy_coordination"') IS NOT NULL
               AND pg_catalog.to_regclass('"environment"."platform_policy_freezes"') IS NOT NULL
               AND pg_catalog.to_regclass('"environment"."platform_policy_target_generations"') IS NOT NULL
               AND pg_catalog.to_regclass('"environment"."platform_policy_active_claims"') IS NOT NULL
               AND pg_catalog.to_regclass('"environment"."platform_policy_abort_handoffs"') IS NOT NULL
               AND pg_catalog.to_regclass('"environment"."platform_policy_enrolled_targets"') IS NOT NULL
               AND pg_catalog.to_regclass('"environment"."sandbox_owner_mappings"') IS NOT NULL
               AND pg_catalog.to_regclass('"environment"."sandbox_egress_flows_attributed"') IS NOT NULL
               AND pg_catalog.to_regclass('"environment"."sandbox_egress_flows_unattributed"') IS NOT NULL
               AND pg_catalog.to_regclass('"environment"."sandbox_egress_ingestion_cursors"') IS NOT NULL
               AND pg_catalog.to_regclass('"environment"."provider_host_request_receipts"') IS NOT NULL
            """,
            connection);
        if (await schemaCheck.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not true)
            throw new InvalidOperationException(
                "The Environment schema or migration history is missing. Run the explicit Environment migration command before starting the service.");

        var builder = new DbContextOptionsBuilder<EnvironmentDbContext>(options);
        builder.UseNpgsql(
            connection,
            npgsql => npgsql.MigrationsHistoryTable(
                "__ef_migrations_history",
                EnvironmentDbContext.Schema));
        await using var context = new EnvironmentDbContext(builder.Options);
        var pending = (await context.Database.GetPendingMigrationsAsync(cancellationToken).ConfigureAwait(false))
            .ToArray();
        if (pending.Length > 0)
            throw new InvalidOperationException(
                $"The Environment database has pending migrations ({string.Join(", ", pending)}). Run the explicit Environment migration command before starting the service.");

        await using var fenceCheck = new NpgsqlCommand(
            """
            WITH expected(table_name, trigger_name, function_name, pinned) AS (
                VALUES
                    ('platform_policy_apply_reservations', 'platform_policy_apply_reservations_active_hold_fence',
                     'enforce_platform_policy_reservation_hold_fence', true),
                    ('platform_policy_apply_reservations', 'platform_policy_apply_reservations_consistent_identity',
                     'enforce_platform_policy_apply_reservation_identity', false),
                    ('platform_policy_proof_holds', 'platform_policy_proof_holds_reservation_fence',
                     'enforce_platform_policy_hold_reservation_fence', true),
                    ('platform_policy_proof_receipts', 'platform_policy_proof_receipts_hold_identity',
                     'enforce_platform_policy_proof_receipt_hold', true)
            )
            SELECT
                (SELECT count(*) FROM expected e
                 JOIN pg_catalog.pg_namespace n ON n.nspname = 'environment'
                 JOIN pg_catalog.pg_class c ON c.relnamespace = n.oid AND c.relname = e.table_name
                 JOIN pg_catalog.pg_trigger t ON t.tgrelid = c.oid AND t.tgname = e.trigger_name
                 JOIN pg_catalog.pg_proc p ON p.oid = t.tgfoid AND p.pronamespace = n.oid
                 WHERE NOT t.tgisinternal AND t.tgtype = 7 AND t.tgenabled = 'O'
                   AND t.tgattr = ''::int2vector AND t.tgqual IS NULL AND t.tgnargs = 0
                   AND p.proname = e.function_name AND p.provolatile = 'v' AND NOT p.prosecdef
                   AND CASE WHEN e.pinned THEN p.proconfig = ARRAY['search_path=pg_catalog']::text[]
                            ELSE p.proconfig IS NULL END) = 4
                AND
                (SELECT count(*) FROM pg_catalog.pg_trigger t
                 JOIN pg_catalog.pg_class c ON c.oid = t.tgrelid
                 JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace
                 WHERE n.nspname = 'environment' AND c.relname IN
                    ('platform_policy_apply_reservations', 'platform_policy_proof_holds', 'platform_policy_proof_receipts')
                   AND NOT t.tgisinternal AND t.tgtype = 7) = 4
            """,
            connection);
        if (await fenceCheck.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not true)
            throw new InvalidOperationException(
                "The Environment policy fence triggers are incomplete or changed. Run the reviewed database maintenance checks.");
    }

    /// <summary>
    /// Confirms the runtime database principal has only the table operations required by the service,
    /// including append-only access for lifecycle history and catalog records.
    /// </summary>
    public static async Task VerifyRuntimeAuthorityAsync(
        NpgsqlDataSource dataSource,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(dataSource);
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(
            """
            SELECT has_schema_privilege(current_user, 'environment', 'USAGE')
               AND NOT has_schema_privilege(current_user, 'environment', 'CREATE')
               AND has_table_privilege(current_user, 'environment.owners', 'SELECT')
               AND has_table_privilege(current_user, 'environment.owners', 'INSERT')
               AND has_table_privilege(current_user, 'environment.owners', 'UPDATE')
               AND NOT has_table_privilege(current_user, 'environment.owners', 'DELETE')
               AND NOT has_table_privilege(current_user, 'environment.owners', 'TRUNCATE')
               AND has_table_privilege(current_user, 'environment.lifecycle_operations', 'SELECT')
               AND has_table_privilege(current_user, 'environment.lifecycle_operations', 'INSERT')
               AND NOT has_table_privilege(current_user, 'environment.lifecycle_operations', 'UPDATE')
               AND NOT has_table_privilege(current_user, 'environment.lifecycle_operations', 'DELETE')
               AND NOT has_table_privilege(current_user, 'environment.lifecycle_operations', 'TRUNCATE')
               AND has_table_privilege(current_user, 'environment.owner_effects', 'SELECT')
               AND has_table_privilege(current_user, 'environment.owner_effects', 'INSERT')
               AND has_table_privilege(current_user, 'environment.owner_effects', 'UPDATE')
               AND NOT has_table_privilege(current_user, 'environment.owner_effects', 'DELETE')
               AND NOT has_table_privilege(current_user, 'environment.owner_effects', 'TRUNCATE')
               AND has_table_privilege(current_user, 'environment.sandbox_leases', 'SELECT')
               AND has_table_privilege(current_user, 'environment.sandbox_leases', 'INSERT')
               AND has_table_privilege(current_user, 'environment.sandbox_leases', 'UPDATE')
               AND NOT has_table_privilege(current_user, 'environment.sandbox_leases', 'DELETE')
               AND NOT has_table_privilege(current_user, 'environment.sandbox_leases', 'TRUNCATE')
               AND has_table_privilege(current_user, 'environment.sandbox_provider_attempts', 'SELECT')
               AND has_table_privilege(current_user, 'environment.sandbox_provider_attempts', 'INSERT')
               AND has_table_privilege(current_user, 'environment.sandbox_provider_attempts', 'UPDATE')
               AND NOT has_table_privilege(current_user, 'environment.sandbox_provider_attempts', 'DELETE')
               AND NOT has_table_privilege(current_user, 'environment.sandbox_provider_attempts', 'TRUNCATE')
               AND has_table_privilege(current_user, 'environment.sandbox_late_resource_cleanups', 'SELECT')
               AND has_table_privilege(current_user, 'environment.sandbox_late_resource_cleanups', 'INSERT')
               AND has_table_privilege(current_user, 'environment.sandbox_late_resource_cleanups', 'UPDATE')
               AND NOT has_table_privilege(current_user, 'environment.sandbox_late_resource_cleanups', 'DELETE')
               AND NOT has_table_privilege(current_user, 'environment.sandbox_late_resource_cleanups', 'TRUNCATE')
               AND has_table_privilege(current_user, 'environment.remote_mcp_connections', 'SELECT')
               AND has_table_privilege(current_user, 'environment.remote_mcp_connections', 'INSERT')
               AND has_table_privilege(current_user, 'environment.remote_mcp_connections', 'UPDATE')
               AND NOT has_table_privilege(current_user, 'environment.remote_mcp_connections', 'DELETE')
               AND NOT has_table_privilege(current_user, 'environment.remote_mcp_connections', 'TRUNCATE')
               AND has_table_privilege(current_user, 'environment.remote_mcp_connection_configurations', 'SELECT')
               AND has_table_privilege(current_user, 'environment.remote_mcp_connection_configurations', 'INSERT')
               AND NOT has_table_privilege(current_user, 'environment.remote_mcp_connection_configurations', 'UPDATE')
               AND NOT has_table_privilege(current_user, 'environment.remote_mcp_connection_configurations', 'DELETE')
               AND NOT has_table_privilege(current_user, 'environment.remote_mcp_connection_configurations', 'TRUNCATE')
               AND has_table_privilege(current_user, 'environment.remote_mcp_catalog_snapshots', 'SELECT')
               AND has_table_privilege(current_user, 'environment.remote_mcp_catalog_snapshots', 'INSERT')
               AND NOT has_table_privilege(current_user, 'environment.remote_mcp_catalog_snapshots', 'UPDATE')
               AND NOT has_table_privilege(current_user, 'environment.remote_mcp_catalog_snapshots', 'DELETE')
               AND NOT has_table_privilege(current_user, 'environment.remote_mcp_catalog_snapshots', 'TRUNCATE')
               AND has_table_privilege(current_user, 'environment.remote_mcp_connection_idempotency', 'SELECT')
               AND has_table_privilege(current_user, 'environment.remote_mcp_connection_idempotency', 'INSERT')
               AND NOT has_table_privilege(current_user, 'environment.remote_mcp_connection_idempotency', 'UPDATE')
               AND NOT has_table_privilege(current_user, 'environment.remote_mcp_connection_idempotency', 'DELETE')
               AND NOT has_table_privilege(current_user, 'environment.remote_mcp_connection_idempotency', 'TRUNCATE')
               AND has_table_privilege(current_user, 'environment.p1_creation_links', 'SELECT')
               AND has_table_privilege(current_user, 'environment.p1_creation_links', 'INSERT')
               AND has_table_privilege(current_user, 'environment.p1_creation_links', 'UPDATE')
               AND NOT has_table_privilege(current_user, 'environment.p1_creation_links', 'DELETE')
               AND NOT has_table_privilege(current_user, 'environment.p1_creation_links', 'TRUNCATE')
               AND has_table_privilege(current_user, 'environment.platform_policy_apply_reservations', 'SELECT')
               AND has_table_privilege(current_user, 'environment.platform_policy_apply_reservations', 'INSERT')
               AND NOT has_table_privilege(current_user, 'environment.platform_policy_apply_reservations', 'UPDATE')
               AND NOT has_table_privilege(current_user, 'environment.platform_policy_apply_reservations', 'DELETE')
               AND NOT has_table_privilege(current_user, 'environment.platform_policy_apply_reservations', 'TRUNCATE')
               AND has_table_privilege(current_user, 'environment.platform_policy_proof_holds', 'SELECT')
               AND has_table_privilege(current_user, 'environment.platform_policy_proof_holds', 'INSERT')
               AND NOT has_table_privilege(current_user, 'environment.platform_policy_proof_holds', 'UPDATE')
               AND NOT has_table_privilege(current_user, 'environment.platform_policy_proof_holds', 'DELETE')
               AND NOT has_table_privilege(current_user, 'environment.platform_policy_proof_holds', 'TRUNCATE')
               AND has_table_privilege(current_user, 'environment.platform_policy_proof_receipts', 'SELECT')
               AND has_table_privilege(current_user, 'environment.platform_policy_proof_receipts', 'INSERT')
               AND NOT has_table_privilege(current_user, 'environment.platform_policy_proof_receipts', 'UPDATE')
               AND NOT has_table_privilege(current_user, 'environment.platform_policy_proof_receipts', 'DELETE')
               AND NOT has_table_privilege(current_user, 'environment.platform_policy_proof_receipts', 'TRUNCATE')
               AND has_table_privilege(current_user, 'environment.platform_policy_coordination', 'SELECT')
               AND NOT has_table_privilege(current_user, 'environment.platform_policy_coordination', 'INSERT')
               AND NOT has_table_privilege(current_user, 'environment.platform_policy_coordination', 'UPDATE')
               AND has_column_privilege(current_user, 'environment.platform_policy_coordination', 'epoch_high_water_mark', 'UPDATE')
               AND has_column_privilege(current_user, 'environment.platform_policy_coordination', 'coordination_generation', 'UPDATE')
               AND has_column_privilege(current_user, 'environment.platform_policy_coordination', 'updated_at', 'UPDATE')
               AND NOT has_column_privilege(current_user, 'environment.platform_policy_coordination', 'registry_revision', 'UPDATE')
               AND NOT has_column_privilege(current_user, 'environment.platform_policy_coordination', 'singleton_id', 'UPDATE')
               AND NOT has_table_privilege(current_user, 'environment.platform_policy_coordination', 'DELETE')
               AND NOT has_table_privilege(current_user, 'environment.platform_policy_coordination', 'TRUNCATE')
               AND has_table_privilege(current_user, 'environment.platform_policy_freezes', 'SELECT')
               AND has_table_privilege(current_user, 'environment.platform_policy_freezes', 'INSERT')
               AND has_table_privilege(current_user, 'environment.platform_policy_freezes', 'UPDATE')
               AND NOT has_table_privilege(current_user, 'environment.platform_policy_freezes', 'DELETE')
               AND NOT has_table_privilege(current_user, 'environment.platform_policy_freezes', 'TRUNCATE')
               AND has_table_privilege(current_user, 'environment.platform_policy_target_generations', 'SELECT')
               AND has_table_privilege(current_user, 'environment.platform_policy_target_generations', 'INSERT')
               AND has_table_privilege(current_user, 'environment.platform_policy_target_generations', 'UPDATE')
               AND NOT has_table_privilege(current_user, 'environment.platform_policy_target_generations', 'DELETE')
               AND NOT has_table_privilege(current_user, 'environment.platform_policy_target_generations', 'TRUNCATE')
               AND has_table_privilege(current_user, 'environment.platform_policy_active_claims', 'SELECT')
               AND has_table_privilege(current_user, 'environment.platform_policy_active_claims', 'INSERT')
               AND has_table_privilege(current_user, 'environment.platform_policy_active_claims', 'UPDATE')
               AND has_table_privilege(current_user, 'environment.platform_policy_active_claims', 'DELETE')
               AND NOT has_table_privilege(current_user, 'environment.platform_policy_active_claims', 'TRUNCATE')
               AND has_table_privilege(current_user, 'environment.platform_policy_abort_handoffs', 'SELECT')
               AND has_table_privilege(current_user, 'environment.platform_policy_abort_handoffs', 'INSERT')
               AND has_table_privilege(current_user, 'environment.platform_policy_abort_handoffs', 'UPDATE')
               AND NOT has_table_privilege(current_user, 'environment.platform_policy_abort_handoffs', 'DELETE')
               AND NOT has_table_privilege(current_user, 'environment.platform_policy_abort_handoffs', 'TRUNCATE')
               AND has_table_privilege(current_user, 'environment.sandbox_owner_mappings', 'SELECT')
               AND has_table_privilege(current_user, 'environment.sandbox_owner_mappings', 'INSERT')
               AND NOT has_table_privilege(current_user, 'environment.sandbox_owner_mappings', 'UPDATE')
               AND NOT has_table_privilege(current_user, 'environment.sandbox_owner_mappings', 'DELETE')
               AND NOT has_table_privilege(current_user, 'environment.sandbox_owner_mappings', 'TRUNCATE')
               AND has_table_privilege(current_user, 'environment.sandbox_egress_flows_attributed', 'SELECT')
               AND has_table_privilege(current_user, 'environment.sandbox_egress_flows_attributed', 'INSERT')
               AND NOT has_table_privilege(current_user, 'environment.sandbox_egress_flows_attributed', 'UPDATE')
               AND NOT has_table_privilege(current_user, 'environment.sandbox_egress_flows_attributed', 'DELETE')
               AND NOT has_table_privilege(current_user, 'environment.sandbox_egress_flows_attributed', 'TRUNCATE')
               AND has_table_privilege(current_user, 'environment.sandbox_egress_flows_unattributed', 'SELECT')
               AND has_table_privilege(current_user, 'environment.sandbox_egress_flows_unattributed', 'INSERT')
               AND NOT has_table_privilege(current_user, 'environment.sandbox_egress_flows_unattributed', 'UPDATE')
               AND NOT has_table_privilege(current_user, 'environment.sandbox_egress_flows_unattributed', 'DELETE')
               AND NOT has_table_privilege(current_user, 'environment.sandbox_egress_flows_unattributed', 'TRUNCATE')
               AND has_table_privilege(current_user, 'environment.sandbox_egress_ingestion_cursors', 'SELECT')
               AND has_table_privilege(current_user, 'environment.sandbox_egress_ingestion_cursors', 'INSERT')
               AND has_table_privilege(current_user, 'environment.sandbox_egress_ingestion_cursors', 'UPDATE')
               AND NOT has_table_privilege(current_user, 'environment.sandbox_egress_ingestion_cursors', 'DELETE')
               AND NOT has_table_privilege(current_user, 'environment.sandbox_egress_ingestion_cursors', 'TRUNCATE')
               AND has_table_privilege(current_user, 'environment.provider_host_request_receipts', 'SELECT')
               AND has_table_privilege(current_user, 'environment.provider_host_request_receipts', 'INSERT')
               AND NOT has_table_privilege(current_user, 'environment.provider_host_request_receipts', 'UPDATE')
               AND NOT has_table_privilege(current_user, 'environment.provider_host_request_receipts', 'DELETE')
               AND NOT has_table_privilege(current_user, 'environment.provider_host_request_receipts', 'TRUNCATE')
            """,
            connection);
        if (await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not true)
            throw new InvalidOperationException(
                "The Environment runtime principal must have required owner-scoped lifecycle, connection, and policy coordination DML, append-only history/catalog/idempotency/egress/ledger access, no schema CREATE, and no unexpected DELETE/TRUNCATE authority.");
    }

    /// <summary>
    /// Confirms the Platform Policy Worker database principal has only the policy coordination, freeze,
    /// reservation, hold, and receipt privileges required by its store calls, and is not the schema owner.
    /// </summary>
    public static async Task VerifyPlatformPolicyWorkerAuthorityAsync(
        NpgsqlDataSource dataSource,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(dataSource);
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(
            """
            SELECT has_schema_privilege(current_user, 'environment', 'USAGE')
               AND NOT has_schema_privilege(current_user, 'environment', 'CREATE')
               AND NOT EXISTS (
                   SELECT 1 FROM pg_catalog.pg_namespace n
                   WHERE n.nspname = 'environment' AND pg_catalog.pg_get_userbyid(n.nspowner) = current_user
               )
               AND NOT EXISTS (
                   SELECT 1 FROM pg_catalog.pg_roles r
                   WHERE r.rolname = current_user AND r.rolsuper
               )
               AND has_table_privilege(current_user, 'environment.__ef_migrations_history', 'SELECT')
               AND NOT has_table_privilege(current_user, 'environment.__ef_migrations_history', 'INSERT')
               AND NOT has_table_privilege(current_user, 'environment.__ef_migrations_history', 'UPDATE')
               AND NOT has_table_privilege(current_user, 'environment.__ef_migrations_history', 'DELETE')
               AND NOT has_table_privilege(current_user, 'environment.__ef_migrations_history', 'TRUNCATE')
               AND has_table_privilege(current_user, 'environment.platform_policy_enrolled_targets', 'SELECT')
               AND NOT has_table_privilege(current_user, 'environment.platform_policy_enrolled_targets', 'INSERT')
               AND NOT has_table_privilege(current_user, 'environment.platform_policy_enrolled_targets', 'UPDATE')
               AND NOT has_table_privilege(current_user, 'environment.platform_policy_enrolled_targets', 'DELETE')
               AND NOT has_table_privilege(current_user, 'environment.platform_policy_enrolled_targets', 'TRUNCATE')
               AND has_table_privilege(current_user, 'environment.platform_policy_coordination', 'SELECT')
               AND has_column_privilege(current_user, 'environment.platform_policy_coordination', 'epoch_high_water_mark', 'UPDATE')
               AND has_column_privilege(current_user, 'environment.platform_policy_coordination', 'coordination_generation', 'UPDATE')
               AND has_column_privilege(current_user, 'environment.platform_policy_coordination', 'updated_at', 'UPDATE')
               AND NOT has_column_privilege(current_user, 'environment.platform_policy_coordination', 'registry_revision', 'UPDATE')
               AND NOT has_table_privilege(current_user, 'environment.platform_policy_coordination', 'INSERT')
               AND NOT has_table_privilege(current_user, 'environment.platform_policy_coordination', 'DELETE')
               AND NOT has_table_privilege(current_user, 'environment.platform_policy_coordination', 'TRUNCATE')
               AND has_table_privilege(current_user, 'environment.platform_policy_freezes', 'SELECT')
               AND has_table_privilege(current_user, 'environment.platform_policy_freezes', 'INSERT')
               AND has_table_privilege(current_user, 'environment.platform_policy_freezes', 'UPDATE')
               AND NOT has_table_privilege(current_user, 'environment.platform_policy_freezes', 'DELETE')
               AND NOT has_table_privilege(current_user, 'environment.platform_policy_freezes', 'TRUNCATE')
               AND has_table_privilege(current_user, 'environment.platform_policy_target_generations', 'SELECT')
               AND has_table_privilege(current_user, 'environment.platform_policy_target_generations', 'INSERT')
               AND has_table_privilege(current_user, 'environment.platform_policy_target_generations', 'UPDATE')
               AND NOT has_table_privilege(current_user, 'environment.platform_policy_target_generations', 'DELETE')
               AND NOT has_table_privilege(current_user, 'environment.platform_policy_target_generations', 'TRUNCATE')
               AND has_table_privilege(current_user, 'environment.platform_policy_active_claims', 'SELECT')
               AND has_table_privilege(current_user, 'environment.platform_policy_active_claims', 'INSERT')
               AND has_table_privilege(current_user, 'environment.platform_policy_active_claims', 'UPDATE')
               AND has_table_privilege(current_user, 'environment.platform_policy_active_claims', 'DELETE')
               AND NOT has_table_privilege(current_user, 'environment.platform_policy_active_claims', 'TRUNCATE')
               AND has_table_privilege(current_user, 'environment.platform_policy_abort_handoffs', 'SELECT')
               AND has_table_privilege(current_user, 'environment.platform_policy_abort_handoffs', 'INSERT')
               AND has_table_privilege(current_user, 'environment.platform_policy_abort_handoffs', 'UPDATE')
               AND NOT has_table_privilege(current_user, 'environment.platform_policy_abort_handoffs', 'DELETE')
               AND NOT has_table_privilege(current_user, 'environment.platform_policy_abort_handoffs', 'TRUNCATE')
               AND has_table_privilege(current_user, 'environment.platform_policy_apply_reservations', 'SELECT')
               AND has_table_privilege(current_user, 'environment.platform_policy_apply_reservations', 'INSERT')
               AND NOT has_table_privilege(current_user, 'environment.platform_policy_apply_reservations', 'UPDATE')
               AND NOT has_table_privilege(current_user, 'environment.platform_policy_apply_reservations', 'DELETE')
               AND NOT has_table_privilege(current_user, 'environment.platform_policy_apply_reservations', 'TRUNCATE')
               AND has_table_privilege(current_user, 'environment.platform_policy_proof_holds', 'SELECT')
               AND has_table_privilege(current_user, 'environment.platform_policy_proof_holds', 'INSERT')
               AND NOT has_table_privilege(current_user, 'environment.platform_policy_proof_holds', 'UPDATE')
               AND NOT has_table_privilege(current_user, 'environment.platform_policy_proof_holds', 'DELETE')
               AND NOT has_table_privilege(current_user, 'environment.platform_policy_proof_holds', 'TRUNCATE')
               AND has_table_privilege(current_user, 'environment.platform_policy_proof_receipts', 'SELECT')
               AND has_table_privilege(current_user, 'environment.platform_policy_proof_receipts', 'INSERT')
               AND NOT has_table_privilege(current_user, 'environment.platform_policy_proof_receipts', 'UPDATE')
               AND NOT has_table_privilege(current_user, 'environment.platform_policy_proof_receipts', 'DELETE')
               AND NOT has_table_privilege(current_user, 'environment.platform_policy_proof_receipts', 'TRUNCATE')
               AND NOT has_table_privilege(current_user, 'environment.owners', 'SELECT, INSERT, UPDATE, DELETE, TRUNCATE')
               AND NOT has_table_privilege(current_user, 'environment.sandbox_leases', 'SELECT, INSERT, UPDATE, DELETE, TRUNCATE')
               AND NOT has_table_privilege(current_user, 'environment.remote_mcp_connections', 'SELECT, INSERT, UPDATE, DELETE, TRUNCATE')
               AND NOT has_table_privilege(current_user, 'environment.provider_host_request_receipts', 'SELECT, INSERT, UPDATE, DELETE, TRUNCATE')
               AND NOT has_table_privilege(current_user, 'environment.sandbox_egress_flows_attributed', 'SELECT, INSERT, UPDATE, DELETE, TRUNCATE')
            """,
            connection);
        if (await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not true)
            throw new InvalidOperationException(
                "The Platform Policy Worker principal must have only policy proof coordination and ledger DML, no schema CREATE or ownership, and no ordinary Environment table privileges.");
    }

    /// <summary>
    /// Confirms the Platform Policy Writer database principal has only SELECT on the policy tables
    /// required to verify pinned claims, reservations, enrolled targets, and abort handoffs, with no writes
    /// and no schema ownership.
    /// </summary>
    public static async Task VerifyPlatformPolicyWriterAuthorityAsync(
        NpgsqlDataSource dataSource,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(dataSource);
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(
            """
            SELECT has_schema_privilege(current_user, 'environment', 'USAGE')
               AND NOT has_schema_privilege(current_user, 'environment', 'CREATE')
               AND NOT EXISTS (
                   SELECT 1 FROM pg_catalog.pg_namespace n
                   WHERE n.nspname = 'environment' AND pg_catalog.pg_get_userbyid(n.nspowner) = current_user
               )
               AND NOT EXISTS (
                   SELECT 1 FROM pg_catalog.pg_roles r
                   WHERE r.rolname = current_user AND r.rolsuper
               )
               AND has_table_privilege(current_user, 'environment.__ef_migrations_history', 'SELECT')
               AND NOT has_table_privilege(current_user, 'environment.__ef_migrations_history', 'INSERT, UPDATE, DELETE, TRUNCATE')
               AND has_table_privilege(current_user, 'environment.platform_policy_enrolled_targets', 'SELECT')
               AND NOT has_table_privilege(current_user, 'environment.platform_policy_enrolled_targets', 'INSERT, UPDATE, DELETE, TRUNCATE')
               AND has_table_privilege(current_user, 'environment.platform_policy_freezes', 'SELECT')
               AND NOT has_table_privilege(current_user, 'environment.platform_policy_freezes', 'INSERT, UPDATE, DELETE, TRUNCATE')
               AND has_table_privilege(current_user, 'environment.platform_policy_active_claims', 'SELECT')
               AND NOT has_table_privilege(current_user, 'environment.platform_policy_active_claims', 'INSERT, UPDATE, DELETE, TRUNCATE')
               AND has_table_privilege(current_user, 'environment.platform_policy_abort_handoffs', 'SELECT')
               AND NOT has_table_privilege(current_user, 'environment.platform_policy_abort_handoffs', 'INSERT, UPDATE, DELETE, TRUNCATE')
               AND has_table_privilege(current_user, 'environment.platform_policy_apply_reservations', 'SELECT')
               AND NOT has_table_privilege(current_user, 'environment.platform_policy_apply_reservations', 'INSERT, UPDATE, DELETE, TRUNCATE')
               AND NOT has_table_privilege(current_user, 'environment.platform_policy_coordination', 'SELECT, INSERT, UPDATE, DELETE, TRUNCATE')
               AND NOT has_table_privilege(current_user, 'environment.platform_policy_target_generations', 'SELECT, INSERT, UPDATE, DELETE, TRUNCATE')
               AND NOT has_table_privilege(current_user, 'environment.platform_policy_proof_holds', 'SELECT, INSERT, UPDATE, DELETE, TRUNCATE')
               AND NOT has_table_privilege(current_user, 'environment.platform_policy_proof_receipts', 'SELECT, INSERT, UPDATE, DELETE, TRUNCATE')
               AND NOT has_table_privilege(current_user, 'environment.owners', 'SELECT, INSERT, UPDATE, DELETE, TRUNCATE')
               AND NOT has_table_privilege(current_user, 'environment.sandbox_leases', 'SELECT, INSERT, UPDATE, DELETE, TRUNCATE')
               AND NOT has_table_privilege(current_user, 'environment.remote_mcp_connections', 'SELECT, INSERT, UPDATE, DELETE, TRUNCATE')
               AND NOT has_table_privilege(current_user, 'environment.provider_host_request_receipts', 'SELECT, INSERT, UPDATE, DELETE, TRUNCATE')
            """,
            connection);
        if (await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not true)
            throw new InvalidOperationException(
                "The Platform Policy Writer principal must have only read-only SELECT on required policy verification tables, no writes, no schema CREATE or ownership, and no ordinary Environment table privileges.");
    }

    /// <summary>Applies pending migrations while holding a database advisory lock shared by migration instances.</summary>
    /// <remarks>The lock is released in a finally block, including when migration execution fails.</remarks>
    public static async Task MigrateAsync(
        NpgsqlDataSource dataSource,
        DbContextOptions<EnvironmentDbContext> options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(dataSource);
        ArgumentNullException.ThrowIfNull(options);
        ValidateMigrationCatalog(options);
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using (var advisoryLock = new NpgsqlCommand(
            "SELECT pg_advisory_lock(hashtext(@lock_name))",
            connection))
        {
            advisoryLock.Parameters.AddWithValue("lock_name", LockName);
            await advisoryLock.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        try
        {
            var builder = new DbContextOptionsBuilder<EnvironmentDbContext>(options);
            builder.UseNpgsql(
                connection,
                npgsql => npgsql.MigrationsHistoryTable(
                    "__ef_migrations_history",
                    EnvironmentDbContext.Schema));
            await using var context = new EnvironmentDbContext(builder.Options);
            await context.Database.MigrateAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            await using var release = new NpgsqlCommand(
                "SELECT pg_advisory_unlock(hashtext(@lock_name))",
                connection);
            release.Parameters.AddWithValue("lock_name", LockName);
            await release.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
        }
    }

    /// <summary>Reads and verifies the complete EF history after the explicit migration run.</summary>
    public static async Task<IReadOnlyList<int>> ReadAppliedVersionsAsync(
        DbContextOptions<EnvironmentDbContext> options,
        CancellationToken cancellationToken = default)
    {
        ValidateMigrationCatalog(options);
        await using var context = new EnvironmentDbContext(options);
        var applied = (await context.Database.GetAppliedMigrationsAsync(cancellationToken).ConfigureAwait(false))
            .ToArray();
        if (!applied.SequenceEqual(SupportedMigrationIds, StringComparer.Ordinal))
            throw new InvalidOperationException(
                "The Environment migration history does not match the exact reviewed migration catalog.");
        return SupportedVersions;
    }
}
