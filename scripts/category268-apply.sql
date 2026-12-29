-- Run only through category268-cutover.psql, with the reviewed inventory
-- in pg_temp.review268. An exception aborts the operator transaction.
SET LOCAL search_path=pg_catalog,public,pg_temp;
SET LOCAL row_security=off;
SET LOCAL lock_timeout='10s';
SET LOCAL statement_timeout='60s';
SELECT pg_advisory_xact_lock(hashtextextended('fire3d:building-categories',0));

-- The migration login can read the underlying tables, but cannot execute
-- the owner's private bc268_* helpers. Keep these views transaction-local.
CREATE TEMP VIEW inventory268 AS
 SELECT i.id,i.code,i.is_active,i.revision,i.building_category_code,v.id AS vid,
        v.version_number,v.payload_hash,v.payload#>>'{state,workingHours}' AS hours
 FROM public.organization_library_items i
 LEFT JOIN LATERAL (
   SELECT id,version_number,payload_hash,payload FROM public.organization_library_versions
   WHERE item_id=i.id AND status='Published' ORDER BY version_number DESC LIMIT 1
 ) v ON true WHERE i.kind='ScenarioTemplate';

CREATE TEMP VIEW counts268 AS
 SELECT c.code AS category_code,
        count(*) FILTER (WHERE i.hours='InHours') AS in_hours,
        count(*) FILTER (WHERE i.hours='OffHours') AS off_hours
 FROM public.building_categories c LEFT JOIN pg_temp.inventory268 i
 ON i.building_category_code=c.code AND i.is_active GROUP BY c.code;

DO $cutover$
DECLARE rec record;
BEGIN
 IF (SELECT automatic FROM public.category_template_mode WHERE singleton FOR UPDATE) IS TRUE THEN
   RAISE NOTICE 'Automatic linking already enabled. No data changed.';
   RETURN;
 END IF;
 IF NOT EXISTS (SELECT FROM public.category_template_mode WHERE singleton) THEN
   RAISE EXCEPTION 'Missing mode configuration';
 END IF;

 -- Lock the rows in the same order across operator sessions. New items,
 -- category changes, activation, legacy links, publication and hiding use
 -- the catalog lock. Draft content cannot affect the winning version.
 PERFORM id FROM public.organization_library_items WHERE kind='ScenarioTemplate' ORDER BY id FOR UPDATE;
 IF EXISTS (
   SELECT FROM pg_temp.inventory268 i FULL JOIN pg_temp.review268 r ON i.id=r.item_id
   WHERE i.id IS NULL OR r.item_id IS NULL OR
    (i.code,i.is_active,i.revision,i.vid,i.version_number,i.payload_hash,i.hours,i.building_category_code)
    IS DISTINCT FROM
    (r.code,r.active,r.revision,r.version_id,r.version_number,r.payload_hash,r.hours,r.previous_category)
 ) THEN RAISE EXCEPTION 'Template inventory changed. Inspect IDs, codes, revisions and published versions.'; END IF;

 IF EXISTS (SELECT FROM pg_temp.review268 r WHERE
     (r.previous_category IS NOT NULL AND r.previous_category IS DISTINCT FROM r.category_code)
     OR (r.category_code IS NOT NULL AND NOT EXISTS(SELECT FROM public.building_categories c WHERE c.code=r.category_code))
     OR (r.category_code IS DISTINCT FROM r.previous_category AND
        (NOT r.active OR r.version_id IS NULL OR r.hours IS NULL OR r.hours NOT IN ('InHours','OffHours'))))
 THEN RAISE EXCEPTION 'Missing category, invalid publication, inactive item or attempted reassignment'; END IF;

 -- Fresh installs with no templates have no legacy data to match.
 IF EXISTS(SELECT FROM pg_temp.review268) THEN
   IF EXISTS (
     WITH required AS (
       SELECT * FROM (VALUES ('CC-01','Apartment'),('CC-02','Apartment'),
          ('TH-01','School'),('TH-02','School')) AS families(family,category_code)
          CROSS JOIN (VALUES('InHours'),('OffHours')) AS slots(hours)
     )
     SELECT FROM required e FULL JOIN (
        SELECT family,category_code,hours,count(*) AS n,bool_and(active) AS active
        FROM pg_temp.review268 WHERE family IS NOT NULL GROUP BY family,category_code,hours
     ) m USING (family,category_code,hours)
     WHERE e.family IS NULL OR m.family IS NULL OR n<>1 OR NOT m.active
   ) THEN RAISE EXCEPTION 'Expected exactly eight reviewed, active baseline templates'; END IF;
 END IF;

 -- Matching counts alone cannot detect two assignments swapped within a slot.
 -- Compare every baseline entry and every new assignment with a separately
 -- verified reference. Existing non-baseline assignments stay untouched.
 IF EXISTS (
    SELECT FROM pg_temp.approved268 a FULL JOIN (
      SELECT * FROM pg_temp.review268
      WHERE family IS NOT NULL OR category_code IS DISTINCT FROM previous_category
    ) r USING (item_id)
    WHERE a.item_id IS NULL OR r.item_id IS NULL OR
      (a.code,a.version_id,a.payload_hash,a.hours,a.category_code,a.family)
      IS DISTINCT FROM
      (r.code,r.version_id,r.payload_hash,r.hours,r.category_code,r.family)
 ) THEN RAISE EXCEPTION 'Template approval mismatch. Check the independent reference before proceeding.'; END IF;

 -- A single item can appear in both slots through two different versions.
 -- Never split, clone, or silently reclassify a shared template.
 IF EXISTS (
    SELECT FROM public.building_category_template_links l
    JOIN public.organization_library_versions v ON v.id=l.version_id
    JOIN public.building_categories c ON c.code=l.category_code
    LEFT JOIN pg_temp.review268 r ON r.item_id=v.item_id
    GROUP BY v.item_id
    HAVING (count(*)>1 AND (bool_or(c.is_active) OR bool_or(r.category_code IS NOT NULL)))
       OR bool_or(c.is_active AND (r.category_code IS DISTINCT FROM l.category_code
         OR r.hours IS DISTINCT FROM l.hours OR r.active IS NOT TRUE OR v.status<>'Published'
         OR v.payload#>>'{state,workingHours}' IS DISTINCT FROM l.hours))
       OR bool_or(r.category_code IS NOT NULL AND r.category_code<>l.category_code)
 ) THEN RAISE EXCEPTION 'Unresolved shared or mismatched legacy links. Review in manual mode.'; END IF;

 FOR rec IN
   UPDATE public.organization_library_items i
   SET building_category_code=r.category_code,revision=i.revision+1,updated_at=clock_timestamp()
   FROM pg_temp.review268 r WHERE r.item_id=i.id AND i.building_category_code IS NULL AND r.category_code IS NOT NULL
   RETURNING i.id,i.revision,i.kind
 LOOP
   -- The outbox writer runs as its own non-bypass owner. Let its INSERT
   -- policy apply, then resume detecting incomplete operator visibility.
   PERFORM set_config('row_security','on',true);
   PERFORM public.content_invalidate('library',rec.id,rec.revision,jsonb_build_object('kind',rec.kind));
   PERFORM set_config('row_security','off',true);
 END LOOP;
 -- Verify the exact eight baseline members and any approved additions.
 -- Other eligible items can raise the total above two in either slot.
 IF EXISTS (
   SELECT FROM pg_temp.approved268 a
   LEFT JOIN pg_temp.inventory268 i ON i.id=a.item_id
   WHERE i.is_active IS NOT TRUE OR i.building_category_code IS DISTINCT FROM a.category_code
      OR (i.vid,i.hours,i.payload_hash) IS DISTINCT FROM (a.version_id,a.hours,a.payload_hash)
 ) THEN RAISE EXCEPTION 'Approved template missing after assignment'; END IF;
 -- Mirror bc265_current and bc268_blockers without granting the operator
 -- access to private functions. Eligibility is independent of the total.
 IF EXISTS (
   SELECT FROM public.building_categories c JOIN pg_temp.counts268 t ON t.category_code=c.code
   WHERE c.is_active AND (
     NOT EXISTS (SELECT FROM public.building_category_versions v
                 WHERE v.category_code=c.code AND v.status='Approved'
                   AND v.effective_date <= (statement_timestamp() AT TIME ZONE 'Asia/Ho_Chi_Minh')::date)
     OR (c.code NOT IN ('School','Apartment') AND (t.in_hours=0 OR t.off_hours=0))
   ))
 THEN RAISE EXCEPTION 'Active category not ready'; END IF;
 UPDATE public.building_categories SET version=version+1;
 UPDATE public.category_template_mode SET automatic=true WHERE singleton;
END $cutover$;
SELECT category_code,jsonb_build_object('inHours',in_hours,'offHours',off_hours) AS counts
FROM pg_temp.counts268 ORDER BY category_code;
DROP VIEW pg_temp.counts268, pg_temp.inventory268;
