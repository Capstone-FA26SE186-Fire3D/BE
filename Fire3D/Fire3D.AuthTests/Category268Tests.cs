using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Xunit;

namespace Fire3D.AuthTests;

public sealed partial class AuthIntegrationTests
{
    [PostgresFact]
    public async Task Category268_schema_starts_manual_and_preserves_legacy()
    {
        Assert.Equal(1L, await ScalarAsync("SELECT count(*) FROM information_schema.columns WHERE table_name='organization_library_items' AND column_name='building_category_code'"));
        Assert.Equal(0L, await ScalarAsync("SELECT count(*) FROM category_template_mode WHERE automatic"));
        using var admin = await RoleClient("PlatformAdmin");
        var catalog = await Api265(admin,HttpMethod.Get,Categories265);
        Assert.False(catalog["supportsTemplateCategories"]?.GetValue<bool>() ?? false);
        var item = await Api265(admin,HttpMethod.Post,Items268,201,new {kind="ScenarioTemplate",code="OLD-268"});
        Assert.Null(item["buildingCategoryCode"]);
    }

    private const string Items268 = "/api/admin/library/items";
}
