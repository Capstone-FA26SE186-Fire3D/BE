-- Keep the existing permission, receipt, runtime capability and audit paths.
DO $patch$
DECLARE d text;
BEGIN
 d:=pg_get_functiondef('public.library_item_representation(uuid,boolean)'::regprocedure);
 EXECUTE bc265_replace(d,'''latestPublished'',',$new$'buildingCategoryCode',i.building_category_code,'latestPublished',$new$);

 d:=pg_get_functiondef('public.library_gate(text,uuid,uuid,uuid,jsonb,text,bigint)'::regprocedure);
 -- The successful receipt check runs before this validation so pre-cutover retries still work.
 d:=bc265_replace(d,$n$IF p_action='CreateItem' THEN$n$,$new$IF p_action='CreateItem' THEN
  PERFORM pg_advisory_xact_lock_shared(hashtextextended('fire3d:building-categories',0));
  IF p_input->>'buildingCategoryCode' IS NOT NULL THEN
   IF p_input->>'kind' IS DISTINCT FROM 'ScenarioTemplate'
      OR NOT EXISTS(SELECT FROM building_categories WHERE code=p_input->>'buildingCategoryCode') THEN
    RETURN jsonb_build_object('code','VALIDATION_ERROR','status',400,
     'errors',bc265_error('buildingCategoryCode','Choose an existing category for a scenario template only.'));
   END IF;
  ELSIF p_input->>'kind'='ScenarioTemplate' AND bc268_automatic() THEN
   RETURN jsonb_build_object('code','VALIDATION_ERROR','status',400,
    'errors',bc265_error('buildingCategoryCode','Choose a category for this template.'));
  END IF;$new$);
 d:=bc265_replace(d,'INSERT INTO organization_library_items(id,kind,code,created_by',
  'INSERT INTO organization_library_items(id,kind,code,building_category_code,created_by');
 EXECUTE bc265_replace(d,$n$p_input->>'code',p_actor,stamp,stamp$n$,
  $new$p_input->>'code',p_input->>'buildingCategoryCode',p_actor,stamp,stamp$new$);
END $patch$;
