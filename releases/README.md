# Agentweaver releases

`foundation.json` is the authoritative list of component IDs, package kinds,
versions, and project paths. Its schema is in `manifest.schema.json`.

## Versioning and packages

Author changes with the repository's existing changeset workflow, then validate
and apply the reviewed version plan:

```powershell
npm ci
npm run release:validate
npm run release:plan
npm run release:apply
```

The plan/apply commands update the tracked component versions and preserve the
existing package-versioning behavior. Planning compares each pending top-level
`.changeset/*.md` file with its committed Git object and fails if the working
tree differs. Applying a reviewed plan updates tracked versions and archives the
consumed changesets. Review the manifest and generated changes before merging.

Changes to `releases/foundation.json` on `v1` run
`.github/workflows/v1-release-pack.yml`. It packs manifest components whose
kind is `contract` or `library` and publishes their NuGet packages to GitHub
Packages. Duplicate package versions are skipped. The workflow does not build
or publish container images.

The CLI build and command reference is in the
[CLI guide](../docs/guide/cli.md). The read-only API case and its input and
evidence requirements are in the
[API case guide](../docs/guide/api-acceptance-migration.md). That case does not
publish images, verify registries, or deploy services. This package-publication
workflow does not publish standalone CLI archives.

## Container images

Changes to service code, .NET restore inputs, Docker inputs, or the component
manifest on `v1` automatically run `.github/workflows/v1-integration-images.yml`
(push-triggered, not manual). It pushes ten images directly to GHCR as
`sha-<40-character-commit>` tags; the workflow summary lists each digest. Every
image is labeled with the exact source commit
(`org.opencontainers.image.revision`), its Git tree
(`io.agentweaver.source-tree`), and its `releases/foundation.json` component
version (`org.opencontainers.image.version`).

To build all ten images from an existing commit on the current `v1` history,
run the workflow manually with its full, lowercase commit SHA:

```powershell
gh workflow run v1-integration-images.yml --ref v1 -f source_sha=<40-character-commit>
```

The manual run stops if the commit is not an ancestor of `origin/v1`. The
workflow summary lists each pushed image digest. There are no image archives,
publication receipts, or source-claim gates.
If the selected source has both the Orchestrator Dockerfile and the pinned ACS
package, the workflow uses that Dockerfile and downloads OPA. If it has neither,
the workflow uses .NET container publishing for Orchestrator. If only one is
present, the workflow stops.

To build the same ten images from an exact `v1` commit into Azure Container
Registry (ACR), use the local candidate builder. Run it from the repository
root with Node.js 24, .NET, Docker Buildx, Azure CLI, and an Azure CLI identity
that already has push access to the target registry:

```powershell
az login
az account set --subscription <approved-subscription>
npm run azure:build-acr-candidate -- <full-lowercase-40-character-commit-sha> <acr-login-server>
```

Use the ACR login server in the form `<name>.azurecr.io`. The builder fetches
`origin/v1`, stops unless the selected commit is an ancestor, and uses a
detached worktree at that commit. It uses the same Docker and .NET container
build paths and the same source, tree, and version labels as the v1 image
workflow. It logs in with `az acr login`, pushes `sha-<commit>` tags, and
verifies all ten image identities and digests. The result includes the source
tree, each ACR digest, and AgentHost's `linux/amd64` compressed pull-byte
measurement. All candidate images target `linux/amd64`, as the workflow does
on its Ubuntu builder. The builder does not create role assignments. If the
identity does not have push access, stop and ask an authorized ACR administrator.
The size check accepts OCI and Docker gzip-layer descriptors and reads their
sizes without downloading the image layers.
For a source commit that includes the pinned ACS package, the builder downloads
OPA and uses the Orchestrator Dockerfile. For an older commit without the
package, it skips the OPA download and uses .NET container publishing for
Orchestrator.
`az acr login` stores Docker credentials in the configured credential store.
After the ACR work is complete, remove that login with
`docker logout <acr-login-server>`.

## Release acceptance

Create one GitHub issue named `Release acceptance: vX.Y.Z` for each version
milestone, and assign it to that milestone. Use ordinary Markdown in the issue;
this checklist does not add a schema or automation. The tracker records
acceptance obligations. It does not replace implementation issues or authorize
publication or deployment.

At the release cut, reconcile the candidate's merged pull requests and `v1`
source history, component-scoped changesets, actual published versions, and
the tracker. Do not derive coverage from open issues or pending changesets
alone. Keep package publication, image publication, workload deployment, and
acceptance as separate results.

Start the tracker with:

- The version milestone and release owner.
- The candidate source and component versions, when selected.
- Separate links to package publication, image publication, deployment, and
  acceptance records.
- The approved target reference and access limits. Do not include sensitive
  target details or credentials.

Include these checks in the tracker:

- The representative integration project for the release. Use the checked-in
  read-only CLI API case for its limited scope, and keep known gaps or unrun
  checks visible.
- Supplemental governance report when
  `agt --json verify --evidence <evidence-file>` actually produces one. Attach
  the report and keep its failed and unsupported checks visible. A verifier
  that did not run needs no tracker row or `not_run` record. Track native
  policy enforcement separately.
- A focused API and/or UI scenario for every new feature, including features
  whose implementation issues are already closed.
- A focused regression scenario for each repair, based on its actual risk.
- Separate archive, operating-system, installation, or documentation checks
  where applicable.
- Cleanup work and unresolved obligations carried from earlier attempts.

Use one row per independently verifiable item, with a stable item name. Link
its original issue, merged pull requests, and relevant component changesets.
Record the scenario, surface, expected observable result, and owner. Reference
the approved API case input and its hash, or the browser procedure. Record
each dated attempt's result and link to retained, team-accessible evidence with
its hash, tested source/apphost/deployment identity, and cleanup disposition.
Link a repair issue when one is needed. Keep browser evidence separate from
native API results, and do not edit native results to add release metadata.

The v1.1.0 deferrals are exactly:

- [`prompt-capacity`](../scripts/acceptance/api/numeric-cases.json): proof
  that prompt-size and compaction limits are enforced.
- [`full-native-proof`](../scripts/acceptance/api/numeric-cases.json): proof
  that model-turn and tool-use decisions are observed end to end from
  reservation through execution.
- [`child-native-no-send`](../scripts/acceptance/api/numeric-cases.json):
  proof that a denied child model turn sends no request.
- The unavailable live interval in
  [#2748](https://github.com/sabbour/agentweaver/issues/2748) between a
  committed effect and its recorded result.

Keep their historical `Blocked` evidence. These exact items do not gate
v1.1.0. Every other required spending, Copilot-credit, model-turn, tool-use,
security, recovery, and release denial check remains in force.

Use `Pending`, `Passed`, `Failed`, `Blocked`, or `Not applicable` with a scope
reason for each result. A pass for one item does not clear other required
checks. A required `Pending`, `Failed`, or `Blocked` item
prevents the tracker from closing as passed and the milestone from being
presented as fully validated. Keep required known gaps visible. Do not treat a
dry run as acceptance, a fixture-based UI test as a deployed browser pass, or
publication or deployment as proof of product acceptance. A justified `Not
applicable` result needs an explicit scope reason.

Run the read-only API case as described in the
[API case guide](../docs/guide/api-acceptance-migration.md). Use only an
explicitly approved non-production target for live tests. The tracker does not
grant authorization or model-spend permission.

### Replay a Kata egress capture

Run the offline verifier from the repository root after the release owner has
supplied two separately controlled files:

```powershell
node scripts\release\verify-kata-egress.mjs `
  --expectation <pinned-expectation.json> `
  --capture <bounded-capture.json>
```

Use `--sources <native-source.json>` instead of `--capture` when the operator
has the raw bounded source envelope. `--sources` transforms two native
Kubernetes Pod readbacks, one Service readback, the two policy inventory
records, application observations, and Cilium flow records before verification.
Do not pass both `--capture` and `--sources`.

The expectation must pin the target, cluster identity, namespace, exact
workload UID, candidate Cilium policy identity and revision, complete
policy-record digest, window, and five probe destinations. Derive the
expectation from separately approved configuration and readbacks. The capture
must include native Kubernetes Pod endpoint readbacks at both window
boundaries, an owner Service readback, complete policy inventories at both
boundaries, application observations, and bounded Hubble Cilium flows. The
Service UID comes from the Service readback, not the HTTP result.

The verifier requires approved HTTPS, DNS, and owner-Service success. For
unapproved and excluded traffic, it requires both a timeout and an exact
Cilium policy drop. A timeout by itself fails. Each flow must match the exact
Pod IP, source port, protocol, destination, and probe interval. The deterministic
policy-record digest is SHA-256 of the UTF-8 JSON array of complete records,
sorted by byte-order `kind\0namespace\0name`. Each record contains API version,
kind, namespace, name, UID, resource version, and recursively key-sorted
canonical object content. Calculate this independently from the raw policy
objects, then pin it in the expectation. The three list resource versions are
required diagnostic data but do not enter that digest. No Environment proof
ledger or snapshot ID is required.

The command accepts no execute, activation, signing, or target option. It reads
only the two local files and makes no network or Kubernetes request. A successful
result has `verificationScope: "offline-capture-replay"` and
`authorityBoundary: "operator-capture-only"`. Retain the expectation and capture
or source digest from the result with the acceptance record.

`captureClass: "fixture-test-data"` identifies repository test data. It cannot
support a live acceptance result. Use `captureClass: "sanitized-exact-capture"`
only for an operator-provided exact capture with sensitive values removed
without changing the target, UID, revision, connection, or destination
relationships. The separate release-acceptance pull request records
live-target approval and results.

## Deploy an exact v1 source commit

Use this command for intermediate acceptance of a commit whose ten images are
already published. Run it from the repository root on an operator machine with
Azure CLI, `kubectl`, `kubelogin`, Docker Buildx, and Node.js 24. Select and
confirm an approved non-production subscription and Kubernetes context first.
The command runs migrations and applies workloads to that cluster, so use only
the exact reviewed and trusted commit. Its `npm ci` runs package lifecycle
scripts from that commit; review and trust the source before execution. The
command requires the same AKS and namespace permissions as the local
deployment command.

Replace the placeholder with the commit's full lowercase 40-character SHA.
The default registry is GHCR. To use ACR, sign in with Azure CLI, select the
approved subscription with `az account set --subscription <approved-subscription>`,
and run `az acr login --name <acr-name>` so Docker Buildx can inspect the images.
Add `--registry <acr-login-server>` to the command. The exact-source helper
uses an ACR pull token for its OCI checks; it does not print or store that
token. `az acr login` stores Docker credentials in the configured credential
store; remove them with `docker logout <acr-login-server>` when finished.

```powershell
npm run azure:deploy-from-commit -- <full-lowercase-40-character-commit-sha> --log-analytics-workspace-id <monitorWorkspaceId> --execute
```

Pass `--agenthost-egress-audit <mode>` to select `off`, `allowed`, or `denied`.
The default is `allowed`; `--projects-config-only` defaults to `off` to avoid
unrelated monitoring changes. Enabled modes require audit support in the
selected source commit. The customer ID is already returned as
`monitorWorkspaceId` by the reviewed foundation deployment receipt; this input
reaches the Kustomize Environment runtime config without another Azure
resource read. Use `off` only for an explicit audit-disable deployment, or
`--projects-config-only`, which preserves the live audit settings.

For ACR, use:

```powershell
npm run azure:deploy-from-commit -- <full-lowercase-40-character-commit-sha> --registry <acr-login-server> --log-analytics-workspace-id <monitorWorkspaceId> --execute
```

The command fetches the current `origin/v1` and stops unless the selected
commit is an ancestor. It creates a detached worktree at that exact commit,
runs locked `npm ci` there, resolves all ten `sha-<commit>` tags in the selected
registry to digests, and checks each image's OCI source commit and Git tree.
It passes those immutable digests and the registry to the existing Kustomize
deployment helper. ACR deployment stops if the selected source commit does not
include registry-aware Kustomize support.

To deploy a registered separate install target, add
`--resource-group <target>`. The command stops if the selected source commit
does not support target selection. The deployment applies
`deploy/k8s/targets/<target>.json` and checks that the selected Kubernetes
context is the AKS API server of that target. See
[Use a registered separate target](../docs/guide/deploy-to-azure.md#use-a-registered-separate-target).

If the cluster has an environment BYOK model binding, add
`--model-bindings <model-bindings.json>` with the operator-owned model bindings
file. To remove a live BYOK binding, add `--remove-model-binding <reference>`.
The helper passes these options to the Kustomize deployment helper. It stops
if the selected source commit does not support them. See
[Configure an Azure OpenAI BYOK model](../docs/guide/configure-byok-azure-openai.md).

The command does not switch branches or change tracked files in your current
worktree. It runs the existing migration-first deployment, permission checks,
selected-context apply, and nine Deployment rollouts. This command can change
the selected cluster. A failure after a migration or apply can leave partial
deployment state; follow the [local deployment recovery guidance](#deploy-workloads-locally).
If Git cannot remove the temporary worktree, the command reports the path and
leaves it in place.

## Deploy workloads locally

For a local deployment that updates only selected repositories, use the JSON
image manifest described in the
[Kustomize guide](../deploy/k8s/README.md#select-images-with-a-manifest).

Run deployment from a machine with Azure CLI, `kubectl`, `kubelogin`,
Docker Buildx, and Node.js 24. The helper uses Buildx to resolve image
references and reads AgentHost manifests and blob descriptors from the
selected registry to measure the selected platform image; it does not download
the image layers. The default registry is GHCR. For ACR, sign in with Azure
CLI and run `az acr login --name <acr-name>` before deployment. The ACR reader
uses a pull token for its OCI checks without printing or storing the token.
The Docker login uses the configured credential store; remove it with
`docker logout <acr-login-server>` when finished.
Select the published references you want to update in the operator-supplied
manifest; the helper keeps live references for omitted images. The legacy
`--image-tag` option still updates all ten images.

```powershell
az login
az account set --subscription <approved-subscription>
az account show --query "{subscriptionId:id,tenantId:tenantId}" --output table
az aks get-credentials --resource-group agentweaver --name agentweaver-aks `
  --subscription <approved-subscription>
kubelogin convert-kubeconfig --login azurecli
kubectl config current-context
npm run deploy:kustomize -- --image-manifest <path-to-image-manifest.json> --log-analytics-workspace-id <monitorWorkspaceId> --execute
```

Confirm the Azure subscription, tenant, and Kubernetes context are the
approved target before executing. The local Azure CLI identity must already
have the required AKS and namespace permissions; the deployment does not
grant access or provision Azure resources.
The workspace option is required only when the selected manifest includes
`agentweaver.environment` and audit mode is `allowed` or `denied`. A partial
manifest that omits Environment preserves its live audit settings and does not
need the option.

During deployment and guarded core-owner handoffs, `deploy:kustomize` and
`db-maintenance.mjs` apply or restore `deployment/environment` and wait for its
rollout readiness before applying or restoring `deployment/orchestrator`, so new
Orchestrator pods do not request `includeHostRoute=true` from an older
Environment pod. When rolling back an upgrade (without database-schema
rollback blockers), roll back `deployment/orchestrator` and wait for its
rollout readiness before rolling back `deployment/environment`.

For a first install, run certificate-only routing and the
[Broker ConfigMap-only stage](../scripts/azure/README.md#bootstrap-the-first-install-broker-configmap)
before this Kustomize deployment. After the workloads and Services are ready,
run full identity routing. Do not run the full Broker runtime bootstrap after
Kustomize as part of this sequence; the standalone bootstrap's exact base
egress-policy hash does not match the policy that Kustomize intentionally
renders.

The command resolves selected manifest references to digests in the selected
registry and keeps live references, including their registries, for omitted
repositories. Use `--registry <acr-login-server>` to select ACR for the images
in the manifest; without that option, the command uses GHCR. For AgentHost, it verifies the
`linux/amd64` image manifest and measures the compressed image bytes. It
stamps the same digest, platform, and byte count into the AgentHost runtime
profile and Environment Sandbox options. An omitted AgentHost image keeps the
validated live tuple; missing or conflicting live references fail before any
Kubernetes write.
The live Environment image must already use the digest in that tuple. If it
uses a tag or a different digest, select AgentHost explicitly to update it.

Before writes, the command checks the effective Agent Sandbox permissions of
the Environment ServiceAccount. After rendering, and still before writes, it
checks that `agenthost-tls` and every Secret that a rendered Deployment
requires exist with the expected type. The Secret check reads server-side table
metadata only; it does not validate certificate contents. The checks do not
create Secrets or grant access. This check applies only when the selected
source commit contains it, because `azure:deploy-from-commit` runs the
deployment helper from that commit. For an older commit, check the required
Secrets manually. The proposed RBAC manifest in
`deploy/k8s/proposed/` is separate from the active Kustomize set and is not
applied.

The command runs only migrations for selected services, renders the Kustomize
overlay, applies namespaced resources, and waits for all nine Deployments. It
excludes Namespace objects. A migration failure stops before the root
workload apply. Earlier migrations or workload apply may have
completed when a later step fails; inspect partial state and do not assume
rollback. Before retrying a failed migration, have an authorized operator
diagnose the cause and state. Verify schema compatibility before choosing an
older image.

For `20261128012056_AddNativeAcsProjectPolicyBaselineConsumeGuard`,
`azure:deploy-from-commit` and `deploy:kustomize` acquire
`Lease/p1-db-maintenance-lock` in `agentweaver` before reading
`p1-db-maintenance-state`, checking exact Pair A, reading live Deployments, or
scaling `deployment/projects-config`. `deploy:kustomize` gates the effective
`agentweaver.projects.config` digest even on partial manifests that inherit
the live image, keeps `deployment/projects-config` at `0` through immutable
ConfigMap replacement, and restores replicas only when applying the verified
compatible image. `azure:deploy-from-commit` passes its held run ID
to `deploy:kustomize` (`heldMaintenanceRunId`) so the inner helper reuses the
outer Lease without nested-lock deadlock, and blocks historical or
unguarded commits before checkout. After standalone `db:maintenance:projects-config`
leaves an existing cluster's `deployment/projects-config` at `0`, roll out the
compatible `agentweaver.projects.config` image with either
`npm run deploy:kustomize -- --image-manifest <projects-config-manifest.json> --execute`
(pinning `{"images":{"agentweaver.projects.config":"sha256:<digest>"}}`)
or `npm run azure:deploy-from-commit -- <40-char-commit-sha> --projects-config-only --execute`
(which updates only `agentweaver.projects.config` without triggering
`agentweaver.environment` migration on existing installations).
Lease releases use UID and resourceVersion preconditions; if `<run-id>` Jobs or
Pods remain unsettled, recover with
`npm run db:maintenance:projects-config -- --release-lock <run-id>`.
Direct `kubectl` edits or older scripts invoked outside
`azure:deploy-from-commit`, `deploy:kustomize`, and `db:maintenance:projects-config`
bypass these gates; use the guarded entry points for all deployments,
rollbacks, and migrations.

Before any migration or Kubernetes write, the helper requires the live
`identity-broker-runtime-config-v4` ConfigMap to match the rendered Broker map,
including its identity, `immutable` flag, `data`, and `binaryData`. It also
checks that the Broker Deployment references this map. A missing, malformed,
or different map stops the command before writes. The helper reports changed
field or key names without values. After a successful check, it omits the
unchanged immutable map from the final apply. It does not create, replace, or
repair the map; for a first install, use the
[Broker ConfigMap-only stage](../scripts/azure/README.md#bootstrap-the-first-install-broker-configmap).

When `environment-runtime-config` changes, the helper checks permissions
before writes, stops the Environment Deployment, waits for its Pods and the
immutable ConfigMap cache window, then replaces only the observed map with
UID and resource-version delete preconditions. When paired with a changed
AgentHost revision, Environment stays stopped until the candidate Deployment
template is applied. For AgentHost settings, the helper creates each
content-derived `agenthost-runtime-v1-<first32>.<last32>` ConfigMap without
deleting prior revisions, updates the named `configmaps` `get` grant when
authorized, and sets `Environment__Sandbox__AgentSandbox__AgentHost__ConfigurationMapName`
on the `environment` Deployment container so Environment rolls out the new
revision. If replacement or rollout fails, the Environment recovery annotation
remains; rerun the same deployment command to resume.
See the [Kustomize guide](../deploy/k8s/README.md) for replacement details.

The Projects & Config migration identity must already have `CONNECT` and
ownership only of `projects_config` and its planned objects. Its migration
Job uses Kubernetes Workload Identity, not a per-release token. The command
checks the ServiceAccount annotation before creating a migration Job and
fails closed if it is missing. See the [database maintenance guide](../docs/guide/database-maintenance.md)
for the separate maintenance workflow and setup.

See the [Azure deployment guide](../docs/guide/deploy-to-azure.md),
[Kustomize guide](../deploy/k8s/README.md), and
[runtime configuration reference](../docs/reference/runtime-configuration.md).
