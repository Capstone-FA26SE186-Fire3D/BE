using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Amazon.S3;
using Amazon.S3.Model;
using Fire3D.Application.Ifc;
using Fire3D.Application.Scenarios;
using Fire3D.Infrastructure.Ifc;
using Fire3D.Infrastructure.Scenarios;
using Fire3D.Infrastructure.Storage;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Fire3D.AuthTests;

public sealed class GeometryWorkerSmokeFactAttribute : FactAttribute
{
    public GeometryWorkerSmokeFactAttribute()
    {
        if (!OperatingSystem.IsWindows() || new[]
            {
                "FIRE3D_TEST_ADMIN_CONNECTION", "FIRE3D_MAP_SMOKE_WORKER", "FIRE3D_MAP_SMOKE_PYTHON",
                "FIRE3D_MAP_SMOKE_IFC", "FIRE3D_MAP_SMOKE_S3"
            }.Any(key => string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(key))))
            Skip = "Set the local Geometry Worker smoke settings documented in docs/geometry-worker.md.";
    }
}

public sealed partial class AuthIntegrationTests
{
    [GeometryWorkerSmokeFact]
    public Task Geometry_worker_main_exports_map_through_real_HTTP_and_storage() => GeometrySmoke(false);

    [GeometryWorkerSmokeFact]
    public Task Map_backfill_exports_from_existing_real_geometry() => GeometrySmoke(true);

    private async Task GeometrySmoke(bool backfill)
    {
        string Setting(string suffix) => Environment.GetEnvironmentVariable("FIRE3D_MAP_SMOKE_" + suffix)!;
        var localS3 = new Uri(Setting("S3"));
        Assert.True(localS3.IsLoopback, "The smoke test requires local S3-compatible storage.");
        var bytes = await File.ReadAllBytesAsync(Setting("IFC"));
        var revision = await SeedVerifiedIfcRevision(bytes);
        var sourceKey = (string)(await ScalarAsync($"SELECT storage_url FROM source_documents WHERE revision_id='{revision}'"))!;
        var bucket = "fet3d-map-smoke-" + Guid.NewGuid().ToString("N");
        using var s3 = new AmazonS3Client("local-test", "local-test", new AmazonS3Config
        {
            ServiceURL = localS3.AbsoluteUri, AuthenticationRegion = "us-east-1", ForcePathStyle = true, UseHttp = localS3.Scheme == "http"
        });
        await s3.PutBucketAsync(new PutBucketRequest { BucketName = bucket });
        try
        {
            using var source = new MemoryStream(bytes, writable: false);
            await s3.PutObjectAsync(new PutObjectRequest { BucketName = bucket, Key = sourceKey, InputStream = source });
            var config = new ConfigurationManager();
            config["AWS:BucketName"] = bucket;
            var storage = new SmokeS3Storage(new S3PackageStorage(s3, config));
            var smokeSource = await storage.SignVerifiedGetAsync(sourceKey, bytes.Length, TimeSpan.FromMinutes(2), default);
            Assert.NotNull(smokeSource);
            Assert.Equal(localS3.Scheme, new Uri(smokeSource!.Url).Scheme);
            using var sourceProbe = new HttpClient();
            Assert.Equal(bytes.Length, (await sourceProbe.GetByteArrayAsync(smokeSource.Url)).Length);
            await WithProcessingRuntime(async (api, worker) =>
            {
                await using var db = BuildingContext(api);
                var result = await new ProcessingRuntimeStore(db, WorkerConfig(worker))
                    .RequestAsync(adminId, revision, "geometry-map-smoke", default);
                Assert.True(result.IsSuccess, result.Error?.Code);
                var key = new string('w', 48);
                const string toolchain = "fet3d-geometry-worker-1";
                using var host = GeometryWorkerHost(worker, key, pull: true, storage, map2d: !backfill, toolchain);
                host.UseKestrel(0);
                using var http = host.CreateClient();
                var work = Directory.CreateTempSubdirectory("fet3d-geometry-map-");
                try
                {
                    var keyFile = Path.Combine(work.FullName, "key.txt");
                    var configPath = Path.Combine(work.FullName, "geometry-worker.config.json");
                    await File.WriteAllTextAsync(configPath, JsonSerializer.Serialize(new
                    {
                        baseUrl = http.BaseAddress!.GetLeftPart(UriPartial.Authority), toolchainVersion = toolchain,
                        pythonExe = Setting("PYTHON"), workRoot = Path.Combine(work.FullName, "work"), keyFile,
                        pollSeconds = 5, renewSeconds = 2, timeoutMinutes = 20, keepJobs = 3,
                        httpTimeoutSeconds = 120, selfUpdate = false
                    }));
                    var start = new ProcessStartInfo("powershell.exe")
                    {
                        UseShellExecute = false, CreateNoWindow = true,
                        RedirectStandardOutput = true, RedirectStandardError = true
                    };
                    start.Environment["FET3D_SMOKE_WORKER"] = Setting("WORKER");
                    start.Environment["FET3D_SMOKE_CONFIG"] = configPath;
                    start.Environment["FET3D_SMOKE_KEY_PATH"] = keyFile;
                    start.Environment["FET3D_SMOKE_KEY"] = key;
                    foreach (var argument in new[] { "-NoProfile", "-ExecutionPolicy", "Bypass", "-Command", """
                        $ErrorActionPreference = 'Stop'
                        ConvertTo-SecureString -String $env:FET3D_SMOKE_KEY -AsPlainText -Force |
                            ConvertFrom-SecureString | Set-Content -LiteralPath $env:FET3D_SMOKE_KEY_PATH
                        Remove-Item Env:FET3D_SMOKE_KEY
                        function Get-ScheduledTask { param([string]$TaskName) return $null }
                        & $env:FET3D_SMOKE_WORKER -ConfigPath $env:FET3D_SMOKE_CONFIG -Once
                        exit $LASTEXITCODE
                        """ }) start.ArgumentList.Add(argument);
                    using var process = Process.Start(start)!;
                    var stdout = process.StandardOutput.ReadToEndAsync();
                    var stderr = process.StandardError.ReadToEndAsync();
                    using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(23));
                    try { await process.WaitForExitAsync(timeout.Token); }
                    finally
                    {
                        if (!process.HasExited)
                        {
                            process.Kill(entireProcessTree: true);
                            await process.WaitForExitAsync();
                        }
                    }
                    var log = await stdout + Environment.NewLine + await stderr;
                    Assert.True(process.ExitCode == 0, log);
                    var status = await ScalarAsync($"SELECT status::text FROM processing_jobs WHERE id='{result.Value}'");
                    Assert.True(Equals("Succeeded", status), log);
                    if (backfill)
                    {
                        var role = new Npgsql.NpgsqlConnectionStringBuilder(api).Username;
                        await ExecuteAsync($"GRANT EXECUTE ON FUNCTION geometry_map_backfill(uuid,jsonb) TO {role}");
                        var tool = new Fire3D.Tools.Backfill(api, s3, bucket, Setting("PYTHON"), Path.GetDirectoryName(Setting("WORKER"))!, storage);
                        Assert.Equal("READY", await tool.RunAsync(revision, "--dry-run", default));
                        Assert.Equal("MISSING", await tool.RunAsync(revision, "--verify", default));
                        Assert.Equal("CREATED", await tool.RunAsync(revision, "--apply", timeout.Token));
                        Assert.Equal("VERIFIED", await tool.RunAsync(revision, "--verify", timeout.Token));
                        Assert.Equal("VERIFIED", await tool.RunAsync(revision, "--apply", timeout.Token));
                        // A good body without a matching HEAD checksum is unusable by the web preview API.
                        var missingChecksum = new FakePackageStorage();
                        var storedKey = (string)(await ScalarAsync($"SELECT object_key FROM geometry_preview_maps WHERE job_id='{result.Value}'"))!;
                        missingChecksum.Objects[storedKey] = (await storage.ReadAsync(storedKey, 96L * 1024 * 1024, default))!;
                        missingChecksum.WithoutChecksum.Add(storedKey);
                        var rejected = new Fire3D.Tools.Backfill(api, s3, bucket, "", "", missingChecksum);
                        await Assert.ThrowsAsync<InvalidDataException>(() => rejected.RunAsync(revision, "--verify", timeout.Token));
                    }
                    var mapKey = (string?)await ScalarAsync($"SELECT object_key FROM geometry_preview_maps WHERE job_id='{result.Value}'");
                    Assert.True(mapKey is not null, log);
                    var head = await storage.HeadAsync(mapKey!, default);
                    Assert.NotNull(head);
                    var map = await storage.ReadAsync(mapKey!, 96L * 1024 * 1024, default);
                    Assert.NotNull(map);
                    Assert.Equal(head!.Value.Sha256Hex, Convert.ToHexStringLower(SHA256.HashData(map!)));
                    using var json = JsonDocument.Parse(map!);
                    Assert.Equal(revision, json.RootElement.GetProperty("revisionId").GetGuid());
                    Assert.NotEmpty(json.RootElement.GetProperty("floors").EnumerateArray());
                    await AssertGeometryMapTicket(revision, result.Value, storage, map!);
                    Assert.Equal(2L, await ScalarAsync($"SELECT count(*) FROM revision_artifacts WHERE job_id='{result.Value}'"));
                    if (backfill)
                    {
                        // Change the registration during storage I/O. Even identical bytes cannot verify an old ticket.
                        async Task<(long Size, string? Sha256Hex)?> ChangeRegistration()
                        {
                            await ExecuteAsync($"UPDATE geometry_preview_maps SET id=gen_random_uuid() WHERE job_id='{result.Value}'");
                            return head;
                        }
                        var changed = ResetProxy.For<IPackageStorage>((method, _) =>
                            method == nameof(IPackageStorage.HeadAsync) ? ChangeRegistration() : throw new NotSupportedException());
                        var verifier = new Fire3D.Tools.Backfill(api, s3, bucket, "", "", changed);
                        Assert.Equal("GEOMETRY_CHANGED", await verifier.RunAsync(revision, "--verify", timeout.Token));
                    }
                }
                finally { work.Delete(recursive: true); }
            });
        }
        finally
        {
            var list = await s3.ListObjectsV2Async(new ListObjectsV2Request { BucketName = bucket });
            foreach (var item in list.S3Objects ?? []) await s3.DeleteObjectAsync(bucket, item.Key);
            await s3.DeleteBucketAsync(bucket);
        }
    }

    private async Task AssertGeometryMapTicket(Guid revision, Guid job, IPackageStorage storage, byte[] mapBytes)
    {
        var building = (Guid)(await ScalarAsync($"SELECT building_id FROM revisions WHERE id='{revision}'"))!;
        var org = (Guid)(await ScalarAsync($"SELECT organization_id FROM revisions WHERE id='{revision}'"))!;
        var owner = Guid.NewGuid();
        await ExecuteAsync($"INSERT INTO users(password_hash,id,organization_id,email,full_name,role,is_active,email_verified_at,created_at,updated_at) VALUES('fixture-hash','{owner}','{org}','map-owner-{owner:N}@example.test','Map owner','OrganizationUser',true,now(),now(),now())");
        await using var authoringDb = BuildingContext(testConnection);
        var authoring = new ScenarioWriteStore(authoringDb);
        var scenario = await authoring.CreateScenarioAsync(owner, building, org, new(building, "Map preview"), default, "map-scenario");
        Assert.True(scenario.IsSuccess, scenario.Error?.Code);
        var draft = await authoring.CreateScenarioDraftAsync(owner, scenario.Value, org, new(revision), default, "map-draft");
        Assert.True(draft.IsSuccess, draft.Error?.Code);
        var xmin = Convert.ToUInt32(await ScalarAsync($"SELECT xmin::text::bigint FROM scenario_drafts WHERE id='{draft.Value}'"));
        var updated = await authoring.UpdateScenarioDraftAsync(owner, draft.Value, xmin, ValidAuthoringState(), org, default);
        Assert.True(updated.IsSuccess, updated.Error?.Code);
        var saved = await authoring.SnapshotScenarioDraftAsync(owner, draft.Value, org, default, "map-snapshot", updated.Value);
        Assert.True(saved.IsSuccess, saved.Error?.Code);
        var glb = (Guid)(await ScalarAsync($"SELECT id FROM revision_artifacts WHERE job_id='{job}' AND artifact_type='preview_glb'"))!;
        var sha = (string)(await ScalarAsync($"SELECT sha256_hash FROM revision_artifacts WHERE id='{glb}'"))!;
        // The shared legacy editor fixture has no geometry pin. Set exactly the pin an editor save would contain.
        await PinSnapshotGeometry(saved.Value, glb, sha);
        var family = await SeedPlaytestFamily(owner);
        await WithFloorMapGate(async runtime =>
        {
            await using var db = BuildingContext(runtime);
            var maps = new ScenarioFloorMapService(new ScenarioFloorMapStore(db), storage);
            var read = await maps.GetAsync(owner, family, saved.Value, default);
            Assert.True(read.IsSuccess, read.Error?.Code);
            var ticket = read.Value!;
            Assert.Equal(glb, ticket.GeometryArtifactId);
            Assert.Equal(revision, ticket.RevisionId);
            Assert.Equal((long)mapBytes.Length, ticket.SizeBytes);
            Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(mapBytes)), ticket.MapSha256);
            Assert.Equal(await ScalarAsync($"SELECT id FROM geometry_preview_maps WHERE job_id='{job}'"), ticket.MapArtifactId);
        });
    }

    // Some S3Mock versions do not return checksum metadata for signed PUTs.
    // Supply the checksum of the actual uploaded bytes in the smoke harness only.
    private sealed class SmokeS3Storage(S3PackageStorage storage) : IPackageStorage
    {
        public Task<SignedDownload?> SignVerifiedGetAsync(string key, long sizeBytes, TimeSpan lifetime, CancellationToken ct) =>
            storage.SignVerifiedGetAsync(key, sizeBytes, lifetime, ct);

        public Task<SignedDownload> SignGetAsync(string key, TimeSpan lifetime, CancellationToken ct) =>
            storage.SignGetAsync(key, lifetime, ct);

        public Task<SignedUpload> SignPutAsync(string key, string sha256Hex, TimeSpan lifetime, CancellationToken ct) =>
            storage.SignPutAsync(key, sha256Hex, lifetime, ct);

        public async Task<(long Size, string? Sha256Hex)?> HeadAsync(string key, CancellationToken ct)
        {
            var head = await storage.HeadAsync(key, ct);
            if (head is not { Sha256Hex: null } objectInfo) return head;
            var hash = await storage.ReadStreamAsync(key, objectInfo.Size,
                async (stream, token) => Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, token)), ct);
            return (objectInfo.Size, hash);
        }

        public Task<byte[]?> ReadAsync(string key, long maxBytes, CancellationToken ct) =>
            storage.ReadAsync(key, maxBytes, ct);

        public Task<T?> ReadStreamAsync<T>(string key, long sizeBytes, Func<Stream, CancellationToken, Task<T>> read,
            CancellationToken ct) where T : class => storage.ReadStreamAsync(key, sizeBytes, read, ct);
    }
}
