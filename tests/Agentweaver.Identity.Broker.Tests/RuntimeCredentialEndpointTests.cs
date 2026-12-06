using System.Collections;
using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Agentweaver.Abstractions;
using Agentweaver.AgentRuntime;
using Agentweaver.Identity;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.EntityFrameworkCore;
using OpenIddict.Validation.AspNetCore;
using Xunit;

namespace Agentweaver.Identity.Broker.Tests;

// This isolates the owner boundary; the complete current-Core/native-SDK proof is separate.
[Collection("IdentityBrokerPostgres")]
public sealed class RuntimeCredentialEndpointTests(PostgresContainerFixture postgres)
{
    private static readonly string[] RuntimeCredentialRoutePaths =
    [
        "/internal/runtime/model-session/grant",
        "/internal/runtime/model-session/verify",
        "/internal/runtime/model-session/redeem",
        "/internal/runtime/bootstrap/request",
        "/internal/runtime/bootstrap/verify-pending",
        "/internal/runtime/bootstrap/consume",
        "/internal/runtime/bootstrap/exchange",
        "/internal/runtime/source/verify",
        "/internal/runtime/source/rotate",
        "/internal/runtime/source/revoke"
    ];
    private static readonly string[] RequiredRuntimeCredentialRoutePaths =
    [
        "/internal/runtime/bootstrap/request",
        "/internal/runtime/bootstrap/verify-pending",
        "/internal/runtime/source/verify"
    ];
    private static readonly System.Text.Json.JsonSerializerOptions JsonOptions = new(System.Text.Json.JsonSerializerDefaults.Web)
    {
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter(System.Text.Json.JsonNamingPolicy.CamelCase) }
    };
    [Fact]
    public async Task BrokerIssuedBearerAndIndependentNonceAreRequiredAcrossTheRuntimeHttpLifecycle()
    {
        var runtimeBootstrap = ReadRuntimeBootstrapConfiguration();
        await using var idp = await FakeIdentityProvider.StartAsync();
        var owner = new EndpointStorageOwner();
        var delivery = new EndpointStorageDelivery();
        var secrets = new EndpointStorageSecretRedemption();
        await using var factory = new IdentityBrokerWebApplicationFactory(
            await postgres.CreateMigratedDatabaseAsync(), idp,
            configure: settings => ConfigureRuntimeBootstrapEnvironment(settings, runtimeBootstrap.Settings),
            configureServices: services =>
            {
                services.RemoveAll<IRuntimeRegistrationOwner>();
                services.RemoveAll<IRuntimeBootstrapDelivery>();
                services.RemoveAll<ISecretRedemption>();
                services.AddSingleton<IRuntimeRegistrationOwner>(owner);
                services.AddSingleton<IRuntimeBootstrapDelivery>(delivery);
                services.AddSingleton<ISecretRedemption>(secrets);
            });
        await using var productionFactory = factory.WithWebHostBuilder(
            builder => builder.UseEnvironment(Environments.Production));
        using var broker = productionFactory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            BaseAddress = new Uri("https://broker.test/")
        });
        Assert.Equal(Environments.Production,
            productionFactory.Services.GetRequiredService<IWebHostEnvironment>().EnvironmentName);
        var policy = productionFactory.Services.GetRequiredService<RuntimeCredentialPolicy>();
        var options = productionFactory.Services.GetRequiredService<RuntimeBootstrapOptions>();
        Assert.Equal(runtimeBootstrap.Options.BootstrapLifetime, policy.BootstrapLifetime);
        Assert.Equal(runtimeBootstrap.Options.SourceLifetime, policy.SourceLifetime);
        Assert.Equal(runtimeBootstrap.Options.OrchestratorOwnerAddress, options.OrchestratorOwnerAddress);
        Assert.Equal(runtimeBootstrap.Options.EnvironmentOwnerAddress, options.EnvironmentOwnerAddress);
        var routeEndpoints = GetRuntimeCredentialEndpoints(productionFactory.Services);
        foreach (var route in RequiredRuntimeCredentialRoutePaths)
        {
            var endpoint = routeEndpoints.SingleOrDefault(candidate => candidate.RoutePattern.RawText == route);
            Assert.NotNull(endpoint);
            Assert.Contains("POST", endpoint.Metadata.GetMetadata<IHttpMethodMetadata>()!.HttpMethods);
            Assert.Contains(endpoint.Metadata.GetOrderedMetadata<IAuthorizeData>(),
                metadata => metadata.AuthenticationSchemes ==
                    OpenIddictValidationAspNetCoreDefaults.AuthenticationScheme);
        }
        var request = new RuntimeBootstrapRequest(
            owner.Registration.RuntimeInstanceId, Guid.NewGuid(), new string('a', 64));
        using (var unauthenticated = await broker.PostAsJsonAsync("/internal/runtime/bootstrap/request", request))
            Assert.Equal(HttpStatusCode.Unauthorized, unauthenticated.StatusCode);
        Assert.Equal(0, owner.Reads);
        using (var scope = productionFactory.Services.CreateScope())
        {
            var user = await scope.ServiceProvider.GetRequiredService<BrokerUserProvisioner>().ProvisionAsync(
                FakeIdentityProvider.Authority, idp.Subject, "Runtime endpoint test", null, default);
            owner.Registration = owner.Registration with
            {
                Binding = owner.Registration.Binding with { ActorId = user.Id.ToString("D") }
            };
            await scope.ServiceProvider.GetRequiredService<IdentityGrantAuthority>().ReplaceAsync(
                new SecretRedemptionGrant("runtime-profile-binding", user.Id.ToString("D"), "project", "run",
                    "configure", new SecretRef("profile-reference", "v1"), GrantState.Active,
                    DateTimeOffset.UtcNow.AddMinutes(5)), 0, "runtime-profile-binding");
        }
        using var external = new HttpClient(idp.Server.CreateHandler())
        {
            BaseAddress = new Uri(FakeIdentityProvider.Authority)
        };
        var (verifier, challenge) = Pkce.Create();
        var code = await BrokerFlowDriver.AuthorizeWithConsentAsync(
            broker, external, IdentityBrokerWebApplicationFactory.TestClientId,
            IdentityBrokerWebApplicationFactory.TestClientRedirectUri, "openid api.read", challenge,
            projectId: "project", runId: "run");
        var tokenResult = await BrokerFlowDriver.ExchangeCodeForTokensAsync(
            broker, IdentityBrokerWebApplicationFactory.TestClientId,
            IdentityBrokerWebApplicationFactory.TestClientRedirectUri, code, verifier);
        var token = tokenResult.GetProperty("access_token").GetString()!;
        var tokenExpiry = new JwtSecurityTokenHandler().ReadJwtToken(token).ValidTo;
        var actor = new RuntimeActorAuthorization(new SecretCredential(token, tokenExpiry), "tenant");
        delivery.VerifyPending = async (registration, currentActor, operation, grant, hash, nonce) =>
        {
            var pending = new RuntimePendingBootstrapHttpClient(broker, broker.BaseAddress!, currentActor);
            var proof = new RuntimeCredentialProof(grant, registration.RuntimeInstanceId, 1,
                RuntimeCredentialPurpose.Configure, registration.Binding.ConfigureEndpoint, hash, nonce);
            var receipt = await pending.VerifyPendingBootstrapDeliveryAsync(proof, operation, default);
            Assert.Equal(RuntimeCredentialState.Active, receipt.State);
            Assert.Equal(registration.Revision, receipt.RegistrationRevision);
        };
        using var bootstrapRequest = new HttpRequestMessage(HttpMethod.Post, "/internal/runtime/bootstrap/request")
        {
            Content = JsonContent.Create(request)
        };
        bootstrapRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        bootstrapRequest.Headers.Add("X-Agentweaver-Tenant", "tenant");
        using var bootstrapResponse = await broker.SendAsync(bootstrapRequest);
        Assert.True(bootstrapResponse.StatusCode == HttpStatusCode.OK,
            $"Bootstrap returned HTTP {(int)bootstrapResponse.StatusCode}: " +
            (bootstrapResponse.IsSuccessStatusCode ? "unexpected success" :
                await bootstrapResponse.Content.ReadAsStringAsync()));
        Assert.True(bootstrapResponse.Headers.CacheControl?.NoStore);
        var delivered = await bootstrapResponse.Content.ReadFromJsonAsync<RuntimeBootstrapDeliveryReceipt>();
        Assert.NotNull(delivered);
        Assert.NotNull(delivery.Credential);
        var bootstrap = new RuntimeCredentialProof(delivered.GrantId, delivered.RuntimeInstanceId, 1,
            RuntimeCredentialPurpose.Configure, owner.Registration.Binding.ConfigureEndpoint,
            delivered.ConfigurationHash, delivery.Credential);
        var runtime = new RuntimeBrokerCredentialClient(
            broker, broker.BaseAddress!, IdentityBrokerWebApplicationFactory.Issuer, actor, TimeProvider.System);
        await Assert.ThrowsAsync<RuntimeAuthorizationException>(() => runtime.VerifySourceAsync(bootstrap, default));
        var wrongNonce = new RuntimeCredentialProof(bootstrap.GrantId, bootstrap.RuntimeInstanceId, 1,
            bootstrap.Purpose, bootstrap.Audience, bootstrap.ConfigurationHash,
            new SecretCredential(new string('f', 64), bootstrap.Credential.ExpiresAt));
        await Assert.ThrowsAsync<RuntimeAuthorizationException>(() =>
            runtime.ConsumeBootstrapAsync(wrongNonce, Guid.NewGuid(), default));
        var consumed = await runtime.ConsumeBootstrapAsync(bootstrap, Guid.NewGuid(), default);
        var exchangeStartedAt = DateTimeOffset.UtcNow;
        var exchange = await runtime.ExchangeBootstrapAsync(
            new RuntimeCredentialProof(bootstrap.GrantId, bootstrap.RuntimeInstanceId, consumed.Revision,
                bootstrap.Purpose, bootstrap.Audience, bootstrap.ConfigurationHash, bootstrap.Credential),
            Guid.NewGuid(), default);
        var exchangeCompletedAt = DateTimeOffset.UtcNow;
        Assert.NotNull(exchange.Credential);
        static DateTimeOffset TruncateMicroseconds(DateTimeOffset value) =>
            new(value.UtcTicks - value.UtcTicks % 10, TimeSpan.Zero);
        var tokenExpiresAt = new DateTimeOffset(tokenExpiry, TimeSpan.Zero);
        var minExpiry = TruncateMicroseconds(new[]
        {
            owner.Registration.ExpiresAt,
            tokenExpiresAt,
            exchangeStartedAt + runtimeBootstrap.Options.SourceLifetime
        }.Min());
        var maxExpiry = TruncateMicroseconds(new[]
        {
            owner.Registration.ExpiresAt,
            tokenExpiresAt,
            exchangeCompletedAt + runtimeBootstrap.Options.SourceLifetime
        }.Min());
        Assert.InRange(exchange.Credential.ExpiresAt, minExpiry, maxExpiry);
        Assert.True(exchange.Credential.ExpiresAt <= owner.Registration.ExpiresAt);
        Assert.True(exchange.Credential.ExpiresAt <= tokenExpiresAt);
        var source = new RuntimeCredentialProof(
            exchange.Receipt.GrantId, exchange.Receipt.RuntimeInstanceId, exchange.Receipt.Revision,
            RuntimeCredentialPurpose.Observe, exchange.Receipt.Audience,
            exchange.Receipt.ConfigurationHash, exchange.Credential);
        Assert.Equal(exchange.Receipt, await runtime.VerifySourceAsync(source, default));
        var rotated = await runtime.RotateSourceAsync(source, Guid.NewGuid(), default);
        Assert.NotNull(rotated.Credential);
        await Assert.ThrowsAsync<RuntimeAuthorizationException>(() => runtime.VerifySourceAsync(source, default));
        var current = new RuntimeCredentialProof(
            rotated.Receipt.GrantId, rotated.Receipt.RuntimeInstanceId, rotated.Receipt.Revision,
            RuntimeCredentialPurpose.Observe, rotated.Receipt.Audience,
            rotated.Receipt.ConfigurationHash, rotated.Credential);
        var ownerReads = owner.Reads;
        using (var expiredInput = new HttpRequestMessage(HttpMethod.Post, "/internal/runtime/source/verify")
        {
            Content = JsonContent.Create(new RuntimeCredentialHttpRequest(
                current.GrantId, current.RuntimeInstanceId, current.Revision, current.Purpose,
                current.Audience, current.ConfigurationHash, current.Credential.GetValue(),
                DateTimeOffset.UtcNow.AddSeconds(-1), Guid.Empty))
        })
        {
            expiredInput.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            expiredInput.Headers.Add("X-Agentweaver-Tenant", "tenant");
            using var rejected = await broker.SendAsync(expiredInput);
            Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
            Assert.Equal(ownerReads, owner.Reads);
        }
        Assert.Equal(RuntimeCredentialState.Revoked,
            (await runtime.RevokeAsync(current, Guid.NewGuid(), default)).State);
        await Assert.ThrowsAsync<RuntimeAuthorizationException>(() => runtime.VerifySourceAsync(current, default));
        using (var cookieOnly = await broker.PostAsJsonAsync("/internal/runtime/bootstrap/request", request))
            Assert.Equal(HttpStatusCode.Unauthorized, cookieOnly.StatusCode);
        foreach (var secret in new[]
        {
            token, bootstrap.Credential.GetValue(), exchange.Credential.GetValue(), rotated.Credential.GetValue()
        })
            Assert.DoesNotContain(secret, string.Join('\n', factory.LogMessages));

        var byokModels = new RuntimeModelBindingsResolver("legacy-unversioned",
            new Dictionary<string, RuntimeModelBinding>
            {
                ["accepted-model-reference"] = new("controlled-model", ModelSourceMode.Byok,
                    new RuntimeByokProvider("openai", new Uri("https://byok.test/v1"), "responses"))
                {
                    SupportedReasoningEfforts = ["low", "medium", "high", "xhigh"]
                }
            });
        owner.Registration = owner.Registration with
        {
            Binding = owner.Registration.Binding with
            {
                ModelSelectionReference = "accepted-model-reference",
                ModelSourceMode = ModelSourceMode.Byok,
                ModelBindingPin = byokModels.Pin("accepted-model-reference", ModelSourceMode.Byok),
                ModelCredentialReference = new SecretRef("model-api", "model-v1")
            }
        };
        var modelGrantInput = new RuntimeModelCredentialGrantRequest(
            owner.Registration.RuntimeInstanceId, Guid.NewGuid());
        using (var issueRequest = new HttpRequestMessage(HttpMethod.Post, "/internal/runtime/model-session/grant")
        {
            Content = JsonContent.Create(modelGrantInput)
        })
        {
            issueRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            issueRequest.Headers.Add("X-Agentweaver-Tenant", "tenant");
            using var response = await broker.SendAsync(issueRequest);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.True(response.Headers.CacheControl?.NoStore);
            var receipt = await response.Content.ReadFromJsonAsync<RuntimeModelCredentialGrantReceipt>(JsonOptions);
            Assert.NotNull(receipt);
            Assert.Equal("model-session", receipt.Purpose);
            Assert.Equal(owner.Registration.Binding.ModelSelectionReference, receipt.ModelSelectionReference);
            Assert.Equal(owner.Registration.Binding.ModelCredentialReference, receipt.CredentialReference);
            Assert.Equal(owner.Registration.Binding.ModelSourceMode, receipt.SourceMode);
            Assert.Equal(owner.Registration.Revision, receipt.RegistrationRevision);
            Assert.True(receipt.ExpiresAt <= owner.Registration.ExpiresAt);

            using var replayRequest = new HttpRequestMessage(HttpMethod.Post, "/internal/runtime/model-session/grant")
            {
                Content = JsonContent.Create(modelGrantInput)
            };
            replayRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            replayRequest.Headers.Add("X-Agentweaver-Tenant", "tenant");
            using var replayResponse = await broker.SendAsync(replayRequest);
            Assert.Equal(HttpStatusCode.OK, replayResponse.StatusCode);
            Assert.Equal(receipt, await replayResponse.Content.ReadFromJsonAsync<RuntimeModelCredentialGrantReceipt>(JsonOptions));

            var nextInput = modelGrantInput with { OperationId = Guid.NewGuid() };
            using var replaceRequest = new HttpRequestMessage(HttpMethod.Post, "/internal/runtime/model-session/grant")
            {
                Content = JsonContent.Create(nextInput)
            };
            replaceRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            replaceRequest.Headers.Add("X-Agentweaver-Tenant", "tenant");
            using var replaceResponse = await broker.SendAsync(replaceRequest);
            Assert.Equal(HttpStatusCode.OK, replaceResponse.StatusCode);
            var replacement = await replaceResponse.Content.ReadFromJsonAsync<RuntimeModelCredentialGrantReceipt>(JsonOptions);
            Assert.NotNull(replacement);
            Assert.Equal(receipt.GrantId, replacement.GrantId);
            Assert.Equal(2, replacement.Revision);

            using var scope = productionFactory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<IdentityBrokerDbContext>();
            var revisions = await db.SecretGrantRevisions.AsNoTracking()
                .Where(row => row.GrantId == receipt.GrantId)
                .OrderBy(row => row.Revision)
                .ToArrayAsync();
            Assert.Equal(new long[] { 1, 2 }, revisions.Select(row => row.Revision));
            Assert.All(revisions, row =>
            {
                Assert.Equal("model-session", row.Purpose);
                Assert.Equal(owner.Registration.Binding.ActorId, row.ActorId);
                Assert.Equal(owner.Registration.Binding.ProjectId, row.ProjectId);
                Assert.Equal(owner.Registration.Binding.RunId, row.RunId);
            });
            Assert.Equal("model-api", revisions[1].SecretId);
            Assert.Equal("model-v1", revisions[1].SecretVersion);
        }

        var selectedRegistration = owner.Registration;
        owner.Registration = selectedRegistration with
        {
            Binding = selectedRegistration.Binding with { ModelCredentialReference = null }
        };
        using (var missingCredentialRequest = new HttpRequestMessage(
            HttpMethod.Post, "/internal/runtime/model-session/grant")
        {
            Content = JsonContent.Create(modelGrantInput with { OperationId = Guid.NewGuid() })
        })
        {
            missingCredentialRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            missingCredentialRequest.Headers.Add("X-Agentweaver-Tenant", "tenant");
            using var rejected = await broker.SendAsync(missingCredentialRequest);
            Assert.Equal(HttpStatusCode.Forbidden, rejected.StatusCode);
        }
        owner.Registration = selectedRegistration;

        var configuration = "{}"u8.ToArray();
        var configurationHash = RuntimeContractValidation.Hash(configuration);
        var nextDelivery = await RuntimeOwnerHttpTransport.SendAsync<RuntimeBootstrapDeliveryReceipt>(
            broker, broker.BaseAddress!, "/internal/runtime/bootstrap/request", actor,
            new RuntimeBootstrapRequest(owner.Registration.RuntimeInstanceId, Guid.NewGuid(), configurationHash),
            default);
        var nextBootstrap = new RuntimeCredentialProof(nextDelivery.GrantId, nextDelivery.RuntimeInstanceId, 1,
            RuntimeCredentialPurpose.Configure, owner.Registration.Binding.ConfigureEndpoint, configurationHash,
            delivery.Credential!);
        await using var sdk = new ControlledCopilotRuntime
        {
            Byok = true,
            SdkCredential = EndpointStorageSecretRedemption.CredentialValue
        };
        var initialize = new RuntimeSessionBootstrap(
            owner, runtime, RuntimeCopilotSessionTests.Factory(sdk, ModelSourceMode.Byok),
            RuntimeSkillContentTests.Client(owner.Registration, actor), actor, TimeProvider.System,
            owner.Registration.Binding.Image);
        var mismatchedImage = new RuntimeSessionBootstrap(
            owner, runtime, RuntimeCopilotSessionTests.Factory(sdk, ModelSourceMode.Byok),
            RuntimeSkillContentTests.Client(owner.Registration, actor), actor, TimeProvider.System,
            owner.Registration.Binding.Image! with { CompressedPullBytes = 1 });
        Assert.Equal("runtime_image_mismatch",
            (await Assert.ThrowsAsync<RuntimeAuthorizationException>(() => mismatchedImage.ConfigureAsync(
                configuration, nextBootstrap, Guid.NewGuid(), Guid.NewGuid(), default))).Code);
        Assert.Empty(sdk.Requests);
        var readsBeforeInvalid = owner.Reads;
        await Assert.ThrowsAsync<RuntimeAuthorizationException>(() => initialize.ConfigureAsync(
            "tampered"u8.ToArray(), nextBootstrap, Guid.NewGuid(), Guid.NewGuid(), default));
        Assert.Equal(readsBeforeInvalid, owner.Reads);
        Assert.Empty(sdk.Requests);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ready = await initialize.ConfigureAsync(configuration, nextBootstrap, Guid.NewGuid(), Guid.NewGuid(),
            timeout.Token);
        Assert.Equal(owner.Registration, ready.Registration);
        Assert.Equal("accepted-model-reference", ready.Facts.ModelSelectionReference);
        Assert.Equal("controlled-model", ready.Facts.ModelId);
        var readyProof = ready.Proof();
        var refreshOperation = Guid.NewGuid();
        // Reuse one operation ID concurrently so both calls must return the same refresh receipt.
        var refreshes = await Task.WhenAll(
            ready.RefreshAsync(refreshOperation, readyProof.Revision, timeout.Token),
            ready.RefreshAsync(refreshOperation, readyProof.Revision, timeout.Token));
        Assert.Equal(refreshes[0], refreshes[1]);
        Assert.Equal(1, refreshes[0].ContractVersion);
        Assert.Equal(ready.Registration.RuntimeInstanceId, refreshes[0].RuntimeInstanceId);
        Assert.Equal(readyProof.Revision + 1, refreshes[0].SourceGrant.Revision);
        Assert.Equal(readyProof.GrantId, refreshes[0].SourceGrant.GrantId);
        Assert.True(refreshes[0].EffectiveSessionExpiresAt <= refreshes[0].SourceGrant.ExpiresAt);
        Assert.True(refreshes[0].EffectiveSessionExpiresAt <= ready.Registration.ExpiresAt);
        Assert.False(readyProof.Credential.IsUsable());
        var refreshedProof = ready.Proof();
        Assert.NotSame(readyProof.Credential, refreshedProof.Credential);
        Assert.Equal(refreshes[0].SourceGrant, await runtime.VerifySourceAsync(refreshedProof, timeout.Token));
        Assert.Equal("runtime_refresh_conflict",
            (await Assert.ThrowsAsync<RuntimeAuthorizationException>(() =>
                ready.RefreshAsync(refreshOperation, refreshedProof.Revision, timeout.Token))).Code);
        Assert.Equal("runtime_refresh_conflict",
            (await Assert.ThrowsAsync<RuntimeAuthorizationException>(() =>
                ready.RefreshAsync(Guid.NewGuid(), readyProof.Revision, timeout.Token))).Code);
        Assert.Equal(1, sdk.Requests.Count(item => item.Method == "session.create"));
        await using (var observations = ready.ReadUsageAsync(timeout.Token).GetAsyncEnumerator())
        {
            Assert.True(await observations.MoveNextAsync());
            Assert.Null(observations.Current.TotalNanoAiu);
            Assert.Equal(17, observations.Current.InputTokens);
        }
        await ready.DisposeAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => runtime.VerifySourceAsync(readyProof, default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => runtime.VerifySourceAsync(refreshedProof, default));
        Assert.False(readyProof.Credential.IsUsable());
        Assert.False(refreshedProof.Credential.IsUsable());

        var failedDelivery = await RuntimeOwnerHttpTransport.SendAsync<RuntimeBootstrapDeliveryReceipt>(
            broker, broker.BaseAddress!, "/internal/runtime/bootstrap/request", actor,
            new RuntimeBootstrapRequest(owner.Registration.RuntimeInstanceId, Guid.NewGuid(), configurationHash),
            default);
        var failedBootstrap = new RuntimeCredentialProof(failedDelivery.GrantId, failedDelivery.RuntimeInstanceId, 1,
            RuntimeCredentialPurpose.Configure, owner.Registration.Binding.ConfigureEndpoint, configurationHash,
            delivery.Credential!);
        await using var mismatchedSdk = new ControlledCopilotRuntime
        {
            Byok = true,
            EffectiveModelId = "other-model",
            SdkCredential = EndpointStorageSecretRedemption.CredentialValue
        };
        var failedInitialize = new RuntimeSessionBootstrap(
            owner, runtime, RuntimeCopilotSessionTests.Factory(mismatchedSdk, ModelSourceMode.Byok),
            RuntimeSkillContentTests.Client(owner.Registration, actor), actor, TimeProvider.System);
        var modelFailure = await Assert.ThrowsAsync<RuntimeAuthorizationException>(() =>
            failedInitialize.ConfigureAsync(configuration, failedBootstrap, Guid.NewGuid(), Guid.NewGuid(),
                timeout.Token));
        Assert.Equal("runtime_sdk_effective_model_mismatch", modelFailure.Code);
        Assert.Contains(mismatchedSdk.Requests, item => item.Method == "session.detach");

        var interruptedDelivery = await RuntimeOwnerHttpTransport.SendAsync<RuntimeBootstrapDeliveryReceipt>(
            broker, broker.BaseAddress!, "/internal/runtime/bootstrap/request", actor,
            new RuntimeBootstrapRequest(owner.Registration.RuntimeInstanceId, Guid.NewGuid(), configurationHash),
            default);
        var interruptedBootstrap = new RuntimeCredentialProof(
            interruptedDelivery.GrantId, interruptedDelivery.RuntimeInstanceId, 1,
            RuntimeCredentialPurpose.Configure, owner.Registration.Binding.ConfigureEndpoint,
            configurationHash, delivery.Credential!);
        await using var interruptedSdk = new ControlledCopilotRuntime
        {
            Byok = true,
            SdkCredential = EndpointStorageSecretRedemption.CredentialValue,
            BeforeEffectiveModelResponse = () => owner.Registration =
                owner.Registration with { State = RuntimeRegistrationState.Revoked }
        };
        var interruptedInitialize = new RuntimeSessionBootstrap(
            owner, runtime, RuntimeCopilotSessionTests.Factory(interruptedSdk, ModelSourceMode.Byok),
            RuntimeSkillContentTests.Client(owner.Registration, actor), actor, TimeProvider.System);
        var authorityLoss = await Assert.ThrowsAsync<AggregateException>(() =>
            interruptedInitialize.ConfigureAsync(configuration, interruptedBootstrap, Guid.NewGuid(), Guid.NewGuid(),
                timeout.Token));
        Assert.All(authorityLoss.InnerExceptions, error => Assert.IsType<RuntimeAuthorizationException>(error));
        Assert.Contains(interruptedSdk.Requests, item => item.Method == "session.detach");
        using (var scope = productionFactory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<IdentityBrokerDbContext>();
            var sourceHeads = await db.RuntimeGrantHeads.Join(db.RuntimeGrantRevisions,
                    head => new { head.GrantId, Revision = head.CurrentRevision },
                    revision => new { revision.GrantId, revision.Revision }, (_, revision) => revision)
                .Where(revision => revision.Purpose == RuntimeCredentialPurpose.Observe)
                .ToArrayAsync();
            Assert.Equal(4, sourceHeads.Length);
            Assert.All(sourceHeads, head => Assert.Equal(RuntimeCredentialState.Revoked, head.State));
        }
        Assert.True(secrets.RedeemCount >= 2);
        Assert.DoesNotContain(EndpointStorageSecretRedemption.CredentialValue,
            string.Join('\n', factory.LogMessages));
    }

    [Fact]
    public async Task RuntimeCredentialRoutesAreNotMappedWhenRuntimeBootstrapSectionIsAbsent()
    {
        await using var idp = await FakeIdentityProvider.StartAsync();
        await using var factory = new IdentityBrokerWebApplicationFactory(
            await postgres.CreateMigratedDatabaseAsync(), idp,
            configure: settings => ConfigureRuntimeBootstrapEnvironment(settings, null));
        await using var productionFactory = factory.WithWebHostBuilder(
            builder => builder.UseEnvironment(Environments.Production));
        using var broker = productionFactory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            BaseAddress = new Uri("https://broker.test/")
        });

        Assert.Equal(Environments.Production,
            productionFactory.Services.GetRequiredService<IWebHostEnvironment>().EnvironmentName);
        Assert.Null(productionFactory.Services.GetService<RuntimeCredentialPolicy>());
        var endpoints = GetRuntimeCredentialEndpoints(productionFactory.Services);
        Assert.Empty(endpoints);
        foreach (var route in RequiredRuntimeCredentialRoutePaths)
        {
            using var response = await broker.PostAsync(route, new StringContent("{}"));
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        }
    }

    [Theory]
    [InlineData("IdentityBroker__RuntimeBootstrap__BootstrapLifetime", "00:00:00")]
    [InlineData("IdentityBroker__RuntimeBootstrap__SourceLifetime", "00:00:00")]
    [InlineData("IdentityBroker__RuntimeBootstrap__BootstrapLifetime", "-00:00:01")]
    [InlineData("IdentityBroker__RuntimeBootstrap__SourceLifetime", null)]
    public async Task InvalidRuntimeBootstrapPolicyFailsAtStartup(string key, string? value)
    {
        var runtimeBootstrap = ReadRuntimeBootstrapConfiguration();
        var settings = new Dictionary<string, string?>(runtimeBootstrap.Settings, StringComparer.OrdinalIgnoreCase);
        if (value is null)
            settings.Remove(key);
        else
            settings[key] = value;

        await using var idp = await FakeIdentityProvider.StartAsync();
        await using var factory = new IdentityBrokerWebApplicationFactory(
            await postgres.CreateMigratedDatabaseAsync(), idp,
            configure: environment => ConfigureRuntimeBootstrapEnvironment(environment, settings));
        await using var productionFactory = factory.WithWebHostBuilder(
            builder => builder.UseEnvironment(Environments.Production));

        var failure = Record.Exception(() => productionFactory.CreateClient());
        Assert.NotNull(failure);
        var details = failure.ToString();
        Assert.True(
            details.Contains("explicit positive runtime lifetimes", StringComparison.OrdinalIgnoreCase) ||
            details.Contains(nameof(RuntimeBootstrapOptions), StringComparison.Ordinal) ||
            details.Contains(nameof(RuntimeBootstrapOptions.SourceLifetime), StringComparison.Ordinal),
            $"Expected configuration binding or explicit-positive lifetime validation to fail. Details: {details}");
    }

    internal static (Dictionary<string, string?> Settings, RuntimeBootstrapOptions Options)
        ReadRuntimeBootstrapConfiguration()
    {
        var mapPath = Path.Combine(AppContext.BaseDirectory, "runtime-configs", "identity-broker-runtime-config.json");
        using var document = JsonDocument.Parse(File.ReadAllText(mapPath));
        var data = document.RootElement.GetProperty("data");
        var values = data.EnumerateObject()
            .ToDictionary(property => property.Name, property => property.Value.GetString());
        var runtimeKeys = new[]
        {
            "IdentityBroker__RuntimeBootstrap__OrchestratorOwnerAddress",
            "IdentityBroker__RuntimeBootstrap__EnvironmentOwnerAddress",
            "IdentityBroker__RuntimeBootstrap__BootstrapLifetime",
            "IdentityBroker__RuntimeBootstrap__SourceLifetime"
        };
        foreach (var key in runtimeKeys)
            Assert.True(values.ContainsKey(key), $"Canonical Broker map is missing {key}.");

        var configurationValues = values.ToDictionary(
            entry => entry.Key.Replace("__", ":", StringComparison.Ordinal),
            entry => entry.Value);
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(configurationValues).Build();
        var options = configuration.GetSection("IdentityBroker:RuntimeBootstrap").Get<RuntimeBootstrapOptions>();
        Assert.NotNull(options);
        return (runtimeKeys.ToDictionary(key => key, key => values[key]), options!);
    }

    private static void ConfigureRuntimeBootstrapEnvironment(
        Dictionary<string, string?> settings,
        IReadOnlyDictionary<string, string?>? runtimeSettings)
    {
        settings["ASPNETCORE_ENVIRONMENT"] = Environments.Production;
        settings["DOTNET_ENVIRONMENT"] = Environments.Production;
        foreach (DictionaryEntry variable in Environment.GetEnvironmentVariables())
        {
            var key = variable.Key.ToString();
            if (key is not null &&
                (key.StartsWith("IdentityBroker__RuntimeBootstrap__", StringComparison.OrdinalIgnoreCase) ||
                 key.StartsWith("IdentityBroker:RuntimeBootstrap:", StringComparison.OrdinalIgnoreCase)))
                settings[key] = null;
        }

        if (runtimeSettings is null)
            return;
        foreach (var (key, value) in runtimeSettings)
            settings[key] = value;
    }

    private static RouteEndpoint[] GetRuntimeCredentialEndpoints(IServiceProvider services) =>
        services.GetRequiredService<EndpointDataSource>().Endpoints
            .OfType<RouteEndpoint>()
            .Where(endpoint => RuntimeCredentialRoutePaths.Contains(
                endpoint.RoutePattern.RawText ?? string.Empty, StringComparer.Ordinal))
            .ToArray();

    private sealed class EndpointStorageSecretRedemption : ISecretRedemption
    {
        public const string CredentialValue = "sdk-model-token";
        public int RedeemCount { get; private set; }

        public Task<SecretCredential> RedeemAsync(
            SecretRedemptionRequest request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (request.Secret != new SecretRef("model-api", "model-v1") ||
                request.Purpose != RuntimeSecretPurposes.ModelSession || request.RunId != "run")
                throw new InvalidOperationException("The test backend received an unexpected model secret request.");
            RedeemCount++;
            return Task.FromResult(new SecretCredential(
                CredentialValue,
                DateTimeOffset.UtcNow.AddMinutes(2)));
        }
    }

    private sealed class EndpointStorageOwner : IRuntimeRegistrationOwner
    {
        public int Reads { get; private set; }
        public RuntimeRegistration Registration { get; set; } = new(
            Guid.NewGuid(), 1,
            new RuntimeBinding(
                "https://broker.test/", Guid.NewGuid().ToString("D"), "tenant", "project", "run", "session",
                "agent", "turn", 1, 1, 1, "context:1", new string('a', 64), 1, "environment", "placement", 1,
                "profile", new Uri("https://runtime.test/configure"),
                new Uri("https://orchestrator.test/internal/runtime/observations"))
            {
                EnvironmentCurrentFencingGeneration = 4,
                EnvironmentProviderFencingGeneration = 7,
                Image = new SandboxImageIdentity("sha256:" + new string('a', 64), "linux/amd64", 10_000_000_000)
            },
            RuntimeRegistrationState.Active, DateTimeOffset.UtcNow.AddMinutes(5));

        public Task<RuntimeRegistration> ReadCurrentAsync(
            Guid runtimeInstanceId, RuntimeActorAuthorization actor, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var token = new JwtSecurityTokenHandler().ReadJwtToken(actor.Bearer.GetValue());
            if (runtimeInstanceId != Registration.RuntimeInstanceId ||
                token.Subject != Registration.Binding.ActorId || actor.TenantSelector != Registration.Binding.TenantId)
                throw new RuntimeAuthorizationException("runtime_owner_denied");
            Reads++;
            return Task.FromResult(Registration);
        }
    }

    private sealed class EndpointStorageDelivery : IRuntimeBootstrapDelivery
    {
        public SecretCredential? Credential { get; private set; }
        public Func<RuntimeRegistration, RuntimeActorAuthorization, Guid, Guid, string, SecretCredential, Task>?
            VerifyPending { get; set; }

        public async Task<RuntimeBootstrapDeliveryReceipt> DeliverAsync(
            RuntimeRegistration registration, RuntimeActorAuthorization actor, Guid operationId,
            Guid grantId, string configurationHash, SecretCredential credential,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Credential = new SecretCredential(credential.GetValue(), credential.ExpiresAt);
            if (VerifyPending is not null)
                await VerifyPending(registration, actor, operationId, grantId, configurationHash, credential);
            return new RuntimeBootstrapDeliveryReceipt(
                operationId, grantId, registration.RuntimeInstanceId, registration.Revision,
                registration.Binding.PlacementUid, registration.Binding.PlacementGeneration,
                registration.Binding.ExecutionFence, configurationHash, DateTimeOffset.UtcNow)
            {
                EnvironmentCurrentFencingGeneration = registration.Binding.EnvironmentCurrentFencingGeneration,
                EnvironmentProviderFencingGeneration = registration.Binding.EnvironmentProviderFencingGeneration
            };
        }
    }
}
