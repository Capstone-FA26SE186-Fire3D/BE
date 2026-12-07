using Fire3D.Application.Authentication;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Fire3D.API.Extensions;

public sealed class OtpStoreExceptionHandler(IProblemDetailsService problems) : IExceptionHandler
{
    public async ValueTask<bool> TryHandleAsync(HttpContext context, Exception exception, CancellationToken ct)
    {
        if (exception is not OtpStoreUnavailableException) return false;
        context.Response.StatusCode = 503;
        await problems.WriteAsync(new ProblemDetailsContext
        {
            HttpContext = context,
            ProblemDetails = new() { Status = 503, Title = "OTP verification is temporarily unavailable.",
                Extensions = { ["code"] = "OTP_STORE_UNAVAILABLE" } }
        });
        return true;
    }
}

public sealed class OtpRedisReadinessCheck(IOtpStateStore otp) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken ct = default)
    {
        try { await otp.PingAsync(ct); return HealthCheckResult.Healthy("OK"); }
        catch (OtpStoreUnavailableException) { return HealthCheckResult.Unhealthy("OTP_STORE_UNAVAILABLE"); }
    }
}
