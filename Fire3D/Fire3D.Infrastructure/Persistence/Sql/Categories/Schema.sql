CREATE TEMP TABLE category_migration_permissions(original_set boolean,original_inherit boolean,changed boolean,had_create boolean) ON COMMIT DROP;
DO $$ DECLARE os boolean;oi boolean;c boolean;BEGIN
 SELECT set_option,inherit_option INTO os,oi FROM pg_auth_members WHERE roleid='fet3d_ifc_upload_owner'::regrole AND member=current_user::regrole;
 c:=NOT pg_has_role(current_user,'fet3d_ifc_upload_owner','SET') OR NOT pg_has_role(current_user,'fet3d_ifc_upload_owner','USAGE');
 INSERT INTO category_migration_permissions VALUES(os,oi,c,has_schema_privilege('fet3d_ifc_upload_owner','public','CREATE'));
 IF c THEN EXECUTE format('GRANT fet3d_ifc_upload_owner TO %I WITH SET TRUE,INHERIT TRUE',current_user);END IF;
 GRANT CREATE ON SCHEMA public TO fet3d_ifc_upload_owner;
END $$;

-- Existing Category and assignment rows keep their keys. The old category
-- check has a generated name, so find it by the columns it constrains.
DO $$
DECLARE old_check name;
BEGIN
 SELECT conname INTO STRICT old_check FROM pg_constraint
 WHERE conrelid='public.building_categories'::regclass AND contype='c'
 AND pg_get_constraintdef(oid) LIKE '%is_active%' AND pg_get_constraintdef(oid) LIKE '%Apartment%';
 EXECUTE format('ALTER TABLE public.building_categories DROP CONSTRAINT %I',old_check);
END $$;
ALTER TABLE building_categories ALTER COLUMN rule_key DROP NOT NULL;
ALTER TABLE buildings DROP CONSTRAINT buildings_type_pc06,
 ADD CONSTRAINT buildings_category_fk FOREIGN KEY(building_type) REFERENCES building_categories(code);
CREATE INDEX ix_buildings_category ON buildings(building_type);
ALTER TABLE expert_review_assignments DROP CONSTRAINT expert_review_assignments_review_kind_check,
 ADD CONSTRAINT expert_review_assignments_review_kind_check CHECK(review_kind IN ('Scenario','Infrastructure','BuildingCategory'));

CREATE TABLE building_category_versions(
 id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
 category_code text NOT NULL REFERENCES building_categories(code),
 number integer NOT NULL CHECK(number>0),
 submitted_label text NOT NULL,
 rules jsonb NOT NULL CHECK(jsonb_typeof(rules)='object'),
 effective_date date NOT NULL,
 status text NOT NULL DEFAULT 'Submitted' CHECK(status IN ('Submitted','Approved','Rejected')),
 submitted_by uuid REFERENCES users(id), submitted_at timestamptz NOT NULL DEFAULT clock_timestamp(),
 decided_by uuid REFERENCES users(id), decided_at timestamptz, reason text,
 baseline boolean NOT NULL DEFAULT false, revision bigint NOT NULL DEFAULT 1,
 UNIQUE(category_code,number),
 CHECK((baseline AND number=1 AND category_code IN ('School','Apartment') AND status='Approved')
       OR (NOT baseline AND submitted_by IS NOT NULL AND (status='Submitted')=(decided_by IS NULL))),
 CHECK((status='Submitted')=(decided_at IS NULL)),
 CHECK((status='Rejected')=(reason IS NOT NULL) AND (reason IS NULL OR length(btrim(reason)) BETWEEN 1 AND 2000))
);
CREATE UNIQUE INDEX category_one_submission ON building_category_versions(category_code) WHERE status='Submitted';
CREATE INDEX category_rule_effective ON building_category_versions(category_code,effective_date DESC,number DESC) WHERE status='Approved';
CREATE INDEX category_submitted_by ON building_category_versions(submitted_by);
CREATE INDEX category_decided_by ON building_category_versions(decided_by);
CREATE TABLE building_category_template_links(
 category_code text NOT NULL REFERENCES building_categories(code),
 hours text NOT NULL CHECK(hours IN ('InHours','OffHours')),
 version_id uuid NOT NULL REFERENCES organization_library_versions(id),
 PRIMARY KEY(category_code,hours), UNIQUE(category_code,version_id)
);
CREATE INDEX category_template_version ON building_category_template_links(version_id);
CREATE TABLE building_category_receipts(
 actor_id uuid NOT NULL REFERENCES users(id), operation text NOT NULL, request_key text NOT NULL,
 input_hash text NOT NULL, result jsonb NOT NULL, PRIMARY KEY(actor_id,operation,request_key)
);
ALTER TABLE building_facility_confirmations ADD COLUMN category_version_id uuid REFERENCES building_category_versions(id);
CREATE INDEX category_confirmation_version ON building_facility_confirmations(category_version_id);

DO $$
DECLARE tbl text;
BEGIN
 FOREACH tbl IN ARRAY ARRAY['building_category_versions','building_category_template_links','building_category_receipts'] LOOP
  EXECUTE format('ALTER TABLE public.%I ENABLE ROW LEVEL SECURITY',tbl);
  EXECUTE format('REVOKE ALL ON public.%I FROM PUBLIC,fire3d_api',tbl);
  EXECUTE format('CREATE POLICY category_owner ON public.%I TO fet3d_ifc_upload_owner USING(true) WITH CHECK(true)',tbl);
 END LOOP;
END $$;
GRANT SELECT,INSERT,UPDATE ON building_category_versions TO fet3d_ifc_upload_owner;
GRANT SELECT,INSERT,DELETE ON building_category_template_links TO fet3d_ifc_upload_owner;
GRANT SELECT,INSERT ON building_category_receipts TO fet3d_ifc_upload_owner;
GRANT SELECT ON organization_library_items,organization_library_versions TO fet3d_ifc_upload_owner;
CREATE POLICY category_library_items ON organization_library_items FOR SELECT TO fet3d_ifc_upload_owner USING(true);
CREATE POLICY category_library_versions ON organization_library_versions FOR SELECT TO fet3d_ifc_upload_owner USING(true);

CREATE OR REPLACE FUNCTION review3_guard_category() RETURNS trigger LANGUAGE plpgsql SET search_path=pg_catalog,public,pg_temp AS $$
BEGIN
 IF NEW.code<>OLD.code OR NEW.rule_key IS DISTINCT FROM OLD.rule_key THEN
  RAISE EXCEPTION 'Category code and rule key are immutable' USING ERRCODE='55000';
 END IF;
 RETURN NEW;
END $$;

CREATE FUNCTION category_version_guard() RETURNS trigger LANGUAGE plpgsql SET search_path=pg_catalog AS $$
BEGIN
 IF TG_OP='DELETE' OR OLD.status<>'Submitted' OR
  (to_jsonb(NEW)-ARRAY['status','decided_at','decided_by','reason','revision'])
   IS DISTINCT FROM (to_jsonb(OLD)-ARRAY['status','decided_at','decided_by','reason','revision']) THEN
  RAISE EXCEPTION 'Submitted category rules are immutable' USING ERRCODE='55000';
 END IF;
 RETURN NEW;
END $$;
CREATE TRIGGER immutable_category_version BEFORE UPDATE OR DELETE ON building_category_versions
 FOR EACH ROW EXECUTE FUNCTION category_version_guard();

-- Imported Review 3 rules have no invented human reviewer. The baseline
-- identifier in existing receipts remains valid after this migration.
INSERT INTO building_category_versions(category_code,number,submitted_label,rules,effective_date,status,decided_at,baseline)
SELECT code,1,label,jsonb_build_object(
 'calculation','FloorsOrArea',
 'group1',jsonb_build_object('floors',CASE code WHEN 'School' THEN 5 ELSE 7 END,'areaSquareMeters',3000),
 'group2',jsonb_build_object('floors',CASE code WHEN 'School' THEN 3 ELSE 5 END,
                            'areaSquareMeters',CASE code WHEN 'School' THEN 1500 ELSE 1000 END),
 'legal',jsonb_build_object('document','Nghị định 105/2025/NĐ-CP','section',
    CASE code WHEN 'School' THEN 'Phụ lục II, mục 3' ELSE 'Phụ lục II, mục 1' END,
    'effectiveDate','2025-07-01','sourceUrl','https://datafiles.chinhphu.vn/cpp/files/vbpq/2025/5/105-ndcp.signed.pdf'),
 'scopeNote',CASE code WHEN 'School' THEN 'Trường từ tiểu học trở lên. Người học phải đủ 13 tuổi. Không áp dụng cho mầm non.'
 ELSE 'Chung cư dùng để ở. Chưa hỗ trợ chung cư có trung tâm thương mại, siêu thị, chợ hoặc nhà trẻ từ 50 cháu hay 500 m².' END
),date '2025-07-01','Approved',clock_timestamp(),true
FROM building_categories WHERE code IN ('School','Apartment');


