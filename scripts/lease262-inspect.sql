-- Read only. Run after migration 20261227100000 with an account that can see
-- the job and its history. Do not expose lease tokens, payloads or object keys.
WITH target(job_id) AS (VALUES ('454d8a0c-a9d9-42dd-b37e-a2aa542755c6'::uuid))
SELECT t.job_id, j.kind, j.input_snapshot->>'buildTarget' AS build_target,
       j.status, j.error_message, j.consecutive_expirations, j.finished_at,
       a.id AS current_attempt, a.attempt_number, a.status AS attempt_status,
       a.lease_until, a.status='Running' AND a.lease_until<=statement_timestamp() AS overdue,
       history.expired_total, events.requeues, events.pending, events.last_requeue,
       audit.exhaustion_records,
       CASE WHEN j.id IS NULL THEN 'NOT_VISIBLE'
            WHEN j.status='Failed' AND j.error_message='WORKER_LEASE_EXHAUSTED'
                 AND a.status='Expired' AND audit.exhaustion_records=1 THEN 'STOPPED'
            WHEN j.status='Queued' THEN 'CHECK_NEXT_CLAIM'
            WHEN j.status='Running' THEN 'CHECK_LEASE_AND_RECOVERY'
            ELSE 'REVIEW_HISTORY' END AS observation
FROM target t
LEFT JOIN public.processing_jobs j ON j.id=t.job_id
LEFT JOIN public.processing_job_attempts a ON a.processing_job_id=j.id AND a.id=j.current_attempt_id
CROSS JOIN LATERAL (
    SELECT count(*) AS expired_total FROM public.processing_job_attempts
    WHERE processing_job_id=j.id AND status='Expired'
) history
CROSS JOIN LATERAL (
    SELECT count(*) FILTER (WHERE event_type='ProcessingJobRequeue') AS requeues,
           count(*) FILTER (WHERE status IN ('Pending','Leased')) AS pending,
           max(available_at) FILTER (WHERE event_type='ProcessingJobRequeue') AS last_requeue
    FROM public.integration_outbox_events WHERE aggregate_type='ProcessingJob' AND aggregate_id=j.id
) events
CROSS JOIN LATERAL (
    SELECT count(*) AS exhaustion_records FROM public.audit_logs
    WHERE target_entity='ProcessingJob' AND target_id=j.id
      AND new_values->>'attemptId'=a.id::text AND new_values->>'errorCode'='WORKER_LEASE_EXHAUSTED'
) audit;
