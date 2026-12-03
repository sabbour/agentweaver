---
"Agentweaver.Environment": patch
---

Check column-level `UPDATE` grants on `environment.platform_policy_coordination` (`epoch_high_water_mark`, `coordination_generation`, and `updated_at`) in `EnvironmentMigrator.VerifyRuntimeAuthorityAsync` and reject table-wide or extra column `UPDATE` grants.
