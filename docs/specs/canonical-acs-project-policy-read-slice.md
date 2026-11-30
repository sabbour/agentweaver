# Project Policy source and revision reads

**Status:** Implemented.

## API reads

Projects & Config serves four Project Policy reads. Gateway exposes the
same paths with `/api/v1` in place of `/api`.

| Owner path (`GET`) | Result |
| --- | --- |
| `/api/policies/projects` | Metadata for visible Project heads, ordered by scope ID. |
| `/api/policies/projects/{projectId}` | Complete artifact for the current head. |
| `/api/policies/projects/{projectId}/revisions` | Newest-first revision metadata for the Project's stable Policy ID. |
| `/api/policies/projects/{projectId}/revisions/{revision}` | Complete artifact for the exact retained revision. `revision` must be a canonical positive decimal Int64. |

All four reads require `api.read` and active membership. A caller has read
authority as a TenantAdmin in the selected tenant or as an Owner, Contributor,
or Viewer of the Project. PlatformAdmin alone grants no Project access.
`projects.admin` is not required. The list requires an unbound token. A
Project-specific read accepts an unbound token or a token bound to that
Project. It rejects a different Project, run, or purpose binding. The owner
checks authority before each Project-specific store read and rechecks it when
the store returns, including when a head or revision is missing. If the store
throws an exception, the owner skips the second check.
Each list page checks current membership and roles as part of the query.

Current and exact revision reads take no query values. List and history accept
`pageSize` and `cursor`, each at most once. `pageSize` defaults to 20 and
ranges from 1 through 100. The opaque list cursor binds the
selected tenant, caller identity, current Project read grants, page size, and
last returned scope ID. It does not expose Project IDs or pin a snapshot across
pages. A stale or invalid cursor returns
`400 native_acs_policy_scope_list_request_invalid`. Omit the cursor to restart.

History uses the [revision cursor and snapshot contract](./canonical-acs-policy-history-read-slice.md#platform-revision-reads)
with the exact Project scope type and scope ID. A cursor cannot grant access.
When the Project has no head, a history request without a cursor returns an
empty page with null lineage fields. A request with a cursor returns
`400 native_acs_policy_history_request_invalid`.
Invalid history and revision selectors return
`400 native_acs_policy_history_request_invalid` and
`400 native_acs_policy_revision_request_invalid`, respectively.

The owner verifies the complete artifact with the
[same canonical artifact hash as Platform Policy](./canonical-acs-policy-history-read-slice.md#canonical-artifact-hash)
before returning current or exact revision bytes. A missing head or a
revision beyond the head returns `404 native_acs_policy_not_found`. Missing
committed source or a hash mismatch returns `500 native_acs_policy_corrupt`.
Source availability failures return
`503 native_acs_policy_source_unavailable`. Cancellation propagates.

Gateway rejects undeclared query keys, forwards the tenant selector when
present, and enforces a 5 MiB response limit. The reads use
`Cache-Control: no-store` and stay outside the MCP catalog.

## Web reader

The Web client opens Project mode from a Project card at
`/policies?scope=project&projectId=<encoded-id>`. It checks reader access
separately from the existing Project draft-author gate. A reader can view the
selected Project's current source without draft controls. A draft author keeps
the existing local draft controls. If author access ends while reader access
remains, the client hides the editor and retains permitted saved source.

The client follows list cursors until it finds the selected Project. If a
cursor is stale, the client restarts the list once without a cursor. It shows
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
