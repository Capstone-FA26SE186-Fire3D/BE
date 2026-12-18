-- Review 3: preserve declarations, expose official administrative codes, and append revision-bound human confirmations.
CREATE TEMP TABLE review3_permissions(original_set boolean,original_inherit boolean,changed boolean,had_create boolean) ON COMMIT DROP;
DO $$ DECLARE os boolean;oi boolean;c boolean;BEGIN
 SELECT set_option,inherit_option INTO os,oi FROM pg_auth_members WHERE roleid='fet3d_ifc_upload_owner'::regrole AND member=current_user::regrole;
 c:=NOT pg_has_role(current_user,'fet3d_ifc_upload_owner','SET') OR NOT pg_has_role(current_user,'fet3d_ifc_upload_owner','USAGE');
 INSERT INTO review3_permissions VALUES(os,oi,c,has_schema_privilege('fet3d_ifc_upload_owner','public','CREATE'));
 IF c THEN EXECUTE format('GRANT fet3d_ifc_upload_owner TO %I WITH SET TRUE,INHERIT TRUE',current_user);END IF;
 GRANT CREATE ON SCHEMA public TO fet3d_ifc_upload_owner;
END $$;

CREATE TABLE building_categories(
 code text PRIMARY KEY CHECK(code ~ '^[A-Za-z][A-Za-z0-9]{0,63}$'),
 label text NOT NULL CHECK(length(btrim(label)) BETWEEN 1 AND 200 AND label !~ '[[:cntrl:]]'),
 is_active boolean NOT NULL,
 rule_key text NOT NULL CHECK(rule_key IN('Apartment','School')),
 version bigint NOT NULL DEFAULT 1 CHECK(version>0),
 CHECK(NOT is_active OR code IN('Apartment','School'))
);
INSERT INTO building_categories(code,label,is_active,rule_key) VALUES('Apartment','Chung cư',true,'Apartment'),('School','Trường học',true,'School');

CREATE TABLE address_provinces(code text PRIMARY KEY,name text NOT NULL);
CREATE TABLE address_wards(code text PRIMARY KEY,name text NOT NULL,province_code text NOT NULL REFERENCES address_provinces(code),UNIQUE(code,province_code));
CREATE INDEX address_wards_province ON address_wards(province_code,code);
CREATE TABLE address_catalog_source(id boolean PRIMARY KEY DEFAULT true CHECK(id),source text NOT NULL,version text NOT NULL,as_of date NOT NULL);
ALTER TABLE building_locations ADD COLUMN province_code text REFERENCES address_provinces(code),ADD COLUMN ward_code text;
ALTER TABLE building_locations ADD CONSTRAINT building_locations_ward_parent CHECK(ward_code IS NULL OR province_code IS NOT NULL),
 ADD CONSTRAINT building_locations_official_ward FOREIGN KEY(ward_code,province_code) REFERENCES address_wards(code,province_code);

CREATE TABLE building_facility_confirmations(
 id uuid PRIMARY KEY,
 building_id uuid NOT NULL REFERENCES buildings(id),
 organization_id uuid NOT NULL REFERENCES organizations(id),
 source_revision_id uuid NOT NULL REFERENCES revisions(id),
 source_attempt_id uuid NOT NULL REFERENCES processing_job_attempts(id),
 actor_id uuid NOT NULL REFERENCES users(id),
 confirmed_at timestamptz NOT NULL,
 reason text NOT NULL CHECK(length(btrim(reason)) BETWEEN 1 AND 2000 AND reason !~ '[[:cntrl:]]'),
 source_fingerprint text NOT NULL,
 declaration jsonb NOT NULL CHECK(jsonb_typeof(declaration)='object'),
 ifc_reading jsonb NOT NULL CHECK(jsonb_typeof(ifc_reading)='object')
);
CREATE INDEX building_facility_confirmations_history ON building_facility_confirmations(building_id,source_revision_id,confirmed_at DESC,id);
CREATE TABLE building_facility_confirmation_receipts(
 actor_id uuid NOT NULL REFERENCES users(id),
 idempotency_key text NOT NULL,
 building_id uuid NOT NULL REFERENCES buildings(id),
 input_hash text NOT NULL,
 result jsonb NOT NULL,
 PRIMARY KEY(actor_id,idempotency_key)
);

CREATE FUNCTION review3_immutable_confirmation() RETURNS trigger LANGUAGE plpgsql SET search_path=pg_catalog,public AS $$
BEGIN RAISE EXCEPTION 'Facility confirmation history is immutable' USING ERRCODE='55000';END $$;
CREATE TRIGGER immutable_facility_confirmation BEFORE UPDATE OR DELETE ON building_facility_confirmations FOR EACH ROW EXECUTE FUNCTION review3_immutable_confirmation();
CREATE TRIGGER immutable_facility_confirmation_receipt BEFORE UPDATE OR DELETE ON building_facility_confirmation_receipts FOR EACH ROW EXECUTE FUNCTION review3_immutable_confirmation();

CREATE FUNCTION review3_guard_category() RETURNS trigger LANGUAGE plpgsql SET search_path=pg_catalog,public AS $$
BEGIN
 IF NEW.code<>OLD.code OR NEW.rule_key<>OLD.rule_key THEN RAISE EXCEPTION 'Category code and rule key are immutable' USING ERRCODE='55000';END IF;
 RETURN NEW;
END $$;
CREATE TRIGGER immutable_category_rule BEFORE UPDATE ON building_categories FOR EACH ROW EXECUTE FUNCTION review3_guard_category();

CREATE FUNCTION building_review3_gate(p_action text,p_actor uuid,p_family uuid,p_resource uuid,p_input jsonb,p_key text,p_expected bigint)
RETURNS jsonb LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog,public,pg_temp AS $$
DECLARE actor users;b buildings;rev revisions;geo revision_artifacts;cat building_categories;receipt building_facility_confirmation_receipts;
 latest_revision uuid;latest_confirmation uuid;confirmed uuid;fingerprint text;tag bigint;declaration jsonb;reading jsonb;summary jsonb;
 counts jsonb;result jsonb;history jsonb;current_confirmation jsonb;stamp timestamptz;h text;source address_catalog_source;
BEGIN
 PERFORM pg_advisory_xact_lock_shared(hashtextextended('fire3d:identity-management',0));
 PERFORM pg_advisory_xact_lock(hashtextextended('fire3d:auth:'||p_actor,0));
 SELECT * INTO actor FROM users WHERE id=p_actor AND is_active AND deleted_at IS NULL;
 IF actor.id IS NULL OR NOT fet3d_live_family(p_actor,p_family) THEN RETURN jsonb_build_object('code','UNAUTHORIZED','status',401);END IF;
 IF actor.role NOT IN('PlatformAdmin','OrganizationUser') THEN RETURN jsonb_build_object('code','FORBIDDEN','status',403);END IF;
 IF actor.role='OrganizationUser' AND NOT EXISTS(SELECT 1 FROM organizations WHERE id=actor.organization_id AND is_active AND deleted_at IS NULL) THEN RETURN jsonb_build_object('code','FORBIDDEN','status',403);END IF;
 IF p_action IN('AdminCategories','PutCategory') AND actor.role<>'PlatformAdmin' THEN RETURN jsonb_build_object('code','FORBIDDEN','status',403);END IF;

 IF p_action='PutCategory' THEN
  PERFORM pg_advisory_xact_lock(hashtextextended('fire3d:building-categories',0));
  IF p_input->>'code' IS NULL OR p_input->>'code' !~ '^[A-Za-z][A-Za-z0-9]{0,63}$' OR coalesce(length(btrim(p_input->>'label')),0) NOT BETWEEN 1 AND 200
   OR p_input->>'label' ~ '[[:cntrl:]]' OR p_input->>'ruleKey' IS NULL OR p_input->>'ruleKey' NOT IN('Apartment','School') OR jsonb_typeof(p_input->'isActive') IS DISTINCT FROM 'boolean'
   THEN RETURN jsonb_build_object('code','VALIDATION_ERROR','status',422);END IF;
  SELECT * INTO cat FROM building_categories WHERE code=p_input->>'code' FOR UPDATE;
  IF p_expected IS NULL THEN RETURN jsonb_build_object('code','PRECONDITION_REQUIRED','status',428);END IF;
  IF p_expected<>COALESCE(cat.version,0) THEN RETURN jsonb_build_object('code','PRECONDITION_FAILED','status',412);END IF;
  IF (cat.code IS NOT NULL AND cat.rule_key<>p_input->>'ruleKey') OR (p_input->>'code' NOT IN('Apartment','School') AND (p_input->>'isActive')::boolean)
   THEN RETURN jsonb_build_object('code','BUILDING_CATEGORY_RULE_IMMUTABLE','status',422);END IF;
  INSERT INTO building_categories(code,label,is_active,rule_key) VALUES(p_input->>'code',btrim(p_input->>'label'),(p_input->>'isActive')::boolean,p_input->>'ruleKey')
   ON CONFLICT(code) DO UPDATE SET label=EXCLUDED.label,is_active=EXCLUDED.is_active,version=building_categories.version+1 RETURNING * INTO cat;
  INSERT INTO audit_logs(id,user_id,actor_type,action,target_entity,target_id,correlation_id,new_values,created_at)
   VALUES(gen_random_uuid(),p_actor,'User','Update','BuildingCategory',gen_random_uuid(),gen_random_uuid(),jsonb_build_object('code',cat.code,'label',cat.label,'isActive',cat.is_active,'ruleKey',cat.rule_key,'version',cat.version),clock_timestamp());
  RETURN jsonb_build_object('code','OK','result',jsonb_build_object('code',cat.code,'label',cat.label,'isActive',cat.is_active,'ruleKey',cat.rule_key,'version',cat.version,'etag','"'||cat.version||'"'));
 ELSIF p_action IN('Categories','AdminCategories') THEN
  RETURN jsonb_build_object('code','OK','result',jsonb_build_object('items',(SELECT jsonb_agg(jsonb_build_object('code',code,'label',label,'isActive',is_active,'ruleKey',rule_key,'version',version,'etag','"'||version||'"') ORDER BY code) FROM building_categories),'allowedRuleKeys',jsonb_build_array('Apartment','School')));
 ELSIF p_action IN('Provinces','Wards') THEN
  SELECT * INTO source FROM address_catalog_source;
  IF p_action='Wards' AND NOT EXISTS(SELECT 1 FROM address_provinces WHERE code=p_input->>'provinceCode') THEN RETURN jsonb_build_object('code','VALIDATION_ERROR','status',400);END IF;
  result:=CASE p_action WHEN 'Provinces' THEN (SELECT jsonb_agg(jsonb_build_object('code',code,'name',name) ORDER BY code) FROM address_provinces)
   ELSE (SELECT jsonb_agg(jsonb_build_object('code',code,'name',name,'provinceCode',province_code) ORDER BY code) FROM address_wards WHERE province_code=p_input->>'provinceCode') END;
  RETURN jsonb_build_object('code','OK','result',jsonb_build_object('items',COALESCE(result,'[]'),'source',source.source,'version',source.version));
 END IF;
 IF p_action NOT IN('GetConfirmation','Confirm') THEN RETURN jsonb_build_object('code','ACTION_INVALID','status',400);END IF;

 SELECT * INTO b FROM buildings WHERE id=p_resource AND deleted_at IS NULL;
 IF b.id IS NULL OR (actor.role='OrganizationUser' AND actor.organization_id IS DISTINCT FROM b.organization_id) THEN RETURN jsonb_build_object('code','NOT_FOUND','status',404);END IF;
 -- Matches the building lock used by accepted worker output and upload/revision writes.
 PERFORM pg_advisory_xact_lock(hashtextextended('fire3d:building:'||b.id,0));
 SELECT * INTO b FROM buildings WHERE id=p_resource FOR UPDATE;
 IF NOT b.is_active OR b.deleted_at IS NOT NULL OR NOT EXISTS(SELECT 1 FROM organizations WHERE id=b.organization_id AND is_active AND deleted_at IS NULL) THEN RETURN jsonb_build_object('code','NOT_FOUND','status',404);END IF;
 IF NOT fet3d_live_family(p_actor,p_family) THEN RETURN jsonb_build_object('code','UNAUTHORIZED','status',401);END IF;
 SELECT * INTO rev FROM revisions WHERE id=(p_input->>'sourceRevisionId')::uuid AND building_id=b.id;
 IF rev.id IS NULL THEN RETURN jsonb_build_object('code','NOT_FOUND','status',404);END IF;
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
 SELECT id INTO latest_confirmation FROM building_facility_confirmations WHERE building_id=b.id AND source_revision_id=rev.id ORDER BY confirmed_at DESC,id DESC LIMIT 1;
 tag:=('x'||substr(md5(fingerprint||COALESCE(latest_confirmation::text,'')),1,15))::bit(60)::bigint;

 IF p_action='Confirm' THEN
  IF p_key IS NULL OR p_key !~ '^[!-~]{1,128}$' THEN RETURN jsonb_build_object('code','IDEMPOTENCY_KEY_REQUIRED','status',400);END IF;
  -- Actor/key also serializes concurrent requests targeting different buildings.
  PERFORM pg_advisory_xact_lock(hashtextextended('fire3d:facility-confirmation:'||p_actor||':'||p_key,0));
  h:=fet3d_jsonb_payload_hash(jsonb_build_object('buildingId',b.id,'input',p_input));
  SELECT * INTO receipt FROM building_facility_confirmation_receipts WHERE actor_id=p_actor AND idempotency_key=p_key;
  IF receipt.actor_id IS NOT NULL THEN
   IF receipt.input_hash<>h THEN RETURN jsonb_build_object('code','IDEMPOTENCY_KEY_CONFLICT','status',409);END IF;
   RETURN jsonb_build_object('code','OK','result',receipt.result);
  END IF;
  IF p_expected IS NULL THEN RETURN jsonb_build_object('code','PRECONDITION_REQUIRED','status',428);END IF;
  IF p_expected<>tag OR latest_revision<>rev.id THEN RETURN jsonb_build_object('code','PRECONDITION_FAILED','status',412);END IF;
  IF geo.id IS NULL THEN RETURN jsonb_build_object('code','FACILITY_GEOMETRY_REQUIRED','status',422);END IF;
  IF geo.attempt_id IS DISTINCT FROM (p_input->>'sourceAttemptId')::uuid THEN RETURN jsonb_build_object('code','PRECONDITION_FAILED','status',412);END IF;
  IF counts IS NULL THEN RETURN jsonb_build_object('code','FACILITY_INVENTORY_REQUIRED','status',422);END IF;
  IF coalesce(length(btrim(p_input->>'reason')),0) NOT BETWEEN 1 AND 2000 OR p_input->>'reason' ~ '[[:cntrl:]]' THEN RETURN jsonb_build_object('code','VALIDATION_ERROR','status',422);END IF;
  confirmed:=gen_random_uuid();stamp:=clock_timestamp();
  INSERT INTO building_facility_confirmations(id,building_id,organization_id,source_revision_id,source_attempt_id,actor_id,confirmed_at,reason,source_fingerprint,declaration,ifc_reading)
   VALUES(confirmed,b.id,b.organization_id,rev.id,geo.attempt_id,p_actor,stamp,btrim(p_input->>'reason'),fingerprint,declaration,reading);
  INSERT INTO audit_logs(id,user_id,organization_id,actor_type,action,target_entity,target_id,correlation_id,new_values,created_at)
   VALUES(gen_random_uuid(),p_actor,b.organization_id,'User','Create','FacilityConfirmation',confirmed,gen_random_uuid(),jsonb_build_object('sourceRevisionId',rev.id,'sourceAttemptId',geo.attempt_id,'reason',btrim(p_input->>'reason')),stamp);
  latest_confirmation:=confirmed;
  tag:=('x'||substr(md5(fingerprint||confirmed::text),1,15))::bit(60)::bigint;
 END IF;

 SELECT COALESCE(jsonb_agg(jsonb_build_object('id',id,'actorId',actor_id,'confirmedAt',confirmed_at,'reason',reason,'sourceRevisionId',source_revision_id,'sourceAttemptId',source_attempt_id,'declaration',c.declaration,'ifcReading',ifc_reading,
  'isCurrent',id=latest_confirmation AND source_fingerprint=fingerprint AND latest_revision=rev.id) ORDER BY confirmed_at DESC,id DESC),'[]') INTO history
 FROM building_facility_confirmations c WHERE building_id=b.id AND source_revision_id=rev.id;
 SELECT item-'isCurrent' INTO current_confirmation FROM jsonb_array_elements(history) item WHERE (item->>'isCurrent')::boolean LIMIT 1;
 result:=jsonb_build_object('buildingId',b.id,'revisionId',rev.id,'sourceAttemptId',geo.attempt_id,'buildingVersion',(extract(epoch FROM b.updated_at)*1000000)::bigint,'etag','"'||tag||'"',
  'declaration',declaration,'ifcReading',reading,'current',current_confirmation,'history',history);
 IF p_action='Confirm' THEN INSERT INTO building_facility_confirmation_receipts(actor_id,idempotency_key,building_id,input_hash,result) VALUES(p_actor,p_key,b.id,h,result);END IF;
 RETURN jsonb_build_object('code','OK','result',result);
END $$;

DO $grants$ DECLARE s record;sig text;r text;t text;BEGIN
 FOREACH t IN ARRAY ARRAY['building_categories','address_provinces','address_wards','address_catalog_source','building_facility_confirmations','building_facility_confirmation_receipts'] LOOP
  EXECUTE format('ALTER TABLE %I ENABLE ROW LEVEL SECURITY',t);
  EXECUTE format('REVOKE ALL ON %I FROM PUBLIC',t);
  FOREACH r IN ARRAY ARRAY['anon','authenticated','fire3d_api','fet3d_backend_executor'] LOOP IF EXISTS(SELECT 1 FROM pg_roles WHERE rolname=r) THEN EXECUTE format('REVOKE ALL ON %I FROM %I',t,r);END IF;END LOOP;
  EXECUTE format('GRANT SELECT ON %I TO fet3d_ifc_upload_owner',t);
  EXECUTE format('CREATE POLICY review3_gate_owner ON %I TO fet3d_ifc_upload_owner USING(true) WITH CHECK(true)',t);
  IF EXISTS(SELECT 1 FROM pg_roles WHERE rolname='fet3d_pending_cleanup_owner') THEN
   EXECUTE format('GRANT SELECT ON %I TO fet3d_pending_cleanup_owner',t);
   EXECUTE format('CREATE POLICY review3_cleanup_read ON %I FOR SELECT TO fet3d_pending_cleanup_owner USING(true)',t);
  END IF;
 END LOOP;
 GRANT INSERT,UPDATE ON building_categories TO fet3d_ifc_upload_owner;
 GRANT INSERT ON building_facility_confirmations,building_facility_confirmation_receipts,audit_logs TO fet3d_ifc_upload_owner;
 -- Runtime needs read-only catalog access for its transactional Building selection checks.
 GRANT SELECT ON building_categories TO fire3d_api;
 CREATE POLICY review3_api_category_read ON building_categories FOR SELECT TO fire3d_api USING(true);
 GRANT INSERT(province_code,ward_code),UPDATE(province_code,ward_code) ON building_locations TO fire3d_api;
 FOREACH t IN ARRAY ARRAY['users','organizations','buildings','revisions','revision_artifacts','processing_jobs','processing_job_attempts','validation_runs','revision_issues'] LOOP
  EXECUTE format('GRANT SELECT ON %I TO fet3d_ifc_upload_owner',t);
  IF (SELECT relrowsecurity FROM pg_class WHERE oid=format('public.%I',t)::regclass) AND NOT EXISTS(SELECT 1 FROM pg_policies p WHERE p.schemaname='public' AND p.tablename=t AND ('fet3d_ifc_upload_owner'=ANY(p.roles) OR 'public'=ANY(p.roles)) AND p.cmd IN('ALL','SELECT')) THEN
   EXECUTE format('CREATE POLICY review3_owner_read ON %I FOR SELECT TO fet3d_ifc_upload_owner USING(true)',t);
  END IF;
 END LOOP;
 -- FOR UPDATE on Buildings takes the same lock as existing mutation gates; no data is changed by this gate.
 GRANT UPDATE(updated_at) ON buildings TO fet3d_ifc_upload_owner;
 FOREACH sig IN ARRAY ARRAY['building_review3_gate(text,uuid,uuid,uuid,jsonb,text,bigint)','review3_immutable_confirmation()','review3_guard_category()'] LOOP
  EXECUTE format('ALTER FUNCTION %s OWNER TO fet3d_ifc_upload_owner',sig);
  EXECUTE format('REVOKE ALL ON FUNCTION %s FROM PUBLIC',sig);
  FOREACH r IN ARRAY ARRAY['anon','authenticated'] LOOP IF EXISTS(SELECT 1 FROM pg_roles WHERE rolname=r) THEN EXECUTE format('REVOKE ALL ON FUNCTION %s FROM %I',sig,r);END IF;END LOOP;
 END LOOP;
 FOREACH r IN ARRAY ARRAY['fire3d_api','fet3d_backend_executor'] LOOP IF EXISTS(SELECT 1 FROM pg_roles WHERE rolname=r) THEN
  EXECUTE format('GRANT EXECUTE ON FUNCTION building_review3_gate(text,uuid,uuid,uuid,jsonb,text,bigint) TO %I',r);END IF;END LOOP;
 SELECT * INTO s FROM review3_permissions;
 IF NOT s.had_create THEN REVOKE CREATE ON SCHEMA public FROM fet3d_ifc_upload_owner;END IF;
 IF s.changed THEN IF s.original_set IS NULL THEN EXECUTE format('REVOKE fet3d_ifc_upload_owner FROM %I',current_user);
 ELSE EXECUTE format('GRANT fet3d_ifc_upload_owner TO %I WITH SET %s,INHERIT %s',current_user,CASE WHEN s.original_set THEN 'TRUE' ELSE 'FALSE' END,CASE WHEN s.original_inherit THEN 'TRUE' ELSE 'FALSE' END);END IF;END IF;
END $grants$;
