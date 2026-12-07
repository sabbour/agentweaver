---
"Agentweaver.Gateway": patch
---

Give run and session status reads a Gateway owner deadline of at least 60
seconds and the corresponding discovered native CLI operations a 70-second
deadline. Keep the default owner timeout, all other operation deadlines, raw
REST behavior, caller cancellation, live readiness checks, and `owner_timeout`
responses unchanged.
