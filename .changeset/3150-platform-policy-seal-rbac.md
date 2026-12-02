---
---

Remove unsupported `ValidatingAdmissionPolicy` self-match rules from `deploy/k8s/rbac/platform-egress-proof/platform-policy-fence.yaml`, document the existing cluster-administrator RBAC boundary and live-grant check in `docs/specs/canonical-platform-egress-rollout.md`, `docs/architecture/environment-egress.md`, and `deploy/k8s/README.md`, and verify checked-in RBAC manifests in `scripts/release/tests/environment-rbac.test.mjs`.
