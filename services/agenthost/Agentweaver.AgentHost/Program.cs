// AgentHost executable entry point: routes isolated collector modes before starting the authenticated
// runtime host, then wires pinned model/runtime settings and owner clients into ASP.NET Core.
using Agentweaver.AgentHost;
using Agentweaver.AgentRuntime;
using Agentweaver.Identity;
using Agentweaver.Telemetry;
using GitHub.Copilot;
using Microsoft.Extensions.Logging.Abstractions;
using OpenIddict.Validation.AspNetCore;

if (args.Length > 0 && args[0] == Agentweaver.Abstractions.SandboxBuildTestLimits.OutputCollectorMode)
{
    Environment.ExitCode = await BuildTestOutputCollectorProgram.RunAsync(args[1..]);
    return;
}

if (args.Length > 0 && args[0] == Agentweaver.Abstractions.SandboxBuildTestLimits.WorkspaceCollectorMode)
{
    Environment.ExitCode = await BuildTestOutputCollectorProgram.RunWorkspaceAsync(args[1..]);
    return;
}

// This one-shot mode verifies the image-owned runtime without starting the API host.
if (args.SequenceEqual(["--verify-native-runtime"]))
{
    var verified = NativeRuntimeManifest.ReadAndVerify(AppContext.BaseDirectory);
    await using var client = new CopilotClient(new CopilotClientOptions
    {
        Mode = CopilotClientMode.Empty,
        Connection = NativeRuntimeManifest.Connection(verified.ExecutablePath, "/state"),
        BaseDirectory = "/state",
        Logger = NullLogger.Instance,
        LogLevel = CopilotLogLevel.None
    });
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
    await client.StartAsync(deadline.Token);
    var status = await client.GetStatusAsync(deadline.Token);
    if (status.Version != verified.RuntimeVersion)
        throw new InvalidOperationException("The native SDK status does not match the image-owned runtime.");
    if (Directory.Exists("/state/.cache/copilot/pkg"))
        throw new InvalidOperationException("The native runtime extracted executable packages into private session state.");
    Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(new
    {
        sdkVersion = "1.0.18", runtimeVersion = status.Version, status.ProtocolVersion,
        nativeDistribution = Path.GetDirectoryName(verified.ExecutablePath),
        privatePackageCacheAbsent = true
    }));
    return;
}

var builder = WebApplication.CreateBuilder(args);
var section = builder.Configuration.GetSection("AgentHost");
var clientCertificatePins = section.GetSection("Authentication:ClientCertificateSha256Pins").Get<string[]>() ?? [];
if (clientCertificatePins.Length is < 1 or > 4 ||
    clientCertificatePins.Any(pin => !RuntimeServiceTlsOptions.IsPin(pin)) ||
    clientCertificatePins.Distinct(StringComparer.OrdinalIgnoreCase).Count() != clientCertificatePins.Length)
    throw new InvalidOperationException(
        "AgentHost:Authentication:ClientCertificateSha256Pins requires 1 to 4 distinct SHA-256 certificate pins.");
if (!File.Exists(RuntimeOwnerHttpTransport.ServiceBackendCaFile))
    throw new InvalidOperationException("The service backend CA ConfigMap is required.");
builder.WebHost.ConfigureKestrel(server =>
{
    server.Limits.MaxRequestBodySize = 128 * 1024;
    server.ConfigureHttpsDefaults(https =>
    {
        https.SslProtocols = RuntimeServiceTlsIdentity.AllowedProtocols;
        https.ClientCertificateMode = Microsoft.AspNetCore.Server.Kestrel.Https.ClientCertificateMode.AllowCertificate;
        https.ClientCertificateValidation = (certificate, chain, errors) =>
            RuntimeServiceTlsIdentity.ValidatePinnedClientCertificate(
                certificate,
                chain,
                errors,
                clientCertificatePins,
                RuntimeOwnerHttpTransport.ServiceBackendCaFile,
                TimeProvider.System.GetUtcNow(),
                System.Security.Cryptography.X509Certificates.X509RevocationMode.NoCheck);
    });
});
var options = section.Get<RuntimeAgentHostOptions>()
    ?? throw new InvalidOperationException("Explicit AgentHost owner, placement, image, and queue configuration is required.");
options.Validate();
var authority = new Uri(Required(section["Authentication:Authority"], "AgentHost:Authentication:Authority"));
if (!RuntimeContractValidation.IsHttpsEndpoint(authority))
    throw new InvalidOperationException("AgentHost authentication requires an exact HTTPS issuer.");
var audience = Required(section["Authentication:Audience"], "AgentHost:Authentication:Audience");
var models = new RuntimeModelBindingsResolver(
    Required(builder.Configuration[RuntimeModelBindingsResolver.RevisionConfigurationKey],
        RuntimeModelBindingsResolver.RevisionConfigurationKey),
    RuntimeModelBindingsResolver.ReadBindings(builder.Configuration));
var baseDirectory = Required(section["PrivateStateDirectory"], "AgentHost:PrivateStateDirectory");
var workingDirectory = Required(section["WorkingDirectory"], "AgentHost:WorkingDirectory");
if (!Path.IsPathFullyQualified(baseDirectory) || !Path.IsPathFullyQualified(workingDirectory) ||
    !Directory.Exists(baseDirectory) || !Directory.Exists(workingDirectory) ||
    baseDirectory == workingDirectory)
    throw new InvalidOperationException("Existing, distinct absolute private-state and attached-workspace directories are required.");
var native = NativeRuntimeManifest.ReadAndVerify(AppContext.BaseDirectory);
var connection = NativeRuntimeManifest.Connection(native.ExecutablePath, baseDirectory);
var sessions = new RuntimeCopilotSessionFactory(connection, baseDirectory, models,
    workingDirectory: workingDirectory, expectedRuntimeVersion: native.RuntimeVersion);
builder.Logging.AddFilter("OpenIddict", LogLevel.Warning);
builder.Logging.AddFilter("Microsoft.AspNetCore.Authentication", LogLevel.Warning);
builder.Services.AddAgentweaverTelemetry("agentweaver.agenthost");
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton(options);
builder.Services.AddSingleton(sessions);
var hostedCatalogTlsSection = section.GetSection("HostedModelCatalogCredentialUse:IdentityTls");
if (hostedCatalogTlsSection.Exists())
{
    // Use a dedicated pinned client so the caller's bearer never substitutes for AgentHost identity.
    var hostedCatalogTls = (hostedCatalogTlsSection.Get<RuntimeServiceTlsOptions>()
        ?? throw new InvalidOperationException("Hosted model catalog access requires an explicit Identity TLS profile."))
        .Validate("AgentHost", "IdentityBroker");
    if (hostedCatalogTls.PeerCertificateSha256Pins!.Contains(
            hostedCatalogTls.LocalCertificateSha256!, StringComparer.OrdinalIgnoreCase))
        throw new InvalidOperationException("Identity and AgentHost require different service certificates.");
    builder.Services.AddSingleton(hostedCatalogTls);
    builder.Services.AddSingleton<RuntimeServiceTlsIdentity>(services =>
        new RuntimeServiceTlsIdentity(hostedCatalogTls, "AgentHost", "IdentityBroker",
            services.GetRequiredService<TimeProvider>()));
    builder.Services.AddHttpClient("hosted-model-catalog-identity", client =>
            client.Timeout = TimeSpan.FromSeconds(15))
        .ConfigurePrimaryHttpMessageHandler(services =>
            services.GetRequiredService<RuntimeServiceTlsIdentity>().CreateHandler());
}
builder.Services.AddHttpClient("runtime-owners", client => client.Timeout = TimeSpan.FromSeconds(20))
    .ConfigurePrimaryHttpMessageHandler(RuntimeOwnerHttpTransport.CreateTrustedOwnerHandler);
builder.Services.AddHttpClient("hosted-model-catalog-publication", client =>
        client.Timeout = TimeSpan.FromSeconds(20))
    .ConfigurePrimaryHttpMessageHandler(services =>
    {
        // Present AgentHost's certificate only on the catalog publication request.
        var handler = RuntimeOwnerHttpTransport.CreateTrustedOwnerHandler();
        var identity = services.GetRequiredService<RuntimeServiceTlsIdentity>();
        handler.ClientCertificateOptions = ClientCertificateOption.Manual;
        handler.ClientCertificates.Add(identity.Certificate);
        return handler;
    });
builder.Services.AddSingleton(services =>
{
    var http = services.GetRequiredService<IHttpClientFactory>().CreateClient("runtime-owners");
    var hostedCatalogTls = services.GetService<RuntimeServiceTlsIdentity>();
    var hostedCatalogCredentialHttp = hostedCatalogTls is null
        ? null
        : services.GetRequiredService<IHttpClientFactory>().CreateClient("hosted-model-catalog-identity");
    return new RuntimeAgentHost(options, http,
        new RuntimeRegistrationHttpClient(http, options.OrchestratorAddress), sessions,
        services.GetRequiredService<TimeProvider>(),
        services.GetRequiredService<Microsoft.Extensions.Logging.ILogger<RuntimeAgentHost>>(),
        hostedCatalogCredentialHttp: hostedCatalogCredentialHttp,
        hostedCatalogCredentialAddress: hostedCatalogTls?.PeerOwnerAddress,
        hostedCatalogPublicationHttp: hostedCatalogTls is null
            ? null
            : services.GetRequiredService<IHttpClientFactory>().CreateClient("hosted-model-catalog-publication"),
        hostPodUid: Environment.GetEnvironmentVariable("AGENTWEAVER_HOST_POD_UID"));
});
builder.Services.AddAuthentication(OpenIddictValidationAspNetCoreDefaults.AuthenticationScheme);
builder.Services.AddOpenIddict().AddValidation(validation =>
{
    validation.SetIssuer(authority);
    validation.AddAudiences(audience);
    validation.UseSystemNetHttp();
    validation.UseAspNetCore();
});
builder.Services.AddAuthorization();
builder.Services.ConfigureHttpJsonOptions(json =>
{
    json.SerializerOptions.UnmappedMemberHandling =
        System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow;
    json.SerializerOptions.Converters.Add(new System.Text.Json.Serialization.JsonStringEnumConverter(
        System.Text.Json.JsonNamingPolicy.CamelCase));
});
var app = builder.Build();
app.UseAuthentication();
app.UseAuthorization();
app.MapRuntimeAgentHost(
    app.Services.GetRequiredService<RuntimeAgentHost>(),
    TimeProvider.System,
    requireServiceCaller: context =>
        context.Connection.ClientCertificate is { } certificate &&
        RuntimeServiceTlsIdentity.ValidatePinnedClientCertificate(
            certificate,
            null,
            System.Net.Security.SslPolicyErrors.None,
            clientCertificatePins,
            RuntimeOwnerHttpTransport.ServiceBackendCaFile,
            TimeProvider.System.GetUtcNow(),
            System.Security.Cryptography.X509Certificates.X509RevocationMode.NoCheck));
await app.RunAsync();

static string Required(string? value, string name) =>
    string.IsNullOrWhiteSpace(value) ? throw new InvalidOperationException($"{name} is required.") : value;

public partial class Program;
