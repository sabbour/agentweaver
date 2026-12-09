# Specification: Preserve raised memory quota during a guarded deployment

**Status:** Reviewed design.

Keep the approved live `requests.memory` limit at `9Gi` throughout the next guarded deployment to `awwus2np01`, namespace `agentweaver`. New installs still render `8Gi`.

## Current behavior

The [base quota](../../deploy/k8s/base/resourcequota.yaml) sets memory to `8Gi` and persistent volume claims (PVCs) to `10`. The [installer](../../scripts/release/deploy-kustomize.mjs) can omit the quota for a higher live PVC limit on a qualifying upgrade or resume. It requires exact equality for every other hard field, so live `9Gi` memory and `100` PVCs fail before candidate admission. The recorded resume already omits the quota even when its PVC limit is equal or lower. The v0.x `origin/dev` quota lacks a memory limit; its render and apply fixtures provide no memory preservation logic to reuse.

## Intended behavior

1. Keep the existing target, API endpoint, namespace, exact candidate, and maintenance checks. Use the same fresh, `recorded`, and `owners-ready` paths. Add no flags or permissions.
2. Before each guarded test-quota keep-or-omit decision and recheck, require a valid `requests.memory` entry in both live `spec.hard` and live `status.hard`. Require the two live values to match exactly. Compare live and rendered memory by converting whole bytes and binary units (`Ki`, `Mi`, `Gi`, `Ti`, `Pi`, `Ei`) to whole bytes with `BigInt`. Reject malformed or unsupported quantities and live memory below the rendered value. `8192Mi` equals `8Gi`; byte counts one byte apart above `Number.MAX_SAFE_INTEGER` remain distinct. Add no general Kubernetes quantity parser or dependency. When omitting the quota, keep the exact live `spec.hard` and `status.hard` agreement, exact labels and other hard fields, and one free live PVC slot.
3. Higher memory triggers omission even when the PVC limits match. If the guarded state does not qualify for omission, refuse instead of lowering the quota. On fresh and `owners-ready` paths, also refuse a memory-driven omission if the live PVC limit is lower than rendered. Keep the recorded path's existing lower-PVC behavior. Equal memory adds no omission trigger. After a preflight that kept the quota, stop if a higher limit appears or the live spec and status disagree. If only live spec memory rises before final apply, stop before workload apply.
4. Omit the quota from server dry run and workload apply, not from the candidate hash. Keep the observed quota identifier (UID) and exact live hard values. When preserving raised memory, reject any UID or hard-field change at the existing lock and final-handoff checks; do not adopt the new values. Keep the current PVC-only recheck rules.

## Failure and recovery

Stop at the failed check without falling back to applying the quota. Correct the quota evidence or maintenance state before retrying through the existing guarded recovery path. Keep `9Gi` and use a candidate with preservation support. The older installer does not protect `9Gi`: with equal PVC limits, it can apply `8Gi`.

## Planned validation and delivery

Extend `scripts/release/tests/simple-workflows.test.mjs`. Cover raised memory on fresh, `owners-ready`, and `recorded` paths, including PVC `100`, PVC `10`, and the recorded lower-PVC exception. Assert omission from server dry run and workload apply and an unchanged candidate hash. Cover equal `8192Mi`, accepted byte counts one byte apart above `Number.MAX_SAFE_INTEGER`, lower or invalid memory, lower PVC on the other paths, and unrelated hard drift. Reject missing or disagreeing live memory at preflight, a spec-only memory raise after keep preflight, and a `9Gi` to `10Gi` raise or UID change at a preservation recheck. Assert no workload apply after a failed check. Keep existing PVC-only tests.

Run `npm run test:release` and `npm run release:validate`. Update the Azure deployment and database maintenance guides and the Azure foundation diagram. Use the [authoring guide](../authoring/README.md) to run `npm run docs:build`, `npm run docs:check-links`, `npm run docs:check-drift -- --base origin/v1`, `npm run docs:check-diagrams`, `npm run docs:check-flagship-diagrams`, and `npm run test:docs-diagrams`. Add a tooling-only changeset without a package version bump. Keep local fixture results separate from live deployment evidence.
