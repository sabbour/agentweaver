using System.Collections.Immutable;
using System.Text.Json;
using Agentweaver.Abstractions;
using Agentweaver.Environment;
using Agentweaver.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using Testcontainers.PostgreSql;
using Xunit;

namespace Agentweaver.Environment.Tests;

public sealed class EnvironmentSandboxLeasePostgresTests(EnvironmentPostgresFixture fixture)
    : IClassFixture<EnvironmentPostgresFixture>
{
    [Fact]
    public async Task LeaseRevisionAdvancesWithCasAndExpiryAloneDoesNotRetireLease()
    {
        var time = new MutableTimeProvider(new DateTimeOffset(2026, 10, 6, 12, 0, 0, TimeSpan.Zero));
        var owner = NewOwner();
        var lifecycle = new EnvironmentLifecycleStore(fixture.DataSource, time);
        var fence = await RegisterAsync(lifecycle, owner);
        var store = new EnvironmentSandboxLeaseStore(fixture.DataSource, time);

        var reservation = await store.ReserveProvisionAsync(fence, "provision-1", Intent(), CancellationToken.None);
        Assert.Equal(1, reservation.Lease.LeaseRevision);
        Assert.Equal(time.GetUtcNow().AddSeconds(60), reservation.Lease.LeaseExpiresAt);
        Assert.Equal(reservation.Lease.OperationId,
            (await store.GetByProvisionIdempotencyKeyAsync(fence, "provision-1", CancellationToken.None))?.OperationId);
        Assert.Null(await store.GetByProvisionIdempotencyKeyAsync(
            fence, "another-owner-operation", CancellationToken.None));

        time.Advance(TimeSpan.FromMinutes(2));
        var expired = await store.GetCurrentAsync(fence, CancellationToken.None);
        Assert.NotNull(expired);
        Assert.Equal(SandboxLeaseState.Provisioning, expired.State);
        Assert.True(expired.IsCurrent);
        Assert.Equal(1, expired.LeaseRevision);
        Assert.True(expired.LeaseExpiresAt < time.GetUtcNow());
        var capacity = await Assert.ThrowsAsync<EnvironmentLifecycleException>(() =>
            store.ReserveProvisionAsync(fence, "provision-2", Intent(), CancellationToken.None));
        Assert.Equal("sandbox_lease_capacity_exceeded", capacity.Code);

        var saved = await store.SaveProviderRequestAsync(
            reservation.Lease.OperationId,
            fence,
            Json("{\"requestVersion\":1}"),
            CancellationToken.None);
        Assert.Equal(2, saved.LeaseRevision);
        Assert.Equal(time.GetUtcNow().AddSeconds(60), saved.LeaseExpiresAt);
        var replay = await store.SaveProviderRequestAsync(
            reservation.Lease.OperationId,
            fence,
            Json("{\"requestVersion\":1}"),
            CancellationToken.None);
        Assert.Equal(saved.LeaseRevision, replay.LeaseRevision);
        Assert.Equal(saved.LeaseExpiresAt, replay.LeaseExpiresAt);

        var resource = Provisioned(reservation.Lease.ResourceGeneration);
        var active = await SandboxLeaseProviderAttemptTestSupport.CompleteProvisionAsync(
            store,
            reservation.Lease.OperationId,
            fence,
            resource,
            effectMayHaveApplied: true,
            CancellationToken.None);
        Assert.Equal(3, active.LeaseRevision);
        Assert.Equal(time.GetUtcNow().AddSeconds(600), active.LeaseExpiresAt);

        var activeRevision = active.LeaseRevision;
        var activeExpiry = active.LeaseExpiresAt;
        time.Advance(TimeSpan.FromMinutes(5));
        var activeReplay = await SandboxLeaseProviderAttemptTestSupport.CompleteProvisionAsync(
            store,
            reservation.Lease.OperationId,
            fence,
            resource,
            effectMayHaveApplied: true,
            CancellationToken.None);
        Assert.Equal(activeRevision, activeReplay.LeaseRevision);
        Assert.Equal(activeExpiry, activeReplay.LeaseExpiresAt);

        var retiring = await store.BeginRetirementAsync(
            fence,
            active.ResourceGeneration,
            active.ProviderFencingGeneration,
            SandboxRetirementReason.AuthorizedAbandon,
            "abandon-1",
            new SandboxRetirementAuthorization("https://projects.example", "actor-1", 1),
            terminalEvidence: null,
            CancellationToken.None);
        Assert.Equal(4, retiring.LeaseRevision);
        Assert.Equal(time.GetUtcNow().AddSeconds(60), retiring.LeaseExpiresAt);

        var released = await SandboxLeaseProviderAttemptTestSupport.CompleteReleaseAsync(
            store,
            retiring,
            new SandboxReleaseReceipt(
                resource.Resource,
                "abandon-1",
                SandboxReleaseDisposition.Released),
            CancellationToken.None);
        Assert.Equal(5, released.LeaseRevision);
        Assert.Null(released.LeaseExpiresAt);
    }

    [Fact]
    public async Task ReconciliationRecoveryGetsActiveLifetime()
    {
        var time = new MutableTimeProvider(new DateTimeOffset(2026, 10, 6, 12, 0, 0, TimeSpan.Zero));
        var owner = NewOwner();
        var lifecycle = new EnvironmentLifecycleStore(fixture.DataSource, time);
        var fence = await RegisterAsync(lifecycle, owner);
        var store = new EnvironmentSandboxLeaseStore(fixture.DataSource, time);
        var reservation = await store.ReserveProvisionAsync(fence, "provision-1", Intent(), CancellationToken.None);

        var uncertain = await SandboxLeaseProviderAttemptTestSupport.CompleteProvisionAsync(
            store,
            reservation.Lease.OperationId,
            fence,
            provisionedResource: null,
            effectMayHaveApplied: true,
            CancellationToken.None,
            providerErrorCode: "provider_result_unknown");
        Assert.Equal(SandboxLeaseState.ReconciliationRequired, uncertain.State);
        Assert.Equal(time.GetUtcNow().AddSeconds(60), uncertain.LeaseExpiresAt);

        time.Advance(TimeSpan.FromSeconds(15));
        var recovered = await SandboxLeaseProviderAttemptTestSupport.CompleteProvisionAsync(
            store,
            reservation.Lease.OperationId,
            fence,
            Provisioned(reservation.Lease.ResourceGeneration),
            effectMayHaveApplied: true,
            CancellationToken.None);
        Assert.Equal(SandboxLeaseState.Active, recovered.State);
        Assert.Equal(time.GetUtcNow().AddSeconds(600), recovered.LeaseExpiresAt);
    }

    [Fact]
    public async Task LeaseCapacityIsOwnerCasBoundAndAbandonRetiresPlacementWithoutReleasingEnvironment()
    {
        var owner = NewOwner();
        var lifecycle = new EnvironmentLifecycleStore(fixture.DataSource, TimeProvider.System);
        var fence = await RegisterAsync(lifecycle, owner);
        var store = new EnvironmentSandboxLeaseStore(fixture.DataSource, TimeProvider.System);
        var reservation = await store.ReserveProvisionAsync(fence, "provision-1", Intent(), CancellationToken.None);
        var replay = await store.ReserveProvisionAsync(fence, "provision-1", Intent(), CancellationToken.None);

        Assert.False(reservation.Replayed);
        Assert.True(replay.Replayed);
        Assert.Equal(reservation.Lease.OperationId, replay.Lease.OperationId);
        var capacity = await Assert.ThrowsAsync<EnvironmentLifecycleException>(() =>
            store.ReserveProvisionAsync(fence, "provision-2", Intent(), CancellationToken.None));
        Assert.Equal("sandbox_lease_capacity_exceeded", capacity.Code);

        var provisioned = Provisioned(reservation.Lease.ResourceGeneration);
        var active = await SandboxLeaseProviderAttemptTestSupport.CompleteProvisionAsync(
            store,
            reservation.Lease.OperationId, fence, provisioned, effectMayHaveApplied: true, CancellationToken.None);
        Assert.Equal(SandboxLeaseState.Active, active.State);
        var duplicateActive = await SandboxLeaseProviderAttemptTestSupport.CompleteProvisionAsync(
            store,
            active.OperationId,
            fence,
            SemanticDuplicate(provisioned),
            effectMayHaveApplied: true,
            CancellationToken.None);
        Assert.Equal(SandboxLeaseState.Active, duplicateActive.State);
        Assert.Equal(active.UpdatedAt, duplicateActive.UpdatedAt);
        Assert.Equal(active.LeaseExpiresAt, duplicateActive.LeaseExpiresAt);
        Assert.Equal(provisioned.Resource, duplicateActive.ProvisionedResource!.Resource);

        var transition = await Assert.ThrowsAsync<EnvironmentLifecycleException>(() =>
            lifecycle.TransitionAsync(
                new EnvironmentLifecycleTransitionRequest(
                    owner,
                    fence.LifecycleGeneration,
                    EnvironmentLifecycleState.Active,
                    "advance"),
                CancellationToken.None));
        Assert.Equal("environment_sandbox_lease_active", transition.Code);

        var retiring = await store.BeginRetirementAsync(
            fence,
            active.ResourceGeneration,
            active.ProviderFencingGeneration,
            SandboxRetirementReason.AuthorizedAbandon,
            "abandon-1",
            new SandboxRetirementAuthorization("https://projects.example", "actor-1", 7),
            terminalEvidence: null,
            CancellationToken.None);
        Assert.Equal(SandboxLeaseState.Releasing, retiring.State);
        Assert.True(retiring.CurrentFencingGeneration > retiring.ProviderFencingGeneration);
        Assert.Equal("actor-1", retiring.RetiringActorId);

        var receipt = new SandboxReleaseReceipt(
            provisioned.Resource,
            "abandon-1",
            SandboxReleaseDisposition.Released);
        var releaseChecks = 0;
        await Assert.ThrowsAsync<RuntimeAuthorizationException>(() =>
            SandboxLeaseProviderAttemptTestSupport.CompleteReleaseAsync(
            store,
            retiring,
            receipt,
            CancellationToken.None,
            _ =>
            {
                if (++releaseChecks == 2)
                    throw new RuntimeAuthorizationException("suspend_manifest_changed");
                return Task.CompletedTask;
            }));
        Assert.Equal(2, releaseChecks);
        var notReleased = await store.GetCurrentAsync(fence, CancellationToken.None);
        Assert.NotNull(notReleased);
        Assert.Equal(SandboxLeaseState.Releasing, notReleased.State);
        Assert.Equal(retiring.LeaseRevision, notReleased.LeaseRevision);
        releaseChecks = 0;
        var released = await SandboxLeaseProviderAttemptTestSupport.CompleteReleaseAsync(
            store,
            retiring,
            receipt,
            CancellationToken.None,
            _ =>
            {
                releaseChecks++;
                return Task.CompletedTask;
            });
        Assert.Equal(2, releaseChecks);
        Assert.Equal(SandboxLeaseState.Released, released.State);
        var duplicateCompletion = await SandboxLeaseProviderAttemptTestSupport.CompleteProvisionAsync(
            store,
            released.OperationId,
            fence,
            SemanticDuplicate(provisioned),
            effectMayHaveApplied: true,
            CancellationToken.None);
        Assert.Equal(SandboxLeaseState.Released, duplicateCompletion.State);
        Assert.False(duplicateCompletion.IsCurrent);
        Assert.Equal(released.UpdatedAt, duplicateCompletion.UpdatedAt);
        Assert.Null(await store.GetCurrentAsync(fence, CancellationToken.None));
        Assert.Equal(
            EnvironmentLifecycleState.Active,
            (await lifecycle.GetAsync(owner, CancellationToken.None))!.State);
    }

    [Fact]
    public async Task TerminalReleaseRequiresExactProviderEvidenceAndKeepsOldResourceGeneration()
    {
        var owner = NewOwner();
        var lifecycle = new EnvironmentLifecycleStore(fixture.DataSource, TimeProvider.System);
        var fence = await RegisterAsync(lifecycle, owner);
        var store = new EnvironmentSandboxLeaseStore(fixture.DataSource, TimeProvider.System);
        var first = await store.ReserveProvisionAsync(fence, "provision-1", Intent(), CancellationToken.None);
        var provisioned = Provisioned(first.Lease.ResourceGeneration);
        var active = await SandboxLeaseProviderAttemptTestSupport.CompleteProvisionAsync(
            store,
            first.Lease.OperationId, fence, provisioned, effectMayHaveApplied: true, CancellationToken.None);

        var mismatch = await Assert.ThrowsAsync<EnvironmentLifecycleException>(() =>
            store.BeginRetirementAsync(
                fence,
                active.ResourceGeneration,
                active.ProviderFencingGeneration,
                SandboxRetirementReason.Finished,
                "release-1",
                authorization: null,
                new SandboxTerminalEvidence(
                    1, "foreign-claim", "sandbox-uid", active.ProviderFencingGeneration,
                    active.ResourceGeneration, SandboxTerminalReason.PodSucceeded, DateTimeOffset.UtcNow),
                CancellationToken.None));
        Assert.Equal("sandbox_terminal_evidence_mismatch", mismatch.Code);

        var finished = await store.BeginRetirementAsync(
            fence,
            active.ResourceGeneration,
            active.ProviderFencingGeneration,
            SandboxRetirementReason.Finished,
            "release-1",
            authorization: null,
            new SandboxTerminalEvidence(
                1,
                provisioned.Resource.ResourceId,
                "sandbox-uid",
                active.ProviderFencingGeneration,
                active.ResourceGeneration,
                SandboxTerminalReason.PodSucceeded,
                DateTimeOffset.UtcNow),
            CancellationToken.None);
        var receipt = new SandboxReleaseReceipt(
            provisioned.Resource,
            "release-1",
            SandboxReleaseDisposition.KnownOwnedAbsent);
        var released = await SandboxLeaseProviderAttemptTestSupport.CompleteReleaseAsync(
            store,
            finished,
            receipt,
            CancellationToken.None);
        Assert.Equal(SandboxLeaseState.Released, released.State);

        var second = await store.ReserveProvisionAsync(fence, "provision-2", Intent(), CancellationToken.None);
        Assert.Equal(first.Lease.ResourceGeneration + 1, second.Lease.ResourceGeneration);
        Assert.True(second.Lease.ProviderFencingGeneration > finished.CurrentFencingGeneration);
        Assert.Equal(first.Lease.OperationId, released.OperationId);
    }

    [Fact]
    public async Task AbandonDuringProvisionFencesLateCompletionAndDoesNotClaimAbsence()
    {
        var owner = NewOwner();
        var lifecycle = new EnvironmentLifecycleStore(fixture.DataSource, TimeProvider.System);
        var fence = await RegisterAsync(lifecycle, owner);
        var store = new EnvironmentSandboxLeaseStore(fixture.DataSource, TimeProvider.System);
        var reservation = await store.ReserveProvisionAsync(fence, "provision-1", Intent(), CancellationToken.None);
        var attempt = await SandboxLeaseProviderAttemptTestSupport.BeginProvisionAttemptAsync(
            store, reservation.Lease, CancellationToken.None);
        var retiring = await store.BeginRetirementAsync(
            fence,
            reservation.Lease.ResourceGeneration,
            reservation.Lease.ProviderFencingGeneration,
            SandboxRetirementReason.AuthorizedAbandon,
            "abandon-1",
            new SandboxRetirementAuthorization("https://projects.example", "actor-1", 9),
            terminalEvidence: null,
            CancellationToken.None);

        var late = await SandboxLeaseProviderAttemptTestSupport.CompleteProvisionAsync(
            store,
            reservation.Lease.OperationId,
            fence,
            Provisioned(reservation.Lease.ResourceGeneration),
            effectMayHaveApplied: true,
            CancellationToken.None,
            providerAttemptId: attempt.AttemptId);
        Assert.Equal(SandboxLeaseState.Released, late.State);
        Assert.NotNull(late.ProvisionedResource);
        Assert.Equal(retiring.CurrentFencingGeneration, late.CurrentFencingGeneration);
        Assert.Equal("abandon-1", late.ReleaseIdempotencyKey);
        Assert.False(late.IsCurrent);
        var pendingCleanup = await store.GetLateResourceCleanupRecordsAsync(fence, CancellationToken.None);
        var cleanupRecord = Assert.Single(pendingCleanup.Items);
        Assert.Equal(attempt.AttemptId, cleanupRecord.Receipt.ProvisionAttempt?.AttemptId);
        Assert.Null(cleanupRecord.Receipt.ReleaseReceipt);
    }

    [Fact]
    public async Task AbandonBeforeProviderRequestIsPersistedCompletesWithoutProviderEffect()
    {
        var owner = NewOwner();
        var lifecycle = new EnvironmentLifecycleStore(fixture.DataSource, TimeProvider.System);
        var fence = await RegisterAsync(lifecycle, owner);
        var store = new EnvironmentSandboxLeaseStore(fixture.DataSource, TimeProvider.System);
        var reservation = await store.ReserveProvisionAsync(fence, "provision-1", Intent(), CancellationToken.None);
        var retiring = await store.BeginRetirementAsync(
            fence,
            reservation.Lease.ResourceGeneration,
            reservation.Lease.ProviderFencingGeneration,
            SandboxRetirementReason.AuthorizedAbandon,
            "abandon-before-dispatch",
            new SandboxRetirementAuthorization("https://projects.example", "actor-1", 10),
            terminalEvidence: null,
            CancellationToken.None);

        Assert.Equal(SandboxLeaseState.Releasing, retiring.State);
        Assert.Null(retiring.ProviderRequestFingerprint);
        var released = await store.CompleteProvisionAsync(
            reservation.Lease.OperationId,
            fence,
            provisionedResource: null,
            effectMayHaveApplied: false,
            CancellationToken.None);

        Assert.Equal(SandboxLeaseState.Released, released.State);
        Assert.False(released.IsCurrent);
        Assert.Null(await store.GetCurrentAsync(fence, CancellationToken.None));
    }

    [Fact]
    public async Task PartialOwnedResourceReleaseRequiresReceiptAndIsOwnerCasBound()
    {
        var owner = NewOwner();
        var lifecycle = new EnvironmentLifecycleStore(fixture.DataSource, TimeProvider.System);
        var fence = await RegisterAsync(lifecycle, owner);
        var store = new EnvironmentSandboxLeaseStore(fixture.DataSource, TimeProvider.System);
        var reservation = await store.ReserveProvisionAsync(fence, "provision-1", Intent(), CancellationToken.None);
        _ = await store.SaveProviderRequestAsync(
            reservation.Lease.OperationId,
            fence,
            Json("{\"contractVersion\":1,\"provisionRequest\":{}}"),
            CancellationToken.None);
        var retiring = await store.BeginRetirementAsync(
            fence,
            reservation.Lease.ResourceGeneration,
            reservation.Lease.ProviderFencingGeneration,
            SandboxRetirementReason.AuthorizedAbandon,
            "abandon-partial",
            new SandboxRetirementAuthorization("https://projects.example", "actor-1", 1),
            terminalEvidence: null,
            CancellationToken.None);
        var planned = SandboxResourceIdentity.CreatePlannedReference(
            retiring.ProvisionIntent.ProviderId,
            retiring.ProvisionIntent.OptionsRevision,
            fence,
            retiring.ResourceGeneration,
            retiring.ProviderFencingGeneration,
            retiring.OperationId);
        var suffix = planned.ResourceId["aw-claim-".Length..];
        var receipt = new SandboxPartialReleaseReceipt(
            retiring.OperationId,
            retiring.ResourceGeneration,
            retiring.ProviderFencingGeneration,
            retiring.CurrentFencingGeneration,
            retiring.LeaseRevision,
            retiring.ReleaseIdempotencyKey!,
            "sandbox-system",
            planned.ResourceId,
            $"aw-template-{suffix}",
            "template-uid-1",
            $"aw-pool-{suffix}",
            "pool-uid-1",
            ClaimAbsent: true,
            SandboxesAbsent: true,
            PodsAbsent: true,
            SandboxReleaseDisposition.Released);

        var released = await SandboxLeaseProviderAttemptTestSupport.CompletePartialReleaseAsync(
            store, retiring, receipt, CancellationToken.None);
        Assert.Equal(SandboxLeaseState.Released, released.State);
        Assert.False(released.IsCurrent);
        Assert.Null(released.ProvisionedResource);
        Assert.Null(released.LeaseExpiresAt);
        Assert.Equal(receipt, released.PartialReleaseReceipt);

        var replay = await SandboxLeaseProviderAttemptTestSupport.CompletePartialReleaseAsync(
            store, retiring, receipt, CancellationToken.None);
        Assert.Equal(released.LeaseRevision, replay.LeaseRevision);
        Assert.Equal(released.UpdatedAt, replay.UpdatedAt);
    }

    [Fact]
    public async Task UnresolvedProvisionAttemptBlocksReleaseAndLateCleanupUntilExactReceiptIsRecorded()
    {
        var time = new MutableTimeProvider(new DateTimeOffset(2026, 10, 6, 12, 0, 0, TimeSpan.Zero));
        var owner = NewOwner();
        var lifecycle = new EnvironmentLifecycleStore(fixture.DataSource, time);
        var originalFence = await RegisterAsync(lifecycle, owner);
        var store = new EnvironmentSandboxLeaseStore(fixture.DataSource, time);
        var reservation = await store.ReserveProvisionAsync(
            originalFence, "provision-1", Intent(), CancellationToken.None);
        var provisionAttempt = await SandboxLeaseProviderAttemptTestSupport.BeginProvisionAttemptAsync(
            store, reservation.Lease, CancellationToken.None);
        var retiring = await store.BeginRetirementAsync(
            originalFence,
            reservation.Lease.ResourceGeneration,
            reservation.Lease.ProviderFencingGeneration,
            SandboxRetirementReason.AuthorizedAbandon,
            "abandon-1",
            new SandboxRetirementAuthorization("https://projects.example", "actor-1", 1),
            terminalEvidence: null,
            CancellationToken.None);
        var blockedRelease = await Assert.ThrowsAsync<EnvironmentLifecycleException>(() =>
            store.BeginProviderAttemptAsync(
                SandboxProviderAttemptRequest.ForPartialRelease(retiring),
                CancellationToken.None));
        Assert.Equal("sandbox_provider_attempt_unresolved", blockedRelease.Code);

        var lateResource = Provisioned(reservation.Lease.ResourceGeneration);
        var lateLease = await SandboxLeaseProviderAttemptTestSupport.CompleteProvisionAsync(
            store,
            reservation.Lease.OperationId,
            originalFence,
            lateResource,
            effectMayHaveApplied: true,
            CancellationToken.None,
            providerAttemptId: provisionAttempt.AttemptId);
        Assert.Equal(SandboxLeaseState.Released, lateLease.State);

        var cleanupClaim = await store.ClaimNextLateResourceCleanupAsync(
            originalFence, CancellationToken.None);
        Assert.NotNull(cleanupClaim);
        Assert.True(await store.HasOutstandingLateResourceCleanupAsync(
            originalFence, reservation.Lease.OperationId, reservation.Lease.ResourceGeneration,
            CancellationToken.None));
        var releaseAttempt = await store.BeginProviderAttemptAsync(
            SandboxProviderAttemptRequest.ForLateResourceRelease(cleanupClaim),
            CancellationToken.None);
        var unknownRelease = await store.RecordProviderAttemptOutcomeAsync(
            releaseAttempt.Attempt.AttemptId,
            originalFence,
            Json("{\"errorCode\":\"release_timeout\",\"effectMayHaveApplied\":true}"),
            effectMayHaveApplied: true,
            failureCode: "release_timeout",
            CancellationToken.None);
        Assert.Equal(SandboxProviderAttemptState.Unknown, unknownRelease.State);
        time.Advance(TimeSpan.FromMinutes(3));
        Assert.Null(await store.ClaimNextLateResourceCleanupAsync(originalFence, CancellationToken.None));
        Assert.True(await store.HasOutstandingLateResourceCleanupAsync(
            originalFence, reservation.Lease.OperationId, reservation.Lease.ResourceGeneration,
            CancellationToken.None));

        var receipt = new SandboxReleaseReceipt(
            lateResource.Resource,
            cleanupClaim.IdempotencyKey,
            SandboxReleaseDisposition.Released);
        await SandboxLeaseProviderAttemptTestSupport.CompleteLateResourceCleanupAsync(
            store,
            originalFence,
            cleanupClaim,
            receipt,
            CancellationToken.None);
        var durableLease = await store.GetAsync(
            originalFence, lateLease.ResourceGeneration, CancellationToken.None);
        Assert.NotNull(durableLease);
        Assert.Equal(SandboxLeaseState.Released, durableLease.State);
        Assert.Null(await store.ClaimNextLateResourceCleanupAsync(originalFence, CancellationToken.None));
        Assert.False(await store.HasOutstandingLateResourceCleanupAsync(
            originalFence, reservation.Lease.OperationId, reservation.Lease.ResourceGeneration,
            CancellationToken.None));

        var advanced = await lifecycle.TransitionAsync(
            new EnvironmentLifecycleTransitionRequest(
                owner,
                originalFence.LifecycleGeneration,
                EnvironmentLifecycleState.Active,
                "advance-after-cleanup"),
            CancellationToken.None);
        var releasedOwner = await lifecycle.TransitionAsync(
            new EnvironmentLifecycleTransitionRequest(
                owner,
                advanced.Snapshot.Fence.LifecycleGeneration,
                EnvironmentLifecycleState.Released,
                "release-after-cleanup"),
            CancellationToken.None);
        Assert.Equal(EnvironmentLifecycleState.Released, releasedOwner.Snapshot.State);
    }

    [Fact]
    public async Task OlderLateCleanupUsesCurrentOwnerFenceAndKeepsSourceAttemptIdentity()
    {
        var time = new MutableTimeProvider(new DateTimeOffset(2026, 10, 6, 12, 0, 0, TimeSpan.Zero));
        var owner = NewOwner();
        var lifecycle = new EnvironmentLifecycleStore(fixture.DataSource, time);
        var sourceFence = await RegisterAsync(lifecycle, owner);
        var store = new EnvironmentSandboxLeaseStore(fixture.DataSource, time);
        var reservation = await store.ReserveProvisionAsync(
            sourceFence, "provision-older-cleanup", Intent(), CancellationToken.None);
        var provisionAttempt = await SandboxLeaseProviderAttemptTestSupport.BeginProvisionAttemptAsync(
            store, reservation.Lease, CancellationToken.None);
        var retiring = await store.BeginRetirementAsync(
            sourceFence,
            reservation.Lease.ResourceGeneration,
            reservation.Lease.ProviderFencingGeneration,
            SandboxRetirementReason.AuthorizedAbandon,
            "abandon-older-cleanup",
            new SandboxRetirementAuthorization("https://projects.example", "actor-1", 1),
            terminalEvidence: null,
            CancellationToken.None);
        var lateResource = Provisioned(reservation.Lease.ResourceGeneration);
        var lateLease = await SandboxLeaseProviderAttemptTestSupport.CompleteProvisionAsync(
            store,
            reservation.Lease.OperationId,
            sourceFence,
            lateResource,
            effectMayHaveApplied: true,
            CancellationToken.None,
            providerAttemptId: provisionAttempt.AttemptId);
        Assert.Equal(SandboxLeaseState.Released, lateLease.State);
        var savedSourceLease = await store.GetAsync(
            sourceFence, lateLease.ResourceGeneration, CancellationToken.None);
        Assert.NotNull(savedSourceLease);

        var cleanup = await store.ClaimNextLateResourceCleanupAsync(sourceFence, CancellationToken.None);
        Assert.NotNull(cleanup);
        var request = SandboxProviderAttemptRequest.ForLateResourceRelease(cleanup);
        var currentFence = new EnvironmentGenerationFence(
            owner,
            checked(sourceFence.LifecycleGeneration + 1));

        // Simulate a retained cleanup row written before the active owner moved to a newer generation.
        await using (var connection = await fixture.DataSource.OpenConnectionAsync())
        await using (var advanceOwner = new NpgsqlCommand("""
            UPDATE environment.owners
            SET lifecycle_generation = @current_generation
            WHERE tenant_id = @tenant_id AND project_id = @project_id
              AND run_id = @run_id AND environment_id = @environment_id
              AND lifecycle_generation = @source_generation AND state = 'Active'
            """, connection))
        {
            advanceOwner.Parameters.AddWithValue(
                "current_generation", NpgsqlTypes.NpgsqlDbType.Bigint, currentFence.LifecycleGeneration);
            advanceOwner.Parameters.AddWithValue("tenant_id", NpgsqlTypes.NpgsqlDbType.Text, owner.TenantId);
            advanceOwner.Parameters.AddWithValue("project_id", NpgsqlTypes.NpgsqlDbType.Text, owner.ProjectId);
            advanceOwner.Parameters.AddWithValue("run_id", NpgsqlTypes.NpgsqlDbType.Text, owner.RunId);
            advanceOwner.Parameters.AddWithValue("environment_id", NpgsqlTypes.NpgsqlDbType.Text, owner.EnvironmentId);
            advanceOwner.Parameters.AddWithValue(
                "source_generation", NpgsqlTypes.NpgsqlDbType.Bigint, sourceFence.LifecycleGeneration);
            Assert.Equal(1, await advanceOwner.ExecuteNonQueryAsync());
        }

        var staleAuthorization = await Assert.ThrowsAsync<EnvironmentLifecycleException>(() =>
            store.BeginProviderAttemptAsync(request, sourceFence, CancellationToken.None));
        Assert.Equal("environment_fence_stale", staleAuthorization.Code);
        var wrongOwnerFence = new EnvironmentGenerationFence(
            NewOwner(), currentFence.LifecycleGeneration);
        var wrongOwner = await Assert.ThrowsAsync<EnvironmentLifecycleException>(() =>
            store.BeginProviderAttemptAsync(request, wrongOwnerFence, CancellationToken.None));
        Assert.Equal("environment_owner_mismatch", wrongOwner.Code);

        foreach (var effectKind in new[]
                 {
                     SandboxProviderEffectKind.Provision,
                     SandboxProviderEffectKind.Release,
                     SandboxProviderEffectKind.PartialRelease
                 })
        {
            var nonLateRequest = new SandboxProviderAttemptRequest(
                sourceFence,
                savedSourceLease.ResourceGeneration,
                savedSourceLease.ProviderFencingGeneration,
                savedSourceLease.OperationId,
                effectKind,
                SandboxProviderAttemptRequest.Fingerprint("blocked-" + effectKind)).Validate();
            var rejected = await Assert.ThrowsAsync<EnvironmentLifecycleException>(() =>
                store.BeginProviderAttemptAsync(nonLateRequest, currentFence, CancellationToken.None));
            Assert.Equal("environment_fence_stale", rejected.Code);
        }

        var attemptReservation = await store.BeginProviderAttemptAsync(
            request, currentFence, CancellationToken.None);
        Assert.False(attemptReservation.Replayed);
        Assert.Equal(request, attemptReservation.Attempt.Request);
        Assert.Equal(sourceFence, attemptReservation.Attempt.Request.Fence);
        Assert.Equal(SandboxProviderAttemptState.InProgress, attemptReservation.Attempt.State);

        var receipt = new SandboxReleaseReceipt(
            lateResource.Resource,
            cleanup.IdempotencyKey,
            SandboxReleaseDisposition.Released);
        var recordedAttempt = await store.RecordProviderAttemptOutcomeAsync(
            attemptReservation.Attempt.AttemptId,
            cleanup.Lease.Fence,
            SandboxLeaseProviderAttemptTestSupport.SerializeOutcome(receipt),
            effectMayHaveApplied: true,
            failureCode: null,
            CancellationToken.None);
        Assert.Equal(SandboxProviderAttemptState.ResultRecorded, recordedAttempt.State);

        await store.CompleteLateResourceCleanupAsync(
            currentFence,
            cleanup,
            receipt,
            CancellationToken.None,
            attemptReservation.Attempt.AttemptId);

        var attempts = await store.GetProviderAttemptsAsync(
            currentFence, cleanup.Lease.OperationId, CancellationToken.None);
        var completedAttempt = Assert.Single(attempts.Where(item =>
            item.AttemptId == attemptReservation.Attempt.AttemptId));
        Assert.Equal(SandboxProviderAttemptState.Completed, completedAttempt.State);
        Assert.Equal(request, completedAttempt.Request);
        var (cleanupRecords, hasMore) = await store.GetLateResourceCleanupRecordsAsync(
            currentFence, CancellationToken.None);
        Assert.False(hasMore);
        Assert.Equal(receipt, Assert.Single(cleanupRecords).Receipt.ReleaseReceipt);
    }

    [Fact]
    public async Task SandboxLeaseMigrationCanBeRolledBackAndReappliedOnPostgres()
    {
        await using var container = new PostgreSqlBuilder("postgres:16-alpine").Build();
        await container.StartAsync();
        await using var dataSource = NpgsqlDataSource.Create(container.GetConnectionString());
        var options = new DbContextOptionsBuilder<EnvironmentDbContext>()
            .UseNpgsql(dataSource, npgsql => npgsql.MigrationsHistoryTable(
                "__ef_migrations_history",
                EnvironmentDbContext.Schema))
            .Options;

        await EnvironmentMigrator.MigrateAsync(dataSource, options);
        await using (var context = new EnvironmentDbContext(options))
            await context.GetService<IMigrator>()
                .MigrateAsync("20261006160000_WorkspaceVolumeCleanup");
        await using (var connection = await dataSource.OpenConnectionAsync())
        await using (var command = new NpgsqlCommand(
            """
            SELECT to_regclass('environment.sandbox_late_resource_cleanups') IS NULL
               AND to_regclass('environment.sandbox_leases') IS NULL
            """,
            connection))
            Assert.True((bool)(await command.ExecuteScalarAsync())!);

        await using (var context = new EnvironmentDbContext(options))
            await context.GetService<IMigrator>()
                .MigrateAsync("20261006170000_SandboxLeases");
        await using (var connection = await dataSource.OpenConnectionAsync())
        await using (var command = new NpgsqlCommand(
            """
            SELECT to_regclass('environment.sandbox_late_resource_cleanups') IS NOT NULL
               AND to_regclass('environment.sandbox_leases') IS NOT NULL
            """,
            connection))
            Assert.True((bool)(await command.ExecuteScalarAsync())!);

        var owner = new EnvironmentOwnerIdentity(
            "tenant-legacy", "project-legacy", "run-legacy", "environment-legacy");
        var operationId = Guid.NewGuid();
        var legacyFingerprint = new string('a', 64);
        await using (var connection = await dataSource.OpenConnectionAsync())
        await using (var command = new NpgsqlCommand(
            """
            INSERT INTO environment.owners
                (tenant_id, project_id, run_id, environment_id, lifecycle_generation, state, updated_at)
            VALUES
                (@tenant_id, @project_id, @run_id, @environment_id, 1, 'Active', @now);

            INSERT INTO environment.sandbox_leases
                (tenant_id, project_id, run_id, environment_id, lifecycle_generation,
                 resource_generation, provider_fencing_generation, current_fencing_generation,
                 operation_id, provision_idempotency_key, request_fingerprint, provider_id,
                 adapter_version, options_schema_version, options_revision, options_snapshot_json,
                 selection_snapshot_json, provider_request_json, provider_request_fingerprint,
                 lease_state, retirement_reason, retiring_issuer, retiring_actor_id,
                 retiring_membership_revision, release_idempotency_key, retirement_fingerprint,
                 is_current, created_at, updated_at, lease_revision, lease_expires_at)
            VALUES
                (@tenant_id, @project_id, @run_id, @environment_id, 1,
                 1, 1, 2, @operation_id, 'legacy-provision', @request_fingerprint,
                 'agent-sandbox', '1.0.0', 1, 'legacy-options', '{}'::jsonb, '{}'::jsonb,
                 '{}'::jsonb, @provider_request_fingerprint, 'Released', 'AuthorizedAbandon',
                 'https://projects.example', 'legacy-actor', 1, 'legacy-release',
                 @request_fingerprint, FALSE, @now, @now, 1, NULL)
            """,
            connection))
        {
            command.Parameters.AddWithValue("tenant_id", owner.TenantId);
            command.Parameters.AddWithValue("project_id", owner.ProjectId);
            command.Parameters.AddWithValue("run_id", owner.RunId);
            command.Parameters.AddWithValue("environment_id", owner.EnvironmentId);
            command.Parameters.AddWithValue("operation_id", operationId);
            command.Parameters.AddWithValue("request_fingerprint", new string('b', 64));
            command.Parameters.AddWithValue("provider_request_fingerprint", legacyFingerprint);
            command.Parameters.AddWithValue("now", DateTimeOffset.UtcNow);
            Assert.Equal(2, await command.ExecuteNonQueryAsync());
        }

        await EnvironmentMigrator.MigrateAsync(dataSource, options);
        await using (var connection = await dataSource.OpenConnectionAsync())
        await using (var command = new NpgsqlCommand(
            """
            SELECT to_regclass('environment.sandbox_provider_attempts') IS NOT NULL
               AND EXISTS (
                   SELECT 1 FROM information_schema.columns
                   WHERE table_schema = 'environment'
                     AND table_name = 'sandbox_late_resource_cleanups'
                     AND column_name = 'provision_attempt_id')
               AND EXISTS (
                   SELECT 1 FROM information_schema.columns
                   WHERE table_schema = 'environment'
                     AND table_name = 'sandbox_late_resource_cleanups'
                     AND column_name = 'release_attempt_id')
            """,
            connection))
            Assert.True((bool)(await command.ExecuteScalarAsync())!);

        var fence = new EnvironmentGenerationFence(owner, 1);
        var attempts = await new EnvironmentSandboxLeaseStore(dataSource, TimeProvider.System)
            .GetProviderAttemptsAsync(fence, operationId, CancellationToken.None);
        var legacyAttempt = Assert.Single(attempts);
        Assert.Equal(SandboxProviderAttemptState.LegacyUnknown, legacyAttempt.State);
        Assert.Equal(SandboxProviderEffectKind.LegacyUnknown, legacyAttempt.Request.EffectKind);
        var releaseBlocked = await Assert.ThrowsAsync<EnvironmentLifecycleException>(() =>
            new EnvironmentLifecycleStore(dataSource, TimeProvider.System).TransitionAsync(
                new EnvironmentLifecycleTransitionRequest(
                    owner, 1, EnvironmentLifecycleState.Released, "legacy-release"),
                CancellationToken.None));
        Assert.Equal("environment_resources_not_released", releaseBlocked.Code);
    }

    [Fact]
    public async Task PartialReleaseCannotPassAnUnresolvedProvisionAttempt()
    {
        var owner = NewOwner();
        var lifecycle = new EnvironmentLifecycleStore(fixture.DataSource, TimeProvider.System);
        var fence = await RegisterAsync(lifecycle, owner);
        var store = new EnvironmentSandboxLeaseStore(fixture.DataSource, TimeProvider.System);
        var reservation = await store.ReserveProvisionAsync(
            fence, "provision-partial", Intent(), CancellationToken.None);
        _ = await SandboxLeaseProviderAttemptTestSupport.BeginProvisionAttemptAsync(
            store, reservation.Lease, CancellationToken.None);
        var retiring = await store.BeginRetirementAsync(
            fence,
            reservation.Lease.ResourceGeneration,
            reservation.Lease.ProviderFencingGeneration,
            SandboxRetirementReason.AuthorizedAbandon,
            "abandon-partial",
            new SandboxRetirementAuthorization("https://projects.example", "actor-1", 1),
            terminalEvidence: null,
            CancellationToken.None);
        var planned = SandboxResourceIdentity.CreatePlannedReference(
            retiring.ProvisionIntent.ProviderId,
            retiring.ProvisionIntent.OptionsRevision,
            fence,
            retiring.ResourceGeneration,
            retiring.ProviderFencingGeneration,
            retiring.OperationId);
        _ = SandboxResourceIdentity.CreatePlannedReference(
            retiring.ProvisionIntent.ProviderId,
            retiring.ProvisionIntent.OptionsRevision,
            fence,
            retiring.ResourceGeneration,
            retiring.ProviderFencingGeneration,
            retiring.OperationId);
        var blocked = await Assert.ThrowsAsync<EnvironmentLifecycleException>(() =>
            store.BeginProviderAttemptAsync(
                SandboxProviderAttemptRequest.ForPartialRelease(retiring),
                CancellationToken.None));
        Assert.Equal("sandbox_provider_attempt_unresolved", blocked.Code);
    }

    [Fact]
    public async Task ProvisionRequestIsWriteOnceAndAnAbandonReplayReturnsTheDurableRelease()
    {
        var owner = NewOwner();
        var lifecycle = new EnvironmentLifecycleStore(fixture.DataSource, TimeProvider.System);
        var fence = await RegisterAsync(lifecycle, owner);
        var store = new EnvironmentSandboxLeaseStore(fixture.DataSource, TimeProvider.System);
        var reservation = await store.ReserveProvisionAsync(fence, "provision-1", Intent(), CancellationToken.None);
        var firstRequest = Json("{\"contractVersion\":1,\"mountPath\":\"/workspace/data\"}");
        var saved = await store.SaveProviderRequestAsync(
            reservation.Lease.OperationId, fence, firstRequest, CancellationToken.None);
        var replay = await store.SaveProviderRequestAsync(
            reservation.Lease.OperationId, fence, firstRequest, CancellationToken.None);
        Assert.Equal(saved.ProviderRequestFingerprint, replay.ProviderRequestFingerprint);

        var conflict = await Assert.ThrowsAsync<EnvironmentLifecycleException>(() =>
            store.SaveProviderRequestAsync(
                reservation.Lease.OperationId,
                fence,
                Json("{\"contractVersion\":1,\"mountPath\":\"/workspace/other\"}"),
                CancellationToken.None));
        Assert.Equal("sandbox_provider_request_conflict", conflict.Code);

        var provisioned = Provisioned(reservation.Lease.ResourceGeneration);
        var active = await SandboxLeaseProviderAttemptTestSupport.CompleteProvisionAsync(
            store,
            reservation.Lease.OperationId, fence, provisioned, effectMayHaveApplied: true, CancellationToken.None);
        var authorization = new SandboxRetirementAuthorization("https://projects.example", "actor-1", 4);
        var retiring = await store.BeginRetirementAsync(
            fence,
            active.ResourceGeneration,
            active.ProviderFencingGeneration,
            SandboxRetirementReason.AuthorizedAbandon,
            "abandon-1",
            authorization,
            terminalEvidence: null,
            CancellationToken.None);
        var released = await SandboxLeaseProviderAttemptTestSupport.CompleteReleaseAsync(
            store,
            retiring,
            new SandboxReleaseReceipt(
                provisioned.Resource,
                "abandon-1",
                SandboxReleaseDisposition.Released),
            CancellationToken.None);
        var retirementReplay = await store.BeginRetirementAsync(
            fence,
            released.ResourceGeneration,
            released.ProviderFencingGeneration,
            SandboxRetirementReason.AuthorizedAbandon,
            "abandon-1",
            authorization,
            terminalEvidence: null,
            CancellationToken.None);
        Assert.Equal(SandboxLeaseState.Released, retirementReplay.State);
        Assert.False(retirementReplay.IsCurrent);
    }

    [Fact]
    public async Task UnknownReleaseDetachAndCompleteRejectConcurrentLateCleanupUnderOwnerLock()
    {
        var time = new MutableTimeProvider(new DateTimeOffset(2026, 10, 6, 12, 0, 0, TimeSpan.Zero));
        var owner = NewOwner();
        var lifecycle = new EnvironmentLifecycleStore(fixture.DataSource, time);
        var fence = await RegisterAsync(lifecycle, owner);
        var store = new EnvironmentSandboxLeaseStore(fixture.DataSource, time);

        // Prepare an attached workspace volume at transition revision 4.
        var storage = new ProviderResourceRef(ProviderSeam.Storage, "azure-files-csi", "share-1", 1);
        var storageBinding = new WorkspaceVolumeProviderBindingSnapshot(
            storage.ProviderId, "1.0.0", 1, "storage-1", Json("{}"), Json("{}"));
        var specification = Json("{\"projectId\":\"" + owner.ProjectId + "\",\"volumeId\":\"workspace-1\",\"consistency\":\"Strict\"}");
        await lifecycle.CreateWorkspaceVolumeAsync(fence, "workspace-1", specification, "vol-create-1", CancellationToken.None);
        var provRes = await lifecycle.ReserveWorkspaceVolumeProvisionAsync(
            fence, "workspace-1", 1, 0, 0, "vol-prov-1", CancellationToken.None);
        var provDone = await lifecycle.CompleteWorkspaceVolumeProvisionAsync(
            provRes.OperationId, fence, true, storage, storageBinding, true, CancellationToken.None);
        var bindRes = await lifecycle.ReserveWorkspaceVolumeBindAsync(
            fence, "workspace-1", provDone.TargetTransitionRevision, storage.Generation, 0, "vol-bind-1", CancellationToken.None);
        var bindDone = await lifecycle.CompleteWorkspaceVolumeBindAsync(
            bindRes.OperationId, fence, true, storage, true, CancellationToken.None);
        var attachRes = await lifecycle.ReserveWorkspaceVolumeAttachAsync(
            fence, "workspace-1", bindDone.TargetTransitionRevision, storage.Generation, 0, "vol-attach-1", CancellationToken.None);
        var attachDone = await lifecycle.CompleteWorkspaceVolumeAttachAsync(
            attachRes.OperationId, fence, true, storage, true, CancellationToken.None);

        // Provision a Sandbox lease, begin retirement, and record an Unknown ForRelease attempt.
        var reservation = await store.ReserveProvisionAsync(fence, "provision-1", Intent(), CancellationToken.None);
        var provisionAttempt = await SandboxLeaseProviderAttemptTestSupport.BeginProvisionAttemptAsync(
            store, reservation.Lease, CancellationToken.None);
        var provisioned = Provisioned(reservation.Lease.ResourceGeneration);
        _ = await SandboxLeaseProviderAttemptTestSupport.CompleteProvisionAsync(
            store, reservation.Lease.OperationId, fence, provisioned, true, CancellationToken.None,
            provisionAttempt.AttemptId);
        var retiring = await store.BeginRetirementAsync(
            fence, reservation.Lease.ResourceGeneration, reservation.Lease.ProviderFencingGeneration,
            SandboxRetirementReason.AuthorizedAbandon, "abandon-1",
            new SandboxRetirementAuthorization("https://projects.example", "actor-1", 1),
            terminalEvidence: null, CancellationToken.None);
        var releaseAttemptRequest = SandboxProviderAttemptRequest.ForRelease(retiring, retiring.ProvisionedResource!);
        var releaseAttempt = await store.BeginProviderAttemptAsync(releaseAttemptRequest, CancellationToken.None);
        var unknownAttempt = await store.RecordProviderAttemptOutcomeAsync(
            releaseAttempt.Attempt.AttemptId, fence,
            Json("{\"errorCode\":\"provider_result_unknown\",\"effectMayHaveApplied\":true}"),
            effectMayHaveApplied: true, failureCode: "provider_result_unknown", CancellationToken.None);
        Assert.Equal(SandboxProviderAttemptState.Unknown, unknownAttempt.State);

        var guard = new SandboxReleaseDetachGuard(
            retiring.OperationId,
            retiring.ResourceGeneration,
            retiring.ProviderFencingGeneration,
            retiring.CurrentFencingGeneration,
            unknownAttempt.AttemptId,
            releaseAttemptRequest.RequestFingerprint);

        // Insert a pending late-resource cleanup record to simulate concurrent late arrival.
        await using (var conn = await fixture.DataSource.OpenConnectionAsync(CancellationToken.None))
        await using (var cmd = new Npgsql.NpgsqlCommand("""
            INSERT INTO "environment"."sandbox_late_resource_cleanups"
                (tenant_id, project_id, run_id, environment_id, resource_generation,
                 provider_resource_fingerprint, resource_json, release_idempotency_key,
                 provision_attempt_id, created_at, updated_at)
            VALUES
                (@t, @p, @r, @e, @rg, @fp, @rj::jsonb, 'late-1', @pa, @now, @now)
            """, conn))
        {
            cmd.Parameters.AddWithValue("t", owner.TenantId);
            cmd.Parameters.AddWithValue("p", owner.ProjectId);
            cmd.Parameters.AddWithValue("r", owner.RunId);
            cmd.Parameters.AddWithValue("e", owner.EnvironmentId);
            cmd.Parameters.AddWithValue("rg", retiring.ResourceGeneration);
            cmd.Parameters.AddWithValue("fp", SandboxProviderAttemptRequest.Fingerprint("late-res"));
            cmd.Parameters.AddWithValue("rj", JsonSerializer.Serialize(provisioned, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
            cmd.Parameters.AddWithValue("pa", provisionAttempt.AttemptId);
            cmd.Parameters.AddWithValue("now", time.GetUtcNow());
            await cmd.ExecuteNonQueryAsync(CancellationToken.None);
        }

        // 1. ReserveWorkspaceVolumeDetachAsync with guard rejects under owner lock.
        var reserveBlocked = await Assert.ThrowsAsync<EnvironmentLifecycleException>(() =>
            lifecycle.ReserveWorkspaceVolumeDetachAsync(
                fence, "workspace-1", attachDone.TargetTransitionRevision, 1, 0, "detach-1", guard, CancellationToken.None));
        Assert.Equal("sandbox_late_cleanup_pending", reserveBlocked.Code);

        // 2. Clear late cleanup, reserve detach, re-insert late cleanup, then CompleteWorkspaceVolumeDetachAsync rejects.
        await using (var conn = await fixture.DataSource.OpenConnectionAsync(CancellationToken.None))
        await using (var del = new Npgsql.NpgsqlCommand("""
            DELETE FROM "environment"."sandbox_late_resource_cleanups"
            WHERE tenant_id = @t AND project_id = @p AND run_id = @r AND environment_id = @e
            """, conn))
        {
            del.Parameters.AddWithValue("t", owner.TenantId);
            del.Parameters.AddWithValue("p", owner.ProjectId);
            del.Parameters.AddWithValue("r", owner.RunId);
            del.Parameters.AddWithValue("e", owner.EnvironmentId);
            await del.ExecuteNonQueryAsync(CancellationToken.None);
        }

        var detachReservation = await lifecycle.ReserveWorkspaceVolumeDetachAsync(
            fence, "workspace-1", attachDone.TargetTransitionRevision, 1, 0, "detach-1", guard, CancellationToken.None);

        await using (var conn = await fixture.DataSource.OpenConnectionAsync(CancellationToken.None))
        await using (var cmd = new Npgsql.NpgsqlCommand("""
            INSERT INTO "environment"."sandbox_late_resource_cleanups"
                (tenant_id, project_id, run_id, environment_id, resource_generation,
                 provider_resource_fingerprint, resource_json, release_idempotency_key,
                 provision_attempt_id, created_at, updated_at)
            VALUES
                (@t, @p, @r, @e, @rg, @fp, @rj::jsonb, 'late-2', @pa, @now, @now)
            """, conn))
        {
            cmd.Parameters.AddWithValue("t", owner.TenantId);
            cmd.Parameters.AddWithValue("p", owner.ProjectId);
            cmd.Parameters.AddWithValue("r", owner.RunId);
            cmd.Parameters.AddWithValue("e", owner.EnvironmentId);
            cmd.Parameters.AddWithValue("rg", retiring.ResourceGeneration);
            cmd.Parameters.AddWithValue("fp", SandboxProviderAttemptRequest.Fingerprint("late-res-2"));
            cmd.Parameters.AddWithValue("rj", JsonSerializer.Serialize(provisioned, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
            cmd.Parameters.AddWithValue("pa", provisionAttempt.AttemptId);
            cmd.Parameters.AddWithValue("now", time.GetUtcNow());
            await cmd.ExecuteNonQueryAsync(CancellationToken.None);
        }

        var completeDetachBlocked = await Assert.ThrowsAsync<EnvironmentLifecycleException>(() =>
            lifecycle.CompleteWorkspaceVolumeDetachAsync(
                detachReservation.OperationId, fence, true, storage, true, guard, CancellationToken.None));
        Assert.Equal("sandbox_late_cleanup_pending", completeDetachBlocked.Code);
        var volumeAfter = await lifecycle.GetWorkspaceVolumeAsync(fence, "workspace-1", CancellationToken.None);
        Assert.Equal(EnvironmentWorkspaceVolumeState.Attached, volumeAfter!.Phase);

        // 3. CompleteReleaseAsync rejects under owner lock and leaves lease Releasing + attempt Unknown.
        var releaseBlocked = await Assert.ThrowsAsync<EnvironmentLifecycleException>(() =>
            store.CompleteReleaseAsync(
                retiring.OperationId,
                fence,
                retiring.ProviderFencingGeneration,
                new SandboxReleaseReceipt(provisioned.Resource, "abandon-1", SandboxReleaseDisposition.KnownOwnedAbsent),
                CancellationToken.None,
                providerAttemptId: unknownAttempt.AttemptId));
        Assert.Equal("sandbox_late_cleanup_pending", releaseBlocked.Code);
        Assert.Equal(SandboxLeaseState.Releasing, (await store.GetCurrentAsync(fence, CancellationToken.None))!.State);
        var attemptsAfter = await store.GetProviderAttemptsAsync(fence, retiring.OperationId, CancellationToken.None);
        Assert.Equal(SandboxProviderAttemptState.Unknown, attemptsAfter.Single(a => a.AttemptId == unknownAttempt.AttemptId).State);
    }

    private static async Task<EnvironmentGenerationFence> RegisterAsync(
        EnvironmentLifecycleStore lifecycle,
        EnvironmentOwnerIdentity owner)
    {
        var result = await lifecycle.TransitionAsync(
            new EnvironmentLifecycleTransitionRequest(
                owner, 0, EnvironmentLifecycleState.Active, "register"),
            CancellationToken.None);
        return result.Snapshot.Fence;
    }

    private static SandboxLeaseProvisionIntent Intent() =>
        new(
            "agent-sandbox",
            "1.0.0",
            1,
            "options-1",
            Json("{\"image\":\"agenthost:1\",\"namespace\":\"sandbox-system\"}"),
            Json("{\"projectRevision\":2,\"runRevision\":3}"),
            Json("{\"workspaceVolumeId\":\"workspace-1\"}"));

    private static SandboxProvisionedResource Provisioned(long generation)
    {
        var resource = new ProviderResourceRef(
            ProviderSeam.Sandbox,
            "agent-sandbox",
            "claim-uid-1",
            generation);
        var binding = new SandboxProviderBindingSnapshot(
            "agent-sandbox",
            "1.0.0",
            1,
            "options-1",
            Json("{\"image\":\"agenthost:1\",\"namespace\":\"sandbox-system\"}"),
            Json("{\"namespace\":\"sandbox-system\",\"claimName\":\"claim-1\"}"));
        return new SandboxProvisionedResource(
            resource,
            new SandboxEndpointReference(Guid.NewGuid()),
            new SandboxPlacementReference("cluster-1"),
            ImmutableHashSet.Create(
                StringComparer.Ordinal,
                SandboxCapabilities.VmIsolation,
                SandboxCapabilities.WorkspacePersistentVolumeClaim),
            [new SandboxStartupPhaseObservation(
                SandboxStartupPhase.Started,
                1,
                new DateTimeOffset(2026, 10, 6, 12, 0, 0, TimeSpan.Zero))],
            binding);
    }

    private static SandboxProvisionedResource SemanticDuplicate(SandboxProvisionedResource resource) =>
        resource with
        {
            NegotiatedCapabilities = resource.NegotiatedCapabilities
                .ToImmutableHashSet(StringComparer.Ordinal),
            StartupPhases =
            [
                new SandboxStartupPhaseObservation(
                    SandboxStartupPhase.Started,
                    1,
                    new DateTimeOffset(2026, 10, 6, 12, 0, 0, TimeSpan.Zero))
            ],
            ProviderBinding = resource.ProviderBinding with
            {
                OptionsSnapshot = Json("{\"namespace\":\"sandbox-system\",\"image\":\"agenthost:1\"}"),
                ReleaseDescriptor = Json("{\"claimName\":\"claim-1\",\"namespace\":\"sandbox-system\"}")
            }
        };

    private static JsonElement Json(string value)
    {
        using var document = JsonDocument.Parse(value);
        return document.RootElement.Clone();
    }

    private static EnvironmentOwnerIdentity NewOwner()
    {
        var suffix = Guid.NewGuid().ToString("N");
        return new("tenant-" + suffix, "project-" + suffix, "run-" + suffix, "environment-" + suffix);
    }

    private sealed class MutableTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        private DateTimeOffset _utcNow = utcNow;

        public override DateTimeOffset GetUtcNow() => _utcNow;

        public void Advance(TimeSpan duration) => _utcNow += duration;
    }
}
