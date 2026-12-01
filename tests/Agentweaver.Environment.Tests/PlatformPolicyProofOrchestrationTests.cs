using System.Collections.Immutable;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Agentweaver.Abstractions;
using Agentweaver.Policy.Acs;
using Microsoft.Extensions.Configuration;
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

        var fakeReader = new FakeReaderPeer(ciliumStore, nsUid);
        var fakeWriter = new FakeWriterPeer(ciliumStore);
        var fakeSource = new FakeSourceReader(artifactV1, "canonical", 1);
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
            proofStore, coordinator, fakeReader, fakeWriter, providerWithoutExactHost, fakeSource);
        var uninitEx = await Assert.ThrowsAsync<PlatformPolicyProofException>(() =>
            uninitOrch.ProvePreparationAsync(proveRequest, CancellationToken.None));
        Assert.Equal("policy_fence_unavailable", uninitEx.Code);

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
            proofStore, coordinator, fakeReader, fakeWriter, providerWithExactHost, sourceClient: null);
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
            proofStore, coordinator, fakeReader, writerPeerWithExactHost, providerWithExactHost, fakeSource);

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
            proofStore, coordinator, fakeReader, racingWriterPeer, providerWithExactHost, fakeSource);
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
        NativeAcsArtifact initialArtifact,
        string initialPolicyId,
        long initialRevision) : IPlatformPolicySourceReader
    {
        private NativeAcsArtifact _artifact = initialArtifact;
        private string _policyId = initialPolicyId;
        private long _revision = initialRevision;

        public void Set(NativeAcsArtifact artifact, string policyId, long revision)
        {
            _artifact = artifact;
            _policyId = policyId;
            _revision = revision;
        }

        public Task<PlatformPolicySourceReadResult> ReadAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new PlatformPolicySourceReadResult(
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
