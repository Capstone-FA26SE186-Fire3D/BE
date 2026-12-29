using System.Text.Json;
using Fire3D.API.Authorization;
using Fire3D.API.OpenApi;
using Fire3D.Application.Authentication;
using Fire3D.Application.Buildings;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Fire3D.API.Controllers;

[ApiController]
[Authorize(Roles = "OrganizationUser,PlatformAdmin")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class BuildingReviewController(IBuildingReviewStore store) : ControllerBase
{
    [HttpGet("/api/building-categories")]
    [ProducesResponseType<JsonElement>(200)]
    public Task<IActionResult> Categories(CancellationToken ct) => Run("Categories", null, new { }, null, null, ct);

    [HttpGet("/api/admin/building-categories")]
    [Authorize(Roles = "PlatformAdmin")]
    [ProducesResponseType<AdminCategoryCatalog>(200)]
    public Task<IActionResult> AdminCategories(CancellationToken ct) => Run("AdminCategories", null, new { }, null, null, ct);

    /// <summary>Submit a hidden category for review. Calculation is FloorsOrArea or AreaOnly.</summary>
    [HttpPost("/api/admin/building-categories")]
    [Authorize(Roles = "PlatformAdmin")]
    [ProducesResponseType<JsonElement>(201)]
    [ProducesResponseType<ProblemDetails>(400)]
    [ProducesResponseType<ProblemDetails>(409)]
    [ProducesResponseType<ProblemDetails>(422)]
    [ResponseHeader("ETag")]
    public Task<IActionResult> CreateCategory(CreateCategoryRequest request,
        [FromHeader(Name = "Idempotency-Key"), RequiredRequestHeader] string? key, CancellationToken ct) =>
        Submit("CreateCategory", request, request.Legal, key, null, ct);

    /// <summary>Submit replacement rules. Current rules remain in force pending approval and effective date.</summary>
    [HttpPost("/api/admin/building-categories/{code}/versions")]
    [Authorize(Roles = "PlatformAdmin")]
    [ProducesResponseType<JsonElement>(201)]
    [ProducesResponseType<ProblemDetails>(400)]
    [ProducesResponseType<ProblemDetails>(404)]
    [ProducesResponseType<ProblemDetails>(409)]
    [ProducesResponseType<ProblemDetails>(412)]
    [ProducesResponseType<ProblemDetails>(422)]
    [ProducesResponseType<ProblemDetails>(428)]
    [ResponseHeader("ETag")]
    public Task<IActionResult> SubmitCategory(string code, CategoryRulesRequest request,
        [FromHeader(Name = "If-Match"), RequiredRequestHeader] string? ifMatch,
        [FromHeader(Name = "Idempotency-Key"), RequiredRequestHeader] string? key, CancellationToken ct) =>
        Submit("SubmitCategory", new { code, request.Calculation, request.Group1, request.Group2, request.Legal, request.ScopeNote },
            request.Legal, key, ifMatch, ct);

    private Task<IActionResult> Submit(string action, object body, CategoryLegal? legal, string? key, string? tag, CancellationToken ct)
    {
        if (!Uri.TryCreate(legal?.SourceUrl, UriKind.Absolute, out var url) || url.Scheme != Uri.UriSchemeHttps || url.UserInfo.Length != 0)
            return Task.FromResult<IActionResult>(Failure(new AuthError("VALIDATION_ERROR", "Invalid source URL.", 422,
                new Dictionary<string, string[]> { ["legal.sourceUrl"] = ["Provide an HTTPS link to the source document."] })));
        return Run(action, null, body, key, tag, ct);
    }

    /// <summary>Rename, enable or hide an existing category. This route cannot create categories.</summary>
    [HttpPut("/api/admin/building-categories/{code}")]
    [Authorize(Roles = "PlatformAdmin")]
    [ProducesResponseType<JsonElement>(200)]
    [ProducesResponseType<ProblemDetails>(404)]
    [ProducesResponseType<ProblemDetails>(409)]
    [ProducesResponseType<ProblemDetails>(412)]
    [ProducesResponseType<ProblemDetails>(422)]
    [ProducesResponseType<ProblemDetails>(428)]
    public Task<IActionResult> Category(string code, BuildingCategoryRequest request,
        [FromHeader(Name = "If-Match"), RequiredRequestHeader] string? ifMatch, CancellationToken ct) =>
        Run("PutCategory", null, new { code, request.Label, request.IsActive, request.RuleKey }, null, ifMatch, ct);

    /// <summary>Read both pinned template version IDs and the current category ETag.</summary>
    [HttpGet("/api/admin/building-categories/{code}/templates")]
    [Authorize(Roles = "PlatformAdmin")]
    [ProducesResponseType<JsonElement>(200)]
    [ProducesResponseType<ProblemDetails>(404)]
    [ResponseHeader("ETag")]
    public Task<IActionResult> Templates(string code, CancellationToken ct) =>
        Run("GetTemplates", null, new { code }, null, null, ct);

    /// <summary>Legacy slots only. After cutover returns 409 TEMPLATE_LINKING_AUTOMATIC.</summary>
    [HttpPut("/api/admin/building-categories/{code}/templates")]
    [ProducesResponseType<ProblemDetails>(409)]
    [Authorize(Roles = "PlatformAdmin")]
    [ProducesResponseType<JsonElement>(200)]
    [ProducesResponseType<ProblemDetails>(404)]
    [ProducesResponseType<ProblemDetails>(412)]
    [ProducesResponseType<ProblemDetails>(422)]
    [ProducesResponseType<ProblemDetails>(428)]
    [ResponseHeader("ETag")]
    public Task<IActionResult> Templates(string code, CategoryTemplatesRequest request,
        [FromHeader(Name = "If-Match"), RequiredRequestHeader] string? ifMatch, CancellationToken ct) =>
        Run("PutTemplates", null, new { code, request.InHoursTemplateVersionId, request.OffHoursTemplateVersionId }, null, ifMatch, ct);

    [HttpGet("/api/address-catalog/provinces")]
    [ProducesResponseType<JsonElement>(200)]
    public Task<IActionResult> Provinces(CancellationToken ct) => Run("Provinces", null, new { }, null, null, ct);

    [HttpGet("/api/address-catalog/wards")]
    [ProducesResponseType<JsonElement>(200)]
    [ProducesResponseType<ProblemDetails>(400)]
    public Task<IActionResult> Wards([FromQuery] string? provinceCode, CancellationToken ct) => Run("Wards", null, new { provinceCode }, null, null, ct);

    [HttpGet("/api/buildings/{id:guid}/facility-confirmations")]
    [ProducesResponseType<JsonElement>(200)]
    [ProducesResponseType<ProblemDetails>(404)]
    [ResponseHeader("ETag")]
    public Task<IActionResult> Confirmation(Guid id, [FromQuery] Guid revisionId, CancellationToken ct) =>
        Run("GetConfirmation", id, new { sourceRevisionId = revisionId }, null, null, ct);

    /// <summary>Records an immutable comparison of the declaration and accepted worker result, bound to this revision and attempt.</summary>
    [HttpPost("/api/buildings/{id:guid}/facility-confirmations")]
    [ProducesResponseType<JsonElement>(200)]
    [ProducesResponseType<ProblemDetails>(400)]
    [ProducesResponseType<ProblemDetails>(404)]
    [ProducesResponseType<ProblemDetails>(409)]
    [ProducesResponseType<ProblemDetails>(412)]
    [ProducesResponseType<ProblemDetails>(422)]
    [ProducesResponseType<ProblemDetails>(428)]
    [ResponseHeader("ETag")]
    public Task<IActionResult> Confirm(Guid id, FacilityConfirmationRequest request,
        [FromHeader(Name = "If-Match"), RequiredRequestHeader] string? ifMatch,
        [FromHeader(Name = "Idempotency-Key"), RequiredRequestHeader] string? key, CancellationToken ct)
    {
        // PostgreSQL jsonb cannot represent NUL, so reject it before parameter binding.
        // Other reason validation remains authoritative inside the transactional gate.
        if (request.Reason?.Contains('\0') == true)
            return Task.FromResult<IActionResult>(Failure(new AuthError("VALIDATION_ERROR",
                "Ghi chú chứa ký tự không được hỗ trợ.", 422,
                new Dictionary<string, string[]> { ["reason"] = ["Ghi chú không được chứa ký tự NUL."] })));
        return Run("Confirm", id, request, key, ifMatch, ct);
    }

    private async Task<IActionResult> Run(string action, Guid? building, object input, string? key, string? tag, CancellationToken ct)
    {
        long? expected = null;
        if (action is "Confirm" or "PutCategory" or "SubmitCategory" or "PutTemplates")
        {
            if (string.IsNullOrWhiteSpace(tag)) return Failure("PRECONDITION_REQUIRED", "Send the ETag in If-Match.", 428);
            // Legacy clients may still send "0" for an absent code. The gate returns 404.
            if (action == "PutCategory" && tag == "\"0\"") expected = 0;
            else if (BuildingEtag.TryParse(tag, out var parsed)) expected = parsed;
            else return Failure("VALIDATION_ERROR", "If-Match must be a quoted version.", 400);
        }
        // PostgreSQL jsonb cannot store U+0000. Report the original form
        // path rather than letting a malformed text field fail at the DB.
        if (action is "PutCategory" or "CreateCategory" or "SubmitCategory")
        {
            var obj = JsonSerializer.SerializeToElement(input, JsonSerializerOptions.Web);
            foreach (var path in new[] { "label", "ruleKey", "scopeNote", "legal.document", "legal.section", "legal.effectiveDate", "legal.sourceUrl" })
            {
                var field = obj;
                foreach (var part in path.Split('.'))
                    if (field.ValueKind != JsonValueKind.Object || !field.TryGetProperty(part, out field)) break;
                if (field.ValueKind == JsonValueKind.String && field.GetString()!.Contains('\0'))
                    return Failure(new AuthError("VALIDATION_ERROR", "Unsupported character.", 422,
                        new Dictionary<string, string[]> { [path] = ["Remove the NUL character."] }));
            }
        }
        var result = await store.ExecuteAsync(action, User.GetActorId(), User.GetSessionFamilyId(), building, input, key, expected, ct);
        if (!result.IsSuccess) return Failure(result.Error!);
        if (result.Value.TryGetProperty("etag", out var etag)) Response.Headers.ETag = etag.GetString();
        return action is "CreateCategory" or "SubmitCategory" ? StatusCode(201, result.Value) : Ok(result.Value);
    }

    private ObjectResult Failure(AuthError error) => Problem(statusCode: error.Status, title: error.Message,
        extensions: new Dictionary<string, object?> { ["code"] = error.Code, ["errors"] = error.Errors });
    private ObjectResult Failure(string code, string message, int status) => Failure(new AuthError(code, message, status));
}
