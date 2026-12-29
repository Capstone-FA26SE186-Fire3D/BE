using System.Text.Json;
using System.Text.Json.Nodes;
using Fire3D.Application.Buildings;
using Xunit;

namespace Fire3D.AuthTests;

public sealed partial class AuthIntegrationTests
{
    private static void Counts268(JsonNode row,int day,int night)
    {
        Assert.Equal(day,row["templateCounts"]!["inHours"]!.GetValue<int>());
        Assert.Equal(night,row["templateCounts"]!["offHours"]!.GetValue<int>());
    }

    [PostgresFact]
    public async Task Category268_automatic_activation_checks_hours_approval_and_latest_etag()
    {
        await Automatic268();
        using var admin=await RoleClient("PlatformAdmin");
        using var expert=await RoleClient("FireSafetyExpert");
        var row=await Api265(admin,HttpMethod.Post,Categories265,201,Rules265("Workshop"));
        var code=row["code"]!.ToString();
        var path=Categories265+"/"+code;
        var activate=new {label="Workshop",isActive=true,ruleKey=(string?)null};
        Counts268(row,0,0);
        Assert.Equal(3,row["activationBlockers"]!.AsArray().Count);
        async Task<Guid> Add(string name,string hours)
        {
            var item=await Api265(admin,HttpMethod.Post,Items268,201,New268(name,code));
            var id=Guid.Parse(item["id"]!.ToString());
            var draft=await Draft268(id,1,hours);
            await Api265(admin,HttpMethod.Post,Publish268(draft),200,new {},"\"1\"");
            return id;
        }
        var day=await Add("DAY","InHours");
        var one=await Category265(admin,code);
        Counts268(one,1,0);
        Assert.Contains("MissingOffHoursTemplate",one["activationBlockers"]!.ToString());
        Assert.DoesNotContain("MissingInHoursTemplate",one["activationBlockers"]!.ToString());
        var night=await Add("NIGHT","OffHours");
        var both=await Category265(admin,code);
        Counts268(both,1,1);
        Assert.False(both["isActive"]!.GetValue<bool>());
        Assert.Equal("NotApproved",Assert.Single(both["activationBlockers"]!.AsArray())!.ToString());
        await Api265(admin,HttpMethod.Put,path,412,activate,one["etag"]!.ToString());
        Assert.Equal("TEMPLATE_LINKING_AUTOMATIC",(await Api265(admin,HttpMethod.Put,path+"/templates",409,
            new {inHoursTemplateVersionId=(Guid?)null,offHoursTemplateVersionId=(Guid?)null},one["etag"]!.ToString()))["code"]!.ToString());
        await Api265(admin,HttpMethod.Put,path,422,activate,both["etag"]!.ToString());
        await Api265(expert,HttpMethod.Post,"/api/expert/reviews/"+row["latest"]!["versionId"]+"/approve",200,new {},"\"1\"");
        var ready=await Category265(admin,code);
        Assert.Empty(ready["activationBlockers"]!.AsArray());
        Assert.False(ready["isActive"]!.GetValue<bool>());
        var tag=ready["etag"]!.ToString();
        Assert.Equal("TEMPLATE_LINKING_AUTOMATIC",(await Api265(admin,HttpMethod.Put,path+"/templates",409,
            new {inHoursTemplateVersionId=(Guid?)null,offHoursTemplateVersionId=(Guid?)null},tag))["code"]!.ToString());
        var active=await Api265(admin,HttpMethod.Put,path,200,activate,tag);
        var draft2=await Draft268(night,2,"InHours");
        var refused=await Api265(admin,HttpMethod.Post,Publish268(draft2),409,new {},"\"1\"");
        Assert.Equal("TEMPLATE_IN_USE",refused["code"]!.ToString());
        Assert.Equal(1L,await ScalarAsync($"SELECT count(*) FROM organization_library_versions WHERE id='{draft2}' AND status='Draft' AND revision=1"));
        foreach(var id in new[]{night,day})
            await Api265(admin,HttpMethod.Patch,Items268+"/"+id,409,new {isActive=false},"\"2\"");
        Assert.Equal(active["etag"]!.ToString(),(await Category265(admin,code))["etag"]!.ToString());
        await Add("NIGHT2","OffHours");
        await Api265(admin,HttpMethod.Post,Publish268(draft2),200,new {},"\"1\"");
        Counts268(await Category265(admin,code),2,1);
        var catalog=(await Api265(admin,HttpMethod.Get,Categories265)).Deserialize<AdminCategoryCatalog>(
            new JsonSerializerOptions(JsonSerializerDefaults.Web){UnmappedMemberHandling=System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow});
        Assert.True(catalog!.SupportsTemplateCategories);
        Assert.Empty(catalog.Items.Single(x=>x.Code=="School").ActivationBlockers);
        Assert.Empty(catalog.Items.Single(x=>x.Code=="Apartment").ActivationBlockers);
    }
}
