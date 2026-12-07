using Fire3D.Application.Authentication;
using Fire3D.Infrastructure.Authentication;
using Microsoft.Extensions.Options;
using Xunit;

namespace Fire3D.AuthTests;

public sealed class RedisOtpStateTests
{
    [Fact]
    public async Task Missing_configuration_fails_closed_with_a_safe_exception()
    {
        await using var store = new RedisOtpStateStore(Options.Create(new OtpRedisOptions()), RedisStreamIntegrationTests.TestEnvironment("test"));
        await Assert.ThrowsAsync<OtpStoreUnavailableException>(() => store.PingAsync(default));
        await Assert.ThrowsAsync<OtpStoreUnavailableException>(() => store.VerifyAsync(OtpStateId.Registration(Guid.NewGuid()), new string('a',64), default));
    }

    [RedisFact]
    public async Task Wrong_Redis_credentials_are_reported_as_unavailable_without_exposing_connection_details()
    {
        await using var store = new RedisOtpStateStore(Options.Create(new OtpRedisOptions
        {
            Host = "127.0.0.1", Port = int.Parse(Environment.GetEnvironmentVariable("FIRE3D_TEST_REDIS_PORT")!),
            Ssl = false, Password = "deliberately-wrong-test-password"
        }), RedisStreamIntegrationTests.TestEnvironment("test"));
        var error = await Assert.ThrowsAsync<OtpStoreUnavailableException>(() => store.PingAsync(default));
        Assert.Null(error.InnerException);
        Assert.DoesNotContain("password", error.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    private static RedisOtpStateStore Store(string environment) => new(Options.Create(new OtpRedisOptions
    {
        Host = "127.0.0.1", Port = int.Parse(Environment.GetEnvironmentVariable("FIRE3D_TEST_REDIS_PORT")!),
        Ssl = false, Password = "fet3d-disposable-test"
    }), RedisStreamIntegrationTests.TestEnvironment(environment));

    [RedisFact]
    public async Task Atomic_wrong_attempts_are_capped_across_connections_and_never_extend_ttl()
    {
        var env = "otp-test-" + Guid.NewGuid().ToString("N");
        await using var first = Store(env);
        await using var second = Store(env);
        var id = OtpStateId.Registration(Guid.NewGuid());
        await first.CreateAsync(id, new string('a', 64), DateTimeOffset.UtcNow.AddSeconds(30), default);
        var before = await first.InspectAsync(id, default);
        var results = await Task.WhenAll(Enumerable.Range(0, 16).Select(i =>
            (i % 2 == 0 ? first : second).VerifyAsync(id, new string('b', 64), default)));
        Assert.Equal(5, results.Max(x => x.FailedAttempts));
        Assert.Equal(OtpCheckStatus.Locked, (await first.VerifyAsync(id, new string('a', 64), default)).Status);
        var after = await second.InspectAsync(id, default);
        Assert.Equal(before.ExpiresAt, after.ExpiresAt);
        Assert.Equal(5, after.FailedAttempts);
        await first.DeleteAsync(id, default);
    }

    [RedisFact]
    public async Task Verified_registration_replay_receipt_keeps_hash_and_original_deadline_after_active_key_deleted()
    {
        await using var store = Store("otp-test-" + Guid.NewGuid().ToString("N"));
        var id = OtpStateId.Registration(Guid.NewGuid());
        await store.CreateAsync(id, new string('a', 64), DateTimeOffset.UtcNow.AddSeconds(30), default);
        var before = await store.InspectAsync(id, default);
        await store.CopyForReplayAsync(id, default);
        await store.DeleteAsync(id, default);
        Assert.Equal(OtpCheckStatus.Missing, (await store.InspectAsync(id, default)).Status);
        Assert.Equal(OtpCheckStatus.Matched, (await store.VerifyAsync(id.Replay(), new string('a', 64), default)).Status);
        Assert.Equal(before.ExpiresAt, (await store.InspectAsync(id.Replay(), default)).ExpiresAt);
        await store.DeleteAsync(id.Replay(), default);
    }

    [RedisFact]
    public async Task Expired_missing_and_other_environment_keys_cannot_verify_or_be_recreated_by_check()
    {
        await using var store = Store("otp-test-" + Guid.NewGuid().ToString("N"));
        await using var other = Store("otp-test-" + Guid.NewGuid().ToString("N"));
        var id = OtpStateId.FirstLogin(Guid.NewGuid(), Guid.NewGuid());
        await store.CreateAsync(id, new string('a', 64), DateTimeOffset.UtcNow.AddMilliseconds(250), default);
        Assert.Equal(OtpCheckStatus.Missing, (await other.VerifyAsync(id, new string('a', 64), default)).Status);
        await Task.Delay(350);
        Assert.Equal(OtpCheckStatus.Missing, (await store.VerifyAsync(id, new string('a', 64), default)).Status);
        Assert.Equal(OtpCheckStatus.Missing, (await store.InspectAsync(id, default)).Status);
    }
}
