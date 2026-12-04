---
"Agentweaver.Identity": patch
"Agentweaver.Identity.Broker": patch
"Agentweaver.Projects.Config": patch
"Agentweaver.Environment": patch
---

Opt the Projects & Config and Environment `ProviderHostRequest` channels and Broker `ProviderRemovalLegacyCheck` into `KestrelEndpointComposition` wildcard bind-address parsing (`+` and `*` hosts with explicit port and optional trailing slash) and sibling port-collision checks while rejecting malformed wildcard URLs before normalization.
