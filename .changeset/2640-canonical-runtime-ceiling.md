---
"Agentweaver.Environment": patch
---

Enforce the pinned Platform Policy runtime ceiling in opt-in canonical mode
(`Environment:PlatformEgress:Mode=canonical`): add a scoped serialized source
reader (`ICanonicalPlatformPolicySourceReader`) for concurrent canonical run
requests while preserving `PlatformPolicySourceHttpClient` semantics for other
callers, bind the authenticated head observation to
`Environment:PlatformEgress:Pin`, validate `DeployTimeModelHosts` and per-run
`ModelEndpoint` rules against the unadmitted finite/composed candidate before
reservation, refuse canonical non-System grant writes before reservation until
scoped private-range protection is verified, recheck the head before
authoritative completion/receipts (recording `ReconciliationRequired` on drift
after I/O), keep authorized revocations independent of the policy head, and
keep canonical workload starts, Sandbox recovery provisioning, and BuildTest
pod creation/gate release closed while observe and cleanup remain unblocked.
