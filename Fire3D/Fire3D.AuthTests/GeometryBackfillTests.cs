using System.Text.Json.Nodes;
using Xunit;

namespace Fire3D.AuthTests;

public sealed partial class AuthIntegrationTests
{
    [PostgresFact]
    public async Task Map_backfill_matches_only_pinned_geometry_and_never_replaces_existing_output()
    {
        var f = await SeedReleaseTrial();
        var g = await SeedMapGeometry(f.Revision, withMap: false, withMetadata: true);
        await PinSnapshotGeometry(f.Version, g.Glb);
        await GeometryBeforePackage(g.Attempt, f.Artifact);
        var storage = new FakePackageStorage();
        async Task<JsonNode> Gate(JsonObject? input = null)
        {
            var arg = input is null ? "NULL" : $"'{input.ToJsonString()}'::jsonb";
            return JsonNode.Parse((string)(await ScalarAsync($"SELECT geometry_map_backfill('{f.Revision}',{arg})::text"))!)!;
        }
        foreach (var role in new[] { "fire3d_api", "fet3d_processing_executor", "anon", "authenticated" })
            Assert.Equal(false, await ScalarAsync($"SELECT has_function_privilege('{role}','geometry_map_backfill(uuid,jsonb)','EXECUTE')"));
        var before = await CountSideEffects(f.Revision);
        var inspect = await Gate();
        Assert.Equal("READY", inspect["code"]!.ToString());
        var ctx = inspect["context"]!;
        var header = FloorMapHeader(f.Revision, g.Attempt);
        var data = new JsonObject { ["context"] = ctx.DeepClone(), ["sha256Hash"] = FloorMapSha,
            ["sizeBytes"] = FloorMapBytes.Length, ["metadata"] = header };
        foreach (var field in new[] { "glbSha256", "sourceSha256", "revisionId", "geometryAttemptId", "schema", "units" })
        {
            var bad = data.DeepClone().AsObject();
            bad["metadata"]![field] = "wrong";
            Assert.Equal("FLOOR_MAP_INVALID", (await Gate(bad))["code"]!.ToString());
        }
        var wrong = data.DeepClone().AsObject();
        wrong["context"]!["geometryArtifactId"] = Guid.NewGuid();
        Assert.Equal("GEOMETRY_CHANGED", (await Gate(wrong))["code"]!.ToString());
        Assert.Equal(before, await CountSideEffects(f.Revision));
        storage.Objects[ctx["objectKey"]!.ToString()] = FloorMapBytes;
        var replies = await Task.WhenAll(Gate(data), Gate(data));
        Assert.Equal(new[] { "CREATED", "EXISTS" }, replies.Select(x => x["code"]!.ToString()).Order());
        Assert.Equal(replies[0]["id"]!.ToString(), replies[1]["id"]!.ToString());
        data["sha256Hash"] = new string('e', 64);
        Assert.Equal("OUTPUT_CONFLICT", (await Gate(data))["code"]!.ToString());
        Assert.Equal(1L, await ScalarAsync($"SELECT count(*) FROM geometry_preview_maps WHERE attempt_id='{g.Attempt}'"));
        Assert.Equal(1L, await ScalarAsync($"SELECT count(*) FROM audit_logs WHERE target_id='{replies[0]["id"]}'"));
        Assert.Equal(FloorMapGlbSha, await ScalarAsync($"SELECT sha256_hash FROM revision_artifacts WHERE id='{g.Glb}'"));
        await WithFloorMapGate(async runtime =>
        {
            var ticket = await FloorMaps(runtime, storage).GetAsync(f.Owner, f.Web, f.Version, default);
            Assert.True(ticket.IsSuccess, ticket.Error?.Code);
            Assert.Equal(FloorMapSha, ticket.Value!.MapSha256);
        });
    }
}