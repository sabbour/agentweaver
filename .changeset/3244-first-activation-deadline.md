---
"Agentweaver.Environment": patch
---

Give plain root and child first activation a dedicated 180-second Host
transport while keeping all other runtime calls on the shared 20-second
transport. Preserve direct Pod TLS, endpoint and response bounds, caller
cancellation, and existing authority, placement, and error checks.
