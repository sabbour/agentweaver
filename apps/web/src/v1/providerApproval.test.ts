import { beforeEach, describe, expect, it } from 'vitest';
import type { PlatformPolicyRevisionReadResult } from './platformPolicyContracts';
import {
  buildProviderApprovalArtifact,
  parsePlatformPolicyWriteResponse,
  readProviderApprovalAttempt,
  writeProviderApprovalAttempt,
  type StoredProviderApprovalAttempt,
} from './providerApproval';

const networkData = JSON.stringify({
  agentweaver: {
    platform_egress: {
      profile: 'finite-network-v1',
      mode: 'Allowlist',
      approved: [{ host: 'existing.example', port: 443 }],
      system: {
        catalog: 'hosted-copilot-v1',
        destinations: [{ host: 'system.example', port: 443 }],
      },
    },
  },
});

function revision(): PlatformPolicyRevisionReadResult {
  return {
    scopeType: 'platform',
    scopeId: 'default',
    policyId: 'policy-1',
    revision: 7,
    contentSha256: 'a'.repeat(64),
    createdAt: '2026-01-01T00:00:00Z',
    artifact: {
      manifest: 'name: policy\n',
      files: [
        { relativePath: 'rules/unchanged.yaml', content: 'allow: false\n' },
        { relativePath: 'policy/data.json', content: networkData },
      ],
      contentSha256: 'a'.repeat(64),
    },
  };
}

describe('provider approval contract', () => {
  beforeEach(() => sessionStorage.clear());

  it('adds only the requested host to the network data and preserves other files', async () => {
    const artifact = await buildProviderApprovalArtifact(revision(), {
      host: 'provider.example',
      port: 8443,
    });
    const unchanged = artifact.files.find((file) =>
      file.relativePath === 'rules/unchanged.yaml');
    const data = artifact.files.find((file) =>
      file.relativePath === 'policy/data.json');
    expect(Array.from(new TextDecoder().decode(Uint8Array.from(unchanged!.bytes))))
      .toEqual(Array.from('allow: false\n'));
    const parsed = JSON.parse(
      new TextDecoder().decode(Uint8Array.from(data!.bytes)),
    );
    expect(parsed.agentweaver.platform_egress).toEqual({
      profile: 'finite-network-v1',
      mode: 'Allowlist',
      approved: [
        { host: 'existing.example', port: 443 },
        { host: 'provider.example', port: 8443 },
      ],
      system: {
        catalog: 'hosted-copilot-v1',
        destinations: [{ host: 'system.example', port: 443 }],
      },
    });
  });

  it('parses preparation and accepted commit receipts without inventing enforcement', () => {
    const preparation = parsePlatformPolicyWriteResponse({
      scopeType: 'Platform',
      preparationId: '11111111-1111-4111-8111-111111111111',
      policyId: 'policy-1',
      proposedContentSha256: 'b'.repeat(64),
      expectedHeadRevision: 7,
      state: 'pending',
      replayed: false,
    });
    const committed = parsePlatformPolicyWriteResponse({
      scopeType: 'Platform',
      policyId: 'policy-1',
      revision: 8,
      contentSha256: 'b'.repeat(64),
      replayed: false,
    });
    expect(preparation?.kind).toBe('preparation');
    expect(committed).toEqual({
      kind: 'write',
      policyId: 'policy-1',
      revision: 8,
      contentSha256: 'b'.repeat(64),
      replayed: false,
    });
    expect('enforced' in (committed ?? {})).toBe(false);
  });

  it('round trips one exact attempt only for its identity and request', () => {
    const attempt = {
      version: 1,
      identityKey: 'identity-1',
      requestId: 'request-1',
      prepareRequest: {
        expectedRevision: 7,
        artifact: { manifestBytes: [], files: [], contentSha256: 'c'.repeat(64) },
        idempotencyKey: 'prepare-key',
        reason: 'Approve',
        correlationId: 'correlation-1',
      },
      commitIdempotencyKey: 'commit-key',
      preparationId: null,
      phase: 'preparing',
      committedRevision: null,
    } satisfies StoredProviderApprovalAttempt;
    expect(writeProviderApprovalAttempt(attempt)).toBe(true);
    expect(readProviderApprovalAttempt('identity-1', 'request-1')).toEqual(attempt);
    expect(readProviderApprovalAttempt('identity-2', 'request-1')).toBeNull();
  });
});
