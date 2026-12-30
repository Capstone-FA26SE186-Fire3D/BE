using System.Text.Json.Serialization;

namespace Fire3D.Application.Ai;

/// <summary>Reconciled totals for one paid service line. A refund replaces the cumulative refund amount.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record VerifyAiRevenueRequest(
    [property: JsonRequired] long ExpectedRevision,
    string Classification,
    [property: JsonRequired] long ServiceVnd,
    [property: JsonRequired] long RefundedVnd,
    string EvidenceReference);

public sealed record AiRevenueView(Guid QuotationItemId, Guid OrganizationId, Guid TransactionId,
    long Revision, string Classification, long NetVnd, DateTimeOffset StartsAt, DateTimeOffset EndsAt);
