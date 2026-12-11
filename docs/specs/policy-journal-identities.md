# Specification: Separate policy receipt and journal event IDs

**Status:** Proposed for Agentweaver 1.x.

## Problem and goal

Events & Sessions must record a user message and its policy evaluation in the same run even when the message ID equals the policy receipt ID. The receipt is Orchestrator’s immutable record of a policy decision. The journal event ID identifies the Events record that carries that decision.

Today, AgentHost saves `TurnContent` under the message ID and uses the same ID for `model.turn`. Orchestrator uses the action event ID as the receipt ID. Events submits the policy append under the raw receipt ID. The journal key is `(project, run, event ID)` across all event kinds, so the second append returns `409 event_identity_conflict`. The guard fails closed before dispatch to the model provider. [Issue #3306 and linked case evidence](https://github.com/sabbour/agentweaver/issues/3306) record this failure; the spend read succeeded and persisted usage remained zero.

## Contracts and boundaries

- Orchestrator owns the receipt. Allow, Deny and Error use the invocation event ID; runtime verification re-appends the same receipt and requires a duplicate acknowledgment. The owner key `(project, run, receipt ID)` permits one immutable receipt, not a series of policy events for one ID. A changed receipt conflicts at the owner. Events must also reject different canonical content for the same receipt.
- Keep authorization, the runtime action event ID, the coordinator-root `DispatchId == EventId` rule, and the receipt ID unchanged. Keep the payload intact: `GrantId` remains the grant reference. It equals the receipt ID in `N` format for the affected runtime action, but other guard callers supply a separate grant reference. Do not use `GrantId` to recognize a legacy row.
- Keep the owner’s receipt and admission `GET` routes keyed by the logical receipt ID. Session and run replay, live events, and project history expose the stored journal event ID and position. Material reads still use the original material event ID. The policy append leaves the separate usage ledger, charges, and provenance unchanged.
- Keep the existing provider, actor, scope, capability, and admission checks. Recheck current owner admission inside the append transaction on both new writes and exact retries. A journal acknowledgment does not grant permission to execute. The no-send outcome and cleanup in [#3304](https://github.com/sabbour/agentweaver/issues/3304) are separate.

## Append and retry behavior

1. Read the raw receipt ID and append under the selected key in the same existing journal transaction. After the scope checks, select the raw key as a legacy policy record only when `event_kind` is `PolicyEvaluation` and the stored canonical input has no `policyReceiptId` property. A user event at the raw ID does not block the policy append.
2. Otherwise, derive the journal event ID: encode the exact prefix `agentweaver:policy-evaluation:` followed by the lowercase, 32-digit `ReceiptId.ToString("N")` as UTF-8, with no terminator or byte-order mark. Compute SHA-256, take bytes 0–15, and pass them to .NET `new Guid(span)` using its default mixed-endian layout. For `00000000-0000-0000-0000-000000000001`, the result is `8127b805-1dcb-a719-05d5-2e5eb9d22fec`. Project and run remain in the journal key, not the hash input.
3. Store the logical receipt ID as `policyReceiptId` in the private `canonical_input` JSON for derived records only. Use its lowercase `D` format. This distinguishes a derived policy record from a legacy record when another receipt’s raw ID equals that record’s derived ID, even if both receipts carry identical evidence. Keep the field out of the replay payload, envelope, and acknowledgment. Preserve the existing canonical JSON for all other events and legacy comparisons.
4. Reuse the journal inbox and PostgreSQL JSON equality check with the selected event ID. An exact match returns `200`, `IsDuplicate=true`, and the original position, with no new event, position, or outbox record. Once scope and admission checks pass, changed canonical content under the same receipt or unrelated content under the derived key returns `409 event_identity_conflict`. Never fall through to a new ID on conflict. A missing record returns `201` after one atomic append. Concurrent retries on the new writer use the same inbox key, including the original inbox key for a legacy receipt. If the owner’s final check fails, the transaction rolls back without an acknowledgment.

## Acceptance and validation

| Case | Expected result |
| --- | --- |
| A committed user `TurnContent` and a policy receipt share an ID | Policy append returns `201` and the original receipt ID. Replay shows the unchanged user event and one policy event at a later position with a different event ID. Owner receipt GET returns the same evidence. Usage stays unchanged. |
| Repeat the append, including concurrently, or change the receipt evidence in the Events fixture | Exact retries return `200` and the original position. Changed evidence returns `409`. Count policy events and outbox records to verify one commit. |
| Seed a pre-change policy row with its original canonical input, inbox and outbox records | An exact retry returns `200` at the legacy position without a derived row. Changed evidence or a different session returns `409` without creating another record. An admission failure on retry returns no acknowledgment. |
| Use the derived ID of one receipt as the raw ID of another receipt in the same run, with identical evidence | The second receipt gets its own derived event. It does not acknowledge the first event as its own. |

Extend `SessionsJournalPostgresTests`. Add `PolicyReceiptAppendSeparatesUserTurnEventId` to `ProjectsConfigBrokerAuthorizationTests` in `PolicyEvaluationAdmissionIntegrationTests.cs` for the owner-backed HTTP collision case. Use the existing disposable PostgreSQL fixtures and guard tests. Run these commands from the repository root; `dotnet test` restores and builds the selected projects as needed:

```powershell
dotnet test tests\Agentweaver.EventsAndSessions.Tests\Agentweaver.EventsAndSessions.Tests.csproj --configuration Release --filter "FullyQualifiedName~SessionsJournalPostgresTests|FullyQualifiedName~SessionMaterialPostgresTests"
dotnet test tests\Agentweaver.Identity.Broker.Tests\Agentweaver.Identity.Broker.Tests.csproj --configuration Release --filter "FullyQualifiedName~PolicyReceiptAdmission|FullyQualifiedName~PolicyReceiptWriter|FullyQualifiedName~PolicyReceiptAppendSeparatesUserTurnEventId"
dotnet test tests\Agentweaver.Orchestrator.Core.Tests\Agentweaver.Orchestrator.Core.Tests.csproj --configuration Release --filter "FullyQualifiedName~ExecutableActionGuardTests"
npm run docs:build
npm run docs:check-links
npm run docs:check-drift -- --base origin/v1
npm run docs:check-diagrams
npm run docs:check-flagship-diagrams
npm run test:docs-diagrams
npm run release:validate
npm run test:release
```

For release planning, run `npm run release:plan` once the changeset is committed. The planner checks the changeset against its Git object.

## Rollout and documentation

Keep old rows and their positions. The design adds no database migration or backfill. Keep one writer version at a time, as in the `Recreate` strategy in [`deploy/k8s/base/workloads/events-and-sessions-deployment.json`](../../deploy/k8s/base/workloads/events-and-sessions-deployment.json). After the new writer commits a derived record, stop a rollback before it brings the old writer online. Redeploy the writer that understands derived IDs before resuming retries. The old writer looks up the raw ID and can append a second event.

Update the journal durability and replay section in [the Events & Sessions architecture guide](../architecture/events-sessions.md) and the receipt append entry in [the API reference](../reference/api.md). The journal diagram’s service boundaries and request order stay the same. Add a patch changeset for `Agentweaver.EventsAndSessions`, the service ID in [`releases/foundation.json`](../../releases/foundation.json). Leave version edits to the release workflow.

## Source references

- `packages/Agentweaver.AgentRuntime/AuthorizedRuntimeSession.cs:155–195,414–419` — material write, runtime action and the existing derived assistant ID. `packages/Agentweaver.Identity/RuntimeHostContracts.cs:206,1053`, `services/orchestrator/Agentweaver.Orchestrator/ExecutableActionGrantOwnerStore.cs:510,1006`, and `RuntimeUsageSourceStore.cs:1360` bind the existing IDs.
- `services/orchestrator/Agentweaver.Orchestrator/RuntimeActionEndpoints.cs:115–149,176–225`, `ExecutableActionGrantOwnerStore.cs:2075–2099,2170–2192,2248–2349`, and `services/orchestrator/Agentweaver.Orchestrator.Core/ExecutableActionGuard.cs:327–359,407–467` — receipt creation, uniqueness, and reuse.
- `services/events-and-sessions/Agentweaver.EventsAndSessions/SessionsJournal.cs:394–481,959–975,1247–1278,1403–1419`, `Migrations/001_sessions_journal.sql:39–55`, `SessionsEndpoints.cs:130–244,449–455`, and `Usage/NativeUsageEndpoints.cs:236–254` — journal append, canonical equality, replay, conflict, and separate spend read.
- `tests/Agentweaver.EventsAndSessions.Tests/SessionsJournalPostgresTests.cs:1023–1038,1109–1140,1456–1510` and `tests/Agentweaver.Identity.Broker.Tests/PolicyEvaluationAdmissionIntegrationTests.cs:61–194` — blocked generic appends, existing retry and provider-pin checks, and owner admission within the journal transaction.
- v0.34.2 prior art: `apps/Agentweaver.AgentHost/A2ATurnBridgeAgent.cs:16–36,228–234` forwards turns and run events. `tests/Agentweaver.Tests/AgentHost/A2ARoundTripIntegrationTests.cs:62–165` checks the round trip, including revisions. That path does not append native policy receipts; use the v1 assistant-ID pattern for derivation, not the v0.x transport.
