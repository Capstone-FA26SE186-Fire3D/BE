using System.Globalization;
using System.Text.Json;
using Fire3D.API.Authorization;
using Fire3D.Application.Authentication;
using Fire3D.Application.Content;
using Fire3D.Application.Scenarios.Queries.GetRuntimeCatalog;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Fire3D.API.Controllers;

/// <summary>
/// Learn: public reads only return Published posts and their published version; Hidden returns 410 and never content; Deleted and
/// Unpublished 404. PlatformAdmin manages drafts and the post lifecycle; Trainees bookmark. Every lifecycle change writes audit
/// and a PlatformCacheInvalidation outbox event in the same transaction.
/// </summary>
[ApiController]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class LearnController(IContentGates gates) : ContentControllerBase
{
    [AllowAnonymous, HttpGet("api/learn/situations")]
    [ProducesResponseType<List<LearnSituationView>>(200)]
    public async Task<IActionResult> Situations(CancellationToken ct) => Reply(await gates.LearnPublicAsync("Situations", null, null, new { }, ct));

    /// <summary>Published Learn posts, newest first (publishedAt desc, then id); filters apply before paging and to total.</summary>
    /// <remarks>
    /// search: 2-100 characters after trimming, matched anywhere in title or summary, ignoring case and Vietnamese diacritics
    /// ("chay" finds "Cháy", "duong" finds "đường"). situation: repeat the parameter for up to 10 active situation slugs; a post
    /// matches if it has any of them (OR). kind: repeat for Article, Tip or Video (OR, case-insensitive). search, situation and
    /// kind combine with AND. Hidden, Draft, Unpublished and Deleted posts never appear and are never counted.
    /// Invalid values return 400 VALIDATION_ERROR with field errors. page >= 1, pageSize 1-100 (default 20).
    /// </remarks>
    [AllowAnonymous, HttpGet("api/learn/posts")]
    [ProducesResponseType<LearnPostPage>(200)]
    [ProducesResponseType<ProblemDetails>(400)]
    public async Task<IActionResult> Posts([FromQuery] string? search, [FromQuery] string[]? situation, [FromQuery] string[]? kind,
        [FromQuery] int page = 1, [FromQuery] int pageSize = 20, CancellationToken ct = default)
    {
        var (errors, kinds) = LearnFilters(ref search, kind);
        var situations = (situation ?? []).Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x.Trim()).Distinct(StringComparer.Ordinal).ToArray();
        if (situations.Length > 10 || situations.Any(x => x.Length > 120)) errors["situation"] = ["Use at most 10 situation slugs of up to 120 characters."];
        return InvalidFilters(errors) ?? Paging(page, pageSize) ?? Reply(await gates.LearnPublicAsync("Posts", null, null, new { search, situations, kinds, page, pageSize }, ct));
    }

    private static readonly string[] LearnKinds = ["Article", "Tip", "Video"];

    // search trimmed to 2-100 characters; kind values folded to Article, Tip or Video (case-insensitive, duplicates dropped).
    private static (Dictionary<string, string[]> Errors, List<string> Kinds) LearnFilters(ref string? search, string[]? kind)
    {
        var errors = new Dictionary<string, string[]>();
        search = string.IsNullOrWhiteSpace(search) ? null : search.Trim();
        if (search is { Length: < 2 or > 100 }) errors["search"] = ["search must be 2-100 characters after trimming."];
        var kinds = new List<string>();
        foreach (var value in (kind ?? []).Where(x => !string.IsNullOrWhiteSpace(x)))
            if (LearnKinds.FirstOrDefault(x => x.Equals(value.Trim(), StringComparison.OrdinalIgnoreCase)) is { } known) { if (!kinds.Contains(known)) kinds.Add(known); }
            else errors["kind"] = ["kind must be Article, Tip or Video."];
        return (errors, kinds);
    }

    private ObjectResult? InvalidFilters(Dictionary<string, string[]> errors) => errors.Count == 0 ? null
        : Problem(statusCode: 400, title: "Learn filters are invalid.", detail: "Kiểm tra các trường được liệt kê.",
            extensions: new Dictionary<string, object?> { ["code"] = "VALIDATION_ERROR", ["errors"] = errors });

    [AllowAnonymous, HttpGet("api/learn/posts/{slug}")]
    [ProducesResponseType<LearnPostView>(200)]
    [ProducesResponseType<ProblemDetails>(404)]
    [ProducesResponseType<ProblemDetails>(410)]
    public async Task<IActionResult> Post(string slug, CancellationToken ct) => Reply(await gates.LearnPublicAsync("Post", null, null, new { slug }, ct));

    /// <summary>Bookmarks of the signed-in Trainee, newest first (bookmarkedAt desc, then postId); filters apply before paging and to total.</summary>
    /// <remarks>
    /// kind (repeat for Article, Tip or Video, OR, case-insensitive) and search (2-100 characters after trimming, title or summary,
    /// ignoring case and Vietnamese diacritics) work as on GET /api/learn/posts and combine with AND. Bookmarks of posts that are no
    /// longer public are listed as available=false without kind or content, and only when neither kind nor search is given.
    /// counts covers every bookmark of the Trainee whatever the filters and page: Article, Tip and Video count available
    /// bookmarks, unavailable the rest. Invalid values return 400 VALIDATION_ERROR with field errors. page >= 1, pageSize 1-100 (default 20).
    /// </remarks>
    [Authorize(Roles = "Trainee"), HttpGet("api/learn/bookmarks")]
    [ProducesResponseType<LearnBookmarkPage>(200)]
    [ProducesResponseType<ProblemDetails>(400)]
    public async Task<IActionResult> Bookmarks([FromQuery] string[]? kind, [FromQuery] string? search,
        [FromQuery] int page = 1, [FromQuery] int pageSize = 20, CancellationToken ct = default)
    {
        var (errors, kinds) = LearnFilters(ref search, kind);
        return InvalidFilters(errors) ?? Paging(page, pageSize)
            ?? Reply(await gates.LearnPublicAsync("Bookmarks", User.GetActorId(), User.GetSessionFamilyId(), new { search, kinds, page, pageSize }, ct));
    }

    [Authorize(Roles = "Trainee"), HttpPut("api/learn/bookmarks/{postId:guid}")]
    [ProducesResponseType<LearnBookmarkState>(200)]
    [ProducesResponseType<ProblemDetails>(404)]
    public async Task<IActionResult> Bookmark(Guid postId, CancellationToken ct) =>
        Reply(await gates.LearnPublicAsync("Bookmark", User.GetActorId(), User.GetSessionFamilyId(), new { postId }, ct));

    /// <summary>Whether the signed-in Trainee bookmarked this post, without loading every bookmark.</summary>
    [Authorize(Roles = "Trainee"), HttpGet("api/learn/bookmarks/{postId:guid}")]
    [ProducesResponseType<LearnBookmarkState>(200)]
    [ProducesResponseType<ProblemDetails>(401)]
    [ProducesResponseType<ProblemDetails>(403)]
    public async Task<IActionResult> BookmarkState(Guid postId, CancellationToken ct) =>
        Reply(await gates.LearnPublicAsync("BookmarkState", User.GetActorId(), User.GetSessionFamilyId(), new { postId }, ct));

    [Authorize(Roles = "Trainee"), HttpDelete("api/learn/bookmarks/{postId:guid}")]
    [ProducesResponseType<LearnBookmarkState>(200)]
    public async Task<IActionResult> Unbookmark(Guid postId, CancellationToken ct) =>
        Reply(await gates.LearnPublicAsync("Unbookmark", User.GetActorId(), User.GetSessionFamilyId(), new { postId }, ct));

    /// <summary>Every post, newest change first. Each row names the post by its latest version (title, kind, id, number, status), also for
    /// Unpublished and Deleted posts; the public title is publishedVersion.title.</summary>
    [Authorize(Policy = AuthorizationPolicies.PlatformAdministration), HttpGet("api/admin/learn/posts")]
    [ProducesResponseType<LearnPostAdminPage>(200)]
    public async Task<IActionResult> AdminPosts([FromQuery] string? status, [FromQuery] int page = 1, [FromQuery] int pageSize = 20, CancellationToken ct = default) =>
        Paging(page, pageSize) ?? Reply(await gates.LearnAdminAsync("List", Actor, Family, Guid.Empty, new { status, page, pageSize }, null, null, ct));

    [Authorize(Policy = AuthorizationPolicies.PlatformAdministration), HttpGet("api/admin/learn/posts/{id:guid}")]
    [ProducesResponseType<LearnPostView>(200)]
    [ProducesResponseType<ProblemDetails>(404)]
    [OpenApi.ResponseHeader("ETag")]
    public async Task<IActionResult> AdminPost(Guid id, CancellationToken ct) => WithETag(await gates.LearnAdminAsync("Get", Actor, Family, id, new { }, null, null, ct));

    /// <summary>Creates a post with its first Draft version; publish=true publishes it atomically. Idempotency-Key required.</summary>
    [Authorize(Policy = AuthorizationPolicies.PlatformAdministration), HttpPost("api/admin/learn/posts")]
    [ProducesResponseType<LearnPostView>(201)]
    [ProducesResponseType<ProblemDetails>(409)]
    [ProducesResponseType<ProblemDetails>(422)]
    public async Task<IActionResult> CreatePost(CreateLearnPostRequest request, [FromHeader(Name = "Idempotency-Key"), OpenApi.RequiredRequestHeader] string? key, CancellationToken ct)
    {
        var (issues, content) = LearnContent.Normalize(request.Version);
        if (content is null) return Invalid(issues);
        var result = await gates.LearnAdminAsync("CreatePost", Actor, Family, Guid.Empty, new { slug = request.Slug?.Trim(), version = content, publish = request.Publish }, key, null, ct);
        return result.IsSuccess ? Created($"/api/admin/learn/posts/{result.Value.GetProperty("id").GetGuid()}", result.Value) : Problem(result.Error!);
    }

    [Authorize(Policy = AuthorizationPolicies.PlatformAdministration), HttpPost("api/admin/learn/posts/{id:guid}/versions")]
    [ProducesResponseType<LearnVersionView>(201)]
    [ProducesResponseType<ProblemDetails>(409)]
    [ProducesResponseType<ProblemDetails>(422)]
    public async Task<IActionResult> CreateVersion(Guid id, LearnVersionInput request, [FromHeader(Name = "Idempotency-Key"), OpenApi.RequiredRequestHeader] string? key, CancellationToken ct)
    {
        var (issues, content) = LearnContent.Normalize(request);
        if (content is null) return Invalid(issues);
        var result = await gates.LearnAdminAsync("CreateVersion", Actor, Family, id, content, key, null, ct);
        return result.IsSuccess ? Created($"/api/admin/learn/versions/{result.Value.GetProperty("id").GetGuid()}", result.Value) : Problem(result.Error!);
    }

    [Authorize(Policy = AuthorizationPolicies.PlatformAdministration), HttpGet("api/admin/learn/versions/{versionId:guid}")]
    [ProducesResponseType<LearnVersionView>(200)]
    [ProducesResponseType<ProblemDetails>(404)]
    [OpenApi.ResponseHeader("ETag")]
    public async Task<IActionResult> Version(Guid versionId, CancellationToken ct) => WithETag(await gates.LearnAdminAsync("GetVersion", Actor, Family, versionId, new { }, null, null, ct));

    [Authorize(Policy = AuthorizationPolicies.PlatformAdministration), HttpPut("api/admin/learn/versions/{versionId:guid}")]
    [ProducesResponseType<LearnVersionView>(200)]
    [ProducesResponseType<ProblemDetails>(409)]
    [ProducesResponseType<ProblemDetails>(412)]
    [ProducesResponseType<ProblemDetails>(422)]
    [ProducesResponseType<ProblemDetails>(428)]
    [OpenApi.ResponseHeader("ETag")]
    public async Task<IActionResult> UpdateVersion(Guid versionId, LearnVersionInput request, [FromHeader(Name = "If-Match"), OpenApi.RequiredRequestHeader] string? ifMatch, CancellationToken ct, [FromHeader(Name = "Idempotency-Key"), OpenApi.OptionalRequestHeader] string? key = null)
    {
        if (Precondition(ifMatch, out var expected) is { } bad) return bad;
        var (issues, content) = LearnContent.Normalize(request);
        if (content is null) return Invalid(issues);
        return WithETag(await gates.LifecycleAsync("learn", "UpdateVersion", Actor, Family, versionId, content, key, expected, ct));
    }

    /// <summary>Publishes a Draft version (If-Match = version ETag). Cited sources must be approved Common sources.</summary>
    /// <remarks>Optional Idempotency-Key: the first success is replayed for the same key and input, even after the ETag moved; other input under the key is 409.</remarks>
    [Authorize(Policy = AuthorizationPolicies.PlatformAdministration), HttpPost("api/admin/learn/versions/{versionId:guid}/publish")]
    [ProducesResponseType<LearnPostView>(200)]
    [ProducesResponseType<ProblemDetails>(409)]
    [ProducesResponseType<ProblemDetails>(412)]
    [ProducesResponseType<ProblemDetails>(428)]
    [OpenApi.ResponseHeader("ETag")]
    public async Task<IActionResult> Publish(Guid versionId, [FromHeader(Name = "If-Match"), OpenApi.RequiredRequestHeader] string? ifMatch, CancellationToken ct, [FromHeader(Name = "Idempotency-Key"), OpenApi.OptionalRequestHeader] string? key = null) =>
        Precondition(ifMatch, out var expected) ?? WithETag(await gates.LifecycleAsync("learn", "PublishVersion", Actor, Family, versionId, new { }, key, expected, ct));

    /// <summary>Post lifecycle with If-Match = post ETag: hide (Published→Hidden), show (Hidden→Published), delete, restore (to Hidden when it was ever published, otherwise Unpublished).</summary>
    /// <remarks>Optional Idempotency-Key: the first success is replayed for the same key and input, even after the ETag moved; other input under the key is 409.</remarks>
    [Authorize(Policy = AuthorizationPolicies.PlatformAdministration), HttpPost("api/admin/learn/posts/{id:guid}/{operation:regex(^(hide|show|delete|restore)$)}")]
    [ProducesResponseType<LearnPostView>(200)]
    [ProducesResponseType<ProblemDetails>(409)]
    [ProducesResponseType<ProblemDetails>(412)]
    [ProducesResponseType<ProblemDetails>(428)]
    [OpenApi.ResponseHeader("ETag")]
    public async Task<IActionResult> Lifecycle(Guid id, string operation, [FromHeader(Name = "If-Match"), OpenApi.RequiredRequestHeader] string? ifMatch, CancellationToken ct, [FromHeader(Name = "Idempotency-Key"), OpenApi.OptionalRequestHeader] string? key = null) =>
        Precondition(ifMatch, out var expected) ?? WithETag(await gates.LifecycleAsync("learn", LifecycleAction(operation), Actor, Family, id, new { }, key, expected, ct));

    /// <summary>PlatformAdmin situation catalog for the editor: search on slug/name, isActive filter, ordered by name; default 20, max 100. The public GET stays unchanged.</summary>
    [Authorize(Policy = AuthorizationPolicies.PlatformAdministration), HttpGet("api/admin/learn/situations")]
    [ProducesResponseType<LearnSituationPage>(200)]
    [ProducesResponseType<ProblemDetails>(400)]
    public async Task<IActionResult> AdminSituations([FromQuery] string? search, [FromQuery] bool? isActive, [FromQuery] int page = 1, [FromQuery] int pageSize = 20, CancellationToken ct = default) =>
        Paging(page, pageSize) ?? (search is { Length: > 200 } ? Problem(statusCode: 400, title: "search is at most 200 characters.", extensions: new Dictionary<string, object?> { ["code"] = "VALIDATION_ERROR" })
            : Reply(await gates.CatalogAsync("Situations", Actor, Family, new { search, isActive, page, pageSize }, ct)));

    [Authorize(Policy = AuthorizationPolicies.PlatformAdministration), HttpPost("api/admin/learn/situations")]
    [ProducesResponseType<LearnSituationView>(201)]
    [ProducesResponseType<ProblemDetails>(409)]
    public async Task<IActionResult> CreateSituation(CreateLearnSituationRequest request, [FromHeader(Name = "Idempotency-Key"), OpenApi.RequiredRequestHeader] string? key, CancellationToken ct)
    {
        var result = await gates.LearnAdminAsync("CreateSituation", Actor, Family, Guid.Empty, request, key, null, ct);
        return result.IsSuccess ? Created("/api/learn/situations", result.Value) : Problem(result.Error!);
    }

    /// <summary>Renames, describes or deactivates a situation (PlatformAdmin). Situations are never deleted.</summary>
    /// <remarks>Send at least one of name, description, isActive. Inactive situations stop matching public filters and block
    /// publishing or showing a version that uses them; already published links stay. Audited and cache-invalidated.</remarks>
    [Authorize(Policy = AuthorizationPolicies.PlatformAdministration), HttpPatch("api/admin/learn/situations/{id:guid}")]
    [ProducesResponseType<LearnSituationAdminView>(200)]
    [ProducesResponseType<ProblemDetails>(400)]
    [ProducesResponseType<ProblemDetails>(404)]
    public async Task<IActionResult> UpdateSituation(Guid id, UpdateLearnSituationRequest request, CancellationToken ct)
    {
        var input = new Dictionary<string, object?>();
        if (request.Name is not null) input["name"] = request.Name;
        if (request.Description is not null) input["description"] = request.Description;
        if (request.IsActive is not null) input["isActive"] = request.IsActive;
        if (input.Count == 0 || request.Name is { } name && (string.IsNullOrWhiteSpace(name) || name.Length > 255) || request.Description is { Length: > 2000 })
            return Problem(statusCode: 400, title: "Send name (1-255), description (max 2000) or isActive.", extensions: new Dictionary<string, object?> { ["code"] = "VALIDATION_ERROR" });
        return Reply(await gates.LearnAdminAsync("UpdateSituation", Actor, Family, id, input, null, null, ct));
    }

    /// <summary>Validates a YouTube, Facebook or TikTok video URL and returns its canonical descriptor. The URL is never fetched.</summary>
    [Authorize(Policy = AuthorizationPolicies.PlatformAdministration), HttpPost("api/admin/learn/media/validate")]
    [ProducesResponseType<MediaDescriptor>(200)]
    [ProducesResponseType<ProblemDetails>(422)]
    public IActionResult ValidateMedia(MediaValidationRequest request) => LearnContent.Canonicalize(request.Url) is { } media ? Ok(media)
        : Problem(statusCode: 422, title: "Use a full YouTube, Facebook or TikTok video URL.", extensions: new Dictionary<string, object?> { ["code"] = "LEARN_MEDIA_INVALID" });
}

/// <summary>Organization Library: PlatformAdmin maintains versioned templates, rubric samples, equipment metadata, style presets and colour schemes
/// (kinds ScenarioTemplate, RubricSample, Equipment); OrganizationUsers read published versions of active items.</summary>
[ApiController]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class LibraryController(IContentGates gates) : ContentControllerBase
{
    [Authorize(Roles = "OrganizationUser,PlatformAdmin"), HttpGet("api/library/items")]
    [ProducesResponseType<LibraryItemPage>(200)]
    [ProducesResponseType<ProblemDetails>(403)]
    [ProducesResponseType<ProblemDetails>(401)]
    [ProducesResponseType<ProblemDetails>(400)]
    public async Task<IActionResult> Items([FromQuery] string? kind, [FromQuery] int page = 1, [FromQuery] int pageSize = 20, CancellationToken ct = default) =>
        Reply(await gates.LibraryAsync("List", Actor, Family, Guid.Empty, new { kind, page, pageSize }, null, null, ct));
    [Authorize(Roles = "OrganizationUser,PlatformAdmin"), HttpGet("api/library/items/{id:guid}")]
    [ProducesResponseType<LibraryItemResponse>(200)]
    [ProducesResponseType<ProblemDetails>(403)]
    [ProducesResponseType<ProblemDetails>(401)]
    [ProducesResponseType<ProblemDetails>(404)]
    public async Task<IActionResult> Item(Guid id, CancellationToken ct) => Reply(await gates.LibraryAsync("Get", Actor, Family, id, new { }, null, null, ct));
    [Authorize(Roles = "OrganizationUser,PlatformAdmin"), HttpGet("api/library/versions/{id:guid}")]
    [ProducesResponseType<LibraryVersionResponse>(200)]
    [ProducesResponseType<ProblemDetails>(403)]
    [ProducesResponseType<ProblemDetails>(401)]
    [ProducesResponseType<ProblemDetails>(404)]
    public async Task<IActionResult> LibraryVersion(Guid id, CancellationToken ct) => Reply(await gates.LibraryAsync("GetVersion", Actor, Family, id, new { }, null, null, ct));

    /// <summary>All items for PlatformAdmin, ordered by code: kind, isActive and search (part of the code, wildcards literal) filter before paging.</summary>
    [Authorize(Policy = AuthorizationPolicies.PlatformAdministration), HttpGet("api/admin/library/items")]
    [ProducesResponseType<LibraryItemPage>(200)]
    [ProducesResponseType<ProblemDetails>(403)]
    [ProducesResponseType<ProblemDetails>(401)]
    [ProducesResponseType<ProblemDetails>(400)]
    public async Task<IActionResult> AdminItems([FromQuery] string? kind, [FromQuery] bool? isActive, [FromQuery] string? search, [FromQuery] int page = 1, [FromQuery] int pageSize = 20, CancellationToken ct = default) =>
        search is { Length: > 80 } ? Problem(statusCode: 400, title: "search is at most 80 characters.", extensions: new Dictionary<string, object?> { ["code"] = "VALIDATION_ERROR" })
            : Reply(await gates.LibraryAsync("List", Actor, Family, Guid.Empty, new { kind, isActive, search = string.IsNullOrWhiteSpace(search) ? null : search.Trim(), page, pageSize, admin = true }, null, null, ct));
    [Authorize(Policy = AuthorizationPolicies.PlatformAdministration), HttpPost("api/admin/library/items")]
    [ProducesResponseType<LibraryItemResponse>(201)]
    [ProducesResponseType<ProblemDetails>(403)]
    [ProducesResponseType<ProblemDetails>(401)]
    [ProducesResponseType<ProblemDetails>(400)]
    [ProducesResponseType<ProblemDetails>(409)]
    public async Task<IActionResult> CreateItem(CreateLibraryItemRequest request, [FromHeader(Name = "Idempotency-Key"), OpenApi.RequiredRequestHeader] string? key, CancellationToken ct)
    {
        if (request.BuildingCategoryCode?.Contains('\0') == true)
            return Problem(new AuthError("VALIDATION_ERROR", "Invalid category.", 400,
                new Dictionary<string, string[]> { ["buildingCategoryCode"] = ["Unsupported character."] }));
        // Omitting the absent key preserves the JSON hash of pre-migration commands.
        object input = request.BuildingCategoryCode is null
            ? new { kind = request.Kind, code = request.Code?.Trim().ToUpperInvariant() }
            : new { kind = request.Kind, code = request.Code?.Trim().ToUpperInvariant(), request.BuildingCategoryCode };
        var result = await gates.LibraryAsync("CreateItem", Actor, Family, Guid.Empty, input, key, null, ct);
        return result.IsSuccess ? Created($"/api/admin/library/items/{result.Value.GetProperty("id").GetGuid()}", result.Value) : Problem(result.Error!);
    }
    [Authorize(Policy = AuthorizationPolicies.PlatformAdministration), HttpGet("api/admin/library/items/{id:guid}")]
    [ProducesResponseType<LibraryItemResponse>(200)]
    [ProducesResponseType<ProblemDetails>(404)]
    [ProducesResponseType<ProblemDetails>(403)]
    [ProducesResponseType<ProblemDetails>(401)]
    [OpenApi.ResponseHeader("ETag")]
    public async Task<IActionResult> AdminItem(Guid id, CancellationToken ct) => WithETag(await gates.LibraryAsync("Get", Actor, Family, id, new { admin = true }, null, null, ct));
    /// <summary>Deactivating an item prevents new selections; published versions referenced by snapshots stay readable.</summary>
    [Authorize(Policy = AuthorizationPolicies.PlatformAdministration), HttpPatch("api/admin/library/items/{id:guid}")]
    [ProducesResponseType<ProblemDetails>(409)]
    [ProducesResponseType<LibraryItemResponse>(200)]
    [ProducesResponseType<ProblemDetails>(404)]
    [ProducesResponseType<ProblemDetails>(403)]
    [ProducesResponseType<ProblemDetails>(401)]
    [ProducesResponseType<ProblemDetails>(400)]
    [ProducesResponseType<ProblemDetails>(412)]
    [ProducesResponseType<ProblemDetails>(428)]
    [OpenApi.ResponseHeader("ETag")]
    public async Task<IActionResult> UpdateItem(Guid id, UpdateLibraryItemRequest request, [FromHeader(Name = "If-Match"), OpenApi.RequiredRequestHeader] string? ifMatch, CancellationToken ct, [FromHeader(Name = "Idempotency-Key"), OpenApi.OptionalRequestHeader] string? key = null) =>
        Precondition(ifMatch, out var expected) ?? WithETag(await gates.LifecycleAsync("library", "UpdateItem", Actor, Family, id, request, key, expected, ct));
    [Authorize(Policy = AuthorizationPolicies.PlatformAdministration), HttpPost("api/admin/library/items/{id:guid}/versions")]
    [ProducesResponseType<LibraryVersionResponse>(201)]
    [ProducesResponseType<ProblemDetails>(404)]
    [ProducesResponseType<ProblemDetails>(403)]
    [ProducesResponseType<ProblemDetails>(401)]
    [ProducesResponseType<ProblemDetails>(422)]
    public async Task<IActionResult> CreateLibraryVersion(Guid id, LibraryVersionInput request, [FromHeader(Name = "Idempotency-Key"), OpenApi.RequiredRequestHeader] string? key,
        [FromServices] IRuntimeCatalogReadStore runtimes, CancellationToken ct)
    {
        var item = await gates.LibraryAsync("Get", Actor, Family, id, new { admin = true }, null, null, ct);
        if (!item.IsSuccess) return Problem(item.Error!);
        var issues = await ValidateLibraryAsync(item.Value.GetProperty("kind").GetString()!, request, runtimes, ct);
        if (issues.Count > 0) return Invalid(issues);
        var result = await gates.LibraryAsync("CreateVersion", Actor, Family, id, new { name = request.Name.Trim(), payload = request.Payload, requiredCapabilities = request.RequiredCapabilities ?? [] }, key, null, ct);
        return result.IsSuccess ? Created($"/api/admin/library/versions/{result.Value.GetProperty("id").GetGuid()}", result.Value) : Problem(result.Error!);
    }
    [Authorize(Policy = AuthorizationPolicies.PlatformAdministration), HttpGet("api/admin/library/versions/{id:guid}")]
    [ProducesResponseType<LibraryVersionResponse>(200)]
    [ProducesResponseType<ProblemDetails>(404)]
    [ProducesResponseType<ProblemDetails>(403)]
    [ProducesResponseType<ProblemDetails>(401)]
    [OpenApi.ResponseHeader("ETag")]
    public async Task<IActionResult> AdminVersion(Guid id, CancellationToken ct) => WithETag(await gates.LibraryAsync("GetVersion", Actor, Family, id, new { admin = true }, null, null, ct));
    [Authorize(Policy = AuthorizationPolicies.PlatformAdministration), HttpPut("api/admin/library/versions/{id:guid}")]
    [ProducesResponseType<LibraryVersionResponse>(200)]
    [ProducesResponseType<ProblemDetails>(404)]
    [ProducesResponseType<ProblemDetails>(403)]
    [ProducesResponseType<ProblemDetails>(401)]
    [ProducesResponseType<ProblemDetails>(409)]
    [ProducesResponseType<ProblemDetails>(412)]
    [ProducesResponseType<ProblemDetails>(422)]
    [ProducesResponseType<ProblemDetails>(428)]
    [OpenApi.ResponseHeader("ETag")]
    public async Task<IActionResult> UpdateLibraryVersion(Guid id, LibraryVersionInput request, [FromHeader(Name = "If-Match"), OpenApi.RequiredRequestHeader] string? ifMatch,
        [FromServices] IRuntimeCatalogReadStore runtimes, CancellationToken ct, [FromHeader(Name = "Idempotency-Key"), OpenApi.OptionalRequestHeader] string? key = null)
    {
        if (Precondition(ifMatch, out var expected) is { } bad) return bad;
        var version = await gates.LibraryAsync("GetVersion", Actor, Family, id, new { admin = true }, null, null, ct);
        if (!version.IsSuccess) return Problem(version.Error!);
        var issues = await ValidateLibraryAsync(version.Value.GetProperty("kind").GetString()!, request, runtimes, ct);
        if (issues.Count > 0) return Invalid(issues);
        return WithETag(await gates.LifecycleAsync("library", "UpdateVersion", Actor, Family, id, new { name = request.Name.Trim(), payload = request.Payload, requiredCapabilities = request.RequiredCapabilities ?? [] }, key, expected, ct));
    }
    /// <summary>Publishes a Draft version. 409 LIBRARY_CAPABILITY_UNSUPPORTED when a required capability is not offered by any active runtime catalog row.</summary>
    /// <remarks>Create/update reject invalid content with 422 CONTENT_INVALID and issues[] (code, path, message), for example RUBRIC_SCHEMA_VERSION_UNSUPPORTED at $.payload.rubric.schema_version, FIELD_UNKNOWN, STRING_INVALID, CAPABILITIES_INVALID.</remarks>
    [Authorize(Policy = AuthorizationPolicies.PlatformAdministration), HttpPost("api/admin/library/versions/{id:guid}/publish")]
    [ProducesResponseType<ProblemDetails>(422)]
    [ProducesResponseType<LibraryVersionResponse>(200)]
    [ProducesResponseType<ProblemDetails>(404)]
    [ProducesResponseType<ProblemDetails>(403)]
    [ProducesResponseType<ProblemDetails>(401)]
    [ProducesResponseType<ProblemDetails>(409)]
    [ProducesResponseType<ProblemDetails>(412)]
    [ProducesResponseType<ProblemDetails>(428)]
    [OpenApi.ResponseHeader("ETag")]
    public async Task<IActionResult> PublishLibraryVersion(Guid id, [FromHeader(Name = "If-Match"), OpenApi.RequiredRequestHeader] string? ifMatch, CancellationToken ct, [FromHeader(Name = "Idempotency-Key"), OpenApi.OptionalRequestHeader] string? key = null) =>
        Precondition(ifMatch, out var expected) ?? WithETag(await gates.LifecycleAsync("library", "PublishVersion", Actor, Family, id, new { }, key, expected, ct));

    // A rubric sample may use the metrics of any active runtime (BE#183); a draft that copies it is checked against its own runtime.
    private static async Task<IReadOnlyList<Fire3D.Application.Scenarios.Commands.ValidateScenarioDraft.ScenarioDraftValidationIssue>> ValidateLibraryAsync(string kind, LibraryVersionInput request,
        IRuntimeCatalogReadStore runtimes, CancellationToken ct) =>
        LibraryContent.Validate(kind, request, kind == "RubricSample" ? RuntimeCatalogContracts.Metrics(await runtimes.GetActiveCatalogAsync(ct)).Keys.ToArray() : null);
}

public abstract class ContentControllerBase : ControllerBase
{
    // Route regex constraints match case-insensitively, so map the lower-cased segment explicitly.
    protected static string LifecycleAction(string operation) => operation.ToLowerInvariant() switch
    {
        "hide" => "Hide", "show" => "Show", "delete" => "Delete", "restore" => "Restore",
        "approve" => "ApproveSource", "retire" => "RetireSource", _ => "Invalid"
    };
    protected Guid Actor => User.GetActorId();
    protected Guid Family => User.GetSessionFamilyId();
    protected IActionResult Reply(AuthResult<JsonElement> result) => result.IsSuccess ? Ok(result.Value) : Problem(result.Error!);
    // ETag is the quoted revision of the returned resource (post, version or item).
    protected IActionResult WithETag(AuthResult<JsonElement> result)
    {
        if (!result.IsSuccess) return Problem(result.Error!);
        if (result.Value.TryGetProperty("revision", out var revision)) Response.Headers.ETag = $"\"{revision.GetInt64()}\"";
        return Ok(result.Value);
    }
    protected IActionResult? Precondition(string? value, out long expected)
    {
        expected = 0;
        if (string.IsNullOrWhiteSpace(value)) return Problem(statusCode: 428, title: "If-Match is required.", extensions: new Dictionary<string, object?> { ["code"] = "PRECONDITION_REQUIRED" });
        if (value.Length < 3 || value[0] != '"' || value[^1] != '"' || !long.TryParse(value.AsSpan(1, value.Length - 2), NumberStyles.None, CultureInfo.InvariantCulture, out expected) || expected < 1)
            return Problem(statusCode: 400, title: "If-Match must be the quoted revision from the ETag.", extensions: new Dictionary<string, object?> { ["code"] = "INVALID_IF_MATCH" });
        return null;
    }
    protected IActionResult? Paging(int page, int pageSize) => page >= 1 && pageSize is >= 1 and <= 100 ? null
        : Problem(statusCode: 400, title: "page >= 1 and pageSize 1-100.", extensions: new Dictionary<string, object?> { ["code"] = "VALIDATION_ERROR" });
    // issues keeps code/path per finding; errors is the field map used by VALIDATION_ERROR elsewhere ("$.sources[0]" -> "sources[0]").
    protected ObjectResult Invalid(IReadOnlyList<Fire3D.Application.Scenarios.Commands.ValidateScenarioDraft.ScenarioDraftValidationIssue> issues, string code = "CONTENT_INVALID") =>
        Problem(statusCode: 422, title: "Content does not satisfy its schema.", extensions: new Dictionary<string, object?>
        {
            ["code"] = code, ["issues"] = issues,
            ["errors"] = issues.GroupBy(i => i.Path.StartsWith("$.", StringComparison.Ordinal) ? i.Path[2..] : i.Path.TrimStart('$'))
                .ToDictionary(g => g.Key.Length == 0 ? "$" : g.Key, g => g.Select(i => i.Message).Distinct().ToArray())
        });
    // errors (field -> messages) only when the gate named fields, e.g. infrastructureId on an AI scenario draft (BE#231).
    protected ObjectResult Problem(AuthError error)
    {
        var extensions = new Dictionary<string, object?> { ["code"] = error.Code };
        if (error.Errors is not null) extensions["errors"] = error.Errors;
        if (error.Issues is not null) extensions["issues"] = error.Issues;
        return Problem(statusCode: error.Status, title: error.Message, extensions: extensions);
    }
}
