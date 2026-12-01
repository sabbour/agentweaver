using System.Data;
using Agentweaver.Abstractions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

namespace Agentweaver.Projects.Config;

internal sealed class ModelProviderRemovalException(string code, int statusCode) : Exception(code)
{
    public string Code { get; } = code;
    public int StatusCode { get; } = statusCode;
}

internal sealed class ModelProviderRemovalService(
    ProjectsConfigDbContext db,
    TimeProvider timeProvider,
    IModelProviderRemovalLegacyCheckClient? legacyCheckClient = null)
{
    private const int MaximumAttempts = 3;

    internal async Task<ModelProviderRemovalResponse> RemoveAsync(
        ProjectAuthorizationContext caller,
        ModelProviderBindingScope scope,
        string? projectId,
        string providerId,
        RemoveModelProviderRequest request,
        CancellationToken cancellationToken)
    {
        await AuthorizeAsync(caller, scope, projectId, cancellationToken).ConfigureAwait(false);
        if (!request.IsValid || !IsProviderId(providerId))
            throw new ModelProviderRemovalException("model_provider_draft_invalid_request", 400);

        var publicFingerprint = ModelProviderRemovalFingerprint.Create(new
        {
            request.OperationId,
            caller.Issuer,
            caller.ActorId,
            TenantId = caller.TenantId,
            Scope = scope.ToString(),
            projectId,
            providerId,
            request.ExpectedRevision,
        });

        // Pre-check authority replay, provider scope/revision, and Broker legacy disable claims outside DB locks.
        var earlyReplay = await ReadExactReplayAsync(
            request.OperationId, publicFingerprint, scope, projectId, providerId, cancellationToken)
            .ConfigureAwait(false);
        if (earlyReplay is not null)
            return new(request.OperationId, earlyReplay.State == ModelProviderRemovalState.Completed ? "complete" : "pending");
        if (await HasOperationIdCollisionAsync(request.OperationId, cancellationToken).ConfigureAwait(false))
            throw new ModelProviderRemovalException("model_provider_draft_conflict", 409);

        var precheckHead = await db.ModelProviderDrafts.AsNoTracking()
            .SingleOrDefaultAsync(item =>
                item.ProviderId == providerId &&
                item.Scope == scope &&
                item.ProjectId == projectId, cancellationToken)
            .ConfigureAwait(false);
        if (precheckHead is null || precheckHead.State == ModelProviderDraftState.Disabled)
            throw new ModelProviderRemovalException("model_provider_draft_not_found", 404);
        if (precheckHead.CurrentRevision != request.ExpectedRevision || precheckHead.CurrentRevision == long.MaxValue ||
            await db.ModelProviderRemovals.AsNoTracking()
                .AnyAsync(item => item.ProviderId == providerId, cancellationToken).ConfigureAwait(false))
            throw new ModelProviderRemovalException("model_provider_draft_conflict", 409);

        bool hasUnresolvedLegacy;
        try
        {
            var checkClient = legacyCheckClient ?? new UnavailableModelProviderRemovalLegacyCheckClient();
            hasUnresolvedLegacy = await checkClient.HasUnresolvedLegacyDisableClaimAsync(
                scope, projectId, providerId, cancellationToken).ConfigureAwait(false);
        }
        catch (ModelProviderRemovalException)
        {
            var concurrentReplay = await ReadExactReplayAsync(
                request.OperationId, publicFingerprint, scope, projectId, providerId, cancellationToken)
                .ConfigureAwait(false);
            if (concurrentReplay is not null)
                return new(request.OperationId, concurrentReplay.State == ModelProviderRemovalState.Completed ? "complete" : "pending");
            throw;
        }
        if (hasUnresolvedLegacy)
        {
            var concurrentReplay = await ReadExactReplayAsync(
                request.OperationId, publicFingerprint, scope, projectId, providerId, cancellationToken)
                .ConfigureAwait(false);
            if (concurrentReplay is not null)
                return new(request.OperationId, concurrentReplay.State == ModelProviderRemovalState.Completed ? "complete" : "pending");
            throw new ModelProviderRemovalException("model_provider_draft_conflict", 409);
        }

        for (var attempt = 0; attempt < MaximumAttempts; attempt++)
        {
            await using var transaction = await db.Database
                .BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken).ConfigureAwait(false);
            try
            {
                await LockAuthorityAsync(caller, scope, projectId, cancellationToken).ConfigureAwait(false);
                var replay = await ReadExactReplayAsync(
                    request.OperationId, publicFingerprint, scope, projectId, providerId, cancellationToken)
                    .ConfigureAwait(false);
                if (replay is not null)
                {
                    await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                    return new(request.OperationId, replay.State == ModelProviderRemovalState.Completed ? "complete" : "pending");
                }
                if (await HasOperationIdCollisionAsync(request.OperationId, cancellationToken).ConfigureAwait(false))
                    throw new ModelProviderRemovalException("model_provider_draft_conflict", 409);

                PlatformRuntimeHeadRecord? platformHead = null;
                if (scope == ModelProviderBindingScope.Platform)
                    platformHead = await LockPlatformHeadAsync(cancellationToken).ConfigureAwait(false);

                var head = await LockProviderHeadAsync(providerId, scope, projectId, cancellationToken)
                    .ConfigureAwait(false);
                if (head is null)
                    throw new ModelProviderRemovalException("model_provider_draft_not_found", 404);
                if (head.State == ModelProviderDraftState.Disabled)
                    throw new ModelProviderRemovalException("model_provider_draft_not_found", 404);
                if (head.CurrentRevision != request.ExpectedRevision || head.CurrentRevision == long.MaxValue)
                    throw new ModelProviderRemovalException("model_provider_draft_conflict", 409);
                if (await db.ModelProviderRemovals.AsNoTracking()
                        .AnyAsync(item => item.ProviderId == providerId, cancellationToken).ConfigureAwait(false))
                    throw new ModelProviderRemovalException("model_provider_draft_conflict", 409);
                head.RemovalFence = checked(head.RemovalFence + 1);

                var revision = await db.ModelProviderDraftRevisions.AsNoTracking()
                    .SingleAsync(item =>
                        item.ProviderId == providerId &&
                        item.ProviderRevision == head.CurrentRevision, cancellationToken)
                    .ConfigureAwait(false);
                var intentFingerprint = ModelProviderRemovalFingerprint.Create(new
                {
                    request.OperationId,
                    Scope = scope.ToString(),
                    projectId,
                    providerId,
                    request.ExpectedRevision,
                    TenantId = caller.TenantId,
                    caller.Issuer,
                    caller.ActorId,
                    revision.ConfigurationHash,
                    revision.CredentialSlotId,
                });

                if (platformHead is not null)
                    await RestoreHostedFallbackIfActiveAsync(
                        platformHead, providerId, caller.ActorId, cancellationToken).ConfigureAwait(false);

                db.ModelProviderRemovals.Add(new ModelProviderRemovalRecord
                {
                    OperationId = request.OperationId,
                    ProviderId = providerId,
                    Scope = scope,
                    ProjectId = projectId,
                    ExpectedRevision = request.ExpectedRevision,
                    TenantId = caller.TenantId,
                    Issuer = caller.Issuer,
                    ActorId = caller.ActorId,
                    RequestFingerprint = publicFingerprint,
                    IntentFingerprint = intentFingerprint,
                    ConfigurationHash = revision.ConfigurationHash,
                    CredentialSlotId = revision.CredentialSlotId,
                    State = ModelProviderRemovalState.Pending,
                    AcceptedAt = timeProvider.GetUtcNow(),
                });
                await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                return new(request.OperationId, "pending");
            }
            catch (Exception exception) when (IsSerializationOrUniqueConflict(exception))
            {
                await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                db.ChangeTracker.Clear();
                if (attempt + 1 >= MaximumAttempts)
                    throw new ModelProviderRemovalException("model_provider_draft_conflict", 409);
            }
            catch
            {
                db.ChangeTracker.Clear();
                throw;
            }
        }

        throw new ModelProviderRemovalException("model_provider_draft_conflict", 409);
    }

    internal async Task<ModelProviderRemovalPage> ReadPendingAsync(int pageSize, Guid? after, CancellationToken cancellationToken)
    {
        if (pageSize is < 1 or > 100)
            throw new ModelProviderRemovalException("model_provider_removal_invalid_request", 400);
        var rows = await db.ModelProviderRemovals.AsNoTracking()
            .Where(item => item.State == ModelProviderRemovalState.Pending &&
                (after == null || item.OperationId.CompareTo(after.Value) > 0))
            .OrderBy(item => item.OperationId)
            .Take(pageSize + 1)
            .ToArrayAsync(cancellationToken).ConfigureAwait(false);
        var items = rows.Take(pageSize).Select(ToIntent).ToArray();
        return new(items, rows.Length > pageSize ? rows[pageSize - 1].OperationId : null);
    }

    internal async Task<ModelProviderRemovalResponse> FinalizeAsync(
        ModelProviderRemovalReceipt receipt,
        CancellationToken cancellationToken)
    {
        if (!receipt.IsValid)
            throw new ModelProviderRemovalException("model_provider_removal_receipt_invalid", 400);
        await using var transaction = await db.Database
            .BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken).ConfigureAwait(false);
        try
        {
            var removal = await db.ModelProviderRemovals.SingleOrDefaultAsync(
                item => item.OperationId == receipt.OperationId, cancellationToken).ConfigureAwait(false);
            if (removal is null)
                throw new ModelProviderRemovalException("model_provider_draft_not_found", 404);
            if (removal.State == ModelProviderRemovalState.Completed)
            {
                RequireExactReceipt(removal, receipt);
                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                return new(receipt.OperationId, "complete");
            }

            if (removal.Scope != receipt.Scope || removal.ProjectId != receipt.ProjectId ||
                removal.ProviderId != receipt.ProviderId || removal.ExpectedRevision != receipt.ExpectedRevision ||
                removal.TenantId != receipt.TenantId || removal.IntentFingerprint != receipt.IntentFingerprint)
                throw new ModelProviderRemovalException("model_provider_removal_receipt_conflict", 409);
            if (removal.CredentialSlotId is { } expectedSlot &&
                (receipt.Outcome != ModelProviderRemovalReceiptOutcome.SlotDisabled ||
                 receipt.CredentialSlotId != expectedSlot || receipt.CredentialRevision is null))
                throw new ModelProviderRemovalException("model_provider_removal_receipt_conflict", 409);

            var connection = (NpgsqlConnection)db.Database.GetDbConnection();
            var dbTransaction = (NpgsqlTransaction)transaction.GetDbTransaction();
            await using (var lockCommand = new NpgsqlCommand(
                "SELECT provider_id FROM projects_config.model_providers WHERE provider_id = @id FOR UPDATE",
                connection, dbTransaction))
            {
                lockCommand.Parameters.AddWithValue("id", removal.ProviderId);
                if (await lockCommand.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is null)
                    throw new ModelProviderRemovalException("model_provider_draft_not_found", 404);
            }
            var head = await db.ModelProviderDrafts.SingleAsync(item =>
                item.ProviderId == removal.ProviderId, cancellationToken).ConfigureAwait(false);
            if (head.CurrentRevision != removal.ExpectedRevision ||
                head.Scope != removal.Scope || head.ProjectId != removal.ProjectId)
                throw new ModelProviderRemovalException("model_provider_removal_receipt_conflict", 409);
            var current = await db.ModelProviderDraftRevisions.AsNoTracking().SingleAsync(item =>
                item.ProviderId == removal.ProviderId && item.ProviderRevision == removal.ExpectedRevision,
                cancellationToken).ConfigureAwait(false);
            var nextRevision = checked(removal.ExpectedRevision + 1);
            var now = timeProvider.GetUtcNow();
            head.State = ModelProviderDraftState.Disabled;
            head.CurrentRevision = nextRevision;
            head.UpdatedByActorId = removal.ActorId;
            head.UpdatedAt = now;
            db.ModelProviderDraftRevisions.Add(new ModelProviderDraftRevisionRecord
            {
                ProviderId = current.ProviderId,
                Scope = current.Scope,
                ProjectId = current.ProjectId,
                ProviderRevision = nextRevision,
                OperationId = removal.OperationId,
                RequestFingerprint = removal.IntentFingerprint,
                DisplayName = current.DisplayName,
                ProviderType = current.ProviderType,
                BaseUrl = current.BaseUrl,
                Deployment = current.Deployment,
                WireApi = current.WireApi,
                AzureApiVersion = current.AzureApiVersion,
                ReasoningEfforts = current.ReasoningEfforts,
                PromptCapacityTokens = current.PromptCapacityTokens,
                ConfigurationHash = current.ConfigurationHash,
                CredentialVersion = null,
                CredentialSlotId = null,
                CredentialSecretId = null,
                RateCardId = current.RateCardId,
                RateCardVersion = current.RateCardVersion,
                RateCardPinJson = null,
                CreatedByActorId = removal.ActorId,
                CreatedAt = now,
            });
            removal.State = ModelProviderRemovalState.Completed;
            removal.CompletedAt = now;
            removal.ReceiptOutcome = receipt.Outcome;
            removal.ReceiptCredentialSlotId = receipt.CredentialSlotId;
            removal.ReceiptCredentialRevision = receipt.CredentialRevision;
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return new(receipt.OperationId, "complete");
        }
        catch
        {
            db.ChangeTracker.Clear();
            throw;
        }
    }

internal async Task<ModelProviderCredentialCancelResponse> DrainCredentialClaimAsync(
    DrainModelProviderRemovalCredentialClaimRequest request,
    CancellationToken cancellationToken)
{
    if (request.RemovalOperationId == Guid.Empty ||
        request.CredentialOperationId == Guid.Empty ||
        request.CredentialSlotId == Guid.Empty ||
        request.ExpectedCredentialRevision < 0 ||
        (request.PreflightId is null && string.IsNullOrWhiteSpace(request.TenantId)) ||
        string.IsNullOrWhiteSpace(request.RemovalTenantId))
        throw new ModelProviderRemovalException("model_provider_removal_invalid_request", 400);
    await using var transaction = await db.Database
        .BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken).ConfigureAwait(false);
    var removal = await db.ModelProviderRemovals.AsNoTracking().SingleOrDefaultAsync(item =>
        item.OperationId == request.RemovalOperationId, cancellationToken).ConfigureAwait(false);
    if (removal is null || removal.State != ModelProviderRemovalState.Pending ||
        removal.IntentFingerprint != request.RemovalIntentFingerprint ||
        removal.Scope != request.Scope || removal.ProjectId != request.ProjectId ||
        removal.ProviderId != request.ProviderId || removal.TenantId != request.RemovalTenantId)
        throw new ModelProviderRemovalException("model_provider_removal_receipt_conflict", 409);

    var head = await LockProviderHeadAsync(
        request.ProviderId, request.Scope, request.ProjectId, cancellationToken).ConfigureAwait(false);
    if (head is null || head.State == ModelProviderDraftState.Disabled || head.RemovalFence <= 0)
        throw new ModelProviderRemovalException("model_provider_removal_receipt_conflict", 409);

    var existing = await db.ModelProviderCredentialOperations.AsNoTracking()
        .SingleOrDefaultAsync(item => item.OperationId == request.CredentialOperationId, cancellationToken)
        .ConfigureAwait(false);
    ModelProviderCredentialPreflightRecord? matchingPreflight = null;
    if (request.PreflightId is { } preflightId)
    {
        matchingPreflight = await db.ModelProviderCredentialPreflights.AsNoTracking()
            .SingleOrDefaultAsync(item => item.PreflightId == preflightId, cancellationToken)
            .ConfigureAwait(false);
        if (matchingPreflight is null ||
            matchingPreflight.OperationId != request.CredentialOperationId ||
            matchingPreflight.Scope != request.Scope ||
            matchingPreflight.ProjectId != request.ProjectId ||
            matchingPreflight.ProviderId != request.ProviderId ||
            matchingPreflight.Issuer != request.Issuer ||
            matchingPreflight.ActorId != request.ActorId ||
            (request.PreflightMode is not null && matchingPreflight.Mode != request.PreflightMode) ||
            (request.TenantId is not null && matchingPreflight.TenantId != request.TenantId))
            throw new ModelProviderRemovalException("model_provider_credential_claim_unresolved", 409);
    }
    else if (string.IsNullOrWhiteSpace(request.TenantId))
    {
        throw new ModelProviderRemovalException("model_provider_removal_invalid_request", 400);
    }
    else if (request.PreflightMode is not null)
    {
        matchingPreflight = await db.ModelProviderCredentialPreflights.AsNoTracking()
            .Where(item =>
                item.OperationId == request.CredentialOperationId &&
                item.Mode == request.PreflightMode &&
                item.Scope == request.Scope &&
                item.ProjectId == request.ProjectId &&
                item.ProviderId == request.ProviderId &&
                item.Issuer == request.Issuer &&
                item.ActorId == request.ActorId &&
                item.TenantId == request.TenantId)
            .OrderByDescending(item => item.IssuedAt)
            .ThenByDescending(item => item.PreflightId)
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);
    }

    var resolvedTenant = matchingPreflight?.TenantId ?? request.TenantId!;
    if (existing is not null)
    {
        if (existing.Scope != request.Scope || existing.ProjectId != request.ProjectId ||
            existing.ProviderId != request.ProviderId || existing.Issuer != request.Issuer ||
            existing.ActorId != request.ActorId || existing.OriginalTenant != resolvedTenant)
            throw new ModelProviderRemovalException("model_provider_removal_receipt_conflict", 409);
        if (existing.OperationKind == ModelProviderCredentialOperationKind.Publish &&
            (existing.CredentialSlotId != request.CredentialSlotId ||
             existing.ExpectedProviderRevision != request.ExpectedProviderRevision))
            throw new ModelProviderRemovalException("model_provider_removal_receipt_conflict", 409);
        if (existing.OperationKind == ModelProviderCredentialOperationKind.Disable &&
            (existing.CredentialSlotId != request.CredentialSlotId ||
             existing.OriginalCredentialRevision != request.ExpectedCredentialRevision ||
             (request.ExpectedProviderRevision is { } expectedProv &&
              existing.OriginalProviderRevision != expectedProv)))
            throw new ModelProviderRemovalException("model_provider_removal_receipt_conflict", 409);
        var result = existing.OperationKind switch
        {
            ModelProviderCredentialOperationKind.Publish => new ModelProviderCredentialCancelResponse(
                existing.OperationId, "published",
                new ModelProviderCredentialPublicationReceipt(
                    existing.OperationId, existing.Scope, existing.ProjectId, existing.ProviderId,
                    existing.ProviderRevision!.Value, existing.CredentialVersion!,
                    existing.ConfigurationHash!,
                    new ModelCredentialIdentity(
                        existing.CredentialSlotId!.Value, existing.Scope,
                        existing.ProjectId, existing.ProviderId),
                    new SecretRef(existing.CredentialSecretId!, existing.CredentialVersion!))
                {
                    ProviderState = existing.ProviderState,
                }, null, existing.OriginalTenant),
            ModelProviderCredentialOperationKind.Disable => new ModelProviderCredentialCancelResponse(
                existing.OperationId, "disabled", null,
                new ModelProviderCredentialDisableReceipt(
                    existing.OperationId, existing.Scope, existing.ProjectId, existing.ProviderId,
                    existing.OriginalProviderRevision!.Value, existing.ProviderRevision!.Value,
                    existing.OriginalCredentialRevision!.Value, existing.CredentialSlotId,
                    existing.ConfigurationHash!, existing.OriginalTenant),
                existing.OriginalTenant),
            ModelProviderCredentialOperationKind.Cancel => new ModelProviderCredentialCancelResponse(
                existing.OperationId, "cancelled", null, null, existing.OriginalTenant),
            _ => throw new ModelProviderRemovalException("model_provider_removal_receipt_conflict", 409),
        };
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return result;
    }

    var preflight = matchingPreflight;

    Guid originalMembershipId;
    long originalMembershipRevision;
    Guid currentAssignmentId;
    long currentAssignmentRevision;
    if (preflight is not null)
    {
        originalMembershipId = preflight.MembershipId;
        originalMembershipRevision = preflight.MembershipRevision;
        currentAssignmentId = preflight.AssignmentId;
        currentAssignmentRevision = preflight.AssignmentRevision;
    }
    else if (request.PreflightId is null && request.ExpectedProviderRevision is { } expectedProviderRevision)
    {
        if (head.CurrentRevision != expectedProviderRevision)
            throw new ModelProviderRemovalException("model_provider_removal_receipt_conflict", 409);
        var currentRevision = await db.ModelProviderDraftRevisions.AsNoTracking()
            .SingleAsync(item => item.ProviderId == head.ProviderId && item.ProviderRevision == head.CurrentRevision, cancellationToken)
            .ConfigureAwait(false);
        if (currentRevision.CredentialSlotId is { } boundSlotId && boundSlotId != request.CredentialSlotId)
            throw new ModelProviderRemovalException("model_provider_removal_receipt_conflict", 409);
        var membership = await db.TenantMemberships.AsNoTracking()
            .SingleOrDefaultAsync(item =>
                item.Issuer == request.Issuer &&
                item.Subject == request.ActorId &&
                item.TenantId == resolvedTenant &&
                item.State == ProjectAuthorityRecordState.Active, cancellationToken)
            .ConfigureAwait(false);
        if (membership is null)
            throw new ModelProviderRemovalException("model_provider_credential_claim_unresolved", 409);
        var assignment = await db.RoleAssignments.AsNoTracking()
            .Where(item =>
                item.MembershipId == membership.MembershipId &&
                item.State == ProjectAuthorityRecordState.Active &&
                (request.Scope == ModelProviderBindingScope.Platform
                    ? item.ResourceType == ProjectAuthorityResourceType.Platform &&
                      item.ResourceId == ProjectAuthorizationOwner.PlatformResourceId &&
                      item.Role == ProjectAuthorityRole.PlatformAdmin
                    : (item.ResourceType == ProjectAuthorityResourceType.Platform &&
                       item.ResourceId == ProjectAuthorizationOwner.PlatformResourceId &&
                       item.Role == ProjectAuthorityRole.PlatformAdmin) ||
                      (item.ResourceType == ProjectAuthorityResourceType.Project &&
                       item.ResourceId == request.ProjectId &&
                       item.Role == ProjectAuthorityRole.Owner)))
            .OrderBy(item => item.ResourceType == ProjectAuthorityResourceType.Project ? 0 : 1)
            .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        if (assignment is null)
            throw new ModelProviderRemovalException("model_provider_credential_claim_unresolved", 409);
        originalMembershipId = membership.MembershipId;
        originalMembershipRevision = membership.Revision;
        currentAssignmentId = assignment.AssignmentId;
        currentAssignmentRevision = assignment.Revision;
    }
    else
    {
        throw new ModelProviderRemovalException("model_provider_credential_claim_unresolved", 409);
    }

    var now = timeProvider.GetUtcNow();
    db.ModelProviderCredentialOperations.Add(new ModelProviderCredentialOperationRecord
    {
        OperationId = request.CredentialOperationId,
        OperationKind = ModelProviderCredentialOperationKind.Cancel,
        ProviderId = request.ProviderId,
        Scope = request.Scope,
        ProjectId = request.ProjectId,
        OriginalTenant = resolvedTenant,
        OriginalMembershipId = originalMembershipId,
        OriginalMembershipRevision = originalMembershipRevision,
        CurrentMembershipId = originalMembershipId,
        CurrentMembershipRevision = originalMembershipRevision,
        CurrentAssignmentId = currentAssignmentId,
        CurrentAssignmentRevision = currentAssignmentRevision,
        Issuer = request.Issuer,
        ActorId = request.ActorId,
        RequestFingerprint = ModelProviderRemovalFingerprint.Create(new
        {
            Kind = "provider-removal-claim-cancel",
            request.CredentialOperationId,
            request.Scope,
            request.ProjectId,
            request.ProviderId,
            TenantId = resolvedTenant,
            request.Issuer,
            request.ActorId,
        }),
        RecordedAt = now,
    });
    await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    return new(request.CredentialOperationId, "cancelled", null, null, resolvedTenant);
}

    internal async Task<ModelProviderRemovalResponse> ReplayAsync(
        ProjectAuthorizationContext caller,
        ModelProviderBindingScope scope,
        string? projectId,
        string providerId,
        RemoveModelProviderRequest request,
        CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < MaximumAttempts; attempt++)
        {
            await using var transaction = await db.Database
                .BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken).ConfigureAwait(false);
            try
            {
                await LockAuthorityAsync(caller, scope, projectId, cancellationToken).ConfigureAwait(false);
                var fingerprint = ModelProviderRemovalFingerprint.Create(new
                {
                    request.OperationId,
                    caller.Issuer,
                    caller.ActorId,
                    TenantId = caller.TenantId,
                    Scope = scope.ToString(),
                    projectId,
                    providerId,
                    request.ExpectedRevision,
                });
                var row = await ReadExactReplayAsync(
                    request.OperationId, fingerprint, scope, projectId, providerId, cancellationToken)
                    .ConfigureAwait(false);
                if (row is null)
                {
                    if (await db.ModelProviderDraftRevisions.AsNoTracking().AnyAsync(item =>
                            item.OperationId == request.OperationId, cancellationToken).ConfigureAwait(false) ||
                        await db.ModelProviderCredentialOperations.AsNoTracking().AnyAsync(item =>
                            item.OperationId == request.OperationId, cancellationToken).ConfigureAwait(false) ||
                        await db.ModelProviderCredentialPreflights.AsNoTracking().AnyAsync(item =>
                            item.OperationId == request.OperationId, cancellationToken).ConfigureAwait(false) ||
                        await db.ModelProviderHostRequests.AsNoTracking().AnyAsync(item =>
                            item.OperationId == request.OperationId, cancellationToken).ConfigureAwait(false))
                        throw new ModelProviderRemovalException("model_provider_draft_conflict", 409);
                    throw new ModelProviderRemovalException("provider_removal_unavailable", 503);
                }
                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                return new(request.OperationId, row.State == ModelProviderRemovalState.Completed ? "complete" : "pending");
            }
            catch (Exception exception) when (IsSerializationOrUniqueConflict(exception))
            {
                await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                db.ChangeTracker.Clear();
                if (attempt + 1 >= MaximumAttempts)
                    throw new ModelProviderRemovalException("model_provider_draft_conflict", 409);
            }
            catch
            {
                db.ChangeTracker.Clear();
                throw;
            }
        }

        throw new ModelProviderRemovalException("model_provider_draft_conflict", 409);
    }

    private async Task AuthorizeAsync(
        ProjectAuthorizationContext caller,
        ModelProviderBindingScope scope,
        string? projectId,
        CancellationToken cancellationToken)
    {
        caller.RequireScope(ProjectAuthorizationOwner.ApiReadScope);
        caller.RequireScope(ProjectAuthorizationOwner.ProjectAdminScope);
        var currentMembership = await db.TenantMemberships.AsNoTracking().SingleOrDefaultAsync(item =>
            item.MembershipId == caller.MembershipId &&
            item.Issuer == caller.Issuer &&
            item.Subject == caller.ActorId &&
            item.TenantId == caller.TenantId &&
            item.Revision == caller.MembershipRevision &&
            item.State == ProjectAuthorityRecordState.Active, cancellationToken).ConfigureAwait(false);
        if (currentMembership is null)
            throw ProjectConfigException.Forbidden();
        if (scope == ModelProviderBindingScope.Platform)
        {
            caller.RequireUnboundRequest();
            if (!await HasRoleAsync(caller, ProjectAuthorityResourceType.Platform,
                    ProjectAuthorizationOwner.PlatformResourceId, ProjectAuthorityRole.PlatformAdmin,
                    cancellationToken).ConfigureAwait(false))
                throw ProjectConfigException.Forbidden();
            return;
        }
        if (scope != ModelProviderBindingScope.Project || projectId is null)
            throw new ModelProviderRemovalException("model_provider_draft_invalid_request", 400);
        caller.RequireResourceBinding(projectId);
        if (!string.Equals(caller.BoundProjectId, projectId, StringComparison.Ordinal) ||
            caller.BoundRunId is not null)
            throw ProjectConfigException.Forbidden();
        var platformAdmin = await HasRoleAsync(caller, ProjectAuthorityResourceType.Platform,
            ProjectAuthorizationOwner.PlatformResourceId, ProjectAuthorityRole.PlatformAdmin, cancellationToken)
            .ConfigureAwait(false);
        var owner = await HasRoleAsync(caller, ProjectAuthorityResourceType.Project,
            projectId, ProjectAuthorityRole.Owner, cancellationToken).ConfigureAwait(false);
        if (!platformAdmin && !owner)
            throw ProjectConfigException.Forbidden();
        var project = await db.Projects.AsNoTracking().SingleOrDefaultAsync(item =>
            item.ProjectId == projectId, cancellationToken).ConfigureAwait(false);
        if (project is null || project.State != ProjectLifecycleState.Active ||
            (!platformAdmin && project.TenantId != caller.TenantId))
            throw new ModelProviderRemovalException("model_provider_draft_not_found", 404);
    }

    private async Task LockAuthorityAsync(
        ProjectAuthorizationContext caller,
        ModelProviderBindingScope scope,
        string? projectId,
        CancellationToken cancellationToken)
    {
        await AuthorizeAsync(caller, scope, projectId, cancellationToken).ConfigureAwait(false);
        var grants = caller.Grants.Where(grant =>
            scope == ModelProviderBindingScope.Platform
                ? grant.ResourceType == ProjectAuthorityResourceType.Platform &&
                  grant.ResourceId == ProjectAuthorizationOwner.PlatformResourceId &&
                  grant.Role == ProjectAuthorityRole.PlatformAdmin
                : grant.ResourceType == ProjectAuthorityResourceType.Platform &&
                  grant.ResourceId == ProjectAuthorizationOwner.PlatformResourceId &&
                  grant.Role == ProjectAuthorityRole.PlatformAdmin ||
                  grant.ResourceType == ProjectAuthorityResourceType.Project &&
                  grant.ResourceId == projectId &&
                  grant.Role == ProjectAuthorityRole.Owner).ToArray();
        if (grants.Length == 0)
            throw ProjectConfigException.Forbidden();
        var connection = (NpgsqlConnection)db.Database.GetDbConnection();
        var transaction = (NpgsqlTransaction)db.Database.CurrentTransaction!.GetDbTransaction();
        foreach (var grant in grants)
        {
            await using var lockCommand = new NpgsqlCommand(
                """
                SELECT projects_config.lock_credential_publication_authority(
                    @membership_id, @issuer, @subject, @tenant_id, @membership_revision,
                    @assignment_id, @assignment_revision, @scope, @project_id)
                """,
                connection,
                transaction);
            lockCommand.Parameters.AddWithValue("membership_id", caller.MembershipId);
            lockCommand.Parameters.AddWithValue("issuer", caller.Issuer);
            lockCommand.Parameters.AddWithValue("subject", caller.ActorId);
            lockCommand.Parameters.AddWithValue("tenant_id", caller.TenantId);
            lockCommand.Parameters.AddWithValue("membership_revision", caller.MembershipRevision);
            lockCommand.Parameters.AddWithValue("assignment_id", grant.AssignmentId);
            lockCommand.Parameters.AddWithValue("assignment_revision", grant.Revision);
            lockCommand.Parameters.AddWithValue("scope", scope.ToString());
            lockCommand.Parameters.AddWithValue("project_id", (object?)projectId ?? DBNull.Value);

            var lockResult = await lockCommand.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string;
            if (string.Equals(lockResult, "project_missing", StringComparison.Ordinal))
                throw new ModelProviderRemovalException("model_provider_draft_not_found", 404);
            if (string.Equals(lockResult, "authorized", StringComparison.Ordinal))
                return;
        }
        throw ProjectConfigException.Forbidden();
    }

    private Task<bool> HasRoleAsync(
        ProjectAuthorizationContext caller,
        ProjectAuthorityResourceType resourceType,
        string resourceId,
        ProjectAuthorityRole role,
        CancellationToken cancellationToken) =>
        db.RoleAssignments.AsNoTracking().AnyAsync(item =>
            item.MembershipId == caller.MembershipId &&
            item.ResourceType == resourceType &&
            item.ResourceId == resourceId &&
            item.Role == role &&
            item.State == ProjectAuthorityRecordState.Active, cancellationToken);

    private async Task<bool> HasOperationIdCollisionAsync(
        Guid operationId, CancellationToken cancellationToken) =>
        await db.ModelProviderDraftRevisions.AsNoTracking().AnyAsync(item =>
                item.OperationId == operationId, cancellationToken).ConfigureAwait(false) ||
        await db.ModelProviderCredentialOperations.AsNoTracking().AnyAsync(item =>
                item.OperationId == operationId, cancellationToken).ConfigureAwait(false) ||
        await db.ModelProviderCredentialPreflights.AsNoTracking().AnyAsync(item =>
                item.OperationId == operationId, cancellationToken).ConfigureAwait(false) ||
        await db.ModelProviderHostRequests.AsNoTracking().AnyAsync(item =>
                item.OperationId == operationId, cancellationToken).ConfigureAwait(false);

    private async Task<ModelProviderRemovalRecord?> ReadExactReplayAsync(
        Guid operationId,
        string publicFingerprint,
        ModelProviderBindingScope scope,
        string? projectId,
        string providerId,
        CancellationToken cancellationToken)
    {
        var existing = await db.ModelProviderRemovals.AsNoTracking()
            .SingleOrDefaultAsync(item => item.OperationId == operationId, cancellationToken)
            .ConfigureAwait(false);
        if (existing is null)
            return null;
        if (existing.RequestFingerprint != publicFingerprint ||
            existing.Scope != scope || existing.ProjectId != projectId || existing.ProviderId != providerId)
            throw new ModelProviderRemovalException("model_provider_draft_conflict", 409);
        return existing;
    }

    private async Task<PlatformRuntimeHeadRecord> LockPlatformHeadAsync(CancellationToken cancellationToken)
    {
        var connection = (NpgsqlConnection)db.Database.GetDbConnection();
        var transaction = (NpgsqlTransaction)db.Database.CurrentTransaction!.GetDbTransaction();
        await using var command = new NpgsqlCommand(
            "SELECT id FROM projects_config.platform_runtime_heads WHERE id = 'default' FOR UPDATE",
            connection, transaction);
        if (await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is null)
            throw new InvalidOperationException("The platform runtime head row is missing.");
        return await db.PlatformRuntimeHeads.SingleAsync(item =>
            item.Id == PlatformRuntimeHeadRecord.SingletonId, cancellationToken).ConfigureAwait(false);
    }

    private async Task<ModelProviderDraftHeadRecord?> LockProviderHeadAsync(
        string providerId, ModelProviderBindingScope scope, string? projectId, CancellationToken cancellationToken)
    {
        var connection = (NpgsqlConnection)db.Database.GetDbConnection();
        var transaction = (NpgsqlTransaction)db.Database.CurrentTransaction!.GetDbTransaction();
        await using var command = new NpgsqlCommand(
            "SELECT provider_id FROM projects_config.model_providers WHERE provider_id = @id AND scope = @scope AND project_id IS NOT DISTINCT FROM @project FOR UPDATE",
            connection, transaction);
        command.Parameters.AddWithValue("id", providerId);
        command.Parameters.AddWithValue("scope", scope.ToString());
        command.Parameters.AddWithValue("project", (object?)projectId ?? DBNull.Value);
        if (await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is null)
            return null;
        return await db.ModelProviderDrafts.SingleAsync(item => item.ProviderId == providerId, cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task RestoreHostedFallbackIfActiveAsync(
        PlatformRuntimeHeadRecord head, string providerId, string actorId, CancellationToken cancellationToken)
    {
        if (head.CurrentRevision == 0)
            return;
        var current = await db.PlatformRuntimeRevisions.AsNoTracking().SingleAsync(item =>
            item.Revision == head.CurrentRevision, cancellationToken).ConfigureAwait(false);
        var defaults = ProjectsConfigService.Deserialize<PlatformRuntimeDefaults>(current.ConfigurationJson);
        if (defaults.ModelDefaultSwitch.Mode != PlatformModelDefaultSwitchMode.Active ||
            defaults.ModelDefaultSwitch.ActiveProviderId != providerId)
            return;
        var nextRevision = checked(head.CurrentRevision + 1);
        var now = timeProvider.GetUtcNow();
        db.PlatformRuntimeRevisions.Add(new PlatformRuntimeRevisionRecord
        {
            HeadId = PlatformRuntimeHeadRecord.SingletonId,
            Revision = nextRevision,
            ConfigurationJson = ProjectsConfigService.Serialize(
                ProjectsConfigService.RestoreHostedPlatformFallbacks(defaults)),
            UpdatedByActorId = actorId,
            CreatedAt = now,
        });
        head.CurrentRevision = nextRevision;
    }

    private static ModelProviderRemovalIntent ToIntent(ModelProviderRemovalRecord row) =>
        new(
            row.OperationId, row.Scope, row.ProjectId, row.ProviderId, row.ExpectedRevision,
            row.TenantId, row.Issuer, row.ActorId, row.ConfigurationHash,
            row.CredentialSlotId, row.IntentFingerprint);

    private static void RequireExactReceipt(
        ModelProviderRemovalRecord removal, ModelProviderRemovalReceipt receipt)
    {
        if (removal.Scope != receipt.Scope || removal.ProjectId != receipt.ProjectId ||
            removal.ProviderId != receipt.ProviderId || removal.ExpectedRevision != receipt.ExpectedRevision ||
            removal.TenantId != receipt.TenantId || removal.IntentFingerprint != receipt.IntentFingerprint ||
            removal.ReceiptOutcome != receipt.Outcome ||
            removal.ReceiptCredentialSlotId != receipt.CredentialSlotId ||
            removal.ReceiptCredentialRevision != receipt.CredentialRevision)
            throw new ModelProviderRemovalException("model_provider_removal_receipt_conflict", 409);
    }

    private static bool IsSerializationOrUniqueConflict(Exception exception) =>
        exception is DbUpdateConcurrencyException ||
        exception is DbUpdateException { InnerException: PostgresException { SqlState:
            PostgresErrorCodes.UniqueViolation or PostgresErrorCodes.SerializationFailure or
            PostgresErrorCodes.LockNotAvailable or PostgresErrorCodes.DeadlockDetected } } ||
        exception is PostgresException { SqlState:
            PostgresErrorCodes.UniqueViolation or PostgresErrorCodes.SerializationFailure or
            PostgresErrorCodes.LockNotAvailable or PostgresErrorCodes.DeadlockDetected };

    private static bool IsProviderId(string value) =>
        value is { Length: > 0 and <= 128 } &&
        value.All(character => char.IsAsciiLetterOrDigit(character) ||
            character is '.' or '_' or '-' or ':');
}
