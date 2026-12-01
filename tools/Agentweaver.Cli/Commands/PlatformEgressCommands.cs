using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Agentweaver.Abstractions;
using Agentweaver.Cli.Api;
using Agentweaver.Cli.Auth;

namespace Agentweaver.Cli;

internal static class PlatformEgressCommands
{
    private const string ListOperationId = "listPlatformEgressDestinations";
    private const string ListOperationPath = "/api/v1/platform/egress/destinations";
    private const string ReadPolicyOperationId = "readPlatformNativeAcsPolicy";
    private const string ReadPolicyOperationPath = "/api/v1/policies/platform";
    private const string WritePolicyOperationId = "writePlatformNativeAcsPolicy";
    private const string WritePolicyOperationPath = "/api/v1/policies/platform";
    private const string NetworkDataPath = "policy/data.json";
    private const int DefaultLimit = 50;
    private const int MaximumLimit = 100;
    private const int MaximumApprovalPages = 100;
    private const int MaximumCursorLength = 256;
    private const int MaximumListResponseBytes = 512 * 1024;
    private const int MaximumPolicyBytes = 5 * 1024 * 1024;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private static readonly string[] PageKeys = ["destinations", "nextCursor"];
    private static readonly string[] RowKeys =
    [
        "destinationId", "requestId", "host", "port", "state", "origin", "scope",
        "projectId", "tenantId", "providerId", "providerRevision", "requestedBy", "requestedAt",
    ];
    private static readonly HashSet<string> OptionalRowKeys = new(StringComparer.Ordinal)
    {
        "approvalStatus", "preparationId", "policyRevision",
    };
    private static readonly JsonSerializerOptions OutputJson = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        MaxDepth = 32,
    };

    internal static async Task<int> RunAsync(
        string[] args,
        CliRuntimeOptions runtime,
        HttpClient httpClient,
        TextWriter output,
        CancellationToken ct)
    {
        if (args.Length < 3 || args[0] != "egress" || args[1] != "provider-requests" ||
            args[2] is not ("list" or "approve"))
            throw new CliUsageException(
                "Usage: agentweaver platform egress provider-requests list [--limit <1-100>] [--cursor <cursor>] | approve <requestId> --provider-id <id> --provider-revision <revision> --host <host> --port <1-65535> --expected-policy-revision <revision> --operation-id <guid>");

        return args[2] == "list"
            ? await ListAsync(args[3..], runtime, httpClient, output, ct).ConfigureAwait(false)
            : await ApproveAsync(args[3..], runtime, httpClient, output, ct).ConfigureAwait(false);
    }

    private static async Task<int> ListAsync(
        string[] args, CliRuntimeOptions runtime, HttpClient httpClient, TextWriter output, CancellationToken ct)
    {
        var options = CliOptions.Parse(args, new HashSet<string>(StringComparer.Ordinal));
        if (options.Many("project-id").Count > 0 || options.Many("run-id").Count > 0)
            throw new CliUsageException(
                "Platform provider host request reads use an unbound identity. Do not set --project-id or --run-id.");
        options.RequireOnly(["limit", "cursor",
            .. CliConfiguration.TargetOptionNames.Where(name => name is not ("project-id" or "run-id"))]);

        var limitValue = DefaultLimit;
        if (options.Single("limit") is { } limit)
        {
            if (!int.TryParse(limit, NumberStyles.None, CultureInfo.InvariantCulture, out limitValue) ||
                limitValue is < 1 or > MaximumLimit)
                throw new CliUsageException("--limit must be an integer from 1 to 100.");
        }

        var cursor = options.Single("cursor");
        if (cursor is not null && (string.IsNullOrWhiteSpace(cursor) || cursor.Length > MaximumCursorLength))
            throw new CliUsageException("--cursor must be a nonempty string of at most 256 characters.");

        var identity = CliConfiguration.ReadIdentity(["projects.admin"], options: options, unbound: true);
        var gateway = (runtime.GatewayClientFactory ?? new GatewayClientFactory(httpClient, runtime.Authentication))
            .Create(identity);

        try
        {
            var document = await gateway.DiscoverAsync(ct, recordEvidence: false).ConfigureAwait(false);
            ValidateListContract(document);
            var response = await InvokeListAsync(gateway, limitValue, cursor, ct).ConfigureAwait(false);
            if (response.Status != 200)
                throw new InvalidOperationException(ErrorMessage(response.Status, response.Body, cursor is not null));
            if (response.Evidence["contentType"]?.GetValue<string>() != "application/json")
                throw new InvalidDataException("The Gateway returned a malformed platform provider host request page.");

            await output.WriteLineAsync(ProjectPage(ParsePage(response.Body, limitValue))
                .ToJsonString(OutputJson)).ConfigureAwait(false);
            return 0;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (GatewayTransportException exception) when (
            exception.InnerException is OperationCanceledException && !ct.IsCancellationRequested)
        {
            throw new InvalidOperationException("The Gateway request timed out.");
        }
        catch (CliAuthNeedsLoginException)
        {
            throw new InvalidOperationException(
                "Clear AGENTWEAVER_PROJECT_ID and AGENTWEAVER_RUN_ID, then sign in with `agentweaver auth login --scope projects.admin` before listing platform provider host requests.");
        }
        catch (UnauthorizedAccessException)
        {
            throw new InvalidOperationException(
                "The caller is not authorized to list platform provider host requests.");
        }
        catch (InvalidDataException)
        {
            throw;
        }
        catch (InvalidOperationException)
        {
            throw;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException and not StackOverflowException)
        {
            throw new InvalidOperationException("The platform provider host request list failed.");
        }
    }

    private static async Task<int> ApproveAsync(
        string[] args, CliRuntimeOptions runtime, HttpClient httpClient, TextWriter output, CancellationToken ct)
    {
        if (args.Length == 0)
            throw new CliUsageException("Provider request approval requires a request ID.");
        var requestId = GuidArgument(args[0], "Provider request ID");
        var options = CliOptions.Parse(args[1..], new HashSet<string>(StringComparer.Ordinal));
        if (options.Many("project-id").Count > 0 || options.Many("run-id").Count > 0)
            throw new CliUsageException(
                "Platform provider host request approval uses an unbound identity. Do not set --project-id or --run-id.");
        options.RequireOnly(["provider-id", "provider-revision", "host", "port",
            "expected-policy-revision", "operation-id",
            .. CliConfiguration.TargetOptionNames.Where(name => name is not ("project-id" or "run-id"))]);

        var providerId = RequiredBoundedOption(options, "provider-id", 128);
        var providerRevision = PositiveInt64Option(options, "provider-revision");
        var host = RequiredBoundedOption(options, "host", 253);
        var portText = options.Single("port");
        if (portText is null ||
            !int.TryParse(portText, NumberStyles.None, CultureInfo.InvariantCulture, out var port) ||
            port is < 1 or > 65535)
            throw new CliUsageException("--port must be an integer from 1 to 65535.");
        if (PlatformEgressHostValidator.Validate(host, port) is { } hostError)
            throw new CliUsageException($"--host/--port is invalid: {hostError.Message}");
        var expectedRevision = PositiveInt64Option(options, "expected-policy-revision");
        if (expectedRevision == long.MaxValue)
            throw new CliUsageException("--expected-policy-revision is too large to approve.");
        var operationId = GuidArgument(options.Single("operation-id"), "Operation ID");

        var identity = CliConfiguration.ReadIdentity(["projects.admin"], options: options, unbound: true);
        var gateway = (runtime.GatewayClientFactory ?? new GatewayClientFactory(httpClient, runtime.Authentication))
            .Create(identity);
        try
        {
            var document = await gateway.DiscoverAsync(ct, recordEvidence: false).ConfigureAwait(false);
            ValidateListContract(document);
            ValidatePolicyContract(document);

            var row = await FindRequestAsync(gateway, requestId, ct).ConfigureAwait(false);
            RequireExactRequest(row, requestId, providerId, providerRevision, host, port);
            var approvalStatus = ApprovalStatus(row);
            if (approvalStatus == "accepted")
            {
                await output.WriteLineAsync(ProjectApproval(row, requestId, providerId, providerRevision, host, port)
                    .ToJsonString(OutputJson)).ConfigureAwait(false);
                return 0;
            }
            if (approvalStatus is "enforced")
            {
                await output.WriteLineAsync(ProjectApproval(row, requestId, providerId, providerRevision, host, port)
                    .ToJsonString(OutputJson)).ConfigureAwait(false);
                return 0;
            }
            if (approvalStatus is "failed" or "unavailable")
            {
                await output.WriteLineAsync(ProjectApproval(row, requestId, providerId, providerRevision, host, port)
                    .ToJsonString(OutputJson)).ConfigureAwait(false);
                return 0;
            }

            var policyResponse = await gateway.InvokeAsync(
                ReadPolicyOperationId, new GatewayInvocation(), ct).ConfigureAwait(false);
            if (policyResponse.Status != 200)
                throw new InvalidOperationException(ApprovalErrorMessage(policyResponse.Status, policyResponse.Body));
            var (artifact, policyId, policyHash) =
                ReadCurrentPolicy(policyResponse.Body, expectedRevision);
            var proposedArtifact = AddApprovedDestination(artifact, host, port);
            var proposedHash = proposedArtifact.ContentSha256;
            var binding = new JsonObject
            {
                ["requestId"] = requestId.ToString("D"),
                ["providerId"] = providerId,
                ["providerRevision"] = providerRevision,
                ["host"] = host,
                ["port"] = port,
            };
            var prepareKey = operationId.ToString("N") + ":prepare";
            var prepareBody = ApprovalBody(
                expectedRevision, proposedArtifact, prepareKey,
                "provider-request-" + operationId.ToString("N") + "-prepare",
                requestId, binding, preparationId: null);
            var prepareResponse = await gateway.InvokeAsync(
                WritePolicyOperationId, new GatewayInvocation(Body: prepareBody), ct).ConfigureAwait(false);
            if (prepareResponse.Status != 200)
                throw new InvalidOperationException(ApprovalErrorMessage(
                    prepareResponse.Status, prepareResponse.Body));
            var preparationId = ReadPreparation(
                prepareResponse.Body, policyId, expectedRevision, policyHash, proposedHash);

            var commitKey = operationId.ToString("N") + ":commit";
            var commitBody = ApprovalBody(
                expectedRevision, proposedArtifact, commitKey,
                "provider-request-" + operationId.ToString("N") + "-commit",
                requestId, binding, preparationId);
            var commitResponse = await gateway.InvokeAsync(
                WritePolicyOperationId, new GatewayInvocation(Body: commitBody), ct).ConfigureAwait(false);
            if (commitResponse.Status != 200)
                throw new InvalidOperationException(ApprovalErrorMessage(
                    commitResponse.Status, commitResponse.Body));
            var result = ProjectCommit(
                commitResponse.Body, preparationId, requestId, providerId, providerRevision,
                host, port, expectedRevision, proposedHash);
            await output.WriteLineAsync(result.ToJsonString(OutputJson)).ConfigureAwait(false);
            return 0;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (GatewayTransportException exception) when (
            exception.InnerException is OperationCanceledException && !ct.IsCancellationRequested)
        {
            throw new InvalidOperationException(
                "The Gateway request timed out. Rerun the same command with the same --operation-id.");
        }
        catch (GatewayTransportException)
        {
            throw new InvalidOperationException(
                "The approval result is unavailable. Rerun the same command with the same --operation-id.");
        }
        catch (CliAuthNeedsLoginException)
        {
            throw new InvalidOperationException(
                "Clear AGENTWEAVER_PROJECT_ID and AGENTWEAVER_RUN_ID, then sign in with `agentweaver auth login --scope projects.admin` before approving platform provider host requests.");
        }
        catch (UnauthorizedAccessException)
        {
            throw new InvalidOperationException(
                "The caller is not authorized to approve platform provider host requests.");
        }
        catch (InvalidDataException)
        {
            throw;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException and not StackOverflowException)
        {
            throw;
        }
    }

    private static void ValidateListContract(JsonObject document)
    {
        var operations = GatewayContract.Parse(document);
        if (!operations.TryGetValue(ListOperationId, out var operation) ||
            operation.Method != "GET" ||
            operation.Path != ListOperationPath ||
            operation.HasRequestBody ||
            !RequiresBearerOnly(operation.Document["security"] ?? document["security"]) ||
            operation.Parameters.Any(parameter =>
                parameter.Location == "header" &&
                parameter.Name.Equals("X-Agentweaver-Project-Authorization", StringComparison.OrdinalIgnoreCase)) ||
            !HasExplicit200JsonResponse(operation.Document["responses"]) ||
            operation.Document["x-agentweaver-max-response-bytes"] is not JsonValue maxBytesNode ||
            !maxBytesNode.TryGetValue<int>(out var advertisedMaxBytes) ||
            advertisedMaxBytes is <= 0 or > MaximumListResponseBytes ||
            operation.MaximumResponseBytes is <= 0 or > MaximumListResponseBytes)
        {
            throw new InvalidDataException(
                "The live Gateway does not support the platform provider host request list contract.");
        }
    }

    private static void ValidatePolicyContract(JsonObject document)
    {
        var operations = GatewayContract.Parse(document);
        if (!operations.TryGetValue(ReadPolicyOperationId, out var read) ||
            read.Method != "GET" || read.Path != ReadPolicyOperationPath || read.HasRequestBody ||
            read.MaximumResponseBytes is <= 0 or > MaximumPolicyBytes ||
            HasProjectAuthorizationHeader(read) ||
            !operations.TryGetValue(WritePolicyOperationId, out var write) ||
            write.Method != "PUT" || write.Path != WritePolicyOperationPath ||
            !write.HasRequestBody || !write.BodyRequired ||
            write.MaximumRequestBytes is <= 0 or > MaximumPolicyBytes ||
            write.MaximumResponseBytes is <= 0 or > MaximumPolicyBytes ||
            HasProjectAuthorizationHeader(write) ||
            !RequiresBearerOnly(read.Document["security"] ?? document["security"]) ||
            !RequiresBearerOnly(write.Document["security"] ?? document["security"]) ||
            !HasProviderApprovalRequestSchema(document, write))
            throw new InvalidDataException(
                "The live Gateway does not support the request-bound Platform Policy approval contract.");
    }

    private static bool HasProjectAuthorizationHeader(GatewayOperation operation) =>
        operation.Parameters.Any(parameter =>
            parameter.Location == "header" &&
            parameter.Name.Equals("X-Agentweaver-Project-Authorization", StringComparison.OrdinalIgnoreCase));

    private static bool HasProviderApprovalRequestSchema(
        JsonObject document, GatewayOperation operation)
    {
        if (operation.Document["requestBody"]?["content"]?["application/json"]?["schema"]
                is not JsonObject schema ||
            String(schema, "$ref") !=
                "#/components/schemas/PlatformNativeAcsPolicyWriteRequest" ||
            document["components"]?["schemas"] is not JsonObject schemas ||
            schemas["PlatformNativeAcsPolicyWriteRequest"] is not JsonObject request ||
            request["properties"] is not JsonObject properties ||
            !properties.ContainsKey("providerHostRequest") ||
            !properties.ContainsKey("preparationId") ||
            schemas["NativeAcsPolicyProviderHostRequestBinding"] is not JsonObject binding ||
            binding["properties"] is not JsonObject bindingProperties)
            return false;

        string[] expected =
            ["requestId", "providerId", "providerRevision", "host", "port"];
        return bindingProperties.Count == expected.Length &&
               expected.All(bindingProperties.ContainsKey);
    }

    private static async Task<JsonObject> FindRequestAsync(
        IGatewayClient gateway, Guid requestId, CancellationToken ct)
    {
        string? cursor = null;
        var cursors = new HashSet<string>(StringComparer.Ordinal);
        for (var pageNumber = 0; pageNumber < MaximumApprovalPages; pageNumber++)
        {
            var response = await InvokeListAsync(gateway, MaximumLimit, cursor, ct).ConfigureAwait(false);
            if (response.Status != 200)
                throw new InvalidOperationException(ErrorMessage(response.Status, response.Body, cursor is not null));
            var page = ParsePage(response.Body, MaximumLimit);
            foreach (var rowNode in page["destinations"]!.AsArray())
            {
                var row = ValidateRow(rowNode);
                if (Guid.ParseExact(String(row, "requestId")!, "D") == requestId)
                    return row;
            }
            cursor = page["nextCursor"] is JsonValue next
                ? next.GetValue<string>()
                : null;
            if (cursor is null)
                break;
            if (!cursors.Add(cursor))
                throw new InvalidDataException(
                    "The Gateway returned a repeating platform provider host request cursor.");
        }
        throw new InvalidOperationException("The provider host request was not found in the pending request queue.");
    }

    private static async Task<GatewayResponse> InvokeListAsync(
        IGatewayClient gateway, int limit, string? cursor, CancellationToken ct)
    {
        var query = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["state"] = "requested",
            ["pageSize"] = limit.ToString(CultureInfo.InvariantCulture),
        };
        if (cursor is not null)
            query["cursor"] = cursor;
        return await gateway.InvokeAsync(
            ListOperationId, new GatewayInvocation(Query: query), ct).ConfigureAwait(false);
    }

    private static JsonObject ParsePage(JsonNode? body, int limit)
    {
        if (body is not JsonObject page ||
            !HasExactKeys(page, PageKeys) ||
            page["destinations"] is not JsonArray destinations ||
            destinations.Count > limit ||
            !NullableCursor(page["nextCursor"]))
            throw new InvalidDataException("The Gateway returned a malformed platform provider host request page.");
        return page;
    }

    private static JsonObject ProjectPage(JsonObject page)
    {
        var requests = new JsonArray();
        foreach (var node in page["destinations"]!.AsArray())
        {
            var row = ValidateRow(node);
            var projected = new JsonObject
            {
                ["requestId"] = row["requestId"]!.DeepClone(),
                ["host"] = row["host"]!.DeepClone(),
                ["port"] = row["port"]!.DeepClone(),
                ["scope"] = row["scope"]!.DeepClone(),
                ["tenantId"] = row["tenantId"]!.DeepClone(),
                ["projectId"] = row["projectId"]?.DeepClone(),
                ["providerId"] = row["providerId"]!.DeepClone(),
                ["providerRevision"] = row["providerRevision"]!.DeepClone(),
                ["requestedAt"] = row["requestedAt"]!.DeepClone(),
                ["approvalStatus"] = ApprovalStatus(row),
            };
            if (row["preparationId"] is not null)
                projected["preparationId"] = row["preparationId"]!.DeepClone();
            if (row["policyRevision"] is not null)
                projected["policyRevision"] = row["policyRevision"]!.DeepClone();
            requests.Add(projected);
        }

        return new JsonObject
        {
            ["requests"] = requests,
            ["nextCursor"] = page["nextCursor"]?.DeepClone(),
        };
    }

    private static JsonObject ValidateRow(JsonNode? node)
    {
        if (node is not JsonObject row ||
            !HasAllowedRowKeys(row) ||
            !NonEmptyUuid(row["destinationId"]) ||
            !NonEmptyUuid(row["requestId"]) ||
            !NonEmptyBoundedString(row["host"], 253, out var host) ||
            !Integer(row["port"], 1, 65535, out var portValue) ||
            PlatformEgressHostValidator.Validate(host, (int)portValue) is not null ||
            String(row, "state") != "requested" ||
            String(row, "origin") != "modelProvider" ||
            String(row, "scope") is not ("platform" or "project") ||
            !ValidProjectId(row["scope"]!.GetValue<string>(), row["projectId"]) ||
            !NonEmptyBoundedString(row["tenantId"], 256, out _) ||
            !NonEmptyBoundedString(row["providerId"], 128, out _) ||
            !Integer(row["providerRevision"], 1, long.MaxValue, out _) ||
            !NonEmptyBoundedString(row["requestedBy"], 256, out _) ||
            !Timestamp(row["requestedAt"]) ||
            !NullableUuid(row["preparationId"]) ||
            !NullablePositiveInt64(row["policyRevision"]) ||
            String(row, "approvalStatus") is not (null or "pending" or "accepted" or "enforced" or "failed" or "unavailable"))
            throw new InvalidDataException("The Gateway returned a malformed platform provider host request page.");
        return row;
    }

    private static void RequireExactRequest(
        JsonObject row, Guid requestId, string providerId, long providerRevision, string host, int port)
    {
        if (Guid.ParseExact(String(row, "requestId")!, "D") != requestId ||
            String(row, "providerId") != providerId ||
            Integer(row["providerRevision"], 1, long.MaxValue, out var actualRevision) is false ||
            actualRevision != providerRevision ||
            String(row, "host") != host ||
            Integer(row["port"], 1, 65535, out var actualPort) is false ||
            actualPort != port)
            throw new InvalidOperationException(
                "The supplied provider request binding does not match the saved request.");
    }

    private static (NativeAcsArtifact Artifact, string PolicyId, string ContentHash) ReadCurrentPolicy(
        JsonNode? body, long expectedRevision)
    {
        if (body is not JsonObject obj ||
            String(obj, "scopeType") != "platform" ||
            String(obj, "scopeId") != "default" ||
            String(obj, "policyId") is not { } policyId ||
            !NonEmptyBoundedString(obj["contentSha256"], 64, out var contentHash) ||
            !Integer(obj["revision"], 1, long.MaxValue, out var revision) ||
            obj["artifact"] is not JsonObject artifactJson)
            throw new InvalidDataException("The Gateway returned malformed current Platform Policy.");
        if (revision != expectedRevision)
            throw new InvalidOperationException(
                "The current Platform Policy revision does not match --expected-policy-revision.");
        NativeAcsArtifact artifact;
        try
        {
            artifact = JsonSerializer.Deserialize<NativeAcsArtifact>(
                    artifactJson.ToJsonString(), OutputJson)
                ?? throw new InvalidDataException();
        }
        catch (Exception exception) when (exception is JsonException or ArgumentException or NotSupportedException)
        {
            throw new InvalidDataException("The Gateway returned malformed current Platform Policy.");
        }
        if (artifact.ContentSha256 != contentHash ||
            NativeAcsArtifactHash.Compute(artifact) != contentHash)
            throw new InvalidDataException("The Gateway returned malformed current Platform Policy.");
        return (artifact, policyId, contentHash);
    }

    private static NativeAcsArtifact AddApprovedDestination(
        NativeAcsArtifact artifact, string host, int port)
    {
        var dataIndex = -1;
        for (var index = 0; index < artifact.Files.Length; index++)
        {
            if (artifact.Files[index]?.RelativePath == NetworkDataPath)
            {
                if (dataIndex >= 0)
                    throw new InvalidDataException("The current Platform Policy has duplicate network data files.");
                dataIndex = index;
            }
        }
        if (dataIndex < 0)
            throw new InvalidDataException("The current Platform Policy has no network data file.");

        JsonObject root;
        try
        {
            using var check = JsonDocument.Parse(
                artifact.Files[dataIndex]!.Bytes.ToArray(),
                new JsonDocumentOptions { MaxDepth = 32 });
            if (HasDuplicateProperties(check.RootElement))
                throw new InvalidDataException("The current Platform Policy network data has duplicate fields.");
            root = JsonNode.Parse(check.RootElement.GetRawText())!.AsObject();
        }
        catch (Exception exception) when (exception is JsonException or DecoderFallbackException)
        {
            throw new InvalidDataException("The current Platform Policy network data is malformed.");
        }
        var approved = root["agentweaver"]?["platform_egress"]?["approved"] as JsonArray
            ?? throw new InvalidDataException("The current Platform Policy network data is malformed.");
        var destinations = new List<(string Host, int Port)>();
        foreach (var item in approved)
        {
            if (item is not JsonObject destination ||
                destination.Count != 2 ||
                !NonEmptyBoundedString(destination["host"], 253, out var destinationHost) ||
                !Integer(destination["port"], 1, 65535, out var destinationPort) ||
                PlatformEgressHostValidator.Validate(destinationHost, (int)destinationPort) is not null)
                throw new InvalidDataException("The current Platform Policy network data is malformed.");
            destinations.Add((destinationHost, (int)destinationPort));
        }
        destinations.Add((host, port));
        if (destinations.Count != destinations.Distinct().Count())
            destinations = destinations.Distinct().ToList();
        approved.Clear();
        foreach (var destination in destinations
                     .OrderBy(item => item.Host, StringComparer.Ordinal)
                     .ThenBy(item => item.Port))
        {
            approved.Add(new JsonObject
            {
                ["host"] = destination.Host,
                ["port"] = destination.Port,
            });
        }
        var changedFiles = artifact.Files.ToArray();
        changedFiles[dataIndex] = new NativeAcsArtifactFile(
            NetworkDataPath, StrictUtf8.GetBytes(root.ToJsonString()).ToImmutableArray());
        var changed = artifact with
        {
            Files = changedFiles.ToImmutableArray(),
            ContentSha256 = string.Empty,
        };
        return changed with { ContentSha256 = NativeAcsArtifactHash.Compute(changed) };
    }

    private static JsonObject ApprovalBody(
        long expectedRevision,
        NativeAcsArtifact artifact,
        string idempotencyKey,
        string correlationId,
        Guid requestId,
        JsonObject binding,
        Guid? preparationId) =>
        new()
        {
            ["expectedRevision"] = expectedRevision,
            ["artifact"] = JsonSerializer.SerializeToNode(artifact, OutputJson),
            ["idempotencyKey"] = idempotencyKey,
            ["reason"] = "Approve provider host request " + requestId.ToString("D"),
            ["correlationId"] = correlationId,
            ["providerHostRequest"] = binding.DeepClone(),
            ["preparationId"] = preparationId?.ToString("D"),
        };

    private static Guid ReadPreparation(
        JsonNode? body, string policyId, long expectedRevision, string expectedHeadHash, string proposedHash)
    {
        if (body is not JsonObject obj ||
            String(obj, "scopeType") != "platform" ||
            String(obj, "scopeId") != "default" ||
            String(obj, "policyId") != policyId ||
            !Guid.TryParseExact(String(obj, "preparationId"), "D", out var preparationId) ||
            preparationId == Guid.Empty ||
            String(obj, "state") != "pending" ||
            String(obj, "expectedHeadPolicyId") != policyId ||
            String(obj, "expectedHeadContentSha256") != expectedHeadHash ||
            String(obj, "proposedContentSha256") != proposedHash ||
            !Integer(obj["expectedHeadRevision"], 1, long.MaxValue, out var headRevision) ||
            headRevision != expectedRevision ||
            !Timestamp(obj["createdAt"]) ||
            obj["replayed"] is not JsonValue replayedValue ||
            !replayedValue.TryGetValue<bool>(out _))
            throw new InvalidDataException("The Gateway returned malformed provider approval preparation.");
        return preparationId;
    }

    private static JsonObject ProjectCommit(
        JsonNode? body,
        Guid preparationId,
        Guid requestId,
        string providerId,
        long providerRevision,
        string host,
        int port,
        long expectedRevision,
        string expectedHash)
    {
        if (body is not JsonObject obj ||
            String(obj, "scopeType") != "platform" ||
            String(obj, "scopeId") != "default" ||
            String(obj, "contentSha256") != expectedHash ||
            !Integer(obj["revision"], 1, long.MaxValue, out var revision) ||
            revision != expectedRevision + 1 ||
            !Guid.TryParse(String(obj, "auditId"), out var auditId) || auditId == Guid.Empty ||
            !Guid.TryParse(String(obj, "outboxId"), out var outboxId) || outboxId == Guid.Empty ||
            obj["replayed"] is not JsonValue replayedValue ||
            !replayedValue.TryGetValue<bool>(out var replayed))
            throw new InvalidDataException("The Gateway returned malformed provider approval status.");
        return new JsonObject
        {
            ["requestId"] = requestId.ToString("D"),
            ["providerId"] = providerId,
            ["providerRevision"] = providerRevision,
            ["host"] = host,
            ["port"] = port,
            ["approvalStatus"] = "accepted",
            ["preparationId"] = preparationId.ToString("D"),
            ["policyRevision"] = revision,
            ["replayed"] = replayed,
        };
    }

    private static JsonObject ProjectApproval(
        JsonObject row, Guid requestId, string providerId, long providerRevision, string host, int port) =>
        new()
        {
            ["requestId"] = requestId.ToString("D"),
            ["providerId"] = providerId,
            ["providerRevision"] = providerRevision,
            ["host"] = host,
            ["port"] = port,
            ["approvalStatus"] = ApprovalStatus(row),
            ["preparationId"] = row["preparationId"]?.DeepClone(),
            ["policyRevision"] = row["policyRevision"]?.DeepClone(),
            ["replayed"] = true,
        };

    private static bool ValidProjectId(string scope, JsonNode? projectId) =>
        scope == "platform"
            ? projectId is null
            : NonEmptyBoundedString(projectId, 32, out _);

    private static bool HasExactKeys(JsonObject node, string[] expected) =>
        node.Count == expected.Length && expected.All(node.ContainsKey);

    private static bool HasAllowedRowKeys(JsonObject node) =>
        RowKeys.All(node.ContainsKey) &&
        node.Select(kvp => kvp.Key).All(key => RowKeys.Contains(key) || OptionalRowKeys.Contains(key));

    private static string RequiredBoundedOption(CliOptions options, string name, int maximumLength)
    {
        var value = options.Single(name);
        if (string.IsNullOrWhiteSpace(value) || value.Length > maximumLength)
            throw new CliUsageException($"--{name} must be nonempty and at most {maximumLength} characters.");
        return value;
    }

    private static long PositiveInt64Option(CliOptions options, string name)
    {
        var text = options.Single(name);
        if (text is null || text.Length == 0 || text[0] == '0' ||
            text.Any(character => character is < '0' or > '9') ||
            !long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var value) ||
            value <= 0)
            throw new CliUsageException($"--{name} must be a canonical positive decimal Int64.");
        return value;
    }

    private static Guid GuidArgument(string? value, string description)
    {
        if (value is null ||
            !Guid.TryParseExact(value, "D", out var parsed) ||
            parsed == Guid.Empty)
            throw new CliUsageException($"{description} must be a nonempty canonical UUID.");
        return parsed;
    }

    private static string? String(JsonObject node, string name) =>
        node[name] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static string ApprovalStatus(JsonObject row) =>
        String(row, "approvalStatus") ?? "pending";

    private static bool NonEmptyBoundedString(JsonNode? node, int maxLength, out string text)
    {
        if (node is JsonValue value &&
            value.TryGetValue<string>(out var candidate) &&
            !string.IsNullOrWhiteSpace(candidate) &&
            candidate.Length <= maxLength)
        {
            text = candidate;
            return true;
        }
        text = string.Empty;
        return false;
    }

    private static bool NonEmptyUuid(JsonNode? node) =>
        node is JsonValue value &&
        value.TryGetValue<string>(out var text) &&
        Guid.TryParseExact(text, "D", out var parsed) &&
        parsed != Guid.Empty;

    private static bool NullableUuid(JsonNode? node) =>
        node is null || NonEmptyUuid(node);

    private static bool NullablePositiveInt64(JsonNode? node) =>
        node is null || Integer(node, 1, long.MaxValue, out _);

    private static bool NullableCursor(JsonNode? node) =>
        node is null ||
        node is JsonValue value &&
        value.TryGetValue<string>(out var cursor) &&
        !string.IsNullOrWhiteSpace(cursor) &&
        cursor.Length <= MaximumCursorLength;

    private static readonly string[] Rfc3339Formats =
    [
        "yyyy-MM-dd'T'HH:mm:ss'Z'",
        "yyyy-MM-dd'T'HH:mm:ss.f'Z'",
        "yyyy-MM-dd'T'HH:mm:ss.ff'Z'",
        "yyyy-MM-dd'T'HH:mm:ss.fff'Z'",
        "yyyy-MM-dd'T'HH:mm:ss.ffff'Z'",
        "yyyy-MM-dd'T'HH:mm:ss.fffff'Z'",
        "yyyy-MM-dd'T'HH:mm:ss.ffffff'Z'",
        "yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'",
        "yyyy-MM-dd'T'HH:mm:sszzz",
        "yyyy-MM-dd'T'HH:mm:ss.fzzz",
        "yyyy-MM-dd'T'HH:mm:ss.ffzzz",
        "yyyy-MM-dd'T'HH:mm:ss.fffzzz",
        "yyyy-MM-dd'T'HH:mm:ss.ffffzzz",
        "yyyy-MM-dd'T'HH:mm:ss.fffffzzz",
        "yyyy-MM-dd'T'HH:mm:ss.ffffffzzz",
        "yyyy-MM-dd'T'HH:mm:ss.fffffffzzz",
    ];

    private static bool Timestamp(JsonNode? node)
    {
        return node is JsonValue value &&
               value.TryGetValue<string>(out var text) &&
               DateTimeOffset.TryParseExact(
                   text,
                   Rfc3339Formats,
                   CultureInfo.InvariantCulture,
                   DateTimeStyles.AssumeUniversal,
                   out _);
    }

    private static bool Integer(JsonNode? node, long minimum, long maximum, out long value)
    {
        value = default;
        return node is JsonValue scalar &&
               scalar.TryGetValue<long>(out value) &&
               value >= minimum &&
               value <= maximum;
    }

    private static bool HasDuplicateProperties(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in element.EnumerateObject())
                if (!names.Add(property.Name) || HasDuplicateProperties(property.Value))
                    return true;
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
                if (HasDuplicateProperties(item))
                    return true;
        }
        return false;
    }

    private static bool RequiresBearerOnly(JsonNode? security)
    {
        return security is JsonArray { Count: 1 } requirements &&
               requirements[0] is JsonObject { Count: 1 } requirement &&
               requirement.First().Key.Equals("Bearer", StringComparison.OrdinalIgnoreCase) &&
               requirement.TryGetPropertyValue(requirement.First().Key, out var scopes) &&
               scopes is JsonArray;
    }

    private static bool HasExplicit200JsonResponse(JsonNode? node) =>
        node is JsonObject responses &&
        responses["200"] is JsonObject okResponse &&
        okResponse["content"] is JsonObject content &&
        content.Any(entry => GatewayContract.NormalizeMediaType(entry.Key) == "application/json");

    private static string ErrorMessage(int status, JsonNode? body, bool hasCursor)
    {
        if (hasCursor && status == 400 && body is JsonObject json &&
            String(json, "code") == "invalid_pagination")
            return "The pagination cursor is invalid. Rerun without --cursor to start from the first page.";

        return status switch
        {
            400 => "The Gateway rejected the platform provider host request query (400).",
            401 => "Sign-in is required to list platform provider host requests (401).",
            403 => "The caller is not authorized to list platform provider host requests (403).",
            503 => "Platform provider host request verification is unavailable (503).",
            _ => $"The platform provider host request list failed with HTTP {status}.",
        };
    }

    private static string ApprovalErrorMessage(int status, JsonNode? body)
    {
        var code = body is JsonObject json ? String(json, "code") : null;
        return status switch
        {
            400 => "The Gateway rejected the provider approval request (400).",
            401 => "Sign-in is required to approve provider host requests (401).",
            403 => "The caller is not authorized to approve provider host requests (403).",
            404 => "The provider host request or Platform Policy was not found (404).",
            409 when code == "provider_host_request_stale" =>
                "The saved provider host request is stale. List requests again before approval.",
            409 => "The current Platform Policy revision does not match --expected-policy-revision (409).",
            422 => "The Gateway rejected the provider approval artifact (422).",
            503 => "Platform Policy approval is unavailable (503). Rerun the same command with the same --operation-id.",
            _ => $"The provider approval failed with HTTP {status}.",
        };
    }
}
