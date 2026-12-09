# Specification: Log safe denial codes for AgentHost configure HTTP 403

**Status:** Proposed.

For Agentweaver 1.x maintainers. This specification defines structured warning
logging on AgentHost when `POST /runtime/v1/configure` returns HTTP 403.

## Problem and goals

`POST /runtime/v1/configure` delivers a bootstrap credential to a new AgentHost
Pod. When AgentHost rejects that request with HTTP 403, the response body
contains `{"code":"<reason>"}`, but AgentHost writes no log entry. Environment
maps every AgentHost HTTP 401 and HTTP 403 response to `runtime_owner_denied`
before returning HTTP 403 to Identity Broker.

This change logs one best-effort warning on AgentHost with an allowlisted
reason code and the Host trace ID when an authenticated `POST /runtime/v1/configure`
request returns HTTP 403. Scope: Host endpoint logging only; authorization checks,
lifetimes, retries, HTTP responses, Environment, and transport code stay unchanged.

## Current and intended behavior

- **Current baseline:** `MapRuntimeAgentHost` in
  `packages/Agentweaver.AgentRuntime/RuntimeAgentHostEndpoints.cs` maps
  `POST /runtime/v1/configure` without denial logging and maps
  `POST /runtime/v1/configure/activate` with `logActivationDenial: true`.
  `SafeActivationDenialCodes` filters activation denial codes to an 88-entry
  allowlist or `runtime_owner_denied`.
- **Configure denial logging:** Log one `LogLevel.Warning` entry with a `null`
  exception, category `RuntimeAgentHostEndpoints`, and message
  `AgentHost configure denied: reason {ReasonCode}, trace {TraceId}.` when
  `POST /runtime/v1/configure` maps `RuntimeAuthorizationException` to HTTP 403.
  Log only the allowlisted `ReasonCode` and `context.TraceIdentifier`. Do not
  log raw unknown codes, bearer tokens, request bodies, exception messages,
  certificates, or caller identities.
- **Best-effort logging:** Catch logger failures when writing the configure
  warning so a failing logger never replaces the HTTP 403 JSON response or
  `Cache-Control: no-store` header.
- **Boundary:** Write no configure warning for HTTP 401, 400, 503, 404, or 200.
  Keep existing activation denial and `RuntimeStartupException` logging unchanged.
- **Configure allowlist:** Keep `SafeActivationDenialCodes` unchanged and add a
  configure-only extension set with these 10 codes:
  `runtime_checkpoint_recovery_unavailable`, `runtime_delivery_binding_invalid`,
  `runtime_delivery_conflict`, `runtime_owner_binding_changed`,
  `runtime_owner_cache_contract_invalid`, `runtime_owner_redirect_rejected`,
  `runtime_pending_delivery_invalid`, `runtime_receiver_unavailable`,
  `runtime_registration_invalid`, and `runtime_registration_mismatch`. Codes
  absent from both `SafeActivationDenialCodes` and `SafeConfigureDenialCodes`
  log as `runtime_owner_denied`.

## Verification and rollout

- **Tests:** Verify in `tests/Agentweaver.Identity.Broker.Tests/RuntimeAgentHostTests.cs`
  against the actual HTTP endpoint: allowlisted `runtime_registration_mismatch`
  403 with matching configure trace ID; unknown canary failure falling back to
  `runtime_owner_denied` without leaking the canary or exception; `runtime_owner_unavailable`
  503 without a warning; `ThrowingWarningLoggerProvider` preserving the 403 JSON
  and `no-store` header; zero warnings on 401, 400, and 200; and unchanged
  activation logging.
- **Docs and release:** Update `docs/guide/troubleshooting.md`, register this
  spec in `docs/docs-source-map.json`, and add one patch changeset for
  `Agentweaver.AgentRuntime` and `Agentweaver.AgentHost`. Run `dotnet test`
  (`Release`, `RuntimeAgentHostTests`), `dotnet build`, `docs:build`,
  `docs:check-links`, `docs:check-drift`, diagram checks, and `release:validate`.
