namespace Fire3D.Application.Authentication;

/// <summary>Result of POST /api/auth/reset-password: the code matched and the password changed, or why not.</summary>
public enum PasswordResetOutcome { Reset, Invalid, Expired, Locked }

public interface ILocalPasswordReset
{
    /// <summary>
    /// Issues a new six-digit reset code for an eligible local account and returns it for the email only; null when the account is not
    /// eligible. Redis keeps the code's HMAC, expiry and failed attempts; PostgreSQL keeps only which issuance is current
    /// (local_password_reset_tokens). An earlier unused code stops working.
    /// </summary>
    Task<string?> CreateCodeAsync(string email, CancellationToken ct);
    /// <summary>Checks the current code of the account and, when it matches, sets the new password and revokes every session.</summary>
    Task<PasswordResetOutcome> ResetAsync(string email, string code, string newPassword, CancellationToken ct);
    Task<AuthResult<bool>> ChangeAsync(Guid userId, Guid sessionFamilyId, string currentPassword, string newPassword, CancellationToken ct);
}
