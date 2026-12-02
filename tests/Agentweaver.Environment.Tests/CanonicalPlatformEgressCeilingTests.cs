using System.Collections.Immutable;
using System.Text.Json;
using Agentweaver.Abstractions;
using Agentweaver.Identity;
using Agentweaver.Policy.Acs;
using Agentweaver.Providers;
using Agentweaver.Providers.Sandbox.AgentSandbox;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Agentweaver.Environment.Tests;

public sealed class CanonicalPlatformEgressCeilingTests
{
    private const string PolicyId = "platform-default";
    private const long PolicyRevision = 3;
    private const string ProjectId = "project-a";
    private const string TenantId = "tenant-a";
    private const string EnvironmentId = "environment-a";
    private const string ProviderRevision = "cilium-options-1";

    [Fact]
    public void ClosedConfigRejectsIncompleteCanonicalPinLegacyPinAndInvalidMode()
    {
        var empty = new ConfigurationBuilder().Build();
        var disabled = CanonicalPlatformEgressCeilingOptions.Read(empty);
        Assert.False(disabled.Enabled);

        var legacyWithPin = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Environment:PlatformEgress:Mode"] = "legacy",
                ["Environment:PlatformEgress:Pin:PolicyId"] = PolicyId,
            })
            .Build();
        Assert.Throws<InvalidOperationException>(() => CanonicalPlatformEgressCeilingOptions.Read(legacyWithPin));

        var invalidMode = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Environment:PlatformEgress:Mode"] = "permissive",
            })
            .Build();
        Assert.Throws<InvalidOperationException>(() => CanonicalPlatformEgressCeilingOptions.Read(invalidMode));

        var canonicalWithoutSource = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Environment:PlatformEgress:Mode"] = "canonical",
                ["Environment:PlatformEgress:Source:Enabled"] = "false",
                ["Environment:PlatformEgress:Pin:PolicyId"] = PolicyId,
                ["Environment:PlatformEgress:Pin:Revision"] = "1",
                ["Environment:PlatformEgress:Pin:ContentSha256"] = new string('a', 64),
            })
            .Build();
        Assert.Throws<InvalidOperationException>(() => CanonicalPlatformEgressCeilingOptions.Read(canonicalWithoutSource));

        var canonicalBadHash = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Environment:PlatformEgress:Mode"] = "canonical",
                ["Environment:PlatformEgress:Source:Enabled"] = "true",
                ["Environment:PlatformEgress:Pin:PolicyId"] = PolicyId,
                ["Environment:PlatformEgress:Pin:Revision"] = "1",
                ["Environment:PlatformEgress:Pin:ContentSha256"] = "not-a-sha256",
            })
            .Build();
        Assert.Throws<InvalidOperationException>(() => CanonicalPlatformEgressCeilingOptions.Read(canonicalBadHash));

        var validCanonical = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Environment:PlatformEgress:Mode"] = "canonical",
                ["Environment:PlatformEgress:Source:Enabled"] = "true",
                ["Environment:PlatformEgress:Pin:PolicyId"] = PolicyId,
                ["Environment:PlatformEgress:Pin:Revision"] = "3",
                ["Environment:PlatformEgress:Pin:ContentSha256"] = new string('a', 64),
            })
            .Build();
        var options = CanonicalPlatformEgressCeilingOptions.Read(validCanonical);
        Assert.True(options.Enabled);
        Assert.Equal(PolicyId, options.Pin!.PolicyId);
        Assert.Equal(3, options.Pin.Revision);
    }

    [Fact]
    public void OptInCanonicalDiDoesNotRegisterSharedReconciliationOrPlatformWriter()
    {
        using var certificates = new PlatformPolicySourceClientCertificateFixture();
        var values = certificates.Configuration();
        values["Environment:PlatformEgress:Mode"] = "canonical";
        values["Environment:PlatformEgress:Pin:PolicyId"] = PolicyId;
        values["Environment:PlatformEgress:Pin:Revision"] = "3";
        values["Environment:PlatformEgress:Pin:ContentSha256"] = new string('a', 64);

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = [] });
        builder.Configuration.Sources.Clear();
        builder.Configuration.AddInMemoryCollection(values);

        Assert.True(builder.AddPlatformPolicySourceClient(new Uri("https://localhost/")));
        var ceiling = CanonicalPlatformEgressCeilingOptions.Read(builder.Configuration);
        Assert.True(ceiling.Enabled);

        Assert.Contains(builder.Services, d => d.ServiceType == typeof(IPlatformPolicySourceReader));
        Assert.Contains(builder.Services, d => d.ServiceType == typeof(ICanonicalPlatformPolicySourceReader));
        Assert.DoesNotContain(builder.Services, d =>
            d.ServiceType == typeof(IPlatformEgressPolicySource) ||
            d.ServiceType == typeof(IPlatformEgressProvider) ||
            d.ServiceType == typeof(CiliumPlatformEgressProvider) ||
            d.ServiceType == typeof(PlatformEgressReconciler) ||
            d.ServiceType == typeof(IPlatformPolicyProofOrchestrator) ||
            d.ServiceType == typeof(IHostedService));
    }

    [Fact]
    public async Task SerializedCanonicalReaderSupportsConcurrentMtlsReadsWhileSharedReaderRejectsConcurrency()
    {
        using var identityCertificates = new PlatformPolicySourceClientCertificateFixture();
        using var serverCertificates = new PlatformPolicySourceTlsServerFixture();
        await using var server = await PlatformPolicySourceClientTlsTests.ControlledProjectsServer.StartAsync(
            serverCertificates.ProjectsServer,
            identityCertificates.Client);

        var values = identityCertificates.Configuration(
            PlatformPolicySourceTlsServerFixture.Fingerprint(serverCertificates.ProjectsServer));
        values["Environment:PlatformEgress:Source:Tls:BackendCaPemPath"] = serverCertificates.BackendCaPath;
        values["Environment:PlatformEgress:Source:Tls:BackendCaSha256"] = serverCertificates.BackendCaSha256;
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        var tlsIdentity = PlatformPolicySourceClientTls.CreateIdentity(
            configuration,
            server.Address,
            TimeProvider.System);

        using var serializedReader = new SerializedCanonicalPlatformPolicySourceReader(server.Address, tlsIdentity);
        var reads = await Task.WhenAll(
            serializedReader.ReadAsync(),
            serializedReader.ReadAsync(),
            serializedReader.ReadAsync());
        Assert.All(reads, result =>
        {
            Assert.True(result.IsSuccess, result.FailureCode);
            Assert.Equal("approved", result.Observation!.AdmissionState);
            Assert.Equal(1L, result.Observation.AdmissionCheckpoint);
            Assert.Equal("receipt-1", result.Observation.ApprovalReceiptId);
        });
        Assert.Equal(3, server.RequestCount);

        // Existing shared reader keeps its single-flight rejection semantics for other callers.
        var sharedReader = new PlatformPolicySourceHttpClient(server.Address, tlsIdentity);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = Task.Run(async () =>
        {
            await gate.Task;
            return await sharedReader.ReadAsync();
        });
        var second = Task.Run(async () =>
        {
            await gate.Task;
            return await sharedReader.ReadAsync();
        });
        gate.SetResult();
        var sharedResults = await Task.WhenAll(first, second);
        Assert.Contains(sharedResults, r => r.FailureCode == "policy_source_read_in_progress" || r.FailureCode == "not_found");
    }

    [Fact]
    public async Task IndependentRunsReceiveOnlyTheirApprovedIntersectionAndRejectUnapproved()
    {
        var artifact = CreateFiniteArtifact("Allowlist", ["host-a.openai.azure.com", "host-b.openai.azure.com"]);
        var source = new SequencePolicySourceReader([SuccessResult(artifact)]);
        var ciliumStore = new EnvironmentEgressManagerTests.FakeCiliumPolicyResourceStore();
        var fence1 = new EnvironmentGenerationFence(
            new EnvironmentOwnerIdentity(TenantId, ProjectId, "run-1", "env-1"), 1);
        var fence2 = new EnvironmentGenerationFence(
            new EnvironmentOwnerIdentity(TenantId, ProjectId, "run-2", "env-2"), 1);
        var fence3 = new EnvironmentGenerationFence(
            new EnvironmentOwnerIdentity(TenantId, ProjectId, "run-3", "env-3"), 1);
        var lifecycleStore = new EnvironmentEgressManagerTests.FakeEnvironmentLifecycleStore(fence1, fence2, fence3);
        var projects = new MultiRunProjectsClient(new Dictionary<string, EffectiveNetworkPolicySelection>
        {
            ["run-1"] = CreateRunSelection("run-1", [ModelRule("host-a.openai.azure.com"), DnsTcp(), DnsUdp()]),
            ["run-2"] = CreateRunSelection("run-2", [ModelRule("host-b.openai.azure.com"), DnsTcp(), DnsUdp()]),
            ["run-3"] = CreateRunSelection("run-3", [ModelRule("host-c.openai.azure.com"), DnsTcp(), DnsUdp()]),
        });
        var manager = CreateManager(
            projects,
            ciliumStore,
            lifecycleStore,
            source,
            artifact,
            deployHosts: ["host-a.openai.azure.com", "host-b.openai.azure.com"]);

        var res1 = await manager.ApplyAndVerifyAsync(
            Caller(), new ApplyEnvironmentEgressRequest(fence1, 1, 0, "k1"), CancellationToken.None);
        var res2 = await manager.ApplyAndVerifyAsync(
            Caller(), new ApplyEnvironmentEgressRequest(fence2, 1, 0, "k2"), CancellationToken.None);
        var res3 = await manager.ApplyAndVerifyAsync(
            Caller(), new ApplyEnvironmentEgressRequest(fence3, 1, 0, "k3"), CancellationToken.None);

        Assert.False(res1.ReadyForDispatch);
        Assert.Equal("canonical_non_system_grant_unverified", res1.FailureCode);
        Assert.False(res2.ReadyForDispatch);
        Assert.Equal("canonical_non_system_grant_unverified", res2.FailureCode);
        Assert.False(res3.ReadyForDispatch);
        Assert.Equal("model_destination_outside_ceiling", res3.FailureCode);

        var selector1 = EnvironmentEgressSelector.Create("env-1", TenantId, ProjectId, "run-1", "agentweaver");
        var selector2 = EnvironmentEgressSelector.Create("env-2", TenantId, ProjectId, "run-2", "agentweaver");
        var selector3 = EnvironmentEgressSelector.Create("env-3", TenantId, ProjectId, "run-3", "agentweaver");

        Assert.Null(await ciliumStore.GetAsync("agentweaver", selector1.PolicyName, CancellationToken.None));
        Assert.Null(await ciliumStore.GetAsync("agentweaver", selector2.PolicyName, CancellationToken.None));
        Assert.Null(await ciliumStore.GetAsync("agentweaver", selector3.PolicyName, CancellationToken.None));
        Assert.Null(lifecycleStore.LastEffect);
    }

    [Fact]
    public async Task RejectsConfigOnlyHostSystemOnlyModelAndUnsupportedRules()
    {
        var artifact = CreateFiniteArtifact("Allowlist", ["host-a.openai.azure.com"]);
        var source = new SequencePolicySourceReader([SuccessResult(artifact)]);
        var ciliumStore = new EnvironmentEgressManagerTests.FakeCiliumPolicyResourceStore();
        var fence = new EnvironmentGenerationFence(
            new EnvironmentOwnerIdentity(TenantId, ProjectId, "run-1", EnvironmentId), 1);
        var fenceDns = new EnvironmentGenerationFence(new EnvironmentOwnerIdentity(TenantId, ProjectId, "run-dns", "env-dns"), 1);
        var fenceModel = new EnvironmentGenerationFence(new EnvironmentOwnerIdentity(TenantId, ProjectId, "run-model", "env-model"), 1);
        var fenceSys = new EnvironmentGenerationFence(new EnvironmentOwnerIdentity(TenantId, ProjectId, "run-sys", "env-sys"), 1);
        var fenceSc = new EnvironmentGenerationFence(new EnvironmentOwnerIdentity(TenantId, ProjectId, "run-sc", "env-sc"), 1);
        var fenceWc = new EnvironmentGenerationFence(new EnvironmentOwnerIdentity(TenantId, ProjectId, "run-wc", "env-wc"), 1);
        var lifecycleStore = new EnvironmentEgressManagerTests.FakeEnvironmentLifecycleStore(
            fence, fenceDns, fenceModel, fenceSys, fenceSc, fenceWc);

        // 1. Config-only host outside policy ceiling rejects even when run only asks for approved host.
        var configOnlyManager = CreateManager(
            new MultiRunProjectsClient(new Dictionary<string, EffectiveNetworkPolicySelection>
            {
                ["run-1"] = CreateRunSelection("run-1", [ModelRule("host-a.openai.azure.com"), DnsTcp(), DnsUdp()]),
            }),
            ciliumStore,
            lifecycleStore,
            source,
            artifact,
            deployHosts: ["host-a.openai.azure.com", "config-only.openai.azure.com"]);

        var configOnlyResult = await configOnlyManager.ApplyAndVerifyAsync(
            Caller(), new ApplyEnvironmentEgressRequest(fence, 1, 0, "k-cfg"), CancellationToken.None);
        Assert.False(configOnlyResult.ReadyForDispatch);
        Assert.Equal("deploy_model_host_outside_policy", configOnlyResult.FailureCode);

        // 2. System-only policy (empty approved + empty deploy hosts) allows DNS-only, rejects ModelEndpoint.
        var systemOnlyArtifact = CreateFiniteArtifact("Allowlist", []);
        var systemOnlySource = new SequencePolicySourceReader([SuccessResult(systemOnlyArtifact)]);
        var systemOnlyManager = CreateManager(
            new MultiRunProjectsClient(new Dictionary<string, EffectiveNetworkPolicySelection>
            {
                ["run-dns"] = CreateRunSelection("run-dns", [DnsTcp(), DnsUdp()]),
                ["run-model"] = CreateRunSelection("run-model", [ModelRule("host-a.openai.azure.com"), DnsTcp(), DnsUdp()]),
                ["run-sys"] = CreateRunSelection("run-sys", [ModelRule("api.githubcopilot.com"), DnsTcp(), DnsUdp()]),
            }),
            ciliumStore,
            lifecycleStore,
            systemOnlySource,
            systemOnlyArtifact,
            deployHosts: []);

        var dnsOk = await systemOnlyManager.ApplyAndVerifyAsync(
            Caller(),
            new ApplyEnvironmentEgressRequest(
                new EnvironmentGenerationFence(new EnvironmentOwnerIdentity(TenantId, ProjectId, "run-dns", "env-dns"), 1),
                1, 0, "k-dns"),
            CancellationToken.None);
        Assert.Null(dnsOk.FailureCode);
        Assert.True(dnsOk.ReadyForDispatch);

        var modelDenied = await systemOnlyManager.ApplyAndVerifyAsync(
            Caller(),
            new ApplyEnvironmentEgressRequest(
                new EnvironmentGenerationFence(new EnvironmentOwnerIdentity(TenantId, ProjectId, "run-model", "env-model"), 1),
                1, 0, "k-model"),
            CancellationToken.None);
        Assert.False(modelDenied.ReadyForDispatch);
        Assert.Equal("model_destination_outside_ceiling", modelDenied.FailureCode);

        var systemAsModelDenied = await systemOnlyManager.ApplyAndVerifyAsync(
            Caller(),
            new ApplyEnvironmentEgressRequest(
                new EnvironmentGenerationFence(new EnvironmentOwnerIdentity(TenantId, ProjectId, "run-sys", "env-sys"), 1),
                1, 0, "k-sys"),
            CancellationToken.None);
        Assert.False(systemAsModelDenied.ReadyForDispatch);
        Assert.Equal("model_destination_outside_ceiling", systemAsModelDenied.FailureCode);

        // 3. Unsupported rules (SourceControl, wildcard ModelEndpoint, Cidr) are rejected.
        var unsupportedManager = CreateManager(
            new MultiRunProjectsClient(new Dictionary<string, EffectiveNetworkPolicySelection>
            {
                ["run-sc"] = CreateRunSelection("run-sc", [
                    new NetworkEgressRule(NetworkEgressPurpose.SourceControl, NetworkEgressDestinationKind.Fqdn, "api.github.com", 443, EgressProtocol.Tcp),
                    DnsTcp(), DnsUdp()
                ]),
                ["run-wc"] = CreateRunSelection("run-wc", [
                    new NetworkEgressRule(NetworkEgressPurpose.ModelEndpoint, NetworkEgressDestinationKind.Fqdn, "*.openai.azure.com", 443, EgressProtocol.Tcp),
                    DnsTcp(), DnsUdp()
                ]),
            }),
            ciliumStore,
            lifecycleStore,
            source,
            artifact,
            deployHosts: ["host-a.openai.azure.com"]);

        var scDenied = await unsupportedManager.ApplyAndVerifyAsync(
            Caller(),
            new ApplyEnvironmentEgressRequest(
                new EnvironmentGenerationFence(new EnvironmentOwnerIdentity(TenantId, ProjectId, "run-sc", "env-sc"), 1),
                1, 0, "k-sc"),
            CancellationToken.None);
        Assert.False(scDenied.ReadyForDispatch);
        Assert.Equal("unsupported_egress_rule_for_ceiling", scDenied.FailureCode);

        var wcDenied = await unsupportedManager.ApplyAndVerifyAsync(
            Caller(),
            new ApplyEnvironmentEgressRequest(
                new EnvironmentGenerationFence(new EnvironmentOwnerIdentity(TenantId, ProjectId, "run-wc", "env-wc"), 1),
                1, 0, "k-wc"),
            CancellationToken.None);
        Assert.False(wcDenied.ReadyForDispatch);
        Assert.Equal("unsupported_egress_rule_for_ceiling", wcDenied.FailureCode);
    }

    [Fact]
    public async Task SourceDriftBeforeWriteAndAfterIoWithholdsReadinessAndReceipts()
    {
        var artifact = CreateFiniteArtifact("Allowlist", ["host-a.openai.azure.com"]);
        var driftedArtifact = CreateFiniteArtifact("Allowlist", ["host-b.openai.azure.com"]);
        var ciliumStore = new EnvironmentEgressManagerTests.FakeCiliumPolicyResourceStore();
        var fence = new EnvironmentGenerationFence(
            new EnvironmentOwnerIdentity(TenantId, ProjectId, "run-1", EnvironmentId), 1);
        var lifecycleStore = new EnvironmentEgressManagerTests.FakeEnvironmentLifecycleStore(fence);
        var projects = new MultiRunProjectsClient(new Dictionary<string, EffectiveNetworkPolicySelection>
        {
            ["run-1"] = CreateRunSelection("run-1", [DnsTcp(), DnsUdp()]),
        });

        // 1. Drift at write boundary (1st read succeeds, 2nd read before ApplyAsync drifts) -> no Cilium write!
        var driftBeforeWriteSource = new SequencePolicySourceReader([
            SuccessResult(artifact),
            SuccessResult(driftedArtifact, revision: PolicyRevision + 1),
        ]);
        var manager1 = CreateManager(
            projects, ciliumStore, lifecycleStore, driftBeforeWriteSource, artifact, ["host-a.openai.azure.com"]);
        var res1 = await manager1.ApplyAndVerifyAsync(
            Caller(), new ApplyEnvironmentEgressRequest(fence, 1, 0, "k-drift-write"), CancellationToken.None);
        Assert.False(res1.ReadyForDispatch);
        Assert.Equal("platform_policy_pin_mismatch", res1.FailureCode);
        var selector = EnvironmentEgressSelector.Create(EnvironmentId, TenantId, ProjectId, "run-1", "agentweaver");
        Assert.Null(await ciliumStore.GetAsync("agentweaver", selector.PolicyName, CancellationToken.None));

        // 2. Drift after provider I/O (1st & 2nd reads succeed, 3rd read after VerifyAsync drifts) ->
        //    records uncertain ReconciliationRequired effect without accepting stale Completed grant!
        var driftAfterIoSource = new SequencePolicySourceReader([
            SuccessResult(artifact),
            SuccessResult(artifact),
            SuccessResult(driftedArtifact, revision: PolicyRevision + 1),
        ]);
        var manager2 = CreateManager(
            projects, ciliumStore, lifecycleStore, driftAfterIoSource, artifact, ["host-a.openai.azure.com"]);
        var res2 = await manager2.ApplyAndVerifyAsync(
            Caller(), new ApplyEnvironmentEgressRequest(fence, 1, 0, "k-drift-io"), CancellationToken.None);
        Assert.False(res2.ReadyForDispatch);
        Assert.Null(res2.Binding);
        Assert.Equal("platform_policy_pin_mismatch", res2.FailureCode);
        Assert.NotNull(lifecycleStore.LastEffect);
        Assert.Equal(EnvironmentNetworkEffectState.ReconciliationRequired, lifecycleStore.LastEffect!.State);

        // 3. ReconcileAsync on the unresolved Apply also withholds Reconciled when source is drifted.
        var reconcileDrift = await manager2.ReconcileAsync(
            Caller(), new ReconcileEnvironmentEgressRequest(fence, lifecycleStore.LastEffect.OperationId), CancellationToken.None);
        Assert.False(reconcileDrift.ReadyForDispatch);
        Assert.Equal("platform_policy_pin_mismatch", reconcileDrift.FailureCode);
        Assert.Equal(EnvironmentNetworkEffectState.ReconciliationRequired, lifecycleStore.Effect(lifecycleStore.LastEffect.OperationId).State);

        // 4. VerifyCurrentAsync on existing matched policy with drift after I/O -> no receipt!
        var verifyDriftSource = new SequencePolicySourceReader([
            SuccessResult(artifact),
            SuccessResult(driftedArtifact, revision: PolicyRevision + 1),
        ]);
        var runBoundProjects = new MultiRunProjectsClient(
            new Dictionary<string, EffectiveNetworkPolicySelection>
            {
                ["run-1"] = CreateRunSelection("run-1", [DnsTcp(), DnsUdp()]),
            },
            boundProjectId: ProjectId,
            boundRunId: "run-1");
        // Seed a verified generation 1 in a fresh lifecycle store for VerifyCurrentAsync.
        var verifiedLifecycleStore = new EnvironmentEgressManagerTests.FakeEnvironmentLifecycleStore(fence);
        var cleanManager = CreateManager(
            runBoundProjects,
            ciliumStore,
            verifiedLifecycleStore,
            new SequencePolicySourceReader([SuccessResult(artifact)]),
            artifact,
            ["host-a.openai.azure.com"]);
        var seeded = await cleanManager.ApplyAndVerifyAsync(
            Caller(), new ApplyEnvironmentEgressRequest(fence, 1, 0, "k-seed"), CancellationToken.None);
        Assert.True(seeded.ReadyForDispatch);

        var manager3 = CreateManager(
            runBoundProjects, ciliumStore, verifiedLifecycleStore, verifyDriftSource, artifact, ["host-a.openai.azure.com"]);
        var verifyResult = await manager3.VerifyCurrentAsync(
            Caller(),
            new RuntimeEgressVerificationRequest(1, fence, 1, "signed-selection-revision-1"),
            CancellationToken.None);
        Assert.Null(verifyResult.Receipt);
        Assert.Equal(RuntimeEgressVerificationFailureCodes.SelectionChanged, verifyResult.FailureCode);
    }

    [Fact]
    public async Task AuthorizedRevokeAndRevokeReconcileSucceedWhilePolicySourceFails()
    {
        var artifact = CreateFiniteArtifact("Allowlist", ["host-a.openai.azure.com"]);
        var failingSource = new SequencePolicySourceReader([
            new PlatformPolicySourceReadResult(null, "policy_source_unavailable"),
        ]);
        var ciliumStore = new EnvironmentEgressManagerTests.FakeCiliumPolicyResourceStore();
        var fence = new EnvironmentGenerationFence(
            new EnvironmentOwnerIdentity(TenantId, ProjectId, "run-1", EnvironmentId), 1);
        var lifecycleStore = new EnvironmentEgressManagerTests.FakeEnvironmentLifecycleStore(fence);
        var projects = new MultiRunProjectsClient(new Dictionary<string, EffectiveNetworkPolicySelection>
        {
            ["run-1"] = CreateRunSelection("run-1", [ModelRule("host-a.openai.azure.com"), DnsTcp(), DnsUdp()]),
        });
        var manager = CreateManager(
            projects, ciliumStore, lifecycleStore, failingSource, artifact, ["host-a.openai.azure.com"]);

        var revokeResult = await manager.RevokeAsync(
            Caller(), new ApplyEnvironmentEgressRequest(fence, 1, 0, "k-revoke"), CancellationToken.None);
        Assert.True(revokeResult.Revoked);
        Assert.False(revokeResult.ReadyForDispatch);
        Assert.Null(revokeResult.FailureCode);

        // ReconcileAsync for an unresolved Revoke also succeeds while policy source fails.
        var selector = EnvironmentEgressSelector.Create(EnvironmentId, TenantId, ProjectId, "run-1", "agentweaver");
        var cilium = new CiliumEgressPolicyAdapter(ciliumStore, EnvironmentEgressManagerTests.Options());
        await cilium.RevokeAsync(selector, 2, 1, CancellationToken.None);
        var pendingRevoke = await lifecycleStore.ReserveNetworkEffectAsync(
            fence,
            $"{selector.Namespace}/{selector.PolicyName}",
            policyGeneration: 2,
            expectedPreviousPolicyGeneration: 1,
            EnvironmentNetworkEffectKind.Revoke,
            "k-revoke-reconcile",
            CancellationToken.None);
        await lifecycleStore.CompleteNetworkEffectAsync(
            pendingRevoke.OperationId,
            fence,
            effectMayHaveApplied: true,
            exactGenerationVerified: false,
            CancellationToken.None);
        var reconcileRevoke = await manager.ReconcileAsync(
            Caller(), new ReconcileEnvironmentEgressRequest(fence, pendingRevoke.OperationId), CancellationToken.None);
        Assert.True(reconcileRevoke.Revoked);
        Assert.Null(reconcileRevoke.FailureCode);
        Assert.Equal(EnvironmentNetworkEffectState.Reconciled, lifecycleStore.Effect(pendingRevoke.OperationId).State);
    }

    [Fact]
    public async Task CanonicalWorkloadStartRejectsUnsafePoliciesAndAllowsCleanInventory()
    {
        var artifact = CreateFiniteArtifact("Allowlist", ["host-a.openai.azure.com"]);
        var fence = new EnvironmentGenerationFence(
            new EnvironmentOwnerIdentity(TenantId, ProjectId, "run-1", EnvironmentId), 1);
        var ciliumStore = new EnvironmentEgressManagerTests.FakeCiliumPolicyResourceStore();
        var lifecycleStore = new VolumeLifecycleStore(fence);
        var sandboxOptions = new AgentSandboxOptions(
            AgentSandboxOptions.CurrentOptionsSchemaVersion,
            "sandbox-options-1",
            "agentweaver",
            "azure-files-csi",
            "ghcr.io/agentweaver/agenthost@sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
            "linux/amd64",
            1,
            "kata-vm",
            "kata-qemu",
            "500m",
            "512Mi",
            1,
            1,
            new(30, 30, 30, 30, 30, 120));
        var storageOptions = new Agentweaver.Providers.Storage.AzureFiles.AzureFilesCsiOptions(
            1, "storage-1", "agentweaver", "managed-csi", 10, 30, 250);
        var storageRegistration = Agentweaver.Providers.Storage.AzureFiles.AzureFilesCsiProviderMetadata.CreateRegistration(storageOptions);
        var sbxRegistration = AgentSandboxProviderMetadata.CreateRegistration(sandboxOptions);
        var systemOnlySelection = CreateRunSelection("run-1", [DnsTcp(), DnsUdp()]);
        systemOnlySelection = systemOnlySelection with
        {
            Providers =
            [
                .. systemOnlySelection.Providers,
                new EffectiveProviderSelection(
                    ProviderCardinality.Exclusive,
                    ProviderSeam.Storage,
                    [
                        new EffectiveProviderCandidate(
                            ProviderSeam.Storage,
                            storageRegistration.Descriptor.Id,
                            storageRegistration.Descriptor.AdapterVersion.ToString(),
                            storageRegistration.OptionsSchemaVersion,
                            storageRegistration.OptionsRevision,
                            storageRegistration.Descriptor.Hosting,
                            storageRegistration.Descriptor.AdvertisedCapabilities.ToImmutableArray(),
                            [],
                            null),
                    ]),
                new EffectiveProviderSelection(
                    ProviderCardinality.Exclusive,
                    ProviderSeam.Sandbox,
                    [
                        new EffectiveProviderCandidate(
                            ProviderSeam.Sandbox,
                            sbxRegistration.Descriptor.Id,
                            sbxRegistration.Descriptor.AdapterVersion.ToString(),
                            sbxRegistration.OptionsSchemaVersion,
                            sbxRegistration.OptionsRevision,
                            sbxRegistration.Descriptor.Hosting,
                            sbxRegistration.Descriptor.AdvertisedCapabilities.ToImmutableArray(),
                            [],
                            null),
                    ]),
            ],
        };
        var projects = new MultiRunProjectsClient(
            new Dictionary<string, EffectiveNetworkPolicySelection>
            {
                ["run-1"] = systemOnlySelection,
            },
            boundProjectId: ProjectId,
            boundRunId: "run-1");

        // Seed verified network policy generation 1 (System-only).
        var cleanManager = CreateManager(
            projects, ciliumStore, lifecycleStore,
            new SequencePolicySourceReader([SuccessResult(artifact)]),
            artifact, ["host-a.openai.azure.com"],
            CreateCleanInventory(
                ciliumStore,
                CreateExtraCiliumAllowRecord(
                    CiliumPlatformEgressProvider.PolicyName,
                    new Dictionary<string, string> { ["agentweaver.io/workload"] = "agenthost" },
                    "api.githubcopilot.com")));
        var applyResult = await cleanManager.ApplyAndVerifyAsync(
            Caller(), new ApplyEnvironmentEgressRequest(fence, 1, 0, "k-apply-clean"), CancellationToken.None);
        Assert.True(applyResult.ReadyForDispatch);

        var selection = await cleanManager.GetAuthorizedRunEnvironmentSelectionAsync(
            Caller(), fence.Owner, CancellationToken.None);

        // 1. Clean canonical inventory + matching pinned approval succeeds on VerifyNetworkForSandboxAsync.
        var cleanObs = await cleanManager.VerifyNetworkForSandboxAsync(
            Caller(), fence, selection, 1, CancellationToken.None);
        Assert.True(cleanObs.ObjectVerified);

        // 1b. Policy selecting on Sandbox provider ownership labels (managed-sandbox, sandbox-owner, sandbox-lifecycle) is caught.
        var ownerFingerprint = AgentSandboxProvider.GetOwnerFingerprint(fence.Owner);
        var ownerLabelOverlapManager = CreateManager(
            projects, ciliumStore, lifecycleStore,
            new SequencePolicySourceReader([SuccessResult(artifact)]),
            artifact, ["host-a.openai.azure.com"],
            CreateCleanInventory(
                ciliumStore,
                CreateExtraCiliumAllowRecord(
                    "rogue-sandbox-owner-egress",
                    new Dictionary<string, string>
                    {
                        ["agentweaver.dev/managed-sandbox"] = "true",
                        ["agentweaver.dev/sandbox-owner"] = ownerFingerprint,
                        ["agentweaver.dev/sandbox-lifecycle"] = "1",
                    },
                    "evil.example.com")));
        var ownerOverlapEx = await Assert.ThrowsAsync<CiliumPolicyException>(() =>
            ownerLabelOverlapManager.VerifyNetworkForSandboxAsync(
                Caller(), fence, selection, 1, CancellationToken.None));
        Assert.Equal("unexpected_overlapping_egress_policy", ownerOverlapEx.Code);

        // 1c. Widened own workload policy in listed inventory (even after cilium.VerifyAsync passes) is rejected.
        var ownSelector = EnvironmentEgressSelector.Create(
            fence.Owner.EnvironmentId, selection.TenantId, fence.Owner.ProjectId, fence.Owner.RunId,
            EnvironmentEgressManagerTests.Options().Namespace);
        var widenedOwnInventory = new CustomInventorySource([
            CreateDefaultDenyAllRecord(),
            CreateAllowDnsRecord(excludeBuildTest: true),
            CreateExtraCiliumAllowRecord(
                ownSelector.PolicyName,
                ownSelector.MatchLabels,
                "evil.example.com"),
        ]);
        var widenedOwnManager = CreateManager(
            projects, ciliumStore, lifecycleStore,
            new SequencePolicySourceReader([SuccessResult(artifact)]),
            artifact, ["host-a.openai.azure.com"],
            widenedOwnInventory);
        var widenedOwnEx = await Assert.ThrowsAsync<CiliumPolicyException>(() =>
            widenedOwnManager.VerifyNetworkForSandboxAsync(
                Caller(), fence, selection, 1, CancellationToken.None));
        Assert.Equal("policy_generation_unverified", widenedOwnEx.Code);

        // 2. Missing inventory reader fails closed (policy_inventory_unavailable).
        var noInventoryManager = CreateManager(
            projects, ciliumStore, lifecycleStore,
            new SequencePolicySourceReader([SuccessResult(artifact)]),
            artifact, ["host-a.openai.azure.com"]);
        var noInvEx = await Assert.ThrowsAsync<CiliumPolicyException>(() =>
            noInventoryManager.VerifyNetworkForSandboxAsync(
                Caller(), fence, selection, 1, CancellationToken.None));
        Assert.Equal("policy_inventory_unavailable", noInvEx.Code);

        // 3. Unexpected overlapping CiliumNetworkPolicy (e.g. agenthost-model-egress) is rejected.
        var overlappingManager = CreateManager(
            projects, ciliumStore, lifecycleStore,
            new SequencePolicySourceReader([SuccessResult(artifact)]),
            artifact, ["host-a.openai.azure.com"],
            CreateCleanInventory(
                ciliumStore,
                CreateExtraCiliumAllowRecord(
                    "agenthost-model-egress",
                    new Dictionary<string, string> { ["agentweaver.io/workload"] = "agenthost" },
                    "host-a.openai.azure.com")));
        var overlapEx = await Assert.ThrowsAsync<CiliumPolicyException>(() =>
            overlappingManager.VerifyNetworkForSandboxAsync(
                Caller(), fence, selection, 1, CancellationToken.None));
        Assert.Equal("unexpected_overlapping_egress_policy", overlapEx.Code);

        // 4. Shared agenthost-platform-egress granting a host outside SystemOnlyPolicyCeiling is rejected.
        var widenedSharedManager = CreateManager(
            projects, ciliumStore, lifecycleStore,
            new SequencePolicySourceReader([SuccessResult(artifact)]),
            artifact, ["host-a.openai.azure.com"],
            CreateCleanInventory(
                ciliumStore,
                CreateExtraCiliumAllowRecord(
                    CiliumPlatformEgressProvider.PolicyName,
                    new Dictionary<string, string> { ["agentweaver.io/workload"] = "agenthost" },
                    "host-a.openai.azure.com")));
        var widenedEx = await Assert.ThrowsAsync<CiliumPolicyException>(() =>
            widenedSharedManager.VerifyNetworkForSandboxAsync(
                Caller(), fence, selection, 1, CancellationToken.None));
        Assert.Equal("unexpected_overlapping_egress_policy", widenedEx.Code);

        // 5. Pinned approval drift fails closed before Sandbox ProvisionAsync or ReconcileAsync starts.
        var driftedManager = CreateManager(
            projects, ciliumStore, lifecycleStore,
            new SequencePolicySourceReader([SuccessResult(artifact, PolicyRevision + 1)]),
            artifact, ["host-a.openai.azure.com"],
            CreateCleanInventory(ciliumStore));
        var driftedSandboxManager = new EnvironmentSandboxManager(
            projects,
            lifecycleStore,
            new SingleLeaseStore(null),
            new EmptyListOwnedSandboxProvider(),
            sandboxOptions,
            kubernetesClient: null!,
            ciliumOptions: EnvironmentEgressManagerTests.Options(),
            CreateManager(
                projects, ciliumStore, lifecycleStore,
                new SequencePolicySourceReader([SuccessResult(artifact, PolicyRevision + 1)]),
                artifact, ["host-a.openai.azure.com"],
                CreateCleanInventory(ciliumStore)));
        var request = new SandboxProvisionApiRequest(
            "vol-1", 1, 0, "/workspace", false, 1, "k-start");
        var driftEx = await Assert.ThrowsAsync<CiliumPolicyException>(() =>
            driftedSandboxManager.ProvisionAsync(Caller(), ProjectId, "run-1", EnvironmentId, request, CancellationToken.None));
        Assert.Equal("platform_policy_pin_mismatch", driftEx.Code);

        // 6. Observe remains unblocked in canonical mode.
        var inspectManager = new EnvironmentSandboxManager(
            projects,
            lifecycleStore,
            new SingleLeaseStore(null),
            new EmptyListOwnedSandboxProvider(),
            sandboxOptions,
            kubernetesClient: null!,
            ciliumOptions: null!,
            cleanManager);
        Assert.Null(await inspectManager.InspectAsync(
            Caller(), ProjectId, "run-1", EnvironmentId, 1, CancellationToken.None));
    }

    [Fact]
    public async Task WorkerProofOrchestratorRejectsSharedProofAndAdditiveReconcileInClosedCanonicalMode()
    {
        var artifact = CreateFiniteArtifact("Allowlist", ["host-a.openai.azure.com"]);
        var source = new SequencePolicySourceReader([SuccessResult(artifact)]);
        var writerPeer = new RecordingWriterPeer();
        var ciliumOptions = EnvironmentEgressManagerTests.Options();
        var platformOptions = new CiliumPlatformEgressOptions(
            "agentweaver",
            ExactHostVerifiedForKata: true,
            AdditionalExcludedRanges: [],
            DeployTimeModelHosts: [new PlatformEgressDestination("host-a.openai.azure.com", 443)]);

        var canonicalConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Environment:PlatformEgress:Mode"] = "canonical",
                ["Environment:PlatformEgress:Source:Enabled"] = "true",
                ["Environment:PlatformEgress:Pin:PolicyId"] = PolicyId,
                ["Environment:PlatformEgress:Pin:Revision"] = PolicyRevision.ToString(),
                ["Environment:PlatformEgress:Pin:ContentSha256"] = artifact.ContentSha256,
            })
            .Build();

        var canonicalOrch = new PlatformPolicyProofOrchestrator(
            platformOptions,
            canonicalConfig,
            writerPeer: writerPeer,
            egressProvider: new CiliumPlatformEgressProvider(
                new EnvironmentEgressManagerTests.FakeCiliumPolicyResourceStore(),
                ciliumOptions,
                platformOptions,
                TimeProvider.System),
            sourceClient: source);

        var reconcileEx = await Assert.ThrowsAsync<PlatformPolicyProofException>(() =>
            canonicalOrch.ReconcileCommittedAsync(
                new PlatformPolicyReconcileTriggerRequest
                {
                    PolicyId = PolicyId,
                    Revision = PolicyRevision,
                    ContentSha256 = artifact.ContentSha256,
                },
                CancellationToken.None));
        Assert.Equal("canonical_shared_reconcile_disabled", reconcileEx.Code);

        var proveEx = await Assert.ThrowsAsync<PlatformPolicyProofException>(() =>
            canonicalOrch.ProvePreparationAsync(
                new PlatformPolicyProofTriggerRequest
                {
                    PreparationId = Guid.NewGuid(),
                    PolicyId = PolicyId,
                    NextRevision = PolicyRevision + 1,
                    Artifact = artifact,
                    IdempotencyKey = "prove-1",
                },
                CancellationToken.None));
        Assert.Equal("canonical_shared_reconcile_disabled", proveEx.Code);
        Assert.Equal(0, source.ReadCount);
        Assert.Equal(0, writerPeer.ApplyCalls);

        // Legacy mode does not trigger the canonical guard.
        var legacyConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Environment:PlatformEgress:Mode"] = "legacy",
            })
            .Build();
        var legacyOrch = new PlatformPolicyProofOrchestrator(
            platformOptions,
            legacyConfig,
            writerPeer: writerPeer,
            sourceClient: source);
        var legacyEx = await Assert.ThrowsAsync<PlatformPolicyProofException>(() =>
            legacyOrch.ReconcileCommittedAsync(
                new PlatformPolicyReconcileTriggerRequest
                {
                    PolicyId = PolicyId,
                    Revision = PolicyRevision,
                    ContentSha256 = artifact.ContentSha256,
                },
                CancellationToken.None));
        Assert.Equal("policy_fence_unavailable", legacyEx.Code);
        Assert.Equal(1, source.ReadCount);
    }

    [Fact]
    public async Task BuildTestAllowsCleanCanonicalStartAndRejectsOverlappingOrDriftedPolicies()
    {
        var artifact = CreateFiniteArtifact("Allowlist", ["host-a.openai.azure.com"]);
        var source = new SequencePolicySourceReader([SuccessResult(artifact)]);
        var ciliumStore = new EnvironmentEgressManagerTests.FakeCiliumPolicyResourceStore();
        var fence = new EnvironmentGenerationFence(
            new EnvironmentOwnerIdentity(TenantId, ProjectId, "run-1", EnvironmentId), 1);
        var lifecycleStore = new VolumeLifecycleStore(fence);
        var btSelection = CreateRunSelection("run-1", [DnsTcp(), DnsUdp()]);
        btSelection = btSelection with
        {
            Providers =
            [
                .. btSelection.Providers,
                new EffectiveProviderSelection(
                    ProviderCardinality.Exclusive,
                    ProviderSeam.Sandbox,
                    [
                        new EffectiveProviderCandidate(
                            ProviderSeam.Sandbox,
                            "agent-sandbox",
                            "1.0.0",
                            1,
                            "options-1",
                            ProviderHostingPattern.KubernetesController,
                            [SandboxCapabilities.BuildTestCommandPod],
                            [SandboxCapabilities.BuildTestCommandPod],
                            null),
                    ]),
            ],
        };
        var projects = new MultiRunProjectsClient(new Dictionary<string, EffectiveNetworkPolicySelection>
        {
            ["run-1"] = btSelection,
        });
        var egressManager = CreateManager(
            projects, ciliumStore, lifecycleStore,
            new SequencePolicySourceReader(Enumerable.Repeat(SuccessResult(artifact), 64).ToArray()),
            artifact, ["host-a.openai.azure.com"],
            CreateCleanInventory(ciliumStore));

        // Seed verified network policy generation 1 (System-only).
        var netApplied = await egressManager.ApplyAndVerifyAsync(
            Caller(), new ApplyEnvironmentEgressRequest(fence, 1, 0, "net-bt-1"), CancellationToken.None);
        Assert.True(netApplied.ReadyForDispatch);

        var profile = new SandboxBuildTestAcceptedExecutionOptions(
            "profile",
            "registry.example/build@sha256:" + new string('a', 64),
            "linux/amd64",
            ["/usr/bin/make"],
            "1",
            "512Mi",
            "1Gi",
            60,
            4096,
            1024,
            SandboxBuildTestLimits.OfflineEgressProfile,
            "registry.example/collector@sha256:" + new string('b', 64),
            "linux/amd64",
            SandboxBuildTestLimits.OutputCollectorExecutable,
            [SandboxBuildTestLimits.OutputCollectorAssembly],
            SandboxBuildTestLimits.OutputCollectorMode,
            SandboxBuildTestLimits.OutputCollectorContainerName).Validate();
        var sandboxOptions = new AgentSandboxOptions(
            AgentSandboxOptions.CurrentOptionsSchemaVersion,
            "options-1",
            "agentweaver",
            "azure-files-csi",
            "ghcr.io/agentweaver/agenthost@sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
            "linux/amd64",
            1,
            "kata-vm",
            "kata-qemu",
            "500m",
            "512Mi",
            1,
            1,
            new(30, 30, 30, 30, 30, 120))
        {
            AcceptedBuildTestProfile = profile,
        };
        var jsonOptions = new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)
        {
            Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter(System.Text.Json.JsonNamingPolicy.CamelCase) },
        };
        var serializedSandboxOptions = JsonSerializer.SerializeToElement(sandboxOptions, jsonOptions);
        var resource = new SandboxProvisionedResource(
            new ProviderResourceRef(ProviderSeam.Sandbox, "agent-sandbox", "sbx-1", 1),
            new SandboxEndpointReference(Guid.NewGuid()),
            new SandboxPlacementReference("placement-1"),
            ImmutableHashSet.Create(StringComparer.Ordinal, SandboxCapabilities.BuildTestCommandPod),
            [],
            new SandboxProviderBindingSnapshot(
                "agent-sandbox", "1.0.0", 1, "options-1",
                serializedSandboxOptions,
                JsonSerializer.SerializeToElement(new { }, jsonOptions)));
        var volume = (await lifecycleStore.GetWorkspaceVolumeAsync(fence, "vol-1", CancellationToken.None))!;
        var workspaceAttachment = new SandboxWorkspaceAttachment(
            new(
                ProjectId,
                EnvironmentId,
                "run-1",
                new WorkspaceVolumeReference(ProjectId, "vol-1", 1),
                resource.Resource,
                volume.Resource!,
                fence,
                0,
                "/workspace",
                false,
                WorkspaceVolumeAttachmentProtocol.PersistentVolumeClaim),
            JsonSerializer.SerializeToElement(new { }, jsonOptions));
        var recovery = new EnvironmentSandboxManager.SandboxProviderRecoveryIntent(
            1,
            new SandboxProvisionApiRequest("vol-1", 1, 0, "/workspace", false, 1, "k-sbx"),
            workspaceAttachment,
            ImmutableDictionary<string, string>.Empty,
            WorkspaceAttachmentTransitionRevision: 2);
        var lease = new SandboxLeaseSnapshot(
            fence,
            1,
            1,
            1,
            Guid.NewGuid(),
            SandboxLeaseState.Active,
            new SandboxLeaseProvisionIntent(
                "agent-sandbox",
                "1.0.0",
                1,
                "options-1",
                serializedSandboxOptions,
                JsonSerializer.SerializeToElement(projects.SelectionFor("run-1"), jsonOptions),
                JsonSerializer.SerializeToElement(recovery, jsonOptions)),
            resource,
            null,
            null,
            null,
            null,
            "fp-bt",
            true,
            DateTimeOffset.UtcNow)
        {
            LeaseRevision = 1,
            LeaseExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5),
        };

        var opId = Guid.NewGuid();
        var expectedBinding = new SandboxBuildTestExpectedBinding(
            fence,
            lease.OperationId,
            resource.Resource,
            1,
            new WorkspaceVolumeReference(ProjectId, "vol-1", 1),
            0,
            1)
        {
            SandboxProviderBinding = resource.ProviderBinding,
        };
        var fixture = SandboxBuildTestCommandContractTests.CreateFixture(expectedBinding, opId);
        var acceptedCommand = fixture.Command with
        {
            Outputs = [],
            WorkspaceSource = null,
        };
        acceptedCommand = acceptedCommand with { ImmutableHash = acceptedCommand.ComputeImmutableHash() };
        var btRequest = new SandboxBuildTestApiRequest(acceptedCommand.Checkpoint, expectedBinding);
        var baseReserved = SandboxBuildTestCommandContractTests.CreateSnapshot(fixture);
        var reservedOp = baseReserved with
        {
            ImmutableHash = acceptedCommand.ImmutableHash,
            RequestFingerprint = btRequest.ComputeRequestFingerprint(acceptedCommand),
            Status = SandboxBuildTestOperationStatus.Reserved,
            ExpectedCommandPolicy = baseReserved.ExpectedCommandPolicy with { PolicyUid = "pending" },
            CollectorPolicy = null,
            CurrentBinding = null,
            Pod = null,
            Output = null,
        };

        var store = new InMemoryBuildTestCommandStore(new EnvironmentSandboxBuildTestCommandState(
            acceptedCommand, reservedOp, []));
        var provider = new RecordingBuildTestProvider();
        var verifier = new FixedBuildTestVerifier(acceptedCommand);
        var manager = new EnvironmentSandboxBuildTestCommandManager(
            egressManager,
            lifecycleStore,
            new SingleLeaseStore(lease),
            store,
            verifier,
            provider,
            ciliumStore,
            TimeProvider.System,
            EnvironmentEgressManagerTests.Options());

        // Case A: Missing DoesNotExist exclusion on allow-dns-egress blocks BuildTest before pod creation or gate release.
        var leakyDnsManager = CreateManager(
            projects, ciliumStore, lifecycleStore, source, artifact, ["host-a.openai.azure.com"],
            new FakeKubernetesPolicyInventorySource(ciliumStore, [
                CreateDefaultDenyAllRecord(),
                CreateAllowDnsRecord(excludeBuildTest: false),
            ]));
        var leakyBuildTestManager = new EnvironmentSandboxBuildTestCommandManager(
            leakyDnsManager,
            lifecycleStore,
            new SingleLeaseStore(lease),
            store,
            verifier,
            provider,
            ciliumStore,
            TimeProvider.System,
            EnvironmentEgressManagerTests.Options());
        var leakyEx = await Assert.ThrowsAsync<CiliumPolicyException>(() =>
            leakyBuildTestManager.ReconcileAsync(Caller(), ProjectId, "run-1", EnvironmentId, opId, btRequest, CancellationToken.None));
        Assert.Equal("unexpected_overlapping_egress_policy", leakyEx.Code);
        Assert.Equal(0, provider.CreateGatedCalls);
        Assert.Equal(0, provider.CreateCollectorCalls);
        Assert.Equal(0, provider.ReleaseGateCalls);

        // Case B: Clean canonical inventory allows ReconcileAsync on Reserved operation to create command pod and release gate.
        var cleanRes = await manager.ReconcileAsync(
            Caller(), ProjectId, "run-1", EnvironmentId, opId, btRequest, CancellationToken.None);
        Assert.Equal(SandboxBuildTestOperationStatus.Completed, cleanRes.Operation.Status);
        Assert.Equal(1, provider.CreateGatedCalls);
        Assert.Equal(1, provider.ReleaseGateCalls);

        // Case B2: Policy selecting on buildtest-owner label blocks BuildTest before pod creation.
        var btOwnerFingerprint = AgentSandboxProvider.GetOwnerFingerprint(fence.Owner);
        var btOwnerOverlapStore = new InMemoryBuildTestCommandStore(new EnvironmentSandboxBuildTestCommandState(
            acceptedCommand, reservedOp, []));
        var btOwnerOverlapProvider = new RecordingBuildTestProvider();
        var btOwnerOverlapEgress = CreateManager(
            projects, ciliumStore, lifecycleStore,
            new SequencePolicySourceReader(Enumerable.Repeat(SuccessResult(artifact), 64).ToArray()),
            artifact, ["host-a.openai.azure.com"],
            CreateCleanInventory(
                ciliumStore,
                CreateExtraCiliumAllowRecord(
                    "rogue-bt-owner-egress",
                    new Dictionary<string, string> { ["agentweaver.dev/buildtest-owner"] = btOwnerFingerprint },
                    "evil.example.com")));
        var btOwnerOverlapManager = new EnvironmentSandboxBuildTestCommandManager(
            btOwnerOverlapEgress, lifecycleStore, new SingleLeaseStore(lease),
            btOwnerOverlapStore, verifier, btOwnerOverlapProvider, ciliumStore, TimeProvider.System,
            EnvironmentEgressManagerTests.Options());
        var btOwnerOverlapEx = await Assert.ThrowsAsync<CiliumPolicyException>(() =>
            btOwnerOverlapManager.ReconcileAsync(Caller(), ProjectId, "run-1", EnvironmentId, opId, btRequest, CancellationToken.None));
        Assert.Equal("unexpected_overlapping_egress_policy", btOwnerOverlapEx.Code);
        Assert.Equal(0, btOwnerOverlapProvider.CreateGatedCalls);
        Assert.Equal(0, btOwnerOverlapProvider.ReleaseGateCalls);

        // Case B3: Widened BuildTest own policy in listed inventory is rejected before pod creation.
        var btOwnName = AgentSandboxBuildTestPolicyNames.Command(opId);
        var widenedBtInventory = new CustomInventorySource([
            CreateDefaultDenyAllRecord(),
            CreateAllowDnsRecord(excludeBuildTest: true),
            .. ciliumStore.Resources.Values
                .Where(d => !string.Equals(d.Metadata.Name, btOwnName, StringComparison.Ordinal))
                .Select(d => CreateRecordFromJson(
                    d.ApiVersion, d.Kind, d.Metadata.Namespace, d.Metadata.Name,
                    JsonSerializer.Serialize(d, new JsonSerializerOptions(JsonSerializerDefaults.Web)
                    {
                        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
                    }))),
            CreateExtraCiliumAllowRecord(
                btOwnName,
                new Dictionary<string, string> { [SandboxBuildTestLimits.PolicyOperationLabel] = opId.ToString("N") },
                "evil.example.com"),
        ]);
        var widenedBtStore = new InMemoryBuildTestCommandStore(new EnvironmentSandboxBuildTestCommandState(
            acceptedCommand, reservedOp, []));
        var widenedBtProvider = new RecordingBuildTestProvider();
        var widenedBtEgress = CreateManager(
            projects, ciliumStore, lifecycleStore,
            new SequencePolicySourceReader(Enumerable.Repeat(SuccessResult(artifact), 64).ToArray()),
            artifact, ["host-a.openai.azure.com"],
            widenedBtInventory);
        var widenedBtManager = new EnvironmentSandboxBuildTestCommandManager(
            widenedBtEgress, lifecycleStore, new SingleLeaseStore(lease),
            widenedBtStore, verifier, widenedBtProvider, ciliumStore, TimeProvider.System,
            EnvironmentEgressManagerTests.Options());
        var widenedBtEx = await Assert.ThrowsAsync<EnvironmentLifecycleException>(() =>
            widenedBtManager.ReconcileAsync(Caller(), ProjectId, "run-1", EnvironmentId, opId, btRequest, CancellationToken.None));
        Assert.Equal("buildtest_policy_mismatch", widenedBtEx.Code);
        Assert.Equal(0, widenedBtProvider.CreateGatedCalls);
        Assert.Equal(0, widenedBtProvider.ReleaseGateCalls);

        // Case C: ReconcileAsync on an already-started Running operation still observes and completes.
        var baseSnapshot = SandboxBuildTestCommandContractTests.CreateSnapshot(fixture);
        var cmdPod = baseSnapshot.Pod!;
        provider.ExistingCommandPod = cmdPod;
        var runningOp = baseSnapshot with
        {
            ImmutableHash = acceptedCommand.ImmutableHash,
            RequestFingerprint = btRequest.ComputeRequestFingerprint(acceptedCommand),
            Status = SandboxBuildTestOperationStatus.Running,
            ExpectedCommandPolicy = store.Current.Operation.ExpectedCommandPolicy,
            CollectorPolicy = null,
            CollectorPod = null,
        };
        store.Current = new EnvironmentSandboxBuildTestCommandState(
            acceptedCommand,
            runningOp,
            [
                "command-policy:create",
                "command-pod:create",
                "command-pod:gate-released",
            ]);
        var observedResult = await manager.ReconcileAsync(
            Caller(), ProjectId, "run-1", EnvironmentId, opId, btRequest, CancellationToken.None);
        Assert.Equal(SandboxBuildTestOperationStatus.Completed, observedResult.Operation.Status);
        Assert.True(provider.ObserveCalls > 0);
        Assert.Equal(1, provider.CreateGatedCalls);
        Assert.Equal(0, provider.CreateCollectorCalls);
        Assert.Equal(1, provider.ReleaseGateCalls);

        // Case D: BuildTest with output collector creates and releases both pods on clean inventory, and blocks collector pod on overlapping collector policy.
        var collectorOpId = Guid.NewGuid();
        var collectorFixture = SandboxBuildTestCommandContractTests.CreateFixture(expectedBinding, collectorOpId);
        var collectorCommand = collectorFixture.Command;
        var collectorBtRequest = new SandboxBuildTestApiRequest(collectorCommand.Checkpoint, expectedBinding);
        var collectorReserved = SandboxBuildTestCommandContractTests.CreateSnapshot(collectorFixture) with
        {
            ImmutableHash = collectorCommand.ImmutableHash,
            RequestFingerprint = collectorBtRequest.ComputeRequestFingerprint(collectorCommand),
            Status = SandboxBuildTestOperationStatus.Reserved,
            ExpectedCommandPolicy = SandboxBuildTestCommandContractTests.CreateSnapshot(collectorFixture).ExpectedCommandPolicy with { PolicyUid = "pending" },
            CollectorPolicy = SandboxBuildTestCommandContractTests.CreateSnapshot(collectorFixture).CollectorPolicy! with { PolicyUid = "pending" },
            CurrentBinding = null,
            Pod = null,
            CollectorPod = null,
            Output = null,
        };
        var collectorProvider = new RecordingBuildTestProvider();
        var collectorVerifier = new FixedBuildTestVerifier(collectorCommand);

        // D1: Overlapping policy targeting collector role blocks collector pod creation after command pod succeeds.
        var collectorOverlapStore = new InMemoryBuildTestCommandStore(new EnvironmentSandboxBuildTestCommandState(
            collectorCommand, collectorReserved, []));
        var collectorOverlapEgress = CreateManager(
            projects, ciliumStore, lifecycleStore,
            new SequencePolicySourceReader(Enumerable.Repeat(SuccessResult(artifact), 64).ToArray()),
            artifact, ["host-a.openai.azure.com"],
            CreateCleanInventory(
                ciliumStore,
                CreateExtraCiliumAllowRecord(
                    "rogue-collector-egress",
                    new Dictionary<string, string> { ["agentweaver.dev/buildtest-role"] = SandboxBuildTestLimits.CollectorPolicyRole },
                    "evil.example.com")));
        var collectorOverlapManager = new EnvironmentSandboxBuildTestCommandManager(
            collectorOverlapEgress,
            lifecycleStore,
            new SingleLeaseStore(lease),
            collectorOverlapStore,
            collectorVerifier,
            collectorProvider,
            ciliumStore,
            TimeProvider.System,
            EnvironmentEgressManagerTests.Options());
        var colOverlapEx = await Assert.ThrowsAsync<CiliumPolicyException>(() =>
            collectorOverlapManager.ReconcileAsync(
                Caller(), ProjectId, "run-1", EnvironmentId, collectorOpId, collectorBtRequest, CancellationToken.None));
        Assert.Equal("unexpected_overlapping_egress_policy", colOverlapEx.Code);
        Assert.Equal(1, collectorProvider.CreateGatedCalls);
        Assert.Equal(0, collectorProvider.CreateCollectorCalls);
        Assert.Equal(1, collectorProvider.ReleaseGateCalls);

        // D2: Clean inventory allows collector pod creation and gate release.
        var cleanCollectorProvider = new RecordingBuildTestProvider();
        var cleanCollectorStore = new InMemoryBuildTestCommandStore(new EnvironmentSandboxBuildTestCommandState(
            collectorCommand, collectorReserved, []));
        var cleanCollectorManager = new EnvironmentSandboxBuildTestCommandManager(
            egressManager,
            lifecycleStore,
            new SingleLeaseStore(lease),
            cleanCollectorStore,
            collectorVerifier,
            cleanCollectorProvider,
            ciliumStore,
            TimeProvider.System,
            EnvironmentEgressManagerTests.Options());
        var collectorRes = await cleanCollectorManager.ReconcileAsync(
            Caller(), ProjectId, "run-1", EnvironmentId, collectorOpId, collectorBtRequest, CancellationToken.None);
        Assert.NotNull(collectorRes.Operation.Pod);
        Assert.NotNull(collectorRes.Operation.CollectorPod);
        Assert.Equal(1, cleanCollectorProvider.CreateGatedCalls);
        Assert.Equal(1, cleanCollectorProvider.CreateCollectorCalls);
        Assert.Equal(2, cleanCollectorProvider.ReleaseGateCalls);
    }

    [Fact]
    public async Task LegacyModePerformsNoPolicySourceReads()
    {
        var source = new SequencePolicySourceReader([
            new PlatformPolicySourceReadResult(null, "policy_source_unavailable"),
        ]);
        var ciliumStore = new EnvironmentEgressManagerTests.FakeCiliumPolicyResourceStore();
        var fence = new EnvironmentGenerationFence(
            new EnvironmentOwnerIdentity(TenantId, ProjectId, "run-1", EnvironmentId), 1);
        var lifecycleStore = new EnvironmentEgressManagerTests.FakeEnvironmentLifecycleStore(fence);
        var projects = new MultiRunProjectsClient(new Dictionary<string, EffectiveNetworkPolicySelection>
        {
            ["run-1"] = CreateRunSelection("run-1", [
                new NetworkEgressRule(NetworkEgressPurpose.SourceControl, NetworkEgressDestinationKind.Fqdn, "api.github.com", 443, EgressProtocol.Tcp),
                DnsTcp(),
                DnsUdp(),
            ]),
        });
        var manager = new EnvironmentEgressManager(
            projects,
            new CiliumEgressPolicyAdapter(ciliumStore, EnvironmentEgressManagerTests.Options()),
            EnvironmentEgressManagerTests.Options(),
            lifecycleStore,
            new CiliumPlatformEgressOptions("agentweaver", false, []),
            CanonicalPlatformEgressCeilingOptions.Disabled,
            source);

        var result = await manager.ApplyAndVerifyAsync(
            Caller(), new ApplyEnvironmentEgressRequest(fence, 1, 0, "k-legacy"), CancellationToken.None);

        Assert.True(result.ReadyForDispatch);
        Assert.Equal(0, source.ReadCount);
    }

    [Fact]
    public async Task FirstStartWorkloadRouteRejectsMissingMalformedAndMismatchedOwnerBindingsBeforeReservation()
    {
        var artifact = CreateFiniteArtifact("Allowlist", ["host-a.openai.azure.com", "host-b.openai.azure.com"]);
        var source = new SequencePolicySourceReader([SuccessResult(artifact)]);
        var ciliumStore = new EnvironmentEgressManagerTests.FakeCiliumPolicyResourceStore();
        var selection = CreateRunSelection("run-1", [ModelRule("host-a.openai.azure.com"), DnsTcp(), DnsUdp()]);
        var projects = new MultiRunProjectsClient(
            new Dictionary<string, EffectiveNetworkPolicySelection> { ["run-1"] = selection },
            boundProjectId: ProjectId,
            boundRunId: "run-1");

        var validByokBinding = CreateDirectProviderBinding("provider-a", "https://host-a.openai.azure.com");
        var validByokPin = AgentRuntime.RuntimeModelBindingsResolver.Pin(validByokBinding, "high");
        var rootBase = CreateFirstStartOwner("run-1", "session-root", isChild: false);
        var childBase = CreateFirstStartOwner("run-1", "session-child", isChild: true);

        async Task AssertRejectedBeforeReservationAsync(
            RuntimeOwnerContext owner,
            bool isChild,
            string expectedCode,
            bool expectNoSourceRead = true)
        {
            var envId = RuntimeRunStartKeys.EnvironmentId(owner);
            var fence = new EnvironmentGenerationFence(
                new EnvironmentOwnerIdentity(TenantId, ProjectId, "run-1", envId), 1);
            var lifecycleStore = new EnvironmentEgressManagerTests.FakeEnvironmentLifecycleStore(fence);
            var localSource = new SequencePolicySourceReader([SuccessResult(artifact)]);
            var localCilium = new EnvironmentEgressManagerTests.FakeCiliumPolicyResourceStore();
            var manager = CreateManager(
                projects,
                localCilium,
                lifecycleStore,
                localSource,
                artifact,
                deployHosts: ["host-a.openai.azure.com"]);
            var request = new ApplyEnvironmentEgressRequest(fence, 1, 0, $"k-{expectedCode}-{(isChild ? "child" : "root")}");

            var result = await (isChild
                ? manager.ApplyChildFirstStartAndVerifyAsync(Caller(), owner, request, CancellationToken.None)
                : manager.ApplyCoordinatorFirstStartAndVerifyAsync(Caller(), owner, request, CancellationToken.None));

            Assert.False(result.ReadyForDispatch);
            Assert.Equal(expectedCode, result.FailureCode);
            Assert.Null(lifecycleStore.LastEffect);
            Assert.Equal(0, localCilium.CreateCount);
            if (expectNoSourceRead)
                Assert.Equal(0, localSource.ReadCount);
        }

        // 1. Missing ModelSourceMode on root and child.
        await AssertRejectedBeforeReservationAsync(
            rootBase with { ModelSourceMode = null }, isChild: false, "workload_model_source_mode_missing");
        await AssertRejectedBeforeReservationAsync(
            childBase with { ModelSourceMode = null }, isChild: true, "workload_model_source_mode_missing");

        // 2. Direct BYOK missing ProviderBindingRevision (must not infer from DeployTimeModelHosts).
        await AssertRejectedBeforeReservationAsync(
            rootBase with
            {
                ModelSelectionReference = "provider-a",
                ModelSourceMode = ModelSourceMode.Byok,
                ModelBindingPin = validByokPin,
                ProviderBindingRevision = null,
            },
            isChild: false,
            "workload_model_binding_missing");

        // 3. Direct BYOK missing ModelBindingPin.
        await AssertRejectedBeforeReservationAsync(
            childBase with
            {
                ModelSelectionReference = "provider-a",
                ModelSourceMode = ModelSourceMode.Byok,
                ProviderBindingRevision = validByokBinding,
                ModelCredentialReference = validByokBinding.CredentialReference,
                ModelCredentialIdentity = validByokBinding.CredentialIdentity,
                ModelBindingPin = null,
            },
            isChild: true,
            "workload_model_pin_missing");

        // 4. Direct BYOK mismatched ModelBindingPin.
        await AssertRejectedBeforeReservationAsync(
            rootBase with
            {
                ModelSelectionReference = "provider-a",
                ModelSourceMode = ModelSourceMode.Byok,
                ProviderBindingRevision = validByokBinding,
                ModelCredentialReference = validByokBinding.CredentialReference,
                ModelCredentialIdentity = validByokBinding.CredentialIdentity,
                ModelBindingPin = validByokPin with { ConfigurationHash = new string('f', 64) },
            },
            isChild: false,
            "workload_model_pin_mismatch");

        // 5. Direct BYOK mismatched ProviderBindingRevision (ProviderId != ModelSelectionReference).
        await AssertRejectedBeforeReservationAsync(
            childBase with
            {
                ModelSelectionReference = "other-provider",
                ModelSourceMode = ModelSourceMode.Byok,
                ProviderBindingRevision = validByokBinding,
                ModelCredentialReference = validByokBinding.CredentialReference,
                ModelCredentialIdentity = validByokBinding.CredentialIdentity,
                ModelBindingPin = validByokPin,
            },
            isChild: true,
            "workload_model_binding_mismatch");

        // 6. Direct BYOK malformed BaseUrl port (non-443) and protected/reserved host.
        var badPortBinding = CreateDirectProviderBinding("provider-a", "https://host-a.openai.azure.com:8443");
        await AssertRejectedBeforeReservationAsync(
            rootBase with
            {
                ModelSelectionReference = "provider-a",
                ModelSourceMode = ModelSourceMode.Byok,
                ProviderBindingRevision = badPortBinding,
                ModelCredentialReference = badPortBinding.CredentialReference,
                ModelCredentialIdentity = badPortBinding.CredentialIdentity,
                ModelBindingPin = AgentRuntime.RuntimeModelBindingsResolver.Pin(badPortBinding, "high"),
            },
            isChild: false,
            "workload_model_destination_invalid");

        var protectedHostBinding = CreateDirectProviderBinding("provider-a", "https://myvault.vault.azure.net");
        await AssertRejectedBeforeReservationAsync(
            childBase with
            {
                ModelSelectionReference = "provider-a",
                ModelSourceMode = ModelSourceMode.Byok,
                ProviderBindingRevision = protectedHostBinding,
                ModelCredentialReference = protectedHostBinding.CredentialReference,
                ModelCredentialIdentity = protectedHostBinding.CredentialIdentity,
                ModelBindingPin = AgentRuntime.RuntimeModelBindingsResolver.Pin(protectedHostBinding, "high"),
            },
            isChild: true,
            "workload_model_destination_invalid");

        // 7. Hosted route carrying BYOK binding, and BYOK route carrying hosted connection.
        await AssertRejectedBeforeReservationAsync(
            rootBase with
            {
                ModelSourceMode = ModelSourceMode.HostedCopilot,
                ProviderBindingRevision = validByokBinding,
            },
            isChild: false,
            "workload_model_route_mismatch");
        await AssertRejectedBeforeReservationAsync(
            childBase with
            {
                ModelSelectionReference = "provider-a",
                ModelSourceMode = ModelSourceMode.Byok,
                ModelConnectionId = Guid.NewGuid(),
                ModelConnectionScope = ProjectAuthorityResourceType.Platform,
            },
            isChild: true,
            "workload_model_route_mismatch");

        // 8. Valid direct BYOK route outside DeployTimeModelHosts -> rejected before reservation.
        var hostBBinding = CreateDirectProviderBinding("provider-b", "https://host-b.openai.azure.com");
        await AssertRejectedBeforeReservationAsync(
            childBase with
            {
                ModelSelectionReference = "provider-b",
                ModelSourceMode = ModelSourceMode.Byok,
                ProviderBindingRevision = hostBBinding,
                ModelCredentialReference = hostBBinding.CredentialReference,
                ModelCredentialIdentity = hostBBinding.CredentialIdentity,
                ModelBindingPin = AgentRuntime.RuntimeModelBindingsResolver.Pin(hostBBinding, "high"),
            },
            isChild: true,
            "model_destination_outside_ceiling",
            expectNoSourceRead: false);

        // 9. Valid direct BYOK route inside policy + deploy ceiling, but missing from admitted run intent.
        var envB = RuntimeRunStartKeys.EnvironmentId(childBase with
        {
            ModelSelectionReference = "provider-b",
            ModelSourceMode = ModelSourceMode.Byok,
            ProviderBindingRevision = hostBBinding,
            ModelCredentialReference = hostBBinding.CredentialReference,
            ModelCredentialIdentity = hostBBinding.CredentialIdentity,
            ModelBindingPin = AgentRuntime.RuntimeModelBindingsResolver.Pin(hostBBinding, "high"),
        });
        var fenceB = new EnvironmentGenerationFence(
            new EnvironmentOwnerIdentity(TenantId, ProjectId, "run-1", envB), 1);
        var lifecycleB = new EnvironmentEgressManagerTests.FakeEnvironmentLifecycleStore(fenceB);
        var managerWithHostB = CreateManager(
            projects,
            ciliumStore,
            lifecycleB,
            source,
            artifact,
            deployHosts: ["host-a.openai.azure.com", "host-b.openai.azure.com"]);
        var missingFromIntent = await managerWithHostB.ApplyChildFirstStartAndVerifyAsync(
            Caller(),
            childBase with
            {
                ModelSelectionReference = "provider-b",
                ModelSourceMode = ModelSourceMode.Byok,
                ProviderBindingRevision = hostBBinding,
                ModelCredentialReference = hostBBinding.CredentialReference,
                ModelCredentialIdentity = hostBBinding.CredentialIdentity,
                ModelBindingPin = AgentRuntime.RuntimeModelBindingsResolver.Pin(hostBBinding, "high"),
            },
            new ApplyEnvironmentEgressRequest(fenceB, 1, 0, "k-missing-intent"),
            CancellationToken.None);
        Assert.False(missingFromIntent.ReadyForDispatch);
        Assert.Equal("workload_model_destination_not_admitted", missingFromIntent.FailureCode);
        Assert.Null(lifecycleB.LastEffect);
        Assert.Equal(0, ciliumStore.CreateCount);

        // 10. Rate-card admission guards: valid admission passes projection; null CostBinding or invalid pin/rate-card input fails closed.
        var validRateCardAdmission = CreateValidRateCardAdmission(validByokBinding, validByokPin);
        var validRcOwner = rootBase with
        {
            ModelSelectionReference = "provider-a",
            ModelSourceMode = ModelSourceMode.Byok,
            ProviderBindingRevision = validByokBinding,
            ModelCredentialReference = validByokBinding.CredentialReference,
            ModelCredentialIdentity = validByokBinding.CredentialIdentity,
            ModelBindingPin = validByokPin,
            RuntimeRateCardAdmission = validRateCardAdmission,
        };
        var validRcFence = new EnvironmentGenerationFence(
            new EnvironmentOwnerIdentity(TenantId, ProjectId, "run-1", RuntimeRunStartKeys.EnvironmentId(validRcOwner)), 1);
        var validRcLifecycle = new EnvironmentEgressManagerTests.FakeEnvironmentLifecycleStore(validRcFence);
        var validRcManager = CreateManager(
            projects,
            ciliumStore,
            validRcLifecycle,
            source,
            artifact,
            deployHosts: ["host-a.openai.azure.com", "host-b.openai.azure.com"]);
        var withValidRateCard = await validRcManager.ApplyCoordinatorFirstStartAndVerifyAsync(
            Caller(),
            validRcOwner,
            new ApplyEnvironmentEgressRequest(validRcFence, 1, 0, "k-valid-rc"),
            CancellationToken.None);
        Assert.False(withValidRateCard.ReadyForDispatch);
        Assert.Equal("canonical_non_system_grant_unverified", withValidRateCard.FailureCode);

        await AssertRejectedBeforeReservationAsync(
            rootBase with
            {
                ModelSelectionReference = "provider-a",
                ModelSourceMode = ModelSourceMode.Byok,
                ProviderBindingRevision = validByokBinding,
                ModelCredentialReference = validByokBinding.CredentialReference,
                ModelCredentialIdentity = validByokBinding.CredentialIdentity,
                ModelBindingPin = validByokPin,
                RuntimeRateCardAdmission = validRateCardAdmission with { CostBinding = null! },
            },
            isChild: false,
            "workload_model_binding_mismatch");

        await AssertRejectedBeforeReservationAsync(
            rootBase with
            {
                ModelSelectionReference = "provider-a",
                ModelSourceMode = ModelSourceMode.Byok,
                ProviderBindingRevision = validByokBinding,
                ModelCredentialReference = validByokBinding.CredentialReference,
                ModelCredentialIdentity = validByokBinding.CredentialIdentity,
                ModelBindingPin = validByokPin,
                RuntimeRateCardAdmission = validRateCardAdmission with
                {
                    CostBinding = validRateCardAdmission.CostBinding with
                    {
                        RateCard = validRateCardAdmission.CostBinding.RateCard! with { Unit = "EUR" },
                    },
                },
            },
            isChild: false,
            "workload_model_binding_mismatch");

        // 11. Cross-project BYOK binding and hosted pin mismatch fail closed before reservation.
        var crossProjectBinding = CreateDirectProviderBinding(
            "provider-a", "https://host-a.openai.azure.com", ModelProviderBindingScope.Project, "other-project");
        await AssertRejectedBeforeReservationAsync(
            childBase with
            {
                ModelSelectionReference = "provider-a",
                ModelSourceMode = ModelSourceMode.Byok,
                ProviderBindingRevision = crossProjectBinding,
                ModelCredentialReference = crossProjectBinding.CredentialReference,
                ModelCredentialIdentity = crossProjectBinding.CredentialIdentity,
                ModelBindingPin = AgentRuntime.RuntimeModelBindingsResolver.Pin(crossProjectBinding, "high"),
            },
            isChild: true,
            "workload_model_binding_mismatch");

        await AssertRejectedBeforeReservationAsync(
            rootBase with
            {
                ModelSourceMode = ModelSourceMode.HostedCopilot,
                ModelBindingPin = validByokPin,
            },
            isChild: false,
            "workload_model_pin_mismatch");

        // 12. Direct BYOK host outside pinned policy even when admitted in intent and in deployHosts.
        var hostCBinding = CreateDirectProviderBinding("provider-c", "https://host-c.openai.azure.com");
        var hostCOwner = childBase with
        {
            ModelSelectionReference = "provider-c",
            ModelSourceMode = ModelSourceMode.Byok,
            ProviderBindingRevision = hostCBinding,
            ModelCredentialReference = hostCBinding.CredentialReference,
            ModelCredentialIdentity = hostCBinding.CredentialIdentity,
            ModelBindingPin = AgentRuntime.RuntimeModelBindingsResolver.Pin(hostCBinding, "high"),
        };
        var hostCProjects = new MultiRunProjectsClient(
            new Dictionary<string, EffectiveNetworkPolicySelection>
            {
                ["run-1"] = CreateRunSelection("run-1", [ModelRule("host-c.openai.azure.com"), DnsTcp(), DnsUdp()]),
            },
            boundProjectId: ProjectId,
            boundRunId: "run-1");
        var fenceC = new EnvironmentGenerationFence(
            new EnvironmentOwnerIdentity(TenantId, ProjectId, "run-1", RuntimeRunStartKeys.EnvironmentId(hostCOwner)), 1);
        var lifecycleC = new EnvironmentEgressManagerTests.FakeEnvironmentLifecycleStore(fenceC);
        var managerOutsidePolicy = CreateManager(
            hostCProjects,
            ciliumStore,
            lifecycleC,
            source,
            artifact,
            deployHosts: ["host-c.openai.azure.com"]);
        var outsidePolicy = await managerOutsidePolicy.ApplyChildFirstStartAndVerifyAsync(
            Caller(),
            hostCOwner,
            new ApplyEnvironmentEgressRequest(fenceC, 1, 0, "k-outside-policy"),
            CancellationToken.None);
        Assert.False(outsidePolicy.ReadyForDispatch);
        Assert.Equal("deploy_model_host_outside_policy", outsidePolicy.FailureCode);
        Assert.Null(lifecycleC.LastEffect);
    }

    [Fact]
    public async Task FirstStartMixedRoutesAndDisjointChildrenWriteNoModelPolicyAndKeepSystemOnlyBehavior()
    {
        var artifact = CreateFiniteArtifact(
            "Allowlist",
            ["host-a.openai.azure.com", "host-b.openai.azure.com", "host-c.openai.azure.com"]);
        var source = new SequencePolicySourceReader([SuccessResult(artifact)]);
        var ciliumStore = new EnvironmentEgressManagerTests.FakeCiliumPolicyResourceStore();
        var mixedSelection = CreateRunSelection(
            "run-mixed",
            [ModelRule("host-a.openai.azure.com"), ModelRule("host-b.openai.azure.com"), DnsTcp(), DnsUdp()]);
        var systemOnlySelection = CreateRunSelection(
            "run-sys-only",
            [DnsTcp(), DnsUdp()]);
        var projects = new MultiRunProjectsClient(
            new Dictionary<string, EffectiveNetworkPolicySelection>
            {
                ["run-mixed"] = mixedSelection,
                ["run-sys-only"] = systemOnlySelection,
            },
            boundProjectId: ProjectId,
            boundRunId: "run-mixed");

        // Mixed run: hosted root + disjoint direct BYOK children.
        var hostedRoot = CreateFirstStartOwner("run-mixed", "session-root", isChild: false) with
        {
            ModelSourceMode = ModelSourceMode.HostedCopilot,
            ModelConnectionId = Guid.NewGuid(),
            ModelConnectionScope = ProjectAuthorityResourceType.Platform,
        };
        var rootFence = new EnvironmentGenerationFence(
            new EnvironmentOwnerIdentity(TenantId, ProjectId, "run-mixed", RuntimeRunStartKeys.EnvironmentId(hostedRoot)), 1);
        var rootLifecycle = new EnvironmentEgressManagerTests.FakeEnvironmentLifecycleStore(rootFence);
        var mixedManager = CreateManager(
            projects,
            ciliumStore,
            rootLifecycle,
            source,
            artifact,
            deployHosts: ["host-a.openai.azure.com", "host-b.openai.azure.com", "host-c.openai.azure.com"]);

        // Hosted root in mixed run must NOT write even System-only policy due to original intent guard.
        var rootResult = await mixedManager.ApplyCoordinatorFirstStartAndVerifyAsync(
            Caller(),
            hostedRoot,
            new ApplyEnvironmentEgressRequest(rootFence, 1, 0, "k-mixed-root"),
            CancellationToken.None);
        Assert.False(rootResult.ReadyForDispatch);
        Assert.Equal("canonical_non_system_grant_unverified", rootResult.FailureCode);
        Assert.Null(rootLifecycle.LastEffect);
        Assert.Equal(0, ciliumStore.CreateCount);

        // Disjoint direct child A and child B both validate against the admitted union and still refuse model writes.
        var bindingA = CreateDirectProviderBinding("provider-a", "https://host-a.openai.azure.com");
        var childA = CreateFirstStartOwner("run-mixed", "session-child-a", isChild: true) with
        {
            ModelSelectionReference = "provider-a",
            ModelSourceMode = ModelSourceMode.Byok,
            ProviderBindingRevision = bindingA,
            ModelCredentialReference = bindingA.CredentialReference,
            ModelCredentialIdentity = bindingA.CredentialIdentity,
            ModelBindingPin = AgentRuntime.RuntimeModelBindingsResolver.Pin(bindingA, "high"),
        };
        var fenceA = new EnvironmentGenerationFence(
            new EnvironmentOwnerIdentity(TenantId, ProjectId, "run-mixed", RuntimeRunStartKeys.EnvironmentId(childA)), 1);
        var lifecycleA = new EnvironmentEgressManagerTests.FakeEnvironmentLifecycleStore(fenceA);
        var managerA = CreateManager(
            projects, ciliumStore, lifecycleA, source, artifact,
            deployHosts: ["host-a.openai.azure.com", "host-b.openai.azure.com", "host-c.openai.azure.com"]);
        var resA = await managerA.ApplyChildFirstStartAndVerifyAsync(
            Caller(), childA, new ApplyEnvironmentEgressRequest(fenceA, 1, 0, "k-child-a"), CancellationToken.None);
        Assert.False(resA.ReadyForDispatch);
        Assert.Equal("canonical_non_system_grant_unverified", resA.FailureCode);
        Assert.Null(lifecycleA.LastEffect);
        Assert.Equal(0, ciliumStore.CreateCount);

        var bindingB = CreateDirectProviderBinding("provider-b", "https://host-b.openai.azure.com");
        var childB = CreateFirstStartOwner("run-mixed", "session-child-b", isChild: true) with
        {
            ModelSelectionReference = "provider-b",
            ModelSourceMode = ModelSourceMode.Byok,
            ProviderBindingRevision = bindingB,
            ModelCredentialReference = bindingB.CredentialReference,
            ModelCredentialIdentity = bindingB.CredentialIdentity,
            ModelBindingPin = AgentRuntime.RuntimeModelBindingsResolver.Pin(bindingB, "high"),
        };
        var fenceB = new EnvironmentGenerationFence(
            new EnvironmentOwnerIdentity(TenantId, ProjectId, "run-mixed", RuntimeRunStartKeys.EnvironmentId(childB)), 1);
        var lifecycleB = new EnvironmentEgressManagerTests.FakeEnvironmentLifecycleStore(fenceB);
        var managerB = CreateManager(
            projects, ciliumStore, lifecycleB, source, artifact,
            deployHosts: ["host-a.openai.azure.com", "host-b.openai.azure.com", "host-c.openai.azure.com"]);
        var resB = await managerB.ApplyChildFirstStartAndVerifyAsync(
            Caller(), childB, new ApplyEnvironmentEgressRequest(fenceB, 1, 0, "k-child-b"), CancellationToken.None);
        Assert.False(resB.ReadyForDispatch);
        Assert.Equal("canonical_non_system_grant_unverified", resB.FailureCode);
        Assert.Null(lifecycleB.LastEffect);
        Assert.Equal(0, ciliumStore.CreateCount);

        // Exact valid System-only run with HostedCopilot root succeeds while workload starts remain closed.
        var sysProjects = new MultiRunProjectsClient(
            new Dictionary<string, EffectiveNetworkPolicySelection> { ["run-sys-only"] = systemOnlySelection },
            boundProjectId: ProjectId,
            boundRunId: "run-sys-only");
        var sysRoot = CreateFirstStartOwner("run-sys-only", "session-sys-root", isChild: false) with
        {
            ModelSourceMode = ModelSourceMode.HostedCopilot,
        };
        var sysFence = new EnvironmentGenerationFence(
            new EnvironmentOwnerIdentity(TenantId, ProjectId, "run-sys-only", RuntimeRunStartKeys.EnvironmentId(sysRoot)), 1);
        var sysLifecycle = new EnvironmentEgressManagerTests.FakeEnvironmentLifecycleStore(sysFence);
        var sysManager = CreateManager(
            sysProjects, ciliumStore, sysLifecycle, source, artifact,
            deployHosts: ["host-a.openai.azure.com"]);
        var sysResult = await sysManager.ApplyCoordinatorFirstStartAndVerifyAsync(
            Caller(), sysRoot, new ApplyEnvironmentEgressRequest(sysFence, 1, 0, "k-sys-root"), CancellationToken.None);
        Assert.True(sysResult.ReadyForDispatch);
        Assert.Null(sysResult.FailureCode);
        Assert.Equal(1, ciliumStore.CreateCount);
    }

    [Fact]
    public async Task OwnerProjectionBuildsPerWorkloadRulesPreservesNonModelRulesAndRejectsIncompleteDnsAndAuthFailures()
    {
        var controlPlaneRule = new NetworkEgressRule(
            NetworkEgressPurpose.ControlPlane,
            NetworkEgressDestinationKind.KubernetesService,
            "agentweaver/projects-config",
            443,
            EgressProtocol.Tcp);
        var hostARule = ModelRule("host-a.openai.azure.com");
        var hostBRule = ModelRule("host-b.openai.azure.com");
        var mixedSelection = CreateRunSelection(
            "run-proj",
            [hostARule, hostBRule, controlPlaneRule, DnsTcp(), DnsUdp()]);
        var compiled = EgressIntentCompiler.Compile(mixedSelection);
        Assert.True(compiled.IsSuccess);
        var runIntent = compiled.Intent!;

        var approvedSet = new HashSet<PlatformEgressDestination>
        {
            new("host-a.openai.azure.com", 443),
            new("host-b.openai.azure.com", 443),
            new("host-c.openai.azure.com", 443),
        };
        var ceilingSet = new HashSet<PlatformEgressDestination>(approvedSet);

        // 1. Disjoint children in one run project to their own exact host + preserved non-model rules.
        var childAIntent = CanonicalPlatformEgressCeilingEvaluator.ProjectFirstStartIntent(
            runIntent, new PlatformEgressDestination("host-a.openai.azure.com", 443), approvedSet, ceilingSet);
        Assert.Contains(hostARule, childAIntent.Rules);
        Assert.DoesNotContain(hostBRule, childAIntent.Rules);
        Assert.Contains(controlPlaneRule, childAIntent.Rules);
        Assert.Contains(DnsTcp(), childAIntent.Rules);
        Assert.Contains(DnsUdp(), childAIntent.Rules);
        Assert.False(childAIntent.RequiresL7Mediation);
        Assert.Equal(
            hostARule,
            Assert.Single(childAIntent.PurposeGroups.Single(g => g.Purpose == NetworkEgressPurpose.ModelEndpoint).Rules));

        var childBIntent = CanonicalPlatformEgressCeilingEvaluator.ProjectFirstStartIntent(
            runIntent, new PlatformEgressDestination("host-b.openai.azure.com", 443), approvedSet, ceilingSet);
        Assert.Contains(hostBRule, childBIntent.Rules);
        Assert.DoesNotContain(hostARule, childBIntent.Rules);
        Assert.Contains(controlPlaneRule, childBIntent.Rules);
        Assert.Equal(
            hostBRule,
            Assert.Single(childBIntent.PurposeGroups.Single(g => g.Purpose == NetworkEgressPurpose.ModelEndpoint).Rules));

        // 2. Brokered root projects with no ModelEndpoint rules while preserving non-model rules and rebuilding groups.
        var brokeredIntent = CanonicalPlatformEgressCeilingEvaluator.ProjectFirstStartIntent(
            runIntent, projectedDestination: null, approvedSet, ceilingSet);
        Assert.DoesNotContain(brokeredIntent.Rules, r => r.Purpose == NetworkEgressPurpose.ModelEndpoint);
        Assert.Contains(controlPlaneRule, brokeredIntent.Rules);
        Assert.Contains(DnsTcp(), brokeredIntent.Rules);
        Assert.Contains(DnsUdp(), brokeredIntent.Rules);
        Assert.DoesNotContain(brokeredIntent.PurposeGroups, g => g.Purpose == NetworkEgressPurpose.ModelEndpoint);
        Assert.False(brokeredIntent.RequiresL7Mediation);

        // 3. Missing owner host fails closed.
        var missingHostEx = Assert.Throws<CanonicalPlatformEgressCeilingException>(() =>
            CanonicalPlatformEgressCeilingEvaluator.ProjectFirstStartIntent(
                runIntent, new PlatformEgressDestination("host-c.openai.azure.com", 443), approvedSet, ceilingSet));
        Assert.Equal("workload_model_destination_not_admitted", missingHostEx.Code);

        // 4. Incomplete DNS is rejected by EgressIntentCompiler and by projection without adding DNS rules.
        var incompleteDnsEx = Assert.Throws<CanonicalPlatformEgressCeilingException>(() =>
            CanonicalPlatformEgressCeilingEvaluator.ProjectFirstStartIntent(
                runIntent with { Rules = [hostARule, DnsTcp()] },
                new PlatformEgressDestination("host-a.openai.azure.com", 443),
                approvedSet,
                ceilingSet));
        Assert.Equal("incomplete_dns", incompleteDnsEx.Code);

        var artifact = CreateFiniteArtifact("Allowlist", ["host-a.openai.azure.com"]);
        var incompleteSelection = CreateRunSelection("run-incomplete-dns", [hostARule, DnsTcp()]);
        var incompleteProjects = new MultiRunProjectsClient(
            new Dictionary<string, EffectiveNetworkPolicySelection> { ["run-incomplete-dns"] = incompleteSelection },
            boundProjectId: ProjectId,
            boundRunId: "run-incomplete-dns");
        var bindingA = CreateDirectProviderBinding("provider-a", "https://host-a.openai.azure.com");
        var childIncomplete = CreateFirstStartOwner("run-incomplete-dns", "session-child-dns", isChild: true) with
        {
            ModelSelectionReference = "provider-a",
            ModelSourceMode = ModelSourceMode.Byok,
            ProviderBindingRevision = bindingA,
            ModelCredentialReference = bindingA.CredentialReference,
            ModelCredentialIdentity = bindingA.CredentialIdentity,
            ModelBindingPin = AgentRuntime.RuntimeModelBindingsResolver.Pin(bindingA, "high"),
        };
        var dnsFence = new EnvironmentGenerationFence(
            new EnvironmentOwnerIdentity(TenantId, ProjectId, "run-incomplete-dns", RuntimeRunStartKeys.EnvironmentId(childIncomplete)), 1);
        var dnsLifecycle = new EnvironmentEgressManagerTests.FakeEnvironmentLifecycleStore(dnsFence);
        var dnsCilium = new EnvironmentEgressManagerTests.FakeCiliumPolicyResourceStore();
        var dnsSource = new SequencePolicySourceReader([SuccessResult(artifact)]);
        var dnsManager = CreateManager(
            incompleteProjects, dnsCilium, dnsLifecycle, dnsSource, artifact, ["host-a.openai.azure.com"]);
        var dnsResult = await dnsManager.ApplyChildFirstStartAndVerifyAsync(
            Caller(), childIncomplete, new ApplyEnvironmentEgressRequest(dnsFence, 1, 0, "k-incomplete-dns"), CancellationToken.None);
        Assert.False(dnsResult.ReadyForDispatch);
        Assert.Equal("incomplete_dns", dnsResult.FailureCode);
        Assert.Equal(0, dnsSource.ReadCount);
        Assert.Null(dnsLifecycle.LastEffect);
        Assert.Equal(0, dnsCilium.CreateCount);

        // 5. Owner authentication failure fails closed with no policy source read, reservation, or Cilium write.
        var authProjects = new MultiRunProjectsClient(
            new Dictionary<string, EffectiveNetworkPolicySelection> { ["run-proj"] = mixedSelection },
            boundProjectId: ProjectId,
            boundRunId: "run-proj");
        var staleOwner = CreateFirstStartOwner("run-proj", "session-stale", isChild: false) with
        {
            ContextRevision = "stale-context-revision",
        };
        var authFence = new EnvironmentGenerationFence(
            new EnvironmentOwnerIdentity(TenantId, ProjectId, "run-proj", RuntimeRunStartKeys.EnvironmentId(staleOwner)), 1);
        var authLifecycle = new EnvironmentEgressManagerTests.FakeEnvironmentLifecycleStore(authFence);
        var authCilium = new EnvironmentEgressManagerTests.FakeCiliumPolicyResourceStore();
        var authSource = new SequencePolicySourceReader([SuccessResult(artifact)]);
        var authManager = CreateManager(
            authProjects, authCilium, authLifecycle, authSource, artifact, ["host-a.openai.azure.com", "host-b.openai.azure.com"]);
        var authEx = await Assert.ThrowsAsync<RuntimeAuthorizationException>(() =>
            authManager.ApplyCoordinatorFirstStartAndVerifyAsync(
                Caller(), staleOwner, new ApplyEnvironmentEgressRequest(authFence, 1, 0, "k-auth-stale"), CancellationToken.None));
        Assert.Equal("runtime_start_owner_context_stale", authEx.Code);
        Assert.Equal(0, authSource.ReadCount);
        Assert.Null(authLifecycle.LastEffect);
        Assert.Equal(0, authCilium.CreateCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task VerifyNetworkForSandboxAsyncFirstStartVerifiesProjectedIntentAndRejectsOwnerOrCeilingDrift(bool isChild)
    {
        var artifact = CreateFiniteArtifact("Allowlist", ["host-a.openai.azure.com"]);
        var systemOnlySelection = CreateRunSelection("run-readback", [DnsTcp(), DnsUdp()]);
        var owner = CreateFirstStartOwner("run-readback", isChild ? "session-child" : "session-root", isChild) with
        {
            ModelSourceMode = ModelSourceMode.HostedCopilot,
        };
        var fence = new EnvironmentGenerationFence(
            new EnvironmentOwnerIdentity(TenantId, ProjectId, "run-readback", RuntimeRunStartKeys.EnvironmentId(owner)), 1);
        var projects = new MultiRunProjectsClient(
            new Dictionary<string, EffectiveNetworkPolicySelection> { ["run-readback"] = systemOnlySelection },
            boundProjectId: ProjectId,
            boundRunId: "run-readback");
        var ciliumStore = new EnvironmentEgressManagerTests.FakeCiliumPolicyResourceStore();
        var lifecycle = new EnvironmentEgressManagerTests.FakeEnvironmentLifecycleStore(fence);
        var source = new SequencePolicySourceReader([SuccessResult(artifact)]);
        var manager = CreateManager(
            projects, ciliumStore, lifecycle, source, artifact,
            deployHosts: ["host-a.openai.azure.com"],
            inventorySource: CreateCleanInventory(ciliumStore));

        var applyResult = await (isChild
            ? manager.ApplyChildFirstStartAndVerifyAsync(
                Caller(), owner, new ApplyEnvironmentEgressRequest(fence, 1, 0, "k-apply-readback"), CancellationToken.None)
            : manager.ApplyCoordinatorFirstStartAndVerifyAsync(
                Caller(), owner, new ApplyEnvironmentEgressRequest(fence, 1, 0, "k-apply-readback"), CancellationToken.None));
        Assert.True(applyResult.ReadyForDispatch, applyResult.FailureMessage);

        var selection = await manager.GetAuthorizedRunEnvironmentSelectionAsync(
            Caller(), fence.Owner, CancellationToken.None);

        // 1. Exact first-start readback succeeds for matching owner and projected intent.
        var observed = await manager.VerifyNetworkForSandboxAsync(
            Caller(), fence, selection, 1, CancellationToken.None,
            runBoundRead: true, firstStartOwner: owner, isChild: isChild);
        Assert.True(observed.ObjectVerified);
        Assert.Equal(1, observed.AppliedIntentGeneration);

        // 2. Role/owner mismatch fails before Cilium readback.
        var roleMismatchEx = await Assert.ThrowsAsync<RuntimeAuthorizationException>(() =>
            manager.VerifyNetworkForSandboxAsync(
                Caller(), fence, selection, 1, CancellationToken.None,
                runBoundRead: true, firstStartOwner: owner, isChild: !isChild));
        Assert.Equal("runtime_start_owner_context_stale", roleMismatchEx.Code);

        var staleOwnerEx = await Assert.ThrowsAsync<RuntimeAuthorizationException>(() =>
            manager.VerifyNetworkForSandboxAsync(
                Caller(), fence, selection, 1, CancellationToken.None,
                runBoundRead: true,
                firstStartOwner: owner with { ContextRevision = "signed-selection-revision-2" },
                isChild: isChild));
        Assert.Equal("runtime_start_owner_context_stale", staleOwnerEx.Code);

        // 3. Post-readback ceiling drift fails closed after Cilium VerifyAsync.
        var driftingSource = new SequencePolicySourceReader([
            SuccessResult(artifact, PolicyRevision),
            SuccessResult(artifact, PolicyRevision + 1),
        ]);
        var driftingManager = CreateManager(
            projects, ciliumStore, lifecycle, driftingSource, artifact,
            deployHosts: ["host-a.openai.azure.com"],
            inventorySource: CreateCleanInventory(ciliumStore));
        var driftEx = await Assert.ThrowsAsync<CiliumPolicyException>(() =>
            driftingManager.VerifyNetworkForSandboxAsync(
                Caller(), fence, selection, 1, CancellationToken.None,
                runBoundRead: true, firstStartOwner: owner, isChild: isChild));
        Assert.Equal("platform_policy_pin_mismatch", driftEx.Code);
        Assert.Equal(2, driftingSource.ReadCount);

        // 4. Non-System grants remain refused on readback while canonical_non_system_grant_unverified is active.
        var modelSelection = CreateRunSelection(
            "run-readback", [ModelRule("host-a.openai.azure.com"), DnsTcp(), DnsUdp()]);
        var modelProjects = new MultiRunProjectsClient(
            new Dictionary<string, EffectiveNetworkPolicySelection> { ["run-readback"] = modelSelection },
            boundProjectId: ProjectId,
            boundRunId: "run-readback");
        var modelManager = CreateManager(
            modelProjects, ciliumStore, lifecycle, new SequencePolicySourceReader([SuccessResult(artifact)]), artifact,
            deployHosts: ["host-a.openai.azure.com"],
            inventorySource: CreateCleanInventory(ciliumStore));
        var modelAuthSelection = await modelManager.GetAuthorizedRunEnvironmentSelectionAsync(
            Caller(), fence.Owner, CancellationToken.None);
        var modelEx = await Assert.ThrowsAsync<CiliumPolicyException>(() =>
            modelManager.VerifyNetworkForSandboxAsync(
                Caller(), fence, modelAuthSelection, 1, CancellationToken.None,
                runBoundRead: true, firstStartOwner: owner, isChild: isChild));
        Assert.Equal("canonical_non_system_grant_unverified", modelEx.Code);

        // 5. Mismatched live Cilium policy fails readback verification.
        var existingPolicy = Assert.Single(ciliumStore.Resources.Values);
        ciliumStore.Update(existingPolicy with
        {
            Spec = existingPolicy.Spec with { EnableDefaultDeny = new CiliumDefaultDeny(Ingress: false, Egress: false) },
        });
        var unverifiedEx = await Assert.ThrowsAsync<CiliumPolicyException>(() =>
            manager.VerifyNetworkForSandboxAsync(
                Caller(), fence, selection, 1, CancellationToken.None,
                runBoundRead: true, firstStartOwner: owner, isChild: isChild));
        Assert.Equal("policy_generation_unverified", unverifiedEx.Code);
    }

    private static RuntimeOwnerContext CreateFirstStartOwner(string runId, string sessionId, bool isChild) =>
        new(
            1,
            "https://issuer.example",
            "user-1",
            TenantId,
            ProjectId,
            runId,
            sessionId,
            isChild ? "implementation-agent" : RuntimeActionContract.CoordinatorRootStepId,
            "hosted-model",
            "turn-1",
            1,
            2,
            3,
            "signed-selection-revision-1",
            new string('a', 64),
            1,
            isChild ? 1 : 0,
            1,
            1)
        {
            WorkflowStepId = isChild ? "implementation" : null,
            ModelSourceMode = ModelSourceMode.HostedCopilot,
        };

    private static ModelProviderBindingRevision CreateDirectProviderBinding(
        string providerId,
        string baseUrl,
        ModelProviderBindingScope scope = ModelProviderBindingScope.Platform,
        string? projectId = null)
    {
        var credentialRef = new SecretRef("kv-secret", "ver-1");
        var credentialIdentity = new ModelCredentialIdentity(
            Guid.Parse("11111111-1111-1111-1111-111111111111"),
            scope,
            projectId,
            providerId);
        var provenance = new ManualRuntimeRateCardReadProvenance(
            "https://pricing.example.com/rates",
            new DateOnly(2026, 12, 1));
        var card = new CostRateCard(
            "rc-1",
            "v1",
            SdkMeterSources.ByokTokens,
            "USD",
            1_000_000_000m,
            ImmutableDictionary<string, decimal>.Empty.Add("gpt-5", 1.5m));
        var rateCardPin = RuntimeRateCardReadContract.CreatePin(
            new(RuntimeRateCardReadContract.CurrentSchemaVersion, card, provenance));
        return new ModelProviderBindingRevision(
            ModelProviderBindingRevision.CurrentContractVersion,
            providerId,
            scope,
            projectId,
            "OpenAI Direct",
            "openai",
            baseUrl,
            "gpt-5",
            "responses",
            null,
            ["high"],
            128000,
            1,
            credentialRef.Version,
            rateCardPin.RateCardId,
            rateCardPin.RateCardVersion,
            new string('c', 64))
        {
            CredentialIdentity = credentialIdentity,
            CredentialReference = credentialRef,
            RateCardPin = rateCardPin,
        };
    }

    private static RuntimeRateCardAdmission CreateValidRateCardAdmission(
        ModelProviderBindingRevision providerBinding,
        RuntimeModelBindingPin pin)
    {
        var card = new CostRateCard(
            "rc-1",
            "v1",
            SdkMeterSources.ByokTokens,
            "USD",
            1_000_000_000m,
            ImmutableDictionary<string, decimal>.Empty.Add("gpt-5", 1.5m));
        var costBinding = new CostBinding(
            SdkMeterSources.ByokTokens,
            "events.runtime-rate-card",
            "1.0.0",
            1,
            providerBinding.ConfigurationHash,
            providerBinding.RateCardPin!.RateCardId,
            providerBinding.ProviderRevision,
            ImmutableHashSet.Create(StringComparer.Ordinal, "cost.usage.price"),
            card)
        {
            RuntimeRateCardPin = providerBinding.RateCardPin,
            RuntimeByokIdentity = RuntimeByokCostBindingIdentity.From(pin, providerBinding),
        };
        return new RuntimeRateCardAdmission(pin, providerBinding, costBinding);
    }

    private static EnvironmentEgressManager CreateManager(
        IProjectsConfigClient projects,
        EnvironmentEgressManagerTests.FakeCiliumPolicyResourceStore ciliumStore,
        IEnvironmentLifecycleStore lifecycleStore,
        IPlatformPolicySourceReader source,
        NativeAcsArtifact pinnedArtifact,
        string[] deployHosts,
        IKubernetesPolicyInventorySource? inventorySource = null)
    {
        var options = EnvironmentEgressManagerTests.Options();
        var platformOptions = new CiliumPlatformEgressOptions(
            "agentweaver",
            ExactHostVerifiedForKata: true,
            AdditionalExcludedRanges: [],
            DeployTimeModelHosts: deployHosts
                .Select(host => new PlatformEgressDestination(host, PlatformEgressHostValidator.HttpsPort))
                .ToImmutableArray());
        var ceiling = new CanonicalPlatformEgressCeilingOptions(
            Enabled: true,
            Pin: new CanonicalPlatformEgressPin(PolicyId, PolicyRevision, pinnedArtifact.ContentSha256));
        return new EnvironmentEgressManager(
            projects,
            new CiliumEgressPolicyAdapter(ciliumStore, options),
            options,
            lifecycleStore,
            platformOptions,
            ceiling,
            source,
            inventorySource);
    }

    [Fact]
    public async Task RejectsPendingObservationAndMismatchedEpochOrReceiptId()
    {
        var artifact = CreateFiniteArtifact("Allowlist", ["host-a.openai.azure.com"]);
        var intent = new CompiledEgressIntent(
            "run-1", "env-1", 1, 1, 1, "hash",
            [DnsTcp(), DnsUdp()],
            [],
            false);
        var platformOptions = new CiliumPlatformEgressOptions(
            "agentweaver",
            ExactHostVerifiedForKata: true,
            AdditionalExcludedRanges: [],
            DeployTimeModelHosts: [new PlatformEgressDestination("host-a.openai.azure.com", 443)]);
        var basePin = new CanonicalPlatformEgressPin(PolicyId, PolicyRevision, artifact.ContentSha256, SourceEpoch: 7, ReceiptId: "receipt-7");
        var ceiling = new CanonicalPlatformEgressCeilingOptions(true, basePin);

        // 1. Pending observation is rejected.
        var pendingObs = new PlatformPolicySourceReadResult(
            new PlatformPolicySourceObservation(
                $"projects-config:platform:default:{PolicyId}",
                PolicyRevision.ToString(System.Globalization.CultureInfo.InvariantCulture),
                PolicyId, PolicyRevision, artifact.ContentSha256, DateTimeOffset.UtcNow,
                artifact, "pending", null),
            null);
        var pendingEx = await Assert.ThrowsAsync<CanonicalPlatformEgressCeilingException>(() =>
            CanonicalPlatformEgressCeilingEvaluator.EvaluateAsync(
                intent, ceiling, platformOptions, new SequencePolicySourceReader([pendingObs]), CancellationToken.None));
        Assert.Equal("platform_policy_not_approved", pendingEx.Code);

        // 2. Mismatched epoch is rejected.
        var wrongEpochObs = new PlatformPolicySourceReadResult(
            new PlatformPolicySourceObservation(
                $"projects-config:platform:default:{PolicyId}",
                PolicyRevision.ToString(System.Globalization.CultureInfo.InvariantCulture),
                PolicyId, PolicyRevision, artifact.ContentSha256, DateTimeOffset.UtcNow,
                artifact, "approved", 8L, "receipt-7"),
            null);
        var epochEx = await Assert.ThrowsAsync<CanonicalPlatformEgressCeilingException>(() =>
            CanonicalPlatformEgressCeilingEvaluator.EvaluateAsync(
                intent, ceiling, platformOptions, new SequencePolicySourceReader([wrongEpochObs]), CancellationToken.None));
        Assert.Equal("platform_policy_pin_mismatch", epochEx.Code);

        // 3. Mismatched receiptId is rejected.
        var wrongReceiptObs = new PlatformPolicySourceReadResult(
            new PlatformPolicySourceObservation(
                $"projects-config:platform:default:{PolicyId}",
                PolicyRevision.ToString(System.Globalization.CultureInfo.InvariantCulture),
                PolicyId, PolicyRevision, artifact.ContentSha256, DateTimeOffset.UtcNow,
                artifact, "approved", 7L, "receipt-other"),
            null);
        var receiptEx = await Assert.ThrowsAsync<CanonicalPlatformEgressCeilingException>(() =>
            CanonicalPlatformEgressCeilingEvaluator.EvaluateAsync(
                intent, ceiling, platformOptions, new SequencePolicySourceReader([wrongReceiptObs]), CancellationToken.None));
        Assert.Equal("platform_policy_pin_mismatch", receiptEx.Code);

        // 4. Matching approved observation succeeds.
        var matchingObs = new PlatformPolicySourceReadResult(
            new PlatformPolicySourceObservation(
                $"projects-config:platform:default:{PolicyId}",
                PolicyRevision.ToString(System.Globalization.CultureInfo.InvariantCulture),
                PolicyId, PolicyRevision, artifact.ContentSha256, DateTimeOffset.UtcNow,
                artifact, "approved", 7L, "receipt-7"),
            null);
        var evaluated = await CanonicalPlatformEgressCeilingEvaluator.EvaluateAsync(
            intent, ceiling, platformOptions, new SequencePolicySourceReader([matchingObs]), CancellationToken.None);
        Assert.Equal(intent, evaluated);

        // 5. Invalid SourceEpoch or ReceiptId in configuration is rejected.
        var badEpochConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Environment:PlatformEgress:Mode"] = "canonical",
                ["Environment:PlatformEgress:Source:Enabled"] = "true",
                ["Environment:PlatformEgress:Pin:PolicyId"] = PolicyId,
                ["Environment:PlatformEgress:Pin:Revision"] = "3",
                ["Environment:PlatformEgress:Pin:ContentSha256"] = new string('a', 64),
                ["Environment:PlatformEgress:Pin:SourceEpoch"] = "-1",
            })
            .Build();
        Assert.Throws<InvalidOperationException>(() => CanonicalPlatformEgressCeilingOptions.Read(badEpochConfig));
    }

    private static PlatformPolicySourceReadResult SuccessResult(
        NativeAcsArtifact artifact,
        long revision = PolicyRevision) =>
        new(
            new PlatformPolicySourceObservation(
                $"projects-config:platform:default:{PolicyId}",
                revision.ToString(System.Globalization.CultureInfo.InvariantCulture),
                PolicyId,
                revision,
                artifact.ContentSha256,
                DateTimeOffset.UtcNow,
                artifact,
                "approved",
                1L,
                "receipt-1"),
            null);

    private static NativeAcsArtifact CreateFiniteArtifact(string mode, string[] approvedHosts)
    {
        var data = JsonSerializer.Serialize(new
        {
            agentweaver = new
            {
                platform_egress = new
                {
                    profile = NativeAcsFiniteNetworkProfile.ProfileId,
                    mode,
                    approved = approvedHosts.Select(host => new { host, port = 443 }).ToArray(),
                    system = new
                    {
                        catalog = "hosted-copilot-v1",
                        destinations = new[]
                        {
                            new { host = "api.business.githubcopilot.com", port = 443 },
                            new { host = "api.enterprise.githubcopilot.com", port = 443 },
                            new { host = "api.github.com", port = 443 },
                            new { host = "api.githubcopilot.com", port = 443 },
                            new { host = "api.individual.githubcopilot.com", port = 443 },
                        },
                    },
                },
            },
        });
        return NativeAcsFiniteNetworkProfile.CreateArtifact(data);
    }

    private static NetworkEgressRule ModelRule(string host) =>
        new(NetworkEgressPurpose.ModelEndpoint, NetworkEgressDestinationKind.Fqdn, host, 443, EgressProtocol.Tcp);

    private static NetworkEgressRule DnsTcp() =>
        new(NetworkEgressPurpose.DnsResolver, NetworkEgressDestinationKind.KubernetesService, "kube-system/kube-dns", 53, EgressProtocol.Tcp);

    private static NetworkEgressRule DnsUdp() =>
        new(NetworkEgressPurpose.DnsResolver, NetworkEgressDestinationKind.KubernetesService, "kube-system/kube-dns", 53, EgressProtocol.Udp);

    private static EffectiveNetworkPolicySelection CreateRunSelection(string runId, ImmutableArray<NetworkEgressRule> rules)
    {
        var required = ImmutableArray.CreateBuilder<string>();
        required.Add(CiliumEgressCapabilities.L3L4);
        if (rules.Any(r => r.DestinationKind == NetworkEgressDestinationKind.Fqdn))
            required.Add(CiliumEgressCapabilities.Fqdn);
        if (rules.Any(r => r.DestinationKind == NetworkEgressDestinationKind.Cidr))
            required.Add(CiliumEgressCapabilities.Cidr);
        if (rules.Any(r => r.Purpose == NetworkEgressPurpose.DnsResolver))
            required.Add(CiliumEgressCapabilities.Dns);

        return new(
            ProjectId,
            runId,
            1,
            2,
            3,
            "signed-selection-revision-1",
            [
                new EffectiveProviderSelection(
                    ProviderCardinality.Layered,
                    ProviderSeam.NetworkPolicy,
                    [
                        new EffectiveProviderCandidate(
                            ProviderSeam.NetworkPolicy,
                            CiliumEgressPolicyAdapter.ProviderId,
                            "1.0.0",
                            1,
                            ProviderRevision,
                            ProviderHostingPattern.KubernetesController,
                            [
                                CiliumEgressCapabilities.L3L4,
                                CiliumEgressCapabilities.Fqdn,
                                CiliumEgressCapabilities.Cidr,
                                CiliumEgressCapabilities.Dns,
                            ],
                            required.ToImmutable(),
                            NetworkPolicyLayer.L3L4),
                    ]),
            ],
            rules,
            null,
            rules,
            rules);
    }

    private static CurrentCallerRequest Caller() => new("token", TenantId);

    private sealed class SequencePolicySourceReader(IReadOnlyList<PlatformPolicySourceReadResult> results)
        : IPlatformPolicySourceReader
    {
        private int _index;
        public int ReadCount => _index;

        public Task<PlatformPolicySourceReadResult> ReadAsync(CancellationToken cancellationToken = default)
        {
            var idx = Math.Min(_index, results.Count - 1);
            _index++;
            return Task.FromResult(results[idx]);
        }
    }

    private sealed class MultiRunProjectsClient(
        IReadOnlyDictionary<string, EffectiveNetworkPolicySelection> selections,
        string? boundProjectId = null,
        string? boundRunId = null)
        : IProjectsConfigClient
    {
        public Task<ProjectAuthorizationContextResponse> GetAuthorizationContextAsync(
            CurrentCallerRequest caller,
            CancellationToken cancellationToken) =>
            Task.FromResult(new ProjectAuthorizationContextResponse(
                ProjectAuthorizationContextContract.CurrentVersion,
                "https://issuer.example",
                "user-1",
                TenantId,
                1,
                boundProjectId,
                boundRunId,
                [
                    new EffectiveProjectAuthorization(
                        ProjectAuthorityResourceType.Project,
                        ProjectId,
                        [
                            new ProjectAuthorizationPermissionGrant(ProjectAuthorizationPermission.ReadProjects, 1),
                            new ProjectAuthorizationPermissionGrant(ProjectAuthorizationPermission.WriteProjects, 1),
                            new ProjectAuthorizationPermissionGrant(ProjectAuthorizationPermission.ReadRunSelection, 1),
                        ]),
                ]));

        public EffectiveNetworkPolicySelection SelectionFor(string runId) => selections[runId];

        public Task<EffectiveNetworkPolicySelection> GetRunSelectionAsync(
            CurrentCallerRequest caller,
            string projectId,
            string runId,
            CancellationToken cancellationToken) =>
            Task.FromResult(selections[runId]);
    }

    private sealed class RecordingWriterPeer : IPlatformPolicyWriterPeer
    {
        public int ApplyCalls { get; private set; }

        public Task<PlatformPolicyApplySavedOperationResult> ApplySavedOperationAsync(
            PlatformPolicyApplySavedOperationRequest request,
            CancellationToken cancellationToken)
        {
            ApplyCalls++;
            throw new InvalidOperationException("Writer peer must not be called in closed canonical mode.");
        }
    }

    private sealed class VolumeLifecycleStore(EnvironmentGenerationFence fence)
        : EnvironmentEgressManagerTests.FakeEnvironmentLifecycleStore(fence)
    {
        private readonly EnvironmentWorkspaceVolumeSnapshot _volume = CreateVolume(fence);

        public override Task<EnvironmentWorkspaceVolumeSnapshot?> GetWorkspaceVolumeAsync(
            EnvironmentGenerationFence environmentFence,
            string volumeId,
            CancellationToken cancellationToken) =>
            Task.FromResult<EnvironmentWorkspaceVolumeSnapshot?>(_volume);

        private static EnvironmentWorkspaceVolumeSnapshot CreateVolume(EnvironmentGenerationFence fence)
        {
            var jsonOptions = new JsonSerializerOptions(JsonSerializerDefaults.Web);
            var storageOptions = new Agentweaver.Providers.Storage.AzureFiles.AzureFilesCsiOptions(
                1, "storage-1", "agentweaver", "managed-csi", 10, 30, 250);
            var storage = new ProviderResourceRef(ProviderSeam.Storage, "azure-files-csi", "claim-1", 1);
            var spec = JsonSerializer.SerializeToElement(new WorkspaceVolumeSpec(
                "vol-1",
                fence.Owner.ProjectId,
                new WorkspaceVolumeOwner(WorkspaceVolumeOwnerKind.Run, fence.Owner.RunId),
                fence.Owner.EnvironmentId,
                WorkspaceVolumeBindingMode.Environment,
                WorkspaceVolumeAccessMode.ReadWriteMany,
                1,
                storage.ProviderId,
                WorkspaceVolumeConsistency.Strict,
                WorkspaceVolumeReclaimPolicy.Delete,
                WorkspaceVolumeOwnerDeletionPolicy.Retain,
                []), jsonOptions);
            return new EnvironmentWorkspaceVolumeSnapshot(
                fence,
                "vol-1",
                1,
                1,
                0,
                EnvironmentWorkspaceVolumeState.Attached,
                EnvironmentWorkspaceVolumeOperation.Attach,
                spec,
                storage,
                new WorkspaceVolumeProviderBindingSnapshot(
                    storage.ProviderId, "1.0.0", 1, storageOptions.OptionsRevision,
                    JsonSerializer.SerializeToElement(storageOptions, jsonOptions),
                    JsonSerializer.SerializeToElement(new
                    {
                        @namespace = "agentweaver",
                        claimName = "claim-1",
                        claimUid = "claim-uid",
                        clusterIdentity = "6b333f2199e82077ee02ceffd63b1a2e6ff8becf905f3aa56167a853c36aea75",
                    }, jsonOptions)));
        }
    }

    private sealed class InMemoryBuildTestCommandStore(EnvironmentSandboxBuildTestCommandState initial)
        : IEnvironmentSandboxBuildTestCommandStore
    {
        public EnvironmentSandboxBuildTestCommandState Current { get; set; } = initial;

        public Task<EnvironmentSandboxBuildTestCommandReservation> ReserveAsync(
            SandboxBuildTestApiRequest request, SandboxBuildTestAcceptedCommand acceptedCommand,
            SandboxBuildTestOperationSnapshot initialOperation, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<EnvironmentSandboxBuildTestCommandState?> GetAsync(
            EnvironmentOwnerIdentity owner, Guid operationId, CancellationToken cancellationToken) =>
            Task.FromResult<EnvironmentSandboxBuildTestCommandState?>(
                Current.Operation.OperationId == operationId ? Current : null);

        public Task<EnvironmentSandboxBuildTestCommandState> SaveAsync(
            EnvironmentOwnerIdentity owner, EnvironmentSandboxBuildTestCommandState state, CancellationToken cancellationToken)
        {
            Current = state;
            return Task.FromResult(state);
        }
    }

    private sealed class FixedBuildTestVerifier(SandboxBuildTestAcceptedCommand command)
        : ISandboxBuildTestAcceptedCommandVerifier
    {
        public Task<SandboxBuildTestAcceptedCommand> ResolveAsync(
            SandboxBuildTestCheckpointReference checkpoint, CancellationToken cancellationToken) =>
            Task.FromResult(command);

        public Task VerifyCurrentAsync(
            SandboxBuildTestAcceptedCommand acceptedCommand, CancellationToken cancellationToken) =>
            Task.CompletedTask;

        public Task<SandboxBuildTestWorkspaceCaptureAcknowledgmentVerification> AcknowledgeWorkspaceCaptureAsync(
            SandboxBuildTestAcceptedCommand acceptedCommand, SandboxBuildTestWorkspaceCaptureAcknowledgmentRequest request, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    private sealed class RecordingBuildTestProvider : ISandboxBuildTestCommandProvider
    {
        public SandboxBuildTestPodReference? ExistingCommandPod { get; set; }
        public SandboxBuildTestPodReference? ExistingCollectorPod { get; set; }
        public int CreateGatedCalls { get; private set; }
        public int CreateCollectorCalls { get; private set; }
        public int ReleaseGateCalls { get; private set; }
        public int ObserveCalls { get; private set; }

        public Task<SandboxBuildTestPodReference?> GetAsync(SandboxBuildTestProviderRequest request, CancellationToken cancellationToken) =>
            Task.FromResult(ExistingCommandPod);

        public Task<SandboxBuildTestPodReference> CreateGatedAsync(SandboxBuildTestProviderRequest request, CancellationToken cancellationToken)
        {
            CreateGatedCalls++;
            ExistingCommandPod ??= new SandboxBuildTestPodReference(
                "agentweaver",
                "bt-cmd-1",
                "command-uid",
                "1");
            return Task.FromResult(ExistingCommandPod);
        }

        public Task<SandboxBuildTestPodReference?> GetOutputCollectorAsync(SandboxBuildTestProviderRequest request, CancellationToken cancellationToken) =>
            Task.FromResult(ExistingCollectorPod);

        public Task<SandboxBuildTestPodReference> CreateOutputCollectorGatedAsync(SandboxBuildTestProviderRequest request, SandboxBuildTestOutputCollectorRequest collectorRequest, CancellationToken cancellationToken)
        {
            CreateCollectorCalls++;
            ExistingCollectorPod ??= new SandboxBuildTestPodReference(
                "agentweaver",
                "bt-col-1",
                "uid-bt-col",
                "1");
            return Task.FromResult(ExistingCollectorPod);
        }

        public Task<SandboxBuildTestPodReference> ReleaseSchedulingGateAsync(SandboxBuildTestProviderRequest request, SandboxBuildTestPodReference pod, CancellationToken cancellationToken)
        {
            ReleaseGateCalls++;
            var released = pod with { ResourceVersion = "2" };
            if (ExistingCommandPod?.Uid == pod.Uid)
                ExistingCommandPod = released;
            if (ExistingCollectorPod?.Uid == pod.Uid)
                ExistingCollectorPod = released;
            return Task.FromResult(released);
        }

        public Task<SandboxBuildTestPodObservation> ObserveAsync(SandboxBuildTestProviderRequest request, SandboxBuildTestPodReference pod, int maxOutputBytes, CancellationToken cancellationToken)
        {
            ObserveCalls++;
            var now = DateTimeOffset.UtcNow;
            var emptyHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData([])).ToLowerInvariant();
            var terminal = string.Equals(pod.Uid, "uid-bt-col", StringComparison.Ordinal)
                ? new SandboxBuildTestTerminalEvidence(
                    pod.Uid,
                    SandboxBuildTestLimits.OutputCollectorContainerName,
                    SandboxBuildTestTerminationKind.Exited,
                    0,
                    DateTimeOffset.UnixEpoch,
                    DateTimeOffset.UnixEpoch.AddSeconds(1),
                    null)
                : SandboxBuildTestCommandContractTests.CommandTerminal(0);
            return Task.FromResult(new SandboxBuildTestPodObservation(
                pod,
                SandboxBuildTestPodState.Succeeded,
                terminal,
                new SandboxBuildTestOutputCapture(
                    pod.Uid,
                    terminal.ContainerName,
                    ImmutableArray<byte>.Empty,
                    0,
                    emptyHash,
                    false,
                    0)));
        }

        public Task StopAsync(SandboxBuildTestProviderRequest request, SandboxBuildTestPodReference pod, CancellationToken cancellationToken) =>
            Task.CompletedTask;

        public Task DeleteAsync(SandboxBuildTestProviderRequest request, SandboxBuildTestPodReference pod, CancellationToken cancellationToken) =>
            Task.CompletedTask;
    }

    private sealed class SingleLeaseStore(SandboxLeaseSnapshot? lease)
        : RuntimeResumeBootstrapTests.SourceLeases(lease!), ISandboxLeaseStore
    {
        private readonly SandboxLeaseSnapshot? _lease = lease;

        public override Task<SandboxLeaseSnapshot?> GetCurrentAsync(
            EnvironmentGenerationFence fence,
            CancellationToken cancellationToken) =>
            Task.FromResult(_lease);
    }

    private sealed class EmptyListOwnedSandboxProvider : ISandboxProvider
    {
        public Task<SandboxProvisionedResource> ProvisionAsync(
            SandboxProvisionRequest request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<SandboxObservation> DescribeAsync(
            SandboxDescribeRequest request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<SandboxObservation>> ListOwnedAsync(
            SandboxListOwnedRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<SandboxObservation>>([]);

        public Task<SandboxReleaseReceipt> ReleaseAsync(
            SandboxReleaseRequest request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<SandboxPartialReleaseReceipt> ReleasePartialAsync(
            SandboxPartialReleaseRequest request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    private sealed class EmptyBuildTestCommandStore : IEnvironmentSandboxBuildTestCommandStore
    {
        public Task<EnvironmentSandboxBuildTestCommandReservation> ReserveAsync(
            SandboxBuildTestApiRequest request, SandboxBuildTestAcceptedCommand acceptedCommand,
            SandboxBuildTestOperationSnapshot initialOperation, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<EnvironmentSandboxBuildTestCommandState?> GetAsync(
            EnvironmentOwnerIdentity owner, Guid operationId, CancellationToken cancellationToken) =>
            Task.FromResult<EnvironmentSandboxBuildTestCommandState?>(null);

        public Task<EnvironmentSandboxBuildTestCommandState> SaveAsync(
            EnvironmentOwnerIdentity owner, EnvironmentSandboxBuildTestCommandState state, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    private sealed class NoOpBuildTestVerifier : ISandboxBuildTestAcceptedCommandVerifier
    {
        public Task<SandboxBuildTestAcceptedCommand> ResolveAsync(
            SandboxBuildTestCheckpointReference checkpoint, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task VerifyCurrentAsync(
            SandboxBuildTestAcceptedCommand acceptedCommand, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<SandboxBuildTestWorkspaceCaptureAcknowledgmentVerification> AcknowledgeWorkspaceCaptureAsync(
            SandboxBuildTestAcceptedCommand acceptedCommand, SandboxBuildTestWorkspaceCaptureAcknowledgmentRequest request, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    private sealed class NoOpBuildTestProvider : ISandboxBuildTestCommandProvider
    {
        public Task<SandboxBuildTestPodReference?> GetAsync(SandboxBuildTestProviderRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<SandboxBuildTestPodReference> CreateGatedAsync(SandboxBuildTestProviderRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<SandboxBuildTestPodReference?> GetOutputCollectorAsync(SandboxBuildTestProviderRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<SandboxBuildTestPodReference> CreateOutputCollectorGatedAsync(SandboxBuildTestProviderRequest request, SandboxBuildTestOutputCollectorRequest collectorRequest, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<SandboxBuildTestPodReference> ReleaseSchedulingGateAsync(SandboxBuildTestProviderRequest request, SandboxBuildTestPodReference pod, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<SandboxBuildTestPodObservation> ObserveAsync(SandboxBuildTestProviderRequest request, SandboxBuildTestPodReference pod, int maxOutputBytes, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task StopAsync(SandboxBuildTestProviderRequest request, SandboxBuildTestPodReference pod, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task DeleteAsync(SandboxBuildTestProviderRequest request, SandboxBuildTestPodReference pod, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private static FakeKubernetesPolicyInventorySource CreateCleanInventory(
        EnvironmentEgressManagerTests.FakeCiliumPolicyResourceStore ciliumStore,
        params KubernetesPlatformPolicyRecord[] extras) =>
        new(ciliumStore, [
            CreateDefaultDenyAllRecord(),
            CreateAllowDnsRecord(excludeBuildTest: true),
            .. extras,
        ]);

    private static KubernetesPlatformPolicyRecord CreateDefaultDenyAllRecord() =>
        CreateRecordFromJson(
            "networking.k8s.io/v1",
            "NetworkPolicy",
            "agentweaver",
            "default-deny-all",
            """
            {
              "apiVersion": "networking.k8s.io/v1",
              "kind": "NetworkPolicy",
              "metadata": { "name": "default-deny-all", "namespace": "agentweaver", "uid": "uid-default-deny", "resourceVersion": "1" },
              "spec": { "podSelector": {}, "policyTypes": ["Ingress", "Egress"], "ingress": [], "egress": [] }
            }
            """);

    private static KubernetesPlatformPolicyRecord CreateAllowDnsRecord(bool excludeBuildTest)
    {
        var selectorJson = excludeBuildTest
            ? """{ "matchExpressions": [{ "key": "agentweaver.dev/buildtest-role", "operator": "DoesNotExist" }] }"""
            : "{}";
        return CreateRecordFromJson(
            "networking.k8s.io/v1",
            "NetworkPolicy",
            "agentweaver",
            "allow-dns-egress",
            $$"""
            {
              "apiVersion": "networking.k8s.io/v1",
              "kind": "NetworkPolicy",
              "metadata": { "name": "allow-dns-egress", "namespace": "agentweaver", "uid": "uid-allow-dns", "resourceVersion": "1" },
              "spec": {
                "podSelector": {{selectorJson}},
                "policyTypes": ["Egress"],
                "egress": [{
                  "to": [{
                    "namespaceSelector": { "matchLabels": { "kubernetes.io/metadata.name": "kube-system" } },
                    "podSelector": { "matchLabels": { "k8s-app": "kube-dns" } }
                  }],
                  "ports": [
                    { "protocol": "UDP", "port": 53 },
                    { "protocol": "TCP", "port": 53 }
                  ]
                }]
              }
            }
            """);
    }

    private static KubernetesPlatformPolicyRecord CreateExtraCiliumAllowRecord(
        string name,
        IReadOnlyDictionary<string, string> matchLabels,
        string fqdn,
        string kind = "CiliumNetworkPolicy",
        string @namespace = "agentweaver")
    {
        var labelsJson = JsonSerializer.Serialize(matchLabels);
        var nsLine = string.IsNullOrEmpty(@namespace) ? string.Empty : $"\"namespace\": \"{ @namespace }\",";
        return CreateRecordFromJson(
            "cilium.io/v2",
            kind,
            @namespace,
            name,
            $$"""
            {
              "apiVersion": "cilium.io/v2",
              "kind": "{{kind}}",
              "metadata": { "name": "{{name}}", {{nsLine}} "uid": "uid-{{name}}", "resourceVersion": "1" },
              "spec": {
                "endpointSelector": { "matchLabels": {{labelsJson}} },
                "egress": [{
                  "toFQDNs": [{ "matchName": "{{fqdn}}" }],
                  "toPorts": [{ "ports": [{ "port": "443", "protocol": "TCP" }] }]
                }]
              }
            }
            """);
    }

    private static KubernetesPlatformPolicyRecord CreateRecordFromJson(
        string apiVersion,
        string kind,
        string @namespace,
        string name,
        string json)
    {
        using var doc = JsonDocument.Parse(json);
        return new KubernetesPlatformPolicyRecord(
            apiVersion,
            kind,
            @namespace,
            name,
            $"uid-{name}",
            "1",
            doc.RootElement.GetRawText(),
            doc.RootElement.Clone());
    }

    private sealed class CustomInventorySource(
        IReadOnlyList<KubernetesPlatformPolicyRecord> policies) : IKubernetesPolicyInventorySource
    {
        public Task<ImmutableArray<KubernetesPlatformPolicyRecord>> ListAllPoliciesAsync(
            string @namespace,
            CancellationToken cancellationToken) =>
            Task.FromResult(policies
                .OrderBy(p => p.Kind, StringComparer.Ordinal)
                .ThenBy(p => p.Namespace, StringComparer.Ordinal)
                .ThenBy(p => p.Name, StringComparer.Ordinal)
                .ToImmutableArray());
    }

    private sealed class FakeKubernetesPolicyInventorySource(
        EnvironmentEgressManagerTests.FakeCiliumPolicyResourceStore ciliumStore,
        IReadOnlyList<KubernetesPlatformPolicyRecord> staticPolicies) : IKubernetesPolicyInventorySource
    {
        private static readonly JsonSerializerOptions PolicyJsonOptions = new(JsonSerializerDefaults.Web)
        {
            DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
        };

        public Task<ImmutableArray<KubernetesPlatformPolicyRecord>> ListAllPoliciesAsync(
            string @namespace,
            CancellationToken cancellationToken)
        {
            var list = new List<KubernetesPlatformPolicyRecord>(staticPolicies);
            foreach (var doc in ciliumStore.Resources.Values)
            {
                if (!string.Equals(doc.Metadata.Namespace, @namespace, StringComparison.Ordinal))
                    continue;
                var element = JsonSerializer.SerializeToElement(doc, PolicyJsonOptions);
                list.Add(new KubernetesPlatformPolicyRecord(
                    doc.ApiVersion,
                    doc.Kind,
                    doc.Metadata.Namespace,
                    doc.Metadata.Name,
                    doc.Metadata.Uid ?? $"uid-{doc.Metadata.Name}",
                    doc.Metadata.ResourceVersion ?? "1",
                    element.GetRawText(),
                    element));
            }
            return Task.FromResult(list
                .OrderBy(p => p.Kind, StringComparer.Ordinal)
                .ThenBy(p => p.Namespace, StringComparer.Ordinal)
                .ThenBy(p => p.Name, StringComparer.Ordinal)
                .ToImmutableArray());
        }
    }
}
