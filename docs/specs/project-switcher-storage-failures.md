# Specification: Project switching when recent-project storage fails

**Status:** Approved for implementation.

This specification defines the v1 web behavior for project selection when the
browser rejects a write to recent-project local storage.

## Problem and goals

`ProjectSwitcher` reads recent project IDs with error handling, but its recent-ID
write can throw before navigation. A storage failure must not block project
selection. The selected route must continue to follow the existing route rules.

## Non-goals

Route mapping, the Recent menu design, the API, and browser storage
configuration remain unchanged. The switcher does not queue or retry a failed
write. Each new selection makes its normal write attempt.

## Intended behavior and requirements

For each project selection, compute the selected ID, remove an existing copy of
that ID, place it first, and keep at most five IDs. Call `localStorage.setItem`
with `agentweaver:recent-project-ids` and the computed list.

The mounted switcher must use the computed list for its Recent state, then
navigate to the selected project through the existing route calculation.
With working storage, the computed list is saved. Each later selection makes a
normal write attempt.

## Contracts and boundaries

`apps/web/src/components/shell/ProjectSwitcher.tsx` owns this behavior. The
browser storage key and local state shape remain unchanged. No service contract
or API changes are required.

## Failure and recovery

Catch only an exception from saving `agentweaver:recent-project-ids`. Return the
computed list when that write fails. Do not alter the stored value and do not
retry during the selection.

## Acceptance and validation

| Criterion | How to verify | State or evidence |
| --- | --- | --- |
| Selection navigates after the recent-ID write fails. | From `/projects/p1/settings?section=connections`, reject only the recent-ID write, select `p2`, and assert `/projects/p2`. | Planned regression test. |
| The mounted Recent state still updates after a failed write. | Assert the write attempt, unchanged storage, and the updated Recent order after router back navigation. | Planned regression test. |
| Working storage retains the normal recent-ID order. | Select a project and assert the saved list. | Planned regression test. |
| Existing switcher behavior remains intact. | Run the focused `ProjectSwitcher` and `RetainedShell` coverage plus web lint, typecheck, and build checks. | Planned validation. |

## Rollout and compatibility

The behavior remains compatible with existing stored string arrays. The
`Agentweaver.Web` component receives a patch release change. Existing route
behavior remains unchanged.

## Open questions and decisions

No open questions. The pre-implementation design is approved.
