# Specification: Composable native ACS domains

Combine Policy domains in one artifact without mixing their rules or inputs.
For v1.1.0, use fixed profiles in the native Agent Control Specification (ACS)
library. The first combines reviewed action and platform-network rules. The
second also includes exact model-use and Guardrails rules. Neither enables
production enforcement or adds a production Policy consumer.

## Problem and goals

The finite network profile accepts one reviewed network module and its data.
The action policy uses a separate adapter. A future complete artifact needs a
fixed way to carry both domains without allowing one domain's data or input
facts to affect the other.

Keep validation and evaluation unchanged when a caller does not select a
domain. To select a domain, the caller uses the typed native library method.

## Non-goals

The library accepts only reviewed rule patterns. Adding a composition
profile does not activate production enforcement or change service topology.
Projects & Config keeps its current write default. Approval flow support is
limited to one exact native Guardrails escalation and the existing
coordinator approval gate.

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
Changes from the accepted tool metadata are an optional observation:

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
budget facts. Guardrails data supports the optional, bounded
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
opening another request. A different pending gate returns a collision. Retrying
the same owner turn and operation ID with a different argument digest fails with
`runtime_native_policy_approval_binding_changed`. After an exact approval receipt
arrives, the retry resolves the retained native evaluation, checks current
authority and restrictions, and consumes the handoff once. The handoff does not
authorize another operation or a sibling turn.

When an approved turn reaches a hard Copilot credit cap at native turn begin,
`RuntimeNativeCreditDenialReceipt` and `RuntimeObservationV2Fact` record
`ApprovalOperationId`, `ApprovalRequestId`, `ApprovalSubjectId`, and
`ApprovalStateVersion` alongside `DispatchId` and the sealed denial and no-send
hashes. Unapproved turns omit those optional fields.

## Contracts and boundaries

`Agentweaver.Policy.Acs` owns the profile, its validation, domain selection,
and native evaluation. Environment owns composed egress-candidate compilation.
Projects & Config uses Project-scoped validation for submitted artifacts.
That route validates artifacts without writing Policy or admitting an
enforcement snapshot.
The Project network domain is not selected. A future consumer must select
Platform network from the Platform scope and apply hard-deny precedence.
The current evaluator rejects a Project artifact with omitted network data.

The conservative owner defaults are:

1. Use fixed reviewed rule patterns. Do not accept authored rules or share
   data between domains.
2. For runtime activation, register the Policy source and admission store with
   the runtime owner. A missing evaluator, source, or binding denies native
   tool callbacks.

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

Activation needs the separately approved exact-scope Policy source, durable
admission fence, owner receipt link, and compatible native assets. When
activating production enforcement, register the runtime Policy source and
admission store. Native tool callbacks must use the composed profile before
the owner releases approval. Accept approval syntax only after the pinned
Linux native resolver test passes.

Add no Policy forms or writes. Keep the default API profile behavior.

## Native model use, guardrails, and approvals

See [spend and runtime limits](#spend-and-runtime-limits) for what an
approval cannot override.

For v1.1.0, use the [bounded native Policy profile](./canonical-acs-policy-api-source-slice.md#native-image-authorization-and-migration-requirements).
Reuse the current model-use gate and one-turn `model.turn` approval.
Migration and rollout remain open.

### Scope

Use canonical native ACS documents for **model/provider-use permission, current guardrail requirements/finding decisions, and approval/unattended requirements**. In-scope legacy fields become same-source facades or read-only projections, never another policy writer.

Budgets remain outside Policy and retain their independent enforcement. See the
[Policy budget boundary](./canonical-acs-policy-api-source-slice.md#non-goals).

### Deliverable

- Model-use permission narrows existing model/provider
  capabilities and immutable pins. Binding, credentials, or native model
  availability cannot override an ACS deny, and the runtime performs no silent
  fallback. Permission is not spend authority; existing dispatch and budget
  guards remain mandatory.
- Use the [native artifact and exact-image rollout gate](./canonical-acs-policy-api-source-slice.md#native-image-authorization-and-migration-requirements). Do not add a custom format or permissive
  legacy fallback.
- Apply Guardrails at the `model.turn` user-input stage. Count only
  individually verified runtime call sites as enforced. Native policy defines
  required checks and finding decisions; an optional inactive check stays
  distinct from an unavailable required check. Output and tool-response
  [enforcement](https://github.com/sabbour/agentweaver/issues/1928) remains in v1.4.0.
- For `model.turn`, route only ACS escalation or liftable deny to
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
- Use the [Skill scan evidence rules](./canonical-acs-policy-api-source-slice.md#static-governance-checks-and-optional-release-report)
  and [third-party trust rules](https://github.com/sabbour/agentweaver/issues/2667). Their built-in
  exemption never removes normal permission, integrity, containment, or
  network checks.

### Authorization and attribution

Apply the [Policy role and scope matrix](./canonical-acs-policy-api-source-slice.md#authorization). Lower scopes cannot loosen Platform denials, mandatory checks,
or approval requirements. Keep accepted run snapshots immutable and apply
current restrictions before effects. Enforce current authority on the
server for raw, facade, and validation paths. The same rule applies to any
future rollback or preview path.

Use the [existing ACS identities](./canonical-acs-policy-api-source-slice.md#identity-and-typed-evaluation). `envelope.agent.id` is
`RuntimeOwnerContext.AgentId`, not a DID or human identity alias. Do not infer
an Entra object ID from Broker `sub`. AgentMesh adoption and mapping remain
outside this scope.

### Acceptance checks

- Deny a model action despite an enabled binding. Verify zero model sends
  and no fallback to another provider.
- Time out a required classifier or fail its evidence write. Verify that
  the turn does not send and an inactive optional check stays distinct.
- Suspend `model.turn`, then resume after restart. Resolve the saved action
  against the original approval, then check current authority and rules.
  Try a different action, wrong scope, expired grant, replayed approval and
  later hard denial. Verify zero sends for each.
- Approve an otherwise eligible turn after it reaches a hard cap. Reuse the
  exact approved-turn no-send observation from the Copilot-credit limit case;
  the Policy approval receipt must match that denied turn and dispatch.
  Without that link, keep approved-turn evidence `Blocked`; do not run
  another turn for the same result. A soft warning alone does not stop the
  next turn.

## Spend and runtime limits

`runLimits.spendBudgets` remains product configuration. Each budget limits
one meter source and unit at run, agent, or project scope. A project
period includes its start and excludes its end. A project configuration
can narrow, but cannot remove or widen, a platform budget.

- When committed priced spend reaches a soft limit, record one notification
  per budget bucket, accounting period and budget revision. A soft limit
  does not block dispatch.
- A hard spend limit blocks dispatch when committed priced spend plus
  outstanding exposure plus the new dispatch's reserve **exceeds** the
  limit. Exactly equal exposure fits. Unpriced usage in the bucket and
  missing or stale spend evidence block dispatch under a hard spend limit.
- The separate Copilot credit guard blocks the next model send when observed
  credits **equal or exceed** its hard cap. An admitted turn can finish
  above the cap. Under a hard cap, an unpriced quote or unpriced whole-run
  usage blocks the next send. So does an earlier dispatch in the same root
  session that is sending, awaiting accounting, or indeterminate.
  A Policy allow or approval grants no additional credit,
  spend, tool reservations or model turn reservations.

See the [spend admission code](../../services/orchestrator/Agentweaver.Orchestrator/SpendBudgetExposureStore.cs),
[credit guard](../../services/orchestrator/Agentweaver.Orchestrator/RuntimeUsageSourceStore.cs),
and [budget configuration](../guide/configure-providers.md#spend-budget-rules).

## Native tools, outbound MCP, and sandbox permissions

Native recovery sets `ContinuePendingWork = false`: reopening a session restores
committed conversation history and saved tool results through the existing
recovery path, and leaves pending native reads stopped. It does not reuse the
interrupted request or its approval.

When the run can accept a new message, the user can ask for the read again.
Keep the existing blocked or indeterminate status when recovery or accounting
still prevents a new message.

Treat the next read as new work: apply current Policy, owner permission, and
workspace checks, and ask for a new approval where the existing permission path
requires one. A denial stays a denial. For outbound MCP, reuse the current
catalog checks.

### Shared policy controls

Use low-level native ACS evaluation with a typed, budget-free
projection. Do not serialize `RuntimeOwnerContext` wholesale or use a stock
AGT snapshot profile. Budget settings and no-send owners remain outside ACS.

Apply the [native identity contract](./canonical-acs-policy-api-source-slice.md#identity-and-typed-evaluation).
Use the existing runtime AgentId, not a constant from the adapter. Preserve
historical receipt identities.

Use the [exact-image verification gate](./canonical-acs-policy-api-source-slice.md#package-and-exact-image-verification-gate). Do not
allow an alternate format or permissive fallback.

For the built-in Skill exemption, bind classification to owner provenance,
not a tool or Skill name or client flag. The exemption does not remove call,
grant, read-only, integrity, containment, or network controls.

### Native hooks and MCP findings

Use the bounded native Policy profile. Record the pinned Copilot runtime and
software development kit (SDK) used for acceptance. See the
[AgentHost architecture](../architecture/agenthost.md).

Evaluate ACS in existing AgentRuntime pre-tool and permission hooks. Do not install `@microsoft/agent-governance-copilot-cli`:
its separate `policy.json` and configuration discovery would create another
policy writer. Unsupported callbacks or missing structured facts deny.
Preserve read-only, active-turn, call, grant, cancellation, fence, and durable
evidence checks, plus unconditional direct containment.

Use .NET MCP scanner primitives and persist the accepted outbound metadata
for comparison. `WithGovernance(IMcpServerBuilder)` is inbound
protection, not outbound protection. Do not add independent
`McpGatewayConfig` allow, deny, or approval writers. Compare metadata before
`RegisterTool` replaces its fingerprint. Missing, stale, or errored required
scans block admission; optional observations remain `Unknown`.

v1.1 covers current hooks and catalog evidence, not new remote execution.
Actual outbound send and response scanning requires the v1.4.0
[trusted-call](https://github.com/sabbour/agentweaver/issues/1925) and
[transport admission](https://github.com/sabbour/agentweaver/issues/1929) work.
Scan Skills as content, not as MCP tool definitions.

After a restart, treat a new native tool call as fresh work under current
Policy, owner permission, and workspace checks, and ask for a new approval
where the existing permission path requires one. Do not reuse an interrupted
request or its approval. Current hard denial still wins.

### Deliverable

Use canonical native AGT documents for configurable native tool, MCP, and
sandbox file or exec permissions at real v1 call sites. Do not retain a second
tool or sandbox format. Policy permission is additional to grants, call
bindings, containment, and provider gates.

- Bind trusted facts to the exact native tool, action, call ID,
  active turn, and registration. For outbound MCP, also bind the connection,
  catalog, tool, transport revision, and gateway state.
- Preserve `RuntimeCopilotToolCallAuthorization` matching,
  read-only restrictions, cancellation, grants, fences, durable evidence, and
  fresh verification.
- Keep path and symlink containment, patch-hunk validation,
  working-directory checks, mounted-workspace isolation, and Kata or SDK
  isolation unconditional. Do not add direct-executor bypasses or old
  tool-name assumptions.
- Policy holds configurable permissions; local validators supply
  facts and enforce hard bounds. ACS `Allow` cannot skip local checks.
  Unsupported shape, missing facts, bypass requests, unknown tools, paths
  outside the root, or evaluator failure deny.
- Remote MCP configuration, discovery, or consent is not
  execution permission. Keep Identity and Environment authorization, and do
  not enable an unwired product MCP surface.

### Authorization and audit

Apply the [Policy authorization matrix](./canonical-acs-policy-api-source-slice.md#authorization)
for each kind, scope, and operation. A run-bound Orchestrator executes accepted
snapshots and never edits source. Recheck roles and source restrictions
server-side. Scoped raw paths and any future preview path must not leak other resources. Link
redacted execution evidence to the exact canonical revision, hash, and native
request.

### Acceptance and tests

Checked cases cover the tool and catalog controls already in use.
Before marking this work complete, verify all requirements for fresh tool
requests after restart, roles, paths, and limits.

- [x] Configurable tool and sandbox permissions originate only from canonical native documents; forms, raw APIs, and facades cannot create another writer.
- [x] Known and unknown tools, wrong tool, action, or catalog, call-identity mismatch, concurrent callbacks, secondary permission, read-only turns, cancellation, stale policy, registration or fence, and dependency or evidence failure deny as required.
- [x] File traversal, outside-root paths, sibling-prefix paths, symlink escape, multi-hunk escape, missing exec working directory, disabled shell, bypass flags, and unsupported callback shapes fail closed. ACS `Allow` cannot bypass each local check.
- [x] Policy evidence and errors do not leak credentials or raw content. A native effect does not begin after denial or required evidence failure.
- Controlled source check: verify that recovery keeps
  `ContinuePendingWork = false`, restores saved material, sends no
  continuation request for old work, rejects a stale callback from an
  interrupted `view` call, and checks fresh allow and denial under current
  Policy, owner permission, and workspace checks.
- Deployed acceptance on [#2714](https://github.com/sabbour/agentweaver/issues/2714):
  observe in a real runtime that restarting with a pending native `view` call
  performs zero physical reads and produces no duplicate saved result for the
  interrupted request, keeps saved results without reading again, and reads the
  target when an allowed new request runs.

Source checks:

- Apply the parameterized platform/project/run authorization checks from
  the [Policy authorization checks](./canonical-acs-policy-api-source-slice.md#authorization). Preview,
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
