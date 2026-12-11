using System.Collections.Immutable;
using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Agentweaver.Abstractions;
using Agentweaver.Identity;
using Agentweaver.Providers;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using OpenIddict.Validation.AspNetCore;
using Xunit;

namespace Agentweaver.Orchestrator.Core.Tests;

[Collection("Coordination PostgreSQL")]
public sealed class WorkflowGenerationWorkerOpenIddictTests(CoordinationPostgresFixture fixture) : IAsyncLifetime
{
    private const string Project = "workflow-openiddict-project";
    private const string Run = "workflow-openiddict-run";
    private const string Tenant = "workflow-openiddict-tenant";
    private const string Issuer = "https://identity.example/";
    private const string Subject = "6294c6de-f698-43d2-8dcb-d29cb289e671";
    private const string Root = "root";
    private const string TaskId = "task-openiddict-1";
    private readonly string _schema = "workflow_openiddict_" + Guid.NewGuid().ToString("N");
    private readonly CoordinationActor _actor = new(Issuer, Subject);
    private readonly List<HttpClient> _ownerClients = [];

    private AuthorizedRunSelection _selection = null!;
    private OrchestratorOptions _options = null!;
    private CoordinationOwnerStore _sessions = null!;
    private CoordinatorDecisionOwnerStore _decisions = null!;
    private BacklogOwnerStore _backlog = null!;
    private WorkflowGenerationJobStore _jobs = null!;
    private ProjectsRunSelectionClient _projects = null!;
    private ProjectsHandler _projectsHandler = null!;
    private RuntimeRegistrationOwner _registrationOwner = null!;
    private RuntimeRegistration _registration = null!;
    private EnvironmentRuntimeBootstrapContext _placement = null!;
    private ExecutableActionGrantOwnerStore _actionGrants = null!;
    private EventsAddressedMessageClient _events = null!;
    private MaterialHandler _materials = null!;
    private HostHandler _host = null!;
    private ServiceProvider _workerServices = null!;
    private string _projectWriterToken = null!;
    private long _decisionVersion;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };

    public async Task InitializeAsync()
    {
        await CoordinationOwnerMigrator.MigrateAsync(fixture.DataSource, _schema);
        var snapshot = JsonSerializer.SerializeToElement(new
        {
            projectId = Project,
            runId = Run,
            projectRevision = 1,
            projectConfigurationRevision = 1,
            platformRuntimeRevision = 1,
            contextRevision = "context-v1",
            modelSelection = new
            {
                reference = "model:provider-alpha",
                sourceMode = "hostedCopilot",
                connectionId = "11111111-1111-1111-1111-111111111111",
                reasoningEffort = "high"
            },
            projectConfiguration = new
            {
                blueprintWorkflowReferences = Array.Empty<object>(),
                agentCharters = new[] { new { agentId = "planner-1", role = "planner", charter = "Prepare the plan." } },
                casting = new[] { new { agentId = "planner-1", role = "planner" } }
            },
            runLimits = new { maxChildren = 100, maxConcurrentChildren = 32, maxWallTimeSeconds = 3600 }
        });
        _selection = new AuthorizedRunSelection(
            new EffectiveRunSelection(Project, Run, 1, 1, 1, "context-v1", snapshot),
            new ProjectsAuthorizationContext(1, Issuer, Subject, Tenant, 1, Project, Run,
                [new ProjectsAuthority("project", Project,
                    [new("acceptRunSelection", 1), new("readRunSelection", 1)])]));
        _options = new OrchestratorOptions(
            Issuer, "orchestrator", "https://projects.test/", "projects",
            "https://events.test/", "events", _schema);
        _projectWriterToken = CreateJwtToken(DateTimeOffset.UtcNow.AddMinutes(10));
        _projectsHandler = new ProjectsHandler(_selection, _projectWriterToken);
        _projects = new ProjectsRunSelectionClient(
            Client(_projectsHandler), _options,
            new ReviewedRemoteToolSnapshotStore(fixture.DataSource, _schema));
        var catalog = ProviderCatalog.Create([], [], []).Value!;
        var contexts = new CoordinatorRunSelectionContextStore(
            fixture.DataSource, _schema, catalog, new ProviderResolver(catalog), []);
        _decisions = new CoordinatorDecisionOwnerStore(fixture.DataSource, _schema, contexts);
        _sessions = new CoordinationOwnerStore(fixture.DataSource, _schema, TimeProvider.System, _decisions);
        _backlog = new BacklogOwnerStore(fixture.DataSource, _schema);
        var checkpoints = new PostgresMafCheckpointStore(fixture.DataSource, _schema, null);
        var accepted = await _sessions.AcceptRootAsync(_actor, _selection, Root, CancellationToken.None);
        var identity = new SessionIdentity(Project, Run, Root);
        _decisionVersion = (await _decisions.InitializeRootAsync(_actor, identity, _selection, CancellationToken.None))
            .StateVersion;

        using var ownerServices = new ServiceCollection()
            .AddSingleton<IAuthenticationService>(new FixedAuthentication())
            .BuildServiceProvider();
        var ownerContext = new DefaultHttpContext { User = Principal(), RequestServices = ownerServices };
        ownerContext.Request.Headers.Authorization = "Bearer test-token";
        ownerContext.Request.Headers["X-Agentweaver-Tenant"] = Tenant;
        var owner = await CoordinationEndpoints.ReadRuntimeOwnerContextCoreAsync(
            Project, Run, Root, ownerContext, _options, _projects, _sessions, _decisions,
            contexts, checkpoints, CancellationToken.None, allowCoordinatorRoot: true);
        var binding = new RuntimeBinding(
            owner.ActorIssuer, owner.ActorId, owner.TenantId, owner.ProjectId, owner.RunId, owner.SessionId,
            owner.AgentId, owner.TurnId, owner.ProjectRevision, owner.ProjectConfigurationRevision,
            owner.PlatformRuntimeRevision, owner.ContextRevision, owner.AcceptedSelectionHash,
            accepted.ExecutionFence, "environment", "placement", 1, "profile",
            new("https://runtime.test/runtime/v1/configure"), new("https://runtime.test/runtime/v1/observe"))
        {
            ModelSelectionReference = owner.ModelSelectionReference,
            ModelSourceMode = owner.ModelSourceMode,
            ModelConnectionId = owner.ModelConnectionId,
            ModelConnectionScope = owner.ModelConnectionScope,
            ReasoningEffort = owner.ReasoningEffort,
            PlacementProviderId = "sandbox",
            EnvironmentLifecycleGeneration = 1,
            EnvironmentLeaseRevision = 1,
            EnvironmentCurrentFencingGeneration = 1,
            EnvironmentProviderFencingGeneration = 1,
            Image = new SandboxImageIdentity("sha256:" + new string('a', 64), "linux/amd64", 1)
        };
        var expires = DateTimeOffset.UtcNow.AddMinutes(30);
        expires = new DateTimeOffset(expires.UtcTicks - expires.UtcTicks % 10, TimeSpan.Zero);
        var registrationStore = new RuntimeRegistrationStore(fixture.DataSource, _schema, TimeProvider.System);
        _registration = await registrationStore.RegisterAsync(binding, expires, CancellationToken.None);
        _placement = new EnvironmentRuntimeBootstrapContext(
            1, Tenant, Project, Run, binding.EnvironmentId, 1, 1, 1, 1, _registration.ExpiresAt,
            new(ProviderSeam.Sandbox, "sandbox", "placement", 1),
            new(Guid.NewGuid()), new("placement"), "profile", binding.ConfigureEndpoint, binding.ObservationEndpoint)
        {
            RuntimeOwnerContext = owner,
            Image = binding.Image
        };
        _registrationOwner = new RuntimeRegistrationOwner(
            _options, _projects, _sessions, _decisions, contexts, checkpoints, registrationStore,
            new RuntimeEnvironmentContextClient(
                Client(new FixedHandler(request => PlacementResponse(request, _placement))),
                new RuntimeRegistrationOwnerOptions(new Uri("https://environment.test/"))),
            TimeProvider.System);
        _jobs = new WorkflowGenerationJobStore(fixture.DataSource, _schema);
        _materials = new MaterialHandler();
        _host = new HostHandler(_registration, _materials);
        _events = new EventsAddressedMessageClient(Client(_materials), _options, new HttpContextAccessor());
        _actionGrants = new ExecutableActionGrantOwnerStore(
            fixture.DataSource, _options, TimeProvider.System, _projects, new HttpContextAccessor());

        // Configure the production OpenIddict 7.7.1 validation scheme on the worker service provider.
        var workerServices = new ServiceCollection();
        workerServices.AddSingleton(_projects);
        workerServices.AddSingleton(_backlog);
        workerServices.AddAuthentication(OpenIddictValidationAspNetCoreDefaults.AuthenticationScheme);
        workerServices.AddOpenIddict().AddValidation(validation =>
        {
            validation.SetIssuer(new Uri(Issuer));
            validation.AddAudiences("orchestrator");
            validation.UseSystemNetHttp();
            validation.UseAspNetCore();
        });
        _workerServices = workerServices.BuildServiceProvider();
    }

    public async Task DisposeAsync()
    {
        if (_workerServices is not null)
            await _workerServices.DisposeAsync();
        foreach (var client in _ownerClients)
            client.Dispose();
        await using var connection = await fixture.DataSource.OpenConnectionAsync();
        await using var command = new NpgsqlCommand($"DROP SCHEMA IF EXISTS \"{_schema}\" CASCADE", connection);
        await command.ExecuteNonQueryAsync();
    }

    [Fact]
    public async Task OldHttpLookupFailsClosedUnderProductionOpenIddictOutsidePipeline()
    {
        var standInContext = new DefaultHttpContext { User = Principal(), RequestServices = _workerServices };
        standInContext.Request.Headers.Authorization = "Bearer test-token";
        standInContext.Request.Headers["X-Agentweaver-Tenant"] = Tenant;

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _registrationOwner.ReadCurrentForSessionAsync(
                standInContext, Project, Run, Root, CancellationToken.None));
        Assert.Contains("OpenIddict validation context", exception.Message, StringComparison.Ordinal);
        Assert.Empty(_host.Requests);
        Assert.Equal(0, _host.NativeTurns);
    }

    [Fact]
    public async Task WorkflowWorkerWithProductionOpenIddictAdmitsOnceSendsOnceAndSavesResult()
    {
        var queue = new WorkflowGenerationWorkQueue();
        await using var routeApp = CreateRouteApplication(_jobs, queue, _projects);
        await routeApp.StartAsync();

        var runToken = CreateJwtToken(DateTimeOffset.UtcNow.AddMinutes(5));
        using var submitted = await SubmitWorkflowAsync(routeApp, "openiddict-wf-ok", runToken, _projectWriterToken);
        Assert.Equal(HttpStatusCode.Accepted, submitted.StatusCode);

        var work = await DequeueAsync(queue);
        var executor = CreateExecutor();
        _host.Job = await _jobs.ReadAsync(Project, work.JobId, CancellationToken.None);
        await executor.ExecuteAsync(work, CancellationToken.None);

        var completed = await _jobs.ReadAsync(Project, work.JobId, CancellationToken.None);
        Assert.Equal("completed", completed!.Status);
        Assert.NotNull(completed.Result);
        Assert.Null(completed.FailureCode);
        Assert.Equal(WorkflowDefinitionOrigin.Generated, completed.Result!.WorkflowDefinition.Origin);
        Assert.Equal(1, await CountAdmissionsAsync(completed.NativeRequestId));
        Assert.Single(_host.Requests);
        Assert.Equal(1, _host.NativeTurns);
        Assert.False(work.Actor.Bearer.IsUsable());
        Assert.False(work.ProjectWriterBearer.IsUsable());
    }

    [Fact]
    public async Task WorkflowWorkerWithMismatchedQueuedAuthorityFailsClosedWithoutSend()
    {
        var queue = new WorkflowGenerationWorkQueue();
        await using var routeApp = CreateRouteApplication(_jobs, queue, _projects);
        await routeApp.StartAsync();

        var runToken = CreateJwtToken(DateTimeOffset.UtcNow.AddMinutes(5));
        using var submitted = await SubmitWorkflowAsync(routeApp, "openiddict-wf-mismatch", runToken, _projectWriterToken);
        Assert.Equal(HttpStatusCode.Accepted, submitted.StatusCode);

        var queued = await DequeueAsync(queue);
        var mismatched = queued with
        {
            Actor = new RuntimeActorAuthorization(queued.Actor.Bearer, "other-tenant")
        };
        var executor = CreateExecutor();
        _host.Job = await _jobs.ReadAsync(Project, mismatched.JobId, CancellationToken.None);
        await executor.ExecuteAsync(mismatched, CancellationToken.None);

        var failed = await _jobs.ReadAsync(Project, mismatched.JobId, CancellationToken.None);
        Assert.Equal("failed", failed!.Status);
        Assert.Equal("quiesced", failed.ExecutionPhase);
        Assert.Equal("workflow_generation_failed", failed.FailureCode);
        Assert.Equal(0, await CountAdmissionsAsync(failed.NativeRequestId));
        Assert.Empty(_host.Requests);
        Assert.Equal(0, _host.NativeTurns);
        Assert.False(mismatched.Actor.Bearer.IsUsable());
        Assert.False(mismatched.ProjectWriterBearer.IsUsable());
    }

    [Theory]
    [InlineData("actor")]
    [InlineData("project-writer")]
    public async Task WorkflowWorkerFailsClosedWhenQueuedCredentialExpiresWhileHostStarts(string credentialName)
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var queue = new WorkflowGenerationWorkQueue();
        var writerToken = CreateJwtToken(clock.GetUtcNow().AddMinutes(credentialName == "project-writer" ? 5 : 20));
        _projectsHandler.ProjectWriterToken = writerToken;
        await using var routeApp = CreateRouteApplication(_jobs, queue, _projects, clock);
        await routeApp.StartAsync();

        var runToken = CreateJwtToken(clock.GetUtcNow().AddMinutes(credentialName == "actor" ? 5 : 20));
        using var submitted = await SubmitWorkflowAsync(
            routeApp, $"openiddict-wf-expire-{credentialName}", runToken, writerToken);
        Assert.Equal(HttpStatusCode.Accepted, submitted.StatusCode);

        var work = await DequeueAsync(queue);
        // Only the target credential expires while the Host starts; the other credential and registration remain valid.
        _host.OnReadiness = () => clock.Advance(TimeSpan.FromMinutes(6));
        var executor = CreateExecutor(clock);
        _host.Job = await _jobs.ReadAsync(Project, work.JobId, CancellationToken.None);
        await executor.ExecuteAsync(work, CancellationToken.None);

        var failed = await _jobs.ReadAsync(Project, work.JobId, CancellationToken.None);
        Assert.Equal("failed", failed!.Status);
        Assert.Equal("quiesced", failed.ExecutionPhase);
        Assert.Equal("workflow_generation_failed", failed.FailureCode);
        Assert.Equal(0, await CountAdmissionsAsync(failed.NativeRequestId));
        Assert.Empty(_host.Requests);
        Assert.Equal(0, _host.NativeTurns);
        Assert.False(work.Actor.Bearer.IsUsable());
        Assert.False(work.ProjectWriterBearer.IsUsable());
    }

    [Fact]
    public async Task WorkflowWorkerFailsClosedWhenProjectWriterExpiresBeforeAdmission()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var queue = new WorkflowGenerationWorkQueue();
        var writerToken = CreateJwtToken(clock.GetUtcNow().AddMinutes(5));
        _projectsHandler.ProjectWriterToken = writerToken;
        await using var routeApp = CreateRouteApplication(_jobs, queue, _projects, clock);
        await routeApp.StartAsync();

        var runToken = CreateJwtToken(clock.GetUtcNow().AddMinutes(20));
        using var submitted = await SubmitWorkflowAsync(
            routeApp, "openiddict-wf-writer-pre-admission", runToken, writerToken);
        Assert.Equal(HttpStatusCode.Accepted, submitted.StatusCode);

        var work = await DequeueAsync(queue);
        var advanceOnRegistrationRead = false;
        var registrationOwner = CreateRegistrationOwner(clock, () =>
        {
            if (advanceOnRegistrationRead)
            {
                advanceOnRegistrationRead = false;
                clock.Advance(TimeSpan.FromMinutes(6));
            }
        });
        advanceOnRegistrationRead = true;
        var executor = CreateExecutor(clock, registrationOwner);
        _host.Job = await _jobs.ReadAsync(Project, work.JobId, CancellationToken.None);
        await executor.ExecuteAsync(work, CancellationToken.None);

        var failed = await _jobs.ReadAsync(Project, work.JobId, CancellationToken.None);
        Assert.Equal("failed", failed!.Status);
        Assert.Equal("quiesced", failed.ExecutionPhase);
        Assert.Equal("workflow_generation_failed", failed.FailureCode);
        Assert.Equal(0, await CountAdmissionsAsync(failed.NativeRequestId));
        Assert.Empty(_host.Requests);
        Assert.Equal(0, _host.NativeTurns);
        Assert.False(work.Actor.Bearer.IsUsable());
        Assert.False(work.ProjectWriterBearer.IsUsable());
    }

    [Fact]
    public async Task WorkPlanWorkerWithProductionOpenIddictAdmitsOnceSendsOnceAndVerifiesMaterials()
    {
        var (workflowJobId, taskRevision) = await PrepareWorkPlanPrerequisitesAsync();
        var queue = new WorkflowGenerationWorkQueue();
        await using var routeApp = CreateRouteApplication(_jobs, queue, _projects);
        await routeApp.StartAsync();

        var runToken = CreateJwtToken(DateTimeOffset.UtcNow.AddMinutes(5));
        using var submitted = await SubmitWorkPlanAsync(
            routeApp, "openiddict-plan-ok", workflowJobId, taskRevision, runToken, _projectWriterToken);
        Assert.Equal(HttpStatusCode.Accepted, submitted.StatusCode);

        var work = await DequeueAsync(queue);
        var planJob = await _jobs.ReadPlanAsync(Project, work.JobId, CancellationToken.None);
        _host.PlanJob = planJob;
        var executor = CreateExecutor();
        await executor.ExecuteAsync(work, CancellationToken.None);

        var executed = await _jobs.ReadPlanAsync(Project, work.JobId, CancellationToken.None);
        Assert.NotNull(executed);
        // Separate #3276 defect: ParseAndValidatePlan uses CreateRunSelectionContext (empty EligibleIsolationChoices),
        // so execution stops at artifact validation after 1 admission, 1 fake Host send, and material verification.
        Assert.Equal("work_plan_generation_artifact_invalid", executed.FailureCode);
        Assert.Equal(1, await CountAdmissionsAsync(executed.NativeRequestId));
        Assert.Single(_host.Requests);
        Assert.Equal(1, _host.NativeTurns);
        Assert.False(work.Actor.Bearer.IsUsable());
        Assert.False(work.ProjectWriterBearer.IsUsable());
    }

    [Fact]
    public async Task WorkPlanWorkerWithMismatchedQueuedAuthorityFailsClosedWithoutSend()
    {
        var (workflowJobId, taskRevision) = await PrepareWorkPlanPrerequisitesAsync();
        var queue = new WorkflowGenerationWorkQueue();
        await using var routeApp = CreateRouteApplication(_jobs, queue, _projects);
        await routeApp.StartAsync();

        var runToken = CreateJwtToken(DateTimeOffset.UtcNow.AddMinutes(5));
        using var submitted = await SubmitWorkPlanAsync(
            routeApp, "openiddict-plan-mismatch", workflowJobId, taskRevision, runToken, _projectWriterToken);
        Assert.Equal(HttpStatusCode.Accepted, submitted.StatusCode);

        var queued = await DequeueAsync(queue);
        var mismatched = queued with
        {
            Actor = new RuntimeActorAuthorization(queued.Actor.Bearer, "other-tenant")
        };
        _host.PlanJob = await _jobs.ReadPlanAsync(Project, mismatched.JobId, CancellationToken.None);
        var executor = CreateExecutor();
        await executor.ExecuteAsync(mismatched, CancellationToken.None);

        var failed = await _jobs.ReadPlanAsync(Project, mismatched.JobId, CancellationToken.None);
        Assert.Equal("failed", failed!.Status);
        Assert.Equal("quiesced", failed.ExecutionPhase);
        Assert.Equal("work_plan_generation_failed", failed.FailureCode);
        Assert.Equal(0, await CountAdmissionsAsync(failed.NativeRequestId));
        Assert.Empty(_host.Requests);
        Assert.Equal(0, _host.NativeTurns);
        Assert.False(mismatched.Actor.Bearer.IsUsable());
        Assert.False(mismatched.ProjectWriterBearer.IsUsable());
    }

    [Theory]
    [InlineData("actor")]
    [InlineData("project-writer")]
    public async Task WorkPlanWorkerFailsClosedWhenQueuedCredentialExpiresWhileHostStarts(string credentialName)
    {
        var (workflowJobId, taskRevision) = await PrepareWorkPlanPrerequisitesAsync();
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var queue = new WorkflowGenerationWorkQueue();
        var writerToken = CreateJwtToken(clock.GetUtcNow().AddMinutes(credentialName == "project-writer" ? 5 : 20));
        _projectsHandler.ProjectWriterToken = writerToken;
        await using var routeApp = CreateRouteApplication(_jobs, queue, _projects, clock);
        await routeApp.StartAsync();

        var runToken = CreateJwtToken(clock.GetUtcNow().AddMinutes(credentialName == "actor" ? 5 : 20));
        using var submitted = await SubmitWorkPlanAsync(
            routeApp, $"openiddict-plan-expire-{credentialName}",
            workflowJobId, taskRevision, runToken, writerToken);
        Assert.Equal(HttpStatusCode.Accepted, submitted.StatusCode);

        var work = await DequeueAsync(queue);
        _host.PlanJob = await _jobs.ReadPlanAsync(Project, work.JobId, CancellationToken.None);
        // Only the target credential expires while the Host starts; the other credential and registration remain valid.
        _host.OnReadiness = () => clock.Advance(TimeSpan.FromMinutes(6));
        var executor = CreateExecutor(clock);
        await executor.ExecuteAsync(work, CancellationToken.None);

        var failed = await _jobs.ReadPlanAsync(Project, work.JobId, CancellationToken.None);
        Assert.Equal("failed", failed!.Status);
        Assert.Equal("quiesced", failed.ExecutionPhase);
        Assert.Equal("work_plan_generation_failed", failed.FailureCode);
        Assert.Equal(0, await CountAdmissionsAsync(failed.NativeRequestId));
        Assert.Empty(_host.Requests);
        Assert.Equal(0, _host.NativeTurns);
        Assert.False(work.Actor.Bearer.IsUsable());
        Assert.False(work.ProjectWriterBearer.IsUsable());
    }

    [Fact]
    public async Task WorkPlanWorkerFailsClosedWhenProjectWriterExpiresBeforeAdmission()
    {
        var (workflowJobId, taskRevision) = await PrepareWorkPlanPrerequisitesAsync();
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var queue = new WorkflowGenerationWorkQueue();
        var writerToken = CreateJwtToken(clock.GetUtcNow().AddMinutes(5));
        _projectsHandler.ProjectWriterToken = writerToken;
        await using var routeApp = CreateRouteApplication(_jobs, queue, _projects, clock);
        await routeApp.StartAsync();

        var runToken = CreateJwtToken(clock.GetUtcNow().AddMinutes(20));
        using var submitted = await SubmitWorkPlanAsync(
            routeApp, "openiddict-plan-writer-pre-admission",
            workflowJobId, taskRevision, runToken, writerToken);
        Assert.Equal(HttpStatusCode.Accepted, submitted.StatusCode);

        var work = await DequeueAsync(queue);
        _host.PlanJob = await _jobs.ReadPlanAsync(Project, work.JobId, CancellationToken.None);
        var advanceOnRegistrationRead = false;
        var registrationOwner = CreateRegistrationOwner(clock, () =>
        {
            if (advanceOnRegistrationRead)
            {
                advanceOnRegistrationRead = false;
                clock.Advance(TimeSpan.FromMinutes(6));
            }
        });
        advanceOnRegistrationRead = true;
        var executor = CreateExecutor(clock, registrationOwner);
        await executor.ExecuteAsync(work, CancellationToken.None);

        var failed = await _jobs.ReadPlanAsync(Project, work.JobId, CancellationToken.None);
        Assert.Equal("failed", failed!.Status);
        Assert.Equal("quiesced", failed.ExecutionPhase);
        Assert.Equal("work_plan_generation_actor_expired", failed.FailureCode);
        Assert.Equal(0, await CountAdmissionsAsync(failed.NativeRequestId));
        Assert.Empty(_host.Requests);
        Assert.Equal(0, _host.NativeTurns);
        Assert.False(work.Actor.Bearer.IsUsable());
        Assert.False(work.ProjectWriterBearer.IsUsable());
    }

    private async Task<(Guid WorkflowJobId, long TaskRevision)> PrepareWorkPlanPrerequisitesAsync()
    {
        var queue = new WorkflowGenerationWorkQueue();
        await using var routeApp = CreateRouteApplication(_jobs, queue, _projects);
        await routeApp.StartAsync();

        var runToken = CreateJwtToken(DateTimeOffset.UtcNow.AddMinutes(10));
        using var submitted = await SubmitWorkflowAsync(routeApp, "prereq-workflow", runToken, _projectWriterToken);
        Assert.Equal(HttpStatusCode.Accepted, submitted.StatusCode);

        var work = await DequeueAsync(queue);
        _host.Job = await _jobs.ReadAsync(Project, work.JobId, CancellationToken.None);
        await CreateExecutor().ExecuteAsync(work, CancellationToken.None);

        var workflowJob = (await _jobs.ReadAsync(Project, work.JobId, CancellationToken.None))!;
        Assert.Equal("completed", workflowJob.Status);
        var definition = workflowJob.Result!.WorkflowDefinition;
        _host.ClearRecordedTurns();

        var identity = new SessionIdentity(Project, Run, Root);
        var outcome = new CoordinatorOutcomeSpecification(
            "outcome-1",
            "Create a text-only work plan.",
            "A validated work plan is available.",
            "Single backlog task.",
            "No tool writes.",
            []);
        var current = await _decisions.ReadCurrentAsync(_actor, identity, _selection, CancellationToken.None);
        var proposeOutcome = CoordinatorDecisionFlow.ProposeOutcomeSpec(
            current.State, outcome, "outcome-req-1", Subject);
        Assert.True(proposeOutcome.IsSuccess);
        await _decisions.PersistTransitionAsync(
            _actor, identity, _selection, current.StateVersion,
            "propose-outcome-1", "outcome-req-1", "proposeOutcome",
            WorkflowGenerationJobStore.Hash("proposeOutcome"),
            proposeOutcome.State!, true, [], null, null, null, CancellationToken.None);
        current = await _decisions.ReadCurrentAsync(_actor, identity, _selection, CancellationToken.None);

        var confirmOutcome = current.State.ApplyGateAnswer(new CoordinatorGateAnswer(
            current.State.PendingGate!.RequestId,
            Subject,
            current.State.Fence,
            CoordinatorGateChoices.Approve,
            null));
        Assert.Equal(CoordinatorGateAnswerStatus.Accepted, confirmOutcome.Status);
        await _decisions.PersistTransitionAsync(
            _actor, identity, _selection, current.StateVersion,
            "confirm-outcome-1", current.State.PendingGate.RequestId, "confirmOutcome",
            WorkflowGenerationJobStore.Hash("confirmOutcome"),
            confirmOutcome.State!, true, [], null, null, null, CancellationToken.None);
        current = await _decisions.ReadCurrentAsync(_actor, identity, _selection, CancellationToken.None);

        var workflowCatalog = CoordinatorWorkflowCatalog.ForSelection(_selection.Selection, definition);
        var selectWorkflow = CoordinatorDecisionFlow.SelectWorkflow(
            current.State, workflowCatalog, definition.Id, "workflow-req-1", Subject);
        Assert.True(selectWorkflow.IsSuccess);
        await _decisions.PersistTransitionAsync(
            _actor, identity, _selection, current.StateVersion,
            "select-workflow-1", "workflow-req-1", "selectWorkflow",
            WorkflowGenerationJobStore.Hash("selectWorkflow"),
            selectWorkflow.State!, true, [], null, null, null, CancellationToken.None);
        current = await _decisions.ReadCurrentAsync(_actor, identity, _selection, CancellationToken.None);

        var confirmWorkflow = current.State.ApplyGateAnswer(new CoordinatorGateAnswer(
            current.State.PendingGate!.RequestId,
            Subject,
            current.State.Fence,
            CoordinatorGateChoices.Approve,
            null));
        Assert.Equal(CoordinatorGateAnswerStatus.Accepted, confirmWorkflow.Status);
        await _decisions.PersistTransitionAsync(
            _actor, identity, _selection, current.StateVersion,
            "confirm-workflow-1", current.State.PendingGate.RequestId, "confirmWorkflow",
            WorkflowGenerationJobStore.Hash("confirmWorkflow"),
            confirmWorkflow.State!, true, [], null, null, null, CancellationToken.None);
        current = await _decisions.ReadCurrentAsync(_actor, identity, _selection, CancellationToken.None);
        _decisionVersion = current.StateVersion;

        var graph = await _backlog.ReadGraphAsync(Project, CancellationToken.None);
        Assert.True(graph.IsSuccess);
        var addResult = await _backlog.AddTaskAsync(
            new BacklogTaskReference(Project, TaskId),
            new BacklogTaskContent("Draft plan", "Create a text-only work plan."),
            graph.Value!.Revision, CancellationToken.None);
        Assert.True(
            addResult.IsSuccess,
            string.Join("; ", addResult.Issues.Select(issue => $"{issue.Code}: {issue.Message}")));
        var createdTask = addResult.Value!.Tasks.Single(t => t.Reference.TaskId == TaskId);
        var taskResult = await _backlog.SetTaskContentAsync(
            new BacklogTaskReference(Project, TaskId),
            new BacklogTaskContent("Draft plan", "Create a text-only work plan for the open step."),
            addResult.Value.Revision, createdTask.Revision, CancellationToken.None);
        Assert.True(
            taskResult.IsSuccess,
            string.Join("; ", taskResult.Issues.Select(issue => $"{issue.Code}: {issue.Message}")));
        var task = taskResult.Value!.Tasks.Single(t => t.Reference.TaskId == TaskId);
        return (workflowJob.JobId, task.Revision);
    }

    private RuntimeRegistrationOwner CreateRegistrationOwner(
        TimeProvider timeProvider, Action? onEnvironmentRead = null)
    {
        var catalog = ProviderCatalog.Create([], [], []).Value!;
        var contexts = new CoordinatorRunSelectionContextStore(
            fixture.DataSource, _schema, catalog, new ProviderResolver(catalog), []);
        var checkpoints = new PostgresMafCheckpointStore(fixture.DataSource, _schema, null);
        var registrationStore = new RuntimeRegistrationStore(fixture.DataSource, _schema, timeProvider);
        return new RuntimeRegistrationOwner(
            _options, _projects, _sessions, _decisions, contexts, checkpoints, registrationStore,
            new RuntimeEnvironmentContextClient(
                Client(new FixedHandler(request =>
                {
                    onEnvironmentRead?.Invoke();
                    return PlacementResponse(request, _placement);
                })),
                new RuntimeRegistrationOwnerOptions(new Uri("https://environment.test/"))),
            timeProvider);
    }

    private WorkflowGenerationExecutor CreateExecutor(
        TimeProvider? timeProvider = null,
        RuntimeRegistrationOwner? registrationOwner = null) =>
        new(
            _jobs,
            _projects,
            _sessions,
            _decisions,
            registrationOwner ?? _registrationOwner,
            _actionGrants,
            _events,
            new HostClientFactory(_host),
            timeProvider ?? TimeProvider.System,
            _workerServices,
            NullLogger<WorkflowGenerationExecutor>.Instance);

    private WebApplication CreateRouteApplication(
        WorkflowGenerationJobStore jobs,
        WorkflowGenerationWorkQueue queue,
        ProjectsRunSelectionClient projects,
        TimeProvider? timeProvider = null)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddAuthentication("test").AddScheme<AuthenticationSchemeOptions, TestAuthentication>(
            "test", _ => { });
        builder.Services.AddAuthorization();
        builder.Services.AddSingleton(_options);
        builder.Services.AddSingleton(projects);
        builder.Services.AddSingleton(_sessions);
        builder.Services.AddSingleton(_decisions);
        builder.Services.AddSingleton(_registrationOwner);
        builder.Services.AddSingleton(_backlog);
        builder.Services.AddSingleton(jobs);
        builder.Services.AddSingleton(queue);
        builder.Services.AddSingleton(timeProvider ?? TimeProvider.System);
        var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapWorkflowGenerationEndpoints();
        return app;
    }

    private async Task<HttpResponseMessage> SubmitWorkflowAsync(
        WebApplication app,
        string key,
        string runBearer,
        string projectWriterBearer)
    {
        using var client = app.GetTestClient();
        using var message = new HttpRequestMessage(HttpMethod.Post, $"/api/projects/{Project}/workflows/generate")
        {
            Content = JsonContent.Create(
                new GenerateProjectWorkflowRequest(Run, Root, _decisionVersion, "Create a workflow."),
                options: JsonOptions)
        };
        message.Headers.Authorization = new("Bearer", runBearer);
        message.Headers.Add("X-Agentweaver-Tenant", Tenant);
        message.Headers.Add("X-Agentweaver-Project-Authorization", "Bearer " + projectWriterBearer);
        message.Headers.Add("Idempotency-Key", key);
        return await client.SendAsync(message);
    }

    private async Task<HttpResponseMessage> SubmitWorkPlanAsync(
        WebApplication app,
        string key,
        Guid workflowJobId,
        long taskRevision,
        string runBearer,
        string projectWriterBearer)
    {
        using var client = app.GetTestClient();
        using var message = new HttpRequestMessage(HttpMethod.Post, $"/api/projects/{Project}/workflows/plans/generate")
        {
            Content = JsonContent.Create(
                new GenerateProjectWorkPlanRequest(Run, Root, _decisionVersion, workflowJobId, TaskId, taskRevision),
                options: JsonOptions)
        };
        message.Headers.Authorization = new("Bearer", runBearer);
        message.Headers.Add("X-Agentweaver-Tenant", Tenant);
        message.Headers.Add("X-Agentweaver-Project-Authorization", "Bearer " + projectWriterBearer);
        message.Headers.Add("Idempotency-Key", key);
        return await client.SendAsync(message);
    }

    private static async Task<WorkflowGenerationWork> DequeueAsync(WorkflowGenerationWorkQueue queue)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var reader = queue.ReadAllAsync(deadline.Token).GetAsyncEnumerator();
        Assert.True(await reader.MoveNextAsync());
        return reader.Current;
    }

    private async Task<int> CountAdmissionsAsync(Guid requestId)
    {
        await using var connection = await fixture.DataSource.OpenConnectionAsync();
        await using var command = new NpgsqlCommand($"""
            SELECT COUNT(*)::int
            FROM "{_schema}".maf_root_model_turn_admissions
            WHERE project_id = @project AND run_id = @run AND request_id = @request
            """, connection);
        command.Parameters.AddWithValue("project", Project);
        command.Parameters.AddWithValue("run", Run);
        command.Parameters.AddWithValue("request", requestId);
        return (int)(await command.ExecuteScalarAsync())!;
    }

    private HttpClient Client(HttpMessageHandler handler)
    {
        var client = new HttpClient(handler);
        _ownerClients.Add(client);
        return client;
    }

    private static ClaimsPrincipal Principal() => new(new ClaimsIdentity(
    [
        new Claim("sub", Subject), new Claim("iss", Issuer),
        new Claim("aud", "orchestrator"), new Claim("aud", "projects"), new Claim("aud", "events"),
        new Claim("project_id", Project), new Claim("run_id", Run),
        new Claim("scope", "api.read projects.orchestrator")
    ], "test"));

    private static string CreateJwtToken(DateTimeOffset expiresAt) =>
        new JwtSecurityTokenHandler().WriteToken(new JwtSecurityToken(
            issuer: Issuer,
            audience: "projects",
            claims: [new Claim("sub", Subject), new Claim("jti", Guid.NewGuid().ToString("N"))],
            notBefore: expiresAt.AddMinutes(-10).UtcDateTime,
            expires: expiresAt.UtcDateTime));

    private static HttpResponseMessage PlacementResponse(
        HttpRequestMessage request, EnvironmentRuntimeBootstrapContext placement)
    {
        if (request.RequestUri!.AbsolutePath.EndsWith("/readiness", StringComparison.Ordinal))
        {
            var readiness = new EnvironmentRuntimeReadinessContext(
                1,
                placement,
                DateTimeOffset.UtcNow.AddMinutes(-1),
                new SandboxObservation(
                    placement.Resource,
                    SandboxObservedState.Ready,
                    placement.ProviderFencingGeneration,
                    true,
                    true,
                    1,
                    [
                        new(SandboxStartupPhase.Scheduled, 1, DateTimeOffset.UtcNow.AddSeconds(-5)),
                        new(SandboxStartupPhase.ImageReady, 1, DateTimeOffset.UtcNow.AddSeconds(-4),
                            placement.Image!.Digest, placement.Image.CompressedPullBytes),
                        new(SandboxStartupPhase.Started, 1, DateTimeOffset.UtcNow.AddSeconds(-3)),
                        new(SandboxStartupPhase.Configured, 1, DateTimeOffset.UtcNow.AddSeconds(-2)),
                        new(SandboxStartupPhase.Ready, 1, DateTimeOffset.UtcNow.AddSeconds(-1))
                    ]),
                new SandboxStartupTimeBudgets(300, 90, 30, 30, 180, 600),
                "/workspace")
            {
                HostRoute = new RuntimeHostRoute(1, RuntimeHostRouteMode.Direct)
            };
            return Response(request, readiness);
        }
        return Response(request, placement);
    }

    private static HttpResponseMessage Response<T>(HttpRequestMessage request, T body) =>
        new(HttpStatusCode.OK)
        {
            RequestMessage = request,
            Content = JsonContent.Create(body, options: JsonOptions),
            Headers = { CacheControl = new() { NoStore = true } }
        };

    private sealed class TestAuthentication(
        IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var bearer = Request.Headers.Authorization.ToString();
            var rawToken = bearer.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
                ? bearer["Bearer ".Length..].Trim()
                : string.Empty;
            var expiresAt = new JwtSecurityTokenHandler().ReadJwtToken(rawToken).ValidTo;
            var properties = new AuthenticationProperties
            {
                ExpiresUtc = new DateTimeOffset(expiresAt, TimeSpan.Zero)
            };
            var identity = new ClaimsIdentity(Principal().Claims, "test");
            return Task.FromResult(AuthenticateResult.Success(
                new AuthenticationTicket(new ClaimsPrincipal(identity), properties, "test")));
        }
    }

    private sealed class FixedAuthentication : IAuthenticationService
    {
        public Task<AuthenticateResult> AuthenticateAsync(HttpContext context, string? scheme) =>
            Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(
                Principal(),
                new AuthenticationProperties { ExpiresUtc = DateTimeOffset.UtcNow.AddMinutes(5) },
                "test")));

        public Task ChallengeAsync(HttpContext context, string? scheme, AuthenticationProperties? properties) =>
            Task.CompletedTask;
        public Task ForbidAsync(HttpContext context, string? scheme, AuthenticationProperties? properties) =>
            Task.CompletedTask;
        public Task SignInAsync(HttpContext context, string? scheme, ClaimsPrincipal principal, AuthenticationProperties? properties) =>
            Task.CompletedTask;
        public Task SignOutAsync(HttpContext context, string? scheme, AuthenticationProperties? properties) =>
            Task.CompletedTask;
    }

    private sealed class ProjectsHandler(AuthorizedRunSelection selection, string projectWriterToken) : HttpMessageHandler
    {
        public string ProjectWriterToken { get; set; } = projectWriterToken;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri!.AbsolutePath == "/api/authorization/context")
            {
                var context = request.Headers.Authorization?.Parameter == ProjectWriterToken
                    ? new ProjectsAuthorizationContext(
                        1, Issuer, Subject, Tenant, 1, null, null,
                        [new ProjectsAuthority("project", Project, [new("writeProjects", 1)])])
                    : selection.Authorization;
                return Task.FromResult(Response(request, context));
            }
            return Task.FromResult(Response(request, selection.Selection.Snapshot));
        }
    }

    private sealed class FixedHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }

    private sealed class HostClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class MaterialHandler : HttpMessageHandler
    {
        public Dictionary<Guid, SessionMaterialReadResult> Results { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var segments = request.RequestUri!.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
            var eventId = Guid.Parse(segments[^2]);
            return Task.FromResult(Response(request, Results[eventId]));
        }
    }

    private sealed class HostHandler(RuntimeRegistration registration, MaterialHandler materials) : HttpMessageHandler
    {
        private readonly RuntimeGrantReceipt _sourceGrant = new(
            Guid.NewGuid(), registration.RuntimeInstanceId, registration.Revision, 1, Issuer,
            RuntimeCredentialPurpose.Observe, registration.Binding.ObservationEndpoint, RuntimeCredentialState.Active,
            RuntimeContractValidation.RegistrationHash(registration), registration.ExpiresAt, DateTimeOffset.UtcNow);

        public WorkflowGenerationJob? Job { get; set; }
        public WorkPlanGenerationJob? PlanJob { get; set; }
        public Action? OnReadiness { get; set; }
        public List<Guid> Requests { get; } = [];
        public int NativeTurns { get; private set; }

        public void ClearRecordedTurns()
        {
            Requests.Clear();
            NativeTurns = 0;
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/readiness", StringComparison.Ordinal))
            {
                OnReadiness?.Invoke();
                var phases = Enum.GetValues<SandboxStartupPhase>()
                    .Select(phase => new SandboxStartupPhaseObservation(
                        phase, 1, DateTimeOffset.UtcNow,
                        phase == SandboxStartupPhase.ImageReady ? registration.Binding.Image!.Digest : null,
                        phase == SandboxStartupPhase.ImageReady ? registration.Binding.Image!.CompressedPullBytes : null))
                    .ToImmutableArray();
                return Response(request, new RuntimeHostReadinessReceipt(
                    1, registration.RuntimeInstanceId, registration.Revision,
                    registration.Binding.ExecutionFence, registration.Binding.Image!, phases, _sourceGrant));
            }

            var send = (await request.Content!.ReadFromJsonAsync<RuntimeA2ASendRequest>(JsonOptions, cancellationToken))!;
            Requests.Add(send.Message.MessageId);
            NativeTurns++;

            var isPlan = PlanJob is not null && send.Message.MessageId == PlanJob.NativeRequestId;
            var job = isPlan ? PlanJob!.ToCommon() : Job!;
            var output = isPlan
                ? JsonSerializer.Serialize(new WorkPlan(
                    "plan-openiddict-1",
                    "wf-openiddict-1",
                    "1",
                    "1",
                    [WorkflowTestData.Item(
                        "item-1",
                        stepId: "step-1",
                        role: "planner",
                        agent: "planner-1",
                        phase: "plan",
                        modelSelection: registration.Binding.ModelSelectionReference!,
                        providerId: "sandbox",
                        isolationChoice: "worktree")]),
                    JsonOptions)
                : JsonSerializer.Serialize(new WorkflowDefinition(
                    "wf-openiddict-1", "1", "1", WorkflowDefinitionOrigin.Generated, 8,
                    [WorkflowTestData.Open(
                        "step-1", 0, [],
                        roles: ["planner"],
                        phases: ["plan"],
                        isolationChoices: ["worktree"],
                        requiredCapabilities: [])]),
                    JsonOptions);

            var completion = WorkflowGenerationJobStorePostgresTests.CreateCompletion(
                job, registration, _sourceGrant, output);
            materials.Results[completion.UserMaterial.EventId] =
                new(completion.UserMaterial, Encoding.UTF8.GetBytes(job.Prompt));
            materials.Results[completion.AssistantMaterial.EventId] =
                new(completion.AssistantMaterial, Encoding.UTF8.GetBytes(output));
            materials.Results[completion.CacheMaterial.EventId] =
                new(completion.CacheMaterial, "cache"u8.ToArray());
            return Response(request, new RuntimeA2AResponse(
                "message", Guid.NewGuid(), RuntimeContractValidation.NativeSessionId(registration.Binding),
                "agent", [new("text", output)])
            {
                RootCompletion = completion
            });
        }
    }

    private sealed class ManualTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        private DateTimeOffset _utcNow = utcNow;
        public override DateTimeOffset GetUtcNow() => _utcNow;
        public void Advance(TimeSpan by) => _utcNow = _utcNow.Add(by);
    }
}
