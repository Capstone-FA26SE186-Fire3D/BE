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

    private Task Automatic268() => ExecuteAsync("UPDATE category_template_mode SET automatic=true");
    private static object New268(string code, string? category="School", string kind="ScenarioTemplate") =>
        new { kind, code, buildingCategoryCode=category };

    [PostgresFact]
    public async Task Category268_create_replay_preserves_old_keys_and_rejects_wrong_categories()
    {
        using var admin = await RoleClient("PlatformAdmin");
        var old = new {kind="ScenarioTemplate",code="LEGACY-268"};
        var saved = await Api265(admin,HttpMethod.Post,Items268,201,old,key:"before");
        await Automatic268();
        Assert.True(JsonNode.DeepEquals(saved,await Api265(admin,HttpMethod.Post,Items268,201,old,key:"before")));
        foreach (var invalid in new string?[]{null,""," ","school","Unknown"})
        {
            var error = await Api265(admin,HttpMethod.Post,Items268,400,New268("INVALID",invalid));
            Assert.NotNull(error["errors"]?["buildingCategoryCode"]);
        }
        foreach (var kind in new[]{"RubricSample","Equipment"})
        {
            await Api265(admin,HttpMethod.Post,Items268,400,New268("INVALID","Apartment",kind));
            await Api265(admin,HttpMethod.Post,Items268,201,new {kind,code=kind});
        }
        var results = await Task.WhenAll(Enumerable.Range(0,2).Select(_ =>
            Api265(admin,HttpMethod.Post,Items268,201,New268("TPL-PC06-CC-SCHOOL"),key:"new")));
        Assert.True(JsonNode.DeepEquals(results[0],results[1]));
        var id=results[0]["id"]!.ToString();
        var detail=await Api265(admin,HttpMethod.Get,Items268+"/"+id);
        var page=await Api265(admin,HttpMethod.Get,Items268+"?kind=ScenarioTemplate");
        foreach(var item in new[]{results[0],detail,page["items"]!.AsArray().Single(i=>i!["id"]!.ToString()==id)!})
            Assert.Equal("School",item["buildingCategoryCode"]!.ToString());
        Assert.Equal("IDEMPOTENCY_KEY_CONFLICT",(await Api265(admin,HttpMethod.Post,Items268,409,
            New268("TPL-PC06-CC-SCHOOL","Apartment"),key:"new"))["code"]!.ToString());
        Assert.Equal("LIBRARY_CODE_EXISTS",(await Api265(admin,HttpMethod.Post,Items268,409,
            New268("TPL-PC06-CC-SCHOOL")))["code"]!.ToString());
        Assert.Equal(1L,await ScalarAsync($"SELECT count(*) FROM audit_logs WHERE target_id='{id}' AND target_entity='LibraryItem'"));
    }
}
