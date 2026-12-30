using System.Text.Json.Nodes;
using Npgsql;
using Xunit;

namespace Fire3D.AuthTests;

public sealed partial class AuthIntegrationTests
{
    [PostgresFact]
    public async Task Map_inventory_requires_both_pins_and_excludes_legacy_and_inactive_versions()
    {
        var f = await SeedReleaseTrial();
        var sql = File.ReadAllText(Path.Combine(FindRepoRoot(), "scripts", "map263-inventory.sql"));
        async Task Inspect(string state, string pin, bool eligible = false)
        {
            await using var db = new NpgsqlConnection(testConnection);
            await db.OpenAsync();
            await using var tx = await db.BeginTransactionAsync();
            await new NpgsqlCommand("SET TRANSACTION READ ONLY", db, tx).ExecuteNonQueryAsync();
            await using var reader = await new NpgsqlCommand(sql, db, tx).ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.Equal(f.Revision, reader["revision_id"]);
            Assert.Equal(state, reader["map_state"]);
            Assert.Equal(eligible, reader["eligible"]);
            var version = Assert.Single(JsonNode.Parse((string)reader["versions"])!.AsArray())!;
            Assert.Equal(f.Version, version["versionId"]!.GetValue<Guid>());
            Assert.Equal(pin, version["status"]!.ToString());
            Assert.False(await reader.ReadAsync());
        }

        await Inspect("NO_ACCEPTED_GEOMETRY", "NO_GLB");
        var g = await SeedMapGeometry(f.Revision, withMap: false, withMetadata: true);
        await Inspect("MISSING", "UNPINNED");
        await PinSnapshotGeometry(f.Version, Guid.NewGuid());
        await Inspect("MISSING", "INCOMPATIBLE");
        await PinSnapshotGeometry(f.Version, g.Glb, new string('e', 64));
        await Inspect("MISSING", "INCOMPATIBLE");
        await PinSnapshotGeometry(f.Version, g.Glb);
        await Inspect("MISSING", "MATCH", true);
        var newer = await SeedMapGeometry(f.Revision, reprocess: true);
        await Inspect("LEGACY_MAP_EXISTS", "INCOMPATIBLE");
        await PinSnapshotGeometry(f.Version, newer.Glb);
        await Inspect("LEGACY_MAP_EXISTS", "MATCH");
        await ExecuteAsync($"UPDATE buildings SET is_active=false WHERE id='{f.Building}'");
        await Inspect("LEGACY_MAP_EXISTS", "INACTIVE");
    }
}
