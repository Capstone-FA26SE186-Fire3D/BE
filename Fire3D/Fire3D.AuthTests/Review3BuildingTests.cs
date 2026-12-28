using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Fire3D.Application.Buildings;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using Xunit;
namespace Fire3D.AuthTests;
public sealed class Review3RiskTests
{
    [Fact]
    public void Review3_legacy_create_idempotency_hash_stays_stable_when_address_codes_absent()
    {
        // Frozen independently hashed pre-Review-3 canonical request, including legacy location nulls.
        var request=new CreateBuildingRequest("Legacy","Apartment",2,new("1 Road","Old city","Old district",null,null,null),null);
        var org=Guid.Parse("11111111-1111-1111-1111-111111111111");
        Assert.Equal("b3c3bc0b4f7741a7e3eadb53fc93895e87cb25c4b29d661ca3d3d24958ac601a",BuildingCommandKey.Hash(org,request));
        var province=AddressCatalog.Snapshot.GetProperty("provinces")[0].GetProperty("code").GetString();
        Assert.NotEqual(BuildingCommandKey.Hash(org,request),BuildingCommandKey.Hash(org,request with {Location=request.Location! with {ProvinceCode=province}}));
    }

    [Theory]
    [InlineData("Apartment", 7)]
    [InlineData("School", 5)]
    public void Review3_floors_can_prove_highest_risk_without_area(string type, int floors)
        => Assert.Equal("Group1", LegacyRiskReference.Compute(type, floors, null));
    [Theory]
    [InlineData("Apartment", 1)]
    [InlineData("Apartment", 5)]
    [InlineData("School", 1)]
    [InlineData("School", 3)]
    public void Review3_missing_area_is_unknown_unless_highest_group_proven(string type, int floors)
        => Assert.Null(LegacyRiskReference.Compute(type, floors, null));
}
public sealed partial class AuthIntegrationTests
{
    [PostgresFact]
    public async Task Review3_reason_forward_migration_preserves_existing_history_receipts_and_gate_permissions()
    {
        var g=await Review3InventoryGeometry();
        using var admin=await RoleClient("PlatformAdmin");
        var url=$"/api/buildings/{g.Building}/facility-confirmations";
        var source=await admin.GetFromJsonAsync<JsonElement>(url+$"?revisionId={g.Revision}");
        using var message=Keyed(HttpMethod.Post,url,new {sourceRevisionId=g.Revision,sourceAttemptId=source.GetProperty("sourceAttemptId").GetGuid(),reason="Existing immutable history"},Guid.NewGuid().ToString());
        message.Headers.TryAddWithoutValidation("If-Match",source.GetProperty("etag").GetString());
        Assert.Equal(HttpStatusCode.OK,(await admin.SendAsync(message)).StatusCode);
        var history=(string)(await ScalarAsync($"SELECT to_jsonb(c)::text FROM building_facility_confirmations c WHERE building_id='{g.Building}'"))!;
        var receipt=(string)(await ScalarAsync($"SELECT to_jsonb(c)::text FROM building_facility_confirmation_receipts c WHERE building_id='{g.Building}'"))!;
        var upgradeName="fire3d_review3_upgrade_"+Guid.NewGuid().ToString("N");
        await using var root=new NpgsqlConnection(adminConnection); await root.OpenAsync();
        await new NpgsqlCommand($"CREATE DATABASE \"{upgradeName}\"",root).ExecuteNonQueryAsync();
        try
        {
            var target=new NpgsqlConnectionStringBuilder(testConnection){Database=upgradeName,Pooling=false}.ConnectionString;
            await using var db=BuildingContext(target);
            var migrator=db.GetService<IMigrator>();
            await migrator.MigrateAsync("20261218100000_BuildingReview3");
            await using var connection=new NpgsqlConnection(target); await connection.OpenAsync();
            async Task<object?> Value(string sql)=>await new NpgsqlCommand(sql,connection).ExecuteScalarAsync();
            async Task Exec(string sql)=>await new NpgsqlCommand(sql,connection).ExecuteNonQueryAsync();
            // Copy genuine API-created history/receipt as migration fixtures. FK dependencies
            // belong to the source test DB; replication mode is only for this isolated copy.
            await Exec($"SET session_replication_role=replica; INSERT INTO building_facility_confirmations SELECT * FROM jsonb_populate_record(NULL::building_facility_confirmations,'{history.Replace("'","''")}'::jsonb); INSERT INTO building_facility_confirmation_receipts SELECT * FROM jsonb_populate_record(NULL::building_facility_confirmation_receipts,'{receipt.Replace("'","''")}'::jsonb); SET session_replication_role=origin;");
            const string permissions="SELECT jsonb_build_object('owner',pg_get_userbyid(proowner),'security',prosecdef,'config',proconfig,'acl',proacl)::text FROM pg_proc WHERE oid='building_review3_gate(text,uuid,uuid,uuid,jsonb,text,bigint)'::regprocedure";
            var before=await Value(permissions);
            await migrator.MigrateAsync("20261223130000_GeometryMapPreview");
            // Default grants made to named browser roles survive a REVOKE FROM PUBLIC.
            await Exec("ALTER DEFAULT PRIVILEGES IN SCHEMA public GRANT EXECUTE ON FUNCTIONS TO anon,authenticated");
            // Production upgrades use an idempotent EF script. EF indents even
            // dollar-quoted SQL literals inside its conditional DO blocks.
            var script = migrator.GenerateScript("20261223130000_GeometryMapPreview",
                "20261228130000_ReviewedBuildingCategories", MigrationsSqlGenerationOptions.Idempotent);
            await Exec(script);
            await Exec(script);
            await migrator.MigrateAsync();
            Assert.Equal(before,await Value(permissions));
            foreach (var role in new[] { "anon", "authenticated" })
            foreach (var signature in new[]
            {
                "organization_scenario_search(uuid,text,integer,integer)",
                "geometry_map_backfill(uuid,jsonb)",
                "processing_expire_attempt(uuid,uuid)",
                "review3_facility_input(buildings,revisions)",
                "dossier_risk_snapshot(buildings,uuid)",
                "facility_risk_group_v1(text,integer,numeric)"
            })
                Assert.Equal(false, await Value($"SELECT has_function_privilege('{role}','{signature}','EXECUTE')"));
            var original = JsonNode.Parse(history)!.AsObject();
            original.Remove("category_version_id");
            original.Remove("risk_group");
            original.Remove("risk_rule_version");
            var upgraded = JsonNode.Parse((string)(await Value("SELECT to_jsonb(c)::text FROM building_facility_confirmations c"))!)!.AsObject();
            Assert.Null(upgraded["risk_group"]);
            Assert.Null(upgraded["risk_rule_version"]);
            Assert.Null(upgraded["category_version_id"]);
            upgraded.Remove("category_version_id");
            upgraded.Remove("risk_group");
            upgraded.Remove("risk_rule_version");
            Assert.True(JsonNode.DeepEquals(original, upgraded));
            Assert.Equal(receipt,await Value("SELECT to_jsonb(c)::text FROM building_facility_confirmation_receipts c"));
            Assert.Equal(true,await Value("SELECT review3_valid_confirmation_reason(E'Tầng 1\\nTầng 2\\tđã kiểm tra')"));
            Assert.Equal(false,await Value("SELECT review3_valid_confirmation_reason(E' \\r\\n\\t ')"));
            Assert.Equal(false,await Value("SELECT review3_valid_confirmation_reason('bad'||chr(1))"));
            var badHistory=JsonNode.Parse(history)!; badHistory["id"]=Guid.NewGuid(); badHistory["reason"]="bad\u0001note";
            var constraint=await Assert.ThrowsAsync<PostgresException>(()=>Exec($"INSERT INTO building_facility_confirmations SELECT * FROM jsonb_populate_record(NULL::building_facility_confirmations,'{badHistory.ToJsonString().Replace("'","''")}'::jsonb)"));
            Assert.Equal("23514",constraint.SqlState);
            await Assert.ThrowsAsync<PostgresException>(()=>Exec("UPDATE building_facility_confirmations SET reason='tampered'"));
            Assert.Empty(await db.Database.GetPendingMigrationsAsync());
        }
        finally
        {
            if(!upgradeName.StartsWith("fire3d_review3_upgrade_",StringComparison.Ordinal)) throw new InvalidOperationException();
            await new NpgsqlCommand($"DROP DATABASE \"{upgradeName}\"",root).ExecuteNonQueryAsync();
        }
    }

    [PostgresFact]
    public async Task Review3_multiline_reason_validation_and_replay_preserve_one_immutable_record_and_audit()
    {
        var g=await Review3InventoryGeometry();
        using var admin=await RoleClient("PlatformAdmin");
        var url=$"/api/buildings/{g.Building}/facility-confirmations";
        async Task<JsonElement> Read()=>await admin.GetFromJsonAsync<JsonElement>(url+$"?revisionId={g.Revision}");
        var source=await Read();
        async Task<HttpResponseMessage> Confirm(string reason,string key,string? tag=null)
        {
            using var message=Keyed(HttpMethod.Post,url,new {sourceRevisionId=g.Revision,sourceAttemptId=source.GetProperty("sourceAttemptId").GetGuid(),reason},key);
            message.Headers.TryAddWithoutValidation("If-Match",tag??source.GetProperty("etag").GetString());
            return await admin.SendAsync(message);
        }
        foreach(var reason in new[]{" \r\n\t ",new string('x',2001),"bad\u0001note","bad\u007fnote","bad\u0000note"})
        {
            var rejected=await Confirm(reason,Guid.NewGuid().ToString());
            Assert.Equal(HttpStatusCode.UnprocessableEntity,rejected.StatusCode);
            var error=await rejected.Content.ReadFromJsonAsync<JsonElement>();
            Assert.True(error.GetProperty("errors").TryGetProperty("reason",out _));
        }
        foreach(var reason in new[]{"Tầng 1: đã đối chiếu\nTầng 2: còn chênh lệch","Tầng 1\r\nTầng 2\tđã kiểm tra","Tầng 1\rTầng 2",new string('x',2000)," \tghi chú\r\n "})
        {
            source=await Read();
            var key=Guid.NewGuid().ToString();
            var first=await Confirm(reason,key);
            Assert.Equal(HttpStatusCode.OK,first.StatusCode);
            var saved=await first.Content.ReadFromJsonAsync<JsonElement>();
            var id=saved.GetProperty("current").GetProperty("id").GetGuid();
            Assert.Equal(reason.Trim(' ','\r','\n','\t'),saved.GetProperty("current").GetProperty("reason").GetString());
            // Lost responses replay even after unrelated building data changes and the current ETag moves.
            await ExecuteAsync($"UPDATE buildings SET updated_at=clock_timestamp() WHERE id='{g.Building}'");
            foreach(var tag in new[]{source.GetProperty("etag").GetString(),(await Read()).GetProperty("etag").GetString()})
            {
                var replay=await Confirm(reason,key,tag);
                Assert.Equal(HttpStatusCode.OK,replay.StatusCode);
                Assert.Equal(id,(await replay.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("current").GetProperty("id").GetGuid());
            }
            Assert.Equal(1L,await ScalarAsync($"SELECT count(*) FROM audit_logs WHERE target_entity='FacilityConfirmation' AND target_id='{id}'"));
            await Assert.ThrowsAsync<Npgsql.PostgresException>(()=>ExecuteAsync($"UPDATE building_facility_confirmations SET reason='changed' WHERE id='{id}'"));
            Assert.Equal(JsonValueKind.Null,(await Read()).GetProperty("current").ValueKind);
        }
        Assert.Equal(5L,await ScalarAsync($"SELECT count(*) FROM building_facility_confirmations WHERE building_id='{g.Building}'"));
    }

    [PostgresFact]
    public async Task Review3_unknown_mapping_counts_remain_explicit_null_through_worker_issue_api()
    {
        var revision=await SeedVerifiedIfcRevision();
        var metadata=JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory,"Fixtures","Review3","building_metadata.json")))!.AsObject();
        var issues=JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory,"Fixtures","Review3","registered-issues.json")))!.AsArray();
        // Legacy geometry can leave mapping coverage unknown while the IFC source entity inventory is complete.
        var summary=issues.Single(i=>i!["code"]!.GetValue<string>()=="IFC_INVENTORY_SUMMARY")!;
        summary["evidence"]!["mapping"]=new JsonObject { ["missingGeometryCount"]=null,["missingSemanticCount"]=null };
        await SeedEquipmentGeometry(revision,metadata,issues.Select(i=>(object)JsonSerializer.SerializeToElement(i)).ToArray());
        using var admin=await RoleClient("PlatformAdmin");
        var page=await admin.GetFromJsonAsync<JsonElement>($"/api/revisions/{revision}/issues?pageSize=100");
        var stored=page.GetProperty("items").EnumerateArray().Single(i=>i.GetProperty("issueCode").GetString()=="IFC_INVENTORY_SUMMARY").GetProperty("evidence").GetProperty("mapping");
        foreach(var key in new[]{"missingGeometryCount","missingSemanticCount"})
        {
            Assert.True(stored.TryGetProperty(key,out var count));
            Assert.Equal(JsonValueKind.Null,count.ValueKind);
        }
    }

    [PostgresFact]
    public async Task Review3_openapi_describes_source_headers_and_additive_building_fields()
    {
        var root=await client.GetFromJsonAsync<JsonElement>("/openapi/v1.json");
        var paths=root.GetProperty("paths");
        foreach(var path in new[]{"/api/building-categories","/api/admin/building-categories","/api/address-catalog/provinces","/api/address-catalog/wards","/api/buildings/{id}/facility-confirmations"})
            Assert.True(paths.GetProperty(path).TryGetProperty("get",out _));
        foreach (var (path, method, headers) in new[]
        {
            ("/api/admin/building-categories", "post", new[] { "Idempotency-Key" }),
            ("/api/admin/building-categories/{code}/versions", "post", new[] { "If-Match", "Idempotency-Key" }),
            ("/api/admin/building-categories/{code}/templates", "put", new[] { "If-Match" })
        })
        {
            var operation = paths.GetProperty(path).GetProperty(method);
            foreach (var header in headers)
                Assert.Contains(operation.GetProperty("parameters").EnumerateArray(), p =>
                    p.GetProperty("name").GetString() == header && p.GetProperty("required").GetBoolean());
            Assert.True(operation.GetProperty("responses").GetProperty(method == "post" ? "201" : "200")
                .GetProperty("headers").TryGetProperty("ETag",out _));
        }
        var confirm=paths.GetProperty("/api/buildings/{id}/facility-confirmations").GetProperty("post");
        foreach(var header in new[]{"If-Match","Idempotency-Key"})
            Assert.Contains(confirm.GetProperty("parameters").EnumerateArray(),p=>p.GetProperty("name").GetString()==header && p.GetProperty("required").GetBoolean());
        Assert.True(confirm.GetProperty("responses").GetProperty("200").GetProperty("headers").TryGetProperty("ETag",out _));
        var schemas=root.GetProperty("components").GetProperty("schemas");
        foreach(var name in new[]{"BuildingResponse","BuildingSummaryResponse","PlanDossierHazard"})
            foreach(var field in new[]{"riskStatus","riskMissingFields"}) Assert.True(schemas.GetProperty(name).GetProperty("properties").TryGetProperty(field,out _));
        var output=Environment.GetEnvironmentVariable("FIRE3D_OPENAPI_OUTPUT");
        if(output is not null) await File.WriteAllTextAsync(output,root.GetRawText());
    }

    [PostgresFact]
    public async Task Review3_worker_inventory_evidence_survives_register_complete_and_issue_api()
    {
        var revision=await SeedVerifiedIfcRevision();
        var metadata=JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory,"Fixtures","Review3","building_metadata.json")))!.AsObject();
        var issues=JsonSerializer.Deserialize<JsonElement[]>(await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory,"Fixtures","Review3","registered-issues.json")))!.Cast<object>().Append(new
        {
            severity="Warning",code="IFC_DIAGNOSTIC",message="Synthetic diagnostic",ifcGlobalIds=new[]{"0000000000000000003qAt"},
            evidence=new {step="geometry",localPath="C:/private/model.ifc",username="fixture-operator",url="https://example.invalid/private",floor="unverified"}
        }).ToArray();
        await SeedEquipmentGeometry(revision,metadata,issues);
        using var admin=await RoleClient("PlatformAdmin");
        var page=await admin.GetFromJsonAsync<JsonElement>($"/api/revisions/{revision}/issues?pageSize=100");
        var summary=page.GetProperty("items").EnumerateArray().Single(i=>i.GetProperty("issueCode").GetString()=="IFC_INVENTORY_SUMMARY");
        var evidence=summary.GetProperty("evidence");
        Assert.True(evidence.TryGetProperty("counts",out var counts));
        Assert.Equal(4,counts.GetProperty("storeys").GetInt32());
        Assert.Equal(3,counts.GetProperty("stairFlights").GetInt32());
        Assert.Equal(2,evidence.GetProperty("stairGrouping").GetProperty("groups")[0].GetProperty("flightGlobalIds").GetArrayLength());
        Assert.True(evidence.GetProperty("lists").GetProperty("spaces").GetProperty("complete").GetBoolean());
        var missing=page.GetProperty("items").EnumerateArray().Single(i=>i.GetProperty("issueCode").GetString()=="IFC_MAPPING_INCOMPLETE");
        Assert.Equal("mapping",missing.GetProperty("evidence").GetProperty("step").GetString());
        Assert.Equal(6,missing.GetProperty("ifcGlobalIds").GetArrayLength());
        var diagnostic=page.GetProperty("items").EnumerateArray().Single(i=>i.GetProperty("issueCode").GetString()=="IFC_DIAGNOSTIC");
        foreach(var key in new[]{"localPath","username","url","floor"}) Assert.False(diagnostic.GetProperty("evidence").TryGetProperty(key,out _));
        Assert.Equal("geometry",diagnostic.GetProperty("evidence").GetProperty("step").GetString());
    }

    private async Task<(Guid Revision, Guid Building)> Review3InventoryGeometry()
    {
        var revision=await SeedVerifiedIfcRevision();
        var metadata=JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory,"Fixtures","Review3","building_metadata.json")))!.AsObject();
        await SeedEquipmentGeometry(revision,metadata);
        return (revision,(Guid)(await ScalarAsync($"SELECT building_id FROM revisions WHERE id='{revision}'"))!);
    }

    [PostgresFact]
    public async Task Review3_new_worker_attempt_and_revision_invalidate_confirmation_history()
    {
        var g=await Review3InventoryGeometry();
        using var admin=await RoleClient("PlatformAdmin");
        var path=$"/api/buildings/{g.Building}/facility-confirmations";
        async Task<JsonElement> Read()=>await admin.GetFromJsonAsync<JsonElement>(path+$"?revisionId={g.Revision}");
        async Task<HttpResponseMessage> Confirm(JsonElement source)
        {
            using var request=Keyed(HttpMethod.Post,path,new {sourceRevisionId=g.Revision,sourceAttemptId=source.GetProperty("sourceAttemptId").GetGuid(),reason="Compared accepted inventory"},Guid.NewGuid().ToString());
            request.Headers.TryAddWithoutValidation("If-Match",source.GetProperty("etag").GetString());
            return await admin.SendAsync(request);
        }
        var original=await Read();
        var saved=await Confirm(original);
        Assert.Equal(HttpStatusCode.OK,saved.StatusCode);
        Assert.Equal(3,(await saved.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("current").GetProperty("ifcReading").GetProperty("counts").GetProperty("stairFlights").GetInt32());
        var metadata=JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory,"Fixtures","Review3","building_metadata.json")))!.AsObject();
        // Public Process correctly reuses its verified input and permits one validation per job.
        // Seed a distinct operator/toolchain input job; preserve the complete previous job and history.
        var nextJob=Guid.NewGuid();
        var nextInput=Sha("review3 toolchain input");
        await ExecuteAsync($"""
            INSERT INTO processing_jobs(id,revision_id,source_document_id,kind,job_key,status,input_hash,created_at)
            SELECT '{nextJob}',revision_id,source_document_id,'Geometry',gen_random_uuid(),'Queued','{nextInput}',clock_timestamp()
            FROM processing_jobs WHERE revision_id='{g.Revision}' AND kind='Geometry' LIMIT 1;
            SELECT enqueue_integration_outbox_event('review3-toolchain:{nextJob}','ProcessingJob','{nextJob}','ProcessingJobRequested','1',
             jsonb_build_object('job_id','{nextJob}'::uuid,'revision_id','{g.Revision}'::uuid,'input_hash','{nextInput}'));
            """);
        await SeedEquipmentGeometry(g.Revision,metadata,jobId:nextJob);
        var next=await Read();
        Assert.NotEqual(original.GetProperty("sourceAttemptId").GetGuid(),next.GetProperty("sourceAttemptId").GetGuid());
        Assert.Equal(JsonValueKind.Null,next.GetProperty("current").ValueKind);
        Assert.Single(next.GetProperty("history").EnumerateArray());
        Assert.Equal(HttpStatusCode.PreconditionFailed,(await Confirm(original)).StatusCode);
        Assert.Equal(HttpStatusCode.OK,(await Confirm(next)).StatusCode);
        await SeedVerifiedIfcRevisionIn(g.Building,"Review 3 next revision");
        var oldRevision=await Read();
        Assert.Equal(JsonValueKind.Null,oldRevision.GetProperty("current").ValueKind);
        Assert.Equal(2,oldRevision.GetProperty("history").GetArrayLength());
        Assert.Equal(HttpStatusCode.PreconditionFailed,(await Confirm(oldRevision)).StatusCode);
    }

    [PostgresFact]
    public async Task Review3_legacy_geometry_cannot_create_numeric_confirmation_without_worker_inventory()
    {
        var g=await SeedEditorGeometry();
        using var admin=await RoleClient("PlatformAdmin");
        var path=$"/api/buildings/{g.Building}/facility-confirmations";
        var read=await admin.GetAsync(path+$"?revisionId={g.Revision}");
        Assert.Equal(HttpStatusCode.OK,read.StatusCode);
        var body=await read.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(JsonValueKind.Null,body.GetProperty("ifcReading").GetProperty("counts").ValueKind);
        using var message=Keyed(HttpMethod.Post,path,new {sourceRevisionId=g.Revision,sourceAttemptId=body.GetProperty("sourceAttemptId").GetGuid(),reason="Legacy metadata"},Guid.NewGuid().ToString());
        message.Headers.TryAddWithoutValidation("If-Match",read.Headers.ETag!.Tag);
        var result=await admin.SendAsync(message);
        Assert.Equal(HttpStatusCode.UnprocessableEntity,result.StatusCode);
        Assert.Contains("FACILITY_INVENTORY_REQUIRED",await result.Content.ReadAsStringAsync());
    }

    [PostgresFact]
    public async Task Review3_concurrent_confirmations_accept_only_one_source_etag()
    {
        var g=await Review3InventoryGeometry();
        using var admin=await RoleClient("PlatformAdmin");
        var path=$"/api/buildings/{g.Building}/facility-confirmations";
        var get=await admin.GetAsync(path+$"?revisionId={g.Revision}");
        var source=await get.Content.ReadFromJsonAsync<JsonElement>();
        async Task<HttpResponseMessage> Confirm()
        {
            using var message=Keyed(HttpMethod.Post,path,new {sourceRevisionId=g.Revision,sourceAttemptId=source.GetProperty("sourceAttemptId").GetGuid(),reason="Concurrent comparison"},Guid.NewGuid().ToString());
            message.Headers.TryAddWithoutValidation("If-Match",get.Headers.ETag!.Tag);
            return await admin.SendAsync(message);
        }
        var results=await Task.WhenAll(Confirm(),Confirm());
        Assert.Single(results,r=>r.StatusCode==HttpStatusCode.OK);
        Assert.Single(results,r=>r.StatusCode==HttpStatusCode.PreconditionFailed);
        Assert.Equal(1L,await ScalarAsync($"SELECT count(*) FROM building_facility_confirmations WHERE building_id='{g.Building}'"));
    }

    [PostgresFact]
    public async Task Review3_confirmation_snapshots_are_immutable_idempotent_and_invalidated_by_source_change()
    {
        var g = await Review3InventoryGeometry();
        await ExecuteAsync($"UPDATE buildings SET building_type='Apartment',total_floors=6,floor_area_square_meters=1000 WHERE id='{g.Building}'");
        var snapshot = $"SELECT dossier_risk_snapshot(b,'{g.Revision}')::text FROM buildings b WHERE id='{g.Building}'";
        Assert.Equal("{}", await ScalarAsync(snapshot));
        using var admin = await RoleClient("PlatformAdmin");
        var url=$"/api/buildings/{g.Building}/facility-confirmations";
        var read=await admin.GetAsync(url+$"?revisionId={g.Revision}");
        Assert.Equal(HttpStatusCode.OK,read.StatusCode);
        var source=await read.Content.ReadFromJsonAsync<JsonElement>();
        var attempt=source.GetProperty("sourceAttemptId").GetGuid();
        var key=Guid.NewGuid().ToString();
        async Task<HttpResponseMessage> Confirm(string tag,string reason="Compared worker and declaration",string? useKey=null)
        {
            using var message=Keyed(HttpMethod.Post,url,new {sourceRevisionId=g.Revision,sourceAttemptId=attempt,reason},useKey??key);
            message.Headers.TryAddWithoutValidation("If-Match",tag);
            return await admin.SendAsync(message);
        }
        var first=await Confirm(read.Headers.ETag!.Tag);
        Assert.Equal(HttpStatusCode.OK,first.StatusCode);
        var saved=await first.Content.ReadFromJsonAsync<JsonElement>();
        var id=saved.GetProperty("current").GetProperty("id").GetGuid();
        Assert.Equal("Group2", saved.GetProperty("current").GetProperty("riskGroup").GetString());
        Assert.Equal("ND105-2025-PLII-v1", saved.GetProperty("current").GetProperty("riskRuleVersion").GetString());
        var hazard = JsonNode.Parse((string)(await ScalarAsync(snapshot))!)!;
        Assert.Equal(id.ToString(), hazard["confirmationId"]!.ToString());
        Assert.Equal("Group2", hazard["riskGroup"]!.ToString());
        var plan = (await admin.GetFromJsonAsync<JsonElement>($"/api/buildings/{g.Building}/plan-dossier")).GetProperty("hazard");
        Assert.Equal(id, plan.GetProperty("confirmationId").GetGuid());
        Assert.Equal("Group2", plan.GetProperty("riskGroup").GetString());
        Assert.Equal("ND105-2025-PLII-v1", plan.GetProperty("riskRuleVersion").GetString());
        var replay=await Confirm(read.Headers.ETag.Tag);
        Assert.Equal(HttpStatusCode.OK,replay.StatusCode);
        Assert.Equal(id,(await replay.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("current").GetProperty("id").GetGuid());
        Assert.Equal(HttpStatusCode.Conflict,(await Confirm(read.Headers.ETag.Tag,"Different reason")).StatusCode);
        await ExecuteAsync($"UPDATE buildings SET total_floors=total_floors+1,updated_at=clock_timestamp() WHERE id='{g.Building}'");
        Assert.Equal(HttpStatusCode.PreconditionFailed,(await Confirm(first.Headers.ETag!.Tag,useKey:Guid.NewGuid().ToString())).StatusCode);
        var after=await admin.GetFromJsonAsync<JsonElement>(url+$"?revisionId={g.Revision}");
        Assert.Equal(JsonValueKind.Null,after.GetProperty("current").ValueKind);
        Assert.Equal(1,after.GetProperty("history").GetArrayLength());
        Assert.False(after.GetProperty("history")[0].GetProperty("isCurrent").GetBoolean());
        Assert.Equal("Group2", after.GetProperty("history")[0].GetProperty("riskGroup").GetString());
        var live = (await admin.GetFromJsonAsync<JsonElement>($"/api/buildings/{g.Building}/plan-dossier")).GetProperty("hazard");
        Assert.Equal("Group1", live.GetProperty("riskGroup").GetString());
        Assert.Equal(JsonValueKind.Null, live.GetProperty("confirmationId").ValueKind);
        Assert.Equal("{}", await ScalarAsync(snapshot));
        await Assert.ThrowsAsync<Npgsql.PostgresException>(()=>ExecuteAsync($"UPDATE building_facility_confirmations SET reason='tampered' WHERE id='{id}'"));
        foreach(var table in new[]{"building_facility_confirmations","building_facility_confirmation_receipts"})
        {
            Assert.Equal(false,await ScalarAsync($"SELECT has_table_privilege('fire3d_api','{table}','SELECT,INSERT,UPDATE,DELETE')"));
            Assert.Equal(true,await ScalarAsync($"SELECT relrowsecurity FROM pg_class WHERE oid='{table}'::regclass"));
        }
        Assert.Equal("fet3d_ifc_upload_owner",await ScalarAsync("SELECT pg_get_userbyid(proowner) FROM pg_proc WHERE oid='building_review3_gate(text,uuid,uuid,uuid,jsonb,text,bigint)'::regprocedure"));
        Assert.Equal(true,await ScalarAsync("SELECT prosecdef AND proconfig @> ARRAY['search_path=pg_catalog, public, pg_temp'] FROM pg_proc WHERE oid='building_review3_gate(text,uuid,uuid,uuid,jsonb,text,bigint)'::regprocedure"));
        Assert.Equal(true,await ScalarAsync("SELECT has_function_privilege('fire3d_api','building_review3_gate(text,uuid,uuid,uuid,jsonb,text,bigint)','EXECUTE')"));
        Assert.Equal(false,await ScalarAsync("SELECT has_function_privilege('anon','building_review3_gate(text,uuid,uuid,uuid,jsonb,text,bigint)','EXECUTE')"));
    }
    [PostgresFact]
    public async Task Review3_modern_address_validates_parentage_and_preserves_legacy_fields()
    {
        var tenant = await SeedAiTenant();
        using var org = await RoleClient("OrganizationUser", tenant.Org);
        var provinces = await org.GetFromJsonAsync<JsonElement>("/api/address-catalog/provinces");
        Assert.Equal(34, provinces.GetProperty("items").GetArrayLength());
        var province = provinces.GetProperty("items")[0].GetProperty("code").GetString();
        var another = provinces.GetProperty("items")[1].GetProperty("code").GetString();
        var wards = await org.GetFromJsonAsync<JsonElement>($"/api/address-catalog/wards?provinceCode={province}");
        var ward = wards.GetProperty("items")[0].GetProperty("code").GetString();
        var invalid = await PostBuilding(org,new {name="Invalid address",buildingType="School",totalFloors=2,location=new {provinceCode=another,wardCode=ward}});
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        var valid = await PostBuilding(org,new {name="Modern address",buildingType="School",totalFloors=2,location=new {provinceCode=province,wardCode=ward,city="Legacy city",district="Legacy district"}});
        Assert.Equal(HttpStatusCode.Created, valid.StatusCode);
        var validBody=await valid.Content.ReadFromJsonAsync<JsonElement>();
        var location=validBody.GetProperty("location");
        Assert.Equal(province,location.GetProperty("provinceCode").GetString());
        Assert.Equal(ward,location.GetProperty("wardCode").GetString());
        Assert.Equal("Legacy district",location.GetProperty("district").GetString());
        var buildingId=validBody.GetProperty("id").GetGuid();
        var dossier=await org.GetFromJsonAsync<JsonElement>($"/api/buildings/{buildingId}/plan-dossier");
        var address=dossier.GetProperty("header").GetProperty("address").GetString()!;
        Assert.Contains(provinces.GetProperty("items")[0].GetProperty("name").GetString()!,address);
        Assert.Contains(wards.GetProperty("items")[0].GetProperty("name").GetString()!,address);
        Assert.DoesNotContain("Legacy",address);
    }
    [PostgresFact]
    public async Task Risk_snapshot_rule_matches_existing_thresholds_and_incomplete_inputs()
    {
        await using var connection = new NpgsqlConnection(testConnection);
        await connection.OpenAsync();
        await using var cmd = new NpgsqlCommand("""
            SELECT kind,floors,area,facility_risk_group_v1(kind,floors,area),bc265_risk(kind,floors,area)
            FROM unnest(ARRAY['School','Apartment','Other']) kind
            CROSS JOIN generate_series(1,8) floors
            CROSS JOIN unnest(ARRAY[NULL,999.99,1000,1000.01,1499.99,1500,1500.01,2999.99,3000,3000.01]) area
            """,connection);
        await using var reader = await cmd.ExecuteReaderAsync();
        var n = 0;
        while (await reader.ReadAsync())
        {
            Assert.Equal(LegacyRiskReference.Compute(reader.GetString(0),reader.GetInt32(1),reader.IsDBNull(2) ? null : reader.GetDecimal(2)),
                reader.IsDBNull(3) ? null : reader.GetString(3));
            Assert.Equal(reader.GetValue(3), reader.GetValue(4));
            n++;
        }
        Assert.Equal(240, n);
    }

    [PostgresFact]
    public async Task Review3_confirmation_requires_accepted_geometry_and_tenant_access()
    {
        var tenant = await SeedAiTenant();
        var revision = await SeedVerifiedIfcRevisionIn(tenant.Building,"r1");
        using var org = await RoleClient("OrganizationUser", tenant.Org);
        var get = await org.GetAsync($"/api/buildings/{tenant.Building}/facility-confirmations?revisionId={revision}");
        Assert.Equal(HttpStatusCode.OK, get.StatusCode);
        using var trainee = await RoleClient("Trainee");
        Assert.Equal(HttpStatusCode.Forbidden, (await trainee.GetAsync($"/api/buildings/{tenant.Building}/facility-confirmations?revisionId={revision}")).StatusCode);
        using var denied=Keyed(HttpMethod.Post,$"/api/buildings/{tenant.Building}/facility-confirmations",new {sourceRevisionId=revision,sourceAttemptId=(Guid?)null,reason="Forbidden trainee"},Guid.NewGuid().ToString());
        denied.Headers.TryAddWithoutValidation("If-Match",get.Headers.ETag!.Tag);
        Assert.Equal(HttpStatusCode.Forbidden,(await trainee.SendAsync(denied)).StatusCode);
        var other = await SeedAiTenant();
        using var stranger = await RoleClient("OrganizationUser", other.Org);
        Assert.Equal(HttpStatusCode.NotFound, (await stranger.GetAsync($"/api/buildings/{tenant.Building}/facility-confirmations?revisionId={revision}")).StatusCode);
        using var hidden=Keyed(HttpMethod.Post,$"/api/buildings/{tenant.Building}/facility-confirmations",new {sourceRevisionId=revision,sourceAttemptId=(Guid?)null,reason="Other organization"},Guid.NewGuid().ToString());
        hidden.Headers.TryAddWithoutValidation("If-Match",get.Headers.ETag!.Tag);
        Assert.Equal(HttpStatusCode.NotFound,(await stranger.SendAsync(hidden)).StatusCode);
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/buildings/{tenant.Building}/facility-confirmations") { Content = JsonContent.Create(new { sourceRevisionId=revision, sourceAttemptId=(Guid?)null, reason="Reviewed facility" }) };
        request.Headers.TryAddWithoutValidation("If-Match", get.Headers.ETag!.ToString());
        request.Headers.TryAddWithoutValidation("Idempotency-Key", Guid.NewGuid().ToString());
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await org.SendAsync(request)).StatusCode);
    }

    [PostgresFact]
    public async Task Review3_catalog_admin_uses_etag_and_disallows_creating_categories_via_put()
    {
        using var admin = await RoleClient("PlatformAdmin");
        var catalog = await admin.GetFromJsonAsync<JsonElement>("/api/admin/building-categories");
        var apartment = catalog.GetProperty("items").EnumerateArray().Single(x=>x.GetProperty("code").GetString()=="Apartment");
        async Task<HttpResponseMessage> Put(string code, object body, string tag)
        {
            using var message = new HttpRequestMessage(HttpMethod.Put, $"/api/admin/building-categories/{code}") { Content = JsonContent.Create(body) };
            message.Headers.TryAddWithoutValidation("If-Match", tag);
            return await admin.SendAsync(message);
        }
        var tag = apartment.GetProperty("etag").GetString()!;
        var changed=await Put("Apartment", new {label="Residential",isActive=true,ruleKey="Apartment"}, tag);
        Assert.Equal(HttpStatusCode.OK, changed.StatusCode);
        var nextTag=(await changed.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("etag").GetString()!;
        Assert.Equal(HttpStatusCode.UnprocessableEntity,(await Put("Apartment",new {label="Residential",isActive=true,ruleKey="School"},nextTag)).StatusCode);
        Assert.Equal(HttpStatusCode.PreconditionFailed, (await Put("Apartment", new {label="Old",isActive=true,ruleKey="Apartment"}, tag)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Put("CollectiveHousing",new {label="Test only",isActive=true,ruleKey="Apartment"}, "\"0\"")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Put("CollectiveHousing",new {label="Test only",isActive=false,ruleKey="Apartment"}, "\"0\"")).StatusCode);
        Assert.Equal(HttpStatusCode.OK,(await Put("Apartment",new {label="Residential",isActive=false,ruleKey="Apartment"},nextTag)).StatusCode);
        var tenant=await SeedAiTenant();
        using var org=await RoleClient("OrganizationUser",tenant.Org);
        Assert.Equal(HttpStatusCode.BadRequest,(await PostBuilding(org,new {name="Unavailable category",buildingType="Apartment",totalFloors=3})).StatusCode);
        var historic=await org.GetFromJsonAsync<JsonElement>("/api/building-categories");
        Assert.Contains(historic.GetProperty("items").EnumerateArray(),c=>c.GetProperty("code").GetString()=="Apartment" && !c.GetProperty("isActive").GetBoolean());
    }
    [PostgresFact]
    public async Task Review3_catalog_is_available_to_owners_and_admin_but_not_trainee()
    {
        var tenant = await SeedAiTenant();
        using var org = await RoleClient("OrganizationUser", tenant.Org);
        var response = await org.GetAsync("/api/building-categories");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var catalog = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(2, catalog.GetProperty("items").GetArrayLength());
        using var trainee = await RoleClient("Trainee");
        Assert.Equal(HttpStatusCode.Forbidden, (await trainee.GetAsync("/api/building-categories")).StatusCode);
    }
    [PostgresFact]
    public async Task Review3_missing_area_roundtrips_in_details_and_list()
    {
        var tenant = await SeedAiTenant();
        using var org = await RoleClient("OrganizationUser", tenant.Org);
        var created = await PostBuilding(org, new { name="Incomplete declaration", buildingType="Apartment", totalFloors=5 });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var body = await created.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(JsonValueKind.Null, body.GetProperty("riskGroup").ValueKind);
        Assert.Equal("Incomplete", body.GetProperty("riskStatus").GetString());
        Assert.Equal("floorAreaSquareMeters", body.GetProperty("riskMissingFields")[0].GetString());
        var list = await org.GetFromJsonAsync<JsonElement>("/api/buildings?pageSize=100");
        var item = list.GetProperty("items").EnumerateArray().Single(x=>x.GetProperty("id").GetGuid()==body.GetProperty("id").GetGuid());
        Assert.Equal("Incomplete",item.GetProperty("riskStatus").GetString());
        var dossier=await org.GetFromJsonAsync<JsonElement>($"/api/buildings/{body.GetProperty("id").GetGuid()}/plan-dossier");
        Assert.Equal("Incomplete",dossier.GetProperty("hazard").GetProperty("riskStatus").GetString());
        Assert.Equal(JsonValueKind.Null,dossier.GetProperty("hazard").GetProperty("riskGroup").ValueKind);
    }
}
