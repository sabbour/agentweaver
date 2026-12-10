# Specification: AgentHost runtime configuration revisions

**Status:** Accepted. **Implementation owner:** Infrastructure.

New AgentHost Pods must load the configuration selected by their Environment
deployment, including when an older Pod on the same node still uses an earlier
configuration. Keep the ConfigMaps and Pods for retained runs in place.
Tracking issue: [#3301](https://github.com/sabbour/agentweaver/issues/3301).

## Current behavior

Environment [reads the named immutable Kubernetes ConfigMap](../../packages/Agentweaver.Providers.Sandbox.AgentSandbox/AgentSandboxRuntimeEndpoint.cs)
to resolve the AgentHost endpoint and audience. The
[Sandbox provider](../../packages/Agentweaver.Providers.Sandbox.AgentSandbox/AgentSandboxProvider.cs)
sets the Pod volume to the same name and mounts its `appsettings.json` at
`/app/appsettings.json` with `subPath` (a mount of one file). AgentHost gets
its image settings from that file. Environment [binds the Configure request
to current placement](../../services/environment/Agentweaver.Environment/EnvironmentRuntimeBootstrapDelivery.cs);
[AgentHost](../../packages/Agentweaver.AgentRuntime/RuntimeAgentHost.cs)
rejects an image, endpoint, or provider mismatch. Keep those authorization
checks unchanged.

The [replacement helper](../../scripts/release/immutable-runtime-config-maps.mjs)
deletes `agenthost-runtime-v1` and recreates it under the same name when its
content changes. In the [Kubernetes v1.36.5 watch-based manager](https://github.com/kubernetes/kubernetes/blob/v1.36.5/pkg/kubelet/util/manager/watch_based_manager.go),
the kubelet caches the object by namespace and name, not object UID. A new Pod
adds a reference to the existing cache entry. For an immutable object, the
manager stops the watch, does not restart it on access, and removes the entry
when the last reference goes away. A new Pod on a node with a retained
reference therefore gets the old object under the reused name. An old Pod's
mounted file staying unchanged is expected; the shared cache entry explains
why a **new** Pod also gets the old data.

The failed workflow case returned `403 runtime_image_or_endpoint_mismatch`
before Ready, job creation, or model use. Retained Pods on the affected nodes
held older image settings than the live ConfigMap and used the same Configure
endpoint. The rejection and the retained Pod settings are separate observations.

Agentweaver 0.x (`v0.34.2` and `origin/main`) also uses a fixed AgentHost map:
`k8s/base/configmap-agenthost.yaml` and `k8s/base/sandbox-template-agenthost.yaml`
use `agenthost-config`, and the production overlay patches that name for
mutual TLS (mTLS). `scripts/azure/lib/kustomize.mjs` inventories that fixed
name; `scripts/azure/tests/deploy-render.test.mjs` exercises the overlay
render and its references. Reuse the render-and-inspect test pattern, not
the 0.x name or its fixed-name overlay wiring.

## Revision and reference contract

1. Keep `agenthost-runtime-v1` as the logical name in the source Kustomize
   bundle. Render and apply the existing target substitutions, model-binding,
   provider and mTLS overlays, preserved live settings where applicable, image
   tuple and Configure settings, and the selected egress preparation. The
   legacy egress step stamps the network policy; canonical egress derives
   Environment settings and returns a filtered resource list. Finalize the
   returned list, not its input. Preserve the current order and effect of each
   overlay.
2. Finalize once per rendered candidate after those steps and before canonical
   replay, admission checks, workload digests, or writes use the bundle.
   Require one immutable logical AgentHost ConfigMap in `agentweaver` with valid
   `appsettings.json`. Name it `agenthost-runtime-v1-<first32>.<last32>`, using
   the first and last 32 lowercase hexadecimal digits of the SHA-256 digest.
   The dot keeps both labels within the existing
   [Sandbox provider's 63-character DNS label limit](../../packages/Agentweaver.Providers.Sandbox.AgentSandbox/AgentSandboxOptions.cs).
   Take the SHA-256 of the UTF-8 JSON array
   `[dataEntries, binaryDataEntries]`. Each entry list contains `[key, value]`
   pairs sorted by ordinal key; absent sections equal empty sections. Use the
   exact string values, including the final bytes of `appsettings.json` and
   the base64 strings in `binaryData`. Reuse the existing sorted-entry and
   Node SHA-256 pattern in `immutable-runtime-config-maps.mjs`; keep the
   existing replacement digests unchanged. Exclude the map name, other
   metadata, and all referring resources. The name is not an input to the
   AgentHost file. Equal final data gives the same name; changed data gives
   a new name. A hash of final data, rather than a Kustomize generator hash,
   covers mutations that occur after `kubectl kustomize`.
3. Move the rendered
   `Environment__Sandbox__AgentSandbox__AgentHost__ConfigurationMapName`
   setting from `environment-runtime-config` to a literal `env` entry on the
   `environment` Deployment container. Set it to the revision name and
   replace any preserved value for that key. Put the name in the same Pod
   template as the image, platform and compressed byte count. A new revision
   changes the Environment template even for a settings-only release;
   later name changes affect the Deployment template, not
   `environment-runtime-config`. The existing Environment and Sandbox code uses that
   setting for the endpoint `get` and the Pod mount. No runtime code changes.
4. Resolve the **active** map by reading the live Environment Deployment's
   literal setting, or the setting in the live `environment-runtime-config`
   for a legacy Deployment. Validate the namespace, name and immutability.
   For a revision name, check that the name matches the data hash.
   Use the active map for bring-your-own-key (BYOK) binding preservation,
   mTLS preservation and the older-deployer mTLS guard in
   [`deploy-from-commit.mjs`](../../scripts/release/deploy-from-commit.mjs).
   Use the **desired** revision for create, admission and handoff readback.
   Never infer the active map from a list of retained maps or from the
   desired name. For a fresh install, there is no active map. For an
   interrupted Environment map replacement with the existing restore marker
   and a legacy template, use the legacy name if the Environment map is
   absent. Reject malformed references or a missing active map on an
   established installation rather than skipping preservation validation.

## Deployment, access and recovery

- **Create before activation.** In
  [`deploy-kustomize.mjs`](../../scripts/release/deploy-kustomize.mjs), remove
  AgentHost from both the global and Environment-specific same-name
  replacement sets. Keep the existing replacement rules for Environment,
  Orchestrator, Projects & Config and Gateway. Validate the desired revision
  by exact name: create when absent; reuse when its immutable data matches;
  stop on differing data, unexpected identity or a mutable object. If create
  races with another creator, re-read and require the same match. Report the
  name and mismatch, not the settings. Never delete or overwrite a map to
  resolve a revision-name conflict. Create and read back the revision before
  applying or restoring any Environment Deployment that selects it, including
  first install and guarded owner preparation. Exclude the prepared map from
  the later general workload apply. The first rollout leaves the legacy map
  in place; later rollouts leave prior revisions in place.
- **Keep the named permission.** Use the namespaced Environment Role and
  RoleBinding in the [proposed Sandbox permissions](../../deploy/k8s/proposed/environment-agent-sandbox-rbac.yaml)
  as the template for the named `configmaps` `get` rule. Keep the full
  proposal outside the active bundle. The canonical installer owns a
  different Role for network-policy list access; keep those rules separate.
  On both execute paths, reuse the existing apply-and-verify pattern for
  the named grant. After the namespace exists and the revision is final,
  an already authorized installer updates just that rule. On a fresh
  install, create the narrow Role and binding if absent; leave other
  privileges to the existing setup. Keep unrelated preflight checks in
  place. Move the AgentHost `get` check out of the early preflight and
  verify effective access to the desired name before Environment activation.
  Reuse an administrator-installed grant that already matches the current
  rollout. If a change is needed and the installer lacks authority, use the
  existing administrator path and report the exact names needed. Grant the
  desired name and keep the prior name while any old Environment Pod still
  uses it, including on retry. Remove the prior grant after those Pods stop. The
  steady-state rule names just the current revision. Retained AgentHost Pods
  keep their mounts without that Environment grant.
- **Keep template and settings together.** Moving the setting out of
  `environment-runtime-config` changes that map once. If that map requires
  guarded replacement, use the existing stop, cache-wait and recovery marker.
  For every guarded Environment map replacement paired with a changed
  AgentHost revision, keep Environment stopped through successful replacement,
  failure and retry until the candidate template is applied. For example,
  later mTLS enablement must not start the old template with new certificate
  paths and no matching mounts. Restore replicas with the candidate template
  and keep the Environment-before-Orchestrator rollout order. A template-only
  revision change uses the normal rollout. Retry a failed activation through
  the existing recovery path with the same candidate. Reuse a matching
  revision left by an earlier attempt.
  Leave the existing quota-preservation path in place: the approved target
  keeps `9Gi` memory quota and its autoscaler stays at minimum 2, maximum 3.
- **Keep guarded handoff checks.** Use the actual desired revision in
  candidate admission, owner preparation and final handoff reads. A handoff
  that requires matching maps without writes still fails if its revision is
  absent or different. Finish an open legacy `owners-ready` same-original
  handoff before cutover, using the pre-revision **operator checkout** at
  `bff61caa0a13f58e2f1ee308c310529f8dc35107`, which preserves the `9Gi` quota.
  `deploy-from-commit.mjs` loads the core-owner deployer from the operator
  checkout: selecting the old candidate alone does not select the old
  deployer. The final handoff reads the maps already prepared by that
  operation and leaves them unchanged.
  In the revision-aware deployer, reconstruct a legacy original render
  with its original name and Environment setting location for the recorded
  digest check and cross-version successor comparison. Finalize revision-aware
  original snapshots. In the comparison copy, normalize just the verified
  AgentHost image tuple and its derived name and references, including the
  legacy location of the Environment setting. Compare the rest of the
  settings unchanged. Bind actual names and references in the candidate
  workload digest. Keep the recorded digest and existing checks intact.
- **Roll back settings as a unit.** Use the revision-aware deployer with the
  prior approved image and settings. Reuse the corresponding map if it
  already exists and update the same named grant. Keep the existing
  schema-compatibility and owner rollback order. Do not use same-name
  delete/recreate or a Deployment-only undo to roll back across the legacy
  cutover.

## Implementation and acceptance

| Surface | Required behavior and regression |
| --- | --- |
| Render and overlays | Use late finalization in `deploy-kustomize.mjs`: legacy execute, canonical execute, canonical preview, and revision-aware core-owner renders. The preview names the data it actually returns; execute names its measured image tuple and final overlays. Keep the logical lookup in the pre-finalization image, model-binding (`model-bindings-overlay.mjs`), mTLS (`agenthost-mtls-overlay.mjs`), BYOK probe URL and egress helpers; pass the actual name or map object to post-finalization consumers. Exercise the copied Kustomize overlays and parsed manifest outputs, including the Web resources in the root bundle. Change the Host image and, independently, final settings through an overlay. Assert new names, exact data, the Environment reference and image tuple, and the named access rule. Pass a generated name through the existing `AgentSandboxOptions.Validate()` in the Environment provider tests. Render identical data again and vary metadata and key order; assert the name stays the same. |
| Deployment and authorization | Use `immutable-runtime-config-maps.mjs`, `deploy-kustomize.mjs`, `deploy-from-commit.mjs`, and the separate proposed Role template. In fake-cluster fixtures, assert the active map drives preservation, the desired map is created and read before activation, and old Host maps and Pods remain unchanged. On a fresh canonical install, create the namespace before applying the grant and verify effective `get` before activation. On upgrade and retry, keep access to both exact names until old Environment Pods stop; then keep the desired name alone. Deny the grant update and desired `get`; assert Environment does not activate. Exercise a same-name content mismatch and retry with a matching map. Assert no AgentHost delete commands and keep positive coverage for guarded replacements of the other maps. |
| Paired replacement recovery | Start from a revisioned deployment, enable mTLS so the Environment map and template both change, and inject a failure during activation after the map changes. Assert Environment stays stopped on failure and retry until the candidate template with its certificate mounts and new Host revision is applied. |
| Handoff | Exercise first install, selective deploy with AgentHost omitted, normal retry, guarded owner preparation, same-original handoff and successor comparison. Assert the before-activation order, the exact map read on the no-write handoff, legacy recorded digest compatibility and rejection of a non-image settings change. Keep the quota-preservation assertions. |
| One live workflow case | After deployment, run one new case on the approved non-production target with the exact native CLI apphost. Use the existing [workflow-generation procedure](../guide/testing.md#test-workflow-generation-through-the-gateway) and stay within the existing $5 GPT-5.4 allowance. Record the new Pod's revision name, matching runtime image and endpoint, Ready, workflow result, and cleanup for that case. Leave the retained runs from #3282 and #3290 in place. The case is runtime acceptance, separate from package or image publication and workload deployment. |

Use the existing behavioral fixtures in
`scripts/release/tests/{immutable-runtime-config-maps,deploy-from-commit,simple-workflows,environment-rbac,p0-runtime-configs,agenthost-mtls-overlay,canonical-egress-plan}.test.mjs`
and `scripts/azure/tests/session-material-composition.test.mjs` for directly
affected Kustomize assertions. The Node fixtures inspect Kubernetes objects,
permissions and write order. The live case exercises the new Pod on Kubernetes.

Update `deploy/k8s/README.md`, `releases/README.md`,
[Deploy to Azure](../guide/deploy-to-azure.md), the
[runtime configuration reference](../reference/runtime-configuration.md),
the [AgentHost architecture](../architecture/agenthost.md), the
[BYOK overlay guide](../guide/configure-byok-azure-openai.md) and the
[testing guide](../guide/testing.md) where they describe the fixed name,
cutover, grant, or runtime checks. Keep existing topology diagrams that do
not show this ConfigMap reference. Register this spec in
`docs/docs-source-map.json` with the implementation and use the drift report
to check the mapped Azure docs for real changes. `releases/foundation.json`
owns component versions; this deployment-tooling change uses one changeset
with empty frontmatter, not a component version bump.

Run the build/render and release checks from the repository root:

```powershell
npm run test:release
node --test scripts\azure\tests\session-material-composition.test.mjs
dotnet test tests\Agentweaver.Environment.Tests\Agentweaver.Environment.Tests.csproj --configuration Release --filter FullyQualifiedName~AgentSandboxProviderTests
npm run release:validate
npm run docs:build
npm run docs:check-links
npm run docs:check-drift -- --base origin/v1
npm run docs:check-diagrams
npm run docs:check-flagship-diagrams
npm run test:docs-diagrams
```

The [Configure-denial diagnostics proposal](./agenthost-configure-403-diagnostics.md)
tracks a separate concern. This change preserves the current Host decisions
and response codes.
