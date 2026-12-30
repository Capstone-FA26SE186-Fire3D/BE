using System.Net;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using System.Text.Json;
using System.Text.Json.Nodes;
using Fire3D.Application.Ai;
using Fire3D.Infrastructure.Ai;
using Fire3D.Application.Scenarios.Commands.ValidateScenarioDraft;
using Xunit;

namespace Fire3D.AuthTests;

public sealed partial class AuthIntegrationTests
{
    private static object ContextQuestion(ChargeFixture f, Guid building, Guid? prior = null)
    {
        var request = JsonSerializer.SerializeToNode(AnswerInput(f.Source))!.AsObject();
        request["request"]!["context"] = new JsonObject { ["version"] = 1, ["buildingId"] = building };
        if (prior.HasValue)
            request["request"]!["history"] = new JsonObject
            {
                ["version"] = 1, ["maxTokens"] = 500, ["requestIds"] = new JsonArray(prior.Value)
            };
        return request;
    }

    private async Task ConfigureContext(ChargeFixture f)
    {
        await SeedAiGrant(f.Tenant.Org, 32000);
        var config = await f.Gates.AdminAsync("SetBudget", adminId, f.Admin, Guid.Empty,
            BudgetTerms(), "context-budget", null, default);
        Assert.True(config.IsSuccess, config.Error?.Code);
    }

    private static JsonObject ContextResponse(Guid id, Guid source, int history = 0)
    {
        var body = ChargeResponse(id, source, "Answered");
        body["usage"]!["context_tokens"] = 6;
        body["usage"]!["history_tokens"] = history;
        body["usage"]!["history_pairs"] = history > 0 ? 1 : 0;
        return body;
    }

    [PostgresFact]
    public Task Org_context_general_history_is_actor_bound_and_reserves_room_for_output() =>
        WithChargeFixture(async f =>
        {
            var u = f.Tenant;
            await SeedAiGrant(u.Org, 32000);
            var budget = await f.Gates.AdminAsync("SetBudget", adminId, f.Admin, Guid.Empty,
                BudgetTerms() with { MaxOutput = 7980 }, "tiny", null, default);
            Assert.True(budget.IsSuccess, budget.Error?.Code);
            var limits = await f.Gates.OrganizationAsync("Limits", u.User, u.Family, Guid.Empty,
                new { answer = true, answerHistory = true }, null, default);
            Assert.Equal(20, limits.Value.GetProperty("items")[0].GetProperty("maxHistoryTokens").GetInt32());

            var first = await f.Gates.OrganizationAsync("Submit", u.User, u.Family, Guid.Empty,
                AnswerInput(f.Source), "plain", default);
            var id = first.Value.GetProperty("requestId").GetGuid();
            var fake = new FakeFastApi { Respond = (_, _) => FakeFastApi.Json(ChargeResponse(id, f.Source, "Answered")) };
            var worker = AiWorker(f.Runtime, fake, supplements: true);
            Assert.True(await worker.RunOnceAsync(default));
            Assert.Null(Assert.Single(fake.Calls).Body!["supplement"]);

            var ask = JsonSerializer.SerializeToNode(AnswerInput(f.Source))!;
            JsonNode Follow(int cap)
            {
                ask["request"]!["history"] = JsonSerializer.SerializeToNode(new OrganizationHistory(1, [id], cap), JsonSerializerOptions.Web);
                return ask;
            }
            var (other, family) = await SeedOrganizationUser(u.Org);
            var forbidden = await f.Gates.OrganizationAsync("Submit", other, family, Guid.Empty, Follow(20), "foreign", default);
            Assert.Equal("AI_CONTEXT_NOT_FOUND", forbidden.Error?.Code);
            var over = await f.Gates.OrganizationAsync("Submit", u.User, u.Family, Guid.Empty, Follow(21), "over", default);
            Assert.Equal("AI_CONTEXT_UNAVAILABLE", over.Error?.Code);
            var second = await f.Gates.OrganizationAsync("Submit", u.User, u.Family, Guid.Empty, Follow(20), "follow", default);
            Assert.True(second.IsSuccess, second.Error?.Code);
            var next = second.Value.GetProperty("requestId").GetGuid();
            var body = ContextResponse(next, f.Source, 7);
            body["usage"]!["context_tokens"] = 0;
            body["usage"]!["provider_units"] = 31;
            body["usage"]!["input_tokens"] = 21;
            body["usage"]!["calls"]![0]!["input_tokens"] = 21;
            fake.Respond = (_, _) => FakeFastApi.Json(body);
            Assert.True(await worker.RunOnceAsync(default));
            var data = fake.Calls[1].Body!["supplement"]!;
            Assert.Null(data["context"]);
            Assert.Equal(20, data["max_history_tokens"]!.GetValue<int>());
            Assert.Equal("NeedsReconcile", await ScalarAsync($"SELECT status FROM ai_requests WHERE id='{next}'"));
            Assert.Equal(8000L, await AllocationUnits(next, "Reserved"));
        }, 8000);

    [PostgresFact]
    public Task Org_context_dispatches_one_scoped_pair_and_rechecks_versions() =>
        WithChargeFixture(async f =>
        {
            var user = f.Tenant;
            var question = ContextQuestion(f, user.Building);
            var unavailable = await f.Gates.OrganizationAsync("Submit", user.User, user.Family, Guid.Empty, question, "off", default);
            Assert.Equal("AI_CONTEXT_UNAVAILABLE", unavailable.Error?.Code);
            await ConfigureContext(f);
            var limits = await f.Gates.OrganizationAsync("Limits", user.User, user.Family, Guid.Empty,
                new { answer = true, answerHistory = true }, null, default);
            var item = limits.Value.GetProperty("items")[0];
            Assert.Equal(1, item.GetProperty("contextVersion").GetInt32());
            Assert.Equal(1, item.GetProperty("maxHistoryPairs").GetInt32());
            var other = await SeedAiTenant();
            var foreign = await f.Gates.OrganizationAsync("Submit", user.User, user.Family, Guid.Empty,
                ContextQuestion(f, other.Building), "cross", default);
            Assert.Equal("AI_CONTEXT_NOT_FOUND", foreign.Error?.Code);
            Assert.Equal(40000L, await ChargeBalance(f));

            var first = await f.Gates.OrganizationAsync("Submit", user.User, user.Family, Guid.Empty, question, "first", default);
            Assert.True(first.IsSuccess, first.Error?.Code);
            var id = first.Value.GetProperty("requestId").GetGuid();
            var fake = new FakeFastApi { Respond = (_, _) => FakeFastApi.Json(ContextResponse(id, f.Source)) };
            var worker = AiWorker(f.Runtime, fake, supplements: true);
            Assert.True(await worker.RunOnceAsync(default));
            var body = Assert.Single(fake.Calls).Body!;
            Assert.Equal(1, body["accounting"]!["max_calls"]!.GetValue<int>());
            Assert.Null(body["supplement"]!["history"]);
            Assert.Equal("declared", body["supplement"]!["context"]!["source"]!.GetValue<string>());
            Assert.DoesNotContain("_family", body.ToJsonString());
            var read = await f.Gates.OrganizationAsync("Get", user.User, user.Family, id, new { history = true }, null, default);
            Assert.Equal("Succeeded", read.Value.GetProperty("status").GetString());
            Assert.True(read.Value.GetProperty("historyEligible").GetBoolean());

            var follow = ContextQuestion(f, user.Building, id);
            var second = await f.Gates.OrganizationAsync("Submit", user.User, user.Family, Guid.Empty, follow, "second", default);
            Assert.True(second.IsSuccess, second.Error?.Code);
            var next = second.Value.GetProperty("requestId").GetGuid();
            var replay = await f.Gates.OrganizationAsync("Submit", user.User, user.Family, Guid.Empty, follow, "second", default);
            Assert.Equal(next, replay.Value.GetProperty("requestId").GetGuid());
            fake.Respond = (_, _) => FakeFastApi.Json(ContextResponse(next, f.Source, 7));
            Assert.True(await worker.RunOnceAsync(default));
            Assert.Equal(2, fake.Calls.Count);
            var pair = fake.Calls[1].Body!["supplement"]!["history"]!.AsObject();
            Assert.Equal(2, pair.Count);
            Assert.Equal("Where is the safe exit?", pair["question"]!.GetValue<string>());
            Assert.NotNull(pair["answer"]);
            Assert.Equal(39940L, await ChargeBalance(f));
            Assert.Equal("7", await ScalarAsync($"SELECT technical_usage->>'historyTokens' FROM ai_requests WHERE id='{next}'"));
            await ExecuteAsync($"UPDATE buildings SET updated_at=updated_at+interval '1 second' WHERE id='{user.Building}'");
            Assert.Equal("AI_CONTEXT_STALE", (await f.Gates.OrganizationAsync("Get", user.User, user.Family, next, new { }, null, default)).Error?.Code);
            Assert.Equal("AI_CONTEXT_STALE", (await f.Gates.OrganizationAsync("Submit", user.User, user.Family, Guid.Empty, follow, "second", default)).Error?.Code);
        }, 8000);

    [PostgresFact]
    public Task Org_context_releases_when_changed_before_dispatch_and_holds_on_invalid_report() =>
        WithChargeFixture(async f =>
        {
            await ConfigureContext(f);
            var u = f.Tenant;
            var question = ContextQuestion(f, u.Building);
            var first = await f.Gates.OrganizationAsync("Submit", u.User, u.Family, Guid.Empty, question, "a", default);
            Assert.True(first.IsSuccess, first.Error?.Code);
            await ExecuteAsync($"UPDATE buildings SET is_active=false WHERE id='{u.Building}'");
            var fake = new FakeFastApi();
            var worker = AiWorker(f.Runtime, fake, supplements: true);
            Assert.True(await worker.RunOnceAsync(default));
            Assert.Empty(fake.Calls);
            Assert.Equal(40000L, await ChargeBalance(f));
            await ExecuteAsync($"UPDATE buildings SET is_active=true WHERE id='{u.Building}'");
            var second = await f.Gates.OrganizationAsync("Submit", u.User, u.Family, Guid.Empty, question, "b", default);
            var id = second.Value.GetProperty("requestId").GetGuid();
            var body = ContextResponse(id, f.Source);
            body["usage"]!["context_tokens"] = 501;
            fake.Respond = (_, _) => FakeFastApi.Json(body);
            Assert.True(await worker.RunOnceAsync(default));
            Assert.Equal("NeedsReconcile", await ScalarAsync($"SELECT status FROM ai_requests WHERE id='{id}'"));
            Assert.Equal(8000L, await AllocationUnits(id,"Reserved"));
        }, 8000);

}

public sealed class OrganizationContextValidationTests
{
    [Theory]
    [InlineData("assumption.peoplePresent", "0", true)]
    [InlineData("assumption.peoplePresent", "-1", false)]
    [InlineData("assumption.peoplePresent", "100001", false)]
    [InlineData("workingHours", "\"OffHours\"", true)]
    [InlineData("workingHours", "\"unknown\"", false)]
    [InlineData("assumption", "{}", false)]
    [InlineData("phone", "\"123\"", false)]
    public void Org_context_editor_allowlist(string field, string json, bool valid)
    {
        var context = new OrganizationContext(1, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "\"7\"",
            Guid.NewGuid(), Changes: new() { [field] = JsonSerializer.Deserialize<JsonElement>(json) });
        var issues = new List<ScenarioDraftValidationIssue>();
        context.Validate(issues, null, null, null);
        Assert.Equal(valid, issues.Count == 0);
    }

    [Fact]
    public void Org_context_history_is_optional_bounded_and_off_by_default()
    {
        var options = new OrganizationAiOptions { Enabled = true, BaseUrl = "https://example.test" };
        Assert.False(options.AllowsHistory("Answer"));
        Assert.False(options.AllowsContext("ScenarioDraft"));
        Assert.True(new OrganizationHistory(1, []).IsValid);
        Assert.True(new OrganizationHistory(1, [Guid.NewGuid()], 500).IsValid);
        Assert.False(new OrganizationHistory(1, [Guid.NewGuid()], 501).IsValid);
        Assert.False(new OrganizationHistory(1, [Guid.NewGuid(),Guid.NewGuid()]).IsValid);
    }
}

public sealed partial class AuthIntegrationTests
{
    [PostgresFact]
    public async Task Org_context_pins_editor_etag_and_respects_approved_infrastructure()
    {
        var admin = await AdminFamily();
        var g = await SeedEditorGeometry();
        await SeedEditorCatalog();
        var org = (Guid)(await ScalarAsync($"SELECT organization_id FROM buildings WHERE id='{g.Building}'"))!;
        var (user, family) = await SeedOrganizationUser(org);
        using var web = await RoleClient("OrganizationUser", org);
        var infrastructure = (await ApprovedInfrastructure(web, g.Revision, g.Artifact))["id"]!.GetValue<Guid>();
        var scenario = Guid.NewGuid();
        var draft = Guid.NewGuid();
        await ExecuteAsync($$"""
            INSERT INTO scenarios(id,organization_id,building_id,name,created_by)
                VALUES ('{{scenario}}','{{org}}','{{g.Building}}','Demo','{{user}}');
            INSERT INTO scenario_drafts(id,scenario_id,organization_id,building_id,revision_id,infrastructure_id,draft_number,state,source,created_by)
                VALUES ('{{draft}}','{{scenario}}','{{org}}','{{g.Building}}','{{g.Revision}}','{{infrastructure}}',1,
                        '{"workingHours":"InHours","private":"must not send"}','manual','{{user}}');
            """);
        var etag = $"\"{await ScalarAsync($"SELECT xmin::text FROM scenario_drafts WHERE id='{draft}'")}\"";
        await SeedAiGrant(org, 8000);
        await WithAiRuntime(async runtime =>
        {
            await using var db = BuildingContext(runtime);
            var gates = new OrganizationAiGates(db);
            await ApprovedSource(gates, admin);
            Assert.True((await gates.AdminAsync("CreatePolicy", adminId, admin, Guid.Empty,
                new CreateAiPolicyRequest("ScenarioDraft","tokens",8000,1000,5),"draft",null,default)).IsSuccess);
            Assert.True((await gates.AdminAsync("SetBudget", adminId, admin, Guid.Empty,
                BudgetTerms(), "budget", null, default)).IsSuccess);
            object Request(string tag) => new
            {
                operation = "ScenarioDraft",
                request = new
                {
                    buildingId = g.Building, revisionId = g.Revision, infrastructureId = infrastructure,
                    prompt = "Who is present?", sources = Array.Empty<object>(),
                    context = new OrganizationContext(1,g.Building,scenario,draft,tag,g.Revision,infrastructure,
                        new() { ["assumption.peoplePresent"] = JsonSerializer.SerializeToElement(0) })
                }
            };
            var stale = await gates.OrganizationAsync("Submit",user,family,Guid.Empty,Request("\"0\""),"old",default);
            Assert.Equal("AI_CONTEXT_STALE", stale.Error?.Code);
            var submitted = await gates.OrganizationAsync("Submit",user,family,Guid.Empty,Request(etag),"new",default);
            Assert.True(submitted.IsSuccess, submitted.Error?.Code);
            var claim = await gates.WorkerAsync("Claim","fixture",null,null,new { },default);
            var payload = claim.GetProperty("result").GetProperty("payload");
            var extra = payload.GetProperty("supplement").GetProperty("context");
            Assert.Equal(0,extra.GetProperty("selected_changes").GetProperty("assumption.peoplePresent").GetInt32());
            Assert.False(extra.TryGetProperty("approved_item_count",out _));
            Assert.DoesNotContain("must not send",payload.GetRawText());
            Assert.Equal(infrastructure,payload.GetProperty("bim").GetProperty("infrastructure").GetProperty("id").GetGuid());
            await ExecuteAsync($"UPDATE scenario_drafts SET updated_at=now() WHERE id='{draft}'");
            var replay = await gates.OrganizationAsync("Submit",user,family,Guid.Empty,Request(etag),"new",default);
            Assert.Equal("AI_CONTEXT_STALE", replay.Error?.Code);
        });
    }
}

public sealed partial class AuthIntegrationTests
{
    [PostgresFact]
    public Task Org_context_http_opt_in_authorization_and_empty_history() =>
        WithChargeFixture(async f =>
        {
            await ConfigureContext(f);
            var u = f.Tenant;
            await ExecuteAsync($"UPDATE users SET password_hash=(SELECT password_hash FROM users WHERE id='{adminId}') WHERE id='{u.User}'");
            var token = (await LoginAsync($"ai-{u.User:N}@example.test")).AccessToken;
            using var legacy = WithAiAdapter();
            using var enabled = legacy.WithWebHostBuilder(b => b.ConfigureAppConfiguration((_, c) =>
                c.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["OrganizationAi:AnswerContextReady"] = "true",
                    ["OrganizationAi:AnswerHistoryReady"] = "true"
                })));
            using var old = legacy.CreateClient();
            using var http = enabled.CreateClient();
            old.DefaultRequestHeaders.Authorization = http.DefaultRequestHeaders.Authorization = new("Bearer",token);
            const string url = "/api/ai/organization/answer";
            const string question = "Where is the safe exit?";
            var context = new OrganizationContext(1,u.Building);
            var payload = new { context, question };
            var disabled = await AiSend(old,AiRequest(HttpMethod.Post,url,payload,"disabled"));
            Assert.Equal(HttpStatusCode.Conflict,disabled.Status);
            var limits = await AiSend(http,AiRequest(HttpMethod.Get,"/api/ai/organization/limits",null));
            Assert.Equal(500,limits.Body.GetProperty("items")[0].GetProperty("maxHistoryTokens").GetInt32());
            var tooMany = new { question, history = new OrganizationHistory(1,[Guid.NewGuid(),Guid.NewGuid()]) };
            Assert.Equal(HttpStatusCode.UnprocessableEntity,(await AiSend(http,AiRequest(HttpMethod.Post,url,tooMany,"many"))).Status);
            var empty = new { question, history = new OrganizationHistory(1,[]) };
            var first = await AiSend(http,AiRequest(HttpMethod.Post,url,empty,"empty"));
            Assert.Equal(HttpStatusCode.Accepted,first.Status);
            var replay = await AiSend(old,AiRequest(HttpMethod.Post,url,new { question },"empty"));
            Assert.Equal(first.Body.GetProperty("requestId").GetGuid(),replay.Body.GetProperty("requestId").GetGuid());
            var scoped = await AiSend(http,AiRequest(HttpMethod.Post,url,payload,"scoped"));
            Assert.Equal(HttpStatusCode.Accepted,scoped.Status);
            var id = scoped.Body.GetProperty("requestId").GetGuid();
            var (other, family) = await SeedOrganizationUser(u.Org);
            Assert.Equal("NOT_FOUND",(await f.Gates.OrganizationAsync("Get",other,family,id,new { history=true },null,default)).Error?.Code);
            Assert.Equal(2L,await ScalarAsync("SELECT count(*) FROM ai_requests"));
        },8000);

    [PostgresFact]
    public Task Org_context_revoked_while_awaiting_provider_never_exposes_or_charges_reply() =>
        WithChargeFixture(async f =>
        {
            await ConfigureContext(f);
            var u = f.Tenant;
            var sent = await f.Gates.OrganizationAsync("Submit",u.User,u.Family,Guid.Empty,ContextQuestion(f,u.Building),"late",default);
            var id = sent.Value.GetProperty("requestId").GetGuid();
            var claim = (await f.Gates.WorkerAsync("Claim","late",null,null,new { },default)).GetProperty("result");
            await ExecuteAsync($"UPDATE users SET is_active=false WHERE id='{u.User}'");
            // Match the adapter's JSON wire types when bypassing HTTP to pause after Claim.
            var wire = JsonNode.Parse(ContextResponse(id, f.Source).ToJsonString())!.AsObject();
            var completion = OrganizationAiInput.Completion("Answer", id, wire).Completion;
            Assert.Equal(6L, completion["supplement"]!["contextTokens"]!.GetValue<long>());
            var result = await f.Gates.WorkerAsync("Complete","late",id,claim.GetProperty("leaseToken").GetGuid(),completion,default);
            Assert.Equal("AI_CONTEXT_STALE",result.GetProperty("result").GetProperty("failureCode").GetString());
            Assert.Equal(40000L,await ChargeBalance(f));
            Assert.True((bool)(await ScalarAsync($"SELECT result IS NULL AND provider_result IS NULL FROM ai_requests WHERE id='{id}'"))!);
            Assert.True((bool)(await ScalarAsync($"SELECT actual_vnd>0 FROM ai_charge_holds WHERE request_id='{id}'"))!);
        },8000);
}
