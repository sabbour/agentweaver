# Specification: Recover a committed pull request effect

This specification defines the existing recovery paths after a Host stops at
a saved boundary. They cover pending gates, pending child joins, and a pull request committed
before the checkpoint records its receipt. Live proof and the deferred test
interruption mechanism have separate scope.

## Problem and goals

A Host can stop after Source Control creates a pull request but before the
checkpoint records its receipt. Recover the original result under current run
authority. Keep the operation ID, request, provider pin, and result fingerprint.
Do not create a second pull request.

## Non-goals for committed pull request recovery

- Do not add a new recovery boundary or public recovery route.
- Do not recover OpenPullRequest when there is no child-join history.
- Do not recover BuildTest, Merge, Scribe, review, RubberDuck, generic tool, or
  other external-effect history.
- Do not retry an unresolved or uncertain operation.
- Use existing storage. The committed pull request contract adds no test
  interruption mechanism or live acceptance case.

## Intended behavior and requirements

The executor saves the intent before calling the Source Control owner. The
owner commits a pending claim before the provider call. The claim retains the
operation ID, request and effect fingerprints, original authorization
fingerprint, and phase. A committed result retains the pull request number and
result fingerprint. The executor writes the terminal receipt in a later
checkpoint transaction. An exact owner retry without a result sets
`OwnerMayCreate` to false.

The effect fingerprint covers the stable operation, source pin, workspace, and
pull request payload. The owner-request and original authorization fingerprints
also bind authority. A new execution fence and decision version change the
owner request, not the effect fingerprint. A recovery checkpoint preserves
saved work and records the source checkpoint hash and recovery lineage while
advancing the state revision and decision version.

The pending-gate recovery path continues to reject platform-effect history.
For a committed pull request, admit child-join recovery when all normal
child-join checks pass, the checkpoint has exactly one platform-effect history
item (one OpenPullRequest intent and no receipt), and its step is `Running`.
The matching `source_control_pull_request_operations` row must:

- match the saved operation ID, identity, pin, request fingerprint, effect
  fingerprint, and original authorization fingerprint;
- have state `committed`, a pull request number, a result fingerprint, and a
  completion time; and
- have no changed request or result hash.

Admission checks this evidence before it advances the run fence. Any missing,
pending, uncertain, mismatched, or unsupported effect keeps the existing
fail-closed behavior. It does not create a recovery operation or advance the
fence.

After recovery, dispatch verifies that the checkpoint's recovery lineage points
to the saved checkpoint and that the current selection, pin, plan, step, and
effect still match the saved intent. It creates a transient owner request from
that intent. The request keeps the original operation ID, selection, pin,
workspace, and pull-request payload. It replaces only the decision version and
execution fence with their current values. The effect fingerprint must remain
identical.

The Source Control owner validates the transient request and current runtime
authority. It accepts a changed owner-request and authorization fingerprint
only when the existing operation is `committed` and the effect fingerprint
matches exactly. It does not change the stored request, authorization, or
result fingerprints. It reads the stored pull request number; it does not call
the create path. It checks the returned result against the stored result
fingerprint. It does not run the operation-completion update for a result that
is already committed.

The Source Control pin remains bound to its original fence and keeps its
original pin ID. For this replay only, the owner validates the old pin's
selection, actor, tenant, and provider binding against current run authority,
then uses a transient pin binding with the current fence. This path is allowed
only for an existing committed operation with the exact effect fingerprint.
It does not update the stored pin or create a missing operation.

The dispatch executor skips its separate workspace-diff request for this
replay because that route requires a current pin. The OpenPullRequest owner
route still checks the exact workspace incarnation and base/head revisions
before and after reading the committed pull request, using the transient pin
binding.

The executor validates the result against the original saved request. It then
writes the original terminal receipt under the current checkpoint lock and
compare-and-swap. Concurrent retries return the same result. Only one retry
records the receipt and terminal checkpoint transition.

The public execution-recovery projection reports this saved case as
`reconcileCommitted`, not `complete`. It uses the persisted recovery lineage
that was written only after the committed operation passed admission. Recovery
readiness does not mean the workflow step or run is complete. A later exact
dispatch retry must record the terminal receipt. A stale Host cannot use the
old run binding.

## Contracts and boundaries

The Source Control operation row remains the authority for the original
effect. Do not copy it into a second effect ledger. The checkpoint recovery
lineage and current run authorization permit only a read and import of that
same result. They do not authorize a new create.

Use existing public routes and request schemas. Recovery,
execution-recovery status, and ordinary dispatch operations remain the user
surface. The changed component is `Agentweaver.Orchestrator`.

## Failure and recovery

- A missing or unresolved operation blocks admission before the fence changes.
- A changed pin, selection, workspace, request, or effect fingerprint is a
  conflict.
- A changed or unverifiable provider result does not produce a terminal
  receipt. It does not authorize another create.
- Exact retries retain the original operation ID and read the original result.
- Other effect types remain unsupported and do not become safe through
  conversation or journal restoration.

## Controlled validation for committed pull request recovery

| Criterion | How to verify |
| --- | --- |
| Admit only a committed, exact OpenPullRequest operation | Controlled checkpoint and Source Control owner regressions |
| Reject missing, pending, indeterminate, changed, and unsupported effect history before fence advance | Focused recovery regressions |
| Reauthorize with transient current request and pin bindings without changing the saved effect, pin, or original owner-request and authorization fingerprints | Owner operation and dispatch regressions |
| Concurrent retries read one result and record one terminal receipt | Controlled executor/checkpoint regression |
| Keep other platform effects blocked and report the committed effect as pending reconciliation | Recovery projector and boundary regressions |
| Keep recovery guidance and the maintained recovery diagram current | Documentation build, links, diagram checks |

Run the database-backed cases against PostgreSQL in continuous integration.
Controlled tests cover source behavior. Live acceptance, real-model calls,
deployment, package publication, and production or cluster operations are
outside these checks.

## Rollout and compatibility

Recovery needs no database migration. It reuses the existing Source Control
operation record and checkpoint recovery lineage. Existing clients use the
same recovery and dispatch operations. No release or deployment action is
included.

## Open questions and decisions

Recover only one committed OpenPullRequest effect at the child-join boundary.
Other effect owners need their own reviewed recovery
contract before they can be added.

## Recovery at pending gates, child joins, and committed effects

The owner-authorized recovery path handles these three cases separately:

- **Pending gate:** Preserve the logical run, accepted plan, and pending gate or
  question. Recovery neither answers nor resets the gate.
- **Pending child join:** Preserve the outstanding child set and saved child
  results. Recovery cannot complete the join early.
- **Committed effect before acknowledgment:** Reconcile the original durable
  OpenPullRequest operation. Exact retries and concurrent callbacks reuse its
  result without a second physical effect or duplicate terminal transition.
  Reject changed payload or result hashes.

The retired Host, its registration, and its placement cannot authorize new
work. Use the actual owner, registration, and provider fence transitions for
the selected path. Ordinary replacement still requires a completed
coordinator-root turn with no successful or failed tools. Recovery at a saved
boundary applies its own eligibility checks.

Reuse supported native cache or authenticated journal recovery.
Block recovery or return an explicit failure when required material is missing
or incompatible, or when an effect is unresolved. Use normal public API
discovery and the command line, including `agentweaver rest`, for recovery
status and evidence. Keep pending or uncertain operations incomplete. An exact
retry uses the same durable operation.

### Controlled validation and live acceptance

Keep controlled regressions for the three saved states, stale-Host rejection,
exact and concurrent retries, and duplicate-effect prevention. Restart the
test Host after a lost reply and verify that retries reuse the committed pull
request and write one completion checkpoint. Keep the runtime, API,
command-line documentation, diagrams, and component changesets aligned.

Use the [checkpoint recovery observation guide](../guide/checkpoint-recovery-observation-acceptance.md)
to compare recorded state before and after recovery. Keep all three cases
distinct. The observer records saved state; the
[release acceptance tracker](https://github.com/sabbour/agentweaver/issues/2714)
owns live interruption and physical-effect counts separately from controlled
tests. Keep owned cleanup evidence with the live case. If the live case
cannot observe a deterministic commit-before-acknowledgment boundary, record
that case as **Blocked** in the tracker.

### Deferred interruption seam and scope limits

The deferred test interruption mechanism, a way to stop a run at a known point, is outside the
minimum feature scope and is not required for feature completion. Any seam
needs a separate reviewed design and an approved non-production target. This
specification authorizes no production interruption or access.

Use the normal recovery operation. Do not add acceptance-only recovery routes
or a broad fault-control API. Do not edit SQL data or fabricate receipts.
The recovery scope grants no broad cluster mutation, pod command execution,
deployment, or model spend. It adds no storage or cache format. Keep
[snapshot and resume work](https://github.com/sabbour/agentweaver/issues/1410)
and [full workflow delivery](./native-release-acceptance-cases.md) separate.

Reuse a restart observation for numeric acceptance when it proves the same
no-duplicate condition. Keep numeric and credit-boundary results in the
[numeric acceptance design](./native-release-acceptance-cases.md#numeric-and-credit-boundaries).
