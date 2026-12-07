using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Fire3D.Application.Authentication;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Fire3D.AuthTests;

public sealed partial class AuthIntegrationTests
{
    private OtpTestStore OtpStates => factory!.Services.GetRequiredService<OtpTestStore>();

    [PostgresFact]
    public async Task Redis_otp_parallel_requests_enqueue_once_and_parallel_correct_verifications_replay_the_same_proof()
    {
        var requests = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => InOtpScope((otp, _) =>
            otp.RequestOtpAsync("parallel-otp@example.test", "192.0.2.42", default))));
        Assert.All(requests, x => Assert.True(x.IsSuccess));
        Assert.Equal(1L, await ScalarAsync("SELECT count(*) FROM registration_otp_email_jobs WHERE email='parallel-otp@example.test'"));
        var job = (await InOtpScope((_, queue) => queue.ClaimAsync(default)))!;
        var proofs = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => InOtpScope((otp, _) => otp.VerifyOtpAsync(job.Email, job.Otp, default))));
        Assert.All(proofs, x => Assert.True(x.IsSuccess));
        Assert.Single(proofs.Select(x => x.Value!.RegistrationToken).Distinct());
    }

    [PostgresFact]
    public async Task Redis_otp_OpenAPI_exposes_store_unavailable_for_the_existing_OTP_routes()
    {
        var openapi = await client.GetFromJsonAsync<JsonElement>("/openapi/v1.json");
        foreach (var route in new[] { "login", "resend-verification", "registration/request-otp", "registration/verify-otp", "first-login/verify", "first-login/resend" })
        {
            var operation = openapi.GetProperty("paths").GetProperty("/api/auth/" + route).GetProperty("post");
            Assert.True(operation.GetProperty("responses").TryGetProperty("503", out _), route);
            Assert.Contains("OTP_STORE_UNAVAILABLE", operation.GetProperty("description").GetString());
        }
    }

    [PostgresFact]
    public async Task Redis_otp_verification_outage_is_503_without_losing_the_code_and_readiness_is_unhealthy()
    {
        var job = await RequestAndClaimOtpAsync("verify-outage@example.test");
        OtpStates.FailVerify = true;
        var response = await client.PostAsJsonAsync("/api/auth/registration/verify-otp", new { email = job.Email, otp = job.Otp });
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal("OTP_STORE_UNAVAILABLE", (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());
        Assert.Equal(true, await ScalarAsync("SELECT verified_at IS NULL FROM registration_email_challenges WHERE email='verify-outage@example.test'"));
        OtpStates.FailInspect = true;
        var ready = await client.GetAsync("/health/ready");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, ready.StatusCode);
        Assert.Equal("OTP_STORE_UNAVAILABLE", (await ready.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("checks").GetProperty("otpRedis").GetProperty("code").GetString());
        OtpStates.FailVerify = OtpStates.FailInspect = false;
        Assert.True((await InOtpScope((otp, _) => otp.VerifyOtpAsync(job.Email, job.Otp, default))).IsSuccess);
    }

    [PostgresFact]
    public async Task Redis_otp_cutover_invalidates_unverified_codes_but_preserves_verified_registration_proof_and_rate_windows()
    {
        var verified = await RequestAndClaimOtpAsync("preserve-proof@example.test");
        var proof = await InOtpScope((otp, _) => otp.VerifyOtpAsync(verified.Email, verified.Otp, default));
        Assert.True(proof.IsSuccess);
        await RequestAndClaimOtpAsync("invalidate-code@example.test");
        var (user, email) = await CreateExpertAsync();
        await ChallengeAsync(email, password);
        // Recreate legacy hash/counter values and the pre-migration first-login schema in this disposable DB.
        await ExecuteAsync("""
            UPDATE registration_email_challenges SET otp_hash=repeat('a',64),failed_attempts=0;
            UPDATE first_login_verifications SET otp_hash=repeat('a',64),failed_attempts=0;
            ALTER TABLE first_login_verifications DROP COLUMN otp_state_id;
            """);
        var migration = new Fire3D.Infrastructure.Migrations.RedisOtpVerification();
        foreach (var op in migration.UpOperations.OfType<Microsoft.EntityFrameworkCore.Migrations.Operations.SqlOperation>())
            await ExecuteAsync(op.Sql);
        // Expand must not break the still-running old binary before PR/deploy.
        Assert.Equal(true, await ScalarAsync("SELECT otp_hash=repeat('a',64) AND failed_attempts=0 AND superseded_at IS NULL FROM registration_email_challenges WHERE email='invalidate-code@example.test'"));
        Assert.Equal(true, await ScalarAsync($"SELECT otp_hash=repeat('a',64) AND failed_attempts=0 AND otp_state_id IS NULL AND otp_expires_at>now() FROM first_login_verifications WHERE user_id='{user}'"));
        // The legacy binary may still increment attempts and issue another code using DEFAULT 0.
        Assert.Equal(1L, Convert.ToInt64(await ScalarAsync("UPDATE registration_email_challenges SET failed_attempts=failed_attempts+1 WHERE email='invalidate-code@example.test' RETURNING failed_attempts")));
        await ExecuteAsync(await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "redis-otp-cutover.sql")));
        Assert.Equal(true, await ScalarAsync("SELECT superseded_at IS NOT NULL FROM registration_email_challenges WHERE email='invalidate-code@example.test'"));
        Assert.Equal(true, await ScalarAsync("SELECT bool_and(otp_hash IS NULL AND failed_attempts IS NULL) FROM registration_email_challenges"));
        Assert.Equal(0L, await ScalarAsync("SELECT count(*) FROM registration_otp_email_jobs WHERE status IN('Pending','Leased')"));
        Assert.Equal(true, await ScalarAsync($"SELECT otp_expires_at<=now() AND challenge_expires_at<=now() AND sends_in_window=1 FROM first_login_verifications WHERE user_id='{user}'"));
        Assert.True((await InOtpScope((otp, _) => otp.ConsumeRegistrationTokenAsync(verified.Email, proof.Value!.RegistrationToken, default))).IsSuccess);
    }

    [PostgresFact]
    public async Task First_login_DB_failure_after_matching_Redis_code_can_retry_and_cleanup_failure_keeps_completed_session()
    {
        var (id, email) = await CreateExpertAsync();
        var token = await ChallengeAsync(email, password);
        var job = (await SentCodeAsync())!;
        await ExecuteAsync($"""
            CREATE FUNCTION test_first_login_commit_failure() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN
              IF NEW.id='{id}' AND NEW.first_login_step='ChangePassword' THEN RAISE EXCEPTION 'test login failure'; END IF; RETURN NEW; END $$;
            CREATE CONSTRAINT TRIGGER test_first_login_commit_failure AFTER UPDATE ON users
              DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION test_first_login_commit_failure();
            """);
        var failed = await PostJson(client, "/api/auth/first-login/verify", new { challengeToken = token, code = job.Code });
        Assert.Equal(HttpStatusCode.InternalServerError, failed.Status);
        Assert.Equal("VerifyEmail", await ScalarAsync($"SELECT first_login_step FROM users WHERE id='{id}'"));
        Assert.Equal(0L, await ScalarAsync($"SELECT count(*) FROM auth_refresh_tokens WHERE user_id='{id}'"));
        await ExecuteAsync("DROP TRIGGER test_first_login_commit_failure ON users");
        OtpStates.FailDelete = true;
        var success = await PostJson(client, "/api/auth/first-login/verify", new { challengeToken = token, code = job.Code });
        Assert.Equal(HttpStatusCode.OK, success.Status);
        Assert.Equal("ChangePassword", await ScalarAsync($"SELECT first_login_step FROM users WHERE id='{id}'"));
        Assert.Equal("FIRST_LOGIN_CHALLENGE_INVALID", (await PostJson(client, "/api/auth/first-login/verify", new { challengeToken = token, code = job.Code })).Body.GetProperty("code").GetString());
    }

    [PostgresFact]
    public async Task First_login_worker_does_not_send_when_Redis_key_is_missing()
    {
        var (_, email) = await CreateExpertAsync();
        await ChallengeAsync(email, password);
        await OtpStates.DeleteAsync(OtpStates.LastCreated, default);
        Assert.Null(await SentCodeAsync());
        Assert.Equal("Dead", await ScalarAsync("SELECT status FROM first_login_email_jobs"));
    }

    [PostgresFact]
    public async Task Redis_otp_new_rows_have_no_verification_hash_or_attempt_counter_in_Postgres()
    {
        var job = await RequestAndClaimOtpAsync("redis-only@example.test");
        Assert.Equal(true, await ScalarAsync("SELECT otp_hash IS NULL AND failed_attempts IS NULL FROM registration_email_challenges WHERE email='redis-only@example.test'"));
        Assert.Equal(OtpCheckStatus.Available, (await OtpStates.InspectAsync(OtpStates.LastCreated, default)).Status);
        var proof = await InOtpScope((otp, _) => otp.VerifyOtpAsync(job.Email, job.Otp, default));
        Assert.True(proof.IsSuccess);
        Assert.Equal(OtpCheckStatus.Missing, (await OtpStates.InspectAsync(OtpStates.LastCreated, default)).Status);
        var replay = await InOtpScope((otp, _) => otp.VerifyOtpAsync(job.Email, job.Otp, default));
        Assert.Equal(proof.Value!.RegistrationToken, replay.Value!.RegistrationToken);
    }

    [PostgresFact]
    public async Task Redis_otp_create_failure_returns_503_and_rolls_back_metadata_and_email_job()
    {
        OtpStates.FailCreate = true;
        var response = await client.PostAsJsonAsync("/api/auth/registration/request-otp", new { email = "redis-down@example.test" });
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal("OTP_STORE_UNAVAILABLE", (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());
        Assert.Equal(0L, await ScalarAsync("SELECT count(*) FROM registration_email_challenges WHERE email='redis-down@example.test'"));
        Assert.Equal(0L, await ScalarAsync("SELECT count(*) FROM registration_otp_email_jobs WHERE email='redis-down@example.test'"));
    }

    [PostgresFact]
    public async Task Redis_otp_missing_key_prevents_delivery_and_does_not_rebuild_from_ciphertext()
    {
        Assert.True((await InOtpScope((otp, _) => otp.RequestOtpAsync("lost@example.test", null, default))).IsSuccess);
        await OtpStates.DeleteAsync(OtpStates.LastCreated, default);
        Assert.Null(await InOtpScope((_, queue) => queue.ClaimAsync(default)));
        Assert.Equal("Dead", await ScalarAsync("SELECT status FROM registration_otp_email_jobs WHERE email='lost@example.test'"));
        Assert.Equal("INVALID_OTP", (await InOtpScope((otp, _) => otp.VerifyOtpAsync("lost@example.test", "123456", default))).Error?.Code);
        Assert.Equal(OtpCheckStatus.Missing, (await OtpStates.InspectAsync(OtpStates.LastCreated, default)).Status);
    }

    [PostgresFact]
    public async Task Redis_otp_DB_failure_after_key_creation_leaves_only_an_unusable_expiring_key()
    {
        // A deferred trigger fails during COMMIT, after CreateAsync has succeeded.
        await ExecuteAsync("""
            CREATE FUNCTION test_otp_commit_failure() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN
              IF NEW.email='commit-fail@example.test' THEN RAISE EXCEPTION 'test commit failure'; END IF; RETURN NEW; END $$;
            CREATE CONSTRAINT TRIGGER test_otp_commit_failure AFTER INSERT ON registration_email_challenges
              DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION test_otp_commit_failure();
            """);
        await Assert.ThrowsAsync<Npgsql.PostgresException>(() => InOtpScope((otp, _) => otp.RequestOtpAsync("commit-fail@example.test", null, default)));
        Assert.Equal(0L, await ScalarAsync("SELECT count(*) FROM registration_email_challenges WHERE email='commit-fail@example.test'"));
        Assert.Equal(0L, await ScalarAsync("SELECT count(*) FROM registration_otp_email_jobs WHERE email='commit-fail@example.test'"));
        var orphan = await OtpStates.InspectAsync(OtpStates.LastCreated, default);
        Assert.Equal(OtpCheckStatus.Available, orphan.Status);
        Assert.NotNull(orphan.ExpiresAt);
        Assert.Equal("INVALID_OTP", (await InOtpScope((otp, _) => otp.VerifyOtpAsync("commit-fail@example.test", "123456", default))).Error?.Code);
    }

    [PostgresFact]
    public async Task Redis_otp_verify_DB_failure_can_retry_and_cleanup_failure_does_not_undo_proof()
    {
        var job = await RequestAndClaimOtpAsync("verify-fail@example.test");
        await ExecuteAsync("""
            CREATE FUNCTION test_otp_update_failure() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN RAISE EXCEPTION 'test verify failure'; END $$;
            CREATE TRIGGER test_otp_update_failure BEFORE UPDATE ON registration_email_challenges FOR EACH ROW EXECUTE FUNCTION test_otp_update_failure();
            """);
        await Assert.ThrowsAsync<Npgsql.PostgresException>(() => InOtpScope((otp, _) => otp.VerifyOtpAsync(job.Email, job.Otp, default)));
        Assert.Equal(true, await ScalarAsync("SELECT verified_at IS NULL FROM registration_email_challenges WHERE email='verify-fail@example.test'"));
        Assert.Equal(OtpCheckStatus.Available, (await OtpStates.InspectAsync(OtpStates.LastCreated, default)).Status);
        await ExecuteAsync("DROP TRIGGER test_otp_update_failure ON registration_email_challenges");
        OtpStates.FailDelete = true;
        Assert.True((await InOtpScope((otp, _) => otp.VerifyOtpAsync(job.Email, job.Otp, default))).IsSuccess);
        Assert.Equal(true, await ScalarAsync("SELECT verified_at IS NOT NULL FROM registration_email_challenges WHERE email='verify-fail@example.test'"));
        Assert.Null(await InOtpScope((_, queue) => queue.ClaimAsync(default)));
    }

    [PostgresFact]
    public async Task First_login_Redis_failure_rolls_back_and_missing_code_can_be_resent_without_resetting_limits()
    {
        var (_, email) = await CreateExpertAsync();
        OtpStates.FailCreate = true;
        var failed = await PostJson(client, "/api/auth/login", new { email, password });
        Assert.Equal((HttpStatusCode.ServiceUnavailable, "OTP_STORE_UNAVAILABLE"), (failed.Status, failed.Body.GetProperty("code").GetString()));
        Assert.Equal(0L, await ScalarAsync("SELECT count(*) FROM first_login_verifications"));
        OtpStates.FailCreate = false;
        var token = await ChallengeAsync(email, password);
        var job = await SentCodeAsync();
        Assert.NotNull(job);
        Assert.Equal(true, await ScalarAsync("SELECT otp_hash IS NULL AND failed_attempts IS NULL FROM first_login_verifications"));
        await OtpStates.DeleteAsync(OtpStates.LastCreated, default);
        var expired = await PostJson(client, "/api/auth/first-login/verify", new { challengeToken = token, code = job.Code });
        Assert.Equal("FIRST_LOGIN_CODE_EXPIRED", expired.Body.GetProperty("code").GetString());
        var resend = await PostJson(client, "/api/auth/first-login/resend", new { challengeToken = token });
        Assert.Equal(HttpStatusCode.TooManyRequests, resend.Status);
        await ExecuteAsync("UPDATE first_login_verifications SET last_sent_at=now()-interval '61 seconds'");
        resend = await PostJson(client, "/api/auth/first-login/resend", new { challengeToken = token });
        Assert.Equal(HttpStatusCode.Accepted, resend.Status);
        Assert.NotNull(await SentCodeAsync());
    }
}
