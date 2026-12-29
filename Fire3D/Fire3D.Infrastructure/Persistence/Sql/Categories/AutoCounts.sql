-- Match library_item_representation: newest by version number, not publish time.
-- Pick the winning version BEFORE inspecting hours. Invalid hours contribute zero.
CREATE FUNCTION bc268_latest(p_item uuid)
RETURNS TABLE(number integer,hours text) LANGUAGE sql STABLE AS $$
 SELECT version_number,payload#>>'{state,workingHours}'
 FROM public.organization_library_versions
 WHERE item_id=p_item AND status='Published'
 ORDER BY version_number DESC LIMIT 1
$$;

CREATE FUNCTION bc268_template_counts(p_code text DEFAULT NULL)
RETURNS TABLE(category_code text,counts jsonb) LANGUAGE sql STABLE AS $$
 SELECT c.code,jsonb_build_object(
   'inHours', count(*) FILTER (WHERE v.hours='InHours'),
   'offHours',count(*) FILTER (WHERE v.hours='OffHours'))
 FROM public.building_categories c
 LEFT JOIN public.organization_library_items i ON i.building_category_code=c.code
    AND i.kind='ScenarioTemplate' AND i.is_active
 LEFT JOIN LATERAL public.bc268_latest(i.id) v ON true
 WHERE p_code IS NULL OR c.code=p_code
 GROUP BY c.code
$$;
