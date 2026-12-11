# Specification: Microsoft.Bcl.Cryptography package pin for OpenIddict services

**Status:** Accepted for Agentweaver 1.x.

This specification covers the NuGet package pin for `Microsoft.Bcl.Cryptography` across Agentweaver 1.x `.NET` services, tests, and tools.

## Problem and goals

`OpenIddict.*` `7.7.1` depends transitively on `Microsoft.IdentityModel.Tokens` `8.19.2`, which resolves `Microsoft.Bcl.Cryptography` `10.0.2`. Advisory `GHSA-jhxf-6qff-p2jg` (`CVE-2026-128145`) flags `Microsoft.Bcl.Cryptography` `>= 10.0.0, <= 10.0.15` with `NU1903` during NuGet restore, blocking native and `.NET` CI shards. The goal is to resolve `Microsoft.Bcl.Cryptography` `10.0.16` across all affected lockfiles without weakening NuGet auditing or upgrading unrelated packages.

## Non-goals

- Container base-image or `.NET` shared-framework runtime image vulnerability updates.
- Enabling Central Package Management (`Directory.Packages.props`) or injecting `Microsoft.Bcl.Cryptography` into `Directory.Build.props` for unrelated projects.
- Suppressing `NU1903`, `TreatWarningsAsErrors`, or `NoWarn`.

## Intended behavior and requirements

The six service projects that reference `OpenIddict.*` `7.7.1` pin `<PackageReference Include="Microsoft.Bcl.Cryptography" Version="10.0.16" />` directly:

- `services/agenthost/Agentweaver.AgentHost/Agentweaver.AgentHost.csproj`
- `services/events-and-sessions/Agentweaver.EventsAndSessions/Agentweaver.EventsAndSessions.csproj`
- `services/gateway/Agentweaver.Gateway/Agentweaver.Gateway.csproj`
- `services/identity/Agentweaver.Identity.Broker/Agentweaver.Identity.Broker.csproj`
- `services/mcp/Agentweaver.Mcp/Agentweaver.Mcp.csproj`
- `services/orchestrator/Agentweaver.Orchestrator/Agentweaver.Orchestrator.csproj`

Downstream test projects and `tools/P1PostgresInitializer` inherit `10.0.16` transitively via `ProjectReference` and update their lockfiles to `10.0.16`. Existing service boundaries and request order stay unchanged.

## Failure and recovery

NuGet auditing (`NU1903`), `TreatWarningsAsErrors=true`, and `--locked-mode` restore remain enforced. If `10.0.16` is unavailable or a lockfile drifts from its `.csproj`, `dotnet restore --locked-mode` fails before build or test execution. Recovery requires updating the pin to an available patched `10.0.x` version and regenerating the affected lockfiles with auditing enabled.

## Acceptance and validation

| Criterion | How to verify | State or evidence |
| --- | --- | --- |
| Whole-solution locked restore passes without `NU1903` | `dotnet restore Agentweaver.slnx --locked-mode` | Required before merge |
| Linux `x64` locked restores pass for affected `linux-x64` lockfiles | `dotnet restore ... --runtime linux-x64 --locked-mode -p:AgentweaverUseLinuxX64LockFile=true` | Required before merge |
| Release build and focused service tests pass | `dotnet build Agentweaver.slnx --no-restore --configuration Release` and `dotnet test` | Required before merge |
| Changeset coverage and release tests pass | `npm run release:validate` and `npm run test:release` | Required before merge |
