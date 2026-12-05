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

        Assert.Equal(TimeSpan.FromSeconds(20), shared.Timeout);
        Assert.Equal(TimeSpan.FromSeconds(180), firstActivation.Timeout);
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
            name => name == EnvironmentRuntimeBootstrapHttpClients.SharedClientName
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
