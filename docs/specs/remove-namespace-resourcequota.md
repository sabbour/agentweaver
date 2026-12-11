# Specification: Remove the Agentweaver namespace ResourceQuota

**Status:** Approved design.

This proposal applies to Agentweaver 1.x deployment source and the approved
non-production `awwus2np01-aks` target, namespace `agentweaver`.

## Problem and goals

The base Kustomize bundle renders
`ResourceQuota/agentweaver-quota`. The deployment helper also reads that object,
checks its hard limits and usage, omits it on selected guarded paths, and
rechecks it during guarded upgrades. The quota was removed live from the
approved target. The tracked source must not recreate it on a later install or
upgrade.

The desired result is a deployment that has no namespace `ResourceQuota`.
Per-Pod requests and limits, `LimitRange`, and all existing workload, network,
identity, scheduler, and maintenance controls remain active.

## Source-verified baseline

- `deploy/k8s/base/resourcequota.yaml` defines
  `ResourceQuota/agentweaver-quota` with CPU, memory, Pod, Service, and
  persistent-volume-claim (PVC) hard limits.
- `deploy/k8s/base/kustomization.yaml` includes that file.
- `scripts/release/deploy-kustomize.mjs` requires `resourcequotas`
  authorization. It reads live quota state, validates PVC capacity, omits the
  quota on selected upgrade paths, and rechecks preserved quota identity and
  hard limits.
- `scripts/azure/lib/db-maintenance.mjs` contains a maintenance-state projection
  used by the quota-preservation path. Deployment tests contain quota fixtures,
  refusal cases, drift cases, and quota-aware upgrade flows.
- `docs/guide/deploy-to-azure.md`,
  `docs/guide/database-maintenance.md`, and the Azure foundation diagram
  describe quota preflight and preservation.
- `deploy/k8s/base/limitrange.yaml` is independent of the quota and remains.
- On v1, the per-container defaults and maximums come from `LimitRange`; each
  workload still carries its own source-defined requests and limits.
- On v0.x `origin/dev`, the older implementation retains a
  `ResourceQuota/agentweaver-quota` for object counts and relies on Kubernetes
  scheduling for CPU and memory. That prior art does not provide a removable
  v1 quota wrapper or preflight implementation to reuse.

## Non-goals

- Do not change Pod or container requests and limits.
- Do not remove or change `LimitRange`.
- Do not change autoscaler settings, node pools, schedulers, runtime budgets,
  model controls, workload identity, network policies, or authentication.
- Do not restart, scale, delete, or recreate workloads, Pods, PVCs, PVs,
  ConfigMaps, or Secrets.
- Do not add replacement capacity controls, a quota toggle, or cleanup of other
  namespaces.
- Do not change Agentweaver 0.x.

## Intended behavior and requirements

1. Remove `deploy/k8s/base/resourcequota.yaml` from the tracked Kustomize bundle
   and delete the obsolete definition.
2. Stop treating a `ResourceQuota` as a deployment prerequisite.
   - Do not require Kubernetes `resourcequotas` permissions.
   - Do not read live quota state during any install, upgrade, resume, dry run,
     or final apply.
   - Do not preserve, hash, omit, or restore quota state.
   - Do not create or patch a quota during recovery.
3. Remove quota-only branches from guarded owner upgrades. Preserve checks
   inside those branches that protect other maintenance behavior: recorded
   resume binding, maintenance-state projection, Lease-time owner identity and
   readiness, consume-guard state and inventory, exact source and candidate
   identity, migration ordering, and guarded recovery. Keep the state projection
   in `scripts/azure/lib/db-maintenance.mjs` where those checks need it.
4. Keep the install smoke PVC and Pod check. Kubernetes performs its normal
   admission and scheduling checks. A denied smoke claim keeps the existing
   create, diagnosis, and cleanup behavior; it is not reclassified as a quota
   preservation error.
5. Rendered admission and final apply inventories must contain no
   `ResourceQuota`.
6. Remove only `resourcequotas` from generated operator RBAC. Retain
   `limitranges` in the shared rule and keep every unrelated permission.

## Planned source files

Delete:

- `deploy/k8s/base/resourcequota.yaml`
- `docs/specs/preserve-raised-memory-quota.md`
- `docs/specs/preserve-approved-upgrade-quota.md`

Modify:

- `deploy/k8s/base/kustomization.yaml`
- `scripts/release/deploy-kustomize.mjs`
- `scripts/release/tests/simple-workflows.test.mjs`
- `scripts/azure/lib/db-maintenance.mjs`
- `scripts/azure/tests/db-maintenance.test.mjs`
- `scripts/azure/lib/db-maintenance-setup.mjs`
- `scripts/azure/tests/db-maintenance-setup.test.mjs`
- `docs/guide/deploy-to-azure.md`
- `docs/guide/database-maintenance.md`
- `docs/diagrams/src/flagship/v1-azure-foundation.json`
- `docs/docs-source-map.json` (replace the deleted approved-quota
  specification entry with this specification)
- generated `v1-azure-foundation` draw.io, PNG, and hash artifacts

Add:

- This specification
- a tooling-only changeset for the deployment-tool behavior

## Failure and recovery

The deployment helper must no longer fail when the quota is absent. It still
stops for unrelated permission, image, migration, Lease, owner-state,
smoke-resource, rollout, or readiness errors.

The source change cannot delete a quota from another cluster because
`kubectl apply` does not delete resources omitted from rendered output. The
approved target is handled by the separate, explicitly authorized live
operation. Future deploys from the changed source do not recreate it.

## Acceptance and validation

| Criterion | How to verify | Planned state |
| --- | --- | --- |
| Base and target renders contain no `ResourceQuota` | Focused Kustomize render assertions for root and guarded upgrade admission/apply payloads | Add to `scripts/release/tests/simple-workflows.test.mjs` |
| Real Kustomize output keeps `LimitRange` and has no quota | Reuse the existing real-render pattern for `deploy/k8s/base` and `deploy/k8s` with target values | Focused release tests |
| Deployment no longer reads or requires quota state | Assert install, fresh upgrade, resume, and final-apply paths issue no `get resourcequota`; remove quota-specific fixtures and failure cases | Focused release tests |
| Guarded maintenance safeguards still refuse drift | Adapt realistic tests for recorded resume, Lease-time owner identity and readiness, consume-guard state and inventory, and candidate binding | Focused release and Azure maintenance tests |
| Operator RBAC omits quota permission | Exact role-rule assertion in `db-maintenance-setup.test.mjs` | Update focused Azure test |
| Unrelated guarded maintenance behavior remains | Retain and run owner-state, consume-guard, migration, recovery, Lease, and rollout tests | `npm run test:release` and focused Azure tests |
| Smoke PVC behavior remains | Retain create, admission failure, diagnosis, and cleanup tests without quota preflight | Existing release fixture |
| Documentation and diagram match source | `npm run docs:build`, `npm run docs:check-links`, `npm run docs:check-drift -- --base origin/v1`, `npm run docs:check-diagrams`, `npm run docs:check-flagship-diagrams`, and `npm run test:docs-diagrams` | Planned |
| Release metadata is valid | `npm run release:validate` | Planned |
| Approved live target has no quota and retained resources keep their identities | Cluster identity inventory and Deployment health checks | Live target already changed; preserve evidence in #3312 |

## Rollout and compatibility

Use the new source commit for fresh deploys and upgrades. In-flight
same-original resumes continue to require the recorded source SHA, source
tree, candidate hash, target, images, and owner state. The new installer must
not rebind or substitute an older operation record.

Applying a Kustomize inventory that omits a resource leaves a live copy
unchanged. The approved target quota was removed by the separate live operation.
Older source commits still render and can apply the quota. There is no
source-level quota restoration path.
