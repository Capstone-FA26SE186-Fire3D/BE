-- DATA CUTOVER ONLY. Do not run with the expand migration before PR.
-- Stop/drain all old API and OTP workers, then run this transaction before starting Redis OTP binaries.
-- Only legacy (DB-hash) OTPs are invalidated. Verified registration proofs and rate windows survive.
BEGIN;
SET LOCAL lock_timeout='10s';
SET LOCAL statement_timeout='60s';
UPDATE public.registration_otp_email_jobs j SET status='Dead',lease_token=NULL,lease_until=NULL
 WHERE j.status IN('Pending','Leased') AND EXISTS(
   SELECT 1 FROM public.registration_email_challenges c WHERE c.id=j.challenge_id AND c.otp_hash IS NOT NULL);
UPDATE public.first_login_email_jobs j SET status='Dead',lease_token=NULL,lease_until=NULL
 WHERE j.status IN('Pending','Leased') AND EXISTS(
   SELECT 1 FROM public.first_login_verifications v WHERE v.user_id=j.user_id AND (v.otp_hash IS NOT NULL OR v.otp_state_id IS NULL));
UPDATE public.registration_email_challenges
 SET superseded_at=CASE WHEN verified_at IS NULL THEN coalesce(superseded_at,now()) ELSE superseded_at END,
     otp_hash=NULL,failed_attempts=NULL,updated_at=now()
 WHERE otp_hash IS NOT NULL;
UPDATE public.first_login_verifications
 SET otp_hash=NULL,failed_attempts=NULL,challenge_expires_at=least(challenge_expires_at,now()),
     otp_expires_at=least(otp_expires_at,now()),updated_at=now()
 WHERE otp_hash IS NOT NULL OR otp_state_id IS NULL;
COMMIT;
