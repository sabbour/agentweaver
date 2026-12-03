---
"Agentweaver.AgentRuntime": patch
"Agentweaver.Identity": patch
"Agentweaver.Providers.Sandbox.AgentSandbox": patch
"Agentweaver.AgentHost": patch
"Agentweaver.Environment": patch
"Agentweaver.Gateway": patch
"Agentweaver.Orchestrator": patch
---

Restore AgentHost startup by requiring a trusted service client certificate
and accepting the existing platform token on runtime routes.
