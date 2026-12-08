---
"Agentweaver.Orchestrator": patch
---

Wire `LoopbackCrlEndpoint` and `KestrelEndpointComposition.AddHostingUrlFallback` in Orchestrator to serve `/ca.crl` on loopback HTTP while preserving the main HTTPS listener on port 8443, mount dedicated `RuntimePolicyRead` TLS Secrets and `service-backend-crl`, and validate certificates, CRL signature/time/applicability, and image loopback support before cluster writes.
