---
"Agentweaver.Abstractions": patch
"Agentweaver.Providers.Sandbox.AgentSandbox": patch
---

Sandbox placement now evaluates only Scheduled, ImageReady, and Started
deadlines and keeps a timely verified endpoint pending without applying Host
configuration or readiness deadlines.
