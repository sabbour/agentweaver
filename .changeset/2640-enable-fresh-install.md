---
"Agentweaver.Environment": patch
---

Enable guarded opt-in `--egress-mode canonical --canonical-preflight <file.json> --execute`
fresh installation in `deploy:kustomize` and `azure:deploy-from-commit`. The
installer verifies `Environment` canonical `list` RBAC, `PlatformPolicySourceClientTls`
keys/mounts/connectivity, target freshness, owner-authorized policy pin, and model
hosts before any write, creates `Namespace/agentweaver` with an atomic
`agentweaver.io/canonical-install-pin` annotation for exact replay only, stamps
canonical `Environment:PlatformEgress` and `DeployTimeModelHosts` runtime settings,
keeps `agenthost-platform-egress` System-only, omits `agenthost-model-egress`, and
preserves BuildTest deny-only and default `legacy` behavior.
