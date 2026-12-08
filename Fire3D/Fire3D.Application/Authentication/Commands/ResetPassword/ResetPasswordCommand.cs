using System.Text.RegularExpressions;
using MediatR;

namespace Fire3D.Application.Authentication.Commands.ResetPassword;

/// <summary>The six-digit code from the reset email, for the email it was sent to, and the new password.</summary>
public sealed record ResetPasswordCommand(string Email, string Code, string NewPassword) : IRequest<AuthResult<bool>>;

public sealed partial class ResetPasswordCommandHandler(ILocalPasswordReset resets)
    : IRequestHandler<ResetPasswordCommand, AuthResult<bool>>
{
    [GeneratedRegex("^[0-9]{6}$")] private static partial Regex SixDigits();

    public async Task<AuthResult<bool>> Handle(ResetPasswordCommand request, CancellationToken ct)
    {
        var email = PasswordResetValidation.NormalizeEmail(request.Email);
        if (email is null) return AuthResult<bool>.Fail("INVALID_EMAIL", "Use a valid email address (maximum 254 characters).", 400);
        if (request.Code is null || !SixDigits().IsMatch(request.Code))
            return AuthResult<bool>.Fail("INVALID_RESET_CODE", "Enter the six-digit code from the email.", 400);
        if (!PasswordResetValidation.ValidPassword(request.NewPassword))
            return AuthResult<bool>.Fail("INVALID_PASSWORD", "Use a password of 6-128 characters.", 400);
        return await resets.ResetAsync(email, request.Code, request.NewPassword, ct) switch
        {
            PasswordResetOutcome.Reset => AuthResult<bool>.Ok(true),
            // The same answer whether the address has no account or simply no current code: nothing is learned about the account.
            PasswordResetOutcome.Expired => AuthResult<bool>.Fail("RESET_CODE_EXPIRED", "The code expired or was replaced by a newer one. Request a new code.", 400),
            PasswordResetOutcome.Locked => AuthResult<bool>.Fail("RESET_CODE_LOCKED", "Too many wrong codes. Request a new code.", 400),
            _ => AuthResult<bool>.Fail("INVALID_RESET_CODE", "The code is wrong. Check the email and try again.", 400)
        };
    }
}
