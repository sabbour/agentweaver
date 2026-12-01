using System.Text.Json;
using System.Text.Json.Serialization;
using System.Collections.Frozen;
using Agentweaver.Abstractions;

namespace Agentweaver.Identity;

/// <summary>Owner admission request binding one runtime action to its registration and input hash.</summary>
public sealed record RuntimeActionRequest(
    int ContractVersion,
    Guid RuntimeInstanceId,
    long RegistrationRevision,
    long ExecutionFence,
    Guid EventId,
    string ActionId,
    string InputHash)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool IsToolInvocation { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool IsNativeToolCallback { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? DispatchId { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? CostTurnId { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public RuntimeActionToolOwnerProjection? ToolOwner { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public RuntimeActionRemoteToolOwnerProjection? RemoteToolOwner { get; init; }
}

/// <summary>Owner-resolved facts for one reviewed Remote MCP invocation.</summary>
public sealed record RuntimeActionRemoteToolOwnerProjection(
    int ContractVersion,
    string AgentId,
    string NodeId,
    string CallId,
    string ArgumentDigest,
    string TurnId,
    string SnapshotId,
    string SnapshotDigest,
    string ConnectionId,
    long ConnectionConfigurationRevision,
    long ConnectionDiscoveryRevision,
    string ConfigurationSha256,
    string CatalogDigest,
    string ToolId,
    string ToolRevision,
    string ToolDigest,
    string TransportProfile,
    string? TransportOptionsSha256 = null,
    string? GatewayDescriptorSha256 = null,
    long? GatewayEnforcementGeneration = null,
    RemoteMcpCatalogScanEvidence? ScanEvidence = null);

/// <summary>Bounded SDK tool facts that the owner evaluates for one native callback.</summary>
public sealed record RuntimeActionToolOwnerProjection(
    int ContractVersion,
    string SdkSessionId,
    string ToolName,
    string CallId,
    string Phase,
    string ArgumentDigest,
    Guid MessageId,
    string TurnId,
    string ActionId,
    bool ReadAccess,
    bool WriteAccess,
    bool ShellAccess,
    string? PermissionKind = null,
    string? InvocationArgumentDigest = null,
    Guid? InvocationEventId = null,
    string? InvocationRequestHash = null);

/// <summary>
/// Model-turn admission request that carries the exact UTF-8 text whose SHA-256 digest is the request input hash.
/// The Orchestrator uses the text only to run the platform Guardrails checks and never stores it.
/// </summary>
public sealed record RuntimeActionContentRequest(RuntimeActionRequest Request, string Content);

/// <summary>Owner policy decision for a specific action request and receipt ID.</summary>
public sealed record RuntimeActionAdmission(
    int ContractVersion,
    RuntimeActionRequest Request,
    string GrantId,
    string GrantRevision,
    Guid PolicyReceiptId,
    PolicyEvaluationOutcome Outcome,
    PolicyEvaluationReasonCode ReasonCode);

/// <summary>Validation and stable action identifiers shared by runtime action admission clients.</summary>
public static class RuntimeActionContract
{
    public const string Purpose = "runtime.execution";
    public const string CoordinatorRootStepId = "coordinator";
    public static readonly FrozenSet<string> ActionIds = new[]
    {
        "model.turn", "tool.read", "tool.write", "exec.shell",
        "exec.read", "exec.write", "exec.stop"
    }.ToFrozenSet(StringComparer.Ordinal);

    /// <summary>Derives the deterministic action event ID used by native A2A model-turn requests.</summary>
    public static Guid CreateA2AActionEventId(Guid messageId)
    {
        if (messageId == Guid.Empty)
            throw new RuntimeAuthorizationException("runtime_action_invalid");
        var material = System.Text.Encoding.UTF8.GetBytes(
            $"agentweaver:a2a:action:{messageId:N}");
        return new Guid(System.Security.Cryptography.SHA256.HashData(material).AsSpan(0, 16));
    }

    public static void Validate(RuntimeActionRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.ContractVersion != 1 || request.RuntimeInstanceId == Guid.Empty ||
            request.RegistrationRevision <= 0 || request.ExecutionFence <= 0 ||
            request.EventId == Guid.Empty || !ActionIds.Contains(request.ActionId) ||
            request.IsToolInvocation && request.ActionId == "model.turn" ||
            request.DispatchId is { } dispatchId &&
                (dispatchId == Guid.Empty || request.ActionId != "model.turn"))
            throw new RuntimeAuthorizationException("runtime_action_invalid");
        if (request.CostTurnId is { } costTurnId &&
            (costTurnId == Guid.Empty || request.ActionId != "model.turn"))
            throw new RuntimeAuthorizationException("runtime_action_invalid");
        RuntimeContractValidation.ValidateHash(request.InputHash);
        if (request.IsNativeToolCallback && request.ToolOwner is null)
            throw new RuntimeAuthorizationException("runtime_action_tool_owner_required");
        if (!request.IsNativeToolCallback && request.ToolOwner is not null)
            throw new RuntimeAuthorizationException("runtime_action_tool_owner_invalid");
        if ((!request.IsToolInvocation || request.ToolOwner is not null) &&
            request.RemoteToolOwner is not null)
            throw new RuntimeAuthorizationException("runtime_action_remote_tool_owner_invalid");
        if (request.ToolOwner is { } owner)
            ValidateToolOwner(request, owner);
        if (request.RemoteToolOwner is { } remote)
            ValidateRemoteToolOwner(remote);
    }

    private static void ValidateToolOwner(
        RuntimeActionRequest request,
        RuntimeActionToolOwnerProjection owner)
    {
        if (owner.ContractVersion != 1 ||
            request.ActionId == "model.turn" ||
            owner.ActionId != request.ActionId ||
            !IsBoundedIdentifier(owner.SdkSessionId) ||
            !IsBoundedIdentifier(owner.ToolName) ||
            !IsBoundedIdentifier(owner.CallId) ||
            !IsBoundedIdentifier(owner.TurnId) ||
            owner.MessageId == Guid.Empty ||
            owner.Phase is not ("invocation" or "permission") ||
            (owner.Phase == "invocation") != request.IsToolInvocation ||
            owner.ReadAccess && owner.ActionId != "tool.read" ||
            owner.WriteAccess && owner.ActionId != "tool.write" ||
            owner.ShellAccess && !owner.ActionId.StartsWith("exec.", StringComparison.Ordinal) ||
            (owner.ReadAccess ? 1 : 0) + (owner.WriteAccess ? 1 : 0) +
                (owner.ShellAccess ? 1 : 0) != 1 ||
            owner.PermissionKind is not null &&
                owner.PermissionKind is not ("read" or "write" or "shell") ||
            owner.Phase == "permission" && owner.PermissionKind is null ||
            owner.Phase == "permission" && owner.InvocationArgumentDigest is null ||
            owner.Phase == "permission" && owner.InvocationEventId is null ||
            owner.Phase == "permission" && owner.InvocationRequestHash is null ||
            owner.Phase == "invocation" &&
                (owner.PermissionKind is not null || owner.InvocationArgumentDigest is not null ||
                 owner.InvocationEventId is not null || owner.InvocationRequestHash is not null) ||
            owner.InvocationEventId == Guid.Empty)
            throw new RuntimeAuthorizationException("runtime_action_tool_owner_invalid");
        RuntimeContractValidation.ValidateHash(owner.ArgumentDigest);
        if (owner.InvocationArgumentDigest is not null)
            RuntimeContractValidation.ValidateHash(owner.InvocationArgumentDigest);
        if (owner.InvocationRequestHash is not null)
            RuntimeContractValidation.ValidateHash(owner.InvocationRequestHash);
    }

    private static bool IsBoundedIdentifier(string? value) =>
        !string.IsNullOrWhiteSpace(value) &&
        value.Length <= 256 &&
        !value.Any(char.IsControl);

    private static void ValidateRemoteToolOwner(RuntimeActionRemoteToolOwnerProjection owner)
    {
        if (owner.ContractVersion != 1 ||
            !IsBoundedIdentifier(owner.AgentId) ||
            !IsBoundedIdentifier(owner.NodeId) ||
            !IsBoundedIdentifier(owner.CallId) ||
            !IsBoundedIdentifier(owner.TurnId) ||
            !IsBoundedIdentifier(owner.SnapshotId) ||
            !IsBoundedIdentifier(owner.ConnectionId) ||
            !IsBoundedIdentifier(owner.ToolId) ||
            !IsBoundedIdentifier(owner.TransportProfile) ||
            owner.ConnectionConfigurationRevision <= 0 ||
            owner.ConnectionDiscoveryRevision <= 0)
            throw new RuntimeAuthorizationException("runtime_action_remote_tool_owner_invalid");
        RuntimeContractValidation.ValidateHash(owner.ArgumentDigest);
        RuntimeContractValidation.ValidateHash(owner.SnapshotDigest);
        RuntimeContractValidation.ValidateHash(owner.ConfigurationSha256);
        RuntimeContractValidation.ValidateHash(owner.CatalogDigest);
        if (!IsBoundedIdentifier(owner.ToolRevision))
            throw new RuntimeAuthorizationException("runtime_action_remote_tool_owner_invalid");
        RuntimeContractValidation.ValidateHash(owner.ToolDigest);
        if (owner.TransportOptionsSha256 is not null)
            RuntimeContractValidation.ValidateHash(owner.TransportOptionsSha256);
        if (owner.GatewayDescriptorSha256 is not null)
            RuntimeContractValidation.ValidateHash(owner.GatewayDescriptorSha256);
        if (owner.GatewayEnforcementGeneration is <= 0)
            throw new RuntimeAuthorizationException("runtime_action_remote_tool_owner_invalid");
        if (owner.ScanEvidence is { } evidence &&
            (evidence.ConfigurationRevision != owner.ConnectionConfigurationRevision ||
             evidence.DiscoveryRevision != owner.ConnectionDiscoveryRevision ||
             evidence.CatalogSha256 != owner.CatalogDigest))
            throw new RuntimeAuthorizationException("runtime_action_remote_tool_owner_invalid");
    }

    public static RemoteMcpCatalogScanEvidence RequireRemoteToolOwnerT3(
        RuntimeActionRemoteToolOwnerProjection owner)
    {
        ArgumentNullException.ThrowIfNull(owner);
        ValidateRemoteToolOwner(owner);
        if (owner.TransportOptionsSha256 is null ||
            owner.GatewayDescriptorSha256 is null ||
            owner.GatewayEnforcementGeneration is not > 0 ||
            owner.ScanEvidence is null)
            throw new RuntimeAuthorizationException("runtime_action_remote_tool_owner_invalid");
        return owner.ScanEvidence;
    }

    /// <summary>Requires an owner dispatch ID for bounded or hard-credit-limited native model turns.</summary>
    public static void RequireNativeDispatchAdmission(RuntimeBinding binding, RuntimeActionRequest request)
    {
        ArgumentNullException.ThrowIfNull(binding);
        ArgumentNullException.ThrowIfNull(request);
        if (request.ActionId == "model.turn" &&
            (binding.MaxModelTurns is not null ||
             binding.ModelSourceMode == ModelSourceMode.HostedCopilot &&
                 binding.CopilotHardCreditLimit is > 0) &&
            request.DispatchId is null)
            throw new RuntimeAuthorizationException("runtime_model_turn_admission_required");
    }

    public static string RequireActionStepId(RuntimeBinding binding)
    {
        ArgumentNullException.ThrowIfNull(binding);
        if (binding.WorkflowStepId is { Length: > 0 } step)
            return step;
        if (binding.AgentId == CoordinatorRootStepId)
            // The accepted coordinator root has no workflow step, so use its reserved policy identity.
            return CoordinatorRootStepId;
        throw new RuntimeAuthorizationException("runtime_action_binding_invalid");
    }

    public static void RequireInvocationCapacity(int? limit, long reserved, string exhaustedCode)
    {
        if (reserved < 0 || limit is < 1)
            throw new RuntimeAuthorizationException("runtime_numeric_limit_invalid");
        if (limit is { } maximum && reserved >= maximum)
            throw new RuntimeAuthorizationException(exhaustedCode);
    }

    /// <summary>Largest UTF-8 content, in bytes, that a model-turn content request can carry.</summary>
    public const int MaximumContentBytes = 262_144;

    /// <summary>Requires a valid model-turn request whose input hash is the SHA-256 digest of the UTF-8 content.</summary>
    public static byte[] ValidateContent(RuntimeActionContentRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        Validate(request.Request);
        // Only model turns carry content, and empty content has nothing to check.
        if (request.Request.ActionId != "model.turn" || string.IsNullOrEmpty(request.Content))
            throw new RuntimeAuthorizationException("runtime_action_invalid");
        // Strict encoding rejects lone surrogates instead of replacing them, which would change the bytes.
        byte[] content;
        try
        {
            content = new System.Text.UTF8Encoding(false, true).GetBytes(request.Content);
        }
        catch (System.Text.EncoderFallbackException)
        {
            throw new RuntimeAuthorizationException("runtime_action_invalid");
        }
        // Compare the content digest with the request's input hash. This proves the checked text is the same
        // text the runtime will send to the model, so a caller can't get clean text checked and run other input.
        if (content.Length > MaximumContentBytes ||
            RuntimeContractValidation.Hash(content) != request.Request.InputHash)
            throw new RuntimeAuthorizationException("runtime_action_invalid");
        return content;
    }

    public static string Hash(RuntimeActionRequest request)
    {
        Validate(request);
        return RuntimeContractValidation.Hash(JsonSerializer.SerializeToUtf8Bytes(request));
    }
}
