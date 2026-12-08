using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Agentweaver.Abstractions;
using Agentweaver.Identity;
using Agentweaver.Orchestrator.Core;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Agentweaver.Orchestrator;

public static partial class CoordinationEndpoints
{
    internal static async Task RequireTextOnlyGeneratedPlanAsync(
        CoordinationActor actor,
        SessionIdentity identity,
        AuthorizedRunSelection selection,
        CoordinatorDecisionCurrentState current,
        WorkPlan plan,
        WorkflowGenerationJobStore jobs,
        BacklogOwnerStore backlog,
        CancellationToken cancellationToken)
    {
        if (plan.TextOnlyGenerationJobId is not { } jobId)
        {
            if (plan.DenyAllTools)
                throw new CoordinationException(
                    "work_plan_generation_binding_stale", StatusCodes.Status409Conflict);
            return;
        }
        var job = await jobs.ReadPlanAsync(identity.ProjectId, jobId, cancellationToken)
            .ConfigureAwait(false);
        var selectionHash = CoordinationOwnerStore.HashSelection(selection.Selection).ToLowerInvariant();
        if (!plan.DenyAllTools || job is null ||
            job.Status != "completed" ||
            !WorkflowGenerationJobStore.HasValidPlanResult(job, job.Result) ||
            !await jobs.HasPersistedCompletionAsync(
                job.ToCommon(), job.Result!.NativeCompletion, cancellationToken).ConfigureAwait(false) ||
            job.ActorIssuer != actor.Issuer || job.ActorId != actor.Subject ||
            job.TenantId != selection.Authorization.TenantId ||
            job.ProjectId != identity.ProjectId || job.RunId != identity.RunId ||
            job.SessionId != identity.SessionId ||
            job.ExpectedDecisionStateVersion != current.StateVersion ||
            job.AcceptedSelectionHash != selectionHash ||
            job.ExecutionFence != current.State.Fence ||
            job.ConfigurationRevision != selection.Selection.ProjectConfigurationRevision ||
            job.Result.Plan.TextOnlyGenerationJobId != jobId ||
            JsonSerializer.Serialize(plan, WorkPlanGenerationExecution.HashJsonOptions) !=
                JsonSerializer.Serialize(job.Result.Plan, WorkPlanGenerationExecution.HashJsonOptions))
            throw new CoordinationException(
                "work_plan_generation_result_mismatch", StatusCodes.Status409Conflict);
        var graph = await backlog.ReadGraphAsync(identity.ProjectId, cancellationToken)
            .ConfigureAwait(false);
        if (graph.Value is null || !IsExactPlanTaskCurrent(graph.Value, job.TaskId, job.TaskRevision))
            throw new CoordinationException(
                "work_plan_generation_task_stale", StatusCodes.Status409Conflict);
    }

    internal static bool IsExactPlanTaskCurrent(
        BacklogDependencyGraph graph, string taskId, long taskRevision)
    {
        var matches = graph.Tasks.Where(task => task.Reference.TaskId == taskId).ToArray();
        return matches.Length == 1 &&
            matches[0].Revision == taskRevision &&
            matches[0].State == BacklogTaskState.Backlog &&
            !matches[0].IsArchived &&
            matches[0].Lifecycle == BacklogTaskLifecycle.Open;
    }

    private static Task<IResult> SubmitWorkPlanGenerationAsync(
        string projectId,
        GenerateProjectWorkPlanRequest request,
        HttpContext context,
        OrchestratorOptions options,
        ProjectsRunSelectionClient projects,
        CoordinationOwnerStore sessions,
        CoordinatorDecisionOwnerStore decisions,
        RuntimeRegistrationOwner registrations,
        BacklogOwnerStore backlog,
        WorkflowGenerationJobStore jobs,
        WorkflowGenerationWorkQueue queue,
        TimeProvider timeProvider,
        CancellationToken cancellationToken) =>
        ExecuteAsync(async () =>
        {
            context.Response.Headers.CacheControl = "no-store";
            if (context.Request.Query.Count != 0)
                throw new CoordinationException(
                    "work_plan_generation_request_invalid", StatusCodes.Status400BadRequest);
            WorkPlanGenerationExecution.Validate(request);
            var idempotencyKey = ReadIdempotencyKey(context);
            var actor = RequireOwnerActor(context, options, projectId, request.RunId, options.Audience);
            RequireOrchestratorScope(context.User);
            if (!await jobs.IsPlanAvailableAsync(cancellationToken).ConfigureAwait(false))
                throw new CoordinationException("database_update_pending", StatusCodes.Status503ServiceUnavailable);

            var selection = await projects.ReadAcceptedSelectionWithAuthorityAsync(
                context, projectId, request.RunId, cancellationToken).ConfigureAwait(false);
            var projectWriterBearer = RequireWorkflowGenerationProjectWriterBearer(context);
            var projectWriterAuthority = await projects.ReadWorkflowGenerationProjectWriterAuthorityAsync(
                context, projectId, projectWriterBearer, cancellationToken).ConfigureAwait(false);
            RequireProjectWriteAndOrchestratorAuthority(
                selection, projectWriterAuthority, projectId, request.RunId, actor);
            var existing = await jobs.ReadPlanByIdempotencyKeyAsync(
                selection.Authorization.TenantId, projectId, actor.Issuer, actor.Subject,
                idempotencyKey, cancellationToken).ConfigureAwait(false);
            if (existing is not null)
            {
                await RequireWorkPlanGenerationCurrentAsync(
                    context, actor, selection, existing, request, sessions, decisions, registrations,
                    backlog, jobs, timeProvider, cancellationToken).ConfigureAwait(false);
                if (WorkflowGenerationExecution.CanEnqueue(existing.ToCommon()))
                    await QueueJobAsync(
                        context, existing.ToCommon(), actor, projectWriterBearer, queue, timeProvider)
                        .ConfigureAwait(false);
                var existingEnvelope = WorkPlanGenerationExecution.CreateEnvelope(existing);
                return Results.Accepted(existingEnvelope.StatusUrl, existingEnvelope);
            }

            var inputs = await ReadWorkPlanGenerationInputsAsync(
                context, actor, selection, request, sessions, decisions, registrations, backlog, jobs,
                timeProvider, cancellationToken).ConfigureAwait(false);
            var currentProjectWriterAuthority =
                await projects.ReadWorkflowGenerationProjectWriterAuthorityAsync(
                    context, projectId, projectWriterBearer, cancellationToken).ConfigureAwait(false);
            RequireProjectWriteAndOrchestratorAuthority(
                selection, currentProjectWriterAuthority, projectId, request.RunId, actor);
            var prompt = WorkPlanGenerationExecution.BuildPrompt(inputs.Outcome, inputs.Workflow, inputs.Task);
            if (prompt.Length > AddressedMessageValidation.MaximumTextLength)
                throw new CoordinationException(
                    "work_plan_generation_request_too_large", StatusCodes.Status422UnprocessableEntity);
            var promptHash = RuntimeContractValidation.Hash(Encoding.UTF8.GetBytes(prompt));
            var commonIdentity = new GenerateProjectWorkflowRequest(
                request.RunId, request.SessionId, request.ExpectedDecisionStateVersion, prompt);
            var fingerprint = WorkflowGenerationExecution.RequestFingerprint(
                commonIdentity, selection, actor, inputs.Registration, inputs.ExecutionFence);
            var common = new WorkflowGenerationJobCreate(
                Guid.NewGuid(), Guid.NewGuid(), projectId, request.RunId, request.SessionId,
                selection.Authorization.TenantId, actor.Issuer, actor.Subject, idempotencyKey,
                fingerprint, prompt, promptHash, request.ExpectedDecisionStateVersion,
                selection.Selection.ProjectConfigurationRevision, inputs.SelectionHash,
                inputs.ExecutionFence, inputs.Registration.RuntimeInstanceId,
                inputs.Registration.Revision,
                inputs.Registration.Binding.ModelSelectionReference!);
            var created = await jobs.CreatePlanOrGetAsync(
                new(common, request.WorkflowJobId, request.TaskId, request.TaskRevision),
                cancellationToken).ConfigureAwait(false);
            if (created.Disposition == WorkflowGenerationCreateDisposition.Conflict)
                throw new CoordinationException("idempotency_key_conflict", StatusCodes.Status409Conflict);
            if (created.Disposition == WorkflowGenerationCreateDisposition.BindingStale)
                throw new CoordinationException(
                    "work_plan_generation_binding_stale", StatusCodes.Status409Conflict);
            var job = await jobs.ReadPlanAsync(projectId, created.Job.JobId, cancellationToken)
                .ConfigureAwait(false) ?? throw new InvalidOperationException(
                    "The work-plan generation job is unavailable.");
            if (WorkflowGenerationExecution.CanEnqueue(job.ToCommon()))
                await QueueJobAsync(
                    context, job.ToCommon(), actor, projectWriterBearer, queue, timeProvider)
                    .ConfigureAwait(false);
            var envelope = WorkPlanGenerationExecution.CreateEnvelope(job);
            context.Response.Headers.Location = envelope.StatusUrl;
            return Results.Accepted(envelope.StatusUrl, envelope);
        }, cancellationToken);

    private static Task<IResult> ReadWorkPlanGenerationJobAsync(
        string projectId,
        Guid jobId,
        HttpContext context,
        OrchestratorOptions options,
        ProjectsRunSelectionClient projects,
        CoordinationOwnerStore sessions,
        CoordinatorDecisionOwnerStore decisions,
        RuntimeRegistrationOwner registrations,
        BacklogOwnerStore backlog,
        WorkflowGenerationJobStore jobs,
        TimeProvider timeProvider,
        CancellationToken cancellationToken) =>
        ExecuteAsync(async () =>
        {
            context.Response.Headers.CacheControl = "no-store";
            if (!await jobs.IsPlanAvailableAsync(cancellationToken).ConfigureAwait(false))
                throw new CoordinationException("database_update_pending", StatusCodes.Status503ServiceUnavailable);
            var job = await jobs.ReadPlanAsync(projectId, jobId, cancellationToken).ConfigureAwait(false)
                ?? throw WorkPlanGenerationExecution.NotFound();
            _ = await RequireJobReadAuthorityAsync(
                context, options, projects, job.ToCommon(), cancellationToken).ConfigureAwait(false);
            await RequireWorkPlanJobCurrentAsync(
                context, job, projects, sessions, decisions, registrations, backlog, jobs,
                timeProvider, cancellationToken).ConfigureAwait(false);
            if (job.Status == "completed" &&
                (!WorkflowGenerationJobStore.HasValidPlanResult(job, job.Result) ||
                 !await jobs.HasPersistedCompletionAsync(
                     job.ToCommon(), job.Result!.NativeCompletion, cancellationToken).ConfigureAwait(false)))
                throw new CoordinationException(
                    "work_plan_generation_result_unavailable", StatusCodes.Status503ServiceUnavailable);
            return Results.Ok(WorkPlanGenerationExecution.CreateEnvelope(job));
        }, cancellationToken);

    private static Task<IResult> ReadWorkPlanGenerationResultAsync(
        string projectId,
        Guid jobId,
        HttpContext context,
        OrchestratorOptions options,
        ProjectsRunSelectionClient projects,
        CoordinationOwnerStore sessions,
        CoordinatorDecisionOwnerStore decisions,
        RuntimeRegistrationOwner registrations,
        BacklogOwnerStore backlog,
        WorkflowGenerationJobStore jobs,
        TimeProvider timeProvider,
        CancellationToken cancellationToken) =>
        ExecuteAsync(async () =>
        {
            context.Response.Headers.CacheControl = "no-store";
            if (!await jobs.IsPlanAvailableAsync(cancellationToken).ConfigureAwait(false))
                throw new CoordinationException("database_update_pending", StatusCodes.Status503ServiceUnavailable);
            var job = await jobs.ReadPlanAsync(projectId, jobId, cancellationToken).ConfigureAwait(false)
                ?? throw WorkPlanGenerationExecution.NotFound();
            _ = await RequireJobReadAuthorityAsync(
                context, options, projects, job.ToCommon(), cancellationToken).ConfigureAwait(false);
            await RequireWorkPlanJobCurrentAsync(
                context, job, projects, sessions, decisions, registrations, backlog, jobs,
                timeProvider, cancellationToken).ConfigureAwait(false);
            if (job.Status != "completed")
                throw new CoordinationException(
                    "work_plan_generation_not_complete", StatusCodes.Status404NotFound);
            if (!WorkflowGenerationJobStore.HasValidPlanResult(job, job.Result) ||
                !await jobs.HasPersistedCompletionAsync(
                    job.ToCommon(), job.Result!.NativeCompletion, cancellationToken).ConfigureAwait(false))
                throw new CoordinationException(
                    "work_plan_generation_result_unavailable", StatusCodes.Status503ServiceUnavailable);
            return Results.Ok(job.Result);
        }, cancellationToken);

    private static async Task RequireWorkPlanJobCurrentAsync(
        HttpContext context,
        WorkPlanGenerationJob job,
        ProjectsRunSelectionClient projects,
        CoordinationOwnerStore sessions,
        CoordinatorDecisionOwnerStore decisions,
        RuntimeRegistrationOwner registrations,
        BacklogOwnerStore backlog,
        WorkflowGenerationJobStore jobs,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        var actor = RequireOwnerActor(
            context,
            context.RequestServices.GetRequiredService<OrchestratorOptions>(),
            job.ProjectId, job.RunId,
            context.RequestServices.GetRequiredService<OrchestratorOptions>().Audience);
        var selection = await projects.ReadAcceptedSelectionWithAuthorityAsync(
            context, job.ProjectId, job.RunId, cancellationToken).ConfigureAwait(false);
        var request = new GenerateProjectWorkPlanRequest(
            job.RunId, job.SessionId, job.ExpectedDecisionStateVersion,
            job.WorkflowJobId, job.TaskId, job.TaskRevision);
        var inputs = await ReadWorkPlanGenerationInputsAsync(
            context, actor, selection, request, sessions, decisions, registrations, backlog,
            jobs, timeProvider, cancellationToken, allowExistingPlan: true).ConfigureAwait(false);
        if (inputs.SelectionHash != job.AcceptedSelectionHash ||
            inputs.ExecutionFence != job.ExecutionFence ||
            inputs.Registration.RuntimeInstanceId != job.RuntimeInstanceId ||
            inputs.Registration.Revision != job.RegistrationRevision ||
            inputs.Registration.Binding.ModelSelectionReference != job.ModelSelectionReference)
            throw WorkPlanGenerationExecution.NotFound();
    }

    private static async Task RequireWorkPlanGenerationCurrentAsync(
        HttpContext context,
        CoordinationActor actor,
        AuthorizedRunSelection selection,
        WorkPlanGenerationJob job,
        GenerateProjectWorkPlanRequest request,
        CoordinationOwnerStore sessions,
        CoordinatorDecisionOwnerStore decisions,
        RuntimeRegistrationOwner registrations,
        BacklogOwnerStore backlog,
        WorkflowGenerationJobStore jobs,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        if (job.RunId != request.RunId || job.SessionId != request.SessionId ||
            job.WorkflowJobId != request.WorkflowJobId || job.TaskId != request.TaskId ||
            job.TaskRevision != request.TaskRevision ||
            job.ExpectedDecisionStateVersion != request.ExpectedDecisionStateVersion)
            throw new CoordinationException("idempotency_key_conflict", StatusCodes.Status409Conflict);
        var current = await ReadWorkPlanGenerationInputsAsync(
            context, actor, selection, request, sessions, decisions, registrations, backlog, jobs,
            timeProvider, cancellationToken, allowExistingPlan: true).ConfigureAwait(false);
        if (job.ConfigurationRevision != current.Selection.Selection.ProjectConfigurationRevision ||
            job.AcceptedSelectionHash != current.SelectionHash ||
            job.ExecutionFence != current.ExecutionFence ||
            job.RuntimeInstanceId != current.Registration.RuntimeInstanceId ||
            job.RegistrationRevision != current.Registration.Revision ||
            job.ModelSelectionReference != current.Registration.Binding.ModelSelectionReference)
            throw new CoordinationException(
                "work_plan_generation_binding_stale", StatusCodes.Status409Conflict);
    }

    internal static async Task<WorkPlanGenerationInputs> ReadWorkPlanGenerationInputsAsync(
        HttpContext context,
        CoordinationActor actor,
        AuthorizedRunSelection selection,
        GenerateProjectWorkPlanRequest request,
        CoordinationOwnerStore sessions,
        CoordinatorDecisionOwnerStore decisions,
        RuntimeRegistrationOwner registrations,
        BacklogOwnerStore backlog,
        WorkflowGenerationJobStore jobs,
        TimeProvider timeProvider,
        CancellationToken cancellationToken,
        bool allowExistingPlan = false,
        RuntimeActorAuthorization? runtimeActor = null)
    {
        var identity = new SessionIdentity(
            selection.Selection.ProjectId, request.RunId, request.SessionId);
        var tree = await sessions.ReadSessionTreeAsync(actor, identity, cancellationToken).ConfigureAwait(false);
        var status = await sessions.ReadSessionStatusAsync(actor, identity, cancellationToken).ConfigureAwait(false);
        CastingGenerationExecutionContract.RequireAcceptedRoot(
            identity.ProjectId, identity.RunId, identity.SessionId, tree, status);
        var decision = await decisions.ReadCurrentAsync(
            actor, identity, selection, cancellationToken).ConfigureAwait(false);
        if (decision.StateVersion != request.ExpectedDecisionStateVersion ||
            !decision.State.OutcomeConfirmed || decision.State.OutcomeSpec is null ||
            !decision.State.WorkflowConfirmed || decision.State.SelectedWorkflow is null ||
            decision.State.PendingGate is not null ||
            !allowExistingPlan && (decision.State.ConfirmedWorkPlan is not null ||
                                   decision.State.CandidateWorkPlan is not null))
            throw new CoordinationException(
                "work_plan_generation_decision_unavailable", StatusCodes.Status409Conflict);
        var workflowJob = await jobs.ReadAsync(
            identity.ProjectId, request.WorkflowJobId, cancellationToken).ConfigureAwait(false)
            ?? throw new CoordinationException(
                "work_plan_generation_workflow_unavailable", StatusCodes.Status409Conflict);
        if (workflowJob.Status != "completed" ||
            !WorkflowGenerationJobStore.HasValidResult(workflowJob, workflowJob.Result) ||
            workflowJob.ProjectId != identity.ProjectId ||
            workflowJob.RunId != identity.RunId ||
            workflowJob.SessionId != identity.SessionId ||
            workflowJob.ActorIssuer != actor.Issuer || workflowJob.ActorId != actor.Subject ||
            workflowJob.Result!.WorkflowDefinition.Id != decision.State.SelectedWorkflow.Definition.Id ||
            workflowJob.Result.WorkflowDefinition.Revision != decision.State.SelectedWorkflow.Definition.Revision ||
            workflowJob.Result.DefinitionSha256 != WorkflowGenerationJobStore.Hash(
                JsonSerializer.Serialize(
                    decision.State.SelectedWorkflow.Definition,
                    WorkPlanGenerationExecution.HashJsonOptions)))
            throw new CoordinationException(
                "work_plan_generation_workflow_unavailable", StatusCodes.Status409Conflict);
        var graphResult = await backlog.ReadGraphAsync(identity.ProjectId, cancellationToken).ConfigureAwait(false);
        var task = graphResult.Value?.Tasks.SingleOrDefault(task =>
            task.Reference.TaskId == request.TaskId);
        if (task is null || task.Revision != request.TaskRevision ||
            task.State != BacklogTaskState.Backlog || task.IsArchived ||
            task.Lifecycle != BacklogTaskLifecycle.Open)
            throw new CoordinationException(
                "work_plan_generation_task_unavailable", StatusCodes.Status409Conflict);
        var registration = runtimeActor is null
            ? await registrations.ReadCurrentForSessionAsync(
                context, identity.ProjectId, identity.RunId, identity.SessionId, cancellationToken)
                .ConfigureAwait(false)
            : await registrations.ReadCurrentForSessionAsync(
                context, runtimeActor, identity.ProjectId, identity.RunId, identity.SessionId, cancellationToken)
                .ConfigureAwait(false);
        var selectionHash = CoordinationOwnerStore.HashSelection(selection.Selection).ToLowerInvariant();
        RequireRegistrationBinding(
            registration, identity.ProjectId, identity.RunId, identity.SessionId,
            status.ExecutionFence, selectionHash,
            selection.Selection.ProjectConfigurationRevision, timeProvider);
        await RequireUnchangedAuthorizedSelectionAsync(
            context, identity.ProjectId, identity.RunId, selection, projects: context.RequestServices
                .GetRequiredService<ProjectsRunSelectionClient>(), cancellationToken).ConfigureAwait(false);
        return new(
            selection, decision, registration, selectionHash, status.ExecutionFence,
            decision.State.OutcomeSpec.Specification, workflowJob.Result.WorkflowDefinition, task);
    }
}

internal sealed record WorkPlanGenerationInputs(
    AuthorizedRunSelection Selection,
    CoordinatorDecisionCurrentState Decision,
    RuntimeRegistration Registration,
    string SelectionHash,
    long ExecutionFence,
    CoordinatorOutcomeSpecification Outcome,
    WorkflowDefinition Workflow,
    BacklogTaskSnapshot Task);

internal static class WorkPlanGenerationExecution
{
    internal static readonly JsonSerializerOptions HashJsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 32
    };
    private static readonly JsonSerializerOptions PromptJsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };

    internal static void Validate(GenerateProjectWorkPlanRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.RunId) || request.RunId.Length > 256 ||
            string.IsNullOrWhiteSpace(request.SessionId) || request.SessionId.Length > 256 ||
            request.ExpectedDecisionStateVersion < 1 || request.WorkflowJobId == Guid.Empty ||
            string.IsNullOrWhiteSpace(request.TaskId) || request.TaskId.Length > 256 ||
            request.TaskRevision < 1)
            throw new CoordinationException(
                "work_plan_generation_request_invalid", StatusCodes.Status400BadRequest);
    }

    internal static string BuildPrompt(
        CoordinatorOutcomeSpecification outcome, WorkflowDefinition workflow, BacklogTaskSnapshot task) =>
        "Create one Agentweaver WorkPlan for the exact saved records below. Return only one JSON object. " +
        "Use only model-only open workflow steps. Do not propose commands, tools, writes, or platform steps.\n" +
        $"outcome={JsonSerializer.Serialize(outcome, PromptJsonOptions)}\n" +
        $"workflow={JsonSerializer.Serialize(workflow, PromptJsonOptions)}\n" +
        $"task={JsonSerializer.Serialize(task, PromptJsonOptions)}";

    internal static WorkPlanGenerationJobEnvelope CreateEnvelope(WorkPlanGenerationJob job)
    {
        var statusUrl =
            $"/api/projects/{Uri.EscapeDataString(job.ProjectId)}/workflows/plans/generation-jobs/{job.JobId:D}";
        return new(
            job.JobId, job.Status, job.ProjectId, job.RunId, job.SessionId,
            job.CreatedAt, job.UpdatedAt, statusUrl, statusUrl + "/result",
            job.Result?.Plan.Id,
            job.FailureCode is null
                ? null
                : new(job.FailureCode, job.FailureMessage ?? "Work plan generation failed."));
    }

    internal static CoordinationException NotFound() =>
        new("work_plan_generation_job_not_found", StatusCodes.Status404NotFound);
}
