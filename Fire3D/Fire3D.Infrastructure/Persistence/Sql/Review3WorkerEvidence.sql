-- Preserve the live worker and dossier definitions, changing only reviewed projections.
-- Each needle must occur exactly once; drift stops the migration for review instead of replacing an unknown function.
CREATE TEMP TABLE review3_projection_permissions(original_set boolean,original_inherit boolean,changed boolean,had_create boolean) ON COMMIT DROP;
DO $$ DECLARE os boolean;oi boolean;c boolean;BEGIN
 SELECT set_option,inherit_option INTO os,oi FROM pg_auth_members WHERE roleid='fet3d_ifc_upload_owner'::regrole AND member=current_user::regrole;
 c:=NOT pg_has_role(current_user,'fet3d_ifc_upload_owner','SET') OR NOT pg_has_role(current_user,'fet3d_ifc_upload_owner','USAGE');
 INSERT INTO review3_projection_permissions VALUES(os,oi,c,has_schema_privilege('fet3d_ifc_upload_owner','public','CREATE'));
 IF c THEN EXECUTE format('GRANT fet3d_ifc_upload_owner TO %I WITH SET TRUE,INHERIT TRUE',current_user);END IF;
 GRANT CREATE ON SCHEMA public TO fet3d_ifc_upload_owner;
END $$;

CREATE FUNCTION review3_safe_issue_evidence(p_value jsonb,p_depth integer DEFAULT 0) RETURNS jsonb
LANGUAGE plpgsql IMMUTABLE SET search_path=pg_catalog,public AS $$
DECLARE result jsonb:='{}';k text;v jsonb;clean jsonb;
BEGIN
 IF jsonb_typeof(p_value) IS DISTINCT FROM 'object' OR p_depth>5 THEN RETURN result;END IF;
 FOR k,v IN SELECT key,value FROM jsonb_each(p_value) LOOP
  clean:=NULL;
  IF k IN('counts','stairGrouping','lists','mapping','spaces','portals') AND jsonb_typeof(v)='object' THEN
   clean:=review3_safe_issue_evidence(v,p_depth+1);
  ELSIF k='groups' AND jsonb_typeof(v)='array' THEN
   SELECT COALESCE(jsonb_agg(review3_safe_issue_evidence(value,p_depth+1) ORDER BY ord),'[]') INTO clean FROM jsonb_array_elements(v) WITH ORDINALITY e(value,ord) WHERE ord<=100 AND jsonb_typeof(value)='object';
  ELSIF k IN('ifcGlobalIds','flightGlobalIds','ungroupedFlightGlobalIds') AND jsonb_typeof(v)='array' THEN
   SELECT COALESCE(jsonb_agg(value ORDER BY ord),'[]') INTO clean FROM jsonb_array_elements(v) WITH ORDINALITY e(value,ord)
    WHERE ord<=20000 AND jsonb_typeof(value)='string' AND value#>>'{}' ~ '^[0-9A-Za-z_$]{22}$';
  ELSIF k='ifcGlobalId' AND jsonb_typeof(v)='string' AND v#>>'{}' ~ '^[0-9A-Za-z_$]{22}$' THEN clean:=v;
  ELSIF k IN('complete','groupsComplete','flightsComplete','ungroupedFlightsComplete') AND jsonb_typeof(v)='boolean' THEN clean:=v;
  ELSIF k IN('missingGeometryCount','missingSemanticCount') AND v='null'::jsonb THEN clean:=v;
  ELSIF k IN('storeys','spaces','doors','stairs','stairFlights','ramps','rampFlights','sourceCount','emittedCount','limit','missingGeometryCount','missingSemanticCount','ungroupedFlightCount','groupCount','flightCount') THEN
   IF jsonb_typeof(v)='number' AND v::text ~ '^[0-9]+$' THEN IF v::text::numeric<=2147483647 THEN clean:=v;END IF;END IF;
  ELSIF k='source' AND v='"worker"'::jsonb THEN clean:=v;
  ELSIF k='schemaVersion' AND v='"fet3d.ifc-inventory/1"'::jsonb THEN clean:=v;
  ELSIF k='method' AND v='"explicit-IfcRelAggregates"'::jsonb THEN clean:=v;
  ELSIF k='step' AND jsonb_typeof(v)='string' AND v#>>'{}' ~ '^[A-Za-z][A-Za-z0-9_-]{0,63}$' THEN clean:=v;
  END IF;
  IF clean IS NOT NULL THEN result:=result||jsonb_build_object(k,clean);END IF;
 END LOOP;
 RETURN result;
END $$;

DO $patch$
DECLARE definition text;needle text:=$old$COALESCE(issue->'details','{}'::jsonb)||CASE WHEN jsonb_typeof(issue->'ifcGlobalIds')='array' THEN jsonb_build_object('ifcGlobalIds',issue->'ifcGlobalIds') ELSE '{}'::jsonb END$old$;
 replacement text:=$new$review3_safe_issue_evidence(
     CASE WHEN jsonb_typeof(issue->'details')='object' THEN issue->'details' ELSE '{}'::jsonb END
     ||CASE WHEN jsonb_typeof(issue->'evidence')='object' THEN issue->'evidence' ELSE '{}'::jsonb END
     ||CASE WHEN jsonb_typeof(issue->'ifcGlobalIds')='array' THEN jsonb_build_object('ifcGlobalIds',issue->'ifcGlobalIds') ELSE '{}'::jsonb END)$new$;
BEGIN
 definition:=replace(pg_get_functiondef('public.processing_worker_gate_before_streams(text,uuid,jsonb)'::regprocedure),E'\r\n',E'\n');
 IF (length(definition)-length(replace(definition,needle,'')))<>length(needle) THEN RAISE EXCEPTION 'Review 3 worker evidence projection requires review of the live function';END IF;
 EXECUTE replace(definition,needle,replacement);
END $patch$;

DO $patch$
DECLARE definition text;needle text:=$old$'address',NULLIF(concat_ws(', ',NULLIF(btrim(loc.address),''),NULLIF(btrim(loc.district),''),NULLIF(btrim(loc.city),'')),''),$old$;
 replacement text:=$new$'address',CASE WHEN loc.province_code IS NOT NULL THEN
    NULLIF(concat_ws(', ',NULLIF(btrim(loc.address),''),
     (SELECT name FROM address_wards WHERE code=loc.ward_code AND province_code=loc.province_code),
     (SELECT name FROM address_provinces WHERE code=loc.province_code)),'')
    ELSE NULLIF(concat_ws(', ',NULLIF(btrim(loc.address),''),NULLIF(btrim(loc.district),''),NULLIF(btrim(loc.city),'')),'') END,$new$;
BEGIN
 definition:=replace(pg_get_functiondef('public.plan_dossier_gate(text,uuid,uuid,uuid,jsonb,text,bigint)'::regprocedure),E'\r\n',E'\n');
 IF (length(definition)-length(replace(definition,needle,'')))<>length(needle) THEN RAISE EXCEPTION 'Review 3 dossier address projection requires review of the live function';END IF;
 EXECUTE replace(definition,needle,replacement);
END $patch$;

DO $grants$ DECLARE s record;r text;BEGIN
 ALTER FUNCTION review3_safe_issue_evidence(jsonb,integer) OWNER TO fet3d_ifc_upload_owner;
 REVOKE ALL ON FUNCTION review3_safe_issue_evidence(jsonb,integer) FROM PUBLIC;
 FOREACH r IN ARRAY ARRAY['anon','authenticated'] LOOP IF EXISTS(SELECT 1 FROM pg_roles WHERE rolname=r) THEN EXECUTE format('REVOKE ALL ON FUNCTION review3_safe_issue_evidence(jsonb,integer) FROM %I',r);END IF;END LOOP;
 -- CREATE OR REPLACE from pg_get_functiondef preserves existing SECURITY DEFINER, owner, search_path and caller ACLs.
 SELECT * INTO s FROM review3_projection_permissions;
 IF NOT s.had_create THEN REVOKE CREATE ON SCHEMA public FROM fet3d_ifc_upload_owner;END IF;
 IF s.changed THEN IF s.original_set IS NULL THEN EXECUTE format('REVOKE fet3d_ifc_upload_owner FROM %I',current_user);
 ELSE EXECUTE format('GRANT fet3d_ifc_upload_owner TO %I WITH SET %s,INHERIT %s',current_user,CASE WHEN s.original_set THEN 'TRUE' ELSE 'FALSE' END,CASE WHEN s.original_inherit THEN 'TRUE' ELSE 'FALSE' END);END IF;END IF;
END $grants$;
