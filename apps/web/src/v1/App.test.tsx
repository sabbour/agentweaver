import { act, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import type {
  BrokerConsentPrompt,
  EffectiveProjectRole,
  EffectiveRunSelection,
  ProjectConfigurationChoices,
  UpdateProjectConfigurationResponse,
} from './contracts';

const mocks = vi.hoisted(() => ({
  binding: null as { projectId: string; runId: string } | null,
  consent: null as BrokerConsentPrompt | null,
  authError: null as string | null,
  authorize: vi.fn(),
  authProvider: vi.fn(),
  apiCall: vi.fn(),
  ensureSession: vi.fn(),
  tenantSelector: 'tenant-1',
  completeRemoteMcpOAuthCallback: vi.fn(),
  relayCopilotCallback: vi.fn(),
  listProjects: vi.fn(),
  listProjectRuns: vi.fn(),
  getProjectMetrics: vi.fn(),
  getProjectUsage: vi.fn(),
  getProject: vi.fn(),
  getProjectConfiguration: vi.fn(),
  getProjectConfigurationChoices: vi.fn(),
  getHostedModelReasoningCatalog: vi.fn(),
  getProjectAgentHistory: vi.fn(),
  listCastingProposals: vi.fn(),
  updateProjectConfiguration: vi.fn(),
  listMarketplaceSources: vi.fn(),
  createMarketplaceSource: vi.fn(),
  updateMarketplaceSource: vi.fn(),
  removeMarketplaceSource: vi.fn(),
  browseMarketplaceSource: vi.fn(),
  previewMarketplaceSkillContent: vi.fn(),
  importMarketplaceSkillContent: vi.fn(),
  previewSkillContent: vi.fn(),
  importSkillContent: vi.fn(),
  listProjectSkillInventory: vi.fn(),
  updateSkillAssignment: vi.fn(),
  getRunStatus: vi.fn(),
  getRunSelection: vi.fn(),
  getRunUsage: vi.fn(),
  readSessionTurnContent: vi.fn(),
  getRepoAppStatus: vi.fn(),
  getRepoAppRepositories: vi.fn(),
  createRepoAppSelection: vi.fn(),
  disconnectRepoApp: vi.fn(),
  beginRepoAppConnect: vi.fn(),
  useRealRepoAppClient: false,
  repoAppFetch: vi.fn<typeof fetch>(),
  pinSourceControlRepository: vi.fn(),
  listRunOutputCaptures: vi.fn(),
  readRunOutputCaptureDiff: vi.fn(),
  beginRepoAppInstallationSetup: vi.fn(),
  getSessionTree: vi.fn(),
  getSessionStatus: vi.fn(),
  getProjectRunHistorySessions: vi.fn(),
  replayProjectRunHistoryEvents: vi.fn(),
  readRunEgress: vi.fn(),
  getDecisions: vi.fn(),
  sendProjectRunMessage: vi.fn(),
  searchKnowledge: vi.fn(),
  searchProjectKnowledge: vi.fn(),
  createKnowledgeRecord: vi.fn(),
  updateKnowledgeRecord: vi.fn(),
  readKnowledgeRevisions: vi.fn(),
  restoreKnowledgeRecord: vi.fn(),
  approveKnowledgeDecision: vi.fn(),
  exportKnowledgeRecords: vi.fn(),
  importKnowledgeRecords: vi.fn(),
  promoteKnowledgeProposal: vi.fn(),
  rejectKnowledgeProposal: vi.fn(),
  replayEvents: vi.fn(),
  streamEvents: vi.fn(),
  getAuthorizationContext: vi.fn(),
  listProjectRoleAssignments: vi.fn(),
  createProject: vi.fn(),
  readProjectBacklog: vi.fn(),
  captureBacklogTask: vi.fn(),
  listProjectIssues: vi.fn(),
  listProjectPullRequests: vi.fn(),
  getPlatformComponents: vi.fn(),
  listPlatformByokProviderDrafts: vi.fn(),
  listPlatformEgressDestinations: vi.fn(),
  getPlatformByokProviderDraft: vi.fn(),
  createPlatformByokProviderDraft: vi.fn(),
  updatePlatformByokProviderDraft: vi.fn(),
  savePlatformManualRuntimeRateCard: vi.fn(),
  setPlatformByokProviderCredential: vi.fn(),
  activatePlatformByokProvider: vi.fn(),
  deactivatePlatformByokProvider: vi.fn(),
  sessionActive: true,
  resolveAuthorizationContext: vi.fn(),
  listMarketplaceDefinitions: vi.fn(),
  packageSkillContent: vi.fn(),
  revokeProjectSkillRevision: vi.fn(),
}));

vi.mock('./api', () => ({
  copilotGatewayClient: {
    relayCopilotCallback: mocks.relayCopilotCallback,
  },
  copilotGatewayBaseUrl: '/api/v1',
  gatewayClient: {
    completeRemoteMcpOAuthCallback: mocks.completeRemoteMcpOAuthCallback,
    listProjects: mocks.listProjects,
    listProjectRuns: mocks.listProjectRuns,
    getProjectMetrics: mocks.getProjectMetrics,
    getProjectUsage: mocks.getProjectUsage,
    getProject: mocks.getProject,
    getProjectConfiguration: mocks.getProjectConfiguration,
    getProjectConfigurationChoices: mocks.getProjectConfigurationChoices,
    getHostedModelReasoningCatalog: mocks.getHostedModelReasoningCatalog,
    getProjectAgentHistory: mocks.getProjectAgentHistory,
    listCastingProposals: mocks.listCastingProposals,
    updateProjectConfiguration: mocks.updateProjectConfiguration,
    listMarketplaceSources: mocks.listMarketplaceSources,
    createMarketplaceSource: mocks.createMarketplaceSource,
    updateMarketplaceSource: mocks.updateMarketplaceSource,
    removeMarketplaceSource: mocks.removeMarketplaceSource,
    browseMarketplaceSource: mocks.browseMarketplaceSource,
    previewMarketplaceSkillContent: mocks.previewMarketplaceSkillContent,
    importMarketplaceSkillContent: mocks.importMarketplaceSkillContent,
    previewSkillContent: mocks.previewSkillContent,
    importSkillContent: mocks.importSkillContent,
    listProjectSkillInventory: mocks.listProjectSkillInventory,
    updateSkillAssignment: mocks.updateSkillAssignment,
    getRunStatus: mocks.getRunStatus,
    getRunSelection: mocks.getRunSelection,
    getRunUsage: mocks.getRunUsage,
    readSessionTurnContent: mocks.readSessionTurnContent,
    pinSourceControlRepository: mocks.pinSourceControlRepository,
    listRunOutputCaptures: mocks.listRunOutputCaptures,
    readRunOutputCaptureDiff: mocks.readRunOutputCaptureDiff,
    getSessionTree: mocks.getSessionTree,
    getSessionStatus: mocks.getSessionStatus,
    getProjectRunHistorySessions: mocks.getProjectRunHistorySessions,
    replayProjectRunHistoryEvents: mocks.replayProjectRunHistoryEvents,
    readRunEgress: mocks.readRunEgress,
    getDecisions: mocks.getDecisions,
    sendProjectRunMessage: mocks.sendProjectRunMessage,
    searchKnowledge: mocks.searchKnowledge,
    searchProjectKnowledge: mocks.searchProjectKnowledge,
    createKnowledgeRecord: mocks.createKnowledgeRecord,
    updateKnowledgeRecord: mocks.updateKnowledgeRecord,
    readKnowledgeRevisions: mocks.readKnowledgeRevisions,
    restoreKnowledgeRecord: mocks.restoreKnowledgeRecord,
    approveKnowledgeDecision: mocks.approveKnowledgeDecision,
    exportKnowledgeRecords: mocks.exportKnowledgeRecords,
    importKnowledgeRecords: mocks.importKnowledgeRecords,
    promoteKnowledgeProposal: mocks.promoteKnowledgeProposal,
    rejectKnowledgeProposal: mocks.rejectKnowledgeProposal,
    replayEvents: mocks.replayEvents,
    streamEvents: mocks.streamEvents,
    getAuthorizationContext: mocks.getAuthorizationContext,
    listProjectRoleAssignments: mocks.listProjectRoleAssignments,
    createProject: mocks.createProject,
    readProjectBacklog: mocks.readProjectBacklog,
    captureBacklogTask: mocks.captureBacklogTask,
    listProjectIssues: mocks.listProjectIssues,
    listProjectPullRequests: mocks.listProjectPullRequests,
    getPlatformComponents: mocks.getPlatformComponents,
    listPlatformByokProviderDrafts: mocks.listPlatformByokProviderDrafts,
    listPlatformEgressDestinations: mocks.listPlatformEgressDestinations,
    getPlatformByokProviderDraft: mocks.getPlatformByokProviderDraft,
    createPlatformByokProviderDraft: mocks.createPlatformByokProviderDraft,
    updatePlatformByokProviderDraft: mocks.updatePlatformByokProviderDraft,
    savePlatformManualRuntimeRateCard: mocks.savePlatformManualRuntimeRateCard,
    setPlatformByokProviderCredential: mocks.setPlatformByokProviderCredential,
    activatePlatformByokProvider: mocks.activatePlatformByokProvider,
    deactivatePlatformByokProvider: mocks.deactivatePlatformByokProvider,
    listMarketplaceDefinitions: mocks.listMarketplaceDefinitions,
    packageSkillContent: mocks.packageSkillContent,
    revokeProjectSkillRevision: mocks.revokeProjectSkillRevision,
  },
  GatewayError: class GatewayError extends Error {
    status: number;
    code?: string;

    constructor(status: number, problem: Record<string, unknown>, message: string) {
      super(message);
      this.status = status;
      this.code = typeof problem.code === 'string' ? problem.code : undefined;
    }
  },
}));

vi.mock('./repoApp', async (importOriginal) => {
  const actual = await importOriginal<typeof import('./repoApp')>();
  const realClient = new actual.IdentityBrokerRepoAppClient(
    'https://identity.example.test',
    mocks.repoAppFetch,
  );
  return {
    ...actual,
    repoAppBrokerClient: {
      getStatus: () => mocks.useRealRepoAppClient ? realClient.getStatus() : mocks.getRepoAppStatus(),
      getRepositories: () => mocks.useRealRepoAppClient ? realClient.getRepositories() : mocks.getRepoAppRepositories(),
      createRepositorySelection: (installationId: number, repositoryId: number) =>
        mocks.useRealRepoAppClient
          ? realClient.createRepositorySelection(installationId, repositoryId)
          : mocks.createRepoAppSelection(installationId, repositoryId),
      disconnect: (connectionId: string, revision: number) =>
        mocks.useRealRepoAppClient
          ? realClient.disconnect(connectionId, revision)
          : mocks.disconnectRepoApp(connectionId, revision),
      beginConnect: (popup: Pick<Window, 'name' | 'closed'>, signal?: AbortSignal) =>
        mocks.useRealRepoAppClient
          ? realClient.beginConnect(popup, signal)
          : mocks.beginRepoAppConnect(popup, signal),
      beginInstallationSetup: (popup: Pick<Window, 'name' | 'closed'>, signal?: AbortSignal) =>
        mocks.useRealRepoAppClient
          ? realClient.beginInstallationSetup(popup, signal)
          : mocks.beginRepoAppInstallationSetup(popup, signal),
    },
  };
});

vi.mock('./AuthContext', () => {
  const auth = {
    session: {
      accessToken: 'broker-token',
      expiresAt: Date.now() + 60_000,
      binding: null as { projectId: string; runId: string } | null,
    },
    authSessionGeneration: 0,
    authSessionEpoch: 0,
    isActiveSession: () => mocks.sessionActive,
    unboundSessionGeneration: 0,
    apiCall: mocks.apiCall,
    authorize: (binding: unknown) => mocks.authorize(binding),
    // Silent sign-in for a run binding. Tests control whether it succeeds.
    ensureSession: (binding: unknown, activate?: boolean) => mocks.ensureSession(binding, activate),
    resolveAuthorizationContext: () => mocks.resolveAuthorizationContext(),
    signOut: () => {},
    authorizationContext: { tenantId: 'tenant-1' },
    busy: false,
    restoringSession: false,
    consent: null,
    error: null,
    configurationError: null,
    decideConsent: async () => {},
    establishPlatformPolicyAccess: async () => {
      throw new Error('Policy access is unavailable in this test.');
    },
    getPlatformPolicyRevisionHistory: async () => ({
      scopeType: 'platform',
      scopeId: 'default',
      policyId: null,
      snapshotRevision: null,
      items: [],
      nextCursor: null,
    }),
    readPlatformPolicyRevision: async () => {
      throw new Error('Policy access is unavailable in this test.');
    },
    refreshPlatformPolicySession: async () => false,
  };
  return {
    AuthProvider: ({ children }: { children: React.ReactNode }) => {
      mocks.authProvider();
      return children;
    },
    useAuth: () => {
      auth.session.binding = mocks.binding;
      return {
        ...auth,
        session: auth.session,
        consent: mocks.consent,
        error: mocks.authError,
      };
    },
  };
});

vi.mock('./config', async (importOriginal) => {
  const actual = await importOriginal<typeof import('./config')>();
  return { ...actual, brokerIssuer: 'https://identity.example.test/' };
});

import App from './App';
import { retainNewerConfigurationSave } from './configurationSave';
import { GatewayError } from './api';
import { PENDING_CHAT_STORAGE_KEY } from './chiefOfStaff';
import { PENDING_RUN_STORAGE_KEY } from './pendingRun';
import { clearRecentRuns } from './recentRuns';

function deferred<T>() {
  let resolve!: (value: T) => void;
  let reject!: (reason?: unknown) => void;
  const promise = new Promise<T>((complete, fail) => { resolve = complete; reject = fail; });
  return { promise, resolve, reject };
}

function projectConfiguration(projectId: string, revision: number) {
  return {
    projectId,
    revision,
    updatedByActorId: 'actor-1',
    createdAt: '2026-01-01T00:00:00Z',
    configuration: {
      projectMarker: projectId,
      providerOverrides: [],
      orderedProviderOverrides: [],
      agentCharters: [],
      casting: [],
      blueprintWorkflowReferences: [],
      skills: [],
      runLimits: {},
    },
  };
}

function agentProjectConfiguration(projectId: string, revision: number, charter = 'Lead the work.') {
  const current = projectConfiguration(projectId, revision);
  return {
    ...current,
    configuration: {
      ...current.configuration,
      agentCharters: [{ agentId: 'a1', name: 'Ada', role: 'Lead', charter }],
    },
  };
}

function projectConfigurationChoices(projectId: string): ProjectConfigurationChoices {
  return {
    projectId,
    projectConfigurationRevision: 1,
    platformRuntimeRevision: 1,
    models: {
      state: 'unavailable',
      unavailableReason: 'model_capability_catalog_unavailable',
      runtimeEligibility: 'verifiedAtRunStart',
      bindingsRevision: null,
      defaultReasoningEffort: 'high',
      choices: [],
      savedReferences: [{ reference: 'owner-model', sources: ['platformDefault', 'projectSaved'] }],
    },
    providers: {
      projectOverridesSupported: false,
      seams: [{
        seam: 'sandbox',
        cardinality: 'exclusive',
        state: 'selected',
        unavailableReason: null,
        providerIds: ['sandbox-platform'],
      }],
      ignoredProjectOverrides: [],
    },
    availablePlatformProviders: [],
  };
}

function projectSummary(projectId: string, name: string, effectiveRoles: EffectiveProjectRole[] = []) {
  return {
    projectId,
    name,
    state: 'active' as const,
    revision: 1,
    configurationRevision: 1,
    createdAt: '2026-01-01T00:00:00Z',
    updatedAt: '2026-01-01T00:00:00Z',
    effectiveRoles,
  };
}

function repoAppStatus(
  connectionId: string | null = 'identity-app-1',
  connectionRevision = 4,
  state: 'connected' | 'not_connected' | 'revoked' | 'rotation_uncertain' = 'connected',
) {
  const localReadiness = {
    connected: 'access_token_available',
    not_connected: 'not_connected',
    revoked: 'reauthorization_required',
    rotation_uncertain: 'rotation_uncertain',
  }[state];
  return {
    state,
    localReadiness,
    connectionId,
    connectionRevision: state === 'connected' ? connectionRevision : null,
    githubLogin: state === 'connected' ? 'octo' : null,
    accessTokenExpiresAt: state === 'connected' ? '2026-10-08T18:00:00Z' : null,
    updatedAt: state === 'connected' ? '2026-10-08T17:00:00Z' : null,
  };
}

function selectionSnapshot(projectId: string, runId: string): EffectiveRunSelection {
  return {
    projectId,
    runId,
    projectRevision: 1,
    projectConfigurationRevision: 1,
    platformRuntimeRevision: 1,
    contextRevision: 'selection-context-1',
    modelSelection: { reference: 'selected-model' },
    providers: [],
    egressAllowlist: [],
    runLimits: {},
    projectConfiguration: projectConfiguration(projectId, 1).configuration,
    egressBaseline: [],
    requiredEgress: [],
  };
}

function usageSnapshot(projectId: string, runId: string) {
  return {
    tenantId: 'tenant-1',
    projectId,
    runId,
    events: 1,
    isFullyPriced: true,
    agents: [],
    amounts: [{
      meterSource: 'model-meter',
      unit: 'USD',
      amount: 1,
      pricedEvents: 1,
      unpricedEvents: 0,
    }],
  };
}

function runStatusSnapshot(projectId: string, runId: string) {
  return {
    projectId,
    runId,
    rootSessionId: 's1',
    executionFence: 1,
    logicalTurnOrdinal: 1,
    executionState: 'active',
    stateVersion: 1,
  };
}

function sessionTreeSnapshot(projectId: string, runId: string) {
  return {
    rootSessionId: 's1',
    nodes: [{
      identity: { projectId, runId, sessionId: 's1' },
      rootSessionId: 's1',
      kind: 'coordinator' as const,
      detached: false,
      lifecycle: 'active' as const,
      executionFence: 1,
      logicalTurnOrdinal: 1,
      stateVersion: 1,
      createdAt: '2026-01-01T00:00:00Z',
    }],
  };
}

function sessionStatusSnapshot(projectId: string, runId: string) {
  return {
    identity: { projectId, runId, sessionId: 's1' },
    rootSessionId: 's1',
    kind: 'coordinator' as const,
    detached: false,
    activity: 'idle' as const,
    lifecycle: 'active' as const,
    executionFence: 1,
    stateVersion: 1,
    blockers: [],
    runtimeEffectsState: 'none',
    runtimeEffectsUnavailableCode: '',
    runtimeStartup: null,
    interruptionIntent: { state: 'none' as const },
    runExecution: { state: 'active', stateVersion: 1 },
  };
}

function configureRunSnapshots(projectId: string, runId: string) {
  mocks.getRunStatus.mockResolvedValue(runStatusSnapshot(projectId, runId));
  mocks.getRunSelection.mockResolvedValue(selectionSnapshot(projectId, runId));
  mocks.getRunUsage.mockResolvedValue(usageSnapshot(projectId, runId));
  mocks.getSessionTree.mockResolvedValue(sessionTreeSnapshot(projectId, runId));
  mocks.getSessionStatus.mockResolvedValue(sessionStatusSnapshot(projectId, runId));
  mocks.getDecisions.mockResolvedValue({
    stateVersion: 1,
    executionFence: 1,
    outcomeConfirmed: false,
    workflowConfirmed: false,
    canDecompose: false,
    canDispatch: false,
    pendingGate: null,
  });
}

function knowledgeRecord(recordId: string, projectId = 'p1', agentId = 'a1') {
  return {
    recordId,
    projectId,
    agentId,
    kind: 'memory' as const,
    type: 'note',
    title: recordId,
    content: `Content for ${recordId}`,
    importance: 'medium',
    tags: [],
    state: 'active' as const,
    trustState: 'approved' as const,
    revision: 1,
    revisionId: `${recordId}-revision-1`,
    createdAt: '2026-01-01T00:00:00Z',
    updatedAt: '2026-01-01T00:00:00Z',
  };
}

function knowledgeRevision(recordId: string, revision: number, content: string) {
  return {
    recordId,
    revision,
    revisionId: `${recordId}-revision-${revision}`,
    kind: 'memory' as const,
    type: 'note',
    title: recordId,
    content,
    rationale: null,
    importance: 'medium',
    tags: [],
    state: 'active' as const,
    trustState: 'approved' as const,
    reason: null,
    createdAt: `2026-01-0${revision}T00:00:00Z`,
    changeKind: 'updated',
  };
}

function knowledgePage<T>(items: T[]) {
  return { items, totalCount: items.length, page: 1, pageSize: 50 };
}

function knowledgeTransferBundle(projectId = 'p1', agentId = 'a1') {
  const record = knowledgeRecord('transfer-record', projectId, agentId);
  return {
    format: 'agentweaver.knowledge-transfer.v1' as const,
    schemaVersion: 1 as const,
    projectId,
    agentId,
    records: [{ record, revisions: [knowledgeRevision(record.recordId, 1, record.content)] }],
  };
}

describe('v1 web project scoping', () => {
  afterEach(() => {
    vi.unstubAllGlobals();
  });

  beforeEach(() => {
    window.history.replaceState({}, '', '/projects/p1/settings?section=connections');
    window.name = '';
    window.__AGENTWEAVER_REPO_APP_CALLBACK__ = undefined;
    vi.stubGlobal('fetch', vi.fn().mockResolvedValue(new Response(null, { status: 404 })));
    mocks.authProvider.mockClear();
    // Match AuthContext's stable callback; the Board restarts reads when this reference changes.
    mocks.apiCall.mockReset().mockImplementation(
      (operation: (token: string, tenantSelector: string | null) => Promise<unknown>) =>
        operation('broker-token', mocks.tenantSelector),
    );
    mocks.ensureSession.mockReset();
    // By default the silent run sign-in fails, so tests see the manual sign-in path unless they say otherwise.
    mocks.ensureSession.mockResolvedValue(false);
    mocks.binding = null;
    mocks.sessionActive = true;
    mocks.resolveAuthorizationContext.mockReset().mockResolvedValue({
      issuer: 'https://identity.example.test/',
      actorId: 'actor-1',
      tenantId: mocks.tenantSelector,
      membershipRevision: 1,
    });
    // Recent runs live in browser storage, so clear them to keep tests independent.
    clearRecentRuns();
    mocks.consent = null;
    mocks.authError = null;
    mocks.authorize.mockReset().mockResolvedValue(undefined);
    mocks.tenantSelector = 'tenant-1';
    mocks.completeRemoteMcpOAuthCallback.mockReset().mockResolvedValue({});
    mocks.listProjects.mockReset().mockResolvedValue([]);
    mocks.listProjectRuns.mockReset().mockImplementation(async (_token: string, projectId: string) => ({ projectId, items: [], nextCursor: null }));
    // Metrics show zero activity and usage lists no models, so the pages start without activity data.
    mocks.getProjectMetrics.mockReset().mockImplementation(async (_token: string, projectId: string) => ({ projectId, from: '2026-01-01T00:00:00Z', to: '2026-01-31T00:00:00Z', activeRuns: 0, blockedRuns: 0, runsInRange: 0, runsTotal: 0, completedRuns: 0, succeededRuns: 0, sessionHistoryRecordsTotal: null, series: [] }));
    mocks.getProjectUsage.mockReset().mockImplementation(async (_token: string, projectId: string) => ({ projectId, from: '2026-01-01T00:00:00Z', to: '2026-01-31T00:00:00Z', usageByModel: [], usageByAgent: [] }));
    mocks.createProject.mockReset();
    mocks.listProjectPullRequests.mockReset().mockImplementation(async (_token: string, projectId: string) => ({
      projectId, coverage: { recordedSince: '2026-01-01T00:00:00Z', includesEarlierPullRequests: false }, items: [], nextCursor: null,
    }));
    mocks.getPlatformComponents.mockReset().mockResolvedValue({ observedAt: '2026-01-01T00:00:00Z', areas: [] });
    mocks.listPlatformEgressDestinations.mockReset().mockResolvedValue({ destinations: [], nextCursor: null });
    mocks.listPlatformByokProviderDrafts.mockReset().mockResolvedValue({
      switchMode: 'untouched',
      activeProviderId: null,
      settingsRevision: 0,
      providers: [],
      nextAfterProviderId: null,
    });
    mocks.getPlatformByokProviderDraft.mockReset();
    mocks.createPlatformByokProviderDraft.mockReset();
    mocks.updatePlatformByokProviderDraft.mockReset();
    mocks.savePlatformManualRuntimeRateCard.mockReset().mockResolvedValue({});
    mocks.setPlatformByokProviderCredential.mockReset();
    mocks.activatePlatformByokProvider.mockReset();
    mocks.deactivatePlatformByokProvider.mockReset();
    mocks.listMarketplaceDefinitions.mockReset().mockResolvedValue([]);
    mocks.packageSkillContent.mockReset();
    mocks.revokeProjectSkillRevision.mockReset();
    mocks.getProject.mockReset().mockImplementation(async (_token: string, projectId: string) => projectSummary(projectId, 'Fixture project'));
    mocks.getProjectConfiguration.mockReset().mockImplementation(async (_token: string, projectId: string) => projectConfiguration(projectId, 1));
    mocks.getProjectConfigurationChoices.mockReset().mockImplementation(
      async (_token: string, projectId: string) => projectConfigurationChoices(projectId),
    );
    mocks.getHostedModelReasoningCatalog.mockReset().mockImplementation(
      async (_token: string, projectId: string) => ({
        contractVersion: 1 as const,
        projectId,
        projectConfigurationRevision: 1,
        bindingsRevision: 'model-bindings-r1',
        state: 'unavailable' as const,
        unavailableReason: 'model_bindings_unavailable',
        models: {},
      }),
    );
    mocks.getProjectAgentHistory.mockReset().mockImplementation(
      async (_token: string, projectId: string, agentId: string) => ({
        projectId, agentId, items: [],
      }),
    );
    mocks.listCastingProposals.mockReset().mockResolvedValue([]);
    mocks.updateProjectConfiguration.mockReset();
    mocks.listMarketplaceSources.mockReset().mockResolvedValue([]);
    mocks.createMarketplaceSource.mockReset();
    mocks.updateMarketplaceSource.mockReset();
    mocks.removeMarketplaceSource.mockReset();
    mocks.browseMarketplaceSource.mockReset();
    mocks.previewMarketplaceSkillContent.mockReset();
    mocks.importMarketplaceSkillContent.mockReset();
    mocks.previewSkillContent.mockReset();
    mocks.importSkillContent.mockReset();
    mocks.listProjectSkillInventory.mockReset();
    mocks.updateSkillAssignment.mockReset();
    mocks.getRunStatus.mockReset();
    mocks.getRunSelection.mockReset();
    mocks.getRunUsage.mockReset();
    mocks.readSessionTurnContent.mockReset();
    mocks.getRepoAppStatus.mockReset();
    mocks.getRepoAppStatus.mockResolvedValue({
      state: 'not_connected',
      localReadiness: 'not_connected',
      githubLogin: null,
      connectionId: null,
      connectionRevision: null,
      accessTokenExpiresAt: null,
      updatedAt: null,
    });
    mocks.getRepoAppRepositories.mockReset();
    mocks.createRepoAppSelection.mockReset();
    mocks.disconnectRepoApp.mockReset();
    mocks.beginRepoAppConnect.mockReset();
    mocks.useRealRepoAppClient = false;
    mocks.repoAppFetch.mockReset();
    mocks.pinSourceControlRepository.mockReset();
    mocks.listRunOutputCaptures.mockReset();
    mocks.listRunOutputCaptures.mockResolvedValue({ captures: [], nextBeforeCapturedAt: null, nextBeforeCaptureId: null });
    mocks.readRunOutputCaptureDiff.mockReset();
    mocks.beginRepoAppInstallationSetup.mockReset();
    mocks.getSessionTree.mockReset();
    mocks.getSessionStatus.mockReset();
    mocks.getProjectRunHistorySessions.mockReset();
    mocks.replayProjectRunHistoryEvents.mockReset().mockResolvedValue({
      events: [], hasMore: false, nextCursor: null,
    });
    mocks.readRunEgress.mockReset().mockResolvedValue({
      runId: 'run-1',
      coverage: 'Unavailable',
      delayedUntil: null,
      items: [],
      nextCursor: null,
    });
    mocks.getDecisions.mockReset();
    mocks.sendProjectRunMessage.mockReset();
    mocks.searchKnowledge.mockReset();
    mocks.searchProjectKnowledge.mockReset();
    mocks.createKnowledgeRecord.mockReset();
    mocks.updateKnowledgeRecord.mockReset();
    mocks.readKnowledgeRevisions.mockReset();
    mocks.restoreKnowledgeRecord.mockReset();
    mocks.approveKnowledgeDecision.mockReset();
    mocks.exportKnowledgeRecords.mockReset();
    mocks.importKnowledgeRecords.mockReset();
    mocks.promoteKnowledgeProposal.mockReset();
    mocks.rejectKnowledgeProposal.mockReset();
    mocks.replayEvents.mockReset();
    mocks.replayEvents.mockResolvedValue({ events: [], hasMore: false, nextCursor: null });
    // An unbound caller who can read and edit p1. Pages use this context to
    // decide which actions to offer.
    mocks.getAuthorizationContext.mockReset().mockResolvedValue({
      contractVersion: 1,
      issuer: 'https://broker.test',
      actorId: 'user-1',
      tenantId: 'tenant-1',
      membershipRevision: 1,
      boundProjectId: null,
      boundRunId: null,
      effectiveAuthority: [{
        resourceType: 'project',
        resourceId: 'p1',
        permissions: [{ permission: 'readProjects', roleRevision: 1 }, { permission: 'writeProjects', roleRevision: 1 }],
      }],
    });
    mocks.listProjectRoleAssignments.mockReset().mockResolvedValue({ projectId: 'p1', assignments: [] });
    mocks.readProjectBacklog.mockReset().mockImplementation(async (_token: string, projectId: string) => ({ projectId, revision: 1, tasks: [], dependencies: [] }));
    mocks.captureBacklogTask.mockReset();
    mocks.listProjectIssues.mockReset().mockImplementation(async (_token: string, projectId: string) => ({ projectId, items: [], nextCursor: null }));
    mocks.streamEvents.mockReset();
    mocks.streamEvents.mockImplementation(() => {
      throw new Error('The event stream is not used by this test.');
    });
  });

  it('retains gallery tiles and opens project creation in a dialog', async () => {
    mocks.listProjects.mockResolvedValue([projectSummary('p1', 'Fixture project', [
      { resourceType: 'project', resourceId: 'p1', role: 'owner' },
    ])]);
    window.history.replaceState({}, '', '/projects');
    render(<App />);
    const gallery = await screen.findByRole('list', { name: 'Projects' });
    expect(within(gallery).getByText('Fixture project')).toBeTruthy();
    // The role label comes directly from the Projects owner summary, not a permission set.
    expect(await within(gallery).findByText('Owner')).toBeTruthy();
    // The create form is not inline on the page; it opens only in a dialog.
    expect(screen.queryByLabelText('Project name')).toBeNull();
    fireEvent.click(screen.getByRole('button', { name: 'Create project' }));
    expect(await screen.findByRole('dialog')).toBeTruthy();
    expect(screen.getByLabelText('Project name')).toBeTruthy();
    expect(screen.getByText('You become the owner when you create a project.')).toBeTruthy();
  });

  it('creates a project from a GitHub repository and saves the repository in its configuration', async () => {
    mocks.createProject.mockResolvedValue(projectSummary('p9', 'From GitHub'));
    mocks.getRepoAppStatus.mockResolvedValue(repoAppStatus());
    const storedConfiguration = {
      ...projectConfiguration('p9', 17).configuration,
      sourceControl: {
        repository: { owner: 'old', name: 'repository' },
        authMode: 'secret',
        apiSecretReference: 'secrets/api:v4',
        checkoutSecretReference: 'secrets/checkout:v2',
        webhookSecretReference: 'secrets/webhook:v7',
      },
    };
    mocks.getProjectConfiguration.mockResolvedValue({
      ...projectConfiguration('p9', 17),
      configuration: storedConfiguration,
    });
    mocks.updateProjectConfiguration.mockImplementation(async (_token: string, projectId: string, revision: number) =>
      projectConfiguration(projectId, revision + 1));
    window.history.replaceState({}, '', '/projects');
    render(<App />);
    fireEvent.click(await screen.findByRole('button', { name: 'Create project' }));
    fireEvent.change(await screen.findByLabelText('Project name'), { target: { value: 'From GitHub' } });
    fireEvent.click(screen.getByRole('radio', { name: 'GitHub repository' }));
    const submit = within(screen.getByRole('dialog')).getByRole('button', { name: 'Create project' }) as HTMLButtonElement;
    fireEvent.change(screen.getByLabelText('Repository'), { target: { value: 'not a repo' } });
    expect(submit.disabled).toBe(true);
    // A full clone URL is accepted and reduced to owner and name.
    fireEvent.change(screen.getByLabelText('Repository'), { target: { value: 'https://github.com/octo/agentweaver.git' } });
    await waitFor(() => expect(submit.disabled).toBe(false));
    fireEvent.click(submit);

    await screen.findByText('Project From GitHub was created. It uses octo/agentweaver.');
    // The second write uses the current revision, preserves the webhook reference and unrelated fields,
    // and does not copy API or checkout secret references.
    expect(mocks.updateProjectConfiguration).toHaveBeenCalledWith(
      'broker-token', 'p9', 17,
      {
        ...storedConfiguration,
        sourceControl: {
          repository: { owner: 'octo', name: 'agentweaver' },
          authMode: 'githubApp',
          identityConnectionId: 'identity-app-1',
          webhookSecretReference: 'secrets/webhook:v7',
        },
      },
      'tenant-1',
    );
    expect(mocks.getRepoAppStatus).toHaveBeenCalledTimes(2);
  });

  it('keeps a new project when its optional repository setup fails', async () => {
    mocks.createProject.mockResolvedValue(projectSummary('p9', 'Repository unavailable'));
    mocks.getRepoAppStatus.mockResolvedValue(repoAppStatus());
    // The project remains created when the optional configuration read fails.
    mocks.getProjectConfiguration.mockRejectedValue(new GatewayError(503, { code: 'unavailable' }, 'Unavailable'));
    window.history.replaceState({}, '', '/projects');
    render(<App />);
    fireEvent.click(await screen.findByRole('button', { name: 'Create project' }));
    fireEvent.change(await screen.findByLabelText('Project name'), { target: { value: 'Repository unavailable' } });
    fireEvent.click(screen.getByRole('radio', { name: 'GitHub repository' }));
    fireEvent.change(screen.getByLabelText('Repository'), { target: { value: 'octo/agentweaver' } });
    const submit = within(screen.getByRole('dialog')).getByRole('button', { name: 'Create project' }) as HTMLButtonElement;
    await waitFor(() => expect(submit.disabled).toBe(false));
    fireEvent.click(submit);

    await screen.findByText(/The repository was not saved\. Add it later in Settings > Repository\./);
    // The project is kept, and no configuration write is tried without a current revision.
    expect(mocks.updateProjectConfiguration).not.toHaveBeenCalled();
  });

  it.each([
    { name: 'disconnected', result: repoAppStatus(null, 4, 'not_connected'), unavailable: false },
    { name: 'revoked', result: repoAppStatus('identity-app-1', 5, 'revoked'), unavailable: false },
    { name: 'uncertain rotation', result: repoAppStatus('identity-app-1', 5, 'rotation_uncertain'), unavailable: false },
    { name: 'missing connection ID', result: repoAppStatus(null), unavailable: false },
    { name: 'unavailable status', result: null, unavailable: true },
  ])('blocks project creation when the $name status is unusable', async ({ result, unavailable }) => {
    const pendingStatus = deferred<ReturnType<typeof repoAppStatus>>();
    mocks.getRepoAppStatus.mockReturnValueOnce(pendingStatus.promise);
    mocks.createProject.mockResolvedValue(projectSummary('p9', 'From GitHub'));
    window.history.replaceState({}, '', '/projects');
    render(<App />);
    fireEvent.click(await screen.findByRole('button', { name: 'Create project' }));
    fireEvent.change(await screen.findByLabelText('Project name'), { target: { value: 'From GitHub' } });
    fireEvent.click(screen.getByRole('radio', { name: 'GitHub repository' }));
    fireEvent.change(screen.getByLabelText('Repository'), { target: { value: 'octo/agentweaver' } });
    const dialog = within(screen.getByRole('dialog'));
    const form = dialog.getByLabelText('Project name').closest('form')!;
    const submit = dialog.getByRole('button', { name: 'Create project' }) as HTMLButtonElement;
    await waitFor(() => expect(mocks.getRepoAppStatus).toHaveBeenCalledTimes(1));

    // Unknown status blocks both a button click and a form submission (for example, Enter).
    fireEvent.click(submit);
    fireEvent.submit(form);
    expect(mocks.createProject).not.toHaveBeenCalled();
    expect(mocks.updateProjectConfiguration).not.toHaveBeenCalled();

    await act(async () => {
      if (unavailable) {
        pendingStatus.reject(new Error('Identity Broker unavailable'));
      } else {
        pendingStatus.resolve(result!);
      }
    });
    await waitFor(() => {
      expect(submit.disabled).toBe(true);
      if (unavailable)
        expect(screen.getByText('GitHub connection status is unavailable. Try again.')).toBeTruthy();
    });
    fireEvent.click(submit);
    fireEvent.submit(form);
    expect(mocks.createProject).not.toHaveBeenCalled();
    expect(mocks.updateProjectConfiguration).not.toHaveBeenCalled();

    mocks.getRepoAppStatus.mockResolvedValueOnce(repoAppStatus());
    fireEvent.click(dialog.getByRole('button', { name: 'Refresh status' }));
    await waitFor(() => expect(submit.disabled).toBe(false));
    expect(mocks.createProject).not.toHaveBeenCalled();
  });

  it('does not use a connection that changes before submit and accepts the same ID after rotation', async () => {
    const accountA = repoAppStatus('identity-connection-A', 4);
    const accountB = repoAppStatus('identity-connection-B', 5);
    const rotatedAccountB = { ...repoAppStatus('identity-connection-B', 6), localReadiness: 'refresh_required' as const };
    mocks.getRepoAppStatus
      .mockResolvedValueOnce(accountA)
      .mockResolvedValueOnce(accountB)
      .mockResolvedValueOnce(accountB)
      .mockResolvedValueOnce(rotatedAccountB);
    mocks.createProject.mockResolvedValue(projectSummary('p9', 'From GitHub'));
    mocks.updateProjectConfiguration.mockImplementation(async (_token: string, projectId: string, revision: number) =>
      projectConfiguration(projectId, revision + 1));
    window.history.replaceState({}, '', '/projects');
    render(<App />);
    fireEvent.click(await screen.findByRole('button', { name: 'Create project' }));
    fireEvent.change(await screen.findByLabelText('Project name'), { target: { value: 'From GitHub' } });
    fireEvent.click(screen.getByRole('radio', { name: 'GitHub repository' }));
    fireEvent.change(screen.getByLabelText('Repository'), { target: { value: 'octo/agentweaver' } });
    const submit = within(screen.getByRole('dialog')).getByRole('button', { name: 'Create project' }) as HTMLButtonElement;
    await waitFor(() => expect(submit.disabled).toBe(false));

    fireEvent.click(submit);
    expect(await within(screen.getByRole('dialog')).findByText(
      'The GitHub connection changed. Review the updated account and select Create project again.',
    )).toBeTruthy();
    expect(await screen.findByText('identity-connection-B', { selector: 'code' })).toBeTruthy();
    expect(mocks.createProject).not.toHaveBeenCalled();

    await waitFor(() => expect(submit.disabled).toBe(false));
    fireEvent.click(submit);
    await screen.findByText('Project From GitHub was created. It uses octo/agentweaver.');
    expect(mocks.createProject).toHaveBeenCalledTimes(1);
    expect(mocks.updateProjectConfiguration).toHaveBeenCalledWith(
      'broker-token', 'p9', 1,
      expect.objectContaining({
        sourceControl: expect.objectContaining({
          identityConnectionId: 'identity-connection-B',
        }),
      }),
      'tenant-1',
    );
  });

  it('keeps form values and creates nothing when the submit status check fails', async () => {
    const connected = repoAppStatus();
    mocks.getRepoAppStatus
      .mockResolvedValueOnce(connected)
      .mockRejectedValueOnce(new Error('Identity Broker unavailable'))
      .mockResolvedValueOnce(connected)
      .mockResolvedValueOnce(connected);
    mocks.createProject.mockResolvedValue(projectSummary('p9', 'From GitHub'));
    mocks.updateProjectConfiguration.mockImplementation(async (_token: string, projectId: string, revision: number) =>
      projectConfiguration(projectId, revision + 1));
    window.history.replaceState({}, '', '/projects');
    render(<App />);
    fireEvent.click(await screen.findByRole('button', { name: 'Create project' }));
    fireEvent.change(await screen.findByLabelText('Project name'), { target: { value: 'From GitHub' } });
    fireEvent.click(screen.getByRole('radio', { name: 'GitHub repository' }));
    fireEvent.change(screen.getByLabelText('Repository'), { target: { value: 'octo/agentweaver' } });
    const dialog = within(screen.getByRole('dialog'));
    const submit = dialog.getByRole('button', { name: 'Create project' }) as HTMLButtonElement;
    await waitFor(() => expect(submit.disabled).toBe(false));

    fireEvent.click(submit);
    expect(await dialog.findByText('Identity Broker unavailable')).toBeTruthy();
    await waitFor(() => expect(submit.disabled).toBe(false));
    expect((dialog.getByLabelText('Project name') as HTMLInputElement).value).toBe('From GitHub');
    expect((dialog.getByLabelText('Repository') as HTMLInputElement).value).toBe('octo/agentweaver');
    expect(mocks.createProject).not.toHaveBeenCalled();
    expect(mocks.updateProjectConfiguration).not.toHaveBeenCalled();

    fireEvent.click(submit);
    await screen.findByText('Project From GitHub was created. It uses octo/agentweaver.');
    expect(mocks.createProject).toHaveBeenCalledTimes(1);
  });

  it('only enables creation after a tracked connect callback and a connected Broker status', async () => {
    const notConnected = repoAppStatus(null, 4, 'not_connected');
    mocks.getRepoAppStatus
      .mockResolvedValueOnce(notConnected)
      .mockResolvedValueOnce(repoAppStatus());
    const popup = { name: '', closed: false, close: vi.fn() };
    const openPopup = vi.spyOn(window, 'open').mockReturnValue(popup as unknown as Window);
    mocks.beginRepoAppConnect.mockResolvedValue(undefined);
    window.history.replaceState({}, '', '/projects');
    try {
      render(<App />);
      fireEvent.click(await screen.findByRole('button', { name: 'Create project' }));
      fireEvent.change(await screen.findByLabelText('Project name'), { target: { value: 'From GitHub' } });
      fireEvent.click(screen.getByRole('radio', { name: 'GitHub repository' }));
      fireEvent.change(screen.getByLabelText('Repository'), { target: { value: 'octo/agentweaver' } });
      const dialog = within(screen.getByRole('dialog'));
      const submit = dialog.getByRole('button', { name: 'Create project' }) as HTMLButtonElement;
      await screen.findByText('No GitHub Repo App connection is available for this identity.');
      expect(submit.disabled).toBe(true);

      fireEvent.click(dialog.getByRole('button', { name: 'Connect GitHub Repo App' }));
      await waitFor(() => expect(mocks.beginRepoAppConnect).toHaveBeenCalledWith(
        popup,
        expect.any(AbortSignal),
      ));
      expect(submit.disabled).toBe(true);

      act(() => {
        window.dispatchEvent(new MessageEvent('message', {
          origin: window.location.origin,
          source: popup as unknown as MessageEventSource,
          data: { type: 'agentweaver.repo-app.connected' },
        }));
      });
      expect(await screen.findByText('identity-app-1', { selector: 'code' })).toBeTruthy();
      await waitFor(() => expect(submit.disabled).toBe(false));
      expect(mocks.createProject).not.toHaveBeenCalled();
    } finally {
      openPopup.mockRestore();
    }
  });

  it('ignores a late status response after closing and reopening GitHub project creation', async () => {
    const staleStatus = deferred<ReturnType<typeof repoAppStatus>>();
    const currentStatus = deferred<ReturnType<typeof repoAppStatus>>();
    mocks.getRepoAppStatus
      .mockReturnValueOnce(staleStatus.promise)
      .mockReturnValueOnce(currentStatus.promise);
    window.history.replaceState({}, '', '/projects');
    render(<App />);
    fireEvent.click(await screen.findByRole('button', { name: 'Create project' }));
    fireEvent.change(await screen.findByLabelText('Project name'), { target: { value: 'From GitHub' } });
    fireEvent.click(screen.getByRole('radio', { name: 'GitHub repository' }));
    fireEvent.change(screen.getByLabelText('Repository'), { target: { value: 'octo/agentweaver' } });
    await waitFor(() => expect(mocks.getRepoAppStatus).toHaveBeenCalledTimes(1));

    fireEvent.click(within(screen.getByRole('dialog')).getByRole('button', { name: 'Cancel' }));
    await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());
    fireEvent.click(screen.getByRole('button', { name: 'Create project' }));
    const submit = within(screen.getByRole('dialog')).getByRole('button', { name: 'Create project' }) as HTMLButtonElement;
    await waitFor(() => expect(mocks.getRepoAppStatus).toHaveBeenCalledTimes(2));
    expect(submit.disabled).toBe(true);
    await act(async () => { staleStatus.resolve(repoAppStatus('stale-connection')); });
    expect(submit.disabled).toBe(true);

    await act(async () => { currentStatus.resolve(repoAppStatus('current-connection')); });
    await waitFor(() => expect(submit.disabled).toBe(false));
    expect(screen.getByText('current-connection', { selector: 'code' })).toBeTruthy();
    expect(mocks.createProject).not.toHaveBeenCalled();
  });

  it('keeps form and account controls disabled until GitHub project setup finishes', async () => {
    const pendingCreate = deferred<ReturnType<typeof projectSummary>>();
    const storedConfiguration = projectConfiguration('p9', 8);
    mocks.getRepoAppStatus.mockResolvedValue(repoAppStatus());
    mocks.createProject.mockReturnValue(pendingCreate.promise);
    mocks.getProjectConfiguration.mockImplementation(async () => {
      assertSubmissionControlsDisabled();
      return storedConfiguration;
    });
    mocks.updateProjectConfiguration.mockImplementation(async (_token: string, projectId: string, revision: number) => {
      assertSubmissionControlsDisabled();
      return projectConfiguration(projectId, revision + 1);
    });
    window.history.replaceState({}, '', '/projects');
    render(<App />);

    function assertSubmissionControlsDisabled() {
      const dialog = within(screen.getByRole('dialog'));
      for (const name of ['Blank project', 'GitHub repository'])
        expect((dialog.getByRole('radio', { name }) as HTMLInputElement).disabled).toBe(true);
      expect((dialog.getByLabelText('Project name') as HTMLInputElement).disabled).toBe(true);
      expect((dialog.getByLabelText('Repository') as HTMLInputElement).disabled).toBe(true);
      for (const name of [
        'Reauthorize GitHub Repo App',
        'Browse repositories',
        'Disconnect GitHub',
        'Refresh status',
      ])
        expect((dialog.getByRole('button', { name }) as HTMLButtonElement).disabled).toBe(true);
      const submit = dialog.queryByRole('button', { name: 'Create project' }) ??
        dialog.getByRole('button', { name: 'Creating…' });
      expect((submit as HTMLButtonElement).disabled).toBe(true);
    }

    fireEvent.click(await screen.findByRole('button', { name: 'Create project' }));
    fireEvent.change(await screen.findByLabelText('Project name'), { target: { value: 'From GitHub' } });
    fireEvent.click(screen.getByRole('radio', { name: 'GitHub repository' }));
    fireEvent.change(screen.getByLabelText('Repository'), { target: { value: 'octo/agentweaver' } });
    const submit = within(screen.getByRole('dialog')).getByRole('button', { name: 'Create project' }) as HTMLButtonElement;
    await waitFor(() => expect(submit.disabled).toBe(false));
    fireEvent.click(submit);
    await waitFor(() => expect(mocks.createProject).toHaveBeenCalledTimes(1));
    assertSubmissionControlsDisabled();

    await act(async () => { pendingCreate.resolve(projectSummary('p9', 'From GitHub')); });
    await screen.findByText('Project From GitHub was created. It uses octo/agentweaver.');
    expect(mocks.getProjectConfiguration).toHaveBeenCalledTimes(1);
    expect(mocks.updateProjectConfiguration).toHaveBeenCalledTimes(1);
    expect(screen.queryByRole('dialog')).toBeNull();
  });

  it('creates a blank project without reading Broker status or writing repository settings', async () => {
    mocks.createProject.mockResolvedValue(projectSummary('p9', 'Blank project'));
    window.history.replaceState({}, '', '/projects');
    render(<App />);
    fireEvent.click(await screen.findByRole('button', { name: 'Create project' }));
    fireEvent.change(await screen.findByLabelText('Project name'), { target: { value: 'Blank project' } });
    fireEvent.click(within(screen.getByRole('dialog')).getByRole('button', { name: 'Create project' }));

    expect(await screen.findByText('Project Blank project was created.')).toBeTruthy();
    expect(mocks.getRepoAppStatus).not.toHaveBeenCalled();
    expect(mocks.updateProjectConfiguration).not.toHaveBeenCalled();
  });

  it('uses the retained collapse control and hides unsupported navigation', async () => {
    mocks.getProject.mockResolvedValue(projectSummary('p1', 'Fixture project', [
      { resourceType: 'project', resourceId: 'p1', role: 'owner' },
    ]));
    window.history.replaceState({}, '', '/projects/p1');
    render(<App />);
    await screen.findByText('Fixture project');
    expect(await screen.findByText('Owner')).toBeTruthy();
    const nav = screen.getByRole('navigation', { name: 'Primary navigation' });
    expect(within(nav).getByRole('link', { name: 'Orchestrations' })).toBeTruthy();
    expect(within(nav).getByRole('link', { name: 'Skills' })).toBeTruthy();
    expect(within(nav).getByRole('link', { name: 'Board' }).getAttribute('href')).toBe('/projects/p1/board');
    for (const name of ['Flow', 'Workspace', 'Workflows', 'Observability', 'Diagnostics', 'Heartbeat', 'Cluster']) {
      expect(within(nav).getByRole('link', { name })).toBeTruthy();
    }
    fireEvent.click(screen.getByRole('button', { name: 'Collapse navigation' }));
    expect(nav.getAttribute('data-collapsed')).toBe('true');
    fireEvent.click(screen.getByRole('button', { name: 'Expand navigation' }));
    expect(nav.getAttribute('data-collapsed')).toBe('false');
  });

  it.each([
    ['flow', 'Open'],
    ['workspace', 'Pull requests'],
    ['workflows', 'Active workflow'],
    ['observability/traces', 'Recent runs'],
    ['diagnostics', 'Areas that are not ready'],
    ['heartbeat', 'Active and blocked runs'],
    ['cluster', 'Platform components'],
  ])('opens the %s page with its supported parts and names what is missing', async (path, section) => {
    window.history.replaceState({}, '', `/projects/p1/${path}`);
    render(<App />);
    expect(await screen.findByText(section)).toBeTruthy();
    expect(screen.getByText('Not available in this version')).toBeTruthy();
    expect(window.location.pathname).toBe(`/projects/p1/${path}`);
  });

  it('reads recorded pull requests and synced issues for the Workspace page', async () => {
    mocks.listProjectIssues.mockResolvedValue({
      projectId: 'p1',
      items: [{ taskId: 't1', taskState: 'backlog', providerId: 'github', repository: { owner: 'octo', name: 'repo' }, number: 7, title: 'Fix login', state: 'open', createdAt: '2026-01-01T00:00:00Z', updatedAt: '2026-01-01T00:00:00Z' }],
      nextCursor: null,
    });
    window.history.replaceState({}, '', '/projects/p1/workspace');
    render(<App />);
    expect(await screen.findByText('#7 Fix login')).toBeTruthy();
    expect(await screen.findByText('No run has opened a pull request yet.')).toBeTruthy();
    expect(mocks.listProjectPullRequests).toHaveBeenCalledWith('broker-token', 'p1', { state: 'all', pageSize: 20 }, 'tenant-1');
    expect(mocks.listProjectIssues).toHaveBeenCalledWith('broker-token', 'p1', { state: 'open', pageSize: 20 }, 'tenant-1');
  });

  it('explains a 403 for the platform report on the Cluster page', async () => {
    mocks.getPlatformComponents.mockRejectedValue(new GatewayError(403, { code: 'forbidden' }, 'Forbidden'));
    window.history.replaceState({}, '', '/projects/p1/cluster');
    render(<App />);
    expect(await screen.findByText('Only tenant or platform administrators can view platform components.')).toBeTruthy();
    // The web app version remains visible when this admin-only report returns 403.
    expect(screen.getByTestId('web-app-version').textContent).toMatch(/^Web app version v\d+\.\d+\.\d+/);
  });

  it('counts backlog tasks by Board column on the Flow page', async () => {
    const task = (taskId: string, state: string, extra: Record<string, unknown> = {}) => ({
      reference: { projectId: 'p1', taskId }, revision: 1, state, isArchived: false,
      isAutomationInvocationPending: false, title: taskId, description: null, lifecycle: 'open', repositoryIssue: null, position: 0, ...extra,
    });
    mocks.readProjectBacklog.mockResolvedValue({
      projectId: 'p1',
      revision: 2,
      tasks: [task('a', 'backlog'), task('b', 'ready'), task('c', 'claimed'), task('d', 'ready', { lifecycle: 'closed' }), task('e', 'backlog', { isArchived: true })],
      dependencies: [],
    });
    window.history.replaceState({}, '', '/projects/p1/flow');
    render(<App />);
    const list = await screen.findByLabelText('Tasks by stage');
    await waitFor(() => expect(within(list).getAllByText('1')).toHaveLength(4));
    expect(within(list).getByText('Done')).toBeTruthy();
  });

  it('opens the project Board from its address and adds a task through Start task', async () => {
    const task = (taskId: string, title: string, revision: number) => ({
      reference: { projectId: 'p1', taskId }, revision, state: 'backlog', isArchived: false,
      isAutomationInvocationPending: false, title, description: null, lifecycle: 'open', repositoryIssue: null, position: 0,
    });
    mocks.readProjectBacklog.mockResolvedValue({ projectId: 'p1', revision: 3, tasks: [task('t1', 'Existing task', 1)], dependencies: [] });
    mocks.captureBacklogTask.mockImplementation(async (_token: string, projectId: string, request: { taskId: string; content: { title: string } }) => {
      // After the capture, reads return the graph with the new task.
      const graph = { projectId, revision: 4, tasks: [task('t1', 'Existing task', 1), task(request.taskId, request.content.title, 1)], dependencies: [] };
      mocks.readProjectBacklog.mockResolvedValue(graph);
      return graph;
    });
    window.history.replaceState({}, '', '/projects/p1/board');
    render(<App />);
    const backlog = await screen.findByTestId('column-backlog');
    expect(await within(backlog).findByText('Existing task')).toBeTruthy();
    expect(screen.queryByText('Not available in this version')).toBeNull();

    fireEvent.click(await screen.findByRole('button', { name: 'Start task' }));
    const dialog = await screen.findByRole('dialog');
    fireEvent.change(within(dialog).getByRole('textbox', { name: 'New task title' }), { target: { value: 'Write release notes' } });
    fireEvent.click(within(dialog).getByRole('button', { name: 'Add' }));

    await waitFor(() => expect(mocks.captureBacklogTask).toHaveBeenCalledWith(
      'broker-token', 'p1', expect.objectContaining({ content: { title: 'Write release notes' }, expectedGraphRevision: 3 }), 'tenant-1'));
    expect(await within(screen.getByTestId('column-backlog')).findByText(
      'Write release notes',
      { selector: 'span' },
    )).toBeTruthy();
    expect(window.location.pathname).toBe('/projects/p1/board');
  });

  it('distinguishes unknown addresses from unavailable legacy features', async () => {
    window.history.replaceState({}, '', '/unknown-page');
    render(<App />);
    expect(await screen.findByRole('heading', { name: 'Page not found' })).toBeTruthy();
    expect(screen.queryByText('Not available in this version')).toBeNull();
  });

  it('keeps orchestration bookmarks and their selected run view', async () => {
    mocks.binding = { projectId: 'p1', runId: 'r1' };
    configureRunSnapshots('p1', 'r1');
    window.history.replaceState({}, '', '/projects/p1/orchestrations/r1?view=chat&source=bookmark');
    render(<App />);
    // The old orchestrations address still opens the run, on the view it named,
    // and keeps the other query parameters.
    const chat = await screen.findByRole('tab', { name: 'Chat' });
    expect(chat.getAttribute('aria-selected')).toBe('true');
    expect(window.location.search).toContain('source=bookmark');
  });

  it('explains known permissions and links each one to Agentweaver documentation', () => {
    mocks.consent = {
      consent_required: true,
      consent_handle: 'consent-1',
      client_id: 'agentweaver-web',
      requested_scopes: [
        'openid',
        'profile',
        'email',
        'offline_access',
        'api.read',
        'projects.admin',
        'projects.orchestrator',
      ],
      csrf_token: 'csrf-1',
    };

    render(<App />);

    const scopeDetails: Record<string, { summary: string; tooltip: string; anchor: string }> = {
      openid: {
        summary: 'Lets Agentweaver confirm who you are.',
        tooltip: 'Lets you sign in to Agentweaver. The sign-in service uses an account ID to recognize you.',
        anchor: 'openid',
      },
      profile: {
        summary: 'Requests your profile details.',
        tooltip: 'Agentweaver does not include profile details in the sign-in tokens it gives to apps.',
        anchor: 'profile',
      },
      email: {
        summary: 'Requests your email address.',
        tooltip: 'Agentweaver does not include your email address in the sign-in tokens it gives to apps.',
        anchor: 'email',
      },
      offline_access: {
        summary: 'Lets the app renew your sign-in while the page is open.',
        tooltip: 'The Web app keeps tokens in memory. After a reload, it tries one silent sign-in in this tab.',
        anchor: 'offline-access',
      },
      'api.read': {
        summary: 'Lets the app send requests to Agentweaver.',
        tooltip: 'This permission alone does not give the app project access or a role. Agentweaver checks your project access and the requested action.',
        anchor: 'api-read',
      },
      'projects.admin': {
        summary: 'Lets the app ask to manage a project.',
        tooltip: 'This permission does not make you a project administrator. Agentweaver checks your project access and role before each action.',
        anchor: 'projects-admin',
      },
      'projects.orchestrator': {
        summary: 'Lets the app work with project runs.',
        tooltip: 'For each run, Agentweaver checks your current project access and your assignment to manage runs. It checks that saved settings match this project and run. This permission alone does not give project access or a role.',
        anchor: 'projects-orchestrator',
      },
    };
    const documentationUrl = 'https://sabbour.me/agentweaver/v1/guide/identity-scopes.html';

    expect(screen.getByRole('heading', { name: 'Review access' })).toBeTruthy();
    expect(screen.getByText("Agentweaver's sign-in service asks to use these permissions for this app.")).toBeTruthy();
    for (const scope of mocks.consent.requested_scopes) {
      const details = scopeDetails[scope];
      const help = screen.getByRole('button', { name: `About ${scope}` });
      const tooltip = screen.getByText(details.tooltip);
      expect(screen.getByText(scope)).toBeTruthy();
      expect(screen.getByText(details.summary)).toBeTruthy();
      expect(help.getAttribute('aria-describedby')).toContain(tooltip.id);
      expect(screen.getByRole('link', { name: `Documentation for ${scope}` }).getAttribute('href'))
        .toBe(`${documentationUrl}#${details.anchor}`);
    }
  });

  it('shows the raw name and a generic explanation for an unknown permission', () => {
    const unknownScopes = ['custom.resource', 'constructor', 'toString', '__proto__'];
    mocks.consent = {
      consent_required: true,
      consent_handle: 'consent-2',
      client_id: 'agentweaver-web',
      requested_scopes: unknownScopes,
      csrf_token: 'csrf-2',
    };

    render(<App />);

    const summary = 'Agentweaver does not explain this permission.';
    const tooltipText = 'The app or service defines what this permission allows. Ask your administrator before approving it.';
    const tooltips = screen.getAllByText(tooltipText);
    expect(screen.getAllByText(summary)).toHaveLength(unknownScopes.length);
    expect(tooltips).toHaveLength(unknownScopes.length);
    for (const [index, scope] of unknownScopes.entries()) {
      expect(screen.getByText(scope)).toBeTruthy();
      expect(screen.getByRole('button', { name: `About ${scope}` }).getAttribute('aria-describedby'))
        .toContain(tooltips[index].id);
      expect(screen.getByRole('link', { name: `Documentation for ${scope}` }).getAttribute('href'))
        .toBe('https://sabbour.me/agentweaver/v1/guide/identity-scopes.html#unknown-scopes');
    }
  });

  it('renders the Copilot popup callback outside the authenticated provider', async () => {
    const previousOpener = Object.getOwnPropertyDescriptor(window, 'opener');
    const opener = { postMessage: vi.fn() } as unknown as Window;
    Object.defineProperty(window, 'opener', { configurable: true, value: opener });
    const close = vi.spyOn(window, 'close').mockImplementation(() => {});
    window.__AGENTWEAVER_COPILOT_CALLBACK__ = {
      type: 'agentweaver.copilot-user.callback',
      state: 'request-1',
      code: 'one-time-code',
    };
    window.history.replaceState({}, '', '/auth/github/copilot-app/callback');
    try {
      render(<App />);
      await waitFor(() => expect(opener.postMessage).toHaveBeenCalledWith(
        {
          type: 'agentweaver.copilot-user.callback',
          state: 'request-1',
          code: 'one-time-code',
        },
        window.location.origin,
      ));
      expect(mocks.authProvider).not.toHaveBeenCalled();
      expect(window.__AGENTWEAVER_COPILOT_CALLBACK__).toBeUndefined();
      expect(close).toHaveBeenCalledOnce();
    } finally {
      close.mockRestore();
      if (previousOpener)
        Object.defineProperty(window, 'opener', previousOpener);
      else
        Reflect.deleteProperty(window, 'opener');
      window.__AGENTWEAVER_COPILOT_CALLBACK__ = undefined;
    }
  });

  it('relays a Remote MCP OAuth authorization-code callback', async () => {
    const previousOpener = Object.getOwnPropertyDescriptor(window, 'opener');
    const opener = { postMessage: vi.fn() } as unknown as Window;
    Object.defineProperty(window, 'opener', { configurable: true, value: opener });
    const close = vi.spyOn(window, 'close').mockImplementation(() => {});
    const state = 'A'.repeat(43);
    window.history.replaceState(
      {},
      '',
      `/auth/remote-mcp/oauth/callback?state=${state}&code=provider-code`,
    );
    try {
      render(<App />);
      await waitFor(() => expect(opener.postMessage).toHaveBeenCalledWith(
        {
          type: 'agentweaver.remote-mcp.oauth.callback',
          state,
          code: 'provider-code',
        },
        window.location.origin,
      ));
      expect(window.location.search).toBe('');
      expect(mocks.authProvider).not.toHaveBeenCalled();
      expect(close).toHaveBeenCalledOnce();
    } finally {
      close.mockRestore();
      if (previousOpener)
        Object.defineProperty(window, 'opener', previousOpener);
      else
        Reflect.deleteProperty(window, 'opener');
    }
  });

  it('relays provider cancellation through the Remote MCP OAuth callback', async () => {
    const previousOpener = Object.getOwnPropertyDescriptor(window, 'opener');
    const opener = { postMessage: vi.fn() } as unknown as Window;
    Object.defineProperty(window, 'opener', { configurable: true, value: opener });
    const close = vi.spyOn(window, 'close').mockImplementation(() => {});
    const state = 'C'.repeat(43);
    window.history.replaceState(
      {},
      '',
      `/auth/remote-mcp/oauth/callback?state=${state}&error=access_denied`,
    );
    try {
      render(<App />);
      await waitFor(() => expect(opener.postMessage).toHaveBeenCalledWith(
        {
          type: 'agentweaver.remote-mcp.oauth.callback',
          state,
          error: 'access_denied',
        },
        window.location.origin,
      ));
      expect(window.location.search).toBe('');
      expect(mocks.authProvider).not.toHaveBeenCalled();
      expect(close).toHaveBeenCalledOnce();
    } finally {
      close.mockRestore();
      if (previousOpener)
        Object.defineProperty(window, 'opener', previousOpener);
      else
        Reflect.deleteProperty(window, 'opener');
    }
  });

  it('submits same-origin Remote MCP popup messages using the current bearer session', async () => {
    const popup = { closed: false } as unknown as Window;
    const state = 'B'.repeat(43);
    render(<App />);

    window.dispatchEvent(new MessageEvent('message', {
      origin: window.location.origin,
      source: popup,
      data: {
        type: 'agentweaver.remote-mcp.oauth.callback',
        state,
        code: 'provider-code',
      },
    }));

    await waitFor(() => expect(mocks.completeRemoteMcpOAuthCallback).toHaveBeenCalledWith(
      'broker-token',
      {
        type: 'agentweaver.remote-mcp.oauth.callback',
        state,
        code: 'provider-code',
      },
      'tenant-1',
    ));
    expect(await screen.findByText(
      'The Remote MCP authorization was received by Identity.',
    )).toBeDefined();
  });

  it('submits provider cancellation to Identity using the current bearer session', async () => {
    const popup = { closed: false } as unknown as Window;
    const state = 'D'.repeat(43);
    mocks.completeRemoteMcpOAuthCallback.mockRejectedValueOnce(
      new GatewayError(400, { code: 'remote_mcp_oauth_consent_denied' }, 'Consent was denied.'),
    );
    render(<App />);

    window.dispatchEvent(new MessageEvent('message', {
      origin: window.location.origin,
      source: popup,
      data: {
        type: 'agentweaver.remote-mcp.oauth.callback',
        state,
        error: 'access_denied',
      },
    }));

    await waitFor(() => expect(mocks.completeRemoteMcpOAuthCallback).toHaveBeenCalledWith(
      'broker-token',
      {
        type: 'agentweaver.remote-mcp.oauth.callback',
        state,
        error: 'access_denied',
      },
      'tenant-1',
    ));
    expect(await screen.findByText(
      'The Remote MCP authorization was canceled.',
    )).toBeDefined();
  });

  it('does not report cancellation when Identity returns success', async () => {
    const popup = { closed: false } as unknown as Window;
    const state = 'E'.repeat(43);
    render(<App />);

    window.dispatchEvent(new MessageEvent('message', {
      origin: window.location.origin,
      source: popup,
      data: {
        type: 'agentweaver.remote-mcp.oauth.callback',
        state,
        error: 'access_denied',
      },
    }));

    await waitFor(() => expect(mocks.completeRemoteMcpOAuthCallback).toHaveBeenCalledWith(
      'broker-token',
      {
        type: 'agentweaver.remote-mcp.oauth.callback',
        state,
        error: 'access_denied',
      },
      'tenant-1',
    ));
    expect(await screen.findByText(
      'The Remote MCP authorization was received by Identity.',
    )).toBeDefined();
    expect(screen.queryByText('The Remote MCP authorization was canceled.')).toBeNull();
  });

  it('relays only identity callbacks from the configured Broker issuer', async () => {
    const previousOpener = Object.getOwnPropertyDescriptor(window, 'opener');
    const opener = { postMessage: vi.fn() } as unknown as Window;
    Object.defineProperty(window, 'opener', { configurable: true, value: opener });
    window.__AGENTWEAVER_IDENTITY_CALLBACK__ =
      '?code=one-time-code&state=state-value&iss=https%3A%2F%2Fidentity.example.test%2F';
    window.history.replaceState({}, '', '/auth/callback');
    try {
      render(<App />);

      await waitFor(() => expect(opener.postMessage).toHaveBeenCalledWith(
        {
          type: 'agentweaver.identity.callback',
          state: 'state-value',
          code: 'one-time-code',
        },
        window.location.origin,
      ));
      expect(mocks.authProvider).not.toHaveBeenCalled();
    } finally {
      window.__AGENTWEAVER_IDENTITY_CALLBACK__ = undefined;
      if (previousOpener)
        Object.defineProperty(window, 'opener', previousOpener);
      else
        Reflect.deleteProperty(window, 'opener');
    }
  });

  it('relays an identity callback from a hidden same-origin frame to its parent', async () => {
    const previousParent = Object.getOwnPropertyDescriptor(window, 'parent');
    const parent = { postMessage: vi.fn() } as unknown as Window;
    Object.defineProperty(window, 'parent', { configurable: true, value: parent });
    window.__AGENTWEAVER_IDENTITY_CALLBACK__ =
      '?code=one-time-code&state=state-value&iss=https%3A%2F%2Fidentity.example.test%2F';
    window.history.replaceState({}, '', '/auth/callback');
    try {
      render(<App />);

      await waitFor(() => expect(parent.postMessage).toHaveBeenCalledWith(
        {
          type: 'agentweaver.identity.callback',
          state: 'state-value',
          code: 'one-time-code',
        },
        window.location.origin,
      ));
      expect(mocks.authProvider).not.toHaveBeenCalled();
    } finally {
      window.__AGENTWEAVER_IDENTITY_CALLBACK__ = undefined;
      if (previousParent)
        Object.defineProperty(window, 'parent', previousParent);
      else
        Reflect.deleteProperty(window, 'parent');
    }
  });

  it('shows an invalid response for an identity callback from another issuer', async () => {
    const previousOpener = Object.getOwnPropertyDescriptor(window, 'opener');
    const opener = { postMessage: vi.fn() } as unknown as Window;
    const close = vi.spyOn(window, 'close').mockImplementation(() => {});
    Object.defineProperty(window, 'opener', { configurable: true, value: opener });
    window.__AGENTWEAVER_IDENTITY_CALLBACK__ =
      '?code=one-time-code&state=state-value&iss=https%3A%2F%2Fother.example.test%2F';
    window.history.replaceState({}, '', '/auth/callback');
    try {
      render(<App />);

      expect(await screen.findByText(
        'The sign-in response is invalid. Return to Agentweaver and try again.',
      )).toBeDefined();
      expect(opener.postMessage).not.toHaveBeenCalled();
      expect(close).toHaveBeenCalledOnce();
      expect(mocks.authProvider).not.toHaveBeenCalled();
    } finally {
      close.mockRestore();
      window.__AGENTWEAVER_IDENTITY_CALLBACK__ = undefined;
      if (previousOpener)
        Object.defineProperty(window, 'opener', previousOpener);
      else
        Reflect.deleteProperty(window, 'opener');
    }
  });

  it('returns Repo App callback results to the originating browser window', async () => {
    const previousOpener = Object.getOwnPropertyDescriptor(window, 'opener');
    const opener = { postMessage: vi.fn() } as unknown as Window;
    Object.defineProperty(window, 'opener', { configurable: true, value: opener });
    const close = vi.spyOn(window, 'close').mockImplementation(() => {});
    try {
      window.history.replaceState({}, '', '/projects?repo_app_auth=success');
      render(<App />);

      await waitFor(() => {
        expect(opener.postMessage).toHaveBeenCalledWith(
          {
            type: 'agentweaver.repo-app.callback',
            kind: 'authorization',
            outcome: 'success',
          },
          window.location.origin,
        );
      });
      expect(close).toHaveBeenCalledOnce();
    } finally {
      close.mockRestore();
      if (previousOpener)
        Object.defineProperty(window, 'opener', previousOpener);
      else
        Reflect.deleteProperty(window, 'opener');
    }
  });

  it('relays only the exact Broker callback from its tracked popup request', async () => {
    const previousOpener = Object.getOwnPropertyDescriptor(window, 'opener');
    const previousName = window.name;
    const opener = { postMessage: vi.fn() } as unknown as Window;
    Object.defineProperty(window, 'opener', { configurable: true, value: opener });
    window.name = 'agentweaver-repo-app-1-abc';
    window.__AGENTWEAVER_REPO_APP_CALLBACK__ = true;
    const close = vi.spyOn(window, 'close').mockImplementation(() => {});
    window.history.replaceState({}, '', '/settings/source-control');
    try {
      render(<App />);

      await waitFor(() => expect(opener.postMessage).toHaveBeenCalledWith(
        {
          type: 'agentweaver.repo-app.connected',
        },
        window.location.origin,
      ));
      expect(mocks.authProvider).not.toHaveBeenCalled();
      expect(close).toHaveBeenCalledOnce();
    } finally {
      close.mockRestore();
      window.name = previousName;
      window.__AGENTWEAVER_REPO_APP_CALLBACK__ = undefined;
      if (previousOpener)
        Object.defineProperty(window, 'opener', previousOpener);
      else
        Reflect.deleteProperty(window, 'opener');
    }
  });

  it('does not infer a Repo App connection from a standalone callback', async () => {
    const previousOpener = Object.getOwnPropertyDescriptor(window, 'opener');
    window.__AGENTWEAVER_REPO_APP_CALLBACK__ = true;
    window.name = '';
    Object.defineProperty(window, 'opener', { configurable: true, value: null });
    window.history.replaceState({}, '', '/settings/source-control');
    try {
      render(<App />);

      expect(await screen.findByText(
        'The Broker callback has no tracked account window. The connection status is unknown. Return to account settings and refresh the status.',
      )).toBeTruthy();
      expect(mocks.authProvider).not.toHaveBeenCalled();
    } finally {
      window.__AGENTWEAVER_REPO_APP_CALLBACK__ = undefined;
      if (previousOpener)
        Object.defineProperty(window, 'opener', previousOpener);
      else
        Reflect.deleteProperty(window, 'opener');
    }
  });

  it('uses Broker account status, repository browsing, selection-independent disconnect, and native popup connect', async () => {
    const connectedStatus = {
      state: 'connected',
      localReadiness: 'access_token_available',
      connectionId: 'identity-app-1',
      connectionRevision: 4,
      githubLogin: 'octo',
      accessTokenExpiresAt: '2026-10-08T18:00:00Z',
      updatedAt: '2026-10-08T17:00:00Z',
    };
    mocks.getRepoAppStatus.mockResolvedValue(connectedStatus);
    mocks.getRepoAppRepositories.mockResolvedValue({
      connectionId: 'identity-app-1',
      connectionRevision: 4,
      githubLogin: 'octo',
      repositories: [{
        installationId: 101,
        repositoryId: 202,
        fullName: 'octo/agentweaver',
        ownerLogin: 'octo',
        isPrivate: true,
        defaultBranch: 'main',
      }],
    });
    mocks.disconnectRepoApp.mockResolvedValue({
      state: 'revoked',
      localReadiness: 'reauthorization_required',
      connectionId: 'identity-app-1',
      connectionRevision: 5,
      githubLogin: 'octo',
      accessTokenExpiresAt: null,
      updatedAt: '2026-10-08T18:00:00Z',
    });
    const popup = {
      name: '',
      closed: false,
      close: vi.fn(),
    } as unknown as Window;
    const openPopup = vi.spyOn(window, 'open').mockReturnValue(popup);
    render(<App />);

    await screen.findByText('octo', { selector: 'strong' });
    expect(mocks.getRepoAppStatus).toHaveBeenCalledWith();
    fireEvent.click(screen.getByRole('button', { name: 'Browse repositories' }));
    await screen.findByText('octo/agentweaver', { selector: 'strong' });
    expect(mocks.getRepoAppRepositories).toHaveBeenCalledWith();

    fireEvent.click(screen.getByRole('button', { name: 'Disconnect GitHub' }));
    await screen.findByText('GitHub Repo App was disconnected from this identity.');
    expect(mocks.disconnectRepoApp).toHaveBeenCalledWith('identity-app-1', 4);

    fireEvent.click(screen.getByRole('button', { name: 'Connect GitHub Repo App' }));
    await waitFor(() => expect(mocks.beginRepoAppConnect).toHaveBeenCalledWith(
      popup,
      expect.any(AbortSignal),
    ));
    expect(openPopup).toHaveBeenCalledOnce();
    openPopup.mockRestore();
  });

  it('times out a Repo App popup while Broker CSRF startup is stalled', async () => {
    vi.useFakeTimers();
    const start = deferred<void>();
    let signal: AbortSignal | undefined;
    mocks.beginRepoAppConnect.mockImplementation((_popup, requestSignal) => {
      signal = requestSignal;
      return start.promise;
    });
    const popup = {
      name: '',
      closed: false,
      close() { this.closed = true; },
    };
    const openPopup = vi.spyOn(window, 'open').mockReturnValue(popup as unknown as Window);

    try {
      render(<App />);
      await act(async () => { await vi.advanceTimersByTimeAsync(0); });
      expect(screen.getByText('No GitHub Repo App connection is available for this identity.')).toBeTruthy();

      fireEvent.click(screen.getByRole('button', { name: 'Connect GitHub Repo App' }));
      expect(mocks.beginRepoAppConnect).toHaveBeenCalledOnce();
      expect(signal?.aborted).toBe(false);

      await act(async () => { await vi.advanceTimersByTimeAsync(10 * 60 * 1000); });

      expect(signal?.aborted).toBe(true);
      expect(popup.closed).toBe(true);
      expect(screen.getByText(
        'GitHub authorization timed out before it started. Start the connection again.',
      )).toBeTruthy();
      expect((screen.getByRole(
        'button',
        { name: 'Connect GitHub Repo App' },
      ) as HTMLButtonElement).disabled).toBe(false);
    } finally {
      vi.useRealTimers();
      openPopup.mockRestore();
    }
  });

  it('cancels a deferred Repo App CSRF submission and ignores stale status and callbacks after navigation', async () => {
    const csrfResponse = deferred<Response>();
    const staleStatusResponse = deferred<Response>();
    const notConnected = {
      state: 'not_connected',
      localReadiness: 'not_connected',
      connectionId: null,
      connectionRevision: null,
      githubLogin: null,
      accessTokenExpiresAt: null,
      updatedAt: null,
    };
    const staleConnected = {
      state: 'connected',
      localReadiness: 'access_token_available',
      connectionId: 'stale-connection',
      connectionRevision: 1,
      githubLogin: 'stale-user',
      accessTokenExpiresAt: '2026-10-08T18:00:00Z',
      updatedAt: '2026-10-08T17:00:00Z',
    };
    let statusRequests = 0;
    mocks.useRealRepoAppClient = true;
    mocks.getProjectConfiguration.mockResolvedValue(projectConfiguration('p1', 1));
    mocks.repoAppFetch.mockImplementation((input) => {
      const url = String(input);
      if (url.endsWith('/status')) {
        statusRequests += 1;
        return statusRequests === 2
          ? staleStatusResponse.promise
          : Promise.resolve(Response.json(notConnected));
      }
      if (url.endsWith('/csrf')) return csrfResponse.promise;
      throw new Error(`Unexpected Repo App request: ${url}`);
    });
    const popup = {
      name: '',
      closed: false,
      close() { this.closed = true; },
    };
    const closePopup = vi.spyOn(popup, 'close');
    const openPopup = vi.spyOn(window, 'open').mockReturnValue(popup as unknown as Window);
    const submit = vi.spyOn(HTMLFormElement.prototype, 'submit').mockImplementation(() => {});
    const navigate = (path: string) => {
      act(() => {
        window.history.pushState({}, '', path);
        window.dispatchEvent(new PopStateEvent('popstate'));
      });
    };

    try {
      render(<App />);
      await screen.findByText('No GitHub Repo App connection is available for this identity.');
      fireEvent.click(screen.getByRole('button', { name: 'Connect GitHub Repo App' }));
      await waitFor(() => expect(mocks.repoAppFetch).toHaveBeenCalledWith(
        expect.stringMatching(/\/auth\/github\/repo-app\/csrf$/),
        expect.objectContaining({ method: 'GET', signal: expect.any(AbortSignal) }),
      ));

      navigate('/projects');
      expect(closePopup).toHaveBeenCalledOnce();
      expect(popup.closed).toBe(true);

      navigate('/projects/p1/settings?section=connections');
      await waitFor(() => expect(statusRequests).toBe(2));
      navigate('/projects');
      navigate('/projects/p1/settings?section=connections');
      await screen.findByText('No GitHub Repo App connection is available for this identity.');
      expect(statusRequests).toBe(3);

      await act(async () => {
        staleStatusResponse.resolve(Response.json(staleConnected));
        await staleStatusResponse.promise;
      });
      expect(screen.queryByText('Connected as')).toBeNull();
      expect(screen.queryByText('stale-user', { selector: 'strong' })).toBeNull();

      const staleCallback = new MessageEvent('message', {
        origin: window.location.origin,
        data: { type: 'agentweaver.repo-app.connected' },
      });
      Object.defineProperty(staleCallback, 'source', { value: popup });
      act(() => window.dispatchEvent(staleCallback));
      expect(statusRequests).toBe(3);

      await act(async () => {
        csrfResponse.resolve(Response.json({ csrf_token: 'late-csrf' }));
        await csrfResponse.promise;
      });
      await waitFor(() => expect(mocks.repoAppFetch).toHaveBeenCalledTimes(4));
      expect(submit).not.toHaveBeenCalled();
      expect(mocks.repoAppFetch.mock.calls.map(([input]) => String(input)))
        .not.toContain('https://identity.example.test/auth/github/repo-app/connect');
      expect(screen.queryByText(/authorization request was cancelled/i)).toBeNull();
      expect(screen.queryByText('Connected as')).toBeNull();
    } finally {
      submit.mockRestore();
      openPopup.mockRestore();
      closePopup.mockRestore();
    }
  });

  it('does not show a Run chat shortcut in the shell', () => {
    // Even with a run-bound session, chat is reached from the run page, not a shell button.
    mocks.binding = { projectId: 'p1', runId: 'r1' };
    window.history.replaceState({}, '', '/projects');
    render(<App />);

    expect(screen.queryByRole('button', { name: /Run chat/ })).toBeNull();
  });

  it('gets the run sign-in silently when a run opens without one', async () => {
    window.history.replaceState({}, '', '/projects/p1/runs/r1');
    // A promise that never settles keeps the silent sign-in in progress, so
    // the test can check what the page shows while it waits.
    mocks.ensureSession.mockImplementation(() => new Promise(() => {}));
    render(<App />);

    expect(await screen.findByText('Opening this run…')).toBeTruthy();
    expect(mocks.ensureSession).toHaveBeenCalledWith({ projectId: 'p1', runId: 'r1' }, undefined);
    // No sign-in button while the silent attempt may still succeed.
    expect(screen.queryByRole('button', { name: 'Sign in for this project and run' })).toBeNull();
    expect(screen.getByRole('heading', { level: 1, name: 'Orchestration' })).toBeTruthy();
  });

  it('shows the run sign-in button only after the silent attempt fails', async () => {
    // The beforeEach default makes the silent attempt resolve to false (failed).
    window.history.replaceState({}, '', '/projects/p1/runs/r1');
    render(<App />);

    expect(await screen.findByRole('button', { name: 'Sign in for this project and run' })).toBeTruthy();
    // One attempt per scope only: the page must not loop on silent sign-in.
    expect(mocks.ensureSession).toHaveBeenCalledTimes(2);
    expect(mocks.ensureSession).toHaveBeenNthCalledWith(1, { projectId: 'p1', runId: 'r1' }, undefined);
    expect(mocks.ensureSession).toHaveBeenNthCalledWith(2, null, false);
    // The message must not use internal terms such as Broker or grant.
    expect(screen.queryByText(/Broker|grant/i)).toBeNull();
  });

  it('shows why the manual run sign-in failed', async () => {
    window.history.replaceState({}, '', '/projects/p1/runs/r1');
    mocks.authError = 'Sign-in failed: access_denied.';
    render(<App />);

    const button = await screen.findByRole('button', { name: 'Sign in for this project and run' });
    // An error from an earlier, unrelated sign-in is not shown before this panel tries.
    expect(screen.queryByText('Sign-in failed: access_denied.')).toBeNull();
    fireEvent.click(button);
    expect(mocks.authorize).toHaveBeenCalledWith({ projectId: 'p1', runId: 'r1' });
    expect(await screen.findByText('Sign-in failed: access_denied.')).toBeTruthy();
  });

  it('shows the 0.x account summary on Account settings', async () => {
    window.history.replaceState({}, '', '/settings');
    render(<App />);

    expect(await screen.findByText('Manage your sign-in and repository access.')).toBeTruthy();
    expect(screen.getByRole('heading', { name: 'Authentication' })).toBeTruthy();
    expect(screen.getByText('Signed in as')).toBeTruthy();
    expect(screen.getByRole('button', { name: 'Sign out' })).toBeTruthy();
  });

  it('shows the run tree and run panel with no alerts on the main path', async () => {
    mocks.binding = { projectId: 'p1', runId: 'r1' };
    configureRunSnapshots('p1', 'r1');
    window.history.replaceState({}, '', '/projects/p1/runs/r1?view=chat');
    render(<App />);

    expect(await screen.findByRole('heading', { level: 1, name: 'Orchestration' })).toBeTruthy();
    await screen.findByRole('complementary', { name: 'Run tree' });
    await screen.findByRole('tab', { name: 'Chat' });
    // Visit each run tab that exists. Some tabs may be hidden for this fixture, so skip missing ones.
    for (const view of ['Chat', 'Activity', 'Run settings', 'Usage']) {
      const tab = screen.queryByRole('tab', { name: view });
      if (!tab) continue;
      fireEvent.click(tab);
      await waitFor(() => expect(tab.getAttribute('aria-selected')).toBe('true'));
    }
    await waitFor(() => expect(mocks.getRunUsage).toHaveBeenCalled());
    // The happy path shows no alerts and no "different run" binding warning.
    expect(screen.queryAllByRole('alert')).toHaveLength(0);
    expect(screen.queryByText(/different run/)).toBeNull();
  });

  it('shows pending AgentHost startup in chat and the root session details', async () => {
    mocks.binding = { projectId: 'p1', runId: 'r1' };
    configureRunSnapshots('p1', 'r1');
    window.sessionStorage.setItem(PENDING_RUN_STORAGE_KEY, JSON.stringify({
      projectId: 'p1', runId: 'r1', createdAt: new Date().toISOString(),
    }));
    window.sessionStorage.setItem(PENDING_CHAT_STORAGE_KEY, JSON.stringify([
      { projectId: 'p1', runId: 'r1', rootSessionId: 's1' },
    ]));
    mocks.getSessionStatus.mockResolvedValue({
      ...sessionStatusSnapshot('p1', 'r1'),
      runtimeStartup: { state: 'pending', step: 'activation', failureCode: null },
    });
    window.history.replaceState({}, '', '/projects/p1/runs/r1?view=chat');
    render(<App />);

    expect(await screen.findByText('Starting the agent runtime. This status refreshes automatically.')).toBeTruthy();
    expect(window.sessionStorage.getItem(PENDING_RUN_STORAGE_KEY)).not.toBeNull();
    expect(window.sessionStorage.getItem(PENDING_CHAT_STORAGE_KEY)).not.toBeNull();
    fireEvent.click(screen.getByRole('tab', { name: 'Activity' }));
    const activityHeading = await screen.findByRole('heading', { name: 'Run activity' });
    const activity = activityHeading.closest('section');
    expect(activity?.textContent).toContain('No run activity is available yet.');
    expect(activity?.textContent).not.toMatch(/AgentHost|activation|fence|ordinal/i);
  });

  it('clears pending startup recovery when the current runtime becomes ready', async () => {
    mocks.binding = { projectId: 'p1', runId: 'r1' };
    configureRunSnapshots('p1', 'r1');
    mocks.getSessionStatus.mockResolvedValue({
      ...sessionStatusSnapshot('p1', 'r1'),
      runtimeStartup: { state: 'ready', step: 'ready', failureCode: null },
    });
    window.sessionStorage.setItem(PENDING_RUN_STORAGE_KEY, JSON.stringify({
      projectId: 'p1', runId: 'r1', createdAt: new Date().toISOString(),
    }));
    window.sessionStorage.setItem(PENDING_CHAT_STORAGE_KEY, JSON.stringify([
      { projectId: 'p1', runId: 'r1', rootSessionId: 's1' },
    ]));
    window.history.replaceState({}, '', '/projects/p1/runs/r1?view=chat');
    render(<App />);

    await waitFor(() => {
      expect(window.sessionStorage.getItem(PENDING_RUN_STORAGE_KEY)).toBeNull();
      expect(window.sessionStorage.getItem(PENDING_CHAT_STORAGE_KEY)).toBeNull();
    });
  });

  it('shows plain activity without internal journal details', async () => {
    mocks.binding = { projectId: 'p1', runId: 'r1' };
    configureRunSnapshots('p1', 'r1');
    mocks.replayEvents.mockResolvedValue({
      events: [{
        schemaVersion: 1,
        eventVersion: 1,
        eventId: 'message-event',
        identity: { projectId: 'p1', runId: 'r1', sessionId: 'agent-a' },
        position: 1,
        occurredAt: '2026-01-01T00:00:00Z',
        kind: 'addressedMessage',
        payload: {
          kind: 'addressedMessage',
          messageId: 'message-1',
          sender: { projectId: 'p1', runId: 'r1', sessionId: 'agent-a' },
          recipient: { projectId: 'p1', runId: 'r1', sessionId: 'agent-b' },
          threadSequence: 3,
          purpose: 'handoff',
        },
        objectReferences: [],
      }, {
        schemaVersion: 1,
        eventVersion: 1,
        eventId: 'action-event',
        identity: { projectId: 'p1', runId: 'r1', sessionId: 'agent-a' },
        position: 2,
        occurredAt: '2026-01-01T00:01:00Z',
        kind: 'toolCall',
        payload: { kind: 'toolCall', state: 'failed' },
        objectReferences: [],
      }],
      hasMore: false,
      nextCursor: null,
    });
    window.history.replaceState({}, '', '/projects/p1/runs/r1?view=activity');
    render(<App />);

    const activityHeading = await screen.findByRole('heading', { name: 'Run activity' });
    const activity = activityHeading.closest('section');
    const items = within(activity!).getAllByRole('listitem');
    expect(items[0].textContent).toContain('A message was recorded.');
    expect(items[1].textContent).toContain('An action needs attention.');
    expect(screen.queryByText(/message-1|agent-a|agent-b|thread 3|handoff/i)).toBeNull();
  });

  it('loads persisted conversation text from the run-bound API in Chat', async () => {
    mocks.binding = { projectId: 'p1', runId: 'r1' };
    configureRunSnapshots('p1', 'r1');
    mocks.replayEvents.mockResolvedValue({
      events: [{
        schemaVersion: 1,
        eventVersion: 1,
        eventId: 'turn-1',
        identity: { projectId: 'p1', runId: 'r1', sessionId: 's1' },
        position: 1,
        occurredAt: '2026-01-01T00:00:00Z',
        kind: 'turn',
        payload: { kind: 'turn', role: 'assistant', content: { reference: 'opaque' } },
        objectReferences: [],
      }],
      hasMore: false,
      nextCursor: null,
    });
    mocks.readSessionTurnContent.mockResolvedValue({
      eventId: 'turn-1',
      identity: { projectId: 'p1', runId: 'r1', sessionId: 's1' },
      text: 'The assistant response from the run.',
    });
    window.history.replaceState({}, '', '/projects/p1/runs/r1?view=chat');
    render(<App />);

    expect(await screen.findByText('The assistant response from the run.')).toBeTruthy();
    expect(mocks.readSessionTurnContent).toHaveBeenCalledWith(
      'broker-token', 'p1', 'r1', 's1', 'turn-1', 'tenant-1',
    );
    expect(screen.queryByText(/content is stored separately/i)).toBeNull();
  });

  it('sends user chat to the coordinator with only one active session', async () => {
    mocks.binding = { projectId: 'p1', runId: 'r1' };
    configureRunSnapshots('p1', 'r1');
    mocks.sendProjectRunMessage.mockResolvedValue({
      ownerMessageId: 'm1',
      messageId: 'events-m1',
      threadId: 'thread-1',
      threadSequence: 1,
      projectId: 'p1',
      runId: 'r1',
      rootSessionId: 's1',
      recipientSessionId: 's1',
      status: 'accepted',
      sender: { issuer: 'https://issuer.test', subject: 'user-1' },
    });
    window.history.replaceState({}, '', '/projects/p1/runs/r1?view=chat');
    render(<App />);

    await screen.findByText('Message the coordinator');
    // A single coordinator session is enough; no session acts as a sender.
    expect(screen.queryByLabelText(/^From/)).toBeNull();
    expect(screen.queryByLabelText(/^To/)).toBeNull();
    fireEvent.change(screen.getByRole('textbox', { name: 'Message' }), { target: { value: 'Status?' } });
    fireEvent.click(screen.getByRole('button', { name: 'Send' }));

    await waitFor(() => expect(mocks.sendProjectRunMessage).toHaveBeenCalled());
    const [, projectId, runId, request] = mocks.sendProjectRunMessage.mock.calls[0];
    expect([projectId, runId, request]).toEqual(['p1', 'r1', { text: 'Status?' }]);
  });

  it('sends chat to an explicitly selected active run session', async () => {
    mocks.binding = { projectId: 'p1', runId: 'r1' };
    configureRunSnapshots('p1', 'r1');
    const tree = sessionTreeSnapshot('p1', 'r1');
    mocks.getSessionTree.mockResolvedValue({
      ...tree,
      nodes: [...tree.nodes, {
        ...tree.nodes[0],
        identity: { projectId: 'p1', runId: 'r1', sessionId: 's2' },
        kind: 'childWork' as const,
        parentSessionId: 's1',
      }],
    });
    mocks.sendProjectRunMessage.mockResolvedValue({
      ownerMessageId: 'm2',
      messageId: 'events-m2',
      threadId: 'thread-2',
      threadSequence: 1,
      projectId: 'p1',
      runId: 'r1',
      rootSessionId: 's1',
      recipientSessionId: 's2',
      status: 'accepted',
      sender: { issuer: 'https://issuer.test', subject: 'user-1' },
    });
    window.history.replaceState({}, '', '/projects/p1/runs/r1?view=chat');
    render(<App />);

    fireEvent.click(await screen.findByRole('button', { name: /Agent/ }));
    await screen.findByText('Message the agent');
    fireEvent.change(screen.getByRole('textbox', { name: 'Message' }), { target: { value: 'Status?' } });
    fireEvent.click(screen.getByRole('button', { name: 'Send' }));

    await waitFor(() => expect(mocks.sendProjectRunMessage).toHaveBeenCalled());
    expect(mocks.sendProjectRunMessage.mock.calls[0].slice(1, 4))
      .toEqual(['p1', 'r1', { text: 'Status?', targetSessionId: 's2' }]);
  });

  it('lists project runs in Orchestrations and opens one on Chat', async () => {
    mocks.binding = { projectId: 'p1', runId: 'r1' };
    configureRunSnapshots('p1', 'r1');
    mocks.listProjectRuns.mockImplementation(async (_token: string, projectId: string, options: { states?: string[] }) => ({
      projectId,
      nextCursor: null,
      items: options.states?.includes('open')
        ? [{
          runId: 'r1', rootSessionId: null, title: 'Fix the build', goal: null, workflowId: null,
          state: 'active', needsInputCount: 0, createdAt: '2026-01-01T00:00:00Z',
          updatedAt: '2026-01-01T00:00:00Z', completedAt: null,
          startedBy: { issuer: 'https://issuer.test', subject: 'user' },
        }]
        : [],
    }));
    window.history.replaceState({}, '', '/projects/p1/orchestrations');
    render(<App />);

    fireEvent.click(await screen.findByRole('link', { name: 'Open run Fix the build' }));

    const chatTab = await screen.findByRole('tab', { name: 'Chat' });
    await waitFor(() => expect(chatTab.getAttribute('aria-selected')).toBe('true'));
    expect(window.location.pathname).toBe('/projects/p1/runs/r1');
  });

  it('opens the Chat tab from the view query and preserves other query parameters', async () => {
    mocks.binding = { projectId: 'p1', runId: 'r1' };
    configureRunSnapshots('p1', 'r1');
    window.history.replaceState({}, '', '/projects/p1/runs/r1?view=chat&source=notification');
    render(<App />);

    const chatTab = await screen.findByRole('tab', { name: 'Chat' });
    await waitFor(() => expect(chatTab.getAttribute('aria-selected')).toBe('true'));
    expect(new URLSearchParams(window.location.search).get('source')).toBe('notification');
  });

  it('updates the run view query when tabs change without dropping other query parameters', async () => {
    mocks.binding = { projectId: 'p1', runId: 'r1' };
    configureRunSnapshots('p1', 'r1');
    window.history.replaceState({}, '', '/projects/p1/runs/r1?view=chat&source=notification');
    render(<App />);

    await screen.findByRole('tab', { name: 'Chat' });
    fireEvent.click(screen.getByRole('tab', { name: 'Activity' }));

    await waitFor(() => {
      const params = new URLSearchParams(window.location.search);
      expect(params.get('view')).toBe('activity');
      expect(params.get('source')).toBe('notification');
    });
    expect(screen.getByRole('tab', { name: 'Activity' }).getAttribute('aria-selected')).toBe('true');
  });

  it('pins a selected Repo App repository only for the exact accepted run and tenant', async () => {
    mocks.binding = { projectId: 'p1', runId: 'r1' };
    configureRunSnapshots('p1', 'r1');
    const selection = selectionSnapshot('p1', 'r1');
    selection.projectConfiguration.sourceControl = {
      authMode: 'githubApp',
      identityConnectionId: 'identity-app-1',
      repository: { owner: 'octo', name: 'agentweaver' },
    };
    mocks.getRunSelection.mockResolvedValue(selection);
    mocks.getRepoAppStatus.mockResolvedValue({
      state: 'connected',
      localReadiness: 'access_token_available',
      githubLogin: 'octo',
      connectionId: 'identity-app-1',
      connectionRevision: 3,
      accessTokenExpiresAt: '2026-10-08T18:00:00Z',
      updatedAt: '2026-10-08T17:00:00Z',
    });
    mocks.getRepoAppRepositories.mockResolvedValue({
      connectionId: 'identity-app-1',
      connectionRevision: 3,
      githubLogin: 'octo',
      repositories: [{
        installationId: 101,
        repositoryId: 202,
        fullName: 'octo/agentweaver',
        ownerLogin: 'octo',
        isPrivate: true,
        defaultBranch: 'main',
      }],
    });
    mocks.createRepoAppSelection.mockResolvedValue({
      code: 'opaque-selection-code',
      connectionId: 'identity-app-1',
      connectionRevision: 3,
      installationId: 101,
      repositoryId: 202,
      repositoryFullName: 'octo/agentweaver',
    });
    mocks.pinSourceControlRepository.mockResolvedValue({
      pinId: 'pin-1',
      repository: 'octo/agentweaver',
      providerId: 'github',
      resourceId: 'resource-1',
      resourceGeneration: 1,
      providerRepositoryId: 123,
      defaultBranch: 'main',
      isPrivate: true,
      pinnedAt: '2026-10-08T00:00:00Z',
    });
    const popup = {
      name: '',
      closed: false,
      close: vi.fn(),
      location: { replace: vi.fn() },
    } as unknown as Window;
    const openPopup = vi.spyOn(window, 'open').mockReturnValue(popup);
    mocks.beginRepoAppInstallationSetup.mockResolvedValue(undefined);
    window.history.replaceState({}, '', '/projects/p1/runs/r1?view=changes');
    render(<App />);

    await screen.findByRole('heading', { name: 'GitHub App repository access' });
    expect(screen.getByText(/This run uses the GitHub App connection/).textContent)
      .toContain('identity-app-1');
    await screen.findByText('octo', { selector: 'strong' });
    fireEvent.click(screen.getByRole('button', { name: 'Install GitHub App for this run' }));
    await waitFor(() => expect(mocks.beginRepoAppInstallationSetup).toHaveBeenCalledWith(popup, undefined));
    await act(async () => {
      window.dispatchEvent(new MessageEvent('message', {
        origin: window.location.origin,
        source: popup,
        data: { type: 'agentweaver.repo-app.connected' },
      }));
    });
    await screen.findByRole('combobox', { name: 'Repository' });
    expect(mocks.getRepoAppStatus).toHaveBeenCalledTimes(2);
    expect(mocks.getRepoAppRepositories).toHaveBeenCalledOnce();
    expect(screen.queryByText('GitHub App installation completed.')).toBeNull();
    fireEvent.click(screen.getByRole('button', { name: 'Pin repository to this run' }));

    await screen.findByText('Pinned repository: octo/agentweaver · main');
    expect(mocks.createRepoAppSelection).toHaveBeenCalledWith(101, 202);
    expect(mocks.getRepoAppStatus).toHaveBeenCalledWith();
    expect(mocks.getRepoAppRepositories).toHaveBeenCalledWith();
    expect(mocks.pinSourceControlRepository).toHaveBeenCalledWith(
      'broker-token',
      'p1',
      'r1',
      's1',
      'tenant-1',
      'opaque-selection-code',
    );
    openPopup.mockRestore();
  });

  it('reloads repository choices after the selected repository becomes unavailable', async () => {
    const { RepoAppBrokerError } = await import('./repoApp');
    mocks.binding = { projectId: 'p1', runId: 'r1' };
    configureRunSnapshots('p1', 'r1');
    const selection = selectionSnapshot('p1', 'r1');
    selection.projectConfiguration.sourceControl = {
      authMode: 'githubApp',
      identityConnectionId: 'identity-app-1',
    };
    mocks.getRunSelection.mockResolvedValue(selection);
    mocks.getRepoAppStatus.mockResolvedValue({
      state: 'connected',
      localReadiness: 'access_token_available',
      githubLogin: 'octo',
      connectionId: 'identity-app-1',
      connectionRevision: 3,
      accessTokenExpiresAt: '2026-10-08T18:00:00Z',
      updatedAt: '2026-10-08T17:00:00Z',
    });
    const staleRepository = {
      installationId: 101,
      repositoryId: 202,
      fullName: 'octo/stale',
      ownerLogin: 'octo',
      isPrivate: true,
      defaultBranch: 'main',
    };
    const availableRepository = {
      ...staleRepository,
      repositoryId: 303,
      fullName: 'octo/available',
    };
    const listing = {
      connectionId: 'identity-app-1',
      connectionRevision: 3,
      githubLogin: 'octo',
    };
    mocks.getRepoAppRepositories
      .mockResolvedValueOnce({ ...listing, repositories: [staleRepository] })
      .mockResolvedValueOnce({ ...listing, repositories: [availableRepository] });
    mocks.createRepoAppSelection
      .mockRejectedValueOnce(new RepoAppBrokerError(404, 'repository_unavailable', 'not found'))
      .mockResolvedValueOnce({ ...listing, code: 'new-selection-code' });
    mocks.pinSourceControlRepository.mockResolvedValue({
      pinId: 'pin-1',
      repository: 'octo/available',
      providerId: 'github',
      resourceId: 'resource-1',
      resourceGeneration: 1,
      providerRepositoryId: 303,
      defaultBranch: 'main',
      isPrivate: true,
      pinnedAt: '2026-10-08T00:00:00Z',
    });
    window.history.replaceState({}, '', '/projects/p1/runs/r1?view=changes');
    render(<App />);

    await screen.findByRole('button', { name: 'Load repositories' });
    fireEvent.click(screen.getByRole('button', { name: 'Load repositories' }));
    await screen.findByRole('option', { name: 'octo/stale · private' });
    fireEvent.click(screen.getByRole('button', { name: 'Pin repository to this run' }));
    expect(await screen.findByText(
      'Repository access is unavailable. Reload the repository list and select a repository, or check GitHub access before retrying.',
    )).toBeTruthy();
    expect(mocks.createRepoAppSelection).toHaveBeenLastCalledWith(101, 202);
    expect(mocks.pinSourceControlRepository).not.toHaveBeenCalled();

    fireEvent.click(screen.getByRole('button', { name: 'Load repositories' }));
    await screen.findByRole('option', { name: 'octo/available · private' });
    fireEvent.click(screen.getByRole('button', { name: 'Pin repository to this run' }));
    await screen.findByText('Pinned repository: octo/available · main');
    expect(mocks.createRepoAppSelection).toHaveBeenLastCalledWith(101, 303);
    expect(mocks.pinSourceControlRepository).toHaveBeenCalledWith(
      'broker-token', 'p1', 'r1', 's1', 'tenant-1', 'new-selection-code',
    );
  });

  it.each(['unavailable', 'different tenant'])(
    'uses the confirmed tenant selector when run usage is %s',
    async (usageState) => {
    mocks.binding = { projectId: 'p1', runId: 'r1' };
    configureRunSnapshots('p1', 'r1');
    const selection = selectionSnapshot('p1', 'r1');
    selection.projectConfiguration.sourceControl = {
      authMode: 'githubApp',
      identityConnectionId: 'identity-app-1',
    };
    mocks.getRunSelection.mockResolvedValue(selection);
    if (usageState === 'unavailable')
      mocks.getRunUsage.mockRejectedValue(new Error('usage unavailable'));
    else
      mocks.getRunUsage.mockResolvedValue({ ...usageSnapshot('p1', 'r1'), tenantId: 'tenant-2' });
    mocks.getRepoAppStatus.mockResolvedValue({
      state: 'connected',
      localReadiness: 'access_token_available',
      githubLogin: 'octo',
      connectionId: 'identity-app-1',
      connectionRevision: 3,
      accessTokenExpiresAt: '2026-10-08T18:00:00Z',
      updatedAt: '2026-10-08T17:00:00Z',
    });
    mocks.getRepoAppRepositories.mockResolvedValue({
      connectionId: 'identity-app-1',
      connectionRevision: 3,
      githubLogin: 'octo',
      repositories: [{
        installationId: 101,
        repositoryId: 202,
        fullName: 'octo/agentweaver',
        ownerLogin: 'octo',
        isPrivate: true,
        defaultBranch: 'main',
      }],
    });
    mocks.createRepoAppSelection.mockResolvedValue({
      code: 'opaque-selection-code',
      connectionId: 'identity-app-1',
      connectionRevision: 3,
      installationId: 101,
      repositoryId: 202,
      repositoryFullName: 'octo/agentweaver',
    });
    mocks.pinSourceControlRepository.mockResolvedValue({
      pinId: 'pin-1',
      repository: 'octo/agentweaver',
      providerId: 'github',
      resourceId: 'resource-1',
      resourceGeneration: 1,
      providerRepositoryId: 123,
      defaultBranch: 'main',
      isPrivate: true,
      pinnedAt: '2026-10-08T00:00:00Z',
    });
    window.history.replaceState({}, '', '/projects/p1/runs/r1?view=changes');
    render(<App />);

    await screen.findByRole('button', { name: 'Install GitHub App for this run' });
    expect(screen.queryByText(/tenant selector is unavailable/i)).toBeNull();
    fireEvent.click(screen.getByRole('button', { name: 'Load repositories' }));
    await screen.findByRole('combobox', { name: 'Repository' });
    fireEvent.click(screen.getByRole('button', { name: 'Pin repository to this run' }));

    await screen.findByText('Pinned repository: octo/agentweaver · main');
    expect(mocks.pinSourceControlRepository).toHaveBeenCalledWith(
      'broker-token',
      'p1',
      'r1',
      's1',
      'tenant-1',
      'opaque-selection-code',
    );
  });

  it('lists produced files on the Changes tab and shows the patch of one file set', async () => {
    mocks.binding = { projectId: 'p1', runId: 'r1' };
    configureRunSnapshots('p1', 'r1');
    const capture = {
      captureId: 'cap-1', eventId: 'e1', eventPosition: 4, capturedAt: '2026-10-08T00:00:00Z',
      workspaceId: 'w1', branchName: 'agent/feature', baseSha: 'abcdef1234567', outputTreeSha: 't1',
      manifestSha256: 'm', manifestByteLength: 10, patchSha256: 'p', patchByteLength: 2048, packageByteLength: 4096,
    };
    mocks.listRunOutputCaptures.mockResolvedValue({ captures: [capture], nextBeforeCapturedAt: null, nextBeforeCaptureId: null });
    mocks.readRunOutputCaptureDiff.mockResolvedValue({ capture, patch: '+added line' });
    window.history.replaceState({}, '', '/projects/p1/runs/r1?view=changes');
    render(<App />);

    expect(await screen.findByText('agent/feature')).toBeTruthy();
    expect(mocks.listRunOutputCaptures).toHaveBeenCalledWith('broker-token', 'p1', 'r1', 's1', { limit: 20 }, 'tenant-1');
    fireEvent.click(screen.getByRole('button', { name: 'Show changes' }));
    expect(await screen.findByLabelText('Changes on agent/feature')).toHaveProperty('textContent', expect.stringContaining('added line'));
    expect(mocks.readRunOutputCaptureDiff).toHaveBeenCalledWith('broker-token', 'p1', 'r1', 's1', 'cap-1', 'tenant-1');
  });

  it('explains when produced files are hidden for this run', async () => {
    mocks.binding = { projectId: 'p1', runId: 'r1' };
    configureRunSnapshots('p1', 'r1');
    mocks.listRunOutputCaptures.mockRejectedValue(new GatewayError(404, { code: 'source_control_output_capture_unavailable' }, 'Not found'));
    window.history.replaceState({}, '', '/projects/p1/runs/r1?view=changes');
    render(<App />);

    expect(await screen.findByText('No files are available while this run is working.')).toBeTruthy();
  });
  it('does not claim the Repo App is disconnected when its status owner is unavailable', async () => {
    mocks.binding = { projectId: 'p1', runId: 'r1' };
    configureRunSnapshots('p1', 'r1');
    const selection = selectionSnapshot('p1', 'r1');
    selection.projectConfiguration.sourceControl = {
      authMode: 'githubApp',
      identityConnectionId: 'identity-app-1',
    };
    mocks.getRunSelection.mockResolvedValue(selection);
    mocks.getRepoAppStatus.mockRejectedValue(new Error('Identity Broker owner unavailable'));
    window.history.replaceState({}, '', '/projects/p1/runs/r1?view=changes');
    render(<App />);

    expect(await screen.findByText(
      'GitHub connection status is unavailable. Try again.',
    )).toBeTruthy();
    expect(screen.queryByText('No GitHub App user connection is available for this identity.')).toBeNull();
    expect(screen.queryByRole(
      'link',
      { name: 'Connect GitHub Repo App and configure this project' },
    )).toBeNull();
  });

  it('uses plain language when the project and account use different GitHub App connections', async () => {
    mocks.binding = { projectId: 'p1', runId: 'r1' };
    configureRunSnapshots('p1', 'r1');
    const selection = selectionSnapshot('p1', 'r1');
    selection.projectConfiguration.sourceControl = {
      authMode: 'githubApp',
      identityConnectionId: 'project-app-1',
    };
    mocks.getRunSelection.mockResolvedValue(selection);
    mocks.getRepoAppStatus.mockResolvedValue({
      state: 'connected',
      localReadiness: 'access_token_available',
      githubLogin: 'octo',
      connectionId: 'account-app-2',
      connectionRevision: 3,
      accessTokenExpiresAt: '2026-10-08T18:00:00Z',
      updatedAt: '2026-10-08T17:00:00Z',
    });
    window.history.replaceState({}, '', '/projects/p1/runs/r1?view=changes');
    render(<App />);

    expect(await screen.findByText(/Your project uses a different GitHub App connection/)).toBeTruthy();
    expect(screen.getByRole('link', { name: 'project settings' })).toBeTruthy();
    expect(screen.queryByRole('button', { name: 'Load repositories' })).toBeNull();
    expect(screen.queryByRole('button', { name: 'Pin repository to this run' })).toBeNull();
    expect(screen.queryByText(/sourceControl\.identityConnectionId/)).toBeNull();
  });

  it('shows an operator action when the Repo App provider is not configured', async () => {
    const { RepoAppBrokerError } = await import('./repoApp');
    mocks.binding = { projectId: 'p1', runId: 'r1' };
    configureRunSnapshots('p1', 'r1');
    const selection = selectionSnapshot('p1', 'r1');
    selection.projectConfiguration.sourceControl = {
      authMode: 'githubApp',
      identityConnectionId: 'identity-app-1',
    };
    mocks.getRunSelection.mockResolvedValue(selection);
    mocks.getRepoAppStatus.mockRejectedValue(new RepoAppBrokerError(
      503,
      'github_repo_app_not_configured',
      'GitHub Repo App is not configured. Ask an operator to configure the GitHub App provider.',
    ));
    window.history.replaceState({}, '', '/projects/p1/runs/r1?view=changes');
    render(<App />);

    expect(await screen.findByText(
      'GitHub access is not set up. Ask your administrator to configure it.',
    )).toBeTruthy();
    expect(screen.queryByText(/Identity Broker|sourceControl\.authMode/)).toBeNull();
  });

  it('defaults invalid run view queries to Chat while preserving other query parameters', async () => {
    mocks.binding = { projectId: 'p1', runId: 'r1' };
    configureRunSnapshots('p1', 'r1');
    window.history.replaceState({}, '', '/projects/p1/runs/r1?view=unsupported&source=notification');
    render(<App />);

    await screen.findByRole('tab', { name: 'Chat' });
    await waitFor(() => {
      const params = new URLSearchParams(window.location.search);
      expect(params.get('view')).toBe('chat');
      expect(params.get('source')).toBe('notification');
    });
    expect(screen.getByRole('tab', { name: 'Chat' }).getAttribute('aria-selected')).toBe('true');
  });

  it('hides the previous project and ignores a stale project response after navigation', async () => {
    const oldProjectLoad = deferred<ReturnType<typeof projectSummary>>();
    const currentProjectLoad = deferred<ReturnType<typeof projectSummary>>();
    mocks.getProject.mockImplementation((_token: string, projectId: string) => {
      if (projectId === 'p1') return Promise.resolve(projectSummary('p1', 'Project One'));
      if (projectId === 'p2') return oldProjectLoad.promise;
      return currentProjectLoad.promise;
    });

    render(<App />);
    act(() => {
      window.history.pushState({}, '', '/projects/p1');
      window.dispatchEvent(new PopStateEvent('popstate'));
    });
    await screen.findByText('Project One');

    act(() => {
      window.history.pushState({}, '', '/projects/p2');
      window.dispatchEvent(new PopStateEvent('popstate'));
    });
    await waitFor(() => expect(mocks.getProject).toHaveBeenCalledWith('broker-token', 'p2', 'tenant-1'));
    expect(screen.queryByText('Project One')).toBeNull();

    act(() => {
      window.history.pushState({}, '', '/projects/p3');
      window.dispatchEvent(new PopStateEvent('popstate'));
    });
    await waitFor(() => expect(mocks.getProject).toHaveBeenCalledWith('broker-token', 'p3', 'tenant-1'));
    await act(async () => {
      oldProjectLoad.resolve(projectSummary('p2', 'Project Two'));
      await oldProjectLoad.promise;
    });
    expect(screen.queryByText('Project Two')).toBeNull();
    expect(screen.getByRole('status', { name: 'Loading dashboard data' })).toBeTruthy();

    await act(async () => {
      currentProjectLoad.resolve(projectSummary('p3', 'Project Three'));
      await currentProjectLoad.promise;
    });
    await screen.findByText('Project Three');
  });

  it('shows the 0.x settings rail with section icons and a Risk badge on Danger zone', async () => {
    mocks.getProjectConfiguration.mockResolvedValue(projectConfiguration('p1', 2));
    window.history.replaceState({}, '', '/projects/p1/settings?section=advanced');
    render(<App />);

    const rail = await screen.findByRole('navigation', { name: 'Settings sections' });
    const links = within(rail).getAllByRole('link');
    expect(links.length).toBeGreaterThan(0);
    for (const link of links) {
      expect(link.querySelector('.v1-settings-rail__icon svg')).not.toBeNull();
    }
    // The section from the URL is marked as the current page.
    expect(within(rail).getByRole('link', { name: 'Advanced' }).getAttribute('aria-current')).toBe('page');
    const danger = within(rail).getByRole('link', { name: /Danger zone/ });
    expect(within(danger).getByText('Risk')).toBeTruthy();
  });

  it('loads owner configuration choices and shows saved model references as unverified', async () => {
    const current = projectConfiguration('p1', 1);
    mocks.getProjectConfiguration.mockResolvedValue({
      ...current,
      configuration: { ...current.configuration, modelSelection: { reference: 'owner-model' } },
    });
    window.history.replaceState({}, '', '/projects/p1/settings?section=models');
    render(<App />);

    // The owner has no model-binding list, so saved references are shown as unverified, not as choices.
    expect(await screen.findByText(/no runtime model-binding list configured/)).toBeTruthy();
    expect(screen.getByText('owner-model (platformDefault, projectSaved)')).toBeTruthy();
    const modelInput = screen.getByLabelText('Default model reference') as HTMLInputElement;
    expect(modelInput.tagName).toBe('INPUT');
    expect(modelInput.value).toBe('owner-model');
    await waitFor(() => expect(mocks.getProjectConfigurationChoices).toHaveBeenCalledWith(
      'broker-token', 'p1', 'tenant-1',
    ));
    expect(mocks.getHostedModelReasoningCatalog).not.toHaveBeenCalled();
  });

  it('does not show or save an old project configuration after navigation', async () => {
    const oldProjectLoad = deferred<ReturnType<typeof projectConfiguration>>();
    mocks.getProjectConfiguration.mockImplementation((_token: string, projectId: string) =>
      projectId === 'p1' ? oldProjectLoad.promise : Promise.resolve(projectConfiguration('p2', 2)));
    mocks.updateProjectConfiguration.mockImplementation(async (
      _token: string,
      projectId: string,
      revision: number,
      configuration: ReturnType<typeof projectConfiguration>['configuration'],
    ) => ({
      ...projectConfiguration(projectId, revision + 1),
      configuration,
    }));

    // The JSON editor is in the Advanced section.
    window.history.replaceState({}, '', '/projects/p1/settings?section=advanced');
    render(<App />);
    await waitFor(() => expect(mocks.getProjectConfiguration).toHaveBeenCalledWith('broker-token', 'p1', 'tenant-1'));

    act(() => {
      window.history.pushState({}, '', '/projects/p2/settings?section=advanced');
      window.dispatchEvent(new PopStateEvent('popstate'));
    });

    await screen.findByText('Revision 2');
    const editor = screen.getByLabelText('Configuration JSON') as HTMLTextAreaElement;
    expect(editor.value).toContain('"projectMarker": "p2"');

    await act(async () => {
      oldProjectLoad.resolve(projectConfiguration('p1', 1));
      await oldProjectLoad.promise;
    });

    expect((screen.getByLabelText('Configuration JSON') as HTMLTextAreaElement).value)
      .toContain('"projectMarker": "p2"');
    const shown = screen.getByLabelText('Configuration JSON') as HTMLTextAreaElement;
    // Re-entering the same JSON without spaces makes the form dirty without changing the configuration.
    fireEvent.change(shown, { target: { value: JSON.stringify(JSON.parse(shown.value)) } });
    fireEvent.click(screen.getByRole('button', { name: 'Save changes' }));
    await waitFor(() => expect(mocks.updateProjectConfiguration).toHaveBeenCalledOnce());
    expect(mocks.updateProjectConfiguration).toHaveBeenCalledWith(
      'broker-token',
      'p2',
      2,
      expect.objectContaining({ projectMarker: 'p2' }),
      'tenant-1',
    );
  });

  it('ignores a configuration save response after the project scope changes', async () => {
    const oldSave = deferred<ReturnType<typeof projectConfiguration>>();
    mocks.getProjectConfiguration.mockImplementation(async (_token: string, projectId: string) =>
      projectConfiguration(projectId, projectId === 'p1' ? 1 : 2));
    mocks.updateProjectConfiguration.mockReturnValueOnce(oldSave.promise);

    window.history.replaceState({}, '', '/projects/p1/settings?section=advanced');
    render(<App />);
    const editor = await screen.findByLabelText('Configuration JSON') as HTMLTextAreaElement;
    fireEvent.change(editor, { target: { value: JSON.stringify({ ...JSON.parse(editor.value), projectMarker: 'p1-edited' }) } });
    fireEvent.click(screen.getByRole('button', { name: 'Save changes' }));
    await waitFor(() => expect(mocks.updateProjectConfiguration).toHaveBeenCalledOnce());

    act(() => {
      window.history.pushState({}, '', '/projects/p2/settings?section=advanced');
      window.dispatchEvent(new PopStateEvent('popstate'));
    });
    await screen.findByText('Revision 2');

    await act(async () => {
      oldSave.resolve(projectConfiguration('p1', 3));
      await oldSave.promise;
    });

    expect((screen.getByLabelText('Configuration JSON') as HTMLTextAreaElement).value)
      .toContain('"projectMarker": "p2"');
    expect(screen.queryByText(/Configuration revision 3 saved/)).toBeNull();
  });

  it.each([
    ['archived', 'Archived projects cannot be reconfigured.'],
    ['revision conflict', 'The project configuration revision has changed.'],
  ])('shows an accurate %s save error and warns before discarding the Agents draft', async (_name, message) => {
    mocks.getProjectConfiguration.mockResolvedValue(agentProjectConfiguration('p1', 4));
    mocks.updateProjectConfiguration.mockRejectedValueOnce(
      new GatewayError(409, { code: 'revision_conflict' }, message),
    );
    window.history.replaceState({}, '', '/projects/p1/team');
    render(<App />);
    fireEvent.click(await screen.findByText('Ada'));
    const drawer = await screen.findByRole('dialog');
    fireEvent.click(within(drawer).getByRole('tab', { name: 'Charter' }));
    const content = within(drawer).getByRole('textbox', { name: /Charter content/ }) as HTMLTextAreaElement;
    fireEvent.change(content, { target: { value: 'Unsaved charter.' } });

    fireEvent.click(within(drawer).getByRole('button', { name: 'Save charter' }));

    expect(await within(drawer).findByText(message)).toBeTruthy();
    expect(content.value).toBe('Unsaved charter.');
    expect(within(drawer).getByText(/reloading replaces this unsaved charter/i)).toBeTruthy();
    expect(within(drawer).getByRole('button', { name: 'Reload and discard unsaved charter' })).toBeTruthy();
  });

  it('reconciles an untouched reopened agent draft with the completed parent save', async () => {
    const pendingSave = deferred<ReturnType<typeof agentProjectConfiguration>>();
    mocks.getProjectConfiguration.mockResolvedValue(agentProjectConfiguration('p1', 4));
    mocks.updateProjectConfiguration.mockReturnValueOnce(pendingSave.promise);
    window.history.replaceState({}, '', '/projects/p1/team');
    render(<App />);
    fireEvent.click(await screen.findByText('Ada'));
    let drawer = await screen.findByRole('dialog');
    fireEvent.click(within(drawer).getByRole('tab', { name: 'Charter' }));
    fireEvent.click(within(drawer).getByRole('checkbox', { name: 'Scan on save' }));
    fireEvent.change(within(drawer).getByRole('textbox', { name: /Charter content/ }), {
      target: { value: 'Saved charter.' },
    });
    const liveStatus = within(drawer).getByRole('status', { name: 'Charter save status' });
    fireEvent.click(within(drawer).getByRole('button', { name: 'Save charter' }));
    await waitFor(() => expect(mocks.updateProjectConfiguration).toHaveBeenCalledOnce());
    expect(within(drawer).getByRole('status', { name: 'Charter save status' })).toBe(liveStatus);
    expect(mocks.updateProjectConfiguration.mock.calls[0][5]).toBe('a1');

    fireEvent.click(within(drawer).getByRole('button', { name: 'Close panel' }));
    fireEvent.click(screen.getByText('Ada'));
    drawer = await screen.findByRole('dialog');
    fireEvent.click(within(drawer).getByRole('tab', { name: 'Charter' }));
    expect((within(drawer).getByRole('textbox', { name: /Charter content/ }) as HTMLTextAreaElement).value)
      .toBe('Lead the work.');

    await act(async () => {
      pendingSave.resolve(agentProjectConfiguration('p1', 5, 'Saved charter.'));
      await pendingSave.promise;
    });

    await waitFor(() => expect(
      (within(drawer).getByRole('textbox', { name: /Charter content/ }) as HTMLTextAreaElement).value,
    ).toBe('Saved charter.'));
    expect((within(drawer).getByRole('button', { name: 'Save charter' }) as HTMLButtonElement).disabled).toBe(true);
  });

  it('does not apply an older A scan response after navigating A to B and back to newer A', async () => {
    const pendingSave = deferred<ReturnType<typeof agentProjectConfiguration>>();
    let projectOneLoads = 0;
    mocks.getProjectConfiguration.mockImplementation(async (_token: string, projectId: string) => {
      if (projectId === 'p2') return agentProjectConfiguration('p2', 2, 'B charter.');
      projectOneLoads += 1;
      return agentProjectConfiguration('p1', projectOneLoads === 1 ? 1 : 5,
        projectOneLoads === 1 ? 'A first charter.' : 'A newer charter.');
    });
    mocks.updateProjectConfiguration.mockReturnValueOnce(pendingSave.promise);
    window.history.replaceState({}, '', '/projects/p1/team');
    render(<App />);
    fireEvent.click(await screen.findByText('Ada'));
    let drawer = await screen.findByRole('dialog');
    fireEvent.click(within(drawer).getByRole('tab', { name: 'Charter' }));
    fireEvent.click(within(drawer).getByRole('checkbox', { name: 'Scan on save' }));
    fireEvent.change(within(drawer).getByRole('textbox', { name: /Charter content/ }), {
      target: { value: 'A old save.' },
    });
    fireEvent.click(within(drawer).getByRole('button', { name: 'Save charter' }));
    await waitFor(() => expect(mocks.updateProjectConfiguration).toHaveBeenCalledOnce());

    act(() => {
      window.history.pushState({}, '', '/projects/p2/team');
      window.dispatchEvent(new PopStateEvent('popstate'));
    });
    await waitFor(() => expect(mocks.getProjectConfiguration).toHaveBeenCalledWith('broker-token', 'p2', 'tenant-1'));
    act(() => {
      window.history.pushState({}, '', '/projects/p1/team');
      window.dispatchEvent(new PopStateEvent('popstate'));
    });
    fireEvent.click(await screen.findByText('Ada'));
    drawer = await screen.findByRole('dialog');
    fireEvent.click(within(drawer).getByRole('tab', { name: 'Charter' }));
    expect((within(drawer).getByRole('textbox', { name: /Charter content/ }) as HTMLTextAreaElement).value)
      .toBe('A newer charter.');
    expect(within(drawer).getByRole('button', { name: 'Save charter' })).toBeTruthy();

    await act(async () => {
      pendingSave.resolve(agentProjectConfiguration('p1', 2, 'A old save.'));
      await pendingSave.promise;
    });

    expect((within(drawer).getByRole('textbox', { name: /Charter content/ }) as HTMLTextAreaElement).value)
      .toBe('A newer charter.');
    expect(screen.queryByText(/Configuration revision 2 saved/)).toBeNull();
  });

  it('reconciles a committed A save after A to B to A returns to an older untouched A revision', async () => {
    const pendingSave = deferred<UpdateProjectConfigurationResponse>();
    let projectOneLoads = 0;
    mocks.getProjectConfiguration.mockImplementation(async (_token: string, projectId: string) => {
      if (projectId === 'p2') return agentProjectConfiguration('p2', 2, 'B charter.');
      projectOneLoads += 1;
      return agentProjectConfiguration('p1', 1, 'A old load.');
    });
    mocks.updateProjectConfiguration.mockReturnValueOnce(pendingSave.promise);
    window.history.replaceState({}, '', '/projects/p1/team');
    render(<App />);
    fireEvent.click(await screen.findByText('Ada'));
    let drawer = await screen.findByRole('dialog');
    fireEvent.click(within(drawer).getByRole('tab', { name: 'Charter' }));
    fireEvent.click(within(drawer).getByRole('checkbox', { name: 'Scan on save' }));
    fireEvent.change(within(drawer).getByRole('textbox', { name: /Charter content/ }), {
      target: { value: 'A committed save.' },
    });
    fireEvent.click(within(drawer).getByRole('button', { name: 'Save charter' }));
    await waitFor(() => expect(mocks.updateProjectConfiguration).toHaveBeenCalledOnce());

    act(() => {
      window.history.pushState({}, '', '/projects/p2/team');
      window.dispatchEvent(new PopStateEvent('popstate'));
    });
    await waitFor(() => expect(mocks.getProjectConfiguration).toHaveBeenCalledWith('broker-token', 'p2', 'tenant-1'));
    act(() => {
      window.history.pushState({}, '', '/projects/p1/team');
      window.dispatchEvent(new PopStateEvent('popstate'));
    });
    await waitFor(() => expect(projectOneLoads).toBe(2));
    fireEvent.click(await screen.findByText('Ada'));
    drawer = await screen.findByRole('dialog');
    fireEvent.click(within(drawer).getByRole('tab', { name: 'Charter' }));
    expect((within(drawer).getByRole('textbox', { name: /Charter content/ }) as HTMLTextAreaElement).value)
      .toBe('A old load.');

    await act(async () => {
      pendingSave.resolve({
        ...agentProjectConfiguration('p1', 2, 'A committed save.'),
        charterScan: { agentId: 'a1', status: 'unavailable', code: 'charter_scan_unavailable' },
      });
      await pendingSave.promise;
    });

    await waitFor(() => expect(
      (within(drawer).getByRole('textbox', { name: /Charter content/ }) as HTMLTextAreaElement).value,
    ).toBe('A committed save.'));
    expect(within(drawer).getByRole('status', { name: 'Charter save status' }).textContent).toBe('');
    expect(within(drawer).queryByText('Charter saved; scan unavailable.')).toBeNull();
  });

  it('retains a save that returns while the newer A load is still pending', async () => {
    const pendingSave = deferred<UpdateProjectConfigurationResponse>();
    const returnLoad = deferred<ReturnType<typeof agentProjectConfiguration>>();
    let projectOneLoads = 0;
    mocks.getProjectConfiguration.mockImplementation(async (_token: string, projectId: string) => {
      if (projectId === 'p2') return agentProjectConfiguration('p2', 2, 'B charter.');
      projectOneLoads += 1;
      if (projectOneLoads === 2) return returnLoad.promise;
      return agentProjectConfiguration('p1', 1, 'A initial charter.');
    });
    mocks.updateProjectConfiguration.mockReturnValueOnce(pendingSave.promise);
    window.history.replaceState({}, '', '/projects/p1/team');
    render(<App />);
    fireEvent.click(await screen.findByText('Ada'));
    let drawer = await screen.findByRole('dialog');
    fireEvent.click(within(drawer).getByRole('tab', { name: 'Charter' }));
    fireEvent.change(within(drawer).getByRole('textbox', { name: /Charter content/ }), {
      target: { value: 'A committed charter.' },
    });
    fireEvent.click(within(drawer).getByRole('button', { name: 'Save charter' }));
    await waitFor(() => expect(mocks.updateProjectConfiguration).toHaveBeenCalledOnce());

    act(() => {
      window.history.pushState({}, '', '/projects/p2/team');
      window.dispatchEvent(new PopStateEvent('popstate'));
    });
    await waitFor(() => expect(mocks.getProjectConfiguration).toHaveBeenCalledWith('broker-token', 'p2', 'tenant-1'));
    act(() => {
      window.history.pushState({}, '', '/projects/p1/team');
      window.dispatchEvent(new PopStateEvent('popstate'));
    });
    await waitFor(() => expect(projectOneLoads).toBe(2));

    await act(async () => {
      pendingSave.resolve(agentProjectConfiguration('p1', 2, 'A committed charter.'));
      await pendingSave.promise;
    });
    await act(async () => {
      returnLoad.resolve(agentProjectConfiguration('p1', 1, 'A stale load.'));
      await returnLoad.promise;
    });

    fireEvent.click(await screen.findByText('Ada'));
    drawer = await screen.findByRole('dialog');
    fireEvent.click(within(drawer).getByRole('tab', { name: 'Charter' }));
    expect((within(drawer).getByRole('textbox', { name: /Charter content/ }) as HTMLTextAreaElement).value)
      .toBe('A committed charter.');
    expect(within(drawer).getByRole('status', { name: 'Charter save status' }).textContent).toBe('');
  });

  it('retains the highest revision when successful saves finish out of order during an A reload', async () => {
    const revisionThree = agentProjectConfiguration('p1', 3, 'Revision three charter.');
    const revisionTwo = agentProjectConfiguration('p1', 2, 'Revision two charter.');
    const retained = retainNewerConfigurationSave(null, 'scope-a', revisionThree);
    expect(retainNewerConfigurationSave(retained, 'scope-a', revisionTwo)).toEqual({
      scope: 'scope-a',
      response: revisionThree,
    });
  });

  it('keeps a newly edited reopened charter when the prior A save commits', async () => {
    const pendingSave = deferred<UpdateProjectConfigurationResponse>();
    mocks.getProjectConfiguration.mockImplementation(async (_token: string, projectId: string) =>
      projectId === 'p2'
        ? agentProjectConfiguration('p2', 2, 'B charter.')
        : agentProjectConfiguration('p1', 1, 'A old load.'));
    mocks.updateProjectConfiguration.mockReturnValueOnce(pendingSave.promise);
    window.history.replaceState({}, '', '/projects/p1/team');
    render(<App />);
    fireEvent.click(await screen.findByText('Ada'));
    let drawer = await screen.findByRole('dialog');
    fireEvent.click(within(drawer).getByRole('tab', { name: 'Charter' }));
    fireEvent.change(within(drawer).getByRole('textbox', { name: /Charter content/ }), {
      target: { value: 'A pending save.' },
    });
    fireEvent.click(within(drawer).getByRole('button', { name: 'Save charter' }));
    await waitFor(() => expect(mocks.updateProjectConfiguration).toHaveBeenCalledOnce());

    act(() => {
      window.history.pushState({}, '', '/projects/p2/team');
      window.dispatchEvent(new PopStateEvent('popstate'));
    });
    await waitFor(() => expect(mocks.getProjectConfiguration).toHaveBeenCalledWith('broker-token', 'p2', 'tenant-1'));
    act(() => {
      window.history.pushState({}, '', '/projects/p1/team');
      window.dispatchEvent(new PopStateEvent('popstate'));
    });
    fireEvent.click(await screen.findByText('Ada'));
    drawer = await screen.findByRole('dialog');
    fireEvent.click(within(drawer).getByRole('tab', { name: 'Charter' }));
    const content = within(drawer).getByRole('textbox', { name: /Charter content/ }) as HTMLTextAreaElement;
    fireEvent.change(content, { target: { value: 'A newer local draft.' } });

    await act(async () => {
      pendingSave.resolve(agentProjectConfiguration('p1', 2, 'A pending save.'));
      await pendingSave.promise;
    });

    expect(content.value).toBe('A newer local draft.');
    expect((within(drawer).getByRole('button', { name: 'Save charter' }) as HTMLButtonElement).disabled).toBe(false);
  });

  it('shows unavailable platform providers when getProjectConfiguration rejects on Connections', async () => {
    mocks.getProjectConfiguration.mockRejectedValueOnce(new Error('Configuration load failed.'));
    mocks.getProjectConfigurationChoices.mockResolvedValueOnce({
      ...projectConfigurationChoices('p1'),
      availablePlatformProviders: [{
        id: 'plat-1',
        name: 'Platform OpenAI',
        type: 'openai',
        model: 'gpt-4o',
        reasoningEfforts: ['high'],
        isActive: true,
        reference: 'byok:openai',
      }],
    });
    window.history.replaceState({}, '', '/projects/p1/settings?section=connections');
    render(<App />);

    expect(await screen.findByText('Platform BYOK providers could not be loaded.')).toBeTruthy();
    expect(screen.queryByText('No platform BYOK providers are available.')).toBeNull();
    expect(screen.queryByText('Platform OpenAI')).toBeNull();
  });

  it('ignores stale configuration choices for available platform providers after navigation', async () => {
    const staleChoices = deferred<ReturnType<typeof projectConfigurationChoices>>();
    mocks.getProjectConfiguration.mockImplementation((_token: string, projectId: string) =>
      Promise.resolve(projectConfiguration(projectId, projectId === 'p1' ? 1 : 2)));
    mocks.getProjectConfigurationChoices.mockImplementation((_token: string, projectId: string) =>
      projectId === 'p1'
        ? staleChoices.promise
        : Promise.resolve({
          ...projectConfigurationChoices('p2'),
          availablePlatformProviders: [{
            id: 'plat-2',
            name: 'Current Platform Provider',
            type: 'anthropic',
            model: 'claude-sonnet',
            reasoningEfforts: ['medium'],
            isActive: false,
            reference: null,
          }],
        }));

    window.history.replaceState({}, '', '/projects/p1/settings?section=connections');
    render(<App />);
    await waitFor(() => expect(mocks.getProjectConfigurationChoices).toHaveBeenCalledWith(
      'broker-token', 'p1', 'tenant-1',
    ));

    act(() => {
      window.history.pushState({}, '', '/projects/p2/settings?section=connections');
      window.dispatchEvent(new PopStateEvent('popstate'));
    });

    expect(await screen.findByText('Current Platform Provider')).toBeTruthy();

    await act(async () => {
      staleChoices.resolve({
        ...projectConfigurationChoices('p1'),
        availablePlatformProviders: [{
          id: 'plat-1',
          name: 'Stale Platform Provider',
          type: 'openai',
          model: 'gpt-4o',
          reasoningEfforts: ['high'],
          isActive: true,
          reference: null,
        }],
      });
      await staleChoices.promise;
    });

    expect(screen.getByText('Current Platform Provider')).toBeTruthy();
    expect(screen.queryByText('Stale Platform Provider')).toBeNull();
  });

  it('shows loading instead of a false error when switching from Skills to Settings Connections on the same project', async () => {
    const settingsChoices = deferred<ReturnType<typeof projectConfigurationChoices>>();
    const settingsConfig = deferred<ReturnType<typeof projectConfiguration>>();
    mocks.getProjectConfiguration.mockImplementationOnce(() =>
      Promise.resolve(projectConfiguration('p1', 1)));
    mocks.getProjectConfiguration.mockImplementationOnce(() => settingsConfig.promise);
    mocks.getProjectConfigurationChoices.mockImplementationOnce(() => settingsChoices.promise);

    window.history.replaceState({}, '', '/projects/p1/skills');
    render(<App />);
    await screen.findByRole('heading', { name: 'Skills' });

    act(() => {
      window.history.pushState({}, '', '/projects/p1/settings?section=connections');
      window.dispatchEvent(new PopStateEvent('popstate'));
    });

    expect(screen.getByText('Loading platform providers…')).toBeTruthy();
    expect(screen.queryByText('Platform BYOK providers could not be loaded.')).toBeNull();

    await act(async () => {
      settingsConfig.resolve(projectConfiguration('p1', 1));
      settingsChoices.resolve({
        ...projectConfigurationChoices('p1'),
        availablePlatformProviders: [{
          id: 'plat-1',
          name: 'Platform OpenAI',
          type: 'openai',
          model: 'gpt-4o',
          reasoningEfforts: ['high'],
          isActive: true,
          reference: 'byok:openai',
        }],
      });
      await Promise.all([settingsConfig.promise, settingsChoices.promise]);
    });

    expect(await screen.findByText('Platform OpenAI')).toBeTruthy();
  });

  it('loads marketplace sources through the selected project with the current tenant', async () => {
    window.history.replaceState({}, '', '/projects/p1/skills');
    mocks.getProjectConfiguration.mockResolvedValue(projectConfiguration('p1', 4));
    mocks.listMarketplaceSources.mockResolvedValue([{
      sourceId: 'source-1',
      name: 'Team skills',
      repository: 'example/skills',
      requestedRef: 'main',
      subpath: null,
      revision: 7,
      state: 'active',
    }]);
    mocks.browseMarketplaceSource.mockResolvedValue({
      sourceId: 'source-1',
      sourceRevision: 7,
      requestedRef: 'main',
      resolvedCommitSha: '0123456789abcdef',
      candidates: [{ location: 'skills/sample', name: 'Sample skill', description: 'A sample' }],
      total: 1,
      page: 1,
      pageSize: 25,
      hasMore: false,
    });
    mocks.previewMarketplaceSkillContent.mockResolvedValue({
      name: 'Sample skill',
      description: 'A sample',
      contentDigest: 'sha256:source',
      resourceCount: 0,
      totalBytes: 14,
      trust: {
        projectId: 'p1',
        skillId: null,
        revision: null,
        contentDigest: 'sha256:source',
        sourceRevision: '7',
        resolvedCommitSha: '0123456789abcdef',
        selectedPath: 'skills/sample',
        state: 'unknown',
        classification: null,
        evidenceCreatedAt: null,
        evidenceAgeSeconds: null,
        isRevoked: false,
        errorCode: null,
        error: 'Content validation passed. Preview does not establish admission readiness.',
      },
    });
    mocks.importMarketplaceSkillContent.mockResolvedValue({
      skillId: 'skill-source',
      revision: 2,
      name: 'Sample skill',
      description: 'A sample',
      contentDigest: 'sha256:source',
      resourceCount: 0,
      totalBytes: 14,
    });

    render(<App />);

    await screen.findByRole('tab', { name: 'Catalog' });
    await waitFor(() => expect(mocks.listMarketplaceSources).toHaveBeenCalledWith(
      'broker-token',
      'p1',
      'tenant-1',
    ));
    fireEvent.click(screen.getByRole('button', { name: 'Browse marketplaces' }));
    // happy-dom loses Tabster's modal focus when the busy button disables, so it marks the
    // dialog aria-hidden. Chromium keeps it exposed; `hidden: true` keeps these role queries.
    // The flow is browse, preview, then import at the exact commit the preview showed.
    fireEvent.click(await screen.findByRole('button', { name: 'Browse skills', hidden: true }));
    await screen.findByText('0123456789abcdef');
    fireEvent.click(screen.getByRole('button', { name: 'Preview Sample skill', hidden: true }));
    await screen.findByLabelText('Marketplace skill preview');
    fireEvent.click(screen.getByRole('button', { name: 'Import selected source skill', hidden: true }));
    await screen.findByText('Imported Sample skill at revision 2.');

    expect(mocks.previewMarketplaceSkillContent).toHaveBeenCalledWith(
      'broker-token',
      'p1',
      'source-1',
      {
        expectedSourceRevision: 7,
        resolvedCommitSha: '0123456789abcdef',
        selectedPath: 'skills/sample',
      },
      'tenant-1',
    );
    expect(mocks.importMarketplaceSkillContent).toHaveBeenCalledWith(
      'broker-token',
      'p1',
      'source-1',
      expect.objectContaining({
        expectedSourceRevision: 7,
        resolvedCommitSha: '0123456789abcdef',
        selectedPath: 'skills/sample',
        idempotencyKey: expect.any(String),
        expectedContentDigest: 'sha256:source',
      }),
      'tenant-1',
    );
  });

  it('keeps Skills separate from configuration editing while assignment is pending', async () => {
    window.history.replaceState({}, '', '/projects/p1/skills');
    const base = projectConfiguration('p1', 4);
    const configured = {
      ...base,
      configuration: {
        ...base.configuration,
        agentCharters: [{ agentId: 'agent-1', name: 'Agent One' }],
        casting: [{ agentId: 'agent-1' }],
      },
    };
    const assignment = {
      skillId: 'skill-1',
      enabled: true,
      order: 0,
      revision: 1,
      contentDigest: 'sha256:sample',
      agentIds: ['agent-1'],
    };
    const saved = {
      ...configured,
      revision: 5,
      configuration: {
        ...configured.configuration,
        skills: [assignment],
      },
    };
    const pendingAssignment = deferred<typeof saved>();
    mocks.getProjectConfiguration.mockResolvedValue(configured);
    mocks.previewSkillContent.mockResolvedValue({
      name: 'Sample skill',
      description: 'A sample skill',
      contentDigest: 'sha256:sample',
      resourceCount: 0,
      totalBytes: 14,
    });
    mocks.packageSkillContent.mockResolvedValue({
      skills: [{ location: '.', candidate: { skillMarkdown: '# Sample skill', resources: [] }, preview: null, error: null, skippedPaths: [] }],
    });
    mocks.importSkillContent.mockResolvedValue({
      ...assignment,
      skillId: 'skill-1',
      name: 'Sample skill',
      description: 'A sample skill',
      resourceCount: 0,
      totalBytes: 14,
    });
    mocks.updateSkillAssignment.mockReturnValue(pendingAssignment.promise);
    render(<App />);

    await screen.findByRole('tab', { name: 'Catalog' });
    expect(screen.queryByLabelText('Typed ProjectConfiguration JSON')).toBeNull();
    fireEvent.click(screen.getByRole('button', { name: 'Import skill' }));
    fireEvent.change(await screen.findByLabelText('Skill files or ZIP'), {
      target: { files: [new File(['# Sample skill'], 'SKILL.md', { type: 'text/markdown' })] },
    });
    // See the marketplace test: happy-dom can mark the open dialog aria-hidden.
    fireEvent.click(screen.getByRole('button', { name: 'Check skill files', hidden: true }));
    await screen.findByText('sha256:sample');
    fireEvent.click(screen.getByRole('button', { name: 'Import skill to project', hidden: true }));
    await screen.findByText('Imported Sample skill at revision 1.');
    fireEvent.click(screen.getByRole('button', { name: 'Close', hidden: true }));
    fireEvent.click(await screen.findByRole('checkbox', { name: 'Agent One' }));
    fireEvent.click(screen.getByRole('button', { name: 'Assign to selected agents' }));
    await waitFor(() => expect(mocks.updateSkillAssignment).toHaveBeenCalledOnce());

    // While the save is pending, the button is disabled so it cannot be sent twice.
    expect((screen.getByRole('button', { name: 'Saving assignment…' }) as HTMLButtonElement).disabled).toBe(true);
    expect(screen.queryByLabelText('Typed ProjectConfiguration JSON')).toBeNull();

    await act(async () => {
      pendingAssignment.resolve(saved);
      await pendingAssignment.promise;
    });

    await screen.findByText(/Saved this assignment in configuration revision 5/);
    expect(mocks.updateSkillAssignment).toHaveBeenCalledOnce();
  });

  it('clears an accepted selection and usage after a later snapshot read fails', async () => {
    mocks.binding = { projectId: 'p1', runId: 'r1' };
    mocks.getRunStatus.mockResolvedValue(runStatusSnapshot('p1', 'r1'));
    mocks.getRunSelection
      .mockResolvedValueOnce(selectionSnapshot('p1', 'r1'))
      .mockRejectedValueOnce(new Error('selection unavailable'));
    mocks.getRunUsage
      .mockResolvedValueOnce(usageSnapshot('p1', 'r1'))
      .mockRejectedValueOnce(new Error('usage unavailable'));
    mocks.getSessionTree.mockResolvedValue(sessionTreeSnapshot('p1', 'r1'));
    mocks.getSessionStatus.mockResolvedValue(sessionStatusSnapshot('p1', 'r1'));
    mocks.getDecisions.mockResolvedValue({
      stateVersion: 1,
      executionFence: 1,
      outcomeConfirmed: false,
      workflowConfirmed: false,
      canDecompose: false,
      canDispatch: false,
      pendingGate: null,
    });

    window.history.replaceState({}, '', '/projects/p1/runs/r1');
    render(<App />);
    await screen.findByRole('tab', { name: 'Run settings' });
    fireEvent.click(screen.getByRole('tab', { name: 'Run settings' }));
    await screen.findByText('selected-model');
    fireEvent.click(screen.getByRole('tab', { name: 'Usage' }));
    await screen.findByText('model-meter');

    // The second reads fail. Refresh must clear the old values instead of
    // showing them as if they were still current.
    fireEvent.click(screen.getByRole('button', { name: 'Refresh run' }));
    await screen.findByText('No usage was reported for this run.');
    expect(screen.queryByText('model-meter')).toBeNull();

    fireEvent.click(screen.getByRole('tab', { name: 'Run settings' }));
    await screen.findByText('The service returned no settings for this run.');
    expect(screen.queryByText('selected-model')).toBeNull();
  });

  it('paginates Knowledge search results beyond the first page', async () => {
    mocks.binding = { projectId: 'p1', runId: 'r1' };
    mocks.searchKnowledge.mockImplementation((
      _token: string,
      projectId: string,
      _runId: string,
      agentId: string,
      options: { page?: number; pageSize?: number } = {},
    ) => {
      const page = options.page ?? 1;
      return Promise.resolve({
        items: [knowledgeRecord(`record-${page}`, projectId, agentId)],
        totalCount: 51,
        page,
        pageSize: options.pageSize ?? 50,
      });
    });

    window.history.replaceState({}, '', '/projects/p1/knowledge?runId=r1&agentId=a1');
    render(<App />);
    await screen.findByRole('heading', { name: 'record-1' });
    expect(screen.getByText(/Page 1 of 2/)).toBeTruthy();

    fireEvent.click(screen.getByRole('button', { name: 'Next page' }));
    await screen.findByRole('heading', { name: 'record-2' });
    expect(screen.queryByRole('heading', { name: 'record-1' })).toBeNull();
    expect(mocks.searchKnowledge).toHaveBeenLastCalledWith(
      'broker-token',
      'p1',
      'r1',
      'a1',
      expect.objectContaining({ page: 2, pageSize: 50 }),
      'tenant-1',
    );
  });

  it('discovers records across a project without run or agent selection and reads their history', async () => {
    mocks.ensureSession.mockResolvedValue(true);
    const record = { ...knowledgeRecord('project-record', 'p1', 'agent-b'), sourceRunId: 'origin-run' };
    mocks.searchProjectKnowledge.mockResolvedValue(knowledgePage([
      { accessRunId: 'run-b', record },
    ]));
    mocks.listProjectRuns.mockResolvedValue({
      projectId: 'p1',
      items: [{
        runId: 'work-run',
        rootSessionId: 'coordinator',
        title: 'Recent work',
        goal: null,
        workflowId: null,
        state: 'completed',
        needsInputCount: 0,
        createdAt: '2026-01-01T00:00:00Z',
        updatedAt: '2026-01-01T00:00:00Z',
        completedAt: '2026-01-01T00:01:00Z',
        startedBy: { issuer: 'https://broker.test', subject: 'user-1' },
      }],
      nextCursor: null,
    });
    mocks.readKnowledgeRevisions.mockResolvedValue(knowledgePage([
      knowledgeRevision('project-record', 1, 'Earlier content'),
    ]));
    window.history.replaceState({}, '', '/projects/p1/knowledge');

    render(<App />);

    await screen.findByRole('heading', { name: 'project-record' });
    expect(mocks.ensureSession).toHaveBeenCalledWith(null, false);
    expect(mocks.searchProjectKnowledge).toHaveBeenCalledWith(
      'broker-token',
      'p1',
      expect.objectContaining({ page: 1, pageSize: 50 }),
      'tenant-1',
    );
    expect(screen.getByRole('link', { name: 'run-b' }).getAttribute('href'))
      .toBe('/projects/p1/runs/run-b');
    expect(screen.getByText(/Source run origin-run/)).toBeTruthy();
    expect(screen.getByText(/Access run/)).toBeTruthy();
    expect(screen.getByRole('link', { name: 'Session tree' }).getAttribute('href'))
      .toBe('/projects/p1/runs/work-run/history?view=sessions');
    expect(screen.getByRole('link', { name: 'Activity' }).getAttribute('href'))
      .toBe('/projects/p1/runs/work-run/history?view=activity');

    fireEvent.click(screen.getByRole('button', { name: 'View revision history' }));

    await screen.findByText('Earlier content');
    expect(mocks.readKnowledgeRevisions).toHaveBeenCalledWith(
      'broker-token',
      'p1',
      'run-b',
      'agent-b',
      'project-record',
      expect.objectContaining({ page: 1, pageSize: 25 }),
      'tenant-1',
    );
  });

  it('shows the v1 session-history record total beside Knowledge counts', async () => {
    mocks.ensureSession.mockResolvedValue(true);
    mocks.searchProjectKnowledge.mockImplementation(async (
      _token: string,
      _projectId: string,
      options: { kind?: string; state?: string },
    ) => ({
      ...knowledgePage([]),
      totalCount: options.state === 'pending' ? 4 : options.kind === 'decision' ? 3 : options.kind === 'memory' ? 2 : 0,
    }));
    mocks.getProjectMetrics.mockResolvedValue({
      projectId: 'p1',
      from: '2026-01-01T00:00:00Z',
      to: '2026-01-31T00:00:00Z',
      activeRuns: 0,
      blockedRuns: 0,
      runsInRange: 0,
      runsTotal: 2,
      completedRuns: 0,
      succeededRuns: 0,
      sessionHistoryRecordsTotal: 9,
      series: [],
    });
    window.history.replaceState({}, '', '/projects/p1/knowledge');

    render(<App />);

    const summary = screen.getByRole('region', { name: 'Team memory summary' });
    await waitFor(() => {
      expect(within(summary).getByText('3')).toBeTruthy();
      expect(within(summary).getByText('2')).toBeTruthy();
      expect(within(summary).getByText('4')).toBeTruthy();
      expect(within(summary).getByText('9')).toBeTruthy();
    });
    expect(within(summary).getByText('v1 session-history records')).toBeTruthy();
    expect(
      within(summary).getByText(/Counts records currently returned by accepted project-run v1 history trees/),
    ).toBeTruthy();
    expect(within(summary).getByText('Pending proposals')).toBeTruthy();
    expect(mocks.searchProjectKnowledge).toHaveBeenCalledWith(
      'broker-token',
      'p1',
      expect.objectContaining({ kind: 'proposal', state: 'pending', includeInactive: true, page: 1, pageSize: 1 }),
      'tenant-1',
    );
    expect(mocks.searchProjectKnowledge).toHaveBeenCalledWith(
      'broker-token',
      'p1',
      expect.objectContaining({ kind: 'decision', includeInactive: true, page: 1, pageSize: 1 }),
      'tenant-1',
    );
    expect(mocks.searchProjectKnowledge).toHaveBeenCalledWith(
      'broker-token',
      'p1',
      expect.objectContaining({ kind: 'memory', includeInactive: false, page: 1, pageSize: 1 }),
      'tenant-1',
    );
    expect(mocks.getProjectMetrics).toHaveBeenCalledWith(
      'broker-token',
      'p1',
      {},
      'tenant-1',
    );
  });

  it('shows loading until an actual empty v1 history total is returned', async () => {
    mocks.ensureSession.mockResolvedValue(true);
    let resolveMetrics!: (value: { projectId: string; sessionHistoryRecordsTotal: number | null }) => void;
    const pending = new Promise<{ projectId: string; sessionHistoryRecordsTotal: number | null }>((resolve) => {
      resolveMetrics = resolve;
    });
    mocks.getProjectMetrics.mockReturnValue(pending);
    mocks.searchProjectKnowledge.mockResolvedValue(knowledgePage([]));
    window.history.replaceState({}, '', '/projects/p1/knowledge');

    render(<App />);

    const summary = screen.getByRole('region', { name: 'Team memory summary' });
    expect(within(summary).getByText('v1 session-history records')).toBeTruthy();
    expect(within(summary).getAllByText('Loading')).toHaveLength(4);
    await act(async () => resolveMetrics({ projectId: 'p1', sessionHistoryRecordsTotal: 0 }));
    await waitFor(() => expect(within(summary).getAllByText('0')).toHaveLength(4));
  });

  it('keeps Knowledge counts when session history is missing, denied, or unavailable', async () => {
    mocks.ensureSession.mockResolvedValue(true);
    mocks.searchProjectKnowledge.mockImplementation(async (
      _token: string,
      _projectId: string,
      options: { kind?: string; state?: string },
    ) => ({
      ...knowledgePage([]),
      totalCount: options.state === 'pending' ? 4 : options.kind === 'decision' ? 3 : 2,
    }));
    mocks.getProjectMetrics.mockRejectedValue(new GatewayError(403, { code: 'forbidden' }, 'Forbidden'));
    window.history.replaceState({}, '', '/projects/p1/knowledge');

    render(<App />);

    const summary = screen.getByRole('region', { name: 'Team memory summary' });
    await waitFor(() => {
      expect(within(summary).getByText('4')).toBeTruthy();
      expect(within(summary).getByText('3')).toBeTruthy();
      expect(within(summary).getByText('2')).toBeTruthy();
      expect(within(summary).getByRole('alert').textContent).toContain('You do not have permission to complete this request.');
      expect(within(summary).getByRole('alert').textContent).not.toContain('403');
    });
    expect(within(summary).getByText('v1 session-history records')).toBeTruthy();
    expect(within(summary).getByText('Unavailable')).toBeTruthy();
    expect(within(summary).queryByText('0')).toBeNull();
  });

  it('treats a missing session-history field as unavailable rather than zero', async () => {
    mocks.ensureSession.mockResolvedValue(true);
    mocks.searchProjectKnowledge.mockResolvedValue(knowledgePage([]));
    mocks.getProjectMetrics.mockResolvedValue({ projectId: 'p1' } as never);
    window.history.replaceState({}, '', '/projects/p1/knowledge');

    render(<App />);

    const summary = screen.getByRole('region', { name: 'Team memory summary' });
    await waitFor(() => expect(within(summary).getByText('Unavailable')).toBeTruthy());
    expect(within(summary).getByText('v1 session-history records')).toBeTruthy();
    expect(within(summary).getAllByText('0')).toHaveLength(3);
  });

  it('does not let an old project history response replace the current project count', async () => {
    mocks.ensureSession.mockResolvedValue(true);
    mocks.searchProjectKnowledge.mockResolvedValue(knowledgePage([]));
    let resolveOld!: (value: { projectId: string; sessionHistoryRecordsTotal: number | null }) => void;
    const oldProject = new Promise<{ projectId: string; sessionHistoryRecordsTotal: number | null }>((resolve) => {
      resolveOld = resolve;
    });
    mocks.getProjectMetrics.mockImplementation((_token: string, projectId: string) => projectId === 'p1'
      ? oldProject
      : Promise.resolve({ projectId, sessionHistoryRecordsTotal: 2 }));
    window.history.replaceState({}, '', '/projects/p1/knowledge');

    render(<App />);

    const summary = screen.getByRole('region', { name: 'Team memory summary' });
    expect(within(summary).getAllByText('Loading')).toHaveLength(4);
    await act(async () => {
      window.history.pushState({}, '', '/projects/p2/knowledge');
      window.dispatchEvent(new PopStateEvent('popstate'));
    });
    await waitFor(() => expect(within(summary).getByText('2')).toBeTruthy());
    await act(async () => resolveOld({ projectId: 'p1', sessionHistoryRecordsTotal: 99 }));
    expect(within(summary).queryByText('99')).toBeNull();
    expect(within(summary).getByText('2')).toBeTruthy();
  });

  it('does not show zero for pending proposals while loading or after a denied or failed read', async () => {
    mocks.ensureSession.mockResolvedValue(true);
    const pending = deferred<ReturnType<typeof knowledgePage>>();
    mocks.searchProjectKnowledge.mockImplementation(async (
      _token: string,
      _projectId: string,
      options: { state?: string },
    ) => options.state ? pending.promise : knowledgePage([]));
    window.history.replaceState({}, '', '/projects/p1/knowledge');
    render(<App />);

    const summary = screen.getByRole('region', { name: 'Team memory summary' });
    expect(within(summary).getAllByText('Loading')).toHaveLength(4);
    await act(async () => {
      pending.reject(new GatewayError(403, { code: 'forbidden' }, 'Forbidden'));
      try { await pending.promise; } catch { /* Expected denied response. */ }
    });
    await waitFor(() => expect(within(summary).getAllByText('Unavailable')).toHaveLength(4));
    expect(within(summary).getByText('You do not have permission to complete this request.')).toBeTruthy();
    expect(within(summary).queryByText('0')).toBeNull();

    mocks.searchProjectKnowledge.mockRejectedValue(new Error('Counts unavailable'));
    fireEvent.click(screen.getByRole('button', { name: 'Refresh' }));
    await waitFor(() => expect(within(summary).getByText(/Counts unavailable/)).toBeTruthy());
    expect(within(summary).getAllByText('Unavailable')).toHaveLength(4);
  });

  it('refreshes project counts when a successful mutation finishes after the record scope changes', async () => {
    mocks.binding = { projectId: 'p1', runId: 'r1' };
    mocks.ensureSession.mockResolvedValue(true);
    const current = knowledgeRecord('record-1');
    const archived = { ...current, state: 'archived' as const, revision: 2, revisionId: 'record-1-revision-2' };
    const pendingArchive = deferred<{
      status: 'updated';
      record: typeof archived;
      currentRevision: number;
      isDuplicate: boolean;
    }>();
    let activeMemoryCount = 7;
    mocks.searchKnowledge.mockResolvedValue(knowledgePage([current]));
    mocks.searchProjectKnowledge.mockImplementation(async (
      _token: string,
      _projectId: string,
      options: { kind?: string; state?: string },
    ) => ({
      ...knowledgePage([]),
      totalCount: options.state ? 0 : options.kind === 'decision' ? 3 : activeMemoryCount,
    }));
    mocks.updateKnowledgeRecord.mockReturnValue(pendingArchive.promise);
    window.history.replaceState({}, '', '/projects/p1/knowledge?runId=r1&agentId=a1');

    render(<App />);

    await screen.findByRole('heading', { name: 'record-1' });
    const summary = screen.getByRole('region', { name: 'Team memory summary' });
    await waitFor(() => expect(within(summary).getByText('7')).toBeTruthy());
    fireEvent.click(screen.getByRole('button', { name: 'Archive record' }));
    await waitFor(() => expect(mocks.updateKnowledgeRecord).toHaveBeenCalledOnce());

    fireEvent.click(screen.getByRole('tab', { name: 'Decisions' }));
    await waitFor(() => expect(mocks.searchKnowledge).toHaveBeenLastCalledWith(
      'broker-token',
      'p1',
      'r1',
      'a1',
      expect.objectContaining({ kind: 'decision' }),
      'tenant-1',
    ));
    activeMemoryCount = 6;
    await act(async () => {
      pendingArchive.resolve({
        status: 'updated',
        record: archived,
        currentRevision: 2,
        isDuplicate: false,
      });
    });

    await waitFor(() => expect(within(summary).getByText('6')).toBeTruthy());
  });

  it('opens project run history with project-read routes instead of run-owner snapshots', async () => {
    mocks.ensureSession.mockResolvedValue(true);
    mocks.getProjectRunHistorySessions.mockResolvedValue({
      rootSessionId: 'root-1',
      nodes: [{
        identity: { projectId: 'p1', runId: 'work-run', sessionId: 'root-1' },
        rootSessionId: 'root-1',
        kind: 'coordinator',
        detached: false,
        lifecycle: 'completed',
        executionFence: 1,
        logicalTurnOrdinal: 1,
        stateVersion: 1,
        createdAt: '2026-01-01T00:00:00Z',
      }],
    });
    mocks.replayProjectRunHistoryEvents.mockResolvedValue({
      events: [{
        schemaVersion: 1,
        eventVersion: 1,
        eventId: 'event-1',
        identity: { projectId: 'p1', runId: 'work-run', sessionId: 'root-1' },
        position: 1,
        occurredAt: '2026-01-01T00:01:00Z',
        kind: 'addressedMessage',
        payload: {},
        objectReferences: [],
      }],
      nextCursor: null,
      hasMore: false,
    });
    window.history.replaceState({}, '', '/projects/p1/runs/work-run/history?view=sessions');

    render(<App />);

    await screen.findByText('root-1');
    expect(mocks.ensureSession).toHaveBeenCalledWith(null, false);
    expect(mocks.getProjectRunHistorySessions).toHaveBeenCalledWith(
      'broker-token', 'p1', 'work-run', 'tenant-1',
    );
    expect(mocks.getRunStatus).not.toHaveBeenCalled();

    fireEvent.click(screen.getByRole('tab', { name: 'Activity' }));
    expect(await screen.findByText('A message was recorded.')).toBeTruthy();
    expect(screen.queryByText(/Position 1|event-1|root-1 ·/)).toBeNull();
    expect(mocks.replayProjectRunHistoryEvents).toHaveBeenCalledWith(
      'broker-token', 'p1', 'work-run', null, 100, 'tenant-1',
    );
  });

  it('opens the egress deep link with the history tabs and exact project authority', async () => {
    mocks.ensureSession.mockResolvedValue(true);
    mocks.getAuthorizationContext.mockResolvedValue({
      contractVersion: 1,
      issuer: 'https://broker.test',
      actorId: 'user-1',
      tenantId: 'tenant-1',
      membershipRevision: 1,
      boundProjectId: 'p1',
      boundRunId: null,
      effectiveAuthority: [],
    });
    mocks.readRunEgress.mockResolvedValue({
      runId: 'work-run',
      coverage: 'Unavailable',
      delayedUntil: null,
      items: [],
      nextCursor: null,
    });
    window.history.replaceState(
      {},
      '',
      '/projects/p1/runs/work-run/history?view=egress',
    );
    render(<App />);

    expect((await screen.findByRole('tab', { name: 'Egress' })).getAttribute('aria-selected')).toBe('true');
    expect(await screen.findByText(
      'Coverage unavailable. This view shows stored records only.',
    )).toBeTruthy();
    expect(mocks.ensureSession).toHaveBeenCalledWith({ projectId: 'p1' }, false);
    expect(mocks.readRunEgress).toHaveBeenCalledWith(
      'broker-token',
      'work-run',
      { limit: 50, cursor: null, signal: expect.any(AbortSignal) },
      'tenant-1',
    );
    expect(screen.getByRole('tab', { name: 'Session tree' })).toBeTruthy();
    expect(screen.getByRole('tab', { name: 'Activity' })).toBeTruthy();
  });

  it('links to egress from the run sign-in screen', async () => {
    mocks.binding = { projectId: 'other-project', runId: 'other-run' };
    mocks.ensureSession.mockResolvedValue(false);
    window.history.replaceState({}, '', '/projects/p1/runs/run-1');
    render(<App />);

    await screen.findByRole('heading', { name: 'Orchestration' });
    const link = screen.getByRole('link', { name: 'Egress' });
    expect(link.getAttribute('href')).toBe('/projects/p1/runs/run-1/history?view=egress');
    expect(await screen.findByRole('button', { name: 'Sign in for this project and run' })).toBeTruthy();
  });

  it('opens retained run history silently at a saved run URL without live reads or another history prompt', async () => {
    mocks.ensureSession.mockImplementation(async (binding: { projectId: string; runId?: string } | null) =>
      binding === null);
    mocks.getProjectRunHistorySessions.mockResolvedValue({
      rootSessionId: 'root-1',
      nodes: [{
        identity: { projectId: 'p1', runId: 'work-run', sessionId: 'root-1' },
        rootSessionId: 'root-1',
        kind: 'coordinator',
        detached: false,
        lifecycle: 'completed',
        executionFence: 1,
        logicalTurnOrdinal: 1,
        stateVersion: 1,
        createdAt: '2026-01-01T00:00:00Z',
      }],
    });
    window.history.replaceState({}, '', '/projects/p1/runs/work-run');
    render(<App />);

    await screen.findByText('root-1');
    expect(screen.queryByRole('heading', { name: 'Sign in for project history' })).toBeNull();
    expect(screen.getByRole('button', { name: 'Sign in for this project and run' })).toBeTruthy();
    expect(mocks.getProjectRunHistorySessions).toHaveBeenCalledWith(
      'broker-token', 'p1', 'work-run', 'tenant-1',
    );
    expect(mocks.getRunStatus).not.toHaveBeenCalled();
    expect(mocks.getRunSelection).not.toHaveBeenCalled();
    expect(mocks.getRunUsage).not.toHaveBeenCalled();
    expect(mocks.getSessionTree).not.toHaveBeenCalled();
    expect(mocks.sendProjectRunMessage).not.toHaveBeenCalled();
  });

  it('shows no run data when retained history is denied or returns the wrong run', async () => {
    const { GatewayError } = await import('./api');
    mocks.ensureSession.mockImplementation(async (binding: { projectId: string; runId?: string } | null) =>
      binding === null);
    mocks.getProjectRunHistorySessions.mockRejectedValueOnce(
      new GatewayError(403, { code: 'forbidden' }, 'You do not have permission to read this project.'),
    );
    window.history.replaceState({}, '', '/projects/p1/runs/work-run');
    const first = render(<App />);

    expect(await screen.findByText('You do not have permission to read this project.')).toBeTruthy();
    expect(screen.queryByText('root-1')).toBeNull();
    first.unmount();

    mocks.getProjectRunHistorySessions.mockResolvedValueOnce({
      rootSessionId: 'wrong-root',
      nodes: [{
        identity: { projectId: 'p1', runId: 'other-run', sessionId: 'wrong-root' },
        rootSessionId: 'wrong-root',
        kind: 'coordinator',
        detached: false,
        lifecycle: 'completed',
        executionFence: 1,
        logicalTurnOrdinal: 1,
        stateVersion: 1,
        createdAt: '2026-01-01T00:00:00Z',
      }],
    });
    render(<App />);

    expect(await screen.findByText('The service returned a session tree for a different run.')).toBeTruthy();
    expect(screen.queryByText('wrong-root')).toBeNull();
  });

  it('hides earlier activity results when loading the next page is denied', async () => {
    const { GatewayError } = await import('./api');
    mocks.ensureSession.mockImplementation(async (binding: { projectId: string; runId?: string } | null) =>
      binding === null);
    mocks.replayProjectRunHistoryEvents
      .mockResolvedValueOnce({
        events: [{
          schemaVersion: 1,
          eventVersion: 1,
          eventId: 'event-1',
          identity: { projectId: 'p1', runId: 'work-run', sessionId: 'root-1' },
          position: 1,
          occurredAt: '2026-01-01T00:01:00Z',
          kind: 'addressedMessage',
          payload: {},
          objectReferences: [],
        }],
        nextCursor: 'cursor-2',
        hasMore: true,
      })
      .mockRejectedValueOnce(
        new GatewayError(403, { code: 'forbidden' }, 'Access denied on next page.'),
      );
    window.history.replaceState({}, '', '/projects/p1/runs/work-run?view=activity');
    render(<App />);

    expect(await screen.findByText('A message was recorded.')).toBeTruthy();
    fireEvent.click(screen.getByRole('button', { name: 'Load more' }));

    expect(await screen.findByText('Access denied on next page.')).toBeTruthy();
    expect(screen.queryByText('A message was recorded.')).toBeNull();
    expect(screen.queryByRole('button', { name: 'Load more' })).toBeNull();
  });

  it('ignores a late history response after the route changes', async () => {
    mocks.ensureSession.mockResolvedValue(true);
    let resolveFirst!: (value: unknown) => void;
    mocks.getProjectRunHistorySessions
      .mockImplementationOnce(() => new Promise((resolve) => { resolveFirst = resolve; }))
      .mockResolvedValueOnce({
        rootSessionId: 'root-new',
        nodes: [{
          identity: { projectId: 'p1', runId: 'run-new', sessionId: 'root-new' },
          rootSessionId: 'root-new',
          kind: 'coordinator',
          detached: false,
          lifecycle: 'completed',
          executionFence: 1,
          logicalTurnOrdinal: 1,
          stateVersion: 1,
          createdAt: '2026-01-01T00:00:00Z',
        }],
      });
    window.history.replaceState({}, '', '/projects/p1/runs/run-old/history?view=sessions');
    render(<App />);

    await waitFor(() => expect(mocks.getProjectRunHistorySessions).toHaveBeenCalledTimes(1));
    await act(async () => {
      window.history.pushState({}, '', '/projects/p1/runs/run-new/history?view=sessions');
      window.dispatchEvent(new PopStateEvent('popstate'));
    });

    await screen.findByText('root-new');
    await act(async () => {
      resolveFirst({
        rootSessionId: 'root-old',
        nodes: [{
          identity: { projectId: 'p1', runId: 'run-old', sessionId: 'root-old' },
          rootSessionId: 'root-old',
          kind: 'coordinator',
          detached: false,
          lifecycle: 'completed',
          executionFence: 1,
          logicalTurnOrdinal: 1,
          stateVersion: 1,
          createdAt: '2026-01-01T00:00:00Z',
        }],
      });
    });

    expect(screen.queryByText('root-old')).toBeNull();
    expect(screen.getByText('root-new')).toBeTruthy();
  });

  it('offers View history without inferring archive when a cached live binding fails its live read', async () => {
    const { GatewayError } = await import('./api');
    mocks.binding = { projectId: 'p1', runId: 'r1' };
    mocks.getRunStatus.mockRejectedValue(
      new GatewayError(403, { code: 'forbidden' }, 'The project and run authorization is no longer active.'),
    );
    mocks.getRunSelection.mockRejectedValue(
      new GatewayError(403, { code: 'forbidden' }, 'The project and run authorization is no longer active.'),
    );
    mocks.getRunUsage.mockRejectedValue(
      new GatewayError(403, { code: 'forbidden' }, 'The project and run authorization is no longer active.'),
    );
    window.history.replaceState({}, '', '/projects/p1/runs/r1');
    render(<App />);

    expect(await screen.findByText('The project and run authorization is no longer active.')).toBeTruthy();
    const historyLink = await screen.findByRole('link', { name: 'View history' });
    expect(historyLink.getAttribute('href')).toBe('/projects/p1/runs/r1/history');
    expect(screen.queryByText(/archived|ended/i)).toBeNull();
  });

  it('clears prior activity and pagination on an Activity -> Egress -> Activity round trip', async () => {
    const { GatewayError } = await import('./api');
    mocks.ensureSession.mockResolvedValue(true);
    mocks.getAuthorizationContext.mockResolvedValue({
      contractVersion: 1,
      issuer: 'https://broker.test',
      actorId: 'user-1',
      tenantId: 'tenant-1',
      membershipRevision: 1,
      boundProjectId: 'p1',
      boundRunId: null,
      effectiveAuthority: [],
    });
    let rejectReturnRead!: (reason: unknown) => void;
    mocks.replayProjectRunHistoryEvents
      .mockResolvedValueOnce({
        events: [{
          schemaVersion: 1,
          eventVersion: 1,
          eventId: 'event-1',
          identity: { projectId: 'p1', runId: 'work-run', sessionId: 'root-1' },
          position: 1,
          occurredAt: '2026-01-01T00:01:00Z',
          kind: 'addressedMessage',
          payload: {},
          objectReferences: [],
        }],
        nextCursor: 'cursor-2',
        hasMore: true,
      })
      .mockImplementationOnce(() => new Promise((_resolve, reject) => { rejectReturnRead = reject; }));
    window.history.replaceState({}, '', '/projects/p1/runs/work-run/history?view=activity');
    render(<App />);

    expect(await screen.findByText('A message was recorded.')).toBeTruthy();
    expect(screen.getByRole('button', { name: 'Load more' })).toBeTruthy();

    fireEvent.click(screen.getByRole('tab', { name: 'Egress' }));
    await screen.findByText('Coverage unavailable. This view shows stored records only.');

    fireEvent.click(screen.getByRole('tab', { name: 'Activity' }));
    await waitFor(() => expect(mocks.replayProjectRunHistoryEvents).toHaveBeenCalledTimes(2));
    expect(screen.queryByText('A message was recorded.')).toBeNull();
    expect(screen.queryByRole('button', { name: 'Load more' })).toBeNull();

    await act(async () => {
      rejectReturnRead(new GatewayError(403, { code: 'forbidden' }, 'Access denied after egress.'));
    });
    expect(await screen.findByText('Access denied after egress.')).toBeTruthy();
    expect(screen.queryByText('A message was recorded.')).toBeNull();
    expect(screen.queryByRole('button', { name: 'Load more' })).toBeNull();
  });

  it('preserves saved live ?view=approvals across embedded history tabs until explicit live sign-in', async () => {
    mocks.ensureSession.mockImplementation(async (binding: { projectId: string; runId?: string } | null) =>
      binding === null);
    mocks.getProjectRunHistorySessions.mockResolvedValue({
      rootSessionId: 'root-1',
      nodes: [{
        identity: { projectId: 'p1', runId: 'r1', sessionId: 'root-1' },
        rootSessionId: 'root-1',
        kind: 'coordinator',
        detached: false,
        lifecycle: 'completed',
        executionFence: 1,
        logicalTurnOrdinal: 1,
        stateVersion: 1,
        createdAt: '2026-01-01T00:00:00Z',
      }],
    });
    mocks.replayProjectRunHistoryEvents.mockResolvedValue({
      events: [{
        schemaVersion: 1,
        eventVersion: 1,
        eventId: 'event-1',
        identity: { projectId: 'p1', runId: 'r1', sessionId: 'root-1' },
        position: 1,
        occurredAt: '2026-01-01T00:01:00Z',
        kind: 'addressedMessage',
        payload: {},
        objectReferences: [],
      }],
      nextCursor: null,
      hasMore: false,
    });
    configureRunSnapshots('p1', 'r1');
    mocks.authorize.mockImplementation(async (binding: { projectId: string; runId: string } | null) => {
      if (binding) mocks.binding = binding;
    });
    window.history.replaceState({}, '', '/projects/p1/runs/r1?view=approvals');
    const view = render(<App />);

    await screen.findByText('root-1');
    fireEvent.click(screen.getByRole('tab', { name: 'Activity' }));
    expect(await screen.findByText('A message was recorded.')).toBeTruthy();
    expect(new URLSearchParams(window.location.search).get('view')).toBe('approvals');

    fireEvent.click(screen.getByRole('button', { name: 'Sign in for this project and run' }));
    await waitFor(() => expect(mocks.authorize).toHaveBeenCalledWith({ projectId: 'p1', runId: 'r1' }));
    view.rerender(<App />);
    const approvalsTab = await screen.findByRole('tab', { name: /^Approvals/ });
    expect(approvalsTab.getAttribute('aria-selected')).toBe('true');
  });

  it('uses the shared pager for project-wide discovery', async () => {
    mocks.ensureSession.mockResolvedValue(true);
    mocks.searchProjectKnowledge.mockResolvedValue({
      ...knowledgePage([
        { accessRunId: 'run-a', record: knowledgeRecord('page-record', 'p1', 'agent-a') },
      ]),
      totalCount: 51,
    });
    window.history.replaceState({}, '', '/projects/p1/knowledge');
    render(<App />);

    const pager = await screen.findByRole('navigation', { name: 'Pagination' });
    fireEvent.click(within(pager).getByRole('button', { name: 'Next' }));

    await waitFor(() => expect(mocks.searchProjectKnowledge).toHaveBeenLastCalledWith(
      'broker-token',
      'p1',
      expect.objectContaining({ page: 2, pageSize: 50 }),
      'tenant-1',
    ));
    expect(await screen.findByText(/Page 2 of 2/)).toBeTruthy();
  });

  it('moves to the last valid page when a refresh shrinks project-wide results', async () => {
    mocks.ensureSession.mockResolvedValue(true);
    const searchPages = [
      {
        ...knowledgePage([
          { accessRunId: 'run-a', record: knowledgeRecord('first-page-record', 'p1', 'agent-a') },
        ]),
        totalCount: 51,
      },
      {
        ...knowledgePage([
          { accessRunId: 'run-b', record: knowledgeRecord('second-page-record', 'p1', 'agent-b') },
        ]),
        page: 2,
        totalCount: 51,
      },
      {
        ...knowledgePage([]),
        page: 2,
        totalCount: 3,
      },
      knowledgePage([
        { accessRunId: 'run-a', record: knowledgeRecord('refreshed-record', 'p1', 'agent-a') },
      ]),
    ];
    mocks.searchProjectKnowledge.mockImplementation(async (
      _token: string,
      _projectId: string,
      options: { kind?: string },
    ) => options.kind
      ? knowledgePage([])
      : searchPages.shift() ?? knowledgePage([]));
    window.history.replaceState({}, '', '/projects/p1/knowledge');
    render(<App />);

    const pager = await screen.findByRole('navigation', { name: 'Pagination' });
    await screen.findByRole('heading', { name: 'first-page-record' });
    fireEvent.click(within(pager).getByRole('button', { name: 'Next' }));
    await screen.findByRole('heading', { name: 'second-page-record' });
    fireEvent.click(screen.getByRole('button', { name: 'Refresh' }));

    await screen.findByRole('heading', { name: 'refreshed-record' });
    expect(mocks.searchProjectKnowledge).toHaveBeenLastCalledWith(
      'broker-token',
      'p1',
      expect.objectContaining({ page: 1, pageSize: 50 }),
      'tenant-1',
    );
  });

  it('shows empty, failed, and denied project-wide search states', async () => {
    mocks.ensureSession.mockResolvedValue(true);
    const searchResults = [
      knowledgePage([]),
      new Error('Search unavailable'),
      new GatewayError(403, { code: 'forbidden' }, 'Forbidden'),
    ];
    mocks.searchProjectKnowledge.mockImplementation(async (
      _token: string,
      _projectId: string,
      options: { kind?: string },
    ) => {
      if (options.kind) return knowledgePage([]);
      const result = searchResults.shift() ?? knowledgePage([]);
      if (result instanceof Error) throw result;
      return result;
    });
    window.history.replaceState({}, '', '/projects/p1/knowledge');
    render(<App />);

    expect(await screen.findByText('No project-wide records match this search.')).toBeTruthy();
    fireEvent.click(screen.getByRole('button', { name: 'Refresh' }));
    expect(await screen.findByText(/Search unavailable/)).toBeTruthy();
    fireEvent.click(screen.getByRole('button', { name: 'Refresh' }));
    expect(await screen.findByText('You do not have permission to complete this request.')).toBeTruthy();
    expect(screen.queryByRole('button', { name: 'Sign in for project-wide search' })).toBeNull();
  });

  it('reloads project-wide search results', async () => {
    mocks.ensureSession.mockResolvedValue(true);
    mocks.searchProjectKnowledge.mockResolvedValue(knowledgePage([
      { accessRunId: 'run-a', record: knowledgeRecord('before-refresh', 'p1', 'agent-a') },
    ]));
    window.history.replaceState({}, '', '/projects/p1/knowledge');
    render(<App />);

    await screen.findByRole('heading', { name: 'before-refresh' });
    mocks.searchProjectKnowledge.mockResolvedValue(knowledgePage([
      { accessRunId: 'run-b', record: knowledgeRecord('after-refresh', 'p1', 'agent-b') },
    ]));
    fireEvent.click(screen.getByRole('button', { name: 'Refresh' }));

    await screen.findByRole('heading', { name: 'after-refresh' });
    expect(screen.queryByRole('heading', { name: 'before-refresh' })).toBeNull();
  });

  it('limits Knowledge creation to supported kinds and importance values', async () => {
    mocks.binding = { projectId: 'p1', runId: 'r1' };
    mocks.searchKnowledge.mockResolvedValue(knowledgePage([knowledgeRecord('record-1')]));
    window.history.replaceState({}, '', '/projects/p1/knowledge?runId=r1&agentId=a1');
    render(<App />);

    await screen.findByRole('heading', { name: 'record-1' });
    const createKind = screen.getByLabelText('Knowledge record kind') as HTMLSelectElement;
    expect(Array.from(createKind.options).map((option) => option.value))
      .toEqual(['memory', 'proposal', 'sessionContext']);
    const importance = screen.getByLabelText('Knowledge record importance') as HTMLSelectElement;
    expect(importance.value).toBe('medium');
    expect(Array.from(importance.options).map((option) => option.value)).toEqual(['low', 'medium', 'high']);
  });

  it('corrects an active record with its expected revision and refreshes from Knowledge', async () => {
    mocks.binding = { projectId: 'p1', runId: 'r1' };
    const current = knowledgeRecord('record-1');
    const corrected = {
      ...current,
      content: 'Corrected from the owner',
      revision: 2,
      revisionId: 'record-1-revision-2',
    };
    mocks.searchKnowledge.mockResolvedValueOnce(knowledgePage([current])).mockResolvedValue(knowledgePage([corrected]));
    mocks.updateKnowledgeRecord.mockResolvedValue({
      status: 'updated',
      record: corrected,
      currentRevision: 2,
      isDuplicate: false,
    });
    window.history.replaceState({}, '', '/projects/p1/knowledge?runId=r1&agentId=a1');
    render(<App />);

    await screen.findByRole('heading', { name: 'record-1' });
    fireEvent.click(screen.getByRole('button', { name: 'Correct record' }));
    fireEvent.change(screen.getByLabelText('Correction content'), { target: { value: 'Corrected from the owner' } });
    fireEvent.change(screen.getByLabelText('Correction reason'), { target: { value: 'Fix inaccurate note' } });
    fireEvent.click(screen.getByRole('button', { name: 'Save correction' }));

    await screen.findByText('Corrected from the owner');
    expect(mocks.updateKnowledgeRecord).toHaveBeenCalledWith(
      'broker-token',
      'p1',
      'r1',
      'a1',
      'record-1',
      1,
      expect.objectContaining({
        content: 'Corrected from the owner',
        importance: 'medium',
        state: 'active',
        reason: 'Fix inaccurate note',
      }),
      expect.any(String),
      'tenant-1',
    );
    expect(mocks.searchKnowledge).toHaveBeenCalledTimes(2);
    expect(mocks.searchKnowledge).toHaveBeenLastCalledWith(
      'broker-token',
      'p1',
      'r1',
      'a1',
      expect.objectContaining({ page: 1, pageSize: 50 }),
      'tenant-1',
    );
  });

  it('rejects a correction response containing a record outside the exact project and agent scope', async () => {
    mocks.binding = { projectId: 'p1', runId: 'r1' };
    const current = knowledgeRecord('record-1');
    mocks.searchKnowledge.mockResolvedValue(knowledgePage([current]));
    mocks.updateKnowledgeRecord.mockResolvedValue({
      status: 'updated',
      record: knowledgeRecord('foreign-record', 'p2', 'a2'),
      currentRevision: 2,
      isDuplicate: false,
    });
    window.history.replaceState({}, '', '/projects/p1/knowledge?runId=r1&agentId=a1');
    render(<App />);

    await screen.findByRole('heading', { name: 'record-1' });
    fireEvent.click(screen.getByRole('button', { name: 'Correct record' }));
    fireEvent.click(screen.getByRole('button', { name: 'Save correction' }));

    await screen.findByText('Knowledge returned a mutation record outside the exact project and agent scope.');
    expect(screen.queryByRole('heading', { name: 'foreign-record' })).toBeNull();
    expect(mocks.searchKnowledge).toHaveBeenCalledOnce();
  });

  it('inspects revision history and restores a historical revision using the current CAS revision', async () => {
    mocks.binding = { projectId: 'p1', runId: 'r1' };
    const current = {
      ...knowledgeRecord('record-1'),
      revision: 2,
      revisionId: 'record-1-revision-2',
    };
    const restored = {
      ...current,
      content: 'Restored by the owner',
      revision: 3,
      revisionId: 'record-1-revision-3',
    };
    mocks.searchKnowledge.mockResolvedValueOnce(knowledgePage([current])).mockResolvedValue(knowledgePage([restored]));
    mocks.readKnowledgeRevisions.mockResolvedValue({
      items: [
        knowledgeRevision('record-1', 1, 'Earlier version'),
        knowledgeRevision('record-1', 2, 'Current version'),
      ],
      totalCount: 2,
      page: 1,
      pageSize: 50,
    });
    mocks.restoreKnowledgeRecord.mockResolvedValue({
      status: 'updated',
      record: restored,
      currentRevision: 3,
      isDuplicate: false,
    });
    window.history.replaceState({}, '', '/projects/p1/knowledge?runId=r1&agentId=a1');
    render(<App />);

    await screen.findByRole('heading', { name: 'record-1' });
    fireEvent.click(screen.getByRole('button', { name: 'View revision history' }));
    await screen.findByText('Earlier version');
    expect(mocks.readKnowledgeRevisions).toHaveBeenCalledWith(
      'broker-token',
      'p1',
      'r1',
      'a1',
      'record-1',
      { page: 1, pageSize: 50 },
      'tenant-1',
    );

    fireEvent.click(screen.getByRole('button', { name: 'Restore revision 1' }));
    await screen.findByText('Restored by the owner');
    expect(mocks.restoreKnowledgeRecord).toHaveBeenCalledWith(
      'broker-token',
      'p1',
      'r1',
      'a1',
      'record-1',
      2,
      1,
      null,
      expect.any(String),
      'tenant-1',
    );
    expect(mocks.searchKnowledge).toHaveBeenCalledTimes(2);
  });

  it('does not display a late revision response under another record', async () => {
    mocks.binding = { projectId: 'p1', runId: 'r1' };
    mocks.searchKnowledge.mockResolvedValue(knowledgePage([
      knowledgeRecord('record-a'),
      knowledgeRecord('record-b'),
    ]));
    const lateFirstHistory = deferred<{
      items: ReturnType<typeof knowledgeRevision>[];
      totalCount: number;
      page: number;
      pageSize: number;
    }>();
    mocks.readKnowledgeRevisions.mockImplementation((
      _token: string,
      _projectId: string,
      _runId: string,
      _agentId: string,
      recordId: string,
    ) => recordId === 'record-a'
      ? lateFirstHistory.promise
      : Promise.resolve({
        items: [knowledgeRevision('record-b', 1, 'History for record B')],
        totalCount: 1,
        page: 1,
        pageSize: 50,
      }));
    window.history.replaceState({}, '', '/projects/p1/knowledge?runId=r1&agentId=a1');
    render(<App />);

    await screen.findByRole('heading', { name: 'record-a' });
    fireEvent.click(screen.getAllByRole('button', { name: 'View revision history' })[0]);
    fireEvent.click(screen.getByRole('button', { name: 'View revision history' }));
    await screen.findByText('History for record B');
    expect(screen.queryByText('History for record A')).toBeNull();

    await act(async () => {
      lateFirstHistory.resolve({
        items: [knowledgeRevision('record-a', 1, 'History for record A')],
        totalCount: 1,
        page: 1,
        pageSize: 50,
      });
    });
    expect(screen.getByText('History for record B')).toBeTruthy();
    expect(screen.queryByText('History for record A')).toBeNull();
  });

  it('approves an Active Pending Decision with its expected revision and refreshes owner state', async () => {
    mocks.binding = { projectId: 'p1', runId: 'r1' };
    const decision = {
      ...knowledgeRecord('decision-1'),
      kind: 'decision' as const,
      trustState: 'pending' as const,
    };
    const approved = {
      ...decision,
      revision: 2,
      revisionId: 'decision-1-revision-2',
      trustState: 'approved' as const,
    };
    mocks.searchKnowledge.mockResolvedValueOnce(knowledgePage([decision])).mockResolvedValue(knowledgePage([approved]));
    mocks.approveKnowledgeDecision.mockResolvedValue({
      status: 'updated',
      record: approved,
      currentRevision: 2,
      isDuplicate: false,
    });
    window.history.replaceState({}, '', '/projects/p1/knowledge?runId=r1&agentId=a1');
    render(<App />);

    await screen.findByRole('heading', { name: 'decision-1' });
    expect(screen.queryByRole('button', { name: 'Correct record' })).toBeNull();
    expect(screen.queryByRole('button', { name: 'Archive record' })).toBeNull();
    fireEvent.click(screen.getByRole('button', { name: 'Approve Decision' }));
    await screen.findByText(/trust: approved/);
    expect(mocks.approveKnowledgeDecision).toHaveBeenCalledWith(
      'broker-token',
      'p1',
      'r1',
      'a1',
      'decision-1',
      1,
      null,
      expect.any(String),
      'tenant-1',
    );
    expect(mocks.searchKnowledge).toHaveBeenCalledTimes(2);
  });

  it('supersedes an Active Decision with another scoped Decision using the current revision', async () => {
    mocks.binding = { projectId: 'p1', runId: 'r1' };
    const current = {
      ...knowledgeRecord('decision-1'),
      kind: 'decision' as const,
      revision: 4,
      revisionId: 'decision-1-revision-4',
    };
    const replacement = {
      ...knowledgeRecord('decision-2'),
      kind: 'decision' as const,
    };
    const superseded = {
      ...current,
      state: 'superseded' as const,
      revision: 5,
      revisionId: 'decision-1-revision-5',
      supersededByRecordId: replacement.recordId,
    };
    mocks.searchKnowledge
      .mockResolvedValueOnce(knowledgePage([current, replacement]))
      .mockResolvedValue(knowledgePage([superseded, replacement]));
    mocks.updateKnowledgeRecord.mockResolvedValue({
      status: 'updated',
      record: superseded,
      currentRevision: 5,
      isDuplicate: false,
    });
    window.history.replaceState({}, '', '/projects/p1/knowledge?runId=r1&agentId=a1');
    render(<App />);

    await screen.findByRole('heading', { name: 'decision-1' });
    fireEvent.change(screen.getByLabelText('Replacement Decision for decision-1'), {
      target: { value: 'decision-2' },
    });
    const decisionCard = screen.getByRole('heading', { name: 'decision-1' }).closest('article');
    if (!decisionCard) throw new Error('Decision record card was not rendered.');
    fireEvent.click(within(decisionCard).getByRole('button', { name: 'Supersede with selected Decision' }));

    await screen.findByText('Superseded by Decision decision-2.');
    expect(mocks.updateKnowledgeRecord).toHaveBeenCalledWith(
      'broker-token',
      'p1',
      'r1',
      'a1',
      'decision-1',
      4,
      expect.objectContaining({
        state: 'superseded',
        supersededByRecordId: 'decision-2',
      }),
      expect.any(String),
      'tenant-1',
    );
    expect(mocks.searchKnowledge).toHaveBeenCalledTimes(2);
  });

  it('exports a versioned bundle only for the selected exact scope', async () => {
    mocks.binding = { projectId: 'p1', runId: 'r1' };
    mocks.searchKnowledge.mockResolvedValue(knowledgePage([]));
    mocks.exportKnowledgeRecords.mockResolvedValue(knowledgeTransferBundle());
    window.history.replaceState({}, '', '/projects/p1/knowledge?runId=r1&agentId=a1');
    render(<App />);

    await screen.findByText('No matching records.');
    expect(screen.getByText(/The current run is included in each request/)).toBeTruthy();
    expect(screen.queryByText(/Gateway request/)).toBeNull();
    fireEvent.click(screen.getByRole('button', { name: 'Export scoped Knowledge' }));
    await screen.findByLabelText('Exported Knowledge bundle');

    expect(mocks.exportKnowledgeRecords).toHaveBeenCalledWith(
      'broker-token',
      'p1',
      'r1',
      'a1',
      'tenant-1',
    );
    const createObjectUrl = vi.spyOn(URL, 'createObjectURL').mockReturnValue('blob:knowledge-export');
    const revokeObjectUrl = vi.spyOn(URL, 'revokeObjectURL').mockImplementation(() => {});
    const anchorClick = vi.spyOn(HTMLAnchorElement.prototype, 'click').mockImplementation(() => {});
    try {
      fireEvent.click(screen.getByRole('button', { name: 'Download versioned bundle' }));
      expect(createObjectUrl).toHaveBeenCalledWith(expect.any(Blob));
      expect(anchorClick).toHaveBeenCalledOnce();
      await waitFor(() => expect(revokeObjectUrl).toHaveBeenCalledWith('blob:knowledge-export'));
    } finally {
      createObjectUrl.mockRestore();
      revokeObjectUrl.mockRestore();
      anchorClick.mockRestore();
    }
  });

  it('rejects an exported bundle that contains records outside the selected scope', async () => {
    mocks.binding = { projectId: 'p1', runId: 'r1' };
    mocks.searchKnowledge.mockResolvedValue(knowledgePage([]));
    mocks.exportKnowledgeRecords.mockResolvedValue(knowledgeTransferBundle('other-project', 'a1'));
    window.history.replaceState({}, '', '/projects/p1/knowledge?runId=r1&agentId=a1');
    render(<App />);

    await screen.findByText('No matching records.');
    fireEvent.click(screen.getByRole('button', { name: 'Export scoped Knowledge' }));
    await screen.findByText('Knowledge transfer bundle is outside the exact project, run, and agent scope.');
    expect(screen.queryByLabelText('Exported Knowledge bundle')).toBeNull();
  });

  it('requires explicit import confirmation and imports a versioned bundle before refreshing owner state', async () => {
    mocks.binding = { projectId: 'p1', runId: 'r1' };
    mocks.searchKnowledge.mockResolvedValue(knowledgePage([]));
    mocks.importKnowledgeRecords.mockResolvedValue({
      records: [knowledgeRecord('imported-record')],
      isDuplicate: false,
    });
    window.history.replaceState({}, '', '/projects/p1/knowledge?runId=r1&agentId=a1');
    render(<App />);

    await screen.findByText('No matching records.');
    fireEvent.change(screen.getByLabelText('Versioned Knowledge bundle JSON'), {
      target: { value: JSON.stringify(knowledgeTransferBundle()) },
    });
    const importButton = screen.getByRole('button', { name: 'Import scoped Knowledge' });
    expect((importButton as HTMLButtonElement).disabled).toBe(true);
    fireEvent.click(screen.getByRole('checkbox', { name: /I confirm this versioned bundle/ }));
    expect((importButton as HTMLButtonElement).disabled).toBe(false);
    fireEvent.click(importButton);

    await waitFor(() => expect(mocks.importKnowledgeRecords).toHaveBeenCalledOnce());
    expect(mocks.importKnowledgeRecords).toHaveBeenCalledWith(
      'broker-token',
      'p1',
      'r1',
      'a1',
      knowledgeTransferBundle(),
      expect.any(String),
      'tenant-1',
    );
    await waitFor(() => expect(mocks.searchKnowledge).toHaveBeenCalledTimes(2));
  });

  it('rejects an import bundle whose project scope does not match before submission', async () => {
    mocks.binding = { projectId: 'p1', runId: 'r1' };
    mocks.searchKnowledge.mockResolvedValue(knowledgePage([]));
    window.history.replaceState({}, '', '/projects/p1/knowledge?runId=r1&agentId=a1');
    render(<App />);

    await screen.findByText('No matching records.');
    fireEvent.change(screen.getByLabelText('Versioned Knowledge bundle JSON'), {
      target: { value: JSON.stringify(knowledgeTransferBundle('p2', 'a1')) },
    });
    fireEvent.click(screen.getByRole('checkbox', { name: /I confirm this versioned bundle/ }));
    fireEvent.click(screen.getByRole('button', { name: 'Import scoped Knowledge' }));

    await screen.findByText('Knowledge transfer bundle is outside the exact project, run, and agent scope.');
    expect(mocks.importKnowledgeRecords).not.toHaveBeenCalled();
  });

  it('hides records outside the selected scope in an import response', async () => {
    mocks.binding = { projectId: 'p1', runId: 'r1' };
    mocks.searchKnowledge.mockResolvedValue(knowledgePage([]));
    mocks.importKnowledgeRecords.mockResolvedValue({
      records: [knowledgeRecord('foreign-record', 'p2', 'a2')],
      isDuplicate: false,
    });
    window.history.replaceState({}, '', '/projects/p1/knowledge?runId=r1&agentId=a1');
    render(<App />);

    await screen.findByText('No matching records.');
    fireEvent.change(screen.getByLabelText('Versioned Knowledge bundle JSON'), {
      target: { value: JSON.stringify(knowledgeTransferBundle()) },
    });
    fireEvent.click(screen.getByRole('checkbox', { name: /I confirm this versioned bundle/ }));
    fireEvent.click(screen.getByRole('button', { name: 'Import scoped Knowledge' }));

    await screen.findByText('Knowledge returned records outside the exact project and agent scope.');
    expect(mocks.searchKnowledge).toHaveBeenCalledOnce();
    expect(screen.queryByRole('heading', { name: 'foreign-record' })).toBeNull();
  });

  it('rejects import input larger than the 1 MiB limit before submission', async () => {
    mocks.binding = { projectId: 'p1', runId: 'r1' };
    mocks.searchKnowledge.mockResolvedValue(knowledgePage([]));
    window.history.replaceState({}, '', '/projects/p1/knowledge?runId=r1&agentId=a1');
    render(<App />);

    await screen.findByText('No matching records.');
    fireEvent.change(screen.getByLabelText('Versioned Knowledge bundle JSON'), {
      target: { value: `${JSON.stringify(knowledgeTransferBundle())}${' '.repeat(1024 * 1024 + 1)}` },
    });
    fireEvent.click(screen.getByRole('checkbox', { name: /I confirm this versioned bundle/ }));
    fireEvent.click(screen.getByRole('button', { name: 'Import scoped Knowledge' }));

    await screen.findByText('The Knowledge import bundle exceeds the 1 MiB transfer limit.');
    expect(mocks.importKnowledgeRecords).not.toHaveBeenCalled();
  });

  it('hides Knowledge search results returned for another project or agent', async () => {
    mocks.binding = { projectId: 'p1', runId: 'r1' };
    mocks.searchKnowledge.mockResolvedValue(knowledgePage([
      knowledgeRecord('valid-record'),
      knowledgeRecord('foreign-record', 'p2', 'a2'),
    ]));
    window.history.replaceState({}, '', '/projects/p1/knowledge?runId=r1&agentId=a1');
    render(<App />);

    await screen.findByText('Knowledge returned records outside the exact project and agent scope.');
    expect(screen.queryByRole('heading', { name: 'valid-record' })).toBeNull();
    expect(screen.queryByRole('heading', { name: 'foreign-record' })).toBeNull();
  });

  it('serves /platform-settings with provider controls and the existing component report', async () => {
    window.history.replaceState({}, '', '/platform-settings');
    render(<App />);

    expect(await screen.findByRole('heading', { name: 'Platform settings' })).toBeTruthy();
    expect(await screen.findByRole('heading', { name: 'Model providers' })).toBeTruthy();
    expect(await screen.findByRole('heading', { name: 'Platform components' })).toBeTruthy();
    expect(await screen.findByRole('heading', { name: 'Platform-wide provider host requests' })).toBeTruthy();
    expect(await screen.findByText('No provider host requests were returned.')).toBeTruthy();
    await waitFor(() => expect(mocks.listPlatformByokProviderDrafts).toHaveBeenCalled());
  });

  it('blocks platform provider access while the active session is project-bound', async () => {
    mocks.binding = { projectId: 'p1', runId: 'r1' };
    window.history.replaceState({}, '', '/platform-settings');
    render(<App />);

    expect(await screen.findByText(/Switch to a platform sign-in before managing providers/)).toBeTruthy();
    expect(mocks.listPlatformByokProviderDrafts).not.toHaveBeenCalled();
    expect(mocks.listPlatformEgressDestinations).not.toHaveBeenCalled();
  });

  it('keeps the Platform Settings report visible when provider access returns 403', async () => {
    mocks.listPlatformByokProviderDrafts.mockRejectedValue(
      new GatewayError(403, { code: 'forbidden' }, 'Forbidden'));
    window.history.replaceState({}, '', '/platform-settings');
    render(<App />);

    expect(await screen.findByText(/rest of Platform Settings remains available/)).toBeTruthy();
    expect(await screen.findByRole('heading', { name: 'Platform components' })).toBeTruthy();
  });

  it('does not upload a platform key after the route session changes during metadata save', async () => {
    mocks.createPlatformByokProviderDraft.mockImplementationOnce(async () => {
      mocks.sessionActive = false;
      return {
        id: 'provider-2', name: 'New', type: 'openai',
        base_url: 'https://api.example.test/v1', model: 'model-2',
        wire_api: 'responses', azure_api_version: null, reasoning_efforts: [],
        prompt_capacity_tokens: null, rate_card_id: 'card-2', rate_card_version: '1',
        scope: 'platform', projectId: null, state: 'Draft', revision: 1,
        configurationHash: 'hash', is_active: false, hasCredential: false,
      };
    });
    window.history.replaceState({}, '', '/platform-settings');
    render(<App />);
    await screen.findByRole('heading', { name: 'Model providers' });
    await waitFor(() => expect(mocks.listPlatformByokProviderDrafts).toHaveBeenCalledOnce());
    fireEvent.click(screen.getByRole('button', { name: 'Add provider' }));
    fireEvent.click(screen.getByRole('button', { name: /Custom endpoint/ }));
    fireEvent.change(screen.getByLabelText('Display name'), { target: { value: 'New' } });
    fireEvent.change(screen.getByLabelText('Base URL'), { target: { value: 'https://api.example.test/v1' } });
    fireEvent.change(screen.getByLabelText('Model or deployment'), { target: { value: 'model-2' } });
    fireEvent.click(screen.getByLabelText('Use a saved rate card'));
    fireEvent.change(screen.getByLabelText('Rate-card ID'), { target: { value: 'card-2' } });
    fireEvent.change(screen.getByLabelText('Rate-card version'), { target: { value: '1' } });
    fireEvent.change(screen.getByLabelText('API key'), { target: { value: 'secret-key' } });
    fireEvent.click(screen.getByRole('button', { name: 'Save provider' }));

    await waitFor(() => expect(mocks.createPlatformByokProviderDraft).toHaveBeenCalledOnce());
    expect(mocks.setPlatformByokProviderCredential).not.toHaveBeenCalled();
  });

});
