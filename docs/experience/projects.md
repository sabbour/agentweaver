# Projects

Use this page to find a project, create a project, read its Dashboard, manage
its Board, and open its runs.

## Choose a project

Sign in through the Identity Broker before you select a project. Your identity
and role assignments determine which projects appear.

1. Select **Projects** in the navigation rail, or open `/projects`.
2. Find the project tile.
3. Select the tile or select **Open**.

Each tile shows the project name, project ID, state, revision, and role names.
**Overview** also lists recently updated active projects under
**Recent projects**.

The project **Dashboard** opens after selection.

## Create a project

You need permission to create a project in the current tenant.

1. On **Projects**, select **Create project**.
2. In **Project name**, enter up to 120 characters.
3. In **Start from**, select **Blank project** or **GitHub repository**.
4. For **GitHub repository**, enter the repository as `owner/name` or as its
   `github.com` address. Review the GitHub Repo App account and connection ID
   shown in the dialog.
5. Select **Create project**.

**Blank project** does not require a GitHub connection.

For **GitHub repository**, the button becomes available after the app confirms
a connected GitHub account. The app checks that connection again when you
create the project. If the account changes, review the updated account and
select **Create project** again.

If project creation succeeds but the repository settings do not save, keep the
new project. Do not create it again.

1. Open the project and set **Repository** in **Settings** > **Repository**.
2. Follow [Connect GitHub Repo App](./connections.md#connect-github-repo-app)
   to confirm the connection ID and save the repository settings.

After creation, the project list refreshes and you become the project Owner.

## Read the project Dashboard

Open `/projects/:projectId` to read the **Dashboard**:

- **Readiness** shows the default model, repository, team, and Skills setup.
  The main action opens the next setup step.
- Summary tiles show **Active runs**, **Needs input**, **Runs in range**, and
  **Success**. Select a tile to open **Orchestrations**.
- **Activity** shows a UTC date range, a **Runs over time** chart, and run
  totals.
- **Model and agent usage** shows runs, requests, token counts, duration,
  cost, and unpriced requests by model and agent.
- **Recent runs** lists the newest runs in the project.
- **Team** links to **Agents**.

Costs appear in the units reported by the service. A missing value appears as a
dash. Select **Refresh** to reload the project, configuration, runs, and
metrics.

## Scan a charter when you save it

1. Open **Agents** for the project.
2. Select an agent, then select **Charter**.
3. Change the role or charter content.
4. Select **Scan on save**.
5. Select **Save charter**.

The app scans the saved charter and shows the covered count and any missing
vector IDs. A scan result does not become project configuration.

## Use the project Board

You need permission to view the project. Capturing, editing, queueing,
archiving, and changing prerequisites require permission to change the
project.

The Board shows run counts, **Open runs**, **Human review**, **Problems**, and
**Run history** above four task columns:

- **Backlog**: captured tasks that are not queued.
- **Ready**: tasks queued for an eligible run to claim.
- **Active**: tasks claimed by a run.
- **Done**: tasks with a closed lifecycle.

### Add or change a task

1. Select **Board**, or open `/projects/:projectId/board`.
2. To add a task, enter a title under **Intake** and select **Add**.
3. To change a task, select its edit button, change **Title** or
   **Description**, and select **Save**.
4. Use **Mark Ready** or **Move to Backlog** to change queue state.
5. Add or remove prerequisites on an unclaimed task, or select **Archive** to
   hide it from the Board.

A saved edit shows **Task saved.**

To delete an eligible task, select **Delete task**, then confirm. Deletion
removes the task and its prerequisite links. It does not remove a linked
repository issue. **Cancel** makes no request.

Each card shows its title, description, prerequisites, and linked repository
issue. **Automation running** marks a task that an automation is changing.
Use **Move earlier** or **Move later** on an open Backlog or Ready task to
change its position. Use **Send all to Ready** to queue eligible Backlog
tasks.

If another save changes the backlog while you are editing, refresh the Board
and repeat the action.

### Start a task from any project page

Select the floating **Start task** button. Enter a title, then select **Add**.
The app adds the task to **Backlog** and opens the Board.

**Start task** does not start a run. To start a run, select **New session**.

## Open a run from the project

1. Open **Orchestrations**.
2. Find the run under **Active** or **Recent**.
3. Select **Open**.
4. If Agentweaver asks for run access, complete
   [run sign-in](./onboarding-auth.md#open-a-run).

**Active** contains runs that are working, open, or waiting for input.
**Recent** contains finished runs. Each section shows the newest runs first.
Select **Load more** for another page or **Refresh** to reload the lists.

To see runs across projects, open **Sessions**.

## Resolve project states

- **Loading projects** means Agentweaver is reading the project list.
- **No projects yet** means no projects are returned for your current identity.
  Create a project or ask a tenant administrator for access.
- **No access to this board** means the current identity cannot read the
  project backlog.
- **Couldn't load the board** identifies a Board read failure. Select
  **Try again**.
- **No tasks yet** identifies an empty backlog.

Change a project in [Project configuration](./configuration.md). The browser
does not include project deletion or repository cloning controls.

Continue with [Runs and sessions](./runs-sessions.md) to start or inspect a
run.
