using Agentweaver.Abstractions;
using Agentweaver.Identity;

namespace Agentweaver.Environment;

internal sealed class EnvironmentRuntimePlacementIdentity
{
    public string? SandboxUid { get; private set; }
    public string? PodUid { get; private set; }
    public SandboxRuntimeHttpsEndpoint? Endpoint { get; private set; }
    public bool Reobserve { get; private set; }
    public bool AllowInitialSandboxStatusObservation { get; init; }

    public void Pin(
        string? sandboxUid,
        string? podUid,
        SandboxRuntimeHttpsEndpoint? endpoint,
        bool reobserve = false)
    {
        Reobserve = reobserve;
        if (reobserve)
        {
            PinUids(sandboxUid, podUid);
            return;
        }
        if (SandboxUid is not null && SandboxUid != sandboxUid ||
            PodUid is not null && PodUid != podUid ||
            Endpoint is not null && Endpoint != endpoint)
            throw new RuntimeAuthorizationException("runtime_start_placement_stale");
        PinUids(sandboxUid, podUid);
        Endpoint ??= endpoint;
    }

    private void PinUids(string? sandboxUid, string? podUid)
    {
        SandboxUid ??= sandboxUid;
        PodUid ??= podUid;
        if (SandboxUid != sandboxUid || PodUid != podUid)
            throw new RuntimeAuthorizationException("runtime_start_placement_stale");
    }
}
