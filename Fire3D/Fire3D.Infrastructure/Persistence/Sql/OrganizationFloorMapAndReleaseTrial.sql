-- BE#259 (FE#324, Mobile#132): standalone 2D floor map of a saved scenario version, and the organization 3D trial on the QA-passed
-- ReleasePackage instead of a second PlaytestPackage build.
-- * playtest_package_pins.package_kind records which build kind a playtest pinned. Existing rows are PlaytestPackage.
-- * playtest_release_candidate(version): the one ReleasePackage a trial of that saved version may use. A Built or Published release of
--   the version fixes it (release_packages + release_build_provenance); otherwise the newest Succeeded Android ReleasePackage job of the exact
--   version and revision. It must have passed QA (Passed run, no Error/Critical issue) for the same scenario hash, carry runtime-ready
--   unity_package and manifest outputs with matching contract fields, and be built after the revision's accepted Geometry attempt.
--   There is no fallback to an older or other package, and no client-supplied package id is accepted.
-- * playtest_lifecycle_gate: body of PlaytestRuntime.sql (20261011100000_AddPlaytestRuntime). Prepare accepts packageSource
--   (PlaytestPackage or ReleasePackage). Without it (FE#325 sends none) a saved version that has a ReleasePackage build or a release
--   uses ReleasePackage; a draft, or a version with no ReleasePackage build at all, keeps the legacy PlaytestPackage path. Start
--   rechecks a ReleasePackage pin against the current candidate before any entitlement lock or Trial unit (PLAYTEST_PACKAGE_STALE).
--   The prepare audit row records the package.
-- * playtest_runtime_gate: body of TrainingEventAllowList.sql with the pinned packageSource in the reissue response.
-- * playtest_state: body of PlaytestStateFlags.sql (20261020090000_FixPlaytestStateFlags) plus package.packageSource.
-- * playtest_read_gate: body of PlaytestReads.sql (20261014131000_AddPlaytestReads); Availability accepts packageSource (same default
--   as Prepare) and reports the release candidate (releasePackage) with the code Prepare would answer.
-- * playtest_default_source(version): the package source Prepare and Availability use when the client sends none.
-- * scenario_web_preview_gate (new, read only, FE#325 GET /api/scenario-versions/{id}/web-preview): OrganizationUser of the
--   Building's organization reads the floor_map artifact (fet3d.map2d/1) of the revision's accepted Geometry attempt; the saved
--   version must pin that attempt's GLB. It writes nothing: no job, playtest, Trial unit, seat, score, receipt or audit row.
-- CREATE OR REPLACE keeps owner and grants of the replaced functions; the footer restates them.
CREATE TEMP TABLE org_floor_map_trial_permissions(original_set boolean,original_inherit boolean,changed boolean,had_create boolean) ON COMMIT DROP;
DO $$ DECLARE os boolean;oi boolean;c boolean;BEGIN
 SELECT set_option,inherit_option INTO os,oi FROM pg_auth_members WHERE roleid='fet3d_ifc_upload_owner'::regrole AND member=current_user::regrole;
 c:=NOT pg_has_role(current_user,'fet3d_ifc_upload_owner','SET') OR NOT pg_has_role(current_user,'fet3d_ifc_upload_owner','USAGE');
 INSERT INTO org_floor_map_trial_permissions VALUES(os,oi,c,has_schema_privilege('fet3d_ifc_upload_owner','public','CREATE'));
 IF c THEN EXECUTE format('GRANT fet3d_ifc_upload_owner TO %I WITH SET TRUE,INHERIT TRUE',current_user);END IF;
 GRANT CREATE ON SCHEMA public TO fet3d_ifc_upload_owner;
END $$;

-- Additive: a column with a default does not fire the immutable_playtest_pin row trigger; legacy pins stay PlaytestPackage.
ALTER TABLE playtest_package_pins ADD COLUMN package_kind text NOT NULL DEFAULT 'PlaytestPackage'
 CONSTRAINT playtest_package_pins_package_kind_check CHECK(package_kind IN('PlaytestPackage','ReleasePackage'));

CREATE FUNCTION playtest_release_candidate(p_version uuid) RETURNS jsonb
LANGUAGE plpgsql STABLE SET search_path=pg_catalog,public AS $$
DECLARE v scenario_versions;rel releases;rp release_packages;prov release_build_provenance;j processing_jobs;pa processing_job_attempts;
 run validation_runs;a revision_artifacts;m revision_artifacts;g uuid;g_done timestamptz;
BEGIN
 SELECT * INTO v FROM scenario_versions WHERE id=p_version;
 IF v.id IS NULL OR v.state_snapshot IS NULL THEN RETURN jsonb_build_object('code','NOT_FOUND','status',404);END IF;
 -- One release per (revision, version): when it exists, learners receive exactly its package, so the trial uses that one.
 SELECT * INTO rel FROM releases WHERE scenario_version_id=v.id AND revision_id=v.revision_id;
 IF rel.id IS NOT NULL THEN
  IF rel.status::text='Revoked' THEN RETURN jsonb_build_object('code','PLAYTEST_PACKAGE_REVOKED','status',409);END IF;
  SELECT * INTO prov FROM release_build_provenance WHERE release_id=rel.id;
  SELECT * INTO rp FROM release_packages WHERE release_id=rel.id;
  SELECT * INTO pa FROM processing_job_attempts WHERE id=prov.attempt_id;
  SELECT * INTO j FROM processing_jobs WHERE id=pa.processing_job_id;
 ELSE
  SELECT * INTO j FROM processing_jobs WHERE scenario_version_id=v.id AND revision_id=v.revision_id AND kind='ReleasePackage' AND status='Succeeded'
    AND input_snapshot->>'buildTarget'='Android' ORDER BY finished_at DESC NULLS LAST,created_at DESC,id DESC LIMIT 1;
  SELECT * INTO pa FROM processing_job_attempts WHERE id=j.current_attempt_id;
 END IF;
 IF j.id IS NULL OR pa.id IS NULL THEN RETURN jsonb_build_object('code','PLAYTEST_PACKAGE_REQUIRED','status',409);END IF;
 IF j.kind::text<>'ReleasePackage' OR j.scenario_version_id IS DISTINCT FROM v.id OR j.revision_id IS DISTINCT FROM v.revision_id OR j.status::text<>'Succeeded'
  OR j.current_attempt_id IS DISTINCT FROM pa.id OR pa.status<>'Succeeded' OR j.input_snapshot->>'buildTarget' IS DISTINCT FROM 'Android' THEN RETURN jsonb_build_object('code','PLAYTEST_PACKAGE_MISMATCH','status',409);END IF;
 SELECT * INTO run FROM validation_runs WHERE job_id=j.id AND processing_attempt_id=pa.id ORDER BY created_at DESC,id DESC LIMIT 1;
 IF run.id IS NULL OR run.outcome IS DISTINCT FROM 'Passed' OR EXISTS(SELECT 1 FROM revision_issues WHERE validation_run_id=run.id AND severity IN('Error','Critical'))
  THEN RETURN jsonb_build_object('code','PLAYTEST_PACKAGE_QA_NOT_PASSED','status',409);END IF;
 IF run.scenario_version_id IS DISTINCT FROM v.id OR run.revision_id IS DISTINCT FROM v.revision_id OR run.scenario_hash IS DISTINCT FROM v.scenario_hash
  THEN RETURN jsonb_build_object('code','PLAYTEST_PACKAGE_MISMATCH','status',409);END IF;
 SELECT * INTO a FROM revision_artifacts WHERE id=run.candidate_artifact_id AND job_id=j.id AND attempt_id=pa.id AND revision_id=v.revision_id AND artifact_type='unity_package' AND is_runtime_ready;
 SELECT * INTO m FROM revision_artifacts WHERE job_id=j.id AND attempt_id=pa.id AND revision_id=v.revision_id AND artifact_type='manifest' AND is_runtime_ready ORDER BY created_at,id LIMIT 1;
 IF a.id IS NULL OR m.id IS NULL THEN RETURN jsonb_build_object('code','PLAYTEST_PACKAGE_REQUIRED','status',409);END IF;
 IF (jsonb_typeof(a.metadata->'protocolVersion')='string' AND length(a.metadata->>'protocolVersion') BETWEEN 1 AND 50
  AND jsonb_typeof(a.metadata->'manifestSchemaVersion')='string' AND length(a.metadata->>'manifestSchemaVersion') BETWEEN 1 AND 50
  AND a.metadata->>'buildTarget'='Android'
  AND jsonb_typeof(a.metadata->'minRuntimeVersion')='string' AND length(a.metadata->>'minRuntimeVersion')<=50
  AND a.metadata->>'minRuntimeVersion' ~ '^(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)$'
  AND jsonb_typeof(a.metadata->'requiredCapabilities')='array') IS NOT TRUE
  OR EXISTS(SELECT 1 FROM jsonb_array_elements(CASE WHEN jsonb_typeof(a.metadata->'requiredCapabilities')='array' THEN a.metadata->'requiredCapabilities' ELSE '[]' END) cap WHERE jsonb_typeof(cap)<>'string')
  OR m.metadata->>'protocolVersion' IS DISTINCT FROM a.metadata->>'protocolVersion' OR m.metadata->>'manifestSchemaVersion' IS DISTINCT FROM a.metadata->>'manifestSchemaVersion'
  OR m.metadata->>'buildTarget' IS DISTINCT FROM a.metadata->>'buildTarget' OR m.metadata->>'minRuntimeVersion' IS DISTINCT FROM a.metadata->>'minRuntimeVersion'
  OR m.metadata->'requiredCapabilities' IS DISTINCT FROM a.metadata->'requiredCapabilities' THEN RETURN jsonb_build_object('code','PACKAGE_METADATA_MISMATCH','status',409);END IF;
 IF rel.id IS NOT NULL AND (prov.validation_run_id IS DISTINCT FROM run.id OR prov.manifest_artifact_id IS DISTINCT FROM m.id OR rp.candidate_artifact_id IS DISTINCT FROM a.id
  OR rp.build_target IS DISTINCT FROM 'Android' OR rp.checksum_sha256 IS DISTINCT FROM a.sha256_hash OR rp.manifest_sha256 IS DISTINCT FROM m.sha256_hash OR rp.package_url IS DISTINCT FROM a.object_key OR rp.manifest_url IS DISTINCT FROM m.object_key)
  THEN RETURN jsonb_build_object('code','PLAYTEST_PACKAGE_MISMATCH','status',409);END IF;
 -- The package worker downloads the accepted Geometry at lease time. Geometry accepted after this attempt started (the shared IFC
 -- revision was processed again) means the package was built from other geometry: rebuild instead of trialling it.
 g:=accepted_geometry_attempt(v.revision_id);
 SELECT finished_at INTO g_done FROM processing_job_attempts WHERE id=g;
 IF g IS NOT NULL AND g_done>pa.started_at THEN RETURN jsonb_build_object('code','PLAYTEST_PACKAGE_STALE','status',409);END IF;
 RETURN jsonb_build_object('code','OK','jobId',j.id,'attemptId',pa.id,'artifactId',a.id,'manifestArtifactId',m.id,'validationRunId',run.id,
  'packageHash',a.sha256_hash,'manifestHash',m.sha256_hash,'buildTarget',a.metadata->>'buildTarget','releaseId',rel.id,'releaseStatus',rel.status::text);
END $$;

-- FE#325 prepares a saved version without packageSource. A version with any ReleasePackage build or a release is trialled on the
-- ReleasePackage (strict, no fallback to a PlaytestPackage); only a version that never had one keeps the legacy PlaytestPackage path.
CREATE FUNCTION playtest_default_source(p_version uuid) RETURNS text
LANGUAGE sql STABLE SET search_path=pg_catalog,public AS $$
 SELECT CASE WHEN EXISTS(SELECT 1 FROM scenario_versions v WHERE v.id=p_version AND (
   EXISTS(SELECT 1 FROM processing_jobs j WHERE j.scenario_version_id=v.id AND j.revision_id=v.revision_id AND j.kind='ReleasePackage')
   OR EXISTS(SELECT 1 FROM releases r WHERE r.scenario_version_id=v.id AND r.revision_id=v.revision_id)))
  THEN 'ReleasePackage' ELSE 'PlaytestPackage' END
$$;

-- Copied from PlaytestRuntime.sql; changes marked BE#259.
CREATE OR REPLACE FUNCTION playtest_lifecycle_gate(p_action text,p_actor uuid,p_family uuid,p_resource uuid,p_building uuid,p_input jsonb,p_key text) RETURNS jsonb
LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog,public AS $$
DECLARE actor users;b buildings;s scenarios;d scenario_drafts;v scenario_versions;a revision_artifacts;m revision_artifacts;vr validation_runs;
 session playtest_sessions;pin playtest_package_pins;rs playtest_runtime_state;receipt playtest_command_receipts;ent service_entitlements;h text;result jsonb;new_id uuid;stamp timestamptz;package jsonb;cand jsonb;src text;
BEGIN
 IF p_action NOT IN('Prepare','Start') THEN RETURN jsonb_build_object('code','PLAYTEST_ACTION_INVALID','status',400);END IF;
 IF p_key IS NULL OR length(p_key) NOT BETWEEN 1 AND 128 OR p_key ~ '[[:space:][:cntrl:]]' THEN RETURN jsonb_build_object('code','IDEMPOTENCY_KEY_REQUIRED','status',400);END IF;
 PERFORM pg_advisory_xact_lock_shared(hashtextextended('fire3d:identity-management',0));
 PERFORM pg_advisory_xact_lock(hashtextextended('fire3d:auth:'||p_actor,0));
 SELECT * INTO actor FROM users WHERE id=p_actor AND is_active AND deleted_at IS NULL AND (registration_expires_at IS NULL OR email_verified_at IS NOT NULL);
 IF actor.id IS NULL OR NOT fet3d_live_family(p_actor,p_family) THEN RETURN jsonb_build_object('code','UNAUTHORIZED','status',401);END IF;
 IF actor.role<>'OrganizationUser' THEN RETURN jsonb_build_object('code','FORBIDDEN','status',403);END IF;
 IF p_action='Prepare' THEN SELECT * INTO s FROM scenarios WHERE id=p_resource;SELECT * INTO b FROM buildings WHERE id=s.building_id;
 ELSE SELECT * INTO session FROM playtest_sessions WHERE id=p_resource AND created_by=p_actor;SELECT * INTO b FROM buildings WHERE id=session.building_id;END IF;
 IF b.id IS NULL OR b.organization_id IS DISTINCT FROM actor.organization_id OR NOT b.is_active OR b.deleted_at IS NOT NULL OR (p_building IS NOT NULL AND p_building<>b.id) OR NOT EXISTS(SELECT 1 FROM organizations WHERE id=b.organization_id AND is_active AND deleted_at IS NULL) THEN RETURN jsonb_build_object('code','NOT_FOUND','status',404);END IF;
 PERFORM pg_advisory_xact_lock(hashtextextended('fire3d:building:'||b.id,0));
 IF NOT EXISTS(SELECT 1 FROM buildings WHERE id=b.id AND is_active AND deleted_at IS NULL) THEN RETURN jsonb_build_object('code','NOT_FOUND','status',404);END IF;
 -- Time-based session checks must use current time after all potentially blocking locks.
 IF NOT fet3d_live_family(p_actor,p_family) THEN RETURN jsonb_build_object('code','UNAUTHORIZED','status',401);END IF;
 h:=fet3d_jsonb_payload_hash(jsonb_build_object('resource',p_resource,'family',p_family,'input',p_input));
 SELECT * INTO receipt FROM playtest_command_receipts WHERE actor_id=p_actor AND operation=p_action AND idempotency_key=p_key;
 IF receipt.result IS NOT NULL THEN
  IF receipt.input_hash<>h THEN RETURN jsonb_build_object('code','IDEMPOTENCY_KEY_CONFLICT','status',409);END IF;
  IF p_action='Start' AND (receipt.result->>'expiresAt')::timestamptz<=clock_timestamp() THEN RETURN jsonb_build_object('code','PLAYTEST_GRANT_EXPIRED','status',409);END IF;
  RETURN receipt.result;
 END IF;
 IF p_action='Prepare' THEN
  IF ((p_input->>'scenarioDraftId') IS NULL)=((p_input->>'scenarioVersionId') IS NULL) THEN RETURN jsonb_build_object('code','VALIDATION_ERROR','status',400,'errors',jsonb_build_object('scenarioVersionId',jsonb_build_array('Select exactly one draft or version.')));END IF;
  -- BE#259: PlaytestPackage (legacy builds) or the QA-passed ReleasePackage of a saved version; never a client package id.
  src:=p_input->>'packageSource';
  IF src NOT IN('PlaytestPackage','ReleasePackage') THEN RETURN jsonb_build_object('code','VALIDATION_ERROR','status',400,'errors',jsonb_build_object('packageSource',jsonb_build_array('Use PlaytestPackage or ReleasePackage.')));END IF;
  IF src='ReleasePackage' AND p_input->>'scenarioDraftId' IS NOT NULL THEN RETURN jsonb_build_object('code','VALIDATION_ERROR','status',400,'errors',jsonb_build_object('scenarioVersionId',jsonb_build_array('A ReleasePackage trial needs a saved scenarioVersionId.')));END IF;
  IF p_input->>'scenarioDraftId' IS NOT NULL THEN
   SELECT * INTO d FROM scenario_drafts WHERE id=(p_input->>'scenarioDraftId')::uuid AND scenario_id=s.id FOR SHARE;
   IF d.id IS NULL OR d.revision_id<>(p_input->>'revisionId')::uuid THEN RETURN jsonb_build_object('code','NOT_FOUND','status',404);END IF;
   SELECT * INTO v FROM scenario_versions WHERE scenario_id=s.id AND revision_id=d.revision_id AND state_snapshot=d.state AND scenario_hash=fet3d_jsonb_payload_hash(d.state) ORDER BY version_number DESC LIMIT 1;
   IF v.id IS NULL THEN RETURN jsonb_build_object('code','DRAFT_SNAPSHOT_REQUIRED','status',409);END IF;
  ELSE SELECT * INTO v FROM scenario_versions WHERE id=(p_input->>'scenarioVersionId')::uuid AND scenario_id=s.id AND revision_id=(p_input->>'revisionId')::uuid;END IF;
  IF v.id IS NULL OR v.state_snapshot IS NULL THEN RETURN jsonb_build_object('code','NOT_FOUND','status',404);END IF;
  IF src IS NULL THEN src:=CASE WHEN d.id IS NOT NULL THEN 'PlaytestPackage' ELSE playtest_default_source(v.id) END;END IF;
  IF src='ReleasePackage' THEN
   cand:=playtest_release_candidate(v.id);
   IF cand->>'code'<>'OK' THEN RETURN cand;END IF;
   SELECT * INTO a FROM revision_artifacts WHERE id=(cand->>'artifactId')::uuid;
   SELECT * INTO vr FROM validation_runs WHERE id=(cand->>'validationRunId')::uuid;
   SELECT * INTO m FROM revision_artifacts WHERE id=(cand->>'manifestArtifactId')::uuid;
  ELSE
  SELECT art.* INTO a FROM revision_artifacts art JOIN validation_runs run ON run.candidate_artifact_id=art.id
   JOIN processing_jobs j ON j.id=art.job_id AND j.current_attempt_id=art.attempt_id JOIN processing_job_attempts pa ON pa.id=art.attempt_id
   WHERE j.scenario_version_id=v.id AND j.revision_id=v.revision_id AND j.kind='PlaytestPackage' AND j.status='Succeeded' AND pa.status='Succeeded'
   AND art.artifact_type='unity_package' AND art.is_runtime_ready AND run.processing_attempt_id=pa.id AND run.scenario_version_id=v.id AND run.scenario_hash=v.scenario_hash AND run.outcome='Passed'
   AND NOT EXISTS(SELECT 1 FROM revision_issues WHERE validation_run_id=run.id AND severity IN('Error','Critical')) ORDER BY art.created_at DESC,art.id LIMIT 1;
  SELECT * INTO vr FROM validation_runs WHERE candidate_artifact_id=a.id AND processing_attempt_id=a.attempt_id AND scenario_version_id=v.id ORDER BY created_at DESC,id LIMIT 1;
  IF a.id IS NULL THEN RETURN jsonb_build_object('code','PLAYTEST_PACKAGE_REQUIRED','status',409);END IF;
  SELECT * INTO m FROM revision_artifacts WHERE job_id=a.job_id AND attempt_id=a.attempt_id AND artifact_type='manifest' AND is_runtime_ready;
  END IF;
  IF m.id IS NULL THEN RETURN jsonb_build_object('code','PLAYTEST_PACKAGE_REQUIRED','status',409);END IF;
  IF (jsonb_typeof(a.metadata->'protocolVersion')='string' AND length(a.metadata->>'protocolVersion') BETWEEN 1 AND 50
   AND jsonb_typeof(a.metadata->'manifestSchemaVersion')='string' AND length(a.metadata->>'manifestSchemaVersion') BETWEEN 1 AND 50
   AND jsonb_typeof(a.metadata->'buildTarget')='string' AND length(a.metadata->>'buildTarget') BETWEEN 1 AND 100
   AND jsonb_typeof(a.metadata->'minRuntimeVersion')='string' AND length(a.metadata->>'minRuntimeVersion')<=50
   AND a.metadata->>'minRuntimeVersion' ~ '^(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)$'
   AND jsonb_typeof(a.metadata->'requiredCapabilities')='array') IS NOT TRUE THEN RETURN jsonb_build_object('code','PACKAGE_METADATA_MISMATCH','status',409);END IF;
  IF EXISTS(SELECT 1 FROM jsonb_array_elements(a.metadata->'requiredCapabilities') cap WHERE jsonb_typeof(cap)<>'string') THEN RETURN jsonb_build_object('code','PACKAGE_METADATA_MISMATCH','status',409);END IF;
  IF m.metadata->>'protocolVersion' IS DISTINCT FROM a.metadata->>'protocolVersion' OR m.metadata->>'manifestSchemaVersion' IS DISTINCT FROM a.metadata->>'manifestSchemaVersion' OR m.metadata->>'buildTarget' IS DISTINCT FROM a.metadata->>'buildTarget' OR m.metadata->>'minRuntimeVersion' IS DISTINCT FROM a.metadata->>'minRuntimeVersion' OR m.metadata->'requiredCapabilities' IS DISTINCT FROM a.metadata->'requiredCapabilities' THEN RETURN jsonb_build_object('code','PACKAGE_METADATA_MISMATCH','status',409);END IF;
  IF (p_input->>'packageHash' IS NOT NULL AND lower(p_input->>'packageHash')<>a.sha256_hash) OR (p_input->>'protocolVersion' IS NOT NULL AND p_input->>'protocolVersion'<>a.metadata->>'protocolVersion') OR (p_input->>'manifestSchemaVersion' IS NOT NULL AND p_input->>'manifestSchemaVersion'<>a.metadata->>'manifestSchemaVersion') THEN RETURN jsonb_build_object('code','PACKAGE_METADATA_MISMATCH','status',409);END IF;
  package:=jsonb_build_object('metadata',a.metadata,'packageHash',a.sha256_hash,'manifestHash',m.sha256_hash,'packageKey',a.object_key,'manifestKey',m.object_key,'buildTarget',a.metadata->>'buildTarget');
  new_id:=gen_random_uuid();INSERT INTO playtest_sessions(id,organization_id,building_id,revision_id,scenario_draft_id,scenario_version_id,created_by,package_hash,protocol_version,manifest_schema_version,prepare_idempotency_key,status,created_at)
   VALUES(new_id,b.organization_id,b.id,v.revision_id,d.id,v.id,p_actor,a.sha256_hash,a.metadata->>'protocolVersion',a.metadata->>'manifestSchemaVersion','prepare:'||p_actor||':'||p_key,'Created',now());
  INSERT INTO playtest_package_pins(playtest_id,artifact_id,manifest_artifact_id,validation_run_id,attempt_id,prepared_family,snapshot,package_kind) VALUES(new_id,a.id,m.id,vr.id,a.attempt_id,p_family,package,src);
  INSERT INTO playtest_runtime_state(playtest_id) VALUES(new_id);
  result:=jsonb_build_object('code','OK','id',new_id,'scenarioVersionId',v.id,'artifactId',a.id,'validationRunId',vr.id,'packageHash',a.sha256_hash,'manifestHash',m.sha256_hash,'buildTarget',a.metadata->>'buildTarget','packageSource',src);
 ELSE
  SELECT * INTO session FROM playtest_sessions WHERE id=p_resource AND created_by=p_actor FOR UPDATE;
  SELECT * INTO pin FROM playtest_package_pins WHERE playtest_id=session.id FOR UPDATE;
  SELECT * INTO rs FROM playtest_runtime_state WHERE playtest_id=session.id FOR UPDATE;
  -- The launching session is the Mobile family bound by handoff, otherwise the preparing family.
  IF pin.playtest_id IS NULL OR rs.playtest_id IS NULL OR COALESCE(rs.bound_family,pin.prepared_family)<>p_family THEN RETURN jsonb_build_object('code','PLAYTEST_SESSION_MISMATCH','status',409);END IF;
  IF session.status<>'Created' THEN RETURN jsonb_build_object('code','PLAYTEST_ALREADY_STARTED','status',409);END IF;
  IF package_runtime_compatible(pin.snapshot->'metadata',p_input->>'runtimeVersion') IS NOT TRUE THEN RETURN jsonb_build_object('code','RUNTIME_INCOMPATIBLE','status',409);END IF;
  IF NOT EXISTS(SELECT 1 FROM processing_job_attempts pa JOIN processing_jobs j ON j.id=pa.processing_job_id AND j.current_attempt_id=pa.id JOIN revision_artifacts accepted_art ON accepted_art.id=pin.artifact_id AND accepted_art.attempt_id=pa.id WHERE pa.id=pin.attempt_id AND pa.status='Succeeded' AND j.status='Succeeded' AND accepted_art.is_runtime_ready) THEN RETURN jsonb_build_object('code','PLAYTEST_PACKAGE_REQUIRED','status',409);END IF;
  -- BE#259: a ReleasePackage pin must still be the version's trial candidate (QA, release, geometry, hashes) before any Trial unit is used.
  IF pin.package_kind='ReleasePackage' THEN
   cand:=playtest_release_candidate(session.scenario_version_id);
   IF cand->>'code'<>'OK' THEN RETURN jsonb_build_object('code',cand->>'code','status',(cand->>'status')::int);END IF;
   IF (cand->>'artifactId')::uuid<>pin.artifact_id OR (cand->>'manifestArtifactId')::uuid<>pin.manifest_artifact_id OR (cand->>'validationRunId')::uuid<>pin.validation_run_id
    THEN RETURN jsonb_build_object('code','PLAYTEST_PACKAGE_STALE','status',409);END IF;
  END IF;
  stamp:=clock_timestamp();
  SELECT e.* INTO ent FROM service_entitlements e WHERE e.organization_id=b.organization_id AND e.building_id=b.id AND e.starts_at<=stamp AND e.ends_at>stamp AND
   ((e.status='Active' AND EXISTS(SELECT 1 FROM payment_transactions tx JOIN payos_payment_requests pr ON pr.id=tx.payment_request_id JOIN quotations q ON q.id=pr.quotation_id WHERE tx.id=e.payment_transaction_id AND tx.status='Applied' AND q.billing_purpose='BuildingService' AND q.organization_id=b.organization_id)) OR (e.status='Trial' AND e.playtest_units_used<e.playtest_units_granted))
   ORDER BY CASE WHEN e.status='Active' THEN 0 ELSE 1 END,e.ends_at DESC,e.id LIMIT 1 FOR UPDATE;
  IF NOT fet3d_live_family(p_actor,p_family) THEN RETURN jsonb_build_object('code','UNAUTHORIZED','status',401);END IF;
  IF ent.id IS NULL OR ent.ends_at<=clock_timestamp() THEN RETURN jsonb_build_object('code','PLAYTEST_ENTITLEMENT_REQUIRED','status',409);END IF;
  stamp:=clock_timestamp(); -- Issue the full five-minute grant only after entitlement locking completes.
  IF ent.status='Trial' THEN UPDATE service_entitlements SET playtest_units_used=playtest_units_used+1 WHERE id=ent.id;END IF;
  UPDATE playtest_sessions SET service_entitlement_id=ent.id,status='Launching',started_at=stamp,runtime_version=p_input->>'runtimeVersion',start_idempotency_key='start:'||p_actor||':'||p_key WHERE id=session.id;
  UPDATE playtest_package_pins SET started_family=p_family,grant_issued_at=stamp,grant_expires_at=stamp+interval '5 minutes' WHERE playtest_id=session.id;
  UPDATE playtest_runtime_state SET grant_generation=1,grant_issued_at=stamp,grant_expires_at=stamp+interval '5 minutes' WHERE playtest_id=session.id;
  UPDATE playtest_handoffs SET revoked_at=stamp,code_ciphertext=NULL WHERE playtest_id=session.id AND revoked_at IS NULL AND redeemed_at IS NULL;
  result:=jsonb_build_object('code','OK','playtestId',session.id,'actorId',p_actor,'familyId',p_family,'scenarioVersionId',session.scenario_version_id,'artifactId',pin.artifact_id,'validationRunId',pin.validation_run_id,'packageHash',pin.snapshot->>'packageHash','manifestHash',pin.snapshot->>'manifestHash','buildTarget',pin.snapshot->>'buildTarget','packageKey',pin.snapshot->>'packageKey','manifestKey',pin.snapshot->>'manifestKey','protocolVersion',session.protocol_version,'manifestSchemaVersion',session.manifest_schema_version,'runtimeVersion',p_input->>'runtimeVersion','issuedAt',stamp,'expiresAt',stamp+interval '5 minutes','generation',1,'packageSource',pin.package_kind);
 END IF;
 INSERT INTO playtest_command_receipts(actor_id,operation,idempotency_key,input_hash,result) VALUES(p_actor,p_action,p_key,h,result);
 INSERT INTO audit_logs(id,user_id,organization_id,actor_type,action,target_entity,target_id,correlation_id,new_values,created_at) VALUES(gen_random_uuid(),p_actor,b.organization_id,'User','Create','PlaytestSession',CASE WHEN p_action='Prepare' THEN new_id ELSE session.id END,gen_random_uuid(),jsonb_build_object('operation',p_action,'scenarioVersionId',CASE WHEN p_action='Prepare' THEN v.id ELSE session.scenario_version_id END,
  'packageSource',CASE WHEN p_action='Prepare' THEN src ELSE pin.package_kind END,'artifactId',CASE WHEN p_action='Prepare' THEN a.id ELSE pin.artifact_id END,
  'packageHash',CASE WHEN p_action='Prepare' THEN a.sha256_hash ELSE pin.snapshot->>'packageHash' END),now());
 RETURN result;
END $$;

-- Copied from PlaytestStateFlags.sql; adds package.packageSource.
CREATE OR REPLACE FUNCTION playtest_state(p_id uuid,p_family uuid) RETURNS jsonb LANGUAGE sql STABLE SECURITY DEFINER SET search_path=pg_catalog,public AS $$
 SELECT jsonb_build_object('id',s.id,'buildingId',s.building_id,'revisionId',s.revision_id,'scenarioVersionId',s.scenario_version_id,
  'status',s.status,'createdAt',s.created_at,'startedAt',s.started_at,'endedAt',s.ended_at,'runtimeVersion',s.runtime_version,
  'package',jsonb_build_object('artifactId',p.artifact_id,'manifestArtifactId',p.manifest_artifact_id,'validationRunId',p.validation_run_id,
    'packageHash',p.snapshot->>'packageHash','manifestHash',p.snapshot->>'manifestHash','buildTarget',p.snapshot->>'buildTarget',
    'protocolVersion',s.protocol_version,'manifestSchemaVersion',s.manifest_schema_version,'packageSource',p.package_kind),
  'grant',CASE WHEN r.grant_generation>0 THEN jsonb_build_object('generation',r.grant_generation,'issuedAt',r.grant_issued_at,'expiresAt',r.grant_expires_at) END,
  'launchedAt',r.launched_at,'lastHeartbeatAt',r.last_heartbeat_at,
  'acknowledgedSequence',COALESCE((SELECT max(sequence) FROM (SELECT sequence,row_number() OVER(ORDER BY sequence) n FROM playtest_events WHERE playtest_id=s.id) x WHERE sequence=n),0),
  'boundToMobile',r.bound_family IS NOT NULL,
  'launchSession',COALESCE(CASE WHEN s.status='Created' THEN COALESCE(r.bound_family,p.prepared_family)=p_family ELSE p.started_family=p_family END,false),
  'openHandoffExpiresAt',(SELECT max(h.expires_at) FROM playtest_handoffs h WHERE h.playtest_id=s.id AND h.redeemed_at IS NULL AND h.revoked_at IS NULL AND h.expires_at>clock_timestamp()),
  -- Rotation revokes older codes, so a tab can compare its own handoffId with the current open one.
  'openHandoffId',(SELECT h.id FROM playtest_handoffs h WHERE h.playtest_id=s.id AND h.redeemed_at IS NULL AND h.revoked_at IS NULL AND h.expires_at>clock_timestamp() ORDER BY h.created_at DESC,h.id LIMIT 1),
  'recovery',jsonb_build_object(
    'canStart',COALESCE(s.status='Created' AND COALESCE(r.bound_family,p.prepared_family)=p_family,false),
    'canReissueGrant',COALESCE(s.status='Launching' AND p.started_family=p_family,false),
    'canSync',COALESCE(s.status='Running' AND p.started_family=p_family,false),
    'canCancel',s.status IN('Created','Launching','Running'),
    -- The handoff gate accepts a new code until start; redeeming it moves the binding to the new Mobile session.
    'canIssueHandoff',s.status='Created'),
  'completion',r.completion,
  -- BE#120: events the pinned runtime does not declare (or whose payload fails its schema) are stored with rejection_code and never
  -- scored; the Web shows them so the author can fix the capability or payload. Newest 20 by sequence.
  'rejectedEvents',jsonb_build_object(
    'total',(SELECT count(*) FROM playtest_events e WHERE e.playtest_id=s.id AND e.rejection_code IS NOT NULL),
    'byCode',jsonb_build_object(
      'EVENT_TYPE_UNSUPPORTED',(SELECT count(*) FROM playtest_events e WHERE e.playtest_id=s.id AND e.rejection_code='EVENT_TYPE_UNSUPPORTED'),
      'EVENT_PAYLOAD_INVALID',(SELECT count(*) FROM playtest_events e WHERE e.playtest_id=s.id AND e.rejection_code='EVENT_PAYLOAD_INVALID')),
    'recent',COALESCE((SELECT jsonb_agg(jsonb_build_object('eventId',x.event_id,'sequence',x.sequence,'type',x.event_type,'code',x.rejection_code,'receivedAt',x.received_at) ORDER BY x.sequence DESC)
      FROM (SELECT e.event_id,e.sequence,e.event_type,e.rejection_code,e.received_at FROM playtest_events e WHERE e.playtest_id=s.id AND e.rejection_code IS NOT NULL
        ORDER BY e.sequence DESC LIMIT 20) x),'[]'::jsonb)))
 FROM playtest_sessions s JOIN playtest_package_pins p ON p.playtest_id=s.id JOIN playtest_runtime_state r ON r.playtest_id=s.id WHERE s.id=p_id
$$;

-- Copied from TrainingEventAllowList.sql; reissue returns the source of the already pinned package (BE#259).
CREATE OR REPLACE FUNCTION playtest_runtime_gate(p_action text,p_actor uuid,p_family uuid,p_playtest uuid,p_input jsonb,p_key text) RETURNS jsonb
LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog,public AS $$
DECLARE actor users;b buildings;session playtest_sessions;pin playtest_package_pins;rs playtest_runtime_state;ho playtest_handoffs;receipt playtest_command_receipts;
 ent service_entitlements;h text;result jsonb;stamp timestamptz;e jsonb;n bigint;accepted jsonb:='[]';duplicates jsonb:='[]';conflicts jsonb:='[]';missing jsonb;ack bigint;existing playtest_events;rejected text;
BEGIN
 IF p_action NOT IN('Get','Handoff','Redeem','Reissue','Launched','Heartbeat','Events','Complete','Cancel') THEN RETURN jsonb_build_object('code','PLAYTEST_ACTION_INVALID','status',400);END IF;
 IF p_action IN('Handoff','Reissue','Complete','Cancel') AND (p_key IS NULL OR length(p_key) NOT BETWEEN 1 AND 128 OR p_key ~ '[[:space:][:cntrl:]]') THEN RETURN jsonb_build_object('code','IDEMPOTENCY_KEY_REQUIRED','status',400);END IF;
 PERFORM pg_advisory_xact_lock_shared(hashtextextended('fire3d:identity-management',0));
 SELECT * INTO actor FROM users WHERE id=p_actor AND is_active AND deleted_at IS NULL AND (registration_expires_at IS NULL OR email_verified_at IS NOT NULL);
 IF actor.id IS NULL OR NOT fet3d_live_family(p_actor,p_family) THEN RETURN jsonb_build_object('code','UNAUTHORIZED','status',401);END IF;
 IF actor.role<>'OrganizationUser' THEN RETURN jsonb_build_object('code','FORBIDDEN','status',403);END IF;
 IF p_action='Redeem' THEN
  IF p_input->>'codeHash' IS NULL OR p_input->>'codeHash' !~ '^[0-9a-f]{64}$' THEN RETURN jsonb_build_object('code','PLAYTEST_HANDOFF_INVALID','status',404);END IF;
  SELECT * INTO ho FROM playtest_handoffs WHERE code_hash=p_input->>'codeHash';
  -- Another user's code is indistinguishable from an unknown code.
  IF ho.id IS NULL OR ho.created_by<>p_actor THEN RETURN jsonb_build_object('code','PLAYTEST_HANDOFF_INVALID','status',404);END IF;
  p_playtest:=ho.playtest_id;
 END IF;
 SELECT * INTO session FROM playtest_sessions WHERE id=p_playtest AND created_by=p_actor;
 SELECT * INTO b FROM buildings WHERE id=session.building_id;
 IF session.id IS NULL OR b.id IS NULL OR b.organization_id IS DISTINCT FROM actor.organization_id OR NOT b.is_active OR b.deleted_at IS NOT NULL
  OR NOT EXISTS(SELECT 1 FROM organizations WHERE id=b.organization_id AND is_active AND deleted_at IS NULL) THEN RETURN jsonb_build_object('code','NOT_FOUND','status',404);END IF;
 IF p_action='Get' THEN RETURN jsonb_build_object('code','OK','result',playtest_state(session.id,p_family));END IF;
 -- Serialise every mutation of one playtest (complete/cancel races, redeem races, grant generations).
 SELECT * INTO session FROM playtest_sessions WHERE id=session.id FOR UPDATE;
 SELECT * INTO pin FROM playtest_package_pins WHERE playtest_id=session.id;
 SELECT * INTO rs FROM playtest_runtime_state WHERE playtest_id=session.id FOR UPDATE;
 IF pin.playtest_id IS NULL OR rs.playtest_id IS NULL THEN RETURN jsonb_build_object('code','PLAYTEST_SESSION_MISMATCH','status',409);END IF;
 -- Same lock order as handoff rotation, cancel and start: playtest row first, then its handoff row.
 IF p_action='Redeem' THEN SELECT * INTO ho FROM playtest_handoffs WHERE id=ho.id FOR UPDATE;END IF;
 IF NOT fet3d_live_family(p_actor,p_family) THEN RETURN jsonb_build_object('code','UNAUTHORIZED','status',401);END IF;
 stamp:=clock_timestamp();
 IF p_key IS NOT NULL AND p_action IN('Handoff','Reissue','Complete','Cancel') THEN
  -- Receipts bind actor/operation/resource/canonical input; the session family is checked live, not hashed.
  h:=fet3d_jsonb_payload_hash(jsonb_build_object('resource',session.id,'input',p_input-'codeHash'-'codeCiphertext'));
  SELECT * INTO receipt FROM playtest_command_receipts WHERE actor_id=p_actor AND operation=p_action AND idempotency_key=p_key;
  IF receipt.result IS NOT NULL THEN
   IF receipt.input_hash<>h THEN RETURN jsonb_build_object('code','IDEMPOTENCY_KEY_CONFLICT','status',409);END IF;
   IF p_action IN('Reissue','Complete') AND pin.started_family IS DISTINCT FROM p_family THEN RETURN jsonb_build_object('code','PLAYTEST_SESSION_MISMATCH','status',409);END IF;
   IF p_action='Handoff' THEN
    SELECT * INTO ho FROM playtest_handoffs WHERE id=(receipt.result->>'handoffId')::uuid;
    -- Only the issuing session may see the code again.
    IF ho.issuing_family IS DISTINCT FROM p_family THEN RETURN jsonb_build_object('code','PLAYTEST_SESSION_MISMATCH','status',409);END IF;
    IF ho.revoked_at IS NOT NULL OR ho.redeemed_at IS NOT NULL OR ho.expires_at<=stamp OR ho.code_ciphertext IS NULL THEN RETURN jsonb_build_object('code','PLAYTEST_HANDOFF_EXPIRED','status',409);END IF;
    RETURN receipt.result||jsonb_build_object('codeCiphertext',encode(ho.code_ciphertext,'base64'));
   END IF;
   IF p_action='Reissue' AND ((receipt.result->>'expiresAt')::timestamptz<=stamp OR rs.grant_generation<>(receipt.result->>'generation')::int) THEN RETURN jsonb_build_object('code','PLAYTEST_GRANT_EXPIRED','status',409);END IF;
   RETURN receipt.result;
  END IF;
 END IF;
 IF p_action='Handoff' THEN
  IF session.status<>'Created' THEN RETURN jsonb_build_object('code','PLAYTEST_ALREADY_STARTED','status',409);END IF;
  IF p_input->>'codeHash' !~ '^[0-9a-f]{64}$' OR p_input->>'codeCiphertext' IS NULL THEN RETURN jsonb_build_object('code','VALIDATION_ERROR','status',400);END IF;
  -- Rotation: a new code invalidates every open code of this playtest.
  UPDATE playtest_handoffs SET revoked_at=stamp,code_ciphertext=NULL WHERE playtest_id=session.id AND revoked_at IS NULL AND redeemed_at IS NULL;
  INSERT INTO playtest_handoffs(id,playtest_id,code_hash,code_ciphertext,issuing_family,created_by,created_at,expires_at)
   VALUES(gen_random_uuid(),session.id,p_input->>'codeHash',decode(p_input->>'codeCiphertext','base64'),p_family,p_actor,stamp,stamp+interval '5 minutes') RETURNING * INTO ho;
  result:=jsonb_build_object('code','OK','handoffId',ho.id,'playtestId',session.id,'expiresAt',ho.expires_at);
 ELSIF p_action='Redeem' THEN
  IF ho.redeemed_at IS NOT NULL THEN
   -- Replay for the same Mobile session only; a code never transfers to a second session.
   IF ho.redeemed_family=p_family AND rs.bound_family=p_family THEN RETURN jsonb_build_object('code','OK','result',playtest_state(session.id,p_family));END IF;
   RETURN jsonb_build_object('code','PLAYTEST_HANDOFF_USED','status',409);
  END IF;
  IF ho.revoked_at IS NOT NULL THEN RETURN jsonb_build_object('code','PLAYTEST_HANDOFF_REVOKED','status',409);END IF;
  IF ho.expires_at<=stamp THEN RETURN jsonb_build_object('code','PLAYTEST_HANDOFF_EXPIRED','status',409);END IF;
  IF session.status<>'Created' THEN RETURN jsonb_build_object('code','PLAYTEST_ALREADY_STARTED','status',409);END IF;
  IF NOT fet3d_live_family(p_actor,ho.issuing_family) THEN RETURN jsonb_build_object('code','PLAYTEST_HANDOFF_ISSUER_INVALID','status',409);END IF;
  UPDATE playtest_handoffs SET redeemed_at=stamp,redeemed_family=p_family,code_ciphertext=NULL WHERE id=ho.id;
  UPDATE playtest_handoffs SET revoked_at=stamp,code_ciphertext=NULL WHERE playtest_id=session.id AND id<>ho.id AND revoked_at IS NULL AND redeemed_at IS NULL;
  UPDATE playtest_runtime_state SET bound_family=p_family,bound_at=stamp WHERE playtest_id=session.id;
  INSERT INTO audit_logs(id,user_id,organization_id,actor_type,action,target_entity,target_id,correlation_id,new_values,created_at) VALUES(gen_random_uuid(),p_actor,b.organization_id,'User','Update','PlaytestSession',session.id,gen_random_uuid(),jsonb_build_object('operation','RedeemHandoff','handoffId',ho.id),now());
  RETURN jsonb_build_object('code','OK','result',playtest_state(session.id,p_family));
 ELSIF p_action='Reissue' THEN
  IF session.status<>'Launching' THEN RETURN jsonb_build_object('code',CASE WHEN session.status='Created' THEN 'PLAYTEST_NOT_STARTED' ELSE 'PLAYTEST_ALREADY_LAUNCHED' END,'status',409);END IF;
  IF pin.started_family<>p_family THEN RETURN jsonb_build_object('code','PLAYTEST_SESSION_MISMATCH','status',409);END IF;
  IF package_runtime_compatible(pin.snapshot->'metadata',session.runtime_version) IS NOT TRUE THEN RETURN jsonb_build_object('code','RUNTIME_INCOMPATIBLE','status',409);END IF;
  IF NOT EXISTS(SELECT 1 FROM processing_job_attempts pa JOIN processing_jobs j ON j.id=pa.processing_job_id AND j.current_attempt_id=pa.id JOIN revision_artifacts art ON art.id=pin.artifact_id AND art.attempt_id=pa.id WHERE pa.id=pin.attempt_id AND pa.status='Succeeded' AND j.status='Succeeded' AND art.is_runtime_ready) THEN RETURN jsonb_build_object('code','PLAYTEST_PACKAGE_REQUIRED','status',409);END IF;
  -- Same entitlement condition as start, without consuming another Trial unit.
  SELECT * INTO ent FROM service_entitlements WHERE id=session.service_entitlement_id AND organization_id=b.organization_id AND building_id=b.id AND status IN('Active','Trial') AND starts_at<=stamp AND ends_at>stamp;
  IF ent.id IS NULL THEN RETURN jsonb_build_object('code','PLAYTEST_ENTITLEMENT_REQUIRED','status',409);END IF;
  stamp:=clock_timestamp();
  UPDATE playtest_runtime_state SET grant_generation=grant_generation+1,grant_issued_at=stamp,grant_expires_at=stamp+interval '5 minutes' WHERE playtest_id=session.id RETURNING * INTO rs;
  result:=jsonb_build_object('code','OK','playtestId',session.id,'actorId',p_actor,'familyId',p_family,'scenarioVersionId',session.scenario_version_id,'artifactId',pin.artifact_id,'validationRunId',pin.validation_run_id,'packageHash',pin.snapshot->>'packageHash','manifestHash',pin.snapshot->>'manifestHash','buildTarget',pin.snapshot->>'buildTarget','packageKey',pin.snapshot->>'packageKey','manifestKey',pin.snapshot->>'manifestKey','protocolVersion',session.protocol_version,'manifestSchemaVersion',session.manifest_schema_version,'runtimeVersion',session.runtime_version,'issuedAt',stamp,'expiresAt',stamp+interval '5 minutes','generation',rs.grant_generation,'packageSource',pin.package_kind);
 ELSIF p_action='Launched' THEN
  IF pin.started_family IS DISTINCT FROM p_family THEN RETURN jsonb_build_object('code','PLAYTEST_SESSION_MISMATCH','status',409);END IF;
  IF session.status='Running' AND rs.launched_generation=(p_input->>'generation')::int THEN RETURN jsonb_build_object('code','OK','result',playtest_state(session.id,p_family));END IF;
  IF session.status<>'Launching' THEN RETURN jsonb_build_object('code',CASE WHEN session.status='Created' THEN 'PLAYTEST_NOT_STARTED' ELSE 'PLAYTEST_NOT_LAUNCHING' END,'status',409);END IF;
  IF jsonb_typeof(p_input->'generation') IS DISTINCT FROM 'number' OR (p_input->>'generation')::int<>rs.grant_generation THEN RETURN jsonb_build_object('code','PLAYTEST_GRANT_STALE','status',409);END IF;
  IF rs.grant_expires_at<=stamp THEN RETURN jsonb_build_object('code','PLAYTEST_GRANT_EXPIRED','status',409);END IF;
  UPDATE playtest_sessions SET status='Running' WHERE id=session.id;
  UPDATE playtest_runtime_state SET launched_generation=rs.grant_generation,launched_at=stamp,last_heartbeat_at=stamp WHERE playtest_id=session.id;
  INSERT INTO audit_logs(id,user_id,organization_id,actor_type,action,target_entity,target_id,correlation_id,new_values,created_at) VALUES(gen_random_uuid(),p_actor,b.organization_id,'User','Update','PlaytestSession',session.id,gen_random_uuid(),jsonb_build_object('operation','Launched','generation',rs.grant_generation),now());
  RETURN jsonb_build_object('code','OK','result',playtest_state(session.id,p_family));
 ELSIF p_action IN('Heartbeat','Events','Complete') THEN
  -- After launch only the launching session may sync; a started playtest never moves to another device.
  IF pin.started_family IS DISTINCT FROM p_family THEN RETURN jsonb_build_object('code','PLAYTEST_SESSION_MISMATCH','status',409);END IF;
  IF rs.terminal_status IS NOT NULL AND p_action<>'Complete' THEN RETURN jsonb_build_object('code','PLAYTEST_TERMINAL','status',409,'terminalStatus',rs.terminal_status);END IF;
  IF rs.terminal_status='Cancelled' THEN RETURN jsonb_build_object('code','PLAYTEST_TERMINAL','status',409,'terminalStatus',rs.terminal_status);END IF;
  IF rs.terminal_status IS NULL AND session.status<>'Running' THEN RETURN jsonb_build_object('code','PLAYTEST_NOT_LAUNCHED','status',409);END IF;
  IF p_action='Heartbeat' THEN
   UPDATE playtest_runtime_state SET last_heartbeat_at=stamp WHERE playtest_id=session.id;
   RETURN jsonb_build_object('code','OK','result',jsonb_build_object('serverTime',stamp,'status',session.status));
  ELSIF p_action='Events' THEN
   IF jsonb_typeof(p_input->'events') IS DISTINCT FROM 'array' OR jsonb_array_length(p_input->'events') NOT BETWEEN 1 AND 500 THEN RETURN jsonb_build_object('code','VALIDATION_ERROR','status',422);END IF;
   FOR e IN SELECT value FROM jsonb_array_elements(p_input->'events') LOOP
    IF e->>'eventId' !~ '^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$' OR jsonb_typeof(e->'sequence') IS DISTINCT FROM 'number' OR (e->>'sequence') !~ '^[1-9][0-9]{0,17}$'
     OR NULLIF(e->>'schemaVersion','') IS NULL OR length(e->>'schemaVersion')>32 OR NULLIF(e->>'type','') IS NULL OR length(e->>'type')>100 OR jsonb_typeof(e->'payload') IS DISTINCT FROM 'object'
     OR (e ? 'occurredAt' AND jsonb_typeof(e->'occurredAt') IS DISTINCT FROM 'string') THEN RETURN jsonb_build_object('code','VALIDATION_ERROR','status',422);END IF;
   END LOOP;
   FOR e IN SELECT value FROM jsonb_array_elements(p_input->'events') LOOP
    h:=fet3d_jsonb_payload_hash(e-'receivedAt');
    SELECT * INTO existing FROM playtest_events WHERE playtest_id=session.id AND event_id=(e->>'eventId')::uuid;
    IF existing.event_id IS NOT NULL THEN
     IF existing.payload_hash<>h THEN conflicts:=conflicts||jsonb_build_object('eventId',e->>'eventId','code','EVENT_HASH_CONFLICT');
     ELSIF existing.rejection_code IS NOT NULL THEN conflicts:=conflicts||jsonb_build_object('eventId',e->>'eventId','code',existing.rejection_code);
     ELSE duplicates:=duplicates||to_jsonb(e->>'eventId');END IF;
    ELSIF EXISTS(SELECT 1 FROM playtest_events WHERE playtest_id=session.id AND sequence=(e->>'sequence')::bigint) THEN
     conflicts:=conflicts||jsonb_build_object('eventId',e->>'eventId','code','EVENT_SEQUENCE_CONFLICT');
    ELSE
     rejected:=training_event_rejection(session.runtime_version,e->>'type',e->'payload');
     INSERT INTO playtest_events(playtest_id,event_id,sequence,schema_version,event_type,occurred_at,payload,payload_hash,received_at,rejection_code)
      VALUES(session.id,(e->>'eventId')::uuid,(e->>'sequence')::bigint,e->>'schemaVersion',e->>'type',(e->>'occurredAt')::timestamptz,e->'payload',h,stamp,rejected);
     IF rejected IS NULL THEN accepted:=accepted||to_jsonb(e->>'eventId');ELSE conflicts:=conflicts||jsonb_build_object('eventId',e->>'eventId','code',rejected);END IF;
    END IF;
   END LOOP;
   SELECT COALESCE(max(sequence),0) INTO ack FROM (SELECT sequence,row_number() OVER(ORDER BY sequence) rn FROM playtest_events WHERE playtest_id=session.id) x WHERE sequence=rn;
   SELECT COALESCE(jsonb_agg(jsonb_build_object('from',gap_start,'to',gap_end) ORDER BY gap_start),'[]') INTO missing FROM (
    SELECT COALESCE(lag(sequence) OVER(ORDER BY sequence),0)+1 gap_start,sequence-1 gap_end FROM playtest_events WHERE playtest_id=session.id) g WHERE gap_end>=gap_start;
   RETURN jsonb_build_object('code','OK','result',jsonb_build_object('accepted',accepted,'duplicates',duplicates,'conflicts',conflicts,'acknowledgedSequence',ack,'missingRanges',missing));
  ELSE
   IF rs.terminal_status='Completed' THEN RETURN jsonb_build_object('code','PLAYTEST_TERMINAL','status',409,'terminalStatus',rs.terminal_status);END IF;
   IF jsonb_typeof(p_input->'lastEventSequence') IS DISTINCT FROM 'number' OR (p_input->>'lastEventSequence') !~ '^[0-9]{1,18}$' OR (p_input ? 'summary' AND jsonb_typeof(p_input->'summary') IS DISTINCT FROM 'object') THEN RETURN jsonb_build_object('code','VALIDATION_ERROR','status',422);END IF;
   SELECT count(*) INTO n FROM playtest_events WHERE playtest_id=session.id AND sequence<=(p_input->>'lastEventSequence')::bigint;
   IF n<>(p_input->>'lastEventSequence')::bigint THEN
    SELECT COALESCE(max(sequence),0) INTO ack FROM (SELECT sequence,row_number() OVER(ORDER BY sequence) rn FROM playtest_events WHERE playtest_id=session.id) x WHERE sequence=rn;
    RETURN jsonb_build_object('code','PLAYTEST_EVENTS_INCOMPLETE','status',409,'acknowledgedSequence',ack);
   END IF;
   result:=jsonb_build_object('lastEventSequence',(p_input->>'lastEventSequence')::bigint,'summary',COALESCE(p_input->'summary','{}'),'completedAt',stamp,'completionHash',h);
   UPDATE playtest_sessions SET status='Completed',ended_at=stamp,completion_idempotency_key='complete:'||p_actor||':'||p_key WHERE id=session.id;
   UPDATE playtest_runtime_state SET terminal_status='Completed',terminal_at=stamp,completion_hash=h,completion=result WHERE playtest_id=session.id;
   result:=jsonb_build_object('code','OK','result',playtest_state(session.id,p_family));
  END IF;
 ELSIF p_action='Cancel' THEN
  IF rs.terminal_status IS NOT NULL THEN RETURN jsonb_build_object('code','PLAYTEST_TERMINAL','status',409,'terminalStatus',rs.terminal_status);END IF;
  UPDATE playtest_sessions SET status='Cancelled',ended_at=stamp WHERE id=session.id;
  -- No Trial refund. An issued grant cannot launch anymore because /launched requires Launching.
  UPDATE playtest_runtime_state SET terminal_status='Cancelled',terminal_at=stamp WHERE playtest_id=session.id;
  UPDATE playtest_handoffs SET revoked_at=stamp,code_ciphertext=NULL WHERE playtest_id=session.id AND revoked_at IS NULL AND redeemed_at IS NULL;
  result:=jsonb_build_object('code','OK','result',playtest_state(session.id,p_family));
 END IF;
 INSERT INTO playtest_command_receipts(actor_id,operation,idempotency_key,input_hash,result) VALUES(p_actor,p_action,p_key,h,result);
 INSERT INTO audit_logs(id,user_id,organization_id,actor_type,action,target_entity,target_id,correlation_id,new_values,created_at) VALUES(gen_random_uuid(),p_actor,b.organization_id,'User','Update','PlaytestSession',session.id,gen_random_uuid(),jsonb_build_object('operation',p_action),now());
 IF p_action='Handoff' THEN RETURN result||jsonb_build_object('codeCiphertext',p_input->>'codeCiphertext');END IF;
 RETURN result;
END $$;

-- Copied from PlaytestReads.sql; Availability adds packageSource and releasePackage (BE#259).
CREATE OR REPLACE FUNCTION playtest_read_gate(p_action text,p_actor uuid,p_family uuid,p_scenario uuid,p_input jsonb) RETURNS jsonb
LANGUAGE plpgsql STABLE SECURITY DEFINER SET search_path=pg_catalog,public AS $$
DECLARE actor users;s scenarios;b buildings;v scenario_versions;page integer;size integer;total integer;result jsonb;f_status text;
 stamp timestamptz:=clock_timestamp();paid service_entitlements;trial service_entitlements;package_ready boolean;blockers jsonb:='[]';src text;cand jsonb;
BEGIN
 IF p_action NOT IN('List','Availability') THEN RETURN jsonb_build_object('code','PLAYTEST_ACTION_INVALID','status',400);END IF;
 SELECT * INTO actor FROM users WHERE id=p_actor AND is_active AND deleted_at IS NULL AND (registration_expires_at IS NULL OR email_verified_at IS NOT NULL);
 IF actor.id IS NULL OR NOT fet3d_live_family(p_actor,p_family) THEN RETURN jsonb_build_object('code','UNAUTHORIZED','status',401);END IF;
 IF actor.role<>'OrganizationUser' THEN RETURN jsonb_build_object('code','FORBIDDEN','status',403);END IF;
 SELECT * INTO s FROM scenarios WHERE id=p_scenario;SELECT * INTO b FROM buildings WHERE id=s.building_id;
 IF s.id IS NULL OR b.id IS NULL OR b.organization_id IS DISTINCT FROM actor.organization_id OR NOT b.is_active OR b.deleted_at IS NOT NULL
  OR NOT EXISTS(SELECT 1 FROM organizations WHERE id=b.organization_id AND is_active AND deleted_at IS NULL) THEN RETURN jsonb_build_object('code','NOT_FOUND','status',404);END IF;
 IF p_input->>'scenarioVersionId' IS NOT NULL THEN
  SELECT * INTO v FROM scenario_versions WHERE id=(p_input->>'scenarioVersionId')::uuid AND scenario_id=s.id;
  IF v.id IS NULL THEN RETURN jsonb_build_object('code','NOT_FOUND','status',404);END IF;
 END IF;
 IF p_action='List' THEN
  -- Only the caller's own playtests: every other playtest route is creator-scoped too.
  page:=COALESCE((p_input->>'page')::int,1);size:=COALESCE((p_input->>'pageSize')::int,20);f_status:=p_input->>'status';
  IF page<1 OR size NOT BETWEEN 1 AND 100 OR (f_status IS NOT NULL AND f_status NOT IN('Created','Launching','Running','Completed','Cancelled'))
   THEN RETURN jsonb_build_object('code','VALIDATION_ERROR','status',400);END IF;
  WITH f AS MATERIALIZED(SELECT ps.id,ps.created_at FROM playtest_sessions ps JOIN scenario_versions sv ON sv.id=ps.scenario_version_id
    WHERE sv.scenario_id=s.id AND ps.created_by=p_actor AND (v.id IS NULL OR ps.scenario_version_id=v.id) AND (f_status IS NULL OR ps.status::text=f_status))
  SELECT (SELECT count(*) FROM f),COALESCE((SELECT jsonb_agg(jsonb_build_object('id',ps.id,'scenarioVersionId',ps.scenario_version_id,'versionNumber',sv.version_number,
    'revisionId',ps.revision_id,'status',ps.status,'createdAt',ps.created_at,'startedAt',ps.started_at,'endedAt',ps.ended_at,
    'boundToMobile',COALESCE(r.bound_family IS NOT NULL,false)) ORDER BY x.created_at DESC,x.id DESC)
   FROM (SELECT * FROM f ORDER BY created_at DESC,id DESC OFFSET (page-1)::bigint*size LIMIT size) x JOIN playtest_sessions ps ON ps.id=x.id
   JOIN scenario_versions sv ON sv.id=ps.scenario_version_id LEFT JOIN playtest_runtime_state r ON r.playtest_id=ps.id),'[]') INTO total,result;
  RETURN jsonb_build_object('code','OK','result',jsonb_build_object('items',result,'total',total,'page',page,'pageSize',size));
 END IF;
 src:=COALESCE(p_input->>'packageSource',CASE WHEN v.id IS NULL THEN 'PlaytestPackage' ELSE playtest_default_source(v.id) END);
 IF src NOT IN('PlaytestPackage','ReleasePackage') THEN RETURN jsonb_build_object('code','VALIDATION_ERROR','status',400,'errors',jsonb_build_object('packageSource',jsonb_build_array('Use PlaytestPackage or ReleasePackage.')));END IF;
 -- Availability mirrors start: a paid BuildingService entitlement in its window, otherwise a Trial with playtest units left.
 -- It is advisory only; start still rechecks everything under its locks.
 SELECT e.* INTO paid FROM service_entitlements e WHERE e.organization_id=b.organization_id AND e.building_id=b.id AND e.status='Active' AND e.starts_at<=stamp AND e.ends_at>stamp
  AND EXISTS(SELECT 1 FROM payment_transactions tx JOIN payos_payment_requests pr ON pr.id=tx.payment_request_id JOIN quotations q ON q.id=pr.quotation_id
   WHERE tx.id=e.payment_transaction_id AND tx.status='Applied' AND q.billing_purpose='BuildingService' AND q.organization_id=b.organization_id)
  ORDER BY e.ends_at DESC,e.id LIMIT 1;
 SELECT e.* INTO trial FROM service_entitlements e WHERE e.organization_id=b.organization_id AND e.building_id=b.id AND e.status='Trial' AND e.starts_at<=stamp AND e.ends_at>stamp
  ORDER BY e.ends_at DESC,e.id LIMIT 1;
 IF paid.id IS NULL AND (trial.id IS NULL OR trial.playtest_units_used>=trial.playtest_units_granted) THEN blockers:=blockers||'"PLAYTEST_ENTITLEMENT_REQUIRED"'::jsonb;END IF;
 IF v.id IS NOT NULL THEN
  IF v.state_snapshot IS NULL THEN package_ready:=false;
  ELSE package_ready:=EXISTS(SELECT 1 FROM revision_artifacts art JOIN validation_runs run ON run.candidate_artifact_id=art.id
   JOIN processing_jobs j ON j.id=art.job_id AND j.current_attempt_id=art.attempt_id JOIN processing_job_attempts pa ON pa.id=art.attempt_id
   WHERE j.scenario_version_id=v.id AND j.revision_id=v.revision_id AND j.kind='PlaytestPackage' AND j.status='Succeeded' AND pa.status='Succeeded'
   AND art.artifact_type='unity_package' AND art.is_runtime_ready AND run.processing_attempt_id=pa.id AND run.scenario_version_id=v.id AND run.scenario_hash=v.scenario_hash AND run.outcome='Passed'
   AND NOT EXISTS(SELECT 1 FROM revision_issues WHERE validation_run_id=run.id AND severity IN('Error','Critical'))
   AND EXISTS(SELECT 1 FROM revision_artifacts m WHERE m.job_id=art.job_id AND m.attempt_id=art.attempt_id AND m.artifact_type='manifest' AND m.is_runtime_ready));
  END IF;
  -- BE#259: the release candidate is reported for every saved version; packageSource selects which package decides packageReady.
  cand:=CASE WHEN v.state_snapshot IS NULL THEN jsonb_build_object('code','NOT_FOUND','status',404) ELSE playtest_release_candidate(v.id) END;
  IF src='ReleasePackage' THEN
   package_ready:=cand->>'code'='OK';
   IF NOT package_ready THEN blockers:=blockers||to_jsonb(CASE WHEN cand->>'code'='NOT_FOUND' THEN 'PLAYTEST_PACKAGE_REQUIRED' ELSE cand->>'code' END);END IF;
  ELSIF NOT package_ready THEN blockers:=blockers||'"PLAYTEST_PACKAGE_REQUIRED"'::jsonb;END IF;
 END IF;
 RETURN jsonb_build_object('code','OK','result',jsonb_build_object(
  'entitlement',jsonb_build_object('kind',CASE WHEN paid.id IS NOT NULL THEN 'Paid' WHEN trial.id IS NOT NULL THEN 'Trial' ELSE 'None' END,
   'endsAt',COALESCE(paid.ends_at,trial.ends_at),
   'trialUnitsRemaining',CASE WHEN trial.id IS NULL THEN NULL ELSE greatest(trial.playtest_units_granted-trial.playtest_units_used,0) END),
  'scenarioVersionId',v.id,'packageReady',package_ready,'blockers',blockers,'packageSource',src,
  'releasePackage',CASE WHEN cand IS NULL THEN NULL ELSE jsonb_build_object('ready',cand->>'code'='OK',
   'code',CASE WHEN cand->>'code'='OK' THEN NULL WHEN cand->>'code'='NOT_FOUND' THEN 'PLAYTEST_PACKAGE_REQUIRED' ELSE cand->>'code' END,
   'artifactId',cand->'artifactId','validationRunId',cand->'validationRunId','packageHash',cand->'packageHash','manifestHash',cand->'manifestHash',
   'buildTarget',cand->'buildTarget','releaseId',cand->'releaseId') END));
END $$;

-- 2D web preview (FE#325, Unity#180 Geometry worker output floor_map with schema fet3d.map2d/1). Read only: the map belongs to the
-- revision's accepted Geometry attempt (never an older attempt) and the saved version must pin that attempt's GLB (FE compares
-- geometryArtifactId and geometrySha256 with stateSnapshot.geometry). Its header must name that revision, attempt, IFC source hash and
-- the GLB of the same attempt; the API then checks size and SHA-256 in storage and signs a short GET URL. Job or build state is irrelevant.
CREATE FUNCTION scenario_web_preview_gate(p_actor uuid,p_family uuid,p_version uuid) RETURNS jsonb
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
 SELECT * INTO map FROM revision_artifacts WHERE revision_id=v.revision_id AND job_id=gj.id AND attempt_id=g AND artifact_type='floor_map' ORDER BY created_at DESC,id DESC LIMIT 1;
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

DO $grants$ DECLARE r text;s record;sig text;BEGIN
 FOREACH sig IN ARRAY ARRAY['playtest_release_candidate(uuid)','playtest_lifecycle_gate(text,uuid,uuid,uuid,uuid,jsonb,text)','playtest_state(uuid,uuid)',
  'playtest_runtime_gate(text,uuid,uuid,uuid,jsonb,text)','playtest_read_gate(text,uuid,uuid,uuid,jsonb)','scenario_web_preview_gate(uuid,uuid,uuid)','playtest_default_source(uuid)'] LOOP
  EXECUTE format('ALTER FUNCTION %s OWNER TO fet3d_ifc_upload_owner',sig);
  EXECUTE format('REVOKE ALL ON FUNCTION %s FROM PUBLIC',sig);
  FOREACH r IN ARRAY ARRAY['anon','authenticated'] LOOP IF EXISTS(SELECT 1 FROM pg_roles WHERE rolname=r) THEN EXECUTE format('REVOKE ALL ON FUNCTION %s FROM %I',sig,r);END IF;END LOOP;
 END LOOP;
 -- Only the gates are callable by the API logins; the candidate and default-source helpers and playtest_state stay internal.
 FOREACH r IN ARRAY ARRAY['fire3d_api','fet3d_backend_executor'] LOOP IF EXISTS(SELECT 1 FROM pg_roles WHERE rolname=r) THEN
  EXECUTE format('GRANT EXECUTE ON FUNCTION playtest_lifecycle_gate(text,uuid,uuid,uuid,uuid,jsonb,text),playtest_runtime_gate(text,uuid,uuid,uuid,jsonb,text),playtest_read_gate(text,uuid,uuid,uuid,jsonb),scenario_web_preview_gate(uuid,uuid,uuid) TO %I',r);
 END IF;END LOOP;
 SELECT * INTO s FROM org_floor_map_trial_permissions;
 IF NOT s.had_create THEN REVOKE CREATE ON SCHEMA public FROM fet3d_ifc_upload_owner;END IF;
 IF s.changed THEN IF s.original_set IS NULL THEN EXECUTE format('REVOKE fet3d_ifc_upload_owner FROM %I',current_user);
 ELSE EXECUTE format('GRANT fet3d_ifc_upload_owner TO %I WITH SET %s,INHERIT %s',current_user,CASE WHEN s.original_set THEN 'TRUE' ELSE 'FALSE' END,CASE WHEN s.original_inherit THEN 'TRUE' ELSE 'FALSE' END);END IF;END IF;
END $grants$;
