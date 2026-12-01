using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Agentweaver.Abstractions;
using Agentweaver.Policy.Acs;
using Microsoft.EntityFrameworkCore;
using Xunit;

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
        var isolated = new ProjectsConfigPostgresFixture();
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
}
