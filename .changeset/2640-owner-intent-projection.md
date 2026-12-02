---
"Agentweaver.Environment": patch
---

Compute the owner-projected `CompiledEgressIntent` inside
`ApplyAndVerifyCoreAsync` for authenticated canonical first-start workloads,
preserving non-model admitted rules, keeping only the owner's exact TCP/443
`ModelEndpoint` rule (or none for `HostedCopilot`), rejecting missing owner
destinations and incomplete DNS without adding DNS rules after compilation,
and rebuilding `PurposeGroups` and `RequiresL7Mediation` while keeping
`canonical_non_system_grant_unverified` and `canonical_egress_activation_required`
refusals intact.
