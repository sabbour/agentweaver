# Specification: Composable native ACS domains

**Status:** Implemented in source. Target: v1.1.0.

This specification defines fixed composition profiles for the native ACS
library. The first profile combines reviewed action and platform-network
rules. The second profile also carries exact model-use and Guardrails rules.
The profiles do not activate ACS or add a production Policy source consumer.

## Problem and goals

The finite network profile accepts one reviewed network module and its data.
The action policy uses a separate adapter. A future complete artifact needs a
fixed way to carry both domains without allowing one domain's data or input
facts to affect the other.

The profile must keep unqualified validation and evaluation unchanged. A
caller must select a domain through a typed native-library entrypoint.

## Non-goals

The library accepts only reviewed rule patterns. The service hosts do not
register the `RuntimeNativePolicyGate` source composition. Projects & Config
keeps its current write default. Production enforcement and service topology
remain unchanged. Approval flow support is limited to one exact native
Guardrails escalation and the existing coordinator approval gate.

## Intended behavior and requirements

The `composable-domains-v1` profile fixes the manifest, module bytes, file
paths, policy IDs, and input facts:

| Domain or component | Policy ID or path | Rule |
| --- | --- | --- |
| Actions | `agentweaver_actions`, `policy/actions.rego` | Allows an action ID listed in `data.actions.allowed_action_ids`; otherwise denies. |
| Platform network | `agentweaver_platform_network`, `policy/network.rego` | Uses the existing finite network profile and its validated System catalog. |
| Selector | `agentweaver_domains_v1`, `policy/domains.rego` | Reads the server-selected `domain_id` and invokes only that domain at `pre_model_call`. |
| Actions data | `policy/actions/data.json` | Contains only the closed `allowed_action_ids` schema in `data.actions`. |
| Network data | `policy/data.json` | Contains only the existing finite network data schema. |

The Platform artifact contains exactly the reviewed manifest, three reviewed
Rego modules, and two domain data files. A Project artifact uses the same
manifest and modules but omits `policy/data.json`. Project validation rejects
that file when present. The selector and manifest accept only
`pre_model_call`. The native caller supplies a typed `NativeAcsDomainId`;
evaluation places that selection in the model request. Separate input-fact
allowlists restrict the action and network rules. The selector reads only
the selected `domain_id` and is the only module that calls both domain rules.

`NativeAcsComposableDomainsProfile.Inspect` validates the exact manifest,
module bytes, file closure, data schemas, and complete artifact hash.
`ClassifyChanges` accepts data-only changes and reports which domain data
changed. Changes to the manifest, modules, or file closure fail validation.
`NativeAcsArtifactValidator.ValidateComposed` validates Platform artifacts.
`ValidateComposedProject` validates Project artifacts using the same profile.
`Validate` remains on the existing profile path and rejects composed
artifacts.

`NativeAcsPolicyEvaluator.EvaluateComposedAsync` evaluates the selected domain
only, and accepts `projectScope: true` (alongside
`EvaluateComposedForApprovalAsync` and `ResolveComposedApprovalAsync`) to
validate Project artifacts with `ValidateComposedProject` and reject
`PlatformNetwork`. An unselected domain's default deny does not affect the result.
`EvaluateAsync` keeps its existing behavior. The Environment compiler has
separate composed and composed-System-only candidate methods. Both preserve
the hash of the complete manifest and every file. The existing compiler
entrypoints keep accepting only the finite network profile.

## Opt-in model-use and Guardrails profile

`composable-domains-v2.1` adds six reviewed files for model, Guardrails, and
tool permissions. It keeps the actions and network modules unchanged. The
validator also accepts historical pinned `composable-domains-v2` artifacts with
the exact legacy `tool-permissions.rego` module and its scan-less data shape.
`composable-domains-v3` adds the Skills domain and keeps the existing domain
files unchanged:

| Domain or component | Policy ID or path | Rule |
| --- | --- | --- |
| Model use | `agentweaver_model_use`, `policy/model-use.rego` | Allows only an exact match for model reference, model ID, source mode, provider type and ID, configuration revision, and configuration hash. An explicit deny wins. |
| Model-use data | `policy/model_use/data.json` | Contains a closed list of exact `allow` or `deny` rules. Missing provider fields are represented as `null`; they are not wildcards. |
| Guardrails | `agentweaver_guardrails`, `policy/guardrails.rego` | Requires the ordered `UserInput`/`Text` checks, denies blocked findings, and escalates exact configured findings. |
| Guardrails data | `policy/guardrails/data.json` | Contains exact ordered provider, adapter, schema, and options revisions plus hard blocked and bounded escalation tuples. |
| Tool permissions | `agentweaver_tool_permissions`, `policy/tool-permissions.rego` | Matches the exact SDK or reviewed remote tool, owner action, callback phase, permission kind, capabilities, and required Remote MCP scan results. |
| Tool-permission data | `policy/tool_permissions/data.json` | Contains the closed set of tool permission rules and the Remote MCP required-check and risk-threshold list. |
| Skills | `agentweaver_skills`, `policy/skills.rego` | Allows an owner-verified built-in exemption or an exact server-owned score at or above the policy threshold when required evidence is complete. |
| Skills data | `policy/skills/data.json` | Contains only `schemaVersion`, `minimumScore`, and `requireCompletedEvidence`. |
| Selector | `agentweaver_domains_v2`, `policy/domains.rego` | Selects one of the domains at `pre_model_call`. |

The tool-permission data keeps `create` and `edit` as separate names:

```json
{"remote_mcp_scan_requirements":[
  {"check_id":"mcp.accepted-baseline-drift","required":false,"maximum_risk_score":100}
],"rules":[
  {"tool_name":"view","action_id":"tool.read","phase":"invocation","permission_kind":null,"read_access":true,"write_access":false,"shell_access":false},
  {"tool_name":"view","action_id":"tool.read","phase":"permission","permission_kind":"read","read_access":true,"write_access":false,"shell_access":false},
  {"tool_name":"edit","action_id":"tool.write","phase":"invocation","permission_kind":null,"read_access":false,"write_access":true,"shell_access":false}
]}
```

Remote MCP policies add the required checks and their maximum risk scores at
the data root. The default policy requires poisoned-description, hidden
Unicode, look-alike-name, and cross-server-collision checks at score `0`.
Baseline drift is an optional observation:

```json
{"remote_mcp_scan_requirements":[
  {"check_id":"mcp.poisoned-description","required":true,"maximum_risk_score":0},
  {"check_id":"mcp.hidden-instructions-unicode","required":true,"maximum_risk_score":0},
  {"check_id":"mcp.lookalike-name","required":true,"maximum_risk_score":0},
  {"check_id":"mcp.cross-server-collision","required":true,"maximum_risk_score":0},
  {"check_id":"mcp.accepted-baseline-drift","required":false,"maximum_risk_score":100}
]}
```

Remote tool facts bind the exact reviewed snapshot, gateway descriptor and
enforcement generation, transport options, and owner scan evidence. A failed,
missing, stale, errored, or required `Unknown` check denies. Optional
observations remain `Unknown` without changing the decision.

Tool permission facts do not carry command text, file contents, credentials,
or display diffs. The runtime supplies exact bounded identity and digest fields.
Workspace containment is a separate local check and always runs for SDK file
and shell callbacks.

The unified profile rejects unknown fields, duplicate keys and rules, additional
files, changed templates, unsupported stages, free-form approval settings, and
budget facts. Guardrails data may add the bounded
`guardrails-escalation-v1` rule. A rule names one exact normalized
check/code/severity tuple. Hard blocked findings win over escalation. A
non-blocked escalated finding produces a native `Escalate` verdict.

The native `PolicyInput` adds the owner-verified `turn_id` and exact
lower-case SHA-256 `arguments_digest`. It never adds prompt bytes. The
`ApprovalResolver` must bind the retained input and native approval handle.
Changed turn or digest values reject resolution. `require_approval`,
auto-approval, and `on_timeout: allow` are invalid profile data. The profile
accepts no unattended approval mode. It accepts an empty Guardrails check list.
The Orchestrator treats that list as inactive. Projects & Config uses the
greater Platform and Project Skills
score threshold. A completed-evidence requirement in either scope remains in
force. Capability declarations stay as Skill requests; they do not become ACS
permissions.

The runtime source boundary reads accepted and current Policy snapshots. Tool
callbacks use the current Platform and Project revisions as the retained
invocation snapshot. The gate independently validates and evaluates every
applicable revision. Its admission binding records each scope, Policy ID,
revision, and complete artifact hash with the exact request and registration
hashes. Verification fails when that binding changes or when a secondary
permission does not match its retained invocation. The gate does not substitute
a different model or provider.

The existing Guardrails resolver still owns provider registration, adapter and
options matching, resource pins, and classifier execution. When the native
composition is present, native Guardrails policy owns normalized finding
decisions. Independent action policy, model permission, dispatch authorization,
budgets, and current-authority checks remain active. A denied, unavailable,
stale, revoked, or mismatched native result prevents the model send.

An escalation first saves the owner turn ID, operation ID, argument digest,
policy-input digest, and retained native evaluation. The Orchestrator then opens
one idempotent coordinator approval request. Replays recover that record before
opening another request. A different pending gate returns a collision. After an
exact approval receipt arrives, the retry resolves the retained native
evaluation, checks current authority and restrictions, and consumes the handoff
once. The handoff does not authorize another operation or a sibling turn.

## Contracts and boundaries

`Agentweaver.Policy.Acs` owns the profile, its validation, domain selection,
and native evaluation. Environment owns composed egress-candidate compilation.
Projects & Config uses Project-scoped validation for submitted artifacts.
That route does not create a Policy write or an admitted enforcement snapshot.
The Project network domain is not selected. A future consumer must select
Platform network from the Platform scope and apply hard-deny precedence.
The current evaluator rejects a Project artifact with omitted network data.

The conservative owner defaults are:

1. Use fixed reviewed rule patterns. Do not accept authored rules or share
   data between domains.
2. Register the runtime source and admission store with the runtime owner.
   A missing evaluator, source, or binding denies native tool callbacks.

The owner can override these defaults before later domain additions.

## Failure and recovery

| Condition | Result |
| --- | --- |
| Wrong manifest, module bytes, paths, or data schema | Validation fails with diagnostics. |
| Artifact hash does not cover the supplied bytes | Validation fails with `artifact_hash`. |
| Unsupported domain or intervention point | Evaluation returns `domain_intervention_point_unsupported`. |
| Missing, invalid, or unavailable native/OPA dependency | Evaluation returns an error; it never allows. |
| Invalid selected-domain facts | The selected policy follows its existing deny or validation behavior. |
| Cleanup fails after evaluation | The evaluator returns an error, including after an allow or deny. |
| Invalid data-only update | Classification rejects the artifact; no candidate is produced. |
| Native Policy denies, errors, or changes revision | Runtime admission or verification fails before the model send or native tool effect. |

Correct the artifact or dependency and retry validation. No state changes during
validation, evaluation, or candidate compilation.

## Acceptance and validation

| Criterion | How to verify | State |
| --- | --- | --- |
| Exact profile and isolated domain schemas | Policy ACS unit tests | Implemented |
| Selected decisions ignore the other domain's deny | `ComposedNativeSelectorKeepsDomainDecisionsIndependent` with Linux native ACS and pinned OPA | Required in Linux CI |
| Existing finite-network entrypoints reject composed artifacts | Validator and Environment compiler tests | Implemented |
| Full source hash survives normal and System-only candidate compilation | Environment compiler tests | Implemented |
| Exact model/provider tuple and Guardrails result | `UnifiedNativeModelAndGuardrailsDecisionsAreHashBound` and `RuntimeNativePolicyGateTests.NativePolicyBlocksEveryWithheldModelSendAndBindsRevision` | Required in Linux CI |
| Retained native approval binds exact turn and arguments | `NativeGuardrailsEscalationRetainsExactTurnAndDigestAcrossApprovalResolution` | Required in Linux CI |
| Documentation and source-map coverage | Docs build, link, and drift checks | Candidate validation |

The `native-acs` CI shard runs on Ubuntu, verifies OPA 0.70.0 against the
locked SHA-256, and fails if a required native test is skipped or does not
pass. A Windows skip is not acceptance evidence.

## Rollout and compatibility

Production registers the runtime Policy source and admission store. Native tool
callbacks use the composed profile before owner approval release. No API route
accepts a new Policy form, and no Policy write is added. Existing unqualified
APIs retain their current profile behavior.

## Open questions and decisions

Activation needs the separately approved exact-scope Policy source, durable
admission fence, owner receipt link, and compatible native assets. Approval
syntax is accepted only when the pinned Linux native resolver test passes.

## Native model use, guardrails, and approvals

Parent: #2653. [Native model-use, guardrail, and approval specification](https://github.com/sabbour/agentweaver/blob/v1/docs/specs/native-acs-composable-domains.md#opt-in-model-use-and-guardrails-profile). Depends on #2655 native ACS profile. Target: v1.1.0.

**Status:** The #2657 G1 model-use gate (`73f5d66bd`) and one-turn `model.turn`
approval (#3002) have shipped. Migration and rollout remain tracked by #2657.

### Scope

Use canonical native ACS documents for **model/provider-use permission, current guardrail requirements/finding decisions, and approval/unattended requirements**. In-scope legacy fields become same-source facades or read-only projections, never another policy writer.

Budgets remain outside Policy and retain their independent enforcement. See the
canonical [#2653](https://github.com/sabbour/agentweaver/issues/2653) budget
rules.

### Deliverable

- **Shipped:** G1 model-use permission narrows existing model/provider
  capabilities and immutable pins. Binding, credentials, or native model
  availability cannot override an ACS deny, and the runtime performs no silent
  fallback. Permission is not spend authority; existing dispatch and budget
  guards remain mandatory.
- Use [#2655](https://github.com/sabbour/agentweaver/issues/2655)'s supported
  native artifact and rollout gate. Do not add a custom format or permissive
  legacy fallback.
- **Shipped:** The `model.turn` user-input guardrail stage. Count only
  individually verified runtime call sites as enforced. Native policy defines
  required checks and finding decisions; an optional inactive check stays
  distinct from an unavailable required check. Output and tool-response
  enforcement remains #1928 at the v1.4.0 milestone.
- **Shipped for `model.turn`:** Route only ACS escalation or liftable deny to
  existing decision owners. Do not invent a `require_approval` verdict or a
  new owner. Hard deny never resolves. Reject `on_timeout: allow` and
  auto-approval. A resolver, timeout, journal, or availability failure blocks
  or durably suspends without a long HTTP or database wait.
- The canonical approval-resume contract binds the complete policy input,
  retains the exact suspended evaluation and owner-request binding, and
  resolves against that evaluation before checking fresh restrictions. Do not
  replace the approved digest with a rebuilt timestamp-bearing snapshot.
  Changed action, arguments, approval-bound policy, or catalog requires a new
  decision. If safe exact retention is unavailable, reject the approval shape.
- Existing approver, tenant/project/run, call/request, artifact/revision,
  expiry, and one-time grant checks remain. Approval cannot waive hard policy,
  containment, grants, or dispatch guards. Replay or retry cannot repeat an
  uncertain effect.
- #2666 and #2667 define Skills evidence and trust rules. Their built-in
  exemption never removes normal permission, integrity, containment, or
  network checks.

### Authorization and attribution

Apply the [#2653](https://github.com/sabbour/agentweaver/issues/2653) role and
scope matrix. Lower scopes cannot loosen Platform denials, mandatory checks,
or approval requirements. Accepted run snapshots stay immutable with fresh
restrictions before effects. Raw, facade, validate, rollback, and preview
paths enforce current authority server-side.

Use the existing ACS identities and the [#2655](https://github.com/sabbour/agentweaver/issues/2655)
identity rules. `envelope.agent.id` is
`RuntimeOwnerContext.AgentId`, not a DID or human identity alias. Do not infer
an Entra object ID from Broker `sub`. AgentMesh adoption and mapping remain
outside this scope.

### Acceptance checks

- [ ] In-scope native document migration/roundtrip for model-use, current guardrail and approval requirements; no budget/cost/limit input, counter/module or projection. Existing budget settings are unchanged and independent budget no-send behavior still holds after ACS Allow.
- [x] Model denied despite enabled binding, unsupported capability or later restrictive update; no silent model/provider fallback.
- [x] Required classifier timeout, unavailability, or journal failure withholds the turn; an inactive optional check stays distinct. Only source-verified wired stages count as enforced.
- [x] For `model.turn`, suspend/restart with a changed current timestamp and unchanged arguments resolves against the retained evaluation, then rechecks fresh authority and restrictions. Wrong action, arguments, source, approver, expired or replayed grant, or later hard denial cannot execute.
- [x] Missing, stale, or wrong-scope approval, role revocation, and uncertain-response retry preserve zero-or-one effect. Human approval cannot bypass independent budget guards, and no budget state enters ACS.
- [ ] Full current-role/scoped API matrix, including raw/facade/rollback/preview, accurate existing IDs, inherited reads and no hidden independent in-scope writer.
- [ ] Existing built-in Skills do not need new trust evidence; newly added/updated third-party revisions follow #2667. No score creates role/tool/network permission.

### Docs, changesets and release

Update affected native examples, boundaries, migration and recovery text, and
the source map. Add changesets without manual versions. Run the focused
model, Guardrail, decision, budget-guard, build, docs, link, and diagram
checks. Preserve existing classifier and decision owners. No live acceptance,
publication, or deployment is claimed or authorized.

The [reviewed source slice](https://github.com/sabbour/agentweaver/issues/2657#issuecomment-6996189905)
and [Guardrails and one-turn approval design](https://github.com/sabbour/agentweaver/issues/2657#issuecomment-7096568750)
document the shipped G1 and one-turn `model.turn` approval. Tool-call approval
is separate #2660 T2b work.

## Native tools, outbound MCP, and sandbox permissions

**Status:** #2660 T1 (#2930), T2a (#3001), and T3 (#3003) have shipped. T2b
is the remaining implementation slice: exact native-call approval resume after
restart, with the pinned Linux `strace` proof as its gate. Source-check items
listed below remain open separately. Production continuation stays disabled
until the T2b gate passes.

### Owner scope answers — 2026-11-09

Use #2655's low-level native ACS evaluation with a typed, budget-free
projection. Do not serialize `RuntimeOwnerContext` wholesale or use a stock
AGT snapshot profile. Budget settings and no-send owners remain outside ACS.

Apply the [#2655](https://github.com/sabbour/agentweaver/issues/2655) identity
contract. The new ACS adapter uses the existing runtime AgentId, not the old
adapter-internal constant, and preserves historical receipt identities.

Use the #2655 image, package, native ACS, and OPA verification gate. Do not
allow an alternate format or permissive fallback.

For the #2666/#2667 Skills exemption, bind classification to owner provenance,
not a tool or Skill name or client flag. The exemption does not remove call,
grant, read-only, integrity, containment, or network controls.

### Reviewed ACS amendment: native hooks and MCP findings

Depends on #2655 native ACS profile. Record the pinned Copilot runtime and SDK
used for acceptance. See the [AgentHost architecture](https://github.com/sabbour/agentweaver/blob/v1/docs/architecture/agenthost.md#L16-L24).

**Shipped:** T1 and T2a evaluate ACS in existing AgentRuntime pre-tool and
permission hooks. Do not install `@microsoft/agent-governance-copilot-cli`:
its separate `policy.json` and configuration discovery would create another
policy writer. Unsupported callbacks or missing structured facts deny.
Preserve read-only, active-turn, call, grant, cancellation, fence, and durable
evidence checks, plus unconditional direct containment.

**Shipped:** T3 uses .NET MCP scanner primitives and persists the accepted
outbound metadata baseline. `WithGovernance(IMcpServerBuilder)` is inbound
protection, not outbound protection. Do not add independent
`McpGatewayConfig` allow, deny, or approval writers. Compare metadata before
`RegisterTool` replaces its fingerprint. Missing, stale, or errored required
scans block admission; optional observations remain `Unknown`.

v1.1 covers current hooks and catalog evidence, not new remote execution.
Actual outbound send and response scanning remains behind #1925 and #1929 at
the v1.4.0 milestone. Skills use the #2666/#2667 content scanners, not fake
MCP tool definitions.

T2b follows the canonical exact-input approval-resume contract in the #2657
section above. Current hard denial still wins. Its acceptance gate is the
pinned restart and `strace` proof below.

### Deliverable

Use canonical native AGT documents for configurable native tool, MCP, and
sandbox file or exec permissions at real v1 call sites. Do not retain a second
tool or sandbox format. Policy permission is additional to grants, call
bindings, containment, and provider gates.

- **Shipped:** Bind trusted facts to the exact native tool, action, call ID,
  active turn, and registration. For outbound MCP, also bind the connection,
  catalog, tool, transport revision, and gateway state.
- **Shipped:** Preserve `RuntimeCopilotToolCallAuthorization` matching,
  read-only restrictions, cancellation, grants, fences, durable evidence, and
  fresh verification.
- **Shipped:** Keep path and symlink containment, patch-hunk validation,
  working-directory checks, mounted-workspace isolation, and Kata or SDK
  isolation unconditional. Do not add direct-executor bypasses or old
  tool-name assumptions.
- **Shipped:** Policy holds configurable permissions; local validators supply
  facts and enforce hard bounds. ACS `Allow` cannot skip local checks.
  Unsupported shape, missing facts, bypass requests, unknown tools, paths
  outside the root, or evaluator failure deny.
- **Shipped:** Remote MCP configuration, discovery, or consent is not
  execution permission. Keep Identity and Environment authorization, and do
  not enable an unwired product MCP surface.

### Authorization and audit

Apply the [#2653](https://github.com/sabbour/agentweaver/issues/2653)
kind, scope, and operation matrix. A run-bound Orchestrator executes accepted
snapshots and never edits source. Recheck roles and source restrictions
server-side. Scoped raw and preview paths must not leak other resources. Link
redacted execution evidence to the exact canonical revision, hash, and native
request.

### Acceptance and tests

The baseline checks below cover T1, T2a, and T3. The final item is the canonical
T2b gate. The role/API matrix and path/limit claims require source checks before
completion.

- [x] Configurable tool and sandbox permissions originate only from canonical native documents; forms, raw APIs, and facades cannot create another writer.
- [x] Known and unknown tools, wrong tool, action, or catalog, call-identity mismatch, concurrent callbacks, secondary permission, read-only turns, cancellation, stale policy, registration or fence, and dependency or evidence failure deny as required.
- [x] File traversal, outside-root paths, sibling-prefix paths, symlink escape, multi-hunk escape, missing exec working directory, disabled shell, bypass flags, and unsupported callback shapes fail closed. ACS `Allow` cannot bypass each local check.
- [x] Policy evidence and errors do not leak credentials or raw content. A native effect does not begin after denial or required evidence failure.
- [ ] **Open T2b gate:** On the pinned Linux runtime image, use the pinned
  `strace` tracer to prove that the exact approved native `view` call resumes
  after restart and runs exactly once. Production continuation stays disabled
  (`ContinuePendingWork = false`) until this proof passes. See the
  [Linux proof requirement](https://github.com/sabbour/agentweaver/issues/2660#issuecomment-7150615864),
  [tool policy and approval split](https://github.com/sabbour/agentweaver/issues/2660#issuecomment-7095342957),
  and [outbound MCP design](https://github.com/sabbour/agentweaver/issues/2660#issuecomment-7097091611).
  Offline capability evidence is not production recovery.

Source checks:

- Apply the parameterized platform/project/run authorization checks from
  [#2655](https://github.com/sabbour/agentweaver/issues/2655). Preview,
  rollback, and inherited-route coverage remain unresolved.
- State only the exact tool, MCP, and SDK paths and limits verified in source.
  Do not claim every declared callback, every stage, or a new inbound product
  MCP surface.

### Docs, changeset, release

Update affected examples, tool/MCP/sandbox limits, denial and recovery tasks,
runtime architecture, diagrams, and the source map. Add affected changesets
without manual versions. Run focused tool authorization, action guard, remote
MCP, containment, build, docs, link, and diagram checks. Live containment needs
separate, approved acceptance evidence. No new executor, sandbox framework,
role system, or policy engine is in scope beyond the reviewed ACS adapter.
