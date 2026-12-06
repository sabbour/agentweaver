---
"Agentweaver.Orchestrator": patch
---

Keep one root or child first-start placement request open for 180 seconds
while the same owned Sandbox starts. After a valid placement receipt, use a
fresh 180-second window for registration through readiness. Local placement
expiry blocks the saved placement step, while provider-returned startup budget
failures keep their existing behavior.
