namespace Agentweaver.AgentRuntime;

internal static class RuntimeDiagnosticFailure
{
    private const string ReasonKey = "Agentweaver.DiagnosticReason";

    public static T MarkCredentialUnavailable<T>(T failure) where T : Exception
    {
        failure.Data[ReasonKey] = "runtime_credential_unavailable";
        return failure;
    }

    public static string? Reason(Exception failure) =>
        failure.Data[ReasonKey] as string;
}
