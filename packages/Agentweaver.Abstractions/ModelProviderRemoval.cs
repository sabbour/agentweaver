using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Agentweaver.Abstractions;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record RemoveModelProviderRequest(Guid OperationId, long ExpectedRevision)
{
    [JsonIgnore]
    public bool IsValid =>
        OperationId != Guid.Empty && ExpectedRevision is > 0 and < long.MaxValue;
}

public sealed record ModelProviderRemovalResponse(Guid OperationId, string Status);

public enum ModelProviderRemovalState
{
    Pending,
    Completed,
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ModelProviderRemovalIntent(
    Guid OperationId,
    ModelProviderBindingScope Scope,
    string? ProjectId,
    string ProviderId,
    long ExpectedRevision,
    string TenantId,
    string Issuer,
    string ActorId,
    string ConfigurationHash,
    Guid? CredentialSlotId,
    string IntentFingerprint)
{
    [JsonIgnore]
    public bool IsValid =>
        OperationId != Guid.Empty &&
        ExpectedRevision is > 0 and < long.MaxValue &&
        Enum.IsDefined(Scope) &&
        (Scope == ModelProviderBindingScope.Platform
            ? ProjectId is null
            : ProjectId is { Length: > 0 and <= 32 }) &&
        ProviderId is { Length: > 0 and <= 128 } &&
        TenantId is { Length: > 0 and <= 256 } &&
        Issuer is { Length: > 0 and <= 2048 } &&
        ActorId is { Length: > 0 and <= 256 } &&
        ConfigurationHash is { Length: 64 } &&
        IntentFingerprint is { Length: 64 };
}

public enum ModelProviderRemovalReceiptOutcome
{
    SlotDisabled,
    NoSlot,
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ModelProviderRemovalReceipt(
    Guid OperationId,
    ModelProviderBindingScope Scope,
    string? ProjectId,
    string ProviderId,
    long ExpectedRevision,
    string IntentFingerprint,
    string TenantId,
    ModelProviderRemovalReceiptOutcome Outcome,
    Guid? CredentialSlotId,
    long? CredentialRevision)
{
    [JsonIgnore]
    public bool IsValid =>
        OperationId != Guid.Empty &&
        Enum.IsDefined(Scope) &&
        (Scope == ModelProviderBindingScope.Platform
            ? ProjectId is null
            : ProjectId is { Length: > 0 and <= 32 }) &&
        ProviderId is { Length: > 0 and <= 128 } &&
        ExpectedRevision is > 0 and < long.MaxValue &&
        IntentFingerprint is { Length: 64 } &&
        TenantId is { Length: > 0 and <= 256 } &&
        Enum.IsDefined(Outcome) &&
        (Outcome switch
        {
            ModelProviderRemovalReceiptOutcome.NoSlot =>
                CredentialSlotId is null && CredentialRevision is null,
            ModelProviderRemovalReceiptOutcome.SlotDisabled =>
                CredentialSlotId is not null && CredentialSlotId != Guid.Empty &&
                CredentialRevision is > 0,
            _ => false,
        });
}

public sealed record ModelProviderRemovalPage(
    IReadOnlyList<ModelProviderRemovalIntent> Removals,
    Guid? NextAfterOperationId);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record DrainModelProviderRemovalCredentialClaimRequest(
    Guid RemovalOperationId,
    string RemovalIntentFingerprint,
    Guid CredentialOperationId,
    ModelProviderBindingScope Scope,
    string? ProjectId,
    string ProviderId,
    string Issuer,
    string ActorId,
    string? TenantId,
    Guid CredentialSlotId,
    long ExpectedCredentialRevision,
    long? ExpectedProviderRevision,
    Guid? PreflightId,
    string? PreflightMode,
    string RemovalTenantId);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record LegacyDisableClaimCheckRequest(
    ModelProviderBindingScope Scope,
    string? ProjectId,
    string ProviderId)
{
    [JsonIgnore]
    public bool IsValid =>
        Enum.IsDefined(Scope) &&
        (Scope == ModelProviderBindingScope.Platform
            ? ProjectId is null
            : ProjectId is { Length: > 0 and <= 32 }) &&
        ProviderId is { Length: > 0 and <= 128 };
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record LegacyDisableClaimCheckResponse(
    [property: JsonRequired] bool HasUnresolvedLegacyDisableClaim);

public static class ModelProviderRemovalFingerprint
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);

    public static string Create(object value)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(value, Options);
        return Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    }
}
