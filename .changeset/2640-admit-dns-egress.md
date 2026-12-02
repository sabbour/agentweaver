---
"Agentweaver.Projects.Config": patch
---

Include `DnsResolver` `KubernetesService` `kube-system/kube-dns` TCP/53 and
UDP/53 rules in `EffectiveRunSelection.RequiredEgress` during interactive run
admission when `ProjectsConfig:AdmittedRunModelEgressEnabled` is `true` and at
least one valid direct BYOK model host is present, validating both DNS rules
against the platform baseline and project narrowing before saving the run
selection.
