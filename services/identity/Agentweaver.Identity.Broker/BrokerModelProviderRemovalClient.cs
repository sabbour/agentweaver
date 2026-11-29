using System.IdentityModel.Tokens.Jwt;
using System.Globalization;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.Json.Serialization;
using Agentweaver.Abstractions;
using Microsoft.IdentityModel.Tokens;

namespace Agentweaver.Identity.Broker;

internal sealed class BrokerModelProviderRemovalClient(
    IdentityBrokerOptions options,
    X509Certificate2 signingCertificate,
    HttpClient projectsClient,
    TimeProvider timeProvider)
{
    internal const string Purpose = "provider-removal";
    internal const string JwtType = ProjectAuthorizationOwnerTokenType;
    private const string ProjectAuthorizationOwnerTokenType = "agentweaver-credential-publication+jwt";
    private const int MaximumResponseBytes = 64 * 1024;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 16,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    internal Task<ModelProviderRemovalPage> PullAsync(Guid? after, CancellationToken cancellationToken) =>
        SendAsync<PendingRequest, ModelProviderRemovalPage>(
            "/pending", new(20, after), Guid.Empty, cancellationToken,
            page => page.Removals.Count <= 20 && page.Removals.All(intent => intent.IsValid));

    internal Task<ModelProviderRemovalResponse> SubmitAsync(
        ModelProviderRemovalReceipt receipt, CancellationToken cancellationToken) =>
        SendAsync<ModelProviderRemovalReceipt, ModelProviderRemovalResponse>(
            "/receipts", receipt, receipt.OperationId, cancellationToken,
            response => response.OperationId == receipt.OperationId &&
                response.Status == "complete");

    internal Task<ModelProviderCredentialCancelResponse> DrainCredentialClaimAsync(
        DrainModelProviderRemovalCredentialClaimRequest request, CancellationToken cancellationToken) =>
        SendAsync<DrainModelProviderRemovalCredentialClaimRequest, ModelProviderCredentialCancelResponse>(
            "/drain-credential-claim", request, request.RemovalOperationId, cancellationToken,
            response => response.OperationId == request.CredentialOperationId &&
                response.Outcome is "published" or "disabled" or "cancelled");

    private async Task<TResponse> SendAsync<TRequest, TResponse>(
        string suffix, TRequest input, Guid operationId, CancellationToken cancellationToken,
        Func<TResponse, bool> validate)
    {
        if (!BrokerRunBindingAuthority.TryGetSettings(options, out var address, out var audience))
            throw new InvalidOperationException("Provider removal requires the private Projects channel.");
        var endpoint = new Uri(address, "/internal/byok/provider-removals" + suffix);
        var now = timeProvider.GetUtcNow();
        var claims = new List<Claim>
        {
            new("sub", "identity-broker"),
            new("purpose", Purpose),
            new("operation_id", operationId.ToString("D")),
            new("iat", now.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture),
                ClaimValueTypes.Integer64),
        };
        var token = new JwtSecurityToken(
            issuer: options.Issuer,
            audience: audience,
            claims: claims,
            notBefore: now.UtcDateTime,
            expires: now.AddSeconds(30).UtcDateTime,
            signingCredentials: new SigningCredentials(
                new X509SecurityKey(signingCertificate), SecurityAlgorithms.RsaSha256));
        token.Header["typ"] = JwtType;
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(input, JsonOptions)),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue(
            "Bearer", new JwtSecurityTokenHandler().WriteToken(token));
        request.Headers.CacheControl = new CacheControlHeaderValue { NoStore = true, NoCache = true };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(projectsClient.Timeout);
        using var response = await projectsClient.SendAsync(
            request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode || response.Headers.CacheControl?.NoStore != true)
            throw new HttpRequestException("The provider-removal owner call failed.");
        if (response.Content.Headers.ContentLength is > MaximumResponseBytes)
            throw new HttpRequestException("The provider-removal owner response is too large.");
        await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
        await using var bounded = new MemoryStream();
        var buffer = new byte[4096];
        while (true)
        {
            var count = await stream.ReadAsync(buffer, timeout.Token).ConfigureAwait(false);
            if (count == 0)
                break;
            if (bounded.Length + count > MaximumResponseBytes)
                throw new HttpRequestException("The provider-removal owner response is too large.");
            await bounded.WriteAsync(buffer.AsMemory(0, count), timeout.Token).ConfigureAwait(false);
        }
        var bytes = bounded.ToArray();
        var result = JsonSerializer.Deserialize<TResponse>(bytes, JsonOptions);
        if (result is null || !validate(result))
            throw new JsonException("The provider-removal owner response is invalid.");
        return result;
    }

    private sealed record PendingRequest(int PageSize, Guid? AfterOperationId);
}
