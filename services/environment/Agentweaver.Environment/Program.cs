extern alias AzureIdentity;

using System.Collections.Immutable;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Agentweaver.Abstractions;
using Agentweaver.Environment;
using Agentweaver.Identity;
using Agentweaver.Persistence.Postgres;
using Agentweaver.Providers;
using Agentweaver.Providers.Storage.AzureFiles;
using Agentweaver.Providers.Sandbox.AgentSandbox;
using Azure.Core;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using WorkloadIdentityCredential = AzureIdentity::Azure.Identity.WorkloadIdentityCredential;
using static Program;

// Starts the Environment API, or runs an explicit database migration or target-registry maintenance command.
var runMigrations = args.Length == 1 && args[0] == "--migrate";
if (args.Contains("--migrate", StringComparer.Ordinal) && !runMigrations)
    throw new ArgumentException("The --migrate command must be used by itself.", nameof(args));
var provisionPeerRoles = args.Length == 1 && args[0] == "--provision-platform-policy-peer-roles";
if (args.Contains("--provision-platform-policy-peer-roles", StringComparer.Ordinal) && !provisionPeerRoles)
    throw new ArgumentException("The --provision-platform-policy-peer-roles command must be used by itself.", nameof(args));
var enrollTargetFile = args.Length == 2 && args[0] == "--enroll-platform-policy-target" ? args[1] : null;
var withdrawTargetFile = args.Length == 2 && args[0] == "--withdraw-platform-policy-target" ? args[1] : null;
if ((args.Contains("--enroll-platform-policy-target", StringComparer.Ordinal) && enrollTargetFile is null) ||
    (args.Contains("--withdraw-platform-policy-target", StringComparer.Ordinal) && withdrawTargetFile is null))
    throw new ArgumentException("Target enrollment and withdrawal commands require a single JSON file path.", nameof(args));

var isMaintenanceCommand = runMigrations || provisionPeerRoles || enrollTargetFile is not null || withdrawTargetFile is not null;
var builder = WebApplication.CreateBuilder(isMaintenanceCommand ? [] : args);
if (isMaintenanceCommand)
{
    var migration = EnvironmentPostgresDataSource.ReadMigrationConnection(builder.Configuration);
    var migrationCredential = EnvironmentPostgresDataSource.CreateCredential(migration);
    try
    {
        await using var migrationDataSource = EnvironmentPostgresDataSource.Create(
            migration.ConnectionString,
            migrationCredential);
        var migrationOptions = new DbContextOptionsBuilder<EnvironmentDbContext>()
            .UseNpgsql(
                migrationDataSource,
                npgsql => npgsql.MigrationsHistoryTable(
                    "__ef_migrations_history",
                    EnvironmentDbContext.Schema))
            .Options;
        if (runMigrations)
        {
            var supportedVersions = EnvironmentMigrator.ValidateMigrationCatalog(migrationOptions);
            var runtimeRole = builder.Configuration["Environment:Migration:RuntimeRole"];
            // The runner supplies a reviewed role and hash; validate both before any migration connection is used.
            var plannedGrants = string.IsNullOrWhiteSpace(runtimeRole)
                ? null
                : PlannedRuntimeGrants.Load(
                    "environment",
                    EnvironmentDbContext.Schema,
                    runtimeRole,
                    builder.Configuration["Environment:Migration:PlanSha256"] ?? "",
                    supportedVersions);
            await EnvironmentMigrator.MigrateAsync(migrationDataSource, migrationOptions);
            if (plannedGrants is not null)
            {
                await using var grantConnection = await migrationDataSource.OpenConnectionAsync();
                await PlannedRuntimeGrants.ApplyAndVerifyAsync(grantConnection, plannedGrants);
                var applied = await EnvironmentMigrator.ReadAppliedVersionsAsync(migrationOptions);
                Console.WriteLine(PlannedRuntimeGrants.FormatMarker(plannedGrants, applied));
            }
            return;
        }

        if (provisionPeerRoles)
        {
            var markers = await ProvisionPlatformPolicyPeerRolesAsync(
                migrationDataSource,
                migrationOptions,
                builder.Configuration);
            foreach (var marker in markers)
                Console.WriteLine(marker);
            return;
        }

        await EnvironmentMigrator.VerifyMigrationsAppliedAsync(migrationDataSource, migrationOptions);
        var proofStore = new PlatformPolicyProofStore(migrationDataSource, TimeProvider.System);
        if (enrollTargetFile is not null)
        {
            var json = await File.ReadAllTextAsync(enrollTargetFile);
            var request = BuildEnrollmentRequestFromMaintenanceConfig(builder.Configuration, migration, json);
            var enrolled = await proofStore.EnrollTargetAsync(request, CancellationToken.None);
            Console.WriteLine($"Enrolled target '{enrolled.TargetId}' at registry revision {enrolled.RegistryRevision}.");
            return;
        }

        if (withdrawTargetFile is not null)
        {
            var json = await File.ReadAllTextAsync(withdrawTargetFile);
            var input = System.Text.Json.JsonSerializer.Deserialize<PlatformPolicyTargetWithdrawalOperationInput>(
                json, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web))
                ?? throw new InvalidOperationException("The target withdrawal request JSON is invalid.");
            var request = new PlatformPolicyTargetWithdrawalRequest(
                input.TargetId,
                input.ExpectedRegistryRevision,
                FormatMaintenancePrincipal(migration),
                input.ActorLabel);
            var nextRevision = await proofStore.WithdrawTargetAsync(request, CancellationToken.None);
            Console.WriteLine($"Withdrew target '{request.TargetId}' at registry revision {nextRevision}.");
            return;
        }
    }
    finally
    {
        if (migrationCredential is IDisposable disposable)
            disposable.Dispose();
    }
    return;
}

var kubernetesBaseAddress = EnvironmentHttpTransport.ResolveKubernetesApiServer(builder.Configuration);
var serviceAccountToken = builder.Configuration["Kubernetes:ServiceAccountTokenFile"] ??
    "/var/run/secrets/kubernetes.io/serviceaccount/token";
var serviceAccountCa = builder.Configuration["Kubernetes:CertificateAuthorityFile"] ??
    "/var/run/secrets/kubernetes.io/serviceaccount/ca.crt";
var ciliumOptions = ReadCiliumOptions(builder.Configuration);
var ciliumPlatformOptions = ReadCiliumPlatformEgressOptions(builder.Configuration, ciliumOptions);
var canonicalCeilingOptions = CanonicalPlatformEgressCeilingOptions.Read(builder.Configuration);
if (await TryBuildPlatformPolicyPeerHostAsync(
        builder,
        kubernetesBaseAddress,
        serviceAccountToken,
        serviceAccountCa,
        ciliumOptions,
        ciliumPlatformOptions) is { } peerApp)
{
    peerApp.Run();
    return;
}

var runtime = EnvironmentPostgresDataSource.ReadRuntimeConnection(builder.Configuration);
var identity = builder.Configuration.GetSection("Environment:Authentication");
var authority = Required(identity["Authority"], "Environment:Authentication:Authority");
if (!Uri.TryCreate(authority, UriKind.Absolute, out var authorityUri) ||
    authorityUri.Scheme != Uri.UriSchemeHttps)
    throw new InvalidOperationException("Environment authentication authority must use HTTPS.");
var audience = Required(identity["Audience"], "Environment:Authentication:Audience");
var projectsBaseAddress = EnvironmentHttpTransport.RequireTrustedHttpsBaseUri(
    Required(builder.Configuration["ProjectsConfig:BaseAddress"], "ProjectsConfig:BaseAddress"),
    "ProjectsConfig:BaseAddress");
var azureFilesOptions = ReadAzureFilesOptions(builder.Configuration);
var sandboxOptions = ReadSandboxOptions(builder.Configuration);
var egressAuditOptions = EnvironmentEgressIngestionOptions.Read(builder.Configuration);

builder.Services.AddSingleton<TokenCredential>(_ =>
    EnvironmentPostgresDataSource.CreateCredential(runtime));
builder.Services.AddSingleton<NpgsqlDataSource>(services =>
    EnvironmentPostgresDataSource.Create(
        runtime.ConnectionString,
        services.GetRequiredService<TokenCredential>()));
builder.Services.AddDbContext<EnvironmentDbContext>((services, options) =>
{
    options.UseNpgsql(
        services.GetRequiredService<NpgsqlDataSource>(),
        npgsql => npgsql.MigrationsHistoryTable(
            "__ef_migrations_history",
            EnvironmentDbContext.Schema));
});
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddScoped<IEnvironmentLifecycleStore, EnvironmentLifecycleStore>();
builder.Services.AddScoped<IEnvironmentProviderLifecycleReportStore, EnvironmentProviderLifecycleReportStore>();
builder.Services.AddScoped<ISandboxLeaseStore, EnvironmentSandboxLeaseStore>();
builder.Services.AddScoped<IEnvironmentEgressAuditStore, EnvironmentEgressAuditStore>();
builder.Services.AddScoped<IEnvironmentEgressAuditImporterStore>(services =>
    (IEnvironmentEgressAuditImporterStore)services.GetRequiredService<IEnvironmentEgressAuditStore>());
builder.Services.AddSingleton(egressAuditOptions);
builder.Services.AddSingleton<IContainerNetworkLogQuery>(services =>
    new AzureContainerNetworkLogQuery(services.GetRequiredService<TokenCredential>()));
builder.Services.AddSingleton<IContainerNetworkLogSource>(services =>
    new AzureContainerNetworkLogSource(
        services.GetRequiredService<IContainerNetworkLogQuery>(),
        services.GetRequiredService<EnvironmentEgressIngestionOptions>()));
builder.Services.AddSingleton<AzureContainerNetworkLogActivationEvidenceReader>();
builder.Services.AddHostedService<EnvironmentEgressAuditImporter>();
builder.Services.AddScoped<
    IEnvironmentRuntimeBootstrapProfileReplacementStore,
    EnvironmentRuntimeBootstrapProfileReplacementStore>();
builder.Services.AddScoped<IEnvironmentSandboxBuildTestCommandStore, EnvironmentSandboxBuildTestCommandStore>();
builder.Services.AddScoped<RemoteMcpConnectionStore>();
builder.Services.AddScoped<IRemoteMcpScanRequirementSource>(services =>
    new RemoteMcpScanRequirementSource(
        services.GetService<PlatformPolicySourceHttpClient>()));
// The trusted transport registers the production discovery source; without it discovery fails with 503.
Microsoft.Extensions.DependencyInjection.Extensions.ServiceCollectionDescriptorExtensions
    .TryAddSingleton<IRemoteMcpDiscoverySource, UnavailableRemoteMcpDiscoverySource>(builder.Services);
builder.Services.AddScoped<RemoteMcpDiscoveryService>();
builder.AddRemoteMcpTrustedServiceTls();
builder.AddPlatformPolicySourceClient(projectsBaseAddress);
var providerHostRequestEnabled = IssueSyncServiceTransport.AddChannel(
    builder,
    HttpProjectsHostRequestProofClient.ChannelKey,
    HttpProjectsHostRequestProofClient.SectionName,
    "Environment",
    "Projects",
    true,
    backendCaFile: null,
    allowWildcardBind: true);
var loopbackCrl = LoopbackCrlEndpoint.AddLoopbackCrl(builder);
if (providerHostRequestEnabled)
{
    builder.Services.AddScoped<IProjectsHostRequestProofClient>(services => new HttpProjectsHostRequestProofClient(
        services.GetRequiredService<IHttpClientFactory>(),
        services.GetRequiredKeyedService<RuntimeServiceTlsIdentity>(
            HttpProjectsHostRequestProofClient.ChannelKey)));
}
else
{
    builder.Services.AddScoped<IProjectsHostRequestProofClient, UnavailableProjectsHostRequestProofClient>();
}
builder.Services.AddScoped<ProviderHostRequestStore>();
var remoteMcpCurrentCallVerificationEnabled =
    builder.AddRemoteMcpCurrentCallVerification(authorityUri.AbsoluteUri);
var remoteMcpNativeCallDispatchEnabled = builder.ConfigureRemoteMcpNativeCallDispatch();
builder.Services.AddScoped<IEnvironmentLifecycleProducer, EnvironmentLifecycleProducer>();
builder.Services.AddScoped<EnvironmentLifecycleManager>();
builder.Services.AddScoped<EnvironmentRuntimePlacementReader>();
builder.Services.AddScoped<EnvironmentP1CreationReader>();
builder.Services.AddSingleton(ReadRuntimeBootstrapProfiles(builder.Configuration, sandboxOptions));
// The direct-Pod transport keeps the TLS hostname while connecting to the validated Pod IP.
builder.Services.AddHttpClient<EnvironmentRuntimeEndpointVerifier>(client =>
    client.Timeout = TimeSpan.FromSeconds(10))
    .ConfigurePrimaryHttpMessageHandler(RuntimeSandboxHttpTransport.CreateHandler);
var runtimeOrchestratorAddress = builder.Configuration["Environment:RuntimeBootstrap:OrchestratorOwnerAddress"];
var runtimeBrokerAddress = builder.Configuration["Environment:RuntimeBootstrap:BrokerOwnerAddress"];
var runtimeBootstrapEnabled = runtimeOrchestratorAddress is not null || runtimeBrokerAddress is not null;
if (runtimeBootstrapEnabled)
{
    var runtimeDeliveryOptions = new EnvironmentRuntimeBootstrapDeliveryOptions(
        RuntimeOwnerHttpTransport.RequireOwnerAddress(new Uri(
            runtimeOrchestratorAddress ?? throw new InvalidOperationException(
                "Environment Runtime bootstrap requires an Orchestrator owner address."))),
        RuntimeOwnerHttpTransport.RequireOwnerAddress(new Uri(
            runtimeBrokerAddress ?? throw new InvalidOperationException(
                "Environment Runtime bootstrap requires a Broker owner address."))))
    {
        EventsOwnerAddress = builder.Configuration["Environment:RuntimeBootstrap:EventsOwnerAddress"] is { } eventsAddress
            ? RuntimeOwnerHttpTransport.RequireOwnerAddress(new Uri(eventsAddress))
            : null
    };
    builder.Services.AddSingleton(runtimeDeliveryOptions);
    builder.Services.AddScoped<IEnvironmentRuntimeResumeBootstrapStore, EnvironmentRuntimeResumeBootstrapStore>();
    var agentHostClientTlsSection = builder.Configuration.GetSection("Environment:RuntimeBootstrap:AgentHostClientTls");
    var agentHostClientCert = agentHostClientTlsSection.Exists()
        ? (agentHostClientTlsSection.Get<RuntimeServiceTlsClientOptions>()
            ?? throw new InvalidOperationException("Invalid AgentHost client TLS configuration."))
            .LoadCertificate(TimeProvider.System)
        : null;
    if (agentHostClientCert is not null)
        builder.Services.AddSingleton(agentHostClientCert);
    // Bootstrap calls share backend-CA validation with direct-Pod sandbox traffic.
    builder.Services.AddHttpClient<EnvironmentRuntimeBootstrapDelivery>(client =>
        client.Timeout = TimeSpan.FromSeconds(20))
        .ConfigurePrimaryHttpMessageHandler(() =>
        {
            var handler = RuntimeSandboxHttpTransport.CreateHandler();
            if (agentHostClientCert is not null)
            {
                handler.SslOptions.ClientCertificates ??= new System.Security.Cryptography.X509Certificates.X509CertificateCollection();
                handler.SslOptions.ClientCertificates.Add(agentHostClientCert);
            }
            return handler;
        });
    builder.Services.AddScoped<EnvironmentRuntimeWorkspaceResumeManager>();
    builder.Services.AddHttpClient<EnvironmentRuntimeSuspendReleaseAuthority>(client =>
        client.Timeout = TimeSpan.FromSeconds(15))
        .ConfigurePrimaryHttpMessageHandler(RuntimeOwnerHttpTransport.CreateTrustedOwnerHandler);
}
builder.Services.AddSingleton(ciliumOptions);
// Owner API clients use the mounted backend CA; public issuer discovery keeps system trust.
builder.Services.AddHttpClient<EnvironmentRuntimeOwnerContextClient>(client => client.Timeout = TimeSpan.FromSeconds(15))
    .ConfigurePrimaryHttpMessageHandler(RuntimeOwnerHttpTransport.CreateTrustedOwnerHandler);
builder.Services.AddScoped<IEnvironmentP1InvocationBindingReader>(services =>
    services.GetRequiredService<EnvironmentRuntimeOwnerContextClient>());
builder.Services.AddHttpContextAccessor();
builder.Services.AddHttpClient<
        ISandboxBuildTestAcceptedCommandVerifier,
        EnvironmentSandboxBuildTestAcceptedCommandVerifier>(client => client.Timeout = TimeSpan.FromSeconds(15))
    .ConfigurePrimaryHttpMessageHandler(RuntimeOwnerHttpTransport.CreateTrustedOwnerHandler);
builder.Services.AddHttpClient<IProjectsConfigClient, ProjectsConfigHttpClient>(client =>
{
    client.BaseAddress = projectsBaseAddress;
    client.Timeout = TimeSpan.FromSeconds(15);
}).ConfigurePrimaryHttpMessageHandler(RuntimeOwnerHttpTransport.CreateTrustedOwnerHandler);
builder.Services.AddHttpClient<KubernetesCiliumPolicyResourceStore>(client =>
{
    client.BaseAddress = kubernetesBaseAddress;
    client.Timeout = TimeSpan.FromSeconds(20);
}).ConfigurePrimaryHttpMessageHandler(services =>
    KubernetesServiceAccountHandler.Create(
        serviceAccountToken,
        services.GetRequiredService<byte[]>()));
builder.Services.AddHttpClient<KubernetesPlatformPolicyInventoryReader>(client =>
{
    client.BaseAddress = kubernetesBaseAddress;
    client.Timeout = TimeSpan.FromSeconds(20);
}).ConfigurePrimaryHttpMessageHandler(services =>
    KubernetesServiceAccountHandler.Create(
        serviceAccountToken,
        services.GetRequiredService<byte[]>()));
builder.Services.AddScoped<ICiliumPolicyResourceStore>(services =>
    services.GetRequiredService<KubernetesCiliumPolicyResourceStore>());
builder.Services.AddSingleton(ciliumOptions);
builder.Services.AddSingleton(ciliumPlatformOptions);
builder.Services.AddSingleton(canonicalCeilingOptions);
builder.Services.AddScoped<CiliumEgressPolicyAdapter>();
builder.Services.AddScoped(services => new EnvironmentEgressManager(
    services.GetRequiredService<IProjectsConfigClient>(),
    services.GetRequiredService<CiliumEgressPolicyAdapter>(),
    services.GetRequiredService<CiliumEgressProviderOptions>(),
    services.GetRequiredService<IEnvironmentLifecycleStore>(),
    services.GetRequiredService<CiliumPlatformEgressOptions>(),
    services.GetRequiredService<CanonicalPlatformEgressCeilingOptions>(),
    services.GetService<ICanonicalPlatformPolicySourceReader>(),
    services.GetRequiredService<KubernetesPlatformPolicyInventoryReader>()));
builder.Services.AddSingleton(sandboxOptions);
builder.Services.AddHttpClient<KubernetesAgentSandboxClient>(client =>
{
    client.BaseAddress = kubernetesBaseAddress;
    client.Timeout = TimeSpan.FromSeconds(sandboxOptions.ReconciliationTimeoutSeconds);
}).ConfigurePrimaryHttpMessageHandler(services =>
    KubernetesServiceAccountHandler.Create(
        serviceAccountToken,
        services.GetRequiredService<byte[]>()));
builder.Services.AddScoped<ISandboxProvider, AgentSandboxProvider>();
builder.Services.AddScoped<ISandboxBuildTestCommandProvider>(services =>
    (ISandboxBuildTestCommandProvider)services.GetRequiredService<ISandboxProvider>());
builder.Services.AddScoped<EnvironmentSandboxManager>();
builder.Services.AddScoped<EnvironmentRuntimeRunStartManager>();
builder.Services.AddScoped<EnvironmentSandboxBuildTestCommandManager>();
builder.Services.AddAgentweaverWorkspaceVolumeService(
    azureFilesOptions,
    kubernetesBaseAddress,
    serviceAccountToken,
    serviceAccountCa);

builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(options =>
    {
        options.Authority = authorityUri.AbsoluteUri;
        options.Audience = audience;
        options.RequireHttpsMetadata = true;
        options.MapInboundClaims = false;
    });
builder.Services.AddAuthorization();
var platformComponentAuthentication =
    PlatformComponentServiceAuthenticationOptions.ReadOptional(builder.Configuration, audience);
builder.Services.AddPlatformComponentServiceAuthentication(platformComponentAuthentication);
// The report catalog mirrors the registrations this owner already validates for Sandbox,
// Storage, and the L3/L4 Network Policy layer. It is used only for platform component reports.
var platformComponentCatalogResult = ProviderCatalog.Create(
    [
        AgentSandboxProviderMetadata.CreateRegistration(sandboxOptions),
        AzureFilesCsiProviderMetadata.CreateRegistration(azureFilesOptions),
        ciliumOptions.CreateRegistration(),
    ],
    [
        new ProviderSelection(ProviderSeam.Sandbox, AgentSandboxProviderMetadata.ProviderId),
        new ProviderSelection(ProviderSeam.Storage, AzureFilesCsiProviderMetadata.ProviderId),
    ],
    [],
    layerSelections: [new ProviderLayerSelection(NetworkPolicyLayer.L3L4, CiliumEgressPolicyAdapter.ProviderId)]);
if (!platformComponentCatalogResult.IsSuccess)
    throw new InvalidOperationException("The Environment platform component catalog is invalid.");
var platformComponentCatalog = platformComponentCatalogResult.Value!;
builder.Services.ConfigureHttpJsonOptions(options =>
{
    options.SerializerOptions.UnmappedMemberHandling =
        System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow;
    options.SerializerOptions.Converters.Add(
        new System.Text.Json.Serialization.JsonStringEnumConverter(
            System.Text.Json.JsonNamingPolicy.CamelCase));
});

KestrelEndpointComposition.AddHostingUrlFallback(
    builder,
    providerHostRequestEnabled ? [HttpProjectsHostRequestProofClient.ChannelKey] : [],
    hasLoopbackListener: loopbackCrl is not null);

var app = builder.Build();
if (runtimeBootstrapEnabled)
    app.MapEnvironmentRuntimeBootstrap();
var dataSource = app.Services.GetRequiredService<NpgsqlDataSource>();
var dbOptions = app.Services.GetRequiredService<DbContextOptions<EnvironmentDbContext>>();
await EnvironmentMigrator.VerifyMigrationsAppliedAsync(dataSource, dbOptions);
await EnvironmentMigrator.VerifyRuntimeAuthorityAsync(dataSource);
app.UseRunEgressNoStore();
app.UseAuthentication();
app.UseAuthorization();
app.MapGet("/health/live", () => Results.Ok(new { status = "live" }));
app.MapGet("/health/ready", async (CancellationToken cancellationToken) =>
{
    try
    {
        await EnvironmentMigrator.VerifyMigrationsAppliedAsync(
            dataSource,
            dbOptions,
            cancellationToken);
        await EnvironmentMigrator.VerifyRuntimeAuthorityAsync(dataSource, cancellationToken);
        return Results.Ok(new { status = "ready" });
    }
    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
    {
        throw;
    }
    catch (Exception exception) when (exception is not OutOfMemoryException)
    {
        return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
    }
});
app.MapEnvironmentEndpoints();
// Snapshots have no selected implementation, and Application Hosting has none in this release.
app.MapPlatformComponentOwner(platformComponentAuthentication, (services, ct) =>
    PlatformComponentCatalogReporter.CreateOwnerReportAsync(
        PlatformComponentOwners.Environment,
        async token =>
        {
            await EnvironmentMigrator.VerifyMigrationsAppliedAsync(dataSource, dbOptions, token);
            await EnvironmentMigrator.VerifyRuntimeAuthorityAsync(dataSource, token);
            return true;
        },
        (readiness, observedAt) =>
        [
            PlatformComponentCatalogReporter.DescribeArea(platformComponentCatalog, ProviderSeam.Snapshots, readiness, observedAt),
            PlatformComponentCatalogReporter.DescribeArea(platformComponentCatalog, ProviderSeam.Sandbox, readiness, observedAt),
            PlatformComponentCatalogReporter.DescribeArea(platformComponentCatalog, ProviderSeam.Storage, readiness, observedAt),
            PlatformComponentCatalogReporter.DescribeArea(platformComponentCatalog, ProviderSeam.NetworkPolicy, readiness, observedAt),
            PlatformComponentReportBuilder.Empty(
                PlatformComponentAreaIds.ApplicationHosting,
                PlatformComponentReadiness.NotAvailable,
                PlatformComponentReasons.NotImplemented),
        ],
        services.GetRequiredService<TimeProvider>(),
        ct));
app.MapRemoteMcpConnectionEndpoints();
if (remoteMcpCurrentCallVerificationEnabled)
{
    app.MapRemoteMcpEnvironmentState();
    app.MapRemoteMcpCurrentCallVerification();
}
if (remoteMcpNativeCallDispatchEnabled)
    app.MapRemoteMcpNativeCallDispatch();
app.MapProviderLifecycleReportEndpoints();
app.MapProviderHostRequestInternalEndpoints(providerHostRequestEnabled);
app.MapLoopbackCrl(loopbackCrl);
app.MapPlatformEgressDestinationEndpoints();
app.Run();

static AzureFilesCsiOptions ReadAzureFilesOptions(IConfiguration configuration)
{
    var section = configuration.GetSection("Environment:Storage:AzureFiles");
    return new AzureFilesCsiOptions(
        section.GetValue("OptionsSchemaVersion", 0),
        Required(section["OptionsRevision"], "Environment:Storage:AzureFiles:OptionsRevision"),
        Required(section["Namespace"], "Environment:Storage:AzureFiles:Namespace"),
        Required(section["StorageClassName"], "Environment:Storage:AzureFiles:StorageClassName"),
        section.GetValue("MaximumCapacityGiB", 0L),
        section.GetValue("ProvisioningTimeoutSeconds", 0),
        section.GetValue("PollIntervalMilliseconds", 0)).Validate();
}

/// <summary>Signs Kubernetes calls and validates TLS against the CA snapshot used for cluster pins.</summary>
internal sealed class KubernetesServiceAccountHandler : DelegatingHandler
{
    private readonly string _tokenFile;

    /// <summary>Creates a handler that reads the projected service-account token from the specified file.</summary>
    internal KubernetesServiceAccountHandler(HttpMessageHandler innerHandler, string tokenFile)
        : base(innerHandler) =>
        _tokenFile = tokenFile;

    /// <summary>Creates a Kubernetes handler whose TLS trust matches the shared cluster-pin CA snapshot.</summary>
    /// <param name="tokenFile">Absolute path to the projected service-account token.</param>
    /// <param name="clusterCaCertificate">Projected CA bytes also used to derive provider cluster pins.</param>
    public static HttpMessageHandler Create(string tokenFile, byte[] clusterCaCertificate)
    {
        if (!Path.IsPathFullyQualified(tokenFile))
            throw new InvalidOperationException("The Kubernetes token path must be absolute.");
        if (!File.Exists(tokenFile))
            throw new InvalidOperationException("The projected Kubernetes service-account token is required.");
        ArgumentNullException.ThrowIfNull(clusterCaCertificate);
        if (clusterCaCertificate.Length == 0)
            throw new InvalidOperationException("The projected Kubernetes service-account CA is required.");
        var caSnapshot = clusterCaCertificate.ToArray();
        var handler = EnvironmentHttpTransport.CreateRedirectDisabledHandler();
        handler.ServerCertificateCustomValidationCallback = (_, certificate, chain, errors) =>
            ValidateClusterCertificate(certificate, chain, errors, caSnapshot);
        return new KubernetesServiceAccountHandler(
            handler,
            tokenFile);
    }

    /// <summary>Loads the projected bearer token for each request and rejects redirects to avoid credential forwarding.</summary>
    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        var token = (await File.ReadAllTextAsync(_tokenFile, cancellationToken).ConfigureAwait(false)).Trim();
        if (string.IsNullOrWhiteSpace(token) || token.Any(char.IsWhiteSpace))
            throw new HttpRequestException("The projected Kubernetes service-account token is invalid.");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (EnvironmentHttpTransport.IsRedirect(response))
        {
            response.Dispose();
            throw new HttpRequestException("Kubernetes API redirects are not permitted for authenticated requests.");
        }
        return response;
    }

    /// <summary>
    /// Returns true only when a certificate is present, its name matches, and its chain builds to a root in
    /// the configured CA; otherwise, false.
    /// </summary>
    private static bool ValidateClusterCertificate(
        X509Certificate? certificate,
        X509Chain? peerChain,
        System.Net.Security.SslPolicyErrors errors,
        byte[] clusterCaCertificate)
    {
        if (certificate is null ||
            errors.HasFlag(System.Net.Security.SslPolicyErrors.RemoteCertificateNameMismatch))
            return false;

        var roots = new X509Certificate2Collection();
        try
        {
            roots.ImportFromPem(Encoding.UTF8.GetString(clusterCaCertificate));
            if (roots.Count == 0)
                return false;

            using var leaf = X509CertificateLoader.LoadCertificate(certificate.Export(X509ContentType.Cert));
            using var chain = new X509Chain();
            // Use the projected cluster CA rather than the host's system trust store.
            chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
            foreach (var root in roots)
                chain.ChainPolicy.CustomTrustStore.Add(root);
            chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
            if (peerChain is not null)
            {
                foreach (var element in peerChain.ChainElements.Cast<X509ChainElement>().Skip(1))
                    chain.ChainPolicy.ExtraStore.Add(element.Certificate);
            }
            return chain.Build(leaf);
        }
        catch (CryptographicException)
        {
            return false;
        }
        finally
        {
            foreach (var root in roots)
                root.Dispose();
        }
    }
}

/// <summary>Provides test-visible configuration readers for the Environment service's Sandbox providers.</summary>
public partial class Program
{
    internal static async Task<string[]> ProvisionPlatformPolicyPeerRolesAsync(
        NpgsqlDataSource migrationDataSource,
        DbContextOptions<EnvironmentDbContext> migrationOptions,
        IConfiguration configuration,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(migrationDataSource);
        ArgumentNullException.ThrowIfNull(migrationOptions);
        ArgumentNullException.ThrowIfNull(configuration);

        var supportedVersions = EnvironmentMigrator.ValidateMigrationCatalog(migrationOptions);
        var planSha256 = configuration["Environment:Migration:PlanSha256"] ?? "";
        var workerRole = configuration["Environment:Migration:PlatformPolicyWorkerRole"];
        if (string.IsNullOrWhiteSpace(workerRole))
            workerRole = "agentweaver-id-environment-platform-policy-worker";
        var writerRole = configuration["Environment:Migration:PlatformPolicyWriterRole"];
        if (string.IsNullOrWhiteSpace(writerRole))
            writerRole = "agentweaver-id-environment-platform-policy-writer";

        var workerPlan = PlannedRuntimeGrants.Load(
            "platform-policy-worker",
            EnvironmentDbContext.Schema,
            workerRole,
            planSha256,
            supportedVersions);
        var writerPlan = PlannedRuntimeGrants.Load(
            "platform-policy-writer",
            EnvironmentDbContext.Schema,
            writerRole,
            planSha256,
            supportedVersions);

        await EnvironmentMigrator.VerifyMigrationsAppliedAsync(
            migrationDataSource,
            migrationOptions,
            cancellationToken).ConfigureAwait(false);

        await using var grantConnection = await migrationDataSource.OpenConnectionAsync(cancellationToken)
            .ConfigureAwait(false);
        await PlannedRuntimeGrants.ApplyAndVerifyAsync(grantConnection, workerPlan, cancellationToken)
            .ConfigureAwait(false);
        await PlannedRuntimeGrants.ApplyAndVerifyAsync(grantConnection, writerPlan, cancellationToken)
            .ConfigureAwait(false);
        var applied = await EnvironmentMigrator.ReadAppliedVersionsAsync(migrationOptions, cancellationToken)
            .ConfigureAwait(false);
        return
        [
            PlannedRuntimeGrants.FormatMarker(workerPlan, applied),
            PlannedRuntimeGrants.FormatMarker(writerPlan, applied),
        ];
    }

    internal static async Task<WebApplication?> TryBuildPlatformPolicyPeerHostAsync(
        WebApplicationBuilder builder,
        Uri kubernetesBaseAddress,
        string serviceAccountToken,
        string serviceAccountCa,
        CiliumEgressProviderOptions ciliumOptions,
        CiliumPlatformEgressOptions ciliumPlatformOptions,
        NpgsqlDataSource? overrideDataSource = null)
    {
        var topology = PlatformPolicyPeerComposition.Configure(
            builder,
            kubernetesBaseAddress,
            serviceAccountToken,
            serviceAccountCa,
            ciliumOptions,
            ciliumPlatformOptions);
        if (topology is null)
            return null;

        builder.Services.AddSingleton(TimeProvider.System);
        if (topology.Role == "Worker" && PlatformPolicySourceClientTls.IsEnabled(builder.Configuration))
        {
            var projectsBaseAddress = EnvironmentHttpTransport.RequireTrustedHttpsBaseUri(
                Required(builder.Configuration["ProjectsConfig:BaseAddress"], "ProjectsConfig:BaseAddress"),
                "ProjectsConfig:BaseAddress");
            builder.AddPlatformPolicySourceClient(projectsBaseAddress);
        }

        if (topology.Role != "Reader")
        {
            if (overrideDataSource is not null)
            {
                builder.Services.AddSingleton(overrideDataSource);
            }
            else
            {
                var runtime = EnvironmentPostgresDataSource.ReadRuntimeConnection(builder.Configuration);
                builder.Services.AddSingleton<TokenCredential>(_ =>
                    EnvironmentPostgresDataSource.CreateCredential(runtime));
                builder.Services.AddSingleton<NpgsqlDataSource>(services =>
                    EnvironmentPostgresDataSource.Create(
                        runtime.ConnectionString,
                        services.GetRequiredService<TokenCredential>()));
            }
            builder.Services.AddDbContext<EnvironmentDbContext>((services, options) =>
            {
                options.UseNpgsql(
                    services.GetRequiredService<NpgsqlDataSource>(),
                    npgsql => npgsql.MigrationsHistoryTable(
                        "__ef_migrations_history",
                        EnvironmentDbContext.Schema));
            });
        }

        var app = builder.Build();
        if (topology.Role != "Reader")
        {
            var dataSource = app.Services.GetRequiredService<NpgsqlDataSource>();
            var dbOptions = app.Services.GetRequiredService<DbContextOptions<EnvironmentDbContext>>();
            await EnvironmentMigrator.VerifyMigrationsAppliedAsync(dataSource, dbOptions).ConfigureAwait(false);
            if (topology.Role == "Worker")
                await EnvironmentMigrator.VerifyPlatformPolicyWorkerAuthorityAsync(dataSource).ConfigureAwait(false);
            else
                await EnvironmentMigrator.VerifyPlatformPolicyWriterAuthorityAsync(dataSource).ConfigureAwait(false);
        }

        app.MapGet("/health/live", () => Results.Ok(new { status = "live" }));
        app.MapGet("/health/ready", async (CancellationToken cancellationToken) =>
        {
            if (topology.Role == "Reader")
                return Results.Ok(new { status = "ready" });
            try
            {
                var dataSource = app.Services.GetRequiredService<NpgsqlDataSource>();
                var dbOptions = app.Services.GetRequiredService<DbContextOptions<EnvironmentDbContext>>();
                await EnvironmentMigrator.VerifyMigrationsAppliedAsync(
                    dataSource,
                    dbOptions,
                    cancellationToken).ConfigureAwait(false);
                if (topology.Role == "Worker")
                    await EnvironmentMigrator.VerifyPlatformPolicyWorkerAuthorityAsync(dataSource, cancellationToken).ConfigureAwait(false);
                else
                    await EnvironmentMigrator.VerifyPlatformPolicyWriterAuthorityAsync(dataSource, cancellationToken).ConfigureAwait(false);
                return Results.Ok(new { status = "ready" });
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
            }
        });
        PlatformPolicyPeerComposition.Map(app, topology);
        return app;
    }

    /// <summary>Reads Cilium settings and restores literal label keys split by the JSON configuration provider.</summary>
    public static CiliumEgressProviderOptions ReadCiliumOptions(IConfiguration configuration)
    {
        var section = configuration.GetSection("Environment:NetworkPolicy:Cilium");
        var @namespace = Required(section["Namespace"], "Environment:NetworkPolicy:Cilium:Namespace");
        var versionText = Required(section["AdapterVersion"], "Environment:NetworkPolicy:Cilium:AdapterVersion");
        if (!Version.TryParse(versionText, out var version))
            throw new InvalidOperationException("The Cilium adapter version must be a valid semantic version.");
        var revision = Required(section["OptionsRevision"], "Environment:NetworkPolicy:Cilium:OptionsRevision");
        return new CiliumEgressProviderOptions(
            @namespace,
            version,
            section.GetValue("OptionsSchemaVersion", 0),
            revision,
            ReadCiliumSelectors(section.GetSection("EndpointSelectors"))).Validate();
    }

    /// <summary>Reads Cilium platform egress options including deploy-time model-host destinations.</summary>
    public static CiliumPlatformEgressOptions ReadCiliumPlatformEgressOptions(
        IConfiguration configuration,
        CiliumEgressProviderOptions providerOptions)
    {
        var section = configuration.GetSection("Environment:NetworkPolicy:Cilium");
        var exactHostVerified = section.GetValue("ExactHostVerifiedForKata", false);
        var excludedRanges = section.GetSection("AdditionalExcludedRanges")
            .GetChildren()
            .Select(child => child.Value)
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(value => value!)
            .ToImmutableArray();
        var deployTimeHosts = section.GetSection("DeployTimeModelHosts")
            .GetChildren()
            .Select(child => child.Value)
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(host => new PlatformEgressDestination(host!, PlatformEgressHostValidator.HttpsPort))
            .ToImmutableArray();
        var options = new CiliumPlatformEgressOptions(
            providerOptions.Namespace,
            exactHostVerified,
            excludedRanges,
            deployTimeHosts);
        _ = options.ValidatedDeployTimeModelHosts();
        return options;
    }

    /// <summary>Rebuilds Cilium selector labels from the configuration tree without losing colon prefixes.</summary>
    private static ImmutableDictionary<string, ImmutableDictionary<string, string>> ReadCiliumSelectors(
        IConfigurationSection section)
    {
        var selectors = ImmutableDictionary.CreateBuilder<string, ImmutableDictionary<string, string>>(
            StringComparer.Ordinal);
        foreach (var selector in section.GetChildren())
        {
            var labels = ImmutableDictionary.CreateBuilder<string, string>(StringComparer.Ordinal);
            foreach (var label in selector.GetChildren())
                AddCiliumLabel(labels, label, label.Key);
            selectors.Add(selector.Key, labels.ToImmutable());
        }
        return selectors.ToImmutable();
    }

    /// <summary>Reassembles a label key from its configuration-path segments and preserves its value.</summary>
    private static void AddCiliumLabel(
        ImmutableDictionary<string, string>.Builder labels,
        IConfigurationSection section,
        string key)
    {
        if (section.Value is { } value)
        {
            labels.Add(key, value);
            return;
        }

        var children = section.GetChildren().ToArray();
        if (children.Length == 0)
        {
            // Preserve null leaf labels as empty so validation rejects them instead of widening the selector.
            labels.Add(key, string.Empty);
            return;
        }

        // IConfiguration treats colons in JSON property names as path separators.
        foreach (var child in children)
            AddCiliumLabel(labels, child, $"{key}:{child.Key}");
    }

    /// <summary>Reads static profiles and validates the optional lease-derived source before startup.</summary>
    public static EnvironmentRuntimeBootstrapProfileRegistry ReadRuntimeBootstrapProfiles(
        IConfiguration configuration, AgentSandboxOptions sandboxOptions)
    {
        var section = configuration.GetSection("Environment:RuntimeBootstrap");
        var defaultId = section["DefaultSourceProfileId"];
        Uri? orchestrator = null;
        if (defaultId is not null)
        {
            if (sandboxOptions.AgentHost is null)
                throw new InvalidOperationException("The default Runtime source requires the AgentHost launch profile.");
            orchestrator = RuntimeOwnerHttpTransport.RequireOwnerAddress(new Uri(
                Required(section["OrchestratorOwnerAddress"], "Environment:RuntimeBootstrap:OrchestratorOwnerAddress")));
            _ = RuntimeOwnerHttpTransport.RequireOwnerAddress(new Uri(
                Required(section["BrokerOwnerAddress"], "Environment:RuntimeBootstrap:BrokerOwnerAddress")));
        }
        return new(section.GetSection("Profiles").Get<EnvironmentRuntimeBootstrapProfileRegistration[]>() ?? [],
            defaultId, orchestrator);
    }

    /// <summary>Reads and validates the complete AgentSandbox provider configuration, including startup budgets.</summary>
    public static AgentSandboxOptions ReadSandboxOptions(IConfiguration configuration)
    {
        var section = configuration.GetSection("Environment:Sandbox:AgentSandbox");
        return new AgentSandboxOptions(
            section.GetValue("OptionsSchemaVersion", 0),
            Required(section["OptionsRevision"], "Environment:Sandbox:AgentSandbox:OptionsRevision"),
            Required(section["Namespace"], "Environment:Sandbox:AgentSandbox:Namespace"),
            Required(section["WorkspaceStorageProviderId"], "Environment:Sandbox:AgentSandbox:WorkspaceStorageProviderId"),
            Required(section["ContainerImage"], "Environment:Sandbox:AgentSandbox:ContainerImage"),
            Required(section["ContainerImagePlatform"], "Environment:Sandbox:AgentSandbox:ContainerImagePlatform"),
            section.GetValue("ContainerImageCompressedPullBytes", 0L),
            Required(section["RuntimeClassName"], "Environment:Sandbox:AgentSandbox:RuntimeClassName"),
            Required(section["ExpectedRuntimeHandler"], "Environment:Sandbox:AgentSandbox:ExpectedRuntimeHandler"),
            Required(section["CpuRequest"], "Environment:Sandbox:AgentSandbox:CpuRequest"),
            Required(section["MemoryRequest"], "Environment:Sandbox:AgentSandbox:MemoryRequest"),
            section.GetValue("ReconciliationTimeoutSeconds", 0),
            section.GetValue("PollIntervalMilliseconds", 0),
            new AgentSandboxStartupBudgets(
                section.GetValue("StartupBudgets:ScheduledSeconds", 0),
                section.GetValue("StartupBudgets:ImageReadySeconds", 0),
                section.GetValue("StartupBudgets:StartedSeconds", 0),
                section.GetValue("StartupBudgets:ConfiguredSeconds", 0),
                section.GetValue("StartupBudgets:ReadySeconds", 0),
                section.GetValue("StartupBudgets:TotalSeconds", 0)))
        {
            AgentHost = section.GetSection("AgentHost")
                .Get<AgentSandboxOptions.AgentSandboxAgentHostProfile>(),
            AcceptedBuildTestProfile = ReadBuildTestProfile(section.GetSection("AcceptedBuildTestProfile"))
        }.Validate();
    }

    /// <summary>Reads an optional accepted BuildTest profile and restores its immutable allowlist arrays.</summary>
    private static SandboxBuildTestAcceptedExecutionOptions? ReadBuildTestProfile(IConfigurationSection section)
    {
        if (!section.Exists())
            return null;
        var profile = section.Get<SandboxBuildTestAcceptedExecutionOptions>()
            ?? throw new InvalidOperationException("An accepted BuildTest profile is required.");
        // ConfigurationBinder does not populate ImmutableArray record parameters.
        return profile with
        {
            AllowedExecutables = (section.GetSection("AllowedExecutables").Get<string[]>()
                ?? throw new InvalidOperationException("The accepted BuildTest executable allowlist is required."))
                .ToImmutableArray(),
            CollectorAssemblyArguments = (section.GetSection("CollectorAssemblyArguments").Get<string[]>()
                ?? throw new InvalidOperationException("The accepted BuildTest collector assembly arguments are required."))
                .ToImmutableArray()
        };
    }

    /// <summary>Returns a required configuration value or fails startup with the missing setting name.</summary>
    internal static string Required(string? value, string name) =>
        !string.IsNullOrWhiteSpace(value)
            ? value
            : throw new InvalidOperationException($"Missing required configuration '{name}'.");

    internal static string FormatMaintenancePrincipal(EnvironmentPostgresConnection migration)
    {
        var pgRole = new NpgsqlConnectionStringBuilder(migration.ConnectionString).Username;
        return $"workload-identity:{migration.TenantId}/{migration.ClientId};pg:{pgRole}";
    }

    internal static PlatformPolicyTargetEnrollmentRequest BuildEnrollmentRequestFromMaintenanceConfig(
        IConfiguration configuration,
        EnvironmentPostgresConnection migration,
        string operationJson)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(migration);
        var section = configuration.GetSection("Environment:PlatformPolicyProof:Maintenance");
        var installedClusterId = Required(
            section["ClusterId"], "Environment:PlatformPolicyProof:Maintenance:ClusterId");
        var namespaceUid = Required(
            section["NamespaceUid"], "Environment:PlatformPolicyProof:Maintenance:NamespaceUid");
        var pinnedKeyPath = section["PinnedGuardPublicKeyPemPath"];
        var pinnedGuardPublicKeyPem = !string.IsNullOrWhiteSpace(pinnedKeyPath)
            ? (Path.IsPathFullyQualified(pinnedKeyPath)
                ? File.ReadAllText(pinnedKeyPath)
                : throw new InvalidOperationException(
                    "Environment:PlatformPolicyProof:Maintenance:PinnedGuardPublicKeyPemPath must be an absolute path."))
            : Required(
                section["PinnedGuardPublicKeyPem"],
                "Environment:PlatformPolicyProof:Maintenance:PinnedGuardPublicKeyPem");
        var input = System.Text.Json.JsonSerializer.Deserialize<PlatformPolicyTargetEnrollmentOperationInput>(
            operationJson, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web))
            ?? throw new InvalidOperationException("The target enrollment request JSON is invalid.");
        return new PlatformPolicyTargetEnrollmentRequest(
            input.TargetId,
            input.PhysicalTarget,
            input.Namespace,
            namespaceUid,
            installedClusterId,
            input.ExpectedRegistryRevision,
            input.SealEpoch,
            input.GuardDigest,
            input.ProfileDigest,
            input.Attestation,
            pinnedGuardPublicKeyPem,
            FormatMaintenancePrincipal(migration),
            input.ActorLabel);
    }
}
