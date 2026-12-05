---
"Agentweaver.Abstractions": patch
"Agentweaver.Providers.Storage.AzureFiles": patch
"Agentweaver.Environment": patch
"Agentweaver.Orchestrator": patch
"Agentweaver.Projects.Config": patch
---

Reclaim opt-in disposable run-start workspaces (`RunWorkspaceReclaimPolicy = Delete`) during version 2 terminal cleanup under the owner lock after confirming Sandbox absence, no pending replacement, and exact provider claim deletion while keeping default `Retain` workspaces and configuration hashes unchanged.
