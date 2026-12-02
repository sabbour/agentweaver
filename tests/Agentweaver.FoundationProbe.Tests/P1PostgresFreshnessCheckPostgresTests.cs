using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Agentweaver.P1PostgresInitializer;
using Npgsql;
using Xunit;

namespace Agentweaver.FoundationProbe.Tests;

public sealed class P1PostgresFreshnessCheckPostgresTests(ProbePostgresFixture fixture)
    : IClassFixture<ProbePostgresFixture>
{
    private const string FakeSourceSha = "731796740ead07a0f996d939db560d3068efac62";
    private const string SubscriptionId = "90ab3701-83f0-4ba1-a90a-f2e68683adab";
    private const string TenantId = "72f988bf-86f1-41af-91ab-2d7cd011db47";
    private const string OperatorName = "asabbour@microsoft.com";
    private const string OperatorObjectId = "c4279823-a7c7-477e-982e-f4145bb0a83d";
    private const string PostgresHost = "agentweaver-pg.postgres.database.azure.com";
    private const string BrokerRuntimeOid = "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa";
    private const string BrokerMigrationOid = "bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb";
    private const string ProbeOid = "cccccccc-cccc-cccc-cccc-cccccccccccc";

    private static readonly string PlanJson = BuildFixturePlanJson();
    private static readonly string PlanSha256 =
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(PlanJson))).ToLowerInvariant();

    [Fact]
    public void ParseArgsAndResolveEndpointEnforceExactPinsAndVerifyFullHostname()
    {
        Assert.Throws<ArgumentException>(() => P1PostgresFreshnessCheck.ParseArgs(["--check-fresh"]));
        Assert.Throws<ArgumentException>(() => P1PostgresFreshnessCheck.ParseArgs([
            "--check-fresh", "--source-sha", "not-a-sha", "--plan-sha256", PlanSha256,
        ]));
        Assert.Throws<ArgumentException>(() => P1PostgresFreshnessCheck.ParseArgs([
            "--check-fresh", "--source-sha", FakeSourceSha, "--plan-sha256", PlanSha256,
            "--approved-loopback-port", "70000",
        ]));

        var plan = JsonSerializer.Deserialize<PostgresPlan>(PlanJson,
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;

        var directOptions = P1PostgresFreshnessCheck.ParseArgs([
            "--check-fresh", "--source-sha", FakeSourceSha, "--plan-sha256", PlanSha256,
        ]);
        var direct = P1PostgresFreshnessCheck.ResolveEndpoint(plan.Target, directOptions);
        Assert.Equal(PostgresHost, direct.Host);
        Assert.Equal(5432, direct.Port);
        Assert.Equal(PostgresHost, direct.TlsTargetHost);
        Assert.False(direct.UsedApprovedLoopback);

        var loopbackOptions = P1PostgresFreshnessCheck.ParseArgs([
            "--check-fresh", "--source-sha", FakeSourceSha, "--plan-sha256", PlanSha256,
            "--approved-loopback",
        ]);
        var loopback = P1PostgresFreshnessCheck.ResolveEndpoint(plan.Target, loopbackOptions);
        Assert.Equal("127.0.0.1", loopback.Host);
        Assert.Equal(15432, loopback.Port);
        Assert.Equal(PostgresHost, loopback.TlsTargetHost);
        Assert.True(loopback.UsedApprovedLoopback);

        var customPortOptions = P1PostgresFreshnessCheck.ParseArgs([
            "--check-fresh", "--source-sha", FakeSourceSha, "--plan-sha256", PlanSha256,
            "--approved-loopback-port", "25432",
        ]);
        var customPort = P1PostgresFreshnessCheck.ResolveEndpoint(plan.Target, customPortOptions);
        Assert.Equal("127.0.0.1", customPort.Host);
        Assert.Equal(25432, customPort.Port);
        Assert.Equal(PostgresHost, customPort.TlsTargetHost);
        Assert.True(customPort.UsedApprovedLoopback);

        var connSettings = P1PostgresFreshnessCheck.BuildConnectionStringBuilder(
            direct, "agentweaver", OperatorName, "token");
        Assert.Equal(SslMode.VerifyFull, connSettings.SslMode);
        Assert.Equal(GssEncryptionMode.Disable, connSettings.GssEncryptionMode);
    }

    [Fact]
    public async Task CommandPathRejectsDirtyCheckoutAndPlanMismatchBeforeCredentialOrNetworkCall()
    {
        var tokenRequested = false;
        var output = new StringWriter();
        var error = new StringWriter();

        var dirtyExit = await P1PostgresFreshnessCheck.RunCommandAsync(
            ["--check-fresh", "--source-sha", FakeSourceSha, "--plan-sha256", PlanSha256],
            (_, _) => { tokenRequested = true; return Task.FromResult("token"); },
            localCommandRunner: (cmd, args) => Task.FromResult(
                cmd == "git" && args[0] == "status" ? " M tools/P1PostgresInitializer/Program.cs" : FakeSourceSha),
            output: output,
            error: error);

        Assert.Equal(1, dirtyExit);
        Assert.False(tokenRequested);
        Assert.DoesNotContain(P1PostgresFreshnessCheck.FreshMarker, output.ToString(), StringComparison.Ordinal);

        var wrongPlanExit = await P1PostgresFreshnessCheck.RunCommandAsync(
            ["--check-fresh", "--source-sha", FakeSourceSha, "--plan-sha256", new string('0', 64)],
            (_, _) => { tokenRequested = true; return Task.FromResult("token"); },
            localCommandRunner: StubLocalRunner,
            output: output,
            error: error);

        Assert.Equal(1, wrongPlanExit);
        Assert.False(tokenRequested);
        Assert.DoesNotContain(P1PostgresFreshnessCheck.FreshMarker, output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task CommandPathFailsClosedWhenTargetIsUnreachable()
    {
        var unusedPort = ReserveUnusedLoopbackPort();
        var output = new StringWriter();
        var error = new StringWriter();

        var exitCode = await P1PostgresFreshnessCheck.RunCommandAsync(
            [
                "--check-fresh", "--source-sha", FakeSourceSha, "--plan-sha256", PlanSha256,
                "--approved-loopback-port", unusedPort.ToString(),
            ],
            (_, _) => Task.FromResult("unused-token"),
            localCommandRunner: StubLocalRunner,
            output: output,
            error: error);

        Assert.Equal(1, exitCode);
        Assert.DoesNotContain(P1PostgresFreshnessCheck.FreshMarker, output.ToString(), StringComparison.Ordinal);
        Assert.Contains("P1 PostgreSQL initialization stopped:", error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task CommandPathFailsClosedOnTlsVerifyFullHostnameMismatch()
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest(
            "CN=wrong-server.postgres.database.azure.com",
            rsa,
            HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName("wrong-server.postgres.database.azure.com");
        request.CertificateExtensions.Add(san.Build());
        using var cert = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));

        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var serverTask = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync(cts.Token);
            await using var stream = client.GetStream();
            var sslStartup = new byte[8];
            var read = await stream.ReadAsync(sslStartup, cts.Token);
            if (read == 8)
            {
                await stream.WriteAsync(new byte[] { (byte)'S' }, cts.Token);
                await using var ssl = new SslStream(stream, leaveInnerStreamOpen: true);
                try
                {
                    await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                    {
                        ServerCertificate = cert,
                        EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                        ClientCertificateRequired = false,
                    }, cts.Token);
                }
                catch
                {
                    // Client disconnects when VerifyFull rejects the certificate.
                }
            }
        }, cts.Token);

        var output = new StringWriter();
        var error = new StringWriter();
        var exitCode = await P1PostgresFreshnessCheck.RunCommandAsync(
            [
                "--check-fresh", "--source-sha", FakeSourceSha, "--plan-sha256", PlanSha256,
                "--approved-loopback-port", port.ToString(),
            ],
            (_, _) => Task.FromResult("unused-token"),
            localCommandRunner: StubLocalRunner,
            output: output,
            error: error,
            cancellationToken: cts.Token);

        await serverTask;
        Assert.Equal(1, exitCode);
        Assert.DoesNotContain(P1PostgresFreshnessCheck.FreshMarker, output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task CommandPathAcceptsFreshTargetWithDocumentedFoundationPrerequisitesOnly()
    {
        await ResetTargetAsync();
        await SeedOperatorAndFakePrincipalsAsync(includeFoundation: true);

        var output = new StringWriter();
        var error = new StringWriter();
        var exitCode = await RunAgainstFixtureAsync(output, error);

        if (exitCode != 0) Assert.Fail(error.ToString());
        Assert.Equal(0, exitCode);
        Assert.Contains(P1PostgresFreshnessCheck.FreshMarker, output.ToString(), StringComparison.Ordinal);
        Assert.Contains("\"fresh\": true", output.ToString(), StringComparison.Ordinal);
        Assert.Contains("\"writes\": false", output.ToString(), StringComparison.Ordinal);
        Assert.Contains("\"readOnlyInputOnly\": true", output.ToString(), StringComparison.Ordinal);
        Assert.Contains("agentweaver-id-identity-broker", output.ToString(), StringComparison.Ordinal);
        Assert.Contains("foundation_probe_runtime", output.ToString(), StringComparison.Ordinal);
        Assert.Contains("identity_broker", output.ToString(), StringComparison.Ordinal);
        Assert.Contains("foundation_probe", output.ToString(), StringComparison.Ordinal);
        Assert.Equal(string.Empty, error.ToString());
    }

    [Fact]
    public async Task CommandPathFailsClosedOnDeniedCatalogRead()
    {
        await ResetTargetAsync();
        await SeedOperatorAndFakePrincipalsAsync(includeFoundation: false);
        await using (var admin = new NpgsqlConnection(fixture.ConnectionString))
        {
            await admin.OpenAsync();
            await ExecuteAsync(admin,
                "REVOKE ALL ON FUNCTION public.fake_aad_principals(boolean) FROM PUBLIC");
        }

        var output = new StringWriter();
        var error = new StringWriter();
        var exitCode = await RunAgainstFixtureAsync(output, error);

        Assert.Equal(1, exitCode);
        Assert.DoesNotContain(P1PostgresFreshnessCheck.FreshMarker, output.ToString(), StringComparison.Ordinal);
        Assert.Contains("P1 PostgreSQL initialization stopped:", error.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("CREATE ROLE \"agentweaver-id-projects-config\" NOLOGIN", null)]
    [InlineData("CREATE ROLE \"agentweaver-id-projects-config-migration\" NOLOGIN", null)]
    [InlineData("CREATE ROLE \"agentweaver-id-p1-postgres-migration\" NOLOGIN", null)]
    [InlineData("CREATE ROLE \"unexpected_peer_role\" NOLOGIN", null)]
    [InlineData(null, "CREATE SCHEMA projects_config")]
    [InlineData(null, "CREATE SCHEMA orchestrator")]
    [InlineData(null, "CREATE SCHEMA unexpected_install_schema")]
    [InlineData(null, "CREATE TABLE public.unexpected_remnant (id int)")]
    [InlineData(null, "CREATE FUNCTION public.unexpected_func() RETURNS int LANGUAGE sql AS 'SELECT 1'")]
    [InlineData(null, "CREATE DOMAIN public.remnant_domain AS integer")]
    [InlineData(null, "CREATE TYPE public.remnant_enum AS ENUM ('a', 'b')")]
    [InlineData(null, "CREATE EXTENSION pgcrypto")]
    public async Task CommandPathRejectsPartialRoleRemnantsPeerRolesAndSchemas(
        string? postgresSql,
        string? targetDbSql)
    {
        await ResetTargetAsync();
        await SeedOperatorAndFakePrincipalsAsync(includeFoundation: true);

        if (postgresSql is not null)
        {
            await using var admin = new NpgsqlConnection(fixture.ConnectionString);
            await admin.OpenAsync();
            await ExecuteAsync(admin, postgresSql);
        }
        if (targetDbSql is not null)
        {
            await using var target = new NpgsqlConnection(
                new NpgsqlConnectionStringBuilder(fixture.ConnectionString) { Database = "agentweaver" }.ConnectionString);
            await target.OpenAsync();
            await ExecuteAsync(target, targetDbSql);
        }

        var output = new StringWriter();
        var error = new StringWriter();
        var exitCode = await RunAgainstFixtureAsync(output, error);

        Assert.Equal(1, exitCode);
        Assert.DoesNotContain(P1PostgresFreshnessCheck.FreshMarker, output.ToString(), StringComparison.Ordinal);
        Assert.Contains("P1 PostgreSQL initialization stopped:", error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task CommandPathRejectsFoundationRoleOnlyInterruptionAndPartialFoundationBaseline()
    {
        // Case 1: Identity Broker runtime role exists alone (interrupted bootstrap).
        await ResetTargetAsync();
        await SeedOperatorAndFakePrincipalsAsync(includeFoundation: false);
        await using (var admin = new NpgsqlConnection(fixture.ConnectionString))
        {
            await admin.OpenAsync();
            await ExecuteAsync(admin, "CREATE ROLE \"agentweaver-id-identity-broker\" LOGIN NOINHERIT");
        }
        var output = new StringWriter();
        var error = new StringWriter();
        Assert.Equal(1, await RunAgainstFixtureAsync(output, error));
        Assert.DoesNotContain(P1PostgresFreshnessCheck.FreshMarker, output.ToString(), StringComparison.Ordinal);

        // Case 2: Identity Broker roles + schema exist, but migration history is missing.
        await ResetTargetAsync();
        await SeedOperatorAndFakePrincipalsAsync(includeFoundation: true);
        await using (var target = new NpgsqlConnection(
            new NpgsqlConnectionStringBuilder(fixture.ConnectionString) { Database = "agentweaver" }.ConnectionString))
        {
            await target.OpenAsync();
            await ExecuteAsync(target, "DROP TABLE identity_broker.__ef_migrations_history");
        }
        output = new StringWriter();
        error = new StringWriter();
        Assert.Equal(1, await RunAgainstFixtureAsync(output, error));
        Assert.DoesNotContain(P1PostgresFreshnessCheck.FreshMarker, output.ToString(), StringComparison.Ordinal);

        // Case 3: Foundation Probe role exists without foundation_probe schema.
        await ResetTargetAsync();
        await SeedOperatorAndFakePrincipalsAsync(includeFoundation: true);
        await using (var target = new NpgsqlConnection(
            new NpgsqlConnectionStringBuilder(fixture.ConnectionString) { Database = "agentweaver" }.ConnectionString))
        {
            await target.OpenAsync();
            await ExecuteAsync(target, "DROP SCHEMA foundation_probe CASCADE");
        }
        output = new StringWriter();
        error = new StringWriter();
        Assert.Equal(1, await RunAgainstFixtureAsync(output, error));
        Assert.DoesNotContain(P1PostgresFreshnessCheck.FreshMarker, output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task CommandPathRejectsWrongAzureServerResourceIdWithIdenticalNames()
    {
        var tokenRequested = false;
        var output = new StringWriter();
        var error = new StringWriter();
        var wrongTargetJson = JsonSerializer.Serialize(new
        {
            subscriptionId = SubscriptionId,
            tenantId = TenantId,
            resourceGroup = "agentweaver",
            resourceGroupId = $"/subscriptions/{SubscriptionId}/resourceGroups/agentweaver",
            postgresServerId = "/subscriptions/11111111-1111-1111-1111-111111111111/resourceGroups/agentweaver/providers/Microsoft.DBforPostgreSQL/flexibleServers/agentweaver-pg",
            postgresHost = PostgresHost,
            operatorName = OperatorName,
            operatorObjectId = OperatorObjectId,
            foundationPrincipals = new
            {
                identityBrokerRuntimeObjectId = BrokerRuntimeOid,
                identityBrokerMigrationObjectId = BrokerMigrationOid,
                foundationProbeObjectId = ProbeOid,
            },
        });

        var exitCode = await P1PostgresFreshnessCheck.RunCommandAsync(
            ["--check-fresh", "--source-sha", FakeSourceSha, "--plan-sha256", PlanSha256],
            (_, _) => { tokenRequested = true; return Task.FromResult("token"); },
            localCommandRunner: (cmd, args) =>
                cmd == "node" && args.Length > 0 && args[0] == "scripts/azure/lib/p1-postgres-freshness-target.mjs"
                    ? Task.FromResult(wrongTargetJson)
                    : StubLocalRunner(cmd, args),
            output: output,
            error: error);

        Assert.Equal(1, exitCode);
        Assert.False(tokenRequested);
        Assert.DoesNotContain(P1PostgresFreshnessCheck.FreshMarker, output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task CommandPathRejectsWrongTargetDatabaseAndWrongOperatorIdentity()
    {
        await ResetTargetAsync();
        await SeedOperatorAndFakePrincipalsAsync(includeFoundation: false);
        await using (var admin = new NpgsqlConnection(fixture.ConnectionString))
        {
            await admin.OpenAsync();
            await ExecuteAsync(admin, "DROP DATABASE IF EXISTS wrong_target_db");
            await ExecuteAsync(admin, "CREATE DATABASE wrong_target_db");
            await ExecuteAsync(admin, $"ALTER DATABASE wrong_target_db OWNER TO \"{OperatorName}\"");
        }

        var output = new StringWriter();
        var error = new StringWriter();
        var wrongDbExit = await P1PostgresFreshnessCheck.RunCommandAsync(
            [
                "--check-fresh", "--source-sha", FakeSourceSha, "--plan-sha256", PlanSha256,
                "--approved-loopback",
            ],
            (_, _) => Task.FromResult("test-token"),
            dataSourceFactory: (endpoint, database, username, accessToken) =>
            {
                var builder = new NpgsqlConnectionStringBuilder(fixture.ConnectionString)
                {
                    Database = database == "agentweaver" ? "wrong_target_db" : database,
                    Username = username,
                    Password = accessToken,
                    ApplicationName = endpoint.TlsTargetHost,
                    Options = "-c default_transaction_read_only=on",
                };
                return new NpgsqlDataSourceBuilder(builder.ConnectionString).Build();
            },
            localCommandRunner: StubLocalRunner,
            output: output,
            error: error,
            principalFunction: "public.fake_aad_principals");

        Assert.Equal(1, wrongDbExit);
        Assert.DoesNotContain(P1PostgresFreshnessCheck.FreshMarker, output.ToString(), StringComparison.Ordinal);

        // Now test wrong Entra operator object ID in principal readback.
        await ResetTargetAsync();
        await SeedOperatorAndFakePrincipalsAsync(includeFoundation: false, wrongOperatorObjectId: true);

        output = new StringWriter();
        error = new StringWriter();
        var wrongIdentityExit = await RunAgainstFixtureAsync(output, error);

        Assert.Equal(1, wrongIdentityExit);
        Assert.DoesNotContain(P1PostgresFreshnessCheck.FreshMarker, output.ToString(), StringComparison.Ordinal);
    }

    private Task<int> RunAgainstFixtureAsync(StringWriter output, StringWriter error) =>
        P1PostgresFreshnessCheck.RunCommandAsync(
            [
                "--check-fresh", "--source-sha", FakeSourceSha, "--plan-sha256", PlanSha256,
                "--approved-loopback",
            ],
            (_, _) => Task.FromResult("test-token"),
            dataSourceFactory: (endpoint, database, username, accessToken) =>
            {
                Assert.Equal("127.0.0.1", endpoint.Host);
                Assert.Equal(PostgresHost, endpoint.TlsTargetHost);
                var builder = new NpgsqlConnectionStringBuilder(fixture.ConnectionString)
                {
                    Database = database,
                    Username = username,
                    Password = accessToken,
                    ApplicationName = endpoint.TlsTargetHost,
                    Options = "-c default_transaction_read_only=on",
                };
                return new NpgsqlDataSourceBuilder(builder.ConnectionString).Build();
            },
            localCommandRunner: StubLocalRunner,
            output: output,
            error: error,
            principalFunction: "public.fake_aad_principals");

    private async Task ResetTargetAsync()
    {
        await using var admin = new NpgsqlConnection(fixture.ConnectionString);
        await admin.OpenAsync();
        await ExecuteAsync(admin, """
            SELECT pg_terminate_backend(pid)
            FROM pg_stat_activity
            WHERE datname IN ('agentweaver', 'wrong_target_db') AND pid <> pg_backend_pid()
            """);
        await ExecuteAsync(admin, "DROP DATABASE IF EXISTS agentweaver");
        await ExecuteAsync(admin, "DROP DATABASE IF EXISTS wrong_target_db");
        NpgsqlConnection.ClearAllPools();
        await ExecuteAsync(admin, "DROP FUNCTION IF EXISTS public.fake_aad_principals(boolean)");

        var rolesToDrop = new[]
        {
            OperatorName,
            "agentweaver-id-identity-broker",
            "agentweaver-id-identity-broker-migration",
            "agentweaver-id-projects-config",
            "agentweaver-id-projects-config-migration",
            "agentweaver-id-p1-postgres-migration",
            "unexpected_peer_role",
        };
        foreach (var role in rolesToDrop)
            await ExecuteAsync(admin, $"DROP ROLE IF EXISTS \"{role}\"");

        await ExecuteAsync(admin, $"CREATE ROLE \"{OperatorName}\" LOGIN CREATEROLE PASSWORD 'test-token'");
        await ExecuteAsync(admin, $"CREATE DATABASE agentweaver OWNER \"{OperatorName}\"");
        await ExecuteAsync(admin, "REVOKE CONNECT, TEMPORARY ON DATABASE agentweaver FROM PUBLIC");
        await ExecuteAsync(admin, $"GRANT CONNECT ON DATABASE agentweaver TO \"{OperatorName}\" WITH GRANT OPTION");

        await using var target = new NpgsqlConnection(
            new NpgsqlConnectionStringBuilder(fixture.ConnectionString) { Database = "agentweaver" }.ConnectionString);
        await target.OpenAsync();
        await ExecuteAsync(target, "REVOKE CREATE ON SCHEMA public FROM PUBLIC");
    }

    private async Task SeedOperatorAndFakePrincipalsAsync(
        bool includeFoundation,
        bool wrongOperatorObjectId = false)
    {
        await using var admin = new NpgsqlConnection(fixture.ConnectionString);
        await admin.OpenAsync();

        var opObj = wrongOperatorObjectId
            ? "11111111-1111-1111-1111-111111111111"
            : OperatorObjectId;

        if (includeFoundation)
        {
            await ExecuteAsync(admin, "CREATE ROLE \"agentweaver-id-identity-broker\" LOGIN NOINHERIT");
            await ExecuteAsync(admin, "CREATE ROLE \"agentweaver-id-identity-broker-migration\" LOGIN NOINHERIT");
            await ExecuteAsync(admin, """
                DO $$
                BEGIN
                    IF NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'foundation_probe_runtime') THEN
                        CREATE ROLE foundation_probe_runtime LOGIN NOINHERIT;
                    ELSE
                        ALTER ROLE foundation_probe_runtime LOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION NOINHERIT NOBYPASSRLS;
                    END IF;
                END
                $$;
                """);

            await using var target = new NpgsqlConnection(
                new NpgsqlConnectionStringBuilder(fixture.ConnectionString) { Database = "agentweaver" }.ConnectionString);
            await target.OpenAsync();
            await ExecuteAsync(target, "CREATE SCHEMA identity_broker AUTHORIZATION \"agentweaver-id-identity-broker-migration\"");
            await ExecuteAsync(target, "REVOKE ALL ON SCHEMA identity_broker FROM PUBLIC");
            await ExecuteAsync(target, "GRANT USAGE ON SCHEMA identity_broker TO \"agentweaver-id-identity-broker\"");
            await ExecuteAsync(target, """
                CREATE TABLE identity_broker.__ef_migrations_history (
                    "MigrationId" character varying(150) PRIMARY KEY,
                    "ProductVersion" character varying(32) NOT NULL
                )
                """);
            await ExecuteAsync(target, "ALTER TABLE identity_broker.__ef_migrations_history OWNER TO \"agentweaver-id-identity-broker-migration\"");

            await ExecuteAsync(target, $"CREATE SCHEMA foundation_probe AUTHORIZATION \"{OperatorName}\"");
            await ExecuteAsync(target, "REVOKE ALL ON SCHEMA foundation_probe FROM PUBLIC");
            await ExecuteAsync(target, "GRANT USAGE ON SCHEMA foundation_probe TO foundation_probe_runtime");
            await ExecuteAsync(target, """
                CREATE TABLE foundation_probe.outbox_schema_migrations (
                    version integer PRIMARY KEY,
                    applied_at timestamptz NOT NULL DEFAULT clock_timestamp()
                )
                """);
            await ExecuteAsync(target, """
                CREATE TABLE foundation_probe.probe_effects (
                    effect_id uuid PRIMARY KEY
                )
                """);
        }

        var rows = new StringBuilder();
        rows.Append($"SELECT '{OperatorName}'::text, 'user'::text, '{opObj}'::text, '{TenantId}'::text, false, true");
        if (includeFoundation)
        {
            rows.Append($" UNION ALL SELECT 'agentweaver-id-identity-broker'::text, 'service'::text, '{BrokerRuntimeOid}'::text, '{TenantId}'::text, false, false");
            rows.Append($" UNION ALL SELECT 'agentweaver-id-identity-broker-migration'::text, 'service'::text, '{BrokerMigrationOid}'::text, '{TenantId}'::text, false, false");
            rows.Append($" UNION ALL SELECT 'foundation_probe_runtime'::text, 'service'::text, '{ProbeOid}'::text, '{TenantId}'::text, false, false");
        }

        await ExecuteAsync(admin, $"""
            CREATE FUNCTION public.fake_aad_principals(boolean)
            RETURNS TABLE(
                role_name text,
                principal_type text,
                object_id text,
                tenant_id text,
                is_mfa boolean,
                is_admin boolean)
            LANGUAGE sql
            STABLE
            AS $$ {rows} $$
            """);
    }

    private static Task<string> StubLocalRunner(string command, string[] args)
    {
        if (command == "git")
        {
            return args[0] switch
            {
                "status" => Task.FromResult(string.Empty),
                "rev-parse" => Task.FromResult(FakeSourceSha),
                _ => throw new InvalidOperationException($"Unexpected git command: {string.Join(' ', args)}"),
            };
        }
        if (command == "node" && args.Length == 2 && args[0] == "scripts/azure/lib/p1-postgres-plan.mjs")
            return Task.FromResult(PlanJson);
        if (command == "node" && args.Length > 0 && args[0] == "scripts/azure/lib/p1-postgres-freshness-target.mjs")
        {
            return Task.FromResult(JsonSerializer.Serialize(new
            {
                subscriptionId = SubscriptionId,
                tenantId = TenantId,
                resourceGroup = "agentweaver",
                resourceGroupId = $"/subscriptions/{SubscriptionId}/resourceGroups/agentweaver",
                postgresServerId = $"/subscriptions/{SubscriptionId}/resourceGroups/agentweaver/providers/Microsoft.DBforPostgreSQL/flexibleServers/agentweaver-pg",
                postgresHost = PostgresHost,
                operatorName = OperatorName,
                operatorObjectId = OperatorObjectId,
                foundationPrincipals = new
                {
                    identityBrokerRuntimeObjectId = BrokerRuntimeOid,
                    identityBrokerMigrationObjectId = BrokerMigrationOid,
                    foundationProbeObjectId = ProbeOid,
                },
            }));
        }

        throw new InvalidOperationException($"Unexpected local command: {command}");
    }

    private static int ReserveUnusedLoopbackPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static string BuildFixturePlanJson()
    {
        var repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        var planFile = Path.Combine(repoRoot, "scripts", "azure", "lib", "p1-postgres-plan.json");
        return File.ReadAllText(planFile);
    }

    private static async Task ExecuteAsync(NpgsqlConnection connection, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }
}
