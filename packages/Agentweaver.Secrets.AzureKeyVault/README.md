# Azure Key Vault Secrets adapter (0.0.0)

`Agentweaver.Secrets.AzureKeyVault` implements the provider-neutral
`ISecretRedemption` contract for the **trusted Identity/control-plane singleton**.
Configure a root HTTPS Azure Key Vault URI in `AzureKeyVaultConfiguration`, then
construct `AzureKeyVaultSecretRedemption` with either an injected `SecretClient`
targeting that vault or an injected `TokenCredential`. For AKS host composition,
call `AzureKeyVaultSecretRedemption.CreateWithWorkloadIdentity(configuration,
identityOptions, clientOptions)` with native `WorkloadIdentityCredentialOptions`
whose `TenantId`, `ClientId`, and absolute `TokenFilePath` are all explicitly set.
The host obtains these settings from its trusted deployment configuration and
mounts the projected service-account token file; do not embed the assertion in
options, source, descriptors or logs. For example:

```csharp
var options = new WorkloadIdentityCredentialOptions
{
    TenantId = tenantId,
    ClientId = clientId,
    TokenFilePath = projectedTokenFilePath,
};
using var redemption = AzureKeyVaultSecretRedemption.CreateWithWorkloadIdentity(
    new AzureKeyVaultConfiguration(vaultUri), options);
```

This composition does not use `DefaultAzureCredential`, a developer/CLI identity,
or a client secret; it provides no fallback. Construction validates configuration but does not
acquire a token. The Azure SDK handles acquisition, caching and projected-file
refresh when a credential is needed; it does not guarantee immediate refresh at
file replacement or authorize the caller. An unavailable file or rejected
exchange produces a typed, safe failure instead of exposing identity assertions
or raw server error bodies. Failed identity POST responses are replaced with a
fixed error body before Azure Identity can emit its own diagnostics; the HTTP
status is retained. This guards against an authority echoing the projected
assertion in an OAuth error, even when HTTP content logging is disabled. The
library does not require a connection string.
It supports Azure public, US Government and China vault DNS suffixes and validates
the vault name.
When injecting an existing `SecretClient`, its host must leave Azure SDK response
content logging disabled; the adapter cannot inspect an already constructed
client's diagnostic options. Credential-construction rejects options that enable
Key Vault response content logging; the workload-identity path also rejects
identity assertion content logging.

The request's `SecretRef.Id` is the Key Vault secret name and its `Version` is
passed to `GetSecretAsync` without a latest-version fallback. The SDK returns
text values; an application storing encoded bytes is responsible for encoding
and decoding them outside this adapter. A returned `SecretCredential` expires
after at most five minutes by default, or up to ten minutes when an internal
caller sets `MaximumLifetime` on `SecretRedemptionRequest` within `(0, 10m]`,
and always ends earlier if the vault secret expires. Disposing the adapter
invalidates its outstanding credentials; the injected SDK client and credential
remain owned by the host. Never log or persist `GetValue()` results.

**Trust boundary:** The adapter consumes `Purpose` and `RunId` as part of the
contract but does not authorize either. A trusted caller must validate the run,
purpose and access rights before calling it and again when refreshing a
credential. Do not register this adapter in sandboxes or project-selected
providers, place values in provider descriptors, bindings, databases, workspace
files or snapshots, or enable Azure SDK content logging for secrets. This
library does not implement Identity, OAuth, a credential-delivery service, or
cloud deployment.

## Protected version writes

`ISecretVersionWriter` creates one protected credential version for a trusted lifecycle owner.
`AzureKeyVaultSecretVersionWriter` implements this contract with the native Azure SDK.
Its constructor requires explicit vault configuration and a host-owned `TokenCredential`.
It rejects content logging and automatic retries.

The writer calls `SetSecretAsync` once, then reads the exact returned version with `GetSecretAsync`.
It compares the secret name, version, enabled state, expiry, and value before returning a `SecretRef`.
It rejects a stored expiry that exceeds a credential lifetime shortened during either native call.
The value comparison uses SHA-256 hashes and a constant-time comparison.
The writer returns no credential value.
The existing redemption adapter reads this reference without a latest-version fallback.

Key Vault version creation does not compare-and-swap the connection record.
The lifecycle owner must claim its PostgreSQL revision before an upstream token rotation.
The owner must revalidate authority after the write, then conditionally publish the exact reference.
An uncertain write or a failed read does not establish a connected state.
The writer never deletes an attempt version.
Cleanup requires separate authorization.

The deployed principal requires secret SET and exact-version GET rights at the configured vault scope.
The existing Key Vault Secrets User role remains read-only.
This library change grants no Azure permission and changes no role assignment.
The adapter defines no default Secrets Officer role and assumes no secret-name
prefix scope.
A host must handle unavailable writer configuration or denied permission before SDK session creation.

Run its no-account transport tests with
`dotnet test tests\Agentweaver.Secrets.AzureKeyVault.Tests\Agentweaver.Secrets.AzureKeyVault.Tests.csproj --no-build --no-restore --configuration Release`
after the root README's locked restore and Release build. They use the actual
Azure SDK HTTP pipelines through in-memory handlers and generated nonsensitive
projected token files; injected-credential cases use a fake token credential.
Live workload identity, vault permissions and network access require a future
deployed-service integration test.
