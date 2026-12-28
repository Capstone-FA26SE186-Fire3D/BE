CREATE TEMP TABLE organizationscenariosearch_permissions(original_set boolean,original_inherit boolean,changed boolean,had_create boolean) ON COMMIT DROP;
DO $$ DECLARE os boolean;oi boolean;c boolean;BEGIN
 SELECT set_option,inherit_option INTO os,oi FROM pg_auth_members WHERE roleid='fet3d_ifc_upload_owner'::regrole AND member=current_user::regrole;
 c:=NOT pg_has_role(current_user,'fet3d_ifc_upload_owner','SET') OR NOT pg_has_role(current_user,'fet3d_ifc_upload_owner','USAGE');
 INSERT INTO organizationscenariosearch_permissions VALUES(os,oi,c,has_schema_privilege('fet3d_ifc_upload_owner','public','CREATE'));
 IF c THEN EXECUTE format('GRANT fet3d_ifc_upload_owner TO %I WITH SET TRUE,INHERIT TRUE',current_user);END IF;
 GRANT CREATE ON SCHEMA public TO fet3d_ifc_upload_owner;
END $$;


CREATE FUNCTION organization_scenario_search(p_actor uuid, p_search text, p_page integer, p_size integer)
RETURNS jsonb LANGUAGE sql STABLE SECURITY DEFINER SET search_path=pg_catalog,public AS $$
 WITH matches AS MATERIALIZED (
  SELECT s.id,s.name,s.created_at,b.id AS building_id,b.name AS building_name
  FROM users u JOIN organizations o ON o.id=u.organization_id
  JOIN buildings b ON b.organization_id=o.id
  JOIN scenarios s ON s.building_id=b.id AND s.organization_id=o.id
  WHERE u.id=p_actor AND u.role='OrganizationUser' AND u.is_active AND u.deleted_at IS NULL
    AND (u.registration_expires_at IS NULL OR u.email_verified_at IS NOT NULL)
    AND o.is_active AND o.deleted_at IS NULL AND b.is_active AND b.deleted_at IS NULL
    AND strpos(learn_fold_text(s.name),learn_fold_text(btrim(coalesce(p_search,''))))>0
 ), page_rows AS (
  SELECT * FROM matches ORDER BY created_at DESC,id
  LIMIT least(greatest(p_size,1),100) OFFSET (least(greatest(p_page,1),100000)-1)*least(greatest(p_size,1),100)
 )
 SELECT jsonb_build_object('page',p_page,'pageSize',p_size,'totalCount',(SELECT count(*) FROM matches),
   'items',coalesce(jsonb_agg(jsonb_build_object('id',id,'name',name,'createdAt',created_at,
     'buildingId',building_id,'buildingName',building_name) ORDER BY created_at DESC,id),'[]'::jsonb)) FROM page_rows
$$;
ALTER FUNCTION organization_scenario_search(uuid,text,integer,integer) OWNER TO fet3d_ifc_upload_owner;
REVOKE ALL ON FUNCTION organization_scenario_search(uuid,text,integer,integer) FROM PUBLIC;
DO $$ DECLARE r text; BEGIN
 FOR r IN SELECT rolname FROM pg_roles WHERE rolname IN ('anon','authenticated','service_role') LOOP
  EXECUTE format('REVOKE ALL ON FUNCTION organization_scenario_search(uuid,text,integer,integer) FROM %I',r);
 END LOOP;
END $$;
GRANT EXECUTE ON FUNCTION organization_scenario_search(uuid,text,integer,integer) TO fire3d_api;
DO $$ BEGIN
 IF EXISTS(SELECT FROM pg_roles WHERE rolname='fet3d_backend_executor') THEN
  GRANT EXECUTE ON FUNCTION organization_scenario_search(uuid,text,integer,integer) TO fet3d_backend_executor;
 END IF;
END $$;
DO $$ DECLARE s record; BEGIN
 SELECT * INTO s FROM organizationscenariosearch_permissions;
 IF NOT s.had_create THEN REVOKE CREATE ON SCHEMA public FROM fet3d_ifc_upload_owner;END IF;
 IF s.changed THEN IF s.original_set IS NULL THEN EXECUTE format('REVOKE fet3d_ifc_upload_owner FROM %I',current_user);
 ELSE EXECUTE format('GRANT fet3d_ifc_upload_owner TO %I WITH SET %s,INHERIT %s',current_user,CASE WHEN s.original_set THEN 'TRUE' ELSE 'FALSE' END,CASE WHEN s.original_inherit THEN 'TRUE' ELSE 'FALSE' END);END IF;END IF;
END $$;
