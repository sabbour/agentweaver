import {
  createContext,
  useCallback,
  useContext,
  useEffect,
  useLayoutEffect,
  useMemo,
  useRef,
  useState,
} from 'react';
import type { ReactNode } from 'react';
import { useLocation, useNavigate } from 'react-router-dom';
import { GatewayError } from './api';
import { useAuth } from './AuthContext';
import type {
  PlatformPolicyIdentity,
  PlatformPolicyRefreshResult,
  ProjectPolicyAccess,
} from './AuthContext';
import type { ProjectSummary } from './contracts';
import {
  buildPlatformPolicySavedRevisionExportDocument,
  buildPlatformPolicyValidationArtifact,
  buildPlatformPolicyValidationRequestDocument,
  createPlatformPolicyTextBuffer,
  parsePlatformPolicyValidationRequestFile,
  PLATFORM_POLICY_SCOPE_ID,
} from './platformPolicyContracts';
import type {
  PlatformPolicyTextBuffer,
  PlatformPolicyValidationResult,
  PlatformPolicyRevisionPage,
  PlatformPolicyRevisionReadResult,
  PlatformPolicyRevisionSummary,
  ProjectPolicyReadResult,
  ProjectPolicyScopePage,
  ProjectPolicyScopeSummary,
} from './platformPolicyContracts';

type PolicyPageStatus = 'idle' | 'checking' | 'needsTenant' | 'ready' | 'denied' | 'unavailable';
export type PolicyScope = 'platform' | 'project';

interface PolicyRevisionSelection {
  policyId: string;
  snapshotRevision: number;
  revision: PlatformPolicyRevisionSummary;
}

interface PlatformPolicyDraftFile {
  id: number;
  relativePath: string;
  content: PlatformPolicyTextBuffer;
}

type RetryRead =
  | { kind: 'revision'; selection: PolicyRevisionSelection }
  | { kind: 'continuation'; cursor: string; previousPage: PlatformPolicyRevisionPage }
  | { kind: 'project-current'; selection: ProjectPolicyScopeSummary; hadDetail: boolean };

interface ExpectedRefreshChange {
  previousAuthSessionGeneration: number;
  previousUnboundSessionGeneration: number;
  authSessionGeneration: number;
  unboundSessionGeneration: number;
  tenantId: string;
  issuer: string | null;
  actorId: string | null;
  contextTenantId: string | null;
}

export interface PlatformPoliciesControllerValue {
  scope: PolicyScope;
  setScope: (scope: PolicyScope) => void;
  tenantId: string;
  setTenantId: (tenantId: string) => void;
  projectId: string;
  setProjectId: (projectId: string) => void;
  projects: ProjectSummary[];
  status: PolicyPageStatus;
  authorized: boolean;
  canAuthor: boolean;
  platformNavigationAuthorized: boolean;
  history: PlatformPolicyRevisionPage | null;
  historyLoading: boolean;
  historyError: string | null;
  detail: PlatformPolicyRevisionReadResult | null;
  detailLoading: boolean;
  detailError: string | null;
  projectPolicyRows: ProjectPolicyScopeSummary[];
  projectPolicySelection: ProjectPolicyScopeSummary | null;
  projectDetail: ProjectPolicyReadResult | null;
  savedRevisionDownloadLoading: boolean;
  savedRevisionDownloadError: string | null;
  draftManifest: PlatformPolicyTextBuffer;
  draftFiles: PlatformPolicyDraftFile[];
  draftGeneration: number;
  draftError: string | null;
  validation: PlatformPolicyValidationResult | null;
  validationLoading: boolean;
  retry: () => void;
  viewRevision: (revision: PlatformPolicyRevisionSummary) => void;
  viewProjectPolicy: (policy: ProjectPolicyScopeSummary) => void;
  setDraftManifest: (buffer: PlatformPolicyTextBuffer) => void;
  addDraftFile: () => void;
  removeDraftFile: (id: number) => void;
  setDraftFilePath: (id: number, value: string) => void;
  setDraftFileContent: (id: number, content: PlatformPolicyTextBuffer) => void;
  importDraft: (file: File) => Promise<void>;
  loadDraftFromSavedSource: () => void;
  downloadDraft: () => void;
  downloadSavedRevision: () => void;
  validateDraft: () => void;
  loadMore: () => void;
}

const PlatformPoliciesControllerContext = createContext<PlatformPoliciesControllerValue | null>(null);

function sameIdentity(left: PlatformPolicyIdentity, right: PlatformPolicyIdentity): boolean {
  return left.issuer === right.issuer &&
    left.actorId === right.actorId &&
    left.tenantId === right.tenantId;
}

function sameLineage(left: PlatformPolicyRevisionPage, right: PlatformPolicyRevisionPage): boolean {
  return left.scopeType === right.scopeType &&
    left.scopeId === right.scopeId &&
    left.policyId === right.policyId &&
    left.snapshotRevision === right.snapshotRevision;
}

function isGateway401(reason: unknown): reason is GatewayError {
  return reason instanceof GatewayError &&
    reason.status === 401 &&
    (reason.code === 'platform_policy_request_failed' ||
     reason.code === 'unauthenticated');
}

function validateFirstPage(page: PlatformPolicyRevisionPage): void {
  if (page.scopeType !== 'platform' ||
      page.scopeId !== PLATFORM_POLICY_SCOPE_ID ||
      ((page.policyId === null) !== (page.snapshotRevision === null)))
    throw new Error('The saved Platform Policy snapshot is unavailable.');
  if (page.policyId === null) {
    if (page.items.length !== 0 || page.nextCursor !== null)
      throw new Error('The saved Platform Policy snapshot is unavailable.');
    return;
  }
  if (page.snapshotRevision === null ||
      !page.items.some((item) => item.revision === page.snapshotRevision))
    throw new Error('The saved Platform Policy snapshot is unavailable.');
}

function verifyRevision(
  result: PlatformPolicyRevisionReadResult,
  selection: PolicyRevisionSelection,
): void {
  if (result.scopeType !== 'platform' ||
      result.scopeId !== PLATFORM_POLICY_SCOPE_ID ||
      result.policyId !== selection.policyId ||
      result.revision !== selection.revision.revision ||
      result.contentSha256 !== selection.revision.contentSha256 ||
      result.artifact.contentSha256 !== selection.revision.contentSha256 ||
      result.createdAt !== selection.revision.createdAt)
    throw new Error('The selected Platform Policy revision is unavailable.');
}

function safeFailure(reason: unknown): { status: PolicyPageStatus; message: string } {
  if (reason instanceof GatewayError && reason.status === 403)
    return { status: 'denied', message: 'You do not have permission to access Platform Policies.' };
  return { status: 'unavailable', message: 'Platform Policies could not load. Try again.' };
}

export function PlatformPoliciesControllerProvider({ children }: { children: ReactNode }) {
  const auth = useAuth();
  const {
    establishPlatformPolicyAccess,
    getPlatformPolicyRevisionHistory,
    readPlatformPolicyRevision,
    validatePlatformPolicyArtifact,
    establishProjectPolicyAccess,
    listProjectNativeAcsPolicies,
    readProjectNativeAcsPolicy,
    validateProjectPolicyArtifact,
    refreshPlatformPolicySession,
  } = auth;
  const location = useLocation();
  const navigate = useNavigate();
  const initialSearch = new URLSearchParams(location.search);
  const initialProjectScope = location.pathname === '/policies' &&
    initialSearch.get('scope') === 'project';
  const [scope, setScopeState] = useState<PolicyScope>(initialProjectScope ? 'project' : 'platform');
  const [tenantId, setTenantIdState] = useState(auth.authorizationContext?.tenantId ?? '');
  const [projectId, setProjectIdState] = useState(initialProjectScope
    ? initialSearch.get('projectId')?.trim() ?? ''
    : '');
  const [projects, setProjects] = useState<ProjectSummary[]>([]);
  const [status, setStatus] = useState<PolicyPageStatus>('idle');
  const [authorized, setAuthorizedState] = useState(false);
  const [canAuthor, setCanAuthor] = useState(false);
  const [platformNavigationAuthorized, setPlatformNavigationAuthorized] = useState(false);
  const [history, setHistoryState] = useState<PlatformPolicyRevisionPage | null>(null);
  const [historyLoading, setHistoryLoading] = useState(false);
  const [historyError, setHistoryError] = useState<string | null>(null);
  const [detail, setDetailState] = useState<PlatformPolicyRevisionReadResult | null>(null);
  const [detailLoading, setDetailLoadingState] = useState(false);
  const [detailError, setDetailErrorState] = useState<string | null>(null);
  const [projectPolicyRows, setProjectPolicyRows] = useState<ProjectPolicyScopeSummary[]>([]);
  const [projectPolicySelection, setProjectPolicySelection] =
    useState<ProjectPolicyScopeSummary | null>(null);
  const [projectDetail, setProjectDetail] = useState<ProjectPolicyReadResult | null>(null);
  const [savedRevisionDownloadLoading, setSavedRevisionDownloadLoading] = useState(false);
  const [savedRevisionDownloadError, setSavedRevisionDownloadError] = useState<string | null>(null);
  const [draftManifest, setDraftManifestState] = useState(() => createPlatformPolicyTextBuffer(''));
  const [draftFiles, setDraftFiles] = useState<PlatformPolicyDraftFile[]>([]);
  const [draftGeneration, setDraftGeneration] = useState(0);
  const [draftError, setDraftError] = useState<string | null>(null);
  const [validation, setValidation] = useState<PlatformPolicyValidationResult | null>(null);
  const [validationLoading, setValidationLoading] = useState(false);
  const [visible, setVisible] = useState(() => document.visibilityState !== 'hidden');
  const requestGenerationRef = useRef(0);
  const validationGenerationRef = useRef(0);
  const importGenerationRef = useRef(0);
  const downloadGenerationRef = useRef(0);
  const exportGenerationRef = useRef(0);
  const validationControllerRef = useRef<AbortController | null>(null);
  const exportControllerRef = useRef<AbortController | null>(null);
  const activeRunCheckControllerRef = useRef<AbortController | null>(null);
  const runCheckWaitersRef = useRef<Set<() => void>>(new Set());
  const draftFileIdRef = useRef(0);
  const identityEpochRef = useRef(0);
  const currentRequestRef = useRef<AbortController | null>(null);
  const policyIdentityRef = useRef<PlatformPolicyIdentity | null>(null);
  const revisionSelectionRef = useRef<PolicyRevisionSelection | null>(null);
  const draftIdentityRef = useRef<PlatformPolicyIdentity | null>(null);
  const draftScopeRef = useRef<PolicyScope | null>(null);
  const draftProjectRef = useRef<string | null>(null);
  const draftAuthSessionEpochRef = useRef<number | null>(null);
  const historyRef = useRef<PlatformPolicyRevisionPage | null>(null);
  const detailRef = useRef<PlatformPolicyRevisionReadResult | null>(null);
  const detailLoadingRef = useRef(false);
  const detailErrorRef = useRef<string | null>(null);
  const tenantRef = useRef(tenantId);
  const scopeRef = useRef<PolicyScope>(scope);
  const projectRef = useRef(projectId);
  const canAuthorRef = useRef(false);
  const projectSelectionRef = useRef<ProjectPolicyScopeSummary | null>(null);
  const projectDetailRef = useRef<ProjectPolicyReadResult | null>(null);
  const tenantWasSelectedRef = useRef(false);
  const authorizedRef = useRef(false);
  const statusRef = useRef(status);
  const draftGenerationRef = useRef(0);
  const lastAuthSignatureRef = useRef('');
  const expectedRefreshChangeRef = useRef<ExpectedRefreshChange | null>(null);
  const latestAuthRef = useRef(auth);
  const lastActiveContextTenantRef = useRef(auth.authorizationContext?.tenantId ?? null);
  const lastActiveContextSessionGenerationRef = useRef(auth.authSessionGeneration);
  const routePathRef = useRef(location.pathname);
  const routeSearchRef = useRef(location.search);
  const focusAfterHideRef = useRef(false);
  const runCheckRef = useRef<((
    requestedTenant: string,
    expectedIdentity?: PlatformPolicyIdentity | null,
    retryCount?: number,
    retryRead?: RetryRead,
  ) => Promise<void>) | null>(null);

  const notifyRunCheckWaiters = useCallback(() => {
    for (const notify of [...runCheckWaitersRef.current])
      notify();
  }, []);

  useLayoutEffect(() => {
    if (latestAuthRef.current !== auth ||
        routePathRef.current !== location.pathname ||
        routeSearchRef.current !== location.search)
      downloadGenerationRef.current += 1;
    if (routePathRef.current !== location.pathname ||
        routeSearchRef.current !== location.search) {
      exportGenerationRef.current += 1;
      exportControllerRef.current?.abort();
      exportControllerRef.current = null;
      notifyRunCheckWaiters();
    }
    latestAuthRef.current = auth;
    routePathRef.current = location.pathname;
    routeSearchRef.current = location.search;
  }, [auth, location.pathname, location.search, notifyRunCheckWaiters]);

  useEffect(() => () => {
    downloadGenerationRef.current += 1;
    exportGenerationRef.current += 1;
    exportControllerRef.current?.abort();
    exportControllerRef.current = null;
    notifyRunCheckWaiters();
  }, [notifyRunCheckWaiters]);

  const capturePolicyLinkFocus = useCallback(() => {
    const activeElement = document.activeElement;
    if ((activeElement instanceof HTMLAnchorElement &&
         activeElement.getAttribute('href') === '/policies' &&
         activeElement.closest('nav[aria-label="Primary navigation"]')) ||
        (activeElement instanceof HTMLElement &&
         (activeElement.closest('[data-platform-policy-comparison]') ||
          activeElement.closest('[data-platform-policy-compare]') ||
          activeElement.closest('[data-platform-policy-diagnostic-navigation]') ||
          activeElement.closest('[data-project-skill-trust-form]'))))
      focusAfterHideRef.current = true;
  }, []);

  const setAuthorized = useCallback((value: boolean) => {
    if (!value) capturePolicyLinkFocus();
    authorizedRef.current = value;
    setAuthorizedState(value);
  }, [capturePolicyLinkFocus]);

  const setHistory = useCallback((value: PlatformPolicyRevisionPage | null) => {
    historyRef.current = value;
    setHistoryState(value);
  }, []);

  const setDetail = useCallback((value: PlatformPolicyRevisionReadResult | null) => {
    detailRef.current = value;
    setDetailState(value);
  }, []);

  const setDetailLoading = useCallback((value: boolean) => {
    detailLoadingRef.current = value;
    setDetailLoadingState(value);
    if (!value) notifyRunCheckWaiters();
  }, [notifyRunCheckWaiters]);

  const setDetailError = useCallback((value: string | null) => {
    detailErrorRef.current = value;
    setDetailErrorState(value);
    if (value !== null) notifyRunCheckWaiters();
  }, [notifyRunCheckWaiters]);

  const setPageStatus = useCallback((value: PolicyPageStatus) => {
    statusRef.current = value;
    setStatus(value);
    if (value !== 'checking') notifyRunCheckWaiters();
  }, [notifyRunCheckWaiters]);

  const bindDraftToCurrentIdentity = useCallback(() => {
    if (policyIdentityRef.current) {
      draftIdentityRef.current = policyIdentityRef.current;
      draftScopeRef.current = scopeRef.current;
      draftProjectRef.current = scopeRef.current === 'project' ? projectRef.current : null;
      draftAuthSessionEpochRef.current = scopeRef.current === 'project'
        ? latestAuthRef.current.authSessionEpoch
        : null;
    }
  }, []);

  const invalidateDraftComparison = useCallback(() => {
    const generation = draftGenerationRef.current + 1;
    draftGenerationRef.current = generation;
    setDraftGeneration(generation);
  }, []);

  const clearDraftValidation = useCallback((
    preserveError = false,
    canceledMessage?: string,
  ) => {
    const wasValidating = validationControllerRef.current !== null;
    validationGenerationRef.current += 1;
    validationControllerRef.current?.abort();
    validationControllerRef.current = null;
    setValidationLoading(false);
    setValidation(null);
    if (wasValidating && canceledMessage)
      setDraftError(canceledMessage);
    else if (!preserveError)
      setDraftError(null);
  }, []);

  const clearPolicyState = useCallback((
    nextStatus: PolicyPageStatus,
    preserveDraftError = false,
    preserveDraft = false,
    preservePlatformNavigation = false,
  ) => {
    const validationCanceled = validationControllerRef.current !== null;
    capturePolicyLinkFocus();
    identityEpochRef.current += 1;
    requestGenerationRef.current += 1;
    clearDraftValidation(preserveDraftError);
    invalidateDraftComparison();
    setSavedRevisionDownloadError(null);
    if (nextStatus !== 'checking') {
      exportGenerationRef.current += 1;
      exportControllerRef.current?.abort();
      exportControllerRef.current = null;
      setSavedRevisionDownloadLoading(false);
    }
    if (!preserveDraft) {
      setDraftManifestState(createPlatformPolicyTextBuffer(''));
      setDraftFiles([]);
      draftIdentityRef.current = null;
      draftScopeRef.current = null;
      draftProjectRef.current = null;
      draftAuthSessionEpochRef.current = null;
      importGenerationRef.current += 1;
    }
    if (validationCanceled && !preserveDraftError && nextStatus === 'checking')
      setDraftError('Platform Policy access changed. Validate the draft again when access is ready.');
    currentRequestRef.current?.abort();
    currentRequestRef.current = null;
    policyIdentityRef.current = null;
    revisionSelectionRef.current = null;
    if (!preservePlatformNavigation)
      setPlatformNavigationAuthorized(false);
    setProjects([]);
    setAuthorized(false);
    canAuthorRef.current = false;
    setCanAuthor(false);
    setHistory(null);
    setHistoryLoading(false);
    setHistoryError(null);
    setDetail(null);
    setDetailLoading(false);
    setDetailError(null);
    setProjectPolicyRows([]);
    projectSelectionRef.current = null;
    setProjectPolicySelection(null);
    projectDetailRef.current = null;
    setProjectDetail(null);
    setPageStatus(nextStatus);
    notifyRunCheckWaiters();
  }, [
    capturePolicyLinkFocus,
    clearDraftValidation,
    invalidateDraftComparison,
    notifyRunCheckWaiters,
    setAuthorized,
    setDetail,
    setDetailError,
    setDetailLoading,
    setHistory,
    setPageStatus,
  ]);

  const updateTenantId = useCallback((value: string, userSelected: boolean) => {
    const changed = tenantRef.current.trim() !== value.trim();
    tenantRef.current = value;
    setTenantIdState(value);
    if (userSelected && changed) tenantWasSelectedRef.current = true;
    if (changed) {
      const routeProject = routePathRef.current === '/policies' &&
        scopeRef.current === 'project'
        ? new URLSearchParams(routeSearchRef.current).get('projectId')?.trim() ?? ''
        : '';
      projectRef.current = routeProject;
      setProjectIdState(routeProject);
      clearPolicyState(value.trim() ? 'idle' : 'needsTenant');
    }
  }, [clearPolicyState, setTenantIdState]);

  const setTenantId = useCallback((value: string) => {
    updateTenantId(value, true);
  }, [updateTenantId]);

  const setScope = useCallback((value: PolicyScope) => {
    if (scopeRef.current === value) return;
    scopeRef.current = value;
    setScopeState(value);
    clearPolicyState(
      tenantRef.current.trim() ? 'idle' : 'needsTenant',
      false,
      false,
      value === 'project',
    );
    if (tenantRef.current.trim())
      window.setTimeout(() => { void runCheckRef.current?.(tenantRef.current); }, 0);
    if (location.pathname === '/policies')
      navigate(value === 'project'
        ? '/policies?scope=project'
        : '/policies');
  }, [clearPolicyState, location.pathname, navigate, setScopeState]);

  const setProjectId = useCallback((value: string) => {
    if (projectRef.current === value) return;
    projectRef.current = value;
    setProjectIdState(value);
    clearPolicyState(
      tenantRef.current.trim() ? 'idle' : 'needsTenant',
      false,
      false,
      true,
    );
    if (tenantRef.current.trim())
      window.setTimeout(() => { void runCheckRef.current?.(tenantRef.current); }, 0);
    if (location.pathname === '/policies') {
      const query = new URLSearchParams({ scope: 'project' });
      if (value) query.set('projectId', value);
      navigate(`/policies?${query.toString()}`);
    }
  }, [clearPolicyState, location.pathname, navigate]);

  const setDraftManifest = useCallback((buffer: PlatformPolicyTextBuffer) => {
    importGenerationRef.current += 1;
    bindDraftToCurrentIdentity();
    clearDraftValidation();
    invalidateDraftComparison();
    setDraftManifestState(buffer);
  }, [bindDraftToCurrentIdentity, clearDraftValidation, invalidateDraftComparison]);

  const addDraftFile = useCallback(() => {
    importGenerationRef.current += 1;
    bindDraftToCurrentIdentity();
    clearDraftValidation();
    invalidateDraftComparison();
    const id = ++draftFileIdRef.current;
    setDraftFiles((current) => [
      ...current,
      {
        id,
        relativePath: `rules/policy-${id}.yaml`,
        content: createPlatformPolicyTextBuffer(''),
      },
    ]);
  }, [bindDraftToCurrentIdentity, clearDraftValidation, invalidateDraftComparison]);

  const removeDraftFile = useCallback((id: number) => {
    importGenerationRef.current += 1;
    bindDraftToCurrentIdentity();
    clearDraftValidation();
    invalidateDraftComparison();
    setDraftFiles((current) => current.filter((file) => file.id !== id));
  }, [bindDraftToCurrentIdentity, clearDraftValidation, invalidateDraftComparison]);

  const setDraftFilePath = useCallback((id: number, value: string) => {
    importGenerationRef.current += 1;
    bindDraftToCurrentIdentity();
    clearDraftValidation();
    invalidateDraftComparison();
    setDraftFiles((current) => current.map((file) =>
      file.id === id ? { ...file, relativePath: value } : file));
  }, [bindDraftToCurrentIdentity, clearDraftValidation, invalidateDraftComparison]);

  const setDraftFileContent = useCallback((
    id: number,
    content: PlatformPolicyTextBuffer,
  ) => {
    importGenerationRef.current += 1;
    bindDraftToCurrentIdentity();
    clearDraftValidation();
    invalidateDraftComparison();
    setDraftFiles((current) => current.map((file) =>
      file.id === id
        ? { ...file, content }
        : file));
  }, [bindDraftToCurrentIdentity, clearDraftValidation, invalidateDraftComparison]);

  const importDraft = useCallback(async (file: File) => {
    const importScope = scopeRef.current;
    if (!authorizedRef.current ||
        statusRef.current !== 'ready' ||
        !policyIdentityRef.current ||
        (importScope === 'project' && (!projectRef.current || !canAuthorRef.current)))
      return;
    downloadGenerationRef.current += 1;
    const importIdentityEpoch = identityEpochRef.current;
    const importIdentity = policyIdentityRef.current;
    const importTenant = tenantRef.current;
    const importProject = importScope === 'project' ? projectRef.current : null;
    const importRoute = routePathRef.current;
    const importGeneration = ++importGenerationRef.current;
    const session = latestAuthRef.current.session;
    const authSessionEpoch = latestAuthRef.current.authSessionEpoch;
    const authSessionGeneration = latestAuthRef.current.authSessionGeneration;
    const unboundSessionGeneration = latestAuthRef.current.unboundSessionGeneration;
    const authorizationContext = latestAuthRef.current.authorizationContext;
    const isCurrentImport = () =>
      identityEpochRef.current === importIdentityEpoch &&
      scopeRef.current === importScope &&
      tenantRef.current === importTenant &&
      (importScope !== 'project' || projectRef.current === importProject) &&
      routePathRef.current === importRoute &&
      importGenerationRef.current === importGeneration &&
      statusRef.current === 'ready' &&
      authorizedRef.current &&
      policyIdentityRef.current !== null &&
      sameIdentity(policyIdentityRef.current, importIdentity) &&
      latestAuthRef.current.session === session &&
      latestAuthRef.current.authSessionEpoch === authSessionEpoch &&
      latestAuthRef.current.authSessionGeneration === authSessionGeneration &&
      latestAuthRef.current.unboundSessionGeneration === unboundSessionGeneration &&
      latestAuthRef.current.authorizationContext?.issuer === authorizationContext?.issuer &&
      latestAuthRef.current.authorizationContext?.actorId === authorizationContext?.actorId &&
      latestAuthRef.current.authorizationContext?.tenantId === authorizationContext?.tenantId &&
      latestAuthRef.current.authorizationContext?.membershipRevision ===
        authorizationContext?.membershipRevision;
    try {
      if (file.size > 5 * 1024 * 1024)
        throw new Error('The Policy validation request exceeds 5,242,880 bytes.');
      const bytes = new Uint8Array(await file.arrayBuffer());
      const imported = await parsePlatformPolicyValidationRequestFile(bytes);
      if (!isCurrentImport()) return;
      bindDraftToCurrentIdentity();
      clearDraftValidation();
      invalidateDraftComparison();
      setDraftManifestState(imported.manifest);
      setDraftFiles(imported.files.map((importedFile) => ({
        id: ++draftFileIdRef.current,
        relativePath: importedFile.relativePath,
        content: importedFile.content,
      })));
    } catch (reason) {
      if (!isCurrentImport()) return;
      setDraftError(reason instanceof Error
        ? reason.message
        : 'The selected Policy validation request could not be imported.');
    }
  }, [bindDraftToCurrentIdentity, clearDraftValidation, invalidateDraftComparison]);

  const loadDraftFromSavedSource = useCallback(() => {
    if (scopeRef.current !== 'platform' || !authorizedRef.current || !detail) return;
    importGenerationRef.current += 1;
    bindDraftToCurrentIdentity();
    clearDraftValidation();
    invalidateDraftComparison();
    setDraftManifestState(createPlatformPolicyTextBuffer(detail.artifact.manifest));
    setDraftFiles(detail.artifact.files.map((file) => ({
      id: ++draftFileIdRef.current,
      relativePath: file.relativePath,
      content: createPlatformPolicyTextBuffer(file.content),
    })));
  }, [bindDraftToCurrentIdentity, clearDraftValidation, detail, invalidateDraftComparison]);

  const downloadDraft = useCallback(() => {
    const identity = policyIdentityRef.current;
    const activeScope = scopeRef.current;
    const activeProject = activeScope === 'project' ? projectRef.current : null;
    const selectedTenant = tenantRef.current.trim();
    const session = latestAuthRef.current.session;
    const authSessionEpoch = latestAuthRef.current.authSessionEpoch;
    const authSessionGeneration = latestAuthRef.current.authSessionGeneration;
    const unboundSessionGeneration = latestAuthRef.current.unboundSessionGeneration;
    const authorizationContext = latestAuthRef.current.authorizationContext;
    const draftGeneration = draftGenerationRef.current;
    const downloadGeneration = ++downloadGenerationRef.current;
    const identityEpoch = identityEpochRef.current;
    const isCurrentDownload = () =>
      downloadGenerationRef.current === downloadGeneration &&
      identityEpochRef.current === identityEpoch &&
      draftGenerationRef.current === draftGeneration &&
      routePathRef.current === '/policies' &&
      scopeRef.current === activeScope &&
      authorizedRef.current &&
      (activeScope !== 'project' || canAuthorRef.current) &&
      statusRef.current === 'ready' &&
      (activeScope !== 'project' || projectRef.current === activeProject) &&
      tenantRef.current.trim() === selectedTenant &&
      identity !== null &&
      policyIdentityRef.current !== null &&
      sameIdentity(policyIdentityRef.current, identity) &&
      latestAuthRef.current.session === session &&
      latestAuthRef.current.authSessionEpoch === authSessionEpoch &&
      latestAuthRef.current.authSessionGeneration === authSessionGeneration &&
      latestAuthRef.current.unboundSessionGeneration === unboundSessionGeneration &&
      latestAuthRef.current.authorizationContext?.issuer === authorizationContext?.issuer &&
      latestAuthRef.current.authorizationContext?.actorId === authorizationContext?.actorId &&
      latestAuthRef.current.authorizationContext?.tenantId === authorizationContext?.tenantId &&
      latestAuthRef.current.authorizationContext?.membershipRevision ===
        authorizationContext?.membershipRevision;

    if (!isCurrentDownload() ||
        (activeScope === 'project' && (!activeProject || !canAuthorRef.current)))
      return;
    importGenerationRef.current += 1;
    setDraftError(null);
    void (async () => {
      let url: string | null = null;
      try {
        const documentBytes = await buildPlatformPolicyValidationRequestDocument(
          draftManifest,
          draftFiles.map(({ relativePath, content }) => ({ relativePath, content })),
        );
        if (!isCurrentDownload()) return;
        const blobBytes = new Uint8Array(documentBytes.byteLength);
        blobBytes.set(documentBytes);
        const blob = new Blob([blobBytes.buffer], { type: 'application/json' });
        url = URL.createObjectURL(blob);
        const link = document.createElement('a');
        link.href = url;
        link.download = activeScope === 'platform'
          ? 'platform-policy-draft.json'
          : 'project-policy-draft.json';
        if (!isCurrentDownload()) return;
        link.click();
      } catch (reason) {
        if (!isCurrentDownload()) return;
        setDraftError(reason instanceof Error
          ? reason.message
          : `The ${activeScope === 'platform' ? 'Platform' : 'Project'} Policy draft could not be downloaded.`);
      } finally {
        if (url !== null) URL.revokeObjectURL(url);
      }
    })();
  }, [draftFiles, draftManifest]);

  const expectPolicyRefreshChange = useCallback((selectedTenant: string): ExpectedRefreshChange => {
    const current = latestAuthRef.current;
    const expected: ExpectedRefreshChange = {
      previousAuthSessionGeneration: current.authSessionGeneration,
      previousUnboundSessionGeneration: current.unboundSessionGeneration,
      authSessionGeneration: current.authSessionGeneration +
        (current.session?.binding === null ? 1 : 0),
      unboundSessionGeneration: current.unboundSessionGeneration + 1,
      tenantId: selectedTenant,
      issuer: current.authorizationContext?.issuer ?? null,
      actorId: current.authorizationContext?.actorId ?? null,
      contextTenantId: current.authorizationContext?.tenantId ?? null,
    };
    expectedRefreshChangeRef.current = expected;
    return expected;
  }, []);

  const isCurrentRecovery = useCallback((
    identityEpoch: number,
    requestGeneration: number,
    selectedTenant: string,
    expected: ExpectedRefreshChange,
    result: PlatformPolicyRefreshResult,
  ): boolean => {
    const current = latestAuthRef.current;
    const sameIdentity = !current.authorizationContext ||
      (current.authorizationContext.issuer === expected.issuer &&
       current.authorizationContext.actorId === expected.actorId &&
       current.authorizationContext.tenantId === expected.contextTenantId);
    const isCurrent = identityEpochRef.current === identityEpoch &&
      requestGenerationRef.current === requestGeneration &&
      tenantRef.current.trim() === selectedTenant &&
      result.authSessionGeneration === expected.authSessionGeneration &&
      result.unboundSessionGeneration === expected.unboundSessionGeneration &&
      (current.authSessionGeneration === expected.previousAuthSessionGeneration ||
       current.authSessionGeneration === expected.authSessionGeneration) &&
      (current.unboundSessionGeneration === expected.previousUnboundSessionGeneration ||
       current.unboundSessionGeneration === expected.unboundSessionGeneration) &&
      sameIdentity;
    if (!isCurrent && expectedRefreshChangeRef.current === expected)
      expectedRefreshChangeRef.current = null;
    return isCurrent;
  }, []);

  const isCurrentRequest = useCallback((
    identityEpoch: number,
    requestGeneration: number,
    controller: AbortController,
  ) => identityEpoch === identityEpochRef.current &&
    requestGeneration === requestGenerationRef.current &&
    currentRequestRef.current === controller &&
    !controller.signal.aborted, []);

  const runCheck = useCallback(async (
    requestedTenant: string,
    expectedIdentity: PlatformPolicyIdentity | null = null,
    retryCount = 0,
    retryRead?: RetryRead,
  ): Promise<void> => {
    const selectedTenant = requestedTenant.trim();
    updateTenantId(selectedTenant, false);
    if (!selectedTenant) {
      clearPolicyState('needsTenant');
      return;
    }
    if (scopeRef.current === 'project') {
      if (statusRef.current === 'checking' &&
          tenantRef.current === selectedTenant &&
          currentRequestRef.current)
        return;
      const selectedProject = projectRef.current;
      const previousSelection = retryRead?.kind === 'project-current'
        ? retryRead.selection
        : projectSelectionRef.current;
      const previousDetail = retryRead?.kind === 'project-current'
        ? retryRead.hadDetail
        : projectDetailRef.current !== null;
      currentRequestRef.current?.abort();
      const controller = new AbortController();
      currentRequestRef.current = controller;
      const identityEpoch = ++identityEpochRef.current;
      const requestGeneration = ++requestGenerationRef.current;
      clearDraftValidation(true, 'Project Policy access changed. Validate the draft again when access is ready.');
      policyIdentityRef.current = null;
      setAuthorized(false);
      canAuthorRef.current = false;
      setCanAuthor(false);
      setHistory(null);
      setHistoryLoading(false);
      setHistoryError(null);
      setDetail(null);
      setDetailLoading(false);
      setDetailError(null);
      setProjects([]);
      setProjectPolicyRows([]);
      projectSelectionRef.current = null;
      setProjectPolicySelection(null);
      projectDetailRef.current = null;
      setProjectDetail(null);
      setPageStatus('checking');

      let resolvedIdentity: PlatformPolicyIdentity | null = expectedIdentity;
      try {
        const access: ProjectPolicyAccess = await establishProjectPolicyAccess(
          selectedTenant,
          selectedProject || null,
          controller.signal,
        );
        if (!isCurrentRequest(identityEpoch, requestGeneration, controller)) return;
        if (expectedIdentity && !sameIdentity(access.identity, expectedIdentity))
          throw new GatewayError(403, { code: 'policy_identity_changed' },
            'Project Policy access was denied.');
        resolvedIdentity = access.identity;
        policyIdentityRef.current = access.identity;
        setProjects(access.projects);
        canAuthorRef.current = access.canAuthor;
        setCanAuthor(access.canAuthor);
        setAuthorized(Boolean(selectedProject));

        if (selectedProject) {
          let cursor: string | null = null;
          let restarted = false;
          const rows: ProjectPolicyScopeSummary[] = [];
          while (true) {
            let page: ProjectPolicyScopePage;
            try {
              page = await listProjectNativeAcsPolicies(
                selectedTenant,
                { cursor, signal: controller.signal },
              );
            } catch (reason) {
              if (!isCurrentRequest(identityEpoch, requestGeneration, controller)) return;
              if (!restarted && cursor !== null &&
                  reason instanceof GatewayError &&
                  reason.status === 400 &&
                  reason.code === 'native_acs_policy_scope_list_request_invalid') {
                restarted = true;
                cursor = null;
                rows.length = 0;
                setProjectPolicyRows([]);
                setProjectPolicySelection(null);
                setProjectDetail(null);
                continue;
              }
              throw reason;
            }
            if (!isCurrentRequest(identityEpoch, requestGeneration, controller)) return;
            for (const row of page.items) {
              if (row.scopeId === selectedProject && !rows.some((item) =>
                item.policyId === row.policyId))
                rows.push(row);
            }
            if (rows.length > 0 || page.nextCursor === null) break;
            cursor = page.nextCursor;
          }
          setProjectPolicyRows(rows);
          const matchingSelection = rows.find((row) =>
            row.scopeId === selectedProject &&
            row.policyId === previousSelection?.policyId);
          if (matchingSelection && previousDetail) {
            projectSelectionRef.current = matchingSelection;
            setProjectPolicySelection(matchingSelection);
            setDetailLoading(true);
            let current: ProjectPolicyReadResult;
            try {
              current = await readProjectNativeAcsPolicy(
                selectedTenant,
                selectedProject,
                controller.signal,
              );
            } catch (reason) {
              if (!isCurrentRequest(identityEpoch, requestGeneration, controller)) return;
              if (reason instanceof GatewayError &&
                  (reason.status === 403 || reason.status === 404)) {
                setProjectPolicyRows([]);
                projectSelectionRef.current = null;
                setProjectPolicySelection(null);
                projectDetailRef.current = null;
                setProjectDetail(null);
                setDetailLoading(false);
                const reader = await establishProjectPolicyAccess(
                  selectedTenant,
                  selectedProject,
                  controller.signal,
                );
                if (!isCurrentRequest(identityEpoch, requestGeneration, controller)) return;
                if (!sameIdentity(reader.identity, access.identity))
                  throw new GatewayError(403, { code: 'policy_identity_changed' },
                    'Project Policy access was denied.');
                policyIdentityRef.current = reader.identity;
                setProjects(reader.projects);
                canAuthorRef.current = reader.canAuthor;
                setCanAuthor(reader.canAuthor);
                setAuthorized(true);
                setPageStatus('ready');
              } else {
                throw reason;
              }
              return;
            }
            if (!isCurrentRequest(identityEpoch, requestGeneration, controller)) return;
            if (current.scopeId !== selectedProject ||
                current.policyId !== matchingSelection.policyId ||
                current.artifact.contentSha256 !== current.contentSha256)
              throw new GatewayError(502, { code: 'project_policy_response_invalid' },
                'The saved Project Policy could not be read.');
            projectDetailRef.current = current;
            setProjectDetail(current);
            setDetailLoading(false);
          }
        }
        setPageStatus('ready');
      } catch (reason) {
        if (!isCurrentRequest(identityEpoch, requestGeneration, controller)) return;
        if (reason instanceof GatewayError && reason.status === 401 && retryCount === 0) {
          if (reason.code === 'policy_access_expired') {
            clearPolicyState('checking', false, true, true);
            await runCheckRef.current?.(
              selectedTenant,
              resolvedIdentity,
              1,
              previousSelection
                ? { kind: 'project-current', selection: previousSelection, hadDetail: previousDetail }
                : undefined,
            );
            return;
          }
          clearPolicyState('checking', false, true, true);
          const recoveryIdentityEpoch = identityEpochRef.current;
          const recoveryRequestGeneration = requestGenerationRef.current;
          const expectedRefresh = expectPolicyRefreshChange(selectedTenant);
          const refreshResult = await refreshPlatformPolicySession();
          if (!isCurrentRecovery(
            recoveryIdentityEpoch,
            recoveryRequestGeneration,
            selectedTenant,
            expectedRefresh,
            refreshResult,
          )) return;
          if (refreshResult.refreshed) {
            await runCheckRef.current?.(
              selectedTenant,
              resolvedIdentity,
              1,
              previousSelection
                ? { kind: 'project-current', selection: previousSelection, hadDetail: previousDetail }
                : undefined,
            );
            return;
          }
        }
        if (reason instanceof GatewayError &&
            (reason.status === 403 || reason.status === 404)) {
          clearPolicyState('denied', false, false, true);
          if (reason.status === 404)
            setDraftError('The selected Project is unavailable. Choose another Project.');
        } else {
          clearPolicyState('unavailable', false, true, true);
        }
      } finally {
        if (currentRequestRef.current === controller) {
          currentRequestRef.current = null;
        }
      }
      return;
    }

    if (statusRef.current === 'checking' &&
        tenantRef.current === selectedTenant &&
        currentRequestRef.current)
      return;

    currentRequestRef.current?.abort();
    const controller = new AbortController();
    currentRequestRef.current = controller;
    activeRunCheckControllerRef.current = controller;
    const identityEpoch = ++identityEpochRef.current;
    const requestGeneration = ++requestGenerationRef.current;
    clearDraftValidation(true, 'Platform Policy access changed. Validate the draft again when access is ready.');
    policyIdentityRef.current = null;
    setAuthorized(false);
    setHistory(null);
    setHistoryLoading(false);
    setHistoryError(null);
    setDetail(null);
    setDetailLoading(false);
    setDetailError(null);
    setPageStatus('checking');

    let resolvedIdentity = expectedIdentity;
    let historyAuthorized = false;
    try {
      const identity = await establishPlatformPolicyAccess(selectedTenant, controller.signal);
      if (!isCurrentRequest(identityEpoch, requestGeneration, controller)) return;
      if (expectedIdentity && !sameIdentity(identity, expectedIdentity))
        throw new GatewayError(403, { code: 'policy_identity_changed' },
          'Platform Policy access was denied.');
      resolvedIdentity = identity;

      const firstPage = await getPlatformPolicyRevisionHistory(
        selectedTenant,
        { signal: controller.signal },
      );
      if (!isCurrentRequest(identityEpoch, requestGeneration, controller)) return;
      validateFirstPage(firstPage);
      policyIdentityRef.current = identity;
      setHistory(firstPage);
      setAuthorized(true);
      setPlatformNavigationAuthorized(true);
      setPageStatus('ready');
      historyAuthorized = true;

      if (retryRead?.kind === 'revision') {
        if (firstPage.policyId !== retryRead.selection.policyId)
          throw new Error('The selected Platform Policy revision is unavailable.');
        setDetailLoading(true);
        const result = await readPlatformPolicyRevision(
          selectedTenant,
          retryRead.selection.revision.revision,
          controller.signal,
        );
        if (!isCurrentRequest(identityEpoch, requestGeneration, controller)) return;
        verifyRevision(result, retryRead.selection);
        revisionSelectionRef.current = retryRead.selection;
        setDetail(result);
        setDetailLoading(false);
      } else if (retryRead?.kind === 'continuation') {
        const page = await getPlatformPolicyRevisionHistory(
          selectedTenant,
          { cursor: retryRead.cursor, signal: controller.signal },
        );
        if (!isCurrentRequest(identityEpoch, requestGeneration, controller)) return;
        if (!sameLineage(page, retryRead.previousPage))
          throw new Error('The Platform Policy history changed. Reload the page.');
        const seen = new Set(retryRead.previousPage.items.map((item) => item.revision));
        if (page.items.some((item) => seen.has(item.revision)))
          throw new Error('The Platform Policy history is unavailable.');
        setHistory({
          ...retryRead.previousPage,
          items: [...retryRead.previousPage.items, ...page.items],
          nextCursor: page.nextCursor,
        });
      }
    } catch (reason) {
      if (!isCurrentRequest(identityEpoch, requestGeneration, controller)) return;
      if (reason instanceof GatewayError &&
          reason.status === 401 &&
          isGateway401(reason) &&
          retryCount === 0) {
        clearPolicyState('checking', false, true);
        const recoveryIdentityEpoch = identityEpochRef.current;
        const recoveryRequestGeneration = requestGenerationRef.current;
        const recoveryTenant = tenantRef.current.trim();
        const expectedRefresh = expectPolicyRefreshChange(selectedTenant);
        const refreshResult = await refreshPlatformPolicySession();
        if (!isCurrentRecovery(
          recoveryIdentityEpoch,
          recoveryRequestGeneration,
          recoveryTenant,
          expectedRefresh,
          refreshResult,
        )) return;
        if (refreshResult.refreshed) {
          await runCheckRef.current?.(selectedTenant, resolvedIdentity, 1, retryRead);
          return;
        }
      }
      if (historyAuthorized &&
          retryRead?.kind === 'revision' &&
          !(reason instanceof GatewayError && (reason.status === 401 || reason.status === 403))) {
        setDetailError('The selected Platform Policy revision is unavailable. Try again.');
        return;
      }
      const failure = safeFailure(reason);
      clearPolicyState(failure.status, false, failure.status !== 'denied');
      if (retryRead?.kind === 'revision' && failure.status !== 'denied')
        setDetailError('The selected Platform Policy revision is unavailable. Try again.');
    } finally {
      if (activeRunCheckControllerRef.current === controller)
        activeRunCheckControllerRef.current = null;
      if (currentRequestRef.current === controller) {
        currentRequestRef.current = null;
        setDetailLoading(false);
      }
      notifyRunCheckWaiters();
    }
  }, [
    establishPlatformPolicyAccess,
    establishProjectPolicyAccess,
    listProjectNativeAcsPolicies,
    readProjectNativeAcsPolicy,
    getPlatformPolicyRevisionHistory,
    readPlatformPolicyRevision,
    refreshPlatformPolicySession,
    clearPolicyState,
    isCurrentRequest,
    clearDraftValidation,
    expectPolicyRefreshChange,
    isCurrentRecovery,
    notifyRunCheckWaiters,
    setAuthorized,
    setDetail,
    setDetailError,
    setDetailLoading,
    setHistory,
    setPageStatus,
    updateTenantId,
  ]);

  useEffect(() => {
    runCheckRef.current = runCheck;
  }, [runCheck]);

  useEffect(() => {
    if (location.pathname !== '/policies') {
      if (scopeRef.current === 'project') {
        scopeRef.current = 'platform';
        projectRef.current = '';
        setScopeState('platform');
        setProjectIdState('');
        clearPolicyState(tenantRef.current.trim() ? 'idle' : 'needsTenant');
        if (tenantRef.current.trim())
          window.setTimeout(() => { void runCheckRef.current?.(tenantRef.current); }, 0);
      }
      return;
    }
    const query = new URLSearchParams(location.search);
    const nextScope: PolicyScope = query.get('scope') === 'project' ? 'project' : 'platform';
    const nextProject = nextScope === 'project' ? query.get('projectId')?.trim() ?? '' : '';
    if (scopeRef.current === nextScope && projectRef.current === nextProject) return;
    scopeRef.current = nextScope;
    projectRef.current = nextProject;
    setScopeState(nextScope);
    setProjectIdState(nextProject);
    clearPolicyState(tenantRef.current.trim() ? 'idle' : 'needsTenant',
      false, false, nextScope === 'project');
    if (tenantRef.current.trim())
      window.setTimeout(() => { void runCheckRef.current?.(tenantRef.current); }, 0);
  }, [clearPolicyState, location.pathname, location.search]);

  const validateDraft = useCallback(() => {
    const identity = policyIdentityRef.current;
    const activeProject = projectRef.current;
    const authSessionEpoch = latestAuthRef.current.authSessionEpoch;
    if (!authorizedRef.current ||
        statusRef.current !== 'ready' ||
        !identity ||
        tenantRef.current.trim() !== identity.tenantId ||
        (scopeRef.current === 'project' && (!activeProject || !canAuthorRef.current)))
      return;

    clearDraftValidation();
    const generation = ++validationGenerationRef.current;
    const identityEpoch = identityEpochRef.current;
    const authSessionGeneration = latestAuthRef.current.authSessionGeneration;
    const unboundSessionGeneration = latestAuthRef.current.unboundSessionGeneration;
    const controller = new AbortController();
    validationControllerRef.current = controller;
    setValidationLoading(true);

    const isCurrentValidation = () => {
      return (
        validationGenerationRef.current === generation &&
        identityEpochRef.current === identityEpoch &&
        validationControllerRef.current === controller &&
        !controller.signal.aborted &&
        authorizedRef.current &&
        statusRef.current === 'ready' &&
        policyIdentityRef.current === identity &&
        tenantRef.current.trim() === identity.tenantId
      );
    };
    const isCurrentProjectActivation = () =>
      identityEpochRef.current === identityEpoch &&
      scopeRef.current === 'project' &&
      authorizedRef.current &&
      statusRef.current === 'ready' &&
      policyIdentityRef.current !== null &&
      sameIdentity(policyIdentityRef.current, identity) &&
      tenantRef.current.trim() === identity.tenantId &&
      projectRef.current === activeProject &&
      latestAuthRef.current.authSessionEpoch === authSessionEpoch;
    const isCurrentProjectValidation = () =>
      isCurrentProjectActivation() &&
      validationGenerationRef.current === generation &&
      validationControllerRef.current === controller &&
      !controller.signal.aborted;

    if (scopeRef.current === 'project') {
      void (async () => {
        let artifact: Awaited<ReturnType<typeof buildPlatformPolicyValidationArtifact>>;
        try {
          artifact = await buildPlatformPolicyValidationArtifact(
            draftManifest,
            draftFiles.map(({ relativePath, content }) => ({ relativePath, content })),
          );
          if (!isCurrentProjectValidation()) return;
          let result: PlatformPolicyValidationResult | undefined;
          try {
            result = await validateProjectPolicyArtifact(
              identity.tenantId,
              activeProject,
              artifact,
              controller.signal,
            );
          } catch (reason) {
            if (reason instanceof DOMException && reason.name === 'AbortError') {
              if (!isCurrentProjectActivation()) return;
              try {
                const access = await establishProjectPolicyAccess(
                  identity.tenantId,
                  activeProject,
                );
                if (!isCurrentProjectActivation() || !sameIdentity(access.identity, identity))
                  return;
                policyIdentityRef.current = access.identity;
                setProjects(access.projects);
                canAuthorRef.current = access.canAuthor;
                setCanAuthor(access.canAuthor);
                setPageStatus('ready');
                if (!access.canAuthor)
                  setDraftError('Project Policy author access ended. Saved source remains available while reader access is current.');
              } catch (accessReason) {
                if (!isCurrentProjectActivation()) return;
                if (accessReason instanceof GatewayError &&
                    (accessReason.status === 403 || accessReason.status === 404))
                  clearPolicyState('denied', false, false, true);
                else
                  setDraftError('Project Policy access could not be checked. Try again.');
              }
              return;
            }
            if (reason instanceof GatewayError &&
                (reason.status === 403 || reason.status === 404) &&
                isCurrentProjectActivation()) {
              try {
                const access = await establishProjectPolicyAccess(
                  identity.tenantId,
                  activeProject,
                );
                if (!isCurrentProjectActivation() || !sameIdentity(access.identity, identity))
                  return;
                policyIdentityRef.current = access.identity;
                setProjects(access.projects);
                canAuthorRef.current = access.canAuthor;
                setCanAuthor(access.canAuthor);
                setPageStatus('ready');
                setDraftError('Project Policy author access ended. Saved source remains available while reader access is current.');
              } catch (accessReason) {
                if (!isCurrentProjectActivation()) return;
                if (accessReason instanceof GatewayError &&
                    (accessReason.status === 403 || accessReason.status === 404))
                  clearPolicyState('denied', false, false, true);
                else
                  setDraftError('Project Policy access could not be checked. Try again.');
              }
              return;
            }
            if (!isCurrentProjectValidation()) return;
            if (reason instanceof GatewayError && reason.status === 401) {
              let access: ProjectPolicyAccess | null = null;
              if (reason.code === 'policy_access_expired') {
                try {
                  access = await establishProjectPolicyAccess(
                    identity.tenantId,
                    activeProject,
                  );
                } catch (accessReason) {
                  if (isCurrentProjectActivation() &&
                      accessReason instanceof GatewayError &&
                      (accessReason.status === 403 || accessReason.status === 404)) {
                    clearPolicyState('denied', false, false, true);
                  } else if (isCurrentProjectValidation()) {
                    setDraftError('Project Policy access could not be checked. Try again.');
                  }
                  return;
                }
              } else {
                const recoveryIdentityEpoch = identityEpochRef.current;
                const recoveryRequestGeneration = requestGenerationRef.current;
                const expectedRefresh = expectPolicyRefreshChange(identity.tenantId);
                const refreshResult = await refreshPlatformPolicySession();
                if (!isCurrentRecovery(
                  recoveryIdentityEpoch,
                  recoveryRequestGeneration,
                  identity.tenantId,
                  expectedRefresh,
                  refreshResult,
                ) || !isCurrentProjectValidation()) return;
                if (!refreshResult.refreshed) {
                  setDraftError('Project Policy access expired. Check access, then validate again.');
                  return;
                }
                try {
                  access = await establishProjectPolicyAccess(
                    identity.tenantId,
                    activeProject,
                  );
                } catch (accessReason) {
                  if (isCurrentProjectActivation() &&
                      accessReason instanceof GatewayError &&
                      (accessReason.status === 403 || accessReason.status === 404)) {
                    clearPolicyState('denied', false, false, true);
                  } else if (isCurrentProjectValidation()) {
                    setDraftError('Project Policy access could not be checked. Try again.');
                  }
                  return;
                }
              }
              if (!access ||
                  !isCurrentProjectValidation() ||
                  !sameIdentity(access.identity, identity))
                return;
              policyIdentityRef.current = access.identity;
              setProjects(access.projects);
              canAuthorRef.current = access.canAuthor;
              setCanAuthor(access.canAuthor);
              if (!access.canAuthor) {
                setDraftError('Project Policy author access ended. Saved source remains available while reader access is current.');
                return;
              }
              try {
                result = await validateProjectPolicyArtifact(
                  identity.tenantId,
                  activeProject,
                  artifact,
                  controller.signal,
                );
              } catch (retryReason) {
                if (retryReason instanceof GatewayError &&
                    (retryReason.status === 403 || retryReason.status === 404)) {
                  if (isCurrentProjectActivation())
                    clearPolicyState('denied', false, false, true);
                  return;
                }
                if (!isCurrentProjectValidation()) return;
                setDraftError(retryReason instanceof GatewayError && retryReason.status === 401
                  ? 'Project Policy access expired. Check access, then validate again.'
                  : retryReason instanceof Error
                    ? retryReason.message
                    : 'Project Policy validation could not complete. Try again.');
                return;
              }
            } else {
              setDraftError(reason instanceof Error
                ? reason.message
                : 'Project Policy validation could not complete. Try again.');
              return;
            }
          }
          if (!isCurrentProjectValidation()) return;
          if (result) setValidation(result);
        } catch (reason) {
          if (!isCurrentProjectValidation()) return;
          if (reason instanceof GatewayError &&
              (reason.status === 403 || reason.status === 404)) {
            if (isCurrentProjectActivation())
              clearPolicyState('denied', false, false, true);
            return;
          }
          setDraftError(reason instanceof Error
            ? reason.message
            : 'Project Policy validation could not complete. Try again.');
        } finally {
          if (validationControllerRef.current === controller) {
            validationControllerRef.current = null;
            setValidationLoading(false);
          }
        }
      })();
      return;
    }

    void (async () => {
      try {
        const artifact = await buildPlatformPolicyValidationArtifact(
          draftManifest,
          draftFiles.map(({ relativePath, content }) => ({ relativePath, content })),
        );
        if (!isCurrentValidation()) return;
        const result = await validatePlatformPolicyArtifact(
          identity.tenantId,
          artifact,
          controller.signal,
        );
        if (!isCurrentValidation()) return;
        setValidation(result);
      } catch (reason) {
        if (reason instanceof GatewayError &&
            reason.status === 403 &&
            scopeRef.current === 'platform' &&
            identityEpochRef.current === identityEpoch &&
            policyIdentityRef.current === identity &&
            tenantRef.current.trim() === identity.tenantId &&
            latestAuthRef.current.authSessionGeneration === authSessionGeneration &&
            latestAuthRef.current.unboundSessionGeneration === unboundSessionGeneration) {
          clearPolicyState('denied');
          return;
        }
        if (!isCurrentValidation()) return;
        if (reason instanceof GatewayError && reason.status === 403) {
          clearPolicyState('denied');
        } else if (reason instanceof GatewayError &&
            reason.status === 401 &&
            isGateway401(reason)) {
          const selection = revisionSelectionRef.current;
          clearPolicyState('checking', true, true);
          setDraftError('Platform Policy access expired. Check access, then validate again.');
          const recoveryIdentityEpoch = identityEpochRef.current;
          const recoveryRequestGeneration = requestGenerationRef.current;
          const recoveryTenant = tenantRef.current.trim();
          const expectedRefresh = expectPolicyRefreshChange(identity.tenantId);
          const refreshResult = await refreshPlatformPolicySession();
          if (!isCurrentRecovery(
            recoveryIdentityEpoch,
            recoveryRequestGeneration,
            recoveryTenant,
            expectedRefresh,
            refreshResult,
          )) return;
          if (refreshResult.refreshed) {
            await runCheckRef.current?.(
              identity.tenantId,
              identity,
              1,
              selection ? { kind: 'revision', selection } : undefined,
            );
          }
          else
            setPageStatus('unavailable');
        } else {
          setDraftError(reason instanceof Error
            ? reason.message
            : 'Platform Policy validation could not complete. Try again.');
        }
      } finally {
        if (validationControllerRef.current === controller) {
          validationControllerRef.current = null;
          setValidationLoading(false);
        }
      }
    })();
  }, [
    clearDraftValidation,
    clearPolicyState,
    draftFiles,
    draftManifest,
    expectPolicyRefreshChange,
    isCurrentRecovery,
    establishProjectPolicyAccess,
    refreshPlatformPolicySession,
    setPageStatus,
    validateProjectPolicyArtifact,
    validatePlatformPolicyArtifact,
  ]);

  const retry = useCallback(() => {
    const selection = revisionSelectionRef.current;
    void runCheck(
      tenantRef.current,
      policyIdentityRef.current,
      0,
      selection ? { kind: 'revision', selection } : undefined,
    );
  }, [runCheck]);

  const viewRevision = useCallback((revision: PlatformPolicyRevisionSummary) => {
    const currentPage = historyRef.current;
    const identity = policyIdentityRef.current;
    if (scopeRef.current !== 'platform' ||
        !authorizedRef.current ||
        statusRef.current !== 'ready' ||
        !currentPage?.policyId ||
        currentPage.snapshotRevision === null ||
        !identity ||
        !currentPage.items.some((item) =>
          item.revision === revision.revision && item.contentSha256 === revision.contentSha256))
      return;

    const selection: PolicyRevisionSelection = {
      policyId: currentPage.policyId,
      snapshotRevision: currentPage.snapshotRevision,
      revision,
    };
    revisionSelectionRef.current = selection;
    const controller = new AbortController();
    currentRequestRef.current?.abort();
    currentRequestRef.current = controller;
    const identityEpoch = identityEpochRef.current;
    const requestGeneration = ++requestGenerationRef.current;
    setDetail(null);
    setDetailError(null);
    setSavedRevisionDownloadError(null);
    setDetailLoading(true);
    void (async () => {
      try {
        const result = await readPlatformPolicyRevision(
          identity.tenantId,
          revision.revision,
          controller.signal,
        );
        if (!isCurrentRequest(identityEpoch, requestGeneration, controller)) return;
        verifyRevision(result, selection);
        setDetail(result);
      } catch (reason) {
        if (!isCurrentRequest(identityEpoch, requestGeneration, controller)) return;
        if (reason instanceof GatewayError && reason.status === 403) {
          clearPolicyState('denied');
        } else if (reason instanceof GatewayError &&
            reason.status === 401 &&
            isGateway401(reason)) {
          clearPolicyState('checking', false, true);
          const recoveryIdentityEpoch = identityEpochRef.current;
          const recoveryRequestGeneration = requestGenerationRef.current;
          const expectedRefresh = expectPolicyRefreshChange(identity.tenantId);
          const refreshResult = await refreshPlatformPolicySession();
          if (!isCurrentRecovery(
            recoveryIdentityEpoch,
            recoveryRequestGeneration,
            identity.tenantId,
            expectedRefresh,
            refreshResult,
          )) return;
          if (refreshResult.refreshed)
            await runCheckRef.current?.(identity.tenantId, identity, 1, { kind: 'revision', selection });
          else {
            setPageStatus('unavailable');
            setDetailError('The selected Platform Policy revision is unavailable. Try again.');
          }
        } else {
          setDetailError('The selected Platform Policy revision is unavailable. Try again.');
        }
      } finally {
        if (currentRequestRef.current === controller) {
          currentRequestRef.current = null;
          setDetailLoading(false);
        }
      }
    })();
  }, [
    clearPolicyState,
    expectPolicyRefreshChange,
    isCurrentRecovery,
    isCurrentRequest,
    readPlatformPolicyRevision,
    refreshPlatformPolicySession,
    setDetail,
    setDetailError,
    setDetailLoading,
    setPageStatus,
  ]);

  const viewProjectPolicy = useCallback((selection: ProjectPolicyScopeSummary) => {
    const identity = policyIdentityRef.current;
    const activeProject = projectRef.current;
    const route = `${routePathRef.current}${routeSearchRef.current}`;
    if (scopeRef.current !== 'project' ||
        !authorizedRef.current ||
        statusRef.current !== 'ready' ||
        !identity ||
        !activeProject ||
        selection.scopeType !== 'project' ||
        selection.scopeId !== activeProject)
      return;
    const controller = new AbortController();
    currentRequestRef.current?.abort();
    currentRequestRef.current = controller;
    const identityEpoch = identityEpochRef.current;
    const requestGeneration = ++requestGenerationRef.current;
    projectSelectionRef.current = selection;
    setProjectPolicySelection(selection);
    projectDetailRef.current = null;
    setProjectDetail(null);
    setDetailError(null);
    setDetailLoading(true);
    const isCurrent = () =>
      isCurrentRequest(identityEpoch, requestGeneration, controller) &&
      scopeRef.current === 'project' &&
      projectRef.current === activeProject &&
      `${routePathRef.current}${routeSearchRef.current}` === route &&
      policyIdentityRef.current !== null &&
      sameIdentity(policyIdentityRef.current, identity);

    void (async () => {
      let retried = false;
      while (true) {
        try {
          const result = await readProjectNativeAcsPolicy(
            identity.tenantId,
            activeProject,
            controller.signal,
          );
          if (!isCurrent()) return;
          if (result.scopeType !== 'project' ||
              result.scopeId !== activeProject ||
              result.scopeId !== selection.scopeId ||
              result.policyId !== selection.policyId ||
              result.artifact.contentSha256 !== result.contentSha256)
            throw new GatewayError(502, { code: 'project_policy_response_invalid' },
              'The saved Project Policy could not be read.');
          projectDetailRef.current = result;
          setProjectDetail(result);
          return;
        } catch (reason) {
          if (!isCurrent()) return;
          if (reason instanceof GatewayError &&
              (reason.status === 403 || reason.status === 404)) {
            projectDetailRef.current = null;
            setProjectDetail(null);
            setProjectPolicyRows([]);
            projectSelectionRef.current = null;
            setProjectPolicySelection(null);
            try {
              const access = await establishProjectPolicyAccess(
                identity.tenantId,
                activeProject,
                controller.signal,
              );
              if (!isCurrent() || !sameIdentity(access.identity, identity)) return;
              policyIdentityRef.current = access.identity;
              setProjects(access.projects);
              canAuthorRef.current = access.canAuthor;
              setCanAuthor(access.canAuthor);
              setAuthorized(true);
              setPageStatus('ready');
            } catch (accessReason) {
              if (!isCurrent()) return;
              if (accessReason instanceof GatewayError &&
                  (accessReason.status === 403 || accessReason.status === 404)) {
                clearPolicyState('denied', false, false, true);
              } else {
                clearPolicyState('unavailable', false, false, true);
              }
            }
            return;
          }
          if (reason instanceof GatewayError && reason.status === 401 && !retried) {
            retried = true;
            let nextIdentity: ProjectPolicyAccess;
            if (reason.code === 'policy_access_expired') {
              try {
                nextIdentity = await establishProjectPolicyAccess(
                  identity.tenantId,
                  activeProject,
                  controller.signal,
                );
              } catch (accessReason) {
                if (!isCurrent()) return;
                if (accessReason instanceof GatewayError &&
                    (accessReason.status === 403 || accessReason.status === 404))
                  clearPolicyState('denied', false, false, true);
                else
                  setDetailError('The saved Project Policy access expired. Try again.');
                return;
              }
            } else {
              const recoveryIdentityEpoch = identityEpochRef.current;
              const recoveryRequestGeneration = requestGenerationRef.current;
              const expectedRefresh = expectPolicyRefreshChange(identity.tenantId);
              const refreshResult = await refreshPlatformPolicySession();
              if (!isCurrentRecovery(
                recoveryIdentityEpoch,
                recoveryRequestGeneration,
                identity.tenantId,
                expectedRefresh,
                refreshResult,
              ) || !refreshResult.refreshed) return;
              try {
                nextIdentity = await establishProjectPolicyAccess(
                  identity.tenantId,
                  activeProject,
                  controller.signal,
                );
              } catch {
                if (isCurrent()) clearPolicyState('denied', false, false, true);
                return;
              }
            }
            if (!isCurrent() || !sameIdentity(nextIdentity.identity, identity)) return;
            policyIdentityRef.current = nextIdentity.identity;
            setProjects(nextIdentity.projects);
            canAuthorRef.current = nextIdentity.canAuthor;
            setCanAuthor(nextIdentity.canAuthor);
            continue;
          }
          if (isCurrent())
            setDetailError('The saved Project Policy could not load. Try again.');
          return;
        } finally {
          if (currentRequestRef.current === controller &&
              (retried || !isCurrentRequest(identityEpoch, requestGeneration, controller))) {
            setDetailLoading(false);
          }
        }
      }
    })().finally(() => {
      if (currentRequestRef.current === controller) {
        currentRequestRef.current = null;
        setDetailLoading(false);
      }
    });
  }, [
    clearPolicyState,
    establishProjectPolicyAccess,
    expectPolicyRefreshChange,
    isCurrentRecovery,
    isCurrentRequest,
    readProjectNativeAcsPolicy,
    refreshPlatformPolicySession,
    setDetailError,
    setDetailLoading,
    setAuthorized,
    setPageStatus,
  ]);

  const waitForActiveRunCheck = useCallback(async (
    signal: AbortSignal,
    isStillCurrent: () => boolean,
  ): Promise<boolean> => {
    const MAX_WAIT_MS = 30_000;
    const deadline = Date.now() + MAX_WAIT_MS;
    while (!signal.aborted &&
        isStillCurrent() &&
        (statusRef.current === 'checking' ||
          detailLoadingRef.current ||
          activeRunCheckControllerRef.current !== null)) {
      const remaining = deadline - Date.now();
      if (remaining <= 0) return false;
      await new Promise<void>((resolve) => {
        let settled = false;
        const finish = () => {
          if (settled) return;
          settled = true;
          window.clearTimeout(timer);
          signal.removeEventListener('abort', finish);
          runCheckWaitersRef.current.delete(finish);
          resolve();
        };
        const timer = window.setTimeout(finish, remaining);
        signal.addEventListener('abort', finish, { once: true });
        runCheckWaitersRef.current.add(finish);
      });
    }
    return !signal.aborted &&
      isStillCurrent() &&
      statusRef.current === 'ready' &&
      authorizedRef.current &&
      detailErrorRef.current === null &&
      detailRef.current !== null &&
      detailRef.current.policyId === revisionSelectionRef.current?.policyId &&
      detailRef.current.revision === revisionSelectionRef.current?.revision.revision &&
      detailRef.current.contentSha256 === revisionSelectionRef.current?.revision.contentSha256;
  }, []);

  const downloadSavedRevision = useCallback(() => {
    const identity = policyIdentityRef.current;
    const selection = revisionSelectionRef.current;
    const loadedDetail = detailRef.current;
    const selectedTenant = tenantRef.current.trim();
    let session = latestAuthRef.current.session;
    const authSessionEpoch = latestAuthRef.current.authSessionEpoch;
    const authorizationContext = latestAuthRef.current.authorizationContext;
    if (scopeRef.current !== 'platform' ||
        !authorizedRef.current ||
        statusRef.current !== 'ready' ||
        routePathRef.current !== '/policies' ||
        !selectedTenant ||
        !identity ||
        !selection ||
        !loadedDetail ||
        loadedDetail.policyId !== selection.policyId ||
        loadedDetail.revision !== selection.revision.revision ||
        loadedDetail.contentSha256 !== selection.revision.contentSha256 ||
        loadedDetail.createdAt !== selection.revision.createdAt)
      return;

    const previousAuthSessionGeneration = latestAuthRef.current.authSessionGeneration;
    const previousUnboundSessionGeneration = latestAuthRef.current.unboundSessionGeneration;
    let expectedAuthSessionGeneration = previousAuthSessionGeneration;
    let expectedUnboundSessionGeneration = previousUnboundSessionGeneration;
    let retriedGateway401 = false;
    let sessionRefreshedInSameEpoch = false;
    exportControllerRef.current?.abort();
    const controller = new AbortController();
    exportControllerRef.current = controller;
    const exportGeneration = ++exportGenerationRef.current;
    setSavedRevisionDownloadError(null);
    setSavedRevisionDownloadLoading(true);

    const isSameSelection = () =>
      revisionSelectionRef.current !== null &&
      revisionSelectionRef.current.policyId === selection.policyId &&
      revisionSelectionRef.current.snapshotRevision === selection.snapshotRevision &&
      revisionSelectionRef.current.revision.revision === selection.revision.revision &&
      revisionSelectionRef.current.revision.contentSha256 === selection.revision.contentSha256 &&
      revisionSelectionRef.current.revision.createdAt === selection.revision.createdAt;

    const isPollingActive = () =>
      statusRef.current === 'checking' ||
      detailLoadingRef.current ||
      activeRunCheckControllerRef.current !== null;

    const isCurrentContext = (allowRecoveryGenerations = false) =>
      exportGenerationRef.current === exportGeneration &&
      exportControllerRef.current === controller &&
      !controller.signal.aborted &&
      routePathRef.current === '/policies' &&
      scopeRef.current === 'platform' &&
      tenantRef.current.trim() === selectedTenant &&
      (allowRecoveryGenerations
        ? (revisionSelectionRef.current === null || isSameSelection())
        : isSameSelection()) &&
      (allowRecoveryGenerations || sessionRefreshedInSameEpoch
        ? (latestAuthRef.current.session !== null &&
           latestAuthRef.current.session.binding === (session?.binding ?? null))
        : latestAuthRef.current.session === session) &&
      latestAuthRef.current.authSessionEpoch === authSessionEpoch &&
      ((allowRecoveryGenerations || sessionRefreshedInSameEpoch) &&
        latestAuthRef.current.authorizationContext === null
        ? true
        : (latestAuthRef.current.authorizationContext?.issuer === authorizationContext?.issuer &&
           latestAuthRef.current.authorizationContext?.actorId === authorizationContext?.actorId &&
           latestAuthRef.current.authorizationContext?.tenantId === authorizationContext?.tenantId &&
           latestAuthRef.current.authorizationContext?.membershipRevision ===
             authorizationContext?.membershipRevision)) &&
      (allowRecoveryGenerations ||
        ((latestAuthRef.current.authSessionGeneration === expectedAuthSessionGeneration ||
          (sessionRefreshedInSameEpoch &&
           latestAuthRef.current.authSessionGeneration === previousAuthSessionGeneration)) &&
         (latestAuthRef.current.unboundSessionGeneration === expectedUnboundSessionGeneration ||
          (sessionRefreshedInSameEpoch &&
           latestAuthRef.current.unboundSessionGeneration === previousUnboundSessionGeneration))));

    const syncRecoveredSession = (
      nextAuthGeneration = latestAuthRef.current.authSessionGeneration,
      nextUnboundGeneration = latestAuthRef.current.unboundSessionGeneration,
    ) => {
      const current = latestAuthRef.current;
      if (current.authSessionEpoch !== authSessionEpoch ||
          current.session === null ||
          current.session.binding !== (session?.binding ?? null) ||
          (current.authorizationContext !== null &&
           (current.authorizationContext.issuer !== authorizationContext?.issuer ||
            current.authorizationContext.actorId !== authorizationContext?.actorId ||
            current.authorizationContext.tenantId !== authorizationContext?.tenantId ||
            current.authorizationContext.membershipRevision !==
              authorizationContext?.membershipRevision)))
        return false;
      if (nextAuthGeneration !== expectedAuthSessionGeneration ||
          nextUnboundGeneration !== expectedUnboundSessionGeneration ||
          current.session !== session)
        sessionRefreshedInSameEpoch = true;
      expectedAuthSessionGeneration = nextAuthGeneration;
      expectedUnboundSessionGeneration = nextUnboundGeneration;
      session = current.session;
      return true;
    };

    const isReadyExport = () =>
      isCurrentContext() &&
      authorizedRef.current &&
      statusRef.current === 'ready' &&
      detailErrorRef.current === null &&
      policyIdentityRef.current !== null &&
      sameIdentity(policyIdentityRef.current, identity);

    const isCurrentDenial = () =>
      isCurrentContext() &&
      (policyIdentityRef.current === null || sameIdentity(policyIdentityRef.current, identity));

    const fixedExportError = 'The saved Platform Policy revision could not be downloaded. Try again.';

    void (async () => {
      let url: string | null = null;
      try {
        let result: PlatformPolicyRevisionReadResult | null = null;
        let retriedLocalExpiry = false;

        while (result === null) {
          if (!isCurrentContext()) return;
          try {
            const readResult = await readPlatformPolicyRevision(
              identity.tenantId,
              selection.revision.revision,
              controller.signal,
            );
            if (!isCurrentContext(isPollingActive())) return;
            verifyRevision(readResult, selection);
            result = readResult;
          } catch (reason) {
            if (reason instanceof GatewayError && reason.status === 403) {
              if (isCurrentDenial())
                clearPolicyState('denied');
              return;
            }
            if (!isCurrentContext(isPollingActive())) return;

            if (reason instanceof GatewayError &&
                reason.status === 401 &&
                isGateway401(reason) &&
                !retriedGateway401) {
              retriedGateway401 = true;
              clearPolicyState('checking', false, true);
              const recoveryIdentityEpoch = identityEpochRef.current;
              const recoveryRequestGeneration = requestGenerationRef.current;
              const expectedRefresh = expectPolicyRefreshChange(identity.tenantId);
              const refreshResult = await refreshPlatformPolicySession();
              if (!isCurrentRecovery(
                recoveryIdentityEpoch,
                recoveryRequestGeneration,
                identity.tenantId,
                expectedRefresh,
                refreshResult,
              ) || !isCurrentContext(true) ||
                  !syncRecoveredSession(
                    refreshResult.authSessionGeneration,
                    refreshResult.unboundSessionGeneration,
                  ))
                return;
              if (!refreshResult.refreshed) {
                setPageStatus('unavailable');
                setSavedRevisionDownloadError(fixedExportError);
                return;
              }
              await runCheckRef.current?.(
                identity.tenantId,
                identity,
                1,
                { kind: 'revision', selection },
              );
              if (!syncRecoveredSession() ||
                  !isCurrentContext(true) ||
                  !authorizedRef.current ||
                  statusRef.current !== 'ready' ||
                  detailErrorRef.current !== null ||
                  policyIdentityRef.current === null ||
                  !sameIdentity(policyIdentityRef.current, identity) ||
                  !isSameSelection())
                return;
              continue;
            }

            if (reason instanceof GatewayError &&
                reason.status === 401 &&
                reason.code === 'policy_access_expired' &&
                !retriedLocalExpiry) {
              retriedLocalExpiry = true;
              if (isPollingActive()) {
                const restored = await waitForActiveRunCheck(
                  controller.signal,
                  () => isCurrentContext(true),
                );
                if (!restored || !syncRecoveredSession() || !isReadyExport()) return;
                continue;
              }
              setSavedRevisionDownloadError(fixedExportError);
              return;
            }

            if (statusRef.current === 'denied' ||
                statusRef.current === 'unavailable' ||
                statusRef.current === 'needsTenant' ||
                detailErrorRef.current !== null)
              return;
            setSavedRevisionDownloadError(fixedExportError);
            return;
          }
        }

        const documentBytes = await buildPlatformPolicySavedRevisionExportDocument(result);
        if (!isCurrentContext(isPollingActive())) return;

        if (isPollingActive()) {
          const restored = await waitForActiveRunCheck(
            controller.signal,
            () => isCurrentContext(true),
          );
          if (!restored || !syncRecoveredSession()) {
            if (isCurrentContext() && statusRef.current === 'checking')
              setSavedRevisionDownloadError(fixedExportError);
            return;
          }
        }

        if (!isReadyExport()) return;

        const blobBytes = new Uint8Array(documentBytes.byteLength);
        blobBytes.set(documentBytes);
        const blob = new Blob([blobBytes.buffer], { type: 'application/json' });
        url = URL.createObjectURL(blob);
        const link = document.createElement('a');
        link.href = url;
        link.download = `platform-policy-revision-${result.revision}.json`;
        if (!isReadyExport()) return;
        link.click();
      } catch {
        if (!isCurrentContext()) return;
        if (statusRef.current === 'denied' ||
            statusRef.current === 'unavailable' ||
            statusRef.current === 'needsTenant' ||
            detailErrorRef.current !== null)
          return;
        setSavedRevisionDownloadError(fixedExportError);
      } finally {
        if (url !== null) URL.revokeObjectURL(url);
        if (exportControllerRef.current === controller) {
          exportControllerRef.current = null;
          setSavedRevisionDownloadLoading(false);
        }
      }
    })();
  }, [
    clearPolicyState,
    expectPolicyRefreshChange,
    isCurrentRecovery,
    readPlatformPolicyRevision,
    refreshPlatformPolicySession,
    setPageStatus,
    waitForActiveRunCheck,
  ]);

  const loadMore = useCallback(() => {
    const currentPage = historyRef.current;
    const identity = policyIdentityRef.current;
    if (scopeRef.current !== 'platform' ||
        !authorizedRef.current ||
        statusRef.current !== 'ready' ||
        !currentPage?.nextCursor ||
        !currentPage.policyId ||
        currentPage.snapshotRevision === null ||
        !identity ||
        currentRequestRef.current)
      return;
    const cursor = currentPage.nextCursor;
    const controller = new AbortController();
    currentRequestRef.current = controller;
    const identityEpoch = identityEpochRef.current;
    const requestGeneration = ++requestGenerationRef.current;
    setHistoryLoading(true);
    setHistoryError(null);
    void (async () => {
      try {
        const page = await getPlatformPolicyRevisionHistory(
          identity.tenantId,
          { cursor, signal: controller.signal },
        );
        if (!isCurrentRequest(identityEpoch, requestGeneration, controller)) return;
        if (!sameLineage(page, currentPage))
          throw new Error('The Platform Policy history changed. Reload the page.');
        const seen = new Set(currentPage.items.map((item) => item.revision));
        if (page.items.some((item) => seen.has(item.revision)))
          throw new Error('The Platform Policy history is unavailable.');
        setHistory({
          ...currentPage,
          items: [...currentPage.items, ...page.items],
          nextCursor: page.nextCursor,
        });
      } catch (reason) {
        if (!isCurrentRequest(identityEpoch, requestGeneration, controller)) return;
        if (reason instanceof GatewayError && reason.status === 403) {
          clearPolicyState('denied');
          return;
        }
        if (reason instanceof GatewayError &&
            reason.status === 401 &&
            isGateway401(reason)) {
          clearPolicyState('checking', false, true);
          const recoveryIdentityEpoch = identityEpochRef.current;
          const recoveryRequestGeneration = requestGenerationRef.current;
          const expectedRefresh = expectPolicyRefreshChange(identity.tenantId);
          const refreshResult = await refreshPlatformPolicySession();
          if (!isCurrentRecovery(
            recoveryIdentityEpoch,
            recoveryRequestGeneration,
            identity.tenantId,
            expectedRefresh,
            refreshResult,
          )) return;
          if (refreshResult.refreshed) {
            await runCheckRef.current?.(identity.tenantId, identity, 1, {
              kind: 'continuation',
              cursor,
              previousPage: currentPage,
            });
            return;
          }
        }
        if (reason instanceof TypeError) {
          setHistoryError('Additional Platform Policy revisions could not load. Try again.');
          return;
        }
        clearPolicyState('unavailable', false, true);
      } finally {
        if (currentRequestRef.current === controller) {
          currentRequestRef.current = null;
          setHistoryLoading(false);
        }
      }
    })();
  }, [
    getPlatformPolicyRevisionHistory,
    expectPolicyRefreshChange,
    refreshPlatformPolicySession,
    clearPolicyState,
    isCurrentRecovery,
    isCurrentRequest,
    setHistory,
  ]);

  const authSignature = JSON.stringify([
    auth.authSessionEpoch,
    auth.authSessionGeneration,
    auth.unboundSessionGeneration,
    Boolean(auth.session),
    auth.authorizationContext?.issuer ?? '',
    auth.authorizationContext?.actorId ?? '',
    auth.authorizationContext?.tenantId ?? '',
    auth.authorizationContext?.membershipRevision ?? 0,
  ]);

  useEffect(() => {
    const activeTenant = auth.authorizationContext?.tenantId ?? null;
    if (lastActiveContextSessionGenerationRef.current !== auth.authSessionGeneration) {
      lastActiveContextSessionGenerationRef.current = auth.authSessionGeneration;
      lastActiveContextTenantRef.current = activeTenant;
      if (activeTenant && !tenantWasSelectedRef.current)
        updateTenantId(activeTenant, false);
      return;
    }
    if (!activeTenant) return;
    const previousTenant = lastActiveContextTenantRef.current;
    lastActiveContextTenantRef.current = activeTenant;
    if (previousTenant && previousTenant !== activeTenant)
      updateTenantId(activeTenant, false);
    else if (!previousTenant && !tenantWasSelectedRef.current)
      updateTenantId(activeTenant, false);
  }, [
    auth.authSessionGeneration,
    auth.authorizationContext?.tenantId,
    updateTenantId,
  ]);

  useEffect(() => {
    if (!lastAuthSignatureRef.current) {
      lastAuthSignatureRef.current = authSignature;
      const selectedTenant = tenantRef.current.trim() || auth.authorizationContext?.tenantId || '';
      if (auth.session && selectedTenant && location.pathname !== '/policies')
        void runCheck(selectedTenant);
      return;
    }
    if (lastAuthSignatureRef.current === authSignature) return;
    lastAuthSignatureRef.current = authSignature;
    const expectedRefresh = expectedRefreshChangeRef.current;
    const refreshNotification =
      expectedRefresh &&
      expectedRefresh.authSessionGeneration === auth.authSessionGeneration &&
      expectedRefresh.unboundSessionGeneration === auth.unboundSessionGeneration &&
      expectedRefresh.tenantId === tenantRef.current.trim() &&
      (!auth.authorizationContext ||
        (expectedRefresh.issuer === auth.authorizationContext.issuer &&
         expectedRefresh.actorId === auth.authorizationContext.actorId &&
         expectedRefresh.contextTenantId === auth.authorizationContext.tenantId));
    if (refreshNotification) {
      if (auth.authorizationContext)
        expectedRefreshChangeRef.current = null;
      return;
    }
    expectedRefreshChangeRef.current = null;
    const selectedTenant = tenantRef.current.trim() || auth.authorizationContext?.tenantId || '';
    const previousPolicyIdentity = draftIdentityRef.current;
    const preserveDraft = !!auth.session &&
      !!previousPolicyIdentity &&
      draftScopeRef.current === scopeRef.current &&
      (scopeRef.current !== 'project' || draftProjectRef.current === projectRef.current) &&
      (scopeRef.current !== 'project' ||
        draftAuthSessionEpochRef.current === auth.authSessionEpoch) &&
      previousPolicyIdentity.tenantId === selectedTenant &&
      (!auth.authorizationContext ||
        (previousPolicyIdentity.issuer === auth.authorizationContext.issuer &&
         previousPolicyIdentity.actorId === auth.authorizationContext.actorId));
    clearPolicyState(auth.session ? 'checking' : 'idle', false, preserveDraft);
    if (auth.session && selectedTenant)
      void runCheck(selectedTenant, preserveDraft ? previousPolicyIdentity : null);
  }, [
    auth.authSessionGeneration,
    auth.authSessionEpoch,
    auth.authorizationContext,
    auth.authorizationContext?.actorId,
    auth.authorizationContext?.issuer,
    auth.authorizationContext?.membershipRevision,
    auth.authorizationContext?.tenantId,
    auth.session,
    authSignature,
    auth.unboundSessionGeneration,
    clearPolicyState,
    location.pathname,
    runCheck,
  ]);

  useEffect(() => {
    if (location.pathname !== '/policies') return;
    if (tenantRef.current)
      void runCheck(tenantRef.current);
    else
      clearPolicyState('needsTenant');
  }, [clearPolicyState, location.pathname, runCheck]);

  useEffect(() => {
    if (location.pathname === '/policies') return;
    downloadGenerationRef.current += 1;
    exportGenerationRef.current += 1;
    exportControllerRef.current?.abort();
    exportControllerRef.current = null;
    notifyRunCheckWaiters();
    revisionSelectionRef.current = null;
    identityEpochRef.current += 1;
    requestGenerationRef.current += 1;
    currentRequestRef.current?.abort();
    currentRequestRef.current = null;
  }, [location.pathname, notifyRunCheckWaiters]);

  useEffect(() => {
    const onVisibilityChange = () => {
      const nextVisible = document.visibilityState !== 'hidden';
      setVisible(nextVisible);
      if (nextVisible) {
        const selectedTenant = tenantRef.current.trim();
        if (selectedTenant) {
          const retryRead: RetryRead | undefined = scopeRef.current === 'project'
            ? (projectSelectionRef.current && projectDetailRef.current
                ? {
                    kind: 'project-current',
                    selection: projectSelectionRef.current,
                    hadDetail: true,
                  }
                : undefined)
            : (revisionSelectionRef.current
                ? { kind: 'revision', selection: revisionSelectionRef.current }
                : undefined);
          void runCheck(selectedTenant, policyIdentityRef.current, 0, retryRead);
        }
      }
    };
    document.addEventListener('visibilitychange', onVisibilityChange);
    return () => document.removeEventListener('visibilitychange', onVisibilityChange);
  }, [runCheck]);

  useEffect(() => {
    if (!visible) return;
    const timer = window.setInterval(() => {
      const selectedTenant = tenantRef.current.trim();
      if (selectedTenant) {
        const retryRead: RetryRead | undefined = scopeRef.current === 'project'
          ? (projectSelectionRef.current && projectDetailRef.current
              ? {
                  kind: 'project-current',
                  selection: projectSelectionRef.current,
                  hadDetail: true,
                }
              : undefined)
          : (revisionSelectionRef.current
              ? { kind: 'revision', selection: revisionSelectionRef.current }
              : undefined);
        void runCheck(selectedTenant, policyIdentityRef.current, 0, retryRead);
      }
    }, 60_000);
    return () => window.clearInterval(timer);
  }, [runCheck, visible]);

  useEffect(() => {
    if (!focusAfterHideRef.current || authorized) return;
    focusAfterHideRef.current = false;
    window.setTimeout(() => {
      const retry = document.querySelector<HTMLButtonElement>('[data-platform-policies-retry]');
      const target = retry && !retry.disabled
        ? retry
        : document.querySelector<HTMLElement>('[data-platform-policies-heading]') ??
        document.querySelector<HTMLElement>('main[aria-label="Main content"]');
      target?.focus();
    }, 0);
  }, [authorized, status]);

  const value = useMemo<PlatformPoliciesControllerValue>(() => ({
    scope,
    setScope,
    tenantId,
    setTenantId,
    projectId,
    setProjectId,
    projects,
    status,
    authorized,
    canAuthor,
    platformNavigationAuthorized,
    history,
    historyLoading,
    historyError,
    detail,
    detailLoading,
    detailError,
    projectPolicyRows,
    projectPolicySelection,
    projectDetail,
    savedRevisionDownloadLoading,
    savedRevisionDownloadError,
    draftManifest,
    draftFiles,
    draftGeneration,
    draftError,
    validation,
    validationLoading,
    retry,
    viewRevision,
    viewProjectPolicy,
    setDraftManifest,
    addDraftFile,
    removeDraftFile,
    setDraftFilePath,
    setDraftFileContent,
    importDraft,
    loadDraftFromSavedSource,
    downloadDraft,
    downloadSavedRevision,
    validateDraft,
    loadMore,
  }), [
    addDraftFile,
    authorized,
    canAuthor,
    platformNavigationAuthorized,
    detail,
    detailError,
    detailLoading,
    projectDetail,
    projectPolicyRows,
    projectPolicySelection,
    savedRevisionDownloadError,
    savedRevisionDownloadLoading,
    draftError,
    draftFiles,
    draftGeneration,
    draftManifest,
    history,
    historyError,
    historyLoading,
    loadMore,
    retry,
    removeDraftFile,
    setDraftFileContent,
    setDraftFilePath,
    setDraftManifest,
    setTenantId,
    status,
    tenantId,
    importDraft,
    loadDraftFromSavedSource,
    downloadDraft,
    downloadSavedRevision,
    validateDraft,
    validation,
    validationLoading,
    viewRevision,
    viewProjectPolicy,
    scope,
    setScope,
    projectId,
    setProjectId,
    projects,
  ]);

  return (
    <PlatformPoliciesControllerContext.Provider value={value}>
      {children}
    </PlatformPoliciesControllerContext.Provider>
  );
}

// eslint-disable-next-line react-refresh/only-export-components
export function usePlatformPoliciesController(): PlatformPoliciesControllerValue {
  const value = useContext(PlatformPoliciesControllerContext);
  if (!value) throw new Error('Platform Policies requires its application controller.');
  return value;
}
