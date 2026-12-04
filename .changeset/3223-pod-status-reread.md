---
"Agentweaver.Abstractions": patch
"Agentweaver.Providers.Sandbox.AgentSandbox": patch
"Agentweaver.Environment": patch
---

Retry a status-only Pod `resourceVersion` update within the existing five-second
wait on endpoint-bearing fresh-start bootstrap and profile reads while keeping
strict, checkpoint-recovery, and workspace-resume reads unchanged.
