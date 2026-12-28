using System.Net;
using System.Net.Http.Json;
using Fire3D.Application.Administration;
using Fire3D.Application.Scenarios;
using Xunit;

namespace Fire3D.AuthTests;

public sealed partial class AuthIntegrationTests
{
    [PostgresFact]
    public async Task Search_organization_scenarios_matches_vietnamese_literal_names_across_active_buildings_only()
    {
        const string route = "/api/scenarios";
        var own = await SeedAiTenant();
        var foreign = await SeedAiTenant();
        var second = Guid.NewGuid();
        await ExecuteAsync($"""
            UPDATE users SET password_hash=(SELECT password_hash FROM users WHERE id='{adminId}') WHERE id='{own.User}';
            INSERT INTO buildings(id,organization_id,name,is_active,created_by,created_at,updated_at)
              VALUES('{second}','{own.Org}','Other site',true,'{own.User}',now(),now());
            INSERT INTO scenarios(id,building_id,organization_id,name,created_by,created_at) VALUES
              (gen_random_uuid(),'{own.Building}','{own.Org}','Cháy căn hộ A','{own.User}',now()),
              (gen_random_uuid(),'{second}','{own.Org}','Cháy căn hộ B','{own.User}',now()),
              (gen_random_uuid(),'{second}','{own.Org}','Đường 50%_A','{own.User}',now()),
              (gen_random_uuid(),'{foreign.Building}','{foreign.Org}','Cháy căn hộ C','{foreign.User}',now());
            """);
        using var http = factory!.CreateClient();
        var spec = await http.GetFromJsonAsync<System.Text.Json.Nodes.JsonObject>("/openapi/v1.json");
        var operation = spec!["paths"]![route]!["get"]!;
        Assert.Equal(new[] { "page", "pageSize", "search" },
            operation["parameters"]!.AsArray().Select(x => x!["name"]!.ToString()).Order());
        Assert.NotNull(operation["responses"]!["200"]);
        Assert.Equal(HttpStatusCode.Unauthorized, (await http.GetAsync(route)).StatusCode);
        http.DefaultRequestHeaders.Authorization = new("Bearer", (await LoginAsync()).AccessToken);
        Assert.Equal(HttpStatusCode.Forbidden, (await http.GetAsync(route)).StatusCode);
        http.DefaultRequestHeaders.Authorization = new("Bearer", (await LoginAsync($"ai-{own.User:N}@example.test")).AccessToken);
        async Task<PageResponse<OrganizationScenarioResponse>> Get(string search = "", int page = 1, int size = 20)
            => (await http.GetFromJsonAsync<PageResponse<OrganizationScenarioResponse>>(
                $"{route}?search={Uri.EscapeDataString(search)}&page={page}&pageSize={size}"))!;
        Assert.Equal(3, (await Get("  ")).TotalCount);
        var both = await Get("  CHAY CAN HO ");
        Assert.Equal(2, both.TotalCount);
        Assert.Equal(2, both.Items.Select(i => i.BuildingId).Distinct().Count());
        Assert.Equal(both.Items[0], Assert.Single((await Get("cháy căn hộ", 1, 1)).Items));
        Assert.Equal(both.Items[1], Assert.Single((await Get("chay can ho", 2, 1)).Items));
        var empty = await Get("chay can ho", 3, 1);
        Assert.Empty(empty.Items);
        Assert.Equal(2, empty.TotalCount);
        foreach (var term in new[] { "duong", "%", "_", "ĐƯỜNG".Normalize(System.Text.NormalizationForm.FormD) })
            Assert.Equal("Other site", Assert.Single((await Get(term)).Items).BuildingName);
        foreach (var invalid in new[] { "page=0", "page=100001", "pageSize=0", "pageSize=101" })
            Assert.Equal(HttpStatusCode.BadRequest, (await http.GetAsync($"{route}?{invalid}")).StatusCode);
        await ExecuteAsync($"UPDATE buildings SET is_active=false WHERE id='{second}'");
        Assert.Equal(own.Building, Assert.Single((await Get()).Items).BuildingId);
        Assert.Equal(false, await ScalarAsync("SELECT has_function_privilege('anon','organization_scenario_search(uuid,text,integer,integer)','EXECUTE')"));
    }
}