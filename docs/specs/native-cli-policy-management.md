# Specification: Manage Policy with the native command line

Operators use `agentweaver policy` to inspect and validate stored Policy
at Platform or Project scope. Platform administrators also use it to prepare
a Platform Policy change. The following contract describes the commands in
the v1 source.

## Commands by scope

| Scope flag | Supported commands |
| --- | --- |
| `--scope platform` | `show`, `history`, `export`, `decisions`, `validate`, `apply` |
| `--scope project` | `list`, `show`, `history`, `export`, `decisions`, `validate` |

Use an identity that is not bound to a run. Project `list` returns one page
of visible Projects with a saved Policy head, the current stored revision.
Other Project commands require `--project-id`. Project reads use current
Project access. Project validation requires a current Project Owner or Tenant
Administrator and the `projects.admin` scope. Platform administrator status
alone does not grant Project access. Platform commands require current
Platform Administrator authority; `apply` also requires `projects.admin`.

- `show` returns metadata for the head or a named revision. `history` returns
  one page of revisions. Pass the returned cursor unchanged to read the next page.
- `export` verifies the canonical content hash and writes the complete
  artifact, including companion files, to a new file. Standard output contains
  metadata and the output path, not the artifact.
- `decisions` reads Platform decisions for a Policy ID or Project Skill
  decisions for a resource ID with `--resource-type skill`. It returns
  recorded decisions, not enforcement status.
- `validate` checks an artifact for the selected scope and returns bounded
  validation results without changing Policy.
- `apply` takes a Platform artifact, an expected head revision (or `none`
  for an empty head), and a reason. The server checks current Platform write
  authority and rejects a stale head with HTTP 409. The server disables
  writes by default. With writes enabled, a new request prepares a pending
  change; it does not activate a revision.
  If the response is lost, repeat the same command with the same input,
  expected revision, and reason. The CLI reuses the saved request IDs.

For arguments and examples, see the [Platform Policy guide](../guide/cli.md#read-validate-and-apply-platform-policy)
and [Project Policy guide](../guide/cli.md#read-project-policy-sources).

## Acceptance

- Check the command matrix. Platform `list` and Project `apply` fail before
  contacting the server. Project reads reject a response for another Project.
- As a caller without access to another Project, run `show` for that Project.
  Check that the server denies the read and returns no Policy data.
- Read the current head and an exact revision. Check cursor continuation for
  Project listing and history. Read decisions at each supported scope and
  check that private fields are absent.
- Export an exact revision with companion files, then validate the export
  without a write. Change a companion file and check that a hash mismatch
  stops validation before a request is sent. Check that an export hash
  mismatch leaves no output file.
- Read the Platform head, then apply an authorized edit at the expected
  revision or with `none` for an empty head. Check that the result reports a
  pending preparation and that its saved `proposedContentSha256` matches
  the input artifact's `contentSha256`. Read the head again. Check that its
  revision and hash are unchanged, or that it is still empty.
- Check that a stale head returns a conflict. Revoke the caller's Platform
  write authority, then submit a new apply request. Check that the server
  denies it and saves no preparation for that request.
- Drop the response to an authorized apply and repeat the same command.
  Check that it reuses the saved IDs and returns the original preparation.
