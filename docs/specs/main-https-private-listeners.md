# Specification: Preserve main HTTPS listener alongside private Kestrel listeners

**Status:** Implemented on branch `fix/3204-main-https-listener`; pending review and merge.

This specification covers `Agentweaver.Identity`, `Agentweaver.Environment`, `Agentweaver.Projects.Config`, and `Agentweaver.Orchestrator` in Agentweaver v1.

## Problem and goals

In the installer deployment, Environment, Projects & Config, and Orchestrator receive their main public address from `ASPNETCORE_URLS=https://+:8443` and their default certificate from `Kestrel:Certificates:Default`. When the `--provider-host-request` or `--runtime-policy-read` overlay adds a private mutual-TLS listener (`Kestrel:Endpoints:ProviderHostRequest:Url=https://+:8444` or `Kestrel:Endpoints:RuntimePolicyRead:Url=https://+:8447`) and the loopback Certificate Revocation List (CRL) listener (`ServiceBackendCrl:LoopbackPort=8445`), ASP.NET Core Kestrel overrides `ASPNETCORE_URLS` and stops listening on port `8443`, causing Kubernetes probes and callers on `8443` to fail with connection refused.

The goal is to keep the main HTTPS listener bound on its configured address and port alongside registered private and loopback listeners without modifying rendered Kubernetes manifests, overlays, or Identity Broker (which already configures an explicit main endpoint).

## Non-goals

- Do not change rendered manifests, kustomize overlays, or `deploy/k8s/` settings.
- Do not change Identity Broker listener composition (`Kestrel:Endpoints:Https` is already explicit).
- Do not change existing default TLS behavior, mutual-TLS client-certificate rules, or private/loopback listener ports.
- Do not alter `preferHostingUrls=true`, multi-URL hosting configurations, or non-HTTPS hosting URLs.

## Intended behavior and requirements

1. **Shared fallback helper (`KestrelEndpointComposition.AddHostingUrlFallback`):**
   - Runs before `builder.Build()`, after `ProviderHostRequest`, `PlatformPolicySourceTls`, and `LoopbackCrlEndpoint.AddLoopbackCrl` have registered.
   - Activates only when `ProviderHostRequest` or the loopback CRL listener is registered and would otherwise hide `urls` (`ASPNETCORE_URLS`).
   - Returns without changes when `preferHostingUrls` is `true`, or when any endpoint outside the registered `ProviderHostRequest` listener is present in `Kestrel:Endpoints` (explicit and unrelated endpoints such as `IssueSyncIdentity`, Remote MCP endpoints, or `ProjectsHttps` created by `PlatformPolicySourceTls` take priority and keep their existing paths).
   - Reads the effective `urls` setting. If `BindingAddress.Parse` and URI validation confirm a single valid HTTPS bind URL (including `+` or `*` wildcard authorities with an explicit port, empty path base rejecting `/.`, no query, no fragment, and no userinfo), writes the **original** URL string (without `localhost` normalization) to `Kestrel:Endpoints:MainHttps:Url` without adding another `KestrelEndpointComposition.AddEndpoint` loader callback. Both the default Kestrel loader and the shared `KestrelEndpointComposition` loader pick up `MainHttps`.
   - Leaves custom multi-URL values and non-HTTPS single URLs unchanged.
2. **Service wiring:**
   - `Agentweaver.Environment` passes `["ProviderHostRequest"]` when `providerHostRequestEnabled` is true (otherwise `[]`), plus `hasLoopbackListener: loopbackCrl is not null`.
   - `Agentweaver.Projects.Config` passes `["ProviderHostRequest"]` / `["RuntimePolicyRead"]` when enabled, plus `hasLoopbackListener: loopbackCrl is not null`.
   - `Agentweaver.Orchestrator` registers `LoopbackCrlEndpoint.AddLoopbackCrl(builder)`, calls `KestrelEndpointComposition.AddHostingUrlFallback(builder, knownProviderListenerNames: [], hasLoopbackListener: loopbackCrl is not null)`, and maps `app.MapLoopbackCrl(loopbackCrl)`.

## Contracts and boundaries

- **Main listener:** Binds the original `urls` string (for example `https://+:8443`) using `Kestrel:Certificates:Default` (or `ConfigureHttpsDefaults` when configured) and `ClientCertificateMode.NoCertificate` unless `ConfigureHttpsDefaults` sets otherwise.
- **Private and loopback listeners:** Retain their dedicated ports, server certificates, and `ClientCertificateMode.RequireCertificate` or loopback-only HTTP/1.1 binding on the same shared `KestrelConfigurationLoader` / `KestrelServerOptions`.

## Failure and recovery

- If the single HTTPS hosting URL's port matches any configured `Kestrel:Endpoints` sibling port or `ServiceBackendCrl:LoopbackPort`, startup throws `InvalidOperationException`.
- Existing startup validation in `IssueSyncServiceTransport`, `LoopbackCrlEndpoint`, and `PlatformPolicySourceTls` remains unchanged.

## Acceptance and validation

| Criterion | How to verify | State or evidence |
| --- | --- | --- |
| Installer-shaped wildcard `urls` binds non-loopback `MainHttps` with default cert and no client cert while `ProviderHostRequest` mTLS and `LoopbackCrl` remain active and isolated | `dotnet test tests/Agentweaver.Identity.Tests/Agentweaver.Identity.Tests.csproj --filter KestrelEndpointCompositionTests` | Passed (`InstallerShapedWildcardMainListenerCoexistsWithPrivateMtlsAndLoopbackCrl`, `LoopbackCrlOnlyPromotesMainHttpsWildcardListener`) |
| Explicit `Kestrel:Endpoints` entry takes priority over `urls` | `dotnet test tests/Agentweaver.Identity.Tests/Agentweaver.Identity.Tests.csproj --filter KestrelEndpointCompositionTests` | Passed (`ExplicitMainEndpointTakesPriorityOverHostingUrl`) |
| Same-port conflicts with provider or loopback listener fail startup | `dotnet test tests/Agentweaver.Identity.Tests/Agentweaver.Identity.Tests.csproj --filter KestrelEndpointCompositionTests` | Passed (`RejectsSamePortConflictWithProviderOrLoopbackListener`) |
| Unregistered listeners, `preferHostingUrls=true`, multi-URL, and non-HTTPS URLs are left unchanged | `dotnet test tests/Agentweaver.Identity.Tests/Agentweaver.Identity.Tests.csproj --filter KestrelEndpointCompositionTests` | Passed (`LeavesUnregisteredOrOverriddenHostingUrlsAlone`) |

## Rollout and compatibility

- Fully backward compatible with deployments that already set an explicit `Kestrel:Endpoints:Https` or `PlatformPolicySourceTls` endpoint.
- No manifest or overlay changes are required, preserving exact successor recovery compatibility.
