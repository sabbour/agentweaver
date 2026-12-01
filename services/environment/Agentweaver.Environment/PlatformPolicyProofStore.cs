using System.Data;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Npgsql;
using NpgsqlTypes;

namespace Agentweaver.Environment;

public sealed record PlatformPolicyProofHoldRequest(
    Guid HoldId,
    string TargetId,
    string PhysicalTarget,
    string Namespace,
    string NamespaceUid,
    long SealEpoch,
    string GuardDigest,
    string ProfileDigest,
    long RegistryRevision,
    string PreparationId,
    Guid ReservationId);

public sealed record PlatformPolicyProofHold(
    Guid HoldId,
    string TargetId,
    string PhysicalTarget,
    string Namespace,
    string NamespaceUid,
    long SealEpoch,
    string GuardDigest,
    string ProfileDigest,
    long RegistryRevision,
    string PreparationId,
    Guid ReservationId,
    string RequestFingerprint,
    DateTimeOffset CreatedAt,
    bool Replayed);

public sealed record PlatformPolicyProofReceiptRequest(
    Guid ReceiptId,
    Guid HoldId,
    string TargetId,
    Guid ReservationId,
    long SourceEpoch,
    long SourceRevision,
    string SourceId,
    string SourceHash,
    string IntentHash,
    string CompilerId,
    string EvaluatorVersion,
    string CeilingVersion,
    string ProfileDigest,
    string GuardDigest,
    string SnapshotId,
    string SpecDigest,
    string PostWriteResourceVersion,
    string ObjectUid,
    long PolicyGeneration,
    string SnapshotJson,
    DateTimeOffset EvidenceAt,
    string ReceiptEligibilityVersion = SystemOnlyPolicySetEvaluation.ReceiptEligibilityVersion);

public sealed record PlatformPolicyProofReceipt(
    Guid ReceiptId,
    Guid HoldId,
    string TargetId,
    Guid ReservationId,
    long SourceEpoch,
    long SourceRevision,
    string SourceId,
    string SourceHash,
    string IntentHash,
    string CompilerId,
    string EvaluatorVersion,
    string CeilingVersion,
    string ProfileDigest,
    string GuardDigest,
    string SnapshotId,
    string SpecDigest,
    string PostWriteResourceVersion,
    string ObjectUid,
    long PolicyGeneration,
    string SnapshotJson,
    string RequestFingerprint,
    DateTimeOffset EvidenceAt,
    bool Replayed,
    string ReceiptEligibilityVersion = SystemOnlyPolicySetEvaluation.ReceiptEligibilityVersion);

public sealed partial class PlatformPolicyProofStore(NpgsqlDataSource dataSource, TimeProvider timeProvider)
{
    private const string Holds = "\"environment\".\"platform_policy_proof_holds\"";
    private const string Receipts = "\"environment\".\"platform_policy_proof_receipts\"";
    public async Task<PlatformPolicyProofHold> AcquireHoldAsync(
        PlatformPolicyProofHoldRequest request,
        CancellationToken cancellationToken)
    {
        try
        {
            return (await AcquireHoldCoreAsync(request, null, cancellationToken).ConfigureAwait(false)).Hold;
        }
        catch (PostgresException exception) when (
            (exception.SqlState == PostgresErrorCodes.CheckViolation &&
             exception.ConstraintName == "ck_platform_policy_hold_current_reservation") ||
            (exception.SqlState == PostgresErrorCodes.UniqueViolation &&
             exception.ConstraintName is "PK_platform_policy_proof_holds" or
                "ux_environment_platform_policy_proof_holds_target" or
                "ux_environment_platform_policy_proof_holds_reservation" or
                "ux_environment_platform_policy_proof_holds_physical_namespace"))
        {
            throw new PlatformPolicyProofException(
                "policy_fence_conflict", "Another policy proof bound this target or reservation.");
        }
        catch (NpgsqlException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new PlatformPolicyProofException(
                "policy_fence_unavailable", "The policy fence store is unavailable.");
        }
    }

    internal async Task<PlatformEgressApplyReservation> AcquireProofHoldAsync(
        PlatformPolicyProofHoldRequest request,
        PlatformEgressApplyReservation reservation,
        CancellationToken cancellationToken)
    {
        try
        {
            return (await AcquireHoldCoreAsync(request, reservation, cancellationToken).ConfigureAwait(false)).Reservation!;
        }
        catch (PostgresException exception) when (
            (exception.SqlState == PostgresErrorCodes.CheckViolation &&
             exception.ConstraintName == "ck_platform_policy_hold_current_reservation") ||
            (exception.SqlState == PostgresErrorCodes.UniqueViolation &&
             exception.ConstraintName is "PK_platform_policy_proof_holds" or
                "ux_environment_platform_policy_proof_holds_target" or
                "ux_environment_platform_policy_proof_holds_reservation" or
                "ux_environment_platform_policy_proof_holds_physical_namespace"))
        {
            throw new PlatformPolicyProofException(
                "policy_fence_conflict", "Another policy proof bound this target or reservation.");
        }
        catch (NpgsqlException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new PlatformPolicyProofException(
                "policy_fence_unavailable", "The policy fence store is unavailable.");
        }
    }

    private async Task<(PlatformPolicyProofHold Hold, PlatformEgressApplyReservation? Reservation)> AcquireHoldCoreAsync(
        PlatformPolicyProofHoldRequest request,
        PlatformEgressApplyReservation? supplied,
        CancellationToken cancellationToken)
    {
        Validate(request);
        var fingerprint = Fingerprint(request);
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(
            IsolationLevel.ReadCommitted, cancellationToken).ConfigureAwait(false);
        var hasV6Fence = await HasV6FenceAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
        if (hasV6Fence)
            await LockCoordinationRowAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
        await LockTargetAsync(connection, transaction, request.TargetId, cancellationToken).ConfigureAwait(false);
        var existing = await ReadHoldAsync(connection, transaction, request.TargetId, hasV6Fence, cancellationToken)
            .ConfigureAwait(false);
        if (existing is not null)
        {
            if (existing.HoldId != request.HoldId || existing.RequestFingerprint != fingerprint)
                throw new PlatformPolicyProofException(
                    "policy_fence_conflict", "The target already has a different durable policy hold.");
        }
        else
        {
            await using var aliasCheck = new NpgsqlCommand(
                hasV6Fence
                    ? $"""
                      SELECT 1
                      FROM {Holds} h
                      LEFT JOIN environment.platform_policy_freezes f
                        ON f.preparation_id::text = h.preparation_id
                      WHERE (h.target_id = @target_id OR (h.physical_target = @physical_target AND h.namespace_uid = @namespace_uid))
                        AND (f.freeze_id IS NULL OR f.state = 'Active')
                      LIMIT 1
                      """
                    : $"""
                      SELECT 1
                      FROM {Holds} h
                      WHERE h.target_id = @target_id
                         OR (h.physical_target = @physical_target AND h.namespace_uid = @namespace_uid)
                      LIMIT 1
                      """,
                connection,
                transaction);
            aliasCheck.Parameters.AddWithValue("target_id", NpgsqlDbType.Text, request.TargetId);
            aliasCheck.Parameters.AddWithValue("physical_target", NpgsqlDbType.Text, request.PhysicalTarget);
            aliasCheck.Parameters.AddWithValue("namespace_uid", NpgsqlDbType.Text, request.NamespaceUid);
            if (await aliasCheck.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not null)
                throw new PlatformPolicyProofException(
                    "policy_fence_conflict", "Another policy proof bound this target or reservation.");
        }

        PlatformEgressApplyReservation? latest = null;
        Guid? latestId;
        if (supplied is null)
        {
            await using var latestQuery = new NpgsqlCommand(
                """
                SELECT reservation_id FROM environment.platform_policy_apply_reservations
                WHERE target_id = @target_id
                ORDER BY source_epoch DESC, generation DESC, created_at DESC, reservation_id DESC
                LIMIT 1
                """, connection, transaction);
            latestQuery.Parameters.AddWithValue("target_id", NpgsqlDbType.Text, request.TargetId);
            latestId = await latestQuery.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as Guid?;
        }
        else
        {
            try
            {
                latest = await PlatformEgressApplyReservationStore.ReadLatestAsync(
                    connection, transaction, request.TargetId, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is InvalidOperationException or JsonException)
            {
                throw new PlatformPolicyProofException(
                    "policy_fence_conflict", "The saved reservation is invalid.");
            }
            latestId = latest?.ReservationId;
        }
        if (latestId != request.ReservationId ||
            (supplied is not null && (latest is null ||
                !PlatformEgressApplyReservationStore.SameReservation(supplied, latest))))
            throw new PlatformPolicyProofException(
                "policy_fence_conflict", "The hold does not match the latest reservation.");
        if (existing is not null)
        {
            if (hasV6Fence)
                await BindHoldToActiveClaimAsync(connection, transaction, request, cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return (existing with { Replayed = true }, latest);
        }

        var hold = new PlatformPolicyProofHold(
            request.HoldId,
            request.TargetId,
            request.PhysicalTarget,
            request.Namespace,
            request.NamespaceUid,
            request.SealEpoch,
            request.GuardDigest,
            request.ProfileDigest,
            request.RegistryRevision,
            request.PreparationId,
            request.ReservationId,
            fingerprint,
            timeProvider.GetUtcNow(),
            false);
        await using var command = new NpgsqlCommand(
            $"""
            INSERT INTO {Holds}
                (hold_id,target_id,physical_target,namespace,namespace_uid,seal_epoch,
                 guard_digest,profile_digest,registry_revision,preparation_id,reservation_id,
                 request_fingerprint,created_at)
            VALUES
                (@hold_id,@target_id,@physical_target,@namespace,@namespace_uid,@seal_epoch,
                 @guard_digest,@profile_digest,@registry_revision,@preparation_id,@reservation_id,
                 @request_fingerprint,@created_at)
            """,
            connection,
            transaction);
        command.Parameters.AddWithValue("hold_id", NpgsqlDbType.Uuid, hold.HoldId);
        command.Parameters.AddWithValue("target_id", NpgsqlDbType.Text, hold.TargetId);
        command.Parameters.AddWithValue("physical_target", NpgsqlDbType.Text, hold.PhysicalTarget);
        command.Parameters.AddWithValue("namespace", NpgsqlDbType.Text, hold.Namespace);
        command.Parameters.AddWithValue("namespace_uid", NpgsqlDbType.Text, hold.NamespaceUid);
        command.Parameters.AddWithValue("seal_epoch", NpgsqlDbType.Bigint, hold.SealEpoch);
        command.Parameters.AddWithValue("guard_digest", NpgsqlDbType.Text, hold.GuardDigest);
        command.Parameters.AddWithValue("profile_digest", NpgsqlDbType.Text, hold.ProfileDigest);
        command.Parameters.AddWithValue("registry_revision", NpgsqlDbType.Bigint, hold.RegistryRevision);
        command.Parameters.AddWithValue("preparation_id", NpgsqlDbType.Text, hold.PreparationId);
        command.Parameters.AddWithValue("reservation_id", NpgsqlDbType.Uuid, hold.ReservationId);
        command.Parameters.AddWithValue("request_fingerprint", NpgsqlDbType.Text, hold.RequestFingerprint);
        command.Parameters.AddWithValue("created_at", NpgsqlDbType.TimestampTz, hold.CreatedAt);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        if (hasV6Fence)
            await BindHoldToActiveClaimAsync(connection, transaction, request, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return (hold, latest);
    }

    public async Task<PlatformPolicyProofReceipt> PersistReceiptAsync(
        PlatformPolicyProofReceiptRequest request,
        CancellationToken cancellationToken)
    {
        try
        {
            return await PersistReceiptCoreAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (NpgsqlException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new PlatformPolicyProofException(
                "policy_fence_unavailable", "The policy fence store is unavailable.");
        }
    }

    private async Task<PlatformPolicyProofReceipt> PersistReceiptCoreAsync(
        PlatformPolicyProofReceiptRequest request,
        CancellationToken cancellationToken)
    {
        Validate(request);
        var fingerprint = Fingerprint(request);
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(
            IsolationLevel.ReadCommitted, cancellationToken).ConfigureAwait(false);
        await LockTargetAsync(connection, transaction, request.TargetId, cancellationToken).ConfigureAwait(false);
        var hold = await ReadHoldByIdAsync(connection, transaction, request.HoldId, cancellationToken)
            .ConfigureAwait(false);
        if (hold is null || hold.TargetId != request.TargetId ||
            hold.ReservationId != request.ReservationId)
            throw new PlatformPolicyProofException(
                "policy_fence_conflict", "The receipt is not bound to the current durable hold.");

        var hasV6Fence = await HasV6FenceAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
        if (hasV6Fence)
        {
            await using var claimPinCheck = new NpgsqlCommand(
                """
                SELECT c.expected_pre_write_digest IS NOT NULL
                   AND c.expected_request_digest IS NOT NULL
                   AND c.expected_old_write_readback_digest IS NOT NULL
                FROM environment.platform_policy_active_claims c
                JOIN environment.platform_policy_freezes f ON f.freeze_id = c.freeze_id
                WHERE c.target_id = @target_id
                  AND c.hold_id = @hold_id
                  AND c.reservation_id = @reservation_id
                  AND f.state = 'Active'
                """,
                connection,
                transaction);
            claimPinCheck.Parameters.AddWithValue("target_id", NpgsqlDbType.Text, request.TargetId);
            claimPinCheck.Parameters.AddWithValue("hold_id", NpgsqlDbType.Uuid, request.HoldId);
            claimPinCheck.Parameters.AddWithValue("reservation_id", NpgsqlDbType.Uuid, request.ReservationId);
            var hasClaim = await claimPinCheck.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
            if (hasClaim is bool pinned)
            {
                if (!pinned)
                    throw new PlatformPolicyProofException(
                        "policy_fence_conflict", "The active claim has no saved pre-write and readback pins.");
                if (!IsValidProofSnapshotJson(request.SnapshotJson, request.SnapshotId, hold.NamespaceUid))
                    throw new PlatformPolicyProofException(
                        "policy_readback_mismatch", "The receipt snapshot does not match a completed proof evaluation.");
            }
        }
        var existing = await ReadReceiptAsync(
            connection, transaction, request.TargetId, request.HoldId, hasV6Fence, cancellationToken).ConfigureAwait(false);
        if (existing is not null)
        {
            if (existing.ReceiptId != request.ReceiptId ||
                existing.RequestFingerprint != fingerprint)
                throw new PlatformPolicyProofException(
                    "policy_fence_conflict", "The hold already has a different immutable receipt.");
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return existing with { Replayed = true };
        }

        await using var insert = new NpgsqlCommand(
            hasV6Fence
                ? $"""
                  INSERT INTO {Receipts}
                      (receipt_id,hold_id,target_id,reservation_id,source_epoch,source_revision,
                       source_id,source_hash,intent_hash,compiler_id,evaluator_version,ceiling_version,
                       profile_digest,guard_digest,snapshot_id,spec_digest,post_write_resource_version,
                       object_uid,policy_generation,snapshot_json,request_fingerprint,evidence_at,
                       receipt_eligibility_version)
                  VALUES
                      (@receipt_id,@hold_id,@target_id,@reservation_id,@source_epoch,@source_revision,
                       @source_id,@source_hash,@intent_hash,@compiler_id,@evaluator_version,@ceiling_version,
                       @profile_digest,@guard_digest,@snapshot_id,@spec_digest,@post_write_resource_version,
                       @object_uid,@policy_generation,@snapshot_json,@request_fingerprint,@evidence_at,
                       @receipt_eligibility_version)
                  """
                : $"""
                  INSERT INTO {Receipts}
                      (receipt_id,hold_id,target_id,reservation_id,source_epoch,source_revision,
                       source_id,source_hash,intent_hash,compiler_id,evaluator_version,ceiling_version,
                       profile_digest,guard_digest,snapshot_id,spec_digest,post_write_resource_version,
                       object_uid,policy_generation,snapshot_json,request_fingerprint,evidence_at)
                  VALUES
                      (@receipt_id,@hold_id,@target_id,@reservation_id,@source_epoch,@source_revision,
                       @source_id,@source_hash,@intent_hash,@compiler_id,@evaluator_version,@ceiling_version,
                       @profile_digest,@guard_digest,@snapshot_id,@spec_digest,@post_write_resource_version,
                       @object_uid,@policy_generation,@snapshot_json,@request_fingerprint,@evidence_at)
                  """,
            connection,
            transaction);
        insert.Parameters.AddWithValue("receipt_id", NpgsqlDbType.Uuid, request.ReceiptId);
        insert.Parameters.AddWithValue("hold_id", NpgsqlDbType.Uuid, request.HoldId);
        insert.Parameters.AddWithValue("target_id", NpgsqlDbType.Text, request.TargetId);
        insert.Parameters.AddWithValue("reservation_id", NpgsqlDbType.Uuid, request.ReservationId);
        insert.Parameters.AddWithValue("source_epoch", NpgsqlDbType.Bigint, request.SourceEpoch);
        insert.Parameters.AddWithValue("source_revision", NpgsqlDbType.Bigint, request.SourceRevision);
        insert.Parameters.AddWithValue("source_id", NpgsqlDbType.Text, request.SourceId);
        insert.Parameters.AddWithValue("source_hash", NpgsqlDbType.Text, request.SourceHash);
        insert.Parameters.AddWithValue("intent_hash", NpgsqlDbType.Text, request.IntentHash);
        insert.Parameters.AddWithValue("compiler_id", NpgsqlDbType.Text, request.CompilerId);
        insert.Parameters.AddWithValue("evaluator_version", NpgsqlDbType.Text, request.EvaluatorVersion);
        insert.Parameters.AddWithValue("ceiling_version", NpgsqlDbType.Text, request.CeilingVersion);
        insert.Parameters.AddWithValue("profile_digest", NpgsqlDbType.Text, request.ProfileDigest);
        insert.Parameters.AddWithValue("guard_digest", NpgsqlDbType.Text, request.GuardDigest);
        insert.Parameters.AddWithValue("snapshot_id", NpgsqlDbType.Text, request.SnapshotId);
        insert.Parameters.AddWithValue("spec_digest", NpgsqlDbType.Text, request.SpecDigest);
        insert.Parameters.AddWithValue("post_write_resource_version", NpgsqlDbType.Text, request.PostWriteResourceVersion);
        insert.Parameters.AddWithValue("object_uid", NpgsqlDbType.Text, request.ObjectUid);
        insert.Parameters.AddWithValue("policy_generation", NpgsqlDbType.Bigint, request.PolicyGeneration);
        insert.Parameters.AddWithValue("snapshot_json", NpgsqlDbType.Jsonb, request.SnapshotJson);
        insert.Parameters.AddWithValue("request_fingerprint", NpgsqlDbType.Text, fingerprint);
        insert.Parameters.AddWithValue("evidence_at", NpgsqlDbType.TimestampTz, request.EvidenceAt);
        if (hasV6Fence)
            insert.Parameters.AddWithValue("receipt_eligibility_version", NpgsqlDbType.Text, request.ReceiptEligibilityVersion);
        await insert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return new(
            request.ReceiptId,
            request.HoldId,
            request.TargetId,
            request.ReservationId,
            request.SourceEpoch,
            request.SourceRevision,
            request.SourceId,
            request.SourceHash,
            request.IntentHash,
            request.CompilerId,
            request.EvaluatorVersion,
            request.CeilingVersion,
            request.ProfileDigest,
            request.GuardDigest,
            request.SnapshotId,
            request.SpecDigest,
            request.PostWriteResourceVersion,
            request.ObjectUid,
            request.PolicyGeneration,
            request.SnapshotJson,
            fingerprint,
            request.EvidenceAt,
            false,
            request.ReceiptEligibilityVersion);
    }

    public async Task<PlatformPolicyProofReceipt?> ReadCurrentReceiptAsync(
        string targetId,
        Guid holdId,
        CancellationToken cancellationToken)
    {
        try
        {
            return await ReadCurrentReceiptCoreAsync(targetId, holdId, cancellationToken).ConfigureAwait(false);
        }
        catch (NpgsqlException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new PlatformPolicyProofException(
                "policy_fence_unavailable", "The policy fence store is unavailable.");
        }
    }

    private async Task<PlatformPolicyProofReceipt?> ReadCurrentReceiptCoreAsync(
        string targetId,
        Guid holdId,
        CancellationToken cancellationToken)
    {
        ValidateText(targetId, 256, "target ID");
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(
            $$"""
            SELECT r.receipt_id,r.hold_id,r.target_id,r.reservation_id,r.source_epoch,r.source_revision,
                   r.source_id,r.source_hash,r.intent_hash,r.compiler_id,r.evaluator_version,r.ceiling_version,
                   r.profile_digest,r.guard_digest,r.snapshot_id,r.spec_digest,r.post_write_resource_version,
                   r.object_uid,r.policy_generation,r.snapshot_json,r.request_fingerprint,r.evidence_at,
                   r.receipt_eligibility_version
            FROM {{Receipts}} r
            JOIN {{Holds}} h ON h.hold_id = r.hold_id AND h.target_id = r.target_id
            JOIN environment.platform_policy_freezes f ON f.preparation_id::text = h.preparation_id
            JOIN environment.platform_policy_active_claims c
              ON c.freeze_id = f.freeze_id
             AND c.hold_id = h.hold_id
             AND c.target_id = h.target_id
             AND c.reservation_id = h.reservation_id
            JOIN environment.platform_policy_apply_reservations res
              ON res.reservation_id = c.reservation_id
             AND res.target_id = c.target_id
             AND res.source_epoch = r.source_epoch
             AND res.source_revision = r.source_revision
             AND res.source_id = r.source_id
             AND res.source_hash = r.source_hash
             AND res.intent_hash = r.intent_hash
             AND res.generation = r.policy_generation
             AND res.object_uid = r.object_uid
            WHERE r.target_id=@target_id AND r.hold_id=@hold_id
              AND r.receipt_eligibility_version = @eligibility_version
              AND f.state = 'Active'
              AND h.registry_revision = f.registry_revision
              AND h.physical_target = c.physical_target
              AND h.namespace_uid = c.namespace_uid
              AND h.seal_epoch = c.seal_epoch
              AND h.guard_digest = c.guard_digest
              AND h.profile_digest = c.profile_digest
              AND c.expected_pre_write_digest IS NOT NULL
              AND c.expected_request_digest IS NOT NULL
              AND c.expected_old_write_readback_digest IS NOT NULL
              AND r.post_write_resource_version <> res.resource_version
              AND r.snapshot_id ~ '^[0-9a-f]{64}$'
              AND r.spec_digest ~ '^[0-9a-f]{64}$'
              AND pg_catalog.jsonb_typeof(r.snapshot_json) = 'object'
              AND r.snapshot_json->'schemaVersion' = '1'::jsonb
              AND r.snapshot_json->>'SnapshotId' = r.snapshot_id
              AND r.snapshot_json->>'NamespaceUid' = c.namespace_uid
              AND pg_catalog.jsonb_typeof(r.snapshot_json->'listResourceVersions') = 'object'
              AND pg_catalog.jsonb_typeof(r.snapshot_json->'policies') = 'array'
              AND pg_catalog.jsonb_array_length(r.snapshot_json->'policies') >= 1
              AND r.profile_digest = c.profile_digest
              AND r.guard_digest = c.guard_digest
              AND r.compiler_id = @compiler_version
              AND r.evaluator_version = @evaluator_version
              AND r.ceiling_version = @ceiling_version
            """,
            connection);
        command.Parameters.AddWithValue("target_id", NpgsqlDbType.Text, targetId);
        command.Parameters.AddWithValue("hold_id", NpgsqlDbType.Uuid, holdId);
        command.Parameters.AddWithValue("eligibility_version", NpgsqlDbType.Text, SystemOnlyPolicySetEvaluation.ReceiptEligibilityVersion);
        command.Parameters.AddWithValue("compiler_version", NpgsqlDbType.Text, PlatformEgressAcsCompiler.CompilerVersion);
        command.Parameters.AddWithValue("evaluator_version", NpgsqlDbType.Text, SystemOnlyPolicySetEvaluation.Version);
        command.Parameters.AddWithValue("ceiling_version", NpgsqlDbType.Text, SystemOnlyPolicyCeiling.Version);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
            ? ReadReceipt(reader)
            : null;
    }

    public async Task RequireAllTargetsAsync(
        long registryRevision,
        string preparationId,
        IEnumerable<string> targetIds,
        CancellationToken cancellationToken)
    {
        try
        {
            await RequireAllTargetsCoreAsync(
                registryRevision, preparationId, targetIds, cancellationToken).ConfigureAwait(false);
        }
        catch (NpgsqlException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new PlatformPolicyProofException(
                "policy_fence_unavailable", "The policy fence store is unavailable.");
        }
    }

    private async Task RequireAllTargetsCoreAsync(
        long registryRevision,
        string preparationId,
        IEnumerable<string> targetIds,
        CancellationToken cancellationToken)
    {
        var requested = targetIds.ToArray();
        var required = requested.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        if (required.Length == 0)
            throw new PlatformPolicyProofException(
                "policy_fence_unavailable", "A Platform Policy commit requires at least one proof target.");
        if (required.Length != requested.Length)
            throw new PlatformPolicyProofException(
                "policy_fence_unavailable", "A Platform Policy commit has duplicate proof targets.");
        await using (var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false))
        {
            await using var tx = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken).ConfigureAwait(false);
            if (!await HasV6FenceAsync(connection, tx, cancellationToken).ConfigureAwait(false))
            {
                await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
                foreach (var targetId in required)
                {
                    await using var legacyCmd = new NpgsqlCommand(
                        $"""
                        SELECT EXISTS (
                            SELECT 1
                            FROM {Holds} h
                            JOIN {Receipts} r ON r.hold_id=h.hold_id AND r.target_id=h.target_id
                            WHERE h.target_id=@target_id
                              AND h.registry_revision=@registry_revision
                              AND h.preparation_id=@preparation_id
                        )
                        """,
                        connection);
                    legacyCmd.Parameters.AddWithValue("target_id", NpgsqlDbType.Text, targetId);
                    legacyCmd.Parameters.AddWithValue("registry_revision", NpgsqlDbType.Bigint, registryRevision);
                    legacyCmd.Parameters.AddWithValue("preparation_id", NpgsqlDbType.Text, preparationId);
                    if (await legacyCmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not true)
                        throw new PlatformPolicyProofException(
                            "policy_fence_unavailable", $"Target '{targetId}' has no complete current proof receipt.");
                }
                return;
            }
            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
            await using var command = new NpgsqlCommand(
                """
                SELECT f.state = 'Active'
                   AND (SELECT count(*) FROM environment.platform_policy_active_claims c
                        WHERE c.freeze_id = f.freeze_id) = @target_count
                   AND NOT EXISTS (
                        SELECT 1 FROM environment.platform_policy_active_claims c
                        WHERE c.freeze_id = f.freeze_id AND NOT (c.target_id = ANY(@target_ids)))
                FROM environment.platform_policy_freezes f
                WHERE f.preparation_id::text = @preparation_id
                  AND f.registry_revision = @registry_revision
                """, connection);
            command.Parameters.AddWithValue("target_count", NpgsqlDbType.Bigint, required.LongLength);
            command.Parameters.AddWithValue("target_ids", NpgsqlDbType.Array | NpgsqlDbType.Text, required);
            command.Parameters.AddWithValue("preparation_id", NpgsqlDbType.Text, preparationId);
            command.Parameters.AddWithValue("registry_revision", NpgsqlDbType.Bigint, registryRevision);
            if (await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not true)
                throw new PlatformPolicyProofException(
                    "policy_fence_unavailable", "The active Platform Policy proof target set does not match.");
        }
        foreach (var targetId in required)
        {
            await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using var command = new NpgsqlCommand(
                $$"""
                SELECT EXISTS (
                    SELECT 1
                    FROM {{Holds}} h
                    JOIN {{Receipts}} r ON r.hold_id=h.hold_id AND r.target_id=h.target_id
                    JOIN environment.platform_policy_freezes f ON f.preparation_id::text = h.preparation_id
                    JOIN environment.platform_policy_active_claims c
                      ON c.freeze_id = f.freeze_id
                     AND c.hold_id = h.hold_id
                     AND c.target_id = h.target_id
                     AND c.reservation_id = h.reservation_id
                    JOIN environment.platform_policy_apply_reservations res
                      ON res.reservation_id = c.reservation_id
                     AND res.target_id = c.target_id
                     AND res.source_epoch = f.source_epoch
                     AND res.source_revision = f.next_revision
                     AND res.source_id = f.policy_id
                    WHERE h.target_id=@target_id
                      AND h.registry_revision=@registry_revision
                      AND h.preparation_id=@preparation_id
                      AND r.receipt_eligibility_version = @eligibility_version
                      AND f.state = 'Active'
                      AND c.expected_pre_write_digest IS NOT NULL
                      AND c.expected_request_digest IS NOT NULL
                      AND c.expected_old_write_readback_digest IS NOT NULL
                      AND r.source_epoch = f.source_epoch
                      AND r.source_revision = f.next_revision
                      AND r.source_id = f.policy_id
                      AND r.source_hash = f.artifact_hash
                      AND r.intent_hash = res.intent_hash
                      AND r.policy_generation = res.generation
                      AND r.object_uid = res.object_uid
                      AND r.post_write_resource_version <> res.resource_version
                      AND r.snapshot_id ~ '^[0-9a-f]{64}$'
                      AND r.spec_digest ~ '^[0-9a-f]{64}$'
                      AND pg_catalog.jsonb_typeof(r.snapshot_json) = 'object'
                      AND r.snapshot_json->'schemaVersion' = '1'::jsonb
                      AND r.snapshot_json->>'SnapshotId' = r.snapshot_id
                      AND r.snapshot_json->>'NamespaceUid' = c.namespace_uid
                      AND pg_catalog.jsonb_typeof(r.snapshot_json->'listResourceVersions') = 'object'
                      AND pg_catalog.jsonb_typeof(r.snapshot_json->'policies') = 'array'
                      AND pg_catalog.jsonb_array_length(r.snapshot_json->'policies') >= 1
                      AND r.compiler_id = @compiler_version
                      AND r.evaluator_version = @evaluator_version
                      AND r.ceiling_version = @ceiling_version
                      AND r.profile_digest = c.profile_digest
                      AND r.guard_digest = c.guard_digest
                )
                """,
                connection);
            command.Parameters.AddWithValue("target_id", NpgsqlDbType.Text, targetId);
            command.Parameters.AddWithValue("registry_revision", NpgsqlDbType.Bigint, registryRevision);
            command.Parameters.AddWithValue("preparation_id", NpgsqlDbType.Text, preparationId);
            command.Parameters.AddWithValue("eligibility_version", NpgsqlDbType.Text, SystemOnlyPolicySetEvaluation.ReceiptEligibilityVersion);
            command.Parameters.AddWithValue("compiler_version", NpgsqlDbType.Text, PlatformEgressAcsCompiler.CompilerVersion);
            command.Parameters.AddWithValue("evaluator_version", NpgsqlDbType.Text, SystemOnlyPolicySetEvaluation.Version);
            command.Parameters.AddWithValue("ceiling_version", NpgsqlDbType.Text, SystemOnlyPolicyCeiling.Version);
            if (await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not true)
                throw new PlatformPolicyProofException(
                    "policy_fence_unavailable", $"Target '{targetId}' has no complete current proof receipt.");
        }
    }

    private static async Task LockTargetAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        string targetId,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            "SELECT pg_catalog.pg_advisory_xact_lock(pg_catalog.hashtextextended(@target_id, 0))",
            connection,
            transaction);
        command.Parameters.AddWithValue("target_id", NpgsqlDbType.Text, targetId);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task<bool> HasV6FenceAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        CancellationToken cancellationToken)
    {
        await using var cmd = new NpgsqlCommand(
            "SELECT pg_catalog.to_regclass('environment.platform_policy_active_claims') IS NOT NULL",
            connection,
            transaction);
        return await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is true;
    }

    private static async Task<PlatformPolicyProofHold?> ReadHoldAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        string targetId,
        bool hasV6Fence,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            hasV6Fence
                ? SelectHoldSql("h") + "\n" + """
                  LEFT JOIN environment.platform_policy_freezes f
                    ON f.preparation_id::text = h.preparation_id
                  WHERE h.target_id=@target_id
                    AND (f.freeze_id IS NULL OR f.state = 'Active')
                  ORDER BY h.created_at DESC
                  LIMIT 1
                  """
                : SelectHoldSql("h") + "\nWHERE h.target_id=@target_id ORDER BY h.created_at DESC LIMIT 1",
            connection,
            transaction);
        command.Parameters.AddWithValue("target_id", NpgsqlDbType.Text, targetId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? ReadHold(reader) : null;
    }

    private static async Task<PlatformPolicyProofHold?> ReadHoldByIdAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid holdId,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            SelectHoldSql() + " WHERE hold_id=@hold_id",
            connection,
            transaction);
        command.Parameters.AddWithValue("hold_id", NpgsqlDbType.Uuid, holdId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? ReadHold(reader) : null;
    }

    private static string SelectHoldSql(string alias = "")
    {
        var p = string.IsNullOrEmpty(alias) ? "" : alias + ".";
        return $"""
            SELECT {p}hold_id,{p}target_id,{p}physical_target,{p}namespace,{p}namespace_uid,{p}seal_epoch,
                   {p}guard_digest,{p}profile_digest,{p}registry_revision,{p}preparation_id,{p}reservation_id,
                   {p}request_fingerprint,{p}created_at
            FROM {Holds} {alias}
            """;
    }

    private static async Task<PlatformPolicyProofReceipt?> ReadReceiptAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        string targetId,
        Guid holdId,
        bool hasV6Fence,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            hasV6Fence
                ? $"""
                  SELECT receipt_id,hold_id,target_id,reservation_id,source_epoch,source_revision,
                         source_id,source_hash,intent_hash,compiler_id,evaluator_version,ceiling_version,
                         profile_digest,guard_digest,snapshot_id,spec_digest,post_write_resource_version,
                         object_uid,policy_generation,snapshot_json,request_fingerprint,evidence_at,
                         receipt_eligibility_version
                  FROM {Receipts}
                  WHERE target_id=@target_id AND hold_id=@hold_id
                  """
                : $"""
                  SELECT receipt_id,hold_id,target_id,reservation_id,source_epoch,source_revision,
                         source_id,source_hash,intent_hash,compiler_id,evaluator_version,ceiling_version,
                         profile_digest,guard_digest,snapshot_id,spec_digest,post_write_resource_version,
                         object_uid,policy_generation,snapshot_json,request_fingerprint,evidence_at,
                         'policy-receipt-eligibility-v1'::text AS receipt_eligibility_version
                  FROM {Receipts}
                  WHERE target_id=@target_id AND hold_id=@hold_id
                  """,
            connection,
            transaction);
        command.Parameters.AddWithValue("target_id", NpgsqlDbType.Text, targetId);
        command.Parameters.AddWithValue("hold_id", NpgsqlDbType.Uuid, holdId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? ReadReceipt(reader) : null;
    }

    private static PlatformPolicyProofHold ReadHold(NpgsqlDataReader reader) =>
        new(
            reader.GetGuid(0), reader.GetString(1), reader.GetString(2), reader.GetString(3),
            reader.GetString(4), reader.GetInt64(5), reader.GetString(6), reader.GetString(7),
            reader.GetInt64(8), reader.GetString(9), reader.GetGuid(10), reader.GetString(11),
            reader.GetFieldValue<DateTimeOffset>(12), false);

    private static PlatformPolicyProofReceipt ReadReceipt(NpgsqlDataReader reader) =>
        new(
            reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2), reader.GetGuid(3),
            reader.GetInt64(4), reader.GetInt64(5), reader.GetString(6), reader.GetString(7),
            reader.GetString(8), reader.GetString(9), reader.GetString(10), reader.GetString(11),
            reader.GetString(12), reader.GetString(13), reader.GetString(14), reader.GetString(15),
            reader.GetString(16), reader.GetString(17), reader.GetInt64(18), reader.GetString(19),
            reader.GetString(20), reader.GetFieldValue<DateTimeOffset>(21), false,
            reader.GetString(22));

    private static string Fingerprint(object value) =>
        Convert.ToHexString(SHA256.HashData(
            JsonSerializer.SerializeToUtf8Bytes(value, new JsonSerializerOptions(JsonSerializerDefaults.Web))))
            .ToLowerInvariant();

    private static void Validate(PlatformPolicyProofHoldRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        ValidateText(request.TargetId, 256, "target ID");
        ValidateText(request.PhysicalTarget, 512, "physical target");
        ValidateText(request.Namespace, 63, "namespace");
        ValidateText(request.NamespaceUid, 128, "namespace UID");
        ValidateText(request.GuardDigest, 64, "guard digest");
        ValidateText(request.ProfileDigest, 64, "profile digest");
        ValidateText(request.PreparationId, 256, "preparation ID");
        if (request.HoldId == Guid.Empty || request.ReservationId == Guid.Empty ||
            request.SealEpoch <= 0 || request.RegistryRevision <= 0)
            throw new PlatformPolicyProofException(
                "policy_fence_unavailable", "The durable policy hold is incomplete.");
        if (!IsSha256(request.GuardDigest) || !IsSha256(request.ProfileDigest))
            throw new PlatformPolicyProofException(
                "policy_fence_unavailable", "The enrollment or guard digest is malformed.");
    }

    private static void Validate(PlatformPolicyProofReceiptRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        ValidateText(request.TargetId, 256, "target ID");
        ValidateText(request.SourceId, 256, "source ID");
        ValidateText(request.CompilerId, 128, "compiler ID");
        ValidateText(request.EvaluatorVersion, 128, "evaluator version");
        ValidateText(request.CeilingVersion, 128, "ceiling version");
        ValidateText(request.PostWriteResourceVersion, 256, "resource version");
        ValidateText(request.ObjectUid, 128, "object UID");
        PlatformPolicyProofSnapshot.ValidateSize(request.SnapshotJson);
        foreach (var hash in new[]
                 {
                     request.SourceHash, request.IntentHash, request.ProfileDigest, request.GuardDigest,
                     request.SnapshotId, request.SpecDigest,
                 })
            if (!IsSha256(hash))
                throw new PlatformPolicyProofException(
                    "policy_fence_unavailable", "A proof receipt hash is malformed.");
        try
        {
            using var snapshot = JsonDocument.Parse(request.SnapshotJson);
            if (snapshot.RootElement.ValueKind != JsonValueKind.Object)
                throw new JsonException();
        }
        catch (JsonException)
        {
            throw new PlatformPolicyProofException(
                "policy_semantics_unsupported", "The retained policy snapshot is malformed.");
        }
        if (request.ReceiptId == Guid.Empty || request.HoldId == Guid.Empty ||
            request.ReservationId == Guid.Empty || request.SourceEpoch <= 0 ||
            request.SourceRevision <= 0 || request.PolicyGeneration <= 0)
            throw new PlatformPolicyProofException(
                "policy_fence_unavailable", "The policy proof receipt is incomplete.");
    }

    private static void ValidateText(string value, int maximum, string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value, name);
        if (value.Length > maximum || value.Any(character => char.IsControl(character)))
            throw new PlatformPolicyProofException(
                "policy_fence_unavailable", $"The {name} is malformed.");
    }

    private static async Task BindHoldToActiveClaimAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        PlatformPolicyProofHoldRequest request,
        CancellationToken cancellationToken)
    {
        Guid? claimId = null;
        Guid? freezeId = null;
        Guid? reservationId = null;
        Guid? currentHoldId = null;
        string? prepId = null;
        long regRev = 0;
        string? freezeState = null;
        string? physicalTarget = null;
        string? namespaceUid = null;
        long sealEpoch = 0;
        string? guardDigest = null;
        string? profileDigest = null;

        await using (var selectCmd = new NpgsqlCommand(
            """
            SELECT c.claim_id, c.freeze_id, c.reservation_id, c.hold_id,
                   f.preparation_id::text, f.registry_revision, f.state,
                   c.physical_target, c.namespace_uid, c.seal_epoch, c.guard_digest, c.profile_digest
            FROM environment.platform_policy_active_claims c
            JOIN environment.platform_policy_freezes f ON f.freeze_id = c.freeze_id
            WHERE c.target_id = @target_id
            FOR UPDATE OF c
            """,
            connection,
            transaction))
        {
            selectCmd.Parameters.AddWithValue("target_id", NpgsqlDbType.Text, request.TargetId);
            await using var reader = await selectCmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                claimId = reader.GetGuid(0);
                freezeId = reader.GetGuid(1);
                reservationId = reader.GetGuid(2);
                currentHoldId = reader.IsDBNull(3) ? null : reader.GetGuid(3);
                prepId = reader.GetString(4);
                regRev = reader.GetInt64(5);
                freezeState = reader.GetString(6);
                physicalTarget = reader.GetString(7);
                namespaceUid = reader.GetString(8);
                sealEpoch = reader.GetInt64(9);
                guardDigest = reader.GetString(10);
                profileDigest = reader.GetString(11);
            }
        }

        if (claimId is null)
            return;

        if (freezeState != "Active" ||
            prepId != request.PreparationId ||
            regRev != request.RegistryRevision ||
            reservationId != request.ReservationId ||
            physicalTarget != request.PhysicalTarget ||
            namespaceUid != request.NamespaceUid ||
            sealEpoch != request.SealEpoch ||
            guardDigest != request.GuardDigest ||
            profileDigest != request.ProfileDigest)
        {
            throw new PlatformPolicyProofException(
                "policy_fence_conflict", "The hold does not match the active freeze claim.");
        }

        if (currentHoldId is not null)
        {
            if (currentHoldId != request.HoldId)
                throw new PlatformPolicyProofException(
                    "policy_fence_conflict", "The active claim is already bound to a different hold.");
            return;
        }

        await using var updateCmd = new NpgsqlCommand(
            """
            UPDATE environment.platform_policy_active_claims
            SET hold_id = @hold_id
            WHERE claim_id = @claim_id
              AND freeze_id = @freeze_id
              AND target_id = @target_id
              AND reservation_id = @reservation_id
              AND hold_id IS NULL
            """,
            connection,
            transaction);
        updateCmd.Parameters.AddWithValue("hold_id", NpgsqlDbType.Uuid, request.HoldId);
        updateCmd.Parameters.AddWithValue("claim_id", NpgsqlDbType.Uuid, claimId.Value);
        updateCmd.Parameters.AddWithValue("freeze_id", NpgsqlDbType.Uuid, freezeId!.Value);
        updateCmd.Parameters.AddWithValue("target_id", NpgsqlDbType.Text, request.TargetId);
        updateCmd.Parameters.AddWithValue("reservation_id", NpgsqlDbType.Uuid, request.ReservationId);
        if (await updateCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) != 1)
            throw new PlatformPolicyProofException(
                "policy_fence_conflict", "The active claim could not bind the policy hold.");
    }

    private static bool IsValidProofSnapshotJson(string snapshotJson, string snapshotId, string namespaceUid)
    {
        try
        {
            using var doc = JsonDocument.Parse(snapshotJson);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return false;
            if (!root.TryGetProperty("schemaVersion", out var sv) || sv.ValueKind != JsonValueKind.Number || sv.GetInt32() != 1)
                return false;
            if (!root.TryGetProperty("SnapshotId", out var sid) || sid.GetString() != snapshotId)
                return false;
            if (!root.TryGetProperty("NamespaceUid", out var nsu) || nsu.GetString() != namespaceUid)
                return false;
            if (!root.TryGetProperty("listResourceVersions", out var lrv) || lrv.ValueKind != JsonValueKind.Object)
                return false;
            if (!root.TryGetProperty("policies", out var policies) || policies.ValueKind != JsonValueKind.Array || policies.GetArrayLength() < 1)
                return false;
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool IsSha256(string value) =>
        value.Length == 64 && value.All(character =>
            char.IsAsciiDigit(character) || character is >= 'a' and <= 'f');
}
