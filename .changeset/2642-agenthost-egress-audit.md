---
"Agentweaver.Environment": minor
---

Enable ACNS flow-log collection by default for AgentHost egress audits. New and existing AKS installs configure forwarding to the install workspace and grant Environment workspace-scoped Log Analytics Reader. Kustomize safely manages the single owned collector and requires a ready, DaemonSet-owned `ama-logs` pod on every sandbox node before an audit deployment. Narrow identity-only and `projects-config-only` stages keep audit disabled unless selected. Normal exact-source deployments pass the `allowed` default to the source helper; `off` remains an explicit override. AKS-only plans show the audit mode and later forwarding update.
