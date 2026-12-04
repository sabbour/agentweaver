---
"Agentweaver.Orchestrator": patch
---

Add the read-only `--check-startup-cutover` maintenance command to count
unresolved root and child startup continuations (including Active leases),
startup provider attempts, and startup cleanups in one `REPEATABLE READ READ ONLY`
snapshot before a scheduling-budget rollout changes candidate configuration.
