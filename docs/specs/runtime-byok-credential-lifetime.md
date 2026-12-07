# Specification: Extend BYOK model-session credential lifetime to ten minutes

**Status:** Implemented in source.

This specification covers the `SecretRedemptionRequest` contract, the Azure Key
Vault adapter (`AzureKeyVaultSecretRedemption`), and the Identity Broker
(`RuntimeGrantAuthority`) for `ModelSession` credential redemptions.

## Problem and goals

Identity Broker redeems a BYOK (bring your own key) model credential during
runtime activation. The Copilot SDK copies that key when it constructs the
session and does not refresh it in place. While the runtime Observe credential
lifetime is ten minutes, the Azure Key Vault adapter previously capped every
redeemed credential at five minutes, causing `runtime_credential_unavailable`
after 300 seconds on idle or active BYOK sessions.

The goal is to allow verified BYOK `ModelSession` redemptions to use up to ten
minutes of credential lifetime without changing the five-minute default for
Hosted Copilot, source control, or `/secrets/redeem` callers.

## Non-goals

- Do not change Hosted Copilot, source-control, or `/secrets/redeem` lifetimes;
  they remain capped at five minutes.
- Do not add a public HTTP field, ConfigMap setting, feature flag, background
  timer, database schema change, or Copilot SDK token-renewal mechanism.
- Do not bypass pre-grant or post-grant verification, pin checks, fencing,
  revocation, or actor and registration validity checks.

## Intended behavior and requirements

1. **`SecretRedemptionRequest` (`Agentweaver.Abstractions`)** keeps its existing
   three-argument constructor `(SecretRef secret, string purpose, string runId)`
   and adds an optional init-only property `TimeSpan? MaximumLifetime { get; init; }`.
2. **`AzureKeyVaultSecretRedemption` (`Agentweaver.Secrets.AzureKeyVault`)**
   exposes `MaximumCredentialLifetime` (10 minutes) and keeps its 5-minute
   default when `MaximumLifetime` is `null`. When `MaximumLifetime` is set, the
   adapter requires a value in `(0, 10m]` before calling Azure Key Vault and
   caps the issued `SecretCredential` at the earlier of `now + requestedLifetime`
   and the vault secret's `ExpiresOn`. Vault secrets with `ExpiresOn <= now`
   continue to fail with `AzureKeyVaultSecretFailure.InvalidValue`.
3. **`RuntimeGrantAuthority.RedeemModelCredentialAsync` (`Agentweaver.Identity.Broker`)**
   sets `MaximumLifetime = min(10m, receipt.ExpiresAt - now)` only when
   `binding.ModelSourceMode == ModelSourceMode.Byok`, covering both the default
   Existing vault path and the dedicated BYOK vault path. `HostedCopilot`
   redemptions leave `MaximumLifetime` unset (`null`).
4. **`POST /secrets/redeem` (`SecretRedemptionEndpoints`)** rejects unmapped
   JSON fields via `JsonUnmappedMemberHandling.Disallow` and constructs
   `SecretRedemptionRequest` with `MaximumLifetime = null`.

## Contracts and boundaries

| Component | Change | Boundary preserved |
| --- | --- | --- |
| `Agentweaver.Abstractions` | Add `TimeSpan? MaximumLifetime { get; init; }` on `SecretRedemptionRequest` | Three-argument constructor unchanged |
| `Agentweaver.Secrets.AzureKeyVault` | Enforce `(0, 10m]` before vault access; default remains 5 minutes | Earlier `ExpiresOn` and `ExpiresOn <= now` checks unchanged |
| `Agentweaver.Identity.Broker` | Pass `min(10m, receipt.ExpiresAt - now)` for verified BYOK `ModelSession` | Pre/post verification, pin, revocation, and `/secrets/redeem` disallow rules unchanged |

## Failure and recovery

- If `MaximumLifetime` is `<= TimeSpan.Zero` or `> 10m`,
  `AzureKeyVaultSecretRedemption.RedeemAsync` throws
  `ArgumentOutOfRangeException` before calling Azure Key Vault.
- In `RuntimeGrantAuthority.RedeemModelCredentialAsync`, if
  `receipt.ExpiresAt - now <= TimeSpan.Zero` after verification for a BYOK
  grant, the Broker throws `Denied("runtime_model_grant_stale")` without
  calling the secret backend.
- If the grant is revoked or altered during backend redemption,
  `AuthorizedSecretRedemption` invalidates the acquired `SecretCredential` and
  denies the request.

## Acceptance and validation

| Criterion | How to verify | State or evidence |
| --- | --- | --- |
| `SecretRedemptionRequest` keeps 3-arg constructor and defaults `MaximumLifetime` to `null` | `SecretContractsTests.RequestRequiresExplicitReferenceAndBoundedIdentifiers` | Passed in Release (`Agentweaver.Providers.Tests`) |
| Key Vault adapter keeps 5m default, honors `(0, 10m]`, rejects out-of-range before vault access, and honors earlier/equal `ExpiresOn` | `AzureKeyVaultSecretRedemptionTests.HonorsExplicitMaximumLifetimeUpToTenMinutesAndRejectsOutOfRangeBeforeVaultAccess` | Passed in Release (`Agentweaver.Secrets.AzureKeyVault.Tests`) |
| Public `/secrets/redeem` rejects `maximumLifetime` override and passes `null` | `IdentitySecretRedemptionEndpointTests.Redeem_RejectsMaximumLifetimeOverrideInPublicRequest` | Passed in Release (`Agentweaver.Identity.Broker.Tests`) |
| Broker requests 10m on both Existing and BYOK vaults, narrows to remaining grant time, preserves `runtime_model_grant_stale`, and invalidates on post-check revocation | `RuntimeGrantPersistenceTests.ByokModelCredentialUsesUpToTenMinutesOnBothVaultPathsAndPreservesStaleAndRevokedChecks` | Passed in Release (`Agentweaver.Identity.Broker.Tests`) |
| Deployed BYOK run stays Ready past 310s across Pod, Portal, and native CLI, followed by cleanup | Live no-send BYOK QA run | Not run; required in subsequent QA |

## Rollout and compatibility

This change requires no database migration, no ConfigMap update, no Copilot SDK
update, and no changes to existing client callers.
