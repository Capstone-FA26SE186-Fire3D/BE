using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Fire3D.Application.Authentication;
using Fire3D.Application.Ifc;

namespace Fire3D.Application.Scenarios;

/// <summary>
/// BE#259 / FE#325 (FE#324) web preview ticket: the 2D map of a saved scenario version for the organization's layout check. The
/// identity fields equal the scenario version detail FE already holds: ScenarioHash and RevisionId, GeometryArtifactId and
/// GeometrySha256 = stateSnapshot.geometry.artifactId / sha256Hash. SourceSha256 is the IFC source and AttemptId the accepted
/// Geometry attempt that produced the map. Url is a short signed HTTPS GET of the raw fet3d.map2d/1 JSON (no cookies, no token);
/// MapSha256 and SizeBytes are the exact bytes behind it. Reading creates no job, playtest, Trial unit, seat, score or audit row.
/// </summary>
public sealed record ScenarioWebPreviewTicket(Guid ScenarioVersionId,string ScenarioHash,Guid RevisionId,string SourceSha256,
    Guid GeometryArtifactId,string GeometrySha256,Guid AttemptId,Guid MapArtifactId,string MapSha256,long SizeBytes,string Url);

public interface IScenarioFloorMapStore
{
    /// <summary>scenario_web_preview_gate: rights, saved version and provenance of the map; returns its object key for signing.</summary>
    Task<AuthResult<JsonElement>> ReadAsync(Guid actor,Guid family,Guid scenarioVersion,CancellationToken ct);
}

public interface IScenarioFloorMap
{
    Task<AuthResult<ScenarioWebPreviewTicket>> GetAsync(Guid actor,Guid family,Guid scenarioVersion,CancellationToken ct);
}

/// <summary>Rights and provenance come from the gate; size and SHA-256 of the stored object are checked here before signing.</summary>
public sealed class ScenarioFloorMapService(IScenarioFloorMapStore store,IPackageStorage storage):IScenarioFloorMap
{
    public static readonly TimeSpan UrlLifetime=TimeSpan.FromMinutes(5);
    public async Task<AuthResult<ScenarioWebPreviewTicket>> GetAsync(Guid actor,Guid family,Guid scenarioVersion,CancellationToken ct)
    {
        var read=await store.ReadAsync(actor,family,scenarioVersion,ct);
        if(!read.IsSuccess)return new(default,read.Error);
        var body=read.Value;
        var problems=FloorMapContract.Validate(JsonNode.Parse(body.GetProperty("metadata").GetRawText()));
        if(problems.Count>0)
            return AuthResult<ScenarioWebPreviewTicket>.Fail("FLOOR_MAP_INVALID","The 2D map header does not satisfy fet3d.map2d/1.",409,
                problems.GroupBy(x=>x.Path).ToDictionary(x=>x.Key,x=>x.Select(y=>y.Message).ToArray()));
        var key=body.GetProperty("objectKey").GetString()!;var size=body.GetProperty("sizeBytes").GetInt64();var sha=body.GetProperty("mapSha256").GetString()!;
        (long Size,string? Sha256Hex)? head;
        try{head=await storage.HeadAsync(key,ct);}
        catch(Exception ex) when(ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            return AuthResult<ScenarioWebPreviewTicket>.Fail("FLOOR_MAP_STORAGE_UNAVAILABLE","The 2D map storage cannot be checked now; retry.",503);
        }
        if(head is null)
            return AuthResult<ScenarioWebPreviewTicket>.Fail("FLOOR_MAP_NOT_AVAILABLE","The 2D map file is missing from storage.",409,
                new Dictionary<string,string[]>{["floorMap"]=["The registered map object is missing."]});
        // Hash check: the stored S3 checksum must be the registered SHA-256; a missing checksum cannot prove the bytes.
        if(head.Value.Size!=size || !string.Equals(head.Value.Sha256Hex,sha,StringComparison.Ordinal))
            return AuthResult<ScenarioWebPreviewTicket>.Fail("FLOOR_MAP_INVALID","The stored 2D map does not match its registered size and SHA-256.",409,
                new Dictionary<string,string[]>{["sha256"]=["Stored object size or SHA-256 differs from the registered map."]});
        SignedDownload url;
        try{url=await storage.SignGetAsync(key,UrlLifetime,ct);}
        catch(Exception ex) when(ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            return AuthResult<ScenarioWebPreviewTicket>.Fail("FLOOR_MAP_STORAGE_UNAVAILABLE","The 2D map storage cannot be checked now; retry.",503);
        }
        return AuthResult<ScenarioWebPreviewTicket>.Ok(new(body.GetProperty("scenarioVersionId").GetGuid(),body.GetProperty("scenarioHash").GetString()!,
            body.GetProperty("revisionId").GetGuid(),body.GetProperty("sourceSha256").GetString()!,body.GetProperty("geometryArtifactId").GetGuid(),
            body.GetProperty("geometrySha256").GetString()!,body.GetProperty("attemptId").GetGuid(),body.GetProperty("mapArtifactId").GetGuid(),sha,size,url.Url));
    }
}

/// <summary>
/// fet3d.map2d/1 header: the metadata of the Geometry worker's optional floor_map output (contracts/ifc/v1/map2d.schema.json). It
/// repeats the identity of the map file (schema, revisionId, sourceSha256, units, axis, coordinateTransform, floor ids) and adds the
/// provenance only the worker knows (geometryAttemptId, glbSha256). The file body (floors with walkable, obstacles, doors; stairs;
/// issues) is parsed by the Web worker (FE src/features/scenarios/web-preview/grid.ts).
/// </summary>
public static class FloorMapContract
{
    public const string SchemaVersion="fet3d.map2d/1";
    public const string ArtifactType="floor_map";
    public const long MaxBytes=96L*1024*1024;
    public const int MaxFloors=200;
    public const double MaxElevationMetres=10000;
    public sealed record Problem(string Path,string Message);
    private static readonly Regex Sha=new("^[0-9a-f]{64}$",RegexOptions.CultureInvariant,TimeSpan.FromMilliseconds(100));

    public static IReadOnlyList<Problem> Validate(JsonNode? metadata)
    {
        var found=new List<Problem>();
        if(metadata is not JsonObject o){found.Add(new("$","The 2D map header must be an object."));return found;}
        if(Text(o,"schema")!=SchemaVersion)found.Add(new("schema",$"Use {SchemaVersion}."));
        foreach(var name in new[]{"revisionId","geometryAttemptId"})
            if(!Guid.TryParse(Text(o,name),out var id)||id==Guid.Empty)found.Add(new(name,"A UUID is required."));
        foreach(var name in new[]{"sourceSha256","glbSha256"})
            if(Text(o,name) is not { } hash||!Sha.IsMatch(hash))found.Add(new(name,"A lowercase SHA-256 is required."));
        if(Text(o,"units")!="m")found.Add(new("units","Map coordinates are metres (m)."));
        if(Text(o,"axis")!="Y-up")found.Add(new("axis","Map coordinates are Y-up like the GLB."));
        if(o["coordinateTransform"] is not JsonArray m||m.Count!=16||m.Any(x=>Number(x) is null))found.Add(new("coordinateTransform","A 4x4 matrix of 16 finite numbers is required."));
        if(o["floors"] is not JsonArray floors||floors.Count is <1 or >MaxFloors)found.Add(new("floors",$"List 1-{MaxFloors} floors."));
        else
        {
            var ids=new HashSet<string>(StringComparer.Ordinal);
            for(var i=0;i<floors.Count;i++)
            {
                var path=$"floors[{i}]";
                if(floors[i] is not JsonObject floor){found.Add(new(path,"Each floor must be an object."));continue;}
                if(Text(floor,"id") is not { Length: >=1 and <=64 } id||!ids.Add(id))found.Add(new(path+".id","A unique id of 1-64 characters is required."));
                if(Number(floor["elevation"]) is not { } elevation||Math.Abs(elevation)>MaxElevationMetres)found.Add(new(path+".elevation","A finite elevation in metres is required."));
            }
        }
        return found;
    }

    // Parsed from the JSON text so values built in code (int, decimal) and parsed values behave the same.
    private static double? Number(JsonNode? node)=>node is JsonValue value&&value.GetValueKind()==JsonValueKind.Number
        &&double.TryParse(value.ToJsonString(),System.Globalization.NumberStyles.Float,System.Globalization.CultureInfo.InvariantCulture,out var d)&&double.IsFinite(d)?d:null;
    private static string? Text(JsonObject o,string name)=>o[name] is JsonValue value&&value.GetValueKind()==JsonValueKind.String?value.GetValue<string>():null;
}
