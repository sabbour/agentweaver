---
"Agentweaver.Projects.Config": minor
"Agentweaver.Environment": minor
"Agentweaver.Persistence.Postgres": minor
---

Add guarded Platform Policy commit prerequisites on `PUT /api/policies/platform` (`preparationId` selection, exact actor and saved-request verification, current provider-host-request checks, atomic `Approved` governance decision recording, and commit-bound replay), add the uninitialized Environment target enrollment registry (`environment.platform_policy_enrolled_targets`), explicit maintenance enrollment using trusted configuration, and enrolled-target freeze derivation under the shared coordination lock and revision fence, and add `PlannedRuntimeGrants` column-scoped `UPDATE` grant support for `environment.platform_policy_coordination` (denying `registry_revision` writes while preserving abort). Continuation commits with `preparationId` remain disabled (`503`), target withdrawal remains unavailable until a shared Sandbox start and drain fence is proved, and no live target is enrolled.
