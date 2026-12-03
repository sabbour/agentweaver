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
read-only. The `runtime-byok-provider-readback` case uses
`agentweaver platform egress provider-requests list`, which reads
`listPlatformEgressDestinations` under `/platform/egress/destinations` and
returns projected `requests` with `nextCursor`. The separate
[`runtime-provider-egress-journeys` case](../../scripts/acceptance/api/runtime-provider-egress-journeys.mjs)
exercises the normal provider commands and these Gateway operations:

- provider writes and reads: `createPlatformByokProviderDraft`,
  `readPlatformByokProviderDraft`, `readProjectByokProviderDraft`,
  `setPlatformByokProviderCredential`, `listPlatformByokProviderDrafts`,
  `disablePlatformByokProviderCredential`, and `removePlatformByokProvider`;
- default activation: `activatePlatformByokProviderDraft` and
  `deactivatePlatformByokProviderDraft`;
- Policy and host approval: `listPlatformEgressDestinations`,
  `readPlatformNativeAcsPolicy`, `writePlatformNativeAcsPolicy`, and
  `listPlatformGovernanceDecisions`;
- run evidence: `getAuthorizationContext`, `getRunSelection`, `readDecisions`,
  `dispatchCoordinatorExecution`, `readRuntimeObservationV2`, `readRunStatus`,
  and `readRunUsage`.

The runner's local dry run creates no evidence and sends no request. The project
denial journey depends on the deployed #2659 enforcement contract to return one
owner-backed provider-host denial paired with one complete zero-event native
no-send witness. The two facts must name the same exact attempt and one valid,
nonzero dispatch ID. The runner rejects a missing, invalid, different, or
duplicate dispatch identity. It preserves the owner-decision and complete
zero-send checks.

Runtime history must report `complete: true` after cursor traversal. Incomplete
history does not approve or retry the provider request. The runner still
cleans up the denied disposable run. A successful result records the shared
dispatch ID together with the owner-decision and native-no-send receipt IDs.
Controlled runner tests use synthetic data. They do not add a runtime producer
or count as live evidence.
