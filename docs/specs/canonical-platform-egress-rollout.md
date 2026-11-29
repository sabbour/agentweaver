# Specification: Admit canonical Platform Policy and cut over AgentHost egress

**Status:** Proposed.

This specification is for maintainers of Projects & Config, Environment, and Kubernetes deployment.

## Problem and goals

Use canonical Platform Policy for AgentHost egress and preserve existing restrictions while moving from the legacy deployment path.

## Non-goals

Keep source policy, Kubernetes provider admission, and packet-level verification distinct. Keep numeric budgets on their independent surfaces.

## Full-policy admission and recovery

### Intended behavior and requirements

Derive AgentHost egress from the canonical Agent Control Specification (ACS) Policy in Projects & Config (#2653, #2655). The source provides the provider-only split, finite compiler, source read and client, preparation, and reservation fence. Admission and activation remain open.

### Contracts and boundaries

- Raw, form, and compatibility edits use the same revision check and idempotency contract. Environment projects that revision into provider intent and keeps operational records separate. Reject unsupported rules and implicit widening; never fall back to another source. Keep current authorization, exact-host/private-range checks, and System exemptions. A revoked host cannot use stale readiness. Preflight accepts matching `Accepted` or `Enforced` state; `Accepted` describes provider acceptance.
- Keep the shared `identity-broker` Gateway as a System destination: `agentweaver-gateway`, `gateway.networking.k8s.io/gateway-name=identity-broker`, TCP 443. API and MCP access checks stay unchanged. [System destinations](https://github.com/sabbour/agentweaver/blob/v1/docs/architecture/environment-egress.md#full-policy-set-proof).
- Enroll clean targets before their first Sandbox starts; leave existing targets unchanged. Freeze Environment's affected inventory and reserve each apply. Protect System identities and prove the full effective Kubernetes and Cilium policy for the admitted population. Reuse target-wide checks without per-node proof. Projects rechecks authority and commits after every affected target has a matching current receipt. Keep starts closed until ready and retain restrictions during recovery.

### Acceptance and validation

Cover compiler equivalence, stale workloads, missing receipts, authorization and revision races, and restart/replay without a late commit. Run the existing install smoke check once per opted-in target. Keep provider tests separate from the Kata exact-host and install probes in the [egress provider architecture](https://github.com/sabbour/agentweaver/blob/v1/docs/architecture/environment-egress.md#platform-egress-provider-and-reconciler). Update docs and changesets.

### Rollout and compatibility

Enrollment stays off pending deployment wiring, a renewable separate Policy writer credential that preserves read-only reader access, and the Environment receipt handoff to Projects.

The ordinary Environment runtime has `SELECT` only on `environment.platform_policy_apply_reservations`, `environment.platform_policy_proof_holds`, and `environment.platform_policy_proof_receipts`. Preserve unrelated grants. Apply those read-only grants directly on fresh installations. For an existing installation, use the [approved stop-and-drain cutover](https://github.com/sabbour/agentweaver/issues/2659#issuecomment-7228696572) in a planned maintenance outage. Under the maintenance lock, persist recovery state, stop Environment, and verify that no non-terminal Environment Pods remain. Revoke `INSERT` and verify the resulting grants. Roll forward to the exact approved read-only image, restore the recorded replica count, and verify the rollout before clearing recovery state. Recover forward with the same plan and digests. This database and runtime cutover is separate from the provider installer cutover below.

### Admission barrier

Environment owns the active-target registry. Serialize enrollment and removal with Policy commits. A change affects every enabled target to which the Policy applies. Persist or replay preparation before provider effects; keep Kubernetes calls outside database transactions. A hold must name the current reservation for the same target. While a proof hold owns a target, reject a replacement reservation.

Projects sends prepared Policy over mutual TLS. Environment authenticates Projects, reads back the System-only Kubernetes object, and returns a receipt over that authenticated service path. Match target, generation, object UID, and `resourceVersion`. Commit after every affected target has a matching current receipt and Projects rechecks authority. A matching object is necessary; the proof also covers the combined Kubernetes and Cilium policy for the full admitted AgentHost population.

Require default deny for the full population. Treat authored ACS network denial separately from Cilium deny rules that form part of provider proof. A narrower Cilium deny cannot cancel a wider allow. Fail closed on unsupported policy semantics. Keep the release-managed System catalog and one-time deployment import. See the [finite compiler decision](https://github.com/sabbour/agentweaver/issues/2659#issuecomment-6805671912), [target receipts](https://github.com/sabbour/agentweaver/issues/2659#issuecomment-6961766531), [authority and full-policy decision](https://github.com/sabbour/agentweaver/issues/2659#issuecomment-6962272399), and [evaluator design](https://github.com/sabbour/agentweaver/issues/2659#issuecomment-7172482819).

### Proof identities

Proceed with #2659 using the approved minimum interface. Run the read-only reader, the writer, and the isolated preparation worker in three Pods. Each Pod uses its own Kubernetes service account, short-lived projected token, and identity check. Tokens stay in their own Pods.

Reuse the existing Environment proof code. The worker makes exactly two private calls: **Read evidence** to the reader for inventory and independent readback, and **Apply saved operation** to the writer for the guarded reserved update or abort marker. Add no separate service layer or general Kubernetes proxy.

Keep the existing mutual TLS contracts, administrator-signed cluster-to-guard mapping, registry-pinned public key, and Kubernetes admission enforcement unchanged. Enrollment and activation stay off.

See the [reviewed read-only ledger cutover](https://github.com/sabbour/agentweaver/issues/2659#issuecomment-7228696572) and [proof identities](https://github.com/sabbour/agentweaver/issues/2659#issuecomment-7250758693).

## Deployment bootstrap and cutover

See the [egress provider architecture](../architecture/environment-egress.md#platform-egress-provider-and-reconciler).

### Intended behavior and requirements

- `stampAgentHostModelEgress` writes deploy-time hosts to `Environment__PlatformEgress__DeploymentDestinations__<n>` instead of editing a Cilium object.
- The DNS-only seed and scoped Role have shipped. Keep the seed outside Kustomize, create it only when absent, and keep Environment permissions limited to the named policy.
- Preserve the effective egress policy when importing it. After explicit import, deployment and System hosts are protected bootstrap or release-managed rules in the same canonical Policy. Deploy-time host configuration is not a second writer. Preserve the named-object RBAC and provider ownership boundary and the #2633 capability gate. Activate mode changes through the canonical policy. Require authorized activation before widening access to `PublicHttps`.
- Remove legacy `agenthost-model-egress` only after the converged hash matches the desired hash.
- Extend the #2629/#2630 smoke probe: PublicHttps (BYOK hosts 401/403; IMDS and private address fail) and Allowlist (approved host works; non-approved host fails).

### Acceptance and validation

- Test that the installer inventories both objects, stops and re-inspects both after a partial apply, and rolls back only confirmed installer-created objects. Cover a pre-existing Role or RoleBinding.
- Deploy script tests. `deploy/k8s/README.md` and `docs/guide/deploy-to-azure.md` updated. Changeset.

Before installing the separate named role-based access control (RBAC) bundle, require administrator confirmation that Cilium is the selected provider. A permission error leaves provider selection unknown. Inspect and compare the named Role and RoleBinding before apply. Record which objects already exist and which this installation creates. Stop before apply if either object conflicts or cannot be inspected. After a partial apply, stop and re-inspect both objects before any retry or rollback. Rollback removes only objects confirmed as installer-created and preserves pre-existing objects and grants. Keep the default deployment and preflight unchanged. See the [reviewed installer design](https://github.com/sabbour/agentweaver/issues/2640#issuecomment-6891738656) and [canonical source cutover decision](https://github.com/sabbour/agentweaver/issues/2640#issuecomment-6754779073).
