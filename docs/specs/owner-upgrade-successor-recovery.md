# Specification: Owner upgrade successor recovery

**Status:** Accepted.

Release and database-maintenance tooling (`scripts/release/deploy-kustomize.mjs` and `scripts/azure/lib/db-maintenance.mjs`).

## Problem and goals

When a new core owner upgrade starts after a previous closed upgrade that used a successor commit, stale `ownerUpgrade.successor*` and closure fields in `p1-db-maintenance-state` can remain on the ConfigMap. If the new upgrade then needs successor recovery after all three owner migration Jobs complete, both installer layers must distinguish an active successor binding from a proven stale binding and resume without rerunning owner migrations.

## Non-goals

- Do not add CLI flags or change the `p1-db-maintenance-state` ConfigMap key format.
- Do not change same-source `--resume-core-owner-upgrade` behavior or weaken source, tree, image, settings, plan, Deployment UID, replica, schema, retained Job, grant, or Lease checks.
- Do not bypass active successor retry rules or modify live cluster state manually.

## Intended behavior and requirements

1. **Stale-binding rule.** A successor binding is stale only when all seven `ownerUpgrade.successor*` fields are present and valid (`successorOperationId`, `successorSha`, `successorTree`, `successorImages`, `successorFinalImages`, `successorFinalSpecSha256`, `successorBoundAt`), `ownerUpgrade.finalSourceSha` and `ownerUpgrade.finalSourceTree` match `successorSha` and `successorTree`, and valid ISO timestamps satisfy `ownerUpgrade.successorBoundAt <= ownerUpgrade.completedAt < ownerUpgrade.startedAt`.
2. **Fail closed on incomplete or conflicting proof.** The final image record must contain every expected repository digest. Each owner image must match its recorded final digest. Missing, partial, malformed, or conflicting evidence never authorizes replacement. An absent binding stays absent.
3. **Shared rule across both layers.** Both `deploy-kustomize.mjs` preflight (candidate selection, original-vs-successor settings validation, and stopped Identity Broker projection) and `db-maintenance.mjs` (preflight verification, locked verification, and successor binding) use the same rule. A stale binding never qualifies for stopped Identity Broker recovery.
4. **Preflight-to-lock comparison.** On `--resume-core-owner-upgrade-from`, the installer passes the successor, closure, `ownerUpgrade.startedAt`, and `ownerUpgrade.phase` fields it used in preflight. The maintenance runner compares those fields with its initial read and its read under the Lease before authorizing replacement or first-time binding.
5. **Atomic stale replacement.** On `--execute`, `db-maintenance.mjs` uses the existing `/metadata/resourceVersion` JSON-Patch test to overwrite all seven `ownerUpgrade.successor*` fields and remove `ownerUpgrade.completedAt`, `ownerUpgrade.finalSourceSha`, and `ownerUpgrade.finalSourceTree` in one patch before any workload change.
6. **Cleanup on new upgrades.** When `db-maintenance.mjs` writes a genuinely new core owner upgrade operation (not a resume or closed replay), it clears all `ownerUpgrade.successor*` and closure fields in the same state write.

## Contracts and boundaries

- `scripts/azure/lib/db-maintenance.mjs`: exports `isStaleSuccessorBinding` and `hasPartialSuccessorBindingWithoutId`; enforces preflight-to-lock comparison, atomic CAS replacement, and new-operation cleanup.
- `scripts/release/deploy-kustomize.mjs`: imports `isStaleSuccessorBinding` and `hasPartialSuccessorBindingWithoutId` for preflight candidate/settings checks and `canProjectStoppedBrokerForPreservation`.

## Failure and recovery

- If any preflight-to-lock comparison fails, `db-maintenance.mjs` stops before patching `p1-db-maintenance-state` or changing workloads.
- If the `/metadata/resourceVersion` JSON-Patch test fails, `db-maintenance.mjs` stops on the existing patch-conflict error before changing workloads.
- Retained owner migration Jobs and `rollForward.*` proofs remain intact until the successor operation closes.

## Acceptance and validation

| Criterion | How to verify | State or evidence |
| --- | --- | --- |
| Stale matching closure preflight and execute skip owner migrations and clear closure keys with CAS | `scripts/azure/tests/db-maintenance.test.mjs`, `scripts/release/tests/simple-workflows.test.mjs` | Covered by unit and workflow tests |
| Incomplete, malformed, mismatched, or out-of-order proofs do not authorize replacement | `scripts/azure/tests/db-maintenance.test.mjs`, `scripts/release/tests/simple-workflows.test.mjs` | Covered by unit and workflow tests |
| Stopped Identity Broker projection rejects stale bindings | `scripts/azure/tests/db-maintenance.test.mjs`, `scripts/release/tests/simple-workflows.test.mjs` | Covered by unit and workflow tests |
| Preflight-to-lock race and CAS patch conflict stop before workload changes | `scripts/azure/tests/db-maintenance.test.mjs` | Covered by unit test |
| New upgrade clears prior successor and closure keys while replay preserves them | `scripts/azure/tests/db-maintenance.test.mjs` | Covered by unit test |
