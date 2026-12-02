<a id="specification-preserve-network-protection-during-installer-cutover"></a>

# Specification: Protect network access on fresh development installs

**Status:** Reviewed design; implementation pending.

Keep outbound network access within one approved Platform Policy on one fresh
development target. [Live policy edits on enrolled targets](./canonical-platform-egress-rollout.md)
follow a separate process.

## Current source behavior

The [installer](../../scripts/release/deploy-kustomize.mjs) defaults to
`legacy`. The `--egress-mode canonical` preview omits `agenthost-model-egress`
and keeps the DNS-only `agenthost-platform-egress` seed. It grants no access.
Add `--canonical-preflight <approved-input.json>` to repeat read-only checks
of Kubernetes and PostgreSQL freshness, the approved policy, and the rendered
model hosts. Preflight reports the result without reserving the target.
`--egress-mode canonical --execute` stops before cluster or database writes.

## Intended behavior

1. **Check the target and policy before writing.** Verify approval through
   the authenticated policy owner. Fix the target, policy ID and revision, and
   content SHA-256 for the install. Reject an existing installation, a
   changed target or pin, missing approval, an unverifiable revision, a
   hash mismatch, or a configured model host and port outside the policy.
2. **Limit each workload's access.** The shared policy grants System traffic
   only. Environment binds each workload's rules to its current generation.
   Allow a model host and port only when the pinned policy, deployment
   configuration, and run authorization all permit it. Deny other traffic
   by default. Keep existing private-range exclusions and System exceptions.
   Keep both BuildTest command and collector policies deny-only.
3. **Verify live enforcement before allowing starts.** Keep AgentHost and
   BuildTest stopped during preparation. Require current authority and
   independent live observations of allowed and denied Kata traffic for the exact
   target, pinned revision and hash, and effective policy identity and version.
   Keep starts closed if authority or evidence is missing, stale, or mismatched.
   Kubernetes object readback and offline replay cannot replace live evidence.
4. **Recover without widening access.** If preparation, activation, or readback
   fails, keep starts closed and retain the last verified restrictions. After
   resolving the failure, retry the same operation on the same target with the
   original pin. Do not fall back to legacy grants. When approval is withdrawn
   after a grant, Environment uses the owner revoke path for the current
   workload generation or confirms that the workload has stopped. A stale
   generation cannot restore access.

## Source acceptance

| Check | Expected result |
| --- | --- |
| Preview, target, and approval | Preview grants nothing and leaves the default mode unchanged. Existing targets, mismatched pins, invalid approval, and out-of-policy model destinations stop before writes. An eligible retry uses the original operation and pin. |
| Effective rules | Give two runs different destinations. Each gets only its permitted destinations. The shared policy stays System-only, private exclusions hold, and both BuildTest policies remain deny-only. |
| Start decision | Matching live evidence and current authority open starts without widening access. Missing, stale, or mismatched evidence or authority keeps starts closed. Change the effective policy identity or version: even with current authority and a passing replay, starts stay closed. |
| Recovery and withdrawal | A partial apply or failed readback preserves the last verified restrictions. Withdrawing approval causes a generation-bound deny-all replacement or a confirmed stop. A stale generation cannot restore access. |

## Live acceptance

Record live results separately under [#2714](https://github.com/sabbour/agentweaver/issues/2714).
Verify that matching Cilium flows show approved traffic passing and unapproved
and excluded traffic denied without overlapping grants. Check effective policy
after activation, revocation, and recovery. The [Kata capture guide](../../releases/README.md#replay-a-kata-egress-capture)
describes the evidence inputs. Source completion depends on the source checks
above; release acceptance tracks the live results.
