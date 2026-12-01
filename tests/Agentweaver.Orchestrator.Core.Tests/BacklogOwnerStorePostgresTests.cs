using System.Collections.Immutable;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using Agentweaver.Abstractions;
using Agentweaver.Orchestrator;
using Agentweaver.Orchestrator.Core;
using Agentweaver.Providers;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using NpgsqlTypes;
using Xunit;

namespace Agentweaver.Orchestrator.Core.Tests;

[Collection("Coordination PostgreSQL")]
public sealed class BacklogOwnerStorePostgresTests : IAsyncLifetime
{
    private readonly CoordinationPostgresFixture _fixture;
    private readonly string _schema = "backlog_" + Guid.NewGuid().ToString("N");
    private readonly CoordinationActor _actor = new(
        "https://identity.example/", Guid.NewGuid().ToString("D"));
    private BacklogOwnerStore _backlog = null!;
    private CoordinationOwnerStore _coordination = null!;
    private CoordinatorDecisionOwnerStore _decisions = null!;
    private CoordinatorRunSelectionContextStore _runSelectionContexts = null!;
    private NoPrerequisitesEvidenceReader _evidence = null!;

    public BacklogOwnerStorePostgresTests(CoordinationPostgresFixture fixture) =>
        _fixture = fixture;

    public async Task InitializeAsync()
    {
        await CoordinationOwnerMigrator.MigrateAsync(_fixture.DataSource, _schema);
        await CoordinationOwnerMigrator.VerifyAsync(_fixture.DataSource, _schema);

        var catalog = ProviderCatalog.Create([], [], []).Value!;
        var resolver = new ProviderResolver(catalog);
        _runSelectionContexts = new CoordinatorRunSelectionContextStore(
            _fixture.DataSource, _schema, catalog, resolver, []);
        _decisions = new CoordinatorDecisionOwnerStore(
            _fixture.DataSource, _schema, _runSelectionContexts, TimeProvider.System);
        _coordination = new CoordinationOwnerStore(
            _fixture.DataSource, _schema, TimeProvider.System, _decisions);
        _backlog = new BacklogOwnerStore(_fixture.DataSource, _schema);
        _evidence = new NoPrerequisitesEvidenceReader();
    }

    public async Task DisposeAsync()
    {
        await using var connection = await _fixture.DataSource.OpenConnectionAsync();
        await using var command = new NpgsqlCommand(
            $"DROP SCHEMA IF EXISTS \"{_schema}\" CASCADE", connection);
        await command.ExecuteNonQueryAsync();
    }

    [Fact]
    public async Task ProjectContentSurvivesRestartAndConcurrentIssueImportsHaveOneWinner()
    {
        var content = new BacklogTaskContent("Issue title", "Issue body",
            RepositoryIssue: new("github", new("Owner", "Repo"), 1915));
        var contenders = await Task.WhenAll(
            _backlog.AddTaskAsync(TaskRef("import-a"), content, 0, CancellationToken.None),
            _backlog.AddTaskAsync(TaskRef("import-b"), content, 0, CancellationToken.None));
        Assert.Single(contenders, result => result.IsSuccess);
        Assert.Single(contenders, result => !result.IsSuccess);
        var restarted = new BacklogOwnerStore(_fixture.DataSource, _schema);
        var graph = (await restarted.ReadGraphAsync("backlog-project", CancellationToken.None)).Value!;
        var task = Assert.Single(graph.Tasks);
        Assert.Equal("Issue title", task.Title);
        Assert.Equal("Issue body", task.Description);
        Assert.Equal("owner/repo", task.RepositoryIssue!.Repository.FullName);
        var duplicate = await restarted.AddTaskAsync(TaskRef("duplicate"), content,
            graph.Revision, CancellationToken.None);
        Assert.Contains(duplicate.Issues, issue => issue.Code == BacklogIssueCode.DuplicateRepositoryIssue);
        var closed = await restarted.SetTaskContentAsync(task.Reference,
            content with { Lifecycle = BacklogTaskLifecycle.Closed },
            graph.Revision, task.Revision, CancellationToken.None);
        Assert.True(closed.IsSuccess);
        var stale = await restarted.SetTaskContentAsync(task.Reference, content,
            graph.Revision, task.Revision, CancellationToken.None);
        Assert.Contains(stale.Issues, issue => issue.Code == BacklogIssueCode.StaleGraphRevision);
        var noOp = await restarted.SetTaskContentAsync(task.Reference,
            content with { Lifecycle = BacklogTaskLifecycle.Closed },
            closed.Value!.Revision, task.Revision + 1, CancellationToken.None);
        Assert.True(noOp.IsSuccess);
        Assert.Equal(closed.Value.Revision, noOp.Value!.Revision);
        Assert.Equal(0, await ReadCountAsync("accepted_runs", "project_id = 'backlog-project'"));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task RevocationDuringProjectCaptureRollsBackTaskAndGraph(int failOnCheck)
    {
        var checks = 0;
        await Assert.ThrowsAsync<CoordinationException>(() => _backlog.AddTaskAsync(
            TaskRef("revoked-capture"), new BacklogTaskContent("Title"), 0, CancellationToken.None,
            _ => ++checks == failOnCheck
                ? Task.FromException(new CoordinationException("backlog_project_permission_denied", 403))
                : Task.CompletedTask));
        var graph = (await _backlog.ReadGraphAsync("backlog-project", CancellationToken.None)).Value!;
        Assert.Equal(0, graph.Revision);
        Assert.Empty(graph.Tasks);
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(2, false)]
    [InlineData(2, true)]
    public async Task RevocationDuringRunTaskCreationRollsBackTaskAndGraph(
        int failOnCheck,
        bool createProject)
    {
        var projectId = createProject ? "backlog-new-project" : "backlog-project";
        var task = new BacklogTaskReference(projectId, "revoked-run-task");
        var before = createProject ? null : await AddTaskAsync(TaskRef("run-task-baseline"));
        var expectedRevision = before?.Revision ?? 0;
        var checks = 0;

        var exception = await Assert.ThrowsAsync<CoordinationException>(() => _backlog.AddTaskAsync(
            task,
            expectedRevision,
            CancellationToken.None,
            _ => ++checks == failOnCheck
                ? Task.FromException(new CoordinationException("run_selection_permission_denied", 403))
                : Task.CompletedTask));

        Assert.Equal("run_selection_permission_denied", exception.Code);
        Assert.Equal(403, exception.StatusCode);
        Assert.Equal(failOnCheck, checks);

        var persisted = await new BacklogOwnerStore(_fixture.DataSource, _schema)
            .ReadGraphAsync(projectId, CancellationToken.None);
        Assert.True(persisted.IsSuccess);
        Assert.DoesNotContain(persisted.Value!.Tasks, item => item.Reference == task);
        if (before is null)
        {
            Assert.Equal(0, persisted.Value.Revision);
            Assert.Empty(persisted.Value.Tasks);
            Assert.Empty(persisted.Value.Dependencies);
            Assert.Equal(0, await ReadCountAsync("backlog_projects", $"project_id = '{projectId}'"));
        }
        else
        {
            Assert.Equal(before.Revision, persisted.Value.Revision);
            Assert.Equal(before.Tasks.ToArray(), persisted.Value.Tasks.ToArray());
            Assert.Equal(before.Dependencies.ToArray(), persisted.Value.Dependencies.ToArray());
        }
    }

    [Theory]
    [InlineData(false, 403, "run_selection_permission_denied")]
    [InlineData(true, 409, "coordinator_selection_stale")]
    public async Task RunScopedAddTaskRechecksAuthorityAfterGraphLockWait(
        bool changeSelection,
        int expectedStatusCode,
        string expectedError)
    {
        var before = await AddTaskAsync(TaskRef("run-task-lock-baseline"));
        var runId = Guid.NewGuid().ToString("D");
        var handler = new BacklogRunSelectionAuthorityHandler(_actor, before.ProjectId, runId);
        using var projectsHttp = new HttpClient(handler);
        var options = BacklogRouteOptions();
        var projects = new ProjectsRunSelectionClient(projectsHttp, options, new NoSnapshotResolver());

        await using var blockerConnection = await _fixture.DataSource.OpenConnectionAsync();
        await using var blockerTransaction = await blockerConnection.BeginTransactionAsync();
        await using (var block = new NpgsqlCommand(
            $"SELECT project_id FROM \"{_schema}\".backlog_projects WHERE project_id = @project FOR UPDATE",
            blockerConnection,
            blockerTransaction))
        {
            block.Parameters.AddWithValue("project", NpgsqlTypes.NpgsqlDbType.Varchar, before.ProjectId);
            Assert.Equal(before.ProjectId, await block.ExecuteScalarAsync());
        }

        var responseTask = InvokeRunBacklogAddTaskRouteAsync(
            runId, "run-task-after-revocation", before.Revision, options, projects);
        if (!await WaitForBacklogGraphLockWaitAsync(blockerConnection.ProcessID, responseTask))
        {
            await blockerTransaction.RollbackAsync();
            var early = await responseTask.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Fail($"The mapped add-task route did not wait for the graph lock; it returned HTTP {early.StatusCode}.");
        }

        if (changeSelection)
            handler.ChangeSelection();
        else
            handler.RevokePermission();
        await blockerTransaction.CommitAsync();

        var response = await responseTask.WaitAsync(TimeSpan.FromSeconds(10));
        AssertEndpointError(response, expectedStatusCode, expectedError);

        var freshStore = new BacklogOwnerStore(_fixture.DataSource, _schema);
        var persisted = (await freshStore.ReadGraphAsync(before.ProjectId, CancellationToken.None)).Value!;
        AssertSameGraph(before, persisted);
        Assert.DoesNotContain(persisted.Tasks, item => item.Reference.TaskId == "run-task-after-revocation");

        if (!changeSelection)
        {
            handler.RestoreAuthority();
            var refreshed = (await freshStore.ReadGraphAsync(before.ProjectId, CancellationToken.None)).Value!;
            var retry = await InvokeRunBacklogAddTaskRouteAsync(
                runId, "run-task-after-revocation", refreshed.Revision, options, projects);
            Assert.Equal(StatusCodes.Status200OK, retry.StatusCode);

            var created = (await freshStore.ReadGraphAsync(before.ProjectId, CancellationToken.None)).Value!;
            Assert.Equal(refreshed.Revision + 1, created.Revision);
            var task = Assert.Single(created.Tasks, item =>
                item.Reference.TaskId == "run-task-after-revocation");
            AssertDefaultTaskShape(task, "run-task-after-revocation",
                before.ProjectId, refreshed.Tasks.Max(item => item.Position) + 1);
        }
    }

    [Fact]
    public async Task RunScopedAddTaskSucceedsWithStableAuthorityAndKeepsDefaultTaskShape()
    {
        var before = await AddTaskAsync(TaskRef("run-task-success-baseline"));
        var runId = Guid.NewGuid().ToString("D");
        var handler = new BacklogRunSelectionAuthorityHandler(_actor, before.ProjectId, runId);
        using var projectsHttp = new HttpClient(handler);
        var options = BacklogRouteOptions();
        var projects = new ProjectsRunSelectionClient(projectsHttp, options, new NoSnapshotResolver());

        var response = await InvokeRunBacklogAddTaskRouteAsync(
            runId, "run-task-success", before.Revision, options, projects);

        Assert.Equal(StatusCodes.Status200OK, response.StatusCode);
        using var responseJson = JsonDocument.Parse(response.Body);
        Assert.Equal(before.Revision + 1, responseJson.RootElement.GetProperty("revision").GetInt64());
        Assert.Equal(2, responseJson.RootElement.GetProperty("tasks").GetArrayLength());
        var persisted = (await new BacklogOwnerStore(_fixture.DataSource, _schema)
            .ReadGraphAsync(before.ProjectId, CancellationToken.None)).Value!;
        Assert.Equal(before.Revision + 1, persisted.Revision);
        var task = Assert.Single(persisted.Tasks, item => item.Reference.TaskId == "run-task-success");
        AssertDefaultTaskShape(task, "run-task-success",
            before.ProjectId, before.Tasks.Max(item => item.Position) + 1);
    }

    [Fact]
    public async Task ProjectStateArchiveAndDependencyWritesRecheckAuthorityInsideTheirTransactions()
    {
        var task = TaskRef("project-mutation");
        var prerequisite = TaskRef("project-prerequisite");
        var graph = await AddTaskAsync(task);
        graph = (await _backlog.AddTaskAsync(
            prerequisite, graph.Revision, CancellationToken.None)).Value!;

        async Task AssertRollback(
            Func<Func<CancellationToken, Task>, Task> mutation,
            int failOnCheck)
        {
            var checks = 0;
            await Assert.ThrowsAsync<CoordinationException>(() => mutation(token =>
                ++checks == failOnCheck
                    ? Task.FromException(new CoordinationException("backlog_project_permission_denied", 403))
                    : Task.CompletedTask));
            Assert.Equal(failOnCheck, checks);
        }

        await AssertRollback(
            revalidate => _backlog.SetTaskStateAsync(
                task, BacklogTaskState.Ready, graph.Revision, 0, CancellationToken.None, revalidate),
            failOnCheck: 1);
        await AssertRollback(
            revalidate => _backlog.ArchiveTaskAsync(
                task, graph.Revision, 0, CancellationToken.None, revalidate),
            failOnCheck: 2);
        await AssertRollback(
            revalidate => _backlog.AddDependencyAsync(
                task, prerequisite, graph.Revision, CancellationToken.None, revalidate),
            failOnCheck: 2);

        var added = await _backlog.AddDependencyAsync(
            task, prerequisite, graph.Revision, CancellationToken.None);
        Assert.True(added.IsSuccess);
        await AssertRollback(
            revalidate => _backlog.RemoveDependencyAsync(
                task, prerequisite, added.Value!.Revision, CancellationToken.None, revalidate),
            failOnCheck: 2);

        var persisted = (await _backlog.ReadGraphAsync(task.ProjectId, CancellationToken.None)).Value!;
        Assert.Equal(added.Value!.Revision, persisted.Revision);
        Assert.Equal(BacklogTaskState.Backlog,
            persisted.Tasks.Single(item => item.Reference == task).State);
        Assert.False(persisted.Tasks.Single(item => item.Reference == task).IsArchived);
        Assert.Single(persisted.Dependencies);
    }

    [Fact]
    public async Task QueueOrderBatchReadyAndDeletionPersistAtomically()
    {
        var graph = await AddTaskAsync(TaskRef("first"));
        graph = (await _backlog.AddTaskAsync(TaskRef("second"), graph.Revision, CancellationToken.None)).Value!;
        graph = (await _backlog.AddTaskAsync(TaskRef("third"), graph.Revision, CancellationToken.None)).Value!;

        graph = (await _backlog.SetTaskPositionAsync(
            TaskRef("second"), BacklogTaskState.Backlog, 0, graph.Revision, 0,
            CancellationToken.None)).Value!;
        Assert.Equal(["second", "first", "third"],
            graph.Tasks.Select(task => task.Reference.TaskId));

        graph = (await _backlog.SetAllEligibleTasksReadyAsync(
            "backlog-project", graph.Revision, CancellationToken.None)).Value!;
        Assert.All(graph.Tasks, task => Assert.Equal(BacklogTaskState.Ready, task.State));
        Assert.Equal(["second", "first", "third"],
            graph.Tasks.OrderBy(task => task.Position).Select(task => task.Reference.TaskId));

        var removed = await _backlog.DeleteTaskAsync(
            TaskRef("second"), graph.Revision,
            graph.Tasks.Single(task => task.Reference.TaskId == "second").Revision,
            CancellationToken.None);
        Assert.True(removed.IsSuccess);
        var persisted = (await _backlog.ReadGraphAsync("backlog-project", CancellationToken.None)).Value!;
        Assert.Equal(removed.Value!.Revision, persisted.Revision);
        Assert.DoesNotContain(persisted.Tasks, task => task.Reference.TaskId == "second");
        Assert.Equal(["first", "third"],
            persisted.Tasks.Where(task => task.State == BacklogTaskState.Ready)
                .OrderBy(task => task.Position).Select(task => task.Reference.TaskId));
        Assert.Equal([0L, 1L], persisted.Tasks.Where(task => task.State == BacklogTaskState.Ready)
            .OrderBy(task => task.Position).Select(task => task.Position));
    }

    [Fact]
    public async Task QueuePositionMigrationWaitsForCaptureAndQueueWritesAppendAfterExistingPositions()
    {
        var graph = await AddTaskAsync(TaskRef("ready-a"));
        foreach (var taskId in new[] { "ready-b", "backlog-a", "backlog-b" })
        {
            var added = await _backlog.AddTaskAsync(TaskRef(taskId), graph.Revision, CancellationToken.None);
            Assert.True(added.IsSuccess);
            graph = added.Value!;
        }
        foreach (var taskId in new[] { "ready-a", "ready-b" })
        {
            var task = graph.Tasks.Single(item => item.Reference.TaskId == taskId);
            var readied = await _backlog.SetTaskStateAsync(
                task.Reference, BacklogTaskState.Ready, graph.Revision, task.Revision, CancellationToken.None);
            Assert.True(readied.IsSuccess);
            graph = readied.Value!;
        }
        await RemoveQueuePositionMigrationAsync();

        // Keep the capture between its capability check and task read while migration 035 starts.
        await using var blockerConnection = await _fixture.DataSource.OpenConnectionAsync();
        await using var blockerTransaction = await blockerConnection.BeginTransactionAsync();
        await using (var blockProject = new NpgsqlCommand($"""
            SELECT graph_revision
            FROM "{_schema}".backlog_projects
            WHERE project_id = @project
            FOR UPDATE
            """, blockerConnection, blockerTransaction))
        {
            blockProject.Parameters.AddWithValue("project", "backlog-project");
            Assert.NotNull(await blockProject.ExecuteScalarAsync());
        }

        var capture = _backlog.AddTaskAsync(
            TaskRef("z-race-capture"), graph.Revision, CancellationToken.None);
        var captureWaitObserved = await WaitForGraphRowLockWaitAsync(_fixture.DataSource);
        var migration = CoordinationOwnerMigrator.MigrateAsync(_fixture.DataSource, _schema);
        var migrationWaitObserved = await WaitForMigrationLockWaitAsync(_fixture.DataSource);
        var migrationStayedBlocked = !migration.IsCompleted;
        await blockerTransaction.CommitAsync();
        var captured = await capture.WaitAsync(TimeSpan.FromSeconds(10));
        await migration.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.True(captureWaitObserved,
            "capture should pause after checking migration 035 and before reading task rows");
        Assert.True(migrationWaitObserved,
            "migration should wait for the active backlog transaction's shared schema lock");
        Assert.True(migrationStayedBlocked);
        Assert.True(captured.IsSuccess);

        var migrated = (await _backlog.ReadGraphAsync("backlog-project", CancellationToken.None)).Value!;
        Assert.Equal(2L, migrated.Tasks.Single(task => task.Reference.TaskId == "z-race-capture").Position);
        var capturedAfterMigration = await _backlog.AddTaskAsync(
            TaskRef("z-after-migration"), migrated.Revision, CancellationToken.None);
        Assert.True(capturedAfterMigration.IsSuccess);
        Assert.Equal(3L, capturedAfterMigration.Value!.Tasks
            .Single(task => task.Reference.TaskId == "z-after-migration").Position);

        var readiedBacklog = await _backlog.SetAllEligibleTasksReadyAsync(
            "backlog-project", capturedAfterMigration.Value.Revision, CancellationToken.None);
        Assert.True(readiedBacklog.IsSuccess);
        Assert.Equal(
            ["ready-a", "ready-b", "backlog-a", "backlog-b", "z-race-capture", "z-after-migration"],
            readiedBacklog.Value!.Tasks
                .Where(task => task.State == BacklogTaskState.Ready)
                .OrderBy(task => task.Position)
                .Select(task => task.Reference.TaskId));
    }

    [Fact]
    public async Task IssueSyncedTaskCannotBeDeleted()
    {
        var task = TaskRef("issue-synced");
        var graph = await AddTaskAsync(task);
        await using (var connection = await _fixture.DataSource.OpenConnectionAsync())
        await using (var command = new NpgsqlCommand($"""
            INSERT INTO "{_schema}".issue_sync_projects
                (project_id,tenant_id,revision,settings,grant_proof,next_cycle_at,status)
            VALUES ('backlog-project','tenant-1',1,jsonb_build_object(),jsonb_build_object(),clock_timestamp(),'configured');
            INSERT INTO "{_schema}".issue_sync_receipts(project_id,task_id,repository,issue_number)
            VALUES ('backlog-project','issue-synced','acme/web',42);
            """, connection))
            await command.ExecuteNonQueryAsync();

        var result = await _backlog.DeleteTaskAsync(
            task, graph.Revision, graph.Tasks.Single().Revision, CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Contains(result.Issues, issue =>
            issue.Code == Agentweaver.Orchestrator.Core.BacklogIssueCode.TaskDeletionUnavailable);
        Assert.Equal(1, await ReadCountAsync(
            "issue_sync_receipts", "project_id = 'backlog-project' AND task_id = 'issue-synced'"));
        Assert.Contains((await _backlog.ReadGraphAsync("backlog-project", CancellationToken.None))
            .Value!.Tasks, item => item.Reference.TaskId == "issue-synced");
    }

    [Fact]
    public async Task TaskDeletionCannotRaceAnIssueSyncCycle()
    {
        var task = TaskRef("sync-in-progress");
        var graph = await AddTaskAsync(task);
        var syncStore = new IssueSyncStore(_fixture.DataSource, _schema);
        var syncConnection = await syncStore.TryLockAsync(task.ProjectId, CancellationToken.None);
        Assert.NotNull(syncConnection);
        try
        {
            var result = await _backlog.DeleteTaskAsync(
                task, graph.Revision, graph.Tasks.Single().Revision, CancellationToken.None);
            Assert.False(result.IsSuccess);
            Assert.Contains(result.Issues, issue =>
                issue.Code == Agentweaver.Orchestrator.Core.BacklogIssueCode.TaskDeletionUnavailable);
        }
        finally
        {
            await IssueSyncStore.UnlockAsync(syncConnection!, task.ProjectId);
        }

        Assert.Contains((await _backlog.ReadGraphAsync("backlog-project", CancellationToken.None))
            .Value!.Tasks, item => item.Reference.TaskId == "sync-in-progress");
    }

    [Fact]
    public async Task TaskDeletionRemainsCompatibleBeforeQueuePositionMigration()
    {
        var graph = await AddTaskAsync(TaskRef("legacy-first"));
        graph = (await _backlog.AddTaskAsync(
            TaskRef("legacy-delete"), graph.Revision, CancellationToken.None)).Value!;
        graph = (await _backlog.AddTaskAsync(
            TaskRef("legacy-third"), graph.Revision, CancellationToken.None)).Value!;
        await using (var connection = await _fixture.DataSource.OpenConnectionAsync())
        await using (var command = new NpgsqlCommand($"""
            DROP INDEX "{_schema}".ix_backlog_tasks_project_state_position;
            ALTER TABLE "{_schema}".backlog_tasks DROP COLUMN queue_position;
            DELETE FROM "{_schema}".coordination_schema_migrations WHERE version = 35;
            """, connection))
            await command.ExecuteNonQueryAsync();

        var legacyGraph = (await _backlog.ReadGraphAsync("backlog-project", CancellationToken.None)).Value!;
        var removed = await _backlog.DeleteTaskAsync(
            TaskRef("legacy-delete"), legacyGraph.Revision,
            legacyGraph.Tasks.Single(task => task.Reference.TaskId == "legacy-delete").Revision,
            CancellationToken.None);

        Assert.True(removed.IsSuccess);
        var remaining = (await _backlog.ReadGraphAsync("backlog-project", CancellationToken.None)).Value!.Tasks;
        Assert.Equal(["legacy-first", "legacy-third"],
            remaining.Select(task => task.Reference.TaskId).OrderBy(task => task, StringComparer.Ordinal));
        Assert.All(remaining, task => Assert.Equal(0, task.Position));

        var added = await _backlog.AddTaskAsync(
            TaskRef("legacy-new"), legacyGraph.Revision + 1, CancellationToken.None);
        Assert.True(added.IsSuccess);
        Assert.All(added.Value!.Tasks, task => Assert.Equal(0, task.Position));
        var newTask = added.Value.Tasks.Single(task => task.Reference.TaskId == "legacy-new");
        var moved = await _backlog.SetTaskStateAsync(
            newTask.Reference, BacklogTaskState.Ready, added.Value.Revision, newTask.Revision,
            CancellationToken.None);
        Assert.True(moved.IsSuccess);
        Assert.All(moved.Value!.Tasks, task => Assert.Equal(0, task.Position));
        var reread = (await _backlog.ReadGraphAsync("backlog-project", CancellationToken.None)).Value!;
        Assert.Equal(moved.Value.Tasks.Select(task => task.Position), reread.Tasks.Select(task => task.Position));
    }

    [Fact]
    public async Task ContentPersistenceFailureRollsBackRevisionAndSurfacesDatabaseError()
    {
        var captured = await _backlog.AddTaskAsync(TaskRef("content-failure"),
            new BacklogTaskContent("Original"), 0, CancellationToken.None);
        await using (var connection = await _fixture.DataSource.OpenConnectionAsync())
        await using (var command = new NpgsqlCommand(
            $"ALTER TABLE \"{_schema}\".backlog_tasks ADD CONSTRAINT test_title_write CHECK (title <> 'Rejected')",
            connection))
            await command.ExecuteNonQueryAsync();
        var exception = await Assert.ThrowsAsync<PostgresException>(() => _backlog.SetTaskContentAsync(
            TaskRef("content-failure"), new BacklogTaskContent("Rejected"), captured.Value!.Revision, 0,
            CancellationToken.None));
        Assert.Equal(PostgresErrorCodes.CheckViolation, exception.SqlState);
        var graph = (await _backlog.ReadGraphAsync("backlog-project", CancellationToken.None)).Value!;
        Assert.Equal(captured.Value!.Revision, graph.Revision);
        Assert.Equal("Original", Assert.Single(graph.Tasks).Title);
        Assert.Equal(0, Assert.Single(graph.Tasks).Revision);
    }

    [Fact]
    public async Task RestrictedRuntimeRoleEditsTheGraphWithoutSchemaOrHistoryWritePrivileges()
    {
        var role = _schema + "_runtime";
        var password = Guid.NewGuid().ToString("N");
        await using var ownerConnection = await _fixture.DataSource.OpenConnectionAsync();
        await using (var createRole = new NpgsqlCommand($"""
            CREATE ROLE "{role}" LOGIN PASSWORD '{password}'
                NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION NOINHERIT
            """, ownerConnection))
            await createRole.ExecuteNonQueryAsync();

        try
        {
            await using (var grants = new NpgsqlCommand($"""
                GRANT USAGE ON SCHEMA "{_schema}" TO "{role}";
                GRANT SELECT ON "{_schema}".coordination_schema_migrations,
                    "{_schema}".outbox_schema_migrations TO "{role}";
                GRANT SELECT, INSERT, UPDATE ON "{_schema}".backlog_projects,
                    "{_schema}".backlog_tasks TO "{role}";
                GRANT SELECT, INSERT, UPDATE, DELETE ON "{_schema}".backlog_dependencies TO "{role}";
                """, ownerConnection))
                await grants.ExecuteNonQueryAsync();

            var connectionString = new NpgsqlConnectionStringBuilder(_fixture.DataSource.ConnectionString)
            {
                Username = role,
                Password = password,
                Pooling = false
            }.ConnectionString;
            await using var runtime = NpgsqlDataSource.Create(connectionString);
            await CoordinationOwnerMigrator.VerifyAsync(runtime, _schema);
            var store = new BacklogOwnerStore(runtime, _schema);
            var task = TaskRef("runtime-task");
            var prerequisite = TaskRef("runtime-prerequisite");
            var first = await store.AddTaskAsync(task, 0, CancellationToken.None);
            Assert.True(first.IsSuccess);
            var second = await store.AddTaskAsync(prerequisite, first.Value!.Revision, CancellationToken.None);
            Assert.True(second.IsSuccess);
            var added = await store.AddDependencyAsync(
                task, prerequisite, second.Value!.Revision, CancellationToken.None);
            Assert.True(added.IsSuccess);
            Assert.Single(added.Value!.Dependencies);
            var removed = await store.RemoveDependencyAsync(
                task, prerequisite, added.Value.Revision, CancellationToken.None);
            Assert.True(removed.IsSuccess);
            Assert.Empty(removed.Value!.Dependencies);
            Assert.Equal(4, removed.Value.Revision);
            var graph = await store.ReadGraphAsync(task.ProjectId, CancellationToken.None);
            Assert.True(graph.IsSuccess);
            Assert.Equal(removed.Value.Revision, graph.Value!.Revision);
            Assert.Equal(2, graph.Value.Tasks.Length);
            Assert.Contains(graph.Value.Tasks, item => item.Reference == task);
            Assert.Contains(graph.Value.Tasks, item => item.Reference == prerequisite);
            Assert.Empty(graph.Value.Dependencies);
            var updated = await store.SetTaskContentAsync(task,
                new BacklogTaskContent("Runtime title", RepositoryIssue: new("github", new("owner", "repo"), 42)),
                graph.Value.Revision, 0, CancellationToken.None);
            Assert.True(updated.IsSuccess);
            Assert.Equal("Runtime title", updated.Value!.Tasks.Single(item => item.Reference == task).Title);

            await using var runtimeConnection = await runtime.OpenConnectionAsync();
            foreach (var sql in new[]
            {
                $"CREATE TABLE \"{_schema}\".runtime_forbidden (id integer)",
                $"ALTER TABLE \"{_schema}\".backlog_tasks ADD COLUMN runtime_forbidden integer",
                $"DELETE FROM \"{_schema}\".backlog_tasks",
                $"DELETE FROM \"{_schema}\".backlog_projects",
                $"TRUNCATE \"{_schema}\".backlog_dependencies",
                $"TRUNCATE \"{_schema}\".backlog_tasks CASCADE",
                $"TRUNCATE \"{_schema}\".backlog_projects CASCADE"
            }.Concat(new[] { "coordination_schema_migrations", "outbox_schema_migrations" }
                .SelectMany(table => new[]
                {
                    $"INSERT INTO \"{_schema}\".{table} (version) VALUES (999)",
                    $"UPDATE \"{_schema}\".{table} SET version = version",
                    $"DELETE FROM \"{_schema}\".{table}",
                    $"TRUNCATE \"{_schema}\".{table}"
                })))
            {
                await using var denied = new NpgsqlCommand(sql, runtimeConnection);
                var error = await Assert.ThrowsAsync<PostgresException>(() => denied.ExecuteNonQueryAsync());
                Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, error.SqlState);
            }
            await CoordinationOwnerMigrator.VerifyAsync(runtime, _schema);
        }
        finally
        {
            await using var cleanup = new NpgsqlCommand(
                $"DROP OWNED BY \"{role}\"; DROP ROLE \"{role}\"", ownerConnection);
            await cleanup.ExecuteNonQueryAsync();
        }
    }

    [Fact]
    public async Task CappedClaimRevalidationFailureRollsBackTheSameRootAdmissionAndTask()
    {
        var task = TaskRef("capped-feature");
        var graph = await AddTaskAsync(task);
        var selection = Selection("run-capped") with
        {
            Selection = Selection("run-capped").Selection with
            {
                Snapshot = CoordinatorRunAdmissionTests.Selection(task.ProjectId, "run-capped")
            }
        };
        var admission = CoordinatorRunAdmissionTests.Receipt(selection);
        var checks = 0;
        var prices = 0;
        await Assert.ThrowsAsync<CoordinationException>(() => _backlog.ClaimTaskAsync(
            _actor, selection, task, graph.Revision, 0, "capped-claim", _evidence,
            _coordination, _decisions,
            _ => ++checks == 3
                ? Task.FromException(new CoordinationException("run_selection_permission_denied", 403))
                : Task.CompletedTask,
            CancellationToken.None,
            _ => { prices++; return Task.FromResult(admission); }));
        Assert.Equal(1, prices);
        Assert.Equal(3, checks);
        Assert.Equal(0, await ReadCountAsync("accepted_runs", "project_id = 'backlog-project'"));
        Assert.Equal(0, await ReadCountAsync("coordination_sessions", "project_id = 'backlog-project'"));
        Assert.Equal(0, await ReadCountAsync("coordinator_decisions", "project_id = 'backlog-project'"));
        Assert.Equal(0, await ReadCountAsync("backlog_tasks", "claim_id IS NOT NULL"));
        Assert.Equal(0, await ReadCountAsync("outbox_events",
            "event_type = 'orchestrator.run.copilot_admission'"));
    }

    [Fact]
    public async Task ClaimReusesTheExistingAcceptedRunRootAndExactRetryDoesNotCreateAnother()
    {
        var claimedTask = TaskRef("existing-root-claim");
        var conflictingTask = TaskRef("existing-root-conflict");
        var graph = await AddTaskAsync(claimedTask);
        graph = (await _backlog.AddTaskAsync(
            conflictingTask, graph.Revision, CancellationToken.None)).Value!;
        var selection = Selection("run-existing-root");
        const string existingRootId = "workflow-generation-root";
        var acceptedRoot = await _coordination.AcceptRootAsync(
            _actor, selection, existingRootId, CancellationToken.None);

        var first = await ClaimAsync(claimedTask, graph.Revision, selection, "existing-root-claim-key");
        Assert.True(first.IsSuccess);
        Assert.Equal(existingRootId, first.Value!.RootSessionId);
        var retry = await ClaimAsync(claimedTask, graph.Revision, selection, "existing-root-claim-key");
        Assert.True(retry.IsSuccess);
        Assert.Equal(first.Value, retry.Value);
        Assert.Equal(acceptedRoot.RootSessionId, retry.Value!.RootSessionId);

        using var conflictingSnapshot = JsonDocument.Parse("""
            {
              "projectConfiguration": {
                "blueprintWorkflowReferences": [],
                "agentCharters": [],
                "casting": []
              },
              "runLimits": {
                "maxChildren": 99,
                "maxConcurrentChildren": 32
              }
            }
            """);
        var currentGraph = (await _backlog.ReadGraphAsync(
            claimedTask.ProjectId, CancellationToken.None)).Value!;
        var secondTaskClaim = await Assert.ThrowsAsync<CoordinationException>(() => ClaimAsync(
            conflictingTask, currentGraph.Revision, selection, "second-task-same-run"));
        Assert.Equal("backlog_claim_conflict", secondTaskClaim.Code);

        var conflictingSelection = selection with
        {
            Selection = selection.Selection with { Snapshot = conflictingSnapshot.RootElement.Clone() }
        };
        var conflict = await Assert.ThrowsAsync<CoordinationException>(() => ClaimAsync(
            conflictingTask, currentGraph.Revision, conflictingSelection, "conflicting-root-claim-key"));
        Assert.Equal("accepted_run_conflict", conflict.Code);
        Assert.Equal(1, await ReadCountAsync("backlog_tasks", "claim_id IS NOT NULL"));
        Assert.Equal(1, await ReadCountAsync("accepted_runs", "project_id = 'backlog-project'"));
        Assert.Equal(1, await ReadCountAsync("coordination_sessions",
            "project_id = 'backlog-project' AND node_kind = 'coordinator'"));
    }

    [Fact]
    public async Task TaskCompletionCandidateRequiresTheClaimedTaskRevisionToRemainCurrent()
    {
        var task = TaskRef("completion-revision");
        var added = await _backlog.AddTaskAsync(
            task, new BacklogTaskContent("Completion requirements"), 0, CancellationToken.None);
        Assert.True(added.IsSuccess);
        var graph = added.Value!;
        var readied = await _backlog.SetTaskStateAsync(
            task, BacklogTaskState.Ready, graph.Revision, 0, CancellationToken.None);
        Assert.True(readied.IsSuccess);
        var readyTask = Assert.Single(readied.Value!.Tasks);
        var selection = Selection("run-completion-revision");
        var claim = await _backlog.ClaimTaskAsync(
            _actor,
            selection,
            task,
            readied.Value.Revision,
            readyTask.Revision,
            "completion-revision-claim",
            _evidence,
            _coordination,
            _decisions,
            _ => Task.CompletedTask,
            CancellationToken.None);
        Assert.True(claim.IsSuccess);
        var receipt = claim.Value!;

        var current = await _backlog.ReadTaskCompletionCandidateAsync(
            task.ProjectId,
            receipt.RunId,
            receipt.RootSessionId,
            receipt.SelectionHash,
            receipt.ExecutionFence,
            CancellationToken.None);
        Assert.NotNull(current);
        var candidate = current!;
        Assert.Equal(candidate.ClaimTaskRevision, candidate.TaskRevision);
        Assert.Null(await _backlog.ReadTaskCompletionCandidateAsync(
            task.ProjectId,
            receipt.RunId,
            receipt.RootSessionId,
            receipt.SelectionHash,
            receipt.ExecutionFence,
            CancellationToken.None,
            "another-task",
            candidate.TaskRevision));
        Assert.Null(await _backlog.ReadTaskCompletionCandidateAsync(
            task.ProjectId,
            receipt.RunId,
            receipt.RootSessionId,
            receipt.SelectionHash,
            receipt.ExecutionFence,
            CancellationToken.None,
            task.TaskId,
            candidate.TaskRevision + 1));
        Assert.NotNull(await _backlog.ReadTaskCompletionCandidateAsync(
            task.ProjectId,
            receipt.RunId,
            receipt.RootSessionId,
            receipt.SelectionHash,
            receipt.ExecutionFence,
            CancellationToken.None,
            task.TaskId,
            candidate.TaskRevision));

        var edited = await _backlog.SetTaskContentAsync(
            task,
            new BacklogTaskContent("Edited requirements"),
            readied.Value.Revision + 1,
            candidate.TaskRevision,
            CancellationToken.None);
        Assert.True(edited.IsSuccess);
        Assert.Null(await _backlog.ReadTaskCompletionCandidateAsync(
            task.ProjectId,
            receipt.RunId,
            receipt.RootSessionId,
            receipt.SelectionHash,
            receipt.ExecutionFence,
            CancellationToken.None));
    }

    [Fact]
    public async Task ConcurrentClaimsCreateOneTaskClaimRootAndInitialDecision()
    {
        var task = TaskRef("feature");
        var graph = await AddTaskAsync(task);
        var firstSelection = Selection("run-first");
        var secondSelection = Selection("run-second");

        var claims = await Task.WhenAll(
            _backlog.ClaimTaskAsync(
                _actor, firstSelection, task, graph.Revision, 0, "claim-first",
                _evidence, _coordination, _decisions, _ => Task.CompletedTask, CancellationToken.None),
            _backlog.ClaimTaskAsync(
                _actor, secondSelection, task, graph.Revision, 0, "claim-second",
                _evidence, _coordination, _decisions, _ => Task.CompletedTask, CancellationToken.None));

        Assert.Single(claims, claim => claim.IsSuccess);
        Assert.Single(claims, claim => !claim.IsSuccess &&
            claim.Issues.Any(issue => issue.Code == BacklogIssueCode.StaleGraphRevision));
        Assert.Equal(1, await ReadCountAsync("backlog_tasks", "claim_id IS NOT NULL"));
        Assert.Equal(1, await ReadCountAsync("accepted_runs", "project_id = 'backlog-project'"));
        Assert.Equal(1, await ReadCountAsync("coordination_sessions",
            "project_id = 'backlog-project' AND node_kind = 'coordinator'"));
        Assert.Equal(1, await ReadCountAsync("coordinator_decisions",
            "project_id = 'backlog-project' AND action_kind = 'run.initialize'"));
        Assert.Equal(1, await ReadCountAsync("coordinator_decision_outbox",
            "project_id = 'backlog-project' AND event_kind = 'decision.accepted'"));
    }

    [Fact]
    public async Task ReusingClaimKeyForDifferentTaskReturnsConflictWithoutAnotherRun()
    {
        var firstTask = TaskRef("claim-key-first");
        var secondTask = TaskRef("claim-key-second");
        var graph = await AddTaskAsync(firstTask);
        graph = (await _backlog.AddTaskAsync(
            secondTask, graph.Revision, CancellationToken.None)).Value!;
        var first = await ClaimAsync(firstTask, graph.Revision, Selection("run-key-first"), "shared-claim-key");
        Assert.True(first.IsSuccess);

        var conflict = await Assert.ThrowsAsync<CoordinationException>(() => ClaimAsync(
            secondTask, graph.Revision, Selection("run-key-second"), "shared-claim-key"));

        Assert.Equal("backlog_claim_idempotency_conflict", conflict.Code);
        Assert.Equal(1, await ReadCountAsync("backlog_tasks", "claim_id IS NOT NULL"));
        Assert.Equal(1, await ReadCountAsync("accepted_runs", "project_id = 'backlog-project'"));
        Assert.Equal(1, await ReadCountAsync("coordination_sessions",
            "project_id = 'backlog-project' AND node_kind = 'coordinator'"));
        var persisted = (await _backlog.ReadGraphAsync(
            firstTask.ProjectId, CancellationToken.None)).Value!;
        Assert.Equal(BacklogTaskState.Backlog,
            persisted.Tasks.Single(item => item.Reference == secondTask).State);
    }

    [Fact]
    public async Task ConfigurationChangeDuringClaimWaitRollsBackTheClaimAndAcceptedRoot()
    {
        var task = TaskRef("configuration-changed");
        var graph = await AddTaskAsync(task);
        var selection = Selection("run-configuration-changed");
        var expectedConfigurationRevision = 1;
        var currentConfigurationRevision = expectedConfigurationRevision;
        var authorityChecks = 0;

        var error = await Assert.ThrowsAsync<CoordinationException>(() => _backlog.ClaimTaskAsync(
            _actor,
            selection,
            task,
            graph.Revision,
            0,
            "claim-configuration-changed",
            _evidence,
            _coordination,
            _decisions,
            _ =>
            {
                authorityChecks++;
                if (authorityChecks == 1)
                {
                    // The configuration can change after the pre-transaction check and while locks are acquired.
                    currentConfigurationRevision++;
                    return Task.CompletedTask;
                }
                return currentConfigurationRevision == expectedConfigurationRevision
                    ? Task.CompletedTask
                    : Task.FromException(new CoordinationException("backlog_configuration_stale", 409));
            },
            CancellationToken.None));

        Assert.Equal("backlog_configuration_stale", error.Code);
        Assert.Equal(2, authorityChecks);
        Assert.Equal(0, await ReadCountAsync("accepted_runs", "project_id = 'backlog-project'"));
        Assert.Equal(0, await ReadCountAsync("coordination_sessions",
            "project_id = 'backlog-project' AND node_kind = 'coordinator'"));
        Assert.Equal(0, await ReadCountAsync("coordinator_decisions",
            "project_id = 'backlog-project'"));
        Assert.Equal(0, await ReadCountAsync("backlog_tasks", "claim_id IS NOT NULL"));
        var persisted = (await _backlog.ReadGraphAsync(task.ProjectId, CancellationToken.None)).Value!;
        Assert.Equal(graph.Revision, persisted.Revision);
        Assert.Equal(BacklogTaskState.Backlog, Assert.Single(persisted.Tasks).State);
    }

    [Fact]
    public async Task ClaimWithPendingPrerequisiteEvidenceIsBlockedWithoutPersistingAClaim()
    {
        var task = TaskRef("dependent-work");
        var prerequisite = TaskRef("unfinished-prerequisite");
        var graph = await AddTaskAsync(task);
        graph = (await _backlog.AddTaskAsync(
            prerequisite, graph.Revision, CancellationToken.None)).Value!;
        graph = (await _backlog.AddDependencyAsync(
            task, prerequisite, graph.Revision, CancellationToken.None)).Value!;
        graph = (await _backlog.SetTaskStateAsync(
            task, BacklogTaskState.Ready, graph.Revision, 0, CancellationToken.None)).Value!;

        var result = await _backlog.ClaimTaskAsync(
            _actor,
            Selection("run-dependent-work"),
            task,
            graph.Revision,
            1,
            "claim-dependent-work",
            new PendingPrerequisiteEvidenceReader(prerequisite),
            _coordination,
            _decisions,
            _ => Task.CompletedTask,
            CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Contains(result.Issues, issue => issue.Code == BacklogIssueCode.PrerequisiteNotMerged);
        Assert.Equal(0, await ReadCountAsync("accepted_runs", "project_id = 'backlog-project'"));
        Assert.Equal(0, await ReadCountAsync("coordination_sessions",
            "project_id = 'backlog-project' AND node_kind = 'coordinator'"));
        Assert.Equal(0, await ReadCountAsync("backlog_tasks", "claim_id IS NOT NULL"));
        var persisted = (await _backlog.ReadGraphAsync(task.ProjectId, CancellationToken.None)).Value!;
        Assert.Equal(graph.Revision, persisted.Revision);
        Assert.Equal(BacklogTaskState.Ready,
            persisted.Tasks.Single(item => item.Reference == task).State);
    }

    [Fact]
    public async Task LateAuthorityLossRollsBackNewClaimRootDecisionAndOutbox()
    {
        var task = TaskRef("feature");
        var graph = await AddTaskAsync(task);
        var selection = Selection("run-late-authority");
        var authorityChecks = 0;

        await Assert.ThrowsAsync<CoordinationException>(() =>
            ClaimAsync(
                task,
                graph.Revision,
                selection,
                "claim-late-authority",
                _ => ++authorityChecks == 2
                    ? Task.FromException(new CoordinationException("run_selection_permission_denied", 403))
                    : Task.CompletedTask));

        Assert.Equal(2, authorityChecks);
        Assert.Equal(0, await ReadCountAsync("accepted_runs", "project_id = 'backlog-project'"));
        Assert.Equal(0, await ReadCountAsync("coordination_sessions",
            "project_id = 'backlog-project' AND node_kind = 'coordinator'"));
        Assert.Equal(0, await ReadCountAsync("coordinator_decisions",
            "project_id = 'backlog-project'"));
        Assert.Equal(0, await ReadCountAsync("coordinator_decision_outbox",
            "project_id = 'backlog-project'"));
        Assert.Equal(0, await ReadCountAsync("backlog_tasks", "claim_id IS NOT NULL"));
        var persistedGraph = await _backlog.ReadGraphAsync(task.ProjectId, CancellationToken.None);
        Assert.Equal(graph.Revision, persistedGraph.Value!.Revision);
        Assert.Equal(BacklogTaskState.Backlog, persistedGraph.Value.Tasks.Single().State);
    }

    [Fact]
    public async Task CurrentDecisionUsesTrustedOriginalHashForJsonbSelectionAndRejectsStaleHash()
    {
        var task = TaskRef("jsonb-selection-hash");
        var graph = await AddTaskAsync(task);
        var selection = Selection("run-jsonb-selection-hash");
        var claim = await ClaimAsync(task, graph.Revision, selection, "claim-jsonb-selection-hash");
        Assert.True(claim.IsSuccess);
        var receipt = claim.Value!;

        await using var connection = await _fixture.DataSource.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        var binding = await _coordination.ReadPrerequisiteRootBindingInTransactionAsync(
            connection,
            transaction,
            task.ProjectId,
            receipt.RunId,
            receipt.RootSessionId,
            receipt.SelectionHash,
            receipt.ExecutionFence,
            CancellationToken.None);
        Assert.NotEqual(
            binding.AcceptedSelectionHash,
            CoordinationOwnerStore.HashSelection(binding.Selection));

        var context = CoordinatorWorkflowCatalog.CreateRunSelectionContext(binding.Selection.Snapshot);
        var current = await _decisions.ReadBacklogCurrentDecisionInTransactionAsync(
            connection,
            transaction,
            binding.Actor,
            binding.TenantId,
            new SessionIdentity(task.ProjectId, receipt.RunId, receipt.RootSessionId),
            binding.Selection,
            binding.AcceptedSelectionHash,
            binding.Root.ExecutionFence,
            binding.DecisionStateVersion,
            context,
            CancellationToken.None);
        Assert.Equal(binding.AcceptedSelectionHash, current.SelectionHash);

        var stale = await Assert.ThrowsAsync<CoordinationException>(() =>
            _decisions.ReadBacklogCurrentDecisionInTransactionAsync(
                connection,
                transaction,
                binding.Actor,
                binding.TenantId,
                new SessionIdentity(task.ProjectId, receipt.RunId, receipt.RootSessionId),
                binding.Selection,
                new string('0', 64),
                binding.Root.ExecutionFence,
                binding.DecisionStateVersion,
                context,
                CancellationToken.None));
        Assert.Equal("backlog_prerequisite_binding_stale", stale.Code);
        await transaction.CommitAsync();
    }

    [Fact]
    public async Task IdempotentClaimReplayAfterStoreRestartReturnsTheSameIntent()
    {
        var task = TaskRef("feature");
        var graph = await AddTaskAsync(task);
        var selection = Selection("run-replay");
        var first = await ClaimAsync(task, graph.Revision, selection, "claim-once");
        Assert.True(first.IsSuccess);
        var restartedBacklog = new BacklogOwnerStore(_fixture.DataSource, _schema);
        var restartedCoordination = new CoordinationOwnerStore(
            _fixture.DataSource, _schema, TimeProvider.System, _decisions);
        var authorityChecks = 0;

        var replay = await restartedBacklog.ClaimTaskAsync(
            _actor,
            selection,
            task,
            graph.Revision,
            0,
            "claim-once",
            _evidence,
            restartedCoordination,
            _decisions,
            _ =>
            {
                authorityChecks++;
                return Task.CompletedTask;
            },
            CancellationToken.None);

        Assert.True(replay.IsSuccess);
        Assert.Equal(first.Value, replay.Value);
        Assert.Equal(2, authorityChecks);
        Assert.Equal(1, _evidence.ReadCount);
        Assert.Equal(1, await ReadCountAsync("accepted_runs", "project_id = 'backlog-project'"));
        Assert.Equal(1, await ReadCountAsync("coordination_sessions",
            "project_id = 'backlog-project' AND node_kind = 'coordinator'"));
        Assert.Equal(1, await ReadCountAsync("coordinator_decisions",
            "project_id = 'backlog-project' AND action_kind = 'run.initialize'"));
    }

    [Fact]
    public async Task IdempotentReplayRejectsLateAuthorityLossWithoutChangingTheClaim()
    {
        var task = TaskRef("feature");
        var graph = await AddTaskAsync(task);
        var selection = Selection("run-replay-late-authority");
        var first = await ClaimAsync(task, graph.Revision, selection, "claim-replay-late");
        Assert.True(first.IsSuccess);
        var graphBeforeReplay = await _backlog.ReadGraphAsync(task.ProjectId, CancellationToken.None);
        var restartedBacklog = new BacklogOwnerStore(_fixture.DataSource, _schema);
        var restartedCoordination = new CoordinationOwnerStore(
            _fixture.DataSource, _schema, TimeProvider.System, _decisions);
        var authorityChecks = 0;

        await Assert.ThrowsAsync<CoordinationException>(() =>
            restartedBacklog.ClaimTaskAsync(
                _actor,
                selection,
                task,
                graph.Revision,
                0,
                "claim-replay-late",
                _evidence,
                restartedCoordination,
                _decisions,
                _ => ++authorityChecks == 2
                    ? Task.FromException(new CoordinationException("run_selection_permission_denied", 403))
                    : Task.CompletedTask,
                CancellationToken.None));

        Assert.Equal(2, authorityChecks);
        var graphAfterReplay = await restartedBacklog.ReadGraphAsync(task.ProjectId, CancellationToken.None);
        Assert.Equal(graphBeforeReplay.Value!.Revision, graphAfterReplay.Value!.Revision);
        Assert.Equal(first.Value!.TaskRevision,
            graphAfterReplay.Value.Tasks.Single().Revision);
        Assert.Equal(BacklogTaskState.Claimed, graphAfterReplay.Value.Tasks.Single().State);
        Assert.Equal(1, await ReadCountAsync("accepted_runs", "project_id = 'backlog-project'"));
        Assert.Equal(1, await ReadCountAsync("coordination_sessions",
            "project_id = 'backlog-project' AND node_kind = 'coordinator'"));
        Assert.Equal(1, await ReadCountAsync("coordinator_decisions",
            "project_id = 'backlog-project' AND action_kind = 'run.initialize'"));
        Assert.Equal(1, await ReadCountAsync("coordinator_decision_outbox",
            "project_id = 'backlog-project' AND event_kind = 'decision.accepted'"));
        Assert.Equal(1, await ReadCountAsync("backlog_tasks", "claim_id IS NOT NULL"));
    }

    [Fact]
    public async Task FailedTaskPersistenceRollsBackRootDecisionAndIntentTogether()
    {
        var task = TaskRef("feature");
        var graph = await AddTaskAsync(task);
        var selection = Selection("run-rollback");
        await InstallClaimRejectionTriggerAsync();

        var error = await Assert.ThrowsAsync<PostgresException>(() =>
            ClaimAsync(task, graph.Revision, selection, "claim-rollback"));

        Assert.Equal("backlog_claim_rejected", error.MessageText);
        Assert.Equal(0, await ReadCountAsync("accepted_runs", "project_id = 'backlog-project'"));
        Assert.Equal(0, await ReadCountAsync("coordination_sessions",
            "project_id = 'backlog-project' AND node_kind = 'coordinator'"));
        Assert.Equal(0, await ReadCountAsync("coordinator_decisions",
            "project_id = 'backlog-project'"));
        Assert.Equal(0, await ReadCountAsync("coordinator_decision_outbox",
            "project_id = 'backlog-project'"));
        Assert.Equal(0, await ReadCountAsync("backlog_tasks", "claim_id IS NOT NULL"));
        Assert.Equal(1, await ReadCountAsync("backlog_projects",
            "project_id = 'backlog-project' AND graph_revision = 1"));
    }

    private async Task<BacklogDependencyGraph> AddTaskAsync(BacklogTaskReference task)
    {
        var added = await _backlog.AddTaskAsync(task, 0, CancellationToken.None);
        Assert.True(added.IsSuccess);
        return added.Value!;
    }

    private Task<BacklogCoreResult<BacklogTaskClaimReceipt>> ClaimAsync(
        BacklogTaskReference task,
        long graphRevision,
        AuthorizedRunSelection selection,
        string idempotencyKey,
        Func<CancellationToken, Task>? revalidateCurrentAuthority = null) =>
        _backlog.ClaimTaskAsync(
            _actor,
            selection,
            task,
            graphRevision,
            0,
            idempotencyKey,
            _evidence,
            _coordination,
            _decisions,
            revalidateCurrentAuthority ?? (_ => Task.CompletedTask),
            CancellationToken.None);

    private OrchestratorOptions BacklogRouteOptions() =>
        new(_actor.Issuer, "orchestrator-api", "https://projects.test/", "projects-api",
            string.Empty, string.Empty, _schema);

    private async Task<(int StatusCode, string Body)> InvokeRunBacklogAddTaskRouteAsync(
        string runId,
        string taskId,
        long expectedGraphRevision,
        OrchestratorOptions options,
        ProjectsRunSelectionClient projects)
    {
        var builder = WebApplication.CreateBuilder();
        builder.Services.AddAuthorization();
        builder.Services.AddSingleton(options);
        builder.Services.AddSingleton(projects);
        builder.Services.AddSingleton(_backlog);
        // Other mapped backlog routes need these services for parameter inference; the add-task route does not use them.
        builder.Services.AddSingleton(_coordination);
        builder.Services.AddSingleton(_decisions);
        builder.Services.AddSingleton(_runSelectionContexts);
        builder.Services.AddSingleton(_ => new EventsAddressedMessageClient(
            new HttpClient(), options, new HttpContextAccessor()));
        await using var app = builder.Build();
        app.MapBacklogEndpoints();
        var endpoint = Assert.Single(((IEndpointRouteBuilder)app).DataSources
            .SelectMany(source => source.Endpoints).OfType<RouteEndpoint>(), candidate =>
                candidate.RoutePattern.RawText == "/api/projects/{projectId}/runs/{runId}/backlog/tasks" &&
                candidate.Metadata.GetMetadata<IHttpMethodMetadata>()!.HttpMethods.Contains("POST"));

        var context = new DefaultHttpContext
        {
            RequestServices = app.Services,
            User = new ClaimsPrincipal(new ClaimsIdentity(
            [
                new Claim("sub", _actor.Subject),
                new Claim("aud", options.Audience),
                new Claim("aud", options.ProjectsAudience),
                new Claim("project_id", "backlog-project"),
                new Claim("run_id", runId),
                new Claim("scope", "api.read projects.orchestrator")
            ], "backlog-test"))
        };
        context.Features.Set<IHttpRequestBodyDetectionFeature>(new RequestBodyDetectionFeature());
        context.Request.Method = HttpMethods.Post;
        context.Request.Path = $"/api/projects/backlog-project/runs/{runId}/backlog/tasks";
        context.Request.RouteValues = new RouteValueDictionary
        {
            ["projectId"] = "backlog-project",
            ["runId"] = runId
        };
        context.Request.Headers.Authorization = "Bearer test-token";
        context.Request.Headers["X-Agentweaver-Tenant"] = "tenant-1";
        context.Request.ContentType = "application/json";
        var body = JsonSerializer.SerializeToUtf8Bytes(
            new AddBacklogTaskRequest(taskId, expectedGraphRevision),
            new JsonSerializerOptions(JsonSerializerDefaults.Web));
        context.Request.ContentLength = body.Length;
        context.Request.Body = new MemoryStream(body);
        context.Response.Body = new MemoryStream();

        await endpoint.RequestDelegate!(context);

        context.Response.Body.Position = 0;
        var responseBody = await new StreamReader(context.Response.Body).ReadToEndAsync();
        return (context.Response.StatusCode, responseBody);
    }

    private async Task<bool> WaitForBacklogGraphLockWaitAsync(int blockerProcessId, Task response)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            while (!timeout.IsCancellationRequested && !response.IsCompleted)
            {
                await using var observer = await _fixture.DataSource.OpenConnectionAsync(timeout.Token);
                await using var query = new NpgsqlCommand("""
                    SELECT EXISTS (
                        SELECT 1 FROM pg_stat_activity
                        WHERE datname = current_database()
                          AND @blocker = ANY(pg_blocking_pids(pid))
                          AND query ILIKE '%backlog_projects%FOR UPDATE%'
                          AND position(@schema in query) > 0)
                    """, observer);
                query.Parameters.AddWithValue("blocker", NpgsqlDbType.Integer, blockerProcessId);
                query.Parameters.AddWithValue("schema", NpgsqlDbType.Text, _schema);
                if ((bool)(await query.ExecuteScalarAsync(timeout.Token))!)
                    return true;
                await Task.Delay(TimeSpan.FromMilliseconds(25), timeout.Token);
            }
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            return false;
        }
        return false;
    }

    private static void AssertEndpointError(
        (int StatusCode, string Body) response,
        int expectedStatusCode,
        string expectedError)
    {
        Assert.Equal(expectedStatusCode, response.StatusCode);
        using var document = JsonDocument.Parse(response.Body);
        Assert.Equal(expectedError, document.RootElement.GetProperty("error").GetString());
    }

    private static void AssertSameGraph(BacklogDependencyGraph expected, BacklogDependencyGraph actual)
    {
        Assert.Equal(expected.Revision, actual.Revision);
        Assert.Equal(expected.Tasks.ToArray(), actual.Tasks.ToArray());
        Assert.Equal(expected.Dependencies.ToArray(), actual.Dependencies.ToArray());
    }

    private static void AssertDefaultTaskShape(
        BacklogTaskSnapshot task,
        string taskId,
        string projectId,
        long expectedPosition)
    {
        Assert.Equal(new BacklogTaskReference(projectId, taskId), task.Reference);
        Assert.Equal(0, task.Revision);
        Assert.Equal(BacklogTaskState.Backlog, task.State);
        Assert.False(task.IsArchived);
        Assert.False(task.IsAutomationInvocationPending);
        Assert.Equal(string.Empty, task.Title);
        Assert.Null(task.Description);
        Assert.Equal(BacklogTaskLifecycle.Open, task.Lifecycle);
        Assert.Null(task.RepositoryIssue);
        Assert.Equal(expectedPosition, task.Position);
    }

    private AuthorizedRunSelection Selection(string runId)
    {
        using var snapshot = JsonDocument.Parse("""
            {
              "projectConfiguration": {
                "blueprintWorkflowReferences": [],
                "agentCharters": [],
                "casting": []
              },
              "runLimits": {
                "maxChildren": 100,
                "maxConcurrentChildren": 32
              }
            }
            """);
        var runSelection = new EffectiveRunSelection(
            "backlog-project",
            runId,
            1,
            1,
            1,
            "context-v1",
            snapshot.RootElement.Clone());
        return new AuthorizedRunSelection(
            runSelection,
            new ProjectsAuthorizationContext(
                1,
                _actor.Issuer,
                _actor.Subject,
                "tenant-1",
                1,
                runSelection.ProjectId,
                runSelection.RunId,
                [
                    new ProjectsAuthority(
                        "project",
                        runSelection.ProjectId,
                        [new ProjectsPermissionGrant("acceptRunSelection", 1)])
                ]));
    }

    private static BacklogTaskReference TaskRef(string taskId) =>
        new("backlog-project", taskId);

    private async Task<int> ReadCountAsync(string table, string predicate)
    {
        await using var connection = await _fixture.DataSource.OpenConnectionAsync();
        await using var command = new NpgsqlCommand(
            $"SELECT count(*) FROM \"{_schema}\".{table} WHERE {predicate}", connection);
        return Convert.ToInt32(await command.ExecuteScalarAsync());
    }

    private async Task RemoveQueuePositionMigrationAsync()
    {
        await using var connection = await _fixture.DataSource.OpenConnectionAsync();
        await using var command = new NpgsqlCommand($"""
            DROP INDEX "{_schema}".ix_backlog_tasks_project_state_position;
            ALTER TABLE "{_schema}".backlog_tasks
                DROP CONSTRAINT ck_backlog_tasks_queue_position_nonnegative,
                DROP COLUMN queue_position;
            DELETE FROM "{_schema}".coordination_schema_migrations WHERE version = 35;
            """, connection);
        await command.ExecuteNonQueryAsync();
    }

    private sealed class RequestBodyDetectionFeature : IHttpRequestBodyDetectionFeature
    {
        public bool CanHaveBody => true;
    }

    private sealed class NoSnapshotResolver : IReviewedRemoteToolSnapshotResolver
    {
        public Task<ReviewedRemoteToolSnapshot?> ResolveAsync(
            ReviewedRemoteToolSnapshotReference reference,
            CancellationToken cancellationToken) =>
            Task.FromResult<ReviewedRemoteToolSnapshot?>(null);
    }

    private sealed class BacklogRunSelectionAuthorityHandler(
        CoordinationActor actor,
        string projectId,
        string runId) : HttpMessageHandler
    {
        private bool _acceptRunSelection = true;
        private long _projectRevision = 1;

        public void RevokePermission() => _acceptRunSelection = false;

        public void ChangeSelection() => _projectRevision = 2;

        public void RestoreAuthority()
        {
            _acceptRunSelection = true;
            _projectRevision = 1;
        }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var path = request.RequestUri?.AbsolutePath
                ?? throw new InvalidOperationException("The fake Projects request has no absolute path.");
            object body;
            if (path == "/api/authorization/context")
            {
                var permissions = _acceptRunSelection
                    ? ImmutableArray.Create(new ProjectsPermissionGrant("acceptRunSelection", 1))
                    : ImmutableArray<ProjectsPermissionGrant>.Empty;
                body = new ProjectsAuthorizationContext(
                    1,
                    actor.Issuer,
                    actor.Subject,
                    "tenant-1",
                    _acceptRunSelection ? 1 : 2,
                    projectId,
                    runId,
                    [new ProjectsAuthority("project", projectId, permissions)]);
            }
            else if (path == $"/api/projects/{projectId}/runs/{runId}/selection")
            {
                body = new
                {
                    projectId,
                    runId,
                    projectRevision = _projectRevision,
                    projectConfigurationRevision = 1,
                    platformRuntimeRevision = 1,
                    contextRevision = "context-v1"
                };
            }
            else
            {
                throw new InvalidOperationException($"Unexpected fake Projects route '{path}'.");
            }

            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                RequestMessage = request,
                Content = JsonContent.Create(body)
            };
            response.Headers.CacheControl = new CacheControlHeaderValue { NoStore = true };
            return Task.FromResult(response);
        }
    }

    private static async Task<bool> WaitForGraphRowLockWaitAsync(NpgsqlDataSource dataSource) =>
        await WaitForLockWaitAsync(
            dataSource,
            "transactionid",
            "%SELECT graph_revision%backlog_projects%FOR UPDATE%");

    private static async Task<bool> WaitForMigrationLockWaitAsync(NpgsqlDataSource dataSource) =>
        await WaitForLockWaitAsync(
            dataSource,
            "advisory",
            "%agentweaver.coordination.migrate%");

    private static async Task<bool> WaitForLockWaitAsync(
        NpgsqlDataSource dataSource,
        string waitEvent,
        string queryPattern)
    {
        for (var attempt = 0; attempt < 200; attempt++)
        {
            await using var connection = await dataSource.OpenConnectionAsync();
            await using var command = new NpgsqlCommand("""
                SELECT EXISTS (
                    SELECT 1
                    FROM pg_stat_activity
                    WHERE datname = current_database()
                      AND wait_event_type = 'Lock'
                      AND wait_event = @waitEvent
                      AND query LIKE @queryPattern)
                """, connection);
            command.Parameters.AddWithValue("waitEvent", waitEvent);
            command.Parameters.AddWithValue("queryPattern", queryPattern);
            if ((bool)(await command.ExecuteScalarAsync())!)
                return true;
            await Task.Delay(TimeSpan.FromMilliseconds(25));
        }
        return false;
    }

    private async Task InstallClaimRejectionTriggerAsync()
    {
        await using var connection = await _fixture.DataSource.OpenConnectionAsync();
        await using var command = new NpgsqlCommand($"""
            CREATE FUNCTION "{_schema}".reject_backlog_claim() RETURNS trigger
            LANGUAGE plpgsql AS $$
            BEGIN
                IF NEW.task_state = 'claimed' THEN
                    RAISE EXCEPTION 'backlog_claim_rejected';
                END IF;
                RETURN NEW;
            END;
            $$;
            CREATE TRIGGER reject_backlog_claim
            BEFORE UPDATE ON "{_schema}".backlog_tasks
            FOR EACH ROW EXECUTE FUNCTION "{_schema}".reject_backlog_claim();
            """, connection);
        await command.ExecuteNonQueryAsync();
    }

    private sealed class NoPrerequisitesEvidenceReader : IBacklogPrerequisiteEvidenceReader
    {
        public int ReadCount { get; private set; }

        public Task<BacklogPrerequisiteEvidencePreparation> PrepareForClaimAsync(
            CoordinationActor actor,
            AuthorizedRunSelection selection,
            BacklogDependencyGraph graph,
            BacklogTaskReference task,
            CancellationToken cancellationToken)
        {
            Assert.DoesNotContain(graph.Dependencies, edge => edge.Task.TaskId == task.TaskId);
            return Task.FromResult(new BacklogPrerequisiteEvidencePreparation([]));
        }

        public Task<ImmutableArray<BacklogPrerequisiteExecutionSnapshot>> ReadCurrentForClaimAsync(
            NpgsqlConnection connection,
            NpgsqlTransaction transaction,
            CoordinationActor actor,
            AuthorizedRunSelection selection,
            BacklogDependencyGraph graph,
            BacklogTaskReference task,
            BacklogPrerequisiteEvidencePreparation prepared,
            long decisionStateVersion,
            long executionFence,
            CancellationToken cancellationToken)
        {
            Assert.Same(connection, transaction.Connection);
            Assert.DoesNotContain(graph.Dependencies, edge => edge.Task.TaskId == task.TaskId);
            Assert.Empty(prepared.Prerequisites);
            Assert.Equal(1, decisionStateVersion);
            Assert.True(executionFence > 0);
            ReadCount++;
            return Task.FromResult(ImmutableArray<BacklogPrerequisiteExecutionSnapshot>.Empty);
        }
    }

    private sealed class PendingPrerequisiteEvidenceReader(
        BacklogTaskReference prerequisite) : IBacklogPrerequisiteEvidenceReader
    {
        public Task<BacklogPrerequisiteEvidencePreparation> PrepareForClaimAsync(
            CoordinationActor actor,
            AuthorizedRunSelection selection,
            BacklogDependencyGraph graph,
            BacklogTaskReference task,
            CancellationToken cancellationToken)
        {
            Assert.Contains(graph.Dependencies, edge =>
                edge.Task == task && edge.Prerequisite == prerequisite);
            return Task.FromResult(new BacklogPrerequisiteEvidencePreparation([]));
        }

        public Task<ImmutableArray<BacklogPrerequisiteExecutionSnapshot>> ReadCurrentForClaimAsync(
            NpgsqlConnection connection,
            NpgsqlTransaction transaction,
            CoordinationActor actor,
            AuthorizedRunSelection selection,
            BacklogDependencyGraph graph,
            BacklogTaskReference task,
            BacklogPrerequisiteEvidencePreparation prepared,
            long decisionStateVersion,
            long executionFence,
            CancellationToken cancellationToken)
        {
            Assert.Same(connection, transaction.Connection);
            var prerequisiteTask = Assert.Single(graph.Tasks, item => item.Reference == prerequisite);
            return Task.FromResult(ImmutableArray.Create(new BacklogPrerequisiteExecutionSnapshot(
                prerequisite,
                prerequisiteTask.Revision,
                1,
                BacklogPrerequisiteExecutionState.Pending,
                BacklogOutputProofState.NotRequired,
                null)));
        }
    }
}
