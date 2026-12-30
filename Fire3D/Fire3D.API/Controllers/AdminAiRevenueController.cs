using Fire3D.API.Authorization;
using Fire3D.Application.Ai;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Fire3D.API.Controllers;

[ApiController]
[Authorize(Policy = AuthorizationPolicies.PlatformAdministration)]
[Produces("application/json")]
public sealed class AdminAiRevenueController(IOrganizationAiGates gates) : ContentControllerBase
{
    /// <summary>Verify a paid Building service line or replace its reconciled amounts after an adjustment.</summary>
    /// <remarks>Use expectedRevision 0 for the initial confirmation. Supply the service component after discount
    /// and before tax, cumulative refunds and a reconciliation reference. Real requires evidence of real settlement.
    /// Test permanently excludes all lines of the transaction and requires both amounts to be zero.</remarks>
    [HttpPost("api/admin/ai/revenue/{quotationItemId:guid}")]
    [ProducesResponseType<AiRevenueView>(200)]
    [ProducesResponseType<ProblemDetails>(400)]
    [ProducesResponseType<ProblemDetails>(409)]
    [ProducesResponseType<ProblemDetails>(422)]
    public async Task<IActionResult> VerifyRevenue(Guid quotationItemId, VerifyAiRevenueRequest request,
        [FromHeader(Name = "Idempotency-Key"), OpenApi.RequiredRequestHeader] string? key, CancellationToken ct) =>
        Reply(await gates.AdminAsync("VerifyRevenue", Actor, Family, quotationItemId, request, key, null, ct));
}
