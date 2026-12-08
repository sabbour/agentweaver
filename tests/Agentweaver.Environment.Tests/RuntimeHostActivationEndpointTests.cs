using System.Collections.Immutable;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Agentweaver.Abstractions;
using Agentweaver.Identity;
using Agentweaver.Providers.Sandbox.AgentSandbox;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using System.Text.Json.Serialization;

namespace Agentweaver.Environment.Tests;

public sealed partial class RuntimeResumeBootstrapTests
{
    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable, "absent",
        HttpStatusCode.ServiceUnavailable, "runtime_owner_unavailable")]
    [InlineData(HttpStatusCode.ServiceUnavailable, "malformed",
        HttpStatusCode.ServiceUnavailable, "runtime_owner_unavailable")]
    [InlineData(HttpStatusCode.ServiceUnavailable, "unapproved",
        HttpStatusCode.ServiceUnavailable, "runtime_owner_unavailable")]
    [InlineData(HttpStatusCode.Forbidden, "denied",
        HttpStatusCode.Forbidden, "runtime_owner_denied")]
    [InlineData(HttpStatusCode.InternalServerError, "absent",
        HttpStatusCode.Forbidden, "runtime_owner_unavailable")]
    [InlineData(HttpStatusCode.ServiceUnavailable, "network",
        HttpStatusCode.ServiceUnavailable, "runtime_activation_owner_unavailable")]
    public async Task PlainFirstActivationEndpointPreservesOnlyHostServiceUnavailability(
        HttpStatusCode hostStatus,
        string hostBody,
        HttpStatusCode expectedStatus,
        string expectedCode)
    {
        var source = Create();
        var workspace = source.Resume.RestoredWorkspace!;
        var binding = source.Registration.Binding with
        {
            ResumeOperationId = null,
            ResumeAttemptId = null
        };
        var registration = source.Registration with { Binding = binding };
        var activation = new RuntimeHostConfigureRequest(
            1,
            registration,
            source.ConsumeOperationId,
            source.ExchangeOperationId,
            JsonSerializer.SerializeToElement(new { }, JsonOptions));
        var handler = new PlainActivationHandler(registration, workspace, hostStatus, hostBody);
        using var http = new HttpClient(handler);
        var options = new EnvironmentRuntimeBootstrapDeliveryOptions(
            new("https://core.test/"),
            new("https://broker.test/"));
        var fixture = CreatePlainActivationFixture(workspace, registration, http, options);
        var delivery = new EnvironmentRuntimeBootstrapDelivery(
            http, options, fixture.Placements, fixture.Profiles, TimeProvider.System);

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddAuthentication("test")
            .AddScheme<AuthenticationSchemeOptions, ActivationAuthenticationHandler>("test", _ => { });
        builder.Services.AddAuthorization();
        builder.Services.ConfigureHttpJsonOptions(options =>
            options.SerializerOptions.Converters.Add(
                new JsonStringEnumConverter(JsonNamingPolicy.CamelCase)));
        builder.Services.AddSingleton(delivery);
        builder.Services.AddSingleton<TimeProvider>(TimeProvider.System);
        await using var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapEnvironmentRuntimeBootstrap();
        await app.StartAsync();

        using var request = new HttpRequestMessage(HttpMethod.Post, "/internal/runtime/v1/activate")
        {
            Content = JsonContent.Create(activation, options: JsonOptions)
        };
        request.Headers.Authorization = new("Bearer", "actor-token");
        request.Headers.Add("X-Agentweaver-Tenant", binding.TenantId);
        using var response = await app.GetTestClient().SendAsync(request);
        var responseText = await response.Content.ReadAsStringAsync();

        Assert.True(
            response.StatusCode == expectedStatus,
            $"Expected {expectedStatus}, got {response.StatusCode}; calls={handler.ActivationCalls}; body={responseText}");
        Assert.True(response.Headers.CacheControl?.NoStore);
        using var body = JsonDocument.Parse(responseText);
        var property = Assert.Single(body.RootElement.EnumerateObject());
        Assert.Equal("code", property.Name);
        Assert.Equal(expectedCode, property.Value.GetString());
        Assert.Equal(1, handler.ActivationCalls);
    }

    [Fact]
    public void OnlyPlainFirstActivationPreservesHostServiceUnavailability()
    {
        var source = Create();
        var request = new RuntimeHostConfigureRequest(
            1, source.Registration, Guid.NewGuid(), Guid.NewGuid(),
            JsonSerializer.SerializeToElement(new { }, JsonOptions));

        Assert.True(EnvironmentRuntimeBootstrapDelivery.IsPlainFirstActivation(request));
        Assert.False(EnvironmentRuntimeBootstrapDelivery.IsPlainFirstActivation(
            request with { ResumeBootstrap = source }));
        Assert.False(EnvironmentRuntimeBootstrapDelivery.IsPlainFirstActivation(
            request with { CheckpointRecoveryOperationId = Guid.NewGuid() }));
        Assert.False(EnvironmentRuntimeBootstrapDelivery.IsPlainFirstActivation(
            request with
            {
                ReplacementRecovery = new(null!, null!, null!)
            }));
    }

    [Fact]
    public async Task PlainFirstActivationUsesDedicatedClientWhileOtherActivationUsesSharedClient()
    {
        var source = Create();
        var workspace = source.Resume.RestoredWorkspace!;
        var registration = source.Registration with
        {
            Binding = source.Registration.Binding with
            {
                ResumeOperationId = null,
                ResumeAttemptId = null
            }
        };
        var request = new RuntimeHostConfigureRequest(
            1, registration, Guid.NewGuid(), Guid.NewGuid(),
            JsonSerializer.SerializeToElement(new { }, JsonOptions));
        using var sharedHandler = new PlainActivationHandler(
            registration, workspace, HttpStatusCode.OK, "valid",
            TimeSpan.FromMilliseconds(500));
        using var firstActivationHandler = new PlainActivationHandler(
            registration, workspace, HttpStatusCode.OK, "valid",
            TimeSpan.FromMilliseconds(150), allowOwnerRequests: false);
        AssertRegisteredClientTimeouts();
        await using var app = await CreatePlainActivationEndpoint(
            workspace, registration, sharedHandler, firstActivationHandler,
            sharedTimeout: TimeSpan.FromMilliseconds(50));

        using var response = await SendActivationAsync(app, request);
        using var receiptBody = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(
            registration.RuntimeInstanceId.ToString(),
            receiptBody.RootElement.GetProperty("runtimeInstanceId").GetString());
        Assert.Equal(0, sharedHandler.ActivationCalls);
        Assert.Equal(1, firstActivationHandler.ActivationCalls);
        Assert.True(sharedHandler.OwnerCalls > 0);

        var oldBranch = request with { CheckpointRecoveryOperationId = Guid.NewGuid() };
        using var oldBranchResponse = await SendActivationAsync(app, oldBranch);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, oldBranchResponse.StatusCode);
        using var oldBranchBody = JsonDocument.Parse(await oldBranchResponse.Content.ReadAsStringAsync());
        Assert.Equal(
            "runtime_activation_owner_timeout",
            oldBranchBody.RootElement.GetProperty("code").GetString());
        Assert.Equal(1, sharedHandler.ActivationCalls);
        Assert.Equal(1, firstActivationHandler.ActivationCalls);
        Assert.True(sharedHandler.ActivationCancellationObserved);
    }

    [Fact]
    public async Task PlainFirstActivationForwardsCallerCancellationToDedicatedHostTransport()
    {
        var source = Create();
        var workspace = source.Resume.RestoredWorkspace!;
        var registration = source.Registration with
        {
            Binding = source.Registration.Binding with
            {
                ResumeOperationId = null,
                ResumeAttemptId = null
            }
        };
        var request = new RuntimeHostConfigureRequest(
            1, registration, Guid.NewGuid(), Guid.NewGuid(),
            JsonSerializer.SerializeToElement(new { }, JsonOptions));
        using var sharedHandler = new PlainActivationHandler(
            registration, workspace, HttpStatusCode.OK, "valid");
        using var firstActivationHandler = new PlainActivationHandler(
            registration, workspace, HttpStatusCode.OK, "valid",
            TimeSpan.FromSeconds(30), allowOwnerRequests: false);
        await using var app = await CreatePlainActivationEndpoint(
            workspace, registration, sharedHandler, firstActivationHandler);
        using var cancellation = new CancellationTokenSource();
        var activation = SendActivationAsync(app, request, cancellation.Token);

        await firstActivationHandler.ActivationReceived.WaitAsync(TimeSpan.FromSeconds(5));
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => activation);
        await firstActivationHandler.ActivationCancellationReceived.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(0, sharedHandler.ActivationCalls);
        Assert.Equal(1, firstActivationHandler.ActivationCalls);
        Assert.True(firstActivationHandler.ActivationCancellationObserved);
    }

    [Fact]
    public async Task HostReadinessRelayResolvesDirectlyConfiguredProfileExactEndpointAndReleasesOwnerLock()
    {
        var source = Create();
        var workspace = source.Resume.RestoredWorkspace!;
        var binding = source.Registration.Binding with
        {
            ResumeOperationId = null,
            ResumeAttemptId = null
        };
        var registration = source.Registration with { Binding = binding };
        var expectedEndpoint = workspace.Placement.RuntimeEndpoint!;
        var handler = new ReadinessRelayHandler(registration, workspace);
        using var http = new HttpClient(handler);
        var options = new EnvironmentRuntimeBootstrapDeliveryOptions(
            new("https://core.test/"),
            new("https://broker.test/"));
        var (placements, profiles, sandboxes, describeRequests) = CreateReadinessRelayFixture(
            workspace, registration, http, options, _ => expectedEndpoint);
        handler.OnHostReadiness = token =>
            sandboxes.GetCurrentRunBoundPlacementAsync(
                new("actor-token", binding.TenantId),
                binding.ProjectId,
                binding.RunId,
                binding.EnvironmentId,
                token);
        var delivery = new EnvironmentRuntimeBootstrapDelivery(
            http, options, placements, profiles, TimeProvider.System);

        var preRead = await placements.GetReadinessContextWithEndpointAsync(
            new(new SecretCredential("actor-token", registration.ExpiresAt), binding.TenantId),
            binding.ProjectId, binding.RunId, binding.SessionId, binding.EnvironmentId,
            binding.ProfileId, profiles, CancellationToken.None);
        Assert.NotNull(preRead);
        Assert.Equal(expectedEndpoint, preRead!.Observation.RuntimeEndpoint);
        Assert.Single(describeRequests, req => req.RequireRuntimeEndpoint && !req.AllowPodStatusReread);

        await using var app = await CreateReadinessRelayEndpoint(delivery, binding.TenantId);
        using var response = await SendReadinessRelayAsync(
            app, registration.RuntimeInstanceId, registration.Revision,
            expectedEndpoint.PodUid, binding.TenantId);
        var bodyText = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        var receipt = JsonSerializer.Deserialize<RuntimeHostReadinessReceipt>(bodyText, JsonOptions);
        Assert.NotNull(receipt);
        Assert.Equal(registration.RuntimeInstanceId, receipt!.RuntimeInstanceId);
        Assert.Equal(1, handler.HostReadinessCalls);
        Assert.True(handler.HostCallbackCompleted);
        Assert.Equal(3, describeRequests.Count(req => req.RequireRuntimeEndpoint && !req.AllowPodStatusReread));
    }

    [Theory]
    [InlineData("wrong-pod-uid", HttpStatusCode.Forbidden, "runtime_start_readiness_stale")]
    [InlineData("wrong-revision", HttpStatusCode.Forbidden, "runtime_registration_stale")]
    [InlineData("missing-endpoint", HttpStatusCode.Forbidden, "runtime_sandbox_endpoint_invalid")]
    [InlineData("missing-query", HttpStatusCode.BadRequest, "runtime_start_readiness_stale")]
    public async Task HostReadinessRelayRejectsWrongIdentityOrMissingEndpointBeforeHostCall(
        string mode,
        HttpStatusCode expectedStatus,
        string expectedCode)
    {
        var source = Create();
        var workspace = source.Resume.RestoredWorkspace!;
        var binding = source.Registration.Binding with
        {
            ResumeOperationId = null,
            ResumeAttemptId = null
        };
        var registration = source.Registration with { Binding = binding };
        var expectedEndpoint = workspace.Placement.RuntimeEndpoint!;
        var handler = new ReadinessRelayHandler(registration, workspace);
        using var http = new HttpClient(handler);
        var options = new EnvironmentRuntimeBootstrapDeliveryOptions(
            new("https://core.test/"),
            new("https://broker.test/"));
        var (placements, profiles, _, _) = CreateReadinessRelayFixture(
            workspace, registration, http, options,
            _ => mode == "missing-endpoint" ? null : expectedEndpoint);
        var delivery = new EnvironmentRuntimeBootstrapDelivery(
            http, options, placements, profiles, TimeProvider.System);

        await using var app = await CreateReadinessRelayEndpoint(delivery, binding.TenantId);
        var podUid = mode == "wrong-pod-uid" ? "wrong-pod-uid" : expectedEndpoint.PodUid;
        var revision = mode == "wrong-revision" ? registration.Revision + 1 : registration.Revision;
        var path = mode == "missing-query"
            ? $"/internal/runtime/v1/readiness/{registration.RuntimeInstanceId:D}/{revision}"
            : $"/internal/runtime/v1/readiness/{registration.RuntimeInstanceId:D}/{revision}?expectedPodUid={Uri.EscapeDataString(podUid)}";
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Authorization = new("Bearer", "actor-token");
        request.Headers.Add("X-Agentweaver-Tenant", binding.TenantId);
        using var response = await app.GetTestClient().SendAsync(request);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());

        Assert.Equal(expectedStatus, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        Assert.Equal(expectedCode, body.RootElement.GetProperty("code").GetString());
        Assert.Equal(0, handler.HostReadinessCalls);
    }

    [Fact]
    public async Task HostReadinessRelayRejectsEndpointDriftAfterHostCall()
    {
        var source = Create();
        var workspace = source.Resume.RestoredWorkspace!;
        var binding = source.Registration.Binding with
        {
            ResumeOperationId = null,
            ResumeAttemptId = null
        };
        var registration = source.Registration with { Binding = binding };
        var initialEndpoint = workspace.Placement.RuntimeEndpoint!;
        var driftedEndpoint = initialEndpoint with { PodAddress = "10.0.0.99" };
        var handler = new ReadinessRelayHandler(registration, workspace);
        using var http = new HttpClient(handler);
        var options = new EnvironmentRuntimeBootstrapDeliveryOptions(
            new("https://core.test/"),
            new("https://broker.test/"));
        var (placements, profiles, _, _) = CreateReadinessRelayFixture(
            workspace, registration, http, options,
            call => call == 1 ? initialEndpoint : driftedEndpoint);
        var delivery = new EnvironmentRuntimeBootstrapDelivery(
            http, options, placements, profiles, TimeProvider.System);

        await using var app = await CreateReadinessRelayEndpoint(delivery, binding.TenantId);
        using var response = await SendReadinessRelayAsync(
            app, registration.RuntimeInstanceId, registration.Revision,
            initialEndpoint.PodUid, binding.TenantId);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        Assert.Equal("runtime_placement_stale", body.RootElement.GetProperty("code").GetString());
        Assert.Equal(1, handler.HostReadinessCalls);
    }

    [Theory]
    [InlineData("host-not-ready", HttpStatusCode.Forbidden, "runtime_host_not_ready")]
    [InlineData("placement-not-ready", HttpStatusCode.Forbidden, "runtime_placement_not_ready")]
    [InlineData("forbidden-other", HttpStatusCode.Forbidden, "runtime_owner_denied")]
    [InlineData("forbidden-laundered-unavailable", HttpStatusCode.Forbidden, "runtime_owner_denied")]
    [InlineData("bad-request-authority", HttpStatusCode.Forbidden, "runtime_owner_denied")]
    [InlineData("created-with-receipt", HttpStatusCode.Forbidden, "runtime_owner_contract_invalid")]
    [InlineData("service-unavailable", HttpStatusCode.ServiceUnavailable, "runtime_owner_unavailable")]
    [InlineData("unavailable-with-not-ready-code", HttpStatusCode.ServiceUnavailable, "runtime_owner_unavailable")]
    [InlineData("redirect", HttpStatusCode.Forbidden, "runtime_owner_redirect_rejected")]
    [InlineData("missing-no-store", HttpStatusCode.Forbidden, "runtime_owner_cache_contract_invalid")]
    public async Task HostReadinessRelayPreservesOnlyNotReadyCodesAndMapsDenialsAndFailures(
        string hostMode,
        HttpStatusCode expectedStatus,
        string expectedCode)
    {
        var source = Create();
        var workspace = source.Resume.RestoredWorkspace!;
        var binding = source.Registration.Binding with
        {
            ResumeOperationId = null,
            ResumeAttemptId = null
        };
        var registration = source.Registration with { Binding = binding };
        var expectedEndpoint = workspace.Placement.RuntimeEndpoint!;
        var handler = new ReadinessRelayHandler(registration, workspace, hostMode);
        using var http = new HttpClient(handler);
        var options = new EnvironmentRuntimeBootstrapDeliveryOptions(
            new("https://core.test/"),
            new("https://broker.test/"));
        var (placements, profiles, _, _) = CreateReadinessRelayFixture(
            workspace, registration, http, options, _ => expectedEndpoint);
        var delivery = new EnvironmentRuntimeBootstrapDelivery(
            http, options, placements, profiles, TimeProvider.System);

        await using var app = await CreateReadinessRelayEndpoint(delivery, binding.TenantId);
        using var response = await SendReadinessRelayAsync(
            app, registration.RuntimeInstanceId, registration.Revision,
            expectedEndpoint.PodUid, binding.TenantId);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());

        Assert.Equal(expectedStatus, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        Assert.Equal(expectedCode, body.RootElement.GetProperty("code").GetString());
        Assert.Equal(1, handler.HostReadinessCalls);
    }

    [Fact]
    public async Task HostReadinessRelayEnforcesThirtySecondBudgetAndCallerCancellation()
    {
        var source = Create();
        var workspace = source.Resume.RestoredWorkspace!;
        var now = DateTimeOffset.UtcNow;
        var binding = source.Registration.Binding with
        {
            ResumeOperationId = null,
            ResumeAttemptId = null
        };
        var registration = source.Registration with
        {
            Binding = binding,
            ExpiresAt = now.AddMinutes(5)
        };
        var expectedEndpoint = workspace.Placement.RuntimeEndpoint!;
        var timeProvider = new ManualRelayTimeProvider(now);
        var hostEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new ReadinessRelayHandler(registration, workspace, "hang")
        {
            OnHostReadiness = _ =>
            {
                hostEntered.TrySetResult();
                return Task.CompletedTask;
            }
        };
        using var http = new HttpClient(handler);
        var options = new EnvironmentRuntimeBootstrapDeliveryOptions(
            new("https://core.test/"),
            new("https://broker.test/"));
        var (placements, profiles, _, _) = CreateReadinessRelayFixture(
            workspace, registration, http, options, _ => expectedEndpoint, timeProvider);
        AssertRegisteredClientTimeouts();
        var services = new ServiceCollection();
        services.AddLogging();
        EnvironmentRuntimeBootstrapHttpClients.Add(services, null, _ => handler);
        using var provider = services.BuildServiceProvider();
        var factory = provider.GetRequiredService<IHttpClientFactory>();
        var delivery = new EnvironmentRuntimeBootstrapDelivery(
            http, options, placements, profiles, timeProvider, httpClientFactory: factory);

        await using var app = await CreateReadinessRelayEndpoint(delivery, binding.TenantId, timeProvider);
        var timeoutTask = SendReadinessRelayAsync(
            app, registration.RuntimeInstanceId, registration.Revision,
            expectedEndpoint.PodUid, binding.TenantId);
        await hostEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        timeProvider.Advance(TimeSpan.FromSeconds(21));
        await Task.Delay(50);
        Assert.False(timeoutTask.IsCompleted);
        timeProvider.Advance(TimeSpan.FromSeconds(9));
        using var timeoutResponse = await timeoutTask;
        using var timeoutBody = JsonDocument.Parse(await timeoutResponse.Content.ReadAsStringAsync());

        Assert.Equal(HttpStatusCode.ServiceUnavailable, timeoutResponse.StatusCode);
        Assert.Equal("runtime_owner_timeout", timeoutBody.RootElement.GetProperty("code").GetString());

        using var callerCts = new CancellationTokenSource();
        var cancelHandler = new ReadinessRelayHandler(registration, workspace, "caller-cancel")
        {
            OnHostReadiness = _ =>
            {
                callerCts.Cancel();
                return Task.CompletedTask;
            }
        };
        using var cancelHttp = new HttpClient(cancelHandler);
        var cancelDelivery = new EnvironmentRuntimeBootstrapDelivery(
            cancelHttp, options, placements, profiles, timeProvider);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            cancelDelivery.ReadHostReadinessAsync(
                registration.RuntimeInstanceId,
                registration.Revision,
                expectedEndpoint.PodUid,
                new RuntimeActorAuthorization(
                    new SecretCredential("actor-token", now.AddMinutes(5), timeProvider),
                    binding.TenantId),
                callerCts.Token));
    }

    private static async Task<WebApplication> CreateReadinessRelayEndpoint(
        EnvironmentRuntimeBootstrapDelivery delivery,
        string tenantId,
        TimeProvider? timeProvider = null)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddAuthentication("test")
            .AddScheme<AuthenticationSchemeOptions, ActivationAuthenticationHandler>("test", _ => { });
        builder.Services.AddAuthorization();
        builder.Services.ConfigureHttpJsonOptions(options =>
            options.SerializerOptions.Converters.Add(
                new JsonStringEnumConverter(JsonNamingPolicy.CamelCase)));
        builder.Services.AddSingleton(delivery);
        builder.Services.AddSingleton(timeProvider ?? TimeProvider.System);
        var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapEnvironmentRuntimeBootstrap();
        await app.StartAsync();
        return app;
    }

    private static Task<HttpResponseMessage> SendReadinessRelayAsync(
        WebApplication app,
        Guid runtimeInstanceId,
        long revision,
        string expectedPodUid,
        string tenantId)
    {
        var request = new HttpRequestMessage(
            HttpMethod.Get,
            $"/internal/runtime/v1/readiness/{runtimeInstanceId:D}/{revision}" +
            $"?expectedPodUid={Uri.EscapeDataString(expectedPodUid)}");
        request.Headers.Authorization = new("Bearer", "actor-token");
        request.Headers.Add("X-Agentweaver-Tenant", tenantId);
        return app.GetTestClient().SendAsync(request);
    }

    private static (
        EnvironmentRuntimePlacementReader Placements,
        EnvironmentRuntimeBootstrapProfileRegistry Profiles,
        EnvironmentSandboxManager Sandboxes,
        List<SandboxDescribeRequest> DescribeRequests)
        CreateReadinessRelayFixture(
            EnvironmentRuntimeWorkspaceContext workspace,
            RuntimeRegistration registration,
            HttpClient http,
            EnvironmentRuntimeBootstrapDeliveryOptions deliveryOptions,
            Func<int, SandboxRuntimeHttpsEndpoint?> endpointForDescribeCall,
            TimeProvider? timeProvider = null,
            AgentSandboxOptions? optionsOverride = null)
    {
        var placement = workspace.Placement;
        var fence = workspace.Workspace.EnvironmentFence;
        var binding = registration.Binding;
        var selection = EnvironmentEgressManagerTests.Selection() with
        {
            ProjectId = binding.ProjectId,
            RunId = binding.RunId
        };
        var authorization = new ProjectAuthorizationContextResponse(
            1, binding.ActorIssuer, binding.ActorId, binding.TenantId, 1,
            binding.ProjectId, binding.RunId,
            [new(ProjectAuthorityResourceType.Project, binding.ProjectId,
                [new(ProjectAuthorizationPermission.ReadRunSelection, 1),
                 new(ProjectAuthorizationPermission.WriteProjects, 1)])]);
        var projects = new EnvironmentEgressManagerTests.FakeProjectsConfigClient(authorization, selection);
        var lifecycle = new EnvironmentEgressManagerTests.FakeEnvironmentLifecycleStore(fence);
        var egress = EnvironmentEgressManagerTests.Manager(
            projects,
            new EnvironmentEgressManagerTests.FakeCiliumPolicyResourceStore(),
            lifecycle);
        var caller = new CurrentCallerRequest("actor-token", "tenant");
        egress.ApplyAndVerifyAsync(caller, new(fence, 1, 0, "network-1"), CancellationToken.None)
            .GetAwaiter().GetResult();
        var options = optionsOverride ?? new AgentSandboxOptions(
            AgentSandboxOptions.CurrentOptionsSchemaVersion,
            "sandbox-options",
            "agentweaver",
            "azure-files-csi",
            "ghcr.io/agentweaver/agenthost@" + binding.Image!.Digest,
            binding.Image.Platform,
            binding.Image.CompressedPullBytes,
            "kata-vm",
            "kata-qemu",
            "500m",
            "512Mi",
            1,
            1,
            new(30, 90, 30, 30, 30, 180));
        var fixture = RuntimeSuspendPlacementReleaseTests.Create();
        var provisioned = fixture.Lease.ProvisionedResource! with
        {
            Resource = placement.Resource,
            Endpoint = placement.Endpoint,
            Placement = placement.Placement,
            NegotiatedCapabilities = ImmutableHashSet.Create(
                SandboxCapabilities.VmIsolation,
                SandboxCapabilities.WorkspacePersistentVolumeClaim),
            ProviderBinding = new(
                "agent-sandbox",
                "1.0.0",
                options.OptionsSchemaVersion,
                options.OptionsRevision,
                JsonSerializer.SerializeToElement(options, JsonOptions),
                JsonSerializer.SerializeToElement(new { }))
        };
        var lease = fixture.Lease with
        {
            Fence = fence,
            ResourceGeneration = placement.Resource.Generation,
            ProviderFencingGeneration = binding.EnvironmentProviderFencingGeneration,
            CurrentFencingGeneration = binding.EnvironmentCurrentFencingGeneration,
            OperationId = Guid.NewGuid(),
            State = SandboxLeaseState.Active,
            IsCurrent = true,
            LeaseRevision = binding.EnvironmentLeaseRevision,
            LeaseExpiresAt = registration.ExpiresAt,
            CreatedAt = (timeProvider ?? TimeProvider.System).GetUtcNow().AddSeconds(-1),
            RetirementReason = null,
            ProvisionedResource = provisioned,
            ProvisionIntent = fixture.Lease.ProvisionIntent with
            {
                OptionsSchemaVersion = options.OptionsSchemaVersion,
                OptionsSnapshot = JsonSerializer.SerializeToElement(options, JsonOptions),
                SelectionSnapshot = JsonSerializer.SerializeToElement(selection, JsonOptions)
            }
        };
        var describeRequests = new List<SandboxDescribeRequest>();
        var sandboxes = new EnvironmentSandboxManager(
            projects,
            lifecycle,
            new SourceLeases(lease),
            new RecordingRelaySandboxProvider(describeRequests, endpointForDescribeCall, binding.Image!),
            options,
            null!,
            EnvironmentEgressManagerTests.Options(),
            egress,
            timeProvider: timeProvider);
        var profiles = new EnvironmentRuntimeBootstrapProfileRegistry(
        [
            new(
                fence.Owner,
                new(binding.ProfileId, binding.ConfigureEndpoint, binding.ObservationEndpoint),
                lease.ProvisionedResource.Resource)
        ]);
        return (
            new EnvironmentRuntimePlacementReader(
                sandboxes,
                new EnvironmentRuntimeOwnerContextClient(http, deliveryOptions),
                timeProvider ?? TimeProvider.System),
            profiles,
            sandboxes,
            describeRequests);
    }

    private sealed class RecordingRelaySandboxProvider(
        List<SandboxDescribeRequest> describeRequests,
        Func<int, SandboxRuntimeHttpsEndpoint?> endpointForDescribeCall,
        SandboxImageIdentity image) : ISandboxProvider
    {
        private int _calls;

        public Task<SandboxProvisionedResource> ProvisionAsync(
            SandboxProvisionRequest request,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<SandboxObservation> DescribeAsync(
            SandboxDescribeRequest request,
            CancellationToken cancellationToken = default)
        {
            describeRequests.Add(request);
            var call = Interlocked.Increment(ref _calls);
            var endpoint = endpointForDescribeCall(call);
            var phases = ImmutableArray.Create(
                new SandboxStartupPhaseObservation(SandboxStartupPhase.Scheduled, 1, request.LeaseCreatedAt),
                new SandboxStartupPhaseObservation(
                    SandboxStartupPhase.ImageReady, 1, request.LeaseCreatedAt,
                    image.Digest, image.CompressedPullBytes),
                new SandboxStartupPhaseObservation(SandboxStartupPhase.Started, 1, request.LeaseCreatedAt));
            return Task.FromResult(new SandboxObservation(
                request.Resource,
                SandboxObservedState.Pending,
                request.FencingGeneration,
                true,
                true,
                null,
                phases)
            {
                RuntimeEndpoint = endpoint
            });
        }

        public Task<IReadOnlyList<SandboxObservation>> ListOwnedAsync(
            SandboxListOwnedRequest request,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<SandboxReleaseReceipt> ReleaseAsync(
            SandboxReleaseRequest request,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<SandboxPartialReleaseReceipt> ReleasePartialAsync(
            SandboxPartialReleaseRequest request,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    private sealed class ReadinessRelayHandler(
        RuntimeRegistration registration,
        EnvironmentRuntimeWorkspaceContext workspace,
        string hostMode = "valid") : HttpMessageHandler
    {
        public int HostReadinessCalls { get; private set; }
        public bool HostCallbackCompleted { get; private set; }
        public Func<CancellationToken, Task>? OnHostReadiness { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var binding = registration.Binding;
            var path = request.RequestUri!.AbsolutePath;
            if (path == $"/internal/runtime/registrations/{registration.RuntimeInstanceId:D}")
                return JsonResponse(request, registration);
            if (path.Contains("/runtime-owner-context", StringComparison.Ordinal))
            {
                var owner = new RuntimeOwnerContext(
                    1,
                    binding.ActorIssuer,
                    binding.ActorId,
                    binding.TenantId,
                    binding.ProjectId,
                    binding.RunId,
                    binding.SessionId,
                    binding.AgentId,
                    binding.ModelSelectionReference!,
                    binding.TurnId,
                    binding.ProjectRevision,
                    binding.ProjectConfigurationRevision,
                    binding.PlatformRuntimeRevision,
                    binding.ContextRevision,
                    binding.AcceptedSelectionHash,
                    binding.ExecutionFence,
                    1,
                    1,
                    1);
                return JsonResponse(request, owner);
            }
            if (path == "/runtime/v1/readiness")
            {
                HostReadinessCalls++;
                Assert.Equal(HttpMethod.Get, request.Method);
                Assert.Equal(
                    workspace.Placement.RuntimeEndpoint!.ReceiverConfigureEndpoint!.GetLeftPart(UriPartial.Authority),
                    request.RequestUri.GetLeftPart(UriPartial.Authority));
                if (OnHostReadiness is not null)
                {
                    await OnHostReadiness(cancellationToken).ConfigureAwait(false);
                    HostCallbackCompleted = true;
                }
                if (hostMode == "hang")
                    await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                if (hostMode == "caller-cancel")
                    await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                if (hostMode == "redirect")
                {
                    var redirect = new HttpResponseMessage(HttpStatusCode.Found) { RequestMessage = request };
                    redirect.Headers.Location = new Uri("https://other.test/readiness");
                    redirect.Headers.CacheControl = new CacheControlHeaderValue { NoStore = true };
                    return redirect;
                }
                if (hostMode == "missing-no-store")
                {
                    var uncached = JsonResponse(request, Readiness(registration));
                    uncached.Headers.CacheControl = null;
                    return uncached;
                }
                if (hostMode == "host-not-ready")
                    return JsonResponse(request, new { code = "runtime_host_not_ready" }, HttpStatusCode.Forbidden);
                if (hostMode == "placement-not-ready")
                    return JsonResponse(request, new { code = "runtime_placement_not_ready" }, HttpStatusCode.Forbidden);
                if (hostMode == "forbidden-other")
                    return JsonResponse(request, new { code = "runtime_actor_expired" }, HttpStatusCode.Forbidden);
                if (hostMode == "forbidden-laundered-unavailable")
                    return JsonResponse(request, new { code = "runtime_owner_unavailable" }, HttpStatusCode.Forbidden);
                if (hostMode == "bad-request-authority")
                    return JsonResponse(request, new { code = "runtime_configuration_audience_invalid" }, HttpStatusCode.BadRequest);
                if (hostMode == "created-with-receipt")
                    return JsonResponse(request, Readiness(registration), HttpStatusCode.Created);
                if (hostMode == "service-unavailable")
                    return JsonResponse(request, new { code = "runtime_owner_unavailable" }, HttpStatusCode.ServiceUnavailable);
                if (hostMode == "unavailable-with-not-ready-code")
                    return JsonResponse(request, new { code = "runtime_host_not_ready" }, HttpStatusCode.ServiceUnavailable);
                return JsonResponse(request, Readiness(registration));
            }
            throw new InvalidOperationException("Unexpected readiness relay request: " + path);
        }

        private static RuntimeHostReadinessReceipt Readiness(RuntimeRegistration registration)
        {
            var binding = registration.Binding;
            var now = DateTimeOffset.UtcNow;
            var grant = new RuntimeGrantReceipt(
                Guid.NewGuid(), registration.RuntimeInstanceId, registration.Revision, 1,
                "issuer", RuntimeCredentialPurpose.Observe, binding.ObservationEndpoint,
                RuntimeCredentialState.Active, "sha256:" + new string('a', 64),
                registration.ExpiresAt, now);
            return new RuntimeHostReadinessReceipt(
                1, registration.RuntimeInstanceId, registration.Revision, binding.ExecutionFence,
                binding.Image!,
                [.. Enum.GetValues<SandboxStartupPhase>().Select(phase =>
                    new SandboxStartupPhaseObservation(
                        phase, 1, now,
                        phase == SandboxStartupPhase.ImageReady ? binding.Image!.Digest : null,
                        phase == SandboxStartupPhase.ImageReady ? binding.Image!.CompressedPullBytes : null))],
                grant);
        }

        private static HttpResponseMessage JsonResponse<T>(
            HttpRequestMessage request,
            T body,
            HttpStatusCode status = HttpStatusCode.OK)
        {
            var response = new HttpResponseMessage(status)
            {
                RequestMessage = request,
                Content = JsonContent.Create(body, options: JsonOptions)
            };
            response.Headers.CacheControl = new() { NoStore = true };
            return response;
        }
    }

    private sealed class ManualRelayTimeProvider(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset _now = now;
        private readonly List<ManualTimer> _timers = [];

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan duration)
        {
            _now += duration;
            foreach (var timer in _timers.ToArray())
                timer.Check(_now);
        }

        public override ITimer CreateTimer(
            TimerCallback callback,
            object? state,
            TimeSpan dueTime,
            TimeSpan period)
        {
            var timer = new ManualTimer(callback, state, _now + dueTime);
            _timers.Add(timer);
            return timer;
        }

        private sealed class ManualTimer(TimerCallback callback, object? state, DateTimeOffset fireAt) : ITimer
        {
            private bool _disposed;
            private bool _fired;

            public void Check(DateTimeOffset now)
            {
                if (_disposed || _fired || now < fireAt)
                    return;
                _fired = true;
                callback(state);
            }

            public bool Change(TimeSpan dueTime, TimeSpan period) => true;
            public void Dispose() => _disposed = true;
            public ValueTask DisposeAsync()
            {
                _disposed = true;
                return ValueTask.CompletedTask;
            }
        }
    }

    [Fact]
    public async Task GetReadinessContextWithHostRoute_RequiresPinnedPodOrAffirmsDirectFromLeaseOptions()
    {
        var source = Create();
        var workspace = source.Resume.RestoredWorkspace!;
        var binding = source.Registration.Binding with
        {
            ResumeOperationId = null,
            ResumeAttemptId = null
        };
        var registration = source.Registration with { Binding = binding };
        var pinnedEndpoint = workspace.Placement.RuntimeEndpoint!;
        using var http = new HttpClient(new ReadinessRelayHandler(registration, workspace));
        var deliveryOptions = new EnvironmentRuntimeBootstrapDeliveryOptions(
            new("https://core.test/"), new("https://broker.test/"));
        var actor = new RuntimeActorAuthorization(
            new SecretCredential("actor-token", DateTimeOffset.UtcNow.AddMinutes(5)),
            binding.TenantId);

        var (placementsDirect, profilesDirect, _, describeRequestsDirect) = CreateReadinessRelayFixture(
            workspace, registration, http, deliveryOptions, _ => null);
        var agentHostOptions = new AgentSandboxOptions(
            AgentSandboxOptions.CurrentOptionsSchemaVersion, "sandbox-options", "agentweaver",
            "azure-files-csi", "ghcr.io/agentweaver/agenthost@" + binding.Image!.Digest,
            binding.Image.Platform, binding.Image.CompressedPullBytes,
            "kata-vm", "kata-qemu", "500m", "512Mi", 1, 1, new(30, 90, 30, 30, 30, 180))
        {
            AgentHost = new("agenthost-config", "agenthost-tls")
        };
        var (placementsWithAgentHost, profilesWithAgentHost, _, describeWithAgentHost) = CreateReadinessRelayFixture(
            workspace, registration, http, deliveryOptions, _ => pinnedEndpoint, optionsOverride: agentHostOptions);
        var pinnedLeaseResult = await placementsWithAgentHost.GetReadinessContextWithHostRouteAsync(
            actor, binding.ProjectId, binding.RunId, binding.SessionId, binding.EnvironmentId,
            binding.ProfileId, profilesWithAgentHost, CancellationToken.None);
        Assert.NotNull(pinnedLeaseResult?.HostRoute);
        Assert.Equal(RuntimeHostRouteMode.PinnedPod, pinnedLeaseResult!.HostRoute!.Mode);
        Assert.Equal(pinnedEndpoint, pinnedLeaseResult.HostRoute.Endpoint);
        Assert.All(describeWithAgentHost, req => Assert.True(req.RequireRuntimeEndpoint));

        // 2. Pinned AgentHost lease options + missing RuntimeEndpoint => fails closed, never Direct.
        var (placementsMissing, profilesMissing, _, _) = CreateReadinessRelayFixture(
            workspace, registration, http, deliveryOptions, _ => null, optionsOverride: agentHostOptions);
        var missingEndpointFailure = await Assert.ThrowsAsync<RuntimeAuthorizationException>(() =>
            placementsMissing.GetReadinessContextWithHostRouteAsync(
                actor, binding.ProjectId, binding.RunId, binding.SessionId, binding.EnvironmentId,
                binding.ProfileId, profilesMissing, CancellationToken.None));
        Assert.Equal("runtime_host_route_unavailable", missingEndpointFailure.Code);

        // 3. Direct lease options (AgentHost == null) + null RuntimeEndpoint => Direct.
        var directResult = await placementsDirect.GetReadinessContextWithHostRouteAsync(
            actor, binding.ProjectId, binding.RunId, binding.SessionId, binding.EnvironmentId,
            binding.ProfileId, profilesDirect, CancellationToken.None);
        Assert.NotNull(directResult?.HostRoute);
        Assert.Equal(RuntimeHostRouteMode.Direct, directResult!.HostRoute!.Mode);
        Assert.Null(directResult.HostRoute.Endpoint);
        Assert.All(describeRequestsDirect, req => Assert.False(req.RequireRuntimeEndpoint));

        // 4. Direct lease options (AgentHost == null) + unexpected RuntimeEndpoint => fails closed, never Direct.
        var directOptions = agentHostOptions with { AgentHost = null };
        var (placementsInconsistent, profilesInconsistent, _, _) = CreateReadinessRelayFixture(
            workspace, registration, http, deliveryOptions, _ => pinnedEndpoint,
            optionsOverride: directOptions);
        var inconsistentFailure = await Assert.ThrowsAsync<RuntimeAuthorizationException>(() =>
            placementsInconsistent.GetReadinessContextWithHostRouteAsync(
                actor, binding.ProjectId, binding.RunId, binding.SessionId, binding.EnvironmentId,
                binding.ProfileId, profilesInconsistent, CancellationToken.None));
        Assert.Equal("runtime_host_route_invalid", inconsistentFailure.Code);
    }

    private static void AssertRegisteredClientTimeouts()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        EnvironmentRuntimeBootstrapHttpClients.Add(services, null, _ => new UnreachableHandler());
        using var provider = services.BuildServiceProvider();
        var factory = provider.GetRequiredService<IHttpClientFactory>();
        using var shared = factory.CreateClient(EnvironmentRuntimeBootstrapHttpClients.SharedClientName);
        using var firstActivation = factory.CreateClient(
            EnvironmentRuntimeBootstrapDelivery.FirstActivationHttpClientName);
        using var hostReadiness = factory.CreateClient(
            EnvironmentRuntimeBootstrapDelivery.HostReadinessHttpClientName);

        Assert.Equal(TimeSpan.FromSeconds(20), shared.Timeout);
        Assert.Equal(TimeSpan.FromSeconds(180), firstActivation.Timeout);
        Assert.Equal(Timeout.InfiniteTimeSpan, hostReadiness.Timeout);
    }

    private static async Task<WebApplication> CreatePlainActivationEndpoint(
        EnvironmentRuntimeWorkspaceContext workspace,
        RuntimeRegistration registration,
        PlainActivationHandler sharedHandler,
        PlainActivationHandler firstActivationHandler,
        TimeSpan? sharedTimeout = null)
    {
        var options = new EnvironmentRuntimeBootstrapDeliveryOptions(
            new("https://core.test/"),
            new("https://broker.test/"));
        var ownerClient = new HttpClient(sharedHandler, disposeHandler: false);
        var fixture = CreatePlainActivationFixture(workspace, registration, ownerClient, options);
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddAuthentication("test")
            .AddScheme<AuthenticationSchemeOptions, ActivationAuthenticationHandler>("test", _ => { });
        builder.Services.AddAuthorization();
        builder.Services.ConfigureHttpJsonOptions(options =>
            options.SerializerOptions.Converters.Add(
                new JsonStringEnumConverter(JsonNamingPolicy.CamelCase)));
        builder.Services.AddSingleton(options);
        builder.Services.AddSingleton(fixture.Placements);
        builder.Services.AddSingleton(fixture.Profiles);
        builder.Services.AddSingleton(TimeProvider.System);
        EnvironmentRuntimeBootstrapHttpClients.Add(
            builder.Services,
            null,
            name => name == EnvironmentRuntimeBootstrapHttpClients.SharedClientName ||
                    name == EnvironmentRuntimeBootstrapDelivery.HostReadinessHttpClientName
                ? sharedHandler
                : name == EnvironmentRuntimeBootstrapDelivery.FirstActivationHttpClientName
                    ? firstActivationHandler
                    : throw new InvalidOperationException("Unexpected client name: " + name));
        if (sharedTimeout is { } timeout)
            builder.Services.AddHttpClient<EnvironmentRuntimeBootstrapDelivery>(
                client => client.Timeout = timeout);
        var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapEnvironmentRuntimeBootstrap();
        await app.StartAsync();
        return app;
    }

    private static Task<HttpResponseMessage> SendActivationAsync(
        WebApplication app,
        RuntimeHostConfigureRequest request,
        CancellationToken cancellationToken = default)
    {
        var message = new HttpRequestMessage(HttpMethod.Post, "/internal/runtime/v1/activate")
        {
            Content = JsonContent.Create(request, options: JsonOptions)
        };
        message.Headers.Authorization = new("Bearer", "actor-token");
        message.Headers.Add("X-Agentweaver-Tenant", request.Registration.Binding.TenantId);
        return app.GetTestClient().SendAsync(message, cancellationToken);
    }

    private static (
        EnvironmentRuntimePlacementReader Placements,
        EnvironmentRuntimeBootstrapProfileRegistry Profiles)
        CreatePlainActivationFixture(
            EnvironmentRuntimeWorkspaceContext workspace,
            RuntimeRegistration registration,
            HttpClient http,
            EnvironmentRuntimeBootstrapDeliveryOptions deliveryOptions)
    {
        var placement = workspace.Placement;
        var fence = workspace.Workspace.EnvironmentFence;
        var binding = registration.Binding;
        var selection = EnvironmentEgressManagerTests.Selection() with
        {
            ProjectId = binding.ProjectId,
            RunId = binding.RunId
        };
        var authorization = new ProjectAuthorizationContextResponse(
            1, binding.ActorIssuer, binding.ActorId, binding.TenantId, 1,
            binding.ProjectId, binding.RunId,
            [new(ProjectAuthorityResourceType.Project, binding.ProjectId,
                [new(ProjectAuthorizationPermission.ReadRunSelection, 1),
                 new(ProjectAuthorizationPermission.WriteProjects, 1)])]);
        var projects = new EnvironmentEgressManagerTests.FakeProjectsConfigClient(authorization, selection);
        var lifecycle = new EnvironmentEgressManagerTests.FakeEnvironmentLifecycleStore(fence);
        var egress = EnvironmentEgressManagerTests.Manager(
            projects,
            new EnvironmentEgressManagerTests.FakeCiliumPolicyResourceStore(),
            lifecycle);
        var caller = new CurrentCallerRequest("actor-token", "tenant");
        egress.ApplyAndVerifyAsync(caller, new(fence, 1, 0, "network-1"), CancellationToken.None)
            .GetAwaiter().GetResult();
        egress.ApplyAndVerifyAsync(caller, new(fence, 2, 1, "network-2"), CancellationToken.None)
            .GetAwaiter().GetResult();
        var options = new AgentSandboxOptions(
            AgentSandboxOptions.CurrentOptionsSchemaVersion,
            "sandbox-options",
            "agentweaver",
            "azure-files-csi",
            "ghcr.io/agentweaver/agenthost@" + binding.Image!.Digest,
            binding.Image.Platform,
            binding.Image.CompressedPullBytes,
            "kata-vm",
            "kata-qemu",
            "500m",
            "512Mi",
            1,
            1,
            new(30, 90, 30, 30, 30, 180));
        var fixture = RuntimeSuspendPlacementReleaseTests.Create();
        var provisioned = fixture.Lease.ProvisionedResource! with
        {
            Resource = placement.Resource,
            Endpoint = placement.Endpoint,
            Placement = placement.Placement,
            NegotiatedCapabilities = ImmutableHashSet.Create(
                SandboxCapabilities.VmIsolation,
                SandboxCapabilities.WorkspacePersistentVolumeClaim),
            ProviderBinding = new(
                "agent-sandbox",
                "1.0.0",
                options.OptionsSchemaVersion,
                options.OptionsRevision,
                JsonSerializer.SerializeToElement(options, JsonOptions),
                JsonSerializer.SerializeToElement(new { }))
        };
        var lease = fixture.Lease with
        {
            Fence = fence,
            ResourceGeneration = placement.Resource.Generation,
            ProviderFencingGeneration = binding.EnvironmentProviderFencingGeneration,
            CurrentFencingGeneration = binding.EnvironmentCurrentFencingGeneration,
            OperationId = Guid.NewGuid(),
            State = SandboxLeaseState.Active,
            IsCurrent = true,
            LeaseRevision = binding.EnvironmentLeaseRevision,
            LeaseExpiresAt = registration.ExpiresAt,
            CreatedAt = DateTimeOffset.UtcNow.AddSeconds(-1),
            RetirementReason = null,
            ProvisionedResource = provisioned,
            ProvisionIntent = fixture.Lease.ProvisionIntent with
            {
                OptionsSchemaVersion = options.OptionsSchemaVersion,
                OptionsSnapshot = JsonSerializer.SerializeToElement(options, JsonOptions),
                SelectionSnapshot = JsonSerializer.SerializeToElement(selection, JsonOptions)
            }
        };
        var sandboxes = new EnvironmentSandboxManager(
            projects,
            lifecycle,
            new SourceLeases(lease),
            new ObservedResumeSandbox(placement.RuntimeEndpoint!, binding.Image),
            options,
            null!,
            EnvironmentEgressManagerTests.Options(),
            egress);
        var profiles = new EnvironmentRuntimeBootstrapProfileRegistry(
        [
            new(
                fence.Owner,
                new(binding.ProfileId, binding.ConfigureEndpoint, binding.ObservationEndpoint),
                lease.ProvisionedResource.Resource)
        ]);
        return (
            new EnvironmentRuntimePlacementReader(
                sandboxes,
                new EnvironmentRuntimeOwnerContextClient(http, deliveryOptions),
                TimeProvider.System),
            profiles);
    }

    private sealed class PlainActivationHandler(
        RuntimeRegistration registration,
        EnvironmentRuntimeWorkspaceContext workspace,
        HttpStatusCode hostStatus,
        string hostBody,
        TimeSpan? activationDelay = null,
        bool allowOwnerRequests = true) : HttpMessageHandler
    {
        private readonly TaskCompletionSource _activationReceived =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _activationCancellationReceived =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task ActivationReceived => _activationReceived.Task;
        public Task ActivationCancellationReceived => _activationCancellationReceived.Task;
        public int ActivationCalls { get; private set; }
        public int OwnerCalls { get; private set; }
        public bool ActivationCancellationObserved { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var binding = registration.Binding;
            var path = request.RequestUri!.AbsolutePath;
            if (path.StartsWith(
                    "/internal/runtime/registrations/" + registration.RuntimeInstanceId,
                    StringComparison.Ordinal))
            {
                Assert.True(allowOwnerRequests);
                OwnerCalls++;
                return JsonResponse(request, registration);
            }
            if (path.Contains("/runtime-owner-context", StringComparison.Ordinal))
            {
                Assert.True(allowOwnerRequests);
                OwnerCalls++;
                var owner = new RuntimeOwnerContext(
                    1,
                    binding.ActorIssuer,
                    binding.ActorId,
                    binding.TenantId,
                    binding.ProjectId,
                    binding.RunId,
                    binding.SessionId,
                    binding.AgentId,
                    binding.ModelSelectionReference!,
                    binding.TurnId,
                    binding.ProjectRevision,
                    binding.ProjectConfigurationRevision,
                    binding.PlatformRuntimeRevision,
                    binding.ContextRevision,
                    binding.AcceptedSelectionHash,
                    binding.ExecutionFence,
                    1,
                    1,
                    1);
                return JsonResponse(request, owner);
            }
            if (path == "/runtime/v1/configure/activate")
            {
                ActivationCalls++;
                _activationReceived.TrySetResult();
                if (activationDelay is { } delay)
                {
                    try
                    {
                        await Task.Delay(delay, cancellationToken);
                    }
                    catch (OperationCanceledException)
                    {
                        ActivationCancellationObserved = true;
                        _activationCancellationReceived.TrySetResult();
                        throw;
                    }
                }
                if (hostBody == "network")
                    throw new HttpRequestException(
                        "Network failure.",
                        null,
                        HttpStatusCode.ServiceUnavailable);
                Assert.Equal(
                    workspace.Placement.RuntimeEndpoint!.ReceiverConfigureEndpoint!.GetLeftPart(UriPartial.Authority),
                    request.RequestUri.GetLeftPart(UriPartial.Authority));
                var response = new HttpResponseMessage(hostStatus) { RequestMessage = request };
                response.Headers.CacheControl = new CacheControlHeaderValue { NoStore = true };
                response.Content = hostBody switch
                {
                    "absent" => new ByteArrayContent([]),
                    "malformed" => new StringContent("{", Encoding.UTF8, "application/json"),
                    "unapproved" => JsonContent.Create(
                        new { code = "arbitrary_host_detail", detail = "secret" },
                        options: JsonOptions),
                    "denied" => JsonContent.Create(
                        new { code = "runtime_owner_denied" },
                        options: JsonOptions),
                    "valid" => JsonContent.Create(Readiness(registration), options: JsonOptions),
                    _ => throw new InvalidOperationException("Unknown Host body fixture.")
                };
                return response;
            }
            throw new InvalidOperationException("Unexpected activation request: " + path);
        }

        private static RuntimeHostReadinessReceipt Readiness(RuntimeRegistration registration)
        {
            var binding = registration.Binding;
            var now = DateTimeOffset.UtcNow;
            var grant = new RuntimeGrantReceipt(
                Guid.NewGuid(), registration.RuntimeInstanceId, registration.Revision, 1,
                "issuer", RuntimeCredentialPurpose.Observe, binding.ObservationEndpoint,
                RuntimeCredentialState.Active, "sha256:" + new string('a', 64),
                registration.ExpiresAt, now);
            return new RuntimeHostReadinessReceipt(
                1, registration.RuntimeInstanceId, registration.Revision, binding.ExecutionFence,
                binding.Image!,
                [.. Enum.GetValues<SandboxStartupPhase>().Select(phase =>
                    new SandboxStartupPhaseObservation(
                        phase, 1, now,
                        phase == SandboxStartupPhase.ImageReady ? binding.Image!.Digest : null,
                        phase == SandboxStartupPhase.ImageReady ? binding.Image!.CompressedPullBytes : null))],
                grant);
        }

        private static HttpResponseMessage JsonResponse<T>(HttpRequestMessage request, T body)
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                RequestMessage = request,
                Content = JsonContent.Create(body, options: JsonOptions)
            };
            response.Headers.CacheControl = new() { NoStore = true };
            return response;
        }
    }

    private sealed class UnreachableHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("The registration probe must not send requests.");
    }

    private sealed class ActivationAuthenticationHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var principal = new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim(ClaimTypes.NameIdentifier, "runtime-actor")],
                Scheme.Name));
            var ticket = new AuthenticationTicket(principal, new AuthenticationProperties
            {
                ExpiresUtc = DateTimeOffset.UtcNow.AddMinutes(5)
            }, Scheme.Name);
            return Task.FromResult(AuthenticateResult.Success(ticket));
        }
    }
}
