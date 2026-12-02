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
        Assert.All(reads, result => Assert.False(string.Equals(
            result.FailureCode, "policy_source_read_in_progress", StringComparison.Ordinal)));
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
    public async Task ActualWorkloadStartIsDeniedInCanonicalMode()
    {
        var artifact = CreateFiniteArtifact("Allowlist", ["host-a.openai.azure.com"]);
        var source = new SequencePolicySourceReader([SuccessResult(artifact)]);
        var ciliumStore = new EnvironmentEgressManagerTests.FakeCiliumPolicyResourceStore();
        var lifecycleStore = new EnvironmentEgressManagerTests.FakeEnvironmentLifecycleStore();
        var projects = new MultiRunProjectsClient(new Dictionary<string, EffectiveNetworkPolicySelection>
        {
            ["run-1"] = CreateRunSelection("run-1", [ModelRule("host-a.openai.azure.com"), DnsTcp(), DnsUdp()]),
        });
        var egressManager = CreateManager(
            projects, ciliumStore, lifecycleStore, source, artifact, ["host-a.openai.azure.com"]);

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
        var sandboxManager = new EnvironmentSandboxManager(
            projects,
            lifecycleStore: null!,
            leaseStore: null!,
            sandboxProvider: null!,
            sandboxOptions,
            kubernetesClient: null!,
            ciliumOptions: null!,
            egressManager);

        var request = new SandboxProvisionApiRequest(
            "vol-1", 1, 0, "/workspace", false, 1, "k-start");
        var ex = await Assert.ThrowsAsync<CiliumPolicyException>(() =>
            sandboxManager.ProvisionAsync(Caller(), ProjectId, "run-1", EnvironmentId, request, CancellationToken.None));
        Assert.Equal("canonical_egress_activation_required", ex.Code);
        Assert.Equal(0, source.ReadCount);

        // Sandbox recovery provisioning (ReconcileAsync -> ResumeProvisioningAsync) is also closed.
        var fence = new EnvironmentGenerationFence(
            new EnvironmentOwnerIdentity(TenantId, ProjectId, "run-1", EnvironmentId), 1);
        var recoveryLifecycle = new EnvironmentEgressManagerTests.FakeEnvironmentLifecycleStore(fence);
        var recoveryEgress = CreateManager(
            projects, ciliumStore, recoveryLifecycle, source, artifact, ["host-a.openai.azure.com"]);
        using var emptyJson = JsonDocument.Parse("{}");
        var provisioningLease = new SandboxLeaseSnapshot(
            fence,
            1,
            1,
            1,
            Guid.NewGuid(),
            SandboxLeaseState.Provisioning,
            new SandboxLeaseProvisionIntent(
                "agent-sandbox", "1.0.0", 1, "options-1",
                emptyJson.RootElement.Clone(), emptyJson.RootElement.Clone(), emptyJson.RootElement.Clone()),
            null,
            null,
            null,
            null,
            null,
            null,
            true,
            DateTimeOffset.UtcNow)
        {
            ProviderRequestFingerprint = "fp-1",
            LeaseRevision = 1,
            CreatedAt = DateTimeOffset.UtcNow.AddSeconds(-5),
        };
        var recoverySandboxManager = new EnvironmentSandboxManager(
            projects,
            recoveryLifecycle,
            new SingleLeaseStore(provisioningLease),
            new EmptyListOwnedSandboxProvider(),
            sandboxOptions,
            kubernetesClient: null!,
            ciliumOptions: null!,
            recoveryEgress);

        var recoveryEx = await Assert.ThrowsAsync<CiliumPolicyException>(() =>
            recoverySandboxManager.ReconcileAsync(
                Caller(), ProjectId, "run-1", EnvironmentId, null, CancellationToken.None));
        Assert.Equal("canonical_egress_activation_required", recoveryEx.Code);

        // Observe remains unblocked in canonical mode.
        var inspectManager = new EnvironmentSandboxManager(
            projects,
            recoveryLifecycle,
            new SingleLeaseStore(null),
            new EmptyListOwnedSandboxProvider(),
            sandboxOptions,
            kubernetesClient: null!,
            ciliumOptions: null!,
            recoveryEgress);
        Assert.Null(await inspectManager.InspectAsync(
            Caller(), ProjectId, "run-1", EnvironmentId, 1, CancellationToken.None));

        // BuildTest ExecuteAsync is closed while GetAsync (observe) remains unblocked.
        var buildTestManager = new EnvironmentSandboxBuildTestCommandManager(
            recoveryEgress,
            recoveryLifecycle,
            new SingleLeaseStore(null),
            new EmptyBuildTestCommandStore(),
            new NoOpBuildTestVerifier(),
            new NoOpBuildTestProvider(),
            ciliumStore,
            TimeProvider.System,
            EnvironmentEgressManagerTests.Options());
        var btGetEx = await Assert.ThrowsAsync<EnvironmentLifecycleException>(() =>
            buildTestManager.GetAsync(
                Caller(), ProjectId, "run-1", EnvironmentId, Guid.NewGuid(), CancellationToken.None));
        Assert.NotEqual("canonical_egress_activation_required", btGetEx.Code);

        var btCheckpoint = new SandboxBuildTestCheckpointReference(
            ProjectId, "run-1", "session-1", "checkpoint-1", "plan-1", "test", 1, 2, 3, new string('A', 64));
        var btRequest = new SandboxBuildTestApiRequest(
            btCheckpoint,
            new SandboxBuildTestExpectedBinding(
                fence,
                Guid.NewGuid(),
                new ProviderResourceRef(ProviderSeam.Sandbox, "agent-sandbox", "sbx-1", 1),
                1,
                new WorkspaceVolumeReference(ProjectId, "vol-1", 1),
                0,
                1)
            {
                SandboxProviderBinding = new SandboxProviderBindingSnapshot(
                    "agent-sandbox", "1.0.0", 1, "options-1",
                    emptyJson.RootElement.Clone(), emptyJson.RootElement.Clone())
            });
        var btEx = await Assert.ThrowsAsync<CiliumPolicyException>(() =>
            buildTestManager.ExecuteAsync(
                Caller(), ProjectId, "run-1", EnvironmentId, btRequest, CancellationToken.None));
        Assert.Equal("canonical_egress_activation_required", btEx.Code);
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
    public async Task BuildTestReconcileBlocksPodCreationAndGateReleaseInCanonicalModeWhileObservationSucceeds()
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
            projects, ciliumStore, lifecycleStore, source, artifact, ["host-a.openai.azure.com"]);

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

        // Case A: ReconcileAsync on Reserved operation must block before CreateGatedAsync / CreateOutputCollectorGatedAsync / ReleaseSchedulingGateAsync.
        var reconcileEx = await Assert.ThrowsAsync<CiliumPolicyException>(() =>
            manager.ReconcileAsync(Caller(), ProjectId, "run-1", EnvironmentId, opId, btRequest, CancellationToken.None));
        Assert.Equal("canonical_egress_activation_required", reconcileEx.Code);
        Assert.Equal(0, provider.CreateGatedCalls);
        Assert.Equal(0, provider.CreateCollectorCalls);
        Assert.Equal(0, provider.ReleaseGateCalls);

        // Case B: ReconcileAsync on an already-started Running operation (pods exist and gates already released) still observes and completes.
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
        Assert.Equal(0, provider.CreateGatedCalls);
        Assert.Equal(0, provider.CreateCollectorCalls);
        Assert.Equal(0, provider.ReleaseGateCalls);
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

    private static EnvironmentEgressManager CreateManager(
        IProjectsConfigClient projects,
        EnvironmentEgressManagerTests.FakeCiliumPolicyResourceStore ciliumStore,
        IEnvironmentLifecycleStore lifecycleStore,
        IPlatformPolicySourceReader source,
        NativeAcsArtifact pinnedArtifact,
        string[] deployHosts)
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
            source);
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
                "pending",
                null),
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
            throw new InvalidOperationException("CreateGatedAsync must not be called in closed canonical mode.");
        }

        public Task<SandboxBuildTestPodReference?> GetOutputCollectorAsync(SandboxBuildTestProviderRequest request, CancellationToken cancellationToken) =>
            Task.FromResult(ExistingCollectorPod);

        public Task<SandboxBuildTestPodReference> CreateOutputCollectorGatedAsync(SandboxBuildTestProviderRequest request, SandboxBuildTestOutputCollectorRequest collectorRequest, CancellationToken cancellationToken)
        {
            CreateCollectorCalls++;
            throw new InvalidOperationException("CreateOutputCollectorGatedAsync must not be called in closed canonical mode.");
        }

        public Task<SandboxBuildTestPodReference> ReleaseSchedulingGateAsync(SandboxBuildTestProviderRequest request, SandboxBuildTestPodReference pod, CancellationToken cancellationToken)
        {
            ReleaseGateCalls++;
            throw new InvalidOperationException("ReleaseSchedulingGateAsync must not be called in closed canonical mode.");
        }

        public Task<SandboxBuildTestPodObservation> ObserveAsync(SandboxBuildTestProviderRequest request, SandboxBuildTestPodReference pod, int maxOutputBytes, CancellationToken cancellationToken)
        {
            ObserveCalls++;
            var now = DateTimeOffset.UtcNow;
            var emptyHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData([])).ToLowerInvariant();
            return Task.FromResult(new SandboxBuildTestPodObservation(
                pod,
                SandboxBuildTestPodState.Succeeded,
                SandboxBuildTestCommandContractTests.CommandTerminal(0),
                new SandboxBuildTestOutputCapture(
                    pod.Uid,
                    "buildtest-command",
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
}
