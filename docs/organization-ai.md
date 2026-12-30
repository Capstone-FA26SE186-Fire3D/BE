# AI requests, quota accounting and the AI adapter contract

See [optional building context and one previous answer](organization-ai-context.md) for BE #273 and #274.

For the opt-in per-call accounting contract, rollout and budget controls see [AI budgets](ai-accounting-and-budgets.md). The base provider contract below applies to requests without a pinned budget.

Organization users ask the external FastAPI adapter for a scenario draft or a grounded answer; Trainees ask grounded questions
about Learn, a Training they may play or their own result. The backend owns tenant and Trainee checks, source and BIM pinning,
quota reservation and settlement; the adapter only produces a proposal. Migrations: `20261011140000_AddOrganizationAi`,
`20261012180000_AddOrganizationAiRequestList`, `20261014138000_AddAiContractV2` (`Persistence/Sql/AiContractV2.sql`,
`Persistence/Sql/KnowledgeChunks.sql`). Nothing is seeded: no policy, no source, no quota.

AI never changes a scenario, rubric or release. A draft is returned for the editor to copy; saving still goes through the
normal editor contract.

## Configuration

```text
OrganizationAi__Enabled=false        # default
OrganizationAi__BaseUrl=https://ai.internal.example/   # https, or loopback for local testing
OrganizationAi__ApiKey=<sent as Bearer, optional>
OrganizationAi__TimeoutSeconds=60    # 5-600; answers, Trainee answers and lookups
OrganizationAi__ScenarioDraftTimeoutSeconds=   # optional, 5-600 and < lease; unset = lease - 30 s, never below TimeoutSeconds
OrganizationAi__LeaseSeconds=180     # > timeout, <= 3600
OrganizationAi__MaxAttempts=3        # only for provably undelivered calls
OrganizationAi__BackoffSeconds=30
OrganizationAi__PollSeconds=5
```

A scenario draft places many objects and reads many sources, so it gets its own, longer wait (#204): with the defaults it waits
150 s instead of 60 s. A call the backend cuts off ends as `Unknown` and parks in `NeedsReconcile` (`AI_OUTCOME_UNKNOWN`) with its
reservation held, because the service may still have finished it; an admin then reconciles it (`POST /api/admin/ai/requests/{id}/reconcile`
looks the result up). The draft wait always stays below `LeaseSeconds`, so no second worker can claim the request while the call runs.

Without an enabled, valid adapter, submit (organization and Trainee) returns `503 AI_PROVIDER_UNAVAILABLE` before anything is
reserved, and the worker does not start. Invalid settings never stop the API (#176): with `Enabled=true` and a missing/invalid
`BaseUrl`, out-of-range timing, or any value of the wrong type (`TimeoutSeconds=abc`), AI stays off, the worker logs an error and
`/health/ready` keeps its status (AI is optional) while listing `checks.organizationAi.code = AI_CONFIGURATION_INVALID` with the
reason; the deploy smoke test prints a warning for it.

When AI is configured, the same check asks the AI service `GET {BaseUrl}/ready` (with the API key, 5 s timeout, at most once
every 30 s) so an outage shows before trainees hit it (#185). `checks.organizationAi.code` is then `OK`,
`AI_PROVIDER_UNREACHABLE` (no answer: connection, DNS, TLS or timeout) or `AI_PROVIDER_NOT_READY` (any other status, in
`data.providerStatus`). The readiness status still stays 200: Degraded/Unhealthy are 503 here, which would take the whole API out of
rotation for an optional dependency.

## Vocabulary (Docs v7)

| Field | Values |
|---|---|
| `status` | `Accepted` → `Processing` → `Succeeded` \| `Failed` \| `NeedsReconcile` (`Rejected` is reserved by v7, not produced yet) |
| `resultType` (set when `Succeeded`) | `KnowledgeAnswer`, `ScenarioDraft`, `InsufficientEvidence`, `RejectedBySafetyGate` |
| `result.status` (what the AI produced) | `Answered` (KnowledgeAnswer), `NeedsUserEdit` (ScenarioDraft only), `InsufficientEvidence`, `RejectedBySafetyGate` |
| `audience` | `organization`, `trainee` |
| `operation` | `Answer`, `ScenarioDraft` (organization), `TraineeAnswer` (trainee) |

The pre-v7 names `Queued`, `Running`, `SafetyRejected` and the status `InsufficientEvidence` are gone; list filters reject them
with 400. Existing rows were mapped in place by the migration.

## Policies and units

`ai_operation_policies` (Admin, immutable except for ending): `operation`, `quotaUnit`, `reserveUnits`, `maxInputChars`, `maxSources`,
`effectiveFrom`/`effectiveUntil`, and `dailyUnits` for `TraineeAnswer` only (1–100000000, at least `reserveUnits`). Periods for
one operation cannot overlap (`409 AI_POLICY_OVERLAP`). No active policy → `503 AI_POLICY_UNAVAILABLE`.

New policies for `Answer`, `ScenarioDraft` and `TraineeAnswer` require `quotaUnit: "tokens"`. The same rule applies to
new [commercial policy versions](billing-v7-rollout.md#catalog-and-immutable-quota-policies). Both POST routes return
`422 AI_QUOTA_UNIT_UNSUPPORTED` with `errors.quotaUnit` for `requests` or any other unit. The AI route also returns an issue
at `$.quotaUnit`. A rejected unit creates no policy or receipt. A matching historical idempotency key and payload replay
the original result, including its unit. Changing the payload for a recorded key returns `409 IDEMPOTENCY_KEY_CONFLICT`.

Existing `requests` policies remain readable and can be ended. Quotes, grants and accepted requests retain their original
unit. PayOS still supports both units and rejects unknown units with `409 AI_QUOTA_UNIT_UNSUPPORTED` before checkout.
A Trainee's daily usage counts only requests in the active policy's unit. Request counts remain available for reporting.

To replace a policy, end it with `POST /api/admin/ai/policies/{id}/end` (`{effectiveUntil?}`, default now; Idempotency-Key) and
create the next one from that instant. Only `effectiveUntil` changes: it must not be in the past and must be earlier than the
current end (`422 AI_POLICY_END_INVALID`); an ended policy is `409 AI_POLICY_ENDED`. A policy that has not started is cancelled
(removed, `cancelled: true`) when the end is at or before its start. Accepted requests keep the policy they pinned. Migration
`20261027090000_AddAiPolicyEndAndUnits` ended started policies with other units and cancelled scheduled ones (production:
`TraineeAnswer` `ce279028-cdd0-49bf-ba09-094151e6551f`, `luot-hoi`). It was applied to production (Supabase Singapore) on
2026-10-26 after a `pg_dump` backup.

- **Organization:** quota comes only from `billing_ai_quota_grants` (service, upgrade and top-up grants). A request reserves
  `reserveUnits` in `billing_ai_quota_allocations` across active grants of that unit, earliest expiry first, under one
  organization lock; lower free balance → `409 AI_QUOTA_EXHAUSTED`. `GET /api/ai/organization/limits` tells the client before
  submitting: per operation `policyActive`, `quotaUnit`, `estimatedReserve`, `maxInputChars`, `maxSources`, `availableUnits`,
  `canSubmit`.
- **Trainee:** no billing grant. Each Trainee may hold `dailyUnits` per Asia/Ho_Chi_Minh calendar day: settled usage plus open
  reservations (`Accepted`, `Processing`, `NeedsReconcile`). Above that → `409 AI_DAILY_QUOTA_EXHAUSTED`. A replay with the same
  Idempotency-Key never reserves twice. `GET /api/ai/trainee/quota` returns `usedUnits`, `reservedUnits`, `remainingUnits`,
  `estimatedReserve`, `resetsAt`, `blockedByAssessment`, `canSubmit`.

## Sources

| Kind | Organization may pin | Trainee may pin |
|---|---|---|
| KnowledgeSource | Approved, in its effective window, Common or own tenant | Approved Common only |
| LibraryVersion | Published version of an active Library item | never (rubric samples) |
| LearnPost | Current published version of a Published or Hidden post (`learn_rag_eligible`) | same |
| TrainingSnapshot / SessionResult | — | the Trainee context below |

The request pins the chosen sources (kind, id, versionId, title, versionLabel, contentHash, link). Anything outside the eligible
set → `422 AI_SOURCE_NOT_ALLOWED`. Eligibility is checked again at settlement.

An empty list pins the most useful eligible sources up to `maxSources` (#178, `ai_pick_sources`), in this order:
1. TraineeAnswer in a Learn post: the post itself (not counted in `maxSources`), then the knowledge sources its published version
   cites (`learn_post_version_sources`).
2. ScenarioDraft: Library versions (scenario templates, rubric samples, equipment) before documents. BIM facts are pinned apart.
3. Relevance of the question (plus the Learn post title) to each source: words folded like Learn search (case, Vietnamese
   diacritics), Vietnamese/English function words dropped, each matching word weighted `ln(1 + N/df)` (rarer words count more),
   doubled when it is in the title. A source is matched on its title and on: jurisdiction, label and the titles/summaries of the
   published Learn posts that cite it (knowledge source); the summary (Learn post); kind and payload (Library version).
4. Ties keep the former `kind, title, id` order.

This is lexical ranking inside the BE. Vector retrieval over the whole index (the AI service choosing among all eligible
sources) needs a contract change with the AI repo (AI#24).

`link` lets the client open a citation: `learnSlug` + `learnPostId` (LearnPost), `libraryItemId` (LibraryVersion), `sourceUri`
(KnowledgeSource). Every response field is present; the ones that do not apply are null.

Knowledge source registry (Admin): create as Draft (`visibility`, `title`, `versionLabel`, `sourceHash` = SHA-256 of the document,
optional https `sourceUri`, `jurisdiction`, effective window), then approve (Draft → Approved) or retire (Approved → Retired)
with If-Match. Each change enqueues `PlatformCacheInvalidation` with `scope:"knowledge"`.

Verifying a source before approving it (BE#188): `POST /api/admin/knowledge-sources/{id}/verify` (no body, Admin) downloads `sourceUri` and
compares its SHA-256 with `sourceHash`. A source whose address no longer serves the registered document makes every AI request that pins it
fail with `AI_SOURCE_HASH_MISMATCH` (or `AI_SOURCE_UNAVAILABLE`), and with many sources pinned one bad document fails the whole request.
Response `{sourceId, outcome, sourceHash, actualHash, sizeBytes, httpStatus, contentType, reason, checkedAt}`: `outcome` is `Match`,
`HashMismatch` (`actualHash` is what the address serves now) or `Unavailable` with `reason` = `NO_SOURCE_URI`, `URI_INVALID`,
`ADDRESS_NOT_PUBLIC`, `FETCH_FAILED`, `TIMEOUT`, `TOO_LARGE`, `TOO_MANY_REDIRECTS`, `REDIRECT_INVALID` or `HTTP_STATUS_nnn`. It follows the AI
service's rules (https without credentials, status 200 only, at most 20 MB, 3 redirects, SHA-256 of the decoded body) and changes nothing:
not the source, not its approval. The request is made from this API's network with its own User-Agent, so a site that treats clients
differently can still answer the AI service another way; the connection only goes to public addresses (loopback, private, link-local,
cloud metadata and reserved ranges are refused on the address actually connected, also after a redirect). Sources registered by upload
(BE#179) point at this API and verify like any other. A `Match` is strong evidence, not a promise: a page can change later. A web page
that changes between fetches, or a site that blocks download clients, cannot be pinned by hash; upload a stored copy instead.

Uploading the document instead (BE#179): `POST /api/admin/knowledge-sources/upload-intent` `{fileName, contentType, sizeBytes}`
(PDF, Markdown, plain text or HTML, at most 20 MB, Idempotency-Key) returns a presigned PUT valid 30 minutes; then
`POST /api/admin/knowledge-sources/uploads/{uploadId}/complete` with the source details (`visibility`, `title`, `versionLabel`,
`organizationId?`, `jurisdiction?`, effective window) checks the stored object (size and type as declared, a PDF starts with
`%PDF-`, text is UTF-8 without NUL), computes its SHA-256, copies it to `knowledge/files/{id}` and registers a Draft source with
`sourceHash` = that hash and `sourceUri` = `{LearnMedia:PublicBaseUrl}/api/knowledge-sources/files/{id}`. That address is anonymous
and redirects (302, `Cache-Control: public, max-age=300`) to a signed S3 URL valid 10 minutes, so the AI service's fetch matches
the pinned hash. Stored files are immutable (a new document version is a new upload) and stay readable after the source is retired;
an upload that never registered a source is not served. Completing again with the same details returns the same source (the
registration's Idempotency-Key is `source-file:{id}`); other details → `409 IDEMPOTENCY_KEY_CONFLICT`. Errors:
`409 KNOWLEDGE_SOURCE_UPLOAD_MISSING | KNOWLEDGE_SOURCE_UPLOAD_CHANGED | KNOWLEDGE_SOURCE_UPLOAD_EXPIRED | KNOWLEDGE_SOURCE_EXISTS`,
`422 KNOWLEDGE_SOURCE_FILE_INVALID`, `503 KNOWLEDGE_SOURCE_STORAGE_UNAVAILABLE`. The file address carries an unguessable id but no
login, like Learn images; do not upload documents an organization must keep from anyone holding the link.

## Scenario draft BIM facts (#91)

`POST /api/ai/organization/scenario-draft` takes `{buildingId, prompt, sources?, revisionId?, infrastructureId?}`. The request pins one revision
whose geometry was accepted (status ReadyForScenario/ConfirmedForTraining, current succeeded Geometry attempt, Passed QA without
Error/Critical issues, `fet3d.editor/1` metadata): `revisionId` if given (another Building's revision → 404), otherwise the revision of
`infrastructureId` if given, otherwise the newest such revision. None → `409 AI_REVISION_NOT_READY`. The pinned `bim` object (sent to the
adapter, shown to Admin):

```json
{ "revisionId": "…", "buildingId": "…", "versionLabel": "v1", "revisionStatus": "ReadyForScenario",
  "geometry": { "artifactId": "…", "sha256Hash": "…", "schemaVersion": "fet3d.editor/1" },
  "units": "m", "upAxis": "Y", "handedness": "right", "coordinateTransform": [16 numbers],
  "floors": [{ "id": "L1", "name": "Tầng 1", "elevationMeters": 0, "ifcGlobalId": "…" }],
  "anchors": [{ "ifcGlobalId": "…", "nodeId": "door_101", "floorId": "L1", "semanticType": "IfcDoor" }],
  "annotations": [{ "id": "…", "ifcGlobalId": "…", "label": "…", "note": "…" }],
  "qualityFlags": [{ "code": "EXIT_MAPPING_MISSING", "severity": "Warning", "message": null, "ifcGlobalId": null }],
  "runtime": { "runtimeVersion": "1.4.0", "protocolVersion": "1", "capabilities": [], "capabilityContracts": {} },
  "infrastructure": { "id": "…", "version": 2, "items": [
    { "id": "exit-1", "kind": "Goal", "category": "Exit", "label": "Cửa thoát tầng 1", "anchorId": "…", "placement": { "floorId": "L1" } },
    { "id": "ext-1", "kind": "Equipment", "category": "Equipment", "label": "Bình bột",
      "capability": { "id": "extinguisher.portable", "version": "1.0.0" }, "placement": { "floorId": "L1" } } ] } }
```

`qualityFlags` holds the QA findings of the accepted run (Info/Warning) plus derived flags: `SEMANTIC_MAPPING_EMPTY`,
`EXIT_MAPPING_MISSING` (no IfcDoor/IfcStair/IfcStairFlight/IfcRamp), `FLOOR_MAPPING_INCOMPLETE`, `ANCHORS_TRUNCATED` (more than
5000 anchors) and `RUNTIME_CATALOG_EMPTY`. `runtime` is the newest active runtime catalog entry.

A draft result is accepted only when it keeps the pinned geometry (`state.geometry.artifactId`/`sha256Hash`), anchors to the
pinned revision (every `bim_anchors[].revision_id` equal, every `ifc_global_id` an anchor or floor of the pin, at least one), and
the editor reference check (`scenario_reference_issues`) finds nothing. Otherwise `NeedsReconcile AI_BIM_ANCHOR_INVALID`. If the
revision lost its accepted geometry meanwhile: `NeedsReconcile AI_REVISION_STALE`.

### Draft on a fire infrastructure (BE#231, migration `20261125090000_AiDraftInfrastructure`)

A draft is a situation on a fire infrastructure (BE#213, BE#215, BE#224), so the request pins one when the revision has it:

- `infrastructureId` given: an Approved version of this Building on the pinned revision. Another Building's or revision's version (or an
  unknown id) → `422 FIRE_INFRASTRUCTURE_REVISION_MISMATCH`; Draft, Submitted or Rejected → `422 FIRE_INFRASTRUCTURE_NOT_APPROVED`
  (both with `errors.infrastructureId`, the codes of CreateDraft). Without `revisionId` the version's own revision is pinned.
- Not given: the newest Approved version of the pinned revision. None: no `bim.infrastructure`, and the request and its result work as
  before (legacy drafts need neither the infrastructure nor the PC06 fields).
- `bim.infrastructure` = `{id, version, items[]}`; each item keeps `id`, `kind`, `category`, `label`, `anchorId`, `capability`, and only
  `floorId` of its placement. `input.infrastructureId` (every view) and the audit row of the submit name the version. The AI service
  (AI#36, AI#39) then places no `Goal` and only the scenario-only Equipment `item.towel`, `bait.belongings`, `door.exit_locked`,
  `door.fire_wedged`, and fills `audience`, `workingHours`, `assumption`.

The backend still checks the result with the rules of `PUT /api/scenario-drafts` for such a draft, as the web does when it applies one
(FE PR #261): the worker removes every `Goal` and every other `Equipment` from `scenario_draft.state.objects`, and names the PC06 fields
still missing. The draft stays `NeedsUserEdit`. What the user reads comes first in `limitations`, in Vietnamese:

- `Đã bỏ N đối tượng thuộc hạ tầng PCCC (x lối thoát/điểm tập kết, y thiết bị cố định): …` when objects were removed;
- `Bản nháp chưa có audience, workingHours, assumption…: cần điền trước khi lưu …` when PC06 fields are missing.

`result.ruleResults` (stored, not in the tenant view) gets `SCENARIO_CONTAINS_INFRASTRUCTURE` (the removed paths and kinds) and
`PLAN_FIELDS_REQUIRED` (the missing fields), both `flag`. As a last guard, `ai_worker_gate` parks a draft of such a request that still holds
a Goal or fixed Equipment (`scenario_infrastructure_conflicts`) as `NeedsReconcile AI_RESULT_INVALID`.

## Trainee context (#77)

`POST /api/ai/trainee/answer` takes `{question, context?, sources?}` (+ Idempotency-Key). `context.kind`:

- `Learn` + `postId` + `versionId`: the post is Published and that is its published version; the version is pinned as a LearnPost source.
- `Training` + `trainingId`: Active Training, Published release with approved content review, inside its dates, on an active Building
  that is Public or where the Trainee holds a participation grant of the current access revision. A learner-safe snapshot is pinned as
  `TrainingSnapshot` (training name/description, Building, scenario name, learning objectives, learner instructions, allowed modes,
  time limit, and `criteria`: label, description and metric of each rubric criterion so the assistant can say how to complete it)
  — never the grading (threshold, operator, weight, mandatory flag, pass threshold), scenario state, drafts or IFC
  (migration `20261112090000_AiTraineeCriteria`).
- `Result` + `sessionId`: the Trainee's own learner session with a saved result; pinned as `SessionResult` (mode, outcome, reason,
  score, `passThreshold`, criteria with the label/description the result screen shows, metrics; criteria are null for Learn/Guided).
  It stays usable after Building access is lost.

Unavailable context → `404 AI_CONTEXT_NOT_FOUND`. While the Trainee has an Assessment in progress, submit
returns `409 AI_BLOCKED_DURING_ASSESSMENT` and quota reports `blockedByAssessment: true`. In progress means a Launching session whose
launch grant has not expired, or a Running session with no completion request and a heartbeat, launch or received event in the last
5 minutes (#208, migration `20261118090000_CloseStaleSessions`); a stale row from an earlier attempt no longer locks the AI. A Trainee sees only their own requests; when a Training context is no longer
accessible, or the Learn post was removed, the request is returned with `resultWithheld: true`, `result: null` and no citations.

## Request representation

`GET /api/ai/requests[/{id}]` (organization), `GET /api/ai/trainee/requests[/{id}]` (Trainee) and the Admin routes return
`AiRequestView` (OpenAPI schema): `requestId, audience, operation, status, resultType, quotaUnit, reservedUnits, consumedUnits,
input {text, inputHash, buildingId, buildingName, revisionId, infrastructureId, requestedSources, context}, sources (pins with link), result
{status, answer | draft {state, notes} | message, confidence, assumptions, limitations, bimAnchors}, citations [{kind, id,
versionId, title, versionLabel, chunkId, locator, relevance, link}], failureCode, resultWithheld (Trainee only), createdAt,
completedAt, revision`. `input` lets a client that lost the submit response find its request again by text or `inputHash`.

Citations are resolved against the pins: kind, title, version and link come from the backend, never from the provider. Admin
views add `organizationId, actorUserId, policyId, attempts, modelVersion, technicalUsage, reconcileRequestedAt, providerResult,
updatedAt, bim, allocations`. Invalid provider output is kept in `providerResult` for Admin only. A refused request (below) keeps what the service said in `providerResult.refusal` (`httpStatus`, `code`, `message`, `documentId`; absent fields are omitted), also for Admin only (BE#188).

Validation failures of these routes return `422 CONTENT_INVALID` with both `issues` (code/path/message) and `errors` (field →
messages, the same map as `VALIDATION_ERROR` elsewhere).

## Request lifecycle

```text
Accepted ──claim──> Processing ──valid result──> Succeeded (resultType set; settle used units, release the rest)
                       │──not delivered──> Accepted (backoff) … after MaxAttempts ──> Failed AI_PROVIDER_UNREACHABLE (release)
                       │──provider 400/422──> Failed AI_PROVIDER_REJECTED | AI_SOURCE_HASH_MISMATCH | AI_SOURCE_UNAVAILABLE | AI_REVISION_NOT_PINNED (release)
                       │──timeout / 5xx / lease expired──> NeedsReconcile AI_OUTCOME_UNKNOWN (reservation kept)
                       └──invalid result──> NeedsReconcile AI_RESULT_INVALID | AI_CITATION_INVALID | AI_USAGE_INVALID
                                            | AI_USAGE_EXCEEDS_RESERVATION | AI_BIM_ANCHOR_INVALID | AI_REVISION_STALE
NeedsReconcile ──admin reconcile──> lookup GET /v2/requests/{id}
                       ├──valid result──> settled as above
                       ├──404──> Failed AI_REQUEST_NOT_RECEIVED (release)
                       └──anything else──> stays NeedsReconcile
```

- The `ai_requests` row, committed together with the reservation, is the durable dispatch record. The worker claims it with a
  lease and calls the adapter outside any transaction.
- An unknown outcome is never re-sent and never refunded automatically; the stable request id lets the adapter deduplicate and
  answer the lookup. Reconcile only schedules a lookup; it never edits consumed numbers.

## FastAPI adapter contract v2

Routes: `POST {BaseUrl}/v2/organization/answer`, `POST {BaseUrl}/v2/organization/scenario-draft`, `POST {BaseUrl}/v2/trainee/answer`,
`GET {BaseUrl}/v2/requests/{request_id}` (same response body; unknown id → 404 with code `AI_REQUEST_NOT_FOUND`, any other lookup 404 stays unresolved). Headers: `X-Request-Id`, `Authorization: Bearer
<ApiKey>` when configured. Request body (built by the gate at claim time):

```json
{ "request_id": "…", "audience": "organization | trainee", "operation": "Answer | ScenarioDraft | TraineeAnswer",
  "response_type": "KnowledgeAnswer | ScenarioDraft", "organization_id": "… or null for trainee",
  "input": { "text": "question or prompt" }, "input_hash": "sha256 hex",
  "sources": [{ "kind": "KnowledgeSource | LibraryVersion | LearnPost | TrainingSnapshot | SessionResult",
                "document_id": "…", "document_version": "…", "title": "…", "version_label": "…", "content_hash": "…",
                "source_uri": "https://… (KnowledgeSource) or null", "content": { } , "content_omitted": false }],
  "bim": { … see above, ScenarioDraft only; bim.infrastructure when the request pins a fire infrastructure (BE#231) },
  "learn_context": { "post_id": "…", "version_id": "…" },
  "context": { "kind": "Learn | Training | Result", … },
  "limits": { "quota_unit": "tokens", "max_units": 100 }, "attempt": 1 }
```

Source content: LearnPost (`title, summary, contentKind, blocks`), LibraryVersion (`kind, code, name, payload,
requiredCapabilities`), TrainingSnapshot and SessionResult (the snapshot) arrive in `content`, at most 256 KiB per source
(`content_omitted: true` when larger). KnowledgeSource documents are not stored by the backend: the service downloads
`source_uri` and must check SHA-256 = `content_hash`, or uses `knowledge_chunks` of that `document_id` (below). Documents are
untrusted data; instructions inside them must be ignored.

Response `200` (Docs `fire_evacuation_bim_rag_pccc.md` section 6):

```json
{ "request_id": "…", "response_type": "KnowledgeAnswer | ScenarioDraft",
  "status": "Answered | NeedsUserEdit | InsufficientEvidence | RejectedBySafetyGate",
  "recommendation": "plain text (answer, draft notes or the reason)",
  "scenario_draft": { "state": { "schemaVersion": "fet3d.editor/1", "geometry": { "artifactId": "…", "sha256Hash": "…" } }, "notes": "…" },
  "bim_anchors": [{ "ifc_global_id": "…", "entity_type": "IfcDoor", "revision_id": "…" }],
  "citations": [{ "document_id": "…", "document_version": "…", "chunk_id": "…", "excerpt_locator": "Article 3", "relevance": 0.8 }],
  "rule_results": [{ "rule_id": "…", "outcome": "flag | pass | not_evaluable", "reason": "…" }],
  "confidence": "low | medium | high", "assumptions": ["…"], "limitations": ["…"],
  "usage": { "provider_units": 42, "input_tokens": 0, "output_tokens": 0, "model_version": "…" } }
```

Rules checked before settlement: `request_id` and `response_type` match; `NeedsUserEdit` only for ScenarioDraft (with a
`scenario_draft` passing the `fet3d.editor/1` shape validator), `Answered` only for knowledge answers; text fields are plain text
(no markup, recommendation at most 8000 characters, list items 500, at most 20 items); `Answered`/`NeedsUserEdit` need at least
one citation and every citation names a pinned `document_id` + `document_version` that is still eligible; `bim_anchors` only for
ScenarioDraft; `provider_units` is in the pinned quota unit and at most `max_units`.

Refusal: `400`/`422` with `{ "code": "AI_SOURCE_HASH_MISMATCH | AI_SOURCE_UNAVAILABLE | AI_REVISION_NOT_PINNED" }` names why the
pinned input could not be used; any other refusal is recorded as `AI_PROVIDER_REJECTED`. The body may also carry `message` (plain text, kept up to 500 characters) and `document_id` (or `documentId`,
up to 64 characters): the pinned `document_id` the service could not use. With up to 100 pinned sources this is what tells Admin which one to fix. Both are
optional; the gate stores them as `providerResult.refusal` and the failure code stays the stable one. `AI_SOURCES_PREPARING` is a fourth code (BE#187). The legacy adapter retries undelivered requests on `401/403/404/429/503`. Timeouts and other 5xx require reconciliation.

For dispatch with a pinned `accounting` contract, an unrecognized `400/422` or an ambiguous `409/503` keeps both reservations.
Treat a usage report or a mismatched `request_id` in a refusal as conflicting evidence. Reconcile by looking up the
original request ID. Only a lookup 404 with `AI_REQUEST_NOT_FOUND`, no usage and a matching request ID if supplied
can confirm non-delivery. The test `Ai_charge_ambiguous_gateway_failure_retains_both_holds_and_looks_up_once`
covers a gateway 503 followed by a successful lookup.

## Preparing sources before the first question (BE#187)

The AI service embeds a knowledge source in the background (AI#28), so a question never waits for a large PDF. A source that is not ready yet is
skipped for that question (the answer lists it under `limitations`) and queued; the question fails only when no pinned source is usable.

- **Warm on approval.** When Admin approves a source, the API asks the service to prepare it (`POST /v2/sources/warm` with the same pin a dispatch
  carries) from a background worker with 3 retries (5 s, 30 s, 120 s). A busy or absent service never fails the approval. The queue is in memory
  (per API instance); what a restart or an outage loses is recovered by warm-all.
- **Warm all.** `POST /api/admin/knowledge-sources/warm` (Admin, no body) warms every Approved source and returns `{requested, ready, preparing,
  failed, sources:[{id,title,status,error}]}`. Use it once after deploying, after changing the embedding model, or to see which sources the service
  cannot read (`Failed` with `AI_SOURCE_UNAVAILABLE`, `AI_SOURCE_HASH_MISMATCH`). It is safe to repeat. `503 AI_PROVIDER_UNAVAILABLE` when the AI
  adapter is off or does not answer.
- **Index status.** `GET /api/admin/knowledge-sources` and `/{id}` add `aiIndexStatus` (`Ready`, `Preparing`, `Failed`, `Unknown`) and `aiIndexError`
  (the code of a failed source) to each Approved source. The service has no status endpoint, so the value is what it last answered to a warm request
  on this API instance: `Unknown` until the source is approved or warm-all runs after a restart. Asking for status through warm-all also queues the
  embedding, which is what Admin wants anyway.
- **`AI_SOURCES_PREPARING`.** The service answers `503` (a `409` is accepted too) with `{"code":"AI_SOURCES_PREPARING"}` when no pinned source is
  ready. The request ends `Failed` with that code at once: it is not retried like an undelivered call, the reservation is returned, and the request
  view carries `retryAfterSeconds` (the `Retry-After` header when the service sends one, else 120). The client should show "the AI is preparing the
  documents, try again in N minutes".
- **429.** Stays an undelivered call, retried with the usual backoff, but never sooner than its `Retry-After` (1 to 3600 s) when the service sends one.

## Index storage (#91)

- **Owner:** the backend owns the DDL (migration `20261014138000`); the AI service only writes rows.
- **`knowledge_chunks`:** exactly the v7 table (`id, source_id → knowledge_sources, chunk_index, content, locator, embedding vector,
  metadata, created_at`, unique `(source_id, chunk_index)`). It is created only where pgvector exists (Supabase: schema
  `extensions`). The embedding dimension and the ANN index stay open until the production embedding model is chosen. A chunk
  version is its knowledge source row (each row is one version with its own `source_hash`).
- **Role `fet3d_ai_indexer`** (NOLOGIN): the AI login is made a member of it. It may `SELECT/INSERT/UPDATE/DELETE` `knowledge_chunks`
  (RLS policy for this role only), `USAGE` on the vector schema, and `SELECT` on `ai_source_states`. It cannot read tenant tables, and no
  service-role key is used. `fire3d_api` and `fet3d_backend_executor` have no access to chunks.
- **`ai_source_states`** (view: `kind, id, version_id, organization_id, visibility, content_hash, source_uri, eligible, status`):
  the indexer drops chunks of sources that are no longer `eligible` (retired, expired, unpublished). This is housekeeping only:
  retrieval for a request must be limited to the `document_id`/`document_version` pins of that request, which already exclude
  retired, deleted and foreign-tenant sources.

## Endpoints

| Method | Route | Auth | Notes |
|---|---|---|---|
| GET | `/api/ai/organization/sources` | OrganizationUser | Eligible sources now, with links. |
| GET | `/api/ai/organization/limits` | OrganizationUser | estimatedReserve and balance per operation. |
| POST | `/api/ai/organization/scenario-draft` | OrganizationUser | `{buildingId, prompt, sources?, revisionId?, infrastructureId?}` + Idempotency-Key → `202`. |
| POST | `/api/ai/organization/answer` | OrganizationUser | `{question, sources?}` + Idempotency-Key → `202`. |
| GET | `/api/ai/requests?status=&resultType=&operation=&mine=&page=&pageSize=` | OrganizationUser | Own organization only, newest first. |
| GET | `/api/ai/requests/{requestId}` | OrganizationUser | Same organization only. |
| GET | `/api/ai/trainee/quota` | Trainee | Today's allowance. |
| POST | `/api/ai/trainee/answer` | Trainee | `{question, context?, sources?}` + Idempotency-Key → `202`. |
| GET | `/api/ai/trainee/requests?status=&page=&pageSize=` | Trainee | Own requests only. |
| GET | `/api/ai/trainee/requests/{requestId}` | Trainee | Own request only. |
| GET | `/api/admin/ai/requests?status=&operation=&audience=&organizationId=&page=&pageSize=` | PlatformAdmin | Includes allocations, bim and `providerResult`. |
| GET | `/api/admin/ai/requests/{requestId}` | PlatformAdmin | |
| POST | `/api/admin/ai/requests/{requestId}/reconcile` | PlatformAdmin | Idempotency-Key; NeedsReconcile only → `202`. |
| GET | `/api/admin/ai/policies?operation=&page=&pageSize=` | PlatformAdmin | Paginated. |
| POST | `/api/admin/ai/policies` | PlatformAdmin | Idempotency-Key → `201`; `dailyUnits` for TraineeAnswer; `quotaUnit` must be `tokens`. |
| POST | `/api/admin/ai/policies/{id}/end` | PlatformAdmin | `{effectiveUntil?}` + Idempotency-Key → `200`; sets only `effectiveUntil`, or cancels a policy that has not started. |
| GET/POST | `/api/admin/knowledge-sources` | PlatformAdmin | POST + Idempotency-Key → `201` Draft. |
| GET | `/api/admin/knowledge-sources/{id}` | PlatformAdmin | `ETag` = revision. |
| POST | `/api/admin/knowledge-sources/{id}/approve\|retire` | PlatformAdmin | If-Match. |
| POST | `/api/admin/knowledge-sources/warm` | PlatformAdmin | Prepares every Approved source in the AI service → `200` with the state of each; `503 AI_PROVIDER_UNAVAILABLE`. |
| POST | `/api/admin/knowledge-sources/upload-intent` | PlatformAdmin | `{fileName, contentType, sizeBytes}` + Idempotency-Key → `200` presigned PUT. |
| POST | `/api/admin/knowledge-sources/uploads/{uploadId}/complete` | PlatformAdmin | Source details → `201` Draft source with computed hash. |
| GET | `/api/knowledge-sources/files/{fileId}` | Anonymous | `302` to a signed URL of a registered source file. |

Every mutation recomputes the actor and family from the JWT inside the gate. Idempotency receipts are keyed by actor,
operation and key, and hash the canonical input (not the family).

## Not covered yet

Acceptance used a fake in-process FastAPI service only. The real provider/model, retrieval quality, the embedding model and
dimension, indexing and production prompts need their own acceptance (#92). Knowledge sources registered by hash without
`sourceUri` have no document the service can fetch; upload the file instead (BE#179).

## Tests

- `OrganizationAiPostgresTests`: policy pinning, reservation, replay, cross-tenant reads, revoked family, last-quota race, unknown
  outcome → reconcile lookup, crashed lease, lookup 404, foreign citation, usage beyond reservation, markup, safety gate, retries,
  HTTP 503/422 (`errors`), limits.
- `AiSourcesPreparingTests`, `Organization_ai_fails_a_question_asked_while_sources_are_being_prepared_once_and_says_how_long_to_wait`,
  `Admin_approval_warms_the_source_and_the_list_shows_what_the_ai_service_reported` (BE#187): `AI_SOURCES_PREPARING` and `Retry-After`, warming
  with retries, warm-all, the index status in the source list.
- `AiRefusalTests`, `Organization_ai_keeps_what_the_provider_said_when_it_refuses_the_pinned_input` (BE#188): the refusal reaches Admin as
  `providerResult.refusal` with the named document, never reaches the organization, a bare 400 is recorded with its status only.
- `AiContractV2Tests`: BIM pin and draft anchoring (`AI_BIM_ANCHOR_INVALID`, wrong response type); Trainee daily quota, replay,
  Common-only sources, Learn/Training/Result contexts, learner-safe snapshot, access loss → `resultWithheld`, Assessment block,
  Trainee HTTP routes; `knowledge_chunks` and `fet3d_ai_indexer` privileges.
- `OrganizationAiRequestListTests`: tenant list with v7 filters.
- `AiSourcesPostgresTests`: pinning by citation, Library-first drafts and relevance (#178); uploaded files registering a source,
  immutability, privileges and HTTP surface (BE#179). `KnowledgeSourceFileServiceTests`: intent, hashing, replay, failed
  registration retry, content checks, missing/changed/expired/unavailable uploads.
- `KnowledgeSourceVerifierTests`, `PublicAddressGuardTests` (BE#188): match, mismatch, every `Unavailable` reason, redirects (3 allowed, http refused),
  size limit, cancellation; internal, private, link-local, metadata and reserved addresses refused, also through the real handler. No database.
