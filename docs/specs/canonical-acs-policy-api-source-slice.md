# Specification: Canonical ACS Policy API source slice

**Status:** Proposed.

**Target:** v1.1.0, issue [#2655](https://github.com/sabbour/agentweaver/issues/2655).

## Problem and goals

Projects & Config stores immutable ACS policy revisions, but no public API reads
or writes them. Later egress work must update the canonical Policy source. It
must not add a second writable egress policy.

This slice adds a bounded Platform Policy read, validation, and compare-and-swap
(CAS) write API. CAS means a write succeeds only when its expected revision is
still current. The API stores the complete native ACS artifact in the existing
store. It does not activate that artifact in a runtime.

Writes that change the head are off by default. They stay off until every
included policy domain has a proven consumer and a profile check. While writes
are off, the write route still returns the saved receipt for a retry of an
earlier committed request.

The resource boundary follows the owner decision: one artifact and one head per
scope; each artifact contains every policy domain. Scope and domain selection
remain server-owned. Future consumers evaluate applicable scope/domain policies
independently, with hard-deny precedence. This API only stores the source.

## Non-goals

- Project-scope Policy API. Project writes need checks that enforce the
  #2653 narrow-only rule and prevent a project editor from changing the shared
  egress baseline. This slice does not add those checks.
- List, history, exact-revision reads, preview, activation, rollback, CLI, or UI.
- v4 source migration, consumer cutover, egress implementation, or live policy
  activation.
- Budget, cost, quota, or numeric-limit policy fields.
- AgentMesh adoption, identity mapping, or identity enrollment.
- Live acceptance, package or image publication, or deployment.

The existing v4 Policy path remains unchanged. This API adds a canonical source;
it does not make that source active.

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
  membership/role revisions before commit. It has no read method or HTTP route.
- `ProjectsConfigDbContext` currently keys policy heads by scope and
  `PolicyId`, so the schema permits more than one head per scope. The API must
  use one server-owned `PolicyId` and the schema must enforce one head per
  scope.
- `ProjectConfigEndpoints` maps owner routes. `GatewayRouteCatalog` maps
  public v1 routes and sets request and response limits. The Gateway does not
  infer policy scope from request data.
- The Projects & Config project does not reference `Agentweaver.Policy.Acs`
  and its image does not contain OPA. `eng/acs/README.md` records the pinned
  `AgentControlSpecification` `0.4.0-beta.0` package and OPA `0.70.0` asset
  provenance. Existing image checks cover AgentHost and Orchestrator, not
  Projects & Config.
- Orchestrator still reads the v4 YAML Policy. No current consumer reads the
  ACS policy store.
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

## Intended behavior and requirements

### Resource and routes

For this bounded slice, expose only the Platform resource:

| Public route | Owner route | Behavior |
| --- | --- | --- |
| `GET /api/v1/policies/platform` | `GET /api/policies/platform` | Read the current artifact and revision metadata. |
| `POST /api/v1/policies/platform/validate` | `POST /api/policies/platform/validate` | Validate a supplied artifact without reading or writing policy state. |
| `PUT /api/v1/policies/platform` | `PUT /api/policies/platform` | Validate and append a complete artifact at the expected revision. |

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

Add a unique database constraint on `(scope_type, scope_id)` for policy heads.
Project IDs are globally unique, so this key does not need a tenant column.
Before the migration adds the constraint, it locks the head table and checks
for scopes with more than one head. If it finds one, it stops with an error
that names each affected scope and its policy IDs. It does not show policy
content. It does not merge, select, delete, or renumber any row. The migration
runs in one transaction, so a stopped migration changes no record and is not
recorded as applied. Recovery requires a separate reviewed plan.

### Authorization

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

Use the shared `NativeAcsArtifactValidator` for both the validation route and
every write. Extend `NativeAcsValidationResult` with a nullable,
machine-readable dependency-failure value, separate from policy diagnostics.
Set it when OPA is missing or unusable, its process cannot start, crashes, or
times out, OPA fails without a structured Rego parse error, or native
validation throws. A timeout does not prove that the policy is invalid. Report
invalid Rego only when OPA exits with code 1 and its error output contains
only `rego_parse_error` items. Return diagnostics without source excerpts. A
valid artifact is not proof of activation or provider enforcement.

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

The Projects & Config image must use the pinned Linux-x64 ACS package and OPA
`0.70.0` at `/app/opa`, with `ACS_OPA_PATH=/app/opa` and
`LD_LIBRARY_PATH=/app`. Verify OPA against the SHA-256 in `eng/acs/README.md`.
Do not add a runtime download or `PATH` fallback. Extend the image probe to run
the shared artifact validator against a valid artifact. The probe policy uses
only allowed input facts. The AgentHost, Orchestrator, and Projects & Config
Docker builds copy `packages/Agentweaver.Policy.Acs` for this probe. The ACR
candidate builder and the integration image workflow build Projects & Config
from its Dockerfile when that file exists, and stop if the pinned ACS package
is missing. The final image must pass this probe before any future
publication. Do not run publication or deployment in this phase.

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
API response. Validation success proves only the checks implemented by the
shared validator. It does not prove that every future policy domain is
supported by a runtime consumer.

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

| Criterion | How to verify | State or evidence |
| --- | --- | --- |
| One Platform head exists for the Platform scope and a second Policy ID cannot create another head for that scope | EF model and migration checks; PostgreSQL regression test | Planned |
| An upgrade keeps one existing head with a non-`canonical` ID and stops, without changes, on duplicate heads | PostgreSQL upgrade test from the previous migration | Planned |
| Head writes are off by default, and a lost-response retry returns its receipt while writes or validation are unavailable | PostgreSQL API tests | Planned |
| Projects & Config starts without `ACS_OPA_PATH` and reports Policy validation as unavailable | API tests with no registered validator | Planned |
| Reads return complete, hash-verified bytes only to unbound PlatformAdmins with `api.read`, without requiring `projects.admin` | Focused Projects & Config API tests | Planned |
| Invalid Rego returns `422` policy diagnostics, while unavailable, crashed, ambiguous, or timed-out OPA/native dependencies return a typed `503` dependency failure | Shared validator and API tests | Planned |
| Invalid artifacts and unavailable assets do not write rows | Controlled endpoint and PostgreSQL tests | Planned |
| CAS races, idempotent retry, current-authority recheck, audit and outbox remain atomic | Existing and new PostgreSQL tests | Planned |
| Owner and Gateway body/response bounds agree | API route tests at and above each limit | Planned |
| Rate and concurrency limits reject excess work without an unbounded queue | Controlled limiter tests | Planned |
| Every changed release component has pending changeset coverage | Existing release changeset check | Planned |
| Projects & Config uses the pinned Linux-x64 package and OPA in its image | Build and run the ACS image probe in the final image | Deferred to acceptance |
| No runtime consumer, v4 migration, or policy activation changed | Source diff and focused regression tests | Planned |

Run the focused `Agentweaver.Projects.Config.Tests`, applicable ACS tests, and
the repository's required docs build, link, and diagram checks. Add changeset
coverage for each changed release component through the existing workflow; do
not edit package versions manually. Keep source tests separate from exact-image
and live acceptance evidence. No live API, policy activation, policy migration,
image publication, or deployment is part of this slice.

## Rollout and compatibility

The API adds a route over the existing immutable source. It does not alter
runtime behavior or move v4 policy data. Head writes stay off until a later
reviewed change sets `NativeAcsPolicy:HeadWritesEnabled` to `true`. The head uniqueness migration must
stop on duplicate scope heads; it must not choose a winner. No migration is run
against a live target during this work.

Update the Projects & Config and ACS asset references in the architecture,
contract, and testing documentation. No existing diagram shows this API's
request path, so do not add a diagram unless review finds a concrete reader
need. Run all required diagram checks.

## Open questions and follow-up

- Confirm per-caller and concurrency limits against the supported Projects &
  Config replica and CPU limits during exact-image acceptance.
- Add project Policy routes only with enforced narrow-only checks: the
  first-write route (`PUT /api/policies/projects/{projectId}`) creates
  Skills-only revision 1 from a pinned baseline and stays gated behind
  `NativeAcsPolicy:ProjectHeadWritesEnabled` (default `false`). Do not let a
  project API edit the platform egress baseline.
- Add preview, history, rollback, v4 source migration, and consumer cutover in
  later reviewed slices. Preview needs a separate design for simulated context,
  verified identity inputs, and oracle limits. Keep ACS inactive until the
  separate acceptance phase.

## Overall Policy requirements beyond the original source slice

These requirements describe follow-on scope. The original source slice and its non-goals still apply. Activation needs separate evidence.

### Outcome

Use one Policy resource for network egress, agent actions, tools and MCP, sandbox permissions, model use, guardrails, and approvals. The API, native `agentweaver policy` CLI, and Policies UI use the same Agent Control Specification (ACS) artifact from the Agent Governance Toolkit (AGT). Platform reads, parts of the CLI, and the platform raw editor have merged (#2963, #2946, #2931). Activation and domain rollout remain open.

### Rules

- Projects & Config owns one artifact and revision head per scope. The server selects applicable scope and domain rules, evaluates them independently, and gives hard denies precedence. Forms and raw edits round-trip. Egress commands edit the same head.
- Apply the existing role and scope matrix on every server path, including preview and rollback. Project users with write access can request platform egress; a current unbound PlatformAdmin approves or revokes it. Run snapshots are immutable and can narrow permissions.
- Keep budgets, costs, and numeric limits on their existing surfaces and out of ACS documents and context. Use verified Entra and existing runtime IDs as attributes, not grants. AgentMesh adoption remains undecided. Apply Skills trust gates to new or updated third-party Skills; existing built-ins are exempt.

### Acceptance

API, CLI, form, and raw edits converge on the same revision, hash, and decision. Preview has no effects. Rollback creates an audited revision. Preserve permissions, containment, human approval checks, and decisions during migration. Track request-to-provider status without conflating `Accepted` and `Enforced`.

### Rollout and remaining work

#2655 must establish .NET/linux-x64 native ACS and OPA support in the exact evaluator images. Otherwise defer rollout and keep the current release scope without a fallback format. Remaining rollout and source work: #2659, #2660, #2657, #2656, #2658, and #2666. Keep the third-party Skill trust rules that shipped under #2667.

The [owner-approved source and admission design](https://github.com/sabbour/agentweaver/issues/2653#issuecomment-6924751120) keeps the complete Platform artifact on a private, read-only route with a pinned Environment workload identity, overlapping pins on rotation, and no project reads or writes. A newer head awaiting admission interrupts non-System traffic even when it changes another domain. A real revision fence, not a second read, precedes packet rule application.

## Native image, authorization, and migration requirements

Parent: #2653. [Canonical Policy API specification](https://github.com/sabbour/agentweaver/blob/v1/docs/specs/canonical-acs-policy-api-source-slice.md#problem-and-goals). Target: v1.1.0. The canonical source and guarded Skills-only first Project write have shipped. Activation remains separate.

### Deliverable: one native ACS source

Projects & Config owns the authored Policy resource for actions, network, tools/MCP, sandbox file/exec, model/provider USE, guardrails and approval requirements. Budget/cost/quota/numeric-limit settings are NOT policies and are excluded entirely; their existing platform/project/run settings, API/CLI/UI, accounting and enforcement do not migrate or become policy projections.

- Canonical manifest contract: `agent_control_specification_version: 0.4.0-alpha.1`; inspected engine `agent-control-spec =0.4.0-alpha.4`. Toolkit/NuGet versions are independent. Use the separate .NET AgentControlSpecification host (inspected source 0.4.0-beta.0), not the legacy Microsoft.AgentGovernance PolicyEngine. No 0.5 annotator chaining.
- One immutable native ACS artifact: manifest plus content-addressed relative Rego modules/data, all covered by revision/hash. Same supported profile for all in-scope kinds; no hidden semantic envelope fields, second feature format, Copilot profile JSON, parallel legacy writer or separate decision service. Environment must not depend on Orchestrator Core.
- Immutable revisions/heads, canonical hash, server-owned scope/kind, compatibility/provenance, actor/reason, append-only change audit and durable outbox. Commit head/revision/audit/outbox atomically. Actor-scoped idempotency and expectedRevision; retry after uncertain responses reads the durable result.
- Unified proposed `/api/v1/policies` list/create/read/history/exact-revision/validate/preview/activate/rollback. Rollback creates a new revision after current checks, never deletes history. No extra draft/publish workflow or reusable Allow token.
- Native ArtifactValidator supplies bounded manifest/Rego diagnostics shared by API, CLI and UI. Friendly forms edit supported templates; advanced manifest/module editing must preserve all bytes/rules. Unknown or unenforceable syntax cannot activate. Reject transforms for v1.1, external artifact URLs/extends, ambient credential lookup, executable/custom dispatchers, network-capable OPA builtins and unsupported resource use. Bundle exact native/OPA assets; no runtime download/PATH fallback.
- The supported rule/fact/module profile excludes all budget/cost/limit/reservation/warning semantics. Do not copy budget fields or counters into ACS documents, context, projections or decision payloads. Validate supported modules and fact access, not a naive keyword filter; unreviewed/unknown semantics cannot activate. There is NO AGT decimal/window/reserve compatibility or release gate. Independent budget guards still stop dispatch after ACS Allow; they do not depend on policy evaluation.

### Package and exact-image verification gate; fallback

Before rollout, prove compatible published packages, native C ABI and OPA assets, provenance/locks, loading and allow/deny/error behavior for our .NET services on **linux-x64**, in the **exact service and AgentHost container candidates** that load the evaluator. A source csproj version, host-only build or healthy unrelated container establishes a different result. Test loading and evaluation in the exact image runtime, including libc and native dependencies. Retain the required development tests for supported platforms.

If compatible assets are unavailable, **defer the ACS/unified capability rollout and retain the current verified deployed release at its existing limited capability scope**. Do not activate new ACS policy, introduce another policy format/Node/Python fallback, auto-build/vendor upstream, or claim full unification. Canonical future format stays ACS. If ACS is already active, admit or roll back to verified ACS-compatible images and schemas. Never launch v4 against its store. Loss of required runtime evaluator/assets blocks protected admission, never fails open.

### Existing IDs for ACS; optional AgentMesh adoption is undecided

AGT provides an optional AgentMesh identity/trust model. Adoption and identity mapping are not decided and remain outside this ACS-only implementation scope unless later approved. This issue adds no AgentMesh enrollment or mapping task; the user did not decide to ban AgentMesh. For agent-backed evaluation, `envelope.agent.id` is `RuntimeOwnerContext.AgentId` verbatim; `envelope.session.id` is its existing SessionId. Existing RunId, tenant/project and accepted role/assignment IDs are protected attributes, not grants. Missing required runtime IDs blocks that evaluation. The new ACS adapter uses the existing runtime AgentId rather than the old adapter-internal constant; this does not adopt or migrate AgentMesh identities. Historical receipts remain unchanged.

Human attribution uses the authenticated Entra object ID (`oid`) with its tenant, from the existing verified security context. Keep current Broker issuer/subject accurately typed as authorization references; never manufacture oid from sub, ActorId or UPN. If that optional verified attribute is absent, mark it unavailable and fail a rule that requires it; do not invent a mapping/Graph lookup/new identity service. Human Policy CRUD uses existing server authorization and actor audit, not a fake agent. Syntax validation needs no agent; effect-free previews use authorized existing IDs or explicit test fixtures without granting execution authority.

Use the low-level .NET `EvaluateInterventionPointAsync(point, snapshot)` with an Agentweaver-owned typed, bounded projection. The stock AGT `AGT-SNAPSHOT-1.0` host profile requires budget counters; it is NOT our host profile and no conformance to it is claimed. Omit those fields, do not feed dummy zeros or adopt stock budget helpers. Prove the selected ACS/native path accepts this profile; if not, block rollout rather than import budget semantics. This is native ACS with a documented host context, not another authored policy format.

### Authorization, migration and recovery

Implement #2653's full kind × scope × operation matrix with existing roles only: PlatformAdmin, TenantAdmin, Owner, Contributor, Viewer, Orchestrator. Reuse fresh Projects authority, effective permission/resource checks, OAuth scopes, purpose/audience/bindings, membership/role revisions and transactional rechecks. PlatformAdmin alone grants no project access; Owner alone grants no run-Orchestrator rights. Project inherited reads expose relevant slices, not raw global policy. Preview/export/history/rollback/module/report/aggregate routes are authorized too.

Independent scope/domain decisions use hard-deny precedence. Lower scopes narrow only; omitted narrowing differs from empty/default-Deny. Run snapshots remain immutable plus fresh current restrictions. Management recovery authorization cannot depend on editable policy.

Prove actual v4 action semantics/default-deny/protected facts/priority/bounds with conversion goldens; test the .NET string-condition dialect separately from the Python one-way migrator. Dry-run copied/exported artifacts; unsupported conversion stops. Preserve old bytes/reports and historical receipt identities as evidence only. Drain/finish or stop v4 runs/approvals before ACS activation. Stage consumers and hold protected admission until complete; no cross-engine approval or dual writer/evaluator fallback. Normal rollback is a checked ACS revision; data/binary recovery requires admission stopped.

### Acceptance checks

- [ ] Existing AgtPolicyProviderTests and ExecutableActionGuardTests preserve actual in-scope behavior. Full native artifact/form/raw roundtrip; advanced modules cannot be dropped.
- [ ] Budget/cost/limit fields, stock helper imports, counter access and disguised unsupported modules cannot activate. Existing budget settings remain independently readable/writable and enforced; no budget migration/projection/schema gate.
- [ ] Exact linux-x64 image/package/native/OPA provenance and evaluation checks, including missing/tampered assets and error/timeout denial. Unavailable assets exercise the explicit deferred-rollout fallback.
- [ ] Agent/session/run/role attributes use existing IDs; verified human oid is not inferred from Broker sub. Missing required attribute denies; this ACS-only issue introduces no identity enrollment or principal replacement. Optional AgentMesh adoption/mapping remains undecided and outside scope unless later approved. Budget-free typed snapshots work through the actual native path or remain blocked.
- [ ] Relevant scope/kind selection, deny precedence, no widening, omitted/empty, unknown facts/actions, duplicate rules, parser/resource bounds and unsupported hook/transform rejection.
- [ ] Full current-role matrix: dual roles, wrong tenant/project/run, bound/purpose tokens, revoked membership, raw/facade/module/report/export/aggregate disclosure and preview-oracle rejection.
- [ ] Concurrent edits, idempotency conflict, response loss/restart, outbox durability, audit failure, source outage, restrictive-head enforcement, interrupted cutover and one-way recovery.
- [ ] Runtime/migration authority stays separate; runtime cannot UPDATE/DELETE audit history. Audit includes existing actor IDs/verified human oid where available, role revisions, source hash, diff, reason and correlation, not secrets/content.

### Docs, changesets, dependencies and release

Update the source-backed specification/ADR, native artifact/resource/host-context reference, authorization and authoring/rollback tasks, existing budget-settings boundary and affected diagrams/source map. Follow docs/authoring. Add affected shared/service changesets; no manual version edits. Run focused existing .NET tests/builds and required docs/link/drift/diagram checks from #2653. No new budget subsystem/tests are requested; preserve its independent guard regression behavior.

#2666 adds optional offline lint/local scans; #2667 adds eligible third-party Skills trust evidence. This native validator does not depend on #2666's optional workflow. Scope owners, CLI and UI use the same artifact. This issue does not authorize an unrelated upgrade, live target, publication, or deployment.

Reuse the existing Projects & Config HTTPS listener. Use .NET’s standard cached certificate revocation list. A newly revoked certificate remains eligible until the issuer’s cached list expires at `nextUpdate`; there is no separate fixed delay cap. Deny when valid revocation status is unavailable. The issuer’s revocation endpoints must be reachable for activation. See the [Environment read boundary](../architecture/projects-config.md#environment-policy-source-read).

## Native CLI Policy management requirements

### Owner scope answers — 2026-11-09

See the [Policy API scope exclusions](https://github.com/sabbour/agentweaver/blob/v1/docs/specs/canonical-acs-policy-api-source-slice.md#non-goals). The one policy tree covers in-scope model/provider USE, not budgets/cost/quotas/numeric limits. Keep existing platform/project/run budget commands/settings outside Policies; do not make them Policy facades or migrate their values. API/native validation rejects unsupported budget semantics without exposing counters in preview.

#2655 verifies real .NET/linux-x64/native/OPA packages in exact service/AgentHost images. If unavailable, defer ACS rollout and retain the current verified release's existing capability scope; no alternate-format/Node/Python fallback, no v4 binary against an active ACS store.

Use existing verified human Entra oid/tenant and run/agent/role IDs as attributes; optional AgentMesh adoption/mapping is undecided and outside the current ACS-only scope unless later approved, so no enrollment or mapping command is included. Audit/export reflects actual verified fields, never fabricated oid. Existing built-in Skills are exempt from new trust gates; only newly added/updated third-party revisions enter #2667. Existing budget guards and ordinary permission/integrity checks remain independent and unchanged. Add focused help/input/report assertions for these exclusions; preserve existing docs/changeset and release requirements.

### Reviewed ACS amendment: one native artifact and report surface

Use #2655's pinned ACS manifest plus relative Rego modules/data. See the [complete artifact contract](https://github.com/sabbour/agentweaver/blob/v1/docs/specs/canonical-acs-policy-api-source-slice.md#resource-and-routes). Native input/export covers the complete immutable artifact, not a v4-only YAML file; never drop advanced modules. Keep one native .NET policy tree and no Node policy runner.

Share #2655 native validation diagnostics and #2666 offline lint/local scan workflow. AGT's Python CLI is tooling, not a second Agentweaver authoring path or a protected-runtime dependency. Reports show incomplete/Unknown state and actual wired coverage. Current agt verify importability/legacy deny-key checks are supplemental, not .NET ACS proof or a signed attestation.

Scope/current-role checks cover artifact files, reports, exports, preview, aggregates and rollback. Validate/preview remains effect-free. One-way cutover/downgrade limits come from #2655. Update native CLI tests, docs and changesets; no live target is authorized.

Depends on #2655. Coordinate #2639; do not create a second network policy model or duplicate its implementation.

### Deliverable

One native .NET policy command tree over the unified Policy API:

`agentweaver policy list|show|validate|preview|apply|history|rollback`

The [CLI guide](https://github.com/sabbour/agentweaver/blob/v1/docs/guide/cli.md#read-validate-and-apply-platform-policy) lists shipped commands. This issue also tracks the remaining commands and their owner operations. Support explicit platform/project scope, exact policy ID/revision, bounded native ACS artifact input (manifest plus pinned relative Rego modules/data), reason/expectedRevision, safe output, and server authority. Native source export/import is the same document used by API/forms/raw UI. History/rollback uses immutable revisions; rollback creates a new revision after current checks. Validate/preview cannot execute effects, activate policy, or issue reusable Allow tokens.

Show inheritance, effective scope, source revision/hash, protected provenance, unsupported format/enforcement, and Desired/Accepted/Enforced/Failed/Unknown truthfully. #2639's platform egress commands can remain convenience facades that edit the same canonical document at its expected revision. Do not retain an independently editable mode or allowlist format. No separate platform/project policy command implementations or Node policy runner.

### Permissions and errors

Use #2653's full actual-role matrix and existing Broker/Projects scope/audience/binding mechanisms. UI/CLI choices never replace server checks. PlatformAdmin alone has no project policy authority; Owner alone has no run Orchestrator authority. Contributors/Viewers have only authorized reads; raw export/preview cannot disclose other scopes. Print bounded denial/conflict/unsupported/dependency reasons, not secrets, prompts, arbitrary evaluator context, or exception text. Stale revision cannot silently overwrite. On uncertain write response, read the durable idempotent result before retry.

### Acceptance and tests

- [ ] CLI/API/forms/raw document reads and edits share canonical revision/hash/decision; no duplicate policy representation.
- [ ] Actual self-contained native apphost tests cover scoped list/show, native file validation/preview/apply, history/rollback, bounded input, reason/expectedRevision, errors, safe output and machine-readable contracts where supported.
- [ ] Controlled API tests cover current roles, wrong scope/purpose/run-bound token, revoke, 409 conflicts, idempotency/restart/response loss, unsupported native rules and enforcement capability, no effect on preview/validation.
- [ ] Existing egress conveniences use the same policy source and preserve the [egress provider architecture](https://github.com/sabbour/agentweaver/blob/v1/docs/architecture/environment-egress.md#platform-egress-provider-and-reconciler) status distinctions; Accepted is not packet proof.
- [ ] Implement the native API acceptance journey as a scriptable sequence of normal `agentweaver` CLI commands and/or `agentweaver rest` through the exact source-published or distribution apphost against an explicitly approved non-production target. Case input selects the target; browser authorization must be permitted. A successful case dry run uses no network or authentication and creates no evidence. Partial command sequences and unit tests do not replace the complete journey.

### Docs, changeset, release

Update CLI reference and unified policy authoring/validation/rollback task; link scopes/permissions and supported native document examples/gaps. Follow docs/authoring, update source map and applicable navigation, and run docs/link/drift/diagram checks plus focused CLI/apphost tests and build. Add CLI changeset and harness changeset only if its shipped behavior changes; no manual version edits. Target v1.1.0. Keep controlled tests/live API/Kata/publication/deployment evidence separate. No live target, release, or deployment is authorized by this issue.

## Static governance checks and optional release report

### Owner scope answers — 2026-11-09

See the [Policy API scope exclusions](https://github.com/sabbour/agentweaver/blob/v1/docs/specs/canonical-acs-policy-api-source-slice.md#non-goals). Budget/cost/quota/numeric-limit data is excluded from ACS rules, documents, context, projections and this tooling's migrations. Do not copy stock budget helpers/cap-tier settings, inject dummy counters, or retain an AGT budget compatibility gate. #2655 owns the budget-free typed host-profile proof; the generic AGT-SNAPSHOT-1.0 budget-bearing profile is not adopted. Existing settings/guard evidence stays independent.

Prompt validation remains for applicable authored prompts, but NEW Skills trust scans/gates cover only new/updated third-party revisions from #2667. Existing built-in Skills are exempt; missing/failed new trust evidence must not block them. Report optional observations separately from built-in Skill eligibility. Existing ordinary source/content/permission/containment/network checks still apply to all content. A default marketplace suggestion is not a built-in content attestation.

Native package/OPA verification is in #2655 for .NET/linux-x64 and exact service/AgentHost container candidates. If unavailable, defer ACS rollout; no alternate policy format/Node/Python protected-runtime fallback. Keep current verified deployed capability scope and never run v4 against ACS storage. Plain human Entra oid/tenant and existing run/agent/role attributes do not require AgentMesh integration for this ACS-only scope. AGT has an optional AgentMesh identity model; adoption/mapping is undecided and outside this work unless later approved. Add narrow fixtures proving excluded budget semantics, eligible-only trust scanning and truthful ID/report state, with existing docs/changeset/release boundaries unchanged.

Parent: #2653. Target: v1.1.0. Design only. Depends on #2655's canonical ACS profile and native validation contract. #2655 does not depend on this optional tooling workflow. #2656/#2658 consume the same diagnostics; Skills trust evidence depends on the scan contract here.

### Source-backed boundary

Upstream microsoft/agent-governance-toolkit commit 48f04e5ad1efd4f2e5692d4b67def2e0f99a6870: agent-compliance lint_policy.py parses/validates ACS and checks relative references. AgentControlSpecification .NET ArtifactValidator validates manifest/Rego through the native core. The agt CLI and OWASP verifier are Python workflows. Verifier component mode checks Python imports. Evidence mode searches legacy `default_action`-style fields. Verify ACS/Rego default-deny semantics through the native enforcement path. attestation_hash is a digest, not a signature.

.NET/TypeScript PromptDefenseEvaluator supports local static checks. Python agt red-team scan is another static suite with different vectors; do not assume parity. attack --target constructs a Python chaos experiment and is not live Agentweaver acceptance. The parent amendment has immutable source links.

### Deliverable

- Declare and lock compatible offline tool/package/native/OPA dependencies. No runtime download or Python dependency in protected .NET execution.
- #2655 owns the authoritative bounded native validation endpoint. Return structured schema, Rego and supported-profile diagnostics over the exact ACS artifact. CLI and editor share that contract; neither has a second policy parser or hidden policy format.
- Use isolated `agt lint-policy` in CI. See [Lint exported ACS artifacts](https://github.com/sabbour/agentweaver/blob/v1/docs/guide/testing.md#lint-exported-acs-artifacts). The editor uses the shared native diagnostics. Run against explicit exported manifest artifacts and their pinned references, not every YAML/JSON file in the repo. No ambient credentials, external policy URLs, arbitrary execution or network-enabled policy builtins.
- Add .NET static PromptDefense scans at applicable prompt-save boundaries and eligible new/updated third-party Skills preview/import/content admission boundaries; existing built-in Skills are exempt from these new trust gates. Optional pinned Python agt red-team scan in CI is separately labelled. Reports bind exact input digest/source commit/path/revision, algorithm/vector/package version, policy revision, timestamp, status and sanitized findings. Keep untrusted instructions as data; use finite resource limits and no remote model or prompt upload.
- The owner service runs the scan or verifies its evidence. Reject client assertions as trust evidence. In generic preview and import, require a current passing scan for every Skill except an existing built-in. Treat absent, unknown, and caller-supplied origin metadata as third-party. See the [owner decision](https://github.com/sabbour/agentweaver/issues/2666#issuecomment-6961767488).
- Required scan missing/stale/error blocks the relevant eligible admission; it does not block exempt built-in Skills. Explicit optional observations remain Unknown, not Passed. Content or policy changes invalidate evidence as applicable. Thresholds and required-check rules belong only in the canonical ACS document.
- Running the supplemental verifier (`agt --json verify --evidence`) is optional. Record its disposition in the release tracker and attach the report when generated. `not_run` is valid and does not block release. Current failures/unsupported ACS checks remain visible and do not count as a passed .NET control. Do not add fake legacy policy fields, suppress failures, claim a signed report or emit an OWASP compliance badge. Native typed evaluation and exact-apphost negative journeys establish product acceptance separately.
- Keep `agt verify` supplemental, as specified by the [release acceptance runbook](https://github.com/sabbour/agentweaver/blob/v1/releases/README.md#release-acceptance). It does not gate .NET ACS release acceptance.
- Keep separate static lint/scan, controlled test, exact-apphost acceptance, AKS/Kata proof, package/image publication and deployment sections. No SRE kill switch, SLO, circuit breaker, chaos runtime or live adversarial campaign.

### Acceptance checks

- [ ] Invalid/unsupported ACS, missing references, module tampering, malformed Rego, timeout and missing native/OPA asset cannot validate or activate. Native/CLI/UI diagnostics agree on the same bytes and supported profile.
- [ ] Exact prompt/Skills bytes and scanner versions bind reports. Modified content, stale policy, required scan error and forged report are rejected. Optional/inactive states stay explicit.
- [ ] Local scans make no provider request or paid model call. Report optional Python scan coverage separately from .NET coverage.
- [ ] A Python-import-only report or current legacy deny-key scan cannot mark .NET ACS enforcement passed. Unsupported verifier checks remain visible; attestation hash is not labelled a cryptographic signature.
- [ ] Existing-role authorization covers scan inputs/reports, validation/preview/export and raw artifact files; no cross-project disclosure, secret-bearing diagnostics or UI-only enforcement.
- [ ] Run native CLI API journey acceptance as a scriptable sequence of normal `agentweaver` CLI commands and/or `agentweaver rest` through the exact native apphost against an explicitly approved non-production target. Unit/scan reports do not substitute for that journey.

### Docs, changesets, release

Update policy validation, local prompt/Skills scan limitations, report interpretation and release/testing guides plus affected diagrams/source map. Follow docs/authoring. Add affected package/service/CLI/web changesets; no manual versions. Run focused native validation and scan tests, CI tooling fixtures and required builds/docs/link/drift/diagram checks from #2653. Publication/native compatibility gaps block rollout, not the canonical ACS decision. This issue authorizes no live test, publication or deployment.



Record the optional verifier disposition in the release tracker, including `not_run`. Attach the JSON report when the verifier generates one. Keep lint and prompt and Skills scans under **Static checks**. The report never gates a release, claims compliance, or replaces native Agent Control Specification (ACS) validation or product acceptance through the exact native executable.

### Candidate and input binding

The release owner runs `python scripts/release/verify-governance.py --candidate <commit> --evidence <input-record.json> --output <new-report.json>`. The input record contains the full candidate commit ID and expected SHA-256 digests for the evidence JSON and any exact-revision policy export. Resolve the candidate locally and require an exact commit-ID match before AGT starts. Include that commit in the report and read component versions from `releases/foundation.json` at that commit.

Compare staged bytes with the recorded digests. Match the export scope, policy ID, and revision against the input record. Use the existing export materializer to preserve manifest and companion bytes; compare staged file digests with the decoded export bytes. If evidence records a loaded policy, require the unchanged `policy/manifest.yaml` reference. Recompute the canonical ACS digest from the complete export and match the declared digest; omit it when there is no export.

### Offline run and report

Prepare the pinned Agent Governance Toolkit (AGT) image before the run. The wrapper starts it by immutable image ID with `--network none`, `--pull never`, and `--log-driver=none`. Start the Docker client with a clean environment and fresh empty `DOCKER_CONFIG`. Mount only staged inputs, read-only. Inside the container, run the pinned `agt --json verify --evidence` executable by absolute path, with a clean environment and finite timeout. Capture bounded stdout and stderr inside the container. Return only approved report fields and fixed diagnostic codes; raw output stays out of the console, report, and Docker logs.

Omitted `--evidence` produces `not_run`. An explicitly supplied missing or rejected input, timeout, malformed output, or AGT error envelope produces `error`. A valid evidence-mode result produces `completed`, including when checks fail. AGT exits `1` for failed checks and execution errors, so classify the JSON envelope before interpreting the exit code. Keep each check outcome and its ACS applicability separate. Label `attestation_hash` as a digest, not a signature. A corrected input or pinned runner produces a new attempt.

### Validation and impact

Test candidate A's input record with candidate B and require rejection before AGT starts. Use dummy host credentials and a dummy credential-bearing Docker proxy setting to verify neither reaches the container. Use marker text on both AGT output streams to confirm raw text reaches neither Docker logs nor the console or report. Test unchanged ACS bytes, digest mismatches, unsafe references, omitted versus missing evidence, timeout, malformed output, valid failed-check JSON, and AGT error JSON; both exit-1 cases must produce different statuses.

Update the testing guide and release runbook. Run focused tests, documentation build, link, drift, diagram, and release checks. No product changeset or version edit is needed.

R4 excludes R1-R3 implementation, UI work, fake legacy fields, alternate policy formats, Python fallback for protected .NET execution, compliance badges, live testing, publication, and deployment.

Use the [reviewed report design](https://github.com/sabbour/agentweaver/issues/2666#issuecomment-7260495088) for pinned dependency and materializer references.
