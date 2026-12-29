CREATE FUNCTION bc265_item(p_id uuid) RETURNS jsonb LANGUAGE sql STABLE AS $$
 SELECT jsonb_build_object('reviewId',v.id,'kind','BuildingCategory','categoryLabel',v.submitted_label,
 'status',v.status,'revision',v.revision,'versionNumber',v.number,'submittedBy',v.submitted_by,
 'submittedByName',s.full_name,'submittedAt',v.submitted_at,'decidedBy',v.decided_by,
 'decidedByName',d.full_name,'decidedAt',v.decided_at,'reason',v.reason)
 ||expert_review_assignment('BuildingCategory',v.id)
 FROM building_category_versions v JOIN users s ON s.id=v.submitted_by LEFT JOIN users d ON d.id=v.decided_by
 WHERE v.id=p_id AND NOT v.baseline
$$;

-- Only called from the authenticated expert/admin gates, after their
-- separate role and action allowlists. There is no building or 3D preview.
CREATE FUNCTION bc265_review(op text,actor uuid,vid uuid,inp jsonb,req text,expected bigint)
RETURNS jsonb LANGUAGE plpgsql AS $$
DECLARE v building_category_versions; live building_category_versions; affected integer;
 target uuid; assigned uuid; why text:=nullif(btrim(inp->>'reason'),'');
 saved readiness_command_receipts; h text; res jsonb;
BEGIN
 IF op='Get' THEN
  SELECT * INTO STRICT v FROM building_category_versions WHERE id=vid;
  live:=bc265_current(v.category_code);
  SELECT count(*) INTO affected FROM buildings b WHERE b.deleted_at IS NULL AND b.building_type=v.category_code
   AND bc265_calculate(live.rules,b.total_floors,b.floor_area_square_meters)
       IS DISTINCT FROM bc265_calculate(v.rules,b.total_floors,b.floor_area_square_meters);
  RETURN jsonb_build_object('code','OK','result',jsonb_build_object('review',bc265_item(vid),
   'buildingCategory',jsonb_build_object('label',v.submitted_label,'proposed',v.rules,'current',live.rules,'affectedBuildings',affected)));
 ELSIF op='Preview' THEN RETURN jsonb_build_object('code','NOT_FOUND','status',404);
 END IF;
 PERFORM pg_advisory_xact_lock(hashtextextended('fire3d:building-categories',0));
 IF op IN ('Approve','Reject') THEN
  IF req IS NULL OR length(req) NOT BETWEEN 1 AND 128 OR req ~ '[[:space:][:cntrl:]]' THEN
   RETURN jsonb_build_object('code','IDEMPOTENCY_KEY_REQUIRED','status',400); END IF;
  h:=fet3d_jsonb_payload_hash(jsonb_build_object('review',vid,'input',inp,'expected',expected));
  PERFORM pg_advisory_xact_lock(hashtextextended('fire3d:expert-review:'||actor||':'||op||':'||req,0));
  SELECT * INTO saved FROM readiness_command_receipts WHERE actor_id=actor AND operation='Expert'||op AND idempotency_key=req;
  IF FOUND THEN
   IF saved.input_hash<>h THEN RETURN jsonb_build_object('code','IDEMPOTENCY_KEY_CONFLICT','status',409);END IF;
   RETURN saved.result;
  END IF;
 END IF;
 SELECT * INTO STRICT v FROM building_category_versions WHERE id=vid FOR UPDATE;
 PERFORM pg_advisory_xact_lock(hashtextextended('fire3d:expert-assignment',0));
 SELECT assignee_id INTO assigned FROM expert_review_assignments WHERE review_kind='BuildingCategory' AND review_id=vid;
 IF op='Reassign' THEN
  IF v.status<>'Submitted' THEN RETURN jsonb_build_object('code','REVIEW_NOT_PENDING','status',409);END IF;
  IF why IS NULL OR length(why)>500 THEN RETURN jsonb_build_object('code','VALIDATION_ERROR','status',400); END IF;
  target:=(inp->>'expertId')::uuid;
  IF NOT expert_is_available(target) OR target=v.submitted_by THEN RETURN jsonb_build_object('code','EXPERT_NOT_AVAILABLE','status',422); END IF;
  IF assigned IS DISTINCT FROM target THEN
   INSERT INTO expert_review_assignments(review_kind,review_id,assignee_id,assigned_at,source,assigned_by,reason)
    VALUES('BuildingCategory',vid,target,clock_timestamp(),'Reassigned',actor,why)
    ON CONFLICT (review_kind,review_id) DO UPDATE SET assignee_id=target,assigned_at=excluded.assigned_at,
      source='Reassigned',assigned_by=actor,reason=why;
   UPDATE building_category_versions SET revision=revision+1 WHERE id=vid;
   PERFORM bc265_audit(actor,'ExpertReviewAssignment',vid,jsonb_build_object('from',assigned,'to',target,'reason',why));
  END IF;
  RETURN jsonb_build_object('code','OK','result',bc265_item(vid));
 END IF;
 IF op NOT IN ('Approve','Reject') OR assigned IS DISTINCT FROM actor OR v.submitted_by=actor OR NOT expert_is_available(actor) THEN
  RETURN jsonb_build_object('code','REVIEW_NOT_ASSIGNED_TO_YOU','status',403); END IF;
 IF expected IS NULL THEN RETURN jsonb_build_object('code','PRECONDITION_REQUIRED','status',428);END IF;
 IF expected<>v.revision THEN RETURN jsonb_build_object('code','PRECONDITION_FAILED','status',412);END IF;
 IF v.status<>'Submitted' THEN RETURN jsonb_build_object('code','REVIEW_NOT_PENDING','status',409);END IF;
 IF op='Reject' AND (why IS NULL OR length(why)>2000) THEN RETURN jsonb_build_object('code','VALIDATION_ERROR','status',400,
   'errors',bc265_error('reason','A reason of 1–2000 characters is required.')); END IF;
 UPDATE building_category_versions SET status=CASE op WHEN 'Approve' THEN 'Approved' ELSE 'Rejected' END,
  revision=revision+1,decided_by=actor,decided_at=clock_timestamp(),reason=CASE WHEN op='Reject' THEN why END
 WHERE id=vid RETURNING * INTO v;
 UPDATE building_categories SET version=version+1 WHERE code=v.category_code;
 res:=jsonb_build_object('code','OK','result',bc265_item(vid));
 INSERT INTO readiness_command_receipts(actor_id,operation,idempotency_key,input_hash,result) VALUES(actor,'Expert'||op,req,h,res);
 PERFORM bc265_audit(actor,'BuildingCategoryVersion',vid,to_jsonb(v));
 RETURN res;
END $$;

DO $patch$
DECLARE d text; admin_gate boolean; predicate text;
BEGIN
 d:=pg_get_functiondef('public.expert_assign_pending()'::regprocedure);
 d:=bc265_replace(d,' THEN RETURN 0; END IF;', $new$
  AND NOT EXISTS(SELECT FROM building_category_versions v WHERE v.status='Submitted'
   AND NOT EXISTS(SELECT FROM expert_review_assignments a WHERE a.review_kind='BuildingCategory' AND a.review_id=v.id)) THEN RETURN 0; END IF;$new$);
 EXECUTE bc265_replace(d,'ORDER BY 3,2',$new$
  UNION ALL
  SELECT 'BuildingCategory',v.id,v.submitted_at FROM building_category_versions v WHERE v.status='Submitted'
   AND NOT EXISTS(SELECT FROM expert_review_assignments a WHERE a.review_kind='BuildingCategory' AND a.review_id=v.id)
  ORDER BY 3,2$new$);
 d:=pg_get_functiondef('public.expert_release_when_unavailable()'::regprocedure);
 EXECUTE bc265_replace(d,$n$(a.review_kind='Scenario'$n$,$new$
  (a.review_kind='BuildingCategory' AND EXISTS(SELECT FROM building_category_versions v WHERE v.id=a.review_id AND v.status='Submitted'))
  OR (a.review_kind='Scenario'$new$);

 FOREACH admin_gate IN ARRAY ARRAY[false,true] LOOP
  IF admin_gate THEN
   d:=pg_get_functiondef('public.expert_review_admin_gate(text,uuid,uuid,uuid,jsonb,text,bigint)'::regprocedure);
   predicate:=$w$requested_org IS NULL AND (requested_assignee IS NULL OR a.assignee_id=requested_assignee)$w$;
  ELSE
   d:=pg_get_functiondef('public.expert_review_gate(text,uuid,uuid,uuid,jsonb,text,bigint)'::regprocedure);
   predicate:=$w$(requested_assignee='all' OR a.assignee_id=p_actor)$w$;
  END IF;
  d:=bc265_replace(d,$n$IF p_action='List' THEN$n$,$new$
  IF p_action<>'List' AND EXISTS(SELECT FROM building_category_versions WHERE id=p_resource AND NOT baseline) THEN
   RETURN bc265_review(p_action,p_actor,p_resource,p_input,p_key,p_expected);
  END IF;
  IF p_action='List' THEN$new$);
  d:=bc265_replace(d,$n$requested_kind NOT IN('Scenario','Infrastructure')$n$,
                      $new$requested_kind NOT IN('Scenario','Infrastructure','BuildingCategory')$new$);
  d:=bc265_replace(d,'WITH q AS (',$new$WITH q AS (
   SELECT 'BuildingCategory' AS kind,cv.id,cv.submitted_at,cv.decided_at
   FROM building_category_versions cv LEFT JOIN expert_review_assignments a ON a.review_kind='BuildingCategory' AND a.review_id=cv.id
   WHERE NOT cv.baseline AND cv.status=requested_status AND (requested_kind IS NULL OR requested_kind='BuildingCategory')
   AND $new$||predicate||' UNION ALL ');
  EXECUTE bc265_replace(d,'ELSE expert_infrastructure_item(p.id)',$new$WHEN p.kind='BuildingCategory' THEN bc265_item(p.id) ELSE expert_infrastructure_item(p.id)$new$);
 END LOOP;
END $patch$;
