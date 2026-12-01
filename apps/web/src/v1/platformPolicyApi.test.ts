import { describe, expect, it, vi } from 'vitest';
import { AgentweaverGatewayClient } from './api';
import {
  PLATFORM_POLICY_MAX_HTTP_BYTES,
} from './platformPolicyContracts';

const emptyHistory = {
  scopeType: 'platform',
  scopeId: 'default',
  policyId: null,
  snapshotRevision: null,
  items: [],
  nextCursor: null,
};

describe('Platform Policy API reads', () => {
  it('puts the exact Platform provider approval request and parses its receipt', async () => {
    const preparationId = '11111111-1111-4111-8111-111111111111';
    const fetcher = vi.fn<typeof fetch>().mockResolvedValue(
      new Response(JSON.stringify({
        scopeType: 'Platform',
        preparationId,
        scopeId: 'default',
        policyId: 'policy-1',
        expectedHeadRevision: 7,
        expectedHeadPolicyId: 'policy-1',
        expectedHeadContentSha256: null,
        proposedContentSha256: 'b'.repeat(64),
        state: 'pending',
        checkpoint: null,
        createdAt: '2026-01-01T00:00:00Z',
        replayed: false,
      }), { status: 200, headers: { 'Content-Type': 'application/json' } }),
    );
    const client = new AgentweaverGatewayClient('/api/v1', fetcher);
    const request = {
      expectedRevision: 7,
      artifact: {
        manifestBytes: [110, 97, 109, 101],
        files: [],
        contentSha256: 'b'.repeat(64),
      },
      idempotencyKey: 'prepare-key',
      reason: 'Approve one exact request.',
      correlationId: 'correlation-1',
      providerHostRequest: {
        requestId: '22222222-2222-4222-8222-222222222222',
        providerId: 'provider-1',
        providerRevision: 3,
        host: 'provider.example',
        port: 443,
      },
    };

    await expect(client.writePlatformPolicy('policy-token', 'tenant-1', request))
      .resolves.toMatchObject({ kind: 'preparation', preparationId });
    const [url, init] = fetcher.mock.calls[0];
    expect(String(url)).toBe('/api/v1/policies/platform');
    expect(init?.method).toBe('PUT');
    expect(init?.credentials).toBe('omit');
    expect(init?.cache).toBe('no-store');
    expect(new Headers(init?.headers).get('X-Agentweaver-Tenant')).toBe('tenant-1');
    expect(JSON.parse(String(init?.body))).toEqual(request);
  });

  it('sends an explicit tenant and does not fall back when the selector is missing', async () => {
    const fetcher = vi.fn<typeof fetch>().mockResolvedValue(
      new Response(JSON.stringify(emptyHistory), {
        status: 200,
        headers: { 'Content-Type': 'application/json' },
      }),
    );
    const client = new AgentweaverGatewayClient('https://gateway.test/api/v1', fetcher);

    await client.getPlatformPolicyRevisionHistory('policy-token', 'tenant-1');
    const [url, init] = fetcher.mock.calls[0];
    const headers = new Headers(init?.headers);
    expect(String(url)).toBe('https://gateway.test/api/v1/policies/platform/revisions?pageSize=20');
    expect(headers.get('Authorization')).toBe('Bearer policy-token');
    expect(headers.get('X-Agentweaver-Tenant')).toBe('tenant-1');
    expect(init).toMatchObject({ credentials: 'omit', cache: 'no-store' });

    await expect(client.getPlatformPolicyRevisionHistory('policy-token', ''))
      .rejects.toMatchObject({ status: 400, code: 'tenant_selector_required' });
    expect(fetcher).toHaveBeenCalledOnce();
  });

  it('posts a tenant-pinned validation request and parses invalid-policy diagnostics', async () => {
    const fetcher = vi.fn<typeof fetch>().mockResolvedValue(
      new Response(JSON.stringify({
        title: 'native_acs_policy_invalid',
        status: 422,
        code: 'native_acs_policy_invalid',
        diagnostics: [{
          code: 'yaml.invalid',
          message: 'The manifest is invalid.',
          relativePath: null,
          line: 2,
          column: 1,
        }],
      }), {
        status: 422,
        headers: { 'Content-Type': 'application/problem+json' },
      }),
    );
    const client = new AgentweaverGatewayClient('/api/v1', fetcher);
    const artifact = {
      manifestBytes: [110, 97, 109, 101],
      files: [],
      contentSha256: 'a'.repeat(64),
    };

    await expect(client.validatePlatformPolicyArtifact('policy-token', 'tenant-1', artifact))
      .resolves.toEqual({
        isValid: false,
        diagnostics: [{
          code: 'yaml.invalid',
          message: 'The manifest is invalid.',
          relativePath: null,
          line: 2,
          column: 1,
        }],
      });

    const [url, init] = fetcher.mock.calls[0];
    expect(String(url)).toBe('/api/v1/policies/platform/validate');
    expect(init?.method).toBe('POST');
    expect(init?.credentials).toBe('omit');
    expect(init?.cache).toBe('no-store');
    expect(new Headers(init?.headers).get('Authorization')).toBe('Bearer policy-token');
    expect(new Headers(init?.headers).get('X-Agentweaver-Tenant')).toBe('tenant-1');
    expect(new Headers(init?.headers).get('Content-Type')).toBe('application/json');
    expect(JSON.parse(String(init?.body))).toEqual({ artifact });
  });

  it('posts a Project validation artifact to the exact Project route', async () => {
    const fetcher = vi.fn<typeof fetch>().mockResolvedValue(
      new Response(JSON.stringify({ isValid: true, diagnostics: [] }), { status: 200 }),
    );
    const client = new AgentweaverGatewayClient('/api/v1', fetcher);
    const artifact = {
      manifestBytes: [110, 97, 109, 101],
      files: [],
      contentSha256: 'a'.repeat(64),
    };

    await client.validateProjectPolicyArtifact(
      'policy-token',
      'tenant-1',
      'project/one',
      artifact,
    );
    const [url, init] = fetcher.mock.calls[0];
    expect(String(url)).toBe('/api/v1/policies/projects/project%2Fone/validate');
    expect(new Headers(init?.headers).get('X-Agentweaver-Tenant')).toBe('tenant-1');
    expect(JSON.parse(String(init?.body))).toEqual({ artifact });
  });

  it('follows Project policy list pages and parses current Project source', async () => {
    const hash = 'b'.repeat(64);
    const fetcher = vi.fn<typeof fetch>()
      .mockResolvedValueOnce(new Response(JSON.stringify({
        items: [{
          scopeType: 'project',
          scopeId: 'project/one',
          policyId: 'policy-1',
          revision: 2,
          contentSha256: hash,
          updatedAt: '2026-01-02T03:04:05Z',
        }],
        nextCursor: 'next-1',
      }), { status: 200 }))
      .mockResolvedValueOnce(new Response(JSON.stringify({
        scopeType: 'project',
        scopeId: 'project/one',
        policyId: 'policy-1',
        revision: 3,
        contentSha256: hash,
        updatedAt: '2026-01-03T03:04:05Z',
        artifact: {
          manifestBytes: [110, 97, 109, 101],
          files: [{ relativePath: 'rules/main.yaml', bytes: [111, 107] }],
          contentSha256: hash,
        },
      }), { status: 200 }));
    const client = new AgentweaverGatewayClient('/api/v1', fetcher);

    await expect(client.listProjectNativeAcsPolicies(
      'policy-token',
      'tenant-1',
      { cursor: 'next-1' },
    )).resolves.toMatchObject({
      items: [{ scopeId: 'project/one', revision: 2 }],
      nextCursor: 'next-1',
    });

    await expect(client.readProjectNativeAcsPolicy(
      'policy-token',
      'tenant-1',
      'project/one',
    )).resolves.toMatchObject({
      scopeType: 'project',
      scopeId: 'project/one',
      revision: 3,
      updatedAt: '2026-01-03T03:04:05Z',
      artifact: {
        manifest: 'name',
        files: [{ relativePath: 'rules/main.yaml', content: 'ok' }],
      },
    });
    expect(fetcher.mock.calls.map(([url]) => String(url))).toEqual([
      '/api/v1/policies/projects?pageSize=20&cursor=next-1',
      '/api/v1/policies/projects/project%2Fone',
    ]);
  });

  it('forwards Project cursors through the public 4 KiB limit', async () => {
    const fetcher = vi.fn<typeof fetch>().mockResolvedValue(
      new Response(JSON.stringify({ items: [], nextCursor: null }), { status: 200 }),
    );
    const client = new AgentweaverGatewayClient('/api/v1', fetcher);
    const cursor = 'c'.repeat(3_000);
    await client.listProjectNativeAcsPolicies('token', 'tenant-1', { cursor });
    expect(new URL(String(fetcher.mock.calls[0][0]), 'https://app.test')
      .searchParams.get('cursor')).toBe(cursor);
  });

  it('preserves Project cursor errors and rejects cross-scope source', async () => {
    const cursorError = vi.fn<typeof fetch>().mockResolvedValue(
      new Response(JSON.stringify({ code: 'native_acs_policy_scope_list_request_invalid' }), {
        status: 400,
      }),
    );
    const cursorClient = new AgentweaverGatewayClient('/api/v1', cursorError);
    await expect(cursorClient.listProjectNativeAcsPolicies(
      'token',
      'tenant-1',
      { cursor: 'stale' },
    )).rejects.toMatchObject({
      status: 400,
      code: 'native_acs_policy_scope_list_request_invalid',
    });

    const scopeMismatch = vi.fn<typeof fetch>().mockResolvedValue(new Response(JSON.stringify({
      scopeType: 'platform',
      scopeId: 'default',
      policyId: 'policy-1',
      revision: 1,
      contentSha256: 'c'.repeat(64),
      updatedAt: '2026-01-01T00:00:00Z',
      artifact: { manifestBytes: [], files: [], contentSha256: 'c'.repeat(64) },
    }), { status: 200 }));
    const scopeClient = new AgentweaverGatewayClient('/api/v1', scopeMismatch);
    await expect(scopeClient.readProjectNativeAcsPolicy('token', 'tenant-1', 'project-1'))
      .rejects.toMatchObject({ status: 502, code: 'project_policy_response_invalid' });
  });

  it('rejects oversized and forbidden responses without exposing server details', async () => {
    const exactLimitFetcher = vi.fn<typeof fetch>().mockResolvedValue(
      new Response(JSON.stringify(emptyHistory), {
        status: 200,
        headers: { 'Content-Length': String(PLATFORM_POLICY_MAX_HTTP_BYTES) },
      }),
    );
    const exactLimitClient = new AgentweaverGatewayClient('/api/v1', exactLimitFetcher);
    await expect(exactLimitClient.getPlatformPolicyRevisionHistory('token', 'tenant-1'))
      .resolves.toMatchObject({ policyId: null, items: [] });

    const oversizedFetcher = vi.fn<typeof fetch>().mockResolvedValue(
      new Response('{"detail":"private"}', {
        status: 200,
        headers: { 'Content-Length': String(PLATFORM_POLICY_MAX_HTTP_BYTES + 1) },
      }),
    );
    const oversizedClient = new AgentweaverGatewayClient('/api/v1', oversizedFetcher);
    await expect(oversizedClient.getPlatformPolicyRevisionHistory('token', 'tenant-1'))
      .rejects.toMatchObject({ status: 502, code: 'platform_policy_response_too_large' });

    const deniedClient = new AgentweaverGatewayClient('/api/v1', vi.fn<typeof fetch>().mockResolvedValue(
      new Response(JSON.stringify({ detail: 'private server detail' }), { status: 403 }),
    ));
    await expect(deniedClient.getPlatformPolicyRevisionHistory('token', 'tenant-1'))
      .rejects.toMatchObject({
        status: 403,
        code: 'platform_policy_request_failed',
        message: 'Platform Policy access was denied.',
      });
  });
});
