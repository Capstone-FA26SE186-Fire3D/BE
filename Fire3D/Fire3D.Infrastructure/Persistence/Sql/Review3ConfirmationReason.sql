-- Forward-only: accept readable multiline notes without rewriting immutable history.
CREATE FUNCTION review3_valid_confirmation_reason(value text) RETURNS boolean
LANGUAGE sql IMMUTABLE SET search_path=pg_catalog AS $$
 SELECT COALESCE(length(btrim(value,E' \t\r\n')) BETWEEN 1 AND 2000
  AND translate(value,E'\t\r\n','') !~ '[[:cntrl:]]',false)
$$;

ALTER TABLE building_facility_confirmations DROP CONSTRAINT building_facility_confirmations_reason_check;
ALTER TABLE building_facility_confirmations ADD CONSTRAINT building_facility_confirmations_reason_check
 CHECK(review3_valid_confirmation_reason(reason));

DO $patch$
DECLARE definition text;
 needle text:=$old$IF coalesce(length(btrim(p_input->>'reason')),0) NOT BETWEEN 1 AND 2000 OR p_input->>'reason' ~ '[[:cntrl:]]' THEN RETURN jsonb_build_object('code','VALIDATION_ERROR','status',422);END IF;$old$;
 replacement text:=$new$IF NOT review3_valid_confirmation_reason(p_input->>'reason') THEN
  RETURN jsonb_build_object('code','VALIDATION_ERROR','status',422,'errors',jsonb_build_object('reason',jsonb_build_array('Ghi chú cần từ 1 đến 2.000 ký tự; được xuống dòng và dùng tab, không chứa ký tự điều khiển khác.')));END IF;$new$;
 os boolean;oi boolean;changed boolean;had_create boolean;
BEGIN
 SELECT set_option,inherit_option INTO os,oi FROM pg_auth_members WHERE roleid='fet3d_ifc_upload_owner'::regrole AND member=current_user::regrole;
 changed:=NOT pg_has_role(current_user,'fet3d_ifc_upload_owner','SET') OR NOT pg_has_role(current_user,'fet3d_ifc_upload_owner','USAGE');
 had_create:=has_schema_privilege('fet3d_ifc_upload_owner','public','CREATE');
 IF changed THEN EXECUTE format('GRANT fet3d_ifc_upload_owner TO %I WITH SET TRUE,INHERIT TRUE',current_user);END IF;
 GRANT CREATE ON SCHEMA public TO fet3d_ifc_upload_owner;
 definition:=replace(pg_get_functiondef('public.building_review3_gate(text,uuid,uuid,uuid,jsonb,text,bigint)'::regprocedure),E'\r\n',E'\n');
 IF (length(definition)-length(replace(definition,needle,'')))<>length(needle) THEN
  RAISE EXCEPTION 'Review 3 confirmation reason requires review of the live gate';END IF;
 definition:=replace(definition,needle,replacement);
 definition:=replace(definition,$old$btrim(p_input->>'reason')$old$,$new$btrim(p_input->>'reason',E' \t\r\n')$new$);
 EXECUTE definition;
 ALTER FUNCTION review3_valid_confirmation_reason(text) OWNER TO fet3d_ifc_upload_owner;
 REVOKE ALL ON FUNCTION review3_valid_confirmation_reason(text) FROM PUBLIC;
 IF NOT had_create THEN REVOKE CREATE ON SCHEMA public FROM fet3d_ifc_upload_owner;END IF;
 IF changed THEN
  IF os IS NULL THEN EXECUTE format('REVOKE fet3d_ifc_upload_owner FROM %I',current_user);
  ELSE EXECUTE format('GRANT fet3d_ifc_upload_owner TO %I WITH SET %s,INHERIT %s',current_user,CASE WHEN os THEN 'TRUE' ELSE 'FALSE' END,CASE WHEN oi THEN 'TRUE' ELSE 'FALSE' END);END IF;
 END IF;
END $patch$;
