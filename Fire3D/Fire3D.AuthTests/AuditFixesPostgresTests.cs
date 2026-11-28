using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Fire3D.Application.Learning;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Fire3D.AuthTests;

// Fixes from the whole-server review (28/11/2026).
public sealed partial class AuthIntegrationTests
{
    // The same Idempotency-Key sent several times at once replays one result instead of a 500 (receipt key) or a 409.
    [PostgresFact]
    public async Task Concurrent_learner_retries_with_one_key_replay_the_first_result()
    {
        var f = await PublishedTraining();
        var trainee = await SeedTrainee();
        var email = (string)(await ScalarAsync($"SELECT email FROM users WHERE id='{trainee.Id}'"))!;
        using var enabled = factory!.WithWebHostBuilder(b => b.ConfigureAppConfiguration((_, c) => c.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["LearnerSessions:Enabled"] = "true", ["LearnerSessions:SigningKey"] = LearnerOptions.SigningKey, ["LearnerSessions:ContinuationSigningKey"] = LearnerOptions.ContinuationSigningKey
        })));
        using var http = enabled.CreateClient(); http.DefaultRequestHeaders.Authorization = new("Bearer", (await LoginAsync(email)).AccessToken);
        async Task<HttpResponseMessage> Send(string url, object? body, string key)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = body is null ? null : JsonContent.Create(body) };
            request.Headers.Add("Idempotency-Key", key);
            return await http.SendAsync(request);
        }

        var prepared = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => Send("/api/training/sessions", new { trainingId = f.Training, mode = "Learn", runtimeVersion = "1.0.0" }, "race-prepare")));
        Assert.All(prepared, x => Assert.True(x.IsSuccessStatusCode, x.StatusCode.ToString()));
        var ids = new HashSet<Guid>();
        foreach (var response in prepared) ids.Add((await response.Content.ReadFromJsonAsync<JsonObject>())!["id"]!.GetValue<Guid>());
        var id = Assert.Single(ids);
        Assert.Equal(1L, await ScalarAsync("SELECT count(*) FROM learner_command_receipts WHERE operation='Prepare' AND idempotency_key='race-prepare'"));

        var started = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Send($"/api/training/sessions/{id}/start", null, "race-start")));
        Assert.All(started, x => Assert.True(x.IsSuccessStatusCode, x.StatusCode.ToString()));
    }

    // A large IFC keeps its completion candidate long enough for the copy and the second hash read.
    [PostgresFact]
    public async Task Ifc_completion_candidate_lease_grows_with_the_file_size()
    {
        Assert.Equal(90d, Convert.ToDouble(await ScalarAsync("SELECT extract(epoch FROM ifc_upload_candidate_lease(1024))")));
        Assert.Equal(260d, Convert.ToDouble(await ScalarAsync("SELECT extract(epoch FROM ifc_upload_candidate_lease(524288000))")));
        Assert.Equal(1800d, Convert.ToDouble(await ScalarAsync("SELECT extract(epoch FROM ifc_upload_candidate_lease(100000000000))")));
    }
}
