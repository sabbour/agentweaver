using System.Collections.Immutable;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Agentweaver.Abstractions;
using Agentweaver.Cli;
using Agentweaver.Cli.Api;
using Agentweaver.Cli.Auth;

namespace Agentweaver.Cli.Tests;

[Collection(CliEnvironmentCollection.Name)]
public sealed class ProviderHostRequestApprovalCommandTests
{
    private const string RequestId = "22222222-2222-2222-2222-222222222222";
    private const string OperationId = "aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa";
    private static readonly string[] Target =
    [
        "--gateway-url", "https://gateway.example/",
        "--broker-issuer", "https://identity.example/",
        "--client-id", "cli-tests",
        "--api-audience", "agentweaver",
        "--tenant-id", "tenant-1",
    ];

    [Fact]
    public async Task ApprovePreservesPolicyAndUsesSeparateStablePrepareAndCommitRequests()
    {
        var fixture = new Fixture();

        var exit = await fixture.Run();
        Assert.True(exit == 0, fixture.Error + Environment.NewLine + fixture.Calls.ToJsonString());
        fixture.Output.GetStringBuilder().Clear();
        Assert.Equal(0, await fixture.Run());

        Assert.Equal(4, fixture.WriteBodies.Count);
        var firstPrepare = fixture.WriteBodies[0];
        var firstCommit = fixture.WriteBodies[1];
        Assert.Equal(firstPrepare["idempotencyKey"]!.GetValue<string>(),
            fixture.WriteBodies[2]["idempotencyKey"]!.GetValue<string>());
        Assert.Equal(firstCommit["idempotencyKey"]!.GetValue<string>(),
            fixture.WriteBodies[3]["idempotencyKey"]!.GetValue<string>());
        Assert.NotEqual(firstPrepare["idempotencyKey"]!.GetValue<string>(),
            firstCommit["idempotencyKey"]!.GetValue<string>());
        Assert.Null(firstPrepare["preparationId"]);
        Assert.Equal(Fixture.PreparationId, firstCommit["preparationId"]!.GetValue<string>());
        Assert.Equal(7, firstCommit["expectedRevision"]!.GetValue<long>());

        var binding = firstPrepare["providerHostRequest"]!.AsObject();
        Assert.Equal(["host", "port", "providerId", "providerRevision", "requestId"],
            binding.Select(item => item.Key).Order(StringComparer.Ordinal));
        Assert.Equal(RequestId, binding["requestId"]!.GetValue<string>());
        Assert.Equal("prov-1", binding["providerId"]!.GetValue<string>());
        Assert.Equal(2, binding["providerRevision"]!.GetValue<long>());
        Assert.Equal("api.openai.com", binding["host"]!.GetValue<string>());
        Assert.Equal(443, binding["port"]!.GetValue<int>());

        var proposed = JsonSerializer.Deserialize<NativeAcsArtifact>(
            firstPrepare["artifact"]!.ToJsonString(), JsonSerializerOptions.Web)!;
        Assert.True(
            fixture.OriginalArtifact.ManifestBytes.AsSpan().SequenceEqual(proposed.ManifestBytes.AsSpan()));
        Assert.True(
            fixture.OriginalArtifact.Files[0].Bytes.AsSpan().SequenceEqual(proposed.Files[0].Bytes.AsSpan()));
        Assert.Equal(
            [
                ("api.openai.com", 443),
                ("existing.example.com", 443),
            ],
            ApprovedDestinations(proposed));
        Assert.Equal(proposed.ContentSha256, NativeAcsArtifactHash.Compute(proposed));

        var output = JsonNode.Parse(fixture.Output.ToString())!.AsObject();
        Assert.Equal("accepted", output["approvalStatus"]!.GetValue<string>());
        Assert.Equal(8, output["policyRevision"]!.GetValue<long>());
    }

    [Fact]
    public async Task ApproveRejectsChangedSavedRequestBeforePolicyReadOrWrite()
    {
        var fixture = new Fixture();

        Assert.Equal(1, await fixture.Run("--host", "other.example.com"));

        Assert.Empty(fixture.Output.ToString());
        Assert.Equal(0, fixture.PolicyReadCount);
        Assert.Empty(fixture.WriteBodies);
        Assert.Contains("does not match the saved request", fixture.Error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ApproveRejectsStalePolicyRevisionBeforePrepare()
    {
        var fixture = new Fixture { PolicyRevision = 8 };

        Assert.Equal(1, await fixture.Run());

        Assert.Equal(1, fixture.PolicyReadCount);
        Assert.Empty(fixture.WriteBodies);
        Assert.Empty(fixture.Output.ToString());
    }

    [Fact]
    public async Task ApproveReportsAcceptedOwnerResultWithoutSecondPolicyWrite()
    {
        var fixture = new Fixture
        {
            ApprovalStatus = "accepted",
            PolicyRevisionInStatus = 8,
        };

        Assert.Equal(0, await fixture.Run());

        Assert.Equal(0, fixture.PolicyReadCount);
        Assert.Empty(fixture.WriteBodies);
        var output = JsonNode.Parse(fixture.Output.ToString())!.AsObject();
        Assert.Equal("accepted", output["approvalStatus"]!.GetValue<string>());
        Assert.Equal(8, output["policyRevision"]!.GetValue<long>());
        Assert.True(output["replayed"]!.GetValue<bool>());
    }

    [Theory]
    [InlineData("failed")]
    [InlineData("unavailable")]
    public async Task ApproveReturnsNonSuccessfulOwnerStatusWithoutGuessing(string status)
    {
        var fixture = new Fixture { ApprovalStatus = status };

        Assert.Equal(0, await fixture.Run());

        Assert.Empty(fixture.WriteBodies);
        var output = JsonNode.Parse(fixture.Output.ToString())!.AsObject();
        Assert.Equal(status, output["approvalStatus"]!.GetValue<string>());
    }

    [Fact]
    public async Task LostCommitResponseRecoversFromOwnerStatusOnStableRerun()
    {
        var fixture = new Fixture { LoseCommitResponseOnce = true };

        Assert.Equal(1, await fixture.Run());
        Assert.Equal(2, fixture.WriteBodies.Count);
        Assert.Contains("same --operation-id", fixture.Error.ToString(), StringComparison.Ordinal);

        fixture.ApprovalStatus = "accepted";
        fixture.PolicyRevisionInStatus = 8;
        Assert.Equal(0, await fixture.Run());

        Assert.Equal(2, fixture.WriteBodies.Count);
        var output = JsonNode.Parse(fixture.Output.ToString())!.AsObject();
        Assert.Equal("accepted", output["approvalStatus"]!.GetValue<string>());
        Assert.True(output["replayed"]!.GetValue<bool>());
    }

    private static (string Host, int Port)[] ApprovedDestinations(NativeAcsArtifact artifact)
    {
        using var document = JsonDocument.Parse(
            artifact.Files.Single(file => file.RelativePath == "policy/data.json").Bytes.ToArray());
        return document.RootElement
            .GetProperty("agentweaver")
            .GetProperty("platform_egress")
            .GetProperty("approved")
            .EnumerateArray()
            .Select(item => (item.GetProperty("host").GetString()!, item.GetProperty("port").GetInt32()))
            .ToArray();
    }

    private sealed class Fixture : HttpMessageHandler
    {
        public const string PreparationId = "33333333-3333-3333-8333-333333333333";
        private readonly StringWriter _error = new();
        private readonly StringWriter _output = new();
        private readonly Authentication _authentication = new();
        private GatewayClient? _lastClient;
        private int _commitAttempts;

        public Fixture()
        {
            var networkData = """
                {
                  "agentweaver": {
                    "platform_egress": {
                      "profile": "finite-network-v1",
                      "mode": "Allowlist",
                      "approved": [
                        { "host": "existing.example.com", "port": 443 }
                      ],
                      "system": {
                        "catalog": "hosted-copilot-v1",
                        "destinations": []
                      }
                    }
                  }
                }
                """;
            var artifact = new NativeAcsArtifact(
                Encoding.UTF8.GetBytes("manifest").ToImmutableArray(),
                [
                    new("policy/actions.rego", Encoding.UTF8.GetBytes("unchanged").ToImmutableArray()),
                    new("policy/data.json", Encoding.UTF8.GetBytes(networkData).ToImmutableArray()),
                ],
                string.Empty);
            OriginalArtifact = artifact with
            {
                ContentSha256 = NativeAcsArtifactHash.Compute(artifact),
            };
        }

        public NativeAcsArtifact OriginalArtifact { get; }
        public string? ApprovalStatus { get; set; }
        public long? PolicyRevisionInStatus { get; set; }
        public long PolicyRevision { get; set; } = 7;
        public bool LoseCommitResponseOnce { get; set; }
        public int PolicyReadCount { get; private set; }
        public List<JsonObject> WriteBodies { get; } = [];
        public StringWriter Error => _error;
        public StringWriter Output => _output;
        public JsonArray Calls => new(_lastClient?.Calls.Select(call => call.DeepClone()).ToArray() ?? []);

        public async Task<int> Run(params string[] overrides)
        {
            var args = new[]
            {
                RequestId,
                "--provider-id", "prov-1",
                "--provider-revision", "2",
                "--host", "api.openai.com",
                "--port", "443",
                "--expected-policy-revision", "7",
                "--operation-id", OperationId,
            };
            if (overrides.Length > 0)
            {
                var list = args.ToList();
                var option = overrides[0];
                var value = overrides[1];
                var index = list.IndexOf(option);
                list[index + 1] = value;
                args = list.ToArray();
            }
            var httpClient = new HttpClient(this, disposeHandler: false);
            return await CliApplication.RunAsync(
                ["platform", "egress", "provider-requests", "approve", .. args, .. Target],
                new CliRuntimeOptions(
                    Authentication: _authentication,
                    GatewayClientFactory: new TestGatewayClientFactory(
                        httpClient, _authentication, client => _lastClient = client),
                    HttpClient: httpClient,
                    Output: _output,
                    Error: _error));
        }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/openapi/v1.json")
                return Json(HttpStatusCode.OK, OpenApi());
            if (path == "/api/v1/authorization/context")
                return Json(HttpStatusCode.OK, JsonNode.Parse("""
                    {
                      "contractVersion": 1,
                      "issuer": "https://identity.example/",
                      "tenantId": "tenant-1",
                      "actorId": "actor-1",
                      "membershipRevision": 1,
                      "boundProjectId": null,
                      "boundRunId": null,
                      "effectiveAuthority": []
                    }
                    """)!);
            if (path == "/api/v1/platform/egress/destinations")
                return Json(HttpStatusCode.OK, Queue());
            if (path == "/api/v1/policies/platform" && request.Method == HttpMethod.Get)
            {
                PolicyReadCount++;
                return Json(HttpStatusCode.OK, PolicyRead());
            }
            if (path == "/api/v1/policies/platform" && request.Method == HttpMethod.Put)
            {
                var body = JsonNode.Parse(
                    await request.Content!.ReadAsStringAsync(cancellationToken))!.AsObject();
                WriteBodies.Add((JsonObject)body.DeepClone());
                if (body["preparationId"] is null)
                    return Json(HttpStatusCode.OK, Preparation(body));
                _commitAttempts++;
                if (LoseCommitResponseOnce && _commitAttempts == 1)
                    throw new HttpRequestException("response lost");
                return Json(HttpStatusCode.OK, Commit(body));
            }
            throw new InvalidOperationException("Unexpected request " + request.Method + " " + path);
        }

        private JsonObject OpenApi()
        {
            var json200 = new JsonObject
            {
                ["content"] = new JsonObject
                {
                    ["application/json"] = new JsonObject(),
                },
            };
            var bearer = new JsonArray { new JsonObject { ["Bearer"] = new JsonArray() } };
            JsonObject operation(string id, JsonArray? parameters = null, bool body = false)
            {
                var value = new JsonObject
                {
                    ["operationId"] = id,
                    ["parameters"] = parameters ?? new JsonArray(),
                    ["security"] = bearer.DeepClone(),
                    ["x-agentweaver-max-response-bytes"] = id == "listPlatformEgressDestinations"
                        ? 512 * 1024 : 5 * 1024 * 1024,
                    ["responses"] = new JsonObject { ["200"] = json200.DeepClone() },
                };
                if (body)
                {
                    value["requestBody"] = new JsonObject
                    {
                        ["required"] = true,
                        ["content"] = new JsonObject
                        {
                            ["application/json"] = new JsonObject
                            {
                                ["schema"] = new JsonObject
                                {
                                    ["$ref"] =
                                        "#/components/schemas/PlatformNativeAcsPolicyWriteRequest",
                                },
                            },
                        },
                    };
                }
                return value;
            }
            var list = operation("listPlatformEgressDestinations",
                new JsonArray
                {
                    new JsonObject { ["name"] = "state", ["in"] = "query", ["required"] = false },
                    new JsonObject { ["name"] = "pageSize", ["in"] = "query", ["required"] = false },
                    new JsonObject { ["name"] = "cursor", ["in"] = "query", ["required"] = false },
                });
            var read = operation("readPlatformNativeAcsPolicy");
            var write = operation("writePlatformNativeAcsPolicy", body: true);
            write["x-agentweaver-max-request-body-bytes"] = 5 * 1024 * 1024;
            return new JsonObject
            {
                ["openapi"] = "3.1.0",
                ["security"] = bearer.DeepClone(),
                ["components"] = new JsonObject
                {
                    ["securitySchemes"] = new JsonObject
                    {
                        ["Bearer"] = new JsonObject
                        {
                            ["type"] = "http",
                            ["scheme"] = "bearer",
                        },
                    },
                    ["schemas"] = new JsonObject
                    {
                        ["PlatformNativeAcsPolicyWriteRequest"] = new JsonObject
                        {
                            ["type"] = "object",
                            ["properties"] = new JsonObject
                            {
                                ["providerHostRequest"] = new JsonObject(),
                                ["preparationId"] = new JsonObject(),
                            },
                        },
                        ["NativeAcsPolicyProviderHostRequestBinding"] = new JsonObject
                        {
                            ["type"] = "object",
                            ["properties"] = new JsonObject
                            {
                                ["requestId"] = new JsonObject(),
                                ["providerId"] = new JsonObject(),
                                ["providerRevision"] = new JsonObject(),
                                ["host"] = new JsonObject(),
                                ["port"] = new JsonObject(),
                            },
                        },
                    },
                },
                ["paths"] = new JsonObject
                {
                    ["/api/v1/authorization/context"] = new JsonObject
                    {
                        ["get"] = operation("getAuthorizationContext"),
                    },
                    ["/api/v1/platform/egress/destinations"] = new JsonObject
                    {
                        ["get"] = list,
                    },
                    ["/api/v1/policies/platform"] = new JsonObject
                    {
                        ["get"] = read,
                        ["put"] = write,
                    },
                },
            };
        }

        private JsonObject Queue()
        {
            var row = new JsonObject
            {
                ["destinationId"] = "11111111-1111-4111-8111-111111111111",
                ["requestId"] = RequestId,
                ["host"] = "api.openai.com",
                ["port"] = 443,
                ["state"] = "requested",
                ["origin"] = "modelProvider",
                ["scope"] = "platform",
                ["projectId"] = null,
                ["tenantId"] = "tenant-1",
                ["providerId"] = "prov-1",
                ["providerRevision"] = 2,
                ["requestedBy"] = "user-1",
                ["requestedAt"] = "2026-11-27T10:00:00Z",
                ["approvalStatus"] = ApprovalStatus,
                ["preparationId"] = ApprovalStatus is "accepted" or "enforced" or "pending"
                    ? PreparationId : null,
                ["policyRevision"] = PolicyRevisionInStatus,
            };
            return new JsonObject
            {
                ["destinations"] = new JsonArray(row),
                ["nextCursor"] = null,
            };
        }

        private JsonObject PolicyRead() => new()
        {
            ["scopeType"] = "platform",
            ["scopeId"] = "default",
            ["policyId"] = "canonical",
            ["revision"] = PolicyRevision,
            ["contentSha256"] = OriginalArtifact.ContentSha256,
            ["artifact"] = JsonSerializer.SerializeToNode(OriginalArtifact, JsonSerializerOptions.Web),
            ["updatedAt"] = "2026-11-27T10:00:00Z",
        };

        private JsonObject Preparation(JsonObject request) => new()
        {
            ["preparationId"] = PreparationId,
            ["scopeType"] = "platform",
            ["scopeId"] = "default",
            ["policyId"] = "canonical",
            ["expectedHeadPolicyId"] = "canonical",
            ["expectedHeadRevision"] = request["expectedRevision"]!.DeepClone(),
            ["expectedHeadContentSha256"] = OriginalArtifact.ContentSha256,
            ["proposedContentSha256"] = request["artifact"]!["contentSha256"]!.DeepClone(),
            ["state"] = "pending",
            ["checkpoint"] = "checkpoint-1",
            ["createdAt"] = "2026-11-27T10:00:00Z",
            ["replayed"] = false,
            ["governanceDecisionId"] = null,
            ["governanceDecisionHash"] = null,
        };

        private static JsonObject Commit(JsonObject request) => new()
        {
            ["scopeType"] = "platform",
            ["scopeId"] = "default",
            ["policyId"] = "canonical",
            ["revision"] = request["expectedRevision"]!.GetValue<long>() + 1,
            ["contentSha256"] = request["artifact"]!["contentSha256"]!.DeepClone(),
            ["auditId"] = "44444444-4444-4444-8444-444444444444",
            ["outboxId"] = "55555555-5555-4555-8555-555555555555",
            ["replayed"] = false,
        };

        private static HttpResponseMessage Json(HttpStatusCode status, JsonNode body) =>
            new(status)
            {
                Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
            };
    }

    private sealed class TestGatewayClientFactory(
        HttpClient httpClient,
        ICliAuthentication authentication,
        Action<GatewayClient> onCreate) : IGatewayClientFactory
    {
        public IGatewayClient Create(CliIdentity identity)
        {
            var client = new GatewayClient(httpClient, identity, authentication);
            onCreate(client);
            return client;
        }
    }

    private sealed class Authentication : ICliAuthentication
    {
        public Task<CliAuthStatus> LoginAsync(CliIdentity identity, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<CliAuthStatus> StatusAsync(CliIdentity identity, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task LogoutAsync(CliIdentity identity, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<string> GetBearerAsync(
            CliIdentity identity, InteractionPolicy interaction, CancellationToken ct) =>
            Task.FromResult("safe-bearer");
    }
}
