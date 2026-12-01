extern alias EnvironmentService;

using System.Collections.Immutable;
using System.Net.Http.Json;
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
        var writeRequest = new NativeAcsPolicyWriteRequest(
            NativeAcsPolicyScopeType.Platform,
            ProjectAuthorizationOwner.PlatformResourceId,
            "canonical",
            ExpectedRevision: expectedRevision,
            artifact,
            IdempotencyKey: "commit-" + suffix,
            Reason: "guarded commit",
            CorrelationId: "corr-" + suffix);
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
            RequestDigest = NativeAcsPolicyStore.ComputeRequestDigest(writeRequest),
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

    [Fact]
    public async Task GuardedPlatformCommitRejectsOmittedTargetRegistryAuthorityHeadAndProviderDriftWithRollback()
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

        var authorityStore = new ProjectsConfigPrivilegedAuthorityStore(options, TimeProvider.System);
        var suffix = Guid.NewGuid().ToString("N");
        var tenantId = "v6-drift-tenant-" + suffix;
        var subject = "v6-drift-owner-" + suffix;
        var caller = await SeedCallerAsync(db, authorityStore, subject, tenantId,
            ["api.read", "projects.admin"], ProjectAuthorityResourceType.Platform,
            ProjectAuthorizationOwner.PlatformResourceId, ProjectAuthorityRole.PlatformAdmin);
        var otherCaller = await SeedCallerAsync(db, authorityStore, "v6-drift-other-" + suffix, tenantId,
            ["api.read", "projects.admin"], ProjectAuthorityResourceType.Platform,
            ProjectAuthorizationOwner.PlatformResourceId, ProjectAuthorityRole.PlatformAdmin);

        var policyStore = new NativeAcsPolicyStore(
            new SimpleDbContextFactory(options), TimeProvider.System, DataProtectionProvider.Create("test"));
        var existingHead = await policyStore.ReadPlatformHeadAsync(CancellationToken.None);
        var baselineArtifact = ProviderApprovalFiniteNetworkArtifact("Allowlist", "existing.example.com");
        var baselineReceipt = await policyStore.WriteAsync(
            caller,
            new NativeAcsPolicyWriteRequest(
                NativeAcsPolicyScopeType.Platform,
                ProjectAuthorizationOwner.PlatformResourceId,
                existingHead?.PolicyId ?? "canonical",
                existingHead?.Revision,
                baselineArtifact,
                "v6-drift-base-" + suffix,
                "Seed baseline",
                "v6-drift-base-corr-" + suffix),
            CancellationToken.None);

        var hostRequest = await SeedDeliveredProviderHostRequestAsync(db, authorityStore, suffix);
        var binding = new NativeAcsPolicyProviderHostRequestBinding
        {
            RequestId = hostRequest.RequestId,
            ProviderId = hostRequest.ProviderId,
            ProviderRevision = hostRequest.ProviderRevision,
            Host = hostRequest.Host,
            Port = hostRequest.Port,
        };
        var proposedArtifact = ProviderApprovalFiniteNetworkArtifact("Allowlist", "api.openai.com", "existing.example.com");
        var prepRequest = new NativeAcsPolicyWriteRequest(
            NativeAcsPolicyScopeType.Platform,
            ProjectAuthorizationOwner.PlatformResourceId,
            baselineReceipt.PolicyId,
            baselineReceipt.Revision,
            proposedArtifact,
            "v6-drift-prep-" + suffix,
            "Approve provider host",
            "v6-drift-prep-corr-" + suffix,
            binding);
        var prepReceipt = await policyStore.PrepareAsync(caller, prepRequest, CancellationToken.None);
        var nextRevision = checked(baselineReceipt.Revision + 1);

        // Freeze 2 targets in Environment, but only prove 1 (omitted target).
        var proofStore = new Env.PlatformPolicyProofStore(envDataSource, TimeProvider.System);
        var freezeId = Guid.NewGuid();
        var t1 = "v6-drift-t1-" + suffix;
        var t2 = "v6-drift-t2-" + suffix;
        var p1 = "v6-drift-p1-" + suffix;
        var p2 = "v6-drift-p2-" + suffix;
        var ns1 = "v6-drift-ns1-" + suffix;
        var ns2 = "v6-drift-ns2-" + suffix;
        using var guardKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var sig1 = Convert.ToBase64String(guardKey.SignData(
            Encoding.UTF8.GetBytes($"aks-{p1}\n{p1}\nagentweaver\n{ns1}\n{V6Hash("g1")}\n1\n{V6Hash("pr1")}"),
            HashAlgorithmName.SHA256));
        var sig2 = Convert.ToBase64String(guardKey.SignData(
            Encoding.UTF8.GetBytes($"aks-{p2}\n{p2}\nagentweaver\n{ns2}\n{V6Hash("g2")}\n1\n{V6Hash("pr2")}"),
            HashAlgorithmName.SHA256));
        var freeze = await proofStore.FreezeOperationAsync(new Env.PlatformPolicyFreezeRequest(
            freezeId,
            prepReceipt.PreparationId,
            1,
            baselineReceipt.PolicyId,
            nextRevision,
            proposedArtifact.ContentSha256,
            [
                new Env.PlatformPolicyFreezeTargetInput(
                    t1, p1, "agentweaver", ns1, 1, V6Hash("g1"), V6Hash("pr1"), "uid-1", "10", 1, 0, "r1-" + suffix,
                    PlatformEgressPolicy.Create(1, PlatformEgressMode.Allowlist,
                        [new PlatformEgressDestination("api.openai.com", 443)], proposedArtifact.ContentSha256),
                    new Env.PlatformPolicyClusterAttestation($"aks-{p1}", p1, "agentweaver", ns1, V6Hash("g1"), 1, V6Hash("pr1"), sig1),
                    guardKey.ExportSubjectPublicKeyInfoPem()),
                new Env.PlatformPolicyFreezeTargetInput(
                    t2, p2, "agentweaver", ns2, 1, V6Hash("g2"), V6Hash("pr2"), "uid-2", "20", 1, 0, "r2-" + suffix,
                    PlatformEgressPolicy.Create(1, PlatformEgressMode.Allowlist,
                        [new PlatformEgressDestination("api.openai.com", 443)], proposedArtifact.ContentSha256),
                    new Env.PlatformPolicyClusterAttestation($"aks-{p2}", p2, "agentweaver", ns2, V6Hash("g2"), 1, V6Hash("pr2"), sig2),
                    guardKey.ExportSubjectPublicKeyInfoPem()),
            ]),
            CancellationToken.None);

        var claim1 = freeze.Claims.Single(c => c.TargetId == t1);
        var hold1Id = Guid.NewGuid();
        await proofStore.AcquireHoldAsync(new Env.PlatformPolicyProofHoldRequest(
            hold1Id, t1, p1, "agentweaver", ns1, 1, V6Hash("g1"), V6Hash("pr1"),
            1, prepReceipt.PreparationId.ToString("D"), claim1.Reservation.ReservationId), CancellationToken.None);
        await proofStore.PinReservedPayloadAsync(
            freezeId, t1, hold1Id, V6Hash("pre1"), V6Hash("req1"), V6Hash("old1"), CancellationToken.None);
        var validSnapshot1 = $$"""
            {
              "schemaVersion": 1,
              "SnapshotId": "{{V6Hash("snap1")}}",
              "NamespaceUid": "{{ns1}}",
              "listResourceVersions": { "networkPolicies": "1", "ciliumNetworkPolicies": "1", "ciliumClusterwideNetworkPolicies": "1" },
              "policies": [{ "apiVersion": "cilium.io/v2", "kind": "CiliumNetworkPolicy", "namespace": "agentweaver", "name": "agenthost-platform-egress", "uid": "uid-1", "resourceVersion": "11", "canonicalContent": "{}" }]
            }
            """;
        await proofStore.PersistReceiptAsync(new Env.PlatformPolicyProofReceiptRequest(
            Guid.NewGuid(), hold1Id, t1, claim1.Reservation.ReservationId,
            freeze.SourceEpoch, nextRevision, baselineReceipt.PolicyId, proposedArtifact.ContentSha256,
            claim1.Reservation.Policy.IntentHash, Env.PlatformEgressAcsCompiler.CompilerVersion,
            Env.SystemOnlyPolicySetEvaluation.Version, Env.SystemOnlyPolicyCeiling.Version,
            V6Hash("pr1"), V6Hash("g1"), V6Hash("snap1"), V6Hash("spec1"),
            "11", "uid-1", claim1.Reservation.Generation, validSnapshot1,
            DateTimeOffset.UtcNow), CancellationToken.None);

        var commitRequest = prepRequest with
        {
            IdempotencyKey = "v6-drift-commit-" + suffix,
            PreparationId = prepReceipt.PreparationId,
        };

        // 1. Omitted target fails closed and rolls back.
        await Assert.ThrowsAsync<ProjectConfigException>(() =>
            policyStore.WriteGuardedPlatformAsync(caller, commitRequest, prepReceipt.PreparationId, 1, CancellationToken.None));
        Assert.Equal(baselineReceipt.Revision, (await policyStore.ReadPlatformHeadAsync(CancellationToken.None))!.Revision);

        // Prove target 2 so all frozen targets have receipts.
        var claim2 = freeze.Claims.Single(c => c.TargetId == t2);
        var hold2Id = Guid.NewGuid();
        await proofStore.AcquireHoldAsync(new Env.PlatformPolicyProofHoldRequest(
            hold2Id, t2, p2, "agentweaver", ns2, 1, V6Hash("g2"), V6Hash("pr2"),
            1, prepReceipt.PreparationId.ToString("D"), claim2.Reservation.ReservationId), CancellationToken.None);
        await proofStore.PinReservedPayloadAsync(
            freezeId, t2, hold2Id, V6Hash("pre2"), V6Hash("req2"), V6Hash("old2"), CancellationToken.None);
        var validSnapshot2 = $$"""
            {
              "schemaVersion": 1,
              "SnapshotId": "{{V6Hash("snap2")}}",
              "NamespaceUid": "{{ns2}}",
              "listResourceVersions": { "networkPolicies": "1", "ciliumNetworkPolicies": "1", "ciliumClusterwideNetworkPolicies": "1" },
              "policies": [{ "apiVersion": "cilium.io/v2", "kind": "CiliumNetworkPolicy", "namespace": "agentweaver", "name": "agenthost-platform-egress", "uid": "uid-2", "resourceVersion": "21", "canonicalContent": "{}" }]
            }
            """;
        await proofStore.PersistReceiptAsync(new Env.PlatformPolicyProofReceiptRequest(
            Guid.NewGuid(), hold2Id, t2, claim2.Reservation.ReservationId,
            freeze.SourceEpoch, nextRevision, baselineReceipt.PolicyId, proposedArtifact.ContentSha256,
            claim2.Reservation.Policy.IntentHash, Env.PlatformEgressAcsCompiler.CompilerVersion,
            Env.SystemOnlyPolicySetEvaluation.Version, Env.SystemOnlyPolicyCeiling.Version,
            V6Hash("pr2"), V6Hash("g2"), V6Hash("snap2"), V6Hash("spec2"),
            "21", "uid-2", claim2.Reservation.Generation, validSnapshot2,
            DateTimeOffset.UtcNow), CancellationToken.None);

        // 2. Different actor cannot commit another actor's preparation.
        var actorDenied = await Assert.ThrowsAsync<ProjectConfigException>(() =>
            policyStore.WriteGuardedPlatformAsync(otherCaller, commitRequest, prepReceipt.PreparationId, 1, CancellationToken.None));
        Assert.Equal("forbidden", actorDenied.Code);

        // 3. Registry revision mismatch fails closed and rolls back.
        await Assert.ThrowsAsync<ProjectConfigException>(() =>
            policyStore.WriteGuardedPlatformAsync(caller, commitRequest, prepReceipt.PreparationId, 2, CancellationToken.None));
        Assert.Equal(baselineReceipt.Revision, (await policyStore.ReadPlatformHeadAsync(CancellationToken.None))!.Revision);

        // 4. Commit succeeds atomically with Accepted governance decision, and exact retry replays without advancing head.
        var committed = await policyStore.WriteGuardedPlatformAsync(
            caller, commitRequest, prepReceipt.PreparationId, 1, CancellationToken.None);
        Assert.Equal(nextRevision, committed.Revision);
        Assert.False(committed.Replayed);

        var decisionStore = new ProjectGovernanceDecisionStore(new SimpleDbContextFactory(options), TimeProvider.System);
        var decisions = await decisionStore.ReadHistoryAsync(
            NativeAcsPolicyScopeType.Platform,
            ProjectAuthorizationOwner.PlatformResourceId,
            "platform_policy",
            committed.PolicyId,
            10,
            null,
            CancellationToken.None);
        Assert.Contains(decisions.Items, item =>
            item.Decision.DecisionType == "platform.policy.commit.v1" &&
            item.Decision.Outcome == ProjectGovernanceOutcome.Approve &&
            item.Decision.ApprovalState == ProjectGovernanceApprovalState.Approved &&
            item.Decision.PolicyRevision == committed.Revision &&
            item.Decision.OwnerReceiptId == prepReceipt.PreparationId.ToString("N"));

        var replayed = await policyStore.WriteGuardedPlatformAsync(
            caller, commitRequest, prepReceipt.PreparationId, 1, CancellationToken.None);
        Assert.True(replayed.Replayed);
        Assert.Equal(committed.Revision, replayed.Revision);
        Assert.Equal(committed.AuditId, replayed.AuditId);

        // 5. PUT /api/policies/platform/ with PreparationId stays disabled for new commits, rejects unmapped targets/proofs, and replays committed continuation.
        using var host = await StartNativeAcsPolicyEndpointHostAsync(
            fixture.DataSource, opaPath: null, headWritesEnabled: true);
        using var client = CreatePlatformPolicyWriter(host, subject, tenantId);

        using var replayResponse = await client.PutAsJsonAsync("/api/policies/platform/", new NativeAcsPolicyWriteBody
        {
            ExpectedRevision = baselineReceipt.Revision,
            Artifact = proposedArtifact,
            IdempotencyKey = commitRequest.IdempotencyKey,
            Reason = commitRequest.Reason,
            CorrelationId = commitRequest.CorrelationId,
            ProviderHostRequest = binding,
            PreparationId = prepReceipt.PreparationId,
        });
        Assert.Equal(System.Net.HttpStatusCode.OK, replayResponse.StatusCode);
        var httpReceipt = await replayResponse.Content.ReadFromJsonAsync<NativeAcsPolicyWriteReceipt>(
            new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)
            {
                Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() },
            });
        Assert.NotNull(httpReceipt);
        Assert.True(httpReceipt!.Replayed);
        Assert.Equal(committed.Revision, httpReceipt.Revision);

        using var disabledCommitResponse = await client.PutAsJsonAsync("/api/policies/platform/", new NativeAcsPolicyWriteBody
        {
            ExpectedRevision = committed.Revision,
            Artifact = proposedArtifact,
            IdempotencyKey = "v6-new-commit-" + suffix,
            Reason = commitRequest.Reason,
            CorrelationId = commitRequest.CorrelationId,
            ProviderHostRequest = binding,
            PreparationId = prepReceipt.PreparationId,
        });
        Assert.Equal(System.Net.HttpStatusCode.ServiceUnavailable, disabledCommitResponse.StatusCode);

        using var unmappedTargetsResponse = await client.PutAsJsonAsync("/api/policies/platform/", new
        {
            expectedRevision = committed.Revision,
            artifact = proposedArtifact,
            idempotencyKey = "v6-targets-" + suffix,
            reason = commitRequest.Reason,
            correlationId = commitRequest.CorrelationId,
            preparationId = prepReceipt.PreparationId,
            targets = new[] { t1 },
        });
        Assert.Equal(System.Net.HttpStatusCode.BadRequest, unmappedTargetsResponse.StatusCode);

        // 6. Stale provider draft (advanced after preparation) fails closed and rolls back.
        var prep2Request = new NativeAcsPolicyWriteRequest(
            NativeAcsPolicyScopeType.Platform,
            ProjectAuthorizationOwner.PlatformResourceId,
            committed.PolicyId,
            committed.Revision,
            proposedArtifact,
            "v6-drift-prep2-" + suffix,
            "Approve provider host 2",
            "v6-drift-prep2-corr-" + suffix,
            binding);
        var prep2Receipt = await policyStore.PrepareAsync(caller, prep2Request, CancellationToken.None);
        var owner = await ResolveCallerAsync(
            db, "prep-hr-owner-" + suffix, "prep-hr-tenant-" + suffix,
            ["api.read", "projects.admin"], boundProjectId: hostRequest.ProjectId);
        var draftService = new ModelProviderDraftService(db, TimeProvider.System);
        await draftService.SaveAsync(
            owner,
            ModelProviderBindingScope.Project,
            hostRequest.ProjectId!,
            hostRequest.ProviderId,
            new SaveModelProviderDraftRequest(
                Guid.NewGuid(), 1, "OpenAI Updated " + suffix, "openai", "https://api.anthropic.com/v1", "gpt-5"),
            CancellationToken.None);
        var providerConflict = await Assert.ThrowsAsync<ProjectConfigException>(() =>
            policyStore.WriteGuardedPlatformAsync(
                caller,
                prep2Request with { IdempotencyKey = "v6-drift-commit2-" + suffix, PreparationId = prep2Receipt.PreparationId },
                prep2Receipt.PreparationId,
                1,
                CancellationToken.None));
        Assert.Equal("provider_host_request_stale", providerConflict.Code);
        Assert.Equal(committed.Revision, (await policyStore.ReadPlatformHeadAsync(CancellationToken.None))!.Revision);

        // 7. Concurrent head advance after preparation fails closed and rolls back.
        var headAdvanceReceipt = await policyStore.WriteAsync(
            caller,
            new NativeAcsPolicyWriteRequest(
                NativeAcsPolicyScopeType.Platform,
                ProjectAuthorizationOwner.PlatformResourceId,
                committed.PolicyId,
                committed.Revision,
                baselineArtifact,
                "v6-drift-head-advance-" + suffix,
                "Concurrent head advance",
                "v6-drift-head-advance-corr-" + suffix),
            CancellationToken.None);
        var headConflict = await Assert.ThrowsAsync<ProjectConfigException>(() =>
            policyStore.WriteGuardedPlatformAsync(
                caller,
                prep2Request with { IdempotencyKey = "v6-drift-head-conflict-" + suffix, PreparationId = prep2Receipt.PreparationId },
                prep2Receipt.PreparationId,
                1,
                CancellationToken.None));
        Assert.Equal("revision_conflict", headConflict.Code);
        Assert.Equal(headAdvanceReceipt.Revision, (await policyStore.ReadPlatformHeadAsync(CancellationToken.None))!.Revision);

        // 7. Revoked authority blocks replay and future commits.
        var platformGrant = caller.Grants.Single(g => g.Role == ProjectAuthorityRole.PlatformAdmin);
        await authorityStore.RevokeRoleAssignmentAsync(
            platformGrant.AssignmentId,
            platformGrant.Revision,
            "revoke-" + suffix,
            CancellationToken.None);
        await Assert.ThrowsAsync<ProjectConfigException>(() =>
            policyStore.FindReplayAsync(caller, commitRequest, CancellationToken.None));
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
