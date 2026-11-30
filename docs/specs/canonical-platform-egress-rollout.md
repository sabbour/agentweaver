# Specification: Admit canonical Platform Policy and cut over AgentHost egress

**Status:** The source contains the preparation, evaluation, reservation, proof,
and read-only ledger pieces. The v1.1.0 admission, enrollment, and receipt
handoff remain to be implemented.

This specification is for maintainers of Projects & Config, Environment, and
Kubernetes deployment. Its v1.1.0 scope is AgentHost egress on clean targets
that operators explicitly opt in to the `Allowlist` mode.

## Problem and goals

Use the canonical Agent Control Specification (ACS) Platform Policy in Projects
& Config to authorize AgentHost egress without widening the effective network
policy.

The source now provides the provider-only split, finite compiler, private policy
source and client, durable preparation journal, exact preparation read,
full-policy evaluator, reservation fence, proof receipts, and read-only
Environment ledger grants and cutover (#2933, #3046, #3075, #2966, #3090).
The remaining work is to admit an eligible Policy, enroll clean targets, and
return each target's receipt to Projects & Config before commit.

## Non-goals

- Do not migrate, enroll, or change existing targets in v1.1.0.
- Do not enable `PublicHttps` in v1.1.0. The minimum viable product (MVP)
  supports `Allowlist` only.
- Do not treat source policy, Kubernetes admission, or packet-level
  verification as the same control.
- Do not duplicate the deployment bootstrap and cutover procedure owned by
  [#2640](https://github.com/sabbour/agentweaver/issues/2640).
- Do not add per-node proof, a separate general Kubernetes proxy, or numeric
  budget behavior to this specification.

## Intended behavior and requirements

1. Enroll a target only when an operator opts in before the target starts its
   first Sandbox. Refuse enrollment for an existing target.
2. Environment owns the active-target registry. Serialize target enrollment and
   removal with Policy commits. Freeze the affected target inventory for each
   Policy change.
3. Projects & Config prepares the canonical Platform Policy and sends the
   prepared Policy to Environment over mutual TLS. Environment authenticates
   Projects & Config before it accepts or processes the Policy.
4. Persist or replay the preparation before any provider effect. Keep
   Kubernetes calls outside database transactions. Reserve each target apply.
   A proof hold must name the current reservation for the same target. Reject a
   replacement reservation while that hold owns the target.
5. Apply the `Allowlist` candidate, then prove the combined Kubernetes and
   Cilium policy for the full admitted AgentHost population. Require
   default-deny egress across that population. A narrower Cilium deny does not
   cancel a wider allow. Fail closed on unsupported policy semantics.
6. Read back the named System-only Kubernetes object. Match target, generation,
   object UID, and `resourceVersion`. The Environment receipt must also bind
   the preparation, target, reservation, and complete proof.
7. Return the receipt to Projects & Config over the authenticated service path.
   Projects & Config rechecks current authority and commits only after every
   affected target has a matching current receipt.
8. Keep Sandbox starts closed until the target is ready. A revoked host cannot
   use stale readiness. Keep the effective restrictions during failure and
   recovery.

## Contracts and boundaries

- Raw, form, and compatibility edits use the same revision and idempotency
  contract. Environment projects the admitted revision into provider intent and
  keeps operational records separate.
- Reject unsupported rules and implicit widening. Do not fall back to another
  policy source. Preserve current authorization, exact-host and private-range
  checks, and System exemptions.
- Preflight accepts only matching `Accepted` or `Enforced` state. `Accepted`
  means provider acceptance and leaves Policy commit to the receipt barrier.
- Keep the shared `identity-broker` Gateway as a System destination:
  `agentweaver-gateway`,
  `gateway.networking.k8s.io/gateway-name=identity-broker`, TCP 443. Do not
  change API or Model Context Protocol (MCP) access checks. See
  [System destinations](https://github.com/sabbour/agentweaver/blob/v1/docs/architecture/environment-egress.md#full-policy-set-proof).
- Keep authored ACS network denial separate from Cilium deny rules used in the
  provider proof.
- The MVP uses three Pods: a read-only reader, a writer, and an isolated
  preparation worker. Give each Pod its own Kubernetes service account,
  short-lived projected token, and identity check. Keep each token in its own
  Pod.
- The worker uses exactly two private calls: **Read evidence** calls the reader
  for inventory and independent readback; **Apply saved operation** calls the
  writer for the guarded reserved update or abort marker. Add no separate
  service layer or general Kubernetes proxy.
- Before enrollment, add the required administrator-signed cluster-to-guard
  mapping, registry-pinned public key, and Kubernetes admission enforcement.
  These are design requirements, not current source behavior. Preserve the
  mutual TLS service contract.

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

1. **Criterion:** Clean-target opt-in admits `Allowlist`, refuses existing
   targets, and leaves `PublicHttps` disabled. **How to verify:** Enrollment
   and provider admission tests. **State or evidence:** Planned.
2. **Criterion:** Preparation, reservation, proof, and receipt bind the same
   target and generation. **How to verify:** Unit, database, and service tests.
   **State or evidence:** Planned.
3. **Criterion:** Missing or stale receipts, authority and revision races, and
   restart replay cannot commit. **How to verify:** Failure-path and recovery
   tests. **State or evidence:** Planned.
4. **Criterion:** Unsupported semantics and any effective widening fail
   closed. **How to verify:** Compiler and full-policy evaluator tests.
   **State or evidence:** Partial source coverage; end-to-end admission
   remains planned.
5. **Criterion:** The three-Pod design exposes exactly the two private worker
   calls. **How to verify:** Kubernetes manifest and transport-contract tests.
   **State or evidence:** Planned.
6. **Criterion:** Revoked hosts, private addresses, and non-approved hosts
   remain blocked while approved exact hosts pass. **How to verify:** Provider
   and [Kata exact-host probes](../architecture/environment-egress.md#platform-egress-provider-and-reconciler).
   **State or evidence:** Planned.
7. **Criterion:** Each opted-in target passes its install check once.
   **How to verify:** The canonical [install smoke check](../guide/deploy-to-azure.md#8-verify-the-installation).
   **State or evidence:** Run during deployment.

Add focused docs and a changeset with the implementation.

## Rollout and compatibility

v1.1.0 leaves current targets on their existing path. Operators must create a
clean target, install the #2640 deployment prerequisites, and explicitly opt
that target into `Allowlist`. No migration or in-place conversion is part of
the MVP.

The #2659-specific deployment integration is limited to making the deploy-time
model-host grant available before clean-target enrollment.
`stampAgentHostModelEgress` writes those hosts to
`Environment__PlatformEgress__DeploymentDestinations__<n>`. That configuration
is an input, not a second policy writer.
Follow [#2640](https://github.com/sabbour/agentweaver/issues/2640) for the
deployment bootstrap, RBAC bundle, rollback procedure, and provider installer
cutover.

## Open questions and decisions

- Define the authenticated Projects-to-Environment receipt handoff and its
  durable retry and authority checks.
- Define the clean-target enrollment record and the commit barrier across all
  affected opted-in targets.
