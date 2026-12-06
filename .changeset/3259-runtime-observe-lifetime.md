---
"Agentweaver.Identity.Broker": patch
---

Extend the standard Identity Broker runtime Observe credential lifetime (`IdentityBroker__RuntimeBootstrap__SourceLifetime`) from 2 minutes to 10 minutes across Kubernetes and Azure configuration, preserving existing expiry caps.
