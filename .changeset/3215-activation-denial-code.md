---
"Agentweaver.AgentRuntime": patch
"Agentweaver.AgentHost": patch
---

Log one structured AgentHost warning with an allowlisted reason code and
Host trace ID when authenticated `POST /runtime/v1/configure/activate`
returns HTTP 403.
