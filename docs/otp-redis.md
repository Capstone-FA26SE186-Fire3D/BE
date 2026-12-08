# OTP verification in Redis

Registration, first-login verification and password reset (forgot password) use Redis for the OTP HMAC, absolute expiry and atomic failed-attempt counter.
PostgreSQL owns challenge identity/version, account state, cooldown/rate windows, registration proof and durable encrypted email jobs.
Neither store contains a plaintext OTP. Existing routes and successful response bodies are unchanged.

## Configuration

Configure these values through the deployment secret store or local User Secrets; do not commit credentials:

```text
OtpRedis__Host=<Redis endpoint>
OtpRedis__Port=6379
OtpRedis__Ssl=true
OtpRedis__User=<ACL user, optional>
OtpRedis__Password=<secret>
OtpRedis__Database=0
```

For a disposable loopback server only, use `Ssl=false`. This is an independent configuration section: `Redis:Enabled` still
controls processing/Streams and does not enable or disable OTP. The same Redis server can be used, with a separate OTP namespace.
Each process reuses one multiplexer. There is no database or in-memory fallback in application runtime.

Keys use `fet3d:{environment}:otp:{issuance}` (the issuance is enclosed in a Redis cluster hash tag). Registration uses its
random challenge ID; first-login uses user ID plus a fresh random issuance ID, independent of the integer display/version.
Password reset (`password-reset:{user}:{issuance}`) uses user ID plus the `local_password_reset_tokens.id` of the issuance; its
HMAC key is derived from `Jwt:SigningKey` with its own label. The code is generated when the worker sends the email, so the job
holds no secret; Redis is written before the issuance row commits. Only the newest issuance of a user is checked, so an older
email's code is simply wrong. After a successful reset the key is deleted best-effort; the used DB row already blocks reuse.
No email address or OTP appears in a key. A failed DB transaction cannot cause a later issuance to reuse an orphan Redis key.

The Redis user needs `PING`, `EVAL`, `TIME`, `EXISTS`, `HSET`, `HMGET`, `HINCRBY`, `PTTL`, `PEXPIREAT`, `DEL` on the OTP namespace.
Replay keys use the same cluster hash slot as their active key. Verify ACLs with the actual OTP create/verify smoke test before cutover;
the readiness probe tests connectivity with PING, not every ACL operation.

Redis eviction or loss of OTP keys invalidates affected codes; users request new ones after the existing cooldown.
Provision adequate memory and a persistence/replication policy appropriate for authentication state: restoring an older Redis snapshot
can restore an older failed-attempt counter. Recovery must invalidate affected outstanding challenges before accepting verification again,
rather than silently restoring old verification state. Do not repopulate OTP hashes from email ciphertext.

## Data flow

Editable diagram: [otp-redis.drawio](otp-redis.drawio).

```mermaid
sequenceDiagram
    participant Client
    participant API as ASP.NET Core API
    participant DB as PostgreSQL
    participant Redis as Redis OTP state
    participant Worker as .NET email worker
    participant Mail as Mailgun
    Client->>API: Request / resend OTP
    API->>DB: Lock scope; check identity, cooldown and rate window
    API->>DB: Write challenge metadata + encrypted delivery job (uncommitted)
    API->>Redis: Create new issuance: HMAC + attempts=0 + fixed expiry
    API->>DB: Commit
    API-->>Client: Existing success response
    Worker->>DB: Lease current, unexpired email job
    Worker->>Redis: Check issuance exists and is not locked
    Worker->>Mail: Send decrypted OTP
    Client->>API: Verify OTP
    API->>DB: Lock and recheck current challenge/account
    API->>Redis: Atomic compare + increment wrong attempts (no TTL refresh)
    API->>DB: Commit proof / first-login account + restricted session
    API->>Redis: Delete active OTP key, best effort after commit
    API-->>Client: Registration proof / first-login session
```

In the system architecture diagram, connect **API ↔ Redis: OTP verification state**, **email worker → Redis: current OTP check**,
and keep **API/worker ↔ PostgreSQL: challenge metadata, proof and encrypted delivery jobs**. OTP state uses hashes/Lua, independently
of Redis Streams used for processing. An email already being sent cannot be recalled if a resend/verification races its network call;
the old code is rejected by the current challenge/version gate.

## Atomicity and replay

- OTP stays six digits, 10 minutes, with at most five wrong attempts; Redis Lua caps the counter and refuses correct codes after lockout.
  Reads, failed attempts and retries do not refresh the absolute expiry.
- A challenge is usable only if both its PostgreSQL metadata and its Redis issuance are valid. Redis success followed by DB rollback
  leaves an unreachable key until expiry; it does not authorize registration or first-login.
- Correct verification does not consume the active Redis key before DB commit. A DB failure can retry the same correct code.
  Cleanup failure after commit does not undo the proof or session: committed DB state prevents a second account/session completion.
- Registration has an additional Redis `:proof-replay` receipt, copied before the proof transaction commits, with the **original OTP deadline**.
  After commit the active key is deleted. The completed DB challenge accepts the receipt only to return the same encrypted proof.
  This preserves the existing verify-response-loss recovery without retaining an OTP verification hash in PostgreSQL.
  Failed/uncommitted proof transactions cannot use a replay receipt to authorize anything; the DB still requires the active key.
- Proof is valid for 15 minutes and consumed once in the same transaction as account/organization creation. Proof consumption does not
  depend on Redis; an already issued proof survives Redis outage and the migration cutover. The receipt expires independently at the
  original OTP deadline, matching the previous verify endpoint's OTP expiry restriction.
- First-login Google completion still checks provider identity and DB scope; it does not require an OTP comparison. Completion cleans
  the matching Redis issuance best-effort. Password-change restriction and refresh/session/audit atomicity remain enforced.
- DB send cooldown/rate windows remain authoritative, including when a Redis key is lost. A request during registration cooldown still
  returns 202 without enqueueing another email while Redis is reachable; wait for cooldown before requesting a replacement code.

## Failures and health

`503 OTP_STORE_UNAVAILABLE` is returned as ProblemDetails when an OTP operation cannot reach/use Redis. Provider connection details
and credentials are not included. Missing/expired keys use the existing invalid/expired-code responses; fifth-attempt lockout keeps
the existing flow-specific codes. No new success fields or routes are introduced.

`/health/ready` includes `checks.otpRedis`; failure makes readiness 503. `/health` remains process liveness.
Redis is now a required dependency for password sign-in that needs a new first-login OTP, for registration OTP operations and
for sending/checking password reset codes (the reset worker retries the job while Redis is down);
existing normal login and consumption of an already issued registration proof do not need OTP Redis.

Email jobs are checked at claim time against current DB metadata and Redis availability/lock state. A lost/expired/locked issuance
marks the claimed job Dead; Redis connection failure defers delivery using the existing lease recovery. Ciphertext is not used to
restore verification state. Emails remain an at-least-once side effect.

## Migration and cutover

Schema migration: `20261207090000_RedisOtpVerification` (expand only). Data cutover: [redis-otp-cutover.sql](../database/redis-otp-cutover.sql).

1. Back up DB schema/data. Apply the **schema migration only** with the migration identity before PR if desired. It only makes legacy
   hash/counter columns nullable and adds a nullable first-login issuance ID. It preserves old DEFAULT 0 counters, all hashes,
   challenges/proofs, jobs and expiry/rate windows, so the old API keeps working. New code explicitly inserts NULL hash/counter values.
2. Review/merge the application PR and configure `OtpRedis` TLS/ACL/secrets for every replacement instance. Do not run the data-cutover
   script while the old API is live. The old binary cannot read new Redis-only challenges; mixed-version operation is unsupported.
3. During deployment, stop/drain **all old API and email worker instances**. Run `database/redis-otp-cutover.sql` as one transaction.
   It clears legacy hashes/counters, supersedes unverified legacy registration challenges, expires legacy first-login challenges/codes,
   and cancels their pending/leased email jobs. It preserves verified registration proofs and rate windows and does not cancel Redis-only jobs.
4. Start the new API and workers with `OtpRedis` configured. Check migration history and `/health/ready`.
5. Request fresh codes for both flows; verify, retry/replay and confirm first-login still requires changing the initial password.
   Inspect only test records: new DB OTP hash/counter columns must be NULL, Redis TTL must decrease without refresh and email must arrive.
6. If Redis is unavailable, restore the dependency and have affected users request fresh codes. No automatic DB fallback and no replay
   of a Redis snapshot containing old counters. Down migration is deliberately unsupported; rollback requires a reviewed forward fix
   and coordinated invalidation, not simply restarting an old binary.

The schema expansion can be backed out operationally by continuing to run the old API; leave the nullable columns in place.
After cutover/new Redis-only rows exist, restarting the old API is not a safe rollback. The old columns/tables remain for a later cleanup migration.
The deployment step must explicitly run the data-cutover script; merely merging the PR or applying the schema migration does not switch OTP storage.

## Tests

Use disposable loopback PostgreSQL 17 + pgvector and Redis with test password `fet3d-disposable-test`, as in existing Redis fixtures.
The PostgreSQL cluster needs the baseline `fire3d_api` role before EF migrations (see CI processing-test setup).

```powershell
$env:FIRE3D_TEST_ADMIN_CONNECTION = '<disposable loopback admin connection>'
$env:FIRE3D_TEST_REDIS_PORT = '<disposable loopback Redis port>'
$env:FIRE3D_TEST_DOCS = '<local Docs checkout>'
dotnet test Fire3D/Fire3D.AuthTests --filter 'FullyQualifiedName~RedisOtpStateTests|FullyQualifiedName~Redis_otp|FullyQualifiedName~First_login_Redis|FullyQualifiedName~Registration_otp|FullyQualifiedName~First_sign_in|FullyQualifiedName~Expert_first|FullyQualifiedName~Google_of_the_account'
```

The AuthIntegrationTests fixture wraps the real Redis store when the Redis test port is set, and uses an explicitly test-only memory
double for legacy PG-only runs. RedisFact tests require real Redis and skip if the test port is not set; skipped tests are not evidence
of Redis acceptance. Fault-injection tests simulate DB commit failures and Redis create/verify/cleanup failures without touching production.
