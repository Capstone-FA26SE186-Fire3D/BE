CREATE FUNCTION bc265_error(field text,msg text) RETURNS jsonb LANGUAGE sql IMMUTABLE AS $$
 SELECT jsonb_build_object(field,jsonb_build_array(msg))
$$;

CREATE FUNCTION bc265_validate(r jsonb) RETURNS jsonb LANGUAGE plpgsql AS $$
DECLARE errors jsonb:='{}'; k text; val text; floors numeric; area numeric; g1f numeric; g1a numeric;
BEGIN
 IF coalesce(r->>'calculation','') NOT IN ('FloorsOrArea','AreaOnly') THEN
  errors:=errors||bc265_error('calculation','Choose FloorsOrArea or AreaOnly.');
 END IF;
 FOREACH k IN ARRAY ARRAY['group1','group2'] LOOP
  floors:=(r->k->>'floors')::numeric;
  area:=(r->k->>'areaSquareMeters')::numeric;
  IF r->>'calculation'='AreaOnly' THEN
   IF floors IS NOT NULL THEN errors:=errors||bc265_error(k||'.floors','Leave floors empty for AreaOnly.'); END IF;
  ELSIF floors IS NULL OR floors NOT BETWEEN 1 AND 200 OR trunc(floors)<>floors OR floors>=g1f THEN
   errors:=errors||bc265_error(k||'.floors','Use 1–200 whole floors. Group 2 must be lower than Group 1.');
  END IF;
  IF area IS NULL OR area<=0 OR area>10000000 OR round(area,2)<>area OR area>=g1a THEN
   errors:=errors||bc265_error(k||'.areaSquareMeters','Use 0.01–10000000 m² with at most two decimals. Group 2 must be lower than Group 1.');
  END IF;
  IF k='group1' THEN g1f:=floors; g1a:=area; END IF;
 END LOOP;
 FOREACH k IN ARRAY ARRAY['document','section','scopeNote'] LOOP
  val:=CASE WHEN k='scopeNote' THEN r->>k ELSE r->'legal'->>k END;
  IF coalesce(length(btrim(val)),0) NOT BETWEEN 1 AND (CASE WHEN k='scopeNote' THEN 500 ELSE 200 END) OR val ~ '[[:cntrl:]]' THEN
   errors:=errors||bc265_error(CASE WHEN k='scopeNote' THEN k ELSE 'legal.'||k END,'Required text is empty, too long or contains control characters.');
  END IF;
 END LOOP;
 val:=r#>>'{legal,effectiveDate}';
 IF coalesce(val,'') !~ '^[0-9]{4}-[0-9]{2}-[0-9]{2}$' OR NOT pg_input_is_valid(val,'date') THEN
  errors:=errors||bc265_error('legal.effectiveDate','Use a valid calendar date YYYY-MM-DD.');
 END IF;
 val:=r#>>'{legal,sourceUrl}';
 IF length(val)>2000 OR coalesce(val,'') !~* '^https://[a-z0-9]([a-z0-9.-]*[a-z0-9])?(:[0-9]{1,5})?([/?#][^[:space:][:cntrl:]]*)?$' THEN
  errors:=errors||bc265_error('legal.sourceUrl','Provide an absolute HTTPS URL.');
 END IF;
 RETURN errors;
END $$;

CREATE FUNCTION bc265_version(v building_category_versions) RETURNS jsonb LANGUAGE sql STABLE AS $$
 SELECT CASE WHEN v.id IS NOT NULL THEN jsonb_build_object(
 'versionId',v.id,'number',v.number,'status',v.status,'rules',v.rules,'submittedAt',v.submitted_at,
 'submittedLabel',v.submitted_label,'submittedBy',v.submitted_by,'decidedAt',v.decided_at,
 'decidedByName',(SELECT full_name FROM users WHERE id=v.decided_by),'reason',v.reason,'baseline',v.baseline) END
$$;

CREATE FUNCTION bc265_blockers(k text) RETURNS text[] LANGUAGE plpgsql STABLE AS $$
DECLARE blockers text[]:='{}'; slot text;
BEGIN
 IF (bc265_current(k)).id IS NULL THEN
  IF EXISTS(SELECT FROM building_category_versions WHERE category_code=k AND status='Approved') THEN
   blockers:=array_append(blockers,'NotEffective');
  ELSE blockers:=array_append(blockers,'NotApproved'); END IF;
 END IF;
 -- Legacy categories were already live before template binding existed.
 IF k NOT IN ('School','Apartment') THEN
  FOREACH slot IN ARRAY ARRAY['InHours','OffHours'] LOOP
   IF NOT EXISTS(SELECT FROM building_category_template_links l
     JOIN organization_library_versions v ON v.id=l.version_id
     JOIN organization_library_items i ON i.id=v.item_id
     WHERE l.category_code=k AND l.hours=slot AND v.status='Published' AND i.is_active
       AND i.kind='ScenarioTemplate' AND v.payload#>>'{state,workingHours}'=slot) THEN
    blockers:=array_append(blockers,'Missing'||slot||'Template');
   END IF;
  END LOOP;
 END IF;
 RETURN blockers;
END $$;

CREATE OR REPLACE FUNCTION bc265_selectable(p_code text) RETURNS boolean
LANGUAGE sql STABLE SECURITY DEFINER SET search_path=pg_catalog,public,pg_temp AS $$
 SELECT EXISTS(SELECT 1 FROM building_categories WHERE code=p_code AND is_active)
    AND cardinality(bc265_blockers(p_code))=0
$$;

CREATE FUNCTION bc265_category(c building_categories,admin_view boolean) RETURNS jsonb LANGUAGE plpgsql STABLE AS $$
DECLARE live building_category_versions:=bc265_current(c.code); latest building_category_versions; data jsonb;
BEGIN
 data:=jsonb_build_object('code',c.code,'label',c.label,'ruleKey',c.rule_key,'isActive',c.is_active,
 'version',c.version,'etag','"'||c.version||'"','scopeNote',live.rules->'scopeNote','calculation',live.rules->'calculation');
 IF NOT admin_view THEN
  RETURN data||jsonb_build_object('isActive',c.is_active AND cardinality(bc265_blockers(c.code))=0);
 END IF;
 SELECT * INTO latest FROM building_category_versions WHERE category_code=c.code ORDER BY number DESC LIMIT 1;
 RETURN data||jsonb_build_object('approved',bc265_version(live),'latest',bc265_version(latest),'activationBlockers',bc265_blockers(c.code));
END $$;

CREATE FUNCTION bc265_audit(actor uuid,entity text,target uuid,details jsonb) RETURNS void LANGUAGE sql AS $$
 INSERT INTO audit_logs(id,user_id,actor_type,action,target_entity,target_id,correlation_id,new_values,created_at)
 VALUES(gen_random_uuid(),actor,'User','Update',entity,target,gen_random_uuid(),details,clock_timestamp())
$$;

CREATE FUNCTION bc265_admin(op text,actor uuid,inp jsonb,req text,expected bigint) RETURNS jsonb
LANGUAGE plpgsql AS $$
DECLARE c building_categories; k text:=inp->>'code'; title text:=btrim(inp->>'label');
 r jsonb:=inp-'code'-'label'; errs jsonb:='{}'; res jsonb; h text; saved building_category_receipts;
 vid uuid; blockers text[]; submitting boolean:=op IN ('CreateCategory','SubmitCategory');
BEGIN
 IF op IN ('Categories','AdminCategories') THEN
  SELECT coalesce(jsonb_agg(bc265_category(cat,op='AdminCategories') ORDER BY cat.code),'[]') INTO res
   FROM building_categories cat WHERE op='AdminCategories' OR (bc265_current(cat.code)).id IS NOT NULL;
  RETURN jsonb_build_object('code','OK','result',jsonb_build_object('items',res,'supportsReview',true,
   'allowedRuleKeys',jsonb_build_array('Apartment','School')));
 END IF;
 PERFORM pg_advisory_xact_lock(hashtextextended('fire3d:building-categories',0));
 IF submitting THEN
  IF req IS NULL OR length(req) NOT BETWEEN 1 AND 128 OR req ~ '[[:space:][:cntrl:]]' THEN
   RETURN jsonb_build_object('code','IDEMPOTENCY_KEY_REQUIRED','status',400); END IF;
  h:=fet3d_jsonb_payload_hash(jsonb_build_object('input',inp,'expected',expected));
  SELECT * INTO saved FROM building_category_receipts WHERE actor_id=actor AND operation=op AND request_key=req;
  IF FOUND THEN
   IF saved.input_hash<>h THEN RETURN jsonb_build_object('code','IDEMPOTENCY_KEY_CONFLICT','status',409); END IF;
   RETURN saved.result;
  END IF;
  errs:=bc265_validate(r);
 END IF;
 IF op='CreateCategory' THEN k:='C'||replace(gen_random_uuid()::text,'-','');
 ELSE
  SELECT * INTO c FROM building_categories WHERE code=k FOR UPDATE;
  IF NOT FOUND THEN RETURN jsonb_build_object('code','NOT_FOUND','status',404); END IF;
  IF expected IS NULL THEN RETURN jsonb_build_object('code','PRECONDITION_REQUIRED','status',428); END IF;
  IF expected<>c.version THEN RETURN jsonb_build_object('code','PRECONDITION_FAILED','status',412); END IF;
 END IF;
 IF op<>'SubmitCategory' THEN
  IF coalesce(length(title),0) NOT BETWEEN 1 AND 200 OR title ~ '[[:cntrl:]]' THEN
   errs:=errs||bc265_error('label','Enter a label of 1–200 characters.');
  ELSIF EXISTS(SELECT FROM building_categories WHERE code<>k AND lower(regexp_replace(btrim(label),'[[:space:]]+',' ','g'))=lower(regexp_replace(title,'[[:space:]]+',' ','g'))) THEN
   RETURN jsonb_build_object('code','CATEGORY_NAME_TAKEN','status',409,'errors',bc265_error('label','This label is in use.'));
  END IF;
 END IF;
 IF errs<>'{}' THEN RETURN jsonb_build_object('code','VALIDATION_ERROR','status',422,'errors',errs); END IF;
 IF submitting THEN
  IF EXISTS(SELECT FROM building_category_versions WHERE category_code=k AND status='Submitted') THEN
   RETURN jsonb_build_object('code','CATEGORY_VERSION_PENDING','status',409); END IF;
  IF op='CreateCategory' THEN
   INSERT INTO building_categories(code,label,is_active) VALUES(k,title,false) RETURNING * INTO c;
  ELSE
   UPDATE building_categories SET version=version+1 WHERE code=k RETURNING * INTO c;
  END IF;
  INSERT INTO building_category_versions(category_code,number,submitted_label,rules,effective_date,submitted_by)
  SELECT k,coalesce(max(number),0)+1,c.label,r,(r#>>'{legal,effectiveDate}')::date,actor
  FROM building_category_versions WHERE category_code=k RETURNING id INTO vid;
  PERFORM expert_assign_pending();
 ELSE
  IF c.rule_key IS DISTINCT FROM inp->>'ruleKey' OR jsonb_typeof(inp->'isActive') IS DISTINCT FROM 'boolean' THEN
   RETURN jsonb_build_object('code','BUILDING_CATEGORY_RULE_IMMUTABLE','status',422); END IF;
  IF (inp->>'isActive')::boolean THEN
   blockers:=bc265_blockers(k);
   IF cardinality(blockers)>0 THEN RETURN jsonb_build_object('code','CATEGORY_NOT_READY','status',422,
    'errors',jsonb_build_object('activationBlockers',blockers)); END IF;
  END IF;
  UPDATE building_categories SET label=title,is_active=(inp->>'isActive')::boolean,version=version+1 WHERE code=k RETURNING * INTO c;
 END IF;
 res:=jsonb_build_object('code','OK','result',bc265_category(c,true));
 PERFORM bc265_audit(actor,'BuildingCategory',coalesce(vid,gen_random_uuid()),to_jsonb(c)||jsonb_build_object('operation',op));
 IF submitting THEN INSERT INTO building_category_receipts VALUES(actor,op,req,h,res); END IF;
 RETURN res;
END $$;

DO $patch$
DECLARE d text:=pg_get_functiondef('public.building_review3_gate(text,uuid,uuid,uuid,jsonb,text,bigint)'::regprocedure);
 first_pos int:=strpos(d,$n$IF p_action IN('AdminCategories','PutCategory')$n$);
 last_pos int:=strpos(d,$n$ELSIF p_action IN('Provinces','Wards')$n$);
BEGIN
 IF first_pos=0 OR last_pos<=first_pos THEN RAISE EXCEPTION 'Unexpected Review 3 gate'; END IF;
 EXECUTE left(d,first_pos-1)||$new$
 IF p_action IN('Categories','AdminCategories','PutCategory','CreateCategory','SubmitCategory') THEN
  IF p_action<>'Categories' AND actor.role<>'PlatformAdmin' THEN RETURN jsonb_build_object('code','FORBIDDEN','status',403);END IF;
  RETURN bc265_admin(p_action,p_actor,p_input,p_key,p_expected);
 $new$||substr(d,last_pos);
END $patch$;
