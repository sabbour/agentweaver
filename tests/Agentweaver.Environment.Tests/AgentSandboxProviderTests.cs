using System.Collections.Immutable;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Agentweaver.Abstractions;
using Agentweaver.Providers;
using Agentweaver.Providers.Sandbox.AgentSandbox;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Agentweaver.Environment.Tests;

public sealed partial class AgentSandboxProviderTests
{
    private const string RuntimeClassPath = "apis/node.k8s.io/v1/runtimeclasses/kata-vm";
    private const string RuntimeClassSelectorKey = "kubernetes.azure.com/kata-vm-isolation";

    [Fact]
    public void PlacementBudgetReobservesMissingEarlierEvidenceAndRejectsExpiry()
    {
        var createdAt = DateTimeOffset.Parse("2026-10-06T12:00:00Z");
        var incomplete = ImmutableArray.Create(
            new SandboxStartupPhaseObservation(
                SandboxStartupPhase.Scheduled, 1, createdAt.AddSeconds(1)),
            new SandboxStartupPhaseObservation(
                SandboxStartupPhase.Started, 1, createdAt.AddSeconds(2)));
        var nonExpired = new SandboxStartupTimeBudgets(100, 100, 100, 1, 1, 1000)
            .EvaluatePlacement(createdAt, incomplete, createdAt.AddSeconds(3));
        Assert.Null(nonExpired);

        var phaseFailure = new SandboxStartupTimeBudgets(100, 100, 100, 1, 1, 1000)
            .EvaluatePlacement(createdAt, incomplete, createdAt.AddSeconds(102));
        Assert.Equal(SandboxStartupBudgetFailureKind.PhaseExceeded, phaseFailure!.Kind);
        Assert.Equal(SandboxStartupPhase.ImageReady, phaseFailure.Phase);

        var totalFailure = new SandboxStartupTimeBudgets(100, 100, 100, 1, 1, 10)
            .EvaluatePlacement(createdAt, incomplete, createdAt.AddSeconds(11));
        Assert.Equal(SandboxStartupBudgetFailureKind.TotalExceeded, totalFailure!.Kind);
        Assert.Equal(SandboxStartupPhase.Ready, totalFailure.Phase);

        var failure = new SandboxStartupTimeBudgets(100, 100, 100, 1, 1, 1000)
            .EvaluatePlacement(
            createdAt,
            [
                new(SandboxStartupPhase.Scheduled, 1, createdAt.AddSeconds(101)),
                new(SandboxStartupPhase.ImageReady, 1, createdAt.AddSeconds(102),
                    "sha256:" + new string('a', 64), 1),
                new(SandboxStartupPhase.Started, 1, createdAt.AddSeconds(103))
            ],
            createdAt.AddSeconds(104));

        Assert.Equal(SandboxStartupBudgetFailureKind.PhaseExceeded, failure!.Kind);
        Assert.Equal(SandboxStartupPhase.Scheduled, failure.Phase);
        Assert.Equal(createdAt.AddSeconds(100), failure.Deadline);
    }

    [Theory]
    [InlineData(10, true)]
    [InlineData(11, false)]
    public void PlacementTotalAcceptsExactStartedBoundaryButRejectsLateStarted(
        int startedSeconds, bool accepted)
    {
        var createdAt = DateTimeOffset.Parse("2026-10-06T12:00:00Z");
        var budgets = new SandboxStartupTimeBudgets(100, 100, 100, 1, 1, 10);
        var failure = budgets.EvaluatePlacement(
            createdAt,
            [
                new(SandboxStartupPhase.Scheduled, 1, createdAt.AddSeconds(1)),
                new(SandboxStartupPhase.ImageReady, 1, createdAt.AddSeconds(2),
                    "sha256:" + new string('a', 64), 1),
                new(SandboxStartupPhase.Started, 1, createdAt.AddSeconds(startedSeconds))
            ],
            createdAt.AddSeconds(1000));

        if (accepted)
        {
            Assert.Null(failure);
        }
        else
        {
            Assert.Equal(SandboxStartupBudgetFailureKind.TotalExceeded, failure!.Kind);
            Assert.Equal(SandboxStartupPhase.Ready, failure.Phase);
            Assert.Equal(createdAt.AddSeconds(10), failure.Deadline);
        }
    }

    [Theory]
    [InlineData(null, null, true)]
    [InlineData("agenthost-runtime-v1", "agenthost-runtime-tls", true)]
    [InlineData("agenthost-runtime-v1-0123456789abcdef0123456789abcdef.fedcba9876543210fedcba9876543210", "agenthost-runtime-tls", true)]
    [InlineData("agenthost-runtime-v1-0123456789abcdef0123456789abcdeffedcba9876543210fedcba9876543210", "agenthost-runtime-tls", false)]
    [InlineData("invalid name", "agenthost-runtime-tls", false)]
    [InlineData("agenthost-runtime-v1", "", false)]
    public void ProductionSandboxConfigurationBindsAndValidatesTheOptionalAgentHostProfile(
        string? configurationMapName, string? tlsSecretName, bool valid)
    {
        var options = new AgentSandboxOptions(
            AgentSandboxOptions.CurrentOptionsSchemaVersion, "sandbox-options-1", "agentweaver",
            "azure-files-csi",
            "ghcr.io/agentweaver/agenthost@sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
            "linux/amd64", 1, "kata-vm", "kata-qemu", "500m", "512Mi", 1, 1,
            new(30, 90, 30, 30, 30, 180))
        {
            AgentHost = configurationMapName is null
                ? null : new(configurationMapName, tlsSecretName!)
        };
        using var stream = new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(new
        {
            Environment = new { Sandbox = new { AgentSandbox = options } }
        }));
        var configuration = new ConfigurationBuilder().AddJsonStream(stream).Build();

        if (valid)
            Assert.Equal(options, global::Program.ReadSandboxOptions(configuration));
        else
            Assert.Throws<ArgumentException>(() => global::Program.ReadSandboxOptions(configuration));
    }

    [Fact]
    public async Task KubernetesClusterIdentityMatchesAcrossApiAddressesAndClusters()
    {
        // PEM formatting and API addresses must not change the identity of the same CA.
        var firstHandler = new FakeKubernetesHandler();
        var sameClusterHandler = new FakeKubernetesHandler();
        var otherClusterHandler = new FakeKubernetesHandler();
        using var firstHttp = new HttpClient(firstHandler)
        {
            BaseAddress = new Uri("https://kubernetes.default.svc/")
        };
        using var sameClusterHttp = new HttpClient(sameClusterHandler)
        {
            BaseAddress = new Uri("https://agentweaver-aks.example.test/")
        };
        using var otherClusterHttp = new HttpClient(otherClusterHandler)
        {
            BaseAddress = new Uri("https://other-kubernetes.example/")
        };

        var sameCaWithDifferentLineEndings = Encoding.UTF8.GetBytes(
            Encoding.UTF8.GetString(KubernetesTestCaCertificate.PrimaryWithComment)
                .Replace("\n", "\r\n", StringComparison.Ordinal));
        var identity = await new KubernetesAgentSandboxClient(firstHttp, KubernetesTestCaCertificate.Primary)
            .GetClusterIdentityAsync();
        var sameClusterIdentity = await new KubernetesAgentSandboxClient(
            sameClusterHttp, sameCaWithDifferentLineEndings).GetClusterIdentityAsync();
        var otherClusterIdentity = await new KubernetesAgentSandboxClient(
            otherClusterHttp, KubernetesTestCaCertificate.Other).GetClusterIdentityAsync();

        Assert.Equal("6b333f2199e82077ee02ceffd63b1a2e6ff8becf905f3aa56167a853c36aea75", identity);
        Assert.Equal(identity, sameClusterIdentity);
        Assert.NotEqual(identity, otherClusterIdentity);
    }

    [Fact]
    public async Task ListOwnedUsesPinnedOptionsNamespaceInsteadOfCurrentDefaults()
    {
        var currentOptions = new AgentSandboxOptions(
            AgentSandboxOptions.CurrentOptionsSchemaVersion,
            "current-options",
            "current-namespace",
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
        var pinnedOptions = currentOptions with
        {
            OptionsRevision = "pinned-options",
            Namespace = "agentweaver"
        };
        var handler = new FakeKubernetesHandler();
        using var httpClient = new HttpClient(handler)
        {
            BaseAddress = new Uri("https://kubernetes.example/")
        };
        var provider = new AgentSandboxProvider(
            currentOptions,
            new KubernetesAgentSandboxClient(httpClient, KubernetesTestCaCertificate.Primary));
        var owner = new EnvironmentOwnerIdentity("tenant-a", "project-a", "run-a", "environment-a");
        var intent = new SandboxLeaseProvisionIntent(
            AgentSandboxProviderMetadata.ProviderId,
            AgentSandboxProviderMetadata.AdapterVersion.ToString(),
            pinnedOptions.OptionsSchemaVersion,
            pinnedOptions.OptionsRevision,
            JsonSerializer.SerializeToElement(pinnedOptions, new JsonSerializerOptions(JsonSerializerDefaults.Web)),
            Json("{\"providers\":[]}"),
            Json("{\"contractVersion\":1}"));

        var observations = await provider.ListOwnedAsync(
            new SandboxListOwnedRequest(
                new EnvironmentGenerationFence(owner, 1),
                1,
                intent,
                DateTimeOffset.Parse("2026-10-06T11:58:50Z")));

        Assert.Empty(observations);
        Assert.Equal("agentweaver", handler.LastSandboxClaimsNamespace);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task ProvisionIsIdempotentDescribeValidatesLeaseRelativeStartupEvidenceAndReleaseUsesUidPreconditions(
        bool agentHostProfile, bool cachedImage)
    {
        var options = new AgentSandboxOptions(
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
            new(30, 90, 30, 30, 30, 180))
        {
            AgentHost = agentHostProfile ? new("agenthost-runtime-v1", "agenthost-runtime-tls") : null
        };
        var registration = AgentSandboxProviderMetadata.CreateRegistration(options);
        var catalog = ProviderCatalog.Create(
            [registration],
            [new ProviderSelection(ProviderSeam.Sandbox, registration.Descriptor.Id)],
            []);
        Assert.True(catalog.IsSuccess);
        var resolution = new ProviderResolver(catalog.Value!).Resolve(new ProviderResolutionRequest(
            ProviderSeam.Sandbox,
            null,
            AgentSandboxProviderMetadata.AdapterVersion,
            options.OptionsSchemaVersion,
            registration.Descriptor.AdvertisedCapabilities));
        Assert.True(resolution.IsSuccess);
        var candidate = resolution.Value!.Candidate!;
        var owner = new EnvironmentOwnerIdentity("tenant-a", "project-a", "run-a", "environment-a");
        var fence = new EnvironmentGenerationFence(owner, 1);
        var operationId = Guid.NewGuid();
        var plannedResource = SandboxResourceIdentity.CreatePlannedReference(
            candidate.ProviderId,
            candidate.OptionsRevision,
            fence,
            resourceGeneration: 1,
            fencingGeneration: 1,
            operationId);
        var storageResource = new ProviderResourceRef(
            ProviderSeam.Storage,
            options.WorkspaceStorageProviderId,
            "workspace-claim-uid",
            1);
        var workspaceSpec = new WorkspaceVolumeSpec(
            "workspace-a",
            owner.ProjectId,
            new WorkspaceVolumeOwner(WorkspaceVolumeOwnerKind.Run, owner.RunId),
            owner.EnvironmentId,
            WorkspaceVolumeBindingMode.Environment,
            WorkspaceVolumeAccessMode.ReadWriteOnce,
            10,
            "azure-files",
            WorkspaceVolumeConsistency.Strict,
            WorkspaceVolumeReclaimPolicy.Delete,
            WorkspaceVolumeOwnerDeletionPolicy.Delete,
            []);
        var workspaceReference = new WorkspaceVolumeReference(owner.ProjectId, "workspace-a", 1);
        var mount = new WorkspaceVolumeMountDeclaration(
            workspaceReference,
            "/workspace/agentweaver/project",
            ReadOnly: false);
        var storageBinding = new WorkspaceVolumeProviderBindingSnapshot(
            storageResource.ProviderId,
            "1.0.0",
            1,
            "storage-options-1",
            Json("{\"namespace\":\"agentweaver\"}"),
            Json("{\"namespace\":\"agentweaver\",\"claimName\":\"workspace-claim\",\"claimUid\":\"workspace-claim-uid\"}"));
        var storage = new WorkspaceVolumeResource(
            storageResource,
            ImmutableHashSet.Create(
                StringComparer.Ordinal,
                WorkspaceVolumeCapabilities.ReadWriteOnce,
                WorkspaceVolumeCapabilities.ReadOnlyMount),
            storageBinding);
        var profile = new WorkspaceSandboxAttachmentProfile(
            plannedResource,
            Enum.GetValues<WorkspaceVolumeAccessMode>().ToImmutableHashSet(),
            ImmutableHashSet.Create(WorkspaceVolumeAttachmentProtocol.PersistentVolumeClaim),
            ImmutableHashSet.Create(StringComparer.Ordinal, storageResource.ProviderId),
            SupportsReadOnlyMounts: true);
        var negotiation = WorkspaceVolumeAttachmentNegotiator.Negotiate(
            owner.ProjectId,
            owner.EnvironmentId,
            owner.RunId,
            workspaceSpec,
            storage,
            new WorkspaceVolumeMountManifest([mount]),
            mount,
            plannedResource,
            fence,
            dataGeneration: 0,
            profile,
            WorkspaceVolumeAttachmentProtocol.PersistentVolumeClaim);
        var attachmentDescriptor = JsonSerializer.SerializeToElement(
            new AgentSandboxPersistentVolumeClaimAttachment(
                1,
                storageResource.ProviderId,
                "agentweaver",
                "workspace-claim",
                "workspace-claim-uid"));
        var request = new SandboxProvisionRequest(
            fence,
            candidate,
            1,
            1,
            operationId,
            ImmutableDictionary.CreateRange(
                StringComparer.Ordinal,
                [new KeyValuePair<string, string>("egress.example/selector", "environment-a")]),
            new SandboxWorkspaceAttachment(negotiation, attachmentDescriptor));
        SandboxProvisionRequest NewRequest(long resourceGeneration, long fencingGeneration, Guid operationId)
        {
            var planned = SandboxResourceIdentity.CreatePlannedReference(
                candidate.ProviderId,
                candidate.OptionsRevision,
                fence,
                resourceGeneration,
                fencingGeneration,
                operationId);
            return request with
            {
                ResourceGeneration = resourceGeneration,
                FencingGeneration = fencingGeneration,
                OperationId = operationId,
                Workspace = request.Workspace with
                {
                    Negotiation = negotiation with { SandboxResource = planned }
                }
            };
        }

        var handler = new FakeKubernetesHandler { ImageAlreadyPresent = cachedImage };
        using var httpClient = new HttpClient(handler)
        {
            BaseAddress = new Uri("https://kubernetes.example/")
        };
        var kubernetesClient = new KubernetesAgentSandboxClient(httpClient, KubernetesTestCaCertificate.Primary);
        var leaseCreatedAt = DateTimeOffset.Parse("2026-10-06T11:58:50Z");
        var provider = new AgentSandboxProvider(
            options,
            kubernetesClient,
            new FixedTimeProvider(leaseCreatedAt.AddSeconds(2)));

        var provisioned = await provider.ProvisionAsync(request);
        var duplicate = await provider.ProvisionAsync(request);

        Assert.Equal(3, handler.CreateCount);
        Assert.Equal(provisioned.Resource, duplicate.Resource);
        Assert.Equal(provisioned.Endpoint, duplicate.Endpoint);
        var template = handler.GetCreated("sandboxtemplates");
        Assert.Equal(agentHostProfile, template["spec"]!["service"]!.GetValue<bool>());
        var podTemplate = template["spec"]!["podTemplate"]!;
        var podLabels = podTemplate["metadata"]!["labels"]!;
        var podSpec = podTemplate["spec"]!;
        var container = podSpec["containers"]![0]!;
        Assert.Equal(1000, podSpec["securityContext"]!["runAsUser"]!.GetValue<int>());
        Assert.Equal(agentHostProfile ? 6 : 1, podSpec["volumes"]!.AsArray().Count);
        Assert.Equal(agentHostProfile ? 6 : 1, container["volumeMounts"]!.AsArray().Count);
        var pinnedJson = JsonSerializer.Serialize(options, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        if (agentHostProfile)
        {
            Assert.Equal("agenthost", podLabels["app.kubernetes.io/name"]!.GetValue<string>());
            Assert.Equal("agenthost", podLabels["agentweaver.io/service"]!.GetValue<string>());
            Assert.Equal("agenthost", podLabels["agentweaver.io/workload"]!.GetValue<string>());
            Assert.Equal("true", podLabels["agentweaver.io/identity-client"]!.GetValue<string>());
            Assert.Equal(1000, podSpec["securityContext"]!["fsGroup"]!.GetValue<int>());
            Assert.Equal(1000, container["securityContext"]!["runAsUser"]!.GetValue<int>());
            Assert.Equal(1000, container["securityContext"]!["runAsGroup"]!.GetValue<int>());
            Assert.Equal("/app", container["workingDir"]!.GetValue<string>());
            Assert.Equal("/workspace/agentweaver/project", container["env"]![1]!["value"]!.GetValue<string>());
            var podIdentity = Assert.Single(container["env"]!.AsArray(),
                item => item!["name"]!.GetValue<string>() == "AGENTWEAVER_HOST_POD_UID")!;
            Assert.Equal("v1", podIdentity["valueFrom"]!["fieldRef"]!["apiVersion"]!.GetValue<string>());
            Assert.Equal("metadata.uid", podIdentity["valueFrom"]!["fieldRef"]!["fieldPath"]!.GetValue<string>());
            Assert.Null(podIdentity["value"]);
            Assert.Equal("/state", container["volumeMounts"]![1]!["mountPath"]!.GetValue<string>());
            Assert.Equal("/tmp", container["volumeMounts"]![2]!["mountPath"]!.GetValue<string>());
            Assert.Equal("agenthost-runtime-v1", podSpec["volumes"]![3]!["configMap"]!["name"]!.GetValue<string>());
            Assert.Equal(288, podSpec["volumes"]![3]!["configMap"]!["defaultMode"]!.GetValue<int>());
            Assert.Equal("agenthost-runtime-tls", podSpec["volumes"]![4]!["secret"]!["secretName"]!.GetValue<string>());
            Assert.Equal(288, podSpec["volumes"]![4]!["secret"]!["defaultMode"]!.GetValue<int>());
            Assert.Equal("service-backend-ca", podSpec["volumes"]![5]!["configMap"]!["name"]!.GetValue<string>());
            Assert.Equal(288, podSpec["volumes"]![5]!["configMap"]!["defaultMode"]!.GetValue<int>());
            Assert.True(container["volumeMounts"]![3]!["readOnly"]!.GetValue<bool>());
            Assert.True(container["volumeMounts"]![4]!["readOnly"]!.GetValue<bool>());
            Assert.Equal("/var/run/service-backend-ca", container["volumeMounts"]![5]!["mountPath"]!.GetValue<string>());
            Assert.True(container["volumeMounts"]![5]!["readOnly"]!.GetValue<bool>());
            Assert.Equal("HTTPS", container["readinessProbe"]!["httpGet"]!["scheme"]!.GetValue<string>());
            Assert.Equal(8443, container["readinessProbe"]!["httpGet"]!["port"]!.GetValue<int>());
            Assert.Equal(
                (int)Math.Ceiling(options.StartupBudgets.TotalSeconds / 5d),
                container["startupProbe"]!["failureThreshold"]!.GetValue<int>());
            Assert.Contains("\"agentHost\":", pinnedJson);
        }
        else
        {
            Assert.Null(container["env"]);
            Assert.Null(container["readinessProbe"]);
            Assert.DoesNotContain("\"agentHost\"", pinnedJson);
        }
        var claimBody = handler.GetCreated("sandboxclaims");
        Assert.Equal("SandboxClaim", claimBody["kind"]!.GetValue<string>());
        Assert.Equal(
            "extensions.agents.x-k8s.io/v1beta1",
            claimBody["apiVersion"]!.GetValue<string>());
        Assert.Equal(
            "DeleteForeground",
            claimBody["spec"]!["lifecycle"]!["shutdownPolicy"]!.GetValue<string>());
        Assert.False(string.IsNullOrWhiteSpace(
            claimBody["metadata"]!["labels"]!["agentweaver.dev/sandbox-operation"]!.GetValue<string>()));

        handler.AddReadySandbox(provisioned.Resource.ResourceId, leaseCreatedAt);
        var describeRequest = new SandboxDescribeRequest(
            fence,
            provisioned.Resource,
            1,
            provisioned.ProviderBinding,
            leaseCreatedAt);
        var beforeStartedAtProvider = new AgentSandboxProvider(
            options,
            kubernetesClient,
            new FixedTimeProvider(leaseCreatedAt.AddMilliseconds(1500)));
        var startupEvidenceFailure = await Assert.ThrowsAsync<SandboxProviderException>(
            () => beforeStartedAtProvider.DescribeAsync(describeRequest));
        Assert.Equal("sandbox_startup_evidence_invalid_phase_future", startupEvidenceFailure.Code);

        var observation = await provider.DescribeAsync(describeRequest);

        Assert.Equal(SandboxObservedState.Pending, observation.State);
        Assert.True(observation.VmIsolationVerified);
        Assert.True(observation.WorkspaceAttachmentVerified);
        Assert.Null(observation.VerifiedNetworkGeneration);
        var podObservation = Assert.IsType<SandboxPodObservation>(observation.PodObservation);
        Assert.Equal(fence, podObservation.EnvironmentFence);
        Assert.Equal(provisioned.Resource, podObservation.Resource);
        Assert.Equal(operationId, podObservation.ProvisionOperationId);
        Assert.Equal(provisioned.Resource.ResourceId, podObservation.ClaimUid);
        Assert.Equal("sandbox-uid", podObservation.SandboxUid);
        Assert.Equal("sandbox-pod", podObservation.PodName);
        Assert.Equal("pod-uid", podObservation.PodUid);
        Assert.Equal("1", podObservation.PodResourceVersion);
        Assert.Equal(1, podObservation.PodGeneration);
        Assert.Equal("Running", podObservation.PodPhase);
        Assert.Equal(await kubernetesClient.GetClusterIdentityAsync(), podObservation.ClusterIdentity);
        Assert.Equal(new SandboxPodWorkspaceAttachment(
            "agentweaver", "workspace-claim", "workspace-claim-uid",
            "/workspace/agentweaver/project", false), podObservation.WorkspaceAttachment);
        Assert.True(podObservation.IsolationConfigurationVerified);
        Assert.Equal(leaseCreatedAt.AddSeconds(2), podObservation.ObservedAt);
        var longMountPath = "/workspace/agentweaver/" + new string('w', 280);
        var longRequest = NewRequest(1, 1, Guid.NewGuid());
        longRequest = longRequest with
        {
            Workspace = longRequest.Workspace with
            {
                Negotiation = longRequest.Workspace.Negotiation with { MountPath = longMountPath }
            }
        };
        var longHandler = new FakeKubernetesHandler();
        using (var longHttp = new HttpClient(longHandler) { BaseAddress = new Uri("https://kubernetes.example/") })
        {
            var longProvider = new AgentSandboxProvider(options,
                new KubernetesAgentSandboxClient(longHttp, KubernetesTestCaCertificate.Primary),
                new FixedTimeProvider(leaseCreatedAt.AddSeconds(2)));
            var longResource = await longProvider.ProvisionAsync(longRequest);
            longHandler.AddReadySandbox(longResource.Resource.ResourceId, leaseCreatedAt);
            var longObservation = await longProvider.DescribeAsync(new(
                fence, longResource.Resource, 1, longResource.ProviderBinding, leaseCreatedAt));
            Assert.Equal(longMountPath, longObservation.PodObservation!.WorkspaceAttachment!.MountPath);
        }
        var rootOperationId = Guid.NewGuid();
        var rootPlannedResource = SandboxResourceIdentity.CreatePlannedReference(
            candidate.ProviderId,
            candidate.OptionsRevision,
            fence,
            resourceGeneration: 1,
            fencingGeneration: 1,
            rootOperationId);
        var rootWorkspaceSpec = new WorkspaceVolumeSpec(
            workspaceSpec.VolumeId,
            workspaceSpec.ProjectId,
            workspaceSpec.Owner,
            workspaceSpec.EnvironmentId,
            WorkspaceVolumeBindingMode.Environment,
            WorkspaceVolumeAccessMode.ReadWriteMany,
            1,
            workspaceSpec.StorageClass,
            WorkspaceVolumeConsistency.Strict,
            WorkspaceVolumeReclaimPolicy.Retain,
            WorkspaceVolumeOwnerDeletionPolicy.Retain,
            []);
        var rootStorage = new WorkspaceVolumeResource(
            storage.Resource,
            Enum.GetValues<WorkspaceVolumeAccessMode>()
                .Select(WorkspaceVolumeCapabilities.ForAccessMode)
                .Append(WorkspaceVolumeCapabilities.ReadOnlyMount)
                .ToImmutableHashSet(StringComparer.Ordinal),
            storage.ProviderBinding);
        var rootMount = new WorkspaceVolumeMountDeclaration(workspaceReference, "/workspace", ReadOnly: false);
        var rootNegotiation = WorkspaceVolumeAttachmentNegotiator.Negotiate(
            owner.ProjectId,
            owner.EnvironmentId,
            owner.RunId,
            rootWorkspaceSpec,
            rootStorage,
            new WorkspaceVolumeMountManifest([rootMount]),
            rootMount,
            rootPlannedResource,
            fence,
            dataGeneration: 0,
            profile with { Resource = rootPlannedResource },
            WorkspaceVolumeAttachmentProtocol.PersistentVolumeClaim);
        var rootHandler = new FakeKubernetesHandler();
        using (var rootHttp = new HttpClient(rootHandler) { BaseAddress = new Uri("https://kubernetes.example/") })
        {
            var rootProvider = new AgentSandboxProvider(
                options,
                new KubernetesAgentSandboxClient(rootHttp, KubernetesTestCaCertificate.Primary),
                new FixedTimeProvider(leaseCreatedAt.AddSeconds(2)));
            var rootResource = await rootProvider.ProvisionAsync(request with
            {
                OperationId = rootOperationId,
                Workspace = request.Workspace with { Negotiation = rootNegotiation }
            });
            rootHandler.AddReadySandbox(rootResource.Resource.ResourceId, leaseCreatedAt);
            var rootObservation = await rootProvider.DescribeAsync(new(
                fence, rootResource.Resource, 1, rootResource.ProviderBinding, leaseCreatedAt));
            Assert.True(rootObservation.WorkspaceAttachmentVerified);
            Assert.Equal("/workspace", rootObservation.PodObservation!.WorkspaceAttachment!.MountPath);
        }
        var readOnlyOperationId = Guid.NewGuid();
        var readOnlyPlannedResource = SandboxResourceIdentity.CreatePlannedReference(
            candidate.ProviderId, candidate.OptionsRevision, fence,
            resourceGeneration: 1, fencingGeneration: 1, readOnlyOperationId);
        var readOnlyDeclaration = new WorkspaceVolumeMountDeclaration(workspaceReference, "/workspace", ReadOnly: true);
        var readOnlyNegotiation = WorkspaceVolumeAttachmentNegotiator.Negotiate(
            owner.ProjectId, owner.EnvironmentId, owner.RunId, rootWorkspaceSpec, rootStorage,
            new WorkspaceVolumeMountManifest([readOnlyDeclaration]), readOnlyDeclaration,
            readOnlyPlannedResource, fence, dataGeneration: 0,
            profile with { Resource = readOnlyPlannedResource },
            WorkspaceVolumeAttachmentProtocol.PersistentVolumeClaim);
        var readOnlyHandler = new FakeKubernetesHandler();
        using (var readOnlyHttp = new HttpClient(readOnlyHandler) { BaseAddress = new Uri("https://kubernetes.example/") })
        {
            var readOnlyProvider = new AgentSandboxProvider(
                options,
                new KubernetesAgentSandboxClient(readOnlyHttp, KubernetesTestCaCertificate.Primary),
                new FixedTimeProvider(leaseCreatedAt.AddSeconds(2)));
            var readOnlyResource = await readOnlyProvider.ProvisionAsync(request with
            {
                OperationId = readOnlyOperationId,
                Workspace = request.Workspace with { Negotiation = readOnlyNegotiation }
            });
            readOnlyHandler.AddReadySandbox(readOnlyResource.Resource.ResourceId, leaseCreatedAt);
            readOnlyHandler.OmitKubernetesFalseDefaults();
            var readOnlyDescribe = new SandboxDescribeRequest(
                fence, readOnlyResource.Resource, 1, readOnlyResource.ProviderBinding, leaseCreatedAt);
            var readOnlyObservation = await readOnlyProvider.DescribeAsync(readOnlyDescribe);
            Assert.True(readOnlyObservation.WorkspaceAttachmentVerified);
            Assert.True(readOnlyObservation.PodObservation!.WorkspaceAttachment!.ReadOnly);
            // A read-only workspace must stay explicit; an omitted readOnly means writable.
            var workspaceMount = readOnlyHandler.PodSpec["containers"]![0]!["volumeMounts"]!.AsArray()
                .Single(item => (string?)item!["mountPath"] == "/workspace")!.AsObject();
            workspaceMount.Remove("readOnly");
            Assert.False((await readOnlyProvider.DescribeAsync(readOnlyDescribe)).WorkspaceAttachmentVerified);
        }
        foreach (var fault in new[] { "missing", "uid", "resourceVersion" })
        {
            handler.PodReadbackFault = fault;
            var failure = await Assert.ThrowsAsync<SandboxProviderException>(
                () => provider.DescribeAsync(describeRequest));
            Assert.Equal("provider_resource_mismatch", failure.Code);
        }
        handler.PodReadbackFault = null;
        foreach (var fault in new[] { "deleting", "owner", "claim" })
        {
            handler.PodObservationFault = fault;
            await Assert.ThrowsAsync<SandboxProviderException>(() => provider.DescribeAsync(describeRequest));
        }
        foreach (var fault in new[] { "generation", "resourceVersion", "phase" })
        {
            handler.PodObservationFault = fault;
            Assert.Null((await provider.DescribeAsync(describeRequest)).PodObservation);
        }
        handler.PodObservationFault = null;
        handler.PodObservationFault = "mount";
        var withoutMount = await provider.DescribeAsync(describeRequest);
        Assert.False(withoutMount.WorkspaceAttachmentVerified);
        Assert.Null(withoutMount.PodObservation!.WorkspaceAttachment);
        handler.PodObservationFault = null;
        if (agentHostProfile)
        {
            foreach (var fault in new[] { "literal-pod-uid", "wrong-pod-field" })
            {
                handler.PodObservationFault = fault;
                await Assert.ThrowsAsync<SandboxProviderException>(() => provider.DescribeAsync(describeRequest));
            }
            handler.PodObservationFault = "legacy-pod-identity";
            Assert.NotNull((await provider.DescribeAsync(describeRequest)).PodObservation);
            handler.PodObservationFault = null;
        }
        var imageReady = Assert.Single(observation.StartupPhases,
            phase => phase.Phase == SandboxStartupPhase.ImageReady);
        Assert.Equal("sha256:" + new string('a', 64), imageReady.ImageDigest);
        Assert.Equal(1, imageReady.CompressedPullBytes);
        Assert.Equal(leaseCreatedAt.AddSeconds(1), imageReady.ObservedAt);
        Assert.DoesNotContain(
            observation.StartupPhases,
            phase => phase.Phase is SandboxStartupPhase.Configured or SandboxStartupPhase.Ready);
        Assert.Null(observation.StartupFailure);
        if (agentHostProfile)
        {
            handler.EnableRuntimeEndpoint();
            var endpointRequest = new SandboxDescribeRequest(
                fence, provisioned.Resource, 1, provisioned.ProviderBinding, leaseCreatedAt)
            {
                RequireRuntimeEndpoint = true
            };
            handler.SetPodAddress(null);
            handler.OnPodRead = _ => handler.SetPodAddress(null);
            var startupPending = await provider.DescribeStartupOnceAsync(
                endpointRequest, expectedSandboxUid: null, expectedPodUid: null, default);
            Assert.Null(startupPending.Observation.RuntimeEndpoint);
            Assert.Equal("sandbox-uid", startupPending.SandboxUid);
            Assert.Equal("pod-uid", startupPending.PodUid);
            handler.OnPodRead = null;
            handler.SetPodAddressText("10.2.3.4");
            handler.OnPodRead = read =>
            {
                if (read != "readback") return;
                handler.SetResourceVersion("2");
                handler.OnPodRead = null;
            };
            var lateStartupProvider = new AgentSandboxProvider(
                options, kubernetesClient,
                new FixedTimeProvider(leaseCreatedAt.AddSeconds(181)));
            var statusChurn = await lateStartupProvider.DescribeStartupOnceAsync(
                endpointRequest, "sandbox-uid", "pod-uid", default);
            Assert.Null(statusChurn.Observation.RuntimeEndpoint);
            Assert.Null(statusChurn.Observation.PodObservation);
            Assert.Equal(SandboxObservedState.Pending, statusChurn.Observation.State);
            Assert.Null(statusChurn.Observation.StartupFailure);
            Assert.True(statusChurn.Reobserve);
            Assert.Equal(3, statusChurn.Observation.StartupPhases.Length);
            Assert.Equal("sandbox-uid", statusChurn.SandboxUid);
            Assert.Equal("pod-uid", statusChurn.PodUid);
            var freshReread = await lateStartupProvider.DescribeStartupOnceAsync(
                endpointRequest, "sandbox-uid", "pod-uid", default);
            Assert.NotNull(freshReread.Observation.RuntimeEndpoint);
            Assert.NotNull(freshReread.Observation.PodObservation);
            Assert.Null(freshReread.Observation.StartupFailure);
            Assert.False(freshReread.Reobserve);
            handler.SetResourceVersion("1");

            handler.RemoveSandboxStatus();
            var missingStatus = await provider.DescribeStartupOnceAsync(
                endpointRequest, expectedSandboxUid: null, expectedPodUid: null, default,
                allowInitialStatusObservation: true);
            Assert.Equal("sandbox-uid", missingStatus.SandboxUid);
            Assert.Null(missingStatus.PodUid);
            Assert.Equal(SandboxObservedState.Pending, missingStatus.Observation.State);
            var replayMissingStatus = await Assert.ThrowsAsync<SandboxProviderException>(() =>
                provider.DescribeStartupOnceAsync(
                    endpointRequest, expectedSandboxUid: null, expectedPodUid: null, default));
            Assert.Equal("kubernetes_response_invalid", replayMissingStatus.Code);
            var pinnedMissingStatus = await Assert.ThrowsAsync<SandboxProviderException>(() =>
                provider.DescribeStartupOnceAsync(
                    endpointRequest, missingStatus.SandboxUid, missingStatus.PodUid, default));
            Assert.Equal("kubernetes_response_invalid", pinnedMissingStatus.Code);
            var pinnedPodStatusMissing = await Assert.ThrowsAsync<SandboxProviderException>(() =>
                provider.DescribeStartupOnceAsync(
                    endpointRequest, "sandbox-uid", "pod-uid", default));
            Assert.Equal("kubernetes_response_invalid", pinnedPodStatusMissing.Code);
            handler.RestoreSandboxStatus();

            handler.SetSandboxStatus(JsonValue.Create<string?>(null));
            var nullStatus = await Assert.ThrowsAsync<SandboxProviderException>(() =>
                provider.DescribeStartupOnceAsync(
                    endpointRequest, "sandbox-uid", null, default));
            Assert.Equal("kubernetes_response_invalid", nullStatus.Code);
            handler.SetSandboxStatus(JsonValue.Create("malformed"));
            var malformedStatus = await Assert.ThrowsAsync<SandboxProviderException>(() =>
                provider.DescribeStartupOnceAsync(
                    endpointRequest, "sandbox-uid", null, default));
            Assert.Equal("kubernetes_response_invalid", malformedStatus.Code);
            handler.RestoreSandboxStatus();
            var statusRestored = await provider.DescribeStartupOnceAsync(
                endpointRequest, missingStatus.SandboxUid, missingStatus.PodUid, default);
            Assert.Equal("sandbox-uid", statusRestored.SandboxUid);
            Assert.NotNull(statusRestored.Observation.PodObservation);
            Assert.NotNull(statusRestored.Observation.RuntimeEndpoint);

            handler.RemoveSandboxStatus();
            handler.RemoveSandboxOwner();
            var missingOwner = await Assert.ThrowsAsync<SandboxProviderException>(() =>
                provider.DescribeStartupOnceAsync(
                    endpointRequest, expectedSandboxUid: null, expectedPodUid: null, default));
            Assert.Equal("provider_resource_mismatch", missingOwner.Code);
            handler.RestoreSandboxOwner(provisioned.Resource.ResourceId);
            handler.SetSandboxOwnerUid("foreign-claim");
            var foreignOwner = await Assert.ThrowsAsync<SandboxProviderException>(() =>
                provider.DescribeStartupOnceAsync(
                    endpointRequest, expectedSandboxUid: null, expectedPodUid: null, default));
            Assert.Equal("provider_resource_mismatch", foreignOwner.Code);
            handler.RestoreSandboxOwner(provisioned.Resource.ResourceId);

            handler.SetSandboxUid("replacement-sandbox");
            var changedSandbox = await Assert.ThrowsAsync<SandboxProviderException>(() =>
                provider.DescribeStartupOnceAsync(
                    endpointRequest, "sandbox-uid", null, default));
            Assert.Equal("provider_resource_mismatch", changedSandbox.Code);
            handler.SetSandboxUid("sandbox-uid");

            handler.RestoreSandboxStatus();
            handler.RestoreSandboxOwner(provisioned.Resource.ResourceId);
            var originalPods = handler.PodList();
            handler.SetPodList(new JsonObject { ["items"] = new JsonArray() });
            var noPod = await provider.DescribeStartupOnceAsync(
                endpointRequest, expectedSandboxUid: null, expectedPodUid: null, default);
            Assert.Equal("sandbox-uid", noPod.SandboxUid);
            Assert.Null(noPod.PodUid);
            Assert.Null(noPod.Observation.RuntimeEndpoint);
            handler.SetSandboxUid("replacement-sandbox");
            await Assert.ThrowsAsync<SandboxProviderException>(() =>
                provider.DescribeStartupOnceAsync(
                    endpointRequest, noPod.SandboxUid, noPod.PodUid, default));
            handler.SetSandboxUid("sandbox-uid");
            handler.SetPodList(originalPods);

            var ambiguousPods = handler.PodList();
            ambiguousPods["items"]!.AsArray().Add(
                ambiguousPods["items"]![0]!.DeepClone());
            handler.SetPodList(ambiguousPods);
            await Assert.ThrowsAsync<SandboxProviderException>(() =>
                provider.DescribeStartupOnceAsync(
                    endpointRequest, expectedSandboxUid: null, expectedPodUid: null, default));
            handler.SetPodList(originalPods);

            handler.RemovePodGeneration();
            handler.SetPodAddressText("10.2.3.4");
            handler.OnPodRead = read =>
            {
                if (read != "readback") return;
                handler.SetResourceVersion("2");
                handler.OnPodRead = null;
            };
            var withoutGeneration = await provider.DescribeStartupOnceAsync(
                endpointRequest, "sandbox-uid", "pod-uid", default);
            Assert.Equal("pod-uid", withoutGeneration.PodUid);
            Assert.Null(withoutGeneration.Observation.PodObservation);
            Assert.Null(withoutGeneration.Observation.RuntimeEndpoint);
            handler.SetResourceVersion("1");
            handler.SetPodGeneration(1);

            // Set the Pod IP at each read boundary to verify endpoint discovery sees a later assignment.
            foreach (var transition in new[] { "selected", "readback", "next-observation" })
            {
                handler.SetPodAddress(null);
                var claimReads = 0;
                handler.OnPodRead = read =>
                {
                    if (read == "claim") claimReads++;
                    if (transition == "selected" && read == "selected" ||
                        transition == "readback" && read == "readback" ||
                        transition == "next-observation" && read == "claim" && claimReads == 2)
                    {
                        handler.SetPodAddress(JsonValue.Create("10.2.3.4"));
                        handler.OnPodRead = null;
                    }
                };
                var recovered = await provider.DescribeAsync(endpointRequest);
                Assert.Equal(SandboxObservedState.Pending, recovered.State);
                Assert.Equal("10.2.3.4", recovered.RuntimeEndpoint!.PodAddress);
                Assert.True(claimReads >= 1);
            }
            foreach (var fault in new[] { "foreign-service-owner", "foreign-pod-selector", "external-service",
                         "foreign-service-port", "ambiguous-pod-selector", "foreign-dns" })
            {
                handler.SetPodAddress(null);
                handler.SetRuntimeEndpointFault(fault);
                var unavailable = await Assert.ThrowsAsync<SandboxProviderException>(
                    () => provider.DescribeAsync(endpointRequest));
                Assert.Equal("sandbox_runtime_endpoint_unavailable", unavailable.Code);
                handler.SetRuntimeEndpointFault(null);
            }
            foreach (var invalid in new JsonNode?[] { JsonValue.Create(42), JsonValue.Create(" "), JsonValue.Create("127.0.0.1") })
            {
                handler.SetPodAddress(invalid);
                await Assert.ThrowsAsync<SandboxProviderException>(() => provider.DescribeAsync(endpointRequest));
            }
            handler.SetPodAddress(null);
            handler.OnPodRead = read =>
            {
                if (read != "selected") return;
                handler.SetPodAddress(JsonValue.Create(42));
                handler.OnPodRead = null;
            };
            await Assert.ThrowsAsync<SandboxProviderException>(() => provider.DescribeAsync(endpointRequest));

            handler.SetPodAddress(null);
            handler.OnPodRead = read =>
            {
                if (read != "readback") return;
                handler.SetPodAddress(JsonValue.Create("127.0.0.1"));
                handler.OnPodRead = null;
            };
            var invalidReadback = await Assert.ThrowsAsync<SandboxProviderException>(
                () => provider.DescribeAsync(endpointRequest));
            Assert.Equal("sandbox_runtime_endpoint_invalid", invalidReadback.Code);

            handler.SetPodAddress(null);
            handler.SetReceiverEndpoint("https://runtime-receiver.agentweaver.svc.cluster.local:443/runtime/v1/configure");
            var invalidReceiver = await Assert.ThrowsAsync<SandboxProviderException>(
                () => provider.DescribeAsync(endpointRequest));
            Assert.Equal("sandbox_runtime_endpoint_invalid", invalidReceiver.Code);
            handler.SetReceiverEndpoint(
                "https://runtime-receiver.agentweaver.svc.cluster.local:8443/runtime/v1/configure");

            // A changed Pod UID or foreign Service owner on the second claim read must stop endpoint discovery.
            foreach (var change in new[] { "pod", "service" })
            {
                handler.SetPodAddress(null);
                var claimReads = 0;
                handler.OnPodRead = read =>
                {
                    if (read != "claim" || ++claimReads != 2) return;
                    if (change == "pod") handler.SetPodUid("replacement-pod");
                    else handler.SetRuntimeEndpointFault("foreign-service-owner");
                    handler.OnPodRead = null;
                };
                await Assert.ThrowsAsync<SandboxProviderException>(() => provider.DescribeAsync(endpointRequest));
                handler.SetPodUid("pod-uid");
                handler.SetRuntimeEndpointFault(null);
            }
            handler.SetPodAddress(null);
            using (var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(50)))
                await Assert.ThrowsAnyAsync<OperationCanceledException>(
                    () => provider.DescribeAsync(endpointRequest, cancellation.Token));
            if (!cachedImage)
            {
                var timeout = await Assert.ThrowsAsync<SandboxProviderException>(
                    () => provider.DescribeAsync(endpointRequest));
                Assert.Equal("sandbox_runtime_endpoint_unavailable", timeout.Code);
            }
            handler.SetPodAddress(JsonValue.Create("10.2.3.4"));
            var endpointObservation = await provider.DescribeAsync(endpointRequest);
            Assert.Equal(new SandboxRuntimeHttpsEndpoint(
                new("https://sandbox-a.agentweaver.svc.cluster.local:8443/"),
                "10.2.3.4", "pod-uid", "service-uid")
            {
                ReceiverConfigureEndpoint =
                    new("https://runtime-receiver.agentweaver.svc.cluster.local:8443/runtime/v1/configure")
            }, endpointObservation.RuntimeEndpoint);
            Assert.Equal(endpointObservation.RuntimeEndpoint!.PodUid, endpointObservation.PodObservation!.PodUid);
            Assert.Equal(SandboxObservedState.Pending, endpointObservation.State);
            foreach (var fault in new[]
            {
                "foreign-service-owner", "foreign-pod-selector", "foreign-dns",
                "external-service", "foreign-service-port", "ambiguous-pod-selector"
            })
            {
                handler.SetRuntimeEndpointFault(fault);
                var failure = await Record.ExceptionAsync(() => provider.DescribeAsync(endpointRequest));
                Assert.True(failure is SandboxProviderException, $"Fault '{fault}' was not rejected.");
                var unavailable = (SandboxProviderException)failure!;
                Assert.Equal("sandbox_runtime_endpoint_unavailable", unavailable.Code);
                handler.SetRuntimeEndpointFault(null);
            }
        }
        handler.ImageEventPodUid = "different-pod-uid";
        var mismatchedEvent = await provider.DescribeAsync(new(
            fence, provisioned.Resource, 1, provisioned.ProviderBinding, leaseCreatedAt));
        Assert.Equal(SandboxObservedState.Pending, mismatchedEvent.State);
        Assert.Null(mismatchedEvent.RuntimeEndpoint);
        Assert.Null(mismatchedEvent.StartupFailure);
        Assert.DoesNotContain(
            mismatchedEvent.StartupPhases,
            phase => phase.Phase == SandboxStartupPhase.ImageReady);
        Assert.Contains(
            mismatchedEvent.StartupPhases,
            phase => phase.Phase == SandboxStartupPhase.Started);
        handler.ImageEventPodUid = "pod-uid";
        if (agentHostProfile)
        {
            handler.SetPodStateMount("/workspace/agentweaver/project");
            var mismatch = await Assert.ThrowsAsync<SandboxProviderException>(() => provider.DescribeAsync(
                new(fence, provisioned.Resource, 1, provisioned.ProviderBinding, leaseCreatedAt)));
            Assert.Equal("provider_resource_mismatch", mismatch.Code);
            handler.SetPodStateMount("/state");
            handler.SetPodPhase("Failed");
            var failedPod = await provider.DescribeAsync(new(
                fence, provisioned.Resource, 1, provisioned.ProviderBinding, leaseCreatedAt)
            {
                RequireRuntimeEndpoint = true
            });
            Assert.Equal(SandboxObservedState.Failed, failedPod.State);
            Assert.Null(failedPod.RuntimeEndpoint);
            handler.SetPodPhase("Running");
        }

        // Regression for #2621: a real API server omits false omitempty bools from the Pod read-back.
        var apiServerSpec = handler.PodSpec.DeepClone().AsObject();
        handler.OmitKubernetesFalseDefaults();
        Assert.False(handler.PodSpec.ContainsKey("hostNetwork"));
        var omittedRequest = new SandboxDescribeRequest(
            fence, provisioned.Resource, 1, provisioned.ProviderBinding, leaseCreatedAt)
        {
            RequireRuntimeEndpoint = agentHostProfile
        };
        var omitted = await provider.DescribeAsync(omittedRequest);
        Assert.True(omitted.VmIsolationVerified);
        Assert.True(omitted.WorkspaceAttachmentVerified);
        Assert.False(omitted.PodObservation!.WorkspaceAttachment!.ReadOnly);
        Assert.Null(omitted.StartupFailure);
        Assert.Equal(3, omitted.StartupPhases.Length);
        if (agentHostProfile)
            Assert.NotNull(omitted.RuntimeEndpoint);
        // A string value is malformed; it must not verify VM isolation.
        handler.PodSpec["hostNetwork"] = "false";
        Assert.False((await provider.DescribeAsync(omittedRequest)).VmIsolationVerified);
        handler.PodSpec.Remove("hostNetwork");
        if (agentHostProfile)
        {
            foreach (var readOnlyMount in new[] { "agenthost-configuration", "agenthost-tls" })
            {
                var observedMount = handler.PodSpec["containers"]![0]!["volumeMounts"]!.AsArray()
                    .Single(item => (string?)item!["name"] == readOnlyMount)!.AsObject();
                observedMount.Remove("readOnly");
                var readOnlyFailure = await Assert.ThrowsAsync<SandboxProviderException>(
                    () => provider.DescribeAsync(omittedRequest));
                Assert.Equal("provider_resource_mismatch", readOnlyFailure.Code);
                observedMount["readOnly"] = true;
            }
        }
        handler.PodSpec.Clear();
        foreach (var property in apiServerSpec.ToArray())
        {
            apiServerSpec.Remove(property.Key);
            handler.PodSpec[property.Key] = property.Value;
        }

        handler.SetPodImageId(
            "ghcr.io/agentweaver/agenthost@sha256:bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb");
        var mismatchedImage = await provider.DescribeAsync(new SandboxDescribeRequest(
            fence,
            provisioned.Resource,
            1,
            provisioned.ProviderBinding,
            leaseCreatedAt));
        Assert.DoesNotContain(
            mismatchedImage.StartupPhases,
            phase => phase.Phase is SandboxStartupPhase.ImageReady or SandboxStartupPhase.Started);
        handler.SetPodImageId(
            "ghcr.io/agentweaver/agenthost@sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa");

        var lateProvider = new AgentSandboxProvider(
            options,
            kubernetesClient,
            new FixedTimeProvider(leaseCreatedAt.AddSeconds(181)));
        var lateRequest = new SandboxDescribeRequest(
            fence, provisioned.Resource, 1, provisioned.ProviderBinding, leaseCreatedAt)
        {
            RequireRuntimeEndpoint = agentHostProfile
        };
        var lateObservation = await lateProvider.DescribeAsync(lateRequest);
        Assert.Equal(SandboxObservedState.Pending, lateObservation.State);
        Assert.Null(lateObservation.StartupFailure);
        Assert.Equal(agentHostProfile, lateObservation.RuntimeEndpoint is not null);

        var receipt = await provider.ReleaseAsync(new SandboxReleaseRequest(
            fence,
            provisioned.Resource,
            1,
            provisioned.ProviderBinding,
            "release-a"));

        Assert.Equal(SandboxReleaseDisposition.Released, receipt.Disposition);
        Assert.Equal(3, handler.DeleteUidPreconditions.Count);
        Assert.All(handler.DeleteUidPreconditions, Assert.True);

        var resumableRequest = NewRequest(2, 2, Guid.NewGuid());
        handler.FailNextClaimCreate = true;
        var partialProvision = await Assert.ThrowsAsync<SandboxProviderException>(
            () => provider.ProvisionAsync(resumableRequest));
        Assert.True(partialProvision.EffectMayHaveApplied);
        Assert.Equal(5, handler.CreateCount);
        var resumed = await provider.ProvisionAsync(resumableRequest);
        Assert.Equal(6, handler.CreateCount);
        var resumedReceipt = await provider.ReleaseAsync(new SandboxReleaseRequest(
            fence,
            resumed.Resource,
            2,
            resumed.ProviderBinding,
            "release-resumed"));
        Assert.Equal(SandboxReleaseDisposition.Released, resumedReceipt.Disposition);

        var retiringRequest = NewRequest(3, 3, Guid.NewGuid());
        handler.FailNextClaimCreate = true;
        _ = await Assert.ThrowsAsync<SandboxProviderException>(() =>
            provider.ProvisionAsync(retiringRequest));
        var recoveryIntent = new SandboxLeaseProvisionIntent(
            AgentSandboxProviderMetadata.ProviderId,
            AgentSandboxProviderMetadata.AdapterVersion.ToString(),
            options.OptionsSchemaVersion,
            options.OptionsRevision,
            JsonSerializer.SerializeToElement(options, new JsonSerializerOptions(JsonSerializerDefaults.Web)),
            Json("{\"providers\":[]}"),
            JsonSerializer.SerializeToElement(new
            {
                contractVersion = 1,
                request = new
                {
                    volumeId = "workspace-a",
                    volumeResourceGeneration = 1,
                    dataGeneration = 0,
                    mountPath = "/workspace/agentweaver/project",
                    readOnly = false,
                    networkPolicyGeneration = 1,
                    idempotencyKey = "provision-c"
                },
                workspace = retiringRequest.Workspace,
                egressSelectorLabels = retiringRequest.EgressSelectorLabels,
                workspaceAttachmentTransitionRevision = 2
            }, RecoveryJsonOptions()));
        var now = DateTimeOffset.UtcNow;
        var partialLease = new SandboxLeaseSnapshot(
            fence,
            3,
            3,
            4,
            retiringRequest.OperationId,
            SandboxLeaseState.Releasing,
            recoveryIntent,
            ProvisionedResource: null,
            SandboxRetirementReason.AuthorizedAbandon,
            TerminalEvidence: null,
            "actor-a",
            1,
            "release-partial",
            IsCurrent: true,
            now)
        {
            RetiringIssuer = "https://projects.example",
            ProviderRequestFingerprint = new string('a', 64),
            LeaseRevision = 4,
            LeaseExpiresAt = now.AddSeconds(60)
        };
        var partialReleaseRequest = new SandboxPartialReleaseRequest(fence, partialLease).Validate();
        handler.DeleteUidPreconditions.Clear();
        var partialRelease = await provider.ReleasePartialAsync(partialReleaseRequest);

        Assert.Equal(SandboxReleaseDisposition.Released, partialRelease.Disposition);
        Assert.Equal("resource-uid-7", partialRelease.TemplateUid);
        Assert.Equal("resource-uid-8", partialRelease.WarmPoolUid);
        Assert.Equal(2, handler.DeleteUidPreconditions.Count);
        Assert.All(handler.DeleteUidPreconditions, Assert.True);
        Assert.Equal(8, handler.CreateCount);
    }

    [Fact]
    public async Task ConfirmReleaseAbsentReturnsKnownOwnedAbsentWithoutDeletesOnlyWhenAllOwnedObjectsAreGone()
    {
        var (handler, provider, fence, request) = CreateConfirmAbsentContext(Guid.NewGuid());

        var provisioned = await provider.ProvisionAsync(request);
        var releaseRequest = new SandboxReleaseRequest(
            fence,
            provisioned.Resource,
            1,
            provisioned.ProviderBinding,
            "release-confirm-absent").Validate();

        // While the claim still exists, read-only confirmation returns null and sends no DELETE.
        handler.DeleteUidPreconditions.Clear();
        Assert.Null(await provider.ConfirmReleaseAbsentAsync(releaseRequest));
        Assert.Empty(handler.DeleteUidPreconditions);

        // Release deletes claim, pool, and template.
        var released = await provider.ReleaseAsync(releaseRequest);
        Assert.Equal(SandboxReleaseDisposition.Released, released.Disposition);
        handler.DeleteUidPreconditions.Clear();

        // Now all objects are absent: read-only confirmation returns KnownOwnedAbsent with zero deletes.
        var confirmed = await provider.ConfirmReleaseAbsentAsync(releaseRequest);
        Assert.NotNull(confirmed);
        Assert.Equal(SandboxReleaseDisposition.KnownOwnedAbsent, confirmed.Disposition);
        Assert.Equal(releaseRequest.Resource, confirmed.Resource);
        Assert.Equal("release-confirm-absent", confirmed.IdempotencyKey);
        Assert.Empty(handler.DeleteUidPreconditions);
    }

    [Theory]
    [InlineData("claim")]
    [InlineData("pool")]
    [InlineData("template")]
    [InlineData("claim-sandbox")]
    [InlineData("claim-pod")]
    [InlineData("op-sandbox")]
    [InlineData("op-pod")]
    public async Task ConfirmReleaseAbsentReturnsNullWhenAnySurvivorOrReplacementExists(string survivorKind)
    {
        var operationId = Guid.NewGuid();
        var (handler, provider, fence, request) = CreateConfirmAbsentContext(operationId);
        var provisioned = await provider.ProvisionAsync(request);
        var releaseRequest = new SandboxReleaseRequest(
            fence,
            provisioned.Resource,
            1,
            provisioned.ProviderBinding,
            "release-survivor").Validate();
        await provider.ReleaseAsync(releaseRequest);
        handler.DeleteUidPreconditions.Clear();

        var descriptor = JsonSerializer.Deserialize<JsonElement>(
            provisioned.ProviderBinding.ReleaseDescriptor.GetRawText());
        var claimName = descriptor.GetProperty("claimName").GetString()!;
        var poolName = descriptor.GetProperty("warmPoolName").GetString()!;
        var templateName = descriptor.GetProperty("templateName").GetString()!;
        var ownerFingerprint = descriptor.GetProperty("ownerFingerprint").GetString()!;
        var opLabel = operationId.ToString("N");

        switch (survivorKind)
        {
            case "claim":
                handler.AddResource(
                    $"apis/extensions.agents.x-k8s.io/v1beta1/namespaces/agentweaver/sandboxclaims/{claimName}",
                    new JsonObject { ["metadata"] = new JsonObject { ["name"] = claimName, ["uid"] = "replacement-claim-uid" } });
                break;
            case "pool":
                handler.AddResource(
                    $"apis/extensions.agents.x-k8s.io/v1beta1/namespaces/agentweaver/sandboxwarmpools/{poolName}",
                    new JsonObject { ["metadata"] = new JsonObject { ["name"] = poolName, ["uid"] = "replacement-pool-uid" } });
                break;
            case "template":
                handler.AddResource(
                    $"apis/extensions.agents.x-k8s.io/v1beta1/namespaces/agentweaver/sandboxtemplates/{templateName}",
                    new JsonObject { ["metadata"] = new JsonObject { ["name"] = templateName, ["uid"] = "replacement-template-uid" } });
                break;
            case "claim-sandbox":
                handler.SandboxesListOverride = new JsonArray
                {
                    new JsonObject
                    {
                        ["metadata"] = new JsonObject
                        {
                            ["name"] = "survivor-sandbox",
                            ["uid"] = "survivor-sandbox-uid",
                            ["ownerReferences"] = new JsonArray
                            {
                                new JsonObject { ["controller"] = true, ["uid"] = provisioned.Resource.ResourceId }
                            }
                        }
                    }
                };
                break;
            case "claim-pod":
                handler.SetPodList(new JsonObject
                {
                    ["items"] = new JsonArray
                    {
                        new JsonObject
                        {
                            ["metadata"] = new JsonObject
                            {
                                ["name"] = "survivor-pod",
                                ["labels"] = new JsonObject
                                {
                                    ["agents.x-k8s.io/claim-uid"] = provisioned.Resource.ResourceId
                                }
                            }
                        }
                    }
                });
                break;
            case "op-sandbox":
                handler.SandboxesListOverride = new JsonArray
                {
                    new JsonObject
                    {
                        ["metadata"] = new JsonObject
                        {
                            ["name"] = "op-sandbox",
                            ["uid"] = "op-sandbox-uid",
                            ["labels"] = new JsonObject
                            {
                                ["agentweaver.dev/managed-sandbox"] = "true",
                                ["agentweaver.dev/sandbox-owner"] = ownerFingerprint,
                                ["agentweaver.dev/sandbox-operation"] = opLabel
                            }
                        }
                    }
                };
                break;
            case "op-pod":
                handler.SetPodList(new JsonObject
                {
                    ["items"] = new JsonArray
                    {
                        new JsonObject
                        {
                            ["metadata"] = new JsonObject
                            {
                                ["name"] = "op-pod",
                                ["labels"] = new JsonObject
                                {
                                    ["agentweaver.dev/managed-sandbox"] = "true",
                                    ["agentweaver.dev/sandbox-owner"] = ownerFingerprint,
                                    ["agentweaver.dev/sandbox-operation"] = opLabel
                                }
                            }
                        }
                    }
                });
                break;
        }

        Assert.Null(await provider.ConfirmReleaseAbsentAsync(releaseRequest));
        Assert.Empty(handler.DeleteUidPreconditions);
    }

    [Fact]
    public async Task ConfirmReleaseAbsentFailsOnListErrorCancellationOrClusterMismatch()
    {
        var (handler, provider, fence, request) = CreateConfirmAbsentContext(Guid.NewGuid());
        var provisioned = await provider.ProvisionAsync(request);
        var releaseRequest = new SandboxReleaseRequest(
            fence,
            provisioned.Resource,
            1,
            provisioned.ProviderBinding,
            "release-errors").Validate();
        await provider.ReleaseAsync(releaseRequest);

        handler.FailGetOrListPath = "apis/agents.x-k8s.io/v1beta1/namespaces/agentweaver/sandboxes";
        await Assert.ThrowsAsync<SandboxProviderException>(() =>
            provider.ConfirmReleaseAbsentAsync(releaseRequest));
        handler.FailGetOrListPath = null;

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            provider.ConfirmReleaseAbsentAsync(releaseRequest, cts.Token));

        handler.ClusterNamespaceUid = null;
        var otherClusterProvider = new AgentSandboxProvider(
            new AgentSandboxOptions(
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
                new(30, 30, 30, 30, 30, 120)),
            new KubernetesAgentSandboxClient(
                new HttpClient(handler) { BaseAddress = new Uri("https://kubernetes.example/") },
                KubernetesTestCaCertificate.Other),
            TimeProvider.System);
        var mismatch = await Assert.ThrowsAsync<SandboxProviderException>(() =>
            otherClusterProvider.ConfirmReleaseAbsentAsync(releaseRequest));
        Assert.Equal("provider_binding_mismatch", mismatch.Code);
    }

    [Theory]
    [InlineData("empty-404")]
    [InlineData("plain-text-404")]
    [InlineData("wrong-name")]
    [InlineData("wrong-kind")]
    [InlineData("wrong-group")]
    public async Task ConfirmReleaseAbsentFailsClosedOnUnservedOrAmbiguous404(string mode)
    {
        var (handler, provider, fence, request) = CreateConfirmAbsentContext(Guid.NewGuid());
        var provisioned = await provider.ProvisionAsync(request);
        var releaseRequest = new SandboxReleaseRequest(
            fence,
            provisioned.Resource,
            1,
            provisioned.ProviderBinding,
            "release-ambiguous-404").Validate();
        await provider.ReleaseAsync(releaseRequest);

        handler.NotFoundResponseOverride = path =>
        {
            if (!path.Contains("/sandboxclaims/", StringComparison.Ordinal))
                return null;
            return mode switch
            {
                "empty-404" => new HttpResponseMessage(HttpStatusCode.NotFound),
                "plain-text-404" => new HttpResponseMessage(HttpStatusCode.NotFound)
                {
                    Content = new StringContent("404 page not found", Encoding.UTF8, "text/plain")
                },
                "wrong-name" => new HttpResponseMessage(HttpStatusCode.NotFound)
                {
                    Content = new StringContent(JsonSerializer.Serialize(new
                    {
                        kind = "Status",
                        apiVersion = "v1",
                        status = "Failure",
                        reason = "NotFound",
                        code = 404,
                        details = new { name = "other-claim", group = "extensions.agents.x-k8s.io", kind = "sandboxclaims" }
                    }), Encoding.UTF8, "application/json")
                },
                "wrong-kind" => new HttpResponseMessage(HttpStatusCode.NotFound)
                {
                    Content = new StringContent(JsonSerializer.Serialize(new
                    {
                        kind = "Status",
                        apiVersion = "v1",
                        status = "Failure",
                        reason = "NotFound",
                        code = 404,
                        details = new { name = path.Split('/')[^1], group = "extensions.agents.x-k8s.io", kind = "sandboxwarmpools" }
                    }), Encoding.UTF8, "application/json")
                },
                "wrong-group" => new HttpResponseMessage(HttpStatusCode.NotFound)
                {
                    Content = new StringContent(JsonSerializer.Serialize(new
                    {
                        kind = "Status",
                        apiVersion = "v1",
                        status = "Failure",
                        reason = "NotFound",
                        code = 404,
                        details = new { name = path.Split('/')[^1], group = "other.group", kind = "sandboxclaims" }
                    }), Encoding.UTF8, "application/json")
                },
                _ => null
            };
        };

        await Assert.ThrowsAsync<SandboxProviderException>(() =>
            provider.ConfirmReleaseAbsentAsync(releaseRequest));
    }

    private static (
        FakeKubernetesHandler Handler,
        AgentSandboxProvider Provider,
        EnvironmentGenerationFence Fence,
        SandboxProvisionRequest Request) CreateConfirmAbsentContext(Guid operationId)
    {
        var options = new AgentSandboxOptions(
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
            new(30, 30, 30, 30, 30, 120));
        var handler = new FakeKubernetesHandler();
        var provider = new AgentSandboxProvider(
            options,
            new KubernetesAgentSandboxClient(
                new HttpClient(handler) { BaseAddress = new Uri("https://kubernetes.example/") },
                KubernetesTestCaCertificate.Primary),
            TimeProvider.System);
        var owner = new EnvironmentOwnerIdentity("tenant-a", "project-a", "run-a", "environment-a");
        var fence = new EnvironmentGenerationFence(owner, 1);
        var registration = AgentSandboxProviderMetadata.CreateRegistration(options);
        var catalog = ProviderCatalog.Create(
            [registration],
            [new ProviderSelection(ProviderSeam.Sandbox, registration.Descriptor.Id)],
            []);
        Assert.True(catalog.IsSuccess);
        var resolution = new ProviderResolver(catalog.Value!).Resolve(new ProviderResolutionRequest(
            ProviderSeam.Sandbox,
            null,
            AgentSandboxProviderMetadata.AdapterVersion,
            options.OptionsSchemaVersion,
            registration.Descriptor.AdvertisedCapabilities));
        Assert.True(resolution.IsSuccess);
        var candidate = resolution.Value!.Candidate!;
        var storageResource = new ProviderResourceRef(
            ProviderSeam.Storage,
            "azure-files-csi",
            "workspace-claim-uid",
            1);
        var plannedResource = SandboxResourceIdentity.CreatePlannedReference(
            candidate.ProviderId,
            candidate.OptionsRevision,
            fence,
            1,
            1,
            operationId);
        var workspaceSpec = new WorkspaceVolumeSpec(
            "workspace-a",
            owner.ProjectId,
            new WorkspaceVolumeOwner(WorkspaceVolumeOwnerKind.Run, owner.RunId),
            owner.EnvironmentId,
            WorkspaceVolumeBindingMode.Environment,
            WorkspaceVolumeAccessMode.ReadWriteOnce,
            10,
            "azure-files",
            WorkspaceVolumeConsistency.Strict,
            WorkspaceVolumeReclaimPolicy.Delete,
            WorkspaceVolumeOwnerDeletionPolicy.Delete,
            []);
        var workspaceReference = new WorkspaceVolumeReference(owner.ProjectId, "workspace-a", 1);
        var mount = new WorkspaceVolumeMountDeclaration(
            workspaceReference,
            "/workspace/agentweaver/project",
            ReadOnly: false);
        var storageBinding = new WorkspaceVolumeProviderBindingSnapshot(
            storageResource.ProviderId,
            "1.0.0",
            1,
            "storage-options-1",
            Json("{\"namespace\":\"agentweaver\"}"),
            Json("{\"namespace\":\"agentweaver\",\"claimName\":\"workspace-claim\",\"claimUid\":\"workspace-claim-uid\"}"));
        var storage = new WorkspaceVolumeResource(
            storageResource,
            ImmutableHashSet.Create(
                StringComparer.Ordinal,
                WorkspaceVolumeCapabilities.ReadWriteOnce,
                WorkspaceVolumeCapabilities.ReadOnlyMount),
            storageBinding);
        var profile = new WorkspaceSandboxAttachmentProfile(
            plannedResource,
            Enum.GetValues<WorkspaceVolumeAccessMode>().ToImmutableHashSet(),
            ImmutableHashSet.Create(WorkspaceVolumeAttachmentProtocol.PersistentVolumeClaim),
            ImmutableHashSet.Create(StringComparer.Ordinal, storageResource.ProviderId),
            SupportsReadOnlyMounts: true);
        var negotiation = WorkspaceVolumeAttachmentNegotiator.Negotiate(
            owner.ProjectId,
            owner.EnvironmentId,
            owner.RunId,
            workspaceSpec,
            storage,
            new WorkspaceVolumeMountManifest([mount]),
            mount,
            plannedResource,
            fence,
            dataGeneration: 0,
            profile,
            WorkspaceVolumeAttachmentProtocol.PersistentVolumeClaim);
        var attachmentDescriptor = JsonSerializer.SerializeToElement(
            new AgentSandboxPersistentVolumeClaimAttachment(
                1,
                storageResource.ProviderId,
                "agentweaver",
                "workspace-claim",
                "workspace-claim-uid"));
        var request = new SandboxProvisionRequest(
            fence,
            candidate,
            1,
            1,
            operationId,
            ImmutableDictionary.CreateRange(
                StringComparer.Ordinal,
                [new KeyValuePair<string, string>("egress.example/selector", "environment-a")]),
            new SandboxWorkspaceAttachment(negotiation, attachmentDescriptor));
        return (handler, provider, fence, request);
    }

    private static (
        FakeKubernetesHandler Handler,
        AgentSandboxProvider Provider,
        EnvironmentGenerationFence Fence,
        SandboxProvisionRequest Request) CreateStatusRereadContext(DateTimeOffset leaseCreatedAt)
    {
        var (_, _, fence, request) = CreateConfirmAbsentContext(Guid.NewGuid());
        var options = new AgentSandboxOptions(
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
            AgentHost = new("agenthost-runtime-v1", "agenthost-runtime-tls")
        };
        var handler = new FakeKubernetesHandler();
        var provider = new AgentSandboxProvider(
            options,
            new KubernetesAgentSandboxClient(
                new HttpClient(handler) { BaseAddress = new Uri("https://kubernetes.example/") },
                KubernetesTestCaCertificate.Primary),
            new FixedTimeProvider(leaseCreatedAt.AddSeconds(2)));
        var registration = AgentSandboxProviderMetadata.CreateRegistration(options);
        var catalog = ProviderCatalog.Create(
            [registration],
            [new ProviderSelection(ProviderSeam.Sandbox, registration.Descriptor.Id)],
            []);
        var candidate = new ProviderResolver(catalog.Value!).Resolve(new ProviderResolutionRequest(
            ProviderSeam.Sandbox,
            null,
            AgentSandboxProviderMetadata.AdapterVersion,
            options.OptionsSchemaVersion,
            registration.Descriptor.AdvertisedCapabilities)).Value!.Candidate!;
        return (handler, provider, fence, request with { Candidate = candidate });
    }

    [Fact]
    public async Task DescribeAsyncWithAllowPodStatusRereadRetriesStatusChurnAndKeepsStrictReadsUntouched()
    {
        var leaseCreatedAt = DateTimeOffset.Parse("2026-10-06T12:00:00Z");
        var (handler, provider, fence, request) = CreateStatusRereadContext(leaseCreatedAt);
        var provisioned = await provider.ProvisionAsync(request);
        handler.AddReadySandbox(provisioned.Resource.ResourceId, leaseCreatedAt);
        handler.EnableRuntimeEndpoint();
        handler.SetPodAddressText("10.2.3.4");
        handler.SetResourceVersion("1");

        var strictRequest = new SandboxDescribeRequest(
            fence, provisioned.Resource, 1, provisioned.ProviderBinding, leaseCreatedAt)
        {
            RequireRuntimeEndpoint = true
        };
        handler.OnPodRead = read =>
        {
            if (read != "readback") return;
            handler.SetResourceVersion("2");
            handler.OnPodRead = null;
        };
        var strictFailure = await Assert.ThrowsAsync<SandboxProviderException>(
            () => provider.DescribeAsync(strictRequest));
        Assert.Equal("provider_resource_mismatch", strictFailure.Code);

        handler.SetResourceVersion("1");
        var claimReads = 0;
        var readbackReads = 0;
        handler.OnPodRead = read =>
        {
            if (read == "claim") claimReads++;
            if (read != "readback") return;
            readbackReads++;
            if (readbackReads == 1)
                handler.SetResourceVersion("2");
        };
        var optInRequest = strictRequest with { AllowPodStatusReread = true };
        var observation = await provider.DescribeAsync(optInRequest);
        Assert.Equal(2, claimReads);
        Assert.Equal(2, readbackReads);
        Assert.Equal("2", observation.PodObservation!.PodResourceVersion);
        Assert.Equal("pod-uid", observation.RuntimeEndpoint!.PodUid);
        Assert.Equal("service-uid", observation.RuntimeEndpoint.ServiceUid);
        Assert.Equal("10.2.3.4", observation.RuntimeEndpoint.PodAddress);
    }

    [Theory]
    [InlineData("replacement-service")]
    [InlineData("service-selector")]
    [InlineData("pod-spec")]
    [InlineData("pod-generation")]
    [InlineData("missing-claim")]
    [InlineData("missing-sandbox")]
    [InlineData("missing-pod")]
    [InlineData("ambiguous-pod")]
    public async Task DescribeAsyncWithAllowPodStatusRereadRejectsDriftBetweenRetries(string drift)
    {
        var leaseCreatedAt = DateTimeOffset.Parse("2026-10-06T12:00:00Z");
        var (handler, provider, fence, request) = CreateStatusRereadContext(leaseCreatedAt);
        var provisioned = await provider.ProvisionAsync(request);
        handler.AddReadySandbox(provisioned.Resource.ResourceId, leaseCreatedAt);
        handler.EnableRuntimeEndpoint();
        handler.SetPodAddressText("10.2.3.4");
        handler.SetResourceVersion("1");

        var optInRequest = new SandboxDescribeRequest(
            fence, provisioned.Resource, 1, provisioned.ProviderBinding, leaseCreatedAt)
        {
            RequireRuntimeEndpoint = true,
            AllowPodStatusReread = true
        };
        var claimReads = 0;
        handler.OnPodRead = read =>
        {
            if (read == "readback" && claimReads == 1)
            {
                handler.SetResourceVersion("2");
                if (drift == "missing-claim")
                {
                    handler.RemoveClaim();
                    handler.OnPodRead = null;
                }
                else if (drift == "missing-sandbox")
                {
                    handler.RemoveSandbox();
                    handler.OnPodRead = null;
                }
                return;
            }
            if (read != "claim") return;
            claimReads++;
            if (claimReads != 2) return;
            switch (drift)
            {
                case "replacement-service":
                    handler.SetServiceUid("replacement-service-uid");
                    break;
                case "service-selector":
                    handler.SetPodLabel("service.example/alt", "v1");
                    handler.SetServiceSelector("service.example/alt", "v1");
                    break;
                case "pod-spec":
                    handler.PodSpec["activeDeadlineSeconds"] = 600;
                    break;
                case "pod-generation":
                    handler.SetPodGeneration(2);
                    break;
                case "missing-pod":
                    handler.SetPodList(new JsonObject { ["items"] = new JsonArray() });
                    break;
                case "ambiguous-pod":
                    var pods = handler.PodList();
                    pods["items"]!.AsArray().Add(pods["items"]![0]!.DeepClone());
                    handler.SetPodList(pods);
                    break;
            }
            handler.OnPodRead = null;
        };

        var failure = await Assert.ThrowsAsync<SandboxProviderException>(
            () => provider.DescribeAsync(optInRequest));
        Assert.Equal("provider_resource_mismatch", failure.Code);
    }

    [Theory]
    [InlineData("missing-pod", SandboxObservedState.Pending)]
    [InlineData("ambiguous-pod", SandboxObservedState.Pending)]
    [InlineData("missing-sandbox", SandboxObservedState.Pending)]
    [InlineData("missing-claim", SandboxObservedState.Pending)]
    public async Task DescribeAsyncPreservesPendingAndAbsentBehaviorAfterAddressPendingWithoutStatusRereadPin(
        string transition, SandboxObservedState expectedState)
    {
        var leaseCreatedAt = DateTimeOffset.Parse("2026-10-06T12:00:00Z");
        var (handler, provider, fence, request) = CreateStatusRereadContext(leaseCreatedAt);
        var provisioned = await provider.ProvisionAsync(request);
        handler.AddReadySandbox(provisioned.Resource.ResourceId, leaseCreatedAt);
        handler.EnableRuntimeEndpoint();
        handler.SetPodAddress(null);

        var optInRequest = new SandboxDescribeRequest(
            fence, provisioned.Resource, 1, provisioned.ProviderBinding, leaseCreatedAt)
        {
            RequireRuntimeEndpoint = true,
            AllowPodStatusReread = true
        };
        var claimReads = 0;
        handler.OnPodRead = read =>
        {
            if (read == "readback" && claimReads == 1)
            {
                if (transition == "missing-claim")
                {
                    handler.RemoveClaim();
                    handler.OnPodRead = null;
                }
                else if (transition == "missing-sandbox")
                {
                    handler.RemoveSandbox();
                    handler.OnPodRead = null;
                }
                return;
            }
            if (read != "claim") return;
            claimReads++;
            if (claimReads != 2) return;
            switch (transition)
            {
                case "missing-pod":
                    handler.SetPodList(new JsonObject { ["items"] = new JsonArray() });
                    break;
                case "ambiguous-pod":
                    var pods = handler.PodList();
                    pods["items"]!.AsArray().Add(pods["items"]![0]!.DeepClone());
                    handler.SetPodList(pods);
                    break;
            }
            handler.OnPodRead = null;
        };

        var observation = await provider.DescribeAsync(optInRequest);
        Assert.Equal(expectedState, observation.State);
    }

    [Theory]
    [InlineData("deleting")]
    [InlineData("selector-label")]
    [InlineData("address-changed")]
    [InlineData("missing-generation")]
    [InlineData("spec-changed")]
    public async Task DescribeAsyncWithAllowPodStatusRereadRejectsDisqualifiedLastRead(string fault)
    {
        var leaseCreatedAt = DateTimeOffset.Parse("2026-10-06T12:00:00Z");
        var (handler, provider, fence, request) = CreateStatusRereadContext(leaseCreatedAt);
        var provisioned = await provider.ProvisionAsync(request);
        handler.AddReadySandbox(provisioned.Resource.ResourceId, leaseCreatedAt);
        handler.EnableRuntimeEndpoint();
        handler.SetPodAddressText("10.2.3.4");
        handler.SetResourceVersion("1");

        var optInRequest = new SandboxDescribeRequest(
            fence, provisioned.Resource, 1, provisioned.ProviderBinding, leaseCreatedAt)
        {
            RequireRuntimeEndpoint = true,
            AllowPodStatusReread = true
        };
        handler.OnPodRead = read =>
        {
            if (read != "readback") return;
            handler.SetResourceVersion("2");
            switch (fault)
            {
                case "deleting":
                    handler.SetPodDeletionTimestamp("2026-10-06T12:00:05Z");
                    break;
                case "selector-label":
                    handler.SetPodLabel("egress.example/selector", "other");
                    break;
                case "address-changed":
                    handler.SetPodAddressText("10.2.3.99");
                    break;
                case "missing-generation":
                    handler.RemovePodGeneration();
                    break;
                case "spec-changed":
                    handler.PodSpec["activeDeadlineSeconds"] = 600;
                    break;
            }
            handler.OnPodRead = null;
        };

        var failure = await Assert.ThrowsAsync<SandboxProviderException>(
            () => provider.DescribeAsync(optInRequest));
        Assert.Equal("provider_resource_mismatch", failure.Code);
    }

    [Fact]
    public async Task DescribeAsyncWithAllowPodStatusRereadExpiresWaitAndHonorsCallerCancellation()
    {
        var leaseCreatedAt = DateTimeOffset.Parse("2026-10-06T12:00:00Z");
        var (handler, provider, fence, request) = CreateStatusRereadContext(leaseCreatedAt);
        var provisioned = await provider.ProvisionAsync(request);
        handler.AddReadySandbox(provisioned.Resource.ResourceId, leaseCreatedAt);
        handler.EnableRuntimeEndpoint();
        handler.SetPodAddressText("10.2.3.4");

        var optInRequest = new SandboxDescribeRequest(
            fence, provisioned.Resource, 1, provisioned.ProviderBinding, leaseCreatedAt)
        {
            RequireRuntimeEndpoint = true,
            AllowPodStatusReread = true
        };

        var version = 1;
        handler.SetResourceVersion("1");
        handler.OnPodRead = read =>
        {
            if (read == "readback")
                handler.SetResourceVersion((++version).ToString(System.Globalization.CultureInfo.InvariantCulture));
        };
        using (var cancelSource = new CancellationTokenSource(TimeSpan.FromMilliseconds(150)))
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => provider.DescribeAsync(optInRequest, cancelSource.Token));
        }

        version = 1;
        handler.SetResourceVersion("1");
        var expired = await Assert.ThrowsAsync<SandboxProviderException>(
            () => provider.DescribeAsync(optInRequest));
        Assert.Equal("sandbox_runtime_endpoint_unavailable", expired.Code);
        Assert.True(version >= 3);
    }

    private static JsonSerializerOptions RecoveryJsonOptions()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        options.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase));
        return options;
    }

    private static JsonElement Json(string value)
    {
        using var document = JsonDocument.Parse(value);
        return document.RootElement.Clone();
    }

    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }

    private sealed class FakeKubernetesHandler : HttpMessageHandler
    {
        private readonly Dictionary<string, JsonNode> _resources = new(StringComparer.Ordinal);
        private JsonNode? _podList;
        private DateTimeOffset? _imageEventTime;
        private string? _runtimeClassJsonOverride;
        public Dictionary<string, string> Logs { get; } = new(StringComparer.Ordinal);

        public int CreateCount { get; private set; }
        public int PodCreateCount { get; private set; }
        public int RequestCount { get; private set; }
        public List<bool> DeleteUidPreconditions { get; } = [];
        public string? LastSandboxClaimsNamespace { get; private set; }
        public bool FailNextClaimCreate { get; set; }
        public string? DryRunBuildTestPodSelectorFault { get; set; }
        public string? CreateBuildTestPodSelectorFault { get; set; }
        public string? FailGetOrListPath { get; set; }
        public JsonArray? SandboxesListOverride { get; set; }
        public string? ClusterNamespaceUid { get; set; }
        public Func<string, HttpResponseMessage?>? NotFoundResponseOverride { get; set; }

        public void SetPodList(JsonObject podList) => _podList = podList;

        private static HttpResponseMessage? TryBuildObjectNotFoundResponse(string path)
        {
            const string prefix = "apis/extensions.agents.x-k8s.io/v1beta1/namespaces/";
            if (!path.StartsWith(prefix, StringComparison.Ordinal))
                return null;
            var parts = path[prefix.Length..].Split('/');
            if (parts.Length != 3 ||
                parts[1] is not ("sandboxclaims" or "sandboxwarmpools" or "sandboxtemplates"))
                return null;
            return JsonResponse(HttpStatusCode.NotFound, new JsonObject
            {
                ["kind"] = "Status",
                ["apiVersion"] = "v1",
                ["status"] = "Failure",
                ["reason"] = "NotFound",
                ["code"] = 404,
                ["details"] = new JsonObject
                {
                    ["name"] = parts[2],
                    ["group"] = "extensions.agents.x-k8s.io",
                    ["kind"] = parts[1]
                }
            });
        }

        public JsonNode GetPod(SandboxBuildTestPodReference pod) =>
            _resources[$"api/v1/namespaces/{pod.KubernetesNamespace}/pods/{pod.Name}"];

        public JsonNode GetResource(string path) => _resources[path];

        public void AddResource(string path, JsonNode resource) => _resources.Add(path, resource);

        public void EnableBuildTestWorkspace()
        {
            _resources["api/v1/namespaces/agentweaver/persistentvolumeclaims/workspace-claim"]
                ["spec"] = new JsonObject { ["accessModes"] = new JsonArray("ReadWriteMany") };
            _resources["version"] = JsonNode.Parse("""{"major":"1","minor":"30","gitVersion":"v1.30.0"}""")!;
        }

        public void SetRuntimeClassNodeSelector(IReadOnlyDictionary<string, string> nodeSelector)
        {
            _runtimeClassJsonOverride = null;
            _resources[RuntimeClassPath]["scheduling"] = new JsonObject
            {
                ["nodeSelector"] = JsonSerializer.SerializeToNode(nodeSelector)
            };
        }

        public void SetRuntimeClassHandler(string handler)
        {
            _runtimeClassJsonOverride = null;
            _resources[RuntimeClassPath]["handler"] = handler;
        }

        public void SetRuntimeClassResponse(string response) => _runtimeClassJsonOverride = response;

        public void RemoveRuntimeClass()
        {
            _runtimeClassJsonOverride = null;
            _resources.Remove(RuntimeClassPath);
        }

        public FakeKubernetesHandler()
        {
            _resources[RuntimeClassPath] = JsonNode.Parse(
                """
                {"apiVersion":"node.k8s.io/v1","kind":"RuntimeClass","metadata":{"name":"kata-vm"},
                 "handler":"kata-qemu"}
                """)!;
            _resources["api/v1/namespaces/agentweaver/persistentvolumeclaims/workspace-claim"] =
                JsonNode.Parse(
                    """
                    {"apiVersion":"v1","kind":"PersistentVolumeClaim",
                     "metadata":{"name":"workspace-claim","namespace":"agentweaver","uid":"workspace-claim-uid",
                      "annotations":{"agentweaver.dev/project-id":"project-a",
                       "agentweaver.dev/volume-id":"workspace-a","agentweaver.dev/generation":"1",
                       "agentweaver.dev/environment-id":"environment-a"}},
                     "status":{"phase":"Bound"}}
                    """)!;
        }

        public JsonNode GetCreated(string resource)
        {
            var plural = resource switch
            {
                "sandboxclaims" => "sandboxclaims",
                "sandboxwarmpools" => "sandboxwarmpools",
                "sandboxtemplates" => "sandboxtemplates",
                _ => throw new ArgumentOutOfRangeException(nameof(resource))
            };
            return _resources.Single(pair =>
                    pair.Key.Contains($"/{plural}/", StringComparison.Ordinal))
                .Value.DeepClone();
        }

        public bool ImageAlreadyPresent { get; init; }
        public string ImageEventPodUid { get; set; } = "pod-uid";
        public string? PodReadbackFault { get; set; }
        public string? PodObservationFault { get; set; }
        public Action<string>? OnPodRead { get; set; }

        public void SetPodAddress(JsonNode? address)
        {
            var pod = _podList!["items"]![0]!;
            pod["status"]!["podIP"] = address?.DeepClone();
            pod["metadata"]!["resourceVersion"] = Guid.NewGuid().ToString("N");
        }

        public void SetPodAddressText(string address) =>
            SetPodAddress(JsonValue.Create(address));

        public JsonObject PodList() => _podList!.DeepClone().AsObject();

        public void SetResourceVersion(string version) =>
            _podList!["items"]![0]!["metadata"]!["resourceVersion"] = version;

        public void RemovePodGeneration() =>
            _podList!["items"]![0]!["metadata"]!.AsObject().Remove("generation");

        public void SetPodGeneration(int generation) =>
            _podList!["items"]![0]!["metadata"]!["generation"] = generation;

        public void SetSandboxUid(string uid)
        {
            var sandbox = _resources[
                "apis/agents.x-k8s.io/v1beta1/namespaces/agentweaver/sandboxes/sandbox-a"];
            sandbox["metadata"]!["uid"] = uid;
        }

        public void RemoveSandboxOwner()
        {
            var sandbox = _resources[
                "apis/agents.x-k8s.io/v1beta1/namespaces/agentweaver/sandboxes/sandbox-a"];
            sandbox["metadata"]!.AsObject().Remove("ownerReferences");
        }

        public void SetSandboxOwnerUid(string uid)
        {
            var sandbox = _resources[
                "apis/agents.x-k8s.io/v1beta1/namespaces/agentweaver/sandboxes/sandbox-a"];
            sandbox["metadata"]!["ownerReferences"]![0]!["uid"] = uid;
        }

        public void RestoreSandboxOwner(string claimUid)
        {
            var sandbox = _resources[
                "apis/agents.x-k8s.io/v1beta1/namespaces/agentweaver/sandboxes/sandbox-a"];
            sandbox["metadata"]!["ownerReferences"] = new JsonArray(
                new JsonObject
                {
                    ["uid"] = claimUid,
                    ["controller"] = true
                });
        }

        public void RemoveSandboxStatus()
        {
            var sandbox = _resources[
                "apis/agents.x-k8s.io/v1beta1/namespaces/agentweaver/sandboxes/sandbox-a"];
            sandbox.AsObject().Remove("status");
        }

        public void SetSandboxStatus(JsonNode? status)
        {
            var sandbox = _resources[
                "apis/agents.x-k8s.io/v1beta1/namespaces/agentweaver/sandboxes/sandbox-a"];
            if (status is null)
                sandbox.AsObject()["status"] = null;
            else
                sandbox["status"] = status;
        }

        public void RestoreSandboxStatus()
        {
            var sandbox = _resources[
                "apis/agents.x-k8s.io/v1beta1/namespaces/agentweaver/sandboxes/sandbox-a"];
            sandbox["status"] = new JsonObject
            {
                ["conditions"] = new JsonArray(
                    new JsonObject
                    {
                        ["type"] = "Ready",
                        ["status"] = "True",
                        ["lastTransitionTime"] = "2026-10-06T12:00:02Z"
                    }),
                ["service"] = "sandbox-a",
                ["serviceFQDN"] = "sandbox-a.agentweaver.svc.cluster.local"
            };
        }

        public void SetPodUid(string uid) => _podList!["items"]![0]!["metadata"]!["uid"] = uid;

        public void SetPodPhase(string phase) =>
            _podList!["items"]![0]!["status"]!["phase"] = phase;

        public void SetServiceUid(string uid) =>
            _resources["api/v1/namespaces/agentweaver/services/sandbox-a"]!["metadata"]!["uid"] = uid;

        public void SetServiceSelector(string key, string value) =>
            _resources["api/v1/namespaces/agentweaver/services/sandbox-a"]!["spec"]!["selector"]![key] = value;

        public void RemoveSandbox() =>
            _resources.Remove("apis/agents.x-k8s.io/v1beta1/namespaces/agentweaver/sandboxes/sandbox-a");

        public void RemoveClaim()
        {
            var claimPath = _resources.Keys.Single(path =>
                path.Contains("/sandboxclaims/", StringComparison.Ordinal));
            _resources.Remove(claimPath);
        }

        public void SetPodDeletionTimestamp(string timestamp) =>
            _podList!["items"]![0]!["metadata"]!["deletionTimestamp"] = timestamp;

        public void SetPodLabel(string key, string value) =>
            _podList!["items"]![0]!["metadata"]!["labels"]![key] = value;

        public void SetReceiverEndpoint(string endpoint) =>
            _resources["api/v1/namespaces/agentweaver/configmaps/agenthost-runtime-v1"]["data"]!["appsettings.json"] =
                JsonSerializer.Serialize(new
                {
                    AgentHost = new
                    {
                        ConfigureEndpoint = endpoint,
                        Authentication = new { Audience = endpoint }
                    }
                });

        public void AddReadySandbox(string claimUid, DateTimeOffset leaseCreatedAt)
        {
            // Keep fake startup timestamps within the lease-relative budgets to avoid unrelated startup failures.
            _imageEventTime = leaseCreatedAt.AddSeconds(1);
            var claimPath = _resources.Keys.Single(path =>
                path.Contains("/sandboxclaims/", StringComparison.Ordinal));
            var claim = _resources[claimPath];
            claim["status"] = new JsonObject
            {
                ["sandbox"] = new JsonObject { ["name"] = "sandbox-a" }
            };
            var claimMetadata = claim["metadata"]!.AsObject();
            var labels = claimMetadata["labels"]!.DeepClone().AsObject();
            labels["agents.x-k8s.io/claim-uid"] = claimUid;
            labels["egress.example/selector"] = "environment-a";
            var sandbox = JsonNode.Parse(
                    """
                    {"apiVersion":"agents.x-k8s.io/v1beta1","kind":"Sandbox",
                     "metadata":{"name":"sandbox-a","namespace":"agentweaver","uid":"sandbox-uid","generation":1,
                      "ownerReferences":[{"uid":"claim-uid","controller":true}]},
                     "status":{"conditions":[{"type":"Ready","status":"True",
                      "lastTransitionTime":"2026-10-06T12:00:00Z"}]}}
                    """)!;
            sandbox["status"]!["conditions"]![0]!["lastTransitionTime"] =
                leaseCreatedAt.AddSeconds(2).ToString("O");
            _resources["apis/agents.x-k8s.io/v1beta1/namespaces/agentweaver/sandboxes/sandbox-a"] = sandbox;
            _resources["apis/agents.x-k8s.io/v1beta1/namespaces/agentweaver/sandboxes/sandbox-a"]!
                ["metadata"]!["ownerReferences"]![0]!["uid"] = claimUid;
            _podList = JsonSerializer.SerializeToNode(new
            {
                items = new[]
                {
                    new
                    {
                        apiVersion = "v1",
                        kind = "Pod",
                        metadata = new
                        {
                            name = "sandbox-pod",
                            @namespace = "agentweaver",
                            uid = "pod-uid",
                            resourceVersion = "1",
                            generation = 1,
                            labels,
                            ownerReferences = new[] { new { uid = "sandbox-uid", controller = true } }
                        },
                        spec = new
                        {
                            runtimeClassName = "kata-vm",
                            automountServiceAccountToken = false,
                            hostNetwork = false,
                            volumes = new[]
                            {
                                new
                                {
                                    name = "agentweaver-workspace",
                                    persistentVolumeClaim = new
                                    {
                                        claimName = "workspace-claim",
                                        readOnly = false
                                    }
                                }
                            },
                            containers = new[]
                            {
                                new
                                {
                                    name = "agenthost",
                                    image = "ghcr.io/agentweaver/agenthost@sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
                                    volumeMounts = new[]
                                    {
                                        new
                                        {
                                            name = "agentweaver-workspace",
                                            mountPath = "/workspace/agentweaver/project",
                                            readOnly = false
                                        }
                                    }
                                }
                            }
                        },
                        status = new
                        {
                            phase = "Running",
                            conditions = new[]
                            {
                                new
                                {
                                    type = "PodScheduled",
                                    status = "True",
                                    lastTransitionTime = leaseCreatedAt.AddMilliseconds(500).ToString("O")
                                }
                            },
                            containerStatuses = new[]
                            {
                                new
                                {
                                    name = "agenthost",
                                    imageID = "ghcr.io/agentweaver/agenthost@sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
                                    ready = true,
                                    state = new
                                    {
                                        running = new { startedAt = leaseCreatedAt.AddSeconds(2).ToString("O") }
                                    }
                                }
                            }
                        }
                    }
                }
            });
            _podList!["items"]![0]!["spec"] =
                GetCreated("sandboxtemplates")["spec"]!["podTemplate"]!["spec"]!.DeepClone();
        }

        public void SetPodStateMount(string path) =>
            _podList!["items"]![0]!["spec"]!["containers"]![0]!["volumeMounts"]![1]!["mountPath"] = path;

        public JsonObject PodSpec => _podList!["items"]![0]!["spec"]!.AsObject();

        public void OmitKubernetesFalseDefaults() => RemoveFalseDefaults(PodSpec);

        /// <summary>Makes created Pods look like API-server read-backs without false omitempty bools.</summary>
        public bool OmitPodFalseDefaults { get; set; }

        // The API server omits plain omitempty bools (hostNetwork, hostPID, hostIPC, readOnly) when they are false.
        private static void RemoveFalseDefaults(JsonObject spec)
        {
            static void RemoveFalse(JsonNode? node, string name)
            {
                if (node is JsonObject owner && owner[name] is JsonValue value &&
                    value.TryGetValue<bool>(out var flag) && !flag)
                    owner.Remove(name);
            }
            foreach (var name in new[] { "hostNetwork", "hostPID", "hostIPC" })
                RemoveFalse(spec, name);
            foreach (var volume in spec["volumes"]?.AsArray() ?? [])
                RemoveFalse(volume!["persistentVolumeClaim"], "readOnly");
            foreach (var containers in new[] { "containers", "initContainers" })
            foreach (var container in spec[containers]?.AsArray() ?? [])
            foreach (var mount in container!["volumeMounts"]?.AsArray() ?? [])
                RemoveFalse(mount, "readOnly");
        }

        public void EnableRuntimeEndpoint()
        {
            var sandbox = _resources[
                "apis/agents.x-k8s.io/v1beta1/namespaces/agentweaver/sandboxes/sandbox-a"];
            sandbox["status"]!["service"] = "sandbox-a";
            sandbox["status"]!["serviceFQDN"] = "sandbox-a.agentweaver.svc.cluster.local";
            _podList!["items"]![0]!["status"]!["podIP"] = "10.2.3.4";
            _resources["api/v1/namespaces/agentweaver/services/sandbox-a"] = JsonNode.Parse("""
                {"apiVersion":"v1","kind":"Service",
                 "metadata":{"name":"sandbox-a","namespace":"agentweaver","uid":"service-uid",
                   "ownerReferences":[{"kind":"Sandbox","uid":"sandbox-uid","controller":true}]},
                 "spec":{"type":"ClusterIP","selector":{"egress.example/selector":"environment-a"},
                   "ports":[{"name":"https","port":8443,"targetPort":"https","protocol":"TCP"}]}}
                """)!;
            const string receiverEndpoint =
                "https://runtime-receiver.agentweaver.svc.cluster.local:8443/runtime/v1/configure";
            _resources["api/v1/namespaces/agentweaver/configmaps/agenthost-runtime-v1"] =
                JsonSerializer.SerializeToNode(new
                {
                    apiVersion = "v1",
                    kind = "ConfigMap",
                    metadata = new { name = "agenthost-runtime-v1", @namespace = "agentweaver" },
                    immutable = true,
                    data = new Dictionary<string, string>
                    {
                        ["appsettings.json"] = JsonSerializer.Serialize(new
                        {
                            AgentHost = new
                            {
                                ConfigureEndpoint = receiverEndpoint,
                                Authentication = new { Audience = receiverEndpoint }
                            }
                        })
                    }
                })!;
        }

        public void SetRuntimeEndpointFault(string? fault)
        {
            var service = _resources["api/v1/namespaces/agentweaver/services/sandbox-a"];
            service["metadata"]!["ownerReferences"]![0]!["uid"] =
                fault == "foreign-service-owner" ? "foreign" : "sandbox-uid";
            service["spec"]!["selector"]!["egress.example/selector"] =
                fault == "foreign-pod-selector" ? "foreign" : "environment-a";
            service["spec"]!["type"] = fault == "external-service" ? "LoadBalancer" : "ClusterIP";
            service["spec"]!["ports"]![0]!["port"] = fault == "foreign-service-port" ? 443 : 8443;
            _resources["apis/agents.x-k8s.io/v1beta1/namespaces/agentweaver/sandboxes/sandbox-a"]
                ["status"]!["serviceFQDN"] = fault == "foreign-dns"
                    ? "foreign.example.com" : "sandbox-a.agentweaver.svc.cluster.local";
            var pods = _podList!["items"]!.AsArray();
            if (fault == "ambiguous-pod-selector" && pods.Count == 1)
            {
                var sibling = pods[0]!.DeepClone().AsObject();
                sibling["metadata"]!["name"] = "sandbox-a-stray";
                sibling["metadata"]!["uid"] = "another-pod-uid";
                sibling["metadata"]!["labels"]!["agents.x-k8s.io/claim-uid"] = "another-claim-uid";
                sibling["status"]!["podIP"] = "10.2.3.5";
                pods.Add(sibling);
            }
            else if (fault is null && pods.Count > 1)
            {
                pods.RemoveAt(pods.Count - 1);
            }
        }

        public void SetPodImageId(string imageId)
        {
            var items = _podList?["items"]?.AsArray()
                ?? throw new InvalidOperationException("The test pod list has not been created.");
            items[0]!["status"]!["containerStatuses"]![0]!["imageID"] = imageId;
        }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            RequestCount++;
            var path = request.RequestUri!.AbsolutePath.TrimStart('/');
            if (request.Method == HttpMethod.Get)
            {
                if (FailGetOrListPath is not null && string.Equals(path, FailGetOrListPath, StringComparison.Ordinal))
                    return new HttpResponseMessage(HttpStatusCode.InternalServerError);
                if (path == "api/v1/namespaces/kube-system" && ClusterNamespaceUid is not null)
                    return JsonResponse(HttpStatusCode.OK, new JsonObject
                    {
                        ["metadata"] = new JsonObject { ["name"] = "kube-system", ["uid"] = ClusterNamespaceUid }
                    });
                if (path.EndsWith("/log", StringComparison.Ordinal))
                {
                    var body = Logs.GetValueOrDefault(request.RequestUri.PathAndQuery, "");
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) };
                }
                if (path == "api/v1/namespaces/agentweaver/pods")
                {
                    var labelSelector = request.RequestUri.Query.TrimStart('?')
                        .Split('&', StringSplitOptions.RemoveEmptyEntries)
                        .Select(part => part.Split('=', 2))
                        .Where(parts => parts.Length == 2 && parts[0] == "labelSelector")
                        .Select(parts => Uri.UnescapeDataString(parts[1]))
                        .SingleOrDefault();
                    OnPodRead?.Invoke(labelSelector?.Contains("agents.x-k8s.io/claim-uid", StringComparison.Ordinal) == true
                        ? "claim" : "selected");
                    var podList = _podList ?? new JsonObject { ["items"] = new JsonArray() };
                    if (labelSelector is null)
                        return JsonResponse(HttpStatusCode.OK, podList);

                    var labelPairs = labelSelector.Split(',', StringSplitOptions.RemoveEmptyEntries)
                        .Select(entry => entry.Split('=', 2))
                        .Where(parts => parts.Length == 2)
                        .Select(parts => (Key: parts[0], Value: parts[1]))
                        .ToArray();
                    var filteredPods = new JsonArray();
                    foreach (var item in podList["items"]!.AsArray())
                    {
                        var labels = item?["metadata"]?["labels"]?.AsObject();
                        if (labels is not null && labelPairs.All(pair =>
                                labels.TryGetPropertyValue(pair.Key, out var value) &&
                                string.Equals(value?.GetValue<string>(), pair.Value, StringComparison.Ordinal)))
                            filteredPods.Add(item!.DeepClone());
                    }
                    foreach (var item in filteredPods)
                    {
                        switch (PodObservationFault)
                        {
                            case "generation": item!["metadata"]!["generation"] = null; break;
                            case "resourceVersion": item!["metadata"]!["resourceVersion"] = null; break;
                            case "phase": item!["status"]!["phase"] = null; break;
                            case "deleting": item!["metadata"]!["deletionTimestamp"] = "2026-10-06T11:59:59Z"; break;
                            case "owner": item!["metadata"]!["ownerReferences"]![0]!["uid"] = "foreign"; break;
                            case "claim": item!["metadata"]!["labels"]!["agents.x-k8s.io/claim-uid"] = "foreign"; break;
                            case "mount": item!["spec"]!["containers"]![0]!["volumeMounts"]![0]!["mountPath"] = "/wrong"; break;
                            case "literal-pod-uid":
                                item!["spec"]!["containers"]![0]!["env"]!.AsArray()[^1] =
                                    new JsonObject { ["name"] = "AGENTWEAVER_HOST_POD_UID", ["value"] = "pod-uid" };
                                break;
                            case "wrong-pod-field":
                                item!["spec"]!["containers"]![0]!["env"]!.AsArray()[^1]!["valueFrom"]!["fieldRef"]!["fieldPath"] =
                                    "metadata.name";
                                break;
                            case "legacy-pod-identity":
                                var environment = item!["spec"]!["containers"]![0]!["env"]!.AsArray();
                                environment.RemoveAt(environment.Count - 1);
                                break;
                        }
                    }
                    return JsonResponse(HttpStatusCode.OK, new JsonObject { ["items"] = filteredPods });
                }
                if (path == "api/v1/namespaces/agentweaver/pods/sandbox-pod")
                {
                    OnPodRead?.Invoke("readback");
                    if (_podList is null || PodReadbackFault == "missing")
                        return new HttpResponseMessage(HttpStatusCode.NotFound);
                    var pod = _podList["items"]![0]!.DeepClone();
                    if (PodReadbackFault is "uid" or "resourceVersion")
                        pod["metadata"]![PodReadbackFault] = "changed";
                    return JsonResponse(HttpStatusCode.OK, pod);
                }
                if (path == RuntimeClassPath && _runtimeClassJsonOverride is { } runtimeClassJson)
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(runtimeClassJson, Encoding.UTF8, "application/json")
                    };
                if (path.EndsWith("/sandboxclaims", StringComparison.Ordinal))
                {
                    var segments = path.Split('/');
                    var namespaceIndex = Array.IndexOf(segments, "namespaces");
                    LastSandboxClaimsNamespace = segments[namespaceIndex + 1];
                    return JsonResponse(HttpStatusCode.OK, new JsonObject { ["items"] = new JsonArray() });
                }
                if (path == "apis/agents.x-k8s.io/v1beta1/namespaces/agentweaver/sandboxes")
                {
                    if (SandboxesListOverride is null)
                        return JsonResponse(HttpStatusCode.OK, new JsonObject { ["items"] = new JsonArray() });
                    var sandboxSelector = request.RequestUri.Query.TrimStart('?')
                        .Split('&', StringSplitOptions.RemoveEmptyEntries)
                        .Select(part => part.Split('=', 2))
                        .Where(parts => parts.Length == 2 && parts[0] == "labelSelector")
                        .Select(parts => Uri.UnescapeDataString(parts[1]))
                        .SingleOrDefault();
                    if (sandboxSelector is null)
                        return JsonResponse(HttpStatusCode.OK, new JsonObject { ["items"] = SandboxesListOverride.DeepClone() });
                    var selectorPairs = sandboxSelector.Split(',', StringSplitOptions.RemoveEmptyEntries)
                        .Select(entry => entry.Split('=', 2))
                        .Where(parts => parts.Length == 2)
                        .Select(parts => (Key: parts[0], Value: parts[1]))
                        .ToArray();
                    var matchedSandboxes = new JsonArray();
                    foreach (var item in SandboxesListOverride)
                    {
                        var labels = item?["metadata"]?["labels"]?.AsObject();
                        if (labels is not null && selectorPairs.All(pair =>
                                labels.TryGetPropertyValue(pair.Key, out var value) &&
                                string.Equals(value?.GetValue<string>(), pair.Value, StringComparison.Ordinal)))
                            matchedSandboxes.Add(item!.DeepClone());
                    }
                    return JsonResponse(HttpStatusCode.OK, new JsonObject { ["items"] = matchedSandboxes });
                }
                if (path == "api/v1/namespaces/agentweaver/events")
                {
                    var imageEventTime = _imageEventTime
                        ?? throw new InvalidOperationException("The ready Sandbox has no image event time.");
                    return JsonResponse(HttpStatusCode.OK, new JsonObject
                    {
                        ["items"] = new JsonArray
                        {
                            new JsonObject
                            {
                                ["reason"] = "Pulled",
                                ["message"] = ImageAlreadyPresent
                                    ? "Container image ghcr.io/agentweaver/agenthost@sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa already present on machine"
                                    : "Successfully pulled image ghcr.io/agentweaver/agenthost@sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
                                ["eventTime"] = imageEventTime.ToString("O"),
                                ["involvedObject"] = new JsonObject { ["uid"] = ImageEventPodUid }
                            }
                        }
                    });
                }
                if (_resources.TryGetValue(path, out var resource))
                    return JsonResponse(HttpStatusCode.OK, resource);
                if (NotFoundResponseOverride?.Invoke(path) is { } customNotFound)
                    return customNotFound;
                if (TryBuildObjectNotFoundResponse(path) is { } k8sNotFound)
                    return k8sNotFound;
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }

            if (request.Method == HttpMethod.Post)
            {
                var body = JsonNode.Parse(await request.Content!.ReadAsStringAsync(cancellationToken)
                    .ConfigureAwait(false))!;
                if (body["kind"]!.GetValue<string>() == "SandboxClaim" && FailNextClaimCreate)
                {
                    FailNextClaimCreate = false;
                    return new HttpResponseMessage(HttpStatusCode.InternalServerError);
                }
                var isPod = body["kind"]!.GetValue<string>() == "Pod";
                var isDryRun = request.RequestUri.Query == "?dryRun=All";
                var selectorFault = isDryRun
                    ? DryRunBuildTestPodSelectorFault
                    : CreateBuildTestPodSelectorFault;
                if (isPod && body["spec"]?["runtimeClassName"]?.GetValue<string>() == "kata-vm")
                    ApplyBuildTestPodAdmission(body, selectorFault);
                if (OmitPodFalseDefaults && isPod)
                    RemoveFalseDefaults(body["spec"]!.AsObject());
                if (isDryRun)
                {
                    body["metadata"]!["uid"] = "dry-run-uid";
                    body["metadata"]!["resourceVersion"] = "1";
                    return JsonResponse(
                        HttpStatusCode.Created,
                        BuildTestPodSelectorResponseOverride(body, selectorFault) ?? body.ToJsonString());
                }
                body["metadata"]!["uid"] = $"resource-uid-{++CreateCount}";
                body["metadata"]!["resourceVersion"] = "1";
                if (isPod)
                    PodCreateCount++;
                var name = body["metadata"]!["name"]!.GetValue<string>();
                _resources[$"{path}/{Uri.EscapeDataString(name)}"] = body.DeepClone();
                return JsonResponse(
                    HttpStatusCode.Created,
                    BuildTestPodSelectorResponseOverride(body, selectorFault) ?? body.ToJsonString());
            }

            if (request.Method == HttpMethod.Patch)
            {
                var patch = JsonNode.Parse(await request.Content!.ReadAsStringAsync(cancellationToken)
                    .ConfigureAwait(false))!.AsArray();
                var current = _resources[path];
                var expectedUid = patch[0]!["value"]!.GetValue<string>();
                if (current["metadata"]!["uid"]!.GetValue<string>() != expectedUid)
                    return new HttpResponseMessage(HttpStatusCode.Conflict);
                if (current["kind"]!.GetValue<string>() == "Pod")
                {
                    Assert.Equal(current["metadata"]!["resourceVersion"]!.GetValue<string>(),
                        patch[1]!["value"]!.GetValue<string>());
                    Assert.Equal(current["spec"]!["schedulingGates"]![0]!["name"]!.GetValue<string>(),
                        patch[2]!["value"]!.GetValue<string>());
                    current["spec"]!["schedulingGates"]!.AsArray().RemoveAt(0);
                    return JsonResponse(HttpStatusCode.OK, current);
                }
                current["metadata"]!["annotations"]!["agentweaver.dev/provider-binding"] =
                    patch[1]!["value"]!.GetValue<string>();
                return new HttpResponseMessage(HttpStatusCode.OK);
            }

            if (request.Method == HttpMethod.Delete)
            {
                var body = JsonNode.Parse(await request.Content!.ReadAsStringAsync(cancellationToken)
                    .ConfigureAwait(false))!;
                var expectedUid = body["preconditions"]!["uid"]!.GetValue<string>();
                var matches = _resources.TryGetValue(path, out var current) &&
                    current["metadata"]!["uid"]!.GetValue<string>() == expectedUid;
                DeleteUidPreconditions.Add(matches);
                if (!matches)
                    return new HttpResponseMessage(HttpStatusCode.Conflict);
                _resources.Remove(path);
                if (path.Contains("/sandboxclaims/", StringComparison.Ordinal))
                {
                    _podList = null;
                    _resources.Remove(
                        "apis/agents.x-k8s.io/v1beta1/namespaces/agentweaver/sandboxes/sandbox-a");
                }
                return new HttpResponseMessage(HttpStatusCode.OK);
            }

            return new HttpResponseMessage(HttpStatusCode.MethodNotAllowed);
        }

        private void ApplyBuildTestPodAdmission(JsonNode pod, string? fault)
        {
            var nodeSelector = pod["spec"]!["nodeSelector"]!.AsObject();
            var runtimeClassSelector =
                _resources.GetValueOrDefault(RuntimeClassPath)?["scheduling"]?["nodeSelector"]?.AsObject();
            if (runtimeClassSelector is not null)
                foreach (var selector in runtimeClassSelector)
                    nodeSelector[selector.Key] = selector.Value?.DeepClone();

            switch (fault)
            {
                case null:
                    break;
                case "missing-runtimeclass-selector":
                    nodeSelector.Remove(RuntimeClassSelectorKey);
                    break;
                case "conflicting-runtimeclass-selector":
                    nodeSelector[RuntimeClassSelectorKey] = "false";
                    break;
                case "extra-selector":
                    nodeSelector["admission.example/unexpected"] = "changed";
                    break;
                case "duplicate-selector-entry":
                case "conflicting-duplicate-selector-entry":
                case "duplicate-node-selector-property":
                    break;
                default:
                    throw new InvalidOperationException($"Unknown BuildTest Pod selector fault '{fault}'.");
            }
        }

        private static string? BuildTestPodSelectorResponseOverride(JsonNode pod, string? fault)
        {
            if (fault is not ("duplicate-selector-entry" or
                "conflicting-duplicate-selector-entry" or
                "duplicate-node-selector-property"))
                return null;

            var selector = pod["spec"]!["nodeSelector"]!.AsObject();
            var selectorJson = selector.ToJsonString();
            var first = selector.First();
            var keyJson = JsonSerializer.Serialize(first.Key);
            var valueJson = first.Value!.ToJsonString();
            var firstEntry = $"{keyJson}:{valueJson}";
            var selectorWithDuplicate = selectorJson;
            if (fault == "conflicting-duplicate-selector-entry")
                selectorWithDuplicate = selectorWithDuplicate.Replace(
                    firstEntry, $"{keyJson}:\"changed\"", StringComparison.Ordinal);
            selectorWithDuplicate = selectorWithDuplicate[..^1] + "," + firstEntry + "}";

            var podJson = pod.ToJsonString();
            var selectorProperty = $"\"nodeSelector\":{selectorJson}";
            var replacement = fault == "duplicate-node-selector-property"
                ? $"{selectorProperty},{selectorProperty}"
                : $"\"nodeSelector\":{selectorWithDuplicate}";
            return podJson.Replace(selectorProperty, replacement, StringComparison.Ordinal);
        }

        private static HttpResponseMessage JsonResponse(HttpStatusCode status, JsonNode body) =>
            JsonResponse(status, body.ToJsonString());

        private static HttpResponseMessage JsonResponse(HttpStatusCode status, string body) =>
            new(status)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            };
    }
}
