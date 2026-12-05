---
"Agentweaver.Environment": patch
"Agentweaver.Orchestrator": patch
---

Block coordinator-root first-start before Environment lifecycle creation when
the accepted model is missing its source mode, Hosted Copilot connection, or
exact BYOK credential reference. Preserve the precise blocked reason on replay.
