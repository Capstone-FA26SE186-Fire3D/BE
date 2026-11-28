-- BE#247: PlatformAdmin reads one thẩm định item (detail and 3D preview, the expert's shape) and filters the list by organization.
-- Read-only: PlatformAdmin still never decides (BE#245). Body = expert_review_admin_gate of 20261128150000_ExpertAssignmentFixes
-- with the Get/Preview actions and the organizationId filter added.
CREATE TEMP TABLE admin_review_permissions(original_set boolean,original_inherit boolean,changed boolean,had_create boolean) ON COMMIT DROP;
DO $$ DECLARE os boolean;oi boolean;c boolean;BEGIN
 SELECT set_option,inherit_option INTO os,oi FROM pg_auth_members WHERE roleid='fet3d_ifc_upload_owner'::regrole AND member=current_user::regrole;
 c:=NOT pg_has_role(current_user,'fet3d_ifc_upload_owner','SET') OR NOT pg_has_role(current_user,'fet3d_ifc_upload_owner','USAGE');
 INSERT INTO admin_review_permissions VALUES(os,oi,c,has_schema_privilege('fet3d_ifc_upload_owner','public','CREATE'));
 IF c THEN EXECUTE format('GRANT fet3d_ifc_upload_owner TO %I WITH SET TRUE,INHERIT TRUE',current_user);END IF;
 GRANT CREATE ON SCHEMA public TO fet3d_ifc_upload_owner;
END $$;

CREATE OR REPLACE FUNCTION expert_review_admin_gate(p_action text,p_actor uuid,p_family uuid,p_resource uuid,p_input jsonb,p_key text,p_expected bigint)
RETURNS jsonb LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog,public,pg_temp AS $$
DECLARE actor users;target users;r scenario_content_reviews;v scenario_versions;f fire_infrastructures;b buildings;kind text;current_assignee uuid;
 requested_kind text;requested_status text;requested_assignee uuid;requested_org uuid;page_number integer;page_size integer;total integer;result jsonb;reason_text text;stamp timestamptz;
BEGIN
 IF p_action NOT IN('List','Get','Preview','Reassign') THEN RETURN jsonb_build_object('code','ACTION_INVALID','status',400);END IF;
 PERFORM pg_advisory_xact_lock_shared(hashtextextended('fire3d:identity-management',0));
 SELECT * INTO actor FROM users WHERE id=p_actor AND is_active AND deleted_at IS NULL;
 IF actor.id IS NULL OR p_family IS NULL OR NOT fet3d_live_family(p_actor,p_family) THEN RETURN jsonb_build_object('code','UNAUTHORIZED','status',401);END IF;
 IF actor.role::text<>'PlatformAdmin' THEN RETURN jsonb_build_object('code','FORBIDDEN','status',403);END IF;
 IF p_action='List' THEN
  -- Only the read hands out waiting items first; Reassign takes the Building lock before fire3d:expert-assignment (BE#245).
  PERFORM expert_assign_pending();
  requested_kind:=p_input->>'kind';requested_status:=COALESCE(p_input->>'status','Submitted');requested_assignee:=(p_input->>'assigneeId')::uuid;requested_org:=(p_input->>'organizationId')::uuid;
  page_number:=COALESCE((p_input->>'page')::int,1);page_size:=COALESCE((p_input->>'pageSize')::int,20);
  IF (requested_kind IS NOT NULL AND requested_kind NOT IN('Scenario','Infrastructure')) OR requested_status NOT IN('Submitted','Approved','Rejected')
   OR page_number<1 OR page_size NOT BETWEEN 1 AND 100 THEN RETURN jsonb_build_object('code','VALIDATION_ERROR','status',400);END IF;
  WITH q AS (
   SELECT 'Scenario' AS kind,s.id,s.submitted_at,s.reviewed_at AS decided_at FROM scenario_content_reviews s
    WHERE s.status=requested_status AND (requested_kind IS NULL OR requested_kind='Scenario')
     AND (requested_assignee IS NULL OR EXISTS(SELECT 1 FROM expert_review_assignments a WHERE a.review_kind='Scenario' AND a.review_id=s.id AND a.assignee_id=requested_assignee))
     AND (requested_org IS NULL OR EXISTS(SELECT 1 FROM scenario_versions sv WHERE sv.id=s.scenario_version_id AND sv.organization_id=requested_org))
   UNION ALL
   SELECT 'Infrastructure',i.id,i.submitted_at,i.decided_at FROM fire_infrastructures i
    WHERE i.status=requested_status AND (requested_kind IS NULL OR requested_kind='Infrastructure')
     AND (requested_assignee IS NULL OR EXISTS(SELECT 1 FROM expert_review_assignments a WHERE a.review_kind='Infrastructure' AND a.review_id=i.id AND a.assignee_id=requested_assignee))
     AND (requested_org IS NULL OR i.organization_id=requested_org)),
  paged AS (
   SELECT q.kind,q.id,row_number() OVER(ORDER BY CASE WHEN requested_status='Submitted' THEN q.submitted_at END,
    CASE WHEN requested_status<>'Submitted' THEN q.decided_at END DESC,q.id) rn FROM q)
  SELECT (SELECT count(*) FROM q),
   COALESCE((SELECT jsonb_agg(CASE WHEN p.kind='Scenario' THEN expert_review_item(p.id) ELSE expert_infrastructure_item(p.id) END ORDER BY p.rn)
    FROM paged p WHERE p.rn>(page_number::bigint-1)*page_size AND p.rn<=page_number::bigint*page_size),'[]'::jsonb)
  INTO total,result;
  RETURN jsonb_build_object('code','OK','result',jsonb_build_object('items',result,'totalCount',total,'page',page_number,'pageSize',page_size));
 END IF;

 -- BE#247: read-only detail and 3D preview of one item, the same shape the expert gets; PlatformAdmin still never decides.
 IF p_action IN('Get','Preview') THEN
  SELECT * INTO r FROM scenario_content_reviews WHERE id=p_resource;
  IF r.id IS NOT NULL THEN
   SELECT * INTO v FROM scenario_versions WHERE id=r.scenario_version_id;
   SELECT * INTO b FROM buildings WHERE id=v.building_id;
   IF v.id IS NULL OR b.id IS NULL THEN RETURN jsonb_build_object('code','NOT_FOUND','status',404);END IF;
   IF p_action='Get' THEN
    RETURN jsonb_build_object('code','OK','result',jsonb_build_object('review',expert_review_item(r.id),'content',v.state_snapshot,'rubric',v.rubric,
     'learningObjectives',v.learning_objectives,'learnerInstructions',v.learner_instructions));
   END IF;
   RETURN jsonb_build_object('code','OK','result',jsonb_build_object('buildingId',b.id,'revisionId',v.revision_id));
  END IF;
  -- A Draft is the organization's own work in progress and stays invisible here too.
  SELECT * INTO f FROM fire_infrastructures WHERE id=p_resource AND status<>'Draft';
  SELECT * INTO b FROM buildings WHERE id=f.building_id;
  IF f.id IS NULL OR b.id IS NULL THEN RETURN jsonb_build_object('code','NOT_FOUND','status',404);END IF;
  IF p_action='Get' THEN
   RETURN jsonb_build_object('code','OK','result',jsonb_build_object('review',expert_infrastructure_item(f.id),
    'content',jsonb_build_object('geometry',f.geometry,'runtimeVersion',f.runtime_version,'items',f.items),'rubric',NULL,'learningObjectives',NULL,'learnerInstructions',NULL));
  END IF;
  RETURN jsonb_build_object('code','OK','result',jsonb_build_object('buildingId',b.id,'revisionId',f.revision_id));
 END IF;

 -- Reassign
 reason_text:=NULLIF(btrim(p_input->>'reason'),'');
 IF reason_text IS NULL OR length(reason_text)>500 THEN
  RETURN jsonb_build_object('code','VALIDATION_ERROR','status',400,'errors',jsonb_build_object('reason',jsonb_build_array('A reason of 1-500 characters is required.')));END IF;
 SELECT * INTO r FROM scenario_content_reviews WHERE id=p_resource;
 IF r.id IS NOT NULL THEN
  kind:='Scenario';SELECT * INTO v FROM scenario_versions WHERE id=r.scenario_version_id;SELECT * INTO b FROM buildings WHERE id=v.building_id;
 ELSE
  SELECT * INTO f FROM fire_infrastructures WHERE id=p_resource AND status<>'Draft';
  IF f.id IS NOT NULL THEN kind:='Infrastructure';SELECT * INTO b FROM buildings WHERE id=f.building_id;END IF;
 END IF;
 IF kind IS NULL OR b.id IS NULL THEN RETURN jsonb_build_object('code','NOT_FOUND','status',404);END IF;
 -- Same lock order as a decision (Building, then the item), so a reassignment never races a decision.
 PERFORM pg_advisory_xact_lock(hashtextextended('fire3d:building:'||b.id,0));
 IF kind='Scenario' THEN SELECT * INTO r FROM scenario_content_reviews WHERE id=p_resource FOR UPDATE;
  IF r.status<>'Submitted' THEN RETURN jsonb_build_object('code','REVIEW_NOT_PENDING','status',409);END IF;
 ELSE SELECT * INTO f FROM fire_infrastructures WHERE id=p_resource FOR UPDATE;
  IF f.status<>'Submitted' THEN RETURN jsonb_build_object('code','REVIEW_NOT_PENDING','status',409);END IF;
 END IF;
 SELECT * INTO target FROM users WHERE id=(p_input->>'expertId')::uuid;
 IF target.id IS NULL OR NOT expert_is_available(target.id) THEN
  RETURN jsonb_build_object('code','EXPERT_NOT_AVAILABLE','status',422,'errors',jsonb_build_object('expertId',jsonb_build_array('Choose an active FireSafetyExpert whose email is verified.')));END IF;
 PERFORM pg_advisory_xact_lock(hashtextextended('fire3d:expert-assignment',0));
 SELECT assignee_id INTO current_assignee FROM expert_review_assignments WHERE review_kind=kind AND review_id=p_resource FOR UPDATE;
 IF current_assignee IS DISTINCT FROM target.id THEN
  stamp:=clock_timestamp();
  INSERT INTO expert_review_assignments(review_kind,review_id,assignee_id,assigned_at,source,assigned_by,reason) VALUES(kind,p_resource,target.id,stamp,'Reassigned',p_actor,reason_text)
   ON CONFLICT (review_kind,review_id) DO UPDATE SET assignee_id=EXCLUDED.assignee_id,assigned_at=EXCLUDED.assigned_at,source='Reassigned',
    assigned_by=EXCLUDED.assigned_by,reason=EXCLUDED.reason;
  INSERT INTO audit_logs(id,user_id,organization_id,actor_type,action,target_entity,target_id,correlation_id,old_values,new_values,created_at)
  VALUES(gen_random_uuid(),p_actor,b.organization_id,'User','Update'::audit_action_enum,'ExpertReviewAssignment',p_resource,gen_random_uuid(),
   jsonb_build_object('kind',kind,'assigneeId',current_assignee),
   jsonb_build_object('auditContractVersion',1,'kind',kind,'assigneeId',target.id,'assignedBy',p_actor,'reason',reason_text,'source','Reassigned'),now());
 END IF;
 RETURN jsonb_build_object('code','OK','result',CASE WHEN kind='Scenario' THEN expert_review_item(p_resource) ELSE expert_infrastructure_item(p_resource) END);
END $$;

DO $grants$ DECLARE s record;r text;BEGIN
 ALTER FUNCTION expert_review_admin_gate(text,uuid,uuid,uuid,jsonb,text,bigint) OWNER TO fet3d_ifc_upload_owner;
 REVOKE ALL ON FUNCTION expert_review_admin_gate(text,uuid,uuid,uuid,jsonb,text,bigint) FROM PUBLIC;
 FOREACH r IN ARRAY ARRAY['anon','authenticated'] LOOP IF EXISTS(SELECT 1 FROM pg_roles WHERE rolname=r) THEN
  EXECUTE format('REVOKE ALL ON FUNCTION expert_review_admin_gate(text,uuid,uuid,uuid,jsonb,text,bigint) FROM %I',r);END IF;END LOOP;
 FOREACH r IN ARRAY ARRAY['fet3d_backend_executor','fire3d_api'] LOOP IF EXISTS(SELECT 1 FROM pg_roles WHERE rolname=r) THEN
  EXECUTE format('GRANT EXECUTE ON FUNCTION expert_review_admin_gate(text,uuid,uuid,uuid,jsonb,text,bigint) TO %I',r);END IF;END LOOP;
 SELECT * INTO s FROM admin_review_permissions;
 IF NOT s.had_create THEN REVOKE CREATE ON SCHEMA public FROM fet3d_ifc_upload_owner;END IF;
 IF s.changed THEN IF s.original_set IS NULL THEN EXECUTE format('REVOKE fet3d_ifc_upload_owner FROM %I',current_user);
 ELSE EXECUTE format('GRANT fet3d_ifc_upload_owner TO %I WITH SET %s,INHERIT %s',current_user,CASE WHEN s.original_set THEN 'TRUE' ELSE 'FALSE' END,CASE WHEN s.original_inherit THEN 'TRUE' ELSE 'FALSE' END);END IF;END IF;
END $grants$;
