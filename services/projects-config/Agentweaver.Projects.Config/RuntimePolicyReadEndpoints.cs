using System.Net.Sockets;
using Agentweaver.Abstractions;
using Agentweaver.Identity;
using Microsoft.AspNetCore.Mvc;
using Npgsql;

namespace Agentweaver.Projects.Config;

/// <summary>Maps the private mTLS run-scoped native policy snapshot route for Orchestrator.</summary>
public static class RuntimePolicyReadEndpoints
{
    internal const string ChannelKey = "RuntimePolicyRead";
    internal const string SectionName = "ProjectsConfig:RuntimePolicyRead:Tls";

    public static void MapRuntimePolicyRead(this IEndpointRouteBuilder app, bool internalEnabled)
    {
        if (!internalEnabled)
            return;

        app.MapGet("/internal/runtime-policy/projects/{projectId}/runs/{runId}", async (
            string projectId,
            string runId,
            HttpContext context,
            [FromServices] ProjectsConfigService projectsService,
            [FromServices] NativeAcsPolicyStore policyStore,
            [FromServices] ProjectAuthorizationOwner authorizationOwner,
            CancellationToken cancellationToken) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            try
            {
                IssueSyncServiceTransport.RequirePeer(context, ChannelKey);
            }
            catch (RuntimeAuthorizationException error)
            {
                return Results.Json(new { code = error.Code, error = error.Code }, statusCode: StatusCodes.Status403Forbidden);
            }

            if (context.Request.QueryString.HasValue ||
                context.Request.ContentLength is > 0 ||
                context.Request.Headers.TransferEncoding.Count > 0)
                return Results.Json(
                    new { code = "native_acs_policy_read_invalid", error = "native_acs_policy_read_invalid" },
                    statusCode: StatusCodes.Status400BadRequest);

            try
            {
                var caller = await authorizationOwner.ResolveAsync(
                    context.User,
                    context.Request.Headers[ProjectAuthorizationOwner.TenantSelectorHeader].ToArray(),
                    cancellationToken).ConfigureAwait(false);
                var snapshot = await projectsService.ReadRuntimeNativePolicySnapshotAsync(
                    caller, projectId, runId, policyStore, cancellationToken).ConfigureAwait(false);
                return Results.Ok(snapshot);
            }
            catch (ProjectConfigException exception)
            {
                cancellationToken.ThrowIfCancellationRequested();
                return Results.Json(
                    new { code = exception.Code, error = exception.Code },
                    statusCode: exception.StatusCode);
            }
            catch (Exception exception) when (IsSourceFailure(exception))
            {
                cancellationToken.ThrowIfCancellationRequested();
                return Results.Json(
                    new { code = "native_acs_policy_unavailable", error = "native_acs_policy_unavailable" },
                    statusCode: StatusCodes.Status503ServiceUnavailable);
            }
        }).RequireAuthorization();
    }

    private static bool IsSourceFailure(Exception exception) =>
        exception is NpgsqlException or TimeoutException or SocketException ||
        exception is InvalidOperationException && exception.InnerException is NpgsqlException;
}
