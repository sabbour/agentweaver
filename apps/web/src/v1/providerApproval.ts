import type { PlatformEgressDestination } from './contracts';
import {
  buildPlatformPolicyValidationArtifact,
  createPlatformPolicyTextBuffer,
  type PlatformPolicyArtifactRequest,
  type PlatformPolicyRevisionReadResult,
} from './platformPolicyContracts';

export interface PlatformProviderHostRequestBinding {
  requestId: string;
  providerId: string;
  providerRevision: number;
  host: string;
  port: number;
}

export interface PlatformPolicyWriteRequest {
  expectedRevision: number;
  artifact: PlatformPolicyArtifactRequest;
  idempotencyKey: string;
  reason: string;
  correlationId: string;
  providerHostRequest?: PlatformProviderHostRequestBinding;
  preparationId?: string;
}

export interface PlatformPolicyPreparationReceipt {
  kind: 'preparation';
  preparationId: string;
  policyId: string;
  proposedContentSha256: string;
  expectedHeadRevision: number | null;
  state: 'pending';
  replayed: boolean;
}

export interface PlatformPolicyWriteReceipt {
  kind: 'write';
  policyId: string;
  revision: number;
  contentSha256: string;
  replayed: boolean;
}

export type PlatformPolicyWriteResponse =
  | PlatformPolicyPreparationReceipt
  | PlatformPolicyWriteReceipt;

export interface StoredProviderApprovalAttempt {
  version: 1;
  identityKey: string;
  requestId: string;
  prepareRequest: PlatformPolicyWriteRequest;
  commitIdempotencyKey: string;
  preparationId: string | null;
  phase: 'preparing' | 'pending' | 'accepted';
  committedRevision: number | null;
  retryState?: 'retryable' | 'stopped' | 'new-head';
}

const STORAGE_PREFIX = 'agentweaver.platform-provider-approval';

function isRecord(value: unknown): value is Record<string, unknown> {
  return value !== null && typeof value === 'object' && !Array.isArray(value);
}

function isUuid(value: unknown): value is string {
  return typeof value === 'string' &&
    /^[0-9a-f]{8}-[0-9a-f]{4}-[1-8][0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}$/i.test(value);
}

function isHash(value: unknown): value is string {
  return typeof value === 'string' && /^[0-9a-f]{64}$/.test(value);
}

export function providerApprovalStatusLabel(status?: string | null): string {
  switch (status) {
    case 'pending':
      return 'Pending';
    case 'accepted':
      return 'Accepted';
    case 'enforced':
      return 'Enforced';
    case 'failed':
      return 'Failed';
    default:
      return 'Approval status unavailable';
  }
}

export async function buildProviderApprovalArtifact(
  revision: PlatformPolicyRevisionReadResult,
  request: Pick<PlatformEgressDestination, 'host' | 'port'>,
): Promise<PlatformPolicyArtifactRequest> {
  const dataFile = revision.artifact.files.find((file) =>
    file.relativePath === 'policy/data.json');
  if (!dataFile)
    throw new Error('The current Platform Policy has no network baseline.');

  let data: unknown;
  try {
    data = JSON.parse(dataFile.content);
  } catch {
    throw new Error('The current Platform Policy network baseline could not be read.');
  }
  if (!isRecord(data) ||
      !isRecord(data.agentweaver) ||
      !isRecord(data.agentweaver.platform_egress) ||
      !Array.isArray(data.agentweaver.platform_egress.approved) ||
      !isRecord(data.agentweaver.platform_egress.system) ||
      !Array.isArray(data.agentweaver.platform_egress.system.destinations))
    throw new Error('The current Platform Policy network baseline could not be read.');

  const destination = { host: request.host, port: request.port };
  const approved = data.agentweaver.platform_egress.approved;
  const system = data.agentweaver.platform_egress.system.destinations;
  const matches = (value: unknown) => isRecord(value) &&
    value.host === destination.host && value.port === destination.port;
  if (!system.some(matches) && !approved.some(matches)) approved.push(destination);
  approved.sort((left, right) => {
    if (!isRecord(left) || !isRecord(right) ||
        typeof left.host !== 'string' || typeof right.host !== 'string' ||
        !Number.isSafeInteger(left.port) || !Number.isSafeInteger(right.port))
      throw new Error('The current Platform Policy approved destinations could not be read.');
    return left.host.localeCompare(right.host) || (left.port as number) - (right.port as number);
  });

  const files = revision.artifact.files.map((file) => ({
    relativePath: file.relativePath,
    content: createPlatformPolicyTextBuffer(
      file.relativePath === 'policy/data.json'
        ? `${JSON.stringify(data, null, 2)}\n`
        : file.content,
    ),
  }));
  return buildPlatformPolicyValidationArtifact(
    createPlatformPolicyTextBuffer(revision.artifact.manifest),
    files,
  );
}

export function parsePlatformPolicyWriteResponse(value: unknown): PlatformPolicyWriteResponse | null {
  if (!isRecord(value) || typeof value.policyId !== 'string' ||
      typeof value.replayed !== 'boolean' || typeof value.scopeType !== 'string' ||
      value.scopeType.toLowerCase() !== 'platform') return null;
  if (isUuid(value.preparationId) &&
      isHash(value.proposedContentSha256) &&
      value.state === 'pending' &&
      (value.expectedHeadRevision === null ||
       Number.isSafeInteger(value.expectedHeadRevision) && (value.expectedHeadRevision as number) > 0))
    return {
      kind: 'preparation',
      preparationId: value.preparationId,
      policyId: value.policyId,
      proposedContentSha256: value.proposedContentSha256,
      expectedHeadRevision: value.expectedHeadRevision as number | null,
      state: 'pending',
      replayed: value.replayed,
    };
  if (Number.isSafeInteger(value.revision) && (value.revision as number) > 0 &&
      isHash(value.contentSha256))
    return {
      kind: 'write',
      policyId: value.policyId,
      revision: value.revision as number,
      contentSha256: value.contentSha256,
      replayed: value.replayed,
    };
  return null;
}

export function providerApprovalIdentityKey(identity: {
  issuer: string;
  actorId: string;
  tenantId: string;
}): string {
  return JSON.stringify([identity.issuer, identity.actorId, identity.tenantId]);
}

export function providerApprovalStorageKey(identityKey: string, requestId: string): string {
  return `${STORAGE_PREFIX}:${encodeURIComponent(identityKey)}:${requestId}`;
}

export function readProviderApprovalAttempt(
  identityKey: string,
  requestId: string,
): StoredProviderApprovalAttempt | null {
  try {
    const raw = sessionStorage.getItem(providerApprovalStorageKey(identityKey, requestId));
    if (!raw) return null;
    const value: unknown = JSON.parse(raw);
    if (!isRecord(value) ||
        value.version !== 1 ||
        value.identityKey !== identityKey ||
        value.requestId !== requestId ||
        !isRecord(value.prepareRequest) ||
        typeof value.commitIdempotencyKey !== 'string' ||
        !['preparing', 'pending', 'accepted'].includes(String(value.phase)) ||
        (value.retryState !== undefined &&
         !['retryable', 'stopped', 'new-head'].includes(String(value.retryState))) ||
        (value.preparationId !== null && !isUuid(value.preparationId)) ||
        (value.committedRevision !== null && !Number.isSafeInteger(value.committedRevision)))
      return null;
    return value as unknown as StoredProviderApprovalAttempt;
  } catch {
    return null;
  }
}

export function writeProviderApprovalAttempt(attempt: StoredProviderApprovalAttempt): boolean {
  try {
    sessionStorage.setItem(
      providerApprovalStorageKey(attempt.identityKey, attempt.requestId),
      JSON.stringify(attempt),
    );
    return true;
  } catch {
    return false;
  }
}
