---
"Agentweaver.AgentRuntime": patch
"Agentweaver.Identity": patch
"Agentweaver.Orchestrator": patch
---

Save proof when the assigned AgentHost stops at the policy snapshot read before
calling the model for workflow generation. Cancellation cleanup uses the proof
for the exact job. A lost reply leaves cleanup pending.
