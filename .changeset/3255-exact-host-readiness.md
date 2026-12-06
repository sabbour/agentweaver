---
"Agentweaver.Identity": patch
"Agentweaver.Environment": patch
"Agentweaver.Orchestrator": patch
---

Route Orchestrator startup readiness revalidation (`RevalidateReadyAsync`)
through Environment's private
`GET /internal/runtime/v1/readiness/{runtimeInstanceId}/{revision}` route using
the pinned Pod transport and Environment client certificate, without changing
startup phase limits, permissions, or suspend/dispatch behavior.
