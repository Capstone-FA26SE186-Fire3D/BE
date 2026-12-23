-- Optional Unity #180 output with its own lifetime. Never include it in Geometry completion or package inputs.
CREATE TEMP TABLE geometry_map_permissions(original_set boolean,original_inherit boolean,changed boolean,had_create boolean) ON COMMIT DROP;
DO $$ DECLARE os boolean;oi boolean;c boolean;BEGIN
 SELECT set_option,inherit_option INTO os,oi FROM pg_auth_members WHERE roleid='fet3d_ifc_upload_owner'::regrole AND member=current_user::regrole;
 c:=NOT pg_has_role(current_user,'fet3d_ifc_upload_owner','SET') OR NOT pg_has_role(current_user,'fet3d_ifc_upload_owner','USAGE');
 INSERT INTO geometry_map_permissions VALUES(os,oi,c,has_schema_privilege('fet3d_ifc_upload_owner','public','CREATE'));
 IF c THEN EXECUTE format('GRANT fet3d_ifc_upload_owner TO %I WITH SET TRUE,INHERIT TRUE',current_user);END IF;
 GRANT CREATE ON SCHEMA public TO fet3d_ifc_upload_owner;
END $$;


CREATE TABLE geometry_preview_maps (
 id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
 attempt_id uuid NOT NULL UNIQUE REFERENCES processing_job_attempts(id) ON DELETE CASCADE,
 job_id uuid NOT NULL,
 revision_id uuid NOT NULL,
 geometry_artifact_id uuid NOT NULL,
 object_key text NOT NULL,
 sha256_hash text NOT NULL CHECK (sha256_hash ~ '^[0-9a-f]{64}$'),
 size_bytes bigint NOT NULL CHECK (size_bytes BETWEEN 1 AND 100663296),
 metadata jsonb NOT NULL,
 created_at timestamptz NOT NULL DEFAULT now()
);
ALTER TABLE geometry_preview_maps OWNER TO fet3d_ifc_upload_owner;
ALTER TABLE geometry_preview_maps ENABLE ROW LEVEL SECURITY;
REVOKE ALL ON geometry_preview_maps FROM PUBLIC;

CREATE FUNCTION processing_geometry_map_gate(p_job uuid,p_input jsonb) RETURNS jsonb
LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog,public AS $$
DECLARE j processing_jobs;a processing_job_attempts;glb processing_candidate_outputs;
 src source_documents;prior geometry_preview_maps;artifact uuid;
 md jsonb:=p_input->'metadata';
 key text:=p_input->>'objectKey';
 hash text:=p_input->>'sha256Hash';
 bytes bigint:=(p_input->>'sizeBytes')::bigint;
 prefix text;
BEGIN
 -- Same lock order as Output and Complete. Recheck the attempt after validation in object storage.
 SELECT * INTO j FROM processing_jobs WHERE id=p_job FOR UPDATE;
 SELECT * INTO a FROM processing_job_attempts
   WHERE id=(p_input->>'attemptId')::uuid AND processing_job_id=p_job FOR UPDATE;
 IF j.kind::text IS DISTINCT FROM 'Geometry' OR a.id IS NULL OR j.current_attempt_id IS DISTINCT FROM a.id
   OR a.lease_owner IS DISTINCT FROM 'geometry-pull-worker'
   OR a.lease_token IS DISTINCT FROM (p_input->>'leaseToken')::uuid
   OR NOT ((a.status='Running' AND a.lease_until>clock_timestamp()) OR a.status='Succeeded')
 THEN RETURN jsonb_build_object('code','ATTEMPT_STALE','status',409);END IF;

 SELECT 'worker-output/'||b.organization_id||'/'||j.id||'/'||a.id||'/' INTO prefix
   FROM revisions r JOIN buildings b ON b.id=r.building_id WHERE r.id=j.revision_id;
 SELECT * INTO src FROM source_documents WHERE id=j.source_document_id AND revision_id=j.revision_id
   AND upload_verified_at IS NOT NULL AND source_etag IS NOT NULL;
 SELECT * INTO glb FROM processing_candidate_outputs WHERE attempt_id=a.id AND artifact_type='preview_glb';
 IF src.id IS NULL OR glb.artifact_id IS NULL OR glb.output->>'outcome' IS DISTINCT FROM 'Passed'
   OR glb.artifact_id::text IS DISTINCT FROM p_input->>'geometryArtifactId'
   OR j.revision_id::text IS DISTINCT FROM md->>'revisionId'
   OR a.id::text IS DISTINCT FROM md->>'geometryAttemptId'
   OR lower(src.sha256_hash) IS DISTINCT FROM md->>'sourceSha256'
   OR glb.output->>'sha256Hash' IS DISTINCT FROM md->>'glbSha256'
   OR md->>'schema' IS DISTINCT FROM 'fet3d.map2d/1'
   OR key IS DISTINCT FROM prefix||'map2d.json'
   OR hash IS NULL OR hash !~ '^[0-9a-f]{64}$'
   OR bytes IS NULL OR bytes NOT BETWEEN 1 AND 100663296
 THEN RETURN jsonb_build_object('code','FLOOR_MAP_INVALID','status',422);END IF;

 SELECT * INTO prior FROM geometry_preview_maps WHERE attempt_id=a.id;
 IF FOUND THEN
  IF prior.geometry_artifact_id=glb.artifact_id AND prior.object_key=key
    AND prior.sha256_hash=hash AND prior.size_bytes=bytes AND prior.metadata=md
  THEN RETURN jsonb_build_object('code','OK','artifactId',prior.id);END IF;
  RETURN jsonb_build_object('code','OUTPUT_CONFLICT','status',409);
 END IF;
 IF a.status<>'Running' OR a.lease_until<=clock_timestamp()
 THEN RETURN jsonb_build_object('code','ATTEMPT_STALE','status',409);END IF;
 INSERT INTO geometry_preview_maps(attempt_id,job_id,revision_id,geometry_artifact_id,object_key,sha256_hash,size_bytes,metadata)
 VALUES(a.id,j.id,j.revision_id,glb.artifact_id,key,hash,bytes,md) RETURNING id INTO artifact;
 RETURN jsonb_build_object('code','OK','artifactId',artifact);
END $$;

ALTER FUNCTION processing_geometry_map_gate(uuid,jsonb) OWNER TO fet3d_ifc_upload_owner;
REVOKE EXECUTE ON FUNCTION processing_geometry_map_gate(uuid,jsonb) FROM PUBLIC;
DO $$ DECLARE r text; BEGIN
 FOREACH r IN ARRAY ARRAY['anon','authenticated','service_role','fet3d_api_runtime','fet3d_processing_executor'] LOOP
  IF EXISTS(SELECT 1 FROM pg_roles WHERE rolname=r) THEN
   EXECUTE format('REVOKE ALL ON geometry_preview_maps FROM %I',r);
   EXECUTE format('REVOKE ALL ON FUNCTION processing_geometry_map_gate(uuid,jsonb) FROM %I',r);
  END IF;
 END LOOP;
END $$;
GRANT EXECUTE ON FUNCTION processing_geometry_map_gate(uuid,jsonb) TO fet3d_processing_executor;

CREATE OR REPLACE FUNCTION scenario_web_preview_gate(p_actor uuid,p_family uuid,p_version uuid) RETURNS jsonb
LANGUAGE plpgsql STABLE SECURITY DEFINER SET search_path=pg_catalog,public AS $$
DECLARE actor users;v scenario_versions;s scenarios;b buildings;g uuid;gj processing_jobs;src source_documents;map revision_artifacts;glb revision_artifacts;
 md jsonb;errs jsonb:='{}';
BEGIN
 SELECT * INTO actor FROM users WHERE id=p_actor AND is_active AND deleted_at IS NULL AND (registration_expires_at IS NULL OR email_verified_at IS NOT NULL);
 IF actor.id IS NULL OR NOT fet3d_live_family(p_actor,p_family) THEN RETURN jsonb_build_object('code','UNAUTHORIZED','status',401);END IF;
 -- Only the organization that owns the Building; PlatformAdmin, Trainee and FireSafetyExpert never read unreleased layouts here.
 IF actor.role<>'OrganizationUser' THEN RETURN jsonb_build_object('code','FORBIDDEN','status',403);END IF;
 SELECT * INTO v FROM scenario_versions WHERE id=p_version;
 SELECT * INTO s FROM scenarios WHERE id=v.scenario_id;
 SELECT * INTO b FROM buildings WHERE id=s.building_id;
 IF v.id IS NULL OR b.id IS NULL OR b.organization_id IS DISTINCT FROM actor.organization_id OR NOT b.is_active OR b.deleted_at IS NOT NULL
  OR NOT EXISTS(SELECT 1 FROM organizations WHERE id=b.organization_id AND is_active AND deleted_at IS NULL) THEN RETURN jsonb_build_object('code','NOT_FOUND','status',404);END IF;
 IF v.state_snapshot IS NULL THEN RETURN jsonb_build_object('code','SCENARIO_VERSION_NOT_SAVED','status',409);END IF;
 g:=accepted_geometry_attempt(v.revision_id);
 IF g IS NULL THEN RETURN jsonb_build_object('code','FLOOR_MAP_NOT_AVAILABLE','status',409,'errors',jsonb_build_object('geometry',jsonb_build_array('The IFC revision has no accepted Geometry result yet.')));END IF;
 SELECT j.* INTO gj FROM processing_jobs j JOIN processing_job_attempts pa ON pa.processing_job_id=j.id WHERE pa.id=g;
 SELECT * INTO src FROM source_documents WHERE id=gj.source_document_id AND revision_id=v.revision_id;
 SELECT m.id,m.object_key,m.sha256_hash,m.size_bytes,'fet3d.map2d/1',m.metadata
   INTO map.id,map.object_key,map.sha256_hash,map.size_bytes,map.schema_version,map.metadata
   FROM geometry_preview_maps m WHERE m.attempt_id=g AND m.revision_id=v.revision_id AND m.job_id=gj.id;
 IF map.id IS NULL THEN
  SELECT * INTO map FROM revision_artifacts WHERE revision_id=v.revision_id AND job_id=gj.id AND attempt_id=g AND artifact_type='floor_map' ORDER BY created_at DESC,id DESC LIMIT 1;
 END IF;
 IF map.id IS NULL THEN RETURN jsonb_build_object('code','FLOOR_MAP_NOT_AVAILABLE','status',409,'errors',jsonb_build_object('floorMap',jsonb_build_array('The accepted Geometry result has no 2D map (older worker or map export skipped).')));END IF;
 SELECT * INTO glb FROM revision_artifacts WHERE revision_id=v.revision_id AND job_id=gj.id AND attempt_id=g AND artifact_type='preview_glb' ORDER BY created_at DESC,id DESC LIMIT 1;
 -- The saved version must be placed on this Geometry result; a version saved on an older one (IFC processed again) is not mixed with a newer map.
 IF glb.id IS NULL OR v.state_snapshot->'geometry'->>'artifactId' IS DISTINCT FROM glb.id::text OR v.state_snapshot->'geometry'->>'sha256Hash' IS DISTINCT FROM glb.sha256_hash
  THEN RETURN jsonb_build_object('code','FLOOR_MAP_NOT_AVAILABLE','status',409,'errors',jsonb_build_object('geometry',jsonb_build_array('The saved version does not use the accepted Geometry result of its IFC revision; save a new version.')));END IF;
 md:=map.metadata;
 IF map.schema_version IS DISTINCT FROM 'fet3d.map2d/1' OR md->>'schema' IS DISTINCT FROM map.schema_version THEN errs:=errs||jsonb_build_object('schema',jsonb_build_array('Unsupported 2D map schema.'));END IF;
 IF md->>'revisionId' IS DISTINCT FROM v.revision_id::text THEN errs:=errs||jsonb_build_object('revisionId',jsonb_build_array('The map names another IFC revision.'));END IF;
 IF md->>'geometryAttemptId' IS DISTINCT FROM g::text THEN errs:=errs||jsonb_build_object('geometryAttemptId',jsonb_build_array('The map names another Geometry attempt.'));END IF;
 IF src.id IS NULL OR src.sha256_hash IS NULL OR src.sha256_hash !~ '^[0-9a-f]{64}$' OR lower(md->>'sourceSha256') IS DISTINCT FROM src.sha256_hash THEN errs:=errs||jsonb_build_object('sourceSha256',jsonb_build_array('The map was not made from this IFC source.'));END IF;
 IF lower(md->>'glbSha256') IS DISTINCT FROM glb.sha256_hash THEN errs:=errs||jsonb_build_object('glbSha256',jsonb_build_array('The map does not match the GLB of the same Geometry result.'));END IF;
 IF map.size_bytes IS NULL OR map.size_bytes NOT BETWEEN 1 AND 100663296 THEN errs:=errs||jsonb_build_object('sizeBytes',jsonb_build_array('The map must be 1 byte to 96 MiB.'));END IF;
 IF map.sha256_hash IS NULL OR map.sha256_hash !~ '^[0-9a-f]{64}$' THEN errs:=errs||jsonb_build_object('sha256',jsonb_build_array('The map has no SHA-256.'));END IF;
 IF (CASE WHEN jsonb_typeof(md->'floors')='array' THEN jsonb_array_length(md->'floors') NOT BETWEEN 1 AND 128 ELSE true END)
  THEN errs:=errs||jsonb_build_object('floors',jsonb_build_array('The map must list 1-128 floors.'));END IF;
 IF errs<>'{}'::jsonb THEN RETURN jsonb_build_object('code','FLOOR_MAP_INVALID','status',409,'errors',errs);END IF;
 RETURN jsonb_build_object('code','OK','result',jsonb_build_object('scenarioVersionId',v.id,'scenarioHash',v.scenario_hash,'revisionId',v.revision_id,
  'sourceSha256',src.sha256_hash,'geometryArtifactId',glb.id,'geometrySha256',glb.sha256_hash,'attemptId',g,
  'mapArtifactId',map.id,'mapSha256',map.sha256_hash,'sizeBytes',map.size_bytes,'objectKey',map.object_key,'metadata',md));
END $$;

DO $$ DECLARE s record; BEGIN
 SELECT * INTO s FROM geometry_map_permissions;
 IF NOT s.had_create THEN REVOKE CREATE ON SCHEMA public FROM fet3d_ifc_upload_owner;END IF;
 IF s.changed THEN IF s.original_set IS NULL THEN EXECUTE format('REVOKE fet3d_ifc_upload_owner FROM %I',current_user);
 ELSE EXECUTE format('GRANT fet3d_ifc_upload_owner TO %I WITH SET %s,INHERIT %s',current_user,CASE WHEN s.original_set THEN 'TRUE' ELSE 'FALSE' END,CASE WHEN s.original_inherit THEN 'TRUE' ELSE 'FALSE' END);END IF;END IF;
END $$;
