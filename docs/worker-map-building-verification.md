# Verify lease recovery, 2D backfill and building risk history

This is an operator procedure for #262, #263 and #265. It records no production results.
Use a separately authorized change window. Confirm database identity and installed migrations, back up the public schema and data before migrations, and check restore readiness. Use separate read-only and maintenance roles. Keep signed URLs, credentials and worker payloads out of reports.

## Android job 454d8a0c-a9d9-42dd-b37e-a2aa542755c6

1. Confirm migration `20261227100000_ProcessingLeaseExpirationLimit` and the deployed API version. Check `ProcessingWorker:MaxConsecutiveLeaseExpirations` on every instance (default 3, positive). Run [the inspection query](../scripts/lease262-inspect.sql) in a read-only transaction with visibility of the job and its history. Record the UTC observation time, kind, target, job and attempt status, counter and event counts. Investigate `NOT_VISIBLE` as a scope or database issue.
2. An overdue running attempt is handled by the existing recovery loop or next worker pull. A queued job already at the cap is stopped by the next normal worker claim. Confirm the configured dispatcher or pull worker is operating. A live lease must finish or expire normally. Avoid direct SQL changes to jobs, receipts or events.
3. Repeat the observation after a recovery cycle and another poll. For exhaustion, expect `STOPPED`, one exhaustion audit record for that attempt, a failed job, an expired attempt and stable requeue count. Check `GET /api/processing-jobs/{jobId}` and the revision's processing jobs list for `WORKER_LEASE_EXHAUSTED`. Lifetime expiries may exceed the current consecutive count. A previously successful or cancelled job needs no retry.
4. If the job is queued and delivery failed, inspect Redis publication and handoff history separately. Retrying delivery preserves prior attempt expiries. After resolving the worker outage, an authorized operator can use `POST /api/processing-jobs/{jobId}/retry` with a fresh `requestId` and reason for a failed job. Reuse the same request ID and body after a lost response. Verify a single new delivery, reset counter and a different attempt ID. Keep the worker logs for diagnosis.

## Old scenario versions and their maps

1. Run [the inventory](../scripts/map263-inventory.sql) with a read-only account that can see all relevant rows and execute `accepted_geometry_attempt`. Retain the number of versions per revision, accepted attempt ID and version IDs in the operator record. Reconcile the sum of `total_versions` with the scoped count of scenario versions. Each row covers all versions of a revision. `MATCH` requires an active building and organization, a saved snapshot and both exact GLB pins. Investigate every exclusion. A missing pin or incompatible version requires a separate product decision. Never change an existing pin.
2. First locate **AC20 version 1**, then **Chung cư UAT version 7**. Confirm tenant, building, scenario, version ID and revision ID with each owner. Names and version numbers alone can be ambiguous. Record the scenario hash, current GLB ID and SHA-256, accepted attempt, QA result, review status and release IDs, package artifact IDs and hashes before the operation.
3. For each distinct eligible revision, follow [the operator commands](geometry-map-backfill.md) one at a time. Refresh the inventory before apply. Proceed only for `eligible=true`, unchanged identity and a `READY` dry run. For `EXISTS`, verify the existing registration and bytes. For `LEGACY_MAP_EXISTS`, skip apply and check the owner endpoint directly. The maintenance verifier does not support legacy maps. Investigate missing inputs and conflicts without replacing any object or rerunning Geometry.
4. After apply require `--verify` to report `VERIFIED`. On interruption repeat inspection and dry run first. If inputs still match, retry the same operation. A checksum mismatch, conflicting output or changed accepted attempt stops that revision for investigation.
5. As the owning **OrganizationUser**, call `GET /api/scenario-versions/{versionId}/web-preview` for each compatible old version. Require HTTP 200 and compare the ticket's scenario hash, revision, attempt and GLB pins. Fetch the signed `url` before expiry without cookies or bearer token. Check the downloaded byte length against `sizeBytes` and SHA-256 against `mapSha256`. Parse the downloaded JSON, check schema `fet3d.map2d/1`, revision, source hash and nonempty floors. Open the preview and check floor selection and layout. A ticket by itself is insufficient evidence.
6. Compare the 3D, review, QA and release evidence from step 2. Stop if anything changed unexpectedly. If either pilot fails or is ineligible, stop and record why. Only after both named cases have been verified, repeat for **all remaining eligible active revisions**, one at a time. Rerun inventory to identify any remaining eligible rows. Record unresolved cases with reasons and revoke the temporary maintenance grant.

## Building categories

Check the installed category migrations and the existing template mode before testing. Use [the category procedure](building-category-review.md) for activation. The automatic template mode has a separate cutover. Never enable it as a side effect of this check. Compare the approved version, latest submission, assigned expert and Vietnamese effective date. Verify an old confirmation preserves its original group and rule version. For confirmations that predate snapshots, both values must remain unknown.

## Local verification on 2026-12-30

Branch `fix/complete-worker-map-building-issues` at `fd6b6f8`, based on `b362e2a`. Isolated PostgreSQL 17 with restricted runtime logins. The selected run passed 27 cases and skipped the worker smoke case. A separate run of that one case succeeded after configuring the worker, for 28 distinct passing cases across both runs.

```powershell
dotnet test Fire3D/Fire3D.AuthTests --filter "FullyQualifiedName~Category265_|FullyQualifiedName~Category268_|FullyQualifiedName~Lease_inspection_|FullyQualifiedName~Lease_race_|FullyQualifiedName~Map_backfill_|FullyQualifiedName~Map_inventory_|FullyQualifiedName~Lease_limit_|FullyQualifiedName~Package_pull_leases"
# Set the local smoke settings documented in geometry-worker.md before the second run.
dotnet test Fire3D/Fire3D.AuthTests --no-build --filter "FullyQualifiedName~Map_backfill_exports_from_existing_real_geometry"
```

The second run used a synthetic IFC4 building, the local PowerShell and Python Geometry Worker, IfcOpenShell 0.8.5, Shapely 2.2.0, NumPy 2.5.5 and a loopback Moto S3 server. These versions differ from the pinned worker environment. The test produced real geometry and verified backfill, repeat apply and the preview contract. Local results cover database handling of delivery and lease expiry. Live Redis, the deployed worker environment, AWS objects, the historical job and both named pilot versions remain unverified.
