using Fire3D.Infrastructure.Ifc;
using Fire3D.Infrastructure.Scenarios;
using Xunit;

namespace Fire3D.AuthTests;

public sealed partial class AuthIntegrationTests
{
    [PostgresFact]
    public async Task Lease_inspection_identifies_an_old_Android_queue_stopped_on_next_claim()
    {
        var f = await SeedReadyPackage();
        await using var authoring = BuildingContext(testConnection);
        var build = await new ScenarioWriteStore(authoring).BuildAsync(f.Owner, f.Version,
            new("ReleasePackage", "Android"), "prior-android-expiry", default);
        Assert.True(build.IsSuccess, build.Error?.Code);
        var job = build.Value;
        var query = File.ReadAllText(Path.Combine(FindRepoRoot(), "scripts", "lease262-inspect.sql"))
            .Replace("454d8a0c-a9d9-42dd-b37e-a2aa542755c6", job.ToString()).Trim().TrimEnd(';');
        Task<object?> Inspect() => ScalarAsync($"SELECT observation FROM ({query}) AS observation_row");
        await WithProcessingRuntime(async (api, worker) =>
        {
            await using var db = BuildingContext(api);
            var config = WorkerConfig(worker);
            var store = new ProcessingRuntimeStore(db, config);
            var request = WorkerInput(new { toolchainVersion = "unity-test", buildTarget = "Android", leaseSeconds = 300 });
            var lease = (await store.LeasePackageAsync(request, default)).Value!.Value;
            Assert.Equal(job, lease.GetProperty("jobId").GetGuid());
            await ExecuteAsync($"UPDATE processing_job_attempts SET lease_until=now()-interval '1 second' WHERE id='{lease.GetProperty("attemptId").GetGuid()}'");
            Assert.Equal("CHECK_LEASE_AND_RECOVERY", await Inspect());
            await store.ExecuteAsync("Recover", null, null, null, default);
            Assert.Equal("CHECK_NEXT_CLAIM", await Inspect());
            config["ProcessingWorker:MaxConsecutiveLeaseExpirations"] = "1";
            for (var i = 0; i < 2; i++)
            {
                var result = await store.LeasePackageAsync(request, default);
                Assert.True(result.IsSuccess, result.Error?.Code);
                Assert.Null(result.Value);
                Assert.Equal("STOPPED", await Inspect());
            }
            Assert.Equal(1L, await ScalarAsync($"SELECT count(*) FROM processing_job_attempts WHERE processing_job_id='{job}'"));
            Assert.Equal(2L, await ScalarAsync($"SELECT count(*) FROM integration_outbox_events WHERE aggregate_id='{job}'"));
        });
    }
}
