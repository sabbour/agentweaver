---
"Agentweaver.AgentHost": patch
"Agentweaver.EventsAndSessions": patch
"Agentweaver.Gateway": patch
"Agentweaver.Identity.Broker": patch
"Agentweaver.Mcp": patch
"Agentweaver.Orchestrator": patch
---

Pin `Microsoft.Bcl.Cryptography` to `10.0.16` in OpenIddict-consuming services to resolve `GHSA-jhxf-6qff-p2jg` (`NU1903`) and update affected NuGet lockfiles.
