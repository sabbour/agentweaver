---
"Agentweaver.Environment": patch
"Agentweaver.Providers.Sandbox.AgentSandbox": patch
---

Let canonical Sandbox and BuildTest workloads start after Environment confirms
the approved Platform Policy and the network rules that apply to the exact
workload. Use the same Pod labels to check those rules and to create the Pods.
