# Worker lease recovery (#262)

Apply ProcessingLeaseExpirationLimit before upgrading all dispatcher and worker API instances.
ProcessingWorker__MaxConsecutiveLeaseExpirations is a positive integer, default 3.
Geometry and package jobs share the policy. Two expired attempts are retried automatically at the default setting.
Expiry number three fails the job with errorCode WORKER_LEASE_EXHAUSTED in the list and detail, also recorded in audit_logs.
The last attempt remains Expired. Delivery retries have a separate budget.
A new successful manual retry resets the count. Replaying its request ID preserves the current count.

For 454d8a0c-a9d9-42dd-b37e-a2aa542755c6 inspect the job, its current attempt and worker logs first.
The migration counts existing consecutive expirations. A running attempt may still complete.
On its next expiry run normal dispatcher recovery or the next worker poll. Queued jobs already at the configured limit fail at their next claim without starting an additional attempt.
Check for Failed, the error code and no further requeues. Repair the worker before manual retry.