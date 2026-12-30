using System.Text.Json;
using System.Text.Json.Serialization;
using Fire3D.Application.Editor;
using Fire3D.Application.Scenarios.Commands.ValidateScenarioDraft;

namespace Fire3D.Application.Ai;

/// <summary>Only IDs and explicit, single-use editor overrides. Facts come from the database.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record OrganizationContext(int Version, Guid BuildingId, Guid? ScenarioId = null,
    Guid? DraftId = null, string? DraftEtag = null, Guid? RevisionId = null, Guid? InfrastructureId = null,
    Dictionary<string, JsonElement>? Changes = null)
{
    public void Validate(List<ScenarioDraftValidationIssue> issues, Guid? building, Guid? revision, Guid? infrastructure)
    {
        void Invalid(string field) => issues.Add(new("FIELD_INVALID", "$.context." + field, "Invalid building context."));
        if (Version != 1) Invalid("version");
        if (BuildingId == Guid.Empty || building.HasValue && BuildingId != building) Invalid("buildingId");
        if (ScenarioId == Guid.Empty) Invalid("scenarioId");
        if (InfrastructureId == Guid.Empty || infrastructure.HasValue && InfrastructureId != infrastructure) Invalid("infrastructureId");
        if (RevisionId == Guid.Empty || revision.HasValue && RevisionId != revision) Invalid("revisionId");
        if (DraftId.HasValue || DraftEtag != null)
        {
            if (DraftId is null || DraftId == Guid.Empty || ScenarioId is null || RevisionId is null)
                Invalid("draftId");
            if (DraftEtag is not { Length: >= 3 and <= 21 } tag || tag[0] != '"' || tag[^1] != '"' ||
                !long.TryParse(tag[1..^1], out var number) || number < 1 || tag != $"\"{number}\"")
                Invalid("draftEtag");
        }

        if (Changes == null) return;
        if (DraftId is null || Changes.Count is < 1 or > 6) Invalid("changes");
        foreach (var (field, value) in Changes)
        {
            var text = value.ValueKind == JsonValueKind.String ? value.GetString() : null;
            var valid = field switch
            {
                "audience" => ScenarioStateV1Validator.Audiences.Contains(text),
                "workingHours" => ScenarioStateV1Validator.WorkingHoursValues.Contains(text),
                "assumption.peoplePresent" => value.ValueKind == JsonValueKind.Number &&
                    value.TryGetInt32(out var count) && count is >= 0 and <= 100_000,
                "assumption.time" or "assumption.location" or "assumption.cause" =>
                    !string.IsNullOrWhiteSpace(text) && text.Length <= (field == "assumption.time" ? 100 : 500) &&
                    !text.Any(char.IsControl),
                _ => false
            };
            if (!valid) Invalid("changes");
        }
    }
}

/// <summary>One explicit, non-recursive reference. Empty means no history lookup.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record OrganizationHistory(int Version, Guid[]? RequestIds, int MaxTokens = 500)
{
    [JsonIgnore]
    public bool IsValid => Version == 1 && MaxTokens is >= 1 and <= 500 &&
        (RequestIds is { Length: 0 } || RequestIds is [var id] && id != Guid.Empty);
}
