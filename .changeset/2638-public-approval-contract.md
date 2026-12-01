---
"Agentweaver.Abstractions": minor
"Agentweaver.Gateway": minor
"Agentweaver.Projects.Config": minor
"Agentweaver.Environment": minor
"Agentweaver.Cli": minor
---

Publish the Platform-only `PlatformNativeAcsPolicyWriteRequest` schema on `PUT /api/v1/policies/platform` while keeping `NativeAcsPolicyWriteRequest` strict for Project Policy writes and preserving default write flags. Project exact `requestId`, `approvalStatus`, `preparationId`, and `policyRevision` from saved preparations and matching committed Policy revisions onto authorized provider and platform egress queue reads, keeping Project reads isolated from Platform Policy internals and separating recorded delivery failures from approval status.
