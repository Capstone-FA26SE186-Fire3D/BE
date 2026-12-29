-- BE #268, PostgreSQL after #267. Run on a reviewed copy with read access
-- to the complete catalog (including inactive items). No application payloads exported.
BEGIN TRANSACTION ISOLATION LEVEL REPEATABLE READ READ ONLY;
SET LOCAL row_security = off;
SET LOCAL statement_timeout = '30s';
SET LOCAL search_path = pg_catalog, public;

-- 1. Identify this database snapshot and detect an incomplete baseline.
SELECT current_database() AS db, current_user AS reader,
       EXISTS (SELECT FROM public."__EFMigrationsHistory"
               WHERE "MigrationId" = '20261228130000_ReviewedBuildingCategories') AS reviewed_schema,
       (SELECT count(*) FROM public.building_categories) AS category_rows;

-- 2. Full inventory, including disabled items. Only the approved manifest may assign codes.
WITH inventory AS (
 SELECT i.id, i.code, i.is_active, i.revision, v.id AS version_id, v.version_number,
        v.payload_hash, v.payload #>> '{state,workingHours}' AS hours
 FROM public.organization_library_items i
 LEFT JOIN LATERAL (
   SELECT id, version_number, payload_hash, payload
   FROM public.organization_library_versions
   WHERE item_id=i.id AND status='Published'
   ORDER BY version_number DESC LIMIT 1
 ) v ON true WHERE i.kind='ScenarioTemplate'
)
SELECT *, count(*) OVER (PARTITION BY is_active) AS items_in_state
FROM inventory ORDER BY is_active DESC,code,id;

-- 3. Every historical link with the pinned and current published versions side by side.
WITH pins AS (
 SELECT l.category_code,c.is_active AS category_active,l.hours AS slot,
        i.id AS item_id,i.code,i.kind,i.is_active AS item_active,
        v.id AS pinned_id,v.status AS pinned_status,
        v.payload #>> '{state,workingHours}' AS pinned_hours,
        topv.id AS latest_id,topv.payload #>> '{state,workingHours}' AS latest_hours
 FROM public.building_category_template_links l
 JOIN public.building_categories c ON c.code=l.category_code
 JOIN public.organization_library_versions v ON v.id=l.version_id
 JOIN public.organization_library_items i ON i.id=v.item_id
 LEFT JOIN LATERAL (
    SELECT id,payload FROM public.organization_library_versions
    WHERE item_id=i.id AND status='Published'
    ORDER BY version_number DESC LIMIT 1
 ) topv ON true
), usage_counts AS (
 SELECT item_id,count(DISTINCT category_code) AS categories,count(DISTINCT slot) AS slots
 FROM pins GROUP BY item_id
)
SELECT p.*,u.categories,u.slots,
       CASE WHEN u.categories>1 OR u.slots>1 THEN 'ambiguous'
            WHEN kind<>'ScenarioTemplate' OR NOT item_active OR pinned_status<>'Published'
              OR pinned_hours IS DISTINCT FROM slot OR latest_hours IS DISTINCT FROM slot
              THEN 'ineligible_or_changed'
            WHEN latest_id IS DISTINCT FROM pinned_id THEN 'verify_newer_version'
            ELSE 'verify_identity' END AS review
FROM pins p JOIN usage_counts u USING(item_id) ORDER BY category_code,slot;

-- 4. Baseline for proving that historical versions have not changed.
SELECT i.kind,i.is_active,v.status,count(*) AS version_count
FROM public.organization_library_versions v JOIN public.organization_library_items i ON i.id=v.item_id
GROUP BY i.kind,i.is_active,v.status ORDER BY 1,2,3;
ROLLBACK;
