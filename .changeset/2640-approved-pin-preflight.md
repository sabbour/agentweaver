---
"Agentweaver.Projects.Config": patch
"Agentweaver.Gateway": patch
---

Add read-only Platform Policy install preflight (`POST /api/policies/platform/preflight`,
Gateway `preflightPlatformNativeAcsPolicy`, and CLI `agentweaver policy preflight`)
to verify the approved Platform Policy pin, stream-linked `sourceEpoch` governance
decision, and requested TCP/443 model host subset without writing state.
