using Agentweaver.Abstractions;
using Agentweaver.Environment;
using Agentweaver.Providers.Sandbox.AgentSandbox;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;

namespace Agentweaver.Environment.Tests;

public sealed class EnvironmentEgressAuditPostgresTests(EnvironmentPostgresFixture database)
    : IClassFixture<EnvironmentPostgresFixture>
{
    [Fact]
    public async Task OwnerAndFlowsPersistAcrossLifecycleReleaseAndUnknownOwnersAreKept()
    {
        var owner = NewOwner();
        var audit = new EnvironmentEgressAuditStore(database.DataSource);
        var fingerprint = await audit.RegisterOwnerAsync(owner, CancellationToken.None);
        Assert.Equal(AgentSandboxProvider.GetOwnerFingerprint(owner), fingerprint);
        Assert.Equal(fingerprint, await audit.RegisterOwnerAsync(owner, CancellationToken.None));

        var lifecycle = database.CreateStore();
        await lifecycle.TransitionAsync(
            new(owner, 0, EnvironmentLifecycleState.Active, "audit-register"),
            CancellationToken.None);
        await lifecycle.TransitionAsync(
            new(owner, 1, EnvironmentLifecycleState.Released, "audit-release"),
            CancellationToken.None);

        var lateFlow = Flow(fingerprint, "late.example");
        var attributed = await audit.AppendFlowAsync(lateFlow, CancellationToken.None);
        Assert.True(attributed.Attributed);
        Assert.NotEmpty(attributed.FlowId);
        var retry = await audit.AppendFlowAsync(lateFlow with
        {
            FirstSeen = lateFlow.FirstSeen.ToUniversalTime(),
            LastSeen = lateFlow.LastSeen.ToUniversalTime()
        }, CancellationToken.None);
        Assert.Equal(attributed.FlowId, retry.FlowId);

        var unknown = Flow("unregistered-workload", "unknown.example");
        var unattributed = await audit.AppendFlowAsync(unknown, CancellationToken.None);
        Assert.False(unattributed.Attributed);

        await using var verify = await database.DataSource.OpenConnectionAsync();
        await using var command = new NpgsqlCommand(
            """
            SELECT
                (SELECT count(*) FROM environment.sandbox_owner_mappings
                 WHERE owner_fingerprint = @fingerprint AND tenant_id = @tenant_id
                   AND project_id = @project_id AND run_id = @run_id AND environment_id = @environment_id),
                (SELECT count(*) FROM environment.sandbox_egress_flows_attributed
                 WHERE flow_id = @attributed_id AND owner_fingerprint = @fingerprint),
                (SELECT count(*) FROM environment.sandbox_egress_flows_unattributed
                 WHERE flow_id = @unattributed_id AND workload_ref = 'unregistered-workload'),
                (SELECT first_seen FROM environment.sandbox_egress_flows_attributed
                 WHERE flow_id = @attributed_id)
            """,
            verify);
        command.Parameters.AddWithValue("fingerprint", fingerprint);
        command.Parameters.AddWithValue("tenant_id", owner.TenantId);
        command.Parameters.AddWithValue("project_id", owner.ProjectId);
        command.Parameters.AddWithValue("run_id", owner.RunId);
        command.Parameters.AddWithValue("environment_id", owner.EnvironmentId);
        command.Parameters.AddWithValue("attributed_id", attributed.FlowId);
        command.Parameters.AddWithValue("unattributed_id", unattributed.FlowId);
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal(1L, reader.GetInt64(0));
        Assert.Equal(1L, reader.GetInt64(1));
        Assert.Equal(1L, reader.GetInt64(2));
        Assert.Equal(TimeSpan.Zero, reader.GetFieldValue<DateTimeOffset>(3).Offset);
    }

    [Fact]
    public async Task OwnerFingerprintConflictFailsInsteadOfChangingTheMapping()
    {
        var owner = NewOwner();
        var fingerprint = AgentSandboxProvider.GetOwnerFingerprint(owner);
        await using (var insert = database.DataSource.CreateCommand(
            """
            INSERT INTO environment.sandbox_owner_mappings
                (owner_fingerprint, tenant_id, project_id, run_id, environment_id)
            VALUES
                (@fingerprint, 'other-tenant', 'other-project', 'other-run', 'other-environment')
            """))
        {
            insert.Parameters.AddWithValue("fingerprint", fingerprint);
            await insert.ExecuteNonQueryAsync();
        }

        var conflict = await Assert.ThrowsAsync<EnvironmentEgressAuditConflictException>(() =>
            new EnvironmentEgressAuditStore(database.DataSource)
                .RegisterOwnerAsync(owner, CancellationToken.None));

        Assert.Contains("already bound", conflict.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FlowReplayAfterOwnerRegistrationDoesNotDuplicateAcrossAuditTables()
    {
        var owner = NewOwner();
        var fingerprint = AgentSandboxProvider.GetOwnerFingerprint(owner);
        var audit = new EnvironmentEgressAuditStore(database.DataSource);
        var flow = Flow(fingerprint, "late-owner.example");

        var first = await audit.AppendFlowAsync(flow, CancellationToken.None);
        Assert.False(first.Attributed);
        await audit.RegisterOwnerAsync(owner, CancellationToken.None);

        var retry = await audit.AppendFlowAsync(flow, CancellationToken.None);
        Assert.Equal(first.FlowId, retry.FlowId);
        Assert.False(retry.Attributed);

        await using var command = database.DataSource.CreateCommand(
            """
            SELECT
                (SELECT count(*) FROM environment.sandbox_egress_flows_attributed
                 WHERE flow_id = @flow_id),
                (SELECT count(*) FROM environment.sandbox_egress_flows_unattributed
                 WHERE flow_id = @flow_id)
            """);
        command.Parameters.AddWithValue("flow_id", first.FlowId);
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal(0L, reader.GetInt64(0));
        Assert.Equal(1L, reader.GetInt64(1));
    }

    [Fact]
    public async Task FailedFlowWriteLeavesNoRecordAndCanRetryTheSameFlow()
    {
        var audit = new EnvironmentEgressAuditStore(database.DataSource);
        var flow = Flow("unregistered-workload", "retry-after-failure.example");
        await using (var setup = await database.DataSource.OpenConnectionAsync())
        await using (var command = new NpgsqlCommand(
            """
            CREATE OR REPLACE FUNCTION environment.fail_test_egress_flow_insert()
            RETURNS trigger
            LANGUAGE plpgsql
            AS $function$
            BEGIN
                RAISE EXCEPTION 'injected egress audit failure';
            END
            $function$;
            CREATE TRIGGER fail_test_egress_flow_insert
            BEFORE INSERT ON environment.sandbox_egress_flows_unattributed
            FOR EACH ROW EXECUTE FUNCTION environment.fail_test_egress_flow_insert()
            """,
            setup))
        {
            await command.ExecuteNonQueryAsync();
        }

        try
        {
            var failure = await Assert.ThrowsAsync<PostgresException>(() =>
                audit.AppendFlowAsync(flow, CancellationToken.None));
            Assert.Contains("injected egress audit failure", failure.MessageText, StringComparison.Ordinal);
        }
        finally
        {
            await using var cleanup = await database.DataSource.OpenConnectionAsync();
            await using var command = new NpgsqlCommand(
                """
                DROP TRIGGER IF EXISTS fail_test_egress_flow_insert
                    ON environment.sandbox_egress_flows_unattributed;
                DROP FUNCTION IF EXISTS environment.fail_test_egress_flow_insert()
                """,
                cleanup);
            await command.ExecuteNonQueryAsync();
        }

        await using (var verifyFailure = await database.DataSource.OpenConnectionAsync())
        await using (var verifyFailureCommand = new NpgsqlCommand(
            """
            SELECT count(*)
            FROM environment.sandbox_egress_flows_unattributed
            WHERE host = @host
            """,
            verifyFailure))
        {
            verifyFailureCommand.Parameters.AddWithValue("host", flow.Host!);
            Assert.Equal(0L, (long)(await verifyFailureCommand.ExecuteScalarAsync())!);
        }

        var retry = await audit.AppendFlowAsync(flow, CancellationToken.None);
        Assert.False(retry.Attributed);

        await using var verify = await database.DataSource.OpenConnectionAsync();
        await using var verifyCommand = new NpgsqlCommand(
            """
            SELECT count(*)
            FROM environment.sandbox_egress_flows_unattributed
            WHERE flow_id = @flow_id
            """,
            verify);
        verifyCommand.Parameters.AddWithValue("flow_id", retry.FlowId);
        Assert.Equal(1L, (long)(await verifyCommand.ExecuteScalarAsync())!);
    }

    [Fact]
    public async Task FirstBatchFailureKeepsTheInitialWindowWhenTimeAdvances()
    {
        var audit = new EnvironmentEgressAuditStore(database.DataSource);
        var sourceId = "aks-test:" + Guid.NewGuid().ToString("N");
        var firstQueryTime = DateTimeOffset.UtcNow;
        var state = await audit.GetOrBeginIngestionScanAsync(
            sourceId, firstQueryTime, CancellationToken.None);
        var flow = Flow("unregistered-workload", "first-batch-retry.example") with
        {
            FirstSeen = state.ScanStart.AddSeconds(1),
            LastSeen = state.ScanStart.AddSeconds(1),
        };
        var cursor = new EnvironmentEgressIngestionCursor(flow.FirstSeen, "0001");
        var batch = new ContainerNetworkLogBatch(cursor, [new(cursor, flow)], IsFinalPage: true);

        await using (var setup = await database.DataSource.OpenConnectionAsync())
        await using (var command = new NpgsqlCommand(
            """
            CREATE OR REPLACE FUNCTION environment.fail_test_egress_cursor_update()
            RETURNS trigger
            LANGUAGE plpgsql
            AS $function$
            BEGIN
                RAISE EXCEPTION 'injected cursor failure';
            END
            $function$;
            CREATE TRIGGER fail_test_egress_cursor_update
            BEFORE UPDATE ON environment.sandbox_egress_ingestion_cursors
            FOR EACH ROW EXECUTE FUNCTION environment.fail_test_egress_cursor_update()
            """,
            setup))
        {
            await command.ExecuteNonQueryAsync();
        }

        try
        {
            var failure = await Assert.ThrowsAsync<PostgresException>(() =>
                audit.ImportBatchAsync(sourceId, state, batch, CancellationToken.None));
            Assert.Contains("injected cursor failure", failure.MessageText, StringComparison.Ordinal);
        }
        finally
        {
            await using var cleanup = await database.DataSource.OpenConnectionAsync();
            await using var command = new NpgsqlCommand(
                """
                DROP TRIGGER IF EXISTS fail_test_egress_cursor_update
                    ON environment.sandbox_egress_ingestion_cursors;
                DROP FUNCTION IF EXISTS environment.fail_test_egress_cursor_update()
                """,
                cleanup);
            await command.ExecuteNonQueryAsync();
        }

        var afterFailure = await audit.GetOrBeginIngestionScanAsync(
            sourceId, firstQueryTime.AddHours(1), CancellationToken.None);
        Assert.Equal(state, afterFailure);
        await using (var verifyFailure = database.DataSource.CreateCommand(
            "SELECT count(*) FROM environment.sandbox_egress_flows_unattributed WHERE host = @host"))
        {
            verifyFailure.Parameters.AddWithValue("host", flow.Host!);
            Assert.Equal(0L, (long)(await verifyFailure.ExecuteScalarAsync())!);
        }

        await audit.ImportBatchAsync(sourceId, afterFailure, batch, CancellationToken.None);
        await using var verify = database.DataSource.CreateCommand(
            "SELECT count(*) FROM environment.sandbox_egress_flows_unattributed WHERE host = @host");
        verify.Parameters.AddWithValue("host", flow.Host!);
        Assert.Equal(1L, (long)(await verify.ExecuteScalarAsync())!);
    }

    [Fact]
    public async Task PagedImportRollsBackASecondPageAndLateReplayAdvancesFromTheFixedScanEnd()
    {
        var audit = new EnvironmentEgressAuditStore(database.DataSource);
        var sourceId = "aks-paged:" + Guid.NewGuid().ToString("N");
        var now = DateTimeOffset.UtcNow;
        var state = await audit.GetOrBeginIngestionScanAsync(sourceId, now, CancellationToken.None);
        var pageOneCursor = new EnvironmentEgressIngestionCursor(state.ScanStart.AddMinutes(1), "0001");
        var pageOneFlow = Flow("unregistered-workload", "page-one.example") with
        {
            FirstSeen = pageOneCursor.TimeGenerated,
            LastSeen = pageOneCursor.TimeGenerated,
        };
        await audit.ImportBatchAsync(
            sourceId,
            state,
            new(pageOneCursor, [new(pageOneCursor, pageOneFlow)], IsFinalPage: false),
            CancellationToken.None);

        var pageOneState = await audit.GetOrBeginIngestionScanAsync(
            sourceId, now.AddMinutes(1), CancellationToken.None);
        Assert.Equal(pageOneCursor, pageOneState.PageCursor);
        Assert.True(pageOneState.ScanActive);

        var pageTwoCursor = new EnvironmentEgressIngestionCursor(state.ScanStart.AddMinutes(2), "0002");
        var pageTwoFlow = Flow("unregistered-workload", "page-two.example") with
        {
            FirstSeen = pageTwoCursor.TimeGenerated,
            LastSeen = pageTwoCursor.TimeGenerated,
        };
        var pageTwo = new ContainerNetworkLogBatch(
            pageTwoCursor, [new(pageTwoCursor, pageTwoFlow)], IsFinalPage: true);
        await using (var setup = await database.DataSource.OpenConnectionAsync())
        await using (var command = new NpgsqlCommand(
            """
            CREATE OR REPLACE FUNCTION environment.fail_test_second_page()
            RETURNS trigger LANGUAGE plpgsql AS $function$
            BEGIN
                RAISE EXCEPTION 'injected second-page failure';
            END
            $function$;
            CREATE TRIGGER fail_test_second_page
            BEFORE UPDATE ON environment.sandbox_egress_ingestion_cursors
            FOR EACH ROW EXECUTE FUNCTION environment.fail_test_second_page()
            """,
            setup))
            await command.ExecuteNonQueryAsync();
        try
        {
            await Assert.ThrowsAsync<PostgresException>(() =>
                audit.ImportBatchAsync(sourceId, pageOneState, pageTwo, CancellationToken.None));
        }
        finally
        {
            await using var cleanup = database.DataSource.CreateCommand(
                """
                DROP TRIGGER fail_test_second_page
                    ON environment.sandbox_egress_ingestion_cursors;
                DROP FUNCTION environment.fail_test_second_page()
                """);
            await cleanup.ExecuteNonQueryAsync();
        }

        var afterFailure = await audit.GetOrBeginIngestionScanAsync(
            sourceId, now.AddMinutes(2), CancellationToken.None);
        Assert.Equal(pageOneState, afterFailure);
        await audit.ImportBatchAsync(sourceId, afterFailure, pageTwo, CancellationToken.None);

        var replay = await audit.GetOrBeginIngestionScanAsync(
            sourceId, now.AddHours(1), CancellationToken.None);
        Assert.Equal(state.ScanEnd.Subtract(EnvironmentEgressIngestionOptions.ReplayWindow),
            replay.ScanStart);
        Assert.Null(replay.PageCursor);
        var lateCursor = new EnvironmentEgressIngestionCursor(
            pageOneCursor.TimeGenerated.Subtract(TimeSpan.FromSeconds(1)), "late-0001");
        var lateFlow = Flow("unregistered-workload", "late-replay.example") with
        {
            FirstSeen = lateCursor.TimeGenerated,
            LastSeen = lateCursor.TimeGenerated,
        };
        await audit.ImportBatchAsync(
            sourceId,
            replay,
            new(lateCursor, [new(lateCursor, lateFlow)], IsFinalPage: true),
            CancellationToken.None);

        await using var verify = database.DataSource.CreateCommand(
            """
            SELECT count(*)
            FROM environment.sandbox_egress_flows_unattributed
            WHERE host = ANY (@hosts)
            """);
        verify.Parameters.AddWithValue(
            "hosts",
            new[] { pageOneFlow.Host!, pageTwoFlow.Host!, lateFlow.Host! });
        Assert.Equal(3L, (long)(await verify.ExecuteScalarAsync())!);
    }

    [Fact]
    public async Task AuditMigrationRollsBackAndReappliesOnPostgres()
    {
        var options = new DbContextOptionsBuilder<EnvironmentDbContext>()
            .UseNpgsql(database.DataSource, npgsql => npgsql.MigrationsHistoryTable(
                "__ef_migrations_history",
                EnvironmentDbContext.Schema))
            .Options;

        try
        {
            await using (var context = new EnvironmentDbContext(options))
                await context.GetService<IMigrator>()
                    .MigrateAsync("20261117145425_PlatformEgressApplyReservations");
            Assert.False(await AuditTablesExistAsync(database.DataSource));

            await using (var context = new EnvironmentDbContext(options))
                await context.GetService<IMigrator>().MigrateAsync();
            Assert.True(await AuditTablesExistAsync(database.DataSource));
        }
        finally
        {
            await using var context = new EnvironmentDbContext(options);
            await context.GetService<IMigrator>().MigrateAsync();
        }
    }

    private static async Task<bool> AuditTablesExistAsync(NpgsqlDataSource dataSource)
    {
        await using var command = dataSource.CreateCommand(
            """
            SELECT to_regclass('environment.sandbox_owner_mappings') IS NOT NULL
               AND to_regclass('environment.sandbox_egress_flows_attributed') IS NOT NULL
               AND to_regclass('environment.sandbox_egress_flows_unattributed') IS NOT NULL
               AND to_regclass('environment.sandbox_egress_ingestion_cursors') IS NOT NULL
            """);
        return (bool)(await command.ExecuteScalarAsync())!;
    }

    private static EnvironmentOwnerIdentity NewOwner()
    {
        var id = Guid.NewGuid().ToString("N");
        return new("tenant-" + id, "project-" + id, "run-" + id, "environment-" + id);
    }

    private static EgressFlowObservation Flow(string? workloadRef, string host)
    {
        var time = DateTimeOffset.UtcNow.AddMinutes(-5).ToOffset(TimeSpan.FromHours(2));
        return new(host, null, 443, EgressFlowVerdict.Allowed, time, time, 1, workloadRef);
    }
}
