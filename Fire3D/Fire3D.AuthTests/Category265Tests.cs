using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Npgsql;
using Xunit;

namespace Fire3D.AuthTests;

public sealed partial class AuthIntegrationTests
{
    private const string Categories265 = "/api/admin/building-categories";
    private static JsonObject Rules265(string? label = null, string date = "2025-01-01")
    {
        var rules = JsonNode.Parse("""
            {"calculation":"AreaOnly","group1":{"floors":null,"areaSquareMeters":3000},
             "group2":{"floors":null,"areaSquareMeters":1500},
             "legal":{"document":"Test document","section":"Test section","sourceUrl":"https://example.test/doc"},
             "scopeNote":"Kiểm thử diện tích"}
            """)!.AsObject();
        rules["legal"]!["effectiveDate"] = date;
        if (label != null) rules["label"] = label;
        return rules;
    }

    private static async Task<JsonNode> Api265(HttpClient http, HttpMethod method, string path, int status = 200,
        object? body = null, string? tag = null, string? key = null)
    {
        using var request = new HttpRequestMessage(method, path);
        if (body != null) request.Content = JsonContent.Create(body);
        if (tag != null) request.Headers.TryAddWithoutValidation("If-Match", tag);
        if (method == HttpMethod.Post) request.Headers.TryAddWithoutValidation("Idempotency-Key", key ?? Guid.NewGuid().ToString());
        using var response = await http.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        Assert.True((int)response.StatusCode == status, $"{method} {path} expected {status}, got {response.StatusCode}: {text[..Math.Min(600,text.Length)]}");
        return text.Length == 0 ? new JsonObject() : JsonNode.Parse(text)!;
    }

    private static async Task<JsonNode> Category265(HttpClient http, string code) =>
        (await Api265(http,HttpMethod.Get,Categories265))["items"]!.AsArray().Single(x => x!["code"]!.ToString()==code)!;

    private async Task<(Guid Item, Guid Version)> Template265(string hours)
    {
        var item=Guid.NewGuid();
        var version=Guid.NewGuid();
        await ExecuteAsync($"""
            SET session_replication_role=replica;
            INSERT INTO organization_library_items(id,kind,code,is_active,created_by,created_at,updated_at)
            VALUES('{item}','ScenarioTemplate',upper('TPL-{item:N}'),true,'{adminId}',now(),now());
            INSERT INTO organization_library_versions(id,item_id,version_number,name,payload,payload_hash,status,published_by,published_at,created_by,created_at,updated_at)
            VALUES('{version}','{item}',1,'Test',jsonb_build_object('state',jsonb_build_object('workingHours','{hours}')),
              repeat('a',64),'Published','{adminId}',now(),'{adminId}',now(),now());
            SET session_replication_role=origin;
            """);
        return (item,version);
    }

    [PostgresFact]
    public async Task Category265_activation_requires_assignment_approval_and_both_pinned_slots()
    {
        using var admin=await RoleClient("PlatformAdmin");
        var tenant=await SeedAiTenant();
        using var org=await RoleClient("OrganizationUser",tenant.Org);
        var form=Rules265("Test market");
        await Api265(org,HttpMethod.Post,Categories265,403,form);
        var key=Guid.NewGuid().ToString();
        var results=await Task.WhenAll(Enumerable.Range(0,2).Select(_=>Api265(admin,HttpMethod.Post,Categories265,201,form,key:key)));
        Assert.True(JsonNode.DeepEquals(results[0],results[1]));
        var row=results[0];
        var code=row["code"]!.ToString();
        var url=Categories265+"/"+code;
        var vid=Guid.Parse(row["latest"]!["versionId"]!.ToString());
        Assert.False(row["isActive"]!.GetValue<bool>());
        Assert.Null(await Assignee(vid));
        var activate=new { label="Test market",isActive=true,ruleKey=(string?)null };
        var tag=row["etag"]!.ToString();
        Assert.Equal("CATEGORY_NOT_READY",(await Api265(admin,HttpMethod.Put,url,422,activate,tag))["code"]!.ToString());
        await Api265(admin,HttpMethod.Post,url+"/versions",409,Rules265(),tag);
        await Api265(admin,HttpMethod.Post,Categories265,409,Rules265("Another"),key:key);
        await Api265(admin,HttpMethod.Post,Categories265,409,Rules265("  TEST   market "));
        var newBuilding=new { name="Market",buildingType=code,totalFloors=100,floorAreaSquareMeters=1500 };
        Assert.Equal(400,(int)(await PostBuilding(org,newBuilding)).StatusCode);
        var review=$"/api/expert/reviews/{vid}";
        await Api265(admin,HttpMethod.Post,review+"/approve",403,new {},"\"1\"");
        using var first=await RoleClient("FireSafetyExpert");
        var queue=await Api265(first,HttpMethod.Get,"/api/expert/reviews?kind=BuildingCategory");
        Assert.Contains("BuildingCategory",queue["supportedKinds"]!.ToString());
        Assert.Single(queue["items"]!.AsArray());
        Assert.Equal(await UserId(first),await Assignee(vid));
        var detail=await Api265(first,HttpMethod.Get,review);
        Assert.Null(detail["buildingCategory"]!["current"]);
        Assert.Equal("AreaOnly",detail["buildingCategory"]!["proposed"]!["calculation"]!.ToString());
        Assert.Null(detail["review"]!["organizationId"]);
        await Api265(first,HttpMethod.Get,review+"/preview",404);
        using var second=await RoleClient("FireSafetyExpert");
        await Api265(second,HttpMethod.Post,review+"/approve",403,new {},"\"1\"");
        Assert.True((await admin.SendAsync(Reassign(vid,await UserId(second),"Second opinion"))).IsSuccessStatusCode);
        await Api265(first,HttpMethod.Post,review+"/approve",403,new {},"\"1\"");
        await Api265(second,HttpMethod.Post,review+"/approve",412,new {},"\"1\"");
        var approveKey=Guid.NewGuid().ToString();
        for (var j=0;j<2;j++) await Api265(second,HttpMethod.Post,review+"/approve",200,new {},"\"2\"",approveKey);
        Assert.Equal(1L,await ScalarAsync($"SELECT count(*) FROM audit_logs WHERE target_id='{vid}' AND target_entity='BuildingCategoryVersion'"));
        var approved=await Category265(admin,code);
        Assert.False(approved["isActive"]!.GetValue<bool>());
        Assert.Equal(2,approved["activationBlockers"]!.AsArray().Count);
        var slots=url+"/templates";
        tag=(await Api265(admin,HttpMethod.Get,slots))["etag"]!.ToString();
        var day=await Template265("InHours");
        var night=await Template265("OffHours");
        await Api265(admin,HttpMethod.Put,slots,422,new { inHoursTemplateVersionId=night.Version,offHoursTemplateVersionId=day.Version },tag);
        var pair=new { inHoursTemplateVersionId=day.Version,offHoursTemplateVersionId=night.Version };
        var linked=await Api265(admin,HttpMethod.Put,slots,200,pair,tag);
        await Api265(admin,HttpMethod.Put,url,412,activate,tag);
        var active=await Api265(admin,HttpMethod.Put,url,200,activate,linked["etag"]!.ToString());
        var hide=$"/api/admin/library/items/{day.Item}";
        var conflict=await Api265(admin,HttpMethod.Patch,hide,409,new { isActive=false },"\"1\"");
        Assert.Equal("TEMPLATE_IN_USE",conflict["code"]!.ToString());
        Assert.Contains("Kiểm thử diện tích",(await Api265(org,HttpMethod.Get,"/api/building-categories"))["items"]!.AsArray().Single(x=>x!["code"]!.ToString()==code)!["scopeNote"]!.ToString());
        var building=await Api265(org,HttpMethod.Post,"/api/buildings",201,newBuilding);
        Assert.Equal("Group2",building["riskGroup"]!.ToString());
        Assert.Equal("Group2",(await Api265(org,HttpMethod.Get,"/api/buildings/"+building["id"]))["riskGroup"]!.ToString());
        var disabled=await Api265(admin,HttpMethod.Put,url,200,new { label="Market",isActive=false },active["etag"]!.ToString());
        await Api265(admin,HttpMethod.Patch,hide,200,new {isActive=false},"\"1\"");
        await Api265(admin,HttpMethod.Put,url,422,activate,disabled["etag"]!.ToString());
        Assert.Equal(400,(int)(await PostBuilding(org,newBuilding)).StatusCode);
        Assert.Equal("Group2",(await Api265(org,HttpMethod.Get,"/api/buildings/"+building["id"]))["riskGroup"]!.ToString());
    }

    [PostgresFact]
    public async Task Category265_invalid_rules_future_date_rejection_and_resubmission()
    {
        using var admin=await RoleClient("PlatformAdmin");
        using var expert=await RoleClient("FireSafetyExpert");
        foreach(var (path,value) in new (string,JsonNode?)[] {
            ("label"," "),("calculation","Beds"),("scopeNote",new string('x',501)),("legal.sourceUrl","http://example.test"),
            ("legal.document",""),("legal.document","bad\0text"),("legal.section"," "),("legal.effectiveDate","2025-02-29"),("group1.floors",1),
            ("group2.areaSquareMeters",3000),("group2.areaSquareMeters",3001),("group1.areaSquareMeters",10000001),
            ("group1.areaSquareMeters",1500.001m),("group2.areaSquareMeters",0),("group1.areaSquareMeters",null)
        })
        {
            var form=Rules265("Test");
            var fields=path.Split('.');
            (fields.Length==1 ? form : form[fields[0]]!)[fields[^1]]=value;
            var err=await Api265(admin,HttpMethod.Post,Categories265,422,form);
            Assert.NotNull(err["errors"]![path]);
        }
        var floorRules=Rules265("Test");
        floorRules["calculation"]="FloorsOrArea";
        floorRules["group1"]!["floors"]=5;
        floorRules["group2"]!["floors"]=5;
        Assert.NotNull((await Api265(admin,HttpMethod.Post,Categories265,422,floorRules))["errors"]!["group2.floors"]);
        floorRules["group1"]!["floors"]=7.5m;
        Assert.NotNull((await Api265(admin,HttpMethod.Post,Categories265,422,floorRules))["errors"]!["group1.floors"]);
        var row=await Api265(admin,HttpMethod.Post,Categories265,201,Rules265("Test"));
        var code=row["code"]!.ToString();
        var reject="/api/expert/reviews/"+row["latest"]!["versionId"]+"/reject";
        await Api265(expert,HttpMethod.Post,reject,400,new {reason=" " },"\"1\"");
        await Api265(expert,HttpMethod.Post,reject,200,new {reason="Check source" },"\"1\"");
        var rejected=await Category265(admin,code);
        Assert.Equal("Check source",rejected["latest"]!["reason"]!.ToString());
        var next=await Api265(admin,HttpMethod.Post,Categories265+"/"+code+"/versions",201,Rules265(date:"2999-01-01"),rejected["etag"]!.ToString());
        await Api265(expert,HttpMethod.Post,"/api/expert/reviews/"+next["latest"]!["versionId"]+"/approve",200,new {},"\"1\"");
        Assert.Contains("NotEffective",(await Category265(admin,code))["activationBlockers"]!.ToString());
        Assert.Null(await ScalarAsync($"SELECT (bc265_current('{code}')).id WHERE (bc265_current('{code}')).id IS NOT NULL"));
        Assert.False((bool)(await ScalarAsync("SELECT has_function_privilege('fire3d_api','bc265_review(text,uuid,uuid,jsonb,text,bigint)','execute')"))!);
        Assert.False((bool)(await ScalarAsync("SELECT has_table_privilege('fire3d_api','building_category_versions','update')"))!);
        var ex=await Assert.ThrowsAsync<PostgresException>(()=>ExecuteAsync($"UPDATE building_category_versions SET rules='{{}}' WHERE category_code='{code}'"));
        Assert.Equal("55000",ex.SqlState);
    }

    [PostgresFact]
    public async Task Category265_replacing_effective_rules_preserves_confirmation_and_invalidates_stale_tags()
    {
        var g=await Review3InventoryGeometry();
        await ExecuteAsync($"UPDATE buildings SET building_type='Apartment',total_floors=6,floor_area_square_meters=1000 WHERE id='{g.Building}'");
        using var admin=await RoleClient("PlatformAdmin");
        using var expert=await RoleClient("FireSafetyExpert");
        var url=$"/api/buildings/{g.Building}/facility-confirmations";
        var read=url+"?revisionId="+g.Revision;
        var before=await Api265(admin,HttpMethod.Get,read);
        var input=new { sourceRevisionId=g.Revision,sourceAttemptId=before["sourceAttemptId"]!.GetValue<Guid>(),reason="Kiểm tra thực tế" };
        var key=Guid.NewGuid().ToString();
        var saved=await Api265(admin,HttpMethod.Post,url,200,input,before["etag"]!.ToString(),key);
        var oldTag=saved["etag"]!.ToString();
        var cat=await Category265(admin,"Apartment");
        var versions=Categories265+"/Apartment/versions";
        var req=Guid.NewGuid().ToString();
        var proposed=await Api265(admin,HttpMethod.Post,versions,201,Rules265(),cat["etag"]!.ToString(),req);
        var vid=proposed["latest"]!["versionId"]!.ToString();
        var review="/api/expert/reviews/"+vid;
        var content=(await Api265(expert,HttpMethod.Get,review))["buildingCategory"]!;
        Assert.Equal("FloorsOrArea",content["current"]!["calculation"]!.ToString());
        Assert.True(content["affectedBuildings"]!.GetValue<int>()>0);
        Assert.Equal(oldTag,(await Api265(admin,HttpMethod.Get,read))["etag"]!.ToString());
        await Api265(expert,HttpMethod.Post,review+"/approve",200,new {},"\"1\"");
        Assert.True(JsonNode.DeepEquals(proposed,await Api265(admin,HttpMethod.Post,versions,201,Rules265(),cat["etag"]!.ToString(),req)));
        var changed=await Api265(admin,HttpMethod.Get,read);
        Assert.NotEqual(oldTag,changed["etag"]!.ToString());
        Assert.Equal("Group2",changed["current"]!["riskGroup"]!.ToString());
        var snapshot=await ScalarAsync($"SELECT dossier_risk_snapshot(b,'{g.Revision}')->>'riskGroup' FROM buildings b WHERE id='{g.Building}'");
        Assert.Equal("Group2",snapshot);
        Assert.Equal("BelowThreshold",await ScalarAsync("SELECT bc265_risk('Apartment',6,1000)"));
        Assert.Equal(DBNull.Value,await ScalarAsync("SELECT bc265_risk('Apartment',200,NULL)"));
        await Api265(admin,HttpMethod.Post,url,412,input,oldTag);
        Assert.True(JsonNode.DeepEquals(saved,await Api265(admin,HttpMethod.Post,url,200,input,before["etag"]!.ToString(),key)));
        var after=await Api265(admin,HttpMethod.Post,url,200,input,changed["etag"]!.ToString());
        Assert.Equal("BelowThreshold",after["current"]!["riskGroup"]!.ToString());
        Assert.Equal(vid,after["current"]!["categoryVersionId"]!.ToString());
        Assert.Equal(vid,after["current"]!["riskRuleVersion"]!.ToString());
        Assert.Equal(2,after["history"]!.AsArray().Count);
    }
}
