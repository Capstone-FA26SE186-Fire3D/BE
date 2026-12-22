using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Fire3D.Application.Authentication;
using Fire3D.Application.Ifc;

namespace Fire3D.Application.Scenarios;

/// <summary>
/// BE#259 (FE#324): standalone 2D floor map of a saved scenario version for the organization. Snapshot is the saved
/// fet3d.editor/1 state of exactly that version; Map is the floor_map output of the revision's accepted Geometry attempt with a
/// short signed GET URL (no cookies, no token needed; fetch again after ExpiresAt). LayoutCheckOnly: the 2D game checks layout only,
/// it is not an assessment and creates no job, playtest, Trial unit, seat, score or learner record.
/// </summary>
public sealed record ScenarioFloorMapResponse(Guid ScenarioVersionId,Guid ScenarioId,Guid BuildingId,Guid RevisionId,int VersionNumber,
    string ScenarioHash,JsonElement Snapshot,ScenarioFloorMapFile Map,ScenarioFloorMapGlb Glb,bool LayoutCheckOnly=true);
/// <summary>Metadata is the fet3d.floormap/1 header the worker registered (floors, bounds, units, provenance hashes).</summary>
public sealed record ScenarioFloorMapFile(Guid ArtifactId,Guid GeometryAttemptId,string SchemaVersion,string Sha256,long SizeBytes,string Url,
    DateTimeOffset ExpiresAt,JsonElement Metadata);
/// <summary>The GLB of the same Geometry attempt; map coordinates use its frame (metres, Y up).</summary>
public sealed record ScenarioFloorMapGlb(Guid ArtifactId,string Sha256);

public interface IScenarioFloorMapStore
{
    /// <summary>scenario_floor_map_gate: rights, saved version and provenance of the map; returns its object key for signing.</summary>
    Task<AuthResult<JsonElement>> ReadAsync(Guid actor,Guid family,Guid scenarioVersion,CancellationToken ct);
}

public interface IScenarioFloorMap
{
    Task<AuthResult<ScenarioFloorMapResponse>> GetAsync(Guid actor,Guid family,Guid scenarioVersion,CancellationToken ct);
}

/// <summary>Rights and provenance come from the gate; size and SHA-256 of the stored object are checked here before signing.</summary>
public sealed class ScenarioFloorMapService(IScenarioFloorMapStore store,IPackageStorage storage):IScenarioFloorMap
{
    public static readonly TimeSpan UrlLifetime=TimeSpan.FromMinutes(5);
    public async Task<AuthResult<ScenarioFloorMapResponse>> GetAsync(Guid actor,Guid family,Guid scenarioVersion,CancellationToken ct)
    {
        var read=await store.ReadAsync(actor,family,scenarioVersion,ct);
        if(!read.IsSuccess)return new(default,read.Error);
        var body=read.Value;var map=body.GetProperty("map");
        var problems=FloorMapContract.Validate(JsonNode.Parse(map.GetProperty("metadata").GetRawText()));
        if(problems.Count>0)
            return AuthResult<ScenarioFloorMapResponse>.Fail("FLOOR_MAP_INVALID","The 2D floor map header does not satisfy fet3d.floormap/1.",409,
                problems.GroupBy(x=>x.Path).ToDictionary(x=>x.Key,x=>x.Select(y=>y.Message).ToArray()));
        var key=map.GetProperty("objectKey").GetString()!;var size=map.GetProperty("sizeBytes").GetInt64();var sha=map.GetProperty("sha256").GetString()!;
        (long Size,string? Sha256Hex)? head;
        try{head=await storage.HeadAsync(key,ct);}
        catch(Exception ex) when(ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            return AuthResult<ScenarioFloorMapResponse>.Fail("FLOOR_MAP_STORAGE_UNAVAILABLE","The 2D floor map storage cannot be checked now; retry.",503);
        }
        if(head is null)
            return AuthResult<ScenarioFloorMapResponse>.Fail("FLOOR_MAP_NOT_AVAILABLE","The 2D floor map file is missing from storage.",409,
                new Dictionary<string,string[]>{["floorMap"]=["The registered map object is missing."]});
        // Hash check: the stored S3 checksum must be the registered SHA-256; a missing checksum cannot prove the bytes.
        if(head.Value.Size!=size || !string.Equals(head.Value.Sha256Hex,sha,StringComparison.Ordinal))
            return AuthResult<ScenarioFloorMapResponse>.Fail("FLOOR_MAP_INVALID","The stored 2D floor map does not match its registered size and SHA-256.",409,
                new Dictionary<string,string[]>{["sha256"]=["Stored object size or SHA-256 differs from the registered map."]});
        SignedDownload url;
        try{url=await storage.SignGetAsync(key,UrlLifetime,ct);}
        catch(Exception ex) when(ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            return AuthResult<ScenarioFloorMapResponse>.Fail("FLOOR_MAP_STORAGE_UNAVAILABLE","The 2D floor map storage cannot be checked now; retry.",503);
        }
        var glb=body.GetProperty("glb");
        return AuthResult<ScenarioFloorMapResponse>.Ok(new(body.GetProperty("scenarioVersionId").GetGuid(),body.GetProperty("scenarioId").GetGuid(),
            body.GetProperty("buildingId").GetGuid(),body.GetProperty("revisionId").GetGuid(),body.GetProperty("versionNumber").GetInt32(),
            body.GetProperty("scenarioHash").GetString()!,body.GetProperty("snapshot").Clone(),
            new(map.GetProperty("artifactId").GetGuid(),map.GetProperty("geometryAttemptId").GetGuid(),map.GetProperty("schemaVersion").GetString()!,sha,size,
                url.Url,url.ExpiresAt,map.GetProperty("metadata").Clone()),
            new(glb.GetProperty("artifactId").GetGuid(),glb.GetProperty("sha256").GetString()!)));
    }
}

/// <summary>
/// fet3d.floormap/1 header (the metadata of the Geometry worker's optional floor_map output, contracts/ifc/v1/floor-map.schema.json).
/// The map body itself (floor polygons, walls, doors, stairs by GlobalId) is the file in storage, parsed by the Web client.
/// </summary>
public static class FloorMapContract
{
    public const string SchemaVersion="fet3d.floormap/1";
    public const string ArtifactType="floor_map";
    public const long MaxBytes=96L*1024*1024;
    public const int MaxFloors=200;
    public const double MaxExtentMetres=10000;
    public sealed record Problem(string Path,string Message);
    private static readonly Regex Sha=new("^[0-9a-f]{64}$",RegexOptions.CultureInvariant,TimeSpan.FromMilliseconds(100));

    public static IReadOnlyList<Problem> Validate(JsonNode? metadata)
    {
        var found=new List<Problem>();
        if(metadata is not JsonObject o){found.Add(new("$","The floor map header must be an object."));return found;}
        if(Text(o,"schemaVersion")!=SchemaVersion)found.Add(new("schemaVersion",$"Use {SchemaVersion}."));
        foreach(var name in new[]{"revisionId","geometryAttemptId"})
            if(!Guid.TryParse(Text(o,name),out var id)||id==Guid.Empty)found.Add(new(name,"A UUID is required."));
        foreach(var name in new[]{"sourceSha256","glbSha256"})
            if(Text(o,name) is not { } hash||!Sha.IsMatch(hash))found.Add(new(name,"A lowercase SHA-256 is required."));
        if(Text(o,"units")!="m")found.Add(new("units","Map coordinates are metres (m)."));
        if(Text(o,"upAxis")!="Y")found.Add(new("upAxis","Map coordinates are Y-up like the GLB."));
        Bounds(o["bounds"],"bounds",true,found);
        if(o["floors"] is not JsonArray floors||floors.Count is <1 or >MaxFloors)found.Add(new("floors",$"List 1-{MaxFloors} floors."));
        else
        {
            var ids=new HashSet<string>(StringComparer.Ordinal);
            for(var i=0;i<floors.Count;i++)
            {
                var path=$"floors[{i}]";
                if(floors[i] is not JsonObject floor){found.Add(new(path,"Each floor must be an object."));continue;}
                if(Text(floor,"id") is not { Length: >=1 and <=64 } id||!ids.Add(id))found.Add(new(path+".id","A unique id of 1-64 characters is required."));
                if(floor["name"] is { } name&&(name.GetValueKind()!=JsonValueKind.String||name.GetValue<string>().Length>200))found.Add(new(path+".name","Use at most 200 characters."));
                if(Number(floor["elevation"]) is not { } elevation||Math.Abs(elevation)>MaxExtentMetres)found.Add(new(path+".elevation","A finite elevation in metres is required."));
                if(floor["bounds"] is { } bounds)Bounds(bounds,path+".bounds",false,found);
            }
        }
        return found;
    }

    private static void Bounds(JsonNode? node,string path,bool required,List<Problem> found)
    {
        if(node is null){if(required)found.Add(new(path,"Bounds {min:[x,y,z],max:[x,y,z]} are required."));return;}
        if(node is not JsonObject b||Vector(b["min"]) is not { } min||Vector(b["max"]) is not { } max){found.Add(new(path,"Use {min:[x,y,z],max:[x,y,z]} with finite numbers."));return;}
        for(var i=0;i<3;i++)
            if(max[i]<min[i]||max[i]-min[i]>MaxExtentMetres||Math.Abs(min[i])>MaxExtentMetres||Math.Abs(max[i])>MaxExtentMetres)
            {found.Add(new(path,$"max must be >= min and each extent at most {MaxExtentMetres} m."));return;}
        if(max[0]<=min[0]||max[2]<=min[2])found.Add(new(path,"The plan (x, z) must have a positive area."));
    }
    private static double[]? Vector(JsonNode? node)
    {
        if(node is not JsonArray a||a.Count!=3)return null;
        var values=new double[3];
        for(var i=0;i<3;i++){if(Number(a[i]) is not { } v)return null;values[i]=v;}
        return values;
    }
    // Parsed from the JSON text so values built in code (int, decimal) and parsed values behave the same.
    private static double? Number(JsonNode? node)=>node is JsonValue value&&value.GetValueKind()==JsonValueKind.Number
        &&double.TryParse(value.ToJsonString(),System.Globalization.NumberStyles.Float,System.Globalization.CultureInfo.InvariantCulture,out var d)&&double.IsFinite(d)?d:null;
    private static string? Text(JsonObject o,string name)=>o[name] is JsonValue value&&value.GetValueKind()==JsonValueKind.String?value.GetValue<string>():null;
}
