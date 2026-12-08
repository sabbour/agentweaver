extern alias EnvironmentService;

using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Agentweaver.Abstractions;
using Agentweaver.Policy.Acs;
using Microsoft.EntityFrameworkCore;
using Xunit;
using Env = EnvironmentService::Agentweaver.Environment;

namespace Agentweaver.Projects.Config.Tests;

public sealed partial class ProjectsConfigPostgresTests
{
    private static NativeAcsArtifact ProviderApprovalFiniteNetworkArtifact(
        string mode = "Allowlist",
        params string[] approvedHosts)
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

    private static async Task<ModelProviderHostRequestRecord> SeedDeliveredProviderHostRequestAsync(
        ProjectsConfigDbContext db,
        ProjectsConfigPrivilegedAuthorityStore authorityStore,
        string suffix,
        string baseUrl = "https://api.openai.com/v1")
    {
        var tenantId = "prep-hr-tenant-" + suffix;
        var tenantAdmin = await SeedCallerAsync(
            db, authorityStore, "prep-hr-tadmin-" + suffix, tenantId,
            ["api.read", "projects.admin"], ProjectAuthorityResourceType.Tenant,
            tenantId, ProjectAuthorityRole.TenantAdmin);
        var projects = new ProjectsConfigService(db, CreateProviderCatalog(), TimeProvider.System);
        var project = await projects.CreateProjectAsync(tenantAdmin, "Prep HR Project " + suffix, CancellationToken.None);
        var ownerSubject = "prep-hr-owner-" + suffix;
        await SeedCallerAsync(
            db, authorityStore, ownerSubject, tenantId,
            ["api.read", "projects.admin"], ProjectAuthorityResourceType.Project,
            project.ProjectId, ProjectAuthorityRole.Owner);
        var owner = await ResolveCallerAsync(
            db, ownerSubject, tenantId, ["api.read", "projects.admin"], boundProjectId: project.ProjectId);

        var draftService = new ModelProviderDraftService(db, TimeProvider.System);
        var opId = Guid.NewGuid();
        var providerId = "byok-" + opId.ToString("N");
        await draftService.SaveAsync(
            owner,
            ModelProviderBindingScope.Project,
            project.ProjectId,
            providerId,
            new SaveModelProviderDraftRequest(opId, 0, "OpenAI " + suffix, "openai", baseUrl, "gpt-5"),
            CancellationToken.None);

        await db.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE projects_config.model_provider_host_requests SET delivery_state = 'Delivered', environment_destination_id = {Guid.NewGuid()}, delivered_at = clock_timestamp(), updated_at = clock_timestamp() WHERE provider_id = {providerId} AND provider_revision = 1");

        return await db.ModelProviderHostRequests.AsNoTracking()
            .SingleAsync(item => item.ProviderId == providerId && item.ProviderRevision == 1);
    }

    [Fact]
    public async Task RequestBoundProviderApprovalPreparesPendingReplaysAndRejectsChangedInputs()
    {
        await using var db = CreateDbContext();
        var authorityStore = new ProjectsConfigPrivilegedAuthorityStore(CreateDbContextOptions(), TimeProvider.System);
        var suffix = Guid.NewGuid().ToString("N");
        var adminSubject = "prep-hr-admin-" + suffix;
        var adminTenantId = "prep-hr-admin-tenant-" + suffix;
        var admin = await SeedCallerAsync(
            db, authorityStore, adminSubject, adminTenantId,
            ["api.read", "projects.admin"], ProjectAuthorityResourceType.Platform,
            ProjectAuthorizationOwner.PlatformResourceId, ProjectAuthorityRole.PlatformAdmin);

        var store = CreateNativeAcsStore();
        var existingHead = await store.ReadAsync(
            NativeAcsPolicyScopeType.Platform, ProjectAuthorizationOwner.PlatformResourceId, CancellationToken.None);
        var baselineArtifact = ProviderApprovalFiniteNetworkArtifact("Allowlist", "existing.example.com");
        var baselineReceipt = await store.WriteAsync(
            admin,
            new NativeAcsPolicyWriteRequest(
                NativeAcsPolicyScopeType.Platform,
                ProjectAuthorizationOwner.PlatformResourceId,
                existingHead?.PolicyId ?? "canonical",
                existingHead?.Revision,
                baselineArtifact,
                "prep-hr-baseline-" + suffix,
                "Seed existing approved host",
                "prep-hr-baseline-corr-" + suffix),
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
        var idempotencyKey = "prep-hr-approve-" + suffix;
        var correlationId = "prep-hr-corr-" + suffix;
        var canonicalBefore = await CapturePlatformCanonicalStateAsync();

        // Production default (HeadWritesEnabled = false) denies unguarded new preparation.
        using (var disabledHost = await StartNativeAcsPolicyEndpointHostAsync(
            fixture.DataSource, opaPath: null, headWritesEnabled: false))
        using (var disabledClient = CreatePlatformPolicyWriter(disabledHost, adminSubject, adminTenantId))
        using (var disabledResponse = await disabledClient.PutAsJsonAsync("/api/policies/platform/", new NativeAcsPolicyWriteBody
        {
            ExpectedRevision = baselineReceipt.Revision,
            Artifact = proposedArtifact,
            IdempotencyKey = idempotencyKey,
            Reason = "Approve provider host",
            CorrelationId = correlationId,
            ProviderHostRequest = binding,
        }))
        {
            Assert.Equal(HttpStatusCode.ServiceUnavailable, disabledResponse.StatusCode);
        }

        Guid preparationId;
        Guid? decisionId;
        var writeRequest = new NativeAcsPolicyWriteRequest(
            NativeAcsPolicyScopeType.Platform,
            ProjectAuthorizationOwner.PlatformResourceId,
            baselineReceipt.PolicyId,
            baselineReceipt.Revision,
            proposedArtifact,
            idempotencyKey,
            "Approve provider host",
            correlationId,
            binding);

        var opaPath = Environment.GetEnvironmentVariable("ACS_OPA_PATH")
            ?? Environment.GetEnvironmentVariable("AGENTWEAVER_TEST_OPA_PATH");
        if (!string.IsNullOrWhiteSpace(opaPath) && File.Exists(opaPath))
        {
            using var host = await StartNativeAcsPolicyEndpointHostAsync(
                fixture.DataSource, opaPath, headWritesEnabled: true);
            using var client = CreatePlatformPolicyWriter(host, adminSubject, adminTenantId);
            using var createResponse = await client.PutAsJsonAsync("/api/policies/platform/", new NativeAcsPolicyWriteBody
            {
                ExpectedRevision = baselineReceipt.Revision,
                Artifact = proposedArtifact,
                IdempotencyKey = idempotencyKey,
                Reason = "Approve provider host",
                CorrelationId = correlationId,
                ProviderHostRequest = binding,
            });
            Assert.Equal(HttpStatusCode.OK, createResponse.StatusCode);
            using var createdJson = JsonDocument.Parse(await createResponse.Content.ReadAsStringAsync());
            preparationId = createdJson.RootElement.GetProperty("preparationId").GetGuid();
            decisionId = createdJson.RootElement.GetProperty("governanceDecisionId").GetGuid();
            Assert.Equal("pending", createdJson.RootElement.GetProperty("state").GetString());
            Assert.Equal(JsonValueKind.Null, createdJson.RootElement.GetProperty("checkpoint").ValueKind);
            Assert.False(createdJson.RootElement.GetProperty("replayed").GetBoolean());
        }
        else
        {
            var prepared = await store.PrepareAsync(admin, writeRequest, CancellationToken.None);
            preparationId = prepared.PreparationId;
            decisionId = prepared.GovernanceDecisionId;
            Assert.Equal("pending", prepared.State);
            Assert.Null(prepared.Checkpoint);
            Assert.False(prepared.Replayed);
        }

        Assert.Equal(canonicalBefore, await CapturePlatformCanonicalStateAsync());

        // Exact authorized replay succeeds even when HeadWritesEnabled is false,
        // and changed ProviderHostRequest under the same IdempotencyKey is rejected.
        using (var replayHost = await StartNativeAcsPolicyEndpointHostAsync(
            fixture.DataSource, opaPath: null, headWritesEnabled: false))
        using (var replayClient = CreatePlatformPolicyWriter(replayHost, adminSubject, adminTenantId))
        {
            using var conflictResponse = await replayClient.PutAsJsonAsync("/api/policies/platform/", new NativeAcsPolicyWriteBody
            {
                ExpectedRevision = baselineReceipt.Revision,
                Artifact = proposedArtifact,
                IdempotencyKey = idempotencyKey,
                Reason = "Approve provider host",
                CorrelationId = correlationId,
                ProviderHostRequest = binding with { RequestId = Guid.NewGuid() },
            });
            Assert.Equal(HttpStatusCode.Conflict, conflictResponse.StatusCode);

            using var replayResponse = await replayClient.PutAsJsonAsync("/api/policies/platform/", new NativeAcsPolicyWriteBody
            {
                ExpectedRevision = baselineReceipt.Revision,
                Artifact = proposedArtifact,
                IdempotencyKey = idempotencyKey,
                Reason = "Approve provider host",
                CorrelationId = correlationId,
                ProviderHostRequest = binding,
            });
            Assert.Equal(HttpStatusCode.OK, replayResponse.StatusCode);
            using var replayJson = JsonDocument.Parse(await replayResponse.Content.ReadAsStringAsync());
            Assert.Equal(preparationId, replayJson.RootElement.GetProperty("preparationId").GetGuid());
            Assert.Equal("pending", replayJson.RootElement.GetProperty("state").GetString());
            Assert.Equal(JsonValueKind.Null, replayJson.RootElement.GetProperty("checkpoint").ValueKind);
            Assert.True(replayJson.RootElement.GetProperty("replayed").GetBoolean());
        }

        await using var verify = CreateDbContext();
        var decision = await verify.GovernanceDecisions.AsNoTracking()
            .SingleAsync(item => item.DecisionId == decisionId);
        var canonicalText = System.Text.Encoding.UTF8.GetString(decision.CanonicalRecord);
        Assert.Contains(hostRequest.RequestId.ToString("N"), canonicalText, StringComparison.Ordinal);
        Assert.Contains("api.openai.com:443", canonicalText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RequestBoundProviderApprovalDeniesUnauthorizedStaleMismatchedAndUnpreservedPolicy()
    {
        await using var db = CreateDbContext();
        var authorityStore = new ProjectsConfigPrivilegedAuthorityStore(CreateDbContextOptions(), TimeProvider.System);
        var suffix = Guid.NewGuid().ToString("N");
        var adminSubject = "prep-hr-deny-admin-" + suffix;
        var adminTenantId = "prep-hr-deny-tenant-" + suffix;
        var admin = await SeedCallerAsync(
            db, authorityStore, adminSubject, adminTenantId,
            ["api.read", "projects.admin"], ProjectAuthorityResourceType.Platform,
            ProjectAuthorizationOwner.PlatformResourceId, ProjectAuthorityRole.PlatformAdmin);

        var store = CreateNativeAcsStore();
        var existingHead = await store.ReadAsync(
            NativeAcsPolicyScopeType.Platform, ProjectAuthorizationOwner.PlatformResourceId, CancellationToken.None);
        var baselineReceipt = await store.WriteAsync(
            admin,
            new NativeAcsPolicyWriteRequest(
                NativeAcsPolicyScopeType.Platform,
                ProjectAuthorizationOwner.PlatformResourceId,
                existingHead?.PolicyId ?? "canonical",
                existingHead?.Revision,
                ProviderApprovalFiniteNetworkArtifact("Allowlist", "existing.example.com"),
                "prep-hr-deny-base-" + suffix,
                "Seed baseline",
                "prep-hr-deny-base-corr-" + suffix),
            CancellationToken.None);

        var hostRequest = await SeedDeliveredProviderHostRequestAsync(db, authorityStore, suffix);
        var validBinding = new NativeAcsPolicyProviderHostRequestBinding
        {
            RequestId = hostRequest.RequestId,
            ProviderId = hostRequest.ProviderId,
            ProviderRevision = hostRequest.ProviderRevision,
            Host = hostRequest.Host,
            Port = hostRequest.Port,
        };
        var validArtifact = ProviderApprovalFiniteNetworkArtifact("Allowlist", "api.openai.com", "existing.example.com");

        // 1. Non-admin project owner cannot prepare Platform Policy.
        var owner = await ResolveCallerAsync(
            db, "prep-hr-owner-" + suffix, "prep-hr-tenant-" + suffix,
            ["api.read", "projects.admin"], boundProjectId: hostRequest.ProjectId);
        var ownerDenied = await Assert.ThrowsAsync<ProjectConfigException>(() => store.PrepareAsync(
            owner,
            new NativeAcsPolicyWriteRequest(
                NativeAcsPolicyScopeType.Platform,
                ProjectAuthorizationOwner.PlatformResourceId,
                baselineReceipt.PolicyId,
                baselineReceipt.Revision,
                validArtifact,
                "prep-hr-owner-deny-" + suffix,
                "Owner attempt",
                "prep-hr-owner-deny-corr-" + suffix,
                validBinding),
            CancellationToken.None));
        Assert.Equal("forbidden", ownerDenied.Code);

        // 2. Dropping an existing approved host is rejected.
        var droppedPolicy = await Assert.ThrowsAsync<ProjectConfigException>(() => store.PrepareAsync(
            admin,
            new NativeAcsPolicyWriteRequest(
                NativeAcsPolicyScopeType.Platform,
                ProjectAuthorizationOwner.PlatformResourceId,
                baselineReceipt.PolicyId,
                baselineReceipt.Revision,
                ProviderApprovalFiniteNetworkArtifact("Allowlist", "api.openai.com"),
                "prep-hr-drop-" + suffix,
                "Drop existing",
                "prep-hr-drop-corr-" + suffix,
                validBinding),
            CancellationToken.None));
        Assert.Equal("provider_host_request_policy_scope_invalid", droppedPolicy.Code);

        // 3. Adding an unrequested extra host is rejected.
        var extraPolicy = await Assert.ThrowsAsync<ProjectConfigException>(() => store.PrepareAsync(
            admin,
            new NativeAcsPolicyWriteRequest(
                NativeAcsPolicyScopeType.Platform,
                ProjectAuthorizationOwner.PlatformResourceId,
                baselineReceipt.PolicyId,
                baselineReceipt.Revision,
                ProviderApprovalFiniteNetworkArtifact("Allowlist", "api.openai.com", "existing.example.com", "extra.example.com"),
                "prep-hr-extra-" + suffix,
                "Extra host",
                "prep-hr-extra-corr-" + suffix,
                validBinding),
            CancellationToken.None));
        Assert.Equal("provider_host_request_policy_scope_invalid", extraPolicy.Code);

        // 4. Changing network mode is rejected.
        var modeChange = await Assert.ThrowsAsync<ProjectConfigException>(() => store.PrepareAsync(
            admin,
            new NativeAcsPolicyWriteRequest(
                NativeAcsPolicyScopeType.Platform,
                ProjectAuthorizationOwner.PlatformResourceId,
                baselineReceipt.PolicyId,
                baselineReceipt.Revision,
                ProviderApprovalFiniteNetworkArtifact("PublicHttps", "api.openai.com", "existing.example.com"),
                "prep-hr-mode-" + suffix,
                "Mode change",
                "prep-hr-mode-corr-" + suffix,
                validBinding),
            CancellationToken.None));
        Assert.Equal("provider_host_request_policy_scope_invalid", modeChange.Code);

        // 5. Mismatched host/port/providerRevision vs saved request is rejected.
        var mismatch = await Assert.ThrowsAsync<ProjectConfigException>(() => store.PrepareAsync(
            admin,
            new NativeAcsPolicyWriteRequest(
                NativeAcsPolicyScopeType.Platform,
                ProjectAuthorizationOwner.PlatformResourceId,
                baselineReceipt.PolicyId,
                baselineReceipt.Revision,
                validArtifact,
                "prep-hr-mismatch-" + suffix,
                "Mismatch",
                "prep-hr-mismatch-corr-" + suffix,
                validBinding with { Host = "other.example.com" }),
            CancellationToken.None));
        Assert.Equal("provider_host_request_mismatch", mismatch.Code);

        // 6. Unknown RequestId returns not found.
        var missing = await Assert.ThrowsAsync<ProjectConfigException>(() => store.PrepareAsync(
            admin,
            new NativeAcsPolicyWriteRequest(
                NativeAcsPolicyScopeType.Platform,
                ProjectAuthorizationOwner.PlatformResourceId,
                baselineReceipt.PolicyId,
                baselineReceipt.Revision,
                validArtifact,
                "prep-hr-missing-" + suffix,
                "Missing",
                "prep-hr-missing-corr-" + suffix,
                validBinding with { RequestId = Guid.NewGuid() }),
            CancellationToken.None));
        Assert.Equal("provider_host_request_not_found", missing.Code);

        // 7. Stale Policy head is rejected.
        var staleHead = await Assert.ThrowsAsync<ProjectConfigException>(() => store.PrepareAsync(
            admin,
            new NativeAcsPolicyWriteRequest(
                NativeAcsPolicyScopeType.Platform,
                ProjectAuthorizationOwner.PlatformResourceId,
                baselineReceipt.PolicyId,
                baselineReceipt.Revision - 1 > 0 ? baselineReceipt.Revision - 1 : null,
                validArtifact,
                "prep-hr-stale-head-" + suffix,
                "Stale head",
                "prep-hr-stale-head-corr-" + suffix,
                validBinding),
            CancellationToken.None));
        Assert.Equal("revision_conflict", staleHead.Code);

        // 8. Exact authorized replay returns the saved receipt even after provider revision and Policy head advance,
        // while a changed digest, a stale new operation, and revoked authority are rejected.
        var preparedRequest = new NativeAcsPolicyWriteRequest(
            NativeAcsPolicyScopeType.Platform,
            ProjectAuthorizationOwner.PlatformResourceId,
            baselineReceipt.PolicyId,
            baselineReceipt.Revision,
            validArtifact,
            "prep-hr-valid-" + suffix,
            "Valid prep",
            "prep-hr-valid-corr-" + suffix,
            validBinding);
        var prepared = await store.PrepareAsync(admin, preparedRequest, CancellationToken.None);
        Assert.Equal("pending", prepared.State);

        var ownerForUpdate = await ResolveCallerAsync(
            db, "prep-hr-owner-" + suffix, "prep-hr-tenant-" + suffix,
            ["api.read", "projects.admin"], boundProjectId: hostRequest.ProjectId);
        await new ModelProviderDraftService(db, TimeProvider.System).SaveAsync(
            ownerForUpdate,
            ModelProviderBindingScope.Project,
            hostRequest.ProjectId,
            hostRequest.ProviderId,
            new SaveModelProviderDraftRequest(
                Guid.NewGuid(),
                1,
                "OpenAI v2 " + suffix,
                "openai",
                "https://api.openai.com/v2",
                "gpt-5"),
            CancellationToken.None);

        var advancedHead = await store.WriteAsync(
            admin,
            new NativeAcsPolicyWriteRequest(
                NativeAcsPolicyScopeType.Platform,
                ProjectAuthorizationOwner.PlatformResourceId,
                baselineReceipt.PolicyId,
                baselineReceipt.Revision,
                ProviderApprovalFiniteNetworkArtifact("Allowlist", "existing.example.com", "other.example.com"),
                "prep-hr-advance-head-" + suffix,
                "Advance Policy head",
                "prep-hr-advance-head-corr-" + suffix),
            CancellationToken.None);

        var exactReplayLookup = await store.FindPreparationReplayAsync(admin, preparedRequest, CancellationToken.None);
        Assert.NotNull(exactReplayLookup);
        Assert.Equal(prepared.PreparationId, exactReplayLookup!.PreparationId);
        Assert.True(exactReplayLookup.Replayed);
        Assert.Equal("pending", exactReplayLookup.State);

        var exactReplayPrepare = await store.PrepareAsync(admin, preparedRequest, CancellationToken.None);
        Assert.Equal(prepared.PreparationId, exactReplayPrepare.PreparationId);
        Assert.True(exactReplayPrepare.Replayed);
        Assert.Equal("pending", exactReplayPrepare.State);

        var digestMismatch = await Assert.ThrowsAsync<ProjectConfigException>(() =>
            store.FindPreparationReplayAsync(
                admin,
                preparedRequest with { Reason = "Changed reason" },
                CancellationToken.None));
        Assert.Equal("idempotency_conflict", digestMismatch.Code);

        var staleHeadNewOp = await Assert.ThrowsAsync<ProjectConfigException>(() =>
            store.PrepareAsync(
                admin,
                preparedRequest with { IdempotencyKey = "prep-hr-stale-new-head-" + suffix },
                CancellationToken.None));
        Assert.Equal("revision_conflict", staleHeadNewOp.Code);

        var staleProviderNewOp = await Assert.ThrowsAsync<ProjectConfigException>(() =>
            store.PrepareAsync(
                admin,
                new NativeAcsPolicyWriteRequest(
                    NativeAcsPolicyScopeType.Platform,
                    ProjectAuthorizationOwner.PlatformResourceId,
                    advancedHead.PolicyId,
                    advancedHead.Revision,
                    ProviderApprovalFiniteNetworkArtifact("Allowlist", "api.openai.com", "existing.example.com", "other.example.com"),
                    "prep-hr-stale-new-provider-" + suffix,
                    "Stale provider on new op",
                    "prep-hr-stale-new-provider-corr-" + suffix,
                    validBinding),
                CancellationToken.None));
        Assert.Equal("provider_host_request_stale", staleProviderNewOp.Code);

        // 9. Revoked admin authority is denied for both replay lookup and preparation.
        var grant = admin.Grants.Single(item =>
            item.ResourceType == ProjectAuthorityResourceType.Platform &&
            item.Role == ProjectAuthorityRole.PlatformAdmin);
        await authorityStore.RevokeRoleAssignmentAsync(
            grant.AssignmentId, grant.Revision, "fixture", CancellationToken.None);
        var revokedReplay = await Assert.ThrowsAsync<ProjectConfigException>(() =>
            store.FindPreparationReplayAsync(admin, preparedRequest, CancellationToken.None));
        Assert.Equal("forbidden", revokedReplay.Code);
        var revoked = await Assert.ThrowsAsync<ProjectConfigException>(() =>
            store.PrepareAsync(admin, preparedRequest, CancellationToken.None));
        Assert.Equal("forbidden", revoked.Code);
    }

    [Fact]
    public async Task RequestBoundProviderApprovalRequiresExistingBaselineAndRejectsWithoutMutation()
    {
        var isolated = new ProjectsConfigPostgresFixture { SkipDefaultPlatformPolicySeed = true };
        await isolated.InitializeAsync();
        try
        {
            var test = new ProjectsConfigPostgresTests(isolated);
            await using var db = test.CreateDbContext();
            var authorityStore = new ProjectsConfigPrivilegedAuthorityStore(
                test.CreateDbContextOptions(), TimeProvider.System);
            var suffix = Guid.NewGuid().ToString("N");
            var admin = await SeedCallerAsync(
                db, authorityStore, "prep-hr-nohead-admin-" + suffix, "prep-hr-nohead-tenant-" + suffix,
                ["api.read", "projects.admin"], ProjectAuthorityResourceType.Platform,
                ProjectAuthorizationOwner.PlatformResourceId, ProjectAuthorityRole.PlatformAdmin);

            var store = test.CreateNativeAcsStore();
            Assert.Null(await store.ReadAsync(
                NativeAcsPolicyScopeType.Platform, ProjectAuthorizationOwner.PlatformResourceId, CancellationToken.None));

            var hostRequest = await SeedDeliveredProviderHostRequestAsync(db, authorityStore, suffix);
            var binding = new NativeAcsPolicyProviderHostRequestBinding
            {
                RequestId = hostRequest.RequestId,
                ProviderId = hostRequest.ProviderId,
                ProviderRevision = hostRequest.ProviderRevision,
                Host = hostRequest.Host,
                Port = hostRequest.Port,
            };
            var request = new NativeAcsPolicyWriteRequest(
                NativeAcsPolicyScopeType.Platform,
                ProjectAuthorizationOwner.PlatformResourceId,
                "canonical",
                ExpectedRevision: null,
                ProviderApprovalFiniteNetworkArtifact("PublicHttps", "api.openai.com"),
                "prep-hr-nohead-" + suffix,
                "Attempt PublicHttps without baseline",
                "prep-hr-nohead-corr-" + suffix,
                binding);

            var rejected = await Assert.ThrowsAsync<ProjectConfigException>(() =>
                store.PrepareAsync(admin, request, CancellationToken.None));
            Assert.Equal("provider_host_request_baseline_required", rejected.Code);

            Assert.Null(await store.ReadAsync(
                NativeAcsPolicyScopeType.Platform, ProjectAuthorizationOwner.PlatformResourceId, CancellationToken.None));
            Assert.Null(await store.FindPreparationReplayAsync(admin, request, CancellationToken.None));

            await using var verify = test.CreateDbContext();
            Assert.Equal(0, await verify.NativeAcsPolicyPreparations.AsNoTracking().CountAsync());
            Assert.Equal(0, await verify.GovernanceDecisions.AsNoTracking().CountAsync());
        }
        finally
        {
            await isolated.DisposeAsync();
        }
    }

    [Fact]
    public async Task ProviderApprovalStatusDistinguishesSameHostRequestsIsolatesProjectsAndRecoversExactReplays()
    {
        var isolated = new ProjectsConfigPostgresFixture { SkipDefaultPlatformPolicySeed = true };
        await isolated.InitializeAsync();
        try
        {
            await using var envDataSource = await MigrateEnvironmentAndApplyCanonicalGrantsAsync(
                isolated.DataSource, isolated.ConnectionString);
            var test = new ProjectsConfigPostgresTests(isolated);
            await using var db = test.CreateDbContext();
            var authorityStore = new ProjectsConfigPrivilegedAuthorityStore(
                test.CreateDbContextOptions(), TimeProvider.System);
            var suffix = Guid.NewGuid().ToString("N");
            var tenantId = "pub-approval-tenant-" + suffix;

            var tenantAdmin = await SeedCallerAsync(
                db, authorityStore, "pub-tadmin-" + suffix, tenantId,
                ["api.read", "projects.admin"], ProjectAuthorityResourceType.Tenant,
                tenantId, ProjectAuthorityRole.TenantAdmin);
            var platformAdmin = await SeedCallerAsync(
                db, authorityStore, "pub-padmin-" + suffix, tenantId,
                ["api.read", "projects.admin"], ProjectAuthorityResourceType.Platform,
                ProjectAuthorizationOwner.PlatformResourceId, ProjectAuthorityRole.PlatformAdmin);
            var project = await new ProjectsConfigService(db, CreateProviderCatalog(), TimeProvider.System)
                .CreateProjectAsync(tenantAdmin, "Pub Approval Project " + suffix, CancellationToken.None);
            await SeedCallerAsync(
                db, authorityStore, "pub-powner-" + suffix, tenantId,
                ["api.read", "projects.admin"], ProjectAuthorityResourceType.Project,
                project.ProjectId, ProjectAuthorityRole.Owner);
            var projectOwner = await ResolveCallerAsync(
                db, "pub-powner-" + suffix, tenantId, ["api.read", "projects.admin"],
                boundProjectId: project.ProjectId);

            var store = test.CreateNativeAcsStore();
            var baseline = await store.WriteAsync(
                platformAdmin,
                new NativeAcsPolicyWriteRequest(
                    NativeAcsPolicyScopeType.Platform,
                    ProjectAuthorizationOwner.PlatformResourceId,
                    "canonical",
                    null,
                    ProviderApprovalFiniteNetworkArtifact("Allowlist"),
                    "pub-base-" + suffix,
                    "Baseline",
                    "pub-base-corr-" + suffix),
                CancellationToken.None);
            Assert.Equal(1, baseline.Revision);

            // Seed two providers targeting the exact same host (api.openai.com:443), plus a third with delivery failure.
            var draftService = new ModelProviderDraftService(db, TimeProvider.System);
            var projectDraft = await draftService.SaveAsync(
                projectOwner,
                ModelProviderBindingScope.Project,
                project.ProjectId,
                "pub-proj-" + suffix,
                new SaveModelProviderDraftRequest(
                    Guid.NewGuid(), 0, "Project OpenAI", "openai", "https://api.openai.com/v1", "gpt-5"),
                CancellationToken.None);
            var platformDraft = await draftService.SaveAsync(
                platformAdmin,
                ModelProviderBindingScope.Platform,
                null,
                "pub-plat-" + suffix,
                new SaveModelProviderDraftRequest(
                    Guid.NewGuid(), 0, "Platform OpenAI", "openai", "https://api.openai.com/v1", "gpt-5"),
                CancellationToken.None);
            var failedDeliveryDraft = await draftService.SaveAsync(
                platformAdmin,
                ModelProviderBindingScope.Platform,
                null,
                "pub-fail-" + suffix,
                new SaveModelProviderDraftRequest(
                    Guid.NewGuid(), 0, "Failed Delivery OpenAI", "openai", "https://api.openai.com/v1", "gpt-5"),
                CancellationToken.None);

            var projectReqId = projectDraft.Egress!.RequestId!.Value;
            var platformReqId = platformDraft.Egress!.RequestId!.Value;
            var failedReqId = failedDeliveryDraft.Egress!.RequestId!.Value;

            await db.ModelProviderHostRequests
                .Where(r => r.RequestId == projectReqId || r.RequestId == platformReqId)
                .ExecuteUpdateAsync(s => s.SetProperty(r => r.DeliveryState, ModelProviderHostRequestDeliveryState.Delivered));
            await db.ModelProviderHostRequests
                .Where(r => r.RequestId == failedReqId)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(r => r.DeliveryState, ModelProviderHostRequestDeliveryState.Failed)
                    .SetProperty(r => r.FailureCode, "environment_rejected_400"));

            // Project owner cannot prepare Platform Policy approval.
            var projectBinding = new NativeAcsPolicyProviderHostRequestBinding
            {
                RequestId = projectReqId,
                ProviderId = projectDraft.Binding.ProviderId,
                ProviderRevision = projectDraft.Binding.ProviderRevision,
                Host = "api.openai.com",
                Port = 443,
            };
            var prepareArtifact = ProviderApprovalFiniteNetworkArtifact("Allowlist", "api.openai.com");
            var prepareReq = new NativeAcsPolicyWriteRequest(
                NativeAcsPolicyScopeType.Platform,
                ProjectAuthorizationOwner.PlatformResourceId,
                "canonical",
                ExpectedRevision: 1,
                prepareArtifact,
                "pub-prep-" + suffix,
                "Approve project OpenAI egress",
                "pub-prep-corr-" + suffix,
                projectBinding);
            await Assert.ThrowsAsync<ProjectConfigException>(() =>
                store.PrepareAsync(projectOwner, prepareReq, CancellationToken.None));

            // Stale expected revision leaves Policy unchanged.
            var stalePrep = await Assert.ThrowsAsync<ProjectConfigException>(() =>
                store.PrepareAsync(
                    platformAdmin,
                    prepareReq with { ExpectedRevision = 99, IdempotencyKey = "pub-prep-stale-" + suffix },
                    CancellationToken.None));
            Assert.Equal("revision_conflict", stalePrep.Code);

            // PlatformAdmin prepares projectReqId.
            var prepReceipt = await store.PrepareAsync(platformAdmin, prepareReq, CancellationToken.None);
            Assert.False(prepReceipt.Replayed);
            Assert.Equal("pending", prepReceipt.State);

            // Exact replay of preparation returns original receipt.
            var prepReplay = await store.PrepareAsync(platformAdmin, prepareReq, CancellationToken.None);
            Assert.True(prepReplay.Replayed);
            Assert.Equal(prepReceipt.PreparationId, prepReplay.PreparationId);

            // Changed input under same preparation idempotency key conflicts.
            var changedPrep = await Assert.ThrowsAsync<ProjectConfigException>(() =>
                store.PrepareAsync(
                    platformAdmin,
                    prepareReq with { Reason = "Changed reason" },
                    CancellationToken.None));
            Assert.Equal("idempotency_conflict", changedPrep.Code);

            // Provider reads: projectReqId is "pending" (Project read hides preparationId/policyRevision),
            // platformReqId (same host!) is null, failedReqId has deliveryStatus="failed" and approvalStatus=null.
            var projReadPending = await draftService.ReadAsync(
                projectOwner, ModelProviderBindingScope.Project, project.ProjectId,
                projectDraft.Binding.ProviderId, CancellationToken.None);
            Assert.Equal(projectReqId, projReadPending.Egress!.RequestId);
            Assert.Equal("pending", projReadPending.Egress.ApprovalStatus);
            Assert.Null(projReadPending.Egress.PreparationId);
            Assert.Null(projReadPending.Egress.PolicyRevision);
            Assert.False(projReadPending.Egress.CanApprove);

            var platReadBeforeCommit = await draftService.ReadAsync(
                platformAdmin, ModelProviderBindingScope.Platform, null,
                platformDraft.Binding.ProviderId, CancellationToken.None);
            Assert.Equal(platformReqId, platReadBeforeCommit.Egress!.RequestId);
            Assert.Null(platReadBeforeCommit.Egress.ApprovalStatus);

            var failedRead = await draftService.ReadAsync(
                platformAdmin, ModelProviderBindingScope.Platform, null,
                failedDeliveryDraft.Binding.ProviderId, CancellationToken.None);
            Assert.Equal("failed", failedRead.Egress!.DeliveryStatus);
            Assert.Null(failedRead.Egress.ApprovalStatus);

            // Commit via guarded Platform commit with preparationId and separate retry key.
            var proofStore = new Env.PlatformPolicyProofStore(envDataSource, TimeProvider.System);
            var targetId = "pub-target-" + suffix;
            var physicalTarget = "pub-cluster-" + suffix;
            var nsUid = "pub-ns-" + suffix;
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
                freezeId, prepReceipt.PreparationId, enrolled.RegistryRevision, baseline.PolicyId,
                2, prepareArtifact.ContentSha256, "uid-1", "10", 1, 0, "res-" + suffix,
                PlatformEgressPolicy.Create(1, PlatformEgressMode.Allowlist,
                    [new PlatformEgressDestination("api.openai.com", 443)], prepareArtifact.ContentSha256),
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
                freeze.SourceEpoch, 2, baseline.PolicyId, prepareArtifact.ContentSha256,
                claim.Reservation.Policy.IntentHash, Env.PlatformEgressAcsCompiler.CompilerVersion,
                Env.SystemOnlyPolicySetEvaluation.Version, Env.SystemOnlyPolicyCeiling.Version,
                V6Hash("profile"), V6Hash("guard"), V6Hash("snap"), V6Hash("spec"),
                "11", "uid-1", claim.Reservation.Generation, validSnapshotJson,
                DateTimeOffset.UtcNow), CancellationToken.None);

            var commitReq = prepareReq with
            {
                IdempotencyKey = "pub-commit-" + suffix,
                PreparationId = prepReceipt.PreparationId,
            };
            var commitReceipt = await store.WriteGuardedPlatformAsync(
                platformAdmin, commitReq, prepReceipt.PreparationId, enrolled.RegistryRevision, CancellationToken.None);
            Assert.False(commitReceipt.Replayed);
            Assert.Equal(2, commitReceipt.Revision);

            // Exact replay of commit returns original write receipt.
            var commitReplay = await store.WriteGuardedPlatformAsync(
                platformAdmin, commitReq, prepReceipt.PreparationId, enrolled.RegistryRevision, CancellationToken.None);
            Assert.True(commitReplay.Replayed);
            Assert.Equal(2, commitReplay.Revision);
            Assert.Equal(commitReceipt.AuditId, commitReplay.AuditId);

            // Provider reads after commit:
            // - projectReqId: approvalStatus="accepted", Project read still hides preparationId/policyRevision
            // - platformReqId (same host!): approvalStatus=null (NOT accepted, NOT enforced!)
            var projReadAccepted = await draftService.ReadAsync(
                projectOwner, ModelProviderBindingScope.Project, project.ProjectId,
                projectDraft.Binding.ProviderId, CancellationToken.None);
            Assert.Equal("accepted", projReadAccepted.Egress!.ApprovalStatus);
            Assert.Null(projReadAccepted.Egress.PreparationId);
            Assert.Null(projReadAccepted.Egress.PolicyRevision);

            var platReadAfterCommit = await draftService.ReadAsync(
                platformAdmin, ModelProviderBindingScope.Platform, null,
                platformDraft.Binding.ProviderId, CancellationToken.None);
            Assert.Null(platReadAfterCommit.Egress!.ApprovalStatus);

            // Proof read for Environment queue sees exact approvalStatus/preparationId/policyRevision for projectReqId
            // and null for platformReqId (same host!).
            var approvalMap = await NativeAcsPolicyStore.ReadProviderHostRequestApprovalStatusesAsync(
                db, [projectReqId, platformReqId, failedReqId], CancellationToken.None);
            Assert.Equal("accepted", approvalMap[projectReqId].ApprovalStatus);
            Assert.Equal(prepReceipt.PreparationId, approvalMap[projectReqId].PreparationId);
            Assert.Equal(2, approvalMap[projectReqId].PolicyRevision);
            Assert.False(approvalMap.ContainsKey(platformReqId));
            Assert.False(approvalMap.ContainsKey(failedReqId));

            // A later Pending preparation B for the same requestId cannot hide earlier Accepted A or supply its evidence.
            var laterPrepArtifact = ProviderApprovalFiniteNetworkArtifact("Allowlist", "api.openai.com");
            var laterPrepReq = new NativeAcsPolicyWriteRequest(
                NativeAcsPolicyScopeType.Platform,
                ProjectAuthorizationOwner.PlatformResourceId,
                "canonical",
                ExpectedRevision: 2,
                laterPrepArtifact,
                "pub-prep-later-" + suffix,
                "Later pending preparation for same request",
                "pub-prep-later-corr-" + suffix,
                projectBinding);
            var laterPrepReceipt = await store.PrepareAsync(platformAdmin, laterPrepReq, CancellationToken.None);
            Assert.Equal("pending", laterPrepReceipt.State);
            Assert.NotEqual(prepReceipt.PreparationId, laterPrepReceipt.PreparationId);

            var projReadWithLaterPrep = await draftService.ReadAsync(
                projectOwner, ModelProviderBindingScope.Project, project.ProjectId,
                projectDraft.Binding.ProviderId, CancellationToken.None);
            Assert.Equal("accepted", projReadWithLaterPrep.Egress!.ApprovalStatus);
            Assert.Null(projReadWithLaterPrep.Egress.PreparationId);
            Assert.Null(projReadWithLaterPrep.Egress.PolicyRevision);

            var approvalMapWithLaterPrep = await NativeAcsPolicyStore.ReadProviderHostRequestApprovalStatusesAsync(
                db, [projectReqId], CancellationToken.None);
            Assert.Equal("accepted", approvalMapWithLaterPrep[projectReqId].ApprovalStatus);
            Assert.Equal(prepReceipt.PreparationId, approvalMapWithLaterPrep[projectReqId].PreparationId);
            Assert.Equal(2, approvalMapWithLaterPrep[projectReqId].PolicyRevision);

            // Exact authorized readback by requestId and selected preparationId on /api/policies/platform/decisions
            // works independently of the summary, and denies non-admin callers.
            using (var decisionHost = await StartNativeAcsPolicyEndpointHostAsync(isolated.DataSource, opaPath: null))
            {
                using var adminClient = CreatePlatformPolicyWriter(decisionHost, "pub-padmin-" + suffix, tenantId);
                using var byRequestRes = await adminClient.GetAsync(
                    $"/api/policies/platform/decisions?resourceType=platform_policy&resourceId=canonical&requestId={projectReqId:D}");
                Assert.Equal(HttpStatusCode.OK, byRequestRes.StatusCode);
                using var byRequestJson = JsonDocument.Parse(await byRequestRes.Content.ReadAsStringAsync());
                var requestItems = byRequestJson.RootElement.GetProperty("items").EnumerateArray().ToArray();
                Assert.Equal(3, requestItems.Length);
                Assert.Contains(requestItems, i =>
                    i.GetProperty("decision").GetProperty("decisionType").GetString() == "platform.policy.commit.v1" &&
                    i.GetProperty("decision").GetProperty("ownerReceiptId").GetString() == prepReceipt.PreparationId.ToString("N") &&
                    i.GetProperty("decision").GetProperty("policyRevision").GetInt64() == 2);
                Assert.Contains(requestItems, i =>
                    i.GetProperty("decision").GetProperty("decisionType").GetString() == "platform.policy.preparation.v1" &&
                    i.GetProperty("decision").GetProperty("ownerReceiptId").GetString() == laterPrepReceipt.PreparationId.ToString("N"));

                using var byPrepARes = await adminClient.GetAsync(
                    $"/api/policies/platform/decisions?resourceType=platform_policy&resourceId=canonical&requestId={projectReqId:D}&preparationId={prepReceipt.PreparationId:D}");
                Assert.Equal(HttpStatusCode.OK, byPrepARes.StatusCode);
                using var byPrepAJson = JsonDocument.Parse(await byPrepARes.Content.ReadAsStringAsync());
                var prepAItems = byPrepAJson.RootElement.GetProperty("items").EnumerateArray().ToArray();
                Assert.Equal(2, prepAItems.Length);
                Assert.All(prepAItems, i =>
                    Assert.Equal(prepReceipt.PreparationId.ToString("N"), i.GetProperty("decision").GetProperty("ownerReceiptId").GetString()));
                Assert.Contains(prepAItems, i =>
                    i.GetProperty("decision").GetProperty("decisionType").GetString() == "platform.policy.commit.v1" &&
                    i.GetProperty("decision").GetProperty("policyRevision").GetInt64() == 2);

                using var byPrepBRes = await adminClient.GetAsync(
                    $"/api/policies/platform/decisions?resourceType=platform_policy&resourceId=canonical&requestId={projectReqId:D}&preparationId={laterPrepReceipt.PreparationId:D}");
                Assert.Equal(HttpStatusCode.OK, byPrepBRes.StatusCode);
                using var byPrepBJson = JsonDocument.Parse(await byPrepBRes.Content.ReadAsStringAsync());
                var prepBItems = byPrepBJson.RootElement.GetProperty("items").EnumerateArray().ToArray();
                var prepBItem = Assert.Single(prepBItems);
                Assert.Equal("platform.policy.preparation.v1", prepBItem.GetProperty("decision").GetProperty("decisionType").GetString());
                Assert.Equal("pending", prepBItem.GetProperty("decision").GetProperty("approvalState").GetString());
                Assert.Equal("pending", prepBItem.GetProperty("decision").GetProperty("outcome").GetString());

                using var ownerClient = CreatePlatformPolicyWriter(decisionHost, "pub-powner-" + suffix, tenantId);
                using var ownerDeniedRes = await ownerClient.GetAsync(
                    $"/api/policies/platform/decisions?resourceType=platform_policy&resourceId=canonical&requestId={projectReqId:D}");
                Assert.Equal(HttpStatusCode.Forbidden, ownerDeniedRes.StatusCode);
            }

            // Cross-project isolation: another project's owner cannot read this project's provider draft.
            var otherProject = await new ProjectsConfigService(db, CreateProviderCatalog(), TimeProvider.System)
                .CreateProjectAsync(tenantAdmin, "Other Project " + suffix, CancellationToken.None);
            await SeedCallerAsync(
                db, authorityStore, "pub-other-owner-" + suffix, tenantId,
                ["api.read", "projects.admin"], ProjectAuthorityResourceType.Project,
                otherProject.ProjectId, ProjectAuthorityRole.Owner);
            var otherOwner = await ResolveCallerAsync(
                db, "pub-other-owner-" + suffix, tenantId, ["api.read", "projects.admin"],
                boundProjectId: otherProject.ProjectId);
            var crossProjectDenied = await Assert.ThrowsAsync<ProjectConfigException>(() => draftService.ReadAsync(
                otherOwner, ModelProviderBindingScope.Project, project.ProjectId,
                projectDraft.Binding.ProviderId, CancellationToken.None));
            Assert.Equal("forbidden", crossProjectDenied.Code);

            // When approval owner tables cannot be read, approval status degrades to "unavailable"
            // and the platform list transaction (which subsequently reads platform settings) is NOT aborted.
            await db.Database.ExecuteSqlRawAsync(
                "DROP TABLE projects_config.project_governance_decisions CASCADE;");
            var unavailableRead = await draftService.ReadAsync(
                platformAdmin, ModelProviderBindingScope.Platform, null,
                platformDraft.Binding.ProviderId, CancellationToken.None);
            Assert.Equal("unavailable", unavailableRead.Egress!.ApprovalStatus);
            Assert.Null(unavailableRead.Egress.PreparationId);
            Assert.Null(unavailableRead.Egress.PolicyRevision);

            var listPage = await draftService.ListPageAsync(
                platformAdmin, ModelProviderBindingScope.Platform, null, 50, null, CancellationToken.None);
            Assert.Equal("untouched", listPage.SwitchMode);
            Assert.Equal(0, listPage.SettingsRevision);
            var listedPlatformProvider = Assert.Single(listPage.Providers, p => p.Binding.ProviderId == platformDraft.Binding.ProviderId);
            Assert.Equal("unavailable", listedPlatformProvider.Egress!.ApprovalStatus);
            Assert.Null(listedPlatformProvider.Egress.PreparationId);
            Assert.Null(listedPlatformProvider.Egress.PolicyRevision);
        }
        finally
        {
            await isolated.DisposeAsync();
        }
    }

    [Fact]
    public async Task ProjectPolicyPutRejectsPlatformOnlyFieldsIncludingExplicitNullAndPreservesProjectBehavior()
    {
        await using var db = CreateDbContext();
        var authorityStore = new ProjectsConfigPrivilegedAuthorityStore(CreateDbContextOptions(), TimeProvider.System);
        var suffix = Guid.NewGuid().ToString("N");
        var tenantId = "proj-put-strict-tenant-" + suffix;
        var tenantAdmin = await SeedCallerAsync(
            db, authorityStore, "proj-put-strict-tadmin-" + suffix, tenantId,
            ["api.read", "projects.admin"], ProjectAuthorityResourceType.Tenant,
            tenantId, ProjectAuthorityRole.TenantAdmin);
        var project = await new ProjectsConfigService(db, CreateProviderCatalog(), TimeProvider.System)
            .CreateProjectAsync(tenantAdmin, "Strict Project Put " + suffix, CancellationToken.None);
        var ownerSubject = "proj-put-strict-owner-" + suffix;
        await SeedCallerAsync(
            db, authorityStore, ownerSubject, tenantId,
            ["api.read", "projects.admin"], ProjectAuthorityResourceType.Project,
            project.ProjectId, ProjectAuthorityRole.Owner);

        var projectArtifact = ProviderApprovalFiniteNetworkArtifact("Allowlist", "api.openai.com");
        using var host = await StartNativeAcsPolicyEndpointHostAsync(fixture.DataSource, opaPath: null);
        using var client = CreatePlatformPolicyWriter(host, ownerSubject, tenantId);

        // Explicit null for providerHostRequest is rejected.
        using (var nullHostReqRes = await client.PutAsJsonAsync($"/api/policies/projects/{project.ProjectId}", new
        {
            expectedRevision = (long?)null,
            artifact = projectArtifact,
            idempotencyKey = "proj-put-null-hr-" + suffix,
            reason = "Null providerHostRequest",
            correlationId = "proj-put-null-hr-corr-" + suffix,
            providerHostRequest = (object?)null,
        }))
        {
            Assert.Equal(HttpStatusCode.BadRequest, nullHostReqRes.StatusCode);
        }

        // Explicit null for preparationId is rejected.
        using (var nullPrepRes = await client.PutAsJsonAsync($"/api/policies/projects/{project.ProjectId}", new
        {
            expectedRevision = (long?)null,
            artifact = projectArtifact,
            idempotencyKey = "proj-put-null-prep-" + suffix,
            reason = "Null preparationId",
            correlationId = "proj-put-null-prep-corr-" + suffix,
            preparationId = (Guid?)null,
        }))
        {
            Assert.Equal(HttpStatusCode.BadRequest, nullPrepRes.StatusCode);
        }

        // Non-null providerHostRequest is rejected.
        using (var nonNullHostReqRes = await client.PutAsJsonAsync($"/api/policies/projects/{project.ProjectId}", new
        {
            expectedRevision = (long?)null,
            artifact = projectArtifact,
            idempotencyKey = "proj-put-nonnull-hr-" + suffix,
            reason = "Non-null providerHostRequest",
            correlationId = "proj-put-nonnull-hr-corr-" + suffix,
            providerHostRequest = new
            {
                requestId = Guid.NewGuid(),
                providerId = "byok-1",
                providerRevision = 1L,
                host = "api.openai.com",
                port = 443,
            },
        }))
        {
            Assert.Equal(HttpStatusCode.BadRequest, nonNullHostReqRes.StatusCode);
        }

        // Non-null preparationId is rejected.
        using (var nonNullPrepRes = await client.PutAsJsonAsync($"/api/policies/projects/{project.ProjectId}", new
        {
            expectedRevision = (long?)null,
            artifact = projectArtifact,
            idempotencyKey = "proj-put-nonnull-prep-" + suffix,
            reason = "Non-null preparationId",
            correlationId = "proj-put-nonnull-prep-corr-" + suffix,
            preparationId = Guid.NewGuid(),
        }))
        {
            Assert.Equal(HttpStatusCode.BadRequest, nonNullPrepRes.StatusCode);
        }

        // Valid Project-only payload preserves existing Project PUT behavior (reaches feature-disabled 503 after validation).
        using (var validRes = await client.PutAsJsonAsync($"/api/policies/projects/{project.ProjectId}", new
        {
            expectedRevision = (long?)null,
            artifact = projectArtifact,
            idempotencyKey = "proj-put-valid-" + suffix,
            reason = "Valid Project policy",
            correlationId = "proj-put-valid-corr-" + suffix,
        }))
        {
            Assert.Equal(HttpStatusCode.ServiceUnavailable, validRes.StatusCode);
            using var body = JsonDocument.Parse(await validRes.Content.ReadAsStringAsync());
            Assert.Equal("native_acs_policy_writes_unavailable", body.RootElement.GetProperty("code").GetString());
        }
    }
}
