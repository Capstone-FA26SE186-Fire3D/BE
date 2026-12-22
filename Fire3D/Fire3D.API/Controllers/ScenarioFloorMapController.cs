using Fire3D.API.Authorization;
using Fire3D.Application.Scenarios;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Fire3D.API.Controllers;

/// <summary>BE#259 (FE#324): standalone 2D floor map of a saved scenario version for the organization's layout check.</summary>
[ApiController]
[Authorize(Roles = "OrganizationUser")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class ScenarioFloorMapController(IScenarioFloorMap maps) : ControllerBase
{
    /// <summary>Snapshot of exactly this saved version plus the 2D floor map of its IFC revision (five-minute signed GET URL).</summary>
    /// <remarks>OrganizationUser of the Building's organization; the role, session, organization and Building are checked on every
    /// call, so call it again on retry, replay or when the tab returns. Independent of package jobs and build status. Reading creates
    /// no job, playtest, Trial unit, seat, score or audit row. The map is the floor_map output (fet3d.floormap/1) of the revision's
    /// accepted Geometry attempt; its revision, attempt, IFC source hash, GLB hash, schema, floors and bounds are checked, then the
    /// stored object's size and SHA-256. Errors: 401 session, 403 role, 404 version outside the organization or unknown,
    /// 409 SCENARIO_VERSION_NOT_SAVED, FLOOR_MAP_NOT_AVAILABLE (no map: older worker or export skipped), FLOOR_MAP_INVALID
    /// (provenance, schema or hash mismatch; errors per field), 503 FLOOR_MAP_STORAGE_UNAVAILABLE (retry). After expiresAt the
    /// storage answers 403: request this route again for a fresh URL.</remarks>
    [HttpGet("api/scenario-versions/{versionId:guid}/floor-map")]
    [ProducesResponseType<ScenarioFloorMapResponse>(200)]
    [ProducesResponseType<ProblemDetails>(401)]
    [ProducesResponseType<ProblemDetails>(403)]
    [ProducesResponseType<ProblemDetails>(404)]
    [ProducesResponseType<ProblemDetails>(409)]
    [ProducesResponseType<ProblemDetails>(503)]
    public async Task<IActionResult> Get(Guid versionId, CancellationToken ct)
    {
        var result = await maps.GetAsync(User.GetActorId(), User.GetSessionFamilyId(), versionId, ct);
        return result.IsSuccess ? Ok(result.Value) : Problem(statusCode: result.Error!.Status, title: result.Error.Message,
            extensions: new Dictionary<string, object?> { ["code"] = result.Error.Code, ["errors"] = result.Error.Errors });
    }
}
