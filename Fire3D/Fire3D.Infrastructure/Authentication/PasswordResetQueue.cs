using Fire3D.Application.Authentication;
using Fire3D.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
namespace Fire3D.Infrastructure.Authentication;

public sealed class PasswordResetQueue(Fire3DDbContext db) : IPasswordResetQueue
{
    /// <summary>Reset emails one address can trigger per hour (audit fix; the registration OTP uses the same 5).</summary>
    public const int MaxEmailsPerHour = 5;
    public async Task EnqueueAsync(string email, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock(hashtextextended({"fire3d:reset-email:" + email},0))",ct);
        // Same response for known/unknown accounts, with a per-email cooldown (1 minute) and an hourly cap (5, like registration OTP)
        // before looking up users, so nobody can flood a mailbox with reset emails (audit fix).
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO public.password_reset_email_jobs(id,email)
            SELECT {Guid.NewGuid()},{email}
             WHERE NOT EXISTS(SELECT 1 FROM public.password_reset_email_jobs
                WHERE email={email} AND created_at > now()-interval '1 minute')
               AND (SELECT count(*) FROM public.password_reset_email_jobs
                WHERE email={email} AND created_at > now()-interval '1 hour') < {MaxEmailsPerHour}
            """,ct);
        await tx.CommitAsync(ct);
    }
    public async Task<ResetEmailJob?> ClaimAsync(CancellationToken ct)
    {
        await db.Database.OpenConnectionAsync(ct);
        // An exhausted job may have lost its worker before reporting the final failure.
        await db.Database.ExecuteSqlRawAsync("""
            UPDATE public.password_reset_email_jobs SET status='Dead',lease_token=NULL,lease_until=NULL
             WHERE status='Leased' AND lease_until<=now() AND attempts>=5
            """,ct);
        await using var cmd = new NpgsqlCommand("""
            WITH candidate AS (
              SELECT id FROM public.password_reset_email_jobs
               WHERE attempts<5 AND ((status='Pending' AND available_at<=now())
                    OR (status='Leased' AND lease_until<=now()))
               ORDER BY created_at FOR UPDATE SKIP LOCKED LIMIT 1
            )
            UPDATE public.password_reset_email_jobs j
               SET status='Leased',lease_token=@lease,lease_until=now()+interval '2 minutes',attempts=attempts+1
              FROM candidate c WHERE j.id=c.id
            RETURNING j.id,j.email,j.lease_token,j.attempts
            """,(NpgsqlConnection)db.Database.GetDbConnection());
        cmd.Parameters.AddWithValue("lease",Guid.NewGuid());
        await using var r = await cmd.ExecuteReaderAsync(ct);
        return await r.ReadAsync(ct) ? new(r.GetGuid(0),r.GetString(1),r.GetGuid(2),r.GetInt32(3)) : null;
    }
    public async Task CompleteAsync(ResetEmailJob job, CancellationToken ct) =>
        _ = await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE public.password_reset_email_jobs SET status='Sent',lease_token=NULL,lease_until=NULL
             WHERE id={job.Id} AND status='Leased' AND lease_token={job.LeaseToken} AND lease_until>now()
            """,ct);
    public async Task FailAsync(ResetEmailJob job, bool permanent, CancellationToken ct)
    {
        var status = permanent || job.Attempt>=5 ? "Dead" : "Pending";
        var delay = TimeSpan.FromSeconds(Math.Min(900,Math.Pow(2,job.Attempt)*15));
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE public.password_reset_email_jobs
               SET status={status},available_at=now()+{delay},lease_token=NULL,lease_until=NULL
             WHERE id={job.Id} AND status='Leased' AND lease_token={job.LeaseToken} AND lease_until>now()
            """,ct);
    }
}
