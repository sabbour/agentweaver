---
"Agentweaver.Environment": patch
---

Allow `EnvironmentEgressManager.ReconcileAsync` to recover a recorded
`Revoke` operation using fresh `WriteProjects` authority and exact deny-all
tombstone readback without reading or compiling the run selection.
