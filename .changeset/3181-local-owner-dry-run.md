---
---

Allow `azure:deploy-from-commit --core-owner-upgrade --dry-run` (fresh and resume) to run from a clean local operator commit before that commit merges to `origin/v1`. Live execution, release deployment, and standalone database maintenance still require the operator commit to be on `origin/v1`.
