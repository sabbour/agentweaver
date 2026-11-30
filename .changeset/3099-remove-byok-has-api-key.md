---
"Agentweaver.Gateway": major
"Agentweaver.Projects.Config": major
"Agentweaver.Web": patch
---

Remove `has_api_key` from v1 BYOK provider responses and OpenAPI. Keep
`hasCredential` as the published-credential signal. The CLI accepts a legacy
import receipt with `has_api_key: false` after a successful write, then rejects
all other values and unknown fields.

Follow the [rollout design](../docs/specs/byok-provider-response-field-cleanup.md#rollout-and-compatibility).
Use an operator maintenance window for both platform and project BYOK route
families. Gate rollout in this order: pause both route families, drain
in-flight operations, fully roll out Gateway, fully roll out Projects & Config,
then use an operator-authorized probe to verify both scopes without reopening
client traffic. Reopen only after the owner responses match the closed schema.
If a write result is unknown, retry the same operation ID and inputs under the
existing replay rules. The change does not add route-enforcement behavior.
Publish the new CLI after the maintenance window ends.
