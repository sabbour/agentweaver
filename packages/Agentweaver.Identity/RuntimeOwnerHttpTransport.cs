using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Security.Cryptography;
using Agentweaver.Abstractions;

namespace Agentweaver.Identity;

/// <summary>
/// Sends authenticated, bounded JSON requests to a fixed HTTPS owner endpoint. Redirects,
/// caching, oversized payloads, malformed contracts, and authorization failures are rejected.
/// </summary>
public static class RuntimeOwnerHttpTransport
{
    public const string ServiceBackendCaFile = "/var/run/service-backend-ca/ca.crt";
    private const string ServerAuthenticationOid = "1.3.6.1.5.5.7.3.1";
    private static readonly HashSet<string> RuntimeRunStartFailureCodes = new(StringComparer.Ordinal)
    {
        "runtime_delivery_pending",
        "runtime_delivery_failed",
        "runtime_readiness_unavailable",
        "runtime_placement_unavailable",
        "runtime_owner_context_stale",
        "sandbox_lease_expired"
    };

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 16,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };

    /// <summary>Creates a redirect-disabled handler that uses the operating system certificate trust.</summary>
    public static HttpClientHandler CreateHandler() => new() { AllowAutoRedirect = false };

    /// <summary>
    /// Creates an internal owner handler that trusts only the mounted service backend CA.
    /// Use the system-trust handler for public OIDC discovery and other public HTTPS endpoints.
    /// </summary>
    public static HttpClientHandler CreateTrustedOwnerHandler()
    {
        if (!File.Exists(ServiceBackendCaFile))
            throw new InvalidOperationException("The service backend CA ConfigMap is required.");

        return new HttpClientHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            ServerCertificateCustomValidationCallback = (_, certificate, peerChain, errors) =>
                ValidateServerCertificate(certificate, peerChain, errors, ServiceBackendCaFile),
        };
    }

    /// <summary>
    /// Returns true only when the certificate has no non-chain TLS errors, chains to the mounted root,
    /// and has server-auth usage; returns false when those checks fail. The handler checks the owner
    /// hostname, and this method rebuilds the chain because the backend root is not in system trust.
    /// </summary>
    internal static bool ValidateServerCertificate(
        X509Certificate? certificate,
        X509Chain? peerChain,
        SslPolicyErrors errors,
        string caFile,
        X509RevocationMode revocationMode = X509RevocationMode.NoCheck,
        bool disableCertificateDownloads = true)
    {
        var unexpectedErrors = errors & ~SslPolicyErrors.RemoteCertificateChainErrors;
        if (certificate is null || unexpectedErrors != SslPolicyErrors.None)
            return false;

        using var root = X509CertificateLoader.LoadCertificateFromFile(caFile);
        using var leaf = X509CertificateLoader.LoadCertificate(certificate.Export(X509ContentType.Cert));
        var extendedKeyUsage = leaf.Extensions.OfType<X509EnhancedKeyUsageExtension>().SingleOrDefault();
        if (extendedKeyUsage is null ||
            !extendedKeyUsage.EnhancedKeyUsages.Cast<Oid>().Any(oid => oid.Value == ServerAuthenticationOid))
            return false;

        using var chain = new X509Chain();
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.CustomTrustStore.Add(root);
        chain.ChainPolicy.ApplicationPolicy.Add(new Oid(ServerAuthenticationOid));
        chain.ChainPolicy.RevocationMode = revocationMode;
        chain.ChainPolicy.RevocationFlag = X509RevocationFlag.ExcludeRoot;
        chain.ChainPolicy.VerificationFlags = X509VerificationFlags.NoFlag;
        chain.ChainPolicy.DisableCertificateDownloads = disableCertificateDownloads;
        if (peerChain is not null)
        {
            foreach (var element in peerChain.ChainElements.Cast<X509ChainElement>().Skip(1))
                chain.ChainPolicy.ExtraStore.Add(element.Certificate);
        }
        return chain.Build(leaf);
    }

    /// <summary>Requires an absolute HTTPS owner origin with no path, query, or fragment.</summary>
    public static Uri RequireOwnerAddress(Uri address)
    {
        if (!RuntimeContractValidation.IsHttpsEndpoint(address) || address.AbsolutePath != "/")
            throw new RuntimeAuthorizationException("runtime_owner_address_invalid");
        return address;
    }

    /// <summary>Identifies an HTTP 503 response retained by an opted-in owner call.</summary>
    public static bool IsPreservedServiceUnavailable(Exception exception) =>
        exception is PreservedServiceUnavailableException;

    /// <summary>Sends a JSON request and requires a valid non-null JSON response.</summary>
    /// <exception cref="RuntimeAuthorizationException">The owner response is denied, redirected, cached, or malformed.</exception>
    public static Task<TResponse> SendAsync<TResponse>(
        HttpClient client, Uri ownerAddress, string path, RuntimeActorAuthorization actor,
        object? body, CancellationToken cancellationToken) where TResponse : class =>
        SendAsync<TResponse>(client, ownerAddress, path, actor, body, cancellationToken, null);

    public static Task<TResponse> SendAsync<TResponse>(
        HttpClient client, Uri ownerAddress, string path, RuntimeActorAuthorization actor,
        object? body, CancellationToken cancellationToken,
        IReadOnlySet<string>? allowedFailureCodes) where TResponse : class =>
        SendAsync<TResponse>(
            client, ownerAddress, path, actor, body, cancellationToken,
            allowedFailureCodes, preserveServiceUnavailable: false);

    public static async Task<TResponse> SendAsync<TResponse>(
        HttpClient client, Uri ownerAddress, string path, RuntimeActorAuthorization actor,
        object? body, CancellationToken cancellationToken,
        IReadOnlySet<string>? allowedFailureCodes,
        bool preserveServiceUnavailable) where TResponse : class =>
        await SendCoreAsync<TResponse>(client, ownerAddress, path, actor, body,
            allowNotFound: false, cancellationToken, allowedFailureCodes: allowedFailureCodes,
            preserveServiceUnavailable: preserveServiceUnavailable)
            .ConfigureAwait(false)
            ?? throw new RuntimeAuthorizationException("runtime_owner_contract_invalid");

    /// <summary>Sends a run-start owner request and preserves only known startup failure codes.</summary>
    public static Task<TResponse> SendRuntimeRunStartAsync<TResponse>(
        HttpClient client,
        Uri ownerAddress,
        string path,
        RuntimeActorAuthorization actor,
        object? body,
        CancellationToken cancellationToken) where TResponse : class =>
        SendRuntimeRunStartAsync<TResponse>(
            client, ownerAddress, path, actor, body, cancellationToken, null);

    public static Task<TResponse> SendRuntimeRunStartAsync<TResponse>(
        HttpClient client,
        Uri ownerAddress,
        string path,
        RuntimeActorAuthorization actor,
        object? body,
        CancellationToken cancellationToken,
        IReadOnlySet<string>? additionalFailureCodes) where TResponse : class =>
        SendRuntimeRunStartAsync<TResponse>(
            client, ownerAddress, path, actor, body, cancellationToken,
            additionalFailureCodes, null);

    public static async Task<TResponse> SendRuntimeRunStartAsync<TResponse>(
        HttpClient client,
        Uri ownerAddress,
        string path,
        RuntimeActorAuthorization actor,
        object? body,
        CancellationToken cancellationToken,
        IReadOnlySet<string>? additionalFailureCodes,
        IReadOnlySet<string>? forbiddenFailureCodes) where TResponse : class
    {
        IReadOnlySet<string> allowedFailureCodes = RuntimeRunStartFailureCodes;
        if (additionalFailureCodes is not null)
        {
            var combinedFailureCodes = new HashSet<string>(RuntimeRunStartFailureCodes, StringComparer.Ordinal);
            combinedFailureCodes.UnionWith(additionalFailureCodes);
            allowedFailureCodes = combinedFailureCodes;
        }
        return await SendCoreAsync<TResponse>(
            client, ownerAddress, path, actor, body, allowNotFound: false, cancellationToken,
            allowedFailureCodes: allowedFailureCodes,
            forbiddenFailureCodes: forbiddenFailureCodes).ConfigureAwait(false)
            ?? throw new RuntimeAuthorizationException("runtime_owner_contract_invalid");
    }

    /// <summary>Reads a JSON response and returns null only when the owner reports not found.</summary>
    public static Task<TResponse?> ReadOptionalAsync<TResponse>(
        HttpClient client, Uri ownerAddress, string path, RuntimeActorAuthorization actor,
        CancellationToken cancellationToken) where TResponse : class =>
        SendCoreAsync<TResponse>(client, ownerAddress, path, actor, null,
            allowNotFound: true, cancellationToken);

    /// <summary>Reads the authenticated terminal cleanup projection from the existing runtime-owner route.</summary>
    public static async Task<TResponse> ReadRuntimeRunStartCleanupAsync<TResponse>(
        HttpClient client, Uri ownerAddress, string path, RuntimeActorAuthorization actor,
        CancellationToken cancellationToken, int contractVersion = 1) where TResponse : class
    {
        if (contractVersion is not (1 or 2))
            throw new ArgumentOutOfRangeException(nameof(contractVersion));
        return await SendCoreAsync<TResponse>(client, ownerAddress, path, actor, null,
            allowNotFound: false, cancellationToken, runtimeRunStartCleanupVersion: contractVersion)
            .ConfigureAwait(false)
            ?? throw new RuntimeAuthorizationException("runtime_owner_contract_invalid");
    }

    /// <summary>
    /// Sends a bounded JSON request, optionally bound to a validated sandbox endpoint, and
    /// enforces response size while streaming rather than trusting Content-Length.
    /// </summary>
    public static Task<TResponse?> SendBoundedAsync<TResponse>(
        HttpClient client, Uri ownerAddress, string path, RuntimeActorAuthorization actor,
        object? body, int maximumBytes, bool allowNotFound, CancellationToken cancellationToken,
        SandboxRuntimeHttpsEndpoint? sandboxEndpoint = null)
        where TResponse : class =>
        SendBoundedAsync<TResponse>(
            client, ownerAddress, path, actor, body, maximumBytes, allowNotFound,
            cancellationToken, sandboxEndpoint, null);

    public static Task<TResponse?> SendBoundedAsync<TResponse>(
        HttpClient client, Uri ownerAddress, string path, RuntimeActorAuthorization actor,
        object? body, int maximumBytes, bool allowNotFound, CancellationToken cancellationToken,
        SandboxRuntimeHttpsEndpoint? sandboxEndpoint,
        IReadOnlySet<string>? allowedFailureCodes) where TResponse : class =>
        SendBoundedAsync<TResponse>(
            client, ownerAddress, path, actor, body, maximumBytes, allowNotFound,
            cancellationToken, sandboxEndpoint, allowedFailureCodes,
            preserveServiceUnavailable: false);

    public static Task<TResponse?> SendBoundedAsync<TResponse>(
        HttpClient client, Uri ownerAddress, string path, RuntimeActorAuthorization actor,
        object? body, int maximumBytes, bool allowNotFound, CancellationToken cancellationToken,
        SandboxRuntimeHttpsEndpoint? sandboxEndpoint,
        IReadOnlySet<string>? allowedFailureCodes,
        bool preserveServiceUnavailable) where TResponse : class =>
        SendBoundedCoreAsync<TResponse>(
            client, ownerAddress, path, actor, body, maximumBytes, allowNotFound,
            cancellationToken, sandboxEndpoint, allowedFailureCodes,
            preserveServiceUnavailable, strictHostReadiness: false);

    internal static Task<TResponse?> SendBoundedHostReadinessAsync<TResponse>(
        HttpClient client, Uri ownerAddress, string path, RuntimeActorAuthorization actor,
        int maximumBytes, CancellationToken cancellationToken,
        SandboxRuntimeHttpsEndpoint sandboxEndpoint,
        IReadOnlySet<string> allowedForbiddenCodes) where TResponse : class =>
        SendBoundedCoreAsync<TResponse>(
            client, ownerAddress, path, actor, null, maximumBytes, allowNotFound: false,
            cancellationToken, sandboxEndpoint, allowedForbiddenCodes,
            preserveServiceUnavailable: false, strictHostReadiness: true);

    private static async Task<TResponse?> SendBoundedCoreAsync<TResponse>(
        HttpClient client, Uri ownerAddress, string path, RuntimeActorAuthorization actor,
        object? body, int maximumBytes, bool allowNotFound, CancellationToken cancellationToken,
        SandboxRuntimeHttpsEndpoint? sandboxEndpoint,
        IReadOnlySet<string>? allowedFailureCodes,
        bool preserveServiceUnavailable,
        bool strictHostReadiness) where TResponse : class
    {
        if (maximumBytes is < 1 or > 4 * SessionMaterialValidation.MaximumBytes)
            throw new ArgumentOutOfRangeException(nameof(maximumBytes));
        var owner = RequireOwnerAddress(ownerAddress);
        if (sandboxEndpoint is not null)
        {
            var configureEndpoint = sandboxEndpoint.ReceiverConfigureEndpoint
                ?? throw new RuntimeAuthorizationException("runtime_sandbox_endpoint_invalid");
            try
            {
                sandboxEndpoint.ValidateForConfigureEndpoint(configureEndpoint);
            }
            catch (ArgumentException)
            {
                throw new RuntimeAuthorizationException("runtime_sandbox_endpoint_invalid");
            }
            var receiverOwner = RequireOwnerAddress(new Uri(
                configureEndpoint.GetLeftPart(UriPartial.Authority) + "/"));
            if (owner != receiverOwner)
                throw new RuntimeAuthorizationException("runtime_sandbox_endpoint_invalid");
            owner = receiverOwner;
        }
        var endpoint = new Uri(owner, path);
        if (!path.StartsWith("/", StringComparison.Ordinal) ||
            path.StartsWith("//", StringComparison.Ordinal) ||
            endpoint.Scheme != owner.Scheme || endpoint.Authority != owner.Authority ||
            endpoint.Fragment.Length != 0)
            throw new RuntimeAuthorizationException("runtime_owner_address_invalid");
        var payload = body is null ? null : JsonSerializer.SerializeToUtf8Bytes(body, body.GetType(), JsonOptions);
        if (payload?.Length > maximumBytes)
            throw new RuntimeAuthorizationException("runtime_owner_request_size_invalid");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (client.Timeout != Timeout.InfiniteTimeSpan)
            deadline.CancelAfter(client.Timeout);
        var token = deadline.Token;
        using var request = new HttpRequestMessage(body is null ? HttpMethod.Get : HttpMethod.Post, endpoint);
        if (sandboxEndpoint is not null)
        {
            request.Options.Set(RuntimeSandboxHttpTransport.EndpointOption, sandboxEndpoint);
        }
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", actor.Bearer.GetValue());
        request.Headers.CacheControl = new CacheControlHeaderValue { NoStore = true, NoCache = true };
        if (actor.TenantSelector is not null)
            request.Headers.Add("X-Agentweaver-Tenant", actor.TenantSelector);
        if (payload is not null)
        {
            request.Content = new ByteArrayContent(payload);
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        }
        using var response = await client.SendAsync(
            request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        if ((int)response.StatusCode is >= 300 and <= 399 || response.RequestMessage?.RequestUri != endpoint)
            throw new RuntimeAuthorizationException("runtime_owner_redirect_rejected");
        if (response.Headers.CacheControl?.NoStore != true)
            throw new RuntimeAuthorizationException("runtime_owner_cache_contract_invalid");
        if (allowNotFound && response.StatusCode == System.Net.HttpStatusCode.NotFound)
            return null;
        if (strictHostReadiness && response.StatusCode != System.Net.HttpStatusCode.OK)
        {
            if (response.StatusCode == System.Net.HttpStatusCode.Forbidden &&
                allowedFailureCodes is not null &&
                await ReadAllowedFailureCodeAsync(response, allowedFailureCodes, token).ConfigureAwait(false)
                    is { } failureCode)
                throw new RuntimeAuthorizationException(failureCode);
            throw new RuntimeAuthorizationException(
                (int)response.StatusCode switch
                {
                    409 => "runtime_owner_binding_changed",
                    >= 400 and <= 499 => "runtime_owner_denied",
                    >= 500 => "runtime_owner_unavailable",
                    _ => "runtime_owner_contract_invalid"
                });
        }
        if (!response.IsSuccessStatusCode)
        {
            if (preserveServiceUnavailable &&
                response.StatusCode == System.Net.HttpStatusCode.ServiceUnavailable)
                throw new PreservedServiceUnavailableException();
            if (allowedFailureCodes is not null &&
                await ReadAllowedFailureCodeAsync(response, allowedFailureCodes, token).ConfigureAwait(false)
                    is { } failureCode)
                throw new RuntimeAuthorizationException(failureCode);
            throw new RuntimeAuthorizationException(
                response.StatusCode switch
                {
                    System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden =>
                        "runtime_owner_denied",
                    System.Net.HttpStatusCode.Conflict => "runtime_owner_binding_changed",
                    _ => "runtime_owner_unavailable"
                });
        }
        if (response.Content.Headers.ContentType?.MediaType != "application/json" ||
            response.Content.Headers.ContentLength is { } length && (length <= 0 || length > maximumBytes))
            throw new RuntimeAuthorizationException("runtime_owner_response_size_invalid");
        await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        using var bytes = new MemoryStream();
        var buffer = new byte[8192];
        int count;
        while ((count = await stream.ReadAsync(
                   buffer.AsMemory(0, (int)Math.Min(buffer.Length, maximumBytes - bytes.Length + 1)), token)
                   .ConfigureAwait(false)) != 0)
        {
            if (bytes.Length + count > maximumBytes)
                throw new RuntimeAuthorizationException("runtime_owner_response_size_invalid");
            bytes.Write(buffer, 0, count);
        }
        try
        {
            return JsonSerializer.Deserialize<TResponse>(bytes.GetBuffer().AsSpan(0, (int)bytes.Length), JsonOptions)
                ?? throw new RuntimeAuthorizationException("runtime_owner_contract_invalid");
        }
        catch (JsonException)
        {
            throw new RuntimeAuthorizationException("runtime_owner_contract_invalid");
        }
    }

    /// <summary>
    /// Returns the status and a deserialized JSON contract for success or JSON failure responses. A
    /// non-JSON failure returns the status with a null body.
    /// </summary>
    public static async Task<(System.Net.HttpStatusCode StatusCode, TResponse? Body)> SendBoundedOutcomeAsync<TResponse>(
        HttpClient client, Uri ownerAddress, string path, RuntimeActorAuthorization actor,
        object body, int maximumBytes, CancellationToken cancellationToken)
        where TResponse : class
    {
        if (maximumBytes is < 1 or > 4 * SessionMaterialValidation.MaximumBytes)
            throw new ArgumentOutOfRangeException(nameof(maximumBytes));
        ArgumentNullException.ThrowIfNull(body);
        var owner = RequireOwnerAddress(ownerAddress);
        var endpoint = new Uri(owner, path);
        if (!path.StartsWith("/", StringComparison.Ordinal) ||
            path.StartsWith("//", StringComparison.Ordinal) ||
            endpoint.Scheme != owner.Scheme || endpoint.Authority != owner.Authority ||
            endpoint.Fragment.Length != 0)
            throw new RuntimeAuthorizationException("runtime_owner_address_invalid");
        var payload = JsonSerializer.SerializeToUtf8Bytes(body, body.GetType(), JsonOptions);
        if (payload.Length > maximumBytes)
            throw new RuntimeAuthorizationException("runtime_owner_request_size_invalid");

        // Keep both the response headers and body within the owner's bounded deadline.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (client.Timeout != Timeout.InfiniteTimeSpan)
            deadline.CancelAfter(client.Timeout);
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", actor.Bearer.GetValue());
        request.Headers.CacheControl = new CacheControlHeaderValue { NoStore = true, NoCache = true };
        if (actor.TenantSelector is not null)
            request.Headers.Add("X-Agentweaver-Tenant", actor.TenantSelector);
        request.Content = new ByteArrayContent(payload);
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        using var response = await client.SendAsync(
            request, HttpCompletionOption.ResponseHeadersRead, deadline.Token).ConfigureAwait(false);
        if ((int)response.StatusCode is >= 300 and <= 399 || response.RequestMessage?.RequestUri != endpoint)
            throw new RuntimeAuthorizationException("runtime_owner_redirect_rejected");

        // Bare authentication responses carry no contract body; their status is still returned for fail-closed mapping.
        if (!response.IsSuccessStatusCode &&
            response.Content.Headers.ContentType?.MediaType != "application/json")
            return (response.StatusCode, null);
        if (response.Headers.CacheControl?.NoStore != true ||
            response.Content.Headers.ContentType?.MediaType != "application/json" ||
            response.Content.Headers.ContentLength is { } length && (length <= 0 || length > maximumBytes))
            throw new RuntimeAuthorizationException("runtime_owner_response_size_invalid");
        await using var stream = await response.Content.ReadAsStreamAsync(deadline.Token).ConfigureAwait(false);
        using var bytes = new MemoryStream();
        var buffer = new byte[8192];
        int count;
        while ((count = await stream.ReadAsync(
                   buffer.AsMemory(0, (int)Math.Min(buffer.Length, maximumBytes - bytes.Length + 1)), deadline.Token)
                   .ConfigureAwait(false)) != 0)
        {
            if (bytes.Length + count > maximumBytes)
                throw new RuntimeAuthorizationException("runtime_owner_response_size_invalid");
            bytes.Write(buffer, 0, count);
        }
        try
        {
            var result = JsonSerializer.Deserialize<TResponse>(
                bytes.GetBuffer().AsSpan(0, (int)bytes.Length), JsonOptions);
            return (response.StatusCode, result ??
                throw new RuntimeAuthorizationException("runtime_owner_contract_invalid"));
        }
        catch (JsonException)
        {
            throw new RuntimeAuthorizationException("runtime_owner_contract_invalid");
        }
    }

    /// <summary>Reads seed bytes and verifies exact length and digest against owner metadata.</summary>
    public static async Task<byte[]> ReadBuildTestSeedAsync(
        HttpClient client, Uri ownerAddress, string path, RuntimeActorAuthorization actor,
        SandboxBuildTestWorkspaceSource source, CancellationToken cancellationToken)
    {
        _ = source.Validate();
        return await ReadBuildTestBytesAsync(client, ownerAddress, path, actor,
            source.SeedByteLength, source.SeedSha256, "buildtest_seed", cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Reads a bounded capture document and verifies its exact length and digest.</summary>
    public static Task<byte[]> ReadBuildTestCaptureAsync(
        HttpClient client, Uri ownerAddress, string path, RuntimeActorAuthorization actor,
        SandboxBuildTestWorkspaceCaptureReference capture, CancellationToken cancellationToken)
    {
        if (capture.DocumentByteLength is < ProducedRunCaptureLimits.DocumentHeaderBytes or
                > ProducedRunCaptureLimits.MaximumDocumentBytes ||
            capture.DocumentSha256 is not { Length: 64 } || !capture.DocumentSha256.All(Uri.IsHexDigit))
            throw new RuntimeAuthorizationException("buildtest_capture_contract_invalid");
        return ReadBuildTestBytesAsync(client, ownerAddress, path, actor,
            capture.DocumentByteLength, capture.DocumentSha256, "buildtest_capture", cancellationToken);
    }

    /// <summary>Reads one exact byte range from the fixed owner origin and checks its SHA-256 digest.</summary>
    private static async Task<byte[]> ReadBuildTestBytesAsync(
        HttpClient client, Uri ownerAddress, string path, RuntimeActorAuthorization actor,
        long byteLength, string sha256, string codePrefix, CancellationToken cancellationToken)
    {
        var owner = RequireOwnerAddress(ownerAddress);
        var endpoint = new Uri(owner, path);
        if (!path.StartsWith("/", StringComparison.Ordinal) ||
            path.StartsWith("//", StringComparison.Ordinal) ||
            endpoint.Scheme != owner.Scheme || endpoint.Authority != owner.Authority ||
            endpoint.Fragment.Length != 0)
            throw new RuntimeAuthorizationException(codePrefix + "_owner_address_invalid");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (client.Timeout != Timeout.InfiniteTimeSpan)
            deadline.CancelAfter(client.Timeout);
        var readToken = deadline.Token;
        using var request = new HttpRequestMessage(HttpMethod.Get, endpoint);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", actor.Bearer.GetValue());
        request.Headers.CacheControl = new CacheControlHeaderValue { NoStore = true, NoCache = true };
        if (actor.TenantSelector is not null)
            request.Headers.Add("X-Agentweaver-Tenant", actor.TenantSelector);
        using var response = await client.SendAsync(
            request, HttpCompletionOption.ResponseHeadersRead, readToken).ConfigureAwait(false);
        if ((int)response.StatusCode is >= 300 and <= 399 || response.RequestMessage?.RequestUri != endpoint)
            throw new RuntimeAuthorizationException("runtime_owner_redirect_rejected");
        if (response.StatusCode != System.Net.HttpStatusCode.OK)
            throw new RuntimeAuthorizationException(
                response.StatusCode is System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden
                    ? "runtime_owner_denied" : "runtime_owner_unavailable");
        if (response.Headers.CacheControl?.NoStore != true ||
            response.Content.Headers.ContentType?.MediaType != "application/octet-stream" ||
            response.Content.Headers.ContentLength is { } length && length != byteLength)
            throw new RuntimeAuthorizationException(codePrefix + "_contract_invalid");
        var bytes = new byte[checked((int)byteLength)];
        await using var stream = await response.Content.ReadAsStreamAsync(readToken).ConfigureAwait(false);
        try
        {
            await stream.ReadExactlyAsync(bytes, readToken).ConfigureAwait(false);
        }
        catch (EndOfStreamException)
        {
            throw new RuntimeAuthorizationException(codePrefix + "_contract_invalid");
        }
        if (await stream.ReadAsync(new byte[1], readToken).ConfigureAwait(false) != 0 ||
            !CryptographicOperations.FixedTimeEquals(
                SHA256.HashData(bytes), Convert.FromHexString(sha256)))
            throw new RuntimeAuthorizationException(codePrefix + "_integrity_invalid");
        return bytes;
    }

    private static async Task<TResponse?> SendCoreAsync<TResponse>(
        HttpClient client, Uri ownerAddress, string path, RuntimeActorAuthorization actor,
        object? body, bool allowNotFound, CancellationToken cancellationToken,
        int runtimeRunStartCleanupVersion = 0,
        IReadOnlySet<string>? allowedFailureCodes = null,
        IReadOnlySet<string>? forbiddenFailureCodes = null,
        bool preserveServiceUnavailable = false) where TResponse : class
    {
        var endpoint = new Uri(RequireOwnerAddress(ownerAddress), path);
        using var request = new HttpRequestMessage(body is null ? HttpMethod.Get : HttpMethod.Post, endpoint);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", actor.Bearer.GetValue());
        request.Headers.CacheControl = new CacheControlHeaderValue { NoStore = true, NoCache = true };
        if (runtimeRunStartCleanupVersion != 0)
            request.Headers.Add("X-Agentweaver-Runtime-Cleanup",
                runtimeRunStartCleanupVersion.ToString(System.Globalization.CultureInfo.InvariantCulture));
        if (actor.TenantSelector is not null)
            request.Headers.Add("X-Agentweaver-Tenant", actor.TenantSelector);
        if (body is not null)
            request.Content = JsonContent.Create(body, body.GetType(), options: JsonOptions);
        using var response = await client.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if ((int)response.StatusCode is >= 300 and <= 399 ||
            response.RequestMessage?.RequestUri != endpoint)
            throw new RuntimeAuthorizationException("runtime_owner_redirect_rejected");
        if (allowNotFound && response.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            if (response.Headers.CacheControl?.NoStore != true)
                throw new RuntimeAuthorizationException("runtime_owner_cache_contract_invalid");
            return null;
        }
        if (response.StatusCode == System.Net.HttpStatusCode.Forbidden &&
            (endpoint.AbsolutePath is "/internal/runtime/actions/authorize" or
                "/internal/runtime/actions/authorize-content") &&
            await IsExactNumericTurnLimitDenialAsync(response, cancellationToken).ConfigureAwait(false))
            throw new RuntimeAuthorizationException("runtime_model_turn_limit_exhausted");
        if (!response.IsSuccessStatusCode)
        {
            if (preserveServiceUnavailable &&
                response.StatusCode == System.Net.HttpStatusCode.ServiceUnavailable)
                throw new PreservedServiceUnavailableException();
            var effectiveFailureCodes = allowedFailureCodes;
            if (response.StatusCode == System.Net.HttpStatusCode.Forbidden &&
                forbiddenFailureCodes is not null)
            {
                var combined = new HashSet<string>(forbiddenFailureCodes, StringComparer.Ordinal);
                if (allowedFailureCodes is not null)
                    combined.UnionWith(allowedFailureCodes);
                effectiveFailureCodes = combined;
            }
            if (effectiveFailureCodes is not null &&
                response.Headers.CacheControl?.NoStore == true &&
                await ReadAllowedFailureCodeAsync(response, effectiveFailureCodes, cancellationToken)
                    .ConfigureAwait(false) is { } failureCode)
                throw new RuntimeAuthorizationException(failureCode) { OwnerResponseStatus = response.StatusCode };
            throw new RuntimeAuthorizationException(
                response.StatusCode switch
                {
                    System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden =>
                        "runtime_owner_denied",
                    System.Net.HttpStatusCode.Conflict => "runtime_owner_binding_changed",
                    // 428 means the run selects Guardrails checks, so the caller must resend the
                    // request with the model-turn text before the owner can issue a grant.
                    System.Net.HttpStatusCode.PreconditionRequired => "runtime_owner_content_required",
                    _ => "runtime_owner_unavailable"
                });
        }
        if (response.Headers.CacheControl?.NoStore != true)
            throw new RuntimeAuthorizationException("runtime_owner_cache_contract_invalid");
        try
        {
            return await response.Content.ReadFromJsonAsync<TResponse>(JsonOptions, cancellationToken)
                .ConfigureAwait(false) ?? throw new RuntimeAuthorizationException("runtime_owner_contract_invalid");
        }
        catch (JsonException)
        {
            throw new RuntimeAuthorizationException("runtime_owner_contract_invalid");
        }
    }

    private static async Task<string?> ReadAllowedFailureCodeAsync(
        HttpResponseMessage response,
        IReadOnlySet<string> allowedFailureCodes,
        CancellationToken cancellationToken)
    {
        const int maximumBytes = 4096;
        if (response.Content.Headers.ContentType?.MediaType != "application/json" ||
            response.Content.Headers.ContentLength is > maximumBytes)
            return null;
        try
        {
            await response.Content.LoadIntoBufferAsync(maximumBytes, cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException)
        {
            return null;
        }
        var payload = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
        if (payload.Length > maximumBytes)
            return null;
        try
        {
            using var document = JsonDocument.Parse(payload);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                return null;
            foreach (var property in new[] { "error", "code" })
            {
                if (document.RootElement.TryGetProperty(property, out var value) &&
                    value.ValueKind == JsonValueKind.String &&
                    value.GetString() is { } code && allowedFailureCodes.Contains(code))
                {
                    if (code == RuntimeWorkflowPolicyReadNoSend.ReadDenied &&
                            response.StatusCode != System.Net.HttpStatusCode.Forbidden ||
                        code == RuntimeWorkflowPolicyReadNoSend.ReadUnavailable &&
                            response.StatusCode != System.Net.HttpStatusCode.ServiceUnavailable)
                        return null;
                    return code;
                }
            }
            return null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private sealed class PreservedServiceUnavailableException : HttpRequestException;

    /// <summary>
    /// Returns true only for a no-store JSON response within the size and depth limits whose object has
    /// one string <c>error</c> property equal to <c>runtime_model_turn_limit_exhausted</c>; false otherwise.
    /// </summary>
    private static async Task<bool> IsExactNumericTurnLimitDenialAsync(
        HttpResponseMessage response, CancellationToken cancellationToken)
    {
        const int maximumBytes = 4096;
        if (response.Headers.CacheControl?.NoStore != true ||
            response.Content.Headers.ContentType?.MediaType != "application/json" ||
            response.Content.Headers.ContentLength is > maximumBytes)
            return false;

        try
        {
            await response.Content.LoadIntoBufferAsync(maximumBytes, cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException)
        {
            return false;
        }
        var payload = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
        if (payload.Length > maximumBytes)
            return false;

        try
        {
            using var document = JsonDocument.Parse(payload,
                new JsonDocumentOptions { MaxDepth = 4 });
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                return false;
            var properties = document.RootElement.EnumerateObject();
            if (!properties.MoveNext())
                return false;
            var error = properties.Current;
            return error.NameEquals("error") &&
                error.Value.ValueKind == JsonValueKind.String &&
                error.Value.GetString() == "runtime_model_turn_limit_exhausted" &&
                !properties.MoveNext();
        }
        catch (JsonException)
        {
            return false;
        }
    }
}
