# Specification: Manage runtime model providers from the API, Web app, and CLI

**Status:** Proposed.

This specification is for contributors who maintain bring-your-own-key (BYOK)
model-provider management in Agentweaver v1.

## Problem and goals

Use the existing provider store to manage runtime model bindings and integrate provider host requests without mixing credential ownership and network approval.

## Non-goals

Identity Broker owns key storage. Personal keys are outside this design. A
model provider selects a model endpoint; the
[platform egress provider](../architecture/environment-egress.md#platform-egress-provider-and-reconciler)
applies network policy.

## Provider resources in Projects and Config

Follow the [Projects & Config architecture for provider credentials](../architecture/projects-config.md#byok-credential-publication).

### Existing baseline

- The provider and revision store, platform settings, and list, read, create,
  and update routes exist at `/api/v1/platform/byok-providers` and
  `/api/v1/projects/{projectId}/byok-providers`. Activate and deactivate routes
  exist only for the platform provider resource.
- Per-provider immutable revisions and configuration hash. Project `modelSelection` names a `providerId`. At run start, the current `Available` revision and binding go into the immutable run selection.
- Saving a provider requests its host from Environment. Response has the `egress` object.
- Provider stays `Draft` without a rate card or key. Before setting `Available`, Projects & Config verifies the exact immutable rate card and its provenance through an authorized read from Events. A caller-supplied rate-card ID or version cannot establish availability.
- Deploy-time bindings show as "Managed by deployment" (read-only).

### Provider removal contract

On the platform and project provider item routes, `DELETE` requires a nonempty UUID `operationId`, a positive `expectedRevision` with room for one increment, and current authorization, including on replay. Check the current revision for a new operation. Compare the full saved request fingerprint for a replay and reject a mismatch with `409`.

Return `202` with the operation ID and `status: "pending"` while Identity Broker settlement is pending. Return `204` for the same operation after settlement and Projects finalization. While pending, block new run selections and credential writes. Already-accepted runs keep their stored selection and exact pinned credential redemption.

### Acceptance and validation

- Replay the exact pending request with its original operation ID and expected revision. Require `202` with the same operation ID before settlement, and `204` after finalization even though the revision advanced. Verify changed requests or revoked authority cannot replay, and already-accepted runs still redeem the exact pinned credential.
- Tests: authorization matrix, per-provider revisions, resolution to current revision, no key or secret name in responses.
- Changeset.

See [reviewed provider removal](https://github.com/sabbour/agentweaver/issues/2635#issuecomment-7248236602), [active revision and safe refresh](https://github.com/sabbour/agentweaver/issues/2635#issuecomment-7191232126), and [availability wiring](https://github.com/sabbour/agentweaver/issues/2635#issuecomment-7187589695).

## Web model-provider baseline

See the [checked-in Web client reference](../reference/web.md).

- `apps/web/src/v1/PlatformModelProviders.tsx` and
  `apps/web/src/v1/ProjectModelProviderDrafts.tsx` implement provider dialogs,
  status chips, and write-only key entry against the v1 Gateway routes.
- `apps/web/src/v1/DeploymentByokBindings.tsx` shows deployment-managed
  bindings as read-only.
- Project model-provider operations use an Identity Broker token bound to the
  exact project with `projects.admin` and no run. Projects & Config checks
  current project Owner or PlatformAdmin authority for that project on every
  request.

## Native CLI model-provider baseline

### Outcome

Native provider metadata commands and `models byok import-context` and
`models byok import` are available in source. Import creates inactive Drafts,
preserves the original `reference`, and returns stable `providerId` values.

### Existing CLI contracts

Use the generated Draft `providerId` as the stable CLI key. A mutable display name remains display text, not a second stable reference. The Project CLI path uses the project-bound, runless `projects.admin` token and checks current Owner or PlatformAdmin authority on the exact project. Keep the original platform Draft list/show/add/update slice separate from the project token flow and project commands.

- For platform and project `byok set-key`, resolve the published HTTPS operation, target, and authority before reading stdin. Use `--from-stdin`, `--expected-revision`, and `--operation-id`; bind project writes to `--project-id` with runless project credentials. Read one bounded, nonempty key from redirected stdin. Strip one final LF or CRLF and preserve the other bytes. Keep secrets out of output, logs, and CLI evidence. On an uncertain write, report the IDs and use server status and recovery instead of resending the key.

### Egress scope

The [platform egress rollout](./canonical-platform-egress-rollout.md) releases
`Allowlist` on clean targets that explicitly opt in and does not migrate
existing targets. Issues #2638 and #2639 track Web and CLI egress work
separately from the #2714 release acceptance.
