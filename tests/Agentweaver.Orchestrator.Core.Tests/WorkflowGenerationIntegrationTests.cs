using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.IdentityModel.Tokens.Jwt;
using Agentweaver.Abstractions;
using Agentweaver.AgentRuntime;
using Agentweaver.Identity;
using Agentweaver.Orchestrator;
using Agentweaver.Policy.Acs;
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
using Xunit;

namespace Agentweaver.Orchestrator.Core.Tests;

[Collection("Coordination PostgreSQL")]
public sealed class WorkflowGenerationIntegrationTests(CoordinationPostgresFixture fixture) : IAsyncLifetime
{
    private const string Project = "workflow-project";
    private const string Run = "workflow-run";
    private const string Tenant = "workflow-tenant";
    private const string Issuer = "https://identity.example/";
    private const string Subject = "6294c6de-f698-43d2-8dcb-d29cb289e671";
    private const string Root = "root";
    private readonly string _schema = "workflow_integration_" + Guid.NewGuid().ToString("N");
    private readonly CoordinationActor _actor = new(Issuer, Subject);
    private readonly WorkflowGenerationWorkQueue _queue = new();
    private WebApplication _app = null!;
    private WorkflowGenerationJobStore _jobs = null!;
    private WorkflowGenerationExecutor _executor = null!;
    private HostHandler _host = null!;
    private MaterialHandler _materials = null!;
    private AuthorizedRunSelection _selection = null!;
    private OrchestratorOptions _options = null!;
    private CoordinationOwnerStore _sessions = null!;
    private CoordinatorDecisionOwnerStore _decisions = null!;
    private RuntimeRegistrationOwner _registrationOwner = null!;
    private RuntimeRegistration _registration = null!;
    private EnvironmentRuntimeBootstrapContext _placement = null!;
    private ProjectsRunSelectionClient _projects = null!;
    private ProjectsHandler _projectsHandler = null!;
    private string _projectWriterToken = null!;
    private long _decisionVersion;
    private readonly List<HttpClient> _ownerClients = [];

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
        var selection = new AuthorizedRunSelection(
            new EffectiveRunSelection(Project, Run, 1, 1, 1, "context-v1", snapshot),
            new ProjectsAuthorizationContext(1, Issuer, Subject, Tenant, 1, Project, Run,
                [new ProjectsAuthority("project", Project,
                    [new("acceptRunSelection", 1), new("readRunSelection", 1)])]));
        _selection = selection;
        var options = new OrchestratorOptions(
            Issuer, "orchestrator", "https://projects.test/", "projects",
            "https://events.test/", "events", _schema);
        _options = options;
        _projectWriterToken = CreateProjectWriterToken();
        _projectsHandler = new ProjectsHandler(selection, _projectWriterToken);
        var projects = new ProjectsRunSelectionClient(
            Client(_projectsHandler), options,
            new ReviewedRemoteToolSnapshotStore(fixture.DataSource, _schema));
        _projects = projects;
        var catalog = ProviderCatalog.Create([], [], []).Value!;
        var contexts = new CoordinatorRunSelectionContextStore(
            fixture.DataSource, _schema, catalog, new ProviderResolver(catalog), []);
        var decisions = new CoordinatorDecisionOwnerStore(fixture.DataSource, _schema, contexts);
        _decisions = decisions;
        var sessions = new CoordinationOwnerStore(fixture.DataSource, _schema, TimeProvider.System, decisions);
        _sessions = sessions;
        var checkpoints = new PostgresMafCheckpointStore(fixture.DataSource, _schema, null);
        var accepted = await sessions.AcceptRootAsync(_actor, selection, Root, CancellationToken.None);
        var identity = new SessionIdentity(Project, Run, Root);
        _decisionVersion = (await decisions.InitializeRootAsync(_actor, identity, selection, CancellationToken.None))
            .StateVersion;

        using var ownerServices = new ServiceCollection()
            .AddSingleton<IAuthenticationService>(new FixedAuthentication())
            .BuildServiceProvider();
        var ownerContext = new DefaultHttpContext { User = Principal(), RequestServices = ownerServices };
        ownerContext.Request.Headers.Authorization = "Bearer test-token";
        ownerContext.Request.Headers["X-Agentweaver-Tenant"] = Tenant;
        var owner = await CoordinationEndpoints.ReadRuntimeOwnerContextCoreAsync(
            Project, Run, Root, ownerContext, options, projects, sessions, decisions,
            contexts, checkpoints, CancellationToken.None, allowCoordinatorRoot: true);
        var binding = new RuntimeBinding(
            owner.ActorIssuer, owner.ActorId, owner.TenantId, owner.ProjectId, owner.RunId, owner.SessionId,
            owner.AgentId, owner.TurnId, owner.ProjectRevision, owner.ProjectConfigurationRevision,
            owner.PlatformRuntimeRevision, owner.ContextRevision, owner.AcceptedSelectionHash,
            accepted.ExecutionFence,
            RuntimeRunStartKeys.EnvironmentId(Tenant, Project, Run, Root, owner.AcceptedSelectionHash),
            "placement", 1, "profile",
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
        var expires = DateTimeOffset.UtcNow.AddMinutes(10);
        expires = new DateTimeOffset(expires.UtcTicks - expires.UtcTicks % 10, TimeSpan.Zero);
        var registrations = new RuntimeRegistrationStore(fixture.DataSource, _schema, TimeProvider.System);
        var registration = await registrations.RegisterAsync(binding, expires, CancellationToken.None);
        _placement = new EnvironmentRuntimeBootstrapContext(
            1, Tenant, Project, Run, binding.EnvironmentId, 1, 1, 1, 1, registration.ExpiresAt,
            new(ProviderSeam.Sandbox, "sandbox", "placement", 1),
            new(Guid.NewGuid()), new("placement"), "profile", binding.ConfigureEndpoint, binding.ObservationEndpoint)
        {
            RuntimeOwnerContext = owner,
            Image = binding.Image
        };
        var registrationOwner = new RuntimeRegistrationOwner(
            options, projects, sessions, decisions, contexts, checkpoints, registrations,
            new RuntimeEnvironmentContextClient(
                Client(new FixedHandler(request => PlacementResponse(request, _placement))),
                new RuntimeRegistrationOwnerOptions(new Uri("https://environment.test/"))),
            TimeProvider.System);
        _registrationOwner = registrationOwner;
        _registration = registration;
        _jobs = new WorkflowGenerationJobStore(fixture.DataSource, _schema);
        _materials = new MaterialHandler();
        _host = new HostHandler(registration, _materials);
        var events = new EventsAddressedMessageClient(
            Client(_materials), options, new HttpContextAccessor());
        var actionGrants = new ExecutableActionGrantOwnerStore(
            fixture.DataSource, options, TimeProvider.System, projects, new HttpContextAccessor());

        _app = CreateTestApplication(_jobs, _queue, projects);
        await _app.StartAsync();
        _executor = new WorkflowGenerationExecutor(
            _jobs, projects, sessions, decisions, registrationOwner, actionGrants, events,
            new HostClientFactory(_host), TimeProvider.System, _app.Services,
            NullLogger<WorkflowGenerationExecutor>.Instance);
    }

    public async Task DisposeAsync()
    {
        if (_app is not null)
            await _app.DisposeAsync();
        foreach (var client in _ownerClients)
            client.Dispose();
        await using var connection = await fixture.DataSource.OpenConnectionAsync();
        await using var command = new NpgsqlCommand($"DROP SCHEMA IF EXISTS \"{_schema}\" CASCADE", connection);
        await command.ExecuteNonQueryAsync();
    }

    [Fact]
    public async Task FullQueueReturnsRetryableErrorAndSameRequestEventuallyCompletes()
    {
        var fillerCredential = new SecretCredential("filler", DateTimeOffset.UtcNow.AddMinutes(5));
        var filler = new WorkflowGenerationWork(
            Project, Run, Root, _actor, Principal(), new(fillerCredential, Tenant),
            new SecretCredential("project-filler", DateTimeOffset.UtcNow.AddMinutes(5)), Guid.NewGuid());
        for (var index = 0; index < 64; index++)
            Assert.True(_queue.TryEnqueue(filler));

        using var first = await SubmitAsync("queue-full");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, first.StatusCode);
        Assert.Contains("workflow_generation_queue_full", await first.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        var stored = await _jobs.ReadByIdempotencyKeyAsync(
            Tenant, Project, Issuer, Subject, "queue-full", CancellationToken.None);
        Assert.NotNull(stored);
        Assert.Equal("queued", stored.Status);

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var reader = _queue.ReadAllAsync(deadline.Token).GetAsyncEnumerator();
        Assert.True(await reader.MoveNextAsync());
        using var retry = await SubmitAsync("queue-full");
        Assert.Equal(HttpStatusCode.Accepted, retry.StatusCode);
        var envelope = await retry.Content.ReadFromJsonAsync<WorkflowGenerationJobEnvelope>(JsonOptions);
        Assert.NotNull(envelope);
        Assert.Equal(stored.JobId, envelope.JobId);
        Assert.Equal("queued", envelope.Status);

        WorkflowGenerationWork? scheduled = null;
        for (var index = 0; index < 64; index++)
        {
            Assert.True(await reader.MoveNextAsync());
            if (reader.Current.JobId == stored.JobId)
                scheduled = reader.Current;
        }
        Assert.NotNull(scheduled);
        fillerCredential.Invalidate();
        filler.ProjectWriterBearer.Invalidate();
        await ExecuteAsync(scheduled);
        using var status = await GetStatusAsync(stored.JobId);
        Assert.Equal(HttpStatusCode.OK, status.StatusCode);
        var completed = await status.Content.ReadFromJsonAsync<WorkflowGenerationJobEnvelope>(JsonOptions);
        Assert.True(completed!.Status == "completed",
            $"Status: {completed.Status}; failure: {completed.Failure?.Code}; host requests: {_host.Requests.Count}");
        Assert.NotNull(completed.Artifact);
        Assert.Null(completed.Failure);
        using var resultResponse = await GetResultAsync(stored.JobId);
        var result = await resultResponse.Content.ReadFromJsonAsync<WorkflowGenerationJobResult>(JsonOptions);
        Assert.Equal(HttpStatusCode.OK, resultResponse.StatusCode);
        Assert.Equal(stored.JobId, result!.JobId);
        Assert.Equal(stored.NativeRequestId, result.NativeCompletion.RequestId);
        Assert.Equal(WorkflowDefinitionOrigin.Generated, result.WorkflowDefinition.Origin);
        Assert.Equal(completed.Artifact!.ArtifactId, result.ArtifactId);
        Assert.Equal(1, _host.NativeTurns);
    }

    [Fact]
    public async Task DefaultPlatformPolicyAllowsOneFakeProviderSendDraftAndCompletionAndBlocksCurrentOrAcceptedCustomDeny()
    {
        var opaPath = Environment.GetEnvironmentVariable("ACS_OPA_PATH")
            ?? Environment.GetEnvironmentVariable("AGENTWEAVER_TEST_OPA_PATH");
        if (!OperatingSystem.IsLinux() || string.IsNullOrWhiteSpace(opaPath) || !File.Exists(opaPath))
            return;

        var workRoot = Path.Combine(Path.GetTempPath(), "agentweaver-wf-default-policy-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(workRoot);
        try
        {
            var evaluator = new NativeAcsPolicyEvaluator(new NativeAcsArtifactValidator(opaPath), workRoot);
            var defaultArtifact = NativeAcsUnifiedPolicyProfile.DefaultPlatformPolicyArtifact;
            var defaultFiles = defaultArtifact.Files.ToDictionary(file => file.RelativePath, StringComparer.Ordinal);
            var projectDenyArtifact = NativeAcsUnifiedPolicyProfile.CreateProjectArtifact(
                Encoding.UTF8.GetString(defaultFiles["policy/actions/data.json"].Bytes.AsSpan()),
                JsonSerializer.Serialize(new
                {
                    rules = new[]
                    {
                        new
                        {
                            effect = "deny",
                            model_selection_reference = "byok-model",
                            model_id = "gpt-5.4",
                            source_mode = "byok",
                            provider_type = "azure",
                            provider_id = (string?)null,
                            configuration_revision = "1",
                            configuration_hash = new string('a', 64),
                        },
                    },
                }),
                Encoding.UTF8.GetString(defaultFiles["policy/guardrails/data.json"].Bytes.AsSpan()),
                Encoding.UTF8.GetString(defaultFiles["policy/tool_permissions/data.json"].Bytes.AsSpan()),
                Encoding.UTF8.GetString(defaultFiles["policy/skills/data.json"].Bytes.AsSpan()));

            var pin = new RuntimeModelBindingPin(
                RuntimeModelBindingPin.CurrentContractVersion,
                "byok-model",
                "gpt-5.4",
                ModelSourceMode.Byok,
                "1",
                new string('a', 64),
                "high")
            {
                ProviderType = "azure",
            };
            var gatedSnapshot = JsonDocument.Parse($$"""
                {
                  "modelSelection": {
                    "reference": "byok-model",
                    "sourceMode": "byok",
                    "reasoningEffort": "high",
                    "modelBindingPin": {{JsonSerializer.Serialize(pin, JsonOptions)}}
                  }
                }
                """).RootElement.Clone();
            var selectionHash = RuntimeContractValidation.Hash(Encoding.UTF8.GetBytes(gatedSnapshot.GetRawText()));
            var gatedRegistration = _registration with
            {
                Binding = _registration.Binding with
                {
                    ProjectId = Project,
                    RunId = Run,
                    AcceptedSelectionHash = selectionHash,
                    ModelSelectionReference = "byok-model",
                    ModelSourceMode = ModelSourceMode.Byok,
                    ModelConnectionId = null,
                    ModelConnectionScope = null,
                    ReasoningEffort = "high",
                    ModelBindingPin = pin,
                },
            };
            var lastGateError = string.Empty;
            var gatedAccepted = new AuthorizedRunSelection(
                new EffectiveRunSelection(
                    Project,
                    Run,
                    gatedRegistration.Binding.ProjectRevision,
                    gatedRegistration.Binding.ProjectConfigurationRevision,
                    gatedRegistration.Binding.PlatformRuntimeRevision,
                    gatedRegistration.Binding.ContextRevision,
                    gatedSnapshot),
                new ProjectsAuthorizationContext(
                    1,
                    gatedRegistration.Binding.ActorIssuer,
                    gatedRegistration.Binding.ActorId,
                    gatedRegistration.Binding.TenantId,
                    1,
                    Project,
                    Run,
                    []));

            var policySource = new DefaultWorkflowPolicySource(defaultArtifact);
            var admissionStore = new InMemoryWorkflowAdmissionStore();
            var gate = new RuntimeNativePolicyGate(policySource, admissionStore, evaluator);
            var fakeProviderSends = 0;

            _host.OnSendAsync = async (send, grant, token) =>
            {
                var modelTurnRequest = new RuntimeActionRequest(
                    1,
                    gatedRegistration.RuntimeInstanceId,
                    gatedRegistration.Revision,
                    gatedRegistration.Binding.ExecutionFence,
                    send.Message.MessageId,
                    "model.turn",
                    RuntimeContractValidation.Hash(Encoding.UTF8.GetBytes(send.Message.Parts[0].Text ?? "prompt")));
                try
                {
                    var preparation = await gate.PrepareAuthorizeAsync(
                        gatedRegistration, gatedAccepted, modelTurnRequest, token).ConfigureAwait(false);
                    await gate.CommitAsync(preparation, null, token).ConfigureAwait(false);
                    _ = await gate.RequireVerifyAsync(
                        gatedRegistration, gatedAccepted, modelTurnRequest, token).ConfigureAwait(false);
                }
                catch (RuntimeAuthorizationException ex)
                {
                    lastGateError = ex.Code;
                    return new HttpResponseMessage(HttpStatusCode.Forbidden)
                    {
                        Content = JsonContent.Create(new { code = ex.Code }, options: JsonOptions),
                    };
                }

                fakeProviderSends++;
                return null;
            };

            // 1. Shipped default Platform Policy allows one fake provider send, draft, and completion receipt.
            using var allowSubmit = await SubmitAsync("default-policy-allow");
            Assert.Equal(HttpStatusCode.Accepted, allowSubmit.StatusCode);
            var allowEnvelope = await allowSubmit.Content.ReadFromJsonAsync<WorkflowGenerationJobEnvelope>(JsonOptions);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await using var reader = _queue.ReadAllAsync(deadline.Token).GetAsyncEnumerator();
            Assert.True(await reader.MoveNextAsync());
            await ExecuteAsync(reader.Current);

            using var allowStatus = await GetStatusAsync(allowEnvelope!.JobId);
            Assert.Equal(HttpStatusCode.OK, allowStatus.StatusCode);
            var completed = await allowStatus.Content.ReadFromJsonAsync<WorkflowGenerationJobEnvelope>(JsonOptions);
            Assert.True(completed!.Status == "completed",
                $"Status: {completed.Status}; failure: {completed.Failure?.Code}; gate: {lastGateError}; sends: {fakeProviderSends}");
            Assert.NotNull(completed.Artifact);
            using var allowResultResponse = await GetResultAsync(allowEnvelope.JobId);
            Assert.Equal(HttpStatusCode.OK, allowResultResponse.StatusCode);
            var allowResult = await allowResultResponse.Content.ReadFromJsonAsync<WorkflowGenerationJobResult>(JsonOptions);
            Assert.Equal(WorkflowDefinitionOrigin.Generated, allowResult!.WorkflowDefinition.Origin);
            Assert.Equal(allowEnvelope.JobId, allowResult.JobId);
            Assert.Equal(1, fakeProviderSends);
            Assert.Equal(1, _host.NativeTurns);

            // 2. Current custom deny blocks the send (0 additional fake provider sends, no draft/completion).
            lastGateError = string.Empty;
            policySource.Set(
                accepted: [new("Platform", "default", "canonical", 1, defaultArtifact.ContentSha256, defaultArtifact)],
                current:
                [
                    new("Platform", "default", "canonical", 1, defaultArtifact.ContentSha256, defaultArtifact),
                    new("Project", Project, "canonical", 1, projectDenyArtifact.ContentSha256, projectDenyArtifact),
                ]);
            using var currentDenySubmit = await SubmitAsync("default-policy-current-deny");
            Assert.Equal(HttpStatusCode.Accepted, currentDenySubmit.StatusCode);
            var currentDenyEnvelope = await currentDenySubmit.Content.ReadFromJsonAsync<WorkflowGenerationJobEnvelope>(JsonOptions);
            Assert.True(await reader.MoveNextAsync());
            await ExecuteAsync(reader.Current);

            Assert.Equal(RuntimeNativePolicyGate.DeniedCode, lastGateError);
            using var currentDenyStatus = await GetStatusAsync(currentDenyEnvelope!.JobId);
            var currentDenyJob = await currentDenyStatus.Content.ReadFromJsonAsync<WorkflowGenerationJobEnvelope>(JsonOptions);
            Assert.Equal("failed", currentDenyJob!.Status);
            Assert.Null(currentDenyJob.Artifact);
            using var currentDenyResult = await GetResultAsync(currentDenyEnvelope.JobId);
            Assert.NotEqual(HttpStatusCode.OK, currentDenyResult.StatusCode);
            Assert.Equal(1, fakeProviderSends);
            Assert.Equal(1, _host.NativeTurns);

            // 3. Accepted-at-run custom deny also blocks the send (0 additional fake provider sends, no draft/completion).
            lastGateError = string.Empty;
            policySource.Set(
                accepted:
                [
                    new("Platform", "default", "canonical", 1, defaultArtifact.ContentSha256, defaultArtifact),
                    new("Project", Project, "canonical", 1, projectDenyArtifact.ContentSha256, projectDenyArtifact),
                ],
                current: [new("Platform", "default", "canonical", 1, defaultArtifact.ContentSha256, defaultArtifact)]);
            using var acceptedDenySubmit = await SubmitAsync("default-policy-accepted-deny");
            Assert.Equal(HttpStatusCode.Accepted, acceptedDenySubmit.StatusCode);
            var acceptedDenyEnvelope = await acceptedDenySubmit.Content.ReadFromJsonAsync<WorkflowGenerationJobEnvelope>(JsonOptions);
            Assert.True(await reader.MoveNextAsync());
            await ExecuteAsync(reader.Current);

            Assert.Equal(RuntimeNativePolicyGate.DeniedCode, lastGateError);
            using var acceptedDenyStatus = await GetStatusAsync(acceptedDenyEnvelope!.JobId);
            var acceptedDenyJob = await acceptedDenyStatus.Content.ReadFromJsonAsync<WorkflowGenerationJobEnvelope>(JsonOptions);
            Assert.Equal("failed", acceptedDenyJob!.Status);
            Assert.Null(acceptedDenyJob.Artifact);
            using var acceptedDenyResult = await GetResultAsync(acceptedDenyEnvelope.JobId);
            Assert.NotEqual(HttpStatusCode.OK, acceptedDenyResult.StatusCode);
            Assert.Equal(1, fakeProviderSends);
            Assert.Equal(1, _host.NativeTurns);
        }
        finally
        {
            if (Directory.Exists(workRoot))
                Directory.Delete(workRoot, recursive: true);
        }
    }

    private sealed class DefaultWorkflowPolicySource(NativeAcsArtifact initialPlatform) : IRuntimeNativePolicySource
    {
        private ImmutableArray<RuntimeNativePolicyRevision> _accepted =
            [new("Platform", "default", "canonical", 1, initialPlatform.ContentSha256, initialPlatform)];
        private ImmutableArray<RuntimeNativePolicyRevision> _current =
            [new("Platform", "default", "canonical", 1, initialPlatform.ContentSha256, initialPlatform)];

        public void Set(
            ImmutableArray<RuntimeNativePolicyRevision> accepted,
            ImmutableArray<RuntimeNativePolicyRevision> current)
        {
            _accepted = accepted;
            _current = current;
        }

        public Task<RuntimeNativePolicySourceSnapshot> ReadAsync(
            RuntimeRegistration registration,
            AuthorizedRunSelection accepted,
            CancellationToken cancellationToken) =>
            Task.FromResult(new RuntimeNativePolicySourceSnapshot(_accepted, _current));
    }

    private sealed class InMemoryWorkflowAdmissionStore : IRuntimeNativePolicyAdmissionStore
    {
        private readonly ConcurrentDictionary<Guid, RuntimeNativePolicyAdmissionBinding> _items = new();

        public Task StoreAsync(RuntimeNativePolicyAdmissionBinding binding, CancellationToken cancellationToken)
        {
            _items[binding.EventId] = binding;
            return Task.CompletedTask;
        }

        public Task<RuntimeNativePolicyAdmissionBinding?> ReadAsync(Guid eventId, CancellationToken cancellationToken) =>
            Task.FromResult(_items.GetValueOrDefault(eventId));
    }

    [Fact]
    public async Task ProjectWriterAuthorityMustMatchTheRunActor()
    {
        _projectsHandler.ProjectWriterAuthority = new ProjectsAuthorizationContext(
            1, Issuer, "another-actor", Tenant, 1, null, null,
            [new ProjectsAuthority("project", Project, [new("writeProjects", 1)])]);

        using var response = await SubmitAsync("writer-mismatch");

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Null(await _jobs.ReadByIdempotencyKeyAsync(
            Tenant, Project, Issuer, Subject, "writer-mismatch", CancellationToken.None));
        Assert.Empty(_host.Requests);
    }

    [Theory]
    [InlineData("actor")]
    [InlineData("project-writer")]
    public async Task RevokedQueuedCredentialStopsBeforeNativeWork(string credentialName)
    {
        using var submitted = await SubmitAsync($"revoked-{credentialName}");
        Assert.Equal(HttpStatusCode.Accepted, submitted.StatusCode);

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var reader = _queue.ReadAllAsync(deadline.Token).GetAsyncEnumerator();
        Assert.True(await reader.MoveNextAsync());
        var work = reader.Current;
        if (credentialName == "actor")
            work.Actor.Bearer.Invalidate();
        else
            work.ProjectWriterBearer.Invalidate();

        await ExecuteAsync(work);

        var failed = await _jobs.ReadAsync(Project, work.JobId, CancellationToken.None);
        Assert.Equal("failed", failed!.Status);
        Assert.Equal("quiesced", failed.ExecutionPhase);
        Assert.Equal("workflow_generation_failed", failed.FailureCode);
        Assert.Empty(_host.Requests);
        Assert.Equal(0, _host.NativeTurns);
    }

    [Theory]
    [InlineData("actor", 6)]
    [InlineData("project-writer", 11)]
    public async Task ExpiredQueuedCredentialStopsBeforeNativeWork(string credentialName, int elapsedMinutes)
    {
        var writerToken = CreateProjectWriterToken();
        _projectWriterToken = writerToken;
        _projectsHandler.ProjectWriterToken = writerToken;
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var queue = new WorkflowGenerationWorkQueue();
        await using var app = CreateTestApplication(_jobs, queue, _projects, clock);
        await app.StartAsync();
        var runToken = credentialName == "actor" ? "short-expiry-run-token" : "test-expiry-token";
        using var submitted = await SubmitAsync(app, $"expired-{credentialName}", runToken, writerToken);
        Assert.Equal(HttpStatusCode.Accepted, submitted.StatusCode);

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var reader = queue.ReadAllAsync(deadline.Token).GetAsyncEnumerator();
        Assert.True(await reader.MoveNextAsync());
        var work = reader.Current;
        clock.Advance(TimeSpan.FromMinutes(elapsedMinutes));

        await ExecuteAsync(work);

        var failed = await _jobs.ReadAsync(Project, work.JobId, CancellationToken.None);
        Assert.Equal("failed", failed!.Status);
        Assert.Equal("quiesced", failed.ExecutionPhase);
        Assert.Equal("workflow_generation_failed", failed.FailureCode);
        Assert.Empty(_host.Requests);
        Assert.Equal(0, _host.NativeTurns);
    }

    [Fact]
    public async Task RestartedQueueReattachesOnlyWithFreshCredentials()
    {
        const string key = "restart-reattach";
        using var submitted = await SubmitAsync(key);
        Assert.Equal(HttpStatusCode.Accepted, submitted.StatusCode);
        var originalEnvelope =
            await submitted.Content.ReadFromJsonAsync<WorkflowGenerationJobEnvelope>(JsonOptions);
        Assert.NotNull(originalEnvelope);

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var originalReader = _queue.ReadAllAsync(deadline.Token).GetAsyncEnumerator();
        Assert.True(await originalReader.MoveNextAsync());
        var originalWork = originalReader.Current;
        var originalJob = await _jobs.ReadAsync(Project, originalWork.JobId, deadline.Token);
        Assert.Equal(originalEnvelope.JobId, originalJob!.JobId);
        originalWork.Actor.Bearer.Invalidate();
        originalWork.ProjectWriterBearer.Invalidate();

        var restartedJobs = new WorkflowGenerationJobStore(fixture.DataSource, _schema);
        var restartedQueue = new WorkflowGenerationWorkQueue();
        await using var restartedApp = CreateTestApplication(restartedJobs, restartedQueue, _projects);
        await restartedApp.StartAsync();
        var freshRunToken = "fresh-run-token";
        var freshProjectWriterToken = CreateProjectWriterToken();
        _projectWriterToken = freshProjectWriterToken;
        _projectsHandler.ProjectWriterToken = freshProjectWriterToken;

        using var retry = await SubmitAsync(
            restartedApp, key, freshRunToken, freshProjectWriterToken);
        Assert.Equal(HttpStatusCode.Accepted, retry.StatusCode);
        var retryEnvelope = await retry.Content.ReadFromJsonAsync<WorkflowGenerationJobEnvelope>(JsonOptions);
        Assert.Equal(originalEnvelope.JobId, retryEnvelope!.JobId);
        Assert.Equal(originalJob.NativeRequestId, (await restartedJobs.ReadAsync(
            Project, retryEnvelope.JobId, deadline.Token))!.NativeRequestId);

        await using var restartedReader = restartedQueue.ReadAllAsync(deadline.Token).GetAsyncEnumerator();
        Assert.True(await restartedReader.MoveNextAsync());
        var reattachedWork = restartedReader.Current;
        try
        {
            Assert.Equal(originalEnvelope.JobId, reattachedWork.JobId);
            Assert.Equal(freshRunToken, reattachedWork.Actor.Bearer.GetValue());
            Assert.Equal(freshProjectWriterToken, reattachedWork.ProjectWriterBearer.GetValue());
            Assert.True(reattachedWork.Actor.Bearer.IsUsable());
            Assert.True(reattachedWork.ProjectWriterBearer.IsUsable());
            Assert.Empty(_host.Requests);
        }
        finally
        {
            reattachedWork.Actor.Bearer.Invalidate();
            reattachedWork.ProjectWriterBearer.Invalidate();
        }
    }

    [Fact]
    public async Task CompletionWriteFailureStaysIndeterminateWithoutASecondSend()
    {
        await SetFailureTriggerAsync(
            "maf_runtime_evidence_receipts", "INSERT",
            "NEW.receipt_kind = 'native-root-turn-completion'");
        var jobId = await SubmitAndExecuteAsync("completion-write");
        var uncertain = await _jobs.ReadAsync(Project, jobId, CancellationToken.None);
        Assert.Equal("failed", uncertain!.Status);
        Assert.Equal("send-admitted", uncertain.ExecutionPhase);
        Assert.Equal("workflow_generation_outcome_indeterminate", uncertain.FailureCode);
        Assert.True(WorkflowGenerationExecution.CanEnqueue(uncertain));
        Assert.Equal(1, _host.NativeTurns);

        await ClearFailureTriggerAsync("maf_runtime_evidence_receipts");
        Assert.Equal(jobId, await SubmitAndExecuteAsync("completion-write"));
        var stillUncertain = await _jobs.ReadAsync(Project, jobId, CancellationToken.None);
        Assert.Equal("failed", stillUncertain!.Status);
        Assert.Equal("workflow_generation_outcome_indeterminate", stillUncertain.FailureCode);
        Assert.Single(_host.Requests);
        Assert.Equal(uncertain.NativeRequestId, Assert.Single(_host.Requests));
        Assert.Equal(1, _host.NativeTurns);
    }

    [Fact]
    public async Task HandoffAfterCommitRecoversLostHostResponseWithoutASecondSend()
    {
        _host.OnCompletionHandoffAsync = async (completion, token) =>
        {
            var source = new RuntimeSdkSourceReceipt(
                completion.Registration.RuntimeInstanceId,
                completion.Registration.Revision,
                completion.ObserveGrant.GrantId,
                completion.Source,
                RuntimeUsageSourceReceiptContract.HashSource(
                    completion.Registration, completion.Source),
                DateTimeOffset.UtcNow);
            await using var connection = await fixture.DataSource.OpenConnectionAsync(token);
            await using var transaction = await connection.BeginTransactionAsync(token);
            await new RuntimeUsageSourceStore(
                fixture.DataSource, _options, TimeProvider.System)
                .RecordGenerationRootTurnCompletionWithinTransactionAsync(
                    connection, transaction, completion.Registration, source, completion,
                    DateTimeOffset.UtcNow, token);
            await transaction.CommitAsync(token);
        };
        _host.LoseResponse = true;
        _host.ReleaseTurn.TrySetResult();

        var jobId = await SubmitAndExecuteAsync("handoff-lost-response");
        var uncertain = await _jobs.ReadAsync(Project, jobId, CancellationToken.None);
        Assert.Equal("send-admitted", uncertain!.ExecutionPhase);
        Assert.Equal("workflow_generation_outcome_indeterminate", uncertain.FailureCode);
        _host.LoseResponse = false;

        _materials.FailReads = 1;
        Assert.Equal(jobId, await SubmitAndExecuteAsync("handoff-lost-response"));
        var unpublishable = await _jobs.ReadAsync(Project, jobId, CancellationToken.None);
        Assert.Equal("failed", unpublishable!.Status);
        Assert.Null(unpublishable.Result);
        Assert.Single(_host.Requests);

        Assert.Equal(jobId, await SubmitAndExecuteAsync("handoff-lost-response"));
        var completed = await _jobs.ReadAsync(Project, jobId, CancellationToken.None);
        Assert.Equal("completed", completed!.Status);
        Assert.Null(completed.FailureCode);
        Assert.Single(_host.Requests);
        Assert.Equal(1, _host.NativeTurns);
    }

    [Fact]
    public async Task HandoffRejectsWrongJobBindingAndDoesNotPublishOrResend()
    {
        _host.OnCompletionHandoffAsync = async (completion, token) =>
        {
            var source = new RuntimeSdkSourceReceipt(
                completion.Registration.RuntimeInstanceId,
                completion.Registration.Revision,
                completion.ObserveGrant.GrantId,
                completion.Source,
                RuntimeUsageSourceReceiptContract.HashSource(
                    completion.Registration, completion.Source),
                DateTimeOffset.UtcNow);
            await using var connection = await fixture.DataSource.OpenConnectionAsync(token);
            await using var transaction = await connection.BeginTransactionAsync(token);
            await new RuntimeUsageSourceStore(
                fixture.DataSource, _options, TimeProvider.System)
                .RecordGenerationRootTurnCompletionWithinTransactionAsync(
                    connection,
                    transaction,
                    completion.Registration,
                    source,
                    completion with { PromptHash = new string('f', 64) },
                    DateTimeOffset.UtcNow,
                    token);
            await transaction.CommitAsync(token);
        };

        var jobId = await SubmitAndExecuteAsync("handoff-wrong-binding");
        var failed = await _jobs.ReadAsync(Project, jobId, CancellationToken.None);
        Assert.Equal("failed", failed!.Status);
        Assert.Equal("send-admitted", failed.ExecutionPhase);
        Assert.Equal("workflow_generation_outcome_indeterminate", failed.FailureCode);
        Assert.Null(failed.Result);
        Assert.Single(_host.Requests);
        Assert.Equal(1, _host.NativeTurns);
    }

    [Fact]
    public async Task HandoffRejectsACompletionWithoutTheExactOwnerAdmission()
    {
        _host.OnCompletionHandoffAsync = async (completion, token) =>
        {
            await using var connection = await fixture.DataSource.OpenConnectionAsync(token);
            await using (var delete = new NpgsqlCommand($"""
                DELETE FROM "{_schema}".maf_root_model_turn_admissions
                WHERE project_id = @project AND run_id = @run AND request_id = @request
                """, connection))
            {
                delete.Parameters.AddWithValue("project", Project);
                delete.Parameters.AddWithValue("run", Run);
                delete.Parameters.AddWithValue("request", completion.RequestId);
                await delete.ExecuteNonQueryAsync(token);
            }
            await using var transaction = await connection.BeginTransactionAsync(token);
            var source = new RuntimeSdkSourceReceipt(
                completion.Registration.RuntimeInstanceId,
                completion.Registration.Revision,
                completion.ObserveGrant.GrantId,
                completion.Source,
                RuntimeUsageSourceReceiptContract.HashSource(
                    completion.Registration, completion.Source),
                DateTimeOffset.UtcNow);
            await new RuntimeUsageSourceStore(
                fixture.DataSource, _options, TimeProvider.System)
                .RecordGenerationRootTurnCompletionWithinTransactionAsync(
                    connection, transaction, completion.Registration, source, completion,
                    DateTimeOffset.UtcNow, token);
            await transaction.CommitAsync(token);
        };

        var jobId = await SubmitAndExecuteAsync("handoff-missing-admission");
        var failed = await _jobs.ReadAsync(Project, jobId, CancellationToken.None);
        Assert.Equal("failed", failed!.Status);
        Assert.Equal("send-admitted", failed.ExecutionPhase);
        Assert.Null(failed.Result);
        Assert.Single(_host.Requests);
        Assert.Equal(1, _host.NativeTurns);
    }

    [Fact]
    public async Task StoredCompletionSurvivesMaterialReadFailureWithoutAnotherHostSend()
    {
        await SetFailureTriggerAsync("workflow_generation_jobs", "UPDATE", "NEW.status = 'completed'");
        var jobId = await SubmitAndExecuteAsync("material-read");
        var uncertain = await _jobs.ReadAsync(Project, jobId, CancellationToken.None);
        Assert.Equal("workflow_generation_outcome_indeterminate", uncertain!.FailureCode);
        Assert.Equal("send-admitted", uncertain.ExecutionPhase);
        await ClearFailureTriggerAsync("workflow_generation_jobs");

        _materials.FailReads = 1;
        Assert.Equal(jobId, await SubmitAndExecuteAsync("material-read"));
        var unavailable = await _jobs.ReadAsync(Project, jobId, CancellationToken.None);
        Assert.Equal("failed", unavailable!.Status);
        Assert.Equal("send-admitted", unavailable.ExecutionPhase);
        Assert.Equal("workflow_generation_outcome_indeterminate", unavailable.FailureCode);
        Assert.True(WorkflowGenerationExecution.CanEnqueue(unavailable));
        Assert.Single(_host.Requests);

        Assert.Equal(jobId, await SubmitAndExecuteAsync("material-read"));
        using var status = await GetStatusAsync(jobId);
        var completed = await status.Content.ReadFromJsonAsync<WorkflowGenerationJobEnvelope>(JsonOptions);
        Assert.Equal(HttpStatusCode.OK, status.StatusCode);
        Assert.Equal("completed", completed!.Status);
        Assert.NotNull(completed.Artifact);
        Assert.Null(completed.Failure);
        Assert.Single(_host.Requests);
        Assert.Equal(1, _host.NativeTurns);
    }

    [Fact]
    public async Task InvalidRecordedOutputBecomesTerminalWithoutAnotherNativeTurn()
    {
        _host.Output = "not a workflow definition";
        var jobId = await SubmitAndExecuteAsync("invalid-output");
        var job = await _jobs.ReadAsync(Project, jobId, CancellationToken.None);
        Assert.Equal("failed", job!.Status);
        Assert.Equal("quiesced", job.ExecutionPhase);
        Assert.Equal("workflow_generation_artifact_invalid", job.FailureCode);
        Assert.False(WorkflowGenerationExecution.CanEnqueue(job));

        using var retry = await SubmitAsync("invalid-output");
        var envelope = await retry.Content.ReadFromJsonAsync<WorkflowGenerationJobEnvelope>(JsonOptions);
        Assert.Equal(HttpStatusCode.Accepted, retry.StatusCode);
        Assert.Equal(jobId, envelope!.JobId);
        Assert.Equal("workflow_generation_artifact_invalid", envelope.Failure!.Code);
        Assert.Single(_host.Requests);
        Assert.Equal(1, _host.NativeTurns);
    }

    [Fact]
    public async Task CancelledInFlightTurnWithLostResponseStaysUnresolvedAfterSimulatedHostRestart()
    {
        _host.LoseResponse = true;
        using var submitted = await SubmitAsync("cancel-lost-response");
        Assert.Equal(HttpStatusCode.Accepted, submitted.StatusCode);
        var envelope = await submitted.Content.ReadFromJsonAsync<WorkflowGenerationJobEnvelope>(JsonOptions);
        Assert.NotNull(envelope);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var reader = _queue.ReadAllAsync(deadline.Token).GetAsyncEnumerator();
        Assert.True(await reader.MoveNextAsync());

        var cancellation = CancellationSelection();
        var cancelProjects = new ProjectsRunSelectionClient(
            Client(new ProjectsHandler(cancellation)), _options,
            new ReviewedRemoteToolSnapshotStore(fixture.DataSource, _schema));
        var credential = new SecretCredential("cancel-token", DateTimeOffset.UtcNow.AddMinutes(5));
        var actor = new RuntimeActorAuthorization(credential, Tenant);
        var execution = ExecuteAsync(reader.Current);
        try
        {
            // Cancel after the Host admits the turn but before the test releases its lost response.
            await _host.TurnAdmitted.Task.WaitAsync(deadline.Token);
            await _sessions.CancelProjectRunAsync(
                _actor, cancellation, "cancel-lost-response", new CancelProjectRunRequest(),
                async token =>
                {
                    _ = await cancelProjects.ReadSelectionForCancelAsync(
                        actor, _actor, Project, Run, token);
                },
                deadline.Token);
            _host.ReleaseTurn.TrySetResult();
            await execution.WaitAsync(deadline.Token);

            var restartedStore = new WorkflowGenerationJobStore(fixture.DataSource, _schema);
            var cancelled = await restartedStore.ReadAsync(Project, envelope.JobId, deadline.Token);
            Assert.Equal("cancelled", cancelled!.Status);
            Assert.Equal("send-admitted", cancelled.ExecutionPhase);
            Assert.True(await restartedStore.HasUnresolvedNativeWorkAsync(Project, Run, deadline.Token));
            _host.ForgetResponses();

            using var retry = await SubmitAsync("cancel-lost-response");
            var retryEnvelope = await retry.Content.ReadFromJsonAsync<WorkflowGenerationJobEnvelope>(JsonOptions);
            Assert.Equal(HttpStatusCode.Accepted, retry.StatusCode);
            Assert.Equal(envelope.JobId, retryEnvelope!.JobId);
            Assert.Equal("cancelled", retryEnvelope.Status);
            using var noWork = new CancellationTokenSource(TimeSpan.FromMilliseconds(250));
            await using var emptyQueue = _queue.ReadAllAsync(noWork.Token).GetAsyncEnumerator();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => emptyQueue.MoveNextAsync().AsTask());
            Assert.Single(_host.Requests);
            Assert.Equal(1, _host.NativeTurns);
        }
        finally
        {
            _host.ReleaseTurn.TrySetResult();
            credential.Invalidate();
        }
    }

    [Fact]
    public async Task CancelledJobReconcilesStoredCompletionWithoutWaitingForTheWorker()
    {
        await SetFailureTriggerAsync("workflow_generation_jobs", "UPDATE", "NEW.status = 'completed'");
        var jobId = await SubmitAndExecuteAsync("cancel-with-proof");
        var job = (await _jobs.ReadAsync(Project, jobId, CancellationToken.None))!;
        await ClearFailureTriggerAsync("workflow_generation_jobs");
        var intentId = Guid.NewGuid();
        await using (var connection = await fixture.DataSource.OpenConnectionAsync())
        await using (var command = new NpgsqlCommand($"""
            INSERT INTO "{_schema}".runtime_run_start_intents
                (tenant_id, project_id, run_id, root_session_id, accepted_selection_hash,
                 execution_fence, intent_id, bootstrap_operation_id, consume_operation_id,
                 exchange_operation_id, state, current_step)
            VALUES (@tenant, @project, @run, @root, @hash, @fence, @intent,
                    @bootstrap, @consume, @exchange, 'ready', 'ready')
            """, connection))
        {
            command.Parameters.AddWithValue("tenant", Tenant);
            command.Parameters.AddWithValue("project", Project);
            command.Parameters.AddWithValue("run", Run);
            command.Parameters.AddWithValue("root", Root);
            command.Parameters.AddWithValue("hash", job.AcceptedSelectionHash);
            command.Parameters.AddWithValue("fence", job.ExecutionFence);
            command.Parameters.AddWithValue("intent", intentId);
            command.Parameters.AddWithValue("bootstrap", Guid.NewGuid());
            command.Parameters.AddWithValue("consume", Guid.NewGuid());
            command.Parameters.AddWithValue("exchange", Guid.NewGuid());
            await command.ExecuteNonQueryAsync();
        }

        _materials.PauseOnCache = true;
        using var retry = await SubmitAsync("cancel-with-proof");
        Assert.Equal(HttpStatusCode.Accepted, retry.StatusCode);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var reader = _queue.ReadAllAsync(deadline.Token).GetAsyncEnumerator();
        Assert.True(await reader.MoveNextAsync());

        var cancellation = CancellationSelection();
        var cancelProjects = new ProjectsRunSelectionClient(
            Client(new ProjectsHandler(cancellation)), _options,
            new ReviewedRemoteToolSnapshotStore(fixture.DataSource, _schema));
        var credential = new SecretCredential("cancel-token", DateTimeOffset.UtcNow.AddMinutes(5));
        var actor = new RuntimeActorAuthorization(credential, Tenant);
        var environmentCalls = 0;
        var cleanupHandler = new FixedHandler(request =>
        {
            environmentCalls++;
            // Migration 047 installs the terminal guard, so cleanup uses contract version 2.
            return Response(request, new RuntimeRunStartCleanupReceipt(
                2, intentId, Guid.Empty, 0, 0, null, "absent", "cleanup_complete"));
        });
        var startStore = new CoordinationRuntimeRunStartStore(fixture.DataSource, _schema);
        var cleanup = new RuntimeRunStartCleanupContinuation(
            startStore, cancelProjects, _registrationOwner, _jobs,
            new RuntimeRunStartOptions(new Uri("https://environment.test/"), new Uri("https://broker.test/")),
            new HostClientFactory(cleanupHandler));
        var cleanupWork = new RuntimeRunStartCleanupWork(Project, Run, Tenant, _actor, actor);
        var execution = ExecuteAsync(reader.Current);
        try
        {
            await _materials.Paused.Task.WaitAsync(deadline.Token);
            await _sessions.CancelProjectRunAsync(
                _actor, cancellation, "cancel-proof", new CancelProjectRunRequest(),
                async token =>
                {
                    _ = await cancelProjects.ReadSelectionForCancelAsync(
                        actor, _actor, Project, Run, token);
                },
                deadline.Token);
            await Assert.ThrowsAsync<RuntimeAuthorizationException>(
                () => cleanup.ContinueAsync(cleanupWork, deadline.Token));
            Assert.Equal(1, environmentCalls);
            Assert.Equal("cleanup_pending",
                (await startStore.FindCleanupIntentAsync(Tenant, Project, Run, deadline.Token))!.State);
            var pendingJob = await _jobs.ReadAsync(Project, jobId, deadline.Token);
            Assert.Equal("cancelled", pendingJob!.Status);
            Assert.Equal("quiesced", pendingJob.ExecutionPhase);
            _materials.Release.TrySetResult();
            await execution.WaitAsync(deadline.Token);
            var quiesced = await _jobs.ReadAsync(Project, jobId, deadline.Token);
            Assert.Equal("cancelled", quiesced!.Status);
            Assert.Equal("quiesced", quiesced.ExecutionPhase);
            // No placement link ties the intent to this fixture registration, so revoke it before retrying cleanup.
            await _registrationOwner.RevokeAfterPlacementReleaseAsync(_registration, deadline.Token);
            await cleanup.ContinueAsync(cleanupWork, deadline.Token);
            Assert.Equal(2, environmentCalls);
            Assert.Equal("cleanup_complete",
                (await startStore.FindCleanupIntentAsync(Tenant, Project, Run, deadline.Token))!.State);
            Assert.Single(_host.Requests);
            Assert.Equal(1, _host.NativeTurns);
        }
        finally
        {
            _materials.Release.TrySetResult();
            credential.Invalidate();
        }
    }

    [Fact]
    public async Task ZeroCreditStatusExposesRedactedProofBeforeCancelAndOmitsAfterFenceOrRegistrationChange()
    {
        var (zeroRegistration, sourceOwner, sourceContext, sourceServices, grant) =
            await PrepareZeroCreditRuntimeAsync();
        _host.ZeroCreditRegistration = zeroRegistration;
        try
        {
            var hostDenied = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseHost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _host.OnSendAsync = async (send, _, token) =>
            {
                await RecordZeroCreditHostDenialAsync(
                    sourceOwner, sourceContext, zeroRegistration, grant, send, token);
                hostDenied.TrySetResult();
                await releaseHost.Task.WaitAsync(token);
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
                {
                    Headers = { CacheControl = new() { NoStore = true } }
                };
            };

            using var submit = await SubmitAsync("zero-credit-status-1");
            Assert.Equal(HttpStatusCode.Accepted, submit.StatusCode);
            var jobId = (await submit.Content.ReadFromJsonAsync<WorkflowGenerationJobEnvelope>(JsonOptions))!.JobId;

            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await using var reader = _queue.ReadAllAsync(deadline.Token).GetAsyncEnumerator();
            Assert.True(await reader.MoveNextAsync());
            var execution = ExecuteAsync(reader.Current);

            await hostDenied.Task.WaitAsync(deadline.Token);
            using (var beforeCancel = await GetStatusAsync(jobId))
            {
                Assert.Equal(HttpStatusCode.OK, beforeCancel.StatusCode);
                var body = await beforeCancel.Content.ReadAsStringAsync();
                using var json = JsonDocument.Parse(body);
                var proof = json.RootElement.GetProperty("zeroCreditNoSend");
                Assert.Equal(zeroRegistration.RuntimeInstanceId, proof.GetProperty("runtimeInstanceId").GetGuid());
                Assert.Equal(zeroRegistration.Revision, proof.GetProperty("registrationRevision").GetInt64());
                Assert.Equal(zeroRegistration.Binding.ExecutionFence, proof.GetProperty("executionFence").GetInt64());
                Assert.Equal("hostPreQueue", proof.GetProperty("stage").GetString());
                Assert.Equal("hardLimitZero", proof.GetProperty("code").GetString());
                Assert.Equal(0, proof.GetProperty("observedEventCount").GetInt32());
                Assert.True(proof.GetProperty("rangeComplete").GetBoolean());
                Assert.DoesNotContain("Create a workflow.", body, StringComparison.Ordinal);
                Assert.DoesNotContain(grant.GrantId.ToString("D"), body, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("sdk-zero-credit", body, StringComparison.Ordinal);
                Assert.DoesNotContain("sourceGrant", body, StringComparison.OrdinalIgnoreCase);
            }

            releaseHost.TrySetResult();
            await execution.WaitAsync(deadline.Token);

            // Rotating registration/revoking it must omit zeroCreditNoSend on GET status without failing the read.
            await _registrationOwner.RevokeAfterPlacementReleaseAsync(zeroRegistration, deadline.Token);
            using (var afterRevoke = await GetStatusAsync(jobId))
            {
                Assert.Equal(HttpStatusCode.OK, afterRevoke.StatusCode);
                using var json = JsonDocument.Parse(await afterRevoke.Content.ReadAsStringAsync());
                Assert.False(json.RootElement.TryGetProperty("zeroCreditNoSend", out _));
            }
        }
        finally
        {
            await sourceServices.DisposeAsync();
        }
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden, "runtime_native_policy_read_denied", true)]
    [InlineData(HttpStatusCode.ServiceUnavailable, "runtime_native_policy_unavailable", true)]
    [InlineData(HttpStatusCode.Forbidden, "untrusted_raw_host_error", false)]
    public async Task SendAdmittedHostPolicyFailurePreservesIndeterminatePhaseAndPersistsDiagnosticMessage(
        HttpStatusCode hostStatus,
        string hostCode,
        bool expectReportedCheck)
    {
        var key = $"policy-diag-{hostCode}-{(int)hostStatus}";
        using var submit = await SubmitAsync(key);
        Assert.Equal(HttpStatusCode.Accepted, submit.StatusCode);
        var jobId = (await submit.Content.ReadFromJsonAsync<WorkflowGenerationJobEnvelope>(JsonOptions))!.JobId;

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var reader = _queue.ReadAllAsync(deadline.Token).GetAsyncEnumerator();
        Assert.True(await reader.MoveNextAsync());
        var work = reader.Current;

        _host.OnSendAsync = (_, _, _) => Task.FromResult<HttpResponseMessage?>(new HttpResponseMessage(hostStatus)
        {
            Headers = { CacheControl = new() { NoStore = true } },
            Content = new StringContent(
                JsonSerializer.Serialize(new { code = hostCode }),
                Encoding.UTF8,
                "application/json")
        });

        await ExecuteAsync(work);

        var persisted = await _jobs.ReadAsync(Project, jobId, deadline.Token);
        Assert.NotNull(persisted);
        Assert.Equal("failed", persisted!.Status);
        Assert.Equal("send-admitted", persisted.ExecutionPhase);
        Assert.Equal("workflow_generation_outcome_indeterminate", persisted.FailureCode);
        Assert.StartsWith(
            "The native turn outcome is not known. Submit the same request to reconcile this job.",
            persisted.FailureMessage,
            StringComparison.Ordinal);
        if (expectReportedCheck)
        {
            Assert.Contains("Reported policy check:", persisted.FailureMessage, StringComparison.Ordinal);
            Assert.Contains($"({hostCode})", persisted.FailureMessage, StringComparison.Ordinal);
        }
        else
        {
            Assert.DoesNotContain(hostCode, persisted.FailureMessage, StringComparison.Ordinal);
            Assert.Equal(
                "The native turn outcome is not known. Submit the same request to reconcile this job.",
                persisted.FailureMessage);
        }

        using var statusResponse = await GetStatusAsync(jobId);
        Assert.Equal(HttpStatusCode.OK, statusResponse.StatusCode);
        var envelope = await statusResponse.Content.ReadFromJsonAsync<WorkflowGenerationJobEnvelope>(JsonOptions);
        Assert.Equal("workflow_generation_outcome_indeterminate", envelope!.Failure!.Code);
        Assert.Equal(persisted.FailureMessage, envelope.Failure.Message);
    }

    [Theory]
    [InlineData("proof", true)]
    [InlineData("same-key-replay", true)]
    [InlineData("mismatch", false)]
    [InlineData("registration-mismatch", false)]
    [InlineData("malformed", false)]
    [InlineData("missing", false)]
    [InlineData("missing-send-count", false)]
    [InlineData("missing-event-count", false)]
    [InlineData("lost", false)]
    [InlineData("authority-lost", false)]
    [InlineData("cancel-first", false)]
    [InlineData("stored-stale", false)]
    [InlineData("stored-missing-tool-count", false)]
    [InlineData("stored-missing-event-count", false)]
    [InlineData("decision-race", false)]
    [InlineData("fence-race", false)]
    public async Task WorkflowPolicyReadWitnessGatesTerminalReconciliation(string reply, bool clearsCleanup)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = deadline.Token;
        var storesProof = clearsCleanup || reply.StartsWith("stored-", StringComparison.Ordinal);
        var key = $"policy-read-witness-{reply}";
        using var submit = await SubmitAsync(key);
        Assert.Equal(HttpStatusCode.Accepted, submit.StatusCode);
        var jobId = (await submit.Content.ReadFromJsonAsync<WorkflowGenerationJobEnvelope>(JsonOptions))!.JobId;
        var initial = (await _jobs.ReadAsync(Project, jobId, token))!;
        var intentId = Guid.NewGuid();
        var bootstrapId = Guid.NewGuid();
        var sandboxId = Guid.NewGuid();
        var sandboxKey = RuntimeRunStartKeys.SandboxIdempotencyKey(
            Tenant, Project, Run, Root, initial.AcceptedSelectionHash, bootstrapId);
        var environmentId = RuntimeRunStartKeys.EnvironmentId(
            Tenant, Project, Run, Root, initial.AcceptedSelectionHash);
        var resource = _placement.Resource;
        var placement = new RuntimeRunStartPlacementReceipt(
            1, environmentId, "profile", "volume-1", sandboxKey, 1, 1, 1, sandboxId, resource, 1, 1, 1, 1,
            _registration.ExpiresAt);
        await using var connection = await fixture.DataSource.OpenConnectionAsync(token);
        await using (var insert = new NpgsqlCommand($"""
            INSERT INTO "{_schema}".runtime_run_start_intents
                (tenant_id, project_id, run_id, root_session_id, accepted_selection_hash,
                 execution_fence, intent_id, bootstrap_operation_id, consume_operation_id,
                 exchange_operation_id, state, current_step, environment_id, runtime_instance_id, receipt_links)
            VALUES (@tenant, @project, @run, @root, @selection, @fence, @intent,
                    @bootstrap, @consume, @exchange, 'ready', 'ready', @environment, @runtime, @links::jsonb)
            """, connection))
        {
            insert.Parameters.AddWithValue("tenant", Tenant);
            insert.Parameters.AddWithValue("project", Project);
            insert.Parameters.AddWithValue("run", Run);
            insert.Parameters.AddWithValue("root", Root);
            insert.Parameters.AddWithValue("selection", initial.AcceptedSelectionHash);
            insert.Parameters.AddWithValue("fence", initial.ExecutionFence);
            insert.Parameters.AddWithValue("intent", intentId);
            insert.Parameters.AddWithValue("bootstrap", bootstrapId);
            insert.Parameters.AddWithValue("consume", Guid.NewGuid());
            insert.Parameters.AddWithValue("exchange", Guid.NewGuid());
            insert.Parameters.AddWithValue("environment", environmentId);
            insert.Parameters.AddWithValue("runtime", _registration.RuntimeInstanceId);
            insert.Parameters.AddWithValue("links",
                JsonSerializer.Serialize(new { placement }, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
            await insert.ExecuteNonQueryAsync(token);
        }
        async Task CancelAsync() => await _sessions.CancelProjectRunAsync(
            _actor, CancellationSelection(), $"cancel-witness-{reply}", new CancelProjectRunRequest(),
            _ => Task.CompletedTask, token);
        await using var reader = _queue.ReadAllAsync(token).GetAsyncEnumerator();
        Assert.True(await reader.MoveNextAsync());
        var work = reader.Current;
        RuntimeWorkflowPolicyReadNoSend? returnedProof = null;
        var ownerRace = reply is "decision-race" or "fence-race";
        var holdReply = reply == "same-key-replay" || ownerRace;
        var hostReached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseReply = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _host.OnSendAsync = async (send, _, _) =>
        {
            Assert.Equal(jobId, send.Message.Metadata.WorkflowGenerationJobId);
            Assert.Equal(initial.NativeRequestId, send.Message.MessageId);
            if (reply == "lost")
                throw new HttpRequestException();
            if (reply == "cancel-first")
                await CancelAsync();
            if (reply == "authority-lost")
                work.ProjectWriterBearer.Invalidate();
            if (holdReply)
            {
                hostReached.SetResult();
                await releaseReply.Task.WaitAsync(token);
            }
            var registration = send.Message.Metadata.Runtime.Registration;
            var hash = new string('a', 64);
            returnedProof = new(1, jobId, send.Message.MessageId, initial.PromptSha256,
                reply == "registration-mismatch" ? hash : RuntimeContractValidation.RegistrationHash(registration),
                registration.Binding.ExecutionFence + (reply == "mismatch" ? 1 : 0),
                new(123, Guid.NewGuid(), registration.RuntimeInstanceId, registration.Revision, 0, 0, 0, 0),
                new(hash, hash, 0, true));
            var payload = (JsonObject)JsonSerializer.SerializeToNode(new
            {
                code = "runtime_native_policy_unavailable", policyReadNoSend = returnedProof
            }, JsonOptions)!;
            if (reply == "missing-send-count")
                Assert.True(payload["policyReadNoSend"]!["nativeCalls"]!.AsObject().Remove("sendSequenceBefore"));
            if (reply == "missing-event-count")
                Assert.True(payload["policyReadNoSend"]!["nativeInterval"]!.AsObject().Remove("eventCount"));
            var json = reply switch
            {
                "malformed" => """{"code":"runtime_native_policy_unavailable","policyReadNoSend":42}""",
                "missing" => """{"code":"runtime_native_policy_unavailable"}""",
                _ => payload.ToJsonString()
            };
            return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
            {
                Headers = { CacheControl = new() { NoStore = true } },
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
        };

        var execution = _executor.ExecuteAsync(work, token);
        if (holdReply)
            await hostReached.Task.WaitAsync(token);
        if (reply == "same-key-replay")
        {
            using var replay = await SubmitAsync(key);
            Assert.Equal(HttpStatusCode.Accepted, replay.StatusCode);
            Assert.Equal(jobId,
                (await replay.Content.ReadFromJsonAsync<WorkflowGenerationJobEnvelope>(JsonOptions, token))!.JobId);
            Assert.True(await reader.MoveNextAsync());
            await _executor.ExecuteAsync(reader.Current, token);
            Assert.Equal("workflow_generation_outcome_indeterminate",
                (await _jobs.ReadAsync(Project, jobId, token))!.FailureCode);
            releaseReply.SetResult();
        }
        if (ownerRace)
        {
            await using var change = await fixture.DataSource.OpenConnectionAsync(token);
            await using var tx = await change.BeginTransactionAsync(token);
            await using var update = new NpgsqlCommand(reply == "decision-race" ? $"""
                WITH owner AS (SELECT project_id, run_id FROM "{_schema}".accepted_runs FOR UPDATE)
                INSERT INTO "{_schema}".coordinator_decisions
                    (project_id, run_id, session_id, request_id, decision_id, actor_issuer, actor_subject,
                     execution_fence, state_version, action_kind, idempotency_key, command_hash, decision_state, decision)
                SELECT project_id, run_id, session_id, 'race', gen_random_uuid(), actor_issuer, actor_subject,
                       execution_fence, state_version + 1, action_kind, 'race', command_hash, 'rejected', decision
                FROM "{_schema}".coordinator_decisions JOIN owner USING (project_id, run_id)
                """ : $"""
                UPDATE "{_schema}".accepted_runs SET execution_fence = execution_fence + 1
                """, change, tx);
            Assert.Equal(1, await update.ExecuteNonQueryAsync(token));
            releaseReply.SetResult();
            await using var waiting = new NpgsqlCommand("""
                SELECT EXISTS (SELECT 1 FROM pg_stat_activity
                    WHERE @blocker = ANY(pg_blocking_pids(pid))
                      AND query LIKE '%accepted_runs%' AND query LIKE '%FOR SHARE%')
                """, connection);
            waiting.Parameters.AddWithValue("blocker", change.ProcessID);
            while (!execution.IsCompleted && !(bool)(await waiting.ExecuteScalarAsync(token))!)
                await Task.Delay(20, token);
            Assert.False(execution.IsCompleted, "The proof transaction must wait for the owner lock.");
            await tx.CommitAsync(token);
        }
        await execution.WaitAsync(token);
        Assert.Equal(initial.NativeRequestId, Assert.Single(_host.Requests));
        Assert.Equal(0, _host.NativeTurns);
        var failed = (await _jobs.ReadAsync(Project, jobId, token))!;
        Assert.Equal("send-admitted", failed.ExecutionPhase);
        if (reply != "cancel-first")
        {
            Assert.Equal(storesProof ? "workflow_generation_policy_read_failed" :
                "workflow_generation_outcome_indeterminate", failed.FailureCode);
            if (storesProof)
                Assert.Equal(
                    "Model authorization failed before the model request. No model request was sent.",
                    failed.FailureMessage);
            if (!ownerRace)
                await CancelAsync();
        }

        await using var command = new NpgsqlCommand($"""
            SELECT payload::text FROM "{_schema}".outbox_events
            WHERE event_type = 'orchestrator.workflow_generation.policy_read_no_send'
            """, connection);
        var evidence = (string?)await command.ExecuteScalarAsync(token);
        if (storesProof)
            Assert.Equal(returnedProof, JsonSerializer.Deserialize<RuntimeWorkflowPolicyReadNoSend>(evidence!, JsonOptions));
        else
            Assert.Null(evidence);
        if (ownerRace)
        {
            Assert.True(await _jobs.HasUnresolvedNativeWorkAsync(Project, Run, token));
            return;
        }
        if (reply == "stored-stale")
        {
            await using var corrupt = new NpgsqlCommand($"""
                UPDATE "{_schema}".outbox_events
                SET payload = jsonb_set(payload, ARRAY['executionFence'], to_jsonb(@fence))
                WHERE event_type = 'orchestrator.workflow_generation.policy_read_no_send'
                """, connection);
            corrupt.Parameters.AddWithValue("fence", initial.ExecutionFence + 1);
            Assert.Equal(1, await corrupt.ExecuteNonQueryAsync(token));
        }
        if (reply is "stored-missing-tool-count" or "stored-missing-event-count")
        {
            await using var corrupt = new NpgsqlCommand($"""
                UPDATE "{_schema}".outbox_events
                SET payload = payload #- @path
                WHERE event_type = 'orchestrator.workflow_generation.policy_read_no_send'
                """, connection);
            corrupt.Parameters.AddWithValue("path", reply == "stored-missing-tool-count"
                ? new[] { "nativeCalls", "toolEffectSequenceAfter" }
                : new[] { "nativeInterval", "eventCount" });
            Assert.Equal(1, await corrupt.ExecuteNonQueryAsync(token));
        }
        var environmentCalls = 0;
        var cancelProjects = new ProjectsRunSelectionClient(
            Client(new ProjectsHandler(CancellationSelection())), _options,
            new ReviewedRemoteToolSnapshotStore(fixture.DataSource, _schema));
        var startStore = new CoordinationRuntimeRunStartStore(fixture.DataSource, _schema);
        var cleanupLogs = new List<string>();
        var cleanup = new RuntimeRunStartCleanupContinuation(
            startStore, cancelProjects, _registrationOwner, _jobs,
            new RuntimeRunStartOptions(new Uri("https://environment.test/"), new Uri("https://broker.test/")),
            new HostClientFactory(new FixedHandler(request =>
            {
                environmentCalls++;
                return Response(request, new RuntimeRunStartCleanupReceipt(
                    2, intentId, sandboxId, 1, 1, sandboxKey, "released", "cleanup_complete")
                {
                    SandboxResource = resource
                });
            })),
            new CapturingLogger<RuntimeRunStartCleanupContinuation>(cleanupLogs));
        var credential = new SecretCredential("cancel-token", DateTimeOffset.UtcNow.AddMinutes(5));
        RuntimeRunStartCleanupOutcome cleanupOutcome;
        try
        {
            cleanupOutcome = await cleanup.ContinueAsync(new RuntimeRunStartCleanupWork(
                Project, Run, Tenant, _actor, new RuntimeActorAuthorization(credential, Tenant)), token);
        }
        finally
        {
            credential.Invalidate();
        }
        Assert.Equal(RuntimeRunStartCleanupOutcome.Terminal, cleanupOutcome);
        Assert.Equal(clearsCleanup ? 1 : 0, environmentCalls);
        Assert.Equal(clearsCleanup ? "cleanup_complete" : "cleanup_pending",
            (await startStore.FindCleanupIntentAsync(Tenant, Project, Run, token))!.State);
        Assert.Equal(0, _host.NativeTurns);
        Assert.Equal(!clearsCleanup, await _jobs.HasUnresolvedNativeWorkAsync(Project, Run, token));
        Assert.Equal(clearsCleanup ? "quiesced" : "send-admitted",
            (await _jobs.ReadAsync(Project, jobId, token))!.ExecutionPhase);
        if (clearsCleanup)
            Assert.Empty(cleanupLogs);
        else
        {
            var warning = Assert.Single(cleanupLogs);
            Assert.Contains(Run, warning, StringComparison.Ordinal);
            Assert.Contains("verified evidence that workflow generation stopped is missing", warning,
                StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task ZeroCreditHostCallbackRacesCancellationWithoutDeadlockAndReconcilesCleanup()
    {
        var (zeroRegistration, sourceOwner, sourceContext, sourceServices, grant) =
            await PrepareZeroCreditRuntimeAsync();
        _host.ZeroCreditRegistration = zeroRegistration;
        var intentId = Guid.NewGuid();
        try
        {
            var hostEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var callbackRecorded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseHost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _host.OnSendAsync = async (send, _, token) =>
            {
                hostEntered.TrySetResult();
                await RecordZeroCreditHostDenialAsync(
                    sourceOwner, sourceContext, zeroRegistration, grant, send, token);
                callbackRecorded.TrySetResult();
                await releaseHost.Task.WaitAsync(token);
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
                {
                    Headers = { CacheControl = new() { NoStore = true } }
                };
            };

            using var submit = await SubmitAsync("zero-credit-race-1");
            Assert.Equal(HttpStatusCode.Accepted, submit.StatusCode);
            var jobId = (await submit.Content.ReadFromJsonAsync<WorkflowGenerationJobEnvelope>(JsonOptions))!.JobId;
            var job = (await _jobs.ReadAsync(Project, jobId, CancellationToken.None))!;

            await using (var connection = await fixture.DataSource.OpenConnectionAsync())
            await using (var command = new NpgsqlCommand($"""
                INSERT INTO "{_schema}".runtime_run_start_intents
                    (tenant_id, project_id, run_id, root_session_id, accepted_selection_hash,
                     execution_fence, intent_id, bootstrap_operation_id, consume_operation_id,
                     exchange_operation_id, state, current_step)
                VALUES (@tenant, @project, @run, @root, @hash, @fence, @intent,
                        @bootstrap, @consume, @exchange, 'ready', 'ready')
                """, connection))
            {
                command.Parameters.AddWithValue("tenant", Tenant);
                command.Parameters.AddWithValue("project", Project);
                command.Parameters.AddWithValue("run", Run);
                command.Parameters.AddWithValue("root", Root);
                command.Parameters.AddWithValue("hash", job.AcceptedSelectionHash);
                command.Parameters.AddWithValue("fence", job.ExecutionFence);
                command.Parameters.AddWithValue("intent", intentId);
                command.Parameters.AddWithValue("bootstrap", Guid.NewGuid());
                command.Parameters.AddWithValue("consume", Guid.NewGuid());
                command.Parameters.AddWithValue("exchange", Guid.NewGuid());
                await command.ExecuteNonQueryAsync();
            }

            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await using var reader = _queue.ReadAllAsync(deadline.Token).GetAsyncEnumerator();
            Assert.True(await reader.MoveNextAsync());
            var execution = ExecuteAsync(reader.Current);

            // Worker now holds the job execution lock while waiting on Host; callback must succeed without deadlocking.
            await hostEntered.Task.WaitAsync(deadline.Token);
            await callbackRecorded.Task.WaitAsync(deadline.Token);

            // Cancel and attempt cleanup while the Host wait is in progress.
            var cancellation = CancellationSelection();
            var cancelProjects = new ProjectsRunSelectionClient(
                Client(new ProjectsHandler(cancellation)), _options,
                new ReviewedRemoteToolSnapshotStore(fixture.DataSource, _schema));
            var credential = new SecretCredential("cancel-token", DateTimeOffset.UtcNow.AddMinutes(5));
            var actor = new RuntimeActorAuthorization(credential, Tenant);
            try
            {
                await _sessions.CancelProjectRunAsync(
                    _actor, cancellation, "cancel-zero-credit", new CancelProjectRunRequest(),
                    async token =>
                    {
                        _ = await cancelProjects.ReadSelectionForCancelAsync(
                            actor, _actor, Project, Run, token);
                    },
                    deadline.Token);

                using (var afterCancel = await GetStatusAsync(jobId))
                {
                    Assert.Equal(HttpStatusCode.OK, afterCancel.StatusCode);
                    using var json = JsonDocument.Parse(await afterCancel.Content.ReadAsStringAsync());
                    Assert.Equal("cancelled", json.RootElement.GetProperty("status").GetString());
                    Assert.False(json.RootElement.TryGetProperty("zeroCreditNoSend", out _));
                }

                var environmentCalls = 0;
                var pendingHandler = new FixedHandler(request =>
                {
                    environmentCalls++;
                    return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
                });
                var startStore = new CoordinationRuntimeRunStartStore(fixture.DataSource, _schema);
                var pendingCleanup = new RuntimeRunStartCleanupContinuation(
                    startStore, cancelProjects, _registrationOwner, _jobs,
                    new RuntimeRunStartOptions(new Uri("https://environment.test/"), new Uri("https://broker.test/")),
                    new HostClientFactory(pendingHandler));
                var cleanupWork = new RuntimeRunStartCleanupWork(Project, Run, Tenant, _actor, actor);

                // Durable no-send proof lets cleanup reconcile without waiting for the worker lock.
                await Assert.ThrowsAnyAsync<Exception>(
                    () => pendingCleanup.ContinueAsync(cleanupWork, deadline.Token));
                Assert.Equal(1, environmentCalls);
                Assert.Equal("cleanup_pending",
                    (await startStore.FindCleanupIntentAsync(Tenant, Project, Run, deadline.Token))!.State);
                var lockedJob = await _jobs.ReadAsync(Project, jobId, deadline.Token);
                Assert.Equal("cancelled", lockedJob!.Status);
                Assert.Equal("quiesced", lockedJob.ExecutionPhase);

                // Unblock the worker, then verify cleanup remains retryable after the Environment error.
                releaseHost.TrySetResult();
                await execution.WaitAsync(deadline.Token);
                await _registrationOwner.RevokeAfterPlacementReleaseAsync(zeroRegistration, deadline.Token);
                await _registrationOwner.RevokeAfterPlacementReleaseAsync(_registration, deadline.Token);
                await Assert.ThrowsAnyAsync<Exception>(
                    () => pendingCleanup.ContinueAsync(cleanupWork, deadline.Token));
                Assert.Equal(2, environmentCalls);
                Assert.Equal("cleanup_pending",
                    (await startStore.FindCleanupIntentAsync(Tenant, Project, Run, deadline.Token))!.State);
                var quiesced = await _jobs.ReadAsync(Project, jobId, deadline.Token);
                Assert.Equal("cancelled", quiesced!.Status);
                Assert.Equal("quiesced", quiesced.ExecutionPhase);

                // Matching Environment release completes cleanup; repeating reconciliation does not repeat Environment call.
                var releaseCalls = 0;
                var completeHandler = new FixedHandler(request =>
                {
                    releaseCalls++;
                    return Response(request, new RuntimeRunStartCleanupReceipt(
                        2, intentId, Guid.Empty, 0, 0, null, "absent", "cleanup_complete"));
                });
                var completeCleanup = new RuntimeRunStartCleanupContinuation(
                    startStore, cancelProjects, _registrationOwner, _jobs,
                    new RuntimeRunStartOptions(new Uri("https://environment.test/"), new Uri("https://broker.test/")),
                    new HostClientFactory(completeHandler));
                await completeCleanup.ContinueAsync(cleanupWork, deadline.Token);
                await completeCleanup.ContinueAsync(cleanupWork, deadline.Token);
                Assert.Equal(1, releaseCalls);
                Assert.Equal("cleanup_complete",
                    (await startStore.FindCleanupIntentAsync(Tenant, Project, Run, deadline.Token))!.State);
            }
            finally
            {
                credential.Invalidate();
            }
        }
        finally
        {
            await sourceServices.DisposeAsync();
        }
    }

    [Fact]
    public async Task ZeroCreditCancellationWinningBeforeHostCallbackLeavesProofAbsentAndCleanupPending()
    {
        var (zeroRegistration, sourceOwner, sourceContext, sourceServices, grant) =
            await PrepareZeroCreditRuntimeAsync();
        _host.ZeroCreditRegistration = zeroRegistration;
        var intentId = Guid.NewGuid();
        try
        {
            var hostEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var allowCallback = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var callbackFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseHost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Exception? callbackFailure = null;
            _host.OnSendAsync = async (send, _, token) =>
            {
                hostEntered.TrySetResult();
                await allowCallback.Task.WaitAsync(token);
                try
                {
                    await RecordZeroCreditHostDenialAsync(
                        sourceOwner, sourceContext, zeroRegistration, grant, send, token);
                }
                catch (Exception ex)
                {
                    callbackFailure = ex;
                }
                finally
                {
                    callbackFinished.TrySetResult();
                }
                await releaseHost.Task.WaitAsync(token);
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
                {
                    Headers = { CacheControl = new() { NoStore = true } }
                };
            };

            using var submit = await SubmitAsync("zero-credit-cancel-wins-1");
            Assert.Equal(HttpStatusCode.Accepted, submit.StatusCode);
            var jobId = (await submit.Content.ReadFromJsonAsync<WorkflowGenerationJobEnvelope>(JsonOptions))!.JobId;
            var job = (await _jobs.ReadAsync(Project, jobId, CancellationToken.None))!;

            await using (var connection = await fixture.DataSource.OpenConnectionAsync())
            await using (var command = new NpgsqlCommand($"""
                INSERT INTO "{_schema}".runtime_run_start_intents
                    (tenant_id, project_id, run_id, root_session_id, accepted_selection_hash,
                     execution_fence, intent_id, bootstrap_operation_id, consume_operation_id,
                     exchange_operation_id, state, current_step)
                VALUES (@tenant, @project, @run, @root, @hash, @fence, @intent,
                        @bootstrap, @consume, @exchange, 'ready', 'ready')
                """, connection))
            {
                command.Parameters.AddWithValue("tenant", Tenant);
                command.Parameters.AddWithValue("project", Project);
                command.Parameters.AddWithValue("run", Run);
                command.Parameters.AddWithValue("root", Root);
                command.Parameters.AddWithValue("hash", job.AcceptedSelectionHash);
                command.Parameters.AddWithValue("fence", job.ExecutionFence);
                command.Parameters.AddWithValue("intent", intentId);
                command.Parameters.AddWithValue("bootstrap", Guid.NewGuid());
                command.Parameters.AddWithValue("consume", Guid.NewGuid());
                command.Parameters.AddWithValue("exchange", Guid.NewGuid());
                await command.ExecuteNonQueryAsync();
            }

            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await using var reader = _queue.ReadAllAsync(deadline.Token).GetAsyncEnumerator();
            Assert.True(await reader.MoveNextAsync());
            var execution = ExecuteAsync(reader.Current);

            await hostEntered.Task.WaitAsync(deadline.Token);

            // Cancel and revoke registration before the Host callback validates source authority.
            var cancellation = CancellationSelection();
            var cancelProjects = new ProjectsRunSelectionClient(
                Client(new ProjectsHandler(cancellation)), _options,
                new ReviewedRemoteToolSnapshotStore(fixture.DataSource, _schema));
            var credential = new SecretCredential("cancel-token", DateTimeOffset.UtcNow.AddMinutes(5));
            var actor = new RuntimeActorAuthorization(credential, Tenant);
            try
            {
                await _sessions.CancelProjectRunAsync(
                    _actor, cancellation, "cancel-before-callback", new CancelProjectRunRequest(),
                    async token =>
                    {
                        _ = await cancelProjects.ReadSelectionForCancelAsync(
                            actor, _actor, Project, Run, token);
                    },
                    deadline.Token);
                await _registrationOwner.RevokeAfterPlacementReleaseAsync(zeroRegistration, deadline.Token);

                allowCallback.TrySetResult();
                await callbackFinished.Task.WaitAsync(deadline.Token);
                Assert.NotNull(callbackFailure);

                releaseHost.TrySetResult();
                await execution.WaitAsync(deadline.Token);

                Assert.Null(await _jobs.ReadZeroCreditNoSendStatusAsync(job, deadline.Token));
                Assert.True(await _jobs.HasUnresolvedNativeWorkAsync(Project, Run, deadline.Token));

                var environmentCalls = 0;
                var startStore = new CoordinationRuntimeRunStartStore(fixture.DataSource, _schema);
                var cleanup = new RuntimeRunStartCleanupContinuation(
                    startStore, cancelProjects, _registrationOwner, _jobs,
                    new RuntimeRunStartOptions(new Uri("https://environment.test/"), new Uri("https://broker.test/")),
                    new HostClientFactory(new FixedHandler(_ =>
                    {
                        environmentCalls++;
                        return new HttpResponseMessage(HttpStatusCode.OK);
                    })));
                await cleanup.ContinueAsync(
                    new RuntimeRunStartCleanupWork(Project, Run, Tenant, _actor, actor), deadline.Token);
                Assert.Equal(0, environmentCalls);
                Assert.Equal("cleanup_pending",
                    (await startStore.FindCleanupIntentAsync(Tenant, Project, Run, deadline.Token))!.State);
            }
            finally
            {
                credential.Invalidate();
            }
        }
        finally
        {
            await sourceServices.DisposeAsync();
        }
    }

    [Fact]
    public async Task CancelEndpointAndDispatcherReplayCompleteCleanupOnceWithoutAWorkerHostLock()
    {
        var environmentId = RuntimeRunStartKeys.EnvironmentId(
            Tenant, Project, Run, Root, _registration.Binding.AcceptedSelectionHash);
        var sandboxResource = new ProviderResourceRef(ProviderSeam.Sandbox, "sandbox", "sandbox-resource-1", 1);
        await _registrationOwner.RevokeAfterPlacementReleaseAsync(_registration, CancellationToken.None);
        var (zeroRegistration, sourceOwner, sourceContext, sourceServices, grant) =
            await PrepareZeroCreditRuntimeAsync(environmentId, sandboxResource.ResourceId);
        _host.ZeroCreditRegistration = zeroRegistration;
        try
        {
            var hostDenied = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseHost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _host.OnSendAsync = async (send, _, token) =>
            {
                await RecordZeroCreditHostDenialAsync(
                    sourceOwner, sourceContext, zeroRegistration, grant, send, token);
                hostDenied.TrySetResult();
                await releaseHost.Task.WaitAsync(token);
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
                {
                    Headers = { CacheControl = new() { NoStore = true } }
                };
            };

            using var submit = await SubmitAsync("cancel-endpoint-replay-1");
            Assert.Equal(HttpStatusCode.Accepted, submit.StatusCode);
            var jobId = (await submit.Content.ReadFromJsonAsync<WorkflowGenerationJobEnvelope>(JsonOptions))!.JobId;

            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await using var reader = _queue.ReadAllAsync(deadline.Token).GetAsyncEnumerator();
            Assert.True(await reader.MoveNextAsync());
            var execution = ExecuteAsync(reader.Current);

            await hostDenied.Task.WaitAsync(deadline.Token);

            var startStore = new CoordinationRuntimeRunStartStore(fixture.DataSource, _schema);
            var intentId = Guid.NewGuid();
            var bootstrapOperationId = Guid.NewGuid();
            var sandboxOperationId = Guid.NewGuid();
            var sandboxKey = RuntimeRunStartKeys.SandboxIdempotencyKey(
                Tenant, Project, Run, Root, _registration.Binding.AcceptedSelectionHash, bootstrapOperationId);
            var placement = new RuntimeRunStartPlacementReceipt(
                1, environmentId, "profile", "volume-1", sandboxKey, 1, 1, 1,
                sandboxOperationId, sandboxResource, 1, 1, 1, 1, _registration.ExpiresAt);
            var receiptLinksJson = JsonSerializer.Serialize(
                new { placement }, new JsonSerializerOptions(JsonSerializerDefaults.Web));
            await using (var connection = await fixture.DataSource.OpenConnectionAsync())
            await using (var insert = new NpgsqlCommand($"""
                INSERT INTO "{_schema}".runtime_run_start_intents
                    (tenant_id, project_id, run_id, root_session_id, accepted_selection_hash,
                     execution_fence, intent_id, bootstrap_operation_id, consume_operation_id,
                     exchange_operation_id, state, current_step, environment_id, runtime_instance_id,
                     receipt_links, cleanup_obligation)
                VALUES (@tenant, @project, @run, @root, @selection, 1,
                        @intent, @bootstrap, @consume, @exchange, 'ready', 'ready',
                        @environment, @runtime, @links::jsonb, false)
                """, connection))
            {
                insert.Parameters.AddWithValue("tenant", Tenant);
                insert.Parameters.AddWithValue("project", Project);
                insert.Parameters.AddWithValue("run", Run);
                insert.Parameters.AddWithValue("root", Root);
                insert.Parameters.AddWithValue("selection", _registration.Binding.AcceptedSelectionHash);
                insert.Parameters.AddWithValue("intent", intentId);
                insert.Parameters.AddWithValue("bootstrap", bootstrapOperationId);
                insert.Parameters.AddWithValue("consume", Guid.NewGuid());
                insert.Parameters.AddWithValue("exchange", Guid.NewGuid());
                insert.Parameters.AddWithValue("environment", environmentId);
                insert.Parameters.AddWithValue("runtime", zeroRegistration.RuntimeInstanceId);
                insert.Parameters.AddWithValue("links", receiptLinksJson);
                await insert.ExecuteNonQueryAsync(deadline.Token);
            }

            var cancellation = CancellationSelection();
            var readerAuthorization = new ProjectsAuthorizationContext(
                1, Issuer, Subject, Tenant, 1, Project, Run,
                [new ProjectsAuthority("project", Project,
                    [new("acceptRunSelection", 1), new("readRunSelection", 1)])]);
            var endpointProjects = new ProjectsRunSelectionClient(
                Client(new FixedHandler(request =>
                {
                    if (request.RequestUri!.AbsolutePath == "/api/authorization/context")
                    {
                        return Response(
                            request,
                            request.Headers.Authorization?.Parameter == "admin-token"
                                ? cancellation.Authorization
                                : readerAuthorization);
                    }
                    return Response(request, _selection.Selection.Snapshot);
                })),
                _options,
                new ReviewedRemoteToolSnapshotStore(fixture.DataSource, _schema));
            var environmentCalls = 0;
            string? capturedReleaseBody = null;
            var releaseHandler = new FixedHandler(request =>
            {
                environmentCalls++;
                capturedReleaseBody = request.Content?.ReadAsStringAsync().GetAwaiter().GetResult();
                return Response(request, new RuntimeRunStartCleanupReceipt(
                    2, intentId, sandboxOperationId, 1, 1, sandboxKey, "released", "cleanup_complete")
                {
                    SandboxResource = sandboxResource
                });
            });
            var cleanupContinuation = new RuntimeRunStartCleanupContinuation(
                startStore, endpointProjects, _registrationOwner, _jobs,
                new RuntimeRunStartOptions(new Uri("https://environment.test/"), new Uri("https://broker.test/")),
                new HostClientFactory(releaseHandler));
            var workQueue = new RuntimeRunStartWorkQueue();
            var startContinuation = new RuntimeRunStartContinuation(
                startStore,
                _registrationOwner,
                null!,
                new RuntimeRunStartOptions(new Uri("https://environment.test/"), new Uri("https://broker.test/")),
                new HostClientFactory(releaseHandler),
                TimeProvider.System);
            var catalog = ProviderCatalog.Create([], [], []).Value!;
            var selectionContexts = new CoordinatorRunSelectionContextStore(
                fixture.DataSource, _schema, catalog, new ProviderResolver(catalog), []);
            var checkpoints = new PostgresMafCheckpointStore(fixture.DataSource, _schema, null);
            var events = new EventsAddressedMessageClient(Client(_materials), _options, new HttpContextAccessor());
            var dispatcher = new RuntimeRunStartDispatcher(
                startStore, workQueue, startContinuation, endpointProjects, _sessions, _decisions,
                selectionContexts, checkpoints, events, TimeProvider.System, _options);
            var runReadStore = new ProjectRunReadStore(fixture.DataSource, _schema);
            var actionGrants = new ExecutableActionGrantOwnerStore(
                fixture.DataSource, _options, TimeProvider.System, endpointProjects, new HttpContextAccessor());
            var sourceControlStore = new SourceControlOwnerStore(
                fixture.DataSource, _schema, catalog, new ProviderResolver(catalog));
            var usageSourceStore = new RuntimeUsageSourceStore(fixture.DataSource, _options, TimeProvider.System);

            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseTestServer();
            builder.Services.AddAuthentication("test").AddScheme<AuthenticationSchemeOptions, DualRoleTestAuthentication>(
                "test", _ => { });
            builder.Services.AddAuthorization();
            builder.Services.AddSingleton(_options);
            builder.Services.AddSingleton(endpointProjects);
            builder.Services.AddSingleton(_sessions);
            builder.Services.AddSingleton(_decisions);
            builder.Services.AddSingleton(selectionContexts);
            builder.Services.AddSingleton(checkpoints);
            builder.Services.AddSingleton(events);
            builder.Services.AddSingleton(startStore);
            builder.Services.AddSingleton(dispatcher);
            builder.Services.AddSingleton(runReadStore);
            builder.Services.AddSingleton(actionGrants);
            builder.Services.AddSingleton(_registrationOwner);
            builder.Services.AddSingleton(_jobs);
            builder.Services.AddSingleton(new BacklogOwnerStore(
                fixture.DataSource, _schema));
            builder.Services.AddSingleton(sourceControlStore);
            builder.Services.AddSingleton(usageSourceStore);
            builder.Services.AddSingleton(TimeProvider.System);
            await using var endpointApp = builder.Build();
            endpointApp.UseAuthentication();
            endpointApp.UseAuthorization();
            endpointApp.MapProjectRunEndpoints();
            endpointApp.MapCoordinationEndpoints();
            await endpointApp.StartAsync(deadline.Token);

            using var client = endpointApp.GetTestClient();
            async Task<HttpResponseMessage> PostCancelAsync(string token = "admin-token")
            {
                using var request = new HttpRequestMessage(
                    HttpMethod.Post, $"/api/projects/{Project}/runs/{Run}/cancel")
                {
                    Content = JsonContent.Create(new CancelProjectRunRequest("credit-zero cleanup"))
                };
                request.Headers.Add("Authorization", $"Bearer {token}");
                request.Headers.Add("X-Agentweaver-Tenant", Tenant);
                request.Headers.Add("Idempotency-Key", "cancel-job-lock-replay");
                return await client.SendAsync(request, deadline.Token);
            }
            async Task<OwnerRunStatus> GetRunStatusAsync()
            {
                using var request = new HttpRequestMessage(
                    HttpMethod.Get, $"/api/projects/{Project}/runs/{Run}/coordination/status");
                request.Headers.Add("Authorization", "Bearer reader-token");
                request.Headers.Add("X-Agentweaver-Tenant", Tenant);
                using var response = await client.SendAsync(request, deadline.Token);
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                return (await response.Content.ReadFromJsonAsync<OwnerRunStatus>(JsonOptions))!;
            }

            // Run-bound reader cannot cancel; unbound admin cancels while the worker waits on Host.
            using var deniedCancel = await PostCancelAsync("reader-token");
            Assert.Equal(HttpStatusCode.Forbidden, deniedCancel.StatusCode);

            using var firstCancel = await PostCancelAsync();
            Assert.Equal(HttpStatusCode.OK, firstCancel.StatusCode);
            var firstReceipt = (await firstCancel.Content.ReadFromJsonAsync<CancelProjectRunResponse>(JsonOptions))!;
            Assert.Equal("cancelled", firstReceipt.State);
            Assert.NotNull(firstReceipt.CancelledAt);
            Assert.Equal(1, workQueue.PendingCount);

            await using var workReader = workQueue.ReadAllAsync(deadline.Token).GetAsyncEnumerator();
            Assert.True(await workReader.MoveNextAsync());
            var firstWork = Assert.IsType<RuntimeRunStartCleanupWork>(workReader.Current);
            await cleanupContinuation.ContinueAsync(firstWork, deadline.Token);
            Assert.Equal(1, environmentCalls);
            Assert.Equal(0, workQueue.PendingCount);

            // Durable no-send proof allows cleanup to finish without the old worker lock.
            var lockedStatus = await GetRunStatusAsync();
            Assert.Equal("cancelled", lockedStatus.ExecutionState);
            Assert.Equal("complete", lockedStatus.RuntimeCleanup?.State);
            Assert.Equal(1, lockedStatus.RuntimeCleanup?.Total);
            Assert.Equal(0, lockedStatus.RuntimeCleanup?.Pending);
            Assert.Equal(1, lockedStatus.RuntimeCleanup?.Complete);
            Assert.Equal(0, workQueue.PendingCount);

            // Releasing the worker does not repeat the completed cleanup.
            releaseHost.TrySetResult();
            await execution.WaitAsync(deadline.Token);

            var unlockedStatus = await GetRunStatusAsync();
            Assert.Equal("complete", unlockedStatus.RuntimeCleanup?.State);
            Assert.Equal(1, unlockedStatus.RuntimeCleanup?.Total);
            Assert.Equal(0, unlockedStatus.RuntimeCleanup?.Pending);
            Assert.Equal(1, unlockedStatus.RuntimeCleanup?.Complete);
            Assert.Equal(lockedStatus.ExecutionFence, unlockedStatus.ExecutionFence);
            Assert.Equal(lockedStatus.StateVersion, unlockedStatus.StateVersion);
            Assert.Equal(0, workQueue.PendingCount);

            // Same-key replay through the real endpoint returns the saved receipt and requeues cleanup once.
            using var replayCancel = await PostCancelAsync();
            Assert.Equal(HttpStatusCode.OK, replayCancel.StatusCode);
            var replayReceipt = (await replayCancel.Content.ReadFromJsonAsync<CancelProjectRunResponse>(JsonOptions))!;
            Assert.Equal(firstReceipt, replayReceipt);
            Assert.Equal(1, workQueue.PendingCount);

            Assert.True(await workReader.MoveNextAsync());
            var replayWork = Assert.IsType<RuntimeRunStartCleanupWork>(workReader.Current);
            await cleanupContinuation.ContinueAsync(replayWork, deadline.Token);
            Assert.Equal(1, environmentCalls);
            Assert.NotNull(capturedReleaseBody);
            Assert.Contains(sandboxResource.ResourceId, capturedReleaseBody, StringComparison.Ordinal);
            Assert.Contains(intentId.ToString("D"), capturedReleaseBody, StringComparison.OrdinalIgnoreCase);

            // Verify owned resource release and registration revocation without a second cancellation transition.
            var registrationStore = new RuntimeRegistrationStore(fixture.DataSource, _schema, TimeProvider.System);
            var revoked = await registrationStore.ReadAsync(zeroRegistration.RuntimeInstanceId, deadline.Token);
            Assert.Equal(RuntimeRegistrationState.Revoked, revoked?.State);

            var completedStatus = await GetRunStatusAsync();
            Assert.Equal("cancelled", completedStatus.ExecutionState);
            Assert.Equal(lockedStatus.ExecutionFence, completedStatus.ExecutionFence);
            Assert.Equal(lockedStatus.StateVersion, completedStatus.StateVersion);
            Assert.Equal("complete", completedStatus.RuntimeCleanup?.State);
            Assert.Equal(1, completedStatus.RuntimeCleanup?.Total);
            Assert.Equal(0, completedStatus.RuntimeCleanup?.Pending);
            Assert.Equal(1, completedStatus.RuntimeCleanup?.Complete);
        }
        finally
        {
            await sourceServices.DisposeAsync();
        }
    }

    [Fact]
    public async Task PinnedPodRouteUsesPinnedClientForReadinessAndSendAndRejectsDriftBeforeAdmission()
    {
        var configureUrl = new Uri("https://agenthost-runtime.agentweaver.svc.cluster.local:8443/runtime/v1/configure");
        var registrationStore = new RuntimeRegistrationStore(fixture.DataSource, _schema, TimeProvider.System);
        var pinnedRegistration = await registrationStore.ReplaceAsync(
            _registration,
            Guid.NewGuid(),
            _registration.Binding with { ConfigureEndpoint = configureUrl },
            _registration.ExpiresAt,
            CancellationToken.None);
        _placement = _placement with { ConfigureEndpoint = configureUrl };
        var pinnedPlacement = _placement;
        var podEndpointA = new SandboxRuntimeHttpsEndpoint(
            new Uri("https://sandbox-a.agentweaver.svc.cluster.local:8443/"),
            "10.2.3.4", "pod-uid-a", "svc-uid-a")
        {
            ReceiverConfigureEndpoint = configureUrl
        };
        var podEndpointB = new SandboxRuntimeHttpsEndpoint(
            new Uri("https://sandbox-b.agentweaver.svc.cluster.local:8443/"),
            "10.2.3.5", "pod-uid-b", "svc-uid-b")
        {
            ReceiverConfigureEndpoint = configureUrl
        };

        var currentPodEndpoint = podEndpointA;
        var readinessCalls = 0;
        var clientNames = new List<string>();
        var seenEndpoints = new List<(string Path, SandboxRuntimeHttpsEndpoint? Endpoint)>();
        var envHandler = new FixedHandler(request =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/readiness", StringComparison.Ordinal))
            {
                Assert.Contains("includeHostRoute=true", request.RequestUri.Query, StringComparison.Ordinal);
                readinessCalls++;
                var readiness = new EnvironmentRuntimeReadinessContext(
                    1,
                    pinnedPlacement,
                    DateTimeOffset.UtcNow.AddMinutes(-1),
                    new SandboxObservation(
                        pinnedPlacement.Resource,
                        SandboxObservedState.Ready,
                        pinnedPlacement.ProviderFencingGeneration,
                        true,
                        true,
                        1,
                        [
                            new(SandboxStartupPhase.Scheduled, 1, DateTimeOffset.UtcNow.AddSeconds(-5)),
                            new(SandboxStartupPhase.ImageReady, 1, DateTimeOffset.UtcNow.AddSeconds(-4),
                                pinnedPlacement.Image!.Digest, pinnedPlacement.Image.CompressedPullBytes),
                            new(SandboxStartupPhase.Started, 1, DateTimeOffset.UtcNow.AddSeconds(-3)),
                            new(SandboxStartupPhase.Configured, 1, DateTimeOffset.UtcNow.AddSeconds(-2)),
                            new(SandboxStartupPhase.Ready, 1, DateTimeOffset.UtcNow.AddSeconds(-1))
                        ])
                    {
                        RuntimeEndpoint = currentPodEndpoint
                    },
                    new SandboxStartupTimeBudgets(300, 90, 30, 30, 180, 600),
                    "/workspace")
                {
                    HostRoute = new RuntimeHostRoute(1, RuntimeHostRouteMode.PinnedPod)
                    {
                        Endpoint = currentPodEndpoint
                    }
                };
                return Response(request, readiness);
            }
            return Response(request, pinnedPlacement);
        });

        var catalog = ProviderCatalog.Create([], [], []).Value!;
        var contexts = new CoordinatorRunSelectionContextStore(
            fixture.DataSource, _schema, catalog, new ProviderResolver(catalog), []);
        var checkpoints = new PostgresMafCheckpointStore(fixture.DataSource, _schema, null);
        var pinnedRegistrationOwner = new RuntimeRegistrationOwner(
            _options, _projects, _sessions, _decisions, contexts, checkpoints, registrationStore,
            new RuntimeEnvironmentContextClient(
                Client(envHandler),
                new RuntimeRegistrationOwnerOptions(new Uri("https://environment.test/"))),
            TimeProvider.System);
        var hostHandler = new HostHandler(pinnedRegistration, _materials);
        var hostInspector = new InspectingHandler(request =>
        {
            request.Options.TryGetValue(
                new HttpRequestOptionsKey<SandboxRuntimeHttpsEndpoint>("Agentweaver.SandboxRuntimeEndpoint"),
                out var ep);
            seenEndpoints.Add((request.RequestUri!.AbsolutePath, ep));
        })
        {
            InnerHandler = hostHandler
        };
        var recordingFactory = new RecordingHostClientFactory(
            name =>
            {
                clientNames.Add(name);
                return hostInspector;
            });
        var actionGrants = new ExecutableActionGrantOwnerStore(
            fixture.DataSource, _options, TimeProvider.System, _projects, new HttpContextAccessor());
        var events = new EventsAddressedMessageClient(
            Client(_materials), _options, new HttpContextAccessor());
        var logs = new List<string>();
        var pinnedExecutor = new WorkflowGenerationExecutor(
            _jobs, _projects, _sessions, _decisions, pinnedRegistrationOwner, actionGrants, events,
            recordingFactory, TimeProvider.System, _app!.Services,
            new CapturingLogger<WorkflowGenerationExecutor>(logs));

        // 1. PinnedPod route uses -pinned client and attaches EndpointOption on both readiness and send.
        using var submit = await SubmitAsync("pinned-pod-1");
        Assert.Equal(HttpStatusCode.Accepted, submit.StatusCode);
        var jobId = (await submit.Content.ReadFromJsonAsync<WorkflowGenerationJobEnvelope>(JsonOptions))!.JobId;
        hostHandler.Job = await _jobs.ReadAsync(Project, jobId, CancellationToken.None);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var reader = _queue.ReadAllAsync(deadline.Token).GetAsyncEnumerator();
        Assert.True(await reader.MoveNextAsync());
        await pinnedExecutor.ExecuteAsync(reader.Current, CancellationToken.None);

        var completed = await _jobs.ReadAsync(Project, jobId, CancellationToken.None);
        Assert.NotNull(completed);
        Assert.True(completed!.Status == "completed",
            $"Expected completed, got {completed.Status} ({completed.FailureCode}); logs=[{string.Join(" | ", logs)}]; clientNames=[{string.Join(",", clientNames)}]; readinessCalls={readinessCalls}; seen={seenEndpoints.Count}");
        Assert.Equal(["casting-generation-host-pinned", "casting-generation-host-pinned"], clientNames);
        Assert.Equal(2, seenEndpoints.Count);
        Assert.All(seenEndpoints, item => Assert.Equal(podEndpointA, item.Endpoint));

        // 2. Route drift between readiness and pre-send stops before MarkSendAdmittedAsync with no send.
        clientNames.Clear();
        seenEndpoints.Clear();
        readinessCalls = 0;
        var driftEnvHandler = new FixedHandler(request =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/readiness", StringComparison.Ordinal))
            {
                readinessCalls++;
                var ep = readinessCalls == 1 ? podEndpointA : podEndpointB;
                var readiness = new EnvironmentRuntimeReadinessContext(
                    1,
                    pinnedPlacement,
                    DateTimeOffset.UtcNow.AddMinutes(-1),
                    new SandboxObservation(
                        pinnedPlacement.Resource,
                        SandboxObservedState.Ready,
                        pinnedPlacement.ProviderFencingGeneration,
                        true,
                        true,
                        1,
                        [
                            new(SandboxStartupPhase.Scheduled, 1, DateTimeOffset.UtcNow.AddSeconds(-5)),
                            new(SandboxStartupPhase.ImageReady, 1, DateTimeOffset.UtcNow.AddSeconds(-4),
                                pinnedPlacement.Image!.Digest, pinnedPlacement.Image.CompressedPullBytes),
                            new(SandboxStartupPhase.Started, 1, DateTimeOffset.UtcNow.AddSeconds(-3)),
                            new(SandboxStartupPhase.Configured, 1, DateTimeOffset.UtcNow.AddSeconds(-2)),
                            new(SandboxStartupPhase.Ready, 1, DateTimeOffset.UtcNow.AddSeconds(-1))
                        ])
                    {
                        RuntimeEndpoint = ep
                    },
                    new SandboxStartupTimeBudgets(300, 90, 30, 30, 180, 600),
                    "/workspace")
                {
                    HostRoute = new RuntimeHostRoute(1, RuntimeHostRouteMode.PinnedPod)
                    {
                        Endpoint = ep
                    }
                };
                return Response(request, readiness);
            }
            return Response(request, pinnedPlacement);
        });
        var driftOwner = new RuntimeRegistrationOwner(
            _options, _projects, _sessions, _decisions, contexts, checkpoints, registrationStore,
            new RuntimeEnvironmentContextClient(
                Client(driftEnvHandler),
                new RuntimeRegistrationOwnerOptions(new Uri("https://environment.test/"))),
            TimeProvider.System);
        var driftExecutor = new WorkflowGenerationExecutor(
            _jobs, _projects, _sessions, _decisions, driftOwner, actionGrants, events,
            recordingFactory, TimeProvider.System, _app!.Services,
            NullLogger<WorkflowGenerationExecutor>.Instance);

        using var submitDrift = await SubmitAsync("pinned-pod-drift-1");
        Assert.Equal(HttpStatusCode.Accepted, submitDrift.StatusCode);
        var driftJobId = (await submitDrift.Content.ReadFromJsonAsync<WorkflowGenerationJobEnvelope>(JsonOptions))!.JobId;
        Assert.True(await reader.MoveNextAsync());
        await driftExecutor.ExecuteAsync(reader.Current, CancellationToken.None);

        var failedDrift = await _jobs.ReadAsync(Project, driftJobId, CancellationToken.None);
        Assert.NotNull(failedDrift);
        Assert.Equal("failed", failedDrift!.Status);
        Assert.NotEqual("send-admitted", failedDrift.ExecutionPhase);
        Assert.DoesNotContain(seenEndpoints, item => item.Path.EndsWith("/a2a/message:send", StringComparison.Ordinal));
    }

    private sealed class CapturingLogger<T>(List<string> logs) : ILogger<T>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) =>
            logs.Add($"{formatter(state, exception)} :: {exception}");
    }

    private sealed class InspectingHandler(Action<HttpRequestMessage> onRequest) : DelegatingHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            onRequest(request);
            return base.SendAsync(request, token);
        }
    }

    private sealed class RecordingHostClientFactory(Func<string, HttpMessageHandler> resolveHandler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(resolveHandler(name), disposeHandler: false);
    }

    private async Task<(
        RuntimeRegistration Registration,
        RuntimeUsageSourceOwner Owner,
        HttpContext Context,
        ServiceProvider Services,
        RuntimeGrantReceipt Grant)> PrepareZeroCreditRuntimeAsync(
        string? environmentId = null,
        string? placementUid = null)
    {
        var zeroBinding = _registration.Binding with
        {
            CopilotHardCreditLimit = 0m,
            EnvironmentId = environmentId ?? _registration.Binding.EnvironmentId,
            PlacementUid = placementUid ?? _registration.Binding.PlacementUid,
            ObservationEndpoint = new("https://runtime.test/internal/runtime/observations")
        };
        _placement = _placement with
        {
            EnvironmentId = zeroBinding.EnvironmentId,
            Resource = new(ProviderSeam.Sandbox, "sandbox", zeroBinding.PlacementUid, zeroBinding.PlacementGeneration),
            Placement = new(zeroBinding.PlacementUid),
            ObservationEndpoint = zeroBinding.ObservationEndpoint,
            RuntimeOwnerContext = _placement.RuntimeOwnerContext! with { CopilotHardCreditLimit = 0m }
        };
        var registrations = new RuntimeRegistrationStore(fixture.DataSource, _schema, TimeProvider.System);
        var zeroRegistration = await registrations.RegisterAsync(
            zeroBinding, _registration.ExpiresAt, CancellationToken.None);
        var grant = new RuntimeGrantReceipt(
            Guid.Parse("ad450d07-7317-45bc-88aa-df9b9be0e6f4"),
            zeroRegistration.RuntimeInstanceId,
            zeroRegistration.Revision,
            1,
            Issuer,
            RuntimeCredentialPurpose.Observe,
            zeroBinding.ObservationEndpoint,
            RuntimeCredentialState.Active,
            RuntimeContractValidation.RegistrationHash(zeroRegistration),
            zeroRegistration.ExpiresAt,
            DateTimeOffset.UtcNow);
        var brokerHttp = Client(new FixedHandler(request => Response(request, grant)));
        var sourceStore = new RuntimeUsageSourceStore(fixture.DataSource, _options, TimeProvider.System);
        var sourceOwner = new RuntimeUsageSourceOwner(
            sourceStore,
            _registrationOwner,
            new RuntimeUsageBrokerClient(brokerHttp, new(new Uri("https://broker.test/"))),
            _projects,
            _options,
            TimeProvider.System);
        var services = new ServiceCollection()
            .AddSingleton<IAuthenticationService>(new FixedAuthentication())
            .BuildServiceProvider();
        var context = new DefaultHttpContext { User = Principal(), RequestServices = services };
        context.Request.Headers.Authorization = "Bearer test-token";
        context.Request.Headers["X-Agentweaver-Tenant"] = Tenant;

        var proof = new RuntimeCredentialHttpRequest(
            grant.GrantId, grant.RuntimeInstanceId, grant.Revision, RuntimeCredentialPurpose.Observe,
            grant.Audience, grant.ConfigurationHash, new string('e', 64), grant.ExpiresAt, Guid.Empty);
        var sdkFacts = new SdkSessionFacts(
            zeroRegistration.RuntimeInstanceId,
            RuntimeContractValidation.NativeSessionId(zeroBinding),
            "1.0.18", "1.0.97", zeroBinding.ModelSelectionReference!, "gpt-5",
            new string('c', 64), 1, "hosted-copilot", SdkMeterSources.CopilotNanoAiu,
            zeroBinding.AcceptedSelectionHash, zeroRegistration.Revision);
        await sourceOwner.RegisterAsync(
            context, zeroRegistration.RuntimeInstanceId, new(proof, sdkFacts), CancellationToken.None);
        return (zeroRegistration, sourceOwner, context, services, grant);
    }

    private static async Task RecordZeroCreditHostDenialAsync(
        RuntimeUsageSourceOwner sourceOwner,
        HttpContext context,
        RuntimeRegistration registration,
        RuntimeGrantReceipt grant,
        RuntimeA2ASendRequest send,
        CancellationToken cancellationToken)
    {
        var proof = new RuntimeCredentialHttpRequest(
            grant.GrantId, grant.RuntimeInstanceId, grant.Revision, RuntimeCredentialPurpose.Observe,
            grant.Audience, grant.ConfigurationHash, new string('e', 64), grant.ExpiresAt, Guid.Empty);
        var sdkFacts = new SdkSessionFacts(
            registration.RuntimeInstanceId,
            RuntimeContractValidation.NativeSessionId(registration.Binding),
            "1.0.18", "1.0.97", registration.Binding.ModelSelectionReference!, "gpt-5",
            new string('c', 64), 1, "hosted-copilot", SdkMeterSources.CopilotNanoAiu,
            registration.Binding.AcceptedSelectionHash, registration.Revision);
        var sourceReceipt = new RuntimeSdkSourceReceipt(
            registration.RuntimeInstanceId, registration.Revision, grant.GrantId, sdkFacts,
            RuntimeUsageSourceReceiptContract.HashSource(registration, sdkFacts),
            DateTimeOffset.UtcNow);
        var requestHash = RuntimeFixedCreditGuardContract.HashHostRequest(send);
        var guard = RuntimeFixedCreditGuardContract.Seal(new RuntimeFixedCreditGuardReceipt(
            1, RuntimeFixedCreditGuardStage.HostPreQueue, RuntimeFixedCreditGuardCode.HardLimitZero,
            registration, RuntimeContractValidation.RegistrationHash(registration),
            send.Message.MessageId, requestHash, sourceReceipt.CanonicalPayloadHash,
            grant.GrantId, grant.Revision, DateTimeOffset.UtcNow, string.Empty));
        var cursorHash = new string('c', 64);
        var evidence = RuntimeFixedCreditGuardContract.Seal(new RuntimeFixedCreditNoSendReceipt(
            1, registration.RuntimeInstanceId, registration.Revision, registration.Binding.ExecutionFence,
            send.Message.MessageId, RuntimeFixedCreditGuardStage.HostPreQueue,
            guard.CanonicalPayloadHash, guard.RegistrationHash, sourceReceipt.CanonicalPayloadHash,
            grant.GrantId, grant.Revision,
            RuntimeContractValidation.Hash(Encoding.UTF8.GetBytes(sdkFacts.SdkSessionId)),
            cursorHash, cursorHash, 0, true, DateTimeOffset.UtcNow, string.Empty));
        _ = await sourceOwner.RecordFixedCreditGuardAsync(context, new(proof, guard), cancellationToken)
            .ConfigureAwait(false);
        _ = await sourceOwner.RecordFixedCreditNoSendAsync(
            context, new(proof, guard, evidence), cancellationToken).ConfigureAwait(false);
    }

    private async Task<Guid> SubmitAndExecuteAsync(string key)
    {
        using var response = await SubmitAsync(key);
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.Accepted, body);
        var envelope = JsonSerializer.Deserialize<WorkflowGenerationJobEnvelope>(body, JsonOptions)!;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var reader = _queue.ReadAllAsync(deadline.Token).GetAsyncEnumerator();
        Assert.True(await reader.MoveNextAsync());
        Assert.Equal(envelope.JobId, reader.Current.JobId);
        await ExecuteAsync(reader.Current);
        return envelope.JobId;
    }

    private async Task SetFailureTriggerAsync(string table, string operation, string condition)
    {
        await using var connection = await fixture.DataSource.OpenConnectionAsync();
        await using var command = new NpgsqlCommand($"""
            CREATE FUNCTION "{_schema}".inject_workflow_test_failure() RETURNS trigger
            LANGUAGE plpgsql AS $$ BEGIN RAISE EXCEPTION 'injected storage failure'; END $$;
            CREATE TRIGGER workflow_test_failure BEFORE {operation} ON "{_schema}"."{table}"
            FOR EACH ROW WHEN ({condition}) EXECUTE FUNCTION "{_schema}".inject_workflow_test_failure();
            """, connection);
        await command.ExecuteNonQueryAsync();
    }

    private async Task ClearFailureTriggerAsync(string table)
    {
        await using var connection = await fixture.DataSource.OpenConnectionAsync();
        await using var command = new NpgsqlCommand($"""
            DROP TRIGGER workflow_test_failure ON "{_schema}"."{table}";
            DROP FUNCTION "{_schema}".inject_workflow_test_failure();
            """, connection);
        await command.ExecuteNonQueryAsync();
    }

    private Task<HttpResponseMessage> SubmitAsync(string key) =>
        SubmitAsync(_app, key, "test-token", _projectWriterToken);

    private async Task<HttpResponseMessage> SubmitAsync(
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

    private WebApplication CreateTestApplication(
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
        builder.Services.AddSingleton(new BacklogOwnerStore(
            fixture.DataSource, _schema));
        builder.Services.AddSingleton(jobs);
        builder.Services.AddSingleton(queue);
        builder.Services.AddSingleton(timeProvider ?? TimeProvider.System);
        var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapWorkflowGenerationEndpoints();
        return app;
    }

    private Task<HttpResponseMessage> GetStatusAsync(Guid jobId) => GetJobAsync(jobId, "");

    private Task<HttpResponseMessage> GetResultAsync(Guid jobId) => GetJobAsync(jobId, "/result");

    private AuthorizedRunSelection CancellationSelection() => _selection with
    {
        Authorization = new ProjectsAuthorizationContext(
            1, Issuer, Subject, Tenant, 1, Project, null,
            [new ProjectsAuthority("project", Project, [new("cancelRun", 1)])])
    };

    private async Task<HttpResponseMessage> GetJobAsync(Guid jobId, string suffix)
    {
        using var client = _app.GetTestClient();
        using var message = new HttpRequestMessage(
            HttpMethod.Get, $"/api/projects/{Project}/workflows/generation-jobs/{jobId:D}{suffix}");
        message.Headers.Authorization = new("Bearer", "test-token");
        message.Headers.Add("X-Agentweaver-Tenant", Tenant);
        return await client.SendAsync(message);
    }

    private async Task ExecuteAsync(WorkflowGenerationWork work)
    {
        _host.Job = await _jobs.ReadAsync(Project, work.JobId, CancellationToken.None);
        try
        {
            await _executor.ExecuteAsync(work, CancellationToken.None);
        }
        finally
        {
            work.Actor.Bearer.Invalidate();
            work.ProjectWriterBearer.Invalidate();
        }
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

    private sealed class TestAuthentication(
        IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync() =>
            Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(
                Principal(), new AuthenticationProperties
                {
                    ExpiresUtc = DateTimeOffset.UtcNow.AddMinutes(
                        Context.Request.Headers.Authorization == "Bearer short-expiry-run-token" ? 5 : 30)
                },
                Scheme.Name)));
    }

    private sealed class DualRoleTestAuthentication(
        IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var header = Context.Request.Headers.Authorization.ToString();
            ClaimsPrincipal? principal = header switch
            {
                "Bearer admin-token" => new ClaimsPrincipal(new ClaimsIdentity(
                [
                    new Claim("iss", Issuer),
                    new Claim("sub", Subject),
                    new Claim("tid", Tenant),
                    new Claim("aud", "orchestrator"),
                    new Claim("aud", "projects"),
                    new Claim("scope", "api.read projects.orchestrator projects.admin")
                ], Scheme.Name)),
                "Bearer reader-token" => new ClaimsPrincipal(new ClaimsIdentity(
                [
                    new Claim("iss", Issuer),
                    new Claim("sub", Subject),
                    new Claim("tid", Tenant),
                    new Claim("aud", "orchestrator"),
                    new Claim("aud", "projects"),
                    new Claim("scope", "api.read projects.orchestrator"),
                    new Claim("project_id", Project),
                    new Claim("run_id", Run)
                ], Scheme.Name)),
                _ => null
            };
            return Task.FromResult(principal is null
                ? AuthenticateResult.NoResult()
                : AuthenticateResult.Success(new AuthenticationTicket(
                    principal,
                    new AuthenticationProperties { ExpiresUtc = DateTimeOffset.UtcNow.AddMinutes(30) },
                    Scheme.Name)));
        }
    }

    private sealed class FixedAuthentication : IAuthenticationService
    {
        public Task<AuthenticateResult> AuthenticateAsync(HttpContext context, string? scheme) =>
            Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(
                context.User, new AuthenticationProperties { ExpiresUtc = DateTimeOffset.UtcNow.AddMinutes(5) },
                "test")));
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

    private static HttpResponseMessage Response(HttpRequestMessage request, object value) => new(HttpStatusCode.OK)
    {
        RequestMessage = request,
        Content = JsonContent.Create(value, value.GetType(), options: JsonOptions),
        Headers = { CacheControl = new() { NoStore = true } }
    };

    private sealed class FixedHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            Task.FromResult(respond(request));
    }

    private static string CreateProjectWriterToken()
    {
        var now = DateTime.UtcNow;
        var token = new JwtSecurityToken(
            Issuer,
            "orchestrator",
            [],
            now.AddMinutes(-1),
            now.AddMinutes(10));
        return new JwtSecurityTokenHandler().WriteToken(token);
    }

    private sealed class ProjectsHandler(
        AuthorizedRunSelection selection,
        string projectWriterToken = "") : HttpMessageHandler
    {
        public string ProjectWriterToken { get; set; } = projectWriterToken;
        public ProjectsAuthorizationContext ProjectWriterAuthority { get; set; } = new(
            1, Issuer, Subject, Tenant, 1, null, null,
            [new ProjectsAuthority("project", Project, [new("writeProjects", 1)])]);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            Task.FromResult(Response(
                request,
                request.RequestUri!.AbsolutePath == "/api/authorization/context"
                    ? request.Headers.Authorization?.Parameter == ProjectWriterToken
                        ? ProjectWriterAuthority
                        : selection.Authorization
                    : selection.Selection.Snapshot));
    }

    private sealed class ManualTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        private DateTimeOffset _utcNow = utcNow;

        public override DateTimeOffset GetUtcNow() => _utcNow;

        public void Advance(TimeSpan amount) => _utcNow = _utcNow.Add(amount);
    }

    private sealed class MaterialHandler : HttpMessageHandler
    {
        public Dictionary<Guid, SessionMaterialReadResult> Results { get; } = [];
        public int FailReads { get; set; }
        public bool PauseOnCache { get; set; }
        public TaskCompletionSource Paused { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (FailReads > 0)
            {
                FailReads--;
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
                {
                    RequestMessage = request,
                    Headers = { CacheControl = new() { NoStore = true } }
                };
            }
            if (PauseOnCache && request.RequestUri!.AbsolutePath.EndsWith("/SdkCache", StringComparison.Ordinal))
            {
                PauseOnCache = false;
                Paused.TrySetResult();
                await Release.Task.WaitAsync(token);
            }
            var parts = request.RequestUri!.AbsolutePath.Split('/');
            var id = Guid.Parse(parts[^2]);
            return Response(request, Results[id]);
        }
    }

    private sealed class HostClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class HostHandler(RuntimeRegistration registration, MaterialHandler materials) : HttpMessageHandler
    {
        private readonly Dictionary<Guid, RuntimeA2AResponse> _responses = [];
        public WorkflowGenerationJob? Job { get; set; }
        public int NativeTurns { get; private set; }
        public List<Guid> Requests { get; } = [];
        public bool LoseResponse { get; set; }
        public TaskCompletionSource TurnAdmitted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseTurn { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Func<RuntimeA2ASendRequest, RuntimeGrantReceipt, CancellationToken, Task<HttpResponseMessage?>>? OnSendAsync { get; set; }
        public Func<RuntimeRootTurnCompletionReceipt, CancellationToken, Task>? OnCompletionHandoffAsync { get; set; }
        public RuntimeRegistration? ZeroCreditRegistration { get; set; }
        public string Output { get; set; } = JsonSerializer.Serialize(
            WorkflowTestData.Definition(
                WorkflowDefinitionOrigin.Generated, WorkflowTestData.Fixed("setup", 0, [], ["docs/plan.md"])),
            JsonOptions);

        public void ForgetResponses() => _responses.Clear();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var activeRegistration = ZeroCreditRegistration ?? registration;
            var grant = new RuntimeGrantReceipt(
                Guid.Parse("ad450d07-7317-45bc-88aa-df9b9be0e6f4"), activeRegistration.RuntimeInstanceId,
                activeRegistration.Revision, 1, Issuer, RuntimeCredentialPurpose.Observe,
                activeRegistration.Binding.ObservationEndpoint, RuntimeCredentialState.Active,
                new string('d', 64), activeRegistration.ExpiresAt, activeRegistration.ExpiresAt.AddMinutes(-1));
            if (request.RequestUri!.AbsolutePath.EndsWith("/readiness", StringComparison.Ordinal))
            {
                var phases = Enum.GetValues<SandboxStartupPhase>()
                    .Select(phase => new SandboxStartupPhaseObservation(
                        phase, 1, DateTimeOffset.UtcNow,
                        phase == SandboxStartupPhase.ImageReady ? activeRegistration.Binding.Image!.Digest : null,
                        phase == SandboxStartupPhase.ImageReady ? activeRegistration.Binding.Image!.CompressedPullBytes : null))
                    .ToImmutableArray();
                return Response(request, new RuntimeHostReadinessReceipt(
                    1, activeRegistration.RuntimeInstanceId, activeRegistration.Revision,
                    activeRegistration.Binding.ExecutionFence, activeRegistration.Binding.Image!, phases, grant));
            }

            var send = (await request.Content!.ReadFromJsonAsync<RuntimeA2ASendRequest>(JsonOptions, token))!;
            if (request.Headers.TryGetValues(RuntimeA2AMetadata.WorkflowGenerationJobHeader, out var jobHeader))
                send = new(send.Message with { Metadata = send.Message.Metadata with
                    { WorkflowGenerationJobId = Guid.ParseExact(Assert.Single(jobHeader), "D") } });
            var requestId = send.Message.MessageId;
            Requests.Add(requestId);
            if (OnSendAsync is not null &&
                await OnSendAsync(send, grant, token).ConfigureAwait(false) is { } customResponse)
            {
                customResponse.RequestMessage ??= request;
                return customResponse;
            }
            if (!_responses.TryGetValue(requestId, out var result))
            {
                Assert.NotNull(Job);
                Assert.Equal(Job.NativeRequestId, requestId);
                NativeTurns++;
                var completion = WorkflowGenerationJobStorePostgresTests.CreateCompletion(
                    Job, registration, grant, Output);
                materials.Results[completion.UserMaterial.EventId] =
                    new(completion.UserMaterial, Encoding.UTF8.GetBytes(Job.Prompt));
                materials.Results[completion.AssistantMaterial.EventId] =
                    new(completion.AssistantMaterial, Encoding.UTF8.GetBytes(Output));
                materials.Results[completion.CacheMaterial.EventId] =
                    new(completion.CacheMaterial, Encoding.UTF8.GetBytes("cache"));
                result = new RuntimeA2AResponse(
                    "message", Guid.NewGuid(), RuntimeContractValidation.NativeSessionId(registration.Binding),
                    "agent", [new("text", Output)]) { RootCompletion = completion };
                _responses.Add(requestId, result);
                if (OnCompletionHandoffAsync is not null)
                    await OnCompletionHandoffAsync(result.RootCompletion!, token);
            }
            if (LoseResponse)
            {
                TurnAdmitted.TrySetResult();
                await ReleaseTurn.Task.WaitAsync(token);
                throw new HttpRequestException("The test Host response was lost.");
            }
            return Response(request, result);
        }
    }
}
