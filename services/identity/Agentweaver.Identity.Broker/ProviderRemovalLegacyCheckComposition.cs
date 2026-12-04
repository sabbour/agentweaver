using System.Text.Json;
using System.Text.Json.Serialization;
using Agentweaver.Abstractions;
using Agentweaver.Identity;
using Microsoft.AspNetCore.Connections.Features;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Microsoft.EntityFrameworkCore;

namespace Agentweaver.Identity.Broker;

/// <summary>Configures the dedicated Projects channel used to check unresolved legacy disable claims.</summary>
public static class ProviderRemovalLegacyCheckComposition
{
    public const string RecipientTlsKey = "provider-removal-legacy-check-recipient";
    public const string SectionName = "IdentityBroker:ProviderRemovalLegacyCheck";
    public const string ListenerName = "ProviderRemovalLegacyCheck";
    public const string Route = "/internal/byok/provider-removals/legacy-disable-check";
    private const int MaximumBodyBytes = 16 * 1024;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        PropertyNameCaseInsensitive = false,
        MaxDepth = 16,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    /// <summary>Adds the pinned Projects TLS profile and isolated HTTPS listener when configured.</summary>
    public static bool AddProviderRemovalLegacyCheckTls(this WebApplicationBuilder builder)
    {
        var section = builder.Configuration.GetSection(SectionName);
        var endpoints = builder.Configuration.GetSection("Kestrel:Endpoints");
        if (!section.Exists())
        {
            if (!string.IsNullOrWhiteSpace(endpoints[ListenerName + ":Url"]))
                throw new InvalidOperationException(
                    "Provider removal legacy check Kestrel endpoint requires IdentityBroker:ProviderRemovalLegacyCheck:Tls.");
            return false;
        }
        var options = (section.GetSection("Tls").Get<RuntimeServiceTlsOptions>()
            ?? throw new InvalidOperationException("Provider removal legacy check requires an explicit TLS profile."))
            .Validate("IdentityBroker", "Projects");
        if (options.PeerCertificateSha256Pins!.Contains(
                options.LocalCertificateSha256!, StringComparer.OrdinalIgnoreCase))
            throw new InvalidOperationException("The Projects peer requires a different service certificate.");
        if (!KestrelEndpointComposition.TryParseBindUri(endpoints[ListenerName + ":Url"], out var address) ||
            !RuntimeContractValidation.IsHttpsEndpoint(address) || address.AbsolutePath != "/" ||
            address.Port != options.ListenerPort ||
            endpoints.GetChildren().Any(endpoint =>
                endpoint.Key != ListenerName &&
                KestrelEndpointComposition.TryParseSiblingBindPort(endpoint["Url"], out var otherPort) &&
                otherPort == options.ListenerPort))
            throw new InvalidOperationException(
                "Provider removal legacy check requires its own configured HTTPS listener and port.");

        builder.Services.AddKeyedSingleton(RecipientTlsKey, options);
        builder.Services.AddKeyedSingleton<RuntimeServiceTlsIdentity>(RecipientTlsKey, (services, _) =>
            new RuntimeServiceTlsIdentity(
                options, "IdentityBroker", "Projects", services.GetRequiredService<TimeProvider>()));
        KestrelEndpointComposition.AddEndpoint(builder, (loader, server) =>
            loader.Endpoint(ListenerName, endpoint =>
            {
                var identity = server.ApplicationServices
                    .GetRequiredKeyedService<RuntimeServiceTlsIdentity>(RecipientTlsKey);
                endpoint.HttpsOptions.ServerCertificate = identity.Certificate;
                endpoint.HttpsOptions.SslProtocols = RuntimeServiceTlsIdentity.AllowedProtocols;
                endpoint.HttpsOptions.ClientCertificateMode = ClientCertificateMode.RequireCertificate;
                endpoint.HttpsOptions.CheckCertificateRevocation = true;
                endpoint.HttpsOptions.ClientCertificateValidation = identity.AcceptClientCertificate;
            }));
        return true;
    }

    /// <summary>Requires the dedicated listener and the pinned Projects client certificate.</summary>
    public static void RequireProjects(HttpContext context)
    {
        var options = context.RequestServices
            .GetKeyedService<RuntimeServiceTlsOptions>(RecipientTlsKey)
            ?? throw new RuntimeAuthorizationException("provider_removal_legacy_check_unavailable");
        if (options.LocalServiceName != "IdentityBroker" || options.PeerServiceName != "Projects")
            throw new RuntimeAuthorizationException("provider_removal_legacy_check_profile_invalid");
        var protocol = context.Features.Get<ITlsHandshakeFeature>()?.Protocol;
        RuntimeServiceTlsIdentity.RequireDirectTls(
            context.Request.IsHttps, protocol, context.Connection.LocalPort, options.ListenerPort);
        var identity = context.RequestServices
            .GetRequiredKeyedService<RuntimeServiceTlsIdentity>(RecipientTlsKey);
        if (identity.LocalServiceName != "IdentityBroker" || identity.PeerServiceName != "Projects")
            throw new RuntimeAuthorizationException("provider_removal_legacy_check_profile_invalid");
        identity.RequirePeerConnection(
            context.Request.IsHttps, protocol, context.Connection.LocalPort,
            context.Features.Get<ITlsConnectionFeature>()?.ClientCertificate);
    }

    internal static void MapProviderRemovalLegacyCheckEndpoint(this WebApplication app, bool enabled)
    {
        if (!enabled)
            return;
        app.MapPost(Route, HandleAsync);
    }

    internal static async Task<IResult> HandleAsync(
        HttpContext context,
        IdentityBrokerDbContext db,
        CancellationToken cancellationToken)
    {
        context.Response.Headers.CacheControl = "no-store";
        try
        {
            RequireProjects(context);
        }
        catch (RuntimeAuthorizationException exception)
        {
            return Results.Json(new { code = exception.Code }, statusCode: 403);
        }

        if (context.Request.Query.Count != 0 ||
            !string.Equals(
                context.Request.ContentType?.Split(';', 2)[0],
                "application/json",
                StringComparison.OrdinalIgnoreCase))
            return Results.Json(new { code = "provider_removal_legacy_check_invalid_request" }, statusCode: 400);

        LegacyDisableClaimCheckRequest? request;
        try
        {
            request = await ReadAsync(context, cancellationToken).ConfigureAwait(false);
        }
        catch (InvalidOperationException)
        {
            return Results.Json(new { code = "request_body_too_large" }, statusCode: 413);
        }
        catch (JsonException)
        {
            return Results.Json(new { code = "provider_removal_legacy_check_invalid_request" }, statusCode: 400);
        }

        if (request is null || !request.IsValid)
            return Results.Json(new { code = "provider_removal_legacy_check_invalid_request" }, statusCode: 400);

        var credScope = request.Scope == ModelProviderBindingScope.Platform
            ? ModelProviderCredentialScope.Platform
            : ModelProviderCredentialScope.Project;
        var hasLegacy = await db.ModelProviderCredentialWriteClaims.AsNoTracking()
            .AnyAsync(item =>
                item.ProviderId == request.ProviderId &&
                item.Scope == credScope &&
                item.ProjectId == request.ProjectId &&
                item.State == ModelProviderCredentialWriteClaimState.DisablePending &&
                item.Purpose == "credential-disable" &&
                item.Tenant == null &&
                item.PreflightId == null,
                cancellationToken)
            .ConfigureAwait(false);

        return Results.Ok(new LegacyDisableClaimCheckResponse(hasLegacy));
    }

    private static async Task<LegacyDisableClaimCheckRequest?> ReadAsync(
        HttpContext context, CancellationToken cancellationToken)
    {
        await using var bounded = new MemoryStream();
        var buffer = new byte[4096];
        while (true)
        {
            var count = await context.Request.Body.ReadAsync(
                buffer.AsMemory(0, Math.Min(buffer.Length, MaximumBodyBytes + 1 - (int)bounded.Length)),
                cancellationToken).ConfigureAwait(false);
            if (count == 0)
                break;
            if (bounded.Length + count > MaximumBodyBytes)
                throw new InvalidOperationException("Request body too large.");
            await bounded.WriteAsync(buffer.AsMemory(0, count), cancellationToken).ConfigureAwait(false);
        }
        if (bounded.Length == 0)
            return null;
        return JsonSerializer.Deserialize<LegacyDisableClaimCheckRequest>(bounded.ToArray(), JsonOptions);
    }
}
