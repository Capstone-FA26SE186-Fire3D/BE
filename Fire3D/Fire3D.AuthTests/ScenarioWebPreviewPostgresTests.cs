using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Fire3D.API.Controllers;
using Fire3D.Application.Ifc;
using Fire3D.Application.Scenarios;
using Fire3D.Infrastructure.Scenarios;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Npgsql;
using Xunit;

namespace Fire3D.AuthTests;

// BE#259 / FE#325 (FE#324): the 2D web preview ticket of a saved scenario version. Rights, saved version, the version's pinned GLB and
// the map provenance are checked on every call; reading, retrying or replaying creates no job, playtest, Trial unit, seat, score,
// receipt or audit row.
public sealed partial class AuthIntegrationTests
{
    private async Task WithFloorMapGate(Func<string, Task> action)
    {
        var login = "web_preview_" + Guid.NewGuid().ToString("N");
        await ExecuteAsync($"CREATE ROLE {login} LOGIN NOSUPERUSER NOBYPASSRLS PASSWORD '{RuntimeTestPassword}';GRANT USAGE ON SCHEMA public TO {login};GRANT EXECUTE ON FUNCTION scenario_web_preview_gate(uuid,uuid,uuid),playtest_lifecycle_gate(text,uuid,uuid,uuid,uuid,jsonb,text) TO {login}");
        try { await action(new NpgsqlConnectionStringBuilder(testConnection) { Username = login, Pooling = false }.ConnectionString); }
        finally
        {
            foreach (var db in floorMapContexts) await db.DisposeAsync();
            floorMapContexts.Clear();
            await ExecuteAsync($"DROP OWNED BY {login};DROP ROLE {login}");
        }
    }

    // A second saved version on the same IFC revision (shared GLB) with another time limit and so another snapshot and hash.
    private async Task<Guid> SnapshotSecondVersion(Guid owner, Guid scenario)
    {
        var draft = (Guid)(await ScalarAsync($"SELECT id FROM scenario_drafts WHERE scenario_id='{scenario}'"))!;
        var org = (Guid)(await ScalarAsync($"SELECT organization_id FROM scenarios WHERE id='{scenario}'"))!;
        await using var db = BuildingContext(testConnection); var authoring = new ScenarioWriteStore(db);
        var xmin = Convert.ToUInt32(await ScalarAsync($"SELECT xmin::text::bigint FROM scenario_drafts WHERE id='{draft}'"));
        var state = ValidAuthoringState(); state = state with { ScoringConfig = state.ScoringConfig with { TimeLimitSeconds = 75 } };
        var updated = await authoring.UpdateScenarioDraftAsync(owner, draft, xmin, state, org, default); Assert.True(updated.IsSuccess, updated.Error?.Code);
        var snapshot = await authoring.SnapshotScenarioDraftAsync(owner, draft, org, default, "second-snapshot", updated.Value); Assert.True(snapshot.IsSuccess, snapshot.Error?.Code);
        return snapshot.Value;
    }

    private readonly List<IAsyncDisposable> floorMapContexts = [];
    // Contexts are disposed by the gate wrapper so the per-test database can be dropped.
    private ScenarioFloorMapService FloorMaps(string runtime, FakePackageStorage storage)
    {
        var db = BuildingContext(runtime); floorMapContexts.Add(db);
        return new(new ScenarioFloorMapStore(db), storage);
    }

    // Geometry with a map whose GLB the saved version pins, as on a version saved after the IFC was processed.
    private async Task<MapGeometry> SeedPinnedMap(ReleaseTrialFixture f, Action<JsonObject>? header = null, bool reprocess = false)
    {
        var geometry = await SeedMapGeometry(f.Revision, header: header, reprocess: reprocess);
        await PinSnapshotGeometry(f.Version, geometry.Glb);
        return geometry;
    }

    [PostgresFact]
    public async Task Web_preview_returns_the_ticket_of_the_saved_version_without_side_effects()
    {
        var f = await SeedReleaseTrial();
        var second = await SnapshotSecondVersion(f.Owner, f.Scenario);
        var geometry = await SeedPinnedMap(f);
        await PinSnapshotGeometry(second, geometry.Glb);
        var storage = new FakePackageStorage(); storage.Objects[geometry.MapKey!] = FloorMapBytes;
        var before = await CountSideEffects(f.Revision);
        await WithFloorMapGate(async runtime =>
        {
            var maps = FloorMaps(runtime, storage);
            var first = await maps.GetAsync(f.Owner, f.Web, f.Version, default);
            Assert.True(first.IsSuccess, first.Error?.Code);
            var t = first.Value!;
            // Identity fields equal what FE reads from the version detail: scenarioHash, revisionId, stateSnapshot.geometry.
            var snapshot = JsonNode.Parse((string)(await ScalarAsync($"SELECT state_snapshot::text FROM scenario_versions WHERE id='{f.Version}'"))!)!;
            Assert.Equal((f.Version, f.Revision, await ScalarAsync($"SELECT scenario_hash FROM scenario_versions WHERE id='{f.Version}'")), (t.ScenarioVersionId, t.RevisionId, (object?)t.ScenarioHash));
            Assert.Equal((snapshot["geometry"]!["artifactId"]!.GetValue<string>(), snapshot["geometry"]!["sha256Hash"]!.GetValue<string>()), (t.GeometryArtifactId.ToString(), t.GeometrySha256));
            Assert.Equal((geometry.Glb, FloorMapGlbSha, IfcHash, geometry.Attempt), (t.GeometryArtifactId, t.GeometrySha256, t.SourceSha256, t.AttemptId));
            Assert.Equal((geometry.MapArtifact!.Value, FloorMapSha, (long)FloorMapBytes.Length), (t.MapArtifactId, t.MapSha256, t.SizeBytes));
            Assert.Equal($"https://s3.test/{geometry.MapKey}", t.Url);
            Assert.Equal(FloorMapBytes, storage.Objects[geometry.MapKey!]);
            // Shared IFC: another saved version of the same revision gets its own hash with the same map.
            var other = (await maps.GetAsync(f.Owner, f.Web, second, default)).Value!;
            Assert.Equal(t.MapArtifactId, other.MapArtifactId);
            Assert.NotEqual(t.ScenarioHash, other.ScenarioHash);
            // Retry and replay are plain reads with the same identity.
            for (var i = 0; i < 3; i++)
            {
                var again = (await maps.GetAsync(f.Owner, f.Mobile, f.Version, default)).Value!;
                Assert.Equal(t with { Url = again.Url }, again);
            }
        });
        var after = await CountSideEffects(f.Revision);
        Assert.Equal(before, after);
    }

    [PostgresFact]
    public async Task Web_preview_refuses_wrong_role_tenant_version_lost_rights_and_bad_bytes()
    {
        var f = await SeedReleaseTrial();
        var geometry = await SeedPinnedMap(f);
        var org = (Guid)(await ScalarAsync($"SELECT organization_id FROM buildings WHERE id='{f.Building}'"))!;
        var trainee = await SeedRoleUser("Trainee"); var expert = await SeedRoleUser("FireSafetyExpert");
        var stranger = await SeedAiTenant(); var adminFamily = await SeedPlaytestFamily(adminId);
        var colleague = await SeedRoleUser("OrganizationUser", org);
        var storage = new FakePackageStorage(); storage.Objects[geometry.MapKey!] = FloorMapBytes;
        await WithFloorMapGate(async runtime =>
        {
            var maps = FloorMaps(runtime, storage);
            Assert.Equal("FORBIDDEN", (await maps.GetAsync(adminId, adminFamily, f.Version, default)).Error?.Code);
            Assert.Equal("FORBIDDEN", (await maps.GetAsync(trainee.User, trainee.Family, f.Version, default)).Error?.Code);
            Assert.Equal("FORBIDDEN", (await maps.GetAsync(expert.User, expert.Family, f.Version, default)).Error?.Code);
            Assert.Equal("NOT_FOUND", (await maps.GetAsync(stranger.User, stranger.Family, f.Version, default)).Error?.Code);
            Assert.Equal("NOT_FOUND", (await maps.GetAsync(f.Owner, f.Web, Guid.NewGuid(), default)).Error?.Code);
            Assert.Equal("UNAUTHORIZED", (await maps.GetAsync(f.Owner, Guid.NewGuid(), f.Version, default)).Error?.Code);
            // Any OrganizationUser of the organization may check the layout (it is not owner-scoped like a playtest).
            Assert.True((await maps.GetAsync(colleague.User, colleague.Family, f.Version, default)).IsSuccess);

            // Bad bytes: same size but another SHA-256, or a stored object without checksum, are never signed.
            storage.Objects[geometry.MapKey!] = FloorMapBytes.Select(b => b == (byte)'L' ? (byte)'M' : b).ToArray();
            var tampered = await maps.GetAsync(f.Owner, f.Web, f.Version, default);
            Assert.Equal(("FLOOR_MAP_INVALID", 409), (tampered.Error?.Code, tampered.Error?.Status));
            Assert.True(tampered.Error!.Errors!.ContainsKey("sha256"));
            storage.Objects[geometry.MapKey!] = FloorMapBytes; storage.WithoutChecksum.Add(geometry.MapKey!);
            Assert.Equal("FLOOR_MAP_INVALID", (await maps.GetAsync(f.Owner, f.Web, f.Version, default)).Error?.Code);
            storage.WithoutChecksum.Clear(); storage.Objects.Remove(geometry.MapKey!);
            Assert.Equal("FLOOR_MAP_NOT_AVAILABLE", (await maps.GetAsync(f.Owner, f.Web, f.Version, default)).Error?.Code);
            storage.Objects[geometry.MapKey!] = FloorMapBytes; storage.Fail = true;
            Assert.Equal(("FLOOR_MAP_STORAGE_UNAVAILABLE", 503), ((await maps.GetAsync(f.Owner, f.Web, f.Version, default)).Error?.Code, (await maps.GetAsync(f.Owner, f.Web, f.Version, default)).Error?.Status));
            storage.Fail = false;
            Assert.True((await maps.GetAsync(f.Owner, f.Web, f.Version, default)).IsSuccess);

            // Lost rights: family revoked, Building or organization deactivated, user deactivated.
            await ExecuteAsync($"UPDATE auth_refresh_tokens SET revoked_at=now() WHERE family_id='{f.Mobile}'");
            Assert.Equal("UNAUTHORIZED", (await maps.GetAsync(f.Owner, f.Mobile, f.Version, default)).Error?.Code);
            await ExecuteAsync($"UPDATE buildings SET is_active=false WHERE id='{f.Building}'");
            Assert.Equal("NOT_FOUND", (await maps.GetAsync(f.Owner, f.Web, f.Version, default)).Error?.Code);
            await ExecuteAsync($"UPDATE buildings SET is_active=true WHERE id='{f.Building}'; UPDATE organizations SET is_active=false WHERE id='{org}'");
            Assert.Equal("NOT_FOUND", (await maps.GetAsync(f.Owner, f.Web, f.Version, default)).Error?.Code);
            await ExecuteAsync($"UPDATE organizations SET is_active=true WHERE id='{org}'; UPDATE users SET is_active=false WHERE id='{f.Owner}'");
            Assert.Equal("UNAUTHORIZED", (await maps.GetAsync(f.Owner, f.Web, f.Version, default)).Error?.Code);
            await ExecuteAsync($"UPDATE users SET role='Trainee',organization_id=NULL,is_active=true WHERE id='{colleague.User}'");
            Assert.Equal("FORBIDDEN", (await maps.GetAsync(colleague.User, colleague.Family, f.Version, default)).Error?.Code);
        });
    }

    [PostgresFact]
    public async Task Web_preview_follows_the_pinned_accepted_geometry_and_never_blocks_the_3d_trial()
    {
        // Older worker: Geometry without floor_map. 2D is unavailable, the Android trial on the release package still works.
        var f = await SeedReleaseTrial();
        var plain = await SeedMapGeometry(f.Revision, withMap: false);
        await PinSnapshotGeometry(f.Version, plain.Glb);
        await GeometryBeforePackage(plain.Attempt, f.Artifact);
        var storage = new FakePackageStorage();
        await WithFloorMapGate(async runtime =>
        {
            var missing = await FloorMaps(runtime, storage).GetAsync(f.Owner, f.Web, f.Version, default);
            Assert.Equal(("FLOOR_MAP_NOT_AVAILABLE", 409), (missing.Error?.Code, missing.Error?.Status));
            Assert.True(missing.Error!.Errors!.ContainsKey("floorMap"));
            await using var db = BuildingContext(runtime);
            var trial = await new PlaytestLifecycle(db, Options.Create(HandoffOptions)).PrepareAsync(f.Owner, f.Web, f.Building, f.Scenario, ReleaseTrial(f), "no-map-trial", default);
            Assert.True(trial.IsSuccess, trial.Error?.Code);
        });

        // Re-processed revision: the newer accepted attempt has no map, so the older map is not served (no fallback).
        var g = await SeedReleaseTrial();
        var mapped = await SeedPinnedMap(g);
        storage.Objects[mapped.MapKey!] = FloorMapBytes;
        await WithFloorMapGate(async runtime => Assert.True((await FloorMaps(runtime, storage).GetAsync(g.Owner, g.Web, g.Version, default)).IsSuccess));
        var newer = await SeedMapGeometry(g.Revision, withMap: false, reprocess: true);
        await WithFloorMapGate(async runtime => Assert.Equal("FLOOR_MAP_NOT_AVAILABLE", (await FloorMaps(runtime, storage).GetAsync(g.Owner, g.Web, g.Version, default)).Error?.Code));

        // A version saved on an older Geometry result (or a legacy snapshot without geometry) is not mixed with the newer map.
        var k = await SeedReleaseTrial();
        var legacy = await SeedMapGeometry(k.Revision);
        storage.Objects[legacy.MapKey!] = FloorMapBytes;
        await WithFloorMapGate(async runtime =>
        {
            var unpinned = await FloorMaps(runtime, storage).GetAsync(k.Owner, k.Web, k.Version, default);
            Assert.Equal("FLOOR_MAP_NOT_AVAILABLE", unpinned.Error?.Code); Assert.True(unpinned.Error!.Errors!.ContainsKey("geometry"));
        });
        var reprocessed = await SeedMapGeometry(k.Revision, reprocess: true);
        storage.Objects[reprocessed.MapKey!] = FloorMapBytes;
        await PinSnapshotGeometry(k.Version, legacy.Glb);
        await WithFloorMapGate(async runtime =>
        {
            var stale = await FloorMaps(runtime, storage).GetAsync(k.Owner, k.Web, k.Version, default);
            Assert.Equal("FLOOR_MAP_NOT_AVAILABLE", stale.Error?.Code); Assert.True(stale.Error!.Errors!.ContainsKey("geometry"));
        });

        // A header that names another revision, attempt, IFC source or GLB is refused with the fields that differ.
        var h = await SeedReleaseTrial();
        var wrong = await SeedPinnedMap(h, header: x => { x["revisionId"] = Guid.NewGuid().ToString(); x["glbSha256"] = new string('d', 64); x["sourceSha256"] = new string('e', 64); x["geometryAttemptId"] = Guid.NewGuid().ToString(); });
        storage.Objects[wrong.MapKey!] = FloorMapBytes;
        await WithFloorMapGate(async runtime =>
        {
            var invalid = await FloorMaps(runtime, storage).GetAsync(h.Owner, h.Web, h.Version, default);
            Assert.Equal("FLOOR_MAP_INVALID", invalid.Error?.Code);
            Assert.Equal(new[] { "geometryAttemptId", "glbSha256", "revisionId", "sourceSha256" }, invalid.Error!.Errors!.Keys.Order());
        });
        // The full header rules run again on read (a bad coordinate transform).
        var i = await SeedReleaseTrial();
        var flat = await SeedPinnedMap(i, header: x => x["coordinateTransform"] = new JsonArray(1, 0, 0));
        storage.Objects[flat.MapKey!] = FloorMapBytes;
        await WithFloorMapGate(async runtime =>
        {
            var invalid = await FloorMaps(runtime, storage).GetAsync(i.Owner, i.Web, i.Version, default);
            Assert.Equal("FLOOR_MAP_INVALID", invalid.Error?.Code); Assert.True(invalid.Error!.Errors!.ContainsKey("coordinateTransform"));
        });
        // A stored artifact may predate the worker validation. The read gate must enforce the web limit too.
        var oversize = await SeedPinnedMap(i, reprocess: true, header: x => x["floors"] = new JsonArray(
            Enumerable.Range(0, 129).Select(n => (JsonNode)new JsonObject { ["id"] = $"L{n}", ["elevation"] = n }).ToArray()));
        storage.Objects[oversize.MapKey!] = FloorMapBytes;
        await WithFloorMapGate(async runtime =>
        {
            var invalid = await FloorMaps(runtime, storage).GetAsync(i.Owner, i.Web, i.Version, default);
            Assert.Equal("FLOOR_MAP_INVALID", invalid.Error?.Code);
            Assert.True(invalid.Error!.Errors!.ContainsKey("floors"));
        });
        Assert.NotEqual(newer.Attempt, mapped.Attempt);
    }

    [PostgresFact]
    public async Task Web_preview_HTTP_route_checks_role_and_returns_the_FE_ticket()
    {
        var f = await SeedReleaseTrial();
        var geometry = await SeedPinnedMap(f);
        var storage = new FakePackageStorage(); storage.Objects[geometry.MapKey!] = FloorMapBytes;
        var org = (Guid)(await ScalarAsync($"SELECT organization_id FROM buildings WHERE id='{f.Building}'"))!;
        using var host = factory!.WithWebHostBuilder(web => web.ConfigureTestServices(services => { services.RemoveAll<IPackageStorage>(); services.AddSingleton<IPackageStorage>(storage); }));
        var path = $"/api/scenario-versions/{f.Version}/web-preview";
        using var anonymous = host.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync(path)).StatusCode);
        using var admin = host.CreateClient(); admin.DefaultRequestHeaders.Authorization = new("Bearer", (await LoginAsync()).AccessToken);
        Assert.Equal(HttpStatusCode.Forbidden, (await admin.GetAsync(path)).StatusCode);
        async Task<HttpClient> As(string role, Guid? organization)
        {
            var id = Guid.NewGuid();
            await ExecuteAsync($"INSERT INTO users(id,organization_id,email,username,full_name,role,is_active,email_verified_at,password_hash,created_at,updated_at) SELECT '{id}',{(organization is null ? "NULL" : $"'{organization}'")},'{role.ToLowerInvariant()}-{id:N}@example.test','u'||left(md5('{id}'),20),'{role}','{role}',true,now(),password_hash,now(),now() FROM users WHERE id='{adminId}'");
            var http = host.CreateClient(); http.DefaultRequestHeaders.Authorization = new("Bearer", (await LoginAsync($"{role.ToLowerInvariant()}-{id:N}@example.test")).AccessToken); return http;
        }
        using var trainee = await As("Trainee", null);
        Assert.Equal(HttpStatusCode.Forbidden, (await trainee.GetAsync(path)).StatusCode);
        using var expert = await As("FireSafetyExpert", null);
        Assert.Equal(HttpStatusCode.Forbidden, (await expert.GetAsync(path)).StatusCode);
        var stranger = await SeedAiTenant();
        using var other = await As("OrganizationUser", stranger.Org);
        var notFound = await other.GetAsync(path);
        Assert.Equal(HttpStatusCode.NotFound, notFound.StatusCode);
        Assert.Equal("NOT_FOUND", (await notFound.Content.ReadFromJsonAsync<JsonObject>())!["code"]!.GetValue<string>());
        using var user = await As("OrganizationUser", org);
        var jobs = await ScalarAsync($"SELECT count(*) FROM processing_jobs WHERE revision_id='{f.Revision}'");
        var ok = await user.GetAsync(path);
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        Assert.Contains("no-store", ok.Headers.CacheControl!.ToString());
        var body = (await ok.Content.ReadFromJsonAsync<JsonObject>())!;
        // Exactly the FE Ticket (src/features/scenarios/web-preview/load.ts): no storage key or other field.
        Assert.Equal(new[] { "attemptId", "geometryArtifactId", "geometrySha256", "mapArtifactId", "mapSha256", "revisionId", "scenarioHash", "scenarioVersionId", "sizeBytes", "sourceSha256", "url" }, body.Select(x => x.Key).Order());
        Assert.Equal((f.Version.ToString(), FloorMapSha, (long)FloorMapBytes.Length, geometry.Glb.ToString()), (body["scenarioVersionId"]!.GetValue<string>(), body["mapSha256"]!.GetValue<string>(), body["sizeBytes"]!.GetValue<long>(), body["geometryArtifactId"]!.GetValue<string>()));
        Assert.StartsWith("https://s3.test/", body["url"]!.GetValue<string>());
        // The version detail FE compares against carries the same scenarioHash, revisionId and stateSnapshot.geometry.
        var detail = (await user.GetFromJsonAsync<JsonObject>($"/api/scenario-versions/{f.Version}"))!;
        Assert.Equal((detail["scenarioHash"]!.GetValue<string>(), detail["revisionId"]!.GetValue<string>(), detail["stateSnapshot"]!["geometry"]!["artifactId"]!.GetValue<string>(), detail["stateSnapshot"]!["geometry"]!["sha256Hash"]!.GetValue<string>()),
            (body["scenarioHash"]!.GetValue<string>(), body["revisionId"]!.GetValue<string>(), body["geometryArtifactId"]!.GetValue<string>(), body["geometrySha256"]!.GetValue<string>()));
        Assert.Equal(jobs, await ScalarAsync($"SELECT count(*) FROM processing_jobs WHERE revision_id='{f.Revision}'"));
        Assert.Equal(HttpStatusCode.NotFound, (await user.GetAsync($"/api/scenario-versions/{Guid.NewGuid()}/web-preview")).StatusCode);
        // The earlier floor-map draft route is gone: one contract only.
        Assert.Equal(HttpStatusCode.NotFound, (await user.GetAsync($"/api/scenario-versions/{f.Version}/floor-map")).StatusCode);
    }
}

// Worker output rules of the optional 2D map (no database).
public sealed class FloorMapContractTests
{
    [Fact]
    public async Task Floor_map_worker_output_must_pass_and_satisfy_the_map2d_header_contract()
    {
        var controller = new ProcessingWorkerController(ResetProxy.For<IProcessingWorkerGate>((_, _) => throw new Exception("Invalid output must not reach the gate")), Options.Create(new ProcessingWorkerOptions())) { ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() } };
        JsonElement Output(string outcome, object[] issues, JsonObject header, string schema = "fet3d.map2d/1", long size = 1000) => JsonSerializer.SerializeToElement(new
        {
            attemptId = Guid.NewGuid(), leaseToken = Guid.NewGuid(),
            output = new { artifactType = "floor_map", objectKey = "worker-output/x/floor_map.json", sha256Hash = new string('a', 64), sizeBytes = size, schemaVersion = schema, metadata = header, validatorVersion = "v", outcome, issues }
        });
        var header = AuthIntegrationTests.FloorMapHeaderForTests(Guid.NewGuid(), Guid.NewGuid());
        async Task<(int?, string?)> Run(JsonElement input)
        {
            var result = Assert.IsAssignableFrom<ObjectResult>(await controller.Output(Guid.NewGuid(), input, default));
            return (result.StatusCode, ((ProblemDetails)result.Value!).Extensions["code"]?.ToString());
        }
        // A failed export is omitted, never registered: one Failed output would fail the whole Geometry run.
        Assert.Equal((422, "FLOOR_MAP_OUTCOME_INVALID"), await Run(Output("Failed", [], header)));
        Assert.Equal((422, "FLOOR_MAP_OUTCOME_INVALID"), await Run(Output("Passed", [new { severity = "Error", code = "MAP_STAIRS", message = "Stair link missing" }], header)));
        Assert.Equal((422, "FLOOR_MAP_INVALID"), await Run(Output("Passed", [], header, schema: "fet3d.floormap/1")));
        Assert.Equal((422, "FLOOR_MAP_INVALID"), await Run(Output("Passed", [], header, size: 97L * 1024 * 1024)));
        var noFloors = header.DeepClone().AsObject(); noFloors["floors"] = new JsonArray();
        Assert.Equal((422, "FLOOR_MAP_INVALID"), await Run(Output("Passed", [], noFloors)));
        Assert.Empty(FloorMapContract.Validate(header));
        var floors = new JsonArray(Enumerable.Range(0, 128)
            .Select(i => (JsonNode)new JsonObject { ["id"] = $"L{i}", ["elevation"] = i }).ToArray());
        var limit = header.DeepClone().AsObject();
        limit["floors"] = floors;
        Assert.Empty(FloorMapContract.Validate(limit));
        floors.Add(new JsonObject { ["id"] = "L128", ["elevation"] = 128 });
        Assert.Equal((422, "FLOOR_MAP_INVALID"), await Run(Output("Passed", [], limit)));
        var bad = header.DeepClone().AsObject(); bad["schema"] = "fet3d.floormap/1"; bad["units"] = "mm"; bad["axis"] = "Z-up"; bad["sourceSha256"] = "ABC"; bad["coordinateTransform"] = new JsonArray(1, 2);
        bad["floors"] = new JsonArray(new JsonObject { ["id"] = "L1", ["elevation"] = 0 }, new JsonObject { ["id"] = "L1", ["elevation"] = "x" });
        Assert.Equal(new[] { "axis", "coordinateTransform", "floors[1].elevation", "floors[1].id", "schema", "sourceSha256", "units" }, FloorMapContract.Validate(bad).Select(x => x.Path).Order());
    }
}
