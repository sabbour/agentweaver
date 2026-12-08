---
"Agentweaver.Identity": patch
"Agentweaver.Environment": patch
"Agentweaver.Orchestrator": patch
---

Add explicit `RuntimeHostRoute` projection (`PinnedPod` or `Direct`) to Environment's authenticated placement readiness read, add a pinned-only `RuntimeSandboxHttpTransport` handler that requires a request-local Pod target without connection pooling or DNS fallback, resolve and recheck the host route before readiness and model-turn/send admission across workflow, work-plan, casting, child dispatch, and Rubber Duck review paths, and stage `deployment/environment` readiness before `deployment/orchestrator` apply/restore in `deploy:kustomize` and `db-maintenance.mjs`.
