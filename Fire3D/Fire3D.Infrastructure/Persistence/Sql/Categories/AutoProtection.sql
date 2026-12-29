-- Called with the catalog lock and item row held. Run only after all other
-- rejection checks, immediately before writing the item or version.
CREATE FUNCTION bc268_change(i organization_library_items, enabled boolean,
 candidate organization_library_versions DEFAULT NULL)
RETURNS jsonb LANGUAGE plpgsql SET search_path=pg_catalog,public,pg_temp AS $$
DECLARE old_number integer; old_hours text; next_hours text; proposed text;
        field text; total jsonb; k text:=i.building_category_code;
BEGIN
 IF k IS NULL THEN RETURN NULL; END IF;
 SELECT number,hours INTO old_number,old_hours FROM bc268_latest(i.id);
 next_hours:=old_hours;
 IF candidate.id IS NOT NULL THEN
   proposed:=candidate.payload#>>'{state,workingHours}';
   IF proposed IS NULL OR proposed NOT IN ('InHours','OffHours') THEN
     RETURN jsonb_build_object('code','CONTENT_INVALID','status',422,
       'errors',bc265_error('payload.state.workingHours','Choose InHours or OffHours.'),
       'issues',jsonb_build_array(jsonb_build_object('path','$.payload.state.workingHours',
       'code',CASE WHEN proposed IS NULL THEN 'FIELD_REQUIRED' ELSE 'INVALID_VALUE' END,
       'message','Choose InHours or OffHours.')));
   END IF;
   IF old_number IS NULL OR candidate.version_number>old_number THEN next_hours:=proposed; END IF;
 END IF;
 IF NOT bc268_automatic() THEN RETURN NULL; END IF;
 IF NOT i.is_active OR old_hours NOT IN ('InHours','OffHours') THEN old_hours:=NULL; END IF;
 IF NOT enabled OR next_hours NOT IN ('InHours','OffHours') THEN next_hours:=NULL; END IF;
 IF old_hours IS NOT DISTINCT FROM next_hours THEN RETURN NULL; END IF;
 IF old_hours IS NOT NULL AND k NOT IN ('Apartment','School')
    AND EXISTS(SELECT FROM building_categories WHERE code=k AND is_active) THEN
   SELECT counts INTO STRICT total FROM bc268_template_counts(k);
   IF (total->>CASE old_hours WHEN 'InHours' THEN 'inHours' ELSE 'offHours' END)::bigint<=1 THEN
     field:=CASE WHEN candidate.id IS NULL THEN 'isActive' ELSE 'payload.state.workingHours' END;
     RETURN jsonb_build_object('code','TEMPLATE_IN_USE','status',409,
       'errors',bc265_error(field,'Publish a replacement for '||old_hours||' or disable the category first.'));
   END IF;
 END IF;
 UPDATE building_categories SET version=version+1 WHERE code=k;
 RETURN NULL;
END $$;

DO $patch$
DECLARE d text:=pg_get_functiondef('public.library_gate(text,uuid,uuid,uuid,jsonb,text,bigint)'::regprocedure);
BEGIN
 -- UpdateItem already locks the catalog before its row in #265. Publish must
 -- also serialize with activation and cutover before taking a version lock.
 d:=bc265_replace(d,$n$IF p_action IN('CreateItem','CreateVersion') THEN$n$,$new$
 IF p_action='PublishVersion' THEN
  PERFORM pg_advisory_xact_lock(hashtextextended('fire3d:building-categories',0));
 END IF;
 IF p_action IN('CreateItem','CreateVersion') THEN$new$);
 d:=bc265_replace(d,$n$IF NOT (p_input->>'isActive')::boolean AND EXISTS($n$,
  $new$IF NOT bc268_automatic() AND NOT (p_input->>'isActive')::boolean AND EXISTS($new$);
 d:=bc265_replace(d,'UPDATE organization_library_items SET is_active=', $new$
  result:=bc268_change(i,(p_input->>'isActive')::boolean);
  IF result IS NOT NULL THEN RETURN result; END IF;
  UPDATE organization_library_items SET is_active=$new$);
 EXECUTE bc265_replace(d,$n$UPDATE organization_library_versions SET status='Published'$n$,$new$
  result:=bc268_change(i,i.is_active,v);
  IF result IS NOT NULL THEN RETURN result; END IF;
  UPDATE organization_library_versions SET status='Published'$new$);
END $patch$;
