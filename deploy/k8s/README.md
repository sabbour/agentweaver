# Deploy Agentweaver to Kubernetes

This directory contains the v1 Kustomize source for the Agentweaver workloads.
The root overlay defines nine service Deployments and Services, ServiceAccounts,
runtime ConfigMaps, the Projects & Config provider catalog, namespace controls,
network policies, and the Portal Web HTTPRoute. It references a separately
managed Gateway, listener, certificate, and public DNS.

The root pins ten product images, including the optional AgentHost runtime
profile. The profile includes its configure endpoint and keeps the existing
pending-turn limit of four. Environment supplies the matching AgentHost image
tuple and bootstrap settings. The operator must provide `agenthost-tls` and the
other required Secrets. The deployment helper checks their names and types but
does not create them or inspect certificate data. AgentHost runs only in selected Sandboxes, not as a
shared Deployment. The Broker migration Job and acceptance Foundation Probe
are separate overlays.

For versioning and image builds, see the [release guide](../../releases/README.md).
For the Azure prerequisites and installation order, see
[Deploy Agentweaver to Azure](../../docs/guide/deploy-to-azure.md). Use the
[runtime configuration reference](../../docs/reference/runtime-configuration.md)
for ConfigMap keys, defaults, and value sources.

## Before applying

Select the approved cluster context and complete the environment-specific
prerequisites:

1. Select the published image tags or digests in an operator-supplied JSON manifest. GHCR is the default registry.
2. Complete the workload runtime ConfigMaps and Projects & Config provider
   catalog. Follow the runtime configuration reference; do not put credentials
   or private keys in ConfigMaps.
3. Create the operator-owned Secrets and backend CA ConfigMap referenced by
   the workloads. Provide `identity-broker-internal-tls` as a
   `kubernetes.io/tls` Secret. Its certificate must match
   `identity-broker.agentweaver.svc.cluster.local` and chain to
   `service-backend-ca`. Keep it separate from `identity-broker-tls`, which
   AKS creates for the public Gateway from a managed
   `DefaultDomainCertificate`. When using AgentHost, provide `agenthost-tls` as
   a `kubernetes.io/tls` Secret for the configured HTTPS endpoint. To issue an
   internal certificate, follow
   [Issue an internal service certificate](../../docs/guide/deploy-to-azure.md#issue-an-internal-service-certificate).
   The deployment helper checks every required Secret before it changes the
   cluster. It reads only the Secret names and types. Verify certificates and
   keys through the approved operator process.
4. Confirm the database and Entra workload identities are ready. The deploy
   command runs the selected service migrations before it applies workloads.
   The Broker migration identity and its database principal must already exist.
   When a Broker image is selected, the helper creates or validates the Broker
   migration ServiceAccount, egress policy, and ConfigMap.
5. Run the infrastructure deployment so that the cluster has the `kata` node
   pool. RuntimeClass `kata-vm-isolation` needs a Ready node in this pool.
6. After the product Services exist, configure the separate managed Gateway
   and routing resources using the Azure operator guide.

The deployment command does not provision Azure resources, certificates,
runtime configuration, or external permissions. It creates the cluster-scoped
workspace StorageClass in `cluster/` when that class is missing. It also
creates the DNS-only
`CiliumNetworkPolicy/agenthost-platform-egress` in namespace `agentweaver`
when that policy is missing.

## Kustomize layout

| Path | Purpose |
| --- | --- |
| `base/` | Product namespace, ServiceAccounts, Deployments, Services, and network policies. |
| `cluster/` | Cluster-scoped workspace StorageClass, excluded from the root bundle. The deploy command creates it when it is missing. |
| `runtime-configs/` | Non-secret ConfigMap inputs for service hosts and Environment settings. |
| `provider-catalogs/` | Projects & Config provider catalog snapshot and ConfigMap. |
| `profiles/` | Optional runtime profiles, including the AgentHost runtime ConfigMap. |
| `rbac/platform-egress/` | Separate, administrator-applied RBAC for the named Cilium platform egress policy; excluded from workload deployment. |
| `proposed/` | Proposed Agent Sandbox RBAC rules, excluded from the active Kustomize bundle. |
| `migrations/identity-broker/` | Separate Broker migration ServiceAccount, ConfigMap, egress policy, and one-shot Job. |
| `migrations/p1-postgres/` | PostgreSQL migration resources applied by the database maintenance runner. |
| `routing/identity-broker/` | Portal Web route and Cilium ingress policies included by the root bundle. |
| `acceptance/foundation-probe/` | Supplemental acceptance probe resources. |
| `kustomization.yaml` | Root product bundle and image pins. |

The root bundle does not create the managed Gateway, certificates, public DNS,
PostgreSQL databases, or operator-owned Secrets. The deployment helper creates
the Broker migration Kubernetes resources only when a Broker migration runs.
Migration Jobs and acceptance resources remain separate from the product
overlay.

## Deploy

```powershell
npm run deploy:kustomize -- --image-manifest <path-to-image-manifest.json> --log-analytics-workspace-id <monitorWorkspaceId> --execute
```

When that manifest selects `agentweaver.environment` and uses the default
`allowed` audit mode, add
`--log-analytics-workspace-id <monitorWorkspaceId>`. The value is the customer
ID returned by the reviewed foundation deployment receipt. A partial manifest
that omits Environment preserves the live audit configuration and does not
need the option. Use `--agenthost-egress-audit off` only to disable audit when
Environment is selected.

Optional overlays such as `--provider-host-request <file.json>` and
`--provider-rate-card <file.json>` can be passed to `npm run deploy:kustomize`
and `npm run azure:deploy-from-commit`. See
[Deploy Agentweaver to Azure](../../docs/guide/deploy-to-azure.md) for their
off-repo JSON schemas and redeploy rules.

The command resolves selected published images to GHCR digests, runs
migrations for selected services, renders the root overlay, applies it to the
selected `kubectl` context in namespace `agentweaver`, then waits for the nine
Deployments. A migration failure stops before the root overlay is applied.
Run it from the operator machine after selecting the approved Azure CLI
subscription and AKS kubeconfig context; it uses the local interactive Azure
CLI identity, not a GitHub-hosted deployment identity. Builds still publish
images automatically to GHCR. To select ACR images, add `--registry <acr-login-server>`;
use the login server form `<name>.azurecr.io`. Sign in with Azure CLI and run
`az acr login --name <acr-name>` first. The local identity must already have
pull access to the selected registry. This option applies to images selected
by the manifest or `--image-tag`; omitted manifest images keep their live
references and registries. `az acr login` stores Docker credentials in the
configured credential store; remove them with `docker logout <acr-login-server>`
when finished.

Before a migration or Kubernetes write, the helper checks that the live
`identity-broker-runtime-config-v4` ConfigMap exactly matches the rendered
Broker map. The check covers its API version, kind, name, namespace,
`immutable` flag, `data`, and `binaryData`. The Broker Deployment must also
reference this map. A missing, malformed, or different map stops the command
before writes. The error names changed fields or keys, not values. If the check
passes, the helper leaves this unchanged ConfigMap out of the final apply. It
does not create, replace, or repair the Broker map; that requires a separate
reviewed design.

Before its first Kubernetes write, the helper reads the exact
`agenthost-platform-egress` policy. If the policy is missing, it creates a
DNS-only seed for AgentHost pods and kube-dns. If the policy exists, the helper
does not change it. The policy stays outside the Kustomize bundle, so later
deployments do not reset provider-owned rules. This seed does not activate the
platform policy source or reconciler. In the default `legacy` egress mode, the
`agenthost-model-egress` policy and its rendered model hosts remain unchanged.
Pass `--egress-mode canonical` without `--execute` to render a plan-only
canonical output that writes validated, sorted model hostnames and
`Environment__PlatformEgress__Mode=canonical` into
`ConfigMap/environment-runtime-config`, omits `agenthost-model-egress`,
excludes BuildTest pods from `NetworkPolicy/allow-dns-egress`, and
keeps the DNS-only `agenthost-platform-egress` seed.
Pass `--egress-mode canonical --canonical-preflight <approved-input.json> --execute`
to run a guarded fresh install on an approved target (also forwarded by
`npm run azure:deploy-from-commit`). Before any write, the installer checks
cluster-scoped prerequisites (`StorageClass`, `RuntimeClass`, Kata nodes,
`DaemonSet/ama-logs`), installer RBAC for `environment-canonical-egress-reader`,
`policySource` mTLS configuration, namespace absence, and PostgreSQL freshness. It then
atomically creates `Namespace/agentweaver` with `agentweaver.io/canonical-install-pin`
(`policyId: "canonical"`, `revision: 1`, `contentSha256`, without `sourceEpoch`).
If `identity-broker-runtime-config-v4` or required Secrets are not yet staged in
`Namespace/agentweaver`, the run stops before migrations and workload applies;
an exact rerun after staging resumes without requiring prior policy approval.
After applying `environment-canonical-egress-reader` RBAC and the control plane,
the installer succeeds with the control plane ready and Policy pending (no
live `HTTPRoute` is required yet). Complete Step 4 Gateway routing, verify the
live `HTTPRoute` (`Accepted` and `ResolvedRefs`), `BackendTLSPolicy`,
same-namespace `gateway:8443` backend, and issuer, then run
`agentweaver auth login` and `agentweaver policy apply --scope platform --expected-revision none`
on that target (no installer rerun required). Passing
`--egress-mode canonical --execute` without `--canonical-preflight` or
`policySource` stops before any command or write.

The Azure managed identity, its federated identity credential, and the Broker
database principal and permissions must already exist. The helper does not
provision these Azure or database resources.

When the Broker image is selected, the helper renders the Broker migration
overlay for the selected target. It reads the
`<resource-group>-id-identity-broker-migration` managed identity from the
operator-selected Azure subscription. Its client ID and tenant ID must match
the rendered target values. Before any migration Job runs, the helper checks
`ServiceAccount/identity-broker-migration`,
`CiliumNetworkPolicy/identity-broker-migration-egress`, and
`ConfigMap/identity-broker-migration-config`. It creates missing resources and
leaves matching resources unchanged. If an existing resource differs, the
helper stops and reports the resource and changed field paths. It does not
replace or delete a conflicting resource. Resolve the conflict, then rerun the
same deployment command. If creation stops partway through, rerun the command;
the helper keeps matching resources and creates only those that remain missing.

Projects & Config's runtime identity is DDL-restricted. The migration Job uses
Kubernetes Workload Identity, not a token Secret. The one-time setup provisions
the `projects-config-migration` ServiceAccount annotation and the
`agentweaver-id-projects-config-migration` federated identity. A separate
PostgreSQL setup maps that identity to a principal with `CONNECT` and ownership
only of the `projects_config` schema and its exact planned objects; it must
not own the database, retain database `CREATE`, or access other schemas. The
deploy command checks the ServiceAccount annotation before creating any
migration Job and fails closed if it is missing.

The Broker migration Job applies EF migrations and the reviewed runtime grants.
It then creates the exact migrated CLI registration when missing, adds the
registered-scope permission to an exact prior registration, or stops on drift.
When updating `identity-broker`, the deploy command first scales existing
`identity-broker` and `projects-config` deployments to `0` and waits for all
Pods to stop, then runs `identity-broker-migration` and
`projects-config-credential-settlement` (`--settle-credential-operations`) to
drain pending commits under bounded table-owner locks before applying workloads.
The deploy command waits for these Jobs before it applies the Broker workload,
and blocks rolling `identity-broker` back to an older image once
`identityBroker.disableFenceRequired` is recorded. Runtime privilege errors keep the
rollout from reporting success.

### Cluster checks and install smoke check

Before any write, the command checks the cluster prerequisites for sandboxes:

- StorageClass `agentweaver-workspace-azurefile` uses `file.csi.azure.com` and
  the required mount options. If the class is missing, the command creates it
  from `cluster/workspace-storageclass.yaml` before the migrations. If it
  exists with other values, the command stops.
- RuntimeClass `kata-vm-isolation` exists, and at least one Ready,
  schedulable node matches its node selector. If not, the command stops and
  tells you to run the infrastructure deployment, which creates the `kata`
  node pool.

After all Deployments are ready, the command starts a short-lived pod with the
AgentHost labels, the sandbox RuntimeClass, the exact AgentHost image, and a
1 GiB workspace claim. The AgentHost network policies apply to this pod. The
pod has no ServiceAccount token, Secret, or settings. It checks that
`environment.agentweaver.svc.cluster.local` resolves, that a TCP connection to
Environment on port 8443 opens, and that the workspace
volume supports write, read, symbolic links, and UID 1000 ownership. A failure
or a 10-minute timeout fails the command with the cause. The command always
deletes the pod and claim.

For each BYOK model endpoint host in the applied AgentHost runtime
configuration, the pod also sends one HTTPS `GET <BaseUrl>/models` request with
no key. The command does not read, mount, or pass the API key, and it drops any
query string from the BaseUrl. A proxy CONNECT response does not count as an
endpoint response. The results are:

- HTTP 401 or 403: pass. DNS, the egress policy, and TLS work for the host.
- Another HTTP status: pass with a warning. Make sure that the BaseUrl is
  correct.
- No endpoint HTTP response (a DNS, proxy, connection, or TLS failure, or a 30-second
  timeout): the command fails and names the host.

### AgentHost egress audit

`npm run deploy:kustomize` defaults `--agenthost-egress-audit` to `allowed` so
normal installs collect AgentHost flow logs. Pass `denied` to collect only
dropped flows or `off` to disable collection. Use the same mode on
`scripts/azure/deploy.mjs` to control forwarding to the install Log Analytics
workspace.

The collector is the cluster-scoped
`ContainerNetworkLog/agentweaver-agenthost-egress`. It selects TCP, UDP, and
DNS flows from pods in namespace `agentweaver` with
`agentweaver.io/workload=agenthost`. `allowed` records dropped and forwarded
flows; `denied` records dropped flows. The collector adds source labels,
destination addresses, and DNS names to the aggregation fields.
The deploy sets
`Environment__EgressAudit__ContainerNetworkLogs__ClusterResourceId` to the
selected AKS resource. It sets
`Environment__EgressAudit__ContainerNetworkLogs__Enabled` to `true` for
`allowed` and `denied`, and to `false` for `off`. For an enabled mode, pass
`--log-analytics-workspace-id <customer-id>` from the foundation deployment's
`monitorWorkspaceId` output. The importer uses workspace-scoped Log Analytics
query access and filters `_ResourceId` to the selected AKS resource. It stores
bounded flow batches and the durable scan cursor in PostgreSQL transactions.

When audit is on, the smoke pod gets a synthetic
`agentweaver.dev/sandbox-owner` label and attempts a connection to
`192.0.2.1:443`. The smoke check fails if that denied connection opens. With
audit off, the extra label and connection probe are absent.

When the ACNS API exists, the deployment identity needs `get` on
`containernetworklogs.acn.azure.com` to inspect the collector. An enabled mode
needs `create` when the collector is absent, or `patch` when it is
Agentweaver-owned. Turning audit off needs `delete` when an Agentweaver-owned
collector exists. Each write checks the collector's ownership and version so a
concurrent owner change stops the deployment. An unowned collector with the
same name stops an enabled deployment. Audit off leaves unowned collectors
unchanged.
ACNS flow logs require Cilium and AKS Kubernetes 1.36 or later for the
`ContainerNetworkLog` API.

With audit enabled, Kustomize stops before any Kubernetes write unless
DaemonSet `ama-logs` is fully ready and has a ready, DaemonSet-owned pod on
every sandbox node. With audit off, the existing canary-region and
sandbox-node warnings remain.

The caller needs these extra permissions:

| Scope | Permissions |
| --- | --- |
| Cluster | `list nodes`; `create storageclasses` only when the class is missing. |
| Cluster, when the `ContainerNetworkLog` API exists | `get` on `containernetworklogs.acn.azure.com` in every mode; `create` when enabled and absent; `patch` when enabled and Agentweaver-owned; `delete` when removing an owned collector. |
| Namespace `kube-system` | `get daemonsets.apps/ama-logs`; `list pods` when audit is enabled or Kustomize checks an unready DaemonSet. |
| Namespace `agentweaver` | `create`, `get`, `list`, and `delete` on `pods` and `persistentvolumeclaims`; `get pods/log`. |

## Verify workloads

Inspect the selected context, workloads, and Pods:

```powershell
kubectl config current-context
kubectl --context $context --namespace agentweaver get deployments,services
kubectl --context $context --namespace agentweaver get pods
```

Check each required Deployment rollout:

```powershell
kubectl --context $context --namespace agentweaver rollout status deployment/identity-broker
kubectl --context $context --namespace agentweaver rollout status deployment/projects-config
kubectl --context $context --namespace agentweaver rollout status deployment/knowledge
kubectl --context $context --namespace agentweaver rollout status deployment/events-and-sessions
kubectl --context $context --namespace agentweaver rollout status deployment/orchestrator
kubectl --context $context --namespace agentweaver rollout status deployment/environment
kubectl --context $context --namespace agentweaver rollout status deployment/gateway
kubectl --context $context --namespace agentweaver rollout status deployment/mcp
kubectl --context $context --namespace agentweaver rollout status deployment/web
```

Confirm that the Portal Web HTTPRoute references the approved managed Gateway
listener and that routes are programmed when routing is enabled. Run the
authorized HTTPS and request checks in
[Azure acceptance](../../docs/guide/azure-acceptance.md); a ready Pod alone
does not prove an end-to-end user workflow.

## Runtime configuration

Runtime ConfigMaps contain non-secret values. Most are immutable, so
Kubernetes rejects changes to their data. Review and apply the intended values
before deploying workloads. The AgentHost profile and Environment Deployment
options must agree on the Sandbox image tuple. The Environment ConfigMap names
the AgentHost profile and TLS Secret; these must match the reviewed resources.
Follow the
[runtime configuration reference](../../docs/reference/runtime-configuration.md)
when changing an existing installation. For Knowledge, preserve the stable
resource label `agentweaver.knowledge` and increase `ResourceGeneration` only
after wiping or replacing the store. Keep the Projects private Broker
run-binding audience, certificate/key paths, and leaf pin together: the root
bundle may replace its immutable ConfigMap during a selective image deployment,
even when the Projects image is omitted.

The tracked values are for the `agentweaver` target. For another registered
install target, `deploy/k8s/targets/<target>.json` lists exact text
replacements that the deployment helper applies to the rendered manifests.
When you change a replaced `agentweaver` value, update that file in the same
change. A test fails if a replacement no longer matches.

### Environment BYOK model bindings

Do not add an environment BYOK model binding to this source. Keep the binding
in a model bindings file outside the repository, and give the file to each
deploy:

```powershell
npm run deploy:kustomize -- --image-manifest <path-to-image-manifest.json> --log-analytics-workspace-id <monitorWorkspaceId> --model-bindings <model-bindings.json> --execute
npm run deploy:kustomize -- --image-manifest <path-to-image-manifest.json> --log-analytics-workspace-id <monitorWorkspaceId> --remove-model-binding <reference> --execute
```

`agentweaver models byok plan --overlay-output` writes the file. The helper
adds its bindings and Azure rate card to the AgentHost, Events & Sessions, and
Projects & Config runtime maps. It stops if the file does not match the
product model bindings, if the deploy would remove or change a live BYOK
binding without `--remove-model-binding` and a new revision, or if the deploy
would change the live Azure rate card without a new revision. It restarts
Events & Sessions when its runtime map changes. See
[Configure an Azure OpenAI BYOK model](../../docs/guide/configure-byok-azure-openai.md).

## Select images with a manifest

The local deploy command accepts an operator-supplied JSON file mapping image
repository names to published `sha-<40-character-commit>` tags or
`sha256:<64-hex-digest>` references:

```json
{
  "images": {
    "agentweaver-web": "sha-<40-character-commit>",
    "agentweaver.identity.broker": "sha256:<64-hex-digest>"
  }
}
```

Run the deployment helper with that file. It uses GHCR unless you select an
ACR login server:

```powershell
npm run deploy:kustomize -- --image-manifest <path-to-image-manifest.json> --log-analytics-workspace-id <monitorWorkspaceId> --execute
npm run deploy:kustomize -- --image-manifest <path-to-image-manifest.json> --registry <acr-login-server> --log-analytics-workspace-id <monitorWorkspaceId> --execute
```

The v1 image workflow pushes tags and lists digests in its run summary; it does
not produce an image-manifest artifact. This file is only the image selection
input, not a publication receipt or source-claim gate. Its repository names
match the repository names in the image workflow and are unrelated to the
component-version manifest at `releases/foundation.json`.

Include only the images to update. The `--registry` option applies only to
repositories in the manifest. For omitted repositories, the helper reads the
current references and registries from the live Deployments, including the
AgentHost image configured in the Environment Deployment, and pins them to
their resolved digests. It fails if any omitted image cannot be read or validated;
it never falls back to the checked-in Kustomize pins. A full ten-image
manifest also works when no live Deployment refs are available. The existing
`--image-tag sha-<commit>` form remains available to update all ten images.
If you omit AgentHost, its live Environment image must already use the digest
in the retained runtime tuple. A tag or a different digest stops deployment
before writes; select AgentHost explicitly to update it.

When a Projects & Config migration completes, its Job retains a `Succeeded`
Pod that matches the Deployment selector. During Projects runtime ConfigMap
activation, the helper ignores only a Pod with phase `Succeeded`, the
`agentweaver.io/migration: projects-config` label, the
`projects-config-migration` ServiceAccount, and a controlling `batch/v1` Job
owner with a nonempty UID and a name that matches
`projects-config-migration-<8 lowercase hex>`. The Pod must not reference
`projects-config-runtime-config` through `envFrom.configMapRef` or
`env.valueFrom.configMapKeyRef` in a regular, init, or ephemeral container, or
through a ConfigMap volume or projected ConfigMap volume. Any other selected
Pod remains a blocker, including a terminal or terminating workload Pod. The
helper does not delete Jobs or Pods or change the migration completion gate.

After all blocking Pods stop, the helper waits 70 seconds for the immutable
ConfigMap cache window, replaces the map when needed, and restores the
Deployment replicas. If activation, workload apply, or rollout fails after
Projects activation starts, do not clear the Projects recovery annotation.
Rerun the same deployment command. If the ConfigMap is absent, the helper
keeps Projects & Config stopped until a retry recreates it.

Only selected images with schema migrations run migration Jobs: Broker runs
the Broker Job; Environment, Orchestrator, and Events & Sessions each run
their matching migration Job; Projects & Config runs its migration Job. Web, Gateway,
MCP, Knowledge, and AgentHost updates do not trigger these deployment
migration Jobs. Before the Broker Job runs, the helper checks and creates any
missing Broker migration Kubernetes resources. A conflict or failed migration
stops the deployment before the root Kustomize bundle is applied. The bundle
is still applied after the migrations pass, and all nine Deployment rollouts
are checked.

The helper checks permissions before replacing any changed immutable runtime
ConfigMap. Its Environment allow-list contains `environment-runtime-config`; it
uses UID and resource-version preconditions when deleting an observed map, then
verifies the replacement data. For AgentHost settings, the helper finalizes the
logical `agenthost-runtime-v1` ConfigMap into a content-derived immutable
revision named `agenthost-runtime-v1-<first32>.<last32>`, creates and reads it
back before Environment activation, and sets
`Environment__Sandbox__AgentSandbox__AgentHost__ConfigurationMapName` as a
literal `env` entry on the `environment` Deployment container. Existing
`agenthost-runtime-v1` and prior revisions remain in place.

When `environment-runtime-config` changes, the helper records the Environment
replica count, stops that Deployment, waits for its Pods to terminate and for
the 70-second immutable-ConfigMap cache window, then replaces the map. When
that replacement is paired with a changed AgentHost revision, the helper keeps
Environment stopped until the candidate Deployment template is applied. A
revision-only change rolls out Environment normally with the updated literal
setting.

If Environment replacement, workload apply, or rollout fails, the helper
keeps a recovery annotation on `environment`. Rerun the same deployment
command to resume the stop/wait/replace/resume sequence; if the ConfigMap is
absent, the helper keeps the Deployment stopped until the retry recreates it.
Do not clear the annotation manually.

Before any writes, the helper checks the effective non-ConfigMap Agent Sandbox
permissions of the Environment ServiceAccount. After the namespace exists and
the AgentHost revision is final, an authorized installer updates only the named
`configmaps` `get` rule in `Role/environment-agent-sandbox-runtime-proposed`
(keeping the prior name while old Environment Pods run and pruning it to the
current revision after rollout), or creates that narrow Role and RoleBinding on
a fresh install, and verifies effective `get` access before Environment
activation. When the installer lacks Role-update authority, an administrator-
installed grant that covers the required names is reused; otherwise the helper
reports the exact `configmaps` `resourceNames` needed. After it renders the
bundle, and before any writes, it checks the metadata of every required Secret.
Required Secrets are `agenthost-tls` and each Secret that a rendered Deployment
references without `optional: true`. A Secret volume that projects `tls.crt` and
`tls.key` must have type `kubernetes.io/tls`. The helper reports every missing
Secret or wrong type in one error. These checks do not grant permissions or
create Secrets. The proposed rules in
`proposed/environment-agent-sandbox-rbac.yaml` are not part of the active
Kustomize bundle.

For an upgrade, a newer source may require a permission that is not present in
the live Environment Role. If the preflight reports a missing permission, an
administrator must apply the manifest from the exact source commit before you
retry deployment. From the repository root in PowerShell, first confirm that
`kubectl config current-context` selects the approved cluster. Then apply the
source manifest using the same full commit SHA that you selected for deployment:

```powershell
git show <source-sha>:deploy/k8s/proposed/environment-agent-sandbox-rbac.yaml | kubectl apply -f -
```

This applies only the Role, RoleBinding, ClusterRole, and ClusterRoleBinding
in that source manifest. The deployment command does not apply them or widen
their permissions.

### Install the named platform-egress Role

The separate `rbac/platform-egress/` bundle grants the `environment`
ServiceAccount `get`, `update`, and `patch` on only
`CiliumNetworkPolicy/agenthost-platform-egress` in namespace `agentweaver`.
It does not select or activate Cilium, and the workload deployment does not
apply this bundle. The deployment preflight checks Cilium permissions
unconditionally, so install this bundle only when the reviewed target
configuration confirms that Cilium is the selected platform egress provider.
A missing Cilium permission alone does not confirm that selection.

Use the full source SHA selected for the intended upgrade. From the repository
root in PowerShell:

1. Confirm the approved cluster with `kubectl config current-context` and
   confirm Cilium selection from the reviewed target configuration.
2. Read the manifest at that source SHA and inspect both named objects before
   applying anything:

   ```powershell
   git show <source-sha>:deploy/k8s/rbac/platform-egress/environment-platform-egress.yaml
   kubectl get role environment-platform-egress --namespace agentweaver --ignore-not-found -o yaml
   kubectl get rolebinding environment-platform-egress --namespace agentweaver --ignore-not-found -o yaml
   ```

   A successful get with empty output means the object is absent. Stop if
   either get fails. Do not treat denied access as absence.
3. Compare the Role's kind, name, namespace, and complete rules with the
   reviewed manifest. Compare the RoleBinding's kind, name, namespace,
   subjects, and `roleRef`. Ignore server-managed metadata when comparing,
   preserve existing metadata and grants, and stop if either object differs.
   Do not overwrite, delete, or recreate a conflict. A different `roleRef` is
   a conflict because `roleRef` is immutable.
4. Record each object's initial presence, UID, and reviewed content. Record
   absent objects separately. Keep matching pre-existing objects. If either
   object changes before creation, repeat the inspection and comparison.
5. Create only the objects recorded as absent. Skip matching pre-existing
   objects. Split the manifest into documents and create each absent object
   separately; do not apply the full manifest to existing objects:

   ```powershell
   $sourceSha = '<source-sha>'
   $missingKinds = @('Role') # List only object kinds recorded absent in step 4.
   $manifest = git show "${sourceSha}:deploy/k8s/rbac/platform-egress/environment-platform-egress.yaml"
   if ($LASTEXITCODE -ne 0) { throw 'Unable to read the manifest from the source SHA.' }
   $documents = [regex]::Split(($manifest -join "`n"), '(?m)^---\s*$')
   foreach ($document in $documents) {
     if ($document -match '(?m)^kind:\s*(Role|RoleBinding)\s*$') {
       $kind = $Matches[1]
       if ($missingKinds -contains $kind) {
         $document | kubectl create -f -
         if ($LASTEXITCODE -ne 0) { throw "Create failed for $kind. Inspect both objects before retrying." }
       }
     }
   }
   ```

   `kubectl create` does not change an existing object's metadata. Inspect both
   objects after success or failure. Record an object's UID as created by this
   installation only when `create` reports `created` and readback confirms the
   object. Initial absence alone does not prove ownership. If creation or
   ownership is uncertain, stop and resolve it before retry or rollback.
6. Retry deployment only after readback confirms both reviewed objects. If
   creation fails after creating one object, stop deployment, inspect both
   objects, compare them with the recorded initial state and reviewed manifest,
   then resolve the failure before retrying. Do not assume the grant is absent:
   an existing binding or another Role can already provide effective access.

For rollback after a separately approved installation:

1. Inspect both objects. Preserve every pre-existing object and grant. Stop if
   current ownership, UID, or content differs from the installation record.
2. Delete the RoleBinding first, only when this installation created it and
   its UID matches the recorded UID:

   ```powershell
   kubectl delete rolebinding environment-platform-egress --namespace agentweaver
   ```
3. Delete the Role only when this installation created it, its UID matches
   the record, and no RoleBinding in `agentweaver` references it. Preserve
   the Role and stop for review if a reference remains:

   ```powershell
   kubectl delete role environment-platform-egress --namespace agentweaver
   ```
4. If both objects existed before installation, delete neither. Preserve both
   egress policy objects during rollback.

## Review the optional policy-set proof bundle

`rbac/platform-egress-proof/` is a source artifact for the reviewed sealed-epoch
design. The default workload Kustomization does not install it.

The bundle separates three projected Kubernetes identities:

1. `environment-platform-policy-reader` can list Kubernetes NetworkPolicy and
   namespaced and cluster-wide Cilium policy collections. It can get only
   namespace `agentweaver` and the one named Cilium policy.
2. `environment-platform-egress-writer` can get and update only
   `CiliumNetworkPolicy/agenthost-platform-egress`. It has no list, patch,
   create, or delete permission.
3. `environment-platform-policy-worker` has no policy-read or policy-write
   grant. It coordinates the two private mutual-TLS operations: one bounded
   read operation and one saved-operation apply operation.

`environment-platform-policy-sealed-epoch` denies in-scope policy mutation,
   collection deletion, namespace deletion, and policy CRD changes. Its only
   update exception is the dedicated writer's compare-and-swap update of the
   named policy or its exact abort-marker handoff. Kubernetes does not invoke a
   `ValidatingAdmissionPolicy` on writes to `ValidatingAdmissionPolicy` or
   `ValidatingAdmissionPolicyBinding` objects, so `platform-policy-fence.yaml`
   contains no self-match rules. Protecting the seal relies on existing
   authorized cluster-administrator RBAC boundaries; operators verify live
   cluster grants (including wildcard and group-derived bindings) on
   `admissionregistration.k8s.io` and `rbac.authorization.k8s.io` before relying
   on the seal, and point-in-time checks do not prove continuous enforcement.

The source bundle is not an enrollment profile and does not establish that a
cluster uses or enforces it. Do not add it to an active overlay as part of this
source-only change. Installation, guard enrollment, credential delivery, and
policy activation require separate reviewed target work.
