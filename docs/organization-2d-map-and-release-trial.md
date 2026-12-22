# Organization 2D floor map and 3D trial on the release package (BE#259)

For [FE#324](https://github.com/Capstone-FA26SE186-Fire3D/FE/issues/324) and [Mobile#132](https://github.com/Capstone-FA26SE186-Fire3D/Mobile/issues/132), plan "Phương án C" (22/12/2026). Migration `20261222090000_OrganizationFloorMapAndReleaseTrial` (`Persistence/Sql/OrganizationFloorMapAndReleaseTrial.sql`, additive).

On the version screen the organization has two independent, optional checks of a **saved scenario version**:

| Check | Route | Needs a build? | Creates |
|---|---|---|---|
| 2D layout check (Web) | `GET /api/scenario-versions/{versionId}/floor-map` | No. Works before, during, after a 3D build and when it failed | Nothing: no job, playtest, Trial unit, seat, score, receipt or audit row |
| 3D trial (Android) | the existing playtest routes with `packageSource: "ReleasePackage"` | The version's ReleasePackage, Succeeded and QA Passed | One playtest; start uses one Trial unit when the Building has no paid service (existing policy). No job, no package, no release, nothing on the learner side |

QA, content review (thẩm định), release Build/Publish and learner rules are unchanged. Skipping both checks still allows release.

## 1. 2D floor map

### Where the map comes from (Unity#180 contract)

The Unity repository (Unity#180, Geometry worker) was not reachable from the backend team's tools (private), and "BE PR #180" is an unrelated AI PR, so the contract below is defined by the backend from what it already stores and must be confirmed by Unity#180:

- The Geometry worker (Python + IfcOpenShell, once per IFC revision) adds an **optional** output in the same attempt as `preview_glb`:
  `artifactType: "floor_map"`, `schemaVersion: "fet3d.floormap/1"`, `objectKey: <outputPrefix>floor_map.json`, `sha256Hash`, `sizeBytes` (at most 96 MiB), `outcome: "Passed"`, `issues: []`, and `metadata` = the header in [`contracts/ifc/v1/floor-map.schema.json`](../contracts/ifc/v1/floor-map.schema.json):

  ```json
  {
    "schemaVersion": "fet3d.floormap/1",
    "revisionId": "<lease revisionId>",
    "geometryAttemptId": "<lease attemptId>",
    "sourceSha256": "<inputs[0].sha256 of the lease (IFC)>",
    "glbSha256": "<sha256Hash of preview_glb of this attempt>",
    "units": "m", "upAxis": "Y",
    "bounds": { "min": [0, 0, 0], "max": [40, 7, 25] },
    "floors": [ { "id": "L1", "name": "Tầng 1", "elevation": 0 }, { "id": "L2", "name": "Tầng 2", "elevation": 3.5 } ],
    "generator": { "name": "GeometryWorker", "version": "1.0.0" }
  }
  ```

- The file body (floor areas and openings, walls, columns, doors, obstacles, stair links by GlobalId, in GLB coordinates) is opaque to the backend and parsed by the Web worker. Its inner schema is owned by Unity#180 and FE#324.
- **Isolation:** one Failed output or Error/Critical issue fails the whole Geometry run. So a map that could not be exported is **omitted**, never registered as Failed. The output route answers `422 FLOOR_MAP_OUTCOME_INVALID` for such a map and `422 FLOOR_MAP_INVALID` (errors per `output.metadata.*` field) for a bad header, wrong schema or a file over 96 MiB; the worker then completes without the map. A worker that never sends a map (older worker) keeps working: GLB, metadata and Android builds are unaffected.

### Read checks (every call)

1. Live session, `OrganizationUser` (PlatformAdmin, Trainee, FireSafetyExpert: 403), user active, the Building and organization of the version active and the user's organization (otherwise 404, like other tenant routes). Any OrganizationUser of that organization may read it (not owner-scoped).
2. The version is saved (immutable `state_snapshot`); the snapshot of **exactly that version** is returned, never "the newest".
3. The map is the `floor_map` of the revision's **accepted Geometry attempt** (current attempt of a Succeeded Geometry job with a Passed run and no Error/Critical issue). A newer accepted attempt without a map means no map: the older map is never served.
4. Header against the database: `schemaVersion`, `revisionId`, `geometryAttemptId`, `sourceSha256` (IFC source of that Geometry job), `glbSha256` (`preview_glb` of the same attempt), size 1 byte–96 MiB, 1–200 floors, then the full header rules (units, Y up, bounds with positive plan area and extents ≤ 10 km, unique floor ids, finite elevations).
5. Storage HEAD: the stored size and S3 SHA-256 checksum must equal the registered ones (an object without checksum is refused). Then a GET URL valid **5 minutes** is signed. No cookies or bearer token are needed for the URL; do not log or persist it.

### Success `200`

`GET /api/scenario-versions/0d6f.../floor-map` (Bearer of an OrganizationUser, `Cache-Control: no-store` in the response)

```json
{
  "scenarioVersionId": "0d6f2a64-6f7b-4c55-9d1c-2b3e4f5a6b7c",
  "scenarioId": "a1b2c3d4-0000-4000-8000-000000000001",
  "buildingId": "b1b2c3d4-0000-4000-8000-000000000002",
  "revisionId": "6f0c1d1e-8a5e-4a43-9a52-0d8b5d7b1a10",
  "versionNumber": 3,
  "scenarioHash": "5e2f…64 hex",
  "snapshot": { "spawnPoints": [ { "x": 1, "y": 2, "z": 3, "rotation": 0 } ], "goals": [ … ], "hazards": [ … ], "blockedElements": [ … ], "scoringConfig": { "timeLimitSeconds": 60, … }, "…": "the saved fet3d.editor/1 state" },
  "map": {
    "artifactId": "c9d8e7f6-0000-4000-8000-000000000003",
    "geometryAttemptId": "0b7d5f0e-2f8f-4f53-9b7f-3d3f4f2b8c21",
    "schemaVersion": "fet3d.floormap/1",
    "sha256": "7aa1…64 hex",
    "sizeBytes": 1834221,
    "url": "https://<bucket>.s3.<region>.amazonaws.com/worker-output/…/floor_map.json?X-Amz-…",
    "expiresAt": "2026-12-22T09:05:00+00:00",
    "metadata": { "schemaVersion": "fet3d.floormap/1", "units": "m", "upAxis": "Y", "bounds": { "min": [0,0,0], "max": [40,7,25] }, "floors": [ … ], "…": "the header above" }
  },
  "glb": { "artifactId": "d1e2f3a4-0000-4000-8000-000000000004", "sha256": "9a8b…64 hex" },
  "layoutCheckOnly": true
}
```

FE: download `map.url` without credentials, check `map.sha256` and `map.sizeBytes` while streaming (the URL answers 403 after `expiresAt`: call the route again), then combine with `snapshot` in the tab only. `layoutCheckOnly` means the result is a layout check, not an assessment.

### Errors (ProblemDetails `{title, status, code, errors?}`)

| Status | `code` | When | FE action |
|---|---|---|---|
| 401 | (`UNAUTHORIZED`) | No/expired token, logged-out session family, user deactivated | Discard map and canvas, sign in again |
| 403 | (`FORBIDDEN`) | Not an OrganizationUser (Admin, Trainee, Expert) | Hide 2D |
| 404 | `NOT_FOUND` | Unknown version, another organization's version, Building or organization deactivated (rights lost) | Discard data, leave the screen |
| 409 | `SCENARIO_VERSION_NOT_SAVED` | Legacy version without snapshot | Save a new version |
| 409 | `FLOOR_MAP_NOT_AVAILABLE` | No accepted Geometry, no map in the accepted attempt (older worker / export skipped), or file missing in storage. `errors.geometry` or `errors.floorMap` | Show "2D not available"; 3D build unaffected |
| 409 | `FLOOR_MAP_INVALID` | Header names another revision/attempt/IFC/GLB, bad schema or dimensions, or stored size/SHA-256 differ. `errors` per field (`revisionId`, `geometryAttemptId`, `sourceSha256`, `glbSha256`, `schemaVersion`, `floors`, `bounds`, `sha256`, …) | Show "2D map invalid", do not draw |
| 503 | `FLOOR_MAP_STORAGE_UNAVAILABLE` | Storage could not be checked | Retry later |
| (storage 403) | — | Signed URL expired | Call the route again for a new URL |

```json
{ "title": "The 2D floor map does not match this IFC revision, Geometry result or schema.", "status": 409, "code": "FLOOR_MAP_INVALID",
  "errors": { "glbSha256": ["The map does not match the GLB of the same Geometry result."], "revisionId": ["The map names another IFC revision."] } }
```

## 2. 3D trial on the QA-passed ReleasePackage

No new route: the existing playtest flow ([playtest-manual-test.md](playtest-manual-test.md)) takes `packageSource`.

### Which package is selected (server only)

`playtest_release_candidate(version)` gives exactly one candidate or a refusal; the client never sends a package or artifact id and there is no fallback:

1. If a release of this (revision, version) exists: its package (`release_packages` + `release_build_provenance`), so the trial uses the same artifact and hash learners receive. Revoked release → `PLAYTEST_PACKAGE_REVOKED`.
2. Otherwise the **newest Succeeded `ReleasePackage` job** of exactly this version and revision (its current attempt).
3. That attempt's validation run must be `Passed` with no Error/Critical issue (`PLAYTEST_PACKAGE_QA_NOT_PASSED`, even if an older build passed), for the same scenario version, revision and scenario hash, with runtime-ready `unity_package` and `manifest` outputs whose five contract fields agree (`PACKAGE_METADATA_MISMATCH`), and, for a release, equal to the release record (`PLAYTEST_PACKAGE_MISMATCH`).
4. The package must have been built after the revision's accepted Geometry: if the shared IFC revision's Geometry was accepted again later, `PLAYTEST_PACKAGE_STALE` (rebuild).
5. Optional `packageHash` in the request must equal the selected package (`PACKAGE_METADATA_MISMATCH`).

Start (Mobile) recomputes the candidate before any entitlement lock or Trial unit: if a rebuild, a release or a geometry change replaced it, `PLAYTEST_PACKAGE_STALE` (or the refusal code above); prepare again. Runtime compatibility is checked at start (`RUNTIME_INCOMPATIBLE`).

### Web: readiness and prepare

`GET /api/scenarios/{scenarioId}/playtest-availability?scenarioVersionId={versionId}&packageSource=ReleasePackage`

```json
{
  "launchEnabled": true, "handoffEnabled": true,
  "entitlement": { "kind": "Trial", "endsAt": "2026-12-31T00:00:00Z", "trialUnitsRemaining": 2 },
  "scenarioVersionId": "0d6f2a64-6f7b-4c55-9d1c-2b3e4f5a6b7c",
  "packageReady": true, "blockers": [], "canCreate": true,
  "packageSource": "ReleasePackage",
  "releasePackage": { "ready": true, "code": null, "artifactId": "5b0e…", "validationRunId": "77aa…", "packageHash": "e3b0…64 hex",
    "manifestHash": "e3b0…64 hex", "buildTarget": "Android", "releaseId": null }
}
```

Not ready: `"packageReady": false, "blockers": ["PLAYTEST_PACKAGE_QA_NOT_PASSED"], "releasePackage": { "ready": false, "code": "PLAYTEST_PACKAGE_QA_NOT_PASSED", … }`. `releasePackage` is reported for every saved version whatever `packageSource` is; without `packageSource` the legacy PlaytestPackage readiness is used. Unknown `packageSource` → 400 `VALIDATION_ERROR`.

`POST /api/scenarios/{scenarioId}/playtests` (`Idempotency-Key` required)

```json
{ "revisionId": "6f0c…", "scenarioVersionId": "0d6f…", "packageSource": "ReleasePackage", "packageHash": "e3b0…(optional)" }
```

`201`, `Location: /api/playtests/{id}`:

```json
{ "id": "9f1e…", "scenarioVersionId": "0d6f…", "artifactId": "5b0e…", "validationRunId": "77aa…",
  "packageHash": "e3b0…", "manifestHash": "e3b0…", "buildTarget": "Android", "packageSource": "ReleasePackage" }
```

`artifactId` + `packageHash` are the evidence of the pinned package (also in the prepare audit row: `new_values.artifactId`, `packageHash`, `packageSource`). `scenarioDraftId` with `ReleasePackage` → 400 (a trial needs a saved version). Same key and input replays the same playtest.

Then, unchanged: `POST /api/playtests/{id}/handoffs` (QR deep link `fet3d://playtest/handoff?code=…`, one-time, 5 minutes, a new code revokes older ones), `GET /api/playtests/{id}` now shows `package.packageSource`.

### Mobile: redeem, download, start

1. `POST /api/playtests/handoffs/redeem` `{ "code": "<43 chars>" }` from the same OrganizationUser's Mobile login. Rights are rechecked: user active and still OrganizationUser of the organization, Building and organization active, the issuing Web session still valid.
2. `GET /api/playtests/{id}/package`: signed files of the pinned package (`fet3d.package/1`), verify every SHA-256 and the manifest hash against `package.packageHash` / `manifestHash` from the status.
3. `POST /api/playtests/{id}/start` `{ "runtimeVersion": "1.0.0" }` (`Idempotency-Key`). `200`:

```json
{ "playtestId": "9f1e…", "scenarioVersionId": "0d6f…", "artifactId": "5b0e…", "validationRunId": "77aa…",
  "packageHash": "e3b0…", "manifestHash": "e3b0…", "buildTarget": "Android", "protocolVersion": "1", "manifestSchemaVersion": "1",
  "runtimeVersion": "1.0.0", "issuedAt": "…", "expiresAt": "…(+5 min)", "launchGrant": "<JWT purpose=playtest>", "generation": 1,
  "packageSource": "ReleasePackage" }
```

The launch grant also carries the claim `package_source`. Launch, heartbeat, `events:batch`, complete and cancel are unchanged; results stay in playtest tables (no learner session, seat, score or analytics). Do not switch to a learning session on any error.

### Trial errors (ProblemDetails `code`)

| Status | `code` | Route | Meaning / action |
|---|---|---|---|
| 400 | `VALIDATION_ERROR` (`errors.packageSource` or `errors.scenarioVersionId`) | prepare, availability | Unknown source, or a draft with ReleasePackage |
| 401 | `UNAUTHORIZED` | all | Session ended or user deactivated |
| 403 | `FORBIDDEN` | all | Not an OrganizationUser (Admin, Trainee, Expert) |
| 404 | `NOT_FOUND` | all | Other organization, other user's playtest, Building/organization deactivated |
| 404 | `PLAYTEST_HANDOFF_INVALID` | redeem | Unknown code or another user's code |
| 409 | `PLAYTEST_HANDOFF_EXPIRED` / `PLAYTEST_HANDOFF_USED` / `PLAYTEST_HANDOFF_REVOKED` / `PLAYTEST_HANDOFF_ISSUER_INVALID` | redeem | Expired, reused, replaced code, issuing Web session ended: create a new QR |
| 409 | `PLAYTEST_PACKAGE_REQUIRED` | prepare, start | No Succeeded ReleasePackage for this exact version: build one |
| 409 | `PLAYTEST_PACKAGE_QA_NOT_PASSED` | prepare, start | Newest build failed QA (no fallback) |
| 409 | `PLAYTEST_PACKAGE_STALE` | prepare, start | Pinned package replaced (rebuild, release) or built before the IFC geometry changed: prepare again / rebuild |
| 409 | `PLAYTEST_PACKAGE_MISMATCH` | prepare, start | Build, run or release record do not match the version |
| 409 | `PLAYTEST_PACKAGE_REVOKED` | prepare, start | The version's release was revoked |
| 409 | `PACKAGE_METADATA_MISMATCH` | prepare | `packageHash` differs from the selected package, or package/manifest contract fields differ |
| 409 | `RUNTIME_INCOMPATIBLE` | start | App runtime does not support the package |
| 409 | `PLAYTEST_ENTITLEMENT_REQUIRED` | start | No paid service and no Trial unit |
| 503 | `PLAYTEST_LAUNCH_UNAVAILABLE` / `PLAYTEST_HANDOFF_UNAVAILABLE` | start / handoffs | Not configured |

## 3. Compatibility

- Without `packageSource` everything behaves as before (PlaytestPackage selection, availability, receipts). Existing playtests, pins and receipts keep working; their pins are `PlaytestPackage` (new column `playtest_package_pins.package_kind`, default `PlaytestPackage`). Old start receipts replay without `packageSource` (clients default it to `PlaytestPackage`).
- `POST /api/scenario-versions/{id}/package-builds` with `PlaytestPackage` still works; the new Web flow simply stops offering it. Build counts are unchanged: one valid build request is one job, the same input returns the same job, and neither 2D nor the 3D trial creates a job.
- Rollout: apply the migration before the binary. It is forward-only (`Down` throws) and additive; a previous binary works against the new database (it never sends `packageSource`, so it keeps the PlaytestPackage path). To switch the features off without a rollback, the Web hides the 2D button and stops sending `packageSource`; started playtests continue unchanged.

## 4. Tests (actual migrations, restricted runtime logins, fake worker outputs and fake S3)

`AuthIntegrationTests.Org_trial_*`, `Floor_map_*` and `FloorMapContractTests`:

| Acceptance case | Test |
|---|---|
| QA-passed ReleasePackage, QR redeem/reuse, runtime, 1 job before = 1 job after, Trial unit once, no learner rows/release, package id + hash recorded | `Org_trial_reuses_the_qa_passed_release_package_through_the_qr_flow_without_extra_jobs` |
| Failed QA, rebuilt (old pin → stale), newest build failed (no fallback), changed shared IFC geometry → stale | `Org_trial_refuses_failed_qa_rebuilt_old_and_geometry_stale_packages_without_fallback` |
| Released package used exactly, revoked release refused | `Org_trial_uses_exactly_the_released_package_and_refuses_a_revoked_release` |
| Admin, Trainee, Expert, other organization, colleague, expired/reused code, organization or user deactivated | `Org_trial_rechecks_role_tenant_rights_and_qr_codes` |
| Direct HTTP: anonymous 401, Admin/Trainee 403, bad `packageSource` 400 | `Org_trial_HTTP_direct_calls_check_role_and_package_source` |
| 2D: exact saved snapshot, two versions sharing one IFC, retry/replay, 0 side effects (jobs, playtests, receipts, Trial, sessions, seats, results, releases, audit) | `Floor_map_returns_the_saved_snapshot_and_verified_map_without_side_effects` |
| 2D: Admin/Trainee/Expert/other org/unknown version/lost rights, bad hash, missing checksum, missing file, storage down | `Floor_map_refuses_wrong_role_tenant_version_lost_rights_and_bad_bytes` |
| 2D missing does not block 3D; re-accepted Geometry without map; wrong header provenance; bad dimensions | `Floor_map_follows_the_accepted_geometry_and_never_blocks_the_3d_trial` |
| HTTP 401/403/404/200, no-store, no storage key in the body, 0 jobs | `Floor_map_HTTP_route_checks_role_and_returns_no_store_map` |
| Worker output: failed map refused, schema/size/header rules | `Floor_map_worker_output_must_pass_and_satisfy_the_header_contract` |

Not verified here: a real Unity#180 worker, S3, the Web worker/canvas and an Android device (C01, C08, C10 of the FE plan's matrix).
