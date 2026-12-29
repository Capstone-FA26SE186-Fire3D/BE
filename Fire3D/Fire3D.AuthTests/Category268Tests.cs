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

    [PostgresFact]
    public async Task Category268_openapi_and_http_draft_hours_match_the_automatic_contract()
    {
        await Automatic268();
        var spec = await OpenApiRoot();
        var schemas = spec.GetProperty("components").GetProperty("schemas");
        void Field(string schema, string name) =>
            Assert.True(schemas.GetProperty(schema).GetProperty("properties").TryGetProperty(name, out _), schema + "." + name);
        Field("CreateLibraryItemRequest", "buildingCategoryCode");
        Field("LibraryItemResponse", "buildingCategoryCode");
        Field("AdminCategoryCatalog", "supportsTemplateCategories");
        Field("AdminCategoryView", "templateCounts");
        Field("TemplateCounts", "inHours");
        Field("TemplateCounts", "offHours");
        var publish = spec.GetProperty("paths").GetProperty("/api/admin/library/versions/{id}/publish")
            .GetProperty("post").GetProperty("responses");
        foreach (var status in new[] { "409", "412", "422", "428" })
            Assert.True(publish.TryGetProperty(status, out _), status);

        using var admin = await RoleClient("PlatformAdmin");
        var item = await Api265(admin, HttpMethod.Post, Items268, 201, New268("DRAFT-268"));
        var draft = await Api265(admin, HttpMethod.Post, Items268 + "/" + item["id"] + "/versions", 201,
            new { name = "Draft", payload = new { state = new { schemaVersion = "fet3d.editor/1" } } });
        var id = Guid.Parse(draft["id"]!.ToString());
        const string versions = "/api/admin/library/versions/";
        var error = await Api265(admin, HttpMethod.Post, Publish268(id), 422, new {}, "\"1\"");
        Assert.NotNull(error["errors"]?["payload.state.workingHours"]);
        Counts268(await Category265(admin, "School"), 0, 0);
        var edited = await Api265(admin, HttpMethod.Put, versions + id, 200,
            new { name = "Day", payload = new { state = new { schemaVersion = "fet3d.editor/1", workingHours = "InHours" } } }, "\"1\"");
        Assert.Equal("Draft", edited["status"]!.ToString());
        Counts268(await Category265(admin, "School"), 0, 0);
        await Api265(admin, HttpMethod.Post, Publish268(id), 200, new {}, "\"2\"");
        Counts268(await Category265(admin, "School"), 1, 0);
    }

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
        using var expert = await RoleClient("FireSafetyExpert");
        await Api265(expert,HttpMethod.Get,Categories265,403);
        await Api265(expert,HttpMethod.Post,Items268,403,New268("FORBIDDEN-268"));
        Assert.Equal(0L,await ScalarAsync("SELECT count(*) FROM organization_library_items WHERE code='FORBIDDEN-268'"));
        Assert.Null((await Api265(admin,HttpMethod.Get,Items268+"/"+saved["id"]))["buildingCategoryCode"]);
        await Api265(admin,HttpMethod.Post,Items268,400,new {kind="ScenarioTemplate",code="MISSING-268"});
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
        var second=await Api265(admin,HttpMethod.Get,Items268+"?kind=ScenarioTemplate&pageSize=1&page=2");
        Assert.Equal(id,Assert.Single(second["items"]!.AsArray())!["id"]!.ToString());
        var page=await Api265(admin,HttpMethod.Get,Items268+"?kind=ScenarioTemplate");
        foreach(var item in new[]{results[0],detail,page["items"]!.AsArray().Single(i=>i!["id"]!.ToString()==id)!})
            Assert.Equal("School",item["buildingCategoryCode"]!.ToString());
        Assert.Equal("IDEMPOTENCY_KEY_CONFLICT",(await Api265(admin,HttpMethod.Post,Items268,409,
            New268("TPL-PC06-CC-SCHOOL","Apartment"),key:"new"))["code"]!.ToString());
        Assert.Equal("LIBRARY_CODE_EXISTS",(await Api265(admin,HttpMethod.Post,Items268,409,
            New268("TPL-PC06-CC-SCHOOL")))["code"]!.ToString());
        Assert.Equal(1L,await ScalarAsync($"SELECT count(*) FROM audit_logs WHERE target_id='{id}' AND target_entity='LibraryItem'"));
    }

    [PostgresFact]
    public async Task Category268_counts_choose_one_published_version_per_active_classified_item()
    {
        var (item,_) = await Template265("InHours");
        await Template265("InHours"); // Unclassified legacy template.
        async Task Counts(int day,int night) => Assert.Equal(1L,await ScalarAsync($"""
            SELECT count(*) FROM bc268_template_counts('School')
             WHERE counts=jsonb_build_object('inHours',{day},'offHours',{night})
            """));
        await Counts(0,0);
        await ExecuteAsync($"UPDATE organization_library_items SET building_category_code='School' WHERE id='{item}'");
        await Counts(1,0);
        async Task Version(int number,string hours,bool draft=false) => await ExecuteAsync($"""
            INSERT INTO organization_library_versions(id,item_id,version_number,name,payload,payload_hash,status,published_by,published_at,created_by,created_at,updated_at)
            VALUES(gen_random_uuid(),'{item}',{number},'Test',jsonb_build_object('state',jsonb_build_object('workingHours','{hours}')),
             repeat('a',64),'{(draft?"Draft":"Published")}',{(draft?"NULL":$"'{adminId}'")},{(draft?"NULL":"now()")},'{adminId}',now(),now())
            """);
        await Version(5,"OffHours",true);
        await Counts(1,0);
        await Version(3,"OffHours");
        await Version(2,"InHours");
        await Counts(0,1);
        await Version(4,"invalid");
        await Counts(0,0);
    }
}
