CREATE TEMP TABLE aibudget_perm(original_set boolean,original_inherit boolean,changed boolean,had_create boolean) ON COMMIT DROP;
DO $$ DECLARE os boolean;oi boolean;c boolean;BEGIN
 SELECT set_option,inherit_option INTO os,oi FROM pg_auth_members WHERE roleid='fet3d_ifc_upload_owner'::regrole AND member=current_user::regrole;
 c:=NOT pg_has_role(current_user,'fet3d_ifc_upload_owner','SET') OR NOT pg_has_role(current_user,'fet3d_ifc_upload_owner','USAGE');
 INSERT INTO aibudget_perm VALUES(os,oi,c,has_schema_privilege('fet3d_ifc_upload_owner','public','CREATE'));
 IF c THEN EXECUTE format('GRANT fet3d_ifc_upload_owner TO %I WITH SET TRUE,INHERIT TRUE',current_user);END IF;
 GRANT CREATE ON SCHEMA public TO fet3d_ifc_upload_owner;
END $$;

-- Immutable configurations. No configuration means legacy dispatch. Pause blocks NEW work
-- while the worker continues settling the pinned contracts on in-flight requests.
CREATE TABLE ai_budget_versions(
 revision bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
 actor_id uuid NOT NULL REFERENCES users(id),
 terms jsonb NOT NULL CHECK (jsonb_typeof(terms)='object'),
 created_at timestamptz NOT NULL DEFAULT clock_timestamp()
);
REVOKE ALL ON ai_budget_versions FROM PUBLIC,fire3d_api;
GRANT SELECT,INSERT ON ai_budget_versions TO fet3d_ifc_upload_owner;
GRANT USAGE ON SEQUENCE ai_budget_versions_revision_seq TO fet3d_ifc_upload_owner;
CREATE INDEX ai_charge_recent ON ai_charge_holds(created_at);

CREATE FUNCTION ai_budget_offer(who uuid, op text, ctx jsonb, units int, unit text, stamp timestamptz, submitting boolean)
RETURNS jsonb LANGUAGE plpgsql SET search_path=pg_catalog,public,pg_temp AS $$
DECLARE
 t jsonb; d date:=(stamp AT TIME ZONE 'Asia/Ho_Chi_Minh')::date;
 m date:=date_trunc('month',d)::date; org uuid; training uuid; funding text;
 hold bigint; monthly numeric; daily numeric; pool numeric; pool_limit bigint; actor_count int; running int;
 denied jsonb:=jsonb_build_object('code','AI_TRAINEE_BUDGET_EXHAUSTED','status',409);
BEGIN
 IF submitting THEN PERFORM pg_advisory_xact_lock(hashtextextended('fire3d:ai-subsidy',0)); END IF;
 SELECT terms||jsonb_build_object('revision',revision) INTO t FROM ai_budget_versions ORDER BY revision DESC LIMIT 1;
 IF op='TraineeAnswer' THEN
  CASE coalesce(ctx->>'kind','None')
    WHEN 'Training' THEN
     training:=(ctx->>'trainingId')::uuid;
     IF ai_trainee_training_snapshot(who,training) IS NULL THEN RETURN jsonb_build_object('code','AI_CONTEXT_NOT_FOUND','status',404); END IF;
    WHEN 'Result' THEN
     training:=(ai_trainee_result_snapshot(who,(ctx->>'sessionId')::uuid)->>'trainingId')::uuid;
     IF training IS NULL THEN RETURN jsonb_build_object('code','AI_CONTEXT_NOT_FOUND','status',404); END IF;
    WHEN 'Learn' THEN
     IF learn_rag_eligible((ctx->>'postId')::uuid,(ctx->>'versionId')::uuid) IS NOT TRUE THEN
       RETURN jsonb_build_object('code','AI_CONTEXT_NOT_FOUND','status',404); END IF;
    WHEN 'None' THEN NULL;
    ELSE RETURN jsonb_build_object('code','VALIDATION_ERROR','status',400);
  END CASE;
  IF training IS NOT NULL THEN
   SELECT b.organization_id INTO org FROM trainings tr JOIN releases rel ON rel.id=tr.release_id
     JOIN buildings b ON b.id=rel.building_id WHERE tr.id=training;
   IF org IS NULL THEN RETURN jsonb_build_object('code','AI_CONTEXT_NOT_FOUND','status',404); END IF;
  END IF;
 END IF;
 IF t IS NULL THEN RETURN '{}'::jsonb; END IF;
 IF t->>'mode'='Paused' OR unit IS DISTINCT FROM 'tokens' OR units IS NULL OR units>(t->>'maxTokens')::int
    OR (t->>'maxOutput')::int>=units THEN RETURN jsonb_build_object('code','AI_POLICY_UNAVAILABLE','status',503); END IF;
 SELECT count(*) FILTER(WHERE h.created_at>=stamp-interval '1 minute'),
        count(*) FILTER(WHERE r.status IN ('Accepted','Processing'))
   INTO actor_count,running FROM ai_charge_holds h JOIN ai_requests r ON r.id=h.request_id
   WHERE r.actor_user_id=who AND (h.created_at>=stamp-interval '1 minute' OR r.status IN ('Accepted','Processing'));
 IF actor_count>=(t->>'perMinute')::int OR running>=(t->>'concurrent')::int THEN
   RETURN jsonb_build_object('code','AI_REQUEST_LIMIT','status',429); END IF;
 -- Upper bound includes all attempts, repeated context, cache, output and external costs.
 hold:=ceil(units::numeric*greatest((t->>'inputRate')::numeric,(t->>'cachedRate')::numeric,
    (t->>'outputRate')::numeric)/1000000+(t->>'maxExternal')::numeric);
 IF hold<=0 OR hold>(t->>'perRequestVnd')::bigint THEN RETURN jsonb_build_object('code','AI_POLICY_UNAVAILABLE','status',503); END IF;
 IF op<>'TraineeAnswer' THEN funding:='prepaid';
 ELSE
  funding:=CASE WHEN t->>'mode'='Test' THEN 'test' WHEN org IS NULL THEN 'common' ELSE 'organization' END;
  IF funding='test' THEN org:=NULL; END IF;
  SELECT coalesce(sum(coalesce(actual_vnd,reserved_vnd)),0),
    coalesce(sum(coalesce(actual_vnd,reserved_vnd)) FILTER(WHERE day_vn=d),0),
    coalesce(sum(coalesce(actual_vnd,reserved_vnd)) FILTER(WHERE fund=funding AND funding_org IS NOT DISTINCT FROM org),0)
   INTO monthly,daily,pool FROM ai_charge_holds
   WHERE day_vn>=m AND day_vn<(m+interval '1 month')::date AND fund<>'prepaid' AND (fund='test')=(funding='test');
  pool_limit:=CASE funding WHEN 'test' THEN (t->>'testMonthly')::bigint
    WHEN 'common' THEN (t->>'commonMonthly')::bigint ELSE ai_subsidy_limit(org,m) END;
  IF pool+hold>coalesce(pool_limit,0)
   OR daily+hold>(CASE WHEN funding='test' THEN t->>'testDaily' ELSE t->>'daily' END)::bigint
   OR monthly+hold>(CASE WHEN funding='test' THEN t->>'testMonthly' ELSE t->>'monthly' END)::bigint
   THEN RETURN denied; END IF;
 END IF;
 RETURN jsonb_build_object('terms',t,'hold',hold,'fund',funding,'org',org,'day',d);
END $$;
REVOKE ALL ON FUNCTION ai_budget_offer(uuid,text,jsonb,int,text,timestamptz,boolean) FROM PUBLIC;
GRANT EXECUTE ON FUNCTION ai_budget_offer(uuid,text,jsonb,int,text,timestamptz,boolean) TO fet3d_ifc_upload_owner;

DO $patch$ DECLARE def text := pg_get_functiondef('public.ai_trainee_gate(text,uuid,uuid,uuid,jsonb,text)'::regprocedure); BEGIN
 def:=ai_accounting_replace(def,$old$DECLARE actor users;$old$,$new$DECLARE offer jsonb; actor users;$new$);
 def:=ai_accounting_replace(def,$old$INSERT INTO ai_requests(id,$old$,$new$offer:=ai_budget_offer(p_actor,pol.operation,ctx,pol.reserve_units,pol.quota_unit,stamp,true);
 IF offer ? 'code' THEN RETURN offer; END IF;
 IF (stamp AT TIME ZONE 'Asia/Ho_Chi_Minh')::date<>(clock_timestamp() AT TIME ZONE 'Asia/Ho_Chi_Minh')::date THEN
   RETURN jsonb_build_object('code','AI_POLICY_UNAVAILABLE','status',503);
 END IF;
 INSERT INTO ai_requests(id,$new$);
 def:=ai_accounting_replace(def,$old$stamp,stamp,stamp) RETURNING * INTO r;$old$,$new$stamp,stamp,stamp) RETURNING * INTO r;
 IF offer ? 'hold' THEN
   INSERT INTO ai_charge_holds(request_id,terms,reserved_vnd,funding_org,fund,day_vn)
    VALUES(r.id,offer->'terms',(offer->>'hold')::bigint,(offer->>'org')::uuid,offer->>'fund',(offer->>'day')::date);
 END IF;$new$);
 def:=ai_accounting_replace(def,$old$IF p_action='Quota' THEN$old$,$new$IF p_action='Quota' THEN
  offer:=ai_budget_offer(p_actor,'TraineeAnswer',p_input->'context',pol.reserve_units,pol.quota_unit,stamp,false);
  IF offer->>'code' IN ('AI_CONTEXT_NOT_FOUND','VALIDATION_ERROR') THEN RETURN offer; END IF;$new$);
 def:=ai_accounting_replace(def,$old$'canSubmit',pol.id IS NOT NULL AND NOT assessment$old$,$new$'blockedByBudget',coalesce(offer->>'code'='AI_TRAINEE_BUDGET_EXHAUSTED',false),
   'canSubmit',NOT (offer ? 'code') AND pol.id IS NOT NULL AND NOT assessment$new$);
 EXECUTE def;
END $patch$;
DO $patch$ DECLARE def text := pg_get_functiondef('public.ai_org_gate(text,uuid,uuid,uuid,jsonb,text)'::regprocedure); BEGIN
 def:=ai_accounting_replace(def,$old$DECLARE actor users;$old$,$new$DECLARE offer jsonb; actor users;$new$);
 def:=ai_accounting_replace(def,$old$INSERT INTO ai_requests(id,$old$,$new$offer:=ai_budget_offer(p_actor,pol.operation,NULL,pol.reserve_units,pol.quota_unit,stamp,true);
 IF offer ? 'code' THEN RETURN offer; END IF;
 IF (stamp AT TIME ZONE 'Asia/Ho_Chi_Minh')::date<>(clock_timestamp() AT TIME ZONE 'Asia/Ho_Chi_Minh')::date THEN
   RETURN jsonb_build_object('code','AI_POLICY_UNAVAILABLE','status',503);
 END IF;
 INSERT INTO ai_requests(id,$new$);
 def:=ai_accounting_replace(def,$old$stamp,stamp,stamp) RETURNING * INTO r;$old$,$new$stamp,stamp,stamp) RETURNING * INTO r;
 IF offer ? 'hold' THEN
   INSERT INTO ai_charge_holds(request_id,terms,reserved_vnd,funding_org,fund,day_vn)
    VALUES(r.id,offer->'terms',(offer->>'hold')::bigint,(offer->>'org')::uuid,offer->>'fund',(offer->>'day')::date);
 END IF;$new$);
 EXECUTE def;
END $patch$;

CREATE FUNCTION ai_budget_admin(op text,who uuid,family uuid,inp jsonb,k text)
RETURNS jsonb LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog,public,pg_temp AS $$
DECLARE prev bigint; rev bigint; t jsonb:=inp-'expectedRevision'; doc jsonb; receipt ai_command_receipts; hash text;
 m date:=date_trunc('month',clock_timestamp() AT TIME ZONE 'Asia/Ho_Chi_Minh')::date;
BEGIN
 IF fet3d_live_family(who,family) IS NOT TRUE OR NOT EXISTS(SELECT FROM users WHERE id=who AND role='PlatformAdmin' AND is_active AND deleted_at IS NULL)
 THEN RETURN jsonb_build_object('code','FORBIDDEN','status',403); END IF;
 IF op='ReadBudget' THEN
   m:=coalesce((inp->>'month')::date,m);
   SELECT coalesce(jsonb_agg(jsonb_build_object('fund',fund,'organizationId',funding_org,'day',day_vn,
       'spentVnd',spent,'heldVnd',held,'pending',pending,'overdue',overdue,'unresolvedCost',unresolved,
       'organizationMonthlyLimit',CASE WHEN funding_org IS NOT NULL THEN ai_subsidy_limit(funding_org,m) END)
       ORDER BY day_vn,fund,funding_org),'[]') INTO doc
   FROM (SELECT fund,funding_org,day_vn,coalesce(sum(actual_vnd),0) spent,
       coalesce(sum(reserved_vnd) FILTER(WHERE actual_vnd IS NULL),0) held,
       count(*) FILTER(WHERE r.status='NeedsReconcile') pending,
       count(*) FILTER(WHERE r.status='NeedsReconcile' AND pending_since<=clock_timestamp()-interval '24 hours') overdue,
       count(*) FILTER(WHERE r.status='Failed' AND actual_vnd IS NULL) unresolved
     FROM ai_charge_holds h JOIN ai_requests r ON r.id=h.request_id
     WHERE day_vn>=m AND day_vn<(m+interval '1 month')::date GROUP BY fund,funding_org,day_vn) q;
   RETURN jsonb_build_object('code','OK','result',jsonb_build_object('month',m,'dailyUsage',doc,
    'current',(SELECT terms||jsonb_build_object('revision',revision) FROM ai_budget_versions ORDER BY revision DESC LIMIT 1)));
 END IF;
 IF op IS DISTINCT FROM 'SetBudget' OR coalesce(length(k),0) NOT BETWEEN 1 AND 128 OR k ~ '[[:space:][:cntrl:]]'
 THEN RETURN jsonb_build_object('code','VALIDATION_ERROR','status',400); END IF;
 PERFORM pg_advisory_xact_lock(hashtextextended('fire3d:ai-subsidy',0));
 hash:=fet3d_jsonb_payload_hash(inp);
 SELECT * INTO receipt FROM ai_command_receipts WHERE actor_user_id=who AND operation=op AND idempotency_key=k;
 IF FOUND THEN
   IF receipt.input_hash<>hash THEN RETURN jsonb_build_object('code','IDEMPOTENCY_KEY_CONFLICT','status',409); END IF;
   RETURN jsonb_build_object('code','OK','result',receipt.result);
 END IF;
 SELECT coalesce(max(revision),0) INTO prev FROM ai_budget_versions;
 IF prev IS DISTINCT FROM (inp->>'expectedRevision')::bigint THEN RETURN jsonb_build_object('code','AI_BUDGET_CHANGED','status',409); END IF;
 IF (t->>'mode'='Paused' OR (t->>'mode' IN ('Test','Live') AND (t->>'providerVerified')::boolean
    AND length(btrim(t->>'priceVersion')) BETWEEN 1 AND 120 AND length(btrim(t->>'model')) BETWEEN 1 AND 120
    AND (t->>'maxCalls')::int BETWEEN 1 AND 128 AND (t->>'maxTokens')::int BETWEEN 2 AND 100000000
    AND (t->>'maxOutput')::int BETWEEN 1 AND (t->>'maxTokens')::int-1
    AND (t->>'perMinute')::int BETWEEN 1 AND 10000 AND (t->>'concurrent')::int BETWEEN 1 AND 1000
    AND (t->>'perRequestVnd')::bigint BETWEEN 1 AND 1000000000
    AND (t->>'maxExternal')::bigint BETWEEN 0 AND (t->>'perRequestVnd')::bigint
    AND (t->>'inputRate')::numeric BETWEEN 0 AND 1000000000 AND (t->>'cachedRate')::numeric BETWEEN 0 AND 1000000000
    AND (t->>'outputRate')::numeric BETWEEN 0 AND 1000000000
    AND greatest((t->>'inputRate')::numeric,(t->>'outputRate')::numeric)>0
    AND (t->>'daily')::bigint BETWEEN 0 AND (t->>'monthly')::bigint AND (t->>'commonMonthly')::bigint BETWEEN 0 AND (t->>'monthly')::bigint
    AND (t->>'testDaily')::bigint BETWEEN 0 AND (t->>'testMonthly')::bigint)) IS NOT TRUE
 THEN RETURN jsonb_build_object('code','AI_BUDGET_INVALID','status',422); END IF;
 INSERT INTO ai_budget_versions(actor_id,terms) VALUES(who,t) RETURNING revision INTO rev;
 doc:=jsonb_build_object('revision',rev,'mode',t->>'mode');
 INSERT INTO ai_command_receipts VALUES(who,op,k,hash,doc,clock_timestamp());
 INSERT INTO audit_logs(id,user_id,actor_type,action,target_entity,target_id,correlation_id,new_values,created_at)
 VALUES(gen_random_uuid(),who,'User','Create','AiBudget',gen_random_uuid(),gen_random_uuid(),doc,clock_timestamp());
 RETURN jsonb_build_object('code','OK','result',doc);
END $$;
ALTER FUNCTION ai_budget_admin(text,uuid,uuid,jsonb,text) OWNER TO fet3d_ifc_upload_owner;
REVOKE ALL ON FUNCTION ai_budget_admin(text,uuid,uuid,jsonb,text) FROM PUBLIC;
GRANT EXECUTE ON FUNCTION ai_budget_admin(text,uuid,uuid,jsonb,text) TO fire3d_api;

ALTER TABLE ai_budget_versions ENABLE ROW LEVEL SECURITY;
CREATE POLICY owner_access ON ai_budget_versions TO fet3d_ifc_upload_owner USING(true) WITH CHECK(true);
DO $access$ DECLARE role_name text; BEGIN
 FOR role_name IN SELECT rolname FROM pg_roles WHERE rolname IN ('anon','authenticated','fire3d_api','fet3d_backend_executor') LOOP
  EXECUTE format('REVOKE ALL ON ai_budget_versions FROM %I',role_name);
  EXECUTE format('REVOKE ALL ON FUNCTION ai_budget_offer(uuid,text,jsonb,int,text,timestamptz,boolean) FROM %I',role_name);
  IF role_name IN ('fire3d_api','fet3d_backend_executor') THEN
   EXECUTE format('GRANT EXECUTE ON FUNCTION ai_budget_admin(text,uuid,uuid,jsonb,text) TO %I',role_name);
  ELSE
   EXECUTE format('REVOKE ALL ON FUNCTION ai_budget_admin(text,uuid,uuid,jsonb,text) FROM %I',role_name);
  END IF;
 END LOOP;
END $access$;

DO $grants$ DECLARE s record;BEGIN
 SELECT * INTO s FROM aibudget_perm;
 IF NOT s.had_create THEN REVOKE CREATE ON SCHEMA public FROM fet3d_ifc_upload_owner;END IF;
 IF s.changed THEN IF s.original_set IS NULL THEN EXECUTE format('REVOKE fet3d_ifc_upload_owner FROM %I',current_user);
 ELSE EXECUTE format('GRANT fet3d_ifc_upload_owner TO %I WITH SET %s,INHERIT %s',current_user,CASE WHEN s.original_set THEN 'TRUE' ELSE 'FALSE' END,CASE WHEN s.original_inherit THEN 'TRUE' ELSE 'FALSE' END);END IF;END IF;
END $grants$;
