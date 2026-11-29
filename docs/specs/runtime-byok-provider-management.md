# Specification: Manage runtime model providers from the API, Web app, and CLI

**Status:** Proposed.

This specification is for contributors who maintain bring-your-own-key (BYOK) provider management in Agentweaver v1.

## Problem and goals

Use the existing provider store to manage runtime model bindings and integrate provider host requests without mixing credential ownership and network approval.

## Non-goals

Identity Broker owns key storage. Personal keys are outside this design. See [platform egress rollout](./canonical-platform-egress-rollout.md) for provider authority and deployment.

## Provider resources in Projects and Config

Follow the [Projects & Config architecture for provider credentials](../architecture/projects-config.md#byok-credential-publication).

### Intended behavior and requirements

- Keep the existing provider and revision store and platform settings.
- Use `/api/v1/platform/byok-providers` and `/api/v1/projects/{projectId}/byok-providers`. Keep the v0.x shapes from `docs/reference/web-ui-parity.md` for list, read, create, update, activate, and deactivate. Use the separate removal contract below for delete.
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

## Web provider and egress controls

See the [checked-in web UI parity reference](../reference/web-ui-parity.md).

### Intended behavior and requirements

- Reuse `apps/web/src/pages/PlatformSettingsPage.tsx` dialogs and `apps/web/src/components/ProjectModelProviderSettings.tsx`. Point the client at `/api/v1/platform/byok-providers` and the project routes.
- Status chips and write-only key entry have shipped. Inline host approval remains open.
- New Network egress section: mode, allowlist, requests, blocked attempts (Allow, Dismiss), provider status, audit.
- Run view: blocked host with "Allow and retry" for platform admins.
- Update `docs/reference/web-ui-parity.md`.

A Draft operation for one project requires an Identity Broker token bound to the exact project with `projects.admin`. Require current project Owner or PlatformAdmin authority with access to that exact project. The token needs no run. See the [project token decision](https://github.com/sabbour/agentweaver/issues/2638#issuecomment-6967294006).

### Acceptance
- Web tests for dialogs, inline approval, chips, egress section, role-based visibility.
- Changeset.

## Native CLI provider and egress commands

### Outcome

Finish the native CLI for BYOK (bring your own key) credentials and platform egress under the [egress provider architecture](https://github.com/sabbour/agentweaver/blob/v1/docs/architecture/environment-egress.md#platform-egress-provider-and-reconciler). Native provider metadata commands and `models byok import-context` and `models byok import` are available in source. Import creates inactive Drafts, preserves the original `reference`, and returns stable `providerId` values. The Projects & Config section owns activation and removal of deployment bindings.

### Contracts and boundaries

Use the generated Draft `providerId` as the stable CLI key. A mutable display name remains display text, not a second stable reference. The Project CLI path uses the project-bound, runless `projects.admin` token and checks current Owner or PlatformAdmin authority on the exact project. Keep the original platform Draft list/show/add/update slice separate from the project token flow and project commands.

- For platform and project `byok set-key`, resolve the published HTTPS operation, target, and authority before reading stdin. Use `--from-stdin`, `--expected-revision`, and `--operation-id`; bind project writes to `--project-id` with runless project credentials. Read one bounded, nonempty key from redirected stdin. Strip one final LF or CRLF and preserve the other bytes. Keep secrets out of output, logs, and CLI evidence. On an uncertain write, report the IDs and use server status and recovery instead of resending the key.
- `platform egress` commands edit the canonical Policy at its expected revision. Keep operational records separate and distinguish pending, `Accepted`, `Enforced`, failed, and unavailable states.
- For platform `byok add --approve-egress`, save the Draft, then request approval for its saved revision and host using a separate replay ID. Keep the Draft and report the next step when approval stalls or fails. Project owners cannot self-approve.

### Acceptance and validation

Cover scoped stdin and redaction, lost responses, stale authority and revisions, canonical egress replay, and inline approval recovery. Update the CLI and BYOK guides and add the provider-management guide and changeset.

### Rollout dependencies

Scoped key input and recovery have shipped; see the [CLI credential guide](https://github.com/sabbour/agentweaver/blob/v1/docs/guide/cli.md#L843-L850). Egress editing and inline approval still need canonical admission, owner operations, and the applicable provider and install checks (#2655, #2659).
