# HTTP API reference

Use this reference to find HTTP routes, their owning services, and their
authorization requirements. An **owner service** handles an operation's
authoritative state and authorization. A **native route** is mapped by an owner
service; it is not public through the Gateway unless the table lists a Gateway
path. These tables describe source mappings, not deployed addresses.

For request and response contracts, see [service contracts](./contracts.md).
For provider setup, see [Configure providers](../guide/configure-providers.md).
For runtime settings, see [Runtime configuration](./runtime-configuration.md).
The Gateway's `GET /openapi/v1.json` returns the versioned public schemas, which
the [MCP tools](./mcp-tools.md) reference uses.

The checked-in release/Kustomize composition still includes MCP compatibility
image, workload and ingress resources. Their presence does not make MCP a
supported product or acceptance surface. Supported client paths are
Gateway/API, browser and native .NET CLI. Outbound remote MCP connections are
separate.

## CLI operation discovery

The native `agentweaver api operations`, `api describe`, and `api invoke`
commands use the Gateway's currently served `GET /openapi/v1.json` document;
they do not maintain a separate route inventory or apply the retained MCP
compatibility adapter's admission filter. Supported public operations remain
in the CLI catalog even when the adapter does not expose them. The direct
`agentweaver rest` command can address an uncatalogued path on the same Gateway
origin, but this does not add that route
to the catalog or prove operation/API parity. See the [CLI guide](../guide/cli.md#make-a-direct-gateway-request).

Identity Connection browser BFF routes, including `/api/connections/...`, are
not in the Gateway OpenAPI catalog and are not part of CLI parity. The CLI
therefore does not provide complete browser or BFF parity. For the CLI
commands, authorization, and current distribution status, see the
[Agentweaver CLI guide](../guide/cli.md).

## Model-provider Draft and Available metadata

These routes expose provider metadata through the Gateway. New providers have
state `Draft`. Existing `Available` revisions remain readable. A PlatformAdmin
can select one `Available` platform provider for new runs. Projects & Config
owns the records and checks current authority on every request.
Platform operations require an unbound current PlatformAdmin. Project
operations require the exact project binding, no run binding, and a current
project Owner or PlatformAdmin. Every operation requires `api.read` and
`projects.admin`. These operations are excluded from MCP.

| Gateway route | Native owner | Operation ID |
| --- | --- | --- |
| `GET /api/v1/platform/byok-deployment-bindings` | Projects `GET /api/platform/byok-deployment-bindings` | `readPlatformByokDeploymentBindings` |
| `GET /api/v1/platform/byok-providers` | Projects `GET /api/platform/byok-providers` | `listPlatformByokProviderDrafts` |
| `GET /api/v1/platform/byok-providers/{providerId}` | Projects `GET /api/platform/byok-providers/{providerId}` | `readPlatformByokProviderDraft` |
| `POST /api/v1/platform/byok-providers` | Projects `POST /api/platform/byok-providers` | `createPlatformByokProviderDraft` |
| `PUT /api/v1/platform/byok-providers/{providerId}` | Projects `PUT /api/platform/byok-providers/{providerId}` | `updatePlatformByokProviderDraft` |
| `DELETE /api/v1/platform/byok-providers/{providerId}` | Projects `DELETE /api/platform/byok-providers/{providerId}` | `removePlatformByokProvider` |
| `POST /api/v1/platform/byok-providers/{providerId}/activate` | Projects `POST /api/platform/byok-providers/{providerId}/activate` | `activatePlatformByokProviderDraft` |
| `POST /api/v1/platform/byok-providers/deactivate` | Projects `POST /api/platform/byok-providers/deactivate` | `deactivatePlatformByokProviderDraft` |
| `GET /api/v1/projects/{projectId}/byok-providers` | Projects `GET /api/projects/{projectId}/byok-providers` | `listProjectByokProviderDrafts` |
| `GET /api/v1/projects/{projectId}/byok-providers/{providerId}` | Projects `GET /api/projects/{projectId}/byok-providers/{providerId}` | `readProjectByokProviderDraft` |
| `POST /api/v1/projects/{projectId}/byok-providers` | Projects `POST /api/projects/{projectId}/byok-providers` | `createProjectByokProviderDraft` |
| `PUT /api/v1/projects/{projectId}/byok-providers/{providerId}` | Projects `PUT /api/projects/{projectId}/byok-providers/{providerId}` | `updateProjectByokProviderDraft` |
| `DELETE /api/v1/projects/{projectId}/byok-providers/{providerId}` | Projects `DELETE /api/projects/{projectId}/byok-providers/{providerId}` | `removeProjectByokProvider` |
| `GET /api/v1/platform/byok-providers/{providerId}/credential` | Identity Broker `GET /api/platform/byok-providers/{providerId}/credential` | `readPlatformByokProviderCredential` |
| `PUT /api/v1/platform/byok-providers/{providerId}/credential` | Identity Broker `PUT /api/platform/byok-providers/{providerId}/credential` | `setPlatformByokProviderCredential` |
| `DELETE /api/v1/platform/byok-providers/{providerId}/credential` | Identity Broker `DELETE /api/platform/byok-providers/{providerId}/credential` | `disablePlatformByokProviderCredential` |
| `GET /api/v1/projects/{projectId}/byok-providers/{providerId}/credential` | Identity Broker `GET /api/projects/{projectId}/byok-providers/{providerId}/credential` | `readProjectByokProviderCredential` |
| `PUT /api/v1/projects/{projectId}/byok-providers/{providerId}/credential` | Identity Broker `PUT /api/projects/{projectId}/byok-providers/{providerId}/credential` | `setProjectByokProviderCredential` |
| `DELETE /api/v1/projects/{projectId}/byok-providers/{providerId}/credential` | Identity Broker `DELETE /api/projects/{projectId}/byok-providers/{providerId}/credential` | `disableProjectByokProviderCredential` |
| `PUT /api/v1/platform/model-pricing/rate-cards/{id}/{version}` | Events `PUT /api/platform/model-pricing/rate-cards/{id}/{version}` | `savePlatformManualRuntimeRateCard` |

List routes accept only `pageSize` and `afterProviderId`. Saves use an
operation ID and expected revision; create uses revision `0`, while update
requires a positive revision. Save retries return the revision committed by
the original operation. Create and update accept optional nullable
`rate_card_id` and `rate_card_version` fields. API callers must provide both or
neither. Omitting both on update preserves the existing attachment; sending both
as `null` clears it. Saving the link does not activate the provider; Projects
verifies the linked rate card against Events during key publication. Activation requires the current positive
`expectedSettingsRevision` and `expectedProviderRevision`. It also requires an
`Available` platform provider with stored credential and pricing evidence.
Deactivation requires `expectedSettingsRevision`.

Provider removal requires a JSON object with a nonempty UUID `operationId`
and the current positive provider `expectedRevision`. `202` returns
`{"operationId":"...","status":"pending"}` after Projects commits the removal
intent. Retry the same request with the same ID and original revision. Exact
replays return `202` while Broker settles the credential or `204` after
Projects finalizes the `Disabled` revision. A removed platform default is
restored atomically to hosted Copilot for future runs. Accepted runs keep
their original provider, key, and price pins. The provider is hidden from new
lists and selections while removal is pending or complete.

Credential `GET` status routes return only `scope`, `projectId`, `providerId`, `providerRevision`, `state` (`not_set`, `enabled`, `disabled`, `pending`, or `quarantined`), and `credentialRevision` with `Cache-Control: no-store`. Credential `PUT` routes are write-only and store raw API keys in the dedicated
BYOK Key Vault (`byok-<scope>-<providerId>`). Responses and logs never include
the key, key hashes, or vault secret names. Each `PUT` accepts `operationId`,
`expectedProviderRevision`, `expectedCredentialRevision`, and one mode: `apiKey`
(upload or rotate), `recoverySecretVersion` (recover a quarantined write for the
same `operationId`), or `recheckExistingVersion: true` (verify the stored,
enabled Vault version against the current provider revision without uploading a
key or creating a new Vault version, or replay an in-flight `PublicationPending`
or `Published` upload or rotation using the original claim fingerprint). Existing-vault reference attachment
is rejected (`400 existing_vault_reference_not_supported`). On publication,
Projects checks the locked revision's `rate_card_id` and `rate_card_version`
against Events; a verified card transitions the provider to `Available`, while
missing, invalid, or unavailable pricing leaves it `Draft` with the proved key
saved. Responses include `providerState` (`Draft` or `Available`). An uncertain Key
Vault write is quarantined and never re-sent; callers can recover with
`recoverySecretVersion` after verifying operation provenance, or cancel with
`DELETE ...?operationId=<guid>&cancel=true`. Cancellation is final unless
Projects & Config already committed a matching publication receipt, in which
case the receipt wins. `DELETE` disables the credential slot, returns the
provider head to `Draft`, and blocks new
run-selection pins under the provider lock while keeping earlier accepted pins
redeemable. The legacy
private Projects publication path returns `503 credential_publication_unavailable`.
Platform create accepts an optional `reference` to reserve the exact spelling
of a deployment-managed BYOK model, with the matching `targetInstallationId`.
Reservations are permanent and start as
inactive Drafts. `ProjectsConfig:ProviderReferenceReservationsEnabled`
defaults to `false`; an authorized replay still works when it is off. See the
[reference reservation contract](./contracts.md#model-provider-draft-metadata)
for syntax, conflicts, and recovery.
Public metadata requests accept only verified rate-card identity fields; they
do not accept rate values. The public response `state` is `Draft` or
`Available`; the provider revision rules are in the
[service contract](./contracts.md#customer-provided-model-provider-draft-contract).

The CLI exposes these routes as `platform byok` and `project byok` commands.
`set-key` uploads a UTF-8 API key as `application/octet-stream` (`If-Match` for
the provider revision and `Idempotency-Key` for the operation ID) after verifying
the draft revision and operation status (`404`). `recheck-key` calls the
credential `PUT` with `application/json` and `recheckExistingVersion: true`;
`disable-key` calls the credential `DELETE` with `cancel: false`. The CLI
prints only validated receipt fields and uses exit code `1` for conflicts,
quarantined credentials, and pending publication, and code `130` for cancellation.
See the [contract details](./contracts.md#customer-provided-model-provider-draft-contract).

To inspect an in-flight or uncertain credential operation without re-sending
`PUT` or `DELETE`, call
`GET /api/v1/platform/byok-providers/{providerId}/credential/operations/{operationId}`
or
`GET /api/v1/projects/{projectId}/byok-providers/{providerId}/credential/operations/{operationId}`.
Both routes require current `api.read` and `projects.admin` authority, reject
query parameters and request bodies, and return `Cache-Control: no-store`. The
response returns `operationId`, `scope`, `projectId`, `providerId`, and `status`
(`pending`, `publication_pending`, `published`, `quarantined`, `cancelled`,
`disable_pending`, or `disabled`), plus `providerRevision` and `hasCredential`
when completed. Secret versions, credential revisions, and configuration hashes
are omitted. Terminal `published` and `disabled` statuses are returned only
after both Identity Broker and Projects & Config complete the operation.

The deployment-binding read takes no query or request body. It returns the
responding Projects process's startup `revision` and BYOK `bindings`. Each
binding has a `reference`, `enabled`, and `reasoningEfforts`. A missing
startup copy returns `503`. The response is not a deployment-wide inventory.

The platform provider list returns `switchMode`, `activeProviderId`,
`activeProviderRevision`, and `settingsRevision` with the provider rows.
`activeProviderRevision` is a nullable `int64` that holds the saved
`ModelDefaultSwitch.ProviderRevision` when `switchMode` is `active`, and `null`
for uninitialized settings, Copilot (`explicitHosted`), and project lists. The
three switch modes are `untouched`, `active`, and `explicitHosted`. Activation
replaces only the installation base and managed task fallbacks. Re-activating the
same active provider refreshes the base selection and only the already managed
task kinds, leaving unmanaged or restored task defaults unchanged. Deactivation
restores the shipped hosted Copilot task choices and keeps the provider and
credential. Explicit project, role, agent, and task model choices stay in place.
Accepted runs keep their saved selections; a settings revision applies only to
fresh starts.

Platform and project provider metadata accept `rate_card_id` and `rate_card_version` as a
pair. Update preserves a pair when both fields are omitted. Send both fields as
`null` to clear it. Authorized platform and project list, read, create, and update responses return the saved pair.

Manual pricing writes accept exact JSON decimal rates and immutable `{id,
version}` keys. A `409` rate-card conflict means that the key and version
already identify different content. Save the prices under a new version;
do not overwrite the existing version. The provider can link the new version
in the next metadata save.

## Periodic issue sync

These routes do not require a run. They require an authenticated project Owner
with `api.read` and `projects.admin`; run-bound and purpose-bound tokens are
rejected. Gateway exposes them under `/api/v1`. The retained MCP compatibility
adapter prefixes its generated tool operation IDs with `agentweaver_`; this is
source behavior, not a supported product use path.

| Gateway route | Native owner | Operation ID |
| --- | --- | --- |
| `GET /api/v1/projects/{projectId}/issue-sync` | Orchestrator `GET /api/projects/{projectId}/issue-sync/` | `readIssueSync` |
| `PUT /api/v1/projects/{projectId}/issue-sync` | Orchestrator `PUT /api/projects/{projectId}/issue-sync/` | `configureIssueSync` |
| `POST /api/v1/projects/{projectId}/issue-sync/grants` | Identity same path without `/v1`, with trailing slash | `createIssueSyncGrant` |
| `GET /api/v1/projects/{projectId}/issue-sync/grants/{grantId}` | Identity same path without `/v1` | `readIssueSyncGrant` |
| `POST /api/v1/projects/{projectId}/issue-sync/grants/{grantId}/revoke` | Identity same path without `/v1` | `revokeIssueSyncGrant` |

Create a grant with `{ "selectionCode": "<fresh Identity repository selection code>" }`
after selecting the project's connected GitHub App repository. Identity consumes
the owner-bound selection once and returns
`{ grantId, project: { projectId, tenantId, creatorId, connectionId, repository: { owner, name } }, active }`.
No credential appears in public responses. Secret-authenticated repositories
cannot borrow run-token redemption for background sync.

Configure with `{ expectedRevision, settings: { enabled, grantId,
intervalSeconds, maxItems, maxCycleSeconds } }`. `expectedRevision` is zero on
creation and the returned revision on edits. `intervalSeconds` is 30-86400,
`maxItems` 1-100, and `maxCycleSeconds` 5-120 and no larger than the interval.
A cycle reads one page of at most `maxItems` issues and reconciles at most
`maxItems` tasks, within its deadline. Configuration and status return
`projectId`, `tenantId`, `revision`, `settings`, safe `grantProof`, `nextCycleAt`,
nullable `lastCycleAt`, `status`, nullable `errorCode`, `importPage`, and
`taskCursor`. An unconfigured project returns 404, not fabricated status.
Concurrent configuration/cycles return 409.

Owners may disable sync even after its grant is revoked or the repository is
unselected. Revocation returns `{ "revoked": true }` and prevents the next
cycle; in-flight cycles also revalidate before effects. Only the creator or
a current tenant administrator can revoke a grant. Grant reads validate the original
creator's current authority. A changed repository does not reuse old mappings.

Status is `configured`, `disabled`, `running`, `succeeded`, or `failed`.
Failure codes include `issue_sync_grant_revoked`,
`issue_sync_creator_not_owner`, `issue_sync_repository_not_selected`,
`issue_sync_cycle_timeout`, provider-specific `issue_sync_provider_*`,
and `issue_sync_create_outcome_pending`. Failures preserve confirmed progress
and retry next cycle; uncertain external writes are not reported as success.
See [reconciliation and recovery](../deep-dive/orchestration.md#periodic-repository-issue-sync).

Private routes are not Gateway/MCP tools. Identity
`POST /internal/issue-sync/grants/{grantId}/token` and
`POST /internal/issue-sync/grants/{grantId}/validate` accept only the configured
Orchestrator mTLS peer. Projects `POST /internal/issue-sync/project-authority`
accepts only the Identity mTLS peer and `{ projectId, tenantId, creatorId }`.
Projects' authenticated `GET /api/projects/{projectId}/issue-sync-owner`
and `issue-sync-authority` provide live owner and selected-repository proofs.
The native `GET /api/projects/{projectId}/issue-sync-grant-revocation` supplies
current creator/admin revocation evidence without granting worker authority.
These routes never create run or secret grants. Webhooks and conflict prompts
are out of scope.

## How to read this reference

Some tables list a route prefix and its suffixes. Append a suffix to the prefix
to form the full path. A route constraint such as `:guid` or `:long` describes
the accepted value; it is not part of the value you send. An empty suffix adds
no slash.

The **Gateway** column shows whether the Gateway exposes the same suffix under
the versioned prefix. `No` means the route is native-only. Where a table notes
that the Gateway omits a trailing slash, use the path shown in the Gateway
column.

### Authorization key

All protected routes validate the configured issuer, audience, and token
lifetime. Scopes do not replace current roles, owner state, or immutable bindings.

| Key | Requirement |
| --- | --- |
| Public | No bearer required. Callback routes still validate their protocol transaction. |
| Bearer | Authenticated Broker bearer; additional owner checks are described by the operation. |
| Read | `api.read`, active tenant membership, and current project read authority: TenantAdmin, Owner, Contributor, or Viewer. Token bindings must match the resource. |
| Admin | `api.read` and `projects.admin`, active membership, and TenantAdmin or project Owner authority. |
| Selection | `api.read` and `projects.orchestrator`, current project Orchestrator assignment, and matching project/run binding. |
| Coordination | Exact project/run bearer with `api.read` and `projects.orchestrator`, matching owner audience, and a current accepted Projects selection. |
| Journal | Authenticated signed project/run scope, current Sessions provider binding, and owner-authorized journal access. Writes also require the appropriate owner admission. |
| Private Knowledge | Current `AccessPrivateKnowledge` permission plus `ReadRunSelection` authority. Run-scoped routes use the accepted run Memory selection; project-wide search requires an unbound token and uses only existing run-provider bindings. The permission comes from Projects, not record content. |
| Runtime | Authenticated bearer plus exact current runtime registration, placement, purpose, proof, or receipt required by that operation. These are not ordinary user write APIs. |
| Environment read | Bearer plus current `ReadProjects` authority and matching tenant/project/run binding. |
| Environment write | Bearer plus current `WriteProjects` authority, matching owner binding, and operation-specific fences. Operations that read accepted selections also require `ReadRunSelection`. Projects does not grant `WriteProjects` to run-bound callers. |
| Browser | Broker local session cookie; mutations require antiforgery protection. |

The optional `X-Agentweaver-Tenant` header is a selector. Owners validate it;
clients cannot use it to grant membership or change identity.

## Gateway

### Environment discovery and recovery

The Gateway forwards these routes to the configured Environment owner. All
routes require a Broker bearer and a matching tenant. Any project or run
binding in the token must match the route. Environment checks current authority
and generation fences; Gateway
authentication alone does not grant access. The routes are not MCP tools.

| Method | Gateway path | Operation ID | Owner authority |
| --- | --- | --- | --- |
| GET | `/api/v1/projects/{projectId}/runs/{runId}/environments` | `listRunEnvironments` | `WriteProjects` and `ReadRunSelection` |
| GET | `/api/v1/projects/{projectId}/runs/{runId}/environments/{environmentId}/lifecycle` | `readEnvironmentLifecycle` | `ReadProjects` |
| GET | `/api/v1/projects/{projectId}/runs/{runId}/environments/{environmentId}/workspace-volumes` | `listEnvironmentWorkspaceVolumes` | `WriteProjects` and `ReadRunSelection` |
| GET | `/api/v1/projects/{projectId}/runs/{runId}/environments/{environmentId}/workspace-volumes/{volumeId}` | `readEnvironmentWorkspaceVolume` | `ReadProjects` |
| POST | `/api/v1/projects/{projectId}/runs/{runId}/environments/{environmentId}/workspace-volumes/{volumeId}/bind` | `bindEnvironmentWorkspaceVolume` | `WriteProjects` and `ReadRunSelection` |
| POST | `/api/v1/projects/{projectId}/runs/{runId}/environments/{environmentId}/workspace-volumes/{volumeId}/unbind` | `unbindEnvironmentWorkspaceVolume` | `WriteProjects` and `ReadRunSelection` |
| POST | `/api/v1/projects/{projectId}/runs/{runId}/environments/{environmentId}/workspace-volumes/{volumeId}/release` | `releaseEnvironmentWorkspaceVolume` | `WriteProjects` and `ReadRunSelection` |
| POST | `/api/v1/projects/{projectId}/runs/{runId}/environments/{environmentId}/sandbox/provision` | `provisionEnvironmentSandbox` | `WriteProjects` and `ReadRunSelection` |
| GET | `/api/v1/projects/{projectId}/runs/{runId}/environments/{environmentId}/sandbox` | `readEnvironmentSandbox` | `WriteProjects` and `ReadRunSelection` |
| POST | `/api/v1/projects/{projectId}/runs/{runId}/environments/{environmentId}/sandbox/abandon` | `abandonEnvironmentSandbox` | `WriteProjects` and `ReadRunSelection` |
| POST | `/api/v1/projects/{projectId}/runs/{runId}/environments/{environmentId}/sandbox/reconcile` | `reconcileEnvironmentSandbox` | `WriteProjects` and `ReadRunSelection` |
| GET | `/api/v1/projects/{projectId}/runs/{runId}/environments/{environmentId}/sandbox/v1/operations/{operationId}/provider-attempts` | `readEnvironmentSandboxProviderAttempts` | `WriteProjects` and `ReadRunSelection` |
| GET | `/api/v1/projects/{projectId}/runs/{runId}/environments/{environmentId}/sandbox/v1/late-resource-cleanups` | `readEnvironmentSandboxLateResourceCleanups` | `WriteProjects` and `ReadRunSelection` |

The two list operations accept `limit` (default `25`, range `1` through
`100`) and an opaque `cursor`. Environment-list cursors are bound to the tenant,
project, and run. Workspace-volume cursors are also bound to the Environment
and its current lifecycle generation. A cursor for another scope is rejected.
Sandbox inspection requires the
`networkPolicyGeneration` query value. Reconciliation accepts the same value
as optional input. The bind, unbind, release, provision, and abandon requests
are limited to 16 KiB. A larger request returns `413 Payload Too Large` before
the Gateway forwards it. Environment applies the same limit at its owner
routes. Reconcile has no request body.

Recovery writes use the expected resource, data, transition, or provider
generations in the request. Repeat an uncertain operation with the same
idempotency key and generation values. Do not start a replacement operation
while the saved operation is pending or unresolved. A `202 Accepted` response
means the owner recorded work; it does not mean that provider work completed.
The [Environment Sandbox architecture](../architecture/environment-sandbox.md#authorization-and-api)
describes the durable fences and recovery behavior.

### Project backlog content

The Orchestrator owns project backlog tasks independently of runs. The Gateway
forwards the tenant selector and exposes these versioned operations:

| Method | Gateway path | Authority |
| --- | --- | --- |
| GET | `/api/v1/projects/{projectId}/backlog` | Current `ReadProjects` |
| POST | `/api/v1/projects/{projectId}/backlog/tasks` | Current `WriteProjects` |
| POST | `/api/v1/projects/{projectId}/backlog/ready-all` | Current `WriteProjects` |
| PUT | `/api/v1/projects/{projectId}/backlog/tasks/{taskId}/content` | Current `WriteProjects` |
| PUT | `/api/v1/projects/{projectId}/backlog/tasks/{taskId}/position` | Current `WriteProjects` |
| PUT | `/api/v1/projects/{projectId}/backlog/tasks/{taskId}/state` | Current `WriteProjects` |
| POST | `/api/v1/projects/{projectId}/backlog/tasks/{taskId}/archive` | Current `WriteProjects` |
| DELETE | `/api/v1/projects/{projectId}/backlog/tasks/{taskId}` | Current `WriteProjects` |
| PUT | `/api/v1/projects/{projectId}/backlog/tasks/{taskId}/dependencies/{prerequisiteTaskId}` | Current `WriteProjects` |
| DELETE | `/api/v1/projects/{projectId}/backlog/tasks/{taskId}/dependencies/{prerequisiteTaskId}` | Current `WriteProjects` |

Task deletion is rejected when another task depends on it, when it came from an
accepted work plan, when it has a repository issue sync receipt, or while that
project's issue sync cycle is active. Once queue positions are installed, a
successful deletion compacts the task's state queue in the same transaction.

The native paths replace `/api/v1` with `/api`. Reads require `api.read`.
Writes also require `projects.admin` and project Owner or tenant administrator
authority. Run-bound and purpose-bound tokens cannot use these routes. An
optional project binding must match the route. The bearer must include the
Orchestrator and Projects audiences. The owner rechecks membership and role
revisions after acquiring the graph lock and again before committing every
write.

The Orchestrator locks the project's `backlog_projects` row before reading or
mutating its graph. Task and dependency changes serialize through that project
mutex and the expected graph revision; dependency rows are read under the mutex
and changed only by insert or delete. The planned runtime role therefore needs
no `UPDATE` privilege on `backlog_dependencies`.

Capture accepts `taskId`, `expectedGraphRevision`, and `content`. Content
contains `title`, optional `description`, `lifecycle` (`open` or `closed`,
default `open`), and optional `repositoryIssue`. A title has 1-512 characters
and no control characters. A description has at most 65,536 characters and no
NUL character. The owner trims the title. Content replacement also requires
`expectedTaskRevision`. Both operations return the current project graph;
stale revisions and duplicate repository issues return `409` with typed
backlog issues. An unchanged replacement preserves both revisions.
The initial task revision is `0`; callers must accept and pass that value as
`expectedTaskRevision` until an edit advances it.

`repositoryIssue` contains a provider catalog ID (`providerId`), a typed
`repository` with `owner` and `name`, and a positive `issueNumber`. Repository
names are normalized to lowercase. A project can link an issue to only one
task, including archived tasks. Issue-sync clients read the graph to reuse
that identity on repeated import; a conflicting insert does not create a
second task. These routes do not call the repository provider or synchronize
issues.

Closing a ready task moves it back to backlog. A closed task cannot become
ready or receive a new claim. Closing a claimed task retains its existing
claim and run ownership; it does not cancel execution. Reopening does not
schedule work. Archive remains separate from open/closed lifecycle.
Historical ID-only tasks retain an empty title until edited.

State writes can move an unclaimed open task between `backlog` and `ready`;
only an atomic claim can set `claimed`. Dependency writes reject self-links,
cross-project links, missing tasks, and cycles. Adding an existing dependency
succeeds as a no-op and does not change the graph revision. Marking a task
Ready queues it but does not prove its prerequisites are complete. A claim
checks current prerequisite execution and output evidence again and returns
typed blockers when work is not eligible. Archive and dependency changes use
the same graph lock and revision checks as task edits.

Position writes use a zero-based insertion index in the complete state queue
after removing the moved task. Hidden archived or closed tasks still occupy
queue slots, and each successful move reindexes affected queues. Insertion is
unavailable until migration 035 installs persisted positions.

Each task snapshot includes a zero-based `position` within its queue. A position
write sends `state`, `position`, `expectedGraphRevision`, and
`expectedTaskRevision`. The owner reorders the queue under the graph lock and
advances revisions for every task whose state or position changes. Batch-ready
sends `expectedGraphRevision` and moves open, unarchived tasks without a
pending automation invocation from Backlog to Ready in one graph change.
Prerequisites are still checked when a run claims a task.

Delete sends `expectedGraphRevision` and `expectedTaskRevision`. The owner
rejects claimed, archived, or provisional tasks, tasks that have dependents,
and tasks promoted from an accepted work plan. It removes the deleted task's
own prerequisite links in the same transaction.

Migration `026_backlog_task_content.sql` stores editable content.
Migration `035_backlog_task_queue_position.sql` stores queue order and adds the
index used to read it. The new owner image accepts the complete schema before
035 is applied, but position and batch-ready writes return `503` until then.
Both migration versions, the backlog delete grant, and the PostgreSQL plan
hash are recorded in the reviewed plan; none is applied to a live database.
MCP discovers these operations from the Gateway catalog. The retained Board
supports queue order, batch-ready, state, archive, and prerequisite actions; it
does not start a run.

### Repository team sync

The Gateway exposes an explicit preview-and-commit operation for the current
project team:

| Method | Gateway path | Native owner path | Operation ID |
| --- | --- | --- | --- |
| GET | `/api/v1/projects/{projectId}/team/sync` | Orchestrator `GET /api/projects/{projectId}/team/sync` | `readProjectTeamSync` |
| POST | `/api/v1/projects/{projectId}/team/sync` | Orchestrator `POST /api/projects/{projectId}/team/sync` | `commitProjectTeamSync` |

Both operations require an unbound bearer with `api.read` and `projects.admin`,
current project Owner authority, an active project with a GitHub App repository
selection, and a fresh repository selection code in
`X-Agentweaver-Team-Sync-Selection`. The Gateway forwards the selection code
only as a request header. Responses are `Cache-Control: no-store`.

GET previews changes derived from the current Projects & Config cast and
charters. The preview includes `configurationRevision`, `changeSetHash`,
`nothingToSync`, and changed `.squad/` paths with an `added`, `modified`, or
`removed` kind. POST requires `expectedConfigurationRevision` and
`expectedChangeSetHash` from that preview. The owner recomputes the exact plan
and rejects stale project configuration, repository head, or file content
with `409` before creating a commit. It writes only `.squad/team.md` and
canonical charter paths for current cast members; it does not load repository
files as a team roster or mirror them automatically.
The preview hash also binds the selected GitHub installation and numeric
repository identity, so a repository rename or replacement requires a new
preview even when its path and contents appear unchanged.
The optional commit message is limited to 200 characters and cannot contain
control characters. These routes are excluded from the MCP tool catalog so
repository sync remains an explicit web action.

Repository sync is not AgentSuite export/import. Repository sync reads and
commits selected `.squad/` files in the configured repository. AgentSuite
export/import transfers a digest-checked portable archive, and import stages a
casting proposal for review and confirmation. Neither AgentSuite operation
reads or writes repository files.

Source: `services/gateway/Agentweaver.Gateway/GatewayEndpoints.cs` and
`GatewayRouteCatalog.cs`.

| Method | Path | Auth | Purpose |
| --- | --- | --- | --- |
| GET | `/openapi/v1.json` | Public | OpenAPI 3.1 route and schema catalog. |
| GET | `/agents/agentweaver.agent.md` | Public | Operator agent definition as `text/markdown`; excluded from OpenAPI and the MCP catalog. |
| GET | `/api/v1/authorization/context` | Bearer; `api.read`, non-purpose token | Fresh Projects actor, tenant, binding, and effective authority. |
| GET | `/api/v1/authorization/target-context` | Bearer; `api.read`, unbound current PlatformAdmin | Read the authorized Projects database namespace ID and current effective authority. |
| GET | `/health/live` | Public | Process liveness. |
| GET | `/health/ready` | Public | Gateway host readiness. |

The public Gateway surface is an explicit route catalog. The tables below list
the routes owned by Projects & Config, Orchestrator, Knowledge, and Events.
Unmapped `/api/v1/{**path}` requests return `404 route_not_found`; the Gateway
does not provide a generic upstream proxy.

The Gateway preserves owner statuses and response bodies. `202` reports
acceptance, not completion. Unavailable or invalid owner responses return `502`;
owner request timeouts return `504`. See [Gateway](../guide/gateway.md) for CORS,
body bounds, and selector forwarding.

### Identity connection BFF

These routes are outside the OpenAPI/MCP catalog. Repo App BFF mappings forward
the same path to Identity. They do not establish that the matching Identity
producer route is registered in the current host.

Prefix: `/api/auth/github/repo-app`.

| Method | Suffix | Auth | Purpose |
| --- | --- | --- | --- |
| POST | `/authorizations` | Bearer; no tenant selector | Begin user Repo App authorization. |
| GET | `/authorization/status` | Bearer; no tenant selector | Read redacted authorization status. |
| GET | `/authorizations/{transactionId}` | Bearer; no tenant selector | Read transaction status. |
| POST | `/authorization/refresh` | Bearer; no tenant selector | Refresh user authorization. |
| DELETE | `/authorization` | Bearer; no tenant selector | Revoke user authorization. |

| Method | Full path | Auth | Purpose |
| --- | --- | --- | --- |
| GET | `/auth/github/repo-app/callback` | Public; exact `__Host-agentweaver-repo-app-auth` transaction cookie | Forward only `code`, `state`, and `error` to Identity. |
| GET | `/auth/github/repo-app/installation/callback` | Public; exact `__Host-agentweaver-repo-app-install-auth` transaction cookie | Forward only installation callback fields. |

Prefix: `/api/connections/copilot-user/v1`. Native Identity prefix:
`/internal/connections/copilot-user`.

| Method | Suffix | Auth | Purpose |
| --- | --- | --- | --- |
| POST | `/begin` | Bearer; current connection-scope authority | Start Copilot connection. Optional `cliCallbackUri` is limited to the fixed IPv4 loopback callback. |
| POST | `/complete` | Bearer and exact link cookie | Complete state-matched authorization. |
| POST | `/refresh` | Bearer; expected revision | Refresh the connection. |
| POST | `/revoke` | Bearer; expected revision | Revoke the connection. |
| GET | `/{connectionId:guid}` | Bearer; current connection authority | Read status. |
| GET | `/list?scope={project\|platform}&scopeId={id}&pageSize={1-50}&afterConnectionId={guid}` | Bearer; current connection-scope authority | Read a stable page of safe connection receipts for the current issuer, actor, tenant, and scope. |
| POST | `/callback-relay` | Public; valid pending CLI state | Return only the protected CLI loopback callback address. It does not return a bearer or GitHub credential. |

All authenticated Copilot operations require an unbound bearer and current
`WriteProjects` for project scope, or `WritePlatformRuntimeDefaults` for platform
scope. These permissions require `api.read` and `projects.admin`. Existing
connections also require the original owner issuer and actor.

The Gateway callback relay accepts a JSON body with `state`, up to 16 KiB. A
larger body returns `413` with `request_body_too_large`, with or without
`Content-Length`. The Gateway does not forward an oversized body. A query
string, a missing media type, or a media type other than `application/json`
returns `400` with `copilot_callback_relay_request_invalid`. The Gateway
forwards the state to the Broker without a bearer and returns the fixed
`http://127.0.0.1:49173/oauth/callback` address only when the protected state
is valid and pending. The state expires after five minutes. The completion
operation consumes it once and still requires the callback cookie and the
original signed-in owner. Web popup callbacks keep their existing opener flow.

Prefix: `/api/connections/remote-mcp/v1`. Native Identity prefix:
`/internal/connections/remote-mcp`.

| Method | Suffix | Auth | Purpose |
| --- | --- | --- | --- |
| POST | `/register` | Admin; unbound bearer | Register an OAuth binding. |
| GET | `/{connectionId:guid}` | Read; unbound bearer, current owner binding | Read redacted status. |
| POST | `/{connectionId:guid}/consent` | Admin; unbound bearer, current binding and revisions | Prepare provider consent. |
| POST | `/{connectionId:guid}/refresh` | Admin; unbound bearer, expected connection/credential/configuration revisions | Refresh owner-held credentials. |
| POST | `/callback` | Admin; unbound bearer, pending state-matched binding | Complete code or denied-consent callback. |
| POST | `/{connectionId:guid}/disconnect` | Read; unbound bearer, current owner binding and revisions | Clear protected token references. |

Copilot and Remote MCP BFF calls forward the optional explicit tenant selector.
They are distinct from the direct Broker browser Repo App surface below.

## Projects & Config

Source: `services/projects-config/Agentweaver.Projects.Config/`.
Native project prefix: `/api/projects`.
Gateway project prefix: `/api/v1/projects`.

Use [Configure providers](../guide/configure-providers.md) to set up providers
before you accept a run selection. The routes below show where the Gateway
exposes project configuration and run-selection operations.

Every response containing a `ProjectSummary` includes `effectiveRoles`. Each
entry identifies a role name and its exact `tenant` or `project` resource
scope. Projects & Config includes only active roles for the current caller on
the project or its selected tenant and rechecks them against current owner
state. Tenant-wide roles appear on each applicable tenant project. These
values are for display only: they are not permissions, a client-side
authorization cache, or a grant.

| Method | Native suffix | Auth | Purpose | Gateway |
| --- | --- | --- | --- | --- |
| POST | `/` | Admin; unbound token, TenantAdmin | Create a project and atomically assign the creator active Owner authority with an audit record. Returns 403 for stale or revoked authority and 503 `role_assignment_unavailable` if database role-write grants are unavailable; failures roll back project creation. | Yes, empty suffix |
| GET | `/` | Read; unbound token | List visible tenant projects. | Yes, empty suffix |
| GET | `/{projectId}` | Read; exact signed run when `runId` is supplied | Read project metadata. | Yes |
| PATCH | `/{projectId}` | Admin | Update name and lifecycle at `expectedRevision`. | Yes |
| GET | `/{projectId}/role-assignments` | Read; unbound token, TenantAdmin or project Owner | List active project role assignments. | Yes |
| POST | `/{projectId}/role-assignments` | Admin; unbound token, TenantAdmin | Assign a project role to a tenant member. | Yes |
| DELETE | `/{projectId}/role-assignments/{assignmentId:guid}` | Admin; unbound token, TenantAdmin | Revoke an assignment at `expectedRevision`. | Yes |
| GET | `/{projectId}/configuration` | Read | Read current or requested `revision`. | Yes |
| GET | `/{projectId}/configuration/choices` | Read | Read current project-scoped model and platform provider choices. No query parameters; `no-store`. | Yes |
| PUT | `/{projectId}/configuration` | Admin | Append validated configuration. Accepts an optional nullable `scanCharterAgentId` to run a post-commit local scan on one charter and return `charterScan` (`completed` with `report`, or `unavailable` with `code: "charter_scan_unavailable"`). Blank or unmatched selectors return `400 invalid_charter_selection` after auth, revision, and configuration checks. | Yes |
| GET | `/{projectId}/casting/universes` | Read | List supported universe names for an authorized project. | Yes |
| POST | `/{projectId}/casting/proposals` | Admin | Stage a complete configuration draft for review. | Yes |
| POST | `/{projectId}/casting/proposals/scenario` | Admin | Create a scenario-based proposal. | Yes |
| POST | `/{projectId}/casting/proposals/manual` | Admin | Create a manual proposal. | Yes |
| POST | `/{projectId}/casting/proposals/blueprint` | Admin | Create a proposal from a blueprint. Returns the proposal and the skill bindings it couldn't apply. | No |
| GET | `/{projectId}/casting/proposals` | Read | List proposals with optional `limit` (1–100, default 50). | Yes |
| GET | `/{projectId}/casting/proposals/{proposalId:guid}` | Read | Read a proposal. | Yes |
| PATCH | `/{projectId}/casting/proposals/{proposalId:guid}` | Admin | Revise a proposal. | Yes |
| PATCH | `/{projectId}/casting/proposals/{proposalId:guid}/members/{agentId}/role` | Admin | Change a member's catalog role and optional display title in a pending draft. | Yes |
| POST | `/{projectId}/casting/proposals/{proposalId:guid}/confirm` | Admin | Confirm reviewed casting. | Yes |
| POST | `/{projectId}/casting/proposals/{proposalId:guid}/reject` | Admin | Reject a proposal. | Yes |
| GET | `/{projectId}/casting/export` | Admin | Export current casting or optional positive `revision`. | Yes |
| POST | `/{projectId}/casting/import` | Admin | Stage a digest-checked transfer; request body limit 1 MiB. | Yes |
| GET | `/{projectId}/agentsuite-exports` | Admin | Export the current or requested positive configuration revision as a validator-checked AgentSuite package; archive limit 5 MiB. | Yes |
| POST | `/{projectId}/agentsuite-imports` | Admin | Validate a native AgentSuite archive and stage its agents as a casting proposal; request body limit 24 MiB. | Yes |
| GET | `/{projectId}/agentsuite-imports/{sourceIdentity}` | Read | Read a retained AgentSuite import record. | Yes |
| GET | `/{projectId}/agentsuite-agents/{effectiveAgentId}/policy` | Read | Read the policy bound to an imported agent. | Yes |
| PUT | `/{projectId}/runs/{runId}/selection` | Selection | Accept an immutable run selection. | Yes |
| GET | `/{projectId}/runs/{runId}/selection` | Selection | Read the accepted selection. | Yes |
| PUT | `/{projectId}/runs/{runId}/interactive-selection` | Selection | Accept a new chat run selection from current server configuration. The Orchestrator calls this route during run creation. When `ProjectsConfig:AdmittedRunModelEgressEnabled` is `true`, the saved selection records exact TCP/443 `ModelEndpoint` destinations from revision-bound direct BYOK selections in `requiredEgress` (root only when `maxChildren` is `0`, or root plus eligible child routes when `maxChildren > 0`), adds `DnsResolver` `KubernetesService` `kube-system/kube-dns` TCP/53 and UDP/53 rules when at least one direct model host is present, and leaves `HostedCopilot` or unbound selections empty. | No |
| GET | `/{projectId}/runs/{runId}/cancellation-selection` | `api.read`, `projects.orchestrator`, unbound project cancellation authority | Read the saved selection after a fresh Contributor, Owner, or tenant-admin check. Used by Orchestrator cancellation, not run admission. | No |

Run selection requires a configured platform runtime-defaults revision. On a
fresh installation, selection returns `409 platform_runtime_unconfigured`
until an operator bootstraps a PlatformAdmin and writes the reviewed defaults.
See [Deploy to Azure](../guide/deploy-to-azure.md#bootstrap-the-first-platformadmin-and-configure-runtime-defaults).

Public Gateway `acceptRunSelection` and `getRunSelection` responses set
`Cache-Control: no-store` and omit BYOK `credentialReference` and
`providerBindingRevision.credentialVersion` from model selections and overrides,
returning `502 Bad Gateway` (`run_selection_owner_contract_invalid`) on
malformed owner payloads. Projects & Config retains the full snapshot for
internal Orchestrator reads.

### Project role assignments

These routes manage who holds the Owner, Contributor, Viewer, and
Orchestrator roles on one project. Gateway operation IDs are
`listProjectRoleAssignments`, `assignProjectRole`, and
`revokeProjectRoleAssignment`. Every response sets `Cache-Control: no-store`.
None of the routes accept idempotency keys. A repeated assign request returns
`409 role_assignment_exists`, and a repeated revoke request returns
`409 revision_conflict`.

**Authorization.** The request token must be unbound: no project, run, or
purpose binding.

- To list, the caller needs the `api.read` scope and either the current
  TenantAdmin role for the tenant or the Owner role on the project.
- To assign or revoke, the caller needs the `api.read` and `projects.admin`
  scopes and the current TenantAdmin role. A project Owner can't change
  roles. The service share-locks the caller's membership and checks the
  exact TenantAdmin assignment and revision in the same serializable
  transaction as the change. Each change writes an `authority_audit` row in
  that transaction.

**List.** `GET /api/v1/projects/{projectId}/role-assignments` accepts no query
parameters and returns `200` with only active assignments:

```json
{
  "projectId": "string",
  "assignments": [
    {
      "assignmentId": "uuid",
      "principalId": "string",
      "role": "owner | contributor | viewer | orchestrator",
      "revision": 1,
      "createdBy": "string",
      "createdAt": "date-time"
    }
  ]
}
```

`principalId` is the member's subject under the caller's issuer.
`createdBy` is the subject of the tenant admin who made the assignment.
Assignments are sorted by role, then by `principalId`.

**Assign.** `POST /api/v1/projects/{projectId}/role-assignments` accepts a
strict JSON body and no query parameters:

```json
{ "principalId": "string", "role": "owner | contributor | viewer | orchestrator" }
```

The principal must have an active membership in the caller's tenant. The
route returns `201` with a `Location` header and this body:

```json
{
  "assignmentId": "uuid",
  "projectId": "string",
  "principalId": "string",
  "role": "orchestrator",
  "state": "active",
  "revision": 1,
  "grantedBy": "string",
  "grantedAt": "date-time",
  "revokedBy": null,
  "revokedAt": null
}
```

**Revoke.** `DELETE /api/v1/projects/{projectId}/role-assignments/{assignmentId}?expectedRevision=N`
requires one unsigned integer `expectedRevision`. It returns `200` with the
same assignment shape, with `state` set to `revoked` and the revision
increased by one. The last active Owner of an active project can't be
revoked. After the project is archived, a tenant admin can revoke its last
Owner.

| Status | Problem code | Meaning |
| --- | --- | --- |
| `400` | `invalid_request`, `invalid_project_role`, `invalid_principal_id`, `invalid_expected_revision` | The query, role, principal ID, or revision isn't valid. |
| `400` | `email_principal_not_supported` | Email is profile data, not a member ID. Sign in and use the member's Broker subject ID. |
| `403` | `forbidden` | The token or current role doesn't allow the operation. |
| `404` | `not_found`, `principal_not_found` | The project, assignment, or tenant member doesn't exist for the caller. |
| `409` | `role_assignment_exists`, `project_archived`, `last_project_owner`, `revision_conflict` | The current state doesn't allow the change. |
| `503` | `role_assignment_unavailable` | The runtime database grants for assign and revoke aren't applied. See [Runtime authority writes](runtime-configuration.md#runtime-authority-writes). |

> [!NOTE]
> The web client's existing `assignProjectRole` and `revokeProjectRoleAssignment`
> calls in `apps/web/src/api/client.ts` send snake_case fields and read a
> `GET /projects/{projectId}/access` route that doesn't exist. The web client
> must use the contract on this page.

<span id="p1-invocation-setup"></span>

### Invocation setup

`POST /api/v1/p1/invocations/{invocationId}/setup` is a REST-only Gateway
route backed by `POST /api/p1/invocations/{invocationId:guid}/setup` in Projects.
It requires the existing unbound bearer with `api.read` and `projects.admin`,
plus exactly one `X-Agentweaver-Tenant` header naming the selected tenant. The
Projects owner resolves the actor, membership, and current TenantAdmin
assignment from that authenticated request. The route
accepts no body or query parameters and returns the immutable Projects setup
receipt with `Cache-Control: no-store`; it accepts no existing project or
resource IDs.
The Gateway operation ID is `createP1InvocationSetup`; `GET` on the same path
is `readP1InvocationSetup`. Both are available through CLI API invocation
although neither is exposed through MCP.

The Projects runtime principal can execute only the dedicated issue/read
functions for this operation. The issue function creates the project, initial
configuration, Owner and Orchestrator assignments, audit events, and setup
receipt atomically in the Projects database. Same-invocation retries recheck
current authority and the exact readback. This receipt is not authorization or
proof for run, Environment, Sandbox, or runtime creation.

`GET /api/v1/p1/invocations/{invocationId}/setup` forwards to the same Projects
path with `GET`. It requires the same unbound scopes, current TenantAdmin,
selected tenant, and empty body/query, and returns only the current validated
receipt with `Cache-Control: no-store`. It exclusively calls the existing
read function: an unknown or foreign locator returns `403`, stale setup state
returns `409`, and no read can create projects, assignments, audits, or setup
rows. It is REST-only, excluded from MCP, and bounded to 16 KiB like issuance.
It proves current state at the owner read, not a cross-service revocation lock
or Core invocation provenance.

| Status | Problem code | Meaning |
| --- | --- | --- |
| `400` | `invalid_project_setup_request` | The invocation ID, tenant header, body, or query is invalid. |
| `403` | `forbidden` | The bearer lacks the required scope/current TenantAdmin authority, the selected tenant does not match, or the read locator is unknown or belongs to another actor/tenant. |
| `409` | `project_setup_invocation_conflict`, `project_setup_receipt_stale` | The invocation conflicts with an existing receipt or its current readback is stale. |

<span id="p1-setup-authority-audit"></span>

### Setup authority audit

`GET /api/project-setup-invocations/{invocationId:guid}/authority-audit` is
also available through the Gateway at
`GET /api/v1/project-setup-invocations/{invocationId}/authority-audit`. It
returns only authority-audit events linked to that invocation in the caller's
selected tenant. Invocation fixture role events are linked by the exact project name
`p1-<invocation-id>`.

The caller needs an unbound token with `api.read` and must be a current
TenantAdmin or a current Owner of every project represented in the result.
An Owner is denied if the invocation has no linked events or includes a
project they do not own. The route accepts no query parameters and returns
`Cache-Control: no-store`. It is a REST operation, not an MCP tool.

The response contains at most 32 records. `complete` is true only when the
full result fits in that bound; otherwise `complete` is false and `truncated`
is true. An incomplete response is not evidence that unreturned events do not
exist. Records include event and assignment IDs, event type, resource, role,
revision, actor, and timestamp. They never include access tokens or secrets.

```json
{
  "invocationId": "uuid",
  "complete": true,
  "truncated": false,
  "records": [
    {
      "eventId": "uuid",
      "eventType": "role_assigned",
      "assignmentId": "uuid",
      "resourceType": "project",
      "resourceId": "project-id",
      "role": "owner",
      "revision": 1,
      "actor": "subject-id",
      "createdAt": "date-time"
    }
  ]
}
```

### Catalog and platform routes

| Method | Native full path | Auth | Purpose | Gateway full path |
| --- | --- | --- | --- | --- |
| GET | `/api/authorization/context` | Bearer; `api.read`, non-purpose token | Read current authority. | `/api/v1/authorization/context` |
| GET | `/api/authorization/target-context` | Bearer; `api.read`, unbound current PlatformAdmin | Read the Projects database namespace ID and current effective authority. | `/api/v1/authorization/target-context` |
| GET | `/api/casting/templates` | Bearer | Read built-in casting templates. | `/api/v1/casting/templates` |
| GET | `/api/catalog/roles` | Bearer | Read built-in roles. | `/api/v1/catalog/roles` |
| GET | `/api/blueprints` | Bearer; any signed-in caller | List built-in blueprints with their availability. | No |
| POST | `/api/blueprints/validate` | Bearer; any signed-in caller | Check a blueprint without changing state. | No |
| GET | `/api/platform/runtime-defaults/` | `api.read`, `projects.admin`, unbound PlatformAdmin | Read platform runtime defaults. | `/api/v1/platform/runtime-defaults` |
| PUT | `/api/platform/runtime-defaults/` | Same PlatformAdmin authority | Append runtime defaults. | `/api/v1/platform/runtime-defaults` |
| GET | `/api/platform/components` | `api.read`, unbound, current TenantAdmin for the caller's tenant or PlatformAdmin | Read active platform components and readiness for every area. See [Platform components](../guide/platform-components.md). | `/api/v1/platform/components` |
| GET | `/api/policies/platform/` | `api.read`, active membership, unbound PlatformAdmin | Read the hash-verified current canonical ACS Policy artifact. Does not require `projects.admin`. | `/api/v1/policies/platform` |
| GET | `/api/policies/platform/revisions?pageSize={n}&cursor={token}` | `api.read`, active membership, unbound PlatformAdmin | Read bounded, newest-first metadata. `pageSize` defaults to 20 and ranges from 1 to 100. Each page rechecks authority. | `/api/v1/policies/platform/revisions` |
| GET | `/api/policies/platform/revisions/{revision}` | `api.read`, active membership, unbound PlatformAdmin | Read the exact revision's complete artifact and original creation time after a hash check. `revision` must be a canonical positive decimal Int64. | `/api/v1/policies/platform/revisions/{revision}` |
| GET | `/api/policies/platform/decisions?resourceType={type}&resourceId={id}&pageSize={n}&beforeSequence={seq}&requestId={uuid}&preparationId={uuid}` | `api.read`, active membership, unbound PlatformAdmin | List newest-first redacted governance decision records for one Platform resource stream, optionally filtered by `requestId` and `preparationId`. Page reads validate integrity only within the returned page. | `/api/v1/policies/platform/decisions` |
| GET | `/api/policies/projects?pageSize={n}&cursor={token}` | `api.read`, active membership, unbound; current TenantAdmin or project Owner, Contributor, or Viewer | List metadata for visible projects with stored Policy heads. `pageSize` defaults to 20 and ranges from 1 to 100. | `/api/v1/policies/projects` |
| GET | `/api/policies/projects/{projectId}` | `api.read`, active membership, current TenantAdmin or project Owner, Contributor, or Viewer; unbound or bound to this project | Read the current hash-verified Project Policy artifact. Returns `404` when no head exists. | `/api/v1/policies/projects/{projectId}` |
| GET | `/api/policies/projects/{projectId}/revisions?pageSize={n}&cursor={token}` | Same Project Policy read authority | Read newest-first revision metadata. An authorized project with no head returns an empty page. | `/api/v1/policies/projects/{projectId}/revisions` |
| GET | `/api/policies/projects/{projectId}/revisions/{revision}` | Same Project Policy read authority | Read the exact revision's complete artifact after a hash check. `revision` must be a canonical positive decimal Int64. | `/api/v1/policies/projects/{projectId}/revisions/{revision}` |
| GET | `/api/policies/projects/{projectId}/decisions?resourceType={type}&resourceId={id}&pageSize={n}&beforeSequence={seq}` | Same Project Policy read authority | List newest-first redacted governance decision records for one Project resource stream. Page reads validate integrity only within the returned page. | `/api/v1/policies/projects/{projectId}/decisions` |
| POST | `/api/policies/projects/{projectId}/validate` | `api.read`, `projects.admin`, active membership, unbound; current TenantAdmin or project Owner with `WriteProjects` | Validate a Project artifact without reading or changing Policy state. | `/api/v1/policies/projects/{projectId}/validate` |
| PUT | `/api/policies/projects/{projectId}` | `api.read`, `projects.admin`, active membership, unbound; current TenantAdmin or project Owner with `WriteProjects` | Create Skills-only revision 1 on a headless Project by consuming its pinned baseline (`expectedRevision: null`). Off by default: new writes return `503` unless `NativeAcsPolicy:ProjectHeadWritesEnabled` is true. Exact retries return the saved write receipt after current authority checks. | `/api/v1/policies/projects/{projectId}` |
| POST | `/api/policies/projects/{projectId}/baseline-approvals` | `api.read`, `projects.admin`, active membership, unbound `aw_actor_class = "human"`, current TenantAdmin or project Owner with `WriteProjects` | Record a hash-verified, installation-bound starting Project Policy approval on a headless Project. | `/api/v1/policies/projects/{projectId}/baseline-approvals` |
| POST | `/api/policies/projects/{projectId}/baseline-approvals/{baselineId}/revoke` | Same human Project Policy author authority | Revoke an `Approved` or `Pinned` Project Policy baseline before consumption. | `/api/v1/policies/projects/{projectId}/baseline-approvals/{baselineId}/revoke` |
| POST | `/api/policies/platform/validate` | `api.read`, active membership, unbound PlatformAdmin | Validate a complete artifact without changing policy state. | `/api/v1/policies/platform/validate` |
| POST | `/api/policies/platform/preflight` | `api.read`, active membership, unbound PlatformAdmin | Verify that the current hash-verified Platform Policy head matches an integrity-checked, stream-linked `platform.policy.commit.v1` governance decision for the requested policy ID, revision, content SHA-256, and `sourceEpoch`, and that the requested TCP/443 model hosts are within the approved `Allowlist` policy candidate. Returns `verifiedModelHosts` without dumping the full policy ceiling. | `/api/v1/policies/platform/preflight` |
| PUT | `/api/policies/platform/` | `api.read`, `projects.admin`, active membership, unbound PlatformAdmin with `WritePlatformRuntimeDefaults` | Publish `PlatformNativeAcsPolicyWriteRequest` in Gateway OpenAPI (preserving strict `NativeAcsPolicyWriteRequest` for Project Policy writes). Store an immutable pending preparation at its expected revision, or select a saved `preparationId` to commit a prepared Platform Policy or replay a committed write. Optional `providerHostRequest` binds the preparation to one delivered provider host request, requires an existing Platform Policy network baseline, checks its current provider revision and preserved Policy rules, and rejects stale or mismatched requests. Caller-supplied target lists or proofs are rejected. A retry of a committed write returns its write receipt. New writes return `503` unless `NativeAcsPolicy:HeadWritesEnabled` is true, and continuation commits with `preparationId` also require `NativeAcsPolicy:GuardedPlatformCommitEnabled` to be true. Both retry paths recheck current authority; non-provider preparation retries also check the expected head, whereas exact `providerHostRequest` retries return the saved receipt after checking current authority and the operation digest even if the Policy head or provider revision changed. Continuation commits run atomically through `projects_config.commit_guarded_platform_policy` against the enrolled target registry and complete Environment proof receipts, recording an `Approved` governance decision and retiring active claims. Authorized provider and queue reads project exact `requestId` and `approvalStatus` (`pending`, `accepted`, or `unavailable`) from saved preparations and matching committed Policy revisions, keeping recorded delivery failures separate and hiding Platform `preparationId` and `policyRevision` from Project reads. A preparation does not activate a Policy revision. | `/api/v1/policies/platform` |
| POST | `/internal/projects/{projectId}/runs/{runId}/broker-run-binding` | Trusted Broker TLS and current Projects proof checks | Validate a Broker run-binding request. Registered only when enabled. | No |

The Policy API uses the existing head for each scope and keeps its Policy ID.
The Platform head read accepts no query, body, content type, or transfer
encoding. It reads one PostgreSQL snapshot, checks the complete artifact hash,
and rechecks current PlatformAdmin authority before returning. It returns
`400 native_acs_policy_query_not_supported` for a query and
`400 native_acs_policy_read_request_invalid` for a body or content header,
`404 native_acs_policy_not_found` for a missing head,
`500 native_acs_policy_corrupt` for inconsistent stored data, and
`503 native_acs_policy_source_unavailable` when the source or authority
database is unavailable. The response has `Cache-Control: no-store`.
Project listing returns only existing heads visible to the caller; it does not
include Platform Policy or an inherited view. Its protected cursor is bound to
the caller's current read grants. A grant change invalidates the cursor, and
the caller must restart the list. The cursor does not pin a cross-page
snapshot or expose Project IDs as clear text. Project validation accepts the
same native profiles with Platform network data omitted. History returns revision, stored hash, and creation time without
loading artifact files. Exact-revision reads return all retained bytes only
after a hash check. The API does not activate ACS or change the v4 Policy
path. See the
[native ACS contract](./contracts.md#native-acs-artifact-and-evaluation-contract)
for request limits, validation outcomes, and write behavior.

### Casting through the Gateway

Casting routes use Projects & Config as the only configuration authority. The
owner enforces `ReadProjects` for proposal reads and `WriteProjects` for
mutations **and export**. Writes and export require `api.read`, `projects.admin`,
and current TenantAdmin or project Owner authority. Catalog reads require
authentication. No new roles or idempotency headers are introduced.

| Method | Gateway path | Authorization | Result |
| --- | --- | --- | --- |
| POST | `/api/v1/projects/{projectId}/casting/proposals/formulate` | Run-bound bearer and separate project-writer bearer | Pending proposal with completed Formulate status. |
| POST | `/api/v1/projects/{projectId}/casting/proposals/analyze` | Run-bound bearer and separate project-writer bearer | Pending proposal with completed Analyze status. |

Formulate and Analyze are strict Gateway operations with separate request
shapes: Formulate requires a goal, while Analyze has no goal and uses
read-only repository signals. Both requests include the expected configuration
revision, accepted run and root session, idempotency key, canonical prompt,
team size, intent, preferred role IDs, and optional universe. They return a
pending `ProjectCastingProposal` with its generation mode and completed status.
The generated team remains reviewable; neither operation updates live
configuration.

These operations require two bearer credentials. Send the exact run-bound
bearer in `Authorization` and the unbound project-writer bearer in
`X-Agentweaver-Project-Authorization`. Gateway checks that both resolve to the
same issuer, actor, and tenant, that the run bearer matches the request's
project and run, and that the project bearer has current write authority. Only
the run bearer is sent to Orchestrator. Confirm or reject the returned proposal
with its current `expectedDraftRevision`; confirmation also rechecks the base
configuration revision.

These operations are browser-only and are excluded from MCP discovery. The
separate project-writer bearer is never exposed as an MCP tool argument.

When a native casting request completes, its generation result can include
`nativeCompletion`. This receipt binds the request to its runtime registration,
accepted selection, execution fence, native turn, and typed material
acknowledgments. An exact retry after verified Host replacement can also
include `nativeReplay`; it identifies the previous and current registrations
and proves that the retry produced no new native event. These fields do not
replace the public turn-text read route below. SDK cache contents remain
private.

Create requests carry `expectedConfigurationRevision` and either `draft`,
`templateId`, or `roleIds`. Scenario and manual requests may also include
`universe`, one of the names returned by the project-scoped universe route;
`null` selects **Random (any universe)**. Patch carries `expectedDraftRevision` and `draft`.
Confirm and reject carry `expectedDraftRevision`. Confirmation also checks the
proposal's base configuration revision. A stale revision returns `409`; rejection
does not change configuration. A selected universe stays in the proposal draft
and is saved with project configuration only after confirmation. Import accepts `expectedConfigurationRevision`
and `transfer` and creates a pending proposal, not an applied configuration.
Gateway and owner import request bodies are limited to 1,048,576 bytes.
Unsupported transfer versions or incompatible teams return `422`.

See [casting contracts](./contracts.md#casting-proposals-and-transfers) for
response fields and [Use the Gateway](../guide/gateway.md#review-project-casting)
for the review sequence.

### Skills

Native prefix: `/api/projects/{projectId}/skills`.
Gateway prefix: `/api/v1/projects/{projectId}/skills`.

| Method | Native suffix | Auth | Purpose | Gateway |
| --- | --- | --- | --- | --- |
| GET | `/` | Admin; archived projects allowed | Read revision inventory with `cursor` and `pageSize`. | Yes, empty suffix |
| POST | `/import` | Admin | Import validated content with idempotency and digest checks. | Yes |
| PUT | `/{skillId}/assignment` | Admin | Save pinned skill assignment at the expected configuration revision. | Yes |
| GET | `/{skillId}/revisions/{revision:long}/trust` | Admin; archived projects allowed | Read the current trust projection for that exact revision. | Yes |
| POST | `/{skillId}/revisions/{revision:long}/revoke` | Admin | Revoke an imported revision. | Yes |

| Method | Native full path | Auth | Purpose | Gateway full path |
| --- | --- | --- | --- | --- |
| POST | `/api/skills/preview` | `api.read`; unbound request | Validate local skill files without saving. | `/api/v1/skills/preview` |
| POST | `/api/skills/package` | `api.read`; unbound request | Group uploaded files, a ZIP archive, or draft fields into skill candidates without saving. | `/api/v1/skills/package` |
| GET | `/api/projects/{projectId}/runs/{runId}/agents/{agentId}/skills` | Selection; exact agent and accepted pins | Read effective run skills. | No |
| GET | `/api/projects/{projectId}/runs/{runId}/agents/{agentId}/skills/refresh-inputs` | `api.read`, `projects.admin`, `aw_actor_class = "human"`; unbound request | Read current Policy pins and ordered Skill assignments with refresh eligibility for an accepted run and agent. | `/api/v1/projects/{projectId}/runs/{runId}/agents/{agentId}/skills/refresh-inputs` |
| POST | `/api/projects/{projectId}/runs/{runId}/agents/{agentId}/skills/refresh` | `api.read`, `projects.admin`, `aw_actor_class = "human"`; unbound request | Refresh trust evidence and admission for one post-cutover accepted-run Skill revision under current Policy pins. | `/api/v1/projects/{projectId}/runs/{runId}/agents/{agentId}/skills/refresh` |

Projects & Config creates scan reports locally. It requires a current passing
scan before it returns project Skill previews or package results, imports
content, enables an imported assignment, accepts a run selection that uses an
imported Skill, or returns Skill bytes to an agent. A non-passing scan returns
`422 skill_scan_blocked`. Missing, stale, malformed, or evaluator-error reports
return `503 skill_scan_unavailable`. Caller-supplied reports and source labels
do not grant admission.

### Marketplace sources

Native prefix: `/api/projects/{projectId}/skill-marketplaces/sources`.
Gateway prefix: `/api/v1/projects/{projectId}/skill-marketplaces/sources`.

List, browse, and preview use Read authority. Create, update, remove, and import
use Admin authority. Upstream content reads recheck current authority.

| Method | Native suffix | Purpose | Gateway |
| --- | --- | --- | --- |
| GET | `/` | List project sources. | Yes, empty suffix |
| POST | `/` | Create a public source. | Yes, empty suffix |
| PUT | `/{sourceId}` | Append a source revision. | Yes |
| DELETE | `/{sourceId}` | Tombstone using `expectedRevision`. | Yes |
| GET | `/{sourceId}/browse` | Browse `expectedSourceRevision`, optional `query`, `page`, and `pageSize`. | Yes |
| POST | `/{sourceId}/preview` | Validate selected content at a resolved commit. | Yes |
| POST | `/{sourceId}/import` | Import selected content with digest and idempotency checks. | Yes |

`GET /api/projects/{projectId}/skill-marketplaces/definitions` uses Read
authority and lists the suggested marketplaces. The Gateway path is
`/api/v1/projects/{projectId}/skill-marketplaces/definitions`.

See [Projects & Config](../architecture/projects-config.md) and
[Skill marketplace sources](../architecture/skill-marketplace.md).

Marketplace preview and trust routes are read-only. A Marketplace preview
returns `Unknown` because no admission evidence exists until import. A stored
revision returns its exact revision, content digest, evidence age, current
admission state, revocation, and a stable error code or message. `builtInExempt`
means `Built-in — exempt`; it is not a heuristic score or verification tier.
These projections do not create evidence records, change project access, or
replace admission.

## Orchestrator

### Caller notifications

Native owner prefix: `/api/notifications`. Gateway prefix:
`/api/v1/notifications`. These routes require an unbound token with current
Projects read authority; tokens with `project_id` or `run_id` claims return
`403 caller_binding_mismatch`. See [Notifications](../guide/notifications.md).

| Method | Suffix | Purpose | Gateway |
| --- | --- | --- | --- |
| GET | `?cursor=&pageSize=&projectId=&includeDismissed=` | Read newest-first pending gates, a total count and an opaque cursor. | Yes |
| POST | `/{notificationId}/dismiss` | Dismiss for the caller without resolving the gate. Bodyless and idempotent. | Yes |

Responses are `no-store`. Token bindings do not narrow this caller-wide
endpoint; use `projectId`. The default
excludes caller dismissals; shared Flow reads use `includeDismissed=true`.
Unknown or repeated query parameters return `400 query_invalid`.

Source: `services/orchestrator/Agentweaver.Orchestrator/`.

### Runs

Native prefix: `/api/projects/{projectId}/runs`.
Gateway prefix: `/api/v1/projects/{projectId}/runs`.

These routes start a new chat run, deliver its first message, and cancel it.
Create and start require the project Orchestrator role (`acceptRunSelection`).
Owner or Contributor alone receives `403` when creating a chat.
A tenant admin grants the caller the project
Orchestrator role through
`/api/v1/projects/{projectId}/role-assignments`.

| Method | Suffix | Token | Purpose | Gateway |
| --- | --- | --- | --- | --- |
| POST | `/` | Not bound to a run | Save the first message, mint `runId` and `rootSessionId`, and accept the run selection. Returns `201` with `awaiting_binding`. | Yes |
| POST | `/{runId}/start` | Bound to the run | Accept the root session and deliver the saved first message once. Returns `200` with `started` and the current `runtimeStartup` summary when startup is enabled. | Yes |
| POST | `/{runId}/cancel` | Not bound to a run | Cancel any run as a current project Contributor, Owner, or tenant admin. Viewer receives `403`. Returns `200`, including terminal no-ops; cleanup queue saturation can return `503 runtime_start_queue_full` after cancellation is saved. | Yes |
| POST | `/{runId}/messages` | Bound to the run | Send user text to the coordinator or an explicitly selected active session. Returns an Events admission receipt. | Yes |

Create, cancel, and run messages require exactly one `Idempotency-Key` header.
A retry with the same key and body returns the original result. A retry with
the same key and a different body returns `409 idempotency_conflict`. Start
takes no body and no key; a repeated start returns the same result without
sending the first message again. Cancel on a finished run returns `200` with
`alreadyTerminal: true` and does not change state. Cancellation receipts are
scoped to each caller. Cancellation is saved before the service queues runtime
cleanup. If that queue is full, the service returns `503 runtime_start_queue_full`
and keeps the cancellation. Retry with the same key and body to queue cleanup.
Start has a 30-second deadline covering its request lock and downstream calls;
a timeout returns `504 run_start_timeout`. Start after cancellation returns
`409 run_terminal`.

Runtime startup continues in the background after root admission. Its summary
reports `pending`, `ready`, or `blocked`; `pending` does not mean AgentHost is
ready. Session status can also report `cleanup_pending` or `cleanup_complete`
after cancellation. A retry with fresh run authority can resume pending startup
without sending the first message again.
When a start replay or status read checks a `ready` result, Orchestrator reads
the current Environment placement and relays the authenticated Host
`GET /runtime/v1/readiness` read through Environment's private Pod-pinned
readiness route. An unavailable or not-ready Host keeps the result `pending`;
stale Host or placement evidence makes it `blocked`. This read does not
activate the Host or provision a Sandbox.

The create request body has `firstMessage` (1–32,768 UTF-8 bytes),
`expectedProjectConfigRevision`, and optional `title`, `workflowId` and
`p1SetupInvocationId`. The latter is only an existing Projects setup receipt
locator, not a caller-supplied receipt, hash, run ID or Core invocation ID. The
Gateway accepts create bodies up to 256 KiB. Responses never include the first
message.

When an invocation locator is present, Core saves the locator with the pending
request. Create does not read the public Projects receipt. Projects selection
is created after the request commits; selection failure leaves a resumable
request, not an accepted invocation.

At bound start, Core checks current Projects selection and authority and calls
the narrow internal Projects verifier with the exact run-bound bearer. The
verifier requires current TenantAdmin authority for the receipt's setup actor.
Core then locks the saved request and, in one transaction, saves the full
verified receipt and its versioned deterministic hash, accepts the root,
creates the initial decision, and writes the immutable invocation binding.
Events registration and first-message delivery remain outside that transaction
and are retryable. If verification fails before the first root is accepted, the
request stays pending and that attempt creates no root, decision, binding or
first-message delivery. A later delivery retry reuses any root and binding
already committed. If the journey cannot continue, cancel the owned run through
the existing cleanup path.
Projects locks do not span the Core commit: revocation after the remote check
can race with that commit. There is no distributed-lock or current-at-commit
revocation guarantee.

<span id="current-p1-invocation-binding"></span>

### Current invocation binding

Native internal path:
`GET /internal/projects/{projectId}/runs/{runId}/p1-invocation-binding`.
There is no public Gateway or MCP route for this owner-to-owner read.
The caller must be the accepted actor with an exact run-bound token and current
`api.read` and `projects.orchestrator` authority. The request accepts no query
or body and returns `Cache-Control: no-store`.

The version 1 `P1InvocationBinding` response contains `contractVersion`,
`coreInvocationId`, `setupInvocationId`, `setupReceiptHash`, `tenantId`,
`projectId`, `runId`, `rootSessionId`, `actorIssuer`, `actorSubject`,
`membershipId`, `membershipRevision`, `acceptedSelectionHash`,
`executionFence`, `rootStateVersion`, and `acceptedAt`. IDs and acceptance
evidence come from Core's immutable binding, not caller JSON. The receipt hash
uses SHA-256 over UTF-8 bytes of the versioned prefix
`agentweaver.p1.setup-receipt.v1\n` and the complete typed receipt serialized
with camel-case property names, including nullable Owner fields. The saved
provenance records hash version 1.

The read joins the actual accepted run and active root session, compares the
current execution fence and selection hash, and checks fresh Projects
selection and actor authority. A missing binding returns `404`; stale evidence
returns `409`. Historical acceptance is not current authority, and an existing
root without a binding cannot be enrolled afterward. Environment's separate
[invocation-bound creation path](../architecture/environment-sandbox.md#p1-invocation-bound-creation)
consumes this read before its own creation effects and retains operation/result
links in Environment owner transactions. The Core response alone is not a
provider-resource receipt or a Host/native observation join.
The separate [Environment creation-evidence contract](./p1-creation-evidence.md) documents
Environment's authenticated retained-record read and Host's invocation-specific
`GET /runtime/v1/readiness/p1-evidence` consumer.

### Run messages

Native path: `POST /api/projects/{projectId}/runs/{runId}/messages`.
Gateway path: `POST /api/v1/projects/{projectId}/runs/{runId}/messages`.

The request body has `text` (1–32,768 UTF-8 bytes) and optional
`targetSessionId`. With no target, the message goes to the run's coordinator
session. An explicit target must be an active session in the same run. The
Gateway accepts bodies up to 256 KiB.

The caller needs `api.read`, `projects.orchestrator`, an owner-audience token
bound to the exact project and run, and fresh Projects authority for the
accepted run selection. The issuer and subject in the receipt come from that
authenticated token; caller-supplied sender identities are rejected. An
unbound token or a token bound to another project or run receives `403`.

The `200` receipt includes the Orchestrator message ID, the Events journal
message and thread IDs, thread sequence, target session, and authenticated
sender identity. A retry with the same key and body returns the same receipt
without adding a second journal message. Reusing a key with different text
returns `409 idempotency_conflict`. The key reserved for first-message
delivery (`{runId}:first`) cannot be used for a follow-up message.

### Run list

Native path: `/api/projects/{projectId}/runs`.
Gateway path: `/api/v1/projects/{projectId}/runs`.

| Method | Query | Auth | Purpose | Gateway |
| --- | --- | --- | --- | --- |
| GET | `state`, `startedBy`, `cursor`, `pageSize` | Read | List accepted runs, newest first. | Yes, `listProjectRuns` |

The caller needs the `api.read` scope and project or tenant read permission.
A run-bound token sees only its own run. `pageSize` defaults to 25 and accepts
1–100. `state` takes a comma-separated list of `idle`, `active`, `blocked`,
`completed`, `failed`, `indeterminate`, and `cancelled`, or the `open` and
`terminal` aliases. `startedBy=me` filters to runs accepted by the caller's exact
issuer and subject. The Sessions page uses this filter. Unknown or repeated query parameters return
`400 query_invalid`. A bad filter, cursor, or page size returns
`400 run_state_filter_invalid`, `run_started_by_filter_invalid`, `cursor_invalid`,
or `page_size_invalid`. Pass `nextCursor` back with the same filters and page size;
the cursor is also bound to the caller identity when `startedBy=me` is set.
Each item includes the selected `workflowId` and `needsInputCount`, the count of
durable pending decision gates. Saved run requests supply `title` and `goal`;
they can be `null` for older or non-interactive runs without a saved request.

### Project run session history

| Method | Native path | Auth | Purpose | Gateway path |
| --- | --- | --- | --- | --- |
| GET | `/api/projects/{projectId}/runs/{runId}/history/sessions` | Read | Read a run's session tree. | `/api/v1/projects/{projectId}/runs/{runId}/history/sessions` |

This read uses fresh project authority, so an authorized project reader does
not need to be the actor who accepted the run. A run-bound token remains limited
to its bound run. The Gateway route returns `Cache-Control: no-store`.

### Run egress

| Method | Native path | Auth | Purpose | Gateway path |
| --- | --- | --- | --- | --- |
| GET | `/api/runs/{runId}/egress` (Orchestrator); `/api/projects/{projectId}/runs/{runId}/egress` (Environment) | Read (`api.read` + project/tenant `ReadProjects`, or unbound `api.read` + `projects.admin` + `Platform/default` `ReadPlatformRuntimeDefaults`) | Read stored attributed outbound traffic for one visible run. | `/api/v1/runs/{runId}/egress` (`readRunEgress`) |

Accepts `limit` (1–100, default 50) and `cursor` (max 2048 characters).
Orchestrator resolves the run in the selected tenant across visible projects
and returns `404 run_not_found` for zero or multiple visible matches, ignoring
hidden duplicates. Environment revalidates current authority with Projects &
Config before reading attributed rows. Responses set `Cache-Control: no-store`,
`coverage: "Unavailable"`, `delayedUntil: null`, and items ordered by
`first_seen DESC, flow_id DESC` without raw labels, fingerprints, or
unattributed rows. Invalid queries or cursors return `400`; missing or invalid
tokens return `401`; scope or binding denials return `403`; dependency failures
return `503`. See [Read stored run egress](../architecture/environment-egress.md#read-stored-run-egress).

### Project issue and pull request lists

These reads return Agentweaver's stored data. They make no source control
provider call at read time, so they don't need a provider credential.

| Path | Query | Gateway |
| --- | --- | --- |
| `GET /api/projects/{projectId}/source-control/issues` | `state`, `cursor`, `pageSize` | Yes, `listProjectIssues` |
| `GET /api/projects/{projectId}/source-control/pull-requests` | `state`, `cursor`, `pageSize` | Yes, `listProjectPullRequests` |

The Gateway path adds `/v1` after `/api`. Both routes need the `api.read`
scope, return `Cache-Control: no-store`, and recheck Projects read permission
after the read. If permission is lost during the read, the route returns
`403` with no items. `pageSize` defaults to 25 and accepts 1–100. Unknown or
repeated query parameters return `400 query_invalid`. A bad cursor or page
size returns `400 cursor_invalid` or `page_size_invalid`. Pass `nextCursor`
back with the same filter and page size.

**Issue list.** Returns repository issues that
[periodic issue sync](#periodic-issue-sync) linked to backlog tasks, ordered by
issue number, newest first. The caller needs current project or tenant
`readProjects` permission. Run-bound tokens are rejected. `state` is `open`
(default), `closed`, or `all`; another value returns
`400 issue_state_filter_invalid`. Archived tasks and tasks without an issue
link aren't listed, and a project without an issue sync configuration returns
an empty page. Each item has the task ID and backlog state, provider,
repository, issue number, stored title, stored state, and task timestamps.
The backlog doesn't store an issue URL or author, so items don't include them.

**Pull request list.** Returns pull requests that the project's runs created
or reused, as Source Control recorded them, ordered by `recordedAt`, newest
first. The caller needs the same permission as the run list. A run-bound token
sees only its own run's records. `state` is `open` (default), `closed`,
`merged`, or `all`; another value returns
`400 pull_request_state_filter_invalid`. Each item has the provider,
repository, number, title, URL, state, head and base branch and commit, and
its provenance: `runId`, `disposition` (`created` or `reused`), `recordedAt`,
and `updatedAt`. Title and state are the values from the last time a run
recorded the pull request, not live provider values.

The pull request list isn't a complete pull request history. Recording starts
when Orchestrator migration `032_source_control_pull_request_records.sql` is
applied. `coverage.recordedSince` reports that time, and
`coverage.includesEarlierPullRequests` is always `false`. Older pull requests
aren't recorded. Until migration 032 is applied, the route returns
`503 pull_request_records_unavailable`, not an empty list. An empty list would
wrongly tell a client that the project has no pull requests; the 503 says the
records don't exist yet. Migration 032 is
code-only: startup, the default migrator, and the PostgreSQL initializer don't apply it.

These routes are the data source for the Priority issue and pull request
pickers. When pull request recording has not started, the picker explains that
records are unavailable rather than treating the response as an empty list.

### Project metrics and usage

Use these read-only routes for one project's dashboard:

| Gateway path (GET) | Owner path | Operation ID |
| --- | --- | --- |
| `/api/v1/projects/{projectId}/metrics?from=&to=&bucket=day` | Orchestrator `/api/projects/{projectId}/metrics` | `readProjectMetrics` |
| `/api/v1/projects/{projectId}/usage?from=&to=` | Events & Sessions `/api/projects/{projectId}/usage` | `readProjectUsage` |

Both owners require `api.read`, their own audience and the Projects audience,
and a fresh Projects authorization context. The caller needs project
`readProjects` or `readRunSelection`, or tenant `readProjects`. Unbound and
project-bound callers can read the project. A run-bound caller sees only its
own run. Both responses use `Cache-Control: no-store`.

`from` is inclusive and `to` is exclusive. Supply ISO dates (`2026-10-01`)
or timestamps with an explicit offset (`2026-10-01T00:00:00Z`). Dates start
at UTC midnight. When `to` is omitted, it defaults to the current UTC time.
When `from` is omitted, it defaults to 30 days before `to`. An interval can
span at most 92 days. Equal bounds are valid and return no interval activity.
Only metrics accepts `bucket`; its only value is `day`. Unknown or repeated
query parameters, invalid dates, reversed bounds, and unsupported buckets
return a `400` problem response with `title` and `code` set to `query_invalid`.
The response does not include exception text. A default start date earlier
than the supported date range is also invalid.

Metrics returns `projectId`, normalized `from` and `to`, the counts below,
and `series`. Current state and lifetime counts are not limited by the date
range. They still respect tenant, project, and run-bound scope.

| Field | v1 definition | 0.x dashboard mapping |
| --- | --- | --- |
| `activeRuns` | Runs whose derived state is `active`, including presenting root turns. | Active runs tile; does not include the separate active-agent count. |
| `blockedRuns` | Runs whose derived state is `blocked`. | Additional state detail, not a summary tile in 0.x. |
| `runsInRange` | Runs with `created_at` in `[from,to)`. | Runs this week when callers select that week; Created total for the selected range. |
| `runsTotal` | All accepted runs in the authorized scope. | Total run count. |
| `sessionHistoryRecordsTotal` | The all-date count of records currently returned by each selected accepted run's root-scoped session-history tree. Archived records retained in the tree count; detached subtrees leave their former root projection. `null` means at least one selected accepted run has no root or an empty tree; an authorized scope with no accepted runs returns `0`. | A session-history summary, not a run count or literal 0.x handoff total. |
| `completedRuns` | Terminal runs (`completed`, `failed`, `cancelled`, `indeterminate`) with `completed_at` in `[from,to)`. | Completed total and Done series; not the 0.x completed-task count. |
| `succeededRuns` | Runs in `completedRuns` whose derived state is `completed`. | Numerator for run success; not the 0.x agent-dependency success measure. |
| `series[].date` | UTC calendar date, ascending, for each day intersecting the interval. | Runs over time and daily activity. |
| `series[].created` | Runs created within the interval on that UTC day. | Created series. |
| `series[].completed` | Terminal runs completed within the interval on that UTC day. | Done series. |

Days with no activity have zero counts. An equal-bound interval has an empty
series. A run created before the interval can contribute to its completion
count. Terminal rows without `completed_at` do not contribute to completion
metrics.

`sessionHistoryRecordsTotal` ignores the selected date range. It counts only
records in accepted project-run trees under the current tenant, project, and
optional exact run-bound authority; unrelated coordination rows and private
Chief of Staff conversations are excluded. The count shares the metrics
owner's single database snapshot and is `null`, not a partial total, when any
selected accepted run's native history tree is unavailable.

These definitions map to the 0.x dashboard controls. The current implementation uses
persisted owner data, not Application Insights, and cannot reproduce historic
0.x telemetry. Run success is `succeededRuns / completedRuns`; display it as
unknown when the denominator is zero. 0.x used per-agent dependency success,
so the two percentages are not equivalent.

Usage returns `projectId`, normalized `from` and `to`, `usageByModel`, and
`usageByAgent`. Each array item has `id` (persisted `model_id` or `agent_id`),
`requestCount`, `inputTokens`, `outputTokens`, `cachedTokens`,
`cacheWriteTokens`, `reasoningTokens`, `avgDurationMs`, `runs`, `cost`, and
`unpricedRequestCount`. Empty intervals or projects have empty usage arrays.
`runs` counts distinct `run_id` values represented in that group and interval.
These groups replace the model metrics and usage portion of the agent
leaderboard, not agent-role or agent-success telemetry.

Token and request counts are sums of recorded measurements. `avgDurationMs`
is the arithmetic mean of ledger-event durations, not a request-weighted mean.
If any included row lacks a measurement, that aggregate is `null`, not zero.
TTFT is not returned because the ledger does not record it.

`cost[]` keeps a separate subtotal for each `(priceUnit, disposition)` pair.
Disposition is `estimate`, `reconciled`, or `unpriced`. Never sum across
units. An unpriced amount remains `null`, including a missing unit.
`unpricedRequestCount` sums request counts on unpriced rows; it is `null`
when any such row has an unknown request count, and zero when no rows are
unpriced. Reads do not price, reprice, reserve, or change budgets.

Cross-project overview is out of scope. The Gateway proxies each owner; it
does not combine metrics and usage into one response. Clients that need
aligned intervals should pass the same explicit bounds to both routes.

### Azure Retail model price search

| Method and Gateway path | Owner path | Operation ID |
| --- | --- | --- |
| `GET /api/v1/projects/{projectId}/model-pricing/azure-retail?region={region}&search={text}` | Events & Sessions `/api/projects/{projectId}/model-pricing/azure-retail` | `searchProjectAzureRetailPrices` |

The caller needs `api.read` and current PlatformAdmin authority or current
Owner authority on the project in the path. Events asks Projects & Config to
check current authority on every request before it calls Azure Retail.
Project-bound tokens must name the same project. Run-bound tokens are denied.
The response uses `Cache-Control: no-store`.

`region` is required and contains 1 to 64 ASCII letters or digits.
`search` is required and contains 1 to 64 ASCII letters, digits, periods,
hyphens, or spaces. The route rejects unknown and repeated query keys.
The search uses USD consumption meters for Foundry Models in the requested
region. The response has `region`, `sourceUrl`, `retrievedOn`, and `items`.
Each item has `meterId`, `meterName`, `productName`, `skuName`,
`unitOfMeasure`, `currencyCode`, `retailPrice`, `tierMinimumUnits`, and
`usdPer1M`. A null `usdPer1M` means the meter does not use a positive
tier-zero `1K` or `1M` unit price.

Invalid input returns `400 query_invalid`. Projects denies unauthorized
callers with `403`; an unavailable or invalid Projects response returns `502`.
Azure Retail errors return `503 pricing_unavailable`. The lookup does not
store prices or change a project's rate cards.

### Manual runtime price cards

| Method and Gateway path | Owner path | Operation ID |
| --- | --- | --- |
| `PUT /api/v1/platform/model-pricing/rate-cards/{id}/{version}` | Events & Sessions `/api/platform/model-pricing/rate-cards/{id}/{version}` | `savePlatformManualRuntimeRateCard` |

The caller needs `api.read`, `projects.admin`, active membership, an unbound
token, and current PlatformAdmin authority. Gateway validates the caller token,
tenant header, and route constraints, then checks Projects & Config
(`GET /api/authorization/platform/model-pricing-rate-cards`) before forwarding
the request body. Events & Sessions repeats that authority check before reading
or saving the body.

Both Gateway and Events accept literal ASCII keys matching
`[A-Za-z0-9][A-Za-z0-9._-]*` up to 128 characters for `id` and 64 characters for
`version`, and reject encoded path aliases and query parameters (`400`).
Requests require `application/json` (`415`) and a 64 KiB maximum UTF-8 JSON body
(`413`) in the version-1 rate-card shape with matching `id` and `version`,
manual provenance (`https` source URL without credentials and `retrievedOn` date),
and positive decimal USD prices per million tokens.

A new version returns `201`. An identical canonical replay returns `200`.
Conflicting content or a legacy row at that key returns `409`. Both successes
return canonical JSON, a strong SHA-256 `ETag`, and `Cache-Control: no-store`.

### Azure Retail runtime price cards

| Method and Gateway path | Owner path | Operation ID |
| --- | --- | --- |
| `PUT /api/v1/platform/model-pricing/azure-retail/rate-cards/{id}/{version}` | Events & Sessions `/api/platform/model-pricing/azure-retail/rate-cards/{id}/{version}` | `savePlatformAzureRetailRuntimeRateCard` |

The caller needs `api.read`, `projects.admin`, active membership, an unbound
token, and current PlatformAdmin authority. Gateway validates the caller token,
tenant header, and route constraints, then checks Projects & Config
(`GET /api/authorization/platform/model-pricing-rate-cards`) before forwarding
the request body. Events & Sessions checks current authority before reading the
body, reading the store, or calling Azure Retail, and rechecks expiration and
Projects authority after lookup and before saving a new card.

Both Gateway and Events accept literal ASCII keys matching
`[A-Za-z0-9][A-Za-z0-9._-]*` up to 128 characters for `id` and 64 characters for
`version`, and reject encoded path aliases and query parameters (`400`). The
route requires `id` to equal `azure-retail-prices.standard.{region}`. Requests
require `application/json` (`415`) and a 64 KiB maximum UTF-8 JSON body (`413`)
with `region`, `modelId`, `input`, `output`, and optional `cachedInput`. Each
slot contains `meterId` (1 to 128 characters, unique ignoring case) and a
positive decimal `expectedUsdPer1M`.

Events verifies one eligible tier-zero USD Consumption `1K` or `1M` row per
selected meter across all pages of the fixed Azure Retail endpoint. Before
returning `503 pricing_unavailable` (missing or ambiguous meters, or an Azure
Retail failure) or `409 pricing_changed` (unique prices that differ from
`expectedUsdPer1M`), Events checks the store once more. If a matching winner
already committed at `{id}/{version}`, that winner takes precedence and returns
`200` with the stored card; if a conflicting or legacy row committed, Events
returns `409 rate_card_conflict`; if the store check fails, Events returns
`503 rate_card_storage_unavailable`.

A new version returns `201`. An exact canonical request replay returns `200`
with the stored card without calling Azure. Conflicting requests or legacy rows
return `409 rate_card_conflict`. Both successes return canonical JSON, a strong
SHA-256 `ETag`, and `Cache-Control: no-store`. Retry the exact request after an
uncertain result, and use a new `version` for changed requests.

### Chief of Staff

Native prefix: `/api/chief-of-staff`.
Gateway prefix: `/api/v1/chief-of-staff`.

These routes store a caller's private Chief of Staff conversations and
Priorities. They never start, cancel, or change runs, sessions, or gates.
New chats use the [Runs](#runs) routes, and the conversation entry binds the
returned run. For guidance, see [Chief of Staff](../guide/chief-of-staff.md).

| Method | Suffix | Query | Purpose | Gateway |
| --- | --- | --- | --- | --- |
| GET | `/conversations` | `cursor`, `pageSize` | List my conversations, newest first. | `listChiefOfStaffConversations` |
| POST | `/conversations` | — | Bind a run that I created to a conversation entry. Returns `200` with the same entry on repeat. | `bindChiefOfStaffConversation` |
| GET | `/conversations/{conversationId}` | — | Read one of my conversations. | `getChiefOfStaffConversation` |
| GET | `/priorities` | — | List my Priorities in order, with `orderRevision`. | `listChiefOfStaffPriorities` |
| POST | `/priorities` | — | Create a Priority at the end of the list. Requires `Idempotency-Key`. Returns `201`, or `200` on replay. | `createChiefOfStaffPriority` |
| PUT | `/priorities/order` | — | Replace the order at `expectedOrderRevision`. | `reorderChiefOfStaffPriorities` |
| GET | `/priorities/{priorityId}` | — | Read one Priority. | `getChiefOfStaffPriority` |
| PATCH | `/priorities/{priorityId}` | — | Change outcome, notes, state, or checklist at `expectedRevision`. | `updateChiefOfStaffPriority` |
| POST | `/priorities/{priorityId}/links` | — | Add a typed link at `expectedRevision`. | `addChiefOfStaffPriorityLink` |
| DELETE | `/priorities/{priorityId}/links/{linkId}` | `expectedRevision` (required) | Remove a link. | `removeChiefOfStaffPriorityLink` |

Every route requires the `api.read` scope and a token that isn't bound to a
project or run. A bound token returns `403`. The Orchestrator reads fresh
Projects authority on each call and returns only the caller's rows; another
user's conversation or Priority returns `404`.

Access rules:

- Binding a conversation requires read permission on the project and a run
  that the caller created through `POST /api/v1/projects/{projectId}/runs`.
  Another user's run returns `404 conversation_run_not_found`.
- Adding a link requires read permission on the linked project. A
  `conversation` link must name one of the caller's conversations in the same
  project.
- Removing a link doesn't require project access, so users can remove links
  to projects they no longer read.
- When the caller loses read permission on a project, conversations and links
  in that project return `access: unavailable` with only their identifier,
  kind, and creation time. Priority outcome, notes, and checklist are the
  caller's own content and stay visible.

Revisions and conflicts:

- Each Priority has a `revision`. Writes with a stale `expectedRevision`
  return `409 priority_revision_conflict`. Reread the Priority, then retry.
- The list has an `orderRevision`. A stale reorder returns
  `409 priority_order_conflict`. A reorder that doesn't name every Priority
  exactly once returns `400 priority_order_invalid`.
- A create replay with the same key and body returns the original Priority. A
  changed body returns `409 idempotency_conflict`.
- Limits: 100 Priorities (`409 priority_limit_reached`), 50 links per
  Priority (`409 priority_link_limit_reached`), and 50 checklist items. A
  duplicate link returns `409 priority_link_exists`.

Link kinds are `run`, `conversation`, `issue`, `pull_request`, and `artifact`.
Every link names `projectId`. `run` needs `runId`, `conversation` needs
`conversationId`, `issue` and `pull_request` need `number`, `providerId`, and
`repository: { owner, name }`, and `artifact`
needs `runId` and `artifactId`. Identity is returned unchanged in list, read and
write receipts, and removed with other protected target fields after read loss.
New repository links without complete identity return `400 priority_link_invalid`.
Before Core migration 033, a compatible owner returns
`503 database_update_pending` for those saves and leaves the revision unchanged.
Existing number-only rows remain readable; clients must refuse ambiguous targets
rather than infer a repository from the number.

Reads resolve each link:

| Kind | `state` |
| --- | --- |
| `run` | The current run state from the run list, or `access: missing` when the run doesn't exist. |
| `conversation` | The run state, or the request state (`awaiting_binding`, `cancelled`) before the run starts. |
| `issue`, `pull_request`, `artifact` | `unavailable`. The owners have no current-state read for these items. |

Priority `state` is `active`, `achieved`, or `dropped`. It's the user's own
judgment and doesn't depend on run state, so an outcome survives runs ending.
An empty `notes` value clears the notes, and `checklist` replaces the whole
list.

### Coordination

Native prefix: `/api/projects/{projectId}/runs/{runId}/coordination`.
Gateway prefix: `/api/v1/projects/{projectId}/runs/{runId}/coordination`.

All routes use Coordination authority, then validate operation-specific decision
versions, execution fences, session relations, and receipts. Registering or
accepting owner state does not start an automatic scheduler.

| Method | Suffix | Purpose | Gateway |
| --- | --- | --- | --- |
| POST | `/root` | Accept root owner state. | Yes |
| GET | `/status` | Read owner run status. | Yes |
| POST | `/recovery` | Recover owner execution state. | Yes |
| POST | `/sessions/{sessionId}/runtime-replacements` | Replace the coordinator root Host using a completed native-turn receipt. | Yes |
| GET | `/sessions/{sessionId}/runtime-replacements/{operationId}` | Read the saved Host-replacement operation. | Yes |
| POST | `/sessions/{sessionId}/decisions/outcome` | Propose an outcome decision. | Yes |
| POST | `/sessions/{sessionId}/actions/propose_outcome_spec` | Propose outcome specification. | Yes |
| POST | `/sessions/{sessionId}/actions/select_workflow` | Select workflow. | Yes |
| POST | `/sessions/{sessionId}/actions/propose_work_plan` | Propose work plan. | Yes |
| POST | `/sessions/{sessionId}/actions/revise_work_plan` | Revise work plan. | Yes |
| POST | `/sessions/{sessionId}/actions/dispatch` | Dispatch an accepted MAF checkpoint through configured owner integrations. | Yes |
| POST | `/sessions/{sessionId}/actions/request_assembly` | Request assembly. | Yes |
| GET | `/sessions/{sessionId}/decisions` | Read current decision state. | Yes |
| GET | `/sessions/{sessionId}/execution-plan` | Read the saved plan, checkpoint progress, direct child bindings, and selected recovery state. | Yes |
| GET | `/sessions/{sessionId}/tree` | Read session tree. | Yes |
| GET | `/sessions/{sessionId}/status` | Read activity, lifecycle, and blockers. | Yes |
| GET | `/sessions/{sessionId}/runtime-observation/v1` | Read current runtime evidence; native registration is conditional. | Yes |
| GET | `/sessions/{sessionId}/runtime-observation/v2` | Read paged runtime evidence with an exact-attempt lookup. | Yes |
| POST | `/sessions/{sessionId}/turn-failure` | Report failed turn. | Yes |
| POST | `/sessions/{sessionId}/decisions/gates/{requestId}/answer` | Answer exact pending question. | Yes |
| POST | `/sessions/{sessionId}/decisions/questions` | Request a question gate. | Yes |
| POST | `/sessions/{sessionId}/decisions/outcome/questions/next` | Request the next outcome question. | Yes |
| POST | `/sessions/{sessionId}/decisions/approvals` | Request approval. | Yes |
| POST | `/sessions/{sessionId}/decisions/gates/{requestId}/acknowledge` | Acknowledge gate. | Yes |
| POST | `/sessions/{sessionId}/decisions/gates/{requestId}/approve` | Approve exact gate. | Yes |
| POST | `/sessions/{sessionId}/decisions/gates/{requestId}/reject` | Reject exact gate. | Yes |
| POST | `/sessions/{parentSessionId}/children` | Register child owner state. | Yes |
| POST | `/sessions/{parentSessionId}/spawn` | Accept a spawn request. | Yes |
| POST | `/sessions/{sessionId}/fork` | Admit an explicit-event fork. | Yes |
| POST | `/sessions/{sessionId}/detach` | Detach eligible child. | Yes |
| POST | `/sessions/{parentSessionId}/children/{childSessionId}/archive` | Archive eligible completed child. | Yes |
| POST | `/sessions/{sessionId}/idle-subscriptions` | Accept idle subscription. | Yes |
| POST | `/sessions/{sessionId}/steering` | Record steering. | Yes |
| POST | `/sessions/{sessionId}/messages` | Accept addressed message. | Yes |
| POST | `/sessions/{sessionId}/turn-boundary` | Advance turn boundary. | Yes |
| POST | `/sessions/{sessionId}/turn-completion` | Record turn completion. | Yes |
| GET | `/sessions/{sessionId}/notifications` | Read owner notifications. | Yes |
| POST | `/sessions/{sessionId}/notifications/{notificationId:guid}/acknowledge` | Acknowledge notification. | Yes |
| POST | `/sessions/{sessionId}/messages/{messageId:guid}/acknowledge` | Acknowledge message. | Yes |
| GET | `/policy-evaluations/{receiptId:guid}` | Read immutable policy receipt. | Yes |
| GET | `/policy-evaluations/{receiptId:guid}/admission` | Recheck policy receipt admission. | Yes |
| GET | `/sessions/{sessionId}/build-test/commands/{checkpointId}/{stepId}` | Read accepted BuildTest command. | No |
| GET | `/sessions/{sessionId}/build-test/commands/{checkpointId}/{stepId}/workspace-seed` | Read pinned repository seed. | No |
| POST | `/sessions/{sessionId}/build-test/commands/{checkpointId}/{stepId}/workspace-capture/verify` | Verify produced Workspace capture. | No |
| POST | `/sessions/{sessionId}/suspend` | Request fenced suspend. | No |
| POST | `/sessions/{sessionId}/resume` | Request retained-Workspace resume. | No |

`GET /sessions/{sessionId}/execution-plan` requires the current coordinator
root, a confirmed plan, and current Projects authority for the accepted run
selection. It returns the full saved plan and bounded owner projections of the
latest checkpoint, direct child startup bindings, and selected child-join
recovery state. The response includes hashes and identifiers, not child result
text, credentials, or bootstrap material. Orchestrator rechecks the owner root
and execution fence in its repeatable-read transaction, then rechecks Projects
authority before it returns the response. `savedPlanFingerprint` contains
version `1` and a lowercase SHA-256 digest of the canonical complete saved
plan. The digest covers the workflow definition, work items, workflow and work
item dependencies, and the full pinned isolation-provider binding. Object keys
and capability-set entries are sorted for hashing, while saved array order,
null values, and exact strings remain significant. Checkpoint data, decision
version, and execution fence are outside this digest. The owner returns
`Cache-Control: no-store`; responses are limited to 8 MiB and are never
truncated. A missing confirmed plan returns `404`. Invalid or over-limit plan,
checkpoint, child, or recovery data, including a plan that cannot be
fingerprinted, returns `409 execution_plan_unavailable`.
Stale selection keeps its existing `409` response.

Each child has a `completedReceiptLink` when the owner verifies that its saved
completion receipt belongs to the original dispatch. The link contains
`messageId`, the original dispatch message ID, and `receiptHash`, the same
SHA-256 digest as `turnReceiptHash`. A receipt from an earlier execution fence
requires matching recovery records. The owner omits the link when the
receipt is missing or cannot be tied to the original dispatch.

In this response, each workflow step has a required `buildTestCommand` field.
Its value is `null` when the step has no platform-owned BuildTest command. A
non-null command has `executionProfileReference`, `executableReference`,
`arguments`, `workingDirectory`, and `outputs`. It includes `workspaceSource`
when the command carries an accepted repository seed. That object contains the
accepted run, actor, source-control, workspace, seed, bundle, and baseline
manifest identities, hashes, and byte lengths. The `selectWorkflow` request
keeps its existing workflow schema and does not include `buildTestCommand`.

`GET /api/v1/projects/{projectId}/runs/{runId}/coordination/sessions/{sessionId}/runtime-observation/v2`
requires current Coordination authority and rechecks the accepted selection,
owner state, decision, session mapping, and execution fence before it returns.
The response uses `Cache-Control: no-store`. `pageSize` accepts 1 through 100
and defaults to 100. A returned `cursor` pins later pages to the same snapshot
and expires after 24 hours. Use `attemptId` for an exact lookup; it must be a
non-empty GUID and cannot be combined with `cursor`.

An exact lookup returns at most 100 facts. If more facts exist, the response
sets `exactUnavailableReason` to
`attempt_history_exceeds_bounded_aggregate` and returns a history cursor. Use
that cursor without `attemptId` to browse the retained history. If the owner
has no exact evidence, it returns `attempt_evidence_not_retained`; an empty
result does not prove that the attempt did not occur.

The history reports whether v2 evidence coverage started. A missing coverage
marker reports `complete: false` and
`incompleteReason: "legacy_or_uninstrumented_history"`. Missing native-send,
tool-execution, or consumption proof remains `unavailable`; an empty result or
an owner reservation does not prove that native work ran. A
`toolPermissionRejected` fact means the runtime recorded a rejection decision
for an exact tool-call limit denial. It does not confirm SDK delivery or tool
execution. Version 1 remains unchanged. See [runtime observation contracts](./contracts.md#runtime-observation-v2)
for the response fields and evidence limits.

`POST /api/v1/projects/{projectId}/runs/{runId}/coordination/sessions/{sessionId}/runtime-replacements`
requires the current coordinator-root authority and a `RuntimeReplacementRequest`
with `contractVersion`, a stable `operationId`, and the expected runtime instance,
registration revision, execution fence, and accepted-selection hash. The owner
checks those values against current state before it replaces the Host. Reuse the
same operation ID and body to retry an uncertain request.

The response and matching `GET` route return a `RuntimeReplacementSummary`.
`pending` and `cleanup_pending` are not completion. Read the same operation until
it reaches a terminal state; do not start a second replacement while the first
operation is unresolved. A ready summary includes the old and new runtime
registrations, Pod identities, retained workspace generations, cache receipt,
and reconstruction evidence. See [runtime contracts](./contracts.md#orchestrator-coordination-owner)
for the receipt rules.

Active coordinator sessions also receive `executionRecovery`, a read-only view
of the latest bound MAF checkpoint. A failed or indeterminate run still receives
this projection when its session lifecycle remains active. The response reports checkpoint
status and dependency readiness, pending child dispatches, BuildTest,
OpenPullRequest, Scribe, Merge, IndependentReview, and RubberDuck intent/receipt
evidence, failed dependencies, and the current pending decision blocker.
RubberDuck operations also expose `failureCode` for a retryable owner failure
or invalid verdict. A pending IndependentReview reports `awaitingApproval` for
its step and operation until its review receipt is recorded. Other external-effect
intents without receipts report `mayRepeat`, except the committed OpenPullRequest
case described below. Unresolved running effects are `indeterminate`. At a recovered
child join, the one supported committed OpenPullRequest effect is reported in
`executionRecovery.steps[].effectRecoveryState` as `reconcileCommitted` until
its original intent receives a saved receipt. This state means recovery
must read and verify the already stored pull request; it does not mean the
effect can be repeated or is complete. A saved terminal receipt is reported only
as recorded evidence, not as proof of physical exactly-once execution. Missing or
plan-mismatched checkpoints, or checkpoint progress incompatible with the
accepted plan, are marked unavailable, not safe or complete. The projection
does not dispatch work or reconcile children.

Pending child entries expose `associationId`, `childSessionId`, and
`messageId`. The step projection identifies a saved result as
`checkpointResultRecorded`. After child-join recovery, the retained
OpenPullRequest operation reports
`executionRecovery.platformGateOperations[].evidenceState` as
`committedAwaitingReceipt` and
`executionRecovery.platformGateOperations[].effectRecoveryState` as
`reconcileCommitted` before its receipt is recorded, then
`terminalReceiptRecorded` with a succeeded step. The
[recovery observation case](../guide/checkpoint-recovery-observation-acceptance.md)
compares these fields with retained before reads. The projection does not
expose the full plan, dependency edges, or a physical effect inventory.

For a non-active coordinator session, the status response reports persisted
owner state and returns `blockers: []`. It omits `executionRecovery` and does
not read decisions or checkpoints. A cancelled lifecycle does not imply idle
activity, completed effects, or successful physical cleanup.

#### Recover a Host at a pending gate

`POST /recovery` keeps its existing owner-state-only behavior when the request
omits `checkpointRecovery`. That path requires a recorded `failed` or
`indeterminate` state and failure cause and reference. The opt-in object can
recover an `idle`, `active`, `blocked`, `failed`, or `indeterminate` run. It
pins the source checkpoint, decision version, current root runtime
registration, and accepted selection.

The opt-in path supports two boundaries:

- **Pending gate.** The owner accepts this path only when the exact gate is
  still pending for the authorized actor and the checkpoint has no pending
  child dispatch, child association, or platform-effect intent. It uses the
  Host continuation described below.
- **Saved child join.** A child join is the saved association between a
  work-plan item and its child session. The owner checks the saved child
  boundary and records a frozen child manifest. It also advances the fence and
  writes a checkpoint with recovery lineage. The owner continues each saved,
  nonterminal child that has no unresolved native send. It keeps each child
  session, association, startup intent, and saved dispatch message. The root
  and every required child must have a current registration before any Host
  bootstrap starts. The owner keeps `dispatchHeld` set until the root and all
  required children pass readiness checks. The only supported platform-effect
  exception is one running OpenPullRequest intent with no receipt and an exact
  committed Source Control operation and stored result. The owner checks this
  before it advances the fence. Missing, pending, uncertain, or mismatched
  operation evidence blocks recovery. A `202` response means that the owner
  saved the admission or has more continuation work. It does not mean that
  the child task has completed.

The owner rejects other boundaries and unsupported platform-effect history.
Both paths require matching fences and versions, current authority, and the
existing runtime, checkpoint, native-work, and terminal-cleanup checks. A
recovery request does not establish that the old Host is unhealthy.

For a pending gate, the owner advances the fence once. It keeps the same gate
request and choices; it does not answer, cancel, or recreate the gate. The
Environment owner retires the old placement and creates the replacement.
Orchestrator then creates a next-fence registration and requires authenticated
Host readiness from the native cache or journal rebuild path. A fresh Host
session is not ready.

An accepted gate continuation returns `202` with `checkpointRecovery.phase`
set to `pending`. Retry the same request with the same idempotency key after a
transport or timeout failure to continue the saved step. A ready or blocked
result returns `200`. `ready` means the Host restored the saved boundary. It
leaves the gate pending and the run incomplete. A later gate answer uses the
same request ID at the current fence and decision version.

Normal run and root-session status include the selected durable
`checkpointRecovery.operationId`. The owner selects the recovery with the
highest execution fence. If multiple recovery operations compete at that
fence, status returns `503 checkpoint_recovery_status_conflict` instead of
choosing one by timestamp. Older stored status without `operationId` remains
readable; the owner adds the operation ID to the returned projection without
changing the stored request or supersession evidence.

If Host activation fails after the Broker saves the bootstrap receipt with
`runtime_delivery_unavailable`, `runtime_receiver_unavailable`,
`runtime_source_credential_unavailable`, `runtime_configuration_conflict`, or
`runtime_operation_conflict`, the operation becomes `blocked` with reason
`checkpoint_recovery_host_bootstrap_spent`. Do not retry that blocked operation:
the bootstrap credential cannot be replayed. Start a new `POST /recovery`
operation with a new idempotency key and the failed runtime ID and registration
revision. The owner advances the fence once, retires the failed Host, and uses
new operation IDs. It does not resend the credential or roll back authority.

For a saved child join, guarded owner writes return `409` with
`checkpoint_recovery_dispatch_held` while the hold is active. The continuation
does not send another child task message. In its final owner transaction, it
imports a completed-but-unjoined result only after it verifies the saved result
material, child session and fence, and native accounting against the frozen
manifest. A missing, malformed, or mismatched result keeps the hold active.
The replacement Host must restore a compatible native cache or saved turn
history before it can report readiness. Configuration-only, zero-turn child
state is not supported by this recovery path and keeps the hold active.
After recovery is ready, ordinary dispatch can send the saved message for a
member that was pending and unsent. Retry a pending request with the same
idempotency key. A new key does not bypass an active hold.

If a child-join recovery becomes `blocked` at Host activation after the
replacement registrations are ready, you can start a new recovery operation
with a new idempotency key. The new request must use the blocked operation's
recovery checkpoint as its source. The owner accepts this retry only when the
child manifest still binds the same plan, messages, prompts, and results; it
has complete retirement and replacement-registration evidence; and every
pending dispatch has owner evidence that it was not sent. That evidence can be
an absent native row or the same locked native origin from the frozen manifest,
still `prepared` at owner revision 1 with no report or accounting progress.
The owner also verifies the prior effective binding. A prepared origin is
eligible only when the full no-send proof passes; other native states remain
unsupported. The owner returns `409 checkpoint_recovery_dispatch_held` while
the earlier recovery is still pending. It returns
`409 checkpoint_recovery_supersession_unavailable` when it cannot prove the
supersession conditions.

The new operation advances the fence again, writes its own checkpoint and
dispatch hold, and restores the root and required children again. It does not
make the blocked operation ready or reuse its bootstrap. The blocked operation
stays blocked. Its replay reports `supersededByOperationId`; its `dispatchHeld`
field reflects the run's current hold. The blocked operation cannot change or
release the successor's hold. The run's latest status reports the new operation
and its active hold. Only the new operation can release that hold after
readiness and result checks pass. For a prepared native origin, the final ready
transaction appends one verified `native-child-rebind` receipt before it
releases the hold. It does not change the original dispatch row. `ready` still
means that the Host restored the saved boundary; it does not mean that a child
task or the run is complete. After release, ordinary dispatch uses the same
saved child, association, message, and prompt through the effective binding.
Unsupported or unresolved child history stays held for review.

For gate recovery, `readRunStatus` and root `readSessionStatus` expose the
current recovery step, reason, checkpoint IDs, fences, and old and new runtime
identities. For child-join admission, the status exposes `boundaryKind`,
`dispatchHeld`, `childManifestSha256`, and any supersession link.
`readCheckpointRecoveryEvents` reads retained Orchestrator outbox records for
one recovery operation:

`GET /api/v1/projects/{projectId}/runs/{runId}/coordination/sessions/{sessionId}/checkpoint-recoveries/{operationId}/events`

The caller needs `api.read`, `projects.orchestrator`, the run-bound owner
identity, and current Projects authority. Each page rechecks authority. The
response has `Cache-Control: no-store`. Set `limit` from 1 to 200; the default
is 100. Follow `nextCursor` while `hasMore` is true. Each page retains the
first page's stream watermark. Start a new read to see later events. A changed
or unavailable binding returns an error; retry a failed page with its cursor.

The response contains the saved event ID, stream sequence, event type,
operation ID, time, and allowed checkpoint recovery status. A child admission
event can have type `blocked` or `indeterminate` while its saved phase is
`pending`. A `ready` event records recovery readiness, not run completion.
The read includes committed events awaiting delivery. It is not a delivery
receipt, a complete event inventory, or proof of physical effect uniqueness.
The cursor does not detect changes or deletion of previously retained rows.
`replayRunEvents` reads the separate session journal. These reads do not retry
the operation.
For gate recovery, do not start a second recovery with a new key while the
first operation is pending. A new key is allowed after gate recovery is
blocked. A child-join hold remains active until all required registrations and readiness
checks are complete. The final owner transaction joins verified
completed-but-unjoined results before it releases the hold.

#### Dispatch completion and startup readback

The Gateway exposes `dispatchCoordinatorExecution` at
`POST /api/v1/projects/{projectId}/runs/{runId}/coordination/sessions/{sessionId}/actions/dispatch`.
It forwards to the matching Orchestrator route below. The request requires
`expectedStateVersion` and `workPlanId`; it can also include the bounded
BuildTest, pull-request, and merge workspace inputs. The Gateway limits this
request body to 256 KiB and returns an `application/problem+json` `413` when
the request exceeds that limit.

`POST /sessions/{sessionId}/actions/dispatch` returns the current checkpoint
projection. If `childRuntimeStartup` reports `pending`, retry the same dispatch
request with the same decision version and WorkPlan ID. Dispatch does not wait
for a child-start worker that holds the startup lease.

If the first response is lost after the child result is saved and an
independent-review gate is pending, retry the same request to read the saved
result and receipt. The retry does not send the child turn again.

`completionEvidence` contains at most 512 verified child-turn receipts retained
by the checkpoint. Each receipt binds request, prompt, and output hashes to the
WorkPlan, association, logical child session, native SDK session ID, runtime
registration, accepted selection, execution fence, source, image, model
selection, actual model, native completion and usage event IDs, and the
acknowledged user and assistant material. The logical child session comes from
the runtime registration; the SDK session ID comes from the native request
context. The receipt returns material references, positions, and hashes, not
prompt or output text. For an open WorkPlan item, it also returns the hash of
the full dispatched item. The owner compares this hash with the current
confirmed item before it derives task completion.

`taskCompletion` is present only when the Orchestrator joins a unique task claim
on the root to the confirmed one-item WorkPlan, completed checkpoint, child
receipt, and output witness. It is an owner-derived projection; clients cannot
set a task to done. A pending startup, incomplete checkpoint, missing or stale
receipt, or failed evidence join does not produce task-completion evidence.
Unpriced usage may remain in the usage ledger but does not prove task success.

When a ready runtime summary is read, the owner rechecks readiness and projects
the current registration, selection, model source, image digest and platform,
and Pod UID. This readback does not require P1 setup provenance. P1 invocation
IDs remain optional and do not replace runtime evidence.

The `readRunStatus` response includes optional `runtimeCleanup` with `state`,
`total`, `pending`, and `complete` counts. After cancellation, wait for `state`
to be `complete` and `pending` to be zero before recording cleanup as complete.

For `IndependentReview`, `platformGateOperations` carries `approvalRequestId`,
`evidenceHash`, and `reviewDecision` (null while pending). Its effect recovery
state is `awaitingApproval` until an answer is checkpointed. When dependency
results are ready, dispatch records the immutable review intent before opening
one coordinator Approval decision. Its prompt identifies the reviewed source,
workspace/build-test receipt, or pull request head. The accountable actor answers
the existing `/decisions/gates/{requestId}/answer` route with `approve` or
`reject` (also used when requesting changes). A matching approval releases the
gate only after its terminal receipt is saved. Rejection saves a failed gate and
leaves dependents blocked. An unrelated decision, changed workspace or provider
pull request head, or revoked run authority cannot complete the gate. Each
`IndependentReview` step must have a dependency path from every declared
`BuildTest` step. Each `Merge` step must have a dependency path from every
`IndependentReview` and `RubberDuck` step. Content-only workflows may omit
`BuildTest`.

For `RubberDuck`, dispatch requires the current coordinator-root AgentHost
registration and action-grant owner; otherwise the platform gate is unavailable
and is not replaced by ordinary model work. The checkpoint stores the operation
and a digest of the accepted workflow revision, actor, fence, selection, and
exact recorded ancestor results and receipts before the owner call. The owner
receives only that bounded evidence in a read-only turn. The same operation ID
is used for retries. A fully recorded owner response can be replayed after a
host restart; a partial turn is not sent again and cannot complete the gate.
`reviewDecision` records `passed`, `requestChanges`, or `failed`. Only `passed`
releases dependent steps. A request for changes or invalid verdict records a
failed gate; stale bindings and unavailable owner calls leave the gate
incomplete. The recovery operation's `failureCode` identifies the recorded
owner failure or invalid response.

The dispatch body may include `openPullRequestWorkspaces`, an object keyed by
OpenPullRequest step ID. Each value contains `workspaceId`,
`workspaceIncarnationId`, `baseSha`, `branchName`, `headSha`, and `baseBranch`.
The Source Control owner checks the current repository pin and exact workspace
revision before it creates or reuses a pull request. The Orchestrator stores the
request and operation identity before the owner call and reuses both after a
retry or recovery. The owner records that operation before contacting the
provider. Recovery reuses only the matching pull request, including when it has
closed; it never creates another pull request for the same operation. A missing
or ambiguous provider result fails closed. A gate succeeds only after the owner
returns a valid pull request number, URL, and matching head SHA and the
Orchestrator saves its receipt. The owner holds a workspace revision lease while
checking the workspace and writing to the provider. An owner error or a changed
decision, source binding, or workspace leaves the gate incomplete, so dependent
steps do not run. This executor requires the private
`Orchestrator:SourceControlOwner:OwnerBaseAddress` configuration.

For each `Merge` step, dispatch may include a `mergeInputs` entry keyed by step ID.
Each entry contains `method` and may contain `pullRequestNumber` with
`expectedHeadSha`; the number and head must be supplied together. When there is
exactly one completed OpenPullRequest ancestor, the dispatcher can derive that
pair and the caller may omit both. Without such an ancestor, both are required.
The dispatcher stores the operation and expected head before it calls the
authenticated Source Control owner's `POST /merge-intents` route. An approval
pending response leaves the checkpoint running and dependents blocked. After the
exact approval is recorded, a later dispatch recovers that same intent through
`POST /merge-intents/{intentId}/execute`. The Merge gate succeeds only after the
owner returns the matching repository, PR, head, method, approval evidence, and
durable merge SHA, which the Orchestrator stores as a compact receipt.

### Workflow generation

The Gateway exposes Orchestrator's durable workflow-generation jobs through
these operations:

| Method | Gateway path | Operation ID | Result |
| --- | --- | --- | --- |
| POST | `/api/v1/projects/{projectId}/workflows/generate` | `generateProjectWorkflow` | Accept or reattach a generation job. |
| GET | `/api/v1/projects/{projectId}/workflows/generation-jobs/{jobId}` | `readProjectWorkflowGenerationJob` | Read job status. |
| GET | `/api/v1/projects/{projectId}/workflows/generation-jobs/{jobId}/result` | `readProjectWorkflowGenerationResult` | Read the completed draft and evidence. |

`generateProjectWorkflow` requires a run-bound bearer with `api.read` and
`projects.orchestrator`, exact project/run binding, and current
`acceptRunSelection` authority. It also requires
`X-Agentweaver-Project-Authorization`: a separate, unbound bearer with current
`writeProjects` authority for the exact project. The two bearers must identify
the same issuer, actor, and tenant. The Gateway and Orchestrator check both
authorities. The project-writer bearer does not authorize or enter model
execution.

The request body accepts only `runId`, `sessionId`,
`expectedDecisionStateVersion`, and `prompt`. The body limit is 64 KiB. Supply
one `Idempotency-Key` with 1 through 256 printable ASCII characters. A matching
retry returns the saved job; a changed request with the same key returns
`409 idempotency_key_conflict`.

The owner returns `202 Accepted` with a job envelope, public `Location`,
`statusUrl`, and `resultUrl`. Acceptance means the job was saved or reattached;
it does not mean generation is complete. Retry a request that needs scheduling
with the same key and current authority. Read status with the run-bound bearer.
Before the run is cancelled or the job completes, `readProjectWorkflowGenerationJob`
includes an optional `zeroCreditNoSend` object when the current registration and
execution fence match a verified `hostPreQueue` / `hardLimitZero` no-send proof
for that job's native request. That object omits the prompt, native session,
grant details, credentials, and raw receipts. Read result after status is
`completed`; an earlier result request returns `409 workflow_generation_not_complete`.
Both read routes recheck current run authority and job ownership and return
`Cache-Control: no-store`; they do not require the project-writer bearer.

The stored `WorkflowDefinition` is a draft. Generation does not select or
confirm a workflow or work plan. The native CLI acceptance procedure is in
[Run CLI API cases](../guide/api-acceptance-migration.md#run-workflow-generation).
See [workflow generation](../deep-dive/orchestration.md#generate-a-workflow-draft)
for owner persistence and recovery behavior.

### Backlog claims

Native owner prefix: `/api/projects/{projectId}/runs/{runId}/backlog`.
Graph reads, task creation, state/archive changes, and dependency edits also
have project-scoped operations described above. The Gateway and MCP expose the
claim operation at
`/api/v1/projects/{projectId}/runs/{runId}/backlog/tasks/{taskId}/claim`.
Claims use the current accepted run selection and Coordination authority. The
Gateway also exposes work-plan promotion preview and confirmation. These
promotion routes are not available through MCP.

| Method | Suffix | Purpose |
| --- | --- | --- |
| GET | `/` | Read backlog and readiness. |
| POST | `/tasks` | Add task. |
| PUT | `/tasks/{taskId}/state` | Change task state. |
| POST | `/tasks/{taskId}/archive` | Archive task. |
| PUT | `/tasks/{taskId}/dependencies/{prerequisiteTaskId}` | Add dependency. |
| DELETE | `/tasks/{taskId}/dependencies/{prerequisiteTaskId}` | Remove dependency. |
| POST | `/tasks/{taskId}/claim` | Atomically claim eligible work with current prerequisite evidence. |
| GET | `/promotions/preview?rootSessionId={rootSessionId}` | Read the current confirmed work plan without changing the backlog. |
| POST | `/promotions` | Promote the run's confirmed work plan into backlog tasks after explicit confirmation. |

#### Plan promotion and task origin

The Gateway exposes these promotion routes at
`/api/v1/projects/{projectId}/runs/{runId}/backlog/promotions/preview` and
`/api/v1/projects/{projectId}/runs/{runId}/backlog/promotions`. Both require
current Coordination authority and the accepted run selection. They are
Gateway-only routes and are not MCP tools.

The preview request requires the `rootSessionId` query parameter. It returns
the current `rootSessionId`, `workPlanId`, `decisionStateVersion`,
`executionFence`, and `items`. Each item contains its stable
`workPlanItemId`, `title`, `task`, and `dependsOn` IDs. The preview does not
write to the backlog. It does not read local files or call a model.

`POST /promotions` turns the current confirmed work plan of a coordinator run
into backlog tasks. The body contains `rootSessionId`, `workPlanId`,
`expectedDecisionStateVersion`, `expectedExecutionFence`,
`expectedGraphRevision`, and `idempotencyKey` (1-128 characters). The Board
sends the graph revision it currently displays. The owner checks that the
revision, confirmed plan, execution fence, and decision version are current,
and that the run has no registered children and no MAF dispatch records.

Each plan item becomes one open task. The task title is the item title and the
description is the item task text. The task ID is `plan-` followed by 32
lowercase hexadecimal characters of a SHA-256 hash of the length-prefixed project,
run, plan, and item IDs. Each item dependency becomes a task dependency. The tasks, edges,
promotion record, and one origin record per task commit in one transaction.
The decision state does not change. After promotion, MAF dispatch rejects the
promoted plan with `maf_execution_dispatch_stale`.

A retry with the same key and values returns the stored promotion. The
response is a `BacklogPlanPromotion` with `promotionId`, `projectId`, `runId`,
`rootSessionId`, `workPlanId`, `workflowId`, `workflowRevision`,
`decisionStateVersion`, `executionFence`, `graphRevision`, `promotedAt`, and
`tasks` (`taskId` and `workItemId`, ordered by `workItemId`). A completed
identical retry returns its stored result before the owner reads the current
decision or selection context. The owner still checks current authority.

The owner commits the tasks, dependencies, promotion record, and task origins
in one transaction. A denied request, failed write, or stale graph or plan
conflict leaves the backlog unchanged.

| Code | Status | Meaning |
| --- | --- | --- |
| `backlog_promotion_invalid` | 400 | A required value is missing or out of range. |
| `backlog_promotion_stale` | 409 | The plan, decision version, or fence is no longer current. |
| `backlog_promotion_run_started` | 409 | The run has children or dispatch records. |
| `backlog_promotion_conflict` | 409 | The plan was already promoted with another key. |
| `backlog_promotion_idempotency_conflict` | 409 | The key was used with different values. |
| `backlog_promotion_selection_unavailable` | 409 | The pinned selection context is missing. |

A stale graph revision returns `409` with typed backlog issues.

A claim request contains `expectedGraphRevision`, `expectedTaskRevision`, and
an `idempotencyKey` of 1-128 characters. The owner binds that key to the task,
the accepted selection snapshot, actor, and run. Retrying the same request
returns the stored claim and root-session identity; reusing the key with
different inputs returns `409`. The task claim, accepted root, initial
decision, and outbox intent commit in one Orchestrator transaction. The
Gateway does not return an accepted claim if prerequisite evidence, run
admission, or current authority checks fail before commit. The Events session
is registered after the transaction. If that registration fails, the task
claim is still durable; retry the same request with the same key to recover
the receipt and retry registration. This does not promise exactly-once
external effects or start an automatic scheduler.

When the run already has an accepted coordinator root, the server uses that
root for the claim. An exact retry returns the same claim and root; it does not
create a second root. A conflicting run or selection fails instead of moving
the claim to another root.

The claim reserves a coordinator root against the run's accepted workflow and
immutable selection snapshot. Its `preparing` phase is a reservation state,
not proof that work has been dispatched or completed. Subsequent coordination
and dispatch use the existing Orchestrator workflow owner.

Two native project routes read the recorded data with current `ReadProjects`
authority:

| Method | Path | Response |
| --- | --- | --- |
| GET | `/api/projects/{projectId}/backlog/promotions` | `{ promotions }`, oldest first. |
| GET | `/api/projects/{projectId}/backlog/origins` | `{ origins }`, ordered by task ID. |

A `BacklogTaskOrigin` contains `task` (`projectId` and `taskId`),
`promotionId`, `runId`, `rootSessionId`, `workPlanId`, and `workItemId`.
Tasks added by ordinary capture or the run `POST /tasks` route have no origin
record. Migration `030_backlog_task_origin.sql` must be applied before these
routes work. Applying the migration, granting access to the new tables, and
accepting the changed PostgreSQL plan hash each require separate operator
approval.

### Source Control

Native prefix:
`/api/projects/{projectId}/runs/{runId}/source-control/sessions/{sessionId}`.
Gateway prefix:
`/api/v1/projects/{projectId}/runs/{runId}/source-control/sessions/{sessionId}`.

These routes require Coordination authority and current Source Control
selection/pins. Gateway routes require an explicit `X-Agentweaver-Tenant`.
Merge operations also validate the current merge gate and intent.
Output-capture reads return only admitted captures. The Gateway forwards the
`X-Source-Control-Output-Sha256` file header and allows up to 64 MiB for capture
reads, because a capture can hold a 32 MiB manifest and 16 MiB files.

| Method | Suffix | Purpose | Gateway |
| --- | --- | --- | --- |
| POST | `/pin` | Pin repository; optional App `selectionCode`, or legacy secret mode with no body. | Yes |
| POST | `/issues` | Create repository issue. | Yes |
| POST | `/pull-requests` | Create or reuse pull request. | Yes |
| GET | `/pull-requests/{pullRequestNumber:long}/reviews` | Read reviews. | Yes |
| POST | `/workspaces` | Prepare pinned repository workspace. | Yes |
| POST | `/workspaces/{workspaceId}/diff` | Read repository diff. | Yes |
| POST | `/workspaces/{workspaceId}/output-captures` | Capture verified produced output. | Yes |
| GET | `/output-captures` | Read capture page. | Yes |
| GET | `/output-captures/{captureId}` | Read capture metadata. | Yes |
| GET | `/output-captures/{captureId}/diff` | Read captured diff. | Yes |
| GET | `/output-captures/{captureId}/files` | Read exact captured file. | Yes |
| POST | `/merge-intents` | Request approval for merge intent. | Yes |
| GET | `/merge-intents/{intentId}` | Read merge intent. | Yes |
| POST | `/merge-intents/{intentId}/execute` | Execute approved intent. | Yes |
| POST | `/webhook-relay` | Admit owner-authenticated relayed webhook. | No |

| Method | Full native path | Auth | Purpose |
| --- | --- | --- | --- |
| GET | `/internal/projects/{projectId}/runs/{runId}/source-control/sessions/{sessionId}/output-captures/{captureId}/proof` | Coordination; exact capture and selection | Provide proof to Events. |
| POST | `/api/source-control/github/webhook` | Bearer | Explicitly reject direct GitHub webhook delivery. |

### Private coordination and runtime

Native-only prefix:
`/internal/projects/{projectId}/runs/{runId}/coordination`.

| Method | Suffix | Auth | Purpose |
| --- | --- | --- | --- |
| POST | `/message-route` | Coordination; Events audience | Validate message route. |
| GET | `/sessions/{sessionId}/owner-binding` | Coordination; Events audience | Read current session binding. |
| POST | `/sessions/{sessionId}/fork-admission` | Coordination; Events audience | Validate fork admission. |
| GET | `/sessions/{sessionId}/runtime-owner-context` | Runtime | Read current mapped runtime owner context. |
| GET | `/sessions/{sessionId}/runtime-execution-observation` | Runtime | Read current execution observation. |
| GET | `/sessions/{sessionId}/runtime-execution-observation/v2` | Runtime | Read version 2 observation. |
| POST | `/sessions/{sessionId}/runtime-registrations` | Runtime | Register accepted placement and runtime binding. |
| GET | `/sessions/{sessionId}/runtime-registrations` | Runtime | Read session registration. |
| GET | `/sessions/{sessionId}/usage-receipts/{receiptId:guid}` | Runtime | Read immutable native usage source receipt. |
| GET | `/sessions/{sessionId}/usage-dispatch-completions/{dispatchId:guid}` | Runtime | Read dispatch completion evidence. |

Native-only prefix: `/internal/runtime`. All routes below use Runtime authority
and the exact current registration, proof, action, turn, or receipt binding.

| Method | Suffix | Purpose |
| --- | --- | --- |
| GET | `/registrations/{runtimeInstanceId:guid}` | Read current registration. |
| GET | `/registrations/{runtimeInstanceId:guid}/skills` | Read accepted runtime skill material. |
| POST | `/actions/authorize` | Authorize action and commit guarded admission. Returns HTTP 428 with `runtime_guardrails_content_required` when ordered Guardrails checks apply to a model turn. |
| POST | `/actions/authorize-content` | Authorize a model turn with its exact UTF-8 text so the ordered Guardrails checks can run. Native escalation returns `409 runtime_native_policy_approval_pending` after the exact turn suspension and coordinator gate are durable. The text is never stored. |
| POST | `/actions/verify` | Revalidate action proof. |
| POST | `/actions/credit-denials/read` | Read action credit denial. |
| POST | `/actions/numeric-denials/read` | Read an immutable model-turn or tool-call limit denial by attempt. |
| POST | `/execution/replacements/compare` | Validate a current owner-bound setup or Core invocation and read matching dispatch, checkpoint, and result facts; remain blocked until required Environment and Host/Events evidence is available. |
| POST | `/remote-tool-results/verify` | Verify reviewed remote result proof. |
| GET | `/sources/{runtimeInstanceId:guid}` | Read current native usage source. |
| POST | `/sources/{runtimeInstanceId:guid}` | Save source facts. |
| POST | `/observations` | Record runtime observation. |
| POST | `/turns/begin` | Admit turn. |
| POST | `/turns/denials/read` | Read native credit denial. |
| POST | `/turns/fixed-credit-denials/record` | Record fixed-credit denial. |
| POST | `/turns/fixed-credit-denials/read` | Read fixed-credit denial. |
| POST | `/turns/fixed-credit-denials/select-current` | Select only the unique complete fixed-credit pair for the authenticated current registration and source grant; no request ID or hash selector. |
| POST | `/credit-guards/read` | Read current credit guard. |
| POST | `/turns/fixed-credit-denials/no-send` | Record fixed-credit no-send evidence. |
| POST | `/turns/no-send` | Record no-send evidence. |

Replacement comparison accepts only the current setup or Core invocation
stored in the Orchestrator owner binding. It rechecks current registration,
Projects selection, and invocation authority around the read. The response may
include the original and current runtime registrations, the stored checkpoint
and parent metadata, and a digest of a stored result. Missing result data remains
an explicit provenance gap. The comparison always remains blocked: these facts
do not establish Environment replacement lineage or a Host/Events effect and
cursor receipt, and the read writes no success receipt.
| POST | `/turns/observations` | Save turn observation. |
| POST | `/turns/accounting` | Record accounting acknowledgment. |
| POST | `/turns/recorded` | Record durable turn completion evidence. |
| POST | `/suspend/require-current` | Validate current suspend operation. |
| POST | `/suspend/release/require-current` | Validate placement release. |
| POST | `/resume/require-current` | Validate current resume. |
| POST | `/resume/require-bootstrap-current` | Validate current resume bootstrap. |

Limit-denial writes and reads require migration 039. During an accepted
pre-migration rollout, these routes fail with `database_update_pending` (503);
they do not return or persist a denial receipt without the append-only ledger.

Runtime registration, usage, and suspend/resume helper mappings depend on the
host's enabled runtime composition. A route mapping is not proof of a registered
native SDK session or an available provider.

## Knowledge

Source: `services/knowledge/Agentweaver.Knowledge/KnowledgeEndpoints.cs`.

Project-wide native prefix: `/api/projects/{projectId}/knowledge`.
Project-wide Gateway prefix: `/api/v1/projects/{projectId}/knowledge`.
Project-wide search requires an unbound Broker token with current project
`AccessPrivateKnowledge` and direct project `ReadRunSelection`. It searches all
agents through existing provider bindings and does not create a new binding.
Run-bound tokens are rejected. Results are globally ordered across provider
resources before paging. Each item includes `accessRunId`, the run binding used
to authorize revision-history reads; `record.sourceRunId` is separate record
provenance.

| Method | Suffix | Auth | Purpose |
| --- | --- | --- | --- |
| GET | `/records` | Private Knowledge and direct project `ReadRunSelection` | Search all agents across existing run-provider bindings by `kind`, `q`, `includeInactive`, `page`, and `pageSize`. The optional `state=pending` requires `kind=proposal` and counts pending proposals even when `includeInactive=false`; other state filters are not supported. Each result includes the access run for history reads; record provenance is separate. |

Native prefix: `/api/projects/{projectId}/runs/{runId}/agents/{agentId}`.
Gateway prefix: `/api/v1/projects/{projectId}/runs/{runId}/agents/{agentId}`.
Every route in this table is in the Gateway catalog.

| Method | Suffix | Auth | Purpose |
| --- | --- | --- | --- |
| POST | `/records` | Private Knowledge | Create record. |
| GET | `/records` | Private Knowledge | Search by `kind`, `q`, `includeInactive`, `page`, and `pageSize`. |
| GET | `/records/{recordId:guid}` | Private Knowledge | Read exact agent record. |
| PUT | `/records/{recordId:guid}` | Private Knowledge | Revision-checked correction, archive, or supersession. |
| GET | `/records/{recordId:guid}/revisions` | Private Knowledge | Page immutable revisions. |
| POST | `/records/{recordId:guid}/restore` | Private Knowledge | Append restored revision. |
| POST | `/records/{recordId:guid}/approve` | Private Knowledge | Approve eligible Decision. |
| GET | `/records/export` | Private Knowledge | Export exact-scope bundle. |
| POST | `/records/import` | Private Knowledge | Import bundle, up to 1 MiB. |
| POST | `/proposals/{proposalId:guid}/promote` | Private Knowledge; existing binding and owner effect checks | Promote Proposal. |
| POST | `/proposals/{proposalId:guid}/reject` | Private Knowledge | Reject Proposal. |
| GET | `/context` | Private Knowledge | Compile context using `q`, `maxItems`, and `maxTokens`. |

All writes require one valid `Idempotency-Key` header. Reads do not.

| Method | Native-only full path | Auth | Purpose |
| --- | --- | --- | --- |
| GET | `/internal/accepted-effects/{receiptId:guid}` | Current `WriteProjects` authority, exact receipt actor/tenant/binding | Read accepted-effect receipt. |
| GET | `/internal/projects/{projectId}/runs/{runId}/accepted-effects/{receiptId:guid}` | Same authority plus exact route scope | Read scoped receipt. |

See [Knowledge and Memory](../architecture/knowledge-memory.md).

## Events & Sessions

Source: `services/events-and-sessions/Agentweaver.EventsAndSessions/`.

### Journal

Native-only prefix: `/internal/sessions`.
All routes require Journal authority and exact project/run claims.

| Method | Suffix | Purpose |
| --- | --- | --- |
| POST | `/{sessionId}` | Create session and persist provider binding. |
| POST | `/{sessionId}/events` | Append typed event; generic writes cannot bypass trusted-writer requirements. |
| POST | `/{sessionId}/fork` | Create explicit-event fork after Orchestrator admission. |
| POST | `/{sessionId}/policy-evaluations` | Fetch, validate, and append immutable policy receipt; stores new records under a derived journal `event_id` while retrying legacy raw rows at their original `event_id`, and returns the logical `receiptId` and `position`. |
| GET | `/{sessionId}/events` | Replay bounded event page. |
| GET | `/{sessionId}/events/live` | Stream bounded NDJSON deliveries. |

| Method | Native full path | Auth | Purpose | Gateway full path |
| --- | --- | --- | --- | --- |
| GET | `/internal/projects/{projectId}/runs/{runId}/events` | Journal | Replay committed run journal. | `/api/v1/projects/{projectId}/runs/{runId}/events` |
| GET | `/internal/projects/{projectId}/runs/{runId}/project-history/events` | Read | Read run activity with current project read authority and tenant ownership checks. | `/api/v1/projects/{projectId}/runs/{runId}/history/events` |
| GET | `/internal/projects/{projectId}/runs/{runId}/events/live` | Journal | Native NDJSON stream. | No; Gateway SSE uses replay instead |
| GET | `/internal/projects/{projectId}/runs/{runId}/sessions-provider-binding` | Exact bound `ReadRunSelection` authority and current provider | Read immutable Sessions pin. | No |
| GET | No native SSE route | Exact run bearer and current Gateway/owner access checks | SSE over committed replay pages. | `/api/v1/projects/{projectId}/runs/{runId}/events/live` |

### Historical turn text

`GET /api/v1/projects/{projectId}/runs/{runId}/sessions/{sessionId}/turns/{eventId}`
returns `{ eventId, identity, text }` from the existing Events material owner.
Use the event and session identities from a committed `turn` event. The native
route is `GET /internal/sessions/{sessionId}/turns/{eventId:guid}`.

The caller needs an exact run-bound bearer and current project read authority.
The owner rechecks authority after reading stored bytes. Responses use
`Cache-Control: no-store`. Missing history returns 404; lost access returns 403.
The route reads only turn text. It does not accept a material kind or expose
object keys, runtime configuration, SDK cache, or remote-tool results.

### Material, messages, and accepted facts

The following routes are native-only. Runtime/material routes recheck current Projects,
Orchestrator, and provider state. Trusted peer checks are additional to bearer
authentication where configured.

| Method | Full path | Auth | Purpose |
| --- | --- | --- | --- |
| POST | `/internal/runtime/resume/configuration` | Runtime | Resolve private resume configuration. |
| POST | `/internal/sessions/{sessionId}/runtime-configuration` | Runtime; accepted configuration binding | Store private runtime configuration material. |
| POST | `/internal/sessions/{sessionId}/material` | Runtime; typed current material admission | Append typed turn/tool/cache material. |
| GET | `/internal/sessions/{sessionId}/material/{eventId:guid}/{kind}` | Runtime; material-specific current read authority | Read exact typed material. |
| POST | `/internal/sessions/{sessionId}/remote-tool-results` | Runtime; trusted reviewed-result producer/proof | Store private reviewed remote tool result. |
| POST | `/internal/sessions/{sessionId}/remote-tool-results/read` | Runtime; exact reviewed-call proof | Read private reviewed result. |
| POST | `/internal/sessions/{sessionId}/produced-run-captures/{captureId}` | Journal and Source Control proof | Admit produced output package. |
| GET | `/internal/sessions/{sessionId}/produced-run-captures/events/{eventId:guid}` | Journal and current capture authority | Read captured output by event. |
| POST | `/internal/project-facts/accepted-effects` | Bearer and current Knowledge accepted-effect receipt | Admit project accepted-effect fact. |
| POST | `/internal/addressed-messages/admit` | Journal and current Orchestrator route admission | Admit owner-routed message. |
| POST | `/internal/addressed-messages/projects/{projectId}/runs/{runId}/sessions/{sessionId}/claim` | Journal; current recipient fence | Claim next message. |
| POST | `/internal/addressed-messages/projects/{projectId}/runs/{runId}/sessions/{sessionId}/messages/{messageId:guid}/present` | Journal; exact claim and owner admission | Mark presented. |
| POST | `/internal/addressed-messages/projects/{projectId}/runs/{runId}/sessions/{sessionId}/messages/{messageId:guid}/acknowledge` | Journal; exact claim and owner admission | Acknowledge delivery. |

### Native usage

These routes are registered when `EventsAndSessions:RuntimeUsage:Enabled` is
true. They require exact bound `ReadRunSelection` authority; write/admission
routes additionally validate current immutable runtime source evidence.

| Method | Native full path | Purpose | Gateway full path |
| --- | --- | --- | --- |
| POST | `/internal/projects/{projectId}/runs/{runId}/usage/copilot-run-admission` | Admit Copilot run cost binding. | No |
| POST | `/internal/sessions/{sessionId}/usage-receipts` | Admit reference-only source receipt. | No |
| POST | `/internal/runtime/sources/{runtimeInstanceId:guid}/cost-preflight` | Check current pinned cost source. | No |
| GET | `/internal/projects/{projectId}/runs/{runId}/usage` | Read persisted run usage totals. | `/api/v1/projects/{projectId}/runs/{runId}/usage` |
| POST | `/internal/projects/{projectId}/runs/{runId}/usage/copilot-cost-snapshot` | Read current Copilot cost snapshot. | No |
| POST | `/internal/projects/{projectId}/runs/{runId}/usage/spend-evidence` | Read bounded spend evidence for the exact project and run. | No |

See [events](./events.md) for wire shapes and
[Events & Sessions](../architecture/events-sessions.md) for admission rules.

## Environment

Source: `services/environment/Agentweaver.Environment/`.
These are native owner routes, not Gateway or first-party MCP operations.

### Lifecycle and egress

| Method | Full path | Auth | Purpose |
| --- | --- | --- | --- |
| POST | `/api/projects/{projectId}/runs/{runId}/environments` | Environment write and `ReadRunSelection` | Enroll Environment owner state. |
| POST | `/api/projects/{projectId}/runs/{runId}/environments/{environmentId}/release` | Environment write and `ReadRunSelection` | Release fenced owner state. |
| GET | `/api/projects/{projectId}/runs/{runId}/environments/{environmentId}/lifecycle` | Environment read | Inspect lifecycle. |
| POST | `/api/network-egress/apply` | Environment write and `ReadRunSelection` | Apply accepted egress intent. |
| POST | `/api/network-egress/verify` | `WriteProjects` and `ReadRunSelection` | Read-only verification of the exact Environment fence, policy generation, and authorized selection revision. |
| POST | `/api/network-egress/revoke` | Environment write | Revoke owned policy. |
| POST | `/api/network-egress/reconcile` | Environment write and `ReadRunSelection` | Reconcile recorded uncertain effect. |
| POST | `/internal/provider-lifecycle/reports` | Bearer | Returns `503 environment_provider_lifecycle_unavailable`; report ingestion is not implemented. |

### Workspace volumes

For invocation-bound Environment creation, use the authenticated
[internal Environment creation routes](../architecture/environment-sandbox.md#p1-invocation-bound-creation),
not the public routes below. They require exact run-bound `ReadRunSelection`,
a current Core invocation binding, and retained Environment/volume creation
links. They do not grant run-bound callers public `WriteProjects` authority.
`p1Binding` contains the exact expected invocation IDs, receipt and selection
hashes, root session, and execution fence. Missing or changed evidence fails
closed before new creation mutations; no fallback to ordinary creation occurs.

Prefix:
`/api/projects/{projectId}/runs/{runId}/environments/{environmentId}/workspace-volumes`.
GET uses Environment read authority. Writes use Environment write authority and
`ReadRunSelection`; flush also validates the trusted runtime and exact Workspace
generation.

| Method | Suffix | Purpose |
| --- | --- | --- |
| GET | `/{volumeId}` | Inspect volume. |
| POST | `/{volumeId}` | Create volume owner record. |
| POST | `/{volumeId}/provision` | Provision selected resource. |
| POST | `/{volumeId}/replace` | Replace exact resource generation. |
| POST | `/{volumeId}/bind` | Bind volume. |
| POST | `/{volumeId}/unbind` | Unbind volume. |
| POST | `/{volumeId}/release` | Release eligible resource. |
| POST | `/{volumeId}/flush` | Verify trusted durable flush. |
| POST | `/cleanup/retry` | Retry recorded cleanup. |
| POST | `/cleanup/{sourceReplaceOperationId:guid}/reconcile` | Reconcile exact old-resource cleanup. |

### Sandbox and BuildTest

Prefix: `/api/projects/{projectId}/runs/{runId}/environments/{environmentId}/sandbox`.
Except for the two placement projections, every route below requires Environment
write authority and `ReadRunSelection`, including GET inspection routes.
BuildTest also validates accepted checkpoint/command evidence and the current
Sandbox, network, and Workspace binding.

| Method | Suffix | Auth | Purpose |
| --- | --- | --- | --- |
| POST | `/provision` | Environment write and `ReadRunSelection` | Provision exact accepted Sandbox lease. |
| GET | `/` | Environment write and `ReadRunSelection` | Inspect lease at requested network-policy generation. |
| GET | `/v1/placement` | Environment write | Read actor-safe placement. |
| GET | `/v1/internal/placement` | Exact run-bound `ReadRunSelection` | Read run-bound placement. |
| GET | `/v1/operations/{operationId:guid}/provider-attempts` | Environment write and `ReadRunSelection` | Inspect provider attempt evidence. |
| GET | `/v1/late-resource-cleanups` | Environment write and `ReadRunSelection` | Inspect late-resource cleanup. |
| GET | `/build-test/binding-preparation` | Environment write and `ReadRunSelection` | Read accepted command binding preparation. |
| POST | `/build-test/commands` | Environment write and `ReadRunSelection` | Dispatch accepted BuildTest command. |
| GET | `/build-test/commands/{operationId:guid}` | Environment write and `ReadRunSelection` | Read command operation. |
| POST | `/build-test/commands/{operationId:guid}/reconcile` | Environment write and `ReadRunSelection` | Reconcile command. |
| GET | `/build-test/commands/{operationId:guid}/workspace-capture` | Environment write and `ReadRunSelection` | Read verified Workspace output capture. |
| POST | `/build-test/commands/{operationId:guid}/workspace-capture/acknowledge` | Environment write and `ReadRunSelection` | Acknowledge capture. |
| POST | `/abandon` | Environment write and `ReadRunSelection` | Abandon eligible lease. |
| POST | `/reconcile` | Environment write and `ReadRunSelection` | Reconcile uncertain Sandbox effect. |

### Runtime bootstrap

Prefix:
`/internal/projects/{projectId}/runs/{runId}/environments/{environmentId}/coordination/sessions/{sessionId}/runtime-bootstrap/profiles/{profileId}`.
All routes use Runtime authority and current Environment placement/profile checks.

| Method | Suffix | Purpose |
| --- | --- | --- |
| GET | Empty | Read bootstrap placement context. |
| GET | `/readiness` | Read measured readiness context. |
| GET | `/pod-observation` | Read exact current Pod identity and configuration only; incomplete or mismatched observations return `409`. Not invocation ownership or mounted-storage proof. |
| GET | `/workspace` | Read exact Workspace context. |
| POST | `/resolve` | Resolve current registered bootstrap profile. |

The Pod observation route uses the same current run-bound Projects authority,
Core session context, profile checks, and owner-locked lease as readiness.
It returns only `SandboxPodObservation`, not provider options, recovery
descriptors, credentials, or the full readiness context, with
`Cache-Control: no-store`. See [Pod configuration observations](../architecture/environment-sandbox.md#pod-configuration-observations)
for identity fields and the actual-versus-configured evidence boundary.

Native-only prefix: `/internal/runtime`. All routes use Runtime authority.

| Method | Suffix | Purpose |
| --- | --- | --- |
| POST | `/resume/prepare` | Prepare retained Workspace resume. |
| POST | `/resume/verify` | Verify resumed Workspace. |
| POST | `/resume/bootstrap` | Deliver resume bootstrap or state-loss receipt. |
| POST | `/v1/activate` | Activate registered runtime. |
| POST | `/bootstrap/deliver` | Deliver owner nonce to configured host. |
| POST | `/suspend/resolve` | Resolve trusted suspend and flush state. |
| POST | `/suspend/release-placement` | Release exact suspended placement. |

### Remote MCP connections

Prefix: `/api/projects/{projectId}/remote-mcp/connections`.
Reads require current `ReadProjects`; mutations require current `WriteProjects`.
These use bearer-authenticated current Projects authority and revision checks.

| Method | Suffix | Purpose |
| --- | --- | --- |
| GET | Empty | List connections. |
| POST | Empty | Create connection configuration. |
| GET | `/{connectionId:guid}` | Read current connection. |
| GET | `/{connectionId:guid}/configurations/{configurationRevision:long}` | Read exact configuration revision. |
| PUT | `/{connectionId:guid}/identity-binding` | Attach revisioned Identity binding. |
| PUT | `/{connectionId:guid}` | Update connection configuration. |
| POST | `/{connectionId:guid}/enable` | Enable connection. |
| POST | `/{connectionId:guid}/disable` | Disable connection. |
| DELETE | `/{connectionId:guid}` | Tombstone connection. |

| Method | Full path | Auth | Purpose |
| --- | --- | --- | --- |
| POST | `/internal/remote-mcp/current-call/verify` | Runtime; trusted service and reviewed-call binding | Verify current call authority. |
| POST | `/internal/remote-mcp/current-call/dispatch` | Runtime; trusted Orchestrator peer and current-call proof | Validate request, then return `503 remote_mcp_native_transport_unavailable`. |

See [Environment Sandbox](../architecture/environment-sandbox.md),
[Environment egress](../architecture/environment-egress.md), and
[Remote MCP connections](../architecture/remote-mcp-connections.md).

## Identity Broker

Source: `services/identity/Agentweaver.Identity.Broker/`.
The Gateway BFF tables above also list the exact native Copilot and Remote MCP
connection prefixes. Those native endpoints use bearer validation and current
owner-scope authorization, not browser local cookies.

### OAuth and diagnostics

| Method | Full path | Auth | Purpose |
| --- | --- | --- | --- |
| GET | `/` | Public | Redirect to `/.well-known/openid-configuration` with HTTP 302. |
| GET | `/connect/authorize` | Registered OAuth client request; local session or external challenge | Start PKCE authorization and consent. |
| GET | `/connect/authorize/resume` | Local session and one-use resume handle | Resume saved authorization. |
| POST | `/connect/consent` | Browser; exact pending consent | Approve or decline requested scopes. |
| POST | `/connect/token` | OAuth grant/client/PKCE validation | Exchange code or refresh token; recheck authority. |
| GET | `/diagnostics/whoami` | Bearer | Read authenticated subject and scopes. |
| POST | `/secrets/redeem` | Bearer; exact current grant, purpose, actor, project/run, and SecretRef | Redeem authorized secret version. |

The identity middleware also serves its configured OAuth/OIDC metadata and
external identity-provider callback. These middleware paths are not new product
REST endpoints. See [Identity and secrets](../architecture/identity-secrets.md)
for registration and authentication configuration.

### Direct Repo App browser surface

Prefix: `/auth/github/repo-app`. Registered when the Repo App browser integration
is configured. These routes differ from the Gateway bearer BFF.
The browser lists repositories directly from Identity Broker and creates a
selection using the discovered `installationId` and `repositoryId`. The POST
uses the local session cookie and an antiforgery token from `/csrf`, sent in
`X-CSRF-TOKEN`; it returns a short-lived selection code for the Gateway request.

| Method | Suffix | Auth | Purpose |
| --- | --- | --- | --- |
| POST | `/connect` | Browser; antiforgery form | Start user authorization. |
| POST | `/install` | Browser; antiforgery form | Start App installation setup. |
| GET | `/callback` | State and transaction cookie | Complete user authorization. |
| GET | `/csrf` | Browser | Issue antiforgery token. |
| GET | `/status` | Browser | Read connection and local credential readiness. |
| POST | `/disconnect` | Browser; CSRF and expected connection revision | Disconnect local connection. |
| GET | `/repositories` | Browser | Read installation/repository metadata. |
| POST | `/selection` | Browser; session cookie, CSRF, and current connection revision | Exchange installation and repository IDs for a short-lived selection code. |

Native `POST /internal/source-control/github-app/installations/token` requires
current bearer/grant and accepted Source Control binding. It mints a
repository-scoped installation token inside Identity. It is not a browser route.

### Runtime credentials

Native-only prefix: `/internal/runtime`.
All routes use Runtime authority, exact current actor/tenant, and the
operation's purpose-bound credential or owner grant. Registration is conditional
on the runtime credential composition.

| Method | Suffix | Purpose |
| --- | --- | --- |
| POST | `/model-session/grant` | Issue current runtime model grant. |
| POST | `/model-session/verify` | Revalidate model credential receipt. |
| POST | `/model-session/redeem` | Redeem owner-authorized model credential. |
| POST | `/bootstrap/request` | Request bootstrap delivery. |
| POST | `/bootstrap/verify-pending` | Verify pending Configure proof. |
| POST | `/bootstrap/consume` | Consume Configure nonce. |
| POST | `/bootstrap/exchange` | Exchange current bootstrap proof. |
| POST | `/source/verify` | Verify source credential proof. |
| POST | `/source/rotate` | Rotate source credential. |
| POST | `/source/revoke` | Revoke source credential. |

## AgentHost

The service entry is `services/agenthost/Agentweaver.AgentHost/Program.cs`.
Mappings are in `packages/Agentweaver.AgentRuntime/RuntimeAgentHostEndpoints.cs`.

The first three paths are configuration-derived. Let `configure.AbsolutePath`
be the path of the host's registered `ConfigureEndpoint`; no fixed value is
implied here. Protected calls require a current bearer for that configure
audience and matching request scheme/authority, then exact runtime proof checks.

| Method | Path expression or literal | Auth | Purpose |
| --- | --- | --- | --- |
| POST | `configure.AbsolutePath` | Runtime | Receive bootstrap nonce. |
| POST | `configure.AbsolutePath + "/activate"` | Runtime | Configure native session. |
| POST | `configure.AbsolutePath + "/resume-state"` | Runtime | Read private resume bootstrap state. |
| POST | `/runtime/v1/refresh` | Runtime | Refresh host session proof. |
| GET | `/runtime/v1/projects/{projectId}/hosted-model-reasoning-catalog` | Authenticated project caller | Read live hosted levels by model reference with project and binding revisions; `no-store`. |
| POST | `/runtime/v1/turns/fixed-credit-denials/read` | Runtime | Read fixed-credit guard evidence. |
| POST | `/runtime/v1/turns/fixed-credit-denials/select-current` | Runtime | Select the unique complete current fixed-credit guard/no-send pair from the runtime-instance locator; zero or multiple matches return no pair. |
| POST | `/runtime/v1/turns/denials/read` | Runtime | Read native denial evidence. |
| POST | `/runtime/v1/turns/numeric-limit-denials/read` | Runtime | Read one persisted Orchestrator numeric-limit denial for the current registration and attempt; missing receipt is not success. |
| GET | `/runtime/v1/readiness` | Runtime | Read current authenticated readiness. |
| GET | `/runtime/v1/readiness/evidence` | Runtime | Read current Host/Environment Pod identity and read-only Linux workspace mount evidence. Does not bind invocation ownership or prove storage isolation. |
| POST | `/runtime/v1/a2a/message:send` | Runtime | Admit native turn/message send. |
| POST | `/runtime/v1/suspend` | Runtime | Suspend with trusted Workspace handling. |
| POST | `/runtime/v1/workspace/resume` | Runtime | Verify retained Workspace resume. |
| GET | `/health/live` | Public | Process liveness. |
| GET | `/health/ready` | Public | Measured host readiness; `503` on startup or owner failure. |

See [AgentHost](../architecture/agenthost.md).

## MCP

`services/mcp/Agentweaver.Mcp/Program.cs` maps authenticated `/mcp` through the
MCP SDK. It also maps public protected-resource metadata at the audience-derived
path and public `GET /health/live` and `GET /health/ready`.
See [MCP tools](./mcp-tools.md) for transport, scopes, tool arguments, and results.

## Shared health routes

Projects & Config, Knowledge, Events & Sessions, Environment, Orchestrator, and
Identity each map anonymous `GET /health/live` and `GET /health/ready`.
Their readiness handlers inspect their configured owner database. This is not
an end-to-end product check. Gateway and MCP report host availability; AgentHost
has separate measured readiness as listed above.

The Web host maps its own health routes and SPA/static paths. See
[web host reference](./web.md#host-health).

## Platform component owner routes

Events & Sessions, Environment, Knowledge, Orchestrator, and Identity Broker
each map `GET /internal/platform/components` only when
`PlatformComponents:ServiceAuthentication` is configured. The route accepts only
a service token for the private audience whose `sub` claim equals the configured
Projects caller subject. It returns the owner's areas with `Cache-Control:
no-store`, and it's not in the Gateway OpenAPI document. Projects calls these
routes for `GET /api/platform/components`. See
[Platform components](../guide/platform-components.md).

## Registration and implementation boundaries

- Optional native routes depend on host composition. A public Gateway mapping
  does not enable an absent owner route.
- Native Source Control capture/file routes are not Gateway-produced-file APIs.
- Environment provider lifecycle ingestion and Remote MCP native dispatch
  explicitly return unavailable responses as listed above.
- No generic filesystem, arbitrary upstream, or unversioned 0.x `/api` proxy is
  added by the Gateway.
- Gate approval, provider selection, process readiness, and accepted requests
  report different facts. None substitutes for completed runtime execution.
