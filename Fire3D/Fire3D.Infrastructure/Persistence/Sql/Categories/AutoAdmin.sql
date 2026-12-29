-- One definition of eligibility for both the aggregate catalog read and the
-- locked single-category recheck. Legacy codes keep the exemption from #265.
CREATE FUNCTION bc268_blockers(k text, counts jsonb) RETURNS text[] LANGUAGE plpgsql STABLE AS $$
DECLARE blockers text[]:='{}';
BEGIN
 IF (bc265_current(k)).id IS NULL THEN
   IF EXISTS(SELECT FROM building_category_versions WHERE category_code=k AND status='Approved') THEN
     blockers:=array_append(blockers,'NotEffective');
   ELSE blockers:=array_append(blockers,'NotApproved'); END IF;
 END IF;
 IF k NOT IN ('Apartment','School') THEN
   IF coalesce((counts->>'inHours')::bigint,0)=0 THEN blockers:=array_append(blockers,'MissingInHoursTemplate'); END IF;
   IF coalesce((counts->>'offHours')::bigint,0)=0 THEN blockers:=array_append(blockers,'MissingOffHoursTemplate'); END IF;
 END IF;
 RETURN blockers;
END $$;

CREATE FUNCTION bc268_summary(c building_categories, counts jsonb) RETURNS jsonb LANGUAGE plpgsql STABLE AS $$
DECLARE live building_category_versions:=bc265_current(c.code); latest building_category_versions;
BEGIN
 SELECT * INTO latest FROM building_category_versions WHERE category_code=c.code ORDER BY number DESC LIMIT 1;
 RETURN jsonb_build_object('code',c.code,'label',c.label,'ruleKey',c.rule_key,'isActive',c.is_active,
   'version',c.version,'etag','"'||c.version||'"','scopeNote',live.rules->'scopeNote','calculation',live.rules->'calculation',
   'approved',bc265_version(live),'latest',bc265_version(latest),'templateCounts',counts,
   'activationBlockers',bc268_blockers(c.code,counts));
END $$;

DO $patch$
DECLARE d text;
BEGIN
 d:=pg_get_functiondef('public.bc265_blockers(text)'::regprocedure);
 EXECUTE bc265_replace(d,'IF (bc265_current(k)).id IS NULL THEN',$new$
 IF bc268_automatic() THEN
   RETURN bc268_blockers(k,(SELECT counts FROM bc268_template_counts(k)));
 END IF;
 IF (bc265_current(k)).id IS NULL THEN$new$);

 d:=pg_get_functiondef('public.bc265_category(building_categories,boolean)'::regprocedure);
 EXECUTE bc265_replace(d,'data:=jsonb_build_object(',$new$
 IF admin_view AND bc268_automatic() THEN
   RETURN bc268_summary(c,(SELECT counts FROM bc268_template_counts(c.code)));
 END IF;
 data:=jsonb_build_object($new$);

 d:=pg_get_functiondef('public.bc265_admin(text,uuid,jsonb,text,bigint)'::regprocedure);
 EXECUTE bc265_replace(d,$n$IF op IN ('Categories','AdminCategories') THEN$n$,$new$
 IF op='AdminCategories' AND bc268_automatic() THEN
   SELECT coalesce(jsonb_agg(bc268_summary(cat,t.counts) ORDER BY cat.code),'[]') INTO res
     FROM building_categories cat JOIN bc268_template_counts() t ON t.category_code=cat.code;
   RETURN jsonb_build_object('code','OK','result',jsonb_build_object('items',res,
      'supportsReview',true,'supportsTemplateCategories',true,
      'allowedRuleKeys',jsonb_build_array('Apartment','School')));
 END IF;
 IF op IN ('Categories','AdminCategories') THEN$new$);

 d:=pg_get_functiondef('public.bc265_templates(text,uuid,jsonb,bigint)'::regprocedure);
 EXECUTE bc265_replace(d,$n$FOREACH slot IN ARRAY ARRAY['InHours','OffHours'] LOOP$n$,$new$
 IF bc268_automatic() THEN
   RETURN jsonb_build_object('code','TEMPLATE_LINKING_AUTOMATIC','status',409);
 END IF;
 FOREACH slot IN ARRAY ARRAY['InHours','OffHours'] LOOP$new$);
END $patch$;
