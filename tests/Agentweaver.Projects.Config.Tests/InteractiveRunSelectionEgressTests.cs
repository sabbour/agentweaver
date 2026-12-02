using System.Text.Json;
using Agentweaver.Abstractions;
using Agentweaver.AgentRuntime;
using Microsoft.AspNetCore.Http;
using Npgsql;
using NpgsqlTypes;
using Xunit;

namespace Agentweaver.Projects.Config.Tests;

public sealed partial class ProjectsConfigPostgresTests
{
    [Fact]
    public async Task InteractiveAdmissionWithAdmittedRunModelEgressEnabledPersistsDistinctDirectDestinationsAndReadback() =>
        await RunWithIsolatedProjectsAsync(async tests =>
        {
            await using var db = tests.CreateDbContext();
            var authority = new ProjectsConfigPrivilegedAuthorityStore(
                tests.CreateDbContextOptions(), TimeProvider.System);
            var service = new ProjectsConfigService(
                db, CreateProviderCatalog(), TimeProvider.System, admittedRunModelEgressEnabled: true);
            var suffix = Guid.NewGuid().ToString("N")[..12];
            var tenantId = "egress-intent-" + suffix;
            var admin = await SeedCallerAsync(db, authority, "egress-admin-" + suffix, tenantId,
                ["api.read", "projects.admin"], ProjectAuthorityResourceType.Platform,
                ProjectAuthorizationOwner.PlatformResourceId, ProjectAuthorityRole.PlatformAdmin);
            var owner = await SeedCallerAsync(db, authority, "egress-owner-" + suffix, tenantId,
                ["api.read", "projects.admin"], ProjectAuthorityResourceType.Tenant,
                tenantId, ProjectAuthorityRole.TenantAdmin);

            var providerA = await SeedAvailablePlatformByokProviderWithUrlAsync(
                tests, admin, "model-a-" + suffix, "https://model-a.example.com/v1");
            var providerB = await SeedAvailablePlatformByokProviderWithUrlAsync(
                tests, admin, "model-b-" + suffix, "https://model-b.example.com/v1");
            var providerOutside = await SeedAvailablePlatformByokProviderWithUrlAsync(
                tests, admin, "model-outside-" + suffix, "https://outside.example.com/v1");

            var defaultsHead = await service.GetPlatformRuntimeDefaultsAsync(admin, CancellationToken.None);
            _ = await service.UpdatePlatformRuntimeDefaultsAsync(
                admin,
                defaultsHead.Revision,
                PlatformDefaults() with
                {
                    EgressBaseline =
                    [
                        DnsRule(EgressProtocol.Tcp),
                        DnsRule(EgressProtocol.Udp),
                        Fqdn(NetworkEgressPurpose.ModelEndpoint, "model-a.example.com"),
                        Fqdn(NetworkEgressPurpose.ModelEndpoint, "model-b.example.com"),
                        Fqdn(NetworkEgressPurpose.PackageRegistry, "storage.example.com"),
                    ],
                },
                CancellationToken.None);

            var project = await service.CreateProjectAsync(owner, "Direct model project " + suffix, CancellationToken.None);
            var orchId = "egress-orch-" + suffix;
            await SeedCallerAsync(db, authority, orchId, tenantId,
                ["api.read", "projects.orchestrator"], ProjectAuthorityResourceType.Project,
                project.ProjectId, ProjectAuthorityRole.Orchestrator);

            var selectionA = ToSlotBackedByokSelection(providerA, "high");
            var configA = await service.UpdateProjectConfigurationAsync(
                owner, project.ProjectId, project.ConfigurationRevision,
                ProjectSettings() with
                {
                    ModelSelection = selectionA,
                    EgressNarrowing =
                    [
                        DnsRule(EgressProtocol.Tcp),
                        DnsRule(EgressProtocol.Udp),
                        Fqdn(NetworkEgressPurpose.ModelEndpoint, "model-a.example.com"),
                        Fqdn(NetworkEgressPurpose.ModelEndpoint, "model-b.example.com"),
                    ],
                },
                CancellationToken.None);

            var runAId = "run-a-" + suffix;
            var orchA = await ResolveCallerAsync(db, orchId, tenantId,
                ["api.read", "projects.orchestrator"], project.ProjectId, runAId);
            var admittedA = await service.AcceptInteractiveRunSelectionAsync(
                orchA, project.ProjectId, runAId,
                new InteractiveRunSelectionRequest(configA.Revision), CancellationToken.None);
            NetworkEgressRule[] expectedA =
            [
                DnsRule(EgressProtocol.Tcp),
                DnsRule(EgressProtocol.Udp),
                Fqdn(NetworkEgressPurpose.ModelEndpoint, "model-a.example.com"),
            ];
            Assert.Equal(expectedA, admittedA.RequiredEgress);

            var readbackA = await service.GetRunSelectionAsync(
                orchA, project.ProjectId, runAId, CancellationToken.None);
            Assert.Equal(expectedA, readbackA.RequiredEgress);

            var selectionB = ToSlotBackedByokSelection(providerB, "high");
            var configB = await service.UpdateProjectConfigurationAsync(
                owner, project.ProjectId, configA.Revision,
                configA.Configuration with { ModelSelection = selectionB },
                CancellationToken.None);

            var runBId = "run-b-" + suffix;
            var orchB = await ResolveCallerAsync(db, orchId, tenantId,
                ["api.read", "projects.orchestrator"], project.ProjectId, runBId);
            var admittedB = await service.AcceptInteractiveRunSelectionAsync(
                orchB, project.ProjectId, runBId,
                new InteractiveRunSelectionRequest(configB.Revision), CancellationToken.None);
            NetworkEgressRule[] expectedB =
            [
                DnsRule(EgressProtocol.Tcp),
                DnsRule(EgressProtocol.Udp),
                Fqdn(NetworkEgressPurpose.ModelEndpoint, "model-b.example.com"),
            ];
            Assert.Equal(expectedB, admittedB.RequiredEgress);

            var readbackB = await service.GetRunSelectionAsync(
                orchB, project.ProjectId, runBId, CancellationToken.None);
            Assert.Equal(expectedB, readbackB.RequiredEgress);
            Assert.Equal(expectedA, (await service.GetRunSelectionAsync(
                orchA, project.ProjectId, runAId, CancellationToken.None)).RequiredEgress);

            // Disallowed direct endpoint outside allowlist must be rejected without saving a run snapshot.
            var selectionOutside = ToSlotBackedByokSelection(providerOutside, "high");
            var configOutside = await service.UpdateProjectConfigurationAsync(
                owner, project.ProjectId, configB.Revision,
                configB.Configuration with { ModelSelection = selectionOutside },
                CancellationToken.None);
            var runOutsideId = "run-outside-" + suffix;
            var orchOutside = await ResolveCallerAsync(db, orchId, tenantId,
                ["api.read", "projects.orchestrator"], project.ProjectId, runOutsideId);
            var outsideEx = await Assert.ThrowsAsync<ProjectConfigException>(() =>
                service.AcceptInteractiveRunSelectionAsync(
                    orchOutside, project.ProjectId, runOutsideId,
                    new InteractiveRunSelectionRequest(configOutside.Revision), CancellationToken.None));
            Assert.Equal(StatusCodes.Status400BadRequest, outsideEx.StatusCode);
            var notFound = await Assert.ThrowsAsync<ProjectConfigException>(() =>
                service.GetRunSelectionAsync(orchOutside, project.ProjectId, runOutsideId, CancellationToken.None));
            Assert.Equal(StatusCodes.Status404NotFound, notFound.StatusCode);
        });

    [Fact]
    public async Task InteractiveAdmissionWithInternalBrokerOrAbsentDirectBindingProducesNoModelEgressGrant() =>
        await RunWithIsolatedProjectsAsync(async tests =>
        {
            await using var db = tests.CreateDbContext();
            var authority = new ProjectsConfigPrivilegedAuthorityStore(
                tests.CreateDbContextOptions(), TimeProvider.System);
            var service = new ProjectsConfigService(
                db, CreateProviderCatalog(), TimeProvider.System, admittedRunModelEgressEnabled: true);
            var suffix = Guid.NewGuid().ToString("N")[..12];
            var tenantId = "egress-broker-" + suffix;
            var admin = await SeedCallerAsync(db, authority, "broker-admin-" + suffix, tenantId,
                ["api.read", "projects.admin"], ProjectAuthorityResourceType.Platform,
                ProjectAuthorizationOwner.PlatformResourceId, ProjectAuthorityRole.PlatformAdmin);
            var owner = await SeedCallerAsync(db, authority, "broker-owner-" + suffix, tenantId,
                ["api.read", "projects.admin"], ProjectAuthorityResourceType.Tenant,
                tenantId, ProjectAuthorityRole.TenantAdmin);

            var defaultsHead = await service.GetPlatformRuntimeDefaultsAsync(admin, CancellationToken.None);
            _ = await service.UpdatePlatformRuntimeDefaultsAsync(
                admin, defaultsHead.Revision, PlatformDefaults(), CancellationToken.None);

            var project = await service.CreateProjectAsync(owner, "Broker project " + suffix, CancellationToken.None);
            var orchId = "broker-orch-" + suffix;
            await SeedCallerAsync(db, authority, orchId, tenantId,
                ["api.read", "projects.orchestrator"], ProjectAuthorityResourceType.Project,
                project.ProjectId, ProjectAuthorityRole.Orchestrator);

            // 1. HostedCopilot (internal broker) leaves RequiredEgress empty even when EgressBaseline has a model host.
            var hostedConfig = await service.UpdateProjectConfigurationAsync(
                owner, project.ProjectId, project.ConfigurationRevision,
                ProjectSettings() with
                {
                    ModelSelection = new ModelSelectionSettings(
                        "platform-model",
                        SourceMode: ModelSourceMode.HostedCopilot,
                        ConnectionId: Guid.Parse("8b92ad7d-dbd3-4a80-877c-6999fdc3d3bc")),
                },
                CancellationToken.None);
            var hostedRunId = "run-hosted-" + suffix;
            var hostedOrch = await ResolveCallerAsync(db, orchId, tenantId,
                ["api.read", "projects.orchestrator"], project.ProjectId, hostedRunId);
            var hostedAdmitted = await service.AcceptInteractiveRunSelectionAsync(
                hostedOrch, project.ProjectId, hostedRunId,
                new InteractiveRunSelectionRequest(hostedConfig.Revision), CancellationToken.None);
            Assert.Empty(hostedAdmitted.RequiredEgress);
            Assert.Empty((await service.GetRunSelectionAsync(
                hostedOrch, project.ProjectId, hostedRunId, CancellationToken.None)).RequiredEgress);

            // 2. Generic/non-slot-backed selection without ProviderBindingRevision does not infer a model endpoint.
            var genericConfig = await service.UpdateProjectConfigurationAsync(
                owner, project.ProjectId, hostedConfig.Revision,
                ProjectSettings() with
                {
                    ModelSelection = new ModelSelectionSettings("generic-model"),
                },
                CancellationToken.None);
            var genericRunId = "run-generic-" + suffix;
            var genericOrch = await ResolveCallerAsync(db, orchId, tenantId,
                ["api.read", "projects.orchestrator"], project.ProjectId, genericRunId);
            var genericAdmitted = await service.AcceptInteractiveRunSelectionAsync(
                genericOrch, project.ProjectId, genericRunId,
                new InteractiveRunSelectionRequest(genericConfig.Revision), CancellationToken.None);
            Assert.Empty(genericAdmitted.RequiredEgress);

            // 3. Unresolved slot-backed BYOK binding fails closed and produces no persisted run selection.
            var unresolvedProviderId = "missing-provider-" + suffix;
            var unresolvedSlotId = Guid.NewGuid();
            var unresolvedSelection = new ModelSelectionSettings(
                unresolvedProviderId,
                new SecretRef("missing-secret-" + suffix, "v1"),
                ModelSourceMode.Byok)
            {
                ReasoningEffort = "high",
                CredentialIdentity = new ModelCredentialIdentity(
                    unresolvedSlotId, ModelProviderBindingScope.Platform, null, unresolvedProviderId),
                ModelBindingPin = new RuntimeModelBindingPin(
                    1, unresolvedProviderId, "gpt-5", ModelSourceMode.Byok, "1", new string('a', 64), "high")
                {
                    ProviderType = "openai",
                    ProviderId = unresolvedProviderId,
                },
            };
            var unresolvedConfig = await service.UpdateProjectConfigurationAsync(
                owner, project.ProjectId, genericConfig.Revision,
                ProjectSettings() with { ModelSelection = unresolvedSelection },
                CancellationToken.None);
            var unresolvedRunId = "run-unresolved-" + suffix;
            var unresolvedOrch = await ResolveCallerAsync(db, orchId, tenantId,
                ["api.read", "projects.orchestrator"], project.ProjectId, unresolvedRunId);
            var unresolvedEx = await Assert.ThrowsAsync<ProjectConfigException>(() =>
                service.AcceptInteractiveRunSelectionAsync(
                    unresolvedOrch, project.ProjectId, unresolvedRunId,
                    new InteractiveRunSelectionRequest(unresolvedConfig.Revision), CancellationToken.None));
            Assert.Equal("model_provider_binding_unavailable", unresolvedEx.Code);
            var notFound = await Assert.ThrowsAsync<ProjectConfigException>(() =>
                service.GetRunSelectionAsync(unresolvedOrch, project.ProjectId, unresolvedRunId, CancellationToken.None));
            Assert.Equal(StatusCodes.Status404NotFound, notFound.StatusCode);
        });

    [Fact]
    public async Task InteractiveAdmissionPreservesLegacyEmptyRequiredEgressWhenFeatureGateIsOff() =>
        await RunWithIsolatedProjectsAsync(async tests =>
        {
            await using var db = tests.CreateDbContext();
            var authority = new ProjectsConfigPrivilegedAuthorityStore(
                tests.CreateDbContextOptions(), TimeProvider.System);
            var service = new ProjectsConfigService(
                db, CreateProviderCatalog(), TimeProvider.System);
            var suffix = Guid.NewGuid().ToString("N")[..12];
            var tenantId = "egress-legacy-" + suffix;
            var admin = await SeedCallerAsync(db, authority, "legacy-admin-" + suffix, tenantId,
                ["api.read", "projects.admin"], ProjectAuthorityResourceType.Platform,
                ProjectAuthorizationOwner.PlatformResourceId, ProjectAuthorityRole.PlatformAdmin);
            var owner = await SeedCallerAsync(db, authority, "legacy-owner-" + suffix, tenantId,
                ["api.read", "projects.admin"], ProjectAuthorityResourceType.Tenant,
                tenantId, ProjectAuthorityRole.TenantAdmin);

            var provider = await SeedAvailablePlatformByokProviderWithUrlAsync(
                tests, admin, "legacy-byok-" + suffix, "https://legacy-provider.example.com/v1");
            var defaultsHead = await service.GetPlatformRuntimeDefaultsAsync(admin, CancellationToken.None);
            _ = await service.UpdatePlatformRuntimeDefaultsAsync(
                admin, defaultsHead.Revision, PlatformDefaults(), CancellationToken.None);

            var project = await service.CreateProjectAsync(owner, "Legacy project " + suffix, CancellationToken.None);
            var orchId = "legacy-orch-" + suffix;
            await SeedCallerAsync(db, authority, orchId, tenantId,
                ["api.read", "projects.orchestrator"], ProjectAuthorityResourceType.Project,
                project.ProjectId, ProjectAuthorityRole.Orchestrator);

            var config = await service.UpdateProjectConfigurationAsync(
                owner, project.ProjectId, project.ConfigurationRevision,
                ProjectSettings() with { ModelSelection = ToSlotBackedByokSelection(provider, "high") },
                CancellationToken.None);
            var runId = "run-legacy-" + suffix;
            var orch = await ResolveCallerAsync(db, orchId, tenantId,
                ["api.read", "projects.orchestrator"], project.ProjectId, runId);
            var admitted = await service.AcceptInteractiveRunSelectionAsync(
                orch, project.ProjectId, runId,
                new InteractiveRunSelectionRequest(config.Revision), CancellationToken.None);
            Assert.Empty(admitted.RequiredEgress);
        });

    [Fact]
    public async Task InteractiveAdmissionWithHostedRootAndDirectChildByokRespectsResolvedMaxChildrenAndLegacyGate() =>
        await RunWithIsolatedProjectsAsync(async tests =>
        {
            await using var db = tests.CreateDbContext();
            var authority = new ProjectsConfigPrivilegedAuthorityStore(
                tests.CreateDbContextOptions(), TimeProvider.System);
            var gatedService = new ProjectsConfigService(
                db, CreateProviderCatalog(), TimeProvider.System, admittedRunModelEgressEnabled: true);
            var legacyService = new ProjectsConfigService(
                db, CreateProviderCatalog(), TimeProvider.System, admittedRunModelEgressEnabled: false);
            var suffix = Guid.NewGuid().ToString("N")[..12];
            var tenantId = "egress-mixed-" + suffix;
            var admin = await SeedCallerAsync(db, authority, "mixed-admin-" + suffix, tenantId,
                ["api.read", "projects.admin"], ProjectAuthorityResourceType.Platform,
                ProjectAuthorizationOwner.PlatformResourceId, ProjectAuthorityRole.PlatformAdmin);
            var owner = await SeedCallerAsync(db, authority, "mixed-owner-" + suffix, tenantId,
                ["api.read", "projects.admin"], ProjectAuthorityResourceType.Tenant,
                tenantId, ProjectAuthorityRole.TenantAdmin);

            var childProvider = await SeedAvailablePlatformByokProviderWithUrlAsync(
                tests, admin, "child-byok-" + suffix, "https://child-byok.example.com/v1");
            var unusedChildProvider = await SeedAvailablePlatformByokProviderWithUrlAsync(
                tests, admin, "unused-child-" + suffix, "https://unused-child.example.com/v1");

            var defaultsHead = await gatedService.GetPlatformRuntimeDefaultsAsync(admin, CancellationToken.None);
            _ = await gatedService.UpdatePlatformRuntimeDefaultsAsync(
                admin,
                defaultsHead.Revision,
                PlatformDefaults() with
                {
                    EgressBaseline =
                    [
                        DnsRule(EgressProtocol.Tcp),
                        DnsRule(EgressProtocol.Udp),
                        Fqdn(NetworkEgressPurpose.ModelEndpoint, "child-byok.example.com"),
                        Fqdn(NetworkEgressPurpose.PackageRegistry, "storage.example.com"),
                    ],
                },
                CancellationToken.None);

            var project = await gatedService.CreateProjectAsync(owner, "Mixed root project " + suffix, CancellationToken.None);
            var orchId = "mixed-orch-" + suffix;
            await SeedCallerAsync(db, authority, orchId, tenantId,
                ["api.read", "projects.orchestrator"], ProjectAuthorityResourceType.Project,
                project.ProjectId, ProjectAuthorityRole.Orchestrator);

            // 1. MaxChildren = 0 (children disabled): HostedCopilot root + unused child BYOK outside allowlist
            // must succeed and record empty RequiredEgress.
            var childDisabledConfig = await gatedService.UpdateProjectConfigurationAsync(
                owner, project.ProjectId, project.ConfigurationRevision,
                ProjectSettings() with
                {
                    ModelSelection = null,
                    EgressNarrowing =
                    [
                        DnsRule(EgressProtocol.Tcp),
                        DnsRule(EgressProtocol.Udp),
                        Fqdn(NetworkEgressPurpose.ModelEndpoint, "child-byok.example.com"),
                    ],
                    ModelTaskOverrides =
                    [
                        new(ModelTaskKind.CodeWriting, ToSlotBackedByokOverride(unusedChildProvider, "high")),
                    ],
                    RunLimits = new CopilotRunLimitOverrides { MaxModelTurns = 6, MaxChildren = 0 },
                },
                CancellationToken.None);
            var disabledRunId = "run-disabled-" + suffix;
            var disabledOrch = await ResolveCallerAsync(db, orchId, tenantId,
                ["api.read", "projects.orchestrator"], project.ProjectId, disabledRunId);
            var disabledAdmitted = await gatedService.AcceptInteractiveRunSelectionAsync(
                disabledOrch, project.ProjectId, disabledRunId,
                new InteractiveRunSelectionRequest(childDisabledConfig.Revision), CancellationToken.None);
            Assert.Empty(disabledAdmitted.RequiredEgress);
            Assert.Empty((await gatedService.GetRunSelectionAsync(
                disabledOrch, project.ProjectId, disabledRunId, CancellationToken.None)).RequiredEgress);

            // 2. MaxChildren > 0 (children eligible): HostedCopilot root + distinct direct child BYOK
            // records the child BYOK TCP/443 ModelEndpoint plus kube-dns TCP/53 and UDP/53.
            var childEligibleConfig = await gatedService.UpdateProjectConfigurationAsync(
                owner, project.ProjectId, childDisabledConfig.Revision,
                childDisabledConfig.Configuration with
                {
                    ModelTaskOverrides =
                    [
                        new(ModelTaskKind.CodeWriting, ToSlotBackedByokOverride(childProvider, "high")),
                    ],
                    RunLimits = new CopilotRunLimitOverrides { MaxModelTurns = 6, MaxChildren = 2 },
                },
                CancellationToken.None);
            var eligibleRunId = "run-eligible-" + suffix;
            var eligibleOrch = await ResolveCallerAsync(db, orchId, tenantId,
                ["api.read", "projects.orchestrator"], project.ProjectId, eligibleRunId);
            var eligibleAdmitted = await gatedService.AcceptInteractiveRunSelectionAsync(
                eligibleOrch, project.ProjectId, eligibleRunId,
                new InteractiveRunSelectionRequest(childEligibleConfig.Revision), CancellationToken.None);
            NetworkEgressRule[] expectedChild =
            [
                DnsRule(EgressProtocol.Tcp),
                DnsRule(EgressProtocol.Udp),
                Fqdn(NetworkEgressPurpose.ModelEndpoint, "child-byok.example.com"),
            ];
            Assert.Equal(expectedChild, eligibleAdmitted.RequiredEgress);
            Assert.Equal(expectedChild, (await gatedService.GetRunSelectionAsync(
                eligibleOrch, project.ProjectId, eligibleRunId, CancellationToken.None)).RequiredEgress);

            // 3. Legacy gate off with MaxChildren > 0 still preserves empty RequiredEgress.
            var legacyRunId = "run-mixed-legacy-" + suffix;
            var legacyOrch = await ResolveCallerAsync(db, orchId, tenantId,
                ["api.read", "projects.orchestrator"], project.ProjectId, legacyRunId);
            var legacyAdmitted = await legacyService.AcceptInteractiveRunSelectionAsync(
                legacyOrch, project.ProjectId, legacyRunId,
                new InteractiveRunSelectionRequest(childEligibleConfig.Revision), CancellationToken.None);
            Assert.Empty(legacyAdmitted.RequiredEgress);
        });

    [Fact]
    public async Task InteractiveAdmissionWithDirectByokRejectsMissingDnsProtocolWithoutSavingSelection() =>
        await RunWithIsolatedProjectsAsync(async tests =>
        {
            await using var db = tests.CreateDbContext();
            var authority = new ProjectsConfigPrivilegedAuthorityStore(
                tests.CreateDbContextOptions(), TimeProvider.System);
            var service = new ProjectsConfigService(
                db, CreateProviderCatalog(), TimeProvider.System, admittedRunModelEgressEnabled: true);
            var suffix = Guid.NewGuid().ToString("N")[..12];
            var tenantId = "egress-dns-missing-" + suffix;
            var admin = await SeedCallerAsync(db, authority, "dns-admin-" + suffix, tenantId,
                ["api.read", "projects.admin"], ProjectAuthorityResourceType.Platform,
                ProjectAuthorizationOwner.PlatformResourceId, ProjectAuthorityRole.PlatformAdmin);
            var owner = await SeedCallerAsync(db, authority, "dns-owner-" + suffix, tenantId,
                ["api.read", "projects.admin"], ProjectAuthorityResourceType.Tenant,
                tenantId, ProjectAuthorityRole.TenantAdmin);

            var provider = await SeedAvailablePlatformByokProviderWithUrlAsync(
                tests, admin, "dns-byok-" + suffix, "https://model-dns.example.com/v1");
            var modelRule = Fqdn(NetworkEgressPurpose.ModelEndpoint, "model-dns.example.com");

            // 1. Platform baseline allows TCP/53 only (missing UDP/53).
            var defaultsHead = await service.GetPlatformRuntimeDefaultsAsync(admin, CancellationToken.None);
            var tcpOnlyDefaults = await service.UpdatePlatformRuntimeDefaultsAsync(
                admin,
                defaultsHead.Revision,
                PlatformDefaults() with
                {
                    EgressBaseline = [DnsRule(EgressProtocol.Tcp), modelRule],
                },
                CancellationToken.None);

            var project = await service.CreateProjectAsync(owner, "Missing DNS project " + suffix, CancellationToken.None);
            var orchId = "dns-orch-" + suffix;
            await SeedCallerAsync(db, authority, orchId, tenantId,
                ["api.read", "projects.orchestrator"], ProjectAuthorityResourceType.Project,
                project.ProjectId, ProjectAuthorityRole.Orchestrator);

            var selection = ToSlotBackedByokSelection(provider, "high");
            var tcpOnlyConfig = await service.UpdateProjectConfigurationAsync(
                owner, project.ProjectId, project.ConfigurationRevision,
                ProjectSettings() with
                {
                    ModelSelection = selection,
                    EgressNarrowing = [DnsRule(EgressProtocol.Tcp), modelRule],
                },
                CancellationToken.None);

            var missingUdpRunId = "run-missing-udp-" + suffix;
            var missingUdpOrch = await ResolveCallerAsync(db, orchId, tenantId,
                ["api.read", "projects.orchestrator"], project.ProjectId, missingUdpRunId);
            var missingUdpEx = await Assert.ThrowsAsync<ProjectConfigException>(() =>
                service.AcceptInteractiveRunSelectionAsync(
                    missingUdpOrch, project.ProjectId, missingUdpRunId,
                    new InteractiveRunSelectionRequest(tcpOnlyConfig.Revision), CancellationToken.None));
            Assert.Equal(StatusCodes.Status400BadRequest, missingUdpEx.StatusCode);
            var missingUdpNotFound = await Assert.ThrowsAsync<ProjectConfigException>(() =>
                service.GetRunSelectionAsync(missingUdpOrch, project.ProjectId, missingUdpRunId, CancellationToken.None));
            Assert.Equal(StatusCodes.Status404NotFound, missingUdpNotFound.StatusCode);

            // 2. Platform baseline allows both DNS protocols, but project narrowing allows UDP/53 only (missing TCP/53).
            _ = await service.UpdatePlatformRuntimeDefaultsAsync(
                admin,
                tcpOnlyDefaults.Revision,
                PlatformDefaults() with
                {
                    EgressBaseline = [DnsRule(EgressProtocol.Tcp), DnsRule(EgressProtocol.Udp), modelRule],
                },
                CancellationToken.None);
            var udpOnlyConfig = await service.UpdateProjectConfigurationAsync(
                owner, project.ProjectId, tcpOnlyConfig.Revision,
                tcpOnlyConfig.Configuration with
                {
                    EgressNarrowing = [DnsRule(EgressProtocol.Udp), modelRule],
                },
                CancellationToken.None);

            var missingTcpRunId = "run-missing-tcp-" + suffix;
            var missingTcpOrch = await ResolveCallerAsync(db, orchId, tenantId,
                ["api.read", "projects.orchestrator"], project.ProjectId, missingTcpRunId);
            var missingTcpEx = await Assert.ThrowsAsync<ProjectConfigException>(() =>
                service.AcceptInteractiveRunSelectionAsync(
                    missingTcpOrch, project.ProjectId, missingTcpRunId,
                    new InteractiveRunSelectionRequest(udpOnlyConfig.Revision), CancellationToken.None));
            Assert.Equal(StatusCodes.Status400BadRequest, missingTcpEx.StatusCode);
            var missingTcpNotFound = await Assert.ThrowsAsync<ProjectConfigException>(() =>
                service.GetRunSelectionAsync(missingTcpOrch, project.ProjectId, missingTcpRunId, CancellationToken.None));
            Assert.Equal(StatusCodes.Status404NotFound, missingTcpNotFound.StatusCode);
        });

    private static NetworkEgressRule DnsRule(EgressProtocol protocol) =>
        new(NetworkEgressPurpose.DnsResolver, NetworkEgressDestinationKind.KubernetesService,
            "kube-system/kube-dns", 53, protocol);

    private static ModelSelectionOverride ToSlotBackedByokOverride(
        ModelProviderBindingRevision provider, string effort) =>
        new(provider.ProviderId, effort, RuntimeModelBindingsResolver.Pin(provider, effort))
        {
            CredentialReference = provider.CredentialReference,
            CredentialIdentity = provider.CredentialIdentity,
        };

    private static ModelSelectionSettings ToSlotBackedByokSelection(
        ModelProviderBindingRevision provider, string effort) =>
        new(provider.ProviderId, provider.CredentialReference, ModelSourceMode.Byok)
        {
            ReasoningEffort = effort,
            CredentialIdentity = provider.CredentialIdentity,
            ModelBindingPin = RuntimeModelBindingsResolver.Pin(provider, effort),
        };

    private static async Task<ModelProviderBindingRevision> SeedAvailablePlatformByokProviderWithUrlAsync(
        ProjectsConfigPostgresTests tests,
        ProjectAuthorizationContext admin,
        string providerId,
        string baseUrl)
    {
        var credentialSlotId = Guid.NewGuid();
        var secretId = "platform-slot-" + providerId;
        var rateCard = new RuntimeRateCardPin(
            "card-" + providerId,
            "v1",
            new string('c', 64),
            new ManualRuntimeRateCardReadProvenance(
                "https://pricing.example/platform-card", new DateOnly(2026, 1, 1)));
        await using var connection = await tests.OpenOwnerConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await using (var disable = new NpgsqlCommand(
            "ALTER TABLE projects_config.model_providers DISABLE TRIGGER USER; " +
            "ALTER TABLE projects_config.model_provider_revisions DISABLE TRIGGER USER;",
            connection, transaction))
            await disable.ExecuteNonQueryAsync();
        try
        {
            await using var command = new NpgsqlCommand(
                """
                INSERT INTO projects_config.model_providers
                  (provider_id, scope, project_id, display_name, type, base_url, deployment, wire_api,
                   reasoning_efforts, prompt_capacity_tokens, state, current_revision,
                   created_by_actor_id, created_at, updated_by_actor_id, updated_at)
                VALUES (@provider, 'Platform', NULL, 'Model provider', 'openai',
                        @base_url, 'deployment-1', 'responses',
                        ARRAY['low', 'high'], 32768, 'Available', 1,
                        @actor, now(), @actor, now());
                INSERT INTO projects_config.model_provider_revisions
                  (provider_id, provider_revision, scope, project_id, operation_id, request_fingerprint,
                   display_name, type, base_url, deployment, wire_api, reasoning_efforts,
                   prompt_capacity_tokens, configuration_hash, credential_version, credential_slot_id,
                   credential_secret_id, rate_card_id, rate_card_version, rate_card_pin_json,
                   created_by_actor_id, created_at)
                VALUES (@provider, 1, 'Platform', NULL, @operation, repeat('a', 64),
                        'Model provider', 'openai', @base_url, 'deployment-1',
                        'responses', ARRAY['low', 'high'], 32768, repeat('b', 64), 'v1',
                        @slot, @secret, @card_id, @card_version, @pin, @actor, now());
                """,
                connection, transaction);
            command.Parameters.AddWithValue("provider", providerId);
            command.Parameters.AddWithValue("base_url", baseUrl);
            command.Parameters.AddWithValue("actor", admin.ActorId);
            command.Parameters.AddWithValue("operation", Guid.NewGuid());
            command.Parameters.AddWithValue("slot", credentialSlotId);
            command.Parameters.AddWithValue("secret", secretId);
            command.Parameters.AddWithValue("card_id", rateCard.RateCardId);
            command.Parameters.AddWithValue("card_version", rateCard.RateCardVersion);
            command.Parameters.AddWithValue("pin", NpgsqlDbType.Jsonb,
                JsonSerializer.Serialize(rateCard, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
            await command.ExecuteNonQueryAsync();
        }
        finally
        {
            await using var enable = new NpgsqlCommand(
                "ALTER TABLE projects_config.model_providers ENABLE TRIGGER USER; " +
                "ALTER TABLE projects_config.model_provider_revisions ENABLE TRIGGER USER;",
                connection, transaction);
            await enable.ExecuteNonQueryAsync();
        }
        await transaction.CommitAsync();

        return new ModelProviderBindingRevision(
            ModelProviderBindingRevision.CurrentContractVersion,
            providerId,
            ModelProviderBindingScope.Platform,
            null,
            "Model provider",
            "openai",
            baseUrl,
            "deployment-1",
            "responses",
            null,
            ["low", "high"],
            32768,
            1,
            "v1",
            rateCard.RateCardId,
            rateCard.RateCardVersion,
            new string('b', 64))
        {
            CredentialIdentity = new ModelCredentialIdentity(
                credentialSlotId, ModelProviderBindingScope.Platform, null, providerId),
            CredentialReference = new SecretRef(secretId, "v1"),
            RateCardPin = rateCard,
        };
    }
}
