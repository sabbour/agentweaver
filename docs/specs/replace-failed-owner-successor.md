# Specification: Replace failed owner upgrade successor

**Status:** Accepted.

Release and database-maintenance tooling (`scripts/release/deploy-from-commit.mjs`, `scripts/release/deploy-kustomize.mjs`, and `scripts/azure/lib/db-maintenance.mjs`).

## Problem and goals

When a bound core-owner successor commit fails owner readiness (for example, `deployment/environment` reports `ProgressDeadlineExceeded` while `orchestrator` and `events-and-sessions` are ready), `p1-db-maintenance-state` remains at `ownerUpgrade.phase=migrations-settled` with no closure keys (`completedAt`, `finalSourceSha`, `finalSourceTree`). Because the binding is not stale, default `--resume-core-owner-upgrade-from <original-sha>` rejects any newer commit. Operators need a guarded way to replace the failed successor with a newer `origin/v1` descendant without rerunning the three retained owner migration Jobs or losing the original `rollForward.*` record.

## Non-goals

- Do not add a force bypass or change the `p1-db-maintenance-state` ConfigMap key format.
- Do not change default `--resume-core-owner-upgrade-from` behavior when `--replace-failed-successor` is omitted.
- Do not change `isStaleSuccessorBinding` stale-classification rules or allow `verifySuccessorRollForwardRecord` to accept non-original `rollForward.*` records.

## Intended behavior and requirements

1. **Opt-in flag.** `deploy-from-commit.mjs` adds `--replace-failed-successor <maintenance-receipt-path>`, valid only with `--core-owner-upgrade` and `--resume-core-owner-upgrade-from <original-full-sha>`. Omitting it preserves the existing mismatch rejection.
2. **Failed receipt validation.** The receipt must be a failed `execute` run for the same original operation, target, and `REVIEWED_PLAN_SHA256`, with a valid operator `sourceSha`, exact `ownerUpgrade` fields (`operationId`, `successorOperationId`, `candidateSha`, `candidateTree`, `images`, `finalImages`, `finalSpecSha256`, `leaseHolder`), an `owner-upgrade-successor-bound` step matching those IDs, and no `core-owners-ready` step. Validation does not depend on `receipt.error` text or `successorBoundAt` equaling the step timestamp.
3. **Source, ancestry, and image checks.** The new candidate commit must be on `origin/v1`, descend from both the original commit and the failed successor commit, and use a different `agentweaver.environment` image digest. Settings comparison compares the original render against the new candidate without a third Kustomize render; the failed bound hashes and receipt serve as the prior proof.
4. **Lease and active-work checks.** Under `p1-db-maintenance-lock`, `ownerUpgrade.holder` in state must match `receipt.ownerUpgrade.leaseHolder`. The Lease may hold a different same-operation holder from an interrupted takeover, provided it is expired or yielded. Active-work checks cover the original operation ID, failed and new successor operation IDs, and both holders and their run IDs before and after Lease acquisition.
5. **Two-gate cluster verification and atomic rebind.** At both preflight and under-Lease gates, the runner verifies `ownerUpgrade.phase=migrations-settled`, absent closure keys, exact owner UIDs, replica counts, failed owner images, `environment` `observedGeneration` with `ProgressDeadlineExceeded`, healthy `orchestrator` and `events-and-sessions`, and ready `projects-config` and `identity-broker` with no active cutover. Under Lease, it atomically rebinds the seven `ownerUpgrade.successor*` fields and `ownerUpgrade.holder` using `/metadata/resourceVersion` CAS while preserving `rollForward.*` and retained Job proofs, then replaces owner Deployments using the validated `uid` and `resourceVersion` from the under-Lease gate.
6. **Projects & Config consume-guard check.** At both preflight and under-Lease gates, `verifyFailedSuccessorClusterState` keeps `projectsConfig.consumeGuardPending=true` blocked if `projectsConfig.consumeGuardRequired` is not `true`. When both `projectsConfig.consumeGuardPending=true` and `projectsConfig.consumeGuardRequired=true` are set, it projects and inspects namespace Jobs and Pods before redaction, rejects unreadable or malformed inventory, blocks any non-terminal Projects & Config migration or credential-settlement Job or Job Pod regardless of run ID, permits terminal work, and preserves both state keys.

## Contracts and boundaries

- `scripts/release/deploy-from-commit.mjs`: parses and validates `--replace-failed-successor <maintenance-receipt-path>`, verifies failed-successor `origin/v1` ancestry and tree without adding a third worktree, and forwards the path to `deploy-kustomize.mjs`.
- `scripts/release/deploy-kustomize.mjs`: validates the receipt against `priorState` and target, requires a different Environment image digest, compares original settings to the new candidate, and forwards the parsed receipt to `runDbMaintenance`.
- `scripts/azure/lib/db-maintenance.mjs`: exports `parseFailedSuccessorReceipt` and `validateFailedSuccessorReceipt`; enforces two-gate cluster checks, multi-holder active-work checks, CAS rebind, and `uid`/`resourceVersion`-pinned owner Deployment replacement.

## Failure and recovery

- Any receipt, ancestry, state, active-work, or cluster-gate failure stops before Lease takeover, state mutation, or workload writes.
- A ConfigMap `/metadata/resourceVersion` conflict stops before workload writes.
- A concurrent owner Deployment drift after the under-Lease gate fails `kubectl replace` with a conflict rather than overwriting the drifted workload.
- After rebind, if the new successor stops again, retry with the exact new successor commit without `--replace-failed-successor`.

## Acceptance and validation

| Criterion | How to verify | State or evidence |
| --- | --- | --- |
| Live-shaped dry-run, execute with interrupted takeover holder, preserved `rollForward.*`/Jobs, and ordinary exact retry after bind | `scripts/azure/tests/db-maintenance.test.mjs` | Covered by unit and fixture tests |
| Failure guards, drift/race, and CAS conflict stop before overwriting workloads | `scripts/azure/tests/db-maintenance.test.mjs` | Covered by unit and fixture tests |
| CLI parsing, `origin/v1` descendant ancestry without a third worktree, and no third render | `scripts/release/tests/deploy-from-commit.test.mjs`, `scripts/release/tests/simple-workflows.test.mjs` | Covered by unit and workflow tests |
| Retained `projectsConfig.consumeGuardPending=true` with `projectsConfig.consumeGuardRequired=true` passes when no non-terminal Projects migration or settlement Job or Pod exists (including unrelated secret-like Job annotations), and blocks Pending-only, conflicting Job-name labels/ownerRefs without Projects labels, or malformed inventory | `scripts/azure/tests/db-maintenance.test.mjs` | Covered by unit test |
