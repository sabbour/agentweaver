using System.Data;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Agentweaver.Environment;
using Agentweaver.EventsAndSessions;
using Agentweaver.Knowledge;
using Agentweaver.Orchestrator;
using Npgsql;
using NpgsqlTypes;

namespace Agentweaver.P1PostgresInitializer;

internal sealed record CheckFreshOptions(
    string SourceSha,
    string PlanSha256,
    bool UseApprovedLoopback,
    int? ApprovedLoopbackPort);

internal sealed record FreshnessEndpoint(
    string Host,
    int Port,
    string TlsTargetHost,
    bool UsedApprovedLoopback);

internal sealed record VerifiedFoundationPrincipals(
    string? IdentityBrokerRuntimeObjectId,
    string? IdentityBrokerMigrationObjectId,
    string? FoundationProbeObjectId);

internal sealed record VerifiedAzureTarget(
    string SubscriptionId,
    string TenantId,
    string ResourceGroup,
    string ResourceGroupId,
    string PostgresServerId,
    string PostgresHost,
    string OperatorName,
    string OperatorObjectId,
    VerifiedFoundationPrincipals FoundationPrincipals);

internal sealed record FoundationRoleState(
    string Role,
    bool Exists,
    bool LeastPrivilege,
    string? ObjectId,
    string? PrincipalType,
    string? TenantId);

internal sealed record FreshnessCheckReport(
    string Mode,
    bool Fresh,
    bool Writes,
    bool ReadOnlyInputOnly,
    string SourceSha,
    string PlanSha256,
    string SubscriptionId,
    string ResourceGroup,
    string ResourceGroupId,
    string PostgresServerId,
    string PostgresHost,
    string ConnectionHost,
    int ConnectionPort,
    string SslMode,
    string GssEncryptionMode,
    string Database,
    string Operator,
    string[] AllowedExtensions,
    string[] AllowedFoundationRoles,
    string[] AllowedFoundationSchemas,
    string[] ObservedFoundationRoles,
    string[] ObservedFoundationSchemas);

/// <summary>Runs the standalone read-only PostgreSQL freshness preflight check.</summary>
internal static class P1PostgresFreshnessCheck
{
    internal const string FreshMarker = "P1_POSTGRES_TARGET_FRESH writes=false";
    internal static readonly string[] AllowedSystemRoles = ["postgres", "azuresu", "azure_pg_admin"];
    internal static readonly string[] AllowedSystemSchemas = ["information_schema", "public"];
    internal static readonly string[] AllowedFoundationSchemas = ["identity_broker", "foundation_probe"];
    internal static readonly string[] AllowedExtensions = ["plpgsql"];

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    /// <summary>Returns the documented foundation prerequisite principals allowed on a fresh target.</summary>
    internal static string[] AllowedFoundationRoles(string resourceGroup) =>
    [
        $"{resourceGroup}-id-identity-broker",
        $"{resourceGroup}-id-identity-broker-migration",
        "foundation_probe_runtime",
    ];

    /// <summary>Parses exact CLI arguments for --check-fresh and rejects unknown or partial forms.</summary>
    internal static CheckFreshOptions ParseArgs(string[] args)
    {
        var baseShape = args.Length >= 5 && args[0] == "--check-fresh" &&
            args[1] == "--source-sha" && args[3] == "--plan-sha256";
        var validLoopback = args.Length == 5 ||
            (args.Length == 6 && args[5] == "--approved-loopback") ||
            (args.Length == 7 && args[5] == "--approved-loopback-port");
        if (!baseShape || !validLoopback)
            throw new ArgumentException(
                "Use --check-fresh --source-sha SHA --plan-sha256 SHA256 [--approved-loopback | --approved-loopback-port PORT].");

        var sourceSha = args[2];
        var planSha256 = args[4];
        if (!Regex.IsMatch(sourceSha, "^[0-9a-f]{40}$") ||
            !Regex.IsMatch(planSha256, "^[0-9a-f]{64}$"))
            throw new ArgumentException("Full lowercase source and plan hashes are required.");

        int? loopbackPort = null;
        if (args.Length == 7)
        {
            if (!Regex.IsMatch(args[6], "^[1-9][0-9]{0,4}$") ||
                !int.TryParse(args[6], NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) ||
                parsed is < 1 or > 65535)
                throw new ArgumentException("The approved loopback port must be an integer between 1 and 65535.");
            loopbackPort = parsed;
        }

        return new CheckFreshOptions(
            sourceSha,
            planSha256,
            UseApprovedLoopback: args.Length == 6 || loopbackPort is not null,
            ApprovedLoopbackPort: loopbackPort);
    }

    /// <summary>Resolves either the direct reviewed hostname endpoint or an explicit approved loopback endpoint.</summary>
    internal static FreshnessEndpoint ResolveEndpoint(TargetPlan target, CheckFreshOptions options)
    {
        if (string.IsNullOrWhiteSpace(target.PostgresHost) ||
            target.Database != "agentweaver" ||
            string.IsNullOrWhiteSpace(target.OperatorName) ||
            !Guid.TryParseExact(target.SubscriptionId, "D", out _) ||
            !Guid.TryParseExact(target.TenantId, "D", out _) ||
            !Guid.TryParseExact(target.OperatorObjectId, "D", out _))
            throw new InvalidOperationException("The source plan target identity is incomplete or invalid.");

        if (!options.UseApprovedLoopback)
            return new FreshnessEndpoint(target.PostgresHost, 5432, target.PostgresHost, false);

        if (target.ConnectionHost != "127.0.0.1")
            throw new InvalidOperationException("Approved loopback requires the tracked 127.0.0.1 loopback host.");

        var port = options.ApprovedLoopbackPort ?? target.ConnectionPort;
        if (port is < 1 or > 65535)
            throw new InvalidOperationException("The approved loopback port is out of range.");

        return new FreshnessEndpoint(target.ConnectionHost, port, target.PostgresHost, true);
    }

    /// <summary>Builds connection settings with VerifyFull TLS, disabled GSS, and read-only session defaults.</summary>
    internal static NpgsqlConnectionStringBuilder BuildConnectionStringBuilder(
        FreshnessEndpoint endpoint,
        string database,
        string operatorName,
        string accessToken) =>
        new()
        {
            Host = endpoint.Host,
            Port = endpoint.Port,
            Database = database,
            Username = operatorName,
            Password = accessToken,
            SslMode = SslMode.VerifyFull,
            GssEncryptionMode = GssEncryptionMode.Disable,
            Timeout = 30,
            CommandTimeout = 60,
            ApplicationName = "agentweaver-p1-postgres-freshness-check",
            Options = "-c default_transaction_read_only=on",
        };

    /// <summary>Creates a read-only VerifyFull NpgsqlDataSource bound to the reviewed TLS hostname.</summary>
    internal static NpgsqlDataSource CreateReadOnlyDataSource(
        FreshnessEndpoint endpoint,
        string database,
        string operatorName,
        string accessToken)
    {
        var settings = BuildConnectionStringBuilder(endpoint, database, operatorName, accessToken);
        var builder = new NpgsqlDataSourceBuilder(settings.ConnectionString);
        builder.UseSslClientAuthenticationOptionsCallback(options => options.TargetHost = endpoint.TlsTargetHost);
        return builder.Build();
    }

    /// <summary>Runs the full --check-fresh command path with injectable local command, token, and data-source dependencies.</summary>
    internal static async Task<int> RunCommandAsync(
        string[] args,
        Func<string, CancellationToken, Task<string>> tokenProvider,
        Func<FreshnessEndpoint, string, string, string, NpgsqlDataSource>? dataSourceFactory = null,
        Func<string, string[], Task<string>>? localCommandRunner = null,
        Func<string, string?>? environmentReader = null,
        TextWriter? output = null,
        TextWriter? error = null,
        string principalFunction = InitializerChecks.AadPrincipalFunction,
        CancellationToken cancellationToken = default)
    {
        output ??= Console.Out;
        error ??= Console.Error;
        dataSourceFactory ??= CreateReadOnlyDataSource;
        environmentReader ??= System.Environment.GetEnvironmentVariable;
        localCommandRunner ??= RunLocalCommandAsync;

        try
        {
            var options = ParseArgs(args);

            var worktreeStatus = await localCommandRunner("git", ["status", "--porcelain", "--untracked-files=all"])
                .ConfigureAwait(false);
            var statusEntries = worktreeStatus.Split('\n', StringSplitOptions.RemoveEmptyEntries);
            var invalidStatus = statusEntries.Any(line =>
                !line.StartsWith("?? Temp/", StringComparison.Ordinal) &&
                !line.StartsWith("?? Temp\\", StringComparison.Ordinal));
            if (invalidStatus ||
                await localCommandRunner("git", ["rev-parse", "HEAD"]).ConfigureAwait(false) != options.SourceSha ||
                await localCommandRunner("git", ["rev-parse", "origin/v1"]).ConfigureAwait(false) != options.SourceSha)
                throw new InvalidOperationException(
                    "Freshness check requires the clean, locally fetched, reviewed current v1 tip.");

            var planJson = await localCommandRunner("node", ["scripts/azure/lib/p1-postgres-plan.mjs", "--json"])
                .ConfigureAwait(false);
            var planHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(planJson))).ToLowerInvariant();
            if (planHash != options.PlanSha256)
                throw new InvalidOperationException("The reviewed plan hash differs from the exact source plan.");

            var plan = JsonSerializer.Deserialize<PostgresPlan>(planJson, JsonOptions)
                ?? throw new InvalidOperationException("The exact source plan is missing.");
            var installTarget = environmentReader("AGENTWEAVER_INSTALL_TARGET") ?? "agentweaver";
            if (plan.Target.ResourceGroup != installTarget)
                throw new InvalidOperationException("The source plan does not match the selected install target.");

            InitializerChecks.AssertMigrationCatalog(plan.CoreVersions, CoordinationOwnerMigrator.SupportedVersions,
                null, "Core/Orchestrator");
            InitializerChecks.AssertMigrationCatalog(plan.EventsVersions, EventsAndSessionsMigrator.SupportedVersions,
                null, "Events");
            InitializerChecks.AssertMigrationCatalog(plan.EnvironmentVersions,
                EnvironmentMigrator.SupportedVersions, null, "Environment");
            InitializerChecks.AssertPrincipalObjectIds(plan.Services);
            InitializerChecks.AssertMutationDenialPlan(plan.Services);
            InitializerChecks.AssertColumnUpdatePlan(plan.Services);
            InitializerChecks.AssertOwnerOnlyObjectPlan(plan.Services);

            var endpoint = ResolveEndpoint(plan.Target, options);

            var azureTargetJson = await localCommandRunner("node", [
                "scripts/azure/lib/p1-postgres-freshness-target.mjs",
                "--resource-group", plan.Target.ResourceGroup,
                "--subscription-id", plan.Target.SubscriptionId!,
                "--tenant-id", plan.Target.TenantId,
                "--postgres-host", plan.Target.PostgresHost,
                "--operator-name", plan.Target.OperatorName,
                "--operator-object-id", plan.Target.OperatorObjectId,
            ]).ConfigureAwait(false);
            var verifiedTarget = JsonSerializer.Deserialize<VerifiedAzureTarget>(azureTargetJson, JsonOptions)
                ?? throw new InvalidOperationException("The Azure target verification returned no result.");
            AssertVerifiedAzureTarget(plan.Target, verifiedTarget);

            var token = await tokenProvider(plan.Target.TenantId, cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(token))
                throw new InvalidOperationException("The tenant-bound Azure CLI credential returned an empty token.");

            await using var principalSource = dataSourceFactory(
                endpoint, "postgres", plan.Target.OperatorName, token);
            await using var principalConnection = await principalSource.OpenConnectionAsync(cancellationToken)
                .ConfigureAwait(false);

            await using var targetSource = dataSourceFactory(
                endpoint, plan.Target.Database, plan.Target.OperatorName, token);
            await using var targetConnection = await targetSource.OpenConnectionAsync(cancellationToken)
                .ConfigureAwait(false);

            var report = await VerifyFreshTargetAsync(
                principalConnection,
                targetConnection,
                plan,
                verifiedTarget,
                options.SourceSha,
                planHash,
                endpoint,
                cancellationToken,
                principalFunction).ConfigureAwait(false);

            await output.WriteLineAsync(JsonSerializer.Serialize(report, new JsonSerializerOptions
            {
                PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
                WriteIndented = true,
            })).ConfigureAwait(false);
            await output.WriteLineAsync(FreshMarker).ConfigureAwait(false);
            return 0;
        }
        catch (Exception ex)
        {
            await InitializerChecks.ReportFailureAsync(
                ex,
                "(none: read-only freshness check wrote no receipt)",
                _ => Task.CompletedTask,
                error,
                ex is PostgresException postgres ? postgres.SqlState : null).ConfigureAwait(false);
            return 1;
        }
    }

    internal static void AssertVerifiedAzureTarget(TargetPlan target, VerifiedAzureTarget verified)
    {
        var expectedGroupId = $"/subscriptions/{target.SubscriptionId}/resourceGroups/{target.ResourceGroup}";
        var expectedServerId =
            $"{expectedGroupId}/providers/Microsoft.DBforPostgreSQL/flexibleServers/{target.ResourceGroup}-pg";
        if (!string.Equals(verified.SubscriptionId, target.SubscriptionId, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(verified.TenantId, target.TenantId, StringComparison.OrdinalIgnoreCase) ||
            verified.ResourceGroup != target.ResourceGroup ||
            !string.Equals(verified.ResourceGroupId, expectedGroupId, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(verified.PostgresServerId, expectedServerId, StringComparison.OrdinalIgnoreCase) ||
            verified.PostgresHost != target.PostgresHost ||
            verified.OperatorName != target.OperatorName ||
            !string.Equals(verified.OperatorObjectId, target.OperatorObjectId, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(
                "The observed Azure target resource ID or endpoint does not match the exact reviewed plan.");
    }

    /// <summary>Verifies target identity, preflight boundary, foundation baselines, and absence of partial P1 state.</summary>
    internal static async Task<FreshnessCheckReport> VerifyFreshTargetAsync(
        NpgsqlConnection principalConnection,
        NpgsqlConnection targetConnection,
        PostgresPlan plan,
        VerifiedAzureTarget verifiedTarget,
        string sourceSha,
        string planHash,
        FreshnessEndpoint endpoint,
        CancellationToken cancellationToken,
        string principalFunction = InitializerChecks.AadPrincipalFunction)
    {
        var foundationRoles = AllowedFoundationRoles(plan.Target.ResourceGroup);
        var allowedRoles = AllowedSystemRoles
            .Concat([plan.Target.OperatorName])
            .Concat(foundationRoles)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        var allowedSchemas = AllowedSystemSchemas
            .Concat(AllowedFoundationSchemas)
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        uint verifiedOperatorOid;
        FoundationRoleState[] foundationRoleStates;
        await using (var principalTx = await BeginExplicitReadOnlyTransactionAsync(principalConnection, cancellationToken)
            .ConfigureAwait(false))
        {
            await using (var identity = new NpgsqlCommand($"""
                SELECT current_database() = 'postgres' AND current_user = @operator
                  AND EXISTS (
                    SELECT 1 FROM {principalFunction}(false)
                      AS p(role_name, principal_type, object_id, tenant_id, is_mfa, is_admin)
                    WHERE p.role_name::text = @operator AND lower(p.object_id::text) = lower(@object)
                      AND p.principal_type = 'user' AND lower(p.tenant_id::text) = lower(@tenant))
                """, principalConnection, principalTx))
            {
                identity.Parameters.AddWithValue("operator", plan.Target.OperatorName);
                identity.Parameters.AddWithValue("object", plan.Target.OperatorObjectId);
                identity.Parameters.AddWithValue("tenant", plan.Target.TenantId);
                if (await identity.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not true)
                    throw new InvalidOperationException(
                        "The connection is not the exact existing operator on postgres.");
            }

            verifiedOperatorOid = await ReadJsonAsync<uint>(principalConnection, principalTx,
                "SELECT to_jsonb(oid::bigint)::text FROM pg_catalog.pg_roles WHERE rolname = @operator",
                cancellationToken, new NpgsqlParameter("operator", plan.Target.OperatorName)).ConfigureAwait(false);
            if (verifiedOperatorOid == 0)
                throw new InvalidOperationException("The verified operator role OID could not be resolved.");

            var unexpectedRoles = await ReadJsonAsync<string[]>(principalConnection, principalTx, """
                SELECT COALESCE(jsonb_agg(rolname ORDER BY rolname COLLATE "C"), '[]'::jsonb)::text
                FROM pg_catalog.pg_roles
                WHERE rolname NOT LIKE 'pg\_%' ESCAPE '\'
                  AND rolname <> ALL(@allowed_roles)
                """, cancellationToken, new NpgsqlParameter("allowed_roles", allowedRoles)).ConfigureAwait(false);
            if (unexpectedRoles.Length > 0)
                throw new InvalidOperationException(
                    $"Target is not fresh: unexpected PostgreSQL roles exist ({string.Join(", ", unexpectedRoles)}).");

            var unexpectedPrincipals = await ReadJsonAsync<string[]>(principalConnection, principalTx, $"""
                SELECT COALESCE(jsonb_agg(p.role_name::text ORDER BY p.role_name::text COLLATE "C"), '[]'::jsonb)::text
                FROM {principalFunction}(false)
                  AS p(role_name, principal_type, object_id, tenant_id, is_mfa, is_admin)
                WHERE NOT (
                    (p.role_name::text = @operator
                     AND lower(p.object_id::text) = lower(@object)
                     AND p.principal_type = 'user'
                     AND lower(p.tenant_id::text) = lower(@tenant))
                    OR
                    (p.role_name::text = ANY(@foundation_roles)
                     AND p.principal_type = 'service'
                     AND lower(p.tenant_id::text) = lower(@tenant))
                )
                """, cancellationToken,
                new NpgsqlParameter("operator", plan.Target.OperatorName),
                new NpgsqlParameter("object", plan.Target.OperatorObjectId),
                new NpgsqlParameter("tenant", plan.Target.TenantId),
                new NpgsqlParameter("foundation_roles", foundationRoles)).ConfigureAwait(false);
            if (unexpectedPrincipals.Length > 0)
                throw new InvalidOperationException(
                    $"Target is not fresh: unexpected Entra principals exist ({string.Join(", ", unexpectedPrincipals)}).");

            foundationRoleStates = await ReadJsonAsync<FoundationRoleState[]>(principalConnection, principalTx, $"""
                SELECT COALESCE(jsonb_agg(jsonb_build_object(
                    'role', expected.role_name,
                    'exists', r.oid IS NOT NULL,
                    'leastPrivilege', COALESCE(
                        r.rolcanlogin AND NOT r.rolsuper AND NOT r.rolcreatedb AND NOT r.rolcreaterole
                        AND NOT r.rolreplication AND NOT r.rolinherit AND NOT r.rolbypassrls
                        AND NOT EXISTS (
                            SELECT 1 FROM pg_catalog.pg_auth_members m
                            JOIN pg_catalog.pg_roles admin_role ON admin_role.oid = m.roleid
                            WHERE m.member = r.oid AND admin_role.rolname = 'azure_pg_admin'),
                        false),
                    'objectId', p.object_id,
                    'principalType', p.principal_type,
                    'tenantId', p.tenant_id)
                    ORDER BY expected.role_name COLLATE "C"), '[]'::jsonb)::text
                FROM unnest(@foundation_roles) AS expected(role_name)
                LEFT JOIN pg_catalog.pg_roles r ON r.rolname = expected.role_name
                LEFT JOIN {principalFunction}(false)
                  AS p(role_name, principal_type, object_id, tenant_id, is_mfa, is_admin)
                  ON p.role_name::text = expected.role_name
                """, cancellationToken, new NpgsqlParameter("foundation_roles", foundationRoles)).ConfigureAwait(false);

            await principalTx.RollbackAsync(cancellationToken).ConfigureAwait(false);
        }

        string[] observedFoundationSchemas;
        await using (var targetTx = await BeginExplicitReadOnlyTransactionAsync(targetConnection, cancellationToken)
            .ConfigureAwait(false))
        {
            await using (var dbCheck = new NpgsqlCommand("""
                SELECT current_database() = @database
                   AND current_user = @operator
                   AND EXISTS (
                     SELECT 1 FROM pg_catalog.pg_roles r
                     WHERE r.rolname = @operator AND r.oid = @operator_oid)
                """, targetConnection, targetTx))
            {
                dbCheck.Parameters.AddWithValue("database", plan.Target.Database);
                dbCheck.Parameters.AddWithValue("operator", plan.Target.OperatorName);
                dbCheck.Parameters.AddWithValue("operator_oid", NpgsqlDbType.Oid, verifiedOperatorOid);
                if (await dbCheck.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not true)
                    throw new InvalidOperationException(
                        "The connection does not match the exact target database and verified operator role.");
            }

            var existingBoundary = await ReadJsonAsync<ExistingBoundary>(targetConnection, targetTx,
                InitializerChecks.ExistingBoundaryQuery, cancellationToken,
                new NpgsqlParameter("schemas", plan.Services.Select(item => item.Schema).ToArray())).ConfigureAwait(false);
            var preflight = await ReadJsonAsync<PreflightSnapshot>(targetConnection, targetTx,
                InitializerChecks.PreflightQuery, cancellationToken).ConfigureAwait(false);
            if (preflight.OperatorOid != verifiedOperatorOid)
                throw new InvalidOperationException(
                    "The target database operator OID differs from the verified source operator.");
            InitializerChecks.AssertPreflight(preflight with { Boundary = existingBoundary });

            var unexpectedSchemas = await ReadJsonAsync<string[]>(targetConnection, targetTx, """
                SELECT COALESCE(jsonb_agg(nspname ORDER BY nspname COLLATE "C"), '[]'::jsonb)::text
                FROM pg_catalog.pg_namespace
                WHERE nspname NOT LIKE 'pg\_%' ESCAPE '\'
                  AND nspname <> ALL(@allowed_schemas)
                """, cancellationToken, new NpgsqlParameter("allowed_schemas", allowedSchemas)).ConfigureAwait(false);
            if (unexpectedSchemas.Length > 0)
                throw new InvalidOperationException(
                    $"Target is not fresh: unexpected schemas exist ({string.Join(", ", unexpectedSchemas)}).");

            var unexpectedExtensions = await ReadJsonAsync<string[]>(targetConnection, targetTx, """
                SELECT COALESCE(jsonb_agg(extname ORDER BY extname COLLATE "C"), '[]'::jsonb)::text
                FROM pg_catalog.pg_extension
                WHERE extname <> ALL(@allowed_extensions)
                """, cancellationToken, new NpgsqlParameter("allowed_extensions", AllowedExtensions)).ConfigureAwait(false);
            if (unexpectedExtensions.Length > 0)
                throw new InvalidOperationException(
                    $"Target is not fresh: unexpected extensions exist ({string.Join(", ", unexpectedExtensions)}).");

            var unexpectedPublicRelations = await ReadJsonAsync<string[]>(targetConnection, targetTx, """
                SELECT COALESCE(jsonb_agg(c.relname ORDER BY c.relname COLLATE "C"), '[]'::jsonb)::text
                FROM pg_catalog.pg_class c
                JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace
                WHERE n.nspname = 'public'
                  AND c.relkind IN ('r', 'p', 'v', 'm', 'f', 'S', 'c')
                  AND NOT EXISTS (
                    SELECT 1 FROM pg_catalog.pg_depend d
                    WHERE d.classid = 'pg_catalog.pg_class'::regclass
                      AND d.objid = c.oid AND d.deptype = 'e')
                """, cancellationToken).ConfigureAwait(false);
            if (unexpectedPublicRelations.Length > 0)
                throw new InvalidOperationException(
                    $"Target is not fresh: unexpected relations exist in public ({string.Join(", ", unexpectedPublicRelations)}).");

            var unexpectedPublicFunctions = await ReadJsonAsync<string[]>(targetConnection, targetTx, """
                SELECT COALESCE(jsonb_agg(p.proname ORDER BY p.proname COLLATE "C"), '[]'::jsonb)::text
                FROM pg_catalog.pg_proc p
                JOIN pg_catalog.pg_namespace n ON n.oid = p.pronamespace
                WHERE n.nspname = 'public'
                  AND NOT EXISTS (
                    SELECT 1 FROM pg_catalog.pg_depend d
                    WHERE d.classid = 'pg_catalog.pg_proc'::regclass
                      AND d.objid = p.oid AND d.deptype = 'e')
                """, cancellationToken).ConfigureAwait(false);
            if (unexpectedPublicFunctions.Length > 0)
                throw new InvalidOperationException(
                    $"Target is not fresh: unexpected functions exist in public ({string.Join(", ", unexpectedPublicFunctions)}).");

            var unexpectedPublicTypes = await ReadJsonAsync<string[]>(targetConnection, targetTx, """
                SELECT COALESCE(jsonb_agg(t.typname ORDER BY t.typname COLLATE "C"), '[]'::jsonb)::text
                FROM pg_catalog.pg_type t
                JOIN pg_catalog.pg_namespace n ON n.oid = t.typnamespace
                WHERE n.nspname = 'public'
                  AND t.typrelid = 0
                  AND t.typelem = 0
                  AND NOT EXISTS (
                    SELECT 1 FROM pg_catalog.pg_depend d
                    WHERE d.classid = 'pg_catalog.pg_type'::regclass
                      AND d.objid = t.oid AND d.deptype = 'e')
                """, cancellationToken).ConfigureAwait(false);
            if (unexpectedPublicTypes.Length > 0)
                throw new InvalidOperationException(
                    $"Target is not fresh: unexpected types or domains exist in public ({string.Join(", ", unexpectedPublicTypes)}).");

            observedFoundationSchemas = await ReadJsonAsync<string[]>(targetConnection, targetTx, """
                SELECT COALESCE(jsonb_agg(nspname ORDER BY nspname COLLATE "C"), '[]'::jsonb)::text
                FROM pg_catalog.pg_namespace
                WHERE nspname = ANY(@foundation_schemas)
                """, cancellationToken, new NpgsqlParameter("foundation_schemas", AllowedFoundationSchemas)).ConfigureAwait(false);

            await VerifyFoundationComponentCompletenessAsync(
                targetConnection,
                targetTx,
                plan.Target,
                verifiedTarget.FoundationPrincipals,
                foundationRoleStates,
                observedFoundationSchemas,
                cancellationToken).ConfigureAwait(false);

            await targetTx.RollbackAsync(cancellationToken).ConfigureAwait(false);
        }

        return new FreshnessCheckReport(
            Mode: "check-fresh",
            Fresh: true,
            Writes: false,
            ReadOnlyInputOnly: true,
            SourceSha: sourceSha,
            PlanSha256: planHash,
            SubscriptionId: verifiedTarget.SubscriptionId,
            ResourceGroup: verifiedTarget.ResourceGroup,
            ResourceGroupId: verifiedTarget.ResourceGroupId,
            PostgresServerId: verifiedTarget.PostgresServerId,
            PostgresHost: verifiedTarget.PostgresHost,
            ConnectionHost: endpoint.Host,
            ConnectionPort: endpoint.Port,
            SslMode: "VerifyFull",
            GssEncryptionMode: "Disable",
            Database: plan.Target.Database,
            Operator: plan.Target.OperatorName,
            AllowedExtensions: AllowedExtensions,
            AllowedFoundationRoles: foundationRoles,
            AllowedFoundationSchemas: AllowedFoundationSchemas,
            ObservedFoundationRoles: foundationRoleStates.Where(item => item.Exists).Select(item => item.Role).ToArray(),
            ObservedFoundationSchemas: observedFoundationSchemas);
    }

    private static async Task VerifyFoundationComponentCompletenessAsync(
        NpgsqlConnection targetConnection,
        NpgsqlTransaction targetTx,
        TargetPlan target,
        VerifiedFoundationPrincipals azurePrincipals,
        FoundationRoleState[] roleStates,
        string[] observedSchemas,
        CancellationToken cancellationToken)
    {
        var brokerRuntimeName = $"{target.ResourceGroup}-id-identity-broker";
        var brokerMigrationName = $"{target.ResourceGroup}-id-identity-broker-migration";
        var brokerRuntime = roleStates.Single(item => item.Role == brokerRuntimeName);
        var brokerMigration = roleStates.Single(item => item.Role == brokerMigrationName);
        var brokerSchemaExists = observedSchemas.Contains("identity_broker", StringComparer.Ordinal);

        if (brokerRuntime.Exists || brokerMigration.Exists || brokerSchemaExists)
        {
            if (!brokerRuntime.Exists || !brokerMigration.Exists || !brokerSchemaExists)
                throw new InvalidOperationException(
                    "Target is not fresh: Identity Broker foundation state is partial (roles and schema must all be present).");

            AssertFoundationPrincipal(brokerRuntime, azurePrincipals.IdentityBrokerRuntimeObjectId, target.TenantId);
            AssertFoundationPrincipal(brokerMigration, azurePrincipals.IdentityBrokerMigrationObjectId, target.TenantId);

            await using var brokerCheck = new NpgsqlCommand("""
                SELECT EXISTS (
                    SELECT 1 FROM pg_catalog.pg_namespace n
                    JOIN pg_catalog.pg_roles owner_role ON owner_role.oid = n.nspowner
                    JOIN pg_catalog.pg_roles runtime_role ON runtime_role.rolname = @runtime_role
                    WHERE n.nspname = 'identity_broker'
                      AND owner_role.rolname = @migration_role
                      AND EXISTS (
                        SELECT 1 FROM pg_catalog.aclexplode(coalesce(n.nspacl, pg_catalog.acldefault('n', n.nspowner))) a
                        WHERE a.grantee = runtime_role.oid AND a.privilege_type = 'USAGE')
                      AND NOT EXISTS (
                        SELECT 1 FROM pg_catalog.aclexplode(coalesce(n.nspacl, pg_catalog.acldefault('n', n.nspowner))) a
                        WHERE a.grantee = runtime_role.oid AND a.privilege_type = 'CREATE')
                      AND EXISTS (
                        SELECT 1 FROM pg_catalog.pg_class c
                        WHERE c.relnamespace = n.oid AND c.relname = '__ef_migrations_history'
                          AND c.relkind IN ('r', 'p')))
                """, targetConnection, targetTx);
            brokerCheck.Parameters.AddWithValue("migration_role", brokerMigrationName);
            brokerCheck.Parameters.AddWithValue("runtime_role", brokerRuntimeName);
            if (await brokerCheck.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not true)
                throw new InvalidOperationException(
                    "Target is not fresh: Identity Broker schema ownership, privileges, or migration history is incomplete.");
        }

        const string probeRoleName = "foundation_probe_runtime";
        var probeRole = roleStates.Single(item => item.Role == probeRoleName);
        var probeSchemaExists = observedSchemas.Contains("foundation_probe", StringComparer.Ordinal);

        if (probeRole.Exists || probeSchemaExists)
        {
            if (target.ResourceGroup != "agentweaver")
                throw new InvalidOperationException(
                    "Target is not fresh: Foundation Probe is not supported on separate targets.");
            if (!probeRole.Exists || !probeSchemaExists)
                throw new InvalidOperationException(
                    "Target is not fresh: Foundation Probe state is partial (role and schema must both be present).");

            AssertFoundationPrincipal(probeRole, azurePrincipals.FoundationProbeObjectId, target.TenantId);

            await using var probeCheck = new NpgsqlCommand("""
                SELECT EXISTS (
                    SELECT 1 FROM pg_catalog.pg_namespace n
                    JOIN pg_catalog.pg_roles owner_role ON owner_role.oid = n.nspowner
                    JOIN pg_catalog.pg_roles probe_role ON probe_role.rolname = @probe_role
                    WHERE n.nspname = 'foundation_probe'
                      AND owner_role.rolname = @operator
                      AND EXISTS (
                        SELECT 1 FROM pg_catalog.aclexplode(coalesce(n.nspacl, pg_catalog.acldefault('n', n.nspowner))) a
                        WHERE a.grantee = probe_role.oid AND a.privilege_type = 'USAGE')
                      AND NOT EXISTS (
                        SELECT 1 FROM pg_catalog.aclexplode(coalesce(n.nspacl, pg_catalog.acldefault('n', n.nspowner))) a
                        WHERE a.grantee = probe_role.oid AND a.privilege_type = 'CREATE')
                      AND EXISTS (
                        SELECT 1 FROM pg_catalog.pg_class c
                        WHERE c.relnamespace = n.oid AND c.relname = 'outbox_schema_migrations'
                          AND c.relkind IN ('r', 'p'))
                      AND EXISTS (
                        SELECT 1 FROM pg_catalog.pg_class c
                        WHERE c.relnamespace = n.oid AND c.relname = 'probe_effects'
                          AND c.relkind IN ('r', 'p')))
                """, targetConnection, targetTx);
            probeCheck.Parameters.AddWithValue("operator", target.OperatorName);
            probeCheck.Parameters.AddWithValue("probe_role", probeRoleName);
            if (await probeCheck.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not true)
                throw new InvalidOperationException(
                    "Target is not fresh: Foundation Probe schema ownership, privileges, or tables are incomplete.");
        }
    }

    private static void AssertFoundationPrincipal(
        FoundationRoleState state,
        string? expectedAzureObjectId,
        string expectedTenantId)
    {
        if (!state.LeastPrivilege ||
            string.IsNullOrWhiteSpace(expectedAzureObjectId) ||
            !string.Equals(state.ObjectId, expectedAzureObjectId, StringComparison.OrdinalIgnoreCase) ||
            state.PrincipalType != "service" ||
            !string.Equals(state.TenantId, expectedTenantId, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(
                $"Target is not fresh: foundation role {state.Role} does not match its verified Azure principal or least-privilege attributes.");
    }

    private static async Task<NpgsqlTransaction> BeginExplicitReadOnlyTransactionAsync(
        NpgsqlConnection connection,
        CancellationToken cancellationToken)
    {
        await using (var sessionCheck = new NpgsqlCommand(
            "SELECT pg_catalog.current_setting('default_transaction_read_only') = 'on'", connection))
        {
            if (await sessionCheck.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not true)
                throw new InvalidOperationException(
                    "The read-only session setting was not accepted. No reads or writes were attempted.");
        }

        var transaction = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken)
            .ConfigureAwait(false);
        try
        {
            await using (var setReadOnly = new NpgsqlCommand("SET TRANSACTION READ ONLY", connection, transaction))
                await setReadOnly.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

            await using var txCheck = new NpgsqlCommand(
                "SELECT pg_catalog.current_setting('transaction_read_only') = 'on'", connection, transaction);
            if (await txCheck.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not true)
                throw new InvalidOperationException(
                    "The explicit read-only transaction setting was not accepted.");

            return transaction;
        }
        catch
        {
            await transaction.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static async Task<T> ReadJsonAsync<T>(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        string sql,
        CancellationToken cancellationToken,
        params NpgsqlParameter[] parameters)
    {
        await using var query = new NpgsqlCommand(sql, connection, transaction);
        query.Parameters.AddRange(parameters);
        var json = await query.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string
            ?? throw new InvalidOperationException("The required catalog freshness facts could not be read.");
        return JsonSerializer.Deserialize<T>(json, JsonOptions)
            ?? throw new InvalidOperationException("The required catalog freshness facts are missing.");
    }

    private static async Task<string> RunLocalCommandAsync(string name, string[] arguments)
    {
        var settings = new System.Diagnostics.ProcessStartInfo(name)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var argument in arguments) settings.ArgumentList.Add(argument);
        using var child = System.Diagnostics.Process.Start(settings)
            ?? throw new InvalidOperationException($"Could not start {name}.");
        var output = child.StandardOutput.ReadToEndAsync();
        var error = child.StandardError.ReadToEndAsync();
        await child.WaitForExitAsync().ConfigureAwait(false);
        if (child.ExitCode != 0)
            throw new InvalidOperationException($"{name} failed: {(await error).Trim()}");
        return (await output).Trim();
    }
}
