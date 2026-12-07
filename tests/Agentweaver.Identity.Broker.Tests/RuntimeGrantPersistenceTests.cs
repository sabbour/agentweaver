using Agentweaver.Abstractions;
using Agentweaver.AgentRuntime;
using Agentweaver.Identity;
using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;
using Xunit;

namespace Agentweaver.Identity.Broker.Tests;

// Storage tests isolate the owner boundary. They are not runtime-provenance acceptance.
[Collection("IdentityBrokerPostgres")]
public sealed class RuntimeGrantPersistenceTests(PostgresContainerFixture postgres)
{
    [Fact]
    public async Task GrantsConsumeExchangeRotateAndRevokeWithHashOnlyImmutableReceipts()
    {
        var connectionString = await postgres.CreateDatabaseAsync();
        var suffix = Guid.NewGuid().ToString("N");
        var runtimeRole = "runtime_" + suffix;
        var migrationRole = "migration_" + suffix;
        var password = Guid.NewGuid().ToString("N");
        await using var admin = new NpgsqlConnection(connectionString);
        await admin.OpenAsync();
        await using (var createRoles = new NpgsqlCommand($"""
            CREATE ROLE "{runtimeRole}" LOGIN PASSWORD '{password}'
              NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION NOINHERIT;
            CREATE ROLE "{migrationRole}" LOGIN PASSWORD '{password}'
              NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION NOINHERIT;
            CREATE SCHEMA identity_broker AUTHORIZATION "{migrationRole}";
            REVOKE ALL ON SCHEMA identity_broker FROM PUBLIC;
            GRANT USAGE ON SCHEMA identity_broker TO "{runtimeRole}";
            """, admin))
            await createRoles.ExecuteNonQueryAsync();
        await using (var migrationSource = NpgsqlDataSource.Create(
            new NpgsqlConnectionStringBuilder(connectionString)
            {
                Username = migrationRole,
                Password = password,
            }.ConnectionString))
            await IdentityBrokerMigrator.MigrateAsync(migrationSource, CreateOptions(migrationSource));
        Assert.True(await IdentityBrokerPostgresBootstrapCommand.ApplyRuntimeGrantsIfMigratedAsync(
            admin, runtimeRole, migrationRole));
        await using var dataSource = NpgsqlDataSource.Create(
            new NpgsqlConnectionStringBuilder(connectionString)
            {
                Username = runtimeRole,
                Password = password,
            }.ConnectionString);
        var options = CreateOptions(dataSource);
        await IdentityBrokerMigrator.VerifyMigrationsAppliedAsync(dataSource, options);
        await using (var connection = await dataSource.OpenConnectionAsync())
        await using (var principal = new NpgsqlCommand("""
            SELECT current_user = @runtime AND NOT rolsuper AND NOT rolcreatedb
              AND NOT rolcreaterole AND NOT rolinherit
            FROM pg_roles WHERE rolname = current_user
            """, connection))
        {
            principal.Parameters.AddWithValue("runtime", runtimeRole);
            Assert.Equal(true, await principal.ExecuteScalarAsync());
        }
        var owner = new StorageOwner();
        var delivery = new StorageDelivery();
        var actor = CreateActor();
        var policy = CreatePolicy();
        var configurationHash = new string('a', 64);
        var deliverOperation = Guid.NewGuid();
        var recoveryOperationId = Guid.NewGuid();
        RuntimeGrantReceipt sourceReceipt;
        string bootstrapValue;
        string sourceValue;
        string rotatedValue;
        await using (var db = new IdentityBrokerDbContext(options))
        {
            var authority = new RuntimeGrantAuthority(db, owner, delivery, policy, actor, TimeProvider.System);
            var delivered = await authority.DeliverBootstrapAsync(
                owner.Registration.RuntimeInstanceId, configurationHash, deliverOperation,
                CancellationToken.None, recoveryOperationId);
            Assert.Equal(delivered, await authority.DeliverBootstrapAsync(
                owner.Registration.RuntimeInstanceId, configurationHash, deliverOperation,
                CancellationToken.None, recoveryOperationId));
            Assert.Equal(1, delivery.Deliveries);
            Assert.Equal(recoveryOperationId, owner.LastCheckpointRecoveryOperationId);
            Assert.Equal(recoveryOperationId, delivery.LastCheckpointRecoveryOperationId);
            bootstrapValue = delivery.Credential!.GetValue();
            var bootstrap = Proof(delivered.GrantId, 1, RuntimeCredentialPurpose.Configure,
                owner.Registration.Binding.ConfigureEndpoint, delivery.Credential, owner, configurationHash,
                recoveryOperationId);
            await Assert.ThrowsAsync<RuntimeAuthorizationException>(() =>
                authority.VerifySourceAsync(bootstrap));
            var consumeOperation = Guid.NewGuid();
            var consumed = await authority.ConsumeBootstrapAsync(bootstrap, consumeOperation);
            Assert.Equal(RuntimeCredentialState.Consumed, consumed.State);
            Assert.Equal(2, consumed.Revision);
            Assert.Equal(consumed, await authority.ConsumeBootstrapAsync(bootstrap, consumeOperation));
            await Assert.ThrowsAsync<RuntimeAuthorizationException>(() =>
                authority.ConsumeBootstrapAsync(bootstrap, Guid.NewGuid()));
            await Assert.ThrowsAsync<RuntimeAuthorizationException>(() =>
                authority.ConsumeBootstrapAsync(
                    Proof(delivered.GrantId, 1, RuntimeCredentialPurpose.Configure,
                        owner.Registration.Binding.ConfigureEndpoint, delivery.Credential, owner,
                        new string('b', 64), recoveryOperationId),
                    consumeOperation));

            var exchangeOperation = Guid.NewGuid();
            var exchangeProof = Proof(delivered.GrantId, 2, RuntimeCredentialPurpose.Configure,
                owner.Registration.Binding.ConfigureEndpoint, delivery.Credential, owner, configurationHash,
                recoveryOperationId);
            var exchanged = await authority.ExchangeBootstrapAsync(exchangeProof, exchangeOperation);
            Assert.False(exchanged.IsReplay);
            Assert.NotNull(exchanged.Credential);
            sourceValue = exchanged.Credential.GetValue();
            Assert.NotEqual(bootstrapValue, sourceValue);
            var replayedExchange = await authority.ExchangeBootstrapAsync(exchangeProof, exchangeOperation);
            Assert.True(replayedExchange.IsReplay);
            Assert.Null(replayedExchange.Credential);
            Assert.Equal(exchanged.Receipt, replayedExchange.Receipt);
            var source = Proof(exchanged.Receipt.GrantId, 1, RuntimeCredentialPurpose.Observe,
                owner.Registration.Binding.ObservationEndpoint, exchanged.Credential, owner, configurationHash,
                recoveryOperationId);
            Assert.Equal(exchanged.Receipt, await authority.VerifySourceAsync(source));
            var rotateOperation = Guid.NewGuid();
            var rotated = await authority.RotateSourceAsync(source, rotateOperation);
            Assert.NotNull(rotated.Credential);
            rotatedValue = rotated.Credential.GetValue();
            Assert.NotEqual(sourceValue, rotatedValue);
            Assert.Equal(2, rotated.Receipt.Revision);
            await Assert.ThrowsAsync<RuntimeAuthorizationException>(() => authority.VerifySourceAsync(source));
            var repeatedRotation = await authority.RotateSourceAsync(source, rotateOperation);
            Assert.True(repeatedRotation.IsReplay);
            Assert.Null(repeatedRotation.Credential);
            Assert.Equal(rotated.Receipt, repeatedRotation.Receipt);
            var current = Proof(rotated.Receipt.GrantId, 2, RuntimeCredentialPurpose.Observe,
                owner.Registration.Binding.ObservationEndpoint, rotated.Credential, owner, configurationHash,
                recoveryOperationId);
            sourceReceipt = await authority.VerifySourceAsync(current);
            var revokeOperation = Guid.NewGuid();
            var revoked = await authority.RevokeAsync(current, revokeOperation);
            Assert.Equal(RuntimeCredentialState.Revoked, revoked.State);
            Assert.Equal(3, revoked.Revision);
            Assert.Equal(revoked, await authority.RevokeAsync(current, revokeOperation));
            await Assert.ThrowsAsync<RuntimeAuthorizationException>(() => authority.VerifySourceAsync(current));

        }

        await using var restarted = new IdentityBrokerDbContext(options);
        var revisions = await restarted.RuntimeGrantRevisions.AsNoTracking().ToArrayAsync();
        Assert.Equal(6, revisions.Length);
        var receipts = await restarted.RuntimeGrantOperationReceipts.AsNoTracking().ToArrayAsync();
        Assert.Equal(5, receipts.Length);
        foreach (var value in new[] { bootstrapValue, sourceValue, rotatedValue })
        {
            Assert.All(revisions, revision =>
            {
                Assert.DoesNotContain(value, revision.RegistrationJson);
                Assert.NotEqual(value, revision.VerifierHash);
            });
            Assert.All(receipts, receipt => Assert.DoesNotContain(value, receipt.ReceiptJson));
        }
        var immutableError = await Assert.ThrowsAsync<PostgresException>(() =>
            restarted.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE identity_broker.runtime_grant_revisions SET state = 2
                WHERE grant_id = {sourceReceipt.GrantId} AND revision = {1L}
                """));
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, immutableError.SqlState);
        var skippedRevision = await Assert.ThrowsAsync<PostgresException>(() =>
            restarted.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE identity_broker.runtime_grant_heads SET current_revision = 9
                WHERE grant_id = {sourceReceipt.GrantId}
                """));
        Assert.Contains("advance by one", skippedRevision.MessageText);
    }

    [Fact]
    public async Task ModelCredentialReceiptsScopeRedemptionWhenRuntimeGrantsShareOneSecret()
    {
        var connectionString = await postgres.CreateDatabaseAsync();
        await using var dataSource = NpgsqlDataSource.Create(connectionString);
        var options = CreateOptions(dataSource);
        await IdentityBrokerMigrator.MigrateAsync(dataSource, options);
        var now = TimeProvider.System.GetUtcNow();
        var secret = new SecretRef("model-api", "model-v1");
        var resolver = new RuntimeModelBindingsResolver("model-bindings-v1",
            new Dictionary<string, RuntimeModelBinding>
            {
                ["accepted-model-reference"] = new("controlled-model", ModelSourceMode.Byok,
                    new RuntimeByokProvider("openai", new Uri("https://byok.test/v1"), "responses"))
                {
                    SupportedReasoningEfforts = ["low", "medium", "high", "xhigh"]
                }
            });
        var modelPin = resolver.Pin("accepted-model-reference", ModelSourceMode.Byok);
        var registration = new StorageOwner().Registration;
        RuntimeRegistration ForRuntime(string sessionId) => registration with
        {
            RuntimeInstanceId = Guid.NewGuid(),
            Binding = registration.Binding with
            {
                SessionId = sessionId,
                ModelSelectionReference = "accepted-model-reference",
                ModelSourceMode = ModelSourceMode.Byok,
                ModelBindingPin = modelPin,
                ModelCredentialReference = secret
            },
            ExpiresAt = now.AddMinutes(4)
        };
        var firstRegistration = ForRuntime("model-session-one");
        var secondRegistration = ForRuntime("model-session-two");
        var owner = new MultipleStorageOwner(firstRegistration, secondRegistration);
        var actor = CreateActor();
        var backend = new TrackingSecretRedemption(now.AddMinutes(3));
        await using var db = new IdentityBrokerDbContext(options);
        var authority = new RuntimeGrantAuthority(
            db, owner, new StorageDelivery(), CreatePolicy(), actor, TimeProvider.System);
        var checkpointRecoveryOperationId = Guid.NewGuid();
        var first = await authority.IssueModelCredentialGrantAsync(
            firstRegistration.RuntimeInstanceId, Guid.NewGuid(), CancellationToken.None,
            checkpointRecoveryOperationId);
        Assert.Equal(checkpointRecoveryOperationId, first.CheckpointRecoveryOperationId);
        Assert.Equal(checkpointRecoveryOperationId, owner.LastCheckpointRecoveryOperationId);
        var second = await authority.IssueModelCredentialGrantAsync(
            secondRegistration.RuntimeInstanceId, Guid.NewGuid());

        var identityAuthority = new IdentityGrantAuthority(db, TimeProvider.System);
        var request = new SecretRedemptionRequest(secret, RuntimeSecretPurposes.ModelSession, "run");
        var trustedActor = new TrustedActorContext(
            firstRegistration.Binding.ActorId, firstRegistration.Binding.ProjectId, firstRegistration.Binding.RunId);
        var matchingGrants = await identityAuthority.FindGrantsAsync(
            trustedActor, request, CancellationToken.None);
        Assert.Equal(2, matchingGrants.Count);
        var ambiguous = await Assert.ThrowsAsync<SecretAuthorizationDeniedException>(() =>
            new AuthorizedSecretRedemption(trustedActor, identityAuthority, backend, TimeProvider.System)
                .RedeemAsync(request, CancellationToken.None));
        Assert.Equal(SecretAuthorizationDenialReason.Ambiguous, ambiguous.Reason);
        Assert.Equal(0, backend.Calls);

        var firstCredential = await authority.RedeemModelCredentialAsync(first, backend, CancellationToken.None);
        var secondCredential = await authority.RedeemModelCredentialAsync(second, backend, CancellationToken.None);
        Assert.Equal(2, backend.Calls);
        firstCredential.Credential.Invalidate();
        secondCredential.Credential.Invalidate();

        var crossRuntime = await Assert.ThrowsAsync<RuntimeAuthorizationException>(() =>
            authority.RedeemModelCredentialAsync(
                first with { RuntimeInstanceId = secondRegistration.RuntimeInstanceId },
                backend, CancellationToken.None));
        Assert.Equal("runtime_model_grant_receipt_invalid", crossRuntime.Code);

        var changing = await authority.IssueModelCredentialGrantAsync(
            firstRegistration.RuntimeInstanceId, Guid.NewGuid());
        backend.BeforeReturn = () => identityAuthority.RevokeAsync(
            changing.GrantId, changing.Revision, Guid.NewGuid().ToString("N"));
        var changed = await Assert.ThrowsAsync<SecretAuthorizationDeniedException>(() =>
            authority.RedeemModelCredentialAsync(changing, backend, CancellationToken.None));
        Assert.Equal(SecretAuthorizationDenialReason.Revoked, changed.Reason);
        Assert.NotNull(backend.LastIssued);
        Assert.False(backend.LastIssued.IsUsable());
        backend.BeforeReturn = null;

        var replacement = await authority.IssueModelCredentialGrantAsync(
            secondRegistration.RuntimeInstanceId, Guid.NewGuid());
        var stale = await Assert.ThrowsAsync<RuntimeAuthorizationException>(() =>
            authority.RedeemModelCredentialAsync(second, backend, CancellationToken.None));
        Assert.Equal("runtime_model_grant_stale", stale.Code);
        await identityAuthority.RevokeAsync(
            replacement.GrantId, replacement.Revision, Guid.NewGuid().ToString("N"));
        var revoked = await Assert.ThrowsAsync<RuntimeAuthorizationException>(() =>
            authority.RedeemModelCredentialAsync(replacement, backend, CancellationToken.None));
        Assert.Equal("runtime_model_grant_stale", revoked.Code);
        Assert.Equal(3, backend.Calls);
    }

    [Fact]
    public async Task SlotBackedModelGrantRedeemsThePinnedByokVersionAfterDisableAndRejectsAnotherSlot()
    {
        const string existingVault = "https://agentweaver-kv.vault.azure.net/";
        const string byokVault = "https://agentweaver-byok.vault.azure.net/";
        const string providerId = "accepted-model-reference";
        const string projectId = "project";
        var connectionString = await postgres.CreateDatabaseAsync();
        await using var dataSource = NpgsqlDataSource.Create(connectionString);
        var options = CreateOptions(dataSource);
        await IdentityBrokerMigrator.MigrateAsync(dataSource, options);

        var identity = new ModelCredentialIdentity(
            Guid.NewGuid(), ModelProviderBindingScope.Project, projectId, providerId);
        var reference = new SecretRef(
            "byok-project-" + providerId, new string('a', 32));
        var vaults = ModelProviderCredentialVaults.Create(existingVault, byokVault);
        await using var db = new IdentityBrokerDbContext(options);
        var store = new ModelProviderCredentialStore(db, vaults, TimeProvider.System);
        await store.RecordReferenceAsync(new(
            Guid.NewGuid(), 0, identity.CredentialSlotId, ModelProviderCredentialScope.Project,
            projectId, providerId, ModelProviderCredentialVaultSource.Byok, reference, "broker:actor"));
        await store.DisableAsync(new(
            Guid.NewGuid(), 1, identity.CredentialSlotId, ModelProviderCredentialScope.Project,
            projectId, providerId, "broker:actor"));

        var card = new CostRateCard(
            "manual-provider-card",
            "v1",
            SdkMeterSources.ByokTokens,
            "USD",
            1_000_000m,
            System.Collections.Immutable.ImmutableDictionary<string, decimal>.Empty);
        var provenance = new ManualRuntimeRateCardReadProvenance(
            "https://pricing.example/rate-card", new DateOnly(2026, 1, 1));
        var rateCardPin = RuntimeRateCardReadContract.CreatePin(
            new(RuntimeRateCardReadContract.CurrentSchemaVersion, card, provenance));
        var providerBinding = new ModelProviderBindingRevision(
            ModelProviderBindingRevision.CurrentContractVersion,
            providerId,
            ModelProviderBindingScope.Project,
            projectId,
            "Customer provider",
            "openai",
            "https://byok.test/v1",
            "controlled-model",
            "responses",
            "2025-04-01-preview",
            ["high"],
            null,
            3,
            reference.Version,
            rateCardPin.RateCardId,
            rateCardPin.RateCardVersion,
            new string('d', 64))
        {
            CredentialIdentity = identity,
            CredentialReference = reference,
            RateCardPin = rateCardPin
        };
        var pin = RuntimeModelBindingsResolver.Pin(providerBinding, "high");
        var costBinding = new CostBinding(
            SdkMeterSources.ByokTokens,
            "events.runtime-rate-card",
            "1.0.0",
            1,
            providerBinding.ConfigurationHash,
            rateCardPin.RateCardId,
            providerBinding.ProviderRevision,
            System.Collections.Immutable.ImmutableHashSet.Create(
                StringComparer.Ordinal, "cost.usage.price"),
            card)
        {
            RuntimeRateCardPin = rateCardPin,
            RuntimeByokIdentity = RuntimeByokCostBindingIdentity.From(pin, providerBinding)
        };
        var admission = new RuntimeRateCardAdmission(pin, providerBinding, costBinding);
        var owner = new StorageOwner();
        var registration = owner.Registration with
        {
            Binding = owner.Registration.Binding with
            {
                ModelSelectionReference = providerId,
                ModelSourceMode = ModelSourceMode.Byok,
                ModelBindingPin = pin,
                ModelCredentialReference = reference,
                ModelCredentialIdentity = identity,
                ProviderBindingRevision = providerBinding,
                RuntimeRateCardAdmission = admission
            }
        };
        owner.Registration = registration;
        var byokBackend = new TrackingSecretRedemption(
            TimeProvider.System.GetUtcNow().AddMinutes(3), reference);
        var existingBackend = new TrackingSecretRedemption(TimeProvider.System.GetUtcNow().AddMinutes(3));
        var backends = new ModelProviderCredentialRedemptionBackends(byokBackend);
        var authority = new RuntimeGrantAuthority(
            db, owner, new StorageDelivery(), CreatePolicy(), CreateActor(), TimeProvider.System,
            connections: null, modelCredentials: store, credentialBackends: backends);

        Assert.Equal(ModelProviderCredentialCurrentStatus.Disabled,
            (await store.ReadCurrentAsync(new(
                identity.CredentialSlotId, ModelProviderCredentialScope.Project, projectId, providerId))).Status);
        var receipt = await authority.IssueModelCredentialGrantAsync(
            registration.RuntimeInstanceId, Guid.NewGuid());
        var redeemed = await authority.RedeemModelCredentialAsync(
            receipt, existingBackend, CancellationToken.None);
        Assert.Equal(0, existingBackend.Calls);
        Assert.Equal(1, byokBackend.Calls);
        Assert.Equal(reference, byokBackend.LastIssuedReference);
        redeemed.Credential.Invalidate();

        var mismatchedVaults = ModelProviderCredentialVaults.Create(
            existingVault, "https://replacement-byok.vault.azure.net/");
        var mismatchedVaultAuthority = new RuntimeGrantAuthority(
            db, owner, new StorageDelivery(), CreatePolicy(), CreateActor(), TimeProvider.System,
            connections: null,
            modelCredentials: new ModelProviderCredentialStore(db, mismatchedVaults, TimeProvider.System),
            credentialBackends: backends);
        var vaultMismatch = await Assert.ThrowsAsync<RuntimeAuthorizationException>(() =>
            mismatchedVaultAuthority.IssueModelCredentialGrantAsync(
                registration.RuntimeInstanceId, Guid.NewGuid()));
        Assert.Equal("runtime_model_credential_vault_unavailable", vaultMismatch.Code);
        Assert.Equal(1, byokBackend.Calls);

        var foreignRegistration = registration with
        {
            RuntimeInstanceId = Guid.NewGuid(),
            Binding = registration.Binding with
            {
                ModelCredentialIdentity = identity with { CredentialSlotId = Guid.NewGuid() }
            }
        };
        var foreignAuthority = new RuntimeGrantAuthority(
            db, new MultipleStorageOwner(foreignRegistration), new StorageDelivery(), CreatePolicy(),
            CreateActor(), TimeProvider.System, connections: null, modelCredentials: store, credentialBackends: backends);
        var denied = await Assert.ThrowsAsync<RuntimeAuthorizationException>(() =>
            foreignAuthority.IssueModelCredentialGrantAsync(foreignRegistration.RuntimeInstanceId, Guid.NewGuid()));
        Assert.Equal("runtime_model_binding_pin_mismatch", denied.Code);
        Assert.Equal(1, byokBackend.Calls);
    }

    [Fact]
    public async Task ForeignProofsDoNotMutateGrantsAndCurrentOwnerLossDurablyRevokesTheBoundNonce()
    {
        var connectionString = await postgres.CreateDatabaseAsync();
        await using var dataSource = NpgsqlDataSource.Create(connectionString);
        var options = CreateOptions(dataSource);
        await IdentityBrokerMigrator.MigrateAsync(dataSource, options);
        var owner = new StorageOwner();
        var delivery = new StorageDelivery();
        var actor = CreateActor();
        var configurationHash = new string('a', 64);
        await using var db = new IdentityBrokerDbContext(options);
        var authority = new RuntimeGrantAuthority(db, owner, delivery, CreatePolicy(), actor, TimeProvider.System);
        var delivered = await authority.DeliverBootstrapAsync(
            owner.Registration.RuntimeInstanceId, configurationHash, Guid.NewGuid());
        var nonce = delivery.Credential!;
        var correct = Proof(delivered.GrantId, 1, RuntimeCredentialPurpose.Configure,
            owner.Registration.Binding.ConfigureEndpoint, nonce, owner, configurationHash);
        foreach (var invalid in new[]
        {
            Proof(delivered.GrantId, 1, RuntimeCredentialPurpose.Configure,
                new Uri("https://foreign.test/configure"), nonce, owner, configurationHash),
            Proof(delivered.GrantId, 1, RuntimeCredentialPurpose.Configure,
                owner.Registration.Binding.ConfigureEndpoint,
                new SecretCredential(new string('f', 64), nonce.ExpiresAt), owner, configurationHash),
            new RuntimeCredentialProof(delivered.GrantId, Guid.NewGuid(), 1,
                RuntimeCredentialPurpose.Configure, owner.Registration.Binding.ConfigureEndpoint,
                configurationHash, nonce)
        })
            await Assert.ThrowsAsync<RuntimeAuthorizationException>(() =>
                authority.ConsumeBootstrapAsync(invalid, Guid.NewGuid()));
        Assert.Equal(1, await db.RuntimeGrantRevisions.CountAsync());
        var originalRegistration = owner.Registration;
        owner.ChangeAfterRead = owner.Reads + 2;
        await Assert.ThrowsAsync<RuntimeAuthorizationException>(() =>
            authority.ConsumeBootstrapAsync(correct, Guid.NewGuid()));
        Assert.Equal(2, await db.RuntimeGrantRevisions.CountAsync());
        Assert.Equal(RuntimeCredentialState.Revoked,
            (await db.RuntimeGrantRevisions.SingleAsync(row => row.Revision == 2)).State);
        owner.Registration = originalRegistration;
        owner.ChangeAfterRead = null;
        await Assert.ThrowsAsync<RuntimeAuthorizationException>(() =>
            authority.ConsumeBootstrapAsync(correct, Guid.NewGuid()));
    }

    [Fact]
    public async Task BootstrapReplayDistinguishesActivePendingDeliveryFromRevokedFailure()
    {
        var connectionString = await postgres.CreateDatabaseAsync();
        await using var dataSource = NpgsqlDataSource.Create(connectionString);
        var options = CreateOptions(dataSource);
        await IdentityBrokerMigrator.MigrateAsync(dataSource, options);
        var owner = new StorageOwner();
        var clock = new StorageClock();
        // Keep the first delivery open so a concurrent retry can observe the pending operation.
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pendingDelivery = new StorageDelivery { Clock = clock, DeliveryStarted = entered, ContinueDelivery = finish };
        var operation = Guid.NewGuid();
        RuntimeBootstrapDeliveryReceipt delivered;
        await using (var db = new IdentityBrokerDbContext(options))
        {
            var authority = new RuntimeGrantAuthority(
                db, owner, pendingDelivery, CreatePolicy(), CreateActor(clock), clock);
            var original = authority.DeliverBootstrapAsync(
                owner.Registration.RuntimeInstanceId, new string('a', 64), operation);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));

            await using var retryDb = new IdentityBrokerDbContext(options);
            var retry = new RuntimeGrantAuthority(
                retryDb, owner, new StorageDelivery { Clock = clock }, CreatePolicy(), CreateActor(clock), clock);
            var pending = await Assert.ThrowsAsync<RuntimeAuthorizationException>(() =>
                retry.DeliverBootstrapAsync(
                    owner.Registration.RuntimeInstanceId, new string('a', 64), operation));
            Assert.Equal("runtime_delivery_pending", pending.Code);

            finish.TrySetResult();
            delivered = await original;
            Assert.Equal(delivered, await authority.DeliverBootstrapAsync(
                owner.Registration.RuntimeInstanceId, new string('a', 64), operation));
        }
        Assert.Equal(1, pendingDelivery.Deliveries);

        var failedOperation = Guid.NewGuid();
        var failedDelivery = new StorageDelivery { Clock = clock, FailDelivery = true };
        await using var failedDb = new IdentityBrokerDbContext(options);
        var failedAuthority = new RuntimeGrantAuthority(
            failedDb, owner, failedDelivery, CreatePolicy(), CreateActor(clock), clock);
        await Assert.ThrowsAsync<RuntimeAuthorizationException>(() =>
            failedAuthority.DeliverBootstrapAsync(
                owner.Registration.RuntimeInstanceId, new string('b', 64), failedOperation));
        var failedReplay = await Assert.ThrowsAsync<RuntimeAuthorizationException>(() =>
            failedAuthority.DeliverBootstrapAsync(
                owner.Registration.RuntimeInstanceId, new string('b', 64), failedOperation));
        Assert.Equal("runtime_delivery_failed", failedReplay.Code);
        Assert.Equal(1, failedDelivery.Deliveries);
    }

    [Fact]
    public async Task CurrentOwnerRevocationAddsAnImmutableRevocationBeforeDenyingTheActualSourceCredential()
    {
        var connectionString = await postgres.CreateDatabaseAsync();
        await using var dataSource = NpgsqlDataSource.Create(connectionString);
        var options = CreateOptions(dataSource);
        await IdentityBrokerMigrator.MigrateAsync(dataSource, options);
        var clock = new StorageClock();
        var owner = new StorageOwner();
        var delivery = new StorageDelivery { Clock = clock };
        await using var db = new IdentityBrokerDbContext(options);
        var authority = new RuntimeGrantAuthority(
            db, owner, delivery, CreatePolicy(), CreateActor(), clock);
        var delivered = await authority.DeliverBootstrapAsync(
            owner.Registration.RuntimeInstanceId, new string('a', 64), Guid.NewGuid());
        var bootstrap = Proof(delivered.GrantId, 1, RuntimeCredentialPurpose.Configure,
            owner.Registration.Binding.ConfigureEndpoint, delivery.Credential!, owner,
            delivered.ConfigurationHash);
        await authority.ConsumeBootstrapAsync(bootstrap, Guid.NewGuid());
        var exchanged = await authority.ExchangeBootstrapAsync(
            Proof(delivered.GrantId, 2, RuntimeCredentialPurpose.Configure,
                bootstrap.Audience, delivery.Credential!, owner, bootstrap.ConfigurationHash),
            Guid.NewGuid());
        Assert.NotNull(exchanged.Credential);
        var source = Proof(exchanged.Receipt.GrantId, 1, RuntimeCredentialPurpose.Observe,
            owner.Registration.Binding.ObservationEndpoint, exchanged.Credential, owner, bootstrap.ConfigurationHash);
        owner.Registration = owner.Registration with { State = RuntimeRegistrationState.Revoked };
        var foreign = Proof(source.GrantId, 1, RuntimeCredentialPurpose.Observe,
            source.Audience, new SecretCredential(new string('f', 64), exchanged.Credential.ExpiresAt, clock),
            owner, source.ConfigurationHash);
        await Assert.ThrowsAsync<RuntimeAuthorizationException>(() => authority.VerifySourceAsync(foreign));
        Assert.Equal(1, await db.RuntimeGrantRevisions.CountAsync(row => row.GrantId == source.GrantId));
        await Assert.ThrowsAsync<RuntimeAuthorizationException>(() => authority.VerifySourceAsync(source));
        await using var restarted = new IdentityBrokerDbContext(options);
        var revisions = await restarted.RuntimeGrantRevisions.AsNoTracking()
            .Where(row => row.GrantId == source.GrantId).OrderBy(row => row.Revision).ToArrayAsync();
        Assert.Equal(2, revisions.Length);
        Assert.Equal(RuntimeCredentialState.Active, revisions[0].State);
        Assert.Equal(RuntimeCredentialState.Revoked, revisions[1].State);
        Assert.Equal(2, (await restarted.RuntimeGrantHeads.AsNoTracking()
            .SingleAsync(row => row.GrantId == source.GrantId)).CurrentRevision);
    }

    [Fact]
    public async Task ActualSourceCredentialExpiringWhileAwaitingTheDatabaseLockIsDurablyRevokedWithoutReadingItsValue()
    {
        var connectionString = await postgres.CreateDatabaseAsync();
        await using var dataSource = NpgsqlDataSource.Create(connectionString);
        var options = CreateOptions(dataSource);
        await IdentityBrokerMigrator.MigrateAsync(dataSource, options);
        var clock = new StorageClock();
        var owner = new StorageOwner();
        var delivery = new StorageDelivery { Clock = clock };
        var actor = CreateActor(clock);
        await using var setup = new IdentityBrokerDbContext(options);
        var authority = new RuntimeGrantAuthority(setup, owner, delivery, CreatePolicy(), actor, clock);
        var delivered = await authority.DeliverBootstrapAsync(
            owner.Registration.RuntimeInstanceId, new string('a', 64), Guid.NewGuid());
        var bootstrap = Proof(delivered.GrantId, 1, RuntimeCredentialPurpose.Configure,
            owner.Registration.Binding.ConfigureEndpoint, delivery.Credential!, owner,
            delivered.ConfigurationHash);
        var consumed = await authority.ConsumeBootstrapAsync(bootstrap, Guid.NewGuid());
        var exchanged = await authority.ExchangeBootstrapAsync(
            Proof(delivered.GrantId, consumed.Revision, RuntimeCredentialPurpose.Configure,
                bootstrap.Audience, bootstrap.Credential, owner, bootstrap.ConfigurationHash), Guid.NewGuid());
        Assert.NotNull(exchanged.Credential);
        var source = Proof(exchanged.Receipt.GrantId, exchanged.Receipt.Revision, RuntimeCredentialPurpose.Observe,
            owner.Registration.Binding.ObservationEndpoint, exchanged.Credential, owner, bootstrap.ConfigurationHash);
        // Hold the grant row while the clock advances so verification resumes after the credential expires.
        await using var blocker = await dataSource.OpenConnectionAsync();
        await using var blockingTransaction = await blocker.BeginTransactionAsync();
        await using (var hold = new NpgsqlCommand("""
            SELECT current_revision FROM identity_broker.runtime_grant_heads
            WHERE grant_id = @grant FOR UPDATE
            """, blocker, blockingTransaction))
        {
            hold.Parameters.AddWithValue("grant", source.GrantId);
            await hold.ExecuteScalarAsync();
        }
        var signal = new GrantLockSignal();
        await using var waiting = new IdentityBrokerDbContext(
            new DbContextOptionsBuilder<IdentityBrokerDbContext>(options).AddInterceptors(signal).Options);
        var verification = new RuntimeGrantAuthority(
            waiting, owner, delivery, CreatePolicy(), actor, clock).VerifySourceAsync(source);
        await signal.Executing.Task.WaitAsync(TimeSpan.FromSeconds(15));
        clock.Advance(TimeSpan.FromMinutes(3));
        Assert.False(exchanged.Credential.IsUsable());
        Assert.Throws<InvalidOperationException>(() => exchanged.Credential.GetValue());
        await blockingTransaction.CommitAsync();
        var error = await Assert.ThrowsAsync<RuntimeAuthorizationException>(() => verification);
        Assert.Equal("runtime_grant_expired", error.Code);
        await using var restarted = new IdentityBrokerDbContext(options);
        var current = await restarted.RuntimeGrantRevisions.AsNoTracking()
            .SingleAsync(row => row.GrantId == source.GrantId && row.Revision == 2);
        Assert.Equal(RuntimeCredentialState.Revoked, current.State);
        Assert.Equal(2, await restarted.RuntimeGrantRevisions.CountAsync(row => row.GrantId == source.GrantId));
        var ordinaryExpired = await Assert.ThrowsAsync<RuntimeAuthorizationException>(() =>
            new RuntimeGrantAuthority(waiting, owner, delivery, CreatePolicy(), actor, clock)
                .VerifySourceAsync(source));
        Assert.Equal("runtime_credential_unavailable", ordinaryExpired.Code);
        Assert.Equal(2, await restarted.RuntimeGrantRevisions.CountAsync(row => row.GrantId == source.GrantId));
    }

    [Fact]
    public async Task PendingTicketVerificationChecksTheCommittedNonceWithoutConsumingOrIssuing()
    {
        var connectionString = await postgres.CreateDatabaseAsync();
        await using var dataSource = NpgsqlDataSource.Create(connectionString);
        var options = CreateOptions(dataSource);
        await IdentityBrokerMigrator.MigrateAsync(dataSource, options);
        var owner = new StorageOwner();
        var delivery = new StorageDelivery();
        await using var db = new IdentityBrokerDbContext(options);
        var authority = new RuntimeGrantAuthority(
            db, owner, delivery, CreatePolicy(), CreateActor(), TimeProvider.System);
        RuntimeCredentialProof? validProof = null;
        var operation = Guid.NewGuid();
        delivery.VerifyPending = async (registration, deliveryOperation, grantId, hash, credential) =>
        {
            validProof = Proof(grantId, 1, RuntimeCredentialPurpose.Configure,
                registration.Binding.ConfigureEndpoint, credential, owner, hash);
            var pending = await authority.VerifyPendingBootstrapDeliveryAsync(
                validProof, deliveryOperation, default);
            Assert.Equal(RuntimeCredentialState.Active, pending.State);
            Assert.Equal(1, pending.Revision);
            Assert.Equal(1, await db.RuntimeGrantRevisions.CountAsync());
            Assert.Empty(await db.RuntimeGrantOperationReceipts.ToArrayAsync());
            await Assert.ThrowsAsync<RuntimeAuthorizationException>(() =>
                authority.ConsumeBootstrapAsync(validProof, Guid.NewGuid()));
            await Assert.ThrowsAsync<RuntimeAuthorizationException>(() =>
                authority.VerifyPendingBootstrapDeliveryAsync(validProof, Guid.NewGuid(), default));
            await Assert.ThrowsAsync<RuntimeAuthorizationException>(() =>
                authority.VerifyPendingBootstrapDeliveryAsync(
                    Proof(grantId, 1, RuntimeCredentialPurpose.Configure, validProof.Audience,
                        new SecretCredential(new string('f', 64), credential.ExpiresAt),
                        owner, hash), deliveryOperation, default));
        };
        var delivered = await authority.DeliverBootstrapAsync(
            owner.Registration.RuntimeInstanceId, new string('a', 64), operation);
        Assert.NotNull(validProof);
        var deliveredProof = Proof(delivered.GrantId, 1, RuntimeCredentialPurpose.Configure,
            validProof.Audience, delivery.Credential!, owner, delivered.ConfigurationHash);
        await Assert.ThrowsAsync<RuntimeAuthorizationException>(() =>
            authority.VerifyPendingBootstrapDeliveryAsync(deliveredProof, operation, default));
        Assert.Equal(RuntimeCredentialState.Consumed,
            (await authority.ConsumeBootstrapAsync(deliveredProof, Guid.NewGuid())).State);
    }

    [Fact]
    public async Task MissingOrChangedDeliveryRevokesTheUndeliveredBootstrap()
    {
        var connectionString = await postgres.CreateDatabaseAsync();
        await using var dataSource = NpgsqlDataSource.Create(connectionString);
        var options = CreateOptions(dataSource);
        await IdentityBrokerMigrator.MigrateAsync(dataSource, options);
        var owner = new StorageOwner();
        var delivery = new StorageDelivery { WrongPlacement = true };
        await using var db = new IdentityBrokerDbContext(options);
        var authority = new RuntimeGrantAuthority(db, owner, delivery, CreatePolicy(), CreateActor(), TimeProvider.System);
        var error = await Assert.ThrowsAsync<RuntimeAuthorizationException>(() =>
            authority.DeliverBootstrapAsync(owner.Registration.RuntimeInstanceId, new string('a', 64), Guid.NewGuid()));
        Assert.Equal("runtime_delivery_binding_invalid", error.Code);
        var revisions = await db.RuntimeGrantRevisions.AsNoTracking().OrderBy(row => row.Revision).ToArrayAsync();
        Assert.Equal(2, revisions.Length);
        Assert.Equal(RuntimeCredentialState.Revoked, revisions[1].State);
        Assert.Empty(await db.RuntimeGrantOperationReceipts.ToArrayAsync());
    }

    [Fact]
    public async Task StandardObserveLifetimeRemainsValidPastTwoMinutesAndHonorsShorterActorOrRegistrationCaps()
    {
        var (_, bootstrapOptions) = RuntimeCredentialEndpointTests.ReadRuntimeBootstrapConfiguration();
        var policy = new RuntimeCredentialPolicy(
            "https://broker.test/", bootstrapOptions.BootstrapLifetime, bootstrapOptions.SourceLifetime);

        var connectionString = await postgres.CreateDatabaseAsync();
        await using var dataSource = NpgsqlDataSource.Create(connectionString);
        var options = CreateOptions(dataSource);
        await IdentityBrokerMigrator.MigrateAsync(dataSource, options);

        static DateTimeOffset TruncateMicroseconds(DateTimeOffset value) =>
            new(value.UtcTicks - value.UtcTicks % 10, TimeSpan.Zero);

        async Task<(RuntimeGrantAuthority Authority, RuntimeCredentialProof Source, RuntimeGrantReceipt Receipt)>
            IssueObserveAsync(
                IdentityBrokerDbContext db, StorageOwner owner, StorageClock clock,
                DateTimeOffset registrationExpiry, DateTimeOffset actorExpiry)
        {
            owner.Registration = owner.Registration with
            {
                RuntimeInstanceId = Guid.NewGuid(),
                ExpiresAt = registrationExpiry
            };
            var delivery = new StorageDelivery { Clock = clock };
            var actor = new RuntimeActorAuthorization(
                new SecretCredential("storage-test-actor", actorExpiry, clock), "tenant");
            var authority = new RuntimeGrantAuthority(db, owner, delivery, policy, actor, clock);
            var configurationHash = new string('a', 64);
            var delivered = await authority.DeliverBootstrapAsync(
                owner.Registration.RuntimeInstanceId, configurationHash, Guid.NewGuid());
            var bootstrap = Proof(delivered.GrantId, 1, RuntimeCredentialPurpose.Configure,
                owner.Registration.Binding.ConfigureEndpoint, delivery.Credential!, owner, configurationHash);
            await authority.ConsumeBootstrapAsync(bootstrap, Guid.NewGuid());
            var exchanged = await authority.ExchangeBootstrapAsync(
                Proof(delivered.GrantId, 2, RuntimeCredentialPurpose.Configure,
                    bootstrap.Audience, delivery.Credential!, owner, configurationHash),
                Guid.NewGuid());
            Assert.NotNull(exchanged.Credential);
            var source = Proof(exchanged.Receipt.GrantId, 1, RuntimeCredentialPurpose.Observe,
                owner.Registration.Binding.ObservationEndpoint, exchanged.Credential, owner, configurationHash);
            return (authority, source, exchanged.Receipt);
        }

        var clock = new StorageClock();
        await using var db = new IdentityBrokerDbContext(options);

        // Standard config keeps Observe valid past 120s and caps it at 10m when registration and actor are longer.
        var fullOwner = new StorageOwner();
        var start = clock.GetUtcNow();
        var (fullAuthority, fullSource, fullReceipt) = await IssueObserveAsync(
            db, fullOwner, clock, start.AddMinutes(12), start.AddMinutes(15));
        Assert.Equal(TruncateMicroseconds(start.AddMinutes(10)), fullReceipt.ExpiresAt);
        clock.Advance(TimeSpan.FromMinutes(3));
        Assert.Equal(fullReceipt, await fullAuthority.VerifySourceAsync(fullSource));
        clock.Advance(TimeSpan.FromMinutes(7));
        var expired = await Assert.ThrowsAsync<RuntimeAuthorizationException>(
            () => fullAuthority.VerifySourceAsync(fullSource));
        Assert.Equal("runtime_credential_unavailable", expired.Code);

        // Shorter actor expiry caps Observe even when standard SourceLifetime and registration are longer.
        var actorOwner = new StorageOwner();
        start = clock.GetUtcNow();
        var actorExpiry = start.AddMinutes(4);
        var (actorAuthority, actorSource, actorReceipt) = await IssueObserveAsync(
            db, actorOwner, clock, start.AddMinutes(10), actorExpiry);
        Assert.Equal(TruncateMicroseconds(actorExpiry), actorReceipt.ExpiresAt);
        clock.Advance(TimeSpan.FromMinutes(3));
        Assert.Equal(actorReceipt, await actorAuthority.VerifySourceAsync(actorSource));
        clock.Advance(TimeSpan.FromMinutes(2));
        var freshActorAuthority = new RuntimeGrantAuthority(
            db, actorOwner, new StorageDelivery { Clock = clock }, policy,
            new RuntimeActorAuthorization(
                new SecretCredential("storage-test-actor", clock.GetUtcNow().AddMinutes(5), clock), "tenant"),
            clock);
        var actorCapped = await Assert.ThrowsAsync<RuntimeAuthorizationException>(
            () => freshActorAuthority.VerifySourceAsync(actorSource));
        Assert.Equal("runtime_credential_unavailable", actorCapped.Code);

        // Shorter registration expiry caps Observe even when standard SourceLifetime and actor are longer.
        var regOwner = new StorageOwner();
        start = clock.GetUtcNow();
        var regExpiry = start.AddMinutes(6);
        var (regAuthority, regSource, regReceipt) = await IssueObserveAsync(
            db, regOwner, clock, regExpiry, start.AddMinutes(15));
        Assert.Equal(TruncateMicroseconds(regExpiry), regReceipt.ExpiresAt);
        clock.Advance(TimeSpan.FromMinutes(5));
        Assert.Equal(regReceipt, await regAuthority.VerifySourceAsync(regSource));
        clock.Advance(TimeSpan.FromMinutes(2));
        var regCapped = await Assert.ThrowsAsync<RuntimeAuthorizationException>(
            () => regAuthority.VerifySourceAsync(regSource));
        Assert.Equal("runtime_credential_unavailable", regCapped.Code);
    }

    [Fact]
    public async Task ByokModelCredentialUsesUpToTenMinutesOnBothVaultPathsAndPreservesStaleAndRevokedChecks()
    {
        const string existingVault = "https://agentweaver-kv.vault.azure.net/";
        const string byokVault = "https://agentweaver-byok.vault.azure.net/";
        const string providerId = "accepted-model-reference";
        const string projectId = "project";

        var connectionString = await postgres.CreateDatabaseAsync();
        await using var dataSource = NpgsqlDataSource.Create(connectionString);
        var options = CreateOptions(dataSource);
        await IdentityBrokerMigrator.MigrateAsync(dataSource, options);

        var clock = new StorageClock();
        var start = clock.GetUtcNow();
        var reference = new SecretRef("byok-project-" + providerId, new string('a', 32));
        var resolver = new RuntimeModelBindingsResolver("model-bindings-v1",
            new Dictionary<string, RuntimeModelBinding>
            {
                [providerId] = new("controlled-model", ModelSourceMode.Byok,
                    new RuntimeByokProvider("openai", new Uri("https://byok.test/v1"), "responses"))
            });
        var modelPin = resolver.Pin(providerId, ModelSourceMode.Byok);

        await using var db = new IdentityBrokerDbContext(options);
        var actor = new RuntimeActorAuthorization(
            new SecretCredential("storage-test-actor", start.AddMinutes(15), clock), "tenant");

        // 1. Default/Existing BYOK path requests up to 10m when grant has 12m remaining.
        var existingOwner = new StorageOwner();
        existingOwner.Registration = existingOwner.Registration with
        {
            ExpiresAt = start.AddMinutes(12),
            Binding = existingOwner.Registration.Binding with
            {
                ModelSelectionReference = providerId,
                ModelSourceMode = ModelSourceMode.Byok,
                ModelBindingPin = modelPin,
                ModelCredentialReference = reference
            }
        };
        var existingBackend = new TrackingSecretRedemption(start.AddMinutes(12), reference, clock);
        var existingAuthority = new RuntimeGrantAuthority(
            db, existingOwner, new StorageDelivery { Clock = clock }, CreatePolicy(), actor, clock);
        var existingReceipt = await existingAuthority.IssueModelCredentialGrantAsync(
            existingOwner.Registration.RuntimeInstanceId, Guid.NewGuid());
        var existingRedeemed = await existingAuthority.RedeemModelCredentialAsync(
            existingReceipt, existingBackend, CancellationToken.None);
        Assert.Equal(TimeSpan.FromMinutes(10), existingBackend.LastRequest?.MaximumLifetime);
        existingRedeemed.Credential.Invalidate();

        // 2. Shorter remaining grant lifetime narrows MaximumLifetime to remaining.
        clock.Advance(TimeSpan.FromMinutes(9));
        var shorterRedeemed = await existingAuthority.RedeemModelCredentialAsync(
            existingReceipt, existingBackend, CancellationToken.None);
        Assert.Equal(existingReceipt.ExpiresAt - clock.GetUtcNow(), existingBackend.LastRequest?.MaximumLifetime);
        Assert.Equal(TimeSpan.FromMinutes(3), existingBackend.LastRequest?.MaximumLifetime);
        shorterRedeemed.Credential.Invalidate();

        // 3. Dedicated BYOK vault path also requests up to 10m and routes to the BYOK backend.
        var byokStart = clock.GetUtcNow();
        var identity = new ModelCredentialIdentity(
            Guid.NewGuid(), ModelProviderBindingScope.Project, projectId, providerId);
        var vaults = ModelProviderCredentialVaults.Create(existingVault, byokVault);
        var store = new ModelProviderCredentialStore(db, vaults, clock);
        await store.RecordReferenceAsync(new(
            Guid.NewGuid(), 0, identity.CredentialSlotId, ModelProviderCredentialScope.Project,
            projectId, providerId, ModelProviderCredentialVaultSource.Byok, reference, "broker:actor"));
        var card = new CostRateCard(
            "manual-provider-card", "v1", SdkMeterSources.ByokTokens, "USD", 1_000_000m,
            System.Collections.Immutable.ImmutableDictionary<string, decimal>.Empty);
        var provenance = new ManualRuntimeRateCardReadProvenance(
            "https://pricing.example/rate-card", new DateOnly(2026, 1, 1));
        var rateCardPin = RuntimeRateCardReadContract.CreatePin(
            new(RuntimeRateCardReadContract.CurrentSchemaVersion, card, provenance));
        var providerBinding = new ModelProviderBindingRevision(
            ModelProviderBindingRevision.CurrentContractVersion, providerId,
            ModelProviderBindingScope.Project, projectId, "Customer provider",
            "openai", "https://byok.test/v1", "controlled-model", "responses",
            "2025-04-01-preview", ["high"], null, 3, reference.Version,
            rateCardPin.RateCardId, rateCardPin.RateCardVersion, new string('d', 64))
        {
            CredentialIdentity = identity,
            CredentialReference = reference,
            RateCardPin = rateCardPin
        };
        var slotPin = RuntimeModelBindingsResolver.Pin(providerBinding, "high");
        var costBinding = new CostBinding(
            SdkMeterSources.ByokTokens, "events.runtime-rate-card", "1.0.0", 1,
            providerBinding.ConfigurationHash, rateCardPin.RateCardId, providerBinding.ProviderRevision,
            System.Collections.Immutable.ImmutableHashSet.Create(StringComparer.Ordinal, "cost.usage.price"), card)
        {
            RuntimeRateCardPin = rateCardPin,
            RuntimeByokIdentity = RuntimeByokCostBindingIdentity.From(slotPin, providerBinding)
        };
        var byokOwner = new StorageOwner();
        byokOwner.Registration = byokOwner.Registration with
        {
            ExpiresAt = byokStart.AddMinutes(12),
            Binding = byokOwner.Registration.Binding with
            {
                ModelSelectionReference = providerId,
                ModelSourceMode = ModelSourceMode.Byok,
                ModelBindingPin = slotPin,
                ModelCredentialReference = reference,
                ModelCredentialIdentity = identity,
                ProviderBindingRevision = providerBinding,
                RuntimeRateCardAdmission = new RuntimeRateCardAdmission(slotPin, providerBinding, costBinding)
            }
        };
        var byokActor = new RuntimeActorAuthorization(
            new SecretCredential("storage-test-actor", byokStart.AddMinutes(15), clock), "tenant");
        var byokBackend = new TrackingSecretRedemption(byokStart.AddMinutes(12), reference, clock);
        var unusedExistingBackend = new TrackingSecretRedemption(byokStart.AddMinutes(12), reference, clock);
        var byokAuthority = new RuntimeGrantAuthority(
            db, byokOwner, new StorageDelivery { Clock = clock }, CreatePolicy(), byokActor, clock,
            connections: null, modelCredentials: store, credentialBackends: new(byokBackend));
        var byokReceipt = await byokAuthority.IssueModelCredentialGrantAsync(
            byokOwner.Registration.RuntimeInstanceId, Guid.NewGuid());
        var byokRedeemed = await byokAuthority.RedeemModelCredentialAsync(
            byokReceipt, unusedExistingBackend, CancellationToken.None);
        Assert.Equal(0, unusedExistingBackend.Calls);
        Assert.Equal(1, byokBackend.Calls);
        Assert.Equal(TimeSpan.FromMinutes(10), byokBackend.LastRequest?.MaximumLifetime);
        byokRedeemed.Credential.Invalidate();

        // 4. Revoked post-check denies and invalidates the acquired credential.
        var identityAuthority = new IdentityGrantAuthority(db, clock);
        byokBackend.BeforeReturn = () => identityAuthority.RevokeAsync(
            byokReceipt.GrantId, byokReceipt.Revision, Guid.NewGuid().ToString("N"));
        var revoked = await Assert.ThrowsAsync<SecretAuthorizationDeniedException>(() =>
            byokAuthority.RedeemModelCredentialAsync(byokReceipt, unusedExistingBackend, CancellationToken.None));
        Assert.Equal(SecretAuthorizationDenialReason.Revoked, revoked.Reason);
        Assert.NotNull(byokBackend.LastIssued);
        Assert.False(byokBackend.LastIssued.IsUsable());
        byokBackend.BeforeReturn = null;

        // 5. If remaining reaches zero after verification, Broker preserves runtime_model_grant_stale without calling backend.
        var callsBeforeStale = existingBackend.Calls;
        var staleOwner = new StaleClockStorageOwner(
            existingOwner.Registration with { ExpiresAt = existingReceipt.ExpiresAt.AddMinutes(1) },
            clock,
            existingReceipt.ExpiresAt);
        var staleAuthority = new RuntimeGrantAuthority(
            db, staleOwner, new StorageDelivery { Clock = clock }, CreatePolicy(), actor, clock);
        var staleError = await Assert.ThrowsAsync<RuntimeAuthorizationException>(() =>
            staleAuthority.RedeemModelCredentialAsync(existingReceipt, existingBackend, CancellationToken.None));
        Assert.Equal("runtime_model_grant_stale", staleError.Code);
        Assert.Equal(callsBeforeStale, existingBackend.Calls);
    }

    private static DbContextOptions<IdentityBrokerDbContext> CreateOptions(NpgsqlDataSource source) =>
        new DbContextOptionsBuilder<IdentityBrokerDbContext>().UseNpgsql(
            source, npgsql => npgsql.MigrationsHistoryTable(
                "__ef_migrations_history", IdentityBrokerDbContext.Schema)).UseOpenIddict().Options;

    private static RuntimeCredentialPolicy CreatePolicy() =>
        new("https://broker.test/", TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(2));

    private static RuntimeActorAuthorization CreateActor(TimeProvider? timeProvider = null) =>
        new(new SecretCredential("storage-test-actor",
            (timeProvider ?? TimeProvider.System).GetUtcNow().AddMinutes(5), timeProvider), "tenant");

    private static RuntimeCredentialProof Proof(
        Guid grantId, long revision, RuntimeCredentialPurpose purpose, Uri audience,
        SecretCredential credential, StorageOwner owner, string configurationHash,
        Guid? checkpointRecoveryOperationId = null) =>
        new RuntimeCredentialProof(
            grantId, owner.Registration.RuntimeInstanceId, revision, purpose, audience, configurationHash, credential)
        {
            CheckpointRecoveryOperationId = checkpointRecoveryOperationId
        };

    private sealed class StorageOwner : IRuntimeRegistrationOwner
    {
        public RuntimeRegistration Registration { get; set; } = new(
            Guid.NewGuid(), 1,
            new RuntimeBinding(
                "https://broker.test/", Guid.NewGuid().ToString("D"), "tenant", "project", "run",
                "session", "agent", "turn", 1, 1, 1, "context:1", new string('a', 64), 1,
                "environment", "placement-uid", 1, "profile",
                new Uri("https://runtime.test/configure"), new Uri("https://orchestrator.test/runtime/observations"))
            {
                EnvironmentCurrentFencingGeneration = 4,
                EnvironmentProviderFencingGeneration = 7
            },
            RuntimeRegistrationState.Active, DateTimeOffset.UtcNow.AddMinutes(5));
        public int Reads { get; private set; }
        public Guid? LastCheckpointRecoveryOperationId { get; private set; }
        public int? ChangeAfterRead { get; set; }

        public Task<RuntimeRegistration> ReadCurrentAsync(
            Guid runtimeInstanceId, RuntimeActorAuthorization actor, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _ = actor.Bearer.GetValue();
            Reads++;
            if (ChangeAfterRead == Reads)
                Registration = Registration with { Revision = Registration.Revision + 1 };
            if (runtimeInstanceId != Registration.RuntimeInstanceId)
                throw new RuntimeAuthorizationException("runtime_registration_unknown");
            return Task.FromResult(Registration);
        }

        public Task<RuntimeRegistration> ReadCurrentForCheckpointRecoveryAsync(
            Guid runtimeInstanceId, Guid operationId, RuntimeActorAuthorization actor,
            CancellationToken cancellationToken)
        {
            LastCheckpointRecoveryOperationId = operationId;
            return ReadCurrentAsync(runtimeInstanceId, actor, cancellationToken);
        }
    }

    private sealed class StaleClockStorageOwner(
        RuntimeRegistration registration,
        StorageClock clock,
        DateTimeOffset targetTime) : IRuntimeRegistrationOwner
    {
        private int _reads;

        public Task<RuntimeRegistration> ReadCurrentAsync(
            Guid runtimeInstanceId, RuntimeActorAuthorization actor, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _ = actor.Bearer.GetValue();
            _reads++;
            if (_reads == 3 && clock.GetUtcNow() < targetTime)
                clock.Advance(targetTime - clock.GetUtcNow());
            return Task.FromResult(registration);
        }

        public Task<RuntimeRegistration> ReadCurrentForCheckpointRecoveryAsync(
            Guid runtimeInstanceId, Guid operationId, RuntimeActorAuthorization actor,
            CancellationToken cancellationToken) =>
            ReadCurrentAsync(runtimeInstanceId, actor, cancellationToken);
    }

    private sealed class MultipleStorageOwner(params RuntimeRegistration[] registrations)
        : IRuntimeRegistrationOwner
    {
        private readonly Dictionary<Guid, RuntimeRegistration> _registrations =
            registrations.ToDictionary(registration => registration.RuntimeInstanceId);
        public Guid? LastCheckpointRecoveryOperationId { get; private set; }

        public Task<RuntimeRegistration> ReadCurrentAsync(
            Guid runtimeInstanceId, RuntimeActorAuthorization actor, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _ = actor.Bearer.GetValue();
            return _registrations.TryGetValue(runtimeInstanceId, out var registration)
                ? Task.FromResult(registration)
                : throw new RuntimeAuthorizationException("runtime_registration_unknown");
        }

        public Task<RuntimeRegistration> ReadCurrentForCheckpointRecoveryAsync(
            Guid runtimeInstanceId, Guid operationId, RuntimeActorAuthorization actor,
            CancellationToken cancellationToken)
        {
            LastCheckpointRecoveryOperationId = operationId;
            return ReadCurrentAsync(runtimeInstanceId, actor, cancellationToken);
        }
    }

    private sealed class StorageDelivery : IRuntimeBootstrapDelivery
    {
        public SecretCredential? Credential { get; private set; }
        public int Deliveries { get; private set; }
        public Guid? LastCheckpointRecoveryOperationId { get; private set; }
        public bool WrongPlacement { get; init; }
        public bool FailDelivery { get; init; }
        public TaskCompletionSource? DeliveryStarted { get; init; }
        public TaskCompletionSource? ContinueDelivery { get; init; }
        public TimeProvider Clock { get; init; } = TimeProvider.System;
        public Func<RuntimeRegistration, Guid, Guid, string, SecretCredential, Task>? VerifyPending { get; set; }

        public Task<RuntimeBootstrapDeliveryReceipt> DeliverAsync(
            RuntimeRegistration registration, RuntimeActorAuthorization actor, Guid operationId,
            Guid grantId, string configurationHash, SecretCredential credential,
            CancellationToken cancellationToken) =>
            DeliverAsync(
                registration, actor, operationId, grantId, configurationHash, credential, null, cancellationToken);

        public async Task<RuntimeBootstrapDeliveryReceipt> DeliverAsync(
            RuntimeRegistration registration, RuntimeActorAuthorization actor, Guid operationId,
            Guid grantId, string configurationHash, SecretCredential credential,
            Guid? checkpointRecoveryOperationId, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _ = actor.Bearer.GetValue();
            Deliveries++;
            LastCheckpointRecoveryOperationId = checkpointRecoveryOperationId;
            Credential = new SecretCredential(credential.GetValue(), credential.ExpiresAt, Clock);
            DeliveryStarted?.TrySetResult();
            if (ContinueDelivery is not null)
                await ContinueDelivery.Task.WaitAsync(cancellationToken);
            if (VerifyPending is not null)
                await VerifyPending(registration, operationId, grantId, configurationHash, credential);
            if (FailDelivery)
                throw new RuntimeAuthorizationException("runtime_delivery_failed");
            var now = Clock.GetUtcNow();
            var deliveredAt = new DateTimeOffset(now.UtcTicks - now.UtcTicks % 10, TimeSpan.Zero);
            return new RuntimeBootstrapDeliveryReceipt(
                operationId, grantId, registration.RuntimeInstanceId, registration.Revision,
                WrongPlacement ? "foreign-placement" : registration.Binding.PlacementUid,
                registration.Binding.PlacementGeneration, registration.Binding.ExecutionFence,
                configurationHash, deliveredAt)
            {
                EnvironmentCurrentFencingGeneration = registration.Binding.EnvironmentCurrentFencingGeneration,
                EnvironmentProviderFencingGeneration = registration.Binding.EnvironmentProviderFencingGeneration
            };
        }

    }

    private sealed class TrackingSecretRedemption(
        DateTimeOffset expiresAt,
        SecretRef? expectedReference = null,
        TimeProvider? clock = null) : ISecretRedemption
    {
        public int Calls { get; private set; }
        public SecretCredential? LastIssued { get; private set; }
        public SecretRef? LastIssuedReference { get; private set; }
        public SecretRedemptionRequest? LastRequest { get; private set; }
        public Func<Task>? BeforeReturn { get; set; }

        public async Task<SecretCredential> RedeemAsync(
            SecretRedemptionRequest request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var expected = expectedReference ?? new SecretRef("model-api", "model-v1");
            Assert.Equal(expected.Id, request.Secret.Id);
            Assert.Equal(expected.Version, request.Secret.Version);
            Assert.Equal(RuntimeSecretPurposes.ModelSession, request.Purpose);
            Assert.Equal("run", request.RunId);
            Calls++;
            LastRequest = request;
            LastIssuedReference = request.Secret;
            LastIssued = new SecretCredential("controlled-model-secret", expiresAt, clock);
            if (BeforeReturn is { } beforeReturn)
                await beforeReturn();
            return LastIssued;
        }
    }

    private sealed class StorageClock : TimeProvider
    {
        private long _ticks = AlignMicroseconds(DateTimeOffset.UtcNow.UtcTicks);
        public override DateTimeOffset GetUtcNow() => new(Interlocked.Read(ref _ticks), TimeSpan.Zero);
        public void Advance(TimeSpan duration) => Interlocked.Add(ref _ticks, duration.Ticks);
        private static long AlignMicroseconds(long ticks) => ticks - ticks % 10;
    }

    private sealed class GrantLockSignal : DbCommandInterceptor
    {
        public TaskCompletionSource Executing { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("runtime_grant_heads", StringComparison.Ordinal) &&
                command.CommandText.Contains("FOR UPDATE", StringComparison.Ordinal))
                Executing.TrySetResult();
            return ValueTask.FromResult(result);
        }
    }
}
