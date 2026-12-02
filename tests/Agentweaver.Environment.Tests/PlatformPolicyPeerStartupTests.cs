using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Formats.Asn1;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Agentweaver.Abstractions;
using Agentweaver.Environment;
using Agentweaver.Persistence.Postgres;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace Agentweaver.Environment.Tests;

public sealed class PlatformPolicyPeerStartupTests : IClassFixture<EnvironmentPostgresFixture>
{
    private const string WorkerRole = "agentweaver-id-environment-platform-policy-worker";
    private const string WriterRole = "agentweaver-id-environment-platform-policy-writer";
    private const string OrdinaryRole = "agentweaver-id-environment";

    private readonly EnvironmentPostgresFixture _fixture;

    public PlatformPolicyPeerStartupTests(EnvironmentPostgresFixture fixture) =>
        _fixture = fixture;

    [Fact]
    public async Task ReaderEarlyHostStartsHttpsListenersWithoutDatabaseOrLegacyLifecycle()
    {
        using var certs = new PeerTlsFixture();
        var healthPort = GetFreePort();
        var peerPort = GetFreePort();
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = [] });
        builder.Configuration.Sources.Clear();
        builder.Configuration.AddInMemoryCollection(certs.CreateConfig("Reader", peerPort, healthPort));

        await using var app = await Program.TryBuildPlatformPolicyPeerHostAsync(
            builder,
            new Uri("https://k8s.local/"),
            certs.TokenPath,
            certs.CaPath,
            CreateCiliumOptions(),
            CreateCiliumPlatformOptions());

        Assert.NotNull(app);
        Assert.Null(app!.Services.GetService<NpgsqlDataSource>());
        Assert.Null(app.Services.GetService<IEnvironmentLifecycleStore>());
        Assert.Null(app.Services.GetService<ISandboxProvider>());
        Assert.Null(app.Services.GetService<RemoteMcpConnectionStore>());
        Assert.Null(app.Services.GetService<ProviderHostRequestStore>());
        Assert.NotNull(app.Services.GetService<IPlatformPolicyReaderPeer>());

        var routes = GetRoutes(app);
        Assert.Contains("/health/live", routes);
        Assert.Contains("/health/ready", routes);
        Assert.Contains(PlatformPolicyPeerEndpoints.ReadEvidencePath, routes);
        Assert.DoesNotContain(routes, r => r is not null && r.StartsWith("/api/", StringComparison.Ordinal));
        Assert.DoesNotContain(PlatformPolicyPeerEndpoints.ApplySavedOperationPath, routes);
        Assert.DoesNotContain("/internal/egress/platform-policy/prove", routes);

        await app.StartAsync();
        try
        {
            await AssertHealthEndpointsAsync(healthPort, certs.HealthCert);
            await AssertPeerMtlsEndpointAsync(
                peerPort,
                PlatformPolicyPeerEndpoints.ReadEvidencePath,
                certs.ReaderCert,
                certs.WorkerCert,
                certs.ProjectsCert);
        }
        finally
        {
            await app.StopAsync();
        }
    }

    [Theory]
    [InlineData("Reader", "PlatformPolicyReaderPeer", "missing")]
    [InlineData("Reader", "PlatformPolicyReaderPeer", "wrong-port")]
    [InlineData("Reader", "PlatformPolicyReaderPeer", "collision")]
    [InlineData("Writer", "PlatformPolicyWriterPeer", "missing")]
    [InlineData("Writer", "PlatformPolicyWriterPeer", "wrong-port")]
    [InlineData("Writer", "PlatformPolicyWriterPeer", "collision")]
    public void PeerListenerRejectsMissingWrongPortOrCollidingKestrelEndpoint(
        string role, string listenerKey, string mode)
    {
        using var certs = new PeerTlsFixture();
        var peerPort = GetFreePort();
        var healthPort = GetFreePort();
        var config = certs.CreateConfig(role, peerPort, healthPort);
        if (mode == "missing")
            config.Remove($"Kestrel:Endpoints:{listenerKey}:Url");
        else if (mode == "wrong-port")
            config[$"Kestrel:Endpoints:{listenerKey}:Url"] = $"https://127.0.0.1:{GetFreePort()}";
        else if (mode == "collision")
            config["Kestrel:Endpoints:Https:Url"] = $"https://127.0.0.1:{peerPort}";

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = [] });
        builder.Configuration.Sources.Clear();
        builder.Configuration.AddInMemoryCollection(config);

        Assert.Throws<InvalidOperationException>(() =>
            PlatformPolicyPeerComposition.Configure(
                builder,
                new Uri("https://k8s.local/"),
                certs.TokenPath,
                certs.CaPath,
                CreateCiliumOptions(),
                CreateCiliumPlatformOptions()));
    }

    [Fact]
    public async Task WriterAndWorkerProvisioningAndHttpsStartupEnforceLeastPrivilegeAndIsolateLegacyLifecycle()
    {
        var dbOptions = new DbContextOptionsBuilder<EnvironmentDbContext>()
            .UseNpgsql(
                _fixture.DataSource,
                npgsql => npgsql.MigrationsHistoryTable("__ef_migrations_history", EnvironmentDbContext.Schema))
            .Options;
        var planHash = ComputeEmbeddedPlanSha256();

        // Provisioning requires operator-created roles first.
        var badHashConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Environment:Migration:PlanSha256"] = new string('0', 64),
            })
            .Build();
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Program.ProvisionPlatformPolicyPeerRolesAsync(_fixture.DataSource, dbOptions, badHashConfig));

        var validProvisionConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Environment:Migration:PlanSha256"] = planHash,
            })
            .Build();
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Program.ProvisionPlatformPolicyPeerRolesAsync(_fixture.DataSource, dbOptions, validProvisionConfig));

        var overrideRoleConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Environment:Migration:PlanSha256"] = planHash,
                ["Environment:Migration:PlatformPolicyWorkerRole"] = "unreviewed-role",
            })
            .Build();
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Program.ProvisionPlatformPolicyPeerRolesAsync(_fixture.DataSource, dbOptions, overrideRoleConfig));

        await CreateRoleAsync(WorkerRole);
        await CreateRoleAsync(WriterRole);
        await CreateRoleAsync(OrdinaryRole);

        // Real owner-run provisioning command path grants Worker and Writer least-privilege roles.
        var markers = await Program.ProvisionPlatformPolicyPeerRolesAsync(
            _fixture.DataSource,
            dbOptions,
            validProvisionConfig);
        Assert.Equal(2, markers.Length);
        Assert.All(markers, marker => Assert.StartsWith(PlannedRuntimeGrants.Marker, marker, StringComparison.Ordinal));

        await GrantOrdinaryEnvironmentRoleAsync(planHash);

        await using var workerDs = CreateRoleDataSource(WorkerRole);
        await using var writerDs = CreateRoleDataSource(WriterRole);
        await using var ordinaryDs = CreateRoleDataSource(OrdinaryRole);

        // Positive authority checks pass for their own narrow roles, and ordinary role remains unchanged.
        await EnvironmentMigrator.VerifyPlatformPolicyWorkerAuthorityAsync(workerDs);
        await EnvironmentMigrator.VerifyPlatformPolicyWriterAuthorityAsync(writerDs);
        await using (var ownerCheckCmd = ordinaryDs.CreateCommand(
            "SELECT has_table_privilege(current_user, 'environment.owners', 'INSERT')"))
        {
            Assert.Equal(true, await ownerCheckCmd.ExecuteScalarAsync());
        }

        // Cross-role and schema-owner boundaries fail closed.
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            EnvironmentMigrator.VerifyPlatformPolicyWorkerAuthorityAsync(_fixture.DataSource));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            EnvironmentMigrator.VerifyPlatformPolicyWriterAuthorityAsync(_fixture.DataSource));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            EnvironmentMigrator.VerifyPlatformPolicyWorkerAuthorityAsync(ordinaryDs));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            EnvironmentMigrator.VerifyPlatformPolicyWriterAuthorityAsync(ordinaryDs));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            EnvironmentMigrator.VerifyPlatformPolicyWorkerAuthorityAsync(writerDs));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            EnvironmentMigrator.VerifyPlatformPolicyWriterAuthorityAsync(workerDs));

        // Early host startup succeeds for Writer and Worker with live HTTPS health and mTLS peer listeners.
        using var certs = new PeerTlsFixture();

        var writerHealthPort = GetFreePort();
        var writerPeerPort = GetFreePort();
        var writerBuilder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = [] });
        writerBuilder.Configuration.Sources.Clear();
        writerBuilder.Configuration.AddInMemoryCollection(certs.CreateConfig("Writer", writerPeerPort, writerHealthPort));
        await using (var writerApp = await Program.TryBuildPlatformPolicyPeerHostAsync(
            writerBuilder,
            new Uri("https://k8s.local/"),
            certs.TokenPath,
            certs.CaPath,
            CreateCiliumOptions(),
            CreateCiliumPlatformOptions(),
            writerDs))
        {
            Assert.NotNull(writerApp);
            Assert.Null(writerApp!.Services.GetService<IEnvironmentLifecycleStore>());
            Assert.Null(writerApp.Services.GetService<ISandboxProvider>());
            Assert.NotNull(writerApp.Services.GetService<IPlatformPolicyWriterPeer>());
            var writerRoutes = GetRoutes(writerApp);
            Assert.Contains("/health/live", writerRoutes);
            Assert.Contains("/health/ready", writerRoutes);
            Assert.Contains(PlatformPolicyPeerEndpoints.ApplySavedOperationPath, writerRoutes);
            Assert.DoesNotContain("/internal/egress/platform-policy/prove", writerRoutes);
            Assert.DoesNotContain(writerRoutes, r => r is not null && r.StartsWith("/api/", StringComparison.Ordinal));

            await writerApp.StartAsync();
            try
            {
                await AssertHealthEndpointsAsync(writerHealthPort, certs.HealthCert);
                await AssertPeerMtlsEndpointAsync(
                    writerPeerPort,
                    PlatformPolicyPeerEndpoints.ApplySavedOperationPath,
                    certs.WriterCert,
                    certs.WorkerCert,
                    certs.ProjectsCert);
            }
            finally
            {
                await writerApp.StopAsync();
            }
        }

        var workerHealthPort = GetFreePort();
        var workerProofPort = GetFreePort();
        var workerBuilder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = [] });
        workerBuilder.Configuration.Sources.Clear();
        workerBuilder.Configuration.AddInMemoryCollection(certs.CreateConfig("Worker", workerProofPort, workerHealthPort));
        await using (var workerApp = await Program.TryBuildPlatformPolicyPeerHostAsync(
            workerBuilder,
            new Uri("https://k8s.local/"),
            certs.TokenPath,
            certs.CaPath,
            CreateCiliumOptions(),
            CreateCiliumPlatformOptions(),
            workerDs))
        {
            Assert.NotNull(workerApp);
            Assert.Null(workerApp!.Services.GetService<IEnvironmentLifecycleStore>());
            Assert.Null(workerApp.Services.GetService<ISandboxProvider>());
            Assert.Contains(workerBuilder.Services, d => d.ServiceType == typeof(IPlatformPolicyProofOrchestrator));
            var workerRoutes = GetRoutes(workerApp);
            Assert.Contains("/health/live", workerRoutes);
            Assert.Contains("/health/ready", workerRoutes);
            Assert.Contains("/internal/egress/platform-policy/prove", workerRoutes);
            Assert.Contains("/internal/egress/platform-policy/reconcile", workerRoutes);
            Assert.DoesNotContain(PlatformPolicyPeerEndpoints.ReadEvidencePath, workerRoutes);
            Assert.DoesNotContain(PlatformPolicyPeerEndpoints.ApplySavedOperationPath, workerRoutes);
            Assert.DoesNotContain(workerRoutes, r => r is not null && r.StartsWith("/api/", StringComparison.Ordinal));

            await workerApp.StartAsync();
            try
            {
                await AssertHealthEndpointsAsync(workerHealthPort, certs.HealthCert);
                await AssertPeerMtlsEndpointAsync(
                    workerProofPort,
                    "/internal/egress/platform-policy/prove",
                    certs.WorkerCert,
                    certs.ProjectsCert,
                    certs.ReaderCert);
            }
            finally
            {
                await workerApp.StopAsync();
            }
        }

        // Default install (no Role) returns null from TryBuildPlatformPolicyPeerHostAsync.
        var defaultBuilder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = [] });
        defaultBuilder.Configuration.Sources.Clear();
        Assert.Null(await Program.TryBuildPlatformPolicyPeerHostAsync(
            defaultBuilder,
            new Uri("https://k8s.local/"),
            certs.TokenPath,
            certs.CaPath,
            CreateCiliumOptions(),
            CreateCiliumPlatformOptions()));

        // Granting an extra privilege (e.g. INSERT on reservations to Writer, or SELECT on owners to Worker) fails.
        await ExecuteAdminAsync($"GRANT INSERT ON TABLE environment.platform_policy_apply_reservations TO \"{WriterRole}\"");
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            EnvironmentMigrator.VerifyPlatformPolicyWriterAuthorityAsync(writerDs));

        await ExecuteAdminAsync($"GRANT SELECT ON TABLE environment.owners TO \"{WorkerRole}\"");
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            EnvironmentMigrator.VerifyPlatformPolicyWorkerAuthorityAsync(workerDs));
    }

    private static async Task AssertHealthEndpointsAsync(int healthPort, X509Certificate2 serverCert)
    {
        var serverPin = Convert.ToHexString(SHA256.HashData(serverCert.RawData));
        using var handler = new HttpClientHandler
        {
            ServerCertificateCustomValidationCallback = (_, cert, _, _) =>
                cert is not null &&
                string.Equals(
                    Convert.ToHexString(SHA256.HashData(cert.RawData)),
                    serverPin,
                    StringComparison.OrdinalIgnoreCase),
        };
        using var client = new HttpClient(handler)
        {
            BaseAddress = new Uri($"https://127.0.0.1:{healthPort}/"),
            Timeout = TimeSpan.FromSeconds(10),
        };
        using var live = await client.GetAsync("/health/live");
        Assert.Equal(HttpStatusCode.OK, live.StatusCode);
        using var ready = await client.GetAsync("/health/ready");
        Assert.Equal(HttpStatusCode.OK, ready.StatusCode);
    }

    private static async Task AssertPeerMtlsEndpointAsync(
        int peerPort,
        string path,
        X509Certificate2 serverCert,
        X509Certificate2 allowedClientCert,
        X509Certificate2 wrongClientCert)
    {
        var serverPin = Convert.ToHexString(SHA256.HashData(serverCert.RawData));
        using var noCertHandler = new HttpClientHandler
        {
            ServerCertificateCustomValidationCallback = (_, cert, _, _) =>
                cert is not null &&
                string.Equals(Convert.ToHexString(SHA256.HashData(cert.RawData)), serverPin, StringComparison.OrdinalIgnoreCase),
        };
        using var noCertClient = new HttpClient(noCertHandler)
        {
            BaseAddress = new Uri($"https://127.0.0.1:{peerPort}/"),
            Timeout = TimeSpan.FromSeconds(10),
        };
        await Assert.ThrowsAnyAsync<HttpRequestException>(() =>
            noCertClient.PostAsJsonAsync(path, new { }));

        using var wrongCertHandler = new HttpClientHandler
        {
            ServerCertificateCustomValidationCallback = (_, cert, _, _) =>
                cert is not null &&
                string.Equals(Convert.ToHexString(SHA256.HashData(cert.RawData)), serverPin, StringComparison.OrdinalIgnoreCase),
        };
        wrongCertHandler.ClientCertificates.Add(wrongClientCert);
        using var wrongCertClient = new HttpClient(wrongCertHandler)
        {
            BaseAddress = new Uri($"https://127.0.0.1:{peerPort}/"),
            Timeout = TimeSpan.FromSeconds(10),
        };
        try
        {
            using var wrongResponse = await wrongCertClient.PostAsJsonAsync(path, new { });
            Assert.Equal(HttpStatusCode.Forbidden, wrongResponse.StatusCode);
        }
        catch (HttpRequestException)
        {
            // Kestrel rejects untrusted client certificates at the TLS handshake layer.
        }

        using var allowedCertHandler = new HttpClientHandler
        {
            ServerCertificateCustomValidationCallback = (_, cert, _, _) =>
                cert is not null &&
                string.Equals(Convert.ToHexString(SHA256.HashData(cert.RawData)), serverPin, StringComparison.OrdinalIgnoreCase),
        };
        allowedCertHandler.ClientCertificates.Add(allowedClientCert);
        using var allowedCertClient = new HttpClient(allowedCertHandler)
        {
            BaseAddress = new Uri($"https://127.0.0.1:{peerPort}/"),
            Timeout = TimeSpan.FromSeconds(10),
        };
        using var allowedResponse = await allowedCertClient.PostAsJsonAsync(path, new { });
        Assert.NotEqual(HttpStatusCode.Forbidden, allowedResponse.StatusCode);
        Assert.NotEqual(HttpStatusCode.NotFound, allowedResponse.StatusCode);
    }

    private static string[] GetRoutes(WebApplication app) =>
        ((IEndpointRouteBuilder)app).DataSources
            .SelectMany(ds => ds.Endpoints)
            .OfType<RouteEndpoint>()
            .Select(e => e.RoutePattern.RawText ?? string.Empty)
            .ToArray();

    private async Task CreateRoleAsync(string role) =>
        await ExecuteAdminAsync($"CREATE ROLE \"{role}\" LOGIN PASSWORD 'test-password'");

    private NpgsqlDataSource CreateRoleDataSource(string role)
    {
        var csb = new NpgsqlConnectionStringBuilder(_fixture.DataSource.ConnectionString)
        {
            Username = role,
            Password = "test-password",
        };
        return NpgsqlDataSource.Create(csb.ConnectionString);
    }

    private static string ComputeEmbeddedPlanSha256()
    {
        var planBytes = PlannedRuntimeGrants.ReadEmbeddedPlan();
        return Convert.ToHexString(SHA256.HashData(
            System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(
                System.Text.Json.JsonDocument.Parse(planBytes).RootElement,
                new System.Text.Json.JsonSerializerOptions
                {
                    Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
                }))).ToLowerInvariant();
    }

    private async Task GrantOrdinaryEnvironmentRoleAsync(string planHash)
    {
        await ExecuteAdminAsync("CREATE ROLE \"agentweaver-id-projects-config-migration\"");
        var plan = PlannedRuntimeGrants.Load(
            "environment",
            EnvironmentDbContext.Schema,
            OrdinaryRole,
            planHash,
            EnvironmentMigrator.SupportedVersions);
        await using var connection = await _fixture.DataSource.OpenConnectionAsync();
        await PlannedRuntimeGrants.ApplyAndVerifyAsync(connection, plan);
    }

    private async Task ExecuteAdminAsync(string sql)
    {
        await using var cmd = _fixture.DataSource.CreateCommand(sql);
        await cmd.ExecuteNonQueryAsync();
    }

    private static CiliumEgressProviderOptions CreateCiliumOptions() =>
        new("agentweaver", new Version(1, 0, 0), 1, "rev-1",
            ImmutableDictionary<string, ImmutableDictionary<string, string>>.Empty);

    private static CiliumPlatformEgressOptions CreateCiliumPlatformOptions() =>
        new("agentweaver", false, []);

    private static int GetFreePort()
    {
        using var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private sealed class PeerTlsFixture : IDisposable
    {
        private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("peer-startup-test-");
        private readonly LocalCrlServer _crlServer = new();
        private readonly RSA _caKey = RSA.Create(2048);
        private readonly X509Certificate2 _caCert;
        public X509Certificate2 HealthCert { get; }
        public X509Certificate2 WorkerCert { get; }
        public X509Certificate2 ReaderCert { get; }
        public X509Certificate2 WriterCert { get; }
        public X509Certificate2 ProjectsCert { get; }

        public string CaPath { get; }
        public string TokenPath { get; }

        public PeerTlsFixture()
        {
            _caCert = CreateCaCert(_caKey);
            CaPath = Path.Combine(_dir.FullName, "ca.crt");
            TokenPath = Path.Combine(_dir.FullName, "token");
            File.WriteAllText(CaPath, _caCert.ExportCertificatePem());
            File.WriteAllText(TokenPath, "peer-token");
            var crlPath = "crl-" + Guid.NewGuid().ToString("N");
            var crlUri = new Uri(_crlServer.BaseAddress, crlPath);
            _crlServer.SetCrl(crlPath, BuildCrl(_caCert, _caKey));
            HealthCert = CreateSignedCert("127.0.0.1", _caCert, crlUri);
            WorkerCert = CreateSignedCert("127.0.0.1", _caCert, crlUri);
            ReaderCert = CreateSignedCert("127.0.0.1", _caCert, crlUri);
            WriterCert = CreateSignedCert("127.0.0.1", _caCert, crlUri);
            ProjectsCert = CreateSignedCert("127.0.0.1", _caCert, crlUri);
            WritePair(HealthCert, "health");
            WritePair(WorkerCert, "worker");
            WritePair(ReaderCert, "reader");
            WritePair(WriterCert, "writer");
            WritePair(ProjectsCert, "projects");
        }

        public Dictionary<string, string?> CreateConfig(string role, int peerPort, int healthPort)
        {
            var values = new Dictionary<string, string?>
            {
                ["Environment:PlatformPolicyProof:Role"] = role,
                ["Environment:PlatformPolicyProof:ServiceAccountTokenFile"] = TokenPath,
                ["Environment:PlatformPolicyProof:BackendCaFile"] = CaPath,
                ["Kestrel:Endpoints:Https:Url"] = $"https://127.0.0.1:{healthPort}",
                ["Kestrel:Certificates:Default:Path"] = Path.Combine(_dir.FullName, "health.pem"),
                ["Kestrel:Certificates:Default:KeyPath"] = Path.Combine(_dir.FullName, "health.key"),
            };
            if (role == "Reader")
            {
                values["Kestrel:Endpoints:PlatformPolicyReaderPeer:Url"] = $"https://127.0.0.1:{peerPort}";
                AddTls(values, "Environment:PlatformPolicyProof:WorkerPeerTls",
                    "PlatformPolicyReader", "PlatformPolicyWorker", "reader", ReaderCert, WorkerCert, peerPort);
            }
            else if (role == "Writer")
            {
                values["Kestrel:Endpoints:PlatformPolicyWriterPeer:Url"] = $"https://127.0.0.1:{peerPort}";
                AddTls(values, "Environment:PlatformPolicyProof:WorkerPeerTls",
                    "PlatformPolicyWriter", "PlatformPolicyWorker", "writer", WriterCert, WorkerCert, peerPort);
            }
            else
            {
                values[$"Kestrel:Endpoints:{PlatformPolicyPeerComposition.ProjectsChannelKey}:Url"] =
                    $"https://127.0.0.1:{peerPort}";
                AddTls(values, PlatformPolicyPeerComposition.ProjectsTlsSection,
                    "PlatformPolicyWorker", "Projects", "worker", WorkerCert, ProjectsCert, peerPort);
                AddTls(values, "Environment:PlatformPolicyProof:ReaderTls",
                    "PlatformPolicyWorker", "PlatformPolicyReader", "worker", WorkerCert, ReaderCert, GetFreePort());
                AddTls(values, "Environment:PlatformPolicyProof:WriterTls",
                    "PlatformPolicyWorker", "PlatformPolicyWriter", "worker", WorkerCert, WriterCert, GetFreePort());
            }
            return values;
        }

        private void AddTls(
            Dictionary<string, string?> values,
            string section,
            string localName,
            string peerName,
            string certFile,
            X509Certificate2 localCert,
            X509Certificate2 peerCert,
            int port)
        {
            values[$"{section}:LocalServiceName"] = localName;
            values[$"{section}:LocalServicePrincipalId"] = Guid.NewGuid().ToString("D");
            values[$"{section}:LocalCertificatePemPath"] = Path.Combine(_dir.FullName, $"{certFile}.pem");
            values[$"{section}:LocalPrivateKeyPemPath"] = Path.Combine(_dir.FullName, $"{certFile}.key");
            values[$"{section}:LocalCertificateSha256"] = Pin(localCert);
            values[$"{section}:ListenerPort"] = port.ToString();
            values[$"{section}:PeerServiceName"] = peerName;
            values[$"{section}:PeerServicePrincipalId"] = Guid.NewGuid().ToString("D");
            values[$"{section}:PeerOwnerAddress"] = $"https://127.0.0.1:{port}/";
            values[$"{section}:PeerCertificateSha256Pins:0"] = Pin(peerCert);
        }

        private void WritePair(X509Certificate2 cert, string name)
        {
            File.WriteAllText(Path.Combine(_dir.FullName, $"{name}.pem"), cert.ExportCertificatePem());
            using var key = cert.GetRSAPrivateKey()!;
            File.WriteAllText(Path.Combine(_dir.FullName, $"{name}.key"), key.ExportPkcs8PrivateKeyPem());
        }

        private static string Pin(X509Certificate2 cert) =>
            Convert.ToHexString(SHA256.HashData(cert.RawData)).ToLowerInvariant();

        private static X509Certificate2 CreateCaCert(RSA key)
        {
            var req = new CertificateRequest("CN=agentweaver-test-ca", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            req.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
            req.CertificateExtensions.Add(new X509KeyUsageExtension(
                X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
            req.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(req.PublicKey, false));
            return req.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddDays(7));
        }

        private static X509Certificate2 CreateSignedCert(string sanIp, X509Certificate2 caCert, Uri crlUri)
        {
            using var key = RSA.Create(2048);
            var req = new CertificateRequest($"CN={sanIp}", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            req.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
            req.CertificateExtensions.Add(new X509KeyUsageExtension(
                X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, true));
            req.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(req.PublicKey, false));
            req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
                new OidCollection { new Oid("1.3.6.1.5.5.7.3.2"), new Oid("1.3.6.1.5.5.7.3.1") }, true));
            var san = new SubjectAlternativeNameBuilder();
            san.AddIpAddress(IPAddress.Parse(sanIp));
            req.CertificateExtensions.Add(san.Build());
            req.CertificateExtensions.Add(new X509Extension("2.5.29.31", CreateCrlDistributionPoints(crlUri), critical: false));
            req.CertificateExtensions.Add(new X509Extension("2.5.29.35", CreateAuthorityKeyIdentifier(caCert), critical: false));
            var serial = new byte[16];
            RandomNumberGenerator.Fill(serial);
            serial[0] &= 0x7F;
            using var signed = req.Create(
                caCert,
                DateTimeOffset.UtcNow.AddMinutes(-5),
                DateTimeOffset.UtcNow.AddDays(1),
                serial);
            using var withKey = signed.CopyWithPrivateKey(key);
            return X509CertificateLoader.LoadPkcs12(
                withKey.Export(X509ContentType.Pkcs12),
                password: null,
                X509KeyStorageFlags.Exportable);
        }

        private static byte[] BuildCrl(X509Certificate2 issuer, RSA issuerKey)
        {
            var now = DateTimeOffset.UtcNow;
            var builder = new CertificateRevocationListBuilder();
            using var issuerWithKey = issuer.HasPrivateKey ? null : issuer.CopyWithPrivateKey(issuerKey);
            return builder.Build(
                issuerWithKey ?? issuer,
                1,
                now.AddDays(1),
                HashAlgorithmName.SHA256,
                RSASignaturePadding.Pkcs1,
                now.AddMinutes(-5));
        }

        private static byte[] CreateCrlDistributionPoints(Uri crlUri)
        {
            var writer = new AsnWriter(AsnEncodingRules.DER);
            using (writer.PushSequence())
            using (writer.PushSequence())
            using (writer.PushSequence(new Asn1Tag(TagClass.ContextSpecific, 0, true)))
            using (writer.PushSequence(new Asn1Tag(TagClass.ContextSpecific, 0, true)))
                writer.WriteCharacterString(
                    UniversalTagNumber.IA5String, crlUri.AbsoluteUri,
                    new Asn1Tag(TagClass.ContextSpecific, 6));
            return writer.Encode();
        }

        private static byte[] CreateAuthorityKeyIdentifier(X509Certificate2 issuer)
        {
            var ski = issuer.Extensions.OfType<X509SubjectKeyIdentifierExtension>().Single().RawData;
            var reader = new AsnReader(ski, AsnEncodingRules.DER);
            var keyId = reader.ReadOctetString();
            var writer = new AsnWriter(AsnEncodingRules.DER);
            using (writer.PushSequence())
                writer.WriteOctetString(keyId, new Asn1Tag(TagClass.ContextSpecific, 0));
            return writer.Encode();
        }

        public void Dispose()
        {
            _crlServer.Dispose();
            _caCert.Dispose();
            _caKey.Dispose();
            HealthCert.Dispose();
            WorkerCert.Dispose();
            ReaderCert.Dispose();
            WriterCert.Dispose();
            ProjectsCert.Dispose();
            if (_dir.Exists)
                _dir.Delete(recursive: true);
        }

        private sealed class LocalCrlServer : IDisposable
        {
            private readonly HttpListener _listener = new();
            private readonly CancellationTokenSource _cts = new();
            private readonly ConcurrentDictionary<string, byte[]> _crls = new(StringComparer.Ordinal);

            public Uri BaseAddress { get; }

            public LocalCrlServer()
            {
                var port = GetFreePort();
                BaseAddress = new Uri($"http://127.0.0.1:{port}/");
                _listener.Prefixes.Add(BaseAddress.AbsoluteUri);
                _listener.Start();
                _ = Task.Run(async () =>
                {
                    while (!_cts.IsCancellationRequested)
                    {
                        try
                        {
                            var ctx = await _listener.GetContextAsync().ConfigureAwait(false);
                            var key = ctx.Request.Url?.AbsolutePath.TrimStart('/') ?? "";
                            if (_crls.TryGetValue(key, out var bytes))
                            {
                                ctx.Response.StatusCode = 200;
                                ctx.Response.ContentType = "application/pkix-crl";
                                ctx.Response.ContentLength64 = bytes.Length;
                                await ctx.Response.OutputStream.WriteAsync(bytes).ConfigureAwait(false);
                            }
                            else
                            {
                                ctx.Response.StatusCode = 404;
                            }
                            ctx.Response.Close();
                        }
                        catch (Exception) when (_cts.IsCancellationRequested)
                        {
                            break;
                        }
                        catch (HttpListenerException)
                        {
                            break;
                        }
                    }
                });
            }

            public void SetCrl(string path, byte[] crlBytes) => _crls[path] = crlBytes;

            public void Dispose()
            {
                _cts.Cancel();
                _listener.Close();
                _cts.Dispose();
            }
        }
    }
}
