---
"Agentweaver.Abstractions": patch
"Agentweaver.Secrets.AzureKeyVault": patch
"Agentweaver.Identity.Broker": patch
---

Allow verified BYOK model-session credential redemptions to request up to a 10-minute lifetime (bounded by remaining grant and Key Vault expiry) while keeping the 5-minute default for HostedCopilot and all other callers.
