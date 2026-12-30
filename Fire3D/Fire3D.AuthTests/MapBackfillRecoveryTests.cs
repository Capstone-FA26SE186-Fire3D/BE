using System.Text.Json.Nodes;
using Npgsql;
using NpgsqlTypes;
using Xunit;

namespace Fire3D.AuthTests;

public sealed partial class AuthIntegrationTests
{
    [PostgresFact]
    public async Task Map_backfill_interrupted_registration_and_competing_outputs_keep_one_map_and_original_3D()
    {
        var f = await SeedReleaseTrial();
        var geometry = await SeedMapGeometry(f.Revision, withMap: false, withMetadata: true);
        await PinSnapshotGeometry(f.Version, geometry.Glb);
        await GeometryBeforePackage(geometry.Attempt, f.Artifact);
        Task<object?> Pins() => ScalarAsync($"""
            SELECT jsonb_build_array(
              (SELECT to_jsonb(v) FROM scenario_versions v WHERE id='{f.Version}'),
              (SELECT jsonb_agg(to_jsonb(x) ORDER BY x.id) FROM revision_artifacts x WHERE revision_id='{f.Revision}'),
              (SELECT jsonb_agg(to_jsonb(x) ORDER BY x.id) FROM validation_runs x WHERE revision_id='{f.Revision}'),
              (SELECT jsonb_agg(to_jsonb(x) ORDER BY x.id) FROM releases x WHERE scenario_version_id='{f.Version}'))::text
            """);
        var before = await Pins();
        var initial = await CountSideEffects(f.Revision);
        async Task<JsonNode> Register(JsonNode? payload = null, bool interrupt = false)
        {
            await using var db = new NpgsqlConnection(testConnection);
            await db.OpenAsync();
            await using var tx = await db.BeginTransactionAsync();
            await using var command = new NpgsqlCommand("SELECT geometry_map_backfill(@revision,@data)::text", db, tx);
            command.Parameters.AddWithValue("revision", f.Revision);
            command.Parameters.AddWithValue("data", NpgsqlDbType.Jsonb, (object?)payload?.ToJsonString() ?? DBNull.Value);
            var reply = JsonNode.Parse((string)(await command.ExecuteScalarAsync())!)!;
            if (interrupt) await tx.RollbackAsync();
            else await tx.CommitAsync();
            return reply;
        }

        var inspected = await Register();
        Assert.Equal("READY", inspected["code"]!.ToString());
        var input = new JsonObject
        {
            ["context"] = inspected["context"]!.DeepClone(),
            ["metadata"] = FloorMapHeader(f.Revision, geometry.Attempt),
            ["sizeBytes"] = FloorMapBytes.Length,
            ["sha256Hash"] = FloorMapSha
        };
        // Simulate losing the registration transaction after the object was uploaded.
        var storage = new FakePackageStorage();
        storage.Objects[input["context"]!["objectKey"]!.ToString()] = FloorMapBytes;
        Assert.Equal("CREATED", (await Register(input, interrupt: true))["code"]!.ToString());
        Assert.True(JsonNode.DeepEquals(inspected, await Register()));
        Assert.Equal(initial, await CountSideEffects(f.Revision));
        Assert.Equal(before, await Pins());

        // Concurrent registrars disagree about provenance even though the file digest matches.
        var other = input.DeepClone();
        other["metadata"]!["generator"]!["version"] = "different";
        var replies = await Task.WhenAll(Register(input), Register(other));
        Assert.Equal(new[] { "CREATED", "OUTPUT_CONFLICT" }, replies.Select(r => r["code"]!.ToString()).Order());
        var winner = replies[0]["code"]!.ToString() == "CREATED" ? input : other;
        var replay = await Register(winner);
        Assert.Equal("EXISTS", replay["code"]!.ToString());
        Assert.Equal("EXISTS", (await Register())["code"]!.ToString());
        Assert.Equal(1L, await ScalarAsync($"SELECT count(*) FROM geometry_preview_maps WHERE attempt_id='{geometry.Attempt}'"));
        Assert.Equal(initial with { Audit = initial.Audit + 1 }, await CountSideEffects(f.Revision));
        Assert.Equal(before, await Pins());
        await WithFloorMapGate(async runtime =>
        {
            var result = await FloorMaps(runtime, storage).GetAsync(f.Owner, f.Web, f.Version, default);
            Assert.True(result.IsSuccess, result.Error?.Code);
            Assert.Equal(FloorMapSha, result.Value!.MapSha256);
        });
    }
}
