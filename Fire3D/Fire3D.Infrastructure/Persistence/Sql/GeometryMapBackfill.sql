CREATE TEMP TABLE geometrymapbackfill_permissions(original_set boolean,original_inherit boolean,changed boolean,had_create boolean) ON COMMIT DROP;
DO $$ DECLARE os boolean;oi boolean;c boolean;BEGIN
 SELECT set_option,inherit_option INTO os,oi FROM pg_auth_members WHERE roleid='fet3d_ifc_upload_owner'::regrole AND member=current_user::regrole;
 c:=NOT pg_has_role(current_user,'fet3d_ifc_upload_owner','SET') OR NOT pg_has_role(current_user,'fet3d_ifc_upload_owner','USAGE');
 INSERT INTO geometrymapbackfill_permissions VALUES(os,oi,c,has_schema_privilege('fet3d_ifc_upload_owner','public','CREATE'));
 IF c THEN EXECUTE format('GRANT fet3d_ifc_upload_owner TO %I WITH SET TRUE,INHERIT TRUE',current_user);END IF;
 GRANT CREATE ON SCHEMA public TO fet3d_ifc_upload_owner;
END $$;


-- Maintenance only. Grant EXECUTE temporarily to an isolated operator, never to API/worker.
CREATE FUNCTION geometry_map_backfill(p_revision uuid,p_input jsonb) RETURNS jsonb
LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog,public AS $$
DECLARE
 r revisions; j processing_jobs; src source_documents; g revision_artifacts; m revision_artifacts;
 a uuid; prior geometry_preview_maps; ctx jsonb; md jsonb:=p_input->'metadata';
 h text:=p_input->>'sha256Hash'; bytes bigint:=(p_input->>'sizeBytes')::bigint; k text;
BEGIN
 SELECT * INTO r FROM revisions WHERE id=p_revision;
 IF r.id IS NULL THEN RETURN jsonb_build_object('code','NOT_FOUND');END IF;
 PERFORM pg_advisory_xact_lock(hashtextextended('fire3d:building:'||r.building_id,0));
 a:=accepted_geometry_attempt(p_revision);
 IF a IS NULL THEN RETURN jsonb_build_object('code','NO_ACCEPTED_GEOMETRY');END IF;
 SELECT * INTO STRICT j FROM processing_jobs WHERE revision_id=r.id AND current_attempt_id=a FOR UPDATE;
 SELECT * INTO src FROM source_documents WHERE id=j.source_document_id AND revision_id=r.id
   AND upload_verified_at IS NOT NULL AND source_etag IS NOT NULL;
 SELECT * INTO g FROM revision_artifacts WHERE job_id=j.id AND attempt_id=a AND revision_id=r.id AND artifact_type='preview_glb';
 IF g.id IS NULL OR src.id IS NULL THEN RETURN jsonb_build_object('code','SOURCE_UNAVAILABLE'); END IF;
 IF EXISTS(SELECT FROM revision_artifacts WHERE attempt_id=a AND artifact_type='floor_map') THEN
   RETURN jsonb_build_object('code','LEGACY_MAP_EXISTS');
 END IF;
 k:='worker-output/'||r.organization_id||'/'||j.id||'/'||a||'/map2d.json';
 ctx:=jsonb_build_object('revisionId',r.id,'attemptId',a,'sourceSha256',lower(src.sha256_hash),
   'geometryArtifactId',g.id,'glbSha256',g.sha256_hash,'objectKey',k);
 SELECT * INTO prior FROM geometry_preview_maps WHERE attempt_id=a;
 IF p_input IS NOT NULL THEN
  IF p_input->'context' IS DISTINCT FROM ctx THEN RETURN jsonb_build_object('code','GEOMETRY_CHANGED'); END IF;
  IF md->>'schema' IS DISTINCT FROM 'fet3d.map2d/1' OR md->>'units' IS DISTINCT FROM 'm'
   OR md->>'axis' IS DISTINCT FROM 'Y-up'
   OR md->>'revisionId' IS DISTINCT FROM r.id::text OR md->>'geometryAttemptId' IS DISTINCT FROM a::text
   OR md->>'sourceSha256' IS DISTINCT FROM lower(src.sha256_hash) OR md->>'glbSha256' IS DISTINCT FROM g.sha256_hash
   OR (CASE WHEN jsonb_typeof(md->'floors')='array' THEN jsonb_array_length(md->'floors') NOT BETWEEN 1 AND 128 ELSE true END)
   OR h IS NULL OR h !~ '^[0-9a-f]{64}$' OR bytes IS NULL OR bytes NOT BETWEEN 1 AND 100663296
  THEN RETURN jsonb_build_object('code','FLOOR_MAP_INVALID');END IF;
 END IF;
 IF prior.id IS NOT NULL THEN
   IF prior.geometry_artifact_id<>g.id OR prior.job_id<>j.id OR prior.revision_id<>r.id OR prior.object_key<>k
     OR (p_input IS NOT NULL AND (prior.sha256_hash<>h OR prior.size_bytes<>bytes OR prior.metadata<>md))
   THEN RETURN jsonb_build_object('code','OUTPUT_CONFLICT');END IF;
   RETURN jsonb_build_object('code','EXISTS','context',ctx,'sha256Hash',prior.sha256_hash,
     'sizeBytes',prior.size_bytes,'metadata',prior.metadata,'id',prior.id);
 END IF;
 SELECT * INTO m FROM revision_artifacts WHERE job_id=j.id AND attempt_id=a AND revision_id=r.id AND artifact_type='building_metadata';
 IF m.id IS NULL OR g.metadata IS NULL THEN RETURN jsonb_build_object('code','METADATA_UNAVAILABLE');END IF;
 IF p_input IS NULL THEN
  RETURN jsonb_build_object('code','READY','context',ctx,'preview',g.metadata,
   'glb',jsonb_build_object('key',g.object_key,'size',g.size_bytes,'sha',g.sha256_hash),
   'building',jsonb_build_object('key',m.object_key,'size',m.size_bytes,'sha',m.sha256_hash));
 END IF;
 INSERT INTO geometry_preview_maps(attempt_id,job_id,revision_id,geometry_artifact_id,object_key,sha256_hash,size_bytes,metadata)
 VALUES(a,j.id,r.id,g.id,k,h,bytes,md) RETURNING * INTO prior;
 INSERT INTO audit_logs(id,organization_id,actor_type,action,target_entity,target_id,correlation_id,new_values,created_at)
 VALUES(gen_random_uuid(),r.organization_id,'System','Create','GeometryPreviewMap',prior.id,gen_random_uuid(),
  ctx||jsonb_build_object('operation','Backfill','sha256Hash',h,'operator',session_user),clock_timestamp());
 RETURN jsonb_build_object('code','CREATED','id',prior.id);
END $$;
ALTER FUNCTION geometry_map_backfill(uuid,jsonb) OWNER TO fet3d_ifc_upload_owner;
REVOKE EXECUTE ON FUNCTION geometry_map_backfill(uuid,jsonb) FROM PUBLIC;
DO $$ DECLARE role_name text; BEGIN
 FOR role_name IN SELECT rolname FROM pg_roles WHERE rolname IN ('fire3d_api','fet3d_api_runtime','anon','authenticated','service_role','fet3d_processing_executor') LOOP
  EXECUTE format('REVOKE ALL ON FUNCTION geometry_map_backfill(uuid,jsonb) FROM %I',role_name);
 END LOOP;
END $$;
DO $$ DECLARE s record; BEGIN
 SELECT * INTO s FROM geometrymapbackfill_permissions;
 IF NOT s.had_create THEN REVOKE CREATE ON SCHEMA public FROM fet3d_ifc_upload_owner;END IF;
 IF s.changed THEN IF s.original_set IS NULL THEN EXECUTE format('REVOKE fet3d_ifc_upload_owner FROM %I',current_user);
 ELSE EXECUTE format('GRANT fet3d_ifc_upload_owner TO %I WITH SET %s,INHERIT %s',current_user,CASE WHEN s.original_set THEN 'TRUE' ELSE 'FALSE' END,CASE WHEN s.original_inherit THEN 'TRUE' ELSE 'FALSE' END);END IF;END IF;
END $$;
