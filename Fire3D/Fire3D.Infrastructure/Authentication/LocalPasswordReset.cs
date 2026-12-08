using System.Security.Cryptography;
using System.Text;
using Fire3D.Application.Authentication;
using Fire3D.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Fire3D.Domain.Entities;
using Fire3D.Domain.Enums;

namespace Fire3D.Infrastructure.Authentication;

public sealed class LocalPasswordReset(Fire3DDbContext db, IAuthStore accounts,
    IPasswordService passwords, IOptions<JwtOptions> jwt, IOtpStateStore otpStates) : ILocalPasswordReset
{
    /// <summary>A reset code works for 10 minutes and allows 5 wrong tries (Redis), like the registration and first sign-in codes.</summary>
    public static readonly TimeSpan CodeLifetime = TimeSpan.FromMinutes(10);
    private readonly byte[] key = DeriveKey(jwt.Value);

    public async Task<string?> CreateCodeAsync(string email, CancellationToken ct)
    {
        var user = await accounts.FindUserByEmailAsync(email, ct);
        if (!await IsEligibleAsync(user, ct)) return null;
        await using var tx = await accounts.BeginUserTransactionAsync(user!.Id, ct);
        user = await accounts.FindUserAsync(user.Id, ct);
        if (!await IsEligibleAsync(user, ct)) return null;
        var issuance = Guid.NewGuid();
        var code = RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6", System.Globalization.CultureInfo.InvariantCulture);
        var expiresAt = DateTime.UtcNow.Add(CodeLifetime);
        // Only the newest code works. The row is the issuance; token_hash is a random marker that is never sent (the code lives in Redis).
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE public.local_password_reset_tokens SET used_at=clock_timestamp() WHERE user_id={user!.Id} AND used_at IS NULL
            """, ct);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO public.local_password_reset_tokens(id,user_id,token_hash,expires_at)
            VALUES ({issuance},{user.Id},{Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32))},{expiresAt})
            """, ct);
        // Redis before commit: a Redis failure leaves no DB issuance; a DB failure leaves an unreachable key that simply expires.
        await otpStates.CreateAsync(OtpStateId.PasswordReset(user.Id, issuance), HashCode(issuance, code), new DateTimeOffset(expiresAt, TimeSpan.Zero), ct);
        await tx.CommitAsync(ct);
        return code;
    }

    public async Task<PasswordResetOutcome> ResetAsync(string email, string code, string newPassword, CancellationToken ct)
    {
        var user = await accounts.FindUserByEmailAsync(email, ct);
        // No account and no current code look the same to the caller.
        if (user is null) return PasswordResetOutcome.Expired;
        var issuance = await db.Database.SqlQuery<Guid>($"""
            SELECT id AS "Value" FROM public.local_password_reset_tokens
             WHERE user_id={user.Id} AND used_at IS NULL AND expires_at>clock_timestamp()
             ORDER BY created_at DESC LIMIT 1
            """).SingleOrDefaultAsync(ct);
        if (issuance == Guid.Empty) return PasswordResetOutcome.Expired;
        var state = OtpStateId.PasswordReset(user.Id, issuance);
        // Redis counts the wrong try atomically and never extends the expiry; a correct code is not consumed until the DB commits.
        var check = await otpStates.VerifyAsync(state, HashCode(issuance, code), ct);
        if (check.Status != OtpCheckStatus.Matched)
            return check.Status switch
            {
                OtpCheckStatus.Missing => PasswordResetOutcome.Expired,
                OtpCheckStatus.Locked => PasswordResetOutcome.Locked,
                _ => PasswordResetOutcome.Invalid
            };

        await using var tx = await accounts.BeginUserTransactionAsync(user.Id, ct);
        user = await accounts.FindUserAsync(user.Id, ct);
        if (!await IsEligibleAsync(user, ct)) return PasswordResetOutcome.Expired;
        var changed = await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE public.local_password_reset_tokens SET used_at=clock_timestamp()
             WHERE id={issuance} AND user_id={user!.Id} AND used_at IS NULL AND expires_at>clock_timestamp()
            """, ct);
        if (changed != 1) return PasswordResetOutcome.Expired;
        var passwordHash = passwords.Hash(user, newPassword);
        await db.Users.Where(x => x.Id == user.Id).ExecuteUpdateAsync(s => s
            .SetProperty(x => x.PasswordHash, passwordHash).SetProperty(x => x.UpdatedAt, DateTime.UtcNow), ct);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE public.local_password_reset_tokens SET used_at=clock_timestamp()
             WHERE user_id={user.Id} AND used_at IS NULL
            """, ct);
        await accounts.RevokeAllUserSessionsAsync(user.Id, DateTime.UtcNow, ct);
        await accounts.WriteAuditAsync(user, "Update", user.Id, DateTime.UtcNow, ct);
        await tx.CommitAsync(ct);
        // The DB row is already used, so a leftover key cannot reset twice; it expires by itself if Redis is down now.
        try { await otpStates.DeleteAsync(state, CancellationToken.None); }
        catch (OtpStoreUnavailableException) { }
        return PasswordResetOutcome.Reset;
    }

    private string HashCode(Guid issuance, string code) =>
        Convert.ToHexStringLower(HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(issuance + ":" + code)));

    private static byte[] DeriveKey(JwtOptions options) =>
        SHA256.HashData(Encoding.UTF8.GetBytes("FET3D password reset OTP v1\0").Concat(Convert.FromBase64String(options.SigningKey)).ToArray());

    public async Task<AuthResult<bool>> ChangeAsync(Guid userId, Guid sessionFamilyId, string currentPassword, string newPassword,
        CancellationToken ct)
    {
        await using var tx = await accounts.BeginUserTransactionAsync(userId, ct);
        var user = await accounts.FindUserAsync(userId, ct);
        var now = DateTime.UtcNow;
        if (!await IsEligibleAsync(user, ct) || sessionFamilyId == Guid.Empty
            || !await accounts.FamilyIsActiveAsync(userId, sessionFamilyId, now, ct))
            return AuthResult<bool>.Fail("UNAUTHORIZED", "Account is unavailable.", 401);

        if (!passwords.Verify(user!, currentPassword, out _))
            return AuthResult<bool>.Fail("INVALID_CURRENT_PASSWORD", "Current password is incorrect.", 400);
        if (passwords.Verify(user!, newPassword, out _))
            return AuthResult<bool>.Fail("PASSWORD_UNCHANGED", "New password must differ from the current password.", 400);

        var passwordHash = passwords.Hash(user!, newPassword);
        // BE#235: the first sign-in ends here; the next session is a normal one.
        await db.Users.Where(x => x.Id == userId).ExecuteUpdateAsync(update => update
            .SetProperty(x => x.PasswordHash, passwordHash)
            .SetProperty(x => x.FirstLoginStep, x => x.FirstLoginStep == FirstLoginSteps.ChangePassword ? null : x.FirstLoginStep)
            .SetProperty(x => x.UpdatedAt, now), ct);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE public.local_password_reset_tokens SET used_at=clock_timestamp()
             WHERE user_id={userId} AND used_at IS NULL
            """, ct);
        await accounts.RevokeAllUserSessionsAsync(userId, now, ct);
        await accounts.WriteAuditAsync(user!, "Update", userId, now, ct);
        await tx.CommitAsync(ct);
        return AuthResult<bool>.Ok(true);
    }

    private async Task<bool> IsEligibleAsync(User? user, CancellationToken ct) =>
        user is { IsActive: true, DeletedAt: null } && !string.IsNullOrWhiteSpace(user.PasswordHash)
        && Enum.IsDefined(user.Role)
        && (user.Role == UserRole.OrganizationUser) == user.OrganizationId.HasValue
        && !(user.RegistrationExpiresAt.HasValue && !user.EmailVerifiedAt.HasValue)
        // BE#235: an account that has not proved its email cannot reset its password by email: a mistyped address would hand it to a stranger.
        && user.FirstLoginStep != FirstLoginSteps.VerifyEmail
        && (user.OrganizationId is not Guid organizationId || await accounts.OrganizationIsActiveAsync(organizationId, ct));
}
