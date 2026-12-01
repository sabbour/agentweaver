using System.Data;
using Agentweaver.Abstractions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

namespace Agentweaver.Identity.Broker;

internal sealed class ModelProviderRemovalSettlementService(
    IdentityBrokerDbContext db,
    ModelProviderCredentialStore credentialStore,
    BrokerModelProviderRemovalClient client,
    TimeProvider timeProvider)
{
    internal async Task<bool> SettleAsync(ModelProviderRemovalIntent intent, CancellationToken cancellationToken)
    {
        var scope = intent.Scope switch
        {
            ModelProviderBindingScope.Platform => ModelProviderCredentialScope.Platform,
            ModelProviderBindingScope.Project => ModelProviderCredentialScope.Project,
            _ => throw new InvalidOperationException("The provider removal scope is invalid."),
        };
        if (!await ClaimPendingRemovalAsync(intent, scope, cancellationToken).ConfigureAwait(false))
        {
            if (!await DrainCredentialClaimsAsync(intent, cancellationToken).ConfigureAwait(false))
                return false;
        }

        var committed = await WriteTerminalOutcomeAsync(
            intent, scope, cancellationToken).ConfigureAwait(false);
        var receiptToSubmit = new ModelProviderRemovalReceipt(
            committed.OperationId,
            intent.Scope,
            committed.ProjectId,
            committed.ProviderId,
            committed.ExpectedProviderRevision,
            committed.IntentFingerprint,
            committed.TenantId,
            committed.ReceiptOutcome!.Value,
            committed.CredentialSlotId,
            committed.CredentialRevision);
        await client.SubmitAsync(receiptToSubmit, cancellationToken).ConfigureAwait(false);
        return true;
    }

    private async Task<bool> ClaimPendingRemovalAsync(
        ModelProviderRemovalIntent intent, ModelProviderCredentialScope scope, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database
            .BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken).ConfigureAwait(false);
        await LockProviderAsync(intent.ProviderId, cancellationToken).ConfigureAwait(false);
        var existing = await db.ModelProviderRemovalClaims.AsNoTracking()
            .SingleOrDefaultAsync(item => item.OperationId == intent.OperationId, cancellationToken).ConfigureAwait(false);
        if (existing is not null)
        {
            if (!Matches(existing, intent, scope))
                throw new InvalidOperationException("The provider removal fingerprint changed.");
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return existing.State == ModelProviderRemovalState.Completed;
        }
        if (await db.ModelProviderRemovalClaims.AsNoTracking().AnyAsync(item =>
                item.ProviderId == intent.ProviderId, cancellationToken).ConfigureAwait(false))
            throw new InvalidOperationException("The provider already has a removal claim.");
        db.ModelProviderRemovalClaims.Add(new ModelProviderRemovalClaim
        {
            OperationId = intent.OperationId,
            ProviderId = intent.ProviderId,
            Scope = scope,
            ProjectId = intent.ProjectId,
            ExpectedProviderRevision = intent.ExpectedRevision,
            TenantId = intent.TenantId,
            IntentFingerprint = intent.IntentFingerprint,
            State = ModelProviderRemovalState.Pending,
            ClaimedAt = timeProvider.GetUtcNow(),
        });
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return false;
    }

    private async Task<ModelProviderRemovalClaim> WriteTerminalOutcomeAsync(
        ModelProviderRemovalIntent intent, ModelProviderCredentialScope scope, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database
            .BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken).ConfigureAwait(false);
        await LockProviderAsync(intent.ProviderId, cancellationToken).ConfigureAwait(false);
        if (await HasUnresolvedCredentialClaimAsync(intent.ProviderId, cancellationToken).ConfigureAwait(false))
            throw new InvalidOperationException("The provider has an unresolved credential claim.");
        var existing = await db.ModelProviderRemovalClaims.AsNoTracking()
            .SingleOrDefaultAsync(item => item.OperationId == intent.OperationId, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException("The provider removal claim is missing.");
        if (!Matches(existing, intent, scope))
            throw new InvalidOperationException("The provider removal fingerprint changed.");
        if (existing.State == ModelProviderRemovalState.Completed)
        {
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return existing;
        }
        var head = await db.ModelProviderCredentialHeads.AsNoTracking().SingleOrDefaultAsync(item =>
            item.ProviderId == intent.ProviderId &&
            item.Scope == scope &&
            item.ProjectId == intent.ProjectId, cancellationToken).ConfigureAwait(false);
        ModelProviderRemovalReceiptOutcome outcome;
        Guid? slotId = null;
        long? credentialRevision = null;
        if (head is null)
        {
            outcome = ModelProviderRemovalReceiptOutcome.NoSlot;
        }
        else
        {
            var headRevision = head.Revision;
            if (head.State == ModelProviderCredentialState.Enabled)
            {
                var nextRevision = checked(head.Revision + 1);
                var now = timeProvider.GetUtcNow();
                var updatedHead = await db.ModelProviderCredentialHeads
                    .Where(item => item.CredentialSlotId == head.CredentialSlotId &&
                        item.Revision == head.Revision &&
                        item.State == ModelProviderCredentialState.Enabled)
                    .ExecuteUpdateAsync(setters => setters
                        .SetProperty(item => item.State, ModelProviderCredentialState.Disabled)
                        .SetProperty(item => item.Revision, nextRevision)
                        .SetProperty(item => item.SetBy, "provider-removal-worker")
                        .SetProperty(item => item.SetAt, now), cancellationToken)
                    .ConfigureAwait(false);
                if (updatedHead != 1)
                    throw new InvalidOperationException("The credential head changed during provider removal settlement.");
                db.ModelProviderCredentialRevisions.Add(new ModelProviderCredentialRevision
                {
                    CredentialSlotId = head.CredentialSlotId,
                    Revision = nextRevision,
                    Scope = head.Scope,
                    ProjectId = head.ProjectId,
                    ProviderId = head.ProviderId,
                    VaultSource = head.VaultSource,
                    VaultUri = head.VaultUri,
                    SecretName = head.SecretName,
                    SecretVersion = head.CurrentVersion,
                    State = ModelProviderCredentialState.Disabled,
                    MutationKind = ModelProviderCredentialMutationKind.Disable,
                    OperationId = intent.OperationId,
                    RequestFingerprint = intent.IntentFingerprint,
                    ActorId = "provider-removal-worker",
                    RecordedAt = now,
                });
                // Save the Disable revision while the removal claim is still Pending so the trigger permits it.
                await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                headRevision = nextRevision;
            }
            outcome = ModelProviderRemovalReceiptOutcome.SlotDisabled;
            slotId = head.CredentialSlotId;
            credentialRevision = headRevision;
        }
        var completedAt = timeProvider.GetUtcNow();
        var updatedClaim = await db.ModelProviderRemovalClaims
            .Where(item => item.OperationId == intent.OperationId &&
                item.State == ModelProviderRemovalState.Pending)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(item => item.State, ModelProviderRemovalState.Completed)
                .SetProperty(item => item.ReceiptOutcome, outcome)
                .SetProperty(item => item.CredentialSlotId, slotId)
                .SetProperty(item => item.CredentialRevision, credentialRevision)
                .SetProperty(item => item.CompletedAt, completedAt), cancellationToken)
            .ConfigureAwait(false);
        if (updatedClaim != 1)
            throw new InvalidOperationException("The provider removal claim state changed during settlement.");
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return await db.ModelProviderRemovalClaims.AsNoTracking()
            .SingleAsync(item => item.OperationId == intent.OperationId, cancellationToken)
            .ConfigureAwait(false);
    }

    private Task<bool> HasUnresolvedCredentialClaimAsync(
        string providerId, CancellationToken cancellationToken) =>
        db.ModelProviderCredentialWriteClaims.AsNoTracking().AnyAsync(item =>
            item.ProviderId == providerId &&
            (item.State == ModelProviderCredentialWriteClaimState.Claimed ||
             item.State == ModelProviderCredentialWriteClaimState.Quarantined ||
             item.State == ModelProviderCredentialWriteClaimState.PublicationPending ||
             item.State == ModelProviderCredentialWriteClaimState.DisablePending),
            cancellationToken);

    private async Task<bool> DrainCredentialClaimsAsync(
        ModelProviderRemovalIntent intent, CancellationToken cancellationToken)
    {
        var claim = await db.ModelProviderCredentialWriteClaims.AsNoTracking()
            .SingleOrDefaultAsync(item =>
                item.ProviderId == intent.ProviderId &&
                (item.State == ModelProviderCredentialWriteClaimState.Claimed ||
                 item.State == ModelProviderCredentialWriteClaimState.Quarantined ||
                 item.State == ModelProviderCredentialWriteClaimState.PublicationPending ||
                 item.State == ModelProviderCredentialWriteClaimState.DisablePending),
                cancellationToken).ConfigureAwait(false);
        if (claim is null)
            return true;
        if (claim.Issuer is null ||
            (string.IsNullOrEmpty(claim.Tenant) && claim.PreflightId is null) ||
            (claim.ExpectedProviderRevision is null && claim.PreflightId is null))
            return false;
        var preflightMode = string.Equals(claim.Purpose, "credential-disable", StringComparison.Ordinal)
            ? null
            : "draft-snapshot";
        var outcome = await client.DrainCredentialClaimAsync(
            new DrainModelProviderRemovalCredentialClaimRequest(
                intent.OperationId,
                intent.IntentFingerprint,
                claim.OperationId,
                intent.Scope,
                intent.ProjectId,
                intent.ProviderId,
                claim.Issuer!,
                claim.ActorId,
                claim.Tenant,
                claim.CredentialSlotId,
                claim.ExpectedRevision,
                claim.ExpectedProviderRevision,
                claim.PreflightId,
                preflightMode,
                intent.TenantId),
            cancellationToken).ConfigureAwait(false);
        if (outcome.Outcome == "cancelled")
        {
            if (claim.Purpose == "credential-disable")
            {
                if (outcome.ResolvedTenant is not { Length: > 0 } resolvedTenant)
                    return false;
                await credentialStore.CancelDisableClaimAsync(
                    claim.OperationId, resolvedTenant, claim.RequestFingerprint, cancellationToken)
                    .ConfigureAwait(false);
            }
            else
            {
                if (!credentialStore.TryResolvePublicationReplayIsRecheck(claim, hasRecheck: true, out var isRecheck))
                    return false;
                await credentialStore.CancelPublicationClaimAsync(
                    ToPublicationClaim(claim, isRecheck), cancellationToken).ConfigureAwait(false);
            }
            return !await HasUnresolvedCredentialClaimAsync(intent.ProviderId, cancellationToken)
                .ConfigureAwait(false);
        }
        if (outcome.Outcome == "published" && outcome.Receipt is { } publication)
        {
            if (!credentialStore.TryResolvePublicationReplayIsRecheck(claim, hasRecheck: true, out var isRecheck))
                return false;
            await credentialStore.ReconcilePublishedFromReceiptAsync(
                ToPublicationClaim(claim, isRecheck), publication, cancellationToken).ConfigureAwait(false);
            return !await HasUnresolvedCredentialClaimAsync(intent.ProviderId, cancellationToken)
                .ConfigureAwait(false);
        }
        if (outcome.Outcome == "disabled" && outcome.DisableReceipt is { } disable)
        {
            await credentialStore.CompleteDisableAsync(
                new CompleteModelProviderCredentialDisable(
                    claim.OperationId,
                    disable.OriginalCredentialRevision,
                    disable.CredentialSlotId ?? claim.CredentialSlotId,
                    claim.Scope,
                    claim.ProjectId,
                    claim.ProviderId,
                    claim.ActorId,
                    claim.RequestFingerprint,
                    disable.ProviderRevision,
                    disable.ConfigurationHash,
                    disable.ResolvedTenant),
                cancellationToken).ConfigureAwait(false);
            return true;
        }
        return false;
    }

    private static ClaimModelProviderCredentialPublication ToPublicationClaim(
        ModelProviderCredentialWriteClaim claim, bool isRecheck) =>
        new(
            new ClaimModelProviderCredentialWrite(
                claim.OperationId,
                claim.ExpectedRevision,
                claim.CredentialSlotId,
                claim.Scope,
                claim.ProjectId,
                claim.ProviderId,
                claim.VaultSource,
                claim.SecretName,
                claim.ActorId),
            claim.ExpectedProviderRevision
                ?? throw new InvalidOperationException("The publication claim has no provider revision."),
            claim.Purpose ?? throw new InvalidOperationException("The publication claim has no purpose."),
            claim.Issuer ?? throw new InvalidOperationException("The publication claim has no issuer."),
            claim.Tenant ?? throw new InvalidOperationException("The publication claim has no tenant."),
            IsRecheck: isRecheck);

    private async Task LockProviderAsync(string providerId, CancellationToken cancellationToken)
    {
        var connection = (NpgsqlConnection)db.Database.GetDbConnection();
        var transaction = (NpgsqlTransaction)db.Database.CurrentTransaction!.GetDbTransaction();
        await using var command = new NpgsqlCommand(
            "SELECT pg_advisory_xact_lock(hashtextextended(@key, 0))", connection, transaction);
        command.Parameters.AddWithValue("key", providerId);
        _ = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
    }

    private static bool Matches(
        ModelProviderRemovalClaim claim, ModelProviderRemovalIntent intent,
        ModelProviderCredentialScope scope) =>
        claim.Scope == scope &&
        claim.ProjectId == intent.ProjectId &&
        claim.ProviderId == intent.ProviderId &&
        claim.ExpectedProviderRevision == intent.ExpectedRevision &&
        claim.TenantId == intent.TenantId &&
        claim.IntentFingerprint == intent.IntentFingerprint;

    private static ModelProviderRemovalReceipt CreateReceipt(
        ModelProviderRemovalIntent intent,
        ModelProviderRemovalReceiptOutcome outcome,
        Guid? slotId,
        long? revision) =>
        new(
            intent.OperationId, intent.Scope, intent.ProjectId, intent.ProviderId,
            intent.ExpectedRevision, intent.IntentFingerprint, intent.TenantId,
            outcome, slotId, revision);
}
