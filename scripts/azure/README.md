# Azure operator tooling

These dependency-free tools define and inspect infrastructure.
They do not deploy a service or prove workload identity.
The [Azure infrastructure specification](../../docs/specs/azure-p0-infrastructure.md)
describes source receipts, target guards, and the separate
[Foundation Probe](../../docs/specs/foundation-probe.md) runtime gate.

## Offline validation

Issue sync adds Orchestrator `027_periodic_issue_sync.sql`, requiring the
backlog contract's 026, and Identity Broker
`20261021000100_AddIssueSyncGrants`. They are **unapplied code-only migrations**.
Orchestrator requires exactly `SELECT, INSERT, UPDATE` on `issue_sync_projects`
and `issue_sync_receipts`; Identity requires exactly `SELECT, INSERT, UPDATE`
on `identity_broker.issue_sync_grants`, and `SELECT, INSERT` only on
`identity_broker.issue_sync_mint_audit`. No new DELETE, default privilege,
schema CREATE or authority function EXECUTE is granted. These database grants,
the new migration plan hash, service TLS configuration, and live application-level
issue-sync grant creation remain separate approval items. The Projects & Config
runtime role receives exactly `SELECT, INSERT, UPDATE` on
`casting_generation_requests`; this grant is included in the same reviewed plan.
Source validation does not perform a migration, grant or deployment action.
The offline plan hash for this source catalog is
`ac1f6f403db47277c136eb8826b775e87f914ef99adbbce39934df6f3af68194`.
It is not an approval receipt. The runner uses its explicit registered
version list, not contiguous numbering; the absent 017 does not require a
placeholder. The Core list is 1-16, 18-33, and 35-51; 034 is not in the
catalog. Readiness ordering checks exact supported versions, not only range
endpoints. Version 027 requires 026 only.
Version 028 adds the append-only `guardrails_evaluations` table. It requires
027 and needs exactly `SELECT, INSERT` on `orchestrator.guardrails_evaluations`
plus the `reject_guardrails_evaluation_mutation()` trigger function. It is an
**unapplied code-only migration**.
Version 029 adds the `spend_budget_reservations` and
`spend_budget_accounting_cursors` tables for spend budget enforcement. It
requires 028 and needs exactly `SELECT, INSERT, UPDATE` on both tables, with no
DELETE. It is an **unapplied code-only migration**.

Orchestrator migration `032_source_control_pull_request_records.sql` adds the
`source_control_pull_requests` table for the project pull request list. It
requires migration 012 and is part of the reviewed Core catalog and default database maintenance
plan. The source-bound plan hash covers migration 032 and its exact `SELECT, INSERT,
UPDATE` grant on
`orchestrator.source_control_pull_requests`. The Orchestrator migration Job
applies it in catalog order and verifies the complete ledger and table. Startup still
accepts a complete pre-032 schema during rollout, but the pull request list
returns `503 pull_request_records_unavailable` until the maintenance Job applies
the plan.

Migration `033_priority_link_repository_identity.sql` requires only 024, not
032. It adds nullable provider and repository columns while preserving legacy
rows. In one transaction it checks the data, creates separate unique indexes
for identified and number-only links, then drops only the obsolete target
index. No rows, tables, columns, schemas or grants are removed.

Deploy the compatible owner images first on schema 031, then apply 032, 033,
and 035 in catalog order.
The new owner accepts both complete shapes in startup and readiness verification.
On 031, issue and pull request link saves return `database_update_pending`
instead of losing repository identity; existing operations continue.
On 033 those saves work. Position and batch-ready writes remain unavailable
until 035 is applied. Older images reject 033 and are not a rollback target.
The source-owned machine-readable compatibility list is
`services/orchestrator/Agentweaver.Orchestrator/schema-compatibility.json`.
Migration `036_maf_root_model_turn_admissions.sql` adds an append-only owner
record for coordinator-root model-turn admission. Root generation fails closed
until the table and its immutability trigger are applied. It is optional to
readiness during rollout and has no mutation grant; the runtime role receives
only `SELECT, INSERT`. The table references run/session records from version 001
and coordinator decisions from version 002; its immutability trigger reuses the
function introduced in version 021, which is its prerequisite. The migration
runner applies the registered catalog in ascending order and permits the
reserved gap at 034.
Migration `037_maf_child_spawn_authorization.sql` adds append-only authorization
receipts and consumption records for child-spawn intents. Each receipt binds
the exact intent hash to the authenticated actor, current root fence, confirmed
plan step, accepted selection context revision, and provider decision and
options revision. The owner-local consumer rechecks current authority and
records one consumption for that same hash inside the caller's transaction.
Only an allow decision can be recorded; deny and provider errors fail closed.
Both tables have exactly `SELECT, INSERT` in the runtime plan and are optional
to readiness during rollout. The migration reuses the immutability trigger
introduced in version 021.
Migration `038_source_control_pull_request_operations.sql` adds an operation
ledger for idempotent pull-request creation. It requires migration 012 and
grants the Orchestrator runtime role exactly `SELECT, INSERT, UPDATE` on
`orchestrator.source_control_pull_request_operations`. The owner can reserve an
operation before contacting Source Control, then record the pull-request
number. Migration 038 is optional during readiness until its table and ledger
entry are applied.

Migration `039_runtime_execution_evidence.sql` adds the dedicated append-only
`maf_runtime_evidence_receipts` ledger. The runtime plan grants exactly
`SELECT, INSERT`, with no column-scoped UPDATE. Separate source-owned guards
reject row UPDATE/DELETE and statement TRUNCATE; initializer readback verifies
both and the owner-only trigger function. Migration 039 is optional during
readiness, but evidence reads and writes return `database_update_pending` until
it is applied. These are source contracts, not approval to apply grants or deploy.

Migration `040_p1_run_request_provenance.sql` links an existing Projects setup
receipt to a new run request and an atomically accepted Core root, decision and
invocation binding. It requires 023 and adds two immutable tables with
`SELECT, INSERT` runtime rights. Only `UPDATE (provenance_id)` on
`p1_run_request_provenance` and `UPDATE (core_invocation_id)` on
`p1_invocation_bindings` are granted for row locks. Their triggers reject
every row UPDATE/DELETE and statement TRUNCATE; initializer readback verifies
the guards. Readiness accepts the complete pre-040 shape for ordinary runs.
Projects locks end with the remote receipt read, so revocation can race with
the later Core commit. No live migration, grants or deployment are performed.

The Core catalog and plan include 032, 033, and 035-045; the maintenance Job
applies the included versions in order.
Existing grants on the Priority link table cover the added columns.

Orchestrator migration `035_backlog_task_queue_position.sql` requires migration
016, which creates `backlog_tasks`. It adds a nonnegative queue position,
backfills order per project and task state, and adds an index for ordered reads.
The runtime plan includes the exact `DELETE` grant on `backlog_tasks` for guarded
task removal. The migration and grant are code-only until separately approved;
source validation does not apply either one.

Orchestrator migration `026_backlog_task_content.sql` adds task content,
open/closed lifecycle and a unique repository issue identity. It requires
migration 021 and has no schema dependency on migration 025, which requires
only migration 002. The migrator applies missing registered versions in
ascending order. It takes an
`ACCESS EXCLUSIVE` lock on `backlog_tasks` and blocks writes until commit.
It adds no tables or runtime privileges: existing `SELECT, INSERT, UPDATE`
grants on `backlog_tasks` and `backlog_projects` remain sufficient.
The Core version list changes the PostgreSQL plan hash. Applying migration
026, reconciling existing grants, and accepting the new exact plan hash are
separate, unapplied operator steps that require approval. Source checks do
not authorize or perform them.

Orchestrator migration `030_backlog_task_origin.sql` adds the
`backlog_plan_promotions` and `backlog_task_origins` tables. They record
each promotion of a confirmed work plan into backlog tasks and the origin of
each promoted task. The migration does not alter `backlog_tasks`. Its foreign
keys take `SHARE ROW EXCLUSIVE` locks on `backlog_projects`,
`backlog_tasks`, and `coordination_sessions`, which block writes to those
tables until commit. The plan grants the orchestrator role exactly
`SELECT, INSERT` on both new tables, with no `UPDATE`, `DELETE`, or default
privileges. Migration 030 must be applied before the promotion routes work.
Applying it, granting those privileges, and accepting the new exact plan hash
are separate operator steps that require approval.

Run these commands from the repository root:

```powershell
npm run test:azure
az bicep build --file infra\bicep\main.bicep --stdout
az bicep build --file infra\bicep\aks-redeploy.bicep --stdout
kubectl kustomize deploy\k8s\base
npm run release:validate
npm run test:release
```

No Azure account, credentials, or cluster connection is necessary.
Tests use fake transports and generated local fixtures.
The only real Azure CLI test reads local CLI version information.

## Identity Broker post-migration permissions

The initial Broker database bootstrap creates the migration-owned
`identity_broker` schema and gives the runtime schema `USAGE`. Before tables
exist, `IDENTITY_POSTGRES_RUNTIME_GRANTS_PENDING` is expected; it does not
prove runtime readiness.

The Broker migration Job applies migrations and then the embedded
`infra/bicep/postgres-identity-runtime-grants.sql` as the migration identity.
The Job explicitly configures `IdentityBroker__Migration__RuntimeRole` as
`agentweaver-id-identity-broker`. The grant transaction checks ownership of
20 named tables, applies only their approved permissions, and keeps
`identity_broker.__ef_migrations_history` read-only for the runtime. A rerun
with a corrected image also applies grants when there are no pending migrations.
The guarded operator bootstrap applies the same definition after migration.

Read-only `--verify-identity-postgres-bootstrap` verifies role and schema
boundaries and, once history exists, the same post-migration table permissions.
It fails on missing history `SELECT` and never applies a grant.

For the exact repair SQL, identity, and approval boundary, see
[Identity Broker migration history and grants](../../docs/reference/runtime-configuration.md#identity-broker-migration-history-and-grants).
Merging a source fix does not repair the existing database. A separately
approved migration Job rerun must use an image containing the fix; an old
image does not gain the new grant step. The guarded bootstrap can apply the
existing canonical grants without a new Broker image, but it reconciles all
listed table grants and uses temporary cluster resources. Neither path is
authorized by a successful source test or by merging a pull request.

## Azure-managed Agent Sandbox extension

`scripts/azure/deploy.mjs` and `scripts/azure/plan.mjs` support
`--install-agent-sandbox` as an explicit opt-in after the checked
infrastructure receipt. Default deployments do not install or modify any
Sandbox controller.

- **Offline plan (`plan.mjs` or `deploy.mjs` without `--execute`):** Reports
  the `Microsoft.AgentSandbox` (`agent-sandbox`) step separately in
  `postDeploymentChanges` without calling `az k8s-extension` or `kubectl`.
- **Execution (`deploy.mjs --execute --install-agent-sandbox`):** Uses the same
  approved subscription, cluster, and Kubernetes API to verify managed identity,
  Kubernetes `>= 1.35`, the Kata `RuntimeClass` and Ready capable nodes, and
  installs or reuses `Microsoft.AgentSandbox` (`agent-sandbox`). It stops
  without auto-uninstalling if an upstream controller owns the cluster (during
  handover, pause Sandbox writers and remove only the conflicting controller
  objects while keeping the four Sandbox API definitions, workspace storage
  share, and `agentweaver` namespace; compatible retained CRDs are permitted),
  and verifies extension `Succeeded` state, controller readiness, and
  all four Sandbox CRDs before completing.
- **Microsoft requirement vs. test exception:** Generic targets require Kata v2
  (`kata-vm-isolation-v2`, handler `kata-v2`, node label
  `kubernetes.azure.com/kata-vm-isolation-v2=true`) and service default version
  `>= 1.0.7`. The registered non-production target `awwus2np01` opts in on
  existing Kata v1 (`kata-vm-isolation`, handler `kata`, node label
  `kubernetes.azure.com/kata-vm-isolation=true`) with `--version 1.0.7` and
  `--auto-upgrade-mode none`.

<span id="limited-p1-runtime-identities"></span>

## Limited service runtime identities

`infra/bicep/p1-runtime-identities.bicep` is separate from the full foundation deployment.
It uses the existing resource group location and the `<namePrefix>-aks` OIDC issuer.
The `namePrefix` allowed values are the registered install targets.
Before applying it, verify that the resource group and cluster locations match.
It creates only the Projects & Config, Environment, Knowledge, Events & Sessions,
and Orchestrator runtime identities and their exact ServiceAccount federations.
Every federation names its service in `agentweaver` and accepts only
`api://AzureADTokenExchange`.
The Events & Sessions identity receives Storage Blob Data Contributor only on
the existing private `session-material` container.
The target preflight does not enumerate existing resources or compare
federated-credential bindings after deployment.
Supply the existing resource group tags and the exact reviewed source SHA.

Use the guarded installer option to apply it. It accepts only the AKS-only
template and parameters for a registered target:

```powershell
node scripts\azure\deploy.mjs `
  --resource-group <target> `
  --template infra\bicep\aks-redeploy.bicep `
  --parameters infra\bicep\parameters\<target-aks-parameters>.approved.json `
  --subscription <subscription-id> --allowed-subscription <subscription-id> `
  --tenant <tenant-id> --allowed-tenant <tenant-id> `
  --bootstrap-runtime-identities
```

Without `--execute`, the command prints the plan and changes nothing. With
`--execute`, it runs the AKS-only deployment and the Azure Monitor step. Then it
checks that the cluster and resource group locations are the same, and deploys
this template with `namePrefix=<target>`, the resource group tags, and the
source SHA. It accepts the result only when the deployment succeeds and returns
the five identities in order with valid client and principal IDs and the
cluster OIDC issuer. It does not read back the federated credentials. The
receipt field `runtimeIdentities` lists each name, client ID, and principal ID.
The template is declarative. A second run keeps the same identities, client
IDs, and principal IDs. It resets the identity tags to the resource group tags
plus `service` and the source SHA, and points the federations at the current
cluster issuer. If the step fails, the error starts with
`Infrastructure deployment succeeded, but runtime identity setup failed`.

This template defines no database grant, migration, certificate, server,
storage account, cluster, or node pool change. It does not alter Broker, Probe,
or migration identities.
Applying it requires approval for these five identities and workload links.
A created identity does not prove database access or a ready service.

### Session-material container repair

Use `infra/bicep/p1-session-material-access.bicep` only when the approved
`agentweaver` resource group already contains the `agentweaverblob` storage
account and `agentweaver-id-events-and-sessions` identity, but is missing the
private `session-material` container or its container-scoped role assignment.
This focused template creates only that container and the Events identity's
Storage Blob Data Contributor assignment on it. It does not create or update
identities, federations, the storage account, networking, or workloads.

After separate operator approval, apply it with:

```powershell
az deployment group create `
  --subscription 90ab3701-83f0-4ba1-a90a-f2e68683adab `
  --resource-group agentweaver `
  --name agentweaver-session-material-access `
  --template-file infra\bicep\p1-session-material-access.bicep `
  --parameters namePrefix=agentweaver
```

This command is an operator procedure, not a command run by local source checks
or by merging a pull request. The template requires the storage account and
identity to exist before deployment.

<span id="p1-postgresql-initialization-and-migration-plan"></span>

### PostgreSQL initialization and migration plan

The recorded continuation receipt uses plan hash
`a056bf074940b858b7eb05c78c7e96e2e6663d5b7ea291d99997eaccbbf073c8`.
This hash identifies a historical plan. It does not prove that the live
database matches that plan or the current migration catalog. Use `--inspect`
to read the live migration versions, ownership, grants, and planned relations.
Use `--apply-pending-migrations` only for separately approved updates, as
described in [Applying later approved migrations](#applying-later-approved-migrations).

Never run `--initialize` against an existing database. That mode requires an
empty target. A failed receipt also does not prove that a database transaction
rolled back. Inspect the live database before retrying any database operation.

Initialization requires `--initialize` with full source and Core merge SHAs,
the exact source plan hash, and a new receipt path under that source copy's
`Temp` directory. It requires a clean source checkout whose `HEAD` and fetched
`origin/v1` both match the supplied source SHA. It validates the reviewed Core
merge and required migration wiring, and recomputes the plan hash. It then
requests an Azure CLI token, connects to verify the exact operator and fresh
target, and runs the permission preflight before role creation. These checks
block unsafe writes; they do not prevent credential requests or database
connections. Fresh initialization also requires the dedicated Projects
migration role to have no memberships of its own and proves the operator can
`SET ROLE` to it, either through existing SET membership or a temporary
membership grant that is rolled back during preflight. If neither path is
available, initialization stops before role creation. Schema creation,
Projects migrations, reviewed runtime-grant reconciliation, and any temporary
membership are then committed or rolled back together as the dedicated owner;
existing SET membership is preserved. The CLI arguments are technical guards,
not approval.
The source validates all planned row-lock mutation guards and, before
committing grants, reads back each installed trigger and function to verify the
exact table, trigger type, function body/owner, and absence of runtime EXECUTE.
The source plan lists 49 Core versions: 1 through 16, 18 through 33, and 35 through 51.
The current image requires 1 through 16 and 18 through 31. Versions 32, 33,
and 35 through 51 are optional during rollout; versions 17 and 34 remain intentionally absent.
Version 22 adds the run completion time. It needs no new grant because the
runtime role already has table-level UPDATE on `accepted_runs`.
Version 23 adds durable interactive requests, cancellation receipts,
`cancelled_at`, and the `cancelled` state. Its runtime grants are
`SELECT,INSERT,UPDATE` on `project_run_requests` and `SELECT,INSERT` on
`project_run_cancellations`. Its execution-state CHECK validation scans
`accepted_runs`. Its `ACCESS EXCLUSIVE` lock blocks reads and writes to `accepted_runs`
until the migration transaction commits. It doesn't alter `sessions` or build indexes on
existing tables. Review the table size and plan a write pause.
Version 24 adds private Chief of Staff conversations and Priorities in four new,
empty tables. It doesn't alter or scan existing tables. Its runtime grants are
`SELECT,INSERT` on `chief_of_staff_conversations`, `SELECT,INSERT,UPDATE` on
`chief_of_staff_priority_lists` and `chief_of_staff_priorities`, and
`SELECT,INSERT,DELETE` on `chief_of_staff_priority_links`.
Version 25 adds the empty `user_notification_dismissals` table. Its only
predecessor is version 2, which creates `coordinator_gates`. It doesn't alter or
scan existing tables. Its runtime grant is `SELECT,INSERT` on that table.
Version 26 adds backlog task content columns and a unique repository issue index.
It requires version 21, adds no tables or grants, and blocks writes to
`backlog_tasks` until commit.
Version 30 adds the empty `backlog_plan_promotions` and `backlog_task_origins`
tables. It requires version 26 and doesn't alter existing tables. The migrator
applies it after version 29 because it follows catalog order. Its foreign keys
take `SHARE ROW EXCLUSIVE` locks that block writes to `backlog_projects`,
`backlog_tasks`, and `coordination_sessions` until commit. Its runtime grant is
`SELECT,INSERT` on each new table.
Version 31 adds the empty `user_notification_promotion_dismissals` table.
It stores caller dismissals of backlog promotion notices and has a foreign key
to `backlog_plan_promotions`, so it requires migrations 025 and 030.
The foreign key takes a `SHARE ROW EXCLUSIVE` lock on
`backlog_plan_promotions` until commit. Its runtime role needs only
`SELECT,INSERT` on the new table.
Events requires versions 1 through 11 and preserves the earlier version-2 layout.
The initializer compares each plan catalog with the migrator's compiled
`SupportedVersions` list instead of matching migrator source text.
The plan lists 150 tables and fourteen exact row-lock columns.
Applying migrations or grants, or running initialization with the new plan hash,
requires separate approval.
The plan contains five principal object IDs from the approved target snapshot.
The initializer does not query Azure to refresh those IDs. Review the plan and
its hash against the approved deployment before initialization; unresolved
markers are rejected before credential requests.
For a separate registered target, add `--resource-group <target>`. The plan
then uses the PostgreSQL server, cluster, and five principal object IDs of that
target, so its hash is different. The PostgreSQL role names stay
`agentweaver-id-<service>`. Run `npm run db:maintenance:setup -- --resource-group <target> --execute`
first: the initializer creates the PostgreSQL role for the
`<target>-id-projects-config-migration` identity. `--initialize` and
`--repair-projects-config-connect` need that identity.
`--inspect` and `--apply-pending-migrations` also accept a separate target. The
reviewed `--continue-after-projects-config` mode reads the plan of an earlier
source and supports only `agentweaver`.
The Environment runtime bootstrap profile replacement store receives exactly
`SELECT, INSERT` on `environment.runtime_bootstrap_profile_replacements`. It
receives no `UPDATE`, `DELETE`, or default privileges. The source catalog lists
29 exact function signatures and grants runtime `EXECUTE` only to the casting
authority.
The five new update guards reject changes with SQLSTATE `55000`.
Three history guards use SQLSTATE `P0001` and block updates, deletes, and truncates.

### Continuing from a verified Projects-only prefix

`--continue-after-projects-config` is a separate continuation mode for a database
whose five runtime roles already exist and whose Projects & Config schema is the
only migrated service schema. It requires the exact prior source, plan hash, and
receipt bytes, and writes a new receipt rather than replacing the old one.
Before creating another service schema, the continuation validates the exact
Projects migration history, object inventory, dedicated migration ownership,
reviewed runtime grants, ACLs, and setup guards.
It rejects unplanned views and materialized views, including views that could
expose owner-only data after runtime schema access is granted.
Before the final grant transaction, planned non-runtime functions in the
remaining service schemas may have only their exact owner grant, or that grant
plus PostgreSQL's default `PUBLIC EXECUTE`; the casting function must remain
owner-only. Any grant to a runtime or other role in those schemas is rejected.
The Projects & Config runtime role already has only the
permissions reconciled from the reviewed plan; the other runtime roles have no
schema access at this point. The final transaction adds `CONNECT` and the
planned grants for the remaining services without changing Projects & Config
privileges.

The continuation migrates the remaining four service schemas without runtime
table, sequence, or function grants. It verifies each exact migration inventory
and owner-owned object inventory before applying the one final grant transaction.
A failure stops the sequence and preserves the earlier receipt. These source
checks and disposable PostgreSQL tests do not authorize or prove live database
execution.

Run the continuation checks against a disposable PostgreSQL container:

```powershell
dotnet test tests\Agentweaver.FoundationProbe.Tests --filter FullyQualifiedName~P1PostgresContinuationPostgresTests
```

### Repair Projects migration database CONNECT

Use `--repair-projects-config-connect` when an initialized separate target is
missing the database `CONNECT` grant for
`agentweaver-id-projects-config-migration`. The mode is limited to a registered
separate target. It checks the source plan, the target Entra identity, the
existing PostgreSQL role mapping, the `agentweaver` database, and ownership of
the `projects_config` schema before it writes.

The mode grants only database `CONNECT`. It reads back the direct database ACL
and the effective `CONNECT` privilege before it commits. If the role already
has exactly that direct grant, the mode makes no change. If the role has any
other direct database privilege, the mode stops and leaves the ACL unchanged.
It does not create roles or schemas, run migrations, or change any other grant.
It writes a stage receipt under `Temp`.

Run this command from a clean checkout whose `HEAD` matches fetched `origin/v1`:

```powershell
node scripts\azure\bootstrap-p1-postgres.mjs --resource-group awwus2np01 --repair-projects-config-connect --execute
```

The command does not need a Core merge SHA. It verifies Identity Broker in
read-only mode and uses the same private tunnel for the P1 check. Its success
marker proves only the database grant and readback. It does not prove runtime
identity or deployment.

### Applying later approved migrations

For routine updates, use the
[database maintenance runner](../../docs/guide/database-maintenance.md)
(`npm run db:maintenance`). It runs the migrations as in-cluster Jobs and needs
no tunnel. `npm run db:maintenance:setup` prepares it once: it creates the
migration and workflow identities, runs the schema ownership handover, and
configures the GitHub environment, then applies and checks the workflow
identity's namespace-scoped Kubernetes Role and RoleBinding. It creates no
custom Azure role definition. Without `--execute` it only checks. After the
handover, the operator no longer owns the migration schemas, and the two modes below
fail their ownership checks.

Use these modes for a database that is already initialized. Neither needs a
prior receipt, recreates roles or schemas, resets data, or reruns the Identity
Broker bootstrap. Both still require a clean checkout whose `HEAD` matches the
fetched `origin/v1`. The script passes that commit to the initializer as the
source, together with the plan hash computed from it.

`--inspect` is read-only. Both database sessions run with
`default_transaction_read_only=on`, and the tool checks that setting before it
reads. It reports the plan principals, Entra service principals, database
grants, and Identity Broker history. For each service it reports schema owner
and ACL, migration history, planned, pending, and unplanned versions, relations
with runtime privileges, and missing planned relations. It writes no receipt and
ends with `P1_POSTGRES_INSPECTION_FINISHED writes=false`. It takes no Core
merge SHA.

```powershell
node scripts\azure\bootstrap-p1-postgres.mjs --inspect --execute
```

`--apply-pending-migrations` requires `--max-core-version` and
`--max-events-version`. Each maximum must equal the highest version in the plan,
and the plan must equal the migrator's compiled catalog. A source with a later
migration therefore fails closed instead of applying it, because the migrators
apply every missing catalog version. Before any write, the mode checks:

- the five runtime roles, object-ID mappings, and operator memberships;
- each runtime role's exact database `CONNECT`;
- each service schema's operator ownership and ACL, plus the Projects & Config
  dedicated-owner and reviewed runtime-grant contract;
- that every existing relation is planned, owned by its expected schema owner, and within its
  planned runtime privileges;
- that Core and Events histories are exact prefixes of the plan, with no gaps
  or unplanned versions. Other services must already match the plan exactly.

Add `--dry-run` to stop after these checks; it prints the pending versions and
`P1_POSTGRES_PENDING_MIGRATIONS_DRY_RUN writes=false`. Without `--dry-run`, the
mode applies only the pending versions and verifies each migrated history and
object inventory. It then applies the exact pending-service grants in one
transaction, reads back every ACL before commit, and writes a new receipt under `Temp`. It
ends with `P1_POSTGRES_PENDING_MIGRATIONS_APPLIED`. That marker does not prove
runtime identity or deployment.

```powershell
node scripts\azure\bootstrap-p1-postgres.mjs --apply-pending-migrations --dry-run --max-core-version <highest-core> --max-events-version <highest-events> --core-merge-sha <sha> --execute
node scripts\azure\bootstrap-p1-postgres.mjs --apply-pending-migrations --max-core-version <highest-core> --max-events-version <highest-events> --core-merge-sha <sha> --execute
```

Run `--inspect` again after applying, and prove each new version from the live
history.

### Bootstrapping the first TenantAdmin

After the Projects & Config Deployment is ready and the approved user has
signed in through the Identity Broker, run the one-shot
`--bootstrap-first-tenant-admin` command from a clean checkout at the fetched
`origin/v1` tip. The target's immutable runtime ConfigMap must contain that
user's approved issuer, subject, and tenant. The command does not accept a
different identity as an argument.

Use the exact immutable Projects & Config image approved for the target. The
runner verifies the image and source, checks the approved ConfigMap and
maintenance Lease, and verifies that the `projects-config-migration`
ServiceAccount uses the target's managed identity. It creates one Job from the
existing hardened migration template. The Job uses Workload Identity; the
runner does not require an operator PostgreSQL token or create a credential
Secret.

```powershell
npm run db:maintenance:projects-config -- --image ghcr.io/sabbour/agentweaver.projects.config@sha256:<digest> --bootstrap-first-tenant-admin
npm run db:maintenance:projects-config -- --image ghcr.io/sabbour/agentweaver.projects.config@sha256:<digest> --bootstrap-first-tenant-admin --execute
```

For a registered separate target, add `--resource-group <target>`. The runner
removes the Job and writes a sanitized receipt outside the checkout. It reports
`created`, `already-present`, or `conflict`. A conflict means another active
TenantAdmin exists, so the command makes no grant. If a Job fails or its result
is unclear, stop and inspect the receipt and cluster state before another
attempt.

### Bootstrapping the first PlatformAdmin

After the first TenantAdmin is ready and Projects & Config migrations have
been applied, run `--bootstrap-first-platform-admin`. The runner uses the same
approved ConfigMap, verified workload identity, image checks, Lease, and Job
template. The command verifies the migration history. It does not migrate or
apply runtime grants.

Without `--execute`, it checks the image, source, approved identity, workload
identity, and Lease, then writes a plan receipt outside the checkout. Add
`--execute` to create the Job:

```powershell
npm run db:maintenance:projects-config -- --image ghcr.io/sabbour/agentweaver.projects.config@sha256:<digest> --bootstrap-first-platform-admin
npm run db:maintenance:projects-config -- --image ghcr.io/sabbour/agentweaver.projects.config@sha256:<digest> --bootstrap-first-platform-admin --execute
```

The runner reports `created`, `already-present`, or `conflict`. A conflict
means another active PlatformAdmin exists, so the command makes no grant.
Before retrying a failed or unclear bootstrap, run the read-only inspection:

```powershell
npm run db:maintenance:projects-config -- --image ghcr.io/sabbour/agentweaver.projects.config@sha256:<digest> --inspect-first-platform-admin
```

Inspection runs directly without `--execute`, under the same Lease and
Workload Identity. Its database transaction is `REPEATABLE READ` and
`READ ONLY`. It does not grant, revoke, repair, or migrate data. The sanitized
receipt reports the approved membership, active assignment IDs, revisions and
states, matching membership and role-assignment audit rows, and only a count
of other active PlatformAdmins. Do not retry if an assignment is missing its
matching audit evidence or the inspection result is incomplete or ambiguous.

### Projects & Config baseline consume-guard cutover and recovery

`db:maintenance:projects-config`, `deploy:kustomize`, and `azure:deploy-from-commit`
share `Lease/p1-db-maintenance-lock` in namespace `agentweaver` and acquire it
before reading `ConfigMap/p1-db-maintenance-state`, checking schema state, or
scaling `deployment/projects-config`.

- **Pre-migration scale-down and markers:** When the live `deployment/projects-config`
  image predates `20261128012056_AddNativeAcsProjectPolicyBaselineConsumeGuard`,
  the runner saves its replica count, scales `deployment/projects-config` to `0`,
  persists `projectsConfig.consumeGuardPending = 'true'` in
  `p1-db-maintenance-state` before creating the migration Job, and persists
  `projectsConfig.consumeGuardRequired = 'true'` after the Job succeeds.
- **Standalone follow-up rollout:** After migrating an older live image,
  `db:maintenance:projects-config` leaves `deployment/projects-config` at `0`
  replicas so the old image cannot restart against the updated trigger and
  grants. Roll out the compatible `agentweaver.projects.config` image on
  existing installations using either:
  - `npm run deploy:kustomize -- --image-manifest <projects-config-manifest.json> --resource-group <name> --execute` (where `<projects-config-manifest.json>` pins `{"images":{"agentweaver.projects.config":"sha256:<digest>"}}`)
  - `npm run azure:deploy-from-commit -- <40-char-commit-sha> --projects-config-only --resource-group <name> --execute`
- **Failed-before-commit recovery:** If the migration Job fails before committing,
  the runner settles the `<run-id>` Job and Pods first. Only when no `<run-id>`
  Job or Pod remains active, it runs the read-only Pair A check (`--verify-projects-config-pair-a`,
  which acquires session-level `pg_advisory_lock` for `agentweaver.projects_config.migrate`
  before `BEGIN ISOLATION LEVEL REPEATABLE READ READ ONLY`; pass `--verifier-image <ref>`
  when `--image` predates `20261128012056` and no live verifier-capable image is deployed).
  When exact Pair A is proven, it clears `projectsConfig.consumeGuardPending` and
  restores `deployment/projects-config` replicas; otherwise it keeps the marker and
  leaves `deployment/projects-config` at `0`.
- **Lease retention and `--release-lock`:** If Job or Pod cleanup fails or
  leaves an unsettled run, the runner retains `Lease/p1-db-maintenance-lock`.
  Inspect `kubectl -n agentweaver get lease p1-db-maintenance-lock -o json` for
  `spec.holderIdentity`, delete the `<run-id>` Job and Secret, verify no active
  `<run-id>` Pod remains, and run
  `npm run db:maintenance:projects-config -- --release-lock <run-id>` (which
  deletes the Lease using UID and resourceVersion preconditions and requires
  `list jobs` permission).
- **Entry-point boundary:** These Lease, scale-down, and rollback gates apply
  inside `db:maintenance:projects-config`, `deploy:kustomize`, and
  `azure:deploy-from-commit`. Direct `kubectl` edits or older scripts invoked
  outside those three entry points bypass these gates; use the guarded entry
  points for all deployments, rollbacks, and migrations.

`npm run platform:runtime-defaults` signs in through the browser helper with
`P1_SETUP_SCOPES`, reads `/api/v1/platform/runtime-defaults`, and compares it
with the reviewed `deploy/k8s/runtime-configs/platform-runtime-defaults.json`.
Pass the selected `environment.tenantId` from the acceptance harness manifest with
`--tenant`; every API request carries it in `X-Agentweaver-Tenant`.
The default invocation is read-only. Add `--execute` to write differing
reviewed defaults with the current expected revision. If the current defaults
already match, execute mode is a no-op and reports the current revision.
For optional fields, comparison treats an omitted value as null. All other
values, including credential references, must match. A redaction marker is not
a verified value. After a write, the script reads the configuration and revision
again before it succeeds. A failed write or readback may still have created a
revision. Check the current revision and configuration before retrying; stop if
the readback is unavailable or ambiguous. The script never writes or prints the
access token.

```powershell
npm run platform:runtime-defaults -- --base-url https://<gateway-host> --issuer https://<identity-broker-host>/ --audience https://<api-audience>/ --tenant <tenant-id>
npm run platform:runtime-defaults -- --base-url https://<gateway-host> --issuer https://<identity-broker-host>/ --audience https://<api-audience>/ --tenant <tenant-id> --execute
```

#### Projects & Config migration grants

The supported deployment runs the existing Projects & Config migration Job as
its dedicated Workload Identity. `ProjectsConfigMigrator` applies EF
migrations, then applies the reviewed runtime grant plan and verifies the
exact object inventory and least-privilege result in one transaction. A
mismatch fails the Job before the Kustomize workload rollout. There is no
separate operator grant step or receipt gate.

The migration identity must own only the `projects_config` schema and its
planned objects. The runtime role receives only the permissions in
`scripts/azure/lib/p1-postgres-plan.json`; update and review that plan when a
new object needs runtime access. Do not add blanket/default grants or widen
the identity to make a migration pass.

This plan is applied and verified transactionally inside the migration Job.


The source preflight rejects incompatible PUBLIC privileges before the first write.
It also rejects default grants to unrelated principals and an inherited-only
database CONNECT grant option. It does not revoke existing privileges to proceed.
Database access lists use effective grants, including PostgreSQL defaults when
the catalog access list is NULL. Only the exact new-role CONNECT additions are
permitted. Existing owners, grantors, grant options, schemas, Broker, Probe,
functions, and default privileges must remain unchanged.

Before role creation commits, the source checks all five object-ID mappings,
service principal types, role flags, and one existing operator ADMIN membership
per mapped role. It captures each membership's grantor OID from the catalog and
requires that exact OID to remain unchanged through the role setup.
All five mappings must use the reviewed tenant.
The administrator and MFA-required integer flags must each equal zero.
Missing flags and any nonzero integer fail the source checks.
The operator membership has ADMIN but neither INHERIT nor SET permission.
Function checks require the operator owner and the exact effective EXECUTE grants.
Only the existing casting authority function can receive runtime EXECUTE.

The role changes set `NOINHERIT` and disable membership `INHERIT` and `SET`.
They do not repeat `ADMIN TRUE`: PostgreSQL 16 rejects granting ADMIN back to
the grantor that originally granted it. If that grantor is not the operator,
the source removes only the temporary non-ADMIN membership it creates under
the operator's own grantor identity. It never impersonates the original grantor.
Final readback must show exactly one membership with the original grantor OID,
ADMIN true, and INHERIT and SET false; otherwise the role transaction rolls back.
The source does not rewrite SUPERUSER,
CREATEDB, CREATEROLE, REPLICATION, or BYPASSRLS, because PostgreSQL 16 requires
matching privileges even to set those flags false. Their false state is verified
by readback before COMMIT, and any unexpected true flag rejects the transaction.
The receipt records fixed stage names (`role_creation`, `role_flag_change`,
`role_membership_change`, `role_membership_cleanup` when needed, `role_readback`,
`role_commit`) before each step,
alongside the SQLSTATE of a failure and never raw errors or payloads.

Pure catalog tests compare the registered resources, function signatures, and
guard definitions. They also check partial-stage reporting and failure-receipt
errors. A separate disposable Testcontainers PostgreSQL test runs the exact
preflight and protected-boundary SQL used by the initializer against
Broker-shaped trigger functions and rejected privilege cases. It checks that
the safe functions' ACLs stay unchanged, restricted runtime calls and trigger
creation fail, and a classification change invalidates the protected boundary.
The same fixture runs the complete production post-create sequence as a
non-superuser CREATEROLE operator. It preserves the real membership grantor OID,
checks the exact single-row ADMIN/INHERIT/SET state after the membership GRANT
and cleanup, and rejects each unsafe reserved flag before commit.
These tests do not execute the initializer, connect to Azure, or prove live
database state. The catalog test requires a Docker-compatible container engine.
Do not retry or reset partially committed database state.
Any database execution and reconciliation require separate approval.

Run the source-only checks without starting a database:

```powershell
dotnet test tests\Agentweaver.FoundationProbe.Tests --filter FullyQualifiedName~P1PostgresInitializerTests
node --test scripts\azure\tests\p1-postgres-plan.test.mjs
```

Run the production catalog SQL checks against a disposable PostgreSQL container:

```powershell
dotnet test tests\Agentweaver.FoundationProbe.Tests --filter FullyQualifiedName~P1PostgresInitializerPreflightPostgresTests
```

## System pool autoscaling

The full-foundation template enables autoscaling on the `system` pool with
explicit `nodePoolMinCount=2` and `nodePoolMaxCount=3` parameters. The VM size
is `nodePoolVmSize` (default `Standard_D2s_v5`); the initial foundation starts
with two nodes.

The AKS-only path validates the same bounds against the approved full-foundation
parameters, but it does not read, configure, or change the pool. It does not
submit a node count to what-if or deployment. Its receipt reports no submitted
count and does not prove scale-up or regional capacity.
The two-node baseline remains unchanged. Three nodes can increase node compute
cost by 50%, plus per-node service charges. Quota headroom does not prove regional capacity.

## Kata node pool

Both templates create or update a `kata` user node pool for sandbox pods:
Azure Linux, `workloadRuntime: KataVmIsolation`, `kataVmSize` (default
`Standard_D4s_v5`), autoscale 1-2 nodes, and SSH disabled. The AKS-only
parameter file must repeat the `kataVmSize` of the full-foundation file of the
same target, or both must omit it. The deployment does not submit a node count for
this pool. For the cost and recovery from a conflicting pool, see
[Kata node pool](../../infra/bicep/README.md#kata-node-pool).

## Azure Monitor add-on

Every `deploy.mjs --execute` run enables the AKS Azure Monitor add-on with the
`<prefix>-law` workspace, or adopts it when it is already enabled. There is no
opt-out. The receipt contains `azureMonitorAddon` with `action` set to
`enabled` or `adopted`. `npm run deploy:kustomize` stops before any write when
DaemonSet `ama-logs` in `kube-system` is not ready. A cluster in a canary
region with a workspace in a production region cannot use the add-on: the
installer skips it with a warning and `action` set to `unsupported-region`,
and `deploy:kustomize` accepts the missing agent only when every node is in a
canary region. An unready `ama-logs` pod is accepted, with a warning, on Kata
sandbox nodes when audit is off. When audit is enabled, a missing agent or an
unready sandbox pod stops the deployment before any Kubernetes write. For the
steps, failures, permissions, cost, the canary
limit, and the sandbox node limit, see
[Azure Monitor add-on](../../infra/bicep/README.md#azure-monitor-add-on).

## ACNS security source setting

AKS opts into Advanced Container Networking Services (ACNS) with security
enabled. Observability and the AgentHost egress audit mode default to enabled
with `allowed`. Security-only ACNS supports fully qualified domain
name (FQDN) egress filtering. Runtime Kubernetes must be version 1.29 or later.
The template leaves `kubernetesVersion` empty so AKS selects its currently
supported default rather than pinning an older version.

ACNS has per-node/hour charges with a cluster-wide effect; security-only is not
documented as free. Flow-log collection requires Cilium and AKS Kubernetes
1.36 or later for the `ContainerNetworkLog` API. The source setting does not
apply to a cluster or prove FQDN enforcement. Applying it requires separate explicit
approval of the exact target and cost, a current regional quote, and a guarded,
reviewed update. No Azure operation is part of source validation.

`--agenthost-egress-audit` accepts `off`, `allowed`, or `denied`; the default
is `allowed` for normal installs. Narrow identity-only stages default to
`off`. The installer checks the add-on workspace and region pair before
infrastructure writes. It enables ACNS flow-log forwarding only for the
`<prefix>-law` workspace. The Environment identity receives `Log Analytics
Reader` at that workspace scope. The Kustomize deploy command owns the
`ContainerNetworkLog` collector and the denied-flow smoke probe; see
[AgentHost egress audit](../../deploy/k8s/README.md#agenthost-egress-audit).
Pass the same option to `plan.mjs`. Infrastructure-only plans include the
Bicep parameter. AKS-only plans show the selected mode and the later `az aks
update` command in `postDeploymentChanges`.
`azure:deploy-from-commit` accepts the same option and passes it to the
Kustomize helper from the selected commit. Its default is `allowed`; the narrow
`--projects-config-only` stage defaults to `off`. For an enabled mode, pass
`--log-analytics-workspace-id` with the `monitorWorkspaceId` customer ID from
the guarded foundation deployment receipt. Enabled modes require audit support
in that source commit.
The `source.labels` aggregation field is cluster-wide and increases log
cardinality and cost. Log Analytics also charges for ingested flow-log volume.

## Application Routing source setting

AKS uses `Microsoft.ContainerService/managedClusters@2026-07-02-preview` for
its managed default domain. This API version is in preview.

The full-foundation template applies `appRoutingDnsZoneResourceIds` when it
creates AKS. The existing-cluster AKS-only template does not accept DNS-zone
inputs or PUT the managed-cluster resource. It reads the current
`defaultDomain.enabled` and `defaultDomain.domainName` values so a refresh of
workload-identity federation cannot remove AKS-generated routing state. When
custom DNS means AKS omits `defaultDomain`, the output uses `false` and `null`.

When `appRoutingDnsZoneResourceIds` is empty, the full-foundation template
requests the managed default domain. AKS returns its assigned `domainName`.
The template reads this value from the AKS output. It does not construct a hostname. The preview
describes an autogenerated domain with a signed TLS certificate. Offline
validation does not prove feature registration, regional support, or HTTPS
serving. Bicep reports BCP081 because its installed schema has no type metadata
for this preview API. The command still compiles the template.

When the array contains IDs, the full-foundation template requests custom DNS zones and turns
off the managed default domain. Use one to five existing public or private
application DNS zone IDs from the exact authorized subscription. Put all public
zones in one resource group. Put all private zones in one resource group. The
two resource groups can differ. The source guard validates the zone IDs. It
rejects malformed, duplicate, PrivateLink, cross-subscription, and ungrouped
zone IDs. The deployment passes the reviewed IDs to AKS; target preflight does
not read or inventory the referenced zones.

The AKS-generated Application Routing identity receives DNS Zone Contributor
on each public zone or Private DNS Zone Contributor on each private zone.
These role assignments use the exact zone scope and the identity object ID.
The existing vault grants Key Vault Certificate User to that same identity.
The Bicep template defines no DNS record or certificate resource.

The template configures the managed Gateway API installation with
`installation: 'Standard'` and the Application Routing Istio implementation
with `mode: 'Enabled'`. The Gateway class is `approuting-istio`.
The template keeps the default nginx controller type at `None`.
It contains no nginx controller, IngressClass, or Ingress resource.
It does not remove an existing controller.

The separate candidate manifests under `deploy/k8s/routing/identity-broker`
define a managed certificate, HTTPS Gateway, HTTPRoutes, and BackendTLSPolicies.
They are not part of ordinary namespace bootstrap.
The managed certificate supplies a wildcard domain through its status.
The canonical Broker route uses `agentweaver` as its single-label prefix, not
the zone root. One wildcard `https` listener serves the Broker, Portal, and
exact-host `auth` and `api` HTTPRoutes with the same managed TLS Secret. The
`auth` route targets the existing Broker Service; the `api` route targets the
existing Gateway Service. The Copilot BFF route remains on the Portal host so
its browser flow stays same-origin. The aliases do not change the canonical
Broker issuer, callback, audience, scopes, or authorization. HTTP/2
coalescing uses this shared listener, while exact route hostnames preserve
host boundaries and unknown hostnames have no route.

The Gateway requires a namespace policy compatible with its managed pods.
AKS currently rejects a Gateway customization that sets a pod or container
security context. Its published
[customization allow list](https://learn.microsoft.com/azure/aks/istio-gateway-api#deployment-customization-allow-list-fields)
does not include these fields.
A managed pod without an explicit seccomp profile cannot satisfy the
namespace's `restricted` policy.
This incompatibility blocks routing acceptance.
The source does not authorize a policy downgrade or a change to managed
Deployments. A different namespace requires separate approval and scoped
route attachment, certificate references, and network rules.

The installer has a separate default-off `--bootstrap-identity-routing` option.
It requires explicit `--identity-gateway-namespace agentweaver-gateway`,
`--identity-gateway-security-policy <approved-policy>`, and
`--identity-upstream-client-id <public-client-guid>` inputs.
The policy must be `restricted` or `baseline`. Neither value is a default.
These flags do not constitute approval.
An existing namespace must have matching ownership and policy labels.
The installer refuses to change its policy.
The namespace retains restricted enforcement, audit, and warning labels.

For a fresh product install, run the certificate-only stage before the
manual v1 Kustomize deployment workflow. It creates the approved Gateway
namespace when needed, applies the native managed certificates in both
namespaces, waits for them to become Available, and returns their managed
hostnames. It does not require or read the MCP Service and does not apply a
Gateway, route, policy, or Cilium ingress rule.

```powershell
node scripts\azure\deploy.mjs `
  --resource-group agentweaver `
  --template infra\bicep\aks-redeploy.bicep `
  --parameters infra\bicep\parameters\<approved-aks-only-parameters>.json `
  --subscription <subscription-id> `
  --allowed-subscription <subscription-id> `
  --tenant <tenant-id> `
  --allowed-tenant <tenant-id> `
  --identity-gateway-namespace agentweaver-gateway `
  --identity-gateway-security-policy <approved-policy> `
  --identity-upstream-client-id <public-client-guid> `
  --bootstrap-identity-routing `
  --identity-routing-certificates-only `
  --execute
```

This command uses the guarded AKS-only deployment path and requires the same
source, target, and permission checks as other Azure writes. The certificate
stage is a separate, default-off option. It requires
`--bootstrap-identity-routing` and cannot be combined with Broker readiness
verification. Explicit callback registration can be combined with this stage
when the exact route-derived URI is confirmed.

#### Bootstrap the first-install Broker ConfigMap

After both certificates are Available, and before Kustomize deployment, run
the separate default-off ConfigMap-only stage. It requires the same reviewed
AKS-only source and target inputs. It does not need Gateway placement or a
Broker image:

```powershell
node scripts\azure\deploy.mjs `
  --resource-group <approved-resource-group> `
  --template infra\bicep\aks-redeploy.bicep `
  --parameters infra\bicep\parameters\<approved-aks-only-parameters>.json `
  --subscription <subscription-id> `
  --allowed-subscription <subscription-id> `
  --tenant <tenant-id> `
  --allowed-tenant <tenant-id> `
  --identity-upstream-client-id <public-client-guid> `
  --bootstrap-identity-broker-config-only `
  --execute
```

The stage checks the selected target, Broker identity and federation, both
managed certificates, the existing Entra application, and its exact
certificate-derived callback. It renders the tracked Kustomize source with
the selected target values. The rendered map must match the target, identity,
issuer, Portal host, and callback. If the source or a live map differs, the
stage stops without replacing it.

The stage checks create permission before its only write. It creates only the
immutable `identity-broker-runtime-config-v4` ConfigMap, then reads it back.
An exact existing map is a no-op. If a create result is uncertain, check the
map again before you retry; the stage never patches, deletes, or replaces it.
It does not create routes, Services, policies, ServiceAccounts, Deployments,
SQL resources, or Entra settings. Without `--execute`, it prints a plan and
makes no Azure or Kubernetes calls.

Run the ordinary Kustomize workload deployment after this stage. After the
release bootstrap creates the product Services, run the certificate command
again without `--identity-routing-certificates-only`. The full phase first
verifies that the MCP Service is the exact private HTTPS backend,
then applies the Gateway, Broker/auth alias, Web, Gateway API/API alias,
same-origin Copilot BFF, and MCP HTTPRoutes, corresponding BackendTLSPolicies,
and narrow Cilium ingress policies. The single wildcard `https` listener
sends `/` to Web,
`/api/v1`, exact `/openapi/v1.json`, and the Copilot BFF path to Gateway, and
exact `/mcp` plus `/.well-known/oauth-protected-resource/mcp` to MCP over
HTTPS. The exact-host `auth` and `api` routes attach to `https` and route to
the existing Broker and Gateway Services, respectively.
The full phase rejects a missing or changed MCP Service before its first
routing write.
Gateway and MCP backend TLS use operator-owned
`gateway-tls` and `mcp-tls` Secrets, validated against the public `ca.crt` in
the existing `service-backend-ca` ConfigMap. Their leaf certificates must
match the exact in-cluster service DNS names. The installer reads back the
native routes and BackendTLSPolicies; it does not create or rotate these
service certificates. It adds no mesh addon, Istio API resource, injection label,
custom DNS zone, role assignment, application registration, or signing key.
It waits for the Gateway and route conditions with bounded commands.
The installer reads the public issuer from the admitted route hostname.
Current-generation conditions and exact certificate, listener, parent,
controller, backend, and namespace references must match.

Do not run `--bootstrap-identity-broker-runtime` after Kustomize deployment as
part of this first-install sequence. Kustomize intentionally removes four
entries from the Broker egress policy. The standalone runtime bootstrap checks
the untrimmed source policy hash and rejects that rendered policy. Keep both
checks unchanged; Kustomize already creates the Broker workload resources.

### Identity-routing-only mode for an existing platform

When the platform is already provisioned, use `--identity-routing-only` to
update the managed routes without running an ARM deployment:

```powershell
node scripts\azure\deploy.mjs `
  --resource-group agentweaver `
  --template infra\bicep\aks-redeploy.bicep `
  --parameters infra\bicep\parameters\<approved-aks-only-parameters>.json `
  --subscription <subscription-id> `
  --allowed-subscription <subscription-id> `
  --tenant <tenant-id> `
  --allowed-tenant <tenant-id> `
  --identity-gateway-namespace agentweaver-gateway `
  --identity-gateway-security-policy <approved-policy> `
  --identity-upstream-client-id <public-client-guid> `
  --identity-routing-only `
  --execute
```

The mode still requires a clean checkout at the exact fetched `origin/v1` tip,
the reviewed AKS-only inputs, matching target ownership tags, the enabled
subscription/tenant, and the same explicit namespace policy, managed TLS,
route ownership, and current-generation checks. Without `--execute` it prints
an offline routing summary. With `--execute` it performs Azure read preflight
and Kubernetes routing writes, but skips ARM what-if/create entirely, so it
cannot refresh the nested workload-identity FICs. Existing objects are
updated only with UID/resourceVersion preconditions; absent objects use
create-only writes, so a concurrent change fails closed. If only the status of
an existing object changes after the inventory read (for example, when the
Gateway controller updates HTTPRoute status), the installer reads the object
again. It retries with the new resourceVersion, for a maximum of 3 attempts,
only when the UID, generation, spec, and owned labels did not change. It does not register
an Entra callback or change runtime URLs or the canonical issuer. Route
execution and namespace-policy approval remain separately authorized actions.

Before identity routing, Broker runtime setup, or the ConfigMap-only stage,
the installer checks the enabled Azure account, exact AKS cluster, managed
Application Routing domain, and existing Entra application. It derives
`https://agentweaver.<managed-domain>/signin-oidc` from the AKS domain before
an infrastructure or ConfigMap write. This callback preflight can run before
the first certificate or route exists. The ConfigMap-only stage requires both
managed certificates to be Available before it writes the map. Create the
platform and its managed domain first; the installer does not infer a callback
for a missing cluster or custom domain.

The existing application must have the exact client ID in the selected tenant,
`AzureADMyOrg` single-tenant mode, public-client flow enabled, and the exact
route-derived callback in `publicClient.redirectUris`. The Broker requests only
the OpenID Connect scopes `openid`, `profile`, and `email`. It does not need an
Agentweaver API permission or consent grant. The tooling never creates an app
registration. A read-only plan makes no Azure or application changes. On
execution, preflight reports missing settings and stops before infrastructure
changes.

After separate approval, use `--register-identity-broker-callback` with
`--confirm-identity-broker-callback <exact-route-callback-uri>` and
`--execute`. The confirmation must match the URI derived from AKS. This explicit
option can be used with the certificate-only first-install stage or full routing.
The installer rechecks the selected tenant, subscription, client ID, and
application object ID at the write boundary. Its PATCH changes only
`signInAudience`, `isFallbackPublicClient`, and `publicClient.redirectUris`.
It appends the callback without removing existing public redirects and leaves
Web and SPA redirects, roles, scopes, API permissions, and consent grants
unchanged. It reads the application again to verify the settings. Native
permission errors remain explicit and redacted.
It never grants permissions, creates an application, or creates a client secret.

A routing receipt sets `routingConfigured: true` and `runtimeVerified: false`.
It is not runtime acceptance.
After the Broker starts with the approved issuer and required runtime inputs,
`--verify-identity-broker-readiness` checks `/health/live` and `/health/ready`
on the canonical Broker and `auth` alias, plus unauthenticated
`/openapi/v1.json` on the `api` alias. Each request uses ordinary DNS, trusted
HTTPS, and the Gateway's observed IP. It then opens HTTP/2 sessions to the
each observed Gateway IP using these SNI/authority/path pairs: Broker/Portal
`/`, Portal/Broker `/health/live`, Portal/auth
`/.well-known/openid-configuration`, Portal/api `/openapi/v1.json`, and
auth/Portal `/`. Each response must negotiate ALPN `h2` and return numeric
HTTP status `200`. These probes verify routing when a browser coalesces
certificate-covered hosts. No insecure TLS, DNS override, or redirect
following is permitted.
Failure prevents a successful installer receipt.
The routing option does not create the Broker's runtime ConfigMap, signing
Secret, key-ring PVC, OAuth registrations, or runtime Deployment.
The ConfigMap-only stage above creates only the immutable runtime ConfigMap.
Its receipt supplies `runtimeConfigInputs.IdentityBroker__Issuer` and
`runtimeConfigInputs.IdentityBroker__ExternalProvider__ClientId` for the approved
runtime ConfigMap. These inputs do not include a client secret.
The receipt explicitly reports `runtimeConfigMutationExecuted: false`.

### Initial Broker state and acceptance configuration

The separate `--bootstrap-identity-broker-state` option creates initial
`identity-broker-signing` material and the retained `identity-broker-key-ring`
PVC only when absent. It requires the .NET 10 SDK on the installer host.
The installer generates an RSA-3072 application certificate and a random PFX
password. This certificate signs tokens and protects the durable key ring.
It is not the public HTTPS certificate.
Private material passes from process memory to Kubernetes stdin.
It never appears in arguments, files, logs, or receipts.

Existing signing material and storage remain unchanged.
An incomplete Secret blocks installation without replacement.
A PVC without its original signing Secret requires recovery of that Secret.
The PVC remains application state, not a disposable acceptance fixture.
An existing compatible Secret with no PVC permits creation of the missing PVC.
This operation never rotates credentials or deletes state.

The default-off `--align-existing-identity-broker-hostname` option changes only
hostname fields on the existing owned Gateway, HTTPRoute, and BackendTLSPolicy.
The hostname comes from the available native DefaultDomainCertificate.
UID and resource-version tests prevent overwriting a concurrent change.
Certificate references, namespaces, route attachment, backend ports, policies,
and permissions remain unchanged.
An unprogrammed Gateway remains `routingBlocked: true`.
This option does not authorize a namespace-policy change.

The separate `--bootstrap-identity-broker-runtime` option requires these
explicit inputs:

| Input | Purpose |
| --- | --- |
| `--identity-upstream-client-id` | Existing public Entra application with the exact native callback already registered. |
| `--identity-broker-image` | Approved immutable Broker image in GHCR. |
| `--identity-acceptance-run-id` | UUID that names the run-owned public client. |
| `--identity-acceptance-redirect-uri` | Explicit `http://127.0.0.1:<port>/callback` or IPv6 loopback callback. |

The installer derives the runtime identity and federation from native Azure
resources. It creates an immutable nonsecret ConfigMap for the explicit public
acceptance client. Its scopes match the admitted Broker test contract.
It creates missing ServiceAccount, Service, egress policy, and Deployment
objects from existing source manifests. Existing objects must match the
source configuration and remain unchanged.
It creates no Entra application, client secret, or permission grant.

Before runtime installation, this option invokes the guarded Identity PostgreSQL
bootstrap with the exact native runtime and migration principals.
After migration, the bootstrap applies the existing canonical grants to nine
explicit tables and grants SELECT-only access to the migration history.
It rejects missing tables, a different table owner, or unexpected privileges.
Without migration history, it reports pending grants and does not apply them.
Read-only bootstrap verification never applies grants.
The Broker container build copies only the canonical runtime-grants SQL file
into the build stage for this embedded resource.
The runtime phase invokes the bootstrap again even when initial PostgreSQL
setup already produced a receipt.
It never substitutes an earlier pending-grants receipt for the runtime check.

Deployment comparison ignores the deprecated Pod `serviceAccount` alias only
when it equals the explicit, nonempty `serviceAccountName`.
A different alias or a missing explicit name remains a configuration mismatch.

The runtime issuer comes from the independently observed owned route spec.
This is intended configuration even when the Gateway is not programmed.
The receipt reports `configurationOnly: true` and `runtimeVerified: false`.
Public DNS, trusted TLS, health, and user authorization require separate
actual observations. The existing public readiness checks remain unchanged.

### Foundation Probe installation inputs

Directory application reads use `az ad app show --id <exact-client-id>`.
This command does not accept `--subscription`.
Routing verifies the selected native account and tenant before this read.
ARM and Kubernetes operations retain their explicit target bindings.

The default-off `--bootstrap-foundation-probe-inputs` option verifies the
existing Probe identity and exact federation record. It creates a missing
ServiceAccount from the admitted manifest.
It reads the existing Application Insights component through the Azure
management API and creates the missing `foundation-probe-monitor` Secret.
The service-owned connection string stays in process memory and Kubernetes
stdin. Receipts contain only resource metadata.
An existing different Secret or ServiceAccount blocks replacement.
The installer also admits exact Logs query DNS names in the Probe egress policy.
It reads the owned AMPLS endpoint, reciprocal NIC, API member, and private DNS record.
All must identify the same private address in the dedicated subnet.
Only that observed `/32` address receives TCP port 443 access.
Logs queries have no public-address or wildcard FQDN allowance.
The installer creates a missing policy or replaces the exact prior five-name policy.
Replacement retains its UID and uses its resource version to reject concurrent changes.
A different policy blocks replacement. The installer checks the resulting policy.
This option does not create a vault writer role, resolve a latest secret
version, bootstrap PostgreSQL, or claim that a Probe Job succeeded.

The separate default-off `--bootstrap-foundation-probe-postgres` option creates
the Probe fixture in the existing `agentweaver` database.
It verifies the exact native Probe principal before opening the existing
run-owned PostgreSQL transport.
The operator uses Entra authentication through loopback with `VerifyFull`.
The Probe runtime role has access only to its `foundation_probe` fixture.
It has no schema creation rights or access to `identity_broker`.
Principal registration and mapping verification use the `postgres` database.
Schema creation and fixture migrations use one transaction in `agentweaver`.
The two database phases are not atomic together.
After a fixture failure, a retry can reuse only the exact non-admin service
principal with the expected role attributes.
A schema without its role, a different principal, or unsafe privileges blocks
the operation.
The receipt reports fixture setup, not a successful Probe run.
Temporary transport resources are removed by exact name and ownership.

The AKS `azureKeyvaultSecretsProvider` addon is enabled. Secret rotation uses
`enableSecretRotation: 'true'` and `rotationPollInterval: '2m'`. Both values
are strings. No live addon activation, deployment, DNS record, or certificate
creation occurred.

## Future approved target

CAUTION: Do not run a plan, deployment, bootstrap, or write diagnostic without
separate explicit approval for its dedicated Azure target and effects.
Strings on the allow list and `--execute` are technical guards, not approval.

The resource group must exist with matching ownership tags after approved bootstrap.
The preflight checks the selected enabled account, tenant, dedicated resource
group ID and name, ownership tags, and configured Key Vault name. Every Azure
command explicitly binds the selected subscription. It does not enumerate
resource groups or compare existing resource properties, federated credentials,
role assignments, Private Endpoints, or Private DNS links.

The reviewed JSON parameters bind the existing PostgreSQL Entra administrator
object ID, name, and supported type (`User`, `Group`, or `ServicePrincipal`);
they do not require a new group. The example keeps `location` for VNet/AKS/
PostgreSQL and subnet-bound resources separate from required
`monitorLocation` for Log Analytics and Application Insights.
The reviewed locations may also match when the required resources are
available in that region.
The selected deployment's source SHA, Git tree, and infrastructure hash are
checked against its exact successful receipt. Older deployment-history entries
do not have to be repacked or contain retrofitted outputs.

The source must be a clean full HEAD commit equal to the locally fetched
admitted `origin/v1` tip. Unreviewed descendants fail closed.
Only the tracked `main.bicep` and `aks-redeploy.bicep` templates and their
dedicated tracked JSON parameter files under `infra/bicep/parameters` are
supported. Use `main.bicep` for a full-foundation deployment. Use the AKS-only
template to update AKS without redeploying the VNet, PostgreSQL, Key Vault,
Blob, private DNS, or Monitor resources.
The checked-in examples contain placeholders and cannot run.
The selected JSON parameters must bind prefix, tenant, owner, and cost center.
The input hash covers all tracked infrastructure files.
`sourceTree` is the 40-character Git tree SHA for the source commit.
`sourceHash` is the separate SHA-256 infrastructure input hash.
For acceptance, `--expected-sha` must identify the deployed source commit. The
deployed commit may be an ancestor of the clean verifier HEAD. It must exist in
that reviewed history, and every tracked `infra/bicep` input must match its contents;
the deployment name, tree, and input hash are then checked against that exact
source. The report keeps `candidate.verifierSha` separate from the deployed
`candidate.sourceSha`, so a docs-only verifier advance does not rewrite the
provenance of an already deployed artifact.

The guarded deployment does not grant human AKS access or accept an operator
object ID. Service-identity permissions and the existing subnet Network
Contributor assignment remain scoped to their required resources.

The AKS-only template reads the issuer URL and managed routing-domain state
from the deployed cluster without PUTting AKS. It updates the three existing
workload-identity federated credentials and preserves
their ServiceAccount subjects and `api://AzureADTokenExchange` audience. It also
creates or updates the `kata` node pool. Its
source-bound receipt covers only the federation refresh and the node pool and is not a full-foundation
receipt for the Foundation Probe acceptance collector.

After separate approval, the operator command shape is:

```powershell
node scripts\azure\deploy.mjs --resource-group agentweaver --parameters infra\bicep\parameters\approved.json --subscription <id> --allowed-subscription <id> --tenant <id> --allowed-tenant <id>
```

The default template is `infra\bicep\main.bicep` for a full-foundation
deployment. To refresh workload-identity federation in an existing foundation deployment, select the
dedicated template and parameter file explicitly:

```powershell
node scripts\azure\deploy.mjs --resource-group agentweaver --template infra\bicep\aks-redeploy.bicep --parameters infra\bicep\parameters\p0-aks-redeploy.approved.json --subscription <id> --allowed-subscription <id> --tenant <id> --allowed-tenant <id>
```

Without `--execute`, this command produces an offline infrastructure summary.
It makes no Azure call.
The existing P0 target preflight does not inspect resource inventory or guarantee that a
full-foundation deployment preserves existing resources. Select the template
that matches the intended change and review its what-if output.
For either P0 template, `plan.mjs` accepts the same selection and target
arguments for a guarded live read-only what-if. It also accepts
`--agenthost-egress-audit`, so its Bicep parameter matches deployment.
`deploy.mjs --execute` performs the guarded what-if before Incremental create.
The source guard requires a clean HEAD equal to the fetched admitted
`origin/v1` tip; deployment does not accept a caller-selected `--expected-sha`.
For the AKS-only template, the top-level what-if does not show resources inside
the nested workload-identity federation and Kata node pool deployments. The
preflight lists the three federated identity credentials and the `kata` node
pool that the nested deployments will create or update. It does not query
existing credentials or node pools to distinguish creates from updates.
Bicep source parameters and outputs bind the receipt to exact reviewed inputs.
No unsupported deployment tags occur.

For a new separate nonproduction group, use `deploy.mjs --new-foundation`.
The required empty-group checks, managed-group name, and recovery limits are
described in [Deploy Agentweaver to Azure](../../docs/guide/deploy-to-azure.md#use-a-new-separate-nonproduction-group).
`plan.mjs`, the AKS-only redeployment, and the Identity PostgreSQL, identity
routing, Broker state, and Broker runtime bootstrap options accept a
registered target from `lib/targets.mjs`. The other bootstrap and acceptance
paths remain restricted to P0. See
[Use a registered separate target](../../docs/guide/deploy-to-azure.md#use-a-registered-separate-target).

The guarded infrastructure deployment does not create Kubernetes namespaces or
grant human AKS permissions. Namespace preparation is a separate, explicitly
invoked operation and requires authorization already provided outside this
deployment flow. The infrastructure deployer never falls back to an admin
kubeconfig or applies Kubernetes manifests.

Initial Identity PostgreSQL setup has a separate default-off
`--bootstrap-identity-postgres` option. It is available after either an
approved full foundation deployment or an AKS-only redeployment to the exact
existing foundation target.
The bootstrap uses the reviewed PostgreSQL host and administrator inputs and
reads the two Identity Broker principal IDs required by database setup. It
does not re-read PostgreSQL server or Entra administrator properties. After
namespace setup, it starts a temporary TCP-only proxy pod and a loopback-only
`kubectl port-forward`. The internal proxy is part of the solution build and
publishes with locked dependency restore. Its pod runs on the pinned public
ASP.NET 10 base image, not a historical Broker product image.
The operator host runs the Broker's guarded bootstrap
command with the exact PostgreSQL FQDN, runtime and migration principal IDs,
and approved Entra administrator. The Azure CLI Entra token stays on the
operator host; Npgsql uses `VerifyFull` with the PostgreSQL FQDN as TLS target
host. The installer removes only its exact run-owned pod and ConfigMap, stops
its port-forward process, and deletes its temporary local files. It does not
create a public route, app registration, secret, or Azure role assignment.
Ordinary `--execute` does not run this initializer. A failed bootstrap or
transport cleanup is reported and is not converted into a successful receipt.

<span id="p1-postgresql-operator-initialization"></span>

### PostgreSQL operator initialization

`bootstrap-p1-postgres.mjs` initializes the `agentweaver` database on the
existing PostgreSQL server after the five service runtime identities and the
Identity Broker identities exist.
Without `--execute`, it prints the source-bound target and role plan without
calling Azure. Execution requires the exact reviewed Core merge SHA:

```powershell
node scripts\azure\bootstrap-p1-postgres.mjs `
  --core-merge-sha <reviewed-core-merge-sha>
node scripts\azure\bootstrap-p1-postgres.mjs `
  --core-merge-sha <reviewed-core-merge-sha> `
  --execute
```

The command requires a clean checkout whose `HEAD` and fetched `origin/v1`
match the reviewed source SHA. Before opening a tunnel, it checks the selected
account and dedicated resource group, validates the approved PostgreSQL Entra
administrator inputs, and reads the two Identity Broker principal IDs required
by database bootstrap. It does not re-read PostgreSQL server or administrator
metadata, or refresh the five service principal IDs in the reviewed plan from
Azure. It then runs the Identity Broker bootstrap and database initializer
through one temporary loopback-only PostgreSQL tunnel. The tunnel remains open
through both database stages, and
the owned Pod, ConfigMap, port-forward, isolated kubeconfig, proxy files, and
temporary files are removed by the operator script's cleanup path. The bootstrap
receipt remains under the source checkout's `Temp` directory for audit.

This command initializes PostgreSQL only. It does not deploy Bicep or product
workloads and creates no Azure role assignment or other Azure access grant.
It requires the operator's existing AKS access and PostgreSQL Entra
administrator authority; stop if either permission is unavailable rather than
creating a grant. The receipt records operator initialization only, not
runtime identity or deployment proof. The initializer reads back its planned
roles and grants before commit; perform a separate read-only catalog check
before treating the setup as ready.

For the plan and migration requirements used by this command, see
[PostgreSQL initialization and migration plan](#p1-postgresql-initialization-and-migration-plan).

The TCP proxy accepts `--key-vault <host>` only when the host exactly matches
the URI configured by `IdentityBroker__SecretRedemption__VaultUri`. The URI
comes from the reviewed Bicep `keyVaultName` parameter; the proxy does not
contain a compiled-in vault name. It relays TCP from port 8443 to that host on
port 443.
The loopback forward requires port 15443 and the target namespace.
The PostgreSQL argument and port 5432 remain unchanged.
The proxy receives encrypted TLS bytes, not an operator credential.
The local SDK must keep the real vault URI, SNI, and system certificate validation.
This mode does not grant access or create, read, or delete a secret.
Fixture writes and soft deletion need separate approval and owned cleanup evidence.

## Acceptance

`verify-acceptance.mjs` accepts the selected infrastructure source/target arguments,
plus `--expected-sha` and `--deployment-name`. It checks the exact source-bound
deployment, target ownership, observed AKS security settings, and exact
workload-identity federation configuration. AKS-only collection also requires
`--foundation-expected-sha` and the exact original full-foundation receipt.
The current selected AKS issuer can differ from the historical foundation issuer.
These configuration checks do not prove that a Job ran or exchanged a token.

Successful deployment outputs include `foundationProbeIdentity` and `foundationResources`.
The tooling checks their exact dedicated resource IDs, endpoints, namespace, ServiceAccount, and workspace GUID.
The named identity contains distinct `clientId` and `principalObjectId` fields.
Parallel identity arrays do not select the probe principal.
The Bicep outputs also name the separate `identityBrokerRuntimeIdentity` and
`identityBrokerMigrationIdentity`. The source guard checks their exact resource
IDs, namespace, ServiceAccount names, and distinct client/principal IDs. Only
the runtime identity receives Key Vault Secrets User on the exact vault; the
migration identity receives no Azure resource role. These outputs do not
provision PostgreSQL principals, apply schema grants, alter the strict
`foundationProbeIdentity` DTO, or prove a deployed workload.
The workspace GUID is not its ARM resource ID.

The optional Foundation Probe evidence collector can be run with the explicit
read-only collection option:

```powershell
node scripts\azure\verify-acceptance.mjs --resource-group agentweaver --parameters infra\bicep\parameters\approved.json --subscription <id> --allowed-subscription <id> --tenant <id> --allowed-tenant <id> --expected-sha <40-hex-sha> --deployment-name agentweaver-<first-12-sha> --collect-runtime-evidence --kube-context <approved-context> --image-reference <registry>/<repository>:<tag> [--image-receipt artifacts\images\foundation-probe.json]
```

The image reference is a tag, not a digest. The receipt defaults to the
source-bound image receipt downloaded from the CI artifact. The existing image
verifier pulls and inspects that registry image. It checks the local image
config digest and source labels, then derives the registry manifest digest from
Docker's repository digests. The Job's immutable image reference and the pod's
reported pulled image ID must both match that manifest digest. A local config
digest is never used as a registry manifest digest.

The collector uses only fixed read-only Kubernetes operations. It checks the
selected context's API server against the observed AKS FQDN. Then it reads the
named Job, its pod, the ServiceAccount, the immutable target ConfigMap, and the
completed pod's logs. It does not list unrelated resources, run commands in a
pod, create resources, or delete resources. The Job must have one completion,
no retries, and a 360-to-420-second deadline. The observed pod must belong to
that Job by UID, run in the exact namespace with the expected ServiceAccount,
have the Azure workload-identity projection, and terminate with exit code 0.

The immutable target ConfigMap must contain the strict runtime `ProbeTarget` for
the exact reviewed SHA, Git tree, infrastructure hash, deployment, identities,
resources, database target, and read-only Key Vault secret name/version.
The native probe receipt must preserve the exact federation issuer, subject,
and audience, plus the provider pins. It must record successful exact-version
Key Vault redemption and owned PostgreSQL effect/inbox/outbox results. It must
also record the owned Blob generation, ETag, content hash, and confirmed
conditional cleanup. The receipt cannot attest to
the pod UID, pulled image, or process exit code.

Only after the Job is independently observed complete does the consumer query
the exact workspace from the deployment output. The fixed Logs query searches
`AppDependencies` and `AppRequests`, not `AppTraces`, and matches the probe
trace/span with `probe.source_sha`, `probe.source_tree`, and the 32-character
nonce. A fresh matching row is required; exporter flush alone is not proof of
stored telemetry. The Probe host uses `AlwaysOnSampler` for its acceptance span.
An unrecorded span fails with `telemetry_activity_not_recorded` before fixture
operations. This setting does not change sampling in other Azure Monitor hosts.
Caller-supplied digests, booleans, trace IDs, and secret
versions do not satisfy the gate. Failed terminal pods retain only probe failure
codes and types on the allow list; raw logs and credential-shaped diagnostics are
not copied into the report.

This optional collector reports configuration and probe evidence separately.
The report passes only when every required check passes; otherwise the command
exits 1. This source-only consumer was validated with fake transports and local
fixtures. It does not perform live Azure, Kubernetes, or registry reads during
source validation, and it does not deploy, publish, or complete the foundation
release checklist. It is supplemental, not the required foundation smoke test.
The required practical checks are documented in [Azure acceptance](../../docs/guide/azure-acceptance.md).
The observed ACNS/Cilium settings are configuration evidence only; the consumer
does not claim that a Cilium policy is effectively enforced.

## Authentication prerequisites

AKS exposes a public API endpoint and uses managed Entra authentication and
Azure RBAC, with local accounts disabled. A public FQDN on a private API does
not satisfy this configuration. Provision operator connectivity and Kubernetes
API permissions outside the tooling. Cluster-dependent scripts check the
required permissions before they write resources and fail with an actionable
message when access is missing. Neither Bicep nor the scripts create, require,
or verify a human AKS Cluster Admin assignment; the tooling never grants a
person AKS Cluster Admin.

The probe identity has Log Analytics Reader on the exact workspace.
It has Monitoring Metrics Publisher on the exact Application Insights resource.
These roles support Logs queries and authenticated exporter ingestion.
They do not prove token exchange, private connectivity, role propagation, or complete probe permissions.
No role assignment occurred during offline validation.

Key Vault Secrets User remains read-only.
The probe requires a separately approved fixture with an exact secret name and version.
Probe secret creation, deletion, and purge are not permitted by this contract.
Purge protection remains enabled.
The executable runtime probe must use this read-only fixture before cloud acceptance.

The exported Blob diagnostic is operator-only and requires separate write approval.
It creates a local fixture under `artifacts\azure`, uses a generated owned blob,
and removes only that observed generation with its exact ETag in `finally`.
Primary and cleanup failures both remain visible.
The CLI does not enable this diagnostic.
