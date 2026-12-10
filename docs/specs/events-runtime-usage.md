# Specification: Enable Events usage routes for hard-budget model turns

**Status:** Proposed · **Accountable owner:** TeamInfra · [Issue #3303](https://github.com/sabbour/agentweaver/issues/3303)

## Problem and goal

The checked-in Agentweaver 1.x Events & Sessions runtime ConfigMap omits `EventsAndSessions__RuntimeUsage__Enabled`. Events does not register its native usage routes when the setting is absent or false. The Orchestrator needs the private `POST /internal/projects/{projectId}/runs/{runId}/usage/spend-evidence` route to enforce hard spend limits.

Without the route, Events returns HTTP 404 and the Orchestrator denies a hard-budget model turn with `runtime_spend_evidence_unavailable`. [Issue #3303](https://github.com/sabbour/agentweaver/issues/3303) records the actual workflow failure.

## Required behavior

- In `deploy/k8s/runtime-configs/events-and-sessions-runtime-config.json`, add `"EventsAndSessions__RuntimeUsage__Enabled": "true"` to `data`. The Events container must receive it from its existing `envFrom` reference. Keep the service default off when unset, and keep explicit false off.
- Register the existing native usage routes in the checked-in deployment. Preserve private HTTPS, native authentication and exact bound `ReadRunSelection` authority, the existing model bindings and their revision, and the hard-budget denial when spend evidence is unavailable. If the approved target uses a model-binding overlay, keep its existing bindings and rate card.
- Leave the retained runtime and historical records as they are. Do not replay the case, force cleanup, or backfill usage. #3304 owns the missing terminal no-send result and cleanup behavior; it is not a dependency. This repair adds no readiness guard.

## Rollout and recovery

Use the [exact-source deployment procedure](../../releases/README.md#deploy-an-exact-v1-source-commit) for a separately approved rollout. Events uses a **mutable, stable-name** ConfigMap, not the AgentHost revisioned ConfigMap pattern. The helper renders Kustomize, applies target settings and configured overlays, then hashes the sorted Events map data into the Events Pod template annotation `agentweaver.io/runtime-config-sha256`. Applying the bundle changes that template and rolls out new Pods. A manual map-only update does not refresh the process environment; the existing operator guide calls for an Events restart in that case.

After rollout, verify the applied Events config, matching Pod template digest, new Ready Pods, and the private spend-evidence response with an existing approved, authorized test fixture. Use the Events read path; do not create a project or run, or start a model turn for this check. If the route is missing, stop and compare the resolved map, Pod template, workload revision, and route result. Keep hard-budget denial in place; returning to the prior bundle restores the missing-route failure. A new paid workflow case needs explicit approval.

## Planned acceptance

| Check | Expected result |
| --- | --- |
| Render and resolve Events settings using the existing Kustomize composition and deploy-helper tests. Follow the Events container's `envFrom`, check that no explicit `env` overrides the flag, and exercise the configured model-binding overlay and digest stamp. | The resolved flag is `true` in the base and composed deployment. Removing it breaks the regression check; changing it changes the Events Pod template digest. Existing model-binding revision and overlay behavior remain intact. |
| In the existing Events test setup, pass resolved Events environment data through .NET configuration (`__` becomes `:`). Exercise the production startup route gate with the flag true, absent, and false. Use route metadata or the existing test HTTP host to check the exact POST spend-evidence route and GET run-usage route. | Both method/path pairs are registered and require authorization when true. Both are absent when unset or false. See the existing Events ledger and Orchestrator budget tests for the empty-ledger result and the denial when evidence is unavailable. No provider request is needed. |

**Planned commands — not run:**

```powershell
node --test scripts\azure\tests\session-material-composition.test.mjs scripts\azure\tests\events-runtime-profile.test.mjs
npm run test:release
dotnet test tests\Agentweaver.Identity.Broker.Tests\Agentweaver.Identity.Broker.Tests.csproj --configuration Release --filter FullyQualifiedName~NativeUsageRouteConfigurationTestsProductionGate
dotnet test tests\Agentweaver.Orchestrator.Core.Tests\Agentweaver.Orchestrator.Core.Tests.csproj --configuration Release --filter FullyQualifiedName~SpendBudgetAdmissionTests
npm run docs:build
npm run docs:check-links
npm run docs:check-drift -- --base origin/v1
npm run docs:check-diagrams
npm run docs:check-flagship-diagrams
npm run test:docs-diagrams
npm run release:validate
```

`NativeUsageRouteConfigurationTestsProductionGate` uses the existing production Events startup host and route gate. The composition test uses local Kustomize and Bicep. Deployment verification and a paid workflow case are separate from these checks.

## Documentation and release

Update `docs/reference/runtime-configuration.md` to distinguish the checked-in value from the code default. Update the Events paragraph in `docs/guide/deploy-to-azure.md` to distinguish the helper-driven rollout from a manual map-only update. Add the existing private spend-evidence route to the native usage table in `docs/reference/api.md`. Keep the existing service topology and diagrams.

Add a fresh `.changeset/*.md` with `"Agentweaver.EventsAndSessions": patch`. The release workflow consumes committed changesets. Keep image publication and workload rollout separate; do not edit component versions manually.

## Source and test references

- **Events:** `services/events-and-sessions/Agentweaver.EventsAndSessions/Program.cs:210,279–280,342–343`; `Usage/NativeUsageEndpoints.cs:237–250,335–391` in the same project. Enabling usage requires the existing `AgentHost:ModelBindingsRevision`. `tests/Agentweaver.Identity.Broker.Tests/CoordinationMessageIntegrationTests.cs:8190–8240` shows the Events startup fixture with the flag on or off; `tests/Agentweaver.EventsAndSessions.Tests/UsageLedgerPostgresTests.cs:520–523` covers zero spend for an empty ledger.
- **Budget:** `services/orchestrator/Agentweaver.Orchestrator/RuntimeUsageSourceOwner.cs:61`; `SpendBudgetExposureStore.cs:146–147,355–366` in the same project; `tests/Agentweaver.Orchestrator.Core.Tests/SpendBudgetAdmissionTests.cs:192–200`. `packages/Agentweaver.AgentRuntime/RuntimeActionHttpClient.cs:56–103` stops after authorization fails, before verification.
- **Deployment:** `deploy/k8s/kustomization.yaml:13`; `deploy/k8s/base/workloads/events-and-sessions-deployment.json:114–118`; `scripts/release/deploy-kustomize.mjs:5897–5924`; `scripts/release/model-bindings-overlay.mjs:207–241,261–273`; `scripts/azure/tests/session-material-composition.test.mjs:24–25,60–80,160,369`; `scripts/release/tests/simple-workflows.test.mjs:1367–1382`.
- **0.x prior art:** `origin/dev` at `fa1a8c5cf125acd82be92ed573b4f092826747cd`: `k8s/base/kustomization.yaml` supplies environment values through the production overlay; `apps/Agentweaver.Api/Infrastructure/AgentWeaverMetrics.cs:24` declares a token usage counter; `tests/Agentweaver.Tests/Observability/AgentHostTelemetryConfigurationTests.cs` checks telemetry registration and run correlation. The 0.x app, deployment, and test trees have no matching `RuntimeUsage` flag or `spend-evidence` route. Reuse the v1 Events rollout, not the 0.x telemetry pattern.
