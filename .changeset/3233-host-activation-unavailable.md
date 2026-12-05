---
"Agentweaver.Identity": patch
"Agentweaver.Environment": patch
---

Keep AgentHost HTTP 503 distinct from access denial during plain first
activation. Environment returns a sanitized HTTP 503 with
`runtime_owner_unavailable`, and Orchestrator records the pending activation
step with that reason.
