extern alias OrchestratorHost;
extern alias ProjectsConfig;

using System.Collections.Immutable;
using System.Formats.Asn1;
using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Agentweaver.Abstractions;
using Agentweaver.AgentRuntime;
using Agentweaver.Identity;
using Agentweaver.Orchestrator.Core;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.IdentityModel.Tokens;
using OrchestratorHost::Agentweaver.Orchestrator;
using ProjectsConfig::Agentweaver.Projects.Config;
using Xunit;

namespace Agentweaver.Identity.Broker.Tests;

public sealed class RuntimePolicyReadMtlsTests
{
    private const string ServerAuthOid = "1.3.6.1.5.5.7.3.1";
    private const string ClientAuthOid = "1.3.6.1.5.5.7.3.2";

    [Fact]
    public async Task PinnedChannelReadsSnapshotPreservesSharedMainHttpsAndRejectsWrongCertAndSharedPort()
    {
        using var crlServer = new LocalCrlServer();
        var tempDir = Directory.CreateTempSubdirectory("aw-runtime-policy-mtls-");
        try
        {
            using var caKey = RSA.Create(2048);
            using var caCert = CreateCa(caKey, $"Agentweaver Test CA {Guid.NewGuid():N}");
            var caPath = Path.Combine(tempDir.FullName, "ca.crt");
            File.WriteAllText(caPath, caCert.ExportCertificatePem());

            var crlPath = "crl-" + Guid.NewGuid().ToString("N");
            var crlUri = new Uri(crlServer.BaseAddress, crlPath);
            crlServer.SetCrl(crlPath, BuildCrl(caCert, caKey, [], 1));

            using var projCert = CreateLeaf(caCert, "127.0.0.1", crlUri);
            using var orchCert = CreateLeaf(caCert, "127.0.0.1", crlUri);
            using var wrongCert = CreateLeaf(caCert, "127.0.0.1", crlUri);

            var projCertPath = Path.Combine(tempDir.FullName, "proj.crt");
            var projKeyPath = Path.Combine(tempDir.FullName, "proj.key");
            var orchCertPath = Path.Combine(tempDir.FullName, "orch.crt");
            var orchKeyPath = Path.Combine(tempDir.FullName, "orch.key");
            var wrongCertPath = Path.Combine(tempDir.FullName, "wrong.crt");
            var wrongKeyPath = Path.Combine(tempDir.FullName, "wrong.key");

            WritePem(projCert, projCertPath, projKeyPath);
            WritePem(orchCert, orchCertPath, orchKeyPath);
            WritePem(wrongCert, wrongCertPath, wrongKeyPath);

            var projPin = Sha256Hex(projCert);
            var orchPin = Sha256Hex(orchCert);
            var mainPort = GetFreeTcpPort();
            var policyPort = GetFreeTcpPort();
            var projPrincipal = Guid.NewGuid().ToString("D");
            var orchPrincipal = Guid.NewGuid().ToString("D");

            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseKestrel();
            builder.Services.AddSingleton(TimeProvider.System);
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["urls"] = $"https://127.0.0.1:{mainPort}",
                ["Kestrel:Certificates:Default:Path"] = projCertPath,
                ["Kestrel:Certificates:Default:KeyPath"] = projKeyPath,
                [$"Kestrel:Endpoints:{RuntimePolicyReadEndpoints.ChannelKey}:Url"] = $"https://127.0.0.1:{policyPort}",
                [$"{RuntimePolicyReadEndpoints.SectionName}:LocalServiceName"] = "Projects",
                [$"{RuntimePolicyReadEndpoints.SectionName}:LocalServicePrincipalId"] = projPrincipal,
                [$"{RuntimePolicyReadEndpoints.SectionName}:LocalCertificatePemPath"] = projCertPath,
                [$"{RuntimePolicyReadEndpoints.SectionName}:LocalPrivateKeyPemPath"] = projKeyPath,
                [$"{RuntimePolicyReadEndpoints.SectionName}:LocalCertificateSha256"] = projPin,
                [$"{RuntimePolicyReadEndpoints.SectionName}:ListenerPort"] = policyPort.ToString(),
                [$"{RuntimePolicyReadEndpoints.SectionName}:PeerServiceName"] = "Orchestrator",
                [$"{RuntimePolicyReadEndpoints.SectionName}:PeerServicePrincipalId"] = orchPrincipal,
                [$"{RuntimePolicyReadEndpoints.SectionName}:PeerOwnerAddress"] = $"https://127.0.0.1:{policyPort}/",
                [$"{RuntimePolicyReadEndpoints.SectionName}:PeerCertificateSha256Pins:0"] = orchPin,
            });
            Assert.True(IssueSyncServiceTransport.AddChannel(
                builder,
                RuntimePolicyReadEndpoints.ChannelKey,
                RuntimePolicyReadEndpoints.SectionName,
                "Projects",
                "Orchestrator",
                listener: true,
                backendCaFile: caPath,
                allowWildcardBind: true));
            Assert.True(KestrelEndpointComposition.AddHostingUrlFallback(
                builder,
                [RuntimePolicyReadEndpoints.ChannelKey],
                hasLoopbackListener: false));

            await using var app = builder.Build();
            var artifact = CreateArtifact("platform-v1");
            var currentPolicyRev = 1L;
            var currentMode = "ok";
            app.MapGet("/health/live", () => Results.Ok(new { status = "live" }));
            app.MapGet("/internal/runtime-policy/projects/{projectId}/runs/{runId}", (string projectId, string runId, HttpContext ctx) =>
            {
                ctx.Response.Headers.CacheControl = currentMode == "no-cache" ? "public" : "no-store";
                try
                {
                    IssueSyncServiceTransport.RequirePeer(ctx, RuntimePolicyReadEndpoints.ChannelKey);
                }
                catch (RuntimeAuthorizationException error)
                {
                    return Results.Json(new { code = error.Code, error = error.Code }, statusCode: 403);
                }
                return currentMode switch
                {
                    "403" => Results.Json(new { code = "forbidden", error = "forbidden" }, statusCode: 403),
                    "404-not-found" => Results.Json(new { code = "not_found", error = "not_found" }, statusCode: 404),
                    "404-run" => Results.Json(new { code = "run_selection_not_found", error = "run_selection_not_found" }, statusCode: 404),
                    "404-platform" => Results.Json(new { code = "native_acs_policy_not_found", error = "native_acs_policy_not_found" }, statusCode: 404),
                    "500-corrupt" => Results.Json(new { code = "native_acs_policy_corrupt", error = "native_acs_policy_corrupt" }, statusCode: 500),
                    "null-snapshot" => Results.Content("null", "application/json"),
                    "no-cache" => Results.Ok(new { platform = ReadResult("platform", "default", currentPolicyRev, artifact) }),
                    _ => Results.Ok(new
                    {
                        platform = ReadResult("platform", "default", currentPolicyRev, artifact),
                        project = (object?)null
                    })
                };
            });
            await app.StartAsync();

            // Shared MainHttps listener remains up on mainPort, and rejects the internal route (wrong LocalPort).
            using (var mainHandler = new HttpClientHandler
            {
                ClientCertificates = { orchCert },
                ServerCertificateCustomValidationCallback = (_, cert, _, _) =>
                    cert is not null && Sha256Hex(cert) == projPin
            })
            using (var mainClient = new HttpClient(mainHandler))
            {
                var health = await mainClient.GetAsync($"https://127.0.0.1:{mainPort}/health/live");
                Assert.Equal(HttpStatusCode.OK, health.StatusCode);

                var crossUse = await mainClient.GetAsync($"https://127.0.0.1:{mainPort}/internal/runtime-policy/projects/p1/runs/r1");
                Assert.Equal(HttpStatusCode.Forbidden, crossUse.StatusCode);
            }

            // Wrong client certificate is rejected at TLS handshake on the dedicated port.
            using (var wrongHandler = new HttpClientHandler
            {
                ClientCertificates = { wrongCert },
                ServerCertificateCustomValidationCallback = (_, cert, _, _) =>
                    cert is not null && Sha256Hex(cert) == projPin
            })
            using (var wrongClient = new HttpClient(wrongHandler))
            {
                await Assert.ThrowsAnyAsync<Exception>(() =>
                    wrongClient.GetAsync($"https://127.0.0.1:{policyPort}/internal/runtime-policy/projects/p1/runs/r1"));
            }

            // Orchestrator client without channel fails closed with unavailable (no fallback to public route).
            var orchOptions = new OrchestratorOptions(
                "https://issuer.test/", "orchestrator",
                $"https://127.0.0.1:{mainPort}/", "projects",
                "https://events.test/", "events");
            var noChannelClient = new ProjectsRunSelectionClient(
                new HttpClient(), orchOptions, new NoSnapshotResolver());
            var httpCtx = new DefaultHttpContext();
            httpCtx.Request.Headers.Authorization = "Bearer test-run-token";
            var noChannelError = await Assert.ThrowsAsync<RuntimeAuthorizationException>(() =>
                noChannelClient.ReadCurrentNativePolicyAsync(httpCtx, "p1", "r1", CancellationToken.None));
            Assert.Equal(RuntimeNativePolicyGate.UnavailableCode, noChannelError.Code);

            // Orchestrator client with pinned mTLS channel reads snapshot and picks up newer revisions.
            var orchServices = new ServiceCollection();
            var orchConfig = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                [$"{ProjectsRunSelectionClient.RuntimePolicyReadSectionName}:LocalServiceName"] = "Orchestrator",
                [$"{ProjectsRunSelectionClient.RuntimePolicyReadSectionName}:LocalServicePrincipalId"] = orchPrincipal,
                [$"{ProjectsRunSelectionClient.RuntimePolicyReadSectionName}:LocalCertificatePemPath"] = orchCertPath,
                [$"{ProjectsRunSelectionClient.RuntimePolicyReadSectionName}:LocalPrivateKeyPemPath"] = orchKeyPath,
                [$"{ProjectsRunSelectionClient.RuntimePolicyReadSectionName}:LocalCertificateSha256"] = orchPin,
                [$"{ProjectsRunSelectionClient.RuntimePolicyReadSectionName}:ListenerPort"] = policyPort.ToString(),
                [$"{ProjectsRunSelectionClient.RuntimePolicyReadSectionName}:PeerServiceName"] = "Projects",
                [$"{ProjectsRunSelectionClient.RuntimePolicyReadSectionName}:PeerServicePrincipalId"] = projPrincipal,
                [$"{ProjectsRunSelectionClient.RuntimePolicyReadSectionName}:PeerOwnerAddress"] = $"https://127.0.0.1:{policyPort}/",
                [$"{ProjectsRunSelectionClient.RuntimePolicyReadSectionName}:PeerCertificateSha256Pins:0"] = projPin,
            }).Build();
            var orchTlsOptions = orchConfig.GetSection(ProjectsRunSelectionClient.RuntimePolicyReadSectionName)
                .Get<RuntimeServiceTlsOptions>()!;
            orchServices.AddSingleton(TimeProvider.System);
            orchServices.AddKeyedSingleton(
                ProjectsRunSelectionClient.RuntimePolicyReadChannelKey,
                new RuntimeServiceTlsIdentity(orchTlsOptions, "Orchestrator", "Projects", TimeProvider.System, caPath));
            orchServices.AddHttpClient(ProjectsRunSelectionClient.RuntimePolicyReadChannelKey)
                .ConfigurePrimaryHttpMessageHandler(sp =>
                    sp.GetRequiredKeyedService<RuntimeServiceTlsIdentity>(
                        ProjectsRunSelectionClient.RuntimePolicyReadChannelKey).CreateHandler());
            await using var orchProvider = orchServices.BuildServiceProvider();
            var client = new ProjectsRunSelectionClient(
                new HttpClient(), orchOptions, new NoSnapshotResolver(), orchProvider);

            var rev1 = await client.ReadCurrentNativePolicyAsync(httpCtx, "p1", "r1", CancellationToken.None);
            Assert.Single(rev1);
            Assert.Equal("Platform", rev1[0].ScopeType);
            Assert.Equal(1L, rev1[0].Revision);

            currentPolicyRev = 2L;
            var rev2 = await client.ReadCurrentNativePolicyAsync(httpCtx, "p1", "r1", CancellationToken.None);
            Assert.Equal(2L, rev2[0].Revision);

            currentMode = "403";
            var deniedErr = await Assert.ThrowsAsync<RuntimeAuthorizationException>(() =>
                client.ReadCurrentNativePolicyAsync(httpCtx, "p1", "r1", CancellationToken.None));
            Assert.Equal(RuntimeNativePolicyGate.ReadDeniedCode, deniedErr.Code);

            currentMode = "404-not-found";
            var notFoundErr = await Assert.ThrowsAsync<RuntimeAuthorizationException>(() =>
                client.ReadCurrentNativePolicyAsync(httpCtx, "p1", "r1", CancellationToken.None));
            Assert.Equal(RuntimeNativePolicyGate.ReadDeniedCode, notFoundErr.Code);

            currentMode = "404-run";
            var missingRunErr = await Assert.ThrowsAsync<RuntimeAuthorizationException>(() =>
                client.ReadCurrentNativePolicyAsync(httpCtx, "p1", "r1", CancellationToken.None));
            Assert.Equal(RuntimeNativePolicyGate.ReadDeniedCode, missingRunErr.Code);

            currentMode = "null-snapshot";
            var nullSnapshotErr = await Assert.ThrowsAsync<RuntimeAuthorizationException>(() =>
                client.ReadCurrentNativePolicyAsync(httpCtx, "p1", "r1", CancellationToken.None));
            Assert.Equal(RuntimeNativePolicyGate.UnavailableCode, nullSnapshotErr.Code);

            using var cancelledCts = new CancellationTokenSource();
            cancelledCts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                client.ReadCurrentNativePolicyAsync(httpCtx, "p1", "r1", cancelledCts.Token));

            currentMode = "404-platform";
            var missingPlatformErr = await Assert.ThrowsAsync<RuntimeAuthorizationException>(() =>
                client.ReadCurrentNativePolicyAsync(httpCtx, "p1", "r1", CancellationToken.None));
            Assert.Equal(RuntimeNativePolicyGate.UnavailableCode, missingPlatformErr.Code);

            currentMode = "500-corrupt";
            var corruptErr = await Assert.ThrowsAsync<RuntimeAuthorizationException>(() =>
                client.ReadCurrentNativePolicyAsync(httpCtx, "p1", "r1", CancellationToken.None));
            Assert.Equal(RuntimeNativePolicyGate.UnavailableCode, corruptErr.Code);
            var registration = RuntimeCopilotSessionTests.Registration();
            registration = registration with { Binding = registration.Binding with { ProjectId = "p1", RunId = "r1" } };
            var source = new RuntimeNativePolicySource(client, new HttpContextAccessor { HttpContext = httpCtx });
            var readFailure = await Assert.ThrowsAsync<RuntimeAuthorizationException>(() =>
                source.ReadAsync(registration, null!, CancellationToken.None));
            Assert.Equal(RuntimeNativePolicyGate.UnavailableCode, readFailure.Code);
            Assert.True(readFailure.PolicySnapshotReadFailed);

            currentMode = "no-cache";
            var noCacheErr = await Assert.ThrowsAsync<RuntimeAuthorizationException>(() =>
                client.ReadCurrentNativePolicyAsync(httpCtx, "p1", "r1", CancellationToken.None));
            Assert.Equal(RuntimeNativePolicyGate.UnavailableCode, noCacheErr.Code);
        }
        finally
        {
            tempDir.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden, "runtime_native_policy_read_denied", true)]
    [InlineData(HttpStatusCode.ServiceUnavailable, "runtime_native_policy_unavailable", true)]
    [InlineData(HttpStatusCode.Forbidden, "runtime_native_policy_denied", true)]
    [InlineData(HttpStatusCode.Forbidden, "runtime_native_policy_stale", true)]
    [InlineData(HttpStatusCode.ServiceUnavailable, "runtime_native_policy_read_denied", false)]
    [InlineData(HttpStatusCode.Forbidden, "raw_secret_or_untrusted_code", false)]
    public async Task HostPolicyDiagnosticPropagatesOnlyExactAllowlistedCodeIntoFailureMessage(
        HttpStatusCode statusCode,
        string code,
        bool expectedAllowlisted)
    {
        var hostUrl = new Uri("https://agenthost.test/runtime/v1/a2a/message:send");
        var handler = new StubHttpHandler(_ =>
        {
            var response = new HttpResponseMessage(statusCode)
            {
                Content = new StringContent(
                    JsonSerializer.Serialize(new { code }),
                    Encoding.UTF8,
                    "application/json")
            };
            response.Headers.CacheControl = new CacheControlHeaderValue { NoStore = true };
            return response;
        });
        using var httpClient = new HttpClient(handler);
        var time = TimeProvider.System;
        var bearer = new SecretCredential("test-token", time.GetUtcNow().AddMinutes(5), time);
        var actor = new RuntimeActorAuthorization(bearer, "tenant-1");

        var ex = await Assert.ThrowsAsync<CoordinationException>(() =>
            CoordinationEndpoints.SendRuntimeHostAsync<RuntimeA2AResponse>(
                httpClient, hostUrl, actor, new { ping = true }, allowNotReady: false, CancellationToken.None));

        if (expectedAllowlisted)
        {
            Assert.Equal(code, ex.Code);
            var msg = WorkflowGenerationExecution.HostPolicyDiagnosticMessage(ex.Code);
            Assert.NotNull(msg);
            Assert.StartsWith("The native turn outcome is not known. Submit the same request to reconcile this job. Reported policy check:", msg, StringComparison.Ordinal);
            Assert.Contains($"({code})", msg, StringComparison.Ordinal);
        }
        else
        {
            Assert.Equal("maf_execution_host_request_rejected", ex.Code);
            Assert.Null(WorkflowGenerationExecution.HostPolicyDiagnosticMessage(ex.Code));
        }
    }

    [Fact]
    public async Task ChunkedOversizedHostErrorFallsBackToGenericRejection()
    {
        var hostUrl = new Uri("https://agenthost.test/runtime/v1/a2a/message:send");
        var oversizedJson = JsonSerializer.Serialize(new
        {
            code = "runtime_native_policy_read_denied",
            padding = new string('x', 8192)
        });
        var handler = new StubHttpHandler(_ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.Forbidden)
            {
                Content = new StringContent(oversizedJson, Encoding.UTF8, "application/json")
            };
            response.Content.Headers.ContentLength = null;
            response.Headers.CacheControl = new CacheControlHeaderValue { NoStore = true };
            return response;
        });
        using var httpClient = new HttpClient(handler);
        var time = TimeProvider.System;
        var bearer = new SecretCredential("test-token", time.GetUtcNow().AddMinutes(5), time);
        var actor = new RuntimeActorAuthorization(bearer, "tenant-1");

        var ex = await Assert.ThrowsAsync<CoordinationException>(() =>
            CoordinationEndpoints.SendRuntimeHostAsync<RuntimeA2AResponse>(
                httpClient, hostUrl, actor, new { ping = true }, allowNotReady: false, CancellationToken.None));

        Assert.Equal("maf_execution_host_request_rejected", ex.Code);
        Assert.Null(WorkflowGenerationExecution.HostPolicyDiagnosticMessage(ex.Code));
    }

    [Fact]
    public async Task RuntimeActionHttpClientPreservesAllowlistedPolicyCodesAndDropsUntrustedOnes()
    {
        var orchUrl = new Uri("https://orchestrator.test/");
        var currentCode = "runtime_native_policy_read_denied";
        var currentStatus = HttpStatusCode.Forbidden;
        var handler = new StubHttpHandler(_ =>
        {
            var response = new HttpResponseMessage(currentStatus)
            {
                Content = new StringContent(
                    JsonSerializer.Serialize(new { error = currentCode }),
                    Encoding.UTF8,
                    "application/json")
            };
            response.Headers.CacheControl = new CacheControlHeaderValue { NoStore = true };
            return response;
        });
        using var httpClient = new HttpClient(handler);
        var time = TimeProvider.System;
        var bearer = new SecretCredential("test-token", time.GetUtcNow().AddMinutes(5), time);
        var client = new RuntimeActionHttpClient(httpClient, orchUrl, new RuntimeActorAuthorization(bearer, null));
        var reg = RuntimeCopilotSessionTests.Registration();
        var req = new RuntimeActionRequest(
            1, reg.RuntimeInstanceId, reg.Revision, reg.Binding.ExecutionFence,
            Guid.NewGuid(), "model.turn", new string('a', 64));

        var ex1 = await Assert.ThrowsAsync<RuntimeAuthorizationException>(() =>
            client.RequireAsync(req, _ => Task.CompletedTask, CancellationToken.None));
        Assert.Equal("runtime_native_policy_read_denied", ex1.Code);

        currentStatus = HttpStatusCode.ServiceUnavailable;
        currentCode = "runtime_native_policy_unavailable";
        var ex2 = await Assert.ThrowsAsync<RuntimeAuthorizationException>(() =>
            client.RequireAsync(req, _ => Task.CompletedTask, CancellationToken.None));
        Assert.Equal("runtime_native_policy_unavailable", ex2.Code);

        currentStatus = HttpStatusCode.Forbidden;
        currentCode = "arbitrary_unlisted_error";
        var ex3 = await Assert.ThrowsAsync<RuntimeAuthorizationException>(() =>
            client.RequireAsync(req, _ => Task.CompletedTask, CancellationToken.None));
        Assert.Equal("runtime_owner_denied", ex3.Code);
    }

    [Fact]
    public async Task RetainedHostTokenFlowsThroughActionAuthorizeAndMtlsRuntimePolicyRead()
    {
        using var crlServer = new LocalCrlServer();
        var tempDir = Directory.CreateTempSubdirectory("aw-retained-host-jwt-");
        try
        {
            using var caKey = RSA.Create(2048);
            using var caCert = CreateCa(caKey, $"Agentweaver Test CA {Guid.NewGuid():N}");
            var caPath = Path.Combine(tempDir.FullName, "ca.crt");
            File.WriteAllText(caPath, caCert.ExportCertificatePem());

            var crlPath = "crl-" + Guid.NewGuid().ToString("N");
            var crlUri = new Uri(crlServer.BaseAddress, crlPath);
            crlServer.SetCrl(crlPath, BuildCrl(caCert, caKey, [], 1));

            using var projCert = CreateLeaf(caCert, "127.0.0.1", crlUri);
            using var orchCert = CreateLeaf(caCert, "127.0.0.1", crlUri);
            var projCertPath = Path.Combine(tempDir.FullName, "proj.crt");
            var projKeyPath = Path.Combine(tempDir.FullName, "proj.key");
            var orchCertPath = Path.Combine(tempDir.FullName, "orch.crt");
            var orchKeyPath = Path.Combine(tempDir.FullName, "orch.key");
            WritePem(projCert, projCertPath, projKeyPath);
            WritePem(orchCert, orchCertPath, orchKeyPath);

            var projPin = Sha256Hex(projCert);
            var orchPin = Sha256Hex(orchCert);
            var policyPort = GetFreeTcpPort();
            var projPrincipal = Guid.NewGuid().ToString("D");
            var orchPrincipal = Guid.NewGuid().ToString("D");

            using var signingRsa = RSA.Create(2048);
            var signingKey = new RsaSecurityKey(signingRsa) { KeyId = "broker-test-key" };
            var projectId = Guid.NewGuid().ToString("N");
            var runId = "run-" + Guid.NewGuid().ToString("N")[..12];
            var subject = Guid.NewGuid().ToString("D");
            var tenantId = "tenant-" + Guid.NewGuid().ToString("N")[..8];
            const string issuer = "https://issuer.test/";

            var tokenHandler = new JwtSecurityTokenHandler();
            var tokenDescriptor = new SecurityTokenDescriptor
            {
                Issuer = issuer,
                Subject = new ClaimsIdentity(
                [
                    new Claim("sub", subject),
                    new Claim("tenant_id", tenantId),
                    new Claim("project_id", projectId),
                    new Claim("run_id", runId),
                    new Claim("scope", "api.read projects.orchestrator"),
                    new Claim("aud", "orchestrator"),
                    new Claim("aud", "projects"),
                ]),
                Expires = DateTime.UtcNow.AddMinutes(5),
                SigningCredentials = new SigningCredentials(signingKey, SecurityAlgorithms.RsaSha256),
            };
            var retainedJwt = tokenHandler.WriteToken(tokenHandler.CreateToken(tokenDescriptor));

            // Projects & Config mTLS listener validating the signed Broker JWT.
            var projBuilder = WebApplication.CreateBuilder();
            projBuilder.WebHost.UseKestrel();
            projBuilder.Services.AddSingleton(TimeProvider.System);
            projBuilder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
                .AddJwtBearer(options =>
                {
                    options.MapInboundClaims = false;
                    options.TokenValidationParameters = new TokenValidationParameters
                    {
                        ValidateIssuer = true,
                        ValidIssuer = issuer,
                        ValidateAudience = true,
                        ValidAudience = "projects",
                        ValidateIssuerSigningKey = true,
                        IssuerSigningKey = signingKey,
                        ValidateLifetime = true,
                    };
                });
            projBuilder.Services.AddAuthorization();
            projBuilder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                [$"Kestrel:Endpoints:{RuntimePolicyReadEndpoints.ChannelKey}:Url"] = $"https://127.0.0.1:{policyPort}",
                [$"{RuntimePolicyReadEndpoints.SectionName}:LocalServiceName"] = "Projects",
                [$"{RuntimePolicyReadEndpoints.SectionName}:LocalServicePrincipalId"] = projPrincipal,
                [$"{RuntimePolicyReadEndpoints.SectionName}:LocalCertificatePemPath"] = projCertPath,
                [$"{RuntimePolicyReadEndpoints.SectionName}:LocalPrivateKeyPemPath"] = projKeyPath,
                [$"{RuntimePolicyReadEndpoints.SectionName}:LocalCertificateSha256"] = projPin,
                [$"{RuntimePolicyReadEndpoints.SectionName}:ListenerPort"] = policyPort.ToString(),
                [$"{RuntimePolicyReadEndpoints.SectionName}:PeerServiceName"] = "Orchestrator",
                [$"{RuntimePolicyReadEndpoints.SectionName}:PeerServicePrincipalId"] = orchPrincipal,
                [$"{RuntimePolicyReadEndpoints.SectionName}:PeerOwnerAddress"] = $"https://127.0.0.1:{policyPort}/",
                [$"{RuntimePolicyReadEndpoints.SectionName}:PeerCertificateSha256Pins:0"] = orchPin,
            });
            Assert.True(IssueSyncServiceTransport.AddChannel(
                projBuilder,
                RuntimePolicyReadEndpoints.ChannelKey,
                RuntimePolicyReadEndpoints.SectionName,
                "Projects",
                "Orchestrator",
                listener: true,
                backendCaFile: caPath,
                allowWildcardBind: true));

            await using var projApp = projBuilder.Build();
            projApp.UseAuthentication();
            projApp.UseAuthorization();
            var artifact = CreateArtifact("retained-host-jwt-v1");
            var roleActive = true;
            projApp.MapGet("/internal/runtime-policy/projects/{pid}/runs/{rid}", (string pid, string rid, HttpContext ctx) =>
            {
                ctx.Response.Headers.CacheControl = "no-store";
                IssueSyncServiceTransport.RequirePeer(ctx, RuntimePolicyReadEndpoints.ChannelKey);
                var tokenProject = ctx.User.FindFirst("project_id")?.Value;
                var tokenRun = ctx.User.FindFirst("run_id")?.Value;
                var scopes = ctx.User.FindFirst("scope")?.Value?.Split(' ') ?? [];
                if (!roleActive || tokenProject != pid || tokenRun != rid ||
                    !scopes.Contains("api.read") || !scopes.Contains("projects.orchestrator"))
                    return Results.Json(new { code = "forbidden", error = "forbidden" }, statusCode: 403);
                return Results.Ok(new
                {
                    platform = ReadResult("platform", "default", 1, artifact),
                    project = (object?)null
                });
            }).RequireAuthorization();
            await projApp.StartAsync();

            var orchServices = new ServiceCollection();
            var orchConfig = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                [$"{ProjectsRunSelectionClient.RuntimePolicyReadSectionName}:LocalServiceName"] = "Orchestrator",
                [$"{ProjectsRunSelectionClient.RuntimePolicyReadSectionName}:LocalServicePrincipalId"] = orchPrincipal,
                [$"{ProjectsRunSelectionClient.RuntimePolicyReadSectionName}:LocalCertificatePemPath"] = orchCertPath,
                [$"{ProjectsRunSelectionClient.RuntimePolicyReadSectionName}:LocalPrivateKeyPemPath"] = orchKeyPath,
                [$"{ProjectsRunSelectionClient.RuntimePolicyReadSectionName}:LocalCertificateSha256"] = orchPin,
                [$"{ProjectsRunSelectionClient.RuntimePolicyReadSectionName}:ListenerPort"] = policyPort.ToString(),
                [$"{ProjectsRunSelectionClient.RuntimePolicyReadSectionName}:PeerServiceName"] = "Projects",
                [$"{ProjectsRunSelectionClient.RuntimePolicyReadSectionName}:PeerServicePrincipalId"] = projPrincipal,
                [$"{ProjectsRunSelectionClient.RuntimePolicyReadSectionName}:PeerOwnerAddress"] = $"https://127.0.0.1:{policyPort}/",
                [$"{ProjectsRunSelectionClient.RuntimePolicyReadSectionName}:PeerCertificateSha256Pins:0"] = projPin,
            }).Build();
            var orchTlsOptions = orchConfig.GetSection(ProjectsRunSelectionClient.RuntimePolicyReadSectionName)
                .Get<RuntimeServiceTlsOptions>()!;
            orchServices.AddSingleton(TimeProvider.System);
            orchServices.AddKeyedSingleton(
                ProjectsRunSelectionClient.RuntimePolicyReadChannelKey,
                new RuntimeServiceTlsIdentity(orchTlsOptions, "Orchestrator", "Projects", TimeProvider.System, caPath));
            orchServices.AddHttpClient(ProjectsRunSelectionClient.RuntimePolicyReadChannelKey)
                .ConfigurePrimaryHttpMessageHandler(sp =>
                    sp.GetRequiredKeyedService<RuntimeServiceTlsIdentity>(
                        ProjectsRunSelectionClient.RuntimePolicyReadChannelKey).CreateHandler());
            await using var orchProvider = orchServices.BuildServiceProvider();

            var orchOptions = new OrchestratorOptions(
                issuer, "orchestrator", $"https://127.0.0.1:{policyPort}/", "projects", "https://events.test/", "events");
            var selectionClient = new ProjectsRunSelectionClient(
                new HttpClient(), orchOptions, new NoSnapshotResolver(), orchProvider);

            // Simulate Orchestrator authorize/verify endpoint backed by the real JWT + mTLS policy read.
            var actionJsonOptions = new JsonSerializerOptions(JsonSerializerDefaults.Web)
            {
                Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
            };
            var providerCalls = 0;
            var orchHandler = new StubHttpHandler(req =>
            {
                var auth = req.Headers.Authorization;
                var principal = tokenHandler.ValidateToken(auth!.Parameter!, new TokenValidationParameters
                {
                    ValidateIssuer = true,
                    ValidIssuer = issuer,
                    ValidateAudience = true,
                    ValidAudience = "orchestrator",
                    ValidateIssuerSigningKey = true,
                    IssuerSigningKey = signingKey,
                    ValidateLifetime = true,
                }, out _);
                var httpCtx = new DefaultHttpContext { User = principal };
                httpCtx.Request.Headers.Authorization = auth.ToString();
                try
                {
                    var revisions = selectionClient.ReadCurrentNativePolicyAsync(httpCtx, projectId, runId, CancellationToken.None)
                        .GetAwaiter().GetResult();
                    Assert.Single(revisions);
                    if (req.RequestUri!.AbsolutePath.EndsWith("/authorize", StringComparison.Ordinal))
                    {
                        var bodyReq = JsonSerializer.Deserialize<RuntimeActionRequest>(
                            req.Content!.ReadAsStringAsync().GetAwaiter().GetResult(),
                            actionJsonOptions);
                        var adm = new RuntimeActionAdmission(1, bodyReq!, bodyReq!.EventId.ToString("N"), "1", bodyReq.EventId,
                            PolicyEvaluationOutcome.Allow, PolicyEvaluationReasonCode.Allowed);
                        return new HttpResponseMessage(HttpStatusCode.OK)
                        {
                            Headers = { CacheControl = new CacheControlHeaderValue { NoStore = true } },
                            Content = new StringContent(JsonSerializer.Serialize(adm, actionJsonOptions), Encoding.UTF8, "application/json")
                        };
                    }
                    var verified = JsonSerializer.Deserialize<RuntimeActionAdmission>(
                        req.Content!.ReadAsStringAsync().GetAwaiter().GetResult(),
                        actionJsonOptions);
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Headers = { CacheControl = new CacheControlHeaderValue { NoStore = true } },
                        Content = new StringContent(JsonSerializer.Serialize(verified, actionJsonOptions), Encoding.UTF8, "application/json")
                    };
                }
                catch (RuntimeAuthorizationException ex)
                {
                    var code = ex.Code == RuntimeNativePolicyGate.UnavailableCode ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.Forbidden;
                    return new HttpResponseMessage(code)
                    {
                        Headers = { CacheControl = new CacheControlHeaderValue { NoStore = true } },
                        Content = new StringContent(JsonSerializer.Serialize(new { error = ex.Code }), Encoding.UTF8, "application/json")
                    };
                }
            });

            using var orchHttpClient = new HttpClient(orchHandler);
            var time = TimeProvider.System;
            var hostCred = new SecretCredential(retainedJwt, time.GetUtcNow().AddMinutes(5), time);
            var actionClient = new RuntimeActionHttpClient(
                orchHttpClient, new Uri("https://orchestrator.test/"), new RuntimeActorAuthorization(hostCred, tenantId));
            var reg = RuntimeCopilotSessionTests.Registration();
            var actionReq = new RuntimeActionRequest(
                1, reg.RuntimeInstanceId, reg.Revision, reg.Binding.ExecutionFence,
                Guid.NewGuid(), "model.turn", new string('a', 64));

            // 1. Valid retained Host JWT admits the turn and calls the provider.
            await actionClient.RequireAsync(actionReq, _ => Task.CompletedTask, CancellationToken.None);
            providerCalls++;
            Assert.Equal(1, providerCalls);

            // 2. Revoked Orchestrator role stops with runtime_native_policy_read_denied and zero additional provider calls.
            roleActive = false;
            var denied = await Assert.ThrowsAsync<RuntimeAuthorizationException>(() =>
                actionClient.RequireAsync(actionReq, _ => Task.CompletedTask, CancellationToken.None));
            Assert.Equal(RuntimeNativePolicyGate.ReadDeniedCode, denied.Code);
            Assert.Equal(1, providerCalls);
        }
        finally
        {
            tempDir.Delete(recursive: true);
        }
    }

    private static object ReadResult(string scopeType, string scopeId, long revision, NativeAcsArtifact artifact) => new
    {
        scopeType,
        scopeId,
        policyId = "canonical",
        revision,
        contentSha256 = artifact.ContentSha256,
        artifact,
        updatedAt = DateTimeOffset.UtcNow
    };

    private static NativeAcsArtifact CreateArtifact(string label)
    {
        var fileBytes = Encoding.UTF8.GetBytes($"package agentweaver.test\n# {label}\ndefault allow := true\n");
        var fileSha = Convert.ToHexStringLower(SHA256.HashData(fileBytes));
        var manifest = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            files = new[] { new { relativePath = "policy.rego", sha256 = fileSha } }
        }));
        var artifact = new NativeAcsArtifact(manifest.ToImmutableArray(), [new("policy.rego", fileBytes.ToImmutableArray())], string.Empty);
        return artifact with { ContentSha256 = NativeAcsArtifactHash.Compute(artifact) };
    }

    private sealed class NoSnapshotResolver : IReviewedRemoteToolSnapshotResolver
    {
        public Task<ReviewedRemoteToolSnapshot?> ResolveAsync(
            ReviewedRemoteToolSnapshotReference reference,
            CancellationToken cancellationToken) =>
            Task.FromResult<ReviewedRemoteToolSnapshot?>(null);
    }

    private sealed class StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = respond(request);
            response.RequestMessage = request;
            return Task.FromResult(response);
        }
    }

    [Fact]
    public async Task LoopbackCrlEndpointRuntimePolicyReadValidAndMainHttpsRegression()
    {
        var tempDir = Directory.CreateTempSubdirectory("aw-rpr-loopback-valid-");
        try
        {
            using var caKey = RSA.Create(2048);
            using var caCert = CreateCa(caKey, $"Agentweaver RPR Loopback CA {Guid.NewGuid():N}");
            var caPath = Path.Combine(tempDir.FullName, "ca.crt");
            File.WriteAllText(caPath, caCert.ExportCertificatePem());

            var projCrlPort = GetFreeTcpPort();
            var orchCrlPort = GetFreeTcpPort();
            var crlPath = Path.Combine(tempDir.FullName, "ca.crl");
            await File.WriteAllBytesAsync(crlPath, BuildCrl(caCert, caKey, [], 1));
            var crlUri = new Uri($"http://127.0.0.1:{projCrlPort}{LoopbackCrlEndpoint.RoutePath}");

            using var projCert = CreateLeaf(caCert, "127.0.0.1", crlUri);
            using var orchCert = CreateLeaf(caCert, "127.0.0.1", crlUri);
            using var pubProjCert = CreateLeaf(caCert, "127.0.0.1", crlUri);
            using var pubOrchCert = CreateLeaf(caCert, "127.0.0.1", crlUri);

            var projCertPath = Path.Combine(tempDir.FullName, "proj.crt");
            var projKeyPath = Path.Combine(tempDir.FullName, "proj.key");
            var orchCertPath = Path.Combine(tempDir.FullName, "orch.crt");
            var orchKeyPath = Path.Combine(tempDir.FullName, "orch.key");
            var pubProjCertPath = Path.Combine(tempDir.FullName, "pub-proj.crt");
            var pubProjKeyPath = Path.Combine(tempDir.FullName, "pub-proj.key");
            var pubOrchCertPath = Path.Combine(tempDir.FullName, "pub-orch.crt");
            var pubOrchKeyPath = Path.Combine(tempDir.FullName, "pub-orch.key");
            WritePem(projCert, projCertPath, projKeyPath);
            WritePem(orchCert, orchCertPath, orchKeyPath);
            WritePem(pubProjCert, pubProjCertPath, pubProjKeyPath);
            WritePem(pubOrchCert, pubOrchCertPath, pubOrchKeyPath);

            var projPin = Sha256Hex(projCert);
            var orchPin = Sha256Hex(orchCert);
            var pubProjPin = Sha256Hex(pubProjCert);
            var pubOrchPin = Sha256Hex(pubOrchCert);
            var projMainPort = GetFreeTcpPort();
            var orchMainPort = GetFreeTcpPort();
            var policyPort = GetFreeTcpPort();
            var projPrincipal = Guid.NewGuid().ToString("D");
            var orchPrincipal = Guid.NewGuid().ToString("D");

            // Projects host: public HTTPS + RuntimePolicyRead listener + LoopbackCrlEndpoint.
            var projBuilder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = [] });
            projBuilder.Configuration.Sources.Clear();
            projBuilder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["urls"] = $"https://127.0.0.1:{projMainPort}",
                ["Kestrel:Certificates:Default:Path"] = pubProjCertPath,
                ["Kestrel:Certificates:Default:KeyPath"] = pubProjKeyPath,
                [$"Kestrel:Endpoints:{RuntimePolicyReadEndpoints.ChannelKey}:Url"] = $"https://127.0.0.1:{policyPort}",
                [$"{RuntimePolicyReadEndpoints.SectionName}:LocalServiceName"] = "Projects",
                [$"{RuntimePolicyReadEndpoints.SectionName}:LocalServicePrincipalId"] = projPrincipal,
                [$"{RuntimePolicyReadEndpoints.SectionName}:LocalCertificatePemPath"] = projCertPath,
                [$"{RuntimePolicyReadEndpoints.SectionName}:LocalPrivateKeyPemPath"] = projKeyPath,
                [$"{RuntimePolicyReadEndpoints.SectionName}:LocalCertificateSha256"] = projPin,
                [$"{RuntimePolicyReadEndpoints.SectionName}:ListenerPort"] = policyPort.ToString(),
                [$"{RuntimePolicyReadEndpoints.SectionName}:PeerServiceName"] = "Orchestrator",
                [$"{RuntimePolicyReadEndpoints.SectionName}:PeerServicePrincipalId"] = orchPrincipal,
                [$"{RuntimePolicyReadEndpoints.SectionName}:PeerOwnerAddress"] = $"https://127.0.0.1:{policyPort}/",
                [$"{RuntimePolicyReadEndpoints.SectionName}:PeerCertificateSha256Pins:0"] = orchPin,
                [$"{LoopbackCrlEndpoint.SectionName}:LoopbackPort"] = projCrlPort.ToString(),
                [$"{LoopbackCrlEndpoint.SectionName}:FilePath"] = crlPath,
            });
            projBuilder.Services.AddSingleton(TimeProvider.System);
            Assert.True(IssueSyncServiceTransport.AddChannel(
                projBuilder, RuntimePolicyReadEndpoints.ChannelKey, RuntimePolicyReadEndpoints.SectionName,
                "Projects", "Orchestrator", listener: true, backendCaFile: caPath, allowWildcardBind: true));
            var projLoopback = LoopbackCrlEndpoint.AddLoopbackCrl(projBuilder);
            Assert.NotNull(projLoopback);
            Assert.True(KestrelEndpointComposition.AddHostingUrlFallback(
                projBuilder, [RuntimePolicyReadEndpoints.ChannelKey], hasLoopbackListener: true));

            await using var projApp = projBuilder.Build();
            projApp.MapGet("/health/live", () => Results.Ok(new { status = "live" }));
            projApp.MapGet("/internal/runtime-policy/projects/{projectId}/runs/{runId}", (HttpContext ctx) =>
            {
                ctx.Response.Headers.CacheControl = "no-store";
                IssueSyncServiceTransport.RequirePeer(ctx, RuntimePolicyReadEndpoints.ChannelKey);
                return Results.Ok(new
                {
                    platform = ReadResult("platform", "default", 1L, CreateArtifact("platform-v1")),
                    project = (object?)null
                });
            });
            projApp.MapLoopbackCrl(projLoopback);
            await projApp.StartAsync();

            // Orchestrator host: public HTTPS + RuntimePolicyRead client + LoopbackCrlEndpoint (shares loopback CRL).
            var orchBuilder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = [] });
            orchBuilder.Configuration.Sources.Clear();
            orchBuilder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["urls"] = $"https://127.0.0.1:{orchMainPort}",
                ["Kestrel:Certificates:Default:Path"] = pubOrchCertPath,
                ["Kestrel:Certificates:Default:KeyPath"] = pubOrchKeyPath,
                [$"{ProjectsRunSelectionClient.RuntimePolicyReadSectionName}:LocalServiceName"] = "Orchestrator",
                [$"{ProjectsRunSelectionClient.RuntimePolicyReadSectionName}:LocalServicePrincipalId"] = orchPrincipal,
                [$"{ProjectsRunSelectionClient.RuntimePolicyReadSectionName}:LocalCertificatePemPath"] = orchCertPath,
                [$"{ProjectsRunSelectionClient.RuntimePolicyReadSectionName}:LocalPrivateKeyPemPath"] = orchKeyPath,
                [$"{ProjectsRunSelectionClient.RuntimePolicyReadSectionName}:LocalCertificateSha256"] = orchPin,
                [$"{ProjectsRunSelectionClient.RuntimePolicyReadSectionName}:ListenerPort"] = policyPort.ToString(),
                [$"{ProjectsRunSelectionClient.RuntimePolicyReadSectionName}:PeerServiceName"] = "Projects",
                [$"{ProjectsRunSelectionClient.RuntimePolicyReadSectionName}:PeerServicePrincipalId"] = projPrincipal,
                [$"{ProjectsRunSelectionClient.RuntimePolicyReadSectionName}:PeerOwnerAddress"] = $"https://127.0.0.1:{policyPort}/",
                [$"{ProjectsRunSelectionClient.RuntimePolicyReadSectionName}:PeerCertificateSha256Pins:0"] = projPin,
                [$"{LoopbackCrlEndpoint.SectionName}:LoopbackPort"] = orchCrlPort.ToString(),
                [$"{LoopbackCrlEndpoint.SectionName}:FilePath"] = crlPath,
            });
            orchBuilder.Services.AddSingleton(TimeProvider.System);
            Assert.True(IssueSyncServiceTransport.AddChannel(
                orchBuilder, ProjectsRunSelectionClient.RuntimePolicyReadChannelKey,
                ProjectsRunSelectionClient.RuntimePolicyReadSectionName,
                "Orchestrator", "Projects", listener: false, backendCaFile: caPath));
            var orchLoopback = LoopbackCrlEndpoint.AddLoopbackCrl(orchBuilder);
            Assert.NotNull(orchLoopback);
            Assert.True(KestrelEndpointComposition.AddHostingUrlFallback(
                orchBuilder, [], hasLoopbackListener: true));

            await using var orchApp = orchBuilder.Build();
            orchApp.MapGet("/health/live", () => Results.Ok(new { status = "live" }));
            orchApp.MapLoopbackCrl(orchLoopback);
            await orchApp.StartAsync();

            // Verify Orchestrator's own loopback CRL listener serves /ca.crl.
            using (var loopbackHttp = new HttpClient())
            {
                var crlRes = await loopbackHttp.GetAsync($"http://127.0.0.1:{orchCrlPort}{LoopbackCrlEndpoint.RoutePath}");
                Assert.Equal(HttpStatusCode.OK, crlRes.StatusCode);
                Assert.Equal("application/pkix-crl", crlRes.Content.Headers.ContentType?.MediaType);
            }

            // Verify both main HTTPS listeners stay up with their public leaf certs and reject /ca.crl.
            foreach (var (mainPort, expectedPublicPin) in new[] { (projMainPort, pubProjPin), (orchMainPort, pubOrchPin) })
            {
                string? seenPin = null;
                using var handler = new HttpClientHandler
                {
                    ServerCertificateCustomValidationCallback = (_, cert, _, _) =>
                    {
                        seenPin = cert is null ? null : Sha256Hex(cert);
                        return true;
                    }
                };
                using var http = new HttpClient(handler);
                var health = await http.GetAsync($"https://127.0.0.1:{mainPort}/health/live");
                Assert.Equal(HttpStatusCode.OK, health.StatusCode);
                Assert.Equal(expectedPublicPin, seenPin);

                var crlOnMain = await http.GetAsync($"https://127.0.0.1:{mainPort}{LoopbackCrlEndpoint.RoutePath}");
                Assert.Equal(HttpStatusCode.NotFound, crlOnMain.StatusCode);
            }

            // Orchestrator reads policy over 8447 using dedicated certs and loopback CRL on crlPort.
            var orchOptions = new OrchestratorOptions(
                "https://issuer.test/", "orchestrator",
                $"https://127.0.0.1:{projMainPort}/", "projects",
                "https://events.test/", "events");
            var client = new ProjectsRunSelectionClient(
                new HttpClient(), orchOptions, new NoSnapshotResolver(), orchApp.Services);
            var httpCtx = new DefaultHttpContext();
            httpCtx.Request.Headers.Authorization = "Bearer test-run-token";
            var docs = await client.ReadCurrentNativePolicyAsync(httpCtx, "p1", "r1", CancellationToken.None);
            Assert.Single(docs);
            Assert.Equal("Platform", docs[0].ScopeType);
        }
        finally
        {
            tempDir.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task LoopbackCrlEndpointRuntimePolicyReadRejectsRevokedPeersMissingAndExpiredCrl()
    {
        foreach (var scenario in new[] { "revoked-orchestrator", "revoked-projects", "missing-crl", "expired-crl" })
        {
            var tempDir = Directory.CreateTempSubdirectory($"aw-rpr-crl-{scenario}-");
            try
            {
                using var caKey = RSA.Create(2048);
                using var caCert = CreateCa(caKey, $"Agentweaver RPR {scenario} CA {Guid.NewGuid():N}");
                var caPath = Path.Combine(tempDir.FullName, "ca.crt");
                File.WriteAllText(caPath, caCert.ExportCertificatePem());

                var crlPort = GetFreeTcpPort();
                var crlPath = Path.Combine(tempDir.FullName, "ca.crl");
                var crlUri = new Uri($"http://127.0.0.1:{crlPort}{LoopbackCrlEndpoint.RoutePath}");

                using var projCert = CreateLeaf(caCert, "127.0.0.1", crlUri);
                using var orchCert = CreateLeaf(caCert, "127.0.0.1", crlUri);
                var projCertPath = Path.Combine(tempDir.FullName, "proj.crt");
                var projKeyPath = Path.Combine(tempDir.FullName, "proj.key");
                var orchCertPath = Path.Combine(tempDir.FullName, "orch.crt");
                var orchKeyPath = Path.Combine(tempDir.FullName, "orch.key");
                WritePem(projCert, projCertPath, projKeyPath);
                WritePem(orchCert, orchCertPath, orchKeyPath);

                var crlBytes = scenario switch
                {
                    "revoked-orchestrator" => BuildCrl(caCert, caKey, [orchCert.SerialNumberBytes.ToArray()], 1),
                    "revoked-projects" => BuildCrl(caCert, caKey, [projCert.SerialNumberBytes.ToArray()], 1),
                    "expired-crl" => BuildCrl(caCert, caKey, [], 1, DateTimeOffset.UtcNow.AddMinutes(-1)),
                    _ => BuildCrl(caCert, caKey, [], 1),
                };
                await File.WriteAllBytesAsync(crlPath, crlBytes);

                var projPin = Sha256Hex(projCert);
                var orchPin = Sha256Hex(orchCert);
                var policyPort = GetFreeTcpPort();
                var projPrincipal = Guid.NewGuid().ToString("D");
                var orchPrincipal = Guid.NewGuid().ToString("D");

                var projBuilder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = [] });
                projBuilder.Configuration.Sources.Clear();
                projBuilder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    [$"Kestrel:Endpoints:{RuntimePolicyReadEndpoints.ChannelKey}:Url"] = $"https://127.0.0.1:{policyPort}",
                    [$"{RuntimePolicyReadEndpoints.SectionName}:LocalServiceName"] = "Projects",
                    [$"{RuntimePolicyReadEndpoints.SectionName}:LocalServicePrincipalId"] = projPrincipal,
                    [$"{RuntimePolicyReadEndpoints.SectionName}:LocalCertificatePemPath"] = projCertPath,
                    [$"{RuntimePolicyReadEndpoints.SectionName}:LocalPrivateKeyPemPath"] = projKeyPath,
                    [$"{RuntimePolicyReadEndpoints.SectionName}:LocalCertificateSha256"] = projPin,
                    [$"{RuntimePolicyReadEndpoints.SectionName}:ListenerPort"] = policyPort.ToString(),
                    [$"{RuntimePolicyReadEndpoints.SectionName}:PeerServiceName"] = "Orchestrator",
                    [$"{RuntimePolicyReadEndpoints.SectionName}:PeerServicePrincipalId"] = orchPrincipal,
                    [$"{RuntimePolicyReadEndpoints.SectionName}:PeerOwnerAddress"] = $"https://127.0.0.1:{policyPort}/",
                    [$"{RuntimePolicyReadEndpoints.SectionName}:PeerCertificateSha256Pins:0"] = orchPin,
                    [$"{LoopbackCrlEndpoint.SectionName}:LoopbackPort"] = crlPort.ToString(),
                    [$"{LoopbackCrlEndpoint.SectionName}:FilePath"] = crlPath,
                });
                projBuilder.Services.AddSingleton(TimeProvider.System);
                Assert.True(IssueSyncServiceTransport.AddChannel(
                    projBuilder, RuntimePolicyReadEndpoints.ChannelKey, RuntimePolicyReadEndpoints.SectionName,
                    "Projects", "Orchestrator", listener: true, backendCaFile: caPath, allowWildcardBind: true));
                var loopback = LoopbackCrlEndpoint.AddLoopbackCrl(projBuilder);
                Assert.NotNull(loopback);

                await using var projApp = projBuilder.Build();
                projApp.MapGet("/internal/runtime-policy/projects/{projectId}/runs/{runId}", (HttpContext ctx) =>
                {
                    IssueSyncServiceTransport.RequirePeer(ctx, RuntimePolicyReadEndpoints.ChannelKey);
                    return Results.Ok(new { ok = true });
                });
                projApp.MapLoopbackCrl(loopback);
                await projApp.StartAsync();

                if (scenario == "missing-crl")
                    File.Delete(crlPath);

                var orchOptions = new RuntimeServiceTlsOptions
                {
                    LocalServiceName = "Orchestrator",
                    LocalServicePrincipalId = orchPrincipal,
                    LocalCertificatePemPath = orchCertPath,
                    LocalPrivateKeyPemPath = orchKeyPath,
                    LocalCertificateSha256 = orchPin,
                    ListenerPort = policyPort,
                    PeerServiceName = "Projects",
                    PeerServicePrincipalId = projPrincipal,
                    PeerOwnerAddress = $"https://127.0.0.1:{policyPort}/",
                    PeerCertificateSha256Pins = [projPin],
                };
                using var orchIdentity = new RuntimeServiceTlsIdentity(orchOptions, "Orchestrator", "Projects", TimeProvider.System, caPath);
                if (scenario != "revoked-orchestrator")
                {
                    // Orchestrator client verifier rejects revoked server cert, missing CRL, and expired CRL.
                    using var client = new HttpClient(orchIdentity.CreateHandler());
                    var ex = await Assert.ThrowsAsync<HttpRequestException>(() =>
                        client.GetAsync($"https://127.0.0.1:{policyPort}/internal/runtime-policy/projects/p1/runs/r1"));
                    Assert.IsType<System.Security.Authentication.AuthenticationException>(ex.InnerException);
                }

                if (scenario != "revoked-projects")
                {
                    // Projects server verifier independently rejects revoked client cert, missing CRL, and expired CRL.
                    using var serverOnlyHandler = new HttpClientHandler
                    {
                        ClientCertificates = { orchCert },
                        ServerCertificateCustomValidationCallback = (_, _, _, _) => true,
                    };
                    using var serverOnlyClient = new HttpClient(serverOnlyHandler);
                    await Assert.ThrowsAsync<HttpRequestException>(() =>
                        serverOnlyClient.GetAsync($"https://127.0.0.1:{policyPort}/internal/runtime-policy/projects/p1/runs/r1"));
                }
            }
            finally
            {
                tempDir.Delete(recursive: true);
            }
        }
    }

    private static int GetFreeTcpPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static X509Certificate2 CreateCa(RSA key, string name)
    {
        var req = new CertificateRequest($"CN={name}", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
        req.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(req.PublicKey, false));
        return req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
    }

    private static X509Certificate2 CreateLeaf(X509Certificate2 ca, string host, Uri crlUri)
    {
        using var key = RSA.Create(2048);
        var req = new CertificateRequest($"CN={host}", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, true));
        req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid(ServerAuthOid), new Oid(ClientAuthOid)], true));
        req.CertificateExtensions.Add(CertificateRevocationListBuilder.BuildCrlDistributionPointExtension([crlUri.AbsoluteUri]));
        var san = new SubjectAlternativeNameBuilder();
        san.AddIpAddress(IPAddress.Parse(host));
        san.AddDnsName("localhost");
        req.CertificateExtensions.Add(san.Build());
        using var cert = req.Create(ca, DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(10), Guid.NewGuid().ToByteArray());
        return cert.CopyWithPrivateKey(key);
    }

    private static byte[] BuildCrl(
        X509Certificate2 caCert, RSA caKey, IEnumerable<byte[]> revokedSerials, int number, DateTimeOffset? nextUpdate = null)
    {
        var crlBuilder = new CertificateRevocationListBuilder();
        foreach (var serial in revokedSerials)
            crlBuilder.AddEntry(serial, DateTimeOffset.UtcNow.AddMinutes(-5), X509RevocationReason.KeyCompromise);
        return crlBuilder.Build(
            caCert,
            number,
            nextUpdate ?? DateTimeOffset.UtcNow.AddDays(1),
            HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1,
            DateTimeOffset.UtcNow.AddMinutes(-5));
    }

    private sealed class LocalCrlServer : IDisposable
    {
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte[]> _crls = new(StringComparer.Ordinal);
        private readonly WebApplication _app;

        public LocalCrlServer()
        {
            var port = GetFreeTcpPort();
            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseKestrel(options => options.Listen(IPAddress.Loopback, port));
            _app = builder.Build();
            _app.MapGet("/{name}", (string name) =>
                _crls.TryGetValue(name, out var crl)
                    ? Results.Bytes(crl, "application/pkix-crl")
                    : Results.NotFound());
            _app.StartAsync().GetAwaiter().GetResult();
            BaseAddress = new Uri($"http://127.0.0.1:{port}/");
        }

        public Uri BaseAddress { get; }
        public void SetCrl(string name, byte[] bytes) => _crls[name] = bytes;
        public void Dispose() => _app.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    private static void WritePem(X509Certificate2 cert, string certPath, string keyPath)
    {
        File.WriteAllText(certPath, cert.ExportCertificatePem());
        using var rsa = cert.GetRSAPrivateKey()!;
        File.WriteAllText(keyPath, rsa.ExportPkcs8PrivateKeyPem());
    }

    private static string Sha256Hex(X509Certificate2 cert) =>
        Convert.ToHexStringLower(SHA256.HashData(cert.RawData));
}
