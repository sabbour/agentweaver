using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Serialization;
using Agentweaver.Abstractions;
using Agentweaver.Identity;
using Agentweaver.Orchestrator;
using Agentweaver.Orchestrator.Core;
using Microsoft.Agents.AI.Workflows;
using Microsoft.Agents.AI.Workflows.Checkpointing;
using Xunit;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;

namespace Agentweaver.Orchestrator.Core.Tests;

public sealed class MafExecutionDispatchTests
{
    [Fact]
    public void DispatchBindsOnlyRegisteredCatalogExecutors()
    {
        var supported = WorkPlanValidator.ValidateAndSnapshot(
            WorkflowTestData.Snapshot(WorkflowTestData.Definition(
                WorkflowDefinitionOrigin.BuiltIn, WorkflowTestData.Open("implement", 0, []))),
            WorkflowTestData.Plan(WorkflowTestData.Item("first")),
            WorkflowTestData.SelectionContext()).Value!;
        var bound = MafExecutionWorkflowBindings.RequireBound(supported, false);
        var openAction = new MafExecutionAction(bound.Steps[0].Definition, supported.Plan.Items[0]);
        MafExecutionWorkflowBindings.RequireBoundAction(bound, openAction);
        var root = new SessionIdentity("project-1", "run-1", "root");
        // The authorized item produces the stable grant identity and preserves the exact accepted plan object.
        var authorizationIntent = MafExecutionWorkflowBindings.CreateOpenChildSpawnIntent(
            supported, root, openAction, "context-1", 3, 4);
        Assert.Equal(openAction.WorkItem, authorizationIntent.WorkItem);
        Assert.Equal(root.SessionId, authorizationIntent.RootSessionId);
        Assert.Equal(3, authorizationIntent.PlanRevision);

        // An unimplemented platform gate cannot be claimed by an open child.
        var unsupported = WorkPlanValidator.ValidateAndSnapshot(
            WorkflowTestData.Snapshot(WorkflowTestData.Definition(
                WorkflowDefinitionOrigin.BuiltIn,
                WorkflowTestData.Open("implement", 0, []),
                WorkflowTestData.Platform("review", 1, ["implement"]))),
            WorkflowTestData.Plan(WorkflowTestData.Item("first")),
            WorkflowTestData.SelectionContext()).Value!;
        var failure = Assert.Throws<CoordinationException>(
            () => MafExecutionWorkflowBindings.RequireBound(unsupported, false));
        Assert.Equal("maf_execution_executor_unavailable", failure.Code);

        // Fixed work uses its own receipt intent, bound to the confirmed step and role selection.
        var fixedStep = new WorkflowStepDefinition(
            "setup",
            "Prescribed setup work",
            WorkflowStepMode.Fixed,
            0,
            new WorkflowCardinality(1, 1),
            [],
            ["engineer"],
            ["planning"],
            ["sandboxed"],
            [],
            new FixedWorkSpecification(
                "Prepare plan", "Create the prescribed plan.", "engineer", "planning",
                "sandboxed", ["docs/plan.md"]),
            null);
        var fixedSelection = WorkflowTestData.SelectionContext(
            modelTaskSelections:
            [
                new ModelTaskSelectionReference(
                    ModelTaskKind.Straightforward, "engineer", "agent-1", "model:provider/alpha")
            ]);
        var fixedPlan = WorkPlanValidator.ValidateAndSnapshot(
            WorkflowTestData.Snapshot(WorkflowTestData.Definition(
                WorkflowDefinitionOrigin.BuiltIn, fixedStep)),
            WorkflowTestData.Plan(),
            fixedSelection).Value!;
        var fixedBound = MafExecutionWorkflowBindings.RequireBound(fixedPlan, false);
        var fixedAction = new MafExecutionAction(fixedBound.Steps[0].Definition, null);
        const long activationRevision = 1;
        var associationId = MafExecutionPlanner.CreateFixedWorkAssociationId(
            root, fixedPlan.Plan.Id, fixedAction.Step.Id, activationRevision);
        var childSessionId = MafExecutionPlanner.CreateChildSessionId(
            root, fixedPlan.Plan.Id, associationId);
        var association = MafExecutionPlanner.CreateFixedWorkAssociation(
            fixedPlan,
            fixedSelection,
            root,
            fixedAction.Step,
            new string('A', 64),
            4,
            3,
            activationRevision,
            childSessionId);

        // The fixed intent names the confirmed specification and exactly re-derived role binding.
        var fixedIntent = MafExecutionWorkflowBindings.CreateFixedChildSpawnIntent(
            fixedPlan, fixedSelection, root, fixedAction, association,
            new string('A', 64), "context-1", 3, 4);
        Assert.Equal(fixedPlan.Workflow.Definition.Id, fixedIntent.WorkflowDefinitionId);
        Assert.Equal(fixedPlan.Workflow.Definition.Revision, fixedIntent.WorkflowDefinitionRevision);
        Assert.Equal(
            MafChildSpawnAuthorizationContract.ComputeFixedWorkSpecificationHash(fixedStep.FixedWork!),
            fixedIntent.FixedWorkSpecificationHash);
        Assert.Equal(
            new MafChildSpawnRoleBinding(
                "engineer", "agent-1", "model:provider/alpha", "sandbox.test", "sandboxed"),
            fixedIntent.RoleBinding);
        Assert.Equal(
            MafExecutionPlanner.CreateDispatchMessageId(root, fixedPlan.Plan.Id, associationId),
            fixedIntent.IntentId);

        var staleBinding = Assert.Throws<CoordinationException>(() =>
            MafExecutionWorkflowBindings.CreateFixedChildSpawnIntent(
                fixedPlan, fixedSelection, root, fixedAction,
                association with { AgentId = "agent-2" },
                new string('A', 64), "context-1", 3, 4));
        Assert.Equal("maf_child_spawn_plan_stale", staleBinding.Code);
    }

    [Fact]
    public void DispatchRegistersSourceControlGatesOnlyWhenTheirOwnerIsConfigured()
    {
        var mergeSupported = WorkPlanValidator.ValidateAndSnapshot(
            WorkflowTestData.Snapshot(WorkflowTestData.Definition(
                WorkflowDefinitionOrigin.BuiltIn,
                WorkflowTestData.Open("implement", 0, []),
                WorkflowTestData.Platform("merge", 1, ["implement"], WorkflowPlatformGate.Merge))),
            WorkflowTestData.Plan(WorkflowTestData.Item("first")),
            WorkflowTestData.SelectionContext()).Value!;
        var mergeBound = MafExecutionWorkflowBindings.RequireBound(mergeSupported, false, true, true);
        var mergeAction = new MafExecutionAction(mergeBound.Steps[1].Definition, null);
        MafExecutionWorkflowBindings.RequireBoundAction(mergeBound, mergeAction);
        Assert.Equal(WorkflowPlatformGate.Merge, Assert.IsType<BoundWorkflowStep.Platform>(
            mergeBound.Steps[1]).Gate);

        var supported = WorkPlanValidator.ValidateAndSnapshot(
            WorkflowTestData.Snapshot(WorkflowTestData.Definition(
                WorkflowDefinitionOrigin.BuiltIn,
                WorkflowTestData.Open("implement", 0, []),
                WorkflowTestData.Platform(
                    "publish", 1, ["implement"], WorkflowPlatformGate.OpenPullRequest))),
            WorkflowTestData.Plan(WorkflowTestData.Item("first")),
            WorkflowTestData.SelectionContext()).Value!;

        var bound = MafExecutionWorkflowBindings.RequireBound(supported, false, true);
        var action = new MafExecutionAction(bound.Steps[1].Definition, null);
        MafExecutionWorkflowBindings.RequireBoundAction(bound, action);
        Assert.Equal(WorkflowPlatformGate.OpenPullRequest, Assert.IsType<BoundWorkflowStep.Platform>(
            bound.Steps[1]).Gate);

        foreach (var gate in new[]
                 {
                     WorkflowPlatformGate.Merge,
                     WorkflowPlatformGate.Scribe,
                     WorkflowPlatformGate.Preview,
                     WorkflowPlatformGate.ResponsibleAi,
                     WorkflowPlatformGate.RubberDuck,
                     WorkflowPlatformGate.IndependentReview,
                     WorkflowPlatformGate.Publish
                 })
        {
            var unsupported = WorkPlanValidator.ValidateAndSnapshot(
                WorkflowTestData.Snapshot(WorkflowTestData.Definition(
                    WorkflowDefinitionOrigin.BuiltIn, WorkflowTestData.Platform("gate", 0, [], gate))),
                WorkflowTestData.Plan(),
                WorkflowTestData.SelectionContext()).Value!;

            var failure = Assert.Throws<CoordinationException>(
                () => MafExecutionWorkflowBindings.RequireBound(unsupported, false, true));
            Assert.Equal("maf_execution_executor_unavailable", failure.Code);
        }
    }

    [Fact]
    public void PendingDispatchCannotReplayUnderAnotherEnvironmentOrPolicyGeneration()
    {
        var fence = new EnvironmentGenerationFence(
            new EnvironmentOwnerIdentity("tenant-1", "project-1", "run-1", "environment-1"), 3);
        var pinned = new RuntimeEgressVerificationReceipt(1, fence, 7, "context-v1", new string('a', 64));
        MafExecutionEgressGuard.RequireSameReceipt(pinned, pinned);

        foreach (var changed in new[]
                 {
                     pinned with { Fence = new EnvironmentGenerationFence(fence.Owner, 4) },
                     pinned with { PolicyGeneration = 8 },
                     pinned with { ContextRevision = "context-v2" },
                     pinned with { IntentHash = new string('b', 64) }
                 })
        {
            var failure = Assert.Throws<CoordinationException>(
                () => MafExecutionEgressGuard.RequireSameReceipt(pinned, changed));
            Assert.Equal("maf_execution_egress_stale", failure.Code);
        }
        Assert.Throws<CoordinationException>(() => MafExecutionEgressGuard.RequireSameReceipt(null, pinned));
    }

    [Fact]
    public void CheckpointIdentityComparisonUsesPersistedIdsInsteadOfObjectIdentity()
    {
        var firstRead = new CheckpointInfo("session-1", "checkpoint-1");
        var secondRead = new CheckpointInfo("session-1", "checkpoint-1");
        var changedRead = new CheckpointInfo("session-1", "checkpoint-2");

        // PostgreSQL reads create distinct instances for one row; changed identifiers must still be rejected.
        Assert.NotSame(firstRead, secondRead);
        Assert.True(CoordinationEndpoints.SameCheckpointInfo(firstRead, secondRead));
        Assert.False(CoordinationEndpoints.SameCheckpointInfo(firstRead, changedRead));
        Assert.True(CoordinationEndpoints.SameCheckpointInfo(null, null));
        Assert.False(CoordinationEndpoints.SameCheckpointInfo(firstRead, null));
    }

    [Theory]
    [InlineData(RuntimeEgressVerificationFailureCodes.AuthorizationChanged, 403)]
    [InlineData(RuntimeEgressVerificationFailureCodes.StaleFence, 409)]
    [InlineData(RuntimeEgressVerificationFailureCodes.GenerationUnverified, 409)]
    [InlineData(RuntimeEgressVerificationFailureCodes.SelectionChanged, 409)]
    [InlineData(RuntimeEgressVerificationFailureCodes.Unavailable, 503)]
    [InlineData("runtime_actor_expired", 401)]
    [InlineData("unexpected_environment_error", 503)]
    public void EgressVerificationFailuresRetainTheirCodeAndControlledStatus(
        string code, int expectedStatusCode)
    {
        var failure = new RuntimeAuthorizationException(code);

        var mapped = MafExecutionEgressGuard.MapVerificationFailure(failure);

        Assert.Equal(code, mapped.Code);
        Assert.Equal(expectedStatusCode, mapped.StatusCode);
    }

    [Fact]
    public void LegacyCreditGuardIdentityKeepsItsOriginalRateCardProjection()
    {
        var multipliers = ImmutableDictionary<string, decimal>.Empty
            .WithComparers(StringComparer.Ordinal)
            .Add("gpt-6.1-sol", 1m);
        var card = new CostRateCard(
            "legacy-copilot-card", "v1", SdkMeterSources.CopilotNanoAiu, "AIC", 1_000_000_000m, multipliers);
        var binding = new CostBinding(
            SdkMeterSources.CopilotNanoAiu, "copilot.usage-cost", "1.0.0", 1,
            "cost-options", "cost", 1, ImmutableHashSet<string>.Empty, card);
        var snapshot = new RuntimeUsageCostSnapshotReceipt(
            1, new string('a', 64), binding,
            new(0, "AIC", CostDisposition.Estimate, card, null),
            new("tenant", "project", "run", 0, true, [], []));
        var expected = RuntimeContractValidation.Hash(JsonSerializer.SerializeToUtf8Bytes(new
        {
            binding.MeterSource,
            binding.ProviderId,
            binding.AdapterVersion,
            binding.OptionsSchemaVersion,
            binding.OptionsRevision,
            binding.ResourceId,
            binding.ResourceGeneration,
            capabilities = binding.NegotiatedCapabilities.Order(StringComparer.Ordinal),
            rateCard = new
            {
                card.Id,
                card.Version,
                card.MeterSource,
                card.Unit,
                card.NanoUnitsPerUnit,
                models = card.ModelMultipliers.OrderBy(model => model.Key, StringComparer.Ordinal)
            }
        }));

        Assert.Equal(expected, RuntimeUsageSourceStore.CostRateScopeIdentity(snapshot));
    }

    [Fact]
    public void CastingGenerationHostRequestUsesTheRequestIdAsItsReplayKey()
    {
        var now = DateTimeOffset.UtcNow;
        var registration = CreateRuntimeRegistration(now);
        var readiness = CreateReadiness(registration, now);
        var request = new ExecuteCastingGenerationRequest(Guid.NewGuid(), "Generate a team proposal.");

        var hostRequest = CastingGenerationExecutionContract.CreateHostRequest(
            request, registration, readiness, new ManualTimeProvider(now));

        Assert.Equal(request.RequestId, hostRequest.Message.MessageId);
        Assert.Equal(RuntimeContractValidation.NativeSessionId(registration.Binding), hostRequest.Message.ContextId);
        Assert.Equal(AddressedMessageDeliveryMode.Immediate, hostRequest.Message.Metadata.DeliveryMode);
        Assert.True(hostRequest.Message.Metadata.ContinueAfterCallerDisconnect);
        Assert.True(hostRequest.Message.Metadata.ReadOnlyToolsOnly);
        Assert.Equal("user", hostRequest.Message.Role);
        Assert.Equal(request.Prompt, hostRequest.Message.Parts.Single().Text);
    }

    [Fact]
    public void TextOnlyWorkPlanBindsDenyAllToTheChildHostTurn()
    {
        var now = DateTimeOffset.UtcNow;
        var registration = CreateRuntimeRegistration(now);
        var readiness = CreateReadiness(registration, now);
        var request = MafExecutionDispatchRequestBuilder.Build(
            registration, readiness, Guid.NewGuid(), "Describe the task.", "plan-1",
            "association-1", new string('a', 64), denyAllTools: true);

        Assert.True(request.Message.Metadata.DenyAllTools);
        Assert.Equal("plan-1", request.Message.Metadata.ChildDispatch!.WorkPlanId);
        Assert.Equal("association-1", request.Message.Metadata.ChildDispatch.AssociationId);
    }

    [Fact]
    public void CastingGenerationStartsOnlyTheRunThatOwnsItsSavedPrompt()
    {
        var runRequest = new CoordinationOwnerStore.ProjectRunRequestRow(
            "run-1", "session-1", "Generate a team proposal.", null, 7, "awaiting_binding");

        CastingGenerationExecutionContract.RequireProjectRunStart(
            runRequest, "run-1", "session-1", "Generate a team proposal.");
        var failure = Assert.Throws<CoordinationException>(() =>
            CastingGenerationExecutionContract.RequireProjectRunStart(
                runRequest, "run-1", "session-1", "Generate a different proposal."));

        Assert.Equal("casting_generation_run_conflict", failure.Code);
    }

    [Fact]
    public void CastingGenerationRejectsWorkflowChildRegistrations()
    {
        var now = DateTimeOffset.UtcNow;
        var registration = CreateRuntimeRegistration(now);
        registration = registration with
        {
            Binding = registration.Binding with { WorkflowStepId = "child-step" }
        };
        var readiness = CreateReadiness(registration, now);
        var failure = Assert.Throws<CoordinationException>(() =>
            CastingGenerationExecutionContract.CreateHostRequest(
                new(Guid.NewGuid(), "Generate a team proposal."),
                registration,
                readiness,
                new ManualTimeProvider(now)));

        Assert.Equal("casting_generation_root_registration_invalid", failure.Code);
    }

    [Fact]
    public void CastingGenerationOutputRequiresTheAcceptedNativeSession()
    {
        var valid = new RuntimeA2AResponse(
            "message", Guid.NewGuid(), "native-session", "agent", [new("text", "Generated proposal.")]);
        Assert.Equal("Generated proposal.",
            CastingGenerationExecutionContract.ReadOutput(valid, "native-session"));

        var failure = Assert.Throws<CoordinationException>(() =>
            CastingGenerationExecutionContract.ReadOutput(
                valid with { ContextId = "foreign-session" }, "native-session"));
        Assert.Equal("casting_generation_host_response_invalid", failure.Code);
    }

    [Fact]
    public void CastingGenerationRequiresTheActiveAcceptedRootAndCurrentRegistration()
    {
        var now = DateTimeOffset.UtcNow;
        var registration = CreateRuntimeRegistration(now);
        registration = registration with
        {
            Binding = registration.Binding with
            {
                EnvironmentCurrentFencingGeneration = 1,
                EnvironmentProviderFencingGeneration = 1,
                ModelSelectionReference = "model:selected",
                ModelSourceMode = ModelSourceMode.HostedCopilot
            }
        };
        var identity = new SessionIdentity(
            registration.Binding.ProjectId, registration.Binding.RunId, registration.Binding.SessionId);
        var root = new SessionTreeNode(
            identity, null, identity.SessionId, CoordinationSessionKind.Coordinator, false,
            CoordinationLifecycleState.Active, registration.Binding.ExecutionFence, 0, 1, now, null);
        var tree = new SessionTreeSnapshot(identity.SessionId, [root]);
        var status = new SessionStatusSnapshot(
            identity, null, identity.SessionId, CoordinationSessionKind.Coordinator, false,
            CoordinationActivityState.Busy, null, CoordinationLifecycleState.Active,
            registration.Binding.ExecutionFence, 1, [],
            "available", "", new(CoordinationInterruptionIntentState.None, null, null),
            new("running", 1, null, null));
        var timeProvider = new ManualTimeProvider(now);

        CastingGenerationExecutionContract.RequireAcceptedRoot(
            identity.ProjectId, identity.RunId, identity.SessionId, tree, status);
        CastingGenerationExecutionContract.RequireCurrentRegistration(
            registration, identity.ProjectId, identity.RunId, identity.SessionId,
            registration.Binding.ExecutionFence, registration.Binding.AcceptedSelectionHash.ToUpperInvariant(),
            timeProvider);

        var invalidRoot = Assert.Throws<CoordinationException>(() =>
            CastingGenerationExecutionContract.RequireAcceptedRoot(
                identity.ProjectId, identity.RunId, identity.SessionId, tree,
                status with { RunExecution = new("completed", 2, null, null) }));
        Assert.Equal("casting_generation_run_unavailable", invalidRoot.Code);

        var staleRegistration = Assert.Throws<CoordinationException>(() =>
            CastingGenerationExecutionContract.RequireCurrentRegistration(
                registration, identity.ProjectId, identity.RunId, identity.SessionId,
                registration.Binding.ExecutionFence, new string('b', 64), timeProvider));
        Assert.Equal("casting_generation_registration_stale", staleRegistration.Code);
    }

    [Fact]
    public void NativePreparationBindsTheCurrentPlatformIntentWithoutPredictingNativeIds()
    {
        var (root, checkpoint, intent, registration, source, message) = CreateNativePreparation();
        RuntimeUsageSourceStore.ValidateNativePreparation(root, checkpoint, intent, registration, source, message);
        Assert.Equal(intent.MessageId, message.Message.MessageId);
        Assert.Equal(intent.PromptHash, RuntimeContractValidation.Hash(
            System.Text.Encoding.UTF8.GetBytes(message.Message.Parts[0].Text)));
    }

    [Theory]
    [InlineData("project")]
    [InlineData("root")]
    [InlineData("checkpoint")]
    [InlineData("missing")]
    [InlineData("result")]
    [InlineData("pending")]
    [InlineData("child")]
    [InlineData("not-running")]
    [InlineData("failed")]
    public void NativePreparationRejectsForeignMissingOrCompletedCheckpointIntent(string fault)
    {
        var (root, checkpoint, intent, registration, source, message) = CreateNativePreparation();
        switch (fault)
        {
            case "project":
                root = new("another-project", root.RunId, root.SessionId);
                break;
            case "root":
                root = new(root.ProjectId, root.RunId, registration.Binding.SessionId);
                break;
            case "checkpoint":
                checkpoint = checkpoint with { Info = new("another-root", checkpoint.Info.CheckpointId) };
                break;
            case "missing":
                checkpoint = checkpoint with
                {
                    State = checkpoint.State with { PendingDispatches = checkpoint.State.PendingDispatches.Clear() }
                };
                break;
            case "result":
                checkpoint = checkpoint with
                {
                    State = checkpoint.State with { Results = checkpoint.State.Results.Add(intent.AssociationId, "answer") }
                };
                break;
            case "pending":
                checkpoint = checkpoint with
                {
                    State = checkpoint.State with
                    {
                        PendingDispatches = checkpoint.State.PendingDispatches.SetItem(
                            intent.AssociationId, intent with { MessageId = Guid.NewGuid() })
                    }
                };
                break;
            case "child":
                intent = intent with { ChildSessionId = "another-child" };
                break;
            case "not-running":
            case "failed":
                checkpoint = checkpoint with
                {
                    State = checkpoint.State with
                    {
                        Progress = checkpoint.State.Progress with
                        {
                            WorkItems = checkpoint.State.Progress.WorkItems.SetItem(intent.AssociationId,
                                fault == "failed" ? MafExecutionTaskStatus.Failed : MafExecutionTaskStatus.Pending)
                        }
                    }
                };
                break;
        }
        if (fault is "not-running" or "failed")
        {
            Assert.Throws<ArgumentException>(() =>
                RuntimeUsageSourceStore.ValidateNativePreparation(
                    root, checkpoint, intent, registration, source, message));
            return;
        }
        Assert.Equal("runtime_native_turn_preparation_invalid",
            Assert.Throws<RuntimeAuthorizationException>(() =>
                RuntimeUsageSourceStore.ValidateNativePreparation(
                    root, checkpoint, intent, registration, source, message)).Code);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(5)]
    public void NativePreparationRetainsHardLimitForObservedFinancialAdmissionAtBegin(int hardLimit)
    {
        var (root, checkpoint, intent, registration, source, message) = CreateNativePreparation(hardLimit);
        RuntimeUsageSourceStore.ValidateNativePreparation(root, checkpoint, intent, registration, source, message);
        Assert.Equal(hardLimit, registration.Binding.CopilotHardCreditLimit);
    }

    [Theory]
    [InlineData(null, null, 100000, false, false)]
    [InlineData(null, 0, 0, false, true)]
    [InlineData(3, 5, 2999, false, false)]
    [InlineData(3, 5, 3000, true, false)]
    [InlineData(3, 5, 4999, true, false)]
    [InlineData(3, 5, 5000, true, true)]
    [InlineData(3, 5, 5001, true, true)]
    public void ObservedCreditLimitsNotifyAtSoftAndDenyNewWorkAtHard(
        int? soft, int? hard, int milliCredits, bool softReached, bool hardReached)
    {
        var (_, _, _, registration, _, _) = CreateNativePreparation();
        var binding = registration.Binding with { CopilotSoftCreditLimit = soft, CopilotHardCreditLimit = hard };
        Assert.Equal((softReached, hardReached),
            RuntimeUsageSourceStore.EvaluateObservedCreditLimits(binding, milliCredits / 1000m));
    }

    /// <summary>Ensures an unpriced Copilot snapshot has no priced subtotal.</summary>
    [Fact]
    public void UnpricedCopilotSnapshotHasNoPricedSubtotal()
    {
        var (_, _, _, registration, _, _) = CreateNativePreparation();
        var scope = registration.Binding;
        var card = new CostRateCard(
            "github-copilot-published", "2026-10-17", SdkMeterSources.CopilotNanoAiu, "AIC",
            1_000_000_000m, ImmutableDictionary<string, decimal>.Empty)
        {
            ProviderSourceUrl = "https://docs.github.com/en/copilot/reference/copilot-billing/models-and-pricing",
            SnapshotVersion = "2026-10-17",
            RetrievedOn = new DateOnly(2026, 10, 17),
            TokenRateCurrency = "USD",
            TokensPerRateUnit = 1_000_000m,
            CreditsPerCurrencyUnit = 100m,
            LongContextThresholdTokens = 272_000,
            ContentHash = new string('a', 64),
            ModelTokenRates = ImmutableDictionary<string, CostModelTokenRates>.Empty
                .WithComparers(StringComparer.Ordinal)
                .Add("gpt-6.1-sol", new(
                    new(2m, 0.1m, 2.5m, 10m),
                    new(4m, 0.2m, 5m, 15m)))
        };
        var costBinding = new CostBinding(
            SdkMeterSources.CopilotNanoAiu, "copilot.usage-cost", "1.0.0", 1,
            "cost-options", "cost", 1, ImmutableHashSet<string>.Empty, card);
        var amount = new UsageAmountTotal(SdkMeterSources.CopilotNanoAiu, "AIC", 0m, 0, 1);
        var agent = new UsageAgentTotals(
            scope.AgentId, 1, null, null, null, null, null, null, false, [amount]);
        var totals = new UsageRunTotals(
            scope.TenantId, scope.ProjectId, scope.RunId, 1, false, [agent], [amount]);
        var quote = new CostPrice(
            null, "AIC", CostDisposition.Unpriced, card, "model-rate-unavailable");
        var observed = RuntimeUsageCostSnapshotContract.ValidatePricedCopilotSnapshot(
            costBinding, quote, totals, "unknown-model",
            scope.TenantId, scope.ProjectId, scope.RunId);
        // The unpriced quote returns no known subtotal, so observed-credit limits do not trigger here.
        var limitedBinding = scope with
        {
            CopilotSoftCreditLimit = 1m,
            CopilotHardCreditLimit = 1m
        };

        Assert.Equal(0m, observed);
        Assert.Equal((false, false),
            RuntimeUsageSourceStore.EvaluateObservedCreditLimits(limitedBinding, observed));
    }

    [Theory]
    [InlineData(-1, null, 0)]
    [InlineData(null, -1, 0)]
    [InlineData(5, 3, 0)]
    [InlineData(null, null, -1)]
    public void InvalidCreditLimitsOrNegativeObservedUsageCannotAuthorizeWork(int? soft, int? hard, int observed)
    {
        var (_, _, _, registration, _, _) = CreateNativePreparation();
        var binding = registration.Binding with { CopilotSoftCreditLimit = soft, CopilotHardCreditLimit = hard };
        Assert.Throws<RuntimeAuthorizationException>(() =>
            RuntimeUsageSourceStore.EvaluateObservedCreditLimits(binding, observed));
    }

    [Fact]
    public void NativePreparationRejectsMissingPromptPartsBeforeIndexingThem()
    {
        var (root, checkpoint, intent, registration, source, message) = CreateNativePreparation();
        message = message with { Message = message.Message with { Parts = [] } };
        Assert.Equal("runtime_native_turn_admission_invalid",
            Assert.Throws<RuntimeAuthorizationException>(() =>
                RuntimeUsageSourceStore.ValidateNativePreparation(
                    root, checkpoint, intent, registration, source, message)).Code);
    }

    [Fact]
    public void OpenWorkCheckpointBecomesRunningOnce()
    {
        var started = CoordinationEndpoints.PrepareRunningCheckpoint(
            null, "plan-1", 2, "work-item-1", fixedAssociation: null);

        Assert.NotNull(started);
        Assert.Equal(1, started.Revision);
        Assert.Equal(
            MafExecutionTaskStatus.Running,
            started.Progress.WorkItems["work-item-1"]);

        var snapshot = new MafExecutionCheckpointSnapshot(
            new CheckpointInfo("root", "checkpoint-1"), started);
        Assert.Null(CoordinationEndpoints.PrepareRunningCheckpoint(
            snapshot, "plan-1", 2, "work-item-1", fixedAssociation: null));
    }

    [Fact]
    public void FixedWorkCheckpointStoresAssociationAndRejectsChangedReplay()
    {
        var association = CreateFixedAssociation();
        var started = CoordinationEndpoints.PrepareRunningCheckpoint(
            null, "plan-1", 3, association.AssociationId, association);

        Assert.NotNull(started);
        Assert.Equal(association, started.FixedWorkAssociations[association.AssociationId]);
        Assert.Equal(
            MafExecutionTaskStatus.Running,
            started.Progress.FixedWorkItems[association.AssociationId]);

        var snapshot = new MafExecutionCheckpointSnapshot(
            new CheckpointInfo("root", "checkpoint-1"), started);
        Assert.Null(CoordinationEndpoints.PrepareRunningCheckpoint(
            snapshot, "plan-1", 3, association.AssociationId, association));

        var changed = association with
        {
            Specification = association.Specification with { Task = "changed task" }
        };
        var conflict = Assert.Throws<CoordinationException>(() =>
            CoordinationEndpoints.PrepareRunningCheckpoint(
                snapshot, "plan-1", 3, association.AssociationId, changed));
        Assert.Equal("maf_execution_fixed_association_conflict", conflict.Code);
    }

    [Fact]
    public void CompletedDispatchReplayRequiresExactIntentAndResult()
    {
        var intent = new MafExecutionDispatchIntent(
            "work-item-1", "child-1", Guid.NewGuid(), new string('a', 64));
        var pending = new MafExecutionCheckpoint(
            1,
            "plan-1",
            1,
            MafExecutionProgress.Empty with
            {
                WorkItems = MafExecutionProgress.Empty.WorkItems.Add(
                    intent.AssociationId, MafExecutionTaskStatus.Running)
            })
        {
            PendingDispatches = ImmutableDictionary<string, MafExecutionDispatchIntent>.Empty
                .WithComparers(StringComparer.Ordinal)
                .Add(intent.AssociationId, intent)
        };

        Assert.False(CoordinationEndpoints.IsCompletedDispatchReplay(pending, intent, intent, "answer"));

        var completed = pending with
        {
            Revision = 2,
            PendingDispatches = pending.PendingDispatches.Remove(intent.AssociationId),
            Results = pending.Results.Add(intent.AssociationId, "answer")
        };
        Assert.True(CoordinationEndpoints.IsCompletedDispatchReplay(completed, intent, intent, "answer"));

        var changedAnswer = Assert.Throws<CoordinationException>(() =>
            CoordinationEndpoints.IsCompletedDispatchReplay(completed, intent, intent, "changed"));
        Assert.Equal("maf_execution_dispatch_intent_conflict", changedAnswer.Code);

        var changedIntent = Assert.Throws<CoordinationException>(() =>
            CoordinationEndpoints.IsCompletedDispatchReplay(
                pending, intent with { PromptHash = new string('b', 64) }, intent, "answer"));
        Assert.Equal("maf_execution_dispatch_intent_conflict", changedIntent.Code);

        var changedCompletedIntent = Assert.Throws<CoordinationException>(() =>
            CoordinationEndpoints.IsCompletedDispatchReplay(
                completed, intent with { MessageId = Guid.NewGuid() }, intent, "answer"));
        Assert.Equal("maf_execution_dispatch_intent_conflict", changedCompletedIntent.Code);
    }

    [Fact]
    public void DispatchSendRequiresCurrentPendingIntentAndSkipsCompletedReplay()
    {
        var intent = new MafExecutionDispatchIntent(
            "work-item-1", "child-1", Guid.NewGuid(), new string('a', 64));
        var running = new MafExecutionCheckpoint(
            1,
            "plan-1",
            1,
            MafExecutionProgress.Empty with
            {
                WorkItems = MafExecutionProgress.Empty.WorkItems.Add(
                    intent.AssociationId, MafExecutionTaskStatus.Running)
            })
        {
            PendingDispatches = ImmutableDictionary<string, MafExecutionDispatchIntent>.Empty
                .WithComparers(StringComparer.Ordinal)
                .Add(intent.AssociationId, intent)
        };

        Assert.True(CoordinationEndpoints.ShouldSendDispatchIntent(running, intent, intent));

        var completed = running with
        {
            Revision = 2,
            Progress = running.Progress with
            {
                WorkItems = running.Progress.WorkItems.SetItem(
                    intent.AssociationId, MafExecutionTaskStatus.Succeeded)
            },
            PendingDispatches = running.PendingDispatches.Remove(intent.AssociationId),
            Results = running.Results.Add(intent.AssociationId, "answer")
        };
        Assert.False(CoordinationEndpoints.ShouldSendDispatchIntent(completed, intent, intent));

        var missing = Assert.Throws<CoordinationException>(() =>
            CoordinationEndpoints.ShouldSendDispatchIntent(
                running with { PendingDispatches = running.PendingDispatches.Clear() },
                intent,
                intent));
        Assert.Equal("maf_execution_dispatch_intent_conflict", missing.Code);

        var changedIntent = Assert.Throws<CoordinationException>(() =>
            CoordinationEndpoints.ShouldSendDispatchIntent(
                running, intent, intent with { PromptHash = new string('b', 64) }));
        Assert.Equal("maf_execution_dispatch_intent_conflict", changedIntent.Code);

        var conflicting = Assert.Throws<CoordinationException>(() =>
            CoordinationEndpoints.ShouldSendDispatchIntent(
                running with { Results = running.Results.Add(intent.AssociationId, "answer") },
                intent,
                intent));
        Assert.Equal("maf_execution_dispatch_intent_conflict", conflicting.Code);
    }

    [Fact]
    public async Task ResolveAndCompareHostRouteRejectsMissingRouteAndPreSendDrift()
    {
        var now = DateTimeOffset.UtcNow;
        var baseRegistration = CreateRuntimeRegistration(now);
        var configureUrl = new Uri("https://agenthost-runtime.agentweaver.svc.cluster.local:8443/runtime/v1/configure");
        var registration = baseRegistration with
        {
            Binding = baseRegistration.Binding with { ConfigureEndpoint = configureUrl }
        };
        var endpointA = new SandboxRuntimeHttpsEndpoint(
            new Uri("https://sandbox-a.agentweaver.svc.cluster.local:8443/"),
            "10.2.3.4", "pod-uid-a", "svc-uid-a")
        {
            ReceiverConfigureEndpoint = configureUrl
        };
        var endpointB = new SandboxRuntimeHttpsEndpoint(
            new Uri("https://sandbox-b.agentweaver.svc.cluster.local:8443/"),
            "10.2.3.5", "pod-uid-b", "svc-uid-b")
        {
            ReceiverConfigureEndpoint = configureUrl
        };
        var binding = registration.Binding;
        var placement = new EnvironmentRuntimeBootstrapContext(
            1, binding.TenantId, binding.ProjectId, binding.RunId, binding.EnvironmentId,
            binding.EnvironmentLifecycleGeneration, binding.EnvironmentCurrentFencingGeneration,
            binding.EnvironmentProviderFencingGeneration, binding.EnvironmentLeaseRevision,
            registration.ExpiresAt,
            new(ProviderSeam.Sandbox, binding.PlacementProviderId ?? "agent-sandbox",
                binding.PlacementUid, binding.PlacementGeneration),
            new(Guid.NewGuid()), new(binding.PlacementUid), binding.ProfileId,
            binding.ConfigureEndpoint, binding.ObservationEndpoint)
        {
            Image = binding.Image,
            RuntimeOwnerContext = new(
                1, binding.ActorIssuer, binding.ActorId, binding.TenantId, binding.ProjectId,
                binding.RunId, binding.SessionId, binding.AgentId,
                binding.ModelSelectionReference ?? "model:selected",
                binding.TurnId, binding.ProjectRevision, binding.ProjectConfigurationRevision,
                binding.PlatformRuntimeRevision, binding.ContextRevision,
                binding.AcceptedSelectionHash, binding.ExecutionFence, 1, 1, 1)
        };

        var token = new SecretCredential("actor-token", now.AddMinutes(5));
        var actor = new RuntimeActorAuthorization(token, binding.TenantId);
        RuntimeHostRoute? returnedRoute = null;
        SandboxRuntimeHttpsEndpoint? returnedEndpoint = null;
        using var envHttp = new HttpClient(new TestHandler((request, _) =>
        {
            Assert.Contains("includeHostRoute=true", request.RequestUri!.Query, StringComparison.Ordinal);
            var readiness = new EnvironmentRuntimeReadinessContext(
                1, placement, now.AddMinutes(-1),
                new SandboxObservation(
                    placement.Resource, SandboxObservedState.Ready,
                    placement.ProviderFencingGeneration, true, true, 1,
                    [
                        new(SandboxStartupPhase.Scheduled, 1, now.AddSeconds(-5)),
                        new(SandboxStartupPhase.ImageReady, 1, now.AddSeconds(-4),
                            binding.Image!.Digest, binding.Image.CompressedPullBytes),
                        new(SandboxStartupPhase.Started, 1, now.AddSeconds(-3)),
                        new(SandboxStartupPhase.Configured, 1, now.AddSeconds(-2)),
                        new(SandboxStartupPhase.Ready, 1, now.AddSeconds(-1))
                    ])
                {
                    RuntimeEndpoint = returnedEndpoint
                },
                new SandboxStartupTimeBudgets(300, 90, 30, 30, 180, 600),
                "/workspace")
            {
                HostRoute = returnedRoute
            };
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                RequestMessage = request,
                Content = JsonContent.Create(readiness)
            };
            response.Headers.CacheControl = new() { NoStore = true };
            return Task.FromResult(response);
        }));
        var envClient = new RuntimeEnvironmentContextClient(
            envHttp, new RuntimeRegistrationOwnerOptions(new Uri("https://environment.test/")));
        var clock = new ManualTimeProvider(now);

        try
        {
            // Missing HostRoute fails closed.
            var missing = await Assert.ThrowsAsync<CoordinationException>(() =>
                CoordinationEndpoints.ResolveRuntimeHostRouteAsync(
                    envClient, registration, actor, clock, CancellationToken.None));
            Assert.Equal("runtime_host_route_unavailable", missing.Code);

            // Valid PinnedPod route resolves.
            returnedEndpoint = endpointA;
            returnedRoute = new RuntimeHostRoute(1, RuntimeHostRouteMode.PinnedPod) { Endpoint = endpointA };
            var routeA = await CoordinationEndpoints.ResolveRuntimeHostRouteAsync(
                envClient, registration, actor, clock, CancellationToken.None);
            Assert.Equal(RuntimeHostRouteMode.PinnedPod, routeA.Mode);

            // Drift on Pod UID or IP rejects before send admission.
            var routeB = new RuntimeHostRoute(1, RuntimeHostRouteMode.PinnedPod) { Endpoint = endpointB };
            var driftedPod = Assert.Throws<CoordinationException>(() =>
                CoordinationEndpoints.RequireSameHostRoute(routeA, routeB, registration));
            Assert.Equal("runtime_host_route_drifted", driftedPod.Code);

            var directRoute = new RuntimeHostRoute(1, RuntimeHostRouteMode.Direct);
            var driftedMode = Assert.Throws<CoordinationException>(() =>
                CoordinationEndpoints.RequireSameHostRoute(routeA, directRoute, registration));
            Assert.Equal("runtime_host_route_drifted", driftedMode.Code);
        }
        finally
        {
            token.Invalidate();
        }
    }

    [Fact]
    public async Task RuntimeHostReadinessUsesActorHeadersAndOnlyTreatsExplicitNotReadyAsUnavailable()
    {
        var token = new SecretCredential("actor-token", DateTimeOffset.UtcNow.AddMinutes(2));
        var actor = new RuntimeActorAuthorization(token, "tenant-1");
        var endpoint = new Uri("https://runtime.example/runtime/v1/readiness");
        var calls = 0;
        using var client = new HttpClient(new TestHandler((request, _) =>
        {
            calls++;
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal(endpoint, request.RequestUri);
            Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
            Assert.Equal("actor-token", request.Headers.Authorization?.Parameter);
            Assert.Equal(["tenant-1"], request.Headers.GetValues("X-Agentweaver-Tenant"));
            Assert.True(request.Headers.CacheControl?.NoStore);
            var response = new HttpResponseMessage(HttpStatusCode.Forbidden)
            {
                Content = JsonContent.Create(new { code = "runtime_host_not_ready" })
            };
            response.Headers.CacheControl = new() { NoStore = true };
            return Task.FromResult(response);
        }));

        try
        {
            var unavailable = await CoordinationEndpoints.SendRuntimeHostAsync<RuntimeHostReadinessReceipt>(
                client, endpoint, actor, null, allowNotReady: true, CancellationToken.None);

            Assert.Null(unavailable);
            Assert.Equal(1, calls);
        }
        finally
        {
            token.Invalidate();
        }
    }

    [Fact]
    public async Task RuntimeHostTransportRejectsRedirectsAndUnrecognizedForbiddenResponses()
    {
        var endpoint = new Uri("https://runtime.example/runtime/v1/readiness");
        var token = new SecretCredential("actor-token", DateTimeOffset.UtcNow.AddMinutes(2));
        var actor = new RuntimeActorAuthorization(token, null);
        using var redirectClient = new HttpClient(new TestHandler((_, _) =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.TemporaryRedirect)
            {
                Content = new StringContent(string.Empty)
            };
            response.Headers.Location = new Uri("https://other.example/runtime/v1/readiness");
            response.Headers.CacheControl = new() { NoStore = true };
            return Task.FromResult(response);
        }));
        using var deniedClient = new HttpClient(new TestHandler((_, _) =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.Forbidden)
            {
                Content = JsonContent.Create(new { code = "runtime_owner_denied" })
            };
            response.Headers.CacheControl = new() { NoStore = true };
            return Task.FromResult(response);
        }));
        using var prematureClient = new HttpClient(new TestHandler((_, _) =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.Accepted)
            {
                Content = JsonContent.Create(new RuntimeA2AResponse(
                    "message", Guid.NewGuid(), "sdk-session", "agent", [new("text", "completed")]))
            };
            response.Headers.CacheControl = new() { NoStore = true };
            return Task.FromResult(response);
        }));

        try
        {
            var redirect = await Assert.ThrowsAsync<CoordinationException>(() =>
                CoordinationEndpoints.SendRuntimeHostAsync<RuntimeHostReadinessReceipt>(
                    redirectClient, endpoint, actor, null, allowNotReady: true, CancellationToken.None));
            Assert.Equal("maf_execution_host_redirect_rejected", redirect.Code);

            var denied = await Assert.ThrowsAsync<CoordinationException>(() =>
                CoordinationEndpoints.SendRuntimeHostAsync<RuntimeHostReadinessReceipt>(
                    deniedClient, endpoint, actor, null, allowNotReady: true, CancellationToken.None));
            Assert.Equal("maf_execution_host_request_rejected", denied.Code);

            var premature = await Assert.ThrowsAsync<CoordinationException>(() =>
                CoordinationEndpoints.SendRuntimeHostAsync<RuntimeA2AResponse>(
                    prematureClient,
                    new Uri("https://runtime.example/runtime/v1/a2a/message:send"),
                    actor,
                    new { prompt = "run the task" },
                    allowNotReady: false,
                    CancellationToken.None));
            Assert.Equal("maf_execution_host_response_invalid", premature.Code);

            var invalidEndpoint = Assert.Throws<CoordinationException>(() =>
                CoordinationEndpoints.RuntimeHostEndpoint(
                    new Uri("http://runtime.example/runtime/v1/configure"), "/runtime/v1/readiness"));
            Assert.Equal("maf_execution_child_registration_stale", invalidEndpoint.Code);
        }
        finally
        {
            token.Invalidate();
        }
    }

    [Fact]
    public async Task RuntimeHostTransportMapsUnknownSendAndTimeoutWithoutDroppingIntent()
    {
        var endpoint = new Uri("https://runtime.example/runtime/v1/a2a/message:send");
        var token = new SecretCredential("actor-token", DateTimeOffset.UtcNow.AddMinutes(2));
        var actor = new RuntimeActorAuthorization(token, null);
        using var failedClient = new HttpClient(new TestHandler((_, _) =>
            throw new HttpRequestException("connection reset")));
        using var timeoutClient = new HttpClient(new TestHandler((_, _) =>
            throw new TaskCanceledException("request timed out")));
        using var readinessClient = new HttpClient(new TestHandler((_, _) =>
            throw new HttpRequestException("connection refused")));

        try
        {
            var failed = await Assert.ThrowsAsync<CoordinationException>(() =>
                CoordinationEndpoints.SendRuntimeHostAsync<RuntimeA2AResponse>(
                    failedClient, endpoint, actor, new { prompt = "run the task" },
                    allowNotReady: false, CancellationToken.None));
            Assert.Equal("maf_execution_host_outcome_unknown", failed.Code);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, (HttpStatusCode)failed.StatusCode);
            Assert.IsType<HttpRequestException>(failed.InnerException);

            var timedOut = await Assert.ThrowsAsync<CoordinationException>(() =>
                CoordinationEndpoints.SendRuntimeHostAsync<RuntimeA2AResponse>(
                    timeoutClient, endpoint, actor, new { prompt = "run the task" },
                    allowNotReady: false, CancellationToken.None));
            Assert.Equal("maf_execution_host_outcome_unknown", timedOut.Code);
            Assert.IsType<TaskCanceledException>(timedOut.InnerException);

            var unavailable = await Assert.ThrowsAsync<CoordinationException>(() =>
                CoordinationEndpoints.SendRuntimeHostAsync<RuntimeHostReadinessReceipt>(
                    readinessClient, new Uri("https://runtime.example/runtime/v1/readiness"),
                    actor, null, allowNotReady: true, CancellationToken.None));
            Assert.Equal("maf_execution_host_unavailable", unavailable.Code);

            using var canceled = new CancellationTokenSource();
            await canceled.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                CoordinationEndpoints.SendRuntimeHostAsync<RuntimeA2AResponse>(
                    timeoutClient, endpoint, actor, new { prompt = "run the task" },
                    allowNotReady: false, canceled.Token));
        }
        finally
        {
            token.Invalidate();
        }
    }

    [Fact]
    public void RuntimeHostReadinessMustMatchCurrentRegistrationAndObserveGrant()
    {
        var now = DateTimeOffset.UtcNow;
        var registration = CreateRuntimeRegistration(now);
        var receipt = CreateReadiness(registration, now);

        CoordinationEndpoints.ValidateHostReadiness(receipt, registration, TimeProvider.System);

        foreach (var audience in new[]
        {
            registration.Binding.ConfigureEndpoint, new Uri("https://foreign.example/observation")
        })
        {
            var invalidAudience = receipt with
            {
                SourceGrant = receipt.SourceGrant with { Audience = audience }
            };
            Assert.Equal("maf_execution_host_readiness_invalid",
                Assert.Throws<CoordinationException>(() =>
                    CoordinationEndpoints.ValidateHostReadiness(
                        invalidAudience, registration, TimeProvider.System)).Code);
        }

        var staleGrant = receipt with
        {
            SourceGrant = receipt.SourceGrant with
            {
                RegistrationRevision = registration.Revision - 1
            }
        };
        var conflict = Assert.Throws<CoordinationException>(() =>
            CoordinationEndpoints.ValidateHostReadiness(staleGrant, registration, TimeProvider.System));
        Assert.Equal("maf_execution_host_readiness_invalid", conflict.Code);

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new SandboxStartupPhaseObservation(
                (SandboxStartupPhase)int.MaxValue, 1, now));
    }

    [Fact]
    public void ConfiguredHostedCreditLimitsRequireRealPricingRatherThanABlanketSendHold()
    {
        var registration = CreateRuntimeRegistration(DateTimeOffset.UtcNow);
        registration = registration with
        {
            Binding = registration.Binding with { ModelSourceMode = ModelSourceMode.HostedCopilot }
        };
        Assert.False(RuntimeUsageSourceStore.RequiresCopilotCreditSnapshot(registration.Binding));

        foreach (var creditLimit in new decimal?[] { 0m, 1m })
        {
            var capped = registration with
            {
                Binding = registration.Binding with { CopilotHardCreditLimit = creditLimit }
            };
            Assert.True(RuntimeUsageSourceStore.RequiresCopilotCreditSnapshot(capped.Binding));
            Assert.True(RuntimeUsageSourceStore.RequiresCopilotCreditSnapshot(registration.Binding with
            {
                CopilotSoftCreditLimit = creditLimit
            }));
            Assert.False(RuntimeUsageSourceStore.RequiresCopilotCreditSnapshot(capped.Binding with
            {
                ModelSourceMode = ModelSourceMode.Byok
            }));
        }
    }

    [Fact]
    public async Task ReadyHostSendUsesTheNativeOwnerAdmissionPathWithoutAStaticPhaseBHold()
    {
        var now = DateTimeOffset.UtcNow;
        var registration = CreateRuntimeRegistration(now);
        registration = registration with
        {
            Binding = registration.Binding with { ModelSourceMode = ModelSourceMode.HostedCopilot }
        };
        Assert.Null(registration.Binding.CopilotHardCreditLimit);
        Assert.False(RuntimeUsageSourceStore.RequiresCopilotCreditSnapshot(registration.Binding));

        var intent = new MafExecutionDispatchIntent(
            "work-item-1", "child-1", Guid.NewGuid(), new string('a', 64));
        var pending = new MafExecutionCheckpoint(
            1,
            "plan-1",
            1,
            MafExecutionProgress.Empty with
            {
                WorkItems = MafExecutionProgress.Empty.WorkItems.Add(
                    intent.AssociationId, MafExecutionTaskStatus.Running)
            })
        {
            PendingDispatches = ImmutableDictionary<string, MafExecutionDispatchIntent>.Empty
                .WithComparers(StringComparer.Ordinal)
                .Add(intent.AssociationId, intent)
        };

        Assert.True(CoordinationEndpoints.ShouldSendDispatchIntent(pending, intent, intent));
        Assert.Contains(intent.AssociationId, pending.PendingDispatches.Keys);

        var token = new SecretCredential("actor-token", now.AddMinutes(2));
        var actor = new RuntimeActorAuthorization(token, "tenant-1");
        var sends = 0;
        using var client = new HttpClient(new TestHandler((request, _) =>
        {
            sends++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                RequestMessage = request,
                Headers = { CacheControl = new CacheControlHeaderValue { NoStore = true } },
                Content = JsonContent.Create(new RuntimeA2AResponse(
                    "message", Guid.NewGuid(), "sdk-session", "agent", [new("text", "completed")]))
            });
        }));

        async Task AssertHostSendAsync(RuntimeRegistration candidate)
        {
            var readiness = CreateReadiness(candidate, now);
            var contextId = RuntimeContractValidation.NativeSessionId(candidate.Binding);
            var message = new RuntimeA2ASendRequest(new RuntimeA2AMessage(
                "message",
                intent.MessageId,
                contextId,
                "user",
                [new("text", "run the task")],
                new(new(
                    1,
                    candidate,
                    readiness.SourceGrant.GrantId,
                    readiness.SourceGrant.Revision,
                    RuntimeCredentialPurpose.Observe),
                    AddressedMessageDeliveryMode.Enqueue)));
            var response = await CoordinationEndpoints.SendRuntimeHostMessageAsync(
                    client,
                    candidate,
                    readiness,
                    actor,
                    message,
                    TimeProvider.System,
                    CancellationToken.None);
            Assert.Equal("completed", Assert.Single(response.Parts).Text);
        }

        try
        {
            await AssertHostSendAsync(registration);
            foreach (var creditLimit in new decimal?[] { 0m, 1m })
            {
                var capped = registration with
                {
                    Binding = registration.Binding with { CopilotHardCreditLimit = creditLimit }
                };
                Assert.True(RuntimeUsageSourceStore.RequiresCopilotCreditSnapshot(capped.Binding));
                await AssertHostSendAsync(capped);
            }
            Assert.Equal(3, sends);
            Assert.Contains(intent.AssociationId, pending.PendingDispatches.Keys);
        }
        finally
        {
            token.Invalidate();
        }
    }

    [Fact]
    public async Task RuntimeHostReadinessRejectsUndefinedStartupPhaseValues()
    {
        var now = DateTimeOffset.UtcNow;
        var registration = CreateRuntimeRegistration(now);
        var receipt = CreateReadiness(registration, now);
        var jsonOptions = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
        };
        var invalidJson = JsonSerializer.Serialize(receipt, jsonOptions)
            .Replace("\"scheduled\"", "999", StringComparison.Ordinal);
        using var client = new HttpClient(new TestHandler((_, _) =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    invalidJson, System.Text.Encoding.UTF8, "application/json")
            };
            response.Headers.CacheControl = new() { NoStore = true };
            return Task.FromResult(response);
        }));
        var token = new SecretCredential("actor-token", now.AddMinutes(2));
        var actor = new RuntimeActorAuthorization(token, null);

        try
        {
            var invalid = await Assert.ThrowsAsync<CoordinationException>(() =>
                CoordinationEndpoints.SendRuntimeHostAsync<RuntimeHostReadinessReceipt>(
                    client, new Uri("https://runtime.example/runtime/v1/readiness"),
                    actor, null, allowNotReady: true, CancellationToken.None));

            Assert.Equal("maf_execution_host_response_invalid", invalid.Code);
            Assert.Contains("\"phase\":999", invalidJson, StringComparison.Ordinal);
        }
        finally
        {
            token.Invalidate();
        }
    }

    [Fact]
    public async Task RuntimeHostMessageDoesNotSendWhenReadinessGrantExpiresDuringDispatchWaits()
    {
        var now = DateTimeOffset.UtcNow;
        var timeProvider = new ManualTimeProvider(now);
        var registration = CreateRuntimeRegistration(now);
        var readiness = CreateReadiness(registration, now);
        var token = new SecretCredential("actor-token", now.AddHours(2), timeProvider);
        var actor = new RuntimeActorAuthorization(token, "tenant-1");
        var contextId = RuntimeContractValidation.NativeSessionId(registration.Binding);
        var message = new RuntimeA2ASendRequest(new RuntimeA2AMessage(
            "message",
            Guid.NewGuid(),
            contextId,
            "user",
            [new("text", "run the task")],
            new(new(
                1,
                registration,
                readiness.SourceGrant.GrantId,
                readiness.SourceGrant.Revision,
                RuntimeCredentialPurpose.Observe),
                AddressedMessageDeliveryMode.Enqueue)));
        var sends = 0;
        using var client = new HttpClient(new TestHandler((_, _) =>
        {
            sends++;
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new RuntimeA2AResponse(
                    "message", Guid.NewGuid(), contextId, "agent", [new("text", "completed")]))
            };
            response.Headers.CacheControl = new() { NoStore = true };
            return Task.FromResult(response);
        }));

        try
        {
            timeProvider.Advance(readiness.SourceGrant.ExpiresAt - now + TimeSpan.FromSeconds(1));
            var expired = await Assert.ThrowsAsync<CoordinationException>(() =>
                CoordinationEndpoints.SendRuntimeHostMessageAsync(
                    client, registration, readiness, actor, message, timeProvider, CancellationToken.None));

            Assert.Equal("maf_execution_host_readiness_invalid", expired.Code);
            Assert.Equal(0, sends);
        }
        finally
        {
            token.Invalidate();
        }
    }

    [Fact]
    public async Task RuntimeHostTransportPostsMessageAndReadsAgentReply()
    {
        var registration = CreateRuntimeRegistration(DateTimeOffset.UtcNow);
        var grant = CreateReadiness(registration, DateTimeOffset.UtcNow).SourceGrant;
        var messageId = Guid.NewGuid();
        var contextId = RuntimeContractValidation.NativeSessionId(registration.Binding);
        var requestBody = new RuntimeA2ASendRequest(new RuntimeA2AMessage(
            "message",
            messageId,
            contextId,
            "user",
            [new("text", "run the task")],
            new(new(
                1,
                registration,
                grant.GrantId,
                grant.Revision,
                RuntimeCredentialPurpose.Observe),
                AddressedMessageDeliveryMode.Enqueue)));
        var responseBody = new RuntimeA2AResponse(
            "message", Guid.NewGuid(), contextId, "agent", [new("text", "completed")]);
        var token = new SecretCredential("actor-token", DateTimeOffset.UtcNow.AddMinutes(2));
        var actor = new RuntimeActorAuthorization(token, "tenant-1");
        var endpoint = new Uri("https://runtime.example/runtime/v1/a2a/message:send");
        using var client = new HttpClient(new TestHandler(async (request, cancellationToken) =>
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal(endpoint, request.RequestUri);
            Assert.Equal("actor-token", request.Headers.Authorization?.Parameter);
            Assert.Equal("tenant-1", Assert.Single(request.Headers.GetValues("X-Agentweaver-Tenant")));
            var json = await request.Content!.ReadAsStringAsync(cancellationToken);
            Assert.Contains(messageId.ToString("D"), json, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("\"deliveryMode\":\"enqueue\"", json, StringComparison.Ordinal);
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(responseBody)
            };
            response.Headers.CacheControl = new() { NoStore = true };
            return response;
        }));
        try
        {
            var result = await CoordinationEndpoints.SendRuntimeHostAsync<RuntimeA2AResponse>(
                client, endpoint, actor, requestBody, allowNotReady: false, CancellationToken.None);

            Assert.NotNull(result);
            Assert.Equal(responseBody.MessageId, result.MessageId);
            Assert.Equal(responseBody.ContextId, result.ContextId);
            Assert.Equal(responseBody.Parts.Single().Text, result.Parts.Single().Text);
        }
        finally
        {
            token.Invalidate();
        }
    }

    private static MafExecutionFixedWorkAssociation CreateFixedAssociation() =>
        new(
            "fixed-association",
            1,
            "plan-1",
            "workflow-1",
            "revision-1",
            "catalog-1",
            "fixed-step",
            new FixedWorkSpecification(
                "Fixed task", "Run the fixed task.", "developer", "implementation",
                "isolated-worktree", ImmutableArray.Create("src/fixed.cs")),
            "agent-1",
            "model:provider/alpha",
            "sandbox-provider",
            new string('A', 64),
            1,
            3,
            "maf-child");

    private static (SessionIdentity Root, MafExecutionCheckpointSnapshot Checkpoint,
        MafExecutionDispatchIntent Intent, RuntimeRegistration Registration, SdkSessionFacts Source,
        RuntimeA2ASendRequest Message) CreateNativePreparation(decimal? hardLimit = null)
    {
        var registration = CreateRuntimeRegistration(DateTimeOffset.UtcNow);
        registration = registration with
        {
            Binding = registration.Binding with
            {
                WorkflowStepId = "implement", ModelSelectionReference = "model:selected",
                ModelSourceMode = ModelSourceMode.HostedCopilot, CopilotHardCreditLimit = hardLimit,
                EnvironmentCurrentFencingGeneration = 1, EnvironmentProviderFencingGeneration = 1
            }
        };
        var binding = registration.Binding;
        var root = new SessionIdentity(binding.ProjectId, binding.RunId, "root");
        var prompt = "Run the task.";
        var intent = new MafExecutionDispatchIntent("work-item-1", binding.SessionId, Guid.NewGuid(),
            RuntimeContractValidation.Hash(System.Text.Encoding.UTF8.GetBytes(prompt)));
        var checkpoint = new MafExecutionCheckpointSnapshot(new(root.SessionId, "checkpoint-1"),
            new(1, "plan-1", 2, MafExecutionProgress.Empty with
            {
                WorkItems = MafExecutionProgress.Empty.WorkItems.Add(intent.AssociationId, MafExecutionTaskStatus.Running)
            })
            {
                PendingDispatches = ImmutableDictionary<string, MafExecutionDispatchIntent>.Empty
                    .Add(intent.AssociationId, intent)
            });
        var source = new SdkSessionFacts(registration.RuntimeInstanceId, RuntimeContractValidation.NativeSessionId(binding),
            "1.0.18", "1.0.97", binding.ModelSelectionReference!, "controlled-model", new string('c', 64), 1,
            "hosted-copilot", SdkMeterSources.CopilotNanoAiu, binding.AcceptedSelectionHash, registration.Revision);
        var message = new RuntimeA2ASendRequest(new("message", intent.MessageId, source.SdkSessionId, "user",
            [new("text", prompt)], new(new(1, registration, Guid.NewGuid(), 1, RuntimeCredentialPurpose.Observe),
                AddressedMessageDeliveryMode.Enqueue)));
        return (root, checkpoint, intent, registration, source, message);
    }

    private static RuntimeRegistration CreateRuntimeRegistration(DateTimeOffset now)
    {
        var image = new SandboxImageIdentity("sha256:" + new string('a', 64), "linux/amd64", 1024);
        var configureEndpoint = new Uri("https://runtime.example/runtime/v1/configure");
        return new(
            Guid.NewGuid(),
            4,
            new RuntimeBinding(
                "https://identity.example/",
                Guid.NewGuid().ToString("D"),
                "tenant-1",
                "project-1",
                "run-1",
                "session-1",
                "agent-1",
                "turn-1",
                1,
                1,
                1,
                "context-v1",
                new string('a', 64),
                3,
                "environment-1",
                "placement-1",
                1,
                "profile-1",
                configureEndpoint,
                new Uri("https://runtime.example/observation"))
            {
                Image = image,
                PlacementProviderId = "sandbox-provider",
                EnvironmentLifecycleGeneration = 1,
                EnvironmentLeaseRevision = 1
            },
            RuntimeRegistrationState.Active,
            now.AddHours(1));
    }

    private static RuntimeHostReadinessReceipt CreateReadiness(
        RuntimeRegistration registration, DateTimeOffset now)
    {
        var image = registration.Binding.Image!;
        var phases = Enum.GetValues<SandboxStartupPhase>().Select((phase, index) =>
            new SandboxStartupPhaseObservation(
                phase,
                1,
                now.AddSeconds(index),
                phase == SandboxStartupPhase.ImageReady ? image.Digest : null,
                phase == SandboxStartupPhase.ImageReady ? image.CompressedPullBytes : null))
            .ToImmutableArray();
        return new(
            1,
            registration.RuntimeInstanceId,
            registration.Revision,
            registration.Binding.ExecutionFence,
            image,
            phases,
            new RuntimeGrantReceipt(
                Guid.NewGuid(),
                registration.RuntimeInstanceId,
                registration.Revision,
                1,
                "https://identity.example/",
                RuntimeCredentialPurpose.Observe,
                registration.Binding.ObservationEndpoint,
                RuntimeCredentialState.Active,
                new string('b', 64),
                now.AddMinutes(30),
                now));
    }

    private sealed class TestHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = await send(request, cancellationToken).ConfigureAwait(false);
            response.RequestMessage ??= request;
            return response;
        }
    }

    private sealed class ManualTimeProvider(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset _now = now;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan amount) => _now = _now.Add(amount);
    }
}
