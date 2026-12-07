using Fire3D.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Fire3D.Infrastructure.Migrations;

[DbContext(typeof(Fire3DDbContext))]
[Migration("20261207090000_RedisOtpVerification")]
public sealed class RedisOtpVerification : Migration
{
    protected override void Up(MigrationBuilder builder) => builder.Sql("""
        -- Expand only: safe before PR/deployment. Keep old binary defaults and all active codes/jobs intact.
        -- Data cutover is a separate reviewed script, run only after old API/email workers have stopped.
        ALTER TABLE public.registration_email_challenges ALTER COLUMN otp_hash DROP NOT NULL;
        ALTER TABLE public.registration_email_challenges ALTER COLUMN failed_attempts DROP NOT NULL;
        ALTER TABLE public.first_login_verifications ALTER COLUMN otp_hash DROP NOT NULL;
        ALTER TABLE public.first_login_verifications ALTER COLUMN failed_attempts DROP NOT NULL;
        ALTER TABLE public.first_login_verifications ADD COLUMN otp_state_id uuid;
        """);
    protected override void Down(MigrationBuilder builder) =>
        throw new NotSupportedException("OTP cutover requires a reviewed forward migration; never reactivate legacy OTPs.");
}
