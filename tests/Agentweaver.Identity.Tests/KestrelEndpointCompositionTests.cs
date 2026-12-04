using System.Formats.Asn1;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Agentweaver.Identity;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Agentweaver.Identity.Tests;

public sealed class KestrelEndpointCompositionTests
{
    private const string ServerAuthOid = "1.3.6.1.5.5.7.3.1";
    private const string ClientAuthOid = "1.3.6.1.5.5.7.3.2";

    [Fact]
    public async Task InstallerShapedWildcardMainListenerCoexistsWithPrivateMtlsAndLoopbackCrl()
    {
        using var fixture = new ListenerFixture();
        var mainPort = GetFreeTcpPort();
        var mtlsPort = GetFreeTcpPort();
        var crlPort = GetFreeTcpPort();
        fixture.CreateCrlAndMtlsCerts(crlPort);

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = [] });
        builder.Configuration.Sources.Clear();
        builder.Configuration.AddInMemoryCollection(fixture.CreateSettings(mainPort, mtlsPort, crlPort));
        builder.Services.AddSingleton(TimeProvider.System);

        Assert.True(IssueSyncServiceTransport.AddChannel(
            builder, "ProviderHostRequest", "Test:ProviderHostRequest", "Environment", "Projects",
            listener: true, backendCaFile: fixture.CaPath, allowWildcardBind: true));
        var loopbackCrl = LoopbackCrlEndpoint.AddLoopbackCrl(builder);
        Assert.NotNull(loopbackCrl);

        Assert.True(KestrelEndpointComposition.AddHostingUrlFallback(
            builder, ["ProviderHostRequest"], hasLoopbackListener: true));
        Assert.Equal($"https://+:{mainPort}", builder.Configuration["Kestrel:Endpoints:MainHttps:Url"]);

        await using var app = builder.Build();
        app.MapGet("/health/live", () => Results.Ok(new { status = "live" }));
        app.MapGet("/internal/mtls", (HttpContext context) =>
        {
            IssueSyncServiceTransport.RequirePeer(context, "ProviderHostRequest");
            return Results.Ok(new { status = "mtls" });
        });
        app.MapLoopbackCrl(loopbackCrl);

        await app.StartAsync();
        try
        {
            var nonLoopbackIp = GetNonLoopbackLocalAddress();
            var nonLoopbackHost = nonLoopbackIp.AddressFamily == AddressFamily.InterNetworkV6
                ? $"[{nonLoopbackIp}]"
                : nonLoopbackIp.ToString();

            var addresses = app.Services.GetRequiredService<IServer>().Features
                .Get<IServerAddressesFeature>()!.Addresses;
            Assert.Contains(addresses, address =>
                address.EndsWith($":{mainPort}", StringComparison.Ordinal) &&
                !address.Contains("127.0.0.1", StringComparison.Ordinal));

            X509Certificate2? presentedMainCert = null;
            using (var mainHandler = new HttpClientHandler
                   {
                       ServerCertificateCustomValidationCallback = (_, cert, _, _) =>
                       {
                           presentedMainCert = cert is null ? null : new X509Certificate2(cert);
                           return true;
                       },
                   })
            using (var mainClient = new HttpClient(mainHandler))
            {
                var healthResponse = await mainClient.GetAsync($"https://{nonLoopbackHost}:{mainPort}/health/live");
                Assert.Equal(HttpStatusCode.OK, healthResponse.StatusCode);
                Assert.NotNull(presentedMainCert);
                Assert.Equal(fixture.MainCertPin, Sha256Hex(presentedMainCert!));
                presentedMainCert.Dispose();

                var crlOnMain = await mainClient.GetAsync($"https://{nonLoopbackHost}:{mainPort}{LoopbackCrlEndpoint.RoutePath}");
                Assert.Equal(HttpStatusCode.NotFound, crlOnMain.StatusCode);
            }

            using (var noCertHandler = new HttpClientHandler
                   {
                       ServerCertificateCustomValidationCallback = (_, _, _, _) => true,
                   })
            using (var noCertClient = new HttpClient(noCertHandler))
            {
                await Assert.ThrowsAnyAsync<HttpRequestException>(() =>
                    noCertClient.GetAsync($"https://127.0.0.1:{mtlsPort}/internal/mtls"));
            }

            using (var wrongPinHandler = new HttpClientHandler
                   {
                       ServerCertificateCustomValidationCallback = (_, _, _, _) => true,
                   })
            {
                wrongPinHandler.ClientCertificates.Add(fixture.WrongPinClientCert);
                using var wrongPinClient = new HttpClient(wrongPinHandler);
                await Assert.ThrowsAnyAsync<HttpRequestException>(() =>
                    wrongPinClient.GetAsync($"https://127.0.0.1:{mtlsPort}/internal/mtls"));
            }

            using (var mtlsHandler = new HttpClientHandler
                   {
                       ServerCertificateCustomValidationCallback = (_, cert, _, _) =>
                           cert is not null && string.Equals(Sha256Hex(cert), fixture.MtlsServerPin, StringComparison.OrdinalIgnoreCase),
                   })
            {
                mtlsHandler.ClientCertificates.Add(fixture.MtlsClientCert);
                using var mtlsClient = new HttpClient(mtlsHandler);
                var mtlsResponse = await mtlsClient.GetAsync($"https://127.0.0.1:{mtlsPort}/internal/mtls");
                Assert.Equal(HttpStatusCode.OK, mtlsResponse.StatusCode);
            }

            using var crlClient = new HttpClient();
            var crlResponse = await crlClient.GetAsync($"http://127.0.0.1:{crlPort}{LoopbackCrlEndpoint.RoutePath}");
            Assert.Equal(HttpStatusCode.OK, crlResponse.StatusCode);
            Assert.Equal("application/pkix-crl", crlResponse.Content.Headers.ContentType?.MediaType);
            Assert.Equal(fixture.CrlBytes, await crlResponse.Content.ReadAsByteArrayAsync());

            await Assert.ThrowsAnyAsync<HttpRequestException>(() =>
                crlClient.GetAsync($"http://{nonLoopbackHost}:{crlPort}{LoopbackCrlEndpoint.RoutePath}"));
        }
        finally
        {
            await app.StopAsync();
        }
    }

    [Fact]
    public async Task LoopbackCrlOnlyPromotesMainHttpsWildcardListener()
    {
        using var fixture = new ListenerFixture();
        var mainPort = GetFreeTcpPort();
        var crlPort = GetFreeTcpPort();
        fixture.CreateCrlAndMtlsCerts(crlPort);

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = [] });
        builder.Configuration.Sources.Clear();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            [WebHostDefaults.ServerUrlsKey] = $"https://+:{mainPort}",
            ["Kestrel:Certificates:Default:Path"] = fixture.MainCertPath,
            ["Kestrel:Certificates:Default:KeyPath"] = fixture.MainKeyPath,
            ["ServiceBackendCrl:LoopbackPort"] = crlPort.ToString(),
            ["ServiceBackendCrl:FilePath"] = fixture.CrlPath,
        });

        var loopbackCrl = LoopbackCrlEndpoint.AddLoopbackCrl(builder);
        Assert.NotNull(loopbackCrl);
        Assert.True(KestrelEndpointComposition.AddHostingUrlFallback(builder, [], hasLoopbackListener: true));

        await using var app = builder.Build();
        app.MapGet("/health/live", () => Results.Ok(new { status = "live" }));
        app.MapLoopbackCrl(loopbackCrl);

        await app.StartAsync();
        try
        {
            using var handler = new HttpClientHandler
            {
                ServerCertificateCustomValidationCallback = (_, cert, _, _) =>
                    cert is not null && string.Equals(Sha256Hex(cert), fixture.MainCertPin, StringComparison.OrdinalIgnoreCase),
            };
            using var client = new HttpClient(handler);
            var healthResponse = await client.GetAsync($"https://127.0.0.1:{mainPort}/health/live");
            Assert.Equal(HttpStatusCode.OK, healthResponse.StatusCode);

            var crlResponse = await client.GetAsync($"http://127.0.0.1:{crlPort}{LoopbackCrlEndpoint.RoutePath}");
            Assert.Equal(HttpStatusCode.OK, crlResponse.StatusCode);
        }
        finally
        {
            await app.StopAsync();
        }
    }

    [Fact]
    public async Task ExplicitMainEndpointTakesPriorityOverHostingUrl()
    {
        using var fixture = new ListenerFixture();
        var ignoredUrlsPort = GetFreeTcpPort();
        var explicitPort = GetFreeTcpPort();
        var mtlsPort = GetFreeTcpPort();
        var crlPort = GetFreeTcpPort();
        fixture.CreateCrlAndMtlsCerts(crlPort);

        var settings = fixture.CreateSettings(ignoredUrlsPort, mtlsPort, crlPort);
        settings["Kestrel:Endpoints:Https:Url"] = $"https://+:{explicitPort}";

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = [] });
        builder.Configuration.Sources.Clear();
        builder.Configuration.AddInMemoryCollection(settings);
        builder.Services.AddSingleton(TimeProvider.System);

        Assert.True(IssueSyncServiceTransport.AddChannel(
            builder, "ProviderHostRequest", "Test:ProviderHostRequest", "Environment", "Projects",
            listener: true, backendCaFile: fixture.CaPath, allowWildcardBind: true));
        var loopbackCrl = LoopbackCrlEndpoint.AddLoopbackCrl(builder);

        Assert.False(KestrelEndpointComposition.AddHostingUrlFallback(
            builder, ["ProviderHostRequest"], hasLoopbackListener: loopbackCrl is not null));
        Assert.Null(builder.Configuration["Kestrel:Endpoints:MainHttps:Url"]);

        await using var app = builder.Build();
        app.MapGet("/health/live", () => Results.Ok(new { status = "live" }));
        app.MapLoopbackCrl(loopbackCrl);

        await app.StartAsync();
        try
        {
            using var handler = new HttpClientHandler
            {
                ServerCertificateCustomValidationCallback = (_, _, _, _) => true,
            };
            using var client = new HttpClient(handler);
            var explicitResponse = await client.GetAsync($"https://127.0.0.1:{explicitPort}/health/live");
            Assert.Equal(HttpStatusCode.OK, explicitResponse.StatusCode);

            await Assert.ThrowsAnyAsync<HttpRequestException>(() =>
                client.GetAsync($"https://127.0.0.1:{ignoredUrlsPort}/health/live"));
        }
        finally
        {
            await app.StopAsync();
        }
    }

    [Theory]
    [InlineData("provider-collision")]
    [InlineData("loopback-collision")]
    public void RejectsSamePortConflictWithProviderOrLoopbackListener(string scenario)
    {
        using var fixture = new ListenerFixture();
        var mtlsPort = GetFreeTcpPort();
        var crlPort = GetFreeTcpPort();
        fixture.CreateCrlAndMtlsCerts(crlPort);
        var collidingPort = scenario == "provider-collision" ? mtlsPort : crlPort;

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = [] });
        builder.Configuration.Sources.Clear();
        builder.Configuration.AddInMemoryCollection(fixture.CreateSettings(collidingPort, mtlsPort, crlPort));

        Assert.True(IssueSyncServiceTransport.AddChannel(
            builder, "ProviderHostRequest", "Test:ProviderHostRequest", "Environment", "Projects",
            listener: true, backendCaFile: fixture.CaPath, allowWildcardBind: true));

        Assert.Throws<InvalidOperationException>(() =>
            KestrelEndpointComposition.AddHostingUrlFallback(
                builder, ["ProviderHostRequest"], hasLoopbackListener: true));
    }

    [Theory]
    [InlineData("no-hiding-listeners", "https://+:8443", null)]
    [InlineData("prefer-hosting-urls", "https://+:8443", "true")]
    [InlineData("multi-url", "https://+:8443;http://+:8080", null)]
    [InlineData("non-https", "http://+:8080", null)]
    [InlineData("dot-path-base", "https://+:8443/.", null)]
    [InlineData("subpath-base", "https://+:8443/sub", null)]
    public void LeavesUnregisteredOrOverriddenHostingUrlsAlone(
        string scenario,
        string urls,
        string? preferHostingUrls)
    {
        var hasHidingListener = scenario != "no-hiding-listeners";
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = [] });
        builder.Configuration.Sources.Clear();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            [WebHostDefaults.ServerUrlsKey] = urls,
            [WebHostDefaults.PreferHostingUrlsKey] = preferHostingUrls,
        });

        var promoted = KestrelEndpointComposition.AddHostingUrlFallback(
            builder,
            hasHidingListener ? ["ProviderHostRequest"] : [],
            hasLoopbackListener: false);

        Assert.False(promoted);
        Assert.Null(builder.Configuration["Kestrel:Endpoints:MainHttps:Url"]);
    }

    [Theory]
    [InlineData("RemoteMcpCredentialUse")]
    [InlineData("IssueSyncIdentity")]
    public void LeavesUnrelatedNamedChannelsAlone(string unrelatedChannel)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = [] });
        builder.Configuration.Sources.Clear();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            [WebHostDefaults.ServerUrlsKey] = "https://+:8443",
            ["Kestrel:Endpoints:ProviderHostRequest:Url"] = "https://+:8444",
            [$"Kestrel:Endpoints:{unrelatedChannel}:Url"] = "https://+:8446",
        });

        var promoted = KestrelEndpointComposition.AddHostingUrlFallback(
            builder,
            ["ProviderHostRequest"],
            hasLoopbackListener: true);

        Assert.False(promoted);
        Assert.Null(builder.Configuration["Kestrel:Endpoints:MainHttps:Url"]);
    }

    private static IPAddress GetNonLoopbackLocalAddress()
    {
        var candidates = NetworkInterface.GetAllNetworkInterfaces()
            .Where(nic => nic.OperationalStatus == OperationalStatus.Up &&
                          nic.NetworkInterfaceType != NetworkInterfaceType.Loopback)
            .SelectMany(nic => nic.GetIPProperties().UnicastAddresses)
            .Select(info => info.Address)
            .Where(ip => !IPAddress.IsLoopback(ip) &&
                         (ip.AddressFamily == AddressFamily.InterNetwork ||
                          (ip.AddressFamily == AddressFamily.InterNetworkV6 && !ip.IsIPv6LinkLocal)))
            .ToArray();

        return candidates.FirstOrDefault(ip => ip.AddressFamily == AddressFamily.InterNetwork)
            ?? candidates.FirstOrDefault()
            ?? throw new InvalidOperationException("No non-loopback local unicast address is available.");
    }

    private static int GetFreeTcpPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static string Sha256Hex(X509Certificate certificate) =>
        Convert.ToHexString(SHA256.HashData(certificate.GetRawCertData()));

    private sealed class ListenerFixture : IDisposable
    {
        private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("aw-kestrel-main-");
        private readonly RSA _caKey = RSA.Create(2048);
        private readonly X509Certificate2 _caCert;
        private readonly X509Certificate2 _mainCert;
        private X509Certificate2? _mtlsServerCert;

        public ListenerFixture()
        {
            _caCert = CreateCa(_caKey, $"Agentweaver Main Listener CA {Guid.NewGuid():N}");
            CaPath = Path.Combine(_dir.FullName, "ca.crt");
            File.WriteAllText(CaPath, _caCert.ExportCertificatePem());

            _mainCert = CreateLeaf(_caCert, "environment.agentweaver.svc.cluster.local", crlUri: null);
            MainCertPath = Path.Combine(_dir.FullName, "main.crt");
            MainKeyPath = Path.Combine(_dir.FullName, "main.key");
            WritePem(_mainCert, MainCertPath, MainKeyPath);
            MainCertPin = Sha256Hex(_mainCert);

            MtlsServerPath = Path.Combine(_dir.FullName, "mtls-server.crt");
            MtlsServerKeyPath = Path.Combine(_dir.FullName, "mtls-server.key");
            CrlPath = Path.Combine(_dir.FullName, "ca.crl");
        }

        public string CaPath { get; }
        public string MainCertPath { get; }
        public string MainKeyPath { get; }
        public string MainCertPin { get; }
        public string MtlsServerPath { get; }
        public string MtlsServerKeyPath { get; }
        public string MtlsServerPin { get; private set; } = "";
        public X509Certificate2 MtlsClientCert { get; private set; } = null!;
        public string MtlsClientPin { get; private set; } = "";
        public X509Certificate2 WrongPinClientCert { get; private set; } = null!;
        public string CrlPath { get; }
        public byte[] CrlBytes { get; private set; } = [];

        public void CreateCrlAndMtlsCerts(int crlPort)
        {
            CrlBytes = BuildCrl(_caCert);
            File.WriteAllBytes(CrlPath, CrlBytes);

            var crlUri = new Uri($"http://127.0.0.1:{crlPort}{LoopbackCrlEndpoint.RoutePath}");
            _mtlsServerCert = CreateLeaf(_caCert, "127.0.0.1", crlUri);
            WritePem(_mtlsServerCert, MtlsServerPath, MtlsServerKeyPath);
            MtlsServerPin = Sha256Hex(_mtlsServerCert);

            MtlsClientCert = CreateLeaf(_caCert, "127.0.0.1", crlUri);
            MtlsClientPin = Sha256Hex(MtlsClientCert);
            WrongPinClientCert = CreateLeaf(_caCert, "127.0.0.1", crlUri);
        }

        public Dictionary<string, string?> CreateSettings(int mainPort, int mtlsPort, int crlPort) => new()
        {
            [WebHostDefaults.ServerUrlsKey] = $"https://+:{mainPort}",
            ["Kestrel:Certificates:Default:Path"] = MainCertPath,
            ["Kestrel:Certificates:Default:KeyPath"] = MainKeyPath,
            ["Kestrel:Endpoints:ProviderHostRequest:Url"] = $"https://+:{mtlsPort}",
            ["Test:ProviderHostRequest:LocalServiceName"] = "Environment",
            ["Test:ProviderHostRequest:PeerServiceName"] = "Projects",
            ["Test:ProviderHostRequest:LocalServicePrincipalId"] = Guid.NewGuid().ToString("D"),
            ["Test:ProviderHostRequest:PeerServicePrincipalId"] = Guid.NewGuid().ToString("D"),
            ["Test:ProviderHostRequest:LocalCertificatePemPath"] = MtlsServerPath,
            ["Test:ProviderHostRequest:LocalPrivateKeyPemPath"] = MtlsServerKeyPath,
            ["Test:ProviderHostRequest:LocalCertificateSha256"] = MtlsServerPin,
            ["Test:ProviderHostRequest:PeerCertificateSha256Pins:0"] = MtlsClientPin,
            ["Test:ProviderHostRequest:PeerOwnerAddress"] = "https://projects-config.internal/",
            ["Test:ProviderHostRequest:ListenerPort"] = mtlsPort.ToString(),
            ["ServiceBackendCrl:LoopbackPort"] = crlPort.ToString(),
            ["ServiceBackendCrl:FilePath"] = CrlPath,
        };

        public void Dispose()
        {
            WrongPinClientCert?.Dispose();
            MtlsClientCert?.Dispose();
            _mtlsServerCert?.Dispose();
            _mainCert.Dispose();
            _caCert.Dispose();
            _caKey.Dispose();
            _dir.Delete(recursive: true);
        }

        private static X509Certificate2 CreateCa(RSA key, string commonName)
        {
            var request = new CertificateRequest($"CN={commonName}", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
            request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
            request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
            return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
        }

        private static X509Certificate2 CreateLeaf(X509Certificate2 issuer, string dnsOrIp, Uri? crlUri)
        {
            using var key = RSA.Create(2048);
            var request = new CertificateRequest($"CN={dnsOrIp}", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
            request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, true));
            request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid(ServerAuthOid), new Oid(ClientAuthOid)], true));
            var san = new SubjectAlternativeNameBuilder();
            if (IPAddress.TryParse(dnsOrIp, out var ip))
                san.AddIpAddress(ip);
            else
                san.AddDnsName(dnsOrIp);
            request.CertificateExtensions.Add(san.Build());
            if (crlUri is not null)
                request.CertificateExtensions.Add(CertificateRevocationListBuilder.BuildCrlDistributionPointExtension([crlUri.AbsoluteUri]));

            var serial = new byte[16];
            RandomNumberGenerator.Fill(serial);
            serial[0] &= 0x7F;
            using var signed = request.Create(issuer, DateTimeOffset.UtcNow.AddHours(-1), DateTimeOffset.UtcNow.AddDays(7), serial);
            var withKey = signed.CopyWithPrivateKey(key);
            var pfx = withKey.Export(X509ContentType.Pkcs12);
            return X509CertificateLoader.LoadPkcs12(pfx, null, X509KeyStorageFlags.Exportable);
        }

        private static byte[] BuildCrl(X509Certificate2 caCert)
        {
            var builder = new CertificateRevocationListBuilder();
            return builder.Build(
                caCert,
                BigIntegerOne(),
                DateTimeOffset.UtcNow.AddDays(7),
                HashAlgorithmName.SHA256,
                RSASignaturePadding.Pkcs1);
        }

        private static System.Numerics.BigInteger BigIntegerOne() => System.Numerics.BigInteger.One;

        private static void WritePem(X509Certificate2 cert, string certPath, string keyPath)
        {
            File.WriteAllText(certPath, cert.ExportCertificatePem());
            using var key = cert.GetRSAPrivateKey()!;
            File.WriteAllText(keyPath, key.ExportPkcs8PrivateKeyPem());
        }
    }
}
