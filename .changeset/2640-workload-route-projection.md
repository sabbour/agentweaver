---
"Agentweaver.Environment": patch
---

Verify and project each first-start workload's exact model route from the
authenticated `RuntimeOwnerContext` in canonical egress mode
(`Environment:PlatformEgress:Mode=canonical`): validate `HostedCopilot` routes
with no model destination and direct `Byok` routes via
`RuntimeModelBindingsResolver` and `PlatformEgressHostValidator` against the
pinned policy, deployment ceiling, and admitted run intent before reservation,
while retaining the original apply/readback intent and `canonical_non_system_grant_unverified`
/ `canonical_egress_activation_required` guards.
