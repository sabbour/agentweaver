# Runtime configuration reference

This reference describes the non-secret ConfigMap keys in
`deploy/k8s/runtime-configs/*.json` and the provider options that validate
them. It covers the source contract; it does not turn a source candidate
into a deployed or selectable provider.

## Find a setting

| Setting area | Lookup |
| --- | --- |
| OpenPullRequest executor | [Owner base address](#openpullrequest-workflow-executor) |
| Scribe executor | [Owner base address](#scribe-workflow-executor) |
| Periodic issue sync | [Service TLS profiles and listeners](#optional-periodic-issue-sync-service-channels) |
| Hosted model catalog | [AgentHost certificate pin](#hosted-model-catalog-publication) |
| Provider host requests | [Projects-Environment private channel](#private-provider-host-request-channel) |
| Provider rate-card reads | [Projects-Events private channel](#private-projects-to-events-rate-card-channel) |
| Configuration rules | [Key names, snapshots, and Secret boundaries](#configuration-rules) |
| PostgreSQL and workload identity | [Connection strings and identity settings](#postgresql-connection-and-workload-identity) |
| Identity Broker | [Broker settings](#identity-broker-settings) |
| Gateway and retained MCP compatibility | [Gateway settings](#gateway-and-retained-mcp-compatibility-settings) |
| Knowledge | [Knowledge settings](#knowledge-settings) |
| Projects & Config | [Projects settings](#projects-config-settings) |
| Platform component report | [Report settings](#platform-component-report-settings) |
| Orchestrator | [Orchestrator settings](#orchestrator-settings) |
| Guardrails | [Guardrails settings](#guardrails-settings) |
| Events & Sessions | [Events settings](#events-sessions-settings) |
| Environment | [Environment settings](#environment-settings) |
| AgentHost | [AgentHost runtime settings](#agenthost-runtime-settings) |
| Web | [Web settings](#web-settings) |
| Provider options | [Options not fully represented in runtime maps](#provider-option-classes-not-fully-represented-in-runtime-maps) |
| Azure values | [Common values](#obtain-common-azure-values) and [values Azure CLI does not return](#find-values-that-azure-cli-does-not-return) |

## OpenPullRequest workflow executor

The Orchestrator uses `Orchestrator:SourceControlOwner:OwnerBaseAddress` to
call its private authenticated Source Control routes when a workflow includes
an OpenPullRequest gate. The address must be an HTTPS owner origin trusted by
the Orchestrator's existing owner transport. Without it, workflows that need
this executor fail binding instead of treating the gate as successful.

## Scribe workflow executor

`Orchestrator:KnowledgeOwner:OwnerBaseAddress` enables the selected Scribe
platform executor. It must be an absolute HTTPS owner origin accepted by the
existing trusted-owner transport. Calls forward the current authenticated
actor and tenant selector; configuration does not grant Knowledge access.
Without an owner address, a workflow containing Scribe fails executor binding.
No checked-in deployment is enabled by this source-only configuration.

## Optional periodic issue-sync service channels

Issue sync is disabled as a host capability unless its explicit TLS profiles
are configured. No checked-in runtime snapshot enables it. Orchestrator uses
`Orchestrator:IssueSync:IdentityTls` (`LocalServiceName=Orchestrator`,
`PeerServiceName=IdentityBroker`). Identity requires both
`IdentityBroker:IssueSync:WorkerTls` (`IdentityBroker` to `Orchestrator`) and
`IdentityBroker:IssueSync:ProjectsTls` (`IdentityBroker` to `Projects`), plus
the existing `IdentityBroker:GitHubRepoApp` configuration. Projects uses
`ProjectsConfig:IssueSync:IdentityTls` (`Projects` to `IdentityBroker`).

Each profile uses the existing `RuntimeServiceTlsOptions` fields:
`LocalServiceName`, `LocalServicePrincipalId`, `LocalCertificatePemPath`,
`LocalPrivateKeyPemPath`, `LocalCertificateSha256`, `ListenerPort`,
`PeerServiceName`, `PeerServicePrincipalId`, `PeerOwnerAddress`, and
`PeerCertificateSha256Pins`. Certificate/key paths are absolute; principal
IDs and peer certificates must be distinct, addresses HTTPS owner origins,
and certificate digests SHA-256. Service clients trust the mounted
`/var/run/service-backend-ca/ca.crt`, validate peer names and certificate
pins, and never follow redirects.

Identity's dedicated listener is `Kestrel:Endpoints:IssueSyncWorker:Url`;
Projects' is `Kestrel:Endpoints:IssueSyncIdentity:Url`. Each must be HTTPS
on the profile's own `ListenerPort`, not a public or another private listener.
Client-only profiles do not create listeners. There is no bearer-token
fallback or shared run-authority path.

These are source configuration contracts, not permission to create
certificates, grants or infrastructure. Per-project enable/disable, intervals
and cycle limits are persisted through the
[issue-sync API](api.md#periodic-issue-sync), not environment defaults.

## Hosted model catalog publication

Projects & Config can require AgentHost's pinned client certificate on
`POST /api/projects/{projectId}/configuration/hosted-model-reasoning-catalog`.
Set `ProjectsConfig:HostedModelCatalogPublication:AgentHostCertificateSha256`
to the AgentHost leaf certificate SHA-256 used by the Identity TLS profile.
The request must also include the
caller's ordinary project bearer; neither credential substitutes for the
other. Projects validates client certificates against the mounted
`/var/run/service-backend-ca/ca.crt`, with client-auth purpose, validity,
revocation, and the exact leaf pin. If this setting is absent, catalog
publication is denied.

AgentHost uses its mounted service certificate for this direct owner request.
Gateway-to-AgentHost and AgentHost-from-Gateway traffic is limited to HTTPS
port 8443 by the corresponding Cilium policies.

## Provider removal legacy-claim check channel

Provider removal acceptance (`ProjectsConfig:ProviderRemovalAcceptanceEnabled`)
and the private Broker legacy-claim check channel are disabled by default in
`deploy/k8s/runtime-configs/`. Enabling `ProjectsConfig:ProviderRemovalAcceptanceEnabled`
requires `ProjectsConfig:ProviderRemovalLegacyCheck:Tls` (`RuntimeServiceTlsOptions`
with `LocalServiceName = "Projects"`, `PeerServiceName = "IdentityBroker"`,
`PeerOwnerAddress` pointing to Broker's dedicated listener, and pinned
certificates); Projects & Config fails startup if acceptance is enabled without
that profile.

On Identity Broker, `IdentityBroker:ProviderRemovalLegacyCheck:Tls`
(`LocalServiceName = "IdentityBroker"`, `PeerServiceName = "Projects"`) and
`Kestrel:Endpoints:ProviderRemovalLegacyCheck:Url` must be configured together
on a dedicated port (separate from `8443` and `8444`) with matching
`CiliumNetworkPolicy` ingress/egress between `projects-config` and
`identity-broker`. `Kestrel:Endpoints:ProviderRemovalLegacyCheck:Url` accepts
an exact HTTPS URI or an exact Kestrel wildcard bind address (`https://+:<port>`
or `https://*:<port>` with an optional trailing slash). Identity Broker fails
startup if the Kestrel endpoint is configured without
`IdentityBroker:ProviderRemovalLegacyCheck:Tls`.

When `--provider-removal <file.json>` is passed to `deploy:kustomize` or
`azure:deploy-from-commit`, the renderer sets
`ProjectsConfig__ProviderRemovalAcceptanceEnabled=true`, configures
`ProjectsConfig:ProviderRemovalLegacyCheck:Tls` and
`IdentityBroker:ProviderRemovalLegacyCheck:Tls` on fixed TCP port `8446`
(port name `removal-check`), mounts `projects-config-provider-removal-tls`,
`identity-broker-provider-removal-tls`, and `service-backend-crl`, sets
`ServiceBackendCrl__LoopbackPort` (`8445`) and `ServiceBackendCrl__FilePath`
(`/var/run/service-backend-crl/ca.crl`), and adds `CiliumNetworkPolicy` rules
allowing TCP `8446` and DNS lookup for
`identity-broker.agentweaver.svc.cluster.local`. Both leaf certificates must
chain to `/var/run/service-backend-ca/ca.crt`, include `serverAuth` and
`clientAuth` extended key usages, and carry `http://127.0.0.1:8445/ca.crl`
as their CRL distribution point URL. `ConfigMap/service-backend-crl` must
exist in namespace `agentweaver` with a nonempty `ca.crl` entry.

Use an off-repo JSON file for `--provider-removal <file.json>` with no private
keys or Secret data:

```json
{
  "kind": "agentweaver.provider-removal-overlay",
  "schemaVersion": 1,
  "projectsCertificateSha256": "<64-char-lowercase-sha256-hex>",
  "brokerCertificateSha256": "<64-char-lowercase-sha256-hex>"
}
```

Once enabled on a cluster, omitting `--provider-removal` on a later deploy
stops before writes. Both `agentweaver.projects.config` and
`agentweaver.identity.broker` image digests are verified for removal and
loopback-CRL support before migrations or applies.

- **Certificate rotation:** Replace `projects-config-provider-removal-tls` and
  `identity-broker-provider-removal-tls` Secrets and `service-backend-crl` (if
  the CRL updated), update the SHA-256 digests in the off-repo JSON file, and
  redeploy with `--provider-removal <file.json>`.
- **Rollback:** Set `ProjectsConfig__ProviderRemovalAcceptanceEnabled` to
  `false` while keeping the TLS and CRL channels enabled so pending removals can
  drain, or restore the prior `projects-config-runtime-config`,
  `Deployment/projects-config`, `Deployment/identity-broker`, and
  `Service/identity-broker` and delete `projects-config-provider-removal-network`
  and `identity-broker-provider-removal-network`.
- **Live readback and removal:** Inspect pending requests with
  `agentweaver api` (`provider-requests list`), remove a retained keyless draft
  through `DELETE /api/projects/{projectId}/byok-providers/{providerId}` while
  the project is active, and archive the test project only after removal
  completes.

## Private provider host-request channel

The private channel between Projects & Config and Environment is disabled by
default in `deploy/k8s/runtime-configs/`. When `--provider-host-request <file.json>`
is passed to `deploy:kustomize` or `azure:deploy-from-commit`, the renderer
enables `ProjectsConfig:ProviderHostRequest:Tls` and
`Environment:ProviderHostRequest:Tls` using `RuntimeServiceTlsOptions`, binds
each service's `Kestrel:Endpoints:ProviderHostRequest:Url` to fixed TCP port
`8444` (using `https://+:8444`; exact HTTPS URIs and `https://*:<port>`
wildcard bind addresses with an optional trailing slash are also accepted),
mounts `projects-config-host-request-tls` and
`environment-host-request-tls`, and adds `CiliumNetworkPolicy` rules allowing
TCP `8444` only between `projects-config` and `environment`.

Both leaf certificates must be distinct, chain to
`/var/run/service-backend-ca/ca.crt`, include both `serverAuth` and
`clientAuth` extended key usages, and carry
`http://127.0.0.1:8445/ca.crl` as their CRL distribution point URL. When the
overlay is enabled, it also mounts the mutable `service-backend-crl` ConfigMap
at `/var/run/service-backend-crl` (without `subPath`) and sets
`ServiceBackendCrl__LoopbackPort` (`8445`) and `ServiceBackendCrl__FilePath`
(`/var/run/service-backend-crl/ca.crl`) on both services so Kestrel serves the
signed DER CRL on loopback HTTP only.

When `ProviderHostRequest`, `RuntimePolicyRead`, or `ServiceBackendCrl` is registered on Environment
or Projects & Config and would hide `ASPNETCORE_URLS`, the host promotes a
single valid HTTPS hosting URL (such as `https://+:8443`, with no path base,
query, fragment, or user information) into `Kestrel:Endpoints:MainHttps:Url`
so the main HTTPS port remains bound with the default server certificate and
without client certificates. Unrelated or explicit `Kestrel:Endpoints` entries
(such as `IssueSyncIdentity` or Remote MCP endpoints),
`preferHostingUrls=true`, and multi-URL or non-HTTPS hosting URLs are left
unchanged; same-port conflicts with `ProviderHostRequest`, `RuntimePolicyRead`, or
`ServiceBackendCrl:LoopbackPort` fail startup. Once enabled on a cluster,
omitting `--provider-host-request` on a later deploy stops before writes.

## Private runtime policy read channel

Orchestrator reads current Platform and Project native ACS policy heads for an
accepted run over a dedicated mutual-TLS channel to Projects & Config on TCP
port `8447`:

- **Projects & Config listener (`ProjectsConfig:RuntimePolicyRead:Tls`):** Uses
  `RuntimeServiceTlsOptions` (`LocalServiceName=Projects`,
  `PeerServiceName=Orchestrator`) and binds
  `Kestrel:Endpoints:RuntimePolicyRead:Url` to TCP port `8447`
  (`https://+:8447`). It serves
  `GET /internal/runtime-policy/projects/{projectId}/runs/{runId}` with
  `Cache-Control: no-store` only on port `8447` to Orchestrator's pinned
  client certificate, and requires an exact run-bound caller token
  (`api.read`, `projects.orchestrator`, no `purpose`), an accepted run
  selection, and active `Orchestrator` role membership before and after the
  read-only database snapshot.
- **Orchestrator client (`Orchestrator:RuntimePolicyRead:Tls`):** Uses
  `RuntimeServiceTlsOptions` (`LocalServiceName=Orchestrator`,
  `PeerServiceName=Projects`, `PeerOwnerAddress=https://projects-config.agentweaver.svc.cluster.local:8447/`).
  If the channel is not configured, runtime policy reads fail closed with
  `runtime_native_policy_unavailable` instead of calling the public
  administrator policy route.
- **Network policy:** `projects-config-network` allows ingress on TCP `8447`
  only from `orchestrator`, and `orchestrator-owner-network` allows egress on
  TCP `8447` only to `projects-config`. `AgentHost` has no access to port
  `8447`.
- **Deployment and rollback order:** Pass `--runtime-policy-read <file.json>`
  to `deploy:kustomize` or `azure:deploy-from-commit`. The renderer mounts the
  dedicated `projects-config-runtime-policy-read-tls` and
  `orchestrator-runtime-policy-read-tls` Secrets at
  `/var/run/projects-config-runtime-policy-read-tls` and
  `/var/run/orchestrator-runtime-policy-read-tls` without modifying the public
  `projects-config-tls` or `orchestrator-tls` Secrets or the Projects Broker pin.
  It also mounts `ConfigMap/service-backend-crl` at `/var/run/service-backend-crl`
  and sets `ServiceBackendCrl__LoopbackPort=8445` and
  `ServiceBackendCrl__FilePath=/var/run/service-backend-crl/ca.crl` on both
  deployments, allowing identical overlap with provider overlays and preserving
  the main HTTPS listener on port `8443` (see the
  [main HTTPS and private listeners specification](https://github.com/sabbour/agentweaver/blob/v1/docs/specs/main-https-private-listeners.md)).
  Both dedicated certificates must be distinct from the public HTTPS leaves,
  chain to `ConfigMap/service-backend-ca` (`ca.crt`), carry both `serverAuth`
  and `clientAuth` extended key usages, include the service DNS SAN
  (`projects-config.agentweaver.svc.cluster.local` or
  `orchestrator.agentweaver.svc.cluster.local`), and include
  `http://127.0.0.1:8445/ca.crl` as their CRL distribution point.   Before any cluster write (including `deploy-from-commit` bootstrap writes),
  the deployer verifies image loopback-CRL support, `ConfigMap/service-backend-crl`
  presence, and both staged certificates and pins (CA issuance, EKUs, service
  DNS names, and distinctness from the public HTTPS leaves). Operators must run
  the mandatory OpenSSL preflight to verify CRL signature, freshness
  (`lastUpdate`/`nextUpdate`), `http://127.0.0.1:8445/ca.crl` CDP, and
  non-revocation against the staged certificates before rollout (see the
  [Azure deployment guide](../guide/deploy-to-azure.md)); the deploy script
  does not validate CRL signature or freshness.
  `deploy:kustomize` waits for `deployment/projects-config` readiness before
  applying `deployment/orchestrator`. If a rollout fails, restore Orchestrator
  first, then Projects & Config, and remove the two dedicated Secrets only after
  neither workload mounts them.

## Native ACS policy

The shared `Agentweaver.Policy.Acs` library adds no runtime-configuration key
and no host activation. The deployed v4 Policy path continues to use its
existing YAML adapter.

## Configuration rules

- The runtime ConfigMaps use environment-variable names with `__` between
  configuration sections. In C# configuration paths, `__` corresponds to
  `:`.
- The checked-in JSON files are source snapshots. Replace target-specific
  values only with approved values for the selected environment.
- Do not store passwords, OAuth client secrets, PFX passwords, tokens, or
  private keys in these JSON files. Supply them through the operator-managed
  Kubernetes Secrets named by the deployment.
- The PostgreSQL workload connections use Entra workload identity. They omit
  passwords and use `SSL Mode=VerifyFull`.
- A provider `ResourceId` is a stable label stored with the resource data. It
  must never change. `ResourceGeneration` must be at least `1`; increase it
  only after the resource is wiped or replaced.
- Unless a row gives a default, the setting is required by the owning host or
  provider. A required value has no development fallback.
- A grouped path such as `<Service>__Database__WorkloadIdentity__ClientId`
  represents that exact suffix under each service prefix named in its row.

The checked-in runtime snapshots contain non-secret managed AKS hostnames,
the PostgreSQL endpoint and role names, workload-identity client IDs, and the
Key Vault URI. This describes source files; it does not prove that the target
resources exist, that bootstrap ran, or that the values are current. The nine
shared-service runtime snapshots do not carry the
`agentweaver.io/runtime-config-status: incomplete` or
`agentweaver.io/runtime-config-incomplete-reason` annotations.

The deploy gate rejects shared-service runtime ConfigMaps marked `incomplete`.
Completion is represented by removing both annotations after resolving and
verifying the inputs, not by setting a new status value. Completed ConfigMaps
must contain no unresolved `CHANGEME-*` markers and must still satisfy the
normal installation and workload-identity checks. Removing the annotations
does not provision Secrets, deploy workloads, or prove live service readiness.

Identity Broker signing is a separate deploy-time prerequisite. The
`scripts/azure/lib/identity-broker-state.mjs` helper creates or validates the
`identity-broker-signing` Kubernetes Secret and the retained
`identity-broker-key-ring` PVC. Signing PFX/password material goes directly
into the Kubernetes Secret; this path does not require a Key Vault write.
Existing signing state is validated, not replaced or rotated. The Broker's
Key Vault settings remain required for secret redemption, not signing-state
persistence.

For end-to-end deployment, see
[Deploy Agentweaver to Azure](../guide/deploy-to-azure.md). For provider
selection, see [Configure providers](../guide/configure-providers.md).

## Update an immutable ConfigMap

Most checked-in runtime ConfigMaps are immutable. For the existing-installation
procedure and its limits, see
[Replace an immutable runtime ConfigMap](../guide/deploy-to-azure.md#replace-an-immutable-runtime-configmap).

When `deploy:kustomize` activates `projects-config-runtime-config`, it ignores
only retained Succeeded Pods owned by a Projects & Config migration or credential
settlement Job. The Pod must use the Projects & Config migration identity and
must not reference the runtime ConfigMap.

Before `deploy:kustomize` runs a migration or writes to Kubernetes, it requires
the live `identity-broker-runtime-config-v4` ConfigMap to match the complete
rendered Broker map, including `data`, `binaryData`, and `immutable`. The
Broker Deployment must reference that map. A missing, malformed, or different
map stops deployment. When the check passes, the helper omits the unchanged
Broker map from the final apply. The helper does not create, replace, or repair
that map. For a first install, the separate ConfigMap-only stage creates the
map after it validates the target-rendered source, Broker identity and
federation, managed certificates, callback, and create permission. It creates
no other resource. See the
[first-install deployment order](../guide/deploy-to-azure.md#first-install-broker-configmap-order).

## PostgreSQL connection and workload identity

These settings appear in the service runtime maps. Use the prefix shown in the
first column to form the complete key.

| Prefix or key | Contract | Default and how to obtain it |
| --- | --- | --- |
| `ConnectionStrings__IdentityBroker`, `ConnectionStrings__Environment`, `ConnectionStrings__EventsAndSessions`, `ConnectionStrings__Knowledge`, `ConnectionStrings__Orchestrator`, `ConnectionStrings__ProjectsConfig` | Password-free PostgreSQL connection string. Set the correct server, database, and Entra role for the owning service; require `SSL Mode=VerifyFull`. The runtime role name must match that service's managed identity name. | No default. Obtain the server FQDN with `az postgres flexible-server show --resource-group <resource-group> --name <server> --query fullyQualifiedDomainName --output tsv`. Use the database and role values from the approved database bootstrap; do not infer the role from the Entra administrator listing. |
| `<Service>__Database__WorkloadIdentity__TenantId` | Entra tenant GUID for the database workload identity. Present for `Environment`, `EventsAndSessions`, `Knowledge`, `Orchestrator`, and `ProjectsConfig`. | No default. Read the selected tenant with `az account show --query tenantId --output tsv`. |
| `<Service>__Database__WorkloadIdentity__ClientId` | Client ID of the user-assigned managed identity federated to that service's Kubernetes ServiceAccount. Present for the same five services. | No default. Read it with `az identity show --resource-group <resource-group> --name agentweaver-id-<service> --query clientId --output tsv`. Confirm that the federated credential subject names the exact namespace and ServiceAccount. |
| `<Service>__Database__WorkloadIdentity__TokenFilePath` | Absolute path to the projected workload-identity token file in the pod. Present for the same five services. | No default. Use the path configured by the workload-identity projection in the checked-in ServiceAccount and Deployment profile. Do not invent a path. |

The `IdentityBroker` database connection is configured at
`ConnectionStrings__IdentityBroker`. Its separate migration connection is
operator-supplied to the migration Job and is not a runtime ConfigMap setting.
The runtime identity does not own the schema or run migrations.

### Identity Broker migration history and grants

At startup, the Broker calls EF Core `GetPendingMigrationsAsync`. EF reads
`identity_broker.__ef_migrations_history` to compare applied migrations with
the executable. The migration role, `agentweaver-id-identity-broker-migration`
in the checked-in profile, owns the schema and history table. The runtime
role, `agentweaver-id-identity-broker`, requires schema `USAGE` and table
`SELECT`. It must not receive history writes or schema creation.

The separate `--migrate` command requires
`IdentityBroker__Migration__RuntimeRole` in addition to its migration connection
and workload-identity settings. The checked-in migration Job supplies the
runtime role explicitly. After migrations, the command applies the canonical
[runtime grant definition](https://github.com/sabbour/agentweaver/blob/v1/infra/bicep/postgres-identity-runtime-grants.sql)
as the migration owner and verifies the exact table permissions. Repeating
the command applies missing grants even when no migration is pending.

The runtime role needs `SELECT`, `INSERT`, and `UPDATE` on credential heads and
write claims. It needs `SELECT` and `INSERT` on credential history. Database
guards allow a claim to move from `Claimed` to `Quarantined` or `Completed`;
they reject other updates and all deletes. The runtime role cannot truncate the
claim or history tables. See
[model-provider credential references](../architecture/identity-secrets.md#model-provider-credential-references)
for the recovery behavior.

Initial database bootstrap grants schema access only. If migrations have not
run, bootstrap reports `IDENTITY_POSTGRES_RUNTIME_GRANTS_PENDING`; that result
does not prove runtime readiness. After migration, read-only bootstrap
verification checks the full explicit table set, including history `SELECT`
and the absence of history writes. Missing grants fail verification without
repairing them.

For an existing database that fails with SQLSTATE `42501` on this history
table, obtain approval before changing permissions. The narrow repair in the
`agentweaver` database on `agentweaver-pg.postgres.database.azure.com` is:

```sql
GRANT SELECT ON TABLE identity_broker.__ef_migrations_history
TO "agentweaver-id-identity-broker";
```

Run it through the approved private database connection as the table owner,
`agentweaver-id-identity-broker-migration`, or an approved administrator with
grant authority on that table. This lets the runtime check applied migrations;
it does not let the runtime change history or run migrations.

Merging source does not change live grants. After separate approval, running
the migration Job with an image built from this fix applies the canonical
grants without a manual `GRANT`. Rerunning an older migration image does not.
The guarded operator bootstrap can also apply the canonical grant file after
migration; it changes all listed table grants, not just history access.

<span id="p1-migration-job-settings"></span>

### PostgreSQL migration Job settings

The [database maintenance runner](../guide/database-maintenance.md) runs the
Environment, Orchestrator, and Events & Sessions images with `--migrate` as Kubernetes Jobs.
The Jobs in `deploy/k8s/migrations/p1-postgres` set these keys. `<Service>` is
`Environment`, `Orchestrator`, or `EventsAndSessions`.

Events & Sessions validates its Sessions and Messaging options before it enters
the migration branch. Its Job sets every option explicitly and keeps each value
equal to the Events & Sessions runtime configuration; it does not rely on code
defaults. Environment and Orchestrator enter their migration branches before
loading normal runtime settings, so their Jobs need the migration connection,
identity, and grant-plan settings instead.

| Key | Contract | Default and how to obtain it |
| --- | --- | --- |
| `ConnectionStrings__EnvironmentMigration`, `ConnectionStrings__OrchestratorMigration`, `ConnectionStrings__EventsAndSessionsMigration` | Password-free connection string whose user is `agentweaver-id-p1-postgres-migration`, the schema owner after the ownership handover. | No default. The kustomization sets the server name. |
| `<Service>__Migration__WorkloadIdentity__TenantId`, `__ClientId`, `__TokenFilePath` | Workload identity of the `p1-postgres-migration` ServiceAccount. | The runner sets the client ID from its identity deployment. The manifest holds a zero placeholder that is never applied. |
| `<Service>__Migration__RuntimeRole` | Runtime role that receives the planned grants: `agentweaver-id-environment`, `agentweaver-id-orchestrator`, or `agentweaver-id-events-and-sessions`. Optional. | Set by the Job manifest. Without it, `--migrate` applies migrations only. |
| `<Service>__Migration__PlanSha256` | SHA-256 of the reviewed plan embedded in the image. Required when the runtime role is set, and required by `Agentweaver.Environment --provision-platform-policy-peer-roles`. | Set by the Job manifest. The run fails before it connects when the hash, role, schema, or compiled migration catalog differs from the plan. |
| `Environment__Migration__PlatformPolicyWorkerRole`, `Environment__Migration__PlatformPolicyWriterRole` | Optional role names for `Agentweaver.Environment --provision-platform-policy-peer-roles`. | Default to `agentweaver-id-environment-platform-policy-worker` and `agentweaver-id-environment-platform-policy-writer`. Any value that differs from the reviewed plan fails before connecting. |

With the runtime role set, a run applies only the grants the plan names, reads
each grant back, and prints one `P1_POSTGRES_RUNTIME_GRANTS_VERIFIED` line with
the service, schema, role, plan hash, and applied versions. The runner requires
that line.

The Events & Sessions Job also repeats the Sessions and Messaging settings from
`events-and-sessions-runtime-config.json`. Keep its `Provider` and `Messaging`
environment values identical to that file.

## Identity Broker settings

The `identity-broker-runtime-config.json` map supplies the issuer, upstream
OpenID Connect provider, client registrations, data-protection path, and
Key Vault redemption settings. It also supplies the optional browser origin
used for direct Broker calls. Keep client secrets and signing material in
Secrets.

The source configuration statically registers the public `agentweaver-cli`
client with its Gateway audience, allowed scopes, and exact loopback callback
`http://127.0.0.1:49173/oauth/callback`. The Broker does not dynamically
register this client. The checked-in map is not live configuration: replacing
an immutable ConfigMap and rolling out the Broker are separate, explicitly
authorized operations. Building or running the CLI does not apply either
change. See the [CLI guide](../guide/cli.md) for local setup.

| Setting | Contract |
| --- | --- |
| `IdentityBroker__Issuer` | Required Broker issuer. Use the exact externally reachable HTTPS issuer used by the Gateway and clients. |
| `IdentityBroker__ExternalProvider__Authority` | Required HTTPS authority for the single upstream OpenID Connect provider. Obtain it from that provider's application-registration instructions. |
| `IdentityBroker__ExternalProvider__ClientId` | Required client ID registered with the upstream provider. |
| `IdentityBroker__ExternalProvider__ClientSecret` | Optional. Store it in `identity-broker-client-secrets` only when the upstream client is confidential. A public client uses authorization-code flow with PKCE and has no secret. |
| `IdentityBroker__ExternalProvider__MetadataAddress` | Optional discovery-metadata override. Production normally derives metadata from `Authority`; use an override only when the approved provider requires it. |
| `IdentityBroker__WebOrigin` | Optional exact HTTPS origin for direct Broker browser calls. It must not contain credentials, a path, a query, or a fragment. It is required when GitHub Copilot, GitHub Repo App, or Remote MCP OAuth is configured. |
| `IdentityBroker__Clients__<index>__ClientId` | Required ID of an explicitly seeded Broker OAuth client. The Broker does not enable dynamic client registration. |
| `IdentityBroker__Clients__<index>__DisplayName` | Required operator-facing client name. |
| `IdentityBroker__Clients__<index>__Type` | Required enum: `Public` or `Confidential`. PKCE with S256 is required for both types. |
| `IdentityBroker__Clients__<index>__RedirectUris__<item>` | One or more exact redirect URIs registered for that client. The Broker does not accept a caller-selected redirect. |
| `IdentityBroker__Clients__<index>__Scopes__<item>` | One or more explicitly allowed scopes. |
| `IdentityBroker__Clients__<index>__Resources__<item>` | One or more token audiences approved for that client. |
| `IdentityBroker__DataProtectionKeyPath` | Required path for the durable ASP.NET Data Protection key ring. Mount the retained key-ring volume at this path. |
| `IdentityBroker__RuntimeBootstrap__OrchestratorOwnerAddress` | Required with the other runtime-bootstrap settings when that section is configured. Use the absolute HTTPS Orchestrator service root `https://orchestrator.agentweaver.svc.cluster.local:8443/`. |
| `IdentityBroker__RuntimeBootstrap__EnvironmentOwnerAddress` | Required with the other runtime-bootstrap settings when that section is configured. Use the absolute HTTPS Environment service root `https://environment.agentweaver.svc.cluster.local:8443/`. |
| `IdentityBroker__RuntimeBootstrap__BootstrapLifetime` | Required positive `TimeSpan` in `hh:mm:ss` form. The canonical source value is `00:01:00`; there is no code default. |
| `IdentityBroker__RuntimeBootstrap__SourceLifetime` | Required positive `TimeSpan` in `hh:mm:ss` form. The canonical source value is `00:10:00`; there is no code default. |
| `IdentityBroker__SecretRedemption__Audience` | Required HTTPS audience for the secret-redemption endpoint. |
| `IdentityBroker__SecretRedemption__VaultHost` | Required exact public Key Vault host used by the Kubernetes egress policy. Set it to the lowercase host from the vault URI derived from `keyVaultName` in the reviewed Bicep parameter file. |
| `IdentityBroker__SecretRedemption__VaultUri` | Required URI of the Key Vault secrets backend. Set it from the same reviewed `keyVaultName`; obtain the deployed value with `az keyvault show --resource-group <resource-group> --name <key-vault-name-from-reviewed-parameters> --query properties.vaultUri --output tsv`. The host must match `IdentityBroker__SecretRedemption__VaultHost`. |
| `IdentityBroker__SecretRedemption__ByokVaultUri` | Optional HTTPS root for model-provider BYOK references. It must name a supported Key Vault and differ from `VaultUri`. Omission preserves current startup behavior; BYOK references fail closed until this vault is configured. A recorded reference stops resolving if its exact root changes; it is not redirected. |
| `IdentityBroker__SecretRedemption__ByokVaultHost` | Required with `ByokVaultUri`. Set it to the lowercase host from that URI; the Broker checks the host and the exact recorded vault root before redemption. When `ByokVaultUri` is absent, this setting defaults to `VaultHost`. |
| `IdentityBroker__SecretRedemption__WorkloadIdentityTenantId` | Required Entra tenant GUID for the Broker's Key Vault identity. |
| `IdentityBroker__SecretRedemption__WorkloadIdentityClientId` | Required client ID of the Broker's user-assigned managed identity. |
| `IdentityBroker__SecretRedemption__WorkloadIdentityTokenFilePath` | Required absolute path to the projected Broker workload-identity token file. |

The runtime-bootstrap section is optional in code, but the canonical Broker map
requires all four settings to compose runtime bootstrap and source routes. An
absent section leaves the existing runtime credential route group unmapped;
an incomplete or invalid section fails at startup. A grant can expire before
its configured lifetime because its registration or actor bearer expires
first. Source refresh does not renew either authority. Changing an `envFrom`
source requires a Broker restart. The checked-in map is immutable; its
replacement requires a separately approved operation. See
[Replace an immutable runtime ConfigMap](../guide/deploy-to-azure.md#replace-an-immutable-runtime-configmap).

The following `IdentityBrokerOptions` settings are required by the host but
come from the operator-managed Secret or an optional feature configuration,
not from the checked-in non-secret runtime map:

| Configuration path | Contract |
| --- | --- |
| `IdentityBroker:Signing:PfxPath` | Required path to the signing PFX mounted from `identity-broker-signing`. |
| `IdentityBroker:Signing:PfxPassword` | Required PFX password from the same Kubernetes Secret. Never put it in a ConfigMap. |
| `IdentityBroker:RunBinding:*` | Optional private Broker-to-Projects owner address, audience, and certificate/trust-bundle SHA-256 pins. The channel carries run-binding proofs. Legacy credential publication returns `503`. |
| `IdentityBroker:RemoteMcpOAuth:*` | Optional remote OAuth allowlist. When enabled, it requires Projects and Environment owner roots and at least one provider. Each provider requires an issuer, client ID, redirect URI, at least one approved resource and scope, and at least two approved OAuth endpoints. The Broker rejects values outside this allowlist. |
| `IdentityBroker:CopilotConnection:*` | Optional GitHub Copilot user OAuth settings. Requires a Projects owner root address, client ID, exact HTTPS callback URI, and exact Key Vault client-secret name and version. |
| `IdentityBroker:GitHubRepoApp:*` | Optional GitHub OAuth and App settings. Requires OAuth client ID and secret, HTTPS callback URI, positive App ID, App slug, and exact Key Vault private-key secret name and version. Store the OAuth secret in an existing Kubernetes Secret and configure only its name/key reference. |

### Installer input for optional GitHub providers

The Azure installer accepts a non-secret JSON file through
`--identity-broker-provider-config`. It uses this input to render or activate
the optional Copilot and GitHub Repo App settings. The input field names and
types are:

| Input field | Type and contract |
| --- | --- |
| `IdentityBroker.WebOrigin` | Required string. Exact HTTPS origin with no path, query, or fragment. |
| `IdentityBroker.CopilotConnection` | Optional object. If present, all fields below are required. |
| `IdentityBroker.CopilotConnection.ProjectsOwnerAddress` | HTTPS Projects owner root address. It has no path other than `/`, query, or fragment. |
| `IdentityBroker.CopilotConnection.ClientId` | Non-empty Copilot client ID. |
| `IdentityBroker.CopilotConnection.CallbackUri` | Exactly `<WebOrigin>/auth/github/copilot-app/callback`. |
| `IdentityBroker.CopilotConnection.ClientSecretReference.Id` | Exact managed Key Vault secret name, not a full URL. It has 1–127 ASCII letters, digits, or hyphens. This is a reference, not a secret value. |
| `IdentityBroker.CopilotConnection.ClientSecretReference.Version` | Exact managed Key Vault secret version: 1–256 ASCII letters, digits, periods, underscores, hyphens, or colons. |
| `IdentityBroker.GitHubRepoApp` | Optional object. If present, all fields below and the SecretKeyRef are required. |
| `IdentityBroker.GitHubRepoApp.OAuthClientId` | Non-empty GitHub OAuth client ID. |
| `IdentityBroker.GitHubRepoApp.CallbackUri` | Exactly `<WebOrigin>/auth/github/repo-app/callback`. |
| `IdentityBroker.GitHubRepoApp.AppId` | Positive JSON integer. |
| `IdentityBroker.GitHubRepoApp.AppSlug` | Non-empty slug with letters, digits, hyphens, or underscores. |
| `IdentityBroker.GitHubRepoApp.PrivateKeySecretId` | Exact managed Key Vault private-key secret name, not a full URL. It has 1–127 ASCII letters, digits, or hyphens. This is a reference, not a secret value. |
| `IdentityBroker.GitHubRepoApp.PrivateKeySecretVersion` | Exact managed Key Vault secret version: 1–256 ASCII letters, digits, periods, underscores, hyphens, or colons. |
| `SecretBindings.IdentityBroker__GitHubRepoApp__OAuthClientSecret.SecretKeyRef.Name` | Existing Kubernetes Secret name. Required when Repo App is configured. |
| `SecretBindings.IdentityBroker__GitHubRepoApp__OAuthClientSecret.SecretKeyRef.Key` | Existing key in that Secret. Required when Repo App is configured. |

Do not put the OAuth client secret, private key, or any other secret value in
the input file. Repo App OAuth uses an explicit
`valueFrom.secretKeyRef` for `IdentityBroker__GitHubRepoApp__OAuthClientSecret`.
Kubernetes gives an explicit container `env` entry precedence over a matching
key from `envFrom`. The installer preserves other `envFrom` sources and never
reads Secret data.

The checked-in Identity Broker Deployment has an optional broad Secret
`envFrom`. For this source, include both provider objects; omitting either
could leave settings supplied by that Secret. The parser rejects omitted
sections, empty or partial objects, unknown fields, duplicate JSON keys, and
invalid callback values. Its errors identify a field without echoing values.
See [Configure the optional GitHub providers](../guide/deploy-to-azure.md#configure-the-optional-github-providers)
for offline rendering, manual registration, activation, and recovery.

The Broker always maps `GET /auth/github/repo-app/status`. After the existing
session and owner checks, an unconfigured Repo App returns HTTP `503` with
`{"error":"github_repo_app_not_configured"}` and `Cache-Control: no-store`.
The Web client shows an operator setup message. The route and its CORS policy
do not change when the optional service is absent.

`IdentityBroker:Clients` must contain at least one client. Each client requires
a nonempty redirect URI list, scope list, and resource list. A confidential
client's secret belongs in `identity-broker-client-secrets`; a public client
omits it. The Broker reconciles only these declared clients at startup.

## Gateway and retained MCP compatibility settings

The checked-in release/Kustomize composition still includes MCP compatibility
image, workload and ingress resources. Their presence does not make MCP a
supported product or acceptance surface. Supported client paths are
Gateway/API, browser and native .NET CLI. Outbound remote MCP connections are
separate.

| Setting | Contract |
| --- | --- |
| `Identity__Issuer` | Required absolute HTTPS Broker issuer. A path is allowed when it is part of the issuer. |
| `Identity__Audience` | Required absolute HTTPS audience. Do not include credentials, a query, or a fragment. |
| `Gateway__Owners__Projects` | Required HTTPS service root for Projects & Config. |
| `Gateway__Owners__Orchestrator` | Required HTTPS service root for Orchestrator. |
| `Gateway__Owners__Knowledge` | Required HTTPS service root for Knowledge. |
| `Gateway__Owners__Events` | Required HTTPS service root for Events & Sessions. |
| `Gateway__Owners__IdentityBrokerAddress` | Required HTTPS service root for Identity Broker. |
| `Gateway__Owners__Environment` | Optional HTTPS service root for Environment. The Remote MCP connection directory route uses it. Without it, the route returns 503 `owner_not_configured`. |
| `Gateway__WebOrigin` | Required exact HTTPS Web origin. It must not contain a path, wildcard, credentials, query, or fragment. |
| `Gateway__OwnerRequestTimeoutSeconds` | Optional Gateway setting. Integer from `1` through `120`; default is `15`. |
| `Gateway__BaseAddress` | Required HTTPS Gateway service root for the retained MCP compatibility host. |

`readRunStatus` and `readSessionStatus` use the greater of
`Gateway__OwnerRequestTimeoutSeconds` and 60 seconds. The setting remains the
ordinary/default timeout. Dispatch and retail routes keep their existing
explicit overrides.

Gateway and the retained MCP compatibility host reject owner/root addresses
with credentials, queries, or fragments. Owner addresses identify fixed
services; callers cannot override them.

The compatibility `mcp-runtime-config.json` map contains `Identity__Issuer`,
`Identity__Audience`, and `Gateway__BaseAddress`. Its Gateway request deadline
is fixed at 10 seconds in that host; it is not a runtime setting.

## Knowledge settings

The `knowledge-runtime-config.json` map contains these settings:

| Setting | Contract |
| --- | --- |
| `ConnectionStrings__Knowledge` | Required password-free connection to the Knowledge PostgreSQL database. Set `Username` to the Entra PostgreSQL role whose name matches the Knowledge managed identity. Require `SSL Mode=VerifyFull`. |
| `Knowledge__Database__WorkloadIdentity__TenantId` | Required Entra tenant GUID for the Knowledge database identity. |
| `Knowledge__Database__WorkloadIdentity__ClientId` | Required client ID for the Knowledge database identity. |
| `Knowledge__Database__WorkloadIdentity__TokenFilePath` | Required absolute path to the projected token file. |
| `Identity__Issuer` | Required HTTPS Broker issuer used to validate service tokens. |
| `Identity__Audience` | Required nonempty service-token audience. |
| `ProjectsConfig__BaseAddress` | Required HTTPS Projects & Config service root. |
| `Knowledge__Events__BaseAddress` | Required HTTPS Events & Sessions service root. |
| `Knowledge__Events__Audience` | Required audience used when Knowledge calls Events. |
| `Knowledge__Provider__ResourceId` | Required stable label for the Memory store. It must never change. Use `agentweaver.knowledge` for the documented deployment. |
| `Knowledge__Provider__DatabaseName` | Required database name; it must match the live PostgreSQL connection. |
| `Knowledge__Provider__ResourceGeneration` | Required integer at least `1`. Increase only after the Memory store is wiped or replaced. |
| `Knowledge__Provider__Schema` | PostgreSQL schema. Default is `knowledge`; must be lowercase, at most 63 characters, and not `public`, `pg_catalog`, `information_schema`, or a name beginning with `pg_`. |
| `Knowledge__Provider__OptionsRevision` | Provider options revision. Default is `native-postgres-memory-v1`. |
| `Knowledge__Provider__OptionsSchemaVersion` | Provider options schema version. Default is `1`; other versions are rejected. |

The runtime options also support `Knowledge:Context:MaximumCandidates`
(default `1000`, range `1`-`10,000`), `Knowledge:Context:MaximumItems`
(default `20`, range `1`-`100`), and `Knowledge:Context:MaximumTokens`
(default `4000`, range `1`-`16,000`). These optional limits are not present in
the checked-in Knowledge ConfigMap.

### Optional Memory provider options

These settings are read only when their configuration section exists. They do
not register a provider or change the default catalog.

| Section and settings | Contract |
| --- | --- |
| `Knowledge:CosmosProvider:Endpoint` | Required root HTTPS endpoint when Cosmos is configured. No credentials, path beyond `/`, query, or fragment. |
| `Knowledge:CosmosProvider:DatabaseId`, `ContainerId` | Required resource names of at most 255 characters; start with an ASCII letter or digit and contain only ASCII letters, digits, `-`, or `_`. |
| `Knowledge:CosmosProvider:ResourceId`, `ResourceGeneration`, `OptionsRevision` | Required stable resource token (maximum 256 characters), positive generation, and revision token (maximum 128 characters). The resource ID must never change; change the generation only after wipe or replacement. |
| `Knowledge:CosmosProvider:OptionsSchemaVersion` | Defaults to and must equal `1`. The existing container must also have partition key `/projectId`, the required composite index, and the non-expiring default TTL. |
| `Knowledge:RedisProvider:Endpoint` | Required `rediss://` URI with an explicit port. No credentials, path beyond `/`, query, or fragment. TLS is always enabled. |
| `Knowledge:RedisProvider:ResourceId`, `ResourceGeneration`, `OptionsRevision` | Required resource token, positive generation, and options revision. Tokens are at most 256 characters; revision is at most 128. |
| `Knowledge:RedisProvider:OptionsSchemaVersion` | Defaults to and must equal `1`. |
| `Knowledge:RedisProvider:Database` | Redis database index from `0` through `15`; default is `0`. |
| `Knowledge:RedisProvider:KeyPrefix` | Defaults to `agentweaver:knowledge`; maximum 128 characters, using ASCII letters, digits, `.`, `_`, `-`, or `:`. |
| `Knowledge:RedisProvider:UserName`, `Password` | Optional ACL credentials. Supply both or neither. Username is at most 256 allowed token characters. Password is 1-4096 characters and cannot contain control characters. Keep the password in a Secret. |

The Redis adapter also checks that the server is a standalone primary with
AOF set to `always`, no eviction, no replicas or cluster, and non-expiring
data. Neither optional provider provisions its database or container.

## Projects & Config settings

The `projects-config-runtime-config.json` map contains:

| Setting | Contract |
| --- | --- |
| `ConnectionStrings__ProjectsConfig` | Required password-free PostgreSQL connection with the Projects runtime Entra role and `SSL Mode=VerifyFull`. |
| `ProjectsConfig__Database__WorkloadIdentity__TenantId` | Required Entra tenant GUID. |
| `ProjectsConfig__Database__WorkloadIdentity__ClientId` | Required user-assigned managed identity client ID federated to the Projects ServiceAccount. |
| `ProjectsConfig__Database__WorkloadIdentity__TokenFilePath` | Required absolute projected-token path. |
| `ProjectsConfig__Authentication__Authority` | Required absolute HTTPS Broker authority. |
| `ProjectsConfig__Authentication__Audience` | Required token audience for Projects & Config. |
| `ProjectsConfig__Authentication__BrokerRunBindingAudience` | Optional private Broker proof audience for run binding. When enabled, it must match `IdentityBroker__RunBinding__ProjectsAudience`. Legacy credential publication returns `503`. |
| `ProjectsConfig__Tls__CertificatePath`, `ProjectsConfig__Tls__KeyPath` | Absolute paths to the leaf certificate and private key in the existing read-only `projects-config-tls` mount. Required together with the private Broker audience. |
| `ProjectsConfig__Tls__ServerCertificateSha256` | SHA-256 pin of the exact Projects leaf certificate. It must match `IdentityBroker__RunBinding__ProjectsServerCertificateSha256`; the Broker separately pins the trusted client CA bundle. |
| `ProjectsConfig__Knowledge__BaseAddress` | Required HTTPS Knowledge service root. Projects uses the mounted backend CA and forwards the current caller's bearer and tenant selector to read private agent history. |
| `ProjectsConfig__GovernanceCheckpoints__ContainerUri` | Optional HTTPS Blob container URI for retained governance checkpoints. Use the container root URI, not an account URI or a blob path. When unset, Projects does not write checkpoint exports to Azure. |
| `ProjectsConfig__ProviderReferenceReservationsEnabled` | Optional Boolean. Defaults to `false`. Follow the [reference rollout and recovery contract](./contracts.md#model-provider-draft-metadata) before enabling new reservations. Authorized namespace-bound replays and reads work while it is off. |
| `ProjectsConfig__ProviderRemovalAcceptanceEnabled` | Optional Boolean. Defaults to `false`. Enables new `DELETE` provider-removal acceptance in Projects & Config. Apply Projects and Broker migrations and deploy the private Broker settlement worker before setting this to `true`. New removals return `503` (`provider_removal_unavailable`) while it is off; authorized exact replays (`202`/`204`, `409` on fingerprint mismatch, `404` on archived/missing projects) and private Broker settlement continue to work, so operators can disable acceptance without stalling pending removals. |
| `ProjectsConfig__PrivilegedSetup__ApprovedIssuer` | Exact issuer approved for the privileged project-setup command: `https://agentweaver.6ad4aaa13923a30001c83518.eastus2euap.aksapp.io/`. |
| `ProjectsConfig__PrivilegedSetup__ApprovedTenantId` | Exact approved Entra tenant: `72f988bf-86f1-41af-91ab-2d7cd011db47`. |
| `ProjectsConfig__PrivilegedSetup__ApprovedSubject` | Exact approved caller subject: `518f1ce8-8eb0-4f5f-a719-f742b8ed9ed0`. This is the approved user's Identity Broker user ID, which the Broker issues as the token `sub` claim. It is not the Entra object ID. Do not add another subject or role. |
| `AgentHost__ModelBindingsRevision` | Optional. A read-only copy of the AgentHost model-binding revision. Set it together with at least one binding below, and use the same value as AgentHost. When both the revision and the bindings are absent, model choices are reported as `unavailable`. |
| `AgentHost__ModelBindings__<reference>__SourceMode` | Required for each copied binding: `HostedCopilot` or `Byok`, matching AgentHost. |
| `AgentHost__ModelBindings__<reference>__Enabled` | Required for each copied binding: `true` or `false`. Disabled bindings are not offered as choices. |
| `AgentHost__ModelBindings__<reference>__SupportedReasoningEfforts__<n>` | Optional. Indexes start at `0` with no gaps; values are unique entries from `none`, `minimal`, `low`, `medium`, `high`, and `xhigh`. For `Byok`, list only levels the model supports. These are the levels offered in project settings, and an enabled `Byok` binding with no levels is not offered because no run can start with it. For `HostedCopilot`, any listed levels are ignored: AgentHost publishes levels read from its live SDK catalog, while every run still checks its requested level at startup. |

The model-binding copy holds only eligibility fields. The profile renderer and
the service reject model IDs, `Provider` fields (URLs, headers, API versions),
credential references, `PromptCapacityTokens`, and any other binding field.
Reference names cannot contain `:` or `__`, because the service reads both as
configuration hierarchy separators.
AgentHost keeps the full bindings and checks the selected binding again when a
run starts. When you change the AgentHost bindings, update this copy with the
same references, source modes, enabled states, reasoning efforts, and revision.
Because the ConfigMap is immutable, follow
[Update an immutable ConfigMap](#update-an-immutable-configmap).

### Retain governance checkpoints

Create a dedicated Blob container in an Azure Storage account owned by the
governance operator. Keep its administration separate from database
administration. Set and lock a time-based WORM retention policy on the
container before you configure Projects. Grant the Projects runtime identity
`Storage Blob Data Contributor` on the container.

Set `ProjectsConfig__GovernanceCheckpoints__ContainerUri` to the container URI,
such as `https://<storage-account>.blob.core.windows.net/<container>`. Replace
both placeholders with the account and container names. Keep the retention
period under operator control.

Projects creates checkpoint blobs without overwriting existing blobs. A
matching database chain and retained checkpoint returns `Matches`; a changed
chain returns `Mismatch`. Projects does not inspect the container's WORM
policy. When the setting is absent, export bytes are not retained in Azure and
verification returns `Unknown`.

### Optional Environment Policy source

The source route reads the current complete Platform Policy artifact
for the Environment workload. `ProjectsConfig:PolicySource:Enabled` defaults
to `false`. When enabled, it shares the configured Projects HTTPS listener,
normally port `8443`, and requests an optional client certificate during the
shared handshake. Clients without a certificate retain public access but
receive 403 on the source route. Pinned Environment mTLS protects the source;
the shared port is reachable by all peers allowed by the Projects network policy.
The checked-in runtime ConfigMap leaves the source disabled.

Configure exactly one Projects HTTPS address, either as a named Kestrel
endpoint or through `ASPNETCORE_URLS`. Projects represents a hosting URL as
the named `ProjectsHttps` endpoint with the same address. The separate
issue-sync endpoint retains its existing settings. When Broker and AgentHost
profiles are enabled together, Projects applies Broker's server certificate
and TLS 1.2/1.3 settings together with AgentHost's certificate validation.
An endpoint override that changes Broker's certificate or protocols fails startup.

| Setting | Contract |
| --- | --- |
| `ProjectsConfig__PolicySource__Enabled` | Optional Boolean. Defaults to `false`. When `true`, require the CA fingerprint and one to four Environment leaf pins. |
| `ProjectsConfig__PolicySource__BackendCaSha256` | Required when enabled. SHA-256 of the mounted backend CA certificate's DER bytes. Use 64 hexadecimal characters. Projects checks the fingerprint at startup and for each request. |
| `ProjectsConfig__PolicySource__EnvironmentPins__<index>__Sha256` | Required for each Environment pin. Indexes are sequential from `0`; configure one to four unique SHA-256 leaf fingerprints, each as 64 hexadecimal characters. |
| `ProjectsConfig__PolicySource__EnvironmentPins__<index>__RetireAtUtc` | Required with each Environment pin. Use an ISO 8601 UTC timestamp that ends in `Z`. Every configured retirement time must be later than startup. At runtime, the pin stops matching at the exact retirement instant. |
| `ProjectsConfig__PolicySource__PreparationWorkerPins__<index>__Sha256` | Optional Policy worker pin set for `GET /internal/policy-source/platform/preparations/{preparationId}`. Omit this section to leave the preparation route disabled while keeping the head route active. When configured, indexes are sequential from `0` with one to four unique SHA-256 leaf fingerprints, each as 64 hexadecimal characters. |
| `ProjectsConfig__PolicySource__PreparationWorkerPins__<index>__RetireAtUtc` | Required with each configured Policy worker pin. Use an ISO 8601 UTC timestamp that ends in `Z` later than startup. |
| `Kestrel__Endpoints__EnvironmentPolicySource__Url` | Obsolete. Remove this endpoint setting; startup rejects it. The source uses the existing Projects HTTPS address. |

With the source enabled, startup rejects ambiguous addresses, duplicate ports,
SNI overrides, HTTP/3, `PreferHostingUrls=true`, required or delayed client
certificates, and incompatible certificate-validation callbacks. Environment,
Policy worker, AgentHost, provider host-request, and issue-sync peer pins must
be distinct.

The mounted CA file is
`/var/run/service-backend-ca/ca.crt`. Each Environment leaf must chain to that
single pinned CA, include client authentication EKU, and contain exactly the
DNS SAN `environment.agentweaver.svc.cluster.local`. Each Policy worker leaf
must chain to that same pinned CA, include client authentication EKU, and
contain exactly the DNS SAN
`environment-platform-egress-writer.agentweaver.svc.cluster.local`. Projects checks the leaf
pin, SAN, validity, custom-root chain, and online revocation status. The
platform certificate chain builder uses its CRL cache. A newer CRL takes effect
after the cached CRL's `nextUpdate`. A revoked certificate can remain accepted
until that issuer-set time; there is no separate maximum cache age. If
revocation status is unavailable or unknown and there is no valid cached
status, Projects denies the request. Before activation, permit Projects DNS
and egress to the CRL and OCSP endpoints named by the issuer, and to required
AIA endpoints. These addresses come from the certificates, not a fixed
Agentweaver hostname.

Projects classifies a presented leaf pin before either workload validator runs.
The preliminary TLS chain policy disables issuer downloads and revocation
retrieval; the Environment validator then performs its own online chain
check. AgentHost keeps its existing validator. A missing certificate completes
TLS but grants no source identity. Forwarded headers and bearer tokens do not
authenticate the source. An `Authorization` header is rejected after peer validation.
Projects rechecks the Environment at the start of each source request and after
serialization, before sending response headers, including error responses.

To rotate an Environment leaf, configure the old and new pins together before
the old pin's retirement time. Give each pin its own future `RetireAtUtc`.
After the Environment uses the new certificate, remove the old pin and restart
Projects. The old pin stops matching at its retirement instant. There is no
default overlap period. Remove a retired pin before restarting Projects,
because startup rejects any pin whose retirement time is at or before startup.

Projects trusts one backend CA root for this route. Coordinate a CA rotation
with the Environment certificate and Projects configuration. Projects denies
requests when the mounted CA no longer matches `BackendCaSha256`. To roll back,
set `ProjectsConfig:PolicySource:Enabled=false` and restart Projects.

The following settings are supplied to an explicit migration or bootstrap
command. They are not part of the runtime ConfigMap:

| Setting | Contract |
| --- | --- |
| `ConnectionStrings__ProjectsConfigMigration` | Separate password-free PostgreSQL connection whose Entra role owns the Projects & Config schema and migration history. Require `SSL Mode=VerifyFull`. |
| `ProjectsConfig__Migration__AccessToken` | Optional short-lived PostgreSQL Entra access token. The explicit command supplies it as the connection password. Store it in a short-lived Secret or environment variable. Do not put it in arguments or logs. |
| `ProjectsConfig__Migration__WorkloadIdentity__TenantId`, `ClientId`, `TokenFilePath` | Alternative explicit workload identity for migration. Configure these settings or `AccessToken`, not both. |

The automated Kustomize migration Job uses the Workload Identity settings and
the projected token from its pre-provisioned
`projects-config-migration` ServiceAccount. It does not use
`ProjectsConfig__Migration__AccessToken` or a Kubernetes credential Secret.
Direct one-shot commands can use the short-lived access-token option. The
supported cluster bootstrap runner uses the ServiceAccount Workload Identity
and does not create a credential Secret. See
[Deploy Agentweaver to Azure](../guide/deploy-to-azure.md#bootstrap-the-first-projects-config-tenantadmin).

The migration grants the runtime principal nothing. The migration runner
requires the reviewed runtime-grant plan to be applied as a separate,
explicitly approved step after migration. Without those grants, the service
can't read its tables and fails at startup. See
[Applying the Projects & Config runtime grants](https://github.com/sabbour/agentweaver/blob/v1/scripts/azure/README.md#applying-the-projects--config-runtime-grants).

### Skill trust-evidence ledger

The Projects runtime principal receives `SELECT` and `INSERT` on
`projects_config.project_skill_trust_evidence`. It receives no `UPDATE` or
`DELETE` grant, and database triggers reject updates, deletes, and truncates.
The table stores immutable scan reports and source metadata, not Skill text.

The same principal receives `SELECT` and `INSERT` on
`project_skill_admissions`. A refresh appends a new binding for the same
immutable Skill revision with current evidence and policy heads. The principal
receives `SELECT`, `INSERT`, and `UPDATE` on the cutover
fence. It receives only `SELECT` on the built-in release inventory. The
verified release-management function loads signed inventory bindings after the
service verifies the manifest with a pinned publisher key.
Configure each key under
`ProjectsConfig:SkillReleasePublisherKeys` with `publisherId` and
`publicKeyPem`. Only a current PlatformAdmin can call
`POST /api/platform/skills/admission/cutover`.

### Runtime authority writes

The runtime database principal can write project role assignments only
through authorized Projects & Config operations. The project-creation API
creates an active Owner assignment for the authenticated creator in the same
transaction as the project and initial configuration. The role-assignment API
handles later assignment and revocation. The APIs enforce the boundary, not
the database grant:

- Only a current TenantAdmin can create a project, assign a role, or revoke a
  project role. Each request needs an unbound token with the `api.read` and
  `projects.admin` scopes. Project creation rechecks the exact TenantAdmin
  assignment and active membership in a Read Committed transaction. Role
  assignment and revocation recheck the caller's exact TenantAdmin assignment
  and revision in a serializable transaction.
- Each change writes one `authority_audit` row in the same transaction.
- The runtime principal can't delete assignment or audit rows, can't change
  who, what, or where an assignment applies, and can't write tenant
  memberships or tenant-level roles.

The runtime principal needs these grants, which the reviewed PostgreSQL
plan includes:

| Grant | Purpose |
| --- | --- |
| `INSERT` on `projects_config.project_role_assignments` | Add a new active assignment. |
| `UPDATE (state, revision, revoked_by, revoked_at)` on `projects_config.project_role_assignments` | Mark an assignment revoked at its expected revision. |
| `INSERT` on `projects_config.authority_audit` | Record each assignment and revocation. |

The Projects & Config grants step applies them with the other planned
runtime grants, both during the deployment's Projects & Config migration and
when an operator runs it on its own. See
[Applying the Projects & Config runtime grants](https://github.com/sabbour/agentweaver/blob/v1/scripts/azure/README.md#applying-the-projects--config-runtime-grants).
Until they're applied, project creation, assignment, and revocation requests
return `503` with the `role_assignment_unavailable` problem code. Project
creation rolls back its project, configuration, Owner assignment, and audit
row; other failed writes leave no authority change. Listing assignments needs
only the existing read grants. The service checks privileges on each request,
so it doesn't need a restart after the grants step. At startup, the service
accepts either no authority write grants or exactly this set. It fails closed
on a partial set or any other write privilege on authority tables, including
`DELETE`.

<span id="p1-project-setup-receipt"></span>

### Project setup receipt

`POST /api/p1/invocations/{invocationId:guid}/setup` uses the existing
authenticated invocation actor, tenant header, OAuth scopes, and current TenantAdmin
authorization. It accepts no body or query parameters. The Projects service
resolves actor, membership, and assignment revisions from its normal
authorization owner; request data cannot supply a project ID or authority
revision.

The endpoint calls the Projects runtime database's
`projects_config.issue_p1_project` `SECURITY DEFINER` function. That function
creates the project, initial configuration, Owner and Orchestrator assignments,
audit events, and immutable setup receipt in one Projects transaction, then
returns the bounded result from `read_p1_project`. A same-owner retry is
idempotent only while current membership/TenantAdmin authority and the exact
receipt, project, configuration, assignments, and audit links remain valid.
Replayed requests with changed identity, revoked authority, cleanup, or stale
state fail closed.

The migration `20261027142501_AddP1ProjectSetupFunctions` creates the two
functions, restricts their `search_path`, and revokes execution from `PUBLIC`.
The runtime grant catalog adds only `EXECUTE` on those functions; it does not
grant the Projects runtime principal direct access to
`projects_config.project_setup_operations` or a second HTTP-host database
identity. The startup guard verifies the two function grants and PUBLIC
revocation. The source change does not install grants or change a deployed
identity.

The standalone `--privileged-project-setup` operator command remains a
separate path and is not used by this endpoint or by the invocation fixture runner.
Its operator-specific configuration is not part of the standard Projects
runtime profile. Don't reuse migration credentials or change Broker trust as a
workaround for an unavailable operator-only path. See
[Diagnose interrupted project setup](../guide/troubleshooting.md#diagnose-an-indeterminate-p1-project-setup)
for reconciliation guidance.

The standalone `--project-policy-baseline` operator command also runs outside the
HTTP service over `ConnectionStrings:ProjectsConfigAuthority` using
`ProjectsConfig:AuthorityDatabase:WorkloadIdentity`. Configure
`ProjectsConfig:ProjectPolicyProvisioning:ApprovedIssuer`,
`ProjectsConfig:ProjectPolicyProvisioning:ApprovedSubject`, and
`ProjectsConfig:ProjectPolicyProvisioning:ApprovedTenantId` (with
`ApprovedIssuer` matching `ProjectsConfig:Authentication:Authority`). Pass a
single bounded JSON object (`1.5 MiB` maximum, no duplicate or unknown keys) on
standard input containing `accessToken` (unbound `aw_actor_class = "human"` JWT),
`operation` (`"pin"` or `"revoke"`), `tenantId`, `projectId`, `baselineId`,
`expectedContentSha256`, `idempotencyKey` (for `"pin"`), `reason`, and
`correlationId`. To recover from an interrupted pin or a superseded approval,
rerun `"pin"` with the same `idempotencyKey` and all identical request fields
(`tenantId`, `projectId`, `baselineId`, `expectedContentSha256`, `reason`, and
`correlationId`; the `accessToken` bearer token may be refreshed) for an
idempotent replay, or run `"revoke"` (or call
`POST /api/v1/policies/projects/{projectId}/baseline-approvals/{baselineId}/revoke`)
before submitting a fresh human approval.

`NativeAcsPolicy:ProjectHeadWritesEnabled` defaults to `false`. When `false`,
new `PUT /api/policies/projects/{projectId}` requests return `503`
`native_acs_policy_writes_unavailable`, while exact retries with the same
`idempotencyKey` and request body continue to return their saved receipt. When
`true`, the route creates Skills-only revision 1 for a headless Project by
consuming its pinned baseline (`expectedRevision: null`). If Platform Policy
advances after pinning (`409`), revoke the unused pin, obtain fresh human
approval, and re-pin before writing. After revision 1 is committed, recover
stale accepted runs with
[Same-revision Skill recovery](../architecture/skill-marketplace.md#same-revision-skill-recovery).

The path invocation ID is a Projects setup correlation key; this endpoint does
not validate it against Orchestrator invocation/checkpoint authority. The setup
receipt proves only the local Projects transaction. It is not
Environment/Sandbox creation authorization or proof, and does not establish
cross-database atomicity. The invocation fixture runner is not wired to this endpoint
by this source change.

The provider catalog is supplied separately with the
`ProjectsConfig__ProviderCatalog__` prefix. See
[Configure providers](../guide/configure-providers.md) for the active catalog
and its selection limits. The Knowledge Deployment imports the same immutable
`projects-config-provider-catalog` ConfigMap under that prefix; it is not part
of `knowledge-runtime-config`.

## Platform component report settings

`GET /api/platform/components` works without these settings, but Projects then
reports every area that has a backend owner as `unknown` with reason
`ownerUnavailable`. The base runtime maps in `deploy/k8s/runtime-configs/` do
not include these settings.

### Private Projects-to-Events rate-card channel

Pass `--provider-rate-card <file.json>` to `npm run deploy:kustomize` or
`npm run azure:deploy-from-commit` to wire private Projects-to-Events rate-card
reads for BYOK provider availability. The overlay adds:

- `PlatformComponents__ServiceToken__TokenFile` (`/var/run/projects-config-platform-components/token`)
  and `PlatformComponents__Owners__eventsAndSessions__BaseAddress`
  (`https://events-and-sessions.agentweaver.svc.cluster.local:8443/`) to
  `projects-config-runtime-config`.
- A projected `serviceAccountToken` volume on `Deployment/projects-config`
  with the configured `audience` and a 3600-second lifetime.
- `PlatformComponents__ServiceAuthentication__Authority`, `Audience`, and
  `CallerSubject` (`system:serviceaccount:agentweaver:projects-config`) to
  `events-and-sessions-runtime-config`.
- Scoped Cilium policies `projects-config-events-network` (egress from
  `projects-config` to `events-and-sessions` on TCP `8443` and DNS for
  `events-and-sessions.agentweaver.svc.cluster.local`) and
  `events-and-sessions-projects-network` (ingress on TCP `8443` from
  `projects-config` and HTTPS egress on TCP `443` and DNS for the `authority`
  and optional `jwksUri` hostnames).

Enabling this overlay also makes the Events & Sessions component areas
(`sessions`, `cost`, `messaging`, `telemetry`, and `objectStore`) visible on
`GET /api/platform/components`. Other backend owners remain `unknown` unless
configured separately. Enabling this internal channel does not approve runtime
external egress for model providers.

Once enabled, every later deploy must pass `--provider-rate-card`; omitting it
stops the deploy before cluster writes. For the off-repo JSON file format, see
[Enable private Projects-to-Events rate-card reads](../guide/deploy-to-azure.md#enable-private-projects-to-events-rate-card-reads).

Projects & Config reads these optional settings:

| Setting | Contract |
| --- | --- |
| `PlatformComponents__ServiceToken__TokenFile` | Absolute path of a projected service-account token whose audience is the private platform components audience. Projects reads the file on each owner call. |
| `PlatformComponents__Owners__<owner>__BaseAddress` | HTTPS origin, with no path, of an owner service. `<owner>` is `eventsAndSessions`, `environment`, `knowledge`, `orchestrator`, or `identityBroker`. Projects trusts only the service backend CA mounted at `/var/run/service-backend-ca/ca.crt`. |

Each owner service reads these optional settings. Set all three or none. When
none is set, the owner doesn't map `GET /internal/platform/components`.

| Setting | Contract |
| --- | --- |
| `PlatformComponents__ServiceAuthentication__Authority` | HTTPS issuer of the Projects service token. The owner reads its signing keys from OpenID Connect discovery. |
| `PlatformComponents__ServiceAuthentication__Audience` | Private absolute HTTPS audience. It must differ from the owner's public token audience. |
| `PlatformComponents__ServiceAuthentication__CallerSubject` | Exact `sub` claim of the Projects workload, for example `system:serviceaccount:<namespace>:<service-account>`. |

## Orchestrator settings

The `orchestrator-runtime-config.json` map contains:

| Setting | Contract |
| --- | --- |
| `ConnectionStrings__Orchestrator` | Required password-free PostgreSQL connection using the Orchestrator runtime role and `SSL Mode=VerifyFull`. |
| `Orchestrator__Database__WorkloadIdentity__TenantId`, `ClientId`, `TokenFilePath` | Required tenant GUID, federated managed identity client ID, and absolute projected-token path. |
| `Orchestrator__Schema` | Required schema name from the approved database setup. |
| `Orchestrator__RuntimeRegistration__EnvironmentOwnerAddress` | Optional Environment registration-owner HTTPS service root. The canonical value is `https://environment.agentweaver.svc.cluster.local:8443/`. Use an absolute root URI with no user information, query, or fragment. Code has no default for this setting; when it is unset, the Orchestrator does not register the owner or map its gated registration routes. Restart the Orchestrator after you change this `envFrom` value. The ConfigMap is immutable; see [Replace an immutable runtime ConfigMap](../guide/deploy-to-azure.md#replace-an-immutable-runtime-configmap). |
| `Orchestrator__RuntimeUsage__BrokerOwnerAddress` | Optional Broker native-usage owner HTTPS service root. The canonical value is `https://identity-broker.agentweaver.svc.cluster.local:443/`. Use an absolute root URI with no path, query, or fragment. When you set it, you must also set `Orchestrator__RuntimeRegistration__EnvironmentOwnerAddress`; otherwise startup fails. The automatic root AgentHost startup continuation also requires both addresses. If either is unset, run admission still works but this startup continuation is not configured. Code has no default for this setting; when it is unset, the Orchestrator does not map its native usage routes, including runtime source registration and observations. Restart the Orchestrator after you change this `envFrom` value. The ConfigMap is immutable; see [Replace an immutable runtime ConfigMap](../guide/deploy-to-azure.md#replace-an-immutable-runtime-configmap). |
| `Identity__Issuer`, `Identity__Audience` | Required Broker HTTPS issuer and token audience. |
| `ProjectsConfig__AuthorizationContext__OwnerBaseAddress`, `Audience` | Required Projects owner HTTPS service root and authorization-context audience. |
| `EventsAndSessions__Authorization__OwnerBaseAddress`, `Audience` | Required Events owner HTTPS service root and authorization audience. |
| `Identity__SecretRedemption__OwnerBaseAddress`, `Audience` | Required Identity Broker HTTPS service root and secret-redemption audience. |
| `AgentGovernance__Policy__ResourceId` | Required stable identifier for the platform AGT Policy binding. |
| `AgentGovernance__Policy__ResourceGeneration` | Required positive resource generation. Increase only after replacing the policy resource. |
| `AgentGovernance__Policy__OptionsRevision` | Required revision matching the provider catalog registration. |
| `AgentGovernance__Policy__PlatformPolicyDocuments__<index>` | Required platform policy document(s). The platform policy defaults to deny, uses only supported actions, and must validate before the service starts. |

The policy document is YAML for the `agt.dotnet-yaml` adapter. The provider is
platform-singleton; project configuration cannot replace it. A policy
evaluation is not itself an action grant.

## Guardrails settings

The Orchestrator registers the Azure AI Content Safety Prompt Shields check
only when the `Guardrails__PromptShields` section exists. Prompt Shields is the
only supported Guardrails check. It runs on model-turn user input.

| Setting | Contract |
| --- | --- |
| `Guardrails__PromptShields__Endpoint` | Required HTTPS Content Safety resource endpoint, for example `https://<resource>.cognitiveservices.azure.com/`. |
| `Guardrails__PromptShields__OptionsRevision` | Required revision matching the catalog registration. |
| `Guardrails__PromptShields__ResourceId` | Required stable identifier for the Content Safety resource. |
| `Guardrails__PromptShields__ResourceGeneration` | Required positive resource generation. Increase only after replacing the resource. |
| `Guardrails__PromptShields__ProviderId` | Catalog provider ID. Defaults to `azure-prompt-shields`. |
| `Guardrails__PromptShields__ApiVersion` | Content Safety API version. Defaults to `2024-09-01`. |
| `Guardrails__PromptShields__RequestTimeoutSeconds` | Classifier request timeout from 1 to 60 seconds. Defaults to `10`. |

The classifier authenticates with the Orchestrator workload identity and the
`https://cognitiveservices.azure.com/.default` scope. It never reads an API
key. Grant the Orchestrator managed identity the **Cognitive Services User**
role on the Content Safety resource.

The checks run only for runs whose accepted Projects snapshot has an ordered
Guardrails selection. Add a Guardrails `azure-prompt-shields` registration with
adapter version `1.0.0`, options schema version `1`, and the
advertised capabilities `guardrails.prompt-injection.detect` and
`guardrails.stage.user-input.content.text` to the Projects & Config provider
catalog. Then add it to the catalog's ordered Guardrails selection. When a run
selects Guardrails and the Orchestrator has no matching registration, model
turns fail closed with `runtime_guardrails_unavailable`.

Findings narrow the AGT decision; the classifier doesn't withhold content by
itself. Add a rule under `rules:` in the platform policy document that denies
`model.turn` when a finding exists. Give it a higher priority than the rule
that allows `model.turn`:

```yaml
- name: deny-guardrails-findings
  condition: "guardrails_finding_count > 0"
  action: deny
  priority: 200
```

The gate also provides the `guardrails_stage`, `guardrails_content_class`, and
`guardrails_findings` context keys. `guardrails_findings` lists each finding as
`code:Severity`, separated by semicolons. A detected attack has the code
`prompt_shields.user_prompt_attack`.

Apply Orchestrator migration 028 (`guardrails_evaluations`) with the explicit
`--migrate` command before you enable the checks. The table stores one
immutable evidence row per admitted operation. It holds digests, provider IDs,
versions, finding codes, and the AGT outcome, and never the content.

## Events & Sessions settings

The `events-and-sessions-runtime-config.json` map contains:

| Setting | Contract |
| --- | --- |
| `ConnectionStrings__EventsAndSessions` | Required password-free PostgreSQL connection using the Events runtime role and `SSL Mode=VerifyFull`. |
| `EventsAndSessions__Database__WorkloadIdentity__TenantId` | Required Entra tenant GUID. |
| `EventsAndSessions__Database__WorkloadIdentity__ClientId` | Required federated managed identity client ID. |
| `EventsAndSessions__Database__WorkloadIdentity__TokenFilePath` | Required absolute projected-token path. |
| `Identity__Issuer`, `Identity__Audience` | Required Broker HTTPS issuer and service-token audience. |
| `EventsAndSessions__Provider__DatabaseName` | Required Sessions database name. Must agree with the live connection. |
| `EventsAndSessions__Provider__Schema` | Sessions schema name. Defaults to `events_sessions`; it must be a valid lowercase PostgreSQL schema name. |
| `EventsAndSessions__Provider__OptionsSchemaVersion` | Sessions options contract version. Defaults to `1`; other versions are rejected. |
| `EventsAndSessions__Provider__OptionsRevision` | Sessions provider revision matching the catalog registration. Defaults to `native-postgres-v1`. |
| `EventsAndSessions__Provider__ResourceId` | Required stable Sessions resource label. |
| `EventsAndSessions__Provider__ResourceGeneration` | Required positive generation. Change it only after wiping or replacing the store. |
| `EventsAndSessions__Provider__PollIntervalMilliseconds` | Event subscription polling interval in milliseconds. Default is `250`; allowed range is `50`-`30,000`. |
| `EventsAndSessions__Provider__ReferenceRetentionDays` | Object-reference retention in days. Default is `365`; allowed range is `1`-`3650`. |
| `EventsAndSessions__Messaging__OptionsSchemaVersion` | Messaging contract version. Defaults to `1`; other versions are rejected. |
| `EventsAndSessions__Messaging__OptionsRevision` | Messaging revision matching the platform-singleton catalog registration. Defaults to `native-postgres-messaging-v1`. |
| `EventsAndSessions__Messaging__ClaimLeaseSeconds` | Addressed-message claim lease in seconds. Default is `120`; allowed range is `10`-`3600`. |
| `EventsAndSessions__Messaging__MaximumMessageLifetimeDays` | Maximum message lifetime in days. Default is `1`; allowed range is `1`-`7`. |
| `EventsAndSessions__RuntimeUsage__Enabled` | Enables the authenticated native usage routes, including run-usage and spend-evidence reads. The checked-in deployment sets this to `true`; code defaults to `false` when the setting is absent, and explicit `false` keeps the routes disabled. |
| `EventsAndSessions__Cost__Copilot__OptionsSchemaVersion` | Required version `2` for the published Copilot rate-card contract. |
| `EventsAndSessions__Cost__Copilot__OptionsRevision` | Required Copilot Cost options revision matching the catalog. |
| `EventsAndSessions__Cost__Copilot__ResourceId` | Required stable Cost resource label. |
| `EventsAndSessions__Cost__Copilot__ResourceGeneration` | Required positive resource generation. |
| `EventsAndSessions__Cost__Copilot__RateCard__Json` | Required versioned rate-card JSON. It must match the provider-published Copilot source and use USD per-million-token rates. Do not enter estimates or legacy model multipliers. |
| `EventsAndSessions__Cost__Azure__*` | Optional Azure BYOK rate card. Without it, Azure BYOK usage is `Unpriced`. It needs `ResourceId`, a positive `ResourceGeneration`, `OptionsRevision`, `OptionsSchemaVersion` `1`, `PricingModel` `StandardTokens`, and `RateCard__Id`, `Version`, `MeterSource` (`byok.tokens`), `Unit` (`USD`), and `NanoUnitsPerUnit`. Set rates as `RateCard__ModelRates__<model-id>__input`, `__output`, and optional `__cachedInput`, in USD per million tokens. Each model needs input and output rates. The `agentweaver models byok plan` command writes these keys; see [Configure an Azure OpenAI BYOK model](../guide/configure-byok-azure-openai.md). |
| `AgentHost__ModelBindingsRevision` | Required revision for the exact model-binding map. It must be 1-256 ASCII letters, digits, `.`, `_`, `-`, or `:`. Change it when the map changes. |
| `AgentHost__ProjectsConfigAddress` | Required HTTPS Projects & Config service root. AgentHost uses it to read current project configuration and model choices, recheck revisions after live catalog reads, and publish verified run-start observations. The hosted credential and model ID are not sent to Projects & Config. |
| `AgentHost__ModelBindings__<reference>__ModelId` | Exact model ID returned by the supported Copilot SDK model catalog. The reference key and model ID must each be 1-256 ASCII letters, digits, `.`, `_`, `-`, or `:`. Current reference keys include `reasoning`, `coding`, `gpt-6.1-sol`, and `gpt-6-luna`. |
| `AgentHost__ModelBindings__<reference>__SourceMode` | Source mode enum: `HostedCopilot` or `Byok`. The current checked-in hosted profile uses `HostedCopilot`; BYOK also requires its provider and credential configuration. |
| `AgentHost__ModelBindings__<reference>__Enabled` | Optional Boolean. Defaults to `true`; a disabled binding is not an available model choice. |
| `AgentHost__ModelBindings__<reference>__Provider` | Optional for `HostedCopilot` and must be omitted. Required for `Byok`; its `Type` is `azure`, `openai`, or `anthropic`, its `BaseUrl` is HTTPS without credentials, query, or fragment, and `WireApi` is `responses` (default) or `completions`. `AzureApiVersion` is optional only for Azure. Optional header names contain ASCII letters, digits, and hyphens; header values cannot contain control characters. |
| `AgentHost__ModelBindings__<reference>__PromptCapacityTokens` | Optional positive integer; no upper bound is imposed by the binding validator. |
| `AgentHost__ModelBindings__<reference>__SupportedReasoningEfforts` | Optional list, empty by default. Values are unique entries from `none`, `minimal`, `low`, `medium`, `high`, and `xhigh`; list only efforts the model supports. Set them as `SupportedReasoningEfforts__0`, `__1`, and so on. |
| `EventsAndSessions__SessionMaterial__ContainerUri` | Optional HTTPS URI of the approved private `session-material` container. Required when remote tool result TLS is configured. The Events & Sessions identity needs Storage Blob Data Contributor on this container only. |
| `EventsAndSessions__Knowledge__BaseAddress` | HTTPS Knowledge service root. |
| `ProjectsConfig__BaseAddress` | HTTPS Projects & Config service root. |
| `ProjectsConfig__AuthorizationContext__OwnerBaseAddress`, `Audience` | Projects authorization-context owner root and audience. |
| `EventsAndSessions__OrchestratorOwner__OwnerBaseAddress`, `Audience` | Orchestrator owner root and audience used by Events. |

Native Sessions and Messaging providers validate their option schema,
revision, resource identity, and numeric bounds at startup. Cost rates are
snapshotted into immutable bindings; changing a rate card does not rewrite
existing run bindings. Missing Copilot rates remain `Unpriced`.

## Environment settings

The `environment-runtime-config.json` map contains:

| Setting | Contract |
| --- | --- |
| `ConnectionStrings__Environment` | Required password-free PostgreSQL connection using the Environment runtime role and `SSL Mode=VerifyFull`. |
| `Environment__Database__WorkloadIdentity__TenantId`, `ClientId`, `TokenFilePath` | Required tenant GUID, federated identity client ID, and absolute projected-token path. |
| `Environment__Authentication__Authority`, `Audience` | Required HTTPS Broker authority and token audience. |
| `ProjectsConfig__BaseAddress` | Required HTTPS Projects & Config service root. |
| `Environment__RuntimeBootstrap__OrchestratorOwnerAddress`, `BrokerOwnerAddress`, `EventsOwnerAddress` | Required HTTPS service roots for the owners used by runtime bootstrap. |
| `Environment__Sandbox__AgentSandbox__OptionsSchemaVersion` | Must match Agent Sandbox options schema version `2`. |
| `Environment__Sandbox__AgentSandbox__Namespace` | Valid Kubernetes namespace and the namespace used by the selected provider. The documented example is `agentweaver`. |
| `Environment__Sandbox__AgentSandbox__WorkspaceStorageProviderId` | Must match the registered Workspace Storage provider, currently `azure-files-csi`. |
| `Environment__Sandbox__AgentSandbox__RuntimeClassName`, `ExpectedRuntimeHandler` | Must identify the installed Sandbox RuntimeClass and its expected handler. Obtain both from the cluster's approved RuntimeClass configuration. |
| `Environment__Sandbox__AgentSandbox__CpuRequest` | Positive whole or decimal CPU quantity whose integer part starts with `1`-`9`, or positive integer millicores ending in `m`; for example, `1`, `2.5`, or `250m`. It must fit the namespace quota and approved workload profile. |
| `Environment__Sandbox__AgentSandbox__MemoryRequest` | Positive integer Kubernetes memory quantity using `Ki`, `Mi`, `Gi`, or `Ti`, such as `512Mi`. It must fit the namespace quota and approved workload profile. |
| `Environment__Sandbox__AgentSandbox__ReconciliationTimeoutSeconds` | Integer from `1` through `900`. |
| `Environment__Sandbox__AgentSandbox__PollIntervalMilliseconds` | Integer from `1` through `5000`. |
| `Environment__Sandbox__AgentSandbox__StartupBudgets__ScheduledSeconds`, `ImageReadySeconds`, `StartedSeconds`, `ConfiguredSeconds`, `ReadySeconds`, `TotalSeconds` | Each value is required with no valid default and must be positive. New leases use the rendered values; existing leases retain their options snapshot. Environment evaluates Scheduled, ImageReady, and Started for placement. After a valid Started timestamp, the provider uses that timestamp for the total comparison and does not apply Host-only deadlines to a verified pending endpoint. AgentHost separately evaluates Configured and Ready and the full lease-to-Ready total. The deployed values are `100` for scheduling, `90` for image readiness, `30` for start, `30` for configuration, `180` for readiness, and `180` for the total. The 180-second total still caps the Ready phase. A configured lower Ready override remains in effect. Before cutover, inspect the rendered and effective overrides. Drain or settle every unfinished startup, including a startup whose Sandbox lease is already `Active`. Reconcile its provider observations and cleanup. The immutable Environment ConfigMap requires a replacement handoff. Reusing an operation key with changed intent returns `sandbox_idempotency_conflict`. |
| `Environment__Storage__AzureFiles__OptionsSchemaVersion` | Must match Azure Files options schema version `1`. |
| `Environment__Storage__AzureFiles__Namespace` | Valid Kubernetes DNS label matching the target namespace. |
| `Environment__Storage__AzureFiles__StorageClassName` | Valid Kubernetes DNS label for the installed Azure Files StorageClass. The default is `agentweaver-workspace-azurefile` from `deploy/k8s/cluster/workspace-storageclass.yaml`. The class must use `file.csi.azure.com` and exactly the mount options `dir_mode=0755`, `file_mode=0644`, `uid=1000`, `gid=1000`, `mfsymlinks`, `cache=strict`, and `actimeo=30`. The AKS built-in `azurefile-csi` class does not match. |
| `Environment__Storage__AzureFiles__MaximumCapacityGiB` | Integer of at least `1`; caps the requested workspace volume. |
| `Environment__Storage__AzureFiles__ProvisioningTimeoutSeconds` | Integer from `1` through `900`. |
| `Environment__Storage__AzureFiles__PollIntervalMilliseconds` | Integer from `1` through `5000`. |

The Environment Deployment supplies additional required provider options that
are not stored in the two runtime ConfigMaps:

| Configuration path | Contract and value source |
| --- | --- |
| `Environment:Sandbox:AgentSandbox:OptionsRevision` | Required 1-128 character token using ASCII letters, digits, `.`, `_`, `-`, or `:`. It must match the catalog registration. |
| `Environment:Sandbox:AgentSandbox:ContainerImage` | Required OCI image pinned to the AgentHost platform-manifest SHA-256 digest. The deploy helper writes the same selected or validated live image reference into the Environment options and AgentHost runtime profile. |
| `Environment:Sandbox:AgentSandbox:ContainerImagePlatform` | Required value `linux/amd64`. The deploy helper resolves and checks this platform for a selected AgentHost image. |
| `Environment:Sandbox:AgentSandbox:ContainerImageCompressedPullBytes` | Required positive byte count for the platform manifest and its compressed config and layers. The deploy helper measures the selected image from GHCR or preserves the validated live value for an omitted image. |
| `Environment:Sandbox:AgentSandbox:AgentHost:ConfigurationMapName`, `TlsSecretName` | Optional AgentHost profile. When present, both values are required Kubernetes DNS subdomains. The source bundle uses logical map name `agenthost-runtime-v1`; the deploy helper finalizes it to content-derived `agenthost-runtime-v1-<first32>.<last32>`, sets `ConfigurationMapName` as a literal `env` entry on the `environment` Deployment container, and uses the operator-owned `agenthost-tls` Secret. |
| `Environment:NetworkPolicy:Cilium:AdapterVersion` | Required parseable version with no default. Match the adapter version in the provider registration. |
| `Environment:NetworkPolicy:Cilium:OptionsRevision` | Required nonempty, non-whitespace revision with no default. Match the catalog registration. |
| `Environment:NetworkPolicy:Cilium:ExactHostVerifiedForKata` | Optional boolean, default `false`. Set to `true` only after exact-host enforcement is verified for Kata pods on the target; when `false`, `Allowlist` reconciliation fails closed with `capability_unavailable`. |
| `Environment:NetworkPolicy:Cilium:AdditionalExcludedRanges` | Optional array of canonical CIDR ranges excluded from `PublicHttps` egress. |
| `Environment:NetworkPolicy:Cilium:DeployTimeModelHosts` | Optional array of exact HTTPS hostnames (port 443) merged into `Allowlist` snapshots during post-commit reconciliation; excluded from pre-commit System-only proof. |
| `Environment:PlatformPolicyProof:Attestation`, `AttestationFilePath` | Cluster-to-guard attestation JSON or absolute file path used when Environment freezes the enrolled target during `POST /internal/egress/platform-policy/prove`. |
| `Environment:PlatformPolicyProof:Role` | Optional role for the isolated Platform Policy peer host (`Worker`, `Reader`, or `Writer`). When set, the host serves only `/health/live`, `/health/ready`, and that role's private routes. |
| `Kestrel:Endpoints:Https:Url` | Explicit HTTPS health listener URL (for example `https://+:8443`) required alongside a role-specific peer or proof Kestrel endpoint so `ASPNETCORE_URLS` is not shadowed. |
| `Environment:PlatformPolicyProof:ProjectsTls`, `Kestrel:Endpoints:PlatformPolicyProof:Url` | Dedicated mutual TLS profile and HTTPS listener for Projects & Config calls to `POST /internal/egress/platform-policy/prove` and `/reconcile`. Allowed only when `Environment:PlatformPolicyProof:Role` is `Worker`. |
| `Environment:PlatformPolicyProof:WorkerPeerTls`, `Kestrel:Endpoints:PlatformPolicyReaderPeer:Url`, `Kestrel:Endpoints:PlatformPolicyWriterPeer:Url` | Dedicated mutual TLS profile and HTTPS listener for Worker calls to `Reader` (`PlatformPolicyReaderPeer`) and `Writer` (`PlatformPolicyWriterPeer`). Each URL must use HTTPS on `ListenerPort` without colliding with other Kestrel endpoints. |
| `ProjectsConfig:PlatformPolicyProof:Tls` | Optional mutual TLS client profile (`RuntimeServiceTlsOptions`) used by Projects & Config to reach the Environment Worker proof and reconcile routes; separate from `ProjectsConfig:ProviderHostRequest:Tls`. |
| `Environment:Storage:AzureFiles:OptionsRevision` | Required 1-128 character token using ASCII letters, digits, `.`, `_`, `-`, or `:`. Match the catalog registration. |

`Environment:RuntimeBootstrap:DefaultSourceProfileId` is an optional global
bootstrap setting (environment-variable form:
`Environment__RuntimeBootstrap__DefaultSourceProfileId`). It has no default.
When present, it must contain 1-256 ASCII letters, digits, `.`, `_`, `-`, or `:`,
and must not equal any static `Environment:RuntimeBootstrap:Profiles` ID.
Startup fails if either bootstrap owner address or the AgentHost launch profile
is missing. The `environment` Deployment container sets
`Environment__Sandbox__AgentSandbox__AgentHost__ConfigurationMapName` to the
finalized AgentHost revision name, and `environment-runtime-config` names
`agenthost-tls`. Configure the global source profile with these reviewed
settings, not as a per-run profile entry.
The matching ID derives a source from the authorized Sandbox lease, the observed
receiver configure URL, and the Orchestrator owner `/internal/runtime/observations`.
Static sources remain supported. An unset default preserves static-only behavior.
No credential values belong in this setting or in bootstrap profiles.

The `environment-cilium-config.json` ConfigMap has one data key,
`appsettings.Production.json`. That value is nested JSON for
`Environment:NetworkPolicy:Cilium`; do not flatten it into environment
variables. `Namespace` is a Kubernetes DNS label and must match the product
namespace (`agentweaver` in this guide). `OptionsSchemaVersion` must equal `1`.
The Environment Deployment supplies `AdapterVersion` as a parseable version
and `OptionsRevision` as a nonempty, non-whitespace value; neither has a
default.

### Private Platform egress source

The Environment source client reads the private Projects route
`GET /internal/policy-source/platform`. The route returns a pending artifact
with a null admission checkpoint. The client compiles an unadmitted candidate.
A pending response carries no authority to change provider policy.
The composed ACS profile adds no Environment setting. Its separate candidate
compiler reads the platform-network domain and retains the complete artifact
hash.

| Configuration path | Contract |
| --- | --- |
| `Environment:PlatformEgress:Mode` | Optional string, `"legacy"` (default) or `"canonical"`. In `"canonical"` mode, Environment enforces the pinned Platform Policy ceiling on per-run egress and keeps workload starts closed until guarded activation is implemented. |
| `Environment:PlatformEgress:Pin:PolicyId`, `Revision`, `ContentSha256` | Required when `Environment:PlatformEgress:Mode` is `"canonical"`; rejected in `"legacy"` mode. Binds the exact approved Platform Policy identifier, positive revision, and 64-character lowercase SHA-256 hash. |
| `Environment:PlatformEgress:Source:Enabled` | Optional Boolean. Defaults to `false`; must be `true` when `Environment:PlatformEgress:Mode` is `"canonical"`. When `true`, startup validates and registers the source client but sends no request. |
| `Environment:PlatformEgress:Source:Tls:ClientCertificatePemPath`, `ClientPrivateKeyPemPath` | Absolute paths to the dedicated Environment client certificate and private key. The certificate must have the exact SAN `environment.agentweaver.svc.cluster.local` and the `clientAuth` purpose. |
| `Environment:PlatformEgress:Source:Tls:ClientCertificateSha256` | SHA-256 fingerprint of the client certificate's DER bytes. |
| `Environment:PlatformEgress:Source:Tls:BackendCaSha256` | SHA-256 fingerprint of the backend CA's DER bytes. |
| `Environment:PlatformEgress:Source:Tls:BackendCaPemPath` | Optional absolute path to the backend CA PEM file. Defaults to `/var/run/service-backend-ca/ca.crt`. |
| `Environment:PlatformEgress:Source:Tls:ProjectsPins` | One to four entries. Each entry has a unique `Sha256` pin and a future UTC `RetireAtUtc`. The source client checks the Projects server certificate against these pins and the backend CA. |

The source client certificate must differ from the local certificates in both
Environment Remote MCP TLS profiles and from every Projects peer pin. Projects
must also list the client fingerprint in its existing Environment pins. Keep
the private key and CA files in restricted mounts. The client uses
`ProjectsConfig:BaseAddress` as its HTTPS origin and appends only the fixed
private route.

The nested `EndpointSelectors` map must match each service namespace and
workload label in the checked-in Cilium policies. Each selector key is
`<namespace>/<service>`, and each selector must include the exact
`k8s:io.kubernetes.pod.namespace` label for that namespace plus at least one
other nonempty, non-wildcard label. Labels such as
`agentweaver.io/workload` are JSON properties because `/` and `:` are not
valid environment-variable key separators. The JSON configuration provider
uses colons as path separators, so Environment reconstructs colon-prefixed
Cilium labels from their configuration path before validation. Keep the
`k8s:` prefix and namespace value unchanged. Do not replace exact selectors
with a broad namespace or wildcard selector. The checked-in service set
covers `agenthost`, `environment`, `events-and-sessions`, `gateway`,
`identity-broker`, `knowledge`, `mcp`, `orchestrator`, and `projects-config`.

This correction does not change the immutable `environment-cilium-config`
data. For an existing installation, the Knowledge fix changes only its
Deployment and uses the existing Knowledge image. Reapply the reviewed bundle
through the [guarded deployment procedure](../guide/deploy-to-azure.md) to roll
out the catalog reference. The Environment fix changes service code,
so wait for a new Environment image before reapplying the bundle to that
Deployment. The v1.0.1 Environment image does not contain the corrected
configuration reader. Keep the Cilium ConfigMap unchanged; do not delete or
recreate it.

Agent Sandbox also validates the image and measured image metadata supplied
by the provider profile: the OCI image must be pinned by SHA-256 digest, use
`linux/amd64`, and have a positive compressed pull size. CPU and memory values
must be valid Kubernetes quantities. The provider does not create the
RuntimeClass, Azure Files CSI driver, or the underlying Azure resources.

## AgentHost runtime settings

The root Kustomize bundle includes the logical immutable
`agenthost-runtime-v1` ConfigMap from
`deploy/k8s/profiles/agenthost/runtime-config.example.yaml`. The deploy helper
finalizes it to a content-derived `agenthost-runtime-v1-<first32>.<last32>`
ConfigMap after all overlays and egress steps, and sets
`Environment__Sandbox__AgentSandbox__AgentHost__ConfigurationMapName` on the
`environment` Deployment container. Its `appsettings.json` values configure the
optional AgentHost runtime used by Environment Sandboxes. The shared profile
does not create an AgentHost Deployment.

| Setting | Contract |
| --- | --- |
| `AgentHost:ConfigureEndpoint` | HTTPS configure endpoint used by Environment. The server certificate must cover its hostname, and runtime requests must match its scheme and authority. |
| `AgentHost:Authentication:Authority` | HTTPS authority that issues the caller bearer. |
| `AgentHost:Authentication:Audience` | Verified platform API audience expected on the forwarded caller bearer. |
| `AgentHost:Authentication:ClientCertificateSha256Pins` | One to four lowercase 64-character SHA-256 fingerprints of `clientAuth` certificates chaining to `service-backend-ca` (for Environment and Orchestrator). |
| `AgentHost:Image:Digest` | SHA-256 digest of the `linux/amd64` platform manifest. The deploy helper sets it to the same validated digest as `Environment:Sandbox:AgentSandbox:ContainerImage`. |
| `AgentHost:Image:Platform` | Must be `linux/amd64` and match the Environment Sandbox options. |
| `AgentHost:Image:CompressedPullBytes` | Positive compressed byte count matching the Environment Sandbox options. For a selected image, the deploy helper measures it from GHCR; for an omitted image, it retains the live validated tuple. |
| `AgentHost:MaximumPendingTurns` | Pending `enqueue` limit. The checked-in value is `4`; this deployment change preserves the current queue behavior and default. |
| `AgentHost:ModelBindingsRevision`, `AgentHost:ModelBindings` | Existing server-owned model bindings and their revision. Change them only through the reviewed runtime configuration process. |

The operator must provide the `agenthost-tls` Secret in namespace
`agentweaver` with Kubernetes type `kubernetes.io/tls`. The deployment helper
uses the Kubernetes server-side table to check the Secret name and type; it
does not retrieve or validate certificate or key data. Verify the certificate
and key through the approved operator process.

## Web settings

The `web-runtime-config.json` map contains:

| Setting | Contract |
| --- | --- |
| `VITE_GATEWAY_URL` | Gateway base path or absolute URL ending in `/api/v1`. The checked-in profile uses the dedicated `https://api.<managed-domain>/api/v1` listener; the Gateway CORS policy must allow the exact Portal origin. Keep the Copilot BFF client on its Portal-relative route. |
| `VITE_IDENTITY_BROKER_URL` | Required HTTPS Broker transport URL used for OAuth. It may use the `auth.<managed-domain>` route alias independently of the stable OIDC issuer. |
| `VITE_IDENTITY_BROKER_ISSUER` | Explicit OIDC issuer, which must exactly match Gateway and Broker configuration. Do not derive or change it merely because the Broker transport uses an alias; this profile retains `https://agentweaver.<managed-domain>/`. |
| `VITE_OAUTH_CLIENT_ID` | Required ID of the explicitly registered public Web client. Do not reuse an acceptance-only client in production. |
| `VITE_OAUTH_SCOPES` | Required space-separated scopes registered for that client. |

These values are public application configuration, not secrets. The OAuth
client's exact redirect URI must match the deployed Web origin.

## Provider option classes not fully represented in runtime maps

This section records the source-level contracts that apply when a provider
section is configured, even when the default ConfigMaps do not contain that
section.

| Options class | Contract |
| --- | --- |
| `NativePostgresMemoryOptions` | Requires `ResourceId`, `DatabaseName`, and `ResourceGeneration >= 1`. Resource and database tokens are 1-256 ASCII letters, digits, `.`, `_`, `-`, or `:`; the Memory `ResourceId` must never change. Schema defaults to `knowledge`; it must start with a lowercase letter, contain only lowercase letters, digits, or `_`, and be at most 63 characters. `public`, `pg_catalog`, `information_schema`, and names beginning with `pg_` are rejected. Revision defaults to `native-postgres-memory-v1` and uses the same token rule. Options schema version defaults to and must equal `1`. |
| `KnowledgeRuntimeOptions` | Requires HTTPS Identity, Projects, and Events addresses, nonempty audiences, and valid Memory options. Context candidates default to `1000` (range `1`-`10,000`), items to `20` (range `1`-`100`), and tokens to `4000` (range `1`-`16,000`). |
| `CosmosMemoryOptions` | Optional section `Knowledge:CosmosProvider`. Endpoint must be a root HTTPS URI. Database and container names must start with an ASCII letter or digit, contain only ASCII letters, digits, `-`, or `_`, and be at most 255 characters. Resource ID is a 1-256 character token and must never change; generation must be positive; revision is a 1-128 character token. Options schema version defaults to and must equal `1`. Adapter negotiation checks the existing `/projectId` partition key, composite index, and non-expiring default TTL. |
| `RedisMemoryOptions` | Optional section `Knowledge:RedisProvider`. Endpoint must be a root `rediss` URI with an explicit port. Resource ID is a 1-256 character token and must never change; generation must be positive; revision is a 1-128 character token; options schema version defaults to and must equal `1`. Database is `0`-`15` (default `0`); key prefix defaults to `agentweaver:knowledge` and allows at most 128 ASCII letters, digits, `.`, `_`, `-`, or `:`. ACL username/password are both present or both absent; usernames are at most 256 token characters, and passwords are 1-4096 characters with no control characters. The password is never formatted into diagnostics. |
| `PostgresSessionsProviderOptions` | Requires resource and database tokens of 1-256 ASCII letters, digits, `.`, `_`, `-`, or `:` and `ResourceGeneration >= 1`. Schema defaults to `events_sessions`; it must start with a lowercase letter, contain only lowercase letters, digits, or `_`, and be at most 63 characters. It rejects `public`, `pg_catalog`, `information_schema`, and names beginning with `pg_`. Revision defaults to `native-postgres-v1` and must be a 1-128 character token. Options schema version defaults to and must equal `1`. Polling defaults to 250 ms (range `50`-`30,000`); reference retention defaults to 365 days (range `1`-`3,650`). |
| `NativePostgresMessagingProviderOptions` | Revision defaults to `native-postgres-messaging-v1`; it must be nonempty, at most 128 characters, and contain no whitespace or control characters. Options schema version defaults to and must equal `1`. Claim lease defaults to 120 seconds (range `10`-`3,600`); maximum message lifetime defaults to 1 day (range `1`-`7`). |
| `CiliumEgressProviderOptions` | Requires a DNS-label namespace, a parseable adapter version, nonempty options revision, and options schema version `1`. Each configured endpoint selector uses an exact `namespace/name`, has at least one non-wildcard label, and sets `k8s:io.kubernetes.pod.namespace` to the namespace in that key. |
| `GatewayOptions` | Requires HTTPS issuer, audience, five fixed HTTPS owner roots, and exact HTTPS `Gateway:WebOrigin`. `Gateway:OwnerRequestTimeoutSeconds` defaults to `15` and must be `1`-`120`. |
| `McpServiceOptions` | Requires an absolute HTTPS Identity issuer and audience; paths are allowed. Gateway address must be an HTTPS service root without credentials, query, or fragment. Gateway request timeout is fixed at 10 seconds. |
| `RuntimeModelBinding` | `ModelId` is required and must be 1-256 ASCII letters, digits, `.`, `_`, `-`, or `:`. `SourceMode` is `HostedCopilot` or `Byok`; `Enabled` defaults to `true`. Hosted Copilot must omit `Provider`; BYOK requires provider type `azure`, `openai`, or `anthropic` and an absolute HTTPS `BaseUrl` without credentials, query, or fragment. `WireApi` defaults to `responses` and allows `responses` or `completions`. `AzureApiVersion` is valid only for Azure and cannot be blank or contain control characters. `Headers` defaults to an empty map; each header name contains only ASCII letters, digits, and `-`, and values cannot contain control characters. `PromptCapacityTokens`, when set, must be positive. `SupportedReasoningEfforts` defaults to an empty list; entries must be unique values from `none`, `minimal`, `low`, `medium`, `high`, or `xhigh`. List only values supported by the model. |
| `AgentSandboxOptions` | All positional options are required; schema version must equal `2`. Revision is a 1-128 character token using ASCII letters, digits, `.`, `_`, `-`, or `:`. Namespace, RuntimeClass, and expected handler are Kubernetes DNS subdomains. Workspace Storage provider ID is 1-128 ASCII letters, digits, `.`, `_`, or `-`. Image reference is at most 512 characters and must end in `@sha256:` plus 64 lowercase hexadecimal digits; platform must be `linux/amd64`; compressed pull size must be positive. CPU accepts a positive integer with a nonzero first digit, a positive decimal with such an integer part, or positive integer millicores ending in `m`. Memory accepts positive integer `Ki`, `Mi`, `Gi`, or `Ti` quantities. Reconciliation timeout is `1`-`900` seconds; poll interval is `1`-`5000` ms; every startup phase budget and the total budget must be positive. Optional nested AgentHost and BuildTest profiles are validated when present. |
| `AgentSandboxAgentHostProfile` | Optional profile. Its ConfigMap and TLS Secret names must be valid Kubernetes DNS subdomains. |
| `SandboxBuildTestAcceptedExecutionOptions` | Optional accepted BuildTest profile. It requires a profile ID of at most 128 valid identifier characters; pinned `linux/amd64` command and collector images; 1-32 distinct absolute executable paths; CPU quantities in the Agent Sandbox format; positive integer `Ki`, `Mi`, `Gi`, or `Ti` memory and ephemeral-storage limits; timeout `1`-`900` seconds; log output from `1`-`1,048,576` bytes; file output from `0`-`67,108,864` bytes; and the exact `offline` egress profile. The collector uses `dotnet` with `Agentweaver.AgentHost.dll`, a supported mode (`--build-test-output-collector-v1` or `--build-test-workspace-collector-v2`), and container name `buildtest-collector`. See [Environment Sandbox testing](../guide/environment-sandbox-testing.md) for the use case. |
| `AzureFilesCsiOptions` | All options are required; schema version must equal `1`. Revision is a 1-128 character token using ASCII letters, digits, `.`, `_`, `-`, or `:`. Namespace and StorageClass are Kubernetes DNS labels. Capacity is at least `1` GiB with no provider-level upper bound; provisioning timeout is `1`-`900` seconds; poll interval is `1`-`5000` ms. |
| `CopilotCostProviderOptions` | Requires 1-256 character resource token, positive generation, 1-128 character options revision, schema version `2`, and an operator-supplied JSON card of at most 262,144 UTF-8 bytes with 1-256 models. The card must use schema version `1`, the exact published Copilot source URL and meter/unit identifiers, USD, per-million-token rates, positive credits-per-currency-unit, and a positive nano-AIU scale equal to `1,000,000,000`. Each model has required default-context rates and may include long-context rates; legacy model multipliers are rejected. The parser computes the SHA-256 hash from the exact JSON text. |
| `AzureCostProviderOptions` | Optional candidate; when configured, all fields and its rate card are required. Schema version is `1`; `PricingModel` is `StandardTokens` or `ProvisionedThroughput`. Resource ID and options revision use the provider token syntax (maximum 256 and 128 characters). Rate-card ID must start with `azure-retail-prices.standard.` or `azure-retail-prices.ptu.`, version is a 1-64 character token, meter source must match the Azure Cost provider, and currency is three uppercase ASCII letters. `NanoUnitsPerUnit` must be positive and equals `1,000,000` for token pricing. Standard token pricing requires positive model-scoped `ModelMultipliers` entries for both input and output rates for every model; each key combines the exact model ID and category with one vertical-bar separator. Provisioned throughput cannot contain token rates and remains unpriced without trusted usage-share evidence. |

## Obtain common Azure values

Run Azure CLI queries only after selecting the intended subscription and
resource group. Replace each placeholder with the reviewed target name.

| Value | Command |
| --- | --- |
| Current tenant ID | `az account show --query tenantId --output tsv` |
| PostgreSQL server FQDN | `az postgres flexible-server show --resource-group <resource-group> --name <server> --query fullyQualifiedDomainName --output tsv` |
| Managed identity client ID | `az identity show --resource-group <resource-group> --name agentweaver-id-<service> --query clientId --output tsv` |
| Key Vault URI | `az keyvault show --resource-group <resource-group> --name <approved-key-vault-name> --query properties.vaultUri --output tsv` |
| AKS OIDC issuer | `az aks show --resource-group <resource-group> --name agentweaver-aks --query oidcIssuerProfile.issuerUrl --output tsv` |
| AKS-managed public domain | `az aks show --resource-group <resource-group> --name agentweaver-aks --query ingressProfile.webAppRouting.defaultDomain.domainName --output tsv` |

The identity's client ID is not its principal object ID. Use the field required
by the specific Azure or PostgreSQL operation. Never put either identifier in
a secret field.

## Find values that Azure CLI does not return

Use the approved deployment inputs and owner configuration for values that
describe Agentweaver services or provider contracts. Do not guess an address,
audience, identifier, or revision from a resource name.

| Setting or value type | How to obtain it |
| --- | --- |
| PostgreSQL connection string | Combine the server FQDN from the Azure CLI query above with the approved database name and runtime Entra role. The role name must match the service's managed identity name. Use port `5432` and `SSL Mode=VerifyFull`; omit the password. |
| `*TenantId` and `*ClientId` | Use the selected tenant and the user-assigned identity's client ID from the CLI queries above. For PostgreSQL, confirm the federated credential is scoped to the exact namespace and ServiceAccount in the applied workload manifest. |
| `*TokenFilePath` | Copy the absolute path from the workload-identity projected volume and mount in the service's Deployment and ServiceAccount configuration. The path is not an Azure resource property. |
| Issuers and service audiences | Use the Identity Broker issuer and the exact audience registered for each service client in the approved identity configuration. Keep issuer and audience values consistent across the calling service and its owner. |
| `*BaseAddress`, `*OwnerAddress`, `*WebOrigin`, and redirect URIs | Use the reviewed DNS and TLS routing plan for the target. Service roots are internal owner addresses; Web origin and OAuth redirect URIs are exact public HTTPS values. The Kustomize base does not create public routing. |
| Provider `ResourceId`, `ResourceGeneration`, `OptionsRevision`, and `OptionsSchemaVersion` | Use the provider catalog and the owning resource's lifecycle record. Keep IDs stable, use generation `1` for a new resource, and change generation only after the resource is wiped or replaced. Use the options schema version required by the selected adapter; do not invent a newer version. |
| RuntimeClass, handler, StorageClass, and namespace | Read the installed cluster objects and the approved workload profile. For example, inspect `kubectl get runtimeclass -o yaml` and `kubectl get storageclass`; confirm names against the deployment manifests and namespace quota. |
| Model IDs | Select the exact ID returned by the supported Copilot SDK model catalog. Do not substitute a display name or alias. |
| Copilot `RateCard:Json` | Use the versioned published Copilot rate-card snapshot accepted by the provider. Preserve its exact JSON fields; the runtime hashes the supplied text. |
| Platform policy document | Use the reviewed source-controlled AGT YAML policy. Validate it against the platform adapter before deployment; the runtime's default policy is deny. |
| Secrets and private keys | Create the operator-managed Kubernetes Secret from the approved upstream provider or certificate workflow. The ConfigMaps contain only secret references or file paths, never the secret values. |

The checked-in ConfigMaps are examples of the required key shape, not a source
of target-specific IDs or production credentials. Record the approved values
with the deployment inputs before applying the bundle.
