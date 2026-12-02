---
"Agentweaver.Environment": patch
"Agentweaver.Providers.Sandbox.AgentSandbox": patch
---

Require one `spec` and reject any sibling `specs` field during BuildTest
Cilium policy readback in both `EnvironmentSandboxBuildTestCommandManager` and
`AgentSandboxProvider` before binding the policy or releasing a Pod scheduling
gate.
