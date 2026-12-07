using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Agentweaver.Abstractions;
using Agentweaver.Cli;
using Agentweaver.Cli.Auth;
using Agentweaver.Cli.Api;

namespace Agentweaver.Cli.Tests;

[Collection(CliEnvironmentCollection.Name)]
public sealed class GatewayClientTests
{
    [Theory]
    [InlineData("readRunStatus", 70)]
    [InlineData("readSessionStatus", 70)]
    [InlineData("readSessionTree", 30)]
    [InlineData(null, 30)]
    [InlineData("dispatchCoordinatorExecution", 600)]
    public void OperationSelectionUsesTheBoundedCliDeadline(string? operationId, int timeoutSeconds)
    {
        Assert.Equal(
            TimeSpan.FromSeconds(timeoutSeconds),
            GatewayClient.OperationRequestTimeout(operationId, TimeSpan.FromSeconds(30)));
    }

    private const string SelectionCodeHeader = "X-Agentweaver-Team-Sync-Selection";
    private static readonly CliIdentity RunIdentity = new(
        new CliTarget(
            new Uri("https://gateway.example/"),
            new Uri("https://identity.example/"),
            "agentweaver-cli",
            "https://gateway.example/",
            "tenant-1"),
        ["openid", "api.read", "offline_access", "projects.orchestrator"],
        "project-1",
        "run-1");
    private static readonly CliIdentity UnboundOrchestratorIdentity = RunIdentity with
    {
        Scopes = ["openid", "api.read", "offline_access", "projects.orchestrator"],
        ProjectId = null,
        RunId = null,
    };

    [Fact]
    public async Task DiscoveryAndInvocationUseTheLiveCatalogAndSeparateBoundCredentials()
    {
        var handler = new TestGatewayHandler();
        using var http = new HttpClient(handler);
        var authentication = new TestAuthentication();
        var client = new GatewayClient(http, RunIdentity, authentication);

        var catalog = await client.DiscoverAsync(CancellationToken.None);
        Assert.Equal("3.1.0", catalog["openapi"]!.GetValue<string>());
        Assert.Contains(
            catalog["paths"]!.AsObject().Select(item => item.Key),
            path => path.Contains("/projects/{projectId}/casting/proposals", StringComparison.Ordinal));

        var response = await client.InvokeAsync(
            "formulateCastingProposal",
            new GatewayInvocation(
                new Dictionary<string, string> { ["projectId"] = "project-1" },
                new Dictionary<string, string> { ["runId"] = "run-1", ["count"] = "2" },
                JsonNode.Parse("""{"projectId":"project-1","runId":"run-1"}"""),
                new Dictionary<string, string>(StringComparer.Ordinal) { ["idempotency-key"] = "cli-test-1" }),
            CancellationToken.None);

        Assert.Equal(201, response.Status);
        Assert.Equal("created", response.Body?["result"]?.GetValue<string>());
        Assert.Contains("formulateCastingProposal", client.Calls
            .Select(call => call["operationId"]?.GetValue<string>())
            .Where(value => value is not null));
        Assert.Contains("run-bearer", authentication.RequestedBearers);
        Assert.Contains("writer-bearer", authentication.RequestedBearers);
        Assert.Contains(handler.Requests, request =>
            request.Path.Contains("/projects/project-1/casting/proposals", StringComparison.Ordinal) &&
            request.Query == "?count=2&runId=run-1" &&
            request.Authorization == "Bearer run-bearer" &&
            request.ProjectAuthorization == "Bearer writer-bearer" &&
            request.Tenant == "tenant-1");
    }

    private const string TurnEventId = "c57eb1b9-6e32-4a0e-aa77-0770989753e5";
    private const string TurnRequestPath = "/api/v1/projects/project-1/runs/run-1/sessions/child-1/turns/" + TurnEventId;
    private const string PrivateTurnText = "private sentinel apiKey=not-for-output e\u0301 🌍 \uFFFD\r\n  ";
    private static readonly SessionTurnContent OwnerTurn = new(
        Guid.Parse(TurnEventId), new SessionIdentity("project-1", "run-1", "child-1"), PrivateTurnText);

    [Fact]
    public async Task TurnDigestDescribeIncludesInheritedRequirementsAndOwnerResponse()
    {
        const string path = "/api/v1/projects/{projectId}/runs/{runId}/sessions/{sessionId}/turns/{eventId}";
        var catalog = JsonNode.Parse(await ReadEmittedCatalogAsync())!.AsObject();
        catalog["paths"]![path]!["parameters"] = JsonNode.Parse(
            """[{"name":"partition","in":"query","required":true,"schema":{"type":"string"}}]""");
        var handler = new TestGatewayHandler { EmittedCatalog = catalog.ToJsonString() };
        using var http = new HttpClient(handler);
        using var output = new StringWriter();
        var code = await CliApplication.RunAsync(
            ["api", "describe", "readSessionTurnContent", "--gateway-url", "https://gateway.example/"],
            new CliRuntimeOptions(HttpClient: http, Output: output));

        Assert.Equal(0, code);
        var description = JsonNode.Parse(output.ToString())!;
        Assert.Equal(path, description["path"]!.GetValue<string>());
        Assert.Equal("GET", description["method"]!.GetValue<string>());
        Assert.Equal("#/components/schemas/SessionTurnContent",
            description["responses"]!["200"]!["content"]!["application/json"]!["schema"]!["$ref"]!.GetValue<string>());
        Assert.Contains(description["parameters"]!.AsArray(), parameter =>
            parameter?["name"]?.GetValue<string>() == "partition" &&
            parameter["in"]?.GetValue<string>() == "query" &&
            parameter["required"]?.GetValue<bool>() == true);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task TurnDigestHashesOwnerTextAndNeverRecordsTheRead()
    {
        var catalog = await ReadEmittedCatalogAsync();
        foreach (var options in new JsonSerializerOptions[]
        {
            new(JsonSerializerDefaults.Web),
            new(JsonSerializerDefaults.Web) { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping },
        })
        foreach (var text in new[] { PrivateTurnText, PrivateTurnText.Normalize(),
            PrivateTurnText.Replace("\r\n", "\n"), PrivateTurnText.TrimEnd() })
        {
            var handler = new TestGatewayHandler
            {
                EmittedCatalog = catalog,
                TurnResponse = () => TurnJson(JsonSerializer.Serialize(OwnerTurn with { Text = text }, options)),
            };
            var (code, output, error, client) = await RunTurnDigestAsync(handler);
            Assert.Equal(0, code);
            Assert.Empty(error);
            Assert.Empty(client.Calls);
            var result = JsonNode.Parse(output)!.AsObject();
            Assert.Equal(5, result.Count);
            Assert.Equal("project-1", result["projectId"]!.GetValue<string>());
            Assert.Equal("run-1", result["runId"]!.GetValue<string>());
            Assert.Equal("child-1", result["sessionId"]!.GetValue<string>());
            Assert.Equal(TurnEventId, result["eventId"]!.GetValue<string>());
            Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text))),
                result["contentSha256"]!.GetValue<string>());
            Assert.DoesNotContain("private sentinel", output, StringComparison.Ordinal);
            Assert.Equal(3, handler.Requests.Count);
            Assert.Equal("/api/v1/authorization/context", handler.Requests[1].Path);
            foreach (var request in handler.Requests.Skip(1))
            {
                Assert.Equal("GET", request.Method);
                Assert.Equal("Bearer run-bearer", request.Authorization);
                Assert.Equal("tenant-1", request.Tenant);
                Assert.Empty(request.Query);
                Assert.Null(request.ProjectAuthorization);
            }
            Assert.Equal(TurnRequestPath, handler.Requests[2].Path);
        }
    }

    [Fact]
    public async Task TurnDigestRejectsInvalidOwnerResponsesWithNoOutputOrEvidence()
    {
        var catalog = await ReadEmittedCatalogAsync();
        var json = JsonSerializer.Serialize(OwnerTurn, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var badUtf8 = Encoding.UTF8.GetBytes(json);
        badUtf8[json.IndexOf("private sentinel", StringComparison.Ordinal)] = 0xff;
        foreach (var response in new Func<HttpResponseMessage>[]
        {
            () => TurnJson(json.Replace("\"project-1\"", "\"private project sentinel\"")),
            () => TurnJson(json.Replace("\"run-1\"", "\"private run sentinel\"")),
            () => TurnJson(json.Replace("\"child-1\"", "\"private session sentinel\"")),
            () => TurnJson(json.Replace(TurnEventId, "b51fcc38-c02b-4b4a-a36e-349f7cfe577b")),
            () => TurnJson(json[..^1]),
            () => TurnJson(json[..^1] + ""","text":"private duplicate sentinel"}"""),
            () => TurnJson(json.Replace("private sentinel", @"\uD800private sentinel")),
            () => TurnJson(json.Replace("private sentinel", @"\uDC00private sentinel")),
            () => TurnBytes(new ByteArrayContent(badUtf8)),
            () => TurnJson(json, HttpStatusCode.Forbidden),
            () => TurnJson(json, HttpStatusCode.NotFound),
            () => TurnJson(json, HttpStatusCode.Accepted),
            () => TurnBytes(new StreamContent(new BlockingReadStream(["data: private sentinel\n\n"])), "text/event-stream"),
            () => TurnBytes(new StreamContent(new BlockingReadStream([json[..^1]]))),
        })
        {
            var handler = new TestGatewayHandler { EmittedCatalog = catalog, TurnResponse = response };
            var (code, output, error, client) = await RunTurnDigestAsync(handler);
            Assert.Equal(TurnRequestPath, handler.Requests.Last().Path);
            Assert.Equal(1, code);
            Assert.Empty(output);
            Assert.Equal("Could not read the turn content digest.", error.TrimEnd());
            Assert.Empty(client.Calls);
        }
    }

    [Fact]
    public async Task TurnDigestRejectsUnsuitableArgumentsBeforeDiscoveryAndFixesPreflightErrors()
    {
        foreach (var args in new string[][]
        {
            ["--body", "private sentinel"], ["--query", "private=sentinel"],
            ["--header", "X-Private=sentinel"], ["--output", "private sentinel"],
            ["--path", "projectId=private sentinel"], ["private sentinel"],
            ["--turn-content-sha256"],
        })
        {
            var handler = new TestGatewayHandler();
            var (code, output, error, client) = await RunTurnDigestAsync(handler, args);
            Assert.Equal(1, code);
            Assert.Empty(output);
            Assert.Equal("Could not read the turn content digest.", error.TrimEnd());
            Assert.Empty(handler.Requests);
            Assert.Empty(client.Calls);
        }
        foreach (var selectors in new[] { ("other-project", "run-1"), ("project-1", "other-run") })
        {
            var handler = new TestGatewayHandler();
            var result = await RunTurnDigestAsync(handler, projectPath: selectors.Item1, runPath: selectors.Item2);
            Assert.Equal(1, result.Code);
            Assert.Empty(result.Output);
            Assert.Equal("Could not read the turn content digest.", result.Error.TrimEnd());
            Assert.Empty(handler.Requests);
        }
        var catalog = await ReadEmittedCatalogAsync();
        var denied = new TestGatewayHandler { EmittedCatalog = catalog, DenyTurnPreflight = true };
        var rejected = await RunTurnDigestAsync(denied);
        Assert.Equal(1, rejected.Code);
        Assert.Empty(rejected.Output);
        Assert.Equal("Could not read the turn content digest.", rejected.Error.TrimEnd());
        Assert.Empty(rejected.Client.Calls);
        Assert.DoesNotContain(denied.Requests, item => item.Path == TurnRequestPath);
    }

    private static async Task<string> ReadEmittedCatalogAsync()
    {
        await using var gateway = await GatewayOpenApiParityTests.StartGatewayAsync();
        using var http = new HttpClient();
        return await http.GetStringAsync(new Uri(new Uri(gateway.Urls.Single()), "/openapi/v1.json"));
    }

    private static HttpResponseMessage TurnJson(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static HttpResponseMessage TurnBytes(HttpContent content, string mediaType = "application/json")
    {
        content.Headers.ContentType = new MediaTypeHeaderValue(mediaType);
        return new(HttpStatusCode.OK) { Content = content };
    }

    private static async Task<(int Code, string Output, string Error, GatewayClient Client)> RunTurnDigestAsync(
        TestGatewayHandler handler, string[]? extra = null, string projectPath = "project-1", string runPath = "run-1")
    {
        using var http = new HttpClient(handler);
        using var output = new StringWriter();
        using var error = new StringWriter();
        var client = new GatewayClient(http, RunIdentity, new TestAuthentication(), TimeSpan.FromSeconds(1));
        var code = await CliApplication.RunAsync(
        [
            "api", "invoke", "readSessionTurnContent", "--turn-content-sha256",
            "--scope", "projects.orchestrator",
            "--gateway-url", "https://gateway.example/",
            "--broker-issuer", "https://identity.example/",
            "--client-id", "agentweaver-cli",
            "--api-audience", "https://gateway.example/",
            "--tenant-id", "tenant-1", "--project-id", "project-1", "--run-id", "run-1",
            "--path", "projectId=" + projectPath, "--path", "runId=" + runPath,
            "--path", "sessionId=child-1", "--path", "eventId=" + TurnEventId,
            .. extra ?? [],
        ], new CliRuntimeOptions(HttpClient: http, GatewayClientFactory: new TurnClientFactory(client),
            Output: output, Error: error));
        return (code, output.ToString(), error.ToString(), client);
    }

    private sealed class TurnClientFactory(GatewayClient client) : IGatewayClientFactory
    {
        public IGatewayClient Create(CliIdentity identity)
        {
            Assert.Equal(client.Identity.Target, identity.Target);
            Assert.Equal(client.Identity.ProjectId, identity.ProjectId);
            Assert.Equal(client.Identity.RunId, identity.RunId);
            return client;
        }
    }

    [Theory]
    [InlineData("createP1InvocationSetup", "POST")]
    [InlineData("readP1InvocationSetup", "GET")]
    public async Task P1SetupOperationsInvokeWithUnboundAdminIdentity(string operationId, string method)
    {
        var handler = new TestGatewayHandler();
        using var http = new HttpClient(handler);
        var authentication = new TestAuthentication();
        var error = new StringWriter();
        var result = await CliApplication.RunAsync(
        [
            "api", "invoke", operationId,
            "--path", "invocationId=2a2eb07e-85be-4c99-9b1d-1d3c8b923825",
            "--scope", "projects.admin",
            "--gateway-url", "https://gateway.example/",
            "--broker-issuer", "https://identity.example/",
            "--client-id", "agentweaver-cli",
            "--api-audience", "https://gateway.example/",
            "--tenant-id", "tenant-1",
        ],
        new CliRuntimeOptions(HttpClient: http, Authentication: authentication, Error: error));

        Assert.True(result == 0, error.ToString());
        var request = Assert.Single(handler.Requests,
            item => item.Path == "/api/v1/p1/invocations/2a2eb07e-85be-4c99-9b1d-1d3c8b923825/setup");
        Assert.Equal(method, request.Method);
        Assert.Equal("tenant-1", request.Tenant);
        Assert.Contains("writer-bearer", authentication.RequestedBearers);
        Assert.DoesNotContain("run-bearer", authentication.RequestedBearers);
    }

    [Fact]
    public async Task ApiInvokePreservesExactDecimalTextInObservationResponse()
    {
        var handler = new TestGatewayHandler
        {
            EmittedCatalog = await ReadEmittedCatalogAsync(),
            ResponseBody = """
                {"acceptedLimits":{"copilotHardCreditLimit":999999999.999999999},"history":{"items":[{"configuredValue":1000000000,"observedValue":1000000000.000000001}]}}
                """,
        };
        using var http = new HttpClient(handler);
        var output = new StringWriter();
        var error = new StringWriter();

        var result = await CliApplication.RunAsync(
        [
            "api", "invoke", "readRuntimeObservationV2",
            "--path", "projectId=project-1",
            "--path", "runId=run-1",
            "--path", "sessionId=child-1",
            "--query", "pageSize=100",
            "--scope", "api.read",
            "--scope", "projects.orchestrator",
            "--gateway-url", "https://gateway.example/",
            "--broker-issuer", "https://identity.example/",
            "--client-id", "agentweaver-cli",
            "--api-audience", "https://gateway.example/",
            "--tenant-id", "tenant-1",
            "--project-id", "project-1",
            "--run-id", "run-1",
        ],
        new CliRuntimeOptions(
            HttpClient: http,
            Authentication: new TestAuthentication(),
            Output: output,
            Error: error));

        Assert.Equal(0, result);
        var serialized = JsonNode.Parse(output.ToString())!;
        var body = serialized["body"]!;
        Assert.Equal("999999999.999999999",
            body["acceptedLimits"]!["copilotHardCreditLimit"]!.GetValue<JsonElement>().GetRawText());
        Assert.Equal("1000000000",
            body["history"]!["items"]![0]!["configuredValue"]!.GetValue<JsonElement>().GetRawText());
        Assert.Equal("1000000000.000000001",
            body["history"]!["items"]![0]!["observedValue"]!.GetValue<JsonElement>().GetRawText());
        Assert.Empty(error.ToString());
    }

    [Fact]
    public async Task CompositeSetupScopesAreRejectedBeforeProtectedRequest()
    {
        var handler = new TestGatewayHandler();
        using var http = new HttpClient(handler);
        var authentication = new TestAuthentication();
        var error = new StringWriter();
        var result = await CliApplication.RunAsync(
        [
            "api", "invoke", "createP1InvocationSetup",
            "--path", "invocationId=2a2eb07e-85be-4c99-9b1d-1d3c8b923825",
            "--scope", "projects.admin",
            "--scope", "projects.orchestrator",
            "--gateway-url", "https://gateway.example/",
            "--broker-issuer", "https://identity.example/",
            "--client-id", "agentweaver-cli",
            "--api-audience", "https://gateway.example/",
            "--tenant-id", "tenant-1",
        ],
        new CliRuntimeOptions(HttpClient: http, Authentication: authentication, Error: error));

        Assert.Equal(1, result);
        Assert.Contains("Project scopes do not match", error.ToString(), StringComparison.Ordinal);
        Assert.Single(handler.Requests, request => request.Path == "/openapi/v1.json");
        Assert.Empty(authentication.RequestedBearers);
    }

    [Fact]
    public async Task ApiInvocationAcceptsTwoMiBJsonBody()
    {
        var bodyPath = Path.GetFullPath($"api-large-body-{Guid.NewGuid():N}.json");
        var bodyText = "{\"payload\":\"" + new string('x', 2 * 1024 * 1024) + "\"}";
        await File.WriteAllTextAsync(bodyPath, bodyText, new UTF8Encoding(false));
        try
        {
            var handler = new TestGatewayHandler();
            using var http = new HttpClient(handler);
            var error = new StringWriter();
            var result = await CliApplication.RunAsync(
            [
                "api", "invoke", "formulateCastingProposal",
                "--path", "projectId=project-1",
                "--query", "runId=run-1",
                "--header", "Idempotency-Key=large-body-test",
                "--body", "@" + bodyPath,
                "--scope", "projects.orchestrator",
                "--gateway-url", "https://gateway.example/",
                "--broker-issuer", "https://identity.example/",
                "--client-id", "agentweaver-cli",
                "--api-audience", "https://gateway.example/",
                "--tenant-id", "tenant-1",
                "--project-id", "project-1",
                "--run-id", "run-1",
            ],
            new CliRuntimeOptions(
                HttpClient: http,
                Authentication: new TestAuthentication(),
                Error: error));

            Assert.True(result == 0, error.ToString());
            var request = Assert.Single(handler.Requests, request =>
                request.Path.Contains("/projects/project-1/casting/proposals", StringComparison.Ordinal));
            Assert.Equal(bodyText, request.Body);
            Assert.Empty(error.ToString());
        }
        finally
        {
            File.Delete(bodyPath);
        }
    }

    [Fact]
    public async Task UnboundOrchestratorCanCreateRunWithProjectsOwnerAuthorityEvidence()
    {
        var handler = new TestGatewayHandler { OwnerPermission = "acceptRunSelection" };
        using var http = new HttpClient(handler);
        var authentication = new TestAuthentication();
        var client = new GatewayClient(http, UnboundOrchestratorIdentity, authentication);
        await client.DiscoverAsync(CancellationToken.None);

        var response = await client.InvokeAsync(
            "createProjectRun",
            new GatewayInvocation(
                new Dictionary<string, string> { ["projectId"] = "project-1" },
                Headers: new Dictionary<string, string> { ["Idempotency-Key"] = "create-run-1" },
                Body: JsonNode.Parse("""{"firstMessage":"hello","expectedProjectConfigRevision":1}""")),
            CancellationToken.None);

        Assert.Equal(201, response.Status);
        Assert.Contains("run-bearer", authentication.RequestedBearers);
        Assert.Contains(handler.Requests, request =>
            request.Path == "/api/v1/projects/project-1/runs" &&
            request.Authorization == "Bearer run-bearer" &&
            request.Tenant == "tenant-1" &&
            request.IdempotencyKey == "create-run-1" &&
            request.Body == """{"firstMessage":"hello","expectedProjectConfigRevision":1}""");
        Assert.DoesNotContain("writer-bearer", authentication.RequestedBearers);
    }

    [Fact]
    public async Task UnboundOrchestratorCanCancelRunWithProjectsOwnerCancelPermissionEvidence()
    {
        var handler = new TestGatewayHandler { OwnerPermission = "cancelRun" };
        using var http = new HttpClient(handler);
        var authentication = new TestAuthentication();
        var client = new GatewayClient(http, UnboundOrchestratorIdentity, authentication);
        await client.DiscoverAsync(CancellationToken.None);

        var response = await client.InvokeAsync(
            "cancelProjectRun",
            new GatewayInvocation(
                new Dictionary<string, string> { ["projectId"] = "project-1", ["runId"] = "run-1" },
                Headers: new Dictionary<string, string> { ["Idempotency-Key"] = "cancel-run-1" },
                Body: JsonNode.Parse("""{"reason":"cancel test"}""")),
            CancellationToken.None);

        Assert.Equal(200, response.Status);
        Assert.Contains("run-bearer", authentication.RequestedBearers);
        Assert.Contains(handler.Requests, request =>
            request.Path == "/api/v1/projects/project-1/runs/run-1/cancel" &&
            request.Authorization == "Bearer run-bearer" &&
            request.Tenant == "tenant-1" &&
            request.IdempotencyKey == "cancel-run-1" &&
            request.Body == """{"reason":"cancel test"}""");
        Assert.DoesNotContain("writer-bearer", authentication.RequestedBearers);
    }

    [Fact]
    public void ProjectRunBindingMustRemainPairedForUnboundOrchestratorScopes()
    {
        Assert.Throws<ArgumentException>(() =>
            CliConfiguration.ValidateIdentity(UnboundOrchestratorIdentity with { ProjectId = "project-1" }));
        Assert.Throws<ArgumentException>(() =>
            CliConfiguration.ValidateIdentity(UnboundOrchestratorIdentity with { RunId = "run-1" }));
    }

    [Fact]
    public async Task ApiOperationsOnlyRequireTheGatewayUrl()
    {
        var names = new[]
        {
            "AGENTWEAVER_GATEWAY_URL",
            "AGENTWEAVER_BROKER_ISSUER",
            "AGENTWEAVER_API_AUDIENCE",
            "AGENTWEAVER_TENANT_ID",
            "AGENTWEAVER_PROJECT_ID",
            "AGENTWEAVER_RUN_ID",
            "AGENTWEAVER_CLIENT_ID",
        };
        var previous = names.ToDictionary(name => name, Environment.GetEnvironmentVariable);
        try
        {
            Environment.SetEnvironmentVariable("AGENTWEAVER_GATEWAY_URL", "https://gateway.example/");
            foreach (var name in names.Skip(1))
                Environment.SetEnvironmentVariable(name, null);

            var handler = new TestGatewayHandler();
            using var http = new HttpClient(handler);
            var output = new StringWriter();
            var error = new StringWriter();
            var result = await CliApplication.RunAsync(
                [
                    "api", "operations",
                    "--gateway-url", "https://flag.gateway.example/",
                    "--broker-issuer", "not a URL",
                    "--client-id", "",
                    "--api-audience", "",
                    "--tenant-id", "",
                    "--project-id", "",
                    "--run-id", "",
                ],
                new CliRuntimeOptions(HttpClient: http, Output: output, Error: error));

            Assert.Equal(0, result);
            Assert.Contains("formulateCastingProposal", output.ToString(), StringComparison.Ordinal);
            Assert.Empty(error.ToString());
            var request = Assert.Single(handler.Requests);
            Assert.Equal("https://flag.gateway.example", request.Origin);
            Assert.Equal("/openapi/v1.json", request.Path);
            Assert.Null(request.Authorization);
            Assert.Null(request.Tenant);

            var descriptionOutput = new StringWriter();
            var description = await CliApplication.RunAsync(
                ["api", "describe", "formulateCastingProposal"],
                new CliRuntimeOptions(HttpClient: http, Output: descriptionOutput, Error: error));
            Assert.Equal(0, description);
            Assert.Contains("Idempotency-Key", descriptionOutput.ToString(), StringComparison.Ordinal);
            Assert.Equal(2, handler.Requests.Count);
            Assert.All(handler.Requests, item =>
            {
                Assert.Equal("/openapi/v1.json", item.Path);
                Assert.Null(item.Authorization);
                Assert.Null(item.Tenant);
            });

            var invocation = await CliApplication.RunAsync(
                ["api", "invoke", "formulateCastingProposal"],
                new CliRuntimeOptions(HttpClient: http, Error: error));
            Assert.Equal(1, invocation);
            Assert.Contains("AGENTWEAVER_BROKER_ISSUER", error.ToString(), StringComparison.Ordinal);
            Assert.Equal(2, handler.Requests.Count);
        }
        finally
        {
            foreach (var (name, value) in previous)
                Environment.SetEnvironmentVariable(name, value);
        }
    }

    [Fact]
    public async Task EnvironmentOperationsAppearInApiOperationsAndDescribe()
    {
        var handler = new TestGatewayHandler();
        using var http = new HttpClient(handler);
        var output = new StringWriter();
        var error = new StringWriter();

        var operations = await CliApplication.RunAsync(
            [
                "api", "operations",
                "--gateway-url", "https://gateway.example/",
                "--broker-issuer", "not a URL",
                "--client-id", "",
                "--api-audience", "",
                "--tenant-id", "",
            ],
            new CliRuntimeOptions(HttpClient: http, Output: output, Error: error));

        Assert.Equal(0, operations);
        Assert.Contains("listRunEnvironments", output.ToString(), StringComparison.Ordinal);
        Assert.Empty(error.ToString());

        var descriptionOutput = new StringWriter();
        var description = await CliApplication.RunAsync(
            ["api", "describe", "listRunEnvironments", "--gateway-url", "https://gateway.example/"],
            new CliRuntimeOptions(HttpClient: http, Output: descriptionOutput, Error: error));

        Assert.Equal(0, description);
        Assert.Contains("listRunEnvironments", descriptionOutput.ToString(), StringComparison.Ordinal);
        Assert.Contains("/api/v1/projects/{projectId}/runs/{runId}/environments",
            descriptionOutput.ToString(), StringComparison.Ordinal);
        Assert.Contains("cursor", descriptionOutput.ToString(), StringComparison.Ordinal);
        Assert.Equal(2, handler.Requests.Count(request => request.Path == "/openapi/v1.json"));
    }

    [Fact]
    public async Task ExecutionPlanOutputPreservesFingerprintAndReceiptLinksAndRedactsUrlDetails()
    {
        var handler = new TestGatewayHandler
        {
            ResponseBody = $$"""
                {
                  "savedPlanFingerprint": { "version": 1, "sha256": "{{new string('a', 64)}}" },
                  "children": [
                    { "executionFence": 2, "completedReceiptLink": {
                      "messageId": "76eac56c-2f4f-477b-af86-79d4eb4d1f80", "receiptHash": "{{new string('b', 64)}}"
                    } },
                    { "executionFence": 1, "completedReceiptLink": {
                      "messageId": "a6ba6c28-4ed2-4535-8360-0c60711f6acd", "receiptHash": "{{new string('c', 64)}}"
                    } },
                    { "executionFence": 2 }
                  ],
                  "workPlan": {
                    "workflow": {
                      "definition": {
                        "steps": [{ "purpose": "https://service.example/resource?token=secret#fragment" }]
                      }
                    }
                  }
                }
                """,
        };
        using var http = new HttpClient(handler);
        var output = new StringWriter();
        var error = new StringWriter();
        var result = await CliApplication.RunAsync(
        [
            "api", "invoke", "readExecutionPlan",
            "--path", "projectId=project-1", "--path", "runId=run-1", "--path", "sessionId=root",
            "--scope", "projects.orchestrator",
            "--gateway-url", "https://gateway.example/",
            "--broker-issuer", "https://identity.example/",
            "--client-id", "agentweaver-cli",
            "--api-audience", "https://gateway.example/",
            "--tenant-id", "tenant-1",
            "--project-id", "project-1", "--run-id", "run-1",
        ],
        new CliRuntimeOptions(
            HttpClient: http, Authentication: new TestAuthentication(), Output: output, Error: error));

        Assert.Equal(0, result);
        using var envelope = System.Text.Json.JsonDocument.Parse(output.ToString());
        var children = envelope.RootElement.GetProperty("body").GetProperty("children");
        Assert.Equal("76eac56c-2f4f-477b-af86-79d4eb4d1f80",
            children[0].GetProperty("completedReceiptLink").GetProperty("messageId").GetString());
        Assert.Equal(new string('b', 64),
            children[0].GetProperty("completedReceiptLink").GetProperty("receiptHash").GetString());
        Assert.Equal("a6ba6c28-4ed2-4535-8360-0c60711f6acd",
            children[1].GetProperty("completedReceiptLink").GetProperty("messageId").GetString());
        Assert.Equal(new string('c', 64),
            children[1].GetProperty("completedReceiptLink").GetProperty("receiptHash").GetString());
        Assert.False(children[2].TryGetProperty("completedReceiptLink", out _));
        Assert.Contains(new string('a', 64), output.ToString(), StringComparison.Ordinal);
        Assert.Contains("https://service.example/resource", output.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("?token=", output.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("#fragment", output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task UnadvertisedParametersAreRejectedBeforeAnyProtectedRequest()
    {
        var handler = new TestGatewayHandler();
        using var http = new HttpClient(handler);
        var client = new GatewayClient(http, RunIdentity, new TestAuthentication());
        await client.DiscoverAsync(CancellationToken.None);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            client.InvokeAsync(
                "formulateCastingProposal",
                new GatewayInvocation(
                    new Dictionary<string, string> { ["projectId"] = "project-1" },
                    new Dictionary<string, string> { ["runId"] = "run-1", ["surprise"] = "x" },
                    JsonNode.Parse("""{"projectId":"project-1","runId":"run-1"}"""),
                    new Dictionary<string, string> { ["Idempotency-Key"] = "cli-test-1" }),
                CancellationToken.None));

        Assert.Contains("not advertised", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Single(handler.Requests);
        Assert.Equal("/openapi/v1.json", handler.Requests[0].Path);
    }

    [Fact]
    public async Task BearerSchemeNameMatchesCaseInsensitively()
    {
        var handler = new TestGatewayHandler { LowercaseBearerScheme = true };
        using var http = new HttpClient(handler);
        var client = new GatewayClient(http, RunIdentity, new TestAuthentication());

        var catalog = await client.DiscoverAsync(CancellationToken.None);
        Assert.Equal("bearer", catalog["components"]!["securitySchemes"]!["bearer"]!["scheme"]!.GetValue<string>());
        Assert.Contains("formulateCastingProposal", catalog["paths"]!.ToJsonString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task RequestBodyRequiresJsonMediaTypeInTheLiveContract()
    {
        var handler = new TestGatewayHandler { UnsupportedRequestBodyMediaType = true };
        using var http = new HttpClient(handler);
        var client = new GatewayClient(http, RunIdentity, new TestAuthentication());

        await Assert.ThrowsAsync<InvalidDataException>(() => client.DiscoverAsync(CancellationToken.None));
        Assert.Single(handler.Requests);
        Assert.Equal("/openapi/v1.json", handler.Requests[0].Path);
    }

    [Fact]
    public async Task BinaryAndEventStreamResponsesAreBoundedAndStreamed()
    {
        var handler = new TestGatewayHandler();
        using var http = new HttpClient(handler);
        var client = new GatewayClient(http, RunIdentity, new TestAuthentication());
        await client.DiscoverAsync(CancellationToken.None);

        var download = await client.InvokeAsync(
            "downloadFile",
            new GatewayInvocation(
                new Dictionary<string, string> { ["fileId"] = "file-1" }),
            CancellationToken.None);
        Assert.Equal(new byte[] { 0, 1, 2, 255 }, download.BinaryBody);
        Assert.Null(download.Body);

        var chunks = new List<string>();
        var stream = await client.InvokeAsync(
            "streamEvents",
            new GatewayInvocation
            {
                OnEventChunk = chunk =>
                {
                    chunks.Add(chunk);
                    return ValueTask.CompletedTask;
                },
            },
            CancellationToken.None);
        Assert.Equal(200, stream.Status);
        Assert.Contains("data: first", string.Concat(chunks), StringComparison.Ordinal);
    }

    [Fact]
    public async Task CallerCancellationStopsEventStreamAndIsPreserved()
    {
        var handler = new TestGatewayHandler();
        using var http = new HttpClient(handler);
        var client = new GatewayClient(http, RunIdentity, new TestAuthentication());
        await client.DiscoverAsync(CancellationToken.None);
        using var cancellation = new CancellationTokenSource();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            client.InvokeAsync(
                "streamEvents",
                new GatewayInvocation
                {
                    OnEventChunk = _ =>
                    {
                        cancellation.Cancel();
                        return ValueTask.CompletedTask;
                    },
                },
                cancellation.Token));
    }

    [Fact]
    public void PlainTextRedactionProtectsAccessAndSubscriptionKeys()
    {
        var redacted = GatewayClient.RedactText(
            "accessKey=plain-access-secret; subscriptionKey=plain-subscription-secret");

        Assert.DoesNotContain("plain-access-secret", redacted, StringComparison.Ordinal);
        Assert.DoesNotContain("plain-subscription-secret", redacted, StringComparison.Ordinal);
        Assert.Contains("accessKey=[REDACTED]", redacted, StringComparison.Ordinal);
        Assert.Contains("subscriptionKey=[REDACTED]", redacted, StringComparison.Ordinal);
    }

    [Fact]
    public async Task EventStreamCliOutputRedactsSecretsSplitAcrossChunksWithoutChangingSseFraming()
    {
        var names = new[]
        {
            "AGENTWEAVER_GATEWAY_URL",
            "AGENTWEAVER_BROKER_ISSUER",
            "AGENTWEAVER_API_AUDIENCE",
            "AGENTWEAVER_TENANT_ID",
            "AGENTWEAVER_PROJECT_ID",
            "AGENTWEAVER_RUN_ID",
        };
        var previous = names.ToDictionary(name => name, Environment.GetEnvironmentVariable);
        using var cancellation = new CancellationTokenSource();
        var handler = new TestGatewayHandler
        {
            EventStreamContent = new BlockingContent(
                "text/event-stream",
                "data: Bearer split-secret-",
                "canary-value\n\n"),
        };
        using var http = new HttpClient(handler);
        var output = new StringWriter();
        var error = new StringWriter();
        try
        {
            Environment.SetEnvironmentVariable("AGENTWEAVER_GATEWAY_URL", "https://gateway.example/");
            Environment.SetEnvironmentVariable("AGENTWEAVER_BROKER_ISSUER", "https://identity.example/");
            Environment.SetEnvironmentVariable("AGENTWEAVER_API_AUDIENCE", "https://gateway.example/");
            Environment.SetEnvironmentVariable("AGENTWEAVER_TENANT_ID", "tenant-1");
            Environment.SetEnvironmentVariable("AGENTWEAVER_PROJECT_ID", "project-1");
            Environment.SetEnvironmentVariable("AGENTWEAVER_RUN_ID", "run-1");

            var running = CliApplication.RunAsync(
                ["api", "invoke", "streamEvents", "--scope", "projects.orchestrator"],
                new CliRuntimeOptions(
                    HttpClient: http,
                    Authentication: new TestAuthentication(),
                    Output: output,
                    Error: error),
                cancellation.Token);

            await WaitForTextAsync(output, "data: Bearer [REDACTED]\n\n");
            Assert.DoesNotContain("split-secret-canary-value", output.ToString(), StringComparison.Ordinal);
            Assert.Contains("data: Bearer [REDACTED]\n\n", output.ToString(), StringComparison.Ordinal);
            cancellation.Cancel();
            Assert.Equal(130, await running);
            Assert.DoesNotContain("split-secret-canary-value", error.ToString(), StringComparison.Ordinal);
        }
        finally
        {
            cancellation.Cancel();
            foreach (var (name, value) in previous)
                Environment.SetEnvironmentVariable(name, value);
        }
    }

    [Fact]
    public async Task EventStreamExceedsRequestDeadlineButFiniteBodiesStillTimeOut()
    {
        var streamHandler = new TestGatewayHandler
        {
            EventStreamContent = new BlockingContent("text/event-stream", "data: open\n\n"),
        };
        using var streamHttp = new HttpClient(streamHandler);
        var streamClient = new GatewayClient(
            streamHttp,
            RunIdentity,
            new TestAuthentication(),
            TimeSpan.FromMilliseconds(100));
        await streamClient.DiscoverAsync(CancellationToken.None);
        using var cancellation = new CancellationTokenSource();
        var chunkReceived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var streamRequest = streamClient.InvokeAsync(
            "streamEvents",
            new GatewayInvocation
            {
                OnEventChunk = _ =>
                {
                    chunkReceived.TrySetResult();
                    return ValueTask.CompletedTask;
                },
            },
            cancellation.Token);

        await chunkReceived.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await Task.Delay(TimeSpan.FromMilliseconds(250));
        Assert.False(streamRequest.IsCompleted);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => streamRequest);

        var finiteHandler = new TestGatewayHandler
        {
            ResponseContent = new BlockingContent("application/json", """{"result":"pending"}"""),
        };
        using var finiteHttp = new HttpClient(finiteHandler);
        var finiteClient = new GatewayClient(
            finiteHttp,
            RunIdentity,
            new TestAuthentication(),
            TimeSpan.FromMilliseconds(100));
        await finiteClient.DiscoverAsync(CancellationToken.None);
        var timeout = await Assert.ThrowsAsync<GatewayTransportException>(() =>
            finiteClient.InvokeAsync(
                "formulateCastingProposal",
                new GatewayInvocation(
                    new Dictionary<string, string> { ["projectId"] = "project-1" },
                    new Dictionary<string, string> { ["runId"] = "run-1", ["count"] = "2" },
                    JsonNode.Parse("""{"projectId":"project-1","runId":"run-1"}"""),
                    new Dictionary<string, string> { ["Idempotency-Key"] = "cli-timeout" }),
                CancellationToken.None));
        Assert.Contains("timed out", timeout.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task DispatchInvocationUsesTheExtendedRequestDeadline()
    {
        var handler = new TestGatewayHandler
        {
            ReplacementOperationId = "dispatchCoordinatorExecution",
            DelayedPath = "/api/v1/projects/project-1/casting/proposals",
            ResponseDelay = TimeSpan.FromMilliseconds(100),
        };
        using var http = new HttpClient(handler);
        var client = new GatewayClient(
            http,
            RunIdentity,
            new TestAuthentication(),
            TimeSpan.FromMilliseconds(20));
        await client.DiscoverAsync(CancellationToken.None);

        var response = await client.InvokeAsync(
            "dispatchCoordinatorExecution",
            new GatewayInvocation(
                new Dictionary<string, string> { ["projectId"] = "project-1" },
                new Dictionary<string, string> { ["runId"] = "run-1", ["count"] = "2" },
                JsonNode.Parse("""{"projectId":"project-1","runId":"run-1"}"""),
                new Dictionary<string, string> { ["Idempotency-Key"] = "dispatch-deadline-test" }),
            CancellationToken.None);

        Assert.Equal(201, response.Status);
    }

    [Fact]
    public async Task RequestAndResponseEvidenceRedactsSecretsButInvocationReturnsTransientBody()
    {
        var handler = new TestGatewayHandler();
        handler.ResponseBody = """{"access_token":"response-secret","message":"Bearer visible-secret"}""";
        using var http = new HttpClient(handler);
        var client = new GatewayClient(http, RunIdentity, new TestAuthentication());
        await client.DiscoverAsync(CancellationToken.None);

        var response = await client.InvokeAsync(
            "formulateCastingProposal",
            new GatewayInvocation(
                new Dictionary<string, string> { ["projectId"] = "project-1" },
                new Dictionary<string, string> { ["runId"] = "run-1", ["count"] = "2" },
                JsonNode.Parse("""{"projectId":"project-1","runId":"run-1","refresh_token":"request-secret"}"""),
                new Dictionary<string, string> { ["Idempotency-Key"] = "cli-test-1" }),
            CancellationToken.None);

        var evidence = response.Evidence.ToJsonString() + string.Join("", client.Calls.Select(call => call.ToJsonString()));
        Assert.DoesNotContain("request-secret", evidence, StringComparison.Ordinal);
        Assert.DoesNotContain("response-secret", evidence, StringComparison.Ordinal);
        Assert.DoesNotContain("visible-secret", evidence, StringComparison.Ordinal);
        Assert.Equal("response-secret", response.Body?["access_token"]?.GetValue<string>());
    }

    [Fact]
    public async Task WorkspaceSelectionHeaderIsSentButNeverAppearsInGatewayEvidence()
    {
        var handler = new TestGatewayHandler { IncludeSelectionHeader = true };
        using var http = new HttpClient(handler);
        var client = new GatewayClient(http, RunIdentity, new TestAuthentication());
        await client.DiscoverAsync(CancellationToken.None);
        const string selectionCode = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";

        var response = await client.InvokeAsync(
            "formulateCastingProposal",
            new GatewayInvocation(
                new Dictionary<string, string> { ["projectId"] = "project-1" },
                new Dictionary<string, string> { ["runId"] = "run-1", ["count"] = "2" },
                JsonNode.Parse("""{"projectId":"project-1","runId":"run-1"}"""),
                new Dictionary<string, string>
                {
                    ["Idempotency-Key"] = "selection-redaction-test",
                    [SelectionCodeHeader] = selectionCode,
                }),
            CancellationToken.None);

        var request = Assert.Single(handler.Requests, item => item.Path.EndsWith("/casting/proposals", StringComparison.Ordinal));
        Assert.Equal(selectionCode, request.SelectionCode);
        string evidence = response.Evidence.ToJsonString() +
            string.Join("", client.Calls.Select(call => call.ToJsonString()));
        Assert.DoesNotContain(selectionCode, evidence, StringComparison.Ordinal);
        Assert.Contains("[REDACTED]", evidence, StringComparison.Ordinal);
    }

    [Fact]
    public async Task EmbeddedJsonAndExecutionProviderKeysAreRedactedButTransientResponseStaysRaw()
    {
        var handler = new TestGatewayHandler
        {
            ResponseBody = """{"content":"Knowledge content {\"access_token\":\"embeddedJSON-response-canary\",\"execution_key\":\"execution-key-response-canary\",\"provider_key\":\"provider-key-response-canary\"}"}""",
        };
        using var http = new HttpClient(handler);
        var client = new GatewayClient(http, RunIdentity, new TestAuthentication());
        await client.DiscoverAsync(CancellationToken.None);

        var response = await client.InvokeAsync(
            "formulateCastingProposal",
            new GatewayInvocation(
                new Dictionary<string, string> { ["projectId"] = "project-1" },
                new Dictionary<string, string> { ["runId"] = "run-1", ["count"] = "2" },
                JsonNode.Parse("""{"projectId":"project-1","runId":"run-1","content":"Knowledge content {\"access_token\":\"embeddedJSON-request-canary\",\"execution_key\":\"execution-key-request-canary\",\"provider_key\":\"provider-key-request-canary\"}"}"""),
                new Dictionary<string, string> { ["Idempotency-Key"] = "redaction-test" }),
            CancellationToken.None);

        var evidence = response.Evidence.ToJsonString() + string.Join("", client.Calls.Select(call => call.ToJsonString()));
        foreach (var secret in new[]
        {
            "embeddedJSON-request-canary", "execution-key-request-canary", "provider-key-request-canary",
            "embeddedJSON-response-canary", "execution-key-response-canary", "provider-key-response-canary",
        })
            Assert.DoesNotContain(secret, evidence, StringComparison.Ordinal);
        Assert.Contains("embeddedJSON-response-canary", response.Body?["content"]?.GetValue<string>(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task WorkspaceFileContentsAndSelectionCodeStayOutOfGatewayEvidence()
    {
        const string privateContent = "workspace-private-content-canary";
        const string selectionCode = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        var handler = new TestGatewayHandler
        {
            ResponseBody = $$"""{"repository":"octo/widget","path":"README.md","commitSha":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa","content":"{{privateContent}}","isBinary":false,"size":{{privateContent.Length}}}""",
        };
        using var http = new HttpClient(handler);
        var client = new GatewayClient(http, RunIdentity, new TestAuthentication());
        await client.DiscoverAsync(CancellationToken.None);

        var response = await client.InvokeAsync(
            "readWorkspaceRepositoryFile",
            new GatewayInvocation(
                new Dictionary<string, string> { ["projectId"] = "project-1", ["path"] = "README.md" },
                new Dictionary<string, string> { ["ref"] = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa" },
                Headers: new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    [SelectionCodeHeader] = selectionCode,
                }),
            CancellationToken.None);

        Assert.Equal(privateContent, response.Body?["content"]?.GetValue<string>());
        var request = Assert.Single(handler.Requests, item => item.Path.EndsWith("/source-control/files/README.md", StringComparison.Ordinal));
        Assert.Equal(selectionCode, request.SelectionCode);
        string evidence = response.Evidence.ToJsonString() +
            string.Join("", client.Calls.Select(call => call.ToJsonString()));
        Assert.DoesNotContain(privateContent, evidence, StringComparison.Ordinal);
        Assert.DoesNotContain(selectionCode, evidence, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CatchAllPathParameterKeepsSlashAndEncodesEachSegment()
    {
        var handler = new TestGatewayHandler();
        using var http = new HttpClient(handler);
        var client = new GatewayClient(http, RunIdentity, new TestAuthentication());

        await client.InvokeAsync("readWorkspaceRepositoryFile", WorkspaceFileInvocation("docs/a b/c#.md"), CancellationToken.None);

        var request = Assert.Single(handler.Requests, item => item.Path.Contains("/source-control/files/", StringComparison.Ordinal));
        Assert.EndsWith("/source-control/files/docs/a%20b/c%23.md", request.Path, StringComparison.Ordinal);
        Assert.DoesNotContain("%2F", request.Path, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [MemberData(nameof(UnsafeWorkspacePaths))]
    public async Task CatchAllPathParameterRejectsUnsafePaths(string path)
    {
        var handler = new TestGatewayHandler();
        using var http = new HttpClient(handler);
        var client = new GatewayClient(http, RunIdentity, new TestAuthentication());

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            client.InvokeAsync("readWorkspaceRepositoryFile", WorkspaceFileInvocation(path), CancellationToken.None));

        Assert.Equal("The API path parameter is not a safe repository path.", error.Message);
        Assert.DoesNotContain(handler.Requests, item => item.Path.Contains("/source-control/files/", StringComparison.Ordinal));
    }

    [Fact]
    public async Task PathParameterWithoutCatchAllExtensionStillEscapesSlash()
    {
        var handler = new TestGatewayHandler { OmitOwnerPath = true };
        using var http = new HttpClient(handler);
        var client = new GatewayClient(http, RunIdentity, new TestAuthentication());

        await client.InvokeAsync("readWorkspaceRepositoryFile", WorkspaceFileInvocation("docs/a.md"), CancellationToken.None);

        var request = Assert.Single(handler.Requests, item => item.Path.Contains("/source-control/files/", StringComparison.Ordinal));
        Assert.EndsWith("/source-control/files/docs%2Fa.md", request.Path, StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(WorkspacePathRuleCases))]
    public void WorkspaceFilePathMatchesGatewayRules(string path, bool expected) =>
        Assert.Equal(expected, WorkspaceFilePath.IsSafe(path));

    private static readonly string[] UnsafePaths =
    [
        "docs%2Fa.md", "docs%5Ca.md", "docs%252Fa.md", "%2E%2E/a.md", "docs/%2e/a.md",
        "../a.md", "docs//a.md", "/a.md", "a.md/", "a\\b.md",
    ];

    public static TheoryData<string> UnsafeWorkspacePaths() => new(UnsafePaths);

    public static TheoryData<string, bool> WorkspacePathRuleCases()
    {
        var cases = new TheoryData<string, bool>
        {
            { "README.md", true },
            { "docs/a b.md", true },
            { "100%.md", true },
            { "a%41.md", true },
        };
        foreach (var path in UnsafePaths)
            cases.Add(path, false);
        return cases;
    }

    private static GatewayInvocation WorkspaceFileInvocation(string path) =>
        new(
            new Dictionary<string, string> { ["projectId"] = "project-1", ["path"] = path },
            new Dictionary<string, string> { ["ref"] = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa" },
            Headers: new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [SelectionCodeHeader] = new string('a', 64),
            });

    [Fact]
    public async Task DuplicateOperationIdsFailDiscoveryBeforeInvocation()
    {
        var handler = new TestGatewayHandler { DuplicateOperationId = true };
        using var http = new HttpClient(handler);
        var client = new GatewayClient(http, RunIdentity, new TestAuthentication());

        await Assert.ThrowsAsync<InvalidDataException>(() => client.DiscoverAsync(CancellationToken.None));
        Assert.Single(handler.Requests);
    }

    [Fact]
    public void GatewayMustBeAnExactHttpsOriginOrLoopbackFixture()
    {
        using var http = new HttpClient(new TestGatewayHandler());
        var remoteHttpIdentity = RunIdentity with
        {
            Target = RunIdentity.Target with { Gateway = new Uri("http://gateway.example/") },
        };
        Assert.Throws<ArgumentException>(() => new GatewayClient(http, remoteHttpIdentity));
    }

    private sealed class TestAuthentication : ICliAuthentication
    {
        public List<string> RequestedBearers { get; } = [];

        public Task<CliAuthStatus> LoginAsync(CliIdentity identity, CancellationToken ct) =>
            Task.FromResult(new CliAuthStatus(true, "actor-1", identity));

        public Task<CliAuthStatus> StatusAsync(CliIdentity identity, CancellationToken ct) =>
            Task.FromResult(new CliAuthStatus(true, "actor-1", identity));

        public Task LogoutAsync(CliIdentity identity, CancellationToken ct) => Task.CompletedTask;

        public Task<string> GetBearerAsync(CliIdentity identity, InteractionPolicy interaction, CancellationToken ct)
        {
            _ = CliAuthIdentity.Create(identity);
            var token = identity.Scopes.Contains("projects.admin", StringComparer.Ordinal)
                ? "writer-bearer"
                : "run-bearer";
            RequestedBearers.Add(token);
            return Task.FromResult(token);
        }
    }

    private sealed class TestGatewayHandler : HttpMessageHandler
    {
        public string? EmittedCatalog { get; init; }
        public Func<HttpResponseMessage>? TurnResponse { get; init; }
        public bool DenyTurnPreflight { get; init; }
        public List<RequestSnapshot> Requests { get; } = [];
        public bool DuplicateOperationId { get; init; }
        public bool LowercaseBearerScheme { get; init; }
        public bool UnsupportedRequestBodyMediaType { get; init; }
        public bool IncludeSelectionHeader { get; init; }
        public bool OmitOwnerPath { get; init; }
        public string? OwnerPermission { get; init; }
        public string? ReplacementOperationId { get; init; }
        public string? DelayedPath { get; init; }
        public TimeSpan ResponseDelay { get; init; }
        public HttpContent? EventStreamContent { get; init; }
        public HttpContent? ResponseContent { get; init; }
        public string ResponseBody { get; set; } = """{"result":"created"}""";

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var body = request.Content is null
                ? null
                : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Add(new RequestSnapshot(
                request.Method.Method,
                request.RequestUri!.AbsolutePath,
                request.RequestUri.Query,
                request.RequestUri.GetLeftPart(UriPartial.Authority),
                request.Headers.Authorization?.ToString(),
                request.Headers.TryGetValues("X-Agentweaver-Project-Authorization", out var projectAuth)
                    ? projectAuth.Single()
                    : null,
                request.Headers.TryGetValues("X-Agentweaver-Tenant", out var tenant)
                    ? tenant.Single()
                    : null,
                request.Headers.TryGetValues("Idempotency-Key", out var idempotencyKey)
                    ? idempotencyKey.Single()
                    : null,
                request.Headers.TryGetValues(SelectionCodeHeader, out var selectionCode)
                    ? selectionCode.Single()
                    : null,
                body));

            if (request.RequestUri.AbsolutePath == "/openapi/v1.json")
            {
                if (EmittedCatalog is not null)
                    return Json(HttpStatusCode.OK, EmittedCatalog);
                var openApi = OpenApi.Replace(
                    "\"operationId\":\"streamEvents\"",
                    $"\"operationId\":\"{(DuplicateOperationId ? "formulateCastingProposal" : "streamEvents")}\"",
                    StringComparison.Ordinal);
                if (ReplacementOperationId is not null)
                    openApi = openApi.Replace(
                        "\"operationId\":\"formulateCastingProposal\"",
                        $"\"operationId\":\"{ReplacementOperationId}\"",
                        StringComparison.Ordinal);
                if (LowercaseBearerScheme)
                    openApi = openApi.Replace("\"Bearer\"", "\"bearer\"", StringComparison.Ordinal);
                if (OmitOwnerPath)
                    openApi = openApi.Replace(
                        "\"x-agentweaver-owner-path\":\"/api/projects/{projectId}/source-control/files/{**path}\",",
                        string.Empty,
                        StringComparison.Ordinal);
                if (UnsupportedRequestBodyMediaType)
                {
                    openApi = openApi.Replace(
                        "\"requestBody\":{\"required\":true,\"content\":{\"application/json\":",
                        "\"requestBody\":{\"required\":true,\"content\":{\"text/plain\":",
                        StringComparison.Ordinal);
                }
                if (IncludeSelectionHeader)
                {
                    openApi = openApi.Replace(
                        """{"name":"Idempotency-Key","in":"header","required":true,"schema":{"type":"string","minLength":1,"maxLength":128,"pattern":"^[A-Za-z0-9._:-]+$"}}""",
                        """{"name":"Idempotency-Key","in":"header","required":true,"schema":{"type":"string","minLength":1,"maxLength":128,"pattern":"^[A-Za-z0-9._:-]+$"}},{"name":"X-Agentweaver-Team-Sync-Selection","in":"header","required":false,"schema":{"type":"string","minLength":1,"maxLength":128}}""",
                        StringComparison.Ordinal);
                }
                return Json(HttpStatusCode.OK, openApi);
            }

            if (request.RequestUri.AbsolutePath == "/api/v1/authorization/context")
            {
                if (DenyTurnPreflight)
                    return Json(HttpStatusCode.Forbidden, """{"detail":"private preflight sentinel"}""");
                var isAdmin = request.Headers.Authorization?.Parameter == "writer-bearer";
                return Json(HttpStatusCode.OK, OwnerPermission is null
                    ? AuthorizationContext(isAdmin)
                    : AuthorizationContext(OwnerPermission));
            }
            if (request.RequestUri.AbsolutePath == TurnRequestPath && TurnResponse is not null)
                return TurnResponse();

            if (request.RequestUri.AbsolutePath.EndsWith("/source-control/files/README.md", StringComparison.Ordinal))
                return Json(HttpStatusCode.OK, ResponseBody);

            if (request.RequestUri.AbsolutePath.StartsWith("/api/v1/p1/invocations/", StringComparison.Ordinal) &&
                request.RequestUri.AbsolutePath.EndsWith("/setup", StringComparison.Ordinal))
                return Json(HttpStatusCode.OK, ResponseBody);

            if (request.RequestUri.AbsolutePath == "/api/v1/files/file-1")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent([0, 1, 2, 255])
                    {
                        Headers = { ContentType = new MediaTypeHeaderValue("application/octet-stream") },
                    },
                };
            }

            if (request.RequestUri.AbsolutePath == "/api/v1/events")
            {
                if (EventStreamContent is not null)
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = EventStreamContent };
                var content = new StringContent("data: first\n\n", Encoding.UTF8);
                content.Headers.ContentType = new MediaTypeHeaderValue("text/event-stream");
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
            }

            if (request.RequestUri.AbsolutePath == DelayedPath && ResponseDelay > TimeSpan.Zero)
                await Task.Delay(ResponseDelay, cancellationToken);

            if (ResponseContent is not null)
                return new HttpResponseMessage(HttpStatusCode.Created) { Content = ResponseContent };
            if (request.RequestUri.AbsolutePath.EndsWith("/cancel", StringComparison.Ordinal))
                return Json(HttpStatusCode.OK, ResponseBody);
            if (request.RequestUri.AbsolutePath.EndsWith("/execution-plan", StringComparison.Ordinal))
                return Json(HttpStatusCode.OK, ResponseBody);
            return Json(HttpStatusCode.Created, ResponseBody);
        }

        private static HttpResponseMessage Json(HttpStatusCode status, string body) =>
            new(status)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            };

        private static string AuthorizationContext(bool admin) =>
            $$"""
              {
                "contractVersion": 1,
                "issuer": "https://identity.example/",
                "actorId": "actor-1",
                "tenantId": "tenant-1",
                "membershipRevision": 1,
                "boundProjectId": {{(admin ? "null" : "\"project-1\"")}},
                "boundRunId": {{(admin ? "null" : "\"run-1\"")}},
                "effectiveAuthority": []
              }
              """;

        private static string AuthorizationContext(string permission) =>
            $$"""
              {
                "contractVersion": 1,
                "issuer": "https://identity.example/",
                "actorId": "actor-1",
                "tenantId": "tenant-1",
                "membershipRevision": 1,
                "boundProjectId": null,
                "boundRunId": null,
                "effectiveAuthority": [
                  {
                    "resourceType": "project",
                    "resourceId": "project-1",
                    "permissions": {{(permission == "acceptRunSelection"
                        ? """[{"permission":"readRunSelection","roleRevision":7},{"permission":"acceptRunSelection","roleRevision":7}]"""
                        : """[{"permission":"readProjects","roleRevision":7},{"permission":"cancelRun","roleRevision":7}]""")}}
                  }
                ]
              }
              """;

        private const string OpenApi = """
        {
          "openapi":"3.1.0",
          "security":[{"Bearer":[]}],
          "components":{"securitySchemes":{"Bearer":{"type":"http","scheme":"bearer"}}},
          "paths":{
          "/api/v1/p1/invocations/{invocationId}/setup":{
            "post":{
              "operationId":"createP1InvocationSetup",
              "security":[{"Bearer":[]}],
              "parameters":[
                {"name":"invocationId","in":"path","required":true,"schema":{"type":"string","format":"uuid"}},
                {"name":"X-Agentweaver-Tenant","in":"header","required":true,"schema":{"type":"string"}}
              ],
              "responses":{"200":{"content":{"application/json":{"schema":{"type":"object"}}}}}
            },
            "get":{
              "operationId":"readP1InvocationSetup",
              "security":[{"Bearer":[]}],
              "parameters":[
                {"name":"invocationId","in":"path","required":true,"schema":{"type":"string","format":"uuid"}},
                {"name":"X-Agentweaver-Tenant","in":"header","required":true,"schema":{"type":"string"}}
              ],
              "responses":{"200":{"content":{"application/json":{"schema":{"type":"object"}}}}}
            }
          },
          "/api/v1/authorization/context":{
              "get":{
                "operationId":"getAuthorizationContext",
                "security":[{"Bearer":[]}],
                "parameters":[{"name":"X-Agentweaver-Tenant","in":"header","required":true,"schema":{"type":"string"}}],
                "responses":{"200":{"content":{"application/json":{"schema":{"type":"object"}}}}}
              }
            },
            "/api/v1/projects/{projectId}/casting/proposals":{
              "post":{
                "operationId":"formulateCastingProposal",
                "x-agentweaver-max-request-body-bytes":3145728,
                "security":[{"Bearer":[]}],
                "parameters":[
                  {"name":"projectId","in":"path","required":true,"schema":{"type":"string"}},
                  {"name":"runId","in":"query","required":true,"schema":{"type":"string"}},
                  {"name":"count","in":"query","required":false,"schema":{"type":"integer","minimum":1,"maximum":2}},
                  {"name":"X-Agentweaver-Tenant","in":"header","required":true,"schema":{"type":"string"}},
                  {"name":"X-Agentweaver-Project-Authorization","in":"header","required":true,"schema":{"type":"string"}},
                  {"name":"Idempotency-Key","in":"header","required":true,"schema":{"type":"string","minLength":1,"maxLength":128,"pattern":"^[A-Za-z0-9._:-]+$"}}
                ],
                "requestBody":{"required":true,"content":{"application/json":{"schema":{"type":"object"}}}},
                "responses":{"201":{"content":{"application/json":{"schema":{"type":"object"}}}}}
              }
            },
            "/api/v1/projects/{projectId}/source-control/files/{path}":{
              "get":{
                "operationId":"readWorkspaceRepositoryFile",
                "x-agentweaver-owner-path":"/api/projects/{projectId}/source-control/files/{**path}",
                "security":[{"Bearer":[]}],
                "parameters":[
                  {"name":"projectId","in":"path","required":true,"schema":{"type":"string"}},
                  {"name":"path","in":"path","required":true,"schema":{"type":"string"}},
                  {"name":"ref","in":"query","required":true,"schema":{"type":"string","format":"sha"}},
                  {"name":"X-Agentweaver-Tenant","in":"header","required":true,"schema":{"type":"string"}},
                  {"name":"X-Agentweaver-Team-Sync-Selection","in":"header","required":true,"schema":{"type":"string","minLength":64,"maxLength":64,"pattern":"^[0-9a-f]{64}$"}}
                ],
                "responses":{"200":{"content":{"application/json":{"schema":{"type":"object"}}}}}
              }
            },
            "/api/v1/files/{fileId}":{
              "get":{
                "operationId":"downloadFile",
                "security":[{"Bearer":[]}],
                "parameters":[
                  {"name":"fileId","in":"path","required":true,"schema":{"type":"string"}},
                  {"name":"X-Agentweaver-Tenant","in":"header","required":true,"schema":{"type":"string"}}
                ],
                "responses":{"200":{"content":{"application/octet-stream":{"schema":{"type":"string","format":"binary"}}}}}
              }
            },
            "/api/v1/events":{
              "get":{
                "operationId":"streamEvents",
                "security":[{"Bearer":[]}],
                "parameters":[{"name":"X-Agentweaver-Tenant","in":"header","required":true,"schema":{"type":"string"}}],
                "responses":{"200":{"content":{"text/event-stream":{"schema":{"type":"string"}}}}}
              }
            },
            "/api/v1/projects/{projectId}/runs":{
              "post":{
                "operationId":"createProjectRun",
                "security":[{"Bearer":[]}],
                "parameters":[
                  {"name":"projectId","in":"path","required":true,"schema":{"type":"string"}},
                  {"name":"X-Agentweaver-Tenant","in":"header","required":true,"schema":{"type":"string"}},
                  {"name":"Idempotency-Key","in":"header","required":true,"schema":{"type":"string","minLength":1,"maxLength":128}}
                ],
                "requestBody":{"required":true,"content":{"application/json":{"schema":{"type":"object"}}}},
                "responses":{"201":{"content":{"application/json":{"schema":{"type":"object"}}}}}
              }
            },
            "/api/v1/projects/{projectId}/runs/{runId}/cancel":{
              "post":{
                "operationId":"cancelProjectRun",
                "security":[{"Bearer":[]}],
                "parameters":[
                  {"name":"projectId","in":"path","required":true,"schema":{"type":"string"}},
                  {"name":"runId","in":"path","required":true,"schema":{"type":"string"}},
                  {"name":"X-Agentweaver-Tenant","in":"header","required":true,"schema":{"type":"string"}},
                  {"name":"Idempotency-Key","in":"header","required":true,"schema":{"type":"string","minLength":1,"maxLength":128}}
                ],
                "requestBody":{"required":true,"content":{"application/json":{"schema":{"type":"object"}}}},
                "responses":{"200":{"content":{"application/json":{"schema":{"type":"object"}}}}}
              }
            },
            "/api/v1/projects/{projectId}/runs/{runId}/environments":{
              "get":{
                "operationId":"listRunEnvironments",
                "summary":"List Environment recovery state for a run",
                "description":"Requires current ReadProjects and WriteProjects authority and separate ReadRunSelection permission.",
                "security":[{"Bearer":[]}],
                "parameters":[
                  {"name":"projectId","in":"path","required":true,"schema":{"type":"string"}},
                  {"name":"runId","in":"path","required":true,"schema":{"type":"string"}},
                  {"name":"limit","in":"query","required":false,"schema":{"type":"integer","minimum":1,"maximum":100,"default":25}},
                  {"name":"cursor","in":"query","required":false,"schema":{"type":"string","maxLength":1024}},
                  {"name":"X-Agentweaver-Tenant","in":"header","required":false,"schema":{"type":"string"}}
                ],
                "responses":{"200":{"content":{"application/json":{"schema":{"type":"object"}}}}}
              }
            },
            "/api/v1/projects/{projectId}/runs/{runId}/coordination/sessions/{sessionId}/execution-plan":{
              "get":{
                "operationId":"readExecutionPlan",
                "security":[{"Bearer":[]}],
                "parameters":[
                  {"name":"projectId","in":"path","required":true,"schema":{"type":"string"}},
                  {"name":"runId","in":"path","required":true,"schema":{"type":"string"}},
                  {"name":"sessionId","in":"path","required":true,"schema":{"type":"string"}},
                  {"name":"X-Agentweaver-Tenant","in":"header","required":true,"schema":{"type":"string"}}
                ],
                "responses":{"200":{"content":{"application/json":{"schema":{"type":"object"}}}}}
              }
            }
          }
        }
        """;
    }

    private sealed record RequestSnapshot(
        string Method,
        string Path,
        string Query,
        string Origin,
        string? Authorization,
        string? ProjectAuthorization,
        string? Tenant,
        string? IdempotencyKey,
        string? SelectionCode,
        string? Body);

    private static async Task WaitForTextAsync(StringWriter writer, string expected)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(2);
        while (!writer.ToString().Contains(expected, StringComparison.Ordinal) && DateTime.UtcNow < deadline)
            await Task.Delay(10);
        Assert.Contains(expected, writer.ToString(), StringComparison.Ordinal);
    }

    private sealed class BlockingContent : HttpContent
    {
        private readonly string[] _chunks;

        public BlockingContent(string mediaType, params string[] chunks)
        {
            _chunks = chunks;
            Headers.ContentType = new MediaTypeHeaderValue(mediaType);
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            throw new NotSupportedException();

        protected override Task<Stream> CreateContentReadStreamAsync() =>
            Task.FromResult<Stream>(new BlockingReadStream(_chunks));

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    private sealed class BlockingReadStream(string[] chunks) : Stream
    {
        private int _nextChunk;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override async ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            if (_nextChunk >= chunks.Length)
                await Task.Delay(Timeout.Infinite, cancellationToken);
            var bytes = Encoding.UTF8.GetBytes(chunks[_nextChunk++]);
            bytes.CopyTo(buffer);
            return bytes.Length;
        }
    }
}
