# Specification: Canonical ACS Policy API source slice

**Status:** The original Platform source slice and later source increments are in `v1`. The remaining design and rollout decisions are open.

**Target:** v1.1.0, issue [#2655](https://github.com/sabbour/agentweaver/issues/2655).

## Problem and goals

Projects & Config owns the complete native Agent Control Specification (ACS)
artifact and its immutable revisions. Use that canonical source for later
Policy consumers, including egress. Do not add a second writable egress policy.

The original Platform API delivers a bounded read, validation, and
compare-and-swap (CAS) write. CAS requires the expected revision to match the
current head. Storing an artifact leaves runtime activation separate.

The resource boundary follows the owner decision: one artifact and one head per
scope; each artifact contains every policy domain. Scope and domain selection
remain server-owned. [Consumer rules](#overall-policy-requirements-beyond-the-original-source-slice) govern evaluation and rollout.

## Non-goals

- The original Platform slice excluded Project routes, list, history,
  exact-revision reads, preview, rollback, CLI, UI, and runtime activation.
  The baseline below identifies later increments separately.
- Keep budget, cost, quota, and numeric limits on their existing independent
  platform, project, and run settings and API/CLI/UI surfaces. Exclude these
  semantics from ACS documents, projections, context, decision payloads, and
  migration. Reject unsupported fields, modules, and fact access, including
  stock budget helpers, counters, cap tiers, and disguised budget semantics;
  a keyword filter is insufficient. Independent budget guards still stop
  dispatch after Policy allows it. Agent Governance Toolkit (AGT) budget
  compatibility is not a release gate.
- This specification grants no live acceptance, package or image publication,
  or deployment authority. The [migration and recovery design](#migration-and-recovery-open)
  remains unresolved; the original slice leaves the v4 path and data unchanged.

## Source-backed baseline

- PR #2721 added `NativeAcsArtifact`, the native artifact validator and
  evaluator in `packages/Agentweaver.Policy.Acs`. The validator checks the
  complete artifact and its content hash. It limits the manifest to 65,536
  bytes, the artifact to 1,048,576 bytes, files to 64 at 262,144 bytes each,
  diagnostics to 32, nesting to 64 levels, and OPA parse work to 5,000 ms.
  It requires an absolute OPA path.
- The pinned upstream `AgentControlSpecification` validator runs a second OPA
  validation pass with a 10-second total timeout
  ([source at the pinned commit](https://github.com/microsoft/agent-governance-toolkit/blob/48f04e5ad1efd4f2e5692d4b67def2e0f99a6870/policy-engine/core/src/artifact_validation.rs)).
- PR #2740 added immutable artifact revisions, a current head, actor-scoped
  idempotency, append-only audit and outbox records, and a serializable CAS
  write in `NativeAcsPolicyStore`. The store rechecks current authority and
  membership/role revisions before commit. The current schema enforces one
  head per scope.
- Platform and Project APIs serve persisted heads, history, and exact
  revisions. Project listing filters for visible Projects with saved heads.
  Validation uses the shared native validator. The guarded first Project write
  creates Skills-only revision 1 from a pinned, approved baseline; it cannot
  edit the Platform egress baseline. See the [Project read design](./canonical-acs-project-policy-read-slice.md).
- `ProjectConfigEndpoints` maps owner routes. `GatewayRouteCatalog` maps
  public v1 routes and sets request and response limits. The Gateway does not
  infer policy scope from request data.
- The shared Projects HTTPS listener serves the complete Platform artifact
  on a private read-only route with a pinned Environment workload identity
  and overlapping pins on rotation. It grants no Project reads or writes.
  The standard .NET certificate revocation list (CRL) cache can accept a
  revoked certificate until the cached list expires at the issuer's
  `nextUpdate`. Deny when valid revocation status is unavailable. Activation
  requires access to the issuer's revocation endpoints. See the
  [Environment read boundary](../architecture/projects-config.md#environment-policy-source-read).
- The [shared native profile and final-image probes](#package-and-exact-image-verification-gate)
  are in source. Asset verification and stored Policy alone leave consumer
  activation, v4 migration, and live acceptance separate.
- The v0.x `/api/sandbox-policy` GET/PUT pair is only a route-shape precedent.
  It reads and updates repository settings through a different store. It does
  not provide v1 authorization, immutable revisions, CAS, native validation,
  or a policy migration path.
- `ProjectsConfigService.EnsurePlatformAdminAsync` currently requires
  `projects.admin` for both platform-default reads and writes. The binding
  #2653 matrix requires that scope for writes. Do not copy the stricter helper
  for Policy reads.

Binding decisions: the [#2653 design and owner answers](https://github.com/sabbour/agentweaver/issues/2653#issuecomment-6756973283)
and the [#2655 resource-boundary clarification](https://github.com/sabbour/agentweaver/issues/2655#issuecomment-6865210000).

## Original Platform API contract

### Resource and routes

The original Platform slice exposes these routes:

| Public route | Owner route | Behavior |
| --- | --- | --- |
| `GET /api/v1/policies/platform` | `GET /api/policies/platform` | Read the current artifact and revision metadata. |
| `POST /api/v1/policies/platform/validate` | `POST /api/policies/platform/validate` | Validate a supplied artifact without reading or writing policy state. |
| `PUT /api/v1/policies/platform` | `PUT /api/policies/platform` | Validate and append a complete artifact at the expected revision. |

Later source increments add `GET` on `/decisions`, `/revisions`, and
`/revisions/{revision}` under the Platform resource. Under
`/api/v1/policies/projects`, `GET` lists visible heads. A Project resource
at `/{projectId}` supports `GET`, guarded `PUT`, `GET` on `/decisions`,
`/revisions`, and `/revisions/{revision}`, and `POST` on `/validate`,
`/baseline-approvals`, and `/baseline-approvals/{baselineId}/revoke`.

The route selects the Platform scope. The service sets scope ID `default`. It
finds the one existing head for that scope and keeps its `PolicyId`. An older
database can have a head with a different ID; the API keeps that ID. Only an
empty scope gets the server-owned ID `canonical`. The request cannot supply a
scope, policy ID, domain, or policy kind. The artifact contains all domains. A
later egress edit must use this same artifact and head.

`GET` returns the exact manifest bytes, all relative file bytes, the content
hash, and the current revision. It returns `404` when no head exists. It checks
the reconstructed artifact hash before returning bytes. All responses use
`Cache-Control: no-store`; the Gateway response limit is 5 MiB. The Gateway
forwards the optional `X-Agentweaver-Tenant` selector and exposes the
`Cache-Control` response header.

`PUT` accepts a complete artifact, nullable `expectedRevision` (`null` only
when creating the first head), an idempotency key, a reason, and a correlation
ID in a strict JSON body. Reject unknown fields and do not accept a partial
patch. The server processes a write in this order:

1. Check the request shape and resolve the caller.
2. Check write authority.
3. Look for a saved receipt for the same caller, key, and request. If one
   exists, check current authority and return the receipt with
   `replayed: true`. This step does not validate the artifact again, so a lost
   response can be recovered while the validator is unavailable.
4. If the `NativeAcsPolicy:HeadWritesEnabled` setting is not `true`, return
   `503` `native_acs_policy_writes_unavailable`. The default is `false`.
5. Apply the per-caller limit and validate the artifact.
6. Call the existing CAS writer.

A request that stops before step 6 writes no revision, receipt, audit, or
outbox row. A successful write commits those records in the same transaction.

A unique database constraint on `(scope_type, scope_id)` enforces one policy head.
Project IDs are globally unique, so this key does not need a tenant column.
The uniqueness migration locks the head table and checks
for scopes with more than one head. If it finds one, it stops with an error
that names each affected scope and its policy IDs. It does not show policy
content. It does not merge, select, delete, or renumber any row. The migration
runs in one transaction, so a stopped migration changes no record and is not
recorded as applied. Recovery requires a separate reviewed plan.

### Authorization

Apply one current role, scope, kind, and operation matrix to all Policy
surfaces, including CLI, UI, raw artifacts, modules, reports, exports, history,
aggregates, and any future preview or rollback. Use the existing PlatformAdmin,
TenantAdmin, Owner, Contributor, Viewer, and Orchestrator roles. Resolve current
Projects authority and resource permissions. PlatformAdmin alone grants no
Project access; Owner alone grants no run-Orchestrator rights. Contributor and
Viewer access is limited to authorized reads. Use the existing OAuth scope,
purpose, audience, and binding checks. Recheck authority and membership/role
revisions at commit.
Client choices never replace server enforcement. Management recovery authority
stays independent of editable Policy.

- Platform reads and validation require the current unbound PlatformAdmin
  grant and `api.read`. Use a current-role check, not the existing platform
  defaults helper, so reads do not gain a `projects.admin` requirement.
- Platform writes also require `projects.admin` and
  `WritePlatformRuntimeDefaults`.
- Resolve the caller through `ProjectAuthorizationOwner`. Do not trust role,
  scope, or policy identity values from the body.
- Preserve the store's current-authority, membership-revision,
  role-revision, idempotency, audit, and outbox checks.
- Require the public API audience and no purpose, project, or run binding.
- Accept `X-Agentweaver-Tenant` only as a selector for the caller's active
  membership. The Gateway forwards it, and Projects & Config checks it against
  the membership and any signed tenant assertion. This header does not select
  the Platform Policy scope. Reject conflicting tenant assertions and multiple
  tenant selector headers. Do not expose these routes to MCP.

### Validation and bounds

Validation and writes share `NativeAcsArtifactValidator`. Its result separates
a nullable, machine-readable dependency failure from policy diagnostics.
Report a dependency failure when OPA is missing or unusable, its process cannot start, crashes, or
times out, OPA fails without a structured Rego parse error, or native
validation throws. Report
invalid Rego only when OPA exits with code 1 and its error output contains
only `rego_parse_error` items. Return diagnostics without source excerpts.

Projects & Config registers the validator only when `ACS_OPA_PATH` is an
absolute path. If the setting is missing, the service starts and its other
functions continue. The validation and write routes then return `503` with
dependency `opa`.

The artifact limit is 1,048,576 bytes. Set the owner and Gateway JSON body
limits and the Gateway response limit to 5 MiB. This allows for the
`ImmutableArray<byte>` JSON representation and bounded metadata. Return `413`
for requests over the limit. Keep the validator's 32-diagnostic and 5,000 ms
OPA parse bounds.

Limit validation and write requests to six per authenticated actor per minute.
Allow one active validation per Projects & Config process, with no waiting
queue. Return `429` when an actor reaches the rate limit and `503` when the
process is busy. Key the rate limit by the existing issuer and actor ID; do not
derive an Entra object ID. Apply the same limits to both validation and write
routes. These are source-level per-process bounds; the final acceptance phase
must check them against the deployed replica count and CPU limits.

The shared validator runs two OPA passes in sequence: its source-fact inspection
is limited to 5,000 ms, and the pinned native validator has a separate
10,000 ms total OPA deadline. The OPA work is therefore bounded by both passes,
not by a single 5,000 ms request deadline. Treat a Rego module that exceeds
these validation limits as an unavailable dependency, not as invalid input.
Test the timeout and process cleanup behavior in both passes.

The [exact-image gate](#package-and-exact-image-verification-gate) applies to
this validator and future evaluator images.

The API must distinguish invalid policy input from an unavailable native or
OPA dependency. Return proven invalid or unsupported input as `422`
`native_acs_policy_invalid` with policy diagnostics. Return missing or unusable
assets, timeouts, and native or OPA invocation failures as a machine-readable
`503` `native_acs_dependency_unavailable` result. For the pinned native
validator, the codes `opa_timeout`, `opa_invalid_executable`,
`opa_execution_error`, `rego_staging_error`, and `validation_internal_error`
are dependency failures. Other native validator diagnostics are invalid input.
Never return `400` or `422`
for an unavailable validator. A malformed request body still returns `400`. Keep the two outcomes distinct in the shared validator result and the
API response. Validate the artifact without effects or an execution grant.
Runtime consumers need their own supported-profile and enforcement evidence.

### Errors and recovery

| Condition | Response | State change |
| --- | --- | --- |
| Malformed request body or query parameter | `400` | None |
| Invalid, unsupported, or hash-mismatched artifact | `422` with bounded diagnostics | None |
| Rego validation exceeds either OPA deadline | `503` dependency failure | None |
| Missing or unusable native/OPA asset, or `ACS_OPA_PATH` not set | `503` dependency failure | None |
| Head writes are disabled (default) | `503` `native_acs_policy_writes_unavailable` | None |
| Missing head on read | `404` | None |
| Stale expected revision or idempotency-key conflict | `409` | None |
| Missing or stale authority | `403` | None |
| Request exceeds the JSON body limit | `413` | None |
| Per-caller validation limit is reached | `429` | None |
| Validation concurrency is full | `503` with retry guidance | None |
| Native or OPA dependency is unavailable | `503` | None |

A retry with the same idempotency key and request returns the saved receipt only
after current authority passes. This happens before the write setting and
validation checks. A different request with the same key returns `409`. If two
requests with the same key race, one can get `409`; retry the identical request
to get the saved receipt. Do not return an allow token or use validation as an execution grant.

## Acceptance and validation

Preserve these focused checks for the original Platform contract and its
exact-image gate. Source regressions, image probes, and live acceptance are
separate evidence.

| Criterion | How to verify |
| --- | --- |
| A second Policy ID cannot create another head for a scope. An upgrade keeps a single existing non-`canonical` head and stops unchanged on duplicate heads. | EF model and PostgreSQL migration regression tests |
| Head writes default to off. A lost-response retry returns the saved receipt while writes or validation are unavailable. | PostgreSQL API tests |
| Projects & Config starts without `ACS_OPA_PATH`; validation returns a dependency failure. | API tests without a registered validator |
| Reads return complete, hash-verified bytes to unbound PlatformAdmins with `api.read` without requiring `projects.admin`. | Projects & Config API tests |
| Invalid Rego returns `422`; unavailable, crashed, ambiguous, or timed-out OPA/native dependencies return typed `503`. Neither case writes rows. | Shared validator, endpoint, and PostgreSQL tests |
| CAS races, idempotent retry, current-authority recheck, audit, and outbox preserve atomicity. | PostgreSQL tests |
| Owner and Gateway body and response bounds agree. Rate and concurrency limits reject excess work without a queue. | Route boundary and limiter tests |
| The Platform source slice leaves runtime consumers, v4 data, and activation unchanged. | Source diff and focused regression tests |

## Rollout and compatibility

Platform head writes default to off under `NativeAcsPolicy:HeadWritesEnabled`.
Enable them through a reviewed change. The guarded Project first write has its own
`NativeAcsPolicy:ProjectHeadWritesEnabled` setting, also off by default. Keep
lost-response receipt replay independent of those settings as specified above.

For changes to these contracts, update the affected architecture, API and CLI
references, authorization and authoring tasks, testing and release guides,
diagrams, navigation, and source map. Run the focused Projects & Config, ACS,
CLI/apphost, and scan tests or builds that cover the changed surface, plus the
required docs build, link, drift, and diagram checks. Cover affected release
components with changesets, including CLI or harness when its shipped behavior
changes. Use the release workflow for versions. Keep controlled tests,
exact-image and native acceptance, AKS/Kata proof, package and image publication,
and deployment as separate evidence.

## Open questions and follow-up

- Check the source-level rate and concurrency bounds against supported Projects
  & Config replica counts and CPU limits during exact-image acceptance.
- Policy `preview` and `rollback` are unshipped. Their remaining design and
  v1.1.0 scope are open. Preview needs simulated context, verified identity
  inputs, no effects, and limits against unauthorized inference. Any eventual
  rollback must check current authority and append an audited revision, never
  delete history. A stored revision or validation result grants no activation.
- Inherited and effective Policy views are open design items. Current reads and
  exports cover stored, authorized scope data. A future inherited view must
  show only relevant authorized slices, not raw global policy.
- [Migration and recovery](#migration-and-recovery-open) and
  [scan thresholds](#static-governance-checks-and-optional-release-report)
  remain unresolved.

## Overall Policy requirements beyond the original source slice

Use one Policy resource for network egress, agent actions, tools and MCP,
sandbox file and execution permissions, model and provider use, guardrails,
and approvals. The API, native `agentweaver policy` CLI, and Policies UI use the
same artifact. Preserve the
same revision, hash, and decision across API, CLI, forms, and raw edits. Forms
must preserve advanced modules. Egress edits use that same head. Platform reads,
parts of the CLI, and the Platform raw editor shipped in #2963, #2946, and #2931.

### Consumer rules

- Evaluate applicable scope and domain rules independently and give hard denies
  precedence. Lower scopes narrow permissions only; omitted narrowing differs
  from empty or default-Deny. Run snapshots are immutable and subject to fresh
  restrictions. Keep permissions, containment, human approval checks, and
  decisions during migration.
- Project users with write access can request Platform egress; a current
  unbound PlatformAdmin approves or revokes the request. Track provider
  `Accepted` separately from `Enforced`.
- Under the [owner-approved admission design](https://github.com/sabbour/agentweaver/issues/2653#issuecomment-6924751120),
  a newer head awaiting admission interrupts non-System traffic even when it
  changes another domain. Require a real revision fence before packet rules
  take effect; a second read leaves a race.

See the [egress rollout specification](./canonical-platform-egress-rollout.md)
and [native domain specification](./native-acs-composable-domains.md). Consumer
activation and domain rollout are separate from source delivery.

## Native image, authorization, and migration requirements

### Native artifact and evaluator baseline

The shared validator and native evaluator implement the bounded ACS profile
from [#2721](https://github.com/sabbour/agentweaver/pull/2721). The manifest
uses `agent_control_specification_version: 0.4.0-alpha.1`; the inspected
engine is `agent-control-spec =0.4.0-alpha.4`. Package, engine, and manifest
versions are independent. Use the separate .NET AgentControlSpecification
host, not the legacy Microsoft.AgentGovernance PolicyEngine or 0.5 annotator
chaining.

Use a complete immutable artifact: exact manifest bytes plus content-addressed
relative Rego module and data files, covered by one revision and content hash.
Preserve compatibility, provenance, actor, reason, audit, and outbox. Commit
head, revision, receipt, audit, and outbox atomically. Use the same supported
profile across policy kinds. Do not add hidden semantic fields, a second format,
Copilot profile JSON, parallel legacy writer, draft/publish workflow, or separate
decision service. Keep Environment independent of Orchestrator Core.

Reject unknown or unenforceable syntax, transforms, external artifact URLs or
inheritance via `extends`, ambient credential lookup, executable or custom
dispatchers, network-capable OPA builtins, and unsupported resource use.

### Package and exact-image verification gate

The accepted [local NuGet feed](../../eng/acs/README.md#package-provenance) uses
Microsoft AGT source at `48f04e5ad1efd4f2e5692d4b67def2e0f99a6870` to
supply `AgentControlSpecification` `0.4.0-beta.0` and its Linux-x64 native
library. Locked restores and hash verification cover provenance. Image builds
verify OPA `0.70.0`, install it at `/app/opa`, and set `ACS_OPA_PATH=/app/opa`
and `LD_LIBRARY_PATH=/app`. The current AgentHost and Orchestrator image proof
[shipped in #2693](https://github.com/sabbour/agentweaver/issues/2655#issuecomment-6789488110).
The Projects & Config Dockerfile also runs the shared artifact probe in its
final image. The probe loads the image's native library, validates a complete
artifact, and checks OPA allow, deny, error denial, and timeout denial.

For each new evaluator image, verify the pinned package, native C ABI, OPA,
provenance and locks, and evaluation in the exact Linux-x64 image, including
its libc and native dependencies. Retain the supported development tests.
Fail the image check on absent or tampered assets. Missing or unusable assets
at runtime block protected admission. Defer the affected rollout and retain
the verified scope. Do not download assets at runtime, fall back to `PATH`,
substitute an alternate format or Node/Python evaluator, or launch v4 against
an ACS store. Use verified ACS-compatible images and schemas for recovery
where ACS is already active. Use the reviewed asset build, not an automatic
upstream rebuild or vendored fallback. Image evidence covers assets and evaluation;
activation and live behavior require separate evidence.

### Identity and typed evaluation

AgentMesh adoption, identity mapping, and enrollment are undecided and outside
this ACS-only scope. For agents, use `RuntimeOwnerContext.AgentId` verbatim
as `envelope.agent.id` and the existing SessionId as `envelope.session.id`.
Existing run, tenant, project, role, and assignment IDs are protected facts,
not grants. Missing required identity facts deny evaluation. Keep historical
receipts unchanged.

Audit and export use the verified human Entra object ID (`oid`) and tenant
when the security context supplies them. The Broker issuer and subject are
separate authorization references. Never infer `oid` from Broker `sub`,
ActorId, or UPN, or add an identity lookup or mapping service. If the verified
attribute is unavailable, deny rules that require it. Human management uses
server authorization and actor audit; syntax validation needs no agent. Any
future effect-free preview uses authorized existing IDs or explicit test fixtures.

The native profile uses `EvaluateInterventionPointAsync(point, snapshot)` with
Agentweaver's typed, bounded projection. It excludes the stock
`AGT-SNAPSHOT-1.0` budget counters, including dummy values. Prove the typed
profile on the actual native path before enabling each applicable consumer;
block rollout if that path requires budget semantics.

### Migration and recovery (open)

The v4-to-ACS migration, cutover, and recovery scope remain unresolved. Keep
these gates for any reviewed plan: compare actual v4 action semantics,
default-deny, protected facts, priorities, and bounds with conversion goldens.
Verify the .NET string-condition dialect separately from the Python one-way
migrator. Dry-run copied or exported artifacts and stop on unsupported
conversion. Preserve old bytes, reports, and historical receipt identities as
evidence. Drain, finish, or stop v4 runs and approvals before activation. Stage
the consumers and hold protected admission until migration completes. Do not
allow cross-engine approval or dual writers/evaluators. Stop admission for
data or binary recovery. These gates do not select a migration or rollback route.

### Acceptance checks

- [ ] Existing AgtPolicyProviderTests and ExecutableActionGuardTests preserve actual in-scope behavior. Full native artifact/form/raw roundtrip; advanced modules cannot be dropped.
- [ ] Budget/cost/limit fields, stock helper imports, counter access and disguised unsupported modules cannot activate. Existing budget settings remain independently readable/writable and enforced; no budget migration/projection/schema gate.
- [ ] Exact linux-x64 image/package/native/OPA provenance and evaluation checks, including missing/tampered assets and error/timeout denial. Unavailable assets exercise the explicit deferred-rollout fallback.
- [ ] Agent/session/run/role attributes use existing IDs; verified human oid is not inferred from Broker sub. Missing required attributes deny. Verify budget-free typed snapshots through the actual native path before enabling a consumer.
- [ ] Relevant scope/kind selection, deny precedence, no widening, omitted/empty, unknown facts/actions, duplicate rules, parser/resource bounds and unsupported hook/transform rejection.
- [ ] Full current-role matrix: dual roles, wrong tenant/project/run, bound/purpose tokens, revoked membership, raw/facade/module/report/export/aggregate disclosure and preview-oracle rejection.
- [ ] Concurrent edits, idempotency conflict, response loss/restart, outbox durability, audit failure, source outage, restrictive-head enforcement, interrupted cutover and one-way recovery.
- [ ] Runtime/migration authority stays separate; runtime cannot UPDATE/DELETE audit history. Audit includes existing actor IDs/verified human oid where available, role revisions, source hash, diff, reason and correlation, not secrets/content.

## Native CLI Policy management requirements

The native CLI ships Platform and Project reads, revision history, and export.
Export verifies the canonical hash and writes the complete artifact to a new
file. It preserves advanced modules and prints metadata, not source bytes.
The [Platform CLI guide](../guide/cli.md#read-validate-and-apply-platform-policy)
and [Project CLI guide](../guide/cli.md#read-project-policy-sources) document shipped
operations. This is one .NET `agentweaver policy` tree over the canonical API,
with no separate Node runner. Coordinate egress conveniences with #2639:
edit the same document at its expected revision, with no second writable mode
or allowlist.

Show stored scope, revision, hash, protected provenance, supported format, and
actual enforcement state. Keep `Desired`, `Accepted`, `Enforced`, `Failed`,
and `Unknown` distinct. Apply the [server authorization matrix](#authorization)
to reads, exports, reports, and any approved future operation. Use bounded
native artifact input, explicit scope, exact Policy ID and revision, reason and
expected revision on writes, and safe machine-readable output where supported.
Print bounded error reasons without secrets, prompts, arbitrary evaluator context, or exception
text. Resolve uncertain writes through the durable receipt contract. The
[open questions](#open-questions-and-follow-up) govern preview, rollback,
and inherited or effective views. Keep exclusions visible in help, input, and reports.

### Acceptance and tests

- [ ] CLI/API/forms/raw document reads and edits share canonical revision/hash/decision; no duplicate policy representation.
- [ ] Self-contained apphost tests cover scoped list/show, native export, validation and apply where supported, history, bounded input, reason/expected revision, errors, safe output, and machine-readable contracts. Keep preview/rollback tests tied to any approved implementation.
- [ ] Controlled API tests cover current roles, wrong scope/purpose/run-bound tokens, revocation, conflicts, idempotency/restart/response loss, unsupported native rules and enforcement capability, and effect-free validation. Any approved preview needs effect-free tests as well.
- [ ] Egress conveniences use the same source and preserve the [provider state distinctions](../architecture/environment-egress.md#platform-egress-provider-and-reconciler).
- [ ] #2656 owns the native API acceptance journey: a scriptable sequence of normal `agentweaver` CLI commands or `agentweaver rest` through the exact source-published or distribution apphost against an explicitly approved non-production target. The case input selects the target; get authorization before using a browser. A successful dry run uses no network or authentication and creates no evidence. Partial command sequences and unit or static scan tests cover narrower results.

## Static governance checks and optional release report

#2666 R1–R3 shipped: [R1 isolated ACS lint](https://github.com/sabbour/agentweaver/issues/2666#issuecomment-6946012334),
[R2 local prompt and content scanning](https://github.com/sabbour/agentweaver/issues/2666#issuecomment-6953459820),
and [R3 owner-side Skill scan admission](https://github.com/sabbour/agentweaver/issues/2666#issuecomment-6974173120).
The API, CLI, and editor share the native validator. Native validation and
protected .NET execution do not depend on offline Python tooling.

### Static checks baseline and invariants

- Run isolated `agt lint-policy` in CI against explicit exported manifests and
  their pinned references, not every YAML or JSON file. Use the locked offline
  dependencies and the [lint procedure](../guide/testing.md#lint-exported-acs-artifacts).
  Keep the native artifact restrictions on external references, ambient
  credentials, arbitrary execution, and network-enabled policy builtins.
- The [local scanner and admission paths](../architecture/projects-config.md#local-prompt-and-content-scans)
  cover applicable authored prompt saves and eligible Skill changes. They use
  finite inputs and treat their content as data. They make no network or
  paid model calls and do not upload prompts. Reports bind the exact input
  bytes and digest, source provenance and path, owner revision, applicable
  policy revision, scanner and vector versions, timestamp, status, and sanitized
  findings. Record the source revision and resolved commit for Git sources.
- The owner runs the scan or verifies its evidence. Reject caller assertions.
  Generic Skill preview and import require a current passing scan for all but
  existing built-in Skills. Treat absent, unknown, and caller-supplied source
  metadata as third-party. A marketplace suggestion is not a built-in
  attestation. Keep existing source, content, permission, containment, and
  network checks for all content. Apply #2667's separate trust rules to new
  or updated third-party revisions. See the [scan admission decision](https://github.com/sabbour/agentweaver/issues/2666#issuecomment-6961767488).
- Missing, stale, invalid, or failed required evidence blocks eligible
  admission. Content or policy changes invalidate applicable evidence.
  Report optional or inactive observations as `Unknown`, not `Passed`.
  They do not block an exempt built-in. Keep .NET coverage separate from any
  optional pinned Python `agt red-team` scan; their vector suites differ.
  Policy-authored scan thresholds and required-check rules are open design
  items. Any such rules belong in the canonical artifact, not a second Policy
  format or writer.

### Acceptance and validation

- Check native, CLI, and editor diagnostics on identical bytes, including
  unsupported ACS and references, modified modules, malformed Rego, timeout,
  and missing native/OPA assets. Keep the validation error and dependency
  failure outcomes distinct.
- Verify exact-byte and scanner-version binding. Reject modified content,
  stale evidence, required scan errors, and forged reports. Cover eligible-only
  scanning, optional/inactive state, and the absence of budget semantics.
- Check current authorization for scan inputs and reports and for shared
  validation, export, and raw artifacts. Reject cross-project disclosure,
  secret-bearing diagnostics, or UI-only enforcement. Verify reported identity
  fields and status against their actual sources.
- Use [#2656's native API acceptance criteria](#native-cli-policy-management-requirements)
  for the apphost journey. Keep static reports separate from product acceptance.
  This scope adds no SRE kill switch, SLO, circuit breaker, chaos runtime, or
  live adversarial campaign.

### Optional release report (R4)

Running `agt --json verify --evidence` is optional. Record the verifier
disposition in the release tracker, including `not_run`.
Attach the report when generated. Keep lint and prompt and Skill scans under
**Static checks**. The report never gates a release or replaces native product
acceptance. Keep failed and unsupported checks visible. Python import and
legacy deny-key checks do not count as passed .NET ACS controls. Treat
`attestation_hash` as a digest, not a signature. Do not add fake legacy policy
fields, suppress failures, or claim compliance. See the
[reviewed R4 design](https://github.com/sabbour/agentweaver/issues/2666#issuecomment-7260495088)
and the [release acceptance runbook](../../releases/README.md#release-acceptance).
