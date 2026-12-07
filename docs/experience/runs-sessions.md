# Runs and sessions

Use this page to start or stop a run, inspect a run, message a session, answer
requests, and read activity and usage. A **session** is one node in a run's
session tree.

## Before you begin

- To inspect a run, open it from **Sessions**, **Overview**, a project
  **Dashboard**, or **Orchestrations**.
- To create a run, you need permission to create runs and a current project
  grant for the Orchestrator role.
- Agentweaver signs in separately for each exact project and run.

You do not type a run ID. Select **Open** on a run list or open a run link. If
silent run sign-in fails, the page opens read-only run history with your
project sign-in and keeps **Sign in for this project and run** for live access.
If a live run read fails, select **View history** to open the read-only
history.

**Sessions** lists runs started by the signed-in user across the projects that
user can read. The newest runs appear first.

## Start a new chat

1. Select **New session** in the navigation rail or on **Sessions**.
2. Select an active project from **Project**.
3. Enter an optional **Title**.
4. Enter the first message.
5. Select **Start chat**.

Agentweaver creates the run with the first message, signs in to that run,
starts it, and opens **Chat**.

If Agentweaver needs run sign-in, the page shows **Your chat in *project* is
saved. Sign in to start it.** Select **Sign in** to continue. A sign-in
failure leaves **Try again** and **Dismiss** on the page. **Dismiss** removes
the pending view; the saved run remains on **Sessions**.

The first message is limited to 32,768 UTF-8 bytes. The default title uses the
first 80 characters of the message. If start times out, select **Try again**.

## Stop a run

To stop a run, use a project sign-in as a project Owner, Contributor, or
tenant administrator. Run sign-in lets you open the run; it does not grant
permission to stop it.

1. Open the run.
2. Select **Stop run** in the page header.
3. In **Stop this run?**, read the consequence and select **Stop run**.

**Stop run** appears while a run is idle, active, or blocked. The action stops
the agents and ends the run. Select **Cancel** to close the dialog without
sending a stop request.

## Inspect a run

The run page shows the run state, session count, elapsed time, pending
decisions, and update state. **Run details** contains the owner-reported
status.

The **Run tree** lists the sessions. Select a session to inspect it. The page
reads current run information every five seconds. Select **Refresh** for an
immediate read.

| Tab | What you can do |
| --- | --- |
| **Chat** | Read available user and assistant messages and message an active session. This tab opens by default. |
| **Topology** | Inspect the session graph and select a session. |
| **Approvals** | Answer a question or approve or reject a pending request. The tab shows the pending count. |
| **Activity** | Read short summaries of messages, actions, decisions, and project rules. |
| **Changes** | Manage GitHub App repository access and read captures and produced files. |
| **Usage** | Read recorded usage and accounting totals. |
| **Run settings** | Read the model, configuration revisions, and allowed implementations selected for the run. |

Use the `view` URL parameter with `chat`, `topology`, `approvals`, `activity`,
`changes`, `usage`, or `selection` for **Run settings**. An unknown value opens
**Chat**.

**Run settings** describes the settings used when the run started. Later
project changes do not alter the running selection. **Allowed implementations
for this run** shows each component's choices; it does not identify the
implementation currently executing.

### Read egress records

1. Select **Egress** in the run header.
2. If prompted, select **Sign in for this project**.
3. Read the **Session tree** and **Egress** sections.
4. In **Egress**, select **Load more** to read the next 50 records.

The Egress table shows `host`, `address`, `port`, `verdict`, `firstSeen`,
`lastSeen`, and `count`. The table shows stored records, not all traffic.
**No stored records** identifies a successful empty read. For a transient
failure, select **Retry**. See [Read egress in the web client](../guide/manage-agenthost-egress.md#read-egress-in-the-web-client).

## Send a message

You must be signed in for the exact run. The coordinator or the session you
select must be active.

1. Open **Chat**. The coordinator is selected by default.
2. To message another active session, select it in the **Run tree**.
3. Enter a message.
4. Select **Send**, or press Ctrl+Enter.

The page shows **Message accepted.** The message also appears in the local
composer list. Reloading the page clears this local list. **Messages** reads
recorded user and assistant text when the run service returns it.

## Answer an approval request

1. Open **Approvals**.
2. Read the prompt, session, and request ID.
3. Select an offered answer, or enter text in **Your answer** when the request
   accepts text.
4. Select **Send answer**, **Approve**, or **Reject**.
5. Read the refreshed run state.

If the request changes before you submit, Agentweaver disables the action and
shows **This request is no longer the pending one.** Refresh the run and
answer the current request.

You can open a pending request from the notification bell or from
**Needs attention** on **Overview**. **Dismiss** hides a notification; it
does not answer the request.

## Detach or archive a child session

1. Open **Topology**.
2. Select an attached child session.
3. Select **Detach child** for an active child, or
   **Archive completed child** when both the child and run are complete.
4. Read the refreshed run state.

These actions change the run's lifecycle view. They do not report the health
of the computers running the sessions.

## Read activity and usage

**Activity** shows earlier events first and adds new events as they arrive.
The run strip shows **Live**, **Connecting**, or **Reconnecting** for the event
stream.

**Usage** preserves unreported and unpriced measurements. A missing value is
not a zero-cost measurement.

## Resolve run errors

- A read error appears in the affected area, such as the run, run settings,
  usage, or a session.
- An empty run tree or request list reflects the current response.
- **Messages** shows a state when recorded text is unavailable.
- A changed approval request disables the old action.
- A failed run start or stop keeps the retry action on the page. Use that
  action with the same run.

Continue with [Project connections](./connections.md) to manage repository
access for a run, or [Knowledge](./knowledge.md) to manage Memories.
