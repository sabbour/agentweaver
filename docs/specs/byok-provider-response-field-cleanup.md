# Specification: Remove `has_api_key` from v1 BYOK provider responses

**Status:** Proposed. [Issue #3099](https://github.com/sabbour/agentweaver/issues/3099).

Clients of the v1 bring-your-own-key (BYOK) provider API need one signal for
credential presence. Keep `hasCredential` and remove `has_api_key`, which v1
always sets to `false` even when the returned provider revision has a published
credential.

## Source baseline

- **v0.34.2 (`013ba5e12915b6a729763e04221c297438b1cd11`):**
  [`ByokProviderSettingsEndpoints.ToResponse`](https://github.com/sabbour/agentweaver/blob/v0.34.2/apps/Agentweaver.Api/Endpoints/ByokProviderSettingsEndpoints.cs#L148-L160)
  and the [personal BYOK response](https://github.com/sabbour/agentweaver/blob/v0.34.2/apps/Agentweaver.Api/Endpoints/UserModelProviderEndpoints.cs#L185-L199)
  set `has_api_key` from whether the API key string is nonempty. The
  [platform endpoint tests](https://github.com/sabbour/agentweaver/blob/v0.34.2/tests/Agentweaver.Tests/Auth/ByokProviderSettingsEndpointsTests.cs)
  assert `true` for a saved key, `false` for a custom endpoint with no key, and
  `true` after a blank update keeps the prior key. The response never returns
  the key itself.
- **v1 (`b6b8e6075ff963555e25b555630a323a5c9ca4f4`):**
  [`ModelProviderDraftEndpoints.Project`](https://github.com/sabbour/agentweaver/blob/b6b8e6075ff963555e25b555630a323a5c9ca4f4/services/projects-config/Agentweaver.Projects.Config/ModelProviderDraftEndpoints.cs#L525-L543)
  serves both scopes. It writes `false` to `has_api_key` and computes
  `hasCredential` from `binding.CredentialVersion is not null`. This reports
  publication for the returned revision, not the contents of the key store or
  whether the provider is available for use. The
  [Gateway routes](../reference/api.md#model-provider-draft-and-available-metadata) use
  [`GatewayOwnerClient`](https://github.com/sabbour/agentweaver/blob/b6b8e6075ff963555e25b555630a323a5c9ca4f4/services/gateway/Agentweaver.Gateway/GatewayOwnerClient.cs#L346-L370)
  to forward the owner's response without rewriting its JSON. The
  [OpenAPI document](https://github.com/sabbour/agentweaver/blob/b6b8e6075ff963555e25b555630a323a5c9ca4f4/services/gateway/Agentweaver.Gateway/GatewayOpenApi.cs#L2943-L2981)
  declares both fields as required booleans in a closed schema.

## Intended behavior and boundaries

Omit `has_api_key` entirely from each successful `ModelProviderDraft` response,
including rows nested in `ModelProviderDraftPage`. This applies to list, read,
create, and update under `/api/v1/platform/byok-providers` and
`/api/v1/projects/{projectId}/byok-providers`, including exact save retries.
Remove the field from both `properties` and `required` in Gateway OpenAPI.
Keep the schema closed and keep `hasCredential` a required boolean with the
same meaning.

Keep all other response fields, including `is_active`, unchanged. Keep request
contracts, access checks, status codes, replay behavior, provider state, key
storage, credential publication and lifecycle, and outbound network access
(egress) unchanged. This response change needs no data migration or key
rotation.

## Affected consumers

| Consumer | Required change |
| --- | --- |
| Native command-line interface (CLI) | Update the exact OpenAPI property, required-field, and type checks in [`ByokDraftCommands.cs`](../../tools/Agentweaver.Cli/Commands/ByokDraftCommands.cs). In [`ByokImportContract.cs`](../../tools/Agentweaver.Cli/Api/ByokImportContract.cs), remove the field from discovery and its sample response. Apply the compatibility rule below to the actual import create response. |
| v1 Web | Remove the field from [`ProjectModelProviderDraft`](../../apps/web/src/v1/contracts.ts#L215-L266), which also supplies the platform type, and update v1 fixtures. The [platform](../../apps/web/src/v1/PlatformModelProviders.tsx) and [project](../../apps/web/src/v1/ProjectModelProviderDrafts.tsx) pages already display key presence from `hasCredential`. |
| Retained legacy Web | Leave the older [`PlatformSettingsPage`](../../apps/web/src/pages/PlatformSettingsPage.tsx), [`ByokProviderConfig`](../../apps/web/src/api/types.ts#L1024-L1036), and their fixtures unchanged. That page reads `/api/admin/byok-providers` through the [legacy client](../../apps/web/src/api/client.ts#L810-L843), not the v1 draft contract. The [Web entry point](../../apps/web/src/App.tsx) loads the v1 app and [its own settings page](../../apps/web/src/v1/App.tsx#L4213). |
| Reference and release notes | Update the saved-row description in [Contracts](../reference/contracts.md#model-provider-draft-metadata). Record the breaking removal, replacement field, and rollout order in the implementation changeset. |

## Import response and recovery

A new Gateway forwards an old Projects & Config response as-is. That owner
can commit a draft and return `has_api_key: false` even after the Gateway
advertises the new schema. If the new CLI rejects that response for the extra
field, the import stops after the draft has already been created.

The new CLI accepts `has_api_key` absent or set to the JSON boolean `false`
in the successful import create response. Treat a present `null` as invalid,
not absent. Reject `true`, every non-boolean value, and other unknown fields.
Keep all other response checks, including `hasCredential: false` on new
drafts. The field never appears in the CLI's import summary. Discovery still
rejects an OpenAPI schema that declares or requires the old field or permits
unknown fields. The exception applies to import responses, not discovery or
the public schema.

An invalid response after the POST remains `import_result_unknown`. The CLI
stops before the next row and reports the operation ID and expected provider
ID; neither identifier confirms success. After the target is stable and the
CLI accepts its schema, retry the same import command with the original
bindings file, digest, context file, account, and target options. The owner
replays the matching operation instead of creating another draft. If the
original inputs are missing or uncertain, stop and reconcile with the original
installation. Do not recapture context or change the file to recover that
write. See [import handling](../../tools/Agentweaver.Cli/Models/ByokImportCommands.cs#L90-L148)
and the [import guide](../guide/manage-model-providers.md#import-model-bindings-as-drafts).

## Acceptance and validation

| Criterion | How to verify |
| --- | --- |
| Public JSON uses the exact response property names in both scopes. `hasCredential` is a boolean: `true` with a published version and `false` without one. The response exposes neither the key nor its internal reference. | Parse each serialized row and compare the complete, case-sensitive property-name set for the fixture in [`PublicProjectionDoesNotSerializeBindingReferencesOrAuditFields`](../../tests/Agentweaver.Projects.Config.Tests/ModelProviderDraftHttpContractTests.cs#L197-L244). Check both credential cases in both scopes; cover the omitted and present forms of optional `reference` and `egress` in the relevant fixtures. Check nested list rows and both scopes' read, create, update, and exact replay in the [owner endpoint tests](../../tests/Agentweaver.Projects.Config.Tests/ModelProviderDraftEndpointTests.cs). CLI summary assertions do not check the serialized API response. |
| Gateway OpenAPI omits the field from `properties` and `required`. List rows and single responses use the revised schema. The Gateway forwards both scopes' responses without changing state or egress data. | Update [`GatewayModelProviderDraftTests`](../../tests/Agentweaver.Identity.Broker.Tests/GatewayModelProviderDraftTests.cs), including the platform and project read fixtures, and run [`GatewayOpenApiParityTests`](../../tests/Agentweaver.Cli.Tests/GatewayOpenApiParityTests.cs). Preserve the frozen Projects & Config owner fixture used by [`GatewayS1OwnerCompatibilityTests.cs`](../../tests/Agentweaver.Identity.Broker.Tests/GatewayS1OwnerCompatibilityTests.cs). |
| Discovery stays strict and import accepts exactly the legacy response exception. | In [`ByokDraftCommandsTests`](../../tests/Agentweaver.Cli.Tests/ByokDraftCommandsTests.cs) and [`ByokImportTests`](../../tests/Agentweaver.Cli.Tests/ByokImportTests.cs), use the new schema by default. Check that discovery rejects the old schema before POST. With the same valid new schema, test import responses with the field absent or `false` (accept), and with `true`, `null`, `"false"`, a number, an array, an object, or another unknown field (reject). Keep schema type mutations for retained fields and checks for missing or invalid `hasCredential`. |
| A committed draft survives a receipt error without a duplicate. | Use [`ImportGatewayFixture.AfterCreate`](../../tests/Agentweaver.Cli.Tests/ImportGatewayFixture.cs#L42-L64) to corrupt the first HTTP 200 response after saving it. Verify the unknown outcome, reported IDs, and no next-row POST. Restore a valid response and retry with identical inputs. Assert the same request and operation ID, one persisted draft for that operation, a confirmed original receipt, and progress to the next row. |
| Both v1 Web pages show the correct key status without `has_api_key`. The reference documents the new response. | Run the Web type check and v1 provider tests with fixtures that omit the field. Run the build, link, and diagram checks in the [testing guide](../guide/testing.md#validate-documentation-changes). |

## Rollout and compatibility

Removing a required field breaks v1 clients that require it. An old CLI
starting a BYOK operation against the new Gateway fails its OpenAPI check
before sending the operation. A new CLI also rejects the old Gateway schema.
Other clients that read `has_api_key` see an absent value instead of `false`
after the owner update. Update them to `hasCredential`, the
published-credential signal. The v0.34.2 API keeps its stored-key signal.

1. Start an operator maintenance window. Pause both platform and project BYOK
   provider route families for new operations, including CLI and Web writes.
   This pause is an operator procedure; the change does not add route
   enforcement. Drain operations already in flight.
2. Roll out the Gateway completely while the maintenance window remains in
   place. Verify the intended Gateway image serves the new closed schema from
   `GET /openapi/v1.json`.
3. Roll out Projects & Config completely. Verify the intended owner image and
   use an operator-authorized probe to check that platform and project
   responses omit `has_api_key` and retain `hasCredential`. Keep client traffic
   paused during this verification. Do not use reopening as the verification.
4. Check that owner responses match the Gateway schema for both route families.
   Reopen both route families only after that check succeeds.
5. Publish the new CLI after the maintenance window ends. Run the new CLI
   discovery check against the updated Gateway before resuming imports.

The checked-in [Gateway](../../deploy/k8s/base/workloads/gateway-deployment.json#L12-L16)
and [Projects & Config](../../deploy/k8s/base/workloads/projects-config-deployment.json#L12-L16)
deployments use one replica and the `Recreate` strategy. The
[deployment helper](../../scripts/release/deploy-kustomize.mjs#L3138-L3160)
applies workloads as a batch before waiting for rollout status. A single
apply that changes both images does not enforce the required order. Rollout
status and schema reads do not account for operations that entered before the
cutover. The maintenance window must cover list, read, create, update, and
credential operations for both platform and project route families. If a
request is interrupted or its response fails validation, treat the write
outcome as unknown. Retry the same operation ID with the same body, account,
context, and target. Do not create a new operation ID. A matching owner receipt
replays the original write.

Before rollout, the release owner must define the operator pause and reopen
procedure and identify external clients that require the removed field. If the
target cannot provide one maintenance window that covers both route families,
stop before applying either change. The design adds no second schema mode and
adds no route-pause implementation.
