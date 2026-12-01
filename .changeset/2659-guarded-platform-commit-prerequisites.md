---
"Agentweaver.Projects.Config": minor
"Agentweaver.Environment": minor
---

Add guarded Platform Policy commit prerequisites on `PUT /api/policies/platform` (`preparationId` selection, exact actor and saved-request verification, current provider-host-request checks, atomic `Approved` governance decision recording, and commit-bound replay), and add the uninitialized Environment target enrollment registry (`environment.platform_policy_enrolled_targets`), explicit maintenance enrollment/withdrawal commands, and enrolled-target freeze derivation under the shared coordination lock and revision fence. Keep production continuation commits disabled and no live target enrolled until the bounded owner database commit operation is wired.
