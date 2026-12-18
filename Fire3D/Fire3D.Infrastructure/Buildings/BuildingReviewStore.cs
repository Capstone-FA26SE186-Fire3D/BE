using System.Text.Json;
using Fire3D.Application.Authentication;
using Fire3D.Application.Buildings;
using Fire3D.Infrastructure.Persistence;

namespace Fire3D.Infrastructure.Buildings;

public sealed class BuildingReviewStore(Fire3DDbContext db) : IBuildingReviewStore
{
    public Task<AuthResult<JsonElement>> ExecuteAsync(string action, Guid actor, Guid? family, Guid? building, object input,
        string? key, long? expected, CancellationToken ct) =>
        JsonCommandGate.Execute(db, "building_review3_gate", action, actor, family, building, input, key, expected, ct);
}
