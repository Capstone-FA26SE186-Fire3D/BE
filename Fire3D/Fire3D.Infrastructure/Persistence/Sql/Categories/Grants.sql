-- Internal functions are callable only through the existing owner gates.
DO $acl$
DECLARE sig regprocedure; who text; tbl text;
BEGIN
 FOR sig IN SELECT oid::regprocedure FROM pg_proc WHERE pronamespace='public'::regnamespace
    AND (proname='category_version_guard' OR starts_with(proname,'bc265_')) LOOP
  EXECUTE format('ALTER FUNCTION %s OWNER TO fet3d_ifc_upload_owner',sig);
  EXECUTE format('REVOKE ALL ON FUNCTION %s FROM PUBLIC,fire3d_api',sig);
  FOR who IN SELECT rolname FROM pg_roles WHERE rolname IN ('anon','authenticated','service_role','fet3d_backend_executor') LOOP
   EXECUTE format('REVOKE ALL ON FUNCTION %s FROM %I',sig,who);
  END LOOP;
 END LOOP;
 FOR who IN SELECT rolname FROM pg_roles WHERE rolname IN ('anon','authenticated','service_role') LOOP
  FOREACH tbl IN ARRAY ARRAY['building_category_versions','building_category_template_links','building_category_receipts'] LOOP
   EXECUTE format('REVOKE ALL ON public.%I FROM %I',tbl,who);
  END LOOP;
 END LOOP;
 IF to_regrole('fet3d_pending_cleanup_owner') IS NOT NULL THEN
  GRANT SELECT ON building_category_versions,building_category_receipts TO fet3d_pending_cleanup_owner;
  CREATE POLICY category_cleanup ON building_category_versions FOR SELECT TO fet3d_pending_cleanup_owner USING(true);
  CREATE POLICY category_cleanup ON building_category_receipts FOR SELECT TO fet3d_pending_cleanup_owner USING(true);
 END IF;
 GRANT EXECUTE ON FUNCTION bc265_risk(text,integer,numeric),bc265_selectable(text) TO fire3d_api;
 IF to_regrole('fet3d_backend_executor') IS NOT NULL THEN
  GRANT EXECUTE ON FUNCTION bc265_risk(text,integer,numeric),bc265_selectable(text) TO fet3d_backend_executor;
 END IF;
END $acl$;

DO $$ DECLARE s record; BEGIN
 SELECT * INTO s FROM category_migration_permissions;
 IF NOT s.had_create THEN REVOKE CREATE ON SCHEMA public FROM fet3d_ifc_upload_owner;END IF;
 IF s.changed THEN IF s.original_set IS NULL THEN EXECUTE format('REVOKE fet3d_ifc_upload_owner FROM %I',current_user);
 ELSE EXECUTE format('GRANT fet3d_ifc_upload_owner TO %I WITH SET %s,INHERIT %s',current_user,CASE WHEN s.original_set THEN 'TRUE' ELSE 'FALSE' END,CASE WHEN s.original_inherit THEN 'TRUE' ELSE 'FALSE' END);END IF;END IF;
END $$;
