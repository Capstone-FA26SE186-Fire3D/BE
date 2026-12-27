using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Fire3D.Infrastructure.Ifc;
using Fire3D.Infrastructure.Scenarios;
using Fire3D.Tests.Shared;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Fire3D.AuthTests;

// BE#259 fixtures: fake Geometry worker results with or without the optional 2D floor map, extra package builds of one version,
// users of any role and the side-effect counters the acceptance criteria ask for (0 jobs for 2D, 0 extra jobs for the 3D trial).
public sealed partial class AuthIntegrationTests
{
    // A fet3d.map2d/1 file as the Web worker parses it (FE src/features/scenarios/web-preview/grid.ts); opaque to the backend.
    private static readonly byte[] FloorMapBytes = Encoding.UTF8.GetBytes("""{"schema":"fet3d.map2d/1","units":"m","axis":"Y-up","coordinateTransform":[1,0,0,0,0,1,0,0,0,0,1,0,0,0,0,1],"floors":[{"id":"L1","elevation":0,"transform":[1,0,0,0,0,1,0,0,0,0,1,0,0,0,0,1],"walkable":[{"ifcGlobalId":"1CgvPeHm99LRbpY_m8gkZi","outer":[[0,0],[40,0],[40,25],[0,25]],"holes":[]}],"obstacles":[],"doors":[]},{"id":"L2","elevation":3.5,"transform":[1,0,0,0,0,1,0,0,0,0,1,0,0,3.5,0,1],"walkable":[],"obstacles":[],"doors":[]}],"stairs":[],"issues":[]}""");
    private static readonly string FloorMapSha = Convert.ToHexStringLower(SHA256.HashData(FloorMapBytes));
    private static readonly string FloorMapGlbSha = new('c', 64);

    private sealed record MapGeometry(Guid Job, Guid Attempt, Guid Run, Guid? MapArtifact, string? MapKey, Guid Glb);
    private sealed record PackageBuild(Guid Job, Guid Attempt, Guid Run, Guid Artifact);
    private sealed record SideEffects(long Jobs, long Playtests, long PlaytestReceipts, long TrialUnits, long LearnerSessions, long Preparations, long Seats, long Results, long Releases, long Audit);

    internal static JsonObject FloorMapHeaderForTests(Guid revision, Guid attempt) => FloorMapHeader(revision, attempt);
    private static JsonObject FloorMapHeader(Guid revision, Guid attempt) => new()
    {
        ["schema"] = "fet3d.map2d/1", ["revisionId"] = revision.ToString(), ["geometryAttemptId"] = attempt.ToString(),
        ["sourceSha256"] = IfcHash, ["glbSha256"] = FloorMapGlbSha, ["units"] = "m", ["axis"] = "Y-up",
        ["coordinateTransform"] = new JsonArray(1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1),
        ["floors"] = new JsonArray(new JsonObject { ["id"] = "L1", ["elevation"] = 0 }, new JsonObject { ["id"] = "L2", ["elevation"] = 3.5 }),
        ["generator"] = new JsonObject { ["name"] = "GeometryWorker", ["version"] = "fixture" }
    };

    private static ConfigurationManager WorkerConfig(string worker)
    {
        var config = new ConfigurationManager(); config["ConnectionStrings:ProcessingExecutor"] = worker; return config;
    }

    // The previous fixture may leave its delivery leased; take the delivery of this job only.
    private static async Task<JsonElement> ClaimDelivery(ProcessingRuntimeStore store, Guid job)
    {
        for (var i = 0; i < 20; i++)
        {
            var delivery = await store.ExecuteAsync("Claim", null, null, null, default);
            if (delivery.GetProperty("code").GetString() != "OK") break;
            if (delivery.GetProperty("payload").GetProperty("job_id").GetGuid() == job) return delivery;
        }
        throw new Xunit.Sdk.XunitException("No delivery for job " + job);
    }

    // Fake Geometry worker: preview_glb plus, when withMap, the optional floor_map (fet3d.map2d/1) registered like Unity#180 would.
    private async Task<MapGeometry> SeedMapGeometry(Guid revision, bool withMap = true, Action<JsonObject>? header = null, bool reprocess = false, bool withMetadata = false)
    {
        // Geometry jobs are unique per revision and source hash; to simulate the revision's Geometry being accepted again, the
        // earlier job's input hash is moved aside (immutability trigger off for this fixture only) so a new job, and a newer accepted
        // attempt, can be requested.
        if (reprocess) await ExecuteAsync($"SET session_replication_role=replica;UPDATE processing_jobs SET input_hash=md5(id::text)||md5(id::text) WHERE revision_id='{revision}' AND kind='Geometry';RESET session_replication_role");
        MapGeometry? result = null;
        await WithProcessingRuntime(async (api, worker) =>
        {
            await using var db = BuildingContext(api);
            var store = new ProcessingRuntimeStore(db, WorkerConfig(worker));
            var requested = await store.RequestAsync(adminId, revision, "map-geometry-" + Guid.NewGuid(), default);
            Assert.True(requested.IsSuccess, requested.Error?.Code); var job = requested.Value;
            var inputHash = (string)(await ScalarAsync($"SELECT input_hash FROM processing_jobs WHERE id='{job}'"))!;
            var delivery = await ClaimDelivery(store, job);
            var claimed = await store.ExecuteAsync("Claim", job, WorkerInput(new { eventKey = delivery.GetProperty("eventKey").GetString(), payloadHash = delivery.GetProperty("payloadHash").GetString(), inputHash, toolchainVersion = "fake-ifc-map" }), default);
            Assert.True(claimed.IsSuccess, claimed.Error?.Code);
            var attempt = claimed.Value.GetProperty("attemptId").GetGuid(); var lease = claimed.Value.GetProperty("leaseToken").GetGuid(); var prefix = claimed.Value.GetProperty("outputPrefix").GetString()!;
            var outputs = new List<object> { new { artifactType = "preview_glb", objectKey = prefix + "building.glb", sha256Hash = FloorMapGlbSha, sizeBytes = 100L, schemaVersion = "fet3d.editor/1", metadata = (JsonNode)EditorContractFixtures.Geometry(), validatorVersion = "fake", outcome = "Passed", issues = Array.Empty<object>() } };
            if (withMetadata)
                outputs.Add(new { artifactType = "building_metadata", objectKey = prefix + "building_metadata.json", sha256Hash = Sha("metadata"), sizeBytes = 10L, schemaVersion = "fet3d.building/1", metadata = new { }, validatorVersion = "fake", outcome = "Passed", issues = Array.Empty<object>() });
            if (withMap)
            {
                var metadata = FloorMapHeader(revision, attempt); header?.Invoke(metadata);
                outputs.Add(new { artifactType = "floor_map", objectKey = prefix + "floor_map.json", sha256Hash = FloorMapSha, sizeBytes = (long)FloorMapBytes.Length, schemaVersion = "fet3d.map2d/1", metadata = (JsonNode)metadata, validatorVersion = "fake", outcome = "Passed", issues = Array.Empty<object>() });
            }
            string? hash = null;
            foreach (var output in outputs)
            {
                var registered = await store.ExecuteAsync("Output", job, WorkerInput(new { attemptId = attempt, leaseToken = lease, output }), default);
                Assert.True(registered.IsSuccess, registered.Error?.Code); hash = registered.Value.GetProperty("outputHash").GetString();
            }
            var completed = await store.ExecuteAsync("Complete", job, WorkerInput(new { attemptId = attempt, leaseToken = lease, outputHash = hash }), default);
            Assert.True(completed.IsSuccess, completed.Error?.Code);
            await store.ExecuteAsync("Ack", delivery.GetProperty("eventKey").GetString(), delivery.GetProperty("leaseToken").GetGuid(), claimed.Value.GetProperty("receiptId").GetGuid(), default);
            var map = withMap ? (Guid?)(await ScalarAsync($"SELECT id FROM revision_artifacts WHERE attempt_id='{attempt}' AND artifact_type='floor_map'")) : null;
            var glb = (Guid)(await ScalarAsync($"SELECT id FROM revision_artifacts WHERE attempt_id='{attempt}' AND artifact_type='preview_glb'"))!;
            result = new(job, attempt, completed.Value.GetProperty("validationRunId").GetGuid(), map, withMap ? prefix + "floor_map.json" : null, glb);
        });
        return result!;
    }

    // A saved fet3d.editor/1 version pins the GLB it was placed on (stateSnapshot.geometry); the legacy fixture snapshot has none, so the
    // pin is written directly (immutability trigger off for this fixture only), as an editor save on that Geometry result would.
    private async Task PinSnapshotGeometry(Guid version, Guid glb, string sha = "") =>
        await ExecuteAsync($"SET session_replication_role=replica;UPDATE scenario_versions SET state_snapshot=state_snapshot||jsonb_build_object('geometry',jsonb_build_object('artifactId','{glb}','sha256Hash','{(sha == "" ? FloorMapGlbSha : sha)}')) WHERE id='{version}';RESET session_replication_role");

    // New target builds use the normal gate. For a same-target rebuild, move the old input hash aside in the fixture to keep both results.
    private async Task<PackageBuild> BuildPackage(Guid owner, Guid version, string kind, string target, bool blocker = false, bool rebuild = false)
    {
        if (rebuild)
            await ExecuteAsync($"SET session_replication_role=replica;UPDATE processing_jobs SET input_hash=repeat(replace(id::text,'-',''),2) WHERE scenario_version_id='{version}' AND kind='{kind}' AND input_snapshot->>'buildTarget'='{target}';RESET session_replication_role");
        await using var authoringDb = BuildingContext(testConnection);
        var build = await new ScenarioWriteStore(authoringDb).BuildAsync(owner, version, new(kind, target), "build-" + Guid.NewGuid(), default);
        Assert.True(build.IsSuccess, build.Error?.Code); var job = build.Value;
        PackageBuild? result = null;
        await WithProcessingRuntime(async (api, worker) =>
        {
            await using var db = BuildingContext(api);
            var store = new ProcessingRuntimeStore(db, WorkerConfig(worker));
            var delivery = await ClaimDelivery(store, job);
            var hash = (string)(await ScalarAsync($"SELECT input_hash FROM processing_jobs WHERE id='{job}'"))!;
            var claim = await store.ExecuteAsync("Claim", job, WorkerInput(new { eventKey = delivery.GetProperty("eventKey").GetString(), payloadHash = delivery.GetProperty("payloadHash").GetString(), inputHash = hash, toolchainVersion = "fake-unity-v1" }), default);
            Assert.True(claim.IsSuccess, claim.Error?.Code);
            var attempt = claim.Value.GetProperty("attemptId").GetGuid(); var lease = claim.Value.GetProperty("leaseToken").GetGuid(); string? outputHash = null; Guid artifact = default;
            // Distinct bytes per build: the package hash is the evidence that tells two builds apart.
            var sha = Convert.ToHexStringLower(SHA256.HashData(job.ToByteArray()));
            foreach (var type in new[] { "unity_package", "manifest" })
            {
                var issues = blocker ? new object[] { new { severity = "Critical", code = "BLOCKER", message = "Fixture blocker", details = new { } } } : Array.Empty<object>();
                var output = new { artifactType = type, objectKey = claim.Value.GetProperty("outputPrefix").GetString() + type, sha256Hash = sha, sizeBytes = 100L, schemaVersion = "1", metadata = new { buildTarget = target, minRuntimeVersion = "1.0.0", protocolVersion = "1", manifestSchemaVersion = "1", requiredCapabilities = Array.Empty<string>() }, validatorVersion = "fake-validator-v1", outcome = "Passed", issues };
                var registered = await store.ExecuteAsync("Output", job, WorkerInput(new { attemptId = attempt, leaseToken = lease, output }), default);
                Assert.True(registered.IsSuccess, registered.Error?.Code); outputHash = registered.Value.GetProperty("outputHash").GetString();
                if (type == "unity_package") artifact = registered.Value.GetProperty("artifactId").GetGuid();
            }
            var completed = await store.ExecuteAsync("Complete", job, WorkerInput(new { attemptId = attempt, leaseToken = lease, outputHash }), default);
            Assert.True(completed.IsSuccess, completed.Error?.Code);
            result = new(job, attempt, completed.Value.GetProperty("validationRunId").GetGuid(), artifact);
        });
        return result!;
    }

    private async Task<(Guid User, Guid Family)> SeedRoleUser(string role, Guid? organization = null)
    {
        var user = Guid.NewGuid();
        await ExecuteAsync($"INSERT INTO users(password_hash,id,organization_id,email,username,full_name,role,is_active,email_verified_at,created_at,updated_at) VALUES('fixture-hash','{user}',{(organization is null ? "NULL" : $"'{organization}'")},'{role.ToLowerInvariant()}-{user:N}@example.test','u'||left(md5('{user}'),20),'{role}','{role}',true,now(),now(),now())");
        return (user, await SeedPlaytestFamily(user));
    }

    private async Task<SideEffects> CountSideEffects(Guid revision)
    {
        async Task<long> Count(string sql) => Convert.ToInt64(await ScalarAsync(sql));
        return new(await Count($"SELECT count(*) FROM processing_jobs WHERE revision_id='{revision}'"),
            await Count($"SELECT count(*) FROM playtest_sessions WHERE revision_id='{revision}'"),
            await Count("SELECT count(*) FROM playtest_command_receipts"),
            await Count($"SELECT COALESCE(sum(e.playtest_units_used),0) FROM service_entitlements e JOIN revisions r ON r.building_id=e.building_id WHERE r.id='{revision}'"),
            await Count("SELECT count(*) FROM sessions"), await Count("SELECT count(*) FROM training_session_preparations"),
            await Count("SELECT count(*) FROM billing_learner_seats"), await Count("SELECT count(*) FROM session_results"),
            await Count($"SELECT count(*) FROM releases WHERE revision_id='{revision}'"), await Count("SELECT count(*) FROM audit_logs"));
    }

    // The package attempt must start after the accepted Geometry (as on a real worker); geometry seeded later is moved before it.
    private async Task GeometryBeforePackage(Guid geometryAttempt, Guid packageArtifact) =>
        await ExecuteAsync($"UPDATE processing_job_attempts SET started_at=p.started_at-interval '2 minutes',finished_at=p.started_at-interval '1 minute' FROM (SELECT pa.started_at FROM revision_artifacts a JOIN processing_job_attempts pa ON pa.id=a.attempt_id WHERE a.id='{packageArtifact}') p WHERE processing_job_attempts.id='{geometryAttempt}'");
}
