using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Agentweaver.Gateway;

namespace Agentweaver.Cli.Tests;

public sealed class CriticalPathCoverageTests
{
    private static readonly JsonObject Inventory = JsonNode.Parse(File.ReadAllText(
        Path.Combine(AppContext.BaseDirectory, "Fixtures", "critical-paths.json")))!.AsObject();
    private static readonly GatewayRoute[] Routes = [.. GatewayRouteCatalog.Routes];

    public static TheoryData<string> PathIds() =>
        new(Inventory["criticalPaths"]!.AsArray().Select(path => path!["id"]!.GetValue<string>()));

    [Theory]
    [MemberData(nameof(PathIds))]
    public void EveryWatchedRouteIsCoveredOrExplainedAsOutOfPath(string id)
    {
        JsonObject path = CriticalPath(id);
        HashSet<string> covered = Strings(path["coveredOperations"]);
        HashSet<string> outOfPath = OutOfPath(path).Keys.ToHashSet(StringComparer.Ordinal);
        string[] prefixes = [.. Strings(path["watchRoutePrefixes"])];
        Assert.NotEmpty(prefixes);
        Assert.Equal([], prefixes.Where(prefix => !Routes.Any(route => HasPrefix(route.PublicPath, prefix))).ToArray());

        string[] unclassified = [.. Routes
            .Where(route => prefixes.Any(prefix => HasPrefix(route.PublicPath, prefix)))
            .Select(route => route.OperationId)
            .Where(operation => !covered.Contains(operation) && !outOfPath.Contains(operation))
            .Distinct()
            .Order(StringComparer.Ordinal)];
        Assert.True(unclassified.Length == 0,
            $"Critical path {id} has watched routes without a script command or an explained exclusion: {string.Join(", ", unclassified)}");
    }

    [Theory]
    [MemberData(nameof(PathIds))]
    public async Task CoveredOperationsRunThroughTheNamedCliCase(string id)
    {
        JsonObject path = CriticalPath(id);
        string caseScript = path["caseScript"]!.GetValue<string>();
        Assert.Matches(@"^scripts/acceptance/api/[a-z0-9-]+\.mjs$", caseScript);

        string script = File.ReadAllText(Path.Combine(
            AppContext.BaseDirectory, "Scripts", "acceptance", "api", Path.GetFileName(caseScript)));
        HashSet<string> invokedOperations = Regex.Matches(
                script,
                @"args\s*:\s*\[\s*'api'\s*,\s*'invoke'\s*,\s*'(?<operation>[^']+)'",
                RegexOptions.CultureInvariant)
            .Select(match => match.Groups["operation"].Value)
            .Concat(Regex.Matches(
                script,
                @"\binvoke\(\s*input\s*,\s*'(?<operation>[^']+)'",
                RegexOptions.CultureInvariant)
                .Select(match => match.Groups["operation"].Value))
            .ToHashSet(StringComparer.Ordinal);
        HashSet<string> workspaceOperations = Regex.Matches(
                script,
                @"args\s*:\s*\[\s*'workspace'\s*,\s*'(?<command>refs|tree|file)'",
                RegexOptions.CultureInvariant)
            .Select(match => WorkspaceOperations[match.Groups["command"].Value])
            .ToHashSet(StringComparer.Ordinal);
        HashSet<string> nativeOperations = [];
        if (Regex.IsMatch(
                script,
                @"args\s*:\s*\[\s*'platform'\s*,\s*'egress'\s*,\s*'provider-requests'\s*,\s*'list'",
                RegexOptions.CultureInvariant))
        {
            nativeOperations = await TraceProviderRequestListOperationsAsync();
        }
        HashSet<string> covered = Strings(path["coveredOperations"]);
        Assert.NotEmpty(covered);

        foreach (string operation in covered)
        {
            Assert.Contains(operation, Routes.Select(item => item.OperationId));
            if (workspaceOperations.Contains(operation) || nativeOperations.Contains(operation))
                continue;

            Assert.Contains(operation, invokedOperations);
        }

        Match restCommand = Regex.Match(
                script,
                @"\{\s*id:\s*'rest-authorization-context'\s*,\s*args:\s*\[\s*'rest',(?<args>[\s\S]*?)\]\s*,?\s*\}",
                RegexOptions.CultureInvariant);
        if (covered.Contains("getAuthorizationContext"))
            Assert.True(restCommand.Success, "The authorization-context case must keep its literal agentweaver rest check.");
        if (restCommand.Success)
        {
            GatewayRoute route = Routes.Single(item => item.OperationId == "getAuthorizationContext");
            Match method = Regex.Match(restCommand.Groups["args"].Value, @"'--method'\s*,\s*'(?<value>[^']+)'");
            Match url = Regex.Match(restCommand.Groups["args"].Value, @"'--url'\s*,\s*'(?<value>[^']+)'");
            Assert.True(method.Success && url.Success, "The rest command must declare its method and route.");
            Assert.Equal(route.Method, method.Groups["value"].Value);
            Assert.Equal(route.PublicPath, url.Groups["value"].Value);
        }
    }

    private static async Task<HashSet<string>> TraceProviderRequestListOperationsAsync()
    {
        var client = new RecordingProviderRequestListClient();
        var factory = new RecordingProviderRequestListFactory(client);
        using var httpClient = new HttpClient();
        using var output = new StringWriter();
        using var error = new StringWriter();

        int exitCode = await CliApplication.RunAsync(
            [
                "platform", "egress", "provider-requests", "list",
                "--gateway-url", "https://gateway.example.invalid",
                "--broker-issuer", "https://identity.example.invalid/issuer",
                "--client-id", "agentweaver-cli",
                "--api-audience", "https://gateway.example.invalid",
                "--tenant-id", "tenant-1",
            ],
            new CliRuntimeOptions(
                GatewayClientFactory: factory,
                HttpClient: httpClient,
                Output: output,
                Error: error));

        Assert.True(exitCode == 0, $"The provider-request command failed: {error}");
        Assert.Equal("", error.ToString());
        return client.InvokedOperations.ToHashSet(StringComparer.Ordinal);
    }

    private static readonly Dictionary<string, string> WorkspaceOperations = new(StringComparer.Ordinal)
    {
        ["refs"] = "listWorkspaceRepositoryRefs",
        ["tree"] = "readWorkspaceRepositoryTree",
        ["file"] = "readWorkspaceRepositoryFile",
    };

    private sealed class RecordingProviderRequestListFactory(IGatewayClient client) : IGatewayClientFactory
    {
        public IGatewayClient Create(CliIdentity identity) => client;
    }

    private sealed class RecordingProviderRequestListClient : IGatewayClient
    {
        private static readonly JsonObject DiscoveryDocument = JsonNode.Parse(
            """
            {
              "openapi": "3.1.0",
              "security": [{"Bearer": []}],
              "components": {
                "securitySchemes": {
                  "Bearer": {"type": "http", "scheme": "bearer"}
                }
              },
              "paths": {
                "/api/v1/platform/egress/destinations": {
                  "get": {
                    "operationId": "listPlatformEgressDestinations",
                    "parameters": [
                      {"name": "state", "in": "query", "required": false, "schema": {"type": "string"}},
                      {"name": "pageSize", "in": "query", "required": false, "schema": {"type": "integer"}},
                      {"name": "cursor", "in": "query", "required": false, "schema": {"type": "string"}}
                    ],
                    "responses": {"200": {"content": {"application/json": {}}}},
                    "x-agentweaver-max-response-bytes": 524288
                  }
                }
              }
            }
            """)!.AsObject();

        public List<string> InvokedOperations { get; } = [];
        public CliIdentity Identity { get; } = default!;
        public IReadOnlyList<JsonObject> Calls => [];

        public Task<JsonObject> DiscoverAsync(CancellationToken ct) =>
            Task.FromResult(DiscoveryDocument.DeepClone().AsObject());

        public Task<JsonObject> ValidateAuthorizationContextAsync(CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<GatewayResponse> InvokeAsync(
            string operationId,
            GatewayInvocation invocation,
            CancellationToken ct)
        {
            InvokedOperations.Add(operationId);
            return Task.FromResult(new GatewayResponse(
                200,
                JsonNode.Parse("""{"destinations":[],"nextCursor":null}"""),
                new Dictionary<string, string>(),
                new JsonObject { ["contentType"] = "application/json" }));
        }

        public Task<GatewayResponse> InvokeRawAsync(
            string method,
            string url,
            byte[]? body,
            IReadOnlyDictionary<string, string>? headers,
            bool outputRequested,
            Func<string, ValueTask>? onEventChunk,
            CancellationToken ct) =>
            throw new NotSupportedException();
    }

    [Theory]
    [MemberData(nameof(PathIds))]
    public void OutOfPathEntriesAreCurrentAndExplained(string id)
    {
        JsonObject path = CriticalPath(id);
        HashSet<string> covered = Strings(path["coveredOperations"]);
        string[] prefixes = [.. Strings(path["watchRoutePrefixes"])];
        foreach ((string operation, string reason) in OutOfPath(path))
        {
            Assert.False(string.IsNullOrWhiteSpace(reason), $"{operation} needs a reason.");
            Assert.DoesNotContain(operation, covered);
            Assert.True(Routes.Any(route => route.OperationId == operation
                    && prefixes.Any(prefix => HasPrefix(route.PublicPath, prefix))),
                $"{operation} is not a watched route. Remove the stale outOfPath entry.");
        }
    }

    [Fact]
    public void KnownGapsStayOpenUntilTheGatewayAddsTheirRoutes()
    {
        JsonArray gaps = Inventory["knownGaps"]!.AsArray();
        foreach (JsonObject gap in gaps.OfType<JsonObject>())
        {
            string prefix = gap["routePrefix"]!.GetValue<string>();
            Assert.False(string.IsNullOrWhiteSpace(gap["reason"]?.GetValue<string>()));
            string[] arrived = [.. Routes.Where(route => ContainsGap(route.PublicPath, prefix)).Select(route => route.OperationId)];
            Assert.True(arrived.Length == 0,
                $"The {gap["stage"]} gap is now served by {string.Join(", ", arrived)}. Extend a CLI case to cover it and remove the gap.");
        }
    }

    private static JsonObject CriticalPath(string id) =>
        Inventory["criticalPaths"]!.AsArray().OfType<JsonObject>().Single(path => path["id"]!.GetValue<string>() == id);

    private static HashSet<string> Strings(JsonNode? values) =>
        (values as JsonArray ?? []).Select(value => value!.GetValue<string>()).ToHashSet(StringComparer.Ordinal);

    private static Dictionary<string, string> OutOfPath(JsonObject path) =>
        (path["outOfPath"] as JsonArray ?? []).OfType<JsonObject>().ToDictionary(
            entry => entry["operation"]!.GetValue<string>(),
            entry => entry["reason"]?.GetValue<string>() ?? "",
            StringComparer.Ordinal);

    private static string Normalize(string publicPath)
    {
        Assert.StartsWith(GatewayRouteCatalog.VersionPrefix + "/", publicPath);
        return Regex.Replace(publicPath[GatewayRouteCatalog.VersionPrefix.Length..],
            @"\{([^}:]+):[^}]+\}", "{$1}", RegexOptions.CultureInvariant);
    }

    private static bool ContainsGap(string publicPath, string gap) =>
        Normalize(publicPath).Contains(gap, StringComparison.Ordinal);

    private static bool HasPrefix(string publicPath, string prefix)
    {
        string normalized = Normalize(publicPath);
        return normalized == prefix || normalized.StartsWith(prefix + "/", StringComparison.Ordinal);
    }
}
