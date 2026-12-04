namespace Agentweaver.Providers.Sandbox.AgentSandbox;

internal sealed record AgentSandboxStartupObservation(
    Agentweaver.Abstractions.SandboxObservation Observation,
    string? SandboxUid,
    string? PodUid,
    bool Reobserve);
