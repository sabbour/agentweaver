# Specification: Preserve network protection during installer cutover

The installer currently includes `agenthost-model-egress.yaml` in
[Kustomize](../../deploy/k8s/base/kustomization.yaml) and stamps deploy-time
destinations into it. The canonical Policy provider owns the replacement
configuration for targets that use it.

For a target using canonical Policy, pass deploy-time destinations as
provider input rather than editing a second writable policy. Use
`Environment__PlatformEgress__DeploymentDestinations__<n>` for that input.
Retain the last verified restrictions through preparation and handoff.
Prove the replacement's exact rules independently of the old grant. A
successful request through the old policy cannot prove the replacement.
Expose new non-System grants after authorized commit and matching
enforcement proof. If inspection, application or readback fails, stop
cutover, retain the last verified restrictions and preserve pre-existing
objects. Resume against the same intended policy.

**Acceptance:** Test missing and existing objects and a partial apply.
Evaluate the replacement's exact rules without crediting the old grant.
Probe a newly proposed host during preparation and observe denial. After
handoff, read back the effective policy and probe an approved and an
unapproved host. On failure, verify the last verified restrictions remain
in effect. Apply the
[canonical egress rules](./canonical-platform-egress-rollout.md) to
that target.
