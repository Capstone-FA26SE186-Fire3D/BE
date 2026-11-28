-- Audit fixes (28/11/2026): five defects found by the whole-server review. Bodies are the live ones from production with one change each.
-- (1. process_payos_inbox paid_at is its own migration, Billing/PayosPaidAtReceived.sql, so billing test databases can apply it.)
-- 2. processing_worker_context: adds live (Running, lease not expired); the worker URL routes require it, so a finished attempt
--    can no longer get upload/download URLs (it could overwrite an accepted package or GLB).
-- 3. learner_session_gate: an advisory lock on (actor, action, key) before the receipt read, so concurrent retries replay.
-- 4. ifc_upload_gate: the completion candidate lease grows with the file (ifc_upload_candidate_lease), so a large IFC is not
--    refused 409 IFC_UPLOAD_ATTEMPT_EXPIRED while the copy and the second hash read are still running.
-- (5. the forgot-password hourly cap is C#: PasswordResetQueue.)
CREATE TEMP TABLE audit_fix_permissions(role_name text,original_set boolean,original_inherit boolean,changed boolean,had_create boolean) ON COMMIT DROP;
DO $$ DECLARE os boolean;oi boolean;c boolean;owner_role text;BEGIN
 FOREACH owner_role IN ARRAY ARRAY['fet3d_ifc_upload_owner'] LOOP
  SELECT set_option,inherit_option INTO os,oi FROM pg_auth_members WHERE roleid=owner_role::regrole AND member=current_user::regrole;
  c:=NOT pg_has_role(current_user,owner_role,'SET') OR NOT pg_has_role(current_user,owner_role,'USAGE');
  INSERT INTO audit_fix_permissions VALUES(owner_role,os,oi,c,has_schema_privilege(owner_role,'public','CREATE'));
  IF c THEN EXECUTE format('GRANT %I TO %I WITH SET TRUE,INHERIT TRUE',owner_role,current_user);END IF;
  EXECUTE format('GRANT CREATE ON SCHEMA public TO %I',owner_role);
 END LOOP;
END $$;

-- Copy + HEAD + one more full read at the 5 MiB/s floor the API assumes (IfcUploadOptions.MinThroughputBytesPerSecond), 90 s - 30 min.
CREATE OR REPLACE FUNCTION ifc_upload_candidate_lease(p_size bigint) RETURNS interval LANGUAGE sql IMMUTABLE SET search_path=pg_catalog AS $$
 SELECT make_interval(secs=>least(1800,greatest(90,60+ceil(2.0*COALESCE(p_size,0)/(5*1024*1024))))::double precision)
$$;
ALTER FUNCTION ifc_upload_candidate_lease(bigint) OWNER TO fet3d_ifc_upload_owner;
REVOKE ALL ON FUNCTION ifc_upload_candidate_lease(bigint) FROM PUBLIC;

CREATE OR REPLACE FUNCTION public.processing_worker_context(p_attempt uuid, p_token uuid)
 RETURNS jsonb
 LANGUAGE sql
 SECURITY DEFINER
 SET search_path TO 'pg_catalog', 'public'
AS $function$
     SELECT jsonb_build_object('inputSnapshot',j.input_snapshot,'scenarioSnapshot',v.state_snapshot,
      -- Audit fix: a Succeeded attempt is returned so Complete can replay, but it is not live: no new upload or download URLs.
      'live',a.status='Running' AND a.lease_until>clock_timestamp())
      ||CASE WHEN j.kind IN('PlaytestPackage','ReleasePackage') THEN jsonb_build_object('jobId',j.id,'kind',j.kind,'buildTarget',j.input_snapshot->>'buildTarget',
        'outputPrefix','worker-output/'||b.organization_id||'/'||j.id||'/'||a.id||'/','geometryAttemptId',g.id,
        'geometryInputs',COALESCE((SELECT jsonb_agg(jsonb_build_object('artifactType',x.artifact_type,'artifactId',x.id,'objectKey',x.object_key,'sha256',x.sha256_hash,
          'sizeBytes',x.size_bytes,'schemaVersion',x.schema_version) ORDER BY x.artifact_type,x.id) FROM revision_artifacts x WHERE x.attempt_id=g.id AND x.revision_id=j.revision_id),'[]'::jsonb),
        'packageManifest',(SELECT o.output FROM processing_candidate_outputs o WHERE o.attempt_id=a.id AND o.artifact_type='manifest'))
       -- Geometry: the verified IFC source of the job (same row the worker gate requires on Claim) and the registered outputs.
       WHEN j.kind='Geometry' THEN jsonb_build_object('jobId',j.id,'kind',j.kind,'revisionId',j.revision_id,
        'outputPrefix','worker-output/'||b.organization_id||'/'||j.id||'/'||a.id||'/','pulled',a.lease_owner='geometry-pull-worker',
        'sourceInput',(SELECT jsonb_build_object('artifactType','ifc_source','artifactId',s.id,'objectKey',s.storage_url,'sha256',lower(s.sha256_hash),'sizeBytes',s.file_size_bytes)
          FROM source_documents s WHERE s.id=j.source_document_id AND s.revision_id=j.revision_id AND s.upload_verified_at IS NOT NULL AND s.source_etag IS NOT NULL),
        'geometryOutputs',COALESCE((SELECT jsonb_agg(jsonb_build_object('artifactType',o.artifact_type,'objectKey',o.output->>'objectKey','sha256Hash',o.output->>'sha256Hash',
          'sizeBytes',(o.output->>'sizeBytes')::bigint) ORDER BY o.artifact_type) FROM processing_candidate_outputs o WHERE o.attempt_id=a.id),'[]'::jsonb))
       ELSE '{}'::jsonb END
     FROM processing_job_attempts a JOIN processing_jobs j ON j.id=a.processing_job_id AND j.current_attempt_id=a.id
      JOIN revisions r ON r.id=j.revision_id JOIN buildings b ON b.id=r.building_id
      LEFT JOIN scenario_versions v ON v.id=j.scenario_version_id
      LEFT JOIN LATERAL (SELECT accepted_geometry_attempt(j.revision_id) AS id) g ON true
     WHERE a.id=p_attempt AND a.lease_token=p_token AND (a.status='Succeeded' OR a.status='Running' AND a.lease_until>clock_timestamp())
    $function$;

CREATE OR REPLACE FUNCTION public.learner_session_gate(p_action text, p_actor uuid, p_family uuid, p_continuation uuid, p_resource uuid, p_input jsonb, p_key text)
 RETURNS jsonb
 LANGUAGE plpgsql
 SECURITY DEFINER
 SET search_path TO 'pg_catalog', 'public'
AS $function$
DECLARE actor users;b buildings;t trainings;rel releases;pk release_packages;pin release_build_provenance;cr scenario_content_reviews;v scenario_versions;
 art revision_artifacts;prep training_session_preparations;s sessions;ent service_entitlements;seat billing_learner_seats;receipt learner_command_receipts;
 h text;result jsonb;stamp timestamptz;new_id uuid;lim integer;used integer;e jsonb;existing session_events;accepted jsonb:='[]';duplicates jsonb:='[]';conflicts jsonb:='[]';
 ack jsonb;live boolean;package jsonb;ttl integer;rejected text;
BEGIN
 IF p_action NOT IN('Prepare','Get','Start','Launched','Heartbeat','Events','Complete','Result','Continuation','Reconcile') THEN RETURN jsonb_build_object('code','ACTION_INVALID','status',400);END IF;
 IF p_action IN('Prepare','Start','Complete') AND (p_key IS NULL OR length(p_key) NOT BETWEEN 1 AND 128 OR p_key ~ '[[:space:][:cntrl:]]') THEN RETURN jsonb_build_object('code','IDEMPOTENCY_KEY_REQUIRED','status',400);END IF;
 PERFORM pg_advisory_xact_lock_shared(hashtextextended('fire3d:identity-management',0));
 SELECT * INTO actor FROM users WHERE id=p_actor AND deleted_at IS NULL;
 live:=p_family IS NOT NULL AND fet3d_live_family(p_actor,p_family) AND actor.is_active AND (actor.registration_expires_at IS NULL OR actor.email_verified_at IS NOT NULL);
 -- Continuation proves only ownership of one started session for sync; it never opens or starts anything.
 IF p_continuation IS NOT NULL AND p_action NOT IN('Get','Heartbeat','Events','Complete','Result') THEN RETURN jsonb_build_object('code','CONTINUATION_NOT_ALLOWED','status',403);END IF;
 IF p_continuation IS NULL AND NOT live THEN RETURN jsonb_build_object('code','UNAUTHORIZED','status',401);END IF;
 IF actor.id IS NULL OR actor.role<>'Trainee' THEN RETURN jsonb_build_object('code',CASE WHEN actor.id IS NULL THEN 'UNAUTHORIZED' ELSE 'FORBIDDEN' END,'status',CASE WHEN actor.id IS NULL THEN 401 ELSE 403 END);END IF;

 IF p_action='Reconcile' THEN
  -- Only the caller's own sessions/preparations/receipts are reported; unknown IDs are simply absent.
  SELECT COALESCE(jsonb_agg(learner_session_state(x.id,p_family)) FILTER(WHERE learner_session_state(x.id,p_family) IS NOT NULL),'[]') INTO result FROM (
   SELECT s2.id FROM sessions s2 WHERE s2.trainee_user_id=p_actor AND s2.contract_version=7 AND s2.id IN(SELECT (jsonb_array_elements_text(COALESCE(p_input->'sessionIds','[]')))::uuid)
   UNION SELECT p2.id FROM training_session_preparations p2 WHERE p2.trainee_user_id=p_actor AND p2.id IN(SELECT (jsonb_array_elements_text(COALESCE(p_input->'sessionIds','[]')))::uuid)
   UNION SELECT (r.result->'session'->>'id')::uuid FROM learner_command_receipts r WHERE r.actor_id=p_actor AND r.operation IN('Prepare','Start')
    AND r.idempotency_key IN(SELECT jsonb_array_elements_text(COALESCE(p_input->'idempotencyKeys','[]')))) x;
  RETURN jsonb_build_object('code','OK','result',result);
 END IF;

 IF p_key IS NOT NULL THEN
  h:=fet3d_jsonb_payload_hash(jsonb_build_object('resource',p_resource,'input',p_input));
  -- Audit fix: the same key sent twice at once waits here, then replays the first result instead of a 500 (receipt key) or a 409.
  PERFORM pg_advisory_xact_lock(hashtextextended('fire3d:learner-command:'||p_actor||':'||p_action||':'||p_key,0));
  SELECT * INTO receipt FROM learner_command_receipts WHERE actor_id=p_actor AND operation=p_action AND idempotency_key=p_key;
 END IF;
 IF p_action='Prepare' AND receipt.result IS NOT NULL THEN
  IF receipt.input_hash<>h THEN RETURN jsonb_build_object('code','IDEMPOTENCY_KEY_CONFLICT','status',409);END IF;
  RETURN jsonb_build_object('code','OK','result',receipt.result);
 END IF;

 IF p_action='Prepare' THEN
  IF p_input->>'mode' NOT IN('Learn','Guided','Assessment') OR p_input->>'mode' IS NULL OR p_input->>'trainingId' !~ '^[0-9a-f-]{36}$' THEN RETURN jsonb_build_object('code','VALIDATION_ERROR','status',400);END IF;
  SELECT * INTO t FROM trainings WHERE id=(p_input->>'trainingId')::uuid;
  SELECT * INTO rel FROM releases WHERE id=t.release_id;
  SELECT * INTO b FROM buildings WHERE id=rel.building_id;
  IF t.id IS NULL OR b.id IS NULL OR NOT b.is_active OR b.deleted_at IS NOT NULL OR NOT EXISTS(SELECT 1 FROM organizations WHERE id=b.organization_id AND is_active AND deleted_at IS NULL) THEN RETURN jsonb_build_object('code','NOT_FOUND','status',404);END IF;
  IF b.visibility<>'Public' AND NOT EXISTS(SELECT 1 FROM building_participation_grants WHERE building_id=b.id AND trainee_user_id=p_actor AND access_revision=b.access_revision) THEN RETURN jsonb_build_object('code','BUILDING_ACCESS_REQUIRED','status',403);END IF;
  IF t.status<>'Active' OR rel.status<>'Published' OR (t.start_date IS NOT NULL AND t.start_date>clock_timestamp()) OR (t.end_date IS NOT NULL AND t.end_date<=clock_timestamp()) THEN RETURN jsonb_build_object('code','TRAINING_UNAVAILABLE','status',409);END IF;
  IF NOT (p_input->>'mode')=ANY(t.allowed_modes) THEN RETURN jsonb_build_object('code','MODE_NOT_ALLOWED','status',409);END IF;
  SELECT * INTO pin FROM release_build_provenance WHERE release_id=rel.id;
  SELECT * INTO cr FROM scenario_content_reviews WHERE id=pin.content_review_id AND status='Approved';
  SELECT * INTO v FROM scenario_versions WHERE id=t.scenario_version_id;
  SELECT * INTO pk FROM release_packages WHERE release_id=rel.id;
  SELECT * INTO art FROM revision_artifacts WHERE id=pk.candidate_artifact_id;
  IF pin.release_id IS NULL OR cr.id IS NULL OR pk.id IS NULL OR art.id IS NULL THEN RETURN jsonb_build_object('code','CONTENT_APPROVAL_REQUIRED','status',409);END IF;
  IF package_runtime_compatible(art.metadata,p_input->>'runtimeVersion') IS NOT TRUE THEN RETURN jsonb_build_object('code','RUNTIME_INCOMPATIBLE','status',409);END IF;
  IF p_input->>'mode'='Assessment' AND (jsonb_typeof(v.rubric->'criteria') IS DISTINCT FROM 'array' OR EXISTS(SELECT 1 FROM jsonb_array_elements(v.rubric->'criteria') c
   WHERE NOT (c->>'metric')=ANY(learner_rubric_metrics(p_input->>'runtimeVersion')))) THEN
   RETURN jsonb_build_object('code','RUBRIC_NOT_SUPPORTED','status',409);END IF;
  -- An Assessment must be scorable: at least one criterion and a positive total weight (otherwise the result could only be NotAssessed).
  IF p_input->>'mode'='Assessment' AND COALESCE((SELECT sum(CASE WHEN jsonb_typeof(c->'weight')='number' THEN (c->>'weight')::numeric ELSE 0 END)
   FROM jsonb_array_elements(v.rubric->'criteria') c),0)<=0 THEN RETURN jsonb_build_object('code','RUBRIC_NOT_SUPPORTED','status',409);END IF;
  package:=jsonb_build_object('packageId',pk.id,'artifactId',art.id,'manifestArtifactId',pin.manifest_artifact_id,'validationRunId',pin.validation_run_id,
   'packageHash',pk.checksum_sha256,'manifestHash',pk.manifest_sha256,'buildTarget',pk.build_target,'minRuntimeVersion',art.metadata->>'minRuntimeVersion',
   'protocolVersion',art.metadata->>'protocolVersion','manifestSchemaVersion',art.metadata->>'manifestSchemaVersion','requiredCapabilities',art.metadata->'requiredCapabilities',
   'packageKey',pk.package_url,'manifestKey',pk.manifest_url,'contentReviewId',cr.id);
  new_id:=gen_random_uuid();stamp:=clock_timestamp();
  INSERT INTO training_session_preparations(id,trainee_user_id,organization_id,building_id,training_id,release_id,scenario_version_id,mode,scenario_hash,rubric_hash,package,runtime_version,status,created_at,expires_at)
  VALUES(new_id,p_actor,b.organization_id,b.id,t.id,rel.id,v.id,p_input->>'mode',v.scenario_hash,CASE WHEN v.rubric IS NULL THEN NULL ELSE fet3d_jsonb_payload_hash(v.rubric) END,package,p_input->>'runtimeVersion','Prepared',stamp,stamp+interval '24 hours');
  result:=jsonb_build_object('session',learner_session_state(new_id,p_family));
  INSERT INTO learner_command_receipts(actor_id,operation,idempotency_key,input_hash,result) VALUES(p_actor,p_action,p_key,h,result);
  RETURN jsonb_build_object('code','OK','result',result);
 END IF;

 -- Everything else addresses one preparation or started session owned by the caller.
 SELECT * INTO s FROM sessions WHERE id=p_resource AND trainee_user_id=p_actor AND contract_version=7;
 IF s.id IS NULL THEN SELECT * INTO prep FROM training_session_preparations WHERE id=p_resource AND trainee_user_id=p_actor;END IF;
 IF s.id IS NULL AND prep.id IS NULL THEN RETURN jsonb_build_object('code','NOT_FOUND','status',404);END IF;
 IF p_continuation IS NOT NULL AND (s.id IS NULL OR s.continuation_id IS DISTINCT FROM p_continuation OR s.continuation_expires_at<=clock_timestamp()) THEN RETURN jsonb_build_object('code','CONTINUATION_INVALID','status',401);END IF;

 IF receipt.result IS NOT NULL THEN
  IF receipt.input_hash<>h THEN RETURN jsonb_build_object('code','IDEMPOTENCY_KEY_CONFLICT','status',409);END IF;
  IF p_action='Start' AND s.id IS NOT NULL THEN
   -- A replayed start hands back the original grant only while the start conditions still hold.
   result:=learner_start_recheck(p_actor,p_family,s.building_id,s.training_id,s.release_id,s.package,s.runtime_version);
   IF result IS NOT NULL THEN RETURN result;END IF;
  END IF;
  IF p_action='Complete' AND receipt.result->>'status'='AwaitingSync' THEN
   -- Retried completion: finalize if the missing events have arrived since.
   SELECT * INTO s FROM sessions WHERE id=p_resource AND trainee_user_id=p_actor FOR UPDATE;
   IF s.status='Running' AND s.completion_requested_at IS NOT NULL AND (learner_session_ack(s.id)->>'acknowledgedSequence')::bigint>=s.completion_last_sequence THEN PERFORM learner_session_finalize(s.id);END IF;
   RETURN jsonb_build_object('code','OK','status',CASE WHEN EXISTS(SELECT 1 FROM session_results WHERE session_id=p_resource) THEN 200 ELSE 202 END,
    'result',jsonb_build_object('status',learner_session_state(p_resource,p_family)->>'status','session',learner_session_state(p_resource,p_family))||learner_session_ack(p_resource));
  END IF;
  RETURN jsonb_build_object('code','OK','result',receipt.result);
 END IF;

 IF p_action='Get' THEN RETURN jsonb_build_object('code','OK','result',learner_session_state(p_resource,p_family));END IF;
 IF p_action='Result' THEN
  IF NOT EXISTS(SELECT 1 FROM session_results WHERE session_id=p_resource) THEN RETURN jsonb_build_object('code','RESULT_NOT_READY','status',409);END IF;
  RETURN jsonb_build_object('code','OK','result',(SELECT jsonb_build_object('sessionId',r.session_id,'mode',r.mode,'outcome',r.outcome,'reason',r.outcome_reason,'scorePercent',r.score,
   'rubricHash',r.rubric_hash,'criteria',r.criterion_results,'metrics',r.metrics,'lastEventSequence',r.last_event_sequence,'createdAt',r.created_at) FROM session_results r WHERE r.session_id=p_resource));
 END IF;

 IF p_action='Start' THEN
  IF s.id IS NOT NULL THEN
   -- Same launching session before launch: reissue the grant (new generation); never a second play or seat.
   SELECT * INTO s FROM sessions WHERE id=s.id FOR UPDATE;
   IF s.status<>'Launching' THEN RETURN jsonb_build_object('code','SESSION_ALREADY_LAUNCHED','status',409);END IF;
   IF s.launch_family<>p_family THEN RETURN jsonb_build_object('code','SESSION_MISMATCH','status',409);END IF;
   result:=learner_start_recheck(p_actor,p_family,s.building_id,s.training_id,s.release_id,s.package,s.runtime_version);
   IF result IS NOT NULL THEN RETURN result;END IF;
   stamp:=clock_timestamp();
   IF NOT EXISTS(SELECT 1 FROM service_entitlements WHERE id=s.entitlement_id AND status='Active' AND starts_at<=stamp AND ends_at>stamp) THEN RETURN jsonb_build_object('code','BUILDING_ENTITLEMENT_REQUIRED','status',409);END IF;
   UPDATE sessions SET grant_generation=grant_generation+1,grant_issued_at=stamp,grant_expires_at=stamp+interval '5 minutes' WHERE id=s.id RETURNING * INTO s;
   result:=jsonb_build_object('session',learner_session_state(s.id,p_family),'launch',jsonb_build_object('sessionId',s.id,'traineeId',p_actor,'familyId',p_family,'generation',s.grant_generation,
    'issuedAt',s.grant_issued_at,'expiresAt',s.grant_expires_at,'package',s.package,'runtimeVersion',s.runtime_version,'mode',s.mode),'continuation',jsonb_build_object('id',s.continuation_id,'expiresAt',s.continuation_expires_at));
   INSERT INTO learner_command_receipts(actor_id,operation,idempotency_key,input_hash,result) VALUES(p_actor,p_action,p_key,h,result);
   RETURN jsonb_build_object('code','OK','result',result);
  END IF;
  SELECT * INTO prep FROM training_session_preparations WHERE id=prep.id FOR UPDATE;
  IF prep.status<>'Prepared' THEN RETURN jsonb_build_object('code','SESSION_ALREADY_STARTED','status',409);END IF;
  IF prep.expires_at<=clock_timestamp() THEN RETURN jsonb_build_object('code','PREPARATION_EXPIRED','status',409);END IF;
  SELECT * INTO b FROM buildings WHERE id=prep.building_id;
  PERFORM pg_advisory_xact_lock(hashtextextended('fire3d:building:'||b.id,0));
  SELECT * INTO b FROM buildings WHERE id=prep.building_id;
  SELECT * INTO t FROM trainings WHERE id=prep.training_id;SELECT * INTO rel FROM releases WHERE id=prep.release_id;
  -- Online start rechecks live session, lifecycle, access, approval, Training/release state, entitlement and runtime.
  result:=learner_start_recheck(p_actor,p_family,b.id,t.id,rel.id,prep.package,prep.runtime_version);
  IF result IS NOT NULL THEN RETURN result;END IF;
  stamp:=clock_timestamp();
  SELECT e2.* INTO ent FROM service_entitlements e2 WHERE e2.building_id=b.id AND e2.organization_id=b.organization_id AND e2.status='Active' AND e2.payment_transaction_id IS NOT NULL
   AND e2.starts_at<=stamp AND e2.ends_at>stamp ORDER BY e2.starts_at DESC,e2.id LIMIT 1 FOR UPDATE;
  IF ent.id IS NULL THEN RETURN jsonb_build_object('code','BUILDING_ENTITLEMENT_REQUIRED','status',409);END IF;
  -- Seat: one per Trainee per entitlement period, allocated under the entitlement row lock.
  SELECT * INTO seat FROM billing_learner_seats WHERE entitlement_id=ent.id AND trainee_id=p_actor;
  IF seat.id IS NULL THEN
   lim:=billing_effective_learner_limit(ent.id,stamp);
   SELECT count(*) INTO used FROM billing_learner_seats WHERE entitlement_id=ent.id;
   IF lim IS NOT NULL AND used>=lim THEN RETURN jsonb_build_object('code','LEARNER_LIMIT_REACHED','status',409);END IF;
   INSERT INTO billing_learner_seats(entitlement_id,organization_id,building_id,trainee_id,first_session_id,allocated_at) VALUES(ent.id,b.organization_id,b.id,p_actor,prep.id,stamp) RETURNING * INTO seat;
  END IF;
  stamp:=clock_timestamp();ttl:=COALESCE((p_input->>'continuationTtlSeconds')::int,604800);
  INSERT INTO sessions(id,training_id,release_id,scenario_version_id,organization_id,trainee_user_id,start_key,protocol_version,scenario_hash,release_hash,started_at,
   contract_version,building_id,entitlement_id,seat_id,mode,status,rubric_hash,package,runtime_version,launch_family,grant_generation,grant_issued_at,grant_expires_at,continuation_id,continuation_expires_at)
  VALUES(prep.id,prep.training_id,prep.release_id,prep.scenario_version_id,prep.organization_id,p_actor,prep.id,COALESCE(prep.package->>'protocolVersion','1.0'),prep.scenario_hash,prep.package->>'packageHash',stamp,
   7,b.id,ent.id,seat.id,prep.mode::session_mode_enum,'Launching',prep.rubric_hash,prep.package,prep.runtime_version,p_family,1,stamp,stamp+interval '5 minutes',gen_random_uuid(),stamp+make_interval(secs=>ttl)) RETURNING * INTO s;
  UPDATE training_session_preparations SET status='Started',started_at=stamp WHERE id=prep.id;
  result:=jsonb_build_object('session',learner_session_state(s.id,p_family),'launch',jsonb_build_object('sessionId',s.id,'traineeId',p_actor,'familyId',p_family,'generation',1,
   'issuedAt',s.grant_issued_at,'expiresAt',s.grant_expires_at,'package',s.package,'runtimeVersion',s.runtime_version,'mode',s.mode),'continuation',jsonb_build_object('id',s.continuation_id,'expiresAt',s.continuation_expires_at));
  INSERT INTO learner_command_receipts(actor_id,operation,idempotency_key,input_hash,result) VALUES(p_actor,p_action,p_key,h,result);
  INSERT INTO audit_logs(id,user_id,organization_id,actor_type,action,target_entity,target_id,correlation_id,new_values,created_at)
  VALUES(gen_random_uuid(),p_actor,b.organization_id,'User','Create','Session',s.id,gen_random_uuid(),jsonb_build_object('operation','Start','entitlementId',ent.id,'seatId',seat.id,'mode',s.mode),now());
  RETURN jsonb_build_object('code','OK','result',result);
 END IF;

 IF s.id IS NULL THEN RETURN jsonb_build_object('code','SESSION_NOT_STARTED','status',409);END IF;
 SELECT * INTO s FROM sessions WHERE id=s.id FOR UPDATE;

 IF p_action='Continuation' THEN
  stamp:=clock_timestamp();ttl:=COALESCE((p_input->>'continuationTtlSeconds')::int,604800);
  UPDATE sessions SET continuation_id=gen_random_uuid(),continuation_expires_at=stamp+make_interval(secs=>ttl) WHERE id=s.id RETURNING * INTO s;
  RETURN jsonb_build_object('code','OK','result',jsonb_build_object('id',s.continuation_id,'expiresAt',s.continuation_expires_at,'sessionId',s.id));
 END IF;
 IF p_action='Launched' THEN
  IF s.launch_family<>p_family THEN RETURN jsonb_build_object('code','SESSION_MISMATCH','status',409);END IF;
  IF s.status='Running' AND (p_input->>'generation')::int=s.grant_generation THEN RETURN jsonb_build_object('code','OK','result',learner_session_state(s.id,p_family));END IF;
  IF s.status<>'Launching' THEN RETURN jsonb_build_object('code','SESSION_NOT_LAUNCHING','status',409);END IF;
  IF jsonb_typeof(p_input->'generation') IS DISTINCT FROM 'number' OR (p_input->>'generation')::int<>s.grant_generation THEN RETURN jsonb_build_object('code','LAUNCH_GRANT_STALE','status',409);END IF;
  IF s.grant_expires_at<=clock_timestamp() THEN RETURN jsonb_build_object('code','LAUNCH_GRANT_EXPIRED','status',409);END IF;
  UPDATE sessions SET status='Running',launched_at=clock_timestamp(),last_heartbeat_at=clock_timestamp() WHERE id=s.id;
  RETURN jsonb_build_object('code','OK','result',learner_session_state(s.id,p_family));
 END IF;
 IF s.status='Completed' THEN RETURN jsonb_build_object('code','SESSION_TERMINAL','status',409);END IF;
 IF s.status='Launching' THEN RETURN jsonb_build_object('code','SESSION_NOT_LAUNCHED','status',409);END IF;
 IF p_action='Heartbeat' THEN
  UPDATE sessions SET last_heartbeat_at=clock_timestamp() WHERE id=s.id;
  RETURN jsonb_build_object('code','OK','result',jsonb_build_object('serverTime',clock_timestamp(),'status',s.status));
 ELSIF p_action='Events' THEN
  IF jsonb_typeof(p_input->'events') IS DISTINCT FROM 'array' OR jsonb_array_length(p_input->'events') NOT BETWEEN 1 AND 500 THEN RETURN jsonb_build_object('code','VALIDATION_ERROR','status',422);END IF;
  FOR e IN SELECT value FROM jsonb_array_elements(p_input->'events') LOOP
   h:=fet3d_jsonb_payload_hash(e);
   SELECT * INTO existing FROM session_events WHERE session_id=s.id AND client_event_id=(e->>'eventId')::uuid;
   IF existing.id IS NOT NULL THEN
    IF existing.payload_hash<>h THEN conflicts:=conflicts||jsonb_build_object('eventId',e->>'eventId','code','EVENT_HASH_CONFLICT');
    -- A resent rejected event gets the same rejection again; it is never turned into an accepted one.
    ELSIF existing.rejection_code IS NOT NULL THEN conflicts:=conflicts||jsonb_build_object('eventId',e->>'eventId','code',existing.rejection_code);
    ELSE duplicates:=duplicates||to_jsonb(e->>'eventId');END IF;
   ELSIF EXISTS(SELECT 1 FROM session_events WHERE session_id=s.id AND sequence_number=(e->>'sequence')::bigint) THEN
    conflicts:=conflicts||jsonb_build_object('eventId',e->>'eventId','code','EVENT_SEQUENCE_CONFLICT');
   ELSIF s.completion_last_sequence IS NOT NULL AND (e->>'sequence')::bigint>s.completion_last_sequence THEN
    conflicts:=conflicts||jsonb_build_object('eventId',e->>'eventId','code','EVENT_AFTER_COMPLETION');
   ELSE
    -- An event outside the pinned runtime's allow-list keeps its sequence (sync and completion never stall) but is marked rejected.
    rejected:=training_event_rejection(s.runtime_version,e->>'type',e->'payload');
    INSERT INTO session_events(id,session_id,sequence_number,client_event_id,schema_version,event_type,event_data,elapsed_ms,recorded_at,received_at,payload_hash,rejection_code)
    VALUES(gen_random_uuid(),s.id,(e->>'sequence')::bigint,(e->>'eventId')::uuid,e->>'schemaVersion',e->>'type',e->'payload',(e->>'elapsedMs')::bigint,(e->>'occurredAt')::timestamptz,clock_timestamp(),h,rejected);
    IF rejected IS NULL THEN accepted:=accepted||to_jsonb(e->>'eventId');ELSE conflicts:=conflicts||jsonb_build_object('eventId',e->>'eventId','code',rejected);END IF;
   END IF;
  END LOOP;
  ack:=learner_session_ack(s.id);
  IF s.completion_requested_at IS NOT NULL AND (ack->>'acknowledgedSequence')::bigint>=s.completion_last_sequence THEN PERFORM learner_session_finalize(s.id);END IF;
  RETURN jsonb_build_object('code','OK','result',jsonb_build_object('accepted',accepted,'duplicates',duplicates,'conflicts',conflicts,'status',learner_session_state(s.id,p_family)->>'status')||ack);
 ELSIF p_action='Complete' THEN
  IF s.completion_requested_at IS NOT NULL THEN RETURN jsonb_build_object('code','COMPLETION_ALREADY_REQUESTED','status',409);END IF;
  IF jsonb_typeof(p_input->'lastEventSequence') IS DISTINCT FROM 'number' OR (p_input->>'lastEventSequence') !~ '^[0-9]{1,18}$'
   OR p_input->>'endReason' NOT IN('Finished','Abandoned','TimedOut') OR p_input->>'endReason' IS NULL THEN RETURN jsonb_build_object('code','VALIDATION_ERROR','status',422);END IF;
  IF EXISTS(SELECT 1 FROM session_events WHERE session_id=s.id AND sequence_number>(p_input->>'lastEventSequence')::bigint) THEN RETURN jsonb_build_object('code','EVENTS_BEYOND_COMPLETION','status',409);END IF;
  UPDATE sessions SET completion_key=p_key,completion_hash=h,completion_last_sequence=(p_input->>'lastEventSequence')::bigint,completion_end_reason=p_input->>'endReason',
   completion_requested_at=clock_timestamp() WHERE id=s.id;
  ack:=learner_session_ack(s.id);
  IF (ack->>'acknowledgedSequence')::bigint>=(p_input->>'lastEventSequence')::bigint THEN PERFORM learner_session_finalize(s.id);END IF;
  result:=jsonb_build_object('status',learner_session_state(s.id,p_family)->>'status','session',learner_session_state(s.id,p_family))||ack;
  INSERT INTO learner_command_receipts(actor_id,operation,idempotency_key,input_hash,result) VALUES(p_actor,p_action,p_key,h,result);
  RETURN jsonb_build_object('code','OK','status',CASE WHEN result->>'status'='Completed' THEN 200 ELSE 202 END,'result',result);
 END IF;
 RETURN jsonb_build_object('code','ACTION_INVALID','status',400);
END $function$;

CREATE OR REPLACE FUNCTION public.ifc_upload_gate(p_action text, p_actor uuid, p_resource uuid, p_input jsonb, p_key text DEFAULT NULL::text, p_attempt uuid DEFAULT NULL::uuid, p_etag text DEFAULT NULL::text)
 RETURNS jsonb
 LANGUAGE plpgsql
 SECURITY DEFINER
 SET search_path TO 'pg_catalog', 'public'
AS $function$
    DECLARE actor users; b buildings; intent ifc_upload_intents; attempt ifc_upload_attempts; r uuid; s uuid; failed_toolchain text; current_toolchain text;
     h text:=fet3d_jsonb_payload_hash(p_input); k text; result jsonb; failed_job uuid; failed_run uuid; failed_outcome text; qa jsonb;
    BEGIN
     PERFORM pg_advisory_xact_lock_shared(hashtextextended('fire3d:identity-management',0));
     SELECT * INTO actor FROM users WHERE id=p_actor AND is_active AND deleted_at IS NULL;
     IF actor.id IS NULL OR actor.role NOT IN('PlatformAdmin','OrganizationUser') THEN RETURN jsonb_build_object('code','FORBIDDEN','status',403); END IF;
     IF p_action='Initiate' THEN
      PERFORM pg_advisory_xact_lock(hashtextextended('ifc-upload:'||p_actor||':'||p_key,0));
      SELECT * INTO b FROM buildings WHERE id=p_resource AND deleted_at IS NULL AND is_active;
     ELSE
      SELECT * INTO intent FROM ifc_upload_intents WHERE revision_id=p_resource AND actor_id=p_actor;
      IF intent.revision_id IS NULL THEN RETURN jsonb_build_object('code','IFC_UPLOAD_INTENT_NOT_FOUND','status',404); END IF;
      SELECT * INTO b FROM buildings WHERE id=intent.building_id AND deleted_at IS NULL AND is_active;
     END IF;
     IF b.id IS NULL OR NOT EXISTS(SELECT 1 FROM organizations WHERE id=b.organization_id AND is_active AND deleted_at IS NULL)
      OR (actor.role='OrganizationUser' AND actor.organization_id IS DISTINCT FROM b.organization_id)
     THEN RETURN jsonb_build_object('code','NOT_FOUND','status',404); END IF;
     PERFORM pg_advisory_xact_lock(hashtextextended('fire3d:building:'||b.id,0));
     -- Re-read under the same resource lock used by archive/update.
     IF NOT EXISTS(SELECT 1 FROM buildings WHERE id=b.id AND is_active AND deleted_at IS NULL) THEN RETURN jsonb_build_object('code','NOT_FOUND','status',404); END IF;
     IF p_action<>'Initiate' THEN
      SELECT * INTO intent FROM ifc_upload_intents WHERE revision_id=p_resource AND actor_id=p_actor FOR UPDATE;
     END IF;
     IF p_action='Initiate' THEN
      SELECT * INTO intent FROM ifc_upload_intents WHERE actor_id=p_actor AND idempotency_key=p_key;
      IF intent.revision_id IS NOT NULL AND (intent.building_id IS DISTINCT FROM b.id OR intent.input_hash<>h) THEN RETURN jsonb_build_object('code','IDEMPOTENCY_KEY_CONFLICT','status',409); END IF;
      IF intent.revision_id IS NULL THEN
       -- #219: the latest Geometry run of this SHA-256 in the Organization failed on a blocking (Error/Critical) QA issue. The same bytes
       -- would fail again, so no revision, intent or worker run is spent; the answer names that run's blocking QA codes.
       SELECT j.id,vr.id,vr.outcome,pa.toolchain_version INTO failed_job,failed_run,failed_outcome,failed_toolchain
        FROM processing_jobs j JOIN revisions rv ON rv.id=j.revision_id JOIN buildings bb ON bb.id=rv.building_id
        JOIN validation_runs vr ON vr.job_id=j.id AND vr.processing_attempt_id=j.current_attempt_id
        JOIN processing_job_attempts pa ON pa.id=j.current_attempt_id
        WHERE bb.organization_id=b.organization_id AND j.kind='Geometry' AND j.input_hash=lower(p_input->>'sha256Hash')
        ORDER BY vr.created_at DESC,vr.id DESC LIMIT 1;
       -- Only while the same Geometry worker version would judge the bytes again: after a worker release (newest Geometry attempt has another
       -- toolchain_version) the file gets a new chance, so a worker bug that failed valid models never locks them out.
       SELECT a.toolchain_version INTO current_toolchain FROM processing_job_attempts a JOIN processing_jobs jj ON jj.id=a.processing_job_id
        WHERE jj.kind='Geometry' ORDER BY a.created_at DESC,a.id DESC LIMIT 1;
       IF failed_outcome='Failed' AND failed_toolchain IS NOT DISTINCT FROM current_toolchain THEN
        SELECT COALESCE(jsonb_agg(DISTINCT code ORDER BY code),'[]'::jsonb) INTO qa FROM revision_issues WHERE validation_run_id=failed_run AND severity IN('Error','Critical');
        IF jsonb_array_length(qa)>0 THEN
         INSERT INTO audit_logs(id,user_id,organization_id,actor_type,action,target_entity,target_id,correlation_id,new_values,created_at)
          VALUES(gen_random_uuid(),p_actor,b.organization_id,'User','Reject','buildings',b.id,gen_random_uuid(),
           jsonb_build_object('operation','IfcUploadRejected','code','IFC_SOURCE_ALREADY_FAILED','sha256',lower(p_input->>'sha256Hash'),
            'failedJobId',failed_job,'validationRunId',failed_run,'qaCodes',qa),now());
         RETURN jsonb_build_object('code','IFC_SOURCE_ALREADY_FAILED','status',409,'errors',jsonb_build_object('qaCodes',qa,
          'jobId',jsonb_build_array(failed_job::text),'validationRunId',jsonb_build_array(failed_run::text)));
        END IF;
       END IF;
       r:=gen_random_uuid(); k:='ifc/staging/'||b.organization_id||'/'||b.id||'/'||r||'.ifc';
       INSERT INTO revisions(id,building_id,organization_id,uploaded_by,version_label,primary_type,status,created_at,updated_at)
        VALUES(r,b.id,b.organization_id,p_actor,p_input->>'versionLabel','IFC','Draft',now(),now());
       INSERT INTO ifc_upload_intents(revision_id,building_id,organization_id,actor_id,idempotency_key,input_hash,staging_key,size,hash,filename,expires_at)
        VALUES(r,b.id,b.organization_id,p_actor,p_key,h,k,(p_input->>'fileSizeBytes')::bigint,p_input->>'sha256Hash',p_input->>'originalFilename',clock_timestamp()+interval '60 minutes') RETURNING * INTO intent;
       INSERT INTO ifc_object_cleanup(object_key,available_at) VALUES(k,intent.expires_at+interval '90 seconds');
       INSERT INTO audit_logs(id,user_id,organization_id,actor_type,action,target_entity,target_id,correlation_id,created_at)
        VALUES(gen_random_uuid(),p_actor,b.organization_id,'User','Create','revisions',r,gen_random_uuid(),now());
      END IF;
     ELSE
      IF p_input->>'objectKey'<>intent.staging_key OR (p_input->>'fileSizeBytes')::bigint<>intent.size
       OR p_input->>'sha256Hash'<>intent.hash OR p_input->>'originalFilename'<>intent.filename OR p_input->>'mimeType'<>'application/octet-stream'
      THEN RETURN jsonb_build_object('code','IFC_UPLOAD_INPUT_CONFLICT','status',409); END IF;
      IF intent.completed_at IS NOT NULL THEN
       IF intent.completion_hash<>h THEN RETURN jsonb_build_object('code','IDEMPOTENCY_KEY_CONFLICT','status',409); END IF;
       IF p_action IN('Claim','Reject') THEN RETURN jsonb_build_object('code','IFC_UPLOAD_ALREADY_COMPLETED','status',409); END IF;
       RETURN jsonb_build_object('code','OK','intent',jsonb_build_object('revisionId',intent.revision_id,'buildingId',b.id,'organizationId',b.organization_id,'actorId',p_actor,'stagingKey',intent.staging_key,'size',intent.size,'hash',intent.hash,'filename',intent.filename,'expiresAt',intent.expires_at,'completed',true));
      END IF;
      -- #214/#219: a content check (STEP header, FILE_SCHEMA, entity precheck) refused bytes whose SHA-256 matches the intent, so this intent can never pass. Remove the Draft revision,
      -- the intent and abandoned attempts; the cleanup worker deletes the staging object and candidate copies once nothing references them.
      -- Allowed after expiry too, so an intent that expired during inspection is still cleaned up.
      IF p_action='Reject' THEN
       IF p_input#>>'{rejection,code}' IS NULL OR p_input#>>'{rejection,code}' NOT IN('IFC_UNSUPPORTED_FORMAT','IFC_UNSUPPORTED_SCHEMA','IFC_PRECHECK_FAILED')
        OR jsonb_typeof(p_input#>'{rejection,details}') IS DISTINCT FROM 'object' OR length((p_input#>'{rejection,details}')::text)>4000
       THEN RAISE EXCEPTION 'Unknown IFC upload rejection'; END IF;
       IF EXISTS(SELECT 1 FROM ifc_upload_attempts WHERE revision_id=intent.revision_id AND state='Candidate' AND lease_until>clock_timestamp())
        THEN RETURN jsonb_build_object('code','IFC_UPLOAD_IN_PROGRESS','status',503,'retryAfter',1); END IF;
       UPDATE ifc_object_cleanup SET available_at=clock_timestamp()
        WHERE object_key=intent.staging_key OR object_key IN(SELECT final_key FROM ifc_upload_attempts WHERE revision_id=intent.revision_id);
       DELETE FROM ifc_upload_attempts WHERE revision_id=intent.revision_id;
       DELETE FROM ifc_upload_intents WHERE revision_id=intent.revision_id;
       DELETE FROM revisions WHERE id=intent.revision_id AND status='Draft';
       IF NOT FOUND THEN RAISE EXCEPTION 'Rejected IFC revision is no longer a Draft'; END IF;
       -- QuarantineStatus Rejected: no source document exists for a rejected upload, so the verdict lives in the audit row.
       INSERT INTO audit_logs(id,user_id,organization_id,actor_type,action,target_entity,target_id,correlation_id,new_values,created_at)
        VALUES(gen_random_uuid(),p_actor,b.organization_id,'User','Reject','revisions',intent.revision_id,gen_random_uuid(),
         jsonb_build_object('operation','IfcUploadRejected','code',p_input#>>'{rejection,code}','quarantineStatus','Rejected','buildingId',b.id,
          'sha256',intent.hash,'fileSizeBytes',intent.size,'filename',intent.filename,'details',p_input#>'{rejection,details}'),now());
       RETURN jsonb_build_object('code','OK');
      END IF;
      IF intent.expires_at<=clock_timestamp() THEN RETURN jsonb_build_object('code','IFC_UPLOAD_EXPIRED','status',410); END IF;
      IF p_action='Claim' THEN
       IF EXISTS(SELECT 1 FROM ifc_upload_attempts WHERE revision_id=intent.revision_id AND state='Candidate' AND lease_until>clock_timestamp())
        THEN RETURN jsonb_build_object('code','IFC_UPLOAD_IN_PROGRESS','status',503,'retryAfter',1); END IF;
       IF NULLIF(p_etag,'') IS NULL THEN RAISE EXCEPTION 'Missing inspected ETag'; END IF;
       r:=gen_random_uuid(); k:='ifc/source/'||intent.organization_id||'/'||intent.revision_id||'/'||r||'.ifc';
       INSERT INTO ifc_upload_attempts(id,revision_id,final_key,source_etag,input_hash,lease_until)
        VALUES(r,intent.revision_id,k,p_etag,h,clock_timestamp()+ifc_upload_candidate_lease(intent.size));
       INSERT INTO ifc_object_cleanup(object_key,available_at) VALUES(k,clock_timestamp()+ifc_upload_candidate_lease(intent.size));
       RETURN jsonb_build_object('code','OK','attempt',jsonb_build_object('id',r,'finalKey',k));
      ELSIF p_action='Adopt' THEN
       SELECT * INTO attempt FROM ifc_upload_attempts WHERE id=p_attempt AND revision_id=intent.revision_id FOR UPDATE;
       IF attempt.id IS NULL OR attempt.state<>'Candidate' OR attempt.lease_until<=clock_timestamp() OR attempt.input_hash<>h OR attempt.source_etag<>p_etag
        THEN RETURN jsonb_build_object('code','IFC_UPLOAD_ATTEMPT_EXPIRED','status',409); END IF;
       s:=gen_random_uuid();
       INSERT INTO source_documents(id,revision_id,uploaded_by,original_filename,file_size_bytes,storage_url,mime_type,sha256_hash,usage_rights,file_type,quarantine_status,created_at,upload_verified_at,source_etag)
        VALUES(s,intent.revision_id,p_actor,intent.filename,intent.size,attempt.final_key,'application/octet-stream',intent.hash,'Private','IFC','Accepted',now(),clock_timestamp(),p_etag);
       UPDATE revisions SET status='Uploaded',updated_at=now() WHERE id=intent.revision_id;
       UPDATE ifc_upload_intents SET completed_at=clock_timestamp(),completion_hash=h,final_key=attempt.final_key,source_document_id=s WHERE revision_id=intent.revision_id;
       UPDATE ifc_upload_attempts SET state='Adopted' WHERE id=attempt.id;
       UPDATE ifc_object_cleanup SET available_at=clock_timestamp() WHERE object_key=intent.staging_key;
       INSERT INTO audit_logs(id,user_id,organization_id,actor_type,action,target_entity,target_id,correlation_id,created_at)
        VALUES(gen_random_uuid(),p_actor,b.organization_id,'User','Update','revisions',intent.revision_id,gen_random_uuid(),now());
       RETURN jsonb_build_object('code','OK');
      ELSIF p_action<>'Read' THEN RAISE EXCEPTION 'Unknown IFC operation'; END IF;
     END IF;
     RETURN jsonb_build_object('code','OK','intent',jsonb_build_object('revisionId',intent.revision_id,'buildingId',b.id,'organizationId',b.organization_id,'actorId',p_actor,'stagingKey',intent.staging_key,'size',intent.size,'hash',intent.hash,'filename',intent.filename,'expiresAt',intent.expires_at,'completed',intent.completed_at IS NOT NULL));
    END $function$;

DO $grants$ DECLARE s record;r text;BEGIN
 FOREACH r IN ARRAY ARRAY['anon','authenticated'] LOOP IF EXISTS(SELECT 1 FROM pg_roles WHERE rolname=r) THEN
  EXECUTE format('REVOKE ALL ON FUNCTION ifc_upload_candidate_lease(bigint) FROM %I',r);END IF;END LOOP;
 FOR s IN SELECT * FROM audit_fix_permissions LOOP
  IF NOT s.had_create THEN EXECUTE format('REVOKE CREATE ON SCHEMA public FROM %I',s.role_name);END IF;
  IF s.changed THEN IF s.original_set IS NULL THEN EXECUTE format('REVOKE %I FROM %I',s.role_name,current_user);
  ELSE EXECUTE format('GRANT %I TO %I WITH SET %s,INHERIT %s',s.role_name,current_user,CASE WHEN s.original_set THEN 'TRUE' ELSE 'FALSE' END,CASE WHEN s.original_inherit THEN 'TRUE' ELSE 'FALSE' END);END IF;END IF;
 END LOOP;
END $grants$;
