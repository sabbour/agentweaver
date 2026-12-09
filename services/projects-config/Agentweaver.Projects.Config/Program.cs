extern alias AzureIdentity;

using Agentweaver.Providers;
using Agentweaver.Policy.Acs;
using Agentweaver.Projects.Config;
using Agentweaver.Abstractions;
using Azure.Core;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using Npgsql;
using WorkloadIdentityCredential = AzureIdentity::Azure.Identity.WorkloadIdentityCredential;

// Composes the host and keeps migrations, privileged setup, bootstrap, and read-only inspection on separate paths.
// Runtime database access uses workload identity and verifies the applied schema and read-only authority boundary.
var runMigrations = args.Length == 1 && args[0] == "--migrate";
if (args.Contains("--migrate", StringComparer.Ordinal) && !runMigrations)
    throw new ArgumentException("The --migrate command must be used by itself.", nameof(args));
var runSettleCredentialOperations = args.Length == 1 && args[0] == "--settle-credential-operations";
if (args.Contains("--settle-credential-operations", StringComparer.Ordinal) && !runSettleCredentialOperations)
    throw new ArgumentException("The --settle-credential-operations command must be used by itself.", nameof(args));
var runVerifyPairA = args.Length == 1 && args[0] == "--verify-projects-config-pair-a";
if (args.Contains("--verify-projects-config-pair-a", StringComparer.Ordinal) && !runVerifyPairA)
    throw new ArgumentException("The --verify-projects-config-pair-a command must be used by itself.", nameof(args));
var runPrivilegedProjectSetup = args.Length == 1 && args[0] == "--privileged-project-setup";
if (args.Contains("--privileged-project-setup", StringComparer.Ordinal) && !runPrivilegedProjectSetup)
    throw new ArgumentException(
        "The --privileged-project-setup command must be used by itself.", nameof(args));
var runFirstTenantAdminBootstrap = args.Length == 1 && args[0] == "--bootstrap-first-tenant-admin";
if (args.Contains("--bootstrap-first-tenant-admin", StringComparer.Ordinal) && !runFirstTenantAdminBootstrap)
    throw new ArgumentException(
        "The --bootstrap-first-tenant-admin command must be used by itself.", nameof(args));
var runFirstPlatformAdminBootstrap = PlatformAdminBootstrapCommand.IsCommandAlone(args);
if (args.Contains(PlatformAdminBootstrapCommand.Argument, StringComparer.Ordinal) &&
    !runFirstPlatformAdminBootstrap)
    throw new ArgumentException(
        "The --bootstrap-first-platform-admin command must be used by itself.", nameof(args));
var runFirstPlatformAdminInspection = PlatformAdminInspectionCommand.IsCommandAlone(args);
if (args.Contains(PlatformAdminInspectionCommand.Argument, StringComparer.Ordinal) &&
    !runFirstPlatformAdminInspection)
    throw new ArgumentException(
        "The --inspect-first-platform-admin command must be used by itself.", nameof(args));
var runProjectPolicyBaseline = ProjectPolicyBaselineCommand.IsCommandAlone(args);
if (args.Contains(ProjectPolicyBaselineCommand.Argument, StringComparer.Ordinal) &&
    !runProjectPolicyBaseline)
    throw new ArgumentException(
        "The --project-policy-baseline command must be used by itself.", nameof(args));

var builder = WebApplication.CreateBuilder(
    runMigrations || runSettleCredentialOperations || runVerifyPairA || runPrivilegedProjectSetup ||
        runFirstTenantAdminBootstrap || runFirstPlatformAdminBootstrap || runFirstPlatformAdminInspection ||
        runProjectPolicyBaseline ? [] : args);
var requestContext = new HttpContextAccessor();
builder.Services.AddSingleton<IHttpContextAccessor>(requestContext);
ModelProviderCredentialPublicationEndpoints.SuppressLegacyRequestLogs(builder.Services, requestContext);
if (runProjectPolicyBaseline)
{
    try
    {
        await ProjectPolicyBaselineCommand.RunAsync(builder.Configuration);
    }
    catch (ProjectConfigException exception)
    {
        await Console.Error.WriteLineAsync($"Project policy baseline failed ({exception.Code}).");
        Environment.ExitCode = 1;
    }
    catch (Exception)
    {
        await Console.Error.WriteLineAsync("Project policy baseline failed; no credential or exception detail was written.");
        Environment.ExitCode = 1;
    }
    return;
}

if (runPrivilegedProjectSetup)
{
    // This one-shot path reports only a stable error code; token and exception details never reach console output.
    try
    {
        await PrivilegedProjectSetupCommand.RunAsync(builder.Configuration);
    }
    catch (ProjectConfigException exception)
    {
        await Console.Error.WriteLineAsync($"Privileged project setup failed ({exception.Code}).");
        Environment.ExitCode = 1;
    }
    catch (Exception)
    {
        await Console.Error.WriteLineAsync("Privileged project setup failed; no credential or exception detail was written.");
        Environment.ExitCode = 1;
    }
    return;
}

if (runFirstTenantAdminBootstrap)
{
    try
    {
        var created = await TenantAdminBootstrapCommand.RunAsync(builder.Configuration);
        await Console.Out.WriteLineAsync(created
            ? "The first TenantAdmin was created."
            : "The approved TenantAdmin already exists; no changes were made.");
    }
    catch (TenantAdminBootstrapConflictException)
    {
        await Console.Error.WriteLineAsync(
            "First TenantAdmin bootstrap refused because another active TenantAdmin exists for this tenant.");
        Environment.ExitCode = 1;
    }
    catch (Exception exception)
    {
        await Console.Error.WriteLineAsync(
            "First TenantAdmin bootstrap failed. Check the approved identity, migration settings, and database connectivity.");
        await Console.Error.WriteLineAsync(
            $"TenantAdmin bootstrap diagnostic: {BootstrapFailureDiagnostics.Format(exception)}");
        Environment.ExitCode = 1;
    }
    return;
}

if (runFirstPlatformAdminBootstrap)
{
    try
    {
        var created = await PlatformAdminBootstrapCommand.RunAsync(builder.Configuration);
        await Console.Out.WriteLineAsync(created
            ? "The first PlatformAdmin was created."
            : "The approved PlatformAdmin already exists; no changes were made.");
    }
    catch (PlatformAdminBootstrapConflictException)
    {
        await Console.Error.WriteLineAsync(
            "First PlatformAdmin bootstrap refused because another active PlatformAdmin exists.");
        Environment.ExitCode = 1;
    }
    catch (Exception exception)
    {
        await Console.Error.WriteLineAsync(
            "First PlatformAdmin bootstrap failed. Check the approved identity, migration settings, and database connectivity.");
        await Console.Error.WriteLineAsync(
            $"PlatformAdmin bootstrap diagnostic: {BootstrapFailureDiagnostics.Format(exception)}");
        Environment.ExitCode = 1;
    }
    return;
}

if (runFirstPlatformAdminInspection)
{
    try
    {
        var snapshot = await PlatformAdminInspectionCommand.RunAsync(builder.Configuration);
        foreach (var line in PlatformAdminInspectionCommand.Format(snapshot))
            await Console.Out.WriteLineAsync(line);
    }
    catch (Exception exception)
    {
        await Console.Error.WriteLineAsync(
            "First PlatformAdmin inspection failed. Check the approved identity, migration settings, and database connectivity.");
        await Console.Error.WriteLineAsync(
            $"PlatformAdmin inspection diagnostic: {BootstrapFailureDiagnostics.Format(exception)}");
        Environment.ExitCode = 1;
    }
    return;
}

if (runMigrations)
{
    var egressMode = builder.Configuration["ProjectsConfig:Migration:EgressMode"];
    var skipDefaultPlatformPolicySeed = egressMode switch
    {
        null or "" => false,
        var mode when string.Equals(mode, "legacy", StringComparison.OrdinalIgnoreCase) => false,
        var mode when string.Equals(mode, "canonical", StringComparison.OrdinalIgnoreCase) => true,
        _ => throw new InvalidOperationException(
            $"Unsupported ProjectsConfig:Migration:EgressMode value '{egressMode}'. Expected 'legacy' or 'canonical'."),
    };
    await using var migrationDataSource =
        ProjectsConfigPostgresDataSource.CreateMigrationDataSource(builder.Configuration);
    var migrationDbOptions = new DbContextOptionsBuilder<ProjectsConfigDbContext>()
        .UseNpgsql(
            migrationDataSource,
            npgsql => npgsql.MigrationsHistoryTable(
                "__ef_migrations_history", ProjectsConfigDbContext.Schema))
        .Options;
    await ProjectsConfigMigrator.MigrateAsync(
        migrationDataSource,
        migrationDbOptions,
        skipDefaultPlatformPolicySeed);
    return;
}

if (runSettleCredentialOperations)
{
    await using var migrationDataSource =
        ProjectsConfigPostgresDataSource.CreateMigrationDataSource(builder.Configuration);
    await ProjectsConfigMigrator.SettleCredentialOperationsAsync(migrationDataSource);
    await Console.Out.WriteLineAsync("PROJECTS_CONFIG_CREDENTIAL_OPERATIONS_SETTLED");
    return;
}

if (runVerifyPairA)
{
    await using var migrationDataSource =
        ProjectsConfigPostgresDataSource.CreateMigrationDataSource(builder.Configuration);
    var result = await ProjectsConfigMigrator.CheckExactPairAAsync(migrationDataSource);
    if (result.IsExactPairA)
    {
        await Console.Out.WriteLineAsync("PROJECTS_CONFIG_EXACT_PAIR_A");
        return;
    }

    await Console.Error.WriteLineAsync($"PROJECTS_CONFIG_PAIR_A_NOT_PROVEN:{result.Reason}");
    Environment.ExitCode = 1;
    return;
}

var platformPolicySourceEnabled = PlatformPolicySourceTls.IsEnabled(builder.Configuration);
var runtimeConnectionString = builder.Configuration.GetConnectionString("ProjectsConfig")
    ?? throw new InvalidOperationException("Missing required configuration 'ConnectionStrings:ProjectsConfig'.");
// The history route depends on the Knowledge owner even though the rest of Projects & Config does not.
var knowledgeBaseAddressValue = builder.Configuration["ProjectsConfig:Knowledge:BaseAddress"];
if (!Uri.TryCreate(knowledgeBaseAddressValue, UriKind.Absolute, out var knowledgeBaseAddress) ||
    knowledgeBaseAddress is null)
    throw new InvalidOperationException(
        "Projects & Config requires an absolute HTTPS Knowledge owner address.");
var knowledgeOwnerAddress = Agentweaver.Identity.RuntimeOwnerHttpTransport.RequireOwnerAddress(
    knowledgeBaseAddress);
var runtimeIdentity = ProjectsConfigPostgresDataSource.ReadWorkloadIdentityOptions(
    builder.Configuration, "ProjectsConfig:Database:WorkloadIdentity");
builder.Services.AddSingleton<TokenCredential>(_ => new WorkloadIdentityCredential(runtimeIdentity));
builder.Services.AddSingleton<NpgsqlDataSource>(provider =>
    ProjectsConfigPostgresDataSource.Create(
        runtimeConnectionString, provider.GetRequiredService<TokenCredential>()));
builder.Services.AddSingleton<PlatformPolicyReadLoggerFactory>();
builder.Services.AddDbContextFactory<ProjectsConfigDbContext>((provider, options) =>
{
    options.UseLoggerFactory(provider.GetRequiredService<PlatformPolicyReadLoggerFactory>());
    options.UseNpgsql(
        provider.GetRequiredService<NpgsqlDataSource>(),
        npgsql => npgsql.MigrationsHistoryTable(
            "__ef_migrations_history", ProjectsConfigDbContext.Schema));
});
// Read-only eligibility copy of the AgentHost model bindings; malformed input stops startup, absent input means
// model choices are reported as unavailable.
builder.Services.AddSingleton(ModelBindingCapabilities.FromConfiguration(builder.Configuration));
builder.Services.AddScoped<ProjectsConfigService>(services => new(
    services.GetRequiredService<ProjectsConfigDbContext>(),
    services.GetRequiredService<ProviderCatalog>(),
    services.GetRequiredService<TimeProvider>(),
    services.GetService<IDbContextFactory<ProjectsConfigDbContext>>(),
    services.GetService<ModelBindingCapabilities>(),
    services.GetService<SkillContentObjectStore>(),
    services.GetService<NativeAcsPolicyEvaluator>(),
    builder.Configuration.GetValue<bool>("ProjectsConfig:AdmittedRunModelEgressEnabled")));
builder.Services.AddScoped<ModelProviderDraftService>(services => new(
    services.GetRequiredService<ProjectsConfigDbContext>(),
    services.GetRequiredService<TimeProvider>(),
    services.GetRequiredService<ModelBindingCapabilities>(),
    builder.Configuration.GetValue<bool>("ProjectsConfig:ProviderReferenceReservationsEnabled"),
    services.GetService<IEnvironmentHostRequestClient>()));
builder.Services.AddScoped<ModelProviderCredentialPublicationV2Service>();
BrokerProviderRemovalLegacyCheckClient.Register(builder.Services, builder.Configuration);
builder.Services.AddScoped<ModelProviderRemovalService>();
builder.Services.AddDataProtection()
    .SetApplicationName("Agentweaver.Projects.Config");
builder.Services.AddScoped<NativeAcsPolicyStore>();
builder.Services.AddSingleton(SkillReleasePublisherKeys.FromConfiguration(builder.Configuration));
builder.Services.AddScoped<SkillAdmissionService>();
builder.Services.AddScoped<SkillTrustProjectionService>();
builder.Services.AddMemoryCache();
// Missing OPA must not stop unrelated service functions. Policy validation then reports that OPA is unavailable.
ProjectsConfigNativePolicyRegistration.AddNativeAcsPolicyEvaluator(builder.Services, builder.Configuration);
builder.Services.AddSingleton<NativeAcsPolicyRequestGate>();
// History stays in Knowledge, so use the mounted backend CA and forward only the request caller.
builder.Services.AddHttpClient<KnowledgeAgentHistoryClient>(client =>
{
    client.BaseAddress = knowledgeOwnerAddress;
    client.Timeout = TimeSpan.FromSeconds(15);
})
    .RedactLoggedHeaders(["Authorization", "X-Agentweaver-Tenant"])
    .ConfigurePrimaryHttpMessageHandler(Agentweaver.Identity.RuntimeOwnerHttpTransport.CreateTrustedOwnerHandler);
builder.Services.AddScoped<ProjectRoleAssignmentService>();
builder.Services.AddScoped<ProjectSetupAuthorityAuditService>();
builder.Services.AddScoped<MarketplaceSourceStore>();
builder.Services.AddScoped<IProjectMarketplaceSourceStore>(
    provider => provider.GetRequiredService<MarketplaceSourceStore>());
builder.Services.AddScoped<ProjectMarketplaceSourceService>();
builder.Services.AddSingleton(SkillMarketplaceCatalog.FromConfiguration(builder.Configuration));
builder.Services.AddScoped<ProjectMarketplaceSkillContentService>();
builder.Services.AddHttpClient<SkillMarketplaceBrowseService>();
var (skillContentContainerUri, governanceCheckpointContainerUri) =
    ProjectBlobObjectStoreFactory.ReadContainerUris(builder.Configuration);
if (skillContentContainerUri is not null)
{
    builder.Services.AddSingleton<IObjectStore>(services =>
        ProjectBlobObjectStoreFactory.Create(skillContentContainerUri, services.GetRequiredService<TokenCredential>()));
    builder.Services.AddScoped<SkillContentObjectStore>();
}
builder.Services.AddScoped<ProjectGovernanceCheckpointStore>(services =>
    new ProjectGovernanceCheckpointStore(
        services.GetRequiredService<IDbContextFactory<ProjectsConfigDbContext>>(),
        governanceCheckpointContainerUri is null
            ? null
            : ProjectBlobObjectStoreFactory.Create(
                governanceCheckpointContainerUri,
                services.GetRequiredService<TokenCredential>()),
        services.GetRequiredService<TimeProvider>()));
builder.Services.AddScoped<SkillContentService>(services => new SkillContentService(
    services.GetRequiredService<ProjectsConfigDbContext>(),
    services.GetService<SkillContentObjectStore>(),
    services.GetRequiredService<ProjectsConfigService>(),
    services.GetRequiredService<TimeProvider>(),
    services.GetRequiredService<SkillAdmissionService>()));
builder.Services.AddScoped<ProjectGovernanceDecisionStore>();
builder.Services.AddScoped<ProjectSkillTrustEvidenceService>();
builder.Services.AddScoped<ISkillContentService>(services => services.GetRequiredService<SkillContentService>());
builder.Services.AddScoped<ISkillAssignmentService>(services => services.GetRequiredService<SkillContentService>());
builder.Services.AddSingleton(TimeProvider.System);
// Platform component owners are optional; unconfigured owners are reported as unknown.
builder.Services.AddPlatformComponentCollector(builder.Configuration);
builder.Services.AddHttpClient(RuntimeRateCardOwnerClient.HttpClientName, client =>
        client.Timeout = Timeout.InfiniteTimeSpan)
    .RedactLoggedHeaders(["Authorization"])
    .ConfigurePrimaryHttpMessageHandler(
        Agentweaver.Identity.RuntimeOwnerHttpTransport.CreateTrustedOwnerHandler);
builder.Services.AddSingleton<IRuntimeRateCardOwnerClient, RuntimeRateCardOwnerClient>();
builder.Services.AddSingleton(provider =>
    ProviderCatalogConfiguration.Load(provider.GetRequiredService<IConfiguration>()));

var authentication = builder.Configuration.GetSection("ProjectsConfig:Authentication");
var authority = authentication["Authority"];
var audience = authentication["Audience"];
if (!Uri.TryCreate(authority, UriKind.Absolute, out var authorityUri) ||
    authorityUri.Scheme != Uri.UriSchemeHttps ||
    string.IsNullOrWhiteSpace(audience))
    throw new InvalidOperationException(
        "Projects & Config authentication requires an HTTPS authority and an explicit audience.");

var brokerRunBindingAudience = authentication["BrokerRunBindingAudience"];
Uri? brokerRunBindingAudienceUri = null;
if (brokerRunBindingAudience is not null)
{
    if (!Uri.TryCreate(brokerRunBindingAudience, UriKind.Absolute, out var parsedBrokerAudience) ||
        parsedBrokerAudience is null ||
        parsedBrokerAudience.Scheme != Uri.UriSchemeHttps ||
        string.IsNullOrEmpty(parsedBrokerAudience.Host) ||
        !string.IsNullOrEmpty(parsedBrokerAudience.UserInfo) ||
        !string.IsNullOrEmpty(parsedBrokerAudience.Query) ||
        !string.IsNullOrEmpty(parsedBrokerAudience.Fragment) ||
        string.Equals(parsedBrokerAudience.AbsoluteUri, audience, StringComparison.Ordinal) ||
        Uri.TryCreate(audience, UriKind.Absolute, out var publicAudience) &&
        string.Equals(
            parsedBrokerAudience.AbsoluteUri,
            publicAudience.AbsoluteUri,
            StringComparison.Ordinal))
        throw new InvalidOperationException(
            "The private Broker audience must be a distinct, absolute HTTPS audience.");
    brokerRunBindingAudienceUri = parsedBrokerAudience;
}
BrokerRunBindingTlsIdentity.Configure(builder, brokerRunBindingAudienceUri is not null,
    applyHttpsDefaults: !platformPolicySourceEnabled);
var issueSyncIdentity = Agentweaver.Identity.IssueSyncServiceTransport.AddChannel(builder,
    IssueSyncAuthorityEndpoints.Channel, "ProjectsConfig:IssueSync:IdentityTls", "Projects", "IdentityBroker", true);
var providerHostRequestEnabled = Agentweaver.Identity.IssueSyncServiceTransport.AddChannel(builder,
    HttpEnvironmentHostRequestClient.ChannelKey, HttpEnvironmentHostRequestClient.SectionName, "Projects", "Environment", true,
    backendCaFile: null, allowWildcardBind: true);
var runtimePolicyReadEnabled = Agentweaver.Identity.IssueSyncServiceTransport.AddChannel(builder,
    RuntimePolicyReadEndpoints.ChannelKey, RuntimePolicyReadEndpoints.SectionName, "Projects", "Orchestrator", true,
    backendCaFile: null, allowWildcardBind: true);
if (providerHostRequestEnabled)
{
    builder.Services.AddScoped<IEnvironmentHostRequestClient>(services => new HttpEnvironmentHostRequestClient(
        services.GetRequiredService<IHttpClientFactory>(),
        services.GetRequiredKeyedService<Agentweaver.Identity.RuntimeServiceTlsIdentity>(
            HttpEnvironmentHostRequestClient.ChannelKey)));
    builder.Services.AddHostedService<ModelProviderHostRequestRelay>();
}
var platformPolicyProofEnabled = Agentweaver.Identity.IssueSyncServiceTransport.AddChannel(builder,
    HttpPlatformPolicyProofClient.ChannelKey, HttpPlatformPolicyProofClient.SectionName, "Projects", "PlatformPolicyWorker", false);
if (platformPolicyProofEnabled)
{
    builder.Services.AddScoped<IPlatformPolicyProofClient>(services => new HttpPlatformPolicyProofClient(
        services.GetRequiredService<IHttpClientFactory>(),
        services.GetRequiredKeyedService<Agentweaver.Identity.RuntimeServiceTlsIdentity>(
            HttpPlatformPolicyProofClient.ChannelKey)));
}
HostedModelCatalogPublicationTls.Configure(builder, "/var/run/service-backend-ca/ca.crt",
    applyHttpsDefaults: !platformPolicySourceEnabled);
PlatformPolicySourceTls.Configure(builder);
var loopbackCrl = Agentweaver.Identity.LoopbackCrlEndpoint.AddLoopbackCrl(builder);

builder.Services.AddSingleton(new ProjectsConfigIdentityOptions(authorityUri.AbsoluteUri));
builder.Services.AddScoped<ProjectAuthorizationOwner>();
builder.Services
    .AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(options =>
    {
        options.Authority = authorityUri.AbsoluteUri;
        options.Audience = audience;
        options.RequireHttpsMetadata = true;
        options.MapInboundClaims = false;
    });
if (brokerRunBindingAudienceUri is not null)
{
    builder.Services.AddAuthentication().AddJwtBearer(
        ProjectAuthorizationOwner.BrokerRunBindingAuthenticationScheme,
        options =>
        {
            options.Authority = authorityUri.AbsoluteUri;
            options.Audience = brokerRunBindingAudienceUri.AbsoluteUri;
            options.RequireHttpsMetadata = true;
            options.MapInboundClaims = false;
            options.TokenValidationParameters.ValidateIssuer = true;
            options.TokenValidationParameters.ValidIssuer = authorityUri.AbsoluteUri;
            options.TokenValidationParameters.ValidateAudience = true;
            options.TokenValidationParameters.ValidAudience = brokerRunBindingAudienceUri.AbsoluteUri;
            options.TokenValidationParameters.ValidateIssuerSigningKey = true;
            options.TokenValidationParameters.ValidateLifetime = true;
            options.TokenValidationParameters.RequireExpirationTime = true;
            options.TokenValidationParameters.RequireSignedTokens = true;
            options.TokenValidationParameters.ValidTypes =
                [ProjectAuthorizationOwner.BrokerRunBindingTokenType];
            options.TokenValidationParameters.ValidAlgorithms = [SecurityAlgorithms.RsaSha256];
            options.TokenValidationParameters.ClockSkew = TimeSpan.FromSeconds(5);
            options.Events = BrokerRunBindingTokenValidation.CreateEvents(TimeProvider.System);
        });
    builder.Services.AddAuthentication().AddJwtBearer(
        ProjectAuthorizationOwner.BrokerCredentialPublicationAuthenticationScheme,
        options =>
        {
            options.Authority = authorityUri.AbsoluteUri;
            options.Audience = brokerRunBindingAudienceUri.AbsoluteUri;
            options.RequireHttpsMetadata = true;
            options.MapInboundClaims = false;
            options.TokenValidationParameters.ValidateIssuer = true;
            options.TokenValidationParameters.ValidIssuer = authorityUri.AbsoluteUri;
            options.TokenValidationParameters.ValidateAudience = true;
            options.TokenValidationParameters.ValidAudience = brokerRunBindingAudienceUri.AbsoluteUri;
            options.TokenValidationParameters.ValidateIssuerSigningKey = true;
            options.TokenValidationParameters.ValidateLifetime = true;
            options.TokenValidationParameters.RequireExpirationTime = true;
            options.TokenValidationParameters.RequireSignedTokens = true;
            options.TokenValidationParameters.ValidTypes =
                [ProjectAuthorizationOwner.BrokerCredentialPublicationTokenType];
            options.TokenValidationParameters.ValidAlgorithms = [SecurityAlgorithms.RsaSha256];
            options.TokenValidationParameters.ClockSkew = TimeSpan.FromSeconds(5);
            options.Events = BrokerRunBindingTokenValidation.CreateEvents(TimeProvider.System);
        });
}
builder.Services.AddAuthorization(options =>
{
    if (brokerRunBindingAudienceUri is not null)
    {
        options.AddPolicy(
            ProjectAuthorizationOwner.BrokerRunBindingAuthorizationPolicy,
            policy => policy
                .AddAuthenticationSchemes(ProjectAuthorizationOwner.BrokerRunBindingAuthenticationScheme)
                .RequireAuthenticatedUser());
        options.AddPolicy(
            ProjectAuthorizationOwner.BrokerCredentialPublicationAuthorizationPolicy,
            policy => policy
                .AddAuthenticationSchemes(ProjectAuthorizationOwner.BrokerCredentialPublicationAuthenticationScheme)
                .RequireAuthenticatedUser());
    }
});
builder.Services.ConfigureHttpJsonOptions(options =>
{
    options.SerializerOptions.UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow;
    options.SerializerOptions.Converters.Add(
        new System.Text.Json.Serialization.JsonStringEnumConverter(System.Text.Json.JsonNamingPolicy.CamelCase));
});

var knownProviderListeners = new List<string>();
if (providerHostRequestEnabled)
    knownProviderListeners.Add(HttpEnvironmentHostRequestClient.ChannelKey);
if (runtimePolicyReadEnabled)
    knownProviderListeners.Add(RuntimePolicyReadEndpoints.ChannelKey);

Agentweaver.Identity.KestrelEndpointComposition.AddHostingUrlFallback(
    builder,
    knownProviderListeners,
    hasLoopbackListener: loopbackCrl is not null);

var app = builder.Build();
var dataSource = app.Services.GetRequiredService<NpgsqlDataSource>();
var dbOptions = app.Services.GetRequiredService<DbContextOptions<ProjectsConfigDbContext>>();
await ProjectsConfigMigrator.VerifyMigrationsAppliedAsync(dataSource, dbOptions);
await ProjectsConfigMigrator.VerifyRuntimeAuthorityReadOnlyAsync(dataSource);
app.UseRouting();
app.UseTargetContextNoStore();
app.UseModelProviderDraftNoStore();
app.UseModelProviderCredentialPublicationNoStore();
if (platformPolicySourceEnabled)
    app.UsePlatformPolicySourceGuard(
        app.Services.GetRequiredService<PlatformPolicySourceTlsIdentity>().ListenerPort);
app.UseAuthentication();
app.UseAuthorization();
app.UseModelProviderDraftBodyLimit();
app.MapGet("/health/live", () => Results.Ok(new { status = "live" }));
app.MapGet("/health/ready", async (ProjectsConfigDbContext db, CancellationToken cancellationToken) =>
    await db.Database.CanConnectAsync(cancellationToken)
        ? Results.Ok(new { status = "ready" })
        : Results.StatusCode(StatusCodes.Status503ServiceUnavailable));
app.MapProjectConfigEndpoints(enableBrokerRunBinding: brokerRunBindingAudienceUri is not null);
if (platformPolicySourceEnabled)
    app.MapPlatformPolicySource();
app.MapP1ProjectSetupEndpoint();
app.MapIssueSyncAuthority(issueSyncIdentity);
app.MapRuntimePolicyRead(runtimePolicyReadEnabled);
app.MapProviderHostRequestProof(providerHostRequestEnabled);
Agentweaver.Identity.LoopbackCrlEndpoint.MapLoopbackCrl(app, loopbackCrl);
app.MapSkillMarketplaceEndpoints();
app.MapSkillContentEndpoints();
app.Run();

public partial class Program;

namespace Agentweaver.Projects.Config
{
    internal static class ProjectsConfigNativePolicyRegistration
    {
        internal static void AddNativeAcsPolicyEvaluator(
            IServiceCollection services,
            IConfiguration configuration)
        {
            if (configuration["ACS_OPA_PATH"] is { } acsOpaPath &&
                !string.IsNullOrWhiteSpace(acsOpaPath) &&
                Path.IsPathFullyQualified(acsOpaPath))
            {
                services.AddSingleton(new NativeAcsArtifactValidator(acsOpaPath));
                services.AddScoped(provider => new NativeAcsPolicyEvaluator(
                    provider.GetRequiredService<NativeAcsArtifactValidator>(),
                    Path.GetFullPath(Path.Combine(Path.GetTempPath(), "acs-evaluation"))));
            }
        }
    }
}
