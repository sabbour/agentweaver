using System.Collections.Immutable;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Agentweaver.Abstractions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace Agentweaver.Environment.Tests;

public sealed class PlatformPolicyProofV6Tests(EnvironmentPostgresFixture fixture)
    : IClassFixture<EnvironmentPostgresFixture>
{
    private static string Hash(string label) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(label))).ToLowerInvariant();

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
    public async Task SelfSubjectReviewChecksRoleIdentityAndRerunsOnTokenRotation()
    {
        var tokenDir = Path.Combine(Directory.GetCurrentDirectory(), ".ssr-tokens", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tokenDir);
        var tokenPath = Path.Combine(tokenDir, "reader-token");
        await File.WriteAllTextAsync(tokenPath, "token-v1");

        var reviews = 0;
        var currentUsername = "system:serviceaccount:agentweaver:environment-platform-policy-reader";
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = [] });
        builder.WebHost.ConfigureKestrel(kestrel => kestrel.Listen(IPAddress.Loopback, 0));
        await using var app = builder.Build();
        app.MapPost("/apis/authentication.k8s.io/v1/selfsubjectreviews", () =>
        {
            Interlocked.Increment(ref reviews);
            return Results.Ok(new
            {
                apiVersion = "authentication.k8s.io/v1",
                kind = "SelfSubjectReview",
                status = new { userInfo = new { username = currentUsername } },
            });
        });
        await app.StartAsync();
        try
        {
            var address = Assert.Single(app.Services.GetRequiredService<IServer>()
                .Features.Get<IServerAddressesFeature>()!.Addresses);
            using var http = new HttpClient { BaseAddress = new Uri(address) };

            var reader = new KubernetesSelfSubjectReviewClient(
                http,
                new PlatformPolicyRoleIdentity("reader", "agentweaver", "environment-platform-policy-reader", tokenPath));

            await reader.EnsureVerifiedAsync(CancellationToken.None);
            await reader.EnsureVerifiedAsync(CancellationToken.None);
            Assert.Equal(1, reviews);

            await File.WriteAllTextAsync(tokenPath, "token-v2");
            await reader.EnsureVerifiedAsync(CancellationToken.None);
            Assert.Equal(2, reviews);

            currentUsername = "system:serviceaccount:agentweaver:environment-platform-egress-writer";
            await File.WriteAllTextAsync(tokenPath, "token-v3");
            var swapped = await Assert.ThrowsAsync<PlatformPolicyProofException>(() =>
                reader.EnsureVerifiedAsync(CancellationToken.None));
            Assert.Equal("policy_fence_conflict", swapped.Code);

            var ordinary = new KubernetesSelfSubjectReviewClient(
                http,
                new PlatformPolicyRoleIdentity("reader", "agentweaver", "environment", tokenPath));
            var ordinaryError = await Assert.ThrowsAsync<PlatformPolicyProofException>(() =>
                ordinary.EnsureVerifiedAsync(CancellationToken.None));
            Assert.Equal("policy_fence_conflict", ordinaryError.Code);
        }
        finally
        {
            await app.StopAsync();
            Directory.Delete(tokenDir, recursive: true);
        }
    }

    [Fact]
    public void ClusterToGuardAttestationVerifiesPinnedPublicKeyAndRejectsTampering()
    {
        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var publicPem = ecdsa.ExportSubjectPublicKeyInfoPem();
        var target = new PlatformPolicyProofFrozenTarget(
            Guid.NewGuid(), "target-1", "aks-cluster-1", "agentweaver", "ns-uid-1",
            7, Hash("guard"), Hash("profile"));
        var payload = Encoding.UTF8.GetBytes(
            $"aks-cluster-1\n{target.PhysicalTarget}\n{target.Namespace}\n{target.NamespaceUid}\n" +
            $"{target.GuardDigest}\n{target.SealEpoch}\n{target.ProfileDigest}");
        var sig = Convert.ToBase64String(ecdsa.SignData(payload, HashAlgorithmName.SHA256));
        var attestation = new PlatformPolicyClusterAttestation(
            "aks-cluster-1", target.PhysicalTarget, target.Namespace, target.NamespaceUid,
            target.GuardDigest, target.SealEpoch, target.ProfileDigest, sig);

        PlatformPolicyClusterAttestationVerifier.Verify(attestation, publicPem, target);

        var tampered = await_error(() => PlatformPolicyClusterAttestationVerifier.Verify(
            attestation with { GuardDigest = Hash("other-guard") }, publicPem, target));
        Assert.Equal("policy_fence_unavailable", tampered.Code);

        var badSig = await_error(() => PlatformPolicyClusterAttestationVerifier.Verify(
            attestation with { SignatureBase64 = Convert.ToBase64String(new byte[64]) }, publicPem, target));
        Assert.Equal("policy_fence_unavailable", badSig.Code);

        static PlatformPolicyProofException await_error(Action action) =>
            Assert.Throws<PlatformPolicyProofException>(action);
    }

    [Fact]
    public void ReceiptEvaluatorRequiresKubernetesWitnessAndIgnoresUnacceptedCiliumDeny()
    {
        var ceiling = SystemOnlyPolicyCeiling.Create([new PlatformEgressDestination("api.openai.com", 443)]);
        var capture = new KubernetesPlatformPolicyCapture(
            "agentweaver", "ns-uid", 1, Hash("guard"), Hash("profile"),
            SystemOnlyPolicySetEvaluation.Version, SystemOnlyPolicyCeiling.Version, ceiling.Hash());

        var ciliumOnly = JsonDocument.Parse("""
            {
              "apiVersion": "cilium.io/v2",
              "kind": "CiliumNetworkPolicy",
              "metadata": { "name": "agenthost-platform-egress", "namespace": "agentweaver", "uid": "u1", "resourceVersion": "1" },
              "spec": {
                "endpointSelector": { "matchLabels": { "agentweaver.io/workload": "agenthost" } },
                "enableDefaultDeny": { "egress": true, "ingress": false },
                "egress": [
                  {
                    "toFQDNs": [{ "matchName": "api.openai.com" }],
                    "toPorts": [{ "ports": [{ "port": "443", "protocol": "TCP" }] }]
                  }
                ]
              }
            }
            """).RootElement.Clone();

        var ciliumOnlyInventory = new KubernetesPlatformPolicyInventory(
            "cluster", "agentweaver", "ns-uid", "1", "1", "1",
            [new KubernetesPlatformPolicyRecord("cilium.io/v2", "CiliumNetworkPolicy", "agentweaver", "agenthost-platform-egress", "u1", "1", "{}", ciliumOnly)],
            Hash("snap"));

        Assert.True(SystemOnlyPolicySetEvaluator.Evaluate(ciliumOnlyInventory, ceiling).IsSafe);
        var noWitness = Assert.Throws<PlatformPolicyProofException>(() =>
            SystemOnlyPolicySetEvaluator.EvaluateForReceipt(ciliumOnlyInventory, ceiling));
        Assert.Equal("policy_set_exceeds_system", noWitness.Code);

        var witness = JsonDocument.Parse("""
            {
              "apiVersion": "networking.k8s.io/v1",
              "kind": "NetworkPolicy",
              "metadata": { "name": "default-deny-egress", "namespace": "agentweaver", "uid": "w1", "resourceVersion": "1" },
              "spec": { "podSelector": {}, "policyTypes": ["Egress"], "egress": [] }
            }
            """).RootElement.Clone();
        var widerWithDeny = JsonDocument.Parse("""
            {
              "apiVersion": "cilium.io/v2",
              "kind": "CiliumNetworkPolicy",
              "metadata": { "name": "extra", "namespace": "agentweaver", "uid": "u2", "resourceVersion": "1" },
              "spec": {
                "endpointSelector": { "matchLabels": { "agentweaver.io/workload": "agenthost" } },
                "egress": [
                  {
                    "toFQDNs": [{ "matchName": "evil.example.com" }],
                    "toPorts": [{ "ports": [{ "port": "443", "protocol": "TCP" }] }]
                  }
                ],
                "egressDeny": [
                  {
                    "toFQDNs": [{ "matchName": "evil.example.com" }],
                    "toPorts": [{ "ports": [{ "port": "443", "protocol": "TCP" }] }]
                  }
                ]
              }
            }
            """).RootElement.Clone();

        var widerInventory = ciliumOnlyInventory with
        {
            Policies =
            [
                ciliumOnlyInventory.Policies[0],
                new KubernetesPlatformPolicyRecord("networking.k8s.io/v1", "NetworkPolicy", "agentweaver", "default-deny-egress", "w1", "1", "{}", witness),
                new KubernetesPlatformPolicyRecord("cilium.io/v2", "CiliumNetworkPolicy", "agentweaver", "extra", "u2", "1", "{}", widerWithDeny),
            ],
        };

        Assert.True(SystemOnlyPolicySetEvaluator.Evaluate(widerInventory, ceiling).IsSafe);
        Assert.Throws<PlatformPolicyProofException>(() =>
            SystemOnlyPolicySetEvaluator.EvaluateForReceipt(widerInventory, ceiling));
    }

    [Fact]
    public async Task TwoCallMtlsPeersEnforceCertificateIdentityAndBlockAuthorizationHeader()
    {
        using var certs = new PlatformPolicySourceTlsServerFixture();
        using var clientCerts = new PlatformPolicySourceClientCertificateFixture();
        using var workerCert = System.Security.Cryptography.X509Certificates.X509CertificateLoader.LoadPkcs12(
            clientCerts.Client.Export(System.Security.Cryptography.X509Certificates.X509ContentType.Pkcs12), null);
        using var wrongCert = System.Security.Cryptography.X509Certificates.X509CertificateLoader.LoadPkcs12(
            clientCerts.RemoteMcpIdentity.Export(System.Security.Cryptography.X509Certificates.X509ContentType.Pkcs12), null);
        var readerCalls = 0;
        var writerCalls = 0;
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = [] });
        builder.WebHost.ConfigureKestrel(kestrel =>
        {
            kestrel.Listen(IPAddress.Loopback, 0, listen => listen.UseHttps(certs.ProjectsServer, https =>
            {
                https.ClientCertificateMode = ClientCertificateMode.RequireCertificate;
                https.ClientCertificateValidation = (_, _, _) => true;
            }));
        });
        await using var app = builder.Build();
        var workerPin = workerCert.Thumbprint;
        app.MapPlatformPolicyReaderPeer(
            new FakeReaderPeer(() => Interlocked.Increment(ref readerCalls)),
            ctx => string.Equals(ctx.Connection.ClientCertificate?.Thumbprint, workerPin, StringComparison.OrdinalIgnoreCase));
        app.MapPlatformPolicyWriterPeer(
            new FakeWriterPeer(() => Interlocked.Increment(ref writerCalls)),
            ctx => string.Equals(ctx.Connection.ClientCertificate?.Thumbprint, workerPin, StringComparison.OrdinalIgnoreCase));
        await app.StartAsync();

        try
        {
            var address = Assert.Single(app.Services.GetRequiredService<IServer>()
                .Features.Get<IServerAddressesFeature>()!.Addresses);
            var uri = new UriBuilder("https", "localhost", new Uri(address).Port).Uri;

            using var workerHandler = new HttpClientHandler();
            workerHandler.ClientCertificates.Add(workerCert);
            workerHandler.ServerCertificateCustomValidationCallback = (_, _, _, _) => true;
            using var workerClient = new HttpClient(workerHandler) { BaseAddress = uri };

            var readerPeer = new HttpPlatformPolicyReaderPeer(workerClient);
            var writerPeer = new HttpPlatformPolicyWriterPeer(workerClient);

            var evidence = await readerPeer.ReadEvidenceAsync(
                new PlatformPolicyReadEvidenceRequest(
                    "cluster",
                    new KubernetesPlatformPolicyCapture("agentweaver", "ns-1", 1, Hash("g"), Hash("p"), "v1", "c1", Hash("c")),
                    CiliumPlatformEgressProvider.PolicyName),
                CancellationToken.None);
            Assert.Equal("ns-1", evidence.Inventory.NamespaceUid);
            Assert.Equal(1, readerCalls);

            var applied = await writerPeer.ApplySavedOperationAsync(
                new PlatformPolicyApplySavedOperationRequest(
                    PlatformPolicySavedOperationKind.ReservedUpdate,
                    "t1", "agentweaver", CiliumPlatformEgressProvider.PolicyName, null, null, null),
                CancellationToken.None);
            Assert.True(applied.Applied);
            Assert.Equal(1, writerCalls);

            var handoffConflict = await writerPeer.ApplySavedOperationAsync(
                new PlatformPolicyApplySavedOperationRequest(
                    PlatformPolicySavedOperationKind.AbortMarker,
                    "t1", "agentweaver", CiliumPlatformEgressProvider.PolicyName,
                    null, null,
                    new PlatformPolicyAbortHandoffRecord(
                        Guid.NewGuid(), Guid.NewGuid(), "t1", "cluster", "agentweaver", "ns-1",
                        1, Hash("guard"), Hash("profile"), Guid.NewGuid(), "uid-1", "10",
                        Hash("pre"), Hash("old"), "marker", 1, "Pending", null, null)),
                CancellationToken.None);
            Assert.False(handoffConflict.Applied);
            Assert.Equal("kubernetes_conflict", handoffConflict.ErrorCode);
            Assert.Equal(2, writerCalls);

            // Worker sending an Authorization header is rejected 403.
            using var badReq = new HttpRequestMessage(HttpMethod.Post, PlatformPolicyPeerEndpoints.ReadEvidencePath)
            {
                Content = new StringContent("{}", Encoding.UTF8, "application/json"),
            };
            badReq.Headers.TryAddWithoutValidation("Authorization", "Bearer leaked-token");
            using var badResp = await workerClient.SendAsync(badReq);
            Assert.Equal(HttpStatusCode.Forbidden, badResp.StatusCode);

            // Wrong peer certificate is rejected 403.
            using var wrongHandler = new HttpClientHandler();
            wrongHandler.ClientCertificates.Add(wrongCert);
            wrongHandler.ServerCertificateCustomValidationCallback = (_, _, _, _) => true;
            using var wrongClient = new HttpClient(wrongHandler) { BaseAddress = uri };
            using var wrongResp = await wrongClient.PostAsync(
                PlatformPolicyPeerEndpoints.ApplySavedOperationPath,
                new StringContent("{}", Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.Forbidden, wrongResp.StatusCode);
        }
        finally
        {
            await app.StopAsync();
        }
    }

    [Fact]
    public void DocumentGuardPreservesMetadataAndRejectsDroppedOwnerReferences()
    {
        var raw = JsonDocument.Parse("""
            {
              "apiVersion": "cilium.io/v2",
              "kind": "CiliumNetworkPolicy",
              "metadata": {
                "name": "agenthost-platform-egress",
                "namespace": "agentweaver",
                "uid": "uid-1",
                "resourceVersion": "10",
                "generation": 3,
                "ownerReferences": [{ "apiVersion": "v1", "kind": "Namespace", "name": "agentweaver", "uid": "ns-uid" }],
                "finalizers": ["agentweaver.io/protect"],
                "annotations": { "custom.io/keep": "yes" }
              },
              "extraRoot": { "keep": true },
              "spec": {
                "endpointSelector": { "matchLabels": { "agentweaver.io/workload": "agenthost" } },
                "egress": []
              }
            }
            """).RootElement.Clone();

        var doc = JsonSerializer.Deserialize<CiliumNetworkPolicyDocument>(
            raw.GetRawText(), KubernetesCiliumPolicyResourceStore.WireJsonOptions)!;
        var rendered = doc with
        {
            Metadata = doc.Metadata with
            {
                Annotations = doc.Metadata.Annotations.SetItems(
                [
                    new KeyValuePair<string, string>(CiliumPlatformEgressProvider.GenerationAnnotation, "4"),
                    new KeyValuePair<string, string>(CiliumPlatformEgressProvider.SourceEpochAnnotation, "2"),
                    new KeyValuePair<string, string>(CiliumPlatformEgressProvider.IntentHashAnnotation, Hash("intent")),
                    new KeyValuePair<string, string>(CiliumPlatformEgressProvider.SourceHashAnnotation, Hash("source")),
                ]),
            },
            Spec = new CiliumPolicySpec(
                new CiliumEndpointSelector(ImmutableDictionary<string, string>.Empty.Add("agentweaver.io/workload", "agenthost")),
                ImmutableArray<CiliumEgressRuleDocument>.Empty),
        };

        var guarded = PlatformPolicyDocumentGuard.SerializeAndGuardReservedRequest(
            raw, rendered, 4, 2, Hash("intent"), Hash("source"), KubernetesCiliumPolicyResourceStore.WireJsonOptions);

        using var outDoc = JsonDocument.Parse(guarded.ValidatedBytes);
        var outMeta = outDoc.RootElement.GetProperty("metadata");
        Assert.Equal("agentweaver.io/protect", outMeta.GetProperty("finalizers")[0].GetString());
        Assert.Equal("Namespace", outMeta.GetProperty("ownerReferences")[0].GetProperty("kind").GetString());
        Assert.Equal("yes", outMeta.GetProperty("annotations").GetProperty("custom.io/keep").GetString());
        Assert.True(outDoc.RootElement.GetProperty("extraRoot").GetProperty("keep").GetBoolean());

        // Dropping an annotation or mismatching intent triggers policy_readback_mismatch.
        var badRendered = rendered with
        {
            Metadata = rendered.Metadata with
            {
                Annotations = rendered.Metadata.Annotations.Remove("custom.io/keep"),
            },
        };
        var mismatch = Assert.Throws<PlatformPolicyProofException>(() =>
            PlatformPolicyDocumentGuard.SerializeAndGuardReservedRequest(
                raw, badRendered, 4, 2, Hash("intent"), Hash("source"), KubernetesCiliumPolicyResourceStore.WireJsonOptions));
        Assert.Equal("policy_readback_mismatch", mismatch.Code);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AbortHandoffConvergesForBothMarkerWinsAndOldWriteWinsWithMetadataPreserved(bool markerWins)
    {
        var store = new PlatformPolicyProofStore(fixture.DataSource, TimeProvider.System);
        var targetId = "handoff-" + Guid.NewGuid().ToString("N");
        var physical = "cluster-" + Guid.NewGuid().ToString("N");
        var nsUid = "ns-uid-" + Guid.NewGuid().ToString("N");
        var prepId = Guid.NewGuid();
        var freezeId = Guid.NewGuid();
        var baselineJson = $$"""
            {
              "apiVersion": "cilium.io/v2",
              "kind": "CiliumNetworkPolicy",
              "metadata": {
                "name": "agenthost-platform-egress",
                "namespace": "agentweaver",
                "uid": "uid-handoff-1",
                "resourceVersion": "50",
                "generation": 2,
                "ownerReferences": [{ "apiVersion": "v1", "kind": "Namespace", "name": "agentweaver", "uid": "{{nsUid}}" }],
                "finalizers": ["agentweaver.io/finalizer"],
                "annotations": { "existing.io/tag": "v1" }
              },
              "extraField": "preserved",
              "spec": {
                "endpointSelector": { "matchLabels": { "agentweaver.io/workload": "agenthost" } },
                "egress": []
              }
            }
            """;
        using var baselineDoc = JsonDocument.Parse(baselineJson);
        var rawBaseline = baselineDoc.RootElement.Clone();

        var (attestation, publicKey) = CreateAttestation(
            physical, "agentweaver", nsUid, 1, Hash("guard"), Hash("profile"));
        var freeze = await store.FreezeOperationAsync(new PlatformPolicyFreezeRequest(
            freezeId,
            prepId,
            1,
            "canonical",
            1,
            Hash("artifact-a"),
            [
                new PlatformPolicyFreezeTargetInput(
                    targetId, physical, "agentweaver", nsUid, 1, Hash("guard"), Hash("profile"),
                    "uid-handoff-1", "50", 2, 0, Guid.NewGuid().ToString("N"),
                    PlatformEgressPolicy.Create(1, PlatformEgressMode.Allowlist, [new PlatformEgressDestination("api.openai.com", 443)], Hash("artifact-a")),
                    attestation, publicKey),
            ]),
            CancellationToken.None);

        var claim = Assert.Single(freeze.Claims);
        var doc = JsonSerializer.Deserialize<CiliumNetworkPolicyDocument>(
            rawBaseline.GetRawText(), KubernetesCiliumPolicyResourceStore.WireJsonOptions)!;
        var rendered = doc with
        {
            Metadata = doc.Metadata with
            {
                Annotations = doc.Metadata.Annotations.SetItems(
                [
                    new KeyValuePair<string, string>(CiliumPlatformEgressProvider.GenerationAnnotation, claim.Reservation.Generation.ToString()),
                    new KeyValuePair<string, string>(CiliumPlatformEgressProvider.SourceEpochAnnotation, claim.Reservation.SourceEpoch.ToString()),
                    new KeyValuePair<string, string>(CiliumPlatformEgressProvider.IntentHashAnnotation, claim.Reservation.Policy.IntentHash),
                    new KeyValuePair<string, string>(CiliumPlatformEgressProvider.SourceHashAnnotation, claim.Reservation.Policy.SourceHash),
                ]),
            },
            Spec = new CiliumPolicySpec(
                new CiliumEndpointSelector(ImmutableDictionary<string, string>.Empty.Add("agentweaver.io/workload", "agenthost")),
                [new CiliumEgressRuleDocument(ToFqDns: [new CiliumFqdnSelector(MatchName: "api.openai.com")])]),
        };

        var guarded = PlatformPolicyDocumentGuard.SerializeAndGuardReservedRequest(
            rawBaseline, rendered, claim.Reservation.Generation, claim.Reservation.SourceEpoch,
            claim.Reservation.Policy.IntentHash, claim.Reservation.Policy.SourceHash,
            KubernetesCiliumPolicyResourceStore.WireJsonOptions);

        var holdId = Guid.NewGuid();
        await store.AcquireHoldAsync(new PlatformPolicyProofHoldRequest(
            holdId, targetId, physical, "agentweaver", nsUid, 1, Hash("guard"), Hash("profile"),
            1, prepId.ToString("D"), claim.Reservation.ReservationId), CancellationToken.None);
        await store.PinReservedPayloadAsync(
            freezeId, targetId, holdId, guarded.PreWriteDigest, guarded.ExpectedRequestDigest,
            guarded.ExpectedOldWriteReadbackDigest, CancellationToken.None);

        var handoffs = await store.AbortFreezeAsync(freezeId, CancellationToken.None);
        var handoff = Assert.Single(handoffs);
        Assert.Equal("Pending", handoff.State);

        // Replacement freeze is blocked while handoff is Pending.
        var blocked = await Assert.ThrowsAsync<PlatformPolicyProofException>(() => store.FreezeOperationAsync(
            new PlatformPolicyFreezeRequest(
                Guid.NewGuid(), Guid.NewGuid(), 1, "canonical", 1, Hash("artifact-b"),
                [
                    new PlatformPolicyFreezeTargetInput(
                        targetId, physical, "agentweaver", nsUid, 1, Hash("guard"), Hash("profile"),
                        "uid-handoff-1", "51", 2, 0, Guid.NewGuid().ToString("N"),
                        PlatformEgressPolicy.Create(1, PlatformEgressMode.Allowlist, [new PlatformEgressDestination("api.openai.com", 443)], Hash("artifact-b")),
                        attestation, publicKey),
                ]),
            CancellationToken.None));
        Assert.Equal("policy_fence_conflict", blocked.Code);

        var currentObject = JsonNode.Parse(baselineJson)!.AsObject();
        if (!markerWins)
        {
            // Simulate old guarded PUT winning before marker arrives.
            currentObject = JsonNode.Parse(Encoding.UTF8.GetString(guarded.ValidatedBytes))!.AsObject();
            currentObject["metadata"]!["resourceVersion"] = "51";
            currentObject["metadata"]!["generation"] = 3;
        }

        var fakeReader = new InMemoryRawReaderPeer(nsUid, () => currentObject);
        var fakeWriter = new InMemoryRawWriterPeer(bytes =>
        {
            if (markerWins)
            {
                var incoming = JsonNode.Parse(Encoding.UTF8.GetString(bytes))!.AsObject();
                Assert.Equal("50", incoming["metadata"]!["resourceVersion"]!.GetValue<string>());
                Assert.Equal("uid-handoff-1", incoming["metadata"]!["uid"]!.GetValue<string>());
                Assert.Equal("agentweaver.io/finalizer", incoming["metadata"]!["finalizers"]![0]!.GetValue<string>());
                Assert.Equal("preserved", incoming["extraField"]!.GetValue<string>());
                incoming["metadata"]!["resourceVersion"] = "51";
                currentObject = incoming;
                return new PlatformPolicyApplySavedOperationResult(true, null, null);
            }
            throw new CiliumPolicyException("kubernetes_conflict", "409");
        });

        var coordinator = new PlatformPolicyProofCoordinator(
            null!, null!, store, TimeProvider.System, fakeReader, fakeWriter);
        var converged = await coordinator.ReconcileAbortHandoffAsync(handoff, CancellationToken.None);
        Assert.Equal("Converged", converged.State);
        Assert.Equal(markerWins ? "MarkerApplied" : "OldWriteApplied", converged.Outcome);
        Assert.Equal("51", converged.ObservedResourceVersion);

        // Replacement freeze for the same proposed revision N+1 now succeeds with strictly newer epoch and generation.
        var replacement = await store.FreezeOperationAsync(new PlatformPolicyFreezeRequest(
            Guid.NewGuid(), Guid.NewGuid(), 1, "canonical", 1, Hash("artifact-b"),
            [
                new PlatformPolicyFreezeTargetInput(
                    targetId, physical, "agentweaver", nsUid, 1, Hash("guard"), Hash("profile"),
                    "uid-handoff-1", "51", 3, claim.Reservation.SourceEpoch, Guid.NewGuid().ToString("N"),
                    PlatformEgressPolicy.Create(1, PlatformEgressMode.Allowlist, [new PlatformEgressDestination("api.openai.com", 443)], Hash("artifact-b")),
                    attestation, publicKey),
            ]),
            CancellationToken.None);
        Assert.True(replacement.SourceEpoch > freeze.SourceEpoch);
        Assert.True(replacement.Claims[0].Reservation.Generation > claim.Reservation.Generation);
        var firstAbort = await store.AbortFreezeAsync(replacement.FreezeId, CancellationToken.None);
        var repeatAbort = await store.AbortFreezeAsync(replacement.FreezeId, CancellationToken.None);
        Assert.Equal(firstAbort.Length, repeatAbort.Length);
    }

    [Fact]
    public async Task ProveAsyncBindsHoldToActiveClaimRecoversPutBeforeReceiptAndClearsConvergedAbortMarker()
    {
        var store = new PlatformPolicyProofStore(fixture.DataSource, TimeProvider.System);
        var targetId = "v6-e2e-" + Guid.NewGuid().ToString("N");
        var physical = "cluster-" + Guid.NewGuid().ToString("N");
        var nsUid = "ns-uid-" + Guid.NewGuid().ToString("N");
        var (attestation, publicKey) = CreateAttestation(
            physical, "agentweaver", nsUid, 1, Hash("guard"), Hash("profile"));

        var ceiling = SystemOnlyPolicyCeiling.Create([new PlatformEgressDestination("api.openai.com", 443)]);
        var provider = new CiliumPlatformEgressProvider(
            new StubPolicyStore(),
            new CiliumEgressProviderOptions("agentweaver", new Version(1, 0), 1, "test",
                ImmutableDictionary<string, ImmutableDictionary<string, string>>.Empty),
            new CiliumPlatformEgressOptions("agentweaver", ExactHostVerifiedForKata: true, []),
            TimeProvider.System);

        var currentPolicyJson = JsonNode.Parse($$"""
            {
              "apiVersion": "cilium.io/v2",
              "kind": "CiliumNetworkPolicy",
              "metadata": {
                "name": "agenthost-platform-egress",
                "namespace": "agentweaver",
                "uid": "uid-e2e-1",
                "resourceVersion": "10",
                "generation": 1
              },
              "spec": {
                "endpointSelector": { "matchLabels": { "agentweaver.io/workload": "agenthost" } },
                "egress": []
              }
            }
            """)!.AsObject();

        // 1. Freeze 1 -> ProveAsync fails on PUT after pinning, then Abort -> MarkerApplied.
        var prep1 = Guid.NewGuid();
        var freeze1 = await store.FreezeOperationAsync(new PlatformPolicyFreezeRequest(
            Guid.NewGuid(), prep1, 1, "canonical", 1, Hash("art-1"),
            [
                new PlatformPolicyFreezeTargetInput(
                    targetId, physical, "agentweaver", nsUid, 1, Hash("guard"), Hash("profile"),
                    "uid-e2e-1", "10", 1, 0, Guid.NewGuid().ToString("N"),
                    PlatformEgressPolicy.Create(1, PlatformEgressMode.Allowlist,
                        [new PlatformEgressDestination("api.openai.com", 443)], Hash("art-1")),
                    attestation, publicKey),
            ]),
            CancellationToken.None);
        var claim1 = Assert.Single(freeze1.Claims);
        var hold1 = Guid.NewGuid();

        var failWriter = new StubDynamicWriterPeer(_ =>
            new PlatformPolicyApplySavedOperationResult(false, null, "kubernetes_conflict"));
        var reader1 = new InMemoryFullReaderPeer(physical, nsUid, () => currentPolicyJson);
        var coord1 = new PlatformPolicyProofCoordinator(
            null!, provider, store, TimeProvider.System, reader1, failWriter);

        // Conflicting reservation ID is rejected by AcquireProofHoldAsync.
        var badHold = await Assert.ThrowsAsync<PlatformPolicyProofException>(() =>
            coord1.ProveAsync(
                new PlatformPolicyProofPreparation(
                    prep1.ToString("D"), 1, "canonical", 1, Hash("art-1"),
                    PlatformEgressAcsCompiler.CompilerVersion,
                    [new PlatformEgressDestination("api.openai.com", 443)]),
                new PlatformPolicyProofFrozenTarget(
                    hold1, targetId, physical, "agentweaver", nsUid, 1, Hash("guard"), Hash("profile")),
                claim1.Reservation with { ReservationId = Guid.NewGuid() },
                CancellationToken.None));
        Assert.Equal("policy_fence_conflict", badHold.Code);

        // Real ProveAsync binds hold1 on active claim and pins digests before PUT fails.
        await Assert.ThrowsAsync<PlatformPolicyProofException>(() =>
            coord1.ProveAsync(
                new PlatformPolicyProofPreparation(
                    prep1.ToString("D"), 1, "canonical", 1, Hash("art-1"),
                    PlatformEgressAcsCompiler.CompilerVersion,
                    [new PlatformEgressDestination("api.openai.com", 443)]),
                new PlatformPolicyProofFrozenTarget(
                    hold1, targetId, physical, "agentweaver", nsUid, 1, Hash("guard"), Hash("profile")),
                claim1.Reservation,
                CancellationToken.None));

        var pinned = await store.ReadPinnedPayloadDigestsAsync(targetId, hold1, CancellationToken.None);
        Assert.NotNull(pinned);

        var handoffs = await store.AbortFreezeAsync(freeze1.FreezeId, CancellationToken.None);
        var handoff = Assert.Single(handoffs);
        var markerWriter = new StubDynamicWriterPeer(req =>
        {
            using var currentDoc = JsonDocument.Parse(currentPolicyJson.ToJsonString());
            var markerBytes = PlatformPolicyDocumentGuard.BuildAndGuardAbortMarkerPut(
                currentDoc.RootElement, req.AbortHandoff!.Namespace, req.PolicyName,
                req.AbortHandoff.ObjectUid, req.AbortHandoff.SavedResourceVersion,
                req.AbortHandoff.HandoffMarkerValue);
            var incoming = JsonNode.Parse(Encoding.UTF8.GetString(markerBytes))!.AsObject();
            incoming["metadata"]!["resourceVersion"] = "11";
            currentPolicyJson = incoming;
            return new PlatformPolicyApplySavedOperationResult(true, null, null);
        });
        var coordMarker = new PlatformPolicyProofCoordinator(
            null!, provider, store, TimeProvider.System, reader1, markerWriter);
        var converged = await coordMarker.ReconcileAbortHandoffAsync(handoff, CancellationToken.None);
        Assert.Equal("MarkerApplied", converged.Outcome);
        Assert.True(currentPolicyJson["metadata"]!["annotations"]!.AsObject()
            .ContainsKey(PlatformPolicyDocumentGuard.AbortHandoffAnnotation));

        // 2. Replacement Freeze 2 -> ProveAsync clears abort marker, simulates lost PUT response before receipt,
        //    then second ProveAsync recovers from reader evidence without issuing another PUT.
        var prep2 = Guid.NewGuid();
        var freeze2 = await store.FreezeOperationAsync(new PlatformPolicyFreezeRequest(
            Guid.NewGuid(), prep2, 1, "canonical", 1, Hash("art-2"),
            [
                new PlatformPolicyFreezeTargetInput(
                    targetId, physical, "agentweaver", nsUid, 1, Hash("guard"), Hash("profile"),
                    "uid-e2e-1", "11", 1, claim1.Reservation.SourceEpoch, Guid.NewGuid().ToString("N"),
                    PlatformEgressPolicy.Create(1, PlatformEgressMode.Allowlist,
                        [new PlatformEgressDestination("api.openai.com", 443)], Hash("art-2")),
                    attestation, publicKey),
            ]),
            CancellationToken.None);
        var claim2 = Assert.Single(freeze2.Claims);
        var hold2 = Guid.NewGuid();
        var putCalls = 0;
        var putAppliedWriter = new StubDynamicWriterPeer(req =>
        {
            Interlocked.Increment(ref putCalls);
            var incoming = JsonNode.Parse(Encoding.UTF8.GetString(req.GuardedPayloadBytes!))!.AsObject();
            Assert.False(incoming["metadata"]!["annotations"]!.AsObject()
                .ContainsKey(PlatformPolicyDocumentGuard.AbortHandoffAnnotation));
            incoming["metadata"]!["resourceVersion"] = "12";
            incoming["metadata"]!["generation"] = 2;
            currentPolicyJson = incoming;
            // Simulate lost response / failure before receipt persistence on first call.
            throw new HttpRequestException("simulated lost response");
        });
        var failingReadOnceReader = new FailAfterWriteReaderPeer(physical, nsUid, () => currentPolicyJson, () => putCalls > 0);
        var coord2 = new PlatformPolicyProofCoordinator(
            null!, provider, store, TimeProvider.System, failingReadOnceReader, putAppliedWriter);
        var prep2Model = new PlatformPolicyProofPreparation(
            prep2.ToString("D"), 1, "canonical", 1, Hash("art-2"),
            PlatformEgressAcsCompiler.CompilerVersion,
            [new PlatformEgressDestination("api.openai.com", 443)]);
        var target2Model = new PlatformPolicyProofFrozenTarget(
            hold2, targetId, physical, "agentweaver", nsUid, 1, Hash("guard"), Hash("profile"));

        await Assert.ThrowsAsync<HttpRequestException>(() =>
            coord2.ProveAsync(prep2Model, target2Model, claim2.Reservation, CancellationToken.None));
        Assert.Equal(1, putCalls);

        // Restarted ProveAsync sees the already-applied PUT and persists receipt without calling writer again.
        var coord2Restart = new PlatformPolicyProofCoordinator(
            null!, provider, store, TimeProvider.System,
            new InMemoryFullReaderPeer(physical, nsUid, () => currentPolicyJson),
            new StubDynamicWriterPeer(_ => throw new InvalidOperationException("Writer must not be called on recovery.")));
        var receipt = await coord2Restart.ProveAsync(
            prep2Model, target2Model, claim2.Reservation, CancellationToken.None);
        Assert.Equal("12", receipt.PostWriteResourceVersion);
        Assert.False(receipt.Replayed);
        Assert.Equal(1, putCalls);

        var handoffs2 = await store.AbortFreezeAsync(freeze2.FreezeId, CancellationToken.None);
        var handoff2 = Assert.Single(handoffs2);
        await store.RecordHandoffConvergenceAsync(
            handoff2.HandoffId, handoff2.AbortGeneration, handoff2.ReservationId,
            handoff2.SealEpoch, "12", "OldWriteApplied", CancellationToken.None);
    }

    [Fact]
    public async Task WriterPeerRequiresDurablePinnedClaimAndDurableAbortHandoff()
    {
        var store = new PlatformPolicyProofStore(fixture.DataSource, TimeProvider.System);
        var targetId = "v6-writer-" + Guid.NewGuid().ToString("N");
        var physical = "cluster-" + Guid.NewGuid().ToString("N");
        var nsUid = "ns-uid-" + Guid.NewGuid().ToString("N");
        var (attestation, publicKey) = CreateAttestation(
            physical, "agentweaver", nsUid, 1, Hash("guard"), Hash("profile"));

        var freeze = await store.FreezeOperationAsync(new PlatformPolicyFreezeRequest(
            Guid.NewGuid(), Guid.NewGuid(), 1, "canonical", 1, Hash("art"),
            [
                new PlatformPolicyFreezeTargetInput(
                    targetId, physical, "agentweaver", nsUid, 1, Hash("guard"), Hash("profile"),
                    "uid-w-1", "10", 1, 0, Guid.NewGuid().ToString("N"),
                    PlatformEgressPolicy.Create(1, PlatformEgressMode.Allowlist,
                        [new PlatformEgressDestination("api.openai.com", 443)], Hash("art")),
                    attestation, publicKey),
            ]),
            CancellationToken.None);
        var claim = Assert.Single(freeze.Claims);

        var k8sStub = new StubKubernetesHttpHandler();
        using var http = new HttpClient(k8sStub) { BaseAddress = new Uri("https://k8s.local/") };
        var rawStore = new KubernetesCiliumPolicyResourceStore(http);
        var provider = new CiliumPlatformEgressProvider(
            rawStore,
            new CiliumEgressProviderOptions("agentweaver", new Version(1, 0), 1, "test",
                ImmutableDictionary<string, ImmutableDictionary<string, string>>.Empty),
            new CiliumPlatformEgressOptions("agentweaver", ExactHostVerifiedForKata: true, []),
            TimeProvider.System,
            new PlatformEgressApplyReservationStore(fixture.DataSource, TimeProvider.System));
        var writerPeer = new LocalPlatformPolicyWriterPeer(provider, rawStore, proofStore: store);

        // Unpinned claim (even with valid latest reservation) is rejected.
        var unpinned = await writerPeer.ApplySavedOperationAsync(
            new PlatformPolicyApplySavedOperationRequest(
                PlatformPolicySavedOperationKind.ReservedUpdate,
                targetId, "agentweaver", CiliumPlatformEgressProvider.PolicyName,
                claim.Reservation, "{}"u8.ToArray(), null),
            CancellationToken.None);
        Assert.False(unpinned.Applied);
        Assert.Equal("policy_fence_conflict", unpinned.ErrorCode);

        // Missing durable abort handoff is rejected without touching Kubernetes.
        var missingHandoff = await writerPeer.ApplySavedOperationAsync(
            new PlatformPolicyApplySavedOperationRequest(
                PlatformPolicySavedOperationKind.AbortMarker,
                targetId, "agentweaver", CiliumPlatformEgressProvider.PolicyName,
                null, null,
                new PlatformPolicyAbortHandoffRecord(
                    Guid.NewGuid(), freeze.FreezeId, targetId, physical, "agentweaver", nsUid,
                    1, Hash("guard"), Hash("profile"), claim.Reservation.ReservationId,
                    "uid-w-1", "10", Hash("pre"), Hash("old"), "marker", 1, "Pending", null, null)),
            CancellationToken.None);
        Assert.False(missingHandoff.Applied);
        Assert.Equal("policy_fence_conflict", missingHandoff.ErrorCode);

        await store.AbortFreezeAsync(freeze.FreezeId, CancellationToken.None);
    }

    [Fact]
    public async Task WriterPeerRejectsAbsentOrEmptyGuardedPayloadBytesWithoutReachingKubernetes()
    {
        var store = new PlatformPolicyProofStore(fixture.DataSource, TimeProvider.System);
        var targetId = "v6-no-bytes-" + Guid.NewGuid().ToString("N");
        var physical = "cluster-" + Guid.NewGuid().ToString("N");
        var nsUid = "ns-uid-" + Guid.NewGuid().ToString("N");
        var (attestation, publicKey) = CreateAttestation(
            physical, "agentweaver", nsUid, 1, Hash("guard"), Hash("profile"));

        var freeze = await store.FreezeOperationAsync(new PlatformPolicyFreezeRequest(
            Guid.NewGuid(), Guid.NewGuid(), 1, "canonical", 1, Hash("art"),
            [
                new PlatformPolicyFreezeTargetInput(
                    targetId, physical, "agentweaver", nsUid, 1, Hash("guard"), Hash("profile"),
                    "uid-nb-1", "10", 1, 0, Guid.NewGuid().ToString("N"),
                    PlatformEgressPolicy.Create(1, PlatformEgressMode.Allowlist,
                        [new PlatformEgressDestination("api.openai.com", 443)], Hash("art")),
                    attestation, publicKey),
            ]),
            CancellationToken.None);
        var claim = Assert.Single(freeze.Claims);

        var k8sStub = new StubKubernetesHttpHandler();
        using var http = new HttpClient(k8sStub) { BaseAddress = new Uri("https://k8s.local/") };
        var rawStore = new KubernetesCiliumPolicyResourceStore(http);
        var provider = new CiliumPlatformEgressProvider(
            rawStore,
            new CiliumEgressProviderOptions("agentweaver", new Version(1, 0), 1, "test",
                ImmutableDictionary<string, ImmutableDictionary<string, string>>.Empty),
            new CiliumPlatformEgressOptions("agentweaver", ExactHostVerifiedForKata: true, []),
            TimeProvider.System,
            new PlatformEgressApplyReservationStore(fixture.DataSource, TimeProvider.System));
        var writerPeer = new LocalPlatformPolicyWriterPeer(provider, rawStore, proofStore: store);

        foreach (var payload in new byte[]?[] { null, [] })
        {
            var result = await writerPeer.ApplySavedOperationAsync(
                new PlatformPolicyApplySavedOperationRequest(
                    PlatformPolicySavedOperationKind.ReservedUpdate,
                    targetId, "agentweaver", CiliumPlatformEgressProvider.PolicyName,
                    claim.Reservation, payload, null),
                CancellationToken.None);
            Assert.False(result.Applied);
            Assert.Equal("policy_readback_mismatch", result.ErrorCode);
            Assert.Equal(0, k8sStub.RequestCount);
        }

        await store.AbortFreezeAsync(freeze.FreezeId, CancellationToken.None);
    }

    [Fact]
    public async Task SecondAbortConvergesWhenPriorAbortMarkerIsPinnedBeforePut()
    {
        var store = new PlatformPolicyProofStore(fixture.DataSource, TimeProvider.System);
        var targetId = "v6-second-abort-" + Guid.NewGuid().ToString("N");
        var physical = "cluster-" + Guid.NewGuid().ToString("N");
        var nsUid = "ns-uid-" + Guid.NewGuid().ToString("N");
        var (attestation, publicKey) = CreateAttestation(
            physical, "agentweaver", nsUid, 1, Hash("guard"), Hash("profile"));

        var currentPolicy = JsonNode.Parse($$"""
            {
              "apiVersion": "cilium.io/v2",
              "kind": "CiliumNetworkPolicy",
              "metadata": {
                "name": "agenthost-platform-egress",
                "namespace": "agentweaver",
                "uid": "uid-sa-1",
                "resourceVersion": "10",
                "generation": 1,
                "annotations": { "existing.io/tag": "v1" }
              },
              "spec": {
                "endpointSelector": { "matchLabels": { "agentweaver.io/workload": "agenthost" } },
                "egress": []
              }
            }
            """)!.AsObject();

        var k8sStub = new StubKubernetesHttpHandler(request =>
        {
            if (request.Method == HttpMethod.Get)
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(currentPolicy.ToJsonString(), Encoding.UTF8, "application/json"),
                };
            if (request.Method == HttpMethod.Put)
            {
                var body = request.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
                var incoming = JsonNode.Parse(body)!.AsObject();
                var currentRv = int.Parse(currentPolicy["metadata"]!["resourceVersion"]!.GetValue<string>());
                incoming["metadata"]!["resourceVersion"] = (currentRv + 1).ToString();
                currentPolicy = incoming;
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(currentPolicy.ToJsonString(), Encoding.UTF8, "application/json"),
                };
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        using var http = new HttpClient(k8sStub) { BaseAddress = new Uri("https://k8s.local/") };
        var rawStore = new KubernetesCiliumPolicyResourceStore(http);
        var provider = new CiliumPlatformEgressProvider(
            rawStore,
            new CiliumEgressProviderOptions("agentweaver", new Version(1, 0), 1, "test",
                ImmutableDictionary<string, ImmutableDictionary<string, string>>.Empty),
            new CiliumPlatformEgressOptions("agentweaver", ExactHostVerifiedForKata: true, []),
            TimeProvider.System,
            new PlatformEgressApplyReservationStore(fixture.DataSource, TimeProvider.System));
        var readerPeer = new InMemoryRawReaderPeer(nsUid, () => currentPolicy);
        var writerPeer = new LocalPlatformPolicyWriterPeer(provider, rawStore, proofStore: store);
        var coordinator = new PlatformPolicyProofCoordinator(
            null!, provider, store, TimeProvider.System, readerPeer, writerPeer);

        // First freeze: pin and abort before PUT -> MarkerApplied (marker-1).
        var freeze1 = await store.FreezeOperationAsync(new PlatformPolicyFreezeRequest(
            Guid.NewGuid(), Guid.NewGuid(), 1, "canonical", 1, Hash("art-1"),
            [
                new PlatformPolicyFreezeTargetInput(
                    targetId, physical, "agentweaver", nsUid, 1, Hash("guard"), Hash("profile"),
                    "uid-sa-1", "10", 1, 0, Guid.NewGuid().ToString("N"),
                    PlatformEgressPolicy.Create(1, PlatformEgressMode.Allowlist,
                        [new PlatformEgressDestination("api.openai.com", 443)], Hash("art-1")),
                    attestation, publicKey),
            ]),
            CancellationToken.None);
        var claim1 = Assert.Single(freeze1.Claims);
        var hold1 = Guid.NewGuid();
        await store.AcquireHoldAsync(new PlatformPolicyProofHoldRequest(
            hold1, targetId, physical, "agentweaver", nsUid, 1, Hash("guard"), Hash("profile"),
            1, freeze1.PreparationId.ToString("D"), claim1.Reservation.ReservationId), CancellationToken.None);
        var preWrite1 = PlatformPolicyDocumentGuard.ComputePreWriteDigest(
            JsonDocument.Parse(currentPolicy.ToJsonString()).RootElement);
        await store.PinReservedPayloadAsync(
            freeze1.FreezeId, targetId, hold1, preWrite1, Hash("req-1"), Hash("old-1"), CancellationToken.None);
        var handoff1 = Assert.Single(await store.AbortFreezeAsync(freeze1.FreezeId, CancellationToken.None));
        var converged1 = await coordinator.ReconcileAbortHandoffAsync(handoff1, CancellationToken.None);
        Assert.Equal("Converged", converged1.State);
        Assert.Equal("MarkerApplied", converged1.Outcome);
        Assert.Equal("11", converged1.ObservedResourceVersion);

        // Second freeze (replacement): pin with marker-1 in baseline, abort before PUT -> MarkerApplied (marker-2).
        var freeze2 = await store.FreezeOperationAsync(new PlatformPolicyFreezeRequest(
            Guid.NewGuid(), Guid.NewGuid(), 1, "canonical", 2, Hash("art-2"),
            [
                new PlatformPolicyFreezeTargetInput(
                    targetId, physical, "agentweaver", nsUid, 1, Hash("guard"), Hash("profile"),
                    "uid-sa-1", "11", 1, claim1.Reservation.SourceEpoch, Guid.NewGuid().ToString("N"),
                    PlatformEgressPolicy.Create(1, PlatformEgressMode.Allowlist,
                        [new PlatformEgressDestination("api.openai.com", 443)], Hash("art-2")),
                    attestation, publicKey),
            ]),
            CancellationToken.None);
        var claim2 = Assert.Single(freeze2.Claims);
        var hold2 = Guid.NewGuid();
        await store.AcquireHoldAsync(new PlatformPolicyProofHoldRequest(
            hold2, targetId, physical, "agentweaver", nsUid, 1, Hash("guard"), Hash("profile"),
            1, freeze2.PreparationId.ToString("D"), claim2.Reservation.ReservationId), CancellationToken.None);
        var preWrite2 = PlatformPolicyDocumentGuard.ComputePreWriteDigest(
            JsonDocument.Parse(currentPolicy.ToJsonString()).RootElement);
        await store.PinReservedPayloadAsync(
            freeze2.FreezeId, targetId, hold2, preWrite2, Hash("req-2"), Hash("old-2"), CancellationToken.None);
        var handoff2 = Assert.Single(await store.AbortFreezeAsync(freeze2.FreezeId, CancellationToken.None));
        var converged2 = await coordinator.ReconcileAbortHandoffAsync(handoff2, CancellationToken.None);
        Assert.Equal("Converged", converged2.State);
        Assert.Equal("MarkerApplied", converged2.Outcome);
        Assert.Equal("12", converged2.ObservedResourceVersion);
        Assert.Equal(handoff2.HandoffMarkerValue,
            currentPolicy["metadata"]!["annotations"]![PlatformPolicyDocumentGuard.AbortHandoffAnnotation]!.GetValue<string>());
    }

    [Fact]
    public void PeerCompositionDefaultsExactHostVerifiedForKataToFalse()
    {
        var tokenDir = Path.Combine(Directory.GetCurrentDirectory(), ".peer-comp", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tokenDir);
        var caPath = Path.Combine(tokenDir, "ca.crt");
        var tokenPath = Path.Combine(tokenDir, "token");
        File.WriteAllText(caPath, "ca");
        File.WriteAllText(tokenPath, "tok");
        try
        {
            using var rsa = RSA.Create(2048);
            var req = new System.Security.Cryptography.X509Certificates.CertificateRequest(
                "CN=PlatformPolicyWorker", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            req.CertificateExtensions.Add(new System.Security.Cryptography.X509Certificates.X509EnhancedKeyUsageExtension(
                new OidCollection { new("1.3.6.1.5.5.7.3.1"), new("1.3.6.1.5.5.7.3.2") }, false));
            using var cert = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
            var pemCert = cert.ExportCertificatePem();
            var pemKey = rsa.ExportPkcs8PrivateKeyPem();
            var certPath = Path.Combine(tokenDir, "tls.crt");
            var keyPath = Path.Combine(tokenDir, "tls.key");
            File.WriteAllText(certPath, pemCert);
            File.WriteAllText(keyPath, pemKey);

            var certPin = Convert.ToHexString(SHA256.HashData(cert.RawData)).ToLowerInvariant();
            var localPrincipal = Guid.NewGuid().ToString("D");
            var readerPrincipal = Guid.NewGuid().ToString("D");
            var writerPrincipal = Guid.NewGuid().ToString("D");

            var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = [] });
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Environment:PlatformPolicyProof:Role"] = "Worker",
                ["Environment:PlatformPolicyProof:ServiceAccountTokenFile"] = tokenPath,
                ["Environment:PlatformPolicyProof:ReaderTls:LocalServiceName"] = "PlatformPolicyWorker",
                ["Environment:PlatformPolicyProof:ReaderTls:LocalServicePrincipalId"] = localPrincipal,
                ["Environment:PlatformPolicyProof:ReaderTls:LocalCertificatePemPath"] = certPath,
                ["Environment:PlatformPolicyProof:ReaderTls:LocalPrivateKeyPemPath"] = keyPath,
                ["Environment:PlatformPolicyProof:ReaderTls:LocalCertificateSha256"] = certPin,
                ["Environment:PlatformPolicyProof:ReaderTls:ListenerPort"] = "8444",
                ["Environment:PlatformPolicyProof:ReaderTls:PeerServiceName"] = "PlatformPolicyReader",
                ["Environment:PlatformPolicyProof:ReaderTls:PeerServicePrincipalId"] = readerPrincipal,
                ["Environment:PlatformPolicyProof:ReaderTls:PeerOwnerAddress"] = "https://127.0.0.1:8444/",
                ["Environment:PlatformPolicyProof:ReaderTls:PeerCertificateSha256Pins:0"] = certPin,
                ["Environment:PlatformPolicyProof:WriterTls:LocalServiceName"] = "PlatformPolicyWorker",
                ["Environment:PlatformPolicyProof:WriterTls:LocalServicePrincipalId"] = localPrincipal,
                ["Environment:PlatformPolicyProof:WriterTls:LocalCertificatePemPath"] = certPath,
                ["Environment:PlatformPolicyProof:WriterTls:LocalPrivateKeyPemPath"] = keyPath,
                ["Environment:PlatformPolicyProof:WriterTls:LocalCertificateSha256"] = certPin,
                ["Environment:PlatformPolicyProof:WriterTls:ListenerPort"] = "8445",
                ["Environment:PlatformPolicyProof:WriterTls:PeerServiceName"] = "PlatformPolicyWriter",
                ["Environment:PlatformPolicyProof:WriterTls:PeerServicePrincipalId"] = writerPrincipal,
                ["Environment:PlatformPolicyProof:WriterTls:PeerOwnerAddress"] = "https://127.0.0.1:8445/",
                ["Environment:PlatformPolicyProof:WriterTls:PeerCertificateSha256Pins:0"] = certPin,
            });
            builder.Services.AddSingleton(TimeProvider.System);
            builder.Services.AddSingleton(NpgsqlDataSource.Create("Host=localhost;Database=unused"));

            var topology = PlatformPolicyPeerComposition.Configure(
                builder,
                new Uri("https://127.0.0.1:6443"),
                tokenPath,
                caPath,
                new CiliumEgressProviderOptions("agentweaver", new Version(1, 0), 1, "test",
                    ImmutableDictionary<string, ImmutableDictionary<string, string>>.Empty),
                new CiliumPlatformEgressOptions("agentweaver", ExactHostVerifiedForKata: false, []));

            Assert.Equal("Worker", topology?.Role);
            builder.Services.AddSingleton<IPlatformPolicyReaderPeer>(new FakeReaderPeer(() => { }));
            builder.Services.AddSingleton<IPlatformPolicyWriterPeer>(new FakeWriterPeer(() => { }));
            using var provider = builder.Services.BuildServiceProvider();
            var coordinator = provider.GetRequiredService<PlatformPolicyProofCoordinator>();
            var coordinatorField = typeof(PlatformPolicyProofCoordinator).GetField(
                "provider", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            Assert.NotNull(coordinatorField);
            var ciliumProvider = (CiliumPlatformEgressProvider)coordinatorField!.GetValue(coordinator)!;
            Assert.DoesNotContain(
                PlatformEgressCapabilities.ExactHost,
                ciliumProvider.Descriptor.AdvertisedCapabilities);
        }
        finally
        {
            Directory.Delete(tokenDir, recursive: true);
        }
    }

    [Fact]
    public async Task Schema19DowngradeRejectsPendingAbortHandoffAndPreservesState()
    {
        var isolatedFixture = new EnvironmentPostgresFixture();
        await isolatedFixture.InitializeAsync();
        try
        {
            var store = new PlatformPolicyProofStore(isolatedFixture.DataSource, TimeProvider.System);
            var targetId = "v6-downgrade-" + Guid.NewGuid().ToString("N");
            var physical = "cluster-" + Guid.NewGuid().ToString("N");
            var nsUid = "ns-uid-" + Guid.NewGuid().ToString("N");
            var (attestation, publicKey) = CreateAttestation(
                physical, "agentweaver", nsUid, 1, Hash("guard"), Hash("profile"));

            var freeze = await store.FreezeOperationAsync(new PlatformPolicyFreezeRequest(
                Guid.NewGuid(), Guid.NewGuid(), 1, "canonical", 1, Hash("art"),
                [
                    new PlatformPolicyFreezeTargetInput(
                        targetId, physical, "agentweaver", nsUid, 1, Hash("guard"), Hash("profile"),
                        "uid-dg-1", "10", 1, 0, Guid.NewGuid().ToString("N"),
                        PlatformEgressPolicy.Create(1, PlatformEgressMode.Allowlist,
                            [new PlatformEgressDestination("api.openai.com", 443)], Hash("art")),
                        attestation, publicKey),
                ]),
                CancellationToken.None);
            var claim = Assert.Single(freeze.Claims);
            var holdId = Guid.NewGuid();
            await store.AcquireHoldAsync(new PlatformPolicyProofHoldRequest(
                holdId, targetId, physical, "agentweaver", nsUid, 1, Hash("guard"), Hash("profile"),
                1, freeze.PreparationId.ToString("D"), claim.Reservation.ReservationId), CancellationToken.None);
            await store.PinReservedPayloadAsync(
                freeze.FreezeId, targetId, holdId, Hash("pre"), Hash("req"), Hash("old"), CancellationToken.None);
            var handoff = Assert.Single(await store.AbortFreezeAsync(freeze.FreezeId, CancellationToken.None));

            var dbOptions = new DbContextOptionsBuilder<EnvironmentDbContext>()
                .UseNpgsql(isolatedFixture.DataSource, npgsql => npgsql.MigrationsHistoryTable(
                    "__ef_migrations_history", EnvironmentDbContext.Schema))
                .Options;
            await using var context = new EnvironmentDbContext(dbOptions);
            var migrator = context.GetService<IMigrator>();

            var downgradeBlocked = await Assert.ThrowsAnyAsync<Exception>(() =>
                migrator.MigrateAsync("20261125000200_AddPlatformEgressDestinationsAndHostRequests"));
            var pgBlocked = downgradeBlocked as PostgresException
                ?? downgradeBlocked.InnerException as PostgresException;
            Assert.NotNull(pgBlocked);
            Assert.Equal("55000", pgBlocked!.SqlState);

            await using (var checkCmd = isolatedFixture.DataSource.CreateCommand(
                "SELECT count(*) FROM environment.platform_policy_abort_handoffs WHERE handoff_id = @id AND state = 'Pending'"))
            {
                checkCmd.Parameters.AddWithValue("id", handoff.HandoffId);
                Assert.Equal(1L, (long)(await checkCmd.ExecuteScalarAsync())!);
            }

            await store.RecordHandoffConvergenceAsync(
                handoff.HandoffId, handoff.AbortGeneration, handoff.ReservationId,
                handoff.SealEpoch, "11", "MarkerApplied", CancellationToken.None);
            await migrator.MigrateAsync("20261125000200_AddPlatformEgressDestinationsAndHostRequests");
        }
        finally
        {
            await isolatedFixture.DisposeAsync();
        }
    }

    private sealed class FakeReaderPeer(Action onCall) : IPlatformPolicyReaderPeer
    {
        public Task<PlatformPolicyReadEvidenceResult> ReadEvidenceAsync(
            PlatformPolicyReadEvidenceRequest request, CancellationToken cancellationToken)
        {
            onCall();
            var inv = new KubernetesPlatformPolicyInventory(
                request.PhysicalTarget, request.Capture.Namespace, request.Capture.NamespaceUid,
                "1", "1", "1", [], Hash("s"));
            var rec = new KubernetesPlatformPolicyRecord(
                "cilium.io/v2", "CiliumNetworkPolicy", request.Capture.Namespace, request.PolicyName,
                "uid-1", "1", "{}", JsonDocument.Parse("{}").RootElement.Clone());
            return Task.FromResult(new PlatformPolicyReadEvidenceResult(inv, rec));
        }

        public Task<PlatformPolicyReadNamedResult> ReadNamedRawAsync(
            PlatformPolicyReadNamedRequest request, CancellationToken cancellationToken) =>
            Task.FromResult(new PlatformPolicyReadNamedResult(request.ExpectedNamespaceUid, null));
    }

    private sealed class FakeWriterPeer(Action onCall) : IPlatformPolicyWriterPeer
    {
        public Task<PlatformPolicyApplySavedOperationResult> ApplySavedOperationAsync(
            PlatformPolicyApplySavedOperationRequest request, CancellationToken cancellationToken)
        {
            onCall();
            if (request.Kind == PlatformPolicySavedOperationKind.AbortMarker)
                return Task.FromResult(new PlatformPolicyApplySavedOperationResult(
                    false, null, "kubernetes_conflict"));
            return Task.FromResult(new PlatformPolicyApplySavedOperationResult(true, null, null));
        }
    }

    private sealed class InMemoryRawReaderPeer(string nsUid, Func<JsonObject> getCurrent) : IPlatformPolicyReaderPeer
    {
        public Task<PlatformPolicyReadEvidenceResult> ReadEvidenceAsync(
            PlatformPolicyReadEvidenceRequest request, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<PlatformPolicyReadNamedResult> ReadNamedRawAsync(
            PlatformPolicyReadNamedRequest request, CancellationToken cancellationToken)
        {
            var node = getCurrent();
            using var doc = JsonDocument.Parse(node.ToJsonString());
            var root = doc.RootElement.Clone();
            var meta = root.GetProperty("metadata");
            var rec = new KubernetesPlatformPolicyRecord(
                root.GetProperty("apiVersion").GetString()!,
                root.GetProperty("kind").GetString()!,
                meta.GetProperty("namespace").GetString()!,
                meta.GetProperty("name").GetString()!,
                meta.GetProperty("uid").GetString()!,
                meta.GetProperty("resourceVersion").GetString()!,
                PlatformPolicyDocumentGuard.CanonicalJson(root),
                root);
            return Task.FromResult(new PlatformPolicyReadNamedResult(nsUid, rec));
        }
    }

    private sealed class InMemoryRawWriterPeer(Func<byte[], PlatformPolicyApplySavedOperationResult> onPut) : IPlatformPolicyWriterPeer
    {
        public Task<PlatformPolicyApplySavedOperationResult> ApplySavedOperationAsync(
            PlatformPolicyApplySavedOperationRequest request, CancellationToken cancellationToken)
        {
            var raw = request.AbortHandoff!;
            var current = JsonDocument.Parse(
                JsonDocument.Parse("""{"apiVersion":"cilium.io/v2","kind":"CiliumNetworkPolicy"}""").RootElement.GetRawText());
            var markerBytes = PlatformPolicyDocumentGuard.BuildAndGuardAbortMarkerPut(
                GetCurrentForMarker(request), raw.Namespace, request.PolicyName,
                raw.ObjectUid, raw.SavedResourceVersion, raw.HandoffMarkerValue);
            return Task.FromResult(onPut(markerBytes));
        }

        private static JsonElement GetCurrentForMarker(PlatformPolicyApplySavedOperationRequest request)
        {
            var h = request.AbortHandoff!;
            return JsonDocument.Parse($$"""
                {
                  "apiVersion": "cilium.io/v2",
                  "kind": "CiliumNetworkPolicy",
                  "metadata": {
                    "name": "agenthost-platform-egress",
                    "namespace": "agentweaver",
                    "uid": "{{h.ObjectUid}}",
                    "resourceVersion": "{{h.SavedResourceVersion}}",
                    "generation": 2,
                    "ownerReferences": [{ "apiVersion": "v1", "kind": "Namespace", "name": "agentweaver", "uid": "{{h.NamespaceUid}}" }],
                    "finalizers": ["agentweaver.io/finalizer"],
                    "annotations": { "existing.io/tag": "v1" }
                  },
                  "extraField": "preserved",
                  "spec": {
                    "endpointSelector": { "matchLabels": { "agentweaver.io/workload": "agenthost" } },
                    "egress": []
                  }
                }
                """).RootElement.Clone();
        }
    }

    private sealed class StubPolicyStore : ICiliumPolicyResourceStore
    {
        public Task<CiliumNetworkPolicyDocument?> GetAsync(string @namespace, string name, CancellationToken cancellationToken) =>
            Task.FromResult<CiliumNetworkPolicyDocument?>(null);
        public Task<CiliumNetworkPolicyDocument> CreateAsync(CiliumNetworkPolicyDocument policy, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
        public Task<CiliumNetworkPolicyDocument> ReplaceAsync(CiliumNetworkPolicyDocument policy, string expectedResourceVersion, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
        public Task<CiliumNetworkPolicyDocument> ReplaceAsync(CiliumNetworkPolicyDocument policy, string expectedUid, string expectedResourceVersion, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
        public Task DeleteAsync(string @namespace, string name, string expectedResourceVersion, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    private sealed class StubDynamicWriterPeer(
        Func<PlatformPolicyApplySavedOperationRequest, PlatformPolicyApplySavedOperationResult> handler) : IPlatformPolicyWriterPeer
    {
        public Task<PlatformPolicyApplySavedOperationResult> ApplySavedOperationAsync(
            PlatformPolicyApplySavedOperationRequest request, CancellationToken cancellationToken) =>
            Task.FromResult(handler(request));
    }

    private sealed class InMemoryFullReaderPeer(string physical, string nsUid, Func<JsonObject> getCurrent) : IPlatformPolicyReaderPeer
    {
        public Task<PlatformPolicyReadEvidenceResult> ReadEvidenceAsync(
            PlatformPolicyReadEvidenceRequest request, CancellationToken cancellationToken)
        {
            var node = getCurrent();
            using var doc = JsonDocument.Parse(node.ToJsonString());
            var root = doc.RootElement.Clone();
            var meta = root.GetProperty("metadata");
            var rv = meta.GetProperty("resourceVersion").GetString()!;
            var rec = new KubernetesPlatformPolicyRecord(
                root.GetProperty("apiVersion").GetString()!,
                root.GetProperty("kind").GetString()!,
                meta.GetProperty("namespace").GetString()!,
                meta.GetProperty("name").GetString()!,
                meta.GetProperty("uid").GetString()!,
                rv,
                PlatformPolicyDocumentGuard.CanonicalJson(root),
                root);
            var witnessJson = JsonDocument.Parse("""
                {
                  "apiVersion": "networking.k8s.io/v1",
                  "kind": "NetworkPolicy",
                  "metadata": { "name": "default-deny-egress", "namespace": "agentweaver", "uid": "w1", "resourceVersion": "1" },
                  "spec": { "podSelector": {}, "policyTypes": ["Egress"], "egress": [] }
                }
                """).RootElement.Clone();
            var witness = new KubernetesPlatformPolicyRecord(
                "networking.k8s.io/v1", "NetworkPolicy", "agentweaver", "default-deny-egress",
                "w1", "1", PlatformPolicyDocumentGuard.CanonicalJson(witnessJson), witnessJson);
            var inv = new KubernetesPlatformPolicyInventory(
                physical, "agentweaver", nsUid, "1", rv, "1", [rec, witness], Hash("snap-" + rv));
            return Task.FromResult(new PlatformPolicyReadEvidenceResult(inv, rec));
        }

        public Task<PlatformPolicyReadNamedResult> ReadNamedRawAsync(
            PlatformPolicyReadNamedRequest request, CancellationToken cancellationToken)
        {
            var node = getCurrent();
            using var doc = JsonDocument.Parse(node.ToJsonString());
            var root = doc.RootElement.Clone();
            var meta = root.GetProperty("metadata");
            var rec = new KubernetesPlatformPolicyRecord(
                root.GetProperty("apiVersion").GetString()!,
                root.GetProperty("kind").GetString()!,
                meta.GetProperty("namespace").GetString()!,
                meta.GetProperty("name").GetString()!,
                meta.GetProperty("uid").GetString()!,
                meta.GetProperty("resourceVersion").GetString()!,
                PlatformPolicyDocumentGuard.CanonicalJson(root),
                root);
            return Task.FromResult(new PlatformPolicyReadNamedResult(nsUid, rec));
        }
    }

    private sealed class FailAfterWriteReaderPeer(
        string physical, string nsUid, Func<JsonObject> getCurrent, Func<bool> shouldFail) : IPlatformPolicyReaderPeer
    {
        private readonly InMemoryFullReaderPeer _inner = new(physical, nsUid, getCurrent);

        public Task<PlatformPolicyReadEvidenceResult> ReadEvidenceAsync(
            PlatformPolicyReadEvidenceRequest request, CancellationToken cancellationToken) =>
            shouldFail()
                ? throw new HttpRequestException("simulated read failure after PUT")
                : _inner.ReadEvidenceAsync(request, cancellationToken);

        public Task<PlatformPolicyReadNamedResult> ReadNamedRawAsync(
            PlatformPolicyReadNamedRequest request, CancellationToken cancellationToken) =>
            _inner.ReadNamedRawAsync(request, cancellationToken);
    }

    private sealed class StubKubernetesHttpHandler(
        Func<HttpRequestMessage, HttpResponseMessage>? handler = null) : HttpMessageHandler
    {
        private int _requestCount;
        public int RequestCount => Volatile.Read(ref _requestCount);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _requestCount);
            return Task.FromResult(handler is not null
                ? handler(request)
                : new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }

    [Fact]
    public async Task TargetEnrollmentLifecycleFenceAndRuntimeDirectWriteDenial()
    {
        var store = new PlatformPolicyProofStore(fixture.DataSource, TimeProvider.System);
        var suffix = Guid.NewGuid().ToString("N");
        var targetId = "enroll-target-" + suffix;
        var physical = "enroll-cluster-" + suffix;
        var nsUid = "enroll-ns-" + suffix;
        var (attestation, publicKey) = CreateAttestation(
            physical, "agentweaver", nsUid, 1, Hash("guard"), Hash("profile"));

        // Clear any prior enrolled target from other tests in shared fixture DB, if present, via maintenance SQL
        // only to verify initial uninitialized state.
        await using (var cleanupCmd = fixture.DataSource.CreateCommand(
            "DELETE FROM environment.platform_policy_enrolled_targets"))
        {
            await cleanupCmd.ExecuteNonQueryAsync();
        }

        // 1. Uninitialized registry refuses freeze.
        Assert.Null(await store.ReadEnrolledTargetAsync(CancellationToken.None));
        var uninitFreeze = await Assert.ThrowsAsync<PlatformPolicyProofException>(() =>
            store.FreezeEnrolledTargetAsync(new PlatformPolicyEnrolledFreezeRequest(
                Guid.NewGuid(), Guid.NewGuid(), 1, "canonical", 1, Hash("art-uninit"),
                "uid-1", "10", 1, 0, "res-uninit-" + suffix,
                PlatformEgressPolicy.Create(1, PlatformEgressMode.Allowlist,
                    [new PlatformEgressDestination("api.openai.com", 443)], Hash("art-uninit")),
                attestation),
                CancellationToken.None));
        Assert.Equal("policy_fence_unavailable", uninitFreeze.Code);

        long currentCoordRev;
        await using (var revCmd = fixture.DataSource.CreateCommand(
            "SELECT registry_revision FROM environment.platform_policy_coordination WHERE singleton_id = true"))
        {
            currentCoordRev = Convert.ToInt64(await revCmd.ExecuteScalarAsync());
        }

        // 2. Invalid trust pin is rejected on enrollment.
        var (_, otherPublicKey) = CreateAttestation(
            physical, "agentweaver", nsUid, 1, Hash("guard"), Hash("profile"));
        var badPin = await Assert.ThrowsAsync<PlatformPolicyProofException>(() =>
            store.EnrollTargetAsync(new PlatformPolicyTargetEnrollmentRequest(
                targetId, physical, "agentweaver", nsUid, attestation.ClusterId, currentCoordRev, 1, Hash("guard"), Hash("profile"),
                attestation, otherPublicKey, "workload-identity:t/c;pg:env-mig", "maint-operator"),
                CancellationToken.None));
        Assert.Equal("policy_fence_unavailable", badPin.Code);

        // 2b. Trusted maintenance configuration derives cluster ID, namespace UID, pin, and authenticated principal
        //     independently of operation JSON, and rejects unmapped or missing expectedRegistryRevision in operation JSON.
        var maintConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Environment:PlatformPolicyProof:Maintenance:ClusterId"] = attestation.ClusterId,
                ["Environment:PlatformPolicyProof:Maintenance:NamespaceUid"] = nsUid,
                ["Environment:PlatformPolicyProof:Maintenance:PinnedGuardPublicKeyPem"] = publicKey,
            })
            .Build();
        var maintConn = new EnvironmentPostgresConnection(
            "Host=localhost;Database=agentweaver;Username=agentweaver-id-p1-postgres-migration",
            Guid.NewGuid().ToString("D"),
            Guid.NewGuid().ToString("D"),
            Path.Combine(Directory.GetCurrentDirectory(), "token"));
        var opJson = JsonSerializer.Serialize(new PlatformPolicyTargetEnrollmentOperationInput
        {
            TargetId = targetId,
            PhysicalTarget = physical,
            Namespace = "agentweaver",
            ExpectedRegistryRevision = currentCoordRev,
            SealEpoch = 1,
            GuardDigest = Hash("guard"),
            ProfileDigest = Hash("profile"),
            Attestation = attestation,
            ActorLabel = "maint-operator",
        }, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var derivedRequest = global::Program.BuildEnrollmentRequestFromMaintenanceConfig(maintConfig, maintConn, opJson);
        Assert.Equal(nsUid, derivedRequest.NamespaceUid);
        Assert.Equal(attestation.ClusterId, derivedRequest.InstalledClusterId);
        Assert.Equal(currentCoordRev, derivedRequest.ExpectedRegistryRevision);
        Assert.Equal(publicKey, derivedRequest.PinnedGuardPublicKeyPem);
        Assert.StartsWith("workload-identity:", derivedRequest.AuthenticatedPrincipal, StringComparison.Ordinal);
        Assert.Equal("maint-operator", derivedRequest.ActorLabel);

        var missingRevJson = $$"""
            {
              "targetId": "{{targetId}}",
              "physicalTarget": "{{physical}}",
              "namespace": "agentweaver",
              "sealEpoch": 1,
              "guardDigest": "{{Hash("guard")}}",
              "profileDigest": "{{Hash("profile")}}",
              "attestation": {{JsonSerializer.Serialize(attestation, new JsonSerializerOptions(JsonSerializerDefaults.Web))}},
              "actorLabel": "maint-operator"
            }
            """;
        Assert.Throws<JsonException>(() =>
            global::Program.BuildEnrollmentRequestFromMaintenanceConfig(maintConfig, maintConn, missingRevJson));

        var untrustedJson = $$"""
            {
              "targetId": "{{targetId}}",
              "physicalTarget": "{{physical}}",
              "namespace": "agentweaver",
              "namespaceUid": "spoofed-ns",
              "expectedRegistryRevision": {{currentCoordRev}},
              "sealEpoch": 1,
              "guardDigest": "{{Hash("guard")}}",
              "profileDigest": "{{Hash("profile")}}",
              "attestation": {{JsonSerializer.Serialize(attestation, new JsonSerializerOptions(JsonSerializerDefaults.Web))}},
              "actorLabel": "maint-operator"
            }
            """;
        Assert.Throws<JsonException>(() =>
            global::Program.BuildEnrollmentRequestFromMaintenanceConfig(maintConfig, maintConn, untrustedJson));

        // 2c. Stale expected registry revision is rejected before any new enrollment write.
        var staleEnroll = await Assert.ThrowsAsync<PlatformPolicyProofException>(() =>
            store.EnrollTargetAsync(derivedRequest with { ExpectedRegistryRevision = currentCoordRev + 5 }, CancellationToken.None));
        Assert.Equal("policy_fence_conflict", staleEnroll.Code);

        // 3. Valid enrollment succeeds, records distinct principal and label, and sets registry_revision.
        var enrolled = await store.EnrollTargetAsync(derivedRequest, CancellationToken.None);
        Assert.Equal(targetId, enrolled.TargetId);
        Assert.Equal(derivedRequest.AuthenticatedPrincipal, enrolled.AuthenticatedPrincipal);
        Assert.Equal("maint-operator", enrolled.ActorLabel);
        Assert.Equal(currentCoordRev + 1, enrolled.RegistryRevision);

        // 3b. Exact same enrollment is a no-op and preserves registry_revision.
        var noopEnrolled = await store.EnrollTargetAsync(derivedRequest, CancellationToken.None);
        Assert.Equal(enrolled.RegistryRevision, noopEnrolled.RegistryRevision);

        // 4. Replacement with a different target or changed pin/epoch is refused.
        var (att2, pub2) = CreateAttestation(
            "other-" + physical, "agentweaver", "other-" + nsUid, 1, Hash("guard"), Hash("profile"));
        var secondConflict = await Assert.ThrowsAsync<PlatformPolicyProofException>(() =>
            store.EnrollTargetAsync(new PlatformPolicyTargetEnrollmentRequest(
                "other-" + targetId, "other-" + physical, "agentweaver", "other-" + nsUid, att2.ClusterId,
                enrolled.RegistryRevision, 1, Hash("guard"), Hash("profile"), att2, pub2,
                derivedRequest.AuthenticatedPrincipal, "maint-operator"),
                CancellationToken.None));
        Assert.Equal("policy_fence_conflict", secondConflict.Code);

        var (attSameTargetNewPin, pubSameTargetNewPin) = CreateAttestation(
            physical, "agentweaver", nsUid, 2, Hash("guard"), Hash("profile"));
        var sameTargetDifferentEpoch = await Assert.ThrowsAsync<PlatformPolicyProofException>(() =>
            store.EnrollTargetAsync(derivedRequest with
            {
                ExpectedRegistryRevision = enrolled.RegistryRevision,
                SealEpoch = 2,
                Attestation = attSameTargetNewPin with { ClusterId = derivedRequest.InstalledClusterId },
                PinnedGuardPublicKeyPem = pubSameTargetNewPin,
            }, CancellationToken.None));
        Assert.Equal("policy_fence_conflict", sameTargetDifferentEpoch.Code);

        // 5. Stale registry revision is rejected by FreezeEnrolledTargetAsync.
        var staleFreeze = await Assert.ThrowsAsync<PlatformPolicyProofException>(() =>
            store.FreezeEnrolledTargetAsync(new PlatformPolicyEnrolledFreezeRequest(
                Guid.NewGuid(), Guid.NewGuid(), enrolled.RegistryRevision + 99, "canonical", 1, Hash("art-stale"),
                "uid-1", "10", 1, 0, "res-stale-" + suffix,
                PlatformEgressPolicy.Create(1, PlatformEgressMode.Allowlist,
                    [new PlatformEgressDestination("api.openai.com", 443)], Hash("art-stale")),
                attestation),
                CancellationToken.None));
        Assert.Equal("policy_fence_conflict", staleFreeze.Code);

        // 6. Freeze derives target from enrolled record, replays exact match, and rejects mismatched replay.
        var freezePrepId = Guid.NewGuid();
        var freezePolicy = PlatformEgressPolicy.Create(1, PlatformEgressMode.Allowlist,
            [new PlatformEgressDestination("api.openai.com", 443)], Hash("art-enroll"));
        var freeze = await store.FreezeEnrolledTargetAsync(new PlatformPolicyEnrolledFreezeRequest(
            Guid.NewGuid(), freezePrepId, enrolled.RegistryRevision, "canonical", 1, Hash("art-enroll"),
            "uid-1", "10", 1, 0, "res-enroll-" + suffix, freezePolicy, attestation),
            CancellationToken.None);
        Assert.Equal(enrolled.RegistryRevision, freeze.RegistryRevision);
        Assert.Equal(targetId, Assert.Single(freeze.Claims).TargetId);
        Assert.False(freeze.Replayed);

        // 6b. Exact authorized prior enrollment recovers during an active freeze without advancing revision,
        //     while unauthorized principal or stale revision during freeze is rejected.
        var recoveredDuringFreeze = await store.EnrollTargetAsync(derivedRequest, CancellationToken.None);
        Assert.Equal(enrolled.RegistryRevision, recoveredDuringFreeze.RegistryRevision);

        var otherPrincipalDuringFreeze = await Assert.ThrowsAsync<PlatformPolicyProofException>(() =>
            store.EnrollTargetAsync(
                derivedRequest with { AuthenticatedPrincipal = "workload-identity:other/other;pg:other" },
                CancellationToken.None));
        Assert.Equal("policy_fence_conflict", otherPrincipalDuringFreeze.Code);

        var staleDuringFreeze = await Assert.ThrowsAsync<PlatformPolicyProofException>(() =>
            store.EnrollTargetAsync(
                derivedRequest with { ExpectedRegistryRevision = enrolled.RegistryRevision + 5 },
                CancellationToken.None));
        Assert.Equal("policy_fence_conflict", staleDuringFreeze.Code);

        var replayedFreeze = await store.FreezeEnrolledTargetAsync(new PlatformPolicyEnrolledFreezeRequest(
            Guid.NewGuid(), freezePrepId, enrolled.RegistryRevision, "canonical", 1, Hash("art-enroll"),
            "uid-1", "10", 1, 0, "res-enroll-" + suffix, freezePolicy, attestation),
            CancellationToken.None);
        Assert.True(replayedFreeze.Replayed);
        Assert.Equal(freeze.FreezeId, replayedFreeze.FreezeId);

        var mismatchedReplay = await Assert.ThrowsAsync<PlatformPolicyProofException>(() =>
            store.FreezeEnrolledTargetAsync(new PlatformPolicyEnrolledFreezeRequest(
                Guid.NewGuid(), freezePrepId, enrolled.RegistryRevision, "canonical", 1, Hash("art-enroll"),
                "uid-1", "99", 1, 0, "res-enroll-" + suffix, freezePolicy, attestation),
                CancellationToken.None));
        Assert.Equal("policy_fence_conflict", mismatchedReplay.Code);

        // 7. Withdrawal remains unavailable until a shared Sandbox start/drain fence is proved (no caller boolean authority).
        var withdrawUnavailable = await Assert.ThrowsAsync<PlatformPolicyProofException>(() =>
            store.WithdrawTargetAsync(new PlatformPolicyTargetWithdrawalRequest(
                targetId, enrolled.RegistryRevision, derivedRequest.AuthenticatedPrincipal, "maint-operator"),
                CancellationToken.None));
        Assert.Equal("policy_fence_unavailable", withdrawUnavailable.Code);

        // 8. Apply actual generated runtime grants and verify runtime role permissions:
        //    can abort active freeze (updating coordination_generation/updated_at),
        //    cannot update registry_revision on platform_policy_coordination,
        //    cannot INSERT/UPDATE/DELETE platform_policy_enrolled_targets.
        var planBytes = Agentweaver.Persistence.Postgres.PlannedRuntimeGrants.ReadEmbeddedPlan();
        var canonicalPlan = JsonSerializer.SerializeToUtf8Bytes(
            JsonDocument.Parse(planBytes).RootElement,
            new JsonSerializerOptions
            {
                Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            });
        var planSha256 = Convert.ToHexString(SHA256.HashData(canonicalPlan)).ToLowerInvariant();
        var envPlan = Agentweaver.Persistence.Postgres.PlannedRuntimeGrants.Load(
            "environment", "environment", "agentweaver-id-environment", planSha256,
            EnvironmentMigrator.SupportedVersions);

        await using (var roleConn = await fixture.DataSource.OpenConnectionAsync())
        {
            await using (var createRole = new NpgsqlCommand(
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
                """,
                roleConn))
            {
                await createRole.ExecuteNonQueryAsync();
            }

            await Agentweaver.Persistence.Postgres.PlannedRuntimeGrants.ApplyAndVerifyAsync(roleConn, envPlan);

            // Runtime role can still abort active freeze using scoped coordination column updates,
            // cannot update registry_revision, and cannot INSERT/UPDATE/DELETE enrolled targets.
            await using var roleTx = await roleConn.BeginTransactionAsync();
            await using (var setRole = new NpgsqlCommand("SET LOCAL ROLE \"agentweaver-id-environment\"", roleConn, roleTx))
                await setRole.ExecuteNonQueryAsync();

            // Abort-style update on allowed coordination columns succeeds.
            await using (var abortCoordCmd = new NpgsqlCommand(
                """
                UPDATE environment.platform_policy_coordination
                SET coordination_generation = coordination_generation + 1,
                    updated_at = clock_timestamp()
                WHERE singleton_id = true
                """,
                roleConn, roleTx))
            {
                Assert.Equal(1, await abortCoordCmd.ExecuteNonQueryAsync());
            }

            await using (var selectCmd = new NpgsqlCommand(
                "SELECT count(*) FROM environment.platform_policy_enrolled_targets", roleConn, roleTx))
            {
                Assert.Equal(1L, (long)(await selectCmd.ExecuteScalarAsync())!);
            }

            await using (var revUpdateCmd = new NpgsqlCommand(
                "UPDATE environment.platform_policy_coordination SET registry_revision = registry_revision + 1 WHERE singleton_id = true",
                roleConn, roleTx))
            {
                var revDenied = await Assert.ThrowsAsync<PostgresException>(() => revUpdateCmd.ExecuteNonQueryAsync());
                Assert.Equal("42501", revDenied.SqlState);
            }
            await roleTx.RollbackAsync();

            await using var insertTx = await roleConn.BeginTransactionAsync();
            await using (var setRole2 = new NpgsqlCommand("SET LOCAL ROLE \"agentweaver-id-environment\"", roleConn, insertTx))
                await setRole2.ExecuteNonQueryAsync();
            await using (var insertCmd = new NpgsqlCommand(
                """
                INSERT INTO environment.platform_policy_enrolled_targets
                    (singleton_id, target_id, physical_target, namespace, namespace_uid, cluster_id,
                     guard_digest, seal_epoch, profile_digest, pinned_guard_public_key_pem,
                     registry_revision, authenticated_principal, actor_label, enrolled_at)
                VALUES (true, 't', 'p', 'n', 'u', 'c', repeat('a', 64), 1, repeat('b', 64), 'k', 1, 'x', 'y', clock_timestamp())
                """,
                roleConn, insertTx))
            {
                var denied = await Assert.ThrowsAsync<PostgresException>(() => insertCmd.ExecuteNonQueryAsync());
                Assert.Equal("42501", denied.SqlState);
            }
            await insertTx.RollbackAsync();

            // Also verify AbortFreezeAsync succeeds after role verification.
            await store.AbortFreezeAsync(freeze.FreezeId, CancellationToken.None);
        }
    }
}
