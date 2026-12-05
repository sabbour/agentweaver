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
        string hostBody) : HttpMessageHandler
    {
        public int ActivationCalls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var binding = registration.Binding;
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/internal/runtime/registrations/" + registration.RuntimeInstanceId)
                return Task.FromResult(JsonResponse(request, registration));
            if (path.EndsWith("/runtime-owner-context", StringComparison.Ordinal))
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
                return Task.FromResult(JsonResponse(request, owner));
            }
            if (path == "/runtime/v1/configure/activate")
            {
                ActivationCalls++;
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
                    _ => throw new InvalidOperationException("Unknown Host body fixture.")
                };
                return Task.FromResult(response);
            }
            throw new InvalidOperationException("Unexpected activation request: " + path);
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
