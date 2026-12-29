DO $$ DECLARE sig regprocedure; who text; s record; BEGIN
 FOR sig IN SELECT oid::regprocedure FROM pg_proc WHERE pronamespace='public'::regnamespace
     AND starts_with(proname,'bc268_') LOOP
   EXECUTE format('ALTER FUNCTION %s OWNER TO fet3d_ifc_upload_owner',sig);
   EXECUTE format('REVOKE ALL ON FUNCTION %s FROM PUBLIC,fire3d_api',sig);
   FOR who IN SELECT rolname FROM pg_roles WHERE rolname IN ('anon','authenticated','service_role','fet3d_backend_executor') LOOP
     EXECUTE format('REVOKE ALL ON FUNCTION %s FROM %I',sig,who);
   END LOOP;
 END LOOP;
 REVOKE ALL ON category_template_mode FROM PUBLIC,fire3d_api;
 FOR who IN SELECT rolname FROM pg_roles WHERE rolname IN ('anon','authenticated','service_role','fet3d_backend_executor') LOOP
   EXECUTE format('REVOKE ALL ON category_template_mode FROM %I',who);
 END LOOP;
 SELECT * INTO s FROM bc268_permissions;
 IF NOT s.had_create THEN REVOKE CREATE ON SCHEMA public FROM fet3d_ifc_upload_owner; END IF;
 IF s.changed THEN
   IF s.original_set IS NULL THEN EXECUTE format('REVOKE fet3d_ifc_upload_owner FROM %I',current_user);
   ELSE EXECUTE format('GRANT fet3d_ifc_upload_owner TO %I WITH SET %s,INHERIT %s',current_user,CASE WHEN s.original_set THEN 'TRUE' ELSE 'FALSE' END,CASE WHEN s.original_inherit THEN 'TRUE' ELSE 'FALSE' END); END IF;
 END IF;
END $$;
