# Specification: Verify provider access and AgentHost egress

Test provider setup, network approval, and model use with the exact native
command-line executable on an explicitly approved non-production target.
Sign in normally. The existing
[pending-request case](../../scripts/acceptance/api/runtime-byok-provider-readback.mjs)
observes a saved host request before enforcement.

## Acceptance journeys

| Actor and trigger | Required observation |
| --- | --- |
| A platform administrator saves a platform provider and a test key, then approves its requested host. | Read the saved provider revision, host request and effective policy. Select that provider in a test project and complete a turn with priced usage. Disable the provider, revoke the host and read the audit result. |
| A project owner selects an `Available` project provider whose host lacks network approval. | Start a run and observe the denial and no model request to that host. A platform administrator approves the host. After enforcement readback shows that the authorized rules took effect, retry and observe a successful turn with the expected provider. |

Use existing product commands or `agentweaver rest`. Match each run to the
provider revision and host in its request. Read back the effective policy
before marking a pending or accepted policy complete. It must match the
approved rules. Record failures separately from cleanup. Read back the state
of resources the case changes.

The existing `cp-runtime-byok-egress` entry in the
[critical-path fixture](../../tests/fixtures/critical-paths.json) remains
read-only. It covers `listPlatformEgressDestinations` under
`/platform/egress/destinations`. If a separate runner implements these journeys,
map its exercised operations in a separate fixture entry. Record the reason
for an uncovered operation within that entry's route scope in `outOfPath`.
