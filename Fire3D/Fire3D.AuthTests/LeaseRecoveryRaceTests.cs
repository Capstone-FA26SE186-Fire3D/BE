using System.Text.Json;
using Fire3D.Application.Ifc;
using Fire3D.Infrastructure.Ifc;
using Fire3D.Infrastructure.Scenarios;
using Microsoft.Extensions.Configuration;
using Npgsql;
using Xunit;

namespace Fire3D.AuthTests;

public sealed partial class AuthIntegrationTests
{
    [PostgresFact]
    public Task Lease_race_stops_release_package_and_fences_old_workers() => CheckLeaseRace("ReleasePackage");

    [PostgresFact]
    public Task Lease_race_stops_playtest_package_and_fences_old_workers() => CheckLeaseRace("PlaytestPackage");

    [PostgresFact]
    public Task Lease_race_stops_geometry_and_fences_old_workers() => CheckLeaseRace("Geometry");

    private async Task CheckLeaseRace(string kind)
    {
        var geometry = kind == "Geometry";
        Guid job;
        await using var authoring = BuildingContext(testConnection);
        if (geometry)
        {
            var revision = await SeedVerifiedIfcRevision();
            job = (await new ProcessingRuntimeStore(authoring, new ConfigurationManager())
                .RequestAsync(adminId, revision, "lease-race", default)).Value;
        }
        else
        {
            // Build Android through the authoring gate on a version that already has a Windows package.
            var f = await SeedReadyPackage(kind);
            var build = await new ScenarioWriteStore(authoring).BuildAsync(f.Owner, f.Version,
                new(kind, "Android"), "lease-race", default);
            Assert.True(build.IsSuccess, build.Error?.Code);
            job = build.Value;
        }
        Assert.Equal(kind, await ScalarAsync($"SELECT kind FROM processing_jobs WHERE id='{job}'"));
        await WithProcessingRuntime(async (api, worker) =>
        {
            await ExecuteAsync($"GRANT fire3d_api TO {new NpgsqlConnectionStringBuilder(api).Username}");
            await using var db = BuildingContext(api);
            await using var other = BuildingContext(api);
            var config = WorkerConfig(worker);
            config["ProcessingWorker:MaxConsecutiveLeaseExpirations"] = "2";
            var store = new ProcessingRuntimeStore(db, config);
            var contender = new ProcessingRuntimeStore(other, config);
            async Task<JsonElement> Lease()
            {
                var result = geometry
                    ? await store.LeaseGeometryAsync(WorkerInput(GeometryLease), default)
                    : await store.LeasePackageAsync(WorkerInput(new { toolchainVersion = "unity-test", buildTarget = "Android", leaseSeconds = 300 }), default);
                Assert.True(result.IsSuccess, result.Error?.Code);
                var lease = result.Value!.Value;
                Assert.Equal(job, lease.GetProperty("jobId").GetGuid());
                return lease;
            }
            async Task ExpireOnce(JsonElement lease, int count)
            {
                await ExecuteAsync($"UPDATE processing_job_attempts SET lease_until=now()-interval '1 second' WHERE id='{lease.GetProperty("attemptId").GetGuid()}'");
                var results = await Task.WhenAll(store.ExecuteAsync("Recover", null, null, null, default),
                    contender.ExecuteAsync("Recover", null, null, null, default));
                Assert.Equal(new[] { "EMPTY", "OK" }, results.Select(x => x.GetProperty("code").GetString()).Order());
                Assert.Equal(count, await ScalarAsync($"SELECT consecutive_expirations FROM processing_jobs WHERE id='{job}'"));
                Assert.Equal(1L, await ScalarAsync($"SELECT count(*) FROM integration_outbox_events WHERE aggregate_id='{job}' AND event_type='ProcessingJobRequeue'"));
            }

            var first = await Lease();
            await ExpireOnce(first, 1);
            var second = await Lease();
            await ExpireOnce(second, 2);
            Assert.Equal("WORKER_LEASE_EXHAUSTED", await ScalarAsync($"SELECT error_message FROM processing_jobs WHERE id='{job}' AND status='Failed'"));
            Assert.Equal(1L, await ScalarAsync($"SELECT count(*) FROM audit_logs WHERE target_id='{job}' AND new_values->>'errorCode'='WORKER_LEASE_EXHAUSTED'"));
            var key = Guid.NewGuid();
            var writer = new IfcWriteStore(db);
            Assert.True((await writer.RetryJobAsync(adminId, job, key, "retry", default)).IsSuccess);
            var current = await Lease();
            Assert.True((await writer.RetryJobAsync(adminId, job, key, "retry", default)).IsSuccess);
            foreach (var expired in new[] { first, second })
            {
                var stale = WorkerInput(new { attemptId = expired.GetProperty("attemptId"), leaseToken = expired.GetProperty("leaseToken"), outputHash = IfcHash });
                foreach (var action in new[] { "Renew", "Complete", "Fail" })
                    Assert.Equal("ATTEMPT_STALE", (await store.ExecuteAsync(action, job, stale, default)).Error?.Code);
            }
            Assert.Equal(current.GetProperty("attemptId").GetGuid(), await ScalarAsync(
                $"SELECT current_attempt_id FROM processing_jobs WHERE id='{job}' AND status='Running' AND consecutive_expirations=0 AND error_message IS NULL"));
            Assert.Equal(3L, await ScalarAsync($"SELECT count(*) FROM integration_outbox_events WHERE aggregate_id='{job}'"));
        });
    }

    [PostgresFact]
    public async Task Lease_race_redis_publication_retry_preserves_the_prior_expiry_budget()
    {
        var revision = await SeedVerifiedIfcRevision();
        await WithRedisRuntime(async config =>
        {
            config["ProcessingWorker:MaxConsecutiveLeaseExpirations"] = "2";
            var api = config.GetConnectionString("DefaultConnection")!;
            await ExecuteAsync($"GRANT fire3d_api TO {new NpgsqlConnectionStringBuilder(api).Username}");
            await using var db = BuildingContext(api);
            var store = new ProcessingRuntimeStore(db, config);
            var job = (await store.RequestAsync(adminId, revision, "redis-budget", default)).Value;
            var dispatch = (IProcessingStreamDispatchGate)new ProcessingStreamStore(config);
            var recovery = (IProcessingStreamRecoveryGate)new ProcessingStreamStore(config);
            var stream = WorkerInput(new { streamName = "fet3d:test:processing" });
            async Task LoseWorker()
            {
                var delivery = await dispatch.ExecuteAsync("Claim", stream, default);
                var envelope = delivery.GetProperty("envelope");
                var claim = await store.ExecuteAsync("Claim", job, WorkerInput(new {
                    eventKey = envelope.GetProperty("eventKey"), payloadHash = envelope.GetProperty("payloadHash"),
                    inputHash = IfcHash, toolchainVersion = "geometry-test" }), default);
                Assert.True(claim.IsSuccess, claim.Error?.Code);
                await ExecuteAsync($"UPDATE processing_job_attempts SET lease_until=now()-interval '1 second' WHERE id='{claim.Value.GetProperty("attemptId").GetGuid()}'");
                Assert.Equal("OK", (await recovery.ExecuteAsync("RecoverAttempt", stream, default)).GetProperty("code").GetString());
            }
            await LoseWorker();
            var queued = await dispatch.ExecuteAsync("Claim", stream, default);
            var eventKey = queued.GetProperty("envelope").GetProperty("eventKey").GetString();
            await ExecuteAsync($"UPDATE integration_outbox_events SET attempts=10 WHERE idempotency_key='{eventKey}'");
            await dispatch.ExecuteAsync("Fail", WorkerInput(new { eventKey, leaseToken = queued.GetProperty("leaseToken") }), default);
            Assert.Equal("Failed", await ScalarAsync($"SELECT status::text FROM integration_outbox_events WHERE idempotency_key='{eventKey}'"));
            Assert.True((await new IfcWriteStore(db).RetryJobAsync(adminId, job, Guid.NewGuid(), "retry delivery", default)).IsSuccess);
            Assert.Equal(1, await ScalarAsync($"SELECT consecutive_expirations FROM processing_jobs WHERE id='{job}' AND status='Queued'"));
            await LoseWorker();
            Assert.Equal("WORKER_LEASE_EXHAUSTED", await ScalarAsync($"SELECT error_message FROM processing_jobs WHERE id='{job}' AND status='Failed' AND consecutive_expirations=2"));
            Assert.Equal(2L, await ScalarAsync($"SELECT count(*) FROM integration_outbox_events WHERE aggregate_id='{job}'"));
        });
    }
}
