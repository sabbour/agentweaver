# Specification: Admit canonical Platform Policy and cut over AgentHost egress

Control where AgentHost can send network traffic through the canonical
Platform Policy.
Keep existing shared Gateway access and its access checks. Prove safe
admission, enforcement and recovery for each affected target. This
specification governs live Policy edits and their affected enrolled targets.
The [fresh development installer design](./installer-egress-policy-cutover.md)
specifies how to pin one approved Policy for a new target.

## Problem and goals

Use the canonical Agent Control Specification (ACS) Platform Policy in Projects
& Config to authorize AgentHost egress without widening the effective network
policy.

Keep the provider separate from the Policy source. Read Policy over the
private service path and compile only supported rules. Reuse the saved
preparation record and exact readback, target reservation, full-policy check,
and proof receipts. Keep Environment ledger access read-only where specified
below. Return a current receipt for every affected target before Projects &
Config saves the Policy change.

## Intended behavior and requirements

1. Apply canonical Policy on targets configured to use it. Leave other
   targets on their current enforcement path.
2. Environment owns the active-target registry. Serialize target enrollment and
   removal with Policy commits. Keep the affected target list fixed during
   each Policy change.
3. Projects & Config prepares the canonical Platform Policy and sends the
   prepared Policy to Environment over mutual TLS. Environment authenticates
   Projects & Config before it accepts or processes the Policy.
4. Save or replay the preparation before the provider changes anything. Keep
   Kubernetes calls outside database transactions. Reserve each policy apply
   for its target. A proof hold must name that target's current reservation.
   Reject a replacement reservation while the hold is active.
5. Prepare the candidate without granting new non-System traffic. Prove the
   candidate's exact rules and the combined Kubernetes and Cilium policy for
   the full admitted AgentHost population. Require default-deny egress across
   that population. A narrower Cilium deny does not cancel a wider allow.
   Fail closed on unsupported policy semantics.
6. Read back the named System-only Kubernetes object. Match target, generation,
   object UID, and `resourceVersion`. The Environment receipt must also bind
   the preparation, target, reservation, and complete proof.
7. Return the receipt to Projects & Config over the authenticated service path.
   Projects & Config rechecks current authority and commits only after every
   affected target has a matching current receipt.
8. Expose a new non-System grant only after the authorized commit and
   matching enforcement proof for the target and revision. Verify effective
   policy after activation. Keep Sandbox starts closed until the target is
   ready. A revoked host cannot use stale readiness. Retain the last verified
   restrictions during failure and recovery.

## Contracts and boundaries

- Raw, form, and compatibility edits use the same revision and idempotency
  contract. Environment projects the admitted revision into provider intent and
  keeps operational records separate.
- Reject unsupported rules and implicit widening. Do not fall back to another
  policy source. Preserve current authorization, exact-host and private-range
  checks, and System exemptions.
- Preflight accepts only matching `Accepted` or `Enforced` state. `Accepted`
  means the provider accepted the request. Projects & Config still needs a
  current receipt from every affected target before it saves Policy.
- Keep the shared `identity-broker` Gateway as a System destination:
  `agentweaver-gateway`,
  `gateway.networking.k8s.io/gateway-name=identity-broker`, TCP 443. Do not
  change API or Model Context Protocol (MCP) access checks. See
  [System destinations](https://github.com/sabbour/agentweaver/blob/v1/docs/architecture/environment-egress.md#full-policy-set-proof).
- Keep authored ACS network denial separate from Cilium deny rules used in the
  provider proof.
- Preserve the mutual TLS service contract and the permissions of each
  identity that reads, applies, or proves the policy.

### Seal and RBAC boundary

`ValidatingAdmissionPolicy/environment-platform-policy-sealed-epoch` and
`ValidatingAdmissionPolicyBinding/environment-platform-policy-sealed-epoch`
(`deploy/k8s/rbac/platform-egress-proof/` and
`deploy/k8s/rbac/platform-egress-proof/seal/`) guard in-scope `NetworkPolicy`,
`CiliumNetworkPolicy`, `CiliumClusterwideNetworkPolicy`, `Namespace`, `Pod`
label, `CiliumEndpoint`, and policy CRD changes. Kubernetes does not invoke a
`ValidatingAdmissionPolicy` to guard mutations to `ValidatingAdmissionPolicy`
or `ValidatingAdmissionPolicyBinding` objects (`admissionregistration.k8s.io`),
so `platform-policy-fence.yaml` contains no self-match rules.

Protecting the admission policy and binding relies on existing authorized
cluster-administrator RBAC boundaries rather than new role grants. Across the
checked-in manifests in `deploy/k8s/`:

- **Proof identities** (`deploy/k8s/rbac/platform-egress-proof/`):
  - `environment-platform-policy-worker` has no Kubernetes policy-read or
    policy-write `Role`, `ClusterRole`, `RoleBinding`, or `ClusterRoleBinding`.
  - `environment-platform-policy-reader` holds `Role/environment-platform-policy-reader`
    (`list` on `networkpolicies.networking.k8s.io` and
    `ciliumnetworkpolicies.cilium.io`; `get` on
    `ciliumnetworkpolicies.cilium.io/agenthost-platform-egress`) and
    `ClusterRole/environment-platform-policy-reader` (`list` on
    `ciliumclusterwidenetworkpolicies.cilium.io`; `get` on
    `namespaces/agentweaver`), bound only to
    `ServiceAccount/environment-platform-policy-reader`.
  - `environment-platform-egress-writer` holds
    `Role/environment-platform-egress-writer` (`get` and `update` on
    `ciliumnetworkpolicies.cilium.io/agenthost-platform-egress`), bound only to
    `ServiceAccount/environment-platform-egress-writer`.
- **Environment runtime identity** (`environment`): has no RBAC roles or
  bindings in the default workload Kustomize apply set. The optional
  `deploy/k8s/rbac/platform-egress/` bundle grants only `get`, `update`, and
  `patch` on `ciliumnetworkpolicies.cilium.io/agenthost-platform-egress`. The
  proposed `deploy/k8s/proposed/environment-agent-sandbox-rbac.yaml` grants only
  sandbox, pod, PVC, `ciliumnetworkpolicies`, `runtimeclasses`, `storageclasses`,
  and `persistentvolumes` verbs.
- **Workload, migration, and probe identities**: `events-and-sessions`,
  `knowledge`, `orchestrator`, `projects-config`, `gateway`, `mcp`, `web`,
  `identity-broker`, `p1-postgres-migration`, `identity-broker-migration`,
  `projects-config-migration`, and `foundation-probe` have no checked-in
  Kubernetes `Role`, `ClusterRole`, `RoleBinding`, or `ClusterRoleBinding`
  grants.

Evaluating the checked-in `ClusterRole` and `ClusterRoleBinding` manifests
(including `ServiceAccount`, `User`, and Kubernetes `ServiceAccount` group
subjects `system:serviceaccounts`, `system:serviceaccounts:agentweaver`, and
`system:authenticated`, as well as wildcard rules) shows no effective grant
for any of these identities to create, update, patch, or delete
`ValidatingAdmissionPolicy/environment-platform-policy-sealed-epoch` or
`ValidatingAdmissionPolicyBinding/environment-platform-policy-sealed-epoch`,
and no binding to an unknown `ClusterRole`.

Before relying on the seal on a live cluster, operators verify effective live
grants—including wildcard rules and group-derived bindings—on
`validatingadmissionpolicies`, `validatingadmissionpolicybindings`, `roles`,
`rolebindings`, `clusterroles`, and `clusterrolebindings` for all cluster
subjects (for example with `kubectl auth can-i` and
`kubectl get clusterrolebindings,rolebindings`). These checks and policy
snapshots show the state at the time of each read. Continuous enforcement
requires separate evidence.

## Failure and recovery

- Fail closed when policy evaluation, inventory, readback, identity, authority,
  revision, reservation, or receipt validation fails.
- Keep no successful receipt when inventory, readback, or epoch validation
  conflicts with the reserved target.
- Replay an exact request from its saved preparation or reservation. Do not
  create a late commit after restart if the current target receipt is absent or
  stale.
- Recover by retaining the last effective restrictions, resolving the failed
  target, and retrying the same reserved operation. Do not enroll or activate a
  target through a fallback path.
- The existing proof-ledger upgrade keeps the ordinary Environment runtime on
  `SELECT` only for `environment.platform_policy_apply_reservations`,
  `environment.platform_policy_proof_holds`, and
  `environment.platform_policy_proof_receipts`. Preserve unrelated grants.

## Acceptance and validation

| Criterion | How to verify |
| --- | --- |
| The exact-host allowlist authorizes no other host. | Evaluate the combined policy and probe the allowed host and an unapproved host. |
| Target enrollment and removal cannot change the affected target set during a Policy commit. | Race each registry change against a Policy commit and verify that the affected target set stays fixed until the commit finishes. |
| Environment authenticates Projects & Config before accepting or processing a prepared Policy. | Send a prepared Policy without the Projects & Config identity. Verify rejection before preparation or provider work. |
| A target cannot start a Sandbox before it is ready. | Try to start a Sandbox on an enrolled target that is not ready. Verify the start is blocked. |
| Preparation, reservation, proof, and receipt bind the same target and generation. | Unit, database, and service tests |
| Missing or stale receipts, authority and revision races, and restart replay cannot commit. | Failure-path and recovery tests |
| Unsupported semantics and any effective widening fail closed. | Compiler, full-policy evaluator, and end-to-end admission tests |
| Preparation cannot expose a new non-System grant. | Probe traffic during preparation, after a failed or stale proof, and after the matching proof and commit. Observe denial until both are in place and verify the resulting effective policy. |
| Revoked hosts, private addresses, and non-approved hosts stay blocked while approved exact hosts pass. | Provider and [Kata exact-host probes](../architecture/environment-egress.md#platform-egress-provider-and-reconciler) |
| Each opted-in target passes its install check once. | Run the [install check](../guide/deploy-to-azure.md#8-verify-the-installation) during deployment. Reuse one shared proof result; do not repeat a check that observes the same target, revision, and ledger state. |

Add focused docs and a changeset with the implementation.
Reuse merged proof-identity and ledger regressions. Target-specific install,
effective-readback, revocation, and recovery evidence remain required for
every affected target.

## Rollout and compatibility

Deploy-time model hosts enter the provider as configuration, not as a second
policy writer. The [fresh development installer design](./installer-egress-policy-cutover.md)
covers verification and activation of one target against its pinned Policy.
The live edit workflow above, including multi-target reservations, receipts,
and Policy commits, applies to enrolled targets affected by a live Policy edit.

<a id="open-questions-and-decisions"></a>

## Open design questions

The first group of rollout targets and any wider network mode remain open.
Test admission and recovery with the existing exact-host allowlist.
