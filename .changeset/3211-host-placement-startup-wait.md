---
"Agentweaver.Providers.Sandbox.AgentSandbox": patch
"Agentweaver.Environment": patch
"Agentweaver.Orchestrator": patch
---

Keep one first-start placement request open while the same owned Sandbox Pod gets
an address and its AgentHost starts listening. The placement cutoff is 120 seconds
inside the existing 180-second startup continuation, and new leases use a
100-second scheduling budget.
