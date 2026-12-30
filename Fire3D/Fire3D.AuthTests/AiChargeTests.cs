using System.Text.Json;
using System.Text.Json.Nodes;
using Fire3D.Application.Ai;
using Fire3D.Infrastructure.Ai;
using Xunit;

namespace Fire3D.AuthTests;

public sealed partial class AuthIntegrationTests
{
    private sealed record ChargeFixture(OrganizationAiGates Gates, string Runtime, AiTenant Tenant, Guid Admin, Guid Source);

    private async Task WithChargeFixture(Func<ChargeFixture, Task> test, int reserve = 100)
    {
        var admin = await AdminFamily();
        var tenant = await SeedAiTenant();
        await SeedAiGrant(tenant.Org, reserve);
        await WithAiRuntime(async runtime =>
        {
            await using var db = BuildingContext(runtime);
            var gates = new OrganizationAiGates(db);
            var source = await ApprovedSource(gates, admin);
            var policy = await gates.AdminAsync("CreatePolicy", adminId, admin, Guid.Empty,
                new CreateAiPolicyRequest("Answer", "tokens", reserve, 1000, 5), "charge-policy", null, default);
            Assert.True(policy.IsSuccess, policy.Error?.Code);
            await test(new(gates, runtime, tenant, admin, source));
        });
    }

    private Task<object?> ChargeBalance(ChargeFixture f) =>
        ScalarAsync($"SELECT ai_org_available_units('{f.Tenant.Org}', 'tokens', now())");

    private static JsonObject ChargeResponse(Guid id, Guid source, string status)
    {
        var response = JsonSerializer.SerializeToNode(FakeFastApi.Answer(id.ToString(), source, 30))!.AsObject();
        response["status"] = status;
        if (status != "Answered") response["citations"] = new JsonArray();
        response["usage"] = JsonSerializer.SerializeToNode(new
        {
            accounting_version = 1, provider_units = 30, input_tokens = 20, output_tokens = 10, model_version = "fixture",
            calls = new[] { new { call_id = "a", model = "fixture", input_tokens = 20, output_tokens = 10,
                cached_input_tokens = 5, system_retry = false, external_vnd = 0 } }
        });
        return response;
    }

    private async Task<Guid> RunCharge(ChargeFixture f, string key, string status = "Answered", Action<JsonObject>? change = null)
    {
        var submitted = await f.Gates.OrganizationAsync("Submit", f.Tenant.User, f.Tenant.Family,
            Guid.Empty, AnswerInput(f.Source), key, default);
        Assert.True(submitted.IsSuccess, submitted.Error?.Code);
        var id = submitted.Value.GetProperty("requestId").GetGuid();
        Assert.Equal(100L, await AllocationUnits(id, "Reserved"));
        Assert.Equal(0L, await ChargeBalance(f));

        // Pin the cost contract for this request before dispatch. Other fixtures exercise legacy requests.
        await ExecuteAsync($$"""
            INSERT INTO ai_charge_holds(request_id,terms,reserved_vnd,fund,day_vn)
            VALUES ('{{id}}','{"model":"fixture","maxCalls":3,"maxOutput":50,"inputRate":1000000,
                "cachedRate":200000,"outputRate":1000000,"maxExternal":0,"priceVersion":"test"}',1000,'prepaid',current_date);
            """);
        var response = ChargeResponse(id, f.Source, status);
        change?.Invoke(response);
        var fake = new FakeFastApi { Respond = (_, _) => FakeFastApi.Json(response) };
        Assert.True(await AiWorker(f.Runtime, fake).RunOnceAsync(default));
        Assert.Equal(id.ToString(), Assert.Single(fake.Calls).RequestId);
        return id;
    }

    private async Task AssertChargeRecorded(ChargeFixture f, Guid id, int consumed, string resultType, int calls = 1)
    {
        var admin = (await f.Gates.AdminAsync("GetRequest", adminId, f.Admin, id, new { }, null, null, default)).Value;
        Assert.Equal("Succeeded", admin.GetProperty("status").GetString());
        Assert.Equal(resultType, admin.GetProperty("resultType").GetString());
        Assert.Equal(consumed, admin.GetProperty("consumedUnits").GetInt32());
        Assert.Equal(20 * calls, admin.GetProperty("technicalUsage").GetProperty("inputTokens").GetInt32());
        Assert.Equal(10 * calls, admin.GetProperty("technicalUsage").GetProperty("outputTokens").GetInt32());
        var customer = (await f.Gates.OrganizationAsync("Get", f.Tenant.User, f.Tenant.Family, id, new { }, null, default)).Value;
        Assert.False(customer.TryGetProperty("technicalUsage", out _));
        Assert.False(customer.TryGetProperty("accounting", out _));
        Assert.Equal(calls, admin.GetProperty("accounting").GetProperty("calls").GetArrayLength());
        Assert.Equal(consumed, customer.GetProperty("consumedUnits").GetInt32());
        Assert.Equal(0L, await AllocationUnits(id, "Reserved"));
        Assert.Equal((long)consumed, await AllocationUnits(id, "Settled", "consumed_units"));
        Assert.Equal(100L - consumed, await ChargeBalance(f));
        // 15 uncached + 5 cached at 0.2 + 10 output. Cached inputs are already in the 20 input tokens.
        Assert.Equal(26m * calls, await ScalarAsync($"SELECT actual_vnd FROM ai_charge_holds WHERE request_id='{id}'"));
    }

    [PostgresFact]
    public Task Ai_charge_ambiguous_gateway_failure_retains_both_holds_and_looks_up_once() =>
        WithChargeFixture(async f =>
        {
            var terms = BudgetTerms() with { MaxOutput = 50 };
            Assert.True((await f.Gates.AdminAsync("SetBudget", adminId, f.Admin, Guid.Empty, terms,
                "configure", null, default)).IsSuccess);
            var submit = await f.Gates.OrganizationAsync("Submit", f.Tenant.User, f.Tenant.Family,
                Guid.Empty, AnswerInput(f.Source), "gateway", default);
            Assert.True(submit.IsSuccess, submit.Error?.Code);
            var id = submit.Value.GetProperty("requestId").GetGuid();
            var fake = new FakeFastApi
            {
                Respond = (request, _) => request.Method == HttpMethod.Post
                    ? new HttpResponseMessage(System.Net.HttpStatusCode.ServiceUnavailable)
                    : FakeFastApi.Json(ChargeResponse(id, f.Source, "Answered"))
            };
            var worker = AiWorker(f.Runtime, fake);
            Assert.True(await worker.RunOnceAsync(default));
            Assert.Equal("NeedsReconcile", await ScalarAsync($"SELECT status::text FROM ai_requests WHERE id='{id}'"));
            Assert.Equal(100L, await AllocationUnits(id, "Reserved"));
            Assert.Equal(100L, await ScalarAsync($"SELECT reserved_vnd FROM ai_charge_holds WHERE request_id='{id}' AND actual_vnd IS NULL"));
            Assert.False(await worker.RunOnceAsync(default));
            var scheduled = await f.Gates.AdminAsync("Reconcile", adminId, f.Admin, id, new { }, "lookup", null, default);
            Assert.True(scheduled.IsSuccess, scheduled.Error?.Code);
            Assert.True(await worker.RunOnceAsync(default));
            Assert.Equal(2, fake.Calls.Count);
            Assert.Equal(HttpMethod.Post, fake.Calls.First().Method);
            Assert.Equal(HttpMethod.Get, fake.Calls.Last().Method);
            Assert.Equal($"/v2/requests/{id}", fake.Calls.Last().Path);
            await AssertChargeRecorded(f, id, 30, "KnowledgeAnswer");
        });

    [PostgresFact]
    public Task Ai_charge_5000_reserve_counts_context_once_and_returns_1600() =>
        WithChargeFixture(async f =>
        {
            var terms = BudgetTerms() with { MaxOutput = 1000 };
            var budget = await f.Gates.AdminAsync("SetBudget", adminId, f.Admin, Guid.Empty, terms, "configure", null, default);
            Assert.True(budget.IsSuccess, budget.Error?.Code);
            var submitted = await f.Gates.OrganizationAsync("Submit", f.Tenant.User, f.Tenant.Family,
                Guid.Empty, AnswerInput(f.Source), "5000", default);
            Assert.True(submitted.IsSuccess, submitted.Error?.Code);
            var id = submitted.Value.GetProperty("requestId").GetGuid();
            Assert.Equal(5000L, await AllocationUnits(id, "Reserved"));
            var response = ChargeResponse(id, f.Source, "Answered");
            var usage = response["usage"]!;
            usage["provider_units"] = 3400;
            usage["input_tokens"] = 3000;
            usage["output_tokens"] = 400;
            var call = usage["calls"]![0]!;
            call["input_tokens"] = 3000;
            call["output_tokens"] = 400;
            call["history_tokens"] = 1000;
            call["tool_tokens"] = 500;
            var fake = new FakeFastApi { Respond = (_, _) => FakeFastApi.Json(response) };
            Assert.True(await AiWorker(f.Runtime, fake).RunOnceAsync(default));
            Assert.Equal(3400L, await AllocationUnits(id, "Settled", "consumed_units"));
            Assert.Equal(1600L, await ChargeBalance(f));
        }, reserve: 5000);

    [PostgresFact]
    public Task Ai_charge_settles_once_and_verified_refund_restores_the_original_grant_once() =>
        WithChargeFixture(async f =>
        {
            var id = await RunCharge(f, "answered", change: response =>
            {
                var calls = response["usage"]!["calls"]!.AsArray();
                calls.Add(calls[0]!.DeepClone());
            });
            await AssertChargeRecorded(f, id, 30, "KnowledgeAnswer");
            var report = OrganizationAiInput.Completion("Answer", id, ChargeResponse(id, f.Source, "Answered")).Completion;
            var duplicate = await f.Gates.WorkerAsync("Complete", "duplicate", id, Guid.NewGuid(), report, default);
            Assert.Equal("AI_LEASE_LOST", duplicate.GetProperty("code").GetString());
            Assert.Equal(70L, await ChargeBalance(f));

            var input = new { reason = "Confirmed incorrect system response" };
            var refund = await f.Gates.AdminAsync("Refund", adminId, f.Admin, id, input, "refund", null, default);
            Assert.True(refund.IsSuccess, refund.Error?.Code);
            var replay = await f.Gates.AdminAsync("Refund", adminId, f.Admin, id, input, "refund", null, default);
            Assert.Equal(refund.Value.GetRawText(), replay.Value.GetRawText());
            Assert.False((await f.Gates.AdminAsync("Refund", adminId, f.Admin, id, input, "another-refund", null, default)).IsSuccess);
            Assert.Equal(100L, await ChargeBalance(f));
            Assert.Equal(26m, await ScalarAsync($"SELECT actual_vnd FROM ai_charge_holds WHERE request_id='{id}'"));
        });

    [PostgresFact]
    public Task Ai_charge_counts_distinct_calls_and_charges_the_platform_for_system_retries() =>
        WithChargeFixture(async f =>
        {
            var id = await RunCharge(f, "three-calls", change: response =>
            {
                var usage = response["usage"]!;
                var calls = usage["calls"]!.AsArray();
                var retry = calls[0]!.DeepClone();
                retry["call_id"] = "retry";
                retry["system_retry"] = true;
                var second = calls[0]!.DeepClone();
                second["call_id"] = "b";
                calls.Add(retry);
                calls.Add(second);
                usage["provider_units"] = 90;
                usage["input_tokens"] = 60;
                usage["output_tokens"] = 30;
            });
            await AssertChargeRecorded(f, id, 60, "KnowledgeAnswer", calls: 3);
        });

    [PostgresFact]
    public Task Ai_charge_preserves_cost_but_releases_all_tokens_for_evidence_or_safety_refusal() =>
        WithChargeFixture(async f =>
        {
            foreach (var status in new[] { "InsufficientEvidence", "RejectedBySafetyGate" })
            {
                var id = await RunCharge(f, status, status);
                await AssertChargeRecorded(f, id, 0, status);
                Assert.Equal(100L, await AllocationUnits(id, "Released"));
            }
        });

    [PostgresFact]
    public Task Ai_charge_requires_verified_usage_and_never_settles_after_free_closure() =>
        WithChargeFixture(async f =>
        {
            foreach (var key in new[] { "missing", "inconsistent", "over-reserve", "wrong-id", "wrong-model" })
            {
                var id = await RunCharge(f, key, change: response =>
                {
                    if (key == "missing") response.Remove("usage");
                    else if (key == "wrong-id") response["request_id"] = Guid.NewGuid().ToString();
                    else if (key == "wrong-model") response["usage"]!["model_version"] = "unexpected";
                    else if (key == "inconsistent") response["usage"]!["provider_units"] = 31;
                    else
                    {
                        response["usage"]!["provider_units"] = 101;
                        response["usage"]!["input_tokens"] = 91;
                        response["usage"]!["calls"]![0]!["input_tokens"] = 91;
                    }
                });
                Assert.Equal("NeedsReconcile", await ScalarAsync($"SELECT status::text FROM ai_requests WHERE id='{id}'"));
                Assert.Equal(100L, await AllocationUnits(id, "Reserved"));
                Assert.Equal(0L, await ChargeBalance(f));
                Assert.Equal(1L, await ScalarAsync($"SELECT count(*) FROM ai_charge_holds WHERE request_id='{id}' AND actual_vnd IS NULL AND report IS NULL"));
                var input = new { reason = "No verifiable usage after provider lookup" };
                Assert.False((await f.Gates.AdminAsync("CloseFree", adminId, f.Admin, id, input, "early-" + key, null, default)).IsSuccess);
                await ExecuteAsync($"UPDATE ai_charge_holds SET pending_since=now()-interval '25 hours' WHERE request_id='{id}'");
                var closed = await f.Gates.AdminAsync("CloseFree", adminId, f.Admin, id, input, "close-" + key, null, default);
                Assert.True(closed.IsSuccess, closed.Error?.Code);
                var replay = await f.Gates.AdminAsync("CloseFree", adminId, f.Admin, id, input, "close-" + key, null, default);
                Assert.Equal(closed.Value.GetRawText(), replay.Value.GetRawText());
                var late = OrganizationAiInput.Completion("Answer", id, ChargeResponse(id, f.Source, "Answered")).Completion;
                var result = await f.Gates.WorkerAsync("Complete", "late", id, Guid.NewGuid(), late, default);
                Assert.Equal("AI_LEASE_LOST", result.GetProperty("code").GetString());
                Assert.Equal(100L, await AllocationUnits(id, "Released"));
                Assert.Equal(100L, await ChargeBalance(f));
            }
        });
}
