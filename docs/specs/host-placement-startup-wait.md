# Specification: wait for the same Host during first start

**Status:** Reviewed for implementation.

This specification defines the v1.1.1 runtime-startup placement contract and
the proposed budget amendment for a Host that waits for a cold Kata node.

## Problem and goals

First start currently stops when the same owned Sandbox Pod has no address or the
Host is not listening yet. Keep one placement request open until the exact Pod is
live, without changing ownership, authorization, or identity checks.

## Non-goals

The wait does not replace the Host, retry registration or bootstrap, relax
authentication, add provider actions, or change later startup phase limits.

## Intended behavior and requirements

- Orchestrator sends one placement POST for each root or child first start.
- The placement portion has a 1,030-second linked request deadline that starts
  before Orchestrator saves the placement step. This is the configured
  600-second workspace provision ceiling, the approved 420-second placement
  phase ceiling (`Scheduled` 300 + `ImageReady` 90 + `Started` 30), and the
  existing 10-second liveness request allowance. The deadline is not restarted
  after provisioning.
- After Orchestrator validates the placement receipt, registration, bootstrap,
  activation, and readiness use a separate fresh 600-second linked request
  deadline. A root or child first start sends one placement POST and one
  activation request.
- Root retirement replay and ready replay keep a separate linked 180-second
  request deadline. Neither replay consumes either first-start placement window.
- Environment provisions once, then polls one current owned Sandbox and Pod
  observation at a time.
- The same Sandbox and Pod remain pending while the Pod lacks an address or the
  scheduled, image-ready, or started phases are incomplete.
- Environment's provider evaluates placement with the Scheduled, ImageReady,
  and Started phases in that order. A later placement phase cannot replace
  missing earlier evidence.
- The placement total budget uses elapsed time while Started is absent. Once
  valid Scheduled, ImageReady, and Started evidence exists, the total
  comparison uses the actual Started timestamp. The exact deadline is allowed.
- After timely valid Started evidence, endpoint discovery and Pending state do
  not fail because Configured, Ready, Host-only phase deadlines, or later
  elapsed time pass. Environment does not call that observation ready.
- Pod failure, invalid timestamps, missing required placement evidence, or a
  late observed placement phase still fails. A failed Pod does not produce an
  endpoint.
- After the started phase, Environment retries a refused `/health/live` connection.
- Environment releases the owner lock before sleep and health requests, and
  performs a fresh exact placement comparison before success.
- Cancellation reaches provisioning, lock acquisition, reads, waits, probes, and
  the final comparison.
- Endpoint-bearing fresh-start bootstrap and profile reads
  (`GetBootstrapContextAsync` and `ResolveCurrentProfileAsync` without
  checkpoint recovery or workspace resume) opt in to `AllowPodStatusReread` on
  `SandboxDescribeRequest`.
- When the final Pod read during an opted-in read shows a changed
  `resourceVersion` while the Pod UID, positive generation, specification,
  ownership, Service selector labels, deletion state, and IP address remain
  unchanged, the provider discards the old observation and repeats the full
  check within the existing five-second wait and caller cancellation.
- Across status-reread retries, the provider pins the original Sandbox UID, Pod
  UID, positive generation, Pod specification, and verified runtime endpoint
  (including Service UID), and returns evidence only from the successful full
  reread.

## Contracts and boundaries

Environment owns placement readiness. It keeps the current checks for owner
authority, network generation, workspace, isolation, Service, endpoint, lease,
and placement startup budgets. AgentHost owns Configured and Ready evidence and
continues to evaluate all five phases plus the lease-to-Ready total. Orchestrator
keeps registration, bootstrap, activation, and Configure order unchanged.
For a plain root or child first activation only, Environment sends
`POST /runtime/v1/configure/activate` through a dedicated 600-second transport.
Configure delivery, resume, replacement, checkpoint recovery, suspend, and all
other runtime calls retain the shared 20-second transport. Both transports keep
the same direct Pod TLS, client certificate, endpoint validation, bounded
response reader, request token, and error handling. The transport ceiling does
not extend AgentHost authority, placement, phase, or total startup budgets.

A plain root or child first start uses the original accepted bootstrap delivery
receipt's `DeliveredAt` value as Configured. AgentHost validates the caller
first, then binds that receipt to the exact current registration and
configuration hash. It retains the first-start mode and Configured value through
activation, every placement read, and exact replay. A later placement read
cannot restart the Configured deadline. A fresh bootstrap retry gets the accepted
receipt for that attempt. Replacement and recovery continue to use their
existing milestone rules.

AgentHost creates a Ready candidate after all activation work, validates it
against the current placement and startup budgets, and publishes readiness only
after the candidate passes. A late Ready or total observation leaves readiness
unavailable and does not send a model turn.

For a plain first activation, Environment preserves an AgentHost HTTP 503 after
the existing endpoint and owner-transport checks. It returns HTTP 503 to
Orchestrator with only `runtime_owner_unavailable`. The Host response body does
not change that result when it is absent, malformed, or unapproved.

For root status and root or child ready replay, `RuntimeRunStartContinuation.RevalidateReadyAsync`
keeps the existing Environment placement read, `ValidateHostReadiness`, and
`RequireCurrentReadiness`. Instead of calling the registered Host receiver name
over DNS, Orchestrator sends `GET /internal/runtime/v1/readiness/{runtimeInstanceId}/{revision}`
with `expectedPodUid` derived from the Environment placement observation and
forwards the current actor bearer. The route accepts no network address or
target path. Environment validates current registration, owner, and placement,
resolves the current endpoint even for a directly configured profile
(`AllowPodStatusReread = false`, `RequireRuntimeEndpoint = true`), checks
`expectedPodUid` before the Host call, releases owner locks before calling the
pinned Pod IP over `RuntimeSandboxHttpTransport` (preserving the backend CA,
registered TLS receiver name, and Environment client certificate, with no DNS
fallback), and rechecks the same registration and endpoint before returning the
receipt. Both hops require HTTP 200, `Cache-Control: no-store`, bounded JSON,
and no redirects. A single 30-second budget covers the relay and its checks,
with caller cancellation passed through.

The source-verified baseline gives new leases a 100-second scheduling budget,
90 seconds for image readiness, 30 seconds each for Started and Configured,
180 seconds for Ready, and 180 seconds from lease creation to Ready. The
proposed cold-node amendment changes only Scheduled to 300 seconds and Total
to 600 seconds. ImageReady, Started, Configured, and Ready remain separate
budgets with their current values. Ready is still measured from Configured; a
configured lower Ready override remains in effect. Total is measured from lease
creation and still supplies the end-to-end ceiling.

Orchestrator's placement request becomes 1,030 seconds: 600 seconds for the
workspace operation, 420 seconds for the three placement phases, and 10 seconds
for the final liveness request. The named Environment HTTP client uses the same
1,030-second ceiling so it does not cancel that linked request first.
Orchestrator's post-placement continuation and Environment's plain
first-activation transport become 600 seconds. Retirement and Ready replay keep
their existing 180-second request deadline. These caller windows do not expire
before the approved lease-based path. AgentHost's phase evaluator and provider
failure classifications remain the source of
`runtime_startup_time_budget_exceeded`; a local cancellation retains the
existing local-timeout state and code behavior.

New leases use the amended values. Existing leases retain their saved options
snapshot and deadlines. A reused operation key with changed options still
returns `sandbox_idempotency_conflict`.

Default provider reads, strict reads without `AllowPodStatusReread`, the
existing missing-address wait, checkpoint recovery reads, and workspace resume
reads remain unchanged.

For a newly provisioned root or child first start, Environment keeps the
provider read in the placement wait. A newly created backing Sandbox can omit
`status` before the Pod UID is known. After exact owner and Sandbox UID checks,
this case returns a pending placement and pins the Sandbox UID. The placement
wait observes the same identity again. Only this freshly provisioned first-start
path enables the omitted-status exception. Replay, replacement, and strict
provider reads reject an omitted or malformed `status` with the existing
`kubernetes_response_invalid` response. A missing or wrong owner or a changed
Sandbox UID remains invalid. The provider's existing HTTP response handling
remains unchanged.

## Failure and recovery

Provider placement deadline expiry reaches Orchestrator as
`runtime_startup_time_budget_exceeded`. When the placement poll observes a typed
`PhaseExceeded` failure on the `Scheduled` phase from the existing provider for
the same nonterminal Pod (with verified owner, active unexpired lease, resource,
fences, verified network, workspace, isolation, positive `PodObservation`
evidence, and settled `Reobserve = false`), Environment stops polling without
requiring a ready endpoint and returns HTTP 403 (`no-store`) with
`runtime_startup_time_budget_exceeded`. Orchestrator allows
`runtime_startup_time_budget_exceeded` only on its root and child first-start
placement POST calls and persists the provider-returned failure as `pending`
without advancing to registration or Host activation.

Expiry of Orchestrator's local placement request deadline stores the same
failure code as `blocked` on the placement step. This distinguishes work that
stopped locally from a provider-reported startup budget. Caller cancellation
still cancels both startup windows without writing a timeout failure.

Other owner failure classifications stay unchanged. Keep `runtime_start_placement_stale`
and authorization errors for missing or incomplete evidence, drift, expired
ownership, terminal Pod failures, or a missing or changed endpoint after
liveness. Do not retry an identity or authorization mismatch, changed Sandbox or
Pod identity, failed or overdue phase, invalid endpoint, invalid health response,
or TLS failure. During an opted-in status reread, reject any missing or
ambiguous Pod, deletion, ownership or label mismatch, specification or
generation change, address change, or replacement Service (including a valid one)
without extending deadlines, changing failure codes, or retrying Configure
delivery. Wait expiry during status reread keeps
`sandbox_runtime_endpoint_unavailable`.

An AgentHost HTTP 403 during first activation remains an access denial. Other
Host statuses, network exceptions, checkpoint recovery, replacement, resume, and
their existing timeout and retry behavior keep their current classifications.
When Environment returns HTTP 503 with `runtime_owner_unavailable`, Orchestrator
leaves the run pending at the activation step with that reason.

During ready replay and status revalidation, both hops preserve only the two
AgentHost HTTP 403 not-ready codes (`runtime_host_not_ready` and
`runtime_placement_not_ready`) as `pending`, and keep unavailability and
30-second relay timeouts as `pending`. Other denials, stale registration or
Pod identity, endpoint drift, missing endpoints, redirects, uncached responses,
and malformed receipts become `blocked`.

An AgentHost activation startup failure emits one structured warning with a
stable failure code and trace identifier. A typed budget failure adds the
failure kind, phase, and positive budget duration in seconds. The warning
contains no exception object, payload, identities, credentials, or request
details. The Host keeps the existing HTTP 503 body and status.

Before a rollout changes provider options, inspect rendered and effective
overrides. Drain or settle every unfinished startup, including one whose Sandbox
lease is already `Active`. Reconcile its provider observations and cleanup. The
existing immutable Environment ConfigMap requires a replacement handoff.

When a guarded core owner rollout changes the effective
`Environment__Sandbox__AgentSandbox__StartupBudgets__ScheduledSeconds`,
`Environment__Sandbox__AgentSandbox__StartupBudgets__ReadySeconds`, or
`Environment__Sandbox__AgentSandbox__StartupBudgets__TotalSeconds` value,
the maintenance runner executes `Agentweaver.Orchestrator.dll --check-startup-cutover`
as a read-only Job under the existing `p1-postgres-migration` ServiceAccount
after `environment` and `orchestrator` stop and before staging candidate
templates, replacing runtime ConfigMaps, or running migrations. The Job reads
both the `orchestrator` and `environment` schemas in one
`REPEATABLE READ READ ONLY` snapshot and reports the required aggregate counts.
Selection-hash comparisons accept only 64 ASCII hexadecimal digits, then treat
uppercase and lowercase spellings as the same value. They retain exact owner,
fence, placement, and cleanup checks.
When exactly one unresolved root continuation exists, the same snapshot also
prints a bounded `STARTUP_CUTOVER_BLOCKER_DIAGNOSTIC` marker. The marker uses
versioned, allowlisted categories for the intent state and step, exact
run-cancellation fence evidence, native, child, registration and replacement
work, and exact Environment lease, provider-attempt, late-cleanup and
workspace-cleanup evidence. Intent states are `pending`, `ready`, `blocked`,
`cleanup_pending`, `cleanup_complete` and `unknown`. Intent steps are
`accepted`, `placement`, `registration`, `bootstrap`, `activation`,
`readiness`, `ready`, `retirement`, `cleanup`, `replacement-retirement`,
`replacement-placement`, `replacement-registration`, `replacement-bootstrap`,
`replacement-activation`, `replacement-readiness`,
`child-recovery-unavailable` and `unknown`. Run evidence is
`cancelled_newer_fence`, `cancelled_same_fence`, `terminal_newer_fence`,
`terminal_same_fence`, `nonterminal_newer_fence`, `nonterminal_same_fence` or
`unknown`. Work categories are `native`, `child`, `registration` and
`replacement`; Environment categories are `lease`, `provider`, `late` and
`workspace`. Work and Environment values can be `none` or an ordered
comma-separated subset with a final `unknown`. The marker contains no IDs,
fingerprints, timestamps, errors, payloads, schema names or free text. It uses
`unknown` when evidence identity does not match or optional evidence is
missing, ambiguous or unreadable. Environment provider, lease and cleanup
categories require one exact saved Sandbox operation and its current
generation; a shared Environment ID is not enough.

Job stdout is available through the existing authorized pod-log and Azure
Monitor collection paths. The runner retains only validated category values in
its local receipt. The diagnostic read runs after the required census, in the
same snapshot, behind a savepoint with a bounded timeout. A failed diagnostic
read cannot gate, skip or change the aggregate result. The runner also keeps
the aggregate result when the diagnostic marker is missing, old, malformed,
duplicate or oversized, or when multiple unresolved roots exist.

If any unresolved root or child continuation (including one with an `Active`
lease), unresolved startup provider attempt, unresolved late cleanup, or
non-ready lease remains—or if required schemas or reads fail—the runner stops
before candidate changes, removes the check Job and verifies zero active Job
pods, verifies unchanged owner Deployment identities and templates, restores
and reads back the original replicas, closes only that operation in
`p1-db-maintenance-state` with CAS preconditions, and releases
`p1-db-maintenance-lock`. On any recovery uncertainty, the runner keeps the
state and lock.
The cutover receipt and operation-bound proof bind every changed Scheduled,
Ready, and Total pair. The guard refuses a candidate before mutation unless
all startup work is settled. Retained Host Pods stay in place, and Kata
autoscaler bounds stay unchanged.

### Retained cancelled runs at budget cutover

**Status:** In progress
([#3316](https://github.com/sabbour/agentweaver/issues/3316)).

**Problem and goal.** The [startup census][cutover-source] counts a cancelled
root with an `Active` lease as both an unresolved root and a non-ready lease.
It cannot qualify as a healthy ready placement because its run is terminal.
Allow a budget cutover past an exact retained cancellation, while continuing
to refuse unfinished startup and unresolved Sandbox effects. Keep the
[retained runs and their resources](./agenthost-runtime-config-revisions.md#implementation-and-acceptance)
in place.

**Required behavior.** Add one retained-cancellation classification to the
census. Use the same match to count the intent in `SettledHistory` and to
exclude its exact lease from `UnresolvedNonReadyLeases`. Do not count it as
healthy ready or change any stored state. Require all of the following:

- The root is in `cleanup_pending` with a cleanup obligation. The exact accepted
  run (tenant, project and run) is `cancelled` with a completion time. Its
  execution fence is newer than the startup intent's. The exact coordinator
  root session is `cancelled` or `archived` at the cancellation fence. The
  accepted run and intent have matching 64-digit ASCII hexadecimal selection
  hashes, ignoring case. These checks use the
  [owner's cancellation and cleanup rules][cancel-source]. A same-fence
  cancellation remains a blocker.
- The saved placement identifies one current `Active` lease on the same
  tenant, project, run and Environment. Match the saved Sandbox operation,
  provision idempotency key, lifecycle generation, lease revision and both
  Environment fencing generations. Require an active Environment owner at
  that lifecycle generation. Treat missing, malformed, or out-of-range values
  as non-matches. Check range as well as digit format before any `bigint` cast.
- Match all fields of saved `placement.sandboxResource` to
  `sandbox_leases.resource_json.resource`: `resourceId`, `providerId`,
  `generation` (also match the lease's `resource_generation`), and `seam`.
  Match the Sandbox seam by meaning: Orchestrator saves the number `2`;
  Environment saves the string `"sandbox"`. Do not compare the raw JSON
  objects. [Environment retirement][retirement-source] checks the full
  resource and the lease's provider pin.
- The Agent Sandbox lease and its provisioned resource agree on the pinned
  provider, adapter version, options schema version, options revision and
  options snapshot. The saved startup budget has positive integer phase and
  total values. Use the [stored provider options][lease-source], not the
  incoming rollout values.
  The census does not reevaluate elapsed startup deadlines or require a
  future lease expiry or a Ready receipt for a run that cannot resume.
- The existing intent-scoped provider-attempt, late-cleanup and replacement
  checks find no unresolved work. Unfinished workspace cleanup still blocks.
  Independent child and other lease counts still apply.
- An `Active` runtime registration can remain when its current head is the
  intent's runtime instance and its binding matches the tenant, project, run,
  root session, Environment and accepted selection hash. The binding's
  execution fence must equal the intent fence and be strictly below the
  cancelled run's fence. An absent binding is valid. Malformed or conflicting
  active bindings, including a second binding for the same run, still block. The
  [action grant owner][grant-source] requires a nonterminal run and the
  current execution fence, so the retained binding cannot authorize new work.

Native admissions, dispatches and `send-admitted` workflow jobs with unresolved
outcomes do not block this startup classification. Cancellation can retain a
`send-admitted` job because the outcome is unknown. The census neither resolves
the outcome nor changes accounting, usage, or the
[terminal cleanup proof requirements][cleanup-source]. Keep all native records,
registration rows and cleanup obligations unchanged.

**Boundary and recovery.** Keep the [maintenance runner][maintenance-source],
drain and lock, read-only snapshot, operation-bound proof, diagnostic marker,
healthy-ready classification and refusal recovery unchanged. If a required
fact is absent or mismatched, the existing blockers remain. `Provisioning`,
`Releasing` and `ReconciliationRequired` leases still block. Do not bypass the census for
budget increases: a larger budget applies to new leases and does not settle
work on existing leases. After a recovered pre-mutation refusal, run the
census again through the normal guarded path.

**Validation.** Extend the [existing PostgreSQL census tests][census-tests].
Use the real query with a run cancelled at fence `2`, a root intent and an
exact `Active` binding at fence `1`, and a pending cleanup obligation. Seed
an `Active` lease at revision `3` with an expired lifetime and its pinned old
budget. Use production JSON shapes, including both seam representations. Add
an unresolved native admission and its cancelled `send-admitted` job without
a completion or no-send receipt. Assert both blocker counts are zero,
settled history increases, healthy ready does not, every seeded row is unchanged,
and the normal native cleanup gate still reports unresolved work. Check that
binding fences `2` and `3`, plus a malformed or conflicting binding, still
block. Change just `resourceId`, then separately set `leaseRevision` to the JSON number
`9223372036854775808`. Each case must return one unresolved root and one
non-ready lease, not a SQL exception. An unfinished nonterminal root, missing
saved budget, unresolved provider attempt, late cleanup, pending replacement,
or unfinished workspace cleanup must still prevent cutover. Keep the existing
single-blocker diagnostic case.

```powershell
dotnet test tests\Agentweaver.Identity.Broker.Tests\Agentweaver.Identity.Broker.Tests.csproj --configuration Release --filter FullyQualifiedName~StartupCutoverCheckPostgresTests
node --test --test-name-pattern "startup cutover" scripts/azure/tests/db-maintenance.test.mjs
npm run docs:build
npm run docs:check-links
npm run docs:check-drift -- --base origin/v1
npm run docs:check-diagrams
npm run docs:check-flagship-diagrams
npm run test:docs-diagrams
npm run release:validate -- --base (git merge-base HEAD origin/v1)
```

**Delivery.** Update [database maintenance](../guide/database-maintenance.md)
to describe the exception. The resource lifecycle and rollout sequence do not
change. Add an `Agentweaver.Orchestrator` patch changeset. No schema migration,
API or marker change, manual version edit, new permissions, cleanup, quota
change, deployment, or model call is part of the source fix.

[cutover-source]: https://github.com/sabbour/agentweaver/blob/v1/services/orchestrator/Agentweaver.Orchestrator/StartupCutoverCheck.cs
[cancel-source]: https://github.com/sabbour/agentweaver/blob/v1/services/orchestrator/Agentweaver.Orchestrator/ProjectRunOwnerStore.cs
[retirement-source]: https://github.com/sabbour/agentweaver/blob/v1/services/environment/Agentweaver.Environment/EnvironmentSandboxManager.cs#L1133-L1140
[lease-source]: https://github.com/sabbour/agentweaver/blob/v1/services/environment/Agentweaver.Environment/EnvironmentSandboxLeaseStore.cs
[cleanup-source]: https://github.com/sabbour/agentweaver/blob/v1/services/orchestrator/Agentweaver.Orchestrator/CoordinationRuntimeRunStartStore.cs
[grant-source]: https://github.com/sabbour/agentweaver/blob/v1/services/orchestrator/Agentweaver.Orchestrator/ExecutableActionGrantOwnerStore.cs
[maintenance-source]: https://github.com/sabbour/agentweaver/blob/v1/scripts/azure/lib/db-maintenance.mjs
[census-tests]: https://github.com/sabbour/agentweaver/blob/v1/tests/Agentweaver.Identity.Broker.Tests/StartupCutoverCheckPostgresTests.cs

## Acceptance and validation

| Criterion | Verification |
| --- | --- |
| One provision handles no address, incomplete start, refused health connection, and live | Focused Environment manager test |
| Configure remains after liveness and a fresh placement comparison | Existing runtime startup integration tests |
| Timely placement remains Pending with its verified endpoint after Host-only deadlines and the full elapsed total | Focused Agent Sandbox provider test |
| Plain first start uses the original accepted delivery time through a later placement read and exact replay; a late initial delivery fails before SDK configuration | Focused RuntimeAgentHost tests with fake time |
| Placement rejects missing or late earlier phases, applies the exact Started total boundary, and omits endpoints for failed Pods | Focused startup budget and provider tests |
| Host accepts Ready after more than 60 seconds since Configured, accepts the exact Ready phase boundary, rejects one second later, and keeps an explicitly configured 60-second Ready override | Focused RuntimeAgentHost tests and deployed runtime configuration test |
| Plain first activation preserves AgentHost 503 as the fixed `runtime_owner_unavailable` response and leaves the Orchestrator run pending at activation; Host 403 and other statuses keep their existing mappings | Focused Environment endpoint and Orchestrator tests |
| Host startup warning carries only the stable code, typed budget failure fields, and trace identifier without changing the JSON/503 response | Focused RuntimeAgentHost endpoint test |
| Plain root and child first activation waits on the dedicated 600-second transport; caller cancellation reaches that transport, and Configure, resume, replacement, recovery, and suspend retain the shared 20-second client | Controlled Environment transport and existing route regressions |
| Root and child placement receive 1,030 seconds from before the placement save; a checked-in 600-second workspace delay followed by Scheduled at exact T0+300 returns a receipt without a local timeout, and the named client does not undercut the request; a validated receipt starts a fresh 600-second continuation window | Focused orchestration and registered-client tests |
| Root and child placement delayed past the former 120-second point reaches Ready without replacing the owned Sandbox; the root path uses one placement request and one activation | Focused end-to-end root and child startup integration tests |
| The checked-in deployed config accepts a cold timeline with Scheduled at T0+103, ImageReady at T0+131, Started at T0+133, and Ready at T0+204 | Configuration-backed provider and AgentHost regression tests |
| Scheduled at T0+300 and Ready at T0+600 remain valid; one second beyond either deadline fails with the existing phase or total error | Focused startup-budget boundary tests |
| Local placement expiry blocks the first-start placement; provider-returned budget failure keeps its existing state; caller cancellation does not write a timeout | Focused orchestration and Environment tests |
| Same-Pod `Scheduled` budget expiry returns `runtime_startup_time_budget_exceeded` (HTTP 403 `no-store`) and stops root/child placement before registration while stale/incomplete/terminal evidence and post-liveness endpoint changes keep `runtime_start_placement_stale` | Focused Environment and orchestration tests |
| Changed Pod identity and invalid placement stop startup | Focused Environment tests |
| New leases use Scheduled 300, ImageReady 90, Started 30, Configured 30, Ready 180, and Total 600 | Runtime configuration test and release manifest test |
| The Pod startup probe derives its failure threshold from the selected Total budget, while the checked-in Total remains 600 | Provider and deployed runtime configuration tests |
| Ready, Scheduled, or Total guarded rollout and rollback run the cutover check, bind proof and receipt, and refuse unresolved startup state before candidate changes | Focused database-maintenance and deploy cutover tests |
| Scheduled and Total rollout changes bind both transitions in the cutover proof; a Total-only candidate also runs the guard | Focused database-maintenance and deploy cutover tests |
| Exactly one unresolved root emits bounded anonymous categories from the same snapshot; overlapping lease evidence, multiple roots and unavailable optional evidence preserve the aggregate gate | Focused PostgreSQL census and database-maintenance marker tests |
| Status-only Pod churn returns the new `resourceVersion` only after a full reread | Focused `AgentSandboxProvider` test |
| Drift between retries (including replacement Service), expiry, and cancellation fail as specified | Focused `AgentSandboxProvider` tests |
| Strict, checkpoint-recovery, readiness, and static reads stay opted out | Focused `EnvironmentRuntimePlacementReader` and `AgentSandboxProvider` tests |
| Ready replay and root status relay Host readiness through Environment's Pod-pinned transport for directly configured profiles, release owner locks before the Host call, reject wrong Pod UID or endpoint drift, preserve only Host 403 not-ready codes as pending, and enforce the 30-second relay budget | Focused Environment endpoint and Orchestrator orchestration tests |
| Run and session status reads use 60 seconds or the longer configured Gateway deadline, native discovered operations use 70 seconds, and unrelated reads keep their configured Gateway and CLI defaults | Focused Gateway route and CLI operation timeout tests |

## Rollout and compatibility

The change affects existing runtime startup code and provider configuration
without a migration or API contract change. Existing lease snapshots retain their
saved budget and fingerprint. The implementation updates the deployed
Environment ConfigMap, request windows, exact-value tests, maintenance cutover
proofs, runtime-configuration and architecture text, and the Sandbox lifecycle
diagram. Release impact is patch scope for `Agentweaver.Environment` and
`Agentweaver.Orchestrator`; the changeset workflow owns versions. No cutover or
deployment runs in this design phase.

## Decisions

The reviewed design is recorded in
[#3211](https://github.com/sabbour/agentweaver/issues/3211#issuecomment-7404804808),
the guarded startup cutover check design is recorded in
[#3213](https://github.com/sabbour/agentweaver/issues/3213#issuecomment-7408777678),
the fresh-start bootstrap Pod status reread design is recorded in
[#3223](https://github.com/sabbour/agentweaver/issues/3223#issuecomment-7419239250),
the same-Pod scheduling-budget failure mapping is recorded in
[#3221](https://github.com/sabbour/agentweaver/issues/3221#issuecomment-7422804495),
the disposable test-run workspace reclamation design is recorded in
[#3232](https://github.com/sabbour/agentweaver/issues/3232#issuecomment-7426822189),
and plain first-activation Host unavailability is recorded in
[#3233](https://github.com/sabbour/agentweaver/issues/3233#issuecomment-7426909854),
the first-activation transport budget is recorded in
[#3244](https://github.com/sabbour/agentweaver/issues/3244#issuecomment-7439057418);
the activation lease budget is recorded in
[#3244](https://github.com/sabbour/agentweaver/issues/3244#issuecomment-7466908664);
and the exact startup readiness relay is recorded in
[#3255](https://github.com/sabbour/agentweaver/issues/3255#issuecomment-7454822914).

## Disposable run-start workspace reclamation

- `ProjectConfiguration.RunWorkspaceReclaimPolicy` defaults to `Retain` and is
  omitted from serialized project configuration unless set to `Delete`, so
  existing configuration hashes stay unchanged.
- First start and the `/workspace` mount accept only the existing
  `Retain`/`Retain` profile or the exact run-owned disposable `Delete`/`Delete`
  profile. A replacement Host reuses the saved workspace without changing its
  policy.
- Version 2 terminal cleanup checks the deterministic run workspace even when no
  Sandbox lease exists. Under the workspace owner lock (including on replay),
  `EnvironmentLifecycleStore` requires the `DisposableWorkspaceCleanupGuard`,
  current terminal authority, no pending replacement, exact Sandbox absence
  across all generations, no consumers or attachments, and no unresolved
  provider work.
- Ordinary `Unbind`/`Release` routes and generic storage-generation `Replace`
  are rejected for disposable run-start workspaces.
- Ambiguous `Provision` transitions use read-only provider inspection
  (`TryInspectProvisionedAsync`) and never create a claim during terminal
  cleanup. A missing claim while `Provision` is unresolved keeps cleanup
  pending.
- Enable `RunWorkspaceReclaimPolicy = Delete` only after all serving instances
  support this contract; finish pending disposable cleanup before rolling back.

## Terminal cleanup retry

- One cancelled run sends at most one initial terminal-cleanup pass.
- For contract version 2, if Environment returns a validated pending Sandbox
  receipt or HTTP 409 with `code: environment_volume_cleanup_pending`, Orchestrator retries the same run
  without a second cancel request.
- Retries use the existing cleanup lease and recheck cancel authority and exact
  owner projection before each Environment call.
- Delayed retries wait outside the four runtime-start worker slots. They run
  every five seconds for one minute from the first pending result.
- The in-process retry set holds at most 64 run keys. It does not recover after
  an Orchestrator restart. An authorized operator can still retry unfinished
  cleanup after restart.
