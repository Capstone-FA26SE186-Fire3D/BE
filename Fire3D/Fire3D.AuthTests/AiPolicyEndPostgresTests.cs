using System.Net;
using System.Text.Json;
using Fire3D.Application.Ai;
using Fire3D.Application.Authentication;
using Fire3D.Infrastructure.Ai;
using Npgsql;
using Xunit;

namespace Fire3D.AuthTests;

public sealed partial class AuthIntegrationTests
{
    private async Task<Guid> SeedLegacyTraineePolicy()
    {
        var id = Guid.NewGuid();
        await ExecuteAsync($"""
            INSERT INTO ai_operation_policies(id,operation,quota_unit,reserve_units,max_input_chars,max_sources,daily_units,effective_from,created_by,created_at)
            VALUES('{id}','TraineeAnswer','requests',1,1000,5,20,now()-interval '1 day','{adminId}',now());
            """);
        return id;
    }

    [PostgresFact]
    public async Task Ai_policies_replay_expired_legacy_receipts_but_only_create_tokens()
    {
        client.DefaultRequestHeaders.Authorization = new("Bearer", (await LoginAsync()).AccessToken);
        Task<(HttpStatusCode Status, JsonElement Body)> Post(CreateAiPolicyRequest input, string key) =>
            AiSend(client, AiRequest(HttpMethod.Post, "/api/admin/ai/policies", input, key));

        var legacy = new CreateAiPolicyRequest("Answer", "requests", 1, 1000, 5, EffectiveUntil: DateTimeOffset.UtcNow.AddDays(-1));
        var payload = JsonSerializer.Serialize(legacy, JsonSerializerOptions.Web);
        var id = Guid.NewGuid();
        await ExecuteAsync($"""
            INSERT INTO ai_operation_policies(id,operation,quota_unit,reserve_units,max_input_chars,max_sources,effective_from,effective_until,created_by,created_at)
            VALUES('{id}','Answer','requests',1,1000,5,now()-interval '2 days','{legacy.EffectiveUntil:O}','{adminId}',now()-interval '2 days');
            INSERT INTO ai_command_receipts VALUES ('{adminId}','AdminCreatePolicy','legacy',
                fet3d_jsonb_payload_hash(jsonb_build_object('resource','{Guid.Empty}'::uuid,'input','{payload}'::jsonb)),
                jsonb_build_object('id','{id}'::uuid,'quotaUnit','requests'),now()-interval '2 days');
            """);

        var replay = await Post(legacy, "legacy");
        Assert.Equal(HttpStatusCode.Created, replay.Status);
        Assert.Equal(id, replay.Body.GetProperty("id").GetGuid());
        Assert.Equal("requests", replay.Body.GetProperty("quotaUnit").GetString());
        Assert.Equal(HttpStatusCode.Conflict, (await Post(legacy with { ReserveUnits = 2 }, "legacy")).Status);

        foreach (var operation in new[] { "Answer", "ScenarioDraft", "TraineeAnswer" })
        {
            var input = new CreateAiPolicyRequest(operation, "requests", 100, 1000, 5, DailyUnits: operation == "TraineeAnswer" ? 100 : null);
            var rejected = await Post(input, operation);
            Assert.Equal((HttpStatusCode)422, rejected.Status);
            Assert.Equal("AI_QUOTA_UNIT_UNSUPPORTED", rejected.Body.GetProperty("code").GetString());
            Assert.Contains("tokens", rejected.Body.GetProperty("errors").GetProperty("quotaUnit")[0].GetString());
            var created = await Post(input with { QuotaUnit = "tokens" }, operation);
            Assert.Equal(HttpStatusCode.Created, created.Status);
            Assert.Equal("tokens", created.Body.GetProperty("quotaUnit").GetString());
        }
        Assert.Equal(1L, await ScalarAsync("SELECT count(*) FROM ai_operation_policies WHERE quota_unit='requests'"));
        Assert.Equal(3L, await ScalarAsync("SELECT count(*) FROM ai_operation_policies WHERE quota_unit='tokens'"));
    }

    // Historical requests-based policies can still be listed and ended.
    [PostgresFact]
    public async Task Ai_policies_accept_only_tokens_and_can_only_be_ended()
    {
        var admin = await AdminFamily(); var tenant = await SeedAiTenant();
        await WithAiRuntime(async runtime =>
        {
            await using var db = BuildingContext(runtime);
            var gates = new OrganizationAiGates(db);
            Task<AuthResult<JsonElement>> End(Guid id, object input, string? key) => gates.AdminAsync("EndPolicy", adminId, admin, id, input, key, null, default);
            CreateAiPolicyRequest Trainee(string unit, DateTimeOffset? from = null) => new("TraineeAnswer", unit, 1, 1000, 5, from, DailyUnits: 20);

            Assert.Equal("AI_QUOTA_UNIT_UNSUPPORTED", (await gates.AdminAsync("CreatePolicy", adminId, admin, Guid.Empty, Trainee("luot-hoi"), "unit", null, default)).Error?.Code);
            Assert.Equal("AI_QUOTA_UNIT_UNSUPPORTED", (await gates.AdminAsync("CreatePolicy", adminId, admin, Guid.Empty, Trainee("requests"), "open", null, default)).Error?.Code);
            Assert.Equal(0L, await ScalarAsync("SELECT count(*) FROM ai_operation_policies"));
            var id = await SeedLegacyTraineePolicy();
            var listed = await gates.AdminAsync("ListPolicies", adminId, admin, Guid.Empty, new { }, null, null, default);
            Assert.Equal("requests", listed.Value.GetProperty("items")[0].GetProperty("quotaUnit").GetString());
            var ends = DateTimeOffset.UtcNow.AddHours(1);
            Assert.Equal("AI_POLICY_OVERLAP", (await gates.AdminAsync("CreatePolicy", adminId, admin, Guid.Empty, Trainee("tokens", ends), "next", null, default)).Error?.Code);

            Assert.Equal("FORBIDDEN", (await gates.AdminAsync("EndPolicy", tenant.User, tenant.Family, id, new { }, "tenant", null, default)).Error?.Code);
            Assert.Equal("IDEMPOTENCY_KEY_REQUIRED", (await End(id, new { }, null)).Error?.Code);
            Assert.Equal("NOT_FOUND", (await End(Guid.NewGuid(), new { }, "missing")).Error?.Code);
            Assert.Equal("AI_POLICY_END_INVALID", (await End(id, new { effectiveUntil = DateTimeOffset.UtcNow.AddHours(-1) }, "past")).Error?.Code);

            var ended = await End(id, new { effectiveUntil = ends }, "end");
            Assert.True(ended.IsSuccess, ended.Error?.Code);
            Assert.Equal(ends.UtcDateTime, ended.Value.GetProperty("effectiveUntil").GetDateTime().ToUniversalTime(), TimeSpan.FromMilliseconds(1));
            Assert.Equal("requests", ended.Value.GetProperty("quotaUnit").GetString());
            Assert.Equal(ended.Value.GetRawText(), (await End(id, new { effectiveUntil = ends }, "end")).Value.GetRawText());
            Assert.Equal("IDEMPOTENCY_KEY_CONFLICT", (await End(id, new { }, "end")).Error?.Code);
            Assert.Equal("AI_POLICY_END_INVALID", (await End(id, new { effectiveUntil = ends.AddHours(1) }, "extend")).Error?.Code);
            Assert.True((await gates.AdminAsync("CreatePolicy", adminId, admin, Guid.Empty, Trainee("tokens", ends), "next", null, default)).IsSuccess);

            Assert.True((await End(id, new { }, "now")).IsSuccess);
            Assert.Equal("AI_POLICY_ENDED", (await End(id, new { }, "again")).Error?.Code);
            // Two ends were applied; the replay wrote nothing.
            Assert.Equal(2L, await ScalarAsync($"SELECT count(*) FROM audit_logs WHERE target_entity='AiOperationPolicy' AND target_id='{id}' AND new_values->>'operation'='EndPolicy' AND new_values ? 'effectiveUntil' AND user_id='{adminId}'"));
        });

        // A scheduled policy cannot end before it starts: ending it cancels (removes) it, so its slot is free again.
        await WithAiRuntime(async runtime =>
        {
            await using var db = BuildingContext(runtime);
            var gates = new OrganizationAiGates(db);
            var scheduled = await gates.AdminAsync("CreatePolicy", adminId, admin, Guid.Empty, new CreateAiPolicyRequest("ScenarioDraft", "tokens", 100, 1000, 5, DateTimeOffset.UtcNow.AddDays(7)), "scheduled", null, default);
            Assert.True(scheduled.IsSuccess, scheduled.Error?.Code);
            var id = scheduled.Value.GetProperty("id").GetGuid();
            var cancelled = await gates.AdminAsync("EndPolicy", adminId, admin, id, new { }, "cancel", null, default);
            Assert.True(cancelled.IsSuccess, cancelled.Error?.Code);
            Assert.True(cancelled.Value.GetProperty("cancelled").GetBoolean());
            Assert.Equal(0L, await ScalarAsync($"SELECT count(*) FROM ai_operation_policies WHERE id='{id}'"));
            Assert.Equal(1L, await ScalarAsync($"SELECT count(*) FROM audit_logs WHERE target_id='{id}' AND action='Delete'"));
            Assert.Equal("NOT_FOUND", (await gates.AdminAsync("EndPolicy", adminId, admin, id, new { }, "cancel-again", null, default)).Error?.Code);
        });

        // HTTP: the unit issue carries its own code; /end works without a body (ends now) and needs an Idempotency-Key.
        client.DefaultRequestHeaders.Authorization = new("Bearer", (await LoginAsync()).AccessToken);
        var unit = await AiSend(client, AiRequest(HttpMethod.Post, "/api/admin/ai/policies", new { operation = "Answer", quotaUnit = "credit", reserveUnits = 1, maxInputChars = 1000, maxSources = 5 }, "http-unit"));
        Assert.Equal((System.Net.HttpStatusCode)422, unit.Status);
        Assert.Contains(unit.Body.GetProperty("issues").EnumerateArray(), x => x.GetProperty("path").GetString() == "$.quotaUnit" && x.GetProperty("code").GetString() == "AI_QUOTA_UNIT_UNSUPPORTED");
        var answer = await AiSend(client, AiRequest(HttpMethod.Post, "/api/admin/ai/policies", new { operation = "Answer", quotaUnit = "tokens", reserveUnits = 1, maxInputChars = 1000, maxSources = 5 }, "http-answer"));
        var answerId = answer.Body.GetProperty("id").GetGuid();
        Assert.Equal(System.Net.HttpStatusCode.BadRequest, (await AiSend(client, AiRequest(HttpMethod.Post, $"/api/admin/ai/policies/{answerId}/end", null))).Status);
        var endedNow = await AiSend(client, AiRequest(HttpMethod.Post, $"/api/admin/ai/policies/{answerId}/end", null, "http-end"));
        Assert.Equal(System.Net.HttpStatusCode.OK, endedNow.Status);
        Assert.NotEqual(JsonValueKind.Null, endedNow.Body.GetProperty("effectiveUntil").ValueKind);
        Assert.Equal("AI_POLICY_ENDED", (await AiSend(client, AiRequest(HttpMethod.Post, $"/api/admin/ai/policies/{answerId}/end", new { }, "http-end-again"))).Body.GetProperty("code").GetString());

        // Every other change, and deletes, stay forbidden even for the owner; the migration's own update (end now) is allowed.
        var legacy = Guid.NewGuid();
        await ExecuteAsync($"INSERT INTO ai_operation_policies(id,operation,quota_unit,reserve_units,max_input_chars,max_sources,effective_from,created_by,created_at) VALUES('{legacy}','ScenarioDraft','luot-hoi',1,1000,5,now()-interval '1 day','{adminId}',now())");
        await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync($"UPDATE ai_operation_policies SET quota_unit='requests' WHERE id='{legacy}'"));
        await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync($"UPDATE ai_operation_policies SET effective_until=now()-interval '1 hour' WHERE id='{legacy}'"));
        await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync($"DELETE FROM ai_operation_policies WHERE id='{legacy}'"));
        await ExecuteAsync($"UPDATE ai_operation_policies SET effective_until=now() WHERE id='{legacy}'");
        Assert.Equal(true, await ScalarAsync($"SELECT effective_until IS NOT NULL FROM ai_operation_policies WHERE id='{legacy}'"));
    }

    // Changing the TraineeAnswer unit mid-day: usage in the old unit no longer counts against the new allowance.
    [PostgresFact]
    public async Task Trainee_daily_usage_counts_only_the_active_policy_unit()
    {
        var admin = await AdminFamily(); var (trainee, family) = await SeedTrainee();
        await WithAiRuntime(async runtime =>
        {
            await using var db = BuildingContext(runtime);
            var gates = new OrganizationAiGates(db);
            await ApprovedSource(gates, admin);
            var legacyId = await SeedLegacyTraineePolicy();
            var asked = await gates.TraineeAsync("Submit", trainee, family, Guid.Empty, new { question = "Why use the stairs?", sources = Array.Empty<object>(), context = (object?)null }, "q1", default);
            Assert.True(asked.IsSuccess, asked.Error?.Code);
            Assert.Equal(1, (await gates.TraineeAsync("Quota", trainee, family, Guid.Empty, new { }, null, default)).Value.GetProperty("reservedUnits").GetInt32());

            Assert.True((await gates.AdminAsync("EndPolicy", adminId, admin, legacyId, new { }, "end-legacy", null, default)).IsSuccess);
            Assert.True((await gates.AdminAsync("CreatePolicy", adminId, admin, Guid.Empty, new CreateAiPolicyRequest("TraineeAnswer", "tokens", 100, 1000, 5, DailyUnits: 3000), "tokens", null, default)).IsSuccess);
            var quota = (await gates.TraineeAsync("Quota", trainee, family, Guid.Empty, new { }, null, default)).Value;
            Assert.Equal("tokens", quota.GetProperty("quotaUnit").GetString());
            Assert.Equal((0, 0, 3000), (quota.GetProperty("usedUnits").GetInt32(), quota.GetProperty("reservedUnits").GetInt32(), quota.GetProperty("remainingUnits").GetInt32()));
            Assert.True(quota.GetProperty("canSubmit").GetBoolean());
        });
    }
}
