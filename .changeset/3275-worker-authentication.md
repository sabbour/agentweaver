---
"Agentweaver.Orchestrator": patch
---

Pass the queued `RuntimeActorAuthorization` directly to the locked runtime registration lookup in workflow and work-plan generation workers instead of reauthenticating a stand-in `HttpContext` outside the HTTP pipeline, and recheck both queued credentials before recording send admission.
