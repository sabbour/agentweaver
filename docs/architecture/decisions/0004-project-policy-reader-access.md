# ADR 0004: Separate Project Policy reader access

**Status:** Accepted.

## Context

Project Policy draft controls require author authority. Project readers also
need to read the saved source. The Web client must keep those checks separate.

## Options considered

- Reuse the author check for saved source. Readers lose permitted access.
- Add a capability endpoint. This adds an API that duplicates owner authority.
- Use the existing Project reader lookup for saved source and the existing
  author check for draft controls.

## Decision

Use the existing Project reader lookup and saved source endpoints for the
reader path. Keep the existing author check only for draft controls. The
reader path and its recovery rules are defined in the
[Project Policy read specification](../../specs/canonical-acs-project-policy-read-slice.md).

See [Project-scoped ACS Policy reads](../../specs/canonical-acs-project-policy-read-slice.md).

## Consequences

Current readers can view saved source without draft permissions. Author access
can end without removing permitted saved source.

The client depends on current server-backed Project authority and the existing
Gateway contracts.
