# Preserve native policy validation in service containers

**Status:** Accepted for Agentweaver 1.x. Scope: Orchestrator and Projects & Config.

## Problem

Workflow generation stops before its first model request. Orchestrator returns HTTP `503` and logs `opa_unavailable` on the `model_use` branch. The job reports `workflow_generation_policy_read_failed`.

Both images start `dotnet` as process ID 1 (PID 1). The [shared validator](../../packages/Agentweaver.Policy.Acs/NativeAcsArtifactValidator.cs) calls .NET `Process.Start` for `opa parse`, then calls the native library, which starts its own Open Policy Agent (OPA) process. When .NET runs as PID 1, its child collector also collects the native child's exit status. The native wait returns `No child processes (os error 10)` and the validator classifies `opa_execution_error` as `OpaUnavailable`. The [deployed-image probe](https://github.com/sabbour/agentweaver/issues/3295#issuecomment-7553802129) captured this failure in Orchestrator three times with normal timeout and 500m CPU / 512 MiB.

[Orchestrator's runtime registration](../../services/orchestrator/Agentweaver.Orchestrator/RuntimeRegistrationEndpoints.cs) supplies the evaluator used by the [runtime policy gate](../../services/orchestrator/Agentweaver.Orchestrator/RuntimeNativePolicyGate.cs). [Projects & Config registration](../../services/projects-config/Agentweaver.Projects.Config/Program.cs), [policy endpoints](../../services/projects-config/Agentweaver.Projects.Config/NativeAcsPolicyEndpoints.cs), and [skill admission](../../services/projects-config/Agentweaver.Projects.Config/SkillAdmissionService.cs) reach the same validator. Environment uses static policy profile helpers. AgentHost runs a build-time OPA probe. Neither runs this validation sequence in service startup or request handling.

## Repair

Use Tini as the first process in both containers. Tini forwards signals to `dotnet`, returns its exit status, and collects the status of orphaned children. .NET runs as Tini's direct child. The native validator retains ownership of its own OPA child's exit status.

- Keep the pinned ASP.NET base image and `linux/amd64` target. Use the upstream [Tini v0.19.0 static AMD64 binary](https://github.com/krallin/tini/releases/download/v0.19.0/tini-static-amd64). The publisher's [SHA-256](https://github.com/krallin/tini/releases/download/v0.19.0/tini-static-amd64.sha256sum) matches the binary: `c5b0666b4cb676901f90dfcb37106783c5fe2077b04590973b885950611b30ee`. The binary is Linux x86-64 and has no dynamic interpreter.
- Put `# syntax=docker/dockerfile:1.6` or a later supported frontend directive on the first line of both Dockerfiles. In each final stage, before `USER`, use BuildKit `ADD --checksum=sha256:<digest> --chmod=0555` with that URL and digest to place the root-owned binary at `/usr/local/bin/tini`. A checksum mismatch stops the build.
- Use `ENTRYPOINT ["/usr/local/bin/tini", "--", "dotnet", "/app/Agentweaver.Orchestrator.dll"]` and `ENTRYPOINT ["/usr/local/bin/tini", "--", "dotnet", "/app/Agentweaver.Projects.Config.dll"]`, respectively. Keep the service command in the entrypoint so arguments supplied to the image still append to the service's arguments. Keep the existing user declarations and use Tini's default signal forwarding and exit status.
- Keep the read-only root, writable `/tmp`, process isolation, resource limits, OPA timeout, and permissions. Policy denials and validation errors still block protected actions. The fix changes image startup, not policy or API behavior.

Agentweaver 0.x (`v0.34.2`, `846f23e5d`; `origin/main`, `013ba5e12`) has no init package to reuse. Its service images use direct entrypoints, and its Sandbox keeps separate process namespaces. The [read-only root repair](https://github.com/sabbour/agentweaver/pull/3292) already covers the right services and file permissions. Its probe starts .NET under a shell, so it misses the PID 1 failure.

## Regression

Extend the [read-only probe](../../tests/Agentweaver.Acs.ReadOnlyPolicyProbe/Program.cs) with a test-only .NET startup hook. Build its project explicitly in the existing `v1-ci.yml` image job; `Agentweaver.slnx` omits it. Mount only the probe DLL, read-only, and set `DOTNET_STARTUP_HOOKS=/tests/Agentweaver.Acs.ReadOnlyPolicyProbe.dll`. Use the original image entrypoint in each comparison.

Implement a global `StartupHook` class with `public static void Initialize()`. Register the default assembly load context resolver for `/app` before calling methods that reference policy or service types. Read the appended `orchestrator` or `projects-config` argument from `Environment.GetCommandLineArgs()`. Keep separate, non-inlined service check methods so the compiler loads types for the selected service only. Use the policy and native assemblies from `/app`. Exit with the probe status before service startup.

| Check | Expected result |
| --- | --- |
| Original images and fixed images | Log PID 1, the .NET process ID and parent ID, the policy hash, and the result. Run the real `ValidateComposed` on `NativeAcsUnifiedPolicyProfile.DefaultPlatformPolicyArtifact` with the image's OPA. This call performs the .NET parse and native validation in order. Expect .NET at PID 1 and `OpaUnavailable` in the original images. On `OpaUnavailable`, rerun native `ArtifactValidator.Validate` with the same policy inputs. Record `opa_execution_error` and `No child processes (os error 10)` (`ECHILD`) as diagnostics from that separate call. The first call returns the dependency classification. Expect Tini at PID 1, .NET as its direct child, and valid canonical policy with no dependency failure in the fixed images. Log validation before checking process layout. |
| Read-only policy behavior | After canonical validation succeeds, run all existing service checks for allow, deny, temporary-directory cleanup and the unwritable `/app` failure. Keep the test on UID/GID `1654:1654` without network access or Linux capabilities. |
| Signal and status | Pass `signal` after the service argument to select this mode. Register the .NET `SIGTERM` handler before printing `policy-probe-ready`. In the callback, set `PosixSignalContext.Cancel = true` before printing `policy-probe-sigterm`. Send `docker kill --signal=TERM` after readiness. Require the receipt marker and the value `23` printed by `docker wait`. The Docker command's own exit status reports whether the wait succeeded, not the container's exit status. |

Print `policy-probe-complete` when the probe reaches the end of the selected check, including the diagnostic rerun on the original image. Return zero for fixed-image validation only when the expected process layout and all policy checks pass. Require the completion marker as well. Run the fixed-image checks in the existing image job after the pinned OPA download. Save original and fixed logs separately by service and image ID. Include the container ID, result, markers, and container exit status.

### Commands

Run from the repository root in Bash on Linux. Use the locked .NET SDK and the pinned OPA download and checksum from [image CI](../../.github/workflows/v1-ci.yml). After implementation, build both unpublished images and run the probe through their entrypoints:

```bash
set -euo pipefail
dotnet build tests/Agentweaver.Acs.ReadOnlyPolicyProbe/Agentweaver.Acs.ReadOnlyPolicyProbe.csproj \
  --configuration Release --output artifacts/readonly-probe
mkdir -p artifacts/policy-init
for service in orchestrator projects-config; do (
  case "$service" in
    orchestrator) app=Agentweaver.Orchestrator ;;
    projects-config) app=Agentweaver.Projects.Config ;;
  esac
  evidence="artifacts/policy-init/$service-fixed"
  docker buildx build --load --platform linux/amd64 \
    -f "services/$service/$app/Dockerfile" -t "agentweaver-$service:policy-init" .
  image=$(docker image inspect --format '{{.Id}}' "agentweaver-$service:policy-init")
  printf '%s\n' "$image" > "$evidence.image-id"
  id=
  trap 'if [ -n "$id" ]; then
    if [ ! -s "$evidence.log" ]; then
      timeout 30s docker logs "$id" > "$evidence.log" 2>&1 || true
    fi
    docker rm -f "$id" >/dev/null
  fi' EXIT
  trap 'exit 130' INT
  trap 'exit 143' TERM
  id=$(docker create --platform linux/amd64 --network none --read-only \
    --user 1654:1654 --cap-drop ALL --security-opt no-new-privileges \
    --tmpfs /tmp:rw,noexec,nosuid,nodev \
    --mount "type=bind,source=$PWD/artifacts/readonly-probe/Agentweaver.Acs.ReadOnlyPolicyProbe.dll,target=/tests/Agentweaver.Acs.ReadOnlyPolicyProbe.dll,readonly" \
    -e DOTNET_STARTUP_HOOKS=/tests/Agentweaver.Acs.ReadOnlyPolicyProbe.dll \
    "$image" "$service")
  printf '%s\n' "$id" > "$evidence.container-id"
  timeout 30s docker start "$id" >/dev/null
  timeout 60s docker wait "$id" > "$evidence.status"
  timeout 30s docker logs "$id" > "$evidence.log" 2>&1
  grep -Fx 'policy-probe-complete' "$evidence.log"
  test "$(cat "$evidence.status")" = 0
); done
```

Repeat at the original source revision with `:policy-init-original` tags and the same hook binary and run options. Write to `*-original.*`. Check the completion marker, original process layout, expected policy failure, and nonzero container status.

For the signal check, create a separate fixed-image container with `signal` after the service argument. Use the same ID capture, cleanup trap, and separate evidence files. Poll `timeout 2s docker logs "$id"` for `policy-probe-ready` with a 30-second deadline. Send `timeout 30s docker kill --signal=TERM "$id"`, then use `timeout 30s docker wait "$id"` and capture the logs. Check both signal and completion markers and compare the printed status to `23`. The trap force-removes the captured container ID on success, error, or timeout.

Run the [focused gate suite](../guide/testing.md#test-native-policy-evaluation-on-a-read-only-root) on Linux and the existing [docs checks](../../.github/workflows/v1-docs-ci.yml) and [release checks](../../releases/README.md). Set `ACS_OPA_PATH` to the absolute path of the pinned binary for the gate suite. With locked Node.js dependencies in place:

```bash
dotnet test tests/Agentweaver.Policy.Acs.Tests/Agentweaver.Policy.Acs.Tests.csproj \
  --configuration Release --filter 'FullyQualifiedName~RuntimeNativePolicyGateTests'
node --test scripts/ci/tests/v1-ci.test.mjs
npm run docs:render-diagrams -- --spec v1-azure-foundation
npm run docs:build
npm run docs:check-links
npm run docs:check-drift -- --base origin/v1
npm run test:docs-diagrams
npm run docs:check-diagrams
npm run docs:check-flagship-diagrams
npm run release:validate
```

## Implementation files and rollback

| File | Change |
| --- | --- |
| `services/orchestrator/Agentweaver.Orchestrator/Dockerfile`, `services/projects-config/Agentweaver.Projects.Config/Dockerfile` | Add the pinned init and start the existing app through it. Keep the build-time image probes. |
| `tests/Agentweaver.Acs.ReadOnlyPolicyProbe/Program.cs` | Expose the existing probe to the startup hook. Add canonical validation and the signal check. |
| `.github/workflows/v1-ci.yml` | Build the probe project and run both images in the existing image validation job. |
| `docs/guide/testing.md`, `docs/deep-dive/infra-deployment.md` | Replace the shell-based test instructions and explain the container process behavior. |
| `docs/docs-source-map.json` | Keep the Orchestrator Dockerfile in the existing `ACS Linux image assets` rule. Add a separate rule for the two service Dockerfiles and read-only probe, mapped to the testing guide and infrastructure deep dive. |
| `docs/architecture/azure.md`, `docs/diagrams/src/flagship/v1-azure-foundation.json` | Add the pinned init for the two images to the existing Azure page and `image-receipt` card label and alt text. Keep the existing topology. Update both card label definitions in the diagram source. |
| `docs/diagrams/drawio/generated/flagship/v1-azure-foundation.drawio`, `docs/diagrams/flagship/v1-azure-foundation.png`, `docs/diagrams/flagship/v1-azure-foundation.hash.txt` | Regenerate the existing Azure diagram outputs. |
| `.changeset/3299-native-policy-container-init.md` | Add patch entries for `"Agentweaver.Orchestrator"` and `"Agentweaver.Projects.Config"`. Leave manifest versions to the existing changeset workflow. |

There is no data migration. To reverse the source repair, revert the two entrypoint changes with their probe and documentation changes. If an approved rollout must be reversed, restore the prior image digests using the existing deployment procedure. Those images restore the original PID 1 failure.
