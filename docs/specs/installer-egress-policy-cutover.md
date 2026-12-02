<a id="specification-preserve-network-protection-during-installer-cutover"></a>

# Specification: Protect network access on fresh development installs

**Status:** Reviewed design; implementation pending.

Keep outbound network access within one approved Platform Policy on one fresh
development target. [Live policy edits on enrolled targets](./canonical-platform-egress-rollout.md)
follow a separate process.

## Current source behavior

The [installer](../../scripts/release/deploy-kustomize.mjs) defaults to
`legacy`. The `--egress-mode canonical` preview omits `agenthost-model-egress`
and keeps the DNS-only `agenthost-platform-egress` seed. In canonical mode, it
also excludes Pods with the `agentweaver.dev/buildtest-role` label from
`NetworkPolicy/allow-dns-egress` while keeping DNS access for other Pods in
`agentweaver`. It grants no access.
Add `--canonical-preflight <approved-input.json>` to repeat read-only checks
of Kubernetes and PostgreSQL freshness, the approved policy, and the rendered
model hosts. Preflight reports the result without reserving the target.
`--egress-mode canonical --execute` stops before cluster or database writes.

## Intended behavior

1. **Check the target and policy before writing.** The installer verifies
   approval through the authenticated policy owner. It fixes the target,
   policy ID and revision, and content SHA-256 for the install. Reject an
   existing installation, a changed target or pin, missing approval, an
   unverifiable revision, a hash mismatch, or a configured model host and port
   outside the policy.
2. **Limit each workload's access.** The installer verifies that the shared
   policy grants System traffic only. Environment binds each workload's rules
   to its current generation.
   Allow a model host and port only when the pinned policy, deployment
   configuration, and run authorization all permit it. Deny other traffic
   by default. Keep existing private-range exclusions and System exceptions.
   Keep BuildTest command and output-collector policies deny-only.
3. **Verify the applied configuration before starting a workload.** Environment
   verifies current approval and reads back all rules that apply to the
   workload for the exact target, pin, and workload generation. It rejects
   unexpected overlapping grants, even if the rules it applied match.
   AgentHost starts without a traffic probe when the configuration matches.
   Keep starts closed if an apply is partial,
   configuration readback fails, or approval, policy, or workload generation
   changes before start.
4. **Recover and revoke without widening access.** If preparation, activation,
   or readback fails, keep starts closed and retain the last verified
   restrictions. After resolving the failure, retry the same operation on the
   same target with the original pin. Do not fall back to legacy grants.
   On authenticated withdrawal, Environment must verify a generation-bound
   deny-all replacement or confirm that the workload
   stopped. A stale generation cannot restore access. A failed authority read
   blocks new starts but is not a withdrawal.

## Source acceptance

| Check | Expected result |
| --- | --- |
| Preview, target, and approval | Preview grants nothing and leaves the default mode unchanged. Existing targets, mismatched pins, invalid approval, and out-of-policy model destinations stop before writes. An eligible retry uses the original operation and pin. |
| Effective rules | Give two runs different destinations. Each gets only its permitted destinations. Leave the expected rules in place and add a separate matching policy that allows an extra destination. Reject the configuration. The shared policy stays System-only, private exclusions hold, and both BuildTest policies remain deny-only. |
| Start decision | Matching readback and current authority open starts without widening access. Missing, stale, partial, or mismatched readback or authority keeps starts closed. Change the effective policy identity or version, the approval, or the workload generation before start: starts stay closed. |
| Recovery and withdrawal | A partial apply or failed readback preserves the last verified restrictions. An authenticated withdrawal causes a generation-bound deny-all replacement or a confirmed stop. A failed authority read blocks new starts but does not authorize withdrawal. A stale generation cannot restore access. |

## Live acceptance

After deployment, verify that Kata workloads reach approved destinations and
cannot reach unapproved or excluded destinations. Verify revocation and
recovery. Record the results under [#2714](https://github.com/sabbour/agentweaver/issues/2714).
Policy readback checks configuration before startup; live tests check which
traffic passes after deployment.
