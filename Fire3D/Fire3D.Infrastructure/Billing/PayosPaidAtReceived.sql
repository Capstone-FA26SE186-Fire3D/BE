-- Audit fix (28/11/2026): process_payos_inbox records paid_at as the time the signed PayOS webhook was received
-- (payos_webhook_inbox.verified_at), not the time the recovery worker processed it. A late worker tick (PayOS calls run first, the
-- PAYOS_AWAITING_BIND backoff) no longer pushes a payment past the quotation deadline (top-up/upgrade NEEDS_RECONCILE for good) or
-- moves a v7 service period (BE#241). Body = the live one (BillingV7UpgradeTopUp.sql) with that one change.
CREATE TEMP TABLE payos_paid_at_permissions(original_set boolean,original_inherit boolean,changed boolean,had_create boolean) ON COMMIT DROP;
DO $$ DECLARE os boolean;oi boolean;c boolean;BEGIN
 SELECT set_option,inherit_option INTO os,oi FROM pg_auth_members WHERE roleid='fet3d_payos_ledger_owner'::regrole AND member=current_user::regrole;
 c:=NOT pg_has_role(current_user,'fet3d_payos_ledger_owner','SET') OR NOT pg_has_role(current_user,'fet3d_payos_ledger_owner','USAGE');
 INSERT INTO payos_paid_at_permissions VALUES(os,oi,c,has_schema_privilege('fet3d_payos_ledger_owner','public','CREATE'));
 IF c THEN EXECUTE format('GRANT fet3d_payos_ledger_owner TO %I WITH SET TRUE,INHERIT TRUE',current_user);END IF;
 GRANT CREATE ON SCHEMA public TO fet3d_payos_ledger_owner;
END $$;

CREATE OR REPLACE FUNCTION public.process_payos_inbox(p_inbox uuid, p_lease uuid)
 RETURNS uuid
 LANGUAGE plpgsql
 SECURITY DEFINER
 SET search_path TO 'pg_catalog'
AS $function$
DECLARE ev public.payos_webhook_inbox%ROWTYPE; req public.payos_payment_requests%ROWTYPE;
 op public.billing_checkout_operations%ROWTYPE; old public.payment_transactions%ROWTYPE;
 tid uuid; reason text; quote uuid;
BEGIN
 SELECT * INTO ev FROM public.payos_webhook_inbox WHERE id=p_inbox FOR UPDATE;
 IF NOT FOUND OR p_lease IS NULL OR ev.lease_until IS NULL OR ev.lease_token IS DISTINCT FROM p_lease OR ev.lease_until<=clock_timestamp()
  OR ev.verified_at IS NULL THEN RAISE EXCEPTION 'PAYOS_STALE_LEASE'; END IF;
 SELECT quotation_id INTO quote FROM public.billing_checkout_operations WHERE order_code=ev.order_code;
 IF quote IS NULL THEN
  UPDATE public.payos_webhook_inbox SET status='NeedsReconcile',last_error='PAYOS_UNKNOWN_ORDER',lease_token=NULL,lease_until=NULL,
   next_attempt_at=clock_timestamp()+interval '30 minutes' WHERE id=ev.id;RETURN NULL;
 END IF;
 -- Same order as checkout binding: operation -> quotation -> request. No identity dependency for accepted money.
 SELECT * INTO op FROM public.billing_checkout_operations WHERE order_code=ev.order_code FOR UPDATE;
 PERFORM 1 FROM public.quotations WHERE id=quote FOR UPDATE;
 SELECT * INTO req FROM public.payos_payment_requests WHERE id=op.payment_request_id FOR UPDATE;
 IF NOT FOUND THEN
  UPDATE public.payos_webhook_inbox SET status='NeedsReconcile',last_error='PAYOS_AWAITING_BIND',lease_token=NULL,lease_until=NULL,
   next_attempt_at=clock_timestamp()+make_interval(secs=>least(1800,30*power(2,least(ev.attempts-1,6)))::double precision) WHERE id=ev.id;RETURN NULL;
 END IF;
 PERFORM pg_advisory_xact_lock(hashtextextended('fet3d:payos:reference:'||(ev.payload->>'Reference'),0));
 SELECT * INTO old FROM public.payment_transactions WHERE provider_transaction_id=ev.payload->>'Reference';
 IF FOUND THEN
  IF old.payment_request_id<>req.id OR old.raw_payload IS DISTINCT FROM ev.payload THEN
   RAISE EXCEPTION 'PAYOS_REFERENCE_CONFLICT'; END IF;
  UPDATE public.payos_webhook_inbox SET status=old.status::text,processed_at=clock_timestamp(),last_error=old.rejection_reason,
   lease_token=NULL,lease_until=NULL WHERE id=ev.id;RETURN old.id;
 END IF;
 IF (ev.payload->>'OrderCode')::bigint IS DISTINCT FROM req.order_code
  OR (ev.payload->>'Amount')::numeric IS DISTINCT FROM req.expected_amount
  OR ev.payload->>'Currency' IS DISTINCT FROM req.expected_currency
  OR ev.payload->>'Currency'<>'VND'
  OR ev.payload->>'PaymentLinkId' IS DISTINCT FROM req.payment_link_id THEN reason:='PAYOS_SNAPSHOT_MISMATCH';
 ELSIF EXISTS(SELECT 1 FROM public.payos_payment_requests WHERE quotation_id=quote AND status='Paid') THEN
  reason:='PAYOS_QUOTATION_ALREADY_PAID';
 END IF;
 INSERT INTO public.payment_transactions(payment_request_id,webhook_event_id,provider_transaction_id,received_order_code,received_amount,received_currency,raw_payload)
 VALUES(req.id,ev.event_key,ev.payload->>'Reference',(ev.payload->>'OrderCode')::bigint,(ev.payload->>'Amount')::numeric,ev.payload->>'Currency',ev.payload) RETURNING id INTO tid;
 UPDATE public.payment_transactions SET status='Verified',signature_verified=true,signature_verified_at=ev.verified_at WHERE id=tid;
 IF reason IS NOT NULL THEN
  UPDATE public.payment_transactions SET status='Rejected',rejection_reason=reason,processed_at=clock_timestamp() WHERE id=tid;
 ELSE
  UPDATE public.payment_transactions SET status='Applied',processed_at=clock_timestamp() WHERE id=tid;
  -- Audit fix: paid when PayOS's signed webhook reached us (verified_at), not when this worker got to it; a late tick must not
  -- push a payment past its deadline (top-up/upgrade NEEDS_RECONCILE) or move a service period (BE#241).
  UPDATE public.payos_payment_requests SET status='Paid',paid_transaction_id=tid,paid_at=ev.verified_at WHERE id=req.id;
  INSERT INTO public.payment_provisioning_records(id,payment_transaction_id,quotation_id,quotation_item_id,organization_id,provisioning_key,status,attempts,created_at,updated_at,next_attempt_at)
  SELECT gen_random_uuid(),tid,quote,item.id,req.organization_id,'service:'||item.id::text||':'||tid::text,'Pending',0,clock_timestamp(),clock_timestamp(),clock_timestamp()
   FROM public.quotation_building_items item JOIN public.quotations q ON q.id=item.quotation_id
   WHERE q.id=quote AND q.billing_purpose='BuildingService';
  INSERT INTO public.payment_provisioning_records(id,payment_transaction_id,quotation_id,quotation_item_id,organization_id,provisioning_key,status,attempts,created_at,updated_at,next_attempt_at)
  SELECT gen_random_uuid(),tid,quote,t.id,req.organization_id,'topup:'||t.id::text||':'||tid::text,'Pending',0,clock_timestamp(),clock_timestamp(),clock_timestamp()
   FROM public.quotation_topup_items t JOIN public.quotations q ON q.id=t.quotation_id
   WHERE q.id=quote AND q.billing_purpose='AIQuotaTopUp';
  UPDATE public.billing_checkout_operations SET status='Completed',lease_token=NULL,lease_until=NULL,last_error=NULL,updated_at=clock_timestamp() WHERE id=op.id;
 END IF;
 UPDATE public.payos_webhook_inbox SET status=CASE WHEN reason IS NULL THEN 'Applied' ELSE 'Rejected' END,
  last_error=reason,processed_at=clock_timestamp(),lease_token=NULL,lease_until=NULL WHERE id=ev.id;
 INSERT INTO public.audit_logs(id,organization_id,actor_type,action,target_entity,target_id,correlation_id,new_values,created_at)
 VALUES(gen_random_uuid(),req.organization_id,'System','Payment','payment_transactions',tid,op.id,
  jsonb_build_object('operation',CASE WHEN reason IS NULL THEN 'PaymentApplied' ELSE 'PaymentRejected' END,'reason',reason),clock_timestamp());
 RETURN tid;
END $function$;

DO $grants$ DECLARE s record;BEGIN
 SELECT * INTO s FROM payos_paid_at_permissions;
 IF NOT s.had_create THEN REVOKE CREATE ON SCHEMA public FROM fet3d_payos_ledger_owner;END IF;
 IF s.changed THEN IF s.original_set IS NULL THEN EXECUTE format('REVOKE fet3d_payos_ledger_owner FROM %I',current_user);
 ELSE EXECUTE format('GRANT fet3d_payos_ledger_owner TO %I WITH SET %s,INHERIT %s',current_user,CASE WHEN s.original_set THEN 'TRUE' ELSE 'FALSE' END,CASE WHEN s.original_inherit THEN 'TRUE' ELSE 'FALSE' END);END IF;END IF;
END $grants$;
