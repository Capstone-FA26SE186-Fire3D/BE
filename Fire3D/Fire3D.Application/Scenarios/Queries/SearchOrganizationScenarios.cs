using Fire3D.Application.Administration;
using Fire3D.Application.Authentication;
using Fire3D.Application.Ifc;
using MediatR;

namespace Fire3D.Application.Scenarios.Queries;

public sealed record SearchOrganizationScenarios(Guid ActorId, string? Search, int Page, int PageSize)
    : IRequest<AuthResult<PageResponse<OrganizationScenarioResponse>>>;

public sealed class SearchOrganizationScenariosHandler(IAuthStore accounts, IScenarioReadStore store)
    : IRequestHandler<SearchOrganizationScenarios, AuthResult<PageResponse<OrganizationScenarioResponse>>>
{
    public async Task<AuthResult<PageResponse<OrganizationScenarioResponse>>> Handle(SearchOrganizationScenarios request, CancellationToken ct)
    {
        var scope = await IfcAccess.ResolveAsync(accounts, request.ActorId, ct);
        if (!scope.IsSuccess) return new(default, scope.Error);
        if (scope.Value!.OrganizationId is null)
            return AuthResult<PageResponse<OrganizationScenarioResponse>>.Fail("FORBIDDEN", "Organization account required.", 403);
        if (request.Page is < 1 or > 100000 || request.PageSize is < 1 or > 100)
            return AuthResult<PageResponse<OrganizationScenarioResponse>>.Fail("VALIDATION_ERROR", "Use page 1-100000 and pageSize 1-100.", 400);
        var result = await store.SearchAsync(request.ActorId, request.Search?.Trim() ?? "", request.Page, request.PageSize, ct);
        return AuthResult<PageResponse<OrganizationScenarioResponse>>.Ok(result);
    }
}