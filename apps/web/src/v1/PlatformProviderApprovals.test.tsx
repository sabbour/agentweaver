import { fireEvent, render, screen, waitFor } from '@testing-library/react';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import { GatewayError } from './api';
import type { PlatformEgressDestination } from './contracts';
import { PlatformProviderApprovals } from './PlatformProviderApprovals';

const auth = vi.hoisted(() => ({
  authorizationContext: {
    issuer: 'issuer',
    actorId: 'actor-1',
    tenantId: 'tenant-1',
  },
  listPlatformProviderHostRequests: vi.fn(),
  getPlatformPolicyRevisionHistory: vi.fn(),
  readPlatformPolicyRevision: vi.fn(),
  writePlatformPolicy: vi.fn(),
}));

vi.mock('./AuthContext', () => ({ useAuth: () => auth }));

function row(overrides: Partial<PlatformEgressDestination> = {}): PlatformEgressDestination {
  return {
    destinationId: 'destination-1',
    requestId: '11111111-1111-4111-8111-111111111111',
    host: 'provider.example',
    port: 443,
    state: 'requested',
    origin: 'modelProvider',
    scope: 'platform',
    projectId: null,
    tenantId: 'tenant-1',
    providerId: 'provider-1',
    providerRevision: 3,
    requestedBy: 'actor-1',
    requestedAt: '2026-01-01T00:00:00Z',
    approvalStatus: null,
    ...overrides,
  } as PlatformEgressDestination;
}

const data = JSON.stringify({
  agentweaver: {
    platform_egress: {
      profile: 'finite-network-v1',
      mode: 'Allowlist',
      approved: [],
      system: { catalog: 'hosted-copilot-v1', destinations: [] },
    },
  },
});

beforeEach(() => {
  sessionStorage.clear();
  auth.listPlatformProviderHostRequests.mockReset().mockResolvedValue({
    destinations: [row()],
    nextCursor: null,
  });
  auth.getPlatformPolicyRevisionHistory.mockReset().mockResolvedValue({
    scopeType: 'platform',
    scopeId: 'default',
    policyId: 'policy-1',
    snapshotRevision: 4,
    items: [{
      revision: 4,
      contentSha256: 'a'.repeat(64),
      createdAt: '2026-01-01T00:00:00Z',
    }],
    nextCursor: null,
  });
  auth.readPlatformPolicyRevision.mockReset().mockImplementation(async () => ({
    scopeType: 'platform',
    scopeId: 'default',
    policyId: 'policy-1',
    revision: 4,
    contentSha256: 'a'.repeat(64),
    createdAt: '2026-01-01T00:00:00Z',
    artifact: {
      manifest: 'name: policy\n',
      files: [{ relativePath: 'policy/data.json', content: data }],
      contentSha256: 'a'.repeat(64),
    },
  }));
  auth.writePlatformPolicy.mockReset();
});

describe('Platform provider approval', () => {
  it('prepares without automatically completing, then commits on a separate click', async () => {
    auth.writePlatformPolicy
      .mockImplementationOnce(async (_tenant: string, request: {
        artifact: { contentSha256: string };
      }) => ({
        kind: 'preparation',
        preparationId: '22222222-2222-4222-8222-222222222222',
        policyId: 'policy-1',
        proposedContentSha256: request.artifact.contentSha256,
        expectedHeadRevision: 4,
        state: 'pending',
        replayed: false,
      }))
      .mockImplementationOnce(async (_tenant: string, request: { artifact: { contentSha256: string } }) => ({
        kind: 'write',
        policyId: 'policy-1',
        revision: 5,
        contentSha256: request.artifact.contentSha256,
        replayed: false,
      }));
    render(<PlatformProviderApprovals tenantId="tenant-1" />);
    fireEvent.click(await screen.findByRole('button', { name: 'Start approval' }));
    expect(await screen.findByRole('button', { name: 'Complete approval' })).toBeTruthy();
    expect(auth.writePlatformPolicy).toHaveBeenCalledOnce();

    const prepareBody = auth.writePlatformPolicy.mock.calls[0][1];
    fireEvent.click(screen.getByRole('button', { name: 'Complete approval' }));
    await screen.findByText('Accepted at Policy revision 5');
    const commitBody = auth.writePlatformPolicy.mock.calls[1][1];
    expect(commitBody).toMatchObject({
      ...prepareBody,
      idempotencyKey: expect.any(String),
      preparationId: '22222222-2222-4222-8222-222222222222',
    });
    expect(commitBody.idempotencyKey).not.toBe(prepareBody.idempotencyKey);
  });

  it('retries an uncertain preparation with the exact saved body and key', async () => {
    auth.writePlatformPolicy
      .mockRejectedValueOnce(new TypeError('lost response'))
      .mockImplementationOnce(async (_tenant: string, request: {
        artifact: { contentSha256: string };
      }) => ({
        kind: 'preparation',
        preparationId: '22222222-2222-4222-8222-222222222222',
        policyId: 'policy-1',
        proposedContentSha256: request.artifact.contentSha256,
        expectedHeadRevision: 4,
        state: 'pending',
        replayed: true,
      }));
    render(<PlatformProviderApprovals tenantId="tenant-1" />);
    fireEvent.click(await screen.findByRole('button', { name: 'Start approval' }));
    const retry = await screen.findByRole('button', { name: 'Retry exact preparation' });
    const firstBody = auth.writePlatformPolicy.mock.calls[0][1];
    fireEvent.click(retry);
    await screen.findByRole('button', { name: 'Complete approval' });
    expect(auth.writePlatformPolicy.mock.calls[1][1]).toEqual(firstBody);
  });

  it('does not write on reload and offers a fresh approval for an owner-pending request', async () => {
    auth.listPlatformProviderHostRequests.mockResolvedValue({
      destinations: [row({ approvalStatus: 'pending' })],
      nextCursor: null,
    });
    render(<PlatformProviderApprovals tenantId="tenant-1" />);
    expect(await screen.findByRole('button', { name: 'Start new approval' })).toBeTruthy();
    expect(auth.writePlatformPolicy).not.toHaveBeenCalled();
    expect(screen.queryByRole('button', { name: 'Complete approval' })).toBeNull();
  });

  it('retries an uncertain completion with its exact saved preparation and key', async () => {
    auth.writePlatformPolicy
      .mockImplementationOnce(async (_tenant: string, request: {
        artifact: { contentSha256: string };
      }) => ({
        kind: 'preparation',
        preparationId: '22222222-2222-4222-8222-222222222222',
        policyId: 'policy-1',
        proposedContentSha256: request.artifact.contentSha256,
        expectedHeadRevision: 4,
        state: 'pending',
        replayed: false,
      }))
      .mockRejectedValueOnce(new TypeError('lost response'))
      .mockImplementationOnce(async (_tenant: string, request: {
        artifact: { contentSha256: string };
      }) => ({
        kind: 'write',
        policyId: 'policy-1',
        revision: 5,
        contentSha256: request.artifact.contentSha256,
        replayed: true,
      }));
    render(<PlatformProviderApprovals tenantId="tenant-1" />);
    fireEvent.click(await screen.findByRole('button', { name: 'Start approval' }));
    fireEvent.click(await screen.findByRole('button', { name: 'Complete approval' }));
    const retry = await screen.findByRole('button', { name: 'Complete approval' });
    const firstCommit = auth.writePlatformPolicy.mock.calls[1][1];
    fireEvent.click(retry);
    await screen.findByText('Accepted at Policy revision 5');
    expect(auth.writePlatformPolicy.mock.calls[2][1]).toEqual(firstCommit);
  });

  it.each([
    [401, 'unauthenticated'],
    [403, 'forbidden'],
    [409, 'provider_host_request_stale'],
  ])('does not retry a rejected request after status %s', async (status, code) => {
    auth.writePlatformPolicy.mockRejectedValue(
      new GatewayError(status as number, { code }, 'Rejected'),
    );
    render(<PlatformProviderApprovals tenantId="tenant-1" />);
    fireEvent.click(await screen.findByRole('button', { name: 'Start approval' }));
    await screen.findByRole('alert');
    await waitFor(() => expect(auth.writePlatformPolicy).toHaveBeenCalledOnce());
    expect(screen.getByRole('button', { name: 'Retry exact preparation' })
      .getAttribute('aria-disabled')).toBe('true');
    expect(auth.writePlatformPolicy).toHaveBeenCalledOnce();
  });

  it('offers a fresh approval only for a changed Policy head', async () => {
    auth.writePlatformPolicy.mockRejectedValue(
      new GatewayError(409, { code: 'revision_conflict' }, 'Conflict'),
    );
    render(<PlatformProviderApprovals tenantId="tenant-1" />);
    fireEvent.click(await screen.findByRole('button', { name: 'Start approval' }));
    expect(await screen.findByRole('button', { name: 'Start new approval' })).toBeTruthy();
  });

  it('keeps a head conflict stopped after rerender', async () => {
    auth.writePlatformPolicy.mockRejectedValue(
      new GatewayError(409, { code: 'revision_conflict' }, 'Conflict'),
    );
    const view = render(<PlatformProviderApprovals tenantId="tenant-1" />);
    fireEvent.click(await screen.findByRole('button', { name: 'Start approval' }));
    const fresh = await screen.findByRole('button', { name: 'Start new approval' });
    expect(screen.getByRole('button', { name: 'Retry exact preparation' })
      .getAttribute('aria-disabled')).toBe('true');
    view.unmount();
    render(<PlatformProviderApprovals tenantId="tenant-1" />);
    expect(await screen.findByRole('button', { name: 'Start new approval' })).toBeTruthy();
    expect(screen.getByRole('button', { name: 'Retry exact preparation' })
      .getAttribute('aria-disabled')).toBe('true');
    expect(fresh).toBeTruthy();
  });

  it('clears approval controls when refresh loses authorization', async () => {
    auth.listPlatformProviderHostRequests
      .mockResolvedValueOnce({ destinations: [row()], nextCursor: 'next' });
    render(<PlatformProviderApprovals tenantId="tenant-1" />);
    await screen.findByRole('button', { name: 'Start approval' });
    auth.listPlatformProviderHostRequests.mockRejectedValueOnce(
      new GatewayError(403, { code: 'forbidden' }, 'Forbidden'),
    );
    fireEvent.click(screen.getByRole('button', { name: 'Refresh provider approval status' }));
    await screen.findByRole('alert');
    expect(screen.queryByRole('button', { name: 'Start approval' })).toBeNull();
    expect(screen.queryByRole('button', { name: 'Load more' })).toBeNull();
  });

  it('shows owner Accepted and hides all writes', async () => {
    auth.listPlatformProviderHostRequests.mockResolvedValue({
      destinations: [row({ approvalStatus: 'accepted' })],
      nextCursor: null,
    });
    render(<PlatformProviderApprovals tenantId="tenant-1" />);
    await screen.findByText('Accepted');
    expect(screen.queryByRole('button', { name: /Start.*approval|Complete approval|Retry exact preparation/ }))
      .toBeNull();
    expect(screen.queryByText('Enforced')).toBeNull();
  });
});
