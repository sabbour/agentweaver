using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Agentweaver.Abstractions;
using Agentweaver.Identity;
using Xunit;

namespace Agentweaver.Identity.Broker.Tests;

public sealed class RuntimeOwnerHttpTransportTests
{
    [Fact]
    public void CheckpointRecoveryOperationSurvivesBootstrapRequestSerialization()
    {
        var operationId = Guid.NewGuid();
        var material = new SessionMaterialWriteRequest(
            1, Guid.NewGuid(), Guid.NewGuid(), 1, 2, SessionMaterialKind.RuntimeConfiguration,
            "{}"u8.ToArray(), SdkVersion: "1.0.0", ModelId: "model")
        {
            CheckpointRecoveryOperationId = operationId
        };
        var preflight = new RuntimeUsageCostPreflightRequest
        {
            CheckpointRecoveryOperationId = operationId
        };
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);

        SessionMaterialValidation.Validate(material);

        Assert.Equal(operationId, JsonSerializer.SerializeToElement(material, options)
            .GetProperty("checkpointRecoveryOperationId").GetGuid());
        Assert.Equal(operationId, JsonSerializer.SerializeToElement(preflight, options)
            .GetProperty("checkpointRecoveryOperationId").GetGuid());
        Assert.Throws<ArgumentException>(() => SessionMaterialValidation.Validate(
            material with { CheckpointRecoveryOperationId = Guid.Empty }));
    }

    [Fact]
    public async Task StrictProjectsOwnerSummaryProofAcceptsEffectiveRoleScopes()
    {
        var payload = new
        {
            projectId = "project-1",
            name = "Project one",
            state = "active",
            revision = 1,
            configurationRevision = 1,
            createdAt = DateTimeOffset.Parse("2026-01-01T00:00:00Z"),
            updatedAt = DateTimeOffset.Parse("2026-01-01T00:00:00Z"),
            effectiveRoles = new[]
            {
                new { resourceType = "project", resourceId = "project-1", role = "owner" }
            }
        };
        var handler = new RecordingHandler(request => Task.FromResult(Response(request, payload)));
        using var client = new HttpClient(handler);

        var summary = await RuntimeOwnerHttpTransport.SendAsync<ProjectSummaryProof>(
            client,
            new Uri("https://projects.test/"),
            "/api/projects/project-1",
            new(new SecretCredential("actor", DateTimeOffset.UtcNow.AddMinutes(1)), "tenant-1"),
            null,
            default);

        Assert.Equal("project-1", summary.ProjectId);
        Assert.Equal("active", summary.State);
        var role = Assert.Single(summary.EffectiveRoles!);
        Assert.Equal("project", role.ResourceType);
        Assert.Equal("project-1", role.ResourceId);
        Assert.Equal("owner", role.Role);
    }

    [Theory]
    [InlineData("runtime_delivery_pending", "runtime_delivery_pending")]
    [InlineData("runtime_delivery_failed", "runtime_delivery_failed")]
    [InlineData("arbitrary_owner_error", "runtime_owner_denied")]
    public async Task RunStartTransportPreservesOnlyAllowlistedBrokerFailures(
        string errorCode,
        string expectedCode)
    {
        var handler = new RecordingHandler(request =>
        {
            var response = Response(request, new { error = errorCode });
            response.StatusCode = HttpStatusCode.Forbidden;
            return Task.FromResult(response);
        });
        using var client = new HttpClient(handler);

        var failure = await Assert.ThrowsAsync<RuntimeAuthorizationException>(() =>
            RuntimeOwnerHttpTransport.SendRuntimeRunStartAsync<RuntimeBootstrapDeliveryReceipt>(
                client,
                new Uri("https://broker.test/"),
                "/internal/runtime/bootstrap/request",
                new(new SecretCredential("actor", DateTimeOffset.UtcNow.AddMinutes(1)), null),
                new RuntimeBootstrapRequest(Guid.NewGuid(), Guid.NewGuid(), new string('a', 64)),
                default));

        Assert.Equal(expectedCode, failure.Code);
        Assert.Single(handler.Requests);
    }

    [Theory]
    [InlineData("runtime_operation_conflict")]
    [InlineData("runtime_activation_owner_unavailable")]
    [InlineData("runtime_owner_unavailable")]
    [InlineData("runtime_owner_timeout")]
    public async Task RunStartTransportPreservesExplicitCheckpointActivationFailures(string failureCode)
    {
        var handler = new RecordingHandler(request =>
        {
            var response = Response(request, new { code = failureCode });
            response.StatusCode = failureCode.Contains("unavailable", StringComparison.Ordinal) ||
                failureCode.Contains("timeout", StringComparison.Ordinal)
                ? HttpStatusCode.ServiceUnavailable
                : HttpStatusCode.Conflict;
            return Task.FromResult(response);
        });
        using var client = new HttpClient(handler);

        var failure = await Assert.ThrowsAsync<RuntimeAuthorizationException>(() =>
            RuntimeOwnerHttpTransport.SendRuntimeRunStartAsync<RuntimeHostReadinessReceipt>(
                client,
                new Uri("https://environment.test/"),
                "/internal/runtime/v1/activate",
                new(new SecretCredential("actor", DateTimeOffset.UtcNow.AddMinutes(1)), null),
                new RuntimeHostConfigureRequest(
                    1,
                    new RuntimeRegistration(
                        Guid.NewGuid(), 1,
                        new RuntimeBinding(
                            "issuer", "actor", "tenant", "project", "run", "session", "agent", "turn",
                            1, 1, 1, "context", new string('a', 64), 1, "environment", "placement", 1,
                            "profile", new Uri("https://runtime.test/"), new Uri("https://runtime.test/")),
                        RuntimeRegistrationState.Active, DateTimeOffset.UtcNow.AddMinutes(1)),
                        Guid.NewGuid(), Guid.NewGuid(), JsonSerializer.SerializeToElement(new { }))
                {
                    CheckpointRecoveryOperationId = Guid.NewGuid()
                },
                default,
                new HashSet<string>(StringComparer.Ordinal)
                {
                        "runtime_operation_conflict",
                        "runtime_activation_owner_unavailable",
                        "runtime_owner_unavailable",
                        "runtime_owner_timeout"
                }));

        Assert.Equal(failureCode, failure.Code);
    }

    [Theory]
    [InlineData("absent")]
    [InlineData("malformed")]
    [InlineData("unapproved")]
    public async Task BoundedTransportPreservesPlainActivationServiceUnavailableWithoutReadingTheBody(
        string bodyKind)
    {
        var handler = new RecordingHandler(request =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
            {
                RequestMessage = request,
                Content = bodyKind switch
                {
                    "absent" => new ByteArrayContent([]),
                    "malformed" => new StringContent("{", Encoding.UTF8, "application/json"),
                    _ => JsonContent.Create(
                        new { code = "arbitrary_host_detail", detail = "secret" })
                }
            };
            response.Headers.CacheControl = new() { NoStore = true };
            return Task.FromResult(response);
        });
        using var client = new HttpClient(handler);

        var failure = await Assert.ThrowsAnyAsync<HttpRequestException>(() =>
            RuntimeOwnerHttpTransport.SendBoundedAsync<RuntimeHostReadinessReceipt>(
                client,
                new Uri("https://runtime.test/"),
                "/runtime/v1/configure/activate",
                new(new SecretCredential("actor", DateTimeOffset.UtcNow.AddMinutes(1)), null),
                new RuntimeBootstrapRequest(Guid.NewGuid(), Guid.NewGuid(), new string('a', 64)),
                4096,
                false,
                default,
                sandboxEndpoint: null,
                allowedFailureCodes: null,
                preserveServiceUnavailable: true));

        Assert.True(RuntimeOwnerHttpTransport.IsPreservedServiceUnavailable(failure));
        Assert.Single(handler.Requests);
    }

    [Theory]
    [InlineData("absent")]
    [InlineData("malformed")]
    [InlineData("unapproved")]
    public async Task LegacyTransportPreservesPlainActivationServiceUnavailableWithoutReadingTheBody(
        string bodyKind)
    {
        var handler = new RecordingHandler(request =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
            {
                RequestMessage = request,
                Content = bodyKind switch
                {
                    "absent" => new ByteArrayContent([]),
                    "malformed" => new StringContent("{", Encoding.UTF8, "application/json"),
                    _ => JsonContent.Create(
                        new { code = "arbitrary_host_detail", detail = "secret" })
                }
            };
            return Task.FromResult(response);
        });
        using var client = new HttpClient(handler);

        var failure = await Assert.ThrowsAnyAsync<HttpRequestException>(() =>
            RuntimeOwnerHttpTransport.SendAsync<RuntimeHostReadinessReceipt>(
                client,
                new Uri("https://runtime.test/"),
                "/runtime/v1/configure/activate",
                new(new SecretCredential("actor", DateTimeOffset.UtcNow.AddMinutes(1)), null),
                new RuntimeBootstrapRequest(Guid.NewGuid(), Guid.NewGuid(), new string('a', 64)),
                default,
                allowedFailureCodes: null,
                preserveServiceUnavailable: true));

        Assert.True(RuntimeOwnerHttpTransport.IsPreservedServiceUnavailable(failure));
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task BoundedTransportDoesNotMarkThrownNetworkServiceUnavailableAsHostResponse()
    {
        using var client = new HttpClient(new RecordingHandler(_ =>
            throw new HttpRequestException(
                "Network failure.",
                null,
                HttpStatusCode.ServiceUnavailable)));

        var failure = await Assert.ThrowsAsync<HttpRequestException>(() =>
            RuntimeOwnerHttpTransport.SendBoundedAsync<RuntimeHostReadinessReceipt>(
                client,
                new Uri("https://runtime.test/"),
                "/runtime/v1/configure/activate",
                new(new SecretCredential("actor", DateTimeOffset.UtcNow.AddMinutes(1)), null),
                new RuntimeBootstrapRequest(Guid.NewGuid(), Guid.NewGuid(), new string('a', 64)),
                4096,
                false,
                default,
                sandboxEndpoint: null,
                allowedFailureCodes: null,
                preserveServiceUnavailable: true));

        Assert.Equal(HttpStatusCode.ServiceUnavailable, failure.StatusCode);
        Assert.False(RuntimeOwnerHttpTransport.IsPreservedServiceUnavailable(failure));
    }

    [Fact]
    public async Task BoundedTransportPreservesOnlyExplicitlyAllowedHostFailures()
    {
        var handler = new RecordingHandler(request =>
        {
            var response = Response(request, new { code = "runtime_configuration_conflict" });
            response.StatusCode = HttpStatusCode.Forbidden;
            return Task.FromResult(response);
        });
        using var client = new HttpClient(handler);

        var failure = await Assert.ThrowsAsync<RuntimeAuthorizationException>(() =>
            RuntimeOwnerHttpTransport.SendBoundedAsync<RuntimeBootstrapDeliveryReceipt>(
                client,
                new Uri("https://runtime.test/"),
                "/runtime/v1/configure/activate",
                new(new SecretCredential("actor", DateTimeOffset.UtcNow.AddMinutes(1)), null),
                new RuntimeBootstrapRequest(Guid.NewGuid(), Guid.NewGuid(), new string('a', 64)),
                4096,
                false,
                default,
                sandboxEndpoint: null,
                allowedFailureCodes: new HashSet<string>(StringComparer.Ordinal)
                {
                    "runtime_configuration_conflict"
                }));

        Assert.Equal("runtime_configuration_conflict", failure.Code);
    }

    [Fact]
    public async Task PendingVerifierForwardsOnlyTheProtectedActorAndExactTransientProof()
    {
        var expires = DateTimeOffset.UtcNow.AddMinutes(1);
        var grant = Guid.NewGuid();
        var runtime = Guid.NewGuid();
        var operation = Guid.NewGuid();
        var recoveryOperation = Guid.NewGuid();
        var nonce = new string('a', 64);
        var actor = new RuntimeActorAuthorization(
            new SecretCredential("protected-actor-token", expires), "tenant");
        var audience = new Uri("https://runtime.test/configure");
        var receipt = new RuntimeGrantReceipt(
            grant, runtime, 1, 1, "https://broker.test/", RuntimeCredentialPurpose.Configure,
            audience, RuntimeCredentialState.Active, new string('b', 64), expires, DateTimeOffset.UtcNow);
        var handler = new RecordingHandler(async request =>
        {
            Assert.Equal(new Uri("https://broker.test/internal/runtime/bootstrap/verify-pending"), request.RequestUri);
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("protected-actor-token", request.Headers.Authorization?.Parameter);
            Assert.Equal("tenant", Assert.Single(request.Headers.GetValues("X-Agentweaver-Tenant")));
            var content = request.Content ?? throw new InvalidOperationException("The pending proof body is missing.");
            var body = await content.ReadFromJsonAsync<PendingBootstrapVerificationRequest>();
            Assert.NotNull(body);
            Assert.Equal(nonce, body.CredentialValue);
            Assert.Equal(operation, body.DeliveryOperationId);
            Assert.Equal(recoveryOperation, body.CheckpointRecoveryOperationId);
            Assert.DoesNotContain(nonce, body.ToString());
            var json = await content.ReadAsStringAsync();
            Assert.DoesNotContain("protected-actor-token", json);
            Assert.DoesNotContain("purpose", json);
            return Response(request, receipt);
        });
        using var client = new HttpClient(handler);
        var verifier = new RuntimePendingBootstrapHttpClient(client, new Uri("https://broker.test/"), actor);
        Assert.Equal(receipt, await verifier.VerifyPendingBootstrapDeliveryAsync(
            new RuntimeCredentialProof(grant, runtime, 1, RuntimeCredentialPurpose.Configure,
                audience, receipt.ConfigurationHash, new SecretCredential(nonce, expires))
            {
                CheckpointRecoveryOperationId = recoveryOperation
            },
            operation, default));
        Assert.Single(handler.Requests);
    }

    [Theory]
    [InlineData("redirect")]
    [InlineData("foreign-response")]
    [InlineData("cacheable")]
    [InlineData("denied")]
    [InlineData("unknown-field")]
    public async Task FixedOwnerTransportRejectsRedirectsCachingDenialAndMalformedResponses(string failure)
    {
        var handler = new RecordingHandler(request =>
        {
            var response = Response(request, new RuntimeBootstrapRequest(
                Guid.NewGuid(), Guid.NewGuid(), new string('a', 64)));
            if (failure == "redirect")
            {
                response.StatusCode = HttpStatusCode.TemporaryRedirect;
                response.Headers.Location = new Uri("https://foreign.test/");
            }
            if (failure == "foreign-response")
                response.RequestMessage = new HttpRequestMessage(HttpMethod.Post, "https://foreign.test/");
            if (failure == "cacheable")
                response.Headers.CacheControl = null;
            if (failure == "denied")
                response.StatusCode = HttpStatusCode.Forbidden;
            if (failure == "unknown-field")
                response.Content = new StringContent("""{"runtimeInstanceId":null,"callerTrusted":true}""");
            return Task.FromResult(response);
        });
        using var client = new HttpClient(handler);
        await Assert.ThrowsAsync<RuntimeAuthorizationException>(() =>
            RuntimeOwnerHttpTransport.SendAsync<RuntimeBootstrapRequest>(
                client, new Uri("https://broker.test/"), "/internal/runtime/bootstrap/request",
                new RuntimeActorAuthorization(
                    new SecretCredential("actor", DateTimeOffset.UtcNow.AddMinutes(1)), null),
                new RuntimeBootstrapRequest(Guid.NewGuid(), Guid.NewGuid(), new string('a', 64)), default));
        Assert.Single(handler.Requests);
    }

    [Theory]
    [InlineData("http://broker.test/")]
    [InlineData("https://user@broker.test/")]
    [InlineData("https://broker.test/?target=foreign")]
    [InlineData("https://broker.test/path")]
    public void OwnerAddressCannotSelectAnArbitraryDeliveryTarget(string address)
    {
        Assert.Throws<RuntimeAuthorizationException>(() =>
            RuntimeOwnerHttpTransport.RequireOwnerAddress(new Uri(address)));
        using var handler = RuntimeOwnerHttpTransport.CreateHandler();
        Assert.False(handler.AllowAutoRedirect);
    }

    [Fact]
    public async Task BoundedRequestCarriesTheExactValidatedSandboxEndpoint()
    {
        var configureEndpoint =
            new Uri("https://runtime-receiver.project.test:8443/runtime/v1/configure");
        var endpoint = new SandboxRuntimeHttpsEndpoint(
            new Uri("https://runtime.project.test:8443/"), "10.42.1.8", "pod-uid", "service-uid")
        {
            ReceiverConfigureEndpoint = configureEndpoint
        }.Validate();
        var receiverOwner = new Uri(configureEndpoint.GetLeftPart(UriPartial.Authority) + "/");
        var expected = new RuntimeBootstrapRequest(Guid.NewGuid(), Guid.NewGuid(), new string('a', 64));
        var handler = new RecordingHandler(request =>
        {
            Assert.Equal(
                new Uri(receiverOwner, "/internal/runtime/bootstrap/configure"),
                request.RequestUri);
            Assert.True(request.Options.TryGetValue(
                new HttpRequestOptionsKey<SandboxRuntimeHttpsEndpoint>("Agentweaver.SandboxRuntimeEndpoint"),
                out var actualEndpoint));
            Assert.Equal(endpoint, actualEndpoint);
            Assert.Equal(endpoint.PodAddress, actualEndpoint.PodAddress);
            return Task.FromResult(Response(request, expected));
        });
        using var client = new HttpClient(handler);

        var result = await RuntimeOwnerHttpTransport.SendBoundedAsync<RuntimeBootstrapRequest>(
            client,
            receiverOwner,
            "/internal/runtime/bootstrap/configure",
            new(new SecretCredential("actor", DateTimeOffset.UtcNow.AddMinutes(1)), null),
            expected,
            1024,
            false,
            default,
            endpoint);

        Assert.Equal(expected, result);
        Assert.Single(handler.Requests);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("owned-service")]
    [InlineData("foreign-owner")]
    [InlineData("invalid-receiver")]
    public async Task BoundedSandboxRequestRejectsMissingOrMismatchedReceiverBeforeHandler(string fault)
    {
        var configureEndpoint = new Uri("https://runtime-receiver.project.test:8443/runtime/v1/configure");
        var baseEndpoint = new SandboxRuntimeHttpsEndpoint(
            new Uri("https://runtime.project.test:8443/"), "10.42.1.8", "pod-uid", "service-uid");
        var endpoint = fault switch
        {
            "missing" => baseEndpoint,
            "invalid-receiver" => baseEndpoint with
            {
                ReceiverConfigureEndpoint = new Uri("https://runtime-receiver.project.test:8443/not-configure")
            },
            _ => baseEndpoint with { ReceiverConfigureEndpoint = configureEndpoint }
        };
        var owner = fault switch
        {
            "foreign-owner" => new Uri("https://foreign.test/"),
            "owned-service" or "missing" => baseEndpoint.Address,
            _ => new Uri(configureEndpoint.GetLeftPart(UriPartial.Authority) + "/")
        };
        var handler = new RecordingHandler(request =>
            Task.FromResult(Response(request,
                new RuntimeBootstrapRequest(Guid.NewGuid(), Guid.NewGuid(), new string('a', 64)))));
        using var client = new HttpClient(handler);

        var failure = await Assert.ThrowsAsync<RuntimeAuthorizationException>(() =>
            RuntimeOwnerHttpTransport.SendBoundedAsync<RuntimeBootstrapRequest>(
                client, owner, "/internal/runtime/bootstrap/configure",
                new(new SecretCredential("actor", DateTimeOffset.UtcNow.AddMinutes(1)), null),
                new RuntimeBootstrapRequest(Guid.NewGuid(), Guid.NewGuid(), new string('a', 64)),
                1024, false, default, endpoint));

        Assert.Equal("runtime_sandbox_endpoint_invalid", failure.Code);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task RegistrationClientAcceptsTheOrchestratorCanonicalStringEnumContract()
    {
        var registration = new RuntimeRegistration(Guid.NewGuid(), 1,
            new RuntimeBinding("https://broker.test/", Guid.NewGuid().ToString("D"), "tenant", "project", "run",
                "session", "agent", "turn", 1, 1, 1, "context:1", new string('a', 64), 1, "environment",
                "placement", 1, "profile", new Uri("https://runtime.test/configure"),
                new Uri("https://orchestrator.test/internal/runtime/observations"))
            {
                EnvironmentCurrentFencingGeneration = 2,
                EnvironmentProviderFencingGeneration = 3
            }, RuntimeRegistrationState.Active, DateTimeOffset.UtcNow.AddMinutes(1));
        var handler = new RecordingHandler(request =>
        {
            var response = Response(request, registration);
            response.Content = JsonContent.Create(registration, options: new JsonSerializerOptions(JsonSerializerDefaults.Web)
            {
                Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
            });
            return Task.FromResult(response);
        });
        using var client = new HttpClient(handler);
        var owner = new RuntimeRegistrationHttpClient(client, new Uri("https://orchestrator.test/"));
        var actor = new RuntimeActorAuthorization(
            new SecretCredential("actor", DateTimeOffset.UtcNow.AddMinutes(2)), "tenant");
        Assert.Equal(registration, await owner.ReadCurrentAsync(registration.RuntimeInstanceId,
            actor, default));
        var recoveryOperationId = Guid.NewGuid();
        Assert.Equal(registration, await owner.ReadCurrentForCheckpointRecoveryAsync(
            registration.RuntimeInstanceId, recoveryOperationId, actor, default));
        Assert.Equal(
            $"https://orchestrator.test/internal/runtime/registrations/{registration.RuntimeInstanceId:D}" +
            $"/checkpoint-recovery/{recoveryOperationId:D}",
            handler.Requests[1].AbsoluteUri);
    }

    private static HttpResponseMessage Response<T>(HttpRequestMessage request, T body) => new(HttpStatusCode.OK)
    {
        RequestMessage = request,
        Content = JsonContent.Create(body),
        Headers = { CacheControl = new CacheControlHeaderValue { NoStore = true } }
    };

    [Fact]
    public async Task BoundedGetUsesFixedOwnerAndProtectedActorWithoutABody()
    {
        var expected = new RuntimeBootstrapRequest(Guid.NewGuid(), Guid.NewGuid(), new string('a', 64));
        var handler = new RecordingHandler(request =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Null(request.Content);
            Assert.Equal(new Uri("https://owner.test/internal/current"), request.RequestUri);
            Assert.Equal("actor", request.Headers.Authorization?.Parameter);
            Assert.Equal("tenant", Assert.Single(request.Headers.GetValues("X-Agentweaver-Tenant")));
            Assert.True(request.Headers.CacheControl?.NoStore);
            return Task.FromResult(Response(request, expected));
        });
        using var client = new HttpClient(handler);

        var result = await RuntimeOwnerHttpTransport.SendBoundedAsync<RuntimeBootstrapRequest>(
            client, new Uri("https://owner.test/"), "/internal/current",
            new(new SecretCredential("actor", DateTimeOffset.UtcNow.AddMinutes(1)), "tenant"),
            null, 1024, false, default);

        Assert.Equal(expected, result);
        Assert.Single(handler.Requests);
    }

    [Theory]
    [InlineData("conflict", "runtime_owner_binding_changed")]
    [InlineData("redirect", "runtime_owner_redirect_rejected")]
    [InlineData("cacheable", "runtime_owner_cache_contract_invalid")]
    [InlineData("oversize", "runtime_owner_response_size_invalid")]
    [InlineData("unknown-field", "runtime_owner_contract_invalid")]
    [InlineData("media-type", "runtime_owner_response_size_invalid")]
    public async Task BoundedTransportRejectsChangedBindingAndInvalidResponse(string changed, string expectedCode)
    {
        var handler = new RecordingHandler(request =>
        {
            var response = Response(request, new RuntimeBootstrapRequest(Guid.NewGuid(), Guid.NewGuid(), new string('a', 64)));
            if (changed == "conflict")
                response.StatusCode = HttpStatusCode.Conflict;
            if (changed == "redirect")
                response.StatusCode = HttpStatusCode.TemporaryRedirect;
            if (changed == "cacheable")
                response.Headers.CacheControl = null;
            if (changed == "oversize")
            {
                response.Content = new ByteArrayContent(new byte[1025]);
                response.Content.Headers.ContentType = new("application/json");
            }
            if (changed == "unknown-field")
                response.Content = new StringContent("""{"callerTrusted":true}""", System.Text.Encoding.UTF8, "application/json");
            if (changed == "media-type")
                response.Content.Headers.ContentType = new("text/plain");
            return Task.FromResult(response);
        });
        using var client = new HttpClient(handler);

        var failure = await Assert.ThrowsAsync<RuntimeAuthorizationException>(() =>
            RuntimeOwnerHttpTransport.SendBoundedAsync<RuntimeBootstrapRequest>(
                client, new Uri("https://owner.test/"), "/internal/current",
                new(new SecretCredential("actor", DateTimeOffset.UtcNow.AddMinutes(1)), null),
                null, 1024, false, default));

        Assert.Equal(expectedCode, failure.Code);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task BoundedOptionalReadReturnsMissingOnlyWhenExplicitAndNotCacheable()
    {
        var handler = new RecordingHandler(request =>
        {
            var response = Response(request, new { error = "not_found" });
            response.StatusCode = HttpStatusCode.NotFound;
            return Task.FromResult(response);
        });
        using var client = new HttpClient(handler);
        var actor = new RuntimeActorAuthorization(new SecretCredential("actor", DateTimeOffset.UtcNow.AddMinutes(1)), null);

        Assert.Null(await RuntimeOwnerHttpTransport.SendBoundedAsync<RuntimeBootstrapRequest>(
            client, new Uri("https://owner.test/"), "/internal/current", actor, null, 1024, true, default));
        var failure = await Assert.ThrowsAsync<RuntimeAuthorizationException>(() =>
            RuntimeOwnerHttpTransport.SendBoundedAsync<RuntimeBootstrapRequest>(
                client, new Uri("https://owner.test/"), "/internal/current", actor, null, 1024, false, default));
        Assert.Equal("runtime_owner_unavailable", failure.Code);
    }

    [Fact]
    public async Task BoundedResponseBodyRetainsTheDeadlineAfterHeadersArrive()
    {
        // Return headers at once and stall the body to check that the same deadline covers both.
        using var body = new WaitingBodyStream();
        var handler = new RecordingHandler(request =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                RequestMessage = request,
                Content = new StreamContent(body),
                Headers = { CacheControl = new() { NoStore = true } }
            };
            response.Content.Headers.ContentType = new("application/json");
            return Task.FromResult(response);
        });
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromMilliseconds(100) };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            RuntimeOwnerHttpTransport.SendBoundedAsync<RuntimeBootstrapRequest>(
                client, new Uri("https://owner.test/"), "/internal/current",
                new(new SecretCredential("actor", DateTimeOffset.UtcNow.AddMinutes(1)), null),
                null, 1024, false, default).WaitAsync(TimeSpan.FromSeconds(5)));

        Assert.True(body.ReadStarted);
    }

    private sealed class WaitingBodyStream : Stream
    {
        public bool ReadStarted { get; private set; }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }
        public override async ValueTask<int> ReadAsync(
            Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            ReadStarted = true;
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            throw new InvalidOperationException("The stalled body must be canceled.");
        }
        public override void Flush() => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class RecordingHandler(
        Func<HttpRequestMessage, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        public List<Uri> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request.RequestUri!);
            return send(request);
        }
    }
}
