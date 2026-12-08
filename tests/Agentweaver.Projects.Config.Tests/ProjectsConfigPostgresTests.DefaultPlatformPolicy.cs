using System.Net;
using System.Text.Json;
using Agentweaver.Abstractions;
using Agentweaver.Policy.Acs;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using Xunit;

namespace Agentweaver.Projects.Config.Tests;

public sealed partial class ProjectsConfigPostgresTests
{
    [Fact]
    public async Task OwnerBootstrapSeedsDefaultPlatformPolicyOnFreshAndPredecessorUpgradeAndIsIdempotentUnderConcurrency()
    {
        var isolated = new ProjectsConfigPostgresFixture();
        try
        {
            await isolated.InitializeAsync();
            var tests = new ProjectsConfigPostgresTests(isolated);
            await using var db = tests.CreateDbContext();
            var options = tests.CreateDbContextOptions();
            var authority = new ProjectsConfigPrivilegedAuthorityStore(options, TimeProvider.System);
            var suffix = Guid.NewGuid().ToString("N")[..12];
            var tenantId = "default-policy-tenant-" + suffix;

            var platformAdmin = await SeedCallerAsync(
                db, authority, "default-policy-admin-" + suffix, tenantId,
                ["api.read", "projects.admin"],
                ProjectAuthorityResourceType.Platform,
                ProjectAuthorizationOwner.PlatformResourceId,
                ProjectAuthorityRole.PlatformAdmin);
            var tenantAdmin = await SeedCallerAsync(
                db, authority, "default-policy-tadmin-" + suffix, tenantId,
                ["api.read", "projects.admin"],
                ProjectAuthorityResourceType.Tenant,
                tenantId,
                ProjectAuthorityRole.TenantAdmin);

            var service = new ProjectsConfigService(db, CreateProviderCatalog(), TimeProvider.System);
            var defaultsHead = await service.GetPlatformRuntimeDefaultsAsync(platformAdmin, CancellationToken.None);
            _ = await service.UpdatePlatformRuntimeDefaultsAsync(
                platformAdmin, defaultsHead.Revision, PlatformDefaults(), CancellationToken.None);

            var project = await service.CreateProjectAsync(
                tenantAdmin, "Default Policy Project " + suffix, CancellationToken.None);
            var orchId = "default-policy-orch-" + suffix;
            await SeedCallerAsync(
                db, authority, orchId, tenantId,
                ["api.read", "projects.orchestrator"],
                ProjectAuthorityResourceType.Project,
                project.ProjectId,
                ProjectAuthorityRole.Orchestrator);
            var runId = "run-" + suffix;
            var boundCaller = await ResolveCallerAsync(
                db, orchId, tenantId, ["api.read", "projects.orchestrator"], project.ProjectId, runId);
            await service.AcceptInteractiveRunSelectionAsync(
                boundCaller, project.ProjectId, runId,
                new InteractiveRunSelectionRequest(project.ConfigurationRevision), CancellationToken.None);

            // Repeated and concurrent bootstrap stays idempotent with one head and one seeded revision.
            var membershipCountBefore = await db.TenantMemberships.CountAsync();
            var roleCountBefore = await db.RoleAssignments.CountAsync();
            var migrationOptions = new DbContextOptionsBuilder<ProjectsConfigDbContext>()
                .UseNpgsql(isolated.MigrationDataSource, npgsql =>
                    npgsql.MigrationsHistoryTable("__ef_migrations_history", ProjectsConfigDbContext.Schema))
                .Options;
            await Task.WhenAll(
                ProjectsConfigMigrator.MigrateAsync(isolated.MigrationDataSource, migrationOptions),
                ProjectsConfigMigrator.MigrateAsync(isolated.MigrationDataSource, migrationOptions));
            await ProjectsConfigMigrator.MigrateAsync(isolated.MigrationDataSource, migrationOptions);

            var heads = await db.NativeAcsPolicyHeads.AsNoTracking().ToArrayAsync();
            var head = Assert.Single(heads);
            Assert.Equal(NativeAcsPolicyScopeType.Platform, head.ScopeType);
            Assert.Equal(ProjectAuthorizationOwner.PlatformResourceId, head.ScopeId);
            Assert.Equal("canonical", head.PolicyId);
            Assert.Equal(1, head.CurrentRevision);

            var revisions = await db.NativeAcsPolicyRevisions.AsNoTracking().ToArrayAsync();
            var revision = Assert.Single(revisions);
            Assert.Equal(NativeAcsUnifiedPolicyProfile.DefaultPlatformPolicyContentSha256, revision.ContentSha256);
            Assert.Equal("urn:agentweaver:product-bootstrap", revision.CreatedByIssuer);
            Assert.Equal("default-platform-policy", revision.CreatedByActorId);
            Assert.Equal(Guid.Empty, revision.MembershipId);
            Assert.Equal(0, revision.MembershipRevision);
            Assert.Equal(Guid.Empty, revision.RoleAssignmentId);
            Assert.Equal(0, revision.RoleAssignmentRevision);
            Assert.Equal("Install shipped default Platform Policy", revision.Reason);
            Assert.Equal("product-bootstrap:default-platform-policy", revision.CorrelationId);

            // Seed creates no authority records, admin approval, receipt, or source epoch.
            Assert.Equal(membershipCountBefore, await db.TenantMemberships.CountAsync());
            Assert.Equal(roleCountBefore, await db.RoleAssignments.CountAsync());
            Assert.False(await db.NativeAcsPolicyChangeAudit.AnyAsync());
            Assert.False(await db.NativeAcsPolicyOutbox.AnyAsync());
            Assert.False(await db.GovernanceDecisionStreamHeads.AnyAsync());

            // Public show, export, history and private runtime snapshot return identical ID, revision, hash, and bytes.
            var policyStore = tests.CreateNativeAcsStore();
            var privateSnapshot = await service.ReadRuntimeNativePolicySnapshotAsync(
                boundCaller, project.ProjectId, runId, policyStore, CancellationToken.None);
            Assert.Null(privateSnapshot.Project);
            Assert.Equal("canonical", privateSnapshot.Platform.PolicyId);
            Assert.Equal(1, privateSnapshot.Platform.Revision);
            Assert.Equal(
                NativeAcsUnifiedPolicyProfile.DefaultPlatformPolicyContentSha256,
                privateSnapshot.Platform.ContentSha256);
            var inspection = NativeAcsUnifiedPolicyProfile.Inspect(privateSnapshot.Platform.Artifact);
            Assert.True(inspection.IsValid);

            using var host = await StartNativeAcsPolicyEndpointHostAsync(isolated.DataSource, opaPath: null);
            using var client = CreatePlatformPolicyReader(host, platformAdmin.ActorId, tenantId);

            using var showResponse = await client.GetAsync("/api/policies/platform/");
            Assert.Equal(HttpStatusCode.OK, showResponse.StatusCode);
            using var showJson = JsonDocument.Parse(await showResponse.Content.ReadAsStringAsync());
            Assert.Equal("canonical", showJson.RootElement.GetProperty("policyId").GetString());
            Assert.Equal(1, showJson.RootElement.GetProperty("revision").GetInt64());
            Assert.Equal(privateSnapshot.Platform.ContentSha256, showJson.RootElement.GetProperty("contentSha256").GetString());

            var exportedArtifact = showJson.RootElement.GetProperty("artifact").Deserialize<NativeAcsArtifact>(
                new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
            Assert.Equal(privateSnapshot.Platform.ContentSha256, exportedArtifact.ContentSha256);
            Assert.Equal(
                privateSnapshot.Platform.Artifact.ManifestBytes.AsSpan().ToArray(),
                exportedArtifact.ManifestBytes.AsSpan().ToArray());
            Assert.Equal(
                privateSnapshot.Platform.Artifact.Files.Select(f => (f.RelativePath, Convert.ToBase64String(f.Bytes.AsSpan()))),
                exportedArtifact.Files.Select(f => (f.RelativePath, Convert.ToBase64String(f.Bytes.AsSpan()))));

            using var revisionResponse = await client.GetAsync("/api/policies/platform/revisions/1");
            Assert.Equal(HttpStatusCode.OK, revisionResponse.StatusCode);
            using var revisionJson = JsonDocument.Parse(await revisionResponse.Content.ReadAsStringAsync());
            Assert.Equal(privateSnapshot.Platform.ContentSha256, revisionJson.RootElement.GetProperty("contentSha256").GetString());
            var revisionArtifact = revisionJson.RootElement.GetProperty("artifact").Deserialize<NativeAcsArtifact>(
                new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
            Assert.Equal(privateSnapshot.Platform.ContentSha256, revisionArtifact.ContentSha256);

            using var historyResponse = await client.GetAsync("/api/policies/platform/revisions");
            Assert.Equal(HttpStatusCode.OK, historyResponse.StatusCode);
            using var historyJson = JsonDocument.Parse(await historyResponse.Content.ReadAsStringAsync());
            Assert.Equal("canonical", historyJson.RootElement.GetProperty("policyId").GetString());
            Assert.Equal(1, historyJson.RootElement.GetProperty("snapshotRevision").GetInt64());
            var historyItem = Assert.Single(historyJson.RootElement.GetProperty("items").EnumerateArray());
            Assert.Equal(privateSnapshot.Platform.ContentSha256, historyItem.GetProperty("contentSha256").GetString());

            // Runtime principal remains blocked from direct Platform Policy inserts.
            await using var runtimeConn = await isolated.DataSource.OpenConnectionAsync();
            await using var directInsert = new NpgsqlCommand(
                """
                INSERT INTO projects_config.native_acs_policy_heads (
                    scope_type, scope_id, policy_id, current_revision, created_at, updated_at)
                VALUES ('Platform', 'default', 'rogue', 1, NOW(), NOW())
                """,
                runtimeConn);
            await Assert.ThrowsAsync<PostgresException>(() => directInsert.ExecuteNonQueryAsync());
        }
        finally
        {
            await isolated.DisposeAsync();
        }

        // Predecessor schema upgrade without Platform history also installs default Platform Policy.
        var upgradeFixture = new ProjectsConfigPostgresFixture { SkipDefaultPlatformPolicySeed = true };
        try
        {
            await upgradeFixture.InitializeToAsync("20261129004845_AddModelProviderRemovals");
            var upgradeOptions = new DbContextOptionsBuilder<ProjectsConfigDbContext>()
                .UseNpgsql(upgradeFixture.MigrationDataSource, npgsql =>
                    npgsql.MigrationsHistoryTable("__ef_migrations_history", ProjectsConfigDbContext.Schema))
                .Options;
            await ProjectsConfigMigrator.MigrateAsync(upgradeFixture.MigrationDataSource, upgradeOptions);

            await using var db = new ProjectsConfigDbContext(upgradeOptions);
            var upgradedHead = await db.NativeAcsPolicyHeads.AsNoTracking().SingleAsync();
            Assert.Equal("canonical", upgradedHead.PolicyId);
            Assert.Equal(1, upgradedHead.CurrentRevision);
        }
        finally
        {
            await upgradeFixture.DisposeAsync();
        }
    }

    [Fact]
    public async Task OwnerBootstrapPreservesCustomHeadAndFailsOnHistoryWithoutHeadAndSkipsInCanonicalMode()
    {
        // 1. Canonical mode skips default seed so the installer reserves revision 1.
        var canonicalFixture = new ProjectsConfigPostgresFixture { SkipDefaultPlatformPolicySeed = true };
        try
        {
            await canonicalFixture.InitializeAsync();
            var options = new DbContextOptionsBuilder<ProjectsConfigDbContext>()
                .UseNpgsql(canonicalFixture.MigrationDataSource, npgsql =>
                    npgsql.MigrationsHistoryTable("__ef_migrations_history", ProjectsConfigDbContext.Schema))
                .Options;
            await using var db = new ProjectsConfigDbContext(options);
            Assert.False(await db.NativeAcsPolicyHeads.AnyAsync());

            // 2. Seed a custom non-canonical head, then run standard owner bootstrap -> preserved unchanged.
            var customArtifact = CreateValidNativeAcsArtifact("custom-head-keep");
            var store = new NativeAcsPolicyStore(
                new TestDbContextFactory(options), TimeProvider.System, CreateTestDataProtectionProvider());
            var authority = new ProjectsConfigPrivilegedAuthorityStore(options, TimeProvider.System);
            var suffix = Guid.NewGuid().ToString("N")[..12];
            var admin = await SeedCallerAsync(
                db, authority, "custom-head-admin-" + suffix, "custom-head-tenant-" + suffix,
                ["api.read", "projects.admin"],
                ProjectAuthorityResourceType.Platform,
                ProjectAuthorizationOwner.PlatformResourceId,
                ProjectAuthorityRole.PlatformAdmin);
            await store.WriteAsync(
                admin,
                new NativeAcsPolicyWriteRequest(
                    NativeAcsPolicyScopeType.Platform,
                    ProjectAuthorizationOwner.PlatformResourceId,
                    "custom-platform-policy",
                    ExpectedRevision: null,
                    customArtifact,
                    "custom-head-" + suffix,
                    "Seed custom policy",
                    "corr-custom-" + suffix),
                CancellationToken.None);

            await ProjectsConfigMigrator.MigrateAsync(canonicalFixture.MigrationDataSource, options);
            var preservedHead = await db.NativeAcsPolicyHeads.AsNoTracking().SingleAsync();
            Assert.Equal("custom-platform-policy", preservedHead.PolicyId);
            Assert.Equal(1, preservedHead.CurrentRevision);
            var preservedRev = await db.NativeAcsPolicyRevisions.AsNoTracking().SingleAsync();
            Assert.Equal(customArtifact.ContentSha256, preservedRev.ContentSha256);

            // 3. History without head fails without seeding.
            await db.Database.ExecuteSqlRawAsync("ALTER TABLE projects_config.native_acs_policy_heads DISABLE TRIGGER USER");
            try
            {
                await db.Database.ExecuteSqlRawAsync(
                    "DELETE FROM projects_config.native_acs_policy_heads WHERE scope_type = 'Platform' AND scope_id = 'default'");
            }
            finally
            {
                await db.Database.ExecuteSqlRawAsync("ALTER TABLE projects_config.native_acs_policy_heads ENABLE TRIGGER USER");
            }

            var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                ProjectsConfigMigrator.MigrateAsync(canonicalFixture.MigrationDataSource, options));
            Assert.Contains("without a current head", error.Message, StringComparison.Ordinal);
            Assert.False(await db.NativeAcsPolicyHeads.AnyAsync());
        }
        finally
        {
            await canonicalFixture.DisposeAsync();
        }
    }

    [Fact]
    public async Task OwnerBootstrapRetriesWholeMigrationAndGrantsWhenAdminFirstWriteWins()
    {
        var raceFixture = new ProjectsConfigPostgresFixture { SkipDefaultPlatformPolicySeed = true };
        try
        {
            await raceFixture.InitializeAsync();
            var options = new DbContextOptionsBuilder<ProjectsConfigDbContext>()
                .UseNpgsql(raceFixture.MigrationDataSource, npgsql =>
                    npgsql.MigrationsHistoryTable("__ef_migrations_history", ProjectsConfigDbContext.Schema))
                .Options;

            // Remove a runtime grant so the owner retry must reconcile and commit runtime grants.
            await using (var revokeConn = await raceFixture.MigrationDataSource.OpenConnectionAsync())
            await using (var revokeCmd = new NpgsqlCommand(
                "REVOKE SELECT ON projects_config.native_acs_policy_heads FROM \"agentweaver-id-projects-config\"",
                revokeConn))
            {
                await revokeCmd.ExecuteNonQueryAsync();
            }
            await using (var verifyBeforeConn = await raceFixture.MigrationDataSource.OpenConnectionAsync())
            {
                await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    ProjectsConfigRuntimeGrantPlan.VerifyRuntimeGrantsAsync(verifyBeforeConn, CancellationToken.None));
            }

            var winningArtifact = CreateValidNativeAcsArtifact("winning-admin-first-write");
            await ProjectsConfigMigrator.MigrateWithSeedRetryAsync(
                raceFixture.MigrationDataSource,
                options,
                skipDefaultPlatformPolicySeed: false,
                beforeSeedInsertForTest: async () =>
                {
                    await using var conn = await raceFixture.MigrationDataSource.OpenConnectionAsync();
                    await using var tx = await conn.BeginTransactionAsync();
                    var now = DateTimeOffset.UtcNow;
                    await using (var cmd = new NpgsqlCommand(
                        """
                        INSERT INTO projects_config.native_acs_policy_revisions (
                            scope_type, scope_id, policy_id, revision, content_sha256, manifest_bytes,
                            created_by_issuer, created_by_actor_id, membership_id, membership_revision,
                            role_assignment_id, role_assignment_revision, reason, correlation_id, created_at)
                        VALUES (
                            'Platform', 'default', 'admin-winner', 1, @sha, @manifest,
                            'https://issuer.test/', 'admin-1', @m_id, 1, @r_id, 1, 'Admin first write', 'corr-win', @now)
                        """, conn, tx))
                    {
                        cmd.Parameters.AddWithValue("sha", winningArtifact.ContentSha256);
                        cmd.Parameters.AddWithValue("manifest", winningArtifact.ManifestBytes.ToArray());
                        cmd.Parameters.AddWithValue("m_id", Guid.NewGuid());
                        cmd.Parameters.AddWithValue("r_id", Guid.NewGuid());
                        cmd.Parameters.AddWithValue("now", now);
                        await cmd.ExecuteNonQueryAsync();
                    }
                    foreach (var file in winningArtifact.Files)
                    {
                        await using var fcmd = new NpgsqlCommand(
                            """
                            INSERT INTO projects_config.native_acs_policy_artifact_files (
                                scope_type, scope_id, policy_id, revision, relative_path, bytes)
                            VALUES ('Platform', 'default', 'admin-winner', 1, @path, @bytes)
                            """, conn, tx);
                        fcmd.Parameters.AddWithValue("path", file.RelativePath);
                        fcmd.Parameters.AddWithValue("bytes", file.Bytes.ToArray());
                        await fcmd.ExecuteNonQueryAsync();
                    }
                    await using (var hcmd = new NpgsqlCommand(
                        """
                        INSERT INTO projects_config.native_acs_policy_heads (
                            scope_type, scope_id, policy_id, current_revision, created_at, updated_at)
                        VALUES ('Platform', 'default', 'admin-winner', 1, @now, @now)
                        """, conn, tx))
                    {
                        hcmd.Parameters.AddWithValue("now", now);
                        await hcmd.ExecuteNonQueryAsync();
                    }
                    await tx.CommitAsync();
                });

            await using var db = new ProjectsConfigDbContext(options);
            Assert.Empty(await db.Database.GetPendingMigrationsAsync());
            await ProjectsConfigMigrator.VerifyMigrationsAppliedAsync(raceFixture.DataSource, options);
            await using (var verifyAfterConn = await raceFixture.MigrationDataSource.OpenConnectionAsync())
            {
                await ProjectsConfigRuntimeGrantPlan.VerifyRuntimeGrantsAsync(verifyAfterConn, CancellationToken.None);
            }

            var head = await db.NativeAcsPolicyHeads.AsNoTracking().SingleAsync();
            Assert.Equal("admin-winner", head.PolicyId);
            Assert.Equal(1, head.CurrentRevision);
            var rev = await db.NativeAcsPolicyRevisions.AsNoTracking().SingleAsync();
            Assert.Equal(winningArtifact.ContentSha256, rev.ContentSha256);
        }
        finally
        {
            await raceFixture.DisposeAsync();
        }
    }
}
