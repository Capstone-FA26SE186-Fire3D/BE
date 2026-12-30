using System.Text.Json.Nodes;
using Xunit;

namespace Fire3D.AuthTests;

public sealed partial class AuthIntegrationTests
{
    [PostgresFact]
    public async Task Category265_lifecycle_keeps_pending_and_future_rules_private_and_checks_both_template_slots()
    {
        await Automatic268();
        using var admin = await RoleClient("PlatformAdmin");
        using var expert = await RoleClient("FireSafetyExpert");
        using var org = await RoleClient("OrganizationUser", (await SeedAiTenant()).Org);
        using var trainee = await RoleClient("Trainee");
        var today = (string)(await ScalarAsync("SELECT (now() AT TIME ZONE 'Asia/Ho_Chi_Minh')::date::text"))!;
        var rules = Rules265("Threshold fixture", today);
        rules["calculation"] = "FloorsOrArea";
        rules["group1"]!["floors"] = 7;
        rules["group2"]!["floors"] = 5;
        var row = await Api265(admin, HttpMethod.Post, Categories265, 201, rules);
        var code = row["code"]!.ToString();
        var path = Categories265 + "/" + code;
        var id = row["latest"]!["versionId"]!.ToString();
        var review = "/api/expert/reviews/" + id;
        foreach (var client in new[] { org, trainee })
        {
            await Api265(client, HttpMethod.Get, Categories265, 403);
            await Api265(client, HttpMethod.Get, review, 403);
            await Api265(client, HttpMethod.Post, review + "/approve", 403, new {}, "\"1\"");
        }
        const string catalog = "/api/building-categories";
        Assert.DoesNotContain(code, (await Api265(org, HttpMethod.Get, catalog)).ToJsonString());
        Assert.Equal(0, (await Api265(expert, HttpMethod.Get, review))["buildingCategory"]!["affectedBuildings"]!.GetValue<int>());
        await Api265(expert, HttpMethod.Post, review + "/approve", 200, new {}, "\"1\"");
        await Api265(expert, HttpMethod.Post, review + "/reject", 409, new { reason = "Second decision" }, "\"2\"");
        Assert.Equal(1L, await ScalarAsync($"SELECT count(*) FROM audit_logs WHERE target_id='{id}' AND target_entity='BuildingCategoryVersion'"));
        var day = await Published268(code, "InHours");
        var night = await Published268(code, "OffHours");
        var ready = await Category265(admin, code);
        Counts268(ready, 1, 1);
        var active = await Api265(admin, HttpMethod.Put, path, 200,
            new { label = "Threshold fixture", isActive = true, ruleKey = (string?)null }, ready["etag"]!.ToString());
        foreach (var (floors, area, expected) in new[] {
            (4, 1499.99m, "BelowThreshold"), (5, 1m, "Group2"), (1, 1500m, "Group2"),
            (6, 2999.99m, "Group2"), (7, 1m, "Group1"), (1, 3000m, "Group1") })
        {
            var value = FormattableString.Invariant($"SELECT bc265_risk('{code}',{floors},{area})");
            Assert.Equal(expected, await ScalarAsync(value));
        }

        var proposed = Rules265(date: "2999-01-01");
        proposed["scopeNote"] = "Future proposal";
        var next = await Api265(admin, HttpMethod.Post, path + "/versions", 201, proposed, active["etag"]!.ToString());
        var nextReview = "/api/expert/reviews/" + next["latest"]!["versionId"];
        for (var step = 0; step < 2; step++)
        {
            if (step == 1) await Api265(expert, HttpMethod.Post, nextReview + "/approve", 200, new {}, "\"1\"");
            var published = (await Api265(org, HttpMethod.Get, catalog))["items"]!.AsArray()
                .Single(x => x!["code"]!.ToString() == code)!;
            Assert.Equal("FloorsOrArea", published["calculation"]!.ToString());
            Assert.DoesNotContain("Future proposal", published.ToJsonString());
            Assert.Equal(id, (await Category265(admin, code))["approved"]!["versionId"]!.ToString());
            Assert.Equal("Group1", await ScalarAsync($"SELECT bc265_risk('{code}',7,1)"));
            var item = step == 0 ? day : night;
            var error = await Api265(admin, HttpMethod.Patch, Items268 + "/" + item.Item, 409, new { isActive = false }, "\"1\"");
            Assert.Equal("TEMPLATE_IN_USE", error["code"]!.ToString());
        }
    }

    [PostgresFact]
    public async Task Category265_lifecycle_does_not_infer_missing_legacy_confirmation_fields_from_new_rules()
    {
        var g = await Review3InventoryGeometry();
        await ExecuteAsync($"UPDATE buildings SET building_type='Apartment',total_floors=6,floor_area_square_meters=1000 WHERE id='{g.Building}'");
        using var admin = await RoleClient("PlatformAdmin");
        using var expert = await RoleClient("FireSafetyExpert");
        var url = $"/api/buildings/{g.Building}/facility-confirmations";
        var read = url + "?revisionId=" + g.Revision;
        var source = await Api265(admin, HttpMethod.Get, read);
        var saved = await Api265(admin, HttpMethod.Post, url, 200, new
        {
            sourceRevisionId = g.Revision, sourceAttemptId = source["sourceAttemptId"]!.GetValue<Guid>(),
            reason = "Legacy fixture"
        }, source["etag"]!.ToString());
        var id = saved["current"]!["id"]!.GetValue<Guid>();
        // Recreate a row from before risk snapshots existed. Disable immutability only for fixture setup.
        await ExecuteAsync($"""
            SET session_replication_role=replica;
            UPDATE building_facility_confirmations SET risk_group=NULL,risk_rule_version=NULL,category_version_id=NULL WHERE id='{id}';
            RESET session_replication_role
            """);
        var category = await Category265(admin, "Apartment");
        var proposal = await Api265(admin, HttpMethod.Post, Categories265 + "/Apartment/versions", 201,
            Rules265(), category["etag"]!.ToString());
        await Api265(expert, HttpMethod.Post, "/api/expert/reviews/" + proposal["latest"]!["versionId"] + "/approve", 200, new {}, "\"1\"");
        Assert.Equal("BelowThreshold", await ScalarAsync("SELECT bc265_risk('Apartment',6,1000)"));
        var info = await Api265(admin, HttpMethod.Get, read);
        var current = info["current"]!;
        Assert.Equal(id, current["id"]!.GetValue<Guid>());
        Assert.Null(current["categoryVersionId"]);
        var hazard = (await Api265(admin, HttpMethod.Get, $"/api/buildings/{g.Building}/plan-dossier"))["hazard"]!;
        Assert.Equal(id, hazard["confirmationId"]!.GetValue<Guid>());
        foreach (var item in new[] { current, Assert.Single(info["history"]!.AsArray())!, hazard })
        {
            Assert.Null(item["riskGroup"]);
            Assert.Null(item["riskRuleVersion"]);
        }
    }
}
