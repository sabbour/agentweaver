---
"Agentweaver.Projects.Config": minor
---

Add guarded Platform Policy commit prerequisites on `PUT /api/policies/platform` (`preparationId` selection, exact actor and saved-request verification, current provider-host-request checks, atomic `Approved` governance decision recording, and commit-bound replay). Keep production continuation commits disabled until Environment provides the authoritative opted-in target registry and bounded claim-retirement action.
