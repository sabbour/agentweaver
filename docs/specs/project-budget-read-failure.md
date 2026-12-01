# Specification: Deny model turns when the project budget read fails

**Status:** Reviewed.

This specification covers Orchestrator model-turn admission in v1 ([#2954](https://github.com/sabbour/agentweaver/issues/2954)).

## Problem and goals

Orchestrator reads the current project spend budgets before it admits a model turn. Today, [the shared client](../../services/orchestrator/Agentweaver.Orchestrator/ProjectsRunSelectionClient.cs) converts HTTP `404 Not Found` into an empty budget list. Both consumers treat that list as confirmation that there are no project budgets. A failed read can therefore omit a configured project cap from admission.

## Intended behavior and requirements

Remove the `404` fallback from `ReadCurrentProjectSpendBudgetsAsync`. Let the existing invalid-response check reject `404` as `projects_run_selection_contract_invalid` (HTTP `502 Bad Gateway`). Keep a valid `200 OK` response with `Cache-Control: no-store` and an empty budget list as the explicit no-project-budget response. The other admission checks still apply.

## Contracts and boundaries

- [Root model turns](../../services/orchestrator/Agentweaver.Orchestrator/ExecutableActionGrantOwnerStore.cs) read budgets before issuing the action grant that permits the turn.
- [Native child model turns](../../services/orchestrator/Agentweaver.Orchestrator/MafExecutionDispatchEndpoints.cs) read budgets before admitting and sending a new turn.

Both use the same client. Preserve authorization, validation of successful reads, and budget calculations. Policy approvals and Copilot credit limits stay unchanged. [#2657](https://github.com/sabbour/agentweaver/issues/2657) remains open for its separate approval and credit-limit acceptance.

## Failure and recovery

On `404`, stop the attempted turn before Orchestrator issues a root action grant or admits and sends a new child dispatch. A later eligible attempt reads the current budgets again through the existing path.

## Acceptance and validation

Extend `CoordinatorRootAdmissionEnforcesAcceptedModelAndToolBudgets` in [RuntimeNumericLimitsPostgresTests.cs](../../tests/Agentweaver.Orchestrator.Core.Tests/RuntimeNumericLimitsPostgresTests.cs). Use the existing Projects response fixture and grant and reservation queries.

| Criterion | How to verify | State |
| --- | --- | --- |
| A `404` stops an otherwise eligible turn. | Return `404` for the budget read. Assert the existing contract error and zero action grants and model-turn reservations. | Planned |
| A valid empty `200` permits an otherwise eligible turn. | Restore the fixture's valid empty response. Verify that the turn receives a current grant and records one reservation. | Planned |

Confirm in the reviewed diff that the child dispatch still uses the shared read before preparation and send.

## Rollout and compatibility

Update [Spend budget rules](../guide/configure-providers.md#spend-budget-rules) and add `.changeset/2954-project-budget-read-failure.md` as a patch changeset for `Agentweaver.Orchestrator`. The fix changes error handling, not the budget route, response schema, configuration, or database.
