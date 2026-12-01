---
"Agentweaver.Orchestrator": patch
---

Reject `404 Not Found` from the current project spend-budget read as
`projects_run_selection_contract_invalid` (`502 Bad Gateway`) instead of
treating it as an empty project budget list.
