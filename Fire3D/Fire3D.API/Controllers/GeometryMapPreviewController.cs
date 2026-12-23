using System.Text.Json;
using System.Text.Json.Nodes;
using Fire3D.API.Authorization;
using Fire3D.Application.Ifc;
using Fire3D.Application.Scenarios;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace Fire3D.API.Controllers;

[ApiController]
[Authorize(AuthenticationSchemes = ProcessingWorkerAuthentication.SchemeName)]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class GeometryMapPreviewController(
    IProcessingWorkerGate gate,
    IPackageStorage storage,
    IOptions<ProcessingWorkerOptions> options,
    ILogger<GeometryMapPreviewController> logger) : ControllerBase
{
    public const string FileName = "map2d.json";

    public sealed record MapOutput(Guid AttemptId, Guid LeaseToken, Guid RevisionId, Guid GeometryArtifactId,
        string? SchemaVersion, string? SourceSha256, string? ObjectKey, string? Sha256Hash, long SizeBytes);

    [HttpPost("internal/processing/jobs/{jobId:guid}/map-preview")]
    public async Task<IActionResult> Register(Guid jobId, MapOutput input, CancellationToken ct)
    {
        if (!options.Value.GeometryPullEnabled || !options.Value.GeometryMap2dEnabled)
            return MapProblem(409, "FLOOR_MAP_DISABLED", "Geometry map export is disabled.");
        if (input.AttemptId == Guid.Empty || input.LeaseToken == Guid.Empty || input.RevisionId == Guid.Empty
            || input.GeometryArtifactId == Guid.Empty || input.SchemaVersion != FloorMapContract.SchemaVersion
            || !PackageManifest.IsValidHash(input.SourceSha256) || !PackageManifest.IsValidHash(input.Sha256Hash)
            || input.SizeBytes is < 1 or > FloorMapContract.MaxBytes)
            return InvalidMap("Supply the map schema, revision, geometry artifact, hashes and size (up to 96 MiB).");

        var context = await gate.ContextAsync(input.AttemptId, input.LeaseToken, ct);
        if (context is not { } c || !c.TryGetProperty("jobId", out var claimedJob) || claimedJob.GetGuid() != jobId
            || c.GetProperty("kind").GetString() != "Geometry" || !c.GetProperty("pulled").GetBoolean())
            return MapProblem(409, "ATTEMPT_STALE", "Use the current pulled Geometry attempt and lease token.");
        var key = c.GetProperty("outputPrefix").GetString() + FileName;
        if (input.ObjectKey != key || input.RevisionId != c.GetProperty("revisionId").GetGuid()
            || c.GetProperty("sourceInput") is not { ValueKind: JsonValueKind.Object } source
            || input.SourceSha256 != source.GetProperty("sha256").GetString())
            return InvalidMap("Map object and IFC source must match this Geometry attempt.");
        var glb = c.GetProperty("geometryOutputs").EnumerateArray()
            .FirstOrDefault(o => o.GetProperty("artifactType").GetString() == "preview_glb");
        if (glb.ValueKind == JsonValueKind.Undefined)
            return InvalidMap("Register the Geometry GLB before its map.");

        JsonObject? metadata;
        try
        {
            var head = await storage.HeadAsync(key, ct);
            if (head is not { } stored || stored.Size != input.SizeBytes || stored.Sha256Hex != input.Sha256Hash)
                return InvalidMap("The uploaded map does not match the declared size or stored checksum.");
            metadata = await storage.ReadStreamAsync(key, input.SizeBytes,
                (stream, token) => GeometryMapReader.ReadAsync(stream, input.SizeBytes, input.Sha256Hash!, token), ct);
        }
        catch (JsonException ex)
        {
            logger.LogInformation("Rejected map JSON for Geometry job {JobId}: {Reason}", jobId, ex.Message);
            return InvalidMap("The uploaded map failed JSON, size or checksum validation.");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            logger.LogWarning("Could not read map storage for Geometry job {JobId}: {ErrorType}", jobId, ex.GetType().Name);
            return MapProblem(503, "FLOOR_MAP_STORAGE_UNAVAILABLE", "Map storage could not be checked.");
        }

        if (metadata is null || metadata["sourceSha256"]?.GetValue<string>() != input.SourceSha256
            || metadata["revisionId"]?.GetValue<string>() != input.RevisionId.ToString())
            return InvalidMap("Map content must identify this IFC revision and source.");
        metadata["geometryAttemptId"] = input.AttemptId.ToString();
        metadata["glbSha256"] = glb.GetProperty("sha256Hash").GetString();
        if (FloorMapContract.Validate(metadata) is { Count: > 0 } errors)
            return Problem(statusCode: 422, title: "Map metadata does not match fet3d.map2d/1.",
                extensions: new Dictionary<string, object?>
                {
                    ["code"] = "FLOOR_MAP_INVALID",
                    ["errors"] = errors.GroupBy(x => x.Path).ToDictionary(x => x.Key, x => x.Select(e => e.Message).ToArray())
                });

        var command = JsonSerializer.SerializeToElement(new
        {
            attemptId = input.AttemptId, leaseToken = input.LeaseToken, geometryArtifactId = input.GeometryArtifactId,
            objectKey = key, sha256Hash = input.Sha256Hash, sizeBytes = input.SizeBytes, metadata
        });
        var result = await gate.ExecuteAsync("MapPreview", jobId, command, ct);
        return result.IsSuccess ? Ok(result.Value) : MapProblem(result.Error!.Status, result.Error.Code, result.Error.Message);
    }

    private ObjectResult InvalidMap(string message) => MapProblem(422, "FLOOR_MAP_INVALID", message);

    private ObjectResult MapProblem(int status, string code, string message) =>
        Problem(statusCode: status, title: message, extensions: new Dictionary<string, object?> { ["code"] = code });
}
