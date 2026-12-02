extern alias EnvironmentService;

using System.Collections.Immutable;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using Agentweaver.Abstractions;
using Agentweaver.Persistence.Postgres;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;
using Env = EnvironmentService::Agentweaver.Environment;

namespace Agentweaver.Projects.Config.Tests;

public sealed partial class ProjectsConfigPostgresTests
{
    private static async Task<NpgsqlDataSource> MigrateEnvironmentAndApplyCanonicalGrantsAsync(
        NpgsqlDataSource adminDataSource,
        string connectionString)
    {
        await using (var roleSetup = adminDataSource.CreateCommand(
            """
            DO $$
            BEGIN
                IF NOT EXISTS (SELECT 1 FROM pg_catalog.pg_roles WHERE rolname = 'agentweaver-id-p1-postgres-migration') THEN
                    CREATE ROLE "agentweaver-id-p1-postgres-migration" NOLOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOINHERIT;
                END IF;
                IF NOT EXISTS (SELECT 1 FROM pg_catalog.pg_roles WHERE rolname = 'agentweaver-id-environment') THEN
                    CREATE ROLE "agentweaver-id-environment" NOLOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOINHERIT;
                END IF;
                IF NOT EXISTS (SELECT 1 FROM pg_catalog.pg_roles WHERE rolname = 'agentweaver-id-projects-config') THEN
                    CREATE ROLE "agentweaver-id-projects-config" NOLOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOINHERIT;
                END IF;
                IF NOT EXISTS (SELECT 1 FROM pg_catalog.pg_roles WHERE rolname = 'agentweaver-id-projects-config-migration') THEN
                    CREATE ROLE "agentweaver-id-projects-config-migration" NOLOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOINHERIT;
                END IF;
            END $$;
            CREATE SCHEMA IF NOT EXISTS environment AUTHORIZATION "agentweaver-id-p1-postgres-migration";
            """))
        {
            await roleSetup.ExecuteNonQueryAsync();
        }

        var envMigConnectionString = new NpgsqlConnectionStringBuilder(connectionString)
        {
            Options = "-c role=agentweaver-id-p1-postgres-migration",
        }.ConnectionString;
        var envMigDataSource = NpgsqlDataSource.Create(envMigConnectionString);
        var envDbOptions = new DbContextOptionsBuilder<Env.EnvironmentDbContext>()
            .UseNpgsql(envMigConnectionString, npgsql =>
                npgsql.MigrationsHistoryTable("__ef_migrations_history", Env.EnvironmentDbContext.Schema))
            .Options;
        await Env.EnvironmentMigrator.MigrateAsync(envMigDataSource, envDbOptions);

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
        await using (var envMigConn = await envMigDataSource.OpenConnectionAsync())
        {
            await PlannedRuntimeGrants.ApplyAndVerifyAsync(envMigConn, envPlan);
        }

        return envMigDataSource;
    }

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

        await using var adminDataSource = NpgsqlDataSource.Create(connectionString);
        await using var envDataSource = await MigrateEnvironmentAndApplyCanonicalGrantsAsync(
            adminDataSource, connectionString);

        // Verify commit_guarded_platform_policy is owned by the non-superuser Projects migration owner.
        await using (var ownerCheck = adminDataSource.CreateCommand(
            """
            SELECT r.rolname = 'agentweaver-id-projects-config-migration'
               AND NOT r.rolsuper
               AND NOT pg_catalog.pg_has_role('agentweaver-id-projects-config', 'agentweaver-id-projects-config-migration', 'MEMBER')
               AND NOT pg_catalog.pg_has_role('agentweaver-id-projects-config', 'agentweaver-id-p1-postgres-migration', 'MEMBER')
            FROM pg_catalog.pg_proc p
            JOIN pg_catalog.pg_namespace n ON n.oid = p.pronamespace
            JOIN pg_catalog.pg_roles r ON r.oid = p.proowner
            WHERE n.nspname = 'projects_config'
              AND p.proname = 'commit_guarded_platform_policy'
            """))
        {
            Assert.True((bool)(await ownerCheck.ExecuteScalarAsync())!);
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
        var nextRevision = checked((expectedRevision ?? 0) + 1);
        var artifact = CreateValidNativeAcsArtifact("v6-commit");
        var policyStore = new NativeAcsPolicyStore(
            new SimpleDbContextFactory(options), TimeProvider.System, DataProtectionProvider.Create("test"));
        var prepWriteRequest = new NativeAcsPolicyWriteRequest(
            NativeAcsPolicyScopeType.Platform,
            ProjectAuthorizationOwner.PlatformResourceId,
            "canonical",
            ExpectedRevision: expectedRevision,
            artifact,
            IdempotencyKey: "prep-" + suffix,
            Reason: "guarded commit",
            CorrelationId: "corr-" + suffix);
        var prepReceipt = await policyStore.PrepareAsync(caller, prepWriteRequest, CancellationToken.None);
        var prepId = prepReceipt.PreparationId;
        var writeRequest = prepWriteRequest with
        {
            IdempotencyKey = "commit-" + suffix,
            PreparationId = prepId,
        };

        // Ensure clean enrollment/freeze singleton state for this test, and verify uninitialized enrollment fails closed.
        await using (var resetEnv = adminDataSource.CreateCommand(
            """
            DELETE FROM environment.platform_policy_active_claims;
            DELETE FROM environment.platform_policy_abort_handoffs;
            DELETE FROM environment.platform_policy_freezes;
            DELETE FROM environment.platform_policy_enrolled_targets;
            UPDATE environment.platform_policy_coordination SET registry_revision = 0;
            """))
        {
            await resetEnv.ExecuteNonQueryAsync();
        }

        // 1. Without enrolled target or active freeze/receipts in environment, guarded write fails and rolls back Projects writes.
        await Assert.ThrowsAsync<ProjectConfigException>(() =>
            policyStore.WriteGuardedPlatformAsync(caller, writeRequest, prepId, null, CancellationToken.None));
        var headAfterFailure = await policyStore.ReadPlatformHeadAsync(CancellationToken.None);
        Assert.Equal(expectedRevision, headAfterFailure?.Revision);

        // 2. Enroll target, freeze, reserve, hold, and persist receipt in environment.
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
        var attestation = new Env.PlatformPolicyClusterAttestation(
            clusterId, physicalTarget, "agentweaver", nsUid, V6Hash("guard"), 1,
            V6Hash("profile"),
            Convert.ToBase64String(guardKey.SignData(
                attestationPayloadWithGuard, System.Security.Cryptography.HashAlgorithmName.SHA256)));
        var publicKeyPem = guardKey.ExportSubjectPublicKeyInfoPem();

        var enrolled = await proofStore.EnrollTargetAsync(new Env.PlatformPolicyTargetEnrollmentRequest(
            targetId, physicalTarget, "agentweaver", nsUid, clusterId,
            ExpectedRegistryRevision: 0, SealEpoch: 1, V6Hash("guard"), V6Hash("profile"),
            attestation, publicKeyPem, "platform-maintainer", "test-maintainer"), CancellationToken.None);
        Assert.Equal(1L, enrolled.RegistryRevision);

        var freeze = await proofStore.FreezeEnrolledTargetAsync(new Env.PlatformPolicyEnrolledFreezeRequest(
            freezeId,
            prepId,
            enrolled.RegistryRevision,
            "canonical",
            nextRevision,
            artifact.ContentSha256,
            "uid-1",
            "10",
            1,
            0,
            "res-" + suffix,
            PlatformEgressPolicy.Create(1, PlatformEgressMode.Allowlist,
                [new PlatformEgressDestination("api.openai.com", 443)], artifact.ContentSha256),
            attestation),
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

        // 3. Verify restricted roles: runtime role has no Environment access; Projects owner has no direct table access; environment role cannot execute either.
        await using (var rtConn = await adminDataSource.OpenConnectionAsync())
        await using (var rtTx = await rtConn.BeginTransactionAsync(System.Data.IsolationLevel.Serializable))
        {
            await using (var setRole = new NpgsqlCommand("SET LOCAL ROLE \"agentweaver-id-projects-config\"", rtConn, rtTx))
                await setRole.ExecuteNonQueryAsync();

            await using (var checkCmd = new NpgsqlCommand(
                "SELECT freeze_id, source_epoch, coordination_generation, registry_revision FROM environment.require_current_platform_policy_receipts(@p, @r, @pid, @nr, @h)",
                rtConn, rtTx))
            {
                checkCmd.Parameters.AddWithValue("p", prepId);
                checkCmd.Parameters.AddWithValue("r", 1L);
                checkCmd.Parameters.AddWithValue("pid", "canonical");
                checkCmd.Parameters.AddWithValue("nr", nextRevision);
                checkCmd.Parameters.AddWithValue("h", artifact.ContentSha256);
                var denied = await Assert.ThrowsAsync<PostgresException>(() => checkCmd.ExecuteReaderAsync());
                Assert.Equal("42501", denied.SqlState);
            }
            await rtTx.RollbackAsync();
        }

        await using (var rtConn = await adminDataSource.OpenConnectionAsync())
        await using (var rtTx = await rtConn.BeginTransactionAsync(System.Data.IsolationLevel.Serializable))
        {
            await using (var setRole = new NpgsqlCommand("SET LOCAL ROLE \"agentweaver-id-projects-config\"", rtConn, rtTx))
                await setRole.ExecuteNonQueryAsync();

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

        await using (var migConn = await adminDataSource.OpenConnectionAsync())
        await using (var migTx = await migConn.BeginTransactionAsync(System.Data.IsolationLevel.Serializable))
        {
            await using (var setMig = new NpgsqlCommand("SET LOCAL ROLE \"agentweaver-id-projects-config-migration\"", migConn, migTx))
                await setMig.ExecuteNonQueryAsync();
            await using var directRegistryDeny = new NpgsqlCommand(
                "SELECT registry_revision FROM environment.platform_policy_enrolled_targets",
                migConn, migTx);
            var denied = await Assert.ThrowsAsync<PostgresException>(() => directRegistryDeny.ExecuteScalarAsync());
            Assert.Equal("42501", denied.SqlState);
            await migTx.RollbackAsync();
        }

        // Runtime role cannot directly write protected Platform Policy head, idempotency receipt, or Platform commit outbox event,
        // while Project Policy outbox writes remain permitted.
        await using (var rtConn = await adminDataSource.OpenConnectionAsync())
        await using (var rtTx = await rtConn.BeginTransactionAsync(System.Data.IsolationLevel.Serializable))
        {
            await using (var setRole = new NpgsqlCommand("SET LOCAL ROLE \"agentweaver-id-projects-config\"", rtConn, rtTx))
                await setRole.ExecuteNonQueryAsync();
            await using (var directHeadDeny = new NpgsqlCommand(
                """
                INSERT INTO projects_config.native_acs_policy_heads
                    (scope_type, scope_id, policy_id, current_revision, created_at, updated_at)
                VALUES ('Platform', 'default', 'forged', 1, now(), now())
                ON CONFLICT (scope_type, scope_id, policy_id)
                DO UPDATE SET current_revision = projects_config.native_acs_policy_heads.current_revision + 1
                """,
                rtConn, rtTx))
            {
                var headDenied = await Assert.ThrowsAsync<PostgresException>(() => directHeadDeny.ExecuteNonQueryAsync());
                Assert.Equal("42501", headDenied.SqlState);
            }
            await rtTx.RollbackAsync();
        }

        await using (var rtConn = await adminDataSource.OpenConnectionAsync())
        await using (var rtTx = await rtConn.BeginTransactionAsync(System.Data.IsolationLevel.Serializable))
        {
            await using (var setRole = new NpgsqlCommand("SET LOCAL ROLE \"agentweaver-id-projects-config\"", rtConn, rtTx))
                await setRole.ExecuteNonQueryAsync();
            await using (var directIdemDeny = new NpgsqlCommand(
                """
                INSERT INTO projects_config.native_acs_policy_idempotency
                    (scope_digest, scope_type, scope_id, policy_id, actor_issuer, actor_id,
                     idempotency_key, request_digest, receipt, created_at)
                VALUES (@sd, 'Platform', 'default', 'canonical', 'iss', 'act', 'k', @rd, '{}'::jsonb, now())
                """,
                rtConn, rtTx))
            {
                directIdemDeny.Parameters.AddWithValue("sd", V6Hash("direct-idem-" + suffix));
                directIdemDeny.Parameters.AddWithValue("rd", V6Hash("direct-req-" + suffix));
                var idemDenied = await Assert.ThrowsAsync<PostgresException>(() => directIdemDeny.ExecuteNonQueryAsync());
                Assert.Equal("42501", idemDenied.SqlState);
            }
            await rtTx.RollbackAsync();
        }

        await using (var rtConn = await adminDataSource.OpenConnectionAsync())
        await using (var rtTx = await rtConn.BeginTransactionAsync(System.Data.IsolationLevel.Serializable))
        {
            await using (var setRole = new NpgsqlCommand("SET LOCAL ROLE \"agentweaver-id-projects-config\"", rtConn, rtTx))
                await setRole.ExecuteNonQueryAsync();
            await using (var directOutboxDeny = new NpgsqlCommand(
                """
                INSERT INTO projects_config.native_acs_policy_outbox
                    (outbox_id, event_type, payload, created_at)
                VALUES (@oid, 'native_acs.policy_revision_committed.v1', '{"scopeType":"Platform"}'::jsonb, now())
                """,
                rtConn, rtTx))
            {
                directOutboxDeny.Parameters.AddWithValue("oid", Guid.NewGuid());
                var outboxDenied = await Assert.ThrowsAsync<PostgresException>(() => directOutboxDeny.ExecuteNonQueryAsync());
                Assert.Equal("42501", outboxDenied.SqlState);
            }
            await rtTx.RollbackAsync();
        }

        await using (var rtConn = await adminDataSource.OpenConnectionAsync())
        await using (var rtTx = await rtConn.BeginTransactionAsync(System.Data.IsolationLevel.Serializable))
        {
            await using (var setRole = new NpgsqlCommand("SET LOCAL ROLE \"agentweaver-id-projects-config\"", rtConn, rtTx))
                await setRole.ExecuteNonQueryAsync();
            await using (var projectOutboxAllow = new NpgsqlCommand(
                """
                INSERT INTO projects_config.native_acs_policy_outbox
                    (outbox_id, event_type, payload, created_at)
                VALUES (@oid, 'native_acs.policy_revision_committed.v1', '{"scopeType":"Project"}'::jsonb, now())
                """,
                rtConn, rtTx))
            {
                projectOutboxAllow.Parameters.AddWithValue("oid", Guid.NewGuid());
                Assert.Equal(1, await projectOutboxAllow.ExecuteNonQueryAsync());
            }
            await rtTx.RollbackAsync();
        }

        await using (var envRoleConn = await adminDataSource.OpenConnectionAsync())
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

        await using (var envRoleConn = await adminDataSource.OpenConnectionAsync())
        await using (var envRoleTx = await envRoleConn.BeginTransactionAsync(System.Data.IsolationLevel.Serializable))
        {
            await using (var setEnv = new NpgsqlCommand("SET LOCAL ROLE \"agentweaver-id-environment\"", envRoleConn, envRoleTx))
                await setEnv.ExecuteNonQueryAsync();
            await using (var freezeCommitDeny = new NpgsqlCommand(
                "UPDATE environment.platform_policy_freezes SET state = 'Committed' WHERE freeze_id = @f",
                envRoleConn, envRoleTx))
            {
                freezeCommitDeny.Parameters.AddWithValue("f", freezeId);
                var freezeDenied = await Assert.ThrowsAsync<PostgresException>(() => freezeCommitDeny.ExecuteNonQueryAsync());
                Assert.Equal("42501", freezeDenied.SqlState);
            }
            await envRoleTx.RollbackAsync();
        }

        await using (var envRoleConn = await adminDataSource.OpenConnectionAsync())
        await using (var envRoleTx = await envRoleConn.BeginTransactionAsync(System.Data.IsolationLevel.Serializable))
        {
            await using (var setEnv = new NpgsqlCommand("SET LOCAL ROLE \"agentweaver-id-environment\"", envRoleConn, envRoleTx))
                await setEnv.ExecuteNonQueryAsync();
            await using (var freezeInsertCommitDeny = new NpgsqlCommand(
                """
                INSERT INTO environment.platform_policy_freezes
                    (freeze_id, preparation_id, registry_revision, source_epoch, policy_id,
                     next_revision, artifact_hash, state, coordination_generation, created_at)
                VALUES (@f, @p, 1, 999, 'canonical', 1, @h, 'Committed', 1, now())
                """,
                envRoleConn, envRoleTx))
            {
                freezeInsertCommitDeny.Parameters.AddWithValue("f", Guid.NewGuid());
                freezeInsertCommitDeny.Parameters.AddWithValue("p", Guid.NewGuid());
                freezeInsertCommitDeny.Parameters.AddWithValue("h", artifact.ContentSha256);
                var insertDenied = await Assert.ThrowsAsync<PostgresException>(() => freezeInsertCommitDeny.ExecuteNonQueryAsync());
                Assert.Equal("42501", insertDenied.SqlState);
            }
            await envRoleTx.RollbackAsync();
        }

        // 4. Drive guarded write using the runtime role (NO migration-role membership).
        var restrictedLogin = "v6_rt_" + suffix[..12];
        await using (var loginCmd = adminDataSource.CreateCommand(
            $"""
            CREATE ROLE "{restrictedLogin}" LOGIN PASSWORD 'test-password-123' NOSUPERUSER NOCREATEDB NOCREATEROLE NOINHERIT;
            GRANT "agentweaver-id-projects-config" TO "{restrictedLogin}";
            ALTER ROLE "{restrictedLogin}" SET ROLE "agentweaver-id-projects-config";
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

        // Stale registry revision fails closed.
        await Assert.ThrowsAsync<ProjectConfigException>(() =>
            restrictedPolicyStore.WriteGuardedPlatformAsync(
                caller, writeRequest, prepId, enrolled.RegistryRevision + 1, CancellationToken.None));

        var receipt = await restrictedPolicyStore.WriteGuardedPlatformAsync(
            caller, writeRequest, prepId, null, CancellationToken.None);
        Assert.False(receipt.Replayed);
        Assert.Equal(nextRevision, receipt.Revision);
        Assert.Equal(artifact.ContentSha256, receipt.ContentSha256);

        // Exact retry returns saved receipt without advancing head again.
        var replayReceipt = await restrictedPolicyStore.WriteGuardedPlatformAsync(
            caller, writeRequest, prepId, null, CancellationToken.None);
        Assert.True(replayReceipt.Replayed);
        Assert.Equal(receipt.Revision, replayReceipt.Revision);
        Assert.Equal(receipt.AuditId, replayReceipt.AuditId);
        Assert.Equal(receipt.OutboxId, replayReceipt.OutboxId);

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

        await using var adminDataSource = NpgsqlDataSource.Create(connectionString);
        await using var envDataSource = await MigrateEnvironmentAndApplyCanonicalGrantsAsync(
            adminDataSource, connectionString);

        // Ensure clean enrollment/freeze singleton state and seed enrolled target for registry_revision = 1.
        await using (var resetEnv = adminDataSource.CreateCommand(
            """
            DELETE FROM environment.platform_policy_active_claims;
            DELETE FROM environment.platform_policy_abort_handoffs;
            DELETE FROM environment.platform_policy_freezes;
            DELETE FROM environment.platform_policy_enrolled_targets;
            UPDATE environment.platform_policy_coordination SET registry_revision = 0;
            """))
        {
            await resetEnv.ExecuteNonQueryAsync();
        }
        var proofStore = new Env.PlatformPolicyProofStore(envDataSource, TimeProvider.System);
        var suffix = Guid.NewGuid().ToString("N");
        var t1 = "v6-drift-t1-" + suffix;
        var p1 = "v6-drift-p1-" + suffix;
        var ns1 = "v6-drift-ns1-" + suffix;
        using var guardKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var sig1 = Convert.ToBase64String(guardKey.SignData(
            Encoding.UTF8.GetBytes($"aks-{p1}\n{p1}\nagentweaver\n{ns1}\n{V6Hash("g1")}\n1\n{V6Hash("pr1")}"),
            HashAlgorithmName.SHA256));
        await proofStore.EnrollTargetAsync(new Env.PlatformPolicyTargetEnrollmentRequest(
            t1, p1, "agentweaver", ns1, $"aks-{p1}", 0, 1, V6Hash("g1"), V6Hash("pr1"),
            new Env.PlatformPolicyClusterAttestation($"aks-{p1}", p1, "agentweaver", ns1, V6Hash("g1"), 1, V6Hash("pr1"), sig1),
            guardKey.ExportSubjectPublicKeyInfoPem(), "platform-maintainer", "test-maintainer"), CancellationToken.None);

        var authorityStore = new ProjectsConfigPrivilegedAuthorityStore(options, TimeProvider.System);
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
        var freezeId = Guid.NewGuid();
        var t2 = "v6-drift-t2-" + suffix;
        var p2 = "v6-drift-p2-" + suffix;
        var ns2 = "v6-drift-ns2-" + suffix;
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

        // Extra targets (t1 + t2) at the enrolled registry_revision fail closed and roll back.
        await Assert.ThrowsAsync<ProjectConfigException>(() =>
            policyStore.WriteGuardedPlatformAsync(caller, commitRequest, prepReceipt.PreparationId, 1, CancellationToken.None));
        Assert.Equal(baselineReceipt.Revision, (await policyStore.ReadPlatformHeadAsync(CancellationToken.None))!.Revision);

        // Abort the multi-target freeze (verifies abort transition still works) and converge its handoffs.
        await proofStore.AbortFreezeAsync(freezeId, CancellationToken.None);
        await using (var convergeAbort = adminDataSource.CreateCommand(
            """
            UPDATE environment.platform_policy_abort_handoffs
            SET state = 'Converged',
                outcome = 'MarkerApplied',
                observed_resource_version = '99',
                converged_at = now()
            WHERE state = 'Pending';
            """))
        {
            await convergeAbort.ExecuteNonQueryAsync();
        }

        // Test a different fully proved target (t2 != enrolled t1) using a fresh preparation.
        var wrongPrepRequest = prepRequest with { IdempotencyKey = "v6-drift-wrong-prep-" + suffix };
        var wrongPrepReceipt = await policyStore.PrepareAsync(caller, wrongPrepRequest, CancellationToken.None);
        var wrongCommitRequest = wrongPrepRequest with
        {
            IdempotencyKey = "v6-drift-wrong-commit-" + suffix,
            PreparationId = wrongPrepReceipt.PreparationId,
        };
        var wrongTargetFreezeId = Guid.NewGuid();
        var wrongTargetFreeze = await proofStore.FreezeOperationAsync(new Env.PlatformPolicyFreezeRequest(
            wrongTargetFreezeId,
            wrongPrepReceipt.PreparationId,
            1,
            baselineReceipt.PolicyId,
            nextRevision,
            proposedArtifact.ContentSha256,
            [
                new Env.PlatformPolicyFreezeTargetInput(
                    t2, p2, "agentweaver", ns2, 1, V6Hash("g2"), V6Hash("pr2"), "uid-2", "20", 1, 0, "r2-only-" + suffix,
                    PlatformEgressPolicy.Create(1, PlatformEgressMode.Allowlist,
                        [new PlatformEgressDestination("api.openai.com", 443)], proposedArtifact.ContentSha256),
                    new Env.PlatformPolicyClusterAttestation($"aks-{p2}", p2, "agentweaver", ns2, V6Hash("g2"), 1, V6Hash("pr2"), sig2),
                    guardKey.ExportSubjectPublicKeyInfoPem()),
            ]),
            CancellationToken.None);
        var wrongClaim = Assert.Single(wrongTargetFreeze.Claims);
        var wrongHoldId = Guid.NewGuid();
        await proofStore.AcquireHoldAsync(new Env.PlatformPolicyProofHoldRequest(
            wrongHoldId, t2, p2, "agentweaver", ns2, 1, V6Hash("g2"), V6Hash("pr2"),
            1, wrongPrepReceipt.PreparationId.ToString("D"), wrongClaim.Reservation.ReservationId), CancellationToken.None);
        await proofStore.PinReservedPayloadAsync(
            wrongTargetFreezeId, t2, wrongHoldId, V6Hash("pre2b"), V6Hash("req2b"), V6Hash("old2b"), CancellationToken.None);
        await proofStore.PersistReceiptAsync(new Env.PlatformPolicyProofReceiptRequest(
            Guid.NewGuid(), wrongHoldId, t2, wrongClaim.Reservation.ReservationId,
            wrongTargetFreeze.SourceEpoch, nextRevision, baselineReceipt.PolicyId, proposedArtifact.ContentSha256,
            wrongClaim.Reservation.Policy.IntentHash, Env.PlatformEgressAcsCompiler.CompilerVersion,
            Env.SystemOnlyPolicySetEvaluation.Version, Env.SystemOnlyPolicyCeiling.Version,
            V6Hash("pr2"), V6Hash("g2"), V6Hash("snap2"), V6Hash("spec2"),
            "21", "uid-2", wrongClaim.Reservation.Generation, validSnapshot2,
            DateTimeOffset.UtcNow), CancellationToken.None);

        await Assert.ThrowsAsync<ProjectConfigException>(() =>
            policyStore.WriteGuardedPlatformAsync(caller, wrongCommitRequest, wrongPrepReceipt.PreparationId, 1, CancellationToken.None));
        Assert.Equal(baselineReceipt.Revision, (await policyStore.ReadPlatformHeadAsync(CancellationToken.None))!.Revision);

        await proofStore.AbortFreezeAsync(wrongTargetFreezeId, CancellationToken.None);
        await using (var convergeWrongAbort = adminDataSource.CreateCommand(
            """
            UPDATE environment.platform_policy_abort_handoffs
            SET state = 'Converged',
                outcome = 'MarkerApplied',
                observed_resource_version = '99',
                converged_at = now()
            WHERE state = 'Pending';
            """))
        {
            await convergeWrongAbort.ExecuteNonQueryAsync();
        }

        // Freeze and prove ONLY the enrolled singleton t1 with a fresh preparation.
        var singlePrepRequest = prepRequest with { IdempotencyKey = "v6-drift-single-prep-" + suffix };
        prepReceipt = await policyStore.PrepareAsync(caller, singlePrepRequest, CancellationToken.None);
        commitRequest = singlePrepRequest with
        {
            IdempotencyKey = "v6-drift-commit-" + suffix,
            PreparationId = prepReceipt.PreparationId,
        };
        var singleFreezeId = Guid.NewGuid();
        var singleFreeze = await proofStore.FreezeEnrolledTargetAsync(new Env.PlatformPolicyEnrolledFreezeRequest(
            singleFreezeId,
            prepReceipt.PreparationId,
            1,
            baselineReceipt.PolicyId,
            nextRevision,
            proposedArtifact.ContentSha256,
            "uid-1",
            "10",
            1,
            0,
            "r1-only-" + suffix,
            PlatformEgressPolicy.Create(1, PlatformEgressMode.Allowlist,
                [new PlatformEgressDestination("api.openai.com", 443)], proposedArtifact.ContentSha256),
            new Env.PlatformPolicyClusterAttestation($"aks-{p1}", p1, "agentweaver", ns1, V6Hash("g1"), 1, V6Hash("pr1"), sig1)),
            CancellationToken.None);
        var singleClaim = Assert.Single(singleFreeze.Claims);
        var singleHoldId = Guid.NewGuid();
        await proofStore.AcquireHoldAsync(new Env.PlatformPolicyProofHoldRequest(
            singleHoldId, t1, p1, "agentweaver", ns1, 1, V6Hash("g1"), V6Hash("pr1"),
            1, prepReceipt.PreparationId.ToString("D"), singleClaim.Reservation.ReservationId), CancellationToken.None);
        await proofStore.PinReservedPayloadAsync(
            singleFreezeId, t1, singleHoldId, V6Hash("pre1b"), V6Hash("req1b"), V6Hash("old1b"), CancellationToken.None);
        await proofStore.PersistReceiptAsync(new Env.PlatformPolicyProofReceiptRequest(
            Guid.NewGuid(), singleHoldId, t1, singleClaim.Reservation.ReservationId,
            singleFreeze.SourceEpoch, nextRevision, baselineReceipt.PolicyId, proposedArtifact.ContentSha256,
            singleClaim.Reservation.Policy.IntentHash, Env.PlatformEgressAcsCompiler.CompilerVersion,
            Env.SystemOnlyPolicySetEvaluation.Version, Env.SystemOnlyPolicyCeiling.Version,
            V6Hash("pr1"), V6Hash("g1"), V6Hash("snap1"), V6Hash("spec1"),
            "11", "uid-1", singleClaim.Reservation.Generation, validSnapshot1,
            DateTimeOffset.UtcNow), CancellationToken.None);

        // Tampered manifest bytes (with matching contentSha256) and omitted provider binding fail closed inside owner function.
        var tamperedArtifactRequest = commitRequest with
        {
            Artifact = commitRequest.Artifact with { ManifestBytes = Encoding.UTF8.GetBytes("{\"tampered\":true}").ToImmutableArray() },
        };
        await Assert.ThrowsAsync<ProjectConfigException>(() =>
            policyStore.WriteGuardedPlatformAsync(caller, tamperedArtifactRequest, prepReceipt.PreparationId, 1, CancellationToken.None));
        var omittedProviderRequest = commitRequest with { ProviderHostRequest = null };
        var omittedProviderEx = await Assert.ThrowsAsync<ProjectConfigException>(() =>
            policyStore.WriteGuardedPlatformAsync(caller, omittedProviderRequest, prepReceipt.PreparationId, 1, CancellationToken.None));
        Assert.Equal("provider_host_request_mismatch", omittedProviderEx.Code);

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

    [Fact]
    public async Task GuardedPlatformPutRouteCommitsWithExactReplayAndRespectsOptInFlag()
    {
        await using var db = CreateDbContext();
        var options = CreateDbContextOptions();
        var connectionString = fixture.ConnectionString;

        await using var adminDataSource = NpgsqlDataSource.Create(connectionString);
        await using var envDataSource = await MigrateEnvironmentAndApplyCanonicalGrantsAsync(
            adminDataSource, connectionString);

        var suffix = Guid.NewGuid().ToString("N");
        var runtimeLogin = "v6_http_rt_" + suffix[..12];
        await using (var roleSetup = adminDataSource.CreateCommand(
            $"""
            CREATE ROLE "{runtimeLogin}" LOGIN PASSWORD 'test-password-123' NOSUPERUSER NOCREATEDB NOCREATEROLE NOINHERIT;
            GRANT "agentweaver-id-projects-config" TO "{runtimeLogin}";
            ALTER ROLE "{runtimeLogin}" SET ROLE "agentweaver-id-projects-config";
            DELETE FROM environment.platform_policy_active_claims;
            DELETE FROM environment.platform_policy_abort_handoffs;
            DELETE FROM environment.platform_policy_freezes;
            DELETE FROM environment.platform_policy_enrolled_targets;
            UPDATE environment.platform_policy_coordination SET registry_revision = 0;
            """))
        {
            await roleSetup.ExecuteNonQueryAsync();
        }

        var authorityStore = new ProjectsConfigPrivilegedAuthorityStore(options, TimeProvider.System);
        var tenantId = "v6-http-tenant-" + suffix;
        var subject = "v6-http-owner-" + suffix;
        var caller = await SeedCallerAsync(db, authorityStore, subject, tenantId,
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
                "v6-http-base-" + suffix,
                "Seed baseline",
                "v6-http-base-corr-" + suffix),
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
        var prepReceipt = await policyStore.PrepareAsync(
            caller,
            new NativeAcsPolicyWriteRequest(
                NativeAcsPolicyScopeType.Platform,
                ProjectAuthorizationOwner.PlatformResourceId,
                baselineReceipt.PolicyId,
                baselineReceipt.Revision,
                proposedArtifact,
                "v6-http-prep-" + suffix,
                "Prepare HTTP guarded commit",
                "v6-http-prep-corr-" + suffix,
                binding),
            CancellationToken.None);
        var nextRevision = checked(baselineReceipt.Revision + 1);

        var proofStore = new Env.PlatformPolicyProofStore(envDataSource, TimeProvider.System);
        var targetId = "v6-http-target-" + suffix;
        var physicalTarget = "v6-http-cluster-" + suffix;
        var nsUid = "v6-http-ns-" + suffix;
        using var guardKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var attestation = new Env.PlatformPolicyClusterAttestation(
            $"aks-{physicalTarget}", physicalTarget, "agentweaver", nsUid, V6Hash("guard"), 1, V6Hash("profile"),
            Convert.ToBase64String(guardKey.SignData(
                Encoding.UTF8.GetBytes($"aks-{physicalTarget}\n{physicalTarget}\nagentweaver\n{nsUid}\n{V6Hash("guard")}\n1\n{V6Hash("profile")}"),
                HashAlgorithmName.SHA256)));
        var enrolled = await proofStore.EnrollTargetAsync(new Env.PlatformPolicyTargetEnrollmentRequest(
            targetId, physicalTarget, "agentweaver", nsUid, $"aks-{physicalTarget}", 0, 1,
            V6Hash("guard"), V6Hash("profile"), attestation, guardKey.ExportSubjectPublicKeyInfoPem(),
            "platform-maintainer", "test-maintainer"), CancellationToken.None);

        var freezeId = Guid.NewGuid();
        var freeze = await proofStore.FreezeEnrolledTargetAsync(new Env.PlatformPolicyEnrolledFreezeRequest(
            freezeId, prepReceipt.PreparationId, enrolled.RegistryRevision, baselineReceipt.PolicyId,
            nextRevision, proposedArtifact.ContentSha256, "uid-1", "10", 1, 0, "res-" + suffix,
            PlatformEgressPolicy.Create(1, PlatformEgressMode.Allowlist,
                [new PlatformEgressDestination("api.openai.com", 443)], proposedArtifact.ContentSha256),
            attestation), CancellationToken.None);
        var claim = Assert.Single(freeze.Claims);
        var holdId = Guid.NewGuid();
        await proofStore.AcquireHoldAsync(new Env.PlatformPolicyProofHoldRequest(
            holdId, targetId, physicalTarget, "agentweaver", nsUid, 1, V6Hash("guard"), V6Hash("profile"),
            enrolled.RegistryRevision, prepReceipt.PreparationId.ToString("D"), claim.Reservation.ReservationId),
            CancellationToken.None);
        await proofStore.PinReservedPayloadAsync(
            freezeId, targetId, holdId, V6Hash("pre"), V6Hash("req"), V6Hash("old"), CancellationToken.None);
        var validSnapshotJson = $$"""
            {
              "schemaVersion": 1,
              "SnapshotId": "{{V6Hash("snap")}}",
              "NamespaceUid": "{{nsUid}}",
              "listResourceVersions": { "networkPolicies": "1", "ciliumNetworkPolicies": "1", "ciliumClusterwideNetworkPolicies": "1" },
              "policies": [{ "apiVersion": "cilium.io/v2", "kind": "CiliumNetworkPolicy", "namespace": "agentweaver", "name": "agenthost-platform-egress", "uid": "uid-1", "resourceVersion": "11", "canonicalContent": "{}" }]
            }
            """;
        await proofStore.PersistReceiptAsync(new Env.PlatformPolicyProofReceiptRequest(
            Guid.NewGuid(), holdId, targetId, claim.Reservation.ReservationId,
            freeze.SourceEpoch, nextRevision, baselineReceipt.PolicyId, proposedArtifact.ContentSha256,
            claim.Reservation.Policy.IntentHash, Env.PlatformEgressAcsCompiler.CompilerVersion,
            Env.SystemOnlyPolicySetEvaluation.Version, Env.SystemOnlyPolicyCeiling.Version,
            V6Hash("profile"), V6Hash("guard"), V6Hash("snap"), V6Hash("spec"),
            "11", "uid-1", claim.Reservation.Generation, validSnapshotJson,
            DateTimeOffset.UtcNow), CancellationToken.None);

        await using var runtimeDataSource = NpgsqlDataSource.Create(
            new NpgsqlConnectionStringBuilder(connectionString)
            {
                Username = runtimeLogin,
                Password = "test-password-123",
            }.ConnectionString);

        var commitBody = new NativeAcsPolicyWriteBody
        {
            ExpectedRevision = baselineReceipt.Revision,
            Artifact = proposedArtifact,
            IdempotencyKey = "v6-http-commit-" + suffix,
            Reason = "Prepare HTTP guarded commit",
            CorrelationId = "v6-http-prep-corr-" + suffix,
            ProviderHostRequest = binding,
            PreparationId = prepReceipt.PreparationId,
        };

        using (var disabledHost = await StartNativeAcsPolicyEndpointHostAsync(
            runtimeDataSource, opaPath: null, headWritesEnabled: true, guardedPlatformCommitEnabled: false))
        using (var disabledClient = CreatePlatformPolicyWriter(disabledHost, subject, tenantId))
        {
            using var disabledResp = await disabledClient.PutAsJsonAsync("/api/policies/platform/", commitBody);
            Assert.Equal(System.Net.HttpStatusCode.ServiceUnavailable, disabledResp.StatusCode);
        }

        NativeAcsPolicyWriteReceipt? firstReceipt;
        using (var enabledHost = await StartNativeAcsPolicyEndpointHostAsync(
            runtimeDataSource,
            opaPath: null,
            headWritesEnabled: true,
            guardedPlatformCommitEnabled: true,
            configureServices: services => services.AddSingleton<IPlatformPolicyProofClient>(
                new StubPlatformPolicyProofClient((_, _) => Task.FromResult(
                    new PlatformPolicyProofTriggerClientResult(
                        enrolled.RegistryRevision, freezeId, targetId, holdId, freeze.SourceEpoch, false))))))
        using (var enabledClient = CreatePlatformPolicyWriter(enabledHost, subject, tenantId))
        {
            using var commitResp = await enabledClient.PutAsJsonAsync("/api/policies/platform/", commitBody);
            Assert.Equal(System.Net.HttpStatusCode.OK, commitResp.StatusCode);
            firstReceipt = await commitResp.Content.ReadFromJsonAsync<NativeAcsPolicyWriteReceipt>(
                new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)
                {
                    Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() },
                });
            Assert.NotNull(firstReceipt);
            Assert.False(firstReceipt!.Replayed);
            Assert.Equal(nextRevision, firstReceipt.Revision);
        }

        // Exact replay succeeds even when guarded commit flag is off.
        using (var replayHost = await StartNativeAcsPolicyEndpointHostAsync(
            runtimeDataSource, opaPath: null, headWritesEnabled: false, guardedPlatformCommitEnabled: false))
        using (var replayClient = CreatePlatformPolicyWriter(replayHost, subject, tenantId))
        {
            using var replayResp = await replayClient.PutAsJsonAsync("/api/policies/platform/", commitBody);
            Assert.Equal(System.Net.HttpStatusCode.OK, replayResp.StatusCode);
            var replayReceipt = await replayResp.Content.ReadFromJsonAsync<NativeAcsPolicyWriteReceipt>(
                new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)
                {
                    Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() },
                });
            Assert.NotNull(replayReceipt);
            Assert.True(replayReceipt!.Replayed);
            Assert.Equal(firstReceipt.Revision, replayReceipt.Revision);
            Assert.Equal(firstReceipt.AuditId, replayReceipt.AuditId);
            Assert.Equal(firstReceipt.OutboxId, replayReceipt.OutboxId);
        }
    }

    [Fact]
    public async Task PlatformPolicyInstallPreflightVerifiesApprovedPinDecisionAndModelHostSubset()
    {
        await using var db = CreateDbDbContextOrDefault();
        var options = CreateDbContextOptions();
        var connectionString = fixture.ConnectionString;

        await using var adminDataSource = NpgsqlDataSource.Create(connectionString);
        await using var envDataSource = await MigrateEnvironmentAndApplyCanonicalGrantsAsync(
            adminDataSource, connectionString);

        var suffix = Guid.NewGuid().ToString("N");
        var runtimeLogin = "v6_preflight_rt_" + suffix[..12];
        await using (var roleSetup = adminDataSource.CreateCommand(
            $"""
            CREATE ROLE "{runtimeLogin}" LOGIN PASSWORD 'test-password-123' NOSUPERUSER NOCREATEDB NOCREATEROLE NOINHERIT;
            GRANT "agentweaver-id-projects-config" TO "{runtimeLogin}";
            ALTER ROLE "{runtimeLogin}" SET ROLE "agentweaver-id-projects-config";
            DELETE FROM environment.platform_policy_active_claims;
            DELETE FROM environment.platform_policy_abort_handoffs;
            DELETE FROM environment.platform_policy_freezes;
            DELETE FROM environment.platform_policy_enrolled_targets;
            UPDATE environment.platform_policy_coordination SET registry_revision = 0;
            """))
        {
            await roleSetup.ExecuteNonQueryAsync();
        }

        var authorityStore = new ProjectsConfigPrivilegedAuthorityStore(options, TimeProvider.System);
        var tenantId = "v6-pf-tenant-" + suffix;
        var writerSubject = "v6-pf-writer-" + suffix;
        var readerSubject = "v6-pf-reader-" + suffix;
        var writer = await SeedCallerAsync(db, authorityStore, writerSubject, tenantId,
            ["api.read", "projects.admin"], ProjectAuthorityResourceType.Platform,
            ProjectAuthorizationOwner.PlatformResourceId, ProjectAuthorityRole.PlatformAdmin);
        await SeedCallerAsync(db, authorityStore, readerSubject, tenantId,
            ["api.read"], ProjectAuthorityResourceType.Platform,
            ProjectAuthorizationOwner.PlatformResourceId, ProjectAuthorityRole.PlatformAdmin);

        var runtimeConnectionString = new NpgsqlConnectionStringBuilder(connectionString)
        {
            Username = runtimeLogin,
            Password = "test-password-123",
        }.ConnectionString;
        await using var runtimeDataSource = NpgsqlDataSource.Create(runtimeConnectionString);

        var policyStore = new NativeAcsPolicyStore(
            new SimpleDbContextFactory(options), TimeProvider.System, DataProtectionProvider.Create("test"));
        var existingHead = await policyStore.ReadPlatformHeadAsync(CancellationToken.None);
        var extraHosts = Enumerable.Range(0, 260).Select(i => $"ceiling-{i}.openai.azure.com").ToArray();
        var baselineArtifact = ProviderApprovalFiniteNetworkArtifact("Allowlist", ["baseline.example.com", .. extraHosts]);
        var baselineReceipt = await policyStore.WriteAsync(
            writer,
            new NativeAcsPolicyWriteRequest(
                NativeAcsPolicyScopeType.Platform,
                ProjectAuthorizationOwner.PlatformResourceId,
                existingHead?.PolicyId ?? "canonical",
                existingHead?.Revision,
                baselineArtifact,
                "v6-pf-base-" + suffix,
                "Seed baseline",
                "v6-pf-base-corr-" + suffix),
            CancellationToken.None);

        // Saved head without a guarded commit decision must fail closed.
        using (var unapprovedHost = await StartNativeAcsPolicyEndpointHostAsync(runtimeDataSource, opaPath: null))
        using (var readerClient = CreatePlatformPolicyReader(unapprovedHost, readerSubject, tenantId))
        {
            using var unapprovedResp = await readerClient.PostAsJsonAsync(
                "/api/policies/platform/preflight",
                new NativeAcsPlatformPolicyInstallPreflightRequest
                {
                    PolicyId = baselineReceipt.PolicyId,
                    Revision = baselineReceipt.Revision,
                    ContentSha256 = baselineReceipt.ContentSha256,
                    SourceEpoch = 0,
                    ModelHosts = ["baseline.example.com"],
                });
            Assert.Equal(System.Net.HttpStatusCode.Conflict, unapprovedResp.StatusCode);
        }

        // Perform a guarded commit with an approved decision bound to SourceEpoch.
        var hostRequest = await SeedDeliveredProviderHostRequestAsync(db, authorityStore, suffix);
        var binding = new NativeAcsPolicyProviderHostRequestBinding
        {
            RequestId = hostRequest.RequestId,
            ProviderId = hostRequest.ProviderId,
            ProviderRevision = hostRequest.ProviderRevision,
            Host = hostRequest.Host,
            Port = hostRequest.Port,
        };
        var proposedArtifact = ProviderApprovalFiniteNetworkArtifact(
            "Allowlist", ["baseline.example.com", hostRequest.Host, .. extraHosts]);
        var nextRevision = baselineReceipt.Revision + 1;
        var prepReceipt = await policyStore.PrepareAsync(
            writer,
            new NativeAcsPolicyWriteRequest(
                NativeAcsPolicyScopeType.Platform,
                ProjectAuthorizationOwner.PlatformResourceId,
                baselineReceipt.PolicyId,
                baselineReceipt.Revision,
                proposedArtifact,
                "v6-pf-prep-" + suffix,
                "Prepare preflight commit",
                "v6-pf-prep-corr-" + suffix,
                binding),
            CancellationToken.None);

        var proofStore = new Env.PlatformPolicyProofStore(envDataSource, TimeProvider.System);
        var targetId = "v6-pf-target-" + suffix;
        var physicalTarget = "v6-pf-cluster-" + suffix;
        var nsUid = "v6-pf-ns-" + suffix;
        using var guardKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var attestation = new Env.PlatformPolicyClusterAttestation(
            $"aks-{physicalTarget}", physicalTarget, "agentweaver", nsUid, V6Hash("guard"), 1, V6Hash("profile"),
            Convert.ToBase64String(guardKey.SignData(
                Encoding.UTF8.GetBytes($"aks-{physicalTarget}\n{physicalTarget}\nagentweaver\n{nsUid}\n{V6Hash("guard")}\n1\n{V6Hash("profile")}"),
                HashAlgorithmName.SHA256)));
        var enrolled = await proofStore.EnrollTargetAsync(new Env.PlatformPolicyTargetEnrollmentRequest(
            targetId, physicalTarget, "agentweaver", nsUid, $"aks-{physicalTarget}", 0, 1,
            V6Hash("guard"), V6Hash("profile"), attestation, guardKey.ExportSubjectPublicKeyInfoPem(),
            "platform-maintainer", "test-maintainer"), CancellationToken.None);

        var freezeId = Guid.NewGuid();
        var freeze = await proofStore.FreezeEnrolledTargetAsync(new Env.PlatformPolicyEnrolledFreezeRequest(
            freezeId, prepReceipt.PreparationId, enrolled.RegistryRevision, baselineReceipt.PolicyId,
            nextRevision, proposedArtifact.ContentSha256, "uid-1", "10", 1, 0, "res-" + suffix,
            PlatformEgressPolicy.Create(1, PlatformEgressMode.Allowlist,
                [new PlatformEgressDestination("api.openai.com", 443)], proposedArtifact.ContentSha256),
            attestation), CancellationToken.None);
        var claim = Assert.Single(freeze.Claims);
        var holdId = Guid.NewGuid();
        await proofStore.AcquireHoldAsync(new Env.PlatformPolicyProofHoldRequest(
            holdId, targetId, physicalTarget, "agentweaver", nsUid, 1, V6Hash("guard"), V6Hash("profile"),
            enrolled.RegistryRevision, prepReceipt.PreparationId.ToString("D"), claim.Reservation.ReservationId),
            CancellationToken.None);
        await proofStore.PinReservedPayloadAsync(
            freezeId, targetId, holdId, V6Hash("pre"), V6Hash("req"), V6Hash("old"), CancellationToken.None);
        var validSnapshotJson = $$"""
            {
              "schemaVersion": 1,
              "SnapshotId": "{{V6Hash("snap")}}",
              "NamespaceUid": "{{nsUid}}",
              "listResourceVersions": { "networkPolicies": "1", "ciliumNetworkPolicies": "1", "ciliumClusterwideNetworkPolicies": "1" },
              "policies": [{ "apiVersion": "cilium.io/v2", "kind": "CiliumNetworkPolicy", "namespace": "agentweaver", "name": "agenthost-platform-egress", "uid": "uid-1", "resourceVersion": "11", "canonicalContent": "{}" }]
            }
            """;
        await proofStore.PersistReceiptAsync(new Env.PlatformPolicyProofReceiptRequest(
            Guid.NewGuid(), holdId, targetId, claim.Reservation.ReservationId,
            freeze.SourceEpoch, nextRevision, baselineReceipt.PolicyId, proposedArtifact.ContentSha256,
            claim.Reservation.Policy.IntentHash, Env.PlatformEgressAcsCompiler.CompilerVersion,
            Env.SystemOnlyPolicySetEvaluation.Version, Env.SystemOnlyPolicyCeiling.Version,
            V6Hash("profile"), V6Hash("guard"), V6Hash("snap"), V6Hash("spec"),
            "11", "uid-1", claim.Reservation.Generation, validSnapshotJson,
            DateTimeOffset.UtcNow), CancellationToken.None);

        var committed = await policyStore.WriteGuardedPlatformAsync(
            writer,
            new NativeAcsPolicyWriteRequest(
                NativeAcsPolicyScopeType.Platform,
                ProjectAuthorizationOwner.PlatformResourceId,
                baselineReceipt.PolicyId,
                baselineReceipt.Revision,
                proposedArtifact,
                "v6-pf-commit-" + suffix,
                "Prepare preflight commit",
                "v6-pf-prep-corr-" + suffix,
                binding,
                prepReceipt.PreparationId),
            prepReceipt.PreparationId,
            enrolled.RegistryRevision,
            CancellationToken.None);

        using var host = await StartNativeAcsPolicyEndpointHostAsync(runtimeDataSource, opaPath: null);
        using var client = CreatePlatformPolicyReader(host, readerSubject, tenantId);

        // Exact pin, source epoch, and model host subset succeed for PlatformAdmin reader (no projects.admin needed).
        using (var okResp = await client.PostAsJsonAsync(
            "/api/policies/platform/preflight",
            new NativeAcsPlatformPolicyInstallPreflightRequest
            {
                PolicyId = committed.PolicyId,
                Revision = committed.Revision,
                ContentSha256 = committed.ContentSha256,
                SourceEpoch = freeze!.SourceEpoch,
                ModelHosts = [hostRequest.Host],
            }))
        {
            Assert.Equal(System.Net.HttpStatusCode.OK, okResp.StatusCode);
            var payload = await okResp.Content.ReadFromJsonAsync<NativeAcsPlatformPolicyInstallPreflightResponse>();
            Assert.NotNull(payload);
            Assert.Equal(committed.PolicyId, payload!.PolicyId);
            Assert.Equal(committed.Revision, payload.Revision);
            Assert.Equal(committed.ContentSha256, payload.ContentSha256);
            Assert.Equal(freeze.SourceEpoch, payload.SourceEpoch);
            Assert.Equal("Allowlist", payload.PolicyMode);
            Assert.Equal<string>([hostRequest.Host], payload.VerifiedModelHosts);
        }

        // Wrong source epoch fails closed.
        using (var wrongEpochResp = await client.PostAsJsonAsync(
            "/api/policies/platform/preflight",
            new NativeAcsPlatformPolicyInstallPreflightRequest
            {
                PolicyId = committed.PolicyId,
                Revision = committed.Revision,
                ContentSha256 = committed.ContentSha256,
                SourceEpoch = freeze.SourceEpoch + 99,
                ModelHosts = [hostRequest.Host],
            }))
        {
            Assert.Equal(System.Net.HttpStatusCode.Conflict, wrongEpochResp.StatusCode);
        }

        // Model host outside the pure approved policy candidate fails closed.
        using (var deniedHostResp = await client.PostAsJsonAsync(
            "/api/policies/platform/preflight",
            new NativeAcsPlatformPolicyInstallPreflightRequest
            {
                PolicyId = committed.PolicyId,
                Revision = committed.Revision,
                ContentSha256 = committed.ContentSha256,
                SourceEpoch = freeze.SourceEpoch,
                ModelHosts = ["unapproved.openai.azure.com"],
            }))
        {
            Assert.Equal(System.Net.HttpStatusCode.Conflict, deniedHostResp.StatusCode);
        }

        // Non-PlatformAdmin caller is denied.
        using var unauthClient = CreatePlatformPolicyReader(host, "not-an-admin-" + suffix, tenantId);
        using var forbiddenResp = await unauthClient.PostAsJsonAsync(
            "/api/policies/platform/preflight",
            new NativeAcsPlatformPolicyInstallPreflightRequest
            {
                PolicyId = committed.PolicyId,
                Revision = committed.Revision,
                ContentSha256 = committed.ContentSha256,
                SourceEpoch = freeze.SourceEpoch,
                ModelHosts = [hostRequest.Host],
            });
        Assert.Equal(System.Net.HttpStatusCode.Forbidden, forbiddenResp.StatusCode);

        // Disconnected governance decision record (individually hash-valid, but broken from stream head/linkage) fails closed.
        var disconnectedPrevHash = new string('a', 64);
        var disconnectedDecisionId = Guid.NewGuid();
        var disconnectedTime = DateTimeOffset.UtcNow;
        var disconnectedRecord = new ProjectGovernanceDecisionV1(
            SchemaVersion: 1,
            DecisionId: disconnectedDecisionId,
            ScopeType: nameof(NativeAcsPolicyScopeType.Platform),
            ScopeId: ProjectAuthorizationOwner.PlatformResourceId,
            ResourceType: "platform_policy",
            ResourceId: committed.PolicyId,
            Sequence: 999,
            PreviousHash: disconnectedPrevHash,
            RecordedAt: disconnectedTime,
            Decision: ProjectGovernanceDecisionCanonicalJson.NormalizeAndValidate(
                new ProjectGovernanceDecisionInput(
                    "platform.policy.commit.v1",
                    ProjectGovernanceOutcome.Approve,
                    ProjectGovernanceApprovalState.Approved,
                    committed.Revision,
                    committed.ContentSha256,
                    null,
                    null,
                    null,
                    null,
                    null,
                    null,
                    null,
                    null,
                    null,
                    writer.Issuer,
                    writer.ActorId,
                    [new ProjectGovernanceRoleRevision(writer.Grants.Single().AssignmentId, writer.Grants.Single().Revision)],
                    prepReceipt.PreparationId.ToString("N"),
                    freeze.SourceEpoch,
                    null,
                    null,
                    "disconnected-corr-" + suffix,
                    disconnectedTime)));
        var disconnectedBytes = ProjectGovernanceDecisionCanonicalJson.Serialize(disconnectedRecord);
        var disconnectedHash = ProjectGovernanceDecisionCanonicalJson.ChainHash(disconnectedPrevHash, disconnectedBytes);
        try
        {
            await using (var insertDisconnected = adminDataSource.CreateCommand(
                """
                INSERT INTO projects_config.project_governance_decisions
                    (scope_type, scope_id, resource_type, resource_id, sequence, decision_id,
                     idempotency_key, request_digest, previous_hash, record_hash, canonical_record, recorded_at)
                VALUES
                    ('Platform', 'default', 'platform_policy', @resource_id, 999, @decision_id,
                     @idempotency_key, @request_digest, @previous_hash, @record_hash, @canonical_record, @recorded_at)
                """))
            {
                insertDisconnected.Parameters.AddWithValue("resource_id", committed.PolicyId);
                insertDisconnected.Parameters.AddWithValue("decision_id", disconnectedDecisionId);
                insertDisconnected.Parameters.AddWithValue("idempotency_key", "disconnected-" + suffix);
                insertDisconnected.Parameters.AddWithValue("request_digest", new string('b', 64));
                insertDisconnected.Parameters.AddWithValue("previous_hash", disconnectedPrevHash);
                insertDisconnected.Parameters.AddWithValue("record_hash", disconnectedHash);
                insertDisconnected.Parameters.AddWithValue("canonical_record", NpgsqlTypes.NpgsqlDbType.Bytea, disconnectedBytes);
                insertDisconnected.Parameters.AddWithValue("recorded_at", disconnectedTime);
                await insertDisconnected.ExecuteNonQueryAsync();
            }

            using var disconnectedResp = await client.PostAsJsonAsync(
                "/api/policies/platform/preflight",
                new NativeAcsPlatformPolicyInstallPreflightRequest
                {
                    PolicyId = committed.PolicyId,
                    Revision = committed.Revision,
                    ContentSha256 = committed.ContentSha256,
                    SourceEpoch = freeze.SourceEpoch,
                    ModelHosts = [hostRequest.Host],
                });
            Assert.Equal(System.Net.HttpStatusCode.InternalServerError, disconnectedResp.StatusCode);
        }
        finally
        {
            await using var cleanup = adminDataSource.CreateCommand(
                """
                ALTER TABLE projects_config.project_governance_decisions DISABLE TRIGGER project_governance_decisions_immutable;
                DELETE FROM projects_config.project_governance_decisions WHERE decision_id = @decision_id;
                ALTER TABLE projects_config.project_governance_decisions ENABLE TRIGGER project_governance_decisions_immutable;
                """);
            cleanup.Parameters.AddWithValue("decision_id", disconnectedDecisionId);
            await cleanup.ExecuteNonQueryAsync();
        }
    }

    private ProjectsConfigDbContext CreateDbDbContextOrDefault() => CreateDbContext();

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
