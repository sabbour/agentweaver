import { fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { useEffect } from 'react';
import { MemoryRouter, useLocation, useNavigate } from 'react-router-dom';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import packageInfo from '../../package.json';
import { BrokerIdentity, RetainedShell } from './RetainedShell';
import { PlatformPoliciesControllerProvider } from './PlatformPoliciesController';
import { useSharedRunAttention } from './RunAttentionContext';
import type { RunAttention } from './runAttention';

const packageVersion = { display: packageInfo.version, gitSha: null };

const mocks = vi.hoisted(() => ({
  apiCall: vi.fn(), useRunAttention: vi.fn(), instances: 0, listProjects: vi.fn(), getAuthorizationContext: vi.fn(),
  session: { accessToken: 'token', displayName: null as string | null },
  authorizationContext: null as { issuer: string; actorId: string } | null,
}));
const signOut = vi.fn();
vi.mock('./AuthContext', () => ({
  useAuth: () => ({
    signOut,
    session: mocks.session,
    apiCall: mocks.apiCall,
    authorizationContext: mocks.authorizationContext,
  }),
}));
vi.mock('./api', async (importOriginal) => ({
  ...await importOriginal<typeof import('./api')>(),
  gatewayClient: { listProjects: mocks.listProjects, getAuthorizationContext: mocks.getAuthorizationContext },
}));
vi.mock('./runAttention', async (importOriginal) => ({
  ...await importOriginal<typeof import('./runAttention')>(),
  // Counts mounted hook instances so the test can detect a duplicate hook.
  useRunAttention: () => {
    useEffect(() => { mocks.instances += 1; }, []);
    return mocks.useRunAttention();
  },
}));

const attention: RunAttention = {
  items: [], count: 0, loading: false, error: null, reload: vi.fn(), dismiss: vi.fn(), dismissError: null,
};

beforeEach(() => {
  localStorage.clear();
  mocks.instances = 0;
  mocks.session.displayName = null;
  mocks.authorizationContext = null;
  mocks.useRunAttention.mockReset().mockReturnValue(attention);
  // The shell loads the project list for the switcher, and Start task reads the caller's access.
  mocks.apiCall.mockReset().mockImplementation((operation: (token: string, tenant: string) => Promise<unknown>) => operation('token', 'tenant-1'));
  mocks.listProjects.mockReset().mockResolvedValue([
    { projectId: 'p1', name: 'Alpha', state: 'active', revision: 1, configurationRevision: 1, createdAt: '', updatedAt: '' },
  ]);
  mocks.getAuthorizationContext.mockReset().mockResolvedValue(authorization(['readProjects', 'writeProjects']));
});

function authorization(permissions: string[], projectId = 'p1') {
  return {
    contractVersion: 1, issuer: 'https://broker.test', actorId: 'user-1', tenantId: 'tenant-1', membershipRevision: 1,
    boundProjectId: null, boundRunId: null,
    effectiveAuthority: [{ resourceType: 'project', resourceId: projectId, permissions: permissions.map((permission) => ({ permission, roleRevision: 1 })) }],
  };
}

/** A page that reads the shared notifications state, like the Overview list. */
function AttentionReader({ onRead }: { onRead: (value: RunAttention) => void }) {
  onRead(useSharedRunAttention());
  return <p>Page</p>;
}

function renderShell(path: string, children = <p>Page</p>) {
  return render(
    <MemoryRouter initialEntries={[path]}>
      <PlatformPoliciesControllerProvider>
        <RetainedShell>{children}</RetainedShell>
      </PlatformPoliciesControllerProvider>
    </MemoryRouter>,
  );
}

function LocationReader() {
  const location = useLocation();
  const navigate = useNavigate();
  return (
    <>
      <button type="button" onClick={() => navigate(-1)}>Back</button>
      <output data-testid="current-location">{location.pathname}{location.search}</output>
    </>
  );
}

describe('BrokerIdentity', () => {
  it('keeps the 0.x persona row and menu footer', async () => {
    render(<BrokerIdentity collapsed={false} version={packageVersion} />);

    const trigger = screen.getByRole('button', { name: 'Account' });
    expect(within(trigger).getByText('Account')).toBeDefined();
    // The expanded account button keeps its contents left-aligned.
    expect(getComputedStyle(trigger).justifyContent).toBe('flex-start');

    // The menu footer shows the app version and a working Sign out button.
    fireEvent.click(trigger);
    const footer = await screen.findByTestId('identity-menu-footer');
    expect(within(footer).getByText(`v${packageInfo.version}`)).toBeDefined();
    fireEvent.click(within(footer).getByRole('button', { name: 'Sign out' }));
    expect(signOut).toHaveBeenCalledTimes(1);
  });

  it('shows only the avatar when the rail is collapsed', () => {
    render(<BrokerIdentity collapsed version={packageVersion} />);

    const trigger = screen.getByRole('button', { name: 'Account' });
    expect(within(trigger).queryByText('Account')).toBeNull();
    expect(getComputedStyle(trigger).justifyContent).toBe('center');
  });

  it('shows the display name from the sign-in session instead of "Account"', async () => {
    mocks.session.displayName = 'Ada Lovelace';
    render(<BrokerIdentity collapsed={false} version={packageVersion} />);

    const trigger = screen.getByRole('button', { name: 'Account: Ada Lovelace' });
    expect(within(trigger).getByText('Ada Lovelace')).toBeDefined();
    expect(within(trigger).queryByText('Account')).toBeNull();
    fireEvent.click(trigger);
    expect(await screen.findByText('Signed in as Ada Lovelace')).toBeDefined();
  });

  it('shows the release commit in the badge tooltip', async () => {
    render(<BrokerIdentity collapsed={false} version={{ display: '1.5.0', gitSha: 'abcdef0123456789' }} />);

    fireEvent.click(screen.getByRole('button', { name: 'Account' }));
    const footer = await screen.findByTestId('identity-menu-footer');
    const badgeText = within(footer).getByText('v1.5.0');
    expect(badgeText.closest('.aw-identity-menu-footer__version')?.getAttribute('title'))
      .toContain('Full version: v1.5.0 (build abcdef0123456789)');
  });
});

describe('RetainedShell version', () => {
  it('replaces the bundled version with the version the web host reports', async () => {
    const fetchSpy = vi.spyOn(globalThis, 'fetch').mockResolvedValue({
      ok: true,
      json: () => Promise.resolve({ version: '9.8.7', gitSha: 'abc1234', isRelease: false }),
    } as Response);
    try {
      renderShell('/projects');

      fireEvent.click(await screen.findByRole('button', { name: 'Account' }));
      const footer = await screen.findByTestId('identity-menu-footer');
      expect(await within(footer).findByText('v9.8.7-dev+abc1234')).toBeDefined();
      expect(fetchSpy).toHaveBeenCalledWith('/api/version', { cache: 'no-store' });
    } finally {
      fetchSpy.mockRestore();
    }
  });
});

describe('RetainedShell', () => {
  it('reads notifications once and shares them with the page', async () => {
    const onRead = vi.fn();
    renderShell('/overview', <AttentionReader onRead={onRead} />);
    await screen.findByText('Page');
    await waitFor(() => expect(mocks.apiCall).toHaveBeenCalled());
    // The shell mounts one hook, and the page receives its returned state.
    expect(mocks.instances).toBe(1);
    expect(onRead).toHaveBeenLastCalledWith(attention);
  });

  it('highlights New session and shows the project from the address on /assistant', async () => {
    renderShell('/assistant?project=p1');
    await waitFor(() => expect((screen.getByRole('combobox', { name: 'Project switcher' }) as HTMLInputElement).value).toBe('Alpha'));
    expect(screen.getByRole('button', { name: 'New session' }).getAttribute('aria-current')).toBe('page');
    expect(screen.getByRole('link', { name: 'Overview' }).getAttribute('aria-current')).toBeNull();
  });

  it('highlights Settings, not Overview, on /platform-settings', async () => {
    renderShell('/platform-settings');
    expect(screen.getByRole('button', { name: 'Settings' }).getAttribute('aria-current')).toBe('page');
    expect(screen.getByRole('link', { name: 'Overview' }).getAttribute('aria-current')).toBeNull();
    await waitFor(() => expect(mocks.apiCall).toHaveBeenCalled());
  });

  it('shows Board in the project rail and Start task for users who can change the project', async () => {
    renderShell('/projects/p1');
    expect((await screen.findByRole('link', { name: 'Board' })).getAttribute('href')).toBe('/projects/p1/board');
    expect(await screen.findByRole('button', { name: 'Start task' })).toBeTruthy();
  });

  it('hides Start task from users who can only view the project', async () => {
    mocks.getAuthorizationContext.mockResolvedValue(authorization(['readProjects']));
    renderShell('/projects/p1');
    await waitFor(() => expect(mocks.getAuthorizationContext).toHaveBeenCalled());
    await screen.findByRole('link', { name: 'Board' });
    expect(screen.queryByRole('button', { name: 'Start task' })).toBeNull();
  });

  it('offers Start task on Overview for the most recently updated active project', async () => {
    mocks.listProjects.mockResolvedValue([
      { projectId: 'p1', name: 'Alpha', state: 'active', revision: 1, configurationRevision: 1, createdAt: '', updatedAt: '2026-01-01T00:00:00Z' },
      { projectId: 'p2', name: 'Beta', state: 'active', revision: 1, configurationRevision: 1, createdAt: '', updatedAt: '2026-02-01T00:00:00Z' },
      { projectId: 'p3', name: 'Archived', state: 'archived', revision: 1, configurationRevision: 1, createdAt: '', updatedAt: '2026-03-01T00:00:00Z' },
    ]);
    mocks.getAuthorizationContext.mockResolvedValue(authorization(['readProjects', 'writeProjects'], 'p2'));
    renderShell('/overview');
    fireEvent.click(await screen.findByRole('button', { name: 'Start task' }));
    expect(await screen.findByText('The task is added to the Backlog of Beta. The Board opens when it is saved.')).toBeTruthy();
  });

  it('hides Start task on Overview when there is no active project', async () => {
    mocks.listProjects.mockResolvedValue([
      { projectId: 'p1', name: 'Archived', state: 'archived', revision: 1, configurationRevision: 1, createdAt: '', updatedAt: '2026-03-01T00:00:00Z' },
    ]);
    renderShell('/overview');
    await waitFor(() => expect(mocks.listProjects).toHaveBeenCalled());
    expect(screen.queryByRole('button', { name: 'Start task' })).toBeNull();
  });

  it('guides a signed-in user to project Copilot settings and reports BYOK as unavailable', async () => {
    mocks.authorizationContext = { issuer: 'https://broker.test', actorId: 'actor-1' };
    renderShell('/projects/p1', <LocationReader />);

    expect(await screen.findByRole('heading', { name: 'Create a project' })).toBeDefined();
    expect(await screen.findByRole('heading', { name: 'AI access' })).toBeDefined();
    expect(screen.getByText('Check your GitHub Copilot connection in project settings.')).toBeDefined();
    expect(screen.getByText('The v1 web app does not provide BYOK setup yet.')).toBeDefined();

    fireEvent.click(screen.getByRole('button', { name: 'Open project connections' }));

    expect(screen.getByTestId('current-location').textContent)
      .toBe('/projects/p1/settings?section=connections');
  });

  it('opens Projects when the user has not selected a project', async () => {
    mocks.authorizationContext = { issuer: 'https://broker.test', actorId: 'actor-1' };
    renderShell('/overview', <LocationReader />);

    fireEvent.click(await screen.findByRole('button', { name: 'Choose a project' }));

    expect(screen.getByTestId('current-location').textContent).toBe('/projects');
  });

  it('hides onboarding when the authorization context has no actor identity', async () => {
    mocks.authorizationContext = { issuer: '', actorId: '' };
    renderShell('/overview');

    await screen.findByText('Page');

    expect(screen.queryByRole('heading', { name: 'Create a project' })).toBeNull();
    expect(screen.queryByRole('heading', { name: 'AI access' })).toBeNull();
  });

  it('keeps the AI guide dismissed through an identity refresh when storage is unavailable', async () => {
    mocks.authorizationContext = { issuer: 'https://broker.test', actorId: 'actor-1' };
    const setItem = vi.spyOn(window.localStorage, 'setItem').mockImplementation(() => {
      throw new Error('Storage is unavailable');
    });

    try {
      const view = renderShell('/overview');
      fireEvent.click(await screen.findByRole('button', { name: 'Dismiss AI access' }));
      expect(screen.queryByRole('heading', { name: 'AI access' })).toBeNull();

      mocks.authorizationContext = null;
      view.rerender(
        <MemoryRouter initialEntries={['/overview']}>
          <PlatformPoliciesControllerProvider>
            <RetainedShell><p>Page</p></RetainedShell>
          </PlatformPoliciesControllerProvider>
        </MemoryRouter>,
      );
      mocks.authorizationContext = { issuer: 'https://broker.test', actorId: 'actor-1' };
      view.rerender(
        <MemoryRouter initialEntries={['/overview']}>
          <PlatformPoliciesControllerProvider>
            <RetainedShell><p>Page</p></RetainedShell>
          </PlatformPoliciesControllerProvider>
        </MemoryRouter>,
      );

      expect(screen.queryByRole('heading', { name: 'AI access' })).toBeNull();
    } finally {
      setItem.mockRestore();
    }
  });

  it('navigates and updates mounted recents when saving recent projects fails', async () => {
    const recentKey = 'agentweaver:recent-project-ids';
    const storedRecents = ['p3', 'p1', 'p4'];
    localStorage.setItem(recentKey, JSON.stringify(storedRecents));
    mocks.listProjects.mockResolvedValue([
      { projectId: 'p1', name: 'Alpha', state: 'active', revision: 1, configurationRevision: 1, createdAt: '', updatedAt: '' },
      { projectId: 'p2', name: 'Beta', state: 'active', revision: 1, configurationRevision: 1, createdAt: '', updatedAt: '' },
      { projectId: 'p3', name: 'Gamma', state: 'active', revision: 1, configurationRevision: 1, createdAt: '', updatedAt: '' },
      { projectId: 'p4', name: 'Delta', state: 'active', revision: 1, configurationRevision: 1, createdAt: '', updatedAt: '' },
    ]);
    const originalSetItem = localStorage.setItem.bind(localStorage);
    const setItem = vi.spyOn(window.localStorage, 'setItem').mockImplementation((key, value) => {
      if (key === recentKey) throw new Error('Storage is unavailable');
      originalSetItem(key, value);
    });

    try {
      renderShell('/projects/p1/settings?section=connections', <LocationReader />);

      const combo = await screen.findByRole('combobox', { name: 'Project switcher' });
      await waitFor(() => expect((combo as HTMLInputElement).value).toBe('Alpha'));
      fireEvent.click(combo);
      fireEvent.click(await screen.findByRole('option', { name: 'Beta' }));

      expect(setItem).toHaveBeenCalledWith(recentKey, JSON.stringify(['p2', 'p3', 'p1', 'p4']));
      expect(localStorage.getItem(recentKey)).toBe(JSON.stringify(storedRecents));
      expect(screen.getByTestId('current-location').textContent).toBe('/projects/p2');

      fireEvent.click(screen.getByRole('button', { name: 'Back' }));
      await waitFor(() => expect(screen.getByTestId('current-location').textContent)
        .toBe('/projects/p1/settings?section=connections'));
      await waitFor(() => expect((combo as HTMLInputElement).value).toBe('Alpha'));
      fireEvent.click(combo);

      const recent = await screen.findByRole('group', { name: 'Recent' });
      expect(within(recent).getAllByRole('option').map((option) => option.textContent))
        .toEqual(['Beta', 'Gamma', 'Delta']);
    } finally {
      setItem.mockRestore();
    }
  });

  it('saves recent projects in selection order', async () => {
    const recentKey = 'agentweaver:recent-project-ids';
    localStorage.setItem(recentKey, JSON.stringify(['p3', 'p1']));
    mocks.listProjects.mockResolvedValue([
      { projectId: 'p1', name: 'Alpha', state: 'active', revision: 1, configurationRevision: 1, createdAt: '', updatedAt: '' },
      { projectId: 'p2', name: 'Beta', state: 'active', revision: 1, configurationRevision: 1, createdAt: '', updatedAt: '' },
      { projectId: 'p3', name: 'Gamma', state: 'active', revision: 1, configurationRevision: 1, createdAt: '', updatedAt: '' },
    ]);
    renderShell('/projects/p1', <LocationReader />);

    const combo = await screen.findByRole('combobox', { name: 'Project switcher' });
    await waitFor(() => expect((combo as HTMLInputElement).value).toBe('Alpha'));
    fireEvent.click(combo);
    fireEvent.click(await screen.findByRole('option', { name: 'Beta' }));

    expect(localStorage.getItem(recentKey)).toBe(JSON.stringify(['p2', 'p3', 'p1']));
    expect(screen.getByTestId('current-location').textContent).toBe('/projects/p2');
  });

  it('keeps tour completion separate for actor IDs that differ by case', async () => {
    mocks.authorizationContext = { issuer: 'https://broker.test', actorId: 'Actor-1' };
    const first = renderShell('/overview');
    fireEvent.click(await screen.findByRole('button', { name: 'Skip tour' }));
    first.unmount();

    mocks.authorizationContext = { issuer: 'https://broker.test', actorId: 'actor-1' };
    renderShell('/overview');

    expect(await screen.findByRole('heading', { name: 'Create a project' })).toBeDefined();
  });
});
