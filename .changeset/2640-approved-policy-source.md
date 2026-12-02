---
"Agentweaver.Projects.Config": patch
"Agentweaver.Environment": patch
---

Add a separate versioned approved Platform Policy source read (`GET /internal/policy-source/platform/approved/v1`) on the mutual TLS listener, authorized only for the Environment client certificate. Projects & Config reads the bounded Platform head and its verified `platform.policy.commit.v1` governance approval in one read-only `RepeatableRead` transaction and returns the decision's `OwnerReceiptId` and `OwnerReceiptPosition`. Environment's canonical ceiling source reader (`ICanonicalPlatformPolicySourceReader`) reads the approved route and validates any configured `SourceEpoch` and `ReceiptId` pin while keeping the existing pending route and canonical workload-start gates unchanged.
