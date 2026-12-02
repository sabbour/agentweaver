using System.Collections.Immutable;
using System.Data;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
using NpgsqlTypes;

namespace Agentweaver.Projects.Config;

internal sealed class ProjectGovernanceDecisionStore(
    IDbContextFactory<ProjectsConfigDbContext> contextFactory,
    TimeProvider timeProvider)
{
    private const string OutboxEventType = "project.governance_decision_appended.v1";
    private static readonly string GenesisHash = new('0', 64);
    private static readonly JsonSerializerOptions OutboxJsonOptions = new(JsonSerializerDefaults.Web);

    internal async Task<ProjectGovernanceDecisionReceipt> AppendWithCurrentHeadAsync(
        NativeAcsPolicyScopeType scopeType,
        string scopeId,
        string resourceType,
        string resourceId,
        string idempotencyKey,
        ProjectGovernanceDecisionInput decision,
        CancellationToken cancellationToken)
    {
        ProjectConfigException? lastConflict = null;
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var head = await ReadHeadAsync(
                scopeType, scopeId, resourceType, resourceId, cancellationToken).ConfigureAwait(false);
            try
            {
                return await AppendAsync(
                    new ProjectGovernanceDecisionAppendRequest(
                        scopeType,
                        scopeId,
                        resourceType,
                        resourceId,
                        head.Sequence,
                        head.FenceGeneration,
                        head.HeadHash,
                        idempotencyKey,
                        decision),
                    cancellationToken).ConfigureAwait(false);
            }
            catch (ProjectConfigException exception) when (exception.StatusCode == StatusCodes.Status409Conflict)
            {
                lastConflict = exception;
            }
        }

        throw lastConflict ?? ProjectConfigException.Conflict("The governance decision stream head changed.");
    }

    private async Task<ProjectGovernanceDecisionStreamHeadSnapshot> ReadHeadAsync(
        NativeAcsPolicyScopeType scopeType,
        string scopeId,
        string resourceType,
        string resourceId,
        CancellationToken cancellationToken)
    {
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var head = await db.GovernanceDecisionStreamHeads.AsNoTracking()
            .SingleOrDefaultAsync(item =>
                item.ScopeType == scopeType &&
                item.ScopeId == scopeId &&
                item.ResourceType == resourceType &&
                item.ResourceId == resourceId,
                cancellationToken)
            .ConfigureAwait(false);
        return head is null
            ? new ProjectGovernanceDecisionStreamHeadSnapshot(0, 0, GenesisHash)
            : new ProjectGovernanceDecisionStreamHeadSnapshot(
                head.Sequence, head.FenceGeneration, head.HeadHash);
    }

    internal async Task<ProjectGovernanceDecisionReceipt> AppendWithCurrentHeadInTransactionAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        NativeAcsPolicyScopeType scopeType,
        string scopeId,
        string resourceType,
        string resourceId,
        string idempotencyKey,
        ProjectGovernanceDecisionInput decision,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(transaction);
        ValidateStreamAndIdempotencyKey(scopeType, scopeId, resourceType, resourceId, idempotencyKey);
        var normalizedDecision = ProjectGovernanceDecisionCanonicalJson.NormalizeAndValidate(decision);
        var requestDigest = ProjectGovernanceDecisionCanonicalJson.Digest(
            ProjectGovernanceDecisionCanonicalJson.Serialize(normalizedDecision));

        return await AppendCoreAsync(
            connection,
            transaction,
            scopeType,
            scopeId,
            resourceType,
            resourceId,
            idempotencyKey,
            normalizedDecision,
            requestDigest,
            expectedSequence: null,
            expectedFenceGeneration: null,
            expectedHeadHash: null,
            cancellationToken).ConfigureAwait(false);
    }

    internal async Task<ProjectGovernanceDecisionReceipt> AppendAsync(
        ProjectGovernanceDecisionAppendRequest request,
        CancellationToken cancellationToken)
    {
        ValidateRequest(request);
        var decision = ProjectGovernanceDecisionCanonicalJson.NormalizeAndValidate(request.Decision);
        var requestDigest = ProjectGovernanceDecisionCanonicalJson.Digest(
            ProjectGovernanceDecisionCanonicalJson.Serialize(decision));

        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await db.Database
            .BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken)
            .ConfigureAwait(false);
        var connection = (NpgsqlConnection)db.Database.GetDbConnection();
        var npgsqlTransaction = (NpgsqlTransaction)transaction.GetDbTransaction();

        var receipt = await AppendCoreAsync(
            connection,
            npgsqlTransaction,
            request.ScopeType,
            request.ScopeId,
            request.ResourceType,
            request.ResourceId,
            request.IdempotencyKey,
            decision,
            requestDigest,
            request.ExpectedSequence,
            request.ExpectedFenceGeneration,
            request.ExpectedHeadHash,
            cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return receipt;
    }

    private async Task<ProjectGovernanceDecisionReceipt> AppendCoreAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction npgsqlTransaction,
        NativeAcsPolicyScopeType scopeType,
        string scopeId,
        string resourceType,
        string resourceId,
        string idempotencyKey,
        ProjectGovernanceDecisionInput decision,
        string requestDigest,
        long? expectedSequence,
        long? expectedFenceGeneration,
        string? expectedHeadHash,
        CancellationToken cancellationToken)
    {
        try
        {
            var replay = await FindReplayAsync(
                    connection, npgsqlTransaction, scopeType, scopeId, resourceType, resourceId,
                    idempotencyKey, requestDigest, cancellationToken)
                .ConfigureAwait(false);
            if (replay is not null)
                return replay;

            await using (var initialize = new NpgsqlCommand("""
                INSERT INTO projects_config.project_governance_decision_stream_heads
                    (scope_type, scope_id, resource_type, resource_id, sequence, fence_generation, head_hash, updated_at)
                VALUES (@scope_type, @scope_id, @resource_type, @resource_id, 0, 0, @genesis_hash, @now)
                ON CONFLICT (scope_type, scope_id, resource_type, resource_id) DO NOTHING
                """, connection, npgsqlTransaction))
            {
                AddStreamParameters(initialize, scopeType, scopeId, resourceType, resourceId);
                initialize.Parameters.AddWithValue("genesis_hash", GenesisHash);
                initialize.Parameters.AddWithValue("now", timeProvider.GetUtcNow());
                await initialize.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            long sequence;
            long fence;
            string headHash;
            await using (var readHead = new NpgsqlCommand("""
                SELECT sequence, fence_generation, head_hash
                FROM projects_config.project_governance_decision_stream_heads
                WHERE scope_type = @scope_type AND scope_id = @scope_id
                  AND resource_type = @resource_type AND resource_id = @resource_id
                FOR UPDATE
                """, connection, npgsqlTransaction))
            {
                AddStreamParameters(readHead, scopeType, scopeId, resourceType, resourceId);
                await using var reader = await readHead.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                    throw new InvalidOperationException("The governance decision stream head was not created.");
                sequence = reader.GetInt64(0);
                fence = reader.GetInt64(1);
                headHash = reader.GetString(2);
            }

            if (expectedSequence.HasValue &&
                (sequence != expectedSequence.Value ||
                 fence != expectedFenceGeneration!.Value ||
                 !string.Equals(headHash, expectedHeadHash, StringComparison.Ordinal)))
                throw ProjectConfigException.Conflict("The governance decision stream head changed.");

            var nextSequence = checked(sequence + 1);
            var nextFence = checked(fence + 1);
            var decisionId = Guid.NewGuid();
            var now = timeProvider.GetUtcNow();
            var record = new ProjectGovernanceDecisionV1(
                SchemaVersion: 1,
                DecisionId: decisionId,
                ScopeType: scopeType.ToString(),
                ScopeId: scopeId,
                ResourceType: resourceType,
                ResourceId: resourceId,
                Sequence: nextSequence,
                PreviousHash: headHash,
                RecordedAt: now,
                Decision: decision);
            var canonicalRecord = ProjectGovernanceDecisionCanonicalJson.Serialize(record);
            if (canonicalRecord.Length > ProjectGovernanceDecisionCanonicalJson.MaximumCanonicalBytes)
                throw new ArgumentException("Canonical decision record exceeds 65536 bytes.", nameof(decision));
            var recordHash = ProjectGovernanceDecisionCanonicalJson.ChainHash(headHash, canonicalRecord);

            await using (var insertRecord = new NpgsqlCommand("""
                INSERT INTO projects_config.project_governance_decisions
                    (scope_type, scope_id, resource_type, resource_id, sequence, decision_id,
                     idempotency_key, request_digest, previous_hash, record_hash, canonical_record, recorded_at)
                VALUES
                    (@scope_type, @scope_id, @resource_type, @resource_id, @sequence, @decision_id,
                     @idempotency_key, @request_digest, @previous_hash, @record_hash, @canonical_record, @recorded_at)
                """, connection, npgsqlTransaction))
            {
                AddStreamParameters(insertRecord, scopeType, scopeId, resourceType, resourceId);
                insertRecord.Parameters.AddWithValue("sequence", nextSequence);
                insertRecord.Parameters.AddWithValue("decision_id", decisionId);
                insertRecord.Parameters.AddWithValue("idempotency_key", idempotencyKey);
                insertRecord.Parameters.AddWithValue("request_digest", requestDigest);
                insertRecord.Parameters.AddWithValue("previous_hash", headHash);
                insertRecord.Parameters.AddWithValue("record_hash", recordHash);
                insertRecord.Parameters.AddWithValue("canonical_record", NpgsqlDbType.Bytea, canonicalRecord);
                insertRecord.Parameters.AddWithValue("recorded_at", now);
                await insertRecord.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            var outboxPayload = JsonSerializer.Serialize(new
            {
                schemaVersion = 1,
                decisionId,
                scopeType = scopeType.ToString(),
                scopeId,
                resourceType,
                resourceId,
                sequence = nextSequence,
                recordHash,
            }, OutboxJsonOptions);
            await using (var insertOutbox = new NpgsqlCommand("""
                INSERT INTO projects_config.project_governance_decision_outbox
                    (outbox_id, decision_id, event_type, sequence, record_hash, payload, created_at)
                VALUES (@outbox_id, @decision_id, @event_type, @sequence, @record_hash, @payload, @created_at)
                """, connection, npgsqlTransaction))
            {
                insertOutbox.Parameters.AddWithValue("outbox_id", decisionId);
                insertOutbox.Parameters.AddWithValue("decision_id", decisionId);
                insertOutbox.Parameters.AddWithValue("event_type", OutboxEventType);
                insertOutbox.Parameters.AddWithValue("sequence", nextSequence);
                insertOutbox.Parameters.AddWithValue("record_hash", recordHash);
                insertOutbox.Parameters.AddWithValue("payload", NpgsqlDbType.Jsonb, outboxPayload);
                insertOutbox.Parameters.AddWithValue("created_at", now);
                await insertOutbox.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await using (var advanceHead = new NpgsqlCommand("""
                UPDATE projects_config.project_governance_decision_stream_heads
                SET sequence = @next_sequence, fence_generation = @next_fence,
                    head_hash = @record_hash, updated_at = @now
                WHERE scope_type = @scope_type AND scope_id = @scope_id
                  AND resource_type = @resource_type AND resource_id = @resource_id
                  AND sequence = @expected_sequence AND fence_generation = @expected_fence
                  AND head_hash = @expected_hash
                """, connection, npgsqlTransaction))
            {
                AddStreamParameters(advanceHead, scopeType, scopeId, resourceType, resourceId);
                advanceHead.Parameters.AddWithValue("next_sequence", nextSequence);
                advanceHead.Parameters.AddWithValue("next_fence", nextFence);
                advanceHead.Parameters.AddWithValue("record_hash", recordHash);
                advanceHead.Parameters.AddWithValue("now", now);
                advanceHead.Parameters.AddWithValue("expected_sequence", sequence);
                advanceHead.Parameters.AddWithValue("expected_fence", fence);
                advanceHead.Parameters.AddWithValue("expected_hash", headHash);
                if (await advanceHead.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) != 1)
                    throw ProjectConfigException.Conflict("The governance decision stream head changed.");
            }

            return new(decisionId, decisionId, nextSequence, nextFence, headHash, recordHash, Replayed: false);
        }
        catch (PostgresException exception) when (exception.SqlState is
            PostgresErrorCodes.SerializationFailure or PostgresErrorCodes.DeadlockDetected or PostgresErrorCodes.UniqueViolation)
        {
            throw ProjectConfigException.Conflict("The governance decision append conflicted with another request.");
        }
    }

    private static async Task<ProjectGovernanceDecisionReceipt?> FindReplayAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        NativeAcsPolicyScopeType scopeType,
        string scopeId,
        string resourceType,
        string resourceId,
        string idempotencyKey,
        string requestDigest,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            SELECT decision_id, sequence, previous_hash, record_hash, request_digest
            FROM projects_config.project_governance_decisions
            WHERE scope_type = @scope_type AND scope_id = @scope_id
              AND resource_type = @resource_type AND resource_id = @resource_id
              AND idempotency_key = @idempotency_key
            """, connection, transaction);
        AddStreamParameters(command, scopeType, scopeId, resourceType, resourceId);
        command.Parameters.AddWithValue("idempotency_key", idempotencyKey);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            return null;
        if (!string.Equals(reader.GetString(4), requestDigest, StringComparison.Ordinal))
            throw ProjectConfigException.Conflict("The governance decision idempotency key was reused for changed content.");
        var id = reader.GetGuid(0);
        var sequence = reader.GetInt64(1);
        return new(id, id, sequence, sequence, reader.GetString(2), reader.GetString(3), Replayed: true);
    }

    private static void AddStreamParameters(
        NpgsqlCommand command,
        NativeAcsPolicyScopeType scopeType,
        string scopeId,
        string resourceType,
        string resourceId)
    {
        command.Parameters.AddWithValue("scope_type", scopeType.ToString());
        command.Parameters.AddWithValue("scope_id", scopeId);
        command.Parameters.AddWithValue("resource_type", resourceType);
        command.Parameters.AddWithValue("resource_id", resourceId);
    }

    private static void ValidateStreamAndIdempotencyKey(
        NativeAcsPolicyScopeType scopeType,
        string scopeId,
        string resourceType,
        string resourceId,
        string idempotencyKey)
    {
        if (!Enum.IsDefined(scopeType) ||
            string.IsNullOrWhiteSpace(scopeId) || scopeId.Length > 256 ||
            (scopeType == NativeAcsPolicyScopeType.Platform &&
             scopeId != ProjectAuthorizationOwner.PlatformResourceId) ||
            string.IsNullOrWhiteSpace(resourceType) || resourceType.Length > 64 ||
            string.IsNullOrWhiteSpace(resourceId) || resourceId.Length > 256 ||
            string.IsNullOrWhiteSpace(idempotencyKey) || idempotencyKey.Length > 128)
            throw new ArgumentException("Governance decision stream identity or idempotency key is invalid.");
    }

    private static void ValidateRequest(ProjectGovernanceDecisionAppendRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        ValidateStreamAndIdempotencyKey(
            request.ScopeType, request.ScopeId, request.ResourceType, request.ResourceId, request.IdempotencyKey);
        if (request.ExpectedSequence < 0 || request.ExpectedFenceGeneration < 0 ||
            !ProjectGovernanceDecisionCanonicalJson.IsSha256(request.ExpectedHeadHash))
            throw new ArgumentException("Governance decision stream identity, fence, or idempotency key is invalid.", nameof(request));
    }

    internal static ProjectConfigException HistoryRequestInvalid() =>
        ProjectConfigException.Invalid(
            "governance_decision_history_request_invalid",
            "The governance decision history request is invalid.");

    internal static string ParseRequiredResourceFilter(string? value, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value) ||
            value.Length > maxLength ||
            value.Trim().Length != value.Length)
            throw HistoryRequestInvalid();
        return value;
    }

    internal static int ParseHistoryPageSize(string? value)
    {
        if (value is null)
            return 20;
        if (value.Length == 0 ||
            (value.Length > 1 && value[0] == '0') ||
            value.Any(character => character is < '0' or > '9') ||
            !int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var pageSize) ||
            pageSize is < 1 or > 100)
            throw HistoryRequestInvalid();
        return pageSize;
    }

    internal static long? ParseBeforeSequence(string? value)
    {
        if (value is null)
            return null;
        if (value.Length == 0 ||
            (value.Length > 1 && value[0] == '0') ||
            value.Any(character => character is < '0' or > '9') ||
            !long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var sequence) ||
            sequence <= 0)
            throw HistoryRequestInvalid();
        return sequence;
    }

    internal static Guid? ParseOptionalGuidFilter(string? value)
    {
        if (value is null)
            return null;
        if (!Guid.TryParseExact(value, "D", out var parsed) || parsed == Guid.Empty)
            throw HistoryRequestInvalid();
        return parsed;
    }

    internal async Task<ProjectGovernanceDecisionHistoryPage> ReadHistoryAsync(
        NativeAcsPolicyScopeType scopeType,
        string scopeId,
        string resourceType,
        string resourceId,
        int pageSize,
        long? beforeSequence,
        CancellationToken cancellationToken,
        Guid? requestId = null,
        Guid? preparationId = null)
    {
        if (!Enum.IsDefined(scopeType) ||
            string.IsNullOrWhiteSpace(scopeId) || scopeId.Length > 256 ||
            (scopeType == NativeAcsPolicyScopeType.Platform &&
             scopeId != ProjectAuthorizationOwner.PlatformResourceId))
            throw HistoryRequestInvalid();
        resourceType = ParseRequiredResourceFilter(resourceType, 64);
        resourceId = ParseRequiredResourceFilter(resourceId, 256);
        if (pageSize is < 1 or > 100 || beforeSequence is <= 0 ||
            requestId == Guid.Empty || preparationId == Guid.Empty)
            throw HistoryRequestInvalid();

        if (beforeSequence == 1)
            return new ProjectGovernanceDecisionHistoryPage(
                scopeType, scopeId, resourceType, resourceId, [], null);

        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        await db.Database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var connection = (NpgsqlConnection)db.Database.GetDbConnection();
            var filterByAttempt = requestId.HasValue || preparationId.HasValue;
            var sql = """
                  SELECT sequence, decision_id, previous_hash, record_hash, recorded_at, canonical_record
                  FROM projects_config.project_governance_decisions
                  WHERE scope_type = @scope_type
                    AND scope_id = @scope_id
                    AND resource_type = @resource_type
                    AND resource_id = @resource_id
                """
                + (beforeSequence.HasValue ? "\n  AND sequence < @before_sequence" : string.Empty)
                + (requestId.HasValue
                    ? "\n  AND (pg_catalog.convert_from(canonical_record, 'UTF8')::jsonb->'decision'->>'requestId') = @request_id"
                    : string.Empty)
                + (preparationId.HasValue
                    ? "\n  AND (pg_catalog.convert_from(canonical_record, 'UTF8')::jsonb->'decision'->>'ownerReceiptId') = @preparation_id"
                    : string.Empty)
                + """

                  ORDER BY sequence DESC
                  LIMIT @limit
                  """;

            await using var command = new NpgsqlCommand(sql, connection);
            command.Parameters.AddWithValue("scope_type", scopeType.ToString());
            command.Parameters.AddWithValue("scope_id", scopeId);
            command.Parameters.AddWithValue("resource_type", resourceType);
            command.Parameters.AddWithValue("resource_id", resourceId);
            if (beforeSequence.HasValue)
                command.Parameters.Add("before_sequence", NpgsqlDbType.Bigint).Value = beforeSequence.Value;
            if (requestId.HasValue)
                command.Parameters.AddWithValue("request_id", NpgsqlDbType.Text, requestId.Value.ToString("N"));
            if (preparationId.HasValue)
                command.Parameters.AddWithValue("preparation_id", NpgsqlDbType.Text, preparationId.Value.ToString("N"));
            command.Parameters.Add("limit", NpgsqlDbType.Integer).Value = checked(pageSize + 1);

            var items = ImmutableArray.CreateBuilder<ProjectGovernanceDecisionHistoryItem>(pageSize);
            var hasMore = false;
            ProjectGovernanceDecisionHistoryItem? previousInPage = null;

            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                if (items.Count == pageSize)
                {
                    hasMore = true;
                    break;
                }

                var sequence = reader.GetInt64(0);
                var decisionId = reader.GetGuid(1);
                var previousHash = reader.GetString(2);
                var recordHash = reader.GetString(3);
                var recordedAt = reader.GetFieldValue<DateTimeOffset>(4).ToUniversalTime();
                var canonicalRecord = reader.GetFieldValue<byte[]>(5);

                var record = VerifyAndReadRecord(
                    scopeType, scopeId, resourceType, resourceId,
                    sequence, decisionId, previousHash, recordHash, recordedAt, canonicalRecord);

                if (requestId.HasValue &&
                    !string.Equals(record.Decision.RequestId, requestId.Value.ToString("N"), StringComparison.Ordinal))
                    throw CorruptRecord();
                if (preparationId.HasValue &&
                    !string.Equals(record.Decision.OwnerReceiptId, preparationId.Value.ToString("N"), StringComparison.Ordinal))
                    throw CorruptRecord();

                if (previousInPage is not null &&
                    (filterByAttempt
                        ? previousInPage.Sequence <= sequence
                        : (previousInPage.Sequence != sequence + 1 ||
                           !string.Equals(previousInPage.PreviousHash, recordHash, StringComparison.Ordinal))))
                    throw CorruptRecord();

                var item = ToHistoryItem(decisionId, sequence, previousHash, recordHash, recordedAt, record);
                items.Add(item);
                previousInPage = item;
            }

            return new ProjectGovernanceDecisionHistoryPage(
                scopeType,
                scopeId,
                resourceType,
                resourceId,
                items.ToImmutable(),
                hasMore ? items[^1].Sequence : null);
        }
        finally
        {
            await db.Database.CloseConnectionAsync().ConfigureAwait(false);
        }
    }

    internal static async Task<ProjectGovernanceDecisionHistoryItem?> FindVerifiedStreamMatchInTransactionAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        NativeAcsPolicyScopeType scopeType,
        string scopeId,
        string resourceType,
        string resourceId,
        Func<ProjectGovernanceDecisionHistoryItem, bool> predicate,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(transaction);
        ArgumentNullException.ThrowIfNull(predicate);

        long? headSequence = null;
        string? headHash = null;
        await using (var headCommand = new NpgsqlCommand(
            """
            SELECT sequence, head_hash
            FROM projects_config.project_governance_decision_stream_heads
            WHERE scope_type = @scope_type
              AND scope_id = @scope_id
              AND resource_type = @resource_type
              AND resource_id = @resource_id
            """,
            connection,
            transaction))
        {
            AddStreamParameters(headCommand, scopeType, scopeId, resourceType, resourceId);
            await using var headReader = await headCommand.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (await headReader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                headSequence = headReader.GetInt64(0);
                headHash = headReader.GetString(1);
            }
        }

        await using var command = new NpgsqlCommand(
            """
            SELECT sequence, decision_id, previous_hash, record_hash, recorded_at, canonical_record
            FROM projects_config.project_governance_decisions
            WHERE scope_type = @scope_type
              AND scope_id = @scope_id
              AND resource_type = @resource_type
              AND resource_id = @resource_id
            ORDER BY sequence DESC
            """,
            connection,
            transaction);
        AddStreamParameters(command, scopeType, scopeId, resourceType, resourceId);

        ProjectGovernanceDecisionHistoryItem? match = null;
        ProjectGovernanceDecisionHistoryItem? previousInStream = null;

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var sequence = reader.GetInt64(0);
            var decisionId = reader.GetGuid(1);
            var previousHash = reader.GetString(2);
            var recordHash = reader.GetString(3);
            var recordedAt = reader.GetFieldValue<DateTimeOffset>(4).ToUniversalTime();
            var canonicalRecord = reader.GetFieldValue<byte[]>(5);

            var record = VerifyAndReadRecord(
                scopeType, scopeId, resourceType, resourceId,
                sequence, decisionId, previousHash, recordHash, recordedAt, canonicalRecord);

            if (previousInStream is null)
            {
                if (headSequence is null || headHash is null ||
                    sequence != headSequence.Value ||
                    !string.Equals(recordHash, headHash, StringComparison.Ordinal))
                {
                    throw CorruptRecord();
                }
            }
            else if (previousInStream.Sequence != sequence + 1 ||
                     !string.Equals(previousInStream.PreviousHash, recordHash, StringComparison.Ordinal))
            {
                throw CorruptRecord();
            }

            var item = ToHistoryItem(decisionId, sequence, previousHash, recordHash, recordedAt, record);
            if (match is null && predicate(item))
                match = item;
            previousInStream = item;
        }

        if (previousInStream is null)
        {
            if (headSequence is > 0)
                throw CorruptRecord();
            return null;
        }

        if (previousInStream.Sequence != 1)
            throw CorruptRecord();

        return match;
    }

    private static ProjectGovernanceDecisionV1 VerifyAndReadRecord(
        NativeAcsPolicyScopeType scopeType,
        string scopeId,
        string resourceType,
        string resourceId,
        long sequence,
        Guid decisionId,
        string previousHash,
        string recordHash,
        DateTimeOffset recordedAt,
        byte[] canonicalRecord)
    {
        if (sequence <= 0 ||
            !ProjectGovernanceDecisionCanonicalJson.IsSha256(previousHash) ||
            !ProjectGovernanceDecisionCanonicalJson.IsSha256(recordHash) ||
            (sequence == 1 && !string.Equals(previousHash, GenesisHash, StringComparison.Ordinal)) ||
            !ProjectGovernanceDecisionCanonicalJson.TryDeserializeRecord(canonicalRecord, out var record) ||
            record is null ||
            record.SchemaVersion != 1 ||
            !string.Equals(record.ScopeType, scopeType.ToString(), StringComparison.Ordinal) ||
            !string.Equals(record.ScopeId, scopeId, StringComparison.Ordinal) ||
            !string.Equals(record.ResourceType, resourceType, StringComparison.Ordinal) ||
            !string.Equals(record.ResourceId, resourceId, StringComparison.Ordinal) ||
            record.Sequence != sequence ||
            record.DecisionId != decisionId ||
            !string.Equals(record.PreviousHash, previousHash, StringComparison.Ordinal) ||
            Math.Abs((record.RecordedAt.ToUniversalTime() - recordedAt).Ticks) > TimeSpan.TicksPerMicrosecond ||
            !string.Equals(
                ProjectGovernanceDecisionCanonicalJson.ChainHash(previousHash, canonicalRecord),
                recordHash,
                StringComparison.Ordinal))
        {
            throw CorruptRecord();
        }

        return record;
    }

    private static ProjectGovernanceDecisionHistoryItem ToHistoryItem(
        Guid decisionId,
        long sequence,
        string previousHash,
        string recordHash,
        DateTimeOffset recordedAt,
        ProjectGovernanceDecisionV1 record) =>
        new(
            decisionId,
            sequence,
            previousHash,
            recordHash,
            recordedAt,
            new ProjectGovernanceDecisionDetailView(
                record.Decision.DecisionType,
                record.Decision.Outcome,
                record.Decision.ApprovalState,
                record.Decision.PolicyRevision,
                record.Decision.PolicyArtifactSha256,
                record.Decision.SelectedRule,
                record.Decision.InterventionPoint,
                record.Decision.RequestId,
                record.Decision.ActionId,
                record.Decision.RunId,
                record.Decision.AgentId,
                record.Decision.RoleId,
                record.Decision.HumanEntraOid,
                record.Decision.TenantId,
                record.Decision.BrokerIssuer,
                record.Decision.BrokerSubject,
                record.Decision.EffectiveRoleRevisions,
                record.Decision.OwnerReceiptId,
                record.Decision.OwnerReceiptPosition,
                record.Decision.CompilerGeneration,
                record.Decision.ApplicationGeneration,
                record.Decision.CorrelationId,
                record.Decision.DecidedAt));

    private static ProjectConfigException CorruptRecord() =>
        new(
            "governance_decision_corrupt",
            "A stored governance decision record failed its integrity check.",
            StatusCodes.Status500InternalServerError);
}
