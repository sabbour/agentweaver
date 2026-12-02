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

## Read-only Kata install verification

The release operator can replay a bounded capture with
`scripts/release/verify-kata-egress.mjs`. The command reads two local JSON
files. The independently pinned expectation identifies the exact cluster,
namespace UID, isolated Kata workload UID, candidate Cilium policy identity,
policy resource version, intent generation and hash, complete policy-record
digest, probe window, and destinations. The captured record provides the same
bindings, complete policy inventories at both ends of the window, five probe results,
native Kubernetes Pod and Service readbacks, and matching Hubble Cilium flows.
Pod and Service UIDs come from Kubernetes readbacks. Application observations
provide result data, destination, and source address and port. Cilium flows
carry the corresponding source connection, destination, protocol, verdict, and
policy-drop reason.

The verifier requires successful approved HTTPS, DNS, and owner-Service
observations with matching forwarded flows. It requires a timeout and a
matching Cilium `DROPPED` flow for both an unapproved destination and an
excluded address. It rejects a legacy `agenthost-model-egress` policy,
overlapping grants, binding drift, inventory drift, missing evidence,
contradictory results, and a timeout that has no matching policy drop.

The complete deterministic policy-record digest includes each object UID,
specification, and resource version. Kubernetes list resource versions are
required diagnostic data but are outside that digest. The opaque proof-ledger
snapshot ID is not part of the input. This lets the verifier accept a harmless
collection-version change while rejecting object drift.

The operator command accepts either `--capture <bounded-capture.json>` or
`--sources <native-source.json>`. The source form maps native Kubernetes Pod
and Service readbacks, policy inventories, application observations, and
Cilium flow exports into the verified capture fields. The source-to-capture
mapping rejects Pod runtime-class or label drift before replay.

This is an offline replay of operator evidence. The verifier does not run
Kubernetes commands, contact a target, mutate resources, sign a receipt, or
grant product authority. Its pass result means that the bounded capture matches
the pinned expectation. `captureClass: "fixture-test-data"` is test data and
cannot support a live result. A `sanitized-exact-capture` retains the
`offline-capture-replay` scope and does not activate canonical execution.
Sanitization must preserve the target, UID, revision, connection, and
destination relationships used by the verifier.
