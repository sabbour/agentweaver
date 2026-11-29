extern alias EnvironmentService;

using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using Agentweaver.Abstractions;
using Agentweaver.Persistence.Postgres;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;
using Env = EnvironmentService::Agentweaver.Environment;

namespace Agentweaver.Projects.Config.Tests;

public sealed partial class ProjectsConfigPostgresTests
{
    private static string V6Hash(string label) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(label))).ToLowerInvariant();

    [Fact]
    public async Task ExactPreparationReadReturnsPolicyIdAndCheckedNextRevision()
    {
        await using var db = CreateDbContext();
        var options = CreateDbContextOptions();
        var factory = new SimpleDbContextFactory(options);
        var store = new NativeAcsPolicyStore(
            factory, TimeProvider.System, DataProtectionProvider.Create("test"));

        var prep1Id = Guid.NewGuid();
        var artifact1 = CreateValidNativeAcsArtifact("v1");
        db.NativeAcsPolicyPreparations.Add(new NativeAcsPolicyPreparationRecord
        {
            PreparationId = prep1Id,
            ScopeDigest = V6Hash("scope-1"),
            ScopeType = NativeAcsPolicyScopeType.Platform,
            ScopeId = ProjectAuthorizationOwner.PlatformResourceId,
            PolicyId = "canonical",
            ActorIssuer = TestIssuer,
            ActorId = "actor-1",
            MembershipId = Guid.NewGuid(),
            MembershipRevision = 1,
            RoleAssignmentId = Guid.NewGuid(),
            RoleAssignmentRevision = 1,
            IdempotencyKey = "prep-1-" + prep1Id.ToString("N"),
            RequestDigest = V6Hash("req-1"),
            ExpectedHeadPolicyId = null,
            ExpectedHeadRevision = null,
            ExpectedHeadContentSha256 = null,
            ProposedContentSha256 = artifact1.ContentSha256,
            ArtifactJson = System.Text.Json.JsonSerializer.Serialize(artifact1, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)),
            Reason = "first prep",
            CorrelationId = "corr-1",
            CreatedAt = DateTimeOffset.UtcNow,
        });

        var prep2Id = Guid.NewGuid();
        var artifact2 = CreateValidNativeAcsArtifact("v2");
        db.NativeAcsPolicyPreparations.Add(new NativeAcsPolicyPreparationRecord
        {
            PreparationId = prep2Id,
            ScopeDigest = V6Hash("scope-2"),
            ScopeType = NativeAcsPolicyScopeType.Platform,
            ScopeId = ProjectAuthorizationOwner.PlatformResourceId,
            PolicyId = "canonical",
            ActorIssuer = TestIssuer,
            ActorId = "actor-1",
            MembershipId = Guid.NewGuid(),
            MembershipRevision = 1,
            RoleAssignmentId = Guid.NewGuid(),
            RoleAssignmentRevision = 1,
            IdempotencyKey = "prep-2-" + prep2Id.ToString("N"),
            RequestDigest = V6Hash("req-2"),
            ExpectedHeadPolicyId = "canonical",
            ExpectedHeadRevision = 1,
            ExpectedHeadContentSha256 = artifact1.ContentSha256,
            ProposedContentSha256 = artifact2.ContentSha256,
            ArtifactJson = System.Text.Json.JsonSerializer.Serialize(artifact2, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)),
            Reason = "second prep",
            CorrelationId = "corr-2",
            CreatedAt = DateTimeOffset.UtcNow,
        });

        await db.SaveChangesAsync();

        var read1 = await store.ReadPlatformPolicyPreparationAsync(prep1Id, CancellationToken.None);
        Assert.NotNull(read1);
        Assert.Equal(prep1Id, read1!.PreparationId);
        Assert.Equal("canonical", read1.PolicyId);
        Assert.Equal(1L, read1.NextRevision);
        Assert.Null(read1.ExpectedHead);
        Assert.Equal(artifact1.ContentSha256, read1.ProposedContentSha256);

        var read2 = await store.ReadPlatformPolicyPreparationAsync(prep2Id, CancellationToken.None);
        Assert.NotNull(read2);
        Assert.Equal(prep2Id, read2!.PreparationId);
        Assert.Equal("canonical", read2.PolicyId);
        Assert.Equal(2L, read2.NextRevision);
        Assert.NotNull(read2.ExpectedHead);
        Assert.Equal("canonical", read2.ExpectedHead!.PolicyId);
        Assert.Equal(1L, read2.ExpectedHead.Revision);
        Assert.Equal(artifact1.ContentSha256, read2.ExpectedHead.ContentSha256);
    }

    [Fact]
    public async Task GuardedPlatformWriteCommitsAndRetiresClaimsAtomicallyAndRollsBackOnFenceFailure()
    {
        await using var db = CreateDbContext();
        var options = CreateDbContextOptions();
        var connectionString = fixture.ConnectionString;

        await using var envDataSource = NpgsqlDataSource.Create(connectionString);
        var envDbOptions = new DbContextOptionsBuilder<Env.EnvironmentDbContext>()
            .UseNpgsql(connectionString, npgsql =>
                npgsql.MigrationsHistoryTable("__ef_migrations_history", Env.EnvironmentDbContext.Schema))
            .Options;
        await Env.EnvironmentMigrator.MigrateAsync(envDataSource, envDbOptions);

        await using (var roleSetup = envDataSource.CreateCommand(
            """
            DO $$
            BEGIN
                IF NOT EXISTS (SELECT 1 FROM pg_catalog.pg_roles WHERE rolname = 'agentweaver-id-environment') THEN
                    CREATE ROLE "agentweaver-id-environment" NOLOGIN;
                END IF;
                IF NOT EXISTS (SELECT 1 FROM pg_catalog.pg_roles WHERE rolname = 'agentweaver-id-projects-config') THEN
                    CREATE ROLE "agentweaver-id-projects-config" NOLOGIN;
                END IF;
                IF NOT EXISTS (SELECT 1 FROM pg_catalog.pg_roles WHERE rolname = 'agentweaver-id-projects-config-migration') THEN
                    CREATE ROLE "agentweaver-id-projects-config-migration" NOLOGIN;
                END IF;
            END $$;
            GRANT USAGE ON SCHEMA projects_config TO "agentweaver-id-projects-config-migration";
            GRANT ALL PRIVILEGES ON ALL TABLES IN SCHEMA projects_config
                TO "agentweaver-id-projects-config-migration";
            GRANT ALL PRIVILEGES ON ALL SEQUENCES IN SCHEMA projects_config
                TO "agentweaver-id-projects-config-migration";
            """))
        {
            await roleSetup.ExecuteNonQueryAsync();
        }

        var planBytes = PlannedRuntimeGrants.ReadEmbeddedPlan();
        var canonicalPlan = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(
            System.Text.Json.JsonDocument.Parse(planBytes).RootElement,
            new System.Text.Json.JsonSerializerOptions
            {
                Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            });
        var planSha256 = Convert.ToHexString(SHA256.HashData(canonicalPlan)).ToLowerInvariant();
        var envPlan = PlannedRuntimeGrants.Load(
            "environment", "environment", "agentweaver-id-environment", planSha256,
            Env.EnvironmentMigrator.SupportedVersions);
        await using (var adminConn = await envDataSource.OpenConnectionAsync())
        {
            await PlannedRuntimeGrants.ApplyAndVerifyAsync(adminConn, envPlan);
        }

        // Seed Platform admin caller in projects_config.
        var authorityStore = new ProjectsConfigPrivilegedAuthorityStore(options, TimeProvider.System);
        var suffix = Guid.NewGuid().ToString("N");
        var tenantId = "v6-fence-tenant-" + suffix;
        var subject = "v6-fence-owner-" + suffix;
        var caller = await SeedCallerAsync(db, authorityStore, subject, tenantId,
            ["api.read", "projects.admin"], ProjectAuthorityResourceType.Platform,
            ProjectAuthorizationOwner.PlatformResourceId, ProjectAuthorityRole.PlatformAdmin);

        var existingHead = await db.NativeAcsPolicyHeads.AsNoTracking()
            .SingleOrDefaultAsync(item =>
                item.ScopeType == NativeAcsPolicyScopeType.Platform &&
                item.ScopeId == ProjectAuthorizationOwner.PlatformResourceId &&
                item.PolicyId == "canonical");
        var expectedRevision = existingHead?.CurrentRevision;
        string? expectedHash = null;
        if (expectedRevision is not null)
        {
            expectedHash = await db.NativeAcsPolicyRevisions.AsNoTracking()
                .Where(item =>
                    item.ScopeType == NativeAcsPolicyScopeType.Platform &&
                    item.ScopeId == ProjectAuthorizationOwner.PlatformResourceId &&
                    item.PolicyId == "canonical" &&
                    item.Revision == expectedRevision)
                .Select(item => item.ContentSha256)
                .SingleAsync();
        }
        var nextRevision = checked((expectedRevision ?? 0) + 1);
        var prepId = Guid.NewGuid();
        var artifact = CreateValidNativeAcsArtifact("v6-commit");
        db.NativeAcsPolicyPreparations.Add(new NativeAcsPolicyPreparationRecord
        {
            PreparationId = prepId,
            ScopeDigest = V6Hash("scope-" + suffix),
            ScopeType = NativeAcsPolicyScopeType.Platform,
            ScopeId = ProjectAuthorizationOwner.PlatformResourceId,
            PolicyId = "canonical",
            ActorIssuer = caller.Issuer,
            ActorId = caller.ActorId,
            MembershipId = caller.MembershipId,
            MembershipRevision = caller.MembershipRevision,
            RoleAssignmentId = Guid.NewGuid(),
            RoleAssignmentRevision = 1,
            IdempotencyKey = "prep-" + prepId.ToString("N"),
            RequestDigest = V6Hash("req-" + suffix),
            ExpectedHeadPolicyId = expectedRevision is null ? null : "canonical",
            ExpectedHeadRevision = expectedRevision,
            ExpectedHeadContentSha256 = expectedHash,
            ProposedContentSha256 = artifact.ContentSha256,
            ArtifactJson = System.Text.Json.JsonSerializer.Serialize(artifact, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)),
            Reason = "guarded commit",
            CorrelationId = "corr-" + suffix,
            CreatedAt = DateTimeOffset.UtcNow,
        });
        await db.SaveChangesAsync();

        var policyStore = new NativeAcsPolicyStore(
            new SimpleDbContextFactory(options), TimeProvider.System, DataProtectionProvider.Create("test"));
        var writeRequest = new NativeAcsPolicyWriteRequest(
            NativeAcsPolicyScopeType.Platform,
            ProjectAuthorizationOwner.PlatformResourceId,
            "canonical",
            ExpectedRevision: expectedRevision,
            artifact,
            IdempotencyKey: "commit-" + suffix,
            Reason: "guarded commit",
            CorrelationId: "corr-" + suffix);

        // 1. Without active freeze/receipts in environment, guarded write fails and rolls back Projects writes.
        await Assert.ThrowsAsync<ProjectConfigException>(() =>
            policyStore.WriteGuardedPlatformAsync(caller, writeRequest, prepId, 1, CancellationToken.None));
        var headAfterFailure = await policyStore.ReadPlatformHeadAsync(CancellationToken.None);
        Assert.Equal(expectedRevision, headAfterFailure?.Revision);

        // 2. Freeze, reserve, hold, and persist receipt in environment.
        var proofStore = new Env.PlatformPolicyProofStore(envDataSource, TimeProvider.System);
        var freezeId = Guid.NewGuid();
        var targetId = "v6-target-" + suffix;
        var physicalTarget = "v6-cluster-" + suffix;
        var nsUid = "v6-ns-" + suffix;
        using var guardKey = System.Security.Cryptography.ECDsa.Create(
            System.Security.Cryptography.ECCurve.NamedCurves.nistP256);
        var clusterId = "aks-" + physicalTarget;
        var attestationPayloadWithGuard = Encoding.UTF8.GetBytes(
            $"{clusterId}\n{physicalTarget}\nagentweaver\n{nsUid}\n{V6Hash("guard")}\n1\n{V6Hash("profile")}");
        var freeze = await proofStore.FreezeOperationAsync(new Env.PlatformPolicyFreezeRequest(
            freezeId,
            prepId,
            1,
            "canonical",
            nextRevision,
            artifact.ContentSha256,
            [
                new Env.PlatformPolicyFreezeTargetInput(
                    targetId, physicalTarget, "agentweaver", nsUid, 1, V6Hash("guard"), V6Hash("profile"),
                    "uid-1", "10", 1, 0, "res-" + suffix,
                    PlatformEgressPolicy.Create(1, PlatformEgressMode.Allowlist,
                        [new PlatformEgressDestination("api.openai.com", 443)], artifact.ContentSha256),
                    new Env.PlatformPolicyClusterAttestation(
                        clusterId, physicalTarget, "agentweaver", nsUid, V6Hash("guard"), 1,
                        V6Hash("profile"),
                        Convert.ToBase64String(guardKey.SignData(
                            attestationPayloadWithGuard, System.Security.Cryptography.HashAlgorithmName.SHA256))),
                    guardKey.ExportSubjectPublicKeyInfoPem()),
            ]),
            CancellationToken.None);

        var claim = Assert.Single(freeze.Claims);
        var holdId = Guid.NewGuid();
        await proofStore.AcquireHoldAsync(new Env.PlatformPolicyProofHoldRequest(
            holdId, targetId, physicalTarget, "agentweaver", nsUid, 1, V6Hash("guard"), V6Hash("profile"),
            1, prepId.ToString("D"), claim.Reservation.ReservationId), CancellationToken.None);
        await proofStore.PinReservedPayloadAsync(
            freezeId, targetId, holdId, V6Hash("pre"), V6Hash("req"), V6Hash("old"), CancellationToken.None);

        var placeholderRejected = await Assert.ThrowsAsync<Env.PlatformPolicyProofException>(() =>
            proofStore.PersistReceiptAsync(new Env.PlatformPolicyProofReceiptRequest(
                Guid.NewGuid(), holdId, targetId, claim.Reservation.ReservationId,
                freeze.SourceEpoch, nextRevision, "canonical", artifact.ContentSha256,
                claim.Reservation.Policy.IntentHash, Env.PlatformEgressAcsCompiler.CompilerVersion,
                Env.SystemOnlyPolicySetEvaluation.Version, Env.SystemOnlyPolicyCeiling.Version,
                V6Hash("profile"), V6Hash("guard"), V6Hash("snap"), V6Hash("spec"),
                "11", "uid-1", claim.Reservation.Generation, """{"schemaVersion":1}""",
                DateTimeOffset.UtcNow), CancellationToken.None));
        Assert.Equal("policy_readback_mismatch", placeholderRejected.Code);

        var validSnapshotJson = $$"""
            {
              "schemaVersion": 1,
              "SnapshotId": "{{V6Hash("snap")}}",
              "NamespaceUid": "{{nsUid}}",
              "listResourceVersions": {
                "networkPolicies": "1",
                "ciliumNetworkPolicies": "1",
                "ciliumClusterwideNetworkPolicies": "1"
              },
              "policies": [
                {
                  "apiVersion": "cilium.io/v2",
                  "kind": "CiliumNetworkPolicy",
                  "namespace": "agentweaver",
                  "name": "agenthost-platform-egress",
                  "uid": "uid-1",
                  "resourceVersion": "11",
                  "canonicalContent": "{}"
                }
              ]
            }
            """;
        await proofStore.PersistReceiptAsync(new Env.PlatformPolicyProofReceiptRequest(
            Guid.NewGuid(), holdId, targetId, claim.Reservation.ReservationId,
            freeze.SourceEpoch, nextRevision, "canonical", artifact.ContentSha256,
            claim.Reservation.Policy.IntentHash, Env.PlatformEgressAcsCompiler.CompilerVersion,
            Env.SystemOnlyPolicySetEvaluation.Version, Env.SystemOnlyPolicyCeiling.Version,
            V6Hash("profile"), V6Hash("guard"), V6Hash("snap"), V6Hash("spec"),
            "11", "uid-1", claim.Reservation.Generation, validSnapshotJson,
            DateTimeOffset.UtcNow), CancellationToken.None);

        // 3. Verify restricted roles: runtime role can read receipts, cannot retire claims, and environment role cannot execute either.
        await using (var rtConn = await envDataSource.OpenConnectionAsync())
        await using (var rtTx = await rtConn.BeginTransactionAsync(System.Data.IsolationLevel.Serializable))
        {
            await using (var setRole = new NpgsqlCommand("SET LOCAL ROLE \"agentweaver-id-projects-config\"", rtConn, rtTx))
                await setRole.ExecuteNonQueryAsync();

            await using (var checkCmd = new NpgsqlCommand(
                "SELECT freeze_id, source_epoch, coordination_generation FROM environment.require_current_platform_policy_receipts(@p, @r, @pid, @nr, @h)",
                rtConn, rtTx))
            {
                checkCmd.Parameters.AddWithValue("p", prepId);
                checkCmd.Parameters.AddWithValue("r", 1L);
                checkCmd.Parameters.AddWithValue("pid", "canonical");
                checkCmd.Parameters.AddWithValue("nr", nextRevision);
                checkCmd.Parameters.AddWithValue("h", artifact.ContentSha256);
                await using var rdr = await checkCmd.ExecuteReaderAsync();
                Assert.True(await rdr.ReadAsync());
                Assert.Equal(freezeId, rdr.GetGuid(0));
            }

            await using var denyCmd = new NpgsqlCommand(
                "SELECT environment.retire_platform_policy_claims_on_commit(@f, @p, @r, @e, @g, @pid, @nr, @h, @a)",
                rtConn, rtTx);
            denyCmd.Parameters.AddWithValue("f", freezeId);
            denyCmd.Parameters.AddWithValue("p", prepId);
            denyCmd.Parameters.AddWithValue("r", 1L);
            denyCmd.Parameters.AddWithValue("e", freeze.SourceEpoch);
            denyCmd.Parameters.AddWithValue("g", freeze.CoordinationGeneration);
            denyCmd.Parameters.AddWithValue("pid", "canonical");
            denyCmd.Parameters.AddWithValue("nr", nextRevision);
            denyCmd.Parameters.AddWithValue("h", artifact.ContentSha256);
            denyCmd.Parameters.AddWithValue("a", Guid.NewGuid());
            var denied = await Assert.ThrowsAsync<PostgresException>(() => denyCmd.ExecuteScalarAsync());
            Assert.Equal("42501", denied.SqlState);
            await rtTx.RollbackAsync();
        }

        await using (var envRoleConn = await envDataSource.OpenConnectionAsync())
        await using (var envRoleTx = await envRoleConn.BeginTransactionAsync(System.Data.IsolationLevel.Serializable))
        {
            await using (var setEnv = new NpgsqlCommand("SET LOCAL ROLE \"agentweaver-id-environment\"", envRoleConn, envRoleTx))
                await setEnv.ExecuteNonQueryAsync();
            await using var envCheck = new NpgsqlCommand(
                "SELECT environment.require_current_platform_policy_receipts(@p, @r, @pid, @nr, @h)",
                envRoleConn, envRoleTx);
            envCheck.Parameters.AddWithValue("p", prepId);
            envCheck.Parameters.AddWithValue("r", 1L);
            envCheck.Parameters.AddWithValue("pid", "canonical");
            envCheck.Parameters.AddWithValue("nr", nextRevision);
            envCheck.Parameters.AddWithValue("h", artifact.ContentSha256);
            var envDenied = await Assert.ThrowsAsync<PostgresException>(() => envCheck.ExecuteReaderAsync());
            Assert.Equal("42501", envDenied.SqlState);
            await envRoleTx.RollbackAsync();
        }

        // 4. Drive guarded write using the restricted migration role (not admin connection).
        var restrictedLogin = "v6_mig_" + suffix[..12];
        await using (var loginCmd = envDataSource.CreateCommand(
            $"""
            CREATE ROLE "{restrictedLogin}" LOGIN PASSWORD 'test-password-123' NOSUPERUSER NOCREATEDB NOCREATEROLE NOINHERIT;
            GRANT "agentweaver-id-projects-config-migration" TO "{restrictedLogin}";
            ALTER ROLE "{restrictedLogin}" SET ROLE "agentweaver-id-projects-config-migration";
            """))
        {
            await loginCmd.ExecuteNonQueryAsync();
        }
        var restrictedCsb = new NpgsqlConnectionStringBuilder(connectionString)
        {
            Username = restrictedLogin,
            Password = "test-password-123",
        };
        var restrictedOptions = new DbContextOptionsBuilder<ProjectsConfigDbContext>()
            .UseNpgsql(restrictedCsb.ConnectionString, npgsql =>
                npgsql.MigrationsHistoryTable("__ef_migrations_history", ProjectsConfigDbContext.Schema))
            .Options;
        var restrictedPolicyStore = new NativeAcsPolicyStore(
            new SimpleDbContextFactory(restrictedOptions), TimeProvider.System, DataProtectionProvider.Create("test"));
        var receipt = await restrictedPolicyStore.WriteGuardedPlatformAsync(
            caller, writeRequest, prepId, 1, CancellationToken.None);
        Assert.Equal(nextRevision, receipt.Revision);
        Assert.Equal(artifact.ContentSha256, receipt.ContentSha256);

        var head = await policyStore.ReadPlatformHeadAsync(CancellationToken.None);
        Assert.NotNull(head);
        Assert.Equal(nextRevision, head!.Revision);

        // Old receipt is no longer current after commit.
        Assert.Null(await proofStore.ReadCurrentReceiptAsync(targetId, holdId, CancellationToken.None));

        await using var verifyCmd = envDataSource.CreateCommand(
            "SELECT state FROM environment.platform_policy_freezes WHERE freeze_id = @f");
        verifyCmd.Parameters.AddWithValue("f", freezeId);
        Assert.Equal("Committed", (string?)await verifyCmd.ExecuteScalarAsync());

        await using var claimsCmd = envDataSource.CreateCommand(
            "SELECT count(*) FROM environment.platform_policy_active_claims WHERE freeze_id = @f");
        claimsCmd.Parameters.AddWithValue("f", freezeId);
        Assert.Equal(0L, (long)(await claimsCmd.ExecuteScalarAsync())!);
    }

    private static NativeAcsArtifact CreateValidNativeAcsArtifact(string seed)
    {
        var manifest = ImmutableArray.Create(Encoding.UTF8.GetBytes($"{{\"version\":\"1.0\",\"seed\":\"{seed}\"}}"));
        var fileBytes = ImmutableArray.Create(Encoding.UTF8.GetBytes($"# {seed}\n"));
        var files = ImmutableArray.Create(new NativeAcsArtifactFile("policy.yaml", fileBytes));
        var sha = NativeAcsArtifactHash.Compute(new NativeAcsArtifact(manifest, files, new string('0', 64)));
        return new NativeAcsArtifact(manifest, files, sha);
    }

    private sealed class SimpleDbContextFactory(DbContextOptions<ProjectsConfigDbContext> options)
        : IDbContextFactory<ProjectsConfigDbContext>
    {
        public ProjectsConfigDbContext CreateDbContext() => new(options);
    }
}
