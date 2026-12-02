# Azure foundation resources

The Azure foundation supplies infrastructure; service owners supply product
authority. Private networking, workload identity and separate migration
identities constrain how owners reach their databases and backends. They do
not replace project roles, run bindings or credential grants.

`infra/bicep/main.bicep` is the foundation's declarative source. AKS means
Azure Kubernetes Service. The template defines a dedicated network
and cluster, Entra-only PostgreSQL, and Key Vault, Blob Storage, and Azure
Monitor resources. PostgreSQL, Key Vault, and Blob use private networking;
Azure Monitor uses a private query path and an explicit ingestion path.
Blob creates private `platform-artifacts` and `session-material` containers.
ACNS observability defaults to enabled for AgentHost audit. Normal installs
forward selected flows to the `ContainerNetworkLogs` table. The Environment
identity has `Log Analytics Reader` on the install workspace.

For a new separate nonproduction foundation, the installer selects an empty
resource group and a distinct AKS managed group. It retains the same Monitor
add-on behavior. The [deployment guide](../guide/deploy-to-azure#use-a-new-separate-nonproduction-group)
describes the checks and single-operator limit.

These definitions do not show that anyone deployed the resources, that private
DNS resolves, or that a service has live access.

The figures below separate static resource dependencies from ordered probe
verification. For software-to-workload mapping and publication/rollout
boundaries, read the [deployment deep dive](../deep-dive/infra-deployment.md).

For the Broker, initial schema bootstrap is separate from runtime table access.
The migration Job applies the canonical table grants as the migration owner,
and read-only bootstrap verification checks those grants after migration.
See [Broker database permissions](../reference/runtime-configuration#identity-broker-migration-history-and-grants).
These steps do not change the resource topology shown below.

For a first workload install, Kustomize checks the exact immutable Broker
ConfigMap before its first cluster write; it does not create the map. The
operator stages the managed certificates, then runs a separate ConfigMap-only
stage that checks the rendered target map, Broker identity and federation, both
certificates, and callback before its only write. Kustomize can then create the
private Services. Full routing runs afterward and keeps its existing Service
and route checks. See the [first-install order](../guide/deploy-to-azure.md#first-install-broker-configmap-order).

The Orchestrator and Events & Sessions migrations use the separate migration
identity. The Events & Sessions Job repeats its Sessions and Messaging settings
from the runtime map because the host validates them before `--migrate`.

<figure class="aw-diagram" tabindex="0">
  <a :href="'/agentweaver/v1/diagrams/flagship/v1-azure-foundation.png'">
    <img :src="'/agentweaver/v1/diagrams/flagship/v1-azure-foundation.png'" alt="Structural Azure topology and evidence map. AKS has a public API endpoint with Kubernetes RBAC, managed Entra, Azure RBAC, and local accounts disabled. ACNS observability defaults to off; enabled AgentHost audit forwards selected flow logs to the workspace. The Environment identity has Log Analytics Reader only on that workspace. The dedicated VNet has separate AKS-node, delegated PostgreSQL, and private-endpoint subnets; Key Vault and Blob private endpoints and the in-VNet AMPLS private endpoint attach to the private-endpoint subnet, while AMPLS remains global. Blob has private platform-artifacts and session-material containers. The Foundation Probe Job exercises exact-version Key Vault secret redemption, a Blob object-store round trip, and Entra-authenticated PostgreSQL effects. Workspace and App Insights are in eastus2. Bicep grants the probe identity Key Vault Secrets User at the vault, Storage Blob Data Contributor at the storage account, Log Analytics Reader at the workspace, and Monitoring Metrics Publisher at App Insights; the Events & Sessions identity receives Storage Blob Data Contributor only on session-material. The separate database migration Jobs use their migration identity; the Events & Sessions Job mirrors its runtime Sessions and Messaging settings because the host validates them before migration. Source image builds add the verified Linux-x64 ACS library and pinned OPA binary to Orchestrator, AgentHost, and Projects & Config, then probe each image before publication. No live deployment or complete foundation acceptance is claimed." />
  </a>
  <figcaption>Structural resource and evidence dependencies, including opt-in ACNS flow-log configuration and the Environment identity's workspace-scoped Reader role. The source image build also checks ACS and OPA assets in each Orchestrator, AgentHost, and Projects & Config image. Bicep and Kustomize definitions describe source configuration, not live readiness or complete foundation acceptance.</figcaption>
</figure>
<p class="aw-diagram-links"><a :href="'/agentweaver/v1/diagrams/flagship/v1-azure-foundation.png'">Open full-size PNG</a> · <a :href="'/agentweaver/v1/diagrams/flagship/v1-azure-foundation.drawio'">Open editable draw.io source</a></p>

The following sequence shows the verifier's time-ordered, read-only checks after the probe Job completes. It does not launch the Job or deploy resources. The PostgreSQL migration Jobs are separate; the Events & Sessions Job validates its provider settings before migration.

<figure class="aw-diagram" tabindex="0">
  <a :href="'/agentweaver/v1/diagrams/flagship/v1-azure-acceptance.png'">
    <img :src="'/agentweaver/v1/diagrams/flagship/v1-azure-acceptance.png'" alt="After a Foundation Probe Job completes, the read-only verifier checks the source-bound registry manifest against the Job image, pod image, and pulled imageID before reading and validating the native receipt. It then queries Azure Monitor for fresh correlated evidence. Missing or mismatched evidence remains blocked. The PostgreSQL migration Jobs are separate from this probe; Events & Sessions validates provider settings before running migrations." />
  </a>
  <figcaption>Ordered acceptance evidence checks, not a deployment sequence. Only complete source-, target-, image-, identity-, receipt-, and telemetry-bound evidence sets <code>deployedAcceptance</code>; the result does not claim broader foundation readiness.</figcaption>
</figure>
<p class="aw-diagram-links"><a :href="'/agentweaver/v1/diagrams/flagship/v1-azure-acceptance.png'">Open full-size PNG</a> · <a :href="'/agentweaver/v1/diagrams/flagship/v1-azure-acceptance.drawio'">Open editable draw.io source</a></p>

## Region placement

The intended foundation placement is:

| Resource | Region | Notes |
| --- | --- | --- |
| AKS, private VNet and subnets, PostgreSQL Flexible Server, Key Vault, Blob Storage, and Private Endpoints | `eastus2euap` | PostgreSQL is Entra-only and uses `Standard_B2s`. |
| Log Analytics workspace and Application Insights | `eastus2` | Provider metadata advertises these Monitor resources in East US 2, not East US 2 EUAP. |
| Azure Monitor Private Link Scope (AMPLS) | `global` | Monitor resources can link to the global AMPLS. |
| AMPLS Private Endpoint | `eastus2euap` | It is in the EUAP VNet/subnet; the endpoint region follows its VNet. |

The root Bicep parameters bind that placement and the Entra administrator:

| Input | Requirement |
| --- | --- |
| `location` | Set to `eastus2euap` for the VNet and core resources. The Bicep default is the resource-group location; reviewed foundation parameters must select the intended region. |
| `monitorLocation` | Required; set to `eastus2` for Log Analytics and Application Insights. |
| `postgresEntraAdminObjectId` | Required directory object ID for the PostgreSQL Entra administrator. |
| `postgresEntraAdminPrincipalName` | Required directory principal name for that administrator. |
| `postgresEntraAdminPrincipalType` | Required; `User`, `Group`, or `ServicePrincipal`. `Unknown` is rejected, and a group is not required. |

Supply real administrator values only through reviewed operator parameters; documentation and checked-in examples keep placeholders.

Provider metadata advertises AKS, including API version `2026-07-02-preview`,
Key Vault, Storage, VNets, Private Endpoints, and PostgreSQL `Standard_B2s` in
`eastus2euap`. East US 2 EUAP has no Retail Prices API meters, so this page
makes no EUAP cost quote. Standard `eastus2` rates are only a planning proxy.
This region map is not deployment evidence and adds no 0.x product scope.

## Blob containers and data access

The storage module creates private `platform-artifacts` and `session-material`
containers. Both disable public access. The Foundation Probe identity keeps its
account-scoped Storage Blob Data Contributor role for acceptance checks.
The Events & Sessions identity receives Storage Blob Data Contributor on the
`session-material` container only; it has no account-scoped Blob data role.
These are source-defined scopes, not evidence of live containers or grants.

## AKS and Application Routing preview

The full-foundation Bicep source uses `Microsoft.ContainerService/managedClusters@2026-07-02-preview`. It explicitly enables Kubernetes RBAC, separately from Azure RBAC, and configures native `webAppRouting` with `nginx.defaultIngressControllerType` set to `'None'`. This source does not select an NGINX controller or create an application route.

The template configures the native managed Gateway API installation and
Application Routing implementation. Its Gateway class is `approuting-istio`.
The class name describes Azure's internal implementation, not a service-mesh
addon or an Istio API requirement.
The root Kustomize bundle supplies the exact-host Portal Web HTTPRoute, which
references the shared `https` listener but does not create the Gateway or
listener. The separate default-off routing installer uses native managed
certificates, one wildcard `https` listener, and exact-host `auth` and `api`
HTTPRoutes attached to that listener. The routes use the same managed TLS
Secret through the listener. The installer requires explicit approved Gateway
namespace and security-policy inputs. The product namespace remains restricted.

The existing Broker, Web, Gateway API, Copilot BFF, and MCP routes remain on
the `https` listener and retain their exact hosts, paths, and backends. The
Copilot BFF route stays on the Portal host so its browser flow remains
same-origin. The exact `auth` HTTPRoute sends its host to the existing Broker
Service; the exact `api` HTTPRoute sends the existing Gateway API, OpenAPI,
Copilot/Remote MCP BFF, and Repo App Gateway paths to the existing Gateway
Service.
The Broker issuer and callback remain on the canonical `agentweaver` route;
the aliases do not change issuer, audience, callback registration, token
scopes, or authorization. The wildcard listener still supports HTTP/2
connection coalescing across these origins while exact HTTPRoute hostnames
preserve host boundaries. Unmatched hosts have no route.

The shared listener routes `/` to Web, `/api/v1` and exact
`/openapi/v1.json` to Gateway, the Copilot BFF path to Gateway, and exact
`/mcp` plus the MCP protected-resource metadata path to MCP. The `api` alias
retains the Gateway API and BFF paths on its exact host. Gateway and MCP use
operator-owned TLS Secrets with service-DNS certificates signed by the public
CA in the `service-backend-ca` ConfigMap. These source routes do not prove live
traffic. The issuer comes from the admitted canonical Broker route hostname.
Public callback changes default to read-only append/no-op plans.
An append requires separate explicit registration and exact-URI confirmation.
The installer fresh-reads the selected application and preserves all other properties.
The optional readiness operation checks ordinary DNS, trusted HTTPS, and
HTTP/2 cross-host routing at each observed Gateway IP. It verifies transport
readiness, not browser sign-in.
See [the operator interface](https://github.com/sabbour/agentweaver/blob/v1/scripts/azure/README.md#application-routing-source-setting).

Separate default-off installer operations create initial Broker signing
material, retained key-ring storage, and explicit public acceptance-client
configuration. Existing state remains unchanged.
The installer can align only the existing route hostname fields without
changing Gateway placement or namespace policy.
An intended route-derived issuer does not prove DNS, trusted TLS, or health.
The Probe installer derives the existing identity, federation, and Monitor
configuration without creating credentials or broader roles.

When `appRoutingDnsZoneResourceIds` is empty, the full-foundation template requests AKS's managed default domain. The `appRoutingDomain` output reports `managedDefaultRequested: true` and reads `domainName` from `aks.properties.ingressProfile.webAppRouting.defaultDomain.domainName`. The source does not construct a hostname. The preview API describes an autogenerated domain with a signed TLS certificate; offline validation does not prove preview registration, regional support, or HTTPS serving.

When the array contains custom zone IDs, the full-foundation template disables the managed default domain. The existing P0 path accepts one to five unique existing public or private DNS zone IDs in the exact authorized subscription. The guard rejects malformed, cross-subscription, and PrivateLink zone IDs. Public zones can be in one resource group and private zones in another; all zones of each kind must share one resource group. The new separate foundation path does not permit existing custom DNS zones.

For an existing foundation, `aks-redeploy.bicep` reads the AKS-managed
domain and issuer through an `existing` resource reference. It does not deploy
`Microsoft.ContainerService/managedClusters`, so the generated domain name and
Kubernetes RBAC setting are not removed by a partial AKS update. This
AKS-only path does not change routing DNS configuration; use the full-foundation
template only for its documented initial-deployment scope. If custom DNS means
AKS omits `defaultDomain`, the output reports `false` and `null` rather than
failing.

AKS supplies a separate `appRoutingIdentity` with `resourceId`, `clientId`, and
`objectId`. Bicep scopes Key Vault Certificate User to the existing vault.
It grants each configured DNS zone only its matching public or private DNS
Zone Contributor role at that exact zone. The Bicep source defines these role assignments; they are not live role grants.
The routing identity is separate from the Foundation Probe identity.

The template configures the Key Vault CSI provider and secret rotation with `enableSecretRotation: 'true'` and `rotationPollInterval: '2m'`. These values are template settings; the addon is not active in Azure.

## Limited runtime identity setup

`infra/bicep/p1-runtime-identities.bicep` is separate from the foundation topology.
It uses the existing resource group location and the existing AKS OIDC issuer.
The resource group and cluster locations must match before deployment.
Its fixed service list is Projects & Config, Environment, Knowledge,
Events & Sessions, and Orchestrator.
Each identity trusts only its named ServiceAccount in `agentweaver`.

The template grants the Events & Sessions identity Storage Blob Data Contributor
on the exact `session-material` container. It creates no database grant,
migration identity, certificate, storage account, server, cluster, or node pool.
It does not reuse or change Broker and Probe privileges.
The output provides observed runtime client and principal IDs for workload configuration.
Identity creation and federation do not prove database access or service readiness.
The [operator guide](https://github.com/sabbour/agentweaver/blob/v1/scripts/azure/README.md#limited-p1-runtime-identities)
describes the separate approval boundary.

For an existing resource group that already has the Events & Sessions identity
but lacks its configured container and grant, the focused
`infra/bicep/p1-session-material-access.bicep` template creates only the private
container and its container-scoped role assignment. The operator command and
approval boundary are documented in the
[Azure operator guide](https://github.com/sabbour/agentweaver/blob/v1/scripts/azure/README.md#session-material-container-repair).

The owner-service PostgreSQL initializer is an explicit operator action, not part of an
infrastructure deployment. `scripts/azure/bootstrap-p1-postgres.mjs` checks
the fixed target, current PostgreSQL administrator, and all five live runtime
principal IDs before it starts the temporary tunnel. It runs the Identity
Broker and owner-service database stages through the same loopback-only tunnel and removes
only its run-owned transport resources. The command creates no Azure role
assignment and deploys no product workload. Its receipt proves operator
initialization only, not runtime identity or deployment success.
The initializer rejects incompatible existing privileges without changing
them. Before grants commit, it validates planned row-lock mutation guards and
reads back each installed trigger/function against the exact table, trigger
type, function source/owner, and runtime EXECUTE restriction. Its role stage
checks all five mappings before commit. Its grant checks preserve existing
ownership and permit only exact runtime grants. The source checks functions by
owner and effective EXECUTE privileges, not counts alone.
Its source catalog includes 49 Core migration versions (1 through 16, 18
through 33, and 35-51), with version 17 excluded and reserved version 34
skipped, 13 Events versions, and 17 Environment versions. Roll out compatible
Events & Sessions runtime and migration catalog versions together. The initializer
compares that catalog with each migrator's compiled version list. The reviewed
offline plan hash is
`ac1f6f403db47277c136eb8826b775e87f914ef99adbbce39934df6f3af68194`.
It contains 165 tables, 14 row-lock columns, and 73 exact function signatures.
The Projects & Config plan grants `SELECT, INSERT` and column-scoped
`UPDATE (sequence, fence_generation, head_hash, updated_at)` on
`project_governance_decision_stream_heads`. The initializer reads back its
genesis, fenced-advance, delete, and truncate guards before it commits grants.
Events migration 010 adds `session_object_inventory` with exactly
`SELECT, INSERT, UPDATE` runtime access.
Migration 011 protects the immutable `messaging_provider_bindings` row lock
with only a column-scoped `UPDATE (run_id)` grant; its trigger rejects every
update.
Orchestrator migration 037 adds immutable child-spawn authorization receipts
and consumption records. They bind a policy allow to the exact intent, actor,
current root fence, confirmed plan step, accepted selection revision, and
provider options revision. The runtime role has only `SELECT, INSERT` on both
tables. The owner-local consumer checks and consumes the same intent hash
inside the caller's transaction.
Orchestrator migration 038 adds the Source Control pull-request operation
ledger. The runtime plan grants exactly `SELECT, INSERT, UPDATE` on this table.
The migration is optional during readiness until its table and ledger entry
are applied.
Orchestrator migration 039 adds the dedicated append-only runtime evidence
ledger with exactly `SELECT, INSERT` runtime rights and no column-scoped
UPDATE. Its owner-only trigger function rejects row UPDATE/DELETE and
statement TRUNCATE; initializer readback verifies both guards. Readiness
accepts a complete pre-039 schema, but evidence reads and writes return
`database_update_pending` until the migration is applied. This source plan
does not authorize live migration, grants, or deployment.
Orchestrator migration 040 adds `p1_run_request_provenance` and
`p1_invocation_bindings`. Their runtime access is `SELECT, INSERT`, plus only
`UPDATE (provenance_id)` and `UPDATE (core_invocation_id)` respectively so
PostgreSQL permits row locks. Their triggers still reject every row update,
delete and table truncate. The reviewed grant plan and initializer verify
these guards; no setup-ledger table access is added to Projects.
Readiness accepts the complete schema before 040 for ordinary interactive
runs. Invocation-bound request provenance and binding require 040. This source change does
not apply the migration or grants to a live database.
Environment schema version 12 adds `environment.p1_creation_links` for
invocation-bound creation. Its planned runtime rights are `SELECT, INSERT,
UPDATE`, with no `DELETE` or `TRUNCATE`. An owner trigger protects the retained
binding and reservation identity and allows only one transition from `Pending`
to a finalized result. The finalized provider reference is distinct from a
reserved generation. This migration and the updated grant-plan hash are
source-only; this change does not apply them or authorize a live grant.
Environment schema version 13 adds
`environment.platform_policy_apply_reservations` for durable platform-egress
provider requests, and schema version 15 adds `environment.platform_policy_proof_holds`
and `environment.platform_policy_proof_receipts`. Under the current reviewed plan,
`agentweaver-id-environment` holds `SELECT` only on those three Policy ledger
tables; the grant transaction issues `REVOKE INSERT ... RESTRICT` and verifies
that neither `PUBLIC` nor any `USAGE`/`SET`-reachable role retains effective
`INSERT` on the tables or their live columns. Environment startup and
readiness run the same denial check. An owner trigger also rejects `UPDATE`,
`DELETE`, and `TRUNCATE`. This source change updates the grant-plan hash but
does not apply the migration or grants to a live database.
Environment schema version 14 adds `environment.sandbox_owner_mappings`,
`environment.sandbox_egress_flows_attributed`, and
`environment.sandbox_egress_flows_unattributed`. The runtime role has
`SELECT, INSERT` on these tables and cannot update, delete, or truncate their
rows. This slice does not collect source flow logs or define automatic expiry.
The migration and grant-plan hash change are source-only; they do not apply
the migration or grants to a live database.
Environment schema version 15 adds policy proof holds and receipts. Version 16
adds reservation and hold fences. Version 17 adds immutable Remote MCP catalog
scan evidence and accepted-catalog review state. The initializer checks the
installed fence triggers and their functions before committing grants.
The Environment runtime bootstrap profile replacement store requires a separate
`SELECT, INSERT` grant on `environment.runtime_bootstrap_profile_replacements`.
Its planned access is exactly `SELECT, INSERT`; it adds no `UPDATE`, `DELETE`,
or default privileges.
Only casting authority can receive direct runtime EXECUTE.
Restricted-role behavior and actual PostgreSQL catalog behavior still require
separate database proof; source tests do not execute the initializer.
For an initialized database, `--inspect` reads roles, schemas, migration
history, and grants without writing. For a fresh target before installation,
`--check-fresh` in `tools/P1PostgresInitializer` runs as one read-only input to
installer preflight and keeps workload starts closed. It verifies the Azure
subscription, resource group ownership tags, and exact PostgreSQL Flexible
Server resource ID without creating a temporary proxy ConfigMap or Pod, then
connects directly to the reviewed `VerifyFull` hostname on port 5432, or over
an explicit approved loopback (`--approved-loopback` or
`--approved-loopback-port <port>`) with GSS encryption disabled and
`VerifyFull` hostname verification preserved. Inside explicit read-only
transactions, it binds the database session role OID and `pgaadauth` operator
identity to the verified source, checks the preflight boundary, and checks the
catalog: it allows only `plpgsql`, PostgreSQL/Azure system roles (`pg_*`,
`postgres`, `azuresu`, `azure_pg_admin`), the approved operator, and documented
foundation prerequisite principals (`<target>-id-identity-broker`,
`<target>-id-identity-broker-migration`, `foundation_probe_runtime`) and
schemas (`identity_broker`, `foundation_probe`) when their full canonical
schema, ownership, migration/probe tables, and Azure-verified principal
mappings are present. It fails closed on partial foundation or P1 state
(including role-only remnants, peer migration roles, unexpected extensions, or
unexpected `public` relations, functions, types, or domains), denied reads, or
unreachable targets. `--apply-pending-migrations` applies only
missing Core and Events versions up to explicit maximum versions, then the
exact plan grants. It fails closed if the source catalog extends past those
maximums.
The Projects & Config migration Job applies EF migrations, then reconciles the
reviewed runtime-grant plan as the dedicated schema owner. It validates the
exact schema/object inventory and verifies runtime/PUBLIC privileges in the
same transaction before committing; any mismatch fails the Job before
workload rollout.
Fresh operator initialization follows the same ownership boundary: it proves
the operator can assume the dedicated migration role before creating runtime
roles, then creates the Projects schema, applies EF migrations, and reconciles
the reviewed runtime grants as that owner in one transaction. If the role
assumption is unavailable or any migration/grant check fails, the transaction
leaves no partial Projects schema or temporary membership.
The separate continuation mode admits only the exact Projects & Config prefix:
the dedicated migration identity owns its schema and planned objects, and the
runtime role has only the automatically reconciled grants in the reviewed plan.
It checks the ordered EF migration history, exact object inventory, setup
guards, and absence of Projects schema privileges for the other runtime roles.
It then migrates the other four schemas without runtime object grants. Their
pre-grant checks allow only owner ACLs or the known default `PUBLIC EXECUTE`
on planned non-runtime functions. It rejects unplanned views and materialized
views, and checks their relation and column ACLs. The final grant transaction
adds database `CONNECT` and the planned grants for those four services; it
does not try to grant Projects & Config privileges as the operator.
These source changes do not change the Azure foundation topology.
See the [operator initialization procedure](https://github.com/sabbour/agentweaver/blob/v1/scripts/azure/README.md#p1-postgresql-operator-initialization),
the [initializer source limits](https://github.com/sabbour/agentweaver/blob/v1/scripts/azure/README.md#p1-postgresql-initializer-source-proposal)
and the [source-test boundary](../guide/testing).

<span id="p1-migration-identity"></span>

### Database migration identity

`infra/bicep/p1-postgres-migration-identity.bicep` defines one more identity,
`agentweaver-id-p1-postgres-migration`, federated only to the
`p1-postgres-migration` ServiceAccount in `agentweaver`. It has no Azure
resource role. After a one-time ownership handover it owns the `orchestrator`
and `events_sessions` schemas, so migration Jobs run in the cluster under their
own egress policy instead of through an operator tunnel. The
[database maintenance runner](../guide/database-maintenance.md) deploys this
template, applies the ServiceAccount and egress policy, performs the handover
once, and runs the migration Jobs.

`infra/bicep/db-maintenance-ci-identity.bicep` defines the identity that the
database maintenance workflow uses, `agentweaver-id-db-maintenance`. GitHub
Actions signs in as it only from the `v1-db-maintenance` environment. It can
read the resource group, get cluster credentials, and manage the maintenance
Kubernetes objects in the `agentweaver` namespace. It cannot deploy Azure
resources or assign roles, so it uses the migration identity as it is and
never runs the handover. `npm run db:maintenance:setup`, run once by the
PostgreSQL Entra administrator, creates both identities, runs the handover, and
configures the GitHub environment.

## Network and acceptance checks

The canonical Identity PostgreSQL grant definition includes the four runtime
grant tables. The existing runtime role can read and insert audit rows and can
update grant heads through CAS. It cannot delete these records, update audit
rows, write migration history, or create schema objects. The verifier checks
all 14 exact tables and their migration-role ownership.
Tests use disposable restricted PostgreSQL principals for this source definition.
It creates no new Azure identity or live role grant and does not run the operator bootstrap.

AKS exposes a public API endpoint protected by managed Entra authentication and Azure RBAC; local accounts are disabled. The cluster keeps Azure Linux nodes, Cilium networking, OIDC/workload identity, and ACNS security. ACNS observability and AgentHost flow-log forwarding default to enabled for the install workspace; explicit `off` and `denied` modes remain available. The source leaves `kubernetesVersion` empty. Runtime acceptance requires Kubernetes 1.29 or later; `ContainerNetworkLog` collection requires Cilium and AKS Kubernetes 1.36 or later.

The base NetworkPolicy denies traffic by default. The Foundation Probe overlay grants its own egress. The base does not provide telemetry exporter egress.

The `ContainerNetworkLog` source selects AgentHost pods. Its `source.labels`
aggregation field has a cluster-wide cardinality and cost effect. The
Environment identity receives `Log Analytics Reader` at the workspace scope;
the source does not grant it access to other workspaces. Environment uses that
identity to query the workspace and filter `_ResourceId` to the selected AKS
resource. It atomically stores bounded flow batches with durable, paged scan
state.

The base Cilium policies allow internal owner calls by exact service DNS name on
the service HTTPS port. The shared Broker-issuer policy also allows its selected
workloads to reach the `identity-broker` Gateway Pods on TCP 443. Cilium
kube-proxy replacement maps the public issuer address to those Pods inside the
cluster, so an FQDN-only rule cannot authorize that hairpin path. Events &
Sessions and Projects & Config have separate endpoint rules for the same
Gateway. Identity Broker has exact DNS and endpoint rules for its Projects,
Orchestrator, and Environment owner calls. Orchestrator and Environment also
allow Broker ingress on TCP 8443 for those requests.

The separate Identity Broker migration Job uses its own Cilium policy. Its
Kustomize overlay resolves both the DNS rule and PostgreSQL TCP 5432 rule to
`agentweaver-pg.postgres.database.azure.com`, matching the root runtime policy.
This source binding does not prove that the live policy is accepted or that the
database is reachable.

The Foundation Probe Job has a dedicated workload identity. It exercises Key
Vault, Blob, PostgreSQL, and telemetry without redeeming through the Identity
broker. A separate read-only consumer checks the completed Job and pod. It
verifies the exact registry image and validates the native receipt. After the
Job completes, the consumer queries Azure Monitor for matching stored
telemetry. Configuration observations remain separate from runtime evidence.

These definitions and diagrams are not deployment evidence. Live role grants, addon activation, DNS zones, certificates, controllers, routes, and HTTPS serving are not verified by this page. The consumer has only been validated with local fixtures; it has not run against Azure or AKS. See [Azure acceptance](../guide/azure-acceptance) for the evidence boundary and deployment approval requirements.
