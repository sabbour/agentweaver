# Specification: Read saved Project Policy source

**Status:** Implemented.

## Current state

The existing public Gateway read contract is:

- `GET /api/v1/policies/projects` lists Project policies visible to the caller.
- `GET /api/v1/policies/projects/{projectId}` returns the selected Project's
  current policy artifact.

The Gateway forwards these requests to the existing owner routes under
`/api/policies/projects`.

The list uses `pageSize` and an opaque continuation cursor. A stale continuation
returns `native_acs_policy_scope_list_request_invalid`. The client may restart
the list once without a cursor.

These existing Gateway contracts are not changed. The Web client opens Project
mode from a Project card at
`/policies?scope=project&projectId=<encoded-id>`. It checks reader access
separately from the existing Project draft-author gate. A reader can view the
selected Project's current source without draft controls. A draft author keeps
the existing local draft controls. If author access ends while reader access
remains, the client hides the editor and retains permitted saved source.

The client follows list cursors until it finds the selected Project. It shows
only that Project's current policy and does not request history. The detail
response is the source of the displayed revision. The client checks the
response scope and Project, then uses the existing artifact hash, path, size,
and UTF-8 checks. The reported response hash is compared with the returned
artifact hash; the browser does not recompute stored source hashes.

After a detail `403` or `404`, the client clears source and rechecks reader
access. It clears protected rows and selection if access has ended. Gateway
`401` recovery refreshes the session once. Local `policy_access_expired`
recovery rechecks access without refreshing the token. Both retry one detail
read and stop on a second `401`. Late responses are discarded.

The retained Platform navigation check stays outside Project mode. Project mode
does not read Platform Policy source.

## Tests

Served-route tests cover direct entry, Project cards, reader-only mode, paging,
cursor restart, response checks, current revision display, access recovery,
revocation, and stale responses.
