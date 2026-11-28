-- Infrastructure items keep no IFC class as their name. Before BE#239 the first version was seeded with label = the IFC class
-- ("IfcBuildingElementProxy", "IfcDoor"); those labels were copied into every later version and, through fire_infrastructure_merge, into
-- the frozen scenario document, so the app showed an extinguisher as "IfcBuildingElementProxy".
-- * fire_infrastructure_clean_items: the items without a label that matches ^Ifc[A-Z]; everything else and the order unchanged.
-- * fire_infrastructure_merge (snapshot, scenario_infrastructure_view) and the Create copy of fire_infrastructure_gate use it, so new
--   scenario versions and new infrastructure versions are clean even when built on an older, locked version.
-- * Draft versions are cleaned in place (row_revision grows, as guard_fire_infrastructure requires). Submitted/Approved/Rejected versions,
--   their content_hash, frozen scenario versions and built packages are not touched.
-- Bodies = 20261124110000_FireInfrastructure with only those calls added; owner, security and grants as there.
CREATE TEMP TABLE infrastructure_label_permissions(original_set boolean,original_inherit boolean,changed boolean,had_create boolean) ON COMMIT DROP;
DO $$ DECLARE os boolean;oi boolean;c boolean;BEGIN
 SELECT set_option,inherit_option INTO os,oi FROM pg_auth_members WHERE roleid='fet3d_ifc_upload_owner'::regrole AND member=current_user::regrole;
 c:=NOT pg_has_role(current_user,'fet3d_ifc_upload_owner','SET') OR NOT pg_has_role(current_user,'fet3d_ifc_upload_owner','USAGE');
 INSERT INTO infrastructure_label_permissions VALUES(os,oi,c,has_schema_privilege('fet3d_ifc_upload_owner','public','CREATE'));
 IF c THEN EXECUTE format('GRANT fet3d_ifc_upload_owner TO %I WITH SET TRUE,INHERIT TRUE',current_user);END IF;
 GRANT CREATE ON SCHEMA public TO fet3d_ifc_upload_owner;
END $$;

-- The items with every IFC-class label (^Ifc[A-Z]) removed; a human label such as "Bình bột ABC tầng 1" stays. Non-array input as is.
CREATE FUNCTION fire_infrastructure_clean_items(p_items jsonb) RETURNS jsonb LANGUAGE sql IMMUTABLE SET search_path=pg_catalog AS $$
 SELECT CASE WHEN jsonb_typeof(p_items)='array' THEN COALESCE((SELECT jsonb_agg(
   CASE WHEN jsonb_typeof(x.i)='object' AND jsonb_typeof(x.i->'label')='string' AND (x.i->>'label') ~ '^Ifc[A-Z]' THEN x.i-'label' ELSE x.i END ORDER BY x.n)
  FROM jsonb_array_elements(p_items) WITH ORDINALITY x(i,n)),'[]'::jsonb) ELSE p_items END
$$;

-- The frozen document: scenario objects first (their paths stay the same), then the infrastructure items without category and without
-- an IFC-class label.
CREATE OR REPLACE FUNCTION fire_infrastructure_merge(p_state jsonb,p_items jsonb) RETURNS jsonb LANGUAGE sql IMMUTABLE SET search_path=pg_catalog AS $$
 SELECT jsonb_set(p_state,'{objects}',
  (CASE WHEN jsonb_typeof(p_state->'objects')='array' THEN p_state->'objects' ELSE '[]'::jsonb END)
  ||COALESCE((SELECT jsonb_agg(i-'category' ORDER BY n) FROM jsonb_array_elements(COALESCE(public.fire_infrastructure_clean_items(p_items),'[]'::jsonb)) WITH ORDINALITY x(i,n)),'[]'::jsonb),true)
$$;

-- fire_infrastructure_gate as in 20261124110000_FireInfrastructure; only the Create copy of prev.items goes through the cleaner.
CREATE OR REPLACE FUNCTION fire_infrastructure_gate(p_action text,p_actor uuid,p_family uuid,p_resource uuid,p_input jsonb,p_key text,p_expected bigint)
RETURNS jsonb LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog,public,pg_temp AS $$
DECLARE actor users;b buildings;r revisions;f fire_infrastructures;prev fire_infrastructures;receipt readiness_command_receipts;h text;result jsonb;n integer;stamp timestamptz;
BEGIN
 IF p_action NOT IN('List','Create','Get','Update','Submit') THEN RETURN jsonb_build_object('code','ACTION_INVALID','status',400);END IF;
 PERFORM pg_advisory_xact_lock_shared(hashtextextended('fire3d:identity-management',0));
 SELECT * INTO actor FROM users WHERE id=p_actor AND is_active AND deleted_at IS NULL;
 IF actor.id IS NULL OR p_family IS NULL OR NOT fet3d_live_family(p_actor,p_family) THEN RETURN jsonb_build_object('code','UNAUTHORIZED','status',401);END IF;
 IF actor.role::text NOT IN('OrganizationUser','PlatformAdmin') THEN RETURN jsonb_build_object('code','FORBIDDEN','status',403);END IF;
 IF p_action IN('List','Create') THEN SELECT * INTO r FROM revisions WHERE id=p_resource;
 ELSE SELECT * INTO f FROM fire_infrastructures WHERE id=p_resource;SELECT * INTO r FROM revisions WHERE id=f.revision_id;END IF;
 SELECT * INTO b FROM buildings WHERE id=r.building_id;
 IF r.id IS NULL OR b.id IS NULL OR NOT b.is_active OR b.deleted_at IS NOT NULL
  OR NOT EXISTS(SELECT 1 FROM organizations WHERE id=b.organization_id AND is_active AND deleted_at IS NULL)
  OR (actor.role::text='OrganizationUser' AND actor.organization_id IS DISTINCT FROM b.organization_id) THEN RETURN jsonb_build_object('code','NOT_FOUND','status',404);END IF;

 IF p_action='List' THEN
  SELECT COALESCE(jsonb_agg(fire_infrastructure_json(x.id) ORDER BY x.version_number DESC),'[]'::jsonb) INTO result FROM fire_infrastructures x WHERE x.revision_id=r.id;
  RETURN jsonb_build_object('code','OK','result',jsonb_build_object('revisionId',r.id,'items',result));
 ELSIF p_action='Get' THEN
  RETURN jsonb_build_object('code','OK','result',fire_infrastructure_json(f.id));
 END IF;

 IF p_action IN('Create','Submit') THEN
  IF p_key IS NULL OR length(p_key) NOT BETWEEN 1 AND 128 OR p_key ~ '[[:space:][:cntrl:]]' THEN RETURN jsonb_build_object('code','IDEMPOTENCY_KEY_REQUIRED','status',400);END IF;
  -- The seed computed by the API from equipment decisions is not part of the request, so a replay never conflicts on it.
  h:=fet3d_jsonb_payload_hash(jsonb_build_object('resource',p_resource,'input',p_input-'seed','expected',p_expected));
  PERFORM pg_advisory_xact_lock(hashtextextended('fire3d:fire-infrastructure:'||p_actor||':'||p_action||':'||p_key,0));
  SELECT * INTO receipt FROM readiness_command_receipts WHERE actor_id=p_actor AND operation='FireInfrastructure'||p_action AND idempotency_key=p_key;
  IF receipt.result IS NOT NULL THEN
   IF receipt.input_hash<>h THEN RETURN jsonb_build_object('code','IDEMPOTENCY_KEY_CONFLICT','status',409);END IF;
   RETURN receipt.result;
  END IF;
 END IF;
 PERFORM pg_advisory_xact_lock(hashtextextended('fire3d:building:'||b.id,0));
 IF NOT EXISTS(SELECT 1 FROM buildings WHERE id=b.id AND is_active AND deleted_at IS NULL) THEN RETURN jsonb_build_object('code','NOT_FOUND','status',404);END IF;
 stamp:=clock_timestamp();

 IF p_action='Create' THEN
  SELECT * INTO prev FROM fire_infrastructures WHERE revision_id=r.id AND status IN('Draft','Submitted') LIMIT 1;
  IF prev.id IS NOT NULL THEN RETURN jsonb_build_object('code','FIRE_INFRASTRUCTURE_OPEN_VERSION_EXISTS','status',409,
   'errors',jsonb_build_object('id',jsonb_build_array(prev.id::text)));END IF;
  SELECT * INTO prev FROM fire_infrastructures WHERE revision_id=r.id ORDER BY version_number DESC LIMIT 1;
  n:=COALESCE(prev.version_number,0)+1;
  INSERT INTO fire_infrastructures(id,revision_id,building_id,organization_id,version_number,geometry,runtime_version,items,created_by,created_at,updated_at)
  VALUES(gen_random_uuid(),r.id,b.id,b.organization_id,n,
   CASE WHEN prev.id IS NOT NULL THEN prev.geometry ELSE NULLIF(p_input->'seed'->'geometry','null'::jsonb) END,
   CASE WHEN prev.id IS NOT NULL THEN prev.runtime_version ELSE p_input->'seed'->>'runtimeVersion' END,
   CASE WHEN prev.id IS NOT NULL THEN fire_infrastructure_clean_items(prev.items) WHEN jsonb_typeof(p_input->'seed'->'items')='array' THEN p_input->'seed'->'items' ELSE '[]'::jsonb END,
   p_actor,stamp,stamp) RETURNING * INTO f;
  INSERT INTO audit_logs(id,user_id,organization_id,actor_type,action,target_entity,target_id,correlation_id,new_values,created_at)
  VALUES(gen_random_uuid(),p_actor,b.organization_id,'User','Create','FireInfrastructure',f.id,gen_random_uuid(),
   jsonb_build_object('revisionId',r.id,'version',n,'copiedFrom',prev.id,'itemCount',jsonb_array_length(f.items)),now());
 ELSE
  SELECT * INTO f FROM fire_infrastructures WHERE id=f.id FOR UPDATE;
  IF p_expected IS NULL THEN RETURN jsonb_build_object('code','PRECONDITION_REQUIRED','status',428);END IF;
  IF p_expected<>f.row_revision THEN RETURN jsonb_build_object('code','PRECONDITION_FAILED','status',412);END IF;
  IF f.status='Approved' THEN RETURN jsonb_build_object('code','FIRE_INFRASTRUCTURE_LOCKED','status',409);END IF;
  IF f.status<>'Draft' THEN RETURN jsonb_build_object('code','FIRE_INFRASTRUCTURE_NOT_DRAFT','status',409);END IF;
  IF p_action='Update' THEN
   -- Shape and categories are validated by the API; the gate keeps the container types honest.
   IF jsonb_typeof(p_input->'items') IS DISTINCT FROM 'array' OR (p_input->'geometry' IS NOT NULL AND jsonb_typeof(p_input->'geometry') NOT IN('object','null'))
    THEN RETURN jsonb_build_object('code','VALIDATION_ERROR','status',400);END IF;
   UPDATE fire_infrastructures SET items=p_input->'items',geometry=NULLIF(p_input->'geometry','null'::jsonb),runtime_version=p_input->>'runtimeVersion',
    row_revision=row_revision+1,updated_at=stamp WHERE id=f.id RETURNING * INTO f;
   INSERT INTO audit_logs(id,user_id,organization_id,actor_type,action,target_entity,target_id,correlation_id,new_values,created_at)
   VALUES(gen_random_uuid(),p_actor,b.organization_id,'User','Update','FireInfrastructure',f.id,gen_random_uuid(),
    jsonb_build_object('revision',f.row_revision,'itemCount',jsonb_array_length(f.items),'contentHash',fire_infrastructure_content_hash(f)),now());
   RETURN jsonb_build_object('code','OK','result',fire_infrastructure_json(f.id));
  END IF;
  -- Submit: the API validated exactly this revision of the content (If-Match) before calling.
  IF jsonb_array_length(f.items)=0 OR f.geometry IS NULL OR f.runtime_version IS NULL THEN
   RETURN jsonb_build_object('code','FIRE_INFRASTRUCTURE_INVALID','status',422);END IF;
  UPDATE fire_infrastructures SET status='Submitted',submitted_by=p_actor,submitted_at=stamp,content_hash=fire_infrastructure_content_hash(f),
   row_revision=row_revision+1,updated_at=stamp WHERE id=f.id RETURNING * INTO f;
  INSERT INTO audit_logs(id,user_id,organization_id,actor_type,action,target_entity,target_id,correlation_id,old_values,new_values,created_at)
  VALUES(gen_random_uuid(),p_actor,b.organization_id,'User','Update','FireInfrastructure',f.id,gen_random_uuid(),jsonb_build_object('status','Draft'),
   jsonb_build_object('status','Submitted','contentHash',f.content_hash,'submittedBy',p_actor,'submittedAt',stamp),now());
 END IF;
 result:=jsonb_build_object('code','OK','result',fire_infrastructure_json(f.id));
 INSERT INTO readiness_command_receipts(actor_id,operation,idempotency_key,input_hash,result) VALUES(p_actor,'FireInfrastructure'||p_action,p_key,h,result);
 RETURN result;
END $$;

-- Open drafts lose their IFC-class labels now; decided and submitted versions stay as they are.
UPDATE fire_infrastructures SET items=fire_infrastructure_clean_items(items),row_revision=row_revision+1
 WHERE status='Draft' AND items IS DISTINCT FROM fire_infrastructure_clean_items(items);

DO $grants$ DECLARE s record;sig text;r text;BEGIN
 FOREACH sig IN ARRAY ARRAY['fire_infrastructure_clean_items(jsonb)','fire_infrastructure_merge(jsonb,jsonb)','fire_infrastructure_gate(text,uuid,uuid,uuid,jsonb,text,bigint)'] LOOP
  EXECUTE format('ALTER FUNCTION %s OWNER TO fet3d_ifc_upload_owner',sig);EXECUTE format('REVOKE ALL ON FUNCTION %s FROM PUBLIC',sig);
  FOREACH r IN ARRAY ARRAY['anon','authenticated'] LOOP IF EXISTS(SELECT 1 FROM pg_roles WHERE rolname=r) THEN EXECUTE format('REVOKE ALL ON FUNCTION %s FROM %I',sig,r);END IF;END LOOP;
 END LOOP;
 FOREACH r IN ARRAY ARRAY['fet3d_backend_executor','fire3d_api'] LOOP IF EXISTS(SELECT 1 FROM pg_roles WHERE rolname=r) THEN
  EXECUTE format('GRANT EXECUTE ON FUNCTION fire_infrastructure_gate(text,uuid,uuid,uuid,jsonb,text,bigint) TO %I',r);END IF;END LOOP;
 SELECT * INTO s FROM infrastructure_label_permissions;
 IF NOT s.had_create THEN REVOKE CREATE ON SCHEMA public FROM fet3d_ifc_upload_owner;END IF;
 IF s.changed THEN IF s.original_set IS NULL THEN EXECUTE format('REVOKE fet3d_ifc_upload_owner FROM %I',current_user);
 ELSE EXECUTE format('GRANT fet3d_ifc_upload_owner TO %I WITH SET %s,INHERIT %s',current_user,CASE WHEN s.original_set THEN 'TRUE' ELSE 'FALSE' END,CASE WHEN s.original_inherit THEN 'TRUE' ELSE 'FALSE' END);END IF;END IF;
END $grants$;
