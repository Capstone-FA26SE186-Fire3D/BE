using System.Text.Json;
using Fire3D.Application.Authentication;

namespace Fire3D.Application.Buildings;

public sealed record BuildingCategoryRequest(string Label, bool IsActive, string? RuleKey);
public sealed record CategoryThreshold(decimal? Floors, decimal? AreaSquareMeters);
public sealed record CategoryLegal(string? Document, string? Section, string? EffectiveDate, string? SourceUrl);
public sealed record CategoryRulesRequest(string? Calculation, CategoryThreshold? Group1, CategoryThreshold? Group2,
    CategoryLegal? Legal, string? ScopeNote);
public sealed record CreateCategoryRequest(string? Label, string? Calculation, CategoryThreshold? Group1, CategoryThreshold? Group2,
    CategoryLegal? Legal, string? ScopeNote);
public sealed record CategoryTemplatesRequest(Guid? InHoursTemplateVersionId, Guid? OffHoursTemplateVersionId);
public sealed record TemplateCounts(long InHours, long OffHours);
public sealed record AdminCategoryVersion(Guid VersionId, int Number, string Status, CategoryRulesRequest Rules,
    DateTimeOffset SubmittedAt, string SubmittedLabel, Guid? SubmittedBy, DateTimeOffset? DecidedAt,
    Guid? DecidedBy, string? DecidedByName, string? Reason, bool Baseline);
public sealed record AdminCategoryView(string Code, string Label, string? RuleKey, bool IsActive,
    long Version, string Etag, string? ScopeNote, string? Calculation,
    AdminCategoryVersion? Approved, AdminCategoryVersion? Latest, string[] ActivationBlockers,
    TemplateCounts? TemplateCounts = null);
public sealed record AdminCategoryCatalog(AdminCategoryView[] Items, bool SupportsReview,
    string[] AllowedRuleKeys, bool SupportsTemplateCategories = false);
public sealed record FacilityConfirmationRequest(Guid SourceRevisionId, Guid? SourceAttemptId, string Reason);

public interface IBuildingReviewStore
{
    Task<AuthResult<JsonElement>> ExecuteAsync(string action, Guid actor, Guid? family, Guid? building, object input,
        string? key, long? expected, CancellationToken ct);
}
