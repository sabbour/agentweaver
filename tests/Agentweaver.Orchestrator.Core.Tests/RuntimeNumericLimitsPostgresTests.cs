using System.Collections.Immutable;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Agentweaver.Abstractions;
using Agentweaver.Identity;
using Agentweaver.Orchestrator;
using Agentweaver.Providers;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace Agentweaver.Orchestrator.Core.Tests;

[Collection("Coordination PostgreSQL")]
public sealed partial class RuntimeNumericLimitsPostgresTests(CoordinationPostgresFixture fixture) : IAsyncLifetime
{
    private const string RubberduckSandboxProviderId = "sandbox.test";
    private const string RubberduckSandboxResourceId = "runtime-numeric-rubberduck";

    private static readonly JsonSerializerOptions OwnerJson = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };

    private readonly string _schema = "numeric_" + Guid.NewGuid().ToString("N");
    private readonly CoordinationActor _actor = new("https://identity.example/", Guid.NewGuid().ToString("D"));
    private readonly RuntimeRegistration[] _registrations = new RuntimeRegistration[2];
    private readonly RuntimeGrantReceipt[] _grants = new RuntimeGrantReceipt[2];
    private readonly SdkSessionFacts[] _sources = new SdkSessionFacts[2];
    private readonly RuntimeA2ASendRequest[] _messages = new RuntimeA2ASendRequest[2];
    private readonly MafExecutionDispatchIntent[] _intents = new MafExecutionDispatchIntent[2];
    private AuthorizedRunSelection _selection = null!;
    private OrchestratorOptions _options = null!;
    private SessionIdentity _root;
    private MafExecutionCheckpointSnapshot _checkpoint = null!;
    private HttpClient _projectsHttp = null!;
    private ProjectsHandler _projectsHandler = null!;
    private HttpContext _context = null!;
    private CoordinatorDecisionOwnerStore _decisions = null!;
    private CoordinatorRunSelectionContextStore _runSelectionContexts = null!;

    public async Task InitializeAsync()
    {
        await CoordinationOwnerMigrator.MigrateAsync(fixture.DataSource, _schema);
        var run = Guid.NewGuid().ToString("N");
        var sandboxCapabilities = ImmutableHashSet.Create(
            StringComparer.Ordinal, "sandbox.workspace.write");
        var sandboxCandidate = new EffectiveProviderCandidate(
            ProviderSeam.Sandbox,
            RubberduckSandboxProviderId,
            "1.0.0",
            1,
            "options-v1",
            ProviderHostingPattern.InProcess,
            sandboxCapabilities.Order(StringComparer.Ordinal).ToImmutableArray(),
            sandboxCapabilities.Order(StringComparer.Ordinal).ToImmutableArray());
        var selectionJson = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
        };
        var snapshot = JsonSerializer.SerializeToElement(new
        {
            projectId = "numeric-project",
            runId = run,
            projectRevision = 1,
            projectConfigurationRevision = 1,
            platformRuntimeRevision = 1,
            contextRevision = "context-1",
            modelSelection = new { reference = "model:selected", sourceMode = "hostedCopilot" },
            projectConfiguration = new
            {
                blueprintWorkflowReferences = Array.Empty<object>(),
                agentCharters = new[]
                {
                    new { agentId = "agent-1", role = "engineer", charter = "Implement the requested change." }
                },
                casting = new[] { new { agentId = "agent-1", role = "engineer" } }
            },
            providers = new[]
            {
                new EffectiveProviderSelection(
                    ProviderCardinality.Exclusive, ProviderSeam.Sandbox, [sandboxCandidate])
            },
            runLimits = new
            {
                maxChildren = 100,
                maxConcurrentChildren = 32,
                maxWallTimeSeconds = 3600,
                maxModelTurns = 1,
                maxToolCalls = 1
            }
        }, selectionJson);
        _selection = new(new("numeric-project", run, 1, 1, 1, "context-1", snapshot),
            new(1, _actor.Issuer, _actor.Subject, "tenant-1", 1, "numeric-project", run,
                [new("project", "numeric-project", [new("acceptRunSelection", 1)])]));
        _options = new(_actor.Issuer, "orchestrator", "https://projects.test/", "projects",
            "https://events.test/", "events", _schema);
        _context = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(
            [
                new Claim("sub", _actor.Subject), new Claim("aud", _options.ProjectsAudience),
                new Claim("project_id", _selection.Selection.ProjectId), new Claim("run_id", run),
                new Claim("scope", "api.read projects.orchestrator")
            ], "controlled-owner"))
        };
        _context.Request.Headers.Authorization = "Bearer controlled-owner";
        _context.Request.Headers["X-Agentweaver-Tenant"] = "tenant-1";
        _projectsHandler = new ProjectsHandler(_selection);
        _projectsHttp = new HttpClient(_projectsHandler);
        var coordination = new CoordinationOwnerStore(fixture.DataSource, _schema);
        var accepted = await coordination.AcceptRootAsync(_actor, _selection, "root", default);
        _root = new(_selection.Selection.ProjectId, run, accepted.RootSessionId);
        var sandboxRegistration = new ProviderRegistration(
            new ProviderDescriptor(
                ProviderSeam.Sandbox,
                RubberduckSandboxProviderId,
                new Version(1, 0, 0),
                1,
                ProviderHostingPattern.InProcess,
                sandboxCapabilities),
            true,
            "options-v1",
            1);
        var catalog = ProviderCatalog.Create(
            [sandboxRegistration],
            [new ProviderSelection(ProviderSeam.Sandbox, RubberduckSandboxProviderId)],
            []).Value!;
        _runSelectionContexts = new CoordinatorRunSelectionContextStore(
            fixture.DataSource, _schema, catalog, new ProviderResolver(catalog),
            [new RuntimeNumericSandboxResourceProvider()]);
        _decisions = new(fixture.DataSource, _schema, _runSelectionContexts);
        var decision = await _decisions.InitializeRootAsync(_actor, _root, _selection, default);
        for (var index = 0; index < _registrations.Length; index++)
        {
            var child = await coordination.RegisterChildAsync(
                _actor, _root, $"child-{index}", 10, 10, default);
            var binding = new RuntimeBinding(_actor.Issuer, _actor.Subject, "tenant-1",
                _root.ProjectId, _root.RunId, child.Identity.SessionId, "agent-1", "turn-1",
                1, 1, 1, "context-1", RuntimeContractValidation.Hash(Encoding.UTF8.GetBytes(snapshot.GetRawText())),
                accepted.ExecutionFence, "environment-1", $"placement-{index}", 1, "profile-1",
                new("https://runtime.test/runtime/v1/configure"), new("https://runtime.test/observation"))
            {
                WorkflowStepId = "implement",
                ModelSelectionReference = "model:selected",
                ModelSourceMode = ModelSourceMode.HostedCopilot,
                PlacementProviderId = "sandbox-provider",
                EnvironmentLifecycleGeneration = 1,
                EnvironmentLeaseRevision = 1,
                EnvironmentCurrentFencingGeneration = 1,
                EnvironmentProviderFencingGeneration = 1,
                MaxModelTurns = 1,
                MaxToolCalls = 1
            };
            await RegisterSourceAsync(index, binding);
        }
        // The fixture supplies active owner turns, not a fabricated native send or usage result.
        await using (var connection = await fixture.DataSource.OpenConnectionAsync())
        await using (var command = new NpgsqlCommand(
            $"UPDATE \"{_schema}\".coordination_sessions SET turn_state = 'active' WHERE parent_session_id IS NOT NULL",
            connection))
            Assert.Equal(2, await command.ExecuteNonQueryAsync());
        await WriteCheckpointAsync(accepted.ExecutionFence, decision.StateVersion, "numeric-checkpoint", _intents);
        Assert.Equal(0, await CountRuntimeGrantsAsync());
    }

    public async Task DisposeAsync()
    {
        _projectsHttp?.Dispose();
        await using var connection = await fixture.DataSource.OpenConnectionAsync();
        await using var command = new NpgsqlCommand($"DROP SCHEMA IF EXISTS \"{_schema}\" CASCADE", connection);
        await command.ExecuteNonQueryAsync();
    }

    [Fact]
    public async Task NativeSendReservationSurvivesRestartAndReplayWithoutResendingOrRefunding()
    {
        Assert.Null(await PrepareAsync(0));
        Assert.Null(await PrepareAsync(0));
        Assert.Equal(1, await CountAsync("maf_execution_dispatches"));
        var admission = Assert.IsType<RuntimeNativeTurnAdmissionReceipt>(
            (await BeginAsync(0)).Admission);
        Assert.Equal(_intents[0].MessageId, admission.MessageId);
        Assert.Equal("runtime_native_turn_indeterminate",
            (await Assert.ThrowsAsync<RuntimeAuthorizationException>(() => BeginAsync(0))).Code);
        Assert.Equal("runtime_native_turn_indeterminate",
            (await Assert.ThrowsAsync<RuntimeAuthorizationException>(() => PrepareAsync(0))).Code);
        Assert.Equal("runtime_model_turn_limit_exhausted",
            (await Assert.ThrowsAsync<RuntimeAuthorizationException>(() => PrepareAsync(1))).Code);
        Assert.Equal(1, await CountAsync("maf_execution_dispatches"));
        var nativeDenial = Assert.IsType<RuntimeNumericLimitDenialReceipt>(
            await ReadNumericLimitDenialAsync(_intents[1].MessageId));
        Assert.Equal(_intents[1].MessageId, nativeDenial.DispatchId);
        Assert.Equal(_checkpoint.Info.CheckpointId, nativeDenial.CheckpointId);
        Assert.Equal(_messages[1].Message.Metadata.Runtime.SourceGrantRevision.ToString(
            System.Globalization.CultureInfo.InvariantCulture), nativeDenial.GrantRevision);
    }

    [Fact]
    public async Task ConcurrentNativeRuntimesCannotReserveBeyondTheWholeRunModelCap()
    {
        var admitted = await Task.WhenAll(
            TryReserveAsync(async () => await PrepareAsync(0) is null, "runtime_model_turn_limit_exhausted"),
            TryReserveAsync(async () => await PrepareAsync(1) is null, "runtime_model_turn_limit_exhausted"));
        Assert.Single(admitted, value => value);
        Assert.Equal(1, await CountAsync("maf_execution_dispatches"));
    }

    [Fact]
    public async Task ModelGrantRequiresTheExactPreparedDispatchRuntimeAndPrompt()
    {
        Assert.Null(await PrepareAsync(0));
        var request = Action(0, toolInvocation: false) with
        {
            ActionId = "model.turn",
            DispatchId = _intents[0].MessageId,
            InputHash = _intents[0].PromptHash
        };
        await IssueAsync(0, request);
        foreach (var changed in new[]
        {
            request with { EventId = Guid.NewGuid(), DispatchId = Guid.NewGuid() },
            request with { EventId = Guid.NewGuid(), InputHash = new string('b', 64) },
            request with
            {
                EventId = Guid.NewGuid(), RuntimeInstanceId = _registrations[1].RuntimeInstanceId
            }
        })
        {
            var index = changed.RuntimeInstanceId == _registrations[0].RuntimeInstanceId ? 0 : 1;
            Assert.Equal("runtime_model_turn_admission_required",
                (await Assert.ThrowsAsync<RuntimeAuthorizationException>(() => IssueAsync(index, changed))).Code);
        }
        Assert.Equal(1, await CountRuntimeGrantsAsync());
    }

    [Fact]
    public async Task CoordinatorRootAdmissionEnforcesAcceptedModelAndToolBudgets()
    {
        var (rootRequestContext, rootContext) = await ArrangeCoordinatorRootAsync();

        var generationEventId = Guid.NewGuid();
        const string generationPrompt = "Generate an unconfirmed casting proposal.";
        var promptHash = RuntimeContractValidation.Hash(Encoding.UTF8.GetBytes(generationPrompt));
        var modelRequest = new RuntimeActionRequest(
            1, _registrations[0].RuntimeInstanceId, _registrations[0].Revision,
            rootContext.ExecutionFence, generationEventId, "model.turn", promptHash)
        {
            DispatchId = generationEventId
        };
        Assert.Equal("runtime_model_turn_admission_required",
            (await Assert.ThrowsAsync<RuntimeAuthorizationException>(() =>
                IssueAsync(0, modelRequest))).Code);
        await GrantStore().AdmitCoordinatorRootModelTurnAsync(
            rootRequestContext, _registrations[0], generationEventId, promptHash,
            rootContext.DecisionStateVersion, default);
        Assert.Equal(0, await CountModelTurnReservationFactsAsync());
        var now = DateTimeOffset.UtcNow;
        var exhaustedProjectBudget = new SpendBudget(
            "current-project-hard-limit", 1, SpendBudgetScopes.Project,
            SdkMeterSources.CopilotNanoAiu, "AIC", null, 0m, 1m)
        {
            Period = new("current-period", now.AddHours(-1), now.AddHours(1))
        };
        _projectsHandler.ProjectSpendBudgets = new(
            _root.ProjectId, 1, 1, [exhaustedProjectBudget]);
        var budgetFailure = await Assert.ThrowsAsync<RuntimeAuthorizationException>(() =>
            IssueAsync(0, modelRequest));
        Assert.Equal(SpendBudgetAdmissionMath.EvidenceUnavailable, budgetFailure.Code);
        Assert.Equal(0, await CountRuntimeGrantsAsync());
        Assert.Equal(0, await CountModelTurnReservationFactsAsync());
        _projectsHandler.ProjectSpendBudgets = null;
        _projectsHandler.ProjectSpendBudgetsStatusCode = HttpStatusCode.NotFound;
        var missingBudgetRouteFailure = await Assert.ThrowsAsync<CoordinationException>(() =>
            IssueAsync(0, modelRequest));
        Assert.Equal("projects_run_selection_contract_invalid", missingBudgetRouteFailure.Code);
        Assert.Equal(StatusCodes.Status502BadGateway, missingBudgetRouteFailure.StatusCode);
        Assert.Equal(0, await CountRuntimeGrantsAsync());
        Assert.Equal(0, await CountModelTurnReservationFactsAsync());
        _projectsHandler.ProjectSpendBudgetsStatusCode = null;
        Assert.Equal("runtime_model_turn_admission_required",
            (await Assert.ThrowsAsync<RuntimeAuthorizationException>(() =>
                IssueAsync(0, modelRequest with { InputHash = new string('b', 64) }))).Code);
        var modelGrant = await IssueAsync(0, modelRequest);
        Assert.Equal(ExecutableActionGrantLookupStatus.Current,
            (await GrantStore().GetCurrentAsync(modelGrant)).Status);
        Assert.Equal(1, await CountModelTurnReservationFactsAsync());
        Assert.Equal("runtime_model_turn_limit_exhausted",
            (await Assert.ThrowsAsync<RuntimeAuthorizationException>(() => PrepareAsync(1))).Code);
        Assert.Equal(0, await CountAsync("maf_execution_dispatches"));
        var nextModelEventId = Guid.NewGuid();
        var nextModelRequest = modelRequest with
        {
            EventId = nextModelEventId,
            DispatchId = nextModelEventId
        };
        await GrantStore().AdmitCoordinatorRootModelTurnAsync(
            rootRequestContext, _registrations[0], nextModelEventId, promptHash,
            rootContext.DecisionStateVersion, default);
        Assert.Equal("runtime_model_turn_limit_exhausted",
            (await Assert.ThrowsAsync<RuntimeAuthorizationException>(() =>
                IssueAsync(0, nextModelRequest))).Code);
        var modelDenial = Assert.IsType<RuntimeNumericLimitDenialReceipt>(
            await ReadNumericLimitDenialAsync(nextModelEventId));
        Assert.Equal(1, await CountModelTurnReservationFactsAsync());
        Assert.Equal(RuntimeNumericLimitKind.ModelTurns, modelDenial.LimitKind);
        Assert.Equal(1, modelDenial.AcceptedLimit);
        Assert.Equal(1, modelDenial.ObservedCount);
        Assert.Equal(modelDenial.SendStateBeforeHash, modelDenial.SendStateAfterHash);

        var originalBefore = await ReadNumericLimitDenialStorageAsync(nextModelEventId);
        var rootRegistration = _registrations[0];
        var sourceGrant = _grants[0];
        var cursorHash = RuntimeContractValidation.Hash("controlled-root-empty-range"u8);
        var companion = RuntimeNumericLimitNativeNoSendReceipt.Seal(new(
            1, RuntimeNumericLimitNativeNoSendIdentity.ReceiptId(
                _root.ProjectId, _root.RunId, nextModelEventId, modelDenial.ReceiptId),
            _root.ProjectId, _root.RunId, rootRegistration.Binding.SessionId,
            rootRegistration.Binding.SessionId, rootRegistration.RuntimeInstanceId,
            rootRegistration.Revision, rootRegistration.Binding.ExecutionFence,
            nextModelEventId, nextModelEventId, RuntimeActionContract.Hash(nextModelRequest),
            modelDenial.ReceiptId, modelDenial.CanonicalPayloadHash,
            RuntimeContractValidation.RegistrationHash(rootRegistration),
            RuntimeUsageSourceReceiptContract.HashSource(rootRegistration, _sources[0]),
            sourceGrant.GrantId, sourceGrant.Revision,
            RuntimeContractValidation.Hash(Encoding.UTF8.GetBytes(_sources[0].SdkSessionId)),
            cursorHash, cursorHash, 0, true, DateTimeOffset.UtcNow, string.Empty));
        RuntimeNumericLimitNativeNoSendContract.ValidatePair(
            companion, modelDenial, rootRegistration, nextModelRequest);
        var sourceProof = SourceProof(sourceGrant);
        var recordRequest = new RuntimeNumericLimitNativeNoSendRecordRequest(
            sourceProof, nextModelRequest, companion);
        using (var usageOwner = CreateRuntimeUsageOwner(rootRegistration, sourceGrant))
        {
            var currentSelection = await ProjectsClient().ReadAcceptedSelectionWithAuthorityAsync(
                usageOwner.Context, _root.ProjectId, _root.RunId, default);
            Assert.Equal(rootRegistration.Binding.AcceptedSelectionHash,
                RuntimeContractValidation.Hash(Encoding.UTF8.GetBytes(
                    currentSelection.Selection.Snapshot.GetRawText())));
            var stored = await RecordNumericLimitNoSendRouteAsync(usageOwner.Owner, recordRequest);
            Assert.Equal(companion, stored);
            Assert.Equal(stored, await RecordNumericLimitNoSendRouteAsync(usageOwner.Owner, recordRequest));

            var changedCursorHash = RuntimeContractValidation.Hash("different-captured-cursor"u8);
            var conflictingEvidence = RuntimeNumericLimitNativeNoSendReceipt.Seal(companion with
            {
                BeforeCursorHash = changedCursorHash,
                AfterCursorHash = changedCursorHash,
                CanonicalPayloadHash = string.Empty
            });
            await AssertNumericLimitNoSendRouteFailureAsync(
                usageOwner.Owner, recordRequest with { Evidence = conflictingEvidence },
                StatusCodes.Status409Conflict, "runtime_numeric_limit_native_no_send_conflict");

            var staleSource = RuntimeNumericLimitNativeNoSendReceipt.Seal(companion with
            {
                SourceHash = new string('b', 64),
                CanonicalPayloadHash = string.Empty
            });
            await AssertNumericLimitNoSendRouteFailureAsync(
                usageOwner.Owner, recordRequest with { Evidence = staleSource },
                StatusCodes.Status409Conflict, "runtime_numeric_limit_native_no_send_conflict");

            var staleFence = RuntimeNumericLimitNativeNoSendReceipt.Seal(companion with
            {
                ExecutionFence = companion.ExecutionFence + 1,
                CanonicalPayloadHash = string.Empty
            });
            await AssertNumericLimitNoSendRouteFailureAsync(
                usageOwner.Owner, recordRequest with { Evidence = staleFence },
                StatusCodes.Status409Conflict, "runtime_numeric_limit_native_no_send_conflict");

            var staleDenialHash = RuntimeNumericLimitNativeNoSendReceipt.Seal(companion with
            {
                DenialPayloadHash = new string('c', 64),
                CanonicalPayloadHash = string.Empty
            });
            await AssertNumericLimitNoSendRouteFailureAsync(
                usageOwner.Owner, recordRequest with { Evidence = staleDenialHash },
                StatusCodes.Status409Conflict, "runtime_numeric_limit_native_no_send_conflict");
            Assert.Equal(2, await CountNumericLimitEvidencePairAsync(nextModelEventId));

            _projectsHandler.AuthorizationCalls = 0;
            _projectsHandler.AfterAuthorizationRead = count =>
            {
                if (count == 2)
                    _projectsHandler.CurrentSelection = _projectsHandler.CurrentSelection with
                    {
                        Authorization = _projectsHandler.CurrentSelection.Authorization with
                        {
                            EffectiveAuthority = ImmutableArray<ProjectsAuthority>.Empty
                        }
                    };
            };
            await AssertNumericLimitNoSendRouteFailureAsync(
                usageOwner.Owner, recordRequest, StatusCodes.Status403Forbidden,
                "run_selection_permission_denied");
            _projectsHandler.AfterAuthorizationRead = null;
            _projectsHandler.CurrentSelection = _selection;
            Assert.Equal(2, await CountNumericLimitEvidencePairAsync(nextModelEventId));
        }
        var readback = await GrantStore().ReadNumericLimitDenialAsync(rootRegistration,
            new(rootRegistration.RuntimeInstanceId, rootRegistration.Revision,
                rootRegistration.Binding.ExecutionFence, nextModelEventId), default);
        Assert.Equal(modelDenial, readback.Receipt);
        Assert.Equal(companion, readback.NativeNoSend);
        Assert.Equal(originalBefore, await ReadNumericLimitDenialStorageAsync(nextModelEventId));
        Assert.Equal(2, await CountNumericLimitEvidencePairAsync(nextModelEventId));

        var toolRequest = Action(0, toolInvocation: true);
        var toolGrant = await IssueAsync(0, toolRequest);
        await GrantStore().RequireToolInvocationReservationAsync(_registrations[0], toolRequest, default);
        Assert.Equal(ExecutableActionGrantLookupStatus.Current,
            (await GrantStore().GetCurrentAsync(toolGrant)).Status);
        var deniedToolRequest = Action(0, toolInvocation: true);
        Assert.Equal("runtime_tool_call_limit_exhausted",
            (await Assert.ThrowsAsync<RuntimeAuthorizationException>(() =>
                IssueAsync(0, deniedToolRequest))).Code);
        var toolDenial = Assert.IsType<RuntimeNumericLimitDenialReceipt>(
            await ReadNumericLimitDenialAsync(deniedToolRequest.EventId));
        Assert.Equal(RuntimeNumericLimitKind.ToolCalls, toolDenial.LimitKind);
        Assert.Equal(1, toolDenial.AcceptedLimit);
        Assert.Equal(1, toolDenial.ObservedCount);
        Assert.Equal(toolDenial.SendStateBeforeHash, toolDenial.SendStateAfterHash);

        await using (var connection = await fixture.DataSource.OpenConnectionAsync())
        await using (var revision = new NpgsqlCommand($"""
            INSERT INTO "{_schema}".coordinator_decisions
                (project_id, run_id, session_id, request_id, decision_id,
                 actor_issuer, actor_subject, execution_fence, state_version,
                 action_kind, idempotency_key, command_hash, decision_state, decision)
            SELECT project_id, run_id, session_id, 'numeric-no-send-revision', @decision,
                   actor_issuer, actor_subject, execution_fence, state_version + 1,
                   action_kind, 'numeric-no-send-revision', command_hash, decision_state, decision
            FROM "{_schema}".coordinator_decisions
            WHERE project_id = @project AND run_id = @run AND session_id = @session
            ORDER BY state_version DESC LIMIT 1
            """, connection))
        {
            revision.Parameters.AddWithValue("project", _root.ProjectId);
            revision.Parameters.AddWithValue("run", _root.RunId);
            revision.Parameters.AddWithValue("session", _root.SessionId);
            revision.Parameters.AddWithValue("decision", Guid.NewGuid());
            Assert.Equal(1, await revision.ExecuteNonQueryAsync());
        }
        using (var usageOwner = CreateRuntimeUsageOwner(rootRegistration, sourceGrant))
            await AssertNumericLimitNoSendRouteFailureAsync(
                usageOwner.Owner, recordRequest, StatusCodes.Status409Conflict,
                "runtime_numeric_limit_native_no_send_conflict");
        Assert.Equal(originalBefore, await ReadNumericLimitDenialStorageAsync(nextModelEventId));
        Assert.Equal(2, await CountNumericLimitEvidencePairAsync(nextModelEventId));

        await using (var connection = await fixture.DataSource.OpenConnectionAsync())
        await using (var drop = new NpgsqlCommand(
            $"DROP TABLE \"{_schema}\".maf_root_model_turn_admissions", connection))
            await drop.ExecuteNonQueryAsync();
        var missingAdmissionEventId = Guid.NewGuid();
        var missingAdmissionStoreFailure = await Assert.ThrowsAsync<CoordinationException>(() =>
            IssueAsync(0, modelRequest with
            {
                EventId = missingAdmissionEventId,
                DispatchId = missingAdmissionEventId
            }));
        Assert.Equal("database_update_pending", missingAdmissionStoreFailure.Code);
        Assert.Equal(StatusCodes.Status503ServiceUnavailable, missingAdmissionStoreFailure.StatusCode);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CoordinatorRootAdmissionAndGrantLockRunBeforeSession(bool issueGrant)
    {
        // Hold the run row while cancellation waits on selection and grant admission waits for a shared lock; cancellation wins.
        var rootRequestContext = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(
            [
                new Claim("sub", _actor.Subject),
                new Claim("aud", _options.Audience), new Claim("aud", _options.ProjectsAudience),
                new Claim("project_id", _root.ProjectId), new Claim("run_id", _root.RunId),
                new Claim("scope", "api.read projects.orchestrator")
            ], "controlled-owner"))
        };
        rootRequestContext.Request.Headers.Authorization = _context.Request.Headers.Authorization;
        rootRequestContext.Request.Headers["X-Agentweaver-Tenant"] = _context.Request.Headers["X-Agentweaver-Tenant"];
        var rootContext = await CoordinationEndpoints.ReadRuntimeOwnerContextCoreAsync(
            _root.ProjectId, _root.RunId, _root.SessionId, rootRequestContext, _options, ProjectsClient(),
            new CoordinationOwnerStore(fixture.DataSource, _schema), _decisions, _runSelectionContexts,
            new PostgresMafCheckpointStore(fixture.DataSource, _schema, null), default,
            allowCoordinatorRoot: true);
        var rootBinding = _registrations[0].Binding with
        {
            SessionId = rootContext.SessionId,
            AgentId = rootContext.AgentId,
            WorkflowStepId = rootContext.WorkflowStepId,
            TurnId = rootContext.TurnId,
            AcceptedSelectionHash = rootContext.AcceptedSelectionHash,
            ExecutionFence = rootContext.ExecutionFence,
            ModelSelectionReference = rootContext.ModelSelectionReference,
            ModelCredentialReference = rootContext.ModelCredentialReference,
            ModelSourceMode = rootContext.ModelSourceMode,
            ReasoningEffort = rootContext.ReasoningEffort,
            ModelConnectionId = rootContext.ModelConnectionId,
            ModelConnectionScope = rootContext.ModelConnectionScope,
            MaxModelTurns = rootContext.MaxModelTurns,
            MaxToolCalls = rootContext.MaxToolCalls
        };
        await RegisterSourceAsync(0, rootBinding, bindDispatchIntent: false);

        var eventId = Guid.NewGuid();
        const string generationPrompt = "Generate an unconfirmed casting proposal.";
        var promptHash = RuntimeContractValidation.Hash(Encoding.UTF8.GetBytes(generationPrompt));
        var rootGrantStore = GrantStore();
        if (issueGrant)
        {
            await rootGrantStore.AdmitCoordinatorRootModelTurnAsync(
                rootRequestContext, _registrations[0], eventId, promptHash,
                rootContext.DecisionStateVersion, default);
        }

        await using var blocker = await fixture.DataSource.OpenConnectionAsync();
        await using var observer = await fixture.DataSource.OpenConnectionAsync();
        await using var blockerTransaction = await blocker.BeginTransactionAsync();
        await using (var lockRun = new NpgsqlCommand($"""
            SELECT run_id FROM "{_schema}".accepted_runs
            WHERE project_id = @project AND run_id = @run
            FOR UPDATE
            """, blocker, blockerTransaction))
        {
            lockRun.Parameters.AddWithValue("project", _root.ProjectId);
            lockRun.Parameters.AddWithValue("run", _root.RunId);
            Assert.Equal(_root.RunId, await lockRun.ExecuteScalarAsync());
        }

        var cancellationSelection = _selection with
        {
            Authorization = _selection.Authorization with
            {
                BoundProjectId = null,
                BoundRunId = null,
                EffectiveAuthority =
                [
                    new("project", _root.ProjectId, [new("cancelRun", 1)])
                ]
            }
        };
        var cancellationOwner = new CoordinationOwnerStore(
            fixture.DataSource, _schema, decisionStore: _decisions);
        var cancellation = cancellationOwner.CancelProjectRunAsync(
            _actor, cancellationSelection, "root-lock-order", new("Concurrent test."),
            static _ => Task.CompletedTask, default);
        await WaitUntilBlockedAsync(observer, blocker.ProcessID, "SELECT accepted_selection_hash");

        Task operation = issueGrant
            ? IssueAsync(0, new RuntimeActionRequest(
                1, _registrations[0].RuntimeInstanceId, _registrations[0].Revision,
                rootContext.ExecutionFence, eventId, "model.turn", promptHash)
            {
                DispatchId = eventId
            })
            : rootGrantStore.AdmitCoordinatorRootModelTurnAsync(
                rootRequestContext, _registrations[0], eventId, promptHash,
                rootContext.DecisionStateVersion, default);
        await WaitUntilBlockedAsync(observer, -1, "accepted_runs%FOR SHARE");
        await blockerTransaction.CommitAsync();

        var cancelled = await cancellation;
        Assert.Equal("cancelled", cancelled.State);
        Assert.False(cancelled.AlreadyTerminal);
        var rejected = await Assert.ThrowsAsync<RuntimeAuthorizationException>(() => operation);
        Assert.Equal("runtime_action_owner_unavailable", rejected.Code);
    }

    [Fact]
    public async Task PositiveHardCreditGrantRequiresPreparedDispatchWithoutAModelTurnLimit()
    {
        await RegisterPositiveHardCreditAsync(0);
        Assert.Null(_registrations[0].Binding.MaxModelTurns);
        var request = ModelAction(0, dispatchId: null);

        Assert.Equal("runtime_model_turn_admission_required",
            (await Assert.ThrowsAsync<RuntimeAuthorizationException>(() => IssueAsync(0, request))).Code);
        Assert.Equal(0, await CountRuntimeGrantsAsync());

        Assert.Null(await PrepareAsync(0, PricedSnapshot(0, 0m, 0)));
        await IssueAsync(0, request with { DispatchId = _intents[0].MessageId });
        Assert.Equal(1, await CountRuntimeGrantsAsync());
        Assert.Equal("runtime_model_turn_admission_required",
            (await Assert.ThrowsAsync<RuntimeAuthorizationException>(() =>
                IssueAsync(0, request with { EventId = Guid.NewGuid(), DispatchId = Guid.NewGuid() }))).Code);
        Assert.Equal(1, await CountRuntimeGrantsAsync());
    }

    [Theory]
    [InlineData(5)]
    [InlineData(6)]
    public async Task ObservedWholeRunCreditFloorDeniesPrepareAtOrAboveHardLimit(int observedCredits)
    {
        await RegisterPositiveHardCreditAsync(0);

        var denial = Assert.IsType<RuntimeNativeCreditDenialReceipt>(
            await PrepareAsync(0, PricedSnapshot(0, observedCredits, 1)));
        Assert.Equal(RuntimeCreditLimitDenialStage.Preparation, denial.Stage);
        Assert.Equal(5m, denial.HardCreditLimit);
        Assert.Equal(observedCredits, denial.ObservedCredits);
        Assert.Equal("absent", denial.DispatchStateBefore);
        Assert.Equal("absent", denial.DispatchStateAfter);
        Assert.Equal(0, await CountAsync("maf_execution_dispatches"));
        var guard = await ReadCreditGuardAsync();
        Assert.Equal(observedCredits, guard.Floor);
        Assert.Equal(1, guard.LedgerEventCount);
        Assert.True(guard.HardCapExhausted);
        Assert.NotNull(await PrepareAsync(0, PricedSnapshot(0, observedCredits, 1)));
        Assert.Equal(0, await CountAsync("maf_execution_dispatches"));
    }

    [Fact]
    public async Task CreditGuardReadReturnsCurrentOwnerStateWithoutChangingIt()
    {
        await RegisterSourceAsync(0, _registrations[0].Binding with
        {
            CopilotSoftCreditLimit = 3m,
            CopilotHardCreditLimit = 5m,
            ObservationEndpoint = new("https://runtime.test/internal/runtime/observations")
        });
        await AdvanceNativeCheckpointAsync($"credit-guard-read-{Guid.NewGuid():N}", _checkpoint.State with
        {
            Revision = _checkpoint.State.Revision + 1,
            PendingDispatches = _intents.ToImmutableDictionary(intent => intent.AssociationId)
        });
        Assert.IsType<RuntimeNativeCreditDenialReceipt>(
            await PrepareAsync(0, PricedSnapshot(0, 5m, 1)));
        var guardBefore = await ReadCreditGuardAsync();
        var warningCountBefore = await CountSoftCreditWarningsAsync();
        Assert.Equal(1, warningCountBefore);

        var registration = _registrations[0];
        var grant = _grants[0];
        var intent = RuntimeCreditGuardObservationContract.CreateIntent(registration, _root.SessionId);
        using var rig = CreateRuntimeUsageOwner(registration, grant);
        var snapshot = await rig.Owner.ReadCreditGuardAsync(
            rig.Context, new(SourceProof(grant), intent), CancellationToken.None);

        Assert.Equal(intent, snapshot.Intent);
        Assert.Equal(RuntimeContractValidation.RegistrationHash(registration), snapshot.RegistrationHash);
        Assert.Equal("AIC", snapshot.CostUnit);
        Assert.Equal("root-run", snapshot.CostScope);
        Assert.Equal(5m, snapshot.CopilotAicFloor);
        Assert.Equal(1, snapshot.AccountedThroughLedgerEventCount);
        Assert.True(snapshot.SoftWarningEmitted);
        Assert.True(snapshot.HardCapExhausted);
        RuntimeCreditGuardObservationContract.ValidateSnapshot(snapshot, registration, intent);

        var wrongRoot = await Assert.ThrowsAsync<RuntimeAuthorizationException>(() =>
            rig.Owner.ReadCreditGuardAsync(
                rig.Context, new(SourceProof(grant), intent with { RootSessionId = "other-root" }),
                CancellationToken.None));
        Assert.Equal("runtime_credit_guard_intent_conflict", wrongRoot.Code);
        Assert.Equal(guardBefore, await ReadCreditGuardAsync());
        Assert.Equal(warningCountBefore, await CountSoftCreditWarningsAsync());
    }

    [Fact]
    public async Task PrepareRejectsExistingDispatchWithMismatchedCheckpointBeforeCreditDenial()
    {
        await RegisterPositiveHardCreditAsync(0);
        Assert.Null(await PrepareAsync(0, PricedSnapshot(0, 4m, 1)));
        var dispatchId = _intents[0].MessageId;
        var guardBefore = await ReadCreditGuardAsync();
        var dispatchBefore = await ReadDispatchBindingAsync(dispatchId);
        await AdvanceNativeCheckpointAsync("retry-native-prepare", _checkpoint.State with
        {
            Revision = _checkpoint.State.Revision + 1
        });
        Assert.NotEqual(dispatchBefore.CheckpointId, _checkpoint.Info.CheckpointId);
        var failure = await Assert.ThrowsAsync<RuntimeAuthorizationException>(() =>
            PrepareAsync(0, PricedSnapshot(0, 5m, 2)));

        Assert.Equal("runtime_native_turn_conflict", failure.Code);
        Assert.Equal(guardBefore, await ReadCreditGuardAsync());
        Assert.Equal(dispatchBefore, await ReadDispatchBindingAsync(dispatchId));
        Assert.Null(await ReadCreditDenialAsync(
            0, dispatchId, RuntimeCreditLimitDenialStage.Preparation));
    }

    [Fact]
    public async Task ObservedSoftCreditBoundaryEmitsOneWarningAndLaterTotalsStillAdvanceTheFloor()
    {
        await RegisterPositiveHardCreditAsync(0, softLimit: 3m);
        await RegisterPositiveHardCreditAsync(1, softLimit: 3m);

        var atBoundary = PricedSnapshot(0, 3m, 1);
        var prepared = await Task.WhenAll(
            PrepareAsync(0, atBoundary),
            PrepareAsync(1, PricedSnapshot(1, 3m, 1)));

        Assert.All(prepared, denial => Assert.Null(denial));
        Assert.Equal(1, await CountSoftCreditWarningsAsync());
        var boundaryGuard = await ReadCreditGuardAsync();
        Assert.Equal(3m, boundaryGuard.Floor);
        Assert.Equal(1, boundaryGuard.LedgerEventCount);
        Assert.False(boundaryGuard.HardCapExhausted);

        Assert.Null(await PrepareAsync(0, atBoundary));
        Assert.Equal(1, await CountSoftCreditWarningsAsync());

        Assert.Null(await PrepareAsync(1, PricedSnapshot(1, 4m, 2)));
        var laterGuard = await ReadCreditGuardAsync();
        Assert.Equal(4m, laterGuard.Floor);
        Assert.Equal(2, laterGuard.LedgerEventCount);
        Assert.False(laterGuard.HardCapExhausted);
        Assert.True(laterGuard.OwnerRevision > boundaryGuard.OwnerRevision);
        Assert.Equal(1, await CountSoftCreditWarningsAsync());
    }

    [Fact]
    public async Task BeginRechecksCreditFloorAndLeavesDeniedIntentPrepared()
    {
        await RegisterPositiveHardCreditAsync(0);
        Assert.Null(await PrepareAsync(0, PricedSnapshot(0, 4m, 1)));

        var begin = await BeginAsync(0, PricedSnapshot(0, 5m, 2));
        Assert.Null(begin.Admission);
        var denial = Assert.IsType<RuntimeNativeCreditDenialReceipt>(begin.Denial);
        Assert.Equal(RuntimeCreditLimitDenialStage.NativeTurnBegin, denial.Stage);
        Assert.Equal("prepared", denial.DispatchStateBefore);
        Assert.Equal(denial.DispatchStateBefore, denial.DispatchStateAfter);
        Assert.Equal(denial.DispatchRevisionBefore, denial.DispatchRevisionAfter);
        Assert.Equal("prepared", await ReadDispatchStateAsync(_intents[0].MessageId));
        Assert.Equal(0, await NativeDispatchCountAsync("sending"));
        var guard = await ReadCreditGuardAsync();
        Assert.Equal(5m, guard.Floor);
        Assert.Equal(2, guard.LedgerEventCount);
        Assert.True(guard.HardCapExhausted);
    }

    [Fact]
    public async Task ConcurrentCreditBoundChildrenCannotBothBegin()
    {
        await RegisterPositiveHardCreditAsync(0);
        await RegisterPositiveHardCreditAsync(1);
        var belowLimit = PricedSnapshot(0, 0m, 0);
        Assert.Null(await PrepareAsync(0, belowLimit));
        Assert.Null(await PrepareAsync(1, PricedSnapshot(1, 0m, 0)));

        var admissions = await Task.WhenAll(
            TryReserveAsync(async () => (await BeginAsync(0, belowLimit)).Admission is not null,
                "runtime_native_accounting_pending"),
            TryReserveAsync(async () =>
                (await BeginAsync(1, PricedSnapshot(1, 0m, 0))).Admission is not null,
                "runtime_native_accounting_pending"));

        Assert.Single(admissions, admitted => admitted);
        Assert.Single(admissions, admitted => !admitted);
        Assert.Equal(1, await NativeDispatchCountAsync("sending"));
    }

    [Theory]
    [InlineData("sending")]
    [InlineData("terminal_pending_accounting")]
    [InlineData("indeterminate")]
    public async Task CreditBoundBeginBlocksWhenAnotherChildIsSendingOrUncertain(string siblingState)
    {
        await RegisterPositiveHardCreditAsync(0);
        await RegisterPositiveHardCreditAsync(1);
        Assert.Null(await PrepareAsync(0, PricedSnapshot(0, 0m, 0)));
        Assert.Null(await PrepareAsync(1, PricedSnapshot(1, 0m, 0)));
        var first = Assert.IsType<RuntimeNativeTurnAdmissionReceipt>(
            (await BeginAsync(0, PricedSnapshot(0, 0m, 0))).Admission);
        if (siblingState != "sending")
            await SetDispatchStateAsync(first.MessageId, siblingState);

        Assert.Equal("runtime_native_accounting_pending",
            (await Assert.ThrowsAsync<RuntimeAuthorizationException>(() =>
                BeginAsync(1, PricedSnapshot(1, 0m, 0)))).Code);
        Assert.Equal("prepared", await ReadDispatchStateAsync(_intents[1].MessageId));
    }

    [Fact]
    public async Task LateWholeRunUsageBlocksTheNextPrepareWithoutRevokingAnAdmittedTurn()
    {
        await RegisterPositiveHardCreditAsync(0);
        await RegisterPositiveHardCreditAsync(1);
        Assert.Null(await PrepareAsync(0, PricedSnapshot(0, 4m, 1)));
        Assert.IsType<RuntimeNativeTurnAdmissionReceipt>(
            (await BeginAsync(0, PricedSnapshot(0, 4m, 1))).Admission);

        Assert.NotNull(await PrepareAsync(1, PricedSnapshot(1, 5m, 2)));
        Assert.Equal("sending", await ReadDispatchStateAsync(_intents[0].MessageId));
        Assert.Equal(1, await CountAsync("maf_execution_dispatches"));
        var guard = await ReadCreditGuardAsync();
        Assert.Equal(5m, guard.Floor);
        Assert.Equal(2, guard.LedgerEventCount);
        Assert.True(guard.HardCapExhausted);
    }

    [Fact]
    public async Task PositiveCreditDispatchEvidenceStaysPartialAndUnserialized()
    {
        await RegisterPositiveHardCreditAsync(0);
        Assert.Null(await PrepareAsync(0, PricedSnapshot(0, 1m, 1)));
        var admission = Assert.IsType<RuntimeNativeTurnAdmissionReceipt>(
            (await BeginAsync(0, PricedSnapshot(0, 1m, 1))).Admission);
        var observation = NativeObservation(admission, Guid.NewGuid()) with { UsageEventIds = [] };
        var recorded = await RecordNativeAsync(admission, observation);

        var evidence = await ReadDispatchEvidenceAsync(admission.MessageId);
        Assert.Equal("partial", evidence.ReportStatus);
        Assert.False(evidence.HardCapSerialized);
        Assert.Null(evidence.SourceCompletionManifestHash);
        Assert.Equal(recorded.CanonicalPayloadHash, evidence.ReportHash);
    }

    [Theory]
    [InlineData("partial")]
    [InlineData("source")]
    public async Task PartialOrForeignCostSnapshotCannotPrepareHardCappedDispatch(string fault)
    {
        await RegisterPositiveHardCreditAsync(0);
        var snapshot = fault switch
        {
            "partial" => PricedSnapshot(0, 1m, 1, isFullyPriced: false),
            "source" => PricedSnapshot(0, 1m, 1, sourceHash: new string('f', 64)),
            _ => throw new ArgumentOutOfRangeException(nameof(fault))
        };

        await Assert.ThrowsAsync<RuntimeAuthorizationException>(() => PrepareAsync(0, snapshot));
        Assert.Equal(0, await CountAsync("maf_execution_dispatches"));
    }

    [Theory]
    [InlineData("quote")]
    [InlineData("usage")]
    public async Task UnpricedCostEvidenceCannotPrepareHardCappedDispatch(string fault)
    {
        // Prepare must not create an outbox dispatch from a snapshot whose hard-cap cost is unknown.
        await RegisterPositiveHardCreditAsync(0);
        var snapshot = fault switch
        {
            "quote" => PricedSnapshot(0, 0m, 0, unpricedQuote: true),
            "usage" => PricedSnapshot(0, 0m, 1, unpricedEventCount: 1),
            _ => throw new ArgumentOutOfRangeException(nameof(fault))
        };

        var failure = await Assert.ThrowsAsync<RuntimeAuthorizationException>(() => PrepareAsync(0, snapshot));

        Assert.Equal("runtime_cost_budget_pricing_missing", failure.Code);
        Assert.Equal(0, await CountAsync("maf_execution_dispatches"));
    }

    [Fact]
    public async Task UnpricedCostEvidenceAtTurnBoundaryKeepsPreparedDispatchHeld()
    {
        // Reconcile again at native begin because pricing completeness can change after preparation.
        await RegisterPositiveHardCreditAsync(0);
        Assert.Null(await PrepareAsync(0, PricedSnapshot(0, 4m, 1)));

        var failure = await Assert.ThrowsAsync<RuntimeAuthorizationException>(() =>
            BeginAsync(0, PricedSnapshot(0, 0m, 0, unpricedQuote: true)));

        Assert.Equal("runtime_cost_budget_pricing_missing", failure.Code);
        Assert.Equal("prepared", await ReadDispatchStateAsync(_intents[0].MessageId));
        Assert.Equal(0, await NativeDispatchCountAsync("sending"));
    }

    [Fact]
    public async Task ChangedCostRateOrRevokedSourceGrantCannotBeginHardCappedDispatch()
    {
        await RegisterPositiveHardCreditAsync(0);
        Assert.Null(await PrepareAsync(0, PricedSnapshot(0, 1m, 1)));
        await Assert.ThrowsAsync<RuntimeAuthorizationException>(() =>
            BeginAsync(0, PricedSnapshot(0, 1m, 1, rateVersion: "2")));
        Assert.Equal("prepared", await ReadDispatchStateAsync(_intents[0].MessageId));

        await Assert.ThrowsAsync<RuntimeAuthorizationException>(() =>
            BeginAsync(0, PricedSnapshot(0, 1m, 1), _grants[0] with
            {
                State = RuntimeCredentialState.Revoked,
                Revision = _grants[0].Revision + 1
            }));
        Assert.Equal("prepared", await ReadDispatchStateAsync(_intents[0].MessageId));
    }

    [Fact]
    public async Task CreditFloorAndOccupiedDispatchSlotSurviveOwnerRestartAndReplay()
    {
        await RegisterPositiveHardCreditAsync(0);
        await RegisterPositiveHardCreditAsync(1);
        var belowLimit = PricedSnapshot(0, 4m, 1);
        Assert.Null(await PrepareAsync(0, belowLimit));
        Assert.Null(await PrepareAsync(1, PricedSnapshot(1, 4m, 1)));
        Assert.IsType<RuntimeNativeTurnAdmissionReceipt>((await BeginAsync(0, belowLimit)).Admission);
        var beforeReplay = await ReadCreditGuardAsync();

        Assert.Equal("runtime_native_turn_indeterminate",
            (await Assert.ThrowsAsync<RuntimeAuthorizationException>(() =>
                BeginAsync(0, belowLimit))).Code);
        Assert.Equal("runtime_native_accounting_pending",
            (await Assert.ThrowsAsync<RuntimeAuthorizationException>(() =>
                BeginAsync(1, PricedSnapshot(1, 4m, 1)))).Code);
        Assert.Equal(beforeReplay, await ReadCreditGuardAsync());
        Assert.Equal("sending", await ReadDispatchStateAsync(_intents[0].MessageId));
        Assert.Equal("prepared", await ReadDispatchStateAsync(_intents[1].MessageId));
    }

    [Fact]
    public async Task FixedCreditOutboxOwnerReplayAndReadRouteReturnStoredEvidenceWithoutWrites()
    {
        var binding = _registrations[0].Binding with
        {
            CopilotHardCreditLimit = 0m,
            ObservationEndpoint = new("https://runtime.test/internal/runtime/observations")
        };
        await RegisterSourceAsync(0, binding);
        var registration = _registrations[0];
        Assert.Equal(new Uri("https://runtime.test/internal/runtime/observations"),
            registration.Binding.ObservationEndpoint);
        var grant = _grants[0];
        var (proof, receipt, evidence) = FixedCreditEvidence(registration, grant, _sources[0]);
        using (var writeRig = CreateRuntimeUsageOwner(registration, grant))
        {
            Assert.Equal(receipt, await writeRig.Owner.RecordFixedCreditGuardAsync(
                writeRig.Context, new(proof, receipt), CancellationToken.None));
            Assert.Equal("hostPreQueue",
                await ReadFixedCreditGuardStageAsync(registration, receipt.RequestId));
            Assert.Equal(new RuntimeFixedCreditGuardSelectionResult(null, null),
                await SelectFixedCreditGuardRouteAsync(writeRig.Owner,
                    new(proof, registration.RuntimeInstanceId, registration.Revision,
                        registration.Binding.ExecutionFence)));
            var initialEvidenceRequest = new RuntimeFixedCreditNoSendEvidenceRequest(proof, receipt, evidence);
            Assert.Equal(evidence, await writeRig.Owner.RecordFixedCreditNoSendAsync(
                writeRig.Context, initialEvidenceRequest, CancellationToken.None));
        }

        Assert.Equal(1, await CountFixedCreditEventsAsync("orchestrator.runtime.fixed_credit_denial"));
        using var replayRig = CreateRuntimeUsageOwner(registration, grant);
        var replayedGuard = await replayRig.Owner.RecordFixedCreditGuardAsync(
            replayRig.Context, new(proof, receipt), CancellationToken.None);
        Assert.Equal(receipt, replayedGuard);
        Assert.Equal(1, await CountFixedCreditEventsAsync("orchestrator.runtime.fixed_credit_denial"));
        var evidenceRequest = new RuntimeFixedCreditNoSendEvidenceRequest(proof, receipt, evidence);
        Assert.Equal(evidence, await replayRig.Owner.RecordFixedCreditNoSendAsync(
            replayRig.Context, evidenceRequest, CancellationToken.None));
        Assert.Equal(1, await CountFixedCreditEventsAsync("orchestrator.runtime.fixed_credit_no_send"));

        var beforeRead = await ReadFixedCreditEventCountsAsync();
        var read = await ReadFixedCreditGuardRouteAsync(replayRig.Owner, proof,
            new(proof, registration.RuntimeInstanceId, registration.Revision,
                registration.Binding.ExecutionFence, receipt.Stage, receipt.RequestId, receipt.RequestHash));
        Assert.Equal(new RuntimeFixedCreditGuardReadResult(receipt, evidence), read);
        var selectionRequest = new RuntimeFixedCreditGuardSelectionRequest(
            proof, registration.RuntimeInstanceId, registration.Revision,
            registration.Binding.ExecutionFence);
        var selection = await SelectFixedCreditGuardRouteAsync(replayRig.Owner, selectionRequest);
        Assert.Equal(new RuntimeFixedCreditGuardSelectionResult(receipt, evidence), selection);
        Assert.Equal(beforeRead, await ReadFixedCreditEventCountsAsync());

        var rotatedGrant = grant with { Revision = grant.Revision + 1 };
        using var rotatedGrantRig = CreateRuntimeUsageOwner(registration, rotatedGrant);
        Assert.Equal(new RuntimeFixedCreditGuardSelectionResult(null, null),
            await SelectFixedCreditGuardRouteAsync(rotatedGrantRig.Owner,
                selectionRequest with { Authorization = SourceProof(rotatedGrant) }));

        var (_, secondReceipt, secondEvidence) = FixedCreditEvidence(registration, grant, _sources[0]);
        using var secondWriteRig = CreateRuntimeUsageOwner(registration, grant);
        Assert.Equal(secondReceipt, await secondWriteRig.Owner.RecordFixedCreditGuardAsync(
            secondWriteRig.Context, new(proof, secondReceipt), CancellationToken.None));
        Assert.Equal(secondEvidence, await secondWriteRig.Owner.RecordFixedCreditNoSendAsync(
            secondWriteRig.Context, new(proof, secondReceipt, secondEvidence), CancellationToken.None));
        Assert.Equal(new RuntimeFixedCreditGuardSelectionResult(null, null),
            await SelectFixedCreditGuardRouteAsync(secondWriteRig.Owner, selectionRequest));
    }

    [Fact]
    public async Task FixedCreditNoSendCommitsWorkflowGenerationProofAtomicallyAndRejectsGrantMismatch()
    {
        var binding = _registrations[0].Binding with
        {
            CopilotHardCreditLimit = 0m,
            ObservationEndpoint = new("https://runtime.test/internal/runtime/observations")
        };
        await RegisterSourceAsync(0, binding);
        var registration = _registrations[0];
        var grant = _grants[0];
        var jobStore = new WorkflowGenerationJobStore(fixture.DataSource, _schema);
        const string prompt = "Create a workflow.";
        var purposePrompt = WorkflowGenerationExecution.PurposeBoundPrompt(prompt);
        var promptHash = RuntimeContractValidation.Hash(System.Text.Encoding.UTF8.GetBytes(purposePrompt));
        var create = new WorkflowGenerationJobCreate(
            Guid.NewGuid(),
            Guid.NewGuid(),
            binding.ProjectId,
            binding.RunId,
            binding.SessionId,
            binding.TenantId,
            binding.ActorIssuer,
            binding.ActorId,
            "zero-credit-atomic-1",
            WorkflowGenerationJobStore.Hash("zero-credit-atomic-1"),
            purposePrompt,
            promptHash,
            1,
            binding.ProjectConfigurationRevision,
            binding.AcceptedSelectionHash,
            binding.ExecutionFence,
            registration.RuntimeInstanceId,
            registration.Revision,
            binding.ModelSelectionReference!);
        var job = (await jobStore.CreateOrGetAsync(create, CancellationToken.None)).Job;
        await jobStore.TryBeginExecutionAsync(binding.ProjectId, job.JobId, CancellationToken.None);
        Assert.True(await jobStore.MarkSendAdmittedAsync(binding.ProjectId, job.JobId, CancellationToken.None));

        var decisionId = Guid.NewGuid();
        await using (var connection = await fixture.DataSource.OpenConnectionAsync())
        await using (var cmd = new NpgsqlCommand($"""
            INSERT INTO "{_schema}".coordinator_decisions
                (project_id, run_id, session_id, request_id, decision_id, actor_issuer, actor_subject,
                 execution_fence, state_version, action_kind, idempotency_key, command_hash, decision_state, decision)
            VALUES (@project, @run, @session, 'wf-gen-decision', @decision, @issuer, @actor,
                    @fence, 1, 'proof', 'wf-gen-decision', repeat('a', 64), 'accepted', jsonb_build_object());
            INSERT INTO "{_schema}".maf_root_model_turn_admissions
                (project_id, run_id, root_session_id, request_id, actor_issuer, actor_id, tenant_id,
                 accepted_selection_hash, prompt_hash, execution_fence, decision_id, decision_state_version)
            VALUES (@project, @run, @session, @request, @issuer, @actor, @tenant,
                    @selection, @prompt, @fence, @decision, 1)
            """, connection))
        {
            cmd.Parameters.AddWithValue("project", binding.ProjectId);
            cmd.Parameters.AddWithValue("run", binding.RunId);
            cmd.Parameters.AddWithValue("session", binding.SessionId);
            cmd.Parameters.AddWithValue("request", job.NativeRequestId);
            cmd.Parameters.AddWithValue("decision", decisionId);
            cmd.Parameters.AddWithValue("issuer", binding.ActorIssuer);
            cmd.Parameters.AddWithValue("actor", binding.ActorId);
            cmd.Parameters.AddWithValue("tenant", binding.TenantId);
            cmd.Parameters.AddWithValue("selection", binding.AcceptedSelectionHash);
            cmd.Parameters.AddWithValue("prompt", promptHash);
            cmd.Parameters.AddWithValue("fence", binding.ExecutionFence);
            await cmd.ExecuteNonQueryAsync();
        }

        var (proof, _, _) = FixedCreditEvidence(registration, grant, _sources[0]);
        var requestHash = RuntimeFixedCreditGuardContract.HashHostRequest(
            "message", job.NativeRequestId, RuntimeContractValidation.NativeSessionId(binding),
            "user", [new RuntimeA2ATextPart("text", purposePrompt)],
            registration, RuntimeCredentialPurpose.Observe, AddressedMessageDeliveryMode.Immediate);
        var sourceReceipt = new RuntimeSdkSourceReceipt(
            registration.RuntimeInstanceId, registration.Revision, grant.GrantId, _sources[0],
            RuntimeUsageSourceReceiptContract.HashSource(registration, _sources[0]),
            DateTimeOffset.UtcNow);
        var receipt = RuntimeFixedCreditGuardContract.Seal(new RuntimeFixedCreditGuardReceipt(
            1, RuntimeFixedCreditGuardStage.HostPreQueue, RuntimeFixedCreditGuardCode.HardLimitZero,
            registration, RuntimeContractValidation.RegistrationHash(registration),
            job.NativeRequestId, requestHash, sourceReceipt.CanonicalPayloadHash,
            grant.GrantId, grant.Revision, DateTimeOffset.UtcNow, string.Empty));
        var cursorHash = new string('c', 64);
        var evidence = RuntimeFixedCreditGuardContract.Seal(new RuntimeFixedCreditNoSendReceipt(
            1, registration.RuntimeInstanceId, registration.Revision, binding.ExecutionFence,
            job.NativeRequestId, RuntimeFixedCreditGuardStage.HostPreQueue, receipt.CanonicalPayloadHash,
            receipt.RegistrationHash, sourceReceipt.CanonicalPayloadHash, grant.GrantId, grant.Revision,
            RuntimeContractValidation.Hash(System.Text.Encoding.UTF8.GetBytes(_sources[0].SdkSessionId)),
            cursorHash, cursorHash, 0, true, DateTimeOffset.UtcNow, string.Empty));

        // Grant rotation: a mismatched grant at write time must be rejected.
        var rotatedGrant = grant with { Revision = grant.Revision + 1 };
        using (var rotatedRig = CreateRuntimeUsageOwner(registration, rotatedGrant))
        {
            await Assert.ThrowsAsync<RuntimeAuthorizationException>(() =>
                rotatedRig.Owner.RecordFixedCreditGuardAsync(
                    rotatedRig.Context, new(SourceProof(rotatedGrant), receipt), CancellationToken.None));
        }

        using (var writeRig = CreateRuntimeUsageOwner(registration, grant))
        {
            Assert.Equal(receipt, await writeRig.Owner.RecordFixedCreditGuardAsync(
                writeRig.Context, new(proof, receipt), CancellationToken.None));
            Assert.Equal(evidence, await writeRig.Owner.RecordFixedCreditNoSendAsync(
                writeRig.Context, new(proof, receipt, evidence), CancellationToken.None));
        }

        Assert.Equal(1, await CountFixedCreditEventsAsync("orchestrator.workflow_generation.fixed_credit_no_send"));
        var status = await jobStore.ReadZeroCreditNoSendStatusAsync(job, CancellationToken.None);
        Assert.NotNull(status);
        Assert.Equal(job.NativeRequestId, status!.NativeRequestId);
        Assert.Equal(evidence.CanonicalPayloadHash, status.ReceiptSha256);

        // Exact replay returns stored evidence without duplicating the job proof.
        using (var replayRig = CreateRuntimeUsageOwner(registration, grant))
        {
            Assert.Equal(evidence, await replayRig.Owner.RecordFixedCreditNoSendAsync(
                replayRig.Context, new(proof, receipt, evidence), CancellationToken.None));
        }
        Assert.Equal(1, await CountFixedCreditEventsAsync("orchestrator.workflow_generation.fixed_credit_no_send"));
    }

    [Fact]
    public async Task FixedCreditNoSendIgnoresMissingOrMismatchedAdmissionAndRollsBackOnConflict()
    {
        var binding = _registrations[0].Binding with
        {
            CopilotHardCreditLimit = 0m,
            ObservationEndpoint = new("https://runtime.test/internal/runtime/observations")
        };
        await RegisterSourceAsync(0, binding);
        var registration = _registrations[0];
        var grant = _grants[0];
        var jobStore = new WorkflowGenerationJobStore(fixture.DataSource, _schema);
        const string prompt = "Create a workflow.";
        var purposePrompt = WorkflowGenerationExecution.PurposeBoundPrompt(prompt);
        var promptHash = RuntimeContractValidation.Hash(System.Text.Encoding.UTF8.GetBytes(purposePrompt));

        // 1. Job without maf_root_model_turn_admissions: ordinary fixed-credit handling succeeds, 0 job proofs written.
        var missingAdmissionJob = (await jobStore.CreateOrGetAsync(new WorkflowGenerationJobCreate(
            Guid.NewGuid(), Guid.NewGuid(), binding.ProjectId, binding.RunId, binding.SessionId,
            binding.TenantId, binding.ActorIssuer, binding.ActorId, "missing-admission",
            WorkflowGenerationJobStore.Hash("missing-admission"), purposePrompt, promptHash,
            1, binding.ProjectConfigurationRevision, binding.AcceptedSelectionHash,
            binding.ExecutionFence, registration.RuntimeInstanceId, registration.Revision,
            binding.ModelSelectionReference!), CancellationToken.None)).Job;
        await jobStore.TryBeginExecutionAsync(binding.ProjectId, missingAdmissionJob.JobId, CancellationToken.None);
        Assert.True(await jobStore.MarkSendAdmittedAsync(binding.ProjectId, missingAdmissionJob.JobId, CancellationToken.None));

        var sourceReceipt = new RuntimeSdkSourceReceipt(
            registration.RuntimeInstanceId, registration.Revision, grant.GrantId, _sources[0],
            RuntimeUsageSourceReceiptContract.HashSource(registration, _sources[0]), DateTimeOffset.UtcNow);
        var (proof, _, _) = FixedCreditEvidence(registration, grant, _sources[0]);
        var missingAdmissionRequestHash = RuntimeFixedCreditGuardContract.HashHostRequest(
            "message", missingAdmissionJob.NativeRequestId, RuntimeContractValidation.NativeSessionId(binding),
            "user", [new RuntimeA2ATextPart("text", purposePrompt)],
            registration, RuntimeCredentialPurpose.Observe, AddressedMessageDeliveryMode.Immediate);
        var missingAdmissionGuard = RuntimeFixedCreditGuardContract.Seal(new RuntimeFixedCreditGuardReceipt(
            1, RuntimeFixedCreditGuardStage.HostPreQueue, RuntimeFixedCreditGuardCode.HardLimitZero,
            registration, RuntimeContractValidation.RegistrationHash(registration),
            missingAdmissionJob.NativeRequestId, missingAdmissionRequestHash, sourceReceipt.CanonicalPayloadHash,
            grant.GrantId, grant.Revision, DateTimeOffset.UtcNow, string.Empty));
        var cursorHash = new string('c', 64);
        var missingAdmissionEvidence = RuntimeFixedCreditGuardContract.Seal(new RuntimeFixedCreditNoSendReceipt(
            1, registration.RuntimeInstanceId, registration.Revision, binding.ExecutionFence,
            missingAdmissionJob.NativeRequestId, RuntimeFixedCreditGuardStage.HostPreQueue,
            missingAdmissionGuard.CanonicalPayloadHash, missingAdmissionGuard.RegistrationHash,
            sourceReceipt.CanonicalPayloadHash, grant.GrantId, grant.Revision,
            RuntimeContractValidation.Hash(System.Text.Encoding.UTF8.GetBytes(_sources[0].SdkSessionId)),
            cursorHash, cursorHash, 0, true, DateTimeOffset.UtcNow, string.Empty));

        using (var writeRig = CreateRuntimeUsageOwner(registration, grant))
        {
            await writeRig.Owner.RecordFixedCreditGuardAsync(
                writeRig.Context, new(proof, missingAdmissionGuard), CancellationToken.None);
            // Guard alone writes 0 job proofs.
            Assert.Equal(0, await CountFixedCreditEventsAsync("orchestrator.workflow_generation.fixed_credit_no_send"));
            await writeRig.Owner.RecordFixedCreditNoSendAsync(
                writeRig.Context, new(proof, missingAdmissionGuard, missingAdmissionEvidence), CancellationToken.None);
        }
        Assert.Equal(1, await CountFixedCreditEventsAsync("orchestrator.runtime.fixed_credit_no_send"));
        Assert.Equal(0, await CountFixedCreditEventsAsync("orchestrator.workflow_generation.fixed_credit_no_send"));

        // 2. Wrong requestHash even with matching admission: ordinary fixed-credit handling succeeds, 0 job proofs written.
        var wrongHashJob = (await jobStore.CreateOrGetAsync(new WorkflowGenerationJobCreate(
            Guid.NewGuid(), Guid.NewGuid(), binding.ProjectId, binding.RunId, binding.SessionId,
            binding.TenantId, binding.ActorIssuer, binding.ActorId, "wrong-hash",
            WorkflowGenerationJobStore.Hash("wrong-hash"), purposePrompt, promptHash,
            1, binding.ProjectConfigurationRevision, binding.AcceptedSelectionHash,
            binding.ExecutionFence, registration.RuntimeInstanceId, registration.Revision,
            binding.ModelSelectionReference!), CancellationToken.None)).Job;
        await jobStore.TryBeginExecutionAsync(binding.ProjectId, wrongHashJob.JobId, CancellationToken.None);
        Assert.True(await jobStore.MarkSendAdmittedAsync(binding.ProjectId, wrongHashJob.JobId, CancellationToken.None));
        var decisionId = Guid.NewGuid();
        await using (var connection = await fixture.DataSource.OpenConnectionAsync())
        await using (var cmd = new NpgsqlCommand($"""
            INSERT INTO "{_schema}".coordinator_decisions
                (project_id, run_id, session_id, request_id, decision_id, actor_issuer, actor_subject,
                 execution_fence, state_version, action_kind, idempotency_key, command_hash, decision_state, decision)
            VALUES (@project, @run, @session, 'wf-gen-wrong-hash', @decision, @issuer, @actor,
                    @fence, 1, 'proof', 'wf-gen-wrong-hash', repeat('a', 64), 'accepted', jsonb_build_object());
            INSERT INTO "{_schema}".maf_root_model_turn_admissions
                (project_id, run_id, root_session_id, request_id, actor_issuer, actor_id, tenant_id,
                 accepted_selection_hash, prompt_hash, execution_fence, decision_id, decision_state_version)
            VALUES (@project, @run, @session, @request, @issuer, @actor, @tenant,
                    @selection, @prompt, @fence, @decision, 1)
            """, connection))
        {
            cmd.Parameters.AddWithValue("project", binding.ProjectId);
            cmd.Parameters.AddWithValue("run", binding.RunId);
            cmd.Parameters.AddWithValue("session", binding.SessionId);
            cmd.Parameters.AddWithValue("request", wrongHashJob.NativeRequestId);
            cmd.Parameters.AddWithValue("decision", decisionId);
            cmd.Parameters.AddWithValue("issuer", binding.ActorIssuer);
            cmd.Parameters.AddWithValue("actor", binding.ActorId);
            cmd.Parameters.AddWithValue("tenant", binding.TenantId);
            cmd.Parameters.AddWithValue("selection", binding.AcceptedSelectionHash);
            cmd.Parameters.AddWithValue("prompt", promptHash);
            cmd.Parameters.AddWithValue("fence", binding.ExecutionFence);
            await cmd.ExecuteNonQueryAsync();
        }

        var wrongRequestHash = new string('9', 64);
        var wrongHashGuard = RuntimeFixedCreditGuardContract.Seal(missingAdmissionGuard with
        {
            RequestId = wrongHashJob.NativeRequestId,
            RequestHash = wrongRequestHash,
            CanonicalPayloadHash = string.Empty
        });
        var wrongHashEvidence = RuntimeFixedCreditGuardContract.Seal(missingAdmissionEvidence with
        {
            RequestId = wrongHashJob.NativeRequestId,
            GuardReceiptHash = wrongHashGuard.CanonicalPayloadHash,
            CanonicalPayloadHash = string.Empty
        });
        using (var writeRig = CreateRuntimeUsageOwner(registration, grant))
        {
            await writeRig.Owner.RecordFixedCreditGuardAsync(
                writeRig.Context, new(proof, wrongHashGuard), CancellationToken.None);
            await writeRig.Owner.RecordFixedCreditNoSendAsync(
                writeRig.Context, new(proof, wrongHashGuard, wrongHashEvidence), CancellationToken.None);
        }
        Assert.Equal(2, await CountFixedCreditEventsAsync("orchestrator.runtime.fixed_credit_no_send"));
        Assert.Equal(0, await CountFixedCreditEventsAsync("orchestrator.workflow_generation.fixed_credit_no_send"));

        // 3. Conflicting job proof event for a distinct job rolls back the entire transaction so no_send is not committed either.
        var conflictJob = (await jobStore.CreateOrGetAsync(new WorkflowGenerationJobCreate(
            Guid.NewGuid(), Guid.NewGuid(), binding.ProjectId, binding.RunId, binding.SessionId,
            binding.TenantId, binding.ActorIssuer, binding.ActorId, "conflict-job",
            WorkflowGenerationJobStore.Hash("conflict-job"), purposePrompt, promptHash,
            1, binding.ProjectConfigurationRevision, binding.AcceptedSelectionHash,
            binding.ExecutionFence, registration.RuntimeInstanceId, registration.Revision,
            binding.ModelSelectionReference!), CancellationToken.None)).Job;
        await jobStore.TryBeginExecutionAsync(binding.ProjectId, conflictJob.JobId, CancellationToken.None);
        Assert.True(await jobStore.MarkSendAdmittedAsync(binding.ProjectId, conflictJob.JobId, CancellationToken.None));
        await using (var connection = await fixture.DataSource.OpenConnectionAsync())
        await using (var cmd = new NpgsqlCommand($"""
            INSERT INTO "{_schema}".maf_root_model_turn_admissions
                (project_id, run_id, root_session_id, request_id, actor_issuer, actor_id, tenant_id,
                 accepted_selection_hash, prompt_hash, execution_fence, decision_id, decision_state_version)
            VALUES (@project, @run, @session, @request, @issuer, @actor, @tenant,
                    @selection, @prompt, @fence, @decision, 1)
            """, connection))
        {
            cmd.Parameters.AddWithValue("project", binding.ProjectId);
            cmd.Parameters.AddWithValue("run", binding.RunId);
            cmd.Parameters.AddWithValue("session", binding.SessionId);
            cmd.Parameters.AddWithValue("request", conflictJob.NativeRequestId);
            cmd.Parameters.AddWithValue("decision", decisionId);
            cmd.Parameters.AddWithValue("issuer", binding.ActorIssuer);
            cmd.Parameters.AddWithValue("actor", binding.ActorId);
            cmd.Parameters.AddWithValue("tenant", binding.TenantId);
            cmd.Parameters.AddWithValue("selection", binding.AcceptedSelectionHash);
            cmd.Parameters.AddWithValue("prompt", promptHash);
            cmd.Parameters.AddWithValue("fence", binding.ExecutionFence);
            await cmd.ExecuteNonQueryAsync();
        }

        var conflictEventId = WorkflowGenerationZeroCreditNoSendProof.EventId(
            conflictJob.JobId, conflictJob.NativeRequestId);
        var outbox = new Agentweaver.Persistence.Postgres.PostgresOutbox(fixture.DataSource, _schema);
        await using (var connection = await fixture.DataSource.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await outbox.EnqueueAsync(connection, transaction, new Agentweaver.Persistence.Postgres.OutboxEvent(
                conflictEventId,
                WorkflowGenerationZeroCreditNoSendProof.StreamId(binding.ProjectId, binding.RunId),
                $"workflow-generation-fixed-credit-no-send/{conflictEventId:D}",
                "orchestrator.workflow_generation.fixed_credit_no_send",
                1,
                JsonSerializer.SerializeToElement(new { conflicting = true }),
                DateTimeOffset.UtcNow));
            await transaction.CommitAsync();
        }
        var exactRequestHash = RuntimeFixedCreditGuardContract.HashHostRequest(
            "message", conflictJob.NativeRequestId, RuntimeContractValidation.NativeSessionId(binding),
            "user", [new RuntimeA2ATextPart("text", purposePrompt)],
            registration, RuntimeCredentialPurpose.Observe, AddressedMessageDeliveryMode.Immediate);
        var conflictGuard = RuntimeFixedCreditGuardContract.Seal(missingAdmissionGuard with
        {
            RequestId = conflictJob.NativeRequestId,
            RequestHash = exactRequestHash,
            CanonicalPayloadHash = string.Empty
        });
        var conflictEvidence = RuntimeFixedCreditGuardContract.Seal(missingAdmissionEvidence with
        {
            RequestId = conflictJob.NativeRequestId,
            GuardReceiptHash = conflictGuard.CanonicalPayloadHash,
            CanonicalPayloadHash = string.Empty
        });
        using (var conflictRig = CreateRuntimeUsageOwner(registration, grant))
        {
            await conflictRig.Owner.RecordFixedCreditGuardAsync(
                conflictRig.Context, new(proof, conflictGuard), CancellationToken.None);
            var error = await Assert.ThrowsAsync<RuntimeAuthorizationException>(() =>
                conflictRig.Owner.RecordFixedCreditNoSendAsync(
                    conflictRig.Context, new(proof, conflictGuard, conflictEvidence), CancellationToken.None));
            Assert.Equal("runtime_fixed_credit_guard_conflict", error.Code);
        }
        // Transaction rolled back: fixed_credit_no_send count remains 2, and conflicting job proof was not replaced.
        Assert.Equal(2, await CountFixedCreditEventsAsync("orchestrator.runtime.fixed_credit_no_send"));
        Assert.Equal(1, await CountFixedCreditEventsAsync("orchestrator.workflow_generation.fixed_credit_no_send"));
    }

    [Fact]
    public async Task FixedCreditOwnerRejectsStaleEvidenceAfterRegistrationFenceRotation()
    {
        var binding = _registrations[0].Binding with
        {
            CopilotHardCreditLimit = 0m,
            ObservationEndpoint = new("https://runtime.test/internal/runtime/observations")
        };
        await RegisterSourceAsync(0, binding);
        var registration = _registrations[0];
        Assert.Equal(new Uri("https://runtime.test/internal/runtime/observations"),
            registration.Binding.ObservationEndpoint);
        var grant = _grants[0];
        var (proof, receipt, evidence) = FixedCreditEvidence(registration, grant, _sources[0]);
        using var staleRig = CreateRuntimeUsageOwner(registration, grant);
        Assert.Equal(receipt, await staleRig.Owner.RecordFixedCreditGuardAsync(
            staleRig.Context, new(proof, receipt), CancellationToken.None));

        var rotated = await new RuntimeRegistrationStore(fixture.DataSource, _schema, TimeProvider.System)
            .ReplaceAsync(registration, Guid.NewGuid(),
                registration.Binding with { ExecutionFence = registration.Binding.ExecutionFence + 1 },
                registration.ExpiresAt, CancellationToken.None);
        await RegisterCurrentSourceAsync(0, rotated);
        Assert.Equal(registration.Binding.ExecutionFence + 1, rotated.Binding.ExecutionFence);
        Assert.Equal(rotated, await new RuntimeRegistrationStore(fixture.DataSource, _schema, TimeProvider.System)
            .ReadAsync(rotated.RuntimeInstanceId, CancellationToken.None));

        var staleFailure = await Assert.ThrowsAsync<RuntimeAuthorizationException>(() =>
            staleRig.Owner.RecordFixedCreditNoSendAsync(staleRig.Context,
                new(proof, receipt, evidence), CancellationToken.None));
        Assert.Equal("runtime_registration_unavailable", staleFailure.Code);
        Assert.Equal(1, await CountFixedCreditEventsAsync("orchestrator.runtime.fixed_credit_denial"));
        Assert.Equal(0, await CountFixedCreditEventsAsync("orchestrator.runtime.fixed_credit_no_send"));

        using var currentRig = CreateRuntimeUsageOwner(rotated, _grants[0]);
        var currentProof = SourceProof(_grants[0]);
        Assert.Equal(new RuntimeFixedCreditGuardSelectionResult(null, null),
            await SelectFixedCreditGuardRouteAsync(currentRig.Owner,
                new(currentProof, rotated.RuntimeInstanceId, rotated.Revision,
                    rotated.Binding.ExecutionFence)));
        var missing = await Assert.ThrowsAsync<CoordinationException>(() =>
            currentRig.Owner.ReadFixedCreditGuardAsync(currentRig.Context,
                new(currentProof, rotated.RuntimeInstanceId, rotated.Revision,
                    rotated.Binding.ExecutionFence, receipt.Stage, receipt.RequestId, receipt.RequestHash),
                CancellationToken.None));
        Assert.Equal("runtime_fixed_credit_guard_unknown", missing.Code);
        Assert.Equal(0, await CountFixedCreditEventsAsync("orchestrator.runtime.fixed_credit_no_send"));
    }

    [Fact]
    public async Task PermissionCheckDoesNotDebitAndExactToolRetrySurvivesRestartAtTheCap()
    {
        var permission = Action(0, toolInvocation: false);
        await IssueAsync(0, permission);
        Assert.Equal(0, await CountToolReservationsAsync());
        var invocation = Action(0, toolInvocation: true);
        var issued = await IssueAsync(0, invocation);
        Assert.Equal(issued, await IssueAsync(0, invocation));
        await GrantStore().RequireToolInvocationReservationAsync(_registrations[0], invocation, default);
        Assert.Equal(1, await CountToolReservationsAsync());
        var binding = _registrations[0].Binding;
        Assert.Equal(
            $"coordination/{binding.ProjectId}/{binding.RunId}/runtime-tool-invocations",
            await ReadToolReservationStreamAsync(invocation.EventId));
        Assert.Equal("runtime_tool_call_limit_exhausted",
            (await Assert.ThrowsAsync<RuntimeAuthorizationException>(() =>
                IssueAsync(0, invocation with { EventId = Guid.NewGuid() }))).Code);
        Assert.Equal("runtime_tool_invocation_admission_required",
            (await Assert.ThrowsAsync<RuntimeAuthorizationException>(() =>
                GrantStore().RequireToolInvocationReservationAsync(
                    _registrations[0], Action(0, toolInvocation: true), default))).Code);
        Assert.Equal(1, await CountToolReservationsAsync());
        Assert.Equal(2, await CountRuntimeGrantsAsync());
    }

    [Fact]
    public async Task ConcurrentToolRuntimesReserveOnlyOneWholeRunInvocation()
    {
        async Task<bool> ReserveAsync(int index)
        {
            await IssueAsync(index, Action(index, toolInvocation: true));
            return true;
        }
        var admitted = await Task.WhenAll(
            TryReserveAsync(() => ReserveAsync(0), "runtime_tool_call_limit_exhausted"),
            TryReserveAsync(() => ReserveAsync(1), "runtime_tool_call_limit_exhausted"));
        Assert.Single(admitted, value => value);
        Assert.Equal(1, await CountToolReservationsAsync());
        Assert.Equal(1, await CountRuntimeGrantsAsync());
    }

    [Fact]
    public async Task ReusedToolEventCannotChangeItsInputOrBecomeAPermissionOnlyRequest()
    {
        var invocation = Action(0, toolInvocation: true);
        await IssueAsync(0, invocation);
        foreach (var changed in new[]
        {
            invocation with { InputHash = new string('b', 64) },
            invocation with { IsToolInvocation = false }
        })
            Assert.Equal("runtime_action_conflict",
                (await Assert.ThrowsAsync<RuntimeAuthorizationException>(() => IssueAsync(0, changed))).Code);
        Assert.Equal(1, await CountToolReservationsAsync());
    }

    [Theory]
    [InlineData("model")]
    [InlineData("tool")]
    public async Task WholeRunQuotaSurvivesOwnerRecoveryAndANewRuntimeUnderANewFence(string kind)
    {
        await using (var connection = await fixture.DataSource.OpenConnectionAsync())
        await using (var command = new NpgsqlCommand($"""
            INSERT INTO "{_schema}".coordinator_decisions
                (project_id, run_id, session_id, request_id, decision_id,
                 actor_issuer, actor_subject, execution_fence, state_version,
                 action_kind, idempotency_key, command_hash, decision_state, decision)
            SELECT project_id, run_id, session_id, 'numeric-revision-fixture', @decision,
                   actor_issuer, actor_subject, execution_fence, state_version + 1,
                   action_kind, 'numeric-revision-fixture', command_hash, decision_state,
                   jsonb_set(decision, ARRAY['envelope', 'workPlanRevisionAttempts'], '1'::jsonb)
            FROM "{_schema}".coordinator_decisions
            WHERE project_id = @project AND run_id = @run AND session_id = @session
            ORDER BY state_version DESC LIMIT 1
            """, connection))
        {
            command.Parameters.AddWithValue("project", _root.ProjectId);
            command.Parameters.AddWithValue("run", _root.RunId);
            command.Parameters.AddWithValue("session", _root.SessionId);
            command.Parameters.AddWithValue("decision", Guid.NewGuid());
            Assert.Equal(1, await command.ExecuteNonQueryAsync());
        }
        var revisionState = await _decisions.InitializeRootAsync(_actor, _root, _selection, default);
        Assert.Equal(1, revisionState.State.WorkPlanRevisionAttempts);
        await AdvanceNativeCheckpointAsync("numeric-revision-fixture-checkpoint", _checkpoint.State with
        {
            Revision = _checkpoint.State.Revision + 1,
            DecisionStateVersion = revisionState.StateVersion
        });
        if (kind == "model")
            Assert.Null(await PrepareAsync(0));
        else
            await IssueAsync(0, Action(0, toolInvocation: true));
        var coordination = new CoordinationOwnerStore(fixture.DataSource, _schema, TimeProvider.System, _decisions);
        var status = await coordination.ReadOwnerRunStatusAsync(_actor, _root.ProjectId, _root.RunId, default);
        var child = new SessionIdentity(_root.ProjectId, _root.RunId, _registrations[0].Binding.SessionId);
        var failed = await coordination.ReportRunFailureAsync(_actor, child,
            new(status.ExecutionFence, status.StateVersion, 1, "numeric-failure",
                OwnerRunFailureState.Indeterminate, "runtime_lost", "numeric-attempt"), default, _selection);
        Assert.Equal(1, (await _decisions.InitializeRootAsync(_actor, _root, _selection, default))
            .State.WorkPlanRevisionAttempts);
        var recovered = await coordination.RecoverRunExecutionAsync(_actor, _root.ProjectId, _root.RunId,
            new(failed.ExecutionFence, failed.RunStateVersion, "numeric-recovery",
                "operator_recovery", "numeric-recovery"), default, _selection);
        Assert.True(recovered.ExecutionFence > _registrations[1].Binding.ExecutionFence);
        await RegisterSourceAsync(1, _registrations[1].Binding with { ExecutionFence = recovered.ExecutionFence });
        await using (var connection = await fixture.DataSource.OpenConnectionAsync())
        await using (var command = new NpgsqlCommand(
            $"UPDATE \"{_schema}\".coordination_sessions SET turn_state = 'active' WHERE session_id = 'child-1'",
            connection))
            Assert.Equal(1, await command.ExecuteNonQueryAsync());
        var current = await _decisions.InitializeRootAsync(_actor, _root, _selection, default);
        Assert.Equal(1, current.State.WorkPlanRevisionAttempts);
        await WriteCheckpointAsync(recovered.ExecutionFence, current.StateVersion,
            "numeric-recovered-checkpoint", [_intents[1]]);
        if (kind == "model")
        {
            Assert.Equal("runtime_model_turn_limit_exhausted",
                (await Assert.ThrowsAsync<RuntimeAuthorizationException>(() => PrepareAsync(1))).Code);
            Assert.Equal(1, await CountAsync("maf_execution_dispatches"));
        }
        else
        {
            Assert.Equal("runtime_tool_call_limit_exhausted",
                (await Assert.ThrowsAsync<RuntimeAuthorizationException>(() =>
                    IssueAsync(1, Action(1, toolInvocation: true)))).Code);
            Assert.Equal(1, await CountToolReservationsAsync());
        }
    }

    private async Task RegisterSourceAsync(
        int index, RuntimeBinding binding, bool bindDispatchIntent = true)
    {
        var registration = await new RuntimeRegistrationStore(fixture.DataSource, _schema, TimeProvider.System)
            .RegisterAsync(binding, DateTimeOffset.UtcNow.AddHours(1), default);
        var grant = new RuntimeGrantReceipt(Guid.NewGuid(), registration.RuntimeInstanceId, registration.Revision,
            1, _actor.Issuer, RuntimeCredentialPurpose.Observe, binding.ObservationEndpoint,
            RuntimeCredentialState.Active, new string('a', 64), registration.ExpiresAt, DateTimeOffset.UtcNow);
        var source = new SdkSessionFacts(registration.RuntimeInstanceId,
            RuntimeContractValidation.NativeSessionId(binding), "1.0.18", "1.0.97", "model:selected",
            "gpt-6.1-sol", new string('c', 64), 1, "hosted-copilot", SdkMeterSources.CopilotNanoAiu,
            binding.AcceptedSelectionHash, registration.Revision);
        await RegisterCurrentSourceAsync(index, registration, grant, source);
        if (!bindDispatchIntent)
        {
            // Root-admission tests reuse a registration slot without changing its checkpointed child intent.
            return;
        }

        var prompt = $"Execute work item {index}.";
        var promptHash = RuntimeContractValidation.Hash(Encoding.UTF8.GetBytes(prompt));
        var intent = _intents[index];
        if (intent is null)
        {
            // The initial registration creates the immutable dispatch identity stored in the first checkpoint.
            intent = new MafExecutionDispatchIntent(
                $"item-{index}", binding.SessionId, Guid.NewGuid(), promptHash);
        }
        else if (!string.Equals(intent.ChildSessionId, binding.SessionId, StringComparison.Ordinal) ||
            !string.Equals(intent.PromptHash, promptHash, StringComparison.Ordinal))
        {
            // A registration refresh cannot retarget or rewrite a dispatch that may already have been sent.
            throw new InvalidOperationException(
                "A numeric-limit fixture cannot change a persisted dispatch intent.");
        }
        _intents[index] = intent;
        _messages[index] = new(new("message", intent.MessageId, source.SdkSessionId, "user",
            [new("text", prompt)], new(new(1, registration, grant.GrantId, grant.Revision,
                RuntimeCredentialPurpose.Observe), AddressedMessageDeliveryMode.Enqueue)));
    }

    private async Task RegisterCurrentSourceAsync(int index, RuntimeRegistration registration)
    {
        var binding = registration.Binding;
        var grant = new RuntimeGrantReceipt(Guid.NewGuid(), registration.RuntimeInstanceId, registration.Revision,
            1, _actor.Issuer, RuntimeCredentialPurpose.Observe, binding.ObservationEndpoint,
            RuntimeCredentialState.Active, new string('a', 64), registration.ExpiresAt, DateTimeOffset.UtcNow);
        var source = new SdkSessionFacts(registration.RuntimeInstanceId,
            RuntimeContractValidation.NativeSessionId(binding), "1.0.18", "1.0.97", "model:selected",
            "gpt-6.1-sol", new string('c', 64), 1, "hosted-copilot", SdkMeterSources.CopilotNanoAiu,
            binding.AcceptedSelectionHash, registration.Revision);
        await RegisterCurrentSourceAsync(index, registration, grant, source);
    }

    private async Task RegisterCurrentSourceAsync(
        int index, RuntimeRegistration registration, RuntimeGrantReceipt grant, SdkSessionFacts source)
    {
        var store = SourceStore();
        await store.ExecuteLockedAsync(registration.RuntimeInstanceId, async (connection, transaction, token) =>
        {
            var receipt = await store.RegisterWithinTransactionAsync(
                connection, transaction, registration, grant, source, token);
            await transaction.CommitAsync(token);
            return receipt;
        }, default);
        _registrations[index] = registration;
        _grants[index] = grant;
        _sources[index] = source;
    }

    [Fact]
    public async Task ConcurrentNativeReportsCannotReuseAnEventFromTheSameSdkSource()
    {
        var admissions = await PrepareNativeAccountingPairAsync();
        var eventId = Guid.NewGuid();
        var observations = admissions.Select(admission => NativeObservation(admission, eventId)).ToArray();
        var reported = await Task.WhenAll(Enumerable.Range(0, 2).Select(index =>
            TryReserveAsync(async () =>
            {
                await RecordNativeAsync(admissions[index], observations[index]);
                return true;
            }, "runtime_native_turn_usage_reused")));
        Assert.Single(reported, value => value);
        Assert.Equal(1, await NativeDispatchCountAsync("terminal_pending_accounting"));
    }

    [Fact]
    public async Task CompetingCompletionsRejectHistoricallyOverlappingNativeReportsUnderTheFinalOwnerLock()
    {
        var admissions = await PrepareNativeAccountingPairAsync();
        var eventId = Guid.NewGuid();
        var observations = admissions.Select(admission => NativeObservation(admission, eventId)).ToArray();
        var recorded = new[]
        {
            await RecordNativeAsync(admissions[0], observations[0]),
            new RuntimeNativeTurnRecordedReceipt(admissions[1], observations[1],
                RuntimeNativeTurnContract.ObservationHash(observations[1]), 3)
        };
        // Retain an overlapping row written before the cross-dispatch check existed.
        await using (var connection = await fixture.DataSource.OpenConnectionAsync())
        await using (var command = new NpgsqlCommand($"""
            UPDATE "{_schema}".maf_execution_dispatches
            SET dispatch_state = 'terminal_pending_accounting', source_report_status = 'partial',
                source_report_hash = @hash, source_report_json = @report, owner_revision = owner_revision + 1
            WHERE dispatch_id = @message AND dispatch_state = 'sending'
            """, connection))
        {
            command.Parameters.AddWithValue("hash", recorded[1].CanonicalPayloadHash);
            command.Parameters.AddWithValue("report", NpgsqlTypes.NpgsqlDbType.Jsonb,
                JsonSerializer.Serialize(observations[1], new JsonSerializerOptions(JsonSerializerDefaults.Web)));
            command.Parameters.AddWithValue("message", admissions[1].MessageId);
            Assert.Equal(1, await command.ExecuteNonQueryAsync());
        }
        var completed = await Task.WhenAll(recorded.Select(receipt =>
            TryReserveAsync(async () =>
            {
                await CompleteNativeAsync(receipt);
                return true;
            }, "runtime_native_turn_usage_reused")));
        Assert.All(completed, value => Assert.False(value));
        Assert.Equal(0, await NativeDispatchCountAsync("completed"));
        Assert.Equal(2, await NativeDispatchCountAsync("terminal_pending_accounting"));
    }

    [Fact]
    public async Task NativeCompletionRechecksTheCurrentCheckpointAfterAnUnlockedObservedSnapshotRead()
    {
        var admissions = await PrepareNativeAccountingPairAsync();
        var recorded = await RecordNativeAsync(admissions[0], NativeObservation(admissions[0], Guid.NewGuid()));
        var store = SourceStore();
        var read = await store.ExecuteLockedAsync(_registrations[0].RuntimeInstanceId,
            (connection, transaction, token) => store.ReadNativeTurnWithinTransactionAsync(
                connection, transaction, _registrations[0], recorded, token), default);
        Assert.Equal(recorded.CanonicalPayloadHash, read.CanonicalPayloadHash);
        await AdvanceNativeCheckpointAsync("after-observed-read", _checkpoint.State with
        {
            Revision = _checkpoint.State.Revision + 1
        });
        Assert.Equal("runtime_native_turn_checkpoint_stale",
            (await Assert.ThrowsAsync<RuntimeAuthorizationException>(() => CompleteNativeAsync(recorded))).Code);
        Assert.Equal(0, await NativeDispatchCountAsync("completed"));
    }

    [Fact]
    public async Task ConcurrentExactNativeCompletionsCommitOnceAndReplayTheSameOwnerRevision()
    {
        var admissions = await PrepareNativeAccountingPairAsync();
        var recorded = await RecordNativeAsync(admissions[0], NativeObservation(admissions[0], Guid.NewGuid()));
        var completions = await Task.WhenAll(CompleteNativeAsync(recorded), CompleteNativeAsync(recorded));
        Assert.All(completions, receipt => Assert.Equal(recorded.OwnerRevision + 1, receipt.OwnerRevision));
        Assert.Equal(1, await NativeDispatchCountAsync("completed"));
    }

    // Prepares two dispatches in one run and begins both. Optional spend budgets and an Events reader
    // let budget tests start from two admitted dispatches that each hold a reservation.
    private async Task<RuntimeNativeTurnAdmissionReceipt[]> PrepareNativeAccountingPairAsync(
        SpendBudgetAdmissionContext? spendBudgets = null,
        Func<UsageSpendEvidenceRequest, CancellationToken, Task<UsageSpendEvidence>>? readSpendEvidence = null)
    {
        await RegisterSourceAsync(0, _registrations[0].Binding with { MaxModelTurns = 2 });
        await PrepareSharedSourcePairAsync("native-accounting-pair");
        // Both preparations must succeed: no credit denial and no spend budget denial.
        Assert.Equal(new(null, null), await PrepareOutcomeAsync(0, null, spendBudgets, readSpendEvidence));
        Assert.Equal(new(null, null), await PrepareOutcomeAsync(1, null, spendBudgets, readSpendEvidence));
        return [Assert.IsType<RuntimeNativeTurnAdmissionReceipt>((await BeginAsync(0)).Admission),
            Assert.IsType<RuntimeNativeTurnAdmissionReceipt>((await BeginAsync(1)).Admission)];
    }

    private async Task PrepareSharedSourcePairAsync(string checkpointId)
    {
        var registration = _registrations[0];
        var grant = _grants[0];
        var source = _sources[0];
        var firstIntent = _intents[0];
        var firstMessage = _messages[0];

        // The numeric tests share one source, but keep the already-persisted item-1 intent unchanged.
        _registrations[1] = registration;
        _grants[1] = grant;
        _sources[1] = source;
        const string associationId = "item-1-same-source";
        var intent = _checkpoint.State.PendingDispatches.GetValueOrDefault(associationId)
            ?? new MafExecutionDispatchIntent(
                associationId, registration.Binding.SessionId, Guid.NewGuid(), firstIntent.PromptHash);
        if (!string.Equals(intent.ChildSessionId, registration.Binding.SessionId, StringComparison.Ordinal) ||
            !string.Equals(intent.PromptHash, firstIntent.PromptHash, StringComparison.Ordinal))
            throw new InvalidOperationException("The shared-source dispatch intent binding changed.");
        _intents[1] = intent;
        _messages[1] = firstMessage with
        {
            Message = firstMessage.Message with { MessageId = intent.MessageId }
        };

        // Add a distinct running association so the checkpoint transition remains immutable and retry-safe.
        var latest = _checkpoint.State;
        await AdvanceNativeCheckpointAsync(checkpointId, latest with
        {
            Revision = checked(latest.Revision + 1),
            Progress = latest.Progress with
            {
                WorkItems = latest.Progress.WorkItems.SetItem(
                    associationId, MafExecutionTaskStatus.Running)
            },
            PendingDispatches = latest.PendingDispatches.SetItem(associationId, intent)
        });
    }

    private async Task AdvanceNativeCheckpointAsync(string id, MafExecutionCheckpoint state)
    {
        var binding = new MafCheckpointBinding(_root, _actor, _registrations[0].Binding.ExecutionFence,
            MafExecutionCheckpointStore.CurrentSdkVersion, "model:selected", null,
            MafExecutionCheckpointContract.StoreName);
        _checkpoint = await new MafExecutionCheckpointStore(
            new PostgresMafCheckpointStore(fixture.DataSource, _schema, null), binding)
            .AppendAsync(id, _checkpoint.Info, state, default);
    }

    private static RuntimeNativeTurnObservation NativeObservation(
        RuntimeNativeTurnAdmissionReceipt admission, Guid usageEventId) =>
        new(admission.Source, Guid.NewGuid().ToString("D"), "controlled-native-turn", Guid.NewGuid(),
            Guid.NewGuid(), Guid.NewGuid(), DateTimeOffset.UtcNow.AddSeconds(-1),
            "controlled-cursor", new string('d', 64), null)
        { UsageEventIds = [usageEventId] };

    private Task<RuntimeNativeTurnRecordedReceipt> RecordNativeAsync(
        RuntimeNativeTurnAdmissionReceipt admission, RuntimeNativeTurnObservation observation)
    {
        var store = SourceStore();
        return store.ExecuteLockedAsync(admission.Registration.RuntimeInstanceId,
            async (connection, transaction, token) =>
            {
                var recorded = await store.RecordNativeTurnWithinTransactionAsync(
                    connection, transaction, admission.Registration, _grants[0],
                    new(null!, admission, observation), token);
                await transaction.CommitAsync(token);
                return recorded;
            }, default);
    }

    private Task<RuntimeNativeTurnAccountingReceipt> CompleteNativeAsync(RuntimeNativeTurnRecordedReceipt recorded)
    {
        var registration = recorded.Admission.Registration;
        var scope = registration.Binding;
        var reference = new RuntimeUsageCostReceiptReference(
            recorded.Observation.UsageEventIds[0], new(SdkUsageIdentity.Create(registration.RuntimeInstanceId,
                recorded.Admission.Source.SdkSessionId, recorded.Observation.UsageEventIds[0].ToString("D")),
                new(scope.TenantId, scope.ProjectId, scope.RunId, scope.SessionId, scope.AgentId)
                {
                    TurnId = scope.TurnId
                }, new string('e', 64), CostDisposition.Unpriced, null, null, "controlled-cost", null, null,
                DateTimeOffset.UnixEpoch));
        var request = new RuntimeNativeTurnAccountingRequest(null!, recorded, [reference]);
        // Unpriced usage stays in the Copilot totals even though its amount remains unknown.
        var amount = new UsageAmountTotal(SdkMeterSources.CopilotNanoAiu, "AIC", 0, 0, 1);
        var totals = new UsageRunTotals(scope.TenantId, scope.ProjectId, scope.RunId, 1, false,
            [new(scope.AgentId, 1, null, null, null, null, null, null, false, [amount])], [amount]);
        var snapshot = new RuntimeUsageCostSnapshotReceipt(1,
            RuntimeUsageSourceReceiptContract.HashSource(registration, recorded.Admission.Source),
            null, new(null, null, CostDisposition.Unpriced, null, "controlled-cost"),
            totals)
        {
            DispatchId = recorded.Admission.MessageId,
            RepresentedReceipts = [reference]
        };
        var store = SourceStore();
        return store.ExecuteLockedAsync(registration.RuntimeInstanceId, async (connection, transaction, token) =>
        {
            var receipt = await store.CompleteNativeTurnWithinTransactionAsync(
                connection, transaction, registration, _grants[0], request, snapshot, token);
            await transaction.CommitAsync(token);
            return receipt;
        }, default);
    }

    private async Task<long> NativeDispatchCountAsync(string state)
    {
        await using var connection = await fixture.DataSource.OpenConnectionAsync();
        await using var command = new NpgsqlCommand(
            $"SELECT count(*) FROM \"{_schema}\".maf_execution_dispatches WHERE dispatch_state = @state", connection);
        command.Parameters.AddWithValue("state", state);
        return (long)(await command.ExecuteScalarAsync())!;
    }

    private async Task<string?> ReadDispatchStateAsync(Guid dispatchId)
    {
        await using var connection = await fixture.DataSource.OpenConnectionAsync();
        await using var command = new NpgsqlCommand($"""
            SELECT dispatch_state FROM "{_schema}".maf_execution_dispatches
            WHERE project_id = @project AND run_id = @run AND dispatch_id = @dispatch
            """, connection);
        command.Parameters.AddWithValue("project", _root.ProjectId);
        command.Parameters.AddWithValue("run", _root.RunId);
        command.Parameters.AddWithValue("dispatch", dispatchId);
        return await command.ExecuteScalarAsync() as string;
    }

    private async Task<(string ReportStatus, bool HardCapSerialized, string? SourceCompletionManifestHash, string ReportHash)>
        ReadDispatchEvidenceAsync(Guid dispatchId)
    {
        await using var connection = await fixture.DataSource.OpenConnectionAsync();
        await using var command = new NpgsqlCommand($"""
            SELECT source_report_status, hard_cap_serialized, source_completion_manifest_hash, source_report_hash
            FROM "{_schema}".maf_execution_dispatches
            WHERE project_id = @project AND run_id = @run AND dispatch_id = @dispatch
            """, connection);
        command.Parameters.AddWithValue("project", _root.ProjectId);
        command.Parameters.AddWithValue("run", _root.RunId);
        command.Parameters.AddWithValue("dispatch", dispatchId);
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        return (reader.GetString(0), reader.GetBoolean(1),
            reader.IsDBNull(2) ? null : reader.GetString(2), reader.GetString(3));
    }

    private async Task<(decimal Floor, long LedgerEventCount, bool HardCapExhausted, long OwnerRevision)>
        ReadCreditGuardAsync()
    {
        await using var connection = await fixture.DataSource.OpenConnectionAsync();
        await using var command = new NpgsqlCommand($"""
            SELECT copilot_aic_floor, accounted_through_event_position, hard_cap_exhausted, owner_revision
            FROM "{_schema}".maf_execution_run_guards WHERE project_id = @project AND run_id = @run
            """, connection);
        command.Parameters.AddWithValue("project", _root.ProjectId);
        command.Parameters.AddWithValue("run", _root.RunId);
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        return (reader.GetDecimal(0), reader.GetInt64(1), reader.GetBoolean(2), reader.GetInt64(3));
    }

    private async Task<(string CheckpointId, long CheckpointRevision, long DecisionStateVersion,
        string State, long OwnerRevision)>
        ReadDispatchBindingAsync(Guid dispatchId)
    {
        await using var connection = await fixture.DataSource.OpenConnectionAsync();
        await using var command = new NpgsqlCommand($"""
            SELECT checkpoint_id, checkpoint_revision, decision_state_version, dispatch_state, owner_revision
            FROM "{_schema}".maf_execution_dispatches
            WHERE project_id = @project AND run_id = @run AND dispatch_id = @dispatch
            """, connection);
        command.Parameters.AddWithValue("project", _root.ProjectId);
        command.Parameters.AddWithValue("run", _root.RunId);
        command.Parameters.AddWithValue("dispatch", dispatchId);
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        return (reader.GetString(0), reader.GetInt64(1), reader.GetInt64(2),
            reader.GetString(3), reader.GetInt64(4));
    }

    private Task<RuntimeNativeCreditDenialReceipt?> ReadCreditDenialAsync(
        int index, Guid dispatchId, RuntimeCreditLimitDenialStage stage)
    {
        var registration = _registrations[index];
        var source = new RuntimeSdkSourceReceipt(
            registration.RuntimeInstanceId, registration.Revision, _grants[index].GrantId, _sources[index],
            RuntimeUsageSourceReceiptContract.HashSource(registration, _sources[index]), DateTimeOffset.UtcNow);
        var store = SourceStore();
        return store.ExecuteLockedAsync(registration.RuntimeInstanceId,
            async (connection, transaction, token) =>
            {
                var denial = await store.ReadNativeCreditDenialWithinTransactionAsync(
                    connection, transaction, registration, source, dispatchId, stage, token);
                await transaction.CommitAsync(token);
                return denial;
            }, default);
    }

    private async Task SetDispatchStateAsync(Guid dispatchId, string state)
    {
        await using var connection = await fixture.DataSource.OpenConnectionAsync();
        await using var command = new NpgsqlCommand($"""
            UPDATE "{_schema}".maf_execution_dispatches
            SET dispatch_state = @state, owner_revision = owner_revision + 1
            WHERE project_id = @project AND run_id = @run AND dispatch_id = @dispatch
            """, connection);
        command.Parameters.AddWithValue("state", state);
        command.Parameters.AddWithValue("project", _root.ProjectId);
        command.Parameters.AddWithValue("run", _root.RunId);
        command.Parameters.AddWithValue("dispatch", dispatchId);
        Assert.Equal(1, await command.ExecuteNonQueryAsync());
    }

    private async Task WriteCheckpointAsync(
        long fence, long decisionVersion, string checkpointId, MafExecutionDispatchIntent[] intents)
    {
        var state = new MafExecutionCheckpoint(1, checkpointId, decisionVersion,
            MafExecutionProgress.Empty with
            {
                WorkItems = intents.ToImmutableDictionary(
                    intent => intent.AssociationId, _ => MafExecutionTaskStatus.Running)
            })
        {
            PendingDispatches = intents.ToImmutableDictionary(intent => intent.AssociationId)
        };
        var binding = new MafCheckpointBinding(_root, _actor, fence,
            MafExecutionCheckpointStore.CurrentSdkVersion, "model:selected", null,
            MafExecutionCheckpointContract.StoreName);
        _checkpoint = await new MafExecutionCheckpointStore(
            new PostgresMafCheckpointStore(fixture.DataSource, _schema, null), binding)
            .AppendAsync(checkpointId, null, state, default);
    }

    private RuntimeUsageSourceStore SourceStore() => new(fixture.DataSource, _options, TimeProvider.System);

    private ExecutableActionGrantOwnerStore GrantStore() => new(
        fixture.DataSource, _options, TimeProvider.System,
        ProjectsClient(),
        new HttpContextAccessor { HttpContext = _context });

    private ProjectsRunSelectionClient ProjectsClient() => new(
        _projectsHttp, _options, new ReviewedRemoteToolSnapshotStore(fixture.DataSource, _schema));

    private async Task<RuntimeNumericLimitDenialReceipt?> ReadNumericLimitDenialAsync(Guid attemptId)
    {
        await using var connection = await fixture.DataSource.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        return await new RuntimeExecutionEvidenceLedgerStore(_schema).ReadNumericLimitDenialAsync(
            connection, transaction, _root.ProjectId, _root.RunId, attemptId, default);
    }

    private async Task<(string Json, string Hash)> ReadNumericLimitDenialStorageAsync(Guid attemptId)
    {
        await using var connection = await fixture.DataSource.OpenConnectionAsync();
        await using var command = new NpgsqlCommand($"""
            SELECT receipt_json::text, payload_hash::text
            FROM "{_schema}".maf_runtime_evidence_receipts
            WHERE project_id = @project AND run_id = @run
              AND receipt_kind = 'numeric-limit-denial' AND attempt_id = @attempt
            """, connection);
        command.Parameters.AddWithValue("project", _root.ProjectId);
        command.Parameters.AddWithValue("run", _root.RunId);
        command.Parameters.AddWithValue("attempt", attemptId);
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        return (reader.GetString(0), reader.GetString(1).Trim());
    }

    private async Task<int> CountNumericLimitEvidencePairAsync(Guid attemptId)
    {
        await using var connection = await fixture.DataSource.OpenConnectionAsync();
        await using var command = new NpgsqlCommand($"""
            SELECT count(*) FROM "{_schema}".maf_runtime_evidence_receipts
            WHERE project_id = @project AND run_id = @run AND attempt_id = @attempt
              AND receipt_kind IN ('numeric-limit-denial', 'numeric-limit-native-no-send')
            """, connection);
        command.Parameters.AddWithValue("project", _root.ProjectId);
        command.Parameters.AddWithValue("run", _root.RunId);
        command.Parameters.AddWithValue("attempt", attemptId);
        return (int)(long)(await command.ExecuteScalarAsync())!;
    }

    // Registers runtime 0 as the coordinator root of the run and returns its owner request and context.
    private async Task<(DefaultHttpContext Request, RuntimeOwnerContext Context)> ArrangeCoordinatorRootAsync(
        bool includeImage = false)
    {
        var rootRequestContext = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(
            [
                new Claim("sub", _actor.Subject),
                new Claim("aud", _options.Audience), new Claim("aud", _options.ProjectsAudience),
                new Claim("project_id", _root.ProjectId), new Claim("run_id", _root.RunId),
                new Claim("scope", "api.read projects.orchestrator")
            ], "controlled-owner"))
        };
        rootRequestContext.Request.Headers.Authorization = "Bearer controlled-owner";
        rootRequestContext.Request.Headers["X-Agentweaver-Tenant"] = "tenant-1";
        var rootContext = await CoordinationEndpoints.ReadRuntimeOwnerContextCoreAsync(
            _root.ProjectId, _root.RunId, _root.SessionId, rootRequestContext, _options, ProjectsClient(),
            new CoordinationOwnerStore(fixture.DataSource, _schema), _decisions, _runSelectionContexts,
            new PostgresMafCheckpointStore(fixture.DataSource, _schema, null), default,
            allowCoordinatorRoot: true);
        Assert.Equal(RuntimeActionContract.CoordinatorRootStepId, rootContext.AgentId);
        Assert.Null(rootContext.WorkflowStepId);
        Assert.Equal(1, rootContext.MaxModelTurns);
        Assert.Equal(1, rootContext.MaxToolCalls);

        var rootBinding = _registrations[0].Binding with
        {
            SessionId = rootContext.SessionId,
            AgentId = rootContext.AgentId,
            WorkflowStepId = rootContext.WorkflowStepId,
            TurnId = rootContext.TurnId,
            AcceptedSelectionHash = rootContext.AcceptedSelectionHash,
            ExecutionFence = rootContext.ExecutionFence,
            ObservationEndpoint = new("https://runtime.test/internal/runtime/observations"),
            ModelSelectionReference = rootContext.ModelSelectionReference,
            ModelCredentialReference = rootContext.ModelCredentialReference,
            ModelSourceMode = rootContext.ModelSourceMode,
            ReasoningEffort = rootContext.ReasoningEffort,
            ModelConnectionId = rootContext.ModelConnectionId,
            ModelConnectionScope = rootContext.ModelConnectionScope,
            MaxModelTurns = rootContext.MaxModelTurns,
            MaxToolCalls = rootContext.MaxToolCalls,
            Image = includeImage
                ? new SandboxImageIdentity("sha256:" + new string('a', 64), "linux/amd64", 1024)
                : null
        };
        await RegisterSourceAsync(0, rootBinding, bindDispatchIntent: false);
        return (rootRequestContext, rootContext);
    }

    private async Task<ExecutableActionGrantReference> IssueAsync(
        int index, RuntimeActionRequest request,
        Func<UsageSpendEvidenceRequest, CancellationToken, Task<UsageSpendEvidence>>? readSpendEvidence = null,
        bool approvedNativeHandoff = false)
    {
        var store = GrantStore();
        try
        {
            return await store.IssueRuntimeActionGrantAsync(
                _context, _registrations[index], request, default,
                reserveToolInvocation: request.IsToolInvocation,
                readSpendEvidence: readSpendEvidence,
                approvedNativeHandoff: approvedNativeHandoff);
        }
        catch (RuntimeNumericLimitDeniedException denial)
        {
            if (denial.SendStateEmpty)
                await store.RecordNumericLimitDenialAsync(
                    _context, _registrations[index], request, denial, default);
            throw new RuntimeAuthorizationException(denial.Code);
        }
    }

    private RuntimeActionRequest Action(int index, bool toolInvocation) =>
        new(1, _registrations[index].RuntimeInstanceId, _registrations[index].Revision,
            _registrations[index].Binding.ExecutionFence, Guid.NewGuid(), "tool.read",
            RuntimeContractValidation.Hash("same tool arguments"u8))
        { IsToolInvocation = toolInvocation };

    private RuntimeActionRequest ModelAction(int index, Guid? dispatchId) =>
        new(1, _registrations[index].RuntimeInstanceId, _registrations[index].Revision,
            _registrations[index].Binding.ExecutionFence, Guid.NewGuid(), "model.turn",
            _intents[index].PromptHash)
        { DispatchId = dispatchId };

    private async Task RegisterPositiveHardCreditAsync(
        int index, decimal hardLimit = 5m, decimal? softLimit = null)
    {
        await RegisterSourceAsync(index, _registrations[index].Binding with
        {
            MaxModelTurns = null,
            MaxToolCalls = null,
            MaxPromptTokens = null,
            CopilotSoftCreditLimit = softLimit,
            CopilotHardCreditLimit = hardLimit
        });
        await AdvanceNativeCheckpointAsync($"positive-credit-{Guid.NewGuid():N}", _checkpoint.State with
        {
            Revision = _checkpoint.State.Revision + 1,
            PendingDispatches = _intents.ToImmutableDictionary(intent => intent.AssociationId)
        });
    }

    private Func<SdkSessionFacts, CancellationToken, Task<RuntimeUsageCostSnapshotReceipt>> PricedSnapshot(
        int index, decimal observedCredits, long ledgerEventCount, bool isFullyPriced = true,
        string? sourceHash = null, string rateVersion = "1", bool unpricedQuote = false,
        long unpricedEventCount = 0)
    {
        var registration = _registrations[index];
        return (source, token) =>
        {
            token.ThrowIfCancellationRequested();
            if (unpricedEventCount < 0 || unpricedEventCount > ledgerEventCount)
                throw new ArgumentOutOfRangeException(nameof(unpricedEventCount));
            var card = new CostRateCard("numeric-rate-card", rateVersion, source.MeterSource, "AIC",
                1_000_000_000m,
                ImmutableDictionary<string, decimal>.Empty.WithComparers(StringComparer.Ordinal))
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
                    .Add(source.ModelId, new(
                        new(2m, 0.1m, 2.5m, 10m),
                        new(4m, 0.2m, 5m, 15m)))
            };
            var binding = new CostBinding(source.MeterSource, "copilot.usage-cost", "1.0.0", 1,
                "numeric-cost-options", "numeric-cost-resource", 1,
                ImmutableHashSet<string>.Empty.WithComparer(StringComparer.Ordinal), card);
            var scope = registration.Binding;
            // Keep unknown events out of the priced count so the production snapshot validator sees an incomplete total.
            ImmutableArray<UsageAmountTotal> amounts = ledgerEventCount == 0
                ? [] : [new(source.MeterSource, "AIC", observedCredits,
                    ledgerEventCount - unpricedEventCount, unpricedEventCount)];
            var totalsFullyPriced = isFullyPriced && unpricedEventCount == 0;
            ImmutableArray<UsageAgentTotals> agents = ledgerEventCount == 0
                ? [] : [new(scope.AgentId, ledgerEventCount, null, null, null, null, null, null,
                    totalsFullyPriced, amounts)];
            var totals = new UsageRunTotals(scope.TenantId, scope.ProjectId, scope.RunId,
                ledgerEventCount, totalsFullyPriced, agents, amounts);
            return Task.FromResult(new RuntimeUsageCostSnapshotReceipt(1,
                sourceHash ?? RuntimeUsageSourceReceiptContract.HashSource(registration, source),
                binding, unpricedQuote
                    ? new(null, "AIC", CostDisposition.Unpriced, card, "model-rate-unavailable")
                    : new(0m, "AIC", CostDisposition.Estimate, card, null), totals)
            {
                RateCardContentHash = card.ContentHash
            });
        };
    }

    // Returns only the credit denial, for tests that don't use spend budgets.
    private async Task<RuntimeNativeCreditDenialReceipt?> PrepareAsync(
        int index,
        Func<SdkSessionFacts, CancellationToken, Task<RuntimeUsageCostSnapshotReceipt>>? readCostSnapshot = null) =>
        (await PrepareOutcomeAsync(index, readCostSnapshot)).CreditDenial;

    // Prepares one dispatch in its own committed transaction and returns both the credit denial and the
    // spend budget denial code. Without spend budgets, admission skips the budget check.
    private Task<RuntimeNativePreparationOutcome> PrepareOutcomeAsync(
        int index,
        Func<SdkSessionFacts, CancellationToken, Task<RuntimeUsageCostSnapshotReceipt>>? readCostSnapshot = null,
        SpendBudgetAdmissionContext? spendBudgets = null,
        Func<UsageSpendEvidenceRequest, CancellationToken, Task<UsageSpendEvidence>>? readSpendEvidence = null)
    {
        var store = SourceStore();
        var registration = _registrations[index];
        var snapshot = readCostSnapshot ?? NoCreditSnapshot;
        return PrepareAndRecordAsync();

        async Task<RuntimeNativePreparationOutcome> PrepareAndRecordAsync()
        {
            try
            {
                return await store.ExecuteLockedAsync(registration.RuntimeInstanceId,
                    async (connection, transaction, token) =>
                    {
                        var prepared = await store.PrepareNativeTurnWithinTransactionAsync(
                            connection, transaction, _root, _checkpoint, _intents[index], registration,
                            _messages[index], snapshot, token, spendBudgets, readSpendEvidence);
                        await transaction.CommitAsync(token);
                        return prepared;
                    }, default);
            }
            catch (RuntimeNumericLimitDeniedException denial)
            {
                if (denial.SendStateEmpty)
                    await store.ExecuteLockedAsync(registration.RuntimeInstanceId,
                        async (connection, transaction, token) =>
                        {
                            await store.RecordNativeNumericLimitDenialWithinTransactionAsync(
                                connection, transaction, _root, _checkpoint, _intents[index],
                                registration, _messages[index], denial, token);
                            await transaction.CommitAsync(token);
                            return true;
                        }, default);
                throw new RuntimeAuthorizationException(denial.Code);
            }
        }
    }

    private Task<RuntimeNativeTurnBeginResult> BeginAsync(
        int index,
        Func<SdkSessionFacts, CancellationToken, Task<RuntimeUsageCostSnapshotReceipt>>? readCostSnapshot = null,
        RuntimeGrantReceipt? grantOverride = null)
    {
        var store = SourceStore();
        var grant = grantOverride ?? _grants[index];
        var snapshot = readCostSnapshot ?? NoCreditSnapshot;
        return store.ExecuteLockedAsync(_registrations[index].RuntimeInstanceId,
            async (connection, transaction, token) =>
            {
                var receipt = await store.BeginNativeTurnWithinTransactionAsync(
                    connection, transaction, _registrations[index], grant,
                    new(new(grant.GrantId, _registrations[index].RuntimeInstanceId,
                        grant.Revision, RuntimeCredentialPurpose.Observe,
                        grant.Audience, grant.ConfigurationHash,
                        "controlled-store-only", grant.ExpiresAt, Guid.NewGuid()),
                        _messages[index], _sources[index]), snapshot, token);
                await transaction.CommitAsync(token);
                return receipt;
            }, default);
    }

    private static Task<RuntimeUsageCostSnapshotReceipt> NoCreditSnapshot(
        SdkSessionFacts source, CancellationToken token) =>
        throw new InvalidOperationException("Numeric-only admission must not fabricate a Cost receipt.");

    private static async Task<bool> TryReserveAsync(Func<Task<bool>> reserve, string exhaustedCode)
    {
        try
        {
            return await reserve();
        }
        catch (RuntimeAuthorizationException failure)
        {
            Assert.Equal(exhaustedCode, failure.Code);
            return false;
        }
    }

    private async Task<long> CountAsync(string table)
    {
        await using var connection = await fixture.DataSource.OpenConnectionAsync();
        await using var command = new NpgsqlCommand($"SELECT count(*) FROM \"{_schema}\".{table}", connection);
        return (long)(await command.ExecuteScalarAsync())!;
    }

    private static async Task WaitUntilBlockedAsync(
        NpgsqlConnection observer,
        int blockerProcessId,
        string queryPattern,
        int minimumBlockedQueries = 1)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        while (true)
        {
            await using var wait = new NpgsqlCommand("""
                SELECT count(*)::int
                FROM (
                    SELECT 1 FROM pg_stat_activity
                    WHERE (@locker < 0 OR @locker = ANY(pg_blocking_pids(pid)))
                      AND query ILIKE '%' || @pattern || '%') blocked
                """, observer);
            wait.Parameters.AddWithValue("locker", NpgsqlTypes.NpgsqlDbType.Integer, blockerProcessId);
            wait.Parameters.AddWithValue("pattern", NpgsqlTypes.NpgsqlDbType.Text, queryPattern);
            if ((int)(await wait.ExecuteScalarAsync(timeout.Token) ?? 0) >= minimumBlockedQueries)
                return;
            await Task.Delay(20, timeout.Token);
        }
    }

    private async Task<long> CountToolReservationsAsync()
    {
        await using var connection = await fixture.DataSource.OpenConnectionAsync();
        await using var command = new NpgsqlCommand($"""
            SELECT count(*) FROM "{_schema}".outbox_events
            WHERE event_type = 'orchestrator.runtime.tool_invocation_admitted'
            """, connection);
        return (long)(await command.ExecuteScalarAsync())!;
    }

    private async Task<string> ReadToolReservationStreamAsync(Guid eventId)
    {
        await using var connection = await fixture.DataSource.OpenConnectionAsync();
        await using var command = new NpgsqlCommand($"""
            SELECT stream_id FROM "{_schema}".outbox_events
            WHERE id = @event AND event_type = 'orchestrator.runtime.tool_invocation_admitted'
            """, connection);
        command.Parameters.AddWithValue("event", eventId);
        return (string)(await command.ExecuteScalarAsync())!;
    }

    private async Task<long> CountSoftCreditWarningsAsync()
    {
        await using var connection = await fixture.DataSource.OpenConnectionAsync();
        await using var command = new NpgsqlCommand($"""
            SELECT count(*) FROM "{_schema}".outbox_events
            WHERE event_type = 'orchestrator.run.copilot_soft_credit_limit_reached'
            """, connection);
        return (long)(await command.ExecuteScalarAsync())!;
    }

    private async Task<long> CountRuntimeGrantsAsync()
    {
        await using var connection = await fixture.DataSource.OpenConnectionAsync();
        await using var command = new NpgsqlCommand(
            $"SELECT count(*) FROM \"{_schema}\".executable_action_grants WHERE purpose = @purpose", connection);
        command.Parameters.AddWithValue("purpose", RuntimeActionContract.Purpose);
        return (long)(await command.ExecuteScalarAsync())!;
    }

    private async Task<long> CountModelTurnReservationFactsAsync()
    {
        await using var connection = await fixture.DataSource.OpenConnectionAsync();
        await using var command = new NpgsqlCommand($"""
            SELECT count(*) FROM "{_schema}".outbox_events
            WHERE stream_id = @stream
              AND event_type = 'orchestrator.runtime_observation.fact'
              AND payload->>'kind' = 'modelTurnReserved'
            """, connection);
        command.Parameters.AddWithValue("stream",
            RuntimeObservationV2Store.StreamId(_root.ProjectId, _root.RunId));
        return (long)(await command.ExecuteScalarAsync())!;
    }

    private RuntimeUsageOwnerRig CreateRuntimeUsageOwner(
        RuntimeRegistration registration, RuntimeGrantReceipt grant)
    {
        var environmentHttp = new HttpClient(new OwnerHttpHandler(request =>
            OwnerResponse(request, RuntimePlacement(registration))));
        var brokerHttp = new HttpClient(new OwnerHttpHandler(request =>
            OwnerResponse(request, grant)));
        var projects = new ProjectsRunSelectionClient(
            _projectsHttp, _options, new ReviewedRemoteToolSnapshotStore(fixture.DataSource, _schema));
        var catalog = ProviderCatalog.Create([], [], []).Value!;
        var contexts = new CoordinatorRunSelectionContextStore(
            fixture.DataSource, _schema, catalog, new ProviderResolver(catalog), []);
        var registrations = new RuntimeRegistrationOwner(
            _options, projects, new CoordinationOwnerStore(fixture.DataSource, _schema), _decisions,
            contexts, new PostgresMafCheckpointStore(fixture.DataSource, _schema, null),
            new RuntimeRegistrationStore(fixture.DataSource, _schema, TimeProvider.System),
            new RuntimeEnvironmentContextClient(
                environmentHttp, new(new Uri("https://environment.test/"))), TimeProvider.System);
        var owner = new RuntimeUsageSourceOwner(
            SourceStore(), registrations,
            new RuntimeUsageBrokerClient(brokerHttp, new(new Uri("https://broker.test/"))),
            projects, _options, TimeProvider.System);
        var contextServices = new ServiceCollection()
            .AddSingleton<IAuthenticationService>(new OwnerAuthentication(DateTimeOffset.UtcNow.AddMinutes(5)))
            .BuildServiceProvider();
        return new(owner, RuntimeHttpContext(contextServices), environmentHttp, brokerHttp, contextServices);
    }

    private HttpContext RuntimeHttpContext(IServiceProvider services)
    {
        var context = new DefaultHttpContext
        {
            RequestServices = services,
            User = new(new ClaimsIdentity(
            [
                new("sub", _actor.Subject), new("iss", _actor.Issuer),
                new("aud", _options.ProjectsAudience), new("project_id", _root.ProjectId),
                new("run_id", _root.RunId), new("scope", "api.read projects.orchestrator")
            ], "fixed-credit-test"))
        };
        context.Request.Headers.Authorization = "Bearer controlled-owner";
        context.Request.Headers["X-Agentweaver-Tenant"] = "tenant-1";
        return context;
    }

    private static EnvironmentRuntimeBootstrapContext RuntimePlacement(RuntimeRegistration registration)
    {
        var binding = registration.Binding;
        var owner = new RuntimeOwnerContext(
            1, binding.ActorIssuer, binding.ActorId, binding.TenantId, binding.ProjectId, binding.RunId,
            binding.SessionId, binding.AgentId, binding.ModelSelectionReference!, binding.TurnId,
            binding.ProjectRevision, binding.ProjectConfigurationRevision, binding.PlatformRuntimeRevision,
            binding.ContextRevision, binding.AcceptedSelectionHash, binding.ExecutionFence, 1, 1, 1)
        {
            WorkflowStepId = binding.WorkflowStepId,
            ModelCredentialReference = binding.ModelCredentialReference,
            ModelSourceMode = binding.ModelSourceMode,
            ReasoningEffort = binding.ReasoningEffort,
            ModelBindingPin = binding.ModelBindingPin,
            ModelConnectionId = binding.ModelConnectionId,
            ModelConnectionScope = binding.ModelConnectionScope,
            MaxModelTurns = binding.MaxModelTurns,
            MaxToolCalls = binding.MaxToolCalls,
            MaxPromptTokens = binding.MaxPromptTokens,
            MaxRevisionAttempts = binding.MaxRevisionAttempts,
            CopilotSoftCreditLimit = binding.CopilotSoftCreditLimit,
            CopilotHardCreditLimit = binding.CopilotHardCreditLimit
        };
        return new(1, binding.TenantId, binding.ProjectId, binding.RunId, binding.EnvironmentId,
            binding.EnvironmentLifecycleGeneration, binding.EnvironmentCurrentFencingGeneration,
            binding.EnvironmentProviderFencingGeneration, binding.EnvironmentLeaseRevision,
            registration.ExpiresAt,
            new(ProviderSeam.Sandbox, binding.PlacementProviderId!, binding.PlacementUid,
                binding.PlacementGeneration),
            new(Guid.NewGuid()), new("placement"), binding.ProfileId,
            binding.ConfigureEndpoint, binding.ObservationEndpoint)
        {
            RuntimeOwnerContext = owner,
            Image = binding.Image
        };
    }

    private static (RuntimeCredentialHttpRequest Proof, RuntimeFixedCreditGuardReceipt Receipt,
        RuntimeFixedCreditNoSendReceipt Evidence) FixedCreditEvidence(
        RuntimeRegistration registration, RuntimeGrantReceipt grant, SdkSessionFacts source)
    {
        var proof = SourceProof(grant);
        var sourceHash = RuntimeUsageSourceReceiptContract.HashSource(registration, source);
        var requestId = Guid.NewGuid();
        var requestHash = RuntimeContractValidation.Hash(Encoding.UTF8.GetBytes("fixed-zero request"));
        var receipt = RuntimeFixedCreditGuardContract.Seal(new RuntimeFixedCreditGuardReceipt(
            1, RuntimeFixedCreditGuardStage.HostPreQueue, RuntimeFixedCreditGuardCode.HardLimitZero,
            registration, RuntimeContractValidation.RegistrationHash(registration), requestId,
            requestHash, sourceHash, grant.GrantId, grant.Revision, DateTimeOffset.UtcNow, string.Empty));
        var cursorHash = new string('d', 64);
        var evidence = RuntimeFixedCreditGuardContract.Seal(new RuntimeFixedCreditNoSendReceipt(
            1, registration.RuntimeInstanceId, registration.Revision, registration.Binding.ExecutionFence,
            requestId, RuntimeFixedCreditGuardStage.HostPreQueue, receipt.CanonicalPayloadHash,
            receipt.RegistrationHash, sourceHash, grant.GrantId, grant.Revision,
            RuntimeContractValidation.Hash(Encoding.UTF8.GetBytes(source.SdkSessionId)),
            cursorHash, cursorHash, 0, true, DateTimeOffset.UtcNow, string.Empty));
        return (proof, receipt, evidence);
    }

    private static RuntimeCredentialHttpRequest SourceProof(RuntimeGrantReceipt grant) =>
        new(grant.GrantId, grant.RuntimeInstanceId, grant.Revision, RuntimeCredentialPurpose.Observe,
            grant.Audience, grant.ConfigurationHash, new string('e', 64), grant.ExpiresAt, Guid.Empty);

    private async Task<RuntimeNumericLimitNativeNoSendReceipt> RecordNumericLimitNoSendRouteAsync(
        RuntimeUsageSourceOwner owner, RuntimeNumericLimitNativeNoSendRecordRequest request)
    {
        var (statusCode, responseBody) = await InvokeNumericLimitNoSendRouteAsync(owner, request);
        Assert.True(statusCode == StatusCodes.Status200OK,
            $"The numeric-limit no-send route returned HTTP {statusCode}: {responseBody}");
        return JsonSerializer.Deserialize<RuntimeNumericLimitNativeNoSendReceipt>(responseBody, OwnerJson)
               ?? throw new InvalidOperationException("The numeric-limit no-send route returned no receipt.");
    }

    private async Task AssertNumericLimitNoSendRouteFailureAsync(
        RuntimeUsageSourceOwner owner,
        RuntimeNumericLimitNativeNoSendRecordRequest request,
        int expectedStatusCode,
        string expectedError)
    {
        var (statusCode, responseBody) = await InvokeNumericLimitNoSendRouteAsync(owner, request);
        Assert.Equal(expectedStatusCode, statusCode);
        using var document = JsonDocument.Parse(responseBody);
        Assert.Equal(expectedError, document.RootElement.GetProperty("error").GetString());
    }

    private async Task<(int StatusCode, string ResponseBody)> InvokeNumericLimitNoSendRouteAsync(
        RuntimeUsageSourceOwner owner, RuntimeNumericLimitNativeNoSendRecordRequest request)
    {
        var builder = WebApplication.CreateBuilder();
        builder.Services.AddAuthorization();
        builder.Services.ConfigureHttpJsonOptions(options =>
        {
            options.SerializerOptions.UnmappedMemberHandling =
                System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow;
            options.SerializerOptions.MaxDepth = 16;
            options.SerializerOptions.Converters.Add(
                new JsonStringEnumConverter(JsonNamingPolicy.CamelCase));
        });
        builder.Services.AddSingleton<IAuthenticationService>(
            new OwnerAuthentication(DateTimeOffset.UtcNow.AddMinutes(5)));
        builder.Services.AddSingleton(owner);
        await using var app = builder.Build();
        app.MapRuntimeUsageSourceEndpoints();
        var endpoint = Assert.Single(((IEndpointRouteBuilder)app).DataSources
            .SelectMany(source => source.Endpoints).OfType<RouteEndpoint>(), candidate =>
                candidate.RoutePattern.RawText ==
                    "/internal/runtime/turns/numeric-limit-denials/no-send" &&
                candidate.Metadata.GetMetadata<IHttpMethodMetadata>()!.HttpMethods.Contains("POST"));
        Assert.NotEmpty(endpoint.Metadata.GetOrderedMetadata<IAuthorizeData>());

        var context = RuntimeHttpContext(app.Services);
        context.Features.Set<IHttpRequestBodyDetectionFeature>(new RequestBodyDetectionFeature());
        context.Request.Method = HttpMethods.Post;
        context.Request.ContentType = "application/json";
        var requestBytes = JsonSerializer.SerializeToUtf8Bytes(request, OwnerJson);
        context.Request.ContentLength = requestBytes.Length;
        context.Request.Body = new MemoryStream(requestBytes);
        context.Response.Body = new MemoryStream();
        await endpoint.RequestDelegate!(context);
        context.Response.Body.Position = 0;
        var responseBody = await new StreamReader(context.Response.Body).ReadToEndAsync();
        return (context.Response.StatusCode, responseBody);
    }

    private async Task<RuntimeFixedCreditGuardReadResult> ReadFixedCreditGuardRouteAsync(
        RuntimeUsageSourceOwner owner, RuntimeCredentialHttpRequest proof,
        RuntimeFixedCreditGuardReadRequest request)
    {
        var builder = WebApplication.CreateBuilder();
        builder.Services.AddAuthorization();
        builder.Services.ConfigureHttpJsonOptions(options =>
        {
            options.SerializerOptions.UnmappedMemberHandling =
                System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow;
            options.SerializerOptions.MaxDepth = 16;
            options.SerializerOptions.Converters.Add(
                new JsonStringEnumConverter(JsonNamingPolicy.CamelCase));
        });
        builder.Services.AddSingleton<IAuthenticationService>(
            new OwnerAuthentication(DateTimeOffset.UtcNow.AddMinutes(5)));
        builder.Services.AddSingleton(owner);
        await using var app = builder.Build();
        app.MapRuntimeUsageSourceEndpoints();
        var endpoint = Assert.Single(((IEndpointRouteBuilder)app).DataSources
            .SelectMany(source => source.Endpoints).OfType<RouteEndpoint>(), candidate =>
                candidate.RoutePattern.RawText ==
                    "/internal/runtime/turns/fixed-credit-denials/read" &&
                candidate.Metadata.GetMetadata<IHttpMethodMetadata>()!.HttpMethods.Contains("POST"));
        Assert.NotEmpty(endpoint.Metadata.GetOrderedMetadata<IAuthorizeData>());

        var context = RuntimeHttpContext(app.Services);
        context.Features.Set<IHttpRequestBodyDetectionFeature>(new RequestBodyDetectionFeature());
        context.Request.Method = HttpMethods.Post;
        context.Request.ContentType = "application/json";
        var requestBytes = JsonSerializer.SerializeToUtf8Bytes(request with { Authorization = proof }, OwnerJson);
        context.Request.ContentLength = requestBytes.Length;
        context.Request.Body = new MemoryStream(requestBytes);
        context.Response.Body = new MemoryStream();
        await endpoint.RequestDelegate!(context);
        context.Response.Body.Position = 0;
        var responseBody = await new StreamReader(context.Response.Body).ReadToEndAsync();
        Assert.True(context.Response.StatusCode == StatusCodes.Status200OK,
            $"The fixed-credit read route returned HTTP {context.Response.StatusCode}: {responseBody}");
        context.Response.Body.Position = 0;
        return await JsonSerializer.DeserializeAsync<RuntimeFixedCreditGuardReadResult>(
                   context.Response.Body, OwnerJson)
               ?? throw new InvalidOperationException("The fixed-credit read route returned no result.");
    }

    private async Task<RuntimeFixedCreditGuardSelectionResult> SelectFixedCreditGuardRouteAsync(
        RuntimeUsageSourceOwner owner, RuntimeFixedCreditGuardSelectionRequest request)
    {
        var builder = WebApplication.CreateBuilder();
        builder.Services.AddAuthorization();
        builder.Services.ConfigureHttpJsonOptions(options =>
        {
            options.SerializerOptions.UnmappedMemberHandling =
                System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow;
            options.SerializerOptions.MaxDepth = 16;
            options.SerializerOptions.Converters.Add(
                new JsonStringEnumConverter(JsonNamingPolicy.CamelCase));
        });
        builder.Services.AddSingleton<IAuthenticationService>(
            new OwnerAuthentication(DateTimeOffset.UtcNow.AddMinutes(5)));
        builder.Services.AddSingleton(owner);
        await using var app = builder.Build();
        app.MapRuntimeUsageSourceEndpoints();
        var endpoint = Assert.Single(((IEndpointRouteBuilder)app).DataSources
            .SelectMany(source => source.Endpoints).OfType<RouteEndpoint>(), candidate =>
                candidate.RoutePattern.RawText ==
                    "/internal/runtime/turns/fixed-credit-denials/select-current" &&
                candidate.Metadata.GetMetadata<IHttpMethodMetadata>()!.HttpMethods.Contains("POST"));
        Assert.NotEmpty(endpoint.Metadata.GetOrderedMetadata<IAuthorizeData>());

        var context = RuntimeHttpContext(app.Services);
        context.Features.Set<IHttpRequestBodyDetectionFeature>(new RequestBodyDetectionFeature());
        context.Request.Method = HttpMethods.Post;
        context.Request.ContentType = "application/json";
        var requestBytes = JsonSerializer.SerializeToUtf8Bytes(request, OwnerJson);
        context.Request.ContentLength = requestBytes.Length;
        context.Request.Body = new MemoryStream(requestBytes);
        context.Response.Body = new MemoryStream();
        await endpoint.RequestDelegate!(context);
        context.Response.Body.Position = 0;
        var responseBody = await new StreamReader(context.Response.Body).ReadToEndAsync();
        Assert.True(context.Response.StatusCode == StatusCodes.Status200OK,
            $"The fixed-credit selector returned HTTP {context.Response.StatusCode}: {responseBody}");
        context.Response.Body.Position = 0;
        return await JsonSerializer.DeserializeAsync<RuntimeFixedCreditGuardSelectionResult>(
                   context.Response.Body, OwnerJson)
               ?? throw new InvalidOperationException("The fixed-credit selector returned no result.");
    }

    private async Task<(long GuardCount, long EvidenceCount)> ReadFixedCreditEventCountsAsync() =>
        (await CountFixedCreditEventsAsync("orchestrator.runtime.fixed_credit_denial"),
            await CountFixedCreditEventsAsync("orchestrator.runtime.fixed_credit_no_send"));

    private async Task<long> CountFixedCreditEventsAsync(string eventType)
    {
        await using var connection = await fixture.DataSource.OpenConnectionAsync();
        await using var command = new NpgsqlCommand($"""
            SELECT count(*) FROM "{_schema}".outbox_events
            WHERE stream_id = @stream AND event_type = @event
            """, connection);
        command.Parameters.AddWithValue("stream",
            $"coordination/{_root.ProjectId}/{_root.RunId}/fixed-credit-denials");
        command.Parameters.AddWithValue("event", eventType);
        return (long)(await command.ExecuteScalarAsync())!;
    }

    private async Task<string?> ReadFixedCreditGuardStageAsync(
        RuntimeRegistration registration, Guid requestId)
    {
        await using var connection = await fixture.DataSource.OpenConnectionAsync();
        await using var command = new NpgsqlCommand($"""
            SELECT payload->>'stage' FROM "{_schema}".outbox_events
            WHERE stream_id = @stream AND event_type = 'orchestrator.runtime.fixed_credit_denial'
                AND payload->>'requestId' = @request
            ORDER BY sequence DESC LIMIT 1
            """, connection);
        command.Parameters.AddWithValue("stream",
            $"coordination/{registration.Binding.ProjectId}/{registration.Binding.RunId}/fixed-credit-denials");
        command.Parameters.AddWithValue("request", requestId.ToString("D"));
        return (string?)await command.ExecuteScalarAsync();
    }

    private sealed record RuntimeUsageOwnerRig(
        RuntimeUsageSourceOwner Owner,
        HttpContext Context,
        HttpClient EnvironmentHttp,
        HttpClient BrokerHttp,
        ServiceProvider ContextServices) : IDisposable
    {
        public void Dispose()
        {
            EnvironmentHttp.Dispose();
            BrokerHttp.Dispose();
            ContextServices.Dispose();
        }
    }

    private sealed class RequestBodyDetectionFeature : IHttpRequestBodyDetectionFeature
    {
        public bool CanHaveBody => true;
    }

    private sealed class OwnerAuthentication(DateTimeOffset expiresAt) : IAuthenticationService
    {
        public Task<AuthenticateResult> AuthenticateAsync(HttpContext context, string? scheme) =>
            Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(
                context.User, new AuthenticationProperties { ExpiresUtc = expiresAt }, "fixed-credit-test")));
        public Task ChallengeAsync(HttpContext context, string? scheme, AuthenticationProperties? properties) =>
            throw new NotSupportedException();
        public Task ForbidAsync(HttpContext context, string? scheme, AuthenticationProperties? properties) =>
            throw new NotSupportedException();
        public Task SignInAsync(
            HttpContext context, string? scheme, ClaimsPrincipal principal, AuthenticationProperties? properties) =>
            throw new NotSupportedException();
        public Task SignOutAsync(HttpContext context, string? scheme, AuthenticationProperties? properties) =>
            throw new NotSupportedException();
    }

    private sealed class OwnerHttpHandler(
        Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(respond(request));
        }
    }

    private static HttpResponseMessage OwnerResponse(HttpRequestMessage request, object body) => new(HttpStatusCode.OK)
    {
        RequestMessage = request,
        Content = JsonContent.Create(body, body.GetType(), options: OwnerJson),
        Headers = { CacheControl = new CacheControlHeaderValue { NoStore = true } }
    };

    private sealed class ProjectsHandler(AuthorizedRunSelection selection) : HttpMessageHandler
    {
        public AuthorizedRunSelection CurrentSelection { get; set; } = selection;
        public int AuthorizationCalls { get; set; }
        public Action<int>? AfterAuthorizationRead { get; set; }
        public CurrentProjectSpendBudgets? ProjectSpendBudgets { get; set; }
        public HttpStatusCode? ProjectSpendBudgetsStatusCode { get; set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Assert.Equal("controlled-owner", request.Headers.Authorization?.Parameter);
            Assert.Equal("tenant-1", Assert.Single(request.Headers.GetValues("X-Agentweaver-Tenant")));
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/spend-budgets", StringComparison.Ordinal) &&
                ProjectSpendBudgetsStatusCode is { } spendBudgetsStatusCode)
            {
                return Task.FromResult(new HttpResponseMessage(spendBudgetsStatusCode)
                {
                    RequestMessage = request
                });
            }
            var currentSelection = CurrentSelection;
            object body = path switch
            {
                "/api/authorization/context" => currentSelection.Authorization,
                _ when path.EndsWith("/spend-budgets", StringComparison.Ordinal) =>
                    ProjectSpendBudgets ?? new CurrentProjectSpendBudgets(
                        currentSelection.Selection.ProjectId,
                        currentSelection.Selection.ProjectConfigurationRevision,
                        currentSelection.Selection.PlatformRuntimeRevision,
                        []),
                _ => currentSelection.Selection.Snapshot
            };
            if (path == "/api/authorization/context")
                AfterAuthorizationRead?.Invoke(++AuthorizationCalls);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                RequestMessage = request,
                Content = JsonContent.Create(body, body.GetType(), options: OwnerJson),
                Headers = { CacheControl = new CacheControlHeaderValue { NoStore = true } }
            });
        }
    }
}
