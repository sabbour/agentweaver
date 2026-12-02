---
"Agentweaver.Environment": patch
---

Carry the authenticated `RuntimeOwnerContext` for coordinator and child
first-start into `EnvironmentEgressManager.VerifyNetworkForSandboxAsync` and
first-start runtime placement reads, validate the owner context, verify the
projected `CompiledEgressIntent` against Cilium readback, and recheck the
post-readback projected intent hash while keeping canonical start and
non-System grant refusals closed.
