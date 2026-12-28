-- Bind a new confirmation to the rule the user saw. The rule is deliberately
-- NOT part of source_fingerprint: later legal changes must not invalidate
-- or recalculate an existing confirmation.
DO $patch$
DECLARE d text:=pg_get_functiondef('public.building_review3_gate(text,uuid,uuid,uuid,jsonb,text,bigint)'::regprocedure);
BEGIN
 d:=bc265_replace(d,'DECLARE actor users;', 'DECLARE applied building_category_versions;actor users;');
 d:=bc265_replace(d,$n$md5(fingerprint||COALESCE(latest_confirmation::text,''))$n$,
  $new$md5(fingerprint||COALESCE(applied.id::text,'')||COALESCE(latest_confirmation::text,''))$new$);
 d:=bc265_replace(d,'md5(fingerprint||confirmed::text)',
  $new$md5(fingerprint||COALESCE(applied.id::text,'')||confirmed::text)$new$);
 d:=bc265_replace(d,'SELECT id INTO latest_confirmation',$new$
 PERFORM pg_advisory_xact_lock_shared(hashtextextended('fire3d:building-categories',0));
 applied:=bc265_current(b.building_type);
 SELECT id INTO latest_confirmation$new$);
 d:=bc265_replace(d,'ifc_reading,risk_group,risk_rule_version)','ifc_reading,risk_group,risk_rule_version,category_version_id)');
 d:=bc265_replace(d,$n$facility_risk_group_v1(b.building_type::text,b.total_floors,b.floor_area_square_meters),'ND105-2025-PLII-v1'$n$,
  $new$bc265_calculate(applied.rules,b.total_floors,b.floor_area_square_meters),
    CASE WHEN applied.baseline THEN 'ND105-2025-PLII-v1' ELSE applied.id::text END,applied.id$new$);
 EXECUTE bc265_replace(d,$n$'riskRuleVersion',c.risk_rule_version$n$,
  $new$'riskRuleVersion',c.risk_rule_version,'categoryVersionId',c.category_version_id$new$);
END $patch$;
