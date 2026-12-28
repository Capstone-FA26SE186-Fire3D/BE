CREATE FUNCTION bc265_templates(op text,actor uuid,inp jsonb,expected bigint)
RETURNS jsonb LANGUAGE plpgsql AS $$
DECLARE c building_categories; slot text; field text; link uuid; errs jsonb:='{}'; res jsonb;
BEGIN
 IF op='PutTemplates' THEN
  PERFORM pg_advisory_xact_lock(hashtextextended('fire3d:building-categories',0));
 END IF;
 SELECT * INTO c FROM building_categories WHERE code=inp->>'code';
 IF NOT FOUND THEN RETURN jsonb_build_object('code','NOT_FOUND','status',404); END IF;
 IF op='PutTemplates' THEN
  IF expected IS NULL THEN RETURN jsonb_build_object('code','PRECONDITION_REQUIRED','status',428); END IF;
  IF expected<>c.version THEN RETURN jsonb_build_object('code','PRECONDITION_FAILED','status',412); END IF;
  FOREACH slot IN ARRAY ARRAY['InHours','OffHours'] LOOP
   field:=CASE slot WHEN 'InHours' THEN 'inHoursTemplateVersionId' ELSE 'offHoursTemplateVersionId' END;
   link:=(inp->>field)::uuid;
   IF link IS NULL THEN
    IF c.is_active THEN errs:=errs||bc265_error(field,'Disable this category before clearing a slot.'); END IF;
   ELSIF NOT EXISTS(SELECT FROM organization_library_versions v JOIN organization_library_items i ON i.id=v.item_id
     WHERE v.id=link AND i.is_active AND i.kind='ScenarioTemplate' AND v.status='Published'
      AND v.payload#>>'{state,workingHours}'=slot) THEN
    errs:=errs||bc265_error(field,'Choose an active published ScenarioTemplate version for '||slot||'.');
   END IF;
  END LOOP;
  IF errs<>'{}' THEN RETURN jsonb_build_object('code','VALIDATION_ERROR','status',422,'errors',errs); END IF;
  DELETE FROM building_category_template_links WHERE category_code=c.code;
  INSERT INTO building_category_template_links(category_code,hours,version_id)
   SELECT c.code,x.slot,x.vid::uuid FROM (VALUES
    ('InHours',inp->>'inHoursTemplateVersionId'), ('OffHours',inp->>'offHoursTemplateVersionId')) x(slot,vid)
   WHERE x.vid IS NOT NULL;
  UPDATE building_categories SET version=version+1 WHERE code=c.code RETURNING * INTO c;
  PERFORM bc265_audit(actor,'BuildingCategoryTemplates',gen_random_uuid(),inp||jsonb_build_object('version',c.version));
 END IF;
 SELECT jsonb_build_object('code',c.code,'etag','"'||c.version||'"','version',c.version,
  'inHoursTemplateVersionId',(SELECT version_id FROM building_category_template_links WHERE category_code=c.code AND hours='InHours'),
  'offHoursTemplateVersionId',(SELECT version_id FROM building_category_template_links WHERE category_code=c.code AND hours='OffHours'),
  'activationBlockers',bc265_blockers(c.code)) INTO res;
 RETURN jsonb_build_object('code','OK','result',res);
END $$;

DO $patch$
DECLARE d text:=pg_get_functiondef('public.building_review3_gate(text,uuid,uuid,uuid,jsonb,text,bigint)'::regprocedure);
BEGIN
 EXECUTE bc265_replace(d,$n$IF p_action IN('Categories','AdminCategories'$n$,$new$
 IF p_action IN('GetTemplates','PutTemplates') THEN
  IF actor.role<>'PlatformAdmin' THEN RETURN jsonb_build_object('code','FORBIDDEN','status',403);END IF;
  RETURN bc265_templates(p_action,p_actor,p_input,p_expected);
 END IF;
 IF p_action IN('Categories','AdminCategories'$new$);

 -- Take the same lock before locking a library item, so a hide cannot
 -- race the activation check or a replacement of the two links.
 d:=pg_get_functiondef('public.library_gate(text,uuid,uuid,uuid,jsonb,text,bigint)'::regprocedure);
 d:=bc265_replace(d,$n$ELSIF p_action='UpdateItem' THEN$n$,$new$ELSIF p_action='UpdateItem' THEN
  PERFORM pg_advisory_xact_lock(hashtextextended('fire3d:building-categories',0));$new$);
 EXECUTE bc265_replace(d,'UPDATE organization_library_items SET is_active=', $new$
  IF NOT (p_input->>'isActive')::boolean AND EXISTS(
   SELECT FROM building_category_template_links l JOIN building_categories c ON c.code=l.category_code
   JOIN organization_library_versions lv ON lv.id=l.version_id WHERE c.is_active AND lv.item_id=i.id) THEN
   RETURN jsonb_build_object('code','TEMPLATE_IN_USE','status',409,
      'errors',bc265_error('isActive','Replace the template or disable the linked category first.'));
  END IF;
  UPDATE organization_library_items SET is_active=$new$);
END $patch$;
