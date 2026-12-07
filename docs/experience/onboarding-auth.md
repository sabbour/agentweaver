# Sign in and access

Use this page to sign in to the Agentweaver browser app, access a project, and
open a run. Agentweaver signs you in through the Identity Broker. You do not
enter a browser API key.

## Before you begin

- Open your organization's Agentweaver web app.
- Use an identity with the project access required for the operation.
- Allow the sign-in popup. Agentweaver uses a full-page sign-in when a popup
  is unavailable.

## Sign in

1. On the sign-in card, select **Sign in**.
2. Complete sign-in in the Identity Broker.
3. If the Broker shows **Review access**, review **App** and
   **Requested permissions**.
4. Select **Approve** or **Decline**.

After approval, Agentweaver opens the page you requested. `/` opens
**Overview**. After a full-page sign-in, Agentweaver opens **Projects**. A
callback opens the app only after it matches the sign-in transaction that
started it.

## Set up AI access

After sign-in, the app shows an AI-access guide and a first-run tour. The guide
does not read your current provider status.

- To connect GitHub Copilot, open a project, select **Settings**, and then
  select **Connections**.
- To manage project provider drafts, use **Project settings** >
  **Connections**.

See [Project connections](./connections.md) for the connection steps and
status controls.

## Open a run

Open a run from a link or notification, or select **Open** on **Sessions**,
**Overview**, a project **Dashboard**, or **Orchestrations**.

1. Open the run. **Opening this run…** appears while Agentweaver signs in to
   the exact project and run.
2. If the silent sign-in fails, the page opens read-only run history with your
   project sign-in. Select **Sign in for this project and run** when you need
   live run access.
3. If the Broker shows **Review access**, select **Approve** or **Decline**.

Each run uses a separate run sign-in. When you leave the run page, Agentweaver
returns to your project-level sign-in.

## Sign out

Select **Account** in the navigation rail, then select **Sign out**. You can
also select **Sign out** on **Account settings**.

Signing out clears the Agentweaver browser session. It does not disconnect
GitHub connections or sign you out of the external identity provider.

If you reload without signing out, Agentweaver restores the session when the
Broker still has a valid session and consent. If the Broker needs input, the
app shows the sign-in card.

## Resolve sign-in errors

| State or error | Action |
| --- | --- |
| Configuration error on the sign-in card | Ask the deployment administrator to set the Broker URL, OAuth client ID, redirect URI, and scopes. |
| Microsoft Entra denies sign-in or rejects the client or callback | Use the tenant and account authorized for Agentweaver, then start sign-in again. |
| **Waiting for Identity Broker** | Complete the popup flow within ten minutes. |
| Declined consent, invalid state, or unmatched callback | Start sign-in again. |
| `401` response | Sign in again after Agentweaver finishes its token refresh attempt. |
| `403` response or ambiguous tenant context | Use an identity with current access to the requested tenant, project, and operation. |
| **Sign in for this project and run** | Select the button and sign in for the project and run shown by the page. |

Continue with [Projects](./projects.md) to select a project, or
[Runs and sessions](./runs-sessions.md) to start a run.
