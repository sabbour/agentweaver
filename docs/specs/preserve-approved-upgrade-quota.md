# Specification: Preserve approved CPU and memory quotas during core-owner upgrades

**Status:** Current for Agentweaver 1.x.

## Problem and goal

Guarded core-owner upgrade paths preserve an approved higher `persistentvolumeclaims` limit and an approved higher `requests.memory` limit on `ResourceQuota/agentweaver-quota`. When a cluster also carries approved higher `requests.cpu` or `limits.cpu` limits, the installer rejects the quota as an unrelated field difference. That refusal blocks both resuming an open owner upgrade and starting a subsequent candidate deployment.

Extend the existing eligible quota-preservation path in `scripts/release/deploy-kustomize.mjs` so that approved higher `requests.cpu` and `limits.cpu` limits receive the same omission and exact-snapshot protection as raised `requests.memory` limits.

## Non-goals

- Do not add a new CLI flag, operator input, grant cutover, maintenance path, or rollback path.
- Do not write, patch, or resize `ResourceQuota/agentweaver-quota` or node pools.
- Do not change eligibility rules, operation ownership, candidate hash calculation, resume rules, retained-resource cleanup, unrelated hard fields, or existing `persistentvolumeclaims` behavior.

## Requirements

1. **Parse CPU quantities numerically:** Parse `requests.cpu` and `limits.cpu` strings as whole cores or integer millicores (`m`) using `BigInt` (`5` equals `5000m`). Reject missing, non-string, decimal, leading-zero, negative, or unsupported CPU strings, and reject live `spec.hard` and `status.hard` CPU strings that differ.
2. **Require live CPU values at or above rendered values:** Compare live `requests.cpu` and `limits.cpu` independently against the rendered `ResourceQuota`. Refuse candidate admission when either live CPU field is below its rendered value.
3. **Select omission for raised CPU on eligible paths only:** Treat a raised `requests.cpu` or `limits.cpu` limit the same as a raised `requests.memory` limit. On an already-eligible `awwus2np01` core-owner path, a raised CPU or memory limit selects quota omission from both server admission and workload apply while keeping the `ResourceQuota` in the candidate hash. On an ineligible path, refuse any live CPU or memory limit above the rendered value before apply.
4. **Enforce exact snapshot rechecks for raised CPU or memory:** Broaden `preservesRaisedMemory` to `preservesRaisedMemoryOrCpu`. When `requests.memory`, `requests.cpu`, or `limits.cpu` is raised—including a CPU-only raise with unchanged memory and `persistentvolumeclaims`—require the exact captured live `spec.hard` and `status.hard` maps, `metadata.uid`, and `metadata.labels` at every existing checkpoint.
5. **Preserve semantic equality on non-raised paths:** Exclude `persistentvolumeclaims`, `requests.memory`, `requests.cpu`, and `limits.cpu` from the raw `otherHard` comparison while comparing all four normalized quantities at initial admission and later checkpoints. Equivalent CPU notation such as `4000m` versus `4` passes on PVC-only and non-omitted paths.

## Failure and recovery

- Initial admission failures—missing, invalid, unsupported, or disagreeing live CPU evidence, lower live CPU limits, or ineligible raised CPU limits—stop the run before any cluster write or apply. When quota omission is selected, label or hard-map mismatches also stop admission.
- Later checkpoint drift—label, UID, or hard-map changes detected under the maintenance Lease, before quiescing, or before final apply—stops the run before the next mutation or apply and uses the existing guarded recovery path (for example, quiesced deployments remain stopped with restore annotations for retry).
- When `requests.cpu` or `limits.cpu` is raised on a non-recorded eligible path and `persistentvolumeclaims` is below the rendered limit, refuse quota omission. The recorded resume path keeps its existing lower-PVC exception while still requiring non-lower CPU and memory limits.

## Acceptance and validation

| Criterion | How to verify | Evidence |
| --- | --- | --- |
| Separate and combined CPU raises, CPU-only preservation, semantic `5` vs `5000m` and `4000m` vs `4`, lower/invalid/mismatched CPU, and ineligible higher CPU | `scripts/release/tests/simple-workflows.test.mjs` unit and `awwus2np01` fixtures | `node --test --test-name-pattern="install smoke quota\|awwus2np01" scripts/release/tests/simple-workflows.test.mjs` |
| Omission from server admission and workload apply, zero quota writes, and late UID/hard-map drift refusal | `awwus2np01` `owners-ready` and fresh core-owner upgrade tests | Same focused suite and `npm run test:release` |
| Documentation, links, diagrams, and release metadata | Repository docs and release checks | `npm run docs:build`, `npm run docs:check-links`, `npm run docs:check-drift -- --base origin/v1`, `npm run docs:check-diagrams`, `npm run docs:check-flagship-diagrams`, `npm run test:docs-diagrams`, `npm run release:validate` |
