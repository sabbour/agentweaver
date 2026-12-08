extern alias AzureIdentity;

using System.Collections.Immutable;
using Agentweaver.Orchestrator;
using Agentweaver.Abstractions;
using Agentweaver.Identity;
using Agentweaver.Orchestrator.Core;
using Agentweaver.Persistence.Postgres;
using Agentweaver.Providers;
using Agentweaver.SourceControl;
using Azure.Core;
using Npgsql;
using OpenIddict.Validation.AspNetCore;
using WorkloadIdentityCredential =
    AzureIdentity::Azure.Identity.WorkloadIdentityCredential;

// Configure the orchestrator's database, owner clients, authentication, and endpoints.
// The standalone migration and startup-cutover check paths exit before registering or starting the web application.
var migrate = args.SequenceEqual(["--migrate"], StringComparer.Ordinal);
if (args.Contains("--migrate", StringComparer.Ordinal) && !migrate)
    throw new ArgumentException("The --migrate command must be used by itself.", nameof(args));
var checkStartupCutover = args.SequenceEqual(["--check-startup-cutover"], StringComparer.Ordinal);
if (args.Contains("--check-startup-cutover", StringComparer.Ordinal) && !checkStartupCutover)
    throw new ArgumentException("The --check-startup-cutover command must be used by itself.", nameof(args));

var builder = WebApplication.CreateBuilder(migrate || checkStartupCutover ? [] : args);
builder.WebHost.ConfigureKestrel(server => server.Limits.MaxRequestBodySize = 64 * 1024);
var schema = builder.Configuration["Orchestrator:Schema"] ?? "orchestrator";
if (checkStartupCutover)
{
    var environmentSchema = builder.Configuration["Environment:Schema"] ?? "environment";
    var migration = CoordinationPostgresDataSource.ReadConnection(
        builder.Configuration,
        "OrchestratorMigration",
        "Orchestrator:Migration:WorkloadIdentity");
    var migrationCredential = new WorkloadIdentityCredential(migration.Identity);
    await using var migrationDataSource = CoordinationPostgresDataSource.Create(
        migration.ConnectionString, migrationCredential);
    var census = await StartupCutoverCheck.RunAsync(migrationDataSource, schema, environmentSchema);
    Console.WriteLine(census.FormatMarker());
    if (census.FormatDiagnosticMarker() is { } diagnosticMarker)
        Console.WriteLine(diagnosticMarker);
    if (!census.IsReady)
        Environment.ExitCode = 1;
    return;
}
if (migrate)
{
    var migration = CoordinationPostgresDataSource.ReadConnection(
        builder.Configuration,
        "OrchestratorMigration",
        "Orchestrator:Migration:WorkloadIdentity");
    // An optional runtime role turns on the plan-gated grant step used by the maintenance Job.
    // The plan is checked before any connection, so a wrong hash, role, schema, or catalog
    // stops the Job before it migrates anything.
    var runtimeRole = builder.Configuration["Orchestrator:Migration:RuntimeRole"];
    var plannedGrants = string.IsNullOrWhiteSpace(runtimeRole)
        ? null
        : PlannedRuntimeGrants.Load("orchestrator", schema, runtimeRole,
            builder.Configuration["Orchestrator:Migration:PlanSha256"] ?? "",
            CoordinationOwnerMigrator.SupportedVersions);
    var migrationCredential = new WorkloadIdentityCredential(migration.Identity);
    await using var migrationDataSource = CoordinationPostgresDataSource.Create(
        migration.ConnectionString, migrationCredential);
    await CoordinationOwnerMigrator.MigrateAsync(migrationDataSource, schema);
    if (plannedGrants is not null)
    {
        // If grant application fails, a retry skips migration versions already in the ledger; grants are idempotent.
        // The marker carries the final ledger for the run receipt.
        await using var grantConnection = await migrationDataSource.OpenConnectionAsync();
        await PlannedRuntimeGrants.ApplyAndVerifyAsync(grantConnection, plannedGrants);
        var applied = await PlannedRuntimeGrants.ReadVersionsAsync(
            grantConnection, schema, "coordination_schema_migrations");
        Console.WriteLine(PlannedRuntimeGrants.FormatMarker(plannedGrants, applied));
    }
    return;
}

var runtime = CoordinationPostgresDataSource.ReadConnection(
    builder.Configuration,
    "Orchestrator",
    "Orchestrator:Database:WorkloadIdentity");
var credential = new WorkloadIdentityCredential(runtime.Identity);
var issuer = Required(builder.Configuration, "Identity:Issuer");
if (!Uri.TryCreate(issuer, UriKind.Absolute, out var issuerUri) ||
    issuerUri.Scheme != Uri.UriSchemeHttps)
    throw new InvalidOperationException("Identity issuer must be an absolute HTTPS URI.");
var audience = Required(builder.Configuration, "Identity:Audience");
var projects = builder.Configuration.GetSection("ProjectsConfig:AuthorizationContext");
var events = builder.Configuration.GetSection("EventsAndSessions:Authorization");
var options = new OrchestratorOptions(
    issuerUri.AbsoluteUri,
    audience,
    projects["OwnerBaseAddress"] ?? string.Empty,
    projects["Audience"] ?? string.Empty,
    events["OwnerBaseAddress"] ?? string.Empty,
    events["Audience"] ?? string.Empty,
    schema);
var secretRedemption = builder.Configuration.GetSection("Identity:SecretRedemption");
var secretRedemptionOptions = new SourceControlSecretRedemptionOptions(
    issuerUri.AbsoluteUri,
    audience,
    secretRedemption["Audience"],
    secretRedemption["OwnerBaseAddress"]);
var sourceControlOwnerAddressValue =
    builder.Configuration["Orchestrator:SourceControlOwner:OwnerBaseAddress"];
MafSourceControlOwnerOptions? sourceControlOwnerOptions = null;
if (sourceControlOwnerAddressValue is not null)
{
    if (!Uri.TryCreate(sourceControlOwnerAddressValue, UriKind.Absolute, out var sourceControlOwnerAddress))
        throw new InvalidOperationException("The Source Control owner address must be an absolute HTTPS URI.");
    sourceControlOwnerOptions = new MafSourceControlOwnerOptions(
        RuntimeOwnerHttpTransport.RequireOwnerAddress(sourceControlOwnerAddress));
}
const string providerCatalogSection = "ProjectsConfig:ProviderCatalog";
var providerCatalog = builder.Configuration.GetSection(providerCatalogSection).Exists()
    ? ProviderCatalogConfiguration.Load(builder.Configuration, providerCatalogSection)
    : CreateEmptyProviderCatalog();
var agentGovernancePolicyOptions = ReadAgentGovernancePolicyOptions(builder.Configuration);
var sourceControlWorkspaceRoot = builder.Configuration["SourceControl:WorkspaceRoot"];
if (sourceControlWorkspaceRoot is not null &&
    (string.IsNullOrWhiteSpace(sourceControlWorkspaceRoot) ||
     !Path.IsPathFullyQualified(sourceControlWorkspaceRoot)))
    throw new InvalidOperationException(
        "Source Control workspace root must be an absolute filesystem path.");

builder.Services.AddSingleton<TokenCredential>(credential);
builder.Services.AddSingleton<NpgsqlDataSource>(_ =>
    CoordinationPostgresDataSource.Create(runtime.ConnectionString, credential));
builder.Services.AddSingleton(options);
builder.Services.AddSingleton(providerCatalog);
builder.Services.AddSingleton<ProviderResolver>();
builder.Services.AddSingleton<AgtPolicyProvider>();
builder.Services.AddSingleton(services => new WorkflowGenerationJobStore(
    services.GetRequiredService<NpgsqlDataSource>(), options.Schema));
if (agentGovernancePolicyOptions is not null)
    builder.Services.AddSingleton(agentGovernancePolicyOptions);
builder.Services.AddHttpContextAccessor();
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton(services => new IssueSyncStore(
    services.GetRequiredService<NpgsqlDataSource>(), options.Schema));
var issueSyncEnabled = IssueSyncServiceTransport.AddChannel(builder, IssueSyncAuthorityClient.Channel,
    "Orchestrator:IssueSync:IdentityTls", "Orchestrator", "IdentityBroker", false);
_ = IssueSyncServiceTransport.AddChannel(
    builder,
    ProjectsRunSelectionClient.RuntimePolicyReadChannelKey,
    ProjectsRunSelectionClient.RuntimePolicyReadSectionName,
    "Orchestrator",
    "Projects",
    listener: false);
builder.Services.AddHttpClient(string.Empty)
    .ConfigurePrimaryHttpMessageHandler(RuntimeOwnerHttpTransport.CreateTrustedOwnerHandler);
var knowledgeOwnerAddressValue = builder.Configuration["Orchestrator:KnowledgeOwner:OwnerBaseAddress"];
if (knowledgeOwnerAddressValue is not null)
{
    if (!Uri.TryCreate(knowledgeOwnerAddressValue, UriKind.Absolute, out var knowledgeOwnerAddress))
        throw new InvalidOperationException("The Knowledge owner address must be an absolute HTTPS URI.");
    var knowledgeOwner = RuntimeOwnerHttpTransport.RequireOwnerAddress(knowledgeOwnerAddress);
    builder.Services.AddHttpClient("maf-scribe-knowledge", client => client.Timeout = TimeSpan.FromSeconds(30))
        .ConfigurePrimaryHttpMessageHandler(RuntimeOwnerHttpTransport.CreateTrustedOwnerHandler);
    builder.Services.AddTransient(services => new MafScribeKnowledgeClient(
        services.GetRequiredService<IHttpClientFactory>().CreateClient("maf-scribe-knowledge"), knowledgeOwner));
}
if (sourceControlOwnerOptions is not null)
{
    builder.Services.AddSingleton(sourceControlOwnerOptions);
    builder.Services.AddHttpClient<MafSourceControlOwnerClient>(client =>
            client.Timeout = TimeSpan.FromSeconds(30))
        .ConfigurePrimaryHttpMessageHandler(RuntimeOwnerHttpTransport.CreateTrustedOwnerHandler);
}
if (issueSyncEnabled)
{
    builder.Services.AddScoped<IIssueSyncAuthority, IssueSyncAuthorityClient>();
    builder.Services.AddScoped<IssueSyncEngine>();
    builder.Services.AddHostedService<IssueSyncWorker>();
}
builder.Services.AddSingleton(services => new CoordinationOwnerStore(
    services.GetRequiredService<NpgsqlDataSource>(),
    options.Schema,
    services.GetRequiredService<TimeProvider>(),
    services.GetRequiredService<CoordinatorDecisionOwnerStore>()));
builder.Services.AddScoped<SessionSuspendResumeCoordinator>();
builder.Services.AddSingleton(services => new CoordinatorRunSelectionContextStore(
    services.GetRequiredService<NpgsqlDataSource>(),
    options.Schema,
    services.GetRequiredService<ProviderCatalog>(),
    services.GetRequiredService<ProviderResolver>(),
    services.GetServices<ICoordinatorSandboxResourceProvider>()));
builder.Services.AddSingleton(services => new CoordinatorDecisionOwnerStore(
    services.GetRequiredService<NpgsqlDataSource>(),
    options.Schema,
    services.GetRequiredService<CoordinatorRunSelectionContextStore>(),
    services.GetRequiredService<TimeProvider>()));
builder.Services.AddSingleton(services => new ChiefOfStaffStore(
    services.GetRequiredService<NpgsqlDataSource>(),
    options.Schema));
builder.Services.AddSingleton(services => new ProjectRunReadStore(
    services.GetRequiredService<NpgsqlDataSource>(),
    options.Schema));
builder.Services.AddSingleton(services => new ProjectIssueReadStore(
    services.GetRequiredService<NpgsqlDataSource>(),
    options.Schema));
builder.Services.AddSingleton(services => new ProjectPullRequestReadStore(
    services.GetRequiredService<NpgsqlDataSource>(),
    options.Schema));
builder.Services.AddSingleton(services => new BacklogOwnerStore(
    services.GetRequiredService<NpgsqlDataSource>(),
    options.Schema));
builder.Services.AddSingleton(services => new UserNotificationStore(
    services.GetRequiredService<NpgsqlDataSource>(),
    options.Schema));
builder.Services.AddSingleton(services => new SourceControlOwnerStore(
    services.GetRequiredService<NpgsqlDataSource>(),
    options.Schema,
    services.GetRequiredService<ProviderCatalog>(),
    services.GetRequiredService<ProviderResolver>()));
builder.Services.AddSingleton(services => new ReviewedRemoteToolSnapshotStore(
    services.GetRequiredService<NpgsqlDataSource>(),
    options.Schema));
builder.Services.AddSingleton<IReviewedRemoteToolSnapshotResolver>(services =>
    services.GetRequiredService<ReviewedRemoteToolSnapshotStore>());
builder.Services.AddSingleton<ExecutableActionGrantOwnerStore>();
builder.Services.AddSingleton<IExecutableActionGrantOwnerLookup>(services =>
    services.GetRequiredService<ExecutableActionGrantOwnerStore>());
builder.Services.AddSingleton<IExecutableActionSourceReceiptWriter>(services =>
    services.GetRequiredService<ExecutableActionGrantOwnerStore>());
builder.Services.AddSingleton<IExecutableActionPolicyEvaluationReceiptWriter>(services =>
    services.GetRequiredService<ExecutableActionGrantOwnerStore>());
builder.Services.AddSingleton(services => new MafChildSpawnAuthorizationOwnerStore(
    services.GetRequiredService<NpgsqlDataSource>(),
    options,
    services.GetRequiredService<TimeProvider>()));
builder.Services.AddScoped<MafChildSpawnAuthorizationOwner>();
builder.Services.AddSingleton(services => new PostgresMafCheckpointStore(
    services.GetRequiredService<NpgsqlDataSource>(),
    options.Schema,
    services.GetService<IObjectStore>()));
builder.Services.AddSingleton(services => new MafExecutionOutputWitnessStore(options.Schema));
builder.Services.AddSingleton<IBacklogPrerequisiteEvidenceReader>(services =>
    new MafBacklogPrerequisiteEvidenceReader(
        services.GetRequiredService<NpgsqlDataSource>(),
        services.GetRequiredService<BacklogOwnerStore>(),
        services.GetRequiredService<CoordinationOwnerStore>(),
        services.GetRequiredService<CoordinatorDecisionOwnerStore>(),
        services.GetRequiredService<CoordinatorRunSelectionContextStore>(),
        services.GetRequiredService<SourceControlOwnerStore>(),
        services.GetRequiredService<PostgresMafCheckpointStore>(),
        services.GetRequiredService<MafExecutionOutputWitnessStore>()));
builder.Services.AddHttpClient<ProjectsRunSelectionClient>()
    .ConfigurePrimaryHttpMessageHandler(RuntimeOwnerHttpTransport.CreateTrustedOwnerHandler);
builder.Services.AddHttpClient<EventsAddressedMessageClient>()
    .ConfigurePrimaryHttpMessageHandler(RuntimeOwnerHttpTransport.CreateTrustedOwnerHandler);
builder.Services.AddHttpClient<RuntimeRunAdmissionClient>(client => client.Timeout = TimeSpan.FromSeconds(20))
    .ConfigurePrimaryHttpMessageHandler(RuntimeOwnerHttpTransport.CreateTrustedOwnerHandler);
var agentHostClientTlsSection = builder.Configuration.GetSection("Orchestrator:RuntimeBootstrap:AgentHostClientTls");
var agentHostClientCert = agentHostClientTlsSection.Exists()
    ? (agentHostClientTlsSection.Get<RuntimeServiceTlsClientOptions>()
        ?? throw new InvalidOperationException("Invalid AgentHost client TLS configuration."))
        .LoadCertificate(TimeProvider.System)
    : null;
if (agentHostClientCert is not null)
    builder.Services.AddKeyedSingleton("agenthost-client-tls", agentHostClientCert);
builder.Services.AddHttpClient("casting-generation-host", client => client.Timeout = TimeSpan.FromSeconds(120))
    .ConfigurePrimaryHttpMessageHandler(() =>
    {
        var handler = RuntimeOwnerHttpTransport.CreateTrustedOwnerHandler();
        if (agentHostClientCert is not null)
        {
            handler.ClientCertificateOptions = ClientCertificateOption.Manual;
            handler.ClientCertificates.Add(agentHostClientCert);
        }
        return handler;
    });
builder.Services.AddHttpClient("casting-generation-host-pinned", client => client.Timeout = TimeSpan.FromSeconds(120))
    .ConfigurePrimaryHttpMessageHandler(() => RuntimeSandboxHttpTransport.CreatePinnedHandler(agentHostClientCert));
builder.Services.AddHttpClient("maf-execution-host", client => client.Timeout = TimeSpan.FromSeconds(120))
    .ConfigurePrimaryHttpMessageHandler(() =>
    {
        var handler = RuntimeOwnerHttpTransport.CreateTrustedOwnerHandler();
        if (agentHostClientCert is not null)
        {
            handler.ClientCertificateOptions = ClientCertificateOption.Manual;
            handler.ClientCertificates.Add(agentHostClientCert);
        }
        return handler;
    });
builder.Services.AddHttpClient("maf-execution-host-pinned", client => client.Timeout = TimeSpan.FromSeconds(120))
    .ConfigurePrimaryHttpMessageHandler(() => RuntimeSandboxHttpTransport.CreatePinnedHandler(agentHostClientCert));
builder.Services.AddSingleton(secretRedemptionOptions);
builder.Services.AddHttpClient<SourceControlSecretRedemptionClient>()
    .ConfigurePrimaryHttpMessageHandler(RuntimeOwnerHttpTransport.CreateTrustedOwnerHandler);
builder.Services.AddHttpClient<GitHubSourceControlAdapter>(client =>
    {
        client.BaseAddress = new Uri("https://api.github.com/");
    })
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
builder.Services.AddTransient<ISourceControlAdapter>(services =>
    services.GetRequiredService<GitHubSourceControlAdapter>());
builder.Services.AddTransient<ISourceControlIssueAdapter>(services =>
    services.GetRequiredService<GitHubSourceControlAdapter>());
builder.Services.AddTransient<ISourceControlTeamSyncAdapter>(services =>
    services.GetRequiredService<GitHubSourceControlAdapter>());
builder.Services.AddTransient<ISourceControlWorkspaceAdapter>(services =>
    services.GetRequiredService<GitHubSourceControlAdapter>());
builder.Services.AddScoped<ProjectTeamSyncTokenClient>();
builder.Services.AddScoped<IProjectTeamSyncTokenClient>(services =>
    services.GetRequiredService<ProjectTeamSyncTokenClient>());
if (sourceControlWorkspaceRoot is not null)
    builder.Services.AddSingleton(new GitWorkspaceManager(sourceControlWorkspaceRoot));
builder.Services.AddTransient<IExecutableActionPolicyEvaluationJournal>(services =>
    services.GetRequiredService<EventsAddressedMessageClient>());
builder.Services.AddScoped(services => new ExecutableActionGuard(
    services.GetService<AgtPolicyProvider>(),
    services.GetService<AgtPolicyProviderOptions>(),
    services.GetService<IExecutableActionPolicyEvaluationJournal>(),
    services.GetService<IExecutableActionGrantOwnerLookup>(),
    services.GetRequiredService<TimeProvider>(),
    services.GetService<IExecutableActionSourceReceiptWriter>(),
    services.GetService<IExecutableActionPolicyEvaluationReceiptWriter>()));
// Registers the ordered Guardrails checks. Prompt Shields is added only when its settings section exists.
builder.Services.AddGuardrails(builder.Configuration, options.Schema);
var runtimeRegistrationEnabled = builder.Services.AddRuntimeRegistrationOwner(builder.Configuration, options);
_ = builder.Services.AddRuntimeRunStart(builder.Configuration, options, runtimeRegistrationEnabled);
if (runtimeRegistrationEnabled)
{
    builder.Services.AddSingleton<WorkflowGenerationWorkQueue>();
    builder.Services.AddScoped<WorkflowGenerationExecutor>();
    builder.Services.AddHostedService<WorkflowGenerationBackgroundService>();
}
var remoteToolTlsSection = builder.Configuration.GetSection("Orchestrator:RemoteToolResults:Tls");
if (remoteToolTlsSection.Exists())
{
    if (!runtimeRegistrationEnabled)
        throw new InvalidOperationException("Remote tool result TLS requires the runtime registration owner.");
    var tlsOptions = (remoteToolTlsSection.Get<RuntimeServiceTlsOptions>()
        ?? throw new InvalidOperationException("The remote tool result TLS profile is required."))
        .Validate("Orchestrator", "EventsAndSessions");
    var endpointUrl = builder.Configuration["Kestrel:Endpoints:RemoteToolResults:Url"];
    if (!Uri.TryCreate(endpointUrl, UriKind.Absolute, out var endpoint) ||
        endpoint.Scheme != Uri.UriSchemeHttps || endpoint.Port != tlsOptions.ListenerPort)
        throw new InvalidOperationException("Configure the dedicated HTTPS RemoteToolResults Kestrel endpoint.");
    builder.Services.AddSingleton(tlsOptions);
    builder.Services.AddSingleton(_ =>
        new RuntimeServiceTlsIdentity(tlsOptions, "Orchestrator", "EventsAndSessions"));
    builder.Services.AddHttpClient<ReviewedRemoteToolResultClient>(client => client.Timeout = TimeSpan.FromSeconds(15))
        .ConfigurePrimaryHttpMessageHandler(services =>
            services.GetRequiredService<RuntimeServiceTlsIdentity>().CreateHandler());
    builder.Services.AddScoped<IReviewedRemoteToolResultWriter>(services =>
        services.GetRequiredService<ReviewedRemoteToolResultClient>());
    builder.WebHost.ConfigureKestrel(server =>
        server.Configure(builder.Configuration.GetSection("Kestrel")).Endpoint("RemoteToolResults", endpoint =>
        {
            var tls = server.ApplicationServices.GetRequiredService<RuntimeServiceTlsIdentity>();
            endpoint.HttpsOptions.ServerCertificate = tls.Certificate;
            endpoint.HttpsOptions.SslProtocols = RuntimeServiceTlsIdentity.AllowedProtocols;
            endpoint.HttpsOptions.ClientCertificateMode =
                Microsoft.AspNetCore.Server.Kestrel.Https.ClientCertificateMode.RequireCertificate;
            endpoint.HttpsOptions.CheckCertificateRevocation = true;
            endpoint.HttpsOptions.ClientCertificateValidation = tls.AcceptClientCertificate;
        }));
}
if (runtimeRegistrationEnabled)
{
    builder.Services.AddHttpClient<MafBuildTestEnvironmentClient>(client => client.Timeout = TimeSpan.FromSeconds(15))
        .ConfigurePrimaryHttpMessageHandler(RuntimeOwnerHttpTransport.CreateTrustedOwnerHandler);
    builder.Services.AddScoped<ReviewedRemoteToolResultVerifier>();
}
builder.AddRemoteMcpCallVerificationTls(runtimeRegistrationEnabled);
builder.AddReviewedRemoteToolTransport(runtimeRegistrationEnabled);
var runtimeUsageEnabled = builder.Services.AddRuntimeUsageSource(builder.Configuration);
if (runtimeRegistrationEnabled && !runtimeUsageEnabled)
    builder.Services.AddSingleton<RuntimeUsageSourceStore>();
if (remoteToolTlsSection.Exists() && !runtimeUsageEnabled)
    throw new InvalidOperationException("Remote tool result TLS requires the current native SDK source owner.");
builder.Services.AddAuthentication(OpenIddictValidationAspNetCoreDefaults.AuthenticationScheme);
builder.Services.AddOpenIddict().AddValidation(validation =>
{
    validation.SetIssuer(issuerUri);
    validation.AddAudiences(audience);
    validation.UseSystemNetHttp();
    validation.UseAspNetCore();
});
builder.Services.AddAuthorization();
var platformComponentAuthentication =
    PlatformComponentServiceAuthenticationOptions.ReadOptional(builder.Configuration, audience);
builder.Services.AddPlatformComponentServiceAuthentication(platformComponentAuthentication);
builder.Services.ConfigureHttpJsonOptions(json =>
{
    json.SerializerOptions.UnmappedMemberHandling =
        System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow;
    json.SerializerOptions.MaxDepth = 16;
    json.SerializerOptions.Converters.Add(new System.Text.Json.Serialization.JsonStringEnumConverter(
        System.Text.Json.JsonNamingPolicy.CamelCase));
});

var loopbackCrl = LoopbackCrlEndpoint.AddLoopbackCrl(builder);
KestrelEndpointComposition.AddHostingUrlFallback(
    builder,
    knownProviderListenerNames: [],
    hasLoopbackListener: loopbackCrl is not null);

var app = builder.Build();
var dataSource = app.Services.GetRequiredService<NpgsqlDataSource>();
var readinessFailureLogger = new ReadinessFailureLogger(app.Logger);
await CoordinationOwnerMigrator.VerifyAsync(dataSource, schema);
app.UseRunEgressNoStore();
app.UseAuthentication();
app.UseAuthorization();
app.MapGet("/health/live", () => Results.Ok(new { status = "live" }));
app.MapGet("/health/ready", async (CancellationToken cancellationToken) =>
{
    try
    {
        await CoordinationOwnerMigrator.VerifyAsync(dataSource, schema, cancellationToken);
        return Results.Ok(new { status = "ready" });
    }
    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
    {
        throw;
    }
    catch (Exception exception) when (exception is not OutOfMemoryException)
    {
        readinessFailureLogger.TryLog(exception);
        return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
    }
});
app.MapCoordinationEndpoints();
app.MapProjectRunEndpoints();
app.MapProjectSourceControlEndpoints();
app.MapChiefOfStaffEndpoints();
app.MapBacklogEndpoints();
app.MapIssueSync();
app.MapUserNotificationEndpoints();
app.MapSuspendResumeEndpoints();
app.MapSourceControlEndpoints();
if (runtimeRegistrationEnabled)
{
    app.MapRuntimeObservationV1Endpoint();
    app.MapRuntimeRegistrationEndpoints();
    app.MapReviewedRemoteToolResultEndpoints();
    app.MapRuntimeSuspendResumeEndpoints();
    app.MapCastingGenerationExecutionEndpoints();
    app.MapWorkflowGenerationEndpoints();
}
if (runtimeUsageEnabled)
{
    app.MapRuntimeUsageSourceEndpoints();
}
// Reports Policy, Guardrails, and Source Control from the frozen provider catalog.
app.MapPlatformComponentOwner(platformComponentAuthentication, (services, ct) =>
    PlatformComponentCatalogReporter.CreateOwnerReportAsync(
        PlatformComponentOwners.Orchestrator,
        async token =>
        {
            await CoordinationOwnerMigrator.VerifyAsync(dataSource, schema, token);
            return true;
        },
        (readiness, observedAt) =>
        [
            PlatformComponentCatalogReporter.DescribeArea(providerCatalog, ProviderSeam.Policy, readiness, observedAt),
            PlatformComponentCatalogReporter.DescribeArea(providerCatalog, ProviderSeam.Guardrails, readiness, observedAt),
            PlatformComponentCatalogReporter.DescribeArea(providerCatalog, ProviderSeam.SourceControl, readiness, observedAt),
        ],
        services.GetRequiredService<TimeProvider>(),
        ct));
app.MapLoopbackCrl(loopbackCrl);
app.Run();

static string Required(IConfiguration configuration, string key) =>
    !string.IsNullOrWhiteSpace(configuration[key])
        ? configuration[key]!
        : throw new InvalidOperationException($"Missing required configuration '{key}'.");

static ProviderCatalog CreateEmptyProviderCatalog() =>
    ProviderCatalog.Create([], [], []).Value
    ?? throw new InvalidOperationException("An empty provider catalog could not be constructed.");

static AgtPolicyProviderOptions? ReadAgentGovernancePolicyOptions(IConfiguration configuration)
{
    const string sectionName = "AgentGovernance:Policy";
    var section = configuration.GetSection(sectionName);
    if (!section.Exists())
        return null;

    if (!long.TryParse(section["ResourceGeneration"], out var generation))
        throw new InvalidOperationException(
            $"Missing or invalid configuration '{sectionName}:ResourceGeneration'.");
    var documents = section.GetSection("PlatformPolicyDocuments")
        .GetChildren()
        .Select(item => item.Value)
        .Where(value => !string.IsNullOrWhiteSpace(value))
        .Select(value => value!)
        .ToImmutableArray();
    var options = new AgtPolicyProviderOptions(
        Required(configuration, sectionName + ":ResourceId"),
        generation,
        Required(configuration, sectionName + ":OptionsRevision"),
        documents);
    options.Validate();
    return options;
}

/// <summary>
/// Entry-point marker used by integration tests to locate the orchestrator application.
/// </summary>
public partial class Program;
