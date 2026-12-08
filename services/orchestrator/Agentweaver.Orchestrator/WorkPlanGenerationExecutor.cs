using System.Collections.Immutable;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Agentweaver.Abstractions;
using Agentweaver.Identity;
using Agentweaver.Orchestrator.Core;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Agentweaver.Orchestrator;

internal sealed partial class WorkflowGenerationExecutor
{
    private static readonly JsonSerializerOptions WorkPlanJsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 32
    };

    private async Task ExecutePlanOwnedAsync(
        WorkflowGenerationWork work,
        WorkPlanGenerationJob job,
        CancellationToken cancellationToken)
    {
        var completionVerified = false;
        var sendAdmitted = job.ExecutionPhase == "send-admitted";
        try
        {
            if (!work.Actor.Bearer.IsUsable() || !work.ProjectWriterBearer.IsUsable())
                throw new CoordinationException(
                    "work_plan_generation_actor_expired", StatusCodes.Status403Forbidden);
            var context = CreateContext(work, services);
            var request = new GenerateProjectWorkPlanRequest(
                job.RunId, job.SessionId, job.ExpectedDecisionStateVersion,
                job.WorkflowJobId, job.TaskId, job.TaskRevision);
            var selection = await projects.ReadAcceptedSelectionWithAuthorityAsync(
                context, job.ProjectId, job.RunId, cancellationToken).ConfigureAwait(false);
            await RequirePlanProjectAuthorityAsync(
                context, work, selection, job, cancellationToken).ConfigureAwait(false);
            var inputs = await CoordinationEndpoints.ReadWorkPlanGenerationInputsAsync(
                context, work.Caller, selection, request, sessions, decisions, registrations,
                services.GetRequiredService<BacklogOwnerStore>(), jobs, timeProvider,
                cancellationToken,
                allowExistingPlan: job.ExecutionPhase == "send-admitted",
                runtimeActor: work.Actor).ConfigureAwait(false);
            if (!RuntimeContractValidation.SameRegistration(inputs.Registration, await registrations
                    .ReadCurrentForSessionAsync(
                        context, work.Actor, job.ProjectId, job.RunId, job.SessionId, cancellationToken)
                    .ConfigureAwait(false)) ||
                inputs.Registration.RuntimeInstanceId != job.RuntimeInstanceId ||
                inputs.Registration.Revision != job.RegistrationRevision ||
                inputs.Registration.Binding.ModelSelectionReference != job.ModelSelectionReference ||
                inputs.SelectionHash != job.AcceptedSelectionHash ||
                inputs.ExecutionFence != job.ExecutionFence ||
                WorkPlanGenerationExecution.BuildPrompt(
                    inputs.Outcome, inputs.Workflow, inputs.Task) != job.Prompt)
                throw new CoordinationException(
                    "work_plan_generation_binding_stale", StatusCodes.Status409Conflict);

            var stored = await actionGrants.ReadRootTurnCompletionAsync(
                context, inputs.Registration, job.NativeRequestId, job.PromptSha256, cancellationToken)
                .ConfigureAwait(false);
            RuntimeRootTurnCompletionEvidence evidence;
            string output;
            if (stored is not null)
            {
                if (job.ExecutionPhase != "send-admitted" ||
                    stored.Completion.RequestId != job.NativeRequestId ||
                    !RuntimeContractValidation.SameRegistration(
                        stored.Completion.Registration, inputs.Registration) ||
                    stored.Completion.PromptHash != job.PromptSha256)
                    throw new CoordinationException(
                        "work_plan_generation_completion_receipt_invalid",
                        StatusCodes.Status503ServiceUnavailable);
                (evidence, output) = await ReadPlanCompletionMaterialsAsync(
                    context, work, job, inputs.Registration, stored, cancellationToken).ConfigureAwait(false);
                completionVerified = true;
            }
            else
            {
                if (job.ExecutionPhase == "send-admitted")
                    throw new CoordinationException(
                        "work_plan_generation_outcome_indeterminate",
                        StatusCodes.Status503ServiceUnavailable);
                if (!work.Actor.Bearer.IsUsable() || !work.ProjectWriterBearer.IsUsable())
                    throw new CoordinationException(
                        "work_plan_generation_actor_expired", StatusCodes.Status403Forbidden);
                var readinessRoute = await CoordinationEndpoints.ResolveRuntimeHostRouteAsync(
                    registrations.EnvironmentClient, inputs.Registration, work.Actor, timeProvider,
                    cancellationToken, unavailableCode: "work_plan_generation_host_not_ready")
                    .ConfigureAwait(false);
                var readiness = await CoordinationEndpoints.SendRuntimeHostAsync<RuntimeHostReadinessReceipt>(
                    CoordinationEndpoints.CreateRuntimeHostClient(clients, "casting-generation-host", readinessRoute),
                    CoordinationEndpoints.RuntimeHostEndpoint(
                        inputs.Registration.Binding.ConfigureEndpoint, "/runtime/v1/readiness"),
                    work.Actor, null, allowNotReady: true, cancellationToken, readinessRoute).ConfigureAwait(false)
                    ?? throw new CoordinationException(
                        "work_plan_generation_host_not_ready", StatusCodes.Status503ServiceUnavailable);
                CoordinationEndpoints.ValidateHostReadiness(
                    readiness, inputs.Registration, timeProvider);
                selection = await projects.ReadAcceptedSelectionWithAuthorityAsync(
                    context, job.ProjectId, job.RunId, cancellationToken).ConfigureAwait(false);
                inputs = await CoordinationEndpoints.ReadWorkPlanGenerationInputsAsync(
                    context, work.Caller, selection, request, sessions, decisions, registrations,
                    services.GetRequiredService<BacklogOwnerStore>(), jobs, timeProvider,
                    cancellationToken, allowExistingPlan: false, runtimeActor: work.Actor).ConfigureAwait(false);
                await RequirePlanProjectAuthorityAsync(
                    context, work, selection, job, cancellationToken).ConfigureAwait(false);
                if (inputs.ExecutionFence != job.ExecutionFence ||
                    inputs.SelectionHash != job.AcceptedSelectionHash ||
                    inputs.Registration.RuntimeInstanceId != job.RuntimeInstanceId ||
                    inputs.Registration.Revision != job.RegistrationRevision ||
                    inputs.Registration.Binding.ModelSelectionReference != job.ModelSelectionReference ||
                    RuntimeContractValidation.Hash(Encoding.UTF8.GetBytes(
                        WorkPlanGenerationExecution.BuildPrompt(
                            inputs.Outcome, inputs.Workflow, inputs.Task))) != job.PromptSha256)
                    throw new CoordinationException(
                        "work_plan_generation_binding_stale", StatusCodes.Status409Conflict);
                if (!work.Actor.Bearer.IsUsable() || !work.ProjectWriterBearer.IsUsable())
                    throw new CoordinationException(
                        "work_plan_generation_actor_expired", StatusCodes.Status403Forbidden);
                var preSendRoute = await CoordinationEndpoints.ResolveRuntimeHostRouteAsync(
                    registrations.EnvironmentClient, inputs.Registration, work.Actor, timeProvider,
                    cancellationToken, unavailableCode: "work_plan_generation_host_not_ready")
                    .ConfigureAwait(false);
                CoordinationEndpoints.RequireSameHostRoute(readinessRoute, preSendRoute, inputs.Registration);
                await actionGrants.AdmitCoordinatorRootModelTurnAsync(
                    context, inputs.Registration, job.NativeRequestId, job.PromptSha256,
                    job.ExpectedDecisionStateVersion, cancellationToken).ConfigureAwait(false);
                if (!await jobs.MarkSendAdmittedAsync(
                        job.ProjectId, job.JobId, cancellationToken).ConfigureAwait(false))
                    return;
                sendAdmitted = true;
                var response = await CoordinationEndpoints.SendRuntimeHostMessageAsync(
                    CoordinationEndpoints.CreateRuntimeHostClient(clients, "casting-generation-host", preSendRoute),
                    inputs.Registration, readiness, work.Actor,
                    CreatePlanHostRequest(job, inputs.Registration, readiness),
                    timeProvider, cancellationToken, preSendRoute).ConfigureAwait(false);
                output = CastingGenerationExecutionContract.ReadOutput(
                    response, RuntimeContractValidation.NativeSessionId(inputs.Registration.Binding));
                var completion = response.RootCompletion ?? throw new CoordinationException(
                    "work_plan_generation_completion_receipt_unavailable",
                    StatusCodes.Status503ServiceUnavailable);
                completion.Validate();
                if (response.RootReplay is not null ||
                    completion.RequestId != job.NativeRequestId ||
                    !RuntimeContractValidation.SameRegistration(
                        completion.Registration, inputs.Registration) ||
                    completion.PromptHash != job.PromptSha256 ||
                    completion.NativeTurn.OutputHash != RuntimeContractValidation.Hash(
                        Encoding.UTF8.GetBytes(output)))
                    throw new CoordinationException(
                        "work_plan_generation_completion_receipt_invalid",
                        StatusCodes.Status503ServiceUnavailable);
                await VerifyPlanMaterialsAsync(
                    context, work, job, inputs.Registration, readiness, completion, output,
                    cancellationToken).ConfigureAwait(false);
                var storedCompletion = await actionGrants.RecordRootTurnCompletionAsync(
                    context, inputs.Registration, completion, cancellationToken).ConfigureAwait(false);
                evidence = storedCompletion.Completion.ToEvidence();
                completionVerified = true;
            }

            var plan = ParseAndValidatePlan(
                output, inputs.Decision.State, inputs.Selection.Selection, job.ActorId, job.JobId);
            var result = new WorkPlanGenerationJobResult(
                job.JobId, job.WorkflowJobId, job.TaskId, job.TaskRevision, plan, evidence,
                job.ConfigurationRevision, job.AcceptedSelectionHash);
            if (!await jobs.CompletePlanAsync(
                    job.ProjectId, job.JobId, result, cancellationToken).ConfigureAwait(false))
                throw new CoordinationException(
                    "work_plan_generation_outcome_indeterminate",
                    StatusCodes.Status503ServiceUnavailable);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            var code = MapPlanFailure(exception, sendAdmitted, completionVerified);
            var quiesced = !sendAdmitted || completionVerified &&
                code == "work_plan_generation_artifact_invalid";
            await jobs.FailAsync(
                job.ProjectId, job.JobId, code, PlanFailureMessage(code, exception), quiesced,
                cancellationToken).ConfigureAwait(false);
            if (quiesced)
                await jobs.MarkQuiescedAsync(
                    job.ProjectId, job.JobId, cancellationToken).ConfigureAwait(false);
            logger.LogWarning(
                "Work-plan generation job {JobId} failed with {FailureCode}.", job.JobId, code);
        }
        finally
        {
            InvalidateWorkCredentials(work);
        }
    }

    private async Task<(RuntimeRootTurnCompletionEvidence Evidence, string Output)>
        ReadPlanCompletionMaterialsAsync(
            HttpContext context,
            WorkflowGenerationWork work,
            WorkPlanGenerationJob job,
            RuntimeRegistration registration,
            RuntimeRootTurnCompletionLedgerReceipt stored,
            CancellationToken cancellationToken)
    {
        var completion = stored.Completion.Validate();
        if (completion.RequestId != job.NativeRequestId ||
            !RuntimeContractValidation.SameRegistration(completion.Registration, registration) ||
            completion.PromptHash != job.PromptSha256)
            throw new CoordinationException(
                "work_plan_generation_completion_receipt_invalid",
                StatusCodes.Status503ServiceUnavailable);
        var identity = new SessionIdentity(job.ProjectId, job.RunId, job.SessionId);
        var user = await events.ReadSessionMaterialAsync(
            context, identity, completion.UserMaterial.EventId,
            SessionMaterialKind.TurnContent, work.Actor, cancellationToken).ConfigureAwait(false);
        var assistant = await events.ReadSessionMaterialAsync(
            context, identity, completion.AssistantMaterial.EventId,
            SessionMaterialKind.TurnContent, work.Actor, cancellationToken).ConfigureAwait(false);
        var cache = await events.ReadSessionMaterialAsync(
            context, identity, completion.CacheMaterial.EventId,
            SessionMaterialKind.SdkCache, work.Actor, cancellationToken).ConfigureAwait(false);
        if (user.Material != completion.UserMaterial ||
            assistant.Material != completion.AssistantMaterial ||
            cache.Material != completion.CacheMaterial ||
            !user.Bytes.AsSpan().SequenceEqual(Encoding.UTF8.GetBytes(job.Prompt)) ||
            RuntimeContractValidation.Hash(assistant.Bytes) != completion.NativeTurn.OutputHash)
            throw new CoordinationException(
                "work_plan_generation_material_receipt_invalid",
                StatusCodes.Status503ServiceUnavailable);
        return (completion.ToEvidence(), Encoding.UTF8.GetString(assistant.Bytes));
    }

    private async Task RequirePlanProjectAuthorityAsync(
        HttpContext context,
        WorkflowGenerationWork work,
        AuthorizedRunSelection selection,
        WorkPlanGenerationJob job,
        CancellationToken cancellationToken)
    {
        var projectWriterAuthority = await projects.ReadWorkflowGenerationProjectWriterAuthorityAsync(
            context,
            job.ProjectId,
            new System.Net.Http.Headers.AuthenticationHeaderValue(
                "Bearer", work.ProjectWriterBearer.GetValue()),
            cancellationToken).ConfigureAwait(false);
        CoordinationEndpoints.RequireProjectWriteAndOrchestratorAuthority(
            selection, projectWriterAuthority, job.ProjectId, job.RunId, work.Caller);
    }

    private async Task VerifyPlanMaterialsAsync(
        HttpContext context,
        WorkflowGenerationWork work,
        WorkPlanGenerationJob job,
        RuntimeRegistration registration,
        RuntimeHostReadinessReceipt readiness,
        RuntimeRootTurnCompletionReceipt completion,
        string output,
        CancellationToken cancellationToken)
    {
        var identity = new SessionIdentity(job.ProjectId, job.RunId, job.SessionId);
        var user = await events.ReadSessionMaterialAsync(
            context, identity, completion.UserMaterial.EventId,
            SessionMaterialKind.TurnContent, work.Actor, cancellationToken).ConfigureAwait(false);
        var assistant = await events.ReadSessionMaterialAsync(
            context, identity, completion.AssistantMaterial.EventId,
            SessionMaterialKind.TurnContent, work.Actor, cancellationToken).ConfigureAwait(false);
        var cache = await events.ReadSessionMaterialAsync(
            context, identity, completion.CacheMaterial.EventId,
            SessionMaterialKind.SdkCache, work.Actor, cancellationToken).ConfigureAwait(false);
        if (user.Material != completion.UserMaterial ||
            assistant.Material != completion.AssistantMaterial ||
            cache.Material != completion.CacheMaterial ||
            !user.Bytes.AsSpan().SequenceEqual(Encoding.UTF8.GetBytes(job.Prompt)) ||
            !assistant.Bytes.AsSpan().SequenceEqual(Encoding.UTF8.GetBytes(output)) ||
            completion.ObserveGrant != readiness.SourceGrant ||
            !RuntimeContractValidation.SameRegistration(completion.Registration, registration))
            throw new CoordinationException(
                "work_plan_generation_material_receipt_invalid",
                StatusCodes.Status503ServiceUnavailable);
    }

    private static RuntimeA2ASendRequest CreatePlanHostRequest(
        WorkPlanGenerationJob job,
        RuntimeRegistration registration,
        RuntimeHostReadinessReceipt readiness)
    {
        var proof = new RuntimeHostSessionProof(
            1, registration, readiness.SourceGrant.GrantId, readiness.SourceGrant.Revision,
            RuntimeCredentialPurpose.Observe);
        return new(new(
            "message", job.NativeRequestId,
            RuntimeContractValidation.NativeSessionId(registration.Binding), "user",
            [new("text", job.Prompt)],
            new(proof, AddressedMessageDeliveryMode.Immediate,
                ContinueAfterCallerDisconnect: true, ReadOnlyToolsOnly: true, DenyAllTools: true,
                RequireRootCompletionLedger: true)));
    }

    internal static WorkPlan ParseAndValidatePlan(
        string output, CoordinatorDecisionState decision, EffectiveRunSelection selection,
        string actorId, Guid jobId)
    {
        WorkPlan? parsed;
        try
        {
            parsed = JsonSerializer.Deserialize<WorkPlan>(output, WorkPlanJsonOptions);
        }
        catch (JsonException)
        {
            throw new CoordinationException(
                "work_plan_generation_artifact_invalid", StatusCodes.Status422UnprocessableEntity);
        }
        if (parsed is null || decision.SelectedWorkflow is null)
            throw new CoordinationException(
                "work_plan_generation_artifact_invalid", StatusCodes.Status422UnprocessableEntity);
        var plan = parsed with
        {
            DenyAllTools = true,
            TextOnlyGenerationJobId = jobId
        };
        var workflow = decision.SelectedWorkflow.Definition;
        ValidateTextOnlyPlan(plan, workflow);
        var context = CoordinatorWorkflowCatalog.CreateRunSelectionContext(selection.Snapshot);
        var transition = CoordinatorDecisionFlow.ProposeWorkPlan(
            decision, plan, context, $"plan-generation-{Guid.NewGuid():D}",
            actorId);
        if (!transition.IsSuccess || transition.Value is null)
            throw new CoordinationException(
                "work_plan_generation_artifact_invalid", StatusCodes.Status422UnprocessableEntity);
        return plan;
    }

    internal static void ValidateTextOnlyPlan(WorkPlan plan, WorkflowDefinition workflow)
    {
        var steps = workflow.Steps.ToDictionary(step => step.Id, StringComparer.Ordinal);
        if (steps.Count != workflow.Steps.Length ||
            workflow.Steps.Any(step =>
                step.Mode != WorkflowStepMode.Open ||
                step.FixedWork is not null ||
                step.PlatformGate is not null ||
                step.BuildTestCommand is not null) ||
            plan.WorkflowId != workflow.Id || plan.DefinitionRevision != workflow.Revision ||
            plan.CatalogVersion != workflow.CatalogVersion ||
            plan.Items.IsDefaultOrEmpty || plan.Items.Any(item =>
                !steps.TryGetValue(item.WorkflowStepId, out var step) ||
                step.Mode != WorkflowStepMode.Open ||
                step.FixedWork is not null || step.PlatformGate is not null ||
                step.BuildTestCommand is not null ||
                !step.AllowedRoles.Contains(item.RoleId, StringComparer.Ordinal) ||
                !step.AllowedPhases.Contains(item.Phase, StringComparer.Ordinal) ||
                JsonSerializer.Serialize(item, WorkPlanJsonOptions).Contains(
                    "command", StringComparison.OrdinalIgnoreCase) ||
                JsonSerializer.Serialize(item, WorkPlanJsonOptions).Contains(
                    "tool", StringComparison.OrdinalIgnoreCase) ||
                JsonSerializer.Serialize(item, WorkPlanJsonOptions).Contains(
                    "write", StringComparison.OrdinalIgnoreCase)))
            throw new CoordinationException(
                "work_plan_generation_artifact_invalid", StatusCodes.Status422UnprocessableEntity);
    }

    internal static string MapPlanFailure(
        Exception exception, bool sendAdmitted, bool completionVerified)
    {
        if (sendAdmitted &&
            !(completionVerified &&
              exception is CoordinationException artifact &&
              artifact.Code == "work_plan_generation_artifact_invalid"))
            return "work_plan_generation_outcome_indeterminate";
        if (exception is CoordinationException coordination &&
            coordination.Code.StartsWith("work_plan_generation_", StringComparison.Ordinal))
            return coordination.Code;
        return "work_plan_generation_failed";
    }

    private static string PlanFailureMessage(string code, Exception? exception = null)
    {
        if (code == "work_plan_generation_outcome_indeterminate" &&
            exception is CoordinationException coordination &&
            WorkflowGenerationExecution.HostPolicyDiagnosticCause(coordination.Code) is { } cause)
            return $"The native plan outcome is not known. Reconcile the original request. Reported policy check: {cause}";

        return code switch
        {
            "work_plan_generation_artifact_invalid" => "The model output is not an allowed text-only work plan.",
            "work_plan_generation_binding_stale" => "The run or task binding changed before plan generation.",
            "work_plan_generation_decision_unavailable" => "The saved outcome and workflow are not ready for planning.",
            "work_plan_generation_outcome_indeterminate" =>
                "The native plan outcome is not known. Reconcile the original request.",
            _ => "Work plan generation could not be completed."
        };
    }
}
