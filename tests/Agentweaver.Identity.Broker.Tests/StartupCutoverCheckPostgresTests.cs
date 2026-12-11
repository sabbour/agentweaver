extern alias OrchestratorHost;
extern alias EnvironmentService;

using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using NpgsqlTypes;
using OrchestratorHost::Agentweaver.Orchestrator;
using EnvironmentService::Agentweaver.Environment;
using Xunit;

namespace Agentweaver.Identity.Broker.Tests;

[Collection("IdentityBrokerPostgres")]
public sealed class StartupCutoverCheckPostgresTests(PostgresContainerFixture postgres)
{
    private const string OrchestratorSchema = "orchestrator";
    private const string EnvironmentSchema = "environment";
    private static readonly string UppercaseSelectionHash =
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData("startup-selection"u8));
    private static readonly string LowercaseSelectionHash =
        UppercaseSelectionHash.ToLowerInvariant();
    private static readonly string DifferentLowercaseSelectionHash =
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData("different-selection"u8))
            .ToLowerInvariant();
    private static readonly string UppercaseMalformedSelectionHash = "G" + new string('A', 63);
    private static readonly string LowercaseMalformedSelectionHash =
        UppercaseMalformedSelectionHash.ToLowerInvariant();

    [Fact]
    public async Task OneArchivedCancelledRootReportsFiniteAnonymousDiagnosticOnce()
    {
        var connectionString = await postgres.CreateDatabaseAsync();
        await using var dataSource = NpgsqlDataSource.Create(connectionString);
        await CoordinationOwnerMigrator.MigrateAsync(dataSource, OrchestratorSchema);
        await MigrateEnvironmentAsync(dataSource);

        var operationId = Guid.NewGuid();
        await SeedRunAndSessionAsync(
            dataSource, "tenant-private", "project-private", "run-private", "root-private", null,
            isChild: false, runState: "cancelled",
            completedAt: DateTimeOffset.UtcNow.AddSeconds(5),
            sessionState: "active", executionFence: 2,
            acceptedSelectionHash: UppercaseSelectionHash);
        await SeedEnvironmentLeaseAsync(
            dataSource, "tenant-private", "project-private", "run-private", "env-private",
            operationId, leaseState: "Active", resourceGeneration: 1);
        await SeedIntentAsync(
            dataSource, "tenant-private", "project-private", "run-private", "root-private",
            state: "pending", currentStep: "activation", cleanupObligation: false,
            environmentId: "env-private", runtimeInstanceId: null,
            receiptLinksJson: JsonSerializer.Serialize(new
            {
                placement = new { environmentId = "env-private", sandboxOperationId = operationId }
            }),
            acceptedSelectionHash: LowercaseSelectionHash);
        await using (var conn = await dataSource.OpenConnectionAsync())
        await using (var cmd = new NpgsqlCommand("""
            UPDATE orchestrator.coordination_sessions
            SET lifecycle_state = 'archived', archived_at = clock_timestamp()
            WHERE project_id = 'project-private' AND run_id = 'run-private'
              AND session_id = 'root-private';
            """, conn))
            await cmd.ExecuteNonQueryAsync();

        var census = await StartupCutoverCheck.RunAsync(
            dataSource, OrchestratorSchema, EnvironmentSchema);

        Assert.Equal(1, census.UnresolvedRootContinuations);
        Assert.Equal(1, census.UnresolvedNonReadyLeases);
        Assert.NotNull(census.Diagnostic);
        var marker = census.FormatDiagnosticMarker();
        Assert.NotNull(marker);
        Assert.True(marker!.Length <= 512);
        Assert.Equal(
            "STARTUP_CUTOVER_BLOCKER_DIAGNOSTIC version=1 unresolvedRoots=1 " +
            "intentState=pending intentStep=activation " +
            "runCancellation=cancelled_newer_fence work=none environment=lease",
            marker);
        Assert.DoesNotContain("tenant-private", marker);
        Assert.DoesNotContain("project-private", marker);
        Assert.DoesNotContain("run-private", marker);
        Assert.DoesNotContain("root-private", marker);
        Assert.DoesNotContain("env-private", marker);
        Assert.DoesNotContain(operationId.ToString(), marker, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ExactRetainedCancellationSettlesHistoryWithoutTouchingExpiredLeaseOrCleanup()
    {
        var connectionString = await postgres.CreateDatabaseAsync();
        await using var dataSource = NpgsqlDataSource.Create(connectionString);
        await CoordinationOwnerMigrator.MigrateAsync(dataSource, OrchestratorSchema);
        await MigrateEnvironmentAsync(dataSource);
        var retained = await SeedRetainedCancellationAsync(dataSource);
        var before = await ReadRetainedStateAsync(dataSource, retained.RunId);

        var census = await StartupCutoverCheck.RunAsync(dataSource, OrchestratorSchema, EnvironmentSchema);

        Assert.True(census.IsReady);
        Assert.Equal(0, census.UnresolvedRootContinuations);
        Assert.Equal(0, census.UnresolvedNonReadyLeases);
        Assert.Equal(1, census.SettledHistory);
        Assert.Equal(0, census.HealthyReadyPlacements);
        Assert.Equal(before, await ReadRetainedStateAsync(dataSource, retained.RunId));
    }

    [Fact]
    public async Task RetainedCancellationIgnoresNativeOutcomesButAllowsOnlyItsOldFenceBinding()
    {
        var connectionString = await postgres.CreateDatabaseAsync();
        await using var dataSource = NpgsqlDataSource.Create(connectionString);
        await CoordinationOwnerMigrator.MigrateAsync(dataSource, OrchestratorSchema);
        await MigrateEnvironmentAsync(dataSource);
        var retained = await SeedRetainedCancellationAsync(dataSource);
        var runtimeInstanceId = Guid.NewGuid();
        await SeedRuntimeRegistrationAsync(
            dataSource, runtimeInstanceId, state: 0,
            tenantId: retained.TenantId, projectId: retained.ProjectId, runId: retained.RunId,
            sessionId: retained.RootSessionId, environmentId: retained.EnvironmentId,
            acceptedSelectionHash: LowercaseSelectionHash, executionFence: 1,
            lifecycleGeneration: 1, leaseRevision: 3,
            currentFencingGeneration: 1, providerFencingGeneration: 1);
        await SetIntentRuntimeInstanceAsync(dataSource, retained.RunId, runtimeInstanceId);
        await SeedRetainedNativeEvidenceAsync(dataSource, retained, runtimeInstanceId);
        await AssertRetainedNativeJobIsCancelledAsync(dataSource, retained.RunId);
        var before = await ReadRetainedStateAsync(dataSource, retained.RunId);
        var seededBefore = await ReadRetainedNativeStateAsync(dataSource, retained.RunId);
        await using (var connection = await dataSource.OpenConnectionAsync())
            Assert.True(await OrchestratorHost::Agentweaver.Orchestrator.CoordinationRuntimeRunStartStore
                .HasUnresolvedNativeWorkAsync(
                    connection, null, OrchestratorSchema, retained.ProjectId, retained.RunId,
                    CancellationToken.None));

        var census = await StartupCutoverCheck.RunAsync(dataSource, OrchestratorSchema, EnvironmentSchema);

        Assert.True(census.IsReady);
        Assert.Equal(0, census.UnresolvedRootContinuations);
        Assert.Equal(0, census.UnresolvedNonReadyLeases);
        Assert.Equal(1, census.SettledHistory);
        Assert.Equal(0, census.HealthyReadyPlacements);
        Assert.Equal(before, await ReadRetainedStateAsync(dataSource, retained.RunId));
        Assert.Equal(seededBefore, await ReadRetainedNativeStateAsync(dataSource, retained.RunId));
        await using var after = await dataSource.OpenConnectionAsync();
        Assert.True(await OrchestratorHost::Agentweaver.Orchestrator.CoordinationRuntimeRunStartStore
            .HasUnresolvedNativeWorkAsync(
                after, null, OrchestratorSchema, retained.ProjectId, retained.RunId,
                CancellationToken.None));
    }

    [Theory]
    [InlineData("resource-id")]
    [InlineData("lease-revision")]
    [InlineData("resource-id-type")]
    [InlineData("options-schema-type")]
    [InlineData("lease-revision-nonnumeric")]
    public async Task RetainedCancellationMismatchBlocksWithoutSqlException(string mismatch)
    {
        var connectionString = await postgres.CreateDatabaseAsync();
        await using var dataSource = NpgsqlDataSource.Create(connectionString);
        await CoordinationOwnerMigrator.MigrateAsync(dataSource, OrchestratorSchema);
        await MigrateEnvironmentAsync(dataSource);
        await SeedRetainedCancellationAsync(
            dataSource,
            resourceId: mismatch == "resource-id"
                ? "resource-different"
                : mismatch == "resource-id-type"
                    ? "123"
                    : "resource-retained",
            leaseRevisionJson: mismatch == "lease-revision"
                ? JsonNode.Parse("9223372036854775808")!
                : mismatch == "lease-revision-nonnumeric"
                    ? "not-a-number"
                    : 3,
            placementResourceId: mismatch == "resource-id-type"
                ? 123
                : JsonNode.Parse("\"resource-retained\""),
            optionsSchemaVersionJson: mismatch == "options-schema-type" ? "2" : 2);

        var census = await StartupCutoverCheck.RunAsync(dataSource, OrchestratorSchema, EnvironmentSchema);

        Assert.False(census.IsReady);
        Assert.Equal(1, census.UnresolvedRootContinuations);
        Assert.Equal(1, census.UnresolvedNonReadyLeases);
        Assert.Equal(0, census.SettledHistory);
    }

    [Theory]
    [InlineData("nonterminal")]
    [InlineData("missing-budget")]
    [InlineData("provider-attempt")]
    [InlineData("late-cleanup")]
    [InlineData("replacement")]
    [InlineData("active-child-registration")]
    [InlineData("malformed-registration")]
    [InlineData("binding-fence-2")]
    [InlineData("binding-fence-3")]
    [InlineData("conflicting-binding")]
    [InlineData("double-binding")]
    [InlineData("missing-intent-runtime")]
    [InlineData("runtime-binding-other-owner")]
    [InlineData("unfinished-workspace")]
    public async Task RetainedCancellationUnresolvedEvidenceStillBlocks(string evidence)
    {
        var connectionString = await postgres.CreateDatabaseAsync();
        await using var dataSource = NpgsqlDataSource.Create(connectionString);
        await CoordinationOwnerMigrator.MigrateAsync(dataSource, OrchestratorSchema);
        await MigrateEnvironmentAsync(dataSource);
        var retained = await SeedRetainedCancellationAsync(
            dataSource, omitStartupBudget: evidence == "missing-budget", runState: evidence == "nonterminal" ? "active" : "cancelled");
        await AddRetainedBlockerAsync(dataSource, retained, evidence);

        var census = await StartupCutoverCheck.RunAsync(dataSource, OrchestratorSchema, EnvironmentSchema);

        Assert.False(census.IsReady);
        Assert.Equal(1, census.UnresolvedRootContinuations);
        Assert.Equal(1, census.UnresolvedNonReadyLeases);
        Assert.Equal(0, census.SettledHistory);
    }

    [Fact]
    public async Task RetainedCancellationWithOlderGenerationProviderAttemptStillBlocks()
    {
        var connectionString = await postgres.CreateDatabaseAsync();
        await using var dataSource = NpgsqlDataSource.Create(connectionString);
        await CoordinationOwnerMigrator.MigrateAsync(dataSource, OrchestratorSchema);
        await MigrateEnvironmentAsync(dataSource);
        var retained = await SeedRetainedCancellationAsync(dataSource, resourceGeneration: 2);
        await SeedEnvironmentLeaseAsync(
            dataSource, retained.TenantId, retained.ProjectId, retained.RunId,
            retained.EnvironmentId, Guid.NewGuid(), leaseState: "Released",
            resourceGeneration: 1, isCurrent: false, ownerState: "Active");
        await AddRetainedBlockerAsync(dataSource, retained, "older-provider-attempt");

        var census = await StartupCutoverCheck.RunAsync(dataSource, OrchestratorSchema, EnvironmentSchema);

        Assert.False(census.IsReady);
        Assert.Equal(1, census.UnresolvedRootContinuations);
        Assert.Equal(1, census.UnresolvedProviderAttempts);
        Assert.Equal(1, census.UnresolvedNonReadyLeases);
        Assert.Equal(0, census.SettledHistory);
    }

    [Fact]
    public async Task MultipleUnresolvedRootsDoNotReportRootDiagnostic()
    {
        var connectionString = await postgres.CreateDatabaseAsync();
        await using var dataSource = NpgsqlDataSource.Create(connectionString);
        await CoordinationOwnerMigrator.MigrateAsync(dataSource, OrchestratorSchema);
        await MigrateEnvironmentAsync(dataSource);

        for (var index = 0; index < 2; index++)
        {
            var suffix = index.ToString();
            await SeedRunAndSessionAsync(
                dataSource, $"tenant-{suffix}", $"project-{suffix}", $"run-{suffix}",
                $"root-{suffix}", null, isChild: false);
            await SeedIntentAsync(
                dataSource, $"tenant-{suffix}", $"project-{suffix}", $"run-{suffix}",
                $"root-{suffix}", state: "pending", currentStep: "placement",
                cleanupObligation: false, environmentId: null, runtimeInstanceId: null,
                receiptLinksJson: "{}");
        }

        var census = await StartupCutoverCheck.RunAsync(
            dataSource, OrchestratorSchema, EnvironmentSchema);

        Assert.Equal(2, census.UnresolvedRootContinuations);
        Assert.Null(census.Diagnostic);
        Assert.Null(census.FormatDiagnosticMarker());
    }

    [Fact]
    public async Task MissingOptionalEvidenceUsesUnknownWithoutChangingCensus()
    {
        var connectionString = await postgres.CreateDatabaseAsync();
        await using var dataSource = NpgsqlDataSource.Create(connectionString);
        await CoordinationOwnerMigrator.MigrateAsync(dataSource, OrchestratorSchema);
        await MigrateEnvironmentAsync(dataSource);
        await using (var conn = await dataSource.OpenConnectionAsync())
        await using (var cmd = new NpgsqlCommand(
            "DROP TABLE environment.workspace_volume_cleanup CASCADE", conn))
            await cmd.ExecuteNonQueryAsync();

        await SeedRunAndSessionAsync(
            dataSource, "tenant-1", "project-1", "run-1", "root-1", null,
            isChild: false);
        var operationId = Guid.NewGuid();
        await SeedEnvironmentLeaseAsync(
            dataSource, "tenant-1", "project-1", "run-1", "environment-1",
            operationId, leaseState: "Releasing", resourceGeneration: 1);
        await SeedIntentAsync(
            dataSource, "tenant-1", "project-1", "run-1", "root-1",
            state: "cleanup_pending", currentStep: "cleanup", cleanupObligation: true,
            environmentId: "environment-1", runtimeInstanceId: null,
            receiptLinksJson: JsonSerializer.Serialize(new
            {
                placement = new
                {
                    environmentId = "environment-1",
                    sandboxOperationId = operationId
                }
            }));

        var census = await StartupCutoverCheck.RunAsync(
            dataSource, OrchestratorSchema, EnvironmentSchema);

        Assert.False(census.IsReady);
        Assert.Equal(1, census.UnresolvedRootContinuations);
        Assert.Equal(1, census.UnresolvedNonReadyLeases);
        Assert.Equal("lease,unknown", census.Diagnostic?.Environment);
        Assert.Contains("intentState=cleanup_pending", census.FormatDiagnosticMarker());
        Assert.Contains("intentStep=cleanup", census.FormatDiagnosticMarker());
        Assert.Contains("environment=lease,unknown", census.FormatDiagnosticMarker());
    }

    [Fact]
    public async Task SoleUnresolvedReadyWithMismatchedPlacementUsesUnknownEnvironmentEvidence()
    {
        var connectionString = await postgres.CreateDatabaseAsync();
        await using var dataSource = NpgsqlDataSource.Create(connectionString);
        await CoordinationOwnerMigrator.MigrateAsync(dataSource, OrchestratorSchema);
        await MigrateEnvironmentAsync(dataSource);

        var savedOperationId = Guid.NewGuid();
        var leaseOperationId = Guid.NewGuid();
        await SeedRunAndSessionAsync(
            dataSource, "tenant-1", "project-1", "run-1", "root-1", null,
            isChild: false);
        await SeedEnvironmentLeaseAsync(
            dataSource, "tenant-1", "project-1", "run-1", "environment-1",
            leaseOperationId, leaseState: "Active", resourceGeneration: 1);
        await SeedIntentAsync(
            dataSource, "tenant-1", "project-1", "run-1", "root-1",
            state: "ready", currentStep: "ready", cleanupObligation: false,
            environmentId: "environment-1", runtimeInstanceId: null,
            receiptLinksJson: JsonSerializer.Serialize(new
            {
                placement = new
                {
                    environmentId = "environment-1",
                    sandboxOperationId = savedOperationId
                }
            }));
        await using (var conn = await dataSource.OpenConnectionAsync())
        await using (var cmd = new NpgsqlCommand("""
            INSERT INTO environment.sandbox_provider_attempts
                (attempt_id, tenant_id, project_id, run_id, environment_id,
                 lifecycle_generation, resource_generation, provider_fencing_generation,
                 operation_id, effect_kind, request_fingerprint, attempt_state,
                 started_at, updated_at)
            VALUES (@attempt, 'tenant-1', 'project-1', 'run-1', 'environment-1',
                    1, 1, 1, @operation, 'Release', @fingerprint, 'InProgress',
                    clock_timestamp(), clock_timestamp());

            INSERT INTO environment.sandbox_late_resource_cleanups
                (tenant_id, project_id, run_id, environment_id, resource_generation,
                 provider_resource_fingerprint, resource_json, release_idempotency_key,
                 created_at, updated_at)
            VALUES ('tenant-1', 'project-1', 'run-1', 'environment-1', 1,
                    @fingerprint, '{}'::jsonb, 'late-mismatch',
                    clock_timestamp(), clock_timestamp());
            """, conn))
        {
            cmd.Parameters.AddWithValue("attempt", Guid.NewGuid());
            cmd.Parameters.AddWithValue("operation", leaseOperationId);
            cmd.Parameters.AddWithValue("fingerprint", new string('f', 64));
            await cmd.ExecuteNonQueryAsync();
        }

        var census = await StartupCutoverCheck.RunAsync(
            dataSource, OrchestratorSchema, EnvironmentSchema);

        Assert.Equal(1, census.UnresolvedRootContinuations);
        Assert.Equal(1, census.UnresolvedProviderAttempts);
        Assert.Equal(1, census.UnresolvedLateCleanups);
        Assert.Equal(1, census.UnresolvedNonReadyLeases);
        Assert.Equal("unknown", census.Diagnostic?.Environment);
        Assert.Equal("ready", census.Diagnostic?.IntentStep);
        Assert.Contains("intentStep=ready", census.FormatDiagnosticMarker());
        Assert.Contains("environment=unknown", census.FormatDiagnosticMarker());
    }

    [Fact]
    public async Task ActiveChildRegistrationUsesConnectedChildWorkPredicate()
    {
        var connectionString = await postgres.CreateDatabaseAsync();
        await using var dataSource = NpgsqlDataSource.Create(connectionString);
        await CoordinationOwnerMigrator.MigrateAsync(dataSource, OrchestratorSchema);
        await MigrateEnvironmentAsync(dataSource);

        await SeedRunAndSessionAsync(
            dataSource, "tenant-1", "project-1", "run-1", "root-1", "child-1",
            isChild: true);
        await SeedIntentAsync(
            dataSource, "tenant-1", "project-1", "run-1", "root-1",
            state: "pending", currentStep: "placement", cleanupObligation: false,
            environmentId: null, runtimeInstanceId: null, receiptLinksJson: "{}");
        await SeedIntentAsync(
            dataSource, "tenant-1", "project-1", "run-1", "child-1",
            state: "cleanup_complete", currentStep: "cleanup", cleanupObligation: true,
            environmentId: null, runtimeInstanceId: null,
            receiptLinksJson: JsonSerializer.Serialize(new
            {
                childStart = new { childSessionId = "child-1" }
            }));
        await SeedRuntimeRegistrationAsync(
            dataSource, Guid.NewGuid(), state: 0,
            tenantId: "tenant-1", projectId: "project-1", runId: "run-1",
            sessionId: "child-1", environmentId: "old-environment",
            acceptedSelectionHash: new string('b', 64), executionFence: 1);

        var census = await StartupCutoverCheck.RunAsync(
            dataSource, OrchestratorSchema, EnvironmentSchema);

        Assert.Equal(1, census.UnresolvedRootContinuations);
        Assert.Equal(0, census.UnresolvedChildContinuations);
        Assert.Equal("child", census.Diagnostic?.Work);
        Assert.Contains("work=child", census.FormatDiagnosticMarker());
    }

    [Theory]
    [InlineData("active", "nonterminal_same_fence")]
    [InlineData("completed", "terminal_same_fence")]
    [InlineData("cancelled", "cancelled_same_fence")]
    public async Task RunEvidenceUsesExactOwnerIdentityAndDistinctRunCategories(
        string executionState,
        string expectedCategory)
    {
        var connectionString = await postgres.CreateDatabaseAsync();
        await using var dataSource = NpgsqlDataSource.Create(connectionString);
        await CoordinationOwnerMigrator.MigrateAsync(dataSource, OrchestratorSchema);
        await MigrateEnvironmentAsync(dataSource);

        await SeedRunAndSessionAsync(
            dataSource, "tenant-1", "project-1", "run-1", "root-1", null,
            isChild: false, runState: executionState,
            completedAt: executionState == "active"
                ? null
                : DateTimeOffset.UtcNow.AddSeconds(5));
        await SeedIntentAsync(
            dataSource, "tenant-1", "project-1", "run-1", "root-1",
            state: "pending", currentStep: "placement", cleanupObligation: false,
            environmentId: null, runtimeInstanceId: null, receiptLinksJson: "{}");

        var census = await StartupCutoverCheck.RunAsync(
            dataSource, OrchestratorSchema, EnvironmentSchema);

        Assert.Equal(expectedCategory, census.Diagnostic?.RunCancellation);
    }

    [Fact]
    public async Task RunEvidenceIdentityMismatchUsesUnknown()
    {
        var connectionString = await postgres.CreateDatabaseAsync();
        await using var dataSource = NpgsqlDataSource.Create(connectionString);
        await CoordinationOwnerMigrator.MigrateAsync(dataSource, OrchestratorSchema);
        await MigrateEnvironmentAsync(dataSource);

        await SeedRunAndSessionAsync(
            dataSource, "tenant-run", "project-1", "run-1", "root-1", null,
            isChild: false);
        await SeedIntentAsync(
            dataSource, "tenant-intent", "project-1", "run-1", "root-1",
            state: "pending", currentStep: "placement", cleanupObligation: false,
            environmentId: null, runtimeInstanceId: null, receiptLinksJson: "{}");

        var census = await StartupCutoverCheck.RunAsync(
            dataSource, OrchestratorSchema, EnvironmentSchema);

        Assert.Equal("unknown", census.Diagnostic?.RunCancellation);
        Assert.Contains("runCancellation=unknown", census.FormatDiagnosticMarker());
    }

    [Fact]
    public async Task OptionalDiagnosticSqlFailurePreservesRequiredBlockedCensus()
    {
        var connectionString = await postgres.CreateDatabaseAsync();
        await using var dataSource = NpgsqlDataSource.Create(connectionString);
        await CoordinationOwnerMigrator.MigrateAsync(dataSource, OrchestratorSchema);
        await MigrateEnvironmentAsync(dataSource);

        await SeedRunAndSessionAsync(
            dataSource, "tenant-1", "project-1", "run-1", "root-1", null,
            isChild: false);
        await SeedIntentAsync(
            dataSource, "tenant-1", "project-1", "run-1", "root-1",
            state: "pending", currentStep: "placement", cleanupObligation: false,
            environmentId: null, runtimeInstanceId: null, receiptLinksJson: "{}");
        await using (var conn = await dataSource.OpenConnectionAsync())
        await using (var cmd = new NpgsqlCommand("""
            ALTER TABLE orchestrator.workflow_generation_jobs
                RENAME COLUMN execution_phase TO diagnostic_unavailable_phase;
            """, conn))
            await cmd.ExecuteNonQueryAsync();

        var census = await StartupCutoverCheck.RunAsync(
            dataSource, OrchestratorSchema, EnvironmentSchema);

        Assert.False(census.IsReady);
        Assert.Equal(1, census.UnresolvedRootContinuations);
        Assert.Equal(0, census.UnresolvedChildContinuations);
        Assert.Equal(0, census.UnresolvedProviderAttempts);
        Assert.Equal(0, census.UnresolvedLateCleanups);
        Assert.Equal(0, census.UnresolvedNonReadyLeases);
        Assert.Equal(
            "STARTUP_CUTOVER_BLOCKER_DIAGNOSTIC version=1 unresolvedRoots=1 " +
            "intentState=pending intentStep=placement runCancellation=unknown " +
            "work=unknown environment=unknown",
            census.FormatDiagnosticMarker());
    }

    [Fact]
    public async Task UnfinishedChildWithActiveLeaseBlocksCutover()
    {
        var connectionString = await postgres.CreateDatabaseAsync();
        await using var dataSource = NpgsqlDataSource.Create(connectionString);
        await CoordinationOwnerMigrator.MigrateAsync(dataSource, OrchestratorSchema);
        await MigrateEnvironmentAsync(dataSource);

        var envId = "env-child-active";
        var leaseOpId = Guid.NewGuid();
        await SeedRunAndSessionAsync(dataSource, "tenant-1", "proj-1", "run-1", "root-1", "child-1", isChild: true);
        await SeedEnvironmentLeaseAsync(
            dataSource, "tenant-1", "proj-1", "run-1", envId, leaseOpId,
            leaseState: "Active", resourceGeneration: 1);
        await SeedIntentAsync(
            dataSource, "tenant-1", "proj-1", "run-1", "child-1",
            state: "pending", currentStep: "activation", cleanupObligation: false,
            environmentId: envId, runtimeInstanceId: null,
            receiptLinksJson: JsonSerializer.Serialize(new
            {
                childStart = new { childSessionId = "child-1" },
                placement = new { environmentId = envId, sandboxOperationId = leaseOpId }
            }));

        var census = await StartupCutoverCheck.RunAsync(dataSource, OrchestratorSchema, EnvironmentSchema);

        Assert.False(census.IsReady);
        Assert.Equal(0, census.UnresolvedRootContinuations);
        Assert.Equal(1, census.UnresolvedChildContinuations);
        Assert.Equal(1, census.UnresolvedNonReadyLeases);
        Assert.Equal(0, census.HealthyReadyPlacements);
        Assert.Equal(0, census.SettledHistory);
        Assert.Contains("status=blocked", census.FormatMarker(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task UnresolvedStartupCleanupAndAttemptsBlock_WhileUnrelatedBackgroundCleanupPasses()
    {
        var connectionString = await postgres.CreateDatabaseAsync();
        await using var dataSource = NpgsqlDataSource.Create(connectionString);
        await CoordinationOwnerMigrator.MigrateAsync(dataSource, OrchestratorSchema);
        await MigrateEnvironmentAsync(dataSource);

        // Unrelated background workspace volume cleanup must not block startup cutover.
        await SeedEnvironmentOwnerAsync(dataSource, "tenant-1", "proj-1", "run-bg", "env-bg", "Released");
        await using (var conn = await dataSource.OpenConnectionAsync())
        await using (var cmd = new NpgsqlCommand("""
            INSERT INTO environment.owner_effects
                (operation_id, tenant_id, project_id, run_id, environment_id,
                 lifecycle_generation, effect_kind, resource_id,
                 expected_provider_seam, expected_provider_id, expected_provider_resource_id,
                 target_provider_seam, target_provider_id, target_provider_resource_id,
                 expected_transition_revision, expected_resource_generation, expected_data_generation,
                 target_transition_revision, target_resource_generation, target_data_generation,
                 target_volume_state, operation, idempotency_key, request_fingerprint,
                 effect_state, created_at)
            VALUES (@opId, 'tenant-1', 'proj-1', 'run-bg', 'env-bg',
                    1, 'WorkspaceVolume', 'vol-bg',
                    'Storage', 'azure-files-csi', 'pvc-1',
                    'Storage', 'azure-files-csi', 'pvc-2',
                    1, 1, 0,
                    2, 2, 0,
                    'Ready', 'Replace', 'bg-key', @fp,
                    'Completed', clock_timestamp());

            INSERT INTO environment.workspace_volume_cleanup
                (work_id, tenant_id, project_id, run_id, environment_id,
                 lifecycle_generation, source_replace_operation_id, volume_id,
                 resource_generation, release_request_json, state, lease_revision,
                 created_at, updated_at)
            VALUES (@workId, 'tenant-1', 'proj-1', 'run-bg', 'env-bg',
                    1, @opId, 'vol-bg',
                    1, '{}'::jsonb, 'Pending', 0,
                    clock_timestamp(), clock_timestamp());
            """, conn))
        {
            cmd.Parameters.AddWithValue("opId", Guid.NewGuid());
            cmd.Parameters.AddWithValue("workId", Guid.NewGuid());
            cmd.Parameters.AddWithValue("fp", new string('e', 64));
            await cmd.ExecuteNonQueryAsync();
        }

        var baseline = await StartupCutoverCheck.RunAsync(dataSource, OrchestratorSchema, EnvironmentSchema);
        Assert.True(baseline.IsReady);

        // Now add an unresolved startup provider attempt and an unresolved late cleanup.
        var envId = "env-cleanup";
        var leaseOpId = Guid.NewGuid();
        await SeedRunAndSessionAsync(
            dataSource, "tenant-1", "proj-1", "run-2", "root-2", null,
            isChild: false, acceptedSelectionHash: UppercaseSelectionHash);
        await SeedEnvironmentLeaseAsync(
            dataSource, "tenant-1", "proj-1", "run-2", envId, leaseOpId,
            leaseState: "Releasing", resourceGeneration: 1);
        await SeedIntentAsync(
            dataSource, "tenant-1", "proj-1", "run-2", "root-2",
            state: "cleanup_pending", currentStep: "cleanup", cleanupObligation: true,
            environmentId: envId, runtimeInstanceId: null,
            receiptLinksJson: "{}",
            acceptedSelectionHash: LowercaseSelectionHash);

        await using (var conn = await dataSource.OpenConnectionAsync())
        await using (var cmd = new NpgsqlCommand("""
            INSERT INTO environment.sandbox_provider_attempts
                (attempt_id, tenant_id, project_id, run_id, environment_id,
                 lifecycle_generation, resource_generation, provider_fencing_generation,
                 operation_id, effect_kind, request_fingerprint, attempt_state,
                 started_at, updated_at)
            VALUES (@attemptId, 'tenant-1', 'proj-1', 'run-2', @envId,
                    1, 1, 1, @opId, 'Release', @fp, 'InProgress',
                    clock_timestamp(), clock_timestamp());

            INSERT INTO environment.sandbox_late_resource_cleanups
                (tenant_id, project_id, run_id, environment_id, resource_generation,
                 provider_resource_fingerprint, resource_json, release_idempotency_key,
                 created_at, updated_at)
            VALUES ('tenant-1', 'proj-1', 'run-2', @envId, 1,
                    @fp, '{"claim":"late"}'::jsonb, 'late-rel-1',
                    clock_timestamp(), clock_timestamp());
            """, conn))
        {
            cmd.Parameters.AddWithValue("attemptId", Guid.NewGuid());
            cmd.Parameters.AddWithValue("envId", envId);
            cmd.Parameters.AddWithValue("opId", leaseOpId);
            cmd.Parameters.AddWithValue("fp", new string('a', 64));
            await cmd.ExecuteNonQueryAsync();
        }

        var blocked = await StartupCutoverCheck.RunAsync(dataSource, OrchestratorSchema, EnvironmentSchema);
        Assert.False(blocked.IsReady);
        Assert.Equal(1, blocked.UnresolvedRootContinuations);
        Assert.Equal(1, blocked.UnresolvedProviderAttempts);
        Assert.Equal(1, blocked.UnresolvedLateCleanups);
        Assert.Equal(1, blocked.UnresolvedNonReadyLeases);
        Assert.Equal("nonterminal_same_fence", blocked.Diagnostic?.RunCancellation);
    }

    [Fact]
    public async Task SettledHistoryAndHealthyReadyPlacementAllowCutover()
    {
        var connectionString = await postgres.CreateDatabaseAsync();
        await using var dataSource = NpgsqlDataSource.Create(connectionString);
        await CoordinationOwnerMigrator.MigrateAsync(dataSource, OrchestratorSchema);
        await MigrateEnvironmentAsync(dataSource);

        // 1. Settled history: cleanup_complete + Released lease, no unresolved attempts/cleanups.
        var settledEnvId = "env-settled";
        var settledOpId = Guid.NewGuid();
        await SeedRunAndSessionAsync(
            dataSource, "tenant-1", "proj-1", "run-settled", "root-settled", null,
            isChild: false, runState: "completed", completedAt: DateTimeOffset.UtcNow.AddSeconds(5), sessionState: "completed");
        await SeedEnvironmentLeaseAsync(
            dataSource, "tenant-1", "proj-1", "run-settled", settledEnvId, settledOpId,
            leaseState: "Released", resourceGeneration: 1, isCurrent: true, ownerState: "Released");
        await SeedIntentAsync(
            dataSource, "tenant-1", "proj-1", "run-settled", "root-settled",
            state: "cleanup_complete", currentStep: "cleanup", cleanupObligation: true,
            environmentId: settledEnvId, runtimeInstanceId: null, receiptLinksJson: "{}");

        // 2. Healthy ready placement: ready intent + active run/session/registration/owner/Active lease + real rc1 receipts.
        var readyEnvId = "env-ready";
        var readyOpId = Guid.NewGuid();
        var runtimeInstanceId = Guid.NewGuid();
        var readyProvKey = $"coordinator-start-{new string('1', 64)}:sandbox:{Guid.NewGuid():N}";
        await SeedRunAndSessionAsync(
            dataSource, "tenant-1", "proj-1", "run-ready", "root-ready", null,
            isChild: false, runState: "active", completedAt: null, sessionState: "active",
            acceptedSelectionHash: UppercaseSelectionHash);
        await SeedRuntimeRegistrationAsync(
            dataSource, runtimeInstanceId, state: 0,
            tenantId: "tenant-1", projectId: "proj-1", runId: "run-ready",
            sessionId: "root-ready", environmentId: readyEnvId,
            acceptedSelectionHash: LowercaseSelectionHash, executionFence: 1,
            lifecycleGeneration: 1, leaseRevision: 1,
            currentFencingGeneration: 1, providerFencingGeneration: 1);
        await SeedEnvironmentLeaseAsync(
            dataSource, "tenant-1", "proj-1", "run-ready", readyEnvId, readyOpId,
            leaseState: "Active", resourceGeneration: 1, isCurrent: true, ownerState: "Active",
            provisionIdempotencyKey: readyProvKey);
        var readyPlacement = new
        {
            environmentId = readyEnvId,
            sandboxOperationId = readyOpId,
            sandboxIdempotencyKey = readyProvKey,
            lifecycleGeneration = 1L,
            leaseRevision = 1L,
            currentFencingGeneration = 1L,
            providerFencingGeneration = 1L
        };
        await SeedIntentAsync(
            dataSource, "tenant-1", "proj-1", "run-ready", "root-ready",
            state: "ready", currentStep: "ready", cleanupObligation: false,
            environmentId: readyEnvId, runtimeInstanceId: runtimeInstanceId,
            receiptLinksJson: JsonSerializer.Serialize(new
            {
                placement = readyPlacement,
                registration = new { runtimeInstanceId },
                readiness = new { placement = readyPlacement }
            }),
            acceptedSelectionHash: LowercaseSelectionHash);

        var census = await StartupCutoverCheck.RunAsync(dataSource, OrchestratorSchema, EnvironmentSchema);
        Assert.True(census.IsReady);
        Assert.Equal(0, census.UnresolvedRootContinuations);
        Assert.Equal(0, census.UnresolvedChildContinuations);
        Assert.Equal(0, census.UnresolvedProviderAttempts);
        Assert.Equal(0, census.UnresolvedLateCleanups);
        Assert.Equal(0, census.UnresolvedNonReadyLeases);
        Assert.Equal(1, census.HealthyReadyPlacements);
        Assert.Equal(1, census.SettledHistory);
        Assert.Contains("status=ready", census.FormatMarker(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task DifferentSelectionHashBlocksReadyPlacementAndUsesUnknownRunEvidence()
    {
        var connectionString = await postgres.CreateDatabaseAsync();
        await using var dataSource = NpgsqlDataSource.Create(connectionString);
        await CoordinationOwnerMigrator.MigrateAsync(dataSource, OrchestratorSchema);
        await MigrateEnvironmentAsync(dataSource);

        var envId = "env-mismatched-hash";
        var opId = Guid.NewGuid();
        var runtimeInstanceId = Guid.NewGuid();
        var provisionKey = $"coordinator-start-{new string('a', 64)}:sandbox:{Guid.NewGuid():N}";
        await SeedRunAndSessionAsync(
            dataSource, "tenant-1", "proj-1", "run-mismatch", "root-mismatch", null,
            isChild: false, acceptedSelectionHash: UppercaseSelectionHash);
        await SeedRuntimeRegistrationAsync(
            dataSource, runtimeInstanceId, state: 0,
            tenantId: "tenant-1", projectId: "proj-1", runId: "run-mismatch",
            sessionId: "root-mismatch", environmentId: envId,
            acceptedSelectionHash: DifferentLowercaseSelectionHash, executionFence: 1,
            lifecycleGeneration: 1, leaseRevision: 1,
            currentFencingGeneration: 1, providerFencingGeneration: 1);
        await SeedEnvironmentLeaseAsync(
            dataSource, "tenant-1", "proj-1", "run-mismatch", envId, opId,
            leaseState: "Active", resourceGeneration: 1, isCurrent: true, ownerState: "Active",
            provisionIdempotencyKey: provisionKey);
        var placement = new
        {
            environmentId = envId,
            sandboxOperationId = opId,
            sandboxIdempotencyKey = provisionKey,
            lifecycleGeneration = 1L,
            leaseRevision = 1L,
            currentFencingGeneration = 1L,
            providerFencingGeneration = 1L
        };
        await SeedIntentAsync(
            dataSource, "tenant-1", "proj-1", "run-mismatch", "root-mismatch",
            state: "ready", currentStep: "ready", cleanupObligation: false,
            environmentId: envId, runtimeInstanceId: runtimeInstanceId,
            receiptLinksJson: JsonSerializer.Serialize(new
            {
                placement,
                registration = new { runtimeInstanceId },
                readiness = new { placement }
            }),
            acceptedSelectionHash: DifferentLowercaseSelectionHash);

        var census = await StartupCutoverCheck.RunAsync(dataSource, OrchestratorSchema, EnvironmentSchema);

        Assert.False(census.IsReady);
        Assert.Equal(1, census.UnresolvedRootContinuations);
        Assert.Equal(0, census.HealthyReadyPlacements);
        Assert.Equal("unknown", census.Diagnostic?.RunCancellation);
    }

    [Fact]
    public async Task MalformedMixedCaseSelectionHashBlocksReadyPlacementAndUsesUnknownRunEvidence()
    {
        var connectionString = await postgres.CreateDatabaseAsync();
        await using var dataSource = NpgsqlDataSource.Create(connectionString);
        await CoordinationOwnerMigrator.MigrateAsync(dataSource, OrchestratorSchema);
        await MigrateEnvironmentAsync(dataSource);

        var envId = "env-malformed-hash";
        var opId = Guid.NewGuid();
        var runtimeInstanceId = Guid.NewGuid();
        var provisionKey = $"coordinator-start-{new string('c', 64)}:sandbox:{Guid.NewGuid():N}";
        await SeedRunAndSessionAsync(
            dataSource, "tenant-1", "proj-1", "run-malformed", "root-malformed", null,
            isChild: false, acceptedSelectionHash: UppercaseMalformedSelectionHash);
        await SeedRuntimeRegistrationAsync(
            dataSource, runtimeInstanceId, state: 0,
            tenantId: "tenant-1", projectId: "proj-1", runId: "run-malformed",
            sessionId: "root-malformed", environmentId: envId,
            acceptedSelectionHash: LowercaseMalformedSelectionHash, executionFence: 1,
            lifecycleGeneration: 1, leaseRevision: 1,
            currentFencingGeneration: 1, providerFencingGeneration: 1);
        await SeedEnvironmentLeaseAsync(
            dataSource, "tenant-1", "proj-1", "run-malformed", envId, opId,
            leaseState: "Active", resourceGeneration: 1, isCurrent: true, ownerState: "Active",
            provisionIdempotencyKey: provisionKey);
        var placement = new
        {
            environmentId = envId,
            sandboxOperationId = opId,
            sandboxIdempotencyKey = provisionKey,
            lifecycleGeneration = 1L,
            leaseRevision = 1L,
            currentFencingGeneration = 1L,
            providerFencingGeneration = 1L
        };
        await SeedIntentAsync(
            dataSource, "tenant-1", "proj-1", "run-malformed", "root-malformed",
            state: "ready", currentStep: "ready", cleanupObligation: false,
            environmentId: envId, runtimeInstanceId: runtimeInstanceId,
            receiptLinksJson: JsonSerializer.Serialize(new
            {
                placement,
                registration = new { runtimeInstanceId },
                readiness = new { placement }
            }),
            acceptedSelectionHash: LowercaseMalformedSelectionHash);

        var census = await StartupCutoverCheck.RunAsync(dataSource, OrchestratorSchema, EnvironmentSchema);

        Assert.False(census.IsReady);
        Assert.Equal(1, census.UnresolvedRootContinuations);
        Assert.Equal(0, census.HealthyReadyPlacements);
        Assert.Equal("unknown", census.Diagnostic?.RunCancellation);
    }

    [Fact]
    public async Task BrokenReadyPlacementLinkageBlocksCutover()
    {
        var connectionString = await postgres.CreateDatabaseAsync();
        await using var dataSource = NpgsqlDataSource.Create(connectionString);
        await CoordinationOwnerMigrator.MigrateAsync(dataSource, OrchestratorSchema);
        await MigrateEnvironmentAsync(dataSource);

        // Case 1: sandboxOperationId mismatch.
        var envId = "env-broken";
        var intentOpId = Guid.NewGuid();
        var actualLeaseOpId = Guid.NewGuid();
        var runtimeInstanceId = Guid.NewGuid();
        var provKey = $"coordinator-start-{new string('2', 64)}:sandbox:{Guid.NewGuid():N}";
        await SeedRunAndSessionAsync(dataSource, "tenant-1", "proj-1", "run-broken", "root-broken", null, isChild: false);
        await SeedRuntimeRegistrationAsync(
            dataSource, runtimeInstanceId, state: 0,
            tenantId: "tenant-1", projectId: "proj-1", runId: "run-broken",
            sessionId: "root-broken", environmentId: envId,
            acceptedSelectionHash: new string('b', 64), executionFence: 1,
            lifecycleGeneration: 1, leaseRevision: 1,
            currentFencingGeneration: 1, providerFencingGeneration: 1);
        await SeedEnvironmentLeaseAsync(
            dataSource, "tenant-1", "proj-1", "run-broken", envId, actualLeaseOpId,
            leaseState: "Active", resourceGeneration: 1, isCurrent: true, ownerState: "Active",
            provisionIdempotencyKey: provKey);
        var mismatchPlacement = new
        {
            environmentId = envId,
            sandboxOperationId = intentOpId,
            sandboxIdempotencyKey = provKey,
            lifecycleGeneration = 1L,
            leaseRevision = 1L,
            currentFencingGeneration = 1L,
            providerFencingGeneration = 1L
        };
        await SeedIntentAsync(
            dataSource, "tenant-1", "proj-1", "run-broken", "root-broken",
            state: "ready", currentStep: "ready", cleanupObligation: false,
            environmentId: envId, runtimeInstanceId: runtimeInstanceId,
            receiptLinksJson: JsonSerializer.Serialize(new
            {
                placement = mismatchPlacement,
                registration = new { runtimeInstanceId },
                readiness = new { placement = mismatchPlacement }
            }));

        // Case 2: empty binding_json and missing readiness receipt.
        var envId2 = "env-empty-binding";
        var opId2 = Guid.NewGuid();
        var runtimeId2 = Guid.NewGuid();
        var provKey2 = $"coordinator-start-{new string('3', 64)}:sandbox:{Guid.NewGuid():N}";
        await SeedRunAndSessionAsync(dataSource, "tenant-1", "proj-1", "run-empty", "root-empty", null, isChild: false);
        await SeedRuntimeRegistrationAsync(dataSource, runtimeId2, state: 0);
        await SeedEnvironmentLeaseAsync(
            dataSource, "tenant-1", "proj-1", "run-empty", envId2, opId2,
            leaseState: "Active", resourceGeneration: 1, isCurrent: true, ownerState: "Active",
            provisionIdempotencyKey: provKey2);
        await SeedIntentAsync(
            dataSource, "tenant-1", "proj-1", "run-empty", "root-empty",
            state: "ready", currentStep: "ready", cleanupObligation: false,
            environmentId: envId2, runtimeInstanceId: runtimeId2,
            receiptLinksJson: JsonSerializer.Serialize(new
            {
                placement = new { environmentId = envId2, sandboxOperationId = opId2 }
            }));

        // Case 3: stale EnvironmentLeaseRevision in binding_json (binding says 1, lease is 2).
        var envId3 = "env-stale-rev";
        var opId3 = Guid.NewGuid();
        var runtimeId3 = Guid.NewGuid();
        var provKey3 = $"coordinator-start-{new string('4', 64)}:sandbox:{Guid.NewGuid():N}";
        await SeedRunAndSessionAsync(dataSource, "tenant-1", "proj-1", "run-stale", "root-stale", null, isChild: false);
        await SeedRuntimeRegistrationAsync(
            dataSource, runtimeId3, state: 0,
            tenantId: "tenant-1", projectId: "proj-1", runId: "run-stale",
            sessionId: "root-stale", environmentId: envId3,
            acceptedSelectionHash: new string('b', 64), executionFence: 1,
            lifecycleGeneration: 1, leaseRevision: 1,
            currentFencingGeneration: 1, providerFencingGeneration: 1);
        await SeedEnvironmentLeaseAsync(
            dataSource, "tenant-1", "proj-1", "run-stale", envId3, opId3,
            leaseState: "Active", resourceGeneration: 1, isCurrent: true, ownerState: "Active",
            provisionIdempotencyKey: provKey3, leaseRevision: 2);
        var stalePlacement = new
        {
            environmentId = envId3,
            sandboxOperationId = opId3,
            sandboxIdempotencyKey = provKey3,
            lifecycleGeneration = 1L,
            leaseRevision = 2L,
            currentFencingGeneration = 1L,
            providerFencingGeneration = 1L
        };
        await SeedIntentAsync(
            dataSource, "tenant-1", "proj-1", "run-stale", "root-stale",
            state: "ready", currentStep: "ready", cleanupObligation: false,
            environmentId: envId3, runtimeInstanceId: runtimeId3,
            receiptLinksJson: JsonSerializer.Serialize(new
            {
                placement = stalePlacement,
                registration = new { runtimeInstanceId = runtimeId3 },
                readiness = new { placement = stalePlacement }
            }));

        var census = await StartupCutoverCheck.RunAsync(dataSource, OrchestratorSchema, EnvironmentSchema);
        Assert.False(census.IsReady);
        Assert.Equal(3, census.UnresolvedRootContinuations);
        Assert.Equal(3, census.UnresolvedNonReadyLeases);
        Assert.Equal(0, census.HealthyReadyPlacements);
    }

    [Fact]
    public async Task SettledSuspensionAndDirectStandaloneSandboxAllowCutover()
    {
        var connectionString = await postgres.CreateDatabaseAsync();
        await using var dataSource = NpgsqlDataSource.Create(connectionString);
        await CoordinationOwnerMigrator.MigrateAsync(dataSource, OrchestratorSchema);
        await MigrateEnvironmentAsync(dataSource);

        // 1. Settled suspension (SessionSuspendResumeCoordinator): intent stays ready/cleanup_obligation=false,
        //    registration revoked (state=1), lease Released, suspend op placement_released + suspended manifest.
        var suspEnvId = "env-suspended";
        var suspOpId = Guid.NewGuid();
        var suspRuntimeId = Guid.NewGuid();
        await SeedRunAndSessionAsync(
            dataSource, "tenant-1", "proj-1", "run-susp", "root-susp", null,
            isChild: false, runState: "active", completedAt: null, sessionState: "active");
        await SeedRuntimeRegistrationAsync(
            dataSource, suspRuntimeId, state: 1,
            tenantId: "tenant-1", projectId: "proj-1", runId: "run-susp",
            sessionId: "root-susp", environmentId: suspEnvId,
            acceptedSelectionHash: new string('b', 64), executionFence: 1,
            lifecycleGeneration: 1, leaseRevision: 1,
            currentFencingGeneration: 1, providerFencingGeneration: 1);
        await SeedEnvironmentLeaseAsync(
            dataSource, "tenant-1", "proj-1", "run-susp", suspEnvId, suspOpId,
            leaseState: "Released", resourceGeneration: 1, isCurrent: true, ownerState: "Released");
        await SeedIntentAsync(
            dataSource, "tenant-1", "proj-1", "run-susp", "root-susp",
            state: "ready", currentStep: "ready", cleanupObligation: false,
            environmentId: suspEnvId, runtimeInstanceId: suspRuntimeId, receiptLinksJson: "{}");
        var suspendOpGuid = Guid.NewGuid();
        var manifestGuid = Guid.NewGuid();
        await using (var conn = await dataSource.OpenConnectionAsync())
        await using (var cmd = new NpgsqlCommand("""
            INSERT INTO orchestrator.coordination_execution_operations
                (project_id, run_id, session_id, operation_id, actor_issuer, actor_subject,
                 operation_kind, idempotency_key, request_hash, result,
                 owner_execution_fence, reserved_manifest_id, operation_phase, phase_version)
            VALUES ('proj-1', 'run-susp', 'root-susp', @opId, 'https://issuer.test', 'user-1',
                    'suspend', 'susp-key-1', @hash, '{}'::jsonb,
                    1, @manifestId, 'reserved', 0);

            UPDATE orchestrator.coordination_execution_operations
            SET operation_phase = 'fenced', phase_version = 1
            WHERE project_id = 'proj-1' AND operation_id = @opId;
            UPDATE orchestrator.coordination_execution_operations
            SET operation_phase = 'draining', phase_version = 2
            WHERE project_id = 'proj-1' AND operation_id = @opId;
            UPDATE orchestrator.coordination_execution_operations
            SET operation_phase = 'checkpointed', phase_version = 3
            WHERE project_id = 'proj-1' AND operation_id = @opId;
            UPDATE orchestrator.coordination_execution_operations
            SET operation_phase = 'journal_flushed', phase_version = 4
            WHERE project_id = 'proj-1' AND operation_id = @opId;
            UPDATE orchestrator.coordination_execution_operations
            SET operation_phase = 'workspace_flushed', phase_version = 5
            WHERE project_id = 'proj-1' AND operation_id = @opId;

            INSERT INTO orchestrator.session_consistency_manifests
                (project_id, run_id, session_id, operation_id, manifest_id, contract_version,
                 owner_execution_fence, claimed_execution_fence, manifest_state, manifest_hash, manifest)
            VALUES ('proj-1', 'run-susp', 'root-susp', @opId, @manifestId, 1,
                    1, 1, 'suspended', @hash, @manifestJson);

            UPDATE orchestrator.coordination_execution_operations
            SET operation_phase = 'manifest_committed', phase_version = 6
            WHERE project_id = 'proj-1' AND operation_id = @opId;
            UPDATE orchestrator.coordination_execution_operations
            SET operation_phase = 'placement_released', phase_version = 7
            WHERE project_id = 'proj-1' AND operation_id = @opId;
            """, conn))
        {
            cmd.Parameters.AddWithValue("opId", suspendOpGuid);
            cmd.Parameters.AddWithValue("manifestId", manifestGuid);
            cmd.Parameters.AddWithValue("hash", new string('f', 64));
            cmd.Parameters.AddWithValue("manifestJson", NpgsqlDbType.Jsonb, JsonSerializer.Serialize(new
            {
                contractVersion = 1,
                manifestId = manifestGuid,
                identity = new { projectId = "proj-1", runId = "run-susp", sessionId = "root-susp" },
                state = "suspended",
                coreExecutionFence = 1
            }));
            await cmd.ExecuteNonQueryAsync();
        }

        // 2. Direct standalone sandbox provisioning (EnvironmentEndpoints.cs:733-755): Active lease with
        //    non-startup idempotency key and no runtime_run_start_intents row.
        await SeedEnvironmentLeaseAsync(
            dataSource, "tenant-1", "proj-1", "run-standalone", "env-standalone", Guid.NewGuid(),
            leaseState: "Active", resourceGeneration: 1, isCurrent: true, ownerState: "Active",
            provisionIdempotencyKey: "direct-standalone-sandbox-1");

        var census = await StartupCutoverCheck.RunAsync(dataSource, OrchestratorSchema, EnvironmentSchema);
        Assert.True(census.IsReady);
        Assert.Equal(0, census.UnresolvedRootContinuations);
        Assert.Equal(0, census.UnresolvedChildContinuations);
        Assert.Equal(0, census.UnresolvedProviderAttempts);
        Assert.Equal(0, census.UnresolvedLateCleanups);
        Assert.Equal(0, census.UnresolvedNonReadyLeases);
        Assert.Equal(0, census.HealthyReadyPlacements);
        Assert.Equal(1, census.SettledHistory);
    }

    [Fact]
    public async Task IncompleteSchemaAndDeniedReadFailClosed()
    {
        var connectionString = await postgres.CreateDatabaseAsync();
        await using var adminDataSource = NpgsqlDataSource.Create(connectionString);
        await CoordinationOwnerMigrator.MigrateAsync(adminDataSource, OrchestratorSchema);

        // Missing environment schema must fail closed.
        var missingEx = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            StartupCutoverCheck.RunAsync(adminDataSource, OrchestratorSchema, EnvironmentSchema));
        Assert.Contains("missing", missingEx.Message, StringComparison.OrdinalIgnoreCase);

        // Now migrate environment, create an unprivileged role, and verify denied read fails closed.
        await MigrateEnvironmentAsync(adminDataSource);
        var roleName = "unprivileged_cutover_reader";
        await using (var conn = await adminDataSource.OpenConnectionAsync())
        await using (var cmd = new NpgsqlCommand($"""
            CREATE ROLE {roleName} LOGIN PASSWORD 'test-password';
            GRANT USAGE ON SCHEMA {OrchestratorSchema}, {EnvironmentSchema} TO {roleName};
            GRANT SELECT ON ALL TABLES IN SCHEMA {OrchestratorSchema} TO {roleName};
            """, conn))
        {
            await cmd.ExecuteNonQueryAsync();
        }

        var builder = new NpgsqlConnectionStringBuilder(connectionString)
        {
            Username = roleName,
            Password = "test-password",
        };
        await using var deniedDataSource = NpgsqlDataSource.Create(builder.ConnectionString);
        var pgEx = await Assert.ThrowsAsync<PostgresException>(() =>
            StartupCutoverCheck.RunAsync(deniedDataSource, OrchestratorSchema, EnvironmentSchema));
        Assert.Equal("42501", pgEx.SqlState);
    }

    private static Task MigrateEnvironmentAsync(NpgsqlDataSource dataSource)
    {
        var options = new DbContextOptionsBuilder<EnvironmentDbContext>()
            .UseNpgsql(dataSource, npgsql => npgsql.MigrationsHistoryTable(
                "__ef_migrations_history", EnvironmentDbContext.Schema))
            .Options;
        return EnvironmentMigrator.MigrateAsync(dataSource, options);
    }

    private static async Task SeedRunAndSessionAsync(
        NpgsqlDataSource dataSource,
        string tenantId,
        string projectId,
        string runId,
        string rootSessionId,
        string? childSessionId,
        bool isChild,
        string runState = "active",
        DateTimeOffset? completedAt = null,
        string sessionState = "active",
        long executionFence = 1,
        string? acceptedSelectionHash = null)
    {
        var selectionHash = acceptedSelectionHash ?? new string('b', 64);
        await using var conn = await dataSource.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand("""
            INSERT INTO orchestrator.accepted_runs
                (project_id, run_id, tenant_id, accepted_selection, accepted_selection_hash,
                 accepted_by_issuer, accepted_by_subject, execution_fence, execution_state, completed_at)
            VALUES (@project, @run, @tenant, '{}'::jsonb, @sel,
                    'https://issuer.test', 'user-1', @executionFence, @runState, @completedAt);

            INSERT INTO orchestrator.coordination_sessions
                (project_id, run_id, session_id, parent_session_id, root_session_id,
                 node_kind, writer_issuer, writer_subject, execution_fence, lifecycle_state)
            VALUES (@project, @run, @root, NULL, @root,
                    'coordinator', 'https://issuer.test', 'user-1', @executionFence, @sessionState);
            """, conn);
        cmd.Parameters.AddWithValue("project", projectId);
        cmd.Parameters.AddWithValue("run", runId);
        cmd.Parameters.AddWithValue("tenant", tenantId);
        cmd.Parameters.AddWithValue("sel", selectionHash);
        cmd.Parameters.AddWithValue("runState", runState);
        cmd.Parameters.AddWithValue("executionFence", executionFence);
        cmd.Parameters.AddWithValue("completedAt", NpgsqlDbType.TimestampTz, (object?)completedAt ?? DBNull.Value);
        cmd.Parameters.AddWithValue("root", rootSessionId);
        cmd.Parameters.AddWithValue("sessionState", sessionState);
        await cmd.ExecuteNonQueryAsync();

        if (isChild && childSessionId is not null)
        {
            await using var childCmd = new NpgsqlCommand("""
                INSERT INTO orchestrator.coordination_sessions
                    (project_id, run_id, session_id, parent_session_id, root_session_id,
                     node_kind, writer_issuer, writer_subject, execution_fence, lifecycle_state)
                VALUES (@project, @run, @child, @root, @root,
                        'child_work', 'https://issuer.test', 'user-1', @executionFence, @sessionState);
                """, conn);
            childCmd.Parameters.AddWithValue("project", projectId);
            childCmd.Parameters.AddWithValue("run", runId);
            childCmd.Parameters.AddWithValue("child", childSessionId);
            childCmd.Parameters.AddWithValue("root", rootSessionId);
            childCmd.Parameters.AddWithValue("executionFence", executionFence);
            childCmd.Parameters.AddWithValue("sessionState", sessionState);
            await childCmd.ExecuteNonQueryAsync();
        }
    }

    private static async Task SeedIntentAsync(
        NpgsqlDataSource dataSource,
        string tenantId,
        string projectId,
        string runId,
        string sessionId,
        string state,
        string currentStep,
        bool cleanupObligation,
        string? environmentId,
        Guid? runtimeInstanceId,
        string receiptLinksJson,
        string? acceptedSelectionHash = null)
    {
        await using var conn = await dataSource.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand("""
            INSERT INTO orchestrator.runtime_run_start_intents
                (tenant_id, project_id, run_id, root_session_id, accepted_selection_hash,
                 execution_fence, intent_id, bootstrap_operation_id, consume_operation_id,
                 exchange_operation_id, state, current_step, environment_id,
                 runtime_instance_id, receipt_links, cleanup_obligation)
            VALUES (@tenant, @project, @run, @session, @sel,
                    1, @intentId, @bootId, @consumeId, @exchangeId,
                    @state, @step, @envId, @runtimeId, @links, @cleanup);
            """, conn);
        cmd.Parameters.AddWithValue("tenant", tenantId);
        cmd.Parameters.AddWithValue("project", projectId);
        cmd.Parameters.AddWithValue("run", runId);
        cmd.Parameters.AddWithValue("session", sessionId);
        cmd.Parameters.AddWithValue("sel", acceptedSelectionHash ?? new string('b', 64));
        cmd.Parameters.AddWithValue("intentId", Guid.NewGuid());
        cmd.Parameters.AddWithValue("bootId", Guid.NewGuid());
        cmd.Parameters.AddWithValue("consumeId", Guid.NewGuid());
        cmd.Parameters.AddWithValue("exchangeId", Guid.NewGuid());
        cmd.Parameters.AddWithValue("state", state);
        cmd.Parameters.AddWithValue("step", currentStep);
        cmd.Parameters.AddWithValue("envId", NpgsqlDbType.Varchar, (object?)environmentId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("runtimeId", NpgsqlDbType.Uuid, (object?)runtimeInstanceId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("links", NpgsqlDbType.Jsonb, receiptLinksJson);
        cmd.Parameters.AddWithValue("cleanup", cleanupObligation);
        await cmd.ExecuteNonQueryAsync();
    }

    private static async Task<RetainedSeed> SeedRetainedCancellationAsync(
        NpgsqlDataSource dataSource,
        string resourceId = "resource-retained",
        JsonNode? leaseRevisionJson = null,
        bool omitStartupBudget = false,
        string runState = "cancelled",
        JsonNode? placementResourceId = null,
        JsonNode? optionsSchemaVersionJson = null,
        long resourceGeneration = 1)
    {
        const string tenant = "tenant-retained";
        const string project = "project-retained";
        const string run = "run-retained";
        const string root = "root-retained";
        const string environment = "environment-retained";
        var operationId = Guid.NewGuid();
        var provisionIdempotencyKey =
            $"coordinator-start-{new string('a', 64)}:sandbox:{Guid.NewGuid():N}";
        var options = JsonNode.Parse("""
            {
              "optionsSchemaVersion": 2,
              "optionsRevision": "rev-1",
              "namespace": "agentweaver",
              "workspaceStorageProviderId": "azure-files-csi",
              "containerImage": "agentweaver@sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
              "containerImagePlatform": "linux/amd64",
              "containerImageCompressedPullBytes": 1,
              "runtimeClassName": "kata",
              "expectedRuntimeHandler": "kata-qemu",
              "cpuRequest": "1",
              "memoryRequest": "1Gi",
              "reconciliationTimeoutSeconds": 600,
              "pollIntervalMilliseconds": 1000
            }
            """)!.AsObject();
        if (!omitStartupBudget)
            options["startupBudgets"] = JsonNode.Parse("""
                {
                  "scheduledSeconds": 100,
                  "imageReadySeconds": 90,
                  "startedSeconds": 30,
                  "configuredSeconds": 30,
                  "readySeconds": 180,
                  "totalSeconds": 600
                }
                """);

        var resource = new JsonObject
        {
            ["resource"] = new JsonObject
            {
                ["seam"] = "sandbox",
                ["providerId"] = "agent-sandbox",
                ["resourceId"] = resourceId == "resource-retained" ? "resource-retained" : resourceId,
                ["generation"] = resourceGeneration
            },
            ["endpoint"] = new JsonObject { ["scheme"] = "https", ["host"] = "sandbox-retained", ["port"] = 443 },
            ["placement"] = new JsonObject { ["value"] = "placement-retained" },
            ["negotiatedCapabilities"] = new JsonArray("sandbox.dispatch"),
            ["startupPhases"] = new JsonArray(),
            ["providerBinding"] = new JsonObject
            {
                ["providerId"] = "agent-sandbox",
                ["adapterVersion"] = "1.0.0",
                ["optionsSchemaVersion"] = optionsSchemaVersionJson?.DeepClone() ?? 2,
                ["optionsRevision"] = "rev-1",
                ["optionsSnapshot"] = options.DeepClone(),
                ["releaseDescriptor"] = new JsonObject()
            }
        };

        await SeedRunAndSessionAsync(
            dataSource, tenant, project, run, root, null, isChild: false,
            runState: runState,
            completedAt: runState == "cancelled" ? DateTimeOffset.UtcNow.AddSeconds(5) : null,
            sessionState: runState == "cancelled" ? "cancelled" : "active",
            executionFence: 2, acceptedSelectionHash: UppercaseSelectionHash);
        await SeedEnvironmentLeaseAsync(
            dataSource, tenant, project, run, environment, operationId,
            leaseState: "Active", resourceGeneration: resourceGeneration, isCurrent: true, ownerState: "Active",
            provisionIdempotencyKey: provisionIdempotencyKey, leaseRevision: 3);
        var placement = new JsonObject
        {
            ["environmentId"] = environment,
            ["sandboxOperationId"] = operationId,
            ["sandboxIdempotencyKey"] = provisionIdempotencyKey,
            ["sandboxResource"] = new JsonObject
            {
                ["seam"] = 2,
                ["providerId"] = "agent-sandbox",
                ["resourceId"] = placementResourceId?.DeepClone() ?? "resource-retained",
                ["generation"] = resourceGeneration
            },
            ["lifecycleGeneration"] = 1,
            ["leaseRevision"] = leaseRevisionJson?.DeepClone() ?? 3,
            ["currentFencingGeneration"] = 1,
            ["providerFencingGeneration"] = 1
        };
        await SeedIntentAsync(
            dataSource, tenant, project, run, root,
            state: "cleanup_pending", currentStep: "cleanup", cleanupObligation: true,
            environmentId: environment, runtimeInstanceId: null,
            receiptLinksJson: new JsonObject { ["placement"] = placement }.ToJsonString(),
            acceptedSelectionHash: LowercaseSelectionHash);
        await using (var connection = await dataSource.OpenConnectionAsync())
        await using (var command = new NpgsqlCommand("""
            UPDATE environment.sandbox_leases
            SET resource_json = @resource,
                options_snapshot_json = @options,
                lease_expires_at = clock_timestamp() - interval '1 hour'
            WHERE tenant_id = @tenant AND project_id = @project
              AND run_id = @run AND environment_id = @environment;
            """, connection))
        {
            command.Parameters.AddWithValue("resource", NpgsqlDbType.Jsonb, resource.ToJsonString());
            command.Parameters.AddWithValue("options", NpgsqlDbType.Jsonb, options.ToJsonString());
            command.Parameters.AddWithValue("tenant", tenant);
            command.Parameters.AddWithValue("project", project);
            command.Parameters.AddWithValue("run", run);
            command.Parameters.AddWithValue("environment", environment);
            await command.ExecuteNonQueryAsync();
        }

        return new RetainedSeed(tenant, project, run, root, environment, operationId, resourceGeneration);
    }

    private static async Task AddRetainedBlockerAsync(
        NpgsqlDataSource dataSource, RetainedSeed retained, string evidence)
    {
        if (evidence is "nonterminal" or "missing-budget")
            return;

        if (evidence == "active-child-registration")
        {
            await SeedRuntimeRegistrationAsync(
                dataSource, Guid.NewGuid(), state: 0,
                tenantId: retained.TenantId, projectId: retained.ProjectId, runId: retained.RunId,
                sessionId: "child-without-intent", environmentId: retained.EnvironmentId,
                acceptedSelectionHash: LowercaseSelectionHash, executionFence: 2,
                lifecycleGeneration: 1, leaseRevision: 3,
                currentFencingGeneration: 1, providerFencingGeneration: 1);
            return;
        }

        if (evidence is "binding-fence-2" or "binding-fence-3" or
            "conflicting-binding" or "double-binding" or "missing-intent-runtime" or
            "runtime-binding-other-owner")
        {
            var runtimeInstanceId = Guid.NewGuid();
            if (evidence != "missing-intent-runtime")
                await SetIntentRuntimeInstanceAsync(dataSource, retained.RunId, runtimeInstanceId);
            await SeedRuntimeRegistrationAsync(
                dataSource, runtimeInstanceId, state: 0,
                tenantId: evidence == "runtime-binding-other-owner"
                    ? "different-tenant"
                    : retained.TenantId,
                projectId: evidence == "runtime-binding-other-owner"
                    ? "different-project"
                    : retained.ProjectId,
                runId: evidence == "runtime-binding-other-owner"
                    ? "different-run"
                    : retained.RunId,
                sessionId: retained.RootSessionId,
                environmentId: evidence == "conflicting-binding"
                    ? "different-environment"
                    : retained.EnvironmentId,
                acceptedSelectionHash: LowercaseSelectionHash,
                executionFence: evidence == "binding-fence-3"
                    ? 3
                    : evidence is "double-binding" or "missing-intent-runtime"
                        ? 1
                        : 2,
                lifecycleGeneration: 1, leaseRevision: 3,
                currentFencingGeneration: 1, providerFencingGeneration: 1);
            if (evidence == "double-binding")
                await SeedRuntimeRegistrationAsync(
                    dataSource, Guid.NewGuid(), state: 0,
                    tenantId: retained.TenantId, projectId: retained.ProjectId, runId: retained.RunId,
                    sessionId: retained.RootSessionId, environmentId: retained.EnvironmentId,
                    acceptedSelectionHash: LowercaseSelectionHash, executionFence: 1,
                    lifecycleGeneration: 1, leaseRevision: 3,
                    currentFencingGeneration: 1, providerFencingGeneration: 1);
            return;
        }

        if (evidence == "unfinished-workspace")
        {
            var operationId = Guid.NewGuid();
            var workId = Guid.NewGuid();
            await using var workspaceConnection = await dataSource.OpenConnectionAsync();
            await using var workspaceCommand = new NpgsqlCommand("""
                INSERT INTO environment.owner_effects
                    (operation_id, tenant_id, project_id, run_id, environment_id,
                     lifecycle_generation, effect_kind, resource_id,
                     expected_provider_seam, expected_provider_id, expected_provider_resource_id,
                     target_provider_seam, target_provider_id, target_provider_resource_id,
                     expected_transition_revision, expected_resource_generation, expected_data_generation,
                     target_transition_revision, target_resource_generation, target_data_generation,
                     target_volume_state, operation, idempotency_key, request_fingerprint,
                     effect_state, created_at)
                VALUES (@operation, @tenant, @project, @run, @environment,
                        1, 'WorkspaceVolume', 'volume-retained',
                        'Storage', 'azure-files-csi', 'pvc-old',
                        'Storage', 'azure-files-csi', 'pvc-new',
                        1, 1, 0, 2, 2, 0, 'Ready', 'Replace', 'workspace-retained',
                        @fingerprint, 'Completed', clock_timestamp());

                INSERT INTO environment.workspace_volume_cleanup
                    (work_id, tenant_id, project_id, run_id, environment_id,
                     lifecycle_generation, source_replace_operation_id, volume_id,
                     resource_generation, release_request_json, state, lease_revision,
                     created_at, updated_at)
                VALUES (@work, @tenant, @project, @run, @environment,
                        1, @operation, 'volume-retained', 1, '{}'::jsonb, 'Pending', 3,
                        clock_timestamp(), clock_timestamp());
                """, workspaceConnection);
            workspaceCommand.Parameters.AddWithValue("operation", operationId);
            workspaceCommand.Parameters.AddWithValue("work", workId);
            workspaceCommand.Parameters.AddWithValue("tenant", retained.TenantId);
            workspaceCommand.Parameters.AddWithValue("project", retained.ProjectId);
            workspaceCommand.Parameters.AddWithValue("run", retained.RunId);
            workspaceCommand.Parameters.AddWithValue("environment", retained.EnvironmentId);
            workspaceCommand.Parameters.AddWithValue("fingerprint", new string('d', 64));
            await workspaceCommand.ExecuteNonQueryAsync();
            return;
        }

        if (evidence == "malformed-registration")
        {
            var runtimeInstanceId = Guid.NewGuid();
            var hash = new string('c', 64);
            await using var malformed = await dataSource.OpenConnectionAsync();
            await using var insert = new NpgsqlCommand("""
                INSERT INTO orchestrator.runtime_registration_heads
                    (runtime_instance_id, binding_hash, current_revision)
                VALUES (@id, @hash, 1);

                INSERT INTO orchestrator.runtime_registration_revisions
                    (runtime_instance_id, revision, binding_json, binding_hash, state,
                     expires_at, recorded_at)
                VALUES (@id, 1, '{', @hash, 0, clock_timestamp() + interval '1 hour',
                        clock_timestamp());
                """, malformed);
            insert.Parameters.AddWithValue("id", runtimeInstanceId);
            insert.Parameters.AddWithValue("hash", hash);
            await insert.ExecuteNonQueryAsync();
            return;
        }

        await using var connection = await dataSource.OpenConnectionAsync();
        await using var command = new NpgsqlCommand(evidence switch
        {
            "provider-attempt" or "older-provider-attempt" => """
                INSERT INTO environment.sandbox_provider_attempts
                    (attempt_id, tenant_id, project_id, run_id, environment_id,
                     lifecycle_generation, resource_generation, provider_fencing_generation,
                     operation_id, effect_kind, request_fingerprint, attempt_state,
                     started_at, updated_at)
                VALUES (@id, @tenant, @project, @run, @environment,
                        1, @resourceGeneration, 1, @operation, 'Release', @fingerprint, 'InProgress',
                        clock_timestamp(), clock_timestamp());
                """,
            "late-cleanup" => """
                INSERT INTO environment.sandbox_late_resource_cleanups
                    (tenant_id, project_id, run_id, environment_id, resource_generation,
                     provider_resource_fingerprint, resource_json, release_idempotency_key,
                     created_at, updated_at)
                VALUES (@tenant, @project, @run, @environment, 1,
                        @fingerprint, '{}'::jsonb, 'late-retained',
                        clock_timestamp(), clock_timestamp());
                """,
            "replacement" => """
                INSERT INTO orchestrator.runtime_replacement_operations
                    (tenant_id, project_id, run_id, root_session_id, operation_id,
                     request_hash, expected_runtime_instance_id, expected_registration_revision,
                     accepted_selection_hash, execution_fence, state)
                VALUES (@tenant, @project, @run, @root, @id,
                        @fingerprint, @runtimeId, 1, @selection, 1, 'pending');
                """,
            _ => throw new ArgumentOutOfRangeException(nameof(evidence))
        }, connection);
        command.Parameters.AddWithValue("id", Guid.NewGuid());
        command.Parameters.AddWithValue("tenant", retained.TenantId);
        command.Parameters.AddWithValue("project", retained.ProjectId);
        command.Parameters.AddWithValue("run", retained.RunId);
        command.Parameters.AddWithValue("root", retained.RootSessionId);
        command.Parameters.AddWithValue("environment", retained.EnvironmentId);
        command.Parameters.AddWithValue("operation", retained.OperationId);
        command.Parameters.AddWithValue(
            "resourceGeneration", evidence == "older-provider-attempt" ? 1 : retained.ResourceGeneration);
        command.Parameters.AddWithValue("fingerprint", new string('f', 64));
        command.Parameters.AddWithValue("runtimeId", Guid.NewGuid());
        command.Parameters.AddWithValue("selection", LowercaseSelectionHash);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task SetIntentRuntimeInstanceAsync(
        NpgsqlDataSource dataSource, string runId, Guid runtimeInstanceId)
    {
        await using var connection = await dataSource.OpenConnectionAsync();
        await using var command = new NpgsqlCommand("""
            UPDATE orchestrator.runtime_run_start_intents
            SET runtime_instance_id = @runtime
            WHERE run_id = @run;
            """, connection);
        command.Parameters.AddWithValue("runtime", runtimeInstanceId);
        command.Parameters.AddWithValue("run", runId);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task SeedRetainedNativeEvidenceAsync(
        NpgsqlDataSource dataSource, RetainedSeed retained, Guid runtimeInstanceId)
    {
        var decisionId = Guid.NewGuid();
        var requestId = Guid.NewGuid();
        var jobId = Guid.NewGuid();
        await using var connection = await dataSource.OpenConnectionAsync();
        await using var command = new NpgsqlCommand("""
            ALTER TABLE orchestrator.accepted_runs DISABLE TRIGGER USER;
            UPDATE orchestrator.accepted_runs
            SET execution_state = 'active'
            WHERE project_id = @project AND run_id = @run;

            INSERT INTO orchestrator.coordinator_decisions
                (project_id, run_id, session_id, request_id, decision_id,
                 actor_issuer, actor_subject, execution_fence, state_version,
                 action_kind, idempotency_key, command_hash, decision_state, decision)
            VALUES (@project, @run, @root, 'retained-native', @decision,
                    'https://issuer.test', 'user-1', 1, 1, 'proof', 'retained-native',
                    @hash, 'accepted', '{}'::jsonb);

            INSERT INTO orchestrator.maf_root_model_turn_admissions
                (project_id, run_id, root_session_id, request_id, actor_issuer, actor_id,
                 tenant_id, accepted_selection_hash, prompt_hash, execution_fence,
                 decision_id, decision_state_version)
            VALUES (@project, @run, @root, @request, 'https://issuer.test', 'user-1',
                    @tenant, @selection, @hash, 1, @decision, 1);

            INSERT INTO orchestrator.workflow_generation_jobs
                (job_id, native_request_id, project_id, run_id, session_id, tenant_id,
                 actor_issuer, actor_id, idempotency_key, request_fingerprint, prompt,
                 prompt_sha256, expected_decision_state_version, configuration_revision,
                 accepted_selection_hash, execution_fence, runtime_instance_id,
                 registration_revision, model_selection_reference, status, execution_phase)
            VALUES (@job, @request, @project, @run, @root, @tenant,
                    'https://issuer.test', 'user-1', 'retained-native-job', @hash, 'retained',
                    @hash, 1, 1, @selection, 1, @runtime, 1, 'model-1',
                    'running', 'send-admitted');

            INSERT INTO orchestrator.project_run_cancellations
                (tenant_id, project_id, run_id, actor_issuer, actor_subject,
                 idempotency_key_hash, request_fingerprint, result)
            VALUES (@tenant, @project, @run, 'https://issuer.test', 'user-1',
                    @cancelHash, @hash, '{}'::jsonb);

            UPDATE orchestrator.workflow_generation_jobs
            SET status = 'cancelled',
                failure_code = 'workflow_generation_cancelled',
                failure_message = 'The run was cancelled.',
                updated_at = clock_timestamp()
            WHERE job_id = @job AND execution_phase = 'send-admitted';

            ALTER TABLE orchestrator.accepted_runs ENABLE TRIGGER USER;
            ALTER TABLE orchestrator.accepted_runs DISABLE TRIGGER USER;
            UPDATE orchestrator.accepted_runs
            SET execution_state = 'cancelled', execution_fence = 2
            WHERE project_id = @project AND run_id = @run;
            ALTER TABLE orchestrator.accepted_runs ENABLE TRIGGER USER;
            """, connection);
        command.Parameters.AddWithValue("project", retained.ProjectId);
        command.Parameters.AddWithValue("run", retained.RunId);
        command.Parameters.AddWithValue("root", retained.RootSessionId);
        command.Parameters.AddWithValue("tenant", retained.TenantId);
        command.Parameters.AddWithValue("decision", decisionId);
        command.Parameters.AddWithValue("request", requestId);
        command.Parameters.AddWithValue("job", jobId);
        command.Parameters.AddWithValue("runtime", runtimeInstanceId);
        command.Parameters.AddWithValue("selection", LowercaseSelectionHash);
        command.Parameters.AddWithValue("hash", new string('a', 64));
        command.Parameters.AddWithValue("cancelHash", new string('b', 64));
        await command.ExecuteNonQueryAsync();
    }

    private static async Task AssertRetainedNativeJobIsCancelledAsync(
        NpgsqlDataSource dataSource, string runId)
    {
        await using var connection = await dataSource.OpenConnectionAsync();
        await using var command = new NpgsqlCommand("""
            SELECT status, execution_phase, failure_code
            FROM orchestrator.workflow_generation_jobs
            WHERE run_id = @run;
            """, connection);
        command.Parameters.AddWithValue("run", runId);
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal("cancelled", reader.GetString(0));
        Assert.Equal("send-admitted", reader.GetString(1));
        Assert.Equal("workflow_generation_cancelled", reader.GetString(2));
    }

    private static async Task<string> ReadRetainedNativeStateAsync(
        NpgsqlDataSource dataSource, string runId)
    {
        await using var connection = await dataSource.OpenConnectionAsync();
        await using var command = new NpgsqlCommand("""
            SELECT jsonb_build_object(
                'intents', (
                    SELECT jsonb_agg(to_jsonb(i) ORDER BY intent_id)
                    FROM orchestrator.runtime_run_start_intents i WHERE i.run_id = @run),
                'leases', (
                    SELECT jsonb_agg(to_jsonb(l) ORDER BY resource_generation)
                    FROM environment.sandbox_leases l WHERE l.run_id = @run),
                'registrations', (
                    SELECT jsonb_agg(to_jsonb(v) ORDER BY v.runtime_instance_id, v.revision)
                    FROM orchestrator.runtime_registration_revisions v
                    JOIN orchestrator.runtime_registration_heads h
                      ON h.runtime_instance_id = v.runtime_instance_id
                    WHERE v.binding_json::jsonb ->> 'RunId' = @run),
                'admissions', (
                    SELECT jsonb_agg(to_jsonb(a) ORDER BY request_id)
                    FROM orchestrator.maf_root_model_turn_admissions a WHERE a.run_id = @run),
                'jobs', (
                    SELECT jsonb_agg(to_jsonb(j) ORDER BY job_id)
                    FROM orchestrator.workflow_generation_jobs j WHERE j.run_id = @run),
                'cancellations', (
                    SELECT jsonb_agg(to_jsonb(c) ORDER BY idempotency_key_hash)
                    FROM orchestrator.project_run_cancellations c WHERE c.run_id = @run)
            )::text;
            """, connection);
        command.Parameters.AddWithValue("run", runId);
        return (string)(await command.ExecuteScalarAsync())!;
    }

    private static async Task<string> ReadRetainedStateAsync(NpgsqlDataSource dataSource, string runId)
    {
        await using var connection = await dataSource.OpenConnectionAsync();
        await using var command = new NpgsqlCommand("""
            SELECT to_jsonb(i)::text, to_jsonb(l)::text
            FROM orchestrator.runtime_run_start_intents i
            JOIN environment.sandbox_leases l
              ON l.tenant_id = i.tenant_id AND l.project_id = i.project_id
             AND l.run_id = i.run_id AND l.environment_id = i.environment_id
            WHERE i.run_id = @run;
            """, connection);
        command.Parameters.AddWithValue("run", runId);
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        return $"{reader.GetString(0)}|{reader.GetString(1)}";
    }

    private sealed record RetainedSeed(
        string TenantId,
        string ProjectId,
        string RunId,
        string RootSessionId,
        string EnvironmentId,
        Guid OperationId,
        long ResourceGeneration);

    private static async Task SeedRuntimeRegistrationAsync(
        NpgsqlDataSource dataSource,
        Guid runtimeInstanceId,
        int state,
        string? tenantId = null,
        string? projectId = null,
        string? runId = null,
        string? sessionId = null,
        string? environmentId = null,
        string? acceptedSelectionHash = null,
        long? executionFence = null,
        long? lifecycleGeneration = null,
        long? leaseRevision = null,
        long? currentFencingGeneration = null,
        long? providerFencingGeneration = null)
    {
        var hash = Convert.ToHexString(
            System.Security.Cryptography.SHA256.HashData(runtimeInstanceId.ToByteArray())).ToLowerInvariant();
        var bindingJson = tenantId is null
            ? "{}"
            : JsonSerializer.Serialize(new
            {
                TenantId = tenantId,
                ProjectId = projectId,
                RunId = runId,
                SessionId = sessionId,
                EnvironmentId = environmentId,
                AcceptedSelectionHash = acceptedSelectionHash,
                ExecutionFence = executionFence,
                EnvironmentLifecycleGeneration = lifecycleGeneration,
                EnvironmentLeaseRevision = leaseRevision,
                EnvironmentCurrentFencingGeneration = currentFencingGeneration,
                EnvironmentProviderFencingGeneration = providerFencingGeneration
            });
        await using var conn = await dataSource.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand("""
            INSERT INTO orchestrator.runtime_registration_heads
                (runtime_instance_id, binding_hash, current_revision)
            VALUES (@id, @hash, 1);

            INSERT INTO orchestrator.runtime_registration_revisions
                (runtime_instance_id, revision, binding_json, binding_hash, state, expires_at, recorded_at)
            VALUES (@id, 1, @bindingJson, @hash, @state, clock_timestamp() + interval '1 hour', clock_timestamp());
            """, conn);
        cmd.Parameters.AddWithValue("id", runtimeInstanceId);
        cmd.Parameters.AddWithValue("hash", hash);
        cmd.Parameters.AddWithValue("bindingJson", bindingJson);
        cmd.Parameters.AddWithValue("state", state);
        await cmd.ExecuteNonQueryAsync();
    }

    private static async Task SeedEnvironmentOwnerAsync(
        NpgsqlDataSource dataSource,
        string tenantId,
        string projectId,
        string runId,
        string environmentId,
        string state)
    {
        await using var conn = await dataSource.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand("""
            INSERT INTO environment.owners
                (tenant_id, project_id, run_id, environment_id, lifecycle_generation, state, updated_at)
            VALUES (@tenant, @project, @run, @envId, 1, @state, clock_timestamp())
            ON CONFLICT DO NOTHING;
            """, conn);
        cmd.Parameters.AddWithValue("tenant", tenantId);
        cmd.Parameters.AddWithValue("project", projectId);
        cmd.Parameters.AddWithValue("run", runId);
        cmd.Parameters.AddWithValue("envId", environmentId);
        cmd.Parameters.AddWithValue("state", state);
        await cmd.ExecuteNonQueryAsync();
    }

    private static async Task SeedEnvironmentLeaseAsync(
        NpgsqlDataSource dataSource,
        string tenantId,
        string projectId,
        string runId,
        string environmentId,
        Guid operationId,
        string leaseState,
        long resourceGeneration,
        bool isCurrent = true,
        string ownerState = "Active",
        string? provisionIdempotencyKey = null,
        long leaseRevision = 1)
    {
        await SeedEnvironmentOwnerAsync(dataSource, tenantId, projectId, runId, environmentId, ownerState);
        var fp = new string('d', 64);
        var now = DateTimeOffset.UtcNow;
        var resourceJson = leaseState == "Active" ? "{\"claim\":\"c1\"}" : null;
        var terminalJson = leaseState is "Releasing" or "Released" or "Failed" ? "{\"reason\":\"done\"}" : null;
        var retirementReason = leaseState is "Releasing" or "Released" ? "Finished" : null;
        var releaseKey = leaseState is "Releasing" or "Released" ? "rel-1" : null;
        var retirementFp = leaseState is "Releasing" or "Released" ? fp : null;
        var expiresAt = leaseState is "Released" or "Failed" ? (DateTimeOffset?)null : now.AddMinutes(5);

        await using var conn = await dataSource.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand("""
            INSERT INTO environment.sandbox_leases
                (tenant_id, project_id, run_id, environment_id, lifecycle_generation,
                 resource_generation, provider_fencing_generation, current_fencing_generation,
                 operation_id, provision_idempotency_key, request_fingerprint, provider_id,
                 adapter_version, options_schema_version, options_revision, options_snapshot_json,
                 selection_snapshot_json, provider_request_json, lease_state, resource_json,
                 retirement_reason, terminal_evidence_json, release_idempotency_key,
                 retirement_fingerprint, is_current, created_at, updated_at,
                 lease_revision, lease_expires_at)
            VALUES (@tenant, @project, @run, @envId, 1,
                    @resGen, 1, 1, @opId, @provKey, @fp, 'agent-sandbox',
                    '1.0.0', 2, 'rev-1', '{}'::jsonb, '{}'::jsonb, '{}'::jsonb,
                    @leaseState, @resourceJson, @retReason, @termJson, @relKey, @retFp,
                    @isCurrent, @now, @now, @leaseRev, @expiresAt);
            """, conn);
        cmd.Parameters.AddWithValue("tenant", tenantId);
        cmd.Parameters.AddWithValue("project", projectId);
        cmd.Parameters.AddWithValue("run", runId);
        cmd.Parameters.AddWithValue("envId", environmentId);
        cmd.Parameters.AddWithValue("resGen", resourceGeneration);
        cmd.Parameters.AddWithValue("opId", operationId);
        cmd.Parameters.AddWithValue("provKey", provisionIdempotencyKey ?? $"coordinator-start-{new string('0', 64)}:sandbox:{operationId:N}");
        cmd.Parameters.AddWithValue("fp", fp);
        cmd.Parameters.AddWithValue("leaseState", leaseState);
        cmd.Parameters.AddWithValue("resourceJson", NpgsqlDbType.Jsonb, (object?)resourceJson ?? DBNull.Value);
        cmd.Parameters.AddWithValue("retReason", NpgsqlDbType.Varchar, (object?)retirementReason ?? DBNull.Value);
        cmd.Parameters.AddWithValue("termJson", NpgsqlDbType.Jsonb, (object?)terminalJson ?? DBNull.Value);
        cmd.Parameters.AddWithValue("relKey", NpgsqlDbType.Varchar, (object?)releaseKey ?? DBNull.Value);
        cmd.Parameters.AddWithValue("retFp", NpgsqlDbType.Varchar, (object?)retirementFp ?? DBNull.Value);
        cmd.Parameters.AddWithValue("isCurrent", isCurrent);
        cmd.Parameters.AddWithValue("now", now);
        cmd.Parameters.AddWithValue("leaseRev", leaseRevision);
        cmd.Parameters.AddWithValue("expiresAt", NpgsqlDbType.TimestampTz, (object?)expiresAt ?? DBNull.Value);
        await cmd.ExecuteNonQueryAsync();
    }
}
