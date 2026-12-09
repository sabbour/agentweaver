---
"Agentweaver.Orchestrator": patch
"Agentweaver.Projects.Config": patch
"Agentweaver.Identity": patch
---

Move native policy evaluator work directories in Orchestrator and Projects & Config under `Path.GetTempPath()` so evaluation succeeds on read-only container root filesystems, and log the evaluator diagnostic code and gate branch at the Orchestrator HTTP 503 boundary.
