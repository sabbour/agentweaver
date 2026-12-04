---
"Agentweaver.Environment": patch
"Agentweaver.Identity": patch
"Agentweaver.Orchestrator": patch
---

Return `runtime_startup_time_budget_exceeded` when first-start placement observes
a verified `Scheduled` phase budget failure on the same nonterminal Pod, and
preserve that code through the Orchestrator root and child placement calls
without continuing to registration or Host activation.
