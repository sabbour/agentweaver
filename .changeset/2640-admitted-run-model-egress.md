---
"Agentweaver.Projects.Config": patch
---

Record exact TCP/443 direct model destinations from owner-authorized,
revision-bound BYOK selections in `EffectiveRunSelection.RequiredEgress` during
interactive run admission when `ProjectsConfig:AdmittedRunModelEgressEnabled`
is enabled (root selection only when `MaxChildren == 0`, and eligible child
selections when `MaxChildren > 0`), leaving internal-broker (`HostedCopilot`)
and unbound selections empty.
