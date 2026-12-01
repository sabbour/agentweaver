---
"Agentweaver.Gateway": minor
"Agentweaver.Identity": minor
"Agentweaver.AgentRuntime": minor
"Agentweaver.Orchestrator.Core": minor
"Agentweaver.Orchestrator": minor
---

Add durable, exact-correlation text-only WorkPlan generation and the native
full workflow delivery acceptance journey. The Gateway now verifies and
forwards the separate project-writer authority for plan generation, terminal
reconciliation covers plan jobs, and the runner executes and checks the full
casting-to-task-completion path with exact disposable-project cleanup.
AgentHost writes the exact root completion to the authenticated owner ledger
before it returns success, so a lost response recovers without a second send.
Work-plan generation reads stay outside the product MCP surface, and the native
full-flow acceptance case covers the generation status and result operations.
