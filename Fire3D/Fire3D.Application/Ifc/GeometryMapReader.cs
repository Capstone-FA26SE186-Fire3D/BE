using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Fire3D.Application.Scenarios;

namespace Fire3D.Application.Ifc;

/// <summary>Verifies the file while retaining only the bounded header needed by the web preview gate.</summary>
public static class GeometryMapReader
{
    public static async Task<JsonObject> ReadAsync(Stream stream, long size, string sha256, CancellationToken ct)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[64 * 1024];
        var state = new JsonReaderState(new JsonReaderOptions { MaxDepth = 32 });
        var header = new Header();
        long total = 0;
        var kept = 0;
        while (true)
        {
            if (kept == buffer.Length) throw new JsonException("Map token exceeds the read buffer.");
            var count = await stream.ReadAsync(buffer.AsMemory(kept), ct);
            total += count;
            if (total > size) throw new JsonException("Map length differs from the registered length.");
            hash.AppendData(buffer, kept, count);
            var reader = new Utf8JsonReader(buffer.AsSpan(0, kept + count), count == 0, state);
            while (reader.Read()) header.Visit(ref reader);
            if (count == 0) break;
            state = reader.CurrentState;
            var used = (int)reader.BytesConsumed;
            kept += count - used;
            buffer.AsSpan(used, kept).CopyTo(buffer);
        }
        if (total != size || Convert.ToHexStringLower(hash.GetHashAndReset()) != sha256)
            throw new JsonException("Map bytes differ from the registered checksum or length.");
        return header.Finish();
    }

    private sealed class Header
    {
        private readonly JsonObject result = new();
        private readonly HashSet<string> rootFields = new(StringComparer.Ordinal);
        private readonly HashSet<string> floorFields = new(StringComparer.Ordinal);
        private readonly JsonArray floors = new();
        private JsonObject? floor;
        private string? rootField;
        private string? floorField;
        private int floorTransformCount;

        public void Visit(ref Utf8JsonReader reader)
        {
            var depth = reader.CurrentDepth;
            var token = reader.TokenType;
            if (depth == 0 && token is not (JsonTokenType.StartObject or JsonTokenType.EndObject))
                throw new JsonException("Map root must be an object.");

            if (depth == 1 && token == JsonTokenType.PropertyName)
            {
                rootField = reader.GetString()!;
                if (!rootFields.Add(rootField) || rootFields.Count > 32)
                    throw new JsonException("Duplicate or excessive map fields.");
            }
            else if (depth == 1 && token != JsonTokenType.EndArray && token != JsonTokenType.EndObject)
            {
                switch (rootField)
                {
                    case "schema" or "revisionId" or "sourceSha256" or "units" or "axis":
                        result[rootField] = ReadString(ref reader);
                        break;
                    case "coordinateTransform":
                        RequireArray(token);
                        result[rootField] = new JsonArray();
                        break;
                    case "floors" or "stairs" or "issues":
                        RequireArray(token);
                        break;
                }
            }
            else if (depth == 2 && rootField == "coordinateTransform")
            {
                var matrix = result["coordinateTransform"]!.AsArray();
                if (matrix.Count >= 16) throw new JsonException("Map transform must contain 16 numbers.");
                matrix.Add(ReadNumber(ref reader));
            }
            else if (rootField == "floors")
            {
                ReadFloor(ref reader);
            }
        }

        private void ReadFloor(ref Utf8JsonReader reader)
        {
            var depth = reader.CurrentDepth;
            var token = reader.TokenType;
            if (depth == 2 && token == JsonTokenType.StartObject)
            {
                if (floors.Count >= FloorMapContract.MaxFloors) throw new JsonException("Map contains too many floors.");
                floor = new JsonObject();
                floorFields.Clear();
                floorTransformCount = 0;
            }
            else if (depth == 2 && token == JsonTokenType.EndObject)
            {
                if (floorTransformCount != 16 || !floorFields.Contains("walkable")
                    || !floorFields.Contains("obstacles") || !floorFields.Contains("doors"))
                    throw new JsonException("Map floor is missing its transform or geometry arrays.");
                floors.Add(floor);
                floor = null;
            }
            else if (depth == 2)
            {
                throw new JsonException("Map floors must be objects.");
            }
            else if (floor is not null && depth == 3 && token == JsonTokenType.PropertyName)
            {
                floorField = reader.GetString()!;
                if (!floorFields.Add(floorField) || floorFields.Count > 32)
                    throw new JsonException("Duplicate or excessive map floor fields.");
            }
            else if (floor is not null && depth == 3 && token is not (JsonTokenType.EndObject or JsonTokenType.EndArray))
            {
                switch (floorField)
                {
                    case "id": floor["id"] = ReadString(ref reader); break;
                    case "elevation": floor["elevation"] = ReadNumber(ref reader); break;
                    case "transform" or "walkable" or "obstacles" or "doors": RequireArray(token); break;
                }
            }
            else if (floor is not null && depth == 4 && floorField == "transform")
            {
                if (++floorTransformCount > 16) throw new JsonException("Floor transform must contain 16 numbers.");
                ReadNumber(ref reader);
            }
        }

        public JsonObject Finish()
        {
            if (!rootFields.Contains("stairs") || !rootFields.Contains("issues"))
                throw new JsonException("Map is missing stairs or issues.");
            result["floors"] = floors;
            return result;
        }

        private static void RequireArray(JsonTokenType token)
        {
            if (token != JsonTokenType.StartArray) throw new JsonException("Expected a map array.");
        }

        private static string ReadString(ref Utf8JsonReader reader) =>
            reader.TokenType == JsonTokenType.String && reader.GetString() is { Length: > 0 and <= 64 } text
                ? text : throw new JsonException("Expected bounded map text.");

        private static double ReadNumber(ref Utf8JsonReader reader) =>
            reader.TokenType == JsonTokenType.Number && reader.TryGetDouble(out var value) && double.IsFinite(value)
                ? value : throw new JsonException("Expected a finite map coordinate.");
    }
}
