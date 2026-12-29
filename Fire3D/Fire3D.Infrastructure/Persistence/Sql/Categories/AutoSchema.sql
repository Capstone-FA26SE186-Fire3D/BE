-- Temporarily acquire the function owner's SET/CREATE rights, as in #265.
CREATE TEMP TABLE bc268_permissions(original_set boolean,original_inherit boolean,changed boolean,had_create boolean) ON COMMIT DROP;
DO $$ DECLARE os boolean;oi boolean;c boolean;BEGIN
 SELECT set_option,inherit_option INTO os,oi FROM pg_auth_members WHERE roleid='fet3d_ifc_upload_owner'::regrole AND member=current_user::regrole;
 c:=NOT pg_has_role(current_user,'fet3d_ifc_upload_owner','SET') OR NOT pg_has_role(current_user,'fet3d_ifc_upload_owner','USAGE');
 INSERT INTO bc268_permissions VALUES(os,oi,c,has_schema_privilege('fet3d_ifc_upload_owner','public','CREATE'));
 IF c THEN EXECUTE format('GRANT fet3d_ifc_upload_owner TO %I WITH SET TRUE,INHERIT TRUE',current_user);END IF;
 GRANT CREATE ON SCHEMA public TO fet3d_ifc_upload_owner;
END $$;

ALTER TABLE organization_library_items
 ADD COLUMN building_category_code text REFERENCES building_categories(code) ON DELETE RESTRICT,
 ADD CONSTRAINT library_category_kind CHECK (building_category_code IS NULL OR kind='ScenarioTemplate');
CREATE INDEX library_active_by_category ON organization_library_items(building_category_code,id)
 WHERE is_active AND kind='ScenarioTemplate' AND building_category_code IS NOT NULL;

-- Cutover is a separate operator transaction. Upgrading the API alone cannot opt in.
CREATE TABLE category_template_mode (
 singleton boolean PRIMARY KEY DEFAULT true CHECK(singleton),
 automatic boolean NOT NULL DEFAULT false
);
INSERT INTO category_template_mode DEFAULT VALUES;
ALTER TABLE category_template_mode ENABLE ROW LEVEL SECURITY;
CREATE POLICY read_mode ON category_template_mode FOR SELECT TO fet3d_ifc_upload_owner USING(true);
GRANT SELECT ON category_template_mode TO fet3d_ifc_upload_owner;
CREATE FUNCTION bc268_automatic() RETURNS boolean LANGUAGE sql STABLE
 SET search_path=pg_catalog,public,pg_temp AS $$
 SELECT automatic FROM category_template_mode WHERE singleton
$$;
