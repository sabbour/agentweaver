# Specification: Retained run history access from saved run links

**Status:** Proposed.

This specification defines how the Agentweaver 1.x web client opens retained
run history from a saved run URL without prompting a project reader to sign in
again.

## Problem and goals

A saved orchestration URL (`/projects/:projectId/runs/:runId` or
`/projects/:projectId/orchestrations/:runId`) requests a run-bound session.
After runtime cleanup or project archival, the Identity Broker can refuse that
run-bound session even when the signed-in user still has project read access.

Goals:

- Open the existing read-only run history automatically when silent run
  sign-in fails on a saved run URL and the user has project read access.
- Keep automatic live run access when silent run sign-in succeeds.
- Keep explicit live sign-in available when the page fell back from a live run
  URL.
- Offer **View history** when a cached live session passes local checks but
  the service rejects the live run read.
- Hide or clear retained history when the route, tab, or authorization scope
  changes, or when any read is denied.

## Non-goals

- Do not add backend endpoints, roles, token scopes, or database changes.
- Do not restore runtime authority, reopen a run, or grant mutation access.
- Do not add new tabs, usage totals, or session message text to run history.
- Do not infer from a failed live read that the run ended or was archived.

## Intended behavior and requirements

1. **Live run sign-in succeeds:** When silent run sign-in acquires a session
   bound to the exact project and run, the run page opens the live view as
   before.
2. **Silent run sign-in fails:** When silent run sign-in fails on
   `/projects/:projectId/runs/:runId`, the run page opens the existing
   read-only run history (`Session tree`, `Activity`, and `Egress` tabs) for
   the exact project and run using the existing project-read silent session
   check. It does not prompt a project reader again when an unbound session is
   already held. Because the user opened a live run URL, the page keeps the
   **Sign in for this project and run** action available.
3. **Cached live session fails live read:** When a locally cached run-bound
   session is present (`authorized` is true) and the live run status read
   fails, the run page displays the error and a **View history** link to
   `/projects/:projectId/runs/:runId/history`. The page does not infer that
   the run ended or was archived, and active runs are unchanged.
4. **Scope and stale-response isolation:**
   - Displayed history and pending requests are scoped to the exact
     `projectId`, `runId`, `view`, active session token/generation, unbound
     session generation, and authorization context (`issuer`, `actorId`,
     `tenantId`).
   - Responses from an earlier route, tab, or authorization scope are ignored.
   - Responses whose project or run identity does not match the route are
     rejected.
   - Retained data and pagination state are cleared when authorization changes
     or when any history read fails, including a denied next-page request.
5. **Egress:** The **Egress** tab keeps its separate project-bound
   authorization and tenant verification.

## Contracts and boundaries

- Owning component: `apps/web/src/v1/App.tsx` (`RunPage`, `RunHistoryView`,
  `ProjectRunHistoryPage`) and `apps/web/src/v1/RunEgressPanel.tsx`.
- Existing Gateway APIs used without change:
  - `getProjectRunHistorySessions`
  - `replayProjectRunHistoryEvents`
  - `readRunEgress`
- No tokens are printed, persisted to browser storage, or placed in URLs.

## Failure and recovery

- If the caller lacks an unbound session, the history view prompts once with
  **Sign in** for project history.
- If the service denies the initial read or a **Load more** page, the history
  view clears retained results and shows the error notice.
- If the user completes explicit **Sign in for this project and run**, the
  run page transitions to the live run view.

## Acceptance and validation

| Criterion | How to verify | State or evidence |
| --- | --- | --- |
| Authorized reader on saved run URL opens retained history silently without live reads or another history prompt | `apps/web/src/v1/App.test.tsx` | Automated component test with mocked Gateway and AuthContext |
| Unauthorized caller and wrong-run response show no run data | `apps/web/src/v1/App.test.tsx` | Automated component test with mocked Gateway and AuthContext |
| Denied next-page pagination hides earlier activity results | `apps/web/src/v1/App.test.tsx` | Automated component test with mocked Gateway and AuthContext |
| Late response after route change is ignored | `apps/web/src/v1/App.test.tsx` | Automated component test with mocked Gateway and AuthContext |
| Cached live binding failing live read offers **View history** without inferring archive | `apps/web/src/v1/App.test.tsx` | Automated component test with mocked Gateway and AuthContext |
| Active run happy path and explicit live sign-in remain intact | `apps/web/src/v1/App.test.tsx` | Automated component test with mocked Gateway and AuthContext |
| Authorized and denied history access on a non-production deployment | Manual or scripted check against an approved non-production installation | Not run |
