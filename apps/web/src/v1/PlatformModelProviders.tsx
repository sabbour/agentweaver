import {
  Badge,
  Button,
  Checkbox,
  Dropdown,
  Field,
  Input,
  MessageBar,
  MessageBarBody,
  Option,
  Radio,
  RadioGroup,
  Spinner,
  Text,
} from '@fluentui/react-components';
import { AddRegular, EditRegular, Eye24Regular, EyeOff24Regular } from '@fluentui/react-icons';
import {
  useCallback,
  useEffect,
  useLayoutEffect,
  useMemo,
  useRef,
  useState,
  type FormEvent,
} from 'react';
import { PageSection } from '../components/ui/PageSection';
import { AppDialog } from '../components/ui/AppDialog';
import { useAuth } from './AuthContext';
import { GatewayError, gatewayClient } from './api';
import type {
  ModelProviderCredentialOperationStatusResponse,
  ModelProviderCredentialResponse,
  ModelProviderCredentialStatusResponse,
  PlatformModelProviderDraft,
  ProjectModelProviderDraftSaveRequest,
} from './contracts';
import { errorMessage } from './errors';
import { ErrorNotice, Loading } from './pageParts';
import {
  createProjectCredentialOperationStore,
  requireModelProviderCredentialStatus,
  type ProjectCredentialOperation,
  type ProjectCredentialOperationKey,
} from './projectCredentialOperations';
import {
  hostRequestApprovalStatusLabel,
  hostRequestHostText,
  hostRequestPortText,
  hostRequestStatusLabel,
} from './modelProviderEgress';

type ProviderType = 'openai' | 'azure' | 'anthropic';
type PricingChoice = '' | 'manual' | 'saved' | 'clear';
type PricingStatus = 'missing' | 'attached' | 'unavailable';

interface Editor {
  name: string;
  type: ProviderType;
  baseUrl: string;
  model: string;
  wireApi: 'responses' | 'completions';
  azureApiVersion: string;
  reasoningEfforts: string;
  promptCapacityTokens: string;
  apiKey: string;
  pricingChoice: PricingChoice;
  rateCardId: string;
  rateCardVersion: string;
  inputRate: string;
  outputRate: string;
  priceSourceUrl: string;
  clearConfirmed: boolean;
}

interface AccessSnapshot {
  sessionEpoch: number;
  tenant: string;
  actorId: string | null;
  issuer: string | null;
}

class StaleRequestError extends Error {
  constructor() {
    super('The platform session changed before the request was sent.');
    this.name = 'StaleRequestError';
  }
}

const PROVIDER_TYPES: Array<{ type: ProviderType; label: string; description: string }> = [
  { type: 'openai', label: 'Custom endpoint', description: 'Use an OpenAI-compatible endpoint, including vLLM or OpenRouter.' },
  { type: 'azure', label: 'Azure OpenAI', description: 'Use an Azure OpenAI resource, API version, and deployment.' },
  { type: 'anthropic', label: 'Anthropic', description: 'Use a hosted Claude model through the Messages API.' },
];
const TYPE_LABELS = Object.fromEntries(PROVIDER_TYPES.map((item) => [item.type, item.label])) as Record<ProviderType, string>;
const PAGE_SIZE = 50;

function emptyEditor(type: ProviderType = 'openai'): Editor {
  return {
    name: '',
    type,
    baseUrl: type === 'anthropic' ? 'https://api.anthropic.com' : '',
    model: '',
    wireApi: 'responses',
    azureApiVersion: type === 'azure' ? '2024-08-01-preview' : '',
    reasoningEfforts: '',
    promptCapacityTokens: '',
    apiKey: '',
    pricingChoice: '',
    rateCardId: '',
    rateCardVersion: '1',
    inputRate: '',
    outputRate: '',
    priceSourceUrl: '',
    clearConfirmed: false,
  };
}

function editorFromProvider(provider: PlatformModelProviderDraft): Editor {
  const type = PROVIDER_TYPES.some((item) => item.type === provider.type)
    ? provider.type as ProviderType
    : 'openai';
  const validPricing = pricingStatus(provider) === 'attached';
  return {
    ...emptyEditor(type),
    name: typeof provider.name === 'string' ? provider.name : '',
    baseUrl: typeof provider.base_url === 'string' ? provider.base_url : '',
    model: typeof provider.model === 'string' ? provider.model : '',
    wireApi: provider.wire_api === 'completions' ? 'completions' : 'responses',
    azureApiVersion: typeof provider.azure_api_version === 'string' ? provider.azure_api_version : '',
    reasoningEfforts: Array.isArray(provider.reasoning_efforts)
      ? provider.reasoning_efforts.filter((value): value is string => typeof value === 'string').join(', ')
      : '',
    promptCapacityTokens: typeof provider.prompt_capacity_tokens === 'number' &&
        Number.isSafeInteger(provider.prompt_capacity_tokens) &&
        provider.prompt_capacity_tokens > 0
      ? provider.prompt_capacity_tokens.toString()
      : '',
    rateCardId: validPricing ? provider.rate_card_id as string : '',
    rateCardVersion: validPricing ? provider.rate_card_version as string : '',
  };
}

function validRateCardIdentifier(value: unknown, maxLength: number): value is string {
  return typeof value === 'string' &&
    value.length > 0 &&
    value.length <= maxLength &&
    !/\s/.test(value) &&
    /^[A-Za-z0-9._:-]+$/.test(value);
}

function pricingStatus(provider: PlatformModelProviderDraft): PricingStatus {
  if (provider.rate_card_id === null && provider.rate_card_version === null) return 'missing';
  if (validRateCardIdentifier(provider.rate_card_id, 128) &&
      validRateCardIdentifier(provider.rate_card_version, 64)) return 'attached';
  return 'unavailable';
}

function validPositiveDecimal(value: string): boolean {
  if (!/^(?:0|[1-9]\d*)(?:\.\d+)?$/.test(value)) return false;
  const [whole = '', fraction = ''] = value.split('.');
  const digits = `${whole}${fraction}`;
  const coefficient = digits.replace(/^0+/, '').replace(/0+$/, '');
  if (!coefficient) return false;
  const exponent = digits.length - digits.replace(/0+$/, '').length - fraction.length;
  if (exponent < -28 || exponent > 28 || coefficient.length > 29) return false;
  const integerDigits = exponent > 0
    ? `${coefficient}${'0'.repeat(exponent)}`
    : coefficient;
  return integerDigits.length < 29 ||
    integerDigits.length === 29 &&
    integerDigits <= '79228162514264337593543950335';
}

function nextVersion(value: string): string {
  const match = /^(.*?)(\d+)$/.exec(value);
  return match ? `${match[1]}${BigInt(match[2]) + 1n}` : `${value}-2`;
}

function switchMode(pageMode: string | null): 'untouched' | 'copilot' | 'byok' {
  if (pageMode === 'active' || pageMode === 'byok') return 'byok';
  if (pageMode === 'explicitHosted' || pageMode === 'copilot') return 'copilot';
  return 'untouched';
}

function isPositiveSafeInt(value: unknown): value is number {
  return typeof value === 'number' && Number.isSafeInteger(value) && value > 0;
}

function rawManualRateCard(
  editor: Editor,
  id: string,
  version: string,
  retrievedOn: string,
): string {
  return `{"runtimeRateCardSchemaVersion":1,"rateCard":{"id":${JSON.stringify(id)},"version":${JSON.stringify(version)},"meterSource":"byok.tokens","unit":"USD","nanoUnitsPerUnit":1000000,"modelMultipliers":{${JSON.stringify(`${editor.model}|input`)}:${editor.inputRate},${JSON.stringify(`${editor.model}|output`)}:${editor.outputRate}}},"provenance":{"source":"manual","sourceUrl":${JSON.stringify(editor.priceSourceUrl)},"retrievedOn":${JSON.stringify(retrievedOn)}}}`;
}

function requirePlatformProvider(
  provider: PlatformModelProviderDraft,
): PlatformModelProviderDraft {
  if (provider.scope !== 'platform' || provider.projectId !== null || !provider.id)
    throw new Error('The Gateway returned a provider draft for a different scope.');
  return provider;
}

function requirePlatformCredentialResponse(
  response: ModelProviderCredentialResponse,
  providerId: string,
  expectedOperationId?: string,
): ModelProviderCredentialResponse {
  if (response.scope !== 'platform' ||
      response.projectId !== null ||
      response.providerId !== providerId ||
      (expectedOperationId !== undefined && response.operationId !== expectedOperationId)) {
    throw new Error('The service returned a credential response for a different scope or provider.');
  }
  return response;
}

function requirePlatformCredentialOperationStatus(
  response: ModelProviderCredentialOperationStatusResponse,
  providerId: string,
  expectedOperationId: string,
): ModelProviderCredentialOperationStatusResponse {
  if (response.scope !== 'platform' ||
      response.projectId !== null ||
      response.providerId !== providerId ||
      response.operationId !== expectedOperationId) {
    throw new Error('The service returned a credential operation status for a different scope or provider.');
  }
  return response;
}

function isPreClaimCredentialRejection(reason: unknown, isRecheck = false): boolean {
  if (!(reason instanceof GatewayError)) return false;
  if (reason.status === 400 || reason.status === 413 || reason.status === 415) return true;
  if (reason.status === 404 && reason.code === 'model_provider_draft_not_found') return true;
  if (isRecheck && reason.status === 404 && reason.code === 'credential_slot_not_found') return true;
  if (reason.status === 409 && reason.code === 'credential_slot_conflict') return true;
  if (reason.status === 503 && reason.code === 'credential_vault_unavailable') return true;
  return false;
}

/** Manages platform BYOK providers inside the existing Platform Settings page. */
export function PlatformModelProviders() {
  const {
    apiCall,
    apiCallOnce,
    projectCredentialOperations,
    projectDisableCredentialOperations,
    session,
    authSessionEpoch = 0,
    authorizationContext,
    isActiveSession,
    ensureSession,
    authorize,
    resolveAuthorizationContext,
  } = useAuth();
  const [fallbackOperationStore] = useState(() => createProjectCredentialOperationStore());
  const operationStore = projectCredentialOperations ?? fallbackOperationStore;
  const [fallbackDisableOperationStore] = useState(() => createProjectCredentialOperationStore());
  const disableOperationStore = projectDisableCredentialOperations ?? fallbackDisableOperationStore;
  const [access, setAccess] = useState<AccessSnapshot | null>(null);
  const [accessError, setAccessError] = useState<unknown>(null);
  const [checkingAccess, setCheckingAccess] = useState(true);
  const [forbidden, setForbidden] = useState(false);
  const [providers, setProviders] = useState<PlatformModelProviderDraft[]>([]);
  const [nextAfterProviderId, setNextAfterProviderId] = useState<string | null>(null);
  const [settingsRevision, setSettingsRevision] = useState<number | null>(null);
  const [mode, setMode] = useState<'untouched' | 'copilot' | 'byok'>('untouched');
  const [activeProviderId, setActiveProviderId] = useState<string | null>(null);
  const [activeProviderRevision, setActiveProviderRevision] = useState<number | null>(null);
  const [detailReplacedProviderIds, setDetailReplacedProviderIds] = useState<ReadonlySet<string>>(() => new Set());
  const [loading, setLoading] = useState(false);
  const [loadError, setLoadError] = useState<unknown>(null);
  const [switchConflictError, setSwitchConflictError] = useState<unknown>(null);
  const [pickerOpen, setPickerOpen] = useState(false);
  const [typeQuery, setTypeQuery] = useState('');
  const [editor, setEditor] = useState<Editor | null>(null);
  const [editingProvider, setEditingProvider] = useState<PlatformModelProviderDraft | null>(null);
  const [showKey, setShowKey] = useState(false);
  const [saving, setSaving] = useState(false);
  const [saveError, setSaveError] = useState<unknown>(null);
  const [switching, setSwitching] = useState<string | 'copilot' | null>(null);
  const [pendingSwitchReload, setPendingSwitchReload] = useState<{
    snapshot: AccessSnapshot;
    preserveConflict: boolean;
    conflictError?: unknown;
  } | null>(null);
  const [notice, setNotice] = useState<string | null>(null);
  const [credentialStatus, setCredentialStatus] = useState<{
    status: ModelProviderCredentialResponse['status'];
    providerId: string;
    providerState?: string | null;
  } | null>(null);
  const [credentialActionError, setCredentialActionError] = useState<unknown>(null);
  const [credentialRevisions, setCredentialRevisions] = useState<Record<string, number>>({});
  const [operationRevision, setOperationRevision] = useState(0);
  const [confirmingResetProviderId, setConfirmingResetProviderId] = useState<string | null>(null);
  const [editCredentialStatus, setEditCredentialStatus] = useState<ModelProviderCredentialStatusResponse | null>(null);
  const [editCredentialStatusLoading, setEditCredentialStatusLoading] = useState(false);
  const [editCredentialStatusError, setEditCredentialStatusError] = useState<unknown>(null);
  const [rotatingProvider, setRotatingProvider] = useState<PlatformModelProviderDraft | null>(null);
  const [rotationStatus, setRotationStatus] = useState<ModelProviderCredentialStatusResponse | null>(null);
  const [rotationStatusLoading, setRotationStatusLoading] = useState(false);
  const [rotationStatusError, setRotationStatusError] = useState<unknown>(null);
  const [rotationApiKey, setRotationApiKey] = useState('');
  const [showRotationKey, setShowRotationKey] = useState(false);
  const [rotationSaving, setRotationSaving] = useState(false);
  const [rotationError, setRotationError] = useState<unknown>(null);
  const [disablingProvider, setDisablingProvider] = useState<PlatformModelProviderDraft | null>(null);
  const [disableStatus, setDisableStatus] = useState<ModelProviderCredentialStatusResponse | null>(null);
  const [disableStatusLoading, setDisableStatusLoading] = useState(false);
  const [disableStatusError, setDisableStatusError] = useState<unknown>(null);
  const [disableSaving, setDisableSaving] = useState(false);
  const [disableError, setDisableError] = useState<unknown>(null);
  const metadataOperation = useRef<{ fingerprint: string; operationId: string } | null>(null);
  const mountedRef = useRef(true);
  const clearPendingKeyRef = useRef<(() => void) | null>(null);
  const clearPendingRotationKeyRef = useRef<(() => void) | null>(null);
  const requestGeneration = useRef(0);
  const rotationGeneration = useRef(0);
  const rotationTriggerRef = useRef<HTMLButtonElement | null>(null);
  const disableGeneration = useRef(0);
  const disableActionGeneration = useRef(0);
  const disableTriggerRef = useRef<HTMLButtonElement | null>(null);
  const sectionHeadingRef = useRef<HTMLHeadingElement | null>(null);
  const switchGenerationRef = useRef(0);
  const switchingRef = useRef(false);
  const loadedSwitchSnapshotRef = useRef<{
    mode: 'untouched' | 'copilot' | 'byok';
    activeProviderId: string | null;
    activeProviderRevision: number | null;
    settingsRevision: number | null;
  } | null>(null);
  const editorGeneration = useRef(0);
  const focusPricingProviderId = useRef<string | null>(null);
  const pricingGroupRef = useRef<HTMLDivElement>(null);
  const accessGeneration = useRef(0);
  const hasUnboundSession = Boolean(session && !session.binding);
  const sessionRef = useRef(session);
  const authSessionEpochRef = useRef(authSessionEpoch);
  const observedIdentity = useRef<{
    tenantId: string | null;
    actorId: string | null;
    issuer: string | null;
  } | null>(null);
  const confirmedIdentityRef = useRef<{
    tenantId: string | null;
    actorId: string | null;
    issuer: string | null;
  }>({
    tenantId: authorizationContext?.tenantId ?? null,
    actorId: authorizationContext?.actorId ?? null,
    issuer: authorizationContext?.issuer ?? null,
  });

  useLayoutEffect(() => {
    sessionRef.current = session;
  }, [session]);

  useLayoutEffect(() => {
    authSessionEpochRef.current = authSessionEpoch;
  }, [authSessionEpoch]);

  useLayoutEffect(() => {
    confirmedIdentityRef.current = {
      tenantId: authorizationContext?.tenantId ?? null,
      actorId: authorizationContext?.actorId ?? null,
      issuer: authorizationContext?.issuer ?? null,
    };
  }, [authorizationContext?.tenantId, authorizationContext?.actorId, authorizationContext?.issuer]);

  useEffect(() => {
    mountedRef.current = true;
    return () => {
      mountedRef.current = false;
      clearPendingKeyRef.current?.();
      clearPendingKeyRef.current = null;
      clearPendingRotationKeyRef.current?.();
      clearPendingRotationKeyRef.current = null;
      requestGeneration.current += 1;
      editorGeneration.current += 1;
      rotationGeneration.current += 1;
      disableGeneration.current += 1;
      disableActionGeneration.current += 1;
      accessGeneration.current += 1;
    };
  }, []);

  const clearRows = useCallback(() => {
    clearPendingKeyRef.current?.();
    clearPendingKeyRef.current = null;
    clearPendingRotationKeyRef.current?.();
    clearPendingRotationKeyRef.current = null;
    requestGeneration.current += 1;
    switchGenerationRef.current += 1;
    switchingRef.current = false;
    loadedSwitchSnapshotRef.current = null;
    editorGeneration.current += 1;
    rotationGeneration.current += 1;
    disableGeneration.current += 1;
    disableActionGeneration.current += 1;
    focusPricingProviderId.current = null;
    setProviders([]);
    setNextAfterProviderId(null);
    setSettingsRevision(null);
    setMode('untouched');
    setActiveProviderId(null);
    setActiveProviderRevision(null);
    setDetailReplacedProviderIds(new Set());
    setSwitching(null);
    setPendingSwitchReload(null);
    setEditor(null);
    setEditingProvider(null);
    setShowKey(false);
    setSaveError(null);
    setCredentialStatus(null);
    setCredentialActionError(null);
    setCredentialRevisions({});
    setConfirmingResetProviderId(null);
    setEditCredentialStatus(null);
    setEditCredentialStatusLoading(false);
    setEditCredentialStatusError(null);
    setRotatingProvider(null);
    setRotationStatus(null);
    setRotationStatusLoading(false);
    setRotationStatusError(null);
    setRotationApiKey('');
    setShowRotationKey(false);
    setRotationSaving(false);
    setRotationError(null);
    rotationTriggerRef.current = null;
    setDisablingProvider(null);
    setDisableStatus(null);
    setDisableStatusLoading(false);
    setDisableStatusError(null);
    setDisableSaving(false);
    setDisableError(null);
    disableTriggerRef.current = null;
    metadataOperation.current = null;
    setLoadError(null);
    setSwitchConflictError(null);
    setLoading(false);
  }, []);

  const denyProviderControls = useCallback((reason: unknown): boolean => {
    if (!(reason instanceof GatewayError) || reason.status !== 403) return false;
    clearRows();
    setForbidden(true);
    return true;
  }, [clearRows]);

  const handleAccessFailure = useCallback((reason: unknown): boolean => {
    if (denyProviderControls(reason)) return true;
    if (!(reason instanceof GatewayError) || reason.status !== 401) return false;
    clearRows();
    setAccess(null);
    setAccessError(reason);
    return true;
  }, [clearRows, denyProviderControls]);

  useEffect(() => {
    const generation = ++accessGeneration.current;
    const timer = window.setTimeout(() => {
      clearRows();
      setAccess(null);
      setForbidden(false);
      setAccessError(null);
      setCheckingAccess(true);
      const currentSession = sessionRef.current;
      if (!hasUnboundSession || !currentSession || currentSession.binding) {
        setCheckingAccess(false);
        return;
      }
      void (async () => {
        try {
          const context = await resolveAuthorizationContext();
          const liveSession = sessionRef.current;
          if (generation !== accessGeneration.current ||
              !mountedRef.current ||
              !context || !liveSession || liveSession.binding || !isActiveSession(liveSession))
            return;
          confirmedIdentityRef.current = {
            tenantId: context.tenantId,
            actorId: context.actorId ?? null,
            issuer: context.issuer ?? null,
          };
          setAccess({
            sessionEpoch: authSessionEpochRef.current,
            tenant: context.tenantId,
            actorId: context.actorId ?? null,
            issuer: context.issuer ?? null,
          });
        } catch (reason) {
          if (generation === accessGeneration.current && mountedRef.current) setAccessError(reason);
        } finally {
          if (generation === accessGeneration.current && mountedRef.current) setCheckingAccess(false);
        }
      })();
    }, 0);
    return () => window.clearTimeout(timer);
  }, [
    authSessionEpoch,
    clearRows,
    hasUnboundSession,
    isActiveSession,
    resolveAuthorizationContext,
  ]);

  useEffect(() => {
    const tenantId = authorizationContext?.tenantId ?? null;
    if (tenantId === null) return;
    const current = {
      tenantId,
      actorId: authorizationContext?.actorId ?? null,
      issuer: authorizationContext?.issuer ?? null,
    };
    const previous = observedIdentity.current;
    observedIdentity.current = current;
    if (previous !== null && (
      current.tenantId !== previous.tenantId ||
      (previous.actorId !== null && current.actorId !== previous.actorId) ||
      (previous.issuer !== null && current.issuer !== previous.issuer)
    )) {
      requestGeneration.current += 1;
      const timer = window.setTimeout(() => {
        clearRows();
        setAccess(null);
        setForbidden(false);
      }, 0);
      return () => window.clearTimeout(timer);
    }
  }, [
    authorizationContext?.actorId,
    authorizationContext?.issuer,
    authorizationContext?.tenantId,
    clearRows,
  ]);

  const isSameConfirmedIdentity = useCallback((snapshot: AccessSnapshot): boolean => {
    const liveSession = sessionRef.current;
    const liveIdentity = confirmedIdentityRef.current;
    return (
      Boolean(liveSession && !liveSession.binding && isActiveSession(liveSession)) &&
      authSessionEpochRef.current === snapshot.sessionEpoch &&
      liveIdentity.tenantId === snapshot.tenant &&
      (liveIdentity.actorId === null || snapshot.actorId === null || liveIdentity.actorId === snapshot.actorId) &&
      (liveIdentity.issuer === null || snapshot.issuer === null || liveIdentity.issuer === snapshot.issuer)
    );
  }, [isActiveSession]);

  const isCurrent = useCallback((snapshot: AccessSnapshot): boolean => {
    return mountedRef.current && isSameConfirmedIdentity(snapshot);
  }, [isSameConfirmedIdentity]);

  const isTemporarilyUnconfirmedSameSession = useCallback((snapshot: AccessSnapshot): boolean => {
    const liveSession = sessionRef.current;
    const liveIdentity = confirmedIdentityRef.current;
    return (
      mountedRef.current &&
      Boolean(liveSession && !liveSession.binding && isActiveSession(liveSession)) &&
      authSessionEpochRef.current === snapshot.sessionEpoch &&
      liveIdentity.tenantId === null
    );
  }, [isActiveSession]);

  const boundCall = useCallback(async <T,>(
    snapshot: AccessSnapshot,
    operation: (token: string) => Promise<T>,
  ): Promise<T> => {
    if (!isCurrent(snapshot))
      throw new GatewayError(401, { code: 'platform_session_changed' }, 'The platform sign-in changed. Review the page and try again.');
    return apiCall(async (token, liveTenant) => {
      if (!isCurrent(snapshot) || liveTenant !== snapshot.tenant)
        throw new GatewayError(401, { code: 'platform_session_changed' }, 'The platform sign-in changed. Review the page and try again.');
      return operation(token);
    }, null);
  }, [apiCall, isCurrent]);

  const buildOperationKey = useCallback((
    snapshot: AccessSnapshot | null,
    providerId: string,
  ): ProjectCredentialOperationKey | null => {
    if (!snapshot || !snapshot.issuer || !snapshot.actorId || !snapshot.tenant || !providerId)
      return null;
    return {
      issuer: snapshot.issuer,
      actorId: snapshot.actorId,
      tenantId: snapshot.tenant,
      scope: 'platform',
      projectId: null,
      providerId,
    };
  }, []);

  const setStoredOperation = useCallback((
    key: ProjectCredentialOperationKey,
    operation: ProjectCredentialOperation,
  ) => {
    operationStore.set(key, operation);
    if (mountedRef.current) setOperationRevision((revision) => revision + 1);
  }, [operationStore]);

  const deleteStoredOperation = useCallback((key: ProjectCredentialOperationKey) => {
    operationStore.delete(key);
    if (mountedRef.current) setOperationRevision((revision) => revision + 1);
  }, [operationStore]);

  const setStoredDisableOperation = useCallback((
    key: ProjectCredentialOperationKey,
    operation: ProjectCredentialOperation,
  ) => {
    disableOperationStore.set(key, operation);
    if (mountedRef.current) setOperationRevision((revision) => revision + 1);
  }, [disableOperationStore]);

  const deleteStoredDisableOperation = useCallback((key: ProjectCredentialOperationKey) => {
    disableOperationStore.delete(key);
    if (mountedRef.current) setOperationRevision((revision) => revision + 1);
  }, [disableOperationStore]);

  const loadPage = useCallback(async (
    snapshot = access,
    afterProviderId: string | null = null,
    append = false,
    options?: { preserveConflict?: boolean },
  ): Promise<boolean> => {
    if (!snapshot || !isCurrent(snapshot)) return false;
    const generation = ++requestGeneration.current;
    const resetToFirstPage = (preserveConflict: boolean) => {
      loadedSwitchSnapshotRef.current = null;
      setProviders([]);
      setNextAfterProviderId(null);
      setSettingsRevision(null);
      setMode('untouched');
      setActiveProviderId(null);
      setActiveProviderRevision(null);
      setDetailReplacedProviderIds(new Set());
      if (!preserveConflict) setSwitchConflictError(null);
    };
    if (!append) resetToFirstPage(Boolean(options?.preserveConflict));
    setLoading(true);
    setLoadError(null);
    try {
      let targetAfter = afterProviderId;
      let isAppend = append;
      for (let pass = 0; pass < 2; pass += 1) {
        const page = await boundCall(snapshot, (token) =>
          gatewayClient.listPlatformByokProviderDrafts(
            token, PAGE_SIZE, targetAfter, snapshot.tenant,
          ));
        if (generation !== requestGeneration.current) return false;
        if (!isCurrent(snapshot)) {
          if (isTemporarilyUnconfirmedSameSession(snapshot)) {
            setPendingSwitchReload((current) => current ?? {
              snapshot,
              preserveConflict: Boolean(options?.preserveConflict),
            });
          }
          return false;
        }
        const rows = page.providers.map(requirePlatformProvider);
        const nextMode = switchMode(page.switchMode);
        const nextActiveProviderRevision = page.activeProviderRevision ?? null;
        if (isAppend) {
          const baseline = loadedSwitchSnapshotRef.current;
          if (!baseline ||
              baseline.mode !== nextMode ||
              baseline.activeProviderId !== page.activeProviderId ||
              baseline.activeProviderRevision !== nextActiveProviderRevision ||
              baseline.settingsRevision !== page.settingsRevision) {
            resetToFirstPage(false);
            targetAfter = null;
            isAppend = false;
            continue;
          }
        }
        loadedSwitchSnapshotRef.current = {
          mode: nextMode,
          activeProviderId: page.activeProviderId,
          activeProviderRevision: nextActiveProviderRevision,
          settingsRevision: page.settingsRevision,
        };
        setProviders((current) => isAppend ? [...current, ...rows] : rows);
        setNextAfterProviderId(page.nextAfterProviderId);
        setSettingsRevision(page.settingsRevision);
        setMode(nextMode);
        setActiveProviderId(page.activeProviderId);
        setActiveProviderRevision(nextActiveProviderRevision);
        if (!isAppend) setDetailReplacedProviderIds(new Set());
        setForbidden(false);
        return true;
      }
      return false;
    } catch (reason) {
      if (generation !== requestGeneration.current) return false;
      if (!isCurrent(snapshot)) {
        if (isTemporarilyUnconfirmedSameSession(snapshot)) {
          if (reason instanceof GatewayError && (reason.status === 401 || reason.status === 403)) {
            handleAccessFailure(reason);
            return false;
          }
          setPendingSwitchReload((current) => current ?? {
            snapshot,
            preserveConflict: Boolean(options?.preserveConflict),
          });
        }
        return false;
      }
      if (!handleAccessFailure(reason)) {
        setLoadError(reason);
      }
      return false;
    } finally {
      if (generation === requestGeneration.current && mountedRef.current) setLoading(false);
    }
  }, [access, boundCall, handleAccessFailure, isCurrent, isTemporarilyUnconfirmedSameSession]);

  useEffect(() => {
    const timer = window.setTimeout(() => {
      if (access) void loadPage(access);
    }, 0);
    return () => window.clearTimeout(timer);
  }, [access, loadPage]);

  const switchPlatformSignIn = async (forceAuthorize = false) => {
    setAccessError(null);
    if (forceAuthorize) {
      await authorize(null);
      return;
    }
    if (!await ensureSession(null, true)) await authorize(null);
  };

  const filteredTypes = useMemo(() => {
    const query = typeQuery.trim().toLowerCase();
    return PROVIDER_TYPES.filter((item) =>
      !query || item.label.toLowerCase().includes(query) || item.description.toLowerCase().includes(query));
  }, [typeQuery]);

  const closeRotationForm = useCallback((restoreFocus = false) => {
    clearPendingRotationKeyRef.current?.();
    clearPendingRotationKeyRef.current = null;
    rotationGeneration.current += 1;
    setRotatingProvider(null);
    setRotationStatus(null);
    setRotationStatusLoading(false);
    setRotationStatusError(null);
    setRotationApiKey('');
    setShowRotationKey(false);
    setRotationSaving(false);
    setRotationError(null);
    if (restoreFocus) {
      const target = rotationTriggerRef.current;
      rotationTriggerRef.current = null;
      window.setTimeout(() => {
        if (!mountedRef.current) return;
        if (target && target.isConnected) {
          target.focus();
        } else {
          sectionHeadingRef.current?.focus();
        }
      }, 0);
    } else {
      rotationTriggerRef.current = null;
    }
  }, []);

  const loadRotationStatus = useCallback(async (
    snapshot: AccessSnapshot,
    providerId: string,
    generation: number,
  ) => {
    setRotationStatusLoading(true);
    setRotationStatusError(null);
    try {
      const raw = await boundCall(snapshot, (token) =>
        gatewayClient.getPlatformByokProviderCredential(token, providerId, snapshot.tenant));
      if (generation !== rotationGeneration.current || !isCurrent(snapshot)) return;
      const checked = requireModelProviderCredentialStatus(raw, 'platform', null, providerId);
      setRotationStatus(checked);
    } catch (reason) {
      if (!isCurrent(snapshot)) return;
      if (handleAccessFailure(reason)) return;
      if (generation === rotationGeneration.current) {
        setRotationStatus(null);
        setRotationStatusError(reason);
      }
    } finally {
      if (mountedRef.current && generation === rotationGeneration.current && isCurrent(snapshot))
        setRotationStatusLoading(false);
    }
  }, [boundCall, handleAccessFailure, isCurrent]);

  const closeDisableDialog = useCallback((restoreFocus = false) => {
    disableGeneration.current += 1;
    setDisablingProvider(null);
    setDisableStatus(null);
    setDisableStatusLoading(false);
    setDisableStatusError(null);
    setDisableSaving(false);
    setDisableError(null);
    if (restoreFocus) {
      const target = disableTriggerRef.current;
      disableTriggerRef.current = null;
      window.setTimeout(() => {
        if (!mountedRef.current) return;
        if (target && target.isConnected) {
          target.focus();
        } else {
          sectionHeadingRef.current?.focus();
        }
      }, 0);
    } else {
      disableTriggerRef.current = null;
    }
  }, []);

  const loadDisableStatus = useCallback(async (
    snapshot: AccessSnapshot,
    providerId: string,
    generation: number,
  ) => {
    setDisableStatusLoading(true);
    setDisableStatusError(null);
    try {
      const raw = await boundCall(snapshot, (token) =>
        gatewayClient.getPlatformByokProviderCredential(token, providerId, snapshot.tenant));
      if (generation !== disableGeneration.current || !isCurrent(snapshot)) return;
      const checked = requireModelProviderCredentialStatus(raw, 'platform', null, providerId);
      setDisableStatus(checked);
    } catch (reason) {
      if (!isCurrent(snapshot)) return;
      if (handleAccessFailure(reason)) return;
      if (generation === disableGeneration.current) {
        setDisableStatus(null);
        setDisableStatusError(reason);
      }
    } finally {
      if (mountedRef.current && generation === disableGeneration.current && isCurrent(snapshot))
        setDisableStatusLoading(false);
    }
  }, [boundCall, handleAccessFailure, isCurrent]);

  const startDisable = (
    provider: PlatformModelProviderDraft,
    triggerButton: HTMLButtonElement | null,
  ) => {
    if (!access || !isCurrent(access)) return;
    closeEditor();
    closeRotationForm(false);
    setPickerOpen(false);
    const generation = ++disableGeneration.current;
    disableTriggerRef.current = triggerButton;
    setDisablingProvider(provider);
    setDisableStatus(null);
    setDisableStatusLoading(false);
    setDisableStatusError(null);
    setDisableSaving(false);
    setDisableError(null);
    void loadDisableStatus(access, provider.id, generation);
  };

  const startRotate = (
    provider: PlatformModelProviderDraft,
    triggerButton: HTMLButtonElement | null,
  ) => {
    if (!access || !isCurrent(access)) return;
    closeEditor();
    closeDisableDialog(false);
    setPickerOpen(false);
    clearPendingRotationKeyRef.current?.();
    clearPendingRotationKeyRef.current = null;
    const generation = ++rotationGeneration.current;
    rotationTriggerRef.current = triggerButton;
    setRotatingProvider(provider);
    setRotationStatus(null);
    setRotationStatusError(null);
    setRotationApiKey('');
    setShowRotationKey(false);
    setRotationSaving(false);
    setRotationError(null);
    void loadRotationStatus(access, provider.id, generation);
  };

  const closeEditor = () => {
    editorGeneration.current += 1;
    focusPricingProviderId.current = null;
    setEditor(null);
    setEditingProvider(null);
    setEditCredentialStatus(null);
    setEditCredentialStatusLoading(false);
    setEditCredentialStatusError(null);
    setShowKey(false);
    setSaveError(null);
  };

  const startEdit = async (provider: PlatformModelProviderDraft, focusPricing = false) => {
    if (!access) return;
    closeRotationForm(false);
    closeDisableDialog(false);
    const snapshot = access;
    const generation = ++editorGeneration.current;
    const listGeneration = requestGeneration.current;
    focusPricingProviderId.current = null;
    setPickerOpen(false);
    setEditor(null);
    setEditingProvider(null);
    setEditCredentialStatus(null);
    setEditCredentialStatusLoading(false);
    setEditCredentialStatusError(null);
    setShowKey(false);
    setSaveError(null);
    setCredentialActionError(null);
    try {
      const latest = await boundCall(snapshot, (token) =>
        gatewayClient.getPlatformByokProviderDraft(token, provider.id, snapshot.tenant));
      if (generation !== editorGeneration.current ||
          listGeneration !== requestGeneration.current ||
          !isCurrent(snapshot)) return;
      const checked = requirePlatformProvider(latest);
      if (checked.id !== provider.id || checked.state !== 'Draft') {
        await loadPage(snapshot);
        return;
      }
      focusPricingProviderId.current = focusPricing ? checked.id : null;
      setEditingProvider(checked);
      setEditor(editorFromProvider(checked));
      setShowKey(false);
      setEditCredentialStatusLoading(true);
      try {
        const rawStatus = await boundCall(snapshot, (token) =>
          gatewayClient.getPlatformByokProviderCredential(token, checked.id, snapshot.tenant));
        if (generation !== editorGeneration.current ||
            listGeneration !== requestGeneration.current ||
            !isCurrent(snapshot)) return;
        setEditCredentialStatus(
          requireModelProviderCredentialStatus(rawStatus, 'platform', null, checked.id),
        );
      } catch (statusReason) {
        if (!isCurrent(snapshot)) return;
        if (handleAccessFailure(statusReason)) return;
        if (generation === editorGeneration.current &&
            listGeneration === requestGeneration.current) {
          setEditCredentialStatus(null);
          setEditCredentialStatusError(statusReason);
        }
      } finally {
        if (mountedRef.current &&
            generation === editorGeneration.current &&
            listGeneration === requestGeneration.current &&
            isCurrent(snapshot)) {
          setEditCredentialStatusLoading(false);
        }
      }
    } catch (reason) {
      if (!isCurrent(snapshot)) return;
      if (handleAccessFailure(reason)) return;
      if (generation === editorGeneration.current &&
          listGeneration === requestGeneration.current)
        setLoadError(reason);
    }
  };

  useLayoutEffect(() => {
    if (editor && editingProvider &&
        focusPricingProviderId.current === editingProvider.id &&
        pricingGroupRef.current) {
      pricingGroupRef.current.focus();
      focusPricingProviderId.current = null;
    }
  }, [editor, editingProvider]);

  const updateEditor = <K extends keyof Editor>(field: K, value: Editor[K]) => {
    setEditor((current) => current ? { ...current, [field]: value } : current);
    setSaveError(null);
  };

  const assertSaveReady = (value: Editor): string | null => {
    if (!value.name.trim() || !value.baseUrl.trim() || !value.model.trim())
      return 'Enter a display name, base URL, and model or deployment.';
    if (value.promptCapacityTokens.trim() &&
        (!Number.isSafeInteger(Number(value.promptCapacityTokens)) || Number(value.promptCapacityTokens) <= 0))
      return 'Prompt capacity must be a positive whole number.';
    if (editingProvider && !value.pricingChoice)
      return 'Choose whether to save manual prices, use the saved rate card, or clear it.';
    if (!value.pricingChoice)
      return 'Choose Save manual prices or Use a saved rate card.';
    if (value.pricingChoice === 'saved' && (!value.rateCardId.trim() || !value.rateCardVersion.trim()))
      return 'Enter the saved rate-card ID and version.';
    if (value.pricingChoice === 'saved' &&
        (!validRateCardIdentifier(value.rateCardId.trim(), 128) ||
         !validRateCardIdentifier(value.rateCardVersion.trim(), 64)))
      return 'Use a rate-card ID of at most 128 characters and a version of at most 64 characters, with letters, digits, ".", "_", "-", or ":".';
    if (value.pricingChoice === 'manual' &&
        ((value.rateCardId.trim() && !validRateCardIdentifier(value.rateCardId.trim(), 128)) ||
         (value.rateCardVersion.trim() && !validRateCardIdentifier(value.rateCardVersion.trim(), 64))))
      return 'Use a rate-card ID of at most 128 characters and a version of at most 64 characters, with letters, digits, ".", "_", "-", or ":".';
    if (value.pricingChoice === 'manual' &&
        (!validPositiveDecimal(value.inputRate) || !validPositiveDecimal(value.outputRate) ||
         !value.priceSourceUrl.trim()))
      return 'Enter positive exact input and output rates and a source URL.';
    if (value.pricingChoice === 'clear' && !value.clearConfirmed)
      return 'Confirm that the saved rate-card link should be cleared.';
    return null;
  };

  const saveManualPricing = useCallback(async (
    snapshot: AccessSnapshot,
    value: Editor,
  ): Promise<{ rateCardId: string; rateCardVersion: string }> => {
    const id = value.rateCardId.trim() || `platform-byok-${crypto.randomUUID().replaceAll('-', '')}`;
    let version = value.rateCardVersion.trim() || '1';
    const retrievedOn = new Date().toISOString().slice(0, 10);
    for (let attempt = 0; attempt < 4; attempt += 1) {
      try {
        await boundCall(snapshot, (token) => gatewayClient.savePlatformManualRuntimeRateCard(
          token, id, version, rawManualRateCard(value, id, version, retrievedOn), snapshot.tenant,
        ));
        return { rateCardId: id, rateCardVersion: version };
      } catch (reason) {
        if (!(reason instanceof GatewayError) || reason.status !== 409) throw reason;
        version = nextVersion(version);
      }
    }
    throw new Error('The price-card version conflicts. Choose a new version.');
  }, [boundCall]);

  const handleCredentialPutOutcome = useCallback((
    opKey: ProjectCredentialOperationKey | null,
    providerId: string,
    operationId: string,
    expectedProviderRevision: number,
    expectedCredentialRevision: number,
    checked: ModelProviderCredentialResponse,
    isRecheck: boolean,
    updateUi: boolean,
  ): ModelProviderCredentialResponse['status'] => {
    if (checked.status === 'published' ||
        checked.status === 'cancelled' ||
        checked.status === 'disabled') {
      if (opKey) deleteStoredOperation(opKey);
    } else if (opKey) {
      setStoredOperation(opKey, {
        operationId,
        expectedProviderRevision,
        expectedCredentialRevision,
        status: checked.status,
      });
    }
    if (!updateUi) return checked.status;
    setCredentialStatus({
      status: checked.status,
      providerId: checked.providerId,
      providerState: checked.providerState,
    });
    const credentialRevision = checked.credentialRevision;
    if (credentialRevision !== null) {
      setCredentialRevisions((current) => ({
        ...current,
        [providerId]: credentialRevision,
      }));
    }
    if (checked.status === 'published') {
      setNotice(isRecheck ? 'Saved key verified.' : 'Provider settings and key were saved.');
    } else if (checked.status === 'cancelled' || checked.status === 'disabled') {
      setNotice(`Key operation ${checked.status}.`);
    }
    return checked.status;
  }, [deleteStoredOperation, setStoredOperation]);

  const saveProvider = async (event: FormEvent) => {
    event.preventDefault();
    if (!editor || !access || !isCurrent(access)) return;
    const invalid = assertSaveReady(editor);
    if (invalid) {
      setSaveError(new Error(invalid));
      return;
    }
    const snapshot = access;
    const generation = requestGeneration.current;
    const source = editingProvider;
    const existingOpKey = source ? buildOperationKey(snapshot, source.id) : null;
    const hasUnresolvedOp = Boolean(existingOpKey && operationStore.get(existingOpKey));
    const metadataEditor: Editor = { ...editor, apiKey: '' };
    let pendingKey: string | null = editor.apiKey;
    clearPendingKeyRef.current = () => { pendingKey = null; };
    setSaving(true);
    setSaveError(null);
    setCredentialActionError(null);
    setNotice(null);
    setConfirmingResetProviderId(null);
    setEditor((current) => current ? { ...current, apiKey: '' } : current);
    setShowKey(false);
    const canSubmitFirstKey = !hasUnresolvedOp && (
      !source ||
      (!editCredentialStatusLoading &&
       editCredentialStatusError == null &&
       editCredentialStatus?.state === 'not_set')
    );
    const keyWasSubmitted = canSubmitFirstKey && Boolean(pendingKey.trim());
    if (!keyWasSubmitted) {
      pendingKey = null;
      clearPendingKeyRef.current = null;
    }
    try {
      let rateCardId: string | null | undefined;
      let rateCardVersion: string | null | undefined;
      if (metadataEditor.pricingChoice === 'manual') {
        const saved = await saveManualPricing(snapshot, metadataEditor);
        rateCardId = saved.rateCardId;
        rateCardVersion = saved.rateCardVersion;
      } else if (metadataEditor.pricingChoice === 'saved') {
        rateCardId = metadataEditor.rateCardId.trim();
        rateCardVersion = metadataEditor.rateCardVersion.trim();
      } else {
        rateCardId = null;
        rateCardVersion = null;
      }
      if (generation !== requestGeneration.current || !isCurrent(snapshot)) return;

      const promptCapacity = metadataEditor.promptCapacityTokens.trim()
        ? Number(metadataEditor.promptCapacityTokens)
        : null;
      const body: ProjectModelProviderDraftSaveRequest = {
        operationId: '',
        expectedRevision: source?.revision ?? 0,
        name: metadataEditor.name.trim(),
        type: metadataEditor.type,
        base_url: metadataEditor.baseUrl.trim(),
        model: metadataEditor.model.trim(),
        wire_api: metadataEditor.type === 'anthropic' ? null : metadataEditor.wireApi,
        azure_api_version: metadataEditor.type === 'azure' ? metadataEditor.azureApiVersion.trim() || null : null,
        reasoning_efforts: metadataEditor.reasoningEfforts.split(',').map((item) => item.trim()).filter(Boolean),
        prompt_capacity_tokens: promptCapacity,
        rate_card_id: rateCardId,
        rate_card_version: rateCardVersion,
      };
      const fingerprint = JSON.stringify({ providerId: source?.id ?? null, body });
      const metadataOp = metadataOperation.current;
      body.operationId = metadataOp?.fingerprint === fingerprint
        ? metadataOp.operationId
        : crypto.randomUUID();
      metadataOperation.current = { fingerprint, operationId: body.operationId };

      const saved = await boundCall(snapshot, (token) => source
        ? gatewayClient.updatePlatformByokProviderDraft(token, source.id, body, snapshot.tenant)
        : gatewayClient.createPlatformByokProviderDraft(token, body, snapshot.tenant));
      if (generation !== requestGeneration.current || !isCurrent(snapshot)) return;
      const checked = requirePlatformProvider(saved);
      if (source && checked.id !== source.id)
        throw new Error('The service returned a different provider after the save.');

      if (keyWasSubmitted && pendingKey !== null) {
        const credentialOperationId = crypto.randomUUID();
        const opKey = buildOperationKey(snapshot, checked.id);
        const expectedProviderRevision = checked.revision;
        const expectedCredentialRevision = 0;
        let dispatched = false;
        try {
          const result = await apiCallOnce(
            (token, liveTenant) => {
              const apiKey = pendingKey;
              pendingKey = null;
              if (generation !== requestGeneration.current ||
                  !isCurrent(snapshot) ||
                  liveTenant !== snapshot.tenant ||
                  apiKey === null) {
                return Promise.reject(new StaleRequestError());
              }
              dispatched = true;
              if (opKey) {
                setStoredOperation(opKey, {
                  operationId: credentialOperationId,
                  expectedProviderRevision,
                  expectedCredentialRevision,
                  status: 'uncertain',
                });
              }
              return gatewayClient.setPlatformByokProviderCredential(
                token,
                checked.id,
                {
                  operationId: credentialOperationId,
                  expectedProviderRevision,
                  expectedCredentialRevision,
                  apiKey,
                },
                liveTenant,
              );
            },
            null,
            {
              tenantId: snapshot.tenant,
              actorId: snapshot.actorId,
              issuer: snapshot.issuer,
            },
          );
          if (!isSameConfirmedIdentity(snapshot)) return;
          if (opKey && operationStore.get(opKey)?.operationId !== credentialOperationId) return;
          const canUpdateUi = generation === requestGeneration.current && isCurrent(snapshot);
          const checkedCredential = requirePlatformCredentialResponse(
            result,
            checked.id,
            credentialOperationId,
          );
          handleCredentialPutOutcome(
            opKey,
            checked.id,
            credentialOperationId,
            expectedProviderRevision,
            expectedCredentialRevision,
            checkedCredential,
            false,
            canUpdateUi,
          );
          if (canUpdateUi) {
            closeEditor();
            await loadPage(snapshot);
          }
        } catch (reason) {
          if (reason instanceof StaleRequestError) return;
          if (!dispatched) {
            if (generation === requestGeneration.current && isCurrent(snapshot) && !handleAccessFailure(reason)) {
              setEditingProvider(checked);
              setSaveError(reason);
            }
            return;
          }
          if (!isSameConfirmedIdentity(snapshot)) return;
          if (opKey && operationStore.get(opKey)?.operationId !== credentialOperationId) return;
          const canUpdateUi = generation === requestGeneration.current && isCurrent(snapshot);
          if (isPreClaimCredentialRejection(reason, false)) {
            if (opKey) deleteStoredOperation(opKey);
            if (canUpdateUi) {
              setEditingProvider(checked);
              if (reason instanceof GatewayError && reason.status === 409 &&
                  reason.code === 'credential_slot_conflict') {
                setEditCredentialStatus(null);
                setEditCredentialStatusError(reason);
                setSaveError(new Error(
                  'This provider already has an existing or disabled credential slot and cannot accept a first key from this form.',
                ));
              } else {
                if (!source) {
                  setEditCredentialStatus({
                    scope: 'platform',
                    projectId: null,
                    providerId: checked.id,
                    providerRevision: checked.revision,
                    state: 'not_set',
                    credentialRevision: 0,
                  });
                  setEditCredentialStatusError(null);
                }
                setSaveError(reason);
              }
            }
            return;
          }
          if (reason instanceof GatewayError && (reason.status === 401 || reason.status === 403)) {
            if (canUpdateUi) handleAccessFailure(reason);
            return;
          }
          if (reason instanceof GatewayError && reason.status === 503 &&
              reason.code === 'credential_publication_pending') {
            if (opKey) {
              setStoredOperation(opKey, {
                operationId: credentialOperationId,
                expectedProviderRevision,
                expectedCredentialRevision,
                status: 'publication_pending',
              });
            }
            if (canUpdateUi) {
              setCredentialStatus({
                status: 'publication_pending',
                providerId: checked.id,
                providerState: 'Draft',
              });
            }
          } else if (reason instanceof GatewayError && (
            (reason.status === 409 && reason.code === 'credential_write_quarantined') ||
            (reason.status === 503 && reason.code === 'credential_write_uncertain')
          )) {
            if (opKey) {
              setStoredOperation(opKey, {
                operationId: credentialOperationId,
                expectedProviderRevision,
                expectedCredentialRevision,
                status: 'quarantined',
              });
            }
            if (canUpdateUi) {
              setCredentialStatus({
                status: 'quarantined',
                providerId: checked.id,
                providerState: 'Draft',
              });
            }
          } else {
            if (opKey) {
              setStoredOperation(opKey, {
                operationId: credentialOperationId,
                expectedProviderRevision,
                expectedCredentialRevision,
                status: 'uncertain',
              });
            }
            if (canUpdateUi) setCredentialActionError(reason);
          }
          if (canUpdateUi) {
            closeEditor();
            await loadPage(snapshot);
          }
        }
      } else {
        if (hasUnresolvedOp) {
          setNotice('Provider settings were saved. The pending key operation remains active.');
        } else if (metadataEditor.pricingChoice === 'clear') {
          setNotice('Pricing was cleared. Select Set pricing to add prices before the provider can become Available.');
        } else if (checked.state === 'Available') {
          setNotice('Provider settings and pricing were saved.');
        } else if (checked.hasCredential) {
          setNotice(credentialRevisions[checked.id] !== undefined
            ? 'Pricing was saved. Select Recheck saved key to apply the current pricing.'
            : 'Pricing was saved. Run the documented platform byok recheck-key procedure to apply the current pricing to the saved key.');
        } else {
          setNotice('Provider settings and pricing were saved. Add a key before this provider can become Available.');
        }
        closeEditor();
        await loadPage(snapshot);
      }
    } catch (reason) {
      if (generation !== requestGeneration.current || !isCurrent(snapshot)) return;
      if (handleAccessFailure(reason)) return;
      setSaveError(reason);
      if (reason instanceof GatewayError && reason.status === 409)
        setNotice('The provider changed while it was open. Close it and reload the latest revision.');
    } finally {
      pendingKey = null;
      clearPendingKeyRef.current = null;
      if (mountedRef.current) setSaving(false);
    }
  };

  const replayCredential = async (
    providerId: string,
    op: ProjectCredentialOperation,
  ) => {
    if (!access || !isCurrent(access) ||
        op.status !== 'publication_pending' || op.stalePublicationConflict)
      return;
    const snapshot = access;
    const generation = requestGeneration.current;
    const opKey = buildOperationKey(snapshot, providerId);
    const expectedCredentialRevision = op.expectedCredentialRevision ?? 0;
    setSaving(true);
    setCredentialActionError(null);
    setConfirmingResetProviderId(null);
    let dispatched = false;
    try {
      const result = await apiCallOnce(
        (token, liveTenant) => {
          if (generation !== requestGeneration.current ||
              !isCurrent(snapshot) ||
              liveTenant !== snapshot.tenant)
            return Promise.reject(new StaleRequestError());
          const liveOp = opKey ? operationStore.get(opKey) : null;
          if (opKey && (!liveOp || liveOp.operationId !== op.operationId ||
              liveOp.status !== 'publication_pending' || liveOp.stalePublicationConflict))
            return Promise.reject(new StaleRequestError());
          dispatched = true;
          if (opKey) {
            setStoredOperation(opKey, {
              ...op,
              expectedCredentialRevision,
              status: 'uncertain',
            });
          }
          return gatewayClient.setPlatformByokProviderCredential(
            token,
            providerId,
            {
              operationId: op.operationId,
              expectedProviderRevision: op.expectedProviderRevision,
              expectedCredentialRevision,
              recheckExistingVersion: true,
            },
            liveTenant,
          );
        },
        null,
        {
          tenantId: snapshot.tenant,
          actorId: snapshot.actorId,
          issuer: snapshot.issuer,
        },
      );
      if (!isSameConfirmedIdentity(snapshot)) return;
      if (opKey && operationStore.get(opKey)?.operationId !== op.operationId) return;
      const canUpdateUi = generation === requestGeneration.current && isCurrent(snapshot);
      const checked = requirePlatformCredentialResponse(result, providerId, op.operationId);
      handleCredentialPutOutcome(
        opKey,
        providerId,
        op.operationId,
        op.expectedProviderRevision,
        expectedCredentialRevision,
        checked,
        false,
        canUpdateUi,
      );
      if (canUpdateUi) await loadPage(snapshot);
    } catch (reason) {
      if (reason instanceof StaleRequestError) return;
      if (!dispatched) {
        if (generation === requestGeneration.current && isCurrent(snapshot) && !handleAccessFailure(reason))
          setCredentialActionError(reason);
        return;
      }
      if (!isSameConfirmedIdentity(snapshot)) return;
      if (opKey && operationStore.get(opKey)?.operationId !== op.operationId) return;
      const canUpdateUi = generation === requestGeneration.current && isCurrent(snapshot);
      if (reason instanceof GatewayError && (reason.status === 401 || reason.status === 403)) {
        if (canUpdateUi) handleAccessFailure(reason);
        return;
      }
      if (reason instanceof GatewayError && reason.status === 409 &&
          reason.code === 'model_provider_draft_conflict') {
        if (opKey) {
          setStoredOperation(opKey, {
            ...op,
            expectedCredentialRevision,
            status: 'publication_pending',
            stalePublicationConflict: true,
          });
        }
        return;
      }
      if (reason instanceof GatewayError && reason.status === 503 &&
          reason.code === 'credential_publication_pending') {
        if (opKey) {
          setStoredOperation(opKey, {
            ...op,
            expectedCredentialRevision,
            status: 'publication_pending',
          });
        }
        return;
      }
      if (reason instanceof GatewayError && (
        (reason.status === 409 && reason.code === 'credential_write_quarantined') ||
        (reason.status === 503 && reason.code === 'credential_write_uncertain')
      )) {
        if (opKey) {
          setStoredOperation(opKey, {
            ...op,
            expectedCredentialRevision,
            status: 'quarantined',
          });
        }
        return;
      }
      if (opKey) {
        setStoredOperation(opKey, {
          ...op,
          expectedCredentialRevision,
          status: 'uncertain',
        });
      }
      if (canUpdateUi) setCredentialActionError(reason);
    } finally {
      if (mountedRef.current) setSaving(false);
    }
  };

  const checkKeyStatus = async (
    providerId: string,
    op: ProjectCredentialOperation,
  ) => {
    if (!access || !isCurrent(access)) return;
    const snapshot = access;
    const generation = requestGeneration.current;
    const opKey = buildOperationKey(snapshot, providerId);
    const expectedCredentialRevision = op.expectedCredentialRevision ?? 0;
    setSaving(true);
    setCredentialActionError(null);
    setConfirmingResetProviderId(null);
    try {
      const status = await apiCallOnce(
        (token, liveTenant) => {
          if (generation !== requestGeneration.current ||
              !isCurrent(snapshot) ||
              liveTenant !== snapshot.tenant)
            return Promise.reject(new StaleRequestError());
          return gatewayClient.getPlatformByokProviderCredentialOperation(
            token,
            providerId,
            op.operationId,
            liveTenant,
          );
        },
        null,
        {
          tenantId: snapshot.tenant,
          actorId: snapshot.actorId,
          issuer: snapshot.issuer,
        },
      );
      if (!isSameConfirmedIdentity(snapshot)) return;
      const liveOp = opKey ? operationStore.get(opKey) : null;
      if (opKey && (!liveOp || liveOp.operationId !== op.operationId)) return;
      const canUpdateUi = generation === requestGeneration.current && isCurrent(snapshot);
      const checked = requirePlatformCredentialOperationStatus(
        status,
        providerId,
        op.operationId,
      );
      if (checked.status === 'published' ||
          checked.status === 'cancelled' ||
          checked.status === 'disabled') {
        if (opKey) deleteStoredOperation(opKey);
        if (canUpdateUi) {
          setNotice(checked.status === 'published'
            ? 'API key saved.'
            : `Key operation ${checked.status}.`);
          await loadPage(snapshot);
        }
        return;
      }
      if (opKey) {
        setStoredOperation(opKey, {
          operationId: op.operationId,
          expectedProviderRevision: op.expectedProviderRevision,
          expectedCredentialRevision,
          status: checked.status,
          ...((liveOp?.stalePublicationConflict || op.stalePublicationConflict)
            ? { stalePublicationConflict: true }
            : {}),
        });
      }
    } catch (reason) {
      if (reason instanceof StaleRequestError) return;
      if (!isSameConfirmedIdentity(snapshot)) return;
      const liveOp = opKey ? operationStore.get(opKey) : null;
      if (opKey && (!liveOp || liveOp.operationId !== op.operationId)) return;
      const canUpdateUi = generation === requestGeneration.current && isCurrent(snapshot);
      if (reason instanceof GatewayError &&
          reason.status === 404 &&
          reason.code === 'credential_operation_not_found') {
        // 404 credential_operation_not_found is always nonterminal because claim creation can lag.
        if (opKey) {
          setStoredOperation(opKey, {
            operationId: op.operationId,
            expectedProviderRevision: op.expectedProviderRevision,
            expectedCredentialRevision,
            status: 'pending',
            ...((liveOp?.stalePublicationConflict || op.stalePublicationConflict)
              ? { stalePublicationConflict: true }
              : {}),
          });
        }
        return;
      }
      if (canUpdateUi && !handleAccessFailure(reason)) setCredentialActionError(reason);
    } finally {
      if (mountedRef.current) setSaving(false);
    }
  };

  const confirmResetPendingOperation = async (
    providerId: string,
    op: ProjectCredentialOperation,
  ) => {
    if (!access || !isCurrent(access) ||
        (op.status !== 'uncertain' && op.status !== 'pending'))
      return;
    const snapshot = access;
    const generation = requestGeneration.current;
    const opKey = buildOperationKey(snapshot, providerId);
    setSaving(true);
    setCredentialActionError(null);
    try {
      const latest = await boundCall(snapshot, (token) =>
        gatewayClient.getPlatformByokProviderDraft(token, providerId, snapshot.tenant));
      if (generation !== requestGeneration.current || !isCurrent(snapshot))
        return;
      const checked = requirePlatformProvider(latest);
      setDetailReplacedProviderIds((current) => {
        const next = new Set(current);
        next.add(providerId);
        return next;
      });
      setProviders((current) => current.map((item) => item.id === providerId ? checked : item));
      if (opKey) deleteStoredOperation(opKey);
      setConfirmingResetProviderId(null);
    } catch (reason) {
      if (generation === requestGeneration.current && isCurrent(snapshot) && !handleAccessFailure(reason))
        setCredentialActionError(reason);
    } finally {
      if (mountedRef.current) setSaving(false);
    }
  };

  const recheckSavedKey = async (provider: PlatformModelProviderDraft) => {
    const credentialRevision = credentialRevisions[provider.id];
    if (!access || !isCurrent(access) || credentialRevision === undefined) return;
    const snapshot = access;
    const generation = requestGeneration.current;
    const opKey = buildOperationKey(snapshot, provider.id);
    const operationId = crypto.randomUUID();
    const expectedProviderRevision = provider.revision;
    const expectedCredentialRevision = credentialRevision;
    setSaving(true);
    setCredentialActionError(null);
    setConfirmingResetProviderId(null);
    let dispatched = false;
    try {
      const result = await apiCallOnce(
        (token, liveTenant) => {
          if (generation !== requestGeneration.current ||
              !isCurrent(snapshot) ||
              liveTenant !== snapshot.tenant)
            return Promise.reject(new StaleRequestError());
          dispatched = true;
          if (opKey) {
            setStoredOperation(opKey, {
              operationId,
              expectedProviderRevision,
              expectedCredentialRevision,
              status: 'uncertain',
            });
          }
          return gatewayClient.setPlatformByokProviderCredential(
            token,
            provider.id,
            {
              operationId,
              expectedProviderRevision,
              expectedCredentialRevision,
              recheckExistingVersion: true,
            },
            liveTenant,
          );
        },
        null,
        {
          tenantId: snapshot.tenant,
          actorId: snapshot.actorId,
          issuer: snapshot.issuer,
        },
      );
      if (!isSameConfirmedIdentity(snapshot)) return;
      if (opKey && operationStore.get(opKey)?.operationId !== operationId) return;
      const canUpdateUi = generation === requestGeneration.current && isCurrent(snapshot);
      const checked = requirePlatformCredentialResponse(result, provider.id, operationId);
      handleCredentialPutOutcome(
        opKey,
        provider.id,
        operationId,
        expectedProviderRevision,
        expectedCredentialRevision,
        checked,
        true,
        canUpdateUi,
      );
      if (canUpdateUi) await loadPage(snapshot);
    } catch (reason) {
      if (reason instanceof StaleRequestError) return;
      if (!dispatched) {
        if (generation === requestGeneration.current && isCurrent(snapshot) && !handleAccessFailure(reason))
          setCredentialActionError(reason);
        return;
      }
      if (!isSameConfirmedIdentity(snapshot)) return;
      if (opKey && operationStore.get(opKey)?.operationId !== operationId) return;
      const canUpdateUi = generation === requestGeneration.current && isCurrent(snapshot);
      if (isPreClaimCredentialRejection(reason, true)) {
        if (opKey) deleteStoredOperation(opKey);
        if (canUpdateUi) setCredentialActionError(reason);
        return;
      }
      if (reason instanceof GatewayError && (reason.status === 401 || reason.status === 403)) {
        if (canUpdateUi) handleAccessFailure(reason);
        return;
      }
      if (reason instanceof GatewayError && reason.status === 503 &&
          reason.code === 'credential_publication_pending') {
        if (opKey) {
          setStoredOperation(opKey, {
            operationId,
            expectedProviderRevision,
            expectedCredentialRevision,
            status: 'publication_pending',
          });
        }
        return;
      }
      if (reason instanceof GatewayError && (
        (reason.status === 409 && reason.code === 'credential_write_quarantined') ||
        (reason.status === 503 && reason.code === 'credential_write_uncertain')
      )) {
        if (opKey) {
          setStoredOperation(opKey, {
            operationId,
            expectedProviderRevision,
            expectedCredentialRevision,
            status: 'quarantined',
          });
        }
        return;
      }
      if (opKey) {
        setStoredOperation(opKey, {
          operationId,
          expectedProviderRevision,
          expectedCredentialRevision,
          status: 'uncertain',
        });
      }
      if (canUpdateUi) setCredentialActionError(reason);
    } finally {
      if (mountedRef.current) setSaving(false);
    }
  };

  const submitRotation = async (event: FormEvent) => {
    event.preventDefault();
    if (!access || !isCurrent(access) || !rotatingProvider || !rotationStatus) return;
    if (rotationStatusLoading || rotationStatusError != null) return;
    if (rotationStatus.state !== 'enabled') return;
    const opKey = buildOperationKey(access, rotatingProvider.id);
    if (!opKey) {
      setRotationError(new GatewayError(
        403,
        { code: 'forbidden' },
        'Confirm platform access before rotating an API key.',
      ));
      return;
    }
    if (operationStore.get(opKey)) return;

    let pendingKey: string | null = rotationApiKey;
    clearPendingRotationKeyRef.current = () => { pendingKey = null; };
    setRotationApiKey('');
    setShowRotationKey(false);
    setRotationError(null);
    setConfirmingResetProviderId(null);

    if (!pendingKey.trim()) {
      pendingKey = null;
      clearPendingRotationKeyRef.current = null;
      setRotationError(new Error('Enter a new API key.'));
      return;
    }

    const snapshot = access;
    const provider = rotatingProvider;
    const generation = rotationGeneration.current;
    const operationId = crypto.randomUUID();
    const expectedProviderRevision = rotationStatus.providerRevision;
    const expectedCredentialRevision = rotationStatus.credentialRevision;
    let dispatched = false;
    setRotationSaving(true);
    try {
      const result = await apiCallOnce(
        (token, liveTenant) => {
          const apiKey = pendingKey;
          pendingKey = null;
          clearPendingRotationKeyRef.current = null;
          if (generation !== rotationGeneration.current ||
              !isCurrent(snapshot) ||
              liveTenant !== snapshot.tenant ||
              apiKey === null) {
            return Promise.reject(new StaleRequestError());
          }
          dispatched = true;
          setStoredOperation(opKey, {
            operationId,
            expectedProviderRevision,
            expectedCredentialRevision,
            status: 'uncertain',
          });
          return gatewayClient.setPlatformByokProviderCredential(
            token,
            provider.id,
            {
              operationId,
              expectedProviderRevision,
              expectedCredentialRevision,
              apiKey,
            },
            liveTenant,
          );
        },
        null,
        {
          tenantId: opKey.tenantId,
          actorId: opKey.actorId,
          issuer: opKey.issuer,
        },
      );
      if (!isSameConfirmedIdentity(snapshot)) return;
      if (operationStore.get(opKey)?.operationId !== operationId) return;
      const checked = requirePlatformCredentialResponse(result, provider.id, operationId);
      const canUpdateUi =
        mountedRef.current &&
        generation === rotationGeneration.current &&
        isCurrent(snapshot);
      const outcome = handleCredentialPutOutcome(
        opKey,
        provider.id,
        operationId,
        expectedProviderRevision,
        expectedCredentialRevision,
        checked,
        false,
        canUpdateUi,
      );
      if (!canUpdateUi) return;
      if (outcome === 'published') {
        const providerState = checked.providerState ?? provider.state;
        setNotice(`API key rotated. Provider state: ${providerState}.`);
        closeRotationForm(true);
        await loadPage(snapshot);
      } else {
        closeRotationForm(true);
        await loadPage(snapshot);
      }
    } catch (reason) {
      pendingKey = null;
      clearPendingRotationKeyRef.current = null;
      if (reason instanceof StaleRequestError) return;
      if (!dispatched) {
        if (isCurrent(snapshot) && !handleAccessFailure(reason) && generation === rotationGeneration.current)
          setRotationError(reason);
        return;
      }
      if (!isSameConfirmedIdentity(snapshot)) return;
      if (operationStore.get(opKey)?.operationId !== operationId) return;
      const canUpdateUi =
        mountedRef.current &&
        generation === rotationGeneration.current &&
        isCurrent(snapshot);
      if (reason instanceof GatewayError && (reason.status === 401 || reason.status === 403)) {
        if (canUpdateUi) closeRotationForm(false);
        handleAccessFailure(reason);
        return;
      }
      if (reason instanceof GatewayError && reason.status === 409 &&
          reason.code === 'credential_slot_conflict') {
        deleteStoredOperation(opKey);
        if (canUpdateUi) {
          setRotationError(new Error('The credential state changed. Review the refreshed status and enter the new API key again.'));
          void loadRotationStatus(snapshot, provider.id, generation);
        }
        return;
      }
      if (reason instanceof GatewayError && reason.status === 409 &&
          reason.code === 'model_provider_draft_conflict') {
        setStoredOperation(opKey, {
          operationId,
          expectedProviderRevision,
          expectedCredentialRevision,
          status: 'uncertain',
        });
        if (canUpdateUi) {
          setRotationError(reason);
          void loadRotationStatus(snapshot, provider.id, generation);
        }
        return;
      }
      if (reason instanceof GatewayError && reason.status === 503 &&
          reason.code === 'credential_publication_pending') {
        setStoredOperation(opKey, {
          operationId,
          expectedProviderRevision,
          expectedCredentialRevision,
          status: 'publication_pending',
        });
        if (canUpdateUi) closeRotationForm(true);
        return;
      }
      if (reason instanceof GatewayError && (
        (reason.status === 409 && reason.code === 'credential_write_quarantined') ||
        (reason.status === 503 && reason.code === 'credential_write_uncertain')
      )) {
        setStoredOperation(opKey, {
          operationId,
          expectedProviderRevision,
          expectedCredentialRevision,
          status: 'quarantined',
        });
        if (canUpdateUi) closeRotationForm(true);
        return;
      }
      setStoredOperation(opKey, {
        operationId,
        expectedProviderRevision,
        expectedCredentialRevision,
        status: 'uncertain',
      });
      if (canUpdateUi) closeRotationForm(true);
    } finally {
      pendingKey = null;
      clearPendingRotationKeyRef.current = null;
      if (mountedRef.current && generation === rotationGeneration.current)
        setRotationSaving(false);
    }
  };

  const executeDisableRequest = async (
    opKey: ProjectCredentialOperationKey,
    providerId: string,
    operationId: string,
    expectedProviderRevision: number,
    expectedCredentialRevision: number,
    fromDialog: boolean,
  ) => {
    if (!access || !isCurrent(access)) return;
    const snapshot = access;
    const actionGeneration = ++disableActionGeneration.current;
    let dispatched = false;

    setDisableSaving(true);
    setDisableError(null);
    setCredentialActionError(null);
    setNotice(null);
    setConfirmingResetProviderId(null);
    try {
      const response = await apiCallOnce(
        (token, liveTenant) => {
          if (actionGeneration !== disableActionGeneration.current ||
              !isCurrent(snapshot) ||
              liveTenant !== snapshot.tenant) {
            return Promise.reject(new StaleRequestError());
          }
          dispatched = true;
          return gatewayClient.deletePlatformByokProviderCredential(
            token,
            providerId,
            {
              operationId,
              expectedProviderRevision,
              expectedCredentialRevision,
            },
            liveTenant,
          );
        },
        null,
        {
          tenantId: opKey.tenantId,
          actorId: opKey.actorId,
          issuer: opKey.issuer,
        },
      );
      if (!isSameConfirmedIdentity(snapshot)) return;
      const existingDisable = disableOperationStore.get(opKey);
      if (existingDisable && existingDisable.operationId !== operationId) return;
      const checked = requirePlatformCredentialResponse(response, providerId, operationId);
      const canUpdateUi =
        mountedRef.current &&
        actionGeneration === disableActionGeneration.current &&
        isCurrent(snapshot);
      if (checked.status === 'disabled') {
        deleteStoredDisableOperation(opKey);
        if (!canUpdateUi) return;
        if (fromDialog) closeDisableDialog(true);
        setNotice('API key disabled.');
        await loadPage(snapshot);
        return;
      }
      if (checked.status === 'cancelled') {
        deleteStoredDisableOperation(opKey);
        if (!canUpdateUi) return;
        if (fromDialog) closeDisableDialog(true);
        setCredentialActionError(new Error('Key disable was cancelled. Refreshing provider status.'));
        await loadPage(snapshot);
        return;
      }
      setStoredDisableOperation(opKey, {
        operationId,
        expectedProviderRevision,
        expectedCredentialRevision,
        status: 'disable_pending',
      });
      if (canUpdateUi) {
        if (fromDialog) closeDisableDialog(true);
        await loadPage(snapshot);
      }
    } catch (reason) {
      if (reason instanceof StaleRequestError) return;
      if (!dispatched) {
        if (mountedRef.current && actionGeneration === disableActionGeneration.current && isCurrent(snapshot)) {
          if (handleAccessFailure(reason)) return;
          if (fromDialog) {
            setDisableError(reason);
          } else {
            setCredentialActionError(reason);
          }
        }
        return;
      }
      if (!isSameConfirmedIdentity(snapshot)) return;
      const existingDisable = disableOperationStore.get(opKey);
      if (existingDisable && existingDisable.operationId !== operationId) return;
      const canUpdateUi =
        mountedRef.current &&
        actionGeneration === disableActionGeneration.current &&
        isCurrent(snapshot);
      if (reason instanceof GatewayError && (reason.status === 401 || reason.status === 403)) {
        deleteStoredDisableOperation(opKey);
        if (canUpdateUi) {
          if (fromDialog) closeDisableDialog(false);
          handleAccessFailure(reason);
        }
        return;
      }
      if (reason instanceof GatewayError && reason.status === 409) {
        deleteStoredDisableOperation(opKey);
        if (canUpdateUi) {
          if (fromDialog) closeDisableDialog(true);
          setCredentialActionError(new Error(
            reason.code === 'credential_operation_cancelled'
              ? 'Key disable was cancelled. Refreshing provider status.'
              : 'The provider or key state changed. Refreshing provider status.',
          ));
          await loadPage(snapshot);
        }
        return;
      }
      setStoredDisableOperation(opKey, {
        operationId,
        expectedProviderRevision,
        expectedCredentialRevision,
        status: 'disable_pending',
      });
      if (canUpdateUi) {
        if (fromDialog) closeDisableDialog(true);
        setCredentialActionError(reason);
        await loadPage(snapshot);
      }
    } finally {
      if (mountedRef.current && actionGeneration === disableActionGeneration.current)
        setDisableSaving(false);
    }
  };

  const confirmDisableKey = async () => {
    if (!access || !isCurrent(access) || !disablingProvider || !disableStatus) return;
    if (disableStatusLoading || disableStatusError != null) return;
    if (disableStatus.state !== 'enabled' ||
        disableStatus.providerRevision !== disablingProvider.revision) {
      return;
    }
    const opKey = buildOperationKey(access, disablingProvider.id);
    if (!opKey) {
      setDisableError(new GatewayError(
        403,
        { code: 'forbidden' },
        'Confirm platform access before disabling an API key.',
      ));
      return;
    }
    if (operationStore.get(opKey) || disableOperationStore.get(opKey)) return;
    const operationId = crypto.randomUUID();
    await executeDisableRequest(
      opKey,
      disablingProvider.id,
      operationId,
      disableStatus.providerRevision,
      disableStatus.credentialRevision,
      true,
    );
  };

  const retryDisableKey = async (
    providerId: string,
    op: ProjectCredentialOperation,
  ) => {
    if (!access || !isCurrent(access)) return;
    if (op.status !== 'disable_pending' && op.status !== 'uncertain') return;
    const opKey = buildOperationKey(access, providerId);
    if (!opKey) return;
    await executeDisableRequest(
      opKey,
      providerId,
      op.operationId,
      op.expectedProviderRevision,
      op.expectedCredentialRevision ?? 0,
      false,
    );
  };

  const checkDisableStatus = async (
    providerId: string,
    op: ProjectCredentialOperation,
  ) => {
    if (!access || !isCurrent(access)) return;
    const snapshot = access;
    const actionGeneration = ++disableActionGeneration.current;
    const opKey = buildOperationKey(snapshot, providerId);
    if (!opKey) return;
    const expectedCredentialRevision = op.expectedCredentialRevision ?? 0;

    setDisableSaving(true);
    setCredentialActionError(null);
    setNotice(null);
    setConfirmingResetProviderId(null);
    try {
      const status = await apiCallOnce(
        (token, liveTenant) => {
          if (actionGeneration !== disableActionGeneration.current ||
              !isCurrent(snapshot) ||
              liveTenant !== snapshot.tenant) {
            return Promise.reject(new StaleRequestError());
          }
          return gatewayClient.getPlatformByokProviderCredentialOperation(
            token,
            providerId,
            op.operationId,
            liveTenant,
          );
        },
        null,
        {
          tenantId: opKey.tenantId,
          actorId: opKey.actorId,
          issuer: opKey.issuer,
        },
      );
      if (!isSameConfirmedIdentity(snapshot)) return;
      const liveOp = disableOperationStore.get(opKey);
      if (!liveOp || liveOp.operationId !== op.operationId) return;
      const checked = requirePlatformCredentialOperationStatus(status, providerId, op.operationId);
      const canUpdateUi =
        mountedRef.current &&
        actionGeneration === disableActionGeneration.current &&
        isCurrent(snapshot);
      if (checked.status === 'disabled') {
        deleteStoredDisableOperation(opKey);
        if (!canUpdateUi) return;
        setNotice('API key disabled.');
        await loadPage(snapshot);
        return;
      }
      if (checked.status === 'cancelled') {
        deleteStoredDisableOperation(opKey);
        if (!canUpdateUi) return;
        setCredentialActionError(new Error('Key disable was cancelled. Refreshing provider status.'));
        await loadPage(snapshot);
        return;
      }
      setStoredDisableOperation(opKey, {
        operationId: op.operationId,
        expectedProviderRevision: op.expectedProviderRevision,
        expectedCredentialRevision,
        status: 'disable_pending',
      });
    } catch (reason) {
      if (reason instanceof StaleRequestError) return;
      if (!isSameConfirmedIdentity(snapshot)) return;
      const liveOp = disableOperationStore.get(opKey);
      if (!liveOp || liveOp.operationId !== op.operationId) return;
      const canUpdateUi =
        mountedRef.current &&
        actionGeneration === disableActionGeneration.current &&
        isCurrent(snapshot);
      if (reason instanceof GatewayError &&
          reason.status === 404 &&
          (reason.code === undefined || reason.code === 'credential_operation_not_found')) {
        // 404 credential_operation_not_found is nonterminal because claim creation can lag.
        setStoredDisableOperation(opKey, {
          operationId: op.operationId,
          expectedProviderRevision: op.expectedProviderRevision,
          expectedCredentialRevision,
          status: 'disable_pending',
        });
        return;
      }
      if (reason instanceof GatewayError && (reason.status === 401 || reason.status === 403)) {
        deleteStoredDisableOperation(opKey);
        if (canUpdateUi) handleAccessFailure(reason);
        return;
      }
      if (reason instanceof GatewayError && reason.status === 409) {
        deleteStoredDisableOperation(opKey);
        if (canUpdateUi) {
          setCredentialActionError(new Error('The provider or key state changed. Refreshing provider status.'));
          await loadPage(snapshot);
        }
        return;
      }
      if (canUpdateUi) setCredentialActionError(reason);
    } finally {
      if (mountedRef.current && actionGeneration === disableActionGeneration.current)
        setDisableSaving(false);
    }
  };

  const switchDefault = async (provider?: PlatformModelProviderDraft) => {
    if (switchingRef.current || pendingSwitchReload !== null || !access || !isCurrent(access) || !isPositiveSafeInt(settingsRevision)) return;
    if (provider && (detailReplacedProviderIds.has(provider.id) || !isPositiveSafeInt(provider.revision))) return;
    const snapshot = access;
    const selected = provider ? provider.id : 'copilot';
    const switchGeneration = ++switchGenerationRef.current;
    switchingRef.current = true;
    setSwitching(selected);
    setLoadError(null);
    setSwitchConflictError(null);
    try {
      await boundCall(snapshot, (token) => provider
        ? gatewayClient.activatePlatformByokProvider(token, provider.id, {
          expectedSettingsRevision: settingsRevision,
          expectedProviderRevision: provider.revision,
        }, snapshot.tenant)
        : gatewayClient.deactivatePlatformByokProvider(token, {
          expectedSettingsRevision: settingsRevision,
        }, snapshot.tenant));
      if (switchGeneration !== switchGenerationRef.current) return;
      if (isCurrent(snapshot)) {
        await loadPage(snapshot);
      } else if (isTemporarilyUnconfirmedSameSession(snapshot)) {
        setPendingSwitchReload({ snapshot, preserveConflict: false });
      }
    } catch (reason) {
      if (switchGeneration !== switchGenerationRef.current) return;
      if (isCurrent(snapshot)) {
        if (handleAccessFailure(reason)) return;
        if (reason instanceof GatewayError && reason.status === 409) {
          setSwitchConflictError(reason);
          await loadPage(snapshot, null, false, { preserveConflict: true });
        } else {
          setLoadError(reason);
        }
      } else if (isTemporarilyUnconfirmedSameSession(snapshot)) {
        if (reason instanceof GatewayError && (reason.status === 401 || reason.status === 403)) {
          handleAccessFailure(reason);
          return;
        }
        if (reason instanceof GatewayError && reason.status === 409) {
          setSwitchConflictError(reason);
          setPendingSwitchReload({ snapshot, preserveConflict: true, conflictError: reason });
        } else {
          setLoadError(reason);
        }
      }
    } finally {
      if (switchGeneration === switchGenerationRef.current) {
        switchingRef.current = false;
        if (mountedRef.current) setSwitching(null);
      }
    }
  };

  useEffect(() => {
    if (!pendingSwitchReload || !access || !isCurrent(pendingSwitchReload.snapshot)) return;
    const { snapshot, preserveConflict, conflictError } = pendingSwitchReload;
    const timer = window.setTimeout(() => {
      setPendingSwitchReload(null);
      if (conflictError !== undefined) {
        setSwitchConflictError(conflictError);
      }
      void loadPage(snapshot, null, false, { preserveConflict });
    }, 0);
    return () => window.clearTimeout(timer);
  }, [access, authorizationContext, isCurrent, loadPage, pendingSwitchReload]);

  const editingOperation = useMemo(() => {
    void operationRevision;
    if (!access || !editingProvider) return null;
    const key = buildOperationKey(access, editingProvider.id);
    if (!key) return null;
    return operationStore.get(key) ?? disableOperationStore.get(key);
  }, [access, buildOperationKey, disableOperationStore, editingProvider, operationRevision, operationStore]);

  const rotatingOperation = useMemo(() => {
    void operationRevision;
    if (!access || !rotatingProvider) return null;
    const key = buildOperationKey(access, rotatingProvider.id);
    if (!key) return null;
    return operationStore.get(key) ?? disableOperationStore.get(key);
  }, [access, buildOperationKey, disableOperationStore, operationRevision, operationStore, rotatingProvider]);

  const disablingOperation = useMemo(() => {
    void operationRevision;
    if (!access || !disablingProvider) return null;
    const key = buildOperationKey(access, disablingProvider.id);
    if (!key) return null;
    return disableOperationStore.get(key) ?? operationStore.get(key);
  }, [access, buildOperationKey, disableOperationStore, disablingProvider, operationRevision, operationStore]);

  const contextConfirmed = authorizationContext !== null && (
    !access || (
      authorizationContext.tenantId === access.tenant &&
      (authorizationContext.actorId == null || access.actorId === null || authorizationContext.actorId === access.actorId) &&
      (authorizationContext.issuer == null || access.issuer === null || authorizationContext.issuer === access.issuer)
    )
  );
  const controlsDisabled = forbidden || !access || !contextConfirmed || loading || saving || rotationSaving || disableSaving || switching !== null || pendingSwitchReload !== null;
  const activeSessionMessage = !session
    ? 'Sign in to manage platform providers.'
    : 'Switch to a platform sign-in before managing providers. Provider controls use an unbound Broker session.';

  return (
    <PageSection
      title="Model providers"
      description="Save provider metadata and exact prices, store a write-only key, and choose the default for new runs."
      actions={<Button appearance="primary" icon={<AddRegular />} disabled={controlsDisabled}
        onClick={() => {
          closeRotationForm(false);
          closeDisableDialog(false);
          editorGeneration.current += 1;
          focusPricingProviderId.current = null;
          setEditor(null);
          setEditingProvider(null);
          setPickerOpen(true);
          setTypeQuery('');
        }}>Add provider</Button>}
    >
      <div ref={sectionHeadingRef} tabIndex={-1} />
      {checkingAccess && <Loading label="Checking platform access" />}
      {!checkingAccess && !access && !accessError && (
        <div className="v1-stack">
          <Text>{activeSessionMessage}</Text>
          <Button onClick={() => void switchPlatformSignIn()}>
            {session ? 'Switch to platform sign-in' : 'Sign in'}
          </Button>
        </div>
      )}
      {accessError != null && (
        <div className="v1-stack">
          <ErrorNotice>{errorMessage(accessError)}</ErrorNotice>
          {accessError instanceof GatewayError && accessError.status === 401 && (
            <Button onClick={() => void switchPlatformSignIn(true)}>
              {session ? 'Switch to platform sign-in' : 'Sign in'}
            </Button>
          )}
        </div>
      )}
      {forbidden && <MessageBar intent="warning"><MessageBarBody>
        Your role cannot manage platform providers. The rest of Platform Settings remains available.
      </MessageBarBody></MessageBar>}
      {switchConflictError != null && <ErrorNotice>{errorMessage(switchConflictError)}</ErrorNotice>}
      {loadError != null && <ErrorNotice>{errorMessage(loadError)}</ErrorNotice>}
      {notice && <MessageBar intent="success"><MessageBarBody>{notice}</MessageBarBody></MessageBar>}
      {credentialStatus && (
        <MessageBar intent={credentialStatus.status === 'published' ? 'success' : 'warning'}>
          <MessageBarBody>
            Key status: {credentialStatus.status.replaceAll('_', ' ')}.
            {' '}Provider state: {credentialStatus.providerState ?? 'Draft'}.
          </MessageBarBody>
        </MessageBar>
      )}
      {access && contextConfirmed && !forbidden && (
        <>
          {mode === 'untouched' && settingsRevision === 0 && (
            <MessageBar intent="info"><MessageBarBody>
              Initialize platform model settings before changing the default for new runs.
            </MessageBarBody></MessageBar>
          )}
          {loading && providers.length === 0 ? <Loading label="Loading model providers" /> : null}
          {!loading && providers.length === 0 && <Text>No platform model providers are saved.</Text>}
          {providers.length > 0 && (
            <ul className="v1-permission-list" aria-label="Platform model providers">
              {providers.map((provider) => {
                const isDefault = mode === 'byok' && activeProviderId === provider.id;
                const pricing = pricingStatus(provider);
                void operationRevision;
                const opKey = buildOperationKey(access, provider.id);
                const op = opKey ? operationStore.get(opKey) : null;
                const disableOp = opKey ? disableOperationStore.get(opKey) : null;
                return (
                  <li key={provider.id}>
                    <div>
                      <strong>{provider.name}</strong>
                      <div>{TYPE_LABELS[provider.type as ProviderType] ?? provider.type} · {provider.model}</div>
                      <div className="v1-actions">
                        <Badge appearance="outline">{provider.state}</Badge>
                        <Badge appearance="outline" color={provider.hasCredential ? 'success' : 'warning'}>
                          {provider.hasCredential ? 'Key saved' : 'No key saved'}
                        </Badge>
                        {pricing === 'missing' && provider.state === 'Draft' && (
                          <Badge appearance="outline" color="warning">Pricing required</Badge>
                        )}
                        {pricing === 'unavailable' && (
                          <Badge appearance="outline" color="warning">Pricing status unavailable</Badge>
                        )}
                        {isDefault && <Badge appearance="tint" color="success">Default for new runs</Badge>}
                      </div>
                      {pricing === 'attached' && (
                        <Text className="v1-muted">
                          Rate card: {provider.rate_card_id} / {provider.rate_card_version}
                        </Text>
                      )}
                      <dl className="v1-detail-list">
                        <div>
                          <dt>Host request delivery</dt>
                          <dd>
                            {hostRequestStatusLabel(provider.egress)}
                            <div className="v1-muted">
                              {hostRequestApprovalStatusLabel(provider.egress)}
                            </div>
                          </dd>
                        </div>
                        <div><dt>Host</dt><dd>{hostRequestHostText(provider.egress)}</dd></div>
                        <div><dt>Port</dt><dd>{hostRequestPortText(provider.egress)}</dd></div>
                      </dl>
                      <Text className="v1-muted">
                        Receiving a request does not approve the host or make the provider ready.
                      </Text>
                      {disableOp && (
                        <div className="v1-stack">
                          <Text role="status">
                            Disabling the API key did not finish. Check disable status or retry disabling with the same operation ID. Operation ID:{' '}
                            <code>{disableOp.operationId}</code>
                          </Text>
                          <div className="v1-actions">
                            <Button
                              appearance="primary"
                              type="button"
                              onClick={() => void retryDisableKey(provider.id, disableOp)}
                              disabled={controlsDisabled}
                            >
                              {disableSaving ? 'Disabling key…' : 'Retry disable'}
                            </Button>
                            <Button
                              type="button"
                              onClick={() => void checkDisableStatus(provider.id, disableOp)}
                              disabled={controlsDisabled}
                            >
                              Check disable status
                            </Button>
                          </div>
                        </div>
                      )}
                      {op && (
                        <div className="v1-stack">
                          {op.status === 'uncertain' && (
                            <Text role="status">
                              The key write did not finish. Check key status before trying again. Operation ID:{' '}
                              <code>{op.operationId}</code>
                            </Text>
                          )}
                          {op.status === 'pending' && (
                            <Text role="status">
                              The key operation is still pending. Check key status again or share this operation ID with an operator:{' '}
                              <code>{op.operationId}</code>
                            </Text>
                          )}
                          {op.status === 'publication_pending' && !op.stalePublicationConflict && (
                            <Text role="status">
                              Replay uses the original operation and does not send the key again. Operation ID:{' '}
                              <code>{op.operationId}</code>
                            </Text>
                          )}
                          {op.status === 'publication_pending' && op.stalePublicationConflict && (
                            <Text role="status">
                              The provider changed while publication was pending. Share this operation ID with an operator for recovery:{' '}
                              <code>{op.operationId}</code>
                            </Text>
                          )}
                          {op.status === 'disable_pending' && (
                            <Text role="status">
                              Credential disable is pending. Check key status until it finishes. Operation ID:{' '}
                              <code>{op.operationId}</code>
                            </Text>
                          )}
                          {op.status === 'quarantined' && (
                            <MessageBar intent="warning"><MessageBarBody>
                              Recovery handoff: give the platform operator operation ID
                              {' '}<code>{op.operationId}</code> and recover the stored
                              secret version with the original expected revisions.
                            </MessageBarBody></MessageBar>
                          )}
                          <div className="v1-actions">
                            {op.status === 'publication_pending' && !op.stalePublicationConflict && (
                              <Button onClick={() => void replayCredential(provider.id, op)} disabled={controlsDisabled}>
                                Retry publication
                              </Button>
                            )}
                            {(op.status === 'uncertain' ||
                              op.status === 'pending' ||
                              op.status === 'publication_pending' ||
                              op.status === 'disable_pending') && (
                              <Button onClick={() => void checkKeyStatus(provider.id, op)} disabled={controlsDisabled}>
                                Check key status
                              </Button>
                            )}
                            {(op.status === 'uncertain' || op.status === 'pending') &&
                              confirmingResetProviderId !== provider.id && (
                              <Button onClick={() => setConfirmingResetProviderId(provider.id)} disabled={controlsDisabled}>
                                Reset pending check
                              </Button>
                            )}
                          </div>
                          {confirmingResetProviderId === provider.id &&
                            (op.status === 'uncertain' || op.status === 'pending') && (
                            <div className="v1-actions">
                              <Text role="status">
                                Do not reset unless an operator confirmed this attempt is closed. Resetting reloads the provider before allowing a new key.
                              </Text>
                              <Button onClick={() => void confirmResetPendingOperation(provider.id, op)} disabled={controlsDisabled}>
                                Confirm reset
                              </Button>
                              <Button onClick={() => setConfirmingResetProviderId(null)} disabled={controlsDisabled}>
                                Cancel reset
                              </Button>
                            </div>
                          )}
                        </div>
                      )}
                    </div>
                    <div className="v1-actions">
                      {provider.state === 'Draft' && pricing !== 'missing' && (
                        <Button icon={<EditRegular />} aria-label={`Edit ${provider.name}`}
                          onClick={() => void startEdit(provider)}
                          disabled={controlsDisabled}>Edit</Button>
                      )}
                      {provider.state === 'Draft' && pricing === 'missing' && (
                        <Button onClick={() => void startEdit(provider, true)}
                          aria-label={`Set pricing for ${provider.name}`}
                          disabled={controlsDisabled}>Set pricing</Button>
                      )}
                      {provider.state === 'Draft' && provider.hasCredential &&
                        credentialRevisions[provider.id] !== undefined && !op && !disableOp && (
                        <Button onClick={() => void recheckSavedKey(provider)}
                          disabled={controlsDisabled}>Recheck saved key</Button>
                      )}
                      {(provider.state === 'Available' ||
                        (provider.state === 'Draft' && provider.hasCredential)) && (
                        <>
                          <Button
                            aria-label={`Rotate API key for ${provider.name}`}
                            onClick={(event) => startRotate(provider, event.currentTarget)}
                            disabled={controlsDisabled || rotationSaving || Boolean(op) || Boolean(disableOp)}>
                            Rotate API key
                          </Button>
                          <Button
                            aria-label={`Disable API key for ${provider.name}`}
                            onClick={(event) => startDisable(provider, event.currentTarget)}
                            disabled={controlsDisabled || rotationSaving || Boolean(op) || Boolean(disableOp)}>
                            Disable API key
                          </Button>
                        </>
                      )}
                      {isDefault &&
                        !detailReplacedProviderIds.has(provider.id) &&
                        provider.state === 'Available' &&
                        isPositiveSafeInt(settingsRevision) &&
                        isPositiveSafeInt(activeProviderRevision) &&
                        isPositiveSafeInt(provider.revision) &&
                        provider.revision > activeProviderRevision && (
                        <Button appearance="primary"
                          aria-label={`Use latest revision for ${provider.name}`}
                          onClick={() => void switchDefault(provider)}
                          disabled={controlsDisabled || switching !== null}>
                          {switching === provider.id ? 'Switching…' : 'Use latest revision'}
                        </Button>
                      )}
                      <Button appearance={isDefault ? 'secondary' : 'primary'}
                        onClick={() => void switchDefault(provider)}
                        disabled={controlsDisabled || switching !== null ||
                          detailReplacedProviderIds.has(provider.id) ||
                          provider.state !== 'Available' || settingsRevision === null ||
                          settingsRevision === 0 || isDefault}>
                        {isDefault ? 'Default for new runs'
                          : switching === provider.id ? 'Switching…' : 'Use for new runs'}
                      </Button>
                    </div>
                  </li>
                );
              })}
            </ul>
          )}
          {nextAfterProviderId && (
            <Button disabled={controlsDisabled}
              onClick={() => void loadPage(access, nextAfterProviderId, true)}>Load more</Button>
          )}
          {credentialActionError != null &&
            <ErrorNotice>{errorMessage(credentialActionError)}</ErrorNotice>}
          <div className="v1-actions">
            <Button onClick={() => void switchDefault()} disabled={controlsDisabled ||
              switching !== null || settingsRevision === null || settingsRevision === 0 || mode === 'copilot'}>
              {mode === 'copilot' ? 'Default for new runs: Copilot'
                : switching === 'copilot' ? 'Switching…' : 'Use Copilot for new runs'}
            </Button>
            <Button onClick={() => void loadPage(access)} disabled={controlsDisabled}>Refresh</Button>
          </div>
        </>
      )}

      {access && contextConfirmed && !forbidden && pickerOpen && (
        <div className="v1-form">
          <Field label="Provider type">
            <Input value={typeQuery} placeholder="Search provider types"
              onChange={(_, data) => setTypeQuery(data.value)} />
          </Field>
          <div className="v1-stack">
            {filteredTypes.map((item) => (
              <Button key={item.type} appearance="secondary" onClick={() => {
                editorGeneration.current += 1;
                setPickerOpen(false);
                setEditor(emptyEditor(item.type));
                setEditingProvider(null);
                setSaveError(null);
              }}>
                <span><strong>{item.label}</strong><br />{item.description}</span>
              </Button>
            ))}
            {filteredTypes.length === 0 && <Text>No provider type matches “{typeQuery}”.</Text>}
          </div>
          <Button type="button" onClick={() => setPickerOpen(false)}>Cancel</Button>
        </div>
      )}

      {access && contextConfirmed && !forbidden && editor && (
        <form className="v1-form" onSubmit={(event) => void saveProvider(event)}>
          <h3>{editingProvider ? 'Edit' : 'Add'} {TYPE_LABELS[editor.type]}</h3>
          <Field label="Display name" required>
            <Input aria-label="Display name" value={editor.name} required maxLength={128} disabled={saving}
              onChange={(_, data) => updateEditor('name', data.value)} />
          </Field>
          <Field label="Base URL" required>
            <Input aria-label="Base URL" type="url" value={editor.baseUrl} required disabled={saving}
              onChange={(_, data) => updateEditor('baseUrl', data.value)}
              placeholder={editor.type === 'azure' ? 'https://resource.openai.azure.com' : 'https://api.example.com/v1'} />
          </Field>
          {editor.type === 'azure' && (
            <Field label="API version" required>
              <Input aria-label="API version" value={editor.azureApiVersion} required disabled={saving}
                onChange={(_, data) => updateEditor('azureApiVersion', data.value)} />
            </Field>
          )}
          <Field label="Model or deployment" required>
            <Input aria-label="Model or deployment" value={editor.model} required disabled={saving}
              onChange={(_, data) => updateEditor('model', data.value)} />
          </Field>
          {editor.type !== 'anthropic' && (
            <Field label="Wire API">
              <Dropdown aria-label="Wire API" value={editor.wireApi === 'responses' ? 'Responses' : 'Completions'}
                selectedOptions={[editor.wireApi]} disabled={saving}
                onOptionSelect={(_, data) => {
                  if (data.optionValue)
                    updateEditor('wireApi', data.optionValue as Editor['wireApi']);
                }}>
                <Option value="responses">Responses</Option>
                <Option value="completions">Completions</Option>
              </Dropdown>
            </Field>
          )}
          <Field label="Reasoning efforts" hint="Separate values with commas.">
            <Input aria-label="Reasoning efforts" value={editor.reasoningEfforts} disabled={saving}
              onChange={(_, data) => updateEditor('reasoningEfforts', data.value)} />
          </Field>
          <Field label="Prompt capacity tokens">
            <Input aria-label="Prompt capacity tokens" type="number" min={1} step={1}
              value={editor.promptCapacityTokens} disabled={saving}
              onChange={(_, data) => updateEditor('promptCapacityTokens', data.value)} />
          </Field>

          <div ref={pricingGroupRef} role="group" aria-labelledby="provider-pricing-heading" tabIndex={-1}>
            <h3 id="provider-pricing-heading">Pricing</h3>
            <RadioGroup value={editor.pricingChoice}
              onChange={(_, data) => updateEditor('pricingChoice', data.value as PricingChoice)}>
              <Radio value="manual" label="Save manual prices" />
              <Radio value="saved" label="Use a saved rate card" />
              {editingProvider?.rate_card_id && <Radio value="clear" label="Clear the saved rate card" />}
            </RadioGroup>
            {editor.pricingChoice === 'manual' && (
              <>
                <Field label="Rate-card ID" hint="Reuse the ID and choose a new version when prices change.">
                  <Input aria-label="Rate-card ID" value={editor.rateCardId} disabled={saving}
                    onChange={(_, data) => updateEditor('rateCardId', data.value)} />
                </Field>
                <Field label="Rate-card version">
                  <Input aria-label="Rate-card version" value={editor.rateCardVersion} disabled={saving}
                    onChange={(_, data) => updateEditor('rateCardVersion', data.value)} />
                </Field>
                <Field label="Input price per 1M tokens (USD)">
                  <Input aria-label="Input price per 1M tokens (USD)" inputMode="decimal"
                    value={editor.inputRate} disabled={saving}
                    onChange={(_, data) => updateEditor('inputRate', data.value)} />
                </Field>
                <Field label="Output price per 1M tokens (USD)">
                  <Input aria-label="Output price per 1M tokens (USD)" inputMode="decimal"
                    value={editor.outputRate} disabled={saving}
                    onChange={(_, data) => updateEditor('outputRate', data.value)} />
                </Field>
                <Field label="Price source URL" required>
                  <Input aria-label="Price source URL" type="url" value={editor.priceSourceUrl} disabled={saving}
                    onChange={(_, data) => updateEditor('priceSourceUrl', data.value)} />
                </Field>
              </>
            )}
            {editor.pricingChoice === 'saved' && (
              <>
                <Field label="Rate-card ID" required>
                  <Input aria-label="Rate-card ID" value={editor.rateCardId} disabled={saving}
                    onChange={(_, data) => updateEditor('rateCardId', data.value)} />
                </Field>
                <Field label="Rate-card version" required>
                  <Input aria-label="Rate-card version" value={editor.rateCardVersion} disabled={saving}
                    onChange={(_, data) => updateEditor('rateCardVersion', data.value)} />
                </Field>
              </>
            )}
            {editor.pricingChoice === 'clear' && (
              <Checkbox checked={editor.clearConfirmed}
                onChange={(_, data) => updateEditor('clearConfirmed', Boolean(data.checked))}
                label="Clear the saved rate-card link when I save these changes." />
            )}
          </div>

          {editingOperation ? (
            <MessageBar intent="warning"><MessageBarBody>
              Key operation is {editingOperation.status.replaceAll('_', ' ')} (operation ID:{' '}
              <code>{editingOperation.operationId}</code>). New key entry is blocked until this operation is resolved. You can still save metadata changes.
            </MessageBarBody></MessageBar>
          ) : editingProvider && editCredentialStatusLoading ? (
            <Loading label="Checking credential status…" />
          ) : editingProvider && editCredentialStatusError != null ? (
            <ErrorNotice>{errorMessage(editCredentialStatusError)}</ErrorNotice>
          ) : editingProvider && editCredentialStatus?.state !== 'not_set' ? (
            <MessageBar intent="warning"><MessageBarBody>
              {editCredentialStatus?.state === 'enabled'
                ? 'A key is already saved. Use Rotate API key on the provider card to replace it. You can still save metadata changes.'
                : editCredentialStatus?.state === 'disabled'
                  ? 'Credential disabled. Disabled credential slots cannot accept a new key. You can still save metadata changes.'
                  : editCredentialStatus?.state === 'pending'
                    ? 'A credential update is already in progress. New key entry is blocked, but you can still save metadata changes.'
                    : 'The last credential write was quarantined. Operator recovery is required before entering a new key. You can still save metadata changes.'}
            </MessageBarBody></MessageBar>
          ) : (
            <Field label="API key" hint="The key stays in this form only. Leave it blank to keep the saved key.">
              <Input aria-label="API key" type={showKey ? 'text' : 'password'} autoComplete="new-password"
                value={editor.apiKey} disabled={saving}
                onChange={(_, data) => updateEditor('apiKey', data.value)}
                contentAfter={<Button appearance="transparent" size="small"
                  aria-label={showKey ? 'Hide API key' : 'Show API key'}
                  icon={showKey ? <EyeOff24Regular /> : <Eye24Regular />}
                  onClick={() => setShowKey((current) => !current)} />} />
            </Field>
          )}
          {saveError != null && <ErrorNotice>{errorMessage(saveError)}</ErrorNotice>}
          <div className="v1-actions">
            <Button type="button" disabled={saving} onClick={closeEditor}>Cancel</Button>
            <Button type="submit" appearance="primary" disabled={saving || controlsDisabled}>
              {saving ? 'Saving…' : editingProvider ? 'Save changes' : 'Save provider'}
            </Button>
            {saving && <Spinner size="extra-tiny" aria-hidden="true" />}
          </div>
        </form>
      )}

      {access && contextConfirmed && !forbidden && rotatingProvider && (
        <form
          className="v1-form"
          role="dialog"
          aria-modal="false"
          aria-labelledby="rotate-platform-provider-heading"
          onSubmit={(event) => void submitRotation(event)}
          onKeyDown={(event) => {
            if (event.key === 'Escape' && !rotationSaving) {
              event.preventDefault();
              closeRotationForm(true);
            }
          }}
        >
          <h3 id="rotate-platform-provider-heading">
            Rotate API key for {rotatingProvider.name}
          </h3>
          {rotationStatusLoading && <Loading label="Checking credential status…" />}
          {!rotationStatusLoading && rotationStatusError != null && (
            <ErrorNotice>{errorMessage(rotationStatusError)}</ErrorNotice>
          )}
          {!rotationStatusLoading && rotationStatusError == null && rotatingOperation && !rotationSaving && (
            <MessageBar intent="warning"><MessageBarBody>
              A key operation is already {rotatingOperation.status.replaceAll('_', ' ')} (operation ID:{' '}
              <code>{rotatingOperation.operationId}</code>). Resolve it on the provider card before rotating the key.
            </MessageBarBody></MessageBar>
          )}
          {!rotationStatusLoading && rotationStatusError == null && !rotatingOperation &&
            rotationStatus?.state === 'not_set' && (
            <MessageBar intent="warning"><MessageBarBody>
              No key is saved yet. Use Edit to add the first API key.
            </MessageBarBody></MessageBar>
          )}
          {!rotationStatusLoading && rotationStatusError == null && !rotatingOperation &&
            rotationStatus?.state === 'disabled' && (
            <MessageBar intent="warning"><MessageBarBody>
              Credential disabled. Disabled credential slots cannot be rotated or re-enabled.
            </MessageBarBody></MessageBar>
          )}
          {!rotationStatusLoading && rotationStatusError == null && !rotatingOperation &&
            rotationStatus?.state === 'pending' && (
            <MessageBar intent="warning"><MessageBarBody>
              A credential update is in progress. Select Refresh, or use Check key status on the provider card.
            </MessageBarBody></MessageBar>
          )}
          {!rotationStatusLoading && rotationStatusError == null && !rotatingOperation &&
            rotationStatus?.state === 'quarantined' && (
            <MessageBar intent="warning"><MessageBarBody>
              The last credential write was quarantined. Operator recovery is required before rotating the key.
            </MessageBarBody></MessageBar>
          )}
          {!rotationStatusLoading && rotationStatusError == null && (!rotatingOperation || rotationSaving) &&
            rotationStatus?.state === 'enabled' && (
            <Field label="New API key" required hint="The key stays in this form only.">
              <Input
                aria-label="New API key"
                type={showRotationKey ? 'text' : 'password'}
                autoComplete="new-password"
                value={rotationApiKey}
                disabled={rotationSaving}
                onChange={(_, data) => {
                  setRotationApiKey(data.value);
                  setRotationError(null);
                }}
                contentAfter={
                  <Button
                    type="button"
                    appearance="transparent"
                    size="small"
                    aria-label={showRotationKey ? 'Hide API key' : 'Show API key'}
                    icon={showRotationKey ? <EyeOff24Regular /> : <Eye24Regular />}
                    disabled={rotationSaving}
                    onClick={() => setShowRotationKey((current) => !current)}
                  />
                }
              />
            </Field>
          )}
          {rotationError != null && <ErrorNotice>{errorMessage(rotationError)}</ErrorNotice>}
          <div className="v1-actions">
            <Button
              type="button"
              disabled={rotationSaving}
              onClick={() => closeRotationForm(true)}
            >
              Cancel
            </Button>
            <Button
              type="button"
              disabled={rotationSaving || rotationStatusLoading}
              onClick={() => {
                if (access && isCurrent(access))
                  void loadRotationStatus(access, rotatingProvider.id, rotationGeneration.current);
              }}
            >
              Refresh
            </Button>
            {!rotationStatusLoading && rotationStatusError == null && (!rotatingOperation || rotationSaving) &&
              rotationStatus?.state === 'enabled' && (
              <Button
                type="submit"
                appearance="primary"
                disabled={rotationSaving || !rotationApiKey.trim()}
              >
                {rotationSaving ? 'Rotating…' : 'Save new API key'}
              </Button>
            )}
            {rotationSaving && <Spinner size="extra-tiny" aria-hidden="true" />}
          </div>
        </form>
      )}
      {access && contextConfirmed && !forbidden && disablingProvider && (
        <AppDialog
          open={Boolean(disablingProvider)}
          onOpenChange={(nextOpen) => {
            if (!nextOpen && !disableSaving) closeDisableDialog(true);
          }}
          modalType="alert"
          showClose={!disableSaving}
          title={`Disable API key for ${disablingProvider.name}?`}
          footer={
            <div className="v1-actions">
              <Button
                type="button"
                disabled={disableSaving}
                onClick={() => closeDisableDialog(true)}
              >
                Cancel
              </Button>
              <Button
                type="button"
                disabled={disableSaving || disableStatusLoading}
                onClick={() => {
                  if (access && isCurrent(access))
                    void loadDisableStatus(access, disablingProvider.id, disableGeneration.current);
                }}
              >
                Refresh
              </Button>
              {!disableStatusLoading &&
                disableStatusError == null &&
                (!disablingOperation || disableSaving) &&
                disableStatus?.state === 'enabled' &&
                disableStatus.providerRevision === disablingProvider.revision && (
                <Button
                  type="button"
                  appearance="primary"
                  disabled={disableSaving}
                  onClick={() => void confirmDisableKey()}
                >
                  {disableSaving ? 'Disabling key…' : 'Confirm disable'}
                </Button>
              )}
              {disableSaving && <Spinner size="extra-tiny" aria-hidden="true" />}
            </div>
          }
        >
          {disableStatusLoading && <Loading label="Checking credential status…" />}
          {!disableStatusLoading && disableStatusError != null && (
            <ErrorNotice>{errorMessage(disableStatusError)}</ErrorNotice>
          )}
          {!disableStatusLoading && disableStatusError == null && disablingOperation && !disableSaving && (
            <MessageBar intent="warning"><MessageBarBody>
              A key operation is already {disablingOperation.status.replaceAll('_', ' ')} (operation ID:{' '}
              <code>{disablingOperation.operationId}</code>). Resolve it on the provider card before disabling the key.
            </MessageBarBody></MessageBar>
          )}
          {!disableStatusLoading && disableStatusError == null && !disablingOperation &&
            disableStatus?.state === 'not_set' && (
            <MessageBar intent="warning"><MessageBarBody>
              No key is saved.
            </MessageBarBody></MessageBar>
          )}
          {!disableStatusLoading && disableStatusError == null && !disablingOperation &&
            disableStatus?.state === 'disabled' && (
            <MessageBar intent="warning"><MessageBarBody>
              Credential is already disabled.
            </MessageBarBody></MessageBar>
          )}
          {!disableStatusLoading && disableStatusError == null && !disablingOperation &&
            disableStatus?.state === 'pending' && (
            <MessageBar intent="warning"><MessageBarBody>
              A credential update is already in progress. Select Refresh, or use Check key status on the provider card.
            </MessageBarBody></MessageBar>
          )}
          {!disableStatusLoading && disableStatusError == null && !disablingOperation &&
            disableStatus?.state === 'quarantined' && (
            <MessageBar intent="warning"><MessageBarBody>
              The last credential write was quarantined. Operator recovery is required before disabling the key.
            </MessageBarBody></MessageBar>
          )}
          {!disableStatusLoading && disableStatusError == null && !disablingOperation &&
            disableStatus?.state === 'enabled' &&
            disableStatus.providerRevision !== disablingProvider.revision && (
            <MessageBar intent="warning"><MessageBarBody>
              The provider changed (revision {disableStatus.providerRevision} vs displayed {disablingProvider.revision}). Refresh the provider list and open the confirmation again.
            </MessageBarBody></MessageBar>
          )}
          {!disableStatusLoading && disableStatusError == null &&
            (!disablingOperation || disableSaving) &&
            disableStatus?.state === 'enabled' &&
            disableStatus.providerRevision === disablingProvider.revision && (
            <Text>
              New runs that use this provider cannot use this key. Runs already assigned this key can continue to use it. The provider settings stay saved.
            </Text>
          )}
          {disableError != null && <ErrorNotice>{errorMessage(disableError)}</ErrorNotice>}
        </AppDialog>
      )}
    </PageSection>
  );
}
