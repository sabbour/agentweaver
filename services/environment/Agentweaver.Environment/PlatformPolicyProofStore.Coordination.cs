using System.Collections.Immutable;
using System.Data;
using Agentweaver.Abstractions;
using Npgsql;
using NpgsqlTypes;

namespace Agentweaver.Environment;

public sealed record PlatformPolicyFreezeTargetInput(
    string TargetId,
    string PhysicalTarget,
    string Namespace,
    string NamespaceUid,
    long SealEpoch,
    string GuardDigest,
    string ProfileDigest,
    string ObjectUid,
    string ResourceVersion,
    long ObservedGeneration,
    long ObservedSourceEpoch,
    string IdempotencyKey,
    PlatformEgressPolicy PolicyTemplate,
    PlatformPolicyClusterAttestation Attestation,
    string PinnedGuardPublicKeyPem);

public sealed record PlatformPolicyFreezeRequest(
    Guid FreezeId,
    Guid PreparationId,
    long RegistryRevision,
    string PolicyId,
    long NextRevision,
    string ArtifactHash,
    ImmutableArray<PlatformPolicyFreezeTargetInput> Targets);

public sealed record PlatformPolicyFrozenClaim(
    Guid ClaimId,
    Guid FreezeId,
    string TargetId,
    string PhysicalTarget,
    string NamespaceUid,
    Guid ReservationId,
    Guid? HoldId,
    long SealEpoch,
    string GuardDigest,
    string ProfileDigest,
    PlatformEgressApplyReservation Reservation);

public sealed record PlatformPolicyFreezeState(
    Guid FreezeId,
    Guid PreparationId,
    long RegistryRevision,
    long SourceEpoch,
    string PolicyId,
    long NextRevision,
    string ArtifactHash,
    string State,
    long CoordinationGeneration,
    ImmutableArray<PlatformPolicyFrozenClaim> Claims,
    bool Replayed);

public sealed record PlatformPolicyAbortHandoffRecord(
    Guid HandoffId,
    Guid FreezeId,
    string TargetId,
    string PhysicalTarget,
    string Namespace,
    string NamespaceUid,
    long SealEpoch,
    string GuardDigest,
    string ProfileDigest,
    Guid ReservationId,
    string ObjectUid,
    string SavedResourceVersion,
    string PreWriteDigest,
    string ExpectedOldWriteReadbackDigest,
    string HandoffMarkerValue,
    long AbortGeneration,
    string State,
    string? ObservedResourceVersion,
    string? Outcome);

public sealed record PlatformPolicyPinnedPayloadDigests(
    string PreWriteDigest,
    string ExpectedRequestDigest,
    string ExpectedOldWriteReadbackDigest);

public sealed record PlatformPolicyEnrolledTarget(
    string TargetId,
    string PhysicalTarget,
    string Namespace,
    string NamespaceUid,
    string ClusterId,
    string GuardDigest,
    long SealEpoch,
    string ProfileDigest,
    string PinnedGuardPublicKeyPem,
    long RegistryRevision,
    string AuthenticatedPrincipal,
    string ActorLabel,
    DateTimeOffset EnrolledAt);

[System.Text.Json.Serialization.JsonUnmappedMemberHandling(
    System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow)]
public sealed record PlatformPolicyTargetEnrollmentOperationInput
{
    public required string TargetId { get; init; }
    public required string PhysicalTarget { get; init; }
    public required string Namespace { get; init; }
    [System.Text.Json.Serialization.JsonRequired]
    public required long ExpectedRegistryRevision { get; init; }
    public required long SealEpoch { get; init; }
    public required string GuardDigest { get; init; }
    public required string ProfileDigest { get; init; }
    public required PlatformPolicyClusterAttestation Attestation { get; init; }
    public required string ActorLabel { get; init; }
}

public sealed record PlatformPolicyTargetEnrollmentRequest(
    string TargetId,
    string PhysicalTarget,
    string Namespace,
    string NamespaceUid,
    string InstalledClusterId,
    long ExpectedRegistryRevision,
    long SealEpoch,
    string GuardDigest,
    string ProfileDigest,
    PlatformPolicyClusterAttestation Attestation,
    string PinnedGuardPublicKeyPem,
    string AuthenticatedPrincipal,
    string ActorLabel);

[System.Text.Json.Serialization.JsonUnmappedMemberHandling(
    System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow)]
public sealed record PlatformPolicyTargetWithdrawalOperationInput(
    string TargetId,
    long ExpectedRegistryRevision,
    string ActorLabel);

public sealed record PlatformPolicyTargetWithdrawalRequest(
    string TargetId,
    long ExpectedRegistryRevision,
    string AuthenticatedPrincipal,
    string ActorLabel);

public sealed record PlatformPolicyEnrolledFreezeRequest(
    Guid FreezeId,
    Guid PreparationId,
    long ExpectedRegistryRevision,
    string PolicyId,
    long NextRevision,
    string ArtifactHash,
    string ObjectUid,
    string ResourceVersion,
    long ObservedGeneration,
    long ObservedSourceEpoch,
    string IdempotencyKey,
    PlatformEgressPolicy PolicyTemplate,
    PlatformPolicyClusterAttestation Attestation);

public sealed partial class PlatformPolicyProofStore
{
    public async Task<PlatformPolicyFreezeState> FreezeOperationAsync(
        PlatformPolicyFreezeRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.FreezeId == Guid.Empty || request.PreparationId == Guid.Empty ||
            request.RegistryRevision <= 0 || request.NextRevision <= 0 ||
            string.IsNullOrWhiteSpace(request.PolicyId) || !IsSha256(request.ArtifactHash) ||
            request.Targets.IsDefaultOrEmpty)
            throw new PlatformPolicyProofException("policy_fence_unavailable", "The freeze request is incomplete.");
        foreach (var target in request.Targets)
        {
            var frozen = new PlatformPolicyProofFrozenTarget(
                Guid.NewGuid(),
                target.TargetId,
                target.PhysicalTarget,
                target.Namespace,
                target.NamespaceUid,
                target.SealEpoch,
                target.GuardDigest,
                target.ProfileDigest);
            PlatformPolicyClusterAttestationVerifier.Verify(
                target.Attestation, target.PinnedGuardPublicKeyPem, frozen);
        }

        try
        {
            return await FreezeOperationCoreAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (PostgresException exception) when (
            exception.SqlState is PostgresErrorCodes.UniqueViolation or PostgresErrorCodes.CheckViolation)
        {
            throw new PlatformPolicyProofException(
                "policy_fence_conflict", "Another active policy freeze or claim conflicts with this target.");
        }
        catch (NpgsqlException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new PlatformPolicyProofException("policy_fence_unavailable", "The policy fence store is unavailable.");
        }
    }

    private async Task<PlatformPolicyFreezeState> FreezeOperationCoreAsync(
        PlatformPolicyFreezeRequest request,
        CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(
            IsolationLevel.ReadCommitted, cancellationToken).ConfigureAwait(false);

        await LockCoordinationRowAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
        return await FreezeOperationInTransactionAsync(connection, transaction, request, cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task<PlatformPolicyFreezeState> FreezeOperationInTransactionAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        PlatformPolicyFreezeRequest request,
        CancellationToken cancellationToken)
    {
        var orderedTargets = request.Targets
            .OrderBy(t => t.TargetId, StringComparer.Ordinal)
            .ToArray();
        if (orderedTargets.Select(t => t.TargetId).Distinct(StringComparer.Ordinal).Count() != orderedTargets.Length)
            throw new PlatformPolicyProofException("policy_fence_conflict", "Duplicate target IDs in freeze request.");

        await using (var pendingHandoff = new NpgsqlCommand(
            "SELECT 1 FROM environment.platform_policy_abort_handoffs WHERE state = 'Pending' LIMIT 1",
            connection, transaction))
        {
            if (await pendingHandoff.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not null)
                throw new PlatformPolicyProofException(
                    "policy_fence_conflict", "A pending abort handoff blocks replacement freeze.");
        }

        var existingFreeze = await ReadFreezeByPreparationAsync(
            connection, transaction, request.PreparationId, cancellationToken).ConfigureAwait(false);
        if (existingFreeze is not null)
        {
            if (existingFreeze.State != "Active")
                throw new PlatformPolicyProofException(
                    "policy_fence_conflict", $"The preparation is already terminal ({existingFreeze.State}).");
            if (existingFreeze.RegistryRevision != request.RegistryRevision ||
                existingFreeze.PolicyId != request.PolicyId ||
                existingFreeze.NextRevision != request.NextRevision ||
                existingFreeze.ArtifactHash != request.ArtifactHash)
                throw new PlatformPolicyProofException(
                    "policy_fence_conflict", "The preparation freeze pins do not match.");

            var existingClaims = await ReadClaimsForFreezeAsync(
                connection, transaction, existingFreeze.FreezeId, cancellationToken).ConfigureAwait(false);
            var orderedClaims = existingClaims
                .OrderBy(c => c.TargetId, StringComparer.Ordinal)
                .ToArray();
            if (orderedClaims.Length != orderedTargets.Length)
                throw new PlatformPolicyProofException(
                    "policy_fence_conflict", "The preparation freeze target count does not match.");
            for (var i = 0; i < orderedTargets.Length; i++)
            {
                var claim = orderedClaims[i];
                var target = orderedTargets[i];
                if (!string.Equals(claim.TargetId, target.TargetId, StringComparison.Ordinal) ||
                    !string.Equals(claim.PhysicalTarget, target.PhysicalTarget, StringComparison.Ordinal) ||
                    !string.Equals(claim.NamespaceUid, target.NamespaceUid, StringComparison.Ordinal) ||
                    claim.SealEpoch != target.SealEpoch ||
                    !string.Equals(claim.GuardDigest, target.GuardDigest, StringComparison.Ordinal) ||
                    !string.Equals(claim.ProfileDigest, target.ProfileDigest, StringComparison.Ordinal) ||
                    !string.Equals(claim.Reservation.ObjectUid, target.ObjectUid, StringComparison.Ordinal) ||
                    !string.Equals(claim.Reservation.ResourceVersion, target.ResourceVersion, StringComparison.Ordinal) ||
                    !string.Equals(claim.Reservation.IdempotencyKey, target.IdempotencyKey, StringComparison.Ordinal) ||
                    claim.Reservation.Policy.Mode != target.PolicyTemplate.Mode ||
                    !string.Equals(claim.Reservation.Policy.SourceHash, request.ArtifactHash, StringComparison.Ordinal) ||
                    !claim.Reservation.Policy.Destinations.SequenceEqual(target.PolicyTemplate.Destinations))
                {
                    throw new PlatformPolicyProofException(
                        "policy_fence_conflict", "The preparation freeze target or reservation pins do not match.");
                }
            }

            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return existingFreeze with { Claims = existingClaims, Replayed = true };
        }

        await using (var activeFreezeCheck = new NpgsqlCommand(
            "SELECT 1 FROM environment.platform_policy_freezes WHERE state = 'Active' LIMIT 1",
            connection, transaction))
        {
            if (await activeFreezeCheck.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not null)
                throw new PlatformPolicyProofException(
                    "policy_fence_conflict", "Another platform policy freeze is currently active.");
        }

        long coordGen;
        long epochHwm;
        await using (var coordCmd = new NpgsqlCommand(
            "SELECT coordination_generation, epoch_high_water_mark FROM environment.platform_policy_coordination WHERE singleton_id = true",
            connection, transaction))
        await using (var reader = await coordCmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                throw new PlatformPolicyProofException("policy_fence_unavailable", "Coordination row is missing.");
            coordGen = reader.GetInt64(0);
            epochHwm = reader.GetInt64(1);
        }

        long maxResEpoch;
        await using (var maxResCmd = new NpgsqlCommand(
            "SELECT COALESCE(MAX(source_epoch), 0) FROM environment.platform_policy_apply_reservations",
            connection, transaction))
        {
            maxResEpoch = Convert.ToInt64(await maxResCmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false));
        }

        var maxObservedEpoch = orderedTargets.Max(t => Math.Max(0L, t.ObservedSourceEpoch));
        long sourceEpoch;
        long nextCoordGen;
        try
        {
            sourceEpoch = checked(Math.Max(Math.Max(epochHwm, maxResEpoch), maxObservedEpoch) + 1L);
            nextCoordGen = checked(coordGen + 1L);
        }
        catch (OverflowException)
        {
            throw new PlatformPolicyProofException("policy_fence_conflict", "Platform policy epoch or generation overflowed.");
        }

        var now = timeProvider.GetUtcNow();
        await using (var updateCoord = new NpgsqlCommand(
            """
            UPDATE environment.platform_policy_coordination
            SET epoch_high_water_mark = @epoch,
                coordination_generation = @coord_gen,
                updated_at = @now
            WHERE singleton_id = true AND coordination_generation = @expected_gen
            """,
            connection, transaction))
        {
            updateCoord.Parameters.AddWithValue("epoch", NpgsqlDbType.Bigint, sourceEpoch);
            updateCoord.Parameters.AddWithValue("coord_gen", NpgsqlDbType.Bigint, nextCoordGen);
            updateCoord.Parameters.AddWithValue("now", NpgsqlDbType.TimestampTz, now);
            updateCoord.Parameters.AddWithValue("expected_gen", NpgsqlDbType.Bigint, coordGen);
            if (await updateCoord.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) != 1)
                throw new PlatformPolicyProofException("policy_fence_conflict", "Coordination state changed concurrently.");
        }

        await using (var insertFreeze = new NpgsqlCommand(
            """
            INSERT INTO environment.platform_policy_freezes
                (freeze_id, preparation_id, registry_revision, source_epoch, policy_id,
                 next_revision, artifact_hash, state, coordination_generation, created_at)
            VALUES
                (@freeze_id, @preparation_id, @registry_revision, @source_epoch, @policy_id,
                 @next_revision, @artifact_hash, 'Active', @coord_gen, @created_at)
            """,
            connection, transaction))
        {
            insertFreeze.Parameters.AddWithValue("freeze_id", NpgsqlDbType.Uuid, request.FreezeId);
            insertFreeze.Parameters.AddWithValue("preparation_id", NpgsqlDbType.Uuid, request.PreparationId);
            insertFreeze.Parameters.AddWithValue("registry_revision", NpgsqlDbType.Bigint, request.RegistryRevision);
            insertFreeze.Parameters.AddWithValue("source_epoch", NpgsqlDbType.Bigint, sourceEpoch);
            insertFreeze.Parameters.AddWithValue("policy_id", NpgsqlDbType.Text, request.PolicyId);
            insertFreeze.Parameters.AddWithValue("next_revision", NpgsqlDbType.Bigint, request.NextRevision);
            insertFreeze.Parameters.AddWithValue("artifact_hash", NpgsqlDbType.Text, request.ArtifactHash);
            insertFreeze.Parameters.AddWithValue("coord_gen", NpgsqlDbType.Bigint, nextCoordGen);
            insertFreeze.Parameters.AddWithValue("created_at", NpgsqlDbType.TimestampTz, now);
            await insertFreeze.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        var reservationStore = new PlatformEgressApplyReservationStore(dataSource, timeProvider);
        var claims = ImmutableArray.CreateBuilder<PlatformPolicyFrozenClaim>(orderedTargets.Length);
        foreach (var target in orderedTargets)
        {
            await LockTargetAsync(connection, transaction, target.TargetId, cancellationToken).ConfigureAwait(false);

            long genHwm = 0;
            await using (var hwmCmd = new NpgsqlCommand(
                """
                SELECT generation_high_water_mark
                FROM environment.platform_policy_target_generations
                WHERE physical_target = @physical_target AND namespace_uid = @namespace_uid
                FOR UPDATE
                """,
                connection, transaction))
            {
                hwmCmd.Parameters.AddWithValue("physical_target", NpgsqlDbType.Text, target.PhysicalTarget);
                hwmCmd.Parameters.AddWithValue("namespace_uid", NpgsqlDbType.Text, target.NamespaceUid);
                var scalar = await hwmCmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
                if (scalar is not null)
                    genHwm = Convert.ToInt64(scalar);
            }

            long maxTargetResGen;
            await using (var resGenCmd = new NpgsqlCommand(
                "SELECT COALESCE(MAX(generation), 0) FROM environment.platform_policy_apply_reservations WHERE target_id = @target_id",
                connection, transaction))
            {
                resGenCmd.Parameters.AddWithValue("target_id", NpgsqlDbType.Text, target.TargetId);
                maxTargetResGen = Convert.ToInt64(await resGenCmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false));
            }

            long generation;
            try
            {
                generation = checked(Math.Max(Math.Max(genHwm, maxTargetResGen), Math.Max(0L, target.ObservedGeneration)) + 1L);
            }
            catch (OverflowException)
            {
                throw new PlatformPolicyProofException("policy_fence_conflict", "Target generation overflowed.");
            }

            await using (var upsertHwm = new NpgsqlCommand(
                """
                INSERT INTO environment.platform_policy_target_generations
                    (physical_target, namespace_uid, generation_high_water_mark)
                VALUES (@physical_target, @namespace_uid, @hwm)
                ON CONFLICT (physical_target, namespace_uid)
                DO UPDATE SET generation_high_water_mark = GREATEST(
                    environment.platform_policy_target_generations.generation_high_water_mark,
                    EXCLUDED.generation_high_water_mark)
                """,
                connection, transaction))
            {
                upsertHwm.Parameters.AddWithValue("physical_target", NpgsqlDbType.Text, target.PhysicalTarget);
                upsertHwm.Parameters.AddWithValue("namespace_uid", NpgsqlDbType.Text, target.NamespaceUid);
                upsertHwm.Parameters.AddWithValue("hwm", NpgsqlDbType.Bigint, generation);
                await upsertHwm.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            var policy = PlatformEgressPolicy.Create(
                generation,
                target.PolicyTemplate.Mode,
                target.PolicyTemplate.Destinations,
                request.ArtifactHash);

            var reservation = await PlatformEgressApplyReservationStore.ReserveInTransactionAsync(
                connection,
                transaction,
                new PlatformEgressApplyReservationRequest(
                    target.TargetId,
                    target.IdempotencyKey,
                    sourceEpoch,
                    request.NextRevision,
                    request.PolicyId,
                    target.ObjectUid,
                    target.ResourceVersion,
                    policy),
                now,
                cancellationToken).ConfigureAwait(false);

            var claimId = Guid.NewGuid();
            await using (var insertClaim = new NpgsqlCommand(
                """
                INSERT INTO environment.platform_policy_active_claims
                    (claim_id, freeze_id, target_id, physical_target, namespace_uid,
                     reservation_id, seal_epoch, guard_digest, profile_digest, created_at)
                VALUES
                    (@claim_id, @freeze_id, @target_id, @physical_target, @namespace_uid,
                     @reservation_id, @seal_epoch, @guard_digest, @profile_digest, @created_at)
                """,
                connection, transaction))
            {
                insertClaim.Parameters.AddWithValue("claim_id", NpgsqlDbType.Uuid, claimId);
                insertClaim.Parameters.AddWithValue("freeze_id", NpgsqlDbType.Uuid, request.FreezeId);
                insertClaim.Parameters.AddWithValue("target_id", NpgsqlDbType.Text, target.TargetId);
                insertClaim.Parameters.AddWithValue("physical_target", NpgsqlDbType.Text, target.PhysicalTarget);
                insertClaim.Parameters.AddWithValue("namespace_uid", NpgsqlDbType.Text, target.NamespaceUid);
                insertClaim.Parameters.AddWithValue("reservation_id", NpgsqlDbType.Uuid, reservation.ReservationId);
                insertClaim.Parameters.AddWithValue("seal_epoch", NpgsqlDbType.Bigint, target.SealEpoch);
                insertClaim.Parameters.AddWithValue("guard_digest", NpgsqlDbType.Text, target.GuardDigest);
                insertClaim.Parameters.AddWithValue("profile_digest", NpgsqlDbType.Text, target.ProfileDigest);
                insertClaim.Parameters.AddWithValue("created_at", NpgsqlDbType.TimestampTz, now);
                await insertClaim.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            claims.Add(new PlatformPolicyFrozenClaim(
                claimId,
                request.FreezeId,
                target.TargetId,
                target.PhysicalTarget,
                target.NamespaceUid,
                reservation.ReservationId,
                null,
                target.SealEpoch,
                target.GuardDigest,
                target.ProfileDigest,
                reservation));
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return new PlatformPolicyFreezeState(
            request.FreezeId,
            request.PreparationId,
            request.RegistryRevision,
            sourceEpoch,
            request.PolicyId,
            request.NextRevision,
            request.ArtifactHash,
            "Active",
            nextCoordGen,
            claims.MoveToImmutable(),
            false);
    }

    public async Task PinReservedPayloadAsync(
        Guid freezeId,
        string targetId,
        Guid holdId,
        string preWriteDigest,
        string expectedRequestDigest,
        string expectedOldWriteReadbackDigest,
        CancellationToken cancellationToken)
    {
        if (!IsSha256(preWriteDigest) || !IsSha256(expectedRequestDigest) || !IsSha256(expectedOldWriteReadbackDigest))
            throw new PlatformPolicyProofException("policy_readback_mismatch", "Pinned payload digests are malformed.");

        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(
            IsolationLevel.ReadCommitted, cancellationToken).ConfigureAwait(false);
        await LockCoordinationRowAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
        await LockTargetAsync(connection, transaction, targetId, cancellationToken).ConfigureAwait(false);

        await using var cmd = new NpgsqlCommand(
            """
            UPDATE environment.platform_policy_active_claims
            SET hold_id = COALESCE(hold_id, @hold_id),
                expected_pre_write_digest = COALESCE(expected_pre_write_digest, @pre_write_digest),
                expected_request_digest = COALESCE(expected_request_digest, @expected_request_digest),
                expected_old_write_readback_digest = COALESCE(expected_old_write_readback_digest, @expected_old_write_readback_digest)
            WHERE freeze_id = @freeze_id
              AND target_id = @target_id
              AND (hold_id IS NULL OR hold_id = @hold_id)
              AND (expected_pre_write_digest IS NULL OR expected_pre_write_digest = @pre_write_digest)
              AND (expected_request_digest IS NULL OR expected_request_digest = @expected_request_digest)
              AND (expected_old_write_readback_digest IS NULL OR expected_old_write_readback_digest = @expected_old_write_readback_digest)
            """,
            connection, transaction);
        cmd.Parameters.AddWithValue("freeze_id", NpgsqlDbType.Uuid, freezeId);
        cmd.Parameters.AddWithValue("target_id", NpgsqlDbType.Text, targetId);
        cmd.Parameters.AddWithValue("hold_id", NpgsqlDbType.Uuid, holdId);
        cmd.Parameters.AddWithValue("pre_write_digest", NpgsqlDbType.Text, preWriteDigest);
        cmd.Parameters.AddWithValue("expected_request_digest", NpgsqlDbType.Text, expectedRequestDigest);
        cmd.Parameters.AddWithValue("expected_old_write_readback_digest", NpgsqlDbType.Text, expectedOldWriteReadbackDigest);
        if (await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) != 1)
            throw new PlatformPolicyProofException(
                "policy_fence_conflict", "The active claim could not pin the reserved payload.");
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task PinReservedPayloadAsync(
        string targetId,
        Guid holdId,
        string preWriteDigest,
        string expectedRequestDigest,
        string expectedOldWriteReadbackDigest,
        CancellationToken cancellationToken)
    {
        if (!IsSha256(preWriteDigest) || !IsSha256(expectedRequestDigest) ||
            !IsSha256(expectedOldWriteReadbackDigest))
            throw new PlatformPolicyProofException(
                "policy_readback_mismatch", "Pinned payload digests are malformed.");
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(
            IsolationLevel.ReadCommitted, cancellationToken).ConfigureAwait(false);
        await LockCoordinationRowAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
        await LockTargetAsync(connection, transaction, targetId, cancellationToken).ConfigureAwait(false);
        await using (var legacyCheck = new NpgsqlCommand(
            """
            SELECT 1
            FROM environment.platform_policy_proof_holds h
            LEFT JOIN environment.platform_policy_freezes f
              ON f.preparation_id::text = h.preparation_id
            WHERE h.target_id = @target_id AND h.hold_id = @hold_id AND f.freeze_id IS NULL
            """,
            connection, transaction))
        {
            legacyCheck.Parameters.AddWithValue("target_id", NpgsqlDbType.Text, targetId);
            legacyCheck.Parameters.AddWithValue("hold_id", NpgsqlDbType.Uuid, holdId);
            if (await legacyCheck.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not null)
            {
                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                return;
            }
        }
        await using var command = new NpgsqlCommand(
            """
            UPDATE environment.platform_policy_active_claims
            SET expected_pre_write_digest = COALESCE(expected_pre_write_digest, @pre_write_digest),
                expected_request_digest = COALESCE(expected_request_digest, @expected_request_digest),
                expected_old_write_readback_digest =
                    COALESCE(expected_old_write_readback_digest, @expected_old_write_readback_digest)
            WHERE target_id = @target_id
              AND hold_id = @hold_id
              AND (expected_pre_write_digest IS NULL OR expected_pre_write_digest = @pre_write_digest)
              AND (expected_request_digest IS NULL OR expected_request_digest = @expected_request_digest)
              AND (expected_old_write_readback_digest IS NULL OR
                   expected_old_write_readback_digest = @expected_old_write_readback_digest)
            """,
            connection, transaction);
        command.Parameters.AddWithValue("target_id", NpgsqlDbType.Text, targetId);
        command.Parameters.AddWithValue("hold_id", NpgsqlDbType.Uuid, holdId);
        command.Parameters.AddWithValue("pre_write_digest", NpgsqlDbType.Text, preWriteDigest);
        command.Parameters.AddWithValue("expected_request_digest", NpgsqlDbType.Text, expectedRequestDigest);
        command.Parameters.AddWithValue("expected_old_write_readback_digest", NpgsqlDbType.Text, expectedOldWriteReadbackDigest);
        if (await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) != 1)
            throw new PlatformPolicyProofException(
                "policy_fence_conflict", "The active claim could not pin the reserved payload.");
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<ImmutableArray<PlatformPolicyAbortHandoffRecord>> AbortFreezeAsync(
        Guid freezeId,
        CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(
            IsolationLevel.ReadCommitted, cancellationToken).ConfigureAwait(false);
        await LockCoordinationRowAsync(connection, transaction, cancellationToken).ConfigureAwait(false);

        string? currentState = null;
        long coordGen = 0;
        await using (var stateCmd = new NpgsqlCommand(
            """
            SELECT f.state, c.coordination_generation
            FROM environment.platform_policy_freezes f
            CROSS JOIN environment.platform_policy_coordination c
            WHERE f.freeze_id = @freeze_id AND c.singleton_id = true
            """,
            connection, transaction))
        {
            stateCmd.Parameters.AddWithValue("freeze_id", NpgsqlDbType.Uuid, freezeId);
            await using var reader = await stateCmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                throw new PlatformPolicyProofException("policy_fence_conflict", "The policy freeze was not found.");
            currentState = reader.GetString(0);
            coordGen = reader.GetInt64(1);
        }

        if (currentState == "Committed")
            throw new PlatformPolicyProofException("policy_fence_conflict", "A committed freeze cannot be aborted.");
        if (currentState == "Aborted")
        {
            var existingHandoffs = await ReadAbortHandoffsAsync(connection, transaction, freezeId, cancellationToken)
                .ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return existingHandoffs;
        }

        var nextCoordGen = checked(coordGen + 1L);
        var now = timeProvider.GetUtcNow();

        await using (var updateCoord = new NpgsqlCommand(
            """
            UPDATE environment.platform_policy_coordination
            SET coordination_generation = @next_gen, updated_at = @now
            WHERE singleton_id = true AND coordination_generation = @expected_gen
            """,
            connection, transaction))
        {
            updateCoord.Parameters.AddWithValue("next_gen", NpgsqlDbType.Bigint, nextCoordGen);
            updateCoord.Parameters.AddWithValue("now", NpgsqlDbType.TimestampTz, now);
            updateCoord.Parameters.AddWithValue("expected_gen", NpgsqlDbType.Bigint, coordGen);
            if (await updateCoord.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) != 1)
                throw new PlatformPolicyProofException("policy_fence_conflict", "Coordination generation changed concurrently.");
        }

        await using (var updateFreeze = new NpgsqlCommand(
            """
            UPDATE environment.platform_policy_freezes
            SET state = 'Aborted', completed_at = @now, coordination_generation = @next_gen
            WHERE freeze_id = @freeze_id AND state = 'Active'
            """,
            connection, transaction))
        {
            updateFreeze.Parameters.AddWithValue("freeze_id", NpgsqlDbType.Uuid, freezeId);
            updateFreeze.Parameters.AddWithValue("now", NpgsqlDbType.TimestampTz, now);
            updateFreeze.Parameters.AddWithValue("next_gen", NpgsqlDbType.Bigint, nextCoordGen);
            if (await updateFreeze.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) != 1)
                throw new PlatformPolicyProofException("policy_fence_conflict", "The freeze state changed concurrently.");
        }

        var handoffs = ImmutableArray.CreateBuilder<PlatformPolicyAbortHandoffRecord>();
        await using (var claimsCmd = new NpgsqlCommand(
            """
            SELECT c.target_id, c.physical_target, c.namespace_uid, c.seal_epoch,
                   c.guard_digest, c.profile_digest, c.reservation_id,
                   res.object_uid, res.resource_version,
                   c.expected_pre_write_digest, c.expected_old_write_readback_digest,
                   h.namespace
            FROM environment.platform_policy_active_claims c
            JOIN environment.platform_policy_apply_reservations res ON res.reservation_id = c.reservation_id
            LEFT JOIN environment.platform_policy_proof_holds h ON h.hold_id = c.hold_id
            WHERE c.freeze_id = @freeze_id
              AND c.expected_pre_write_digest IS NOT NULL
              AND c.expected_old_write_readback_digest IS NOT NULL
            ORDER BY c.target_id
            """,
            connection, transaction))
        {
            claimsCmd.Parameters.AddWithValue("freeze_id", NpgsqlDbType.Uuid, freezeId);
            var rows = new List<(string TargetId, string PhysicalTarget, string NamespaceUid, long SealEpoch, string GuardDigest, string ProfileDigest, Guid ReservationId, string ObjectUid, string ResourceVersion, string PreWriteDigest, string ExpectedOldWriteReadbackDigest, string Namespace)>();
            await using (var reader = await claimsCmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
            {
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    rows.Add((
                        reader.GetString(0),
                        reader.GetString(1),
                        reader.GetString(2),
                        reader.GetInt64(3),
                        reader.GetString(4),
                        reader.GetString(5),
                        reader.GetGuid(6),
                        reader.GetString(7),
                        reader.GetString(8),
                        reader.GetString(9),
                        reader.GetString(10),
                        reader.IsDBNull(11) ? "agentweaver" : reader.GetString(11)));
                }
            }

            foreach (var row in rows)
            {
                var handoffId = Guid.NewGuid();
                var markerValue = $"{freezeId:N}-{handoffId:N}";
                await using var insertHandoff = new NpgsqlCommand(
                    """
                    INSERT INTO environment.platform_policy_abort_handoffs
                        (handoff_id, freeze_id, target_id, physical_target, namespace, namespace_uid,
                         seal_epoch, guard_digest, profile_digest, reservation_id, object_uid,
                         saved_resource_version, pre_write_digest, expected_old_write_readback_digest,
                         handoff_marker_value, abort_generation, state, created_at)
                    VALUES
                        (@handoff_id, @freeze_id, @target_id, @physical_target, @namespace, @namespace_uid,
                         @seal_epoch, @guard_digest, @profile_digest, @reservation_id, @object_uid,
                         @saved_resource_version, @pre_write_digest, @expected_old_write_readback_digest,
                         @handoff_marker_value, @abort_generation, 'Pending', @created_at)
                    """,
                    connection, transaction);
                insertHandoff.Parameters.AddWithValue("handoff_id", NpgsqlDbType.Uuid, handoffId);
                insertHandoff.Parameters.AddWithValue("freeze_id", NpgsqlDbType.Uuid, freezeId);
                insertHandoff.Parameters.AddWithValue("target_id", NpgsqlDbType.Text, row.TargetId);
                insertHandoff.Parameters.AddWithValue("physical_target", NpgsqlDbType.Text, row.PhysicalTarget);
                insertHandoff.Parameters.AddWithValue("namespace", NpgsqlDbType.Text, row.Namespace);
                insertHandoff.Parameters.AddWithValue("namespace_uid", NpgsqlDbType.Text, row.NamespaceUid);
                insertHandoff.Parameters.AddWithValue("seal_epoch", NpgsqlDbType.Bigint, row.SealEpoch);
                insertHandoff.Parameters.AddWithValue("guard_digest", NpgsqlDbType.Text, row.GuardDigest);
                insertHandoff.Parameters.AddWithValue("profile_digest", NpgsqlDbType.Text, row.ProfileDigest);
                insertHandoff.Parameters.AddWithValue("reservation_id", NpgsqlDbType.Uuid, row.ReservationId);
                insertHandoff.Parameters.AddWithValue("object_uid", NpgsqlDbType.Text, row.ObjectUid);
                insertHandoff.Parameters.AddWithValue("saved_resource_version", NpgsqlDbType.Text, row.ResourceVersion);
                insertHandoff.Parameters.AddWithValue("pre_write_digest", NpgsqlDbType.Text, row.PreWriteDigest);
                insertHandoff.Parameters.AddWithValue("expected_old_write_readback_digest", NpgsqlDbType.Text, row.ExpectedOldWriteReadbackDigest);
                insertHandoff.Parameters.AddWithValue("handoff_marker_value", NpgsqlDbType.Text, markerValue);
                insertHandoff.Parameters.AddWithValue("abort_generation", NpgsqlDbType.Bigint, nextCoordGen);
                insertHandoff.Parameters.AddWithValue("created_at", NpgsqlDbType.TimestampTz, now);
                await insertHandoff.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

                handoffs.Add(new PlatformPolicyAbortHandoffRecord(
                    handoffId, freezeId, row.TargetId, row.PhysicalTarget, row.Namespace, row.NamespaceUid,
                    row.SealEpoch, row.GuardDigest, row.ProfileDigest, row.ReservationId, row.ObjectUid,
                    row.ResourceVersion, row.PreWriteDigest, row.ExpectedOldWriteReadbackDigest,
                    markerValue, nextCoordGen, "Pending", null, null));
            }
        }

        await using (var deleteClaims = new NpgsqlCommand(
            "DELETE FROM environment.platform_policy_active_claims WHERE freeze_id = @freeze_id",
            connection, transaction))
        {
            deleteClaims.Parameters.AddWithValue("freeze_id", NpgsqlDbType.Uuid, freezeId);
            await deleteClaims.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return handoffs.ToImmutable();
    }

    public async Task RecordHandoffConvergenceAsync(
        Guid handoffId,
        long abortGeneration,
        Guid reservationId,
        long sealEpoch,
        string observedResourceVersion,
        string outcome,
        CancellationToken cancellationToken)
    {
        if (outcome is not ("OldWriteApplied" or "MarkerApplied") ||
            string.IsNullOrWhiteSpace(observedResourceVersion))
            throw new PlatformPolicyProofException("policy_readback_mismatch", "Invalid handoff convergence outcome.");

        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(
            IsolationLevel.ReadCommitted, cancellationToken).ConfigureAwait(false);
        await LockCoordinationRowAsync(connection, transaction, cancellationToken).ConfigureAwait(false);

        var now = timeProvider.GetUtcNow();
        await using var updateHandoff = new NpgsqlCommand(
            """
            UPDATE environment.platform_policy_abort_handoffs
            SET state = 'Converged',
                observed_resource_version = @observed_rv,
                outcome = @outcome,
                converged_at = @now
            WHERE handoff_id = @handoff_id
              AND state = 'Pending'
              AND abort_generation = @abort_gen
              AND reservation_id = @reservation_id
              AND seal_epoch = @seal_epoch
            """,
            connection, transaction);
        updateHandoff.Parameters.AddWithValue("handoff_id", NpgsqlDbType.Uuid, handoffId);
        updateHandoff.Parameters.AddWithValue("observed_rv", NpgsqlDbType.Text, observedResourceVersion);
        updateHandoff.Parameters.AddWithValue("outcome", NpgsqlDbType.Text, outcome);
        updateHandoff.Parameters.AddWithValue("now", NpgsqlDbType.TimestampTz, now);
        updateHandoff.Parameters.AddWithValue("abort_gen", NpgsqlDbType.Bigint, abortGeneration);
        updateHandoff.Parameters.AddWithValue("reservation_id", NpgsqlDbType.Uuid, reservationId);
        updateHandoff.Parameters.AddWithValue("seal_epoch", NpgsqlDbType.Bigint, sealEpoch);
        if (await updateHandoff.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) != 1)
            throw new PlatformPolicyProofException(
                "policy_fence_conflict", "The abort handoff is no longer pending with the expected pins.");

        await using var advanceCoord = new NpgsqlCommand(
            """
            UPDATE environment.platform_policy_coordination
            SET coordination_generation = coordination_generation + 1, updated_at = @now
            WHERE singleton_id = true
            """,
            connection, transaction);
        advanceCoord.Parameters.AddWithValue("now", NpgsqlDbType.TimestampTz, now);
        await advanceCoord.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<PlatformPolicyProofReceipt?> ReadHistoricalReceiptAsync(
        string targetId,
        Guid holdId,
        CancellationToken cancellationToken)
    {
        ValidateText(targetId, 256, "target ID");
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(
            $"""
            SELECT receipt_id,hold_id,target_id,reservation_id,source_epoch,source_revision,
                   source_id,source_hash,intent_hash,compiler_id,evaluator_version,ceiling_version,
                   profile_digest,guard_digest,snapshot_id,spec_digest,post_write_resource_version,
                   object_uid,policy_generation,snapshot_json,request_fingerprint,evidence_at,
                   receipt_eligibility_version
            FROM {Receipts}
            WHERE target_id=@target_id AND hold_id=@hold_id
            """,
            connection);
        command.Parameters.AddWithValue("target_id", NpgsqlDbType.Text, targetId);
        command.Parameters.AddWithValue("hold_id", NpgsqlDbType.Uuid, holdId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? ReadReceipt(reader) : null;
    }

    public async Task<PlatformPolicyEnrolledTarget?> ReadEnrolledTargetAsync(CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(
            IsolationLevel.ReadCommitted, cancellationToken).ConfigureAwait(false);
        var enrolled = await ReadEnrolledTargetCoreAsync(connection, transaction, cancellationToken)
            .ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return enrolled;
    }

    public async Task<PlatformPolicyEnrolledTarget> EnrollTargetAsync(
        PlatformPolicyTargetEnrollmentRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ValidateText(request.TargetId, 256, "target ID");
        ValidateText(request.PhysicalTarget, 512, "physical target");
        ValidateText(request.Namespace, 63, "namespace");
        ValidateText(request.NamespaceUid, 128, "namespace UID");
        ValidateText(request.InstalledClusterId, 256, "installed cluster ID");
        ValidateText(request.AuthenticatedPrincipal, 256, "authenticated principal");
        ValidateText(request.ActorLabel, 256, "actor label");
        if (string.IsNullOrWhiteSpace(request.PinnedGuardPublicKeyPem) ||
            request.ExpectedRegistryRevision < 0 ||
            request.SealEpoch <= 0 || !IsSha256(request.GuardDigest) || !IsSha256(request.ProfileDigest))
            throw new PlatformPolicyProofException("policy_fence_unavailable", "The target enrollment parameters are invalid.");

        if (!string.Equals(request.Attestation.ClusterId, request.InstalledClusterId, StringComparison.Ordinal))
            throw new PlatformPolicyProofException(
                "policy_fence_unavailable",
                "The cluster-to-guard attestation cluster ID does not match the installed cluster ID.");

        var frozen = new PlatformPolicyProofFrozenTarget(
            Guid.NewGuid(),
            request.TargetId,
            request.PhysicalTarget,
            request.Namespace,
            request.NamespaceUid,
            request.SealEpoch,
            request.GuardDigest,
            request.ProfileDigest);
        PlatformPolicyClusterAttestationVerifier.Verify(
            request.Attestation, request.PinnedGuardPublicKeyPem, frozen);

        try
        {
            await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using var transaction = await connection.BeginTransactionAsync(
                IsolationLevel.ReadCommitted, cancellationToken).ConfigureAwait(false);

            await LockCoordinationRowAsync(connection, transaction, cancellationToken).ConfigureAwait(false);

            long currentRegistryRevision;
            await using (var revCmd = new NpgsqlCommand(
                "SELECT registry_revision FROM environment.platform_policy_coordination WHERE singleton_id = true",
                connection, transaction))
            {
                currentRegistryRevision = Convert.ToInt64(
                    await revCmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false));
            }

            var existing = await ReadEnrolledTargetCoreAsync(connection, transaction, cancellationToken)
                .ConfigureAwait(false);
            if (existing is not null)
            {
                if (string.Equals(existing.TargetId, request.TargetId, StringComparison.Ordinal) &&
                    string.Equals(existing.PhysicalTarget, request.PhysicalTarget, StringComparison.Ordinal) &&
                    string.Equals(existing.Namespace, request.Namespace, StringComparison.Ordinal) &&
                    string.Equals(existing.NamespaceUid, request.NamespaceUid, StringComparison.Ordinal) &&
                    string.Equals(existing.ClusterId, request.InstalledClusterId, StringComparison.Ordinal) &&
                    string.Equals(existing.GuardDigest, request.GuardDigest, StringComparison.Ordinal) &&
                    existing.SealEpoch == request.SealEpoch &&
                    string.Equals(existing.ProfileDigest, request.ProfileDigest, StringComparison.Ordinal) &&
                    string.Equals(existing.PinnedGuardPublicKeyPem, request.PinnedGuardPublicKeyPem, StringComparison.Ordinal) &&
                    string.Equals(existing.AuthenticatedPrincipal, request.AuthenticatedPrincipal, StringComparison.Ordinal) &&
                    (request.ExpectedRegistryRevision == existing.RegistryRevision - 1 ||
                     request.ExpectedRegistryRevision == existing.RegistryRevision))
                {
                    await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                    return existing;
                }

                throw new PlatformPolicyProofException(
                    "policy_fence_conflict",
                    "Another target or target configuration is already enrolled; replacement is refused.");
            }

            if (currentRegistryRevision != request.ExpectedRegistryRevision)
            {
                throw new PlatformPolicyProofException(
                    "policy_fence_conflict",
                    "The enrolled target registry revision does not match the expected revision.");
            }

            await EnsureNoActiveFreezeOrAbortHandoffAsync(connection, transaction, cancellationToken)
                .ConfigureAwait(false);

            long registryRevision;
            await using (var bumpCmd = new NpgsqlCommand(
                """
                UPDATE environment.platform_policy_coordination
                SET registry_revision = registry_revision + 1,
                    coordination_generation = coordination_generation + 1,
                    updated_at = @now
                WHERE singleton_id = true AND registry_revision = @expected_rev
                RETURNING registry_revision
                """,
                connection, transaction))
            {
                var now = timeProvider.GetUtcNow();
                bumpCmd.Parameters.AddWithValue("now", NpgsqlDbType.TimestampTz, now);
                bumpCmd.Parameters.AddWithValue("expected_rev", NpgsqlDbType.Bigint, request.ExpectedRegistryRevision);
                var scalar = await bumpCmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false)
                    ?? throw new PlatformPolicyProofException(
                        "policy_fence_conflict",
                        "The enrolled target registry revision changed concurrently.");
                registryRevision = Convert.ToInt64(scalar);

                await using var insertCmd = new NpgsqlCommand(
                    """
                    INSERT INTO environment.platform_policy_enrolled_targets
                        (singleton_id, target_id, physical_target, namespace, namespace_uid, cluster_id,
                         guard_digest, seal_epoch, profile_digest, pinned_guard_public_key_pem,
                         registry_revision, authenticated_principal, actor_label, enrolled_at)
                    VALUES
                        (true, @target_id, @physical_target, @namespace, @namespace_uid, @cluster_id,
                         @guard_digest, @seal_epoch, @profile_digest, @pinned_key,
                         @registry_revision, @authenticated_principal, @actor_label, @enrolled_at)
                    """,
                    connection, transaction);
                insertCmd.Parameters.AddWithValue("target_id", NpgsqlDbType.Text, request.TargetId);
                insertCmd.Parameters.AddWithValue("physical_target", NpgsqlDbType.Text, request.PhysicalTarget);
                insertCmd.Parameters.AddWithValue("namespace", NpgsqlDbType.Text, request.Namespace);
                insertCmd.Parameters.AddWithValue("namespace_uid", NpgsqlDbType.Text, request.NamespaceUid);
                insertCmd.Parameters.AddWithValue("cluster_id", NpgsqlDbType.Text, request.InstalledClusterId);
                insertCmd.Parameters.AddWithValue("guard_digest", NpgsqlDbType.Text, request.GuardDigest);
                insertCmd.Parameters.AddWithValue("seal_epoch", NpgsqlDbType.Bigint, request.SealEpoch);
                insertCmd.Parameters.AddWithValue("profile_digest", NpgsqlDbType.Text, request.ProfileDigest);
                insertCmd.Parameters.AddWithValue("pinned_key", NpgsqlDbType.Text, request.PinnedGuardPublicKeyPem);
                insertCmd.Parameters.AddWithValue("registry_revision", NpgsqlDbType.Bigint, registryRevision);
                insertCmd.Parameters.AddWithValue("authenticated_principal", NpgsqlDbType.Text, request.AuthenticatedPrincipal);
                insertCmd.Parameters.AddWithValue("actor_label", NpgsqlDbType.Text, request.ActorLabel);
                insertCmd.Parameters.AddWithValue("enrolled_at", NpgsqlDbType.TimestampTz, now);
                await insertCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                return new PlatformPolicyEnrolledTarget(
                    request.TargetId,
                    request.PhysicalTarget,
                    request.Namespace,
                    request.NamespaceUid,
                    request.InstalledClusterId,
                    request.GuardDigest,
                    request.SealEpoch,
                    request.ProfileDigest,
                    request.PinnedGuardPublicKeyPem,
                    registryRevision,
                    request.AuthenticatedPrincipal,
                    request.ActorLabel,
                    now);
            }
        }
        catch (PlatformPolicyProofException)
        {
            throw;
        }
        catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            throw new PlatformPolicyProofException(
                "policy_fence_conflict",
                "Another target or target configuration is already enrolled; replacement is refused.");
        }
        catch (NpgsqlException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new PlatformPolicyProofException("policy_fence_unavailable", "The policy fence store is unavailable.");
        }
    }

    public Task<long> WithdrawTargetAsync(
        PlatformPolicyTargetWithdrawalRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ValidateText(request.TargetId, 256, "target ID");
        ValidateText(request.AuthenticatedPrincipal, 256, "authenticated principal");
        ValidateText(request.ActorLabel, 256, "actor label");
        if (request.ExpectedRegistryRevision <= 0)
            throw new PlatformPolicyProofException("policy_fence_unavailable", "The expected registry revision is invalid.");
        throw new PlatformPolicyProofException(
            "policy_fence_unavailable",
            "Target withdrawal is unavailable until a shared Sandbox start and drain fence is proved.");
    }

    public async Task<PlatformPolicyFreezeState> FreezeEnrolledTargetAsync(
        PlatformPolicyEnrolledFreezeRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.FreezeId == Guid.Empty || request.PreparationId == Guid.Empty ||
            request.ExpectedRegistryRevision <= 0 || request.NextRevision <= 0 ||
            string.IsNullOrWhiteSpace(request.PolicyId) || !IsSha256(request.ArtifactHash))
            throw new PlatformPolicyProofException("policy_fence_unavailable", "The freeze request is incomplete.");

        try
        {
            await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using var transaction = await connection.BeginTransactionAsync(
                IsolationLevel.ReadCommitted, cancellationToken).ConfigureAwait(false);

            await LockCoordinationRowAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
            var enrolled = await ReadEnrolledTargetCoreAsync(connection, transaction, cancellationToken)
                .ConfigureAwait(false);
            if (enrolled is null)
                throw new PlatformPolicyProofException(
                    "policy_fence_unavailable", "No enrolled Platform Policy target is registered.");
            if (enrolled.RegistryRevision != request.ExpectedRegistryRevision)
                throw new PlatformPolicyProofException(
                    "policy_fence_conflict", "The enrolled target registry revision has changed.");
            if (!string.Equals(request.Attestation.ClusterId, enrolled.ClusterId, StringComparison.Ordinal))
                throw new PlatformPolicyProofException(
                    "policy_fence_unavailable", "The cluster-to-guard attestation cluster ID does not match the enrolled target.");

            var frozen = new PlatformPolicyProofFrozenTarget(
                Guid.NewGuid(),
                enrolled.TargetId,
                enrolled.PhysicalTarget,
                enrolled.Namespace,
                enrolled.NamespaceUid,
                enrolled.SealEpoch,
                enrolled.GuardDigest,
                enrolled.ProfileDigest);
            PlatformPolicyClusterAttestationVerifier.Verify(
                request.Attestation, enrolled.PinnedGuardPublicKeyPem, frozen);

            var freezeRequest = new PlatformPolicyFreezeRequest(
                request.FreezeId,
                request.PreparationId,
                enrolled.RegistryRevision,
                request.PolicyId,
                request.NextRevision,
                request.ArtifactHash,
                [
                    new PlatformPolicyFreezeTargetInput(
                        enrolled.TargetId,
                        enrolled.PhysicalTarget,
                        enrolled.Namespace,
                        enrolled.NamespaceUid,
                        enrolled.SealEpoch,
                        enrolled.GuardDigest,
                        enrolled.ProfileDigest,
                        request.ObjectUid,
                        request.ResourceVersion,
                        request.ObservedGeneration,
                        request.ObservedSourceEpoch,
                        request.IdempotencyKey,
                        request.PolicyTemplate,
                        request.Attestation,
                        enrolled.PinnedGuardPublicKeyPem),
                ]);

            return await FreezeOperationInTransactionAsync(connection, transaction, freezeRequest, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (PlatformPolicyProofException)
        {
            throw;
        }
        catch (PostgresException exception) when (
            exception.SqlState is PostgresErrorCodes.UniqueViolation or PostgresErrorCodes.CheckViolation)
        {
            throw new PlatformPolicyProofException(
                "policy_fence_conflict", "Another active policy freeze or claim conflicts with this target.");
        }
        catch (NpgsqlException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new PlatformPolicyProofException("policy_fence_unavailable", "The policy fence store is unavailable.");
        }
    }

    private static async Task EnsureNoActiveFreezeOrAbortHandoffAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        CancellationToken cancellationToken)
    {
        await using (var pendingHandoff = new NpgsqlCommand(
            "SELECT 1 FROM environment.platform_policy_abort_handoffs WHERE state = 'Pending' LIMIT 1",
            connection, transaction))
        {
            if (await pendingHandoff.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not null)
                throw new PlatformPolicyProofException(
                    "policy_fence_conflict", "A pending abort handoff blocks target membership changes.");
        }

        await using (var activeFreeze = new NpgsqlCommand(
            "SELECT 1 FROM environment.platform_policy_freezes WHERE state = 'Active' LIMIT 1",
            connection, transaction))
        {
            if (await activeFreeze.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not null)
                throw new PlatformPolicyProofException(
                    "policy_fence_conflict", "An active platform policy freeze blocks target membership changes.");
        }
    }

    private static async Task<PlatformPolicyEnrolledTarget?> ReadEnrolledTargetCoreAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        CancellationToken cancellationToken)
    {
        await using var cmd = new NpgsqlCommand(
            """
            SELECT target_id, physical_target, namespace, namespace_uid, cluster_id,
                   guard_digest, seal_epoch, profile_digest, pinned_guard_public_key_pem,
                   registry_revision, authenticated_principal, actor_label, enrolled_at
            FROM environment.platform_policy_enrolled_targets
            WHERE singleton_id = true
            """,
            connection, transaction);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            return null;
        return new PlatformPolicyEnrolledTarget(
            reader.GetString(0),
            reader.GetString(1),
            reader.GetString(2),
            reader.GetString(3),
            reader.GetString(4),
            reader.GetString(5),
            reader.GetInt64(6),
            reader.GetString(7),
            reader.GetString(8),
            reader.GetInt64(9),
            reader.GetString(10),
            reader.GetString(11),
            reader.GetFieldValue<DateTimeOffset>(12));
    }

    private static async Task LockCoordinationRowAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        CancellationToken cancellationToken)
    {
        await using var cmd = new NpgsqlCommand(
            "SELECT coordination_generation FROM environment.platform_policy_coordination WHERE singleton_id = true FOR UPDATE",
            connection, transaction);
        await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
    }

    internal async Task<PlatformPolicyFreezeState?> ReadFreezeForPreparationAsync(
        Guid preparationId,
        CancellationToken cancellationToken)
    {
        if (preparationId == Guid.Empty)
            return null;
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(
            IsolationLevel.ReadCommitted, cancellationToken).ConfigureAwait(false);
        var freeze = await ReadFreezeByPreparationAsync(connection, transaction, preparationId, cancellationToken)
            .ConfigureAwait(false);
        if (freeze is null)
        {
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return null;
        }
        var claims = await ReadClaimsForFreezeAsync(connection, transaction, freeze.FreezeId, cancellationToken)
            .ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return freeze with { Claims = claims, Replayed = true };
    }

    private static async Task<PlatformPolicyFreezeState?> ReadFreezeByPreparationAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid preparationId,
        CancellationToken cancellationToken)
    {
        await using var cmd = new NpgsqlCommand(
            """
            SELECT freeze_id, preparation_id, registry_revision, source_epoch, policy_id,
                   next_revision, artifact_hash, state, coordination_generation
            FROM environment.platform_policy_freezes
            WHERE preparation_id = @preparation_id
            """,
            connection, transaction);
        cmd.Parameters.AddWithValue("preparation_id", NpgsqlDbType.Uuid, preparationId);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            return null;
        return new PlatformPolicyFreezeState(
            reader.GetGuid(0),
            reader.GetGuid(1),
            reader.GetInt64(2),
            reader.GetInt64(3),
            reader.GetString(4),
            reader.GetInt64(5),
            reader.GetString(6),
            reader.GetString(7),
            reader.GetInt64(8),
            ImmutableArray<PlatformPolicyFrozenClaim>.Empty,
            false);
    }

    private static async Task<ImmutableArray<PlatformPolicyFrozenClaim>> ReadClaimsForFreezeAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid freezeId,
        CancellationToken cancellationToken)
    {
        await using var cmd = new NpgsqlCommand(
            """
            SELECT c.claim_id, c.freeze_id, c.target_id, c.physical_target, c.namespace_uid,
                   c.reservation_id, c.hold_id, c.seal_epoch, c.guard_digest, c.profile_digest
            FROM environment.platform_policy_active_claims c
            WHERE c.freeze_id = @freeze_id
            ORDER BY c.target_id
            """,
            connection, transaction);
        cmd.Parameters.AddWithValue("freeze_id", NpgsqlDbType.Uuid, freezeId);
        var rows = new List<(Guid ClaimId, Guid FreezeId, string TargetId, string PhysicalTarget, string NamespaceUid, Guid ReservationId, Guid? HoldId, long SealEpoch, string GuardDigest, string ProfileDigest)>();
        await using (var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                rows.Add((
                    reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2), reader.GetString(3),
                    reader.GetString(4), reader.GetGuid(5), reader.IsDBNull(6) ? null : reader.GetGuid(6),
                    reader.GetInt64(7), reader.GetString(8), reader.GetString(9)));
            }
        }

        var claims = ImmutableArray.CreateBuilder<PlatformPolicyFrozenClaim>(rows.Count);
        foreach (var row in rows)
        {
            var res = await PlatformEgressApplyReservationStore.ReadLatestAsync(
                connection, transaction, row.TargetId, cancellationToken).ConfigureAwait(false);
            if (res is null || res.ReservationId != row.ReservationId)
                throw new PlatformPolicyProofException("policy_fence_conflict", "Active claim reservation mismatch.");
            claims.Add(new PlatformPolicyFrozenClaim(
                row.ClaimId, row.FreezeId, row.TargetId, row.PhysicalTarget, row.NamespaceUid,
                row.ReservationId, row.HoldId, row.SealEpoch, row.GuardDigest, row.ProfileDigest, res));
        }
        return claims.MoveToImmutable();
    }

    private static async Task<ImmutableArray<PlatformPolicyAbortHandoffRecord>> ReadAbortHandoffsAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid freezeId,
        CancellationToken cancellationToken)
    {
        await using var cmd = new NpgsqlCommand(
            """
            SELECT handoff_id, freeze_id, target_id, physical_target, namespace, namespace_uid,
                   seal_epoch, guard_digest, profile_digest, reservation_id, object_uid,
                   saved_resource_version, pre_write_digest, expected_old_write_readback_digest,
                   handoff_marker_value, abort_generation, state, observed_resource_version, outcome
            FROM environment.platform_policy_abort_handoffs
            WHERE freeze_id = @freeze_id
            ORDER BY target_id
            """,
            connection, transaction);
        cmd.Parameters.AddWithValue("freeze_id", NpgsqlDbType.Uuid, freezeId);
        var builder = ImmutableArray.CreateBuilder<PlatformPolicyAbortHandoffRecord>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            builder.Add(new PlatformPolicyAbortHandoffRecord(
                reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2), reader.GetString(3),
                reader.GetString(4), reader.GetString(5), reader.GetInt64(6), reader.GetString(7),
                reader.GetString(8), reader.GetGuid(9), reader.GetString(10), reader.GetString(11),
                reader.GetString(12), reader.GetString(13), reader.GetString(14), reader.GetInt64(15),
                reader.GetString(16), reader.IsDBNull(17) ? null : reader.GetString(17),
                reader.IsDBNull(18) ? null : reader.GetString(18)));
        }
        return builder.ToImmutable();
    }

    internal async Task<PlatformPolicyPinnedPayloadDigests?> ReadPinnedPayloadDigestsAsync(
        string targetId,
        Guid holdId,
        CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = new NpgsqlCommand(
            """
            SELECT c.expected_pre_write_digest,
                   c.expected_request_digest,
                   c.expected_old_write_readback_digest
            FROM environment.platform_policy_active_claims c
            JOIN environment.platform_policy_freezes f ON f.freeze_id = c.freeze_id
            WHERE c.target_id = @target_id
              AND c.hold_id = @hold_id
              AND f.state = 'Active'
            """,
            connection);
        cmd.Parameters.AddWithValue("target_id", NpgsqlDbType.Text, targetId);
        cmd.Parameters.AddWithValue("hold_id", NpgsqlDbType.Uuid, holdId);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            return null;

        var preNull = reader.IsDBNull(0);
        var reqNull = reader.IsDBNull(1);
        var oldNull = reader.IsDBNull(2);
        if (preNull && reqNull && oldNull)
            return null;
        if (preNull || reqNull || oldNull)
            throw new PlatformPolicyProofException(
                "policy_fence_conflict", "The active claim has incomplete saved payload pins.");
        return new PlatformPolicyPinnedPayloadDigests(
            reader.GetString(0), reader.GetString(1), reader.GetString(2));
    }

    internal async Task<PlatformPolicyPinnedPayloadDigests?> ReadDurablePinnedClaimForWriterAsync(
        string targetId,
        Guid reservationId,
        CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = new NpgsqlCommand(
            """
            SELECT c.expected_pre_write_digest,
                   c.expected_request_digest,
                   c.expected_old_write_readback_digest
            FROM environment.platform_policy_active_claims c
            JOIN environment.platform_policy_freezes f ON f.freeze_id = c.freeze_id
            WHERE c.target_id = @target_id
              AND c.reservation_id = @reservation_id
              AND c.hold_id IS NOT NULL
              AND f.state = 'Active'
              AND c.expected_pre_write_digest IS NOT NULL
              AND c.expected_request_digest IS NOT NULL
              AND c.expected_old_write_readback_digest IS NOT NULL
            """,
            connection);
        cmd.Parameters.AddWithValue("target_id", NpgsqlDbType.Text, targetId);
        cmd.Parameters.AddWithValue("reservation_id", NpgsqlDbType.Uuid, reservationId);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            return null;
        return new PlatformPolicyPinnedPayloadDigests(
            reader.GetString(0), reader.GetString(1), reader.GetString(2));
    }

    internal async Task<PlatformPolicyAbortHandoffRecord?> ReadPendingAbortHandoffAsync(
        Guid handoffId,
        CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = new NpgsqlCommand(
            """
            SELECT handoff_id, freeze_id, target_id, physical_target, namespace, namespace_uid,
                   seal_epoch, guard_digest, profile_digest, reservation_id, object_uid,
                   saved_resource_version, pre_write_digest, expected_old_write_readback_digest,
                   handoff_marker_value, abort_generation, state, observed_resource_version, outcome
            FROM environment.platform_policy_abort_handoffs
            WHERE handoff_id = @handoff_id
              AND state = 'Pending'
            """,
            connection);
        cmd.Parameters.AddWithValue("handoff_id", NpgsqlDbType.Uuid, handoffId);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            return null;
        return new PlatformPolicyAbortHandoffRecord(
            reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2), reader.GetString(3),
            reader.GetString(4), reader.GetString(5), reader.GetInt64(6), reader.GetString(7),
            reader.GetString(8), reader.GetGuid(9), reader.GetString(10), reader.GetString(11),
            reader.GetString(12), reader.GetString(13), reader.GetString(14), reader.GetInt64(15),
            reader.GetString(16), reader.IsDBNull(17) ? null : reader.GetString(17),
            reader.IsDBNull(18) ? null : reader.GetString(18));
    }

    internal async Task<ImmutableArray<string>> ReadConvergedAbortMarkersBeforeAsync(
        string targetId,
        long beforeAbortGeneration,
        CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = new NpgsqlCommand(
            """
            SELECT handoff_marker_value
            FROM environment.platform_policy_abort_handoffs
            WHERE target_id = @target_id
              AND state = 'Converged'
              AND outcome = 'MarkerApplied'
              AND abort_generation < @before_abort_generation
            ORDER BY abort_generation DESC
            """,
            connection);
        cmd.Parameters.AddWithValue("target_id", NpgsqlDbType.Text, targetId);
        cmd.Parameters.AddWithValue("before_abort_generation", NpgsqlDbType.Bigint, beforeAbortGeneration);
        var markers = ImmutableArray.CreateBuilder<string>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            markers.Add(reader.GetString(0));
        return markers.ToImmutable();
    }

    internal async Task<bool> IsKnownConvergedAbortMarkerAsync(
        string targetId,
        string markerValue,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(markerValue))
            return false;
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = new NpgsqlCommand(
            """
            SELECT EXISTS (
                SELECT 1
                FROM environment.platform_policy_abort_handoffs
                WHERE target_id = @target_id
                  AND handoff_marker_value = @marker
                  AND state = 'Converged'
                  AND outcome = 'MarkerApplied'
            )
            """,
            connection);
        cmd.Parameters.AddWithValue("target_id", NpgsqlDbType.Text, targetId);
        cmd.Parameters.AddWithValue("marker", NpgsqlDbType.Text, markerValue);
        return await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is true;
    }
}
