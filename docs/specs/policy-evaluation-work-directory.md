# Specification: Run native policy evaluation on a read-only root

**Status:** Accepted for implementation.

For Agentweaver 1.x maintainers. Restore policy evaluation for the first
workflow-generation model turn on a standard installation.

## Problem and goals

Orchestrator reads the default Platform policy, but
`POST /internal/runtime/actions/authorize` returns HTTP 503 with
`runtime_native_policy_unavailable`. Artifact validation uses standard input.
Evaluation then creates a work directory under `/app`. The read-only root
blocks that write and the evaluator returns `native_evaluation_failed`.
Projects & Config uses the same pattern for its injected evaluator and its
direct Skill admission fallback.
Both [Orchestrator](../../deploy/k8s/base/workloads/orchestrator-deployment.json)
and [Projects & Config](../../deploy/k8s/base/workloads/projects-config-deployment.json)
run as user ID 1654 with a read-only root and an existing writable `/tmp` mount.

## Intended behavior and requirements

Use `Path.GetTempPath()` as the parent of each existing evaluator work root:

| Owner | Work root |
| --- | --- |
| [Orchestrator runtime registration](../../services/orchestrator/Agentweaver.Orchestrator/RuntimeRegistrationEndpoints.cs) | `runtime-native-policy-work` |
| [Projects & Config registration](../../services/projects-config/Agentweaver.Projects.Config/Program.cs) and [Skill admission fallback](../../services/projects-config/Agentweaver.Projects.Config/SkillAdmissionService.cs) | `acs-evaluation` |

On the shipped deployment this resolves under `/tmp`. Keep the
[evaluator's](../../packages/Agentweaver.Policy.Acs/NativeAcsPolicyEvaluator.cs)
unique directory per evaluation, recursive cleanup on exit, and fail-closed
cleanup error. This follows the 0.x [sandbox executor's temporary directory
pattern](https://github.com/sabbour/agentweaver/blob/fa1a8c5cf125acd82be92ed573b4f092826747cd/packages/Agentweaver.SandboxExec/MxcSandboxExecutor.cs).
The [0.x scratch tests](https://github.com/sabbour/agentweaver/blob/fa1a8c5cf125acd82be92ed573b4f092826747cd/tests/Agentweaver.Tests/SandboxDefenseAndRegressionTests.cs)
check the directory layout but do not execute the owner in a container.

## Contracts and boundaries

Keep the root read-only and the service user unprivileged. Reuse the existing
mount without new settings, permissions or services. Keep policy bytes,
current and accepted policy checks, authority, egress, budgets and admission
order unchanged. An Allow satisfies the policy check. The other authorization
checks still apply.

## Failure and recovery

The [policy gate](../../services/orchestrator/Agentweaver.Orchestrator/RuntimeNativePolicyGate.cs)
and [HTTP boundary](../../services/orchestrator/Agentweaver.Orchestrator/RuntimeActionEndpoints.cs)
keep explicit denial as HTTP 403 (`runtime_native_policy_denied`) and
evaluator failure as HTTP 503 (`runtime_native_policy_unavailable`). At the
existing 503 boundary, log the fixed evaluator diagnostic code and gate branch
when an evaluator error caused the response. Do not log policy content, input,
paths, raw exceptions or credentials. Keep the response body unchanged.

Treat the prior run's send outcome as indeterminate. Reconcile the prior run
and its pending cleanup separately. Do not infer admission absence from
missing usage or backfill no-send evidence.

## Acceptance and validation

| Criterion | How to verify | State |
| --- | --- | --- |
| A composed `model.turn` allows the default Platform policy and rejects a custom deny. | Adapt [runtime gate fixtures](../../tests/Agentweaver.Policy.Acs.Tests/RuntimeNativePolicyGateTests.cs) to use production registration without an injected evaluator. Use verified model facts and the image's pinned Open Policy Agent (OPA) executable. Assert a prepared authorization for the default and the exact policy denial for the custom policy. | Planned |
| Both Projects & Config construction paths work. | Exercise a real Skills-domain evaluation through the registered evaluator and, separately, the fallback without injection. Assert the decision and removal of the evaluation directory. | Planned |
| The test distinguishes an unwritable directory from a policy denial. | Run these checks against the exact published images on Linux amd64, with `--read-only`, `--user 1654` and `--tmpfs /tmp:rw,noexec,nosuid,nodev,uid=1654,gid=1654,mode=700`. A read-only test harness loads the service and native assets from `/app`, not copies from the test build. Restore each former root in a control build and assert `native_evaluation_failed` for its allow case. | Planned |
| Evaluator errors remain actionable. | Assert the unchanged 503, gate branch and `native_evaluation_failed` log field for a work-directory failure. Retain existing OPA failure, policy denial and authority coverage. | Planned |

Reuse the [read-only image check pattern](../../.github/workflows/v1-ci.yml)
and [ACS image probe](../../tests/Agentweaver.Acs.ImageProbe/Program.cs) assets.
The build-time probe uses a writable layer and runs a timeout script; do not
run that script from the `noexec` mount. The read-only check uses fixtures for
service dependencies and sends no model request. The approved installed
workflow remains a separate acceptance check; a new cluster or release gate
is outside this repair.

## Rollout and compatibility

No schema, API or policy migration. Add patch changesets for
`Agentweaver.Orchestrator` and `Agentweaver.Projects.Config`; the
[release runbook](../../releases/README.md) owns version updates, publication
and deployment. Update the [testing guide](../guide/testing.md) with the
read-only check. Keep the existing deployment diagram: the same services use
the same mounts. Use the pinned OPA suite and owner tests in the testing
guide and the [quickstart](../guide/quickstart.md) Release build
(`dotnet build Agentweaver.slnx --no-restore --configuration Release`).
Run `npm run docs:build`, `npm run docs:check-links`,
`npm run docs:check-drift -- --base origin/v1`, `npm run docs:check-diagrams`,
`npm run docs:check-flagship-diagrams`, `npm run test:docs-diagrams`, and
`npm run release:validate`.
Rollback does not require a migration, but the affected prior image restores
the same authorization failure. Keep enforcement enabled during recovery.
