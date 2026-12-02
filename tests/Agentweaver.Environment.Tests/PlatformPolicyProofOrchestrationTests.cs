using System.Collections.Immutable;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Agentweaver.Abstractions;
using Agentweaver.Policy.Acs;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using NpgsqlTypes;
using Xunit;

namespace Agentweaver.Environment.Tests;

public sealed class PlatformPolicyProofOrchestrationTests(EnvironmentPostgresFixture fixture)
    : IClassFixture<EnvironmentPostgresFixture>
{
    private static readonly string[] SystemHosts =
    [
        "api.business.githubcopilot.com",
        "api.enterprise.githubcopilot.com",
        "api.github.com",
        "api.githubcopilot.com",
        "api.individual.githubcopilot.com",
    ];

    private static string Hash(string label) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(label))).ToLowerInvariant();

    private static NativeAcsArtifact CreateArtifact(string mode, IEnumerable<string> approved)
    {
        var json = JsonSerializer.Serialize(new
        {
            agentweaver = new
            {
                platform_egress = new
                {
                    profile = NativeAcsFiniteNetworkProfile.ProfileId,
                    mode,
                    approved = approved.Select(host => new { host, port = 443 }).ToArray(),
                    system = new
                    {
                        catalog = "hosted-copilot-v1",
                        destinations = SystemHosts.Select(host => new { host, port = 443 }).ToArray(),
                    },
                },
            },
        });
        return NativeAcsFiniteNetworkProfile.CreateArtifact(json);
    }

    private static (PlatformPolicyClusterAttestation Attestation, string PublicKey) CreateAttestation(
        string physicalTarget, string @namespace, string namespaceUid, long sealEpoch,
        string guardDigest, string profileDigest)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var clusterId = "aks-" + physicalTarget;
        var payload = Encoding.UTF8.GetBytes(
            $"{clusterId}\n{physicalTarget}\n{@namespace}\n{namespaceUid}\n" +
            $"{guardDigest}\n{sealEpoch}\n{profileDigest}");
        return (
            new PlatformPolicyClusterAttestation(
                clusterId, physicalTarget, @namespace, namespaceUid, guardDigest, sealEpoch,
                profileDigest, Convert.ToBase64String(key.SignData(payload, HashAlgorithmName.SHA256))),
            key.ExportSubjectPublicKeyInfoPem());
    }

    [Fact]
    public void DeployTimeModelHostsAreValidatedAndMergedIntoAllowlistOnly()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Environment:NetworkPolicy:Cilium:Namespace"] = "agentweaver",
                ["Environment:NetworkPolicy:Cilium:AdapterVersion"] = "1.0.0",
                ["Environment:NetworkPolicy:Cilium:OptionsSchemaVersion"] = "1",
                ["Environment:NetworkPolicy:Cilium:OptionsRevision"] = "rev-1",
                ["Environment:NetworkPolicy:Cilium:EndpointSelectors:agentweaver/agenthost:k8s:io.kubernetes.pod.namespace"] = "agentweaver",
                ["Environment:NetworkPolicy:Cilium:EndpointSelectors:agentweaver/agenthost:agentweaver.io/workload"] = "agenthost",
                ["Environment:NetworkPolicy:Cilium:ExactHostVerifiedForKata"] = "true",
                ["Environment:NetworkPolicy:Cilium:DeployTimeModelHosts:0"] = "model-b.openai.azure.com",
                ["Environment:NetworkPolicy:Cilium:DeployTimeModelHosts:1"] = "model-a.openai.azure.com",
            })
            .Build();

        var providerOptions = global::Program.ReadCiliumOptions(config);
        var platformOptions = global::Program.ReadCiliumPlatformEgressOptions(config, providerOptions);

        Assert.True(platformOptions.ExactHostVerifiedForKata);
        Assert.Equal(
            [
                new PlatformEgressDestination("model-a.openai.azure.com", 443),
                new PlatformEgressDestination("model-b.openai.azure.com", 443),
            ],
            platformOptions.ValidatedDeployTimeModelHosts().ToArray());

        var artifact = CreateArtifact("Allowlist", ["api.openai.com", "model-a.openai.azure.com"]);
        var compiled = PlatformEgressAcsCompiler.Compile(
            artifact,
            "projects-config:platform:default:canonical",
            "1",
            "checkpoint-1",
            platformOptions.ValidatedDeployTimeModelHosts());
        Assert.True(compiled.IsSuccess);
        Assert.Contains(new PlatformEgressDestination("api.openai.com", 443), compiled.Snapshot!.Destinations);
        Assert.Contains(new PlatformEgressDestination("model-a.openai.azure.com", 443), compiled.Snapshot.Destinations);
        Assert.Contains(new PlatformEgressDestination("model-b.openai.azure.com", 443), compiled.Snapshot.Destinations);
        Assert.Single(compiled.Snapshot.Destinations, d => d.Host == "model-a.openai.azure.com");

        // System-only candidate never includes deploy-time model hosts.
        var systemOnly = PlatformEgressAcsCompiler.CompileSystemOnlyCandidate(
            artifact, "projects-config:platform:default:canonical", "1");
        Assert.True(systemOnly.IsSuccess);
        Assert.Empty(systemOnly.Candidate!.ApprovedDestinations);

        // Invalid deploy-time host fails fast.
        var badOptions = platformOptions with
        {
            DeployTimeModelHosts = [new PlatformEgressDestination("10.0.0.1", 443)],
        };
        Assert.Throws<ArgumentException>(() => badOptions.ValidatedDeployTimeModelHosts());
    }

    [Fact]
    public async Task OrchestratorProvesEnrolledTargetReplaysRetryReconcilesAndHandlesRevocation()
    {
        var suffix = Guid.NewGuid().ToString("N");
        var targetId = "orch-target-" + suffix;
        var physical = "orch-cluster-" + suffix;
        var nsUid = "orch-ns-" + suffix;
        var guardDigest = Hash("guard-" + suffix);
        var profileDigest = Hash("profile-" + suffix);
        var (attestation, publicKey) = CreateAttestation(
            physical, "agentweaver", nsUid, 1, guardDigest, profileDigest);

        var proofStore = new PlatformPolicyProofStore(fixture.DataSource, TimeProvider.System);
        await using (var cleanup = fixture.DataSource.CreateCommand(
            """
            DELETE FROM environment.platform_policy_proof_receipts;
            DELETE FROM environment.platform_policy_proof_holds;
            DELETE FROM environment.platform_policy_active_claims;
            DELETE FROM environment.platform_policy_freezes;
            DELETE FROM environment.platform_policy_enrolled_targets;
            DELETE FROM environment.platform_policy_apply_reservations;
            """))
        {
            await cleanup.ExecuteNonQueryAsync();
        }

        var providerOptions = new CiliumEgressProviderOptions(
            "agentweaver", new Version(1, 0, 0), 1, "rev-1",
            ImmutableDictionary<string, ImmutableDictionary<string, string>>.Empty);
        var ciliumStore = new FakeCiliumPolicyResourceStore();
        var optionsWithoutExactHost = new CiliumPlatformEgressOptions(
            "agentweaver",
            ExactHostVerifiedForKata: false,
            [],
            [new PlatformEgressDestination("deploy.openai.azure.com", 443)]);
        var providerWithoutExactHost = new CiliumPlatformEgressProvider(
            ciliumStore, providerOptions, optionsWithoutExactHost, TimeProvider.System);

        var attestationConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Environment:PlatformPolicyProof:Attestation"] = JsonSerializer.Serialize(
                    attestation, new JsonSerializerOptions(JsonSerializerDefaults.Web)),
            })
            .Build();

        var artifactV1 = CreateArtifact("Allowlist", ["api.openai.com"]);
        var prepId = Guid.NewGuid();
        var proveRequest = new PlatformPolicyProofTriggerRequest
        {
            PreparationId = prepId,
            PolicyId = "canonical",
            NextRevision = 1,
            Artifact = artifactV1,
            IdempotencyKey = "idem-" + suffix,
        };

        var tokenDir = Path.Combine(Directory.GetCurrentDirectory(), ".orch-ssr-tokens", suffix);
        Directory.CreateDirectory(tokenDir);
        var tokenPath = Path.Combine(tokenDir, "worker-token");
        await File.WriteAllTextAsync(tokenPath, "worker-token-v1");
        var workerIdentity = new PlatformPolicyRoleIdentity(
            "worker", "agentweaver", "environment-platform-policy-worker", tokenPath);
        var workerSsrClient = new KubernetesSelfSubjectReviewClient(
            new HttpClient(new FakeSelfSubjectReviewHandler(workerIdentity.ExpectedUsername))
            {
                BaseAddress = new Uri("https://k8s.local/"),
            },
            workerIdentity);

        var fakeReader = new FakeReaderPeer(ciliumStore, nsUid);
        var fakeWriter = new FakeWriterPeer(ciliumStore);
        var fakeSource = new FakeSourceReader(null, "canonical", 0, failureCode: "native_acs_policy_not_found");
        var coordinator = new PlatformPolicyProofCoordinator(
            null!,
            providerWithoutExactHost,
            proofStore,
            TimeProvider.System,
            fakeReader,
            fakeWriter);

        // 1. Uninitialized target fails closed.
        var uninitOrch = new PlatformPolicyProofOrchestrator(
            optionsWithoutExactHost, attestationConfig,
            proofStore, coordinator, fakeReader, fakeWriter, providerWithoutExactHost, fakeSource, workerSsrClient);
        var uninitEx = await Assert.ThrowsAsync<PlatformPolicyProofException>(() =>
            uninitOrch.ProvePreparationAsync(proveRequest, CancellationToken.None));
        Assert.Equal("policy_fence_unavailable", uninitEx.Code);

        // 1b. Source failure fails closed before creating any freeze.
        fakeSource.SetFailure("policy_source_unavailable");
        var srcFailEx = await Assert.ThrowsAsync<PlatformPolicyProofException>(() =>
            uninitOrch.ProvePreparationAsync(proveRequest, CancellationToken.None));
        Assert.Equal("policy_source_unavailable", srcFailEx.Code);

        // 1c. Authenticated not-found (no first head) with NextRevision != 1 fails closed before freeze.
        fakeSource.SetFailure("native_acs_policy_not_found");
        var badFirstRevEx = await Assert.ThrowsAsync<PlatformPolicyProofException>(() =>
            uninitOrch.ProvePreparationAsync(proveRequest with { NextRevision = 2 }, CancellationToken.None));
        Assert.Equal("policy_fence_conflict", badFirstRevEx.Code);

        // Enroll target.
        long currentCoordRev;
        await using (var revCmd = fixture.DataSource.CreateCommand(
            "SELECT registry_revision FROM environment.platform_policy_coordination WHERE singleton_id = true"))
        {
            currentCoordRev = Convert.ToInt64(await revCmd.ExecuteScalarAsync());
        }
        var enrolled = await proofStore.EnrollTargetAsync(new PlatformPolicyTargetEnrollmentRequest(
            targetId, physical, "agentweaver", nsUid, attestation.ClusterId, currentCoordRev,
            1, guardDigest, profileDigest, attestation, publicKey,
            "workload-identity:t/c;pg:env-mig", "maint-operator"), CancellationToken.None);

        // 2. ProvePreparationAsync freezes enrolled target, proves System-only barrier, and replays on retry.
        var proved = await uninitOrch.ProvePreparationAsync(proveRequest, CancellationToken.None);
        Assert.Equal(enrolled.RegistryRevision, proved.RegistryRevision);
        Assert.Equal(targetId, proved.TargetId);
        Assert.False(proved.Replayed);
        Assert.Equal(1, fakeWriter.ApplyCalls);

        var current = await proofStore.ReadCurrentReceiptAsync(targetId, proved.ReceiptId, CancellationToken.None);
        Assert.NotNull(current);

        // Pre-commit barrier must NOT contain api.openai.com or deploy.openai.azure.com.
        var preCommitDoc = ciliumStore.Current!;
        Assert.DoesNotContain(
            preCommitDoc.Spec.Egress.SelectMany(e => e.ToFqDns ?? []),
            fqdn => fqdn.MatchName is "api.openai.com" or "deploy.openai.azure.com");

        // Exact retry replays without calling writer again.
        var replayed = await uninitOrch.ProvePreparationAsync(proveRequest, CancellationToken.None);
        Assert.True(replayed.Replayed);
        Assert.Equal(proved.ReceiptId, replayed.ReceiptId);
        Assert.Equal(1, fakeWriter.ApplyCalls);

        // 3. Reconcile without ExactHostVerifiedForKata fails closed without calling writerPeer.
        fakeSource.Set(artifactV1, "canonical", 1);
        var capFail = await uninitOrch.ReconcileCommittedAsync(new PlatformPolicyReconcileTriggerRequest
        {
            PolicyId = "canonical",
            Revision = 1,
            ContentSha256 = artifactV1.ContentSha256,
            Artifact = artifactV1,
        }, CancellationToken.None);
        Assert.Equal("Failed", capFail.Outcome);
        Assert.Equal("capability_unavailable", capFail.Code);
        Assert.Equal(1, fakeWriter.ApplyCalls);

        // 3b. Reconcile without authoritative sourceClient fails closed without calling writerPeer.
        var optionsWithExactHost = optionsWithoutExactHost with { ExactHostVerifiedForKata = true };
        var providerWithExactHost = new CiliumPlatformEgressProvider(
            ciliumStore, providerOptions, optionsWithExactHost, TimeProvider.System);
        var noSourceOrch = new PlatformPolicyProofOrchestrator(
            optionsWithExactHost, attestationConfig,
            proofStore, coordinator, fakeReader, fakeWriter, providerWithExactHost, sourceClient: null, workerSsrClient);
        var noSourceEx = await Assert.ThrowsAsync<PlatformPolicyProofException>(() =>
            noSourceOrch.ReconcileCommittedAsync(new PlatformPolicyReconcileTriggerRequest
            {
                PolicyId = "canonical",
                Revision = 1,
                ContentSha256 = artifactV1.ContentSha256,
                Artifact = artifactV1,
            }, CancellationToken.None));
        Assert.Equal("policy_source_unavailable", noSourceEx.Code);
        Assert.Equal(1, fakeWriter.ApplyCalls);

        // 3c. Reconcile with mismatched authoritative source revision fails closed without calling writerPeer.
        var mismatchEx = await Assert.ThrowsAsync<PlatformPolicyProofException>(() =>
            uninitOrch.ReconcileCommittedAsync(new PlatformPolicyReconcileTriggerRequest
            {
                PolicyId = "canonical",
                Revision = 99,
                ContentSha256 = artifactV1.ContentSha256,
                Artifact = artifactV1,
            }, CancellationToken.None));
        Assert.Equal("policy_fence_conflict", mismatchEx.Code);
        Assert.Equal(1, fakeWriter.ApplyCalls);

        // 4. Reconcile with ExactHostVerifiedForKata uses dedicated writerPeer (CommittedReconcile) and verifies readback.
        var writerPeerWithExactHost = new LocalPlatformPolicyWriterPeer(
            providerWithExactHost,
            new KubernetesCiliumPolicyResourceStore(new HttpClient(new FakeKubernetesHandler(ciliumStore))
            {
                BaseAddress = new Uri("https://k8s.local/"),
            }),
            identityCheck: null,
            proofStore: proofStore);
        var orch = new PlatformPolicyProofOrchestrator(
            optionsWithExactHost, attestationConfig,
            proofStore, coordinator, fakeReader, writerPeerWithExactHost, providerWithExactHost, fakeSource, workerSsrClient);

        var applied = await orch.ReconcileCommittedAsync(new PlatformPolicyReconcileTriggerRequest
        {
            PolicyId = "canonical",
            Revision = 1,
            ContentSha256 = artifactV1.ContentSha256,
        }, CancellationToken.None);
        Assert.Equal("Applied", applied.Outcome);
        Assert.Null(applied.Code);
        Assert.Contains(
            ciliumStore.Current!.Spec.Egress.SelectMany(e => e.ToFqDns ?? []),
            fqdn => fqdn.MatchName == "api.openai.com");
        Assert.Contains(
            ciliumStore.Current!.Spec.Egress.SelectMany(e => e.ToFqDns ?? []),
            fqdn => fqdn.MatchName == "deploy.openai.azure.com");
        Assert.False(string.IsNullOrWhiteSpace(
            ciliumStore.Current!.Metadata.Annotations![CiliumPlatformEgressProvider.SourceEpochAnnotation]));

        // Second pass converges with no extra write.
        var writesBeforeConverge = ciliumStore.Writes;
        var converged = await orch.ReconcileCommittedAsync(new PlatformPolicyReconcileTriggerRequest
        {
            PolicyId = "canonical",
            Revision = 1,
            ContentSha256 = artifactV1.ContentSha256,
        }, CancellationToken.None);
        Assert.Equal("Converged", converged.Outcome);
        Assert.Equal(writesBeforeConverge, ciliumStore.Writes);

        // 5. Revoking api.openai.com removes it on the next reconcile pass.
        var artifactV2 = CreateArtifact("Allowlist", []);
        fakeSource.Set(artifactV2, "canonical", 2);
        var revoked = await orch.ReconcileCommittedAsync(new PlatformPolicyReconcileTriggerRequest
        {
            PolicyId = "canonical",
            Revision = 2,
            ContentSha256 = artifactV2.ContentSha256,
        }, CancellationToken.None);
        Assert.Equal("Applied", revoked.Outcome);
        Assert.DoesNotContain(
            ciliumStore.Current!.Spec.Egress.SelectMany(e => e.ToFqDns ?? []),
            fqdn => fqdn.MatchName == "api.openai.com");
        Assert.Contains(
            ciliumStore.Current!.Spec.Egress.SelectMany(e => e.ToFqDns ?? []),
            fqdn => fqdn.MatchName == "deploy.openai.azure.com");

        // 6. Invalid egress-generation annotation rejects before FreezeEnrolledTargetAsync.
        var savedAnnotations = ciliumStore.Current!.Metadata.Annotations!;
        ciliumStore.Current = ciliumStore.Current! with
        {
            Metadata = ciliumStore.Current.Metadata with
            {
                Annotations = savedAnnotations.SetItem(CiliumPlatformEgressProvider.GenerationAnnotation, "not-a-number"),
            },
        };
        var invalidAnnotEx = await Assert.ThrowsAsync<PlatformPolicyProofException>(() =>
            orch.ProvePreparationAsync(new PlatformPolicyProofTriggerRequest
            {
                PreparationId = Guid.NewGuid(),
                PolicyId = "canonical",
                NextRevision = 3,
                Artifact = artifactV2,
                IdempotencyKey = "idem-bad-annot-" + suffix,
            }, CancellationToken.None));
        Assert.Equal("policy_readback_mismatch", invalidAnnotEx.Code);

        // 7. Concurrent policy snapshot change between read and writer ReplaceAsync fails closed without overwriting.
        ciliumStore.Current = ciliumStore.Current! with
        {
            Metadata = ciliumStore.Current.Metadata with { Annotations = savedAnnotations },
        };
        var artifactV3 = CreateArtifact("Allowlist", ["concurrent.example.com"]);
        fakeSource.Set(artifactV3, "canonical", 3);
        var racingHandler = new FakeKubernetesHandler(ciliumStore, onGet: () =>
        {
            // Simulate another writer advancing ResourceVersion before ReplaceAsync.
            ciliumStore.Current = ciliumStore.Current! with
            {
                Metadata = ciliumStore.Current.Metadata with { ResourceVersion = "999" },
            };
        });
        var racingWriterPeer = new LocalPlatformPolicyWriterPeer(
            providerWithExactHost,
            new KubernetesCiliumPolicyResourceStore(new HttpClient(racingHandler)
            {
                BaseAddress = new Uri("https://k8s.local/"),
            }),
            identityCheck: null,
            proofStore: proofStore);
        var racingOrch = new PlatformPolicyProofOrchestrator(
            optionsWithExactHost, attestationConfig,
            proofStore, coordinator, fakeReader, racingWriterPeer, providerWithExactHost, fakeSource, workerSsrClient);
        var writesBeforeRace = ciliumStore.Writes;
        var raceResult = await racingOrch.ReconcileCommittedAsync(new PlatformPolicyReconcileTriggerRequest
        {
            PolicyId = "canonical",
            Revision = 3,
            ContentSha256 = artifactV3.ContentSha256,
        }, CancellationToken.None);
        Assert.Equal("Failed", raceResult.Outcome);
        Assert.Equal("policy_readback_mismatch", raceResult.Code);
        Assert.Equal(writesBeforeRace, ciliumStore.Writes);
    }

    [Theory]
    [InlineData(null, true, false)]
    [InlineData(null, false, true)]
    [InlineData("Reader", true, false)]
    [InlineData("Writer", false, true)]
    [InlineData("Worker", false, true)]
    public void WorkerProjectsRouteConfigurationRejectsInvalidRoleOrMissingProfile(
        string? role,
        bool includeProjectsTls,
        bool includeEndpoint)
    {
        var values = new Dictionary<string, string?>
        {
            ["Environment:PlatformPolicyProof:Role"] = role,
        };
        if (includeProjectsTls)
            values["Environment:PlatformPolicyProof:ProjectsTls:ListenerPort"] = "8446";
        if (includeEndpoint)
            values["Kestrel:Endpoints:PlatformPolicyProof:Url"] = "https://127.0.0.1:8446";

        var builder = Microsoft.AspNetCore.Builder.WebApplication.CreateBuilder(
            new Microsoft.AspNetCore.Builder.WebApplicationOptions { Args = [] });
        builder.Configuration.AddInMemoryCollection(values);

        Assert.Throws<InvalidOperationException>(() =>
            PlatformPolicyPeerComposition.Configure(
                builder,
                new Uri("https://k8s.local/"),
                Path.Combine(Directory.GetCurrentDirectory(), "token"),
                Path.Combine(Directory.GetCurrentDirectory(), "ca.crt"),
                new CiliumEgressProviderOptions(
                    "agentweaver", new Version(1, 0, 0), 1, "rev-1",
                    ImmutableDictionary<string, ImmutableDictionary<string, string>>.Empty),
                new CiliumPlatformEgressOptions("agentweaver", false, [])));
    }

    [Fact]
    public async Task WorkerProjectsRouteWiresDistinctKestrelMtlsListenerAndIsolatesHostRequests()
    {
        var tempDir = Directory.CreateTempSubdirectory("worker-route-mtls-");
        try
        {
            using var workerCert = CreateSelfSignedLeaf("platform-policy-worker");
            using var projectsCert = CreateSelfSignedLeaf("projects-config");
            using var wrongPeerCert = CreateSelfSignedLeaf("environment-ordinary");

            var workerCertPath = Path.Combine(tempDir.FullName, "worker.pem");
            var workerKeyPath = Path.Combine(tempDir.FullName, "worker.key");
            var readerCertPath = Path.Combine(tempDir.FullName, "reader.pem");
            var readerKeyPath = Path.Combine(tempDir.FullName, "reader.key");
            var writerCertPath = Path.Combine(tempDir.FullName, "writer.pem");
            var writerKeyPath = Path.Combine(tempDir.FullName, "writer.key");
            var projectsCertPath = Path.Combine(tempDir.FullName, "projects.pem");
            var projectsKeyPath = Path.Combine(tempDir.FullName, "projects.key");
            var caPath = Path.Combine(tempDir.FullName, "ca.crt");
            var tokenPath = Path.Combine(tempDir.FullName, "token");

            File.WriteAllText(caPath, workerCert.ExportCertificatePem());
            File.WriteAllText(tokenPath, "worker-token");
            WritePemAndKey(workerCert, workerCertPath, workerKeyPath);
            WritePemAndKey(projectsCert, projectsCertPath, projectsKeyPath);
            using var readerCert = CreateSelfSignedLeaf("reader");
            using var writerCert = CreateSelfSignedLeaf("writer");
            WritePemAndKey(readerCert, readerCertPath, readerKeyPath);
            WritePemAndKey(writerCert, writerCertPath, writerKeyPath);

            var workerPin = Convert.ToHexString(SHA256.HashData(workerCert.RawData)).ToLowerInvariant();
            var projectsPin = Convert.ToHexString(SHA256.HashData(projectsCert.RawData)).ToLowerInvariant();
            var readerPin = Convert.ToHexString(SHA256.HashData(readerCert.RawData)).ToLowerInvariant();
            var writerPin = Convert.ToHexString(SHA256.HashData(writerCert.RawData)).ToLowerInvariant();

            using var portProbe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
            portProbe.Start();
            var port = ((IPEndPoint)portProbe.LocalEndpoint).Port;
            portProbe.Stop();

            var builder = Microsoft.AspNetCore.Builder.WebApplication.CreateBuilder(
                new Microsoft.AspNetCore.Builder.WebApplicationOptions { Args = [] });
            builder.Configuration.Sources.Clear();
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Environment:PlatformPolicyProof:Role"] = "Worker",
                ["Environment:PlatformPolicyProof:ServiceAccountTokenFile"] = tokenPath,
                ["Kestrel:Endpoints:PlatformPolicyProof:Url"] = $"https://127.0.0.1:{port}",
                ["Environment:PlatformPolicyProof:ProjectsTls:LocalServiceName"] = "PlatformPolicyWorker",
                ["Environment:PlatformPolicyProof:ProjectsTls:LocalServicePrincipalId"] = Guid.NewGuid().ToString("D"),
                ["Environment:PlatformPolicyProof:ProjectsTls:LocalCertificatePemPath"] = workerCertPath,
                ["Environment:PlatformPolicyProof:ProjectsTls:LocalPrivateKeyPemPath"] = workerKeyPath,
                ["Environment:PlatformPolicyProof:ProjectsTls:LocalCertificateSha256"] = workerPin,
                ["Environment:PlatformPolicyProof:ProjectsTls:ListenerPort"] = port.ToString(),
                ["Environment:PlatformPolicyProof:ProjectsTls:PeerServiceName"] = "Projects",
                ["Environment:PlatformPolicyProof:ProjectsTls:PeerServicePrincipalId"] = Guid.NewGuid().ToString("D"),
                ["Environment:PlatformPolicyProof:ProjectsTls:PeerOwnerAddress"] = "https://127.0.0.1:18443/",
                ["Environment:PlatformPolicyProof:ProjectsTls:PeerCertificateSha256Pins:0"] = projectsPin,
                ["Environment:PlatformPolicyProof:ReaderTls:LocalServiceName"] = "PlatformPolicyWorker",
                ["Environment:PlatformPolicyProof:ReaderTls:LocalServicePrincipalId"] = Guid.NewGuid().ToString("D"),
                ["Environment:PlatformPolicyProof:ReaderTls:LocalCertificatePemPath"] = readerCertPath,
                ["Environment:PlatformPolicyProof:ReaderTls:LocalPrivateKeyPemPath"] = readerKeyPath,
                ["Environment:PlatformPolicyProof:ReaderTls:LocalCertificateSha256"] = readerPin,
                ["Environment:PlatformPolicyProof:ReaderTls:ListenerPort"] = "18444",
                ["Environment:PlatformPolicyProof:ReaderTls:PeerServiceName"] = "PlatformPolicyReader",
                ["Environment:PlatformPolicyProof:ReaderTls:PeerServicePrincipalId"] = Guid.NewGuid().ToString("D"),
                ["Environment:PlatformPolicyProof:ReaderTls:PeerOwnerAddress"] = "https://127.0.0.1:18444/",
                ["Environment:PlatformPolicyProof:ReaderTls:PeerCertificateSha256Pins:0"] = readerPin,
                ["Environment:PlatformPolicyProof:WriterTls:LocalServiceName"] = "PlatformPolicyWorker",
                ["Environment:PlatformPolicyProof:WriterTls:LocalServicePrincipalId"] = Guid.NewGuid().ToString("D"),
                ["Environment:PlatformPolicyProof:WriterTls:LocalCertificatePemPath"] = writerCertPath,
                ["Environment:PlatformPolicyProof:WriterTls:LocalPrivateKeyPemPath"] = writerKeyPath,
                ["Environment:PlatformPolicyProof:WriterTls:LocalCertificateSha256"] = writerPin,
                ["Environment:PlatformPolicyProof:WriterTls:ListenerPort"] = "18445",
                ["Environment:PlatformPolicyProof:WriterTls:PeerServiceName"] = "PlatformPolicyWriter",
                ["Environment:PlatformPolicyProof:WriterTls:PeerServicePrincipalId"] = Guid.NewGuid().ToString("D"),
                ["Environment:PlatformPolicyProof:WriterTls:PeerOwnerAddress"] = "https://127.0.0.1:18445/",
                ["Environment:PlatformPolicyProof:WriterTls:PeerCertificateSha256Pins:0"] = writerPin,
            });
            builder.Services.AddSingleton(fixture.DataSource);
            builder.Services.AddSingleton(TimeProvider.System);

            var topology = PlatformPolicyPeerComposition.Configure(
                builder,
                new Uri("https://k8s.local/"),
                tokenPath,
                caPath,
                new CiliumEgressProviderOptions(
                    "agentweaver", new Version(1, 0, 0), 1, "rev-1",
                    ImmutableDictionary<string, ImmutableDictionary<string, string>>.Empty),
                new CiliumPlatformEgressOptions("agentweaver", false, []));
            Assert.NotNull(topology);
            Assert.True(topology!.ProjectsListenerEnabled);

            Assert.Contains(builder.Services, d => d.ServiceType == typeof(IPlatformPolicyProofOrchestrator));

            await using var app = builder.Build();
            PlatformPolicyPeerComposition.Map(app, topology);

            var workerTls = app.Services.GetRequiredKeyedService<Agentweaver.Identity.RuntimeServiceTlsIdentity>(
                PlatformPolicyPeerComposition.ProjectsChannelKey);
            Assert.NotNull(workerTls.Certificate);

            // Verify pinned Projects cert passes RequirePeer while wrong-peer cert is rejected.
            var okContext = new Microsoft.AspNetCore.Http.DefaultHttpContext { RequestServices = app.Services };
            okContext.Request.Scheme = "https";
            okContext.Connection.LocalPort = port;
            okContext.Features.Set<Microsoft.AspNetCore.Connections.Features.ITlsHandshakeFeature>(
                new FakeTlsHandshakeFeature(System.Security.Authentication.SslProtocols.Tls13));
            okContext.Features.Set<Microsoft.AspNetCore.Http.Features.ITlsConnectionFeature>(
                new FakeTlsConnectionFeature(projectsCert));
            Agentweaver.Identity.IssueSyncServiceTransport.RequirePeer(
                okContext, PlatformPolicyPeerComposition.ProjectsChannelKey);

            var badContext = new Microsoft.AspNetCore.Http.DefaultHttpContext { RequestServices = app.Services };
            badContext.Request.Scheme = "https";
            badContext.Connection.LocalPort = port;
            badContext.Features.Set<Microsoft.AspNetCore.Connections.Features.ITlsHandshakeFeature>(
                new FakeTlsHandshakeFeature(System.Security.Authentication.SslProtocols.Tls13));
            badContext.Features.Set<Microsoft.AspNetCore.Http.Features.ITlsConnectionFeature>(
                new FakeTlsConnectionFeature(wrongPeerCert));
            Assert.Throws<Agentweaver.Identity.RuntimeAuthorizationException>(() =>
                Agentweaver.Identity.IssueSyncServiceTransport.RequirePeer(
                    badContext, PlatformPolicyPeerComposition.ProjectsChannelKey));
        }
        finally
        {
            tempDir.Delete(recursive: true);
        }
    }

#pragma warning disable SYSLIB0058
    private sealed class FakeTlsHandshakeFeature(System.Security.Authentication.SslProtocols protocol)
        : Microsoft.AspNetCore.Connections.Features.ITlsHandshakeFeature
    {
        public System.Security.Authentication.SslProtocols Protocol => protocol;
        public System.Security.Authentication.CipherAlgorithmType CipherAlgorithm => default;
        public int CipherStrength => 0;
        public System.Security.Authentication.HashAlgorithmType HashAlgorithm => default;
        public int HashStrength => 0;
        public System.Security.Authentication.ExchangeAlgorithmType KeyExchangeAlgorithm => default;
        public int KeyExchangeStrength => 0;
    }
#pragma warning restore SYSLIB0058

    private sealed class FakeTlsConnectionFeature(
        System.Security.Cryptography.X509Certificates.X509Certificate2 clientCertificate)
        : Microsoft.AspNetCore.Http.Features.ITlsConnectionFeature
    {
        public System.Security.Cryptography.X509Certificates.X509Certificate2? ClientCertificate { get; set; } = clientCertificate;
        public Task<System.Security.Cryptography.X509Certificates.X509Certificate2?> GetClientCertificateAsync(
            CancellationToken cancellationToken) =>
            Task.FromResult(ClientCertificate);
    }

    private static System.Security.Cryptography.X509Certificates.X509Certificate2 CreateSelfSignedLeaf(string cn)
    {
        using var key = RSA.Create(2048);
        var req = new System.Security.Cryptography.X509Certificates.CertificateRequest(
            "CN=" + cn, key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        req.CertificateExtensions.Add(new System.Security.Cryptography.X509Certificates.X509BasicConstraintsExtension(false, false, 0, true));
        req.CertificateExtensions.Add(new System.Security.Cryptography.X509Certificates.X509EnhancedKeyUsageExtension(
            new OidCollection { new Oid("1.3.6.1.5.5.7.3.2"), new Oid("1.3.6.1.5.5.7.3.1") }, true));
        using var cert = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
        return System.Security.Cryptography.X509Certificates.X509CertificateLoader.LoadPkcs12(
            cert.Export(System.Security.Cryptography.X509Certificates.X509ContentType.Pfx),
            null,
            System.Security.Cryptography.X509Certificates.X509KeyStorageFlags.Exportable);
    }

    private static void WritePemAndKey(
        System.Security.Cryptography.X509Certificates.X509Certificate2 cert, string certPath, string keyPath)
    {
        File.WriteAllText(certPath, cert.ExportCertificatePem());
        using var key = System.Security.Cryptography.X509Certificates.RSACertificateExtensions.GetRSAPrivateKey(cert)!;
        File.WriteAllText(keyPath, key.ExportPkcs8PrivateKeyPem());
    }

    private sealed class FakeCiliumPolicyResourceStore : ICiliumPolicyResourceStore
    {
        private static readonly JsonSerializerOptions JsonOptions = KubernetesCiliumPolicyResourceStore.WireJsonOptions;
        private long _rv = 10;
        private long _generation = 1;
        public int Writes { get; private set; }
        public CiliumNetworkPolicyDocument? Current { get; set; } = new(
            "cilium.io/v2",
            "CiliumNetworkPolicy",
            new CiliumPolicyMetadata(
                CiliumPlatformEgressProvider.PolicyName,
                "agentweaver",
                ImmutableDictionary<string, string>.Empty,
                ImmutableDictionary<string, string>.Empty,
                "10",
                Generation: 1,
                Uid: "uid-orch-1"),
            new CiliumPolicySpec(
                new CiliumEndpointSelector(
                    ImmutableDictionary<string, string>.Empty.Add("agentweaver.io/workload", "agenthost")),
                []));

        public string GetTargetId(string @namespace, string name) =>
            $"https://k8s.local/{@namespace}/{name}";

        public Task<CiliumNetworkPolicyDocument?> GetAsync(string @namespace, string name, CancellationToken cancellationToken) =>
            Task.FromResult(Current);

        public Task<CiliumNetworkPolicyDocument> CreateAsync(
            CiliumNetworkPolicyDocument policy, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<CiliumNetworkPolicyDocument> ReplaceAsync(
            CiliumNetworkPolicyDocument policy, string expectedResourceVersion, CancellationToken cancellationToken) =>
            ReplaceAsync(policy, policy.Metadata.Uid ?? string.Empty, expectedResourceVersion, cancellationToken);

        public Task<CiliumNetworkPolicyDocument> ReplaceAsync(
            CiliumNetworkPolicyDocument policy, string expectedUid, string expectedResourceVersion, CancellationToken cancellationToken)
        {
            Writes++;
            _rv++;
            var specChanged = Current is null || !CiliumEgressPolicyAdapter.SameSpec(Current.Spec, policy.Spec);
            if (specChanged)
                _generation++;
            Current = policy with
            {
                Metadata = policy.Metadata with
                {
                    ResourceVersion = _rv.ToString(),
                    Generation = _generation,
                },
            };
            return Task.FromResult(Current);
        }

        public Task DeleteAsync(string @namespace, string name, string expectedResourceVersion, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public string SerializeCurrent() => JsonSerializer.Serialize(Current, JsonOptions);
    }

    private sealed class FakeSourceReader(
        NativeAcsArtifact? initialArtifact,
        string initialPolicyId,
        long initialRevision,
        string? failureCode = null) : IPlatformPolicySourceReader
    {
        private NativeAcsArtifact? _artifact = initialArtifact;
        private string _policyId = initialPolicyId;
        private long _revision = initialRevision;
        private string? _failureCode = failureCode;

        public void Set(NativeAcsArtifact artifact, string policyId, long revision)
        {
            _artifact = artifact;
            _policyId = policyId;
            _revision = revision;
            _failureCode = null;
        }

        public void SetFailure(string failureCode)
        {
            _artifact = null;
            _failureCode = failureCode;
        }

        public Task<PlatformPolicySourceReadResult> ReadAsync(CancellationToken cancellationToken = default)
        {
            if (_failureCode is not null || _artifact is null)
                return Task.FromResult(new PlatformPolicySourceReadResult(null, _failureCode ?? "policy_source_unavailable"));

            return Task.FromResult(new PlatformPolicySourceReadResult(
                new PlatformPolicySourceObservation(
                    $"projects-config:platform:default:{_policyId}",
                    _revision.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    _policyId,
                    _revision,
                    _artifact.ContentSha256,
                    DateTimeOffset.UtcNow,
                    _artifact,
                    "pending",
                    null),
                null));
        }
    }

    private sealed class FakeSelfSubjectReviewHandler(string expectedUsername) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    JsonSerializer.Serialize(new
                    {
                        apiVersion = "authentication.k8s.io/v1",
                        kind = "SelfSubjectReview",
                        status = new { userInfo = new { username = expectedUsername } },
                    }),
                    Encoding.UTF8,
                    "application/json"),
            });
    }

    private sealed class FakeKubernetesHandler(FakeCiliumPolicyResourceStore store, Action? onGet = null) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            if (request.Method == HttpMethod.Get)
            {
                onGet?.Invoke();
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(store.SerializeCurrent(), Encoding.UTF8, "application/json"),
                };
            }

            if (request.Method == HttpMethod.Put)
            {
                var body = await request.Content!.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                var doc = JsonSerializer.Deserialize<CiliumNetworkPolicyDocument>(
                    body, KubernetesCiliumPolicyResourceStore.WireJsonOptions)!;
                var replaced = await store.ReplaceAsync(
                    doc, doc.Metadata.Uid!, doc.Metadata.ResourceVersion!, cancellationToken).ConfigureAwait(false);
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        JsonSerializer.Serialize(replaced, KubernetesCiliumPolicyResourceStore.WireJsonOptions),
                        Encoding.UTF8,
                        "application/json"),
                };
            }

            return new HttpResponseMessage(HttpStatusCode.MethodNotAllowed);
        }
    }

    private sealed class FakeReaderPeer(
        FakeCiliumPolicyResourceStore store,
        string nsUid) : IPlatformPolicyReaderPeer
    {
        public Task<PlatformPolicyReadEvidenceResult> ReadEvidenceAsync(
            PlatformPolicyReadEvidenceRequest request,
            CancellationToken cancellationToken)
        {
            var current = store.Current!;
            var json = store.SerializeCurrent();
            var doc = new KubernetesPlatformPolicyRecord(
                "cilium.io/v2",
                "CiliumNetworkPolicy",
                current.Metadata.Namespace,
                current.Metadata.Name,
                current.Metadata.Uid!,
                current.Metadata.ResourceVersion!,
                json,
                JsonDocument.Parse(json).RootElement.Clone());
            const string defaultDenyJson = """{"apiVersion":"networking.k8s.io/v1","kind":"NetworkPolicy","metadata":{"name":"agenthost-default-deny","namespace":"agentweaver","uid":"uid-default-deny","resourceVersion":"1"},"spec":{"podSelector":{},"policyTypes":["Egress"]}}""";
            var defaultDeny = new KubernetesPlatformPolicyRecord(
                "networking.k8s.io/v1",
                "NetworkPolicy",
                current.Metadata.Namespace,
                "agenthost-default-deny",
                "uid-default-deny",
                "1",
                defaultDenyJson,
                JsonDocument.Parse(defaultDenyJson).RootElement.Clone());
            var inventory = new KubernetesPlatformPolicyInventory(
                request.PhysicalTarget,
                current.Metadata.Namespace,
                nsUid,
                "1",
                current.Metadata.ResourceVersion!,
                "1",
                [defaultDeny, doc],
                Hash("snap-" + current.Metadata.ResourceVersion));
            return Task.FromResult(new PlatformPolicyReadEvidenceResult(inventory, doc));
        }

        public Task<PlatformPolicyReadNamedResult> ReadNamedRawAsync(
            PlatformPolicyReadNamedRequest request,
            CancellationToken cancellationToken)
        {
            var current = store.Current!;
            var json = store.SerializeCurrent();
            return Task.FromResult(new PlatformPolicyReadNamedResult(
                nsUid,
                new KubernetesPlatformPolicyRecord(
                    "cilium.io/v2",
                    "CiliumNetworkPolicy",
                    current.Metadata.Namespace,
                    current.Metadata.Name,
                    current.Metadata.Uid!,
                    current.Metadata.ResourceVersion!,
                    json,
                    JsonDocument.Parse(json).RootElement.Clone())));
        }
    }

    private sealed class FakeWriterPeer(FakeCiliumPolicyResourceStore store) : IPlatformPolicyWriterPeer
    {
        private static readonly JsonSerializerOptions JsonOptions = KubernetesCiliumPolicyResourceStore.WireJsonOptions;
        public int ApplyCalls { get; private set; }

        public Task<PlatformPolicyApplySavedOperationResult> ApplySavedOperationAsync(
            PlatformPolicyApplySavedOperationRequest request,
            CancellationToken cancellationToken)
        {
            ApplyCalls++;
            var doc = JsonSerializer.Deserialize<CiliumNetworkPolicyDocument>(request.GuardedPayloadBytes!, JsonOptions)!;
            _ = store.ReplaceAsync(
                doc, request.Reservation!.ObjectUid, request.Reservation.ResourceVersion, cancellationToken).Result;
            return Task.FromResult(new PlatformPolicyApplySavedOperationResult(
                true,
                new PlatformEgressStatus(
                    request.Reservation.Generation,
                    request.Reservation.Policy.IntentHash,
                    request.Reservation.Policy.SourceHash,
                    PlatformEgressApplyState.Accepted,
                    DateTimeOffset.UtcNow,
                    null),
                null));
        }
    }
}
