# Specification: Keep runtime observation available during the Sandbox lease

**Status:** Implemented in source.

This change applies to the standard Kubernetes and Azure configurations.

## Problem and goals

The Identity Broker gives AgentHost an Observe credential before the SDK session
starts. The standard two-minute limit runs during startup. It can end observation
soon after the session becomes Ready, even while the Sandbox lease and the
caller's authority are still current.

## Intended behavior and requirements

Set the standard Observe credential limit to ten minutes, the same as the
Sandbox lease. The Broker still uses the earliest of the configured limit, the
registration expiry, and the caller's access-token expiry. The Kubernetes
manifest and Azure setup must use the same value.

Do not change the Bootstrap or model credential lifetime, the Sandbox lease,
ownership checks, revocation, or credential rotation. The change does not extend
credentials already issued.

## Acceptance and validation

| Criterion | How to verify |
| --- | --- |
| The standard configuration keeps observation valid past two minutes when the other authority is current, and enforces the 10-minute configured cap independently. | Verified by `p0-runtime-configs.test.mjs`, `identity-broker-runtime.test.mjs`, `identity-broker-provider-setup.test.mjs`, `RuntimeCredentialEndpointTests`, and `RuntimeGrantPersistenceTests.StandardObserveLifetimeRemainsValidPastTwoMinutesAndHonorsShorterActorOrRegistrationCaps` with `StorageClock` (registration at 12 minutes, actor at 15 minutes). |
| A shorter caller or registration lifetime still takes precedence. | Verified by `RuntimeGrantPersistenceTests.StandardObserveLifetimeRemainsValidPastTwoMinutesAndHonorsShorterActorOrRegistrationCaps` with `StorageClock` and `RuntimeCredentialEndpointTests`. |
| The deployed runtime stays Ready past the old two-minute limit. | On a fresh disposable run, observe the same run through both the native command line and the signed-in Portal for more than 120 seconds after observed Activate completion (which occurs after issuance) without sending a model request. Record safe UTC timestamps for Activate completion and post-120s CLI/Portal Ready observations without reading secrets. Verify cleanup. |

## Rollout and compatibility

The base `identity-broker-runtime-config-v4` ConfigMap is immutable, and a
provider-managed cluster points `Deployment/identity-broker` to a separate
hash-named immutable map (such as `identity-broker-runtime-config-v4-57803f0f55044cf8`
with `00:02:00`).

1. Save `$ExpectedSourceConfigMap` and `$ExpectedSourceFingerprint` from
   `Deployment/identity-broker` before changing the cluster.
2. Replace the base `identity-broker-runtime-config-v4` ConfigMap with the
   [stop-and-replace procedure](../guide/deploy-to-azure.md#replace-an-immutable-runtime-configmap).
3. On a provider-managed Broker, run `node scripts/azure/deploy.mjs --identity-broker-provider-mode migrate`
   with the saved `$ExpectedSourceConfigMap` and `$ExpectedSourceFingerprint`
   and fresh resource versions to create the new `00:10:00` immutable provider
   map, switch `Deployment/identity-broker` while preserving existing provider
   settings and `SecretKeyRef`, and retain the old map for rollback.
4. Run the release deployment. The deployment guard keeps strict base and
   provider map validation and rejects an un-migrated `00:02:00` active map.
