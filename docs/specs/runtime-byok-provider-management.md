# Specification: Manage runtime model providers from the API, Web app, and CLI

This specification defines runtime bring-your-own-key (BYOK) model-provider
management in Agentweaver v1, including provider removal and the contracts
used by the Web app and command line.

## Problem and goals

Use the existing provider store to manage which providers and models a run
can use. Request network access to provider hosts separately. Keep credentials
and network approval under separate owners.

## Non-goals

Identity Broker owns key storage. Personal keys are outside this design. A
model provider selects a model endpoint; the
[platform egress provider](../architecture/environment-egress.md#platform-egress-provider-and-reconciler)
applies network policy.

## Provider resources in Projects and Config

Follow the [Projects & Config architecture for provider credentials](../architecture/projects-config.md#byok-credential-publication).

### Provider resource contract

- Use the provider and revision store and platform settings. List, read, create,
  and update providers at `/api/v1/platform/byok-providers` and
  `/api/v1/projects/{projectId}/byok-providers`. Activate and deactivate routes
  apply to the platform provider resource only.
- Keep immutable revisions and a configuration hash for each provider. Project
  `modelSelection` names a `providerId`. At run start, save the current
  `Available` revision and binding in the immutable run selection.
- When a user saves a provider, request its host from Environment. Return the
  `egress` object in the response.
- Keep the provider in `Draft` without a rate card or key. Before setting it
  to `Available`, Projects & Config must read the exact immutable rate card
  from Events with current authority and verify its provenance. Do not trust
  a rate-card ID or version from the caller alone.
- Deploy-time bindings show as "Managed by deployment" (read-only).

### Current activation and next-run selection

A platform administrator activates an exact `Available` platform provider
revision. Activation checks both the platform settings revision and the
provider revision. It writes a new settings revision with that provider as
the platform-wide fallback and updates the task defaults managed by the
switch. It preserves independent model overrides. Deactivation checks the
settings revision, clears the platform-wide provider selection and restores
the shipped hosted Copilot choices for the managed task defaults.

An explicit project-wide selection takes precedence for a new run.
Otherwise, resolution starts with the platform fallback and applies task,
role, and agent defaults, then the project overrides in the same order.
The run keeps the accepted selection after activation or deactivation.

### Proposed provider removal contract

An authorized administrator can remove a provider at its current revision.
Remove it from new selections and reject new credential writes when removal
takes effect. After a lost response, let the caller determine whether the
original removal took effect without removing another revision. Check
current authority and reject a stale revision.

A run accepted before removal keeps its model selection and uses its pinned
credential until it finishes. Removing the active platform default
automatically restores the hosted Copilot default for new runs that inherit
the platform default.

### Failure, recovery, and acceptance

- Save a provider. Verify that Projects & Config requests its host from
  Environment and returns `egress` in the response.
- Remove a provider and verify a new run cannot select it and a key
  write is rejected. Replay after a lost response and verify one removal.
  Repeat with a stale revision, a changed request and revoked authority.
- Accept a run that uses the active platform provider. Remove that provider
  before the run finishes. Verify that a model turn sent after removal
  uses the original pinned credential and that the run completes. Start
  a new run that inherits the platform default and verify that it uses
  hosted Copilot without a separate deactivation.
- Verify run start pins the current available revision and responses reveal
  neither the key nor its secret name.
- Activate an available revision. Verify the next run that inherits the
  platform fallback uses it, an explicitly configured project keeps its
  selection, and an accepted run keeps its pin. Deactivate and verify that
  the next inheriting run uses the hosted fallback. A stale revision must
  leave the current defaults unchanged.

<a id="web-model-provider-baseline"></a>

## Web model-provider controls

See the [checked-in Web client reference](../reference/web.md).

- `apps/web/src/v1/PlatformModelProviders.tsx` and
  `apps/web/src/v1/ProjectModelProviderDrafts.tsx` implement provider dialogs,
  status labels, and write-only key entry through the v1 Gateway routes.
- `apps/web/src/v1/DeploymentByokBindings.tsx` shows deployment-managed
  bindings as read-only.
- Project model-provider operations use an Identity Broker token bound to the
  exact project with `projects.admin` and no run. Projects & Config checks
  current project Owner or PlatformAdmin authority for that project on every
  request.

Reuse the platform provider queue and its existing **Open Policies** link.
On the Policies page, let a platform administrator read a pending provider
host request and approve it using the canonical Policy operation. Show
the requested host and port, the result, and whether the change is effective.
Keep a pending or failed request visible so the administrator can recover
without entering the provider key again.

The checked-in Web client prepares the exact request on the current Platform
Policy head, then requires a separate action to continue that saved
preparation. It keeps the complete request and stable retry keys in tab
session storage. Page load, refresh, reauthentication, and restoration never
resume a write. If the tab loses its attempt, the administrator can start a
new independently keyed preparation without changing the older attempt.
An uncertain transport result retries the exact saved request. A stale or
unauthorized result performs no Policy retry.

The Web client shows `Pending` only for a delivery or approval that the owner reports as
pending. It shows `Received by Environment` for a delivered request,
`Failed` for a failed host-request delivery, and `Status unavailable` when
the owner does not return exact status evidence. The delivered receipt and
queue show `Approval status unavailable` instead of an approval result.
The client does not show `Accepted` or `Enforced` from a provider save, a
queue entry, or a Policy draft.

The canonical Platform Policy writer (`PUT /api/policies/platform/`, published in Gateway OpenAPI as `PlatformNativeAcsPolicyWriteRequest`) accepts an
optional `providerHostRequest` binding (`requestId`, `providerId`,
`providerRevision`, `host`, `port`) and optional `preparationId`, while Project Policy (`NativeAcsPolicyWriteRequest`) rejects both. Preparing stores a `Pending` preparation after
verifying current platform administrator authority, an existing Platform Policy
network baseline, the delivered provider host request, the current provider
revision, the expected Policy revision, and preserved other Policy rules. Exact
authorized retries return the original preparation receipt after checking current
authority and the operation digest. Continuing a saved preparation with its `preparationId` and a separate, stable `idempotencyKey` returns the `NativeAcsPolicyWriteReceipt` after a guarded commit.

Authorized provider reads (`GET /api/v1/platform/byok-providers`, `GET /api/v1/projects/{projectId}/byok-providers`) and platform queue reads (`GET /api/v1/platform/egress/destinations`) read approval status for the exact saved `requestId` from saved preparations (`pending`) and matching committed Policy revisions (`accepted`), keeping recorded delivery failures (`deliveryStatus: "failed"`) separate and reporting `approvalStatus: "unavailable"` when the owner cannot read approval evidence. A later `Pending` preparation for the same `requestId` does not hide an earlier `Accepted` commit or supply its evidence. Project reads include `requestId` and `approvalStatus` and omit `preparationId` and `policyRevision`. Platform administrators can read back exact attempt and commit records by `requestId` and `preparationId` through `GET /api/v1/policies/platform/decisions`. Target-receipt enforcement (`enforced`) remains under #2659.

**Acceptance:** A project owner can see their request and cannot approve
platform access. An administrator approves the exact request. A stale
approval leaves Policy unchanged. The page shows an accepted request as
accepted, not enforced.

<a id="native-cli-model-provider-baseline"></a>

## Native CLI model-provider commands

### Outcome

Use the native provider metadata commands, `models byok import-context`,
and `models byok import`. Import creates inactive Drafts,
preserves the original `reference`, and returns stable `providerId` values.

### Existing CLI contracts

Use the generated Draft `providerId` as the stable CLI key. A mutable display
name serves as display text. Project CLI commands use a `projects.admin` token
bound to the project, with no run. Check current Owner or PlatformAdmin
authority on that project. Keep Platform Draft list, show, add, and update
separate from Project commands and their tokens.

- For platform and project `byok set-key`, resolve the published HTTPS operation, target, and authority before reading stdin. Use `--from-stdin`, `--expected-revision`, and `--operation-id`; bind project writes to `--project-id` with runless project credentials. Read one bounded, nonempty key from redirected stdin. Strip one final LF or CRLF and preserve the other bytes. Keep secrets out of output, logs, and CLI evidence. On an uncertain write, report the IDs and use server status and recovery instead of resending the key.

### Egress scope

`agentweaver platform egress provider-requests list` reads pending requests and
their owner approval state. The administrator `approve` command uses the
canonical Policy write operation at the expected revision. It binds approval to
the saved request, provider revision, host, and port. Provider save and approval
remain distinct operations so a failed approval does not lose the saved
provider.

Report the owner result: pending, accepted, enforced, failed or unavailable.
For an uncertain write, read back its result; replay through the owner
contract without widening the request. The CLI must not substitute a local
allowlist or grant platform access to a project owner.

**Acceptance:** List a pending request, approve it as a platform
administrator, then read the enforcement result. Repeat with revoked
authority, the wrong host and a stale Policy revision. Confirm no Policy
change and no secret in output for these failures. A lost approval response
must resolve to the original result, not a second Policy change.
