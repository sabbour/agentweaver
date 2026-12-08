---
"Agentweaver.Projects.Config": patch
"Agentweaver.Orchestrator": patch
"Agentweaver.AgentRuntime": patch
"Agentweaver.Identity": patch
---

Add a dedicated certificate-pinned mutual-TLS `RuntimePolicyRead` channel on TCP port 8447 for exact run-scoped native policy snapshot reads in Projects & Config and Orchestrator, add the `--runtime-policy-read` deployment overlay and `projects-config` rollout ordering before `orchestrator`, and append allowlisted policy-read and policy-unavailable reported policy checks into `workflow_generation_jobs.failure_message` while preserving `workflow_generation_outcome_indeterminate` and `send-admitted` state.
