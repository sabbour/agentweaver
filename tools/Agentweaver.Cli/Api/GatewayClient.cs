using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Agentweaver.Cli.Api;

/// <summary>
/// Invokes supported operations in the selected Gateway's live OpenAPI contract or guarded same-origin direct requests.
/// </summary>
public sealed partial class GatewayClient : IGatewayClient
{
    internal const string TurnContentOperation = "readSessionTurnContent";
    private const string TurnContentPath = "/api/v1/projects/{projectId}/runs/{runId}/sessions/{sessionId}/turns/{eventId}";
    private static readonly UTF8Encoding StrictTurnUtf8 = new(false, true);
    private const int MaximumOpenApiBytes = 2 * 1024 * 1024;
    private const int MaximumRequestBytes = 64 * 1024 * 1024;
    private const int MaximumResponseBytes = 64 * 1024 * 1024;
    internal const int DefaultRequestBytes = 1024 * 1024;
    private const int DefaultResponseBytes = 8 * 1024 * 1024;
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan DispatchRequestTimeout = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan StatusRequestTimeout = TimeSpan.FromSeconds(70);
    private static readonly HashSet<string> TokenCountNames =
        new(StringComparer.OrdinalIgnoreCase)
        {
            "inputTokens", "outputTokens", "cachedTokens", "cacheWriteTokens",
            "reasoningTokens", "maxPromptTokens", "promptTokens", "totalTokens",
        };
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        MaxDepth = 32,
    };
    private static readonly HashSet<string> ReservedHeaders =
        new(StringComparer.OrdinalIgnoreCase)
        {
            "authorization", "cookie", "x-agentweaver-tenant", "x-correlation-id",
            "x-agentweaver-project-authorization",
        };
    private static readonly HashSet<string> ReservedRawHeaders =
        new(StringComparer.OrdinalIgnoreCase)
        {
            "authorization", "proxy-authorization", "cookie", "set-cookie",
            "host", "content-length", "transfer-encoding", "connection", "keep-alive",
            "proxy-connection", "te", "trailer", "upgrade", "expect", "content-type",
            "x-agentweaver-tenant", "x-agentweaver-project-authorization",
            "x-correlation-id", "request-id", "traceparent",
            "forwarded", "x-http-method", "x-http-method-override", "x-method-override",
            "x-original-url", "x-rewrite-url",
        };
    private static readonly string[] CorrelationHeaders =
        ["traceparent", "request-id", "x-request-id", "x-correlation-id"];
    private static readonly Regex PathParameterRegex = new(
        @"\{(?<name>[^}:]+)(?::[^}]+)?\}",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private readonly HttpClient _httpClient;
    private readonly ICliAuthentication? _authentication;
    private readonly Uri _gateway;
    private readonly TimeSpan _requestTimeout;
    private readonly object _callsLock = new();
    private readonly List<JsonObject> _calls = [];
    private IReadOnlyDictionary<string, GatewayOperation> _operations =
        new Dictionary<string, GatewayOperation>(StringComparer.Ordinal);

    public GatewayClient(
        HttpClient httpClient,
        CliIdentity identity,
        ICliAuthentication? authentication = null)
        : this(httpClient, identity, authentication, RequestTimeout)
    {
    }

    internal GatewayClient(
        HttpClient httpClient,
        CliIdentity identity,
        ICliAuthentication? authentication,
        TimeSpan requestTimeout)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        if (requestTimeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(requestTimeout));
        _httpClient = httpClient;
        Identity = CliConfiguration.ValidateIdentity(identity);
        _authentication = authentication;
        _gateway = ValidateGateway(identity.Target.Gateway);
        _requestTimeout = requestTimeout;
    }

    public CliIdentity Identity { get; }

    /// <summary>Returns redacted diagnostic evidence for completed Gateway requests.</summary>
    /// <remarks>Each read is a deep copy; this is not the raw response payload.</remarks>
    public IReadOnlyList<JsonObject> Calls
    {
        get
        {
            lock (_callsLock)
                return _calls.Select(call => (JsonObject)call.DeepClone()).ToArray();
        }
    }

    public Task<JsonObject> DiscoverAsync(CancellationToken ct) => DiscoverAsync(ct, recordEvidence: true);

    public async Task<JsonObject> DiscoverAsync(CancellationToken ct, bool recordEvidence)
    {
        _operations = new Dictionary<string, GatewayOperation>(StringComparer.Ordinal);
        var call = await SendAsync(
            Identity,
            "GET",
            "/openapi/v1.json",
            null,
            null,
            authenticated: false,
            maximumResponseBytes: MaximumOpenApiBytes,
            acceptedMediaTypes: ["application/json"],
            responseHeaders: [],
            onEventChunk: null,
            ct, recordEvidence: recordEvidence).ConfigureAwait(false);
        if (call.Status != (int)HttpStatusCode.OK ||
            call.Body is not JsonObject document)
        {
            throw new InvalidDataException("The live Gateway OpenAPI document is missing or invalid.");
        }

        var operations = GatewayContract.Parse(document);
        _operations = operations;
        return document;
    }

    public async Task<JsonObject> ReadTurnContentDigestAsync(
        IReadOnlyDictionary<string, string> path, CancellationToken ct)
    {
        if (path.Count != 4 ||
            Identity.ProjectId is not { } projectId || Identity.RunId is not { } runId ||
            !path.TryGetValue("projectId", out var requestedProject) || requestedProject != projectId ||
            !path.TryGetValue("runId", out var requestedRun) || requestedRun != runId ||
            !path.TryGetValue("sessionId", out var sessionId) || string.IsNullOrWhiteSpace(sessionId) ||
            !path.TryGetValue("eventId", out var eventId) || !Guid.TryParseExact(eventId, "D", out var eventGuid) ||
            eventGuid == Guid.Empty)
            throw new InvalidDataException("The turn read requires the exact run-bound path.");

        var operations = await EnsureDiscoveredAsync(ct, recordEvidence: false).ConfigureAwait(false);
        if (!operations.TryGetValue(TurnContentOperation, out var operation) ||
            operation.Method != "GET" || operation.Path != TurnContentPath ||
            !operation.ResponseMediaTypes.Contains("application/json", StringComparer.Ordinal) ||
            !operations.TryGetValue("getAuthorizationContext", out var preflight) ||
            preflight.Method != "GET" || preflight.Path != "/api/v1/authorization/context")
            throw new InvalidDataException("The Gateway does not advertise the expected turn read.");

        var invocation = new GatewayInvocation(PathParameters: path);
        var (requestPath, query, headers, body) = PrepareRequest(operation, invocation);
        if (query.Count != 0 || headers.Count != 0 || body is not null)
            throw new InvalidDataException("The Gateway turn read must not require additional request inputs.");

        var bearer = await GetBearerAsync(Identity, ct).ConfigureAwait(false);
        await ReadAuthorizationContextAsync(Identity, bearer, ct, recordEvidence: false).ConfigureAwait(false);
        var response = await InvokeCoreAsync(operation, invocation, Identity, bearer, projectBearer: null,
            skipAuthorizationPreflight: true, ct, pathOverride: requestPath, recordEvidence: false,
            turnDigestPath: path).ConfigureAwait(false);
        return (JsonObject)response.Body!;
    }

    private static JsonObject ProjectTurnDigest(byte[] bytes, IReadOnlyDictionary<string, string> path)
    {
        StrictTurnUtf8.GetCharCount(bytes);
        using var document = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 8 });
        var turn = document.RootElement;
        var identity = turn.GetProperty("identity");
        var eventId = turn.GetProperty("eventId").GetGuid();
        if (turn.EnumerateObject().Count() != 3 || identity.EnumerateObject().Count() != 3 ||
            eventId != Guid.ParseExact(path["eventId"], "D") ||
            identity.GetProperty("projectId").GetString() != path["projectId"] ||
            identity.GetProperty("runId").GetString() != path["runId"] ||
            identity.GetProperty("sessionId").GetString() != path["sessionId"] ||
            turn.GetProperty("text").GetString() is not { } text)
            throw new InvalidDataException("The Gateway turn does not match the requested identity.");

        return new JsonObject
        {
            ["projectId"] = path["projectId"],
            ["runId"] = path["runId"],
            ["sessionId"] = path["sessionId"],
            ["eventId"] = eventId.ToString("D"),
            ["contentSha256"] = Convert.ToHexStringLower(SHA256.HashData(StrictTurnUtf8.GetBytes(text))),
        };
    }

    public async Task<JsonObject> ValidateAuthorizationContextAsync(CancellationToken ct)
    {
        var operations = await EnsureDiscoveredAsync(ct).ConfigureAwait(false);
        if (!operations.TryGetValue("getAuthorizationContext", out var operation) ||
            operation.Path != "/api/v1/authorization/context" ||
            operation.Method != "GET")
        {
            throw new InvalidDataException("The live Gateway contract does not expose authorization context.");
        }

        var bearer = await GetBearerAsync(Identity, ct).ConfigureAwait(false);
        var result = await InvokeCoreAsync(
            operation,
            new GatewayInvocation(),
            Identity,
            bearer,
            projectBearer: null,
            skipAuthorizationPreflight: true,
            ct).ConfigureAwait(false);
        if (result.Status != (int)HttpStatusCode.OK ||
            result.Body is not JsonObject context)
        {
            throw new UnauthorizedAccessException("The Gateway authorization-context request was denied or invalid.");
        }

        ValidateContext(context, Identity);
        return context;
    }

    internal async Task<ImportTargetContext> ReadImportTargetContextAsync(CancellationToken ct)
    {
        var bearer = await GetBearerAsync(Identity, ct).ConfigureAwait(false);
        return await ReadImportTargetContextAsync(bearer, ct).ConfigureAwait(false);
    }

    private async Task<ImportTargetContext> ReadImportTargetContextAsync(string bearer, CancellationToken ct)
    {
        var operations = await EnsureDiscoveredAsync(ct).ConfigureAwait(false);
        if (Identity.ProjectId is not null || Identity.RunId is not null ||
            !operations.TryGetValue("getAuthorizationTargetContext", out var operation) ||
            operation.Method != "GET" || operation.Path != "/api/v1/authorization/target-context")
            throw ByokImportContract.Invalid();
        var caller = await ReadAuthorizationContextAsync(Identity, bearer, ct, recordEvidence: false).ConfigureAwait(false);
        var response = await InvokeCoreAsync(operation, new GatewayInvocation(), Identity, bearer,
            projectBearer: null, skipAuthorizationPreflight: true, ct, recordEvidence: false).ConfigureAwait(false);
        if (response.Status != (int)HttpStatusCode.OK || response.Body is not JsonObject target ||
            !response.Headers.TryGetValue("Cache-Control", out var cache) ||
            !CacheControlHeaderValue.TryParse(cache, out var cacheControl) || !cacheControl.NoStore ||
            target.Count != 9 || !target.ContainsKey("installationId") ||
            GatewayContract.String(target, "installationId") is not { } installation ||
            !Guid.TryParseExact(installation, "D", out var id) || id == Guid.Empty ||
            installation != id.ToString("D"))
            throw ByokImportContract.Invalid();
        if (GatewayContract.String(target, "actorId") != GatewayContract.String(caller, "actorId"))
            throw new ImportTargetMismatchException();
        var context = (JsonObject)target.DeepClone();
        context.Remove("installationId");
        try { ValidateContext(context, Identity); }
        catch (UnauthorizedAccessException) { throw new ImportTargetMismatchException(); }
        return new ImportTargetContext(
            new Uri(GatewayContract.String(target, "issuer")!, UriKind.Absolute).AbsoluteUri.TrimEnd('/'),
            GatewayContract.String(target, "tenantId")!,
            GatewayContract.String(target, "actorId")!, id);
    }

    internal async Task<GatewayResponse> InvokeImportCreateAsync(
        JsonObject body, ImportTargetContext expected, Action onDispatch, CancellationToken ct)
    {
        var operations = await EnsureDiscoveredAsync(ct).ConfigureAwait(false);
        if (!operations.TryGetValue("createPlatformByokProviderDraft", out var operation) ||
            operation.Method != "POST" || operation.Path != "/api/v1/platform/byok-providers" ||
            GatewayContract.String(body, "targetInstallationId") != expected.InstallationId.ToString("D"))
            throw ByokImportContract.Invalid();
        var invocation = new GatewayInvocation(Body: body);
        var (path, query, headers, bytes) = PrepareRequest(operation, invocation);
        var bearer = await GetBearerAsync(Identity, ct).ConfigureAwait(false);
        var actual = await ReadImportTargetContextAsync(bearer, ct).ConfigureAwait(false);
        if (actual != expected) throw new ImportTargetMismatchException();
        return await InvokeCoreAsync(operation, invocation with { Query = query, Headers = headers },
            Identity, bearer, projectBearer: null, skipAuthorizationPreflight: true, ct,
            pathOverride: path, bodyBytesOverride: bytes, onDispatch: onDispatch, recordEvidence: false).ConfigureAwait(false);
    }

    internal void ValidateImportRequests(IEnumerable<JsonObject> bodies)
    {
        if (!_operations.TryGetValue("createPlatformByokProviderDraft", out var operation))
            throw ByokImportContract.Invalid();
        foreach (var body in bodies)
            _ = PrepareRequest(operation, new GatewayInvocation(Body: body));
    }

    public async Task<GatewayResponse> InvokeAsync(
        string operationId,
        GatewayInvocation invocation,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(operationId);
        ArgumentNullException.ThrowIfNull(invocation);

        var recordAuxiliaryEvidence = operationId != "listPlatformEgressDestinations";
        var operations = await EnsureDiscoveredAsync(ct, recordEvidence: recordAuxiliaryEvidence).ConfigureAwait(false);
        if (!operations.TryGetValue(operationId, out var operation))
            throw new InvalidOperationException("The requested operation was not found in the live Gateway contract.");

        var (path, query, requestHeaders, bodyBytes) = PrepareRequest(operation, invocation);
        var primaryBearer = await GetBearerAsync(Identity, ct).ConfigureAwait(false);
        // A selected tenant or project/run is only a selector; confirm its current owner context before any operation.
        var callerContext = operationId == "getAuthorizationContext"
            ? null
            : await ReadAuthorizationContextAsync(Identity, primaryBearer, ct, recordEvidence: recordAuxiliaryEvidence).ConfigureAwait(false);

        string? projectBearer = null;
        if (operation.Parameters.Any(parameter =>
                parameter.Location == "header" &&
                parameter.Name.Equals("X-Agentweaver-Project-Authorization", StringComparison.OrdinalIgnoreCase)))
        {
            if (callerContext is null)
                throw new InvalidOperationException("Dual-authorization operations require a prior tenant authorization check.");
            // Project-admin credentials are unbound; compare the Broker actors and tenant before combining them.
            var projectIdentity = CreateProjectAuthorizationIdentity();
            projectBearer = await GetBearerAsync(projectIdentity, ct).ConfigureAwait(false);
            var projectContext = await ReadAuthorizationContextAsync(
                projectIdentity,
                projectBearer,
                ct).ConfigureAwait(false);
            if (!string.Equals(
                    GatewayContract.String(callerContext, "actorId"),
                    GatewayContract.String(projectContext, "actorId"),
                    StringComparison.Ordinal) ||
                !string.Equals(
                    GatewayContract.String(callerContext, "tenantId"),
                    GatewayContract.String(projectContext, "tenantId"),
                    StringComparison.Ordinal))
            {
                throw new UnauthorizedAccessException(
                    "The run and project authorization credentials do not belong to the same actor and tenant.");
            }
        }

        var response = await InvokeCoreAsync(
            operation,
            invocation with
            {
                PathParameters = invocation.PathParameters,
                Query = query,
                Headers = requestHeaders,
                Body = invocation.Body,
            },
            Identity,
            primaryBearer,
            projectBearer,
            skipAuthorizationPreflight: true,
            ct,
            pathOverride: path,
            bodyBytesOverride: bodyBytes).ConfigureAwait(false);
        if (operationId == "getAuthorizationContext" &&
            response.Status == (int)HttpStatusCode.OK &&
            response.Body is JsonObject context)
        {
            ValidateContext(context, Identity);
        }
        return response;
    }

    public async Task<GatewayResponse> InvokeOctetStreamAsync(
        string operationId,
        GatewayInvocation invocation,
        byte[] body,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(operationId);
        ArgumentNullException.ThrowIfNull(invocation);
        ArgumentNullException.ThrowIfNull(body);

        var operations = await EnsureDiscoveredAsync(ct).ConfigureAwait(false);
        if (!operations.TryGetValue(operationId, out var operation))
            throw new InvalidOperationException($"Unknown API operation: {operationId}");
        if (operation.RequestBodyMediaTypes is { Count: > 0 } &&
            !operation.RequestBodyMediaTypes.Contains("application/octet-stream", StringComparer.Ordinal))
            throw new InvalidOperationException("This API operation does not accept an application/octet-stream request body.");

        var bearer = await GetBearerAsync(Identity, ct).ConfigureAwait(false);
        _ = await ReadAuthorizationContextAsync(Identity, bearer, ct, recordEvidence: false).ConfigureAwait(false);

        var (pathAndQuery, _, headers, _) = PrepareRequest(operation, invocation, allowOctetStream: true);
        if (body.Length > operation.MaximumRequestBytes)
            throw new InvalidOperationException($"The request body exceeds the advertised {operation.MaximumRequestBytes}-byte limit.");

        return await SendAsync(
            Identity,
            operation.Method,
            pathAndQuery,
            body,
            bearer,
            authenticated: true,
            operation.MaximumResponseBytes,
            operation.ResponseMediaTypes,
            operation.ResponseHeaders,
            onEventChunk: null,
            ct,
            headers,
            projectBearer: null,
            operation.MaximumRequestBytes,
            operation.OperationId,
            recordEvidence: false,
            requestContentType: "application/octet-stream").ConfigureAwait(false);
    }

    /// <summary>
    /// Sends a same-origin REST request after checking the selected authorization context, without OpenAPI discovery.
    /// </summary>
    /// <remarks>Uses only the primary tenant bearer and does not request project authority.</remarks>
    public async Task<GatewayResponse> InvokeRawAsync(
        string method,
        string url,
        byte[]? body,
        IReadOnlyDictionary<string, string>? headers,
        bool outputRequested,
        Func<string, ValueTask>? onEventChunk,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(method);
        ArgumentException.ThrowIfNullOrWhiteSpace(url);
        var normalizedMethod = method.ToUpperInvariant();
        if (normalizedMethod is not ("GET" or "HEAD" or "POST" or "PUT" or "PATCH" or "DELETE" or "OPTIONS"))
            throw new InvalidOperationException("The REST method is not supported.");
        if (body?.Length > DefaultRequestBytes)
            throw new InvalidOperationException($"The JSON request body exceeds its {DefaultRequestBytes}-byte limit.");

        var pathAndQuery = PrepareRawTarget(url);
        var requestHeaders = ValidateRawHeaders(headers);
        var bearer = await GetBearerAsync(Identity, ct).ConfigureAwait(false);
        await ReadRawAuthorizationContextAsync(bearer, ct).ConfigureAwait(false);
        return await SendAsync(
            Identity,
            normalizedMethod,
            pathAndQuery,
            body,
            bearer,
            authenticated: true,
            maximumResponseBytes: DefaultResponseBytes,
            acceptedMediaTypes: [],
            responseHeaders: [],
            onEventChunk: normalizedMethod == "HEAD" ? null : onEventChunk,
            ct,
            requestHeaders,
            maximumRequestBytes: DefaultRequestBytes,
            opaqueUnknownMediaTypes: true,
            acceptAnyMediaType: true,
            requireOpaqueResponse: outputRequested).ConfigureAwait(false);
    }

    /// <summary>Validates the selected context for raw calls using the primary bearer, without OpenAPI discovery.</summary>
    private async Task<JsonObject> ReadRawAuthorizationContextAsync(string bearer, CancellationToken ct)
    {
        var response = await SendAsync(
            Identity,
            "GET",
            "/api/v1/authorization/context",
            null,
            bearer,
            authenticated: true,
            maximumResponseBytes: DefaultResponseBytes,
            acceptedMediaTypes: ["application/json"],
            responseHeaders: [],
            onEventChunk: null,
            ct).ConfigureAwait(false);
        if (response.Status != (int)HttpStatusCode.OK || response.Body is not JsonObject context)
            throw new UnauthorizedAccessException("The Gateway authorization-context request was denied or invalid.");
        ValidateContext(context, Identity);
        return context;
    }

    // Raw requests carry the primary bearer, so their target must remain on the configured Gateway origin.
    private string PrepareRawTarget(string url)
    {
        if (url.Contains('\\') || url.Contains('#'))
            throw new InvalidOperationException("The REST URL cannot contain a backslash or fragment.");

        Uri target;
        if (url.StartsWith("/", StringComparison.Ordinal))
        {
            if (url.StartsWith("//", StringComparison.Ordinal))
                throw new InvalidOperationException("The REST URL must be root-relative or an absolute URL on the configured Gateway origin.");
            target = new Uri(_gateway, url);
        }
        else if (Uri.TryCreate(url, UriKind.Absolute, out var absolute))
        {
            target = absolute;
        }
        else
        {
            throw new InvalidOperationException("The REST URL must be root-relative or an absolute URL on the configured Gateway origin.");
        }

        if (!target.IsAbsoluteUri ||
            target.UserInfo.Length > 0 ||
            target.Fragment.Length > 0 ||
            !SameOrigin(_gateway, target) ||
            HasCredentialQuery(target.Query))
        {
            throw new InvalidOperationException("The REST URL must use the configured Gateway origin without credentials or fragments.");
        }
        return target.PathAndQuery;
    }

    // Reject credential-like query names rather than forwarding credentials in a raw URL.
    private static bool HasCredentialQuery(string query)
    {
        foreach (var pair in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var key = Uri.UnescapeDataString(pair.Split('=', 2)[0].Replace('+', ' '));
            var normalizedKey = new string(key.Where(char.IsLetterOrDigit).ToArray());
            if (IsSensitiveName(key) ||
                key.Equals("code", StringComparison.OrdinalIgnoreCase) ||
                key.Equals("state", StringComparison.OrdinalIgnoreCase) ||
                key.Equals("auth", StringComparison.OrdinalIgnoreCase) ||
                key.Equals("bearer", StringComparison.OrdinalIgnoreCase) ||
                key.Equals("jwt", StringComparison.OrdinalIgnoreCase) ||
                key.Equals("session", StringComparison.OrdinalIgnoreCase) ||
                normalizedKey.EndsWith("sig", StringComparison.OrdinalIgnoreCase) ||
                normalizedKey.EndsWith("signature", StringComparison.OrdinalIgnoreCase) ||
                normalizedKey.Contains("accesskey", StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    // Raw request headers must not override auth/forwarding identity or supply alternate credentials.
    private static IReadOnlyDictionary<string, string> ValidateRawHeaders(
        IReadOnlyDictionary<string, string>? headers)
    {
        if (headers is null)
            return EmptyParameters;
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, value) in headers)
        {
            if (string.IsNullOrWhiteSpace(name) ||
                name.Any(character => !IsHeaderNameCharacter(character)) ||
                value is null ||
                value.Any(character => character is '\r' or '\n' or '\0' || char.IsControl(character) && character != '\t') ||
                ReservedRawHeaders.Contains(name) ||
                name.StartsWith("proxy-", StringComparison.OrdinalIgnoreCase) ||
                name.StartsWith("x-forwarded-", StringComparison.OrdinalIgnoreCase) ||
                IsSensitiveName(name) ||
                !result.TryAdd(name, value))
            {
                throw new InvalidOperationException("The REST request contains a reserved, sensitive, invalid, or duplicate header.");
            }
        }
        return result;
    }

    private static bool IsHeaderNameCharacter(char character) =>
        char.IsAsciiLetterOrDigit(character) ||
        character is '!' or '#' or '$' or '%' or '&' or '\'' or '*' or '+' or '-' or '.' or '^' or '_' or '`' or '|' or '~';

    private async Task<GatewayResponse> InvokeCoreAsync(
        GatewayOperation operation,
        GatewayInvocation invocation,
        CliIdentity identity,
        string bearer,
        string? projectBearer,
        bool skipAuthorizationPreflight,
        CancellationToken ct,
        string? pathOverride = null,
        byte[]? bodyBytesOverride = null,
        Action? onDispatch = null,
        bool recordEvidence = true,
        IReadOnlyDictionary<string, string>? turnDigestPath = null)
    {
        if (!skipAuthorizationPreflight)
            await ValidateAuthorizationContextAsync(ct).ConfigureAwait(false);

        var (path, query, requestHeaders, bodyBytes) = pathOverride is null
            ? PrepareRequest(operation, invocation)
            : (pathOverride, invocation.Query ?? EmptyParameters, invocation.Headers ?? EmptyParameters, bodyBytesOverride);
        return await SendAsync(
            identity,
            operation.Method,
            path,
            bodyBytes,
            bearer,
            authenticated: true,
            maximumResponseBytes: operation.MaximumResponseBytes,
            acceptedMediaTypes: operation.ResponseMediaTypes,
            responseHeaders: operation.ResponseHeaders,
            onEventChunk: invocation.OnEventChunk,
            ct,
            requestHeaders,
            projectBearer,
            operation.MaximumRequestBytes,
            operation.OperationId,
            onDispatch: onDispatch,
            recordEvidence: recordEvidence,
            turnDigestPath: turnDigestPath).ConfigureAwait(false);
    }

    private static readonly IReadOnlyDictionary<string, string> EmptyParameters =
        new Dictionary<string, string>(StringComparer.Ordinal);

    private static GatewayParameter FindParameter(GatewayOperation operation, string location, string name) =>
        operation.Parameters.FirstOrDefault(parameter =>
            parameter.Location == location &&
            (location == "header"
                ? parameter.Name.Equals(name, StringComparison.OrdinalIgnoreCase)
                : parameter.Name == name))
        ?? throw new InvalidDataException($"The live Gateway operation does not define path parameter {name}.");

    private async Task<IReadOnlyDictionary<string, GatewayOperation>> EnsureDiscoveredAsync(
        CancellationToken ct, bool recordEvidence = true)
    {
        if (_operations.Count == 0)
            await DiscoverAsync(ct, recordEvidence).ConfigureAwait(false);
        return _operations;
    }

    private async Task<JsonObject> ReadAuthorizationContextAsync(
        CliIdentity identity,
        string bearer,
        CancellationToken ct,
        bool recordEvidence = true)
    {
        var operations = await EnsureDiscoveredAsync(ct).ConfigureAwait(false);
        if (!operations.TryGetValue("getAuthorizationContext", out var operation))
            throw new InvalidDataException("The live Gateway contract does not expose authorization context.");
        var result = await InvokeCoreAsync(
            operation,
            new GatewayInvocation(),
            identity,
            bearer,
            projectBearer: null,
            skipAuthorizationPreflight: true,
            ct, recordEvidence: recordEvidence).ConfigureAwait(false);
        if (result.Status != (int)HttpStatusCode.OK || result.Body is not JsonObject context)
            throw new UnauthorizedAccessException("The Gateway authorization-context request was denied or invalid.");
        ValidateContext(context, identity);
        return context;
    }

    private async Task<string> GetBearerAsync(CliIdentity identity, CancellationToken ct)
    {
        if (_authentication is null)
            throw new InvalidOperationException("Sign in with `agentweaver auth login` before invoking API operations.");
        var token = await _authentication.GetBearerAsync(identity, InteractionPolicy.Never, ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(token) ||
            token.Length > 16 * 1024 ||
            token.Any(char.IsWhiteSpace) ||
            token.Contains('\r') ||
            token.Contains('\n'))
        {
            throw new InvalidOperationException("The authentication provider did not return a valid bearer token.");
        }
        return token;
    }

    private CliIdentity CreateProjectAuthorizationIdentity()
    {
        // Keep project administration separate from the caller's exact run binding; this changes scopes, not authority.
        var scopes = Identity.Scopes
            .Where(scope => scope is not "projects.admin" and not "projects.orchestrator")
            .Append("projects.admin")
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        return Identity with { Scopes = scopes, ProjectId = null, RunId = null };
    }

    private static void ValidateContext(JsonObject context, CliIdentity identity)
    {
        // The live context must match the configured issuer and exact selectors; its grants are never minted into a JWT.
        string[] requiredKeys =
        [
            "contractVersion", "issuer", "actorId", "tenantId", "membershipRevision",
            "boundProjectId", "boundRunId", "effectiveAuthority",
        ];
        if (context.Count != requiredKeys.Length ||
            requiredKeys.Any(key => !context.ContainsKey(key)) ||
            context["contractVersion"]?.GetValue<int>() != 1 ||
            string.IsNullOrWhiteSpace(GatewayContract.String(context, "issuer")) ||
            string.IsNullOrWhiteSpace(GatewayContract.String(context, "actorId")) ||
            GatewayContract.String(context, "tenantId") != identity.Target.TenantId ||
            !TryPositiveInteger(context["membershipRevision"], out _) ||
            !OptionalIdentifier(context["boundProjectId"], out var projectId) ||
            !OptionalIdentifier(context["boundRunId"], out var runId) ||
            projectId != identity.ProjectId ||
            runId != identity.RunId ||
            runId is not null && projectId is null ||
            context["effectiveAuthority"] is not JsonArray authority ||
            authority.Any(grant => !ValidAuthorityGrant(grant)))
        {
            throw new UnauthorizedAccessException(
                "The Gateway authorization context does not match the selected tenant and project/run target.");
        }

        if (!Uri.TryCreate(GatewayContract.String(context, "issuer"), UriKind.Absolute, out var issuer) ||
            !string.Equals(
                issuer.AbsoluteUri.TrimEnd('/'),
                identity.Target.Issuer.AbsoluteUri.TrimEnd('/'),
                StringComparison.Ordinal))
        {
            throw new UnauthorizedAccessException("The Gateway authorization context came from a different issuer.");
        }
    }

    private static bool ValidAuthorityGrant(JsonNode? node)
    {
        if (node is not JsonObject grant ||
            grant.Count != 3 ||
            GatewayContract.String(grant, "resourceType") is not ("platform" or "tenant" or "project") ||
            string.IsNullOrWhiteSpace(GatewayContract.String(grant, "resourceId")) ||
            grant["permissions"] is not JsonArray permissions)
            return false;

        var names = new HashSet<string>(StringComparer.Ordinal)
        {
            "readProjects", "writeProjects", "createProjects", "readRunSelection",
            "acceptRunSelection", "cancelRun", "accessPrivateKnowledge", "readPlatformRuntimeDefaults",
            "writePlatformRuntimeDefaults",
        };
        return permissions.All(permission =>
            permission is JsonObject item &&
            item.Count == 2 &&
            item["permission"] is JsonValue permissionValue &&
            permissionValue.TryGetValue<string>(out var name) &&
            names.Contains(name) &&
            TryPositiveInteger(item["roleRevision"], out _));
    }

    private static bool OptionalIdentifier(JsonNode? node, out string? identifier)
    {
        if (node is null)
        {
            identifier = null;
            return true;
        }
        if (node is JsonValue value &&
            value.TryGetValue<string>(out var text) &&
            !string.IsNullOrWhiteSpace(text))
        {
            identifier = text;
            return true;
        }
        identifier = null;
        return false;
    }

    private static bool TryPositiveInteger(JsonNode? node, out long number)
    {
        number = 0;
        return node is JsonValue value && value.TryGetValue<long>(out number) && number > 0;
    }

    private (
        string Path,
        IReadOnlyDictionary<string, string> Query,
        IReadOnlyDictionary<string, string> Headers,
        byte[]? BodyBytes) PrepareRequest(GatewayOperation operation, GatewayInvocation invocation, bool allowOctetStream = false)
    {
        var paths = invocation.PathParameters ?? EmptyParameters;
        var query = invocation.Query ?? EmptyParameters;
        var headers = (invocation.Headers ?? EmptyParameters)
            .ToDictionary(parameter => parameter.Key, parameter => parameter.Value, StringComparer.OrdinalIgnoreCase);
        var templateNames = PathParameterRegex.Matches(operation.Path)
            .Select(match => match.Groups["name"].Value)
            .ToHashSet(StringComparer.Ordinal);
        if (paths.Keys.Any(name => !templateNames.Contains(name)))
            throw new InvalidOperationException("An API path parameter is not advertised by the live operation.");
        var ownerPath = GatewayContract.String(operation.Document, "x-agentweaver-owner-path");

        var path = PathParameterRegex.Replace(operation.Path, match =>
        {
            var name = match.Groups["name"].Value;
            if (!paths.TryGetValue(name, out var value))
                throw new InvalidOperationException($"Missing required path parameter: {name}");
            var parameter = FindParameter(operation, "path", name);
            var normalized = ValidateParameter(parameter, value);
            // The owner route marks a catch-all value; it keeps '/' and the Gateway encodes each segment the same way.
            if (ownerPath?.Contains("{**" + name + "}", StringComparison.Ordinal) == true)
            {
                if (!WorkspaceFilePath.IsSafe(normalized))
                    throw new InvalidOperationException("The API path parameter is not a safe repository path.");
                return string.Join('/', normalized.Split('/').Select(Uri.EscapeDataString));
            }
            if (normalized is "." or "..")
                throw new InvalidOperationException("Dot-segment API path parameters are not allowed.");
            ValidateBoundSelector(name, normalized);
            return Uri.EscapeDataString(normalized);
        });

        var queryDefinitions = operation.Parameters
            .Where(parameter => parameter.Location == "query")
            .ToDictionary(parameter => parameter.Name, StringComparer.Ordinal);
        if (query.Keys.Any(name => !queryDefinitions.ContainsKey(name)))
            throw new InvalidOperationException("An API query parameter is not advertised by the live operation.");
        foreach (var parameter in queryDefinitions.Values.Where(parameter => parameter.Required))
        {
            if (!query.ContainsKey(parameter.Name))
                throw new InvalidOperationException($"Missing required query parameter: {parameter.Name}");
        }

        var normalizedQuery = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var (name, value) in query)
        {
            var normalized = ValidateParameter(queryDefinitions[name], value);
            ValidateBoundSelector(name, normalized);
            normalizedQuery.Add(name, normalized);
        }

        var headerDefinitions = operation.Parameters
            .Where(parameter => parameter.Location == "header")
            .ToDictionary(parameter => parameter.Name, StringComparer.OrdinalIgnoreCase);
        foreach (var name in headers.Keys)
        {
            if (ReservedHeaders.Contains(name) || !headerDefinitions.ContainsKey(name))
                throw new InvalidOperationException("An API request header is not advertised or is reserved for identity.");
        }
        foreach (var parameter in headerDefinitions.Values)
        {
            if (parameter.Name.Equals("X-Agentweaver-Tenant", StringComparison.OrdinalIgnoreCase) ||
                parameter.Name.Equals("X-Agentweaver-Project-Authorization", StringComparison.OrdinalIgnoreCase))
                continue;
            if (parameter.Required && !headers.ContainsKey(parameter.Name))
                throw new InvalidOperationException($"Missing required header: {parameter.Name}");
            if (headers.TryGetValue(parameter.Name, out var value))
                _ = ValidateParameter(parameter, value);
        }

        if (!operation.HasRequestBody && invocation.Body is not null)
            throw new InvalidOperationException("This API operation does not accept a request body.");
        if (!allowOctetStream)
        {
            if (operation.RequestBodyMediaTypes is { Count: > 0 } &&
                invocation.Body is not null &&
                !operation.RequestBodyMediaTypes.Contains("application/json", StringComparer.Ordinal))
                throw new InvalidOperationException("This API operation does not accept a JSON request body.");
            if (operation.BodyRequired && invocation.Body is null)
                throw new InvalidOperationException("This API operation requires a JSON request body.");
        }
        if (invocation.Body is JsonObject body)
        {
            if (body["projectId"] is JsonValue projectValue &&
                projectValue.TryGetValue<string>(out var projectId))
                ValidateBoundSelector("projectId", projectId);
            if (body["runId"] is JsonValue runValue &&
                runValue.TryGetValue<string>(out var runId))
                ValidateBoundSelector("runId", runId);
        }

        var bodyBytes = invocation.Body is { } requestBody
            ? SerializeRequestBody(requestBody)
            : null;
        if (bodyBytes?.Length > operation.MaximumRequestBytes)
            throw new InvalidOperationException($"The JSON request body exceeds the advertised {operation.MaximumRequestBytes}-byte limit.");

        return (AddQuery(path, normalizedQuery), normalizedQuery, headers, bodyBytes);
    }

    private static string AddQuery(string path, IReadOnlyDictionary<string, string> query)
    {
        if (query.Count == 0)
            return path;
        var encoded = string.Join(
            "&",
            query.Select(parameter =>
                $"{Uri.EscapeDataString(parameter.Key)}={Uri.EscapeDataString(parameter.Value)}"));
        return path + "?" + encoded;
    }

    private void ValidateBoundSelector(string name, string value)
    {
        if (Identity.ProjectId is not null && name.Equals("projectId", StringComparison.OrdinalIgnoreCase) &&
            value != Identity.ProjectId ||
            Identity.RunId is not null && name.Equals("runId", StringComparison.OrdinalIgnoreCase) &&
            value != Identity.RunId)
        {
            throw new InvalidOperationException("The API request does not match the selected project/run target.");
        }
    }

    private static string ValidateParameter(GatewayParameter parameter, string value)
    {
        var type = GatewayContract.String(parameter.Schema, "type") ?? "string";
        string normalized;
        switch (type)
        {
            case "integer":
                var isInt64 = string.Equals(
                    GatewayContract.String(parameter.Schema, "format"),
                    "int64",
                    StringComparison.Ordinal);
                if (!long.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var integer) ||
                    !isInt64 && Math.Abs((double)integer) > 9_007_199_254_740_991d)
                    throw new InvalidOperationException($"Parameter {parameter.Name} must be a safe integer.");
                normalized = integer.ToString(CultureInfo.InvariantCulture);
                break;
            case "number":
                if (!double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) ||
                    !double.IsFinite(number))
                    throw new InvalidOperationException($"Parameter {parameter.Name} must be a finite number.");
                normalized = number.ToString("R", CultureInfo.InvariantCulture);
                break;
            case "boolean":
                if (!bool.TryParse(value, out var boolean))
                    throw new InvalidOperationException($"Parameter {parameter.Name} must be true or false.");
                normalized = boolean ? "true" : "false";
                break;
            default:
                normalized = value;
                break;
        }

        if (parameter.Schema["enum"] is JsonArray values &&
            !values.Any(item => EnumValueEquals(item, normalized, type)))
        {
            throw new InvalidOperationException($"Parameter {parameter.Name} is not an allowed value.");
        }

        if (parameter.Schema["minLength"] is JsonValue minLength &&
            minLength.TryGetValue<int>(out var minimumLength) &&
            normalized.Length < minimumLength ||
            parameter.Schema["maxLength"] is JsonValue maxLength &&
            maxLength.TryGetValue<int>(out var maximumLength) &&
            normalized.Length > maximumLength ||
            BelowMinimum(parameter.Schema["minimum"], normalized, type) ||
            AboveMaximum(parameter.Schema["maximum"], normalized, type))
        {
            throw new InvalidOperationException($"Parameter {parameter.Name} is outside its allowed shape.");
        }
        if (parameter.Schema["pattern"] is JsonValue patternValue &&
            patternValue.TryGetValue<string>(out var pattern))
        {
            try
            {
                if (!Regex.IsMatch(normalized, pattern, RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100)))
                    throw new InvalidOperationException($"Parameter {parameter.Name} is outside its allowed shape.");
            }
            catch (RegexMatchTimeoutException exception)
            {
                throw new InvalidOperationException($"Parameter {parameter.Name} did not match the advertised pattern.", exception);
            }
        }
        return normalized;
    }

    private static bool BelowMinimum(JsonNode? node, string normalized, string type)
    {
        if (node is not JsonValue minimum || type is not ("integer" or "number"))
            return false;
        if (type == "integer" &&
            minimum.TryGetValue<long>(out var minInt) &&
            long.TryParse(normalized, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var valueInt))
            return valueInt < minInt;
        return minimum.TryGetValue<double>(out var minDouble) &&
               double.Parse(normalized, CultureInfo.InvariantCulture) < minDouble;
    }

    private static bool AboveMaximum(JsonNode? node, string normalized, string type)
    {
        if (node is not JsonValue maximum || type is not ("integer" or "number"))
            return false;
        if (type == "integer" &&
            maximum.TryGetValue<long>(out var maxInt) &&
            long.TryParse(normalized, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var valueInt))
            return valueInt > maxInt;
        return maximum.TryGetValue<double>(out var maxDouble) &&
               double.Parse(normalized, CultureInfo.InvariantCulture) > maxDouble;
    }

    private static bool EnumValueEquals(JsonNode? node, string value, string type)
    {
        if (node is not JsonValue enumValue)
            return false;
        return type switch
        {
            "integer" when enumValue.TryGetValue<long>(out var integer) =>
                value == integer.ToString(CultureInfo.InvariantCulture),
            "number" when enumValue.TryGetValue<double>(out var number) =>
                double.TryParse(value, CultureInfo.InvariantCulture, out var parsed) && parsed.Equals(number),
            "boolean" when enumValue.TryGetValue<bool>(out var boolean) =>
                value == (boolean ? "true" : "false"),
            _ when enumValue.TryGetValue<string>(out var text) => value == text,
            _ => false,
        };
    }

    internal static TimeSpan OperationRequestTimeout(string? operationId, TimeSpan ordinaryTimeout) =>
        operationId switch
        {
            "dispatchCoordinatorExecution" => DispatchRequestTimeout,
            "readRunStatus" or "readSessionStatus" => StatusRequestTimeout,
            _ => ordinaryTimeout,
        };

    private async Task<GatewayResponse> SendAsync(
        CliIdentity identity,
        string method,
        string pathAndQuery,
        byte[]? body,
        string? bearer,
        bool authenticated,
        int maximumResponseBytes,
        IReadOnlyList<string> acceptedMediaTypes,
        IReadOnlyList<string> responseHeaders,
        Func<string, ValueTask>? onEventChunk,
        CancellationToken ct,
        IReadOnlyDictionary<string, string>? additionalHeaders = null,
        string? projectBearer = null,
        int maximumRequestBytes = MaximumRequestBytes,
        string? operationId = null,
        bool opaqueUnknownMediaTypes = false,
        bool acceptAnyMediaType = false,
        bool requireOpaqueResponse = false,
        Action? onDispatch = null,
        bool recordEvidence = true,
        string requestContentType = "application/json",
        IReadOnlyDictionary<string, string>? turnDigestPath = null)
    {
        var requestId = Guid.NewGuid();
        var started = Stopwatch.GetTimestamp();
        var hidePolicyRequest = operationId is
            "validatePlatformNativeAcsPolicy" or "validateProjectNativeAcsPolicy" or "writePlatformNativeAcsPolicy";
        var queryEvidence = RedactQuery(
            ParseQuery(pathAndQuery),
            redactCursor: operationId == "listPlatformEgressDestinations");
        var evidence = new JsonObject
        {
            ["requestId"] = requestId.ToString("D"),
            ["method"] = method,
            ["path"] = pathAndQuery.Split('?', 2)[0],
            ["query"] = queryEvidence,
            ["requestBody"] = body is null || !recordEvidence ? null : hidePolicyRequest ? "[REDACTED]" : RedactJson(ParseJson(body)),
            ["status"] = null,
            ["traceId"] = null,
            ["responseBody"] = null,
            ["responseHeaders"] = new JsonObject(),
            ["contentType"] = null,
            ["operationId"] = operationId,
        };
        var isByokCredentialStatusRead = operationId is
            "readPlatformByokProviderCredential" or "readProjectByokProviderCredential" or
            "readPlatformByokProviderCredentialOperation" or "readProjectByokProviderCredentialOperation";
        var isByokCancel = operationId is
            "disablePlatformByokProviderCredential" or "disableProjectByokProviderCredential" &&
            IsByokCancelRequest(body);
        var hidePolicyEvidence = isByokCredentialStatusRead || isByokCancel || operationId is
            "readPlatformNativeAcsPolicy" or "readPlatformNativeAcsPolicyRevision" or
            "readProjectNativeAcsPolicy" or "readProjectNativeAcsPolicyRevision" or
            "validatePlatformNativeAcsPolicy" or "validateProjectNativeAcsPolicy" or "writePlatformNativeAcsPolicy" or
            "listPlatformGovernanceDecisions" or "listProjectGovernanceDecisions" or
            "listPlatformEgressDestinations";
        if (hidePolicyEvidence)
            evidence["responseBody"] = "[REDACTED]";

        try
        {
            if (body?.Length > maximumRequestBytes || body?.Length > MaximumRequestBytes)
                throw new InvalidOperationException($"The JSON request body exceeds its {maximumRequestBytes}-byte limit.");
            var target = new Uri(_gateway, pathAndQuery);
            // Do not forward the selected bearer to a path that escaped the configured Gateway origin.
            if (!SameOrigin(_gateway, target) || target.UserInfo.Length > 0)
                throw new InvalidOperationException("Refusing to send a Gateway request outside the configured origin.");

            using var request = new HttpRequestMessage(new HttpMethod(method), target);
            request.Headers.Accept.Clear();
            if (acceptAnyMediaType)
            {
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("*/*"));
            }
            else
            {
                foreach (var mediaType in acceptedMediaTypes.Count == 0 ? ["application/json"] : acceptedMediaTypes)
                    request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(mediaType));
            }
            request.Headers.TryAddWithoutValidation("X-Correlation-Id", requestId.ToString("D"));
            if (authenticated)
            {
                if (bearer is null || identity.Target.TenantId.Length == 0)
                    throw new InvalidOperationException("Authenticated API calls require an explicit tenant and broker identity.");
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
                request.Headers.TryAddWithoutValidation("X-Agentweaver-Tenant", identity.Target.TenantId);
                if (projectBearer is not null)
                    request.Headers.TryAddWithoutValidation("X-Agentweaver-Project-Authorization", "Bearer " + projectBearer);
            }

            if (additionalHeaders is not null)
            {
                foreach (var (name, value) in additionalHeaders)
                {
                    if (ReservedHeaders.Contains(name) ||
                        name.Equals("X-Agentweaver-Project-Authorization", StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException("Request headers cannot override the selected auth identity.");
                    if (!request.Headers.TryAddWithoutValidation(name, value))
                        throw new InvalidOperationException($"The advertised request header {name} is invalid.");
                }
            }
            if (body is not null)
            {
                request.Content = new ByteArrayContent(body);
                request.Content.Headers.ContentType = new MediaTypeHeaderValue(requestContentType);
            }

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(OperationRequestTimeout(operationId, _requestTimeout));
            timeout.Token.ThrowIfCancellationRequested();
            onDispatch?.Invoke();
            using var response = await _httpClient.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                timeout.Token).ConfigureAwait(false);
            evidence["status"] = (int)response.StatusCode;
            var contentType = GatewayContract.NormalizeMediaType(
                response.Content.Headers.ContentType?.ToString() ?? string.Empty);
            if (turnDigestPath is not null &&
                (response.StatusCode != HttpStatusCode.OK || contentType != "application/json"))
                throw new InvalidDataException("The Gateway did not return turn JSON.");
            evidence["contentType"] = contentType;
            evidence["traceId"] = FindCorrelationId(response);
            var capturedHeaders = CaptureHeaders(response, responseHeaders);
            evidence["responseHeaders"] = ToJsonObject(capturedHeaders);

            if (requireOpaqueResponse &&
                contentType is ("application/json" or "application/problem+json" or "text/plain" or "text/event-stream"))
            {
                // --output creates a binary file; recognized text responses stay in normal output.
                throw new InvalidDataException("--output is only valid for a non-empty opaque binary response.");
            }

            // HEAD Content-Length describes the representation, not bytes returned by this response.
            if (!method.Equals("HEAD", StringComparison.OrdinalIgnoreCase) &&
                response.StatusCode != HttpStatusCode.NoContent &&
                response.Content.Headers.ContentLength is { } contentLength &&
                contentLength > maximumResponseBytes)
            {
                throw new InvalidDataException($"The Gateway response exceeded its {maximumResponseBytes}-byte limit.");
            }

            var streamingEventResponse = contentType == "text/event-stream" && onEventChunk is not null;
            var (bytes, textBody) = await ReadResponseAsync(
                response,
                maximumResponseBytes,
                streamingEventResponse ? onEventChunk : null,
                // SSE bodies can be long-lived; after headers, the caller controls their lifetime, not the finite-call timeout.
                streamingEventResponse ? ct : timeout.Token).ConfigureAwait(false);
            if (turnDigestPath is not null)
                return new GatewayResponse(200, ProjectTurnDigest(bytes, turnDigestPath), EmptyParameters, new())
                    { HasBody = true };
            JsonNode? responseBody = null;
            byte[]? binaryBody = null;
            if (contentType == "application/octet-stream" ||
                opaqueUnknownMediaTypes &&
                contentType is not ("application/json" or "application/problem+json" or "text/plain" or "text/event-stream"))
            {
                if (bytes.Length > 0 || !opaqueUnknownMediaTypes)
                {
                    binaryBody = bytes;
                    if (recordEvidence && !hidePolicyEvidence)
                        evidence["responseBody"] = new JsonObject
                        {
                            ["mediaType"] = contentType,
                            ["bytes"] = bytes.Length,
                        };
                }
            }
            else if (bytes.Length > 0)
            {
                // Keep the response usable by its caller; only the separate evidence copy is redacted.
                if (contentType is "application/json" or "application/problem+json")
                {
                    if (isByokCancel && (int)response.StatusCode != 200)
                    {
                        if (!HasDuplicateTopLevelKeys(bytes))
                        {
                            try
                            {
                                responseBody = ParseJson(bytes) as JsonObject;
                            }
                            catch (ArgumentException)
                            {
                                responseBody = null;
                            }
                        }
                    }
                    else
                    {
                        if ((isByokCredentialStatusRead || isByokCancel) &&
                            (int)response.StatusCode == 200 &&
                            HasDuplicateTopLevelKeys(bytes) ||
                            operationId == "listPlatformEgressDestinations" &&
                            (int)response.StatusCode == 200 &&
                            HasDuplicateJsonKeys(bytes))
                        {
                            throw new InvalidDataException("The Gateway response contained duplicate JSON fields.");
                        }
                        responseBody = ParseJson(bytes);
                    }
                    if (recordEvidence && !hidePolicyEvidence)
                        evidence["responseBody"] = operationId == "readWorkspaceRepositoryFile"
                            ? "[REDACTED]"
                            : RedactJson(responseBody);
                }
                else
                {
                    responseBody = JsonValue.Create(textBody);
                    if (recordEvidence && !hidePolicyEvidence)
                        evidence["responseBody"] = operationId == "readWorkspaceRepositoryFile"
                            ? "[REDACTED]"
                            : RedactText(textBody);
                }
            }

            if ((int)response.StatusCode is >= 200 and < 300 &&
                bytes.Length > 0 &&
                acceptedMediaTypes.Count > 0 &&
                !acceptedMediaTypes.Contains(contentType, StringComparer.Ordinal))
            {
                throw new InvalidDataException("The Gateway response media type was not advertised by the live operation.");
            }
            return new GatewayResponse(
                (int)response.StatusCode,
                responseBody,
                capturedHeaders,
                evidence,
                binaryBody)
            {
                // Use received bytes, not HEAD's advertised representation length, to report a body.
                HasBody = bytes.Length > 0,
            };
        }
        catch (Exception exception) when (exception is not OutOfMemoryException and not StackOverflowException)
        {
            evidence["error"] = isByokCredentialStatusRead || isByokCancel || operationId is "validateProjectNativeAcsPolicy" or
                "listPlatformGovernanceDecisions" or "listProjectGovernanceDecisions" or "listPlatformEgressDestinations"
                ? "[REDACTED]"
                : RedactText(exception.Message);
            if (exception is OperationCanceledException && ct.IsCancellationRequested)
                throw;
            var transportMessage = exception is OperationCanceledException && !ct.IsCancellationRequested
                ? "The Gateway request timed out."
                : isByokCredentialStatusRead || isByokCancel || operationId == "listPlatformEgressDestinations"
                    ? "The Gateway request failed."
                    : RedactText(exception.Message);
            throw new GatewayTransportException(transportMessage, exception);
        }
        finally
        {
            evidence["elapsedMs"] = Math.Max(0, Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            if (recordEvidence) AddCall(evidence);
        }
    }

    private async Task<(byte[] Bytes, string Text)> ReadResponseAsync(
        HttpResponseMessage response,
        int maximumBytes,
        Func<string, ValueTask>? onEventChunk,
        CancellationToken ct)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var bytes = new byte[8192];
        var chars = new char[8192];
        var decoder = Encoding.UTF8.GetDecoder();
        var isEventStream = onEventChunk is not null;
        var eventRedactor = isEventStream ? new SseEventRedactor(onEventChunk!) : null;
        // Response reads may split UTF-8 characters and SSE events; decode incrementally before redacting event text.
        while (true)
        {
            var count = await stream.ReadAsync(bytes, ct).ConfigureAwait(false);
            if (count == 0)
                break;
            if (buffer.Length + count > maximumBytes || buffer.Length + count > MaximumResponseBytes)
                throw new InvalidDataException($"The Gateway response exceeded its {maximumBytes}-byte limit.");
            buffer.Write(bytes, 0, count);
            if (isEventStream)
            {
                decoder.Convert(bytes, 0, count, chars, 0, chars.Length, flush: false,
                    out _, out var charsUsed, out _);
                if (charsUsed > 0)
                    await eventRedactor!.WriteAsync(new string(chars, 0, charsUsed)).ConfigureAwait(false);
            }
        }

        var raw = buffer.ToArray();
        var text = Encoding.UTF8.GetString(raw);
        if (isEventStream)
        {
            decoder.Convert([], 0, 0, chars, 0, chars.Length, flush: true,
                out _, out var charsUsed, out _);
            if (charsUsed > 0)
                await eventRedactor!.WriteAsync(new string(chars, 0, charsUsed)).ConfigureAwait(false);
            await eventRedactor!.CompleteAsync().ConfigureAwait(false);
        }
        return (raw, text);
    }

    private sealed class SseEventRedactor(Func<string, ValueTask> write)
    {
        private readonly StringBuilder _event = new();

        public async ValueTask WriteAsync(string chunk)
        {
            // Buffer through the SSE blank-line delimiter so a secret split across response reads is redacted as one event.
            foreach (var character in chunk)
            {
                _event.Append(character);
                if (EndsEvent(_event))
                {
                    await write(RedactText(_event.ToString())).ConfigureAwait(false);
                    _event.Clear();
                }
            }
        }

        public async ValueTask CompleteAsync()
        {
            if (_event.Length == 0)
                return;
            await write(RedactText(_event.ToString())).ConfigureAwait(false);
            _event.Clear();
        }

        private static bool EndsEvent(StringBuilder value) =>
            value.Length >= 2 &&
            (value[^1] == '\n' && value[^2] == '\n' ||
             value[^1] == '\r' && value[^2] == '\r') ||
            value.Length >= 4 &&
            value[^4] == '\r' && value[^3] == '\n' &&
            value[^2] == '\r' && value[^1] == '\n';
    }

    private IReadOnlyDictionary<string, string> CaptureHeaders(HttpResponseMessage response, IReadOnlyList<string> names)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in names)
        {
            var value = response.Headers.TryGetValues(name, out var responseValues)
                ? string.Join(",", responseValues)
                : response.Content.Headers.TryGetValues(name, out var contentValues)
                    ? string.Join(",", contentValues)
                    : null;
            if (value is not null && !ReservedHeaders.Contains(name) && !IsSensitiveName(name))
                result[name] = RedactText(value);
        }
        return result;
    }

    private static JsonObject ToJsonObject(IReadOnlyDictionary<string, string> values)
    {
        var result = new JsonObject();
        foreach (var (name, value) in values)
            result[name] = value;
        return result;
    }

    private static string? FindCorrelationId(HttpResponseMessage response)
    {
        foreach (var name in CorrelationHeaders)
        {
            if (response.Headers.TryGetValues(name, out var values))
                return RedactText(values.FirstOrDefault());
        }
        return null;
    }

    private static Dictionary<string, string> ParseQuery(string pathAndQuery)
    {
        var query = pathAndQuery.Split('?', 2).Skip(1).FirstOrDefault();
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (string.IsNullOrEmpty(query))
            return result;
        foreach (var pair in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = pair.Split('=', 2);
            var name = Uri.UnescapeDataString(parts[0]);
            var value = parts.Length == 2 ? Uri.UnescapeDataString(parts[1]) : string.Empty;
            result[name] = value;
        }
        return result;
    }

    private static JsonObject RedactQuery(IReadOnlyDictionary<string, string> query, bool redactCursor = false)
    {
        var result = new JsonObject();
        foreach (var (name, value) in query)
            result[name] = (redactCursor && name == "cursor") || IsSensitiveName(name)
                ? "[REDACTED]"
                : RedactText(value);
        return result;
    }

    private static JsonNode? RedactJson(JsonNode? node)
    {
        if (node is JsonObject obj)
        {
            var result = new JsonObject();
            var hasSensitiveDescriptor = obj.Any(item =>
                IsDescriptorKey(item.Key) &&
                item.Value is JsonValue descriptor &&
                descriptor.TryGetValue<string>(out var text) &&
                IsSensitiveDescriptor(text));
            foreach (var (name, value) in obj)
            {
                result[name] = (IsSensitiveName(name) &&
                    !(TokenCountNames.Contains(name) && IsSafeTokenCount(value)) ||
                    hasSensitiveDescriptor && IsDescriptorValueKey(name))
                    ? RedactSensitiveValue(value)
                    : RedactJson(value);
            }
            return result;
        }
        if (node is JsonArray array)
        {
            if (array.Count == 2 &&
                array[0] is JsonValue descriptor &&
                descriptor.TryGetValue<string>(out var descriptorText) &&
                IsSensitiveDescriptor(descriptorText))
            {
                return new JsonArray(array[0]?.DeepClone(), RedactSensitiveValue(array[1]));
            }
            var result = new JsonArray();
            foreach (var value in array)
                result.Add(RedactJson(value));
            return result;
        }
        if (node is JsonValue jsonValue && jsonValue.TryGetValue<string>(out var text))
            return JsonValue.Create(RedactText(text));
        return node?.DeepClone();
    }

    private static JsonNode? RedactSensitiveValue(JsonNode? value)
    {
        if (value is JsonObject obj)
        {
            var result = new JsonObject();
            foreach (var (name, item) in obj)
                result[name] = RedactSensitiveValue(item);
            return result;
        }
        if (value is JsonArray array)
        {
            var result = new JsonArray();
            foreach (var item in array)
                result.Add(RedactSensitiveValue(item));
            return result;
        }
        return JsonValue.Create("[REDACTED]");
    }

    private static bool IsSafeTokenCount(JsonNode? value) =>
        value is null ||
        value is JsonValue json && json.TryGetValue<double>(out var number) &&
        double.IsFinite(number) && number >= 0;

    private static bool IsDescriptorKey(string name) =>
        name.Equals("descriptor", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("header", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("key", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("label", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("name", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("type", StringComparison.OrdinalIgnoreCase);

    private static bool IsDescriptorValueKey(string name) =>
        name.Equals("val", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("value", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("values", StringComparison.OrdinalIgnoreCase);

    private static bool IsSensitiveDescriptor(string value)
    {
        var descriptor = value.Trim();
        return SensitiveDescriptorRegex().IsMatch(descriptor) ||
               SensitiveKeyDescriptorRegex().IsMatch(descriptor) ||
               descriptor.Equals("api", StringComparison.OrdinalIgnoreCase) ||
               descriptor.Equals("provider", StringComparison.OrdinalIgnoreCase);
    }

    internal static string RedactText(string? value)
    {
        if (string.IsNullOrEmpty(value))
            return value ?? string.Empty;
        if (value.TrimStart() is { Length: > 0 } trimmed && trimmed[0] is '{' or '[')
        {
            try
            {
                var json = JsonNode.Parse(value, documentOptions: new JsonDocumentOptions { MaxDepth = 32 });
                if (json is JsonObject or JsonArray)
                    return RedactJson(json)!.ToJsonString(JsonOptions);
            }
            catch (JsonException)
            {
                // Continue with text redaction for strings that only contain JSON fragments.
            }
        }
        var redacted = UrlRegex().Replace(value, SanitizeUrl);
        redacted = BearerRegex().Replace(redacted, "$1[REDACTED]");
        redacted = JwtRegex().Replace(redacted, "[REDACTED]");
        redacted = GitHubTokenRegex().Replace(redacted, "[REDACTED_GITHUB_TOKEN]");
        redacted = QuerySecretRegex().Replace(redacted, "$1[REDACTED]");
        redacted = SecretAssignmentRegex().Replace(redacted, "$1[REDACTED]");
        return SecretCanaryRegex().Replace(redacted, "[REDACTED_CANARY]");
    }

    internal static byte[] SerializeRequestBody(JsonNode body) =>
        Encoding.UTF8.GetBytes(body.ToJsonString(JsonOptions));

    private static string SanitizeUrl(Match match) =>
        Uri.TryCreate(match.Value, UriKind.Absolute, out var url)
            ? url.GetLeftPart(UriPartial.Path)
            : "[REDACTED_URL]";

    private static bool IsSensitiveName(string name)
    {
        var normalized = new string(name.Where(char.IsLetterOrDigit).ToArray());
        return normalized.Contains("token", StringComparison.OrdinalIgnoreCase) ||
               normalized.Equals("xagentweaverteamsyncselection", StringComparison.OrdinalIgnoreCase) ||
               normalized.EndsWith("selectioncode", StringComparison.OrdinalIgnoreCase) ||
               normalized.Contains("secret", StringComparison.OrdinalIgnoreCase) ||
               normalized.Contains("password", StringComparison.OrdinalIgnoreCase) ||
               normalized.Contains("cookie", StringComparison.OrdinalIgnoreCase) ||
               normalized.Contains("authorization", StringComparison.OrdinalIgnoreCase) ||
               normalized.Contains("credential", StringComparison.OrdinalIgnoreCase) ||
               normalized.Contains("apikey", StringComparison.OrdinalIgnoreCase) ||
               normalized.Contains("accesskey", StringComparison.OrdinalIgnoreCase) ||
               normalized.Contains("subscriptionkey", StringComparison.OrdinalIgnoreCase) ||
               normalized.Contains("signature", StringComparison.OrdinalIgnoreCase) ||
               normalized.Contains("executionkey", StringComparison.OrdinalIgnoreCase) ||
               normalized.Contains("providerkey", StringComparison.OrdinalIgnoreCase) ||
               normalized.Contains("privatekey", StringComparison.OrdinalIgnoreCase) ||
               normalized.Contains("kubeconfig", StringComparison.OrdinalIgnoreCase) ||
               normalized.Contains("storagestate", StringComparison.OrdinalIgnoreCase) ||
               normalized.Contains("signedurl", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsByokCancelRequest(byte[]? body)
    {
        if (body is null || body.Length == 0)
            return false;
        try
        {
            return JsonNode.Parse(body, documentOptions: new JsonDocumentOptions { MaxDepth = 32 }) is JsonObject obj &&
                   obj["cancel"] is JsonValue value &&
                   value.TryGetValue<bool>(out var cancel) &&
                   cancel;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool HasDuplicateJsonKeys(byte[] bytes)
    {
        try
        {
            var reader = new Utf8JsonReader(bytes, new JsonReaderOptions { MaxDepth = 32 });
            var stack = new Stack<HashSet<string>>();
            while (reader.Read())
            {
                switch (reader.TokenType)
                {
                    case JsonTokenType.StartObject:
                        stack.Push(new HashSet<string>(StringComparer.Ordinal));
                        break;
                    case JsonTokenType.EndObject:
                        if (stack.Count > 0)
                            stack.Pop();
                        break;
                    case JsonTokenType.PropertyName:
                        if (stack.Count > 0)
                        {
                            var name = reader.GetString();
                            if (name is not null && !stack.Peek().Add(name))
                                return true;
                        }
                        break;
                }
            }
        }
        catch (JsonException)
        {
            return false;
        }
        return false;
    }

    private static bool HasDuplicateTopLevelKeys(byte[] bytes)
    {
        try
        {
            var reader = new Utf8JsonReader(bytes, new JsonReaderOptions { MaxDepth = 32 });
            var keys = new HashSet<string>(StringComparer.Ordinal);
            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.PropertyName && reader.CurrentDepth == 1)
                {
                    var name = reader.GetString();
                    if (name is not null && !keys.Add(name))
                        return true;
                }
            }
        }
        catch (JsonException)
        {
            return false;
        }
        return false;
    }

    private static JsonNode? ParseJson(byte[] bytes)
    {
        try
        {
            return JsonNode.Parse(bytes, documentOptions: new JsonDocumentOptions { MaxDepth = 32 });
        }
        catch (JsonException)
        {
            return JsonValue.Create(Encoding.UTF8.GetString(bytes));
        }
    }

    private void AddCall(JsonObject evidence)
    {
        lock (_callsLock)
            _calls.Add((JsonObject)evidence.DeepClone());
    }

    private static Uri ValidateGateway(Uri gateway)
    {
        ArgumentNullException.ThrowIfNull(gateway);
        if (!gateway.IsAbsoluteUri ||
            gateway.UserInfo.Length > 0 ||
            gateway.Query.Length > 0 ||
            gateway.Fragment.Length > 0 ||
            gateway.AbsolutePath != "/" ||
            !(gateway.Scheme == Uri.UriSchemeHttps ||
              gateway.Scheme == Uri.UriSchemeHttp && gateway.IsLoopback))
        {
            throw new ArgumentException("Gateway URL must be an HTTPS origin root (HTTP is allowed only for loopback fixtures).");
        }
        return gateway;
    }

    private static bool SameOrigin(Uri left, Uri right) =>
        string.Equals(left.Scheme, right.Scheme, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(left.IdnHost, right.IdnHost, StringComparison.OrdinalIgnoreCase) &&
        left.Port == right.Port;

    [GeneratedRegex(@"(?i)(\bbearer\s+)[A-Za-z0-9._~+/-]+=*")]
    private static partial Regex BearerRegex();

    [GeneratedRegex(@"\beyJ[A-Za-z0-9_-]{8,}\.[A-Za-z0-9_-]{8,}\.[A-Za-z0-9_-]{8,}\b")]
    private static partial Regex JwtRegex();

    [GeneratedRegex(@"(?i)([?&](?:access[_-]?token|refresh[_-]?token|id[_-]?token|client[_-]?secret|authorization|password|code|state|api[_-]?key|access[_-]?key|subscription[_-]?key|execution[_-]?key|provider[_-]?key)=)[^&\s]+")]
    private static partial Regex QuerySecretRegex();

    [GeneratedRegex(@"https?://[^\s""'\\]+", RegexOptions.IgnoreCase)]
    private static partial Regex UrlRegex();

    [GeneratedRegex(@"(?i)((?:\\?[""']?)(?:authorization|cookie|access[_-]?token|refresh[_-]?token|id[_-]?token|token|credentials?|api[_-]?key|access[_-]?key|subscription[_-]?key|execution[_-]?key|provider[_-]?key|client[_-]?secret|secret|password|kubeconfig|storage[_-]?state|signed[_-]?url)(?:\\?[""']?)\s*[:=]\s*(?:\\?[""']?))(?:bearer\s+)?[^""'`,;\s}\]]+")]
    private static partial Regex SecretAssignmentRegex();

    [GeneratedRegex(@"\bgh(?:p|o|u|s|r)_[A-Za-z0-9_]{20,}\b")]
    private static partial Regex GitHubTokenRegex();

    [GeneratedRegex(@"\b(?:(?:credential|secret|token|bearer)[_-]?canary|canary[_-]?(?:credential|secret|token|bearer))(?:[-_][A-Za-z0-9]+)*\b", RegexOptions.IgnoreCase)]
    private static partial Regex SecretCanaryRegex();

    [GeneratedRegex(@"(?i)(?:^|[ _-])(?:authorization|cookie|token|credential|secret|password|kubeconfig|storagestate|signedurl)$")]
    private static partial Regex SensitiveDescriptorRegex();

    [GeneratedRegex(@"(?i)(?:^|[ _-])(?:api|execution|provider)[ _-]?key$")]
    private static partial Regex SensitiveKeyDescriptorRegex();
}

public sealed class GatewayTransportException(string message, Exception innerException)
    : IOException(message, innerException)
{
}
