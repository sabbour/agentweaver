using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Text.Json.Serialization;
using Agentweaver.Abstractions;
using Agentweaver.Identity;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Agentweaver.AgentRuntime;

/// <summary>Strict request body for the host's fixed-credit guard read endpoint.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record RuntimeHostFixedCreditGuardReadRequest(
    RuntimeHostSessionProof? Proof, Guid RequestId, string RequestHash);

/// <summary>Strict locator-only request for the Host to select its current fixed-credit denial pair.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record RuntimeHostFixedCreditGuardSelectionRequest(Guid RuntimeInstanceId);

/// <summary>Strict request body for the host's native credit denial read endpoint.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record RuntimeHostNativeCreditDenialReadRequest(
    RuntimeHostSessionProof? Proof, Guid DispatchId, RuntimeCreditLimitDenialStage Stage);

/// <summary>
/// Maps authenticated HTTP routes for bootstrap, runtime turns, readiness, refresh,
/// and workspace suspend/resume operations.
/// </summary>
public static class RuntimeAgentHostEndpoints
{
    /// <summary>
    /// Adds host routes. Protected routes require a live bearer matching the configure
    /// audience; health routes return only liveness or readiness.
    /// </summary>
    public static IEndpointRouteBuilder MapRuntimeAgentHost(
        this IEndpointRouteBuilder endpoints,
        RuntimeAgentHost host,
        TimeProvider timeProvider,
        Func<HttpContext, bool>? requireServiceCaller = null)
    {
        var readinessDiagnostics = new RuntimeReadinessDiagnostics();
        var configure = host.ConfigureEndpoint;
        endpoints.MapPost(configure.AbsolutePath,
            (HttpContext context, RuntimeBootstrapDeliveryRequest request, CancellationToken token) =>
                ExecuteAsync(context, configure, timeProvider, requireServiceCaller,
                    actor => host.ReceiveAsync(request, actor, token),
                    logConfigureDenial: true)).RequireAuthorization();
        endpoints.MapPost(configure.AbsolutePath + "/activate",
            (HttpContext context, RuntimeHostConfigureRequest request, CancellationToken token) =>
                ExecuteAsync(context, configure, timeProvider, requireServiceCaller,
                    actor => host.ConfigureAsync(request, actor, token),
                    logActivationDenial: true)).RequireAuthorization();
        endpoints.MapPost(configure.AbsolutePath + "/resume-state",
            (HttpContext context, RuntimeResumeBootstrapRequest request, CancellationToken token) =>
                ExecuteAsync(context, configure, timeProvider, requireServiceCaller,
                    actor => host.ReadResumeBootstrapStateAsync(request, actor, token))).RequireAuthorization();
        endpoints.MapGet("/runtime/v1/projects/{projectId}/hosted-model-reasoning-catalog",
            (string projectId, HttpContext context, CancellationToken token) =>
                ExecuteAsync(context, configure, timeProvider, requireServiceCaller,
                    actor => host.ReadHostedModelReasoningCatalogAsync(projectId, actor, token))).RequireAuthorization();
        endpoints.MapPost("/runtime/v1/refresh",
            (HttpContext context, RuntimeHostRefreshRequest request, CancellationToken token) =>
                ExecuteAsync(context, configure, timeProvider, requireServiceCaller,
                    actor => host.RefreshAsync(request, actor, token))).RequireAuthorization();
        endpoints.MapPost("/runtime/v1/turns/fixed-credit-denials/read",
            (HttpContext context, RuntimeHostFixedCreditGuardReadRequest request, CancellationToken token) =>
                ExecuteAsync(context, configure, timeProvider, requireServiceCaller,
                    actor => host.ReadFixedCreditGuardAsync(request, actor, token))).RequireAuthorization();
        endpoints.MapPost("/runtime/v1/turns/fixed-credit-denials/select-current",
            (HttpContext context, RuntimeHostFixedCreditGuardSelectionRequest request, CancellationToken token) =>
                ExecuteAsync(context, configure, timeProvider, requireServiceCaller,
                    actor => host.SelectCurrentFixedCreditGuardAsync(request, actor, token))).RequireAuthorization();
        endpoints.MapPost("/runtime/v1/turns/denials/read",
            (HttpContext context, RuntimeHostNativeCreditDenialReadRequest request, CancellationToken token) =>
                ExecuteAsync(context, configure, timeProvider, requireServiceCaller,
                    actor => host.ReadNativeCreditDenialAsync(request, actor, token))).RequireAuthorization();
        endpoints.MapPost("/runtime/v1/turns/numeric-limit-denials/read",
            (HttpContext context, RuntimeHostNumericLimitDenialReadRequest request, CancellationToken token) =>
                ExecuteAsync(context, configure, timeProvider, requireServiceCaller,
                    actor => host.ReadNumericLimitDenialAsync(request, actor, token))).RequireAuthorization();
        endpoints.MapGet("/runtime/v1/readiness",
            (HttpContext context, CancellationToken token) =>
                ExecuteAsync(context, configure, timeProvider, requireServiceCaller,
                    actor => host.ReadinessAsync(actor, token),
                    readinessDiagnostics: readinessDiagnostics)).RequireAuthorization();
        endpoints.MapGet("/runtime/v1/readiness/evidence",
            (HttpContext context, CancellationToken token) =>
                ExecuteAsync(context, configure, timeProvider, requireServiceCaller,
                    actor => host.ReadReadinessEvidenceAsync(actor, token))).RequireAuthorization();
        endpoints.MapGet("/runtime/v1/readiness/p1-evidence",
            (HttpContext context, CancellationToken token) =>
                ExecuteAsync(context, configure, timeProvider, requireServiceCaller,
                    actor => host.ReadP1EvidenceAsync(actor, token))).RequireAuthorization();
        endpoints.MapPost("/runtime/v1/a2a/message:send",
            (HttpContext context, RuntimeA2ASendRequest request, CancellationToken token) =>
                ExecuteAsync(context, configure, timeProvider, requireServiceCaller,
                    actor => host.SendAsync(BindWorkflowGenerationJob(request, context), actor, token)))
            .RequireAuthorization();
        endpoints.MapPost("/runtime/v1/suspend",
            (HttpContext context, RuntimeHostSuspendRequest request, CancellationToken token) =>
                ExecuteAsync(context, configure, timeProvider, requireServiceCaller,
                    actor => host.SuspendAsync(request, actor, token))).RequireAuthorization();
        endpoints.MapPost("/runtime/v1/workspace/resume",
            (HttpContext context, RuntimeWorkspaceResumeRequest request, CancellationToken token) =>
                ExecuteAsync(context, configure, timeProvider, requireServiceCaller,
                    actor => host.VerifyWorkspaceResumeAsync(request, actor, token))).RequireAuthorization();
        endpoints.MapGet("/health/live", (HttpContext context) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            return Results.Ok(new { status = "live" });
        });
        endpoints.MapGet("/health/ready", async (HttpContext context, CancellationToken token) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            try
            {
                await host.ReadinessAsync(token).ConfigureAwait(false);
                return Results.Ok(new { status = "ready" });
            }
            catch (Exception failure) when (failure is RuntimeAuthorizationException or RuntimeStartupException or
                HttpRequestException or ObjectDisposedException)
            {
                readinessDiagnostics.TryWarn(context.RequestServices, failure);
                return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
            }
            catch (OperationCanceledException failure) when (!token.IsCancellationRequested)
            {
                readinessDiagnostics.TryWarn(context.RequestServices, failure);
                throw;
            }
            catch (Exception failure) when (failure is not OutOfMemoryException &&
                !token.IsCancellationRequested)
            {
                readinessDiagnostics.TryWarn(context.RequestServices, failure);
                throw;
            }
        });
        return endpoints;
    }

    private static RuntimeA2ASendRequest BindWorkflowGenerationJob(RuntimeA2ASendRequest request, HttpContext context)
    {
        if (!context.Request.Headers.TryGetValue(RuntimeA2AMetadata.WorkflowGenerationJobHeader, out var values))
            return request;
        if (values.Count != 1 || !Guid.TryParseExact(values[0], "D", out var jobId) ||
            jobId == Guid.Empty || request.Message?.Metadata is null)
            throw new RuntimeAuthorizationException("runtime_a2a_message_invalid");
        return new(request.Message with { Metadata = request.Message.Metadata with { WorkflowGenerationJobId = jobId } });
    }

    private static readonly HashSet<string> SafeActivationDenialCodes = new(StringComparer.Ordinal)
    {
        "runtime_actor_expired",
        "runtime_binding_invalid",
        "runtime_byok_binding_pin_required",
        "runtime_checkpoint_recovery_material_unavailable",
        "runtime_configuration_acknowledgment_conflict",
        "runtime_configuration_audience_invalid",
        "runtime_configuration_conflict",
        "runtime_configuration_invalid",
        "runtime_configuration_route_unavailable",
        "runtime_copilot_access_token_invalid",
        "runtime_cost_preflight_source_mismatch",
        "runtime_credential_unavailable",
        "runtime_delivery_unavailable",
        "runtime_exchange_receipt_invalid",
        "runtime_grant_receipt_invalid",
        "runtime_grant_registration_mismatch",
        "runtime_hash_invalid",
        "runtime_identifier_invalid",
        "runtime_image_invalid",
        "runtime_image_mismatch",
        "runtime_image_or_endpoint_mismatch",
        "runtime_journal_cache_invalid",
        "runtime_journal_cursor_invalid",
        "runtime_journal_page_invalid",
        "runtime_journal_role_invalid",
        "runtime_journal_turn_invalid",
        "runtime_material_read_binding_invalid",
        "runtime_material_read_invalid",
        "runtime_material_receipt_invalid",
        "runtime_mcp_server_binding_changed",
        "runtime_mcp_server_binding_invalid",
        "runtime_mcp_tool_interception_unavailable",
        "runtime_model_binding_pin_mismatch",
        "runtime_model_binding_revision_required",
        "runtime_model_credential_identity_invalid",
        "runtime_model_credential_response_invalid",
        "runtime_model_credential_unavailable",
        "runtime_model_grant_receipt_invalid",
        "runtime_model_grant_stale",
        "runtime_model_prompt_capacity_unavailable",
        "runtime_model_reference_unavailable",
        "runtime_model_source_mode_unavailable",
        "runtime_native_version_mismatch",
        "runtime_numeric_limit_invalid",
        "runtime_numeric_limits_unsupported",
        "runtime_owner_context_stale",
        "runtime_owner_denied",
        "runtime_placement_not_ready",
        "runtime_prompt_capacity_changed",
        "runtime_purpose_invalid",
        "runtime_reasoning_effort_unsupported",
        "runtime_recovery_model_binding_mismatch",
        "runtime_recovery_model_binding_unavailable",
        "runtime_recovery_receipt_invalid",
        "runtime_registration_stale",
        "runtime_registration_unavailable",
        "runtime_replacement_cache_recovery_invalid",
        "runtime_replacement_lineage_invalid",
        "runtime_replay_credential_invalid",
        "runtime_resume_authority_changed",
        "runtime_resume_binding_invalid",
        "runtime_resume_bootstrap_request_invalid",
        "runtime_resume_cache_receipt_invalid",
        "runtime_resume_cache_unavailable",
        "runtime_resume_journal_incomplete",
        "runtime_resume_journal_prefix_too_large",
        "runtime_resume_journal_receipt_invalid",
        "runtime_resume_journal_scope_invalid",
        "runtime_resume_journal_source_missing",
        "runtime_resume_registration_stale",
        "runtime_sdk_credential_unavailable",
        "runtime_sdk_effective_model_mismatch",
        "runtime_sdk_effective_reasoning_effort_mismatch",
        "runtime_sdk_model_unavailable",
        "runtime_sdk_session_mismatch",
        "runtime_sdk_source_receipt_invalid",
        "runtime_session_unavailable",
        "runtime_skill_content_binding_mismatch",
        "runtime_skill_content_invalid",
        "runtime_skill_content_stale",
        "runtime_source_credential_unavailable",
        "runtime_usage_affinity_unavailable",
        "runtime_usage_audience_invalid",
        "runtime_usage_persistence_failed"
    };

    private static string SafeActivationDenialCode(string? code) =>
        code is not null && SafeActivationDenialCodes.Contains(code)
            ? code
            : "runtime_owner_denied";

    private static readonly HashSet<string> SafeConfigureDenialCodes = new(StringComparer.Ordinal)
    {
        "runtime_checkpoint_recovery_unavailable",
        "runtime_delivery_binding_invalid",
        "runtime_delivery_conflict",
        "runtime_owner_binding_changed",
        "runtime_owner_cache_contract_invalid",
        "runtime_owner_redirect_rejected",
        "runtime_pending_delivery_invalid",
        "runtime_receiver_unavailable",
        "runtime_registration_invalid",
        "runtime_registration_mismatch"
    };

    private static string SafeConfigureDenialCode(string? code) =>
        code is not null && (SafeConfigureDenialCodes.Contains(code) || SafeActivationDenialCodes.Contains(code))
            ? code
            : "runtime_owner_denied";

    private static readonly HashSet<string> SafeStartupFailureCodes = new(StringComparer.Ordinal)
    {
        "runtime_startup_evidence_invalid",
        "runtime_startup_phase_missing_or_image_mismatch",
        "runtime_startup_time_budget_exceeded"
    };

    private static string SafeStartupFailureCode(string? code) =>
        code is not null && SafeStartupFailureCodes.Contains(code)
            ? code
            : "runtime_startup_failed";

    /// <summary>Authenticates one request, invokes its host operation, and maps failures to safe status codes.</summary>
    private static async Task<IResult> ExecuteAsync<T>(
        HttpContext context, Uri audience, TimeProvider time,
        Func<HttpContext, bool>? requireServiceCaller, Func<RuntimeActorAuthorization, Task<T>> action,
        bool logActivationDenial = false, bool logConfigureDenial = false,
        RuntimeReadinessDiagnostics? readinessDiagnostics = null)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (requireServiceCaller is not null && !requireServiceCaller(context))
            return Results.Unauthorized();
        var authentication = await context.AuthenticateAsync().ConfigureAwait(false);
        if (!authentication.Succeeded || authentication.Properties?.ExpiresUtc is not { } expiry ||
            expiry <= time.GetUtcNow() ||
            !AuthenticationHeaderValue.TryParse(context.Request.Headers.Authorization, out var header) ||
            !string.Equals(header.Scheme, "Bearer", StringComparison.OrdinalIgnoreCase) ||
            string.IsNullOrWhiteSpace(header.Parameter) || context.Request.Headers["X-Agentweaver-Tenant"].Count > 1)
            return Results.Unauthorized();
        if (context.Request.Scheme != audience.Scheme ||
            context.Request.Host.ToUriComponent() != audience.Authority)
            return Results.BadRequest(new { code = "runtime_configuration_audience_invalid" });
        var bearer = new SecretCredential(header.Parameter, expiry, time);
        try
        {
            return Results.Ok(await action(new(bearer,
                context.Request.Headers["X-Agentweaver-Tenant"].SingleOrDefault())).ConfigureAwait(false));
        }
        catch (RuntimeAuthorizationException failure)
        {
            LogReadinessFailure(context, readinessDiagnostics, failure);
            var statusCode = failure.Code is
                "runtime_fixed_credit_guard_unavailable" or "runtime_fixed_credit_no_send_unavailable" or
                "runtime_usage_source_unavailable" or "runtime_owner_unavailable" or
                "runtime_owner_timeout" or "runtime_owner_contract_invalid" or
                "runtime_owner_response_contract_invalid" or
                "runtime_native_policy_unavailable"
                ? StatusCodes.Status503ServiceUnavailable
                : failure.Code == "runtime_numeric_limit_denial_not_found"
                    ? StatusCodes.Status404NotFound
                : StatusCodes.Status403Forbidden;
            if (logConfigureDenial && statusCode == StatusCodes.Status403Forbidden)
            {
                try
                {
                    context.RequestServices.GetRequiredService<ILoggerFactory>()
                        .CreateLogger(nameof(RuntimeAgentHostEndpoints))
                        .LogWarning(
                            "AgentHost configure denied: reason {ReasonCode}, trace {TraceId}.",
                            SafeConfigureDenialCode(failure.Code),
                            context.TraceIdentifier);
                }
                catch
                {
                }
            }
            if (logActivationDenial && statusCode == StatusCodes.Status403Forbidden)
            {
                context.RequestServices.GetRequiredService<ILoggerFactory>()
                    .CreateLogger(nameof(RuntimeAgentHostEndpoints))
                    .LogWarning(
                        "AgentHost activation denied: reason {ReasonCode}, trace {TraceId}.",
                        SafeActivationDenialCode(failure.Code),
                        context.TraceIdentifier);
            }
            if (failure.PolicyReadNoSend is { } policyReadNoSend)
                return Results.Json(new { code = failure.Code, policyReadNoSend }, statusCode: statusCode);
            return failure.FixedCreditGuard is { } fixedCreditGuard
                ? Results.Json(new { code = failure.Code, fixedCreditGuard }, statusCode: statusCode)
                : Results.Json(new { code = failure.Code }, statusCode: statusCode);
        }
        catch (RuntimeStartupException failure)
        {
            LogReadinessFailure(context, readinessDiagnostics, failure);
            if (logActivationDenial)
            {
                var logger = context.RequestServices.GetRequiredService<ILoggerFactory>()
                    .CreateLogger(nameof(RuntimeAgentHostEndpoints));
                if (failure.Failure is { } budget)
                {
                    logger.LogWarning(
                        "AgentHost activation startup failed: reason {ReasonCode}, failure kind {FailureKind}, " +
                        "phase {Phase}, budget {BudgetSeconds} seconds, trace {TraceId}.",
                        SafeStartupFailureCode(failure.Code), budget.Kind, budget.Phase, budget.BudgetSeconds,
                        context.TraceIdentifier);
                }
                else
                {
                    logger.LogWarning(
                        "AgentHost activation startup failed: reason {ReasonCode}, trace {TraceId}.",
                        SafeStartupFailureCode(failure.Code), context.TraceIdentifier);
                }
            }
            return Results.Json(new { code = failure.Code, failure.Failure },
                statusCode: StatusCodes.Status503ServiceUnavailable);
        }
        catch (ArgumentException)
        {
            LogReadinessFailure(context, readinessDiagnostics, "other");
            return Results.BadRequest(new { code = "runtime_request_invalid" });
        }
        catch (HttpRequestException failure)
        {
            LogReadinessFailure(context, readinessDiagnostics, failure);
            return Results.Json(new { code = "runtime_owner_unavailable" },
                statusCode: StatusCodes.Status503ServiceUnavailable);
        }
        catch (PlatformNotSupportedException failure)
        {
            LogReadinessFailure(context, readinessDiagnostics, failure);
            return Results.Json(new { code = "runtime_workspace_flush_unsupported" },
                statusCode: StatusCodes.Status503ServiceUnavailable);
        }
        catch (OperationCanceledException failure) when (!context.RequestAborted.IsCancellationRequested)
        {
            LogReadinessFailure(context, readinessDiagnostics, failure);
            return Results.Json(new { code = "runtime_owner_timeout" },
                statusCode: StatusCodes.Status503ServiceUnavailable);
        }
        catch (Exception failure) when (failure is not OutOfMemoryException &&
            !context.RequestAborted.IsCancellationRequested)
        {
            if (readinessDiagnostics is null)
            {
                context.RequestServices.GetRequiredService<ILoggerFactory>()
                    .CreateLogger(nameof(RuntimeAgentHostEndpoints))
                    .LogError("AgentHost request failed: {FailureType}, trace {TraceId}.",
                        failure.GetType().Name, context.TraceIdentifier);
            }
            else
            {
                LogReadinessFailure(context, readinessDiagnostics, failure);
            }
            return Results.Json(new { code = "runtime_execution_failed", traceId = context.TraceIdentifier },
                statusCode: StatusCodes.Status503ServiceUnavailable);
        }
        finally
        {
            // The bearer is request-scoped, so invalidate it when Host processing ends, including on failure.
            bearer.Invalidate();
        }
    }

    private static void LogReadinessFailure(
        HttpContext context, RuntimeReadinessDiagnostics? diagnostics, Exception failure) =>
        diagnostics?.TryWarn(context.RequestServices, failure);

    private static void LogReadinessFailure(
        HttpContext context, RuntimeReadinessDiagnostics? diagnostics, string reason) =>
        diagnostics?.TryWarn(context.RequestServices, reason);

    private sealed class RuntimeReadinessDiagnostics
    {
        private static readonly HashSet<string> AllowedReasons = new(StringComparer.Ordinal)
        {
            "runtime_credential_unavailable",
            "runtime_host_not_ready",
            "runtime_owner_denied",
            "runtime_owner_timeout",
            "runtime_owner_unavailable",
            "runtime_registration_stale",
            "runtime_registration_unavailable",
            "runtime_usage_persistence_failed"
        };

        private readonly ConcurrentDictionary<string, byte> _warned =
            new(StringComparer.Ordinal);

        public void TryWarn(IServiceProvider services, Exception failure)
        {
            var reason = RuntimeDiagnosticFailure.Reason(failure) ?? failure switch
            {
                RuntimeAuthorizationException authorization =>
                    authorization.Code is "runtime_credential_unavailable" or
                        "runtime_model_credential_unavailable"
                        ? "runtime_credential_unavailable"
                        : authorization.Code,
                RuntimeStartupException startup => startup.Code,
                HttpRequestException => "runtime_owner_unavailable",
                ObjectDisposedException => "runtime_host_not_ready",
                OperationCanceledException => "runtime_owner_timeout",
                _ => "other"
            };
            TryWarn(services, reason);
        }

        public void TryWarn(IServiceProvider services, string? reason)
        {
            var safeReason = reason is not null && AllowedReasons.Contains(reason) ? reason : "other";
            if (!_warned.TryAdd(safeReason, 0))
                return;
            try
            {
                services.GetRequiredService<ILoggerFactory>()
                    .CreateLogger(nameof(RuntimeAgentHostEndpoints))
                    .LogWarning("AgentHost readiness failed: reason {ReasonCode}.", safeReason);
            }
            catch
            {
            }
        }
    }
}
