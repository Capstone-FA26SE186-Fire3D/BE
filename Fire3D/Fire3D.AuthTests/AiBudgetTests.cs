using Fire3D.API.Controllers;
using Fire3D.Application.Ai;
using Fire3D.Infrastructure.Ai;
using Npgsql;
using Fire3D.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Fire3D.AuthTests;

public sealed partial class AuthIntegrationTests
{
    private static AiBudgetSettings BudgetTerms(long revision = 0, string mode = "Live") =>
        new(revision, mode, true, "fixture", "fixture-v1", 1000000, 200000, 1000000, 0,
            8000, 4096, 3, 20, 2, 8000, 8000, 8000, 8000, 8000, 8000);

    private static object BudgetQuestion(object? context = null) =>
        new { question = "Why use the stairs?", sources = Array.Empty<object>(), context };

    private async Task<Guid> PrepareBudget(OrganizationAiGates gates, Guid admin)
    {
        var source = await ApprovedSource(gates, admin);
        var policy = await gates.AdminAsync("CreatePolicy", adminId, admin, Guid.Empty,
            new CreateAiPolicyRequest("TraineeAnswer", "tokens", 8000, 1000, 5, DailyUnits: 8000),
            "policy", null, default);
        Assert.True(policy.IsSuccess, policy.Error?.Code);
        var invalid = await gates.AdminAsync("SetBudget", adminId, admin, Guid.Empty,
            BudgetTerms() with { ProviderVerified = false }, "invalid", null, default);
        Assert.Equal("AI_BUDGET_INVALID", invalid.Error?.Code);
        var current = await gates.AdminAsync("SetBudget", adminId, admin, Guid.Empty, BudgetTerms(), "initial", null, default);
        Assert.True(current.IsSuccess, current.Error?.Code);
        var replay = await gates.AdminAsync("SetBudget", adminId, admin, Guid.Empty, BudgetTerms(), "initial", null, default);
        Assert.Equal(current.Value.GetRawText(), replay.Value.GetRawText());
        Assert.Equal("AI_BUDGET_CHANGED", (await gates.AdminAsync("SetBudget", adminId, admin, Guid.Empty,
            BudgetTerms(), "stale", null, default)).Error?.Code);
        return source;
    }

    [PostgresFact]
    public async Task Ai_budget_pins_cost_across_pause_and_distinguishes_remaining_tokens_from_available_funding()
    {
        var admin = await AdminFamily();
        var (user, family) = await SeedTrainee();
        var (other, otherFamily) = await SeedTrainee();
        var training = await PublishedTraining();
        await WithAiRuntime(async runtime =>
        {
            await using var db = BuildingContext(runtime);
            var gates = new OrganizationAiGates(db);
            var source = await PrepareBudget(gates, admin);
            Assert.Equal("FORBIDDEN", (await gates.AdminAsync("ReadBudget", user, family, Guid.Empty, new { }, null, null, default)).Error?.Code);
            var context = new { kind = "Training", trainingId = training.Training };
            var scoped = await gates.TraineeAsync("Submit", user, family, Guid.Empty, BudgetQuestion(context), "training", default);
            Assert.Equal("AI_TRAINEE_BUDGET_EXHAUSTED", scoped.Error?.Code);
            var first = await gates.TraineeAsync("Submit", user, family, Guid.Empty, BudgetQuestion(), "general", default);
            Assert.True(first.IsSuccess, first.Error?.Code);
            var id = first.Value.GetProperty("requestId").GetGuid();
            var quota = (await gates.TraineeAsync("Quota", other, otherFamily, Guid.Empty, new { }, null, default)).Value;
            Assert.True(quota.GetProperty("blockedByBudget").GetBoolean());
            Assert.False(quota.GetProperty("canSubmit").GetBoolean());
            Assert.Equal(8000, quota.GetProperty("remainingUnits").GetInt32());
            Assert.False(quota.TryGetProperty("heldVnd", out _));
            Assert.True((await gates.AdminAsync("SetBudget", adminId, admin, Guid.Empty,
                BudgetTerms(1, "Paused"), "pause", null, default)).IsSuccess);
            var response = ChargeResponse(id, source, "Answered");
            var usage = response["usage"]!;
            usage["provider_units"] = 2500;
            usage["input_tokens"] = 2000;
            usage["calls"]![0]!["input_tokens"] = 2000;
            usage["output_tokens"] = 500;
            usage["calls"]![0]!["output_tokens"] = 500;
            var fake = new FakeFastApi { Respond = (_, _) => FakeFastApi.Json(response) };
            Assert.True(await AiWorker(runtime, fake).RunOnceAsync(default));
            Assert.NotNull(Assert.Single(fake.Calls).Body!["accounting"]);
            var summary = await gates.AdminAsync("ReadBudget", adminId, admin, Guid.Empty, new { }, null, null, default);
            Assert.True(summary.IsSuccess, summary.Error?.Code);
            var row = Assert.Single(summary.Value.GetProperty("dailyUsage").EnumerateArray());
            Assert.Equal(2496, row.GetProperty("spentVnd").GetDecimal());
            Assert.Equal(0, row.GetProperty("heldVnd").GetInt64());
            Assert.Equal("AI_POLICY_UNAVAILABLE", (await gates.TraineeAsync("Submit", other, otherFamily,
                Guid.Empty, BudgetQuestion(), "paused", default)).Error?.Code);
            Assert.True((await gates.AdminAsync("SetBudget", adminId, admin, Guid.Empty,
                BudgetTerms(2, "Test"), "test", null, default)).IsSuccess);
            var mine = (await gates.TraineeAsync("Quota", user, family, Guid.Empty, new { }, null, default)).Value;
            Assert.Equal(5500, mine.GetProperty("remainingUnits").GetInt32());
            Assert.False(mine.GetProperty("blockedByBudget").GetBoolean());
            Assert.False(mine.GetProperty("canSubmit").GetBoolean());
            Assert.False((await gates.TraineeAsync("Submit", user, family, Guid.Empty, BudgetQuestion(), "again", default)).IsSuccess);
            var refund = await gates.AdminAsync("Refund", adminId, admin, id,
                new { reason = "Incorrect answer verified" }, "refund", null, default);
            Assert.True(refund.IsSuccess, refund.Error?.Code);
            var refunded = await gates.TraineeAsync("Quota", user, family, Guid.Empty, new { }, null, default);
            Assert.Equal(8000, refunded.Value.GetProperty("remainingUnits").GetInt32());
            Assert.Equal(2496m, await ScalarAsync($"SELECT actual_vnd FROM ai_charge_holds WHERE request_id='{id}'"));
            Assert.True((await gates.TraineeAsync("Submit", other, otherFamily, Guid.Empty, BudgetQuestion(), "test", default)).IsSuccess);
            Assert.Equal(1L, await ScalarAsync("SELECT count(*) FROM ai_charge_holds WHERE fund='test'"));
            Assert.Equal(1L, await ScalarAsync("SELECT count(*) FROM ai_charge_holds WHERE fund='common'"));
        });
    }

    [PostgresFact]
    public async Task Ai_budget_thousand_competing_submissions_with_replays_keep_one_reservation()
    {
        var admin = await AdminFamily();
        var actors = new List<(Guid User, Guid Family)>();
        for (var i = 0; i < 10; i++) actors.Add(await SeedTrainee());
        await WithAiRuntime(async runtime =>
        {
            await using var db = BuildingContext(runtime);
            await PrepareBudget(new OrganizationAiGates(db), admin);
            var cs = new NpgsqlConnectionStringBuilder(runtime) { Pooling = true, MaxPoolSize = 24, Timeout = 90 }.ConnectionString;
            await using var pool = NpgsqlDataSource.Create(cs);
            var options = new DbContextOptionsBuilder<Fire3DDbContext>().UseNpgsql(pool).Options;
            var barrier = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            async Task<Guid?> Submit(int i)
            {
                var actor = actors[i % actors.Count];
                await barrier.Task;
                await using var isolated = new Fire3DDbContext(options);
                var submitted = await new OrganizationAiGates(isolated).TraineeAsync("Submit", actor.User, actor.Family,
                    Guid.Empty, BudgetQuestion(), "submit-" + i / 20, default);
                if (submitted.IsSuccess) return submitted.Value.GetProperty("requestId").GetGuid();
                Assert.Contains(submitted.Error!.Code, new[] { "AI_TRAINEE_BUDGET_EXHAUSTED", "AI_DAILY_QUOTA_EXHAUSTED" });
                return null;
            }
            var requests = Enumerable.Range(0, 1000).Select(Submit).ToArray();
            barrier.SetResult();
            var results = await Task.WhenAll(requests);
            var accepted = results.Where(x => x.HasValue).ToArray();
            Assert.Equal(2, accepted.Length);
            Assert.Single(accepted.Distinct());
            Assert.Equal(1L, await ScalarAsync("SELECT count(*) FROM ai_requests WHERE operation='TraineeAnswer'"));
            Assert.Equal(8000m, await ScalarAsync("SELECT sum(reserved_vnd) FROM ai_charge_holds WHERE fund='common'"));
        });
    }
}
