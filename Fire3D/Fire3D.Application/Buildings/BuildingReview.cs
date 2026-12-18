using System.Text.Json;
using Fire3D.Application.Authentication;

namespace Fire3D.Application.Buildings;

public sealed record BuildingCategoryRequest(string Label, bool IsActive, string RuleKey);
public sealed record FacilityConfirmationRequest(Guid SourceRevisionId, Guid? SourceAttemptId, string Reason);

public interface IBuildingReviewStore
{
    Task<AuthResult<JsonElement>> ExecuteAsync(string action, Guid actor, Guid? family, Guid? building, object input,
        string? key, long? expected, CancellationToken ct);
}
