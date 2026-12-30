using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Npgsql;

if (args is ["probe"])
{
    await Probe.Run();
    return;
}
if (args is not ["serve"]) throw new ArgumentException("Use the isolated pilot runner.");

if (Environment.GetEnvironmentVariable("PILOT_OWNER") != null)
    throw new InvalidOperationException("Never pass the fixture owner to the MCP process.");
var connection = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable("PILOT_READER"));
if (connection is not { Host: "127.0.0.1", Database: "mcp273", Username: "pilot_reader" })
    throw new InvalidOperationException("Only the local MCP fixture is supported.");

await using var db = NpgsqlDataSource.Create(connection.ConnectionString);
var options = new McpServerOptions
{
    ServerInfo = new() { Name = "fet3d-pilot", Version = "0.1" },
    ToolCollection = [McpServerTool.Create(ReadSummary, new()
    {
        Name = "building_summary", ReadOnly = true, Destructive = false, OpenWorld = false,
        Description = "Read the declared building type and floor count for a pinned request."
    })]
};
await using var server = McpServer.Create(new StdioServerTransport(options), options);
Console.Error.WriteLine($"pilot-pid={Environment.ProcessId}");
await server.RunAsync();

async Task<CallToolResult> ReadSummary(RequestContext<CallToolRequestParams> context,
    Guid requestId, Guid buildingId, Guid revisionId, CancellationToken ct)
{
    // Private stdio only. The trusted client supplies this opaque grant, not the model.
    if (context.Params?.Meta?["fet3d.local/admission"] is not JsonValue grant ||
        !grant.TryGetValue<string>(out var key) || !Guid.TryParseExact(key, "D", out var admission))
        return Reply("AI_CONTEXT_NOT_FOUND", true);
    try
    {
        await using var cmd = db.CreateCommand("select pilot.summary($1,$2,$3,$4)::text");
        cmd.Parameters.AddWithValue(admission);
        cmd.Parameters.AddWithValue(requestId);
        cmd.Parameters.AddWithValue(buildingId);
        cmd.Parameters.AddWithValue(revisionId);
        var result = await cmd.ExecuteScalarAsync(ct) as string;
        if (result is null) return Reply("AI_CONTEXT_NOT_FOUND", true);
        using var response = JsonDocument.Parse(result);
        return response.RootElement.TryGetProperty("error", out _)
            ? Reply("AI_CONTEXT_STALE", true) : Reply(result, false);
    }
    catch (Exception ex) when (ex is NpgsqlException or TimeoutException)
    {
        return Reply("AI_CONTEXT_UNAVAILABLE", true);
    }
}

static CallToolResult Reply(string text, bool error) => new()
{
    IsError = error, Content = [new TextContentBlock { Text = text }]
};
