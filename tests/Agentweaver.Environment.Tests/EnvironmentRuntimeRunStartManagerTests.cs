using System.Collections.Immutable;
using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Serialization;
using Agentweaver.Abstractions;
using Agentweaver.Environment;
using Agentweaver.Identity;
using Agentweaver.Providers;
using Agentweaver.Providers.Sandbox.AgentSandbox;
using Agentweaver.Providers.Storage.AzureFiles;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using System.Text.Encodings.Web;

namespace Agentweaver.Environment.Tests;

public sealed class EnvironmentRuntimeRunStartManagerTests(EnvironmentPostgresFixture database)
    : IClassFixture<EnvironmentPostgresFixture>
{
    [Fact]
    public async Task FirstStartWaitsForOnePlacementThroughAddressStartAndWarmRefusal()
    {
        using var fixture = CreateFixture(database, 8);
        fixture.Sandbox.PendingDescribeCount = 3;
        fixture.Health.FailConnectionRefusedOnce = true;
        var credential = new SecretCredential(
            "first-start-token", DateTimeOffset.UtcNow.AddMinutes(2), TimeProvider.System);
        try
        {
            var receipt = await fixture.Manager.ProvisionAsync(
                new(1, fixture.Owner, null, Guid.NewGuid()),
                new(credential, fixture.Owner.TenantId),
                CancellationToken.None);

            Assert.Equal("pod-uid", receipt.PodUid);
            Assert.Equal(1, fixture.Sandbox.ProvisionCalls);
            Assert.Equal(1, fixture.Storage.ProvisionCalls);
            Assert.Equal(6, fixture.Sandbox.DescribeCalls);
            Assert.Equal(2, fixture.Health.Calls);
        }
        finally
        {
            credential.Invalidate();
        }
    }

    [Fact]
    public async Task FirstStartReturnsReceiptAfterLateWorkspaceAndExactScheduledBudget()
    {
        using var fixture = CreateFixture(
            database,
            8,
            startupBudgets: new(300, 90, 30, 30, 180, 600),
            storageProvisioningTimeoutSeconds: 600);
        var placementStartedAt = fixture.TimeProvider.GetUtcNow();
        fixture.Storage.OnAfterProvision = () =>
            fixture.TimeProvider.Advance(TimeSpan.FromSeconds(600));
        DateTimeOffset? leaseCreatedAt = null;
        fixture.Sandbox.CustomFirstStartDescribe = (request, _) =>
        {
            leaseCreatedAt ??= request.LeaseCreatedAt;
            var scheduledAt = leaseCreatedAt.Value.AddSeconds(300);
            var imageReadyAt = leaseCreatedAt.Value.AddSeconds(390);
            var startedAt = leaseCreatedAt.Value.AddSeconds(420);
            fixture.TimeProvider.Advance(startedAt - fixture.TimeProvider.GetUtcNow());
            var phases = ImmutableArray.Create(
                new SandboxStartupPhaseObservation(
                    SandboxStartupPhase.Scheduled, 1, scheduledAt),
                new SandboxStartupPhaseObservation(
                    SandboxStartupPhase.ImageReady, 1, imageReadyAt,
                    "sha256:" + new string('a', 64), 1),
                new SandboxStartupPhaseObservation(
                    SandboxStartupPhase.Started, 1, startedAt));
            var observation = new SandboxObservation(
                request.Resource,
                SandboxObservedState.Pending,
                request.FencingGeneration,
                VmIsolationVerified: true,
                WorkspaceAttachmentVerified: true,
                VerifiedNetworkGeneration: 1,
                phases,
                ProvisionOperationId: fixture.Sandbox.LastRequest!.OperationId,
                ProvisionedResource: fixture.Sandbox.ProvisionedResource)
            {
                RuntimeEndpoint = new(
                    new Uri("https://agenthost.namespace.svc.cluster.local:8443/"),
                    "10.0.0.10",
                    "pod-uid",
                    "service-uid")
                {
                    ReceiverConfigureEndpoint = new Uri(
                        "https://agenthost.namespace.svc.cluster.local:8443/runtime/v1/configure")
                },
                PodObservation = RecordingSandboxProvider.CreatePodObservation(
                    request,
                    fixture.Sandbox.LastRequest.OperationId,
                    "pod-uid",
                    startedAt,
                    phase: "Running")
            };
            return (observation, "sandbox-uid", "pod-uid", false);
        };
        var credential = new SecretCredential(
            "first-start-token", DateTimeOffset.UtcNow.AddMinutes(2), TimeProvider.System);
        try
        {
            var receipt = await fixture.Manager.ProvisionAsync(
                new(1, fixture.Owner, null, Guid.NewGuid()),
                new(credential, fixture.Owner.TenantId),
                CancellationToken.None);

            Assert.Equal("pod-uid", receipt.PodUid);
            Assert.InRange(
                (leaseCreatedAt!.Value - placementStartedAt).TotalSeconds,
                599.999,
                600.001);
            Assert.Null(fixture.Sandbox.Options.StartupBudgets.ToContract().EvaluatePlacement(
                leaseCreatedAt!.Value,
                [
                    new(SandboxStartupPhase.Scheduled, 1, leaseCreatedAt.Value.AddSeconds(300)),
                    new(SandboxStartupPhase.ImageReady, 1, leaseCreatedAt.Value.AddSeconds(390),
                        "sha256:" + new string('a', 64), 1),
                    new(SandboxStartupPhase.Started, 1, leaseCreatedAt.Value.AddSeconds(420))
                ],
                leaseCreatedAt.Value.AddSeconds(420)));
        }
        finally
        {
            credential.Invalidate();
        }
    }

    [Fact]
    public async Task FirstStartPlacementObservesMissingStatusThenSucceedsInSameRequest()
    {
        using var fixture = CreateFixture(database, 8);
        fixture.Sandbox.CustomFirstStartDescribe = (request, poll) =>
        {
            if (poll == 1)
            {
                var pending = new SandboxObservation(
                    request.Resource,
                    SandboxObservedState.Pending,
                    request.FencingGeneration,
                    VmIsolationVerified: false,
                    WorkspaceAttachmentVerified: false,
                    VerifiedNetworkGeneration: null,
                    StartupPhases: [],
                    ProvisionOperationId: fixture.Sandbox.LastRequest!.OperationId,
                    ProvisionedResource: fixture.Sandbox.ProvisionedResource);
                return (pending, "sandbox-uid", null, false);
            }

            var readyAt = DateTimeOffset.UtcNow;
            var ready = new SandboxObservation(
                request.Resource,
                SandboxObservedState.Ready,
                request.FencingGeneration,
                VmIsolationVerified: true,
                WorkspaceAttachmentVerified: true,
                VerifiedNetworkGeneration: 1,
                StartupPhases:
                [
                    new(SandboxStartupPhase.Scheduled, 1, readyAt),
                    new(SandboxStartupPhase.ImageReady, 1, readyAt, "sha256:" + new string('a', 64), 1),
                    new(SandboxStartupPhase.Started, 1, readyAt),
                    new(SandboxStartupPhase.Configured, 1, readyAt),
                    new(SandboxStartupPhase.Ready, 1, readyAt)
                ],
                ProvisionOperationId: fixture.Sandbox.LastRequest!.OperationId,
                ProvisionedResource: fixture.Sandbox.ProvisionedResource)
            {
                RuntimeEndpoint = new(
                    new Uri("https://agenthost.namespace.svc.cluster.local:8443/"),
                    "10.0.0.10",
                    "pod-uid",
                    "service-uid")
                {
                    ReceiverConfigureEndpoint = new Uri(
                        "https://agenthost.namespace.svc.cluster.local:8443/runtime/v1/configure")
                }
            };
            return (ready, "sandbox-uid", "pod-uid", false);
        };
        var credential = new SecretCredential(
            "first-start-token", DateTimeOffset.UtcNow.AddMinutes(2), TimeProvider.System);
        try
        {
            var receipt = await fixture.Manager.ProvisionAsync(
                new(1, fixture.Owner, null, Guid.NewGuid()),
                new(credential, fixture.Owner.TenantId),
                CancellationToken.None);

            Assert.Equal("pod-uid", receipt.PodUid);
            Assert.Equal(1, fixture.Sandbox.ProvisionCalls);
            Assert.Equal(3, fixture.Sandbox.DescribeCalls);
            Assert.Equal(0, fixture.Sandbox.GenericDescribeCalls);
        }
        finally
        {
            credential.Invalidate();
        }
    }

    [Fact]
    public async Task FirstStartCancellationStopsPlacementBeforeReturningAReceipt()
    {
        using var fixture = CreateFixture(database, 8);
        fixture.Sandbox.PendingDescribeCount = int.MaxValue;
        using var cancellation = new CancellationTokenSource();
        fixture.Sandbox.CancelOnDescribe = (_, token) => cancellation.Cancel();
        var credential = new SecretCredential(
            "first-start-token", DateTimeOffset.UtcNow.AddMinutes(2), TimeProvider.System);
        try
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                fixture.Manager.ProvisionAsync(
                    new(1, fixture.Owner, null, Guid.NewGuid()),
                    new(credential, fixture.Owner.TenantId),
                    cancellation.Token));
            Assert.Equal(1, fixture.Sandbox.ProvisionCalls);
            Assert.True(fixture.Sandbox.DescribeCalls >= 1);
            Assert.Equal(0, fixture.Health.Calls);
        }
        finally
        {
            credential.Invalidate();
        }
    }

    [Fact]
    public async Task FirstStartRejectsChangedPodBeforeReturningAReceipt()
    {
        using var fixture = CreateFixture(database, 8);
        fixture.Sandbox.PendingDescribeCount = 4;
        fixture.Sandbox.ChangePodOnDescribe = 4;
        var credential = new SecretCredential(
            "first-start-token", DateTimeOffset.UtcNow.AddMinutes(2), TimeProvider.System);
        try
        {
            var failure = await Assert.ThrowsAsync<RuntimeAuthorizationException>(() =>
                fixture.Manager.ProvisionAsync(
                    new(1, fixture.Owner, null, Guid.NewGuid()),
                    new(credential, fixture.Owner.TenantId),
                    CancellationToken.None));
            Assert.Equal("runtime_start_placement_stale", failure.Code);
            Assert.Equal(1, fixture.Sandbox.ProvisionCalls);
            Assert.Equal(0, fixture.Health.Calls);
        }
        finally
        {
            credential.Invalidate();
        }
    }

    [Fact]
    public async Task FirstStartDoesNotRetryAnInvalidHealthResponse()
    {
        using var fixture = CreateFixture(database, 8);
        fixture.Health.StatusCode = HttpStatusCode.ServiceUnavailable;
        var credential = new SecretCredential(
            "first-start-token", DateTimeOffset.UtcNow.AddMinutes(2), TimeProvider.System);
        try
        {
            var failure = await Assert.ThrowsAsync<RuntimeAuthorizationException>(() =>
                fixture.Manager.ProvisionAsync(
                    new(1, fixture.Owner, null, Guid.NewGuid()),
                    new(credential, fixture.Owner.TenantId),
                    CancellationToken.None));
            Assert.Equal("runtime_sandbox_health_unavailable", failure.Code);
            Assert.Equal(1, fixture.Sandbox.ProvisionCalls);
            Assert.Equal(1, fixture.Health.Calls);
        }
        finally
        {
            credential.Invalidate();
        }
    }

    [Fact]
    public async Task FirstStartRejectsEndpointChangeAfterRefusedLiveness()
    {
        using var fixture = CreateFixture(database, 8);
        fixture.Health.FailConnectionRefusedOnce = true;
        fixture.Health.OnRequest = () =>
        {
            if (fixture.Health.Calls == 1)
                fixture.Sandbox.EndpointIdentityVersion++;
        };
        var credential = new SecretCredential(
            "first-start-token", DateTimeOffset.UtcNow.AddMinutes(2), TimeProvider.System);
        try
        {
            var failure = await Assert.ThrowsAsync<RuntimeAuthorizationException>(() =>
                fixture.Manager.ProvisionAsync(
                    new(1, fixture.Owner, null, Guid.NewGuid()),
                    new(credential, fixture.Owner.TenantId),
                    CancellationToken.None));
            Assert.Equal("runtime_start_placement_stale", failure.Code);
            Assert.Equal(1, fixture.Health.Calls);
        }
        finally
        {
            credential.Invalidate();
        }
    }

    [Fact]
    public async Task FirstStartReobservesStatusChurnAfterRefusedLivenessWithoutUnpinningEndpoint()
    {
        using var fixture = CreateFixture(database, 8);
        fixture.Health.FailConnectionRefusedOnce = true;
        fixture.Sandbox.ReobserveOnDescribe = 2;
        var credential = new SecretCredential(
            "first-start-token", DateTimeOffset.UtcNow.AddMinutes(2), TimeProvider.System);
        try
        {
            var receipt = await fixture.Manager.ProvisionAsync(
                new(1, fixture.Owner, null, Guid.NewGuid()),
                new(credential, fixture.Owner.TenantId),
                CancellationToken.None);
            Assert.NotNull(receipt.PodUid);
            Assert.Equal(2, fixture.Health.Calls);
            Assert.Equal(4, fixture.Sandbox.DescribeCalls);
        }
        finally
        {
            credential.Invalidate();
        }
    }

    [Fact]
    public async Task FirstStartReobservesStatusChurnAfterSuccessfulLivenessBeforeReturning()
    {
        using var fixture = CreateFixture(database, 8);
        fixture.Sandbox.ReobserveOnDescribe = 2;
        var credential = new SecretCredential(
            "first-start-token", DateTimeOffset.UtcNow.AddMinutes(2), TimeProvider.System);
        try
        {
            var receipt = await fixture.Manager.ProvisionAsync(
                new(1, fixture.Owner, null, Guid.NewGuid()),
                new(credential, fixture.Owner.TenantId),
                CancellationToken.None);
            Assert.NotNull(receipt.PodUid);
            Assert.Equal(1, fixture.Health.Calls);
            Assert.Equal(3, fixture.Sandbox.DescribeCalls);
        }
        finally
        {
            credential.Invalidate();
        }
    }

    [Fact]
    public async Task FirstStartRechecksOwnerAfterRefusalBeforeAnotherPollOrProbe()
    {
        using var fixture = CreateFixture(database, 8);
        fixture.Health.FailConnectionRefusedOnce = true;
        fixture.Health.OnRequest = () =>
            fixture.OwnerHandler.ReturnedOwner = fixture.Owner with
            {
                ExecutionFence = fixture.Owner.ExecutionFence + 1
            };
        var credential = new SecretCredential(
            "first-start-token", DateTimeOffset.UtcNow.AddMinutes(2), TimeProvider.System);
        try
        {
            var failure = await Assert.ThrowsAsync<RuntimeAuthorizationException>(() =>
                fixture.Manager.ProvisionAsync(
                    new(1, fixture.Owner, null, Guid.NewGuid()),
                    new(credential, fixture.Owner.TenantId),
                    CancellationToken.None));
            Assert.Equal("runtime_start_owner_context_stale", failure.Code);
            Assert.Equal(1, fixture.Health.Calls);
            Assert.Equal(1, fixture.Sandbox.DescribeCalls);
        }
        finally
        {
            credential.Invalidate();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FirstStartReportsSchedulingBudgetExceededForSameNonterminalPodWithoutReadyEndpoint(bool child)
    {
        using var fixture = CreateFixture(database, 8, child: child);
        var budgets = fixture.Sandbox.Options.StartupBudgets.ToContract();
        var poll = 0;
        fixture.Sandbox.CustomFirstStartDescribe = (request, _) =>
        {
            poll++;
            if (poll == 2)
                fixture.TimeProvider.Advance(TimeSpan.FromSeconds(budgets.ScheduledSeconds + 1));
            var now = fixture.TimeProvider.GetUtcNow();
            var failure = poll == 1 ? null : budgets.Evaluate(request.LeaseCreatedAt, [], now);
            var observation = new SandboxObservation(
                request.Resource,
                failure is null ? SandboxObservedState.Pending : SandboxObservedState.Failed,
                request.FencingGeneration,
                VmIsolationVerified: true,
                WorkspaceAttachmentVerified: true,
                VerifiedNetworkGeneration: null,
                StartupPhases: [],
                ProvisionOperationId: fixture.Sandbox.LastRequest!.OperationId,
                ProvisionedResource: fixture.Sandbox.ProvisionedResource,
                StartupFailure: failure)
            {
                PodObservation = RecordingSandboxProvider.CreatePodObservation(
                    request, fixture.Sandbox.LastRequest!.OperationId, "pod-uid", now)
            };
            return (observation, "sandbox-uid", "pod-uid", false);
        };

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddAuthentication("test")
            .AddScheme<AuthenticationSchemeOptions, RuntimeRunStartTestAuthenticationHandler>("test", _ => { });
        builder.Services.AddAuthorization();
        builder.Services.AddSingleton(fixture.Manager);
        builder.Services.AddSingleton<TimeProvider>(fixture.TimeProvider);
        builder.Services.AddScoped<EnvironmentRuntimeBootstrapDelivery>(_ =>
            throw new NotSupportedException("The placement endpoint does not use bootstrap delivery."));
        await using var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapEnvironmentRuntimeBootstrap();
        await app.StartAsync();

        var path = child
            ? "/internal/runtime/run-start/child-placement"
            : "/internal/runtime/run-start/placement";
        using var request = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = JsonContent.Create(
                new RuntimeRunStartPlacementRequest(child ? 2 : 1, fixture.Owner, null, Guid.NewGuid()),
                options: JsonOptions)
        };
        request.Headers.Authorization = new("Bearer", "first-start-token");
        request.Headers.Add("X-Agentweaver-Tenant", fixture.Owner.TenantId);
        using var response = await app.GetTestClient().SendAsync(request);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("runtime_startup_time_budget_exceeded", body.RootElement.GetProperty("code").GetString());
        Assert.Equal(1, fixture.Sandbox.ProvisionCalls);
        Assert.Equal(2, poll);
        Assert.Equal(2, fixture.Sandbox.DescribeCalls);
        Assert.Equal(0, fixture.Health.Calls);
    }

    [Theory]
    [InlineData("missing_pod_observation")]
    [InlineData("missing_workspace_attachment")]
    [InlineData("unverified_isolation")]
    [InlineData("terminal_pod_failed")]
    [InlineData("terminal_pod_succeeded")]
    [InlineData("changed_pod_uid")]
    [InlineData("wrong_phase_image_ready")]
    [InlineData("reobserve_pending")]
    public async Task FirstStartPreservesPlacementStaleWhenSchedulingTimeoutEvidenceIsIncompleteOrTerminal(string mode)
    {
        using var fixture = CreateFixture(database, 8);
        var budgets = fixture.Sandbox.Options.StartupBudgets.ToContract();
        var poll = 0;
        fixture.Sandbox.CustomFirstStartDescribe = (request, _) =>
        {
            poll++;
            var now = fixture.TimeProvider.GetUtcNow();
            if (poll == 1)
            {
                var firstObs = new SandboxObservation(
                    request.Resource,
                    SandboxObservedState.Pending,
                    request.FencingGeneration,
                    VmIsolationVerified: true,
                    WorkspaceAttachmentVerified: true,
                    VerifiedNetworkGeneration: null,
                    StartupPhases: [],
                    ProvisionOperationId: fixture.Sandbox.LastRequest!.OperationId,
                    ProvisionedResource: fixture.Sandbox.ProvisionedResource)
                {
                    PodObservation = RecordingSandboxProvider.CreatePodObservation(
                        request, fixture.Sandbox.LastRequest!.OperationId, "pod-uid", now)
                };
                return (firstObs, "sandbox-uid", "pod-uid", false);
            }

            fixture.TimeProvider.Advance(TimeSpan.FromSeconds(budgets.ScheduledSeconds + 1));
            now = fixture.TimeProvider.GetUtcNow();
            ImmutableArray<SandboxStartupPhaseObservation> phases = mode == "wrong_phase_image_ready"
                ? [new(SandboxStartupPhase.Scheduled, 1, request.LeaseCreatedAt.AddSeconds(1))]
                : [];
            if (mode == "wrong_phase_image_ready")
            {
                fixture.TimeProvider.Advance(TimeSpan.FromSeconds(budgets.ImageReadySeconds + 1));
                now = fixture.TimeProvider.GetUtcNow();
            }
            var failure = budgets.Evaluate(request.LeaseCreatedAt, phases, now);
            var podUid = mode == "changed_pod_uid" ? "changed-pod-uid" : "pod-uid";
            var podPhase = mode switch
            {
                "terminal_pod_failed" => "Failed",
                "terminal_pod_succeeded" => "Succeeded",
                _ => "Pending"
            };
            var podObservation = mode == "missing_pod_observation"
                ? null
                : RecordingSandboxProvider.CreatePodObservation(
                    request,
                    fixture.Sandbox.LastRequest!.OperationId,
                    podUid,
                    now,
                    phase: podPhase,
                    includeWorkspaceAttachment: mode != "missing_workspace_attachment",
                    isolationConfigurationVerified: mode != "unverified_isolation");
            var observation = new SandboxObservation(
                request.Resource,
                SandboxObservedState.Failed,
                request.FencingGeneration,
                VmIsolationVerified: mode != "unverified_isolation",
                WorkspaceAttachmentVerified: mode != "missing_workspace_attachment",
                VerifiedNetworkGeneration: null,
                StartupPhases: phases,
                ProvisionOperationId: fixture.Sandbox.LastRequest!.OperationId,
                ProvisionedResource: fixture.Sandbox.ProvisionedResource,
                StartupFailure: failure)
            {
                PodObservation = podObservation
            };
            return (observation, "sandbox-uid", podUid, mode == "reobserve_pending");
        };
        var credential = new SecretCredential(
            "first-start-token", DateTimeOffset.UtcNow.AddMinutes(2), TimeProvider.System);
        try
        {
            var failure = await Assert.ThrowsAsync<RuntimeAuthorizationException>(() =>
                fixture.Manager.ProvisionAsync(
                    new(1, fixture.Owner, null, Guid.NewGuid()),
                    new(credential, fixture.Owner.TenantId),
                    CancellationToken.None));
            Assert.Equal("runtime_start_placement_stale", failure.Code);
            Assert.Equal(0, fixture.Health.Calls);
        }
        finally
        {
            credential.Invalidate();
        }
    }

    [Fact]
    public async Task FirstStartSchedulingTimeoutRechecksOwnerContextAndPrefersStaleOwner()
    {
        using var fixture = CreateFixture(database, 8);
        var budgets = fixture.Sandbox.Options.StartupBudgets.ToContract();
        var poll = 0;
        fixture.Sandbox.CustomFirstStartDescribe = (request, _) =>
        {
            poll++;
            if (poll == 2)
            {
                fixture.TimeProvider.Advance(TimeSpan.FromSeconds(budgets.ScheduledSeconds + 1));
                fixture.OwnerHandler.ReturnedOwner = fixture.Owner with
                {
                    ExecutionFence = fixture.Owner.ExecutionFence + 1
                };
            }
            var now = fixture.TimeProvider.GetUtcNow();
            var failure = poll == 1 ? null : budgets.Evaluate(request.LeaseCreatedAt, [], now);
            var observation = new SandboxObservation(
                request.Resource,
                failure is null ? SandboxObservedState.Pending : SandboxObservedState.Failed,
                request.FencingGeneration,
                VmIsolationVerified: true,
                WorkspaceAttachmentVerified: true,
                VerifiedNetworkGeneration: null,
                StartupPhases: [],
                ProvisionOperationId: fixture.Sandbox.LastRequest!.OperationId,
                ProvisionedResource: fixture.Sandbox.ProvisionedResource,
                StartupFailure: failure)
            {
                PodObservation = RecordingSandboxProvider.CreatePodObservation(
                    request, fixture.Sandbox.LastRequest!.OperationId, "pod-uid", now)
            };
            return (observation, "sandbox-uid", "pod-uid", false);
        };
        var credential = new SecretCredential(
            "first-start-token", DateTimeOffset.UtcNow.AddMinutes(2), TimeProvider.System);
        try
        {
            var failure = await Assert.ThrowsAsync<RuntimeAuthorizationException>(() =>
                fixture.Manager.ProvisionAsync(
                    new(1, fixture.Owner, null, Guid.NewGuid()),
                    new(credential, fixture.Owner.TenantId),
                    CancellationToken.None));
            Assert.Equal("runtime_start_owner_context_stale", failure.Code);
            Assert.Equal(0, fixture.Health.Calls);
        }
        finally
        {
            credential.Invalidate();
        }
    }

    [Fact]
    public async Task FirstStartPreservesStrictEndpointComparisonAfterLivenessEvenWithSchedulingFailure()
    {
        using var fixture = CreateFixture(database, 8);
        var budgets = fixture.Sandbox.Options.StartupBudgets.ToContract();
        var poll = 0;
        fixture.Sandbox.CustomFirstStartDescribe = (request, _) =>
        {
            poll++;
            if (poll == 1)
                return null;
            fixture.TimeProvider.Advance(TimeSpan.FromSeconds(budgets.ScheduledSeconds + 1));
            var now = fixture.TimeProvider.GetUtcNow();
            var failure = budgets.Evaluate(request.LeaseCreatedAt, [], now);
            var observation = new SandboxObservation(
                request.Resource,
                SandboxObservedState.Failed,
                request.FencingGeneration,
                VmIsolationVerified: true,
                WorkspaceAttachmentVerified: true,
                VerifiedNetworkGeneration: null,
                StartupPhases: [],
                ProvisionOperationId: fixture.Sandbox.LastRequest!.OperationId,
                ProvisionedResource: fixture.Sandbox.ProvisionedResource,
                StartupFailure: failure)
            {
                PodObservation = RecordingSandboxProvider.CreatePodObservation(
                    request, fixture.Sandbox.LastRequest!.OperationId, "pod-uid", now)
            };
            return (observation, "sandbox-uid", "pod-uid", false);
        };
        var credential = new SecretCredential(
            "first-start-token", DateTimeOffset.UtcNow.AddMinutes(2), TimeProvider.System);
        try
        {
            var failure = await Assert.ThrowsAsync<RuntimeAuthorizationException>(() =>
                fixture.Manager.ProvisionAsync(
                    new(1, fixture.Owner, null, Guid.NewGuid()),
                    new(credential, fixture.Owner.TenantId),
                    CancellationToken.None));
            Assert.Equal("runtime_start_placement_stale", failure.Code);
            Assert.Equal(1, fixture.Health.Calls);
        }
        finally
        {
            credential.Invalidate();
        }
    }

    [Fact]
    public async Task ChildFirstStartReusesTheExactPlacementAndRejectsTheRootContract()
    {
        using var fixture = CreateFixture(database, 8, child: true);
        var operation = Guid.NewGuid();
        var credential = new SecretCredential(
            "first-start-token", DateTimeOffset.UtcNow.AddMinutes(2), TimeProvider.System);
        var actor = new RuntimeActorAuthorization(credential, fixture.Owner.TenantId);
        try
        {
            var request = new RuntimeRunStartPlacementRequest(2, fixture.Owner, null, operation);
            var first = await fixture.Manager.ProvisionAsync(request, actor, CancellationToken.None);
            var sandboxOwner = fixture.Sandbox.LastRequest!.Fence.Owner;
            await using (var removeMapping = database.DataSource.CreateCommand(
                """
                DELETE FROM environment.sandbox_owner_mappings
                WHERE owner_fingerprint = @fingerprint
                """))
            {
                removeMapping.Parameters.AddWithValue(
                    "fingerprint", AgentSandboxProvider.GetOwnerFingerprint(sandboxOwner));
                Assert.Equal(1, await removeMapping.ExecuteNonQueryAsync());
            }
            var retry = await fixture.Manager.ProvisionAsync(request, actor, CancellationToken.None);
            Assert.Equal(first, retry);
            Assert.True(fixture.Sandbox.GenericDescribeCalls >= 1);
            await AssertOwnerMappingAsync(database.DataSource, sandboxOwner, CancellationToken.None);
            Assert.Equal(1, fixture.Sandbox.ProvisionCalls);
            Assert.Equal(1, fixture.Storage.ProvisionCalls);
            await Assert.ThrowsAsync<RuntimeAuthorizationException>(() =>
                fixture.Manager.ProvisionAsync(new(1, fixture.Owner, null, operation), actor, CancellationToken.None));
            Assert.Equal(1, fixture.Sandbox.ProvisionCalls);
        }
        finally
        {
            credential.Invalidate();
        }
    }

    [Theory]
    [InlineData("completed")]
    [InlineData("failed")]
    [InlineData("indeterminate")]
    [InlineData("cancelled")]
    public async Task TerminalCleanupUsesTheExactCurrentFenceAndRetiresOnlyTheBoundSandbox(string state)
    {
        using var fixture = CreateFixture(database, 8);
        var credential = new SecretCredential(
            "first-start-token", DateTimeOffset.UtcNow.AddMinutes(2), TimeProvider.System);
        var actor = new RuntimeActorAuthorization(credential, fixture.Owner.TenantId);
        try
        {
            var receipt = await fixture.Manager.ProvisionAsync(
                new(1, fixture.Owner, null, Guid.NewGuid()), actor, CancellationToken.None);
            fixture.Projects.Authorization = Authorization(
                fixture.Owner, bound: false, ProjectAuthorizationPermission.CancelRun);
            var projection = Projection(fixture.Owner, receipt, Guid.NewGuid(), "cleanup_pending",
                JsonSerializer.SerializeToElement(new { placement = receipt }, JsonOptions)) with
            {
                ContractVersion = 2,
                RunState = state,
                CancellationFence = 0,
                TerminalFence = fixture.Owner.ExecutionFence + (state == "cancelled" ? 1 : 0),
                ParentRootSessionId = fixture.Owner.SessionId
            };
            fixture.OwnerHandler.CleanupProjection = projection;
            var stale = projection with { IntentVersion = projection.IntentVersion + 1 };
            await Assert.ThrowsAsync<RuntimeAuthorizationException>(() =>
                fixture.Manager.CleanupAsync(new(2, null, stale), actor, CancellationToken.None));
            Assert.Equal(0, fixture.Sandbox.ReleaseCalls);
            var cleanup = await fixture.Manager.CleanupAsync(
                new(2, null, projection), actor, CancellationToken.None);
            Assert.Equal("cleanup_complete", cleanup.CleanupDisposition);
            Assert.Equal(receipt.SandboxResource, fixture.Sandbox.LastReleasedResource);
            Assert.Equal(1, fixture.Sandbox.ReleaseCalls);
            Assert.Throws<RuntimeAuthorizationException>(() =>
                (projection with { RunState = "active" }).Validate());
            if (state == "cancelled")
                Assert.Throws<RuntimeAuthorizationException>(() =>
                    (projection with { TerminalFence = projection.ExecutionFence }).Validate());
        }
        finally
        {
            credential.Invalidate();
        }
    }

    [Fact]
    public async Task FirstStartPinsTheFixedWorkspaceAndCleanupReleasesOnlyTheSavedSandbox()
    {
        using var fixture = CreateFixture(database, 8);
        var bootstrapOperationId = Guid.NewGuid();
        var credential = new SecretCredential(
            "first-start-token", DateTimeOffset.UtcNow.AddMinutes(2), TimeProvider.System);
        var actor = new RuntimeActorAuthorization(credential, fixture.Owner.TenantId);

        RuntimeRunStartPlacementReceipt receipt;
        try
        {
            receipt = await fixture.Manager.ProvisionAsync(
                new(1, fixture.Owner, null, bootstrapOperationId),
                actor,
                CancellationToken.None);
        }
        finally
        {
            credential.Invalidate();
        }

        var fence = new EnvironmentGenerationFence(
            new(fixture.Owner.TenantId, fixture.Owner.ProjectId, fixture.Owner.RunId, receipt.EnvironmentId),
            receipt.LifecycleGeneration);
        var savedLease = Assert.IsType<SandboxLeaseSnapshot>(
            await fixture.LeaseStore.GetAsync(
                fence, receipt.SandboxResource.Generation, CancellationToken.None));
        var savedRecovery = JsonSerializer.Deserialize<EnvironmentSandboxManager.SandboxProviderRecoveryIntent>(
            savedLease.ProvisionIntent.ProviderRequest.GetRawText(), RecoveryJsonOptions);
        Assert.NotNull(savedRecovery);
        Assert.Equal(receipt.SandboxIdempotencyKey, savedRecovery.Request.IdempotencyKey);
        Assert.False(savedLease.ProvisionIntent.ProviderRequest.TryGetProperty("idempotencyKey", out _));
        var workspace = Assert.IsType<EnvironmentWorkspaceVolumeSnapshot>(
            await fixture.Store.GetWorkspaceVolumeAsync(fence, receipt.WorkspaceVolumeId, CancellationToken.None));
        var spec = workspace.Specification.Deserialize<WorkspaceVolumeSpec>(JsonOptions);
        Assert.NotNull(spec);
        Assert.Equal(1, spec.CapacityGiB);
        Assert.Equal("/workspace", fixture.Sandbox.LastRequest!.Workspace.Negotiation.MountPath);
        Assert.False(fixture.Sandbox.LastRequest.Workspace.Negotiation.ReadOnly);
        Assert.Equal(WorkspaceVolumeBindingMode.Environment, spec.BindingMode);
        Assert.Equal(WorkspaceVolumeAccessMode.ReadWriteMany, spec.AccessMode);
        Assert.Equal(WorkspaceVolumeConsistency.Strict, spec.Consistency);
        Assert.Equal(WorkspaceVolumeReclaimPolicy.Retain, spec.ReclaimPolicy);
        Assert.Equal(WorkspaceVolumeOwnerDeletionPolicy.Retain, spec.OwnerDeletionPolicy);
        Assert.Empty(spec.AuthorizedEnvironmentIds);
        Assert.Equal(0, workspace.DataGeneration);
        Assert.Equal(1, fixture.Storage.ProvisionCalls);
        Assert.Equal(receipt.WorkspaceVolumeId, fixture.Storage.LastRequest!.Spec.VolumeId);
        Assert.Equal(1, fixture.Sandbox.ProvisionCalls);
        Assert.Equal(fixture.Profiles.DefaultSourceProfileId, receipt.SourceProfileId);

        fixture.Storage.Contents = "retained-workspace-data";
        fixture.Projects.Authorization = Authorization(
            fixture.Owner,
            bound: false,
            ProjectAuthorizationPermission.CancelRun);
        var pendingProjection = Projection(fixture.Owner, receipt, Guid.NewGuid(), "cleanup_pending",
            JsonSerializer.SerializeToElement(new { placement = receipt }, JsonOptions));
        fixture.OwnerHandler.CleanupProjection = pendingProjection;
        var releaseKey = $"coordinator-release-{pendingProjection.IntentId:N}";
        var interrupted = await fixture.LeaseStore.BeginRetirementAsync(
                fence,
                receipt.SandboxResource.Generation,
                receipt.ProviderFencingGeneration,
                SandboxRetirementReason.AuthorizedAbandon,
                releaseKey,
                new SandboxRetirementAuthorization(
                    fixture.Owner.ActorIssuer,
                    fixture.Owner.ActorId,
                    1),
                terminalEvidence: null,
                CancellationToken.None);
        Assert.Equal(SandboxLeaseState.Releasing, interrupted.State);
        Assert.Equal(receipt.ProviderFencingGeneration, interrupted.ProviderFencingGeneration);
        Assert.Equal(receipt.CurrentFencingGeneration + 1, interrupted.CurrentFencingGeneration);

        var cleanupCredential = new SecretCredential(
            "cancel-replay-token", DateTimeOffset.UtcNow.AddMinutes(2), TimeProvider.System);
        var cleanupActor = new RuntimeActorAuthorization(cleanupCredential, fixture.Owner.TenantId);
        try
        {
            var currentProjection = await fixture.OwnerContexts.ReadCleanupAsync(
                cleanupActor, fixture.Owner.ProjectId, fixture.Owner.RunId, fixture.Owner.SessionId,
                CancellationToken.None);
            Assert.Equal(
                pendingProjection with { ReceiptLinks = default },
                currentProjection with { ReceiptLinks = default });
            Assert.True(JsonElement.DeepEquals(pendingProjection.ReceiptLinks, currentProjection.ReceiptLinks));
            pendingProjection.ValidateFor(currentProjection);
            var cleanup = await fixture.Manager.CleanupAsync(
                new(1, null, pendingProjection),
                cleanupActor,
                CancellationToken.None);

            Assert.Equal("released", cleanup.LeaseState);
            Assert.Equal("cleanup_complete", cleanup.CleanupDisposition);
            Assert.Equal(1, fixture.Sandbox.ReleaseCalls);
            Assert.Equal(receipt.SandboxResource, fixture.Sandbox.LastReleasedResource);
            Assert.Equal(1, fixture.Sandbox.ProvisionCalls);
            Assert.Equal(1, fixture.Storage.ProvisionCalls);
            Assert.Equal(0, fixture.Storage.ReleaseCalls);
            Assert.Equal("retained-workspace-data", fixture.Storage.Contents);

            var cleanupAttempt = new RuntimeRunStartCleanupAttempt(
                receipt.SandboxOperationId,
                receipt.SandboxResource.Generation,
                receipt.ProviderFencingGeneration,
                receipt.SandboxIdempotencyKey).Validate();
            var replayProjection = pendingProjection with
            {
                ReceiptLinks = JsonSerializer.SerializeToElement(
                    new { placement = receipt, cleanupAttempt }, JsonOptions)
            };
            fixture.OwnerHandler.CleanupProjection = replayProjection;
            var replay = await fixture.Manager.CleanupAsync(
                new(1, null, replayProjection),
                cleanupActor,
                CancellationToken.None);
            Assert.Equal(cleanup, replay);
            Assert.Equal(1, fixture.Sandbox.ReleaseCalls);
            Assert.Equal(0, fixture.Storage.ReleaseCalls);
            Assert.Equal("retained-workspace-data", fixture.Storage.Contents);
        }
        finally
        {
            cleanupCredential.Invalidate();
        }
    }

    [Fact]
    public async Task ReplacementRetryReusesTheAttachedWorkspaceAndReleaseKey()
    {
        using var fixture = CreateFixture(database, 1);
        var firstBootstrap = Guid.NewGuid();
        var replacementOperation = Guid.NewGuid();
        var intentId = Guid.NewGuid();
        var credential = new SecretCredential(
            "first-start-token", DateTimeOffset.UtcNow.AddMinutes(2), TimeProvider.System);
        var actor = new RuntimeActorAuthorization(credential, fixture.Owner.TenantId);

        try
        {
            var previous = await fixture.Manager.ProvisionAsync(
                new(1, fixture.Owner, null, firstBootstrap), actor, CancellationToken.None);
            var retirement = new RuntimeRunStartRetirementRequest(
                1, fixture.Owner, firstBootstrap, Guid.NewGuid(), 1, previous).Validate();
            var released = await fixture.Manager.RetireReplacementAsync(
                new RuntimeReplacementRetirementRequest(1, replacementOperation, intentId, retirement),
                actor,
                CancellationToken.None);
            Assert.Equal("released", released.State);

            var replacementRequest = new RuntimeReplacementPlacementRequest(
                1,
                replacementOperation,
                fixture.Owner,
                firstBootstrap,
                RuntimeRunStartKeys.ReplacementOperationId(replacementOperation, "bootstrap"),
                previous);
            var describeCallsBeforeReplacement = fixture.Sandbox.GenericDescribeCalls;
            var firstReplacement = await fixture.Manager.ProvisionReplacementAsync(
                replacementRequest, actor, CancellationToken.None);
            Assert.Equal(3, fixture.Sandbox.GenericDescribeCalls - describeCallsBeforeReplacement);
            var retriedReplacement = await fixture.Manager.ProvisionReplacementAsync(
                replacementRequest, actor, CancellationToken.None);

            Assert.Equal(firstReplacement.SandboxOperationId, retriedReplacement.SandboxOperationId);
            Assert.Equal(firstReplacement.SandboxResource, retriedReplacement.SandboxResource);
            Assert.Equal(firstReplacement.WorkspaceVolumeId, retriedReplacement.WorkspaceVolumeId);
            Assert.Equal(1, fixture.Storage.ProvisionCalls);
            Assert.Equal(2, fixture.Sandbox.ProvisionCalls);
        }
        finally
        {
            credential.Invalidate();
        }
    }

    [Fact]
    public async Task FailedBootstrapRetirementUsesRunReadAuthorityAndExactPlacement()
    {
        using var fixture = CreateFixture(database, 1);
        var bootstrapOperationId = Guid.NewGuid();
        var provisionCredential = new SecretCredential(
            "first-start-token", DateTimeOffset.UtcNow.AddMinutes(2), TimeProvider.System);
        RuntimeRunStartPlacementReceipt placement;
        try
        {
            placement = await fixture.Manager.ProvisionAsync(
                new(1, fixture.Owner, null, bootstrapOperationId),
                new RuntimeActorAuthorization(provisionCredential, fixture.Owner.TenantId),
                CancellationToken.None);
        }
        finally
        {
            provisionCredential.Invalidate();
        }

        fixture.Projects.Authorization = Authorization(
            fixture.Owner, bound: true, ProjectAuthorizationPermission.ReadRunSelection);
        var request = new RuntimeRunStartRetirementRequest(
            1, fixture.Owner, bootstrapOperationId, Guid.NewGuid(), 1, placement).Validate();
        var credential = new SecretCredential(
            "run-bound-retirement-token", DateTimeOffset.UtcNow.AddMinutes(2), TimeProvider.System);
        try
        {
            var receipt = await fixture.Manager.RetireFailedBootstrapAsync(
                request,
                new RuntimeActorAuthorization(credential, fixture.Owner.TenantId),
                CancellationToken.None);

            Assert.Equal("released", receipt.State);
            var permissions = Assert.Single(fixture.Projects.Authorization.EffectiveAuthority).Permissions
                .Select(grant => grant.Permission);
            Assert.Contains(ProjectAuthorizationPermission.ReadRunSelection, permissions);
            Assert.DoesNotContain(ProjectAuthorizationPermission.WriteProjects, permissions);
            Assert.Equal(1, fixture.Sandbox.ReleaseCalls);
            Assert.Equal(placement.SandboxResource, fixture.Sandbox.LastReleasedResource);
            Assert.Equal(1, fixture.Sandbox.ProvisionCalls);
        }
        finally
        {
            credential.Invalidate();
        }
    }

    [Fact]
    public async Task FailedBootstrapRetirementRejectsDeniedOrMismatchedProofBeforeRelease()
    {
        using var fixture = CreateFixture(database, 1);
        var bootstrapOperationId = Guid.NewGuid();
        var provisionCredential = new SecretCredential(
            "first-start-token", DateTimeOffset.UtcNow.AddMinutes(2), TimeProvider.System);
        RuntimeRunStartPlacementReceipt placement;
        try
        {
            placement = await fixture.Manager.ProvisionAsync(
                new(1, fixture.Owner, null, bootstrapOperationId),
                new RuntimeActorAuthorization(provisionCredential, fixture.Owner.TenantId),
                CancellationToken.None);
        }
        finally
        {
            provisionCredential.Invalidate();
        }

        var request = new RuntimeRunStartRetirementRequest(
            1, fixture.Owner, bootstrapOperationId, Guid.NewGuid(), 1, placement).Validate();
        var credential = new SecretCredential(
            "run-bound-retirement-token", DateTimeOffset.UtcNow.AddMinutes(2), TimeProvider.System);
        try
        {
            var mismatched = request with
            {
                Placement = request.Placement with
                {
                    SandboxResource = request.Placement.SandboxResource with { ResourceId = "other-resource" }
                }
            };
            var mismatch = await Assert.ThrowsAsync<RuntimeAuthorizationException>(() =>
                fixture.Manager.RetireFailedBootstrapAsync(
                    mismatched, new RuntimeActorAuthorization(credential, fixture.Owner.TenantId),
                    CancellationToken.None));
            Assert.Equal("runtime_start_retirement_placement_stale", mismatch.Code);
            Assert.Equal(0, fixture.Sandbox.ReleaseCalls);

            fixture.Projects.Authorization = Authorization(
                fixture.Owner, bound: true, ProjectAuthorizationPermission.ReadProjects);
            var denied = await Assert.ThrowsAsync<ProjectsConfigApiException>(() =>
                fixture.Manager.RetireFailedBootstrapAsync(
                    request, new RuntimeActorAuthorization(credential, fixture.Owner.TenantId),
                    CancellationToken.None));
            Assert.Equal("run_selection_not_authorized", denied.Code);
            Assert.Equal(0, fixture.Sandbox.ReleaseCalls);

            fixture.Projects.Authorization = Authorization(
                fixture.Owner, bound: true, ProjectAuthorizationPermission.ReadRunSelection);
            var receipt = await fixture.Manager.RetireFailedBootstrapAsync(
                request, new RuntimeActorAuthorization(credential, fixture.Owner.TenantId),
                CancellationToken.None);
            Assert.Equal("released", receipt.State);
            Assert.Equal(1, fixture.Sandbox.ReleaseCalls);
        }
        finally
        {
            credential.Invalidate();
        }
    }

    [Theory]
    [InlineData("missing-source", "runtime_model_source_mode_unavailable")]
    [InlineData("missing-connection", "runtime_copilot_connection_unavailable")]
    [InlineData("missing-credential", "runtime_model_credential_unavailable")]
    public async Task RootFirstStartBlocksIncompleteAcceptedModelBeforeAnyEnvironmentWrite(
        string modelState, string expectedCode)
    {
        using var fixture = CreateFixture(database, 1, configureOwner: owner => modelState switch
        {
            "missing-source" => owner,
            "missing-connection" => owner with
            {
                ModelSourceMode = ModelSourceMode.HostedCopilot,
                ModelCredentialReference = null,
            },
            "missing-credential" => owner with
            {
                ModelSourceMode = ModelSourceMode.Byok,
                ModelCredentialReference = null,
            },
            _ => throw new ArgumentOutOfRangeException(nameof(modelState))
        });
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddAuthentication("test")
            .AddScheme<AuthenticationSchemeOptions, RuntimeRunStartTestAuthenticationHandler>("test", _ => { });
        builder.Services.AddAuthorization();
        builder.Services.AddSingleton(fixture.Manager);
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddScoped<EnvironmentRuntimeBootstrapDelivery>(_ =>
            throw new NotSupportedException("The placement endpoint does not use bootstrap delivery."));
        await using var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapEnvironmentRuntimeBootstrap();
        await app.StartAsync();

        var bootstrapOperationId = Guid.NewGuid();
        for (var attempt = 0; attempt < 2; attempt++)
        {
            using var request = new HttpRequestMessage(
                HttpMethod.Post, "/internal/runtime/run-start/placement")
            {
                Content = JsonContent.Create(
                    new RuntimeRunStartPlacementRequest(1, fixture.Owner, null, bootstrapOperationId),
                    options: JsonOptions)
            };
            request.Headers.Authorization = new("Bearer", "first-start-token");
            request.Headers.Add("X-Agentweaver-Tenant", fixture.Owner.TenantId);
            using var response = await app.GetTestClient().SendAsync(request);

            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
            Assert.True(response.Headers.CacheControl?.NoStore);
            using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.Equal(expectedCode, body.RootElement.GetProperty("code").GetString());
        }

        Assert.Empty(fixture.Network.Resources);
        Assert.Equal(0, fixture.Storage.ProvisionCalls);
        Assert.Equal(0, fixture.Sandbox.ProvisionCalls);
        var environmentId = RuntimeRunStartKeys.EnvironmentId(fixture.Owner);
        Assert.Null(await fixture.Store.GetAsync(
            new EnvironmentOwnerIdentity(
                fixture.Owner.TenantId, fixture.Owner.ProjectId, fixture.Owner.RunId, environmentId),
            CancellationToken.None));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RootFirstStartAcceptsDirectAndSlotBackedByokImmutableCredentials(bool slotBacked)
    {
        ModelProviderBindingRevision? acceptedProvider = null;
        using var fixture = CreateFixture(database, 1, configureOwner: owner =>
        {
            var credential = new SecretRef("model-secret", "version-7");
            var accepted = slotBacked
                ? AcceptedSlotBackedByokSelection(credential)
                : AcceptedDirectByokSelection(credential);
            acceptedProvider = accepted.ProviderBindingRevision;
            return owner with
            {
                ModelSelectionReference = accepted.Reference,
                ReasoningEffort = accepted.ReasoningEffort,
                ModelSourceMode = accepted.SourceMode,
                ModelCredentialReference = accepted.CredentialReference,
                ModelCredentialIdentity = accepted.CredentialIdentity,
                ModelBindingPin = accepted.ModelBindingPin,
                ProviderBindingRevision = accepted.ProviderBindingRevision,
                ModelConnectionId = accepted.ConnectionId,
                ModelConnectionScope = accepted.ConnectionScope,
            };
        });
        var credential = new SecretCredential(
            "first-start-token", DateTimeOffset.UtcNow.AddMinutes(2), TimeProvider.System);
        try
        {
            var receipt = await fixture.Manager.ProvisionAsync(
                new(1, fixture.Owner, null, Guid.NewGuid()),
                new RuntimeActorAuthorization(credential, fixture.Owner.TenantId),
                CancellationToken.None);

            Assert.NotNull(receipt);
            Assert.Equal(1, fixture.Storage.ProvisionCalls);
            Assert.Equal(1, fixture.Sandbox.ProvisionCalls);
            Assert.Equal(new SecretRef("model-secret", "version-7"), fixture.Owner.ModelCredentialReference);
            if (slotBacked)
            {
                Assert.Equal("slot-provider", fixture.Owner.ModelSelectionReference);
                Assert.NotNull(fixture.Owner.ModelCredentialIdentity);
                Assert.NotNull(fixture.Owner.ModelBindingPin);
                Assert.Equal(1, fixture.Owner.ProviderBindingRevision?.ProviderRevision);
                Assert.Equal(acceptedProvider, fixture.Owner.ProviderBindingRevision);
            }
            else
            {
                Assert.Equal("direct-provider", fixture.Owner.ModelSelectionReference);
                Assert.Null(fixture.Owner.ModelCredentialIdentity);
                Assert.Null(fixture.Owner.ModelBindingPin);
                Assert.Null(fixture.Owner.ProviderBindingRevision);
            }
        }
        finally
        {
            credential.Invalidate();
        }
    }

    [Fact]
    public async Task RootFirstStartProjectsTheAcceptedInheritedHostedCopilotConnection()
    {
        using var fixture = CreateFixture(database, 1, configureOwner: owner =>
        {
            var accepted = RuntimeAcceptedModelSelection.Read(JsonSerializer.SerializeToElement(new
            {
                modelSelection = new
                {
                    reference = "hosted-model",
                    sourceMode = "hostedCopilot",
                    connectionId = "44444444-4444-4444-4444-444444444444",
                },
                projectConfiguration = new { modelSelection = (object?)null },
            }, JsonOptions));
            return owner with
            {
                ModelSelectionReference = accepted.Reference,
                ModelSourceMode = accepted.SourceMode,
                ModelConnectionId = accepted.ConnectionId,
                ModelConnectionScope = accepted.ConnectionScope,
                ModelCredentialReference = accepted.CredentialReference,
            };
        });
        var credential = new SecretCredential(
            "first-start-token", DateTimeOffset.UtcNow.AddMinutes(2), TimeProvider.System);
        try
        {
            var receipt = await fixture.Manager.ProvisionAsync(
                new(1, fixture.Owner, null, Guid.NewGuid()),
                new RuntimeActorAuthorization(credential, fixture.Owner.TenantId),
                CancellationToken.None);
            Assert.Equal(
                Guid.Parse("44444444-4444-4444-4444-444444444444"),
                fixture.Owner.ModelConnectionId);
            Assert.Equal(ProjectAuthorityResourceType.Platform, fixture.Owner.ModelConnectionScope);
            Assert.Equal(ModelSourceMode.HostedCopilot, fixture.Owner.ModelSourceMode);
            Assert.Null(fixture.Owner.ModelCredentialReference);
        }
        finally
        {
            credential.Invalidate();
        }
    }

    [Fact]
    public async Task ChildFirstStartDoesNotApplyTheRootModelBindingPreflight()
    {
        using var fixture = CreateFixture(database, 1, child: true, configureOwner: owner => owner);
        var credential = new SecretCredential(
            "first-start-token", DateTimeOffset.UtcNow.AddMinutes(2), TimeProvider.System);
        try
        {
            var receipt = await fixture.Manager.ProvisionAsync(
                new(2, fixture.Owner, null, Guid.NewGuid()),
                new RuntimeActorAuthorization(credential, fixture.Owner.TenantId),
                CancellationToken.None);

            Assert.NotNull(receipt);
            Assert.Equal(1, fixture.Storage.ProvisionCalls);
            Assert.Equal(1, fixture.Sandbox.ProvisionCalls);
        }
        finally
        {
            credential.Invalidate();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FirstStartAuthorityLossAfterProviderReturnRecordsTheExactResourceWithoutReadiness(bool child)
    {
        using var fixture = CreateFixture(database, 1, child: child);
        fixture.Sandbox.AfterProvision = () => fixture.OwnerHandler.DenyOwnerContext = true;
        var environmentId = EnvironmentLifecycleManager.CreateEnvironmentId(
            fixture.Owner.TenantId, fixture.Owner.ProjectId, fixture.Owner.RunId,
            RuntimeRunStartKeys.IdempotencyKey(fixture.Owner));
        var fence = new EnvironmentGenerationFence(
            new(fixture.Owner.TenantId, fixture.Owner.ProjectId, fixture.Owner.RunId, environmentId), 1);
        SandboxLeaseState? stateAtDenial = null;
        fixture.OwnerHandler.BeforeDenial = async () =>
        {
            var current = await fixture.LeaseStore.GetAsync(
                fence, fixture.Sandbox.ProvisionedResource!.Resource.Generation, CancellationToken.None);
            stateAtDenial = current?.State;
        };
        var credential = new SecretCredential(
            "first-start-token", DateTimeOffset.UtcNow.AddMinutes(2), TimeProvider.System);
        try
        {
            await Assert.ThrowsAsync<RuntimeAuthorizationException>(() => fixture.Manager.ProvisionAsync(
                new(child ? 2 : 1, fixture.Owner, null, Guid.NewGuid()),
                new RuntimeActorAuthorization(credential, fixture.Owner.TenantId),
                CancellationToken.None));
        }
        finally
        {
            credential.Invalidate();
        }

        var resource = Assert.IsType<SandboxProvisionedResource>(fixture.Sandbox.ProvisionedResource);
        var lease = Assert.IsType<SandboxLeaseSnapshot>(
            await fixture.LeaseStore.GetAsync(fence, resource.Resource.Generation, CancellationToken.None));
        Assert.NotNull(lease.ProvisionedResource);
        Assert.Equal(resource.Resource, lease.ProvisionedResource.Resource);
        Assert.Equal(resource.Endpoint, lease.ProvisionedResource.Endpoint);
        Assert.Equal(resource.Placement, lease.ProvisionedResource.Placement);
        var attempt = Assert.Single(await fixture.LeaseStore.GetProviderAttemptsAsync(
            fence, lease.OperationId, CancellationToken.None));
        Assert.Equal(SandboxLeaseState.Provisioning, stateAtDenial);
        Assert.Equal(SandboxProviderAttemptState.Completed, attempt.State);
        Assert.Null(attempt.FailureCode);
        Assert.Equal(1, fixture.Sandbox.ProvisionCalls);
        Assert.Equal(0, fixture.Sandbox.ReleaseCalls);
    }

    [Fact]
    public async Task RejectsUnavailableCapacityBeforeNetworkOrWorkspaceProvisioning()
    {
        using var fixture = CreateFixture(database, 0);
        var credential = new SecretCredential(
            "first-start-token", DateTimeOffset.UtcNow.AddMinutes(2), TimeProvider.System);
        var actor = new RuntimeActorAuthorization(credential, fixture.Owner.TenantId);

        RuntimeAuthorizationException failure;
        try
        {
            failure = await Assert.ThrowsAsync<RuntimeAuthorizationException>(() =>
                fixture.Manager.ProvisionAsync(
                    new(1, fixture.Owner, null, Guid.NewGuid()), actor, CancellationToken.None));
        }
        finally
        {
            credential.Invalidate();
        }

        Assert.Equal("runtime_start_workspace_capacity_unavailable", failure.Code);
        Assert.Empty(fixture.Network.Resources);
        Assert.Equal(0, fixture.Storage.ProvisionCalls);
        Assert.Equal(0, fixture.Sandbox.ProvisionCalls);
        var environmentId = EnvironmentLifecycleManager.CreateEnvironmentId(
            fixture.Owner.TenantId,
            fixture.Owner.ProjectId,
            fixture.Owner.RunId,
            RuntimeRunStartKeys.IdempotencyKey(fixture.Owner));
        var fence = new EnvironmentGenerationFence(
            new(fixture.Owner.TenantId, fixture.Owner.ProjectId, fixture.Owner.RunId, environmentId),
            1);
        Assert.Null(await fixture.Store.GetWorkspaceVolumeAsync(
            fence, RuntimeRunStartKeys.WorkspaceVolumeId(fixture.Owner), CancellationToken.None));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CleanupReconcilesTheExactUncertainProvisionAndNeverReprovisions(bool child)
    {
        using var fixture = CreateFixture(database, 1, child: child);
        fixture.Sandbox.LoseNextProvisionResponse = true;
        var bootstrapOperationId = Guid.NewGuid();
        var provisionCredential = new SecretCredential(
            "first-start-token", DateTimeOffset.UtcNow.AddMinutes(2), TimeProvider.System);
        try
        {
            await Assert.ThrowsAsync<SandboxProviderException>(() => fixture.Manager.ProvisionAsync(
                new(child ? 2 : 1, fixture.Owner, null, bootstrapOperationId),
                new RuntimeActorAuthorization(provisionCredential, fixture.Owner.TenantId),
                CancellationToken.None));
        }
        finally
        {
            provisionCredential.Invalidate();
        }

        var projection = new RuntimeRunStartCleanupProjection(
            child ? 2 : 1,
            fixture.Owner.TenantId,
            fixture.Owner.ProjectId,
            fixture.Owner.RunId,
            fixture.Owner.SessionId,
            fixture.Owner.AcceptedSelectionHash,
            "cancelled",
            child ? 0 : fixture.Owner.ExecutionFence + 1,
            Guid.NewGuid(),
            1,
            fixture.Owner.ExecutionFence,
            bootstrapOperationId,
            RuntimeRunStartKeys.EnvironmentId(fixture.Owner),
            "cleanup_pending",
            JsonSerializer.SerializeToElement(new { }, JsonOptions))
        {
            TerminalFence = child ? fixture.Owner.ExecutionFence + 1 : null,
            ParentRootSessionId = child ? "root" : null
        }.Validate();
        fixture.OwnerHandler.CleanupProjection = projection;
        fixture.Projects.Authorization = Authorization(
            fixture.Owner, bound: false, ProjectAuthorizationPermission.CancelRun);

        var cleanupCredential = new SecretCredential(
            "cancel-replay-token", DateTimeOffset.UtcNow.AddMinutes(2), TimeProvider.System);
        try
        {
            var actor = new RuntimeActorAuthorization(cleanupCredential, fixture.Owner.TenantId);
            var cleanup = await fixture.Manager.CleanupAsync(
                new(child ? 2 : 1, null, projection), actor, CancellationToken.None);
            Assert.Equal("released", cleanup.LeaseState);
            Assert.Equal("cleanup_complete", cleanup.CleanupDisposition);
            Assert.Equal(1, fixture.Sandbox.ListOwnedCalls);
            Assert.Equal(1, fixture.Sandbox.ReleaseCalls);
            Assert.Equal(1, fixture.Sandbox.ProvisionCalls);
            Assert.Equal(0, fixture.Sandbox.ReleasePartialCalls);
            if (child)
                Assert.Equal(fixture.Sandbox.ProvisionedResource!.Resource, cleanup.SandboxResource);

            var replay = await fixture.Manager.CleanupAsync(
                new(child ? 2 : 1, null, projection), actor, CancellationToken.None);
            Assert.Equal(cleanup, replay);
            Assert.Equal(1, fixture.Sandbox.ReleaseCalls);
            Assert.Equal(1, fixture.Sandbox.ProvisionCalls);
        }
        finally
        {
            cleanupCredential.Invalidate();
        }
    }

    [Fact]
    public async Task CleanupStaysPendingUntilHeldOrUnknownLateReleaseHasExactReceipt()
    {
        using var fixture = CreateFixture(database, 1);
        fixture.Sandbox.LoseNextProvisionResponse = true;
        var bootstrapOperationId = Guid.NewGuid();
        var provisionCredential = new SecretCredential(
            "first-start-token", DateTimeOffset.UtcNow.AddMinutes(2), TimeProvider.System);
        try
        {
            await Assert.ThrowsAsync<SandboxProviderException>(() => fixture.Manager.ProvisionAsync(
                new(1, fixture.Owner, null, bootstrapOperationId),
                new RuntimeActorAuthorization(provisionCredential, fixture.Owner.TenantId),
                CancellationToken.None));
        }
        finally
        {
            provisionCredential.Invalidate();
        }

        var environmentId = RuntimeRunStartKeys.EnvironmentId(fixture.Owner);
        var provisionKey = RuntimeRunStartKeys.SandboxIdempotencyKey(fixture.Owner, bootstrapOperationId);
        var fence = new EnvironmentGenerationFence(
            new(fixture.Owner.TenantId, fixture.Owner.ProjectId, fixture.Owner.RunId, environmentId), 1);
        var lease = Assert.IsType<SandboxLeaseSnapshot>(
            await fixture.LeaseStore.GetByProvisionIdempotencyKeyAsync(
                fence, provisionKey, CancellationToken.None));
        var intentId = Guid.NewGuid();
        _ = await fixture.LeaseStore.BeginRetirementAsync(
            fence,
            lease.ResourceGeneration,
            lease.ProviderFencingGeneration,
            SandboxRetirementReason.AuthorizedAbandon,
            $"coordinator-release-{intentId:N}",
            new SandboxRetirementAuthorization(fixture.Owner.ActorIssuer, fixture.Owner.ActorId, 1),
            terminalEvidence: null,
            CancellationToken.None);
        var provisionAttempt = Assert.Single(await fixture.LeaseStore.GetProviderAttemptsAsync(
            fence, lease.OperationId, CancellationToken.None));
        var lateLease = await SandboxLeaseProviderAttemptTestSupport.CompleteProvisionAsync(
            fixture.LeaseStore,
            lease.OperationId,
            fence,
            fixture.Sandbox.ProvisionedResource!,
            effectMayHaveApplied: true,
            CancellationToken.None,
            providerAttemptId: provisionAttempt.AttemptId);
        Assert.Equal(SandboxLeaseState.Released, lateLease.State);
        var claim = Assert.IsType<SandboxLateResourceCleanupClaim>(
            await fixture.LeaseStore.ClaimNextLateResourceCleanupAsync(
                fence, CancellationToken.None, lease.OperationId, lease.ResourceGeneration));

        var projection = new RuntimeRunStartCleanupProjection(
            1,
            fixture.Owner.TenantId,
            fixture.Owner.ProjectId,
            fixture.Owner.RunId,
            fixture.Owner.SessionId,
            fixture.Owner.AcceptedSelectionHash,
            "cancelled",
            fixture.Owner.ExecutionFence + 1,
            intentId,
            1,
            fixture.Owner.ExecutionFence,
            bootstrapOperationId,
            environmentId,
            "cleanup_pending",
            JsonSerializer.SerializeToElement(new { }, JsonOptions)).Validate();
        fixture.OwnerHandler.CleanupProjection = projection;
        fixture.Projects.Authorization = Authorization(
            fixture.Owner, bound: false, ProjectAuthorizationPermission.CancelRun);
        var cleanupCredential = new SecretCredential(
            "cancel-replay-token", DateTimeOffset.UtcNow.AddMinutes(2), TimeProvider.System);
        try
        {
            var actor = new RuntimeActorAuthorization(cleanupCredential, fixture.Owner.TenantId);
            var held = await fixture.Manager.CleanupAsync(new(1, null, projection), actor, CancellationToken.None);
            Assert.Equal("releasing", held.LeaseState);
            Assert.Equal("cleanup_pending", held.CleanupDisposition);

            var releaseAttempt = await fixture.LeaseStore.BeginProviderAttemptAsync(
                SandboxProviderAttemptRequest.ForLateResourceRelease(claim), fence, CancellationToken.None);
            _ = await fixture.LeaseStore.RecordProviderAttemptOutcomeAsync(
                releaseAttempt.Attempt.AttemptId,
                fence,
                JsonSerializer.SerializeToElement(
                    new { errorCode = "release_timeout", effectMayHaveApplied = true }, JsonOptions),
                effectMayHaveApplied: true,
                failureCode: "release_timeout",
                CancellationToken.None);
            fixture.TimeProvider.Advance(TimeSpan.FromMinutes(3));

            var unknown = await fixture.Manager.CleanupAsync(new(1, null, projection), actor, CancellationToken.None);
            Assert.Equal("releasing", unknown.LeaseState);
            Assert.Equal("cleanup_pending", unknown.CleanupDisposition);

            await SandboxLeaseProviderAttemptTestSupport.CompleteLateResourceCleanupAsync(
                fixture.LeaseStore,
                fence,
                claim,
                new SandboxReleaseReceipt(
                    claim.ProvisionedResource.Resource,
                    claim.IdempotencyKey,
                    SandboxReleaseDisposition.Released),
                CancellationToken.None);
            var completed = await fixture.Manager.CleanupAsync(
                new(1, null, projection), actor, CancellationToken.None);
            Assert.Equal("released", completed.LeaseState);
            Assert.Equal("cleanup_complete", completed.CleanupDisposition);
            Assert.Equal(1, fixture.Sandbox.ProvisionCalls);
            Assert.Equal(0, fixture.Sandbox.ReleaseCalls);
        }
        finally
        {
            cleanupCredential.Invalidate();
        }
    }

    [Fact]
    public async Task PlacementEndpointCallsTheFirstStartManagerAndReturnsItsValidatedReceipt()
    {
        using var fixture = CreateFixture(database, 1);
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddAuthentication("test")
            .AddScheme<AuthenticationSchemeOptions, RuntimeRunStartTestAuthenticationHandler>("test", _ => { });
        builder.Services.AddAuthorization();
        builder.Services.AddSingleton(fixture.Manager);
        builder.Services.AddSingleton<TimeProvider>(TimeProvider.System);
        builder.Services.AddScoped<EnvironmentRuntimeBootstrapDelivery>(_ =>
            throw new NotSupportedException("The placement endpoint does not use bootstrap delivery."));
        await using var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapEnvironmentRuntimeBootstrap();
        await app.StartAsync();

        using var request = new HttpRequestMessage(HttpMethod.Post, "/internal/runtime/run-start/placement")
        {
            Content = JsonContent.Create(
                new RuntimeRunStartPlacementRequest(1, fixture.Owner, null, Guid.NewGuid()), options: JsonOptions)
        };
        request.Headers.Authorization = new("Bearer", "first-start-token");
        request.Headers.Add("X-Agentweaver-Tenant", fixture.Owner.TenantId);
        using var response = await app.GetTestClient().SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);

        var receipt = await response.Content.ReadFromJsonAsync<RuntimeRunStartPlacementReceipt>(JsonOptions);
        Assert.NotNull(receipt);
        Assert.Equal(RuntimeRunStartKeys.EnvironmentId(fixture.Owner), receipt.EnvironmentId);
        Assert.Equal("runtime-profile", receipt.SourceProfileId);
        Assert.Equal(RuntimeRunStartKeys.WorkspaceVolumeId(fixture.Owner), receipt.WorkspaceVolumeId);
        Assert.Equal("/workspace", fixture.Sandbox.LastRequest!.Workspace.Negotiation.MountPath);
        Assert.Equal(1, fixture.Sandbox.ProvisionCalls);
        Assert.Equal(1, fixture.Storage.ProvisionCalls);
    }

    [Theory]
    [InlineData(true, HttpStatusCode.ServiceUnavailable, "upstream_unavailable")]
    [InlineData(false, HttpStatusCode.Forbidden, "policy_generation_unverified")]
    public async Task PlacementEndpointReportsTransientEgressFailureAsUnavailable(
        bool transient, HttpStatusCode expectedStatus, string expectedCode)
    {
        using var fixture = CreateFixture(database, 1);
        if (transient)
            fixture.Network.FailGetOnce = true;
        else
            fixture.Network.HideReads = true;
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddAuthentication("test")
            .AddScheme<AuthenticationSchemeOptions, RuntimeRunStartTestAuthenticationHandler>("test", _ => { });
        builder.Services.AddAuthorization();
        builder.Services.AddSingleton(fixture.Manager);
        builder.Services.AddSingleton<TimeProvider>(TimeProvider.System);
        builder.Services.AddScoped<EnvironmentRuntimeBootstrapDelivery>(_ =>
            throw new NotSupportedException("The placement endpoint does not use bootstrap delivery."));
        await using var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapEnvironmentRuntimeBootstrap();
        await app.StartAsync();

        using var request = new HttpRequestMessage(HttpMethod.Post, "/internal/runtime/run-start/placement")
        {
            Content = JsonContent.Create(
                new RuntimeRunStartPlacementRequest(1, fixture.Owner, null, Guid.NewGuid()), options: JsonOptions)
        };
        request.Headers.Authorization = new("Bearer", "first-start-token");
        request.Headers.Add("X-Agentweaver-Tenant", fixture.Owner.TenantId);
        using var response = await app.GetTestClient().SendAsync(request);

        Assert.Equal(expectedStatus, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(expectedCode, body.RootElement.GetProperty("code").GetString());
        Assert.Equal(0, fixture.Storage.ProvisionCalls);
        Assert.Equal(0, fixture.Sandbox.ProvisionCalls);
    }

    [Theory]
    [InlineData("foreign-actor-token", false)]
    [InlineData("first-start-token", true)]
    public async Task RejectsForeignActorOrTenantBeforePlacement(
        string bearer,
        bool foreignTenant)
    {
        using var fixture = CreateFixture(database, 1);
        var tenant = foreignTenant ? "foreign-tenant" : fixture.Owner.TenantId;
        var credential = new SecretCredential(
            bearer, DateTimeOffset.UtcNow.AddMinutes(2), TimeProvider.System);
        try
        {
            if (foreignTenant)
            {
                var failure = await Assert.ThrowsAsync<ProjectsConfigApiException>(() =>
                    fixture.Manager.ProvisionAsync(
                        new(1, fixture.Owner, null, Guid.NewGuid()),
                        new RuntimeActorAuthorization(credential, tenant),
                        CancellationToken.None));
                Assert.False(string.IsNullOrWhiteSpace(failure.Code));
            }
            else
            {
                var failure = await Assert.ThrowsAsync<RuntimeAuthorizationException>(() =>
                    fixture.Manager.ProvisionAsync(
                        new(1, fixture.Owner, null, Guid.NewGuid()),
                        new RuntimeActorAuthorization(credential, tenant),
                        CancellationToken.None));
                Assert.Equal("runtime_owner_denied", failure.Code);
            }
            Assert.Empty(fixture.Network.Resources);
            Assert.Equal(0, fixture.Storage.ProvisionCalls);
            Assert.Equal(0, fixture.Sandbox.ProvisionCalls);
        }
        finally
        {
            credential.Invalidate();
        }
    }

    [Fact]
    public async Task CanonicalByokFirstStartWithHttpDeserializedOwnerAndRateCardAdmissionReachesClosedGuardWithoutWrites()
    {
        var id = Guid.NewGuid().ToString("N");
        var selectionBase = EnvironmentEgressManagerTests.Selection();
        var storageSelectionOptions = new AzureFilesCsiOptions(
            1, "storage-options-1", "agentweaver", "azure-files", 1, 60, 100);
        var sandboxOptions = new AgentSandboxOptions(
            AgentSandboxOptions.CurrentOptionsSchemaVersion,
            "sandbox-options-1",
            "agentweaver",
            AzureFilesCsiProviderMetadata.ProviderId,
            "ghcr.io/agentweaver/agenthost@sha256:" + new string('a', 64),
            "linux/amd64",
            1,
            "kata-vm",
            "kata-qemu",
            "500m",
            "512Mi",
            1,
            1,
            new(30, 90, 30, 30, 30, 180));
        var modelRule = new NetworkEgressRule(
            NetworkEgressPurpose.ModelEndpoint,
            NetworkEgressDestinationKind.Fqdn,
            "host-a.openai.azure.com",
            443,
            EgressProtocol.Tcp);
        var dnsTcp = new NetworkEgressRule(
            NetworkEgressPurpose.DnsResolver, NetworkEgressDestinationKind.KubernetesService,
            "kube-system/kube-dns", 53, EgressProtocol.Tcp);
        var dnsUdp = new NetworkEgressRule(
            NetworkEgressPurpose.DnsResolver, NetworkEgressDestinationKind.KubernetesService,
            "kube-system/kube-dns", 53, EgressProtocol.Udp);
        ImmutableArray<NetworkEgressRule> rules = [modelRule, dnsTcp, dnsUdp];
        var selection = selectionBase with
        {
            ProjectId = "project-" + id,
            RunId = "run-" + id,
            EgressBaseline = rules,
            ProjectEgressNarrowing = null,
            RequiredEgress = rules,
            EgressAllowlist = rules,
            Providers = selectionBase.Providers
                .Add(Exclusive(AgentSandboxProviderMetadata.CreateRegistration(sandboxOptions)))
                .Add(Exclusive(AzureFilesCsiProviderMetadata.CreateRegistration(storageSelectionOptions)))
        };

        var card = new CostRateCard(
            "rc-1",
            "v1",
            SdkMeterSources.ByokTokens,
            "USD",
            1_000_000_000m,
            ImmutableDictionary<string, decimal>.Empty.Add("gpt-5", 1.5m));
        var provenance = new ManualRuntimeRateCardReadProvenance(
            "https://pricing.example.com/rates",
            new DateOnly(2026, 12, 1));
        var rateCardResponse = new RuntimeRateCardReadResponse(
            RuntimeRateCardReadContract.CurrentSchemaVersion, card, provenance);
        var rateCardPin = RuntimeRateCardReadContract.CreatePin(rateCardResponse);
        var credentialRef = new SecretRef("kv-secret", "ver-1");
        var credentialIdentity = new ModelCredentialIdentity(
            Guid.Parse("11111111-1111-1111-1111-111111111111"),
            ModelProviderBindingScope.Platform,
            null,
            "provider-a");
        var providerBinding = new ModelProviderBindingRevision(
            ModelProviderBindingRevision.CurrentContractVersion,
            "provider-a",
            ModelProviderBindingScope.Platform,
            null,
            "OpenAI Direct",
            "openai",
            "https://host-a.openai.azure.com",
            "gpt-5",
            "responses",
            null,
            ["high"],
            128000,
            1,
            credentialRef.Version,
            rateCardPin.RateCardId,
            rateCardPin.RateCardVersion,
            new string('c', 64))
        {
            CredentialIdentity = credentialIdentity,
            CredentialReference = credentialRef,
            RateCardPin = rateCardPin,
        };
        var modelPin = AgentRuntime.RuntimeModelBindingsResolver.Pin(providerBinding, "high");
        var costBinding = new CostBinding(
            SdkMeterSources.ByokTokens,
            "events.runtime-rate-card",
            "1.0.0",
            1,
            providerBinding.ConfigurationHash,
            rateCardPin.RateCardId,
            providerBinding.ProviderRevision,
            ImmutableHashSet.Create(StringComparer.Ordinal, "cost.usage.price"),
            card)
        {
            RuntimeRateCardPin = rateCardPin,
            RuntimeByokIdentity = RuntimeByokCostBindingIdentity.From(modelPin, providerBinding),
        };
        var rateCardAdmission = new RuntimeRateCardAdmission(modelPin, providerBinding, costBinding);

        var owner = new RuntimeOwnerContext(
            1,
            "https://identity.example",
            "actor-" + id,
            "tenant-" + id,
            selection.ProjectId,
            selection.RunId,
            "root-session-" + id,
            RuntimeActionContract.CoordinatorRootStepId,
            "provider-a",
            "first-turn",
            selection.ProjectRevision,
            selection.ProjectConfigurationRevision,
            selection.PlatformRuntimeRevision,
            selection.ContextRevision,
            new string('a', 64),
            1,
            0,
            1,
            1)
        {
            ModelSourceMode = ModelSourceMode.Byok,
            ModelCredentialReference = credentialRef,
            ModelCredentialIdentity = credentialIdentity,
            ModelBindingPin = modelPin,
            ProviderBindingRevision = providerBinding,
            RuntimeRateCardAdmission = rateCardAdmission,
        };

        var artifact = Agentweaver.Policy.Acs.NativeAcsFiniteNetworkProfile.CreateArtifact(JsonSerializer.Serialize(new
        {
            agentweaver = new
            {
                platform_egress = new
                {
                    profile = Agentweaver.Policy.Acs.NativeAcsFiniteNetworkProfile.ProfileId,
                    mode = "Allowlist",
                    approved = new[] { new { host = "host-a.openai.azure.com", port = 443 } },
                    system = new
                    {
                        catalog = "hosted-copilot-v1",
                        destinations = new[]
                        {
                            new { host = "api.business.githubcopilot.com", port = 443 },
                            new { host = "api.enterprise.githubcopilot.com", port = 443 },
                            new { host = "api.github.com", port = 443 },
                            new { host = "api.githubcopilot.com", port = 443 },
                            new { host = "api.individual.githubcopilot.com", port = 443 },
                        },
                    },
                },
            },
        }));
        var policySource = new StaticCanonicalPolicySourceReader(new PlatformPolicySourceObservation(
            "projects-config:platform:default:platform-default",
            "3",
            "platform-default",
            3,
            artifact.ContentSha256,
            DateTimeOffset.UtcNow,
            artifact,
            "approved",
            1L,
            "receipt-1"));

        var projects = new ProjectsClient(
            Authorization(owner, true,
                ProjectAuthorizationPermission.ReadRunSelection,
                ProjectAuthorizationPermission.WriteProjects),
            selection);
        var store = database.CreateStore();
        var networkOptions = EnvironmentEgressManagerTests.Options();
        var network = new EnvironmentEgressManagerTests.FakeCiliumPolicyResourceStore();
        var egress = new EnvironmentEgressManager(
            projects,
            new CiliumEgressPolicyAdapter(network, networkOptions),
            networkOptions,
            store,
            new CiliumPlatformEgressOptions(
                "agentweaver",
                ExactHostVerifiedForKata: true,
                AdditionalExcludedRanges: [],
                DeployTimeModelHosts: [new PlatformEgressDestination("host-a.openai.azure.com", 443)]),
            new CanonicalPlatformEgressCeilingOptions(
                Enabled: true,
                Pin: new CanonicalPlatformEgressPin("platform-default", 3, artifact.ContentSha256)),
            policySource);

        var ownerHandler = new TamperableOwnerContextHandler(owner);
        using var ownerHttp = new HttpClient(ownerHandler);
        var ownerContexts = new EnvironmentRuntimeOwnerContextClient(
            ownerHttp,
            new(new("https://orchestrator.test/"), new("https://broker.test/")));
        var lifecycle = new EnvironmentLifecycleManager(
            egress,
            new EnvironmentLifecycleProducer(store),
            runtimeOwnerContext: ownerContexts);
        var storage = new RecordingStorageProvider(storageSelectionOptions);
        var workspaceVolumes = new WorkspaceVolumeService(store, storage);
        var sandbox = new RecordingSandboxProvider(sandboxOptions);
        using var kubernetesHttp = new HttpClient(new NoKubernetesRequestsHandler())
        {
            BaseAddress = new Uri("https://kubernetes.test/")
        };
        var kubernetes = new KubernetesAgentSandboxClient(kubernetesHttp, KubernetesTestCaCertificate.Primary);
        using var runtimeHealthHttp = new HttpClient(new RuntimeHealthHandler());
        var sandboxLeases = new EnvironmentSandboxLeaseStore(database.DataSource, TimeProvider.System);
        var sandboxes = new EnvironmentSandboxManager(
            projects, store, sandboxLeases,
            sandbox, sandboxOptions, kubernetes, networkOptions, egress,
            timeProvider: TimeProvider.System,
            egressAuditStore: new EnvironmentEgressAuditStore(database.DataSource));
        var profiles = new EnvironmentRuntimeBootstrapProfileRegistry(
            [], "runtime-profile", new("https://orchestrator.test/"));
        var manager = new EnvironmentRuntimeRunStartManager(
            lifecycle, store, egress, workspaceVolumes, sandboxes, ownerContexts, profiles,
            storageSelectionOptions with { MaximumCapacityGiB = 1 }, new(runtimeHealthHttp), TimeProvider.System);

        var credential = new SecretCredential(
            "first-start-token", DateTimeOffset.UtcNow.AddMinutes(2), TimeProvider.System);
        var actor = new RuntimeActorAuthorization(credential, owner.TenantId);
        try
        {
            // Exact HTTP-deserialized BYOK owner passes SameOwnerContext and projection, reaching the closed guard.
            var closed = await Assert.ThrowsAsync<RuntimeAuthorizationException>(() =>
                manager.ProvisionAsync(new(1, owner, null, Guid.NewGuid()), actor, CancellationToken.None));
            Assert.Equal("canonical_non_system_grant_unverified", closed.Code);
            Assert.Empty(network.Resources);
            Assert.Equal(0, network.CreateCount);
            Assert.Equal(0, storage.ProvisionCalls);
            Assert.Equal(0, sandbox.ProvisionCalls);

            // Tampered HTTP-returned owner (e.g. altered ProviderBindingRevision.BaseUrl) is rejected by SameOwnerContext.
            ownerHandler.ReturnedOwner = owner with
            {
                ProviderBindingRevision = providerBinding with { BaseUrl = "https://tampered.openai.azure.com" },
            };
            var tampered = await Assert.ThrowsAsync<RuntimeAuthorizationException>(() =>
                manager.ProvisionAsync(new(1, owner, null, Guid.NewGuid()), actor, CancellationToken.None));
            Assert.Equal("runtime_start_owner_context_stale", tampered.Code);
            Assert.Empty(network.Resources);
            Assert.Equal(0, network.CreateCount);
            Assert.Equal(0, storage.ProvisionCalls);
            Assert.Equal(0, sandbox.ProvisionCalls);
        }
        finally
        {
            credential.Invalidate();
        }
    }

    [Fact]
    public async Task DefaultRetainWorkspaceIsPreservedByV2TerminalCleanupAndReplacementReuse()
    {
        var fixture = CreateFixture(database, maximumCapacityGiB: 1);
        var credential = new SecretCredential("first-start-token", DateTimeOffset.UtcNow.AddMinutes(2), TimeProvider.System);
        var actor = new RuntimeActorAuthorization(credential, fixture.Owner.TenantId);
        var bootstrapOperationId = Guid.NewGuid();
        try
        {
            var placement = await fixture.Manager.ProvisionAsync(
                new(1, fixture.Owner, null, bootstrapOperationId), actor, CancellationToken.None);
            Assert.NotNull(fixture.Storage.LastRequest);
            Assert.Equal(WorkspaceVolumeReclaimPolicy.Retain, fixture.Storage.LastRequest!.Spec.ReclaimPolicy);
            Assert.Equal(WorkspaceVolumeOwnerDeletionPolicy.Retain, fixture.Storage.LastRequest.Spec.OwnerDeletionPolicy);

            // Replacement Host reuses the retained workspace without changing its policy.
            var replacementOperation = Guid.NewGuid();
            var intentId = Guid.NewGuid();
            var retirement = new RuntimeRunStartRetirementRequest(
                1, fixture.Owner, bootstrapOperationId, Guid.NewGuid(), 1, placement).Validate();
            var retired = await fixture.Manager.RetireReplacementAsync(
                new RuntimeReplacementRetirementRequest(1, replacementOperation, intentId, retirement),
                actor, CancellationToken.None);
            Assert.Equal("released", retired.State);
            var replacementBootstrapId = RuntimeRunStartKeys.ReplacementOperationId(replacementOperation, "bootstrap");
            var replacement = await fixture.Manager.ProvisionReplacementAsync(
                new(1, replacementOperation, fixture.Owner, bootstrapOperationId,
                    replacementBootstrapId, placement),
                actor, CancellationToken.None);
            Assert.Equal(placement.WorkspaceVolumeId, replacement.WorkspaceVolumeId);
            Assert.Equal(placement.WorkspaceResourceGeneration, replacement.WorkspaceResourceGeneration);

            // V2 terminal cleanup leaves the Retain workspace bound and never calls ReleaseAsync.
            fixture.Projects.Authorization = Authorization(
                fixture.Owner,
                false,
                ProjectAuthorizationPermission.CancelRun,
                ProjectAuthorizationPermission.ReadRunSelection);
            var projection = new RuntimeRunStartCleanupProjection(
                2,
                fixture.Owner.TenantId,
                fixture.Owner.ProjectId,
                fixture.Owner.RunId,
                fixture.Owner.SessionId,
                fixture.Owner.AcceptedSelectionHash,
                "completed",
                0,
                intentId,
                1,
                fixture.Owner.ExecutionFence,
                replacementBootstrapId,
                placement.EnvironmentId,
                "cleanup_pending",
                JsonSerializer.SerializeToElement(new { placement = replacement }, JsonOptions))
            {
                TerminalFence = fixture.Owner.ExecutionFence,
                ParentRootSessionId = fixture.Owner.SessionId
            };
            fixture.OwnerHandler.CleanupProjection = projection;
            var cleanup = await fixture.Manager.CleanupAsync(
                new(2, null, projection), actor, CancellationToken.None);
            Assert.Equal("cleanup_complete", cleanup.CleanupDisposition);
            Assert.Equal(0, fixture.Storage.ReleaseCalls);
            var fence = new EnvironmentGenerationFence(
                new(fixture.Owner.TenantId, fixture.Owner.ProjectId, fixture.Owner.RunId, placement.EnvironmentId), 1);
            var volume = await fixture.Store.GetWorkspaceVolumeAsync(fence, placement.WorkspaceVolumeId, CancellationToken.None);
            Assert.NotNull(volume);
            Assert.Equal(EnvironmentWorkspaceVolumeState.Bound, volume!.Phase);
        }
        finally
        {
            credential.Invalidate();
        }
    }

    [Fact]
    public async Task DisposableWorkspaceOptInReclaimsClaimAfterV2TerminalCleanupAndSupportsReplacementReuse()
    {
        var fixture = CreateFixture(
            database, maximumCapacityGiB: 1, runWorkspaceReclaimPolicy: WorkspaceVolumeReclaimPolicy.Delete);
        var credential = new SecretCredential("first-start-token", DateTimeOffset.UtcNow.AddMinutes(2), TimeProvider.System);
        var actor = new RuntimeActorAuthorization(credential, fixture.Owner.TenantId);
        var bootstrapOperationId = Guid.NewGuid();
        try
        {
            var placement = await fixture.Manager.ProvisionAsync(
                new(1, fixture.Owner, null, bootstrapOperationId), actor, CancellationToken.None);
            Assert.Equal(WorkspaceVolumeReclaimPolicy.Delete, fixture.Storage.LastRequest!.Spec.ReclaimPolicy);
            Assert.Equal(WorkspaceVolumeOwnerDeletionPolicy.Delete, fixture.Storage.LastRequest.Spec.OwnerDeletionPolicy);

            // Replacement Host reuses the disposable workspace and keeps its Delete policy.
            var replacementOperation = Guid.NewGuid();
            var intentId = Guid.NewGuid();
            var retirement = new RuntimeRunStartRetirementRequest(
                1, fixture.Owner, bootstrapOperationId, Guid.NewGuid(), 1, placement).Validate();
            var retired = await fixture.Manager.RetireReplacementAsync(
                new RuntimeReplacementRetirementRequest(1, replacementOperation, intentId, retirement),
                actor, CancellationToken.None);
            Assert.Equal("released", retired.State);
            var replacementBootstrapId = RuntimeRunStartKeys.ReplacementOperationId(replacementOperation, "bootstrap");
            var replacement = await fixture.Manager.ProvisionReplacementAsync(
                new(1, replacementOperation, fixture.Owner, bootstrapOperationId,
                    replacementBootstrapId, placement),
                actor, CancellationToken.None);
            Assert.Equal(placement.WorkspaceVolumeId, replacement.WorkspaceVolumeId);
            Assert.Equal(placement.WorkspaceResourceGeneration, replacement.WorkspaceResourceGeneration);

            fixture.Projects.Authorization = Authorization(
                fixture.Owner,
                false,
                ProjectAuthorizationPermission.CancelRun,
                ProjectAuthorizationPermission.ReadRunSelection);
            var projection = new RuntimeRunStartCleanupProjection(
                2,
                fixture.Owner.TenantId,
                fixture.Owner.ProjectId,
                fixture.Owner.RunId,
                fixture.Owner.SessionId,
                fixture.Owner.AcceptedSelectionHash,
                "cancelled",
                0,
                intentId,
                1,
                fixture.Owner.ExecutionFence,
                replacementBootstrapId,
                placement.EnvironmentId,
                "cleanup_pending",
                JsonSerializer.SerializeToElement(new { placement = replacement }, JsonOptions))
            {
                TerminalFence = fixture.Owner.ExecutionFence + 1,
                ParentRootSessionId = fixture.Owner.SessionId
            };
            fixture.OwnerHandler.CleanupProjection = projection;
            var cleanup = await fixture.Manager.CleanupAsync(
                new(2, null, projection), actor, CancellationToken.None);
            Assert.Equal("cleanup_complete", cleanup.CleanupDisposition);
            Assert.Equal(1, fixture.Storage.ReleaseCalls);
            Assert.Equal(WorkspaceVolumeReclaimPolicy.Delete, fixture.Storage.LastReleaseRequest!.ReclaimPolicy);
            var fence = new EnvironmentGenerationFence(
                new(fixture.Owner.TenantId, fixture.Owner.ProjectId, fixture.Owner.RunId, placement.EnvironmentId), 1);
            var volume = await fixture.Store.GetWorkspaceVolumeAsync(fence, placement.WorkspaceVolumeId, CancellationToken.None);
            Assert.NotNull(volume);
            Assert.Equal(EnvironmentWorkspaceVolumeState.Released, volume!.Phase);
        }
        finally
        {
            credential.Invalidate();
        }
    }

    [Fact]
    public async Task DisposableWorkspaceV2CleanupReclaimsAfterStorageProvisionBeforeSandboxPlacement()
    {
        var fixture = CreateFixture(
            database, maximumCapacityGiB: 1, runWorkspaceReclaimPolicy: WorkspaceVolumeReclaimPolicy.Delete);
        var credential = new SecretCredential("first-start-token", DateTimeOffset.UtcNow.AddMinutes(2), TimeProvider.System);
        var actor = new RuntimeActorAuthorization(credential, fixture.Owner.TenantId);
        var bootstrapOperationId = Guid.NewGuid();
        using var cts = new CancellationTokenSource();
        fixture.Storage.OnAfterProvision = () => cts.Cancel();
        try
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                fixture.Manager.ProvisionAsync(new(1, fixture.Owner, null, bootstrapOperationId), actor, cts.Token));
            Assert.Equal(1, fixture.Storage.ProvisionCalls);
            Assert.Equal(0, fixture.Sandbox.ProvisionCalls);

            fixture.Projects.Authorization = Authorization(
                fixture.Owner,
                false,
                ProjectAuthorizationPermission.CancelRun,
                ProjectAuthorizationPermission.ReadRunSelection);
            var projection = new RuntimeRunStartCleanupProjection(
                2,
                fixture.Owner.TenantId,
                fixture.Owner.ProjectId,
                fixture.Owner.RunId,
                fixture.Owner.SessionId,
                fixture.Owner.AcceptedSelectionHash,
                "cancelled",
                0,
                Guid.NewGuid(),
                1,
                fixture.Owner.ExecutionFence,
                bootstrapOperationId,
                RuntimeRunStartKeys.EnvironmentId(fixture.Owner),
                "cleanup_pending",
                JsonSerializer.SerializeToElement(new { }, JsonOptions))
            {
                TerminalFence = fixture.Owner.ExecutionFence + 1,
                ParentRootSessionId = fixture.Owner.SessionId
            };
            fixture.OwnerHandler.CleanupProjection = projection;
            var cleanup = await fixture.Manager.CleanupAsync(
                new(2, null, projection), actor, CancellationToken.None);
            Assert.Equal("absent", cleanup.LeaseState);
            Assert.Equal("cleanup_complete", cleanup.CleanupDisposition);
            Assert.Equal(1, fixture.Storage.ReleaseCalls);
            var fence = new EnvironmentGenerationFence(
                new(fixture.Owner.TenantId, fixture.Owner.ProjectId, fixture.Owner.RunId, RuntimeRunStartKeys.EnvironmentId(fixture.Owner)), 1);
            var volume = await fixture.Store.GetWorkspaceVolumeAsync(
                fence, RuntimeRunStartKeys.WorkspaceVolumeId(fixture.Owner), CancellationToken.None);
            Assert.NotNull(volume);
            Assert.Equal(EnvironmentWorkspaceVolumeState.Released, volume!.Phase);
        }
        finally
        {
            credential.Invalidate();
        }
    }

    [Fact]
    public async Task DisposableWorkspaceRejectsOrdinaryUnbindReleaseAndGenericReplace()
    {
        var fixture = CreateFixture(
            database, maximumCapacityGiB: 1, runWorkspaceReclaimPolicy: WorkspaceVolumeReclaimPolicy.Delete);
        var credential = new SecretCredential("first-start-token", DateTimeOffset.UtcNow.AddMinutes(2), TimeProvider.System);
        var actor = new RuntimeActorAuthorization(credential, fixture.Owner.TenantId);
        var bootstrapOperationId = Guid.NewGuid();
        using var cts = new CancellationTokenSource();
        fixture.Storage.OnAfterProvision = () => cts.Cancel();
        try
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                fixture.Manager.ProvisionAsync(new(1, fixture.Owner, null, bootstrapOperationId), actor, cts.Token));
            var envId = RuntimeRunStartKeys.EnvironmentId(fixture.Owner);
            var volumeId = RuntimeRunStartKeys.WorkspaceVolumeId(fixture.Owner);
            var fence = new EnvironmentGenerationFence(
                new(fixture.Owner.TenantId, fixture.Owner.ProjectId, fixture.Owner.RunId, envId), 1);
            var volume = await fixture.Store.GetWorkspaceVolumeAsync(fence, volumeId, CancellationToken.None);
            Assert.NotNull(volume);

            // Ordinary unbind without terminal cleanup guard is rejected.
            var unbindError = await Assert.ThrowsAsync<EnvironmentLifecycleException>(() =>
                fixture.WorkspaceVolumes.UnbindAsync(
                    fence,
                    new WorkspaceVolumeTransitionRequest(
                        volumeId, WorkspaceVolumeTransitionKind.Unbind,
                        volume!.TransitionRevision, volume.ResourceGeneration, volume.DataGeneration,
                        null, "ordinary-unbind")));
            Assert.Equal("environment_volume_disposable_cleanup_required", unbindError.Code);

            // Ordinary release without terminal cleanup guard is rejected.
            var releaseError = await Assert.ThrowsAsync<EnvironmentLifecycleException>(() =>
                fixture.Store.ReserveWorkspaceVolumeReleaseAsync(
                    fence, volumeId, volume.TransitionRevision, volume.ResourceGeneration,
                    volume.DataGeneration, "ordinary-release", CancellationToken.None));
            Assert.Equal("environment_volume_disposable_cleanup_required", releaseError.Code);

            // Generic storage-generation replacement is rejected.
            var replaceError = await Assert.ThrowsAsync<EnvironmentLifecycleException>(() =>
                fixture.WorkspaceVolumes.ReplaceAsync(
                    fence,
                    new WorkspaceVolumeTransitionRequest(
                        volumeId, WorkspaceVolumeTransitionKind.Replace,
                        volume.TransitionRevision, volume.ResourceGeneration, volume.DataGeneration,
                        null, "generic-replace")));
            Assert.Equal("environment_volume_replace_unsupported", replaceError.Code);
        }
        finally
        {
            credential.Invalidate();
        }
    }

    [Fact]
    public async Task DisposableWorkspaceRejectsCompetingAttachAndSandboxCreationDuringRelease()
    {
        var fixture = CreateFixture(
            database, maximumCapacityGiB: 1, runWorkspaceReclaimPolicy: WorkspaceVolumeReclaimPolicy.Delete);
        var credential = new SecretCredential("first-start-token", DateTimeOffset.UtcNow.AddMinutes(2), TimeProvider.System);
        var actor = new RuntimeActorAuthorization(credential, fixture.Owner.TenantId);
        var bootstrapOperationId = Guid.NewGuid();
        using var cts = new CancellationTokenSource();
        fixture.Storage.OnAfterProvision = () => cts.Cancel();
        try
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                fixture.Manager.ProvisionAsync(new(1, fixture.Owner, null, bootstrapOperationId), actor, cts.Token));
            var envId = RuntimeRunStartKeys.EnvironmentId(fixture.Owner);
            var volumeId = RuntimeRunStartKeys.WorkspaceVolumeId(fixture.Owner);
            var fence = new EnvironmentGenerationFence(
                new(fixture.Owner.TenantId, fixture.Owner.ProjectId, fixture.Owner.RunId, envId), 1);

            // Simulate an in-flight Release by failing ReleaseAsync once so Release stays ReconciliationRequired.
            fixture.Projects.Authorization = Authorization(
                fixture.Owner,
                false,
                ProjectAuthorizationPermission.CancelRun,
                ProjectAuthorizationPermission.ReadRunSelection);
            var projection = new RuntimeRunStartCleanupProjection(
                2,
                fixture.Owner.TenantId,
                fixture.Owner.ProjectId,
                fixture.Owner.RunId,
                fixture.Owner.SessionId,
                fixture.Owner.AcceptedSelectionHash,
                "cancelled",
                0,
                Guid.NewGuid(),
                1,
                fixture.Owner.ExecutionFence,
                bootstrapOperationId,
                envId,
                "cleanup_pending",
                JsonSerializer.SerializeToElement(new { }, JsonOptions))
            {
                TerminalFence = fixture.Owner.ExecutionFence + 1,
                ParentRootSessionId = fixture.Owner.SessionId
            };
            fixture.OwnerHandler.CleanupProjection = projection;
            fixture.Storage.FailReleaseOnce = true;

            var pending = await Assert.ThrowsAsync<EnvironmentLifecycleException>(() =>
                fixture.Manager.CleanupAsync(new(2, null, projection), actor, CancellationToken.None));
            Assert.Equal("environment_volume_cleanup_pending", pending.Code);

            var volume = await fixture.Store.GetWorkspaceVolumeAsync(fence, volumeId, CancellationToken.None);
            Assert.NotNull(volume);

            // Competing bind/attach/provision cannot race the in-flight release reservation.
            var bindRace = await Assert.ThrowsAsync<EnvironmentLifecycleException>(() =>
                fixture.Store.ReserveWorkspaceVolumeBindAsync(
                    fence, volumeId, volume!.TransitionRevision, volume.ResourceGeneration,
                    volume.DataGeneration, "competing-bind", CancellationToken.None));
            Assert.Equal("environment_volume_transition_busy", bindRace.Code);

            // Competing attach cannot race the in-flight release reservation.
            var attachRace = await Assert.ThrowsAsync<EnvironmentLifecycleException>(() =>
                fixture.Store.ReserveWorkspaceVolumeAttachAsync(
                    fence, volumeId, volume.TransitionRevision, volume.ResourceGeneration,
                    volume.DataGeneration, "competing-attach", CancellationToken.None));
            Assert.Equal("environment_volume_transition_invalid", attachRace.Code);

            // Ordinary Sandbox reservation (used by Host replacement / non-P1) cannot race the in-flight release.
            var sandboxIntent = new SandboxLeaseProvisionIntent(
                AgentSandboxProviderMetadata.ProviderId,
                "1.0.0",
                2,
                "sandbox-options-1",
                JsonSerializer.SerializeToElement(new { }, JsonOptions),
                JsonSerializer.SerializeToElement(new { }, JsonOptions),
                JsonSerializer.SerializeToElement(new { }, JsonOptions));
            var sandboxReserveRace = await Assert.ThrowsAsync<EnvironmentLifecycleException>(() =>
                fixture.LeaseStore.ReserveProvisionAsync(
                    fence, "competing-sandbox", volumeId, sandboxIntent, CancellationToken.None));
            Assert.Equal("environment_volume_releasing", sandboxReserveRace.Code);
        }
        finally
        {
            credential.Invalidate();
        }
    }

    [Fact]
    public async Task DisposableWorkspaceAmbiguousProvisionReconcilesReadOnlyOrStaysPendingWithoutCreatingClaim()
    {
        var fixture = CreateFixture(
            database, maximumCapacityGiB: 1, runWorkspaceReclaimPolicy: WorkspaceVolumeReclaimPolicy.Delete);
        var credential = new SecretCredential("first-start-token", DateTimeOffset.UtcNow.AddMinutes(2), TimeProvider.System);
        var actor = new RuntimeActorAuthorization(credential, fixture.Owner.TenantId);
        var bootstrapOperationId = Guid.NewGuid();
        fixture.Storage.ProvisionException = new AzureFilesCsiException(
            "claim_timeout", "Lost provision reply.");
        try
        {
            await Assert.ThrowsAsync<AzureFilesCsiException>(() =>
                fixture.Manager.ProvisionAsync(new(1, fixture.Owner, null, bootstrapOperationId), actor, CancellationToken.None));
            Assert.Equal(1, fixture.Storage.ProvisionCalls);

            fixture.Projects.Authorization = Authorization(
                fixture.Owner,
                false,
                ProjectAuthorizationPermission.CancelRun,
                ProjectAuthorizationPermission.ReadRunSelection);
            var envId = RuntimeRunStartKeys.EnvironmentId(fixture.Owner);
            var volumeId = RuntimeRunStartKeys.WorkspaceVolumeId(fixture.Owner);
            var projection = new RuntimeRunStartCleanupProjection(
                2,
                fixture.Owner.TenantId,
                fixture.Owner.ProjectId,
                fixture.Owner.RunId,
                fixture.Owner.SessionId,
                fixture.Owner.AcceptedSelectionHash,
                "cancelled",
                0,
                Guid.NewGuid(),
                1,
                fixture.Owner.ExecutionFence,
                bootstrapOperationId,
                envId,
                "cleanup_pending",
                JsonSerializer.SerializeToElement(new { }, JsonOptions))
            {
                TerminalFence = fixture.Owner.ExecutionFence + 1,
                ParentRootSessionId = fixture.Owner.SessionId
            };
            fixture.OwnerHandler.CleanupProjection = projection;

            // Missing claim while original provision is unresolved fails retryably and never calls ProvisionAsync again.
            fixture.Storage.InspectedResource = null;
            var pending = await Assert.ThrowsAsync<EnvironmentLifecycleException>(() =>
                fixture.Manager.CleanupAsync(new(2, null, projection), actor, CancellationToken.None));
            Assert.Equal("environment_volume_cleanup_pending", pending.Code);
            Assert.Equal(1, fixture.Storage.InspectCalls);
            Assert.Equal(1, fixture.Storage.ProvisionCalls);
            Assert.Equal(0, fixture.Storage.ReleaseCalls);

            // When read-only inspection finds the exact bound claim/PV, cleanup reconciles and releases it.
            fixture.Storage.ProvisionException = null;
            var spec = new WorkspaceVolumeSpec(
                volumeId, fixture.Owner.ProjectId,
                new WorkspaceVolumeOwner(WorkspaceVolumeOwnerKind.Run, fixture.Owner.RunId),
                envId, WorkspaceVolumeBindingMode.Environment, WorkspaceVolumeAccessMode.ReadWriteMany,
                1, "azure-files", WorkspaceVolumeConsistency.Strict,
                WorkspaceVolumeReclaimPolicy.Delete, WorkspaceVolumeOwnerDeletionPolicy.Delete, []);
            fixture.Storage.InspectedResource = await fixture.Storage.ProvisionAsync(
                new WorkspaceVolumeProvisionRequest(spec, 1, "inspect-backing"));
            var completed = await fixture.Manager.CleanupAsync(
                new(2, null, projection), actor, CancellationToken.None);
            Assert.Equal("cleanup_complete", completed.CleanupDisposition);
            Assert.Equal(2, fixture.Storage.InspectCalls);
            Assert.Equal(1, fixture.Storage.ReleaseCalls);
        }
        finally
        {
            credential.Invalidate();
        }
    }

    [Fact]
    public async Task DisposableWorkspaceLostReleaseReplyAndChangedClaimIdentityBlockCompletionUntilConfirmed()
    {
        var fixture = CreateFixture(
            database, maximumCapacityGiB: 1, runWorkspaceReclaimPolicy: WorkspaceVolumeReclaimPolicy.Delete);
        var credential = new SecretCredential("first-start-token", DateTimeOffset.UtcNow.AddMinutes(2), TimeProvider.System);
        var actor = new RuntimeActorAuthorization(credential, fixture.Owner.TenantId);
        var bootstrapOperationId = Guid.NewGuid();
        try
        {
            var placement = await fixture.Manager.ProvisionAsync(
                new(1, fixture.Owner, null, bootstrapOperationId), actor, CancellationToken.None);
            fixture.Projects.Authorization = Authorization(
                fixture.Owner,
                false,
                ProjectAuthorizationPermission.CancelRun,
                ProjectAuthorizationPermission.ReadRunSelection);
            var projection = new RuntimeRunStartCleanupProjection(
                2,
                fixture.Owner.TenantId,
                fixture.Owner.ProjectId,
                fixture.Owner.RunId,
                fixture.Owner.SessionId,
                fixture.Owner.AcceptedSelectionHash,
                "cancelled",
                0,
                Guid.NewGuid(),
                1,
                fixture.Owner.ExecutionFence,
                bootstrapOperationId,
                placement.EnvironmentId,
                "cleanup_pending",
                JsonSerializer.SerializeToElement(new { placement }, JsonOptions))
            {
                TerminalFence = fixture.Owner.ExecutionFence + 1,
                ParentRootSessionId = fixture.Owner.SessionId
            };
            fixture.OwnerHandler.CleanupProjection = projection;

            // Changed claim identity blocks release and never completes cleanup.
            fixture.Storage.ExpectedReleaseClaimUid = "different-claim-uid";
            var mismatch = await Assert.ThrowsAsync<AzureFilesCsiException>(() =>
                fixture.Manager.CleanupAsync(new(2, null, projection), actor, CancellationToken.None));
            Assert.Equal("claim_resource_mismatch", mismatch.Code);

            // Restore exact claim identity and replay: same release reservation completes cleanup.
            fixture.Storage.ExpectedReleaseClaimUid = null;
            var replayed = await fixture.Manager.CleanupAsync(
                new(2, null, projection), actor, CancellationToken.None);
            Assert.Equal("cleanup_complete", replayed.CleanupDisposition);
            Assert.Equal(2, fixture.Storage.ReleaseCalls);
            Assert.Equal(
                $"disposable-workspace-release:{projection.IntentId:N}",
                fixture.Storage.LastReleaseRequest!.IdempotencyKey);
        }
        finally
        {
            credential.Invalidate();
        }
    }

    [Fact]
    public async Task DisposableWorkspaceRealPlacementDelayedDisappearanceReplaysSameReservationToComplete()
    {
        var fixture = CreateFixture(
            database, maximumCapacityGiB: 1, runWorkspaceReclaimPolicy: WorkspaceVolumeReclaimPolicy.Delete);
        var credential = new SecretCredential(
            "first-start-token", DateTimeOffset.UtcNow.AddMinutes(2), TimeProvider.System);
        var actor = new RuntimeActorAuthorization(credential, fixture.Owner.TenantId);
        var bootstrapOperationId = Guid.NewGuid();
        try
        {
            var placement = await fixture.Manager.ProvisionAsync(
                new(1, fixture.Owner, null, bootstrapOperationId), actor, CancellationToken.None);
            fixture.Projects.Authorization = Authorization(
                fixture.Owner,
                false,
                ProjectAuthorizationPermission.CancelRun,
                ProjectAuthorizationPermission.ReadRunSelection);
            var projection = new RuntimeRunStartCleanupProjection(
                2,
                fixture.Owner.TenantId,
                fixture.Owner.ProjectId,
                fixture.Owner.RunId,
                fixture.Owner.SessionId,
                fixture.Owner.AcceptedSelectionHash,
                "cancelled",
                0,
                Guid.NewGuid(),
                1,
                fixture.Owner.ExecutionFence,
                bootstrapOperationId,
                placement.EnvironmentId,
                "cleanup_pending",
                JsonSerializer.SerializeToElement(new { placement }, JsonOptions))
            {
                TerminalFence = fixture.Owner.ExecutionFence + 1,
                ParentRootSessionId = fixture.Owner.SessionId
            };
            fixture.OwnerHandler.CleanupProjection = projection;

            // Delayed PVC/PV disappearance after Sandbox release throws a retryable failure without changing the receipt.
            fixture.Storage.FailReleaseOnce = true;
            var pending = await Assert.ThrowsAsync<EnvironmentLifecycleException>(() =>
                fixture.Manager.CleanupAsync(new(2, null, projection), actor, CancellationToken.None));
            Assert.Equal("environment_volume_cleanup_pending", pending.Code);
            Assert.Equal(1, fixture.Sandbox.ReleaseCalls);
            Assert.Equal(1, fixture.Storage.ReleaseCalls);

            // Replay uses the exact same release reservation and returns the unchanged complete receipt.
            var completed = await fixture.Manager.CleanupAsync(
                new(2, null, projection), actor, CancellationToken.None);
            Assert.Equal("released", completed.LeaseState);
            Assert.Equal("cleanup_complete", completed.CleanupDisposition);
            Assert.Equal(placement.SandboxResource, completed.SandboxResource);
            Assert.Equal(2, fixture.Storage.ReleaseCalls);
            Assert.Equal(
                $"disposable-workspace-release:{projection.IntentId:N}",
                fixture.Storage.LastReleaseRequest!.IdempotencyKey);
        }
        finally
        {
            credential.Invalidate();
        }
    }

    private sealed class StaticCanonicalPolicySourceReader(PlatformPolicySourceObservation observation)
        : IPlatformPolicySourceReader
    {
        public Task<PlatformPolicySourceReadResult> ReadAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new PlatformPolicySourceReadResult(observation, null));
    }

    private sealed class TamperableOwnerContextHandler(RuntimeOwnerContext initialOwner) : HttpMessageHandler
    {
        public RuntimeOwnerContext ReturnedOwner { get; set; } = initialOwner;

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                RequestMessage = request,
                Content = JsonContent.Create(ReturnedOwner, options: JsonOptions),
            };
            response.Headers.CacheControl = new() { NoStore = true, NoCache = true };
            return Task.FromResult(response);
        }
    }

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly JsonSerializerOptions RecoveryJsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };

    private static RuntimeAcceptedModelSelection AcceptedDirectByokSelection(SecretRef credential) =>
        RuntimeAcceptedModelSelection.Read(JsonSerializer.SerializeToElement(new
        {
            modelSelection = new
            {
                reference = "direct-provider",
                sourceMode = "byok",
                credentialReference = credential,
                reasoningEffort = "high",
            },
        }, JsonOptions));

    private static RuntimeAcceptedModelSelection AcceptedSlotBackedByokSelection(SecretRef credential)
    {
        var credentialIdentity = new ModelCredentialIdentity(
            Guid.Parse("33333333-3333-3333-3333-333333333333"),
            ModelProviderBindingScope.Platform,
            null,
            "slot-provider");
        var rateCardPin = new RuntimeRateCardPin(
            "card-slot-provider",
            "v1",
            new string('c', 64),
            new ManualRuntimeRateCardReadProvenance(
                "https://pricing.example/rate-card", new DateOnly(2026, 1, 1)));
        var providerBinding = new ModelProviderBindingRevision(
            ModelProviderBindingRevision.CurrentContractVersion,
            "slot-provider",
            ModelProviderBindingScope.Platform,
            null,
            "Slot provider",
            "openai",
            "https://provider.example",
            "deployment-1",
            "responses",
            null,
            ["high"],
            32768,
            1,
            credential.Version,
            rateCardPin.RateCardId,
            rateCardPin.RateCardVersion,
            new string('d', 64))
        {
            CredentialIdentity = credentialIdentity,
            CredentialReference = credential,
            RateCardPin = rateCardPin,
        };
        var pin = Agentweaver.AgentRuntime.RuntimeModelBindingsResolver.Pin(providerBinding, "high");
        return RuntimeAcceptedModelSelection.Read(JsonSerializer.SerializeToElement(new
        {
            modelSelection = new
            {
                reference = providerBinding.ProviderId,
                sourceMode = "byok",
                credentialReference = credential,
                credentialIdentity,
                reasoningEffort = "high",
                modelBindingPin = pin,
                providerBindingRevision = providerBinding,
            },
        }, JsonOptions));
    }

    private static Fixture CreateFixture(
        EnvironmentPostgresFixture database,
        long maximumCapacityGiB,
        AgentSandboxStartupBudgets? startupBudgets = null,
        int storageProvisioningTimeoutSeconds = 60,
        bool child = false,
        Func<RuntimeOwnerContext, RuntimeOwnerContext>? configureOwner = null,
        WorkspaceVolumeReclaimPolicy? runWorkspaceReclaimPolicy = null)
    {
        var id = Guid.NewGuid().ToString("N");
        var selectionBase = EnvironmentEgressManagerTests.Selection();
        var storageSelectionOptions = new AzureFilesCsiOptions(
            1, "storage-options-1", "agentweaver", "azure-files", 1,
            storageProvisioningTimeoutSeconds, 100);
        var sandboxOptions = new AgentSandboxOptions(
            AgentSandboxOptions.CurrentOptionsSchemaVersion,
            "sandbox-options-1",
            "agentweaver",
            AzureFilesCsiProviderMetadata.ProviderId,
            "ghcr.io/agentweaver/agenthost@sha256:" + new string('a', 64),
            "linux/amd64",
            1,
            "kata-vm",
            "kata-qemu",
            "500m",
            "512Mi",
            1,
            1,
            startupBudgets ?? new(30, 90, 30, 30, 30, 180));
        var selection = selectionBase with
        {
            ProjectId = "project-" + id,
            RunId = "run-" + id,
            Providers = selectionBase.Providers
                .Add(Exclusive(AgentSandboxProviderMetadata.CreateRegistration(sandboxOptions)))
                .Add(Exclusive(AzureFilesCsiProviderMetadata.CreateRegistration(storageSelectionOptions))),
            ProjectConfiguration = runWorkspaceReclaimPolicy is null
                ? null
                : new EffectiveProjectConfigurationSnapshot(runWorkspaceReclaimPolicy)
        };
        var timeProvider = new AdjustableTimeProvider(DateTimeOffset.UtcNow);
        var owner = new RuntimeOwnerContext(
            1,
            "https://identity.example",
            "actor-" + id,
            "tenant-" + id,
            selection.ProjectId,
            selection.RunId,
            "root-session-" + id,
            RuntimeActionContract.CoordinatorRootStepId,
            "platform-model",
            "first-turn",
            selection.ProjectRevision,
            selection.ProjectConfigurationRevision,
            selection.PlatformRuntimeRevision,
            selection.ContextRevision,
            new string('a', 64),
            1,
            0,
            1,
            1);
        if (child)
            owner = owner with
            {
                SessionId = "child-session-" + id,
                AgentId = "implementation-agent",
                LogicalTurnOrdinal = 1,
                WorkflowStepId = "implementation"
            };
        owner = configureOwner?.Invoke(owner) ?? owner with
        {
            ModelSourceMode = ModelSourceMode.HostedCopilot,
            ModelConnectionId = Guid.Parse("22222222-2222-2222-2222-222222222222"),
            ModelConnectionScope = ProjectAuthorityResourceType.Platform,
        };
        var projects = new ProjectsClient(
            Authorization(owner, true,
                ProjectAuthorizationPermission.ReadRunSelection,
                ProjectAuthorizationPermission.WriteProjects),
            selection);
        var store = database.CreateStore();
        var networkOptions = EnvironmentEgressManagerTests.Options();
        var network = new EnvironmentEgressManagerTests.FakeCiliumPolicyResourceStore();
        var egress = new EnvironmentEgressManager(
            projects,
            new CiliumEgressPolicyAdapter(network, networkOptions),
            networkOptions,
            store);
        var ownerHandler = new OwnerContextHandler(owner);
        var ownerHttp = new HttpClient(ownerHandler);
        var ownerContexts = new EnvironmentRuntimeOwnerContextClient(
            ownerHttp,
            new(new("https://orchestrator.test/"), new("https://broker.test/")));
        var lifecycle = new EnvironmentLifecycleManager(
            egress,
            new EnvironmentLifecycleProducer(store),
            runtimeOwnerContext: ownerContexts);
        var storage = new RecordingStorageProvider(storageSelectionOptions);
        var workspaceVolumes = new WorkspaceVolumeService(store, storage);
        var sandbox = new RecordingSandboxProvider(sandboxOptions);
        var auditStore = new EnvironmentEgressAuditStore(database.DataSource);
        sandbox.BeforeProvisionAsync = (owner, cancellationToken) =>
            AssertOwnerMappingAsync(database.DataSource, owner, cancellationToken);
        var kubernetesHttp = new HttpClient(new NoKubernetesRequestsHandler())
        {
            BaseAddress = new Uri("https://kubernetes.test/")
        };
        var kubernetes = new KubernetesAgentSandboxClient(kubernetesHttp, KubernetesTestCaCertificate.Primary);
        var runtimeHealth = new RuntimeHealthHandler();
        var runtimeHealthHttp = new HttpClient(runtimeHealth);
        var sandboxLeases = new EnvironmentSandboxLeaseStore(database.DataSource, timeProvider);
        var sandboxes = new EnvironmentSandboxManager(
            projects, store, sandboxLeases,
            sandbox, sandboxOptions, kubernetes, networkOptions, egress, timeProvider: timeProvider,
            egressAuditStore: auditStore,
            firstStartObserver: sandbox.DescribeStartupForTestAsync);
        var profiles = new EnvironmentRuntimeBootstrapProfileRegistry(
            [], "runtime-profile", new("https://orchestrator.test/"));
        var configuredStorageOptions = storageSelectionOptions with { MaximumCapacityGiB = maximumCapacityGiB };
        return new(
            owner,
            projects,
            store,
            network,
            storage,
            sandbox,
            ownerHandler,
            ownerHttp,
            ownerContexts,
            kubernetesHttp,
            runtimeHealthHttp,
            profiles,
            sandboxLeases,
            timeProvider,
            new(lifecycle, store, egress, workspaceVolumes, sandboxes, ownerContexts, profiles,
                configuredStorageOptions, new(runtimeHealthHttp), timeProvider),
            runtimeHealth,
            workspaceVolumes);
    }

    private static RuntimeRunStartCleanupProjection Projection(
        RuntimeOwnerContext owner,
        RuntimeRunStartPlacementReceipt receipt,
        Guid intentId,
        string disposition,
        JsonElement receiptLinks) =>
        new(
            1,
            owner.TenantId,
            owner.ProjectId,
            owner.RunId,
            owner.SessionId,
            owner.AcceptedSelectionHash,
            "cancelled",
            owner.ExecutionFence + 1,
            intentId,
            1,
            owner.ExecutionFence,
            Guid.Parse(receipt.SandboxIdempotencyKey[(receipt.SandboxIdempotencyKey.LastIndexOf(':') + 1)..]),
            receipt.EnvironmentId,
            disposition,
            receiptLinks);

    private static async Task AssertOwnerMappingAsync(
        NpgsqlDataSource dataSource,
        EnvironmentOwnerIdentity owner,
        CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand(
            """
            SELECT tenant_id, project_id, run_id, environment_id
            FROM environment.sandbox_owner_mappings
            WHERE owner_fingerprint = @fingerprint
            """);
        command.Parameters.AddWithValue("fingerprint", AgentSandboxProvider.GetOwnerFingerprint(owner));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        Assert.True(await reader.ReadAsync(cancellationToken));
        Assert.Equal(owner.TenantId, reader.GetString(0));
        Assert.Equal(owner.ProjectId, reader.GetString(1));
        Assert.Equal(owner.RunId, reader.GetString(2));
        Assert.Equal(owner.EnvironmentId, reader.GetString(3));
    }

    private static ProjectAuthorizationContextResponse Authorization(
        RuntimeOwnerContext owner,
        bool bound,
        params ProjectAuthorizationPermission[] permissions) =>
        new(
            ProjectAuthorizationContextContract.CurrentVersion,
            owner.ActorIssuer,
            owner.ActorId,
            owner.TenantId,
            1,
            bound ? owner.ProjectId : null,
            bound ? owner.RunId : null,
            [
                new(
                    ProjectAuthorityResourceType.Project,
                    owner.ProjectId,
                    permissions.Select(permission => new ProjectAuthorizationPermissionGrant(permission, 1))
                        .ToImmutableArray())
            ]);

    private static EffectiveProviderSelection Exclusive(ProviderRegistration registration)
    {
        var descriptor = registration.Descriptor;
        return new(
            ProviderCardinality.Exclusive,
            descriptor.Seam,
            [
                new(
                    descriptor.Seam,
                    descriptor.Id,
                    descriptor.AdapterVersion.ToString(),
                    registration.OptionsSchemaVersion,
                    registration.OptionsRevision,
                    descriptor.Hosting,
                    descriptor.AdvertisedCapabilities.ToImmutableArray(),
                    [])
            ]);
    }

    private sealed class Fixture(
        RuntimeOwnerContext owner,
        ProjectsClient projects,
        IEnvironmentLifecycleStore store,
        EnvironmentEgressManagerTests.FakeCiliumPolicyResourceStore network,
        RecordingStorageProvider storage,
        RecordingSandboxProvider sandbox,
        OwnerContextHandler ownerHandler,
        HttpClient ownerHttp,
        EnvironmentRuntimeOwnerContextClient ownerContexts,
        HttpClient kubernetesHttp,
        HttpClient runtimeHealthHttp,
        EnvironmentRuntimeBootstrapProfileRegistry profiles,
        EnvironmentSandboxLeaseStore leaseStore,
        AdjustableTimeProvider timeProvider,
        EnvironmentRuntimeRunStartManager manager,
        RuntimeHealthHandler health,
        WorkspaceVolumeService workspaceVolumes) : IDisposable
    {
        public RuntimeOwnerContext Owner { get; } = owner;
        public ProjectsClient Projects { get; } = projects;
        public IEnvironmentLifecycleStore Store { get; } = store;
        public EnvironmentEgressManagerTests.FakeCiliumPolicyResourceStore Network { get; } = network;
        public RecordingStorageProvider Storage { get; } = storage;
        public RecordingSandboxProvider Sandbox { get; } = sandbox;
        public OwnerContextHandler OwnerHandler { get; } = ownerHandler;
        public EnvironmentRuntimeOwnerContextClient OwnerContexts { get; } = ownerContexts;
        public EnvironmentRuntimeBootstrapProfileRegistry Profiles { get; } = profiles;
        public EnvironmentSandboxLeaseStore LeaseStore { get; } = leaseStore;
        public AdjustableTimeProvider TimeProvider { get; } = timeProvider;
        public EnvironmentRuntimeRunStartManager Manager { get; } = manager;
        public RuntimeHealthHandler Health { get; } = health;
        public WorkspaceVolumeService WorkspaceVolumes { get; } = workspaceVolumes;

        public void Dispose()
        {
            ownerHttp.Dispose();
            kubernetesHttp.Dispose();
            runtimeHealthHttp.Dispose();
        }
    }

    private sealed class ProjectsClient(
        ProjectAuthorizationContextResponse authorization,
        EffectiveNetworkPolicySelection selection) : IProjectsConfigClient
    {
        public ProjectAuthorizationContextResponse Authorization { get; set; } = authorization;

        public Task<ProjectAuthorizationContextResponse> GetAuthorizationContextAsync(
            CurrentCallerRequest caller,
            CancellationToken cancellationToken) =>
            Task.FromResult(Authorization);

        public Task<EffectiveNetworkPolicySelection> GetRunSelectionAsync(
            CurrentCallerRequest caller,
            string projectId,
            string runId,
            CancellationToken cancellationToken) =>
            Task.FromResult(selection);
    }

    private sealed class OwnerContextHandler(RuntimeOwnerContext owner) : HttpMessageHandler
    {
        public RuntimeOwnerContext ReturnedOwner { get; set; } = owner;
        public RuntimeRunStartCleanupProjection? CleanupProjection { get; set; }
        public bool DenyOwnerContext { get; set; }
        public Func<Task>? BeforeDenial { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var bearer = request.Headers.Authorization?.Parameter;
            var tenant = request.Headers.TryGetValues("X-Agentweaver-Tenant", out var tenants)
                ? tenants.SingleOrDefault()
                : null;
            if (DenyOwnerContext ||
                bearer is not ("first-start-token" or "cancel-replay-token" or "run-bound-retirement-token") ||
                tenant != ReturnedOwner.TenantId)
            {
                if (BeforeDenial is not null)
                    await BeforeDenial();
                var denied = new HttpResponseMessage(HttpStatusCode.Forbidden)
                {
                    RequestMessage = request,
                    Content = JsonContent.Create(new { code = "runtime_owner_denied" }, options: JsonOptions)
                };
                denied.Headers.CacheControl = new() { NoStore = true, NoCache = true };
                return denied;
            }
            if (request.RequestUri?.AbsolutePath.EndsWith(
                    "/runtime-owner-context", StringComparison.Ordinal) == true &&
                CleanupProjection is null)
                return Response(request, ReturnedOwner);
            if (CleanupProjection is not null)
                return Response(request, CleanupProjection);
            var missing = new HttpResponseMessage(HttpStatusCode.NotFound) { RequestMessage = request };
            missing.Headers.CacheControl = new() { NoStore = true, NoCache = true };
            return missing;
        }

        private static HttpResponseMessage Response(HttpRequestMessage request, object value)
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                RequestMessage = request,
                Content = JsonContent.Create(value, options: JsonOptions)
            };
            response.Headers.CacheControl = new() { NoStore = true, NoCache = true };
            return response;
        }
    }

    private sealed class RecordingStorageProvider(AzureFilesCsiOptions options) : IWorkspaceVolumeProvider
    {
        public int ProvisionCalls { get; private set; }
        public int InspectCalls { get; private set; }
        public int ReleaseCalls { get; private set; }
        public WorkspaceVolumeProvisionRequest? LastRequest { get; private set; }
        public WorkspaceVolumeReleaseRequest? LastReleaseRequest { get; private set; }
        public WorkspaceVolumeResource? LastProvisioned { get; set; }
        public WorkspaceVolumeResource? InspectedResource { get; set; }
        public Exception? ProvisionException { get; set; }
        public Exception? InspectException { get; set; }
        public Exception? ReleaseException { get; set; }
        public bool FailReleaseOnce { get; set; }
        public string? ExpectedReleaseClaimUid { get; set; }
        public Action? OnAfterProvision { get; set; }
        public string Contents { get; set; } = "";

        public Task<WorkspaceVolumeResource> ProvisionAsync(
            WorkspaceVolumeProvisionRequest request,
            CancellationToken cancellationToken = default)
        {
            ProvisionCalls++;
            LastRequest = request;
            if (ProvisionException is not null)
                throw ProvisionException;
            Contents = "empty";
            var resource = new ProviderResourceRef(
                ProviderSeam.Storage,
                AzureFilesCsiProviderMetadata.ProviderId,
                "workspace-claim-" + Guid.NewGuid().ToString("N"),
                request.ResourceGeneration);
            var binding = new WorkspaceVolumeProviderBindingSnapshot(
                resource.ProviderId,
                "1.0.0",
                options.OptionsSchemaVersion,
                options.OptionsRevision,
                JsonSerializer.SerializeToElement(options, JsonOptions),
                JsonSerializer.SerializeToElement(new
                {
                    @namespace = options.Namespace,
                    claimName = resource.ResourceId,
                    claimUid = "claim-uid",
                    clusterIdentity = "6b333f2199e82077ee02ceffd63b1a2e6ff8becf905f3aa56167a853c36aea75"
                }, JsonOptions));
            var provisioned = new WorkspaceVolumeResource(
                resource,
                ImmutableHashSet.Create(
                    StringComparer.Ordinal,
                    WorkspaceVolumeCapabilities.ReadWriteMany,
                    WorkspaceVolumeCapabilities.ReadOnlyMount),
                binding);
            LastProvisioned = provisioned;
            OnAfterProvision?.Invoke();
            return Task.FromResult(provisioned);
        }

        public Task<WorkspaceVolumeResource?> TryInspectProvisionedAsync(
            WorkspaceVolumeProvisionRequest request,
            CancellationToken cancellationToken = default)
        {
            InspectCalls++;
            if (InspectException is not null)
                throw InspectException;
            return Task.FromResult(InspectedResource);
        }

        public Task<WorkspaceVolumeReleaseReceipt> ReleaseAsync(
            WorkspaceVolumeReleaseRequest request,
            CancellationToken cancellationToken = default)
        {
            ReleaseCalls++;
            LastReleaseRequest = request;
            if (ExpectedReleaseClaimUid is not null &&
                request.Resource.ResourceId != ExpectedReleaseClaimUid)
                throw new AzureFilesCsiException(
                    "claim_resource_mismatch",
                    "The Azure Files claim UID differs from the pinned generation descriptor.");
            if (FailReleaseOnce)
            {
                FailReleaseOnce = false;
                throw new AzureFilesCsiException(
                    "claim_release_unconfirmed",
                    "The Azure Files claim still exists after the UID-guarded delete request.");
            }
            if (ReleaseException is not null)
                throw ReleaseException;
            Contents = "";
            return Task.FromResult(new WorkspaceVolumeReleaseReceipt(
                request.Resource,
                request.IdempotencyKey,
                request.ReclaimPolicy == WorkspaceVolumeReclaimPolicy.Delete
                    ? WorkspaceVolumeReleaseDisposition.Released
                    : WorkspaceVolumeReleaseDisposition.Retained));
        }
    }

    private sealed class AdjustableTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        private DateTimeOffset _utcNow = utcNow;
        public override DateTimeOffset GetUtcNow() => _utcNow;
        public void Advance(TimeSpan amount) => _utcNow += amount;
    }

    private sealed class RecordingSandboxProvider(AgentSandboxOptions options) : ISandboxProvider
    {
        private SandboxProvisionedResource? _resource;

        public AgentSandboxOptions Options => options;
        public SandboxProvisionedResource? ProvisionedResource => _resource;
        public int DescribeCalls { get; private set; }
        public int GenericDescribeCalls { get; private set; }
        public int PendingDescribeCount { get; set; }
        public int ChangePodOnDescribe { get; set; }
        public int EndpointIdentityVersion { get; set; }
        public int ReobserveOnDescribe { get; set; }
        public Func<SandboxDescribeRequest, int, (SandboxObservation Observation, string? SandboxUid, string? PodUid, bool Reobserve)?>? CustomFirstStartDescribe { get; set; }
        public Action<int, CancellationToken>? CancelOnDescribe { get; set; }
        public int ProvisionCalls { get; private set; }
        public int ListOwnedCalls { get; private set; }
        public int ReleaseCalls { get; private set; }
        public int ReleasePartialCalls { get; private set; }
        public bool LoseNextProvisionResponse { get; set; }
        public Action? AfterProvision { get; set; }
        public Func<EnvironmentOwnerIdentity, CancellationToken, Task>? BeforeProvisionAsync { get; set; }
        public ProviderResourceRef? LastReleasedResource { get; private set; }
        public SandboxProvisionRequest? LastRequest { get; private set; }

        public async Task<SandboxProvisionedResource> ProvisionAsync(
            SandboxProvisionRequest request,
            CancellationToken cancellationToken = default)
        {
            if (BeforeProvisionAsync is not null)
                await BeforeProvisionAsync(request.Fence.Owner, cancellationToken);
            ProvisionCalls++;
            LastRequest = request;
            _resource = new(
                request.Workspace.Negotiation.SandboxResource,
                new(Guid.NewGuid()),
                new("runtime-start-placement"),
                request.Candidate.AdvertisedCapabilities.ToImmutableHashSet(StringComparer.Ordinal),
                [],
                new(
                    request.Candidate.ProviderId,
                    request.Candidate.AdapterVersion.ToString(),
                    request.Candidate.OptionsSchemaVersion,
                    request.Candidate.OptionsRevision,
                    JsonSerializer.SerializeToElement(options, JsonOptions),
                    JsonSerializer.SerializeToElement(new { }, JsonOptions)));
            if (LoseNextProvisionResponse)
            {
                LoseNextProvisionResponse = false;
                throw new SandboxProviderException(
                    "provider_response_lost",
                    "The provision result was not received.",
                    effectMayHaveApplied: true);
            }

            AfterProvision?.Invoke();
            return _resource;
        }

        public Task<SandboxObservation> DescribeAsync(
            SandboxDescribeRequest request,
            CancellationToken cancellationToken = default)
        {
            GenericDescribeCalls++;
            DescribeCalls++;
            CancelOnDescribe?.Invoke(DescribeCalls, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            var changed = ChangePodOnDescribe == DescribeCalls ? "changed-" : "";
            if (DescribeCalls <= PendingDescribeCount)
            {
                var observedAt = DateTimeOffset.UtcNow;
                return Task.FromResult(new SandboxObservation(
                    request.Resource,
                    SandboxObservedState.Pending,
                    request.FencingGeneration,
                    VmIsolationVerified: true,
                    WorkspaceAttachmentVerified: true,
                    VerifiedNetworkGeneration: null,
                    StartupPhases: DescribeCalls == 1
                        ? []
                        : [new(SandboxStartupPhase.Scheduled, 1, observedAt)],
                    ProvisionOperationId: LastRequest!.OperationId,
                    ProvisionedResource: _resource)
                {
                    PodObservation = DescribeCalls > 1
                        ? PendingPodObservation(request, LastRequest.OperationId, changed + "pod-uid")
                        : null
                });
            }

            var readyAt = DateTimeOffset.UtcNow;
            return Task.FromResult(new SandboxObservation(
                request.Resource,
                SandboxObservedState.Ready,
                request.FencingGeneration,
                true,
                true,
                1,
                [
                    new(SandboxStartupPhase.Scheduled, 1, readyAt),
                    new(
                        SandboxStartupPhase.ImageReady,
                        1,
                        readyAt,
                        options.ContainerImage[(options.ContainerImage.LastIndexOf('@') + 1)..],
                        options.ContainerImageCompressedPullBytes),
                    new(SandboxStartupPhase.Started, 1, readyAt),
                    new(SandboxStartupPhase.Configured, 1, readyAt),
                    new(SandboxStartupPhase.Ready, 1, readyAt)
                ],
                ProvisionOperationId: LastRequest!.OperationId,
                ProvisionedResource: _resource)
            {
                RuntimeEndpoint = new(
                    new Uri("https://agenthost.namespace.svc.cluster.local:8443/"),
                    "10.0.0.10",
                    changed + "pod-uid",
                    "service-uid-" + EndpointIdentityVersion)
                {
                    ReceiverConfigureEndpoint = new Uri(
                        "https://agenthost.namespace.svc.cluster.local:8443/runtime/v1/configure")
                },
                PodObservation = PendingPodObservation(
                    request, LastRequest.OperationId, changed + "pod-uid", "Running")
            });
        }

        public async Task<(
            SandboxObservation Observation,
            string? SandboxUid,
            string? PodUid,
            bool Reobserve)> DescribeStartupForTestAsync(
                SandboxDescribeRequest request,
                CancellationToken cancellationToken)
        {
            if (CustomFirstStartDescribe is not null)
            {
                DescribeCalls++;
                CancelOnDescribe?.Invoke(DescribeCalls, cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                if (CustomFirstStartDescribe(request, DescribeCalls) is { } custom)
                    return custom;
                DescribeCalls--;
            }
            var observation = await DescribeAsync(request, cancellationToken).ConfigureAwait(false);
            var reobserve = DescribeCalls == ReobserveOnDescribe;
            return (
                reobserve ? observation with { RuntimeEndpoint = null } : observation,
                observation.PodObservation?.SandboxUid,
                observation.PodObservation?.PodUid,
                reobserve);
        }

        public static SandboxPodObservation CreatePodObservation(
            SandboxDescribeRequest request,
            Guid operationId,
            string podUid,
            DateTimeOffset observedAt,
            string phase = "Pending",
            string sandboxUid = "sandbox-uid",
            bool includeWorkspaceAttachment = true,
            bool isolationConfigurationVerified = true) =>
            new(
                1,
                observedAt,
                request.Fence,
                request.Resource,
                request.FencingGeneration,
                operationId,
                new string('a', 64),
                "agentweaver",
                request.Resource.ResourceId,
                sandboxUid,
                "pod",
                podUid,
                "1",
                1,
                phase,
                includeWorkspaceAttachment
                    ? new SandboxPodWorkspaceAttachment(
                        "agentweaver",
                        "workspace-claim",
                        "workspace-claim-uid",
                        "/workspace",
                        ReadOnly: false)
                    : null,
                isolationConfigurationVerified);

        private static SandboxPodObservation PendingPodObservation(
            SandboxDescribeRequest request,
            Guid operationId,
            string podUid,
            string phase = "Pending") =>
            CreatePodObservation(request, operationId, podUid, DateTimeOffset.UtcNow, phase);

        public Task<IReadOnlyList<SandboxObservation>> ListOwnedAsync(
            SandboxListOwnedRequest request,
            CancellationToken cancellationToken = default)
        {
            ListOwnedCalls++;
            if (_resource is null || LastRequest is null ||
                LastRequest.Fence != request.Fence ||
                LastRequest.OperationId == Guid.Empty ||
                LastRequest.FencingGeneration < request.MinimumFencingGeneration)
                return Task.FromResult<IReadOnlyList<SandboxObservation>>([]);
            var observedAt = DateTimeOffset.UtcNow;
            IReadOnlyList<SandboxObservation> observations =
            [
                new(
                    _resource.Resource,
                    SandboxObservedState.Ready,
                    LastRequest.FencingGeneration,
                    VmIsolationVerified: true,
                    WorkspaceAttachmentVerified: true,
                    VerifiedNetworkGeneration: 1,
                    [
                        new(SandboxStartupPhase.Scheduled, 1, observedAt),
                        new(SandboxStartupPhase.Configured, 1, observedAt),
                        new(SandboxStartupPhase.Ready, 1, observedAt)
                    ],
                    ProvisionOperationId: LastRequest.OperationId,
                    ProvisionedResource: _resource)
            ];
            return Task.FromResult(observations);
        }

        public Task<SandboxReleaseReceipt> ReleaseAsync(
            SandboxReleaseRequest request,
            CancellationToken cancellationToken = default)
        {
            ReleaseCalls++;
            LastReleasedResource = request.Resource;
            return Task.FromResult(new SandboxReleaseReceipt(
                request.Resource, request.IdempotencyKey, SandboxReleaseDisposition.Released));
        }

        public Task<SandboxPartialReleaseReceipt> ReleasePartialAsync(
            SandboxPartialReleaseRequest request,
            CancellationToken cancellationToken = default)
        {
            ReleasePartialCalls++;
            throw new NotSupportedException();
        }
    }

    private sealed class NoKubernetesRequestsHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) =>
            throw new InvalidOperationException("The startup placement test must not call the Kubernetes API.");
    }

    private sealed class RuntimeHealthHandler : HttpMessageHandler
    {
        public int Calls { get; private set; }
        public bool FailConnectionRefusedOnce { get; set; }
        public HttpStatusCode StatusCode { get; set; } = HttpStatusCode.OK;
        public Action? OnRequest { get; set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Calls++;
            OnRequest?.Invoke();
            if (FailConnectionRefusedOnce)
            {
                FailConnectionRefusedOnce = false;
                throw new HttpRequestException(
                    "Connection refused.",
                    new System.Net.Sockets.SocketException((int)System.Net.Sockets.SocketError.ConnectionRefused));
            }
            var response = new HttpResponseMessage(StatusCode)
            {
                RequestMessage = request,
                Content = new StringContent("""{"status":"live"}""", System.Text.Encoding.UTF8, "application/json")
            };
            response.Headers.CacheControl = new() { NoStore = true };
            return Task.FromResult(response);
        }
    }

    private sealed class RuntimeRunStartTestAuthenticationHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var principal = new ClaimsPrincipal(new ClaimsIdentity("test"));
            var properties = new AuthenticationProperties { ExpiresUtc = DateTimeOffset.UtcNow.AddMinutes(2) };
            return Task.FromResult(AuthenticateResult.Success(
                new AuthenticationTicket(principal, properties, Scheme.Name)));
        }
    }
}
