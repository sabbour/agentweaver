# Specification: Dedicated Azure foundation infrastructure

**Status:** Infrastructure definitions and validation tooling in source.
This specification does not attest a particular deployment or completed smoke
acceptance.

## Problem and goals

The platform needs a dedicated Azure target with explicit identity, networking,
data ownership, and operator approval. Configuration validation must fail closed
before an effect can reach a different subscription or an unapproved resource.

<a id="scope"></a>

## Contracts and boundaries

Native Bicep defines dedicated AKS, workload identity, PostgreSQL, Key Vault,
Blob, and Azure Monitor resources. Kustomize defines a namespace, quotas,
default-deny network policies, DNS egress, a reserved `foundation-probe`
ServiceAccount, and the source-only Identity runtime Deployment with its HTTPS
ClusterIP Service and scoped egress. The migration Job has its own opt-in
Kustomize target.

Identity is the product host. Relay is a persistence library, and release
is a CLI. They are not four broker/auth/relay/release runtime services.
The `foundation-probe` principal belongs to the acceptance-only
[foundation probe Job](foundation-probe.md), not the operator CLI.
The probe owns its executable .NET code, its image receipt, and its scoped Job
egress. Identity runtime and migration have their own separate UAMIs and
federated ServiceAccounts. No Azure resource, principal, PostgreSQL role, or
Kubernetes workload was created by these source definitions.

## Non-goals

The source definitions do not provision resources or prove runtime behavior.
Cloud operations require separate explicit approval for the dedicated target
and each owned write effect.

## Intended behavior and requirements

### Dedicated target

The existing P0 path requires the `agentweaver` naming convention, which does not prove isolation.
Every live tooling route queries the selected account with `--subscription`.
The actual enabled account and tenant must match the selected target.
Every subsequent Azure command also includes the explicit subscription.

The resource group must already exist after separately approved bootstrap.
Its full resource ID and ownership tags must match the target.
The target preflight checks the selected enabled account, tenant, dedicated
resource-group ID and name, ownership tags, and configured Key Vault name. It
on the existing P0 path does not enumerate existing resources or compare their post-deployment
properties. Every Azure command explicitly binds the selected subscription.
Access denied, malformed JSON, unapproved null tags, and missing groups block execution.
No failed lookup permits creation or fallback to the default subscription.

The separate first-foundation path requires `--new-foundation` and an empty,
already tagged resource group with no deployment history. It rejects existing
custom DNS zones and unrelated bootstrap options. It checks that the derived
AKS managed group is absent and verifies the name after deployment. It checks
two matching what-if results, but these do not prove all provider effects.
The path retains the existing Monitor add-on step. The inventory checks do not
lock the target; concurrent writers can race with deployment.

Custom DNS resource IDs are validated as deployment inputs. The selected
deployment is still checked against its exact source SHA/tree/input-hash
receipt; older deployment records do not need retrofitted source outputs or
successful-create-operation collections.
The roots are `privatelink.vaultcore.azure.net`,
`privatelink.blob.core.windows.net`, `privatelink.monitor.azure.com`,
`privatelink.oms.opinsights.azure.com`, `privatelink.ods.opinsights.azure.com`,
`privatelink.agentsvc.azure-automation.net`, and
`privatelink.postgres.database.azure.com`.

Known inherited NSG and Smart Detector resources may be present, but they are
not shipping blockers requiring management-group policy-origin, Activity Log,
or provider-generated metadata audits. This does not authorize changes to
inherited policy, NSG rules, alert configuration, or external action groups.

The foundation parameter example explicitly splits regions: `location` is
`eastus2euap` for the VNet, AKS, PostgreSQL, Key Vault, Blob, and subnet-bound
private endpoints; required `monitorLocation` is `eastus2` for Log Analytics
and Application Insights. AMPLS stays global, and its private endpoint stays in
the VNet `location`. PostgreSQL remains on its delegated subnet in the primary
region; no cross-region database subnet is created.

## Exact-source route

The tooling requires a clean full HEAD commit equal to the locally fetched
admitted `origin/v1` tip. An unreviewed descendant does not pass.
It accepts only tracked `infra/bicep/main.bicep` or
`infra/bicep/aks-redeploy.bicep` and their dedicated tracked JSON parameters
beneath `infra/bicep/parameters`. Use the full foundation template only for an
approved full-foundation deployment. The target preflight does not check
resource inventory or prove that existing resources are absent. The AKS-only
template reads the existing cluster and updates only its three workload-identity
federated credentials. It does not PUT AKS or change cluster configuration,
routing DNS, or external data, network, DNS, or monitoring resources.
Select the AKS-only route with `--template infra\bicep\aks-redeploy.bicep` and
`--parameters infra\bicep\parameters\p0-aks-redeploy.approved.json`.
The deploy guard requires a clean HEAD equal to the fetched admitted
`origin/v1` tip rather than a caller-supplied expected SHA.
Untracked, ignored, changed, outside-repository, and 0.x inputs fail closed.
The source hash covers all tracked infrastructure inputs.
The existing dependency-free release validator checks manifest compatibility.

JSON parameters must bind the exact resource-group prefix, tenant, owner,
and cost center. Placeholder examples do not pass these guards.
Operators must fetch the current reviewed target before a future deployment.
Caller-supplied allow-list strings select the target. They do not constitute
approval or replace the actual account, ownership, and source checks.

The deployment uses supported Bicep `sourceSha`, `sourceTree`, and `sourceHash` parameters
and outputs. It never uses unsupported `az deployment group create --tags`.
A guarded what-if precedes Incremental deployment.
The tooling revalidates source inputs after what-if and before create.
The returned receipt binds the successful deployment ID, subscription,
tenant, resource group, source SHA, Git tree SHA, and input hash.
The Git tree SHA has 40 hexadecimal characters.
It is not the 64-character SHA-256 infrastructure input hash.

Neither deployment path accepts an operator object ID for AKS access, creates,
requires, or verifies a human Azure Kubernetes Service RBAC Cluster Admin
assignment. Cluster connectivity and Kubernetes API permissions are provisioned
outside this tooling. Cluster-dependent bootstrap commands check their required
permissions before writing resources and stop with an actionable error when
access is missing. The AKS-only template reads the issuer URL from the cluster
and updates exactly the existing probe, broker, and migration federated
credentials, preserving their ServiceAccount subjects and
`api://AzureADTokenExchange` audience. The guard requires all three credentials
to exist with those bindings before deployment. Its deployment receipt is
scoped evidence, not the full-foundation receipt required by the Foundation
Probe consumer. After a successful full-foundation or AKS-only deployment, the
CLI uses the signed-in user's normal `az aks get-credentials` context (never
`--admin`) and converts the temporary kubeconfig to `--login azurecli`. It
applies only `deploy/k8s/base/namespace.yaml`, waits a bounded time for the
exact namespace create/get/patch permissions and readback, then removes the
temporary kubeconfig. Bootstrap failure is reported even if the infrastructure
update already succeeded; no other workload manifest is applied.

The `foundationProbeIdentity` output selects the principal by service name, not parallel-array order.
It contains `name`, `resourceId`, `clientId`, `principalObjectId`, `namespace`, and `serviceAccount`.
The client ID and principal object ID are distinct.
The named `identityBrokerRuntimeIdentity` and `identityBrokerMigrationIdentity`
outputs have the same fields and identify separate service accounts. The
runtime alone receives Key Vault Secrets User on the exact existing vault; the
migration identity receives no Azure resource role. These named outputs do not
change the strict foundation probe target DTO or create PostgreSQL principals.
The `foundationResources` output contains exact cluster, vault, storage, container, PostgreSQL, workspace, and Application Insights resource IDs.
It also contains `vaultUri`, `blobContainerUri`, `postgresHost`, and the workspace GUID.
The producer does not invent database roles, secret fixtures, registry publication, or successful probe effects.
The tooling rejects mismatched resource IDs, endpoints, identity fields, and workspace GUIDs.

These outputs are deployment configuration, not a new probe target schema.
The strict probe target DTO rejects unknown fields.
The probe owner must explicitly map or add fields before the executable probe can consume this configuration.

This receipt proves **infrastructure only**. No resource consumes a service
image, and no service rollout or immutable image proof occurs here.
Digest format checks alone cannot prove a running pod.

## Network definitions

The full-foundation AKS module enables system-pool autoscaling between two and
three nodes of `nodePoolVmSize` (default `Standard_D2s_v5`). Its initial count
is two. The AKS-only parameter
file does not configure a node pool; its source validation checks the bounds
against the approved full-foundation parameters. The AKS-only receipt reports
no submitted count and does not prove scale-up or regional capacity.

AKS exposes a public API endpoint and uses managed Entra authentication with
Azure RBAC; Kubernetes RBAC is explicitly enabled and local accounts are
disabled. A public FQDN on a private API does not meet this requirement. The
tenant comes from the exact reviewed parameters. The existing-cluster
AKS-only path reads AKS but does not redeploy it, preserving its RBAC and
AKS-generated Application Routing domain.
Neither the template nor the deployment scripts grant a person AKS Cluster
Admin or another replacement role. They do not enable local accounts or grant
Azure permissions at resource-group or subscription scope.

AKS enables Advanced Container Networking Services (ACNS) security to support
the foundation probe's filtering by fully qualified domain name (FQDN).
The security-only setting does not establish that an FQDN policy is deployed
or prove that it enforces traffic rules. ACNS observability defaults to `off`.
Runtime Kubernetes must be 1.29 or later. The template leaves
`kubernetesVersion` empty so AKS selects its supported default.

ACNS has per-node/hour charges with a cluster-wide effect, and security-only is
not documented as free. This is a source-only setting: no cluster was changed
or ACNS feature activated, and source CI cannot claim cluster enforcement.
Applying it requires separate explicit approval for the exact target and cost,
a current regional quote, and a guarded, reviewed update.

Key Vault and Blob retain Private Endpoints and private DNS.
PostgreSQL uses its dedicated delegated subnet and private DNS.
Azure Monitor uses an AMPLS with private query and Open ingestion.
Both the workspace and Application Insights disable public query.
Both explicitly enable ingestion. Open does not override private DNS or
provide a public fallback.

The AMPLS Private Endpoint depends on both resource associations.
Its zone group includes all five documented zones:

- `privatelink.monitor.azure.com`
- `privatelink.oms.opinsights.azure.com`
- `privatelink.ods.opinsights.azure.com`
- `privatelink.agentsvc.azure-automation.net`
- `privatelink.blob.core.windows.net`.

Private query requires an approved VNet-connected AKS Job, VM, or VPN and
correct private DNS. The Logs data-plane API supports Private Link.
An ARM query does not. The default-deny base permits DNS only. Identity's
runtime Cilium policy allows the exact PostgreSQL, Key Vault, Entra token, and
operator-configured upstream OIDC hosts; its separate migration policy allows
only PostgreSQL and Entra token exchange. The manifests use required
`CHANGEME` client/tenant/host/image references, not deploy-ready values. They
add no public Ingress, Gateway, or controller. Source policy does not prove
cluster enforcement.

The `foundation-probe` principal receives two additional built-in role definitions:

- Log Analytics Reader (`73c42c96-874c-492b-b04d-ab87d138a893`) on the exact workspace
- Monitoring Metrics Publisher (`3913510d-42f4-4e42-8a64-420c390055eb`) on the exact Application Insights resource.

The Bicep template scopes these role assignments to the workspace and
Application Insights resources. It uses the principal object ID, not the
client ID.
These definitions support private Logs queries and authenticated telemetry ingestion.
They do not prove actual role propagation, token exchange, private connectivity, or complete executable permission coverage.
No live grant occurred.

### Per-run AgentHost egress audit

Platform installation enables or adopts the AKS Azure Monitor add-on
(Container Insights) with managed identity and the install Log Analytics
workspace, subject to the [canary-region exception](../../infra/bicep/README.md#canary-region-clusters).
The add-on stays enabled when flow collection is `off`.
With collection enabled, ACNS forwards AgentHost flow logs to
`ContainerNetworkLogs` in that workspace. Environment has Log Analytics
Reader access at that workspace scope. The
[collector](../../deploy/k8s/README.md#agenthost-egress-audit) selects
`agentweaver.io/workload=agenthost` in the `agentweaver` namespace and
aggregates by source labels. `denied` collects dropped flows; `allowed`
collects dropped and forwarded flows. Collection needs Cilium and AKS
Kubernetes 1.36 or later.

The AgentSandbox provider sets the workload label and
`agentweaver.dev/sandbox-owner` on the AgentHost pod template. The owner
label contains the same fingerprint that
[Environment stores](../architecture/environment-egress.md#sandbox-egress-audit-persistence)
with the tenant, project, run, and Environment IDs before provisioning.
The exact-source acceptance commit includes the Environment reader that passes
the source owner fingerprint as `WorkloadRef` to `AppendFlowAsync`. The store
attributes the observation by exact match. A missing or unmatched fingerprint
leaves the observation unattributed and out of run results.

The collector requests `source.labels`. Attribution still needs evidence
from real AgentHost `ContainerNetworkLogs` rows: where the owner label
appears and whether aggregation keeps different owners separate. The
deployment smoke pod tests connection denial with a synthetic owner label.
The current Environment source has no reader that converts these rows into
observations.

For live acceptance, use the same enabled audit mode for foundation forwarding
and for the [exact-source workload deployment](../../releases/README.md#deploy-an-exact-v1-source-commit)
with `npm run azure:deploy-from-commit` on an approved AKS target. Use the native CLI
[`agentweaver run egress RUN_ID`](../guide/manage-agenthost-egress.md#read-one-page)
to confirm that an observed Log Analytics flow appears under its own run and
not under another run. For the other run, follow `nextCursor` until it is
`null` before concluding the flow is absent. Do not use k3s diagnostics
for acceptance.

## Application Routing

AKS uses API version `2026-07-02-preview` because the managed default domain
field is not in the stable API. The preview schema supports
`webAppRouting.defaultDomain.enabled` and returns `domainName` as a read-only
value.

The full-foundation template uses an empty `appRoutingDnsZoneResourceIds` array
to request the managed default domain. The output
`appRoutingDomain.domainName` comes from the AKS property. The template does
not build a name from the cluster prefix or API server name. The AKS-only
template reads and reports the existing `defaultDomain.enabled` and
`defaultDomain.domainName`; it does not accept DNS-zone inputs or change
Application Routing configuration. If AKS omits `defaultDomain` for custom
DNS, the output uses `false` and `null`.
The preview schema describes an autogenerated domain with a signed TLS
certificate. Offline validation does not prove feature registration, regional
support, domain assignment, or HTTPS serving.

Custom DNS zones are optional for the full-foundation template. A non-empty
array turns off the managed default and passes the exact zone IDs to AKS. The source guard accepts one to five
IDs for public or private zones in the authorized subscription. Public zones
must share one resource group. Private zones must share one resource group.
These two groups can differ. The source guard rejects malformed IDs, duplicate
IDs, PrivateLink zones, cross-subscription zones, and invalid group combinations.
The source guard validates the zone IDs before deployment. The target preflight
does not read the referenced zones or list their resource groups.

AKS supplies the Application Routing identity. The `appRoutingIdentity` output
contains its resource ID, client ID, and object ID. Role assignments use its
object ID. The existing vault grants Key Vault Certificate User
(`db79e9a7-68ee-4b58-9aeb-b90e7c24fcba`) at the vault scope. Public zones
grant DNS Zone Contributor (`befefa01-2a29-4197-83a8-272ff33ce314`) at each
zone scope. Private zones grant Private DNS Zone Contributor
(`b12aa53e-6015-4669-85d0-8515ebb3ae7f`) at each zone scope. Role names use
the exact scope, AKS cluster ID, and role ID.

The Key Vault Secrets Provider addon is enabled with secret rotation. Its
`enableSecretRotation` and `rotationPollInterval` values are strings:
`'true'` and `'2m'`. The Bicep template defines no vault, DNS record, or
certificate resource.

The Application Routing addon remains enabled. Its default nginx controller
type is `None`. The source has no nginx controller, IngressClass, Ingress
resource, or replacement controller. This setting does not remove an existing
controller. The template enables the managed Gateway API installation with
`installation: 'Standard'` and the native Application Routing implementation
with `appRoutingIstio.mode: 'Enabled'`.
The `approuting-istio` class identifies Azure's managed implementation.
It does not select an Istio API or install a service-mesh addon.

The separate `--bootstrap-identity-routing` installer option is default-off.
It requires an explicit dedicated Gateway namespace, enforcement policy, and
upstream public application client ID. Namespace security approval remains separate.
The foundation namespace stays restricted. An existing Gateway namespace must have
the exact approved ownership and policy labels.
The installer never weakens an existing namespace policy.
For an already provisioned platform, `--identity-routing-only` reuses the
same source, target, namespace-policy, TLS, ownership, and current-generation
guards while skipping ARM what-if/create and the nested FIC deployment.
Execution still applies the existing Kubernetes routing resources and remains
separately authorized; it does not change the canonical issuer or Entra
registration.

Native `DefaultDomainCertificate` resources supply managed TLS Secrets in
the Gateway and Broker namespaces.
The installer derives the initial `agentweaver` hostname from the certificate's status.
It applies native v1 Gateway and HTTPRoute resources, BackendTLSPolicy,
and exact namespace/Gateway-label ingress to the HTTPS Broker.
The listener admits only the foundation namespace's routes. The existing
wildcard `https` listener and Broker, Web, Gateway API, Copilot BFF, and MCP
routes stay in place. Exact-host `auth` and `api` HTTPRoutes attach to that
listener and use its managed TLS Secret: `auth` routes to the existing Broker
Service, and `api` routes the existing Gateway API, OpenAPI, Copilot/Remote
MCP BFF, and Repo App Gateway paths to the Gateway Service. The Portal Copilot
BFF route stays on `https` to preserve the same-origin browser flow. Each
route retains its exact hostname, path, and backend; the wildcard listener
continues to support HTTP/2
coalescing across these origins without changing exact-host route boundaries.
Unknown hosts have no matching route.

The shared listener routes `/` to Web, `/api/v1` and exact
`/openapi/v1.json` to Gateway, the Copilot BFF path to Gateway, and exact
`/mcp` plus the protected-resource metadata path to MCP over verified backend
HTTPS. The exact-host API alias keeps those Gateway and BFF paths available.
The `auth` alias is not an issuer or callback migration: the issuer and
`/signin-oidc` callback remain derived from the canonical `agentweaver` Broker
HTTPRoute. Gateway and MCP use operator-owned leaf certificates for their
exact service DNS names, signed by the public CA certificate in the
`service-backend-ca` ConfigMap. The installer checks native BackendTLSPolicy
references but does not create these certificate Secrets.
No custom DNS zone, additional role, mesh resource, or injection is necessary.
The installer derives the issuer and native `/signin-oidc` callback only
after current-generation Gateway and route conditions pass.

The public callback operation defaults to a read-only append/no-op plan.
It preserves every existing public redirect URI and never changes Web URIs.
An append requires separate explicit registration and exact-URI confirmation options.
The installer rechecks the selected tenant and existing application's client
and object IDs at the write boundary.
It patches only the fresh public redirect list.
An existing exact callback remains a no-op.
Permission errors never trigger grants, application creation, or client-secret creation.
The optional readiness check requires ordinary DNS, trusted HTTPS responses,
and HTTP/2 cross-host probes at every observed Gateway IP. It reports routing
transport readiness, not browser acceptance. Each HTTP/2 response must use
ALPN `h2` and return numeric status `200`.
Routing configuration alone reports `runtimeVerified: false`.
It is not evidence of deployed acceptance.

The managed Gateway currently lacks the seccomp profile required by restricted
Pod Security. AKS's customization webhook rejects security-context overrides.
Live placement requires a separately approved compatible namespace policy.
The source does not waive this blocker or authorize a policy downgrade.
See [the routing operator interface](../../scripts/azure/README.md#application-routing-source-setting)
for its inputs and evidence boundary.

The installed Bicep compiler reports BCP081 because it has no type metadata for
this preview API. The offline build still compiles the template.

## PostgreSQL bootstrap prerequisite

The reviewed parameters identify the existing Entra administrator by object
ID and directory name and require its `principalType`. Bicep accepts only the
native `User`, `Group`, and `ServicePrincipal` values; `Unknown` is rejected.
A group is not required. The administrator remains distinct from the
Identity runtime and migration principals and does not receive broad tenant roles.

The declarative Entra administrator is not a runtime database principal.
[`postgres-bootstrap.sql`](../../infra/bicep/postgres-bootstrap.sql) defines a
separate, approval-gated bootstrap procedure. It does not run from CI or deploy.

The Entra admin connects to `postgres` and invokes
`pg_catalog.pgaadauth_create_principal_with_oid(roleName, objectId, 'service', false, false)`.
The object ID is the UAMI `principalId` or service-principal object ID.
It is not the workload-identity `clientId`.
The database username is the chosen `roleName`.
The token scope is `https://ossrdbms-aad.database.windows.net/.default`.
The federation audience `api://AzureADTokenExchange` is not that token scope.

A separate approved migration principal owns the service schema.
The runtime role has no `azure_pg_admin`, CREATEROLE, CREATEDB, schema CREATE,
or migration privileges. Bootstrap grants schema USAGE.
The post-migration `postgres-runtime-grants.sql` defines only required persistence
table DML and explicitly denies access to the migration registry.
Current persistence migrations use no sequences.
Domain tables and sequence USAGE require separately reviewed grants owned by the foundation probe.
No blanket table grant or default privilege admits future tables.
The procedure addresses dedicated-database PUBLIC grants.
Existing role memberships and inherited privileges require a separate audit.
NOINHERIT alone does not prohibit SET ROLE through existing membership.

Identity uses `postgres-identity-bootstrap.sql` and
`postgres-identity-runtime-grants.sql`, not the probe role. The bootstrap takes
separate operator-supplied runtime and migration role names and their UAMI
principal object IDs. It creates `identity_broker` owned by the migration role,
then grants the runtime role `USAGE` only. After the explicit migration Job
runs, the runtime-grants file allows DML on the current Identity/OpenIddict
tables and SELECT-only on the migration history. It grants no future tables,
schema creation, or role/database administration. The normal Identity host
checks the schema and applied migrations and never runs migrations or
provisions a database role.

The guarded installer embeds this canonical runtime-grants file in the
operator bootstrap command and the migration executable.
After migration, each write path verifies ownership of 20 explicit tables and
applies the reviewed 19-table DML plus history SELECT in one transaction.
The migration Job requires the runtime role name explicitly and applies these
grants before it succeeds, including when all migrations are already applied.
Missing migration history produces a pending-grants marker without mutations.
Read-only bootstrap verification checks the same post-migration table
permissions and fails on missing history SELECT or unexpected history writes.
The default-off Broker runtime installer invokes this bootstrap before
installation.
Read-only bootstrap verification remains non-mutating.

The current `PostgresOutbox.MigrateAsync` creates a schema and migration tables.
It must run with the migration principal before runtime proof.
Existing outbox/inbox migrations do not create the probe's domain-effect table.
The foundation probe must define that table in the same approved migration boundary.
Bootstrap and migration success require real database evidence before acceptance.
These definitions make no claim about undocumented transaction restrictions.

The foundation probe and Identity runtime both use native asynchronous Npgsql
`UsePasswordProvider` callbacks with explicit `WorkloadIdentityCredential`
configuration and the PostgreSQL token scope
`https://ossrdbms-aad.database.windows.net/.default`. Npgsql invokes the
callback for each new physical connection; a pooled checkout does not request
another password. There is no periodic password cache, synchronous provider,
ambient/default credential, Azure CLI fallback, or alternate credential path.
Cancellation and authentication errors propagate.
The current locked foundations use Npgsql 10.0.3 and Azure.Identity 1.17.1.
No live token exchange, role creation, or database migration was performed.

## Acceptance evidence

`scripts/azure/verify-acceptance.mjs` returns a structured `p0-integration`
report. Configuration and runtime proof have separate scopes. The report passes
only when the exact source-bound deployment and observed AKS configuration pass
and the external consumer validates every required runtime observation. This
source change does not run the consumer against a live target or close the full
foundation shipping checklist.

Required runtime evidence includes:

- The exact source SHA, generated nonce, pod UID, and immutable image digest
- Verified token exchange with the exact issuer, subject, and audience
- Redemption of the exact Key Vault version without secret values in evidence
- Owned PostgreSQL state, outbox, inbox, and recovery effects
- Owned Blob generation, conditional create, readback, and conditional cleanup
- Fresh Azure Monitor evidence with the same source SHA and nonce.

Issuer presence and exact federation configuration are not token exchange.
The operator CLI is not workload-identity proof.
Caller digest strings or caller JSON that says `verified: true` cannot satisfy the gate.
The Monitor query has no custom-query override. It requires a fresh start time,
SHA, nonce, and matching returned row fields.
The query uses `AppDependencies` and `AppRequests` with `Name == "foundation-probe"`.
`OperationId` matches the trace ID, and `Id` matches the span ID.
The properties are `probe.source_sha`, `probe.source_tree`, and `probe.nonce`.
The nonce has 32 lowercase hexadecimal characters.
The returned timestamp must fall within the fresh observation window.
`AppTraces | take 1`, dashed UUID nonces, and historical telemetry cannot pass.

Key Vault Secrets User permits exact-version redemption, not fixture creation, deletion, or purge.
The fixture requires separate approved preparation.
The executable probe must use that read-only fixture.
This slice does not broaden Key Vault RBAC or disable purge protection.

The final runtime receipt uses camelCase and has no `kind` or `schemaVersion`.
Only the image receipt uses `kind: "foundation-probe-image"` and `schemaVersion: 1`.
A local image config digest is not a registry manifest digest.
Empty repository digests prove no registry publication.
The explicit `--collect-runtime-evidence` route verifies the registry image
against the CI local-image receipt, then requires the Job and pod to report the
same immutable manifest digest. It independently checks Job/pod UIDs, the
bounded one-shot Job, completion, exit code, namespace, owner, and ServiceAccount.
The selected Kubernetes API endpoint must match an FQDN from the observed AKS
resource. The strict target ConfigMap must be immutable and match the deployment
source, Git tree, infrastructure hash, identity, and exact runtime configuration.
The Job requires `backoffLimit: 0` and a deadline of 360 to 420 seconds.
The projected token audience, issuer, subject, and client identity must agree
with the observed ServiceAccount and federation configuration. Successful
exact-version Key Vault redemption is required as runtime proof of token
exchange. The native receipt must also report the provider pins, owned
PostgreSQL effect/inbox/outbox result, and owned Blob ETag cleanup. The in-pod
receipt cannot prove pod identity, pulled image, or process exit.

After the completed Job is observed, the consumer queries the exact Monitor
workspace for fresh `AppDependencies` and `AppRequests` evidence correlated by
trace, span, SHA, tree, and nonce. Exporter flush and Cilium resource presence
are not proof of stored telemetry or effective egress enforcement. The route
does not create resources or run commands inside a pod. Missing, stale, failed,
or mismatched observations keep acceptance blocked and exit nonzero.

The optional operator Blob diagnostic is not runtime acceptance.
It requires separate authorization for write effects.
It uses a generated nonce, native If-None-Match create, and finally cleanup.
Cleanup reads generation metadata and deletes only the observed exact ETag.
Upload failure, timeout, changed ownership, and cleanup failure block the result.
The report retains both primary and cleanup errors.
No unscoped deletion occurs.

<a id="validation-and-release"></a>

## Acceptance and validation

`npm run test:azure` runs credential-free guard and full-report regressions.
`az bicep build` compiles locally. `kubectl kustomize` renders locally.
Neither command contacts a deployed target.
The tooling has no new npm dependency.

## Failure and recovery

An account, ownership, source, permission, or private-network mismatch blocks the
affected operation. A failed bootstrap can follow a successful infrastructure
update; inspect that partial state before retrying. Do not repair access by
granting a broader role or switching to a default subscription.

## Rollout and compatibility

Use the approved full-foundation or AKS-only path for its stated scope. Keep
database bootstrap, runtime grants, image publication, and workload deployment
separate. The [release runbook](../../releases/README.md) defines current package,
image, and workload operations; source definitions do not report their execution.

## Vendor references

- [Azure Monitor Private Link configuration](https://learn.microsoft.com/en-us/azure/azure-monitor/fundamentals/private-link-configure)
- [Private Link design](https://learn.microsoft.com/en-us/azure/azure-monitor/fundamentals/private-link-design)
- [Private Link security](https://learn.microsoft.com/en-us/azure/azure-monitor/fundamentals/private-link-security)
- [OpenTelemetry exporter configuration](https://learn.microsoft.com/en-us/azure/azure-monitor/app/opentelemetry-configuration)
- [Azure Monitor Entra authentication](https://learn.microsoft.com/en-us/azure/azure-monitor/app/azure-ad-authentication)
- [Log Analytics access](https://learn.microsoft.com/en-us/azure/azure-monitor/logs/manage-access)
- [PostgreSQL Entra principal management](https://learn.microsoft.com/en-us/azure/postgresql/security/security-manage-entra-users)
- [PostgreSQL managed-identity connection](https://learn.microsoft.com/en-us/azure/postgresql/security/security-connect-with-managed-identity)
- [PostgreSQL access control](https://learn.microsoft.com/en-us/azure/postgresql/security/security-access-control)
- [Npgsql security](https://www.npgsql.org/doc/security.html)
- [AKS ManagedClusters 2026-07-02 preview schema](https://github.com/Azure/azure-rest-api-specs/blob/main/specification/containerservice/resource-manager/Microsoft.ContainerService/aks/preview/2026-07-02-preview/managedClusters.json)
- [AKS App Routing default-domain CLI reference](https://learn.microsoft.com/en-us/cli/azure/aks/approuting/defaultdomain?view=azure-cli-latest).

Vendor documentation supports the definitions. It is not deployed proof.
