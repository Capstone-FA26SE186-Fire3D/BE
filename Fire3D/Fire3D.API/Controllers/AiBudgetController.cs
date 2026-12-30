using Fire3D.API.Authorization;
using Fire3D.Application.Ai;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Fire3D.API.Controllers;

public sealed record AiDecision(string Reason);
public sealed record AiBudgetSettings(long ExpectedRevision, string Mode, bool ProviderVerified,
    string Model, string PriceVersion, decimal InputRate, decimal CachedRate, decimal OutputRate,
    long MaxExternal, int MaxTokens, int MaxOutput, int MaxCalls, int PerMinute, int Concurrent,
    long PerRequestVnd, long Daily, long Monthly, long CommonMonthly, long TestDaily, long TestMonthly);

public sealed record AiDecisionView(Guid RequestId, string Action, int RefundedUnits);
public sealed record AiBudgetRevision(long Revision, string Mode);
public sealed record AiBudgetReport(DateOnly Month, System.Text.Json.JsonElement? Current, IReadOnlyList<AiFundDay> DailyUsage);
public sealed record AiFundDay(string Fund, Guid? OrganizationId, DateOnly Day, decimal SpentVnd, decimal HeldVnd,
    long Pending, long Overdue, long UnresolvedCost, long? OrganizationMonthlyLimit);

[ApiController]
[Authorize(Policy = AuthorizationPolicies.PlatformAdministration)]
[Produces("application/json")]
public sealed class AiBudgetController(IOrganizationAiGates gates) : ContentControllerBase
{
    /// <summary>Daily costs, reservations and overdue reconciliation, by Vietnam calendar month. Supply its first day.</summary>
    [HttpGet("api/admin/ai/budget")]
    [ProducesResponseType<AiBudgetReport>(200)]
    public async Task<IActionResult> Read(CancellationToken ct, [FromQuery] DateOnly? month = null)
    {
        if (month is { Day: not 1 }) return Problem(statusCode: 400, title: "Supply the first day of the reporting month.");
        return Reply(await gates.AdminAsync("ReadBudget", Actor, Family, Guid.Empty, new { month }, null, null, ct));
    }

    /// <summary>Publish immutable Test, Live or Paused terms. Prices in VND per million tokens. First expectedRevision is 0.</summary>
    [HttpPut("api/admin/ai/budget")]
    [ProducesResponseType<AiBudgetRevision>(200)]
    public async Task<IActionResult> Set(AiBudgetSettings terms,
        [FromHeader(Name = "Idempotency-Key"), OpenApi.RequiredRequestHeader] string? key, CancellationToken ct) =>
        Reply(await gates.AdminAsync("SetBudget", Actor, Family, Guid.Empty, terms, key, null, ct));

    /// <summary>Compensate the original grants or day once, only after confirming an incorrect answer.</summary>
    [HttpPost("api/admin/ai/requests/{requestId:guid}/refund")]
    [ProducesResponseType<AiDecisionView>(200)]
    public async Task<IActionResult> Refund(Guid requestId, AiDecision body,
        [FromHeader(Name = "Idempotency-Key"), OpenApi.RequiredRequestHeader] string? key, CancellationToken ct) =>
        Reply(await gates.AdminAsync("Refund", Actor, Family, requestId, body, key, null, ct));

    /// <summary>Close an unresolved request after 24h without charging the user. Outstanding provider cost remains held.</summary>
    [HttpPost("api/admin/ai/requests/{requestId:guid}/close-free")]
    [ProducesResponseType<AiDecisionView>(200)]
    public async Task<IActionResult> CloseFree(Guid requestId, AiDecision body,
        [FromHeader(Name = "Idempotency-Key"), OpenApi.RequiredRequestHeader] string? key, CancellationToken ct) =>
        Reply(await gates.AdminAsync("CloseFree", Actor, Family, requestId, body, key, null, ct));
}
