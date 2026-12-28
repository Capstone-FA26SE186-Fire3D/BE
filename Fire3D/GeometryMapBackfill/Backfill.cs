using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Amazon.S3;
using Amazon.S3.Model;
using Fire3D.Application.Ifc;
using Fire3D.Application.Scenarios;
using Fire3D.Infrastructure.Storage;
using Microsoft.Extensions.Configuration;
using Npgsql;
using NpgsqlTypes;

namespace Fire3D.Tools;

public sealed class Backfill(string connection, IAmazonS3 s3, string bucket, string python, string worker, IPackageStorage previewStorage)
{
    public static async Task<int> Main(string[] args)
    {
        if (args.Length != 3 || args[0] != "--revision-id" || !Guid.TryParse(args[1], out var id)
            || args[2] is not ("--dry-run" or "--apply" or "--verify"))
        {
            Console.Error.WriteLine("Use --revision-id UUID [--dry-run | --apply | --verify]");
            return 2;
        }
        static string Env(string name) => Environment.GetEnvironmentVariable(name)
            ?? throw new InvalidOperationException($"Missing setting {name}");
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(20));
            var database = Env("FIRE3D_BACKFILL_DB");
            if (args[2] == "--dry-run")
            {
                var info = await Gate(database, id, null, timeout.Token);
                return Report(id, info["code"]!.ToString());
            }
            using var s3 = new AmazonS3Client();
            var bucket = Env("FIRE3D_BACKFILL_BUCKET");
            ArgumentException.ThrowIfNullOrWhiteSpace(bucket);
            var storage = new S3PackageStorage(s3, new ConfigurationManager { ["AWS:BucketName"] = bucket });
            var tool = new Backfill(database, s3, bucket,
                args[2] == "--apply" ? Env("FIRE3D_BACKFILL_PYTHON") : "",
                args[2] == "--apply" ? Env("FIRE3D_BACKFILL_WORKER") : "", storage);
            var result = await tool.RunAsync(id, args[2], timeout.Token);
            return Report(id, result);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"{id} failed ({ex.GetType().Name}). Check configuration, storage and worker inputs.");
            return 1;
        }
    }

    private static int Report(Guid id, string result)
    {
        Console.WriteLine($"{id} {result}");
        return result is "READY" or "VERIFIED" or "CREATED" or "EXISTS" or "LEGACY_MAP_EXISTS" ? 0 : 1;
    }

    private static async Task<JsonNode> Gate(string connection, Guid revision, JsonNode? input, CancellationToken ct)
    {
        await using var db = new NpgsqlConnection(connection);
        await db.OpenAsync(ct);
        await using var command = new NpgsqlCommand("SELECT geometry_map_backfill(@id,@data)::text", db);
        command.Parameters.AddWithValue("id", revision);
        command.Parameters.AddWithValue("data", NpgsqlDbType.Jsonb, (object?)input?.ToJsonString() ?? DBNull.Value);
        return JsonNode.Parse((string)(await command.ExecuteScalarAsync(ct))!)!;
    }

    public async Task<string> RunAsync(Guid revision, string mode, CancellationToken ct)
    {
        if (mode is not ("--dry-run" or "--verify" or "--apply")) throw new ArgumentException(nameof(mode));
        var info = await Gate(connection, revision, null, ct);
        var code = info["code"]!.ToString();
        if (mode == "--dry-run") return code;
        if (code is not ("READY" or "EXISTS"))
            return code == "LEGACY_MAP_EXISTS" && mode == "--verify" ? "LEGACY_VERIFICATION_UNSUPPORTED" : code;
        var ctx = info["context"]!;
        var key = ctx["objectKey"]!.ToString();
        async Task<JsonObject> ReadMap(Stream stream, long size, string sha)
        {
            if (size is < 1 or > FloorMapContract.MaxBytes) throw new InvalidDataException();
            var header = await GeometryMapReader.ReadAsync(stream, size, sha, ct);
            if (header["revisionId"]?.ToString() != revision.ToString() ||
                header["sourceSha256"]?.ToString() != ctx["sourceSha256"]!.ToString()) throw new InvalidDataException();
            header["geometryAttemptId"] = ctx["attemptId"]!.ToString();
            header["glbSha256"] = ctx["glbSha256"]!.ToString();
            if (FloorMapContract.Validate(header).Count > 0) throw new InvalidDataException();
            return header;
        }
        async Task CheckStored(long size, string sha, JsonNode metadata)
        {
            // The web-preview endpoint requires a full SHA-256 from HEAD, even if GET returns valid bytes.
            var head = await previewStorage.HeadAsync(key, ct);
            if (head is not { } stored || stored.Size != size || stored.Sha256Hex != sha)
                throw new InvalidDataException("Web preview cannot verify the stored size or checksum.");
            using var obj = await s3.GetObjectAsync(bucket, key, ct);
            if (obj.ContentLength != size || !JsonNode.DeepEquals(await ReadMap(obj.ResponseStream, size, sha), metadata))
                throw new InvalidDataException();
        }
        if (code == "EXISTS")
        {
            await CheckStored(info["sizeBytes"]!.GetValue<long>(), info["sha256Hash"]!.ToString(), info["metadata"]!);
            // An accepted attempt can change while the object is being read.
            var current = await Gate(connection, revision, null, ct);
            return JsonNode.DeepEquals(info, current) ? "VERIFIED" : "GEOMETRY_CHANGED";
        }
        if (mode == "--verify") return "MISSING";
        var temp = Directory.CreateTempSubdirectory("fet3d-map-");
        string FileAt(string file) => Path.Combine(temp.FullName, file);
        try
        {
            await Fetch(info["glb"]!, FileAt("building.glb"), ct);
            await Fetch(info["building"]!, FileAt("building_metadata.json"), ct);
            await File.WriteAllTextAsync(FileAt("preview_metadata.json"), info["preview"]!.ToJsonString(), ct);
            await File.WriteAllTextAsync(FileAt("result.json"), new JsonObject {
                ["outcome"] = "Passed", ["sourceSha256"] = ctx["sourceSha256"]!.ToString(),
                ["glb"] = new JsonObject { ["sha256"] = ctx["glbSha256"]!.ToString() }
            }.ToJsonString(), ct);
            await Generate(temp.FullName, ct);
            await using var map = File.OpenRead(FileAt("map2d.json"));
            if (map.Length is < 1 or > FloorMapContract.MaxBytes) throw new InvalidDataException();
            var digest = await SHA256.HashDataAsync(map, ct);
            string sha = Convert.ToHexStringLower(digest);
            map.Position = 0;
            var metadata = await ReadMap(map, map.Length, sha);
            map.Position = 0;
            try
            {
                await s3.PutObjectAsync(new PutObjectRequest {
                    BucketName = bucket, Key = key, IfNoneMatch = "*", InputStream = map, AutoCloseStream = false,
                    ContentType = "application/json", ChecksumSHA256 = Convert.ToBase64String(digest)
                }, ct);
            }
            catch (AmazonS3Exception e) when (e.StatusCode == HttpStatusCode.PreconditionFailed)
            {
                // A concurrent run or an interrupted registration may have written this exact object.
            }
            await CheckStored(map.Length, sha, metadata);
            var saved = await Gate(connection, revision, new JsonObject {
                ["context"] = ctx.DeepClone(), ["metadata"] = metadata, ["sha256Hash"] = sha, ["sizeBytes"] = map.Length
            }, ct);
            return saved["code"]!.ToString();
        }
        finally { temp.Delete(true); }
    }

    async Task Fetch(JsonNode input, string path, CancellationToken ct)
    {
        using var obj = await s3.GetObjectAsync(bucket, input["key"]!.ToString(), ct);
        if (obj.ContentLength <= 0 || obj.ContentLength != input["size"]!.GetValue<long>()) throw new InvalidDataException();
        await using var file = File.Create(path);
        await obj.ResponseStream.CopyToAsync(file, ct);
        file.Position = 0;
        if (file.Length != obj.ContentLength || Convert.ToHexStringLower(await SHA256.HashDataAsync(file, ct)) != input["sha"]!.ToString())
            throw new InvalidDataException();
    }

    async Task Generate(string folder, CancellationToken ct)
    {
        var start = new ProcessStartInfo(python) {
            UseShellExecute = false, WorkingDirectory = worker,
            ArgumentList = { "-X", "utf8", "-m", "fet3d_geometry.map2d", folder }
        };
        foreach (var name in start.Environment.Keys.Where(k => k.StartsWith("AWS_") || k.StartsWith("FIRE3D_")).ToArray())
            start.Environment.Remove(name);
        using var process = Process.Start(start)!;
        try { await process.WaitForExitAsync(ct); }
        finally
        {
            if (!process.HasExited) { process.Kill(true); await process.WaitForExitAsync(); }
        }
        if (process.ExitCode != 0) throw new InvalidDataException("Map generation failed");
    }
}