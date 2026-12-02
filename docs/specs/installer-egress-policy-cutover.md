<a id="specification-preserve-network-protection-during-installer-cutover"></a>

# Specification: Protect network access on fresh development installs

**Status:** Reviewed design; implementation pending.

A fresh development install must keep AgentHost network access within one
approved Platform Policy. This specification covers one new target.
[Live Policy edits on enrolled targets](./canonical-platform-egress-rollout.md)
follow a separate process.

## Current source behavior

The [installer](../../scripts/release/deploy-kustomize.mjs) defaults to `legacy`
mode. With `--egress-mode canonical` and no `--execute`, it renders a plan:
it passes validated model hostnames from the final AgentHost configuration to
Environment, omits `agenthost-model-egress`, and keeps the DNS-only
`agenthost-platform-egress` seed. The preview grants no access. The installer
refuses `--egress-mode canonical --execute` before cluster or database writes.
Keep that refusal until guarded activation and owner-bound policy writes exist.

`tools/P1PostgresInitializer` provides `--check-fresh` as one read-only input
to installer preflight. It checks the reviewed plan, `VerifyFull` TLS hostname,
operator and database identity, and catalog freshness in explicit read-only
transactions without proxy creation or catalog writes, while keeping workload
starts closed.

With `--egress-mode canonical --canonical-preflight <approved-input.json>` and
no `--execute`, the installer runs read-only preflight checks after the final
render and repeats them against the same pins to detect drift:

1. It verifies the selected Kubernetes context against the approved HTTPS API
   server and SHA-256 CA digest without reading user credentials, then runs
   `kubectl get --raw /api/v1/namespaces?fieldSelector=metadata.name%3Dagentweaver`
   and requires an empty `NamespaceList` with no continuation token.
2. It uses explicit Gateway/Broker target configuration with `agentweaver auth
   status` and `agentweaver policy preflight` to verify the exact Platform
   Policy ID, revision, content SHA-256, source epoch, governance decision,
   `Allowlist` mode, and rendered model host set.
3. It runs `tools/P1PostgresInitializer --check-fresh` from the clean verifier
   root with explicit `AGENTWEAVER_INSTALL_TARGET` and validates the structured
   report and `P1_POSTGRES_TARGET_FRESH writes=false` marker.

A passing preflight records the observed match without creating a reservation
or writing cluster, database, or approval state.

The [live Policy compiler](../../services/environment/Agentweaver.Environment/PlatformEgressAcsCompiler.cs)
adds deploy-time hosts to Allowlist policies. That behavior is unchanged and
does not check the fresh-install ceiling.

## Intended behavior

1. Verify the approved Platform Policy revision and its content hash through
   the existing authenticated owner path. Pin both for the fresh target.
   The pinned policy is the ceiling: reject the install if any configured
   model host and port pair falls outside it. Reject missing approval, an
   unverifiable revision, or a hash mismatch. Before any cluster or database
   writes, refuse an existing installation or a changed pin. Retry only the
   same fresh-install operation on the same target with the original pin.
   Do not combine grants from the policy and the deployment configuration.
2. Keep the shared policy limited to System traffic. Environment owns each
   workload policy and binds it to the workload's current generation. For
   model traffic, allow only host and port pairs in the pinned ceiling,
   the deployment configuration, and the authorized intent for that run.
   Preserve default denial, existing private-range exclusions and System
   exceptions. Keep existing BuildTest policies deny-only.
3. Keep AgentHost and BuildTest workloads stopped during preparation. Before
   using the proposed guarded installer action, the release operator verifies
   the exact target and its effective protection. The guard uses the existing
   policy owner to verify current authority and independent live Kata
   observations of allowed and denied traffic. The observations must bind the
   exact target, pinned revision and content hash, and current effective policy
   identity and version. Keep starts closed if authority or evidence is missing,
   stale or mismatched. A changed effective policy blocks starts even when the
   target and pin match, authority is current, and offline replay passes.
   Kubernetes object readback and offline capture replay never open starts.

## Failure and recovery

If preparation, activation or readback fails, keep starts closed and retain the
last verified restrictions. Resolve the failure before retrying. Do not fall
back to legacy grants.

When authority for an existing grant is withdrawn, Environment must remove
access from the affected workload through its existing generation-fenced
owner revoke path, which rejects a stale generation, or stop the workload.
Blocking new starts is not revocation. The owner revoke operation exists;
wiring the fresh-install revocation trigger to revoke or stop is remaining
source work.

## Source acceptance

| Case | Expected result |
| --- | --- |
| Plan-only canonical mode before guarded activation is implemented | The plan retains the DNS-only seed and omits the model policy. It grants no access. `--execute` still refuses before writes, and the default mode is unchanged. |
| Existing installation, or retry with a different target, revision or content hash | Refuse before cluster or database writes. After a recoverable failure, accept a retry of the same fresh-install operation with its original target and pin. |
| Missing approval, wrong revision or hash, or a model host or port outside the ceiling, including a deploy-time host the live compiler would add | Reject before enabling starts or granting model access. Live-edit behavior stays unchanged. |
| Two runs with different authorized model destinations, and BuildTest command and collector workloads | Read back the effective rules: the shared policy grants System traffic only, each run gets its own permitted intersection, excluded destinations stay denied, and BuildTest remains deny-only. |
| Missing or stale authority, wrong target or policy evidence, partial apply, or failed readback | Keep starts closed and retain the last verified restrictions. Retry the same pin after the failure is resolved. Replay and object readback alone leave starts closed. |
| Current authority and a passing offline replay for the exact target and pin, but the effective policy identity or version changed | Reject activation and keep starts closed. |
| Current authority and independently observed live Kata allows and denials that match the exact target, pin, and effective policy identity and version | The guarded installer action opens starts without widening the verified policy. |
| Withdraw authority after a workload receives a grant | Observe the generation-bound deny-all replacement or a confirmed workload stop. A stale generation cannot restore the grant. |

## Live acceptance

Record live results for the approved fresh development target separately in
the release acceptance pull request under [#2714](https://github.com/sabbour/agentweaver/issues/2714).
Verify that matching Cilium flows show approved traffic passing and unapproved
and excluded traffic being denied, without relying on overlapping grants.
Check effective policy after activation and verify actual revocation and safe
recovery. Use the [release runner's Kata capture guide](../../releases/README.md#replay-a-kata-egress-capture)
for evidence inputs and offline replay. Source completion depends on the
guarded installer path and owner-bound behavior passing source tests, not on
live release results.
