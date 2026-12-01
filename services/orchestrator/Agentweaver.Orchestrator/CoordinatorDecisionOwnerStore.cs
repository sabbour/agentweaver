using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Agentweaver.Abstractions;
using Agentweaver.Orchestrator.Core;
using Microsoft.AspNetCore.Http;
using Npgsql;
using NpgsqlTypes;

namespace Agentweaver.Orchestrator;

/// <summary>
/// Persists coordinator decision transitions, gates, action grants, and their outbox events.
/// </summary>
internal sealed class CoordinatorDecisionOwnerStore
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 32
    };

    private readonly NpgsqlDataSource _dataSource;
    private readonly string _schema;
    private readonly string _runs;
    private readonly string _sessions;
    private readonly string _decisions;
    private readonly string _gates;
    private readonly string _grants;
    private readonly string _sourceControlPins;
    private readonly string _sourceControlIntents;
    private readonly string _outbox;
    private readonly string _promotions;
    private readonly string _dispatches;
    private readonly TimeProvider _timeProvider;
    private readonly CoordinatorRunSelectionContextStore _runSelectionContexts;

    /// <summary>
    /// Creates the decision store for one validated schema and its run-selection context owner.
    /// </summary>
    /// <exception cref="ArgumentException">The schema name is invalid or reserved.</exception>
    public CoordinatorDecisionOwnerStore(
        NpgsqlDataSource dataSource,
        string schema,
        CoordinatorRunSelectionContextStore runSelectionContexts,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(dataSource);
        ArgumentNullException.ThrowIfNull(runSelectionContexts);
        if (schema is null ||
            !System.Text.RegularExpressions.Regex.IsMatch(
                schema, "^[a-z][a-z0-9_]{0,62}\\z",
                System.Text.RegularExpressions.RegexOptions.CultureInvariant) ||
            schema is "public" or "pg_catalog" or "information_schema" ||
            schema.StartsWith("pg_", StringComparison.Ordinal))
            throw new ArgumentException("A non-reserved lowercase schema identifier is required.", nameof(schema));

        _dataSource = dataSource;
        var quotedSchema = $"\"{schema}\"";
        _schema = quotedSchema;
        _runs = $"{quotedSchema}.accepted_runs";
        _sessions = $"{quotedSchema}.coordination_sessions";
        _decisions = $"{quotedSchema}.coordinator_decisions";
        _gates = $"{quotedSchema}.coordinator_gates";
        _grants = $"{quotedSchema}.executable_action_grants";
        _sourceControlPins = $"{quotedSchema}.source_control_repository_pins";
        _sourceControlIntents = $"{quotedSchema}.source_control_merge_intents";
        _outbox = $"{quotedSchema}.coordinator_decision_outbox";
        _promotions = $"{quotedSchema}.backlog_plan_promotions";
        _dispatches = $"{quotedSchema}.maf_execution_dispatches";
        _runSelectionContexts = runSelectionContexts;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <summary>
    /// Initializes or restores the decision state for an accepted root session.
    /// </summary>
    /// <remarks>A new root gets a version-one decision record and owner-issued grants in the same transaction.</remarks>
    public async Task<CoordinatorDecisionCurrentState> InitializeRootAsync(
        CoordinationActor actor,
        SessionIdentity identity,
        AuthorizedRunSelection selection,
        CancellationToken cancellationToken)
    {
        ValidateInput(actor, identity, selection);
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken)
            .ConfigureAwait(false);
        var initialized = await InitializeRootCoreAsync(
            connection, transaction, actor, identity, selection, null, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return initialized;
    }

    /// <summary>
    /// Initializes or restores decision state using the transaction that accepted the root session.
    /// </summary>
    internal async Task<CoordinatorDecisionCurrentState> InitializeRootInTransactionAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        CoordinationActor actor,
        SessionIdentity identity,
        AuthorizedRunSelection selection,
        WorkPlanRunSelectionContext? preparedSelectionContext,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(transaction);
        if (!ReferenceEquals(transaction.Connection, connection))
            throw new ArgumentException("The transaction must belong to the supplied connection.", nameof(transaction));
        ValidateInput(actor, identity, selection);
        return await InitializeRootCoreAsync(
            connection, transaction, actor, identity, selection, preparedSelectionContext, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Reads the owner binding, rehydrates the latest state, or writes the initial decision and grants.
    /// </summary>
    private async Task<CoordinatorDecisionCurrentState> InitializeRootCoreAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        CoordinationActor actor,
        SessionIdentity identity,
        AuthorizedRunSelection selection,
        WorkPlanRunSelectionContext? preparedSelectionContext,
        CancellationToken cancellationToken)
    {
        OwnerBinding binding;
        await using (var ownerLock = CreateOwnerBindingCommand(
                         connection,
                         transaction,
                         actor,
                         identity,
                         selection.Authorization.TenantId,
                         forUpdate: true))
        await using (var reader = await ownerLock.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                throw new CoordinationException(
                    "coordinator_session_unavailable", StatusCodes.Status404NotFound);
            binding = ReadOwnerBinding(
                reader, HashSelection(selection.Selection), selection.Authorization.TenantId);
        }

        var expectedBinding = CoordinatorDecisionBinding.Create(
            actor, identity, selection, binding.RunFence);
        var latest = await ReadLatestDecisionAsync(
            connection, transaction, identity, cancellationToken).ConfigureAwait(false);
        if (latest is not null)
        {
            var existing = await RestoreEnvelopeAsync(
                latest.Envelope,
                expectedBinding,
                selection.Selection,
                cancellationToken,
                preparedSelectionContext).ConfigureAwait(false);
            if (!existing.IsValid ||
                !string.Equals(
                    latest.Envelope.AcceptedSelectionHash,
                    expectedBinding.AcceptedSelectionHash,
                    StringComparison.Ordinal))
                throw InvalidPersistedState();
            ValidateStateActor(existing.State!, actor);
            return new CoordinatorDecisionCurrentState(
                existing.State!,
                latest.StateVersion,
                expectedBinding.AcceptedSelectionHash);
        }

        var state = CoordinatorDecisionState.Create(expectedBinding.Fence);
        var envelope = CoordinatorDecisionStateEnvelope.Capture(state, expectedBinding);
        var decisionId = Guid.NewGuid();
        const string requestId = "root-initialization";
        const string actionKind = "run.initialize";
        const long stateVersion = 1;
        var commandHash = ComputeCommandHash(new
        {
            identity.ProjectId,
            identity.RunId,
            identity.SessionId,
            expectedBinding.AcceptedSelectionHash,
            expectedBinding.Fence
        });
        var payload = JsonSerializer.Serialize(new PersistedDecisionPayload(
            envelope, true, [], JsonSerializer.SerializeToElement(new { initialized = true })), JsonOptions);
        await using (var insert = new NpgsqlCommand($"""
            INSERT INTO {_decisions}
                (project_id, run_id, session_id, request_id, decision_id,
                 actor_issuer, actor_subject, execution_fence, state_version,
                 action_kind, idempotency_key, command_hash, decision_state, decision)
            VALUES
                (@project, @run, @session, @request, @decision,
                 @issuer, @subject, @fence, @version,
                 @action, @idempotency, @command_hash, 'accepted', @payload)
            """, connection, transaction))
        {
            AddIdentity(insert, identity);
            insert.Parameters.AddWithValue("request", NpgsqlDbType.Varchar, requestId);
            insert.Parameters.AddWithValue("decision", NpgsqlDbType.Uuid, decisionId);
            insert.Parameters.AddWithValue("issuer", NpgsqlDbType.Varchar, actor.Issuer);
            insert.Parameters.AddWithValue("subject", NpgsqlDbType.Varchar, actor.Subject);
            insert.Parameters.AddWithValue("fence", NpgsqlDbType.Bigint, state.Fence);
            insert.Parameters.AddWithValue("version", NpgsqlDbType.Bigint, stateVersion);
            insert.Parameters.AddWithValue("action", NpgsqlDbType.Varchar, actionKind);
            insert.Parameters.AddWithValue(
                "idempotency", NpgsqlDbType.Varchar, "owner-root-init-" + Guid.NewGuid().ToString("N"));
            insert.Parameters.AddWithValue("command_hash", NpgsqlDbType.Char, commandHash);
            insert.Parameters.AddWithValue("payload", NpgsqlDbType.Jsonb, payload);
            await insert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await InsertOutboxEventAsync(
            connection,
            transaction,
            identity,
            decisionId,
            "decision.accepted",
            new
            {
                requestId,
                actionKind,
                executionFence = state.Fence,
                stateVersion
            },
            cancellationToken).ConfigureAwait(false);
        await IssueTransitionGrantsAsync(
            connection,
            transaction,
            actor,
            identity,
            selection,
            expectedBinding,
            state,
            decisionId,
            requestId,
            stateVersion,
            cancellationToken).ConfigureAwait(false);
        return new CoordinatorDecisionCurrentState(state, stateVersion, expectedBinding.AcceptedSelectionHash);
    }

    /// <summary>
    /// Reads and validates the current decision state while the backlog claim transaction holds owner locks.
    /// </summary>
    /// <remarks>The expected decision version and every run, selection, tenant, actor, and fence binding must still match.</remarks>
    internal async Task<CoordinatorDecisionCurrentState> ReadBacklogCurrentDecisionInTransactionAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        CoordinationActor actor,
        string tenantId,
        SessionIdentity identity,
        EffectiveRunSelection selection,
        string acceptedSelectionHash,
        long executionFence,
        long expectedCurrentStateVersion,
        WorkPlanRunSelectionContext preparedSelectionContext,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(transaction);
        ArgumentNullException.ThrowIfNull(actor);
        ArgumentNullException.ThrowIfNull(selection);
        ArgumentNullException.ThrowIfNull(preparedSelectionContext);
        if (!ReferenceEquals(transaction.Connection, connection))
            throw new ArgumentException("The transaction must belong to the supplied connection.", nameof(transaction));
        if (string.IsNullOrWhiteSpace(tenantId) ||
            string.IsNullOrWhiteSpace(acceptedSelectionHash) ||
            acceptedSelectionHash.Length != 64 ||
            !acceptedSelectionHash.All(Uri.IsHexDigit) ||
            executionFence <= 0 ||
            expectedCurrentStateVersion <= 0 ||
            selection.ProjectId != identity.ProjectId ||
            selection.RunId != identity.RunId ||
            selection.ProjectRevision < 1 ||
            selection.ProjectConfigurationRevision < 1 ||
            selection.PlatformRuntimeRevision < 1 ||
            string.IsNullOrWhiteSpace(selection.ContextRevision))
            throw new CoordinationException(
                "backlog_prerequisite_binding_invalid", StatusCodes.Status409Conflict);

        long runFence;
        long rootFence;
        string runState;
        string persistedSelectionHash;
        string persistedTenantId;
        string writerIssuer;
        string writerSubject;
        string lifecycleState;
        await using (var ownerBinding = CreateOwnerBindingCommand(
                         connection,
                         transaction,
                         actor,
                         identity,
                         tenantId,
                         forUpdate: true))
        await using (var reader = await ownerBinding.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                throw new CoordinationException(
                    "backlog_prerequisite_binding_unavailable", StatusCodes.Status409Conflict);
            persistedTenantId = reader.GetString(0);
            runFence = reader.GetInt64(1);
            runState = reader.GetString(2);
            persistedSelectionHash = reader.GetString(3).TrimEnd();
            rootFence = reader.GetInt64(4);
            writerIssuer = reader.GetString(5);
            writerSubject = reader.GetString(6);
            lifecycleState = reader.GetString(7);
            if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                throw InvalidPersistedState();
        }

        if (persistedTenantId != tenantId ||
            writerIssuer != actor.Issuer ||
            writerSubject != actor.Subject ||
            runFence != executionFence ||
            rootFence != executionFence ||
            persistedSelectionHash != acceptedSelectionHash ||
            lifecycleState == "cancelled" ||
            runState is not ("idle" or "active" or "blocked" or "completed"))
            throw new CoordinationException(
                "backlog_prerequisite_binding_stale", StatusCodes.Status409Conflict);

        var expectedBinding = new CoordinatorDecisionBinding(
            actor.Issuer,
            actor.Subject,
            tenantId,
            identity.ProjectId,
            identity.RunId,
            identity.SessionId,
            persistedSelectionHash,
            selection.ProjectRevision,
            selection.ProjectConfigurationRevision,
            selection.PlatformRuntimeRevision,
            selection.ContextRevision,
            executionFence);
        var latest = await ReadLatestDecisionAsync(
            connection, transaction, identity, cancellationToken).ConfigureAwait(false);
        if (latest is null ||
            latest.StateVersion != expectedCurrentStateVersion ||
            latest.StateVersion <= 0 ||
            latest.Envelope.Issuer != actor.Issuer ||
            latest.Envelope.Subject != actor.Subject ||
            latest.Envelope.TenantId != tenantId ||
            latest.Envelope.ProjectId != identity.ProjectId ||
            latest.Envelope.RunId != identity.RunId ||
            latest.Envelope.RootSessionId != identity.SessionId ||
            latest.Envelope.AcceptedSelectionHash != persistedSelectionHash ||
            latest.Envelope.Fence != executionFence ||
            latest.Envelope.ProjectRevision != selection.ProjectRevision ||
            latest.Envelope.ProjectConfigurationRevision != selection.ProjectConfigurationRevision ||
            latest.Envelope.PlatformRuntimeRevision != selection.PlatformRuntimeRevision ||
            latest.Envelope.ContextRevision != selection.ContextRevision)
            throw new CoordinationException(
                "backlog_prerequisite_decision_stale", StatusCodes.Status409Conflict);

        var restored = await RestoreEnvelopeAsync(
            latest.Envelope,
            expectedBinding,
            selection,
            cancellationToken,
            preparedSelectionContext).ConfigureAwait(false);
        if (!restored.IsValid ||
            restored.State is null ||
            restored.State.Fence != executionFence)
            throw InvalidPersistedState();
        ValidateStateActor(restored.State, actor);
        return new CoordinatorDecisionCurrentState(
            restored.State, latest.StateVersion, persistedSelectionHash);
    }

    /// <summary>
    /// Reads the current root decision state and checks that persisted pending-gate rows match its envelope.
    /// </summary>
    public async Task<CoordinatorDecisionCurrentState> ReadCurrentAsync(
        CoordinationActor actor,
        SessionIdentity identity,
        AuthorizedRunSelection selection,
        CancellationToken cancellationToken)
    {
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        return await ReadCurrentInTransactionAsync(
            connection, null, actor, identity, selection, cancellationToken).ConfigureAwait(false);
    }

    internal async Task<CoordinatorDecisionCurrentState> ReadCurrentInTransactionAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction? transaction,
        CoordinationActor actor,
        SessionIdentity identity,
        AuthorizedRunSelection selection,
        CancellationToken cancellationToken,
        bool forUpdate = false)
    {
        ValidateInput(actor, identity, selection);
        if (transaction is not null && !ReferenceEquals(transaction.Connection, connection))
            throw new ArgumentException("The transaction must belong to the supplied connection.", nameof(transaction));
        var currentSelectionHash = HashSelection(selection.Selection);
        OwnerBinding binding;
        await using (var command = CreateOwnerBindingCommand(
                         connection,
                         transaction,
                         actor,
                         identity,
                         selection.Authorization.TenantId,
                         forUpdate))
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                throw new CoordinationException(
                    "coordinator_session_unavailable", StatusCodes.Status404NotFound);
            binding = ReadOwnerBinding(
                reader, currentSelectionHash, selection.Authorization.TenantId);
        }
        var latest = await ReadLatestDecisionAsync(
            connection, transaction, identity, cancellationToken).ConfigureAwait(false);
        var expectedBinding = CoordinatorDecisionBinding.Create(
            actor, identity, selection, binding.RunFence);
        var current = await RehydrateCurrentAsync(
            expectedBinding, latest, selection.Selection, cancellationToken,
            connection, transaction).ConfigureAwait(false);
        await ValidatePendingGateRowsAsync(
            connection, transaction, identity, actor, current, cancellationToken).ConfigureAwait(false);
        return current;
    }

    /// <summary>
    /// Requires a confirmed work plan to remain current before MAF dispatch begins.
    /// </summary>
    /// <remarks>The owner binding, decision version, execution fence, plan identifier, and pinned selection context are checked transactionally.</remarks>
    internal async Task RequireCurrentDispatchStateInTransactionAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        CoordinationActor actor,
        SessionIdentity identity,
        AuthorizedRunSelection selection,
        WorkPlanRunSelectionContext? selectionContext,
        long expectedStateVersion,
        long expectedFence,
        string expectedWorkPlanId,
        CancellationToken cancellationToken)
    {
        await ReadConfirmedWorkPlanStateInTransactionAsync(
            connection, transaction, actor, identity, selection, selectionContext,
            expectedStateVersion, expectedFence, expectedWorkPlanId,
            "maf_execution_dispatch_stale", cancellationToken).ConfigureAwait(false);
        // A promoted plan is owned by the backlog, so the run can't also dispatch it through MAF.
        if (await IsWorkPlanPromotedAsync(
                connection, transaction, identity, expectedWorkPlanId, cancellationToken).ConfigureAwait(false))
            throw new CoordinationException(
                "maf_execution_dispatch_stale", StatusCodes.Status409Conflict);
    }

    /// <summary>
    /// Reads the current confirmed work plan for promotion into backlog tasks.
    /// </summary>
    /// <remarks>
    /// The owner binding row is locked for update, so promotion and MAF dispatch for the run are serialized.
    /// Promotion requires that the run has no registered children and no dispatch records.
    /// </remarks>
    /// <exception cref="CoordinationException">The plan is no longer current, or the run already started execution.</exception>
    internal async Task<CoordinatorDecisionState> ReadConfirmedWorkPlanForPromotionInTransactionAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        CoordinationActor actor,
        SessionIdentity identity,
        AuthorizedRunSelection selection,
        WorkPlanRunSelectionContext? selectionContext,
        long expectedStateVersion,
        long expectedFence,
        string expectedWorkPlanId,
        CancellationToken cancellationToken)
    {
        var state = await ReadConfirmedWorkPlanStateInTransactionAsync(
            connection, transaction, actor, identity, selection, selectionContext,
            expectedStateVersion, expectedFence, expectedWorkPlanId,
            "backlog_promotion_stale", cancellationToken).ConfigureAwait(false);
        // Promotion is allowed only before execution starts: no child sessions and no MAF dispatches.
        if (await ReadRegisteredChildCountAsync(
                connection, transaction, identity, cancellationToken).ConfigureAwait(false) != 0 ||
            await HasDispatchRecordsAsync(connection, transaction, identity, cancellationToken).ConfigureAwait(false))
            throw new CoordinationException(
                "backlog_promotion_run_started", StatusCodes.Status409Conflict);
        return state;
    }

    internal Task<CoordinatorDecisionState> ReadConfirmedWorkPlanForRecoveryInTransactionAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        CoordinationActor actor,
        SessionIdentity identity,
        AuthorizedRunSelection selection,
        long expectedStateVersion,
        long expectedFence,
        string expectedWorkPlanId,
        CancellationToken cancellationToken) =>
        ReadConfirmedWorkPlanStateInTransactionAsync(
            connection, transaction, actor, identity, selection, null,
            expectedStateVersion, expectedFence, expectedWorkPlanId,
            "checkpoint_recovery_checkpoint_stale", cancellationToken,
            requireDispatchable: false, rejectRecoveryHold: false);

    // Returns true when the backlog has recorded a promotion of this plan in the run.
    private async Task<bool> IsWorkPlanPromotedAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        SessionIdentity identity,
        string workPlanId,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand($"""
            SELECT EXISTS (
                SELECT 1 FROM {_promotions}
                WHERE project_id = @project AND run_id = @run AND work_plan_id = @plan)
            """, connection, transaction);
        command.Parameters.AddWithValue("project", NpgsqlDbType.Varchar, identity.ProjectId);
        command.Parameters.AddWithValue("run", NpgsqlDbType.Varchar, identity.RunId);
        command.Parameters.AddWithValue("plan", NpgsqlDbType.Varchar, workPlanId);
        return (bool)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
    }

    // Returns true when MAF dispatch has recorded any work for the run.
    private async Task<bool> HasDispatchRecordsAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        SessionIdentity identity,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand($"""
            SELECT EXISTS (
                SELECT 1 FROM {_dispatches}
                WHERE project_id = @project AND run_id = @run)
            """, connection, transaction);
        command.Parameters.AddWithValue("project", NpgsqlDbType.Varchar, identity.ProjectId);
        command.Parameters.AddWithValue("run", NpgsqlDbType.Varchar, identity.RunId);
        return (bool)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
    }

    // Shared by dispatch, promotion, and recovery. The owner-row lock serializes the plan check with run changes;
    // each caller supplies its own stale-request error.
    private async Task<CoordinatorDecisionState> ReadConfirmedWorkPlanStateInTransactionAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        CoordinationActor actor,
        SessionIdentity identity,
        AuthorizedRunSelection selection,
        WorkPlanRunSelectionContext? selectionContext,
        long expectedStateVersion,
        long expectedFence,
        string expectedWorkPlanId,
        string staleCode,
        CancellationToken cancellationToken,
        bool requireDispatchable = true,
        bool rejectRecoveryHold = true)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(transaction);
        ValidateInput(actor, identity, selection);
        if (expectedStateVersion < 1 || expectedFence < 1 ||
            string.IsNullOrWhiteSpace(expectedWorkPlanId))
            throw new CoordinationException(staleCode, StatusCodes.Status409Conflict);

        var selectionHash = HashSelection(selection.Selection);
        OwnerBinding binding;
        await using (var command = CreateOwnerBindingCommand(
                         connection,
                         transaction,
                         actor,
                         identity,
                         selection.Authorization.TenantId,
                         forUpdate: true))
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                throw new CoordinationException(
                    staleCode, StatusCodes.Status409Conflict);
            binding = ReadOwnerBinding(reader, selectionHash, selection.Authorization.TenantId);
        }
        if (binding.RunFence != expectedFence)
            throw new CoordinationException(
                staleCode, StatusCodes.Status409Conflict);

        if (rejectRecoveryHold && await CheckpointRecoveryHold.IsHeldAsync(
                connection, transaction, _schema, identity.ProjectId, identity.RunId, cancellationToken)
            .ConfigureAwait(false))
            throw new CoordinationException(
                "checkpoint_recovery_dispatch_held", StatusCodes.Status409Conflict);

        var latest = await ReadLatestDecisionAsync(
            connection, transaction, identity, cancellationToken, forShare: true).ConfigureAwait(false);
        if (latest is null ||
            latest.DecisionState != "accepted" ||
            latest.StateVersion != expectedStateVersion ||
            latest.Envelope.Fence != expectedFence ||
            !string.Equals(latest.Envelope.AcceptedSelectionHash, binding.SelectionHash, StringComparison.Ordinal))
            throw new CoordinationException(
                staleCode, StatusCodes.Status409Conflict);

        var expectedBinding = CoordinatorDecisionBinding.Create(actor, identity, selection, binding.RunFence);
        var restored = await RestoreEnvelopeAsync(
            latest.Envelope,
            expectedBinding,
            selection.Selection,
            cancellationToken,
            selectionContext).ConfigureAwait(false);
        if (!restored.IsValid || restored.State is not { } state ||
            state.Fence != expectedFence ||
            requireDispatchable && !state.CanDispatch ||
            state.ConfirmedWorkPlan?.Plan.Id != expectedWorkPlanId)
            throw new CoordinationException(
                staleCode, StatusCodes.Status409Conflict);
        return state;
    }

    public async Task<int> ReadRegisteredChildCountAsync(
        SessionIdentity identity,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(identity.ProjectId) ||
            string.IsNullOrWhiteSpace(identity.RunId) ||
            string.IsNullOrWhiteSpace(identity.SessionId))
            throw new ArgumentException("A valid run session identity is required.", nameof(identity));
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        return await ReadRegisteredChildCountAsync(
            connection, transaction: null, identity, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Validates, versions, and stores one decision transition with its gates, grants, and outbox event.
    /// </summary>
    /// <remarks>The owner binding is locked and checked before the expected-state-version compare-and-swap; accepted grants are issued in the same transaction.</remarks>
    /// <exception cref="CoordinationException">The request is invalid, stale, conflicts with an idempotency key, or violates run limits.</exception>
    internal async Task<CoordinatorDecisionPersistedResult?> ReplayTransitionAsync(
        CoordinationActor actor,
        SessionIdentity identity,
        AuthorizedRunSelection selection,
        string idempotencyKey,
        string requestId,
        string actionKind,
        string commandHash,
        CancellationToken cancellationToken)
    {
        ValidateInput(actor, identity, selection);
        ValidateIdempotency(idempotencyKey, nameof(idempotencyKey));
        ValidateIdempotency(requestId, nameof(requestId));
        ValidateIdempotency(actionKind, nameof(actionKind));
        if (commandHash.Length != 64 || !commandHash.All(Uri.IsHexDigit))
            throw new CoordinationException("coordinator_decision_invalid", StatusCodes.Status400BadRequest);

        var selectionHash = HashSelection(selection.Selection);
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken)
            .ConfigureAwait(false);
        OwnerBinding binding;
        await using (var ownerLock = CreateOwnerBindingCommand(
                         connection, transaction, actor, identity,
                         selection.Authorization.TenantId, forUpdate: true))
        await using (var reader = await ownerLock.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                throw new CoordinationException(
                    "coordinator_session_unavailable", StatusCodes.Status404NotFound);
            binding = ReadOwnerBinding(reader, selectionHash, selection.Authorization.TenantId);
        }
        var expectedBinding = CoordinatorDecisionBinding.Create(
            actor, identity, selection, binding.RunFence);
        var existing = await ReadByIdempotencyAsync(
            connection, transaction, actor, identity, idempotencyKey, cancellationToken)
            .ConfigureAwait(false);
        if (existing is null)
            return null;
        if (existing.RequestId != requestId ||
            existing.ActionKind != actionKind ||
            existing.CommandHash != commandHash)
            throw new CoordinationException(
                "coordinator_decision_idempotency_conflict", StatusCodes.Status409Conflict);
        var restored = await RestoreEnvelopeAsync(
            existing.Envelope, expectedBinding, selection.Selection, cancellationToken)
            .ConfigureAwait(false);
        if (!restored.IsValid ||
            !string.Equals(existing.Envelope.AcceptedSelectionHash, selectionHash, StringComparison.Ordinal))
            throw InvalidPersistedState();
        ValidateStateActor(restored.State!, actor);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return new CoordinatorDecisionPersistedResult(
            existing.DecisionId,
            existing.StateVersion,
            existing.DecisionState == "accepted",
            restored.State!,
            existing.Issues,
            existing.TransitionValue);
    }

    public async Task<CoordinatorDecisionPersistedResult> PersistTransitionAsync(
        CoordinationActor actor,
        SessionIdentity identity,
        AuthorizedRunSelection selection,
        long expectedStateVersion,
        string idempotencyKey,
        string requestId,
        string actionKind,
        string commandHash,
        CoordinatorDecisionState nextState,
        bool transitionAccepted,
        ImmutableArray<WorkflowValidationIssue> issues,
        WorkPlanRunSelectionContext? confirmedSelectionContext,
        WorkPlanRunSelectionContext? candidateSelectionContext,
        object? validatedTransitionValue,
        CancellationToken cancellationToken,
        PendingCoordinatorRunSelectionBinding? candidateRunSelectionBinding = null)
    {
        ValidateInput(actor, identity, selection);
        ArgumentNullException.ThrowIfNull(nextState);
        ValidateIdempotency(idempotencyKey, nameof(idempotencyKey));
        ValidateIdempotency(requestId, nameof(requestId));
        ValidateIdempotency(actionKind, nameof(actionKind));
        if (expectedStateVersion < 0 ||
            commandHash.Length != 64 ||
            !commandHash.All(Uri.IsHexDigit) ||
            nextState.Fence <= 0)
            throw new CoordinationException("coordinator_decision_invalid", StatusCodes.Status400BadRequest);
        if (candidateRunSelectionBinding is not null &&
            (!transitionAccepted || candidateSelectionContext is null))
            throw new CoordinationException("coordinator_decision_invalid", StatusCodes.Status400BadRequest);

        var selectionHash = HashSelection(selection.Selection);
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken)
            .ConfigureAwait(false);
        OwnerBinding binding;
        await using (var ownerLock = CreateOwnerBindingCommand(
                         connection,
                         transaction,
                         actor,
                         identity,
                         selection.Authorization.TenantId,
                         forUpdate: true))
        await using (var reader = await ownerLock.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                throw new CoordinationException(
                    "coordinator_session_unavailable", StatusCodes.Status404NotFound);
            binding = ReadOwnerBinding(reader, selectionHash, selection.Authorization.TenantId);
        }
        var expectedBinding = CoordinatorDecisionBinding.Create(
            actor, identity, selection, binding.RunFence);

        var existing = await ReadByIdempotencyAsync(
            connection,
            transaction,
            actor,
            identity,
            idempotencyKey,
            cancellationToken).ConfigureAwait(false);
        if (existing is not null)
        {
            if (existing.RequestId != requestId ||
                existing.ActionKind != actionKind ||
                existing.CommandHash != commandHash)
                throw new CoordinationException(
                    "coordinator_decision_idempotency_conflict", StatusCodes.Status409Conflict);
            var existingState = await RestoreEnvelopeAsync(
                existing.Envelope, expectedBinding, selection.Selection, cancellationToken).ConfigureAwait(false);
            if (!existingState.IsValid ||
                !string.Equals(
                    existing.Envelope.AcceptedSelectionHash,
                    selectionHash,
                    StringComparison.Ordinal))
                throw InvalidPersistedState();
            ValidateStateActor(existingState.State!, actor);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return new CoordinatorDecisionPersistedResult(
                existing.DecisionId,
                existing.StateVersion,
                existing.DecisionState == "accepted",
                existingState.State!,
                existing.Issues,
                existing.TransitionValue);
        }

        if (await CheckpointRecoveryHold.IsHeldAsync(
                connection, transaction, _schema, identity.ProjectId, identity.RunId, cancellationToken)
            .ConfigureAwait(false))
            throw new CoordinationException(
                "checkpoint_recovery_dispatch_held", StatusCodes.Status409Conflict);

        var previous = await ReadLatestDecisionAsync(
            connection, transaction, identity, cancellationToken).ConfigureAwait(false);
        var previousEnvelope = previous?.Envelope;
        var stateVersion = (previous?.StateVersion ?? 0) + 1;
        if ((previous?.StateVersion ?? 0) != expectedStateVersion)
            throw new CoordinationException("coordinator_decision_stale", StatusCodes.Status409Conflict);
        if (nextState.Fence != binding.RunFence)
            throw new CoordinationException("coordinator_decision_stale_fence", StatusCodes.Status409Conflict);

        var mergedEnvelope = CaptureEnvelope(
            nextState,
            expectedBinding,
            previousEnvelope,
            confirmedSelectionContext,
            candidateSelectionContext);
        var restored = await RestoreEnvelopeAsync(
            mergedEnvelope,
            expectedBinding,
            selection.Selection,
            cancellationToken,
            candidateRunSelectionBinding?.Context).ConfigureAwait(false);
        if (!restored.IsValid)
            throw new CoordinationException("coordinator_decision_invalid", StatusCodes.Status409Conflict);
        var newState = restored.State!;

        var maxChildren = CoordinatorWorkflowCatalog.ReadMaxChildren(selection.Selection.Snapshot);
        var registeredChildren = await ReadRegisteredChildCountAsync(
            connection, transaction, identity, cancellationToken).ConfigureAwait(false);
        var plannedChildren = newState.CandidateWorkPlan?.Plan.Items.Length
                              ?? newState.ConfirmedWorkPlan?.Plan.Items.Length
                              ?? 0;
        if (registeredChildren + plannedChildren > maxChildren)
            throw new CoordinationException(
                "run_child_limit_exceeded", StatusCodes.Status409Conflict);

        if (candidateRunSelectionBinding is not null)
            await _runSelectionContexts.PersistBindingAsync(
                connection,
                transaction,
                selection.Selection,
                newState.Fence,
                candidateRunSelectionBinding,
                cancellationToken).ConfigureAwait(false);

        var payload = new PersistedDecisionPayload(
            mergedEnvelope,
            transitionAccepted,
            issues.IsDefault ? [] : issues,
            validatedTransitionValue is null
                ? null
                : JsonSerializer.SerializeToElement(validatedTransitionValue, JsonOptions));
        var decisionId = Guid.NewGuid();
        var decisionState = transitionAccepted ? "accepted" : "rejected";
        var serializedPayload = JsonSerializer.Serialize(payload, JsonOptions);
        await using (var insert = new NpgsqlCommand($"""
            INSERT INTO {_decisions}
                (project_id, run_id, session_id, request_id, decision_id,
                 actor_issuer, actor_subject, execution_fence, state_version,
                 action_kind, idempotency_key, command_hash, decision_state, decision)
            VALUES
                (@project, @run, @session, @request, @decision,
                 @issuer, @subject, @fence, @version,
                 @action, @idempotency, @command_hash, @state, @payload)
            """, connection, transaction))
        {
            AddIdentity(insert, identity);
            insert.Parameters.AddWithValue("request", NpgsqlDbType.Varchar, requestId);
            insert.Parameters.AddWithValue("decision", NpgsqlDbType.Uuid, decisionId);
            insert.Parameters.AddWithValue("issuer", NpgsqlDbType.Varchar, actor.Issuer);
            insert.Parameters.AddWithValue("subject", NpgsqlDbType.Varchar, actor.Subject);
            insert.Parameters.AddWithValue("fence", NpgsqlDbType.Bigint, newState.Fence);
            insert.Parameters.AddWithValue("version", NpgsqlDbType.Bigint, stateVersion);
            insert.Parameters.AddWithValue("action", NpgsqlDbType.Varchar, actionKind);
            insert.Parameters.AddWithValue("idempotency", NpgsqlDbType.Varchar, idempotencyKey);
            insert.Parameters.AddWithValue("command_hash", NpgsqlDbType.Char, commandHash);
            insert.Parameters.AddWithValue("state", NpgsqlDbType.Varchar, decisionState);
            insert.Parameters.AddWithValue("payload", NpgsqlDbType.Jsonb, serializedPayload);
            await insert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await UpdateGateRowsAsync(
            connection,
            transaction,
            actor,
            identity,
            previousEnvelope?.PendingGate,
            newState,
            idempotencyKey,
            stateVersion,
            cancellationToken).ConfigureAwait(false);
        await InsertOutboxEventAsync(
            connection,
            transaction,
            identity,
            decisionId,
            transitionAccepted ? "decision.accepted" : "decision.rejected",
            new
            {
                requestId,
                actionKind,
                executionFence = newState.Fence,
                stateVersion
            },
            cancellationToken).ConfigureAwait(false);
        // Even a rejected transition advances decision state, so old grants must stop being current.
        await SupersedeCurrentGrantsAsync(
            connection, transaction, identity, cancellationToken).ConfigureAwait(false);
        if (transitionAccepted)
            await IssueTransitionGrantsAsync(
                connection,
                transaction,
                actor,
                identity,
                selection,
                expectedBinding,
                newState,
                decisionId,
                requestId,
                stateVersion,
                cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return new CoordinatorDecisionPersistedResult(
            decisionId,
            stateVersion,
            transitionAccepted,
            newState,
            issues.IsDefault ? [] : issues,
            payload.TransitionValue);
    }

    /// <summary>
    /// Advances decision state to a new execution fence as part of a run failure, recovery, or cancellation transaction.
    /// </summary>
    /// <remarks>Current grants are superseded and any pinned provider binding is carried forward only to the immediate next fence.</remarks>
    internal async Task AdvanceExecutionFenceAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        CoordinationActor actor,
        SessionIdentity identity,
        AuthorizedRunSelection selection,
        long previousFence,
        long nextFence,
        Guid operationId,
        string actionKind,
        CancellationToken cancellationToken,
        bool preservePendingGate = false,
        long? expectedDecisionStateVersion = null,
        string? expectedCheckpointWorkPlanId = null)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(transaction);
        // Cancellation authority belongs to the requester; the decision envelope remains bound to its original actor.
        var cancelling = actionKind == "execution.cancelled";
        if (cancelling)
            CoordinationOwnerStore.RequireProjectRunCancellationAuthority(actor, selection);
        else
            ValidateInput(actor, identity, selection);
        if (nextFence != previousFence + 1 || operationId == Guid.Empty ||
            actionKind is not ("execution.failed" or "execution.indeterminate" or "execution.recovered" or
                "execution.checkpoint_recovery" or "execution.cancelled") ||
            preservePendingGate != (actionKind == "execution.checkpoint_recovery") ||
            preservePendingGate != expectedDecisionStateVersion.HasValue)
            throw new CoordinationException("coordinator_decision_invalid", StatusCodes.Status400BadRequest);

        var latest = await ReadLatestDecisionAsync(
            connection, transaction, identity, cancellationToken).ConfigureAwait(false);
        if (latest is null)
        {
            if (preservePendingGate)
                throw new CoordinationException(
                    "checkpoint_recovery_gate_unavailable", StatusCodes.Status409Conflict);
            return;
        }

        var decisionActor = cancelling
            ? new CoordinationActor(latest.Envelope.Issuer, latest.Envelope.Subject)
            : actor;
        var decisionSelection = cancelling
            ? selection with
            {
                Authorization = selection.Authorization with
                { Issuer = decisionActor.Issuer, ActorId = decisionActor.Subject }
            }
            : selection;
        var previousBinding = CoordinatorDecisionBinding.Create(decisionActor, identity, decisionSelection, previousFence);
        var restored = await RestoreEnvelopeAsync(
            latest.Envelope, previousBinding, selection.Selection, cancellationToken).ConfigureAwait(false);
        if (!restored.IsValid || latest.StateVersion < 1 ||
            restored.State!.Fence != previousFence)
            throw InvalidPersistedState();
        var currentState = restored.State;
        ValidateStateActor(currentState, decisionActor);
        if (preservePendingGate && latest.StateVersion != expectedDecisionStateVersion)
            throw new CoordinationException(
                "checkpoint_recovery_gate_unavailable", StatusCodes.Status409Conflict);
        if (preservePendingGate && currentState.PendingGate is { } pendingGate &&
            pendingGate.Fence != previousFence)
            throw new CoordinationException(
                "checkpoint_recovery_gate_unavailable", StatusCodes.Status409Conflict);
        var currentWorkPlanId = currentState.ConfirmedWorkPlan?.Plan.Id
            ?? currentState.CandidateWorkPlan?.Plan.Id;
        if (preservePendingGate && currentWorkPlanId is not null &&
            !string.Equals(currentWorkPlanId, expectedCheckpointWorkPlanId, StringComparison.Ordinal))
            throw new CoordinationException(
                "checkpoint_recovery_checkpoint_stale", StatusCodes.Status409Conflict);
        if (preservePendingGate && currentState.PendingGate is null &&
            await HasCancelledGateAtStateVersionAsync(
                connection, transaction, identity, expectedDecisionStateVersion!.Value, cancellationToken)
                .ConfigureAwait(false))
            throw new CoordinationException(
                "checkpoint_recovery_gate_unavailable", StatusCodes.Status409Conflict);

        var selectionContext = await _runSelectionContexts.ReadAsync(
            selection.Selection, previousFence, cancellationToken).ConfigureAwait(false);
        if (selectionContext is not null)
            await _runSelectionContexts.CarryForwardAsync(
                connection, transaction, selection.Selection, previousFence, nextFence, cancellationToken)
                .ConfigureAwait(false);

        var nextStateResult = CoordinatorDecisionState.Restore(
            nextFence,
            currentState.OutcomeSpec,
            currentState.OutcomeConfirmed,
            currentState.NextClarifyingQuestionIndex,
            currentState.SelectedWorkflow,
            currentState.WorkflowConfirmed,
            currentState.ConfirmedWorkPlan,
            currentState.CandidateWorkPlan,
            currentState.LastScopeDiff,
            pendingGate: preservePendingGate && currentState.PendingGate is { } gateToRebind
                ? gateToRebind with { Fence = nextFence }
                : null,
            decisionReceipts: currentState.DecisionReceipts,
            workPlanRevisionAttempts: currentState.WorkPlanRevisionAttempts);
        if (!nextStateResult.IsValid || nextStateResult.Value is null)
            throw InvalidPersistedState();
        var nextState = nextStateResult.Value;
        var nextBinding = CoordinatorDecisionBinding.Create(decisionActor, identity, decisionSelection, nextFence);
        var nextEnvelope = CoordinatorDecisionStateEnvelope.Capture(
            nextState,
            nextBinding,
            nextState.ConfirmedWorkPlan is null ? null : selectionContext,
            nextState.CandidateWorkPlan is null ? null : selectionContext);
        if (selectionContext is null)
            nextEnvelope = nextEnvelope with
            {
                ConfirmedSelectionContext = latest.Envelope.ConfirmedSelectionContext,
                CandidateSelectionContext = latest.Envelope.CandidateSelectionContext
            };

        var pinnedBinding = selectionContext?.IsolationProviderBinding;
        PinnedProviderBinding? ResolveBinding(PinnedProviderBindingEnvelope persisted) =>
            pinnedBinding is not null && persisted.Matches(pinnedBinding, identity.RunId)
                ? pinnedBinding
                : null;
        var validatedNextState = nextEnvelope.Restore(
            nextBinding, pinnedBinding is null ? null : ResolveBinding);
        if (!validatedNextState.IsValid)
            throw InvalidPersistedState();

        var stateVersion = checked(latest.StateVersion + 1);
        var decisionId = Guid.NewGuid();
        var requestId = $"execution-fence-{operationId:N}";
        var commandHash = ComputeCommandHash(new
        {
            operationId,
            actionKind,
            previousFence,
            nextFence
        });
        var payload = new PersistedDecisionPayload(
            nextEnvelope,
            true,
            [],
            JsonSerializer.SerializeToElement(new
            {
                operationId,
                previousFence,
                executionFence = nextFence
            }, JsonOptions));
        await using (var insert = new NpgsqlCommand($"""
            INSERT INTO {_decisions}
                (project_id, run_id, session_id, request_id, decision_id,
                 actor_issuer, actor_subject, execution_fence, state_version,
                 action_kind, idempotency_key, command_hash, decision_state, decision)
            VALUES
                (@project, @run, @session, @request, @decision,
                 @issuer, @subject, @fence, @version,
                 @action, @idempotency, @command_hash, 'accepted', @payload)
            """, connection, transaction))
        {
            AddIdentity(insert, identity);
            insert.Parameters.AddWithValue("request", NpgsqlDbType.Varchar, requestId);
            insert.Parameters.AddWithValue("decision", NpgsqlDbType.Uuid, decisionId);
            insert.Parameters.AddWithValue("issuer", NpgsqlDbType.Varchar, actor.Issuer);
            insert.Parameters.AddWithValue("subject", NpgsqlDbType.Varchar, actor.Subject);
            insert.Parameters.AddWithValue("fence", NpgsqlDbType.Bigint, nextFence);
            insert.Parameters.AddWithValue("version", NpgsqlDbType.Bigint, stateVersion);
            insert.Parameters.AddWithValue("action", NpgsqlDbType.Varchar, actionKind);
            insert.Parameters.AddWithValue("idempotency", NpgsqlDbType.Varchar, requestId);
            insert.Parameters.AddWithValue("command_hash", NpgsqlDbType.Char, commandHash);
            insert.Parameters.AddWithValue("payload", NpgsqlDbType.Jsonb, JsonSerializer.Serialize(payload, JsonOptions));
            await insert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await UpdateGateRowsAsync(
            connection,
            transaction,
            actor,
            identity,
            latest.Envelope.PendingGate,
            nextState,
            requestId,
            stateVersion,
            cancellationToken,
            preservePendingGate).ConfigureAwait(false);
        await InsertOutboxEventAsync(
            connection,
            transaction,
            identity,
            decisionId,
            "execution.fence_advanced",
            new { operationId, actionKind, previousFence, executionFence = nextFence, stateVersion },
            cancellationToken).ConfigureAwait(false);
        await SupersedeRunCurrentGrantsAsync(
            connection, transaction, identity, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Computes a deterministic SHA-256 hash of the serialized decision command and returns it as uppercase hexadecimal.
    /// </summary>
    public static string ComputeCommandHash<T>(T command) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(command, JsonOptions)));

    /// <summary>
    /// Captures current decision state and carries forward selection context only for unchanged plans.
    /// </summary>
    private static CoordinatorDecisionStateEnvelope CaptureEnvelope(
        CoordinatorDecisionState state,
        CoordinatorDecisionBinding binding,
        CoordinatorDecisionStateEnvelope? previous,
        WorkPlanRunSelectionContext? confirmedSelectionContext,
        WorkPlanRunSelectionContext? candidateSelectionContext)
    {
        var captured = CoordinatorDecisionStateEnvelope.Capture(
            state,
            binding,
            confirmedSelectionContext,
            candidateSelectionContext);
        if (captured.ConfirmedWorkPlan is not null &&
            captured.ConfirmedSelectionContext is null)
        {
            if (previous?.ConfirmedWorkPlan is not null &&
                SamePlan(previous.ConfirmedWorkPlan, captured.ConfirmedWorkPlan))
                captured = captured with
                {
                    ConfirmedSelectionContext = previous.ConfirmedSelectionContext
                };
            else if (previous?.CandidateWorkPlan is not null &&
                     SamePlan(previous.CandidateWorkPlan, captured.ConfirmedWorkPlan))
                captured = captured with
                {
                    ConfirmedSelectionContext = previous.CandidateSelectionContext
                };
        }

        if (captured.CandidateWorkPlan is not null &&
            captured.CandidateSelectionContext is null &&
            previous?.CandidateWorkPlan is not null &&
            SamePlan(previous.CandidateWorkPlan, captured.CandidateWorkPlan))
            captured = captured with
            {
                CandidateSelectionContext = previous.CandidateSelectionContext
            };
        return captured;
    }

    /// <summary>
    /// Returns true when the plans have identical serialized content; otherwise, returns false.
    /// </summary>
    private static bool SamePlan(WorkPlan first, WorkPlan second) =>
        string.Equals(
            JsonSerializer.Serialize(first, JsonOptions),
            JsonSerializer.Serialize(second, JsonOptions),
            StringComparison.Ordinal);

    /// <summary>
    /// Resolves, cancels, or creates the database row corresponding to the current decision gate.
    /// </summary>
    /// <remarks>A pending gate must change exactly once when it is resolved or superseded.</remarks>
    private async Task UpdateGateRowsAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        CoordinationActor actor,
        SessionIdentity identity,
        CoordinatorGateRequest? previousGate,
        CoordinatorDecisionState state,
        string idempotencyKey,
        long stateVersion,
        CancellationToken cancellationToken,
        bool preservePendingGate = false)
    {
        var nextGate = state.PendingGate;
        if (preservePendingGate)
        {
            // Checkpoint recovery carries the unanswered gate forward with a new fence and decision version.
            if (previousGate is null && nextGate is null)
                return;
            if (previousGate is null || nextGate is null ||
                !string.Equals(previousGate.RequestId, nextGate.RequestId, StringComparison.Ordinal) ||
                nextGate.Fence != previousGate.Fence + 1 ||
                nextGate with { Fence = previousGate.Fence } != previousGate)
                throw new CoordinationException(
                    "checkpoint_recovery_gate_unavailable", StatusCodes.Status409Conflict);

            await using var rebind = new NpgsqlCommand($"""
                UPDATE {_gates}
                SET gate = @gate, execution_fence = @fence, state_version = @version,
                    updated_at = clock_timestamp()
                WHERE project_id = @project AND run_id = @run AND request_id = @request
                    AND gate_state = 'pending' AND execution_fence = @previousFence
                """, connection, transaction);
            AddIdentity(rebind, identity);
            rebind.Parameters.AddWithValue("request", NpgsqlDbType.Varchar, nextGate.RequestId);
            rebind.Parameters.AddWithValue("gate", NpgsqlDbType.Jsonb, JsonSerializer.Serialize(nextGate, JsonOptions));
            rebind.Parameters.AddWithValue("fence", NpgsqlDbType.Bigint, nextGate.Fence);
            rebind.Parameters.AddWithValue("version", NpgsqlDbType.Bigint, stateVersion);
            rebind.Parameters.AddWithValue("previousFence", NpgsqlDbType.Bigint, previousGate.Fence);
            if (await rebind.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) != 1)
                throw new CoordinationException("coordinator_gate_stale", StatusCodes.Status409Conflict);
            return;
        }

        if (previousGate is not null &&
            (nextGate is null ||
             !string.Equals(previousGate.RequestId, nextGate.RequestId, StringComparison.Ordinal)))
        {
            var receipt = state.DecisionReceipts.FirstOrDefault(candidate =>
                string.Equals(candidate.RequestId, previousGate.RequestId, StringComparison.Ordinal));
            if (receipt is not null)
            {
                var gateState = receipt.Kind == CoordinatorGateKind.Question
                    ? "answered"
                    : receipt.ChoiceId == CoordinatorGateChoices.Approve ? "approved" : "rejected";
                var response = JsonSerializer.Serialize(receipt, JsonOptions);
                await using var resolve = new NpgsqlCommand($"""
                    UPDATE {_gates}
                    SET gate_state = @state, resolved_by_issuer = @issuer,
                        resolved_by_subject = @subject, response = @response,
                        state_version = @version, updated_at = clock_timestamp()
                    WHERE project_id = @project AND run_id = @run AND request_id = @request
                      AND gate_state = 'pending'
                    """, connection, transaction);
                AddIdentity(resolve, identity);
                resolve.Parameters.AddWithValue("request", NpgsqlDbType.Varchar, previousGate.RequestId);
                resolve.Parameters.AddWithValue("state", NpgsqlDbType.Varchar, gateState);
                resolve.Parameters.AddWithValue("issuer", NpgsqlDbType.Varchar, actor.Issuer);
                resolve.Parameters.AddWithValue("subject", NpgsqlDbType.Varchar, actor.Subject);
                resolve.Parameters.AddWithValue("response", NpgsqlDbType.Jsonb, response);
                resolve.Parameters.AddWithValue("version", NpgsqlDbType.Bigint, stateVersion);
                if (await resolve.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) != 1)
                    throw new CoordinationException("coordinator_gate_stale", StatusCodes.Status409Conflict);
            }

            else
            {
                await using var cancel = new NpgsqlCommand($"""
                    UPDATE {_gates}
                    SET gate_state = 'cancelled', state_version = @version,
                        updated_at = clock_timestamp()
                    WHERE project_id = @project AND run_id = @run AND request_id = @request
                      AND gate_state = 'pending'
                    """, connection, transaction);
                AddIdentity(cancel, identity);
                cancel.Parameters.AddWithValue("request", NpgsqlDbType.Varchar, previousGate.RequestId);
                cancel.Parameters.AddWithValue("version", NpgsqlDbType.Bigint, stateVersion);
                if (await cancel.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) != 1)
                    throw new CoordinationException("coordinator_gate_stale", StatusCodes.Status409Conflict);
            }
        }

        if (nextGate is null ||
            previousGate is not null &&
            string.Equals(previousGate.RequestId, nextGate.RequestId, StringComparison.Ordinal))
            return;

        await using var insert = new NpgsqlCommand($"""
            INSERT INTO {_gates}
                (project_id, run_id, session_id, request_id, gate_kind, gate_state,
                 gate, allowed_choices, allow_free_form, created_by_issuer,
                 created_by_subject, execution_fence, state_version, idempotency_key)
            VALUES
                (@project, @run, @session, @request, @kind, 'pending',
                 @gate, @choices, @freeform, @issuer,
                 @subject, @fence, @version, @idempotency)
            """, connection, transaction);
        AddIdentity(insert, identity);
        insert.Parameters.AddWithValue("request", NpgsqlDbType.Varchar, nextGate.RequestId);
        insert.Parameters.AddWithValue("kind", NpgsqlDbType.Varchar, GetGateKind(nextGate.Kind));
        insert.Parameters.AddWithValue("gate", NpgsqlDbType.Jsonb, JsonSerializer.Serialize(nextGate, JsonOptions));
        insert.Parameters.AddWithValue(
            "choices", NpgsqlDbType.Jsonb, JsonSerializer.Serialize(nextGate.AllowedChoices, JsonOptions));
        insert.Parameters.AddWithValue("freeform", NpgsqlDbType.Boolean, nextGate.AllowsFreeform);
        insert.Parameters.AddWithValue("issuer", NpgsqlDbType.Varchar, actor.Issuer);
        insert.Parameters.AddWithValue("subject", NpgsqlDbType.Varchar, actor.Subject);
        insert.Parameters.AddWithValue("fence", NpgsqlDbType.Bigint, nextGate.Fence);
        insert.Parameters.AddWithValue("version", NpgsqlDbType.Bigint, stateVersion);
        insert.Parameters.AddWithValue("idempotency", NpgsqlDbType.Varchar, idempotencyKey);
        await insert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<bool> HasCancelledGateAtStateVersionAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        SessionIdentity identity,
        long stateVersion,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand($"""
            SELECT EXISTS (
                SELECT 1 FROM {_gates}
                WHERE project_id = @project AND run_id = @run AND session_id = @session
                    AND gate_state = 'cancelled' AND state_version = @version)
            """, connection, transaction);
        AddIdentity(command, identity);
        command.Parameters.AddWithValue("version", NpgsqlDbType.Bigint, stateVersion);
        return (bool)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false)
            ?? false);
    }

    /// <summary>
    /// Writes a decision event to the owner outbox in the caller's transaction.
    /// </summary>
    private async Task InsertOutboxEventAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        SessionIdentity identity,
        Guid decisionId,
        string eventKind,
        object payload,
        CancellationToken cancellationToken)
    {
        await using var insert = new NpgsqlCommand($"""
            INSERT INTO {_outbox}
                (event_id, project_id, run_id, session_id, decision_id, event_kind, event)
            VALUES (@event, @project, @run, @session, @decision, @kind, @payload)
            """, connection, transaction);
        AddIdentity(insert, identity);
        insert.Parameters.AddWithValue("event", NpgsqlDbType.Uuid, Guid.NewGuid());
        insert.Parameters.AddWithValue("decision", NpgsqlDbType.Uuid, decisionId);
        insert.Parameters.AddWithValue("kind", NpgsqlDbType.Varchar, eventKind);
        insert.Parameters.AddWithValue("payload", NpgsqlDbType.Jsonb, JsonSerializer.Serialize(payload, JsonOptions));
        await insert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Marks active grants for one session as superseded when its decision changes.
    /// </summary>
    private async Task SupersedeCurrentGrantsAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        SessionIdentity identity,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand($"""
            UPDATE {_grants}
            SET is_current = false, grant_state = 'superseded'
            WHERE project_id = @project AND run_id = @run AND session_id = @session
              AND is_current AND grant_state = 'active'
            """, connection, transaction);
        AddIdentity(command, identity);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Supersedes every active grant in a run when its execution fence changes.
    /// </summary>
    private async Task SupersedeRunCurrentGrantsAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        SessionIdentity identity,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand($"""
            UPDATE {_grants}
            SET is_current = false, grant_state = 'superseded'
            WHERE project_id = @project AND run_id = @run
              AND is_current AND grant_state = 'active'
            """, connection, transaction);
        command.Parameters.AddWithValue("project", NpgsqlDbType.Varchar, identity.ProjectId);
        command.Parameters.AddWithValue("run", NpgsqlDbType.Varchar, identity.RunId);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Issues short-lived grants for the actions legal in the new decision state and records corresponding events.
    /// </summary>
    /// <remarks>Each grant is bound to the actor, tenant, role revision, accepted selection, decision version, and execution fence.</remarks>
    private async Task IssueTransitionGrantsAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        CoordinationActor actor,
        SessionIdentity identity,
        AuthorizedRunSelection selection,
        CoordinatorDecisionBinding binding,
        CoordinatorDecisionState state,
        Guid decisionId,
        string requestId,
        long stateVersion,
        CancellationToken cancellationToken)
    {
        var roleRevision = GetCurrentRoleRevision(
            selection.Authorization, identity.ProjectId, "acceptRunSelection");
        foreach (var intent in GetLegalActionIntents(state))
        {
            if (!CoordinatorTypedActionIds.All.Contains(intent.ActionId))
                throw new CoordinationException(
                    "coordinator_action_not_registered", StatusCodes.Status409Conflict);
            var grantId = Guid.NewGuid().ToString("N");
            const string revision = "1";
            const string purpose = "coordinator.typed-decision";
            var expiresAt = _timeProvider.GetUtcNow().AddMinutes(5);
            await using (var insert = new NpgsqlCommand($"""
                INSERT INTO {_grants}
                    (project_id, run_id, grant_id, revision, is_current, grant_state,
                     issuer, actor_id, tenant_id, session_id, step_id, action_ids, purpose,
                     project_revision, project_configuration_revision, platform_runtime_revision,
                     context_revision, accepted_selection_hash, membership_revision, role_revision,
                     execution_fence, expires_at, source_state_version, source_decision_id, source_request_id)
                VALUES
                    (@project, @run, @grant, @revision, true, 'active',
                     @issuer, @actor, @tenant, @session, @step, @actions, @purpose,
                     @projectRevision, @configurationRevision, @platformRevision,
                     @contextRevision, @selectionHash, @membershipRevision, @roleRevision,
                     @fence, @expiresAt, @stateVersion, @decision, @request)
                """, connection, transaction))
            {
                AddIdentity(insert, identity);
                insert.Parameters.AddWithValue("grant", NpgsqlDbType.Varchar, grantId);
                insert.Parameters.AddWithValue("revision", NpgsqlDbType.Varchar, revision);
                insert.Parameters.AddWithValue("issuer", NpgsqlDbType.Varchar, actor.Issuer);
                insert.Parameters.AddWithValue("actor", NpgsqlDbType.Varchar, actor.Subject);
                insert.Parameters.AddWithValue("tenant", NpgsqlDbType.Varchar, binding.TenantId);
                insert.Parameters.AddWithValue("step", NpgsqlDbType.Varchar, intent.StepId);
                insert.Parameters.AddWithValue(
                    "actions", NpgsqlDbType.Jsonb,
                    JsonSerializer.Serialize(new[] { intent.ActionId }, JsonOptions));
                insert.Parameters.AddWithValue("purpose", NpgsqlDbType.Varchar, purpose);
                insert.Parameters.AddWithValue(
                    "projectRevision", NpgsqlDbType.Bigint, binding.ProjectRevision);
                insert.Parameters.AddWithValue(
                    "configurationRevision", NpgsqlDbType.Bigint, binding.ProjectConfigurationRevision);
                insert.Parameters.AddWithValue(
                    "platformRevision", NpgsqlDbType.Bigint, binding.PlatformRuntimeRevision);
                insert.Parameters.AddWithValue(
                    "contextRevision", NpgsqlDbType.Varchar, binding.ContextRevision);
                insert.Parameters.AddWithValue(
                    "selectionHash", NpgsqlDbType.Char, binding.AcceptedSelectionHash);
                insert.Parameters.AddWithValue(
                    "membershipRevision", NpgsqlDbType.Bigint, selection.Authorization.MembershipRevision);
                insert.Parameters.AddWithValue("roleRevision", NpgsqlDbType.Bigint, roleRevision);
                insert.Parameters.AddWithValue("fence", NpgsqlDbType.Bigint, binding.Fence);
                insert.Parameters.AddWithValue("expiresAt", NpgsqlDbType.TimestampTz, expiresAt);
                insert.Parameters.AddWithValue("stateVersion", NpgsqlDbType.Bigint, stateVersion);
                insert.Parameters.AddWithValue("decision", NpgsqlDbType.Uuid, decisionId);
                insert.Parameters.AddWithValue("request", NpgsqlDbType.Varchar, requestId);
                await insert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await InsertOutboxEventAsync(
                connection,
                transaction,
                identity,
                decisionId,
                "grant.issued." + grantId,
                new
                {
                    grantId,
                    revision,
                    actorId = actor.Subject,
                    tenantId = binding.TenantId,
                    sessionId = identity.SessionId,
                    stepId = intent.StepId,
                    actionId = intent.ActionId,
                    purpose,
                    sourceRequestId = requestId,
                    sourceStateVersion = stateVersion,
                    executionFence = binding.Fence,
                    expiresAt
                },
                cancellationToken).ConfigureAwait(false);
        }

        await SourceControlMergeGrantProducer.IssueApprovedIntentsAsync(
            connection,
            transaction,
            _sourceControlIntents,
            _sourceControlPins,
            _decisions,
            _grants,
            _outbox,
            _runSelectionContexts.RestoreSourceControlRepositoryPin,
            actor,
            identity,
            selection,
            binding,
            state,
            decisionId,
            requestId,
            stateVersion,
            _timeProvider,
            cancellationToken).ConfigureAwait(false);
        await SourceControlMergeGrantProducer.TrackApprovalRequestAsync(
            connection,
            transaction,
            _sourceControlIntents,
            _decisions,
            actor,
            identity,
            binding,
            state,
            decisionId,
            stateVersion,
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Selects typed actions that are legal for the current gate, outcome, workflow, and plan state.
    /// </summary>
    private static ImmutableArray<ActionGrantIntent> GetLegalActionIntents(
        CoordinatorDecisionState state)
    {
        if (state.PendingGate is not null)
            return [];
        if (state.OutcomeSpec is null)
            return [new ActionGrantIntent(CoordinatorTypedActionIds.ProposeOutcomeSpec, "outcome")];
        if (!state.OutcomeConfirmed)
            return [];
        if (state.SelectedWorkflow is null || !state.WorkflowConfirmed)
            return [new ActionGrantIntent(CoordinatorTypedActionIds.SelectWorkflow, "workflow")];
        if (!state.CanDecompose)
            return [];
        if (state.ConfirmedWorkPlan is null)
            return [new ActionGrantIntent(CoordinatorTypedActionIds.ProposeWorkPlan, "work-plan")];
        if (!state.CanDispatch || state.ConfirmedWorkPlan is not { } confirmedPlan)
            return [];

        var intents = ImmutableArray.CreateBuilder<ActionGrantIntent>();
        intents.Add(new ActionGrantIntent(CoordinatorTypedActionIds.ReviseWorkPlan, "work-plan"));
        intents.Add(new ActionGrantIntent(CoordinatorTypedActionIds.Dispatch, confirmedPlan.Plan.Id));
        foreach (var step in state.SelectedWorkflow.Definition.Steps
                     .Where(step => step.Mode == WorkflowStepMode.Platform && step.PlatformGate is not null))
            intents.Add(new ActionGrantIntent(CoordinatorTypedActionIds.RequestAssembly, step.Id));
        return intents.ToImmutable();
    }

    private async Task<int> ReadRegisteredChildCountAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction? transaction,
        SessionIdentity identity,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand($"""
            SELECT count(*)::integer
            FROM {_sessions}
            WHERE project_id = @project AND run_id = @run
              AND parent_session_id IS NOT NULL
            """, connection, transaction);
        command.Parameters.AddWithValue("project", NpgsqlDbType.Varchar, identity.ProjectId);
        command.Parameters.AddWithValue("run", NpgsqlDbType.Varchar, identity.RunId);
        return Convert.ToInt32(
            await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false),
            System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Requires exactly one positive role revision for the project's requested permission.
    /// </summary>
    private static long GetCurrentRoleRevision(
        ProjectsAuthorizationContext authorization,
        string projectId,
        string permission)
    {
        var revisions = authorization.EffectiveAuthority
            .Where(entry => entry.ResourceType == "project" && entry.ResourceId == projectId)
            .SelectMany(entry => entry.Permissions)
            .Where(grant => grant.Permission == permission)
            .Select(grant => grant.RoleRevision)
            .Distinct()
            .ToArray();
        if (revisions.Length != 1 || revisions[0] < 1)
            throw new CoordinationException(
                "run_selection_permission_denied", StatusCodes.Status403Forbidden);
        return revisions[0];
    }

    private async Task<CoordinatorDecisionPersistedRecord?> ReadByIdempotencyAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        CoordinationActor actor,
        SessionIdentity identity,
        string idempotencyKey,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand($"""
            SELECT decision_id, request_id, action_kind, command_hash, decision_state,
                   state_version, decision::text
            FROM {_decisions}
            WHERE project_id = @project AND run_id = @run AND session_id = @session
              AND actor_issuer = @issuer AND actor_subject = @subject
              AND idempotency_key = @idempotency
            """, connection, transaction);
        AddIdentity(command, identity);
        command.Parameters.AddWithValue("issuer", NpgsqlDbType.Varchar, actor.Issuer);
        command.Parameters.AddWithValue("subject", NpgsqlDbType.Varchar, actor.Subject);
        command.Parameters.AddWithValue("idempotency", NpgsqlDbType.Varchar, idempotencyKey);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
            ? ReadDecisionRecord(reader)
            : null;
    }

    /// <summary>
    /// The optional share lock keeps the selected decision version stable until the caller's transaction ends.
    /// </summary>
    private async Task<CoordinatorDecisionPersistedRecord?> ReadLatestDecisionAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction? transaction,
        SessionIdentity identity,
        CancellationToken cancellationToken,
        bool forShare = false)
    {
        var lockClause = forShare ? "FOR SHARE" : string.Empty;
        await using var command = new NpgsqlCommand($"""
            SELECT decision_id, request_id, action_kind, command_hash, decision_state,
                   state_version, decision::text
            FROM {_decisions}
            WHERE project_id = @project AND run_id = @run AND session_id = @session
            ORDER BY state_version DESC
            LIMIT 1
            {lockClause}
            """, connection, transaction);
        AddIdentity(command, identity);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
            ? ReadDecisionRecord(reader)
            : null;
    }

    /// <summary>
    /// Requires zero or one persisted pending gate row and verifies it matches the restored decision state.
    /// </summary>
    private async Task ValidatePendingGateRowsAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction? transaction,
        SessionIdentity identity,
        CoordinationActor actor,
        CoordinatorDecisionCurrentState current,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand($"""
            SELECT request_id, gate::text, execution_fence, state_version,
                   created_by_issuer, created_by_subject
            FROM {_gates}
            WHERE project_id = @project AND run_id = @run AND session_id = @session
              AND gate_state = 'pending'
            """, connection, transaction);
        AddIdentity(command, identity);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        CoordinatorGateRequest? persistedGate = null;
        if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            try
            {
                persistedGate = JsonSerializer.Deserialize<CoordinatorGateRequest>(
                    reader.GetString(1), JsonOptions);
            }
            catch (JsonException)
            {
                throw InvalidPersistedState();
            }

            if (persistedGate is null ||
                reader.GetString(0) != persistedGate.RequestId ||
                reader.GetInt64(2) != current.State.Fence ||
                reader.GetInt64(3) < 1 ||
                reader.GetInt64(3) > current.StateVersion ||
                reader.GetString(4) != actor.Issuer ||
                reader.GetString(5) != actor.Subject ||
                await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                throw InvalidPersistedState();
        }

        if ((current.State.PendingGate is null) != (persistedGate is null) ||
            persistedGate is not null &&
            !string.Equals(
                JsonSerializer.Serialize(current.State.PendingGate, JsonOptions),
                JsonSerializer.Serialize(persistedGate, JsonOptions),
                StringComparison.Ordinal))
            throw InvalidPersistedState();
    }

    /// <summary>
    /// Deserializes a stored decision payload and maps corrupt JSON to the owner-state error.
    /// </summary>
    private static CoordinatorDecisionPersistedRecord ReadDecisionRecord(NpgsqlDataReader reader)
    {
        try
        {
            var payload = JsonSerializer.Deserialize<PersistedDecisionPayload>(reader.GetString(6), JsonOptions)
                ?? throw new JsonException("The persisted coordinator decision is empty.");
            return new CoordinatorDecisionPersistedRecord(
                reader.GetGuid(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetString(3).TrimEnd(),
                reader.GetString(4),
                reader.GetInt64(5),
                payload.Envelope,
                payload.Issues.IsDefault ? [] : payload.Issues,
                payload.TransitionValue);
        }
        catch (JsonException)
        {
            throw InvalidPersistedState();
        }
    }

    /// <summary>
    /// Restores the latest decision or creates an empty state when no decision row exists.
    /// </summary>
    private async Task<CoordinatorDecisionCurrentState> RehydrateCurrentAsync(
        CoordinatorDecisionBinding expectedBinding,
        CoordinatorDecisionPersistedRecord? latest,
        EffectiveRunSelection selection,
        CancellationToken cancellationToken,
        NpgsqlConnection connection,
        NpgsqlTransaction? transaction)
    {
        if (latest is null)
            return new CoordinatorDecisionCurrentState(
                CoordinatorDecisionState.Create(expectedBinding.Fence),
                0,
                expectedBinding.AcceptedSelectionHash);
        var restored = await RestoreEnvelopeAsync(
            latest.Envelope, expectedBinding, selection, cancellationToken,
            selectionContextConnection: connection,
            selectionContextTransaction: transaction).ConfigureAwait(false);
        if (!restored.IsValid ||
            restored.State!.Fence != expectedBinding.Fence ||
            latest.StateVersion < 1)
            throw InvalidPersistedState();
        return new CoordinatorDecisionCurrentState(
            restored.State,
            latest.StateVersion,
            expectedBinding.AcceptedSelectionHash);
    }

    /// <summary>
    /// Restores a decision envelope, resolving any pinned provider binding only from trusted persisted context.
    /// </summary>
    private async Task<CoordinatorDecisionStateEnvelopeRestoreResult> RestoreEnvelopeAsync(
        CoordinatorDecisionStateEnvelope envelope,
        CoordinatorDecisionBinding expectedBinding,
        EffectiveRunSelection selection,
        CancellationToken cancellationToken,
        WorkPlanRunSelectionContext? preparedSelectionContext = null,
        NpgsqlConnection? selectionContextConnection = null,
        NpgsqlTransaction? selectionContextTransaction = null)
    {
        var requiresBinding = envelope.ConfirmedSelectionContext?.IsolationProviderBinding is not null ||
                              envelope.CandidateSelectionContext?.IsolationProviderBinding is not null;
        if (!requiresBinding)
            return envelope.Restore(expectedBinding);

        var trustedContext = preparedSelectionContext;
        if (trustedContext is null)
        {
            trustedContext = selectionContextConnection is null
                ? await _runSelectionContexts.ReadAsync(
                    selection, expectedBinding.Fence, cancellationToken).ConfigureAwait(false)
                : await _runSelectionContexts.ReadInTransactionAsync(
                    selectionContextConnection, selectionContextTransaction,
                    selection, expectedBinding.Fence, cancellationToken).ConfigureAwait(false);
        }
        var trustedBinding = trustedContext?.IsolationProviderBinding;
        if (trustedContext is null || trustedBinding is null ||
            !MatchesSelectionContext(envelope.ConfirmedSelectionContext, trustedContext, expectedBinding.RunId) ||
            !MatchesSelectionContext(envelope.CandidateSelectionContext, trustedContext, expectedBinding.RunId))
            return envelope.Restore(expectedBinding);

        PinnedProviderBinding? ResolveBinding(PinnedProviderBindingEnvelope persisted) =>
            persisted.Matches(trustedBinding, expectedBinding.RunId) ? trustedBinding : null;

        return envelope.Restore(expectedBinding, ResolveBinding);
    }

    /// <summary>
    /// Returns true when stored roles and routes match trusted context and any stored provider binding matches.
    /// Returns false when persisted context differs; a missing persisted context is accepted.
    /// </summary>
    private static bool MatchesSelectionContext(
        WorkPlanSelectionContextEnvelope? persisted,
        WorkPlanRunSelectionContext trusted,
        string runId)
    {
        if (persisted is null)
            return true;
        if (persisted.Roles.IsDefault ||
            !string.Equals(
                JsonSerializer.Serialize(persisted.Roles, JsonOptions),
                JsonSerializer.Serialize(trusted.Roles, JsonOptions),
                StringComparison.Ordinal) ||
            persisted.ModelTaskSelections.IsDefault ||
            !string.Equals(
                JsonSerializer.Serialize(persisted.ModelTaskSelections, JsonOptions),
                JsonSerializer.Serialize(trusted.ModelTaskSelections, JsonOptions),
                StringComparison.Ordinal))
            return false;
        return persisted.IsolationProviderBinding is null ||
               trusted.IsolationProviderBinding is { } binding &&
               persisted.IsolationProviderBinding.Matches(binding, runId);
    }

    /// <summary>
    /// Accepts state only when gates and receipts use the decision actor's subject.
    /// </summary>
    private static void ValidateStateActor(CoordinatorDecisionState state, CoordinationActor actor)
    {
        if ((state.PendingGate is { } gate &&
             !string.Equals(gate.AuthorizedActorId, actor.Subject, StringComparison.Ordinal)) ||
            state.DecisionReceipts.Any(receipt =>
                !string.Equals(receipt.ActorId, actor.Subject, StringComparison.Ordinal)))
            throw InvalidPersistedState();
    }

    /// <summary>
    /// Filters the owner query by tenant and writer identity so a caller cannot lock another root's state.
    /// </summary>
    private NpgsqlCommand CreateOwnerBindingCommand(
        NpgsqlConnection connection,
        NpgsqlTransaction? transaction,
        CoordinationActor actor,
        SessionIdentity identity,
        string tenantId,
        bool forUpdate)
    {
        var lockClause = forUpdate ? "FOR UPDATE OF r, s" : string.Empty;
        var command = new NpgsqlCommand($"""
            SELECT r.tenant_id, r.execution_fence, r.execution_state, r.accepted_selection_hash,
                   s.execution_fence, s.writer_issuer, s.writer_subject, s.lifecycle_state
            FROM {_runs} AS r
            INNER JOIN {_sessions} AS s
              ON s.project_id = r.project_id AND s.run_id = r.run_id
            WHERE r.project_id = @project AND r.run_id = @run AND s.session_id = @session
              AND r.tenant_id = @tenant AND s.parent_session_id IS NULL
              AND s.writer_issuer = @issuer AND s.writer_subject = @subject
            {lockClause}
            """, connection, transaction);
        AddIdentity(command, identity);
        command.Parameters.AddWithValue("tenant", NpgsqlDbType.Varchar, tenantId);
        command.Parameters.AddWithValue("issuer", NpgsqlDbType.Varchar, actor.Issuer);
        command.Parameters.AddWithValue("subject", NpgsqlDbType.Varchar, actor.Subject);
        return command;
    }

    /// <summary>
    /// Rejects an owner binding unless the selection hash and run/session fences still agree on an active root.
    /// </summary>
    private static OwnerBinding ReadOwnerBinding(
        NpgsqlDataReader reader,
        string expectedSelectionHash,
        string expectedTenantId)
    {
        var tenantId = reader.GetString(0);
        var runFence = reader.GetInt64(1);
        var runState = reader.GetString(2);
        var selectionHash = reader.GetString(3).TrimEnd();
        var sessionFence = reader.GetInt64(4);
        var lifecycle = reader.GetString(7);
        if (tenantId != expectedTenantId ||
            runFence <= 0 ||
            sessionFence != runFence ||
            lifecycle != "active" ||
            runState == "completed" ||
            selectionHash.Length != 64 ||
            !string.Equals(selectionHash, expectedSelectionHash, StringComparison.Ordinal))
            throw new CoordinationException("coordinator_session_stale", StatusCodes.Status409Conflict);
        return new OwnerBinding(runFence, selectionHash, tenantId);
    }

    /// <summary>
    /// Validates actor syntax, selection scope, and Projects permission before decision operations.
    /// </summary>
    /// <exception cref="CoordinationException">The actor or selection does not authorize the supplied root session.</exception>
    private static void ValidateInput(
        CoordinationActor actor,
        SessionIdentity identity,
        AuthorizedRunSelection selection)
    {
        ArgumentNullException.ThrowIfNull(actor);
        ArgumentNullException.ThrowIfNull(selection);
        if (!Uri.TryCreate(actor.Issuer, UriKind.Absolute, out var issuer) ||
            issuer.Scheme != Uri.UriSchemeHttps ||
            !string.Equals(issuer.AbsoluteUri, actor.Issuer, StringComparison.Ordinal))
            throw new CoordinationException("coordinator_actor_invalid", StatusCodes.Status400BadRequest);
        CoordinationIdentity.ValidateIdentity(actor.Subject, nameof(actor.Subject));
        CoordinationIdentity.ValidateIdentity(identity.ProjectId, nameof(identity.ProjectId));
        CoordinationIdentity.ValidateIdentity(identity.RunId, nameof(identity.RunId));
        CoordinationIdentity.ValidateIdentity(identity.SessionId, nameof(identity.SessionId));
        var effective = selection.Selection;
        var authority = selection.Authorization;
        if (effective.ProjectId != identity.ProjectId ||
            effective.RunId != identity.RunId ||
            effective.Snapshot.ValueKind != JsonValueKind.Object ||
            effective.ProjectRevision < 1 ||
            effective.ProjectConfigurationRevision < 1 ||
            effective.PlatformRuntimeRevision < 1 ||
            string.IsNullOrWhiteSpace(effective.ContextRevision) ||
            authority.ContractVersion != 1 ||
            authority.Issuer != actor.Issuer ||
            authority.ActorId != actor.Subject ||
            string.IsNullOrWhiteSpace(authority.TenantId) ||
            authority.BoundProjectId != identity.ProjectId ||
            authority.BoundRunId != identity.RunId ||
            authority.MembershipRevision < 1 ||
            authority.EffectiveAuthority.IsDefault ||
            !authority.EffectiveAuthority.Any(entry =>
                entry.ResourceType == "project" &&
                entry.ResourceId == identity.ProjectId &&
                !entry.Permissions.IsDefault &&
                entry.Permissions.Any(permission =>
                    permission.Permission == "acceptRunSelection" &&
                    permission.RoleRevision > 0)))
            throw new CoordinationException("coordinator_selection_invalid", StatusCodes.Status409Conflict);
    }

    /// <summary>
    /// Hashes the exact accepted selection snapshot used by the decision owner.
    /// </summary>
    private static string HashSelection(EffectiveRunSelection selection) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(selection.Snapshot.GetRawText())));

    private static void AddIdentity(NpgsqlCommand command, SessionIdentity identity)
    {
        command.Parameters.AddWithValue("project", NpgsqlDbType.Varchar, identity.ProjectId);
        command.Parameters.AddWithValue("run", NpgsqlDbType.Varchar, identity.RunId);
        command.Parameters.AddWithValue("session", NpgsqlDbType.Varchar, identity.SessionId);
    }

    /// <summary>
    /// Validates a bounded stable identifier used as an idempotency key, request ID, or action kind.
    /// </summary>
    private static void ValidateIdempotency(string value, string name)
    {
        CoordinationIdentity.ValidateIdentity(value, name);
        if (value.Length > 128)
            throw new CoordinationException("coordinator_decision_invalid", StatusCodes.Status400BadRequest);
    }

    private static string GetGateKind(CoordinatorGateKind kind) => kind switch
    {
        CoordinatorGateKind.OutcomeConfirmation => "outcome",
        CoordinatorGateKind.GeneratedWorkflowConfirmation => "workflow_first_use",
        CoordinatorGateKind.WorkPlanConfirmation => "work_plan",
        CoordinatorGateKind.ScopeChangeConfirmation => "scope_change",
        CoordinatorGateKind.Question => "question",
        CoordinatorGateKind.Approval => "approval",
        _ => throw new CoordinationException("coordinator_gate_invalid", StatusCodes.Status400BadRequest)
    };

    /// <summary>
    /// Creates the fail-closed error used when durable decision state cannot be trusted.
    /// </summary>
    private static CoordinationException InvalidPersistedState() =>
        new("coordinator_state_invalid", StatusCodes.Status503ServiceUnavailable);

    /// <summary>
    /// Holds the run fence, accepted selection hash, and tenant verified for a decision operation.
    /// </summary>
    private sealed record OwnerBinding(long RunFence, string SelectionHash, string TenantId);

    private sealed record ActionGrantIntent(string ActionId, string StepId);

    private sealed record PersistedDecisionPayload(
        CoordinatorDecisionStateEnvelope Envelope,
        bool TransitionAccepted,
        ImmutableArray<WorkflowValidationIssue> Issues,
        JsonElement? TransitionValue);

    private sealed record CoordinatorDecisionPersistedRecord(
        Guid DecisionId,
        string RequestId,
        string ActionKind,
        string CommandHash,
        string DecisionState,
        long StateVersion,
        CoordinatorDecisionStateEnvelope Envelope,
        ImmutableArray<WorkflowValidationIssue> Issues,
        JsonElement? TransitionValue);
}

internal sealed record CoordinatorDecisionCurrentState(
    CoordinatorDecisionState State,
    long StateVersion,
    string SelectionHash);

internal sealed record CoordinatorDecisionPersistedResult(
    Guid DecisionId,
    long StateVersion,
    bool TransitionAccepted,
    CoordinatorDecisionState State,
    ImmutableArray<WorkflowValidationIssue> Issues,
    JsonElement? TransitionValue);
