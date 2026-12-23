using System.Text.Json;
using Fire3D.Application.Authentication;
using Fire3D.Application.Scenarios;
using Fire3D.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Fire3D.Infrastructure.Scenarios;

/// <summary>BE#259 / FE#325: scenario_web_preview_gate (read only, OrganizationUser of the Building's organization).</summary>
public sealed class ScenarioFloorMapStore(Fire3DDbContext db):IScenarioFloorMapStore
{
    public async Task<AuthResult<JsonElement>> ReadAsync(Guid actor,Guid family,Guid scenarioVersion,CancellationToken ct)
    {
        await db.Database.OpenConnectionAsync(ct);
        await using var command=new NpgsqlCommand("SELECT scenario_web_preview_gate(@actor,@family,@version)::text",(NpgsqlConnection)db.Database.GetDbConnection());
        command.Parameters.AddWithValue("actor",actor);command.Parameters.AddWithValue("family",family);command.Parameters.AddWithValue("version",scenarioVersion);
        using var document=JsonDocument.Parse((string)(await command.ExecuteScalarAsync(ct))!);
        var value=document.RootElement;var code=value.GetProperty("code").GetString()!;
        if(code=="OK")return AuthResult<JsonElement>.Ok(value.GetProperty("result").Clone());
        var errors=value.TryGetProperty("errors",out var fields)?fields.Deserialize<Dictionary<string,string[]>>():null;
        return AuthResult<JsonElement>.Fail(code,code switch
        {
            "UNAUTHORIZED"=>"The session is no longer valid.",
            "FORBIDDEN"=>"Only an OrganizationUser of the Building's organization can open the 2D preview.",
            "NOT_FOUND"=>"The scenario version was not found.",
            "SCENARIO_VERSION_NOT_SAVED"=>"Save a scenario version (snapshot) before opening the 2D preview.",
            "FLOOR_MAP_NOT_AVAILABLE"=>"No 2D map for this saved version (no map in the accepted Geometry result, or the version uses another Geometry result); the 3D package flow is not affected.",
            "FLOOR_MAP_INVALID"=>"The 2D map does not match this IFC revision, Geometry result or schema.",
            _=>"The 2D map cannot be read."
        },value.GetProperty("status").GetInt32(),errors);
    }
}
