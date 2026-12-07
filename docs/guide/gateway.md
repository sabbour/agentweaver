# Use the Gateway

`Agentweaver.Gateway` is the .NET HTTP entry point for the browser and native
.NET CLI. It exposes a finite, versioned API and delegates
requests to Projects & Config, Orchestrator, Knowledge, Events, and the
Identity Broker. An optional per-Sandbox AgentHost owner serves live hosted
reasoning choices. It is not an arbitrary upstream proxy: callers cannot
choose owner URLs or supply owner identity headers.

This article describes the checked-in host. Source code and Kubernetes
manifests do not establish that the Gateway, its owners, or a public endpoint
are deployed or available. Product MCP is not a supported client surface.
Outbound Remote MCP connections are separate; see
[List Remote MCP connections](#list-remote-mcp-connections).

## Before you begin

To make a live request, you need a deployed Gateway, its required owner
services, and a Broker-issued access token for a registered client. The client
must use the configured HTTPS issuer and audience. To build or inspect the
source contract, use the .NET 10 SDK selected by `global.json`.

## Understand request authorization

The versioned HTTP API uses the `/api/v1` prefix. The Gateway publishes its
route contract at `GET /openapi/v1.json`. The document describes supported
routes, request and response schemas, owners, bearer security, and the Events
server-sent events (SSE) response.

For a product API request, the Gateway validates the Identity Broker issuer,
token signature, lifetime, and configured audience. It forwards the original
bearer token to the owning API. The owner then checks current membership,
roles, project or run bindings, and operation-specific permissions. A valid
Gateway token does not replace an owner authorization check.

The optional `X-Agentweaver-Tenant` header is a tenant selector, not an
identity, role, or permission claim. The Gateway forwards it only on routes
that allow the selector. The owner validates it and checks current authority.
The authorization-context endpoint returns advisory information for a client;
it is not a permission grant and is not safe to cache as an authorization
decision.

## Call a Gateway API operation

1. Read `GET /openapi/v1.json` to find a supported route, its owner, and its
   request and response contract.
2. Obtain an access token from the Identity Broker for a registered client.
3. Send the request to the exact versioned route with the bearer token. Send
   `X-Agentweaver-Tenant` only when that route allows the selector.
4. Check the owning service's response. A Gateway-accepted request does not
   prove that an asynchronous operation completed.

The Board can preview and promote a run's confirmed work plan. The preview
route reads the current plan without changing the backlog. The Board sends the
promotion request only after the user confirms. These routes are not MCP
tools. See [Plan promotion and task origin](../reference/api.md#plan-promotion-and-task-origin)
for the request, response, and conflict details.

To replace a coordinator root Host, use the Orchestrator coordination routes in
the [HTTP API reference](../reference/api.md#coordination). Reuse the same
operation ID and request after an uncertain result. Read the saved operation
until it reaches a terminal state; `pending` and `cleanup_pending` do not mean
that replacement is complete.

To dispatch a confirmed task WorkPlan, use the public
`dispatchCoordinatorExecution` operation. The Gateway forwards the run-bound
request to Orchestrator, which owns dispatch and task-completion evidence. See
[dispatch completion and startup readback](../reference/api.md#dispatch-completion-and-startup-readback)
for the request and response contract.

Project-wide Knowledge search uses
`GET /api/v1/projects/{projectId}/knowledge/records`. Use a Broker token that
is not bound to a run. The Knowledge owner checks current effective
`AccessPrivateKnowledge` for the project or its tenant, then reads existing
Memory selections through the private Knowledge-selection route. This search
does not require `ReadRunSelection`. Run-scoped create and update operations
continue to use the run-and-agent routes.

## Discover Environment recovery operations

The Gateway exposes Environment discovery and recovery through the versioned
API. These routes always use the configured Environment owner. The Gateway
forwards the validated bearer token and, when allowed, the tenant selector.
Environment checks current authority and generation fences for each request.
Callers cannot choose an owner URL or provide owner identity headers.

Use the [HTTP API reference](../reference/api.md#environment-discovery-and-recovery)
for the route table, required authority, pagination limits, and recovery request
contracts. The Gateway does not expose these routes as MCP tools.

To read stored attributed outbound traffic for one run, call
`GET /api/v1/runs/{runId}/egress` (`readRunEgress`). Gateway sets
`Cache-Control: no-store` before authentication and forwards the caller bearer
and optional `X-Agentweaver-Tenant` header to Orchestrator, which resolves a
single visible run and forwards the request to Environment. See
[Read stored run egress](../architecture/environment-egress.md#read-stored-run-egress)
and [Run egress](../reference/api.md#run-egress).

## Configure the Gateway

Set the following configuration before you start the host:

| Setting | Requirement |
| --- | --- |
| `Identity:Issuer` | HTTPS issuer for the Identity Broker. |
| `Identity:Audience` | HTTPS audience expected by the Gateway. |
| `Gateway:Owners:Projects` | HTTPS service root for Projects & Config. |
| `Gateway:Owners:Orchestrator` | HTTPS service root for Orchestrator. |
| `Gateway:Owners:Knowledge` | HTTPS service root for Knowledge. |
| `Gateway:Owners:Events` | HTTPS service root for Events. |
| `Gateway:Owners:IdentityBrokerAddress` | HTTPS service root for the Identity Broker. |
| `Gateway:Owners:Environment` | Optional HTTPS service root for Environment. Without it, Environment routes return 503 `owner_not_configured`. |
| `Gateway:Owners:AgentHost` | Optional HTTPS service root for AgentHost. Without it, live hosted reasoning catalog requests return 503 `owner_not_configured`. |
| `Gateway:WebOrigin` | The Web application's exact HTTPS origin, for example `https://portal.<managed-domain>`. |
| `Gateway:OwnerRequestTimeoutSeconds` | Finite timeout from 1 through 120 seconds. The default is 15 seconds. |

The `readRunStatus` and `readSessionStatus` owner requests use at least
60 seconds: the deadline is the greater of the configured
`Gateway:OwnerRequestTimeoutSeconds` value and 60 seconds. This route-specific
floor allows the live readiness relay to finish without changing the
operator-configured default for other routes. Caller cancellation and existing
`owner_timeout` responses remain unchanged.

`dispatchCoordinatorExecution` uses a separate ten-minute deadline because
Orchestrator waits for child execution before it returns.

Service addresses must be HTTPS roots. The Gateway rejects insecure or
non-root owner addresses and does not follow redirects.

## Configure browser access

Set `Gateway:WebOrigin` to the Web application's exact origin. Do not use a
wildcard, URL path, credentials, query, or fragment. The Gateway handles
preflight requests before authentication and applies route-specific allow lists
for origins, methods, and headers. Most Gateway browser policies do not allow
credentials. The Copilot connection BFF is the exception: it allows
credentials for its callback cookie, only `GET` and `POST`, and only the
`Authorization`, `Accept`, `Content-Type`, and `X-Agentweaver-Tenant` headers.
The versioned API, OpenAPI, and run-bound GitHub App installation policies do
not allow credentials.

The Identity Broker's direct Repo App browser endpoints have a separate,
credentialed CORS policy. Configuring `Gateway:WebOrigin` does not configure
the Broker's policy.

To read the current actor, tenant selection, and effective authority, call
`GET /api/v1/authorization/context`. The endpoint forwards the validated
bearer token and optional tenant selector to Projects & Config, validates the
owner response, and returns it with `Cache-Control: no-store`. Treat the
response as current display context, not a grant. Owners recheck authorization
for each protected operation.

An unbound current PlatformAdmin with `api.read` can read the Projects database
namespace through `GET /api/v1/authorization/target-context`. The Gateway
forwards the same bearer and optional tenant selector, validates the response,
and returns a no-store context. Projects rechecks authority and the namespace
pin when a client later creates a reference-bearing Draft. Keep reference
traffic fenced until every reachable Projects owner enforces the pin and the
Gateway forwards it.

## Read project configuration choices

Use
`GET /api/v1/projects/{projectId}/configuration/choices` to read the current
model references, supported reasoning efforts, and platform provider choices
for project settings and run selection. The route forwards the bearer token
and optional tenant selector to Projects & Config. The owner checks current
project read authority and tenant/project scope. The request accepts no query
parameters, and the Gateway returns the owner response with
`Cache-Control: no-store`.

The response is an eligibility and selection view, not a provisioning result.
It does not fetch credentials, create resources, make a live model call, or
guarantee that an upstream provider is available. Accepted run selections
remain immutable; a later project setting change does not rewrite an active
run's selection.

When the deployment supplies the read-only model-binding copy, the `models`
block reports `state: "available"` with the copy's `bindingsRevision`. Each
entry in `choices` is an enabled binding with its `reference`, `sourceMode`
(`byok` or `hostedCopilot`), `reasoningEffortSource`, and `reasoningEfforts`.
For a BYOK binding, `reasoningEffortSource` is `modelBinding` and
`reasoningEfforts` lists the configured levels. For a hosted binding,
the owner reports recent levels published by AgentHost as
`reasoningEffortSource: "hostedModelCatalog"`. A missing or expired
publication uses `reasoningEffortSource: "verifiedAtRunStart"` with an empty
`reasoningEfforts` array. Publications are scoped to the current actor,
project, connection, and model-binding revision, expire after 24 hours, and
cannot replace a newer verification with a delayed older one. AgentHost reads
the live SDK catalog with the hosted credential and sends only the verified
levels and binding metadata to Projects & Config; the hosted credential and
model ID are not included. The runtime checks the requested level against the
live catalog whenever a run starts. The v1 vocabulary is `none`, `minimal`,
`low`, `medium`, `high`, and `xhigh`; each model lists only its configured or
verified levels. Disabled bindings are not listed. Choices never contain model
IDs, provider settings, or credential references, and the owner does not
add choices from saved values or a fixed list.

When the copy is absent, `models` reports `state: "unavailable"` with
`unavailableReason: "model_capability_catalog_unavailable"`, a null
`bindingsRevision`, and empty `choices`. A malformed copy stops the service at
startup instead of producing a partial list. In both states,
`savedReferences` lists model references already saved in platform or project
configuration; saved does not mean eligible. The runtime checks each
reference when a run starts.

Projects can override model configuration only. Provider choices for
non-model platform components are selected by platform configuration and are
read-only in project settings. Configuration writes must send empty
`providerOverrides` and `orderedProviderOverrides` arrays; any non-empty value,
including an unchanged copy of a stored value, returns
`400 project_provider_override_unsupported`. Historical stored values are kept
on the new revision, reported as ignored, and not used for new provider
resolution; they are not silently migrated or deleted. The owner reports
unavailable catalog or runtime states explicitly rather than choosing a
different provider.

## Read live hosted reasoning levels

Use
`GET /api/v1/projects/{projectId}/configuration/hosted-model-reasoning-catalog`
to read current hosted reasoning levels for the enabled model references.
Gateway forwards the bearer and tenant selector to the optional AgentHost
owner. AgentHost checks the current project configuration and choices, obtains
the caller-owned hosted connection through Identity, and reads the live SDK
catalog. Identity returns the short-lived token only to AgentHost; Gateway,
Projects & Config, and the browser never receive it.

The response maps results by model reference and includes the project
configuration revision and model-binding revision. A missing connection,
unavailable SDK list, or missing model is reported with an explicit
`unavailable` state. The route has no query parameters and returns
`Cache-Control: no-store`. If the AgentHost owner is not configured, Gateway
returns `503 owner_not_configured`. Project Settings does not call this live
route. It reads recent AgentHost-published levels from the Project choices
response. If no recent publication is available, Settings shows no generic
levels, and AgentHost still verifies a selected effort when a run starts.

## Read project and Skill data

The Gateway forwards Skills and marketplace operations to Projects & Config.
The owner reads and validates selected Skill content; the Gateway does not
upload source files for marketplace selection.

Use these routes to browse and select Skills:

- `GET /api/v1/projects/{projectId}/skills` reads paginated inventory metadata.
  It accepts `cursor` and `pageSize`; the owner defaults the page size to 25
  and accepts values from 1 through 50. The opaque cursor uses keyset order,
  by skill ID in C collation, ascending, then revision descending. This is
  not a snapshot across pages. Repeated or unknown query keys, invalid
  cursors, and page sizes outside 1 through 50 return the owner's `400`
  response. The owner requires current `api.read` and `projects.admin`
  authority, active tenant membership, and TenantAdmin or project Owner
  authority. The owner permits archived projects and rechecks authority after
  the read. The Gateway returns the owner's status and body with
  `Cache-Control: no-store`.
- `POST /api/v1/projects/{projectId}/skill-marketplaces/sources/{sourceId}/preview`
  accepts `expectedSourceRevision`, `resolvedCommitSha`, and `selectedPath`.
  The response includes validation metadata and a content digest, not the
  pinned manifest or resources.
- `POST /api/v1/projects/{projectId}/skill-marketplaces/sources/{sourceId}/import`
  accepts the same selection plus `idempotencyKey` and
  `expectedContentDigest`. Optional `skillId` and `expectedRevision` select
  an existing revision to replace. The owner reads the pinned files,
  validates them, and records their provenance. Marketplace browse requires
  `expectedSourceRevision`; selected-content preview and import reject query
  parameters.
- Inline Skill preview and import request bodies are limited to 3 MiB.
  The Gateway buffers every explicitly bounded route before contacting its
  owner, including these skill-content routes and requests without
  `Content-Length`. Oversized requests return `413` with
  `request_body_too_large` and are not forwarded.
  Marketplace-selected preview and import use the same request-body limit.

The owner remains authoritative for permission checks, revision validation,
content validation, and persistence. A returned Skill assignment or inventory
record does not prove that a runtime loaded the Skill. The current public API
does not provide actor-safe runtime-loaded status.

## List project runs

Use `GET /api/v1/projects/{projectId}/runs` to list a project's runs without
knowing a run ID. The Gateway forwards the request to the Orchestrator owner
and returns its status and body with `Cache-Control: no-store`.

- `pageSize` defaults to 25 and accepts 1 through 100.
- `state` filters by a comma-separated list of derived states, or by the
  `open` (`idle`, `active`, `blocked`) and `terminal` aliases.
- `startedBy=me` filters to runs accepted by the caller's exact issuer and
  subject. The Sessions page uses this filter.
- `cursor` continues from the previous page's `nextCursor`. Send the same
  `state`, `startedBy`, and `pageSize` values with it. When `startedBy=me`,
  the cursor is also bound to the caller identity.
- Items are ordered by creation time, newest first. Pages are not a snapshot;
  a run created after the first page is not repeated.

The owner checks the caller's current project or tenant read permission with
Projects & Config. A run-bound token sees only its own run. The list reads
persisted run records only. Saved run requests supply `title`, `goal`, and
`workflowId`. `needsInputCount` counts durable pending decision gates; metadata
can be `null` when an older or non-interactive run has no saved request.

## List project issues and pull requests

Use `GET /api/v1/projects/{projectId}/source-control/issues` and
`GET /api/v1/projects/{projectId}/source-control/pull-requests` to fill issue
and pull request pickers. The Gateway forwards each request to the Orchestrator
owner and returns its status and body with `Cache-Control: no-store`. Both
lists read stored Agentweaver data. They don't call the source control provider.

- `pageSize` defaults to 25 and accepts 1 through 100.
- `cursor` continues from the previous page's `nextCursor`. Send the same
  `state` and `pageSize` values with it.
- `state` defaults to `open`. Issues also accept `closed` and `all`. Pull
  requests also accept `closed`, `merged`, and `all`.

The issue list returns issues that periodic issue sync linked to backlog tasks.
It needs project or tenant read permission and rejects run-bound tokens. Items
don't include an issue URL or author, because the backlog doesn't store them.

The pull request list returns pull requests that the project's runs created or
reused. It needs the same permission as the run list. It isn't a complete
history: recording starts when Orchestrator migration 032 is applied, and the
response reports that time in `coverage.recordedSince`. Before migration 032 is
applied, the list returns `503 pull_request_records_unavailable` instead of an
empty list.

The Priority picker uses these lists. When pull request recording has not
started, it explains that records are unavailable instead of treating the
response as an empty list.

## Read project metrics and usage

Send `GET /api/v1/projects/{projectId}/metrics` for run counts and a daily
series. Send `GET /api/v1/projects/{projectId}/usage` for usage grouped by
model and agent. The Gateway forwards these requests to Orchestrator and
Events & Sessions, respectively. It does not aggregate the responses.

Use the same explicit `from` and `to` values for aligned intervals. Bounds
are inclusive and exclusive, respectively, and use UTC. ISO dates and
timestamps with explicit offsets are accepted. If omitted, `to` is now and
`from` is 30 days earlier. The maximum interval is 92 days. Metrics supports
only `bucket=day`; usage does not accept a bucket. Unknown or repeated query
keys return `400`.

Both routes require `api.read`, the owning service and Projects audiences,
and current project or tenant read permission. Run-bound callers see only
their own run. Responses use `Cache-Control: no-store`. Reads do not change
stored data.

Read the [metrics definitions](../reference/api.md#project-metrics-and-usage)
before comparing the current dashboard with the 0.x dashboard. Run success uses
completed runs, not agent dependencies. Usage retains unknown values and
separate cost units.
These routes do not price usage or change budgets. Cross-project overview
is out of scope.

## Search Azure Retail model prices

Send `GET /api/v1/projects/{projectId}/model-pricing/azure-retail` with
required `region` and `search` query values. The Gateway forwards the request
to Events & Sessions. Events asks Projects & Config to check the caller's
current role on every request before it searches the fixed Azure Retail
endpoint.

The caller needs `api.read` and either current PlatformAdmin authority or
current Owner authority on the project in the path. Project-bound tokens must
name the same project. Events rejects run-bound tokens. The response uses
`Cache-Control: no-store`.

`region` accepts 1 to 64 ASCII letters or digits. `search` accepts 1 to 64
ASCII letters, digits, periods, hyphens, or spaces. The response includes the
region, source URL, retrieval date, and matching meters. `usdPer1M` is null
when the meter does not use a supported per-token unit or base tier. Invalid
queries return `400`; denied project authority returns `403`; unavailable
Projects or Azure Retail requests return `502` or `503`.

See the [API reference](../reference/api.md#azure-retail-model-price-search)
for the response fields.

## Review project casting

Casting routes use the Projects & Config owner. The Gateway forwards the
validated bearer and optional `X-Agentweaver-Tenant` selector without granting
authority. Proposal reads require current `ReadProjects`; mutations and export
require current `WriteProjects`, including `api.read` and `projects.admin`.
Catalog reads require an authenticated bearer.

1. Read `GET /api/v1/casting/templates` or `GET /api/v1/catalog/roles`.
2. Read the current project configuration revision.
3. Send `POST /api/v1/projects/{projectId}/casting/proposals/scenario` with
   `expectedConfigurationRevision` and `templateId`. For manual selection, use
   `/proposals/manual` with `roleIds`. To supply a complete draft, use
   `/proposals` with `draft`.
4. Review the returned pending proposal. List proposals with `GET /proposals`
   and optional `limit` (1 through 100, default 50). Read or patch one at
   `/proposals/{proposalId}`; patch requires `expectedDraftRevision` and `draft`.
   Change one member's role at
   `PATCH /proposals/{proposalId}/members/{agentId}/role` with
   `expectedDraftRevision`, `roleId`, and optional `customRoleTitle`. This
   updates only the pending draft; the catalog role ID remains separate from
   its display title. A blank title is stored as `null`. Other titles are
   limited to 120 characters and cannot contain control characters.
5. Send `POST /proposals/{proposalId}/confirm` or `/reject` with
   `expectedDraftRevision`. Confirmation appends a configuration revision;
   rejection leaves configuration unchanged.

The proposal paths in steps 4 and 5 are relative to
`/api/v1/projects/{projectId}/casting`. A stale draft or base configuration
revision returns `409`. Read the latest state and review it again; do not
automatically confirm a replacement draft. Casting uses revision checks in
request bodies, not an `Idempotency-Key` header.
The owner returns `403` when the caller lacks current `WriteProjects`
authority for a casting write, including confirm, reject, and import.

### Generate a casting proposal

The **Cast a team** page also offers **Formulate** and **Analyze**. Formulate
uses a project goal and optional role preferences. Analyze uses read-only
repository signals. Both modes let you choose team size and universe and keep
the current **Augment** or **Recast** choice.

The Gateway operations are
`POST /api/v1/projects/{projectId}/casting/proposals/formulate` and
`POST /api/v1/projects/{projectId}/casting/proposals/analyze`. Each accepts a
strict, mode-specific JSON body and returns a pending proposal. The request is
bound to the current configuration revision and an accepted project run.

Send the run-bound bearer in `Authorization` and a separate, unbound
project-writer bearer in `X-Agentweaver-Project-Authorization`. Gateway checks
that both belong to the same actor and tenant and that the run bearer matches
the exact project and run. The project bearer is used only for the
Projects & Config write; Orchestrator receives only the run bearer.

Review the returned roles and charters. You can change roles or remove
members before you confirm or reject the proposal. Confirmation rechecks
current authority, the proposal draft revision, and the base configuration
revision. Until it succeeds, the live team remains unchanged.

To transfer a team, read `/casting/export` under the project path, optionally
with a positive `revision`. Send the returned transfer to `/casting/import`
with the target `expectedConfigurationRevision`. Import checks the format and
digest and stages a proposal for review. It does not apply the team. Both the
Gateway and owner limit import request bodies to 1 MiB. The Gateway checks
the complete body before forwarding, including requests without
`Content-Length`. Larger bodies return `413` without contacting the owner.
Transfer version or
team incompatibility returns `422`. These source routes do not establish
deployment. The web client uses them on **Agents** and the **Cast a team** page.

## Sync project team files with a repository

Repository team sync is an explicit preview-and-commit action on **Agents**.
It requires an active project, current project Owner authority, a configured
GitHub App repository, and a fresh repository selection code. The Gateway
forwards that code only in `X-Agentweaver-Team-Sync-Selection`; it is never
placed in the URL or request body.

| Method | Gateway path | Operation |
| --- | --- | --- |
| GET | `/api/v1/projects/{projectId}/team/sync` | Preview repository changes |
| POST | `/api/v1/projects/{projectId}/team/sync` | Commit the reviewed preview |

Read the preview before committing. It contains the current configuration
revision, a change-set hash, and the `.squad/` paths that will be added,
modified, or removed. The commit sends `expectedConfigurationRevision` and
`expectedChangeSetHash` from that preview. A stale configuration, repository
head, or file set returns `409`; get a new preview and review it again. The
owner writes only the generated `.squad/team.md` and current cast-member
charters. It does not read repository files as the project roster, mirror files
automatically, or replace unrelated `.squad/` content.
The preview hash binds the GitHub installation and numeric repository ID in
addition to the repository name, so a rename or replacement invalidates it.
The Sync panel loads the preview when opened, shows the hash and optional
commit message, and refreshes the status after a commit. Repository sync uses
the versioned Gateway routes listed above. Repository discovery and selection
are direct Identity Broker browser calls, not Gateway routes. The browser requests
`GET /auth/github/repo-app/repositories` with its local session cookie, gets an
antiforgery token from `/auth/github/repo-app/csrf`, and posts the discovered
`installationId` and `repositoryId` to `/auth/github/repo-app/selection` with
`X-CSRF-TOKEN`. The Gateway receives only the resulting short-lived selection
code.

This operation is distinct from AgentSuite export and import. Repository sync
updates files in the selected GitHub repository. AgentSuite transfers a
digest-checked portable archive; import stages a proposal for review and
confirmation. Neither transfer reads or writes repository files.

## List Remote MCP connections

`GET /api/v1/projects/{projectId}/remote-mcp/connections` lists the project's
Remote MCP connections. The Gateway forwards the request to the Environment
`/api/projects/{projectId}/remote-mcp/directory` route with the bearer token
and tenant selector. It accepts `pageSize` (1 through 100, default 50) and
`after`, the last connection ID of the previous page. Each entry includes the
configuration revision, the configuration SHA-256, the state, the Identity
binding flag, and the current discovery revision and catalog SHA-256. Entries
never include credentials, tokens, or tool schemas. Environment requires
current `ReadProjects` authority. For the full contract, see
[Remote MCP connections](../architecture/remote-mcp-connections.md).

Connection records and catalog pins do not establish a trusted path to a
remote server. Trusted L7 mediation, network-policy enforcement, live
discovery, and remote tool execution are deferred. The default discovery
source returns 503 without making a network request.

## Send idempotent writes

The following operations require exactly one `Idempotency-Key` header:

- Runs: `createProjectRun` and `cancelProjectRun`.
- Chief of Staff: `createChiefOfStaffPriority`.
- Knowledge: `createKnowledgeRecord`, `updateKnowledgeRecord`,
  `restoreKnowledgeRecord`, `approveKnowledgeDecision`,
  `importKnowledgeRecords`, `promoteKnowledgeProposal`, and
  `rejectKnowledgeProposal`.

Use a value of 1–128 ASCII letters or digits, or `.`, `_`, `-`, or `:`. Reuse
the same key when you retry the same write. Browser preflight allows the
header only for these operations.

The key provides idempotency only. It does not establish identity or authorize
an operation. The owner rejects missing, duplicate, blank, and invalid keys.
Reads, including `exportKnowledgeRecords`, do not require this header.
`startProjectRun` does not take a key, because the owner replays start by run.

## Use the Identity Broker browser routes

The Gateway has explicit browser routes that delegate selected account
operations to `Gateway:Owners:IdentityBrokerAddress`. They are not generic
proxy routes and are not included in the OpenAPI document. The
Repo App routes require the compatible optional producer and owner
configuration. The Copilot routes require the Copilot producer. A missing
owner address or incompatible audience returns an owner failure.

GitHub Repo App account authorization uses the validated Broker bearer without
a tenant selector:

- `POST /api/auth/github/repo-app/authorizations` starts authorization and
  returns an authorization URL, transaction ID, and expiry.
- `GET /api/auth/github/repo-app/authorization/status` returns safe connection
  status and an opaque connection ID.
- `GET /api/auth/github/repo-app/authorizations/{transactionId}`,
  `POST /api/auth/github/repo-app/authorization/refresh`, and
  `DELETE /api/auth/github/repo-app/authorization` read, refresh, or revoke
  the connection.

Repository discovery and selection are direct Identity Broker browser routes,
not Gateway BFF operations. The browser lists repositories at
`GET /auth/github/repo-app/repositories`, obtains an antiforgery token from
`GET /auth/github/repo-app/csrf`, then posts the selected `installationId` and
`repositoryId` to `/auth/github/repo-app/selection` with `X-CSRF-TOKEN` and its
local session cookie. The response contains a short-lived selection code.

The browser does not receive provider tokens or permission grants. The direct
repository listing exposes installation and repository IDs to the authenticated
browser only so it can submit that selection; those IDs alone do not authorize a
Gateway operation. OAuth and installation callbacks are
bearerless browser requests; the Gateway forwards only allow-listed callback
fields and the exact host-only transaction cookie to the owner. It preserves
the owner's `Location` and `Set-Cookie` values. The owner validates and
consumes its persisted, single-use state.

Repo App installation uses the Broker's cookie- and antiforgery-protected
browser endpoint. A callback alone does not prove that the installation
succeeded; refresh Broker status and repository metadata before enabling a
run-bound operation. Run-bound repository pinning is a Gateway API operation. In GitHub App mode,
`pinSourceControlRepository`
accepts an optional `selectionCode`; bodyless legacy secret-mode pin requests
retain their existing behavior. Source Control owners validate the accepted
run configuration and exact tenant selector.

The Gateway also delegates the Copilot connection lifecycle at
`/api/connections/copilot-user/v1/{begin,complete,refresh,revoke}` and
`GET /api/connections/copilot-user/v1/{connectionId}`. The begin route sets
the callback cookie. The complete route forwards that exact cookie, the
validated bearer, and any explicitly supplied tenant selector. Gateway and
Identity Broker audiences must already match the admitted client resource;
the Gateway does not exchange or mint another token. These routes are not part of the versioned Gateway API.

<a id="connect-an-mcp-client"></a>

Product MCP is not a supported client surface. Do not follow the earlier MCP
client connection procedure.

## Read and resume run events

Call `GET /api/v1/projects/{projectId}/runs/{runId}/events/live` to receive
events from the Events owner's committed journal. The Gateway checks current
read authority for the exact signed project and run before it starts, after
each page read, and before each subsequent event. It also checks token expiry
immediately before writing an event. If the caller's authority is revoked or
the token expires after the SSE response starts, the Gateway terminates the
stream instead of writing a JSON error as event data.

Each SSE event ID is the journal's `nextCursor`. Reconnect by sending
`Last-Event-ID`; the `cursor` query parameter is also supported. The Gateway
rejects duplicate or conflicting cursor values. Use
`GET /api/v1/projects/{projectId}/runs/{runId}/events?cursor={cursor}&limit={limit}`
for bounded journal replay.

The Gateway preserves the owner's status and response body. A `202 Accepted`
response means that the owner accepted the request; it does not confirm that an
asynchronous effect completed.

## Understand response limits

The Gateway returns `401` when its bearer token is missing, invalid, or
expired. It forwards owner statuses and structured error bodies. An
unavailable or redirected owner, invalid owner contract, or bounded-response
violation returns `502`; an owner request timeout returns `504`.

Gateway request bodies are limited to 64 KiB by default. The Knowledge import
endpoint accepts up to 1 MiB. Inline Skill preview and import each accept up to
3 MiB.

Platform and project BYOK provider draft list GET responses are limited to
4 MiB; individual draft GET responses are limited to 32 KiB. The Gateway reads
each response before sending it to the caller. If the response exceeds its
limit, the Gateway returns `502` with `owner_response_too_large`.

The canonical Platform Policy validation and write routes accept request
bodies up to 5 MiB. All five Policy routes have a 5 MiB response limit. They
forward the optional tenant selector, expose `Cache-Control`, and are not
available as MCP tools. History accepts only `pageSize` and `cursor`; an exact
revision accepts no query values. The Gateway rejects other query keys before
owner dispatch and does not forward `Idempotency-Key` or `If-Match` for these
two reads. The owner performs policy authorization and validation. See the
[API reference](../reference/api.md#catalog-and-platform-routes).

The four Project Policy source and history routes accept responses up to 5 MiB.
They forward the optional tenant selector, expose `Cache-Control`, and are not
available as MCP tools. The list and history routes accept only `pageSize` and
`cursor`; current and exact-revision reads accept no query values. The Gateway
rejects other query keys before owner dispatch and does not forward
`Idempotency-Key` or `If-Match`. Projects & Config checks current Project
Policy read authority in the bounded list-page query and before and after
other reads. See the
[API reference](../reference/api.md#catalog-and-platform-routes).

The Gateway does not expose journal object-content reads. It exposes
run-produced files only through the Source Control output-capture routes:
capture, list, read, diff, and file. Each capture is a pinned, immutable copy
of a run's workspace output, so neither the Gateway nor the retained Web client
reads a host filesystem. The three read routes accept owner responses up to
64 MiB, and the file route exposes the `X-Source-Control-Output-Sha256` header
to browser callers.

## Build and test the host

From the repository root, build the Gateway:

```powershell
dotnet build services\gateway\Agentweaver.Gateway\Agentweaver.Gateway.csproj --no-restore --configuration Release
```

The build compiles the checked-in host; it does not publish or deploy it.
After a Release build, run the focused Broker integration test:

```powershell
dotnet test tests\Agentweaver.Identity.Broker.Tests\Agentweaver.Identity.Broker.Tests.csproj --no-build --no-restore --configuration Release --filter FullyQualifiedName~GatewayDelegatesOwnerStatusesReplaysCursorsAndReauthorizesBeforeSseWrite
```

The test uses a Broker-issued token and the live Projects/PostgreSQL
authorization boundary with controlled owner transports. It checks owner
status forwarding, cursor replay, and authorization before SSE writes. It does
not prove that Gateway or owner services are deployed.

## Expected result

The Gateway validates the configured issuer, signature, lifetime, and
audience, then forwards only the supported route to its fixed owner. The owner
checks current authority and returns its contract response. A `202 Accepted`
response means accepted, not completed.
