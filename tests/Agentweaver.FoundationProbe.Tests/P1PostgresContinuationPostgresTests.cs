using System.Diagnostics;
using System.Text.Json;
using Agentweaver.P1PostgresInitializer;
using Npgsql;
using NpgsqlTypes;
using Xunit;

namespace Agentweaver.FoundationProbe.Tests;

public sealed class P1PostgresContinuationPostgresTests(ProbePostgresFixture fixture)
    : IClassFixture<ProbePostgresFixture>
{
    [Fact]
    public async Task ProviderIdentityGuardIsRequiredByInitializerAndRuntimeGrantPlan()
    {
        await using var state = await ContinuationState.CreateAsync(fixture);
        await state.CreateProjectsPrefixAsync();
        await using var connection = await state.MigrationDataSource.OpenConnectionAsync();
        var service = state.Plan.Services[0];
        InitializerChecks.AssertMutationDenialPlan(state.Plan.Services);
        var head = Assert.Single(service.Tables, table => table.Table == "model_providers");
        var guarded = service with { Tables = [head] };
        var ownerOid = await ScalarAsync<uint>(connection, "SELECT oid FROM pg_catalog.pg_roles WHERE rolname = current_user");
        var runtimeOid = await ScalarAsync<uint>(connection,
            "SELECT oid FROM pg_catalog.pg_roles WHERE rolname = @role", ("role", service.Role));

        async Task AssertInitializerGuardAsync(bool valid)
        {
            await using var transaction = await connection.BeginTransactionAsync();
            var guards = await InitializerChecks.ReadMutationGuardStatesAsync(
                connection, transaction, guarded, CancellationToken.None);
            if (valid)
                InitializerChecks.AssertMutationDenialGuards(guarded, guards, ownerOid, runtimeOid);
            else
                Assert.Throws<InvalidOperationException>(() =>
                    InitializerChecks.AssertMutationDenialGuards(guarded, guards, ownerOid, runtimeOid));
            await transaction.RollbackAsync();
        }

        await AssertInitializerGuardAsync(true);
        await using (var prefix = await state.DataSource.OpenConnectionAsync())
            await state.AssertProjectsPrefixAsync(prefix, true, CancellationToken.None);
        const string drop = "DROP TRIGGER model_providers_id_immutable ON projects_config.model_providers";
        const string create = """
            CREATE TRIGGER model_providers_id_immutable
            BEFORE UPDATE OF provider_id ON projects_config.model_providers
            FOR EACH ROW WHEN (OLD.provider_id IS DISTINCT FROM NEW.provider_id)
            EXECUTE FUNCTION projects_config.reject_immutable_record_mutation()
            """;
        foreach (var mutation in new[]
        {
            "ALTER TABLE projects_config.model_providers DISABLE TRIGGER model_providers_id_immutable",
            drop,
            drop + "; " + create.Replace("UPDATE OF provider_id", "UPDATE OF display_name", StringComparison.Ordinal),
            drop + "; " + create.Replace("IS DISTINCT FROM", "IS NOT DISTINCT FROM", StringComparison.Ordinal),
            drop + "; " + create.Replace("UPDATE OF provider_id", "UPDATE", StringComparison.Ordinal),
        })
        {
            await ExecuteAsync(connection, mutation);
            await AssertInitializerGuardAsync(false);
            await using (var prefix = await state.DataSource.OpenConnectionAsync())
            {
                var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    state.AssertProjectsPrefixAsync(prefix, true, CancellationToken.None));
                Assert.Contains("identity guard", error.Message, StringComparison.Ordinal);
            }
            await ExecuteAsync(connection, "DROP TRIGGER IF EXISTS model_providers_id_immutable ON projects_config.model_providers");
            await ExecuteAsync(connection, create);
        }
        await AssertInitializerGuardAsync(true);

        var referenceTables = service with
        {
            Tables = service.Tables.Where(table =>
                table.Table is "model_providers" or "model_provider_reference_reservations").ToArray(),
        };
        foreach (var mutation in new[]
        {
            "DROP TRIGGER model_providers_reference_guard ON projects_config.model_providers",
            "ALTER TABLE projects_config.model_providers DISABLE TRIGGER model_providers_reference_guard",
            "DROP TRIGGER model_provider_reference_cross_table_guard ON projects_config.model_provider_reference_reservations",
            "ALTER TABLE projects_config.model_provider_reference_reservations DISABLE TRIGGER model_provider_reference_cross_table_guard",
            "CREATE OR REPLACE FUNCTION projects_config.guard_model_provider_reference_cross_table() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN RETURN NEW; END $$",
        })
        {
            await using var transaction = await connection.BeginTransactionAsync();
            var baseline = await InitializerChecks.ReadMutationGuardStatesAsync(
                connection, transaction, referenceTables, CancellationToken.None);
            InitializerChecks.AssertMutationDenialGuards(referenceTables, baseline, ownerOid, runtimeOid);
            await using (var command = new NpgsqlCommand(mutation, connection, transaction))
                await command.ExecuteNonQueryAsync();
            var changed = await InitializerChecks.ReadMutationGuardStatesAsync(
                connection, transaction, referenceTables, CancellationToken.None);
            Assert.Throws<InvalidOperationException>(() =>
                InitializerChecks.AssertMutationDenialGuards(referenceTables, changed, ownerOid, runtimeOid));
            await transaction.RollbackAsync();
        }

        var removalTable = service with
        {
            Tables = [service.Tables.Single(table => table.Table == "model_provider_removals")],
        };
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            var removalGuards = await InitializerChecks.ReadMutationGuardStatesAsync(
                connection, transaction, removalTable, CancellationToken.None);
            InitializerChecks.AssertMutationDenialGuards(removalTable, removalGuards, ownerOid, runtimeOid);
            var completionGuard = Assert.Single(removalGuards,
                guard => guard.TriggerName == "model_provider_removals_completion_consistency");
            Assert.True(completionGuard.Deferrable);
            Assert.True(completionGuard.InitiallyDeferred);
            var nonDeferrable = removalGuards.Select(guard =>
                guard.TriggerName == "model_provider_removals_completion_consistency"
                    ? guard with { Deferrable = false, InitiallyDeferred = false }
                    : guard).ToArray();
            Assert.Throws<InvalidOperationException>(() =>
                InitializerChecks.AssertMutationDenialGuards(removalTable, nonDeferrable, ownerOid, runtimeOid));
            await transaction.RollbackAsync();
        }
    }

    [Fact]
    public async Task FreshProjectsInitializationMigratesAsDedicatedOwnerAndPreservesSetMembership()
    {
        await using var state = await ContinuationState.CreateAsync(fixture);
        await state.GrantProjectsMigrationOwnerSetMembershipAsync();
        await state.CreatePrincipalFunctionAsync();

        await using var connection = await state.DataSource.OpenConnectionAsync();
        await P1PostgresContinuation.AssertProjectsMigrationOwnerReadyAsync(
            connection, state.OperatorName, CancellationToken.None);
        await P1PostgresContinuation.MigrateProjectsConfigAsDedicatedOwnerAsync(
            connection, state.Plan.Services[0], CancellationToken.None);
        await state.AssertProjectsPrefixAsync(
            connection, requireOnlyProjectsSchema: true, CancellationToken.None);
        Assert.False(await ScalarAsync<bool>(connection, """
            SELECT EXISTS (
                SELECT 1 FROM pg_catalog.aclexplode(
                    (SELECT datacl FROM pg_catalog.pg_database WHERE datname = current_database())) acl
                WHERE acl.grantee = (SELECT oid FROM pg_catalog.pg_roles
                    WHERE rolname = @owner))
            """, ("owner", P1PostgresContinuation.ProjectsConfigMigrationOwner)));
        Assert.True(await ScalarAsync<bool>(connection, """
            SELECT EXISTS (
                SELECT 1 FROM pg_catalog.pg_auth_members
                WHERE roleid = (SELECT oid FROM pg_catalog.pg_roles WHERE rolname = @owner)
                  AND member = (SELECT oid FROM pg_catalog.pg_roles WHERE rolname = current_user))
            """, ("owner", P1PostgresContinuation.ProjectsConfigMigrationOwner)));
    }

    [Fact]
    public async Task SeparateTargetProjectsMigrationConnectIsExactAndRepairIsIdempotent()
    {
        await using var state = await ContinuationState.CreateAsync(fixture);
        await state.GrantProjectsMigrationOwnerSetMembershipAsync();
        await state.CreatePrincipalFunctionAsync();
        await using (var admin = await state.TargetAdminDataSource.OpenConnectionAsync())
            await ExecuteAsync(admin,
                $"REVOKE CONNECT ON DATABASE {InitializerChecks.Quote(state.Plan.Target.Database)} FROM PUBLIC");

        await using var connection = await state.DataSource.OpenConnectionAsync();
        await P1PostgresContinuation.AssertProjectsMigrationOwnerReadyAsync(
            connection, state.OperatorName, CancellationToken.None);
        await P1PostgresContinuation.MigrateProjectsConfigAsDedicatedOwnerAsync(
            connection, state.Plan.Services[0], CancellationToken.None,
            state.Plan.Target.Database, state.OperatorName);

        Assert.True(await ScalarAsync<bool>(connection, """
            SELECT count(*) = 1 AND bool_and(
                a.grantor = (SELECT oid FROM pg_catalog.pg_roles WHERE rolname = current_user)
                AND privilege_type = 'CONNECT' AND NOT is_grantable)
            FROM pg_catalog.pg_database d
            CROSS JOIN LATERAL pg_catalog.aclexplode(d.datacl) a
            WHERE d.datname = current_database()
              AND a.grantee = (SELECT oid FROM pg_catalog.pg_roles WHERE rolname = @owner)
            """, ("owner", P1PostgresContinuation.ProjectsConfigMigrationOwner)));
        Assert.True(await ScalarAsync<bool>(connection, """
            SELECT pg_catalog.has_database_privilege(@owner, current_database(), 'CONNECT')
            """, ("owner", P1PostgresContinuation.ProjectsConfigMigrationOwner)));

        await using var repair = await connection.BeginTransactionAsync();
        Assert.False(await P1PostgresContinuation.GrantProjectsMigrationConnectAsync(
            connection, repair, state.Plan.Target.Database, state.OperatorName, CancellationToken.None));
        await repair.CommitAsync();
        Assert.True(await ScalarAsync<bool>(connection, """
            SELECT count(*) = 1 AND bool_and(
                privilege_type = 'CONNECT' AND NOT is_grantable)
            FROM pg_catalog.pg_database d
            CROSS JOIN LATERAL pg_catalog.aclexplode(d.datacl) a
            WHERE d.datname = current_database()
              AND a.grantee = (SELECT oid FROM pg_catalog.pg_roles WHERE rolname = @owner)
            """, ("owner", P1PostgresContinuation.ProjectsConfigMigrationOwner)));
    }

    [Fact]
    public async Task InitializedProjectsSchemaRepairAddsOnlyConnectAndIsIdempotent()
    {
        await using var state = await ContinuationState.CreateAsync(fixture);
        await state.CreateProjectsPrefixAsync();
        await using (var admin = await state.TargetAdminDataSource.OpenConnectionAsync())
            await ExecuteAsync(admin,
                $"REVOKE CONNECT ON DATABASE {InitializerChecks.Quote(state.Plan.Target.Database)} FROM PUBLIC");

        await using var connection = await state.DataSource.OpenConnectionAsync();
        await using (var repair = await connection.BeginTransactionAsync())
        {
            Assert.True(await P1PostgresContinuation.GrantProjectsMigrationConnectAsync(
                connection, repair, state.Plan.Target.Database, state.OperatorName, CancellationToken.None));
            await repair.CommitAsync();
        }

        Assert.True(await ScalarAsync<bool>(connection, """
            SELECT count(*) = 1 AND bool_and(
                a.privilege_type = 'CONNECT'
                AND a.grantor = (SELECT oid FROM pg_catalog.pg_roles WHERE rolname = current_user)
                AND NOT a.is_grantable)
            FROM pg_catalog.pg_database d
            CROSS JOIN LATERAL pg_catalog.aclexplode(d.datacl) a
            WHERE d.datname = current_database()
              AND a.grantee = (SELECT oid FROM pg_catalog.pg_roles WHERE rolname = @owner)
            """, ("owner", P1PostgresContinuation.ProjectsConfigMigrationOwner)));
        Assert.True(await ScalarAsync<bool>(connection, """
            SELECT pg_catalog.has_database_privilege(@owner, current_database(), 'CONNECT')
            """, ("owner", P1PostgresContinuation.ProjectsConfigMigrationOwner)));

        await using var retry = await connection.BeginTransactionAsync();
        Assert.False(await P1PostgresContinuation.GrantProjectsMigrationConnectAsync(
            connection, retry, state.Plan.Target.Database, state.OperatorName, CancellationToken.None));
        await retry.CommitAsync();
    }

    [Fact]
    public async Task ProjectsMigrationConnectRepairRejectsWrongDatabaseBeforeGranting()
    {
        await using var state = await ContinuationState.CreateAsync(fixture);
        await state.CreateProjectsPrefixAsync();
        await using var connection = await state.DataSource.OpenConnectionAsync();
        await using var repair = await connection.BeginTransactionAsync();

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            P1PostgresContinuation.GrantProjectsMigrationConnectAsync(
                connection, repair, "another_database", state.OperatorName, CancellationToken.None));
        await repair.RollbackAsync();
        Assert.False(await ScalarAsync<bool>(connection, """
            SELECT EXISTS (
                SELECT 1 FROM pg_catalog.aclexplode(
                    (SELECT datacl FROM pg_catalog.pg_database WHERE datname = current_database())) acl
                WHERE acl.grantee = (SELECT oid FROM pg_catalog.pg_roles
                    WHERE rolname = @owner))
            """, ("owner", P1PostgresContinuation.ProjectsConfigMigrationOwner)));
    }

    [Fact]
    public async Task FreshProjectsConnectGrantFailureRollsBackSchemaCreation()
    {
        await using var state = await ContinuationState.CreateAsync(fixture);
        await state.GrantProjectsMigrationOwnerSetMembershipAsync();
        await state.CreatePrincipalFunctionAsync();
        await using (var admin = await state.TargetAdminDataSource.OpenConnectionAsync())
        {
            await ExecuteAsync(admin,
                $"REVOKE CONNECT ON DATABASE {InitializerChecks.Quote(state.Plan.Target.Database)} FROM PUBLIC");
            await ExecuteAsync(admin,
                $"GRANT TEMPORARY ON DATABASE {InitializerChecks.Quote(state.Plan.Target.Database)} TO {InitializerChecks.Quote(P1PostgresContinuation.ProjectsConfigMigrationOwner)}");
        }

        await using var connection = await state.DataSource.OpenConnectionAsync();
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            P1PostgresContinuation.MigrateProjectsConfigAsDedicatedOwnerAsync(
                connection, state.Plan.Services[0], CancellationToken.None,
                state.Plan.Target.Database, state.OperatorName));

        Assert.Contains("other than the exact CONNECT grant", failure.Message, StringComparison.Ordinal);
        Assert.False(await ScalarAsync<bool>(connection, """
            SELECT EXISTS (
                SELECT 1 FROM pg_catalog.pg_namespace WHERE nspname = 'projects_config')
            """));
        Assert.False(await ScalarAsync<bool>(connection, """
            SELECT EXISTS (
                SELECT 1 FROM pg_catalog.aclexplode(
                    (SELECT datacl FROM pg_catalog.pg_database WHERE datname = current_database())) acl
                WHERE acl.grantee = (SELECT oid FROM pg_catalog.pg_roles
                    WHERE rolname = @owner)
                  AND acl.privilege_type = 'CONNECT')
            """, ("owner", P1PostgresContinuation.ProjectsConfigMigrationOwner)));
    }

    [Fact]
    public async Task PendingHistoryVerificationTemporarilyAssumesProjectsOwnerWithoutPersistingMembership()
    {
        await using var state = await ContinuationState.CreateAsync(fixture);
        await state.EnableTemporaryRoleGrantForTestAsync();
        await state.CreatePrincipalFunctionAsync();

        await using var connection = await state.DataSource.OpenConnectionAsync();
        await P1PostgresContinuation.AssertProjectsMigrationOwnerReadyAsync(
            connection, state.OperatorName, CancellationToken.None);
        await P1PostgresContinuation.MigrateProjectsConfigAsDedicatedOwnerAsync(
            connection, state.Plan.Services[0], CancellationToken.None);
        await P1PostgresContinuation.VerifyServiceMigrationsAsync(
            state.DataSource, state.Plan.Services[0], CancellationToken.None);

        Assert.Equal(state.OperatorName, await ScalarAsync<string>(connection, "SELECT current_user"));
        Assert.False(await ScalarAsync<bool>(connection, """
            SELECT EXISTS (
                SELECT 1 FROM pg_catalog.pg_auth_members
                WHERE roleid = (SELECT oid FROM pg_catalog.pg_roles WHERE rolname = @owner)
                  AND member = (SELECT oid FROM pg_catalog.pg_roles WHERE rolname = current_user))
            """, ("owner", P1PostgresContinuation.ProjectsConfigMigrationOwner)));
    }

    [Fact]
    public async Task FreshProjectsInitializationFailsBeforeWritesWithoutSetMembershipAndRollsBackMigrationFailure()
    {
        await using var state = await ContinuationState.CreateAsync(fixture);
        await using var connection = await state.DataSource.OpenConnectionAsync();
        var permissionFailure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            P1PostgresContinuation.AssertProjectsMigrationOwnerReadyAsync(
                connection, state.OperatorName, CancellationToken.None));
        Assert.Contains("must have SET permission", permissionFailure.Message, StringComparison.Ordinal);
        Assert.False(await ScalarAsync<bool>(connection, """
            SELECT EXISTS (
                SELECT 1 FROM pg_catalog.pg_namespace WHERE nspname = 'projects_config')
            """));
        Assert.False(await ScalarAsync<bool>(connection, """
            SELECT pg_catalog.pg_has_role(current_user, @owner, 'SET')
            """, ("owner", P1PostgresContinuation.ProjectsConfigMigrationOwner)));

        await state.EnableTemporaryRoleGrantForTestAsync();
        await P1PostgresContinuation.AssertProjectsMigrationOwnerReadyAsync(
            connection, state.OperatorName, CancellationToken.None);
        Assert.False(await ScalarAsync<bool>(connection, """
            SELECT EXISTS (
                SELECT 1 FROM pg_catalog.pg_auth_members
                WHERE roleid = (SELECT oid FROM pg_catalog.pg_roles WHERE rolname = @owner)
                  AND member = (SELECT oid FROM pg_catalog.pg_roles WHERE rolname = current_user))
            """, ("owner", P1PostgresContinuation.ProjectsConfigMigrationOwner)));
        await using (var admin = await state.TargetAdminDataSource.OpenConnectionAsync())
            await ExecuteAsync(admin, $"DROP ROLE {InitializerChecks.Quote(state.Plan.Services[0].Role)}");

        var failure = await Assert.ThrowsAsync<PostgresException>(() =>
            P1PostgresContinuation.MigrateProjectsConfigAsDedicatedOwnerAsync(
                connection, state.Plan.Services[0], CancellationToken.None));

        Assert.Equal(PostgresErrorCodes.UndefinedObject, failure.SqlState);
        Assert.False(await ScalarAsync<bool>(connection, """
            SELECT EXISTS (
                SELECT 1 FROM pg_catalog.pg_namespace WHERE nspname = 'projects_config')
            """));
        Assert.False(await ScalarAsync<bool>(connection, """
            SELECT EXISTS (
                SELECT 1 FROM pg_catalog.pg_auth_members
                WHERE roleid = (SELECT oid FROM pg_catalog.pg_roles WHERE rolname = @owner)
                  AND member = (SELECT oid FROM pg_catalog.pg_roles WHERE rolname = current_user))
            """, ("owner", P1PostgresContinuation.ProjectsConfigMigrationOwner)));
    }

    [Fact]
    public async Task ContinuationMigratesAllServicesFromTheExactProjectsPrefixWithRuntimeGrants()
    {
        await using var state = await ContinuationState.CreateAsync(fixture);
        await state.CreateProjectsPrefixAsync();

        var completed = new List<ServicePlan>();
        var stages = new List<string>();

        async Task VerifyBeforeEachSchemaAsync()
        {
            await using var connection = await state.DataSource.OpenConnectionAsync();
            await state.AssertProjectsPrefixAsync(
                connection, requireOnlyProjectsSchema: completed.Count == 0, CancellationToken.None);
            foreach (var service in completed)
            {
                await P1PostgresContinuation.VerifyServiceMigrationsAsync(
                    state.DataSource, service, CancellationToken.None);
                await AssertSchemaOwnedAndRuntimeDeniedAsync(
                    connection, service, state);
            }
        }

        async Task VerifyOwnedObjectsAsync(ServicePlan service)
        {
            await using var connection = await state.DataSource.OpenConnectionAsync();
            await AssertSchemaOwnedAndRuntimeDeniedAsync(
                connection, service, state);
            completed.Add(service);
        }

        await P1PostgresContinuation.MigrateRemainingServicesAsync(
            state.DataSource,
            state.Plan,
            state.OperatorName,
            stage =>
            {
                stages.Add(stage);
                return Task.CompletedTask;
            },
            VerifyBeforeEachSchemaAsync,
            VerifyOwnedObjectsAsync,
            CancellationToken.None);

        Assert.Equal(state.Plan.Services.Skip(1).SelectMany(service =>
            new[] { $"{service.Service}:schema_created", $"{service.Service}:migrated", $"{service.Service}:exact_inventory_checked" }),
            stages);
        Assert.Equal(state.Plan.Services.Skip(1), completed);

        await using var finalConnection = await state.DataSource.OpenConnectionAsync();
        await state.AssertProjectsPrefixAsync(
            finalConnection, requireOnlyProjectsSchema: false, CancellationToken.None);
        foreach (var service in state.Plan.Services)
        {
            await state.VerifyServiceMigrationsAsync(service, CancellationToken.None);
            await AssertSchemaOwnedAndRuntimeDeniedAsync(
                finalConnection, service, state);
        }
        await using var adminConnection = await state.TargetAdminDataSource.OpenConnectionAsync();
        await AssertOwnerOnlyPrivilegesAbsentAsync(adminConnection, state);
    }

    [Fact]
    public async Task ContinuationRejectsAnOwnerOnlyTableGrantBeforeCreatingAnotherServiceSchema()
    {
        await using var state = await ContinuationState.CreateAsync(fixture);
        await state.CreateProjectsPrefixAsync();

        await using var connection = await state.DataSource.OpenConnectionAsync();
        await state.AssertProjectsPrefixAsync(
            connection, requireOnlyProjectsSchema: true, CancellationToken.None);
        await using var migrationConnection = await state.MigrationDataSource.OpenConnectionAsync();
        await ExecuteAsync(migrationConnection,
            $"GRANT SELECT ON TABLE projects_config.project_setup_operations TO {InitializerChecks.Quote(state.RuntimeRoles[0])}");

        var stages = new List<string>();
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            P1PostgresContinuation.MigrateRemainingServicesAsync(
                state.DataSource,
                state.Plan,
                state.OperatorName,
                stage =>
                {
                    stages.Add(stage);
                    return Task.CompletedTask;
                },
                () => state.AssertProjectsPrefixAsync(
                    connection, requireOnlyProjectsSchema: true, CancellationToken.None),
                _ => Task.CompletedTask,
                CancellationToken.None));

        Assert.Contains("reviewed plan", failure.Message, StringComparison.Ordinal);
        Assert.Empty(stages);
        await using var verify = await state.DataSource.OpenConnectionAsync();
        Assert.True(await ScalarAsync<bool>(verify, """
            SELECT NOT EXISTS (
                SELECT 1 FROM pg_catalog.pg_namespace
                WHERE nspname = ANY(@schemas))
            """, ("schemas", state.Plan.Services.Skip(1).Select(service => service.Schema).ToArray())));
    }

    [Fact]
    public async Task ContinuationRejectsAnExplicitRuntimeFunctionGrantBeforeCreatingAnotherServiceSchema()
    {
        await using var state = await ContinuationState.CreateAsync(fixture);
        await state.CreateProjectsPrefixAsync();

        await using var connection = await state.DataSource.OpenConnectionAsync();
        await state.AssertProjectsPrefixAsync(
            connection, requireOnlyProjectsSchema: true, CancellationToken.None);
        await using var migrationConnection = await state.MigrationDataSource.OpenConnectionAsync();
        await ExecuteAsync(migrationConnection, $"""
            GRANT EXECUTE ON FUNCTION projects_config.reject_project_setup_operation_mutation()
            TO {InitializerChecks.Quote(state.RuntimeRoles[0])}
            """);

        var stages = new List<string>();
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            P1PostgresContinuation.MigrateRemainingServicesAsync(
                state.DataSource,
                state.Plan,
                state.OperatorName,
                stage =>
                {
                    stages.Add(stage);
                    return Task.CompletedTask;
                },
                () => state.AssertProjectsPrefixAsync(
                    connection, requireOnlyProjectsSchema: true, CancellationToken.None),
                _ => Task.CompletedTask,
                CancellationToken.None));

        Assert.Contains("EXECUTE", failure.Message, StringComparison.Ordinal);
        Assert.Empty(stages);
        await using var verify = await state.DataSource.OpenConnectionAsync();
        Assert.True(await ScalarAsync<bool>(verify, """
            SELECT NOT EXISTS (
                SELECT 1 FROM pg_catalog.pg_namespace
                WHERE nspname = ANY(@schemas))
            """, ("schemas", state.Plan.Services.Skip(1).Select(service => service.Schema).ToArray())));
    }

    [Theory]
    [InlineData("environment")]
    [InlineData("knowledge")]
    public async Task ContinuationRejectsRuntimeFunctionGrantOnMigratedServiceBeforeCreatingNextSchema(
        string grantedService)
    {
        await using var state = await ContinuationState.CreateAsync(fixture);
        await state.CreateProjectsPrefixAsync();

        var completed = new List<ServicePlan>();
        var stages = new List<string>();

        async Task VerifyBeforeEachSchemaAsync()
        {
            await using var connection = await state.DataSource.OpenConnectionAsync();
            await state.AssertProjectsPrefixAsync(
                connection, requireOnlyProjectsSchema: completed.Count == 0, CancellationToken.None);
            foreach (var service in completed)
            {
                await P1PostgresContinuation.VerifyServiceMigrationsAsync(
                    state.DataSource, service, CancellationToken.None);
                await AssertSchemaOwnedAndRuntimeDeniedAsync(connection, service, state);
            }
        }

        async Task VerifyOwnedObjectsAsync(ServicePlan service)
        {
            await using var connection = await state.DataSource.OpenConnectionAsync();
            await AssertSchemaOwnedAndRuntimeDeniedAsync(connection, service, state);
            if (service.Service == grantedService)
            {
                var function = service.Functions.First();
                await ExecuteAsync(connection, $"""
                    GRANT EXECUTE ON FUNCTION {InitializerChecks.Quote(service.Schema)}.{function.Signature}
                    TO {InitializerChecks.Quote(service.Role)}
                    """);
            }
            completed.Add(service);
        }

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            P1PostgresContinuation.MigrateRemainingServicesAsync(
                state.DataSource,
                state.Plan,
                state.OperatorName,
                stage =>
                {
                    stages.Add(stage);
                    return Task.CompletedTask;
                },
                VerifyBeforeEachSchemaAsync,
                VerifyOwnedObjectsAsync,
                CancellationToken.None));

        Assert.Contains("EXECUTE", failure.Message, StringComparison.Ordinal);
        var nextServices = state.Plan.Services
            .SkipWhile(service => service.Service != grantedService).Skip(1).ToArray();
        foreach (var service in nextServices)
            Assert.DoesNotContain($"{service.Service}:schema_created", stages);
        await using var verify = await state.DataSource.OpenConnectionAsync();
        Assert.True(await ScalarAsync<bool>(verify, """
            SELECT NOT EXISTS (
                SELECT 1 FROM pg_catalog.pg_namespace
                WHERE nspname = ANY(@schemas))
            """, ("schemas", nextServices.Select(service => service.Schema).ToArray())));
    }

    [Fact]
    public async Task ContinuationRejectsGrantedViewsBeforeCreatingAnotherServiceSchema()
    {
        await using var state = await ContinuationState.CreateAsync(fixture);
        await state.CreateProjectsPrefixAsync();

        await using var connection = await state.DataSource.OpenConnectionAsync();
        await using var migrationConnection = await state.MigrationDataSource.OpenConnectionAsync();
        await ExecuteAsync(migrationConnection, """
            CREATE VIEW projects_config.project_setup_operations_view AS
                SELECT * FROM projects_config.project_setup_operations;
            CREATE MATERIALIZED VIEW projects_config.project_setup_operations_snapshot AS
                SELECT * FROM projects_config.project_setup_operations;
            """);
        await ExecuteAsync(migrationConnection, $"""
            GRANT SELECT ON TABLE
                projects_config.project_setup_operations_view,
                projects_config.project_setup_operations_snapshot
            TO {InitializerChecks.Quote(state.RuntimeRoles[0])}
            """);

        var stages = new List<string>();
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            P1PostgresContinuation.MigrateRemainingServicesAsync(
                state.DataSource,
                state.Plan,
                state.OperatorName,
                stage =>
                {
                    stages.Add(stage);
                    return Task.CompletedTask;
                },
                () => state.AssertProjectsPrefixAsync(
                    connection, requireOnlyProjectsSchema: true, CancellationToken.None),
                _ => Task.CompletedTask,
                CancellationToken.None));

        Assert.Contains("unexpected or foreign-owned objects", failure.Message, StringComparison.Ordinal);
        Assert.Empty(stages);
        await using var verify = await state.DataSource.OpenConnectionAsync();
        Assert.True(await ScalarAsync<bool>(verify, """
            SELECT NOT EXISTS (
                SELECT 1 FROM pg_catalog.pg_namespace
                WHERE nspname = ANY(@schemas))
            """, ("schemas", state.Plan.Services.Skip(1).Select(service => service.Schema).ToArray())));
    }

    private static async Task AssertSchemaOwnedAndRuntimeDeniedAsync(
        NpgsqlConnection connection,
        ServicePlan service,
        ContinuationState state)
    {
        if (service.Service == "projects-config")
        {
            await state.AssertProjectsPrefixAsync(connection, requireOnlyProjectsSchema: false, CancellationToken.None);
            return;
        }

        await P1PostgresContinuation.AssertOwnedObjectsAsync(
            connection, service, state.OperatorName, CancellationToken.None);
        await using var command = new NpgsqlCommand("""
            SELECT namespace.nspowner = @owner_oid
              AND NOT EXISTS (
                SELECT 1 FROM pg_catalog.pg_class relation
                WHERE relation.relnamespace = namespace.oid
                  AND relation.relkind IN ('r', 'p', 'f', 'S', 'v', 'm')
                  AND relation.relowner <> namespace.nspowner)
              AND NOT EXISTS (
                SELECT 1 FROM pg_catalog.pg_proc function
                WHERE function.pronamespace = namespace.oid
                  AND function.proowner <> namespace.nspowner)
              AND NOT EXISTS (
                SELECT 1
                FROM unnest(@roles) AS runtime(role_name)
                CROSS JOIN unnest(ARRAY['USAGE', 'CREATE']) AS privilege(name)
                WHERE pg_catalog.has_schema_privilege(runtime.role_name, namespace.nspname, privilege.name))
              AND NOT EXISTS (
                SELECT 1
                FROM pg_catalog.pg_class relation
                CROSS JOIN unnest(@roles) AS runtime(role_name)
                CROSS JOIN unnest(ARRAY['SELECT', 'INSERT', 'UPDATE', 'DELETE', 'TRUNCATE', 'REFERENCES', 'TRIGGER']) AS privilege(name)
                WHERE relation.relnamespace = namespace.oid
                  AND relation.relkind IN ('r', 'p', 'f', 'v', 'm')
                  AND pg_catalog.has_table_privilege(runtime.role_name, relation.oid, privilege.name))
              AND NOT EXISTS (
                SELECT 1
                FROM pg_catalog.pg_class sequence
                CROSS JOIN unnest(@roles) AS runtime(role_name)
                CROSS JOIN unnest(ARRAY['USAGE', 'SELECT', 'UPDATE']) AS privilege(name)
                WHERE sequence.relnamespace = namespace.oid
                  AND sequence.relkind = 'S'
                  AND pg_catalog.has_sequence_privilege(runtime.role_name, sequence.oid, privilege.name))
            FROM pg_catalog.pg_namespace namespace
            WHERE namespace.nspname = @schema
            """, connection);
        command.Parameters.AddWithValue("schema", service.Schema);
        command.Parameters.AddWithValue("owner_oid", NpgsqlDbType.Oid, state.OperatorOid);
        command.Parameters.AddWithValue("roles", state.RuntimeRoles);
        Assert.True(await command.ExecuteScalarAsync() is true,
            $"Objects in {service.Schema} must be operator-owned and have no runtime grants.");
        await P1PostgresContinuation.AssertServiceUnprivilegedAsync(
            connection, service, await state.ReadPrincipalsAsync(connection, CancellationToken.None),
            state.OperatorOid, CancellationToken.None);
    }

    private static async Task AssertOwnerOnlyPrivilegesAbsentAsync(
        NpgsqlConnection connection,
        ContinuationState state)
    {
        foreach (var role in state.RuntimeRoles)
        {
            Assert.False(await ScalarAsync<bool>(connection, """
                SELECT EXISTS (
                    SELECT 1
                    FROM unnest(ARRAY['SELECT', 'INSERT', 'UPDATE', 'DELETE', 'TRUNCATE', 'REFERENCES', 'TRIGGER']) AS privilege(name)
                    WHERE pg_catalog.has_table_privilege(@role, 'projects_config.project_setup_operations', privilege.name))
                """, ("role", role)));
            Assert.False(await ScalarAsync<bool>(connection, """
                SELECT EXISTS (
                    SELECT 1
                    FROM unnest(ARRAY['USAGE', 'SELECT', 'UPDATE']) AS privilege(name)
                    WHERE pg_catalog.has_sequence_privilege(
                        @role, 'projects_config.platform_runtime_revisions_revision_seq', privilege.name))
                """, ("role", role)));
        }
    }

    private static async Task<T> ScalarAsync<T>(
        NpgsqlConnection connection,
        string sql,
        params (string Name, object Value)[] parameters)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var (name, value) in parameters)
            command.Parameters.AddWithValue(name, value);
        return (T)(await command.ExecuteScalarAsync())!;
    }

    private static async Task ExecuteAsync(NpgsqlConnection connection, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    private sealed class ContinuationState(
        NpgsqlDataSource adminDataSource,
        NpgsqlDataSource targetAdminDataSource,
        NpgsqlDataSource dataSource,
        NpgsqlDataSource migrationDataSource,
        string databaseName,
        string metadataSchema,
        string operatorName,
        uint operatorOid,
        PostgresPlan plan) : IAsyncDisposable
    {
        private const string TenantId = "11111111-1111-1111-1111-111111111111";
        private const string MigrationOwner = "agentweaver-id-projects-config-migration";

        public NpgsqlDataSource DataSource { get; } = dataSource;
        public NpgsqlDataSource TargetAdminDataSource { get; } = targetAdminDataSource;
        public NpgsqlDataSource MigrationDataSource { get; } = migrationDataSource;
        public string OperatorName { get; } = operatorName;
        public uint OperatorOid { get; } = operatorOid;
        public PostgresPlan Plan { get; } = plan;
        public string[] RuntimeRoles { get; } = plan.Services.Select(service => service.Role).ToArray();

        public async Task GrantProjectsMigrationOwnerSetMembershipAsync()
        {
            await using var admin = await TargetAdminDataSource.OpenConnectionAsync();
            await ExecuteAsync(admin, $"""
                GRANT {InitializerChecks.Quote(MigrationOwner)} TO {InitializerChecks.Quote(OperatorName)}
                WITH INHERIT FALSE, SET TRUE
                """);
        }

        public async Task EnableTemporaryRoleGrantForTestAsync()
        {
            await using var admin = await TargetAdminDataSource.OpenConnectionAsync();
            await ExecuteAsync(admin,
                $"ALTER ROLE {InitializerChecks.Quote(OperatorName)} SUPERUSER");
        }

        public static async Task<ContinuationState> CreateAsync(ProbePostgresFixture fixture)
        {
            var suffix = Guid.NewGuid().ToString("N")[..12];
            var databaseName = $"p1db_{suffix}";
            var operatorName = $"p1op_{suffix}";
            var metadataSchema = $"p1meta_{suffix}";
            var password = Guid.NewGuid().ToString("N");
            var plan = await CreatePlanAsync(fixture.ConnectionString, databaseName, operatorName, suffix);

            await using (var admin = await fixture.AdminDataSource.OpenConnectionAsync())
            {
                await ExecuteAsync(admin, $"""
                    CREATE ROLE {InitializerChecks.Quote(MigrationOwner)}
                    LOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION NOBYPASSRLS NOINHERIT
                    """);
                await ExecuteAsync(admin, $"""
                    CREATE ROLE {InitializerChecks.Quote(operatorName)}
                    LOGIN PASSWORD '{password}'
                    NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION NOBYPASSRLS NOINHERIT
                    """);
                await ExecuteAsync(admin,
                    $"CREATE DATABASE {InitializerChecks.Quote(databaseName)} OWNER {InitializerChecks.Quote(operatorName)}");
                foreach (var service in plan.Services)
                {
                    await ExecuteAsync(admin, $"""
                        CREATE ROLE {InitializerChecks.Quote(service.Role)}
                        LOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION NOBYPASSRLS NOINHERIT
                        """);
                    await ExecuteAsync(admin, $"""
                        GRANT {InitializerChecks.Quote(service.Role)} TO {InitializerChecks.Quote(operatorName)}
                        WITH ADMIN OPTION, INHERIT FALSE, SET FALSE
                        """);
                }
            }

            var connectionString = new NpgsqlConnectionStringBuilder(fixture.ConnectionString)
            {
                Database = databaseName,
                Username = operatorName,
                Password = password,
                Pooling = false,
            }.ConnectionString;
            var dataSource = NpgsqlDataSource.Create(connectionString);
            var targetAdminDataSource = NpgsqlDataSource.Create(
                new NpgsqlConnectionStringBuilder(fixture.ConnectionString)
                {
                    Database = databaseName,
                    Pooling = false,
                }.ConnectionString);
            var migrationConnectionString = new NpgsqlConnectionStringBuilder(fixture.ConnectionString)
            {
                Database = databaseName,
                Options = $"-c role={MigrationOwner}",
                Pooling = false,
            }.ConnectionString;
            var migrationDataSource = NpgsqlDataSource.Create(migrationConnectionString);
            await using var connection = await dataSource.OpenConnectionAsync();
            var operatorOid = await ScalarAsync<uint>(
                connection, "SELECT oid FROM pg_catalog.pg_roles WHERE rolname = current_user");
            return new ContinuationState(
                fixture.AdminDataSource, targetAdminDataSource, dataSource, migrationDataSource, databaseName, metadataSchema,
                operatorName, operatorOid, plan);
        }

        public async Task CreateProjectsPrefixAsync()
        {
            await GrantProjectsMigrationOwnerSetMembershipAsync();
            await using (var admin = await TargetAdminDataSource.OpenConnectionAsync())
            {
                await ExecuteAsync(admin,
                    $"CREATE SCHEMA projects_config AUTHORIZATION {InitializerChecks.Quote(MigrationOwner)}");
                await ExecuteAsync(admin, "REVOKE ALL ON SCHEMA projects_config FROM PUBLIC");
            }
            await CreatePrincipalFunctionAsync();

            await P1PostgresContinuation.MigrateServiceAsync(
                MigrationDataSource, Plan.Services[0], CancellationToken.None);
            await VerifyServiceMigrationsAsync(Plan.Services[0], CancellationToken.None);
        }

        public async Task CreatePrincipalFunctionAsync()
        {
            await using (var connection = await DataSource.OpenConnectionAsync())
                await ExecuteAsync(connection, BuildPrincipalFunctionSql());
        }

        public Task VerifyServiceMigrationsAsync(
            ServicePlan service,
            CancellationToken cancellationToken) =>
            P1PostgresContinuation.VerifyServiceMigrationsAsync(
                DataSource, service, cancellationToken);

        public async Task AssertProjectsPrefixAsync(
            NpgsqlConnection connection,
            bool requireOnlyProjectsSchema,
            CancellationToken cancellationToken)
        {
            var principals = await ReadPrincipalsAsync(connection, cancellationToken);
            await P1PostgresContinuation.AssertProjectsPrefixAsync(
                connection, Plan, principals, OperatorOid, OperatorName,
                TenantId, cancellationToken, requireOnlyProjectsSchema);
            Assert.Equal(OperatorName, await ScalarAsync<string>(connection, "SELECT current_user"));
        }

        public Task<RuntimePrincipal[]> ReadPrincipalsAsync(
            NpgsqlConnection connection,
            CancellationToken cancellationToken) =>
            P1PostgresContinuation.ReadPrincipalsAsync(
                connection, null, Plan, cancellationToken,
                $"{InitializerChecks.Quote(metadataSchema)}.principals");

        public async ValueTask DisposeAsync()
        {
            await MigrationDataSource.DisposeAsync();
            await DataSource.DisposeAsync();
            await TargetAdminDataSource.DisposeAsync();
            await using var admin = await adminDataSource.OpenConnectionAsync();
            await ExecuteAsync(admin, $"DROP DATABASE IF EXISTS {InitializerChecks.Quote(databaseName)}");
            foreach (var role in RuntimeRoles)
                await ExecuteAsync(admin, $"DROP ROLE IF EXISTS {InitializerChecks.Quote(role)}");
            await ExecuteAsync(admin, $"DROP ROLE IF EXISTS {InitializerChecks.Quote(OperatorName)}");
            await ExecuteAsync(admin, $"DROP ROLE IF EXISTS {InitializerChecks.Quote(MigrationOwner)}");
        }

        private string BuildPrincipalFunctionSql()
        {
            var rows = string.Join(",\n", Plan.Services.Select(service =>
                $"('{service.Role}', '{service.PrincipalObjectId}')"));
            return $"""
                CREATE SCHEMA {InitializerChecks.Quote(metadataSchema)} AUTHORIZATION {InitializerChecks.Quote(OperatorName)};
                CREATE FUNCTION {InitializerChecks.Quote(metadataSchema)}.principals(boolean)
                RETURNS TABLE(role_name name, principal_type text, object_id text, tenant_id text, is_mfa integer, is_admin integer)
                LANGUAGE sql STABLE AS $function$
                    SELECT mapping.role_name::name, 'service'::text, mapping.object_id,
                           '{TenantId}'::text, 0, 0
                    FROM (VALUES {rows}) AS mapping(role_name, object_id)
                $function$
                """;
        }

        private static async Task<PostgresPlan> CreatePlanAsync(
            string connectionString,
            string databaseName,
            string operatorName,
            string suffix)
        {
            var repositoryRoot = FindRepositoryRoot();
            var startInfo = new ProcessStartInfo("node")
            {
                WorkingDirectory = repositoryRoot,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            };
            startInfo.ArgumentList.Add(Path.Combine("scripts", "azure", "lib", "p1-postgres-plan.mjs"));
            startInfo.ArgumentList.Add("--json");
            using var process = new Process { StartInfo = startInfo };
            if (!process.Start())
                throw new InvalidOperationException("The P1 PostgreSQL source plan process did not start.");
            var outputTask = process.StandardOutput.ReadToEndAsync();
            var errorTask = process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync();
            var output = await outputTask;
            var error = await errorTask;
            if (process.ExitCode != 0)
                throw new InvalidOperationException($"The P1 PostgreSQL source plan failed: {error}");
            var sourcePlan = JsonSerializer.Deserialize<PostgresPlan>(
                output, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
                ?? throw new InvalidOperationException("The P1 PostgreSQL source plan was empty.");
            var builder = new NpgsqlConnectionStringBuilder(connectionString);
            var target = sourcePlan.Target with
            {
                PostgresHost = builder.Host!,
                Database = databaseName,
                OperatorName = operatorName,
                OperatorObjectId = Guid.NewGuid().ToString("D"),
                ConnectionHost = builder.Host!,
                ConnectionPort = builder.Port,
            };
            var services = sourcePlan.Services.Select(service => service with
            {
                Role = service.Service == "projects-config"
                    ? "agentweaver-id-projects-config"
                    : $"p1rt_{suffix}_{service.Service.Replace("-", "_", StringComparison.Ordinal)}",
                PrincipalObjectId = Guid.NewGuid().ToString("D"),
            }).ToArray();
            return sourcePlan with { Target = target, Services = services };
        }

        private static string FindRepositoryRoot()
        {
            DirectoryInfo? directory = new(AppContext.BaseDirectory);
            while (directory is not null)
            {
                if (File.Exists(Path.Combine(directory.FullName, "scripts", "azure", "lib", "p1-postgres-plan.mjs")))
                    return directory.FullName;
                directory = directory.Parent;
            }
            throw new DirectoryNotFoundException("The P1 PostgreSQL source plan was not found above the test output directory.");
        }
    }
}
