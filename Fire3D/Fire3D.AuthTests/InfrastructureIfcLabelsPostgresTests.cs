using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Xunit;

namespace Fire3D.AuthTests;

// Old infrastructure versions carry the IFC class as label ("IfcBuildingElementProxy"). New versions, scenario snapshots and open
// drafts lose those labels; decided versions stay as they are.
public sealed partial class AuthIntegrationTests
{
    private static JsonObject LabelledItem(string fixtureId, string id, string category, string label)
    {
        var o = FixtureObject(fixtureId);
        o["id"] = id;
        o["category"] = category;
        o["label"] = label;
        return o;
    }

    private static JsonArray IfcLabelledItems() =>
    [
        LabelledItem("goal-exit", "goal-exit", "Exit", "IfcDoor"),
        LabelledItem("ext-1", "ext-1", "Equipment", "Bình bột ABC tầng 1"),
        LabelledItem("ext-1", "ext-2", "Equipment", "IfcBuildingElementProxy")
    ];

    private async Task<JsonArray> ItemsOf(Guid infrastructure) =>
        JsonNode.Parse((string)(await ScalarAsync($"SELECT items::text FROM fire_infrastructures WHERE id='{infrastructure}'"))!)!.AsArray();

    private static string? LabelOf(JsonArray items, string id) =>
        items.Single(o => o!["id"]!.GetValue<string>() == id)!["label"]?.GetValue<string>();

    [PostgresFact]
    public async Task Clean_items_drops_only_ifc_class_labels_and_keeps_the_order()
    {
        const string input = """
            [{"id":"a","label":"IfcBuildingElementProxy"},{"id":"b","label":"Bình bột ABC tầng 1"},{"id":"c","label":"Ifcdoor"},
             {"id":"d","label":"IFCDOOR"},{"id":"e"},{"id":"f","label":"Cửa IfcDoor"},{"id":"g","label":"IfcDoor","category":"Exit"},{"id":"h","label":7},5]
            """;
        const string expected = """
            [{"id":"a"},{"id":"b","label":"Bình bột ABC tầng 1"},{"id":"c","label":"Ifcdoor"},
             {"id":"d","label":"IFCDOOR"},{"id":"e"},{"id":"f","label":"Cửa IfcDoor"},{"id":"g","category":"Exit"},{"id":"h","label":7},5]
            """;
        Assert.Equal(true, await ScalarAsync($"SELECT fire_infrastructure_clean_items('{input}'::jsonb)='{expected}'::jsonb"));
        // Order is kept (jsonb equality on arrays is ordered; checked explicitly anyway).
        Assert.Equal("a,b,c,d,e,f,g,h", await ScalarAsync($"SELECT string_agg(COALESCE(x->>'id','-'),',' ORDER BY n) FROM jsonb_array_elements(fire_infrastructure_clean_items('{input}'::jsonb)) WITH ORDINALITY t(x,n) WHERE jsonb_typeof(x)='object'"));
        Assert.Equal("[]", await ScalarAsync("SELECT fire_infrastructure_clean_items('[]'::jsonb)::text"));
        Assert.Equal("{\"label\": \"IfcDoor\"}", await ScalarAsync("SELECT fire_infrastructure_clean_items('{\"label\":\"IfcDoor\"}'::jsonb)::text"));
        Assert.Equal(DBNull.Value, await ScalarAsync("SELECT fire_infrastructure_clean_items(NULL)"));
    }

    [PostgresFact]
    public async Task New_versions_and_scenario_snapshots_lose_ifc_labels_of_a_locked_version()
    {
        var g = await SeedEditorGeometry();
        await SeedEditorCatalog();
        var org = (Guid)(await ScalarAsync($"SELECT organization_id FROM revisions WHERE id='{g.Revision}'"))!;
        using var user = await RoleClient("OrganizationUser", org);

        // A version labelled like the pre-#239 seed, submitted and approved: it is locked with those labels.
        var created = await user.SendAsync(InfrastructureRequest(HttpMethod.Post, $"/api/revisions/{g.Revision}/fire-infrastructures", null, "ifc-label-v1"));
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var v1 = (await created.Content.ReadFromJsonAsync<JsonObject>())!["id"]!.GetValue<Guid>();
        var body = InfrastructureBody(g.Artifact);
        body["items"] = IfcLabelledItems();
        var put = await user.SendAsync(InfrastructureRequest(HttpMethod.Put, $"/api/fire-infrastructures/{v1}", created.Headers.ETag!.Tag, null, body));
        Assert.Equal(HttpStatusCode.OK, put.StatusCode);
        var submitted = await user.SendAsync(InfrastructureRequest(HttpMethod.Post, $"/api/fire-infrastructures/{v1}/submit", put.Headers.ETag!.Tag, "ifc-label-submit"));
        Assert.True(submitted.IsSuccessStatusCode, await submitted.Content.ReadAsStringAsync());
        var approved = await (await SharedExpert()).SendAsync(InfrastructureRequest(HttpMethod.Post, $"/api/expert/reviews/{v1}/approve", submitted.Headers.ETag!.Tag, "ifc-label-approve", new JsonObject()));
        Assert.True(approved.IsSuccessStatusCode, await approved.Content.ReadAsStringAsync());
        var lockedItems = (string)(await ScalarAsync($"SELECT items::text FROM fire_infrastructures WHERE id='{v1}'"))!;
        var lockedHash = (string)(await ScalarAsync($"SELECT content_hash FROM fire_infrastructures WHERE id='{v1}'"))!;

        // The merged document the validate route and the snapshot use has no IFC class as a name.
        var view = (string)(await ScalarAsync($"SELECT (scenario_infrastructure_view('{v1}','{{\"objects\":[]}}'::jsonb)->'state')::text"))!;
        Assert.DoesNotContain("\"label\": \"Ifc", view);
        Assert.Contains("Bình bột ABC tầng 1", view);

        // A scenario frozen on the locked version.
        var scenario = await CreateScenarioOn(user, g.Building);
        var draftCreated = await user.SendAsync(Keyed(HttpMethod.Post, $"/api/scenarios/{scenario}/draft", new { revisionId = g.Revision, infrastructureId = v1 }, "ifc-label-draft"));
        Assert.Equal(HttpStatusCode.Created, draftCreated.StatusCode);
        var draft = (await draftCreated.Content.ReadFromJsonAsync<JsonObject>())!["id"]!.GetValue<Guid>();
        var read = await user.GetAsync($"/api/scenario-drafts/{draft}");
        var own = await user.SendAsync(InfrastructureRequest(HttpMethod.Put, $"/api/scenario-drafts/{draft}", read.Headers.ETag!.Tag, null, PlanState(g.Artifact)));
        Assert.Equal(HttpStatusCode.NoContent, own.StatusCode);
        var snapshot = await user.SendAsync(Snapshot(draft, own.Headers.ETag!.Tag, "ifc-label-snapshot"));
        Assert.True(snapshot.StatusCode == HttpStatusCode.Created, await snapshot.Content.ReadAsStringAsync());
        var version = (await snapshot.Content.ReadFromJsonAsync<JsonObject>())!["id"]!.GetValue<Guid>();
        var frozen = JsonNode.Parse((string)(await ScalarAsync($"SELECT (state_snapshot->'objects')::text FROM scenario_versions WHERE id='{version}'"))!)!.AsArray();
        Assert.All(frozen, o => Assert.False(o!["label"]?.GetValue<string>().StartsWith("Ifc", StringComparison.Ordinal) ?? false));
        Assert.Equal("Bình bột ABC tầng 1", LabelOf(frozen, "ext-1"));
        Assert.Null(LabelOf(frozen, "ext-2"));
        Assert.Null(LabelOf(frozen, "goal-exit"));
        Assert.Equal(1L, await ScalarAsync($"SELECT count(*) FROM scenario_versions WHERE id='{version}' AND scenario_hash=fet3d_jsonb_payload_hash(state_snapshot)"));

        // A new version copied from the locked one has no IFC labels; the locked version is unchanged.
        var v2Response = await user.SendAsync(InfrastructureRequest(HttpMethod.Post, $"/api/revisions/{g.Revision}/fire-infrastructures", null, "ifc-label-v2"));
        Assert.Equal(HttpStatusCode.Created, v2Response.StatusCode);
        var v2 = (await v2Response.Content.ReadFromJsonAsync<JsonObject>())!;
        Assert.Equal(2, v2["version"]!.GetValue<int>());
        var copied = v2["items"]!.AsArray();
        Assert.Equal(3, copied.Count);
        Assert.Equal(new[] { "goal-exit", "ext-1", "ext-2" }, copied.Select(o => o!["id"]!.GetValue<string>()));
        Assert.Equal("Bình bột ABC tầng 1", LabelOf(copied, "ext-1"));
        Assert.Null(LabelOf(copied, "ext-2"));
        Assert.Null(LabelOf(copied, "goal-exit"));
        Assert.Equal("Exit", copied[0]!["category"]!.GetValue<string>());
        Assert.Equal(lockedItems, await ScalarAsync($"SELECT items::text FROM fire_infrastructures WHERE id='{v1}'"));
        Assert.Equal(lockedHash, await ScalarAsync($"SELECT content_hash FROM fire_infrastructures WHERE id='{v1}'"));
        Assert.Contains("IfcBuildingElementProxy", lockedItems);
    }

    [PostgresFact]
    public async Task Migration_cleans_open_drafts_only()
    {
        // The data statement of 20261129090000_InfrastructureIfcLabels, run again on rows written after the migration.
        using var stream = typeof(Fire3D.Infrastructure.Migrations.InfrastructureIfcLabels).Assembly
            .GetManifestResourceStream("Fire3D.Infrastructure.Persistence.Sql.InfrastructureIfcLabels.sql")!;
        var sql = await new StreamReader(stream).ReadToEndAsync();
        var update = Regex.Match(sql, @"UPDATE fire_infrastructures SET items=fire_infrastructure_clean_items\(items\)[^;]*;").Value;
        Assert.Contains("WHERE status='Draft'", update);

        var a = await SeedEditorGeometry();
        var b = await SeedEditorGeometry();
        var items = IfcLabelledItems().ToJsonString();
        Guid approved = Guid.NewGuid(), draft = Guid.NewGuid(), submitted = Guid.NewGuid();
        async Task Insert(Guid id, Guid revision, int version, string status, int rowRevision)
        {
            var decided = status == "Approved";
            await ExecuteAsync($"""
                INSERT INTO fire_infrastructures(id,revision_id,building_id,organization_id,version_number,status,row_revision,items,content_hash,created_by,submitted_by,submitted_at,decided_by,decided_at)
                SELECT '{id}',r.id,r.building_id,r.organization_id,{version},'{status}',{rowRevision},'{items}'::jsonb,
                 {(status == "Draft" ? "NULL" : $"'{new string('b', 64)}'")},'{adminId}',
                 {(status == "Draft" ? "NULL,NULL" : $"'{adminId}',now()")},{(decided ? $"'{adminId}',now()" : "NULL,NULL")}
                FROM revisions r WHERE r.id='{revision}'
                """);
        }
        await Insert(approved, a.Revision, 1, "Approved", 3);
        await Insert(draft, a.Revision, 2, "Draft", 1);
        await Insert(submitted, b.Revision, 1, "Submitted", 2);
        var approvedBefore = (string)(await ScalarAsync($"SELECT items::text FROM fire_infrastructures WHERE id='{approved}'"))!;
        var submittedBefore = (string)(await ScalarAsync($"SELECT items::text FROM fire_infrastructures WHERE id='{submitted}'"))!;

        await ExecuteAsync(update);

        var cleaned = await ItemsOf(draft);
        Assert.Equal(new[] { "goal-exit", "ext-1", "ext-2" }, cleaned.Select(o => o!["id"]!.GetValue<string>()));
        Assert.Equal("Bình bột ABC tầng 1", LabelOf(cleaned, "ext-1"));
        Assert.Null(LabelOf(cleaned, "ext-2"));
        Assert.Null(LabelOf(cleaned, "goal-exit"));
        Assert.Equal(2L, await ScalarAsync($"SELECT row_revision FROM fire_infrastructures WHERE id='{draft}'"));
        Assert.Equal((approvedBefore, 3L), ((string)(await ScalarAsync($"SELECT items::text FROM fire_infrastructures WHERE id='{approved}'"))!,
            (long)(await ScalarAsync($"SELECT row_revision FROM fire_infrastructures WHERE id='{approved}'"))!));
        Assert.Equal((submittedBefore, 2L), ((string)(await ScalarAsync($"SELECT items::text FROM fire_infrastructures WHERE id='{submitted}'"))!,
            (long)(await ScalarAsync($"SELECT row_revision FROM fire_infrastructures WHERE id='{submitted}'"))!));

        // Running it again changes nothing (a clean draft keeps its row_revision).
        await ExecuteAsync(update);
        Assert.Equal(2L, await ScalarAsync($"SELECT row_revision FROM fire_infrastructures WHERE id='{draft}'"));
    }
}
