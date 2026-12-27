# Create a missing web preview for one accepted Geometry revision (#263)

Run from the BE root on an operator machine with .NET 10 and a trusted Geometry Worker installation containing fet3d_geometry.map2d.
Apply GeometryMapBackfill first. Use a separate maintenance login with USAGE on public and temporary EXECUTE on public.geometry_map_backfill(uuid,jsonb).
Revoke that grant after the run. Never grant the API or processing worker access to the maintenance function.
Set FIRE3D_BACKFILL_DB and FIRE3D_BACKFILL_BUCKET through the local secret provider.
Use the AWS SDK profile/region with read access to input objects and read + conditional create for the map key only.
For apply, set FIRE3D_BACKFILL_PYTHON to the worker Python executable and FIRE3D_BACKFILL_WORKER to the directory containing fet3d_geometry.
Reserve local temporary disk space for the original GLB and metadata. The operator command times out after 20 minutes.

    dotnet run --project Fire3D/GeometryMapBackfill -- --revision-id UUID --dry-run
    dotnet run --project Fire3D/GeometryMapBackfill -- --revision-id UUID --apply
    dotnet run --project Fire3D/GeometryMapBackfill -- --revision-id UUID --verify

Use the source revision UUID of the saved scenario. Check that its geometry artifact and hash are still accepted.
Dry run reads the database only and requires just FIRE3D_BACKFILL_DB. READY means required records exist. Apply verifies byte sizes and hashes and runs only the map exporter.
EXISTS or VERIFIED means the existing map is retained. LEGACY_MAP_EXISTS leaves old floor_map artifacts alone.
Before registration and verification the tool checks both the uploaded bytes and the full SHA-256 returned by HEAD, as required by web preview.
Verification also rechecks the accepted attempt after downloading the map. A failed write leaves no map record.
After an interrupted registration, repeat apply with the same inputs. A differing object or changed Geometry context must be investigated.
Do not remove a conflicting object without checking who owns it. No job, release or validation record needs a reset.
Verify the old version with its owning OrganizationUser via GET /api/scenario-versions/{id}/web-preview and compare 3D artifact, hash and release before and after.
No AWS changes are part of the automated tests. The smoke test uses synthetic IFC, a real local worker and local S3-compatible storage.