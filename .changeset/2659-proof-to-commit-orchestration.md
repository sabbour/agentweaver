---
"Agentweaver.Environment": minor
"Agentweaver.Projects.Config": minor
---

Wire authenticated proof-to-commit orchestration and post-commit reconciliation for canonical Platform Policy updates: Projects & Config triggers Environment `POST /internal/egress/platform-policy/prove` before `WriteGuardedPlatformAsync` and `POST /internal/egress/platform-policy/reconcile` after commit over the pinned mutual TLS channel, Environment freezes the enrolled target, runs `PlatformPolicyProofCoordinator.ProveAsync` (fixing regex brace escaping in `PlatformPolicyProofStore` receipt queries), reconciles via `PlatformEgressReconciler.ReconcileAsync`, and consumes `Environment:NetworkPolicy:Cilium:DeployTimeModelHosts` in `Allowlist` snapshots while keeping pre-commit proof System-only.
