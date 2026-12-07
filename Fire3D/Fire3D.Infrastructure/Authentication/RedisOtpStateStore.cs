using Fire3D.Application.Authentication;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using StackExchange.Redis;

namespace Fire3D.Infrastructure.Authentication;

/// <summary>OTP verification is atomic and never refreshes TTL. PostgreSQL still owns challenge validity and proof consumption.</summary>
public sealed class RedisOtpStateStore(IOptions<OtpRedisOptions> options, IHostEnvironment environment)
    : IOtpStateStore, IAsyncDisposable
{
    private readonly SemaphoreSlim connectionLock = new(1, 1);
    private ConnectionMultiplexer? connection;
    private string Key(OtpStateId id) => $"fet3d:{environment.EnvironmentName.ToLowerInvariant()}:otp:{{{id.Value.Replace(":proof-replay", "")}}}" +
        (id.Value.EndsWith(":proof-replay", StringComparison.Ordinal) ? ":proof-replay" : "");

    private async Task<IDatabase> DatabaseAsync(CancellationToken ct)
    {
        var o = options.Value;
        if (string.IsNullOrWhiteSpace(o.Host) || o.Port is < 1 or > 65535 || o.Database < 0)
            throw new OtpStoreUnavailableException();
        if (connection is null)
        {
            await connectionLock.WaitAsync(ct);
            try
            {
                if (connection is null)
                {
                    var config = new ConfigurationOptions
                    {
                        Ssl = o.Ssl, User = o.User, Password = o.Password, DefaultDatabase = o.Database,
                        AbortOnConnectFail = false, ConnectRetry = 0, ConnectTimeout = 3000, AsyncTimeout = 3000,
                        BacklogPolicy = BacklogPolicy.FailFast, ClientName = "fet3d-otp"
                    };
                    config.EndPoints.Add(o.Host, o.Port);
                    connection = await ConnectionMultiplexer.ConnectAsync(config);
                }
            }
            finally { connectionLock.Release(); }
        }
        ct.ThrowIfCancellationRequested();
        return connection.GetDatabase();
    }

    private async Task<T> Run<T>(Func<IDatabase, Task<T>> action, CancellationToken ct)
    {
        try { return await action(await DatabaseAsync(ct)).WaitAsync(ct); }
        catch (Exception ex) when (ex is RedisException or TimeoutException or System.Net.Sockets.SocketException)
        {
            // Do not retain the provider exception: it may include endpoint/command details in exception logs.
            throw new OtpStoreUnavailableException();
        }
    }

    public async Task CreateAsync(OtpStateId id, string hash, DateTimeOffset expiresAt, CancellationToken ct)
    {
        const string script = """
            if redis.call('EXISTS', KEYS[1]) == 1 then return 0 end
            local t = redis.call('TIME')
            local now = t[1]*1000 + math.floor(t[2]/1000)
            if tonumber(ARGV[2]) <= now then return 0 end
            redis.call('HSET', KEYS[1], 'hash', ARGV[1], 'attempts', 0, 'expires', ARGV[2])
            redis.call('PEXPIREAT', KEYS[1], ARGV[2])
            return 1
            """;
        var result = await Run(db => db.ScriptEvaluateAsync(script, [Key(id)], [hash, expiresAt.ToUnixTimeMilliseconds()]), ct);
        if ((int)result != 1) throw new OtpStoreUnavailableException();
    }

    private const string CheckScript = """
        local fields = redis.call('HMGET', KEYS[1], 'hash', 'attempts', 'expires')
        if not fields[1] or redis.call('PTTL', KEYS[1]) <= 0 then return {0,0,0} end
        local attempts = tonumber(fields[2])
        local expiry = tonumber(fields[3])
        if attempts >= 5 then return {4,attempts,expiry} end
        if ARGV[1] == '' then return {1,attempts,expiry} end
        if fields[1] == ARGV[1] then return {2,attempts,expiry} end
        attempts = redis.call('HINCRBY', KEYS[1], 'attempts', 1)
        if attempts >= 5 then return {4,attempts,expiry} end
        return {3,attempts,expiry}
        """;

    public Task<OtpCheck> InspectAsync(OtpStateId id, CancellationToken ct) => CheckAsync(id, "", ct);
    public Task<OtpCheck> VerifyAsync(OtpStateId id, string hash, CancellationToken ct) => CheckAsync(id, hash, ct);
    private async Task<OtpCheck> CheckAsync(OtpStateId id, string hash, CancellationToken ct)
    {
        var result = (RedisResult[])(await Run(db => db.ScriptEvaluateAsync(CheckScript, [Key(id)], [hash]), ct))!;
        var status = (OtpCheckStatus)(int)result[0];
        return new(status, (int)result[1], status == OtpCheckStatus.Missing ? null : DateTimeOffset.FromUnixTimeMilliseconds((long)result[2]));
    }

    public async Task CopyForReplayAsync(OtpStateId id, CancellationToken ct)
    {
        const string script = """
            if redis.call('PTTL',KEYS[1]) <= 0 then return 0 end
            local fields = redis.call('HMGET',KEYS[1],'hash','attempts','expires')
            redis.call('HSET',KEYS[2],'hash',fields[1],'attempts',fields[2],'expires',fields[3])
            redis.call('PEXPIREAT',KEYS[2],fields[3])
            return 1
            """;
        var result = await Run(db => db.ScriptEvaluateAsync(script, [Key(id), Key(id.Replay())]), ct);
        if ((int)result != 1) throw new OtpStoreUnavailableException();
    }

    public async Task DeleteAsync(OtpStateId id, CancellationToken ct) =>
        _ = await Run(db => db.KeyDeleteAsync(Key(id)), ct);
    public async Task PingAsync(CancellationToken ct) => _ = await Run(db => db.PingAsync(), ct);
    public async ValueTask DisposeAsync()
    {
        if (connection is not null) await connection.DisposeAsync();
        connectionLock.Dispose();
    }
}
