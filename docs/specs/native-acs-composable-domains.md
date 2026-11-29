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

Parent: #2653. [Native model-use, guardrail, and approval specification](https://github.com/sabbour/agentweaver/blob/v1/docs/specs/native-acs-composable-domains.md#opt-in-model-use-and-guardrails-profile). Depends on #2655 native ACS profile. Target: v1.1.0. The native model gate and one-turn approval have shipped; this issue still tracks migration and rollout.

### Scope

Use canonical native ACS documents for **model/provider-use permission, current guardrail requirements/finding decisions, and approval/unattended requirements**. In-scope legacy fields become same-source facades/read-only projections, never another policy writer.

**Budget has no impact or presence in a policy.** All platform/project/run cost budgets, numeric model/tool/token limits, periods, reserves, accounting/pricing and soft/hard warning/stop settings remain in their current settings/API/CLI/UI and independent owner enforcement. No budget field, rule, fact, module, migration, projection or AGT compatibility/release gate. Do not replace budget settings with a Policy editor or add accounting work to this issue.

### Deliverable

- Model-use permission narrows existing model/provider capabilities and immutable pins. Enabled binding, credential availability and native model availability never override ACS denial. No silent model/provider fallback. Permission is not spend authority; existing independent dispatch/budget guards remain mandatory and do not call ACS to decide budgets.
- Use #2655's supported native manifest/Rego artifact and budget-free host context. No custom policy format or legacy editor fallback. Exact packages/native/linux-x64 container availability remains #2655's rollout gate, with its explicit deferred-rollout fallback.
- The **model-turn user-input gate** is the shipped guardrail stage. Count only individually verified runtime call sites as enforced. Classifiers retain supported stage/content/order and durable withholding. Native policy defines required checks/finding decisions. Optional inactive checks differ from unavailable required checks. Declared output/tool-response stages are separate from runtime enforcement; ordered expansion stays #1928 at its existing v1.4.0 milestone.
- Map only ACS escalation/liftable deny to existing decision owners/inbox. Legacy .NET has RequireApproval, but the current Agentweaver adapter rejects it; do not invent a literal require_approval verdict or a new approval owner. Hard deny never resolves. Reject on_timeout: allow and auto-approve configuration; missing resolver/timeout/error/outage blocks or durably suspends without a long HTTP request or database wait.
- ACS action identity binds COMPLETE policy input. Retain the exact suspended evaluation and owner request binding under existing protected material rules, not raw audit content. If safe exact retention/reconstruction is unavailable, the approval shape stays unsupported. Resolve against that retained evaluation, then check fresh restrictions separately; never replace the approved digest with a rebuilt timestamp-bearing snapshot. Changed action/arguments/approval-bound policy or catalog requires a new owner decision.
- Existing current approver, tenant/project/run, call/request, artifact/revision, expiry and one-time grant checks remain. Approval cannot waive hard policy, containment, grants or independent dispatch guards. Replay/retry cannot repeat an uncertain effect.
- #2666 supplies versioned local prompt/eligible third-party Skills scan evidence; #2667 supplies trust evidence for newly added/updated third-party Skills only. Existing built-in Skills are exempt from these new trust gates, not from normal permission/integrity/containment checks.

### Authorization and attribution

Implement #2653's existing matrix: PlatformAdmin for platform documents; eligible Owner/TenantAdmin for own-project narrowing; Contributor/Viewer read only; exact bound Orchestrator plus owner-issued authority for run decisions. No implicit PlatformAdmin project access or Owner run authority. Lower scopes cannot loosen platform denials, mandatory checks or approval requirements. Accepted run snapshots stay immutable with fresh restrictions before effects. Raw/facade/validate/rollback/preview paths enforce current authority server-side.

The current implementation is ACS-only using existing IDs. AGT has optional AgentMesh identities; adoption and mapping are undecided and outside this scope unless later approved. Use verified human Entra oid/tenant and existing run/agent/role IDs as attributes/audit, per #2655. envelope.agent.id is existing RuntimeOwnerContext.AgentId, not a DID or a human identity alias. Do not infer oid from Broker sub.

### Acceptance checks

- [ ] In-scope native document migration/roundtrip for model-use, current guardrail and approval requirements; no budget/cost/limit input, counter/module or projection. Existing budget settings are unchanged and independent budget no-send behavior still holds after ACS Allow.
- [ ] Model denied despite enabled binding, unsupported capability or later restrictive update; no silent model/provider fallback.
- [ ] Required classifier timeout/unavailable/journal failure withholds; inactive optional check stays distinct. Only source-verified wired stages count as enforced.
- [ ] Native suspend/restart with changed current timestamp and unchanged arguments resolves against retained evaluation, then rechecks fresh authority/restrictions. Wrong action/arguments/source/catalog/approver, expired/replayed grant or later hard denial cannot execute.
- [ ] Missing/stale/wrong-scope approval, role revoke and uncertain-response retry preserve zero-or-one effect. Human approval cannot bypass independent budget guards, but no budget state enters ACS.
- [ ] Full current-role/scoped API matrix, including raw/facade/rollback/preview, accurate existing IDs, inherited reads and no hidden independent in-scope writer.
- [ ] Existing built-in Skills do not need new trust evidence; newly added/updated third-party revisions follow #2667. No score creates role/tool/network permission.

### Docs, changesets and release

Update native examples, model-use/current guardrail/approval boundaries, plain ID context, existing budget-settings exclusion, permissions, migration/recovery and diagrams/source map. Follow docs/authoring. Add changesets for affected Projects/Orchestrator/runtime/shared behavior, not an accounting migration; no manual versions. Run focused existing AGT/action/model/guardrail/decision tests and the small existing independent-budget guard regression where touched, plus required builds/docs/link/drift/diagram checks. Native API acceptance uses the exact self-contained apphost and an approved non-production target. No live acceptance/publication/deployment is claimed or authorized. Preserve existing classifier and decision owners.

The [reviewed source slice](https://github.com/sabbour/agentweaver/issues/2657#issuecomment-6996189905) starts with model and provider narrowing and the existing model-turn user-input gate in a fixture-backed Orchestrator owner path. Leave production composition and writes unchanged. Keep native approval shapes unsupported until the owner can prove exact retained inputs and owner-bound resolution. See the [guardrails and one-turn approval design](https://github.com/sabbour/agentweaver/issues/2657#issuecomment-7096568750).

## Native tools, outbound MCP, and sandbox permissions

### Owner scope answers — 2026-11-09

Use #2655's low-level native ACS evaluation with a typed budget-free projection, NOT a wholesale RuntimeOwnerContext serialization or stock AGT snapshot profile that requires budget counters. Existing budget/cost/numeric-limit settings and no-send owners stay independent; no budget fields/facts/modules/projections or gate migration.

For agent-backed evaluation, envelope.agent.id = RuntimeOwnerContext.AgentId verbatim and session.id = its SessionId. RunId and accepted role/assignment IDs are plain protected attributes. Human actors use verified existing Entra oid/tenant; never derive it from Broker sub. Optional AgentMesh adoption/mapping is undecided and outside this ACS-only scope unless later approved; the new ACS adapter uses the existing runtime AgentId, not the old adapter-internal constant; this does not decide optional AgentMesh adoption. Keep historical receipt identities.

#2655's exact .NET/linux-x64 service/AgentHost image package/native/OPA verification gates rollout. If unavailable, defer the new capability and retain only current verified deployed behavior; no alternate format or permissive fallback, and never v4 against an ACS store.

Existing built-in Skills do not need new trust evidence from #2666/#2667. Only newly added/updated third-party revisions are eligible. Bind classification to owner provenance, not a tool/Skill name or client flag. The exemption must preserve this issue's native call/grant/readonly/source-integrity/containment/network controls. Add focused typed-projection/ID and exemption-versus-ordinary-denial tests; preserve current docs/changeset and actual-transport milestone limits.

### Reviewed ACS amendment: native hooks and MCP findings

Depends on #2655 native ACS profile. Record the pinned Copilot runtime and SDK used for acceptance. See the [AgentHost architecture](https://github.com/sabbour/agentweaver/blob/v1/docs/architecture/agenthost.md#L16-L24).

Do NOT install @microsoft/agent-governance-copilot-cli as-is: its separate policy.json, bundled/minimal defaults and experimental config discovery conflict with one canonical source. Keep discovery disabled. Evaluate ACS inside existing AgentRuntime pre-tool/permission hooks; reuse compatible detectors only where needed. Unsupported callbacks/missing structured facts deny. Preserve readonly/active-turn/call binding, grants/fences/cancellation and durable evidence. Reuse 0.x AGT AND unconditional direct containment, not direct-executor bypasses or old tool-name assumptions.

Use .NET MCP scanner primitives for heuristic poisoning, hidden instructions/Unicode, typosquatting, schema/description drift and cross-server collisions. WithGovernance(IMcpServerBuilder) is an inbound server wrapper, NOT outbound protection. Do not add independent McpGatewayConfig allow/deny/auto-approval writers. Compare metadata BEFORE RegisterTool replaces its fingerprint; persist the accepted connection/server/catalog/tool/schema/description/transport baseline across restarts. Required missing/stale/error scans block relevant admission; optional observations stay Unknown.

v1.1 covers current hooks/catalog evidence, not new remote execution. Actual outbound send/response scanning remains behind #1925/#1929 trusted-call/transport admission at their current v1.4.0 milestone. Skills use content scanners from #2666/#2667, not fake MCP tool definitions. Existing scope guards still apply.

ACS liftable-deny resume retains the exact suspended evaluation/action identity under current protected material rules, then checks fresh restrictions separately. Timestamp/counter changes must not replace the approved digest. Changed action/arguments or approval-bound policy/catalog identity needs a new decision; current hard denial still wins. Coordinate #2657; add suspend/restart/replay/late-tightening tests. Update affected docs/changesets; no new policy engine beyond the reviewed ACS adapter.


### Deliverable

Use canonical native AGT documents for configurable native tool/MCP and sandbox file/exec permissions at real v1 call sites. Do not retain a second tool or sandbox policy format. Policy permission is additional to current grants, call bindings, containment, and provider gates.

- Bind trusted policy facts to exact native tool/action/call ID/active turn/current registration and, for outbound MCP, connection/catalog/tool/transport revision and managed gateway state.
- Preserve existing RuntimeCopilotToolCallAuthorization hook/permission matching, readonly generation restrictions, cancellation, grants/fences, durable evidence, and fresh verification.
- Reuse compatible 0.x SandboxGovernance/SandboxPolicyBackend containment behavior and tests. Keep local canonical path/symlink containment, patch-hunk validation, working-directory checks, mounted workspace and Kata/SDK isolation unconditional. Do not copy direct-executor bypasses or old tool names.
- Policy contains configurable permissions; local validators supply facts and enforce hard bounds. AGT Allow must not skip local checks or justify shell-text parsing as arbitrary-command containment. Unsupported native permission shape, missing structured facts, bypass request, unknown tool, outside root, or evaluator failure denies.
- Remote MCP configuration/discovery/consent is not execution permission. Keep current Identity audience/purpose/consent and Environment gateway/transport authorization. Do not enable a retained but unwired product MCP surface or weaken connection CRUD checks.

### Authorization and audit

Apply #2653's kind/scope/operation matrix with existing roles. PlatformAdmin authors platform policy; eligible Owner/TenantAdmin authors own-project narrowing; Contributor/Viewer read only. PlatformAdmin alone grants no project access; Owner alone grants no run-Orchestrator authority. Run-bound Orchestrator executes accepted snapshots, never edits source. Recheck roles and source restrictions server-side; scoped raw/preview paths must not leak other resources. Link redacted execution evidence to exact canonical source revision/hash and current native request.

### Acceptance and tests

See the [native Policy specification](https://github.com/sabbour/agentweaver/blob/v1/docs/specs/native-acs-composable-domains.md#contracts-and-boundaries).

- [ ] Configurable tool/sandbox permissions originate only from canonical native documents; forms/raw/facades cannot create another writer.
- [ ] Known/unknown tools, wrong tool/action/catalog, call identity mismatch, concurrent callbacks, secondary permission, readonly turns, cancellation, replay after revoke, stale policy/registration/fence, and dependency/evidence failure.
- [ ] File traversal, absolute outside-root, sibling-prefix, symlink escape, multi-hunk escape, missing exec cwd, shell-disabled, bypass flags, unsupported callback shape. AGT Allow cannot bypass each mandatory local check.
- [ ] No credential or raw-content leak in policy evidence/errors. Native effect never begins after denial/required evidence failure.
- [ ] Show that the approved native tool call resumes after restart without repeating the effect. Do not treat offline capability evidence as production recovery.
- [ ] Parameterized platform/project/run authorization includes wrong tenant, dual roles, role revocation, raw export/preview, and API rejection regardless of UI state.
- [ ] State exact tool/MCP/SDK paths and limits actually enforced; do not claim every declared callback/stage or a new inbound product MCP surface.

### Docs, changeset, release

Update native policy examples, tool/MCP/sandbox limits and denial/recovery tasks, relevant runtime architecture/diagrams/source map. Follow docs/authoring and reuse existing guides. Add affected runtime/Orchestrator/Environment/shared-package changesets; no manual versions. Run focused existing RuntimeCopilotToolCallAuthorization, action guard, remote MCP, and containment regressions plus affected builds/docs/link/drift/diagram checks from #2653. Native API acceptance uses the exact self-contained apphost and an approved non-production target. Controlled tests cover the paths listed above. Live containment requires separate, approved acceptance evidence. Target v1.1.0. No new executor, sandbox framework, role system, or additional policy engine beyond the reviewed shared ACS adapter.

The Linux proof requires a separately authorized run on the pinned runtime image with the pinned `strace` tracer. Verify that the native `view` call resumes after restart and runs exactly once. See the [Linux proof requirement](https://github.com/sabbour/agentweaver/issues/2660#issuecomment-7150615864), the [tool policy and approval split](https://github.com/sabbour/agentweaver/issues/2660#issuecomment-7095342957), and the [outbound MCP design](https://github.com/sabbour/agentweaver/issues/2660#issuecomment-7097091611).
