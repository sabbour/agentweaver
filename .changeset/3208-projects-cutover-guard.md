---
---

Allow `--replace-failed-successor` when `projectsConfig.consumeGuardPending=true` and `projectsConfig.consumeGuardRequired=true` are both set, after verifying before and under the maintenance Lease that no non-terminal Projects & Config migration or credential-settlement Job or Job Pod exists in the namespace, while keeping Pending-only replacement blocked and preserving both state keys.
