-- Effective dates are Vietnamese calendar days. Closing enrollment for a
-- category does not invalidate the rule on buildings already using it.
CREATE FUNCTION bc265_current(p_code text) RETURNS building_category_versions
LANGUAGE sql STABLE SET search_path=pg_catalog,public,pg_temp AS $$
 SELECT v FROM building_category_versions v
 WHERE v.category_code=p_code AND v.status='Approved'
 AND v.effective_date <= (statement_timestamp() AT TIME ZONE 'Asia/Ho_Chi_Minh')::date
 ORDER BY v.effective_date DESC,v.number DESC LIMIT 1
$$;

CREATE FUNCTION bc265_calculate(r jsonb,f integer,a numeric) RETURNS text
LANGUAGE sql IMMUTABLE AS $$
 SELECT CASE
 WHEN r IS NULL THEN NULL
 WHEN (r->>'calculation'='FloorsOrArea' AND f >= (r#>>'{group1,floors}')::integer)
   OR a >= (r#>>'{group1,areaSquareMeters}')::numeric THEN 'Group1'
 WHEN a IS NULL THEN NULL
 WHEN (r->>'calculation'='FloorsOrArea' AND f >= (r#>>'{group2,floors}')::integer)
   OR a >= (r#>>'{group2,areaSquareMeters}')::numeric THEN 'Group2'
 ELSE 'BelowThreshold' END
$$;

CREATE FUNCTION bc265_risk(p_code text,f integer,a numeric) RETURNS text
LANGUAGE sql STABLE SECURITY DEFINER SET search_path=pg_catalog,public,pg_temp AS $$
 SELECT bc265_calculate((bc265_current(p_code)).rules,f,a)
$$;

-- Fail closed if a previous migration changes a gate. Match tokens within
-- lines: the idempotent EF script adds indentation on every following line.
CREATE FUNCTION bc265_replace(d text,needle text,replacement text) RETURNS text
LANGUAGE plpgsql AS $$
BEGIN
 IF (length(d)-length(replace(d,needle,'')))/length(needle) <> 1 THEN RAISE EXCEPTION 'Expected one occurrence of %',needle; END IF;
 RETURN replace(d,needle,replacement);
END $$;

DO $patch$
DECLARE d text:=pg_get_functiondef('public.dossier_risk_snapshot(buildings,uuid)'::regprocedure);
BEGIN
 IF array_length(string_to_array(d,'RETURN ''{}'';'),1)-1<>3 THEN RAISE EXCEPTION 'Unexpected dossier snapshot'; END IF;
 EXECUTE replace(d,'RETURN ''{}'';', $new$RETURN jsonb_build_object('riskGroup',bc265_risk(b.building_type::text,b.total_floors,b.floor_area_square_meters));$new$);
END $patch$;

CREATE FUNCTION bc265_selectable(p_code text) RETURNS boolean
LANGUAGE sql STABLE SECURITY DEFINER SET search_path=pg_catalog,public,pg_temp AS $$
 SELECT EXISTS(SELECT 1 FROM building_categories WHERE code=p_code AND is_active)
    AND (bc265_current(p_code)).id IS NOT NULL
$$;
