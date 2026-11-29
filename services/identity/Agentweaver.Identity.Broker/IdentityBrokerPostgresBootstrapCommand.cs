extern alias AzureIdentity;

using Azure.Core;
using Npgsql;
using Microsoft.Extensions.Configuration;
using System.Text.RegularExpressions;
using AzureCliCredential = AzureIdentity::Azure.Identity.AzureCliCredential;

namespace Agentweaver.Identity.Broker;

/// <summary>Validated connection and role identities for the one-time broker database bootstrap.</summary>
internal sealed record IdentityBrokerPostgresBootstrapOptions(
    string ConnectionString,
    string PostgresHost,
    string AdminUsername,
    string DatabaseName,
    string RuntimeRole,
    string RuntimePrincipalObjectId,
    string MigrationRole,
    string MigrationPrincipalObjectId);

/// <summary>
/// Creates or verifies the broker's isolated PostgreSQL database and least-privilege
/// runtime/migration roles. It refuses partial or unexpected state, binds roles to the
/// configured managed identities, and applies the canonical runtime grants only after
/// migrations have created the exact expected tables.
/// </summary>
internal static class IdentityBrokerPostgresBootstrapCommand
{
    private const string Argument = "--bootstrap-identity-postgres";
    private const string VerifyArgument = "--verify-identity-postgres-bootstrap";
    internal const string PrincipalCheckSql = """
        SELECT count(*) = 2
        FROM pg_catalog.pgaadauth_list_principals(false)
        WHERE principaltype = 'service'
          AND isadmin = 0
          AND ((rolname::text = @runtimeRole AND objectid = @runtimePrincipal)
            OR (rolname::text = @migrationRole AND objectid = @migrationPrincipal))
        """;
    internal const string OperatorMembershipCheckSql = """
        SELECT count(*) = 2
        FROM pg_catalog.pg_auth_members membership
        JOIN pg_catalog.pg_roles member_role ON member_role.oid = membership.member
        JOIN pg_catalog.pg_roles granted_role ON granted_role.oid = membership.roleid
        WHERE member_role.rolname = @adminUsername
          AND granted_role.rolname = ANY(@roles)
          AND membership.admin_option
          AND NOT membership.inherit_option
          AND NOT membership.set_option
        """;
    internal const string SetRoleCheckSql = """
        SELECT NOT pg_catalog.pg_has_role(@runtimeRole, @migrationRole, 'SET')
          AND NOT pg_catalog.pg_has_role(@migrationRole, @runtimeRole, 'SET')
          AND NOT pg_catalog.pg_has_role(@runtimeRole, @adminUsername, 'SET')
          AND NOT pg_catalog.pg_has_role(@migrationRole, @adminUsername, 'SET')
          AND NOT pg_catalog.pg_has_role(@runtimeRole, 'azure_pg_admin', 'SET')
          AND NOT pg_catalog.pg_has_role(@migrationRole, 'azure_pg_admin', 'SET')
        """;
    private static readonly HashSet<string> SystemDatabases = new(
        ["azure_maintenance", "azure_sys", "postgres"], StringComparer.Ordinal);
    // Keep verification and grant application on the same explicit, migration-owned table set.
    private static readonly string[] RuntimeTables =
    [
        "broker_users", "pending_authorizations", "secret_grant_heads", "secret_grant_revisions",
        "secret_grant_operations", "OpenIddictApplications", "OpenIddictAuthorizations",
        "OpenIddictScopes", "OpenIddictTokens", "__ef_migrations_history",
        "runtime_grant_heads", "runtime_grant_revisions", "runtime_grant_operations",
        "runtime_grant_operation_receipts", "copilot_connections", "copilot_connection_revisions",
        "repo_app_authorization_transactions",
        "repo_app_connections", "repo_app_installations", "repo_app_repository_selections",
        "issue_sync_grants", "issue_sync_mint_audit",
        "model_provider_credentials", "model_provider_credential_revisions",
        "model_provider_credential_write_claims", "model_provider_removal_claims"
    ];

    public static bool IsRequested(string[] args) => args.Length == 1 && args[0] == Argument;

    public static bool IsVerifyRequested(string[] args) => args.Length == 1 && args[0] == VerifyArgument;

    public static bool ContainsArgument(string[] args) =>
        args.Contains(Argument, StringComparer.Ordinal) || args.Contains(VerifyArgument, StringComparer.Ordinal);

    /// <summary>
    /// Reads and validates the bootstrap configuration, including the approved Entra admin
    /// tunnel, role names, database name and distinct managed-identity object IDs.
    /// Invalid or password-bearing connections are rejected before database contact.
    /// </summary>
    public static IdentityBrokerPostgresBootstrapOptions ReadOptions(IConfiguration configuration)
    {
        var connectionString = Required(configuration.GetConnectionString("IdentityBrokerBootstrap"),
            "ConnectionStrings:IdentityBrokerBootstrap");
        var postgresHost = Required(configuration["IdentityBroker:Bootstrap:PostgresHost"],
            "IdentityBroker:Bootstrap:PostgresHost");
        var adminUsername = Required(configuration["IdentityBroker:Bootstrap:AdminUsername"],
            "IdentityBroker:Bootstrap:AdminUsername");
        var databaseName = Required(configuration["IdentityBroker:Bootstrap:DatabaseName"],
            "IdentityBroker:Bootstrap:DatabaseName");
        var runtimeRole = Required(configuration["IdentityBroker:Bootstrap:RuntimeRole"],
            "IdentityBroker:Bootstrap:RuntimeRole");
        var runtimePrincipal = Required(configuration["IdentityBroker:Bootstrap:RuntimePrincipalObjectId"],
            "IdentityBroker:Bootstrap:RuntimePrincipalObjectId");
        var migrationRole = Required(configuration["IdentityBroker:Bootstrap:MigrationRole"],
            "IdentityBroker:Bootstrap:MigrationRole");
        var migrationPrincipal = Required(configuration["IdentityBroker:Bootstrap:MigrationPrincipalObjectId"],
            "IdentityBroker:Bootstrap:MigrationPrincipalObjectId");

        if (Uri.CheckHostName(postgresHost) != UriHostNameType.Dns ||
            postgresHost.Contains('/', StringComparison.Ordinal))
            throw new InvalidOperationException("Identity broker bootstrap PostgresHost must be a DNS name.");
        if (!Guid.TryParse(runtimePrincipal, out _) || !Guid.TryParse(migrationPrincipal, out _) ||
            StringComparer.OrdinalIgnoreCase.Equals(runtimePrincipal, migrationPrincipal))
            throw new InvalidOperationException("Identity broker bootstrap requires two distinct UAMI principal object IDs.");
        if (StringComparer.Ordinal.Equals(runtimeRole, migrationRole) ||
            !IsRoleName(runtimeRole) || !IsRoleName(migrationRole))
            throw new InvalidOperationException("Identity broker bootstrap requires two distinct PostgreSQL role names.");
        if (!IsDatabaseName(databaseName))
            throw new InvalidOperationException("Identity broker bootstrap database name is invalid.");

        var builder = new NpgsqlConnectionStringBuilder(connectionString);
        if (builder.Database != "postgres" ||
            (!string.IsNullOrEmpty(builder.Username) && builder.Username != adminUsername) ||
            !string.IsNullOrEmpty(builder.Password))
            throw new InvalidOperationException(
                "Identity broker bootstrap requires the password-free approved Entra admin connection to postgres.");
        builder.Username = adminUsername;
        if (builder.SslMode != SslMode.VerifyFull ||
            !StringComparer.Ordinal.Equals(builder.Host, "127.0.0.1") ||
            builder.Port != 15432)
            throw new InvalidOperationException(
                "Identity broker bootstrap requires VerifyFull TLS through the installer loopback tunnel on 127.0.0.1:15432.");

        return new IdentityBrokerPostgresBootstrapOptions(
            builder.ConnectionString,
            postgresHost,
            adminUsername,
            databaseName,
            runtimeRole,
            runtimePrincipal,
            migrationRole,
            migrationPrincipal);
    }

    /// <summary>
    /// Obtains an Entra admin token, verifies the connected identity and either creates
    /// only the initial database/roles or checks the existing state. Verification mode is
    /// read-only; normal mode applies runtime table privileges only after migration history
    /// exists and verifies the resulting grants.
    /// </summary>
    public static async Task RunAsync(
        IConfiguration configuration,
        Func<TokenCredential>? credentialFactory = null,
        CancellationToken cancellationToken = default,
        bool verifyOnly = false)
    {
        var options = ReadOptions(configuration);
        var credential = credentialFactory?.Invoke() ?? new AzureCliCredential();
        var token = await credential.GetTokenAsync(
            new TokenRequestContext(["https://ossrdbms-aad.database.windows.net/.default"]),
            cancellationToken).ConfigureAwait(false);
        var connectionString = new NpgsqlConnectionStringBuilder(options.ConnectionString)
        {
            Password = token.Token,
            ApplicationName = "agentweaver-identity-postgres-bootstrap",
        }.ConnectionString;

        await using var adminDataSource = CreateDataSource(connectionString, options.PostgresHost);
        await using var adminConnection = await adminDataSource.OpenConnectionAsync(cancellationToken)
            .ConfigureAwait(false);
        await AssertAdminConnectionAsync(adminConnection, options.AdminUsername, cancellationToken)
            .ConfigureAwait(false);

        if (verifyOnly)
        {
            await VerifyStateAsync(adminConnection, connectionString, options, cancellationToken)
                .ConfigureAwait(false);
            var verificationConnectionString = new NpgsqlConnectionStringBuilder(connectionString)
            {
                Database = options.DatabaseName,
            }.ConnectionString;
            await using var verificationSource = CreateDataSource(verificationConnectionString, options.PostgresHost);
            await using var verificationConnection = await verificationSource.OpenConnectionAsync(cancellationToken)
                .ConfigureAwait(false);
            var migrated = await VerifyRuntimeGrantsIfMigratedAsync(verificationConnection,
                options.RuntimeRole, options.MigrationRole, cancellationToken).ConfigureAwait(false);
            Console.WriteLine(migrated
                ? "IDENTITY_POSTGRES_RUNTIME_GRANTS_VERIFIED historySelect=TRUE historyWrite=FALSE"
                : "IDENTITY_POSTGRES_RUNTIME_GRANTS_PENDING migrationHistory=absent");
            Console.WriteLine(
                $"IDENTITY_POSTGRES_BOOTSTRAP_VERIFIED database={options.DatabaseName} schema=identity_broker");
            return;
        }

        var roles = await ReadRoleNamesAsync(adminConnection, options, cancellationToken).ConfigureAwait(false);
        var databaseExists = await DatabaseExistsAsync(adminConnection, options.DatabaseName, cancellationToken)
            .ConfigureAwait(false);
        var schemaExists = databaseExists &&
            await SchemaExistsAsync(connectionString, options, cancellationToken).ConfigureAwait(false);
        if (roles.Count == 0 && !databaseExists)
        {
            await CreateInitialStateAsync(adminConnection, connectionString, options, cancellationToken)
                .ConfigureAwait(false);
        }
        else if (roles.Count != 2 || !databaseExists || !schemaExists)
        {
            throw new InvalidOperationException(
                "PostgreSQL contains a partial or unowned Identity bootstrap. Refusing to adopt or reset it.");
        }

        await VerifyStateAsync(adminConnection, connectionString, options, cancellationToken).ConfigureAwait(false);
        var databaseConnectionString = new NpgsqlConnectionStringBuilder(connectionString)
        {
            Database = options.DatabaseName,
        }.ConnectionString;
        await using var databaseSource = CreateDataSource(databaseConnectionString, options.PostgresHost);
        await using var databaseConnection = await databaseSource.OpenConnectionAsync(cancellationToken)
            .ConfigureAwait(false);
        var grantsApplied = await ApplyRuntimeGrantsIfMigratedAsync(databaseConnection,
            options.RuntimeRole, options.MigrationRole, cancellationToken).ConfigureAwait(false);
        Console.WriteLine(grantsApplied
            ? $"IDENTITY_POSTGRES_RUNTIME_GRANTS_APPLIED runtimeRole={options.RuntimeRole} explicitDmlTables=25 runtimeGrantDelete=FALSE repoAppDelete=FALSE copilotAuditUpdate=FALSE runtimeAuditUpdate=FALSE credentialSlotDelete=FALSE credentialHistoryUpdate=FALSE credentialHistoryDelete=FALSE credentialHistoryTruncate=FALSE providerRemovalDelete=FALSE historySelect=TRUE historyWrite=FALSE schemaCreate=FALSE"
            : "IDENTITY_POSTGRES_RUNTIME_GRANTS_PENDING migrationHistory=absent");
        Console.WriteLine($"IDENTITY_POSTGRES_BOOTSTRAP_OK database={options.DatabaseName} schema=identity_broker");
    }

    /// <summary>
    /// Applies the embedded canonical runtime grant definition only when the migration
    /// history and exact migration-owned table set exist. It verifies the narrow privileges
    /// afterward; returns <see langword="false"/> while migrations are absent.
    /// </summary>
    internal static async Task<bool> ApplyRuntimeGrantsIfMigratedAsync(
        NpgsqlConnection connection,
        string runtimeRole,
        string migrationRole,
        CancellationToken cancellationToken = default)
    {
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await using (var history = new NpgsqlCommand(
            "SELECT to_regclass('identity_broker.__ef_migrations_history') IS NOT NULL", connection, transaction))
        {
            if (await history.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not true)
                return false;
        }

        await using var resource = typeof(IdentityBrokerPostgresBootstrapCommand).Assembly.GetManifestResourceStream(
            "Agentweaver.Identity.Broker.postgres-identity-runtime-grants.sql")
            ?? throw new InvalidOperationException("The canonical Identity runtime grants are missing.");
        using var text = new StreamReader(resource);
        var definition = await text.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
        var tables = Regex.Matches(definition, @"'identity_broker', '([A-Za-z_]+)'")
            .Select(match => match.Groups[1].Value).Distinct(StringComparer.Ordinal).ToArray();
        var statements = Regex.Matches(definition, @"SELECT format\([\s\S]*?\) \\gexec")
            .Select(match => match.Value.Replace(" \\gexec", "", StringComparison.Ordinal)).ToArray();
        if (!tables.ToHashSet(StringComparer.Ordinal).SetEquals(RuntimeTables) ||
            statements.Length != 33)
            throw new InvalidOperationException("The canonical Identity runtime grant contract is malformed.");

        await VerifyTableOwnershipAsync(connection, transaction, migrationRole, cancellationToken).ConfigureAwait(false);
        foreach (var sql in statements)
        {
            await using var format = new NpgsqlCommand(
                sql.Replace(":'runtime_role'", "@runtimeRole", StringComparison.Ordinal), connection, transaction);
            format.Parameters.AddWithValue("runtimeRole", runtimeRole);
            var grant = await format.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string
                ?? throw new InvalidOperationException("A canonical runtime grant did not resolve.");
            await ExecuteAsync(connection, transaction, grant, cancellationToken).ConfigureAwait(false);
        }
        await VerifyRuntimeTablePrivilegesAsync(connection, transaction, runtimeRole, cancellationToken)
            .ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return true;
    }

    /// <summary>
    /// Checks the same ownership and table privileges as grant application in a read-only
    /// transaction. An unmigrated schema returns false; missing post-migration grants fail.
    /// </summary>
    internal static async Task<bool> VerifyRuntimeGrantsIfMigratedAsync(
        NpgsqlConnection connection,
        string runtimeRole,
        string migrationRole,
        CancellationToken cancellationToken = default)
    {
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await ExecuteAsync(connection, transaction, "SET TRANSACTION READ ONLY", cancellationToken).ConfigureAwait(false);
        await using var history = new NpgsqlCommand(
            "SELECT to_regclass('identity_broker.__ef_migrations_history') IS NOT NULL", connection, transaction);
        if (await history.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not true)
            return false;

        await VerifyTableOwnershipAsync(connection, transaction, migrationRole, cancellationToken).ConfigureAwait(false);
        await VerifyRuntimeTablePrivilegesAsync(connection, transaction, runtimeRole, cancellationToken)
            .ConfigureAwait(false);
        return true;
    }

    /// <summary>Rejects missing tables or ownership outside the dedicated migration role.</summary>
    private static async Task VerifyTableOwnershipAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        string migrationRole,
        CancellationToken cancellationToken)
    {
        await using (var ownership = new NpgsqlCommand("""
            SELECT count(*) = @tableCount
            FROM pg_catalog.pg_class relation
            JOIN pg_catalog.pg_namespace schema ON schema.oid = relation.relnamespace
            JOIN pg_catalog.pg_roles owner ON owner.oid = relation.relowner
            WHERE schema.nspname = 'identity_broker' AND relation.relname = ANY(@tables)
              AND relation.relkind = 'r' AND owner.rolname = @migrationRole
            """, connection, transaction))
        {
            ownership.Parameters.AddWithValue("tables", RuntimeTables);
            ownership.Parameters.AddWithValue("tableCount", RuntimeTables.Length);
            ownership.Parameters.AddWithValue("migrationRole", migrationRole);
            if (await ownership.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not true)
                throw new InvalidOperationException("The exact post-migration tables are missing or have a different owner.");
        }
    }

    /// <summary>Requires exact runtime DML, read-only migration history, and no schema creation.</summary>
    private static async Task VerifyRuntimeTablePrivilegesAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        string runtimeRole,
        CancellationToken cancellationToken)
    {
        foreach (var table in RuntimeTables)
        {
            var history = table == "__ef_migrations_history";
            var runtimeGrant = table.StartsWith("runtime_grant_", StringComparison.Ordinal);
            var copilotConnection = table.StartsWith("copilot_connection", StringComparison.Ordinal);
            var repoAppTable = table.StartsWith("repo_app_", StringComparison.Ordinal);
            var credentialHead = table == "model_provider_credentials";
            var credentialHistory = table == "model_provider_credential_revisions";
            var credentialWriteClaims = table == "model_provider_credential_write_claims";
            await using var readback = new NpgsqlCommand("""
                SELECT has_table_privilege(@runtimeRole, @relation, 'SELECT')
                  AND has_table_privilege(@runtimeRole, @relation, 'INSERT') = @insert
                  AND has_table_privilege(@runtimeRole, @relation, 'UPDATE') = @update
                  AND has_table_privilege(@runtimeRole, @relation, 'DELETE') = @delete
                  AND NOT has_table_privilege(@runtimeRole, @relation, 'TRUNCATE,REFERENCES,TRIGGER')
                  AND NOT has_schema_privilege(@runtimeRole, 'identity_broker', 'CREATE')
                """, connection, transaction);
            readback.Parameters.AddWithValue("runtimeRole", runtimeRole);
            readback.Parameters.AddWithValue("relation", $"identity_broker.{QuoteIdentifier(table)}");
            readback.Parameters.AddWithValue("insert", !history);
            readback.Parameters.AddWithValue("update", !history && table != "issue_sync_mint_audit" &&
                (!runtimeGrant || table == "runtime_grant_heads") &&
                (!copilotConnection || table == "copilot_connections") &&
                (!credentialHistory || credentialHead));
            readback.Parameters.AddWithValue("delete",
                !history && !runtimeGrant && !copilotConnection && !repoAppTable &&
                !credentialHead && !credentialHistory && !credentialWriteClaims &&
                table != "model_provider_removal_claims" &&
                table is not ("issue_sync_grants" or "issue_sync_mint_audit"));
            if (await readback.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not true)
                throw new InvalidOperationException(
                    $"The Identity runtime privileges for identity_broker.{table} differ from the approved grants. Run the approved post-migration runtime grant step.");
        }
    }

    private static NpgsqlDataSource CreateDataSource(string connectionString, string postgresHost)
    {
        var builder = new NpgsqlDataSourceBuilder(connectionString);
        // Connect through the installer tunnel but validate TLS against the PostgreSQL host name.
        builder.UseSslClientAuthenticationOptionsCallback(options => options.TargetHost = postgresHost);
        return builder.Build();
    }

    private static async Task AssertAdminConnectionAsync(
        NpgsqlConnection connection,
        string expectedAdmin,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("SELECT current_user, current_database()", connection);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ||
            !StringComparer.OrdinalIgnoreCase.Equals(reader.GetString(0), expectedAdmin) ||
            !StringComparer.Ordinal.Equals(reader.GetString(1), "postgres"))
            throw new InvalidOperationException("PostgreSQL bootstrap did not connect as the approved Entra admin to postgres.");
    }

    private static async Task<HashSet<string>> ReadRoleNamesAsync(
        NpgsqlConnection connection,
        IdentityBrokerPostgresBootstrapOptions options,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            "SELECT rolname FROM pg_catalog.pg_roles WHERE rolname = ANY(@roles)", connection);
        command.Parameters.AddWithValue("roles", new[] { options.RuntimeRole, options.MigrationRole });
        var names = new HashSet<string>(StringComparer.Ordinal);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            names.Add(reader.GetString(0));
        return names;
    }

    private static async Task<bool> DatabaseExistsAsync(
        NpgsqlConnection connection,
        string database,
        CancellationToken cancellationToken)
    {
        var databases = new List<string>();
        await using (var list = new NpgsqlCommand(
            "SELECT datname FROM pg_catalog.pg_database WHERE NOT datistemplate ORDER BY datname", connection))
        {
            await using var reader = await list.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                databases.Add(reader.GetString(0));
        }

        if (databases.Any(name => !SystemDatabases.Contains(name) && name != database))
            throw new InvalidOperationException("PostgreSQL contains an unexpected user database. Refusing initial bootstrap.");
        return databases.Contains(database, StringComparer.Ordinal);
    }

    private static async Task<bool> SchemaExistsAsync(
        string adminConnectionString,
        IdentityBrokerPostgresBootstrapOptions options,
        CancellationToken cancellationToken)
    {
        var connectionString = new NpgsqlConnectionStringBuilder(adminConnectionString)
        {
            Database = options.DatabaseName,
        }.ConnectionString;
        await using var dataSource = CreateDataSource(connectionString, options.PostgresHost);
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(
            "SELECT pg_catalog.to_regnamespace('identity_broker') IS NOT NULL", connection);
        return Convert.ToBoolean(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false));
    }

    private static async Task CreateInitialStateAsync(
        NpgsqlConnection adminConnection,
        string adminConnectionString,
        IdentityBrokerPostgresBootstrapOptions options,
        CancellationToken cancellationToken)
    {
        // PostgreSQL rejects CREATE DATABASE inside a transaction, so it precedes the role and schema transactions.
        await using (var createDatabase = new NpgsqlCommand(
            $"CREATE DATABASE {QuoteIdentifier(options.DatabaseName)}", adminConnection))
            await createDatabase.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

        await using (var transaction = await adminConnection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false))
        {
            await ExecuteAsync(adminConnection, transaction,
                $"SELECT pg_catalog.pgaadauth_create_principal_with_oid({QuoteLiteral(options.RuntimeRole)}, {QuoteLiteral(options.RuntimePrincipalObjectId)}, 'service', false, false)",
                cancellationToken);
            await ExecuteAsync(adminConnection, transaction,
                $"SELECT pg_catalog.pgaadauth_create_principal_with_oid({QuoteLiteral(options.MigrationRole)}, {QuoteLiteral(options.MigrationPrincipalObjectId)}, 'service', false, false)",
                cancellationToken);
            await ExecuteAsync(adminConnection, transaction,
                $"ALTER ROLE {QuoteIdentifier(options.RuntimeRole)} NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION NOINHERIT",
                cancellationToken);
            await ExecuteAsync(adminConnection, transaction,
                $"ALTER ROLE {QuoteIdentifier(options.MigrationRole)} NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION NOINHERIT",
                cancellationToken);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        var databaseConnectionString = new NpgsqlConnectionStringBuilder(adminConnectionString)
        {
            Database = options.DatabaseName,
        }.ConnectionString;
        await using var dataSource = CreateDataSource(databaseConnectionString, options.PostgresHost);
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var schemaTransaction = await connection.BeginTransactionAsync(cancellationToken)
            .ConfigureAwait(false);
        var database = QuoteIdentifier(options.DatabaseName);
        var runtime = QuoteIdentifier(options.RuntimeRole);
        var migration = QuoteIdentifier(options.MigrationRole);
        foreach (var sql in new[]
                 {
                     "REVOKE CREATE ON SCHEMA public FROM PUBLIC",
                     $"REVOKE CONNECT, TEMPORARY ON DATABASE {database} FROM PUBLIC",
                     $"REVOKE ALL ON DATABASE {database} FROM {runtime}",
                     $"REVOKE ALL ON DATABASE {database} FROM {migration}",
                     $"GRANT CONNECT ON DATABASE {database} TO {runtime}",
                     $"GRANT CONNECT ON DATABASE {database} TO {migration}",
                     $"CREATE SCHEMA identity_broker AUTHORIZATION {migration}",
                     "REVOKE ALL ON SCHEMA identity_broker FROM PUBLIC",
                     $"REVOKE ALL ON SCHEMA identity_broker FROM {runtime}",
                     $"GRANT USAGE ON SCHEMA identity_broker TO {runtime}",
                 })
            await ExecuteAsync(connection, schemaTransaction, sql, cancellationToken).ConfigureAwait(false);
        await schemaTransaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Verifies role attributes, managed-identity mappings, admin memberships, role
    /// separation and database/schema privileges. Any mismatch aborts instead of adopting
    /// or repairing an unexpected database state.
    /// </summary>
    internal static async Task VerifyStateAsync(
        NpgsqlConnection adminConnection,
        string adminConnectionString,
        IdentityBrokerPostgresBootstrapOptions options,
        CancellationToken cancellationToken)
    {
        var roles = new[] { options.RuntimeRole, options.MigrationRole };
        await using (var roleCheck = new NpgsqlCommand(
            """
            SELECT count(*) = 2
            FROM pg_catalog.pg_roles
            WHERE rolname = ANY(@roles)
              AND rolcanlogin
              AND NOT rolsuper
              AND NOT rolcreatedb
              AND NOT rolcreaterole
              AND NOT rolreplication
              AND NOT rolinherit
            """, adminConnection))
        {
            roleCheck.Parameters.AddWithValue("roles", roles);
            if (!Convert.ToBoolean(await roleCheck.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false)))
                throw new InvalidOperationException("PostgreSQL workload roles differ from the approved role attributes.");
        }

        await using (var principalCheck = new NpgsqlCommand(
            PrincipalCheckSql, adminConnection))
        {
            principalCheck.Parameters.AddWithValue("runtimeRole", options.RuntimeRole);
            principalCheck.Parameters.AddWithValue("runtimePrincipal", options.RuntimePrincipalObjectId);
            principalCheck.Parameters.AddWithValue("migrationRole", options.MigrationRole);
            principalCheck.Parameters.AddWithValue("migrationPrincipal", options.MigrationPrincipalObjectId);
            if (!Convert.ToBoolean(await principalCheck.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false)))
                throw new InvalidOperationException("PostgreSQL workload roles do not map to the two approved UAMI principals.");
        }

        await using (var memberships = new NpgsqlCommand(OperatorMembershipCheckSql, adminConnection))
        {
            memberships.Parameters.AddWithValue("adminUsername", options.AdminUsername);
            memberships.Parameters.AddWithValue("roles", roles);
            if (!Convert.ToBoolean(await memberships.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false)))
                throw new InvalidOperationException(
                    "PostgreSQL native Entra administrator memberships differ from the approved admin-only options.");
        }

        await using (var setRole = new NpgsqlCommand(SetRoleCheckSql, adminConnection))
        {
            setRole.Parameters.AddWithValue("runtimeRole", options.RuntimeRole);
            setRole.Parameters.AddWithValue("migrationRole", options.MigrationRole);
            setRole.Parameters.AddWithValue("adminUsername", options.AdminUsername);
            if (!Convert.ToBoolean(await setRole.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false)))
                throw new InvalidOperationException(
                    "A PostgreSQL workload role can SET ROLE to another workload or administrator role.");
        }

        var connectionString = new NpgsqlConnectionStringBuilder(adminConnectionString)
        {
            Database = options.DatabaseName,
        }.ConnectionString;
        await using var dataSource = CreateDataSource(connectionString, options.PostgresHost);
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var grantsSql = $"""
            SELECT
              has_database_privilege({QuoteLiteral(options.RuntimeRole)}, {QuoteLiteral(options.DatabaseName)}, 'CONNECT')
              AND has_database_privilege({QuoteLiteral(options.MigrationRole)}, {QuoteLiteral(options.DatabaseName)}, 'CONNECT')
              AND NOT has_database_privilege({QuoteLiteral(options.RuntimeRole)}, {QuoteLiteral(options.DatabaseName)}, 'CREATE')
              AND NOT has_database_privilege({QuoteLiteral(options.MigrationRole)}, {QuoteLiteral(options.DatabaseName)}, 'CREATE')
              AND NOT has_database_privilege({QuoteLiteral(options.RuntimeRole)}, {QuoteLiteral(options.DatabaseName)}, 'TEMPORARY')
              AND NOT has_database_privilege({QuoteLiteral(options.MigrationRole)}, {QuoteLiteral(options.DatabaseName)}, 'TEMPORARY')
              AND (SELECT nspowner = (SELECT oid FROM pg_catalog.pg_roles WHERE rolname = {QuoteLiteral(options.MigrationRole)})
                   FROM pg_catalog.pg_namespace WHERE nspname = 'identity_broker')
              AND has_schema_privilege({QuoteLiteral(options.RuntimeRole)}, 'identity_broker', 'USAGE')
              AND NOT has_schema_privilege({QuoteLiteral(options.RuntimeRole)}, 'identity_broker', 'CREATE')
              AND has_schema_privilege({QuoteLiteral(options.MigrationRole)}, 'identity_broker', 'CREATE')
            """;
        await using var grantsCheck = new NpgsqlCommand(grantsSql, connection);
        if (!Convert.ToBoolean(await grantsCheck.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false)))
            throw new InvalidOperationException("PostgreSQL database and schema grants differ from the approved bootstrap.");

        Console.WriteLine(
            $"IDENTITY_POSTGRES_PRIVILEGES database={options.DatabaseName} schemaOwner={options.MigrationRole} " +
            $"runtimeRole={options.RuntimeRole} migrationRole={options.MigrationRole} " +
            $"principalType=service isAdmin=0 " +
            $"adminMemberships={options.AdminUsername}->{options.RuntimeRole}[ADMIN=TRUE,INHERIT=FALSE,SET=FALSE]," +
            $"{options.AdminUsername}->{options.MigrationRole}[ADMIN=TRUE,INHERIT=FALSE,SET=FALSE] " +
            "runtimeSetMigration=FALSE migrationSetRuntime=FALSE runtimeSetAdmin=FALSE migrationSetAdmin=FALSE " +
            "runtimeSetAzurePgAdmin=FALSE migrationSetAzurePgAdmin=FALSE");
    }

    private static async Task ExecuteAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        string sql,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(sql, connection, transaction) { CommandTimeout = 30 };
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static string QuoteIdentifier(string value) => $"\"{value.Replace("\"", "\"\"")}\"";

    private static string QuoteLiteral(string value) => $"'{value.Replace("'", "''")}'";

    private static bool IsRoleName(string value) =>
        value.Length is > 0 and <= 63 &&
        value[0] is >= 'a' and <= 'z' &&
        value.All(character => character is >= 'a' and <= 'z' or >= '0' and <= '9' or '_' or '-');

    private static bool IsDatabaseName(string value) =>
        value.Length is > 0 and <= 63 &&
        value[0] is >= 'a' and <= 'z' &&
        value.All(character => character is >= 'a' and <= 'z' or >= '0' and <= '9' or '_' or '-');

    private static string Required(string? value, string key) =>
        !string.IsNullOrWhiteSpace(value)
            ? value
            : throw new InvalidOperationException($"Missing required configuration '{key}'.");
}
