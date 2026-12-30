CREATE TEMP TABLE aichargecosts_perm(original_set boolean,original_inherit boolean,changed boolean,had_create boolean) ON COMMIT DROP;
DO $$ DECLARE os boolean;oi boolean;c boolean;BEGIN
 SELECT set_option,inherit_option INTO os,oi FROM pg_auth_members WHERE roleid='fet3d_ifc_upload_owner'::regrole AND member=current_user::regrole;
 c:=NOT pg_has_role(current_user,'fet3d_ifc_upload_owner','SET') OR NOT pg_has_role(current_user,'fet3d_ifc_upload_owner','USAGE');
 INSERT INTO aichargecosts_perm VALUES(os,oi,c,has_schema_privilege('fet3d_ifc_upload_owner','public','CREATE'));
 IF c THEN EXECUTE format('GRANT fet3d_ifc_upload_owner TO %I WITH SET TRUE,INHERIT TRUE',current_user);END IF;
 GRANT CREATE ON SCHEMA public TO fet3d_ifc_upload_owner;
END $$;

-- Prices are VND per million tokens. Round once per request, never per component.
CREATE FUNCTION ai_capture_cost(rid uuid, calls jsonb) RETURNS boolean
LANGUAGE plpgsql SET search_path=pg_catalog,public,pg_temp AS $$
DECLARE h ai_charge_holds; t jsonb; cost numeric; extra numeric; invalid int;
BEGIN
 SELECT * INTO STRICT h FROM ai_charge_holds WHERE request_id=rid FOR UPDATE;
 t:=h.terms;
 SELECT ceil(sum(((input-cached)*(t->>'inputRate')::numeric + cached*(t->>'cachedRate')::numeric
                  + output*(t->>'outputRate')::numeric)/1000000 + "externalVnd")),
        sum("externalVnd"),count(*) FILTER(WHERE "externalVnd" IS NULL OR "externalVnd"<0)
 INTO cost,extra,invalid
 FROM jsonb_to_recordset(calls) AS c(input numeric,cached numeric,output numeric,"externalVnd" numeric);
 IF invalid>0 OR cost IS NULL OR cost<0 OR extra>(t->>'maxExternal')::numeric OR cost>h.reserved_vnd
 THEN RETURN false; END IF;
 UPDATE ai_charge_holds SET actual_vnd=cost WHERE request_id=rid;
 RETURN true;
END $$;
REVOKE ALL ON FUNCTION ai_capture_cost(uuid,jsonb) FROM PUBLIC;
GRANT EXECUTE ON FUNCTION ai_capture_cost(uuid,jsonb) TO fet3d_ifc_upload_owner;
DO $patch$ DECLARE def text := pg_get_functiondef('public.ai_verified_units(uuid,jsonb)'::regprocedure); BEGIN
 def:=ai_accounting_replace(def,$old$UPDATE ai_charge_holds SET report=u$old$,$new$IF NOT ai_capture_cost(p_id,u->'calls') THEN RETURN NULL; END IF;
 UPDATE ai_charge_holds SET report=u$new$);
 EXECUTE def;
END $patch$;
DO $patch$ DECLARE def text := pg_get_functiondef('public.ai_worker_gate(text,text,uuid,uuid,jsonb)'::regprocedure); BEGIN
 def:=ai_accounting_replace(def,$old$'attempt',r.attempts)))$old$,$new$'attempt',r.attempts) ||
   coalesce((SELECT jsonb_build_object('accounting',jsonb_build_object(
     'version',1,'model',h.terms->>'model','max_calls',h.terms->'maxCalls','max_output_tokens',h.terms->'maxOutput',
     'max_external_vnd',h.terms->'maxExternal','max_cost_vnd',h.reserved_vnd,'price_version',h.terms->>'priceVersion',
     'input_rate',h.terms->'inputRate','cached_rate',h.terms->'cachedRate','output_rate',h.terms->'outputRate'))
     FROM ai_charge_holds h WHERE h.request_id=r.id),'{}'::jsonb)))$new$);
 EXECUTE def;
END $patch$;

DO $access$ DECLARE role_name text; BEGIN
 FOR role_name IN SELECT rolname FROM pg_roles WHERE rolname IN ('anon','authenticated','fire3d_api','fet3d_backend_executor') LOOP
  EXECUTE format('REVOKE ALL ON FUNCTION ai_capture_cost(uuid,jsonb) FROM %I',role_name);
 END LOOP;
END $access$;

DO $grants$ DECLARE s record;BEGIN
 SELECT * INTO s FROM aichargecosts_perm;
 IF NOT s.had_create THEN REVOKE CREATE ON SCHEMA public FROM fet3d_ifc_upload_owner;END IF;
 IF s.changed THEN IF s.original_set IS NULL THEN EXECUTE format('REVOKE fet3d_ifc_upload_owner FROM %I',current_user);
 ELSE EXECUTE format('GRANT fet3d_ifc_upload_owner TO %I WITH SET %s,INHERIT %s',current_user,CASE WHEN s.original_set THEN 'TRUE' ELSE 'FALSE' END,CASE WHEN s.original_inherit THEN 'TRUE' ELSE 'FALSE' END);END IF;END IF;
END $grants$;
