CREATE TEMP TABLE confirmedbuildingriskgroup_permissions(original_set boolean,original_inherit boolean,changed boolean,had_create boolean) ON COMMIT DROP;
DO $$ DECLARE os boolean;oi boolean;c boolean;BEGIN
 SELECT set_option,inherit_option INTO os,oi FROM pg_auth_members WHERE roleid='fet3d_ifc_upload_owner'::regrole AND member=current_user::regrole;
 c:=NOT pg_has_role(current_user,'fet3d_ifc_upload_owner','SET') OR NOT pg_has_role(current_user,'fet3d_ifc_upload_owner','USAGE');
 INSERT INTO confirmedbuildingriskgroup_permissions VALUES(os,oi,c,has_schema_privilege('fet3d_ifc_upload_owner','public','CREATE'));
 IF c THEN EXECUTE format('GRANT fet3d_ifc_upload_owner TO %I WITH SET TRUE,INHERIT TRUE',current_user);END IF;
 GRANT CREATE ON SCHEMA public TO fet3d_ifc_upload_owner;
END $$;


ALTER TABLE building_facility_confirmations
 ADD COLUMN risk_group text CHECK (risk_group IN ('Group1','Group2','BelowThreshold')),
 ADD COLUMN risk_rule_version text,
 ADD CONSTRAINT confirmed_group_has_version CHECK (risk_group IS NULL OR risk_rule_version IS NOT NULL);

-- Frozen Review 3 classification. A future change requires a new function and version.
CREATE FUNCTION facility_risk_group_v1(kind text, floors integer, area numeric) RETURNS text
LANGUAGE sql IMMUTABLE SET search_path=pg_catalog AS $$
 SELECT CASE WHEN kind IN ('Apartment','School') THEN
  CASE WHEN floors >= (CASE kind WHEN 'Apartment' THEN 7 ELSE 5 END) OR area>=3000 THEN 'Group1'
       WHEN area IS NULL THEN NULL
       WHEN floors >= (CASE kind WHEN 'Apartment' THEN 5 ELSE 3 END)
         OR area >= (CASE kind WHEN 'Apartment' THEN 1000 ELSE 1500 END) THEN 'Group2'
       ELSE 'BelowThreshold' END
 END
$$;

-- Use exactly one definition of current source for the dossier and the confirmation gate.
CREATE FUNCTION review3_facility_input(b buildings,rev revisions,
 OUT latest_revision uuid, OUT geo revision_artifacts, OUT declaration jsonb, OUT reading jsonb,
 OUT counts jsonb, OUT fingerprint text)
LANGUAGE plpgsql STABLE SET search_path=pg_catalog,public,pg_temp AS $$
DECLARE summary jsonb;
BEGIN
 SELECT id INTO latest_revision FROM revisions WHERE building_id=b.id ORDER BY created_at DESC,id DESC LIMIT 1;
 SELECT a.* INTO geo FROM revision_artifacts a
  JOIN processing_jobs j ON j.id=a.job_id AND j.revision_id=a.revision_id
  JOIN processing_job_attempts pa ON pa.id=a.attempt_id AND pa.processing_job_id=j.id AND j.current_attempt_id=pa.id
  WHERE a.revision_id=rev.id AND a.artifact_type='preview_glb' AND j.kind='Geometry' AND j.status='Succeeded' AND pa.status='Succeeded'
   AND EXISTS(SELECT 1 FROM validation_runs vr WHERE vr.job_id=j.id AND vr.processing_attempt_id=pa.id AND vr.revision_id=a.revision_id AND vr.kind='Geometry' AND vr.outcome='Passed'
    AND NOT EXISTS(SELECT 1 FROM revision_issues i WHERE i.validation_run_id=vr.id AND i.severity IN('Error','Critical')))
  ORDER BY a.created_at DESC,a.id DESC LIMIT 1;
 declaration:=jsonb_build_object('buildingType',b.building_type,'totalFloors',b.total_floors,'floorAreaSquareMeters',b.floor_area_square_meters);
 -- Allowlist numeric inventory fields. Never copy paths, URLs or arbitrary worker error text into a confirmation.
 SELECT issue->'evidence' INTO summary FROM revision_artifacts a CROSS JOIN LATERAL jsonb_array_elements(CASE WHEN jsonb_typeof(a.metadata->'qaIssues')='array' THEN a.metadata->'qaIssues' ELSE '[]'::jsonb END) issue
  WHERE a.revision_id=rev.id AND a.attempt_id=geo.attempt_id AND a.artifact_type='building_metadata' AND issue->>'code'='IFC_INVENTORY_SUMMARY'
   AND issue->'evidence'->>'schemaVersion'='fet3d.ifc-inventory/1' AND issue->'evidence'->>'source'='worker' ORDER BY a.created_at DESC,a.id DESC LIMIT 1;
 SELECT jsonb_object_agg(key,value) INTO counts FROM jsonb_each(CASE WHEN jsonb_typeof(summary->'counts')='object' THEN summary->'counts' ELSE '{}'::jsonb END)
  WHERE key IN('storeys','spaces','doors','stairs','stairFlights','ramps','rampFlights') AND CASE WHEN jsonb_typeof(value)='number' AND value::text ~ '^[0-9]+$' THEN value::text::numeric<=2147483647 ELSE false END;
 IF (SELECT count(*) FROM jsonb_object_keys(COALESCE(counts,'{}')))<>7 THEN counts:=NULL;END IF;
 reading:=CASE WHEN geo.id IS NULL THEN NULL ELSE jsonb_build_object('source','worker','sourceRevisionId',rev.id,'sourceAttemptId',geo.attempt_id,'counts',counts,
  'inventory',CASE WHEN counts IS NULL THEN NULL ELSE jsonb_build_object('schemaVersion','fet3d.ifc-inventory/1','source','worker','counts',counts) END) END;
 fingerprint:=fet3d_jsonb_payload_hash(jsonb_build_object('buildingVersion',(extract(epoch FROM b.updated_at)*1000000)::bigint,'declaration',declaration,'revisionId',rev.id,'latestRevisionId',latest_revision,'attemptId',geo.attempt_id,'artifactId',geo.id,'reading',reading));
END $$;

CREATE FUNCTION dossier_risk_snapshot(b buildings, selected_revision uuid) RETURNS jsonb
LANGUAGE plpgsql STABLE SET search_path=pg_catalog,public,pg_temp AS $$
DECLARE rev revisions; c building_facility_confirmations; context_row record;
BEGIN
 SELECT * INTO rev FROM revisions WHERE building_id=b.id ORDER BY created_at DESC,id DESC LIMIT 1;
 IF rev.id IS NULL OR (selected_revision IS NOT NULL AND selected_revision<>rev.id) THEN RETURN '{}'; END IF;
 SELECT * INTO c FROM building_facility_confirmations WHERE building_id=b.id AND source_revision_id=rev.id
  AND organization_id=b.organization_id ORDER BY confirmed_at DESC,id DESC LIMIT 1;
 IF NOT FOUND THEN RETURN '{}'; END IF;
 SELECT * INTO context_row FROM review3_facility_input(b,rev);
 IF context_row.fingerprint IS DISTINCT FROM c.source_fingerprint THEN RETURN '{}'; END IF;
 RETURN jsonb_build_object('confirmationId',c.id,'riskGroup',c.risk_group,'riskRuleVersion',c.risk_rule_version);
END $$;
ALTER FUNCTION facility_risk_group_v1(text,integer,numeric) OWNER TO fet3d_ifc_upload_owner;
ALTER FUNCTION review3_facility_input(buildings,revisions) OWNER TO fet3d_ifc_upload_owner;
ALTER FUNCTION dossier_risk_snapshot(buildings,uuid) OWNER TO fet3d_ifc_upload_owner;
REVOKE ALL ON FUNCTION facility_risk_group_v1(text,integer,numeric),review3_facility_input(buildings,revisions),dossier_risk_snapshot(buildings,uuid) FROM PUBLIC;
DO $$ DECLARE r text; BEGIN
 FOR r IN SELECT rolname FROM pg_roles WHERE rolname IN ('anon','authenticated','service_role') LOOP
  EXECUTE format('REVOKE ALL ON FUNCTION facility_risk_group_v1(text,integer,numeric),review3_facility_input(buildings,revisions),dossier_risk_snapshot(buildings,uuid) FROM %I',r);
 END LOOP;
END $$;

DO $patch$
DECLARE def text:=replace(pg_get_functiondef('public.building_review3_gate(text,uuid,uuid,uuid,jsonb,text,bigint)'::regprocedure),E'\r\n',E'\n');
 -- Match the normalized pg_get_functiondef text on both Windows and Linux checkouts.
 needle text:=replace($old$ SELECT id INTO latest_revision FROM revisions WHERE building_id=b.id ORDER BY created_at DESC,id DESC LIMIT 1;
 SELECT a.* INTO geo FROM revision_artifacts a
  JOIN processing_jobs j ON j.id=a.job_id AND j.revision_id=a.revision_id
  JOIN processing_job_attempts pa ON pa.id=a.attempt_id AND pa.processing_job_id=j.id AND j.current_attempt_id=pa.id
  WHERE a.revision_id=rev.id AND a.artifact_type='preview_glb' AND j.kind='Geometry' AND j.status='Succeeded' AND pa.status='Succeeded'
   AND EXISTS(SELECT 1 FROM validation_runs vr WHERE vr.job_id=j.id AND vr.processing_attempt_id=pa.id AND vr.revision_id=a.revision_id AND vr.kind='Geometry' AND vr.outcome='Passed'
    AND NOT EXISTS(SELECT 1 FROM revision_issues i WHERE i.validation_run_id=vr.id AND i.severity IN('Error','Critical')))
  ORDER BY a.created_at DESC,a.id DESC LIMIT 1;
 declaration:=jsonb_build_object('buildingType',b.building_type,'totalFloors',b.total_floors,'floorAreaSquareMeters',b.floor_area_square_meters);
 -- Allowlist numeric inventory fields. Never copy paths, URLs or arbitrary worker error text into a confirmation.
 SELECT issue->'evidence' INTO summary FROM revision_artifacts a CROSS JOIN LATERAL jsonb_array_elements(CASE WHEN jsonb_typeof(a.metadata->'qaIssues')='array' THEN a.metadata->'qaIssues' ELSE '[]'::jsonb END) issue
  WHERE a.revision_id=rev.id AND a.attempt_id=geo.attempt_id AND a.artifact_type='building_metadata' AND issue->>'code'='IFC_INVENTORY_SUMMARY'
   AND issue->'evidence'->>'schemaVersion'='fet3d.ifc-inventory/1' AND issue->'evidence'->>'source'='worker' ORDER BY a.created_at DESC,a.id DESC LIMIT 1;
 SELECT jsonb_object_agg(key,value) INTO counts FROM jsonb_each(CASE WHEN jsonb_typeof(summary->'counts')='object' THEN summary->'counts' ELSE '{}'::jsonb END)
  WHERE key IN('storeys','spaces','doors','stairs','stairFlights','ramps','rampFlights') AND CASE WHEN jsonb_typeof(value)='number' AND value::text ~ '^[0-9]+$' THEN value::text::numeric<=2147483647 ELSE false END;
 IF (SELECT count(*) FROM jsonb_object_keys(COALESCE(counts,'{}')))<>7 THEN counts:=NULL;END IF;
 reading:=CASE WHEN geo.id IS NULL THEN NULL ELSE jsonb_build_object('source','worker','sourceRevisionId',rev.id,'sourceAttemptId',geo.attempt_id,'counts',counts,
  'inventory',CASE WHEN counts IS NULL THEN NULL ELSE jsonb_build_object('schemaVersion','fet3d.ifc-inventory/1','source','worker','counts',counts) END) END;
 fingerprint:=fet3d_jsonb_payload_hash(jsonb_build_object('buildingVersion',(extract(epoch FROM b.updated_at)*1000000)::bigint,'declaration',declaration,'revisionId',rev.id,'latestRevisionId',latest_revision,'attemptId',geo.attempt_id,'artifactId',geo.id,'reading',reading));$old$,E'\r\n',E'\n');
BEGIN
 -- EF indents every continuation line by four spaces in idempotent scripts.
 -- The existing gate and this migration may have used different EF modes.
 IF strpos(def,needle)=0 THEN
  IF strpos(needle,E'\n SELECT a.* INTO geo')>0 THEN
   needle:=replace(needle,E'\n',E'\n    ');
  ELSE
   needle:=replace(needle,E'\n    ',E'\n');
  END IF;
 END IF;
 IF length(def)-length(replace(def,needle,'')) <> length(needle) THEN
   RAISE EXCEPTION 'Unexpected definition of building_review3_gate(text,uuid,uuid,uuid,jsonb,text,bigint)';
 END IF;
 EXECUTE replace(def,needle,$new$ DECLARE context_row record;
 BEGIN
  SELECT * INTO context_row FROM review3_facility_input(b,rev);
  latest_revision:=context_row.latest_revision;
  geo:=context_row.geo;
  declaration:=context_row.declaration;
  reading:=context_row.reading;
  counts:=context_row.counts;
  fingerprint:=context_row.fingerprint;
 END;$new$);
END $patch$;
DO $patch$
DECLARE def text:=replace(pg_get_functiondef('public.building_review3_gate(text,uuid,uuid,uuid,jsonb,text,bigint)'::regprocedure),E'\r\n',E'\n');
 needle text:=$old$source_fingerprint,declaration,ifc_reading)$old$;
BEGIN
 IF length(def)-length(replace(def,needle,'')) <> length(needle) THEN
   RAISE EXCEPTION 'Unexpected definition of building_review3_gate(text,uuid,uuid,uuid,jsonb,text,bigint)';
 END IF;
 EXECUTE replace(def,needle,$new$source_fingerprint,declaration,ifc_reading,risk_group,risk_rule_version)$new$);
END $patch$;
DO $patch$
DECLARE def text:=replace(pg_get_functiondef('public.building_review3_gate(text,uuid,uuid,uuid,jsonb,text,bigint)'::regprocedure),E'\r\n',E'\n');
 needle text:=$old$fingerprint,declaration,reading);$old$;
BEGIN
 IF length(def)-length(replace(def,needle,'')) <> length(needle) THEN
   RAISE EXCEPTION 'Unexpected definition of building_review3_gate(text,uuid,uuid,uuid,jsonb,text,bigint)';
 END IF;
 EXECUTE replace(def,needle,$new$fingerprint,declaration,reading,
    facility_risk_group_v1(b.building_type::text,b.total_floors,b.floor_area_square_meters),'ND105-2025-PLII-v1');$new$);
END $patch$;
DO $patch$
DECLARE def text:=replace(pg_get_functiondef('public.building_review3_gate(text,uuid,uuid,uuid,jsonb,text,bigint)'::regprocedure),E'\r\n',E'\n');
 needle text:=$old$'declaration',c.declaration$old$;
BEGIN
 IF length(def)-length(replace(def,needle,'')) <> length(needle) THEN
   RAISE EXCEPTION 'Unexpected definition of building_review3_gate(text,uuid,uuid,uuid,jsonb,text,bigint)';
 END IF;
 EXECUTE replace(def,needle,$new$'riskGroup',c.risk_group,'riskRuleVersion',c.risk_rule_version,'declaration',c.declaration$new$);
END $patch$;
DO $patch$
DECLARE def text:=replace(pg_get_functiondef('public.plan_dossier_gate(text,uuid,uuid,uuid,jsonb,text,bigint)'::regprocedure),E'\r\n',E'\n');
 needle text:=$old$'hazard',jsonb_build_object('buildingType',b.building_type,'totalFloors',b.total_floors,'floorAreaSquareMeters',b.floor_area_square_meters),$old$;
BEGIN
 IF length(def)-length(replace(def,needle,'')) <> length(needle) THEN
   RAISE EXCEPTION 'Unexpected definition of plan_dossier_gate(text,uuid,uuid,uuid,jsonb,text,bigint)';
 END IF;
 EXECUTE replace(def,needle,$new$'hazard',jsonb_build_object('buildingType',b.building_type,'totalFloors',b.total_floors,'floorAreaSquareMeters',b.floor_area_square_meters)
    || dossier_risk_snapshot(b,f.revision_id),$new$);
END $patch$;

DO $$ DECLARE s record; BEGIN
 SELECT * INTO s FROM confirmedbuildingriskgroup_permissions;
 IF NOT s.had_create THEN REVOKE CREATE ON SCHEMA public FROM fet3d_ifc_upload_owner;END IF;
 IF s.changed THEN IF s.original_set IS NULL THEN EXECUTE format('REVOKE fet3d_ifc_upload_owner FROM %I',current_user);
 ELSE EXECUTE format('GRANT fet3d_ifc_upload_owner TO %I WITH SET %s,INHERIT %s',current_user,CASE WHEN s.original_set THEN 'TRUE' ELSE 'FALSE' END,CASE WHEN s.original_inherit THEN 'TRUE' ELSE 'FALSE' END);END IF;END IF;
END $$;
