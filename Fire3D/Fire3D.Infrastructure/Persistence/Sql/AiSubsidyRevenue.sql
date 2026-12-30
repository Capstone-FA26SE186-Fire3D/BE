-- #272. No automatic backfill. Eligibility is a signed, applied payment for a
-- provisioned service line plus a PlatformAdmin reconciliation with evidence.
CREATE TEMP TABLE revenue_permissions(role_name text,original_set boolean,original_inherit boolean,changed boolean,had_create boolean) ON COMMIT DROP;
DO $grants$
DECLARE r text; os boolean; oi boolean; c boolean;
BEGIN
 FOREACH r IN ARRAY ARRAY['fet3d_ifc_upload_owner','fet3d_payos_ledger_owner'] LOOP
  SELECT set_option,inherit_option INTO os,oi FROM pg_auth_members WHERE roleid=r::regrole AND member=current_user::regrole;
  c:=NOT pg_has_role(current_user,r,'SET') OR NOT pg_has_role(current_user,r,'USAGE');
  INSERT INTO revenue_permissions VALUES(r,os,oi,c,has_schema_privilege(r,'public','CREATE'));
  IF c THEN EXECUTE format('GRANT %I TO %I WITH SET TRUE,INHERIT TRUE',r,current_user); END IF;
  EXECUTE format('GRANT CREATE ON SCHEMA public TO %I',r);
 END LOOP;
END $grants$;

-- The ledger owner exposes only the facts needed by the private AI gate.
CREATE FUNCTION public.ai_paid_service(p_item uuid)
RETURNS TABLE(organization_id uuid,transaction_id uuid,net_ceiling bigint,starts_at timestamptz,ends_at timestamptz)
LANGUAGE sql STABLE SECURITY DEFINER SET search_path=pg_catalog AS $$
 SELECT q.organization_id,tx.id,floor(i.total_amount)::bigint,
        greatest(u.effective_from,e.starts_at),e.ends_at
 FROM public.quotation_building_items i
 JOIN public.quotations q ON q.id=i.quotation_id AND q.billing_purpose='BuildingService'
 JOIN public.payos_payment_requests req ON req.quotation_id=q.id AND req.organization_id=q.organization_id
    AND req.status='Paid' AND req.paid_at IS NOT NULL AND req.expected_amount=q.total_amount AND req.expected_currency='VND'
 JOIN public.payment_transactions tx ON tx.id=req.paid_transaction_id AND tx.payment_request_id=req.id
    AND tx.status='Applied' AND tx.signature_verified AND tx.signature_verified_at IS NOT NULL
    AND tx.received_currency='VND' AND tx.received_amount=req.expected_amount AND tx.received_order_code=req.order_code
 JOIN public.payment_provisioning_records rec ON rec.quotation_id=q.id AND rec.quotation_item_id=i.id
    AND rec.payment_transaction_id=tx.id AND rec.organization_id=q.organization_id
    AND rec.status='Succeeded' AND rec.provisioned_at IS NOT NULL
 LEFT JOIN public.billing_entitlement_upgrades u ON i.purchase_action='Upgrade' AND u.quotation_item_id=i.id
    AND u.payment_transaction_id=tx.id AND u.entitlement_id=i.upgrade_entitlement_id AND u.provisioning_key=rec.provisioning_key
 JOIN public.service_entitlements e ON e.organization_id=q.organization_id AND e.building_id=i.building_id
    AND e.status<>'Trial' AND e.payment_transaction_id IS NOT NULL AND (
      (i.purchase_action IN ('New','Renewal') AND e.quotation_item_id=i.id AND e.quotation_id=q.id
       AND e.payment_transaction_id=tx.id AND e.provisioning_key=rec.provisioning_key)
      OR (i.purchase_action='Upgrade' AND e.id=u.entitlement_id AND u.effective_from<e.ends_at))
 WHERE i.id=p_item AND q.currency='VND' AND i.currency='VND'
   AND i.total_amount=i.subtotal_amount-i.discount_amount AND i.discount_amount>=0 AND i.total_amount>0
   AND q.tax_amount>=0 AND q.total_amount-q.tax_amount=(
     SELECT sum(l.total_amount) FROM public.quotation_building_items l WHERE l.quotation_id=q.id)
$$;

-- Weight = fraction of the Vietnam calendar month covered by [start,end).
-- LCM(28,29,30,31) keeps every weight exact, even for microsecond boundaries.
-- Differences of cumulative integer quotients conserve every dong.
CREATE FUNCTION public.ai_service_months(p_start timestamptz,p_end timestamptz,p_vnd bigint)
RETURNS TABLE(month_start date,net_vnd bigint) LANGUAGE sql IMMUTABLE SET search_path=pg_catalog AS $$
 WITH period AS (
   SELECT p_start AT TIME ZONE 'Asia/Ho_Chi_Minh' AS a,p_end AT TIME ZONE 'Asia/Ho_Chi_Minh' AS b
 ), weights AS (
   SELECT m::date AS month_start,
     extract(epoch FROM least(b,m+interval '1 month')-greatest(a,m)) *
       (377580 / ((m+interval '1 month')::date - m::date)) AS w
   FROM period CROSS JOIN LATERAL generate_series(date_trunc('month',a),b,interval '1 month') AS s(m)
   WHERE a<b AND m<b
 ), running AS (
   SELECT month_start,div(p_vnd*sum(w) OVER (ORDER BY month_start),sum(w) OVER ())::bigint AS cumulative
   FROM weights
 )
 SELECT month_start,cumulative-lag(cumulative,1,0::bigint) OVER (ORDER BY month_start) FROM running
$$;

-- Evidence history is append-only. The projection holds one current amount per line/month.
CREATE TABLE public.ai_revenue_revisions(
 quotation_item_id uuid NOT NULL REFERENCES public.quotation_building_items(id),
 revision bigint NOT NULL CHECK(revision>0),
 transaction_id uuid NOT NULL REFERENCES public.payment_transactions(id),
 organization_id uuid NOT NULL REFERENCES public.organizations(id),
 classification text NOT NULL CHECK(classification IN ('Real','Test')),
 service_vnd bigint NOT NULL CHECK(service_vnd>=0),
 refunded_vnd bigint NOT NULL CHECK(refunded_vnd BETWEEN 0 AND service_vnd),
 starts_at timestamptz NOT NULL, ends_at timestamptz NOT NULL CHECK(ends_at>starts_at),
 evidence_reference text NOT NULL,
 verified_by uuid NOT NULL REFERENCES public.users(id), verified_at timestamptz NOT NULL DEFAULT clock_timestamp(),
 PRIMARY KEY(quotation_item_id,revision),
 CHECK(classification='Real' OR service_vnd=0)
);
CREATE INDEX ai_revenue_transaction ON public.ai_revenue_revisions(transaction_id,classification);
CREATE INDEX ai_revenue_verifier ON public.ai_revenue_revisions(verified_by);
CREATE TABLE public.ai_revenue_months(
 quotation_item_id uuid NOT NULL, revision bigint NOT NULL,
 organization_id uuid NOT NULL, month_start date NOT NULL,
 net_vnd bigint NOT NULL CHECK(net_vnd>=0),
 PRIMARY KEY(quotation_item_id,month_start),
 FOREIGN KEY(quotation_item_id,revision) REFERENCES public.ai_revenue_revisions(quotation_item_id,revision)
);
CREATE INDEX ai_revenue_period ON public.ai_revenue_months(organization_id,month_start) INCLUDE(net_vnd);

CREATE FUNCTION public.ai_subsidy_limit(p_org uuid,p_month date) RETURNS bigint
LANGUAGE sql STABLE SECURITY DEFINER SET search_path=pg_catalog AS $$
 SELECT div(coalesce(sum(net_vnd),0),20)::bigint FROM public.ai_revenue_months
 WHERE organization_id=p_org AND month_start=p_month
$$;

CREATE FUNCTION public.ai_revenue_gate(p_actor uuid,p_family uuid,p_item uuid,p_input jsonb,p_key text)
RETURNS jsonb LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $$
DECLARE
 src record; current_revision bigint; receipt public.ai_command_receipts; h text; result jsonb;
 kind text:=p_input->>'classification'; evidence text:=btrim(p_input->>'evidenceReference');
 service bigint; refund bigint; expected bigint; actor_role text;
BEGIN
 IF p_key IS NULL OR length(p_key) NOT BETWEEN 1 AND 128 OR p_key ~ '[[:space:][:cntrl:]]' THEN
  RETURN jsonb_build_object('code','IDEMPOTENCY_KEY_REQUIRED','status',400);
 END IF;
 IF kind IS NULL OR kind NOT IN ('Real','Test') OR jsonb_typeof(p_input->'evidenceReference') IS DISTINCT FROM 'string'
    OR length(evidence) NOT BETWEEN 1 AND 200 OR evidence ~ '[[:cntrl:]]' OR evidence !~ '[^[:space:]]'
    OR EXISTS(SELECT FROM unnest(ARRAY['serviceVnd','refundedVnd','expectedRevision']) AS fields(k)
       WHERE jsonb_typeof(p_input->k) IS DISTINCT FROM 'number' OR (p_input->>k) !~ '^[0-9]{1,18}$') THEN
  RETURN jsonb_build_object('code','VALIDATION_ERROR','status',400);
 END IF;
 service:=(p_input->>'serviceVnd')::bigint;
 refund:=(p_input->>'refundedVnd')::bigint;
 expected:=(p_input->>'expectedRevision')::bigint;
 IF refund>service OR (kind='Test' AND service<>0) THEN
  RETURN jsonb_build_object('code','AI_REVENUE_AMOUNT_INVALID','status',422);
 END IF;

 PERFORM pg_advisory_xact_lock(hashtextextended('fire3d:ai-subsidy',0));
 SELECT role::text INTO actor_role FROM public.users WHERE id=p_actor AND is_active AND deleted_at IS NULL;
 IF actor_role IS NULL OR NOT public.fet3d_live_family(p_actor,p_family) THEN
  RETURN jsonb_build_object('code','UNAUTHORIZED','status',401);
 END IF;
 IF actor_role<>'PlatformAdmin' THEN RETURN jsonb_build_object('code','FORBIDDEN','status',403); END IF;
 h:=public.fet3d_jsonb_payload_hash(jsonb_build_object('item',p_item,'input',p_input));
 SELECT * INTO receipt FROM public.ai_command_receipts WHERE actor_user_id=p_actor
    AND operation='AdminVerifyRevenue' AND idempotency_key=p_key;
 IF FOUND THEN
  IF receipt.input_hash<>h THEN RETURN jsonb_build_object('code','IDEMPOTENCY_KEY_CONFLICT','status',409); END IF;
  RETURN jsonb_build_object('code','OK','result',receipt.result,'replayed',true);
 END IF;

 SELECT * INTO src FROM public.ai_paid_service(p_item);
 IF NOT FOUND THEN RETURN jsonb_build_object('code','AI_REVENUE_NOT_ELIGIBLE','status',409); END IF;
 IF service>src.net_ceiling THEN RETURN jsonb_build_object('code','AI_REVENUE_AMOUNT_INVALID','status',422); END IF;
 SELECT coalesce(max(revision),0) INTO current_revision FROM public.ai_revenue_revisions WHERE quotation_item_id=p_item;
 IF expected<>current_revision THEN
  RETURN jsonb_build_object('code','AI_REVENUE_REVISION_CONFLICT','status',409);
 END IF;
 IF EXISTS(SELECT FROM public.ai_revenue_revisions WHERE transaction_id=src.transaction_id AND classification='Test') THEN
  RETURN jsonb_build_object('code','AI_REVENUE_TEST_EXCLUDED','status',409);
 END IF;

 INSERT INTO public.ai_revenue_revisions(quotation_item_id,revision,transaction_id,organization_id,
    classification,service_vnd,refunded_vnd,starts_at,ends_at,evidence_reference,verified_by)
 VALUES(p_item,expected+1,src.transaction_id,src.organization_id,kind,service,refund,src.starts_at,src.ends_at,evidence,p_actor);
 IF kind='Test' THEN
  -- A test payment excludes every line of that transaction, including previously reconciled ones.
  DELETE FROM public.ai_revenue_months m USING public.ai_revenue_revisions r
   WHERE m.quotation_item_id=r.quotation_item_id AND m.revision=r.revision AND r.transaction_id=src.transaction_id;
 ELSE
  DELETE FROM public.ai_revenue_months WHERE quotation_item_id=p_item;
  INSERT INTO public.ai_revenue_months(quotation_item_id,revision,organization_id,month_start,net_vnd)
   SELECT p_item,expected+1,src.organization_id,m.month_start,m.net_vnd
   FROM public.ai_service_months(src.starts_at,src.ends_at,service-refund) m;
 END IF;
 result:=jsonb_build_object('quotationItemId',p_item,'organizationId',src.organization_id,
   'transactionId',src.transaction_id,'revision',expected+1,'classification',kind,'netVnd',service-refund,
   'startsAt',src.starts_at,'endsAt',src.ends_at);
 INSERT INTO public.ai_command_receipts VALUES(p_actor,'AdminVerifyRevenue',p_key,h,result,clock_timestamp());
 INSERT INTO public.audit_logs(id,user_id,organization_id,actor_type,action,target_entity,target_id,correlation_id,new_values,created_at)
 VALUES(gen_random_uuid(),p_actor,NULL,'User','Update','AiRevenueRevision',p_item,src.transaction_id,
    jsonb_build_object('operation','VerifyRevenue','revision',expected+1),clock_timestamp());
 RETURN jsonb_build_object('code','OK','result',result);
END $$;

ALTER TABLE public.ai_revenue_revisions ENABLE ROW LEVEL SECURITY;
ALTER TABLE public.ai_revenue_months ENABLE ROW LEVEL SECURITY;
CREATE POLICY ai_revenue_owner ON public.ai_revenue_revisions TO fet3d_ifc_upload_owner USING(true) WITH CHECK(true);
CREATE POLICY ai_revenue_owner ON public.ai_revenue_months TO fet3d_ifc_upload_owner USING(true) WITH CHECK(true);
REVOKE ALL ON public.ai_revenue_revisions,public.ai_revenue_months FROM PUBLIC;
GRANT SELECT,INSERT ON public.ai_revenue_revisions TO fet3d_ifc_upload_owner;
GRANT SELECT,INSERT,DELETE ON public.ai_revenue_months TO fet3d_ifc_upload_owner;
ALTER FUNCTION public.ai_paid_service(uuid) OWNER TO fet3d_payos_ledger_owner;
ALTER FUNCTION public.ai_service_months(timestamptz,timestamptz,bigint) OWNER TO fet3d_ifc_upload_owner;
ALTER FUNCTION public.ai_subsidy_limit(uuid,date) OWNER TO fet3d_ifc_upload_owner;
ALTER FUNCTION public.ai_revenue_gate(uuid,uuid,uuid,jsonb,text) OWNER TO fet3d_ifc_upload_owner;

DO $grants$
DECLARE s record; r text; sig text;
BEGIN
 FOREACH sig IN ARRAY ARRAY['public.ai_paid_service(uuid)','public.ai_service_months(timestamptz,timestamptz,bigint)',
   'public.ai_subsidy_limit(uuid,date)','public.ai_revenue_gate(uuid,uuid,uuid,jsonb,text)'] LOOP
  EXECUTE format('REVOKE ALL ON FUNCTION %s FROM PUBLIC',sig);
 END LOOP;
 FOR r IN SELECT rolname FROM pg_roles WHERE rolname IN ('anon','authenticated','fire3d_api','fet3d_backend_executor') LOOP
  EXECUTE format('REVOKE ALL ON public.ai_revenue_revisions,public.ai_revenue_months FROM %I',r);
  EXECUTE format('REVOKE ALL ON FUNCTION public.ai_paid_service(uuid),public.ai_service_months(timestamptz,timestamptz,bigint),
    public.ai_subsidy_limit(uuid,date),public.ai_revenue_gate(uuid,uuid,uuid,jsonb,text) FROM %I',r);
  IF r IN ('fire3d_api','fet3d_backend_executor') THEN
   EXECUTE format('GRANT EXECUTE ON FUNCTION public.ai_revenue_gate(uuid,uuid,uuid,jsonb,text) TO %I',r);
  END IF;
 END LOOP;
 GRANT EXECUTE ON FUNCTION public.ai_paid_service(uuid),public.ai_subsidy_limit(uuid,date) TO fet3d_ifc_upload_owner;
 IF EXISTS(SELECT FROM pg_roles WHERE rolname='fet3d_pending_cleanup_owner') THEN
  GRANT SELECT ON public.ai_revenue_revisions TO fet3d_pending_cleanup_owner;
  CREATE POLICY ai_revenue_cleanup ON public.ai_revenue_revisions FOR SELECT TO fet3d_pending_cleanup_owner USING(true);
 END IF;
 FOR s IN SELECT * FROM revenue_permissions LOOP
  IF NOT s.had_create THEN EXECUTE format('REVOKE CREATE ON SCHEMA public FROM %I',s.role_name); END IF;
  IF s.changed THEN
   IF s.original_set IS NULL THEN EXECUTE format('REVOKE %I FROM %I',s.role_name,current_user);
   ELSE EXECUTE format('GRANT %I TO %I WITH SET %s,INHERIT %s',s.role_name,current_user,s.original_set::text,s.original_inherit::text);
   END IF;
  END IF;
 END LOOP;
END $grants$;
