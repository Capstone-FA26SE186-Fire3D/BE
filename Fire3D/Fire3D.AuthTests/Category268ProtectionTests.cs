using System.Text.Json.Nodes;
using Xunit;

namespace Fire3D.AuthTests;

public sealed partial class AuthIntegrationTests
{
    private async Task<(Guid Item,Guid Version)> Published268(string code,string hours)
    {
        var seed=await Template265(hours);
        await ExecuteAsync($"UPDATE organization_library_items SET building_category_code='{code}' WHERE id='{seed.Item}'");
        return seed;
    }

    private async Task<Guid> Draft268(Guid item,int number,string? hours)
    {
        var id=Guid.NewGuid();
        var state = hours is null ? "{}" : new JsonObject { ["workingHours"]=hours }.ToJsonString();
        await ExecuteAsync($"""
            INSERT INTO organization_library_versions(id,item_id,version_number,name,payload,payload_hash,status,created_by,created_at,updated_at)
            VALUES('{id}','{item}',{number},'Test',jsonb_build_object('state','{state}'::jsonb),
             repeat('a',64),'Draft','{adminId}',now(),now())
            """);
        return id;
    }

    private static string Publish268(Guid version) => $"/api/admin/library/versions/{version}/publish";

    [PostgresFact]
    public async Task Category268_guard_publish_hours_hide_restore_and_lower_version()
    {
        using var admin=await RoleClient("PlatformAdmin");
        await Automatic268();
        var (item,_) = await Published268("School","InHours");
        var path=Items268+"/"+item;
        foreach(var hours in new string?[]{null,"bad"})
        {
            var draft=await Draft268(item,hours==null?2:3,hours);
            var bad=await Api265(admin,HttpMethod.Post,Publish268(draft),422,new {},"\"1\"");
            Assert.Equal("CONTENT_INVALID",bad["code"]!.ToString());
            Assert.NotNull(bad["errors"]!["payload.state.workingHours"]);
            Assert.Equal("$.payload.state.workingHours",bad["issues"]![0]!["path"]!.ToString());
            Assert.Equal(0L,await ScalarAsync($"SELECT count(*) FROM audit_logs WHERE target_id='{draft}'"));
        }
        var v4=await Draft268(item,4,"InHours");
        var v5=await Draft268(item,5,"OffHours");
        async Task<long> Revision() => (long)(await ScalarAsync("SELECT version FROM building_categories WHERE code='School'"))!;
        var rev=await Revision();
        for(int i=0;i<2;i++) await Api265(admin,HttpMethod.Post,Publish268(v5),200,new {},"\"1\"","publish-5");
        await Api265(admin,HttpMethod.Post,Publish268(v4),200,new {},"\"1\"");
        Assert.Equal(rev+1,await Revision());
        Assert.Equal(1L,await ScalarAsync($"SELECT count(*) FROM audit_logs WHERE target_id='{v5}'"));
        Assert.Equal(v5.ToString(),(await Api265(admin,HttpMethod.Get,path))["latestPublished"]!["id"]!.ToString());
        await Api265(admin,HttpMethod.Patch,path,428,new {isActive=false});
        await Api265(admin,HttpMethod.Patch,path,412,new {isActive=false},"\"1\"");
        await Api265(admin,HttpMethod.Patch,path,200,new {isActive=false},"\"3\"");
        Assert.Equal(rev+2,await Revision());
        await Api265(admin,HttpMethod.Patch,path,200,new {isActive=true},"\"4\"");
        Assert.Equal(rev+3,await Revision());
    }
}
