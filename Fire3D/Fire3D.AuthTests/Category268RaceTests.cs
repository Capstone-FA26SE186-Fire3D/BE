using System.Net.Http.Json;
using Xunit;

namespace Fire3D.AuthTests;

public sealed partial class AuthIntegrationTests
{
    private static async Task<int> Send268(HttpClient client,HttpMethod method,string path,object body,string tag,string? key=null)
    {
        using var req=new HttpRequestMessage(method,path) {Content=JsonContent.Create(body)};
        req.Headers.TryAddWithoutValidation("If-Match",tag);
        req.Headers.TryAddWithoutValidation("Idempotency-Key",key??Guid.NewGuid().ToString());
        using var reply=await client.SendAsync(req);
        return (int)reply.StatusCode;
    }

    [PostgresFact]
    public async Task Category268_two_admins_cannot_remove_last_slot_or_publish_it_away()
    {
        await Automatic268();
        using var a=await RoleClient("PlatformAdmin");
        using var b=await RoleClient("PlatformAdmin");
        using var expert=await RoleClient("FireSafetyExpert");
        var row=await Api265(a,HttpMethod.Post,Categories265,201,Rules265("Arena"));
        var code=row["code"]!.ToString();
        await Api265(expert,HttpMethod.Post,"/api/expert/reviews/"+row["latest"]!["versionId"]+"/approve",200,new {},"\"1\"");
        var path=Categories265+"/"+code;
        var (day1,_) = await Published268(code,"InHours");
        var (day2,_) = await Published268(code,"InHours");
        var (night,_) = await Published268(code,"OffHours");
        var activate=new {label="Arena",isActive=true,ruleKey=(string?)null};
        var hide=new {isActive=false};
        var tag=(await Category265(a,code))["etag"]!.ToString();
        var activation=await Task.WhenAll(
            Send268(a,HttpMethod.Put,path,activate,tag),
            Send268(b,HttpMethod.Patch,Items268+"/"+night,hide,"\"1\""));
        if (activation[0]==200)
            Assert.Equal(409,activation[1]);
        else
        {
            Assert.Equal(412,activation[0]);
            Assert.Equal(200,activation[1]);
            await Api265(b,HttpMethod.Patch,Items268+"/"+night,200,new {isActive=true},"\"2\"");
            await Api265(a,HttpMethod.Put,path,200,activate,(await Category265(a,code))["etag"]!.ToString());
        }

        var pair=await Task.WhenAll(
            Send268(a,HttpMethod.Patch,Items268+"/"+day1,hide,"\"1\""),
            Send268(b,HttpMethod.Patch,Items268+"/"+day2,hide,"\"1\""));
        Assert.Equal(new[] {200,409},pair.Order().ToArray());
        Counts268(await Category265(a,code),1,1);
        var hidden=pair[0]==200?day1:day2;
        var kept=hidden==day1?day2:day1;
        await Api265(a,HttpMethod.Patch,Items268+"/"+hidden,200,new {isActive=true},"\"2\"");
        var v=await Draft268(kept,2,"OffHours");
        var conflicting=await Task.WhenAll(
            Send268(a,HttpMethod.Patch,Items268+"/"+hidden,hide,"\"3\""),
            Send268(b,HttpMethod.Post,Publish268(v),new {},"\"1\""));
        Assert.Equal(new[] {200,409},conflicting.Order().ToArray());
        var final=await Category265(a,code);
        Counts268(final,1,conflicting[0]==200?1:2);
        Assert.Empty(final["activationBlockers"]!.AsArray());
        Assert.True(final["isActive"]!.GetValue<bool>());

        // Disabling removes the last-slot constraint.
        await Api265(a,HttpMethod.Put,path,200,new {label="Arena",isActive=false,ruleKey=(string?)null},final["etag"]!.ToString());
        var survivor=conflicting[0]==200?kept:hidden;
        await Api265(a,HttpMethod.Patch,Items268+"/"+survivor,200,hide,conflicting[0]==200?"\"1\"":"\"3\"");
        Assert.Contains("MissingInHoursTemplate",(await Category265(a,code))["activationBlockers"]!.ToString());
    }
}
