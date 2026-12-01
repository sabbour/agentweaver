using Microsoft.AspNetCore.Cors.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

namespace Agentweaver.Gateway;

/// <summary>Creates per-route browser policies limited to the configured Web origin and required headers.</summary>
public static class GatewayWebCors
{
    public const string OpenApiPolicyName = "GatewayWebOpenApi";
    public const string CopilotConnectionsPolicyName = "GatewayWebCopilotConnections";

    /// <summary>Returns the route-specific CORS policy key used when mapping a catalog route.</summary>
    public static string PolicyName(GatewayRoute route) => $"GatewayWeb:{route.OperationId}";

    /// <summary>Registers narrow CORS policies for OpenAPI, connection flows, and catalogued API operations.</summary>
    public static IServiceCollection AddGatewayWebCors(
        this IServiceCollection services,
        GatewayOptions options)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(options);

        var origin = options.WebOrigin.GetLeftPart(UriPartial.Authority);
        services.AddCors(cors =>
        {
            cors.AddPolicy(OpenApiPolicyName, policy => policy
                .WithOrigins(origin)
                .WithMethods("GET")
                .WithHeaders("Accept"));
            // Only the connection policy allows credentials. The Copilot connection flow sends a Broker cookie.
            cors.AddPolicy(CopilotConnectionsPolicyName, policy => policy
                .WithOrigins(origin)
                .WithMethods("GET", "POST")
                .WithHeaders("Authorization", "Accept", "Content-Type", "X-Agentweaver-Tenant")
                .AllowCredentials());
            foreach (var route in GatewayRouteCatalog.Routes)
            {
                var headers = new List<string> { "Authorization", "Accept" };
                if (route.HasJsonBody) headers.Add("Content-Type");
                if (route.ForwardTenantSelector) headers.Add("X-Agentweaver-Tenant");
                // Generation writes send a second bearer for the Projects write.
                if (route.OperationId is
                    "formulateCastingProposal" or "analyzeCastingProposal" or
                    "generateProjectWorkflow" or "generateProjectWorkPlan")
                    headers.Add("X-Agentweaver-Project-Authorization");
                if (!route.ForwardRequestHeaders.IsDefaultOrEmpty)
                    headers.AddRange(route.ForwardRequestHeaders);
                if (RequiresIdempotencyKey(route.OperationId)) headers.Add("Idempotency-Key");

                cors.AddPolicy(PolicyName(route), policy =>
                {
                    policy
                        .WithOrigins(origin)
                        .WithMethods(route.Method)
                        .WithHeaders(headers.ToArray());
                    if (!route.ExposedResponseHeaders.IsDefaultOrEmpty)
                        policy.WithExposedHeaders(route.ExposedResponseHeaders.ToArray());
                });
            }
        });

        return services;
    }

    /// <summary>Lists owner writes whose retries require an idempotency key header.</summary>
    private static bool RequiresIdempotencyKey(string operationId) => operationId is
        "generateProjectWorkflow" or
        "createProjectRun" or
        "cancelProjectRun" or
        "sendProjectRunMessage" or
        "createChiefOfStaffPriority" or
        "createKnowledgeRecord" or
        "updateKnowledgeRecord" or
        "restoreKnowledgeRecord" or
        "approveKnowledgeDecision" or
        "importKnowledgeRecords" or
        "promoteKnowledgeProposal" or
        "rejectKnowledgeProposal";
}
