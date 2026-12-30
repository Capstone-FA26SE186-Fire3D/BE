CREATE TEMP TABLE aichargeaccounting_perm(original_set boolean,original_inherit boolean,changed boolean,had_create boolean) ON COMMIT DROP;
DO $$ DECLARE os boolean;oi boolean;c boolean;BEGIN
 SELECT set_option,inherit_option INTO os,oi FROM pg_auth_members WHERE roleid='fet3d_ifc_upload_owner'::regrole AND member=current_user::regrole;
 c:=NOT pg_has_role(current_user,'fet3d_ifc_upload_owner','SET') OR NOT pg_has_role(current_user,'fet3d_ifc_upload_owner','USAGE');
 INSERT INTO aichargeaccounting_perm VALUES(os,oi,c,has_schema_privilege('fet3d_ifc_upload_owner','public','CREATE'));
 IF c THEN EXECUTE format('GRANT fet3d_ifc_upload_owner TO %I WITH SET TRUE,INHERIT TRUE',current_user);END IF;
 GRANT CREATE ON SCHEMA public TO fet3d_ifc_upload_owner;
END $$;

-- Extend the installed gates, including patches made after their original definitions.
CREATE FUNCTION ai_accounting_replace(def text, old_text text, new_text text)
RETURNS text LANGUAGE plpgsql IMMUTABLE SET search_path=pg_catalog AS $$
BEGIN
 IF length(def)-length(replace(def,old_text,'')) <> length(old_text) THEN
   RAISE EXCEPTION 'Unexpected AI function definition near %', left(old_text,80);
 END IF;
 RETURN replace(def,old_text,new_text);
END $$;
REVOKE ALL ON FUNCTION ai_accounting_replace(text,text,text) FROM PUBLIC;

-- No row means the request uses the previous contract. All decisions follow the pinned row.
CREATE TABLE ai_charge_holds(
 request_id uuid PRIMARY KEY REFERENCES ai_requests(id),
 terms jsonb NOT NULL,
 reserved_vnd bigint NOT NULL CHECK(reserved_vnd>0),
 actual_vnd numeric CHECK(actual_vnd>=0),
 funding_org uuid REFERENCES organizations(id),
 fund text NOT NULL CHECK(fund IN ('organization','common','prepaid','test')),
 day_vn date NOT NULL,
 created_at timestamptz NOT NULL DEFAULT clock_timestamp(),
 pending_since timestamptz,
 report jsonb,
 CHECK((fund='organization')=(funding_org IS NOT NULL))
);
CREATE INDEX ai_charge_day ON ai_charge_holds(day_vn,fund,funding_org);
REVOKE ALL ON ai_charge_holds FROM PUBLIC,fire3d_api;
GRANT SELECT,INSERT,UPDATE ON ai_charge_holds TO fet3d_ifc_upload_owner;

-- Only a complete, versioned, per-call report can be used. Invalid results stay reserved.
CREATE FUNCTION ai_verified_units(p_id uuid,p_body jsonb) RETURNS integer
LANGUAGE plpgsql SET search_path=pg_catalog,public,pg_temp AS $$
DECLARE h ai_charge_holds; u jsonb:=p_body->'accounting'; total_in bigint; total_out bigint; billed bigint; n int; ids int; valid boolean;
BEGIN
 SELECT * INTO h FROM ai_charge_holds WHERE request_id=p_id FOR UPDATE;
 -- A response for another request cannot release this reservation. A lookup can
 -- recover a corrected answer, but cannot replace a previously verified cost.
 IF NOT FOUND OR p_body->>'requestId' IS DISTINCT FROM p_id::text
    OR (h.report IS NOT NULL AND h.report IS DISTINCT FROM u) THEN RETURN NULL; END IF;
 SELECT sum(input),sum(output),sum(CASE WHEN retry THEN 0 ELSE input+output END),
   count(*),count(DISTINCT id),
   bool_and(input>=0 AND output>=0 AND cached BETWEEN 0 AND input AND retry IS NOT NULL
      AND model=h.terms->>'model' AND length(id) BETWEEN 1 AND 120 AND input IS NOT NULL
      AND output IS NOT NULL AND cached IS NOT NULL AND model IS NOT NULL)
 INTO total_in,total_out,billed,n,ids,valid
 FROM jsonb_to_recordset(u->'calls') AS x(id text,model text,input bigint,output bigint,cached bigint,retry boolean);
 IF valid IS NOT TRUE OR (p_body->>'modelVersion') IS DISTINCT FROM (h.terms->>'model') OR n<>ids OR n<1 OR n>(h.terms->>'maxCalls')::int
    OR total_in IS DISTINCT FROM (p_body#>>'{usage,inputTokens}')::bigint
    OR total_out IS DISTINCT FROM (p_body#>>'{usage,outputTokens}')::bigint
    OR billed IS DISTINCT FROM (u->>'billableTokens')::bigint
    OR total_in+total_out IS DISTINCT FROM (p_body#>>'{usage,units}')::bigint
    OR total_in+total_out > (SELECT reserved_units FROM ai_requests WHERE id=p_id)
    OR total_out>(h.terms->>'maxOutput')::int THEN RETURN NULL; END IF;
 UPDATE ai_charge_holds SET report=u WHERE request_id=p_id;
 RETURN CASE WHEN p_body->>'status' IN ('InsufficientEvidence','RejectedBySafetyGate') THEN 0 ELSE billed::int END;
EXCEPTION WHEN data_exception THEN RETURN NULL;
END $$;
REVOKE ALL ON FUNCTION ai_verified_units(uuid,jsonb) FROM PUBLIC;
GRANT EXECUTE ON FUNCTION ai_verified_units(uuid,jsonb) TO fet3d_ifc_upload_owner;
DO $patch$ DECLARE def text := pg_get_functiondef('public.ai_worker_gate(text,text,uuid,uuid,jsonb)'::regprocedure); BEGIN
 def:=ai_accounting_replace(def,$old$rtype:=CASE st$old$,$new$IF EXISTS(SELECT 1 FROM ai_charge_holds WHERE request_id=r.id) THEN
   units:=ai_verified_units(r.id,p_input);
  END IF;
  rtype:=CASE st$new$);
 EXECUTE def;
END $patch$;

ALTER TABLE ai_charge_holds ENABLE ROW LEVEL SECURITY;
CREATE POLICY owner_access ON ai_charge_holds TO fet3d_ifc_upload_owner USING(true) WITH CHECK(true);
DO $access$ DECLARE role_name text; BEGIN
 FOR role_name IN SELECT rolname FROM pg_roles WHERE rolname IN ('anon','authenticated','fire3d_api','fet3d_backend_executor') LOOP
  EXECUTE format('REVOKE ALL ON ai_charge_holds FROM %I',role_name);
  EXECUTE format('REVOKE ALL ON FUNCTION ai_verified_units(uuid,jsonb),ai_accounting_replace(text,text,text) FROM %I',role_name);
 END LOOP;
END $access$;

DO $grants$ DECLARE s record;BEGIN
 SELECT * INTO s FROM aichargeaccounting_perm;
 IF NOT s.had_create THEN REVOKE CREATE ON SCHEMA public FROM fet3d_ifc_upload_owner;END IF;
 IF s.changed THEN IF s.original_set IS NULL THEN EXECUTE format('REVOKE fet3d_ifc_upload_owner FROM %I',current_user);
 ELSE EXECUTE format('GRANT fet3d_ifc_upload_owner TO %I WITH SET %s,INHERIT %s',current_user,CASE WHEN s.original_set THEN 'TRUE' ELSE 'FALSE' END,CASE WHEN s.original_inherit THEN 'TRUE' ELSE 'FALSE' END);END IF;END IF;
END $grants$;
