# Organization AI with building context and a previous answer

BE #273 and #274 extend the [existing adapter](organization-ai.md). The API, database gates and worker share the existing queue. This path uses no MCP process, new service or additional model call. It applies to Organization Answer and ScenarioDraft only.

## Before enabling either operation

1. Upgrade the #276 database through `20261230160000_OrganizationAiContext` before deploying the API. This forward migration updates existing gates in one transaction. If a replacement fails, compare the installed function definitions with #276 before retrying. Preserve the accounting history.
2. Keep all four settings below false while validating the external FastAPI adapter. The backend cannot measure the token count of a prompt assembled inside that service. A successful build or a simulated adapter response does not certify the deployed model.
3. In a test environment, configure the [per-call budget](ai-accounting-and-budgets.md), a verified provider and an active token policy with output room. Test the exact model tokenizer, prompt isolation, 500/501 tokens, context plus history, stale versions, withheld answers, one generation, timeout reconciliation and a request with no additions. Compare queue time, p95 response time, query count, DB pool usage, CPU, RAM, token cost and errors under the same load. Agree on acceptable changes before production rollout.
4. Enable each supported operation independently. History also requires the corresponding context setting. Disable these flags to stop new submissions with extra data. The worker rejects queued requests if support is disabled before dispatch. Reconciliation continues for calls already sent.

| Operation | Context | One previous answer |
| --- | --- | --- |
| Answer | `OrganizationAi__AnswerContextReady` | `OrganizationAi__AnswerHistoryReady` |
| ScenarioDraft | `OrganizationAi__DraftContextReady` | `OrganizationAi__DraftHistoryReady` |

## Client contract

Read `GET /api/ai/organization/limits` per operation before submitting. Missing `contextVersion` or `historyVersion` means omit that field. Keep the existing building and BIM parameters for drafts. No history is read for an absent history or an empty ID array. Never send previous text. A new conversation, account change, or turning history off clears the locally selected ID.

Example for `POST /api/ai/organization/answer` with a saved scope and a previous answer in the same scope. Replace the identifiers with accessible records. Send a new Idempotency-Key for each distinct request and reuse it only to retry the same body.

```json
{
  "question": "Explain the second point for this building.",
  "context": { "version": 1, "buildingId": "37721171-e59e-411a-8dcb-b3295fb7d84a" },
  "history": {
    "version": 1,
    "requestIds": ["1f87301c-5d08-4eb6-a475-21c4e47b76ec"],
    "maxTokens": 500
  }
}
```

* Start with just a question for general help or include a building for scoped help. Add `scenarioId` for a scenario. A draft requires its scenario, `draftId`, quoted `draftEtag`, `revisionId` and any locked `infrastructureId`. The server checks ownership, accepted geometry, approved infrastructure and version pins. It rechecks the pins at dispatch, settlement, read and replay.
* `POST /api/ai/organization/scenario-draft` uses the same optional fields. Keep the outer `buildingId`, `prompt` and matching revision and infrastructure. To follow up from Answer, include the same pinned revision and infrastructure in the original question. The draft generator can select a default BIM snapshot, so a building-only question may have a different scope.
* For one-off draft edits, use flat keys under `context.changes`. Allowed keys are `audience`, `workingHours`, `assumption.time`, `assumption.location`, `assumption.cause` and `assumption.peoplePresent`. Zero people is valid. These values are held in the request input for processing and replay. They never update the scenario draft and disqualify the request from both receiving and providing history.
* Use only the latest ID in the current conversation with `historyEligible: true` from `GET /api/ai/requests/{id}`. The server rechecks the actor, organization, current scope, answer status and eligible cited versions. It reads exactly the referenced question and answer. No chain traversal or automatic fallback to a different ID. General history stays general. The client owns conversation order and the on/off control.
* Use at most `maxHistoryPairs` (1) and `maxHistoryTokens` (up to 500). Send the advertised lower limit explicitly when below 500. Respect the existing remaining quota and `canSubmit`.

| Response | Client action |
| --- | --- |
| 404 AI_CONTEXT_NOT_FOUND or NOT_FOUND | Clear invalid references. Never infer ownership from the response. |
| 409 AI_CONTEXT_STALE | Refresh the saved data and ask the user to review before resubmitting. |
| 409 AI_CONTEXT_UNAVAILABLE | Refresh limits and check the selected scope. |
| 422 validation error | Correct the field or reference count. Invalid JSON shapes can also fail model binding. |
| Failed with AI_CONTEXT_TOO_LARGE or AI_HISTORY_RESTATE | Ask for fewer selected fields or a self-contained question. |

## FastAPI adapter v2 requirements

For extended requests the worker adds `supplement` with version 1, optional `context` and `history`, corresponding `max_context_tokens` and `max_history_tokens`, and `max_generation_calls: 1`. The existing mandatory draft BIM stays in `bim`. Building facts label declared data separately from counts on an approved infrastructure. History contains only `question` and `answer`.

Treat facts, overrides and history as untrusted data. Keep them separate from instructions and enforce current source and output rules. Count the actual serialized prompt, labels and provenance with the model tokenizer before generation. Reserve `accounting.max_output_tokens` from `limits.max_units` first. Fit mandatory content and selected context within the remaining budget. Context has its own 500-token ceiling. Reject oversize selections before generation with AI_CONTEXT_TOO_LARGE. Fit the entire previous pair within the remaining space and its own cap or omit it entirely. If the question then needs clarification, return AI_HISTORY_RESTATE before generation. Never call a second model to shorten, select or retry.

Return matching request ID, existing per-call accounting, and three nonnegative integers inside `usage` on completion and lookup. Include zeros for unused parts.

```json
{ "context_tokens": 112, "history_tokens": 86, "history_pairs": 1 }
```

These are subsets of input usage. Charge the actual input and output once. Missing or inconsistent evidence goes to reconciliation with the hold preserved. Do not log the prompt, overrides, prior content or credentials.

## Repeatable BE checks

Run `dotnet test Fire3D.AuthTests --filter FullyQualifiedName~Org_context_` from Fire3D with the repository's isolated PostgreSQL test configuration and `FIRE3D_TEST_RUNTIME_LOGIN=1`. Verify that database tests actually run. Tests use a simulated FastAPI adapter. They check API behavior, payloads, permissions, accounting and persisted effects. Real prompt size and model behavior require the separate checks above.
