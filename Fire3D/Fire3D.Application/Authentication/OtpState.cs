namespace Fire3D.Application.Authentication;

/// <summary>Opaque per-issuance identity; contains neither email nor the OTP.</summary>
public readonly record struct OtpStateId(string Value)
{
    public static OtpStateId Registration(Guid challenge) => new($"registration:{challenge:N}");
    public static OtpStateId FirstLogin(Guid user, Guid issuance) => new($"first-login:{user:N}:{issuance:N}");
    public static OtpStateId PasswordReset(Guid user, Guid issuance) => new($"password-reset:{user:N}:{issuance:N}");
    public OtpStateId Replay() => new(Value + ":proof-replay");
}

public enum OtpCheckStatus { Missing, Available, Matched, Invalid, Locked }
public sealed record OtpCheck(OtpCheckStatus Status, int FailedAttempts = 0, DateTimeOffset? ExpiresAt = null);

public interface IOtpStateStore
{
    Task CreateAsync(OtpStateId id, string hash, DateTimeOffset expiresAt, CancellationToken ct);
    Task<OtpCheck> InspectAsync(OtpStateId id, CancellationToken ct);
    Task<OtpCheck> VerifyAsync(OtpStateId id, string hash, CancellationToken ct);
    Task CopyForReplayAsync(OtpStateId id, CancellationToken ct);
    Task DeleteAsync(OtpStateId id, CancellationToken ct);
    Task PingAsync(CancellationToken ct);
}

public sealed class OtpStoreUnavailableException : Exception
{
    public OtpStoreUnavailableException() : base("The OTP store is temporarily unavailable.") { }
}

public sealed class OtpRedisOptions
{
    public const string SectionName = "OtpRedis";
    public string Host { get; set; } = "";
    public int Port { get; set; } = 6379;
    public bool Ssl { get; set; } = true;
    public string? User { get; set; }
    public string? Password { get; set; }
    public int Database { get; set; }
}
