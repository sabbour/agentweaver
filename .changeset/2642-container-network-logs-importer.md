---
"Agentweaver.Environment": minor
---

Import AgentHost `ContainerNetworkLogs` with the Environment workload identity and persist each flow batch with a durable cursor in one PostgreSQL transaction. Retry preserves each source row once, and unmatched owner labels remain unattributed and excluded from run results.
