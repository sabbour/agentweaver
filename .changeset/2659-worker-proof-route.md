---
"Agentweaver.Environment": minor
"Agentweaver.Projects.Config": minor
---

Route Platform Policy proof and post-commit reconciliation over a dedicated mutual TLS channel (`PlatformPolicyProof`) from Projects & Config (`ProjectsConfig:PlatformPolicyProof:Tls`) to the Environment Worker (`Environment:PlatformPolicyProof:ProjectsTls` and `Kestrel:Endpoints:PlatformPolicyProof:Url`), keeping `ProviderHostRequest` and `Reader`/`Writer` channels separate. Reject the Worker endpoint or TLS profile on non-Worker roles, require Worker identity and authoritative committed-head checks before freezing (treating `native_acs_policy_not_found` as no first head), and look up committed replay receipts before resolving the proof client.
