---
"Agentweaver.Environment": patch
---

Add opt-in `--egress-mode canonical` plan-only rendering to `deploy:kustomize`.
Canonical mode writes validated, sorted model hostnames into the Environment
runtime ConfigMap, omits `agenthost-model-egress`, keeps the DNS-only
`agenthost-platform-egress` seed, and stops `--execute` before any writes.
