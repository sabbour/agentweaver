using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Agentweaver.Orchestrator.Core;
using Agentweaver.Identity;
using Agentweaver.Persistence.Postgres;
using Npgsql;
using NpgsqlTypes;

namespace Agentweaver.Orchestrator;

internal sealed class WorkflowGenerationJobStore(NpgsqlDataSource dataSource, string schema)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 32
    };
    private static readonly JsonSerializerOptions PolicyReadProofJsonOptions = new(JsonOptions)
    {
        RespectRequiredConstructorParameters = true
    };

    private readonly string _schema = $"\"{schema}\"";
    private readonly string _table = $"\"{schema}\".workflow_generation_jobs";
    private readonly string _evidenceTable = $"\"{schema}\".maf_runtime_evidence_receipts";
    private readonly string _outboxEvents = $"\"{schema}\".outbox_events";
    private const string PolicyReadNoSendEventType = "orchestrator.workflow_generation.policy_read_no_send";

    internal async Task<bool> IsAvailableAsync(CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand($"""
            SELECT EXISTS (
                SELECT 1 FROM {_schema}.coordination_schema_migrations WHERE version = 46)
                AND to_regclass(@table) IS NOT NULL
            """, connection);
        command.Parameters.AddWithValue("table", NpgsqlDbType.Text, $"{schema}.workflow_generation_jobs");
        return (bool)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
    }

    internal async Task<bool> IsPlanAvailableAsync(CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand($"""
            SELECT EXISTS (
                SELECT 1 FROM {_schema}.coordination_schema_migrations WHERE version = 54)
                AND to_regclass(@table) IS NOT NULL
            """, connection);
        command.Parameters.AddWithValue("table", NpgsqlDbType.Text, $"{schema}.workflow_generation_jobs");
        return (bool)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
    }

    internal async Task<string?> ReadJobKindAsync(
        string projectId, Guid jobId, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            $"SELECT job_kind FROM {_table} WHERE project_id = @project AND job_id = @job", connection);
        command.Parameters.AddWithValue("project", NpgsqlDbType.Varchar, projectId);
        command.Parameters.AddWithValue("job", NpgsqlDbType.Uuid, jobId);
        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string;
    }

    internal async Task<WorkflowGenerationCreateResult> CreatePlanOrGetAsync(
        WorkPlanGenerationJobCreate create,
        CancellationToken cancellationToken)
    {
        try
        {
            var existing = await ReadPlanByIdempotencyKeyAsync(
                create.Common.TenantId, create.Common.ProjectId, create.Common.ActorIssuer,
                create.Common.ActorId, create.Common.IdempotencyKey, cancellationToken)
                .ConfigureAwait(false);
            if (existing is not null)
                return ComparePlanCreate(existing, create);

            await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
            await using var command = new NpgsqlCommand($"""
                INSERT INTO {_table}
                    (job_kind, workflow_job_id, task_id, task_revision, job_id, native_request_id,
                     project_id, run_id, session_id, tenant_id, actor_issuer, actor_id,
                     idempotency_key, request_fingerprint, prompt, prompt_sha256,
                     expected_decision_state_version, configuration_revision,
                     accepted_selection_hash, execution_fence, runtime_instance_id,
                     registration_revision, model_selection_reference)
                VALUES
                    ('work-plan', @workflowJob, @task, @taskRevision, @job, @nativeRequest,
                     @project, @run, @session, @tenant, @issuer, @actor, @key, @fingerprint,
                     @prompt, @promptHash, @decisionVersion, @configurationRevision,
                     @selectionHash, @fence, @runtime, @registrationRevision, @model)
                """, connection);
            AddPlanCreateParameters(command, create);
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            var created = await ReadPlanAsync(
                create.Common.ProjectId, create.Common.JobId, cancellationToken).ConfigureAwait(false)
                ?? throw new InvalidOperationException("The work-plan generation job was not stored.");
            return new WorkflowGenerationCreateResult(created.ToCommon(), WorkflowGenerationCreateDisposition.Created);
        }
        catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            var existing = await ReadPlanByIdempotencyKeyAsync(
                create.Common.TenantId, create.Common.ProjectId, create.Common.ActorIssuer,
                create.Common.ActorId, create.Common.IdempotencyKey, cancellationToken)
                .ConfigureAwait(false);
            existing ??= await ReadPlanByExactScopeAsync(create, cancellationToken).ConfigureAwait(false);
            if (existing is null) throw;
            return ComparePlanCreate(existing, create);
        }
    }

    internal async Task<WorkPlanGenerationJob?> ReadPlanAsync(
        string projectId, Guid jobId, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var command = CreatePlanReadCommand(
            connection, null, "project_id = @project AND job_id = @job");
        command.Parameters.AddWithValue("project", NpgsqlDbType.Varchar, projectId);
        command.Parameters.AddWithValue("job", NpgsqlDbType.Uuid, jobId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? ReadPlanJob(reader) : null;
        }
        catch (JsonException exception)
        {
            throw new CoordinationException(
                "work_plan_generation_result_unavailable", StatusCodes.Status503ServiceUnavailable,
                exception);
        }
    }

    internal async Task<WorkPlanGenerationJob?> ReadPlanByIdempotencyKeyAsync(
        string tenantId,
        string projectId,
        string actorIssuer,
        string actorId,
        string idempotencyKey,
        CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var command = CreatePlanReadCommand(
            connection, null,
            "tenant_id = @tenant AND project_id = @project AND actor_issuer = @issuer " +
            "AND actor_id = @actor AND idempotency_key = @key");
        command.Parameters.AddWithValue("tenant", NpgsqlDbType.Varchar, tenantId);
        command.Parameters.AddWithValue("project", NpgsqlDbType.Varchar, projectId);
        command.Parameters.AddWithValue("issuer", NpgsqlDbType.Varchar, actorIssuer);
        command.Parameters.AddWithValue("actor", NpgsqlDbType.Varchar, actorId);
        command.Parameters.AddWithValue("key", NpgsqlDbType.Varchar, idempotencyKey);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? ReadPlanJob(reader) : null;
        }
        catch (JsonException exception)
        {
            throw new CoordinationException(
                "work_plan_generation_result_unavailable", StatusCodes.Status503ServiceUnavailable,
                exception);
        }
    }

    internal async Task<WorkPlanGenerationJob?> TryBeginPlanExecutionAsync(
        string projectId, Guid jobId, CancellationToken cancellationToken)
    {
        var executable = await TryBeginExecutionCoreAsync(projectId, jobId, cancellationToken).ConfigureAwait(false);
        return executable ? await ReadPlanAsync(projectId, jobId, cancellationToken).ConfigureAwait(false) : null;
    }

    internal async Task<bool> CompletePlanAsync(
        string projectId,
        Guid jobId,
        WorkPlanGenerationJobResult result,
        CancellationToken cancellationToken)
    {
        var job = await ReadPlanAsync(projectId, jobId, cancellationToken).ConfigureAwait(false);
        if (job is null ||
            !HasValidPlanResult(job, result) ||
            !await HasPersistedCompletionAsync(job.ToCommon(), result.NativeCompletion, cancellationToken)
                .ConfigureAwait(false))
            return false;
        var serialized = JsonSerializer.Serialize(result, JsonOptions);
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand($"""
            UPDATE {_table}
            SET status = 'completed', execution_phase = 'quiesced',
                failure_code = NULL, failure_message = NULL,
                result_json = @result::jsonb, updated_at = clock_timestamp()
            WHERE project_id = @project AND job_id = @job AND job_kind = 'work-plan'
              AND (status = 'running' OR
                   (status = 'failed' AND failure_code = 'work_plan_generation_outcome_indeterminate'))
              AND execution_phase = 'send-admitted'
            """, connection);
        command.Parameters.AddWithValue("project", NpgsqlDbType.Varchar, projectId);
        command.Parameters.AddWithValue("job", NpgsqlDbType.Uuid, jobId);
        command.Parameters.AddWithValue("result", NpgsqlDbType.Jsonb, serialized);
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 1;
    }

    internal async Task<WorkflowGenerationCreateResult> CreateOrGetAsync(
        WorkflowGenerationJobCreate create,
        CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using var insert = new NpgsqlCommand($"""
            INSERT INTO {_table}
                (job_id, native_request_id, project_id, run_id, session_id, tenant_id,
                 actor_issuer, actor_id, idempotency_key, request_fingerprint, prompt,
                 prompt_sha256, expected_decision_state_version, configuration_revision,
                 accepted_selection_hash, execution_fence, runtime_instance_id,
                 registration_revision, model_selection_reference)
            VALUES
                (@job, @nativeRequest, @project, @run, @session, @tenant,
                 @issuer, @actor, @key, @fingerprint, @prompt,
                 @promptHash, @decisionVersion, @configurationRevision,
                 @selectionHash, @fence, @runtime, @registrationRevision, @model)
            ON CONFLICT (tenant_id, project_id, actor_issuer, actor_id, idempotency_key)
            DO NOTHING
            """, connection, transaction);
        insert.Parameters.AddWithValue("job", NpgsqlDbType.Uuid, create.JobId);
        insert.Parameters.AddWithValue("nativeRequest", NpgsqlDbType.Uuid, create.NativeRequestId);
        insert.Parameters.AddWithValue("project", NpgsqlDbType.Varchar, create.ProjectId);
        insert.Parameters.AddWithValue("run", NpgsqlDbType.Varchar, create.RunId);
        insert.Parameters.AddWithValue("session", NpgsqlDbType.Varchar, create.SessionId);
        insert.Parameters.AddWithValue("tenant", NpgsqlDbType.Varchar, create.TenantId);
        insert.Parameters.AddWithValue("issuer", NpgsqlDbType.Varchar, create.ActorIssuer);
        insert.Parameters.AddWithValue("actor", NpgsqlDbType.Varchar, create.ActorId);
        insert.Parameters.AddWithValue("key", NpgsqlDbType.Varchar, create.IdempotencyKey);
        insert.Parameters.AddWithValue("fingerprint", NpgsqlDbType.Char, create.RequestFingerprint);
        insert.Parameters.AddWithValue("prompt", NpgsqlDbType.Text, create.Prompt);
        insert.Parameters.AddWithValue("promptHash", NpgsqlDbType.Char, create.PromptSha256);
        insert.Parameters.AddWithValue("decisionVersion", NpgsqlDbType.Bigint, create.ExpectedDecisionStateVersion);
        insert.Parameters.AddWithValue("configurationRevision", NpgsqlDbType.Bigint, create.ConfigurationRevision);
        insert.Parameters.AddWithValue("selectionHash", NpgsqlDbType.Char, create.AcceptedSelectionHash);
        insert.Parameters.AddWithValue("fence", NpgsqlDbType.Bigint, create.ExecutionFence);
        insert.Parameters.AddWithValue("runtime", NpgsqlDbType.Uuid, create.RuntimeInstanceId);
        insert.Parameters.AddWithValue("registrationRevision", NpgsqlDbType.Bigint, create.RegistrationRevision);
        insert.Parameters.AddWithValue("model", NpgsqlDbType.Varchar, create.ModelSelectionReference);
        bool inserted;
        try
        {
            inserted = await insert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 1;
        }
        catch (PostgresException exception) when (
            exception.SqlState == "55000" && exception.MessageText == "workflow_generation_run_unavailable")
        {
            throw new CoordinationException(
                "workflow_generation_run_unavailable", StatusCodes.Status409Conflict, exception);
        }
        // The insert trigger share-locks the run row first; a held run rolls back the uncommitted insert.
        if (await CheckpointRecoveryHold.IsHeldAsync(
                connection, transaction, _schema, create.ProjectId, create.RunId, cancellationToken)
            .ConfigureAwait(false))
            throw new CoordinationException(
                "checkpoint_recovery_dispatch_held", StatusCodes.Status409Conflict);
        var job = await ReadByKeyAsync(
            connection,
            transaction,
            create.TenantId,
            create.ProjectId,
            create.ActorIssuer,
            create.ActorId,
            create.IdempotencyKey,
            cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException("The workflow-generation job was not stored.");
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);

        if (inserted)
            return new(job, WorkflowGenerationCreateDisposition.Created);
        if (job.RequestFingerprint == create.RequestFingerprint)
            return new(job, WorkflowGenerationCreateDisposition.Existing);
        var bindingChanged =
            job.RunId != create.RunId ||
            job.SessionId != create.SessionId ||
            job.ConfigurationRevision != create.ConfigurationRevision ||
            job.AcceptedSelectionHash != create.AcceptedSelectionHash ||
            job.ExecutionFence != create.ExecutionFence ||
            job.RuntimeInstanceId != create.RuntimeInstanceId ||
            job.RegistrationRevision != create.RegistrationRevision ||
            job.ModelSelectionReference != create.ModelSelectionReference;
        return new(job, bindingChanged
            ? WorkflowGenerationCreateDisposition.BindingStale
            : WorkflowGenerationCreateDisposition.Conflict);
    }

    internal async Task<WorkflowGenerationJob?> ReadAsync(
        string projectId,
        Guid jobId,
        CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var command = CreateReadCommand(connection, null, "project_id = @project AND job_id = @job");
        command.Parameters.AddWithValue("project", NpgsqlDbType.Varchar, projectId);
        command.Parameters.AddWithValue("job", NpgsqlDbType.Uuid, jobId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? ReadJob(reader) : null;
        }
        catch (JsonException exception)
        {
            throw new CoordinationException(
                "workflow_generation_result_unavailable", StatusCodes.Status503ServiceUnavailable, exception);
        }

    }

    internal async Task<WorkflowGenerationJob?> ReadByIdempotencyKeyAsync(
        string tenantId,
        string projectId,
        string actorIssuer,
        string actorId,
        string idempotencyKey,
        CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var command = CreateReadCommand(
            connection,
            null,
            "tenant_id = @tenant AND project_id = @project AND actor_issuer = @issuer " +
            "AND actor_id = @actor AND idempotency_key = @key");
        command.Parameters.AddWithValue("tenant", NpgsqlDbType.Varchar, tenantId);
        command.Parameters.AddWithValue("project", NpgsqlDbType.Varchar, projectId);
        command.Parameters.AddWithValue("issuer", NpgsqlDbType.Varchar, actorIssuer);
        command.Parameters.AddWithValue("actor", NpgsqlDbType.Varchar, actorId);
        command.Parameters.AddWithValue("key", NpgsqlDbType.Varchar, idempotencyKey);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? ReadJob(reader) : null;
        }
        catch (JsonException exception)
        {
            throw new CoordinationException(
                "workflow_generation_result_unavailable", StatusCodes.Status503ServiceUnavailable, exception);
        }
    }

    internal async Task<WorkflowGenerationJob?> TryBeginExecutionAsync(
        string projectId,
        Guid jobId,
        CancellationToken cancellationToken)
    {
        var executable = await TryBeginExecutionCoreAsync(projectId, jobId, cancellationToken).ConfigureAwait(false);
        return executable ? await ReadAsync(projectId, jobId, cancellationToken).ConfigureAwait(false) : null;
    }

    private async Task<bool> TryBeginExecutionCoreAsync(
        string projectId,
        Guid jobId,
        CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        // Only queued jobs transition here; an admitted request keeps its state for recovery.
        bool transitioned;
        await using (var update = new NpgsqlCommand($"""
            UPDATE {_table}
            SET status = 'running', execution_phase = 'pre-send', updated_at = clock_timestamp()
            WHERE project_id = @project AND job_id = @job AND status = 'queued'
            """, connection))
        {
            update.Parameters.AddWithValue("project", NpgsqlDbType.Varchar, projectId);
            update.Parameters.AddWithValue("job", NpgsqlDbType.Uuid, jobId);
            transitioned = await update.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 1;
        }
        await using var command = new NpgsqlCommand($"""
            SELECT status, execution_phase, failure_code
            FROM {_table}
            WHERE project_id = @project AND job_id = @job
            """, connection);
        command.Parameters.AddWithValue("project", NpgsqlDbType.Varchar, projectId);
        command.Parameters.AddWithValue("job", NpgsqlDbType.Uuid, jobId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            return false;
        var status = reader.GetString(0);
        var phase = reader.GetString(1);
        var failureCode = reader.IsDBNull(2) ? null : reader.GetString(2);
        return status == "running" && (transitioned && phase == "pre-send" ||
                phase == "send-admitted" && !transitioned) ||
            status == "failed" && phase == "send-admitted" &&
            failureCode is "workflow_generation_outcome_indeterminate"
                or "work_plan_generation_outcome_indeterminate";
    }

    internal async Task<bool> MarkSendAdmittedAsync(
        string projectId,
        Guid jobId,
        CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        string? runId;
        await using (var readRun = new NpgsqlCommand($"""
            SELECT run_id FROM {_table} WHERE project_id = @project AND job_id = @job
            """, connection))
        {
            readRun.Parameters.AddWithValue("project", NpgsqlDbType.Varchar, projectId);
            readRun.Parameters.AddWithValue("job", NpgsqlDbType.Uuid, jobId);
            runId = (string?)await readRun.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        }
        if (runId is null)
            return false;
        // Check the run's recovery hold in the same transaction that changes the send phase.
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        if (await CheckpointRecoveryHold.IsHeldAsync(
                connection, transaction, _schema, projectId, runId, cancellationToken).ConfigureAwait(false))
            return false;
        await using (var update = new NpgsqlCommand($"""
            UPDATE {_table}
            SET execution_phase = 'send-admitted', updated_at = clock_timestamp()
            WHERE project_id = @project AND run_id = @run AND job_id = @job AND status = 'running'
              AND execution_phase = 'pre-send'
            """, connection, transaction))
        {
            update.Parameters.AddWithValue("project", NpgsqlDbType.Varchar, projectId);
            update.Parameters.AddWithValue("run", NpgsqlDbType.Varchar, runId);
            update.Parameters.AddWithValue("job", NpgsqlDbType.Uuid, jobId);
            if (await update.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 1)
            {
                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                return true;
            }
        }

        WorkflowGenerationJob? current;
        await using (var kind = new NpgsqlCommand(
            $"SELECT job_kind FROM {_table} WHERE project_id = @project AND job_id = @job",
            connection, transaction))
        {
            kind.Parameters.AddWithValue("project", NpgsqlDbType.Varchar, projectId);
            kind.Parameters.AddWithValue("job", NpgsqlDbType.Uuid, jobId);
            var value = await kind.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string;
            await using var read = value == "work-plan"
                ? CreatePlanReadCommand(
                    connection, transaction,
                    "project_id = @project AND run_id = @run AND job_id = @job")
                : CreateReadCommand(
                    connection, transaction,
                    "project_id = @project AND run_id = @run AND job_id = @job");
            read.Parameters.AddWithValue("project", NpgsqlDbType.Varchar, projectId);
            read.Parameters.AddWithValue("run", NpgsqlDbType.Varchar, runId);
            read.Parameters.AddWithValue("job", NpgsqlDbType.Uuid, jobId);
            await using var reader = await read.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            current = await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
                ? value == "work-plan"
                    ? ReadPlanJob(reader).ToCommon()
                    : ReadJob(reader)
                : null;
        }
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        // Return true for a running or failed row that already crossed the send boundary.
        return current is { Status: "running" or "failed", ExecutionPhase: "send-admitted" };
    }

    internal async Task<bool> CompleteAsync(
        string projectId,
        Guid jobId,
        WorkflowGenerationJobResult result,
        CancellationToken cancellationToken)
    {
        // Require both a valid artifact and its persisted native completion before changing job state.
        var job = await ReadAsync(projectId, jobId, cancellationToken).ConfigureAwait(false);
        if (job is null ||
            !HasValidResult(job, result) ||
            !await HasPersistedCompletionAsync(job, result, cancellationToken).ConfigureAwait(false))
            return false;
        var serialized = JsonSerializer.Serialize(result, JsonOptions);
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand($"""
            UPDATE {_table}
            SET status = 'completed', execution_phase = 'quiesced',
                failure_code = NULL, failure_message = NULL,
                result_json = @result::jsonb, updated_at = clock_timestamp()
            WHERE project_id = @project AND job_id = @job
              AND (status = 'running' OR
                   (status = 'failed' AND failure_code = 'workflow_generation_outcome_indeterminate'))
              AND execution_phase = 'send-admitted'
            """, connection);
        command.Parameters.AddWithValue("project", NpgsqlDbType.Varchar, projectId);
        command.Parameters.AddWithValue("job", NpgsqlDbType.Uuid, jobId);
        command.Parameters.AddWithValue("result", NpgsqlDbType.Jsonb, serialized);
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 1;
    }

    internal async Task FailAsync(
        string projectId,
        Guid jobId,
        string code,
        string message,
        bool quiesced,
        CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        // Keep send-admitted jobs unresolved unless the caller has proof that native work is quiescent.
        await using var command = new NpgsqlCommand($"""
            UPDATE {_table}
            SET status = 'failed',
                execution_phase = CASE WHEN @quiesced THEN 'quiesced' ELSE execution_phase END,
                failure_code = @code, failure_message = @message, updated_at = clock_timestamp()
            WHERE project_id = @project AND job_id = @job
              AND (status IN ('queued', 'running') OR
                   (status = 'failed' AND execution_phase = 'send-admitted' AND
                    failure_code IN ('workflow_generation_outcome_indeterminate',
                                     'work_plan_generation_outcome_indeterminate')))
            """, connection);
        command.Parameters.AddWithValue("project", NpgsqlDbType.Varchar, projectId);
        command.Parameters.AddWithValue("job", NpgsqlDbType.Uuid, jobId);
        command.Parameters.AddWithValue("code", NpgsqlDbType.Varchar, code);
        command.Parameters.AddWithValue("message", NpgsqlDbType.Varchar, message);
        command.Parameters.AddWithValue("quiesced", NpgsqlDbType.Boolean, quiesced);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    internal async Task MarkQuiescedAsync(
        string projectId,
        Guid jobId,
        CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand($"""
            UPDATE {_table}
            SET execution_phase = 'quiesced', updated_at = clock_timestamp()
            WHERE project_id = @project AND job_id = @job
              AND status IN ('running', 'cancelled', 'failed')
              AND execution_phase IN ('pre-send', 'send-admitted')
            """, connection);
        command.Parameters.AddWithValue("project", NpgsqlDbType.Varchar, projectId);
        command.Parameters.AddWithValue("job", NpgsqlDbType.Uuid, jobId);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    internal static bool MatchesPolicyReadProof(WorkflowGenerationJob job, RuntimeWorkflowPolicyReadNoSend proof) =>
        proof.Matches(job.JobId, job.NativeRequestId, job.PromptSha256, job.RuntimeInstanceId,
            job.RegistrationRevision, job.ExecutionFence) && Hash(job.Prompt) == job.PromptSha256;

    internal static bool CanRecordPolicyReadFailure(WorkflowGenerationJob job) =>
        job.ExecutionPhase == "send-admitted" &&
        (job.Status == "running" ||
         job is { Status: "failed", FailureCode: "workflow_generation_outcome_indeterminate" });

    private static Guid PolicyReadProofId(Guid jobId, Guid requestId) =>
        new(Convert.FromHexString(Hash($"workflow-generation-policy-read:{jobId:D}:{requestId:D}"))[..16]);

    internal async Task<bool> RecordPolicyReadFailureAsync(
        WorkflowGenerationJob job, RuntimeWorkflowPolicyReadNoSend proof, RuntimeRegistration registration,
        ExecutableActionGrantOwnerStore actionGrants, Func<bool> authorityIsUsable,
        CancellationToken cancellationToken)
    {
        if (!CanRecordPolicyReadFailure(job) || !MatchesPolicyReadProof(job, proof) ||
            RuntimeContractValidation.RegistrationHash(registration) != proof.RegistrationHash)
            return false;
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var owner = await actionGrants.ReadCoordinatorRootDecisionAsync(
            connection, transaction, registration.Binding, cancellationToken, acceptedOnly: false).ConfigureAwait(false);
        if (owner.StateVersion != job.ExpectedDecisionStateVersion || !authorityIsUsable())
            return false;
        await using var update = new NpgsqlCommand($"""
            UPDATE {_table} j
            SET status = 'failed', failure_code = 'workflow_generation_policy_read_failed',
                failure_message = 'Model authorization failed before the model request. No model request was sent.',
                updated_at = clock_timestamp()
            FROM {_schema}.maf_root_model_turn_admissions a
            WHERE j.project_id = @project AND j.job_id = @job AND j.run_id = @run
              AND j.execution_phase = 'send-admitted'
              AND (j.status = 'running' OR
                   (j.status = 'failed' AND j.failure_code = 'workflow_generation_outcome_indeterminate'))
              AND j.native_request_id = @request AND j.prompt_sha256 = @prompt
              AND j.runtime_instance_id = @runtime AND j.registration_revision = @revision
              AND j.execution_fence = @fence
              AND a.project_id = j.project_id AND a.run_id = j.run_id AND a.request_id = j.native_request_id
              AND a.root_session_id = j.session_id AND a.tenant_id = j.tenant_id
              AND a.actor_issuer = j.actor_issuer AND a.actor_id = j.actor_id
              AND a.accepted_selection_hash = j.accepted_selection_hash AND a.prompt_hash = j.prompt_sha256
              AND a.execution_fence = j.execution_fence AND a.decision_state_version = j.expected_decision_state_version
              AND a.decision_id = @decision AND a.decision_state_version = @decisionVersion
            """, connection, transaction);
        update.Parameters.AddWithValue("project", job.ProjectId);
        update.Parameters.AddWithValue("job", job.JobId);
        update.Parameters.AddWithValue("run", job.RunId);
        update.Parameters.AddWithValue("request", proof.RequestId);
        update.Parameters.AddWithValue("prompt", proof.PromptHash);
        update.Parameters.AddWithValue("runtime", proof.NativeCalls.RuntimeInstanceId);
        update.Parameters.AddWithValue("revision", proof.NativeCalls.RegistrationRevision);
        update.Parameters.AddWithValue("fence", proof.ExecutionFence);
        update.Parameters.AddWithValue("decision", owner.DecisionId);
        update.Parameters.AddWithValue("decisionVersion", owner.StateVersion);
        if (await update.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) != 1)
            return false;

        var eventId = PolicyReadProofId(job.JobId, proof.RequestId);
        await new PostgresOutbox(dataSource, schema).EnqueueAsync(connection, transaction, new OutboxEvent(
            eventId, WorkflowGenerationZeroCreditNoSendProof.StreamId(job.ProjectId, job.RunId),
            $"workflow-generation-policy-read-no-send/{eventId:D}", PolicyReadNoSendEventType, 1,
            JsonSerializer.SerializeToElement(proof, JsonOptions), DateTimeOffset.UtcNow), cancellationToken)
            .ConfigureAwait(false);
        if (!authorityIsUsable())
            return false;
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return true;
    }

    internal async Task<bool> HasUnresolvedNativeWorkAsync(
        string projectId,
        string runId,
        CancellationToken cancellationToken)
    {
        if (!await IsAvailableAsync(cancellationToken).ConfigureAwait(false))
            return false;
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand($"""
            SELECT EXISTS (
                SELECT 1 FROM {_table}
                WHERE project_id = @project AND run_id = @run
                  AND execution_phase = 'send-admitted'
                  AND status IN ('running', 'cancelled', 'failed'))
            """, connection);
        command.Parameters.AddWithValue("project", NpgsqlDbType.Varchar, projectId);
        command.Parameters.AddWithValue("run", NpgsqlDbType.Varchar, runId);
        return (bool)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
    }

    internal async Task ReconcileTerminalQuiescenceAsync(
        string projectId,
        string runId,
        Func<CancellationToken, Task> requireCurrent,
        CancellationToken cancellationToken)
    {
        if (!await IsAvailableAsync(cancellationToken).ConfigureAwait(false))
            return;
        var jobs = new List<Guid>();
        await using (var connection = await dataSource.OpenConnectionAsync(cancellationToken))
        await using (var command = new NpgsqlCommand($"""
            SELECT job_id FROM {_table}
            WHERE project_id = @project AND run_id = @run
              AND execution_phase = 'send-admitted'
              AND status IN ('running', 'cancelled', 'failed')
            ORDER BY created_at, job_id
            LIMIT 101
            """, connection))
        {
            command.Parameters.AddWithValue("project", projectId);
            command.Parameters.AddWithValue("run", runId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                jobs.Add(reader.GetGuid(0));
        }

        // Recheck each candidate under its job lock; only stored quiescence evidence can retire the send phase.
        foreach (var jobId in jobs)
        {
            await WithExecutionLockAsync(projectId, jobId, async token =>
            {
                var jobKind = await ReadJobKindAsync(projectId, jobId, token).ConfigureAwait(false);
                var job = jobKind switch
                {
                    "workflow" => await ReadAsync(projectId, jobId, token).ConfigureAwait(false),
                    "work-plan" => (await ReadPlanAsync(projectId, jobId, token).ConfigureAwait(false))?.ToCommon(),
                    _ => null,
                };
                if (job is null || job.RunId != runId || job.ExecutionPhase != "send-admitted" ||
                    job.Status is not ("running" or "cancelled" or "failed") ||
                    !await HasQuiescenceProofAsync(job, token).ConfigureAwait(false))
                    return;
                await requireCurrent(token).ConfigureAwait(false);
                await MarkQuiescedAsync(projectId, jobId, token).ConfigureAwait(false);
            }, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<bool> HasQuiescenceProofAsync(
        WorkflowGenerationJob job,
        CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand($"""
            SELECT proof.kind, proof.payload
            FROM {_schema}.maf_root_model_turn_admissions a
            CROSS JOIN LATERAL (
                SELECT e.receipt_kind AS kind, e.receipt_json::text AS payload
                FROM {_evidenceTable} e
                WHERE e.project_id = a.project_id AND e.run_id = a.run_id AND e.attempt_id = a.request_id
                  AND e.receipt_kind IN ('native-root-turn-completion', 'numeric-limit-native-no-send')
                UNION ALL
                SELECT o.event_type, o.payload::text
                FROM {_outboxEvents} o
                WHERE o.id = @proofId AND o.stream_id = @proofStream
                  AND o.event_type = '{PolicyReadNoSendEventType}' AND o.event_version = 1
            ) proof
            WHERE a.project_id = @project AND a.run_id = @run AND a.request_id = @request
              AND a.root_session_id = @session AND a.tenant_id = @tenant
              AND a.actor_issuer = @issuer AND a.actor_id = @actor
              AND a.accepted_selection_hash = @selection AND a.prompt_hash = @prompt
              AND a.execution_fence = @fence AND a.decision_state_version = @decision
            """, connection);
        command.Parameters.AddWithValue("project", job.ProjectId);
        command.Parameters.AddWithValue("run", job.RunId);
        command.Parameters.AddWithValue("request", job.NativeRequestId);
        command.Parameters.AddWithValue("session", job.SessionId);
        command.Parameters.AddWithValue("tenant", job.TenantId);
        command.Parameters.AddWithValue("issuer", job.ActorIssuer);
        command.Parameters.AddWithValue("actor", job.ActorId);
        command.Parameters.AddWithValue("selection", job.AcceptedSelectionHash);
        command.Parameters.AddWithValue("prompt", job.PromptSha256);
        command.Parameters.AddWithValue("fence", job.ExecutionFence);
        command.Parameters.AddWithValue("decision", job.ExpectedDecisionStateVersion);
        command.Parameters.AddWithValue("proofId", PolicyReadProofId(job.JobId, job.NativeRequestId));
        command.Parameters.AddWithValue("proofStream",
            WorkflowGenerationZeroCreditNoSendProof.StreamId(job.ProjectId, job.RunId));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        // The admission row binds evidence to this job; validate the receipt payload before trusting it.
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            try
            {
                var json = reader.GetString(1);
                var kind = reader.GetString(0);
                if (kind == PolicyReadNoSendEventType)
                {
                    if (JsonSerializer.Deserialize<RuntimeWorkflowPolicyReadNoSend>(json, PolicyReadProofJsonOptions) is { } proof &&
                        MatchesPolicyReadProof(job, proof))
                        return true;
                }
                else if (kind == "native-root-turn-completion")
                {
                    var stored = JsonSerializer.Deserialize<RuntimeRootTurnCompletionLedgerReceipt>(json, JsonOptions);
                    if (stored is null)
                        continue;
                    var completion = stored.Validate().Completion;
                    var binding = completion.Registration.Binding;
                    var evidence = completion.ToEvidence();
                    if (stored.ProjectId == job.ProjectId && stored.RunId == job.RunId &&
                        binding.TenantId == job.TenantId && binding.SessionId == job.SessionId &&
                        binding.ActorIssuer == job.ActorIssuer && binding.ActorId == job.ActorId &&
                        evidence.RequestId == job.NativeRequestId && evidence.PromptSha256 == job.PromptSha256 &&
                        evidence.RuntimeInstanceId == job.RuntimeInstanceId &&
                        evidence.RegistrationRevision == job.RegistrationRevision &&
                        evidence.ExecutionFence == job.ExecutionFence &&
                        evidence.AcceptedSelectionHash == job.AcceptedSelectionHash &&
                        evidence.ModelSelectionReference == job.ModelSelectionReference)
                        return true;
                }
                else
                {
                    var stored = JsonSerializer.Deserialize<RuntimeNumericLimitNativeNoSendReceipt>(json, JsonOptions);
                    if (stored is null)
                        continue;
                    stored.Validate();
                    if (stored.ProjectId == job.ProjectId && stored.RunId == job.RunId &&
                        stored.RootSessionId == job.SessionId && stored.SessionId == job.SessionId &&
                        stored.AttemptId == job.NativeRequestId && stored.RuntimeInstanceId == job.RuntimeInstanceId &&
                        stored.RegistrationRevision == job.RegistrationRevision &&
                        stored.ExecutionFence == job.ExecutionFence)
                        return true;
                }
            }
            catch (Exception exception) when (exception is JsonException or RuntimeAuthorizationException)
            {
                // Invalid evidence cannot authorize cleanup.
            }
        }
        return await ReadZeroCreditNoSendProofAsync(job, cancellationToken).ConfigureAwait(false) is not null;
    }

    internal async Task<WorkflowGenerationZeroCreditNoSendStatus?> ReadZeroCreditNoSendStatusAsync(
        WorkflowGenerationJob job,
        CancellationToken cancellationToken)
    {
        var proof = await ReadZeroCreditNoSendProofAsync(job, cancellationToken).ConfigureAwait(false);
        return proof?.ToStatus();
    }

    private async Task<WorkflowGenerationZeroCreditNoSendProof?> ReadZeroCreditNoSendProofAsync(
        WorkflowGenerationJob job,
        CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using (var available = new NpgsqlCommand("SELECT to_regclass(@outbox) IS NOT NULL", connection))
        {
            available.Parameters.AddWithValue("outbox", NpgsqlDbType.Text, $"{schema}.outbox_events");
            if (!(bool)(await available.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!)
                return null;
        }

        var streamId = WorkflowGenerationZeroCreditNoSendProof.StreamId(job.ProjectId, job.RunId);
        var eventId = WorkflowGenerationZeroCreditNoSendProof.EventId(job.JobId, job.NativeRequestId);
        string? proofJson;
        await using (var command = new NpgsqlCommand($"""
            SELECT e.payload::text
            FROM {_outboxEvents} e
            JOIN {_schema}.maf_root_model_turn_admissions a
              ON a.project_id = @project AND a.run_id = @run AND a.request_id = @request
            WHERE e.id = @eventId
              AND e.stream_id = @stream
              AND e.event_type = 'orchestrator.workflow_generation.fixed_credit_no_send'
              AND e.event_version = 1
              AND a.root_session_id = @session AND a.tenant_id = @tenant
              AND a.actor_issuer = @issuer AND a.actor_id = @actor
              AND a.accepted_selection_hash = @selection AND a.prompt_hash = @prompt
              AND a.execution_fence = @fence AND a.decision_state_version = @decision
            """, connection))
        {
            command.Parameters.AddWithValue("eventId", NpgsqlDbType.Uuid, eventId);
            command.Parameters.AddWithValue("stream", NpgsqlDbType.Text, streamId);
            command.Parameters.AddWithValue("project", NpgsqlDbType.Varchar, job.ProjectId);
            command.Parameters.AddWithValue("run", NpgsqlDbType.Varchar, job.RunId);
            command.Parameters.AddWithValue("request", NpgsqlDbType.Uuid, job.NativeRequestId);
            command.Parameters.AddWithValue("session", NpgsqlDbType.Varchar, job.SessionId);
            command.Parameters.AddWithValue("tenant", NpgsqlDbType.Varchar, job.TenantId);
            command.Parameters.AddWithValue("issuer", NpgsqlDbType.Varchar, job.ActorIssuer);
            command.Parameters.AddWithValue("actor", NpgsqlDbType.Varchar, job.ActorId);
            command.Parameters.AddWithValue("selection", NpgsqlDbType.Char, job.AcceptedSelectionHash);
            command.Parameters.AddWithValue("prompt", NpgsqlDbType.Char, job.PromptSha256);
            command.Parameters.AddWithValue("fence", NpgsqlDbType.Bigint, job.ExecutionFence);
            command.Parameters.AddWithValue("decision", NpgsqlDbType.Bigint, job.ExpectedDecisionStateVersion);
            proofJson = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string;
        }
        if (proofJson is null)
            return null;

        try
        {
            var proof = JsonSerializer.Deserialize<WorkflowGenerationZeroCreditNoSendProof>(proofJson, JsonOptions);
            if (proof is null)
                return null;
            proof.Validate();
            if (!proof.MatchesJob(job) ||
                RuntimeContractValidation.Hash(Encoding.UTF8.GetBytes(job.Prompt)) != job.PromptSha256)
                return null;

            var guardJson = await ReadUniqueOutboxPayloadAsync(
                connection,
                streamId,
                "orchestrator.runtime.fixed_credit_denial",
                "payload->>'canonicalPayloadHash' = @hash",
                proof.GuardReceiptHash,
                cancellationToken).ConfigureAwait(false);
            if (guardJson is null)
                return null;
            var guard = JsonSerializer.Deserialize<RuntimeFixedCreditGuardReceipt>(guardJson, JsonOptions);
            if (guard is null)
                return null;
            RuntimeFixedCreditGuardContract.ValidateReceipt(guard);
            var binding = guard.Registration.Binding;
            if (guard.Stage != RuntimeFixedCreditGuardStage.HostPreQueue ||
                guard.Code != RuntimeFixedCreditGuardCode.HardLimitZero ||
                guard.RequestId != job.NativeRequestId ||
                guard.RequestHash != proof.RequestHash ||
                guard.Registration.RuntimeInstanceId != job.RuntimeInstanceId ||
                guard.Registration.Revision != job.RegistrationRevision ||
                binding.ProjectId != job.ProjectId ||
                binding.RunId != job.RunId ||
                binding.SessionId != job.SessionId ||
                binding.TenantId != job.TenantId ||
                binding.ActorIssuer != job.ActorIssuer ||
                binding.ActorId != job.ActorId ||
                binding.ProjectConfigurationRevision != job.ConfigurationRevision ||
                binding.AcceptedSelectionHash != job.AcceptedSelectionHash ||
                binding.ExecutionFence != job.ExecutionFence ||
                binding.ModelSelectionReference != job.ModelSelectionReference ||
                guard.RecordedAt != proof.RecordedAt)
                return null;

            var noSendJson = await ReadUniqueOutboxPayloadAsync(
                connection,
                streamId,
                "orchestrator.runtime.fixed_credit_no_send",
                "payload->>'guardReceiptHash' = @hash",
                proof.GuardReceiptHash,
                cancellationToken).ConfigureAwait(false);
            if (noSendJson is null)
                return null;
            var noSend = JsonSerializer.Deserialize<RuntimeFixedCreditNoSendReceipt>(noSendJson, JsonOptions);
            if (noSend is null ||
                noSend.ContractVersion != 1 ||
                noSend.CanonicalPayloadHash != proof.NoSendReceiptHash ||
                noSend.GuardReceiptHash != proof.GuardReceiptHash ||
                noSend.RegistrationHash != guard.RegistrationHash ||
                noSend.RuntimeInstanceId != job.RuntimeInstanceId ||
                noSend.RegistrationRevision != job.RegistrationRevision ||
                noSend.ExecutionFence != job.ExecutionFence ||
                noSend.RequestId != job.NativeRequestId ||
                noSend.Stage != RuntimeFixedCreditGuardStage.HostPreQueue ||
                noSend.SourceHash != guard.SourceHash ||
                noSend.SourceGrantId != guard.SourceGrantId ||
                noSend.SourceGrantRevision != guard.SourceGrantRevision ||
                noSend.BeforeCursorHash != proof.BeforeCursorHash ||
                noSend.AfterCursorHash != proof.AfterCursorHash ||
                noSend.BeforeCursorHash != noSend.AfterCursorHash ||
                noSend.ObservedEventCount != 0 ||
                !noSend.RangeComplete ||
                noSend.VerifiedAt != proof.VerifiedAt)
                return null;

            return proof;
        }
        catch (Exception exception) when (exception is JsonException or RuntimeAuthorizationException)
        {
            return null;
        }
    }

    private async Task<string?> ReadUniqueOutboxPayloadAsync(
        NpgsqlConnection connection,
        string streamId,
        string eventType,
        string predicate,
        string hash,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand($"""
            SELECT payload::text
            FROM {_outboxEvents}
            WHERE stream_id = @stream
              AND event_type = @eventType
              AND event_version = 1
              AND {predicate}
            LIMIT 2
            """, connection);
        command.Parameters.AddWithValue("stream", NpgsqlDbType.Text, streamId);
        command.Parameters.AddWithValue("eventType", NpgsqlDbType.Text, eventType);
        command.Parameters.AddWithValue("hash", NpgsqlDbType.Text, hash);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            return null;
        var payload = reader.GetString(0);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? null : payload;
    }

    internal async Task<bool> WithExecutionLockAsync(
        string projectId,
        Guid jobId,
        Func<CancellationToken, Task> action,
        CancellationToken cancellationToken)
    {
        var lockKey = $"workflow-generation:{projectId}:{jobId:D}";
        // Keep this session lock's connection open while the action runs, then release it in finally.
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using (var acquire = new NpgsqlCommand(
            "SELECT pg_try_advisory_lock(hashtextextended(@key, 0))", connection))
        {
            acquire.Parameters.AddWithValue("key", NpgsqlDbType.Text, lockKey);
            if (!(bool)(await acquire.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!)
                return false;
        }

        try
        {
            await action(cancellationToken).ConfigureAwait(false);
            return true;
        }
        finally
        {
            await using var release = new NpgsqlCommand(
                "SELECT pg_advisory_unlock(hashtextextended(@key, 0))", connection);
            release.Parameters.AddWithValue("key", NpgsqlDbType.Text, lockKey);
            await release.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
        }
    }

    internal static string Hash(string value) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    internal static bool HasSameCompletionEvidence(
        RuntimeRootTurnCompletionEvidence left,
        RuntimeRootTurnCompletionEvidence right) =>
        JsonSerializer.Serialize(left, JsonOptions) == JsonSerializer.Serialize(right, JsonOptions);

    internal static bool HasValidResult(
        WorkflowGenerationJob job,
        WorkflowGenerationJobResult? result)
    {
        if (result is null || result.WorkflowDefinition is null ||
            result.JobId != job.JobId ||
            result.ArtifactId == Guid.Empty ||
            result.NativeCompletion is null ||
            result.NativeCompletion.RequestId != job.NativeRequestId ||
            result.NativeCompletion.PromptSha256 != job.PromptSha256 ||
            result.NativeCompletion.RuntimeInstanceId != job.RuntimeInstanceId ||
            result.NativeCompletion.RegistrationRevision != job.RegistrationRevision ||
            result.NativeCompletion.ExecutionFence != job.ExecutionFence ||
            result.NativeCompletion.AcceptedSelectionHash != job.AcceptedSelectionHash ||
            result.NativeCompletion.ModelSelectionReference != job.ModelSelectionReference ||
            result.ConfigurationRevision != job.ConfigurationRevision ||
            result.AcceptedSelectionHash != job.AcceptedSelectionHash ||
            result.WorkflowDefinition.Origin != WorkflowDefinitionOrigin.Generated ||
            result.DefinitionSha256 != Hash(JsonSerializer.Serialize(result.WorkflowDefinition, JsonOptions)) ||
            !WorkflowDefinitionValidator.ValidateAndSnapshot(result.WorkflowDefinition).IsValid)
            return false;
        var artifactHash = Hash(
            $"{job.JobId:D}\0{result.WorkflowDefinition.Id}\0{result.WorkflowDefinition.Revision}\0{result.DefinitionSha256}");
        return result.ArtifactId == Guid.ParseExact(artifactHash[..32], "N");
    }

    internal async Task<bool> HasPersistedCompletionAsync(
        WorkflowGenerationJob job,
        WorkflowGenerationJobResult? result,
        CancellationToken cancellationToken)
        => result?.NativeCompletion is not null &&
            await HasPersistedCompletionAsync(job, result.NativeCompletion, cancellationToken)
                .ConfigureAwait(false);

    internal async Task<bool> HasPersistedCompletionAsync(
        WorkflowGenerationJob job,
        RuntimeRootTurnCompletionEvidence evidence,
        CancellationToken cancellationToken)
    {
        if (evidence is null)
            return false;
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand($"""
            SELECT receipt_json::text
            FROM {_evidenceTable}
            WHERE project_id = @project AND run_id = @run
              AND receipt_kind = 'native-root-turn-completion'
              AND attempt_id = @request
            """, connection);
        command.Parameters.AddWithValue("project", NpgsqlDbType.Varchar, job.ProjectId);
        command.Parameters.AddWithValue("run", NpgsqlDbType.Varchar, job.RunId);
        command.Parameters.AddWithValue("request", NpgsqlDbType.Uuid, job.NativeRequestId);
        var storedJson = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string;
        if (storedJson is null)
            return false;
        try
        {
            var stored = JsonSerializer.Deserialize<RuntimeRootTurnCompletionLedgerReceipt>(storedJson, JsonOptions);
            return stored is not null &&
                HasSameCompletionEvidence(stored.Validate().Completion.ToEvidence(), evidence);
        }
        catch (Exception exception) when (exception is JsonException or RuntimeAuthorizationException)
        {
            return false;
        }
    }

    private NpgsqlCommand CreateReadCommand(
        NpgsqlConnection connection,
        NpgsqlTransaction? transaction,
        string where) =>
        new($"""
            SELECT job_id, native_request_id, project_id, run_id, session_id, tenant_id,
                   actor_issuer, actor_id, idempotency_key, request_fingerprint, prompt,
                   prompt_sha256, expected_decision_state_version, configuration_revision,
                   accepted_selection_hash, execution_fence, runtime_instance_id,
                   registration_revision, model_selection_reference, status, execution_phase,
                   failure_code, failure_message, result_json::text, created_at, updated_at
            FROM {_table}
            WHERE job_kind = 'workflow' AND {where}
            """, connection, transaction);

    private NpgsqlCommand CreatePlanReadCommand(
        NpgsqlConnection connection,
        NpgsqlTransaction? transaction,
        string where) =>
        new($"""
            SELECT job_id, native_request_id, project_id, run_id, session_id, tenant_id,
                   actor_issuer, actor_id, idempotency_key, request_fingerprint, prompt,
                   prompt_sha256, expected_decision_state_version, configuration_revision,
                   accepted_selection_hash, execution_fence, runtime_instance_id,
                   registration_revision, model_selection_reference, workflow_job_id,
                   task_id, task_revision, status, execution_phase, failure_code,
                   failure_message, result_json::text, created_at, updated_at
            FROM {_table}
            WHERE job_kind = 'work-plan' AND {where}
            """, connection, transaction);

    private async Task<WorkflowGenerationJob?> ReadByKeyAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        string tenantId,
        string projectId,
        string actorIssuer,
        string actorId,
        string idempotencyKey,
        CancellationToken cancellationToken)
    {
        await using var command = CreateReadCommand(
            connection,
            transaction,
            "tenant_id = @tenant AND project_id = @project AND actor_issuer = @issuer " +
            "AND actor_id = @actor AND idempotency_key = @key FOR UPDATE");
        command.Parameters.AddWithValue("tenant", NpgsqlDbType.Varchar, tenantId);
        command.Parameters.AddWithValue("project", NpgsqlDbType.Varchar, projectId);
        command.Parameters.AddWithValue("issuer", NpgsqlDbType.Varchar, actorIssuer);
        command.Parameters.AddWithValue("actor", NpgsqlDbType.Varchar, actorId);
        command.Parameters.AddWithValue("key", NpgsqlDbType.Varchar, idempotencyKey);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? ReadJob(reader) : null;
    }

    private static WorkflowGenerationJob ReadJob(NpgsqlDataReader reader)
    {
        WorkflowGenerationJobResult? result = null;
        if (!reader.IsDBNull(23))
            result = JsonSerializer.Deserialize<WorkflowGenerationJobResult>(reader.GetString(23), JsonOptions);
        return new WorkflowGenerationJob(
            reader.GetGuid(0),
            reader.GetGuid(1),
            reader.GetString(2),
            reader.GetString(3),
            reader.GetString(4),
            reader.GetString(5),
            reader.GetString(6),
            reader.GetString(7),
            reader.GetString(8),
            reader.GetString(9),
            reader.GetString(10),
            reader.GetString(11),
            reader.GetInt64(12),
            reader.GetInt64(13),
            reader.GetString(14),
            reader.GetInt64(15),
            reader.GetGuid(16),
            reader.GetInt64(17),
            reader.GetString(18),
            reader.GetString(19),
            reader.GetString(20),
            reader.IsDBNull(21) ? null : reader.GetString(21),
            reader.IsDBNull(22) ? null : reader.GetString(22),
            result,
            reader.GetFieldValue<DateTimeOffset>(24),
            reader.GetFieldValue<DateTimeOffset>(25));
    }

    private static WorkPlanGenerationJob ReadPlanJob(NpgsqlDataReader reader)
    {
        WorkPlanGenerationJobResult? result = null;
        if (!reader.IsDBNull(26))
            result = JsonSerializer.Deserialize<WorkPlanGenerationJobResult>(reader.GetString(26), JsonOptions);
        return new(
            reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2), reader.GetString(3),
            reader.GetString(4), reader.GetString(5), reader.GetString(6), reader.GetString(7),
            reader.GetString(8), reader.GetString(9), reader.GetString(10), reader.GetString(11),
            reader.GetInt64(12), reader.GetInt64(13), reader.GetString(14), reader.GetInt64(15),
            reader.GetGuid(16), reader.GetInt64(17), reader.GetString(18), reader.GetGuid(19),
            reader.GetString(20), reader.GetInt64(21), reader.GetString(22), reader.GetString(23),
            reader.IsDBNull(24) ? null : reader.GetString(24),
            reader.IsDBNull(25) ? null : reader.GetString(25), result,
            reader.GetFieldValue<DateTimeOffset>(27), reader.GetFieldValue<DateTimeOffset>(28));
    }

    private static void AddPlanCreateParameters(
        NpgsqlCommand command, WorkPlanGenerationJobCreate create)
    {
        var common = create.Common;
        command.Parameters.AddWithValue("workflowJob", NpgsqlDbType.Uuid, create.WorkflowJobId);
        command.Parameters.AddWithValue("task", NpgsqlDbType.Varchar, create.TaskId);
        command.Parameters.AddWithValue("taskRevision", NpgsqlDbType.Bigint, create.TaskRevision);
        command.Parameters.AddWithValue("job", NpgsqlDbType.Uuid, common.JobId);
        command.Parameters.AddWithValue("nativeRequest", NpgsqlDbType.Uuid, common.NativeRequestId);
        command.Parameters.AddWithValue("project", NpgsqlDbType.Varchar, common.ProjectId);
        command.Parameters.AddWithValue("run", NpgsqlDbType.Varchar, common.RunId);
        command.Parameters.AddWithValue("session", NpgsqlDbType.Varchar, common.SessionId);
        command.Parameters.AddWithValue("tenant", NpgsqlDbType.Varchar, common.TenantId);
        command.Parameters.AddWithValue("issuer", NpgsqlDbType.Varchar, common.ActorIssuer);
        command.Parameters.AddWithValue("actor", NpgsqlDbType.Varchar, common.ActorId);
        command.Parameters.AddWithValue("key", NpgsqlDbType.Varchar, common.IdempotencyKey);
        command.Parameters.AddWithValue("fingerprint", NpgsqlDbType.Char, common.RequestFingerprint);
        command.Parameters.AddWithValue("prompt", NpgsqlDbType.Text, common.Prompt);
        command.Parameters.AddWithValue("promptHash", NpgsqlDbType.Char, common.PromptSha256);
        command.Parameters.AddWithValue(
            "decisionVersion", NpgsqlDbType.Bigint, common.ExpectedDecisionStateVersion);
        command.Parameters.AddWithValue(
            "configurationRevision", NpgsqlDbType.Bigint, common.ConfigurationRevision);
        command.Parameters.AddWithValue("selectionHash", NpgsqlDbType.Char, common.AcceptedSelectionHash);
        command.Parameters.AddWithValue("fence", NpgsqlDbType.Bigint, common.ExecutionFence);
        command.Parameters.AddWithValue("runtime", NpgsqlDbType.Uuid, common.RuntimeInstanceId);
        command.Parameters.AddWithValue(
            "registrationRevision", NpgsqlDbType.Bigint, common.RegistrationRevision);
        command.Parameters.AddWithValue(
            "model", NpgsqlDbType.Varchar, common.ModelSelectionReference);
    }

    private static WorkflowGenerationCreateResult ComparePlanCreate(
        WorkPlanGenerationJob job, WorkPlanGenerationJobCreate create)
    {
        var same = job.WorkflowJobId == create.WorkflowJobId &&
            job.TaskId == create.TaskId && job.TaskRevision == create.TaskRevision &&
            job.RunId == create.Common.RunId && job.SessionId == create.Common.SessionId &&
            job.RequestFingerprint == create.Common.RequestFingerprint;
        return new(job.ToCommon(), same
            ? WorkflowGenerationCreateDisposition.Existing
            : WorkflowGenerationCreateDisposition.Conflict);
    }

    private async Task<WorkPlanGenerationJob?> ReadPlanByExactScopeAsync(
        WorkPlanGenerationJobCreate create,
        CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var command = CreatePlanReadCommand(connection, null, """
            tenant_id = @tenant AND project_id = @project
            AND actor_issuer = @issuer AND actor_id = @actor
            AND run_id = @run AND session_id = @session
            AND workflow_job_id = @workflowJob
            AND task_id = @task AND task_revision = @taskRevision
            """);
        command.Parameters.AddWithValue("tenant", NpgsqlDbType.Varchar, create.Common.TenantId);
        command.Parameters.AddWithValue("project", NpgsqlDbType.Varchar, create.Common.ProjectId);
        command.Parameters.AddWithValue("issuer", NpgsqlDbType.Varchar, create.Common.ActorIssuer);
        command.Parameters.AddWithValue("actor", NpgsqlDbType.Varchar, create.Common.ActorId);
        command.Parameters.AddWithValue("run", NpgsqlDbType.Varchar, create.Common.RunId);
        command.Parameters.AddWithValue("session", NpgsqlDbType.Varchar, create.Common.SessionId);
        command.Parameters.AddWithValue("workflowJob", NpgsqlDbType.Uuid, create.WorkflowJobId);
        command.Parameters.AddWithValue("task", NpgsqlDbType.Varchar, create.TaskId);
        command.Parameters.AddWithValue("taskRevision", NpgsqlDbType.Bigint, create.TaskRevision);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? ReadPlanJob(reader) : null;
    }

    internal static bool HasValidPlanResult(
        WorkPlanGenerationJob job, WorkPlanGenerationJobResult? result)
    {
        if (result is null ||
            result.JobId != job.JobId ||
            result.WorkflowJobId != job.WorkflowJobId ||
            result.TaskId != job.TaskId ||
            result.TaskRevision != job.TaskRevision ||
            result.NativeCompletion is null ||
            result.NativeCompletion.RequestId != job.NativeRequestId ||
            result.NativeCompletion.PromptSha256 != job.PromptSha256 ||
            result.NativeCompletion.RuntimeInstanceId != job.RuntimeInstanceId ||
            result.NativeCompletion.RegistrationRevision != job.RegistrationRevision ||
            result.NativeCompletion.ExecutionFence != job.ExecutionFence ||
            result.NativeCompletion.AcceptedSelectionHash != job.AcceptedSelectionHash ||
            result.NativeCompletion.ModelSelectionReference != job.ModelSelectionReference ||
            result.ConfigurationRevision != job.ConfigurationRevision ||
            result.AcceptedSelectionHash != job.AcceptedSelectionHash ||
            !result.Plan.DenyAllTools ||
            result.Plan.TextOnlyGenerationJobId != job.JobId)
            return false;
        return result.Plan.Id.Length > 0 && result.Plan.Items.Length > 0;
    }
}
