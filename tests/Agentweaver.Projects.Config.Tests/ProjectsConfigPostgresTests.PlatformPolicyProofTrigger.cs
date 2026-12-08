extern alias EnvironmentService;

using System.Collections.Immutable;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Agentweaver.Abstractions;
using Agentweaver.Policy.Acs;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;
using Env = EnvironmentService::Agentweaver.Environment;

namespace Agentweaver.Projects.Config.Tests;

public sealed partial class ProjectsConfigPostgresTests
{
    [Fact]
    public async Task GuardedPlatformPutTriggersEnvironmentProofCommitsAtomicallyAndReconciles()
    {
        var isolated = new ProjectsConfigPostgresFixture { SkipDefaultPlatformPolicySeed = true };
        await isolated.InitializeAsync();
        try
        {
            var test = new ProjectsConfigPostgresTests(isolated);
            await using var db = test.CreateDbContext();
            var authorityStore = new ProjectsConfigPrivilegedAuthorityStore(test.CreateDbContextOptions(), TimeProvider.System);
            var suffix = Guid.NewGuid().ToString("N");
            var subject = "acs-proof-trigger-" + suffix;
            var tenantId = "acs-proof-trigger-tenant-" + suffix;
            var caller = await SeedCallerAsync(
                db, authorityStore, subject, tenantId,
                ["api.read", "api.write", "projects.admin"], ProjectAuthorityResourceType.Platform,
                ProjectAuthorizationOwner.PlatformResourceId, ProjectAuthorityRole.PlatformAdmin);

            var policyStore = test.CreateNativeAcsStore();
            var baselineArtifact = CreateValidNativeAcsArtifact("baseline-" + suffix);
            await policyStore.WriteAsync(
                caller,
                new NativeAcsPolicyWriteRequest(
                    NativeAcsPolicyScopeType.Platform,
                    ProjectAuthorizationOwner.PlatformResourceId,
                    "canonical",
                    ExpectedRevision: null,
                    baselineArtifact,
                    "baseline-" + suffix,
                    "Seed baseline",
                    "corr-base-" + suffix),
                CancellationToken.None);
            var head = await policyStore.ReadPlatformHeadAsync(CancellationToken.None);
            Assert.NotNull(head);

            var proposedArtifact = CreateValidNativeAcsArtifact("proposed-" + suffix);
            var prepReceipt = await policyStore.PrepareAsync(
                caller,
                new NativeAcsPolicyWriteRequest(
                    NativeAcsPolicyScopeType.Platform,
                    ProjectAuthorizationOwner.PlatformResourceId,
                    head!.PolicyId,
                    head.Revision,
                    proposedArtifact,
                    "prep-" + suffix,
                    "Prepare guarded commit",
                    "corr-prep-" + suffix),
                CancellationToken.None);

            var commitBody = new NativeAcsPolicyWriteBody
            {
                ExpectedRevision = head.Revision,
                Artifact = proposedArtifact,
                IdempotencyKey = "commit-" + suffix,
                Reason = "Prepare guarded commit",
                CorrelationId = "corr-prep-" + suffix,
                PreparationId = prepReceipt.PreparationId,
            };

            // 1. Missing proof client fails 503 for new commit without advancing the head.
            using (var noClientHost = await StartNativeAcsPolicyEndpointHostAsync(
                isolated.DataSource,
                opaPath: null,
                headWritesEnabled: true,
                guardedPlatformCommitEnabled: true))
            using (var noClientHttp = CreatePlatformPolicyWriter(noClientHost, subject, tenantId))
            {
                using var noClientResp = await noClientHttp.PutAsJsonAsync("/api/policies/platform/", commitBody);
                Assert.Equal(HttpStatusCode.ServiceUnavailable, noClientResp.StatusCode);
                Assert.Equal(head.Revision, (await policyStore.ReadPlatformHeadAsync(CancellationToken.None))!.Revision);
            }

            // 2. Mismatched preparation binding (reason, actor) rejects BEFORE calling ProvePreparationAsync.
            var proveCallCount = 0;
            var countingClient = new StubPlatformPolicyProofClient((_, _) =>
            {
                proveCallCount++;
                return Task.FromResult(new PlatformPolicyProofTriggerClientResult(0, Guid.Empty, "t", Guid.Empty, 0, false));
            });
            using (var preflightHost = await StartNativeAcsPolicyEndpointHostAsync(
                isolated.DataSource,
                opaPath: null,
                headWritesEnabled: true,
                guardedPlatformCommitEnabled: true,
                configureServices: services => services.AddSingleton<IPlatformPolicyProofClient>(countingClient)))
            {
                using var wrongReasonHttp = CreatePlatformPolicyWriter(preflightHost, subject, tenantId);
                using var wrongReasonResp = await wrongReasonHttp.PutAsJsonAsync(
                    "/api/policies/platform/",
                    commitBody with { Reason = "Tampered reason" });
                Assert.Equal(HttpStatusCode.Conflict, wrongReasonResp.StatusCode);
                Assert.Equal(0, proveCallCount);

                // Non-positive registryRevision from proof fails 503 without committing.
                using var zeroRevResp = await wrongReasonHttp.PutAsJsonAsync("/api/policies/platform/", commitBody);
                Assert.Equal(HttpStatusCode.ServiceUnavailable, zeroRevResp.StatusCode);
                Assert.Equal(1, proveCallCount);
                Assert.Equal(head.Revision, (await policyStore.ReadPlatformHeadAsync(CancellationToken.None))!.Revision);
            }

            // 3. When proof trigger fails closed, PUT returns 503 and does not advance the head.
            var failingClient = new StubPlatformPolicyProofClient(
                proveAsync: (_, _) => throw new ProjectConfigException(
                    "policy_fence_unavailable", "No enrolled Platform Policy target is registered.", 503));
            using (var failHost = await StartNativeAcsPolicyEndpointHostAsync(
                isolated.DataSource,
                opaPath: null,
                headWritesEnabled: true,
                guardedPlatformCommitEnabled: true,
                configureServices: services => services.AddSingleton<IPlatformPolicyProofClient>(failingClient)))
            using (var failHttp = CreatePlatformPolicyWriter(failHost, subject, tenantId))
            {
                using var failResp = await failHttp.PutAsJsonAsync("/api/policies/platform/", commitBody);
                Assert.Equal(HttpStatusCode.ServiceUnavailable, failResp.StatusCode);
                Assert.Equal(head.Revision, (await policyStore.ReadPlatformHeadAsync(CancellationToken.None))!.Revision);
            }

            // 2. Seed a real Environment proof receipt in the shared DB so owner commit verifies it atomically.
            var targetId = "trigger-target-" + suffix;
            var physical = "trigger-cluster-" + suffix;
            var nsUid = "trigger-ns-" + suffix;
            var guardDigest = V6Hash("guard-" + suffix);
            var profileDigest = V6Hash("profile-" + suffix);
            using var guardKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var clusterId = "aks-" + physical;
            var attestationPayload = Encoding.UTF8.GetBytes(
                $"{clusterId}\n{physical}\nagentweaver\n{nsUid}\n{guardDigest}\n1\n{profileDigest}");
            var attestation = new Env.PlatformPolicyClusterAttestation(
                clusterId, physical, "agentweaver", nsUid, guardDigest, 1, profileDigest,
                Convert.ToBase64String(guardKey.SignData(attestationPayload, HashAlgorithmName.SHA256)));

            await using var envDataSource = await MigrateEnvironmentAndApplyCanonicalGrantsAsync(
                isolated.DataSource, isolated.ConnectionString);
            var proofStore = new Env.PlatformPolicyProofStore(isolated.DataSource, TimeProvider.System);
            long currentCoordRev;
            await using (var revCmd = isolated.DataSource.CreateCommand(
                "SELECT registry_revision FROM environment.platform_policy_coordination WHERE singleton_id = true"))
            {
                currentCoordRev = Convert.ToInt64(await revCmd.ExecuteScalarAsync());
            }
            var enrolled = await proofStore.EnrollTargetAsync(new Env.PlatformPolicyTargetEnrollmentRequest(
                targetId, physical, "agentweaver", nsUid, clusterId, currentCoordRev, 1,
                guardDigest, profileDigest, attestation, guardKey.ExportSubjectPublicKeyInfoPem(),
                "workload-identity:t/c;pg:env-mig", "maint-operator"), CancellationToken.None);

            var freezeId = Guid.NewGuid();
            var nextRevision = head.Revision + 1;
            var freeze = await proofStore.FreezeEnrolledTargetAsync(new Env.PlatformPolicyEnrolledFreezeRequest(
                freezeId, prepReceipt.PreparationId, enrolled.RegistryRevision, head.PolicyId, nextRevision,
                proposedArtifact.ContentSha256, "uid-trigger-1", "10", 1, 0, "res-trigger-" + suffix,
                PlatformEgressPolicy.Create(2, PlatformEgressMode.Allowlist,
                    [new PlatformEgressDestination("api.openai.com", 443)], proposedArtifact.ContentSha256),
                attestation), CancellationToken.None);

            var claim = freeze.Claims.Single();
            var holdId = Guid.NewGuid();
            await proofStore.AcquireHoldAsync(new Env.PlatformPolicyProofHoldRequest(
                holdId, targetId, physical, "agentweaver", nsUid, 1, guardDigest, profileDigest,
                enrolled.RegistryRevision, prepReceipt.PreparationId.ToString("D"), claim.Reservation.ReservationId),
                CancellationToken.None);
            await proofStore.PinReservedPayloadAsync(
                freezeId, targetId, holdId, V6Hash("pre"), V6Hash("req"), V6Hash("old"), CancellationToken.None);
            var validSnapshot = $$"""
                {
                  "schemaVersion": 1,
                  "SnapshotId": "{{V6Hash("snap")}}",
                  "NamespaceUid": "{{nsUid}}",
                  "listResourceVersions": { "networkPolicies": "1", "ciliumNetworkPolicies": "1", "ciliumClusterwideNetworkPolicies": "1" },
                  "policies": [{ "apiVersion": "cilium.io/v2", "kind": "CiliumNetworkPolicy", "namespace": "agentweaver", "name": "agenthost-platform-egress", "uid": "uid-trigger-1", "resourceVersion": "11", "canonicalContent": "{}" }]
                }
                """;
            var receipt = await proofStore.PersistReceiptAsync(new Env.PlatformPolicyProofReceiptRequest(
                holdId, holdId, targetId, claim.Reservation.ReservationId, freeze.SourceEpoch, nextRevision,
                head.PolicyId, proposedArtifact.ContentSha256, claim.Reservation.Policy.IntentHash,
                Env.PlatformEgressAcsCompiler.CompilerVersion, Env.SystemOnlyPolicySetEvaluation.Version,
                Env.SystemOnlyPolicyCeiling.Version, profileDigest, guardDigest, V6Hash("snap"), V6Hash("spec"),
                "11", "uid-trigger-1", claim.Reservation.Generation, validSnapshot, DateTimeOffset.UtcNow),
                CancellationToken.None);

            var reconcileCalls = 0;
            var succeedingClient = new StubPlatformPolicyProofClient(
                proveAsync: (req, _) => Task.FromResult(new PlatformPolicyProofTriggerClientResult(
                    enrolled.RegistryRevision, freezeId, targetId, receipt.ReceiptId, freeze.SourceEpoch, false)),
                reconcileAsync: (req, _) =>
                {
                    reconcileCalls++;
                    Assert.Equal(nextRevision, req.Revision);
                    Assert.Equal(proposedArtifact.ContentSha256, req.ContentSha256);
                    return Task.FromResult(new PlatformPolicyReconcileTriggerClientResult(
                        "Applied", null, 2, claim.Reservation.Policy.IntentHash, proposedArtifact.ContentSha256, false));
                });

            using var okHost = await StartNativeAcsPolicyEndpointHostAsync(
                isolated.DataSource,
                opaPath: null,
                headWritesEnabled: true,
                guardedPlatformCommitEnabled: true,
                configureServices: services => services.AddSingleton<IPlatformPolicyProofClient>(succeedingClient));
            using var okHttp = CreatePlatformPolicyWriter(okHost, subject, tenantId);

            using var okResp = await okHttp.PutAsJsonAsync("/api/policies/platform/", commitBody);
            var okBody = await okResp.Content.ReadAsStringAsync();
            Assert.True(okResp.StatusCode == HttpStatusCode.OK, okBody);
            Assert.Equal(1, reconcileCalls);

            var committedHead = await policyStore.ReadPlatformHeadAsync(CancellationToken.None);
            Assert.Equal(nextRevision, committedHead!.Revision);
            Assert.Equal(proposedArtifact.ContentSha256, committedHead.ContentSha256);

            // Exact replay re-drives reconcile for the current committed revision without advancing head again.
            using var replayResp = await okHttp.PutAsJsonAsync("/api/policies/platform/", commitBody);
            Assert.Equal(HttpStatusCode.OK, replayResp.StatusCode);
            Assert.Equal(2, reconcileCalls);
            Assert.Equal(nextRevision, (await policyStore.ReadPlatformHeadAsync(CancellationToken.None))!.Revision);
        }
        finally
        {
            await isolated.DisposeAsync();
        }
    }

    [Fact]
    public async Task GuardedPlatformReplayRedrivesFailedReconcileForCurrentHeadAndSkipsStaleHead()
    {
        var isolated = new ProjectsConfigPostgresFixture { SkipDefaultPlatformPolicySeed = true };
        await isolated.InitializeAsync();
        try
        {
            var test = new ProjectsConfigPostgresTests(isolated);
            await using var db = test.CreateDbContext();
            var authorityStore = new ProjectsConfigPrivilegedAuthorityStore(test.CreateDbContextOptions(), TimeProvider.System);
            var suffix = Guid.NewGuid().ToString("N");
            var subject = "acs-replay-rec-" + suffix;
            var tenantId = "acs-replay-rec-tenant-" + suffix;
            var caller = await SeedCallerAsync(
                db, authorityStore, subject, tenantId,
                ["api.read", "api.write", "projects.admin"], ProjectAuthorityResourceType.Platform,
                ProjectAuthorizationOwner.PlatformResourceId, ProjectAuthorityRole.PlatformAdmin);

            var policyStore = test.CreateNativeAcsStore();
            var baselineArtifact = CreateValidNativeAcsArtifact("baseline-" + suffix);
            await policyStore.WriteAsync(
                caller,
                new NativeAcsPolicyWriteRequest(
                    NativeAcsPolicyScopeType.Platform,
                    ProjectAuthorizationOwner.PlatformResourceId,
                    "canonical",
                    ExpectedRevision: null,
                    baselineArtifact,
                    "baseline-" + suffix,
                    "Seed baseline",
                    "corr-base-" + suffix),
                CancellationToken.None);
            var head = await policyStore.ReadPlatformHeadAsync(CancellationToken.None);
            Assert.NotNull(head);

            var proposedArtifact = CreateValidNativeAcsArtifact("proposed-" + suffix);
            var prepReceipt = await policyStore.PrepareAsync(
                caller,
                new NativeAcsPolicyWriteRequest(
                    NativeAcsPolicyScopeType.Platform,
                    ProjectAuthorizationOwner.PlatformResourceId,
                    head!.PolicyId,
                    head.Revision,
                    proposedArtifact,
                    "prep-" + suffix,
                    "Prepare guarded commit",
                    "corr-prep-" + suffix),
                CancellationToken.None);

            await using var envDataSource = await MigrateEnvironmentAndApplyCanonicalGrantsAsync(
                isolated.DataSource, isolated.ConnectionString);
            var proofStore = new Env.PlatformPolicyProofStore(isolated.DataSource, TimeProvider.System);
            var targetId = "replay-target-" + suffix;
            var physical = "replay-cluster-" + suffix;
            var nsUid = "replay-ns-" + suffix;
            var guardDigest = V6Hash("guard-" + suffix);
            var profileDigest = V6Hash("profile-" + suffix);
            using var guardKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var clusterId = "aks-" + physical;
            var attestationPayload = Encoding.UTF8.GetBytes(
                $"{clusterId}\n{physical}\nagentweaver\n{nsUid}\n{guardDigest}\n1\n{profileDigest}");
            var attestation = new Env.PlatformPolicyClusterAttestation(
                clusterId, physical, "agentweaver", nsUid, guardDigest, 1, profileDigest,
                Convert.ToBase64String(guardKey.SignData(attestationPayload, HashAlgorithmName.SHA256)));

            long currentCoordRev;
            await using (var revCmd = isolated.DataSource.CreateCommand(
                "SELECT registry_revision FROM environment.platform_policy_coordination WHERE singleton_id = true"))
            {
                currentCoordRev = Convert.ToInt64(await revCmd.ExecuteScalarAsync());
            }
            var enrolled = await proofStore.EnrollTargetAsync(new Env.PlatformPolicyTargetEnrollmentRequest(
                targetId, physical, "agentweaver", nsUid, clusterId, currentCoordRev, 1,
                guardDigest, profileDigest, attestation, guardKey.ExportSubjectPublicKeyInfoPem(),
                "workload-identity:t/c;pg:env-mig", "maint-operator"), CancellationToken.None);

            var freezeId = Guid.NewGuid();
            var nextRevision = head.Revision + 1;
            var freeze = await proofStore.FreezeEnrolledTargetAsync(new Env.PlatformPolicyEnrolledFreezeRequest(
                freezeId, prepReceipt.PreparationId, enrolled.RegistryRevision, head.PolicyId, nextRevision,
                proposedArtifact.ContentSha256, "uid-replay-1", "10", 1, 0, "res-replay-" + suffix,
                PlatformEgressPolicy.Create(2, PlatformEgressMode.Allowlist,
                    [new PlatformEgressDestination("api.openai.com", 443)], proposedArtifact.ContentSha256),
                attestation), CancellationToken.None);
            var claim = freeze.Claims.Single();
            var holdId = Guid.NewGuid();
            await proofStore.AcquireHoldAsync(new Env.PlatformPolicyProofHoldRequest(
                holdId, targetId, physical, "agentweaver", nsUid, 1, guardDigest, profileDigest,
                enrolled.RegistryRevision, prepReceipt.PreparationId.ToString("D"), claim.Reservation.ReservationId),
                CancellationToken.None);
            await proofStore.PinReservedPayloadAsync(
                freezeId, targetId, holdId, V6Hash("pre"), V6Hash("req"), V6Hash("old"), CancellationToken.None);
            var validSnapshot = $$"""
                {
                  "schemaVersion": 1,
                  "SnapshotId": "{{V6Hash("snap")}}",
                  "NamespaceUid": "{{nsUid}}",
                  "listResourceVersions": { "networkPolicies": "1", "ciliumNetworkPolicies": "1", "ciliumClusterwideNetworkPolicies": "1" },
                  "policies": [{ "apiVersion": "cilium.io/v2", "kind": "CiliumNetworkPolicy", "namespace": "agentweaver", "name": "agenthost-platform-egress", "uid": "uid-replay-1", "resourceVersion": "11", "canonicalContent": "{}" }]
                }
                """;
            var receipt = await proofStore.PersistReceiptAsync(new Env.PlatformPolicyProofReceiptRequest(
                holdId, holdId, targetId, claim.Reservation.ReservationId, freeze.SourceEpoch, nextRevision,
                head.PolicyId, proposedArtifact.ContentSha256, claim.Reservation.Policy.IntentHash,
                Env.PlatformEgressAcsCompiler.CompilerVersion, Env.SystemOnlyPolicySetEvaluation.Version,
                Env.SystemOnlyPolicyCeiling.Version, profileDigest, guardDigest, V6Hash("snap"), V6Hash("spec"),
                "11", "uid-replay-1", claim.Reservation.Generation, validSnapshot, DateTimeOffset.UtcNow),
                CancellationToken.None);

            var proveCalls = 0;
            var reconcileAttempts = 0;
            var reconciledRevisions = new List<long>();
            var client = new StubPlatformPolicyProofClient(
                proveAsync: (_, _) =>
                {
                    proveCalls++;
                    return Task.FromResult(new PlatformPolicyProofTriggerClientResult(
                        enrolled.RegistryRevision, freezeId, targetId, receipt.ReceiptId, freeze.SourceEpoch, false));
                },
                reconcileAsync: (req, _) =>
                {
                    reconcileAttempts++;
                    if (reconcileAttempts == 1)
                        throw new HttpRequestException("Simulated Environment outage after commit.");
                    reconciledRevisions.Add(req.Revision);
                    return Task.FromResult(new PlatformPolicyReconcileTriggerClientResult(
                        "Applied", null, 2, claim.Reservation.Policy.IntentHash, proposedArtifact.ContentSha256, false));
                });

            using var host = await StartNativeAcsPolicyEndpointHostAsync(
                isolated.DataSource,
                opaPath: null,
                headWritesEnabled: true,
                guardedPlatformCommitEnabled: true,
                configureServices: services => services.AddSingleton<IPlatformPolicyProofClient>(client));
            using var http = CreatePlatformPolicyWriter(host, subject, tenantId);

            var commitBody = new NativeAcsPolicyWriteBody
            {
                ExpectedRevision = head.Revision,
                Artifact = proposedArtifact,
                IdempotencyKey = "commit-replay-" + suffix,
                Reason = "Prepare guarded commit",
                CorrelationId = "corr-prep-" + suffix,
                PreparationId = prepReceipt.PreparationId,
            };

            // 1. First call commits revision 2, but reconcile throws.
            using var firstResp = await http.PutAsJsonAsync("/api/policies/platform/", commitBody);
            Assert.Equal(HttpStatusCode.OK, firstResp.StatusCode);
            Assert.Equal(1, proveCalls);
            Assert.Equal(1, reconcileAttempts);
            Assert.Empty(reconciledRevisions);
            Assert.Equal(nextRevision, (await policyStore.ReadPlatformHeadAsync(CancellationToken.None))!.Revision);

            // 2. Exact replay re-drives reconcile for revision 2 without re-proving or creating revision 3.
            using var retryResp = await http.PutAsJsonAsync("/api/policies/platform/", commitBody);
            Assert.Equal(HttpStatusCode.OK, retryResp.StatusCode);
            Assert.Equal(1, proveCalls);
            Assert.Equal(2, reconcileAttempts);
            Assert.Equal([nextRevision], reconciledRevisions);
            Assert.Equal(nextRevision, (await policyStore.ReadPlatformHeadAsync(CancellationToken.None))!.Revision);

            // 3. Advance the Platform head to revision 3; stale replay of revision 2 must not reapply.
            var newerArtifact = CreateValidNativeAcsArtifact("newer-" + suffix);
            await policyStore.WriteAsync(
                caller,
                new NativeAcsPolicyWriteRequest(
                    NativeAcsPolicyScopeType.Platform,
                    ProjectAuthorizationOwner.PlatformResourceId,
                    head.PolicyId,
                    nextRevision,
                    newerArtifact,
                    "advance-" + suffix,
                    "Advance head",
                    "corr-adv-" + suffix),
                CancellationToken.None);
            Assert.Equal(nextRevision + 1, (await policyStore.ReadPlatformHeadAsync(CancellationToken.None))!.Revision);

            using var staleReplayResp = await http.PutAsJsonAsync("/api/policies/platform/", commitBody);
            Assert.Equal(HttpStatusCode.OK, staleReplayResp.StatusCode);
            Assert.Equal(2, reconcileAttempts);
            Assert.Equal([nextRevision], reconciledRevisions);

            // 4. Even if proof client construction throws on replay, existing receipt still returns 200 OK.
            using var brokenClientHost = await StartNativeAcsPolicyEndpointHostAsync(
                isolated.DataSource,
                opaPath: null,
                headWritesEnabled: false,
                guardedPlatformCommitEnabled: false,
                configureServices: services => services.AddScoped<IPlatformPolicyProofClient>(_ =>
                    throw new InvalidOperationException("Simulated TLS cert load failure.")));
            using var brokenClientHttp = CreatePlatformPolicyWriter(brokenClientHost, subject, tenantId);
            using var brokenClientReplay = await brokenClientHttp.PutAsJsonAsync("/api/policies/platform/", commitBody);
            Assert.Equal(HttpStatusCode.OK, brokenClientReplay.StatusCode);
        }
        finally
        {
            await isolated.DisposeAsync();
        }
    }

    [Fact]
    public void ProjectsConfigRegistersDistinctProviderHostRequestAndWorkerProofChannels()
    {
        var tempDir = Directory.CreateTempSubdirectory("proj-distinct-channels-");
        try
        {
            using var caKey = RSA.Create(2048);
            var caReq = new System.Security.Cryptography.X509Certificates.CertificateRequest(
                "CN=distinct-ca", caKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            caReq.CertificateExtensions.Add(new System.Security.Cryptography.X509Certificates.X509BasicConstraintsExtension(true, false, 0, true));
            using var ca = caReq.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));

            using var projKey = RSA.Create(2048);
            var projReq = new System.Security.Cryptography.X509Certificates.CertificateRequest(
                "CN=projects", projKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            projReq.CertificateExtensions.Add(new System.Security.Cryptography.X509Certificates.X509BasicConstraintsExtension(false, false, 0, true));
            projReq.CertificateExtensions.Add(new System.Security.Cryptography.X509Certificates.X509EnhancedKeyUsageExtension(
                new OidCollection { new Oid("1.3.6.1.5.5.7.3.2"), new Oid("1.3.6.1.5.5.7.3.1") }, true));
            using var projCert = projReq.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
            var certPath = Path.Combine(tempDir.FullName, "proj.pem");
            var keyPath = Path.Combine(tempDir.FullName, "proj.key");
            File.WriteAllText(certPath, projCert.ExportCertificatePem());
            File.WriteAllText(keyPath, projKey.ExportPkcs8PrivateKeyPem());
            var projPin = Convert.ToHexString(SHA256.HashData(projCert.RawData)).ToLowerInvariant();
            var envPin = new string('a', 64);
            var workerPin = new string('b', 64);

            var builder = Microsoft.AspNetCore.Builder.WebApplication.CreateBuilder(
                new Microsoft.AspNetCore.Builder.WebApplicationOptions { Args = [] });
            builder.Configuration.Sources.Clear();
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                [$"{HttpEnvironmentHostRequestClient.SectionName}:LocalServiceName"] = "Projects",
                [$"{HttpEnvironmentHostRequestClient.SectionName}:LocalServicePrincipalId"] = Guid.NewGuid().ToString("D"),
                [$"{HttpEnvironmentHostRequestClient.SectionName}:LocalCertificatePemPath"] = certPath,
                [$"{HttpEnvironmentHostRequestClient.SectionName}:LocalPrivateKeyPemPath"] = keyPath,
                [$"{HttpEnvironmentHostRequestClient.SectionName}:LocalCertificateSha256"] = projPin,
                [$"{HttpEnvironmentHostRequestClient.SectionName}:ListenerPort"] = "18445",
                [$"{HttpEnvironmentHostRequestClient.SectionName}:PeerServiceName"] = "Environment",
                [$"{HttpEnvironmentHostRequestClient.SectionName}:PeerServicePrincipalId"] = Guid.NewGuid().ToString("D"),
                [$"{HttpEnvironmentHostRequestClient.SectionName}:PeerOwnerAddress"] = "https://environment.agentweaver.svc.cluster.local:8444/",
                [$"{HttpEnvironmentHostRequestClient.SectionName}:PeerCertificateSha256Pins:0"] = envPin,
                [$"{HttpPlatformPolicyProofClient.SectionName}:LocalServiceName"] = "Projects",
                [$"{HttpPlatformPolicyProofClient.SectionName}:LocalServicePrincipalId"] = Guid.NewGuid().ToString("D"),
                [$"{HttpPlatformPolicyProofClient.SectionName}:LocalCertificatePemPath"] = certPath,
                [$"{HttpPlatformPolicyProofClient.SectionName}:LocalPrivateKeyPemPath"] = keyPath,
                [$"{HttpPlatformPolicyProofClient.SectionName}:LocalCertificateSha256"] = projPin,
                [$"{HttpPlatformPolicyProofClient.SectionName}:ListenerPort"] = "18446",
                [$"{HttpPlatformPolicyProofClient.SectionName}:PeerServiceName"] = "PlatformPolicyWorker",
                [$"{HttpPlatformPolicyProofClient.SectionName}:PeerServicePrincipalId"] = Guid.NewGuid().ToString("D"),
                [$"{HttpPlatformPolicyProofClient.SectionName}:PeerOwnerAddress"] = "https://environment-platform-policy-worker.agentweaver.svc.cluster.local:8446/",
                [$"{HttpPlatformPolicyProofClient.SectionName}:PeerCertificateSha256Pins:0"] = workerPin,
            });
            builder.Services.AddSingleton(TimeProvider.System);

            Assert.True(Agentweaver.Identity.IssueSyncServiceTransport.AddChannel(
                builder, HttpEnvironmentHostRequestClient.ChannelKey, HttpEnvironmentHostRequestClient.SectionName,
                "Projects", "Environment", listener: false));
            Assert.True(Agentweaver.Identity.IssueSyncServiceTransport.AddChannel(
                builder, HttpPlatformPolicyProofClient.ChannelKey, HttpPlatformPolicyProofClient.SectionName,
                "Projects", "PlatformPolicyWorker", listener: false));

            using var sp = builder.Services.BuildServiceProvider();
            var hostReqTls = sp.GetRequiredKeyedService<Agentweaver.Identity.RuntimeServiceTlsIdentity>(
                HttpEnvironmentHostRequestClient.ChannelKey);
            var proofTls = sp.GetRequiredKeyedService<Agentweaver.Identity.RuntimeServiceTlsIdentity>(
                HttpPlatformPolicyProofClient.ChannelKey);

            Assert.Equal("https://environment.agentweaver.svc.cluster.local:8444/", hostReqTls.PeerOwnerAddress!.AbsoluteUri);
            Assert.Equal("https://environment-platform-policy-worker.agentweaver.svc.cluster.local:8446/", proofTls.PeerOwnerAddress!.AbsoluteUri);
        }
        finally
        {
            tempDir.Delete(recursive: true);
        }
    }

    private sealed class StubPlatformPolicyProofClient(
        Func<PlatformPolicyProofTriggerRequest, CancellationToken, Task<PlatformPolicyProofTriggerClientResult>> proveAsync,
        Func<PlatformPolicyReconcileTriggerRequest, CancellationToken, Task<PlatformPolicyReconcileTriggerClientResult>>? reconcileAsync = null)
        : IPlatformPolicyProofClient
    {
        public Task<PlatformPolicyProofTriggerClientResult> ProvePreparationAsync(
            PlatformPolicyProofTriggerRequest request,
            CancellationToken cancellationToken) =>
            proveAsync(request, cancellationToken);

        public Task<PlatformPolicyReconcileTriggerClientResult> ReconcileCommittedAsync(
            PlatformPolicyReconcileTriggerRequest request,
            CancellationToken cancellationToken) =>
            reconcileAsync is not null
                ? reconcileAsync(request, cancellationToken)
                : Task.FromResult(new PlatformPolicyReconcileTriggerClientResult("Applied", null, 1, null, null, false));
    }
}
