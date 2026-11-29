using System.Text.Json;
using System.Text.Json.Serialization;
using Agentweaver.Abstractions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Agentweaver.Projects.Config;

internal static class ModelProviderRemovalEndpoints
{
    internal const string Purpose = "provider-removal";
    internal const string BaseRoute = "/internal/byok/provider-removals";
    internal const string AcceptanceEnabledConfigKey = "ProjectsConfig:ProviderRemovalAcceptanceEnabled";
    internal const string PrivateHostConfigKey = "ProjectsConfig:ProviderRemovalPrivateHost";
    private const int MaximumBodyBytes = 16 * 1024;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        PropertyNameCaseInsensitive = false,
        MaxDepth = 16,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    internal static IEndpointRouteBuilder MapModelProviderRemovalEndpoints(
        this IEndpointRouteBuilder app, bool privateEnabled)
    {
        var platform = app.MapGroup("/api/platform/byok-providers").RequireAuthorization();
        platform.MapDelete("/{providerId}", (
                HttpContext context, string providerId, ProjectAuthorizationOwner owner,
                CancellationToken cancellationToken) =>
            RemoveAsync(context, owner, ModelProviderBindingScope.Platform,
                null, providerId, privateEnabled && IsAcceptanceEnabled(context), cancellationToken))
            .WithName("removePlatformByokProvider");
        var project = app.MapGroup("/api/projects/{projectId}/byok-providers").RequireAuthorization();
        project.MapDelete("/{providerId}", (
                HttpContext context, string projectId, string providerId, ProjectAuthorizationOwner owner,
                CancellationToken cancellationToken) =>
            RemoveAsync(context, owner, ModelProviderBindingScope.Project,
                projectId, providerId, privateEnabled && IsAcceptanceEnabled(context), cancellationToken))
            .WithName("removeProjectByokProvider");

        if (privateEnabled)
        {
            var internalGroup = app.MapGroup(BaseRoute)
                .RequireAuthorization(ProjectAuthorizationOwner.BrokerCredentialPublicationAuthorizationPolicy);
            internalGroup.MapPost("/pending", (
                HttpContext context, CancellationToken cancellationToken) =>
                ReadPendingAsync(context, cancellationToken));
            internalGroup.MapPost("/receipts", (
                HttpContext context, CancellationToken cancellationToken) =>
                FinalizeAsync(context, cancellationToken));
            internalGroup.MapPost("/drain-credential-claim", (
                HttpContext context, CancellationToken cancellationToken) =>
                DrainCredentialClaimAsync(context, cancellationToken));
        }
        return app;
    }

    private static async Task<IResult> RemoveAsync(
        HttpContext context,
        ProjectAuthorizationOwner owner,
        ModelProviderBindingScope scope,
        string? projectId,
        string providerId,
        bool acceptanceEnabled,
        CancellationToken cancellationToken)
    {
        var service = context.RequestServices.GetRequiredService<ModelProviderRemovalService>();
        context.Response.Headers.CacheControl = "no-store";
        try
        {
            if (context.Request.Query.Count != 0 ||
                !string.Equals(
                    context.Request.ContentType?.Split(';', 2)[0],
                    "application/json",
                    StringComparison.OrdinalIgnoreCase))
                return Error("model_provider_draft_invalid_request", 400);
            var request = await ReadAsync<RemoveModelProviderRequest>(context, cancellationToken)
                .ConfigureAwait(false);
            if (request is null || !request.IsValid)
                return Error("model_provider_draft_invalid_request", 400);
            var caller = await owner.ResolveAsync(
                context.User,
                context.Request.Headers[ProjectAuthorizationOwner.TenantSelectorHeader].ToArray(),
                cancellationToken).ConfigureAwait(false);
            if (!acceptanceEnabled)
            {
                var replay = await service.ReplayAsync(
                    caller, scope, projectId, providerId, request, cancellationToken)
                    .ConfigureAwait(false);
                return replay.Status == "complete"
                    ? Results.NoContent()
                    : Results.Json(replay, statusCode: 202);
            }
            ModelProviderRemovalResponse response;
            response = await service.RemoveAsync(
                caller, scope, projectId, providerId, request, cancellationToken).ConfigureAwait(false);
            return response.Status == "complete"
                ? Results.NoContent()
                : Results.Json(response with { Status = "pending" }, statusCode: 202);
        }
        catch (ModelProviderRemovalException exception)
        {
            return Error(exception.Code, exception.StatusCode);
        }
        catch (ProjectConfigException exception)
        {
            return Error(exception.Code, exception.StatusCode);
        }
        catch (JsonException)
        {
            return Error("model_provider_draft_invalid_request", 400);
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            throw;
        }
    }

    private static async Task<IResult> ReadPendingAsync(
        HttpContext context, CancellationToken cancellationToken)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (!IsRemovalPeer(context) || !BrokerRunBindingTlsIdentity.IsNativeHttps(context) ||
            !IsPrivateHost(context) || context.Request.Query.Count != 0)
            return Error("model_provider_removal_invalid_request", 400);
        var request = await ReadAsync<PendingRemovalRequest>(context, cancellationToken)
            .ConfigureAwait(false);
        if (request is null || request.PageSize is < 1 or > 100)
            return Error("model_provider_removal_invalid_request", 400);
        var service = context.RequestServices.GetRequiredService<ModelProviderRemovalService>();
        return Results.Ok(await service.ReadPendingAsync(
            request.PageSize, request.AfterOperationId, cancellationToken).ConfigureAwait(false));
    }

    private static async Task<IResult> FinalizeAsync(
        HttpContext context, CancellationToken cancellationToken)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (!IsRemovalPeer(context) || !BrokerRunBindingTlsIdentity.IsNativeHttps(context) ||
            !IsPrivateHost(context) || context.Request.Query.Count != 0)
            return Error("model_provider_removal_invalid_request", 400);
        try
        {
            var receipt = await ReadAsync<ModelProviderRemovalReceipt>(context, cancellationToken)
                .ConfigureAwait(false);
            if (receipt is null || !receipt.IsValid ||
                ReadClaim(context.User, "operation_id") != receipt.OperationId.ToString("D"))
                return Error("model_provider_removal_receipt_invalid", 400);
            var service = context.RequestServices.GetRequiredService<ModelProviderRemovalService>();
            return Results.Ok(await service.FinalizeAsync(receipt, cancellationToken).ConfigureAwait(false));
        }
        catch (ModelProviderRemovalException exception)
        {
            return Error(exception.Code, exception.StatusCode);
        }
    }

    private static async Task<IResult> DrainCredentialClaimAsync(
        HttpContext context, CancellationToken cancellationToken)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (!IsRemovalPeer(context) || !BrokerRunBindingTlsIdentity.IsNativeHttps(context) ||
            !IsPrivateHost(context) || context.Request.Query.Count != 0)
            return Error("model_provider_removal_invalid_request", 400);
        try
        {
            var request = await ReadAsync<DrainModelProviderRemovalCredentialClaimRequest>(
                context, cancellationToken).ConfigureAwait(false);
            if (request is null ||
                ReadClaim(context.User, "operation_id") != request.RemovalOperationId.ToString("D"))
                return Error("model_provider_removal_invalid_request", 400);
            var service = context.RequestServices.GetRequiredService<ModelProviderRemovalService>();
            return Results.Ok(await service.DrainCredentialClaimAsync(
                request, cancellationToken).ConfigureAwait(false));
        }
        catch (ModelProviderRemovalException exception)
        {
            return Error(exception.Code, exception.StatusCode);
        }
    }

    private static bool IsRemovalPeer(HttpContext context) =>
        ReadClaim(context.User, "sub") == ProjectAuthorizationOwner.BrokerCredentialPublicationServiceSubject &&
        ReadClaim(context.User, "purpose") == Purpose;

    private static bool IsPrivateHost(HttpContext context)
    {
        var configured = context.RequestServices.GetService<IConfiguration>()?[PrivateHostConfigKey];
        if (string.IsNullOrWhiteSpace(configured))
            return true;
        if (!context.Request.Host.HasValue)
            return false;
        var expected = HostString.FromUriComponent(configured.Trim());
        if (string.IsNullOrWhiteSpace(expected.Host))
            return false;
        return string.Equals(context.Request.Host.Host, expected.Host, StringComparison.OrdinalIgnoreCase) &&
               (expected.Port is null || context.Request.Host.Port == expected.Port);
    }

    private static string? ReadClaim(System.Security.Claims.ClaimsPrincipal principal, string type)
    {
        var values = principal.FindAll(type).Take(2).ToArray();
        return values.Length == 1 ? values[0].Value : null;
    }

    private static async Task<T?> ReadAsync<T>(HttpContext context, CancellationToken cancellationToken)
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
                throw new ModelProviderRemovalException("request_body_too_large", 413);
            await bounded.WriteAsync(buffer.AsMemory(0, count), cancellationToken).ConfigureAwait(false);
        }
        if (bounded.Length == 0)
            return default;
        return JsonSerializer.Deserialize<T>(bounded.ToArray(), JsonOptions);
    }

    private static bool IsAcceptanceEnabled(HttpContext context) =>
        context.RequestServices.GetService<IConfiguration>()?.GetValue<bool>(AcceptanceEnabledConfigKey) ?? false;

    private static IResult Error(string code, int statusCode) =>
        Results.Json(new { code }, statusCode: statusCode);

    private sealed record PendingRemovalRequest(int PageSize, Guid? AfterOperationId = null);
}
