using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.Json.Serialization;
using Agentweaver.Abstractions;
using Agentweaver.AgentRuntime;
using Agentweaver.Identity;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.IdentityModel.Tokens;
using Xunit;

namespace Agentweaver.Identity.Broker.Tests;

[Collection("IdentityBrokerPostgres")]
public sealed class RuntimeAgentHostMtlsAudienceRegressionTests(PostgresContainerFixture postgres)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };

    [Fact]
    public async Task RealHttpsMtlsNegotiationEnforcesPinsAndPlatformAudienceAcrossEnvironmentOrchestratorAndGateway()
    {
        await using var idp = await FakeIdentityProvider.StartAsync();
        var port = GetAvailableLoopbackPort();
        var configureEndpoint = new Uri($"https://127.0.0.1:{port}/runtime/v1/configure");
        var registration = CreateRegistration(configureEndpoint);
        var owner = new StubOwner(registration);
        var secrets = new StubSecretRedemption();

        await using var sdk = new ControlledCopilotRuntime
        {
            Byok = true,
            SdkCredential = "sk-test-credential-value",
            ExpectedAvailableToolsCount = 7,
            EmitUsageAfterCreate = false
        };

        var routing = new RoutingHandler();
        await using var factory = new IdentityBrokerWebApplicationFactory(
            await postgres.CreateMigratedDatabaseAsync(), idp,
            configure: ConfigureRuntimeBootstrap,
            configureServices: services =>
            {
                services.RemoveAll<IRuntimeRegistrationOwner>();
                services.RemoveAll<IRuntimeBootstrapDelivery>();
                services.RemoveAll<ISecretRedemption>();
                services.AddSingleton<IRuntimeRegistrationOwner>(owner);
                services.AddSingleton<IRuntimeBootstrapDelivery>(new DirectHostDelivery(routing));
                services.AddSingleton<ISecretRedemption>(secrets);
            });

        using var broker = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            BaseAddress = new Uri("https://broker.test/")
        });

        string actorId;
        using (var scope = factory.Services.CreateScope())
        {
            var user = await scope.ServiceProvider.GetRequiredService<BrokerUserProvisioner>().ProvisionAsync(
                FakeIdentityProvider.Authority, idp.Subject, "AgentHost real HTTPS mTLS test", null, default);
            actorId = user.Id.ToString("D");
            await scope.ServiceProvider.GetRequiredService<IdentityGrantAuthority>().ReplaceAsync(
                new SecretRedemptionGrant("runtime-profile-binding", actorId,
                    registration.Binding.ProjectId, registration.Binding.RunId,
                    "configure", new SecretRef("profile-reference", "v1"), GrantState.Active,
                    DateTimeOffset.UtcNow.AddMinutes(5)), 0, "runtime-profile-binding");
            await scope.ServiceProvider.GetRequiredService<IdentityGrantAuthority>().ReplaceAsync(
                new SecretRedemptionGrant("model-session-grant", actorId,
                    registration.Binding.ProjectId, registration.Binding.RunId,
                    "model-session", new SecretRef("model-api", "model-v1"), GrantState.Active,
                    DateTimeOffset.UtcNow.AddMinutes(5)), 0, "model-session-grant");
        }

        var brokerOptions = factory.Services.GetRequiredService<IdentityBrokerOptions>();
        var platformAudience = brokerOptions.SecretRedemption.Audience;
        var signingCert = factory.Services.GetRequiredService<X509Certificate2>();
        registration = registration with
        {
            Binding = registration.Binding with
            {
                ActorIssuer = brokerOptions.Issuer,
                ActorId = actorId
            }
        };
        owner.Registration = registration;

        using var external = new HttpClient(idp.Server.CreateHandler())
        {
            BaseAddress = new Uri(FakeIdentityProvider.Authority)
        };
        var (verifier, challenge) = Pkce.Create();
        var code = await BrokerFlowDriver.AuthorizeWithConsentAsync(
            broker, external, IdentityBrokerWebApplicationFactory.TestClientId,
            IdentityBrokerWebApplicationFactory.TestClientRedirectUri, "openid api.read", challenge,
            projectId: registration.Binding.ProjectId, runId: registration.Binding.RunId);
        var tokenResult = await BrokerFlowDriver.ExchangeCodeForTokensAsync(
            broker, IdentityBrokerWebApplicationFactory.TestClientId,
            IdentityBrokerWebApplicationFactory.TestClientRedirectUri, code, verifier);
        var publicToken = tokenResult.GetProperty("access_token").GetString()!;
        var parsedPublic = new JwtSecurityTokenHandler().ReadJwtToken(publicToken);
        Assert.Contains(platformAudience, parsedPublic.Audiences);
        Assert.DoesNotContain(configureEndpoint.AbsoluteUri, parsedPublic.Audiences);

        var tempDir = Directory.CreateTempSubdirectory("aw-3190-mtls-");
        try
        {
            using var ca = CreateCaCertificate();
            var caPath = Path.Combine(tempDir.FullName, "ca.crt");
            await File.WriteAllTextAsync(caPath, ca.ExportCertificatePem());

            using var serverCert = CreateLeafCertificate(ca, "127.0.0.1", clientAuth: false, isIp: true);
            using var envCert = CreateLeafCertificate(ca, "environment.agentweaver.svc.cluster.local", clientAuth: true);
            using var orchCert = CreateLeafCertificate(ca, "orchestrator.agentweaver.svc.cluster.local", clientAuth: true);
            using var gwCert = CreateLeafCertificate(ca, "gateway.agentweaver.svc.cluster.local", clientAuth: true);
            using var unpinnedCert = CreateLeafCertificate(ca, "rogue.agentweaver.svc.cluster.local", clientAuth: true);
            using var serverOnlyClientCert = CreateLeafCertificate(ca, "environment.agentweaver.svc.cluster.local", clientAuth: false);

            var envPem = WritePemPair(tempDir.FullName, "env", envCert);
            var orchPem = WritePemPair(tempDir.FullName, "orch", orchCert);
            var gwPem = WritePemPair(tempDir.FullName, "gw", gwCert);

            var envPin = Convert.ToHexStringLower(SHA256.HashData(envCert.RawData));
            var orchPin = Convert.ToHexStringLower(SHA256.HashData(orchCert.RawData));
            var gwPin = Convert.ToHexStringLower(SHA256.HashData(gwCert.RawData));
            var serverOnlyPin = Convert.ToHexStringLower(SHA256.HashData(serverOnlyClientCert.RawData));
            var pins = new[] { envPin, orchPin, gwPin, serverOnlyPin };

            using var loadedEnvCert = new RuntimeServiceTlsClientOptions
            {
                CertificatePemPath = envPem.Cert,
                PrivateKeyPemPath = envPem.Key,
                CertificateSha256 = envPin
            }.LoadCertificate(TimeProvider.System);
            using var loadedOrchCert = new RuntimeServiceTlsClientOptions
            {
                CertificatePemPath = orchPem.Cert,
                PrivateKeyPemPath = orchPem.Key,
                CertificateSha256 = orchPin
            }.LoadCertificate(TimeProvider.System);
            using var loadedGwCert = new RuntimeServiceTlsClientOptions
            {
                CertificatePemPath = gwPem.Cert,
                PrivateKeyPemPath = gwPem.Key,
                CertificateSha256 = gwPin
            }.LoadCertificate(TimeProvider.System);

            await using var agentHostServer = await StartRealKestrelAgentHostAsync(
                port,
                registration,
                brokerOptions.Issuer,
                platformAudience,
                signingCert,
                serverCert,
                owner,
                broker,
                sdk,
                pins,
                caPath);

            var baseUri = new Uri($"https://127.0.0.1:{port}/");
            var configuration = "{}"u8.ToArray();
            var configurationHash = RuntimeContractValidation.Hash(configuration);

            // 1. Public token WITHOUT client certificate over real HTTPS is rejected with 401.
            using var noCertClient = CreateHttpsClient(baseUri, ca, clientCert: null);
            using (var noCertReq = new HttpRequestMessage(HttpMethod.Post, "/runtime/v1/configure")
            {
                Content = JsonContent.Create(new RuntimeBootstrapDeliveryRequest(
                    registration.RuntimeInstanceId, Guid.NewGuid(), Guid.NewGuid(),
                    configurationHash, "opaque-secret-value-123456", DateTimeOffset.UtcNow.AddMinutes(1)))
            })
            {
                noCertReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", publicToken);
                noCertReq.Headers.Add("X-Agentweaver-Tenant", "tenant");
                using var noCertResp = await noCertClient.SendAsync(noCertReq);
                Assert.Equal(HttpStatusCode.Unauthorized, noCertResp.StatusCode);
            }

            // 2. Unpinned client certificate is rejected (TLS handshake failure or 401).
            using var unpinnedClient = CreateHttpsClient(baseUri, ca, unpinnedCert);
            await AssertRejectedMtlsAsync(unpinnedClient, publicToken);

            // 3. ServerAuth-only certificate (even if pinned) is rejected (TLS handshake failure or 401).
            using var serverOnlyClient = CreateHttpsClient(baseUri, ca, serverOnlyClientCert);
            await AssertRejectedMtlsAsync(serverOnlyClient, publicToken);

            // 4. Pinned Environment cert with wrong bearer audience is rejected with 401.
            using var envClient = CreateHttpsClient(baseUri, ca, loadedEnvCert);
            var wrongAudienceJwt = new JwtSecurityTokenHandler().WriteToken(new JwtSecurityToken(
                new Uri(brokerOptions.Issuer, UriKind.Absolute).AbsoluteUri,
                "https://wrong-audience.test/",
                [new System.Security.Claims.Claim("sub", actorId)],
                DateTime.UtcNow.AddMinutes(-1),
                DateTime.UtcNow.AddMinutes(5),
                new SigningCredentials(new X509SecurityKey(signingCert), SecurityAlgorithms.RsaSha256)));
            using (var wrongAudReq = new HttpRequestMessage(HttpMethod.Post, "/runtime/v1/configure")
            {
                Content = JsonContent.Create(new RuntimeBootstrapDeliveryRequest(
                    registration.RuntimeInstanceId, Guid.NewGuid(), Guid.NewGuid(),
                    configurationHash, "opaque-secret-value-123456", DateTimeOffset.UtcNow.AddMinutes(1)))
            })
            {
                wrongAudReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", wrongAudienceJwt);
                wrongAudReq.Headers.Add("X-Agentweaver-Tenant", "tenant");
                using var wrongAudResp = await envClient.SendAsync(wrongAudReq);
                Assert.Equal(HttpStatusCode.Unauthorized, wrongAudResp.StatusCode);
            }

            // 5. Environment mTLS client: Configure -> Activate -> Suspend / Workspace Resume routes pass mTLS + auth.
            routing.AgentHost = envClient;
            routing.BaseAddress = baseUri;
            var actor = new RuntimeActorAuthorization(
                new SecretCredential(publicToken, parsedPublic.ValidTo), "tenant");
            var deliveryReceipt = await RuntimeOwnerHttpTransport.SendAsync<RuntimeBootstrapDeliveryReceipt>(
                broker, broker.BaseAddress!, "/internal/runtime/bootstrap/request", actor,
                new RuntimeBootstrapRequest(registration.RuntimeInstanceId, Guid.NewGuid(), configurationHash),
                default);
            Assert.Equal(registration.RuntimeInstanceId, deliveryReceipt.RuntimeInstanceId);

            var activateRequest = new RuntimeHostConfigureRequest(
                1, registration, Guid.NewGuid(), Guid.NewGuid(),
                JsonDocument.Parse("{}").RootElement.Clone());
            var readiness = await RuntimeOwnerHttpTransport.SendAsync<RuntimeHostReadinessReceipt>(
                envClient, baseUri, "/runtime/v1/configure/activate",
                actor, activateRequest, default);
            Assert.Equal(registration.RuntimeInstanceId, readiness.RuntimeInstanceId);

            using (var suspendReq = new HttpRequestMessage(HttpMethod.Post, "/runtime/v1/suspend")
            {
                Content = JsonContent.Create(new { }, options: JsonOptions)
            })
            {
                suspendReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", publicToken);
                suspendReq.Headers.Add("X-Agentweaver-Tenant", "tenant");
                using var suspendResp = await envClient.SendAsync(suspendReq);
                Assert.NotEqual(HttpStatusCode.Unauthorized, suspendResp.StatusCode);
            }

            using (var resumeReq = new HttpRequestMessage(HttpMethod.Post, "/runtime/v1/workspace/resume")
            {
                Content = JsonContent.Create(new { }, options: JsonOptions)
            })
            {
                resumeReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", publicToken);
                resumeReq.Headers.Add("X-Agentweaver-Tenant", "tenant");
                using var resumeResp = await envClient.SendAsync(resumeReq);
                Assert.NotEqual(HttpStatusCode.Unauthorized, resumeResp.StatusCode);
            }

            // 6. Orchestrator mTLS client: direct Readiness and A2A message:send pass mTLS + auth.
            using var orchClient = CreateHttpsClient(baseUri, ca, loadedOrchCert);
            var currentReadiness = await RuntimeOwnerHttpTransport.SendAsync<RuntimeHostReadinessReceipt>(
                orchClient, baseUri, "/runtime/v1/readiness",
                actor, null, default);
            Assert.Equal(registration.RuntimeInstanceId, currentReadiness.RuntimeInstanceId);
            Assert.Equal(registration.Revision, currentReadiness.RegistrationRevision);

            using (var a2aReq = new HttpRequestMessage(HttpMethod.Post, "/runtime/v1/a2a/message:send")
            {
                Content = JsonContent.Create(new { }, options: JsonOptions)
            })
            {
                a2aReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", publicToken);
                a2aReq.Headers.Add("X-Agentweaver-Tenant", "tenant");
                using var a2aResp = await orchClient.SendAsync(a2aReq);
                Assert.NotEqual(HttpStatusCode.Unauthorized, a2aResp.StatusCode);
            }

            // 7. Gateway mTLS client: hosted-model-reasoning-catalog passes mTLS + auth.
            using var gwClient = CreateHttpsClient(baseUri, ca, loadedGwCert);
            using (var catalogReq = new HttpRequestMessage(
                HttpMethod.Get, $"/runtime/v1/projects/{registration.Binding.ProjectId}/hosted-model-reasoning-catalog"))
            {
                catalogReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", publicToken);
                catalogReq.Headers.Add("X-Agentweaver-Tenant", "tenant");
                using var catalogResp = await gwClient.SendAsync(catalogReq);
                Assert.NotEqual(HttpStatusCode.Unauthorized, catalogResp.StatusCode);
            }

            // 8. Health probe remains accessible without a client certificate over real HTTPS.
            using var healthResp = await noCertClient.GetAsync("/health/live");
            Assert.Equal(HttpStatusCode.OK, healthResp.StatusCode);
        }
        finally
        {
            tempDir.Delete(recursive: true);
        }
    }

    private static async Task AssertRejectedMtlsAsync(HttpClient client, string bearerToken)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, "/runtime/v1/readiness");
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken);
            using var resp = await client.SendAsync(req);
            Assert.Equal(HttpStatusCode.Unauthorized, resp.StatusCode);
        }
        catch (HttpRequestException)
        {
            // TLS-level rejection is also expected when Kestrel aborts the handshake.
        }
    }

    private static int GetAvailableLoopbackPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static HttpClient CreateHttpsClient(Uri baseAddress, X509Certificate2 ca, X509Certificate2? clientCert)
    {
        var handler = new HttpClientHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            ServerCertificateCustomValidationCallback = (_, certificate, _, errors) =>
            {
                if (certificate is null || (errors & ~SslPolicyErrors.RemoteCertificateChainErrors) != SslPolicyErrors.None)
                    return false;
                using var leaf = X509CertificateLoader.LoadCertificate(certificate.Export(X509ContentType.Cert));
                using var chain = new X509Chain();
                chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
                chain.ChainPolicy.CustomTrustStore.Add(ca);
                chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
                return chain.Build(leaf);
            }
        };
        if (clientCert is not null)
        {
            handler.ClientCertificateOptions = ClientCertificateOption.Manual;
            handler.ClientCertificates.Add(clientCert);
        }
        return new HttpClient(handler) { BaseAddress = baseAddress };
    }

    private static (string Cert, string Key) WritePemPair(string dir, string prefix, X509Certificate2 cert)
    {
        var certPath = Path.Combine(dir, $"{prefix}.crt");
        var keyPath = Path.Combine(dir, $"{prefix}.key");
        File.WriteAllText(certPath, cert.ExportCertificatePem());
        using var rsa = cert.GetRSAPrivateKey()!;
        File.WriteAllText(keyPath, rsa.ExportPkcs8PrivateKeyPem());
        return (certPath, keyPath);
    }

    private static X509Certificate2 CreateCaCertificate()
    {
        using var rsa = RSA.Create(2048);
        var req = new CertificateRequest("CN=agentweaver-test-backend-ca", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.DigitalSignature, true));
        return req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
    }

    private static X509Certificate2 CreateLeafCertificate(
        X509Certificate2 ca, string sanName, bool clientAuth, bool isIp = false)
    {
        using var rsa = RSA.Create(2048);
        var req = new CertificateRequest($"CN={sanName}", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        var usages = new OidCollection { new("1.3.6.1.5.5.7.3.1") };
        if (clientAuth)
            usages.Add(new("1.3.6.1.5.5.7.3.2"));
        req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(usages, false));
        var san = new SubjectAlternativeNameBuilder();
        if (isIp)
            san.AddIpAddress(IPAddress.Parse(sanName));
        else
            san.AddDnsName(sanName);
        req.CertificateExtensions.Add(san.Build());
        Span<byte> serial = stackalloc byte[8];
        RandomNumberGenerator.Fill(serial);
        using var cert = req.Create(ca, DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(15), serial);
        using var withKey = cert.CopyWithPrivateKey(rsa);
        return X509CertificateLoader.LoadPkcs12(
            withKey.Export(X509ContentType.Pkcs12), null, X509KeyStorageFlags.UserKeySet | X509KeyStorageFlags.Exportable);
    }

    private static void ConfigureRuntimeBootstrap(Dictionary<string, string?> settings)
    {
        settings["IdentityBroker:RuntimeBootstrap:OrchestratorOwnerAddress"] = "https://orchestrator.test/";
        settings["IdentityBroker:RuntimeBootstrap:EnvironmentOwnerAddress"] = "https://environment.test/";
        settings["IdentityBroker:RuntimeBootstrap:BootstrapLifetime"] = "00:01:00";
        settings["IdentityBroker:RuntimeBootstrap:SourceLifetime"] = "00:02:00";
    }

    private static RuntimeRegistration CreateRegistration(Uri configureEndpoint)
    {
        var seed = RuntimeCopilotSessionTests.Registration();
        var bindingResolver = new RuntimeModelBindingsResolver("legacy-unversioned",
            new Dictionary<string, RuntimeModelBinding>
            {
                ["accepted-model-reference"] = new("controlled-model", ModelSourceMode.Byok,
                    new RuntimeByokProvider("openai", new Uri("https://byok.test/v1"), "responses"))
                {
                    SupportedReasoningEfforts = ["low", "medium", "high", "xhigh"]
                }
            });
        return seed with
        {
            ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(15),
            Binding = seed.Binding with
            {
                ConfigureEndpoint = configureEndpoint,
                PlacementProviderId = "sandbox-test",
                EnvironmentLifecycleGeneration = 1,
                EnvironmentLeaseRevision = 1,
                Image = new("sha256:" + new string('a', 64), "linux/amd64", 123456789),
                ModelSourceMode = ModelSourceMode.Byok,
                ModelConnectionId = null,
                ModelConnectionScope = null,
                ModelCredentialReference = new("model-api", "model-v1"),
                ModelBindingPin = bindingResolver.Pin("accepted-model-reference", ModelSourceMode.Byok)
            }
        };
    }

    private static async Task<WebApplication> StartRealKestrelAgentHostAsync(
        int port,
        RuntimeRegistration registration,
        string issuer,
        string audience,
        X509Certificate2 signingCert,
        X509Certificate2 serverCert,
        StubOwner owner,
        HttpClient brokerClient,
        ControlledCopilotRuntime sdk,
        IReadOnlyCollection<string> clientCertificatePins,
        string caFile)
    {
        var binding = registration.Binding;
        var options = new RuntimeAgentHostOptions(
            binding.ConfigureEndpoint,
            new Uri("https://broker.test/"),
            new Uri("https://orchestrator.test/"),
            new Uri("https://environment.test/"),
            new Uri("https://events.test/"),
            new Uri("https://projects-config.test/"),
            binding.Image!,
            4);
        var sessions = RuntimeCopilotSessionTests.Factory(sdk, ModelSourceMode.Byok);
        var backendHandler = new HostBackendHandler(registration, brokerClient, sessions.WorkingDirectory);
        var http = new HttpClient(backendHandler)
        {
            BaseAddress = new Uri("https://orchestrator.test/")
        };
        var host = new RuntimeAgentHost(
            options,
            http,
            owner,
            sessions,
            TimeProvider.System);

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseKestrel(kestrel =>
        {
            kestrel.Listen(IPAddress.Loopback, port, listen =>
            {
                listen.UseHttps(https =>
                {
                    https.ServerCertificate = serverCert;
                    https.SslProtocols = RuntimeServiceTlsIdentity.AllowedProtocols;
                    https.ClientCertificateMode = ClientCertificateMode.AllowCertificate;
                    https.ClientCertificateValidation = (certificate, chain, errors) =>
                        RuntimeServiceTlsIdentity.ValidatePinnedClientCertificate(
                            certificate,
                            chain,
                            errors,
                            clientCertificatePins,
                            caFile,
                            TimeProvider.System.GetUtcNow(),
                            X509RevocationMode.NoCheck);
                });
            });
        });
        builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
            .AddJwtBearer(jwt =>
            {
                jwt.MapInboundClaims = false;
                jwt.TokenValidationParameters = new TokenValidationParameters
                {
                    ValidIssuer = new Uri(issuer, UriKind.Absolute).AbsoluteUri,
                    ValidAudience = audience,
                    IssuerSigningKey = new X509SecurityKey(signingCert),
                    ValidateIssuer = true,
                    ValidateAudience = true,
                    ValidateLifetime = true,
                    ClockSkew = TimeSpan.Zero,
                    ValidAlgorithms = [SecurityAlgorithms.RsaSha256]
                };
            });
        builder.Services.AddAuthorization();
        builder.Services.ConfigureHttpJsonOptions(json =>
            json.SerializerOptions.Converters.Add(
                new JsonStringEnumConverter(JsonNamingPolicy.CamelCase)));

        var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapRuntimeAgentHost(
            host,
            TimeProvider.System,
            requireServiceCaller: context =>
                context.Connection.ClientCertificate is { } certificate &&
                RuntimeServiceTlsIdentity.ValidatePinnedClientCertificate(
                    certificate,
                    null,
                    SslPolicyErrors.None,
                    clientCertificatePins,
                    caFile,
                    TimeProvider.System.GetUtcNow(),
                    X509RevocationMode.NoCheck));
        await app.StartAsync();
        return app;
    }

    private sealed class StubOwner(RuntimeRegistration registration) : IRuntimeRegistrationOwner
    {
        public RuntimeRegistration Registration { get; set; } = registration;

        public Task<RuntimeRegistration> ReadCurrentAsync(
            Guid runtimeInstanceId, RuntimeActorAuthorization actor, CancellationToken cancellationToken)
        {
            if (runtimeInstanceId != Registration.RuntimeInstanceId)
                throw new RuntimeAuthorizationException("runtime_registration_mismatch");
            var jwt = new JwtSecurityTokenHandler().ReadJwtToken(actor.Bearer.GetValue());
            var sub = jwt.Claims.FirstOrDefault(c => c.Type == "sub")?.Value;
            if (!string.Equals(sub, Registration.Binding.ActorId, StringComparison.Ordinal))
                throw new RuntimeAuthorizationException("runtime_owner_denied");
            return Task.FromResult(Registration);
        }

        public Task<RuntimeRegistration> ReadCurrentForCheckpointRecoveryAsync(
            Guid runtimeInstanceId, Guid operationId, RuntimeActorAuthorization actor,
            CancellationToken cancellationToken) =>
            ReadCurrentAsync(runtimeInstanceId, actor, cancellationToken);
    }

    private sealed class StubSecretRedemption : ISecretRedemption
    {
        public Task<SecretCredential> RedeemAsync(
            SecretRedemptionRequest request, CancellationToken cancellationToken) =>
            Task.FromResult(new SecretCredential("sk-test-credential-value", DateTimeOffset.UtcNow.AddMinutes(5)));
    }

    private sealed class RoutingHandler
    {
        public HttpClient? AgentHost { get; set; }
        public Uri? BaseAddress { get; set; }
    }

    private sealed class DirectHostDelivery(RoutingHandler routing) : IRuntimeBootstrapDelivery
    {
        public async Task<RuntimeBootstrapDeliveryReceipt> DeliverAsync(
            RuntimeRegistration registration, RuntimeActorAuthorization actor, Guid operationId,
            Guid grantId, string configurationHash, SecretCredential credential,
            CancellationToken cancellationToken)
        {
            var body = new RuntimeBootstrapDeliveryRequest(
                registration.RuntimeInstanceId, operationId, grantId, configurationHash,
                credential.GetValue(), credential.ExpiresAt);
            return await RuntimeOwnerHttpTransport.SendAsync<RuntimeBootstrapDeliveryReceipt>(
                routing.AgentHost!, routing.BaseAddress!, "/runtime/v1/configure",
                actor, body, cancellationToken);
        }
    }

    private sealed class HostBackendHandler(
        RuntimeRegistration registration,
        HttpClient brokerClient,
        string workingDirectory) : HttpMessageHandler
    {
        private SdkSessionFacts? _lastFacts;

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            if (uri.Host == "broker.test")
            {
                var forwarded = new HttpRequestMessage(request.Method, uri.PathAndQuery)
                {
                    Content = request.Content
                };
                foreach (var header in request.Headers)
                    forwarded.Headers.TryAddWithoutValidation(header.Key, header.Value);
                var brokerResponse = await brokerClient.SendAsync(forwarded, cancellationToken);
                brokerResponse.RequestMessage = request;
                return brokerResponse;
            }

            if (uri.Host == "orchestrator.test" &&
                uri.AbsolutePath.StartsWith("/internal/runtime/sources/", StringComparison.Ordinal))
            {
                var source = await request.Content!.ReadFromJsonAsync<RuntimeSdkSourceRequest>(JsonOptions, cancellationToken);
                _lastFacts = source!.Source;
                var receipt = new RuntimeSdkSourceReceipt(
                    registration.RuntimeInstanceId,
                    registration.Revision,
                    source.Authorization.GrantId,
                    source.Source,
                    RuntimeUsageSourceReceiptContract.HashSource(registration, source.Source),
                    DateTimeOffset.UtcNow);
                return JsonResponse(request, receipt);
            }

            if (uri.Host == "orchestrator.test" && uri.AbsolutePath.Contains("/skills", StringComparison.Ordinal))
            {
                return JsonResponse(request, RuntimeSkillContentTests.EmptyProjection(registration));
            }

            if (uri.Host == "environment.test" && uri.AbsolutePath.Contains("/readiness", StringComparison.Ordinal))
            {
                var b = registration.Binding;
                var now = DateTimeOffset.UtcNow;
                var ownerContext = new RuntimeOwnerContext(
                    1, b.ActorIssuer, b.ActorId, b.TenantId, b.ProjectId, b.RunId, b.SessionId,
                    b.AgentId, b.ModelSelectionReference!, b.TurnId, b.ProjectRevision,
                    b.ProjectConfigurationRevision, b.PlatformRuntimeRevision, b.ContextRevision,
                    b.AcceptedSelectionHash, b.ExecutionFence, 1, 1, 1)
                {
                    ModelSourceMode = b.ModelSourceMode,
                    ModelCredentialReference = b.ModelCredentialReference,
                    ModelBindingPin = b.ModelBindingPin,
                    ReasoningEffort = b.ReasoningEffort
                };
                var placement = new EnvironmentRuntimeBootstrapContext(
                    1, b.TenantId, b.ProjectId, b.RunId, b.EnvironmentId,
                    b.EnvironmentLifecycleGeneration, b.EnvironmentCurrentFencingGeneration,
                    b.EnvironmentProviderFencingGeneration, b.EnvironmentLeaseRevision,
                    registration.ExpiresAt,
                    new ProviderResourceRef(ProviderSeam.Sandbox, b.PlacementProviderId!, b.PlacementUid, b.PlacementGeneration),
                    new(Guid.NewGuid()), new("placement"),
                    b.ProfileId, b.ConfigureEndpoint, b.ObservationEndpoint)
                {
                    RuntimeOwnerContext = ownerContext,
                    Image = b.Image
                };
                var observation = new SandboxObservation(
                    placement.Resource, SandboxObservedState.Pending, b.EnvironmentProviderFencingGeneration,
                    true, true, 1,
                    [
                        new(SandboxStartupPhase.Scheduled, 1, now.AddSeconds(-3)),
                        new(SandboxStartupPhase.ImageReady, 1, now.AddSeconds(-2), b.Image!.Digest, b.Image.CompressedPullBytes),
                        new(SandboxStartupPhase.Started, 1, now.AddSeconds(-1))
                    ]);
                return JsonResponse(request, new EnvironmentRuntimeReadinessContext(
                    1, placement, now.AddSeconds(-4), observation,
                    new(120, 120, 120, 120, 120, 600),
                    workingDirectory));
            }

            if (uri.Host == "events.test" && uri.AbsolutePath.EndsWith("/events", StringComparison.Ordinal))
            {
                return JsonResponse(request, new
                {
                    events = Array.Empty<object>(),
                    hasMore = false,
                    nextCursor = (string?)null
                });
            }

            if (uri.Host == "events.test" &&
                (uri.AbsolutePath.EndsWith("/material", StringComparison.Ordinal) ||
                 uri.AbsolutePath.EndsWith("/runtime-configuration", StringComparison.Ordinal)))
            {
                var material = await request.Content!.ReadFromJsonAsync<SessionMaterialWriteRequest>(JsonOptions, cancellationToken);
                var b = registration.Binding;
                var receipt = new SessionMaterialAcknowledgment(
                    1, new(b.ProjectId, b.RunId, b.SessionId),
                    material!.EventId, 1,
                    new(new ObjectKey(material.EventId.ToString("N")), SessionMaterialValidation.Purpose(material.Kind),
                        material.Bytes.Length)
                    {
                        Material = new(1, material.Kind, b.TenantId, RuntimeContractValidation.Hash(material.Bytes),
                            registration.RuntimeInstanceId, registration.Revision, b.ExecutionFence,
                            b.AcceptedSelectionHash,
                            _lastFacts?.SdkVersion ?? "1.0.18",
                            _lastFacts?.RuntimeVersion ?? "1.0.97",
                            b.ModelSelectionReference!,
                            _lastFacts?.ModelId ?? "controlled-model")
                        {
                            ModelBindingPin = b.ModelBindingPin,
                            ResolvedModelBindingPin = _lastFacts?.ResolvedModelBindingPin
                        }
                    });
                return JsonResponse(request, receipt);
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound) { RequestMessage = request };
        }

        private static HttpResponseMessage JsonResponse<T>(HttpRequestMessage request, T value)
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                RequestMessage = request,
                Content = JsonContent.Create(value, options: JsonOptions)
            };
            response.Headers.CacheControl = new CacheControlHeaderValue { NoStore = true };
            return response;
        }
    }
}
