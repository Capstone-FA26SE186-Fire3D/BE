using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Fire3D.Application.Authentication;
using Fire3D.Application.Authentication.Commands.ResetPassword;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Fire3D.AuthTests;

// Forgot password sends a six-digit code; Redis keeps its HMAC, expiry and wrong tries (like the registration and first sign-in codes).
public sealed partial class AuthIntegrationTests
{
    private async Task<string> ResetCodeAsync(string email)
    {
        using var scope = factory!.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<ILocalPasswordReset>().CreateCodeAsync(email, default)
            ?? throw new InvalidOperationException("Eligible account did not receive a reset code.");
    }

    private async Task<(HttpStatusCode Status, string? Code)> ResetWithCodeAsync(string email, string code, string password)
    {
        var response = await client.PostAsJsonAsync("/api/auth/reset-password", new ResetPasswordCommand(email, code, password));
        if (response.StatusCode == HttpStatusCode.NoContent) return (response.StatusCode, null);
        return (response.StatusCode, (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());
    }

    [PostgresFact]
    public async Task Reset_code_locks_after_five_wrong_tries_and_only_the_newest_code_works()
    {
        var trainee = await SeedTrainee();
        var email = (string)(await ScalarAsync($"SELECT email FROM users WHERE id='{trainee.Id}'"))!;

        var code = await ResetCodeAsync(email);
        var wrong = code == "000000" ? "111111" : "000000";
        for (var i = 1; i < 5; i++)
            Assert.Equal((HttpStatusCode.BadRequest, "INVALID_RESET_CODE"), await ResetWithCodeAsync(email, wrong, "never-used-1"));
        Assert.Equal((HttpStatusCode.BadRequest, "RESET_CODE_LOCKED"), await ResetWithCodeAsync(email, wrong, "never-used-1"));
        // Locked: even the right code no longer works.
        Assert.Equal((HttpStatusCode.BadRequest, "RESET_CODE_LOCKED"), await ResetWithCodeAsync(email, code, "never-used-1"));

        // A new code starts a new count; the old one is replaced.
        var fresh = await ResetCodeAsync(email);
        Assert.Equal(1L, await ScalarAsync($"SELECT count(*) FROM local_password_reset_tokens WHERE user_id='{trainee.Id}' AND used_at IS NULL"));
        Assert.Equal((HttpStatusCode.NoContent, null), await ResetWithCodeAsync(email, fresh, "otp-reset-pass-1"));
        Assert.Equal((HttpStatusCode.BadRequest, "RESET_CODE_EXPIRED"), await ResetWithCodeAsync(email, fresh, "otp-reset-pass-2"));
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync("/api/auth/login", new LoginRequest(email, "otp-reset-pass-1"))).StatusCode);

        // An address without an account answers like an account without a code.
        Assert.Equal((HttpStatusCode.BadRequest, "RESET_CODE_EXPIRED"),
            await ResetWithCodeAsync($"nobody-{Guid.NewGuid():N}@example.test", "123456", "never-used-1"));
    }

    [PostgresFact]
    public async Task Reset_code_answers_503_when_redis_is_down_and_issues_nothing()
    {
        var trainee = await SeedTrainee();
        var email = (string)(await ScalarAsync($"SELECT email FROM users WHERE id='{trainee.Id}'"))!;
        var store = factory!.Services.GetRequiredService<OtpTestStore>();
        var code = await ResetCodeAsync(email);
        try
        {
            store.FailVerify = true;
            Assert.Equal((HttpStatusCode.ServiceUnavailable, "OTP_STORE_UNAVAILABLE"), await ResetWithCodeAsync(email, code, "never-used-1"));
            store.FailVerify = false;
            store.FailCreate = true;
            // Redis is written before the DB commits: no DB issuance replaces the code already sent.
            await Assert.ThrowsAsync<OtpStoreUnavailableException>(() => ResetCodeAsync(email));
        }
        finally { store.FailVerify = store.FailCreate = false; }
        Assert.Equal(1L, await ScalarAsync($"SELECT count(*) FROM local_password_reset_tokens WHERE user_id='{trainee.Id}'"));
        Assert.Equal((HttpStatusCode.NoContent, null), await ResetWithCodeAsync(email, code, "otp-reset-pass-1"));
    }
}
