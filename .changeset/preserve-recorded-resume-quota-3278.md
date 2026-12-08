---
---

Preserve the registered test target's live PVC quota when an exact
same-original core-owner upgrade resumes from the freshly recorded phase.
The resume keeps the exact recorded candidate, validates owner and Lease
evidence, uses normal maintenance and final handoff, and omits the quota from
admission and workload apply without changing retained storage or retention
policy.
