using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Agentweaver.Abstractions;
using Agentweaver.Identity.Broker;
using Xunit;

namespace Agentweaver.Identity.Broker.Tests;

public sealed class BrokerModelProviderRemovalClientTests
{
    [Fact]
    public async Task PrivateRemovalTokenCarriesNumericIssuedAtAndReachesReceiptEndpoint()
    {
        using var rsa = RSA.Create(2048);
        using var certificate = new CertificateRequest(
            "CN=broker-removal.test", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
            .CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(1));
        var handler = new ReceiptHandler();
        using var http = new HttpClient(handler);
        var client = new BrokerModelProviderRemovalClient(
            BrokerRunBindingAuthorityTests.CreateOptions(), certificate, http, TimeProvider.System);
        var operationId = Guid.NewGuid();

        var result = await client.SubmitAsync(
            new ModelProviderRemovalReceipt(
                operationId,
                ModelProviderBindingScope.Platform,
                null,
                "provider-1",
                3,
                new string('a', 64),
                "tenant-1",
                ModelProviderRemovalReceiptOutcome.NoSlot,
                null,
                null),
            CancellationToken.None);

        Assert.Equal(operationId, result.OperationId);
        var token = new JwtSecurityTokenHandler().ReadJwtToken(handler.BearerToken);
        Assert.IsType<long>(token.Payload["iat"]);
        Assert.Equal(BrokerModelProviderRemovalClient.JwtType, token.Header.Typ);
        Assert.Equal(BrokerModelProviderRemovalClient.Purpose, token.Payload["purpose"]);
        Assert.Equal(operationId.ToString("D"), token.Payload["operation_id"]);
        Assert.Equal("https://projects.test/internal/byok/provider-removals/receipts", handler.Uri);
    }

    private sealed class ReceiptHandler : HttpMessageHandler
    {
        public string? BearerToken { get; private set; }
        public string? Uri { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Uri = request.RequestUri?.AbsoluteUri;
            BearerToken = request.Headers.Authorization?.Parameter;
            using var body = JsonDocument.Parse(
                await request.Content!.ReadAsStringAsync(cancellationToken).ConfigureAwait(false));
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    $$"""{"operationId":"{{body.RootElement.GetProperty("operationId").GetGuid():D}}","status":"complete"}""",
                    Encoding.UTF8,
                    "application/json"),
            };
            response.Headers.CacheControl = new System.Net.Http.Headers.CacheControlHeaderValue
            {
                NoStore = true,
            };
            return response;
        }
    }
}
