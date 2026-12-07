---
"Agentweaver.Orchestrator": patch
---

Retry validated pending v2 terminal cleanup every five seconds for up to one minute after a cancellation. The in-process retry set stays separate from runtime-start worker slots, deduplicates run keys, rechecks owner authority and cleanup leases, and stops on completion, denial, expiration, or service shutdown.
