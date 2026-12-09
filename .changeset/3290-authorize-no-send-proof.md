---
"Agentweaver.AgentRuntime": patch
"Agentweaver.Identity": patch
"Agentweaver.Orchestrator": patch
---

Return no-send proof from AgentHost when pre-send workflow-generation
`authorize` or `authorize-content` returns a validated HTTP 503
`runtime_native_policy_unavailable` and checkpoint evidence proves no model
request was sent. Log a structured warning with the run ID when terminal
cleanup remains pending without proof.
