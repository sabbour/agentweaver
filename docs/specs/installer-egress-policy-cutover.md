<a id="specification-preserve-network-protection-during-installer-cutover"></a>

# Specification: Protect network access on fresh development installs

Keep outbound network access within one approved Platform Policy on one fresh
development target. [Live policy edits on enrolled targets](./canonical-platform-egress-rollout.md)
follow a separate process.

## Preview

The [installer](../../scripts/release/deploy-kustomize.mjs) defaults to
`legacy`. Use `--egress-mode canonical` without `--execute` to see the
canonical plan. Add `--canonical-preflight <approved-input.json>` for
read-only checks of cluster identity, database freshness, an existing
approved policy and its source epoch, and the rendered model hosts.

## Fresh installation

1. **Reserve the target.** Check cluster prerequisites, authenticated policy
   source settings, cluster identity, namespace absence, and database
   freshness before writes. Create `Namespace/agentweaver` and its install
   pin in one request. The pin binds the target, images, model hosts, source
   settings, and first policy (`canonical`, revision `1`, and the selected
   content SHA-256). The policy owner assigns the source epoch later. Reject
   an existing unpinned namespace or changed inputs.
2. **Set up the control plane.** Stage the required Broker configuration and
   Secrets in the reserved namespace, then retry the same install command if
   setup stopped. The installer uses only the original pin and can retry
   before policy approval. It gives Environment read-only access to the
   applicable Kubernetes policies. It omits the shared model grant, limits
   shared access to System traffic, and excludes both BuildTest roles from
   shared DNS access.
3. **Approve on that target.** Verify that the configured Gateway hostname
   routes `/api/v1` to the target's Gateway Service. Sign in to that Gateway
   and use `agentweaver policy apply --scope platform --expected-revision none`
   to commit the pinned artifact. The installer does not need to run again
   after approval.

## Workload startup and recovery

Environment reads the current approval and checks the applied rules for the
exact workload generation before startup. A model destination must be
allowed by the pinned policy, deployment configuration, and run
authorization. Keep other traffic denied by default, preserve private-range
exclusions and System exceptions, and keep both BuildTest policies
deny-only.

Start through the normal workload path when all checks pass. A missing
approval, failed read, partial apply, or unexpected overlapping grant keeps
starts closed. A failed read does not withdraw approval. On an authenticated
withdrawal, verify a generation-bound deny-all replacement or confirm that
the workload stopped. A stale generation cannot restore access.

## Source acceptance

| Check | Expected result |
| --- | --- |
| Preview, target, and reservation | Preview grants nothing and leaves the default mode unchanged. Existing unpinned targets, mismatched pins, invalid `policySource`, and missing cluster prerequisites stop before writes. Fresh targets reserve `Namespace/agentweaver` atomically and permit exact bootstrap replay after staging Broker/Secrets without requiring prior policy approval. |
| Gateway route and owner handoff | Installer checks `gateway.brokerIssuer`, `apiAudience`, and `tenantId` against rendered target settings before writes. After Step 4 routing, the operator verifies the live `HTTPRoute` (`Accepted` and `ResolvedRefs`), `BackendTLSPolicy`, same-namespace `gateway:8443` backend, and issuer before `agentweaver auth login` and `agentweaver policy apply --expected-revision none`. |
| Effective rules | Give two runs different destinations. Each gets only its permitted destinations. Leave the expected rules in place and add a separate matching policy that allows an extra destination. Reject the configuration. The shared policy stays System-only, private exclusions hold, and both BuildTest policies remain deny-only. |
| Start decision | Matching readback and current authority open starts without widening access. Missing, stale, partial, or mismatched readback or authority keeps starts closed. Change the effective policy identity or version, the approval, or the workload generation before start: starts stay closed. |
| Recovery and withdrawal | A partial apply or failed readback preserves the last verified restrictions. An authenticated withdrawal causes a generation-bound deny-all replacement or a confirmed stop. A failed authority read blocks new starts but does not authorize withdrawal. A stale generation cannot restore access. |

## Live acceptance

After deployment, verify that Kata workloads reach approved destinations and
cannot reach unapproved or excluded destinations. Verify revocation and
recovery. Record the results under [#2714](https://github.com/sabbour/agentweaver/issues/2714).
Policy readback checks configuration before startup; live tests check which
traffic passes after deployment.
