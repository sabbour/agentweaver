using Agentweaver.Gateway;
using Agentweaver.Identity;
using Agentweaver.Telemetry;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Policy;
using OpenIddict.Validation.AspNetCore;

// Keep owner HTTP clients unbounded here; GatewayOwnerClient applies per-request deadlines.
var builder = WebApplication.CreateBuilder(args);
// Limit each request body to 64 KiB. A route can set a different limit with RequestSizeLimit metadata.
builder.WebHost.ConfigureKestrel(server => server.Limits.MaxRequestBodySize = 64 * 1024);
var options = GatewayOptions.Read(builder.Configuration);
var requestContext = new HttpContextAccessor();
builder.Services.AddSingleton<IHttpContextAccessor>(requestContext);
GatewayEndpoints.SuppressTargetContextRequestLogs(builder.Services, requestContext);

builder.Logging.AddFilter("OpenIddict", LogLevel.Warning);
builder.Logging.AddFilter("OpenIddict.Validation.OpenIddictValidationDispatcher", LogLevel.Warning);
builder.Logging.AddFilter("Microsoft.AspNetCore.Authentication", LogLevel.Warning);
builder.Services.AddSingleton(options);
builder.Services.AddGatewayWebCors(options);
builder.Services.AddAgentweaverTelemetry("agentweaver.gateway");
builder.Services.AddHttpClient(nameof(GatewayOwner.Projects), client =>
    client.Timeout = Timeout.InfiniteTimeSpan)
    .ConfigurePrimaryHttpMessageHandler(RuntimeOwnerHttpTransport.CreateTrustedOwnerHandler);
builder.Services.AddHttpClient(nameof(GatewayOwner.Orchestrator), client =>
    client.Timeout = Timeout.InfiniteTimeSpan)
    .ConfigurePrimaryHttpMessageHandler(RuntimeOwnerHttpTransport.CreateTrustedOwnerHandler);
builder.Services.AddHttpClient(nameof(GatewayOwner.Knowledge), client =>
    client.Timeout = Timeout.InfiniteTimeSpan)
    .ConfigurePrimaryHttpMessageHandler(RuntimeOwnerHttpTransport.CreateTrustedOwnerHandler);
builder.Services.AddHttpClient(nameof(GatewayOwner.Events), client =>
    client.Timeout = Timeout.InfiniteTimeSpan)
    .ConfigurePrimaryHttpMessageHandler(RuntimeOwnerHttpTransport.CreateTrustedOwnerHandler);
builder.Services.AddHttpClient(nameof(GatewayOwner.IdentityBroker), client =>
    client.Timeout = Timeout.InfiniteTimeSpan)
    .ConfigurePrimaryHttpMessageHandler(RuntimeOwnerHttpTransport.CreateTrustedOwnerHandler);
builder.Services.AddHttpClient(nameof(GatewayOwner.Environment), client =>
    client.Timeout = Timeout.InfiniteTimeSpan)
    .ConfigurePrimaryHttpMessageHandler(RuntimeOwnerHttpTransport.CreateTrustedOwnerHandler);
var gatewayAgentHostClientTlsSection = builder.Configuration.GetSection("Gateway:Owners:AgentHostClientTls");
var gatewayAgentHostClientCert = gatewayAgentHostClientTlsSection.Exists()
    ? (gatewayAgentHostClientTlsSection.Get<RuntimeServiceTlsClientOptions>()
        ?? throw new InvalidOperationException("Invalid Gateway AgentHost client TLS configuration."))
        .LoadCertificate(TimeProvider.System)
    : null;
if (options.AgentHostOwnerBaseAddress is not null && gatewayAgentHostClientCert is null)
    throw new InvalidOperationException(
        "Gateway:Owners:AgentHost requires Gateway:Owners:AgentHostClientTls.");
if (gatewayAgentHostClientCert is not null)
    builder.Services.AddKeyedSingleton("gateway-agenthost-client-tls", gatewayAgentHostClientCert);
builder.Services.AddHttpClient(nameof(GatewayOwner.AgentHost), client =>
    client.Timeout = Timeout.InfiniteTimeSpan)
    .ConfigurePrimaryHttpMessageHandler(() =>
    {
        var handler = RuntimeOwnerHttpTransport.CreateTrustedOwnerHandler();
        if (gatewayAgentHostClientCert is not null)
        {
            handler.ClientCertificateOptions = ClientCertificateOption.Manual;
            handler.ClientCertificates.Add(gatewayAgentHostClientCert);
        }
        return handler;
    });
builder.Services.AddSingleton<GatewayOwnerClient>();
builder.Services.AddSingleton<IAuthorizationMiddlewareResultHandler, GatewayAuthorizationResultHandler>();
builder.Services.AddAuthentication(OpenIddictValidationAspNetCoreDefaults.AuthenticationScheme);
builder.Services.AddOpenIddict().AddValidation(validation =>
{
    validation.SetIssuer(options.IdentityIssuer);
    validation.AddAudiences(options.IdentityAudience);
    validation.UseSystemNetHttp();
    validation.UseAspNetCore();
});
builder.Services.AddAuthorization();

// Authentication and authorization run before the explicit public route map.
var app = builder.Build();
app.UseRouting();
app.UseTargetContextGuard();
app.UseRunEgressNoStore();
app.UseCors();
app.UseAuthentication();
app.UseAuthorization();
app.MapGatewayEndpoints();
app.Run();

public partial class Program;
