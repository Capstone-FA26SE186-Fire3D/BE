CREATE TEMP TABLE processingleaseexpirationlimit_permissions(original_set boolean,original_inherit boolean,changed boolean,had_create boolean) ON COMMIT DROP;
DO $$ DECLARE os boolean;oi boolean;c boolean;BEGIN
 SELECT set_option,inherit_option INTO os,oi FROM pg_auth_members WHERE roleid='fet3d_ifc_upload_owner'::regrole AND member=current_user::regrole;
 c:=NOT pg_has_role(current_user,'fet3d_ifc_upload_owner','SET') OR NOT pg_has_role(current_user,'fet3d_ifc_upload_owner','USAGE');
 INSERT INTO processingleaseexpirationlimit_permissions VALUES(os,oi,c,has_schema_privilege('fet3d_ifc_upload_owner','public','CREATE'));
 IF c THEN EXECUTE format('GRANT fet3d_ifc_upload_owner TO %I WITH SET TRUE,INHERIT TRUE',current_user);END IF;
 GRANT CREATE ON SCHEMA public TO fet3d_ifc_upload_owner;
END $$;


ALTER TABLE processing_jobs ADD COLUMN consecutive_expirations integer NOT NULL DEFAULT 0 CHECK(consecutive_expirations>=0);
-- Count the tail before a possible active attempt. A manual restart previously required a failed attempt.
UPDATE processing_jobs j SET consecutive_expirations=(
 SELECT count(*) FROM processing_job_attempts a WHERE a.processing_job_id=j.id AND a.status='Expired'
 AND a.attempt_number>coalesce((SELECT max(b.attempt_number) FROM processing_job_attempts b
    WHERE b.processing_job_id=j.id AND b.status IN ('Succeeded','Failed')),0)
) WHERE j.status IN ('Queued','Running');

-- Both callers already hold the building and job locks.
CREATE FUNCTION processing_expire_attempt(p_job uuid,p_attempt uuid) RETURNS boolean
LANGUAGE plpgsql SET search_path=pg_catalog,public AS $$
DECLARE n integer; cap integer:=coalesce(nullif(current_setting('fire3d.lease_limit',true),'')::integer,3);
BEGIN
 IF cap<1 THEN RAISE EXCEPTION 'Invalid lease limit'; END IF;
 -- A queue may predate the migration or a lower configured limit. Never count its expiry twice.
 SELECT consecutive_expirations INTO n FROM processing_jobs
 WHERE id=p_job AND current_attempt_id=p_attempt AND status='Queued' FOR UPDATE;
 IF NOT FOUND THEN
  UPDATE processing_job_attempts SET status='Expired',finished_at=clock_timestamp()
  WHERE id=p_attempt AND processing_job_id=p_job AND status='Running' AND lease_until<=clock_timestamp();
  IF NOT FOUND THEN RAISE EXCEPTION 'Stale lease transition';END IF;
  UPDATE processing_jobs SET consecutive_expirations=consecutive_expirations+1
  WHERE id=p_job AND current_attempt_id=p_attempt AND status='Running' RETURNING consecutive_expirations INTO STRICT n;
 END IF;
 IF n<cap THEN RETURN false;END IF;
 UPDATE processing_jobs SET status='Failed',finished_at=clock_timestamp(),error_message='WORKER_LEASE_EXHAUSTED' WHERE id=p_job;
 UPDATE processing_job_attempts SET error_message='WORKER_LEASE_EXHAUSTED' WHERE id=p_attempt;
 INSERT INTO audit_logs(id,organization_id,actor_type,action,target_entity,target_id,correlation_id,new_values,created_at)
 SELECT gen_random_uuid(),b.organization_id,'System','Update','ProcessingJob',p_job,gen_random_uuid(),
  jsonb_build_object('attemptId',p_attempt,'status','Failed','errorCode','WORKER_LEASE_EXHAUSTED','expirations',n),clock_timestamp()
 FROM processing_jobs j JOIN revisions r ON r.id=j.revision_id JOIN buildings b ON b.id=r.building_id WHERE j.id=p_job;
 RETURN true;
END $$;
ALTER FUNCTION processing_expire_attempt(uuid,uuid) OWNER TO fet3d_ifc_upload_owner;
REVOKE ALL ON FUNCTION processing_expire_attempt(uuid,uuid) FROM PUBLIC;
DO $$ DECLARE r text; BEGIN
 FOR r IN SELECT rolname FROM pg_roles WHERE rolname IN ('anon','authenticated','service_role') LOOP
  EXECUTE format('REVOKE ALL ON FUNCTION processing_expire_attempt(uuid,uuid) FROM %I',r);
 END LOOP;
END $$;

DO $patch$
DECLARE def text:=replace(pg_get_functiondef('public.processing_dispatch_gate(text,text,uuid,uuid)'::regprocedure),E'\r\n',E'\n');
 needle text:=$old$UPDATE processing_job_attempts SET status='Expired',finished_at=clock_timestamp() WHERE id=a.id;$old$;
BEGIN
 IF length(def)-length(replace(def,needle,'')) <> length(needle) THEN
   RAISE EXCEPTION 'Unexpected definition of processing_dispatch_gate(text,text,uuid,uuid)';
 END IF;
 EXECUTE replace(def,needle,$new$IF processing_expire_attempt(j.id,a.id) THEN RETURN jsonb_build_object('code','OK'); END IF;$new$);
END $patch$;

DO $patch$
DECLARE def text:=replace(pg_get_functiondef('public.processing_worker_gate_before_streams(text,uuid,jsonb)'::regprocedure),E'\r\n',E'\n');
 needle text:=$old$IF a.status='Running' THEN UPDATE processing_job_attempts SET status='Expired',finished_at=clock_timestamp() WHERE id=a.id; END IF;$old$;
BEGIN
 IF length(def)-length(replace(def,needle,'')) <> length(needle) THEN
   RAISE EXCEPTION 'Unexpected definition of processing_worker_gate_before_streams(text,uuid,jsonb)';
 END IF;
 EXECUTE replace(def,needle,$new$IF a.status='Running' OR (j.status='Queued' AND a.status='Expired' AND j.consecutive_expirations>0) THEN
   IF processing_expire_attempt(j.id,a.id) THEN RETURN jsonb_build_object('code','WORKER_LEASE_EXHAUSTED','status',409); END IF;
  END IF;$new$);
END $patch$;

DO $patch$
DECLARE def text:=replace(pg_get_functiondef('public.requeue_processing_job_before_stream_retry(uuid,text,text)'::regprocedure),E'\r\n',E'\n');
 needle text:=$old$SET status='Queued',finished_at=NULL,error_message=NULL$old$;
BEGIN
 IF length(def)-length(replace(def,needle,'')) <> length(needle) THEN
   RAISE EXCEPTION 'Unexpected definition of requeue_processing_job_before_stream_retry(uuid,text,text)';
 END IF;
 EXECUTE replace(def,needle,$new$SET status='Queued',finished_at=NULL,error_message=NULL,consecutive_expirations=0$new$);
END $patch$;

DO $$ DECLARE s record; BEGIN
 SELECT * INTO s FROM processingleaseexpirationlimit_permissions;
 IF NOT s.had_create THEN REVOKE CREATE ON SCHEMA public FROM fet3d_ifc_upload_owner;END IF;
 IF s.changed THEN IF s.original_set IS NULL THEN EXECUTE format('REVOKE fet3d_ifc_upload_owner FROM %I',current_user);
 ELSE EXECUTE format('GRANT fet3d_ifc_upload_owner TO %I WITH SET %s,INHERIT %s',current_user,CASE WHEN s.original_set THEN 'TRUE' ELSE 'FALSE' END,CASE WHEN s.original_inherit THEN 'TRUE' ELSE 'FALSE' END);END IF;END IF;
END $$;
