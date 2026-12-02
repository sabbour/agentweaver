<a id="experience-overview"></a>

# What the web app can do

Use Agentweaver in the browser to choose a project, start work, inspect runs,
and respond to requests from agents. Open a configured Agentweaver deployment
and [sign in](./onboarding-auth.md) before you begin.

## Common terms

| Term | Meaning |
| --- | --- |
| Project | The workspace for a team's configuration, access, tasks, and runs. |
| Run | One execution in a project. A run contains one or more sessions. |
| Session | One node in a run's session tree, such as the coordinator or an agent. |

## Choose where to work

1. Read **Overview** for project metrics, recent runs, and items that need your
   input.
2. Open [**Projects**](./projects.md) to find or create a project.
3. Select **New session** to [start a chat](./runs-sessions.md#start-a-new-chat).
4. Open **Sessions**, **Orchestrations**, **Overview**, or a project
   **Dashboard** to inspect an existing run.

The project, run, and session shown in the app depend on your current access.
You do not enter a project ID, run ID, or API key to open a listed item.

## Browser pages

| Page | What you can do |
| --- | --- |
| **Overview** | Read project metrics, recent runs, and requests that need your input. |
| **Sessions** | List your runs across projects and start a new session. |
| **New session** | Choose a project, enter the first message, and start a chat. |
| **Projects** | Find projects, create a project, and open a project Dashboard. |
| **Dashboard** | Read setup status, metrics, recent runs, team information, and quick actions. |
| **Board** | Capture and edit tasks, set prerequisites, and move tasks between Backlog, Ready, Active, and Done. |
| **Orchestrations** | List a project's active and finished runs. |
| **Agents** | Review agents and edit or scan a charter. |
| **Skills** | Browse, preview, import, and assign Skills. |
| **Memories** | Search and manage Memories for a run and an agent. |
| **Settings** | Change project configuration and manage access. |
| **Policies** | Read, compare, and validate Platform Policy drafts. |
| **Account settings** | Manage sign-in and the GitHub Repo App connection. |
| **Platform settings** | Read platform component and provider information that your role allows. |

Project pages also include Flow, Workflows, Workspace, Observability,
Diagnostics, Heartbeat, and Cluster. A page shows when its information is not
available in this version.

## Use tasks and runs

**Start task** adds a task to the selected project's **Backlog** and opens the
Board. It does not start a run.

**New session** creates a run from a project and a first message. The run opens
on the **Chat** tab after it starts.

Run lists show the newest runs first. Select **Load more** to read another page.
Open a run by selecting **Open**; you do not type its ID.

## Work on a run

On a run page, select a tab:

| Tab | Purpose |
| --- | --- |
| **Chat** | Read recorded messages and send a message to an active session. |
| **Topology** | Inspect the session tree, select a session, and use available session actions. |
| **Approvals** | Answer questions and approve or reject pending requests. |
| **Activity** | Read a summary of recorded run activity. |
| **Changes** | Read repository access, captures, and produced files. |
| **Usage** | Read usage and accounting information. |
| **Run settings** | Read the model, configuration revisions, and allowed platform implementations used by the run. |

The `view` URL parameter accepts `chat`, `topology`, `approvals`, `activity`,
`changes`, `usage`, or `selection` for **Run settings**. **Chat** opens by
default. The older Orchestrations run address opens the current run page.

The notification bell lists requests across projects. Select a question or
approval to open its run on **Approvals**. A backlog-promotion request opens
the project Board. **Dismiss** hides a notification. It does not answer it.

For a step-by-step procedure, continue with
[Runs and sessions](./runs-sessions.md).
