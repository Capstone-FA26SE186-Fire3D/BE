using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;

namespace Fire3D.AuthTests;

// BE#247: PlatformAdmin reads one thẩm định item (detail, 3D preview) and filters the list by organization; it still never decides.
public sealed partial class AuthIntegrationTests
{
    [PostgresFact]
    public async Task Platform_admin_reads_an_infrastructure_item_and_filters_reviews_by_organization()
    {
        var g = await SeedEditorGeometry();
        await SeedEditorCatalog();
        var org = (Guid)(await ScalarAsync($"SELECT organization_id FROM revisions WHERE id='{g.Revision}'"))!;
        using var user = await RoleClient("OrganizationUser", org);
        var infrastructure = (await ApprovedInfrastructure(user, g.Revision, g.Artifact))["id"]!.GetValue<Guid>();
        var scenario = await SubmittedContentReview();
        var scenarioOrg = (Guid)(await ScalarAsync($"SELECT organization_id FROM scenario_versions WHERE id='{scenario.Version}'"))!;
        client.DefaultRequestHeaders.Authorization = new("Bearer", (await LoginAsync()).AccessToken);

        // Infrastructure detail: the expert's shape, items included, no rubric.
        var detail = await client.GetFromJsonAsync<JsonObject>($"/api/admin/reviews/{infrastructure}");
        Assert.Equal(("Infrastructure", "Approved"), (detail!["review"]!["kind"]!.GetValue<string>(), detail["review"]!["status"]!.GetValue<string>()));
        Assert.Equal(2, detail["content"]!["items"]!.AsArray().Count);
        Assert.Null(detail["rubric"]);
        // Scenario detail: the frozen document and its rubric.
        var scenarioDetail = await client.GetFromJsonAsync<JsonObject>($"/api/admin/reviews/{scenario.Review}");
        Assert.Equal("Scenario", scenarioDetail!["review"]!["kind"]!.GetValue<string>());
        Assert.NotNull(scenarioDetail["rubric"]);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/admin/reviews/{Guid.NewGuid()}")).StatusCode);
        // The preview route reaches the review: an unknown item is 404, a real one is never refused for the role.
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/admin/reviews/{Guid.NewGuid()}/preview")).StatusCode);
        Assert.DoesNotContain((await client.GetAsync($"/api/admin/reviews/{infrastructure}/preview")).StatusCode,
            new[] { HttpStatusCode.Unauthorized, HttpStatusCode.Forbidden, HttpStatusCode.InternalServerError });

        // Organization filter on the list.
        var mine = await client.GetFromJsonAsync<JsonElement>($"/api/admin/reviews?status=Approved&organizationId={org}&pageSize=100");
        Assert.Contains(mine.GetProperty("items").EnumerateArray(), x => x.GetProperty("reviewId").GetGuid() == infrastructure);
        var other = await client.GetFromJsonAsync<JsonElement>($"/api/admin/reviews?status=Approved&organizationId={Guid.NewGuid()}&pageSize=100");
        Assert.Equal(0, other.GetProperty("totalCount").GetInt32());
        var waiting = await client.GetFromJsonAsync<JsonElement>($"/api/admin/reviews?organizationId={scenarioOrg}&pageSize=100");
        Assert.Contains(waiting.GetProperty("items").EnumerateArray(), x => x.GetProperty("reviewId").GetGuid() == scenario.Review);
        client.DefaultRequestHeaders.Authorization = null;

        // Read-only and PlatformAdmin only.
        Assert.Equal(HttpStatusCode.Forbidden, (await user.GetAsync($"/api/admin/reviews/{infrastructure}")).StatusCode);
        using var expert = await SharedExpert();
        Assert.Equal(HttpStatusCode.Forbidden, (await expert.GetAsync($"/api/admin/reviews/{infrastructure}/preview")).StatusCode);
    }
}
