# Specification: Ship a default Platform Policy

**Status:** Accepted for implementation.

Agentweaver 1.x ships the Platform Policy needed for the first authorized
workflow-generation run. An operator does not supply a policy file or hash, or
activate policy management, on a standard install or upgrade.

## Problem and goals

Projects & Config stores one current Platform Policy for scope `Platform`,
scope ID `default`. The public policy read and private runtime read both return
404 when that record is absent. The runtime stops before model send. Standard
installation creates the policy tables and leaves them empty.
The separate [canonical egress installer](./installer-egress-policy-cutover.md)
handles a pinned, owner-approved network cutover, not ordinary workflow setup.

## Intended behavior and requirements

- On a standard fresh install or upgrade with no Platform Policy history,
  Projects & Config installs the shipped policy as `canonical`, revision `1`.
  If any Platform head exists, keep it and its revision unchanged, regardless
  of policy ID. Do not create a Project Policy.
- The shipped artifact uses the reviewed composable Agent Control Specification
  (ACS) modules and closed data schemas. Today the model-use module denies
  unless an exact model and provider tuple matches a rule; an empty list
  denies every model. After the existing accepted model and provider binding
  checks pass, use the reviewed default model-use variant for `model.turn`
  when the scope is Platform and the recomputed artifact digest matches the
  shipped digest. Keep the normal evaluator, all applicable current and
  accepted policies, and hash-bound admission. Custom policies still use
  exact-tuple rules. A Project baseline with copied empty model rules still
  denies the turn, even after baseline approval. Keep its approval and
  compatibility checks.
- Require no extra policy-defined classifiers. Keep the Guardrails checks
  selected by the run or platform and by any custom policy. Use the existing
  finite-network `Allowlist` schema with its pinned System catalog and no added
  destinations. Use the reviewed tool and Skills defaults and the action IDs
  in the reviewed tool rules. These policy rules confer no tool grants. The
  policy grants no identity or model access, spending capacity, or network
  access. Existing checks for current authorization,
  execution fences, provider registration, spend budgets, and egress still run.
  Standard installs keep the deployer's existing rules for configured model hosts.

## Contracts and boundaries

Use the existing Projects & Config database-owner migration path. Schema
migration, runtime grant reconciliation, and the bootstrap share the owner
transaction and migration lock. Write the immutable revision, artifact files,
and head as one unit.

Record product bootstrap in the existing revision fields:
`created_by_issuer = urn:agentweaver:product-bootstrap`,
`created_by_actor_id = default-platform-policy`,
`membership_id` and `role_assignment_id` = `00000000-0000-0000-0000-000000000000`,
and `membership_revision` and `role_assignment_revision` = `0`. Set `reason`
to `Install shipped default Platform Policy` and `correlation_id` to
`product-bootstrap:default-platform-policy`. These reserved values record
provenance, not authority. Create no membership, role assignment, grant,
admin approval, receipt, or source epoch for the seed. Keep existing admin
audit and approval requirements and the guarded egress proof process.

Package one fixed artifact using the native profile builder and canonical
artifact hash. The hash is lowercase SHA-256 over the domain prefix and
length-prefixed manifest, file paths in ordinal order, and file bytes. Public
show, export, revision history, and the private runtime snapshot use normal
stored reads. The public and private reads return the same Policy ID, revision,
hash and artifact bytes for the same head. Keep public authorization and
private mutual TLS and exact run-binding checks unchanged.

A built-in read fallback would make an unstored revision visible to some readers
but not to history or the guarded compare-and-set update. It would also treat
loss of a head as a new grant. The owner bootstrap keeps one stored source and
uses authority the schema owner already has. An authorized admin can replace
the default through the existing guarded path using the current revision.

## Failure and recovery

Repeated or concurrent bootstrap leaves one head and one seeded revision.
Write in the same order as the guarded commit: revision, files, then head.
If an administrative first write wins and the seed hits an expected policy
uniqueness conflict, roll back the owner transaction. Retry the whole owner
operation in a new transaction and reacquire the migration lock. The retry
preserves the winning head and reports success after schema migration and
runtime grant reconciliation commit. A winning head alone does not complete
an upgrade. A missing head with retained Platform history is an inconsistent
store. Stop without seeding. Missing required policy after bootstrap, an
incomplete revision, invalid or mismatched bytes, an unavailable store, and
unauthorized reads keep the existing error or denial and prevent a model send.
Retry an interrupted bootstrap through the normal owner migration path.

## Acceptance and validation

| Criterion | How to verify | State |
| --- | --- | --- |
| A standard install and an upgrade without a head automatically supply the same valid revision. | Run the owner path on fresh PostgreSQL and on the preceding schema. Run it again and concurrently. With optional policy management off, compare the authorized public head, export and revision read with the bound private snapshot byte for byte. Validate the artifact with the production ACS evaluator. | Planned |
| Bootstrap preserves custom policy and records product provenance without granting authority. | Verify the seed's reserved revision fields and the absence of authority records or an admin approval, receipt, or source epoch. Run bootstrap with an existing non-`canonical` head and compare its history and digest. Verify an authorized guarded update from the shipped revision and that runtime direct writes remain blocked. | Planned |
| An upgrade completes when an admin wins the first-write race. | Start with pending schema migration and runtime grant reconciliation. Let the administrative write win after bootstrap sees no head. Verify the retry leaves no pending migrations, passes runtime-grant verification, and preserves the winning head, history and digest. | Planned |
| The configured model works and denials still stop the send. | Extend the runtime policy gate and workflow integration tests. Observe one fake provider send and a draft and completion receipt with the default. Observe no send on bad model binding, an applicable current or accepted custom deny, an approved Project baseline with empty model rules, denied authority, budget or egress, or corrupt or unreadable source. Keep a test for a missing required head after bootstrap. | Planned |

## Rollout and compatibility

Use the standard fresh-install and upgrade migration jobs, not an added service
or a runtime write. The explicit canonical egress fresh-install path already
reserves an owner-selected revision `1`. Carry its existing installer mode
into the owner step so that path reserves the first revision for the approved
artifact. Keep its startup and proof checks. Test that the installer pin and
its revision `1` flow still work.

Keep any seeded revision on rollback. A runtime that predates the shipped
artifact support can deny that artifact; restore a compatible build rather
than deleting the head or changing a retained revision. Ship the Projects &
Config and runtime changes together. Update the deployment, policy and
orchestration guides where they describe first use, and the release changesets
for the affected components.
