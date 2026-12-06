---
"Agentweaver.AgentRuntime": patch
"Agentweaver.AgentHost": patch
"Agentweaver.Environment": patch
"Agentweaver.Orchestrator": patch
---

Give new Sandbox leases 60 seconds for AgentHost Ready, preserve the
180-second total budget, and emit a safe structured warning for activation
startup failures. Guard Ready budget rollouts and rollbacks with the existing
read-only startup cutover check and exact transition proof.
