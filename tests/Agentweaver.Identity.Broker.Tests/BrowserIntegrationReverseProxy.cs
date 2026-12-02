using System.Collections.Concurrent;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Microsoft.Extensions.DependencyInjection;

namespace Agentweaver.Identity.Broker.Tests;

internal sealed class BrowserIntegrationReverseProxy : IAsyncDisposable
{
    private const string BrokerHost = "broker.test";
    private const string IdentityProviderHost = "fake-idp.test";
    private const string WebHost = "web.broker.test";

    private readonly WebApplication _application;
    private readonly X509Certificate2 _certificate;
    private readonly ConcurrentQueue<string> _requestTrace = new();
    private BrowserIntegrationRoutingSnapshot? _routing;
    private int _port;

    private BrowserIntegrationReverseProxy(
        WebApplication application,
        X509Certificate2 certificate)
    {
        _application = application;
        _certificate = certificate;
    }

    public string BrokerAuthority => $"https://{BrokerHost}:{_port}";

    public string IdentityProviderAuthority => $"https://{IdentityProviderHost}:{_port}";

    public string WebAuthority => $"https://{WebHost}:{_port}";

    public string HostResolverRules =>
        $"MAP {BrokerHost} 127.0.0.1 , MAP {IdentityProviderHost} 127.0.0.1 , MAP {WebHost} 127.0.0.1";

    public string? BrokerAccessToken { get; private set; }

    public string RequestTrace => string.Join(Environment.NewLine, _requestTrace);

    public static async Task<BrowserIntegrationReverseProxy> StartAsync(
        int port,
        HttpClient broker,
        HttpClient gateway,
        HttpClient webClient,
        HttpClient? webCallback = null)
    {
        var proxy = await StartAsync(port);
        proxy.PublishRouting(broker, gateway, webClient, null, webCallback);
        return proxy;
    }

    public static async Task<BrowserIntegrationReverseProxy> StartAsync(int port)
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest(
            "CN=agentweaver-browser-test",
            rsa,
            HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);
        var subjectAlternativeNames = new SubjectAlternativeNameBuilder();
        subjectAlternativeNames.AddDnsName(BrokerHost);
        subjectAlternativeNames.AddDnsName(IdentityProviderHost);
        subjectAlternativeNames.AddDnsName(WebHost);
        request.CertificateExtensions.Add(subjectAlternativeNames.Build());
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, false));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment,
            false));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            new OidCollection { new("1.3.6.1.5.5.7.3.1") },
            false));
        using var generatedCertificate = request.CreateSelfSigned(
            DateTimeOffset.UtcNow.AddMinutes(-5),
            DateTimeOffset.UtcNow.AddHours(1));
        var password = Guid.NewGuid().ToString("N");
        var certificate = X509CertificateLoader.LoadPkcs12(
            generatedCertificate.Export(X509ContentType.Pfx, password),
            password,
            X509KeyStorageFlags.UserKeySet);

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.ConfigureKestrel(server =>
            server.Listen(IPAddress.Loopback, port, listen =>
            {
                listen.Protocols = Microsoft.AspNetCore.Server.Kestrel.Core.HttpProtocols.Http1;
                listen.UseHttps(certificate, options =>
                    options.SslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13);
            }));
        var application = builder.Build();
        var proxy = new BrowserIntegrationReverseProxy(application, certificate);
        application.Run(proxy.ForwardAsync);
        try
        {
            await application.StartAsync();
            var addresses = application.Services.GetRequiredService<IServer>()
                .Features.Get<IServerAddressesFeature>()?.Addresses;
            var address = addresses?.Select(value => new Uri(value)).SingleOrDefault();
            if (address is null)
                throw new InvalidOperationException("The browser HTTPS proxy did not publish a listener address.");
            proxy._port = address.Port;
            proxy._requestTrace.Enqueue(
                $"Listening: {(addresses is { Count: > 0 } ? string.Join(", ", addresses) : "<none>")}");
            return proxy;
        }
        catch
        {
            await application.DisposeAsync();
            certificate.Dispose();
            throw;
        }
    }

    public void PublishRouting(
        HttpClient broker,
        HttpClient gateway,
        HttpClient webClient,
        HttpClient? identityProvider,
        HttpClient? webCallback = null) =>
        Volatile.Write(
            ref _routing,
            new BrowserIntegrationRoutingSnapshot(
                _port,
                broker,
                gateway,
                webClient,
                identityProvider,
                webCallback));

    public void UseIdentityProvider(HttpClient identityProvider)
    {
        var routing = Volatile.Read(ref _routing)
            ?? throw new InvalidOperationException("The browser HTTPS proxy is not configured.");
        Volatile.Write(
            ref _routing,
            routing with { IdentityProvider = identityProvider });
    }

    private async Task ForwardAsync(HttpContext context)
    {
        var routing = Volatile.Read(ref _routing);
        if (routing is null)
        {
            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            return;
        }

        var host = context.Request.Host.Host;
        var path = context.Request.Path.Value ?? string.Empty;
        _requestTrace.Enqueue($"{context.Request.Method} https://{context.Request.Host}{path}{context.Request.QueryString}");
        HttpClient? destination;
        var brokerRequest = false;

        var webCallbackRequest = routing.WebCallback is not null &&
            string.Equals(host, WebHost, StringComparison.OrdinalIgnoreCase) &&
            (string.Equals(path, "/auth/callback", StringComparison.Ordinal) ||
             string.Equals(path, "/env-config.js", StringComparison.Ordinal) ||
             path.StartsWith("/assets/", StringComparison.Ordinal));
        if (webCallbackRequest)
        {
            if (string.Equals(path, "/auth/callback", StringComparison.Ordinal))
                _requestTrace.Enqueue($"Web callback Origin: {context.Request.Headers.Origin}");
            destination = routing.WebCallback;
        }
        else if (string.Equals(host, IdentityProviderHost, StringComparison.OrdinalIgnoreCase))
        {
            destination = routing.IdentityProvider;
        }
        else if (string.Equals(host, BrokerHost, StringComparison.OrdinalIgnoreCase))
        {
            if (path.StartsWith("/api/v1", StringComparison.Ordinal))
                destination = routing.Gateway;
            else if (path.StartsWith("/connect/", StringComparison.Ordinal) ||
                     path.StartsWith("/signin-", StringComparison.Ordinal))
            {
                destination = routing.Broker;
                brokerRequest = true;
            }
            else if (path.StartsWith("/auth/github/repo-app", StringComparison.Ordinal))
            {
                destination = routing.Broker;
                brokerRequest = true;
            }
            else
            {
                destination = routing.WebClient;
            }
        }
        else if (string.Equals(host, WebHost, StringComparison.OrdinalIgnoreCase))
        {
            destination = path.StartsWith("/api/v1", StringComparison.Ordinal)
                ? routing.Gateway
                : routing.WebClient;
        }
        else
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        if (destination is null)
        {
            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            return;
        }

        if (path.EndsWith("/events/live", StringComparison.Ordinal) &&
            HttpMethods.IsGet(context.Request.Method))
        {
            context.Response.StatusCode = StatusCodes.Status204NoContent;
            return;
        }

        var requestUri = webCallbackRequest
            ? $"{context.Request.Scheme}://{context.Request.Host}{context.Request.PathBase}{context.Request.Path}{context.Request.QueryString}"
            : $"{context.Request.PathBase}{context.Request.Path}{context.Request.QueryString}";
        using var request = new HttpRequestMessage(
            new HttpMethod(context.Request.Method),
            requestUri);
        if (context.Request.ContentLength is > 0 ||
            context.Request.Headers.ContainsKey("Transfer-Encoding") ||
            HttpMethods.IsPost(context.Request.Method) ||
            HttpMethods.IsPut(context.Request.Method) ||
            HttpMethods.IsPatch(context.Request.Method))
            request.Content = new ByteArrayContent(
                await ReadRequestBodyAsync(context.Request, context.RequestAborted));

        foreach (var header in context.Request.Headers)
        {
            if (header.Key.Equals("Host", StringComparison.OrdinalIgnoreCase) ||
                header.Key.Equals("Connection", StringComparison.OrdinalIgnoreCase) ||
                header.Key.Equals("Content-Length", StringComparison.OrdinalIgnoreCase) ||
                header.Key.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase) ||
                header.Key.Equals("Accept-Encoding", StringComparison.OrdinalIgnoreCase))
                continue;
            var value = string.Join(", ", header.Value.ToArray());
            if (request.Content is not null && header.Key.StartsWith("Content-", StringComparison.OrdinalIgnoreCase))
                request.Content.Headers.TryAddWithoutValidation(header.Key, value);
            else
                request.Headers.TryAddWithoutValidation(header.Key, value);
        }

        using var response = await destination.SendAsync(
            request,
            HttpCompletionOption.ResponseHeadersRead,
            context.RequestAborted);
        _requestTrace.Enqueue($"{(int)response.StatusCode} {host}{path}");
        var body = await response.Content.ReadAsByteArrayAsync(context.RequestAborted);
        if (brokerRequest && response.StatusCode == HttpStatusCode.BadRequest)
            _requestTrace.Enqueue($"Broker error: {System.Text.Encoding.UTF8.GetString(body)}");
        if (brokerRequest &&
            path.Equals("/connect/token", StringComparison.Ordinal) &&
            response.IsSuccessStatusCode)
        {
            using var tokenResponse = JsonDocument.Parse(body);
            if (tokenResponse.RootElement.TryGetProperty("access_token", out var token) &&
                token.ValueKind == JsonValueKind.String)
                BrokerAccessToken = token.GetString();
        }

        context.Response.StatusCode = (int)response.StatusCode;
        foreach (var header in response.Headers)
        {
            var values = header.Key.Equals("Location", StringComparison.OrdinalIgnoreCase)
                ? header.Value.Select(value => RewriteLocation(value, routing.Port)).ToArray()
                : header.Value.ToArray();
            context.Response.Headers.Append(header.Key, values);
        }
        foreach (var header in response.Content.Headers)
        {
            if (!header.Key.Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
                context.Response.Headers.Append(header.Key, header.Value.ToArray());
        }
        context.Response.Headers.Remove("transfer-encoding");
        context.Response.ContentLength = body.Length;
        await context.Response.Body.WriteAsync(body, context.RequestAborted);
    }

    private static string RewriteLocation(string value, int port)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var location) ||
            !location.IsDefaultPort ||
            (!string.Equals(location.Host, BrokerHost, StringComparison.OrdinalIgnoreCase) &&
             !string.Equals(location.Host, IdentityProviderHost, StringComparison.OrdinalIgnoreCase) &&
             !string.Equals(location.Host, WebHost, StringComparison.OrdinalIgnoreCase)))
            return value;

        // The test issuer stays host-only; this port routes browser redirects to the local HTTPS bridge.
        return new UriBuilder(location) { Port = port }.Uri.AbsoluteUri;
    }

    private static async Task<byte[]> ReadRequestBodyAsync(
        HttpRequest request,
        CancellationToken cancellationToken)
    {
        using var body = new MemoryStream();
        await request.Body.CopyToAsync(body, cancellationToken);
        return body.ToArray();
    }

    public async ValueTask DisposeAsync()
    {
        await _application.StopAsync();
        await _application.DisposeAsync();
        _certificate.Dispose();
    }

    public static int GetAvailablePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private sealed record BrowserIntegrationRoutingSnapshot(
        int Port,
        HttpClient Broker,
        HttpClient Gateway,
        HttpClient WebClient,
        HttpClient? IdentityProvider,
        HttpClient? WebCallback);
}
