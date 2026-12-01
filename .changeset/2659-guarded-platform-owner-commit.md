---
"Agentweaver.Projects.Config": minor
"Agentweaver.Environment": minor
"Agentweaver.Persistence.Postgres": minor
---

Add the narrow `projects_config.commit_guarded_platform_policy` `SECURITY DEFINER` owner commit operation that atomically checks current actor authority, the saved preparation, optional provider host request, expected Policy head, enrolled target registry, and complete Environment proof receipts, and commits the Policy revision, files, head, audit, outbox, idempotency receipt, `Approved` governance decision, and claim retirement without migration-role membership. Block direct runtime writes to protected Platform Policy heads, revisions, audit, idempotency receipts, `retire_platform_policy_claims_on_commit`, and freeze `Committed` transitions while preserving Project Policy writes and freeze aborts. Wire the opt-in `PUT /api/policies/platform` `preparationId` continuation route behind `NativeAcsPolicy:HeadWritesEnabled` and `NativeAcsPolicy:GuardedPlatformCommitEnabled` (both `false` by default) with exact replay.
