---
"Agentweaver.Environment": patch
"Agentweaver.Orchestrator": patch
---

Allow a fresh Host to wait for cold Kata node scheduling and full startup by
using a 300-second Scheduled budget and a 600-second lease-to-Ready total.
Align the placement, continuation, first-activation, and startup cutover
windows with those budgets.
