---
"Agentweaver.Environment": minor
---

Add the internal `AzureContainerNetworkLogActivationEvidenceReader` in
`Agentweaver.Environment` to query `ContainerNetworkLogs` through
`IContainerNetworkLogQuery` and verify exact owner-supplied probe identity,
`NodeName`, `EventType.type == 5` (`MessageTypePolicyVerdict`), required attempt
label, source port, bounded observation window, destination tuple and protocol,
`FORWARDED` or `POLICY_DENY` `DROPPED` verdict, named allow or explicit deny
attribution, and one consistent nonzero Cilium revision. Reject partial or
saturated results, missing `Reply` flags on `FORWARDED` rows, genuine `Reply`
rows, duplicate or ambiguous contract fields, malformed or coerced labels,
stale or conflicting flows, `POLICY_DENIED` or generic drops, mismatched or
missing revisions, and default-deny drops without explicit `egress_denied_by`
attribution.
