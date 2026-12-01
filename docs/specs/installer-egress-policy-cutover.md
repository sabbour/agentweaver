# Specification: Preserve network protection during installer cutover

The installer currently includes `agenthost-model-egress.yaml` in
[Kustomize](../../deploy/k8s/base/kustomization.yaml) and stamps deploy-time
destinations into it in the default `legacy` egress mode. The canonical Policy
provider owns the replacement configuration for targets that use it.
In plan-only `canonical` mode (`--egress-mode canonical` without `--execute`),
the installer validates, deduplicates, and sorts the model hosts from the final
AgentHost configuration into the Environment runtime configuration, omits
`agenthost-model-egress.yaml` from that render, and keeps the DNS-only
`agenthost-platform-egress` seed. Running `--egress-mode canonical` with
`--execute` stops before any cluster or database writes until the guarded proof
route and target prerequisites are ready. Existing legacy access grants remain
until the target completes the safe handoff.

After implementation, a target using canonical Policy will pass deploy-time
destinations as provider input rather than editing a second writable policy.
Use the implementation's supported deployment-destination input. Keep its
spelling owned by the active configuration contract rather than duplicating
it here.
Retain the last verified restrictions through preparation and handoff.
Prove that the replacement enforces the exact rules without relying on access
granted by the old policy.
Expose new non-System grants after authorized commit and matching
enforcement proof. If inspection, application or readback fails, stop
cutover, retain the last verified restrictions and preserve pre-existing
objects. Resume against the same intended policy.

**Acceptance:** Test missing objects, existing objects, and a partial apply.
Evaluate the replacement's exact rules without counting access granted by the
old policy.
Probe a newly proposed host during preparation and observe denial. For
target-specific acceptance, prove the host is denied without relying on any
legacy grant. After handoff, read back the effective policy and probe an
approved and an unapproved host. On failure, verify the last verified
restrictions remain in effect. Apply the
[canonical egress rules](./canonical-platform-egress-rollout.md) to
that target.
