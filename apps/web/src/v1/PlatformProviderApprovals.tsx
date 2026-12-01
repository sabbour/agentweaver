import { Button } from '@fluentui/react-components';
import { useCallback, useEffect, useMemo, useRef, useState } from 'react';
import { useAuth } from './AuthContext';
import { GatewayError } from './api';
import type { PlatformEgressDestination } from './contracts';
import { ErrorNotice, Loading } from './pageParts';
import {
  buildProviderApprovalArtifact,
  providerApprovalIdentityKey,
  providerApprovalStatusLabel,
  readProviderApprovalAttempt,
  writeProviderApprovalAttempt,
  type PlatformPolicyWriteRequest,
  type StoredProviderApprovalAttempt,
} from './providerApproval';

const POLICY_WRITE_REASON = 'Approve one exact model provider host request.';

function requestError(reason: unknown): string {
  if (reason instanceof GatewayError) {
    if (reason.status === 400 || reason.status === 409)
      return 'The request or Policy revision changed. Refresh the status before starting a new approval.';
    if (reason.status === 401)
      return 'Sign in again before retrying this exact approval.';
    if (reason.status === 403)
      return 'This account is not authorized to approve Platform Policy changes.';
  }
  return 'The approval result is uncertain. Retry this exact request or check its status.';
}

function stopsExactRetry(reason: unknown): boolean {
  if (!(reason instanceof GatewayError)) return false;
  if (reason.status === 401 || reason.status === 403 || reason.status === 404)
    return true;
  if (reason.status === 400) return true;
  return reason.status === 409;
}

function allowsFreshApproval(reason: unknown): boolean {
  return reason instanceof GatewayError &&
    reason.status === 409 &&
    reason.code === 'revision_conflict';
}

function exactBinding(row: PlatformEgressDestination) {
  return {
    requestId: row.requestId,
    providerId: row.providerId,
    providerRevision: row.providerRevision,
    host: row.host,
    port: row.port,
  };
}

export function PlatformProviderApprovals({ tenantId }: { tenantId: string }) {
  const auth = useAuth();
  const [rows, setRows] = useState<PlatformEgressDestination[]>([]);
  const [nextCursor, setNextCursor] = useState<string | null>(null);
  const [loading, setLoading] = useState(true);
  const [failure, setFailure] = useState<string | null>(null);
  const [actionRequestId, setActionRequestId] = useState<string | null>(null);
  const [blocked, setBlocked] = useState<Record<string, string>>({});
  const loadGeneration = useRef(0);
  const identity = auth.authorizationContext;
  const identityKey = identity ? providerApprovalIdentityKey(identity) : null;
  const listProviderHostRequests = auth.listPlatformProviderHostRequests;

  const load = useCallback(async (cursor: string | null) => {
    const generation = loadGeneration.current + 1;
    loadGeneration.current = generation;
    if (!listProviderHostRequests) {
      setFailure('Provider host approvals could not load.');
      setLoading(false);
      return;
    }
    setLoading(true);
    setFailure(null);
    if (cursor === null) {
      setRows([]);
      setNextCursor(null);
    }
    try {
      const page = await listProviderHostRequests(tenantId, cursor);
      if (loadGeneration.current !== generation) return;
      if (!Array.isArray(page.destinations) ||
          (page.nextCursor !== null && typeof page.nextCursor !== 'string'))
        throw new GatewayError(502, { code: 'provider_host_request_response_invalid' },
          'Provider host approvals could not load.');
      setRows((prior) => cursor === null ? page.destinations : [...prior, ...page.destinations]);
      setNextCursor(page.nextCursor);
    } catch (reason) {
      if (loadGeneration.current !== generation) return;
      if (cursor === null)
        setRows([]);
      setFailure(reason instanceof GatewayError && reason.status === 403
        ? 'Only platform administrators can approve provider host requests.'
        : 'Provider host approvals could not load.');
    } finally {
      if (loadGeneration.current === generation) setLoading(false);
    }
  }, [listProviderHostRequests, tenantId]);

  useEffect(() => {
    setRows([]);
    setNextCursor(null);
    void load(null);
  }, [load]);

  const attempts = useMemo(() => {
    if (!identityKey) return new Map<string, StoredProviderApprovalAttempt>();
    const result = new Map<string, StoredProviderApprovalAttempt>();
    for (const row of rows) {
      const attempt = readProviderApprovalAttempt(identityKey, row.requestId);
      if (attempt) result.set(row.requestId, attempt);
    }
    return result;
  }, [identityKey, rows]);

  const saveAttempt = (attempt: StoredProviderApprovalAttempt) => {
    if (!writeProviderApprovalAttempt(attempt))
      throw new Error('This tab cannot save the exact approval request for retry.');
    setRows((current) => [...current]);
  };

  const saveStoppedAttempt = (attempt: StoredProviderApprovalAttempt, reason: unknown) => {
    const stopped = {
      ...attempt,
      retryState: allowsFreshApproval(reason)
        ? 'new-head' as const
        : stopsExactRetry(reason) ? 'stopped' as const : 'retryable' as const,
    };
    if (writeProviderApprovalAttempt(stopped))
      setRows((current) => [...current]);
  };

  const start = async (row: PlatformEgressDestination) => {
    if (!identityKey || !auth.getPlatformPolicyRevisionHistory ||
        !auth.readPlatformPolicyRevision || !auth.writePlatformPolicy)
      return;
    setActionRequestId(row.requestId);
    setBlocked((current) => ({ ...current, [row.requestId]: '' }));
    let attempt: StoredProviderApprovalAttempt | null = null;
    try {
      const history = await auth.getPlatformPolicyRevisionHistory(tenantId);
      if (history.policyId === null || history.snapshotRevision === null ||
          !history.items.some((item) => item.revision === history.snapshotRevision))
        throw new Error('The current Platform Policy baseline is unavailable.');
      const detail = await auth.readPlatformPolicyRevision(tenantId, history.snapshotRevision);
      if (detail.policyId !== history.policyId ||
          detail.revision !== history.snapshotRevision)
        throw new Error('The current Platform Policy baseline changed.');
      const artifact = await buildProviderApprovalArtifact(detail, row);
      const prepareRequest: PlatformPolicyWriteRequest = {
        expectedRevision: detail.revision,
        artifact,
        idempotencyKey: crypto.randomUUID(),
        reason: POLICY_WRITE_REASON,
        correlationId: crypto.randomUUID(),
        providerHostRequest: exactBinding(row),
      };
      attempt = {
        version: 1,
        identityKey,
        requestId: row.requestId,
        prepareRequest,
        commitIdempotencyKey: crypto.randomUUID(),
        preparationId: null,
        phase: 'preparing',
        committedRevision: null,
        retryState: 'retryable',
      };
      saveAttempt(attempt);
      const result = await auth.writePlatformPolicy(tenantId, prepareRequest);
      if (result.kind !== 'preparation' ||
          result.policyId !== detail.policyId ||
          result.expectedHeadRevision !== detail.revision ||
          result.proposedContentSha256 !== artifact.contentSha256)
        throw new Error('The Platform Policy preparation result did not match this request.');
      attempt = {
        ...attempt,
        preparationId: result.preparationId,
        phase: 'pending',
      };
      saveAttempt(attempt);
    } catch (reason) {
      const message = reason instanceof Error && !attempt
        ? reason.message
        : requestError(reason);
      setBlocked((current) => ({ ...current, [row.requestId]: message }));
      if (attempt) saveStoppedAttempt(attempt, reason);
    } finally {
      setActionRequestId(null);
    }
  };

  const retryPrepare = async (
    row: PlatformEgressDestination,
    attempt: StoredProviderApprovalAttempt,
  ) => {
    if (!auth.writePlatformPolicy) return;
    setActionRequestId(row.requestId);
    setBlocked((current) => ({ ...current, [row.requestId]: '' }));
    try {
      const result = await auth.writePlatformPolicy(tenantId, attempt.prepareRequest);
      if (result.kind !== 'preparation')
        throw new Error('The Platform Policy preparation result did not match this request.');
      saveAttempt({ ...attempt, preparationId: result.preparationId, phase: 'pending' });
    } catch (reason) {
      setBlocked((current) => ({ ...current, [row.requestId]: requestError(reason) }));
      saveStoppedAttempt(attempt, reason);
    } finally {
      setActionRequestId(null);
    }
  };

  const complete = async (
    row: PlatformEgressDestination,
    attempt: StoredProviderApprovalAttempt,
  ) => {
    if (!auth.writePlatformPolicy || !attempt.preparationId) return;
    setActionRequestId(row.requestId);
    setBlocked((current) => ({ ...current, [row.requestId]: '' }));
    const request: PlatformPolicyWriteRequest = {
      ...attempt.prepareRequest,
      idempotencyKey: attempt.commitIdempotencyKey,
      preparationId: attempt.preparationId,
    };
    try {
      const result = await auth.writePlatformPolicy(tenantId, request);
      if (result.kind !== 'write' ||
          result.contentSha256 !== attempt.prepareRequest.artifact.contentSha256)
        throw new Error('The Platform Policy approval result did not match this request.');
      saveAttempt({
        ...attempt,
        phase: 'accepted',
        committedRevision: result.revision,
      });
    } catch (reason) {
      setBlocked((current) => ({ ...current, [row.requestId]: requestError(reason) }));
      saveStoppedAttempt(attempt, reason);
    } finally {
      setActionRequestId(null);
    }
  };

  return (
    <section aria-label="Provider host approval">
      <h2>Provider host approval</h2>
      <p>
        Approve the exact saved host and port in Platform Policy. Preparing
        approval does not apply a Policy change.
      </p>
      <div className="v1-actions">
        <Button
          aria-label="Refresh provider approval status"
          onClick={() => void load(null)}
          disabledFocusable={loading}
        >
          Refresh status
        </Button>
      </div>
      {loading && <Loading label="Loading provider approval status" />}
      {failure && <ErrorNotice>{failure}</ErrorNotice>}
      {!loading && !failure && rows.length === 0 && (
        <p role="status">No provider host approvals are waiting.</p>
      )}
      {rows.length > 0 && (
        <ul className="v1-list">
          {rows.map((row) => {
            const attempt = attempts.get(row.requestId);
            const status = providerApprovalStatusLabel(row.approvalStatus);
            const liveSettled = row.approvalStatus === 'accepted' ||
              row.approvalStatus === 'enforced' ||
              row.approvalStatus === 'failed';
            const settled = liveSettled || attempt?.phase === 'accepted';
            const exactCompletion = !liveSettled && attempt?.phase === 'pending';
            const hardBlocked = attempt?.retryState === 'stopped' ||
              attempt?.retryState === 'new-head';
            const actionLoading = actionRequestId === row.requestId;
            return (
              <li key={row.destinationId}>
                <strong>{row.host}:{row.port}</strong>
                <div className="v1-muted">
                  {row.scope === 'project' ? row.projectId : 'Platform'} · {row.providerId} · revision {row.providerRevision}
                </div>
                <div role="status" aria-live="polite">{settled
                  ? liveSettled
                    ? status
                    : `Accepted at Policy revision ${attempt?.committedRevision}`
                  : exactCompletion
                    ? 'Pending — complete this exact saved approval in a separate action.'
                    : status}</div>
                {!settled && (
                  <div className="v1-actions">
                    {!attempt && (
                      <Button
                        appearance="primary"
                        disabledFocusable={actionLoading}
                        onClick={() => void start(row)}
                      >
                        {row.approvalStatus === 'pending' ? 'Start new approval' : 'Start approval'}
                      </Button>
                    )}
                    {attempt?.phase === 'preparing' && (
                      <Button
                        disabledFocusable={actionLoading || hardBlocked}
                        onClick={() => void retryPrepare(row, attempt)}
                      >
                        Retry exact preparation
                      </Button>
                    )}
                    {exactCompletion && (
                      <Button
                        appearance="primary"
                        disabledFocusable={actionLoading || hardBlocked}
                        onClick={() => void complete(row, attempt)}
                      >
                        Complete approval
                      </Button>
                    )}
                    {attempt?.retryState === 'new-head' && (
                      <Button
                        disabledFocusable={actionLoading}
                        onClick={() => void start(row)}
                      >
                        Start new approval
                      </Button>
                    )}
                  </div>
                )}
                {blocked[row.requestId] && <p role="alert">{blocked[row.requestId]}</p>}
              </li>
            );
          })}
        </ul>
      )}
      {nextCursor !== null && !loading && (
        <Button onClick={() => void load(nextCursor)}>Load more</Button>
      )}
    </section>
  );
}
