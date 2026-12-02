---
"Agentweaver.Environment": patch
"Agentweaver.Persistence.Postgres": patch
---

Add role-specific early host startup (`Worker`, `Reader`, `Writer`) with
explicit Kestrel health and peer HTTPS endpoints, narrow PostgreSQL authority
checks (`VerifyPlatformPolicyWorkerAuthorityAsync`,
`VerifyPlatformPolicyWriterAuthorityAsync`), reviewed peer role grants in
`p1-postgres-plan.json`, and owner-run `--provision-platform-policy-peer-roles`
(with no database for `Reader` and no change to `agentweaver-id-environment`),
complete the private Worker `Service` and peer `CiliumNetworkPolicy` routes
with read-only certificate mounts in `deploy/k8s/rbac/platform-egress-proof/`,
and separate the sealing `ValidatingAdmissionPolicyBinding` into
`deploy/k8s/rbac/platform-egress-proof/seal/`.
