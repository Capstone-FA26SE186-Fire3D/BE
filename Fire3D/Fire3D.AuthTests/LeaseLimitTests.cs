using Fire3D.Infrastructure.Ifc;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Fire3D.AuthTests;

public sealed partial class AuthIntegrationTests
{
    [PostgresFact]
    public async Task Lease_limit_recovers_twice_then_stops_and_manual_retry_starts_a_new_budget()
    {
        var revision = await SeedVerifiedIfcRevision();
        await WithProcessingRuntime(async (api, worker) =>
        {
            await using var db = BuildingContext(api);
            var store = new ProcessingRuntimeStore(db, WorkerConfig(worker));
            var job = (await store.RequestAsync(adminId, revision, "bounded", default)).Value;
            async Task Expire()
            {
                var lease = (await store.LeaseGeometryAsync(WorkerInput(GeometryLease), default)).Value!.Value;
                Assert.Equal(job, lease.GetProperty("jobId").GetGuid());
                await ExecuteAsync($"UPDATE processing_job_attempts SET lease_until=now()-interval '1 second' WHERE id='{lease.GetProperty("attemptId").GetGuid()}'");
                await store.ExecuteAsync("Recover", null, null, null, default);
                Assert.Equal("EMPTY", (await store.ExecuteAsync("Recover", null, null, null, default)).GetProperty("code").GetString());
                Assert.Equal("ATTEMPT_STALE", (await store.ExecuteAsync("Renew", job, WorkerInput(new
                {
                    attemptId = lease.GetProperty("attemptId"), leaseToken = lease.GetProperty("leaseToken")
                }), default)).Error?.Code);
            }
            await Expire();
            await Expire();
            await Expire();
            Assert.Equal("Failed", await ScalarAsync($"SELECT status FROM processing_jobs WHERE id='{job}'"));
            Assert.Equal(3L, await ScalarAsync($"SELECT count(*) FROM processing_job_attempts WHERE processing_job_id='{job}' AND status='Expired'"));
            Assert.Equal(2L, await ScalarAsync($"SELECT count(*) FROM integration_outbox_events WHERE aggregate_id='{job}' AND event_type='ProcessingJobRequeue'"));
            Assert.Null((await store.LeaseGeometryAsync(WorkerInput(GeometryLease), default)).Value);
            var role = new Npgsql.NpgsqlConnectionStringBuilder(api).Username;
            await ExecuteAsync($"GRANT fire3d_api TO {role}");
            Assert.Equal(1L, await ScalarAsync($"SELECT count(*) FROM audit_logs WHERE target_id='{job}' AND new_values->>'errorCode'='WORKER_LEASE_EXHAUSTED'"));
            var reads = new IfcReadStore(db);
            var detail = await reads.GetJobAsync(job, null, default);
            Assert.Equal("WORKER_LEASE_EXHAUSTED", detail!.CurrentAttempt!.Message);
            Assert.Equal("WORKER_LEASE_EXHAUSTED", detail.Job.ErrorCode);
            Assert.Equal("WORKER_LEASE_EXHAUSTED", Assert.Single((await reads.ListJobsAsync(revision, null, 1, 10, default))!.Items).ErrorCode);
            var key = Guid.NewGuid();
            var writes = new IfcWriteStore(db);
            Assert.True((await writes.RetryJobAsync(adminId, job, key, "retry", default)).IsSuccess);
            await Expire();
            Assert.True((await writes.RetryJobAsync(adminId, job, key, "retry", default)).IsSuccess);
            Assert.Equal(1, await ScalarAsync($"SELECT consecutive_expirations FROM processing_jobs WHERE id='{job}'"));
            Assert.Equal("Queued", await ScalarAsync($"SELECT status FROM processing_jobs WHERE id='{job}'"));
        });
    }

    [PostgresFact]
    public async Task Lease_limit_stops_a_previously_queued_job_before_an_extra_claim()
    {
        var revision = await SeedVerifiedIfcRevision();
        await WithProcessingRuntime(async (api, worker) =>
        {
            await using var db = BuildingContext(api);
            var config = WorkerConfig(worker);
            var store = new ProcessingRuntimeStore(db, config);
            var job = (await store.RequestAsync(adminId, revision, "prior-expiry", default)).Value;
            var attempt = (await store.LeaseGeometryAsync(WorkerInput(GeometryLease), default)).Value!.Value.GetProperty("attemptId").GetGuid();
            await ExecuteAsync($"UPDATE processing_job_attempts SET lease_until=now()-interval '1 second' WHERE id='{attempt}'");
            await store.ExecuteAsync("Recover", null, null, null, default);
            Assert.Equal("Queued", await ScalarAsync($"SELECT status FROM processing_jobs WHERE id='{job}'"));
            config["ProcessingWorker:MaxConsecutiveLeaseExpirations"] = "1";
            Assert.Null((await store.LeaseGeometryAsync(WorkerInput(GeometryLease), default)).Value);
            Assert.Null((await store.LeaseGeometryAsync(WorkerInput(GeometryLease), default)).Value);
            Assert.Equal("WORKER_LEASE_EXHAUSTED", await ScalarAsync($"SELECT error_message FROM processing_jobs WHERE id='{job}' AND status='Failed' AND consecutive_expirations=1"));
            Assert.Equal(1L, await ScalarAsync($"SELECT count(*) FROM processing_job_attempts WHERE processing_job_id='{job}'"));
            Assert.Equal(1L, await ScalarAsync($"SELECT count(*) FROM audit_logs WHERE target_id='{job}' AND new_values->>'errorCode'='WORKER_LEASE_EXHAUSTED'"));
        });
    }

    [PostgresFact]
    public async Task Lease_limit_config_applies_inside_pull_and_does_not_discard_other_jobs()
    {
        var revision = await SeedVerifiedIfcRevision();
        await WithProcessingRuntime(async (api, worker) =>
        {
            await using var db = BuildingContext(api);
            var config = WorkerConfig(worker);
            config["ProcessingWorker:MaxConsecutiveLeaseExpirations"] = "1";
            var store = new ProcessingRuntimeStore(db, config);
            var job = (await store.RequestAsync(adminId, revision, "bounded-pull", default)).Value;
            var lease = (await store.LeaseGeometryAsync(WorkerInput(GeometryLease), default)).Value!.Value;
            await ExecuteAsync($"UPDATE processing_job_attempts SET lease_until=now()-interval '1 second' WHERE id='{lease.GetProperty("attemptId").GetGuid()}'");
            Assert.Null((await store.LeaseGeometryAsync(WorkerInput(GeometryLease), default)).Value);
            Assert.Equal("WORKER_LEASE_EXHAUSTED", await ScalarAsync($"SELECT error_message FROM processing_jobs WHERE id='{job}'"));
            var other = (await store.RequestAsync(adminId, await SeedVerifiedIfcRevision(), "other", default)).Value;
            Assert.Equal(other,(await store.LeaseGeometryAsync(WorkerInput(GeometryLease), default)).Value!.Value.GetProperty("jobId").GetGuid());
        });
    }
}