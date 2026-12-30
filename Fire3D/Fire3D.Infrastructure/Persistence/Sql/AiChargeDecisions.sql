CREATE TEMP TABLE aichargedecisions_perm(original_set boolean,original_inherit boolean,changed boolean,had_create boolean) ON COMMIT DROP;
DO $$ DECLARE os boolean;oi boolean;c boolean;BEGIN
 SELECT set_option,inherit_option INTO os,oi FROM pg_auth_members WHERE roleid='fet3d_ifc_upload_owner'::regrole AND member=current_user::regrole;
 c:=NOT pg_has_role(current_user,'fet3d_ifc_upload_owner','SET') OR NOT pg_has_role(current_user,'fet3d_ifc_upload_owner','USAGE');
 INSERT INTO aichargedecisions_perm VALUES(os,oi,c,has_schema_privilege('fet3d_ifc_upload_owner','public','CREATE'));
 IF c THEN EXECUTE format('GRANT fet3d_ifc_upload_owner TO %I WITH SET TRUE,INHERIT TRUE',current_user);END IF;
 GRANT CREATE ON SCHEMA public TO fet3d_ifc_upload_owner;
END $$;

CREATE TABLE ai_charge_decisions(
 request_id uuid PRIMARY KEY REFERENCES ai_charge_holds(request_id),
 action text NOT NULL CHECK(action IN('Refund','CloseFree')),
 actor_id uuid NOT NULL REFERENCES users(id),
 reason text NOT NULL CHECK(length(btrim(reason)) BETWEEN 1 AND 1000),
 units int NOT NULL CHECK(units>=0),
 decided_at timestamptz NOT NULL DEFAULT clock_timestamp()
);
REVOKE ALL ON ai_charge_decisions FROM PUBLIC,fire3d_api;
GRANT SELECT,INSERT ON ai_charge_decisions TO fet3d_ifc_upload_owner;

-- Keep the original time, even if another lookup is scheduled or the lease expires.
CREATE FUNCTION ai_hold_transition() RETURNS trigger LANGUAGE plpgsql SET search_path=pg_catalog,public AS $$
BEGIN
 IF NEW.status='NeedsReconcile' THEN
   UPDATE ai_charge_holds SET pending_since=coalesce(pending_since,clock_timestamp()) WHERE request_id=NEW.id;
 ELSIF NEW.status='Failed' AND NEW.failure_code IN ('AI_REQUEST_NOT_RECEIVED','AI_PROVIDER_UNREACHABLE',
   'AI_PROVIDER_REJECTED','AI_SOURCES_PREPARING','AI_SOURCE_HASH_MISMATCH','AI_SOURCE_UNAVAILABLE','AI_REVISION_NOT_PINNED') THEN
   UPDATE ai_charge_holds SET actual_vnd=0 WHERE request_id=NEW.id AND report IS NULL;
 END IF;
 RETURN NEW;
END $$;
REVOKE ALL ON FUNCTION ai_hold_transition() FROM PUBLIC;
GRANT EXECUTE ON FUNCTION ai_hold_transition() TO fet3d_ifc_upload_owner;
CREATE TRIGGER ai_charge_lifecycle AFTER UPDATE OF status ON ai_requests FOR EACH ROW
 WHEN (NEW.status IN ('NeedsReconcile','Failed')) EXECUTE FUNCTION ai_hold_transition();

CREATE FUNCTION ai_charge_decide(op text,who uuid,family uuid,rid uuid,inp jsonb,k text)
RETURNS jsonb LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog,public,pg_temp AS $$
DECLARE r ai_requests; h ai_charge_holds; receipt ai_command_receipts; digest text; response jsonb;
 reason_text text:=btrim(inp->>'reason'); amount int;
BEGIN
 IF fet3d_live_family(who,family) IS NOT TRUE OR NOT EXISTS(SELECT FROM users WHERE id=who AND role='PlatformAdmin' AND is_active AND deleted_at IS NULL)
 THEN RETURN jsonb_build_object('code','FORBIDDEN','status',403); END IF;
 IF op IS NULL OR op NOT IN ('Refund','CloseFree') OR reason_text !~ '[^[:space:]]' OR coalesce(length(reason_text),0) NOT BETWEEN 1 AND 1000
 OR coalesce(length(k),0) NOT BETWEEN 1 AND 128 OR k ~ '[[:space:][:cntrl:]]'
 THEN RETURN jsonb_build_object('code','VALIDATION_ERROR','status',400); END IF;
 digest:=fet3d_jsonb_payload_hash(jsonb_build_object('id',rid,'input',inp));
 PERFORM pg_advisory_xact_lock(hashtextextended('fire3d:ai-receipt:'||who||':'||k,0));
 SELECT * INTO receipt FROM ai_command_receipts WHERE actor_user_id=who AND operation=op AND idempotency_key=k;
 IF FOUND THEN
   IF receipt.input_hash<>digest THEN RETURN jsonb_build_object('code','IDEMPOTENCY_KEY_CONFLICT','status',409); END IF;
   RETURN jsonb_build_object('code','OK','result',receipt.result);
 END IF;
 SELECT * INTO r FROM ai_requests WHERE id=rid FOR UPDATE;
 SELECT * INTO h FROM ai_charge_holds WHERE request_id=rid FOR UPDATE;
 IF NOT FOUND THEN RETURN jsonb_build_object('code','NOT_FOUND','status',404); END IF;
 IF EXISTS(SELECT FROM ai_charge_decisions WHERE request_id=rid)
   OR (op='Refund' AND (r.status<>'Succeeded' OR coalesce(r.consumed_units,0)<=0))
   OR (op='CloseFree' AND (r.status<>'NeedsReconcile' OR h.pending_since IS NULL OR
       h.pending_since>clock_timestamp()-interval '24 hours' OR r.lease_until>clock_timestamp() AND r.lease_token IS NOT NULL))
 THEN RETURN jsonb_build_object('code','AI_DECISION_NOT_ALLOWED','status',409); END IF;
 amount:=CASE WHEN op='Refund' THEN r.consumed_units ELSE 0 END;
 IF op='CloseFree' THEN
   PERFORM ai_release_request(rid,clock_timestamp());
   UPDATE ai_requests SET status='Failed',failure_code='AI_CLOSED_FREE',completed_at=clock_timestamp(),
     updated_at=clock_timestamp(),revision=revision+1,lease_token=NULL,lease_until=NULL,reconcile_requested_at=NULL WHERE id=rid;
 END IF;
 INSERT INTO ai_charge_decisions(request_id,action,actor_id,reason,units) VALUES(rid,op,who,reason_text,amount);
 response:=jsonb_build_object('requestId',rid,'action',op,'refundedUnits',amount);
 INSERT INTO ai_command_receipts VALUES(who,op,k,digest,response,clock_timestamp());
 INSERT INTO audit_logs(id,user_id,actor_type,action,target_entity,target_id,correlation_id,new_values,created_at)
 VALUES(gen_random_uuid(),who,'User','Update','AiRequest',rid,gen_random_uuid(),response||jsonb_build_object('reason',reason_text),clock_timestamp());
 RETURN jsonb_build_object('code','OK','result',response);
END $$;
ALTER FUNCTION ai_charge_decide(text,uuid,uuid,uuid,jsonb,text) OWNER TO fet3d_ifc_upload_owner;
REVOKE ALL ON FUNCTION ai_charge_decide(text,uuid,uuid,uuid,jsonb,text) FROM PUBLIC;
GRANT EXECUTE ON FUNCTION ai_charge_decide(text,uuid,uuid,uuid,jsonb,text) TO fire3d_api;

-- One full refund per request. Original allocations stay immutable, including split and expired grants.
CREATE FUNCTION ai_net_consumed(rid uuid,charged int) RETURNS integer
LANGUAGE sql STABLE SECURITY DEFINER SET search_path=pg_catalog,public,pg_temp AS $$
 SELECT CASE WHEN EXISTS(SELECT FROM ai_charge_decisions WHERE request_id=rid AND action='Refund')
             THEN 0 ELSE charged END
$$;
ALTER FUNCTION ai_net_consumed(uuid,int) OWNER TO fet3d_ifc_upload_owner;
REVOKE ALL ON FUNCTION ai_net_consumed(uuid,int) FROM PUBLIC;
GRANT EXECUTE ON FUNCTION ai_net_consumed(uuid,int) TO fire3d_api;
DO $patch$ DECLARE def text := pg_get_functiondef('public.ai_org_available_units(uuid,text,timestamp with time zone)'::regprocedure); BEGIN
 def:=ai_accounting_replace(def,$old$WHEN 'Settled' THEN a.consumed_units$old$,$new$WHEN 'Settled' THEN ai_net_consumed(a.request_id,a.consumed_units)$new$);
 EXECUTE def;
END $patch$;
DO $patch$ DECLARE def text := pg_get_functiondef('public.ai_org_gate(text,uuid,uuid,uuid,jsonb,text)'::regprocedure); BEGIN
 def:=ai_accounting_replace(def,$old$WHEN 'Settled' THEN a.consumed_units$old$,$new$WHEN 'Settled' THEN ai_net_consumed(a.request_id,a.consumed_units)$new$);
 EXECUTE def;
END $patch$;
DO $patch$ DECLARE def text := pg_get_functiondef('public.ai_trainee_units_today(uuid)'::regprocedure); BEGIN
 def:=ai_accounting_replace(def,$old$sum(r.consumed_units)$old$,$new$sum(ai_net_consumed(r.id,r.consumed_units))$new$);
 EXECUTE def;
END $patch$;
DO $patch$ DECLARE def text := pg_get_functiondef('public.ai_request_view(uuid,text)'::regprocedure); BEGIN
 def:=ai_accounting_replace(def,$old$'consumedUnits',r.consumed_units$old$,$new$'consumedUnits',r.consumed_units,'refundedUnits',coalesce(r.consumed_units-ai_net_consumed(r.id,r.consumed_units),0)$new$);
 def:=ai_accounting_replace(def,$old$'technicalUsage',r.technical_usage$old$,$new$'technicalUsage',r.technical_usage,
   'accounting',(SELECT jsonb_build_object('fund',fund,'model',terms->>'model','priceVersion',terms->>'priceVersion',
      'reservedVnd',reserved_vnd,'actualVnd',actual_vnd,'pendingSince',pending_since,'calls',report->'calls')
      FROM ai_charge_holds WHERE request_id=r.id)$new$);
 EXECUTE def;
END $patch$;

ALTER TABLE ai_charge_decisions ENABLE ROW LEVEL SECURITY;
CREATE POLICY owner_access ON ai_charge_decisions TO fet3d_ifc_upload_owner USING(true) WITH CHECK(true);
DO $access$ DECLARE role_name text; BEGIN
 FOR role_name IN SELECT rolname FROM pg_roles WHERE rolname IN ('anon','authenticated','fire3d_api','fet3d_backend_executor') LOOP
  EXECUTE format('REVOKE ALL ON ai_charge_decisions FROM %I',role_name);
  EXECUTE format('REVOKE ALL ON FUNCTION ai_hold_transition() FROM %I',role_name);
  IF role_name IN ('fire3d_api','fet3d_backend_executor') THEN
   EXECUTE format('GRANT EXECUTE ON FUNCTION ai_charge_decide(text,uuid,uuid,uuid,jsonb,text),ai_net_consumed(uuid,int) TO %I',role_name);
  ELSE
   EXECUTE format('REVOKE ALL ON FUNCTION ai_charge_decide(text,uuid,uuid,uuid,jsonb,text),ai_net_consumed(uuid,int) FROM %I',role_name);
  END IF;
 END LOOP;
END $access$;

DO $grants$ DECLARE s record;BEGIN
 SELECT * INTO s FROM aichargedecisions_perm;
 IF NOT s.had_create THEN REVOKE CREATE ON SCHEMA public FROM fet3d_ifc_upload_owner;END IF;
 IF s.changed THEN IF s.original_set IS NULL THEN EXECUTE format('REVOKE fet3d_ifc_upload_owner FROM %I',current_user);
 ELSE EXECUTE format('GRANT fet3d_ifc_upload_owner TO %I WITH SET %s,INHERIT %s',current_user,CASE WHEN s.original_set THEN 'TRUE' ELSE 'FALSE' END,CASE WHEN s.original_inherit THEN 'TRUE' ELSE 'FALSE' END);END IF;END IF;
END $grants$;
