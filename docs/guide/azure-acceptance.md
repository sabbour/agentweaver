# Validate the Azure environment

Use this article to distinguish local source checks from checks against an
approved Azure deployment. Bicep compilation and Kubernetes rendering validate
the checked-in configuration; neither proves that Azure resources or services
are deployed. Deployment and smoke acceptance are separate, approved operations.

## Prerequisites

Before you run a live check, obtain approval for the target subscription,
tenant, source revision, and any resource changes. Install Azure CLI, Bicep,
`kubectl`, and Node.js 24. Use the guarded
exact-source procedure in the
[Azure operator guide](https://github.com/sabbour/agentweaver/blob/v1/scripts/azure/README.md);
do not replace its receipt and target checks with an ad hoc deployment command.
The separately approved
[session-material container repair](https://github.com/sabbour/agentweaver/blob/v1/scripts/azure/README.md#session-material-container-repair)
is limited to that container and its Events identity grant; it does not replace
the guarded foundation workflow or establish acceptance evidence.

The examples in this article use the requested environment identifiers.
`agentweaver-aks` is the Azure Kubernetes Service (AKS) cluster name:

| Resource | Example identifier |
| --- | --- |
| Resource group | `agentweaver` |
| AKS cluster | `agentweaver-aks` |
| Product namespace | `agentweaver` |
| Gateway namespace | `agentweaver-gateway` |
| Knowledge Memory resource ID | `agentweaver.knowledge` |
| Public portal host | `portal.<managed-domain>` |

These names identify the intended target for the examples. Confirm the
subscription and source-bound deployment receipt before using them.

## Run the offline source checks

Run these commands from the repository root:

1. Test the Azure deployment tooling:

   ```powershell
   npm run test:azure
   ```

2. Compile the Bicep entry point:

   ```powershell
   az bicep build --file infra\bicep\main.bicep --stdout
   ```

3. Render the product and acceptance Kubernetes configurations:

   ```powershell
   kubectl kustomize deploy\k8s\base
   kubectl kustomize deploy\k8s\migrations\identity-broker
   kubectl kustomize deploy\k8s\migrations\p1-postgres
   kubectl kustomize deploy\k8s\acceptance\foundation-probe
   ```

The commands must complete without validation errors. They do not contact
Azure, apply SQL, create identities, execute an operator bootstrap, or prove a
running service. Confirm the migration egress policy renders the approved
PostgreSQL FQDN and TCP 5432 rule without a `CHANGEME` host.

The PostgreSQL migration overlay contains the Orchestrator and Events & Sessions Jobs.
The Events & Sessions Job repeats its runtime Sessions and Messaging settings
because the host validates them before it enters `--migrate`.

The Identity runtime-table compatibility tests use disposable PostgreSQL
principals. They check the source-defined grants for compare-and-swap updates
and append-only audit writes. They do not create Azure identities or apply
those grants to a deployed database. Passing these tests is not Foundation
Probe evidence or live SDK accounting acceptance.

## Deploy or update the approved target

Use the guarded exact-source command from the operator guide. The installer
binds the approved subscription, tenant, resource group, source SHA, source
tree, and input hash. The AKS API must be public:
`apiServerAccessProfile.enablePrivateCluster` must be `false`. A public DNS
name does not make a private AKS API public.
For a first install, follow the
[Broker ConfigMap order](./deploy-to-azure.md#first-install-broker-configmap-order) before
running Kustomize.

For an existing environment, use the guarded AKS-only path to refresh the three
existing workload-identity federation records. It reads the cluster issuer and
managed routing-domain state but does not PUT AKS or change its configuration.
It also does not redeploy PostgreSQL, Key Vault, Blob Storage, the VNet, private
DNS, or Monitor. Supply the approved infrastructure inputs only; the deployment
does not take an operator object ID for Kubernetes access.

The tooling never creates, requires, or verifies a human Azure Kubernetes
Service RBAC Cluster Admin assignment. Provision cluster connectivity and
Kubernetes API permissions outside the tooling. The cluster-dependent bootstrap
steps check the access they need and stop before writing resources when it is
missing. An AKS-only receipt is scoped to the federation refresh; it does not replace the
verified full-foundation resource receipt required for Foundation Probe
acceptance. The Probe image and infrastructure deployment have separate source
receipts.

The full-foundation template configures the system node pool to scale
automatically between two and three nodes of `nodePoolVmSize` (default
`Standard_D2s_v5`), starting with two.
The AKS-only installer validates these bounds against the approved foundation
parameters but does not read or configure the pool. Its receipt has no submitted
node count and does not prove that the pool scaled. Available vCPU quota also
does not prove that the region has VM capacity.

The AKS API uses managed Microsoft Entra ID authentication and Azure RBAC,
with local accounts disabled. The deployment keeps PostgreSQL, Key Vault,
Blob Storage, VNet/private endpoints, and Monitor in their approved target
and region. Normal new-cluster and existing-AKS installs default AgentHost
egress audit to `allowed`. They enable Azure Monitor forwarding, configure
ACNS `ContainerNetworkLogs` forwarding to the install workspace, and reconcile
the single Agentweaver-owned collector during the workload deployment.
These checked-in settings are configuration evidence, not evidence that an
operator applied them to a live cluster.

The foundation creates the private `platform-artifacts` and `session-material`
Blob containers. The Foundation Probe keeps its account-scoped Blob data role;
Events & Sessions receives Storage Blob Data Contributor on
`session-material` only. These definitions do not confirm live resource or
role-assignment state.

## Check the deployed environment

Run live checks only after confirming the current Azure subscription and
Kubernetes context:

1. Confirm the Azure subscription and cluster context. Read the actual AKS
   properties and verify that the API is public, managed Entra and Azure RBAC
   are enabled, and local accounts are disabled.

   ```powershell
   az account show --query "{subscription:name, tenant:tenantId}" --output table
   kubectl config current-context
   az aks show --resource-group agentweaver --name agentweaver-aks
   ```

   Expected result: the active subscription and Kubernetes context identify
   the approved target. The AKS properties show a public API, managed Entra
   authentication, Azure RBAC, and disabled local accounts.
2. Check workload rollout and health in both namespaces:

   ```powershell
   kubectl get deployments,services,pods -n agentweaver
   kubectl get deployments,services,pods -n agentweaver-gateway
   ```

   Confirm that the expected workloads are ready and that their image
   references match the approved deployment receipt. These observations
   confirm only the resources you queried.
   For public routing, verify that the managed Gateway has one programmed
   wildcard-domain HTTPS listener and that the Broker, Web, and Gateway API
   HTTPRoutes retain their exact hostnames, paths, and backends on it. The
   checked-in release/Kustomize composition also includes MCP compatibility
   resources, but their presence does not make MCP a supported product or
   acceptance surface. Outbound remote MCP connections are separate. A Portal
   root response alone does not prove that the Broker authorization route
   works.
3. Exercise one authorized Identity secret-redemption request and one denied
   request. Confirm that the authorized request follows the owner's success
   contract and the denied request is rejected. Do not log credentials or
   returned secret values.
4. Use a small generated fixture to test an exact-version Key Vault read, a
   Blob Storage round trip, and PostgreSQL behavior. Confirm that cleanup
   removes only data created by that fixture, and compare each response with
   the fixture's expected value.
5. Confirm the relevant telemetry when the deployed service integration
   requires it.

For live AgentHost egress acceptance, verify the settings as a separate
deployment evidence record. Confirm the Azure Monitor add-on, ACNS forwarding,
the Log Analytics workspace, `ama-logs` readiness on each sandbox node, and the
owned `ContainerNetworkLog`. Then use an approved non-production target to
generate distinct flows in two runs. Confirm that Web and
`agentweaver run egress` return only the caller's own run and that an
unauthorized caller gets no records. Inject a failed flow write and confirm
that retry starts from the saved source cursor, retains the flow once, and
creates no duplicate.

The live journey cannot run yet because no
`ContainerNetworkLogs`-to-Environment ingestion worker or durable source
cursor is implemented. The existing PostgreSQL tests prove owner mapping,
stored-run isolation, stable flow identity, and retry after an injected store
failure. They do not prove live collection or cursor recovery.

Record concise, sanitized results and the observed source and image versions.
Preserve the external data services and all resources outside the approved
fixture. Mark checks that you did not run as not run; do not infer a pass from
source tests or rendered manifests.

## Collect optional Foundation Probe evidence

The `foundation-probe` Job and
`verify-acceptance.mjs --collect-runtime-evidence` command provide supplemental
evidence. The verifier observes the Job, pod, image, workload identity,
native deployment receipt, and correlated Azure Monitor records. It does not
perform the Identity Broker grant-redemption smoke check and is not a separate
shipping gate.

The verifier compares the Probe image with its exact build source. It also
compares each native deployment receipt with its source, input hash, resource
IDs, and deployment scope. An AKS-only receipt cannot stand in for the
full-foundation receipt, and neither image evidence nor infrastructure
evidence replaces the other. The existing P0 deployment preflight does not enumerate Azure resources or verify their
post-deployment properties.

See [Test Agentweaver](./testing) for the limits of source and integration
tests.

## Workspace repository-read check

The Workspace repository-read case is `scripts/acceptance/api/workspace-repository-read.mjs`. It uses the `agentweaver workspace refs`, `tree`, and `file` commands, and each command opens a browser approval. For its input and results, see [Run the Workspace repository-read case](./api-acceptance-migration.md#run-the-workspace-repository-read-case). Do not report this Workspace check as accepted until a live run with approved input passes.

The read-only Gateway case does not select a Workspace repository or read repository files. Do not use internal CLI types, extract a selection code, or bypass sensitive-header guards.


## Expected result

You have recorded each check as passed, failed, or not run against the
approved source and deployment receipt. Source checks and Foundation Probe
evidence remain distinct from live user-workflow acceptance.
