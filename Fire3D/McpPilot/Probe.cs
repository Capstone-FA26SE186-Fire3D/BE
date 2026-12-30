using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Npgsql;

internal static class Probe
{
    private sealed record Scope(Guid Actor, Guid Request, Guid Building, Guid Revision, Guid Admission);

    public static async Task Run()
    {
        var owner = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable("PILOT_OWNER"));
        if (owner is not { Host: "127.0.0.1", Database: "mcp273", Username: "pilot_owner" })
            throw new InvalidOperationException("Run the pilot script.");
        await using var db = NpgsqlDataSource.Create(owner.ConnectionString);
        var reader = Environment.GetEnvironmentVariable("PILOT_READER")!;
        await using var limited = NpgsqlDataSource.Create(reader);
        await using (var permissions = limited.CreateCommand("""
            select current_user = 'pilot_reader' and current_setting('transaction_read_only')='on'
               and not has_schema_privilege('pilot','CREATE')
               and not exists (
                   select from pg_class where relnamespace='pilot'::regnamespace and relkind='r'
                     and has_table_privilege(oid, 'SELECT, INSERT, UPDATE, DELETE, TRUNCATE')
               )
            """))
        {
            if (await permissions.ExecuteScalarAsync() is not true) throw new Exception("Unexpected reader privileges");
            Pass("reader has no direct read/write access to pilot tables");
        }
        await using (var sql = limited.CreateCommand("select * from pilot.buildings"))
        {
            try
            {
                await sql.ExecuteScalarAsync();
                throw new Exception("Reader has direct table access");
            }
            catch (PostgresException e) when (e.SqlState == "42501") { Pass("table access blocked"); }
        }
        var scopes = new List<Scope>();
        await using (var get = db.CreateCommand("select actor_id,request_id,building_id,revision_id,admission from pilot.scopes order by organization_id"))
        await using (var rows = await get.ExecuteReaderAsync())
            while (await rows.ReadAsync())
                scopes.Add(new(rows.GetGuid(0), rows.GetGuid(1), rows.GetGuid(2), rows.GetGuid(3), rows.GetGuid(4)));
        if (scopes.Count != 2) throw new Exception("Expected exactly two admissions");
        var a = scopes[0];
        var b = scopes[1];
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var ct = timeout.Token;
        var pid = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var channel = new StdioClientTransport(new()
        {
            Command = Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "McpPilot.exe" : "McpPilot"),
            Arguments = ["serve"],
            InheritEnvironmentVariables = false,
            EnvironmentVariables = new Dictionary<string, string?>
            {
                ["PILOT_READER"] = reader,
                ["SystemRoot"] = Environment.GetEnvironmentVariable("SystemRoot"),
                ["DOTNET_ROOT"] = Environment.GetEnvironmentVariable("DOTNET_ROOT"),
                ["DOTNET_PROCESSOR_COUNT"] = "2"
            },
            StandardErrorLines = line =>
            {
                if (line.StartsWith("pilot-pid=") && int.TryParse(line[10..], out var id))
                    pid.TrySetResult(id);
            }
        });
        await using var client = await McpClient.CreateAsync(channel, cancellationToken: ct);
        using var process = Process.GetProcessById(await pid.Task.WaitAsync(ct));
        var tools = await client.ListToolsAsync(cancellationToken: ct);
        if (tools.Count != 1 || tools.Single().Name != "building_summary") throw new Exception("Unexpected tools");
        Pass("one summary tool");

        async Task Check(Scope scope, string? error = null, Scope? caller = null, bool omitGrant = false)
        {
            // The backend controls this value independently of all client-provided IDs.
            var expected = caller ?? a;
            var options = new RequestOptions
            {
                Meta = omitGrant ? null : new JsonObject { ["fet3d.local/admission"] = expected.Admission.ToString() }
            };
            var result = await client.CallToolAsync("building_summary", new Dictionary<string, object?>
            {
                ["requestId"] = scope.Request, ["buildingId"] = scope.Building, ["revisionId"] = scope.Revision
            }, options: options, cancellationToken: ct);
            var text = ((TextContentBlock)result.Content.Single()).Text;
            if (error != null)
            {
                if (result.IsError != true) throw new Exception("Received successful data instead of " + error);
                if (text != error) throw new Exception("Unexpected error code instead of " + error);
                return;
            }
            if (result.IsError == true) throw new Exception("Failed to read fixture");
            using var data = JsonDocument.Parse(text);
            var json = data.RootElement;
            if (json.GetProperty("buildingId").GetGuid() != expected.Building || json.GetProperty("revisionId").GetGuid() != expected.Revision
                || json.GetProperty("totalFloors").GetInt32() != (expected == a ? 5 : 8)
                || json.GetProperty("buildingType").GetString() != (expected == a ? "School" : "Apartment")
                || json.GetProperty("source").GetString() != "building.declared" || !json.TryGetProperty("updatedAt", out _)
                || json.EnumerateObject().Count() != 6 || text.Contains("PRIVATE"))
                throw new Exception("Incorrect or excessive data");
        }
        const string denied = "AI_CONTEXT_NOT_FOUND";
        await Check(a);
        Pass("pinned school summary and only approved fields");
        await Check(b, denied);
        Pass("foreign request id");
        await Check(a with { Building = b.Building }, denied);
        Pass("foreign building");
        await Check(a with { Revision = b.Revision }, denied);
        Pass("wrong revision");
        await Check(a with { Request = Guid.NewGuid() }, denied);
        Pass("invented request");
        await Check(a, denied, omitGrant: true);
        await Check(a, denied, a with { Admission = Guid.NewGuid() });
        Pass("missing and unknown grants");
        for (var i = 0; i < 50; i++)
            await Task.WhenAll(Check(a), Check(b, denied), Check(b, null, b), Check(a, denied, b));
        Pass("two organizations on one server, 100 valid and 100 denied");
        foreach (var (test, change, restore) in new[]
        {
            ("revocation", "users set is_active=false", "users set is_active=true"),
            ("changed role", "users set role='Trainee'", "users set role='OrganizationUser'"),
            ("inactive organization", "organizations set is_active=false", "organizations set is_active=true"),
            ("deleted building", "buildings set deleted_at=now()", "buildings set deleted_at=null"),
            ("changed declaration", "buildings set updated_at=now()", "buildings b set updated_at=s.building_stamp from pilot.scopes s where b.id=s.building_id"),
            ("changed revision", "revisions set updated_at=now()", "revisions r set updated_at=s.revision_stamp from pilot.scopes s where r.id=s.revision_id"),
            ("expired scope", "scopes set expires_at=now()", "scopes set expires_at=now()+interval '5 minutes'")
        })
        {
            await db.CreateCommand("update pilot." + change).ExecuteNonQueryAsync(ct);
            var stale = test is "changed declaration" or "changed revision";
            await Check(a, stale ? "AI_CONTEXT_STALE" : denied);
            await Check(a, denied, b);
            await db.CreateCommand("update pilot." + restore).ExecuteNonQueryAsync(ct);
            await Check(a);
            Pass(test + " and recovery");
        }
        const string gate = "on function pilot.summary(uuid,uuid,uuid,uuid)";
        await db.CreateCommand($"revoke execute {gate} from pilot_reader").ExecuteNonQueryAsync(ct);
        await Check(a, "AI_CONTEXT_UNAVAILABLE");
        await db.CreateCommand($"grant execute {gate} to pilot_reader").ExecuteNonQueryAsync(ct);
        await Check(a);
        Pass("database permission failure and recovery");
        await using (var blocker = await db.OpenConnectionAsync(ct))
        await using (var tx = await blocker.BeginTransactionAsync(ct))
        {
            await using var hold = new NpgsqlCommand("lock table pilot.buildings in access exclusive mode", blocker, tx);
            await hold.ExecuteNonQueryAsync(ct);
            await Check(a, "AI_CONTEXT_UNAVAILABLE");
            await tx.RollbackAsync(ct);
        }
        await Check(a);
        Pass("database lock timeout and recovery");
        // Synchronize on the actual SQL wait, rather than guessing with a sleep.
        foreach (var (name, change, key, expectedError, restore) in new[]
        {
            ("access revoked", "update pilot.users set is_active=false where id=$1", a.Actor, denied,
                "update pilot.users set is_active=true"),
            ("scope expired", "update pilot.scopes set expires_at=clock_timestamp() where request_id=$1", a.Request, denied,
                "update pilot.scopes set expires_at=now()+interval '5 minutes'"),
            ("revision changed", "update pilot.revisions set updated_at=clock_timestamp() where id=$1", a.Revision, "AI_CONTEXT_STALE",
                "update pilot.revisions r set updated_at=s.revision_stamp from pilot.scopes s where r.id=s.revision_id")
        })
        {
            await using var blocker = await db.OpenConnectionAsync(ct);
            await using var tx = await blocker.BeginTransactionAsync(ct);
            await using var hold = new NpgsqlCommand("lock table pilot.buildings in access exclusive mode", blocker, tx);
            await hold.ExecuteNonQueryAsync(ct);
            var pending = Task.WhenAll(Check(a, expectedError), Check(b, caller: b));
            await using var status = new NpgsqlCommand("""
                select count(distinct pid) >= 2 from pg_locks where not granted and relation='pilot.buildings'::regclass
                """, blocker, tx);
            while (await status.ExecuteScalarAsync(ct) is not true)
            {
                if (pending.IsCompleted) throw new Exception("Request did not wait on the fixture");
                await Task.Delay(5, ct);
            }
            await using var mutate = new NpgsqlCommand(change, blocker, tx);
            mutate.Parameters.AddWithValue(key);
            if (await mutate.ExecuteNonQueryAsync(ct) != 1) throw new Exception("Fixture did not change exactly one row");
            await tx.CommitAsync(ct);
            await pending;
            await using var reset = db.CreateCommand(restore);
            await reset.ExecuteNonQueryAsync(ct);
            await Check(a);
            Pass(name + " during queued read, other organization unaffected");
        }

        // Rotate the order to spread first-run and warm-cache effects across groups.
        int[] levels = [1, 4, 8];
        for (int run = 0; run < 9; run++)
        {
            var parallel = levels[(run + run / 3) % levels.Length];
            var times = new double[1000];
            process.Refresh();
            var cpu = process.TotalProcessorTime;
            var timer = Stopwatch.StartNew();
            await Parallel.ForEachAsync(Enumerable.Range(0, times.Length),
                new ParallelOptions { MaxDegreeOfParallelism = parallel, CancellationToken = ct },
                async (i, _) =>
                {
                    var start = Stopwatch.GetTimestamp();
                    var current = i % 2 == 0 ? a : b;
                    await Check(current, caller: current);
                    times[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                });
            timer.Stop();
            process.Refresh();
            Array.Sort(times);
            Console.WriteLine($"round={1 + run / 3} parallel={parallel} ok={times.Length} elapsed={timer.ElapsedMilliseconds}ms " +
                $"p95={times[times.Length * 95 / 100 - 1]:F2}ms p99={times[times.Length * 99 / 100 - 1]:F2}ms " +
                $"server_peak={process.PeakWorkingSet64 / 1048576d:F1}MiB " +
                $"server_cpu={(process.TotalProcessorTime - cpu).TotalMilliseconds:F0}ms");
        }
    }

    private static void Pass(string name) => Console.WriteLine("PASS " + name);
}
