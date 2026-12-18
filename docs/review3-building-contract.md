# Review 3 building declarations and IFC comparison

This additive API change requires migration `20261218100000_BuildingReview3` before the matching binary. No production migration is performed by these changes. Existing building PUT replacement behavior and publication/readiness gates remain in force.

`riskGroup` is computed by the same function for building details, lists, archive responses, and dossier hazards. Missing floor area is unknown unless storeys alone prove Group1. `riskStatus` is `Complete` or `Incomplete`; `riskMissingFields` names the missing inputs. No statutory threshold is changed. Worker storey counts are IFC inventory, not an automatic replacement for the facility declaration.

## Category catalog

OrganizationUser and PlatformAdmin can read `GET /api/building-categories`. PlatformAdmin can also read `GET /api/admin/building-categories` and write `PUT /api/admin/building-categories/{code}` with `{label,isActive,ruleKey}` and `If-Match`.

Read response: `{items:[{code,label,isActive,ruleKey,version,etag}],allowedRuleKeys:["Apartment","School"]}`. Inactive entries stay readable for historical labels. New choices must be active. Existing code/rule mappings are immutable. Only the existing Apartment and School codes may activate; a new category, including CollectiveHousing test data, is an inactive draft. Create an absent catalog row using `If-Match: "0"`. Existing stale versions return 412, missing headers 428, and unsupported activation/rule changes 422. Catalog edits write an audit entry.

## Official address snapshot

`GET /api/address-catalog/provinces` and `GET /api/address-catalog/wards?provinceCode=...` return `{items,source,version}`. Ward items include `provinceCode`. Unknown/missing province filters return 400.

The embedded `AddressCatalog` snapshot contains 34 provinces and 3,321 wards from the official [NSO administrative directory SOAP service](https://danhmuchanhchinh.nso.gov.vn/DMDVHC.asmx), methods DanhMucTinh/DanhMucPhuongXa with DenNgay `18/12/2026`, captured by the Review 3 coordinator on 2026-12-18. Version: `NSO-2026-12-18`. The dataset contains no duplicate codes or orphan wards. This is the service's current response at capture time, not a transcription of the scanned 2025 decision PDF. Updates require a separately reviewed data/version change; the API makes no runtime external request.

Location adds nullable `provinceCode` and `wardCode`. A ward requires its actual parent province, checked in validation and by a database foreign key. Existing `city`, `district`, and `address` remain separate readable legacy fields. Sending a new province with an incompatible ward is rejected; clients must clear the ward after province changes. Omitting a replacement location retains the stored location, following the existing contract.

Create retries without modern address codes retain the pre-Review-3 canonical request hash, so previously saved idempotency receipts still replay. Requests supplying province/ward codes include those codes in their hash; changing the address cannot replay an unrelated create result.

## Facility comparison confirmation

`GET /api/buildings/{id}/facility-confirmations?revisionId={guid}` returns:

```json
{
  "buildingId": "guid", "revisionId": "guid", "sourceAttemptId": "guid-or-null",
  "buildingVersion": 1, "etag": "\"source-version\"",
  "declaration": {"buildingType":"Apartment","totalFloors":5,"floorAreaSquareMeters":null},
  "ifcReading": null, "current": null, "history": []
}
```

An accepted worker result produces `ifcReading:{source:"worker",sourceRevisionId,sourceAttemptId,counts,inventory}`. Counts are the seven nonnegative integer source counts from `fet3d.ifc-inventory/1`: storeys, spaces, doors, stairs, stairFlights, ramps, rampFlights. Incomplete or legacy inventory stays null, never zero. A door count is not a confirmed-exit count. Only safe numeric inventory fields are copied into the confirmation view; URLs, filenames, arbitrary error text, and usernames are excluded.

`POST` to the same route takes `{sourceRevisionId,sourceAttemptId,reason}` with `If-Match` from GET and `Idempotency-Key`. It returns the same view. `current` and each history row contain `id,actorId,confirmedAt,reason,sourceRevisionId,sourceAttemptId,declaration,ifcReading`; history rows also have `isCurrent`.

Only the building's current organization owner role or PlatformAdmin may confirm. Trainee gets 403; another organization gets 404. The database rechecks active user, organization, and session family under the existing identity/building locks. Missing ETag gives 428; changed declaration/building version, new source revision, stale attempt, or concurrent confirmation gives 412. Missing accepted geometry gives 422 `FACILITY_GEOMETRY_REQUIRED`; legacy/incomplete inventory gives 422 `FACILITY_INVENTORY_REQUIRED`. A reason is required and bounded to 2,000 characters.

The saved declaration and worker reading are immutable snapshots. No declaration field is overwritten from IFC. Source changes invalidate `current` while preserving historical rows. Reusing an actor/key with identical input replays the original saved view; a different input gives 409. Replay does not create another history or audit row. After an uncertain response, clients retain the original body, key and ETag; after replay they read GET again to determine current validity. A definitive 412 requires another human comparison against the latest source before a new intent. Confirmation history/receipts have RLS and reject UPDATE/DELETE; runtime can only mutate them through the restricted SQL gate. This comparison is neither expert review nor facility leader approval and does not grant publication permission.

Forward migration `20261218110000_Review3ConfirmationReason` allows LF, CR and tab inside reasons. Leading/trailing ASCII spaces, tabs and line breaks are trimmed; the remaining length must be 1–2,000 characters. Other control characters are rejected with 422 `VALIDATION_ERROR` and `errors.reason`. NUL is rejected before PostgreSQL JSON binding. Existing history and receipts are preserved. Both the table CHECK and SQL gate use the same reason validator; the migration patches the live gate while preserving its owner, SECURITY DEFINER, search_path and caller ACLs.

## Verification evidence

The local tests use disposable loopback PostgreSQL, never a shared application database. `Review3BuildingTests` covers risk, category concurrency and activation, official parentage, immutable snapshots, tenant/role boundaries, idempotency, and concurrent source confirmation. The worker metadata fixture is actual IfcOpenShell 0.8.5 output from a synthetic source model; it is not human-reviewed real-building evidence. Physical Android and authorized real-model acceptance remain separate.
