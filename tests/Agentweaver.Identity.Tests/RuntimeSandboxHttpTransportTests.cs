using System.Net;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Agentweaver.Abstractions;
using Agentweaver.Identity;
using Xunit;

namespace Agentweaver.Identity.Tests;

public sealed class RuntimeSandboxHttpTransportTests
{
    [Fact]
    public async Task VerifyHealthUsesTheOwnedConfigureAudienceWithoutSendingCredentials()
    {
        var endpoint = Endpoint();
        using var handler = new HealthHandler("{\"status\":\"live\"}");
        using var client = new HttpClient(handler);

        await RuntimeSandboxHttpTransport.VerifyHealthAsync(client, endpoint, CancellationToken.None);

        Assert.Equal(HttpMethod.Get, handler.Method);
        Assert.Equal(new Uri(endpoint.Address, "/health/live"), handler.Address);
        Assert.Null(handler.Authorization);
        Assert.Equal(endpoint, handler.EndpointOption);
    }

    [Fact]
    public async Task VerifyHealthUsesReceiverDnsSeparateFromOwnedServiceAddress()
    {
        var endpoint = Endpoint() with
        {
            ReceiverConfigureEndpoint =
                new Uri("https://runtime-receiver.example.test:8443/runtime/v1/configure")
        };
        using var handler = new HealthHandler("{\"status\":\"live\"}");
        using var client = new HttpClient(handler);

        await RuntimeSandboxHttpTransport.VerifyHealthAsync(client, endpoint, CancellationToken.None);

        Assert.Equal(new Uri(endpoint.ReceiverConfigureEndpoint!, "/health/live"), handler.Address);
    }

    [Fact]
    public async Task VerifyHealthDeadlineCoversResponseBodyReads()
    {
        using var handler = new BlockingHealthHandler();
        using var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };

        var failure = await Assert.ThrowsAsync<RuntimeAuthorizationException>(() =>
            RuntimeSandboxHttpTransport.VerifyHealthAsync(
                client, Endpoint(), TimeSpan.FromMilliseconds(100), CancellationToken.None));

        Assert.Equal("runtime_sandbox_health_unavailable", failure.Code);
        Assert.True(handler.Stream.ReadStarted.Task.IsCompleted);
    }

    [Fact]
    public void CreatedHandlerDoesNotReuseConnectionsAcrossPodVerifications()
    {
        var directory = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", ".test-certificates", Guid.NewGuid().ToString("N")));
        Directory.CreateDirectory(directory);
        var caFile = Path.Combine(directory, "ca.crt");
        try
        {
            File.WriteAllText(caFile, "test certificate authority");
            using var handler = RuntimeSandboxHttpTransport.CreateHandler(caFile);

            Assert.Equal(TimeSpan.Zero, handler.PooledConnectionLifetime);
            Assert.False(handler.AllowAutoRedirect);
            Assert.False(handler.UseProxy);
            Assert.NotNull(handler.ConnectCallback);
            Assert.NotNull(handler.SslOptions.RemoteCertificateValidationCallback);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable, true, "application/json", "{\"status\":\"live\"}")]
    [InlineData(HttpStatusCode.OK, false, "application/json", "{\"status\":\"live\"}")]
    [InlineData(HttpStatusCode.OK, true, "text/plain", "{\"status\":\"live\"}")]
    [InlineData(HttpStatusCode.OK, true, "application/json", "{\"status\":\"starting\"}")]
    [InlineData(HttpStatusCode.OK, true, "application/json", "not-json")]
    public async Task VerifyHealthRejectsUntrustedResponses(
        HttpStatusCode statusCode, bool noStore, string mediaType, string body)
    {
        using var client = new HttpClient(new HealthHandler(body, statusCode, noStore, mediaType));

        var failure = await Assert.ThrowsAsync<RuntimeAuthorizationException>(() =>
            RuntimeSandboxHttpTransport.VerifyHealthAsync(client, Endpoint(), CancellationToken.None));

        Assert.Equal("runtime_sandbox_health_unavailable", failure.Code);
    }

    [Fact]
    public async Task VerifyHealthRejectsResponsesLargerThanTheBound()
    {
        using var client = new HttpClient(new HealthHandler(new string('x', 4097)));

        var failure = await Assert.ThrowsAsync<RuntimeAuthorizationException>(() =>
            RuntimeSandboxHttpTransport.VerifyHealthAsync(client, Endpoint(), CancellationToken.None));

        Assert.Equal("runtime_sandbox_health_unavailable", failure.Code);
    }

    private static SandboxRuntimeHttpsEndpoint Endpoint()
    {
        var address = new Uri("https://runtime.svc.cluster.local:8443/");
        return new(address, "10.2.3.4", "runtime-pod-uid", "runtime-service-uid")
        {
            ReceiverConfigureEndpoint = new Uri(address, "runtime/v1/configure")
        };
    }

    private sealed class HealthHandler(
        string body,
        HttpStatusCode statusCode = HttpStatusCode.OK,
        bool noStore = true,
        string mediaType = "application/json") : HttpMessageHandler
    {
        public HttpMethod? Method { get; private set; }
        public Uri? Address { get; private set; }
        public string? Authorization { get; private set; }
        public SandboxRuntimeHttpsEndpoint? EndpointOption { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Method = request.Method;
            Address = request.RequestUri;
            Authorization = request.Headers.Authorization?.ToString();
            request.Options.TryGetValue(
                new HttpRequestOptionsKey<SandboxRuntimeHttpsEndpoint>("Agentweaver.SandboxRuntimeEndpoint"),
                out var endpointOption);
            EndpointOption = endpointOption;

            var content = new StringContent(body, Encoding.UTF8, mediaType);
            var response = new HttpResponseMessage(statusCode)
            {
                RequestMessage = request,
                Content = content
            };
            if (noStore)
                response.Headers.CacheControl = new CacheControlHeaderValue { NoStore = true };
            return Task.FromResult(response);
        }
    }

    private sealed class BlockingHealthHandler : HttpMessageHandler
    {
        public BlockingReadStream Stream { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                RequestMessage = request,
                Content = new StreamContent(Stream)
            };
            response.Headers.CacheControl = new CacheControlHeaderValue { NoStore = true };
            response.Content.Headers.ContentType = new("application/json");
            return Task.FromResult(response);
        }
    }

    private sealed class BlockingReadStream : Stream
    {
        public TaskCompletionSource ReadStarted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override async ValueTask<int> ReadAsync(
            Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            ReadStarted.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return 0;
        }

        public override int Read(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException();
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException();
    }

    [Fact]
    public void HostRouteRejectsMissingOrZeroModeAndNeverDefaultsToDirect()
    {
        var jsonOptions = new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)
        {
            Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter(System.Text.Json.JsonNamingPolicy.CamelCase) }
        };

        Assert.Throws<System.Text.Json.JsonException>(() =>
            System.Text.Json.JsonSerializer.Deserialize<RuntimeHostRoute>("{\"contractVersion\":1}", jsonOptions));

        var unknownJson = System.Text.Json.JsonSerializer.Deserialize<RuntimeHostRoute>(
            "{\"contractVersion\":1,\"mode\":\"unknown\"}", jsonOptions);
        Assert.NotNull(unknownJson);
        var unknownFailure = Assert.Throws<RuntimeAuthorizationException>(() => unknownJson!.Validate());
        Assert.Equal("runtime_host_route_invalid", unknownFailure.Code);

        var defaultFailure = Assert.Throws<RuntimeAuthorizationException>(() =>
            new RuntimeHostRoute(1, default).Validate());
        Assert.Equal("runtime_host_route_invalid", defaultFailure.Code);
    }

    [Fact]
    public async Task PinnedHandlerRoutesOverlappingRequestsToSeparateTlsListenersSharingOneHostname()
    {
        const string host = "agenthost-runtime.agentweaver.svc.cluster.local";
        var configureUrl = new Uri($"https://{host}:8443/runtime/v1/configure");
        var endpointA = new SandboxRuntimeHttpsEndpoint(
            new Uri($"https://sandbox-a.agentweaver.svc.cluster.local:8443/"),
            "10.2.3.4", "pod-uid-a", "svc-uid-a")
        {
            ReceiverConfigureEndpoint = configureUrl
        };
        var endpointB = new SandboxRuntimeHttpsEndpoint(
            new Uri($"https://sandbox-b.agentweaver.svc.cluster.local:8443/"),
            "10.2.3.5", "pod-uid-b", "svc-uid-b")
        {
            ReceiverConfigureEndpoint = configureUrl
        };

        using var rootKey = RSA.Create(2048);
        using var serverKey = RSA.Create(2048);
        using var clientKey = RSA.Create(2048);
        using var root = CreateCertificateAuthority(rootKey, "CN=agenthost-test-ca");
        using var serverCert = CreateLeafCertificate(root, serverKey, host, "1.3.6.1.5.5.7.3.1");
        using var clientCert = CreateLeafCertificate(root, clientKey, "orchestrator-client", "1.3.6.1.5.5.7.3.2");

        var directory = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", ".test-certificates", Guid.NewGuid().ToString("N")));
        Directory.CreateDirectory(directory);
        var caFile = Path.Combine(directory, "ca.crt");
        File.WriteAllText(caFile, root.ExportCertificatePem());

        try
        {
            await using var listenerA = new TlsTestListener(serverCert, "listener-a", requireClientCert: true);
            await using var listenerB = new TlsTestListener(serverCert, "listener-b", requireClientCert: true);
            listenerA.Start();
            listenerB.Start();

            using var handler = RuntimeSandboxHttpTransport.CreatePinnedHandler(
                caFile,
                clientCert,
                ep => ep.PodAddress switch
                {
                    "10.2.3.4" => new IPEndPoint(IPAddress.Loopback, listenerA.Port),
                    "10.2.3.5" => new IPEndPoint(IPAddress.Loopback, listenerB.Port),
                    _ => throw new InvalidOperationException($"Unexpected PodAddress {ep.PodAddress}")
                });
            using var client = new HttpClient(handler);

            var targetUri = new Uri($"https://{host}:8443/runtime/v1/a2a/message:send");
            using var reqA1 = new HttpRequestMessage(HttpMethod.Post, targetUri);
            RuntimeSandboxHttpTransport.SetPinnedEndpoint(reqA1, endpointA);
            using var reqB1 = new HttpRequestMessage(HttpMethod.Post, targetUri);
            RuntimeSandboxHttpTransport.SetPinnedEndpoint(reqB1, endpointB);

            var taskA1 = client.SendAsync(reqA1);
            var taskB1 = client.SendAsync(reqB1);
            var responses = await Task.WhenAll(taskA1, taskB1);
            using var respA1 = responses[0];
            using var respB1 = responses[1];

            Assert.Equal("listener-a", await respA1.Content.ReadAsStringAsync());
            Assert.Equal("listener-b", await respB1.Content.ReadAsStringAsync());

            // A subsequent request to A after B completes must not reuse B's connection.
            using var reqA2 = new HttpRequestMessage(HttpMethod.Post, targetUri);
            RuntimeSandboxHttpTransport.SetPinnedEndpoint(reqA2, endpointA);
            using var respA2 = await client.SendAsync(reqA2);
            Assert.Equal("listener-a", await respA2.Content.ReadAsStringAsync());

            Assert.Equal(2, listenerA.RequestCount);
            Assert.Equal(1, listenerB.RequestCount);
            Assert.All(listenerA.ObservedHosts, h => Assert.Equal(host, h));
            Assert.All(listenerB.ObservedHosts, h => Assert.Equal(host, h));
            Assert.True(listenerA.SawClientCertificate);
            Assert.True(listenerB.SawClientCertificate);

            // Missing target reaches neither listener.
            using var missingTargetReq = new HttpRequestMessage(HttpMethod.Get, targetUri);
            var missingFailure = await Assert.ThrowsAsync<HttpRequestException>(() =>
                client.SendAsync(missingTargetReq));
            var authFailure = Assert.IsType<RuntimeAuthorizationException>(missingFailure.InnerException);
            Assert.Equal("runtime_sandbox_endpoint_required", authFailure.Code);
            Assert.Equal(2, listenerA.RequestCount);
            Assert.Equal(1, listenerB.RequestCount);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task PinnedHandlerRejectsUntrustedTlsWrongHostnameAndRedirects()
    {
        const string host = "agenthost-runtime.agentweaver.svc.cluster.local";
        var configureUrl = new Uri($"https://{host}:8443/runtime/v1/configure");
        var endpoint = new SandboxRuntimeHttpsEndpoint(
            new Uri("https://sandbox-a.agentweaver.svc.cluster.local:8443/"),
            "10.2.3.4", "pod-uid-a", "svc-uid-a")
        {
            ReceiverConfigureEndpoint = configureUrl
        };

        using var rootKey = RSA.Create(2048);
        using var untrustedKey = RSA.Create(2048);
        using var serverKey = RSA.Create(2048);
        using var root = CreateCertificateAuthority(rootKey, "CN=agenthost-test-ca");
        using var untrustedRoot = CreateCertificateAuthority(untrustedKey, "CN=untrusted-ca");
        using var validServerCert = CreateLeafCertificate(root, serverKey, host, "1.3.6.1.5.5.7.3.1");
        using var untrustedServerCert = CreateLeafCertificate(untrustedRoot, serverKey, host, "1.3.6.1.5.5.7.3.1");
        using var wrongHostCert = CreateLeafCertificate(root, serverKey, "wrong.agentweaver.svc.cluster.local", "1.3.6.1.5.5.7.3.1");

        var directory = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", ".test-certificates", Guid.NewGuid().ToString("N")));
        Directory.CreateDirectory(directory);
        var caFile = Path.Combine(directory, "ca.crt");
        File.WriteAllText(caFile, root.ExportCertificatePem());

        try
        {
            // 1. Untrusted CA fails.
            await using (var untrustedListener = new TlsTestListener(untrustedServerCert, "bad-ca"))
            {
                untrustedListener.Start();
                using var handler = RuntimeSandboxHttpTransport.CreatePinnedHandler(
                    caFile, resolveTestTarget: _ => new IPEndPoint(IPAddress.Loopback, untrustedListener.Port));
                using var client = new HttpClient(handler);
                using var req = new HttpRequestMessage(HttpMethod.Get, $"https://{host}:8443/runtime/v1/readiness");
                RuntimeSandboxHttpTransport.SetPinnedEndpoint(req, endpoint);
                await Assert.ThrowsAsync<HttpRequestException>(() => client.SendAsync(req));
            }

            // 2. Wrong hostname fails.
            await using (var wrongHostListener = new TlsTestListener(wrongHostCert, "wrong-host"))
            {
                wrongHostListener.Start();
                using var handler = RuntimeSandboxHttpTransport.CreatePinnedHandler(
                    caFile, resolveTestTarget: _ => new IPEndPoint(IPAddress.Loopback, wrongHostListener.Port));
                using var client = new HttpClient(handler);
                using var req = new HttpRequestMessage(HttpMethod.Get, $"https://{host}:8443/runtime/v1/readiness");
                RuntimeSandboxHttpTransport.SetPinnedEndpoint(req, endpoint);
                await Assert.ThrowsAsync<HttpRequestException>(() => client.SendAsync(req));
            }

            // 3. Redirect is not followed (AllowAutoRedirect = false).
            await using (var redirectListener = new TlsTestListener(
                validServerCert, "redirect", statusLine: "302 Found", extraHeaders: "Location: https://evil.example/\r\n"))
            {
                redirectListener.Start();
                using var handler = RuntimeSandboxHttpTransport.CreatePinnedHandler(
                    caFile, resolveTestTarget: _ => new IPEndPoint(IPAddress.Loopback, redirectListener.Port));
                using var client = new HttpClient(handler);
                using var req = new HttpRequestMessage(HttpMethod.Get, $"https://{host}:8443/runtime/v1/readiness");
                RuntimeSandboxHttpTransport.SetPinnedEndpoint(req, endpoint);
                using var resp = await client.SendAsync(req);
                Assert.Equal(HttpStatusCode.Found, resp.StatusCode);
            }
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static X509Certificate2 CreateCertificateAuthority(RSA key, string subject)
    {
        var request = new CertificateRequest(subject, key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddHours(-1), DateTimeOffset.UtcNow.AddDays(1));
    }

    private static X509Certificate2 CreateLeafCertificate(
        X509Certificate2 root, RSA key, string dnsName, string ekuOid)
    {
        var request = new CertificateRequest($"CN={dnsName}", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName(dnsName);
        request.CertificateExtensions.Add(san.Build());
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new(ekuOid) }, true));
        using var cert = request.Create(
            root, DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddHours(1),
            RandomNumberGenerator.GetBytes(16));
        using var withKey = cert.CopyWithPrivateKey(key);
        return X509CertificateLoader.LoadPkcs12(
            withKey.Export(X509ContentType.Pkcs12), null, X509KeyStorageFlags.Exportable);
    }

    private sealed class TlsTestListener(
        X509Certificate2 serverCertificate,
        string responseBody,
        bool requireClientCert = false,
        string statusLine = "200 OK",
        string extraHeaders = "") : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _cts = new();
        private Task _acceptLoop = Task.CompletedTask;
        private int _requestCount;
        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;
        public int RequestCount => Volatile.Read(ref _requestCount);
        public List<string> ObservedHosts { get; } = [];
        public bool SawClientCertificate { get; private set; }

        public void Start()
        {
            _listener.Start();
            _acceptLoop = Task.Run(AcceptAsync);
        }

        private async Task AcceptAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await _listener.AcceptTcpClientAsync(_cts.Token).ConfigureAwait(false);
                }
                catch
                {
                    break;
                }
                _ = Task.Run(() => HandleClientAsync(client));
            }
        }

        private async Task HandleClientAsync(TcpClient client)
        {
            using var _ = client;
            await using var ssl = new SslStream(
                client.GetStream(),
                leaveInnerStreamOpen: false,
                userCertificateValidationCallback: (_, cert, _, _) => !requireClientCert || cert is not null);
            try
            {
                await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                {
                    ServerCertificate = serverCertificate,
                    ClientCertificateRequired = requireClientCert,
                    CertificateRevocationCheckMode = X509RevocationMode.NoCheck
                }, _cts.Token).ConfigureAwait(false);
                if (ssl.RemoteCertificate is not null)
                    SawClientCertificate = true;
                lock (ObservedHosts)
                    ObservedHosts.Add(ssl.TargetHostName);

                var buffer = new byte[4096];
                var read = await ssl.ReadAsync(buffer, _cts.Token).ConfigureAwait(false);
                if (read > 0)
                    Interlocked.Increment(ref _requestCount);

                var bodyBytes = Encoding.UTF8.GetBytes(responseBody);
                var header = $"HTTP/1.1 {statusLine}\r\n" +
                    $"Content-Length: {bodyBytes.Length}\r\n" +
                    "Cache-Control: no-store\r\n" +
                    "Connection: close\r\n" +
                    extraHeaders +
                    "\r\n";
                await ssl.WriteAsync(Encoding.ASCII.GetBytes(header), _cts.Token).ConfigureAwait(false);
                await ssl.WriteAsync(bodyBytes, _cts.Token).ConfigureAwait(false);
                await ssl.FlushAsync(_cts.Token).ConfigureAwait(false);
            }
            catch
            {
                // Expected on rejected TLS handshakes.
            }
        }

        public async ValueTask DisposeAsync()
        {
            _cts.Cancel();
            _listener.Stop();
            try { await _acceptLoop.ConfigureAwait(false); } catch { }
            _cts.Dispose();
        }
    }
}
