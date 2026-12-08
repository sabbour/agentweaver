using Agentweaver.Abstractions;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Agentweaver.Projects.Config.Tests;

public sealed partial class ProjectsConfigPostgresTests
{
    [Fact]
    public async Task RuntimePolicySnapshotRequiresExactRunBindingActiveOrchestratorAndReadOnlySnapshot()
    {
        await RunWithIsolatedProjectsAsync(async tests =>
        {
            await using var db = tests.CreateDbContext();
            var authority = new ProjectsConfigPrivilegedAuthorityStore(
                tests.CreateDbContextOptions(), TimeProvider.System);
            var service = new ProjectsConfigService(
                db, CreateProviderCatalog(), TimeProvider.System);
            var suffix = Guid.NewGuid().ToString("N")[..12];
            var tenantId = "runtime-policy-tenant-" + suffix;

            var platformAdmin = await SeedCallerAsync(
                db, authority, "runtime-policy-admin-" + suffix, tenantId,
                ["api.read", "api.write", "projects.admin"],
                ProjectAuthorityResourceType.Platform,
                ProjectAuthorizationOwner.PlatformResourceId,
                ProjectAuthorityRole.PlatformAdmin);
            var tenantAdmin = await SeedCallerAsync(
                db, authority, "runtime-policy-tenant-admin-" + suffix, tenantId,
                ["api.read", "projects.admin"],
                ProjectAuthorityResourceType.Tenant,
                tenantId,
                ProjectAuthorityRole.TenantAdmin);

            var defaultsHead = await service.GetPlatformRuntimeDefaultsAsync(platformAdmin, CancellationToken.None);
            _ = await service.UpdatePlatformRuntimeDefaultsAsync(
                platformAdmin,
                defaultsHead.Revision,
                PlatformDefaults(),
                CancellationToken.None);

            var policyStore = tests.CreateNativeAcsStore();
            var project = await service.CreateProjectAsync(
                tenantAdmin, "Runtime Policy Test Project " + suffix, CancellationToken.None);
            var orchId = "runtime-policy-orch-" + suffix;
            await SeedCallerAsync(
                db, authority, orchId, tenantId,
                ["api.read", "projects.orchestrator"],
                ProjectAuthorityResourceType.Project,
                project.ProjectId,
                ProjectAuthorityRole.Orchestrator);

            var runId = "run-" + suffix;
            var boundCaller = await ResolveCallerAsync(
                db, orchId, tenantId, ["api.read", "projects.orchestrator"], project.ProjectId, runId);
            await service.AcceptInteractiveRunSelectionAsync(
                boundCaller, project.ProjectId, runId,
                new InteractiveRunSelectionRequest(project.ConfigurationRevision), CancellationToken.None);

            // 0. Fresh owner bootstrap supplies canonical revision 1 Platform head (absent Project head allowed).
            var initialSnapshot = await service.ReadRuntimeNativePolicySnapshotAsync(
                boundCaller, project.ProjectId, runId, policyStore, CancellationToken.None);
            Assert.Equal(NativeAcsPolicyScopeType.Platform, initialSnapshot.Platform.ScopeType);
            Assert.Equal("canonical", initialSnapshot.Platform.PolicyId);
            Assert.Equal(1, initialSnapshot.Platform.Revision);
            Assert.Equal(
                Agentweaver.Policy.Acs.NativeAcsUnifiedPolicyProfile.DefaultPlatformPolicyContentSha256,
                initialSnapshot.Platform.ContentSha256);
            Assert.Null(initialSnapshot.Project);

            // Guarded update from shipped revision 1 succeeds.
            var platformArtifact = CreateValidNativeAcsArtifact("platform-" + suffix);
            await policyStore.WriteAsync(
                platformAdmin,
                new NativeAcsPolicyWriteRequest(
                    NativeAcsPolicyScopeType.Platform,
                    ProjectAuthorizationOwner.PlatformResourceId,
                    "canonical",
                    ExpectedRevision: 1,
                    platformArtifact,
                    "platform-" + suffix,
                    "Seed platform policy",
                    "corr-plat-" + suffix),
                CancellationToken.None);

            // 1. Legitimate bound run without PlatformAdmin succeeds (absent Project head allowed).
            var snapshot = await service.ReadRuntimeNativePolicySnapshotAsync(
                boundCaller, project.ProjectId, runId, policyStore, CancellationToken.None);
            Assert.Equal(NativeAcsPolicyScopeType.Platform, snapshot.Platform.ScopeType);
            Assert.Null(snapshot.Project);

            // 2. Project head is returned in the same snapshot and newer revisions apply immediately.
            var projectArtifact1 = CreateValidNativeAcsArtifact("project-v1-" + suffix);
            await policyStore.WriteAsync(
                tenantAdmin,
                new NativeAcsPolicyWriteRequest(
                    NativeAcsPolicyScopeType.Project,
                    project.ProjectId,
                    "canonical",
                    ExpectedRevision: null,
                    projectArtifact1,
                    "project-v1-" + suffix,
                    "Seed project policy v1",
                    "corr-proj1-" + suffix),
                CancellationToken.None);
            var withProject1 = await service.ReadRuntimeNativePolicySnapshotAsync(
                boundCaller, project.ProjectId, runId, policyStore, CancellationToken.None);
            Assert.NotNull(withProject1.Project);
            Assert.Equal(1L, withProject1.Project!.Revision);

            var projectArtifact2 = CreateValidNativeAcsArtifact("project-v2-" + suffix);
            await policyStore.WriteAsync(
                tenantAdmin,
                new NativeAcsPolicyWriteRequest(
                    NativeAcsPolicyScopeType.Project,
                    project.ProjectId,
                    "canonical",
                    ExpectedRevision: 1L,
                    projectArtifact2,
                    "project-v2-" + suffix,
                    "Update project policy v2",
                    "corr-proj2-" + suffix),
                CancellationToken.None);
            var withProject2 = await service.ReadRuntimeNativePolicySnapshotAsync(
                boundCaller, project.ProjectId, runId, policyStore, CancellationToken.None);
            Assert.NotNull(withProject2.Project);
            Assert.Equal(2L, withProject2.Project!.Revision);

            // 3. Public PlatformAdmin check still rejects the run-bound caller.
            await Assert.ThrowsAsync<ProjectConfigException>(() =>
                service.EnsurePlatformPolicyReaderAsync(boundCaller, CancellationToken.None));

            // 4. Adversarial wrong project, wrong run, unaccepted run, unbound token, purpose-bound token, and missing scopes fail closed.
            var wrongProject = await ResolveCallerAsync(
                db, orchId, tenantId, ["api.read", "projects.orchestrator"], Guid.NewGuid().ToString("N"), runId);
            await Assert.ThrowsAsync<ProjectConfigException>(() =>
                service.ReadRuntimeNativePolicySnapshotAsync(
                    wrongProject, project.ProjectId, runId, policyStore, CancellationToken.None));

            var wrongRun = await ResolveCallerAsync(
                db, orchId, tenantId, ["api.read", "projects.orchestrator"], project.ProjectId, "other-run");
            await Assert.ThrowsAsync<ProjectConfigException>(() =>
                service.ReadRuntimeNativePolicySnapshotAsync(
                    wrongRun, project.ProjectId, runId, policyStore, CancellationToken.None));

            var unacceptedRun = await ResolveCallerAsync(
                db, orchId, tenantId, ["api.read", "projects.orchestrator"], project.ProjectId, "unaccepted-" + suffix);
            await Assert.ThrowsAsync<ProjectConfigException>(() =>
                service.ReadRuntimeNativePolicySnapshotAsync(
                    unacceptedRun, project.ProjectId, "unaccepted-" + suffix, policyStore, CancellationToken.None));

            var unbound = await ResolveCallerAsync(
                db, orchId, tenantId, ["api.read", "projects.orchestrator"]);
            await Assert.ThrowsAsync<ProjectConfigException>(() =>
                service.ReadRuntimeNativePolicySnapshotAsync(
                    unbound, project.ProjectId, runId, policyStore, CancellationToken.None));

            var purposed = new ProjectAuthorizationContext(
                boundCaller.Issuer,
                boundCaller.ActorId,
                boundCaller.TenantId,
                boundCaller.MembershipId,
                boundCaller.MembershipRevision,
                boundCaller.Grants,
                boundCaller.Scopes,
                project.ProjectId,
                runId,
                "special",
                false);
            await Assert.ThrowsAsync<ProjectConfigException>(() =>
                service.ReadRuntimeNativePolicySnapshotAsync(
                    purposed, project.ProjectId, runId, policyStore, CancellationToken.None));

            var noOrchScope = await ResolveCallerAsync(
                db, orchId, tenantId, ["api.read"], project.ProjectId, runId);
            await Assert.ThrowsAsync<ProjectConfigException>(() =>
                service.ReadRuntimeNativePolicySnapshotAsync(
                    noOrchScope, project.ProjectId, runId, policyStore, CancellationToken.None));

            var noApiReadScope = await ResolveCallerAsync(
                db, orchId, tenantId, ["projects.orchestrator"], project.ProjectId, runId);
            await Assert.ThrowsAsync<ProjectConfigException>(() =>
                service.ReadRuntimeNativePolicySnapshotAsync(
                    noApiReadScope, project.ProjectId, runId, policyStore, CancellationToken.None));

            // 5. Corrupt snapshot (corrupt artifact file bytes) throws native_acs_policy_corrupt.
            await db.Database.ExecuteSqlRawAsync("ALTER TABLE projects_config.native_acs_policy_artifact_files DISABLE TRIGGER USER");
            try
            {
                await db.Database.ExecuteSqlInterpolatedAsync($"""
                    UPDATE projects_config.native_acs_policy_artifact_files
                    SET bytes = decode('deadbeef', 'hex')
                    WHERE scope_type = 'Project' AND scope_id = {project.ProjectId} AND revision = 2
                    """);
            }
            finally
            {
                await db.Database.ExecuteSqlRawAsync("ALTER TABLE projects_config.native_acs_policy_artifact_files ENABLE TRIGGER USER");
            }
            var corrupt = await Assert.ThrowsAsync<ProjectConfigException>(() =>
                service.ReadRuntimeNativePolicySnapshotAsync(
                    boundCaller, project.ProjectId, runId, policyStore, CancellationToken.None));
            Assert.Equal("native_acs_policy_corrupt", corrupt.Code);

            // 6. Missing required Platform head after bootstrap fails with native_acs_policy_not_found.
            await db.Database.ExecuteSqlRawAsync("ALTER TABLE projects_config.native_acs_policy_heads DISABLE TRIGGER USER");
            try
            {
                await db.Database.ExecuteSqlRawAsync("""
                    DELETE FROM projects_config.native_acs_policy_heads
                    WHERE scope_type = 'Platform' AND scope_id = 'default'
                    """);
            }
            finally
            {
                await db.Database.ExecuteSqlRawAsync("ALTER TABLE projects_config.native_acs_policy_heads ENABLE TRIGGER USER");
            }
            var missingPlatform = await Assert.ThrowsAsync<ProjectConfigException>(() =>
                service.ReadRuntimeNativePolicySnapshotAsync(
                    boundCaller, project.ProjectId, runId, policyStore, CancellationToken.None));
            Assert.Equal("native_acs_policy_not_found", missingPlatform.Code);

            // 7. Revoked Orchestrator role fails closed.
            var assignment = await db.RoleAssignments.SingleAsync(a =>
                a.ResourceType == ProjectAuthorityResourceType.Project &&
                a.ResourceId == project.ProjectId &&
                a.Role == ProjectAuthorityRole.Orchestrator);
            assignment.State = ProjectAuthorityRecordState.Revoked;
            await db.SaveChangesAsync();
            await Assert.ThrowsAsync<ProjectConfigException>(() =>
                service.ReadRuntimeNativePolicySnapshotAsync(
                    boundCaller, project.ProjectId, runId, policyStore, CancellationToken.None));
        });
    }
}
