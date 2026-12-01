using System.Net;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Agentweaver.Abstractions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Connections.Features;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace Agentweaver.Projects.Config.Tests;

public sealed partial class ProjectsConfigPostgresTests
{
    [Fact]
    public async Task ProviderRemovalReplaysOriginalRevisionAndFinalizesOnce()
    {
        await using var db = CreateDbContext();
        var authority = new ProjectsConfigPrivilegedAuthorityStore(
            CreateDbContextOptions(), TimeProvider.System);
        var suffix = Guid.NewGuid().ToString("N");
        var tenantId = "removal-tenant-" + suffix;
        var caller = await SeedCallerAsync(
            db, authority, "removal-admin-" + suffix, tenantId,
            ["api.read", "projects.admin"],
            ProjectAuthorityResourceType.Platform,
            ProjectAuthorizationOwner.PlatformResourceId,
            ProjectAuthorityRole.PlatformAdmin);
        var draftService = new ModelProviderDraftService(db, TimeProvider.System);
        var removalService = new ModelProviderRemovalService(db, TimeProvider.System, ClearLegacyCheck);
        var providerId = "removal-provider-" + suffix;
        await draftService.SaveAsync(
            caller, ModelProviderBindingScope.Platform, null, providerId,
            new SaveModelProviderDraftRequest(
                Guid.NewGuid(), 0, "Removal provider", "openai",
                "https://api.openai.com/v1", "gpt-5"),
            CancellationToken.None);
        var operationId = Guid.NewGuid();
        var request = new RemoveModelProviderRequest(operationId, 1);

        var accepted = await removalService.RemoveAsync(
            caller, ModelProviderBindingScope.Platform, null, providerId,
            request, CancellationToken.None);
        var replay = await removalService.RemoveAsync(
            caller, ModelProviderBindingScope.Platform, null, providerId,
            request, CancellationToken.None);

        Assert.Equal("pending", accepted.Status);
        Assert.Equal("pending", replay.Status);
        Assert.Single(await db.ModelProviderRemovals
            .Where(item => item.ProviderId == providerId)
            .ToArrayAsync());
        var removal = await db.ModelProviderRemovals.AsNoTracking()
            .SingleAsync(item => item.ProviderId == providerId);
        var receipt = new ModelProviderRemovalReceipt(
            operationId, ModelProviderBindingScope.Platform, null, providerId, 1,
            removal.IntentFingerprint, tenantId,
            ModelProviderRemovalReceiptOutcome.NoSlot, null, null);

        var completed = await removalService.FinalizeAsync(receipt, CancellationToken.None);
        var completedReplay = await removalService.RemoveAsync(
            caller, ModelProviderBindingScope.Platform, null, providerId,
            request, CancellationToken.None);
        var head = await db.ModelProviderDrafts.AsNoTracking().SingleAsync(item =>
            item.ProviderId == providerId);
        var terminal = await db.ModelProviderDraftRevisions.AsNoTracking().SingleAsync(item =>
            item.ProviderId == providerId && item.ProviderRevision == 2);

        Assert.Equal("complete", completed.Status);
        Assert.Equal("complete", completedReplay.Status);
        Assert.Equal(ModelProviderDraftState.Disabled, head.State);
        Assert.Equal(2, head.CurrentRevision);
        Assert.Null(terminal.CredentialVersion);
        Assert.Null(terminal.RateCardPinJson);
        await Assert.ThrowsAsync<ModelProviderRemovalException>(() =>
            removalService.RemoveAsync(
                caller, ModelProviderBindingScope.Platform, null, providerId,
                request with { OperationId = Guid.NewGuid() }, CancellationToken.None));
        await db.RoleAssignments
            .Where(item => item.MembershipId == caller.MembershipId)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(item => item.State, ProjectAuthorityRecordState.Revoked)
                .SetProperty(item => item.Revision, item => item.Revision + 1),
                CancellationToken.None);
        await Assert.ThrowsAsync<ProjectConfigException>(() =>
            removalService.RemoveAsync(
                caller, ModelProviderBindingScope.Platform, null, providerId,
                request, CancellationToken.None));
    }

    [Fact]
    public async Task RemovalOperationIdIsUniqueAcrossProviders()
    {
        await using var db = CreateDbContext();
        var authority = new ProjectsConfigPrivilegedAuthorityStore(
            CreateDbContextOptions(), TimeProvider.System);
        var suffix = Guid.NewGuid().ToString("N");
        var tenantId = "removal-unique-" + suffix;
        var caller = await SeedCallerAsync(
            db, authority, "removal-unique-admin-" + suffix, tenantId,
            ["api.read", "projects.admin"],
            ProjectAuthorityResourceType.Platform,
            ProjectAuthorizationOwner.PlatformResourceId,
            ProjectAuthorityRole.PlatformAdmin);
        var draftService = new ModelProviderDraftService(db, TimeProvider.System);
        var removalService = new ModelProviderRemovalService(db, TimeProvider.System, ClearLegacyCheck);
        var providerA = "removal-a-" + suffix;
        var providerB = "removal-b-" + suffix;
        foreach (var provider in new[] { providerA, providerB })
            await draftService.SaveAsync(
                caller, ModelProviderBindingScope.Platform, null, provider,
                new SaveModelProviderDraftRequest(
                    Guid.NewGuid(), 0, "Removal " + provider, "openai",
                    "https://api.openai.com/v1", "gpt-5"),
                CancellationToken.None);
        var operationId = Guid.NewGuid();

        _ = await removalService.RemoveAsync(
            caller, ModelProviderBindingScope.Platform, null, providerA,
            new(operationId, 1), CancellationToken.None);
        var error = await Assert.ThrowsAsync<ModelProviderRemovalException>(() =>
            removalService.RemoveAsync(
                caller, ModelProviderBindingScope.Platform, null, providerB,
                new(operationId, 1), CancellationToken.None));

        Assert.Equal(409, error.StatusCode);
        Assert.Single(await db.ModelProviderRemovals.AsNoTracking().Where(item =>
            item.OperationId == operationId).ToArrayAsync());
    }

    [Fact]
    public async Task RemovalCannotReuseMetadataOperationId()
    {
        await using var db = CreateDbContext();
        var authority = new ProjectsConfigPrivilegedAuthorityStore(
            CreateDbContextOptions(), TimeProvider.System);
        var suffix = Guid.NewGuid().ToString("N");
        var tenantId = "removal-reserve-" + suffix;
        var caller = await SeedCallerAsync(
            db, authority, "removal-reserve-admin-" + suffix, tenantId,
            ["api.read", "projects.admin"],
            ProjectAuthorityResourceType.Platform,
            ProjectAuthorizationOwner.PlatformResourceId,
            ProjectAuthorityRole.PlatformAdmin);
        var draftService = new ModelProviderDraftService(db, TimeProvider.System);
        var removalService = new ModelProviderRemovalService(db, TimeProvider.System, ClearLegacyCheck);
        var operationId = Guid.NewGuid();
        var providerId = "removal-reserve-" + suffix;
        await draftService.SaveAsync(
            caller, ModelProviderBindingScope.Platform, null, providerId,
            new SaveModelProviderDraftRequest(
                operationId, 0, "Reserved operation", "openai",
                "https://api.openai.com/v1", "gpt-5"),
            CancellationToken.None);

        var error = await Assert.ThrowsAsync<ModelProviderRemovalException>(() =>
            removalService.RemoveAsync(
                caller, ModelProviderBindingScope.Platform, null, providerId,
                new(operationId, 1), CancellationToken.None));

        Assert.Equal(409, error.StatusCode);
        Assert.False(await db.ModelProviderRemovals.AsNoTracking().AnyAsync(item =>
            item.OperationId == operationId));
    }

    [Fact]
    public async Task PendingRemovalRejectsNewCredentialPreflight()
    {
        await using var db = CreateDbContext();
        var authority = new ProjectsConfigPrivilegedAuthorityStore(
            CreateDbContextOptions(), TimeProvider.System);
        var suffix = Guid.NewGuid().ToString("N");
        var tenantId = "removal-preflight-" + suffix;
        var caller = await SeedCallerAsync(
            db, authority, "removal-preflight-admin-" + suffix, tenantId,
            ["api.read", "projects.admin"],
            ProjectAuthorityResourceType.Platform,
            ProjectAuthorizationOwner.PlatformResourceId,
            ProjectAuthorityRole.PlatformAdmin);
        var providerId = "removal-preflight-provider-" + suffix;
        var drafts = new ModelProviderDraftService(db, TimeProvider.System);
        await drafts.SaveAsync(
            caller, ModelProviderBindingScope.Platform, null, providerId,
            new SaveModelProviderDraftRequest(
                Guid.NewGuid(), 0, "Pending provider", "openai",
                "https://api.openai.com/v1", "gpt-5"),
            CancellationToken.None);
        var removals = new ModelProviderRemovalService(db, TimeProvider.System, ClearLegacyCheck);
        await removals.RemoveAsync(
            caller, ModelProviderBindingScope.Platform, null, providerId,
            new(Guid.NewGuid(), 1), CancellationToken.None);
        var operationId = Guid.NewGuid();

        var error = await Assert.ThrowsAsync<ModelProviderCredentialPublicationV2Exception>(() =>
            new ModelProviderCredentialPublicationV2Service(db, TimeProvider.System).PreflightAsync(
                new ModelProviderCredentialPublicationPreflightRequest(
                    operationId, ModelProviderBindingScope.Platform, null, providerId,
                    caller.Issuer, caller.ActorId, tenantId, null, null, "draft-snapshot"),
                CancellationToken.None));

        Assert.Equal("provider_removal_pending", error.Code);
        Assert.Empty(await db.ModelProviderCredentialPreflights.AsNoTracking().Where(item =>
            item.OperationId == operationId).ToArrayAsync());
    }

    [Fact]
    public Task RemovingActivePlatformProviderRestoresHostedFallbackInAcceptance() =>
        RunWithIsolatedProjectsAsync(async isolated =>
        {
            await using var db = isolated.CreateDbContext();
            var authority = new ProjectsConfigPrivilegedAuthorityStore(
                isolated.CreateDbContextOptions(), TimeProvider.System);
            var service = new ProjectsConfigService(db, CreateProviderCatalog(), TimeProvider.System);
            var suffix = Guid.NewGuid().ToString("N");
            var tenantId = "removal-default-" + suffix;
            var caller = await SeedCallerAsync(
                db, authority, "removal-default-admin-" + suffix, tenantId,
                ["api.read", "projects.admin"],
                ProjectAuthorityResourceType.Platform,
                ProjectAuthorizationOwner.PlatformResourceId,
                ProjectAuthorityRole.PlatformAdmin);
            var initial = await service.UpdatePlatformRuntimeDefaultsAsync(
                caller, 0, PlatformDefaults(), CancellationToken.None);
            var providerId = "removal-default-provider-" + suffix;
            var provider = await SeedAvailablePlatformByokProviderAsync(isolated, db, caller, providerId);
            var activated = await service.ActivatePlatformModelProviderAsync(
                caller, providerId, initial.Revision, provider.ProviderRevision,
                CancellationToken.None);

            var tenantAdmin = await SeedCallerAsync(
                db, authority, "removal-default-tenant-admin-" + suffix, tenantId,
                ["api.read", "projects.admin"],
                ProjectAuthorityResourceType.Tenant,
                tenantId,
                ProjectAuthorityRole.TenantAdmin);
            var project = await service.CreateProjectAsync(
                tenantAdmin, "Fallback project " + suffix, CancellationToken.None);
            var orchestratorId = "removal-default-orch-" + suffix;
            await SeedCallerAsync(
                db, authority, orchestratorId, tenantId,
                ["api.read", "projects.orchestrator"],
                ProjectAuthorityResourceType.Project, project.ProjectId,
                ProjectAuthorityRole.Orchestrator);
            var pinnedRunId = "pinned-run-" + suffix;
            var pinnedOrchestrator = await ResolveCallerAsync(
                db, orchestratorId, tenantId, ["api.read", "projects.orchestrator"],
                boundProjectId: project.ProjectId, boundRunId: pinnedRunId);
            var pinnedRun = await service.AcceptInteractiveRunSelectionAsync(
                pinnedOrchestrator, project.ProjectId, pinnedRunId,
                new InteractiveRunSelectionRequest(project.ConfigurationRevision), CancellationToken.None);
            Assert.Contains(pinnedRun.ModelSelections,
                item => item.Selection.Reference == providerId);

            var removal = await new ModelProviderRemovalService(db, TimeProvider.System, ClearLegacyCheck).RemoveAsync(
                caller, ModelProviderBindingScope.Platform, null, providerId,
                new(Guid.NewGuid(), provider.ProviderRevision), CancellationToken.None);
            var after = await service.GetPlatformRuntimeDefaultsAsync(caller, CancellationToken.None);

            Assert.Equal("pending", removal.Status);
            Assert.Equal(activated.SettingsRevision + 1, after.Revision);
            Assert.Equal(PlatformModelDefaultSwitchMode.ExplicitHosted,
                after.Defaults!.ModelDefaultSwitch.Mode);

            var replayedPin = await service.GetRunSelectionAsync(
                pinnedOrchestrator, project.ProjectId, pinnedRunId, CancellationToken.None);
            Assert.Contains(replayedPin.ModelSelections,
                item => item.Selection.Reference == providerId);

            var nextRunId = "next-run-" + suffix;
            var nextOrchestrator = await ResolveCallerAsync(
                db, orchestratorId, tenantId, ["api.read", "projects.orchestrator"],
                boundProjectId: project.ProjectId, boundRunId: nextRunId);
            var nextRun = await service.AcceptInteractiveRunSelectionAsync(
                nextOrchestrator, project.ProjectId, nextRunId,
                new InteractiveRunSelectionRequest(project.ConfigurationRevision), CancellationToken.None);
            Assert.DoesNotContain(nextRun.ModelSelections,
                item => item.Selection.Reference == providerId);
        });

    [Fact]
    public async Task ProviderRemovalAndReplayRequireExactProjectBinding()
    {
        await using var db = CreateDbContext();
        var authority = new ProjectsConfigPrivilegedAuthorityStore(
            CreateDbContextOptions(), TimeProvider.System);
        var suffix = Guid.NewGuid().ToString("N");
        var tenantId = "removal-bind-" + suffix;
        var ownerSubject = "removal-bind-owner-" + suffix;
        var tenantAdmin = await SeedCallerAsync(
            db, authority, ownerSubject, tenantId,
            ["api.read", "projects.admin"],
            ProjectAuthorityResourceType.Tenant,
            tenantId,
            ProjectAuthorityRole.TenantAdmin);
        var project = await new ProjectsConfigService(db, CreateProviderCatalog(), TimeProvider.System)
            .CreateProjectAsync(tenantAdmin, "Binding test", CancellationToken.None);
        var unboundOwner = await ResolveCallerAsync(
            db, ownerSubject, tenantId, ["api.read", "projects.admin"]);
        var boundOwner = await ResolveCallerAsync(
            db, ownerSubject, tenantId, ["api.read", "projects.admin"],
            boundProjectId: project.ProjectId);
        var providerId = "removal-bind-provider-" + suffix;
        await new ModelProviderDraftService(db, TimeProvider.System).SaveAsync(
            boundOwner, ModelProviderBindingScope.Project, project.ProjectId, providerId,
            new SaveModelProviderDraftRequest(
                Guid.NewGuid(), 0, "Bound provider", "openai",
                "https://api.openai.com/v1", "gpt-5"),
            CancellationToken.None);
        var removals = new ModelProviderRemovalService(db, TimeProvider.System, ClearLegacyCheck);
        var request = new RemoveModelProviderRequest(Guid.NewGuid(), 1);

        var removeForbidden = await Assert.ThrowsAsync<ProjectConfigException>(() =>
            removals.RemoveAsync(
                unboundOwner, ModelProviderBindingScope.Project, project.ProjectId, providerId,
                request, CancellationToken.None));
        Assert.Equal(403, removeForbidden.StatusCode);

        var accepted = await removals.RemoveAsync(
            boundOwner, ModelProviderBindingScope.Project, project.ProjectId, providerId,
            request, CancellationToken.None);
        Assert.Equal("pending", accepted.Status);

        var replayForbidden = await Assert.ThrowsAsync<ProjectConfigException>(() =>
            removals.ReplayAsync(
                unboundOwner, ModelProviderBindingScope.Project, project.ProjectId, providerId,
                request, CancellationToken.None));
        Assert.Equal(403, replayForbidden.StatusCode);

        var replayAllowed = await removals.ReplayAsync(
            boundOwner, ModelProviderBindingScope.Project, project.ProjectId, providerId,
            request, CancellationToken.None);
        Assert.Equal("pending", replayAllowed.Status);
    }

    [Fact]
    public async Task ProviderRemovalAcceptanceSwitchDefaultsOffWhilePreservingReplayAndPrivateRoutes()
    {
        await using var db = CreateDbContext();
        var authority = new ProjectsConfigPrivilegedAuthorityStore(
            CreateDbContextOptions(), TimeProvider.System);
        var suffix = Guid.NewGuid().ToString("N");
        var tenantId = "removal-switch-" + suffix;
        var subject = "removal-switch-admin-" + suffix;
        var caller = await SeedCallerAsync(
            db, authority, subject, tenantId,
            ["api.read", "projects.admin"],
            ProjectAuthorityResourceType.Platform,
            ProjectAuthorizationOwner.PlatformResourceId,
            ProjectAuthorityRole.PlatformAdmin);
        var providerId = "removal-switch-provider-" + suffix;
        await new ModelProviderDraftService(db, TimeProvider.System).SaveAsync(
            caller, ModelProviderBindingScope.Platform, null, providerId,
            new SaveModelProviderDraftRequest(
                Guid.NewGuid(), 0, "Switch provider", "openai",
                "https://api.openai.com/v1", "gpt-5"),
            CancellationToken.None);

        var existingOp = Guid.NewGuid();
        var existingRequest = new RemoveModelProviderRequest(existingOp, 1);
        await new ModelProviderRemovalService(db, TimeProvider.System, ClearLegacyCheck).RemoveAsync(
            caller, ModelProviderBindingScope.Platform, null, providerId,
            existingRequest, CancellationToken.None);

        using var host = await new HostBuilder()
            .ConfigureWebHost(web =>
            {
                web.UseTestServer();
                web.ConfigureAppConfiguration(config =>
                    config.AddInMemoryCollection(new Dictionary<string, string?>()));
                web.ConfigureServices(services =>
                {
                    services.AddRouting();
                    services.AddAuthentication(ProjectSummaryTestAuthenticationHandler.SchemeName)
                        .AddScheme<AuthenticationSchemeOptions, ProjectSummaryTestAuthenticationHandler>(
                            ProjectSummaryTestAuthenticationHandler.SchemeName, _ => { });
                    services.AddAuthorization(options =>
                    {
                        options.AddPolicy(
                            ProjectAuthorizationOwner.BrokerRunBindingAuthorizationPolicy,
                            policy => policy.RequireAuthenticatedUser());
                        options.AddPolicy(
                            ProjectAuthorizationOwner.BrokerCredentialPublicationAuthorizationPolicy,
                            policy => policy.RequireAuthenticatedUser());
                    });
                    services.AddDbContextFactory<ProjectsConfigDbContext>(options => options.UseNpgsql(
                        fixture.DataSource,
                        npgsql => npgsql.MigrationsHistoryTable(
                            "__ef_migrations_history", ProjectsConfigDbContext.Schema)));
                    services.AddSingleton(TimeProvider.System);
                    services.AddSingleton(new ProjectsConfigIdentityOptions(TestIssuer));
                    services.AddScoped<ProjectAuthorizationOwner>();
                    services.AddScoped<ModelProviderRemovalService>();
                });
                web.Configure(app =>
                {
                    app.UseRouting();
                    app.UseAuthentication();
                    app.UseAuthorization();
                    app.UseEndpoints(endpoints => endpoints.MapModelProviderRemovalEndpoints(privateEnabled: true));
                });
            })
            .StartAsync();

        using var client = host.GetTestClient();

        HttpRequestMessage DeleteRequest(Guid operationId)
        {
            var message = new HttpRequestMessage(
                HttpMethod.Delete, $"/api/platform/byok-providers/{providerId}")
            {
                Content = new StringContent(
                    JsonSerializer.Serialize(new { operationId, expectedRevision = 1 }),
                    Encoding.UTF8, "application/json"),
            };
            message.Headers.Add("X-Test-Subject", subject);
            message.Headers.Add("X-Test-Scope", "api.read projects.admin");
            message.Headers.Add(ProjectAuthorizationOwner.TenantSelectorHeader, tenantId);
            return message;
        }

        using (var newReq = DeleteRequest(Guid.NewGuid()))
        using (var newResp = await client.SendAsync(newReq))
        {
            Assert.Equal(HttpStatusCode.ServiceUnavailable, newResp.StatusCode);
            var body = await newResp.Content.ReadAsStringAsync();
            Assert.Contains("provider_removal_unavailable", body, StringComparison.Ordinal);
        }

        using (var replayReq = DeleteRequest(existingOp))
        using (var replayResp = await client.SendAsync(replayReq))
        {
            Assert.Equal(HttpStatusCode.Accepted, replayResp.StatusCode);
        }

        var internalReq = new HttpRequestMessage(
            HttpMethod.Post, ModelProviderRemovalEndpoints.BaseRoute + "/pending")
        {
            Content = new StringContent("""{"pageSize":10}""", Encoding.UTF8, "application/json"),
        };
        using (var internalResp = await client.SendAsync(internalReq))
        {
            Assert.NotEqual(HttpStatusCode.NotFound, internalResp.StatusCode);
        }
    }

    [Fact]
    public async Task PreflightRejectsRetryOfPreviousOperationIdWhenRemovalIsPending()
    {
        await using var db = CreateDbContext();
        var authority = new ProjectsConfigPrivilegedAuthorityStore(
            CreateDbContextOptions(), TimeProvider.System);
        var suffix = Guid.NewGuid().ToString("N");
        var tenantId = "removal-preflight-retry-" + suffix;
        var caller = await SeedCallerAsync(
            db, authority, "removal-preflight-retry-admin-" + suffix, tenantId,
            ["api.read", "projects.admin"],
            ProjectAuthorityResourceType.Platform,
            ProjectAuthorizationOwner.PlatformResourceId,
            ProjectAuthorityRole.PlatformAdmin);
        var providerId = "removal-preflight-retry-provider-" + suffix;
        await new ModelProviderDraftService(db, TimeProvider.System).SaveAsync(
            caller, ModelProviderBindingScope.Platform, null, providerId,
            new SaveModelProviderDraftRequest(
                Guid.NewGuid(), 0, "Preflight retry provider", "openai",
                "https://api.openai.com/v1", "gpt-5"),
            CancellationToken.None);

        var pubService = new ModelProviderCredentialPublicationV2Service(db, TimeProvider.System);
        var operationId = Guid.NewGuid();
        var preflightRequest = new ModelProviderCredentialPublicationPreflightRequest(
            operationId, ModelProviderBindingScope.Platform, null, providerId,
            caller.Issuer, caller.ActorId, tenantId, null, null, "draft-snapshot");
        var firstPreflight = await pubService.PreflightAsync(preflightRequest, CancellationToken.None);
        Assert.NotEqual(Guid.Empty, firstPreflight.PreflightId);

        await new ModelProviderRemovalService(db, TimeProvider.System, ClearLegacyCheck).RemoveAsync(
            caller, ModelProviderBindingScope.Platform, null, providerId,
            new(Guid.NewGuid(), 1), CancellationToken.None);

        var error = await Assert.ThrowsAsync<ModelProviderCredentialPublicationV2Exception>(() =>
            pubService.PreflightAsync(preflightRequest, CancellationToken.None));
        Assert.Equal("provider_removal_pending", error.Code);
        Assert.Single(await db.ModelProviderCredentialPreflights.AsNoTracking()
            .Where(item => item.OperationId == operationId).ToArrayAsync());

        var read = await pubService.ReadOperationAsync(
            new ModelProviderCredentialOperationReadRequest(
                operationId, ModelProviderBindingScope.Platform, null, providerId,
                caller.Issuer, caller.ActorId, tenantId, null, null),
            CancellationToken.None);
        Assert.Equal(tenantId, read.ResolvedTenant);
    }

    [Fact]
    public async Task FinalizeRejectsUnknownReceiptOutcomeBeforeDatabaseCall()
    {
        await using var db = CreateDbContext();
        var service = new ModelProviderRemovalService(db, TimeProvider.System, ClearLegacyCheck);
        var receipt = new ModelProviderRemovalReceipt(
            Guid.NewGuid(),
            ModelProviderBindingScope.Platform,
            null,
            "missing-provider",
            1,
            new string('a', 64),
            "tenant-1",
            (ModelProviderRemovalReceiptOutcome)999,
            Guid.NewGuid(),
            1);

        Assert.False(receipt.IsValid);
        var error = await Assert.ThrowsAsync<ModelProviderRemovalException>(() =>
            service.FinalizeAsync(receipt, CancellationToken.None));
        Assert.Equal(400, error.StatusCode);
        Assert.Equal("model_provider_removal_receipt_invalid", error.Code);
    }

    [Fact]
    public async Task DrainCredentialClaimSeparatesRemoverTenantFromClaimTenant()
    {
        await using var db = CreateDbContext();
        var authority = new ProjectsConfigPrivilegedAuthorityStore(
            CreateDbContextOptions(), TimeProvider.System);
        var suffix = Guid.NewGuid().ToString("N");
        var writerTenant = "writer-tenant-" + suffix;
        var adminTenant = "admin-tenant-" + suffix;
        var writerSubject = "writer-owner-" + suffix;
        var adminSubject = "platform-admin-" + suffix;

        var tenantAdmin = await SeedCallerAsync(
            db, authority, writerSubject, writerTenant,
            ["api.read", "projects.admin"],
            ProjectAuthorityResourceType.Tenant,
            writerTenant,
            ProjectAuthorityRole.TenantAdmin);
        var project = await new ProjectsConfigService(db, CreateProviderCatalog(), TimeProvider.System)
            .CreateProjectAsync(tenantAdmin, "Cross-tenant drain", CancellationToken.None);
        var boundWriter = await ResolveCallerAsync(
            db, writerSubject, writerTenant, ["api.read", "projects.admin"],
            boundProjectId: project.ProjectId);
        _ = await SeedCallerAsync(
            db, authority, adminSubject, adminTenant,
            ["api.read", "projects.admin"],
            ProjectAuthorityResourceType.Platform,
            ProjectAuthorizationOwner.PlatformResourceId,
            ProjectAuthorityRole.PlatformAdmin);
        var platformAdmin = await ResolveCallerAsync(
            db, adminSubject, adminTenant, ["api.read", "projects.admin"],
            boundProjectId: project.ProjectId);

        var providerId = "cross-tenant-provider-" + suffix;
        await new ModelProviderDraftService(db, TimeProvider.System).SaveAsync(
            boundWriter, ModelProviderBindingScope.Project, project.ProjectId, providerId,
            new SaveModelProviderDraftRequest(
                Guid.NewGuid(), 0, "Cross tenant provider", "openai",
                "https://api.openai.com/v1", "gpt-5"),
            CancellationToken.None);

        var credOpId = Guid.NewGuid();
        var preflight = await new ModelProviderCredentialPublicationV2Service(db, TimeProvider.System)
            .PreflightAsync(
                new ModelProviderCredentialPublicationPreflightRequest(
                    credOpId, ModelProviderBindingScope.Project, project.ProjectId, providerId,
                    boundWriter.Issuer, boundWriter.ActorId, writerTenant, null, project.ProjectId, "draft-snapshot"),
                CancellationToken.None);

        var removalOpId = Guid.NewGuid();
        var removalService = new ModelProviderRemovalService(db, TimeProvider.System, ClearLegacyCheck);
        await removalService.RemoveAsync(
            platformAdmin, ModelProviderBindingScope.Project, project.ProjectId, providerId,
            new(removalOpId, 1), CancellationToken.None);
        var removal = await db.ModelProviderRemovals.AsNoTracking()
            .SingleAsync(item => item.OperationId == removalOpId);

        var wrongRemovalTenant = await Assert.ThrowsAsync<ModelProviderRemovalException>(() =>
            removalService.DrainCredentialClaimAsync(
                new DrainModelProviderRemovalCredentialClaimRequest(
                    removalOpId, removal.IntentFingerprint, credOpId,
                    ModelProviderBindingScope.Project, project.ProjectId, providerId,
                    boundWriter.Issuer, boundWriter.ActorId, writerTenant,
                    Guid.NewGuid(), 1, 1, preflight.PreflightId, "draft-snapshot",
                    writerTenant),
                CancellationToken.None));
        Assert.Equal(409, wrongRemovalTenant.StatusCode);

        var drained = await removalService.DrainCredentialClaimAsync(
            new DrainModelProviderRemovalCredentialClaimRequest(
                removalOpId, removal.IntentFingerprint, credOpId,
                ModelProviderBindingScope.Project, project.ProjectId, providerId,
                boundWriter.Issuer, boundWriter.ActorId, null,
                Guid.NewGuid(), 1, 1, preflight.PreflightId, "draft-snapshot",
                adminTenant),
            CancellationToken.None);

        Assert.Equal("cancelled", drained.Outcome);
        Assert.Equal(writerTenant, drained.ResolvedTenant);
        var cancelOp = await db.ModelProviderCredentialOperations.AsNoTracking()
            .SingleAsync(item => item.OperationId == credOpId);
        Assert.Equal(writerTenant, cancelOp.OriginalTenant);
    }

    [Fact]
    public async Task DrainCredentialClaimFindsNoIdPublicationPreflightAfterDraftAdvanceAndWriterRevocation()
    {
        await using var db = CreateDbContext();
        var authority = new ProjectsConfigPrivilegedAuthorityStore(
            CreateDbContextOptions(), TimeProvider.System);
        var suffix = Guid.NewGuid().ToString("N");
        var writerTenant = "stale-preflight-writer-" + suffix;
        var removerTenant = "stale-preflight-remover-" + suffix;
        var writerSubject = "stale-preflight-owner-" + suffix;
        var tenantAdmin = await SeedCallerAsync(
            db, authority, writerSubject, writerTenant,
            ["api.read", "projects.admin"],
            ProjectAuthorityResourceType.Tenant,
            writerTenant,
            ProjectAuthorityRole.TenantAdmin);
        var project = await new ProjectsConfigService(db, CreateProviderCatalog(), TimeProvider.System)
            .CreateProjectAsync(tenantAdmin, "Stale preflight drain", CancellationToken.None);
        var writer = await ResolveCallerAsync(
            db, writerSubject, writerTenant, ["api.read", "projects.admin"],
            boundProjectId: project.ProjectId);
        _ = await SeedCallerAsync(
            db, authority, "stale-preflight-admin-" + suffix, removerTenant,
            ["api.read", "projects.admin"],
            ProjectAuthorityResourceType.Platform,
            ProjectAuthorizationOwner.PlatformResourceId,
            ProjectAuthorityRole.PlatformAdmin);
        var remover = await ResolveCallerAsync(
            db, "stale-preflight-admin-" + suffix, removerTenant, ["api.read", "projects.admin"],
            boundProjectId: project.ProjectId);
        var providerId = "stale-preflight-provider-" + suffix;
        var drafts = new ModelProviderDraftService(db, TimeProvider.System);
        await drafts.SaveAsync(
            writer, ModelProviderBindingScope.Project, project.ProjectId, providerId,
            new SaveModelProviderDraftRequest(
                Guid.NewGuid(), 0, "Publication at revision one", "openai",
                "https://api.openai.com/v1", "gpt-5"),
            CancellationToken.None);

        var credentialOperationId = Guid.NewGuid();
        var publications = new ModelProviderCredentialPublicationV2Service(db, TimeProvider.System);
        var preflightRequest = new ModelProviderCredentialPublicationPreflightRequest(
            credentialOperationId, ModelProviderBindingScope.Project, project.ProjectId, providerId,
            writer.Issuer, writer.ActorId, writerTenant, null, project.ProjectId, "draft-snapshot");
        var olderPreflight = await publications.PreflightAsync(
            preflightRequest,
            CancellationToken.None);
        var newestPreflight = await publications.PreflightAsync(
            preflightRequest,
            CancellationToken.None);
        if (newestPreflight.PreflightId == olderPreflight.PreflightId)
            throw new InvalidOperationException("The publication preflight was replayed instead of duplicated.");
        Assert.Equal(2, await db.ModelProviderCredentialPreflights.AsNoTracking()
            .CountAsync(item => item.OperationId == credentialOperationId));
        var tiedIssuedAt = newestPreflight.Request.OperationId == credentialOperationId
            ? await db.ModelProviderCredentialPreflights.AsNoTracking()
                .Where(item => item.PreflightId == newestPreflight.PreflightId)
                .Select(item => item.IssuedAt)
                .SingleAsync()
            : throw new InvalidOperationException("The newest preflight belongs to another operation.");
        var olderIsTieWinner = olderPreflight.PreflightId.CompareTo(newestPreflight.PreflightId) > 0;
        var olderMembershipRevision = olderIsTieWinner ? 101L : 100L;
        var newerMembershipRevision = olderIsTieWinner ? 100L : 101L;
        var olderAssignmentRevision = olderIsTieWinner ? 201L : 200L;
        var newerAssignmentRevision = olderIsTieWinner ? 200L : 201L;
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            SET LOCAL session_replication_role = replica;
            UPDATE projects_config.model_provider_credential_preflights
            SET issued_at = {tiedIssuedAt},
                membership_revision = {olderMembershipRevision},
                assignment_revision = {olderAssignmentRevision}
            WHERE preflight_id = {olderPreflight.PreflightId};
            UPDATE projects_config.model_provider_credential_preflights
            SET issued_at = {tiedIssuedAt},
                membership_revision = {newerMembershipRevision},
                assignment_revision = {newerAssignmentRevision}
            WHERE preflight_id = {newestPreflight.PreflightId};
            SET LOCAL session_replication_role = origin;
            """);

        await drafts.SaveAsync(
            writer, ModelProviderBindingScope.Project, project.ProjectId, providerId,
            new SaveModelProviderDraftRequest(
                Guid.NewGuid(), 1, "Publication at revision two", "openai",
                "https://api.openai.com/v1", "gpt-5"),
            CancellationToken.None);
        await db.RoleAssignments
            .Where(item => item.MembershipId == writer.MembershipId)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(item => item.State, ProjectAuthorityRecordState.Revoked)
                .SetProperty(item => item.Revision, item => item.Revision + 1));

        var removalOperationId = Guid.NewGuid();
        var removals = new ModelProviderRemovalService(db, TimeProvider.System, ClearLegacyCheck);
        await removals.RemoveAsync(
            remover, ModelProviderBindingScope.Project, project.ProjectId, providerId,
            new(removalOperationId, 2), CancellationToken.None);
        var removal = await db.ModelProviderRemovals.AsNoTracking()
            .SingleAsync(item => item.OperationId == removalOperationId);

        var drained = await removals.DrainCredentialClaimAsync(
            new DrainModelProviderRemovalCredentialClaimRequest(
                removalOperationId, removal.IntentFingerprint, credentialOperationId,
                ModelProviderBindingScope.Project, project.ProjectId, providerId,
                writer.Issuer, writer.ActorId, writerTenant,
                Guid.NewGuid(), 0, 1, null, "draft-snapshot", removerTenant),
            CancellationToken.None);

        Assert.Equal("cancelled", drained.Outcome);
        Assert.Equal(writerTenant, drained.ResolvedTenant);
        var cancel = await db.ModelProviderCredentialOperations.AsNoTracking()
            .SingleAsync(item => item.OperationId == credentialOperationId);
        Assert.Equal(ModelProviderCredentialOperationKind.Cancel, cancel.OperationKind);
        Assert.Equal(101L, cancel.OriginalMembershipRevision);
        Assert.Equal(201L, cancel.CurrentAssignmentRevision);
    }

    [Fact]
    public async Task ProviderRemovalAndReplaySucceedUnderRestrictedRuntimeRoleAndRejectIncompleteReceipt()
    {
        await using var db = CreateDbContext();
        var authority = new ProjectsConfigPrivilegedAuthorityStore(
            CreateDbContextOptions(), TimeProvider.System);
        var suffix = Guid.NewGuid().ToString("N");
        var tenantId = "removal-role-" + suffix;
        var subject = "removal-role-owner-" + suffix;
        var tenantAdmin = await SeedCallerAsync(
            db, authority, subject, tenantId,
            ["api.read", "projects.admin"],
            ProjectAuthorityResourceType.Tenant,
            tenantId,
            ProjectAuthorityRole.TenantAdmin);
        var project = await new ProjectsConfigService(db, CreateProviderCatalog(), TimeProvider.System)
            .CreateProjectAsync(tenantAdmin, "Restricted role removal", CancellationToken.None);
        var boundOwner = await ResolveCallerAsync(
            db, subject, tenantId, ["api.read", "projects.admin"],
            boundProjectId: project.ProjectId);
        var providerId = "removal-role-provider-" + suffix;
        await new ModelProviderDraftService(db, TimeProvider.System).SaveAsync(
            boundOwner, ModelProviderBindingScope.Project, project.ProjectId, providerId,
            new SaveModelProviderDraftRequest(
                Guid.NewGuid(), 0, "Role provider", "openai",
                "https://api.openai.com/v1", "gpt-5"),
            CancellationToken.None);

        var operationId = Guid.NewGuid();
        var request = new RemoveModelProviderRequest(operationId, 1);

        await using var runtimeDb = CreateDbContext();
        await runtimeDb.Database.OpenConnectionAsync();
        try
        {
            await runtimeDb.Database.ExecuteSqlRawAsync(
                """SET ROLE "agentweaver-id-projects-config";""");
            var runtimeRemovals = new ModelProviderRemovalService(runtimeDb, TimeProvider.System, ClearLegacyCheck);
            var accepted = await runtimeRemovals.RemoveAsync(
                boundOwner, ModelProviderBindingScope.Project, project.ProjectId, providerId,
                request, CancellationToken.None);
            Assert.Equal("pending", accepted.Status);

            var replayed = await runtimeRemovals.ReplayAsync(
                boundOwner, ModelProviderBindingScope.Project, project.ProjectId, providerId,
                request, CancellationToken.None);
            Assert.Equal("pending", replayed.Status);

            var nullOutcomeEx = await Assert.ThrowsAsync<Npgsql.PostgresException>(() =>
                runtimeDb.Database.ExecuteSqlInterpolatedAsync($"""
                    UPDATE projects_config.model_provider_removals
                    SET state = 'Completed', completed_at = now(), receipt_outcome = NULL
                    WHERE operation_id = {operationId}
                    """));
            Assert.Equal("23514", nullOutcomeEx.SqlState);

            var ledgerOnlyEx = await Assert.ThrowsAsync<Npgsql.PostgresException>(() =>
                runtimeDb.Database.ExecuteSqlInterpolatedAsync($"""
                    UPDATE projects_config.model_provider_removals
                    SET state = 'Completed', completed_at = now(), receipt_outcome = 'NoSlot'
                    WHERE operation_id = {operationId}
                    """));
            Assert.Equal("23514", ledgerOnlyEx.SqlState);
            Assert.Equal("ck_model_provider_removal_completion", ledgerOnlyEx.ConstraintName);

            var stillPending = await runtimeDb.ModelProviderRemovals.AsNoTracking()
                .SingleAsync(item => item.OperationId == operationId);
            Assert.Equal(ModelProviderRemovalState.Pending, stillPending.State);

            var receipt = new ModelProviderRemovalReceipt(
                operationId, ModelProviderBindingScope.Project, project.ProjectId, providerId, 1,
                stillPending.IntentFingerprint, tenantId,
                ModelProviderRemovalReceiptOutcome.NoSlot, null, null);
            var completed = await runtimeRemovals.FinalizeAsync(receipt, CancellationToken.None);
            Assert.Equal("complete", completed.Status);

            var completedLedger = await runtimeDb.ModelProviderRemovals.AsNoTracking()
                .SingleAsync(item => item.OperationId == operationId);
            var disabledHead = await runtimeDb.ModelProviderDrafts.AsNoTracking()
                .SingleAsync(item => item.ProviderId == providerId);
            var terminalRevision = await runtimeDb.ModelProviderDraftRevisions.AsNoTracking()
                .SingleAsync(item => item.ProviderId == providerId && item.ProviderRevision == 2);
            Assert.Equal(ModelProviderRemovalState.Completed, completedLedger.State);
            Assert.Equal(ModelProviderRemovalReceiptOutcome.NoSlot, completedLedger.ReceiptOutcome);
            Assert.NotNull(completedLedger.CompletedAt);
            Assert.Equal(ModelProviderDraftState.Disabled, disabledHead.State);
            Assert.Equal(2, disabledHead.CurrentRevision);
            Assert.Equal(2, terminalRevision.ProviderRevision);
            Assert.Equal(operationId, terminalRevision.OperationId);
            Assert.Equal(stillPending.IntentFingerprint, terminalRevision.RequestFingerprint);
            Assert.Null(terminalRevision.CredentialVersion);
            Assert.Null(terminalRevision.RateCardPinJson);
        }
        finally
        {
            await runtimeDb.Database.ExecuteSqlRawAsync("RESET ROLE;");
        }
    }

    [Fact]
    public async Task DrainCredentialClaimSupportsNoPreflightPublicationAndRejectsMismatchedOrAmbiguousClaims()
    {
        await using var db = CreateDbContext();
        var authority = new ProjectsConfigPrivilegedAuthorityStore(
            CreateDbContextOptions(), TimeProvider.System);
        var suffix = Guid.NewGuid().ToString("N");
        var tenantId = "drain-nopreflight-" + suffix;
        var subject = "drain-nopreflight-admin-" + suffix;
        var caller = await SeedCallerAsync(
            db, authority, subject, tenantId,
            ["api.read", "projects.admin"],
            ProjectAuthorityResourceType.Platform,
            ProjectAuthorizationOwner.PlatformResourceId,
            ProjectAuthorityRole.PlatformAdmin);
        var providerId = "drain-nopreflight-provider-" + suffix;
        await new ModelProviderDraftService(db, TimeProvider.System).SaveAsync(
            caller, ModelProviderBindingScope.Platform, null, providerId,
            new SaveModelProviderDraftRequest(
                Guid.NewGuid(), 0, "No preflight provider", "openai",
                "https://api.openai.com/v1", "gpt-5"),
            CancellationToken.None);

        var removalOpId = Guid.NewGuid();
        var removalService = new ModelProviderRemovalService(db, TimeProvider.System, ClearLegacyCheck);
        await removalService.RemoveAsync(
            caller, ModelProviderBindingScope.Platform, null, providerId,
            new(removalOpId, 1), CancellationToken.None);
        var removal = await db.ModelProviderRemovals.AsNoTracking()
            .SingleAsync(item => item.OperationId == removalOpId);

        var slotId = Guid.NewGuid();
        var committedPublicationId = Guid.NewGuid();
        db.ModelProviderCredentialOperations.Add(new ModelProviderCredentialOperationRecord
        {
            OperationId = committedPublicationId,
            OperationKind = ModelProviderCredentialOperationKind.Publish,
            ProviderId = providerId,
            Scope = ModelProviderBindingScope.Platform,
            ProviderRevision = 2,
            ExpectedProviderRevision = 1,
            CredentialSlotId = slotId,
            CredentialSecretId = "published-secret",
            CredentialVersion = new string('a', 32),
            ConfigurationHash = new string('b', 64),
            ProviderState = nameof(ModelProviderDraftState.Draft),
            OriginalTenant = tenantId,
            OriginalMembershipId = caller.MembershipId,
            OriginalMembershipRevision = caller.MembershipRevision,
            CurrentMembershipId = caller.MembershipId,
            CurrentMembershipRevision = caller.MembershipRevision,
            CurrentAssignmentId = caller.Grants[0].AssignmentId,
            CurrentAssignmentRevision = caller.Grants[0].Revision,
            Issuer = caller.Issuer,
            ActorId = caller.ActorId,
            RequestFingerprint = new string('c', 64),
            RecordedAt = DateTimeOffset.UtcNow,
        });
        await db.SaveChangesAsync();

        var published = await removalService.DrainCredentialClaimAsync(
            new DrainModelProviderRemovalCredentialClaimRequest(
                removalOpId, removal.IntentFingerprint, committedPublicationId,
                ModelProviderBindingScope.Platform, null, providerId,
                caller.Issuer, caller.ActorId, tenantId,
                slotId, 7, 1, null, null, tenantId),
            CancellationToken.None);
        Assert.Equal("published", published.Outcome);
        Assert.NotNull(published.Receipt);

        var publicationRevisionConflict = await Assert.ThrowsAsync<ModelProviderRemovalException>(() =>
            removalService.DrainCredentialClaimAsync(
                new DrainModelProviderRemovalCredentialClaimRequest(
                    removalOpId, removal.IntentFingerprint, committedPublicationId,
                    ModelProviderBindingScope.Platform, null, providerId,
                    caller.Issuer, caller.ActorId, tenantId,
                    slotId, 7, 2, null, null, tenantId),
                CancellationToken.None));
        Assert.Equal(409, publicationRevisionConflict.StatusCode);

        var noPreflightOpId = Guid.NewGuid();
        var drained = await removalService.DrainCredentialClaimAsync(
            new DrainModelProviderRemovalCredentialClaimRequest(
                removalOpId, removal.IntentFingerprint, noPreflightOpId,
                ModelProviderBindingScope.Platform, null, providerId,
                caller.Issuer, caller.ActorId, tenantId,
                slotId, 0, 1, null, null, tenantId),
            CancellationToken.None);
        Assert.Equal("cancelled", drained.Outcome);

        var wrongRev = await Assert.ThrowsAsync<ModelProviderRemovalException>(() =>
            removalService.DrainCredentialClaimAsync(
                new DrainModelProviderRemovalCredentialClaimRequest(
                    removalOpId, removal.IntentFingerprint, Guid.NewGuid(),
                    ModelProviderBindingScope.Platform, null, providerId,
                    caller.Issuer, caller.ActorId, tenantId,
                    slotId, 0, 2, null, null, tenantId),
                CancellationToken.None));
        Assert.Equal(409, wrongRev.StatusCode);

        var ambiguous = await Assert.ThrowsAsync<ModelProviderRemovalException>(() =>
            removalService.DrainCredentialClaimAsync(
                new DrainModelProviderRemovalCredentialClaimRequest(
                    removalOpId, removal.IntentFingerprint, Guid.NewGuid(),
                    ModelProviderBindingScope.Platform, null, providerId,
                    caller.Issuer, caller.ActorId, tenantId,
                    slotId, 0, null, null, null, tenantId),
                CancellationToken.None));
        Assert.Equal("model_provider_credential_claim_unresolved", ambiguous.Code);
    }

    [Fact]
    public async Task FeatureOffReplayPreserves409FingerprintMismatchAnd404ArchivedProject()
    {
        await using var db = CreateDbContext();
        var authority = new ProjectsConfigPrivilegedAuthorityStore(
            CreateDbContextOptions(), TimeProvider.System);
        var suffix = Guid.NewGuid().ToString("N");
        var tenantId = "removal-off-" + suffix;
        var subject = "removal-off-owner-" + suffix;
        var tenantAdmin = await SeedCallerAsync(
            db, authority, subject, tenantId,
            ["api.read", "projects.admin"],
            ProjectAuthorityResourceType.Tenant,
            tenantId,
            ProjectAuthorityRole.TenantAdmin);
        var projectsService = new ProjectsConfigService(db, CreateProviderCatalog(), TimeProvider.System);
        var project = await projectsService.CreateProjectAsync(
            tenantAdmin, "Feature off replay", CancellationToken.None);
        var boundOwner = await ResolveCallerAsync(
            db, subject, tenantId, ["api.read", "projects.admin"],
            boundProjectId: project.ProjectId);
        var providerId = "removal-off-provider-" + suffix;
        await new ModelProviderDraftService(db, TimeProvider.System).SaveAsync(
            boundOwner, ModelProviderBindingScope.Project, project.ProjectId, providerId,
            new SaveModelProviderDraftRequest(
                Guid.NewGuid(), 0, "Feature off provider", "openai",
                "https://api.openai.com/v1", "gpt-5"),
            CancellationToken.None);

        var existingOp = Guid.NewGuid();
        var removalService = new ModelProviderRemovalService(db, TimeProvider.System, ClearLegacyCheck);
        await removalService.RemoveAsync(
            boundOwner, ModelProviderBindingScope.Project, project.ProjectId, providerId,
            new(existingOp, 1), CancellationToken.None);

        using var host = await new HostBuilder()
            .ConfigureWebHost(web =>
            {
                web.UseTestServer();
                web.ConfigureAppConfiguration(config =>
                    config.AddInMemoryCollection(new Dictionary<string, string?>()));
                web.ConfigureServices(services =>
                {
                    services.AddRouting();
                    services.AddAuthentication(ProjectSummaryTestAuthenticationHandler.SchemeName)
                        .AddScheme<AuthenticationSchemeOptions, ProjectSummaryTestAuthenticationHandler>(
                            ProjectSummaryTestAuthenticationHandler.SchemeName, _ => { });
                    services.AddAuthorization(options =>
                    {
                        options.AddPolicy(
                            ProjectAuthorizationOwner.BrokerRunBindingAuthorizationPolicy,
                            policy => policy.RequireAuthenticatedUser());
                        options.AddPolicy(
                            ProjectAuthorizationOwner.BrokerCredentialPublicationAuthorizationPolicy,
                            policy => policy.RequireAuthenticatedUser());
                    });
                    services.AddDbContextFactory<ProjectsConfigDbContext>(options => options.UseNpgsql(
                        fixture.DataSource,
                        npgsql => npgsql.MigrationsHistoryTable(
                            "__ef_migrations_history", ProjectsConfigDbContext.Schema)));
                    services.AddSingleton(TimeProvider.System);
                    services.AddSingleton(new ProjectsConfigIdentityOptions(TestIssuer));
                    services.AddScoped<ProjectAuthorizationOwner>();
                    services.AddScoped<ModelProviderRemovalService>();
                });
                web.Configure(app =>
                {
                    app.UseRouting();
                    app.UseAuthentication();
                    app.UseAuthorization();
                    app.UseEndpoints(endpoints => endpoints.MapModelProviderRemovalEndpoints(privateEnabled: true));
                });
            })
            .StartAsync();

        using var client = host.GetTestClient();
        HttpRequestMessage DeleteProjectRequest(Guid operationId, long expectedRevision)
        {
            var message = new HttpRequestMessage(
                HttpMethod.Delete, $"/api/projects/{project.ProjectId}/byok-providers/{providerId}")
            {
                Content = new StringContent(
                    JsonSerializer.Serialize(new { operationId, expectedRevision }),
                    Encoding.UTF8, "application/json"),
            };
            message.Headers.Add("X-Test-Subject", subject);
            message.Headers.Add("X-Test-Scope", "api.read projects.admin");
            message.Headers.Add(ProjectAuthorizationOwner.TenantSelectorHeader, tenantId);
            message.Headers.Add("X-Test-Bound-Project", project.ProjectId);
            return message;
        }

        using (var mismatchReq = DeleteProjectRequest(existingOp, 2))
        using (var mismatchResp = await client.SendAsync(mismatchReq))
        {
            Assert.Equal(HttpStatusCode.Conflict, mismatchResp.StatusCode);
        }

        await projectsService.UpdateProjectAsync(
            tenantAdmin, project.ProjectId, project.Revision, project.Name,
            ProjectLifecycleState.Archived, CancellationToken.None);

        using (var archivedReq = DeleteProjectRequest(existingOp, 1))
        using (var archivedResp = await client.SendAsync(archivedReq))
        {
            Assert.Equal(HttpStatusCode.NotFound, archivedResp.StatusCode);
        }
    }

    [Fact]
    public async Task RemovalAndReplayReturnConflictOnAuthorityLockNotAvailable()
    {
        await using var db = CreateDbContext();
        var authority = new ProjectsConfigPrivilegedAuthorityStore(
            CreateDbContextOptions(), TimeProvider.System);
        var suffix = Guid.NewGuid().ToString("N");
        var tenantId = "removal-lock-" + suffix;
        var subject = "removal-lock-admin-" + suffix;
        var caller = await SeedCallerAsync(
            db, authority, subject, tenantId,
            ["api.read", "projects.admin"],
            ProjectAuthorityResourceType.Platform,
            ProjectAuthorizationOwner.PlatformResourceId,
            ProjectAuthorityRole.PlatformAdmin);
        var providerId = "removal-lock-provider-" + suffix;
        await new ModelProviderDraftService(db, TimeProvider.System).SaveAsync(
            caller, ModelProviderBindingScope.Platform, null, providerId,
            new SaveModelProviderDraftRequest(
                Guid.NewGuid(), 0, "Lock provider", "openai",
                "https://api.openai.com/v1", "gpt-5"),
            CancellationToken.None);

        var removalService = new ModelProviderRemovalService(db, TimeProvider.System, ClearLegacyCheck);
        var replayOp = Guid.NewGuid();
        var replayRequest = new RemoveModelProviderRequest(replayOp, 1);
        await removalService.RemoveAsync(
            caller, ModelProviderBindingScope.Platform, null, providerId,
            replayRequest, CancellationToken.None);

        await using var lockConn = await fixture.DataSource.OpenConnectionAsync();
        await using var lockTx = await lockConn.BeginTransactionAsync();
        await using (var lockCmd = new Npgsql.NpgsqlCommand(
            "SELECT membership_id FROM projects_config.tenant_memberships WHERE membership_id = @id FOR UPDATE",
            lockConn, lockTx))
        {
            lockCmd.Parameters.AddWithValue("id", caller.MembershipId);
            Assert.NotNull(await lockCmd.ExecuteScalarAsync());
        }

        var removeConflict = await Assert.ThrowsAsync<ModelProviderRemovalException>(() =>
            removalService.RemoveAsync(
                caller, ModelProviderBindingScope.Platform, null, providerId,
                new(Guid.NewGuid(), 1), CancellationToken.None));
        Assert.Equal(409, removeConflict.StatusCode);
        Assert.Equal("model_provider_draft_conflict", removeConflict.Code);

        var replayConflict = await Assert.ThrowsAsync<ModelProviderRemovalException>(() =>
            removalService.ReplayAsync(
                caller, ModelProviderBindingScope.Platform, null, providerId,
                replayRequest, CancellationToken.None));
        Assert.Equal(409, replayConflict.StatusCode);
        Assert.Equal("model_provider_draft_conflict", replayConflict.Code);

        await lockTx.RollbackAsync();

        await db.TenantMemberships
            .Where(item => item.MembershipId == caller.MembershipId)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(item => item.State, ProjectAuthorityRecordState.Revoked)
                .SetProperty(item => item.Revision, item => item.Revision + 1));

        var forbidden = await Assert.ThrowsAsync<ProjectConfigException>(() =>
            removalService.ReplayAsync(
                caller, ModelProviderBindingScope.Platform, null, providerId,
                replayRequest, CancellationToken.None));
        Assert.Equal(403, forbidden.StatusCode);
    }

    [Fact]
    public async Task PrivateBrokerRemovalRoutesEnforceExactConfiguredHost()
    {
        await using var db = CreateDbContext();
        var authority = new ProjectsConfigPrivilegedAuthorityStore(
            CreateDbContextOptions(), TimeProvider.System);
        var suffix = Guid.NewGuid().ToString("N");
        var tenantId = "host-check-" + suffix;
        var caller = await SeedCallerAsync(
            db, authority, "host-check-admin-" + suffix, tenantId,
            ["api.read", "projects.admin"],
            ProjectAuthorityResourceType.Platform,
            ProjectAuthorizationOwner.PlatformResourceId,
            ProjectAuthorityRole.PlatformAdmin);
        var providerId = "host-check-provider-" + suffix;
        await new ModelProviderDraftService(db, TimeProvider.System).SaveAsync(
            caller, ModelProviderBindingScope.Platform, null, providerId,
            new SaveModelProviderDraftRequest(
                Guid.NewGuid(), 0, "Host check provider", "openai",
                "https://api.openai.com/v1", "gpt-5"),
            CancellationToken.None);
        var operationId = Guid.NewGuid();
        await new ModelProviderRemovalService(db, TimeProvider.System, ClearLegacyCheck).RemoveAsync(
            caller, ModelProviderBindingScope.Platform, null, providerId,
            new(operationId, 1), CancellationToken.None);
        var removal = await db.ModelProviderRemovals.AsNoTracking()
            .SingleAsync(item => item.OperationId == operationId);

        using var host = await new HostBuilder()
            .ConfigureWebHost(web =>
            {
                web.UseTestServer();
                web.ConfigureAppConfiguration(config =>
                    config.AddInMemoryCollection(new Dictionary<string, string?>
                    {
                        [ModelProviderRemovalEndpoints.PrivateHostConfigKey] = "projects-private.test",
                    }));
                web.ConfigureServices(services =>
                {
                    services.AddRouting();
                    services.AddAuthentication(ProjectSummaryTestAuthenticationHandler.SchemeName)
                        .AddScheme<AuthenticationSchemeOptions, ProjectSummaryTestAuthenticationHandler>(
                            ProjectSummaryTestAuthenticationHandler.SchemeName, _ => { });
                    services.AddAuthorization(options =>
                    {
                        options.AddPolicy(
                            ProjectAuthorizationOwner.BrokerRunBindingAuthorizationPolicy,
                            policy => policy.RequireAuthenticatedUser());
                        options.AddPolicy(
                            ProjectAuthorizationOwner.BrokerCredentialPublicationAuthorizationPolicy,
                            policy => policy.RequireAuthenticatedUser());
                    });
                    services.AddDbContextFactory<ProjectsConfigDbContext>(options => options.UseNpgsql(
                        fixture.DataSource,
                        npgsql => npgsql.MigrationsHistoryTable(
                            "__ef_migrations_history", ProjectsConfigDbContext.Schema)));
                    services.AddSingleton(TimeProvider.System);
                    services.AddSingleton(new ProjectsConfigIdentityOptions(TestIssuer));
                    services.AddScoped<ProjectAuthorizationOwner>();
                    services.AddScoped<ModelProviderRemovalService>();
                });
                web.Configure(app =>
                {
                    app.Use(async (context, next) =>
                    {
                        context.Request.Scheme = "https";
                        context.Features.Set<ITlsHandshakeFeature>(new TestTlsHandshakeFeature());
                        await next(context);
                    });
                    app.UseRouting();
                    app.UseAuthentication();
                    app.Use(async (context, next) =>
                    {
                        context.User = new ClaimsPrincipal(new ClaimsIdentity(
                        [
                            new("sub", ProjectAuthorizationOwner.BrokerCredentialPublicationServiceSubject),
                            new("purpose", ModelProviderRemovalEndpoints.Purpose),
                            new("operation_id", operationId.ToString("D")),
                        ], "TestBroker"));
                        await next(context);
                    });
                    app.UseAuthorization();
                    app.UseEndpoints(endpoints => endpoints.MapModelProviderRemovalEndpoints(privateEnabled: true));
                });
            })
            .StartAsync();

        using var client = host.GetTestClient();
        var jsonOptions = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
        };
        var drainBody = JsonSerializer.Serialize(
            new DrainModelProviderRemovalCredentialClaimRequest(
                operationId, removal.IntentFingerprint, Guid.NewGuid(),
                ModelProviderBindingScope.Platform, null, providerId,
                caller.Issuer, caller.ActorId, tenantId,
                Guid.NewGuid(), 0, 1, null, null, tenantId),
            jsonOptions);
        var receiptBody = JsonSerializer.Serialize(
            new ModelProviderRemovalReceipt(
                operationId, ModelProviderBindingScope.Platform, null, providerId, 1,
                removal.IntentFingerprint, tenantId,
                ModelProviderRemovalReceiptOutcome.NoSlot, null, null),
            jsonOptions);

        foreach (var (route, body) in new[]
        {
            ("/pending", """{"pageSize":10}"""),
            ("/drain-credential-claim", drainBody),
            ("/receipts", receiptBody),
        })
        {
            using var wrongHostReq = new HttpRequestMessage(
                HttpMethod.Post, ModelProviderRemovalEndpoints.BaseRoute + route)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            };
            wrongHostReq.Headers.Host = "wrong-host.test";
            using var wrongHostResp = await client.SendAsync(wrongHostReq);
            Assert.Equal(HttpStatusCode.BadRequest, wrongHostResp.StatusCode);
            Assert.Contains("model_provider_removal_invalid_request",
                await wrongHostResp.Content.ReadAsStringAsync(), StringComparison.Ordinal);

            using var exactHostReq = new HttpRequestMessage(
                HttpMethod.Post, ModelProviderRemovalEndpoints.BaseRoute + route)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            };
            exactHostReq.Headers.Host = "projects-private.test";
            using var exactHostResp = await client.SendAsync(exactHostReq);
            Assert.Equal(HttpStatusCode.OK, exactHostResp.StatusCode);
        }
    }

    [Fact]
    public async Task DrainCredentialClaimAcceptsAuthorityOnlyDisablePreflightWithNullModeAndRejectsWrongOrStalePreflight()
    {
        await using var db = CreateDbContext();
        var authority = new ProjectsConfigPrivilegedAuthorityStore(
            CreateDbContextOptions(), TimeProvider.System);
        var suffix = Guid.NewGuid().ToString("N");
        var tenantId = "disable-preflight-" + suffix;
        var caller = await SeedCallerAsync(
            db, authority, "disable-preflight-admin-" + suffix, tenantId,
            ["api.read", "projects.admin"],
            ProjectAuthorityResourceType.Platform,
            ProjectAuthorizationOwner.PlatformResourceId,
            ProjectAuthorityRole.PlatformAdmin);

        var providerId = "disable-preflight-provider-" + suffix;
        var otherProviderId = "disable-preflight-other-" + suffix;
        var draftService = new ModelProviderDraftService(db, TimeProvider.System);
        await draftService.SaveAsync(
            caller, ModelProviderBindingScope.Platform, null, providerId,
            new SaveModelProviderDraftRequest(
                Guid.NewGuid(), 0, "Disable preflight provider", "openai",
                "https://api.openai.com/v1", "gpt-5"),
            CancellationToken.None);
        await draftService.SaveAsync(
            caller, ModelProviderBindingScope.Platform, null, otherProviderId,
            new SaveModelProviderDraftRequest(
                Guid.NewGuid(), 0, "Other provider", "openai",
                "https://api.openai.com/v1", "gpt-5"),
            CancellationToken.None);

        var preflightService = new ModelProviderCredentialPublicationV2Service(db, TimeProvider.System);
        var disableOpId = Guid.NewGuid();
        var disablePreflight = await preflightService.PreflightAsync(
            new ModelProviderCredentialPublicationPreflightRequest(
                disableOpId, ModelProviderBindingScope.Platform, null, providerId,
                caller.Issuer, caller.ActorId, tenantId, null, null, "authority-only"),
            CancellationToken.None);
        var wrongProviderPreflight = await preflightService.PreflightAsync(
            new ModelProviderCredentialPublicationPreflightRequest(
                disableOpId, ModelProviderBindingScope.Platform, null, otherProviderId,
                caller.Issuer, caller.ActorId, tenantId, null, null, "authority-only"),
            CancellationToken.None);
        var staleOpPreflight = await preflightService.PreflightAsync(
            new ModelProviderCredentialPublicationPreflightRequest(
                Guid.NewGuid(), ModelProviderBindingScope.Platform, null, providerId,
                caller.Issuer, caller.ActorId, tenantId, null, null, "authority-only"),
            CancellationToken.None);

        var removalOpId = Guid.NewGuid();
        var removalService = new ModelProviderRemovalService(db, TimeProvider.System, ClearLegacyCheck);
        await removalService.RemoveAsync(
            caller, ModelProviderBindingScope.Platform, null, providerId,
            new(removalOpId, 1), CancellationToken.None);
        var removal = await db.ModelProviderRemovals.AsNoTracking()
            .SingleAsync(item => item.OperationId == removalOpId);

        foreach (var badPreflightId in new[] { wrongProviderPreflight.PreflightId, staleOpPreflight.PreflightId, Guid.NewGuid() })
        {
            var rejected = await Assert.ThrowsAsync<ModelProviderRemovalException>(() =>
                removalService.DrainCredentialClaimAsync(
                    new DrainModelProviderRemovalCredentialClaimRequest(
                        removalOpId, removal.IntentFingerprint, disableOpId,
                        ModelProviderBindingScope.Platform, null, providerId,
                        caller.Issuer, caller.ActorId, tenantId,
                        Guid.NewGuid(), 1, 1, badPreflightId, null, tenantId),
                    CancellationToken.None));
            Assert.Equal(409, rejected.StatusCode);
            Assert.Equal("model_provider_credential_claim_unresolved", rejected.Code);
        }

        var drained = await removalService.DrainCredentialClaimAsync(
            new DrainModelProviderRemovalCredentialClaimRequest(
                removalOpId, removal.IntentFingerprint, disableOpId,
                ModelProviderBindingScope.Platform, null, providerId,
                caller.Issuer, caller.ActorId, tenantId,
                Guid.NewGuid(), 1, 1, disablePreflight.PreflightId, null, tenantId),
            CancellationToken.None);
        Assert.Equal("cancelled", drained.Outcome);
        Assert.Equal(tenantId, drained.ResolvedTenant);
    }

    [Fact]
    public async Task RemoveAsyncRejectsUnresolvedLegacyDisableClaimBeforeFencingAndFailsClosedWhenBrokerUnavailable()
    {
        await using var db = CreateDbContext();
        var authority = new ProjectsConfigPrivilegedAuthorityStore(
            CreateDbContextOptions(), TimeProvider.System);
        var suffix = Guid.NewGuid().ToString("N");
        var tenantId = "legacy-precheck-" + suffix;
        var caller = await SeedCallerAsync(
            db, authority, "legacy-precheck-admin-" + suffix, tenantId,
            ["api.read", "projects.admin"],
            ProjectAuthorityResourceType.Platform,
            ProjectAuthorizationOwner.PlatformResourceId,
            ProjectAuthorityRole.PlatformAdmin);
        var otherCaller = await SeedCallerAsync(
            db, authority, "legacy-precheck-other-" + suffix, "other-tenant-" + suffix,
            ["api.read", "projects.admin"],
            ProjectAuthorityResourceType.Tenant,
            "other-tenant-" + suffix,
            ProjectAuthorityRole.TenantAdmin);

        var providerId = "legacy-precheck-provider-" + suffix;
        await new ModelProviderDraftService(db, TimeProvider.System).SaveAsync(
            caller, ModelProviderBindingScope.Platform, null, providerId,
            new SaveModelProviderDraftRequest(
                Guid.NewGuid(), 0, "Legacy precheck provider", "openai",
                "https://api.openai.com/v1", "gpt-5"),
            CancellationToken.None);

        var brokerCalls = 0;
        var countingUnresolved = new DelegateLegacyCheckClient((_, _, _, _) =>
        {
            brokerCalls++;
            return Task.FromResult(true);
        });
        var removalServiceWithLegacy = new ModelProviderRemovalService(db, TimeProvider.System, countingUnresolved);

        // Unauthorized caller is rejected before Broker is called.
        await Assert.ThrowsAsync<ProjectConfigException>(() =>
            removalServiceWithLegacy.RemoveAsync(
                otherCaller, ModelProviderBindingScope.Platform, null, providerId,
                new(Guid.NewGuid(), 1), CancellationToken.None));
        Assert.Equal(0, brokerCalls);

        // Missing provider or wrong revision is rejected before Broker is called.
        var missing = await Assert.ThrowsAsync<ModelProviderRemovalException>(() =>
            removalServiceWithLegacy.RemoveAsync(
                caller, ModelProviderBindingScope.Platform, null, "missing-" + suffix,
                new(Guid.NewGuid(), 1), CancellationToken.None));
        Assert.Equal(404, missing.StatusCode);
        Assert.Equal(0, brokerCalls);

        var wrongRevision = await Assert.ThrowsAsync<ModelProviderRemovalException>(() =>
            removalServiceWithLegacy.RemoveAsync(
                caller, ModelProviderBindingScope.Platform, null, providerId,
                new(Guid.NewGuid(), 99), CancellationToken.None));
        Assert.Equal(409, wrongRevision.StatusCode);
        Assert.Equal(0, brokerCalls);

        // Unresolved legacy DisablePending claim rejects with 409 and leaves provider unfenced and unqueued.
        var rejected = await Assert.ThrowsAsync<ModelProviderRemovalException>(() =>
            removalServiceWithLegacy.RemoveAsync(
                caller, ModelProviderBindingScope.Platform, null, providerId,
                new(Guid.NewGuid(), 1), CancellationToken.None));
        Assert.Equal(409, rejected.StatusCode);
        Assert.Equal("model_provider_draft_conflict", rejected.Code);
        Assert.Equal(1, brokerCalls);

        var headAfterReject = await db.ModelProviderDrafts.AsNoTracking()
            .SingleAsync(item => item.ProviderId == providerId);
        Assert.Equal(0, headAfterReject.RemovalFence);
        Assert.Equal(ModelProviderDraftState.Draft, headAfterReject.State);
        Assert.Equal(1, headAfterReject.CurrentRevision);
        Assert.False(await db.ModelProviderRemovals.AsNoTracking()
            .AnyAsync(item => item.ProviderId == providerId));

        // Unavailable Broker fails closed with 503 and leaves provider unfenced and unqueued.
        var unavailableService = new ModelProviderRemovalService(db, TimeProvider.System);
        var unavailable = await Assert.ThrowsAsync<ModelProviderRemovalException>(() =>
            unavailableService.RemoveAsync(
                caller, ModelProviderBindingScope.Platform, null, providerId,
                new(Guid.NewGuid(), 1), CancellationToken.None));
        Assert.Equal(503, unavailable.StatusCode);
        Assert.Equal("provider_removal_unavailable", unavailable.Code);
        Assert.False(await db.ModelProviderRemovals.AsNoTracking()
            .AnyAsync(item => item.ProviderId == providerId));

        // Once clear, removal is accepted and an exact retry succeeds even if Broker is later unavailable.
        var acceptedOpId = Guid.NewGuid();
        var clearService = new ModelProviderRemovalService(db, TimeProvider.System, ClearLegacyCheck);
        var accepted = await clearService.RemoveAsync(
            caller, ModelProviderBindingScope.Platform, null, providerId,
            new(acceptedOpId, 1), CancellationToken.None);
        Assert.Equal("pending", accepted.Status);

        var replayDuringOutage = await unavailableService.RemoveAsync(
            caller, ModelProviderBindingScope.Platform, null, providerId,
            new(acceptedOpId, 1), CancellationToken.None);
        Assert.Equal("pending", replayDuringOutage.Status);
    }

    [Fact]
    public async Task LegacyCheckClientRejectsEmptyOrMalformedJsonAndRequiresExplicitBoolean()
    {
        await using var db = CreateDbContext();
        var authority = new ProjectsConfigPrivilegedAuthorityStore(
            CreateDbContextOptions(), TimeProvider.System);
        var suffix = Guid.NewGuid().ToString("N");
        var tenantId = "legacy-json-" + suffix;
        var caller = await SeedCallerAsync(
            db, authority, "legacy-json-admin-" + suffix, tenantId,
            ["api.read", "projects.admin"],
            ProjectAuthorityResourceType.Platform,
            ProjectAuthorizationOwner.PlatformResourceId,
            ProjectAuthorityRole.PlatformAdmin);
        var providerId = "legacy-json-provider-" + suffix;
        await new ModelProviderDraftService(db, TimeProvider.System).SaveAsync(
            caller, ModelProviderBindingScope.Platform, null, providerId,
            new SaveModelProviderDraftRequest(
                Guid.NewGuid(), 0, "Legacy json provider", "openai",
                "https://api.openai.com/v1", "gpt-5"),
            CancellationToken.None);

        var nextResponse = "{}";
        using var handler = new StubLegacyCheckHandler(() => nextResponse);
        using var http = new HttpClient(handler);
        var client = new BrokerProviderRemovalLegacyCheckClient(
            http, new Uri("https://identity-broker.test/internal/byok/provider-removals/legacy-disable-check"));
        var removalService = new ModelProviderRemovalService(db, TimeProvider.System, client);

        foreach (var badJson in new[] { "{}", """{"hasUnresolvedLegacyDisableClaim":"false"}""", """{"hasUnresolvedLegacyDisableClaim":null}""" })
        {
            nextResponse = badJson;
            var error = await Assert.ThrowsAsync<ModelProviderRemovalException>(() =>
                removalService.RemoveAsync(
                    caller, ModelProviderBindingScope.Platform, null, providerId,
                    new(Guid.NewGuid(), 1), CancellationToken.None));
            Assert.Equal(503, error.StatusCode);
            Assert.Equal("provider_removal_unavailable", error.Code);
            var head = await db.ModelProviderDrafts.AsNoTracking().SingleAsync(item => item.ProviderId == providerId);
            Assert.Equal(0, head.RemovalFence);
        }

        nextResponse = """{"hasUnresolvedLegacyDisableClaim":false}""";
        var accepted = await removalService.RemoveAsync(
            caller, ModelProviderBindingScope.Platform, null, providerId,
            new(Guid.NewGuid(), 1), CancellationToken.None);
        Assert.Equal("pending", accepted.Status);
    }

    [Fact]
    public void LegacyCheckClientRegistrationFailsStartupWhenAcceptanceEnabledWithoutTlsProfile()
    {
        var services = new ServiceCollection();
        var enabledConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                [ModelProviderRemovalEndpoints.AcceptanceEnabledConfigKey] = "true",
            })
            .Build();
        Assert.Throws<InvalidOperationException>(() =>
            BrokerProviderRemovalLegacyCheckClient.Register(services, enabledConfig));

        var disabledConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                [ModelProviderRemovalEndpoints.AcceptanceEnabledConfigKey] = "false",
            })
            .Build();
        BrokerProviderRemovalLegacyCheckClient.Register(services, disabledConfig);
    }

    private sealed class StubLegacyCheckHandler(Func<string> getJson) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(getJson(), Encoding.UTF8, "application/json"),
            };
            response.Headers.CacheControl = new System.Net.Http.Headers.CacheControlHeaderValue { NoStore = true };
            return Task.FromResult(response);
        }
    }

    private static readonly IModelProviderRemovalLegacyCheckClient ClearLegacyCheck =
        new DelegateLegacyCheckClient((_, _, _, _) => Task.FromResult(false));

    private sealed class DelegateLegacyCheckClient(
        Func<ModelProviderBindingScope, string?, string, CancellationToken, Task<bool>> check)
        : IModelProviderRemovalLegacyCheckClient
    {
        public Task<bool> HasUnresolvedLegacyDisableClaimAsync(
            ModelProviderBindingScope scope, string? projectId, string providerId, CancellationToken cancellationToken) =>
            check(scope, projectId, providerId, cancellationToken);
    }
}
