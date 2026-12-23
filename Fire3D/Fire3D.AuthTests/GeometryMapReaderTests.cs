using System.Security.Cryptography;
using System.Text.Json;
using Fire3D.Application.Ifc;
using Xunit;

namespace Fire3D.AuthTests;

public sealed class GeometryMapReaderTests
{
    private static readonly int[] Matrix = [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1];

    [Theory]
    [InlineData(1)]
    [InlineData(128)]
    public async Task Reads_header_with_polygons_crossing_multiple_buffers(int floorCount)
    {
        var bytes = Map(floorCount);
        Assert.True(bytes.Length > 64 * 1024);
        using var stream = new MemoryStream(bytes);
        var header = await GeometryMapReader.ReadAsync(stream, bytes.Length, Hash(bytes), default);
        var floors = header["floors"]!.AsArray();
        Assert.Equal(floorCount, floors.Count);
        Assert.Equal("Tầng 1", floors[0]!["id"]!.GetValue<string>());
        Assert.Null(floors[0]!["walkable"]);
        Assert.Equal(16, header["coordinateTransform"]!.AsArray().Count);
    }

    [Fact]
    public async Task Rejects_oversized_floor_list_and_corrupt_or_truncated_map_bytes()
    {
        var tooMany = Map(129);
        using (var stream = new MemoryStream(tooMany))
            await Assert.ThrowsAnyAsync<JsonException>(() => GeometryMapReader.ReadAsync(stream, tooMany.Length, Hash(tooMany), default));
        var valid = Map(1);
        using (var stream = new MemoryStream(valid))
            await Assert.ThrowsAnyAsync<JsonException>(() => GeometryMapReader.ReadAsync(stream, valid.Length, new string('0', 64), default));
        using (var stream = new MemoryStream(valid[..^1]))
            await Assert.ThrowsAnyAsync<JsonException>(() => GeometryMapReader.ReadAsync(stream, valid.Length, Hash(valid), default));
    }

    private static byte[] Map(int floors) => JsonSerializer.SerializeToUtf8Bytes(new
    {
        schema = "fet3d.map2d/1", revisionId = Guid.NewGuid(), sourceSha256 = new string('a', 64),
        units = "m", axis = "Y-up", coordinateTransform = Matrix,
        floors = Enumerable.Range(1, floors).Select(index => new
        {
            id = $"Tầng {index}", elevation = index * 3, transform = Matrix,
            walkable = index == 1 ? new[]
            {
                new { ifcGlobalId = "fixture", outer = Enumerable.Range(0, 12000).Select(x => new[] { x, x % 11 }), holes = Array.Empty<object>() }
            } : [],
            obstacles = Array.Empty<object>(), doors = Array.Empty<object>()
        }),
        stairs = Array.Empty<object>(), issues = Array.Empty<object>()
    });

    private static string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
}
