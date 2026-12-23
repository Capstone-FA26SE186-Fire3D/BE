using System.Text.Json;
using Fire3D.API.Authorization;
using Fire3D.Application.Ifc;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
namespace Fire3D.API.Controllers;
/// <summary>Machine-only gates. Fire3D user JWTs do not authorize these operations.</summary>
[ApiController,Route("internal/processing/jobs/{jobId:guid}"),Authorize(AuthenticationSchemes=ProcessingWorkerAuthentication.SchemeName)]
[ResponseCache(NoStore=true,Location=ResponseCacheLocation.None)]
public sealed class ProcessingWorkerController(IProcessingWorkerGate gate,IOptions<ProcessingWorkerOptions> options):ControllerBase
{
    [HttpPost("claim")]
    public Task<IActionResult> Claim(Guid jobId,JsonElement input,CancellationToken ct)=>Run("Claim",jobId,input,ct);
    [HttpPost("renew")]
    public Task<IActionResult> Renew(Guid jobId,JsonElement input,CancellationToken ct)=>Run("Renew",jobId,input,ct);
    [HttpPost("outputs")]
    public Task<IActionResult> Output(Guid jobId,JsonElement input,CancellationToken ct)=>Run("Output",jobId,input,ct);
    [HttpPost("complete")]
    public Task<IActionResult> Complete(Guid jobId,JsonElement input,CancellationToken ct)=>Run("Complete",jobId,input,ct);
    [HttpPost("fail")]
    public Task<IActionResult> Fail(Guid jobId,JsonElement input,CancellationToken ct)=>Run("Fail",jobId,input,ct);
    private async Task<IActionResult> Run(string action,Guid job,JsonElement input,CancellationToken ct)
    {
        var errors=new Dictionary<string,string[]>();
        if(input.ValueKind!=JsonValueKind.Object)return Problem(statusCode:400,title:"A worker command object is required.",extensions:new Dictionary<string,object?> { ["code"]="VALIDATION_ERROR" });
        if(action=="Claim")
        {
            if(!Text(input,"eventKey",255))errors["eventKey"]=["A delivery event key is required."];
            foreach(var name in new[]{"payloadHash","inputHash"})if(!Hash(input,name))errors[name]=["A SHA-256 hash is required."];
            if(!Text(input,"toolchainVersion",100)||!options.Value.AllowedToolchains.Contains(input.GetProperty("toolchainVersion").GetString(),StringComparer.Ordinal))errors["toolchainVersion"]=["The toolchain must be explicitly allowed by this deployment."];
        }
        else
        {
            foreach(var name in new[]{"attemptId","leaseToken"})if(!input.TryGetProperty(name,out var id)||id.ValueKind!=JsonValueKind.String||!id.TryGetGuid(out var uuid)||uuid==Guid.Empty)errors[name]=["A current attempt and lease token are required."];
            if(action=="Complete"&&!Hash(input,"outputHash"))errors["outputHash"]=["Use the aggregate outputHash returned by the output gate."];
            if(action=="Fail"&&!Text(input,"reason",1000))errors["reason"]=["A failure reason of 1-1000 characters is required."];
            if(action=="Output")
            {
                if(!input.TryGetProperty("output",out var output)||output.ValueKind!=JsonValueKind.Object)errors["output"]=["An output object is required."];
                else
                {
                    foreach(var name in new[]{"artifactType","objectKey","schemaVersion","validatorVersion"})if(!Text(output,name,name=="objectKey"?1024:100))errors["output."+name]=["A nonempty bounded value is required."];
                    if(!Hash(output,"sha256Hash"))errors["output.sha256Hash"]=["A SHA-256 hash is required."];
                    if(!output.TryGetProperty("sizeBytes",out var size)||size.ValueKind!=JsonValueKind.Number||!size.TryGetInt64(out var bytes)||bytes<=0)errors["output.sizeBytes"]=["A positive size is required."];
                    if(!output.TryGetProperty("outcome",out var outcome)||outcome.ValueKind!=JsonValueKind.String||outcome.GetString() is not("Passed" or "Failed"))errors["output.outcome"]=["Use Passed or Failed."];
                    if(!output.TryGetProperty("metadata",out var metadata)||metadata.ValueKind!=JsonValueKind.Object)errors["output.metadata"]=["Metadata must be an object."];
                    if(Text(output,"artifactType",100)&&output.GetProperty("artifactType").GetString()=="unity_package" && output.TryGetProperty("metadata",out var package)&&package.ValueKind==JsonValueKind.Object)
                    {
                        foreach(var name in new[]{"buildTarget","protocolVersion","manifestSchemaVersion"}) if(!Text(package,name,100)) errors["output.metadata."+name]=["Package runtime metadata is required."];
                        if(!Text(package,"minRuntimeVersion",100)||!System.Text.RegularExpressions.Regex.IsMatch(package.GetProperty("minRuntimeVersion").GetString()!,@"^[0-9]+\.[0-9]+\.[0-9]+$"))errors["output.metadata.minRuntimeVersion"]=["Use a three-part runtime version."];
                        if(!package.TryGetProperty("requiredCapabilities",out var caps)||caps.ValueKind!=JsonValueKind.Array||caps.GetArrayLength()>100||caps.EnumerateArray().Any(x=>x.ValueKind!=JsonValueKind.String||string.IsNullOrWhiteSpace(x.GetString())||x.GetString()!.Length>100))errors["output.metadata.requiredCapabilities"]=["Use an array of supported capability names."];
                    }
                    if(!output.TryGetProperty("issues",out var issues)||issues.ValueKind!=JsonValueKind.Array||issues.GetArrayLength()>1000)errors["output.issues"]=["Issues must be an array with at most 1000 entries."];
                    else
                    {
                        var index=0;
                        foreach(var issue in issues.EnumerateArray())
                        {
                            var path=$"output.issues[{index++}]";
                            if(issue.ValueKind!=JsonValueKind.Object) { errors[path]=["Each issue must be an object."];continue; }
                            if(!Text(issue,"severity",20)||issue.GetProperty("severity").GetString() is not("Info" or "Warning" or "Error" or "Critical")) errors[path+".severity"]=["Use Info, Warning, Error or Critical."];
                            if(!Text(issue,"code",100))errors[path+".code"]=["A code of 1-100 characters is required."];
                            if(!Text(issue,"message",10000))errors[path+".message"]=["A message of 1-10000 characters is required."];
                            if(issue.TryGetProperty("details",out var details)&&details.ValueKind!=JsonValueKind.Object)errors[path+".details"]=["Details must be an object."];
                            // IFC-03: the elements an issue is about; the first is stored as the issue's ifc_guid.
                            if(issue.TryGetProperty("ifcGlobalIds",out var guids)&&(guids.ValueKind!=JsonValueKind.Array||guids.GetArrayLength()>100||guids.EnumerateArray().Any(g=>g.ValueKind!=JsonValueKind.String||!System.Text.RegularExpressions.Regex.IsMatch(g.GetString()!,"^[0-9A-Za-z_$]{22}\\z"))))
                                errors[path+".ifcGlobalIds"]=["Use up to 100 IFC GlobalIds (22 characters)."];
                        }
                    }
                }
            }
        }
        if(errors.Count>0)return Problem(statusCode:400,title:"Worker command validation failed.",extensions:new Dictionary<string,object?> { ["code"]="VALIDATION_ERROR",["errors"]=errors });
        if(action=="Output"&&EditorMetadataProblem(input.GetProperty("output")) is { } editor)return editor;
        if(action=="Output"&&PackageManifestProblem(input.GetProperty("output")) is { } manifest)return manifest;
        // BE#110: package jobs take the configured lease length on claim and renew; a worker-sent value is ignored. Geometry attempts
        // obtained through the Geometry pull lease renew with GeometryLeaseSeconds; push Geometry attempts keep 60 s (decided in SQL).
        if(action is "Claim" or "Renew")
        {
            var command=System.Text.Json.Nodes.JsonNode.Parse(input.GetRawText())!.AsObject();
            command["leaseSeconds"]=options.Value.PackageLeaseSeconds;
            command["geometryLeaseSeconds"]=options.Value.GeometryLeaseSeconds;
            input=JsonSerializer.SerializeToElement(command);
        }
        var storage=HttpContext?.RequestServices?.GetService(typeof(IPackageStorage)) as IPackageStorage;
        if(action=="Complete"&&storage is not null&&await gate.ContextAsync(input.GetProperty("attemptId").GetGuid(),input.GetProperty("leaseToken").GetGuid(),ct) is { } context
            &&(await PackageWorkerResponses.VerifyAsync(context,storage,ct)??await PackageWorkerResponses.VerifyGeometryAsync(context,storage,ct)) is { } problem)
            return Problem(statusCode:problem.Status,title:problem.Message,extensions:new Dictionary<string,object?> { ["code"]=problem.Code });
        var result=await gate.ExecuteAsync(action,job,input,ct);
        if(!result.IsSuccess)return Problem(statusCode:result.Error!.Status,title:result.Error.Message,extensions:new Dictionary<string,object?> { ["code"]=result.Error.Code });
        // Package claims carry signed input URLs instead of object keys; push Geometry claims keep sourceKey (internal context removed).
        return Ok(action=="Claim"&&storage is not null?await PackageWorkerResponses.PresentAsync(result.Value,storage,ct):result.Value);
    }
    /// <summary>A fet3d.package/1 manifest output must list its files and floors correctly (BE#110).</summary>
    private ObjectResult? PackageManifestProblem(JsonElement output)
    {
        if(output.GetProperty("artifactType").GetString()!="manifest"||output.GetProperty("schemaVersion").GetString()!=PackageManifest.SchemaVersion)return null;
        var found=PackageManifest.Validate(System.Text.Json.Nodes.JsonNode.Parse(output.GetProperty("metadata").GetRawText()),null);
        return found.Count==0?null:Problem(statusCode:422,title:"The manifest does not satisfy fet3d.package/1.",
            extensions:new Dictionary<string,object?> { ["code"]="PACKAGE_MANIFEST_INVALID",["errors"]=found.GroupBy(x=>x.Path).ToDictionary(x=>x.Key,x=>x.Select(y=>y.Message).ToArray()) });
    }
    /// <summary>
    /// Geometry preview metadata that declares a schemaVersion must satisfy that editor contract before acceptance.
    /// Metadata without schemaVersion is accepted as legacy and is reported ReprocessRequired by editor reads.
    /// </summary>
    private ObjectResult? EditorMetadataProblem(JsonElement output)
    {
        if(output.GetProperty("artifactType").GetString()==Fire3D.Application.Scenarios.FloorMapContract.ArtifactType)return FloorMapProblem(output);
        if(output.GetProperty("artifactType").GetString()=="building_metadata")
        {
            // IFC-04: detected equipment and spaces; the backend serves the interactables, so the shape is checked before acceptance.
            var building=System.Text.Json.Nodes.JsonNode.Parse(output.GetProperty("metadata").GetRawText());
            if(BuildingMetadataValidator.DeclaredVersion(building) is { } declared && declared!=BuildingMetadataValidator.SchemaVersion)
                return Problem(statusCode:422,title:"Building metadata schemaVersion is not supported.",extensions:new Dictionary<string,object?> { ["code"]="BUILDING_METADATA_VERSION_UNSUPPORTED" });
            var found=BuildingMetadataValidator.Validate(building);
            return found.Count==0?null:Problem(statusCode:422,title:"Building metadata does not satisfy fet3d.building/1.",
                extensions:new Dictionary<string,object?> { ["code"]="BUILDING_METADATA_INVALID",["issues"]=found });
        }
        if(output.GetProperty("artifactType").GetString()!="preview_glb")return null;
        var metadata=System.Text.Json.Nodes.JsonNode.Parse(output.GetProperty("metadata").GetRawText());
        var version=Fire3D.Application.Editor.EditorContract.DeclaredVersion(metadata);
        if(version is null)return null;
        if(!Fire3D.Application.Editor.EditorContract.IsSupported(version))
            return Problem(statusCode:422,title:"Geometry metadata schemaVersion is not supported.",extensions:new Dictionary<string,object?> { ["code"]="EDITOR_SCHEMA_VERSION_UNSUPPORTED" });
        var issues=Fire3D.Application.Editor.GeometryMetadataValidator.Validate(metadata);
        return issues.Count==0?null:Problem(statusCode:422,title:"Geometry metadata does not satisfy the editor contract.",
            extensions:new Dictionary<string,object?> { ["code"]="EDITOR_SCHEMA_INVALID",["issues"]=issues });
    }
    /// <summary>
    /// BE#259 / Unity#180: the optional 2D floor map (artifactType floor_map, fet3d.map2d/1, FE#325 web preview). It is isolated from the GLB and
    /// metadata: one Failed output or blocking issue fails the whole Geometry run, so a map that could not be exported is omitted,
    /// never registered as Failed. The header is checked here; revision, attempt and hashes again when the organization reads it.
    /// </summary>
    private ObjectResult? FloorMapProblem(JsonElement output)
    {
        if(output.GetProperty("outcome").GetString()!="Passed"||output.GetProperty("issues").EnumerateArray().Any(i=>i.GetProperty("severity").GetString() is "Error" or "Critical"))
            return Problem(statusCode:422,title:"Do not register a failed 2D floor map; omit the floor_map output so the Geometry result stays usable.",
                extensions:new Dictionary<string,object?> { ["code"]="FLOOR_MAP_OUTCOME_INVALID" });
        var errors=Fire3D.Application.Scenarios.FloorMapContract.Validate(System.Text.Json.Nodes.JsonNode.Parse(output.GetProperty("metadata").GetRawText()))
            .GroupBy(x=>"output.metadata."+x.Path).ToDictionary(x=>x.Key,x=>x.Select(y=>y.Message).ToArray());
        if(output.GetProperty("schemaVersion").GetString()!=Fire3D.Application.Scenarios.FloorMapContract.SchemaVersion)errors["output.schemaVersion"]=[$"Use {Fire3D.Application.Scenarios.FloorMapContract.SchemaVersion}."];
        if(output.GetProperty("sizeBytes").GetInt64()>Fire3D.Application.Scenarios.FloorMapContract.MaxBytes)errors["output.sizeBytes"]=["The 2D floor map must be at most 96 MiB."];
        return errors.Count==0?null:Problem(statusCode:422,title:"The 2D floor map does not satisfy fet3d.map2d/1.",
            extensions:new Dictionary<string,object?> { ["code"]="FLOOR_MAP_INVALID",["errors"]=errors });
    }
    private static bool Text(JsonElement input,string name,int max)=>input.TryGetProperty(name,out var value)&&value.ValueKind==JsonValueKind.String&&value.GetString() is { Length: > 0 } text&&text.Length<=max&&!string.IsNullOrWhiteSpace(text)&&!text.Any(char.IsControl);
    private static bool Hash(JsonElement input,string name)=>Text(input,name,64)&&input.GetProperty(name).GetString() is { Length:64 } hash&&hash.All(char.IsAsciiHexDigit);
}
