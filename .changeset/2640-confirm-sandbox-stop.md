---
"Agentweaver.Abstractions": patch
"Agentweaver.Environment": patch
"Agentweaver.Providers.Sandbox.AgentSandbox": patch
---

Confirm an interrupted retiring Sandbox stop by checking that the exact claim,
warm pool, template, and claim-linked or operation-labelled `Sandbox` and `Pod`
children are absent without sending a second delete, then detach the workspace
and complete the original `Unknown` release attempt with `KnownOwnedAbsent`.
