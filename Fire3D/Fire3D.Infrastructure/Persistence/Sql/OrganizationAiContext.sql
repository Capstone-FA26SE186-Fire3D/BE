CREATE TEMP TABLE aicontext_perm(original_set boolean,original_inherit boolean,changed boolean,had_create boolean) ON COMMIT DROP;
DO $$ DECLARE os boolean;oi boolean;c boolean;BEGIN
 SELECT set_option,inherit_option INTO os,oi FROM pg_auth_members WHERE roleid='fet3d_ifc_upload_owner'::regrole AND member=current_user::regrole;
 c:=NOT pg_has_role(current_user,'fet3d_ifc_upload_owner','SET') OR NOT pg_has_role(current_user,'fet3d_ifc_upload_owner','USAGE');
 INSERT INTO aicontext_perm VALUES(os,oi,c,has_schema_privilege('fet3d_ifc_upload_owner','public','CREATE'));
 IF c THEN EXECUTE format('GRANT fet3d_ifc_upload_owner TO %I WITH SET TRUE,INHERIT TRUE',current_user);END IF;
 GRANT CREATE ON SCHEMA public TO fet3d_ifc_upload_owner;
END $$;

-- #273. Resolve only IDs in the caller's organization. A fresh pin is compared
-- on every guarded path. No new store, geometry read, or network round trip.
CREATE FUNCTION ai_building_context(org uuid, req jsonb, bim jsonb)
RETURNS jsonb LANGUAGE plpgsql SET search_path=pg_catalog,public,pg_temp AS $context$
DECLARE
 c jsonb:=jsonb_strip_nulls(req->'context');
 b buildings; d scenario_drafts; f fire_infrastructures;
 draft_row record; etag text; rev uuid; infra uuid; attempt uuid; sc uuid;
 facts jsonb; scope jsonb; plan jsonb; changes jsonb:=c->'changes';
 missing constant jsonb:='{"code":"AI_CONTEXT_NOT_FOUND","status":404}';
 stale constant jsonb:='{"code":"AI_CONTEXT_STALE","status":409}';
 invalid constant jsonb:='{"code":"AI_CONTEXT_UNAVAILABLE","status":409}';
BEGIN
 IF c IS NULL THEN RETURN jsonb_build_object('scope',NULL); END IF;
 IF c->'version' IS DISTINCT FROM '1'::jsonb OR NOT c?'buildingId'
    OR (req->>'buildingId' IS NOT NULL AND req->>'buildingId'<>c->>'buildingId')
    OR (req->>'revisionId' IS NOT NULL AND req->>'revisionId' IS DISTINCT FROM c->>'revisionId')
    OR (req->>'infrastructureId' IS NOT NULL AND req->>'infrastructureId' IS DISTINCT FROM c->>'infrastructureId')
 THEN RETURN invalid; END IF;
 SELECT * INTO b FROM buildings WHERE id=(c->>'buildingId')::uuid AND organization_id=org AND is_active AND deleted_at IS NULL;
 IF NOT FOUND THEN RETURN missing; END IF;
 sc:=(c->>'scenarioId')::uuid;
 IF sc IS NOT NULL AND NOT EXISTS(SELECT FROM scenarios WHERE id=sc AND building_id=b.id AND organization_id=org)
 THEN RETURN missing; END IF;

 rev:=coalesce((c->>'revisionId')::uuid,(bim->>'revisionId')::uuid);
 infra:=coalesce((c->>'infrastructureId')::uuid,(bim#>>'{infrastructure,id}')::uuid);
 IF c?'draftId' THEN
   IF sc IS NULL OR NOT (c ?& ARRAY['draftEtag','revisionId']) THEN RETURN invalid; END IF;
   SELECT x AS draft, '"'||x.xmin::text||'"' AS tag INTO draft_row FROM scenario_drafts x
    WHERE id=(c->>'draftId')::uuid AND scenario_id=sc AND building_id=b.id AND organization_id=org;
   IF NOT FOUND THEN RETURN missing; END IF;
   d:=draft_row.draft; etag:=draft_row.tag;
   IF etag IS DISTINCT FROM c->>'draftEtag' OR d.revision_id IS DISTINCT FROM rev
      OR d.infrastructure_id IS DISTINCT FROM infra OR d.infrastructure_id IS DISTINCT FROM (c->>'infrastructureId')::uuid
   THEN RETURN stale; END IF;
   plan:=jsonb_strip_nulls(jsonb_build_object('audience',d.state->'audience','workingHours',d.state->'workingHours',
     'assumption.time',d.state#>'{assumption,time}','assumption.location',d.state#>'{assumption,location}',
     'assumption.cause',d.state#>'{assumption,cause}','assumption.peoplePresent',d.state#>'{assumption,peoplePresent}'));
   IF changes IS NOT NULL AND (jsonb_typeof(changes)<>'object' OR changes='{}' OR
     changes-ARRAY['audience','workingHours','assumption.time','assumption.location','assumption.cause','assumption.peoplePresent']<>'{}')
   THEN RETURN invalid; END IF;
 ELSIF c ?| ARRAY['draftEtag','changes'] THEN RETURN invalid;
 END IF;

 IF infra IS NOT NULL THEN
   SELECT * INTO f FROM fire_infrastructures WHERE id=infra AND building_id=b.id AND organization_id=org;
   IF NOT FOUND THEN RETURN missing; END IF;
   IF f.status<>'Approved' OR (rev IS NOT NULL AND rev<>f.revision_id) THEN RETURN stale; END IF;
   rev:=f.revision_id;
 END IF;
 IF rev IS NOT NULL THEN
   IF NOT EXISTS(SELECT FROM revisions WHERE id=rev AND building_id=b.id AND organization_id=org) THEN RETURN missing; END IF;
   IF NOT EXISTS(SELECT FROM revisions WHERE id=rev AND status IN('ReadyForScenario','ConfirmedForTraining')) THEN RETURN stale; END IF;
   attempt:=accepted_geometry_attempt(rev);
   IF attempt IS NULL OR (bim IS NOT NULL AND NOT EXISTS(
      SELECT FROM revision_artifacts WHERE revision_id=rev AND attempt_id=attempt
       AND id=(bim#>>'{geometry,artifactId}')::uuid AND sha256_hash=bim#>>'{geometry,sha256Hash}'))
   THEN RETURN stale; END IF;
 END IF;

 -- Keep version/identity separate from the small, allowlisted adapter projection.
 scope:=jsonb_strip_nulls(jsonb_build_object('buildingId',b.id,'buildingVersion',extract(epoch FROM b.updated_at),
   'category',b.building_type,'floors',b.total_floors,'scenarioId',sc,'draftId',d.id,'draftEtag',etag,
   'revisionId',rev,'attemptId',attempt,'infrastructureId',infra,'infrastructureVersion',f.row_revision));
 facts:=jsonb_strip_nulls(jsonb_build_object('source','declared','category',b.building_type,
    'floors',b.total_floors,'building_version',extract(epoch FROM b.updated_at),'draft_etag',etag,'plan',plan,'selected_changes',changes));
 IF bim IS NULL THEN
   facts:=facts||jsonb_strip_nulls(jsonb_build_object('revision_id',rev,'approved_version',f.version_number,
     'approved_item_count',jsonb_array_length(f.items)));
 END IF;
 RETURN jsonb_build_object('scope',scope,'facts',facts);
EXCEPTION WHEN data_exception THEN RETURN invalid;
END $context$;


-- #274. Resolve exactly one referenced answer. Never follow its own history.
CREATE FUNCTION ai_prior_answer(who uuid,org uuid,scope jsonb,ref uuid)
RETURNS jsonb LANGUAGE plpgsql SET search_path=pg_catalog,public,pg_temp AS $prior$
DECLARE prev ai_requests; q text; a text;
BEGIN
 SELECT * INTO prev FROM ai_requests
 WHERE id=ref AND actor_user_id=who AND organization_id=org AND audience='organization'
   AND operation='Answer' AND status='Succeeded' AND result_type='KnowledgeAnswer'
   AND failure_code IS NULL AND result->>'status'='Answered'
   AND jsonb_array_length(result->'citations')>0 AND input#>>'{context,changes}' IS NULL;
 IF NOT FOUND OR coalesce(prev.input->'_scope','null'::jsonb) IS DISTINCT FROM scope THEN RETURN NULL; END IF;
 IF EXISTS(SELECT FROM jsonb_array_elements(prev.result->'citations') c
    WHERE NOT EXISTS(SELECT FROM ai_eligible_sources(org) s
       JOIN jsonb_array_elements(prev.sources) p ON p->>'kind'=s.kind AND p->>'id'=s.id::text AND p->>'versionId'=s.version_id::text
       WHERE s.id::text=c->>'documentId' AND s.version_id::text=c->>'documentVersion')) THEN RETURN NULL; END IF;
 q:=prev.input->>'question'; a:=prev.result->>'answer';
 IF nullif(btrim(q),'') IS NULL OR nullif(btrim(a),'') IS NULL THEN RETURN NULL; END IF;
 RETURN jsonb_build_object('question',q,'answer',a);
END $prior$;

-- Pin only identities. Text for the previous pair is not copied into ai_requests.
CREATE FUNCTION ai_org_supplement(who uuid,org uuid,req jsonb,bim jsonb,input_cap int DEFAULT 500)
RETURNS jsonb LANGUAGE plpgsql SET search_path=pg_catalog,public,pg_temp AS $extra$
DECLARE pin jsonb; h jsonb:=req->'history'; pair jsonb; cap int;
 missing constant jsonb:='{"code":"AI_CONTEXT_NOT_FOUND","status":404}';
 invalid constant jsonb:='{"code":"AI_CONTEXT_UNAVAILABLE","status":409}';
BEGIN
 IF NOT EXISTS(SELECT FROM users u JOIN organizations o ON o.id=u.organization_id
   WHERE u.id=who AND o.id=org AND u.role='OrganizationUser' AND u.is_active AND u.deleted_at IS NULL
    AND o.is_active AND o.deleted_at IS NULL) THEN RETURN missing; END IF;
 pin:=ai_building_context(org,req,bim);
 IF pin?'code' THEN RETURN pin; END IF;
 IF req?'_scope' AND req->'_scope' IS DISTINCT FROM pin->'scope' THEN
   RETURN '{"code":"AI_CONTEXT_STALE","status":409}';
 END IF;
 IF h IS NOT NULL THEN
   cap:=(h->>'maxTokens')::integer;
   IF h->'version' IS DISTINCT FROM '1'::jsonb OR cap IS NULL OR cap NOT BETWEEN 1 AND 500
      OR jsonb_array_length(h->'requestIds') IS DISTINCT FROM 1
      OR req#>>'{context,changes}' IS NOT NULL OR (bim IS NOT NULL AND NOT req?'context')
   THEN RETURN invalid; END IF;
   pair:=ai_prior_answer(who,org,pin->'scope',(h#>>'{requestIds,0}')::uuid);
   IF pair IS NULL THEN RETURN missing; END IF;
 END IF;
 RETURN jsonb_build_object('scope',pin->'scope','data',jsonb_strip_nulls(jsonb_build_object(
   'version',1,'context',pin->'facts','max_context_tokens',CASE WHEN req?'context' THEN least(500,input_cap) END,
   'history',pair,'max_history_tokens',CASE WHEN pair IS NOT NULL THEN least(cap,input_cap) END,'max_generation_calls',1)));
EXCEPTION WHEN data_exception THEN RETURN invalid;
END $extra$;

CREATE FUNCTION ai_org_visible(r ai_requests)
RETURNS boolean LANGUAGE plpgsql SET search_path=pg_catalog,public,pg_temp AS $visible$
BEGIN
 IF NOT r.input?'_scope' THEN RETURN true; END IF;
 RETURN NOT (ai_org_supplement(r.actor_user_id,r.organization_id,r.input,r.bim)?'code');
END $visible$;

CREATE FUNCTION ai_org_capabilities(op text,unit text,reserve int,ready jsonb)
RETURNS jsonb LANGUAGE plpgsql SET search_path=pg_catalog,public,pg_temp AS $caps$
DECLARE k text:=CASE op WHEN 'Answer' THEN 'answer' ELSE 'scenarioDraft' END;
 t jsonb;
BEGIN
 IF unit IS DISTINCT FROM 'tokens' OR ready->k IS DISTINCT FROM 'true'::jsonb THEN RETURN '{}'; END IF;
 SELECT terms INTO t FROM ai_budget_versions ORDER BY revision DESC LIMIT 1;
 IF (t->>'mode' IN ('Live','Test') AND (t->>'providerVerified')::boolean
     AND reserve BETWEEN (t->>'maxOutput')::int+1 AND (t->>'maxTokens')::int) IS NOT TRUE THEN RETURN '{}'; END IF;
 RETURN '{"contextVersion":1}'::jsonb || CASE WHEN ready->(k||'History')='true'::jsonb
    THEN jsonb_build_object('historyVersion',1,'maxHistoryPairs',1,
       'maxHistoryTokens',least(500,reserve-(t->>'maxOutput')::int)) ELSE '{}'::jsonb END;
END $caps$;

-- Preserve the deployed gates and their grants. Every replacement must match once.
DO $patch$
DECLARE def text:=pg_get_functiondef('public.ai_org_gate(text,uuid,uuid,uuid,jsonb,text)'::regprocedure);
BEGIN
 def:=ai_accounting_replace(def,$old$DECLARE offer jsonb;$old$,$new$DECLARE extra jsonb; req jsonb; offer jsonb;$new$);
 def:=ai_accounting_replace(def,$old$>=p.reserve_units) END item$old$,$new$>=p.reserve_units)
   || ai_org_capabilities(o.op,p.quota_unit,p.reserve_units,p_input) END item$new$);
 def:=ai_accounting_replace(def,$old$WHERE id=p_resource AND organization_id=org.id;$old$,$new$WHERE id=p_resource AND organization_id=org.id
    AND (NOT input?'_scope' OR actor_user_id=p_actor);
   IF r.id IS NOT NULL AND r.input?'_scope' AND NOT ai_org_visible(r) THEN
      RETURN jsonb_build_object('code','AI_CONTEXT_STALE','status',409);
   END IF;
   IF p_input->'history'='true'::jsonb AND r.actor_user_id=p_actor AND r.operation='Answer'
      AND ai_prior_answer(p_actor,org.id,coalesce(r.input->'_scope','null'::jsonb),r.id) IS NOT NULL THEN
      RETURN jsonb_build_object('code','OK','result',ai_request_view(r.id,'organization')||'{"historyEligible":true}'::jsonb);
   END IF;$new$);
 def:=ai_accounting_replace(def,$old$(receipt.result->>'requestId')::uuid AND organization_id=org.id;$old$,$new$(receipt.result->>'requestId')::uuid AND organization_id=org.id;
   IF r.input?'_scope' AND NOT ai_org_visible(r) THEN RETURN jsonb_build_object('code','AI_CONTEXT_STALE','status',409); END IF;$new$);
 def:=ai_accounting_replace(def,$old$IF p_input->>'operation'='ScenarioDraft' THEN$old$,$new$
 req:=p_input->'request';
 IF req ?| ARRAY['_scope','_family'] THEN RETURN jsonb_build_object('code','VALIDATION_ERROR','status',422); END IF;
 IF p_input->>'operation'='ScenarioDraft' THEN$new$);
 def:=ai_accounting_replace(def,$old$IF offer ? 'code' THEN RETURN offer; END IF;$old$,$new$IF offer ? 'code' THEN RETURN offer; END IF;
 IF req ?| ARRAY['context','history'] THEN
   IF NOT (offer?'hold') OR pol.quota_unit<>'tokens' OR (offer#>>'{terms,providerVerified}')::boolean IS NOT TRUE THEN
      RETURN jsonb_build_object('code','AI_CONTEXT_UNAVAILABLE','status',409);
   END IF;
   IF NOT fet3d_live_family(p_actor,p_family) THEN RETURN jsonb_build_object('code','UNAUTHORIZED','status',401); END IF;
   IF (req#>>'{history,maxTokens}')::int > pol.reserve_units-(offer#>>'{terms,maxOutput}')::int THEN
     RETURN jsonb_build_object('code','AI_CONTEXT_UNAVAILABLE','status',409);
   END IF;
   extra:=ai_org_supplement(p_actor,org.id,req,pinned_bim);
   IF extra?'code' THEN RETURN extra; END IF;
   req:=req||jsonb_build_object('_scope',extra->'scope','_family',p_family);
   offer:=jsonb_set(offer,'{terms,maxCalls}','1');
 END IF;$new$);
 def:=ai_accounting_replace(def,$old$'Accepted',p_input->'request',h,pinned,pinned_bim$old$,$new$'Accepted',req,
    CASE WHEN extra IS NULL THEN h ELSE fet3d_jsonb_payload_hash(p_input||jsonb_build_object('pin',extra->'scope')) END,pinned,pinned_bim$new$);
 EXECUTE def;
END $patch$;

DO $patch$
DECLARE def text:=pg_get_functiondef('public.ai_org_request_list_gate(uuid,uuid,jsonb)'::regprocedure);
BEGIN
 def:=ai_accounting_replace(def,$old$AND (NOT mine OR actor_user_id=p_actor)$old$,$new$AND (NOT mine OR actor_user_id=p_actor)
   AND (NOT input?'_scope' OR actor_user_id=p_actor)$new$);
 EXECUTE def;
END $patch$;
DO $patch$
DECLARE def text:=pg_get_functiondef('public.ai_request_view(uuid,text)'::regprocedure);
BEGIN
 def:=ai_accounting_replace(def,$old$base:=jsonb_build_object('requestId'$old$,$new$
 IF p_viewer='organization' AND r.input?'_scope' AND NOT ai_org_visible(r) THEN
   r.input:='{}'; r.sources:='[]'; r.bim:=NULL; r.failure_code:='AI_CONTEXT_STALE'; withheld:=true;
 END IF;
 base:=jsonb_build_object('requestId'$new$);
 def:=ai_accounting_replace(def,$old$'resultWithheld',CASE WHEN p_viewer='trainee'$old$,$new$'resultWithheld',CASE WHEN withheld OR p_viewer='trainee'$new$);
 EXECUTE def;
END $patch$;


-- Validate the adapter's exact tokenizer report. Both counts are already
-- included in inputTokens. Invalid reports go to reconciliation, never retry.
CREATE FUNCTION ai_supplement_usage(req jsonb,body jsonb,input_cap integer)
RETURNS boolean LANGUAGE plpgsql IMMUTABLE SET search_path=pg_catalog AS $usage$
DECLARE u jsonb:=body->'supplement'; ctx integer; hist integer; pairs integer;
BEGIN
 ctx:=(u->>'contextTokens')::integer;
 hist:=(u->>'historyTokens')::integer;
 pairs:=(u->>'historyPairs')::integer;
 RETURN (ctx BETWEEN 0 AND 500 AND (ctx>0)=(req?'context')
  AND hist BETWEEN 0 AND coalesce((req#>>'{history,maxTokens}')::integer,0)
  AND pairs IN (0,1) AND (pairs=1)=(hist>0)
  AND (body#>>'{usage,inputTokens}')::bigint BETWEEN ctx+hist AND input_cap
  AND jsonb_array_length(body#>'{accounting,calls}')=1
  AND body#>>'{accounting,calls,0,retry}'='false') IS TRUE;
EXCEPTION WHEN data_exception THEN RETURN false;
END $usage$;

DO $patch$
DECLARE def text:=pg_get_functiondef('public.ai_worker_gate(text,text,uuid,uuid,jsonb)'::regprocedure);
BEGIN
 def:=ai_accounting_replace(def,$old$DECLARE r ai_requests;$old$,$new$DECLARE extra jsonb; r ai_requests;$new$);
 def:=ai_accounting_replace(def,$old$UPDATE ai_requests SET status=CASE WHEN phase='Dispatch'$old$,$new$
 IF r.input?'_scope' AND phase='Dispatch' THEN
   extra:=ai_org_supplement(r.actor_user_id,r.organization_id,r.input,r.bim,
      (SELECT r.reserved_units-(terms->>'maxOutput')::int FROM ai_charge_holds WHERE request_id=r.id));
   IF extra?'code' OR NOT fet3d_live_family(r.actor_user_id,(r.input->>'_family')::uuid) THEN
     PERFORM ai_release_request(r.id,stamp);
     UPDATE ai_charge_holds SET actual_vnd=0 WHERE request_id=r.id AND report IS NULL;
     UPDATE ai_requests SET status='Failed',failure_code=coalesce(extra->>'code','AI_CONTEXT_NOT_FOUND'),
       completed_at=stamp,updated_at=stamp,revision=revision+1 WHERE id=r.id;
     RETURN jsonb_build_object('code','SKIPPED');
   END IF;
 END IF;
 UPDATE ai_requests SET status=CASE WHEN phase='Dispatch'$new$);
 def:=ai_accounting_replace(def,$old$'attempt',r.attempts) ||$old$,$new$'attempt',r.attempts) ||
   CASE WHEN extra IS NULL THEN '{}'::jsonb ELSE jsonb_build_object('supplement',extra->'data') END ||$new$);
 def:=ai_accounting_replace(def,$old$units:=ai_verified_units(r.id,p_input);$old$,$new$
   IF r.input?'_scope' AND NOT ai_supplement_usage(r.input,p_input,
      (SELECT r.reserved_units-(terms->>'maxOutput')::int FROM ai_charge_holds WHERE request_id=r.id)) THEN
     units:=NULL;
   ELSE
     units:=ai_verified_units(r.id,p_input);
   END IF;
   IF r.input?'_scope' AND units IS NOT NULL AND
      (NOT ai_org_visible(r) OR NOT fet3d_live_family(r.actor_user_id,(r.input->>'_family')::uuid)) THEN
     -- The call did cost the platform money. Do not expose a stale reply or charge the user.
     PERFORM ai_release_request(r.id,stamp);
     UPDATE ai_requests SET status='Failed',failure_code='AI_CONTEXT_STALE',lease_token=NULL,lease_until=NULL,
       completed_at=stamp,updated_at=stamp,revision=revision+1,provider_result=NULL,
       technical_usage=(p_input->'usage')||(p_input->'supplement') WHERE id=r.id;
     RETURN jsonb_build_object('code','OK','result',jsonb_build_object('requestId',r.id,'status','Failed','failureCode','AI_CONTEXT_STALE'));
   END IF;$new$);
 def:=ai_accounting_replace(def,$old$provider_result=p_input,$old$,$new$provider_result=CASE WHEN r.input?'_scope' THEN
   jsonb_build_object('usage',p_input->'usage','supplement',p_input->'supplement') ELSE p_input END,$new$);
 def:=ai_accounting_replace(def,$old$'outputTokens',p_input->'usage'->'outputTokens')),$old$,$new$'outputTokens',p_input->'usage'->'outputTokens'))
   || CASE WHEN r.input?'_scope' THEN p_input->'supplement' ELSE '{}'::jsonb END,$new$);
 def:=ai_accounting_replace(def,$old$'AI_REVISION_NOT_PINNED','AI_SOURCES_PREPARING')$old$,$new$'AI_REVISION_NOT_PINNED','AI_SOURCES_PREPARING',
   'AI_CONTEXT_TOO_LARGE','AI_CONTEXT_UNAVAILABLE','AI_HISTORY_RESTATE')$new$);
 EXECUTE def;
 def:=pg_get_functiondef('public.ai_hold_transition()'::regprocedure);
 def:=ai_accounting_replace(def,$old$'AI_PROVIDER_REJECTED','AI_SOURCES_PREPARING'$old$,$new$'AI_PROVIDER_REJECTED','AI_SOURCES_PREPARING',
    'AI_CONTEXT_TOO_LARGE','AI_CONTEXT_UNAVAILABLE','AI_HISTORY_RESTATE'$new$);
 EXECUTE def;
END $patch$;


-- Helpers are called inside the existing SECURITY DEFINER gates only.
DO $acl$ DECLARE sig regprocedure; role_name text;
BEGIN
 FOREACH sig IN ARRAY ARRAY[
  'public.ai_building_context(uuid,jsonb,jsonb)'::regprocedure,
  'public.ai_prior_answer(uuid,uuid,jsonb,uuid)'::regprocedure,
  'public.ai_org_supplement(uuid,uuid,jsonb,jsonb,int)'::regprocedure,
  'public.ai_org_visible(ai_requests)'::regprocedure,
  'public.ai_org_capabilities(text,text,int,jsonb)'::regprocedure,
  'public.ai_supplement_usage(jsonb,jsonb,integer)'::regprocedure] LOOP
   EXECUTE format('REVOKE ALL ON FUNCTION %s FROM PUBLIC',sig);
   FOR role_name IN SELECT rolname FROM pg_roles WHERE rolname IN
     ('anon','authenticated','fire3d_api','fet3d_backend_executor','service_role') LOOP
     EXECUTE format('REVOKE ALL ON FUNCTION %s FROM %I',sig,role_name);
   END LOOP;
   EXECUTE format('GRANT EXECUTE ON FUNCTION %s TO fet3d_ifc_upload_owner',sig);
 END LOOP;
END $acl$;
DO $grants$ DECLARE s record;BEGIN
 SELECT * INTO s FROM aicontext_perm;
 IF NOT s.had_create THEN REVOKE CREATE ON SCHEMA public FROM fet3d_ifc_upload_owner;END IF;
 IF s.changed THEN IF s.original_set IS NULL THEN EXECUTE format('REVOKE fet3d_ifc_upload_owner FROM %I',current_user);
 ELSE EXECUTE format('GRANT fet3d_ifc_upload_owner TO %I WITH SET %s,INHERIT %s',current_user,CASE WHEN s.original_set THEN 'TRUE' ELSE 'FALSE' END,CASE WHEN s.original_inherit THEN 'TRUE' ELSE 'FALSE' END);END IF;END IF;
END $grants$;
