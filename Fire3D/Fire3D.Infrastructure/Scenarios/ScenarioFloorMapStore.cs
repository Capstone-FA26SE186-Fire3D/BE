using System.Text.Json;
using Fire3D.Application.Authentication;
using Fire3D.Application.Scenarios;
using Fire3D.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Fire3D.Infrastructure.Scenarios;

/// <summary>BE#259: scenario_floor_map_gate (read only, OrganizationUser of the Building's organization).</summary>
public sealed class ScenarioFloorMapStore(Fire3DDbContext db):IScenarioFloorMapStore
{
    public async Task<AuthResult<JsonElement>> ReadAsync(Guid actor,Guid family,Guid scenarioVersion,CancellationToken ct)
    {
        await db.Database.OpenConnectionAsync(ct);
        await using var command=new NpgsqlCommand("SELECT scenario_floor_map_gate(@actor,@family,@version)::text",(NpgsqlConnection)db.Database.GetDbConnection());
        command.Parameters.AddWithValue("actor",actor);command.Parameters.AddWithValue("family",family);command.Parameters.AddWithValue("version",scenarioVersion);
        using var document=JsonDocument.Parse((string)(await command.ExecuteScalarAsync(ct))!);
        var value=document.RootElement;var code=value.GetProperty("code").GetString()!;
        if(code=="OK")return AuthResult<JsonElement>.Ok(value.GetProperty("result").Clone());
        var errors=value.TryGetProperty("errors",out var fields)?fields.Deserialize<Dictionary<string,string[]>>():null;
        return AuthResult<JsonElement>.Fail(code,code switch
        {
            "UNAUTHORIZED"=>"The session is no longer valid.",
            "FORBIDDEN"=>"Only an OrganizationUser of the Building's organization can open the 2D floor map.",
            "NOT_FOUND"=>"The scenario version was not found.",
            "SCENARIO_VERSION_NOT_SAVED"=>"Save a scenario version (snapshot) before opening the 2D floor map.",
            "FLOOR_MAP_NOT_AVAILABLE"=>"The IFC revision of this version has no 2D floor map; the 3D package flow is not affected.",
            "FLOOR_MAP_INVALID"=>"The 2D floor map does not match this IFC revision, Geometry result or schema.",
            _=>"The 2D floor map cannot be read."
        },value.GetProperty("status").GetInt32(),errors);
    }
}
