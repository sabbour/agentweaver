---
"Agentweaver.Orchestrator": patch
"Agentweaver.Projects.Config": patch
---

Run `dotnet` under the pinned static Tini v0.19.0 init in the Orchestrator and Projects & Config container images so native ACS policy validation keeps ownership of its OPA child process exit status, and extend `ReadOnlyPolicyProbe` to verify the image entrypoints, canonical validation, and `SIGTERM` forwarding.
