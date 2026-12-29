using Npgsql;
using Xunit;

namespace Fire3D.AuthTests;

public sealed partial class AuthIntegrationTests
{
    private static string Operator268(string file) =>
        File.ReadAllText(Path.Combine(FindRepoRoot(),"scripts","category268-"+file+".sql"));

    [PostgresFact]
    public async Task Category268_inventory_is_verified_and_cutover_preserves_versions_and_disabled_items()
        => await VerifyCutover268(false);

    [PostgresFact]
    public async Task Category268_extra_classified_template_is_preserved_beyond_the_eight_baseline_items()
        => await VerifyCutover268(true);

    private async Task VerifyCutover268(bool extra)
    {
        using var admin=await RoleClient("PlatformAdmin");
        var actor=await UserId(admin);
        // COPY manifest shape, but no external file or live data needed.
        await ExecuteAsync($"""
            INSERT INTO organization_library_items(id,kind,code,is_active,created_by,created_at,updated_at)
            SELECT gen_random_uuid(),'ScenarioTemplate','DEMO268-'||n,n<=8,'{actor}',now(),now()
            FROM generate_series(1,20) AS n;
            INSERT INTO organization_library_versions(id,item_id,version_number,name,payload,payload_hash,status,published_by,published_at,created_by,created_at,updated_at)
            SELECT gen_random_uuid(),id,1,'Example',jsonb_build_object('state',jsonb_build_object(
             'workingHours',CASE WHEN split_part(code,'-',2)::integer%2=1 THEN 'InHours' ELSE 'OffHours' END)),
             repeat('a',64),'Published','{actor}',now(),'{actor}',now(),now()
            FROM organization_library_items WHERE code LIKE 'DEMO268-%'
            """);
        if (extra) await Published268("School","InHours");
        const string history="SELECT jsonb_agg(to_jsonb(v) ORDER BY v.id)::text FROM organization_library_versions v";
        var before=await ScalarAsync(history);
        var script=Operator268("review")+"""
            INSERT INTO pg_temp.review268
            SELECT i.id,i.code,i.is_active,i.revision,v.id,v.version_number,v.payload_hash,v.payload#>>'{state,workingHours}',NULL,
             CASE WHEN n<=4 THEN 'Apartment' WHEN n<=8 THEN 'School' END,
             CASE WHEN n<=4 THEN 'CC-0'||((n+1)/2) WHEN n<=8 THEN 'TH-0'||((n-3)/2) END
            FROM organization_library_items i JOIN organization_library_versions v ON v.item_id=i.id
            CROSS JOIN LATERAL (SELECT split_part(i.code,'-',2)::integer AS n) x
            WHERE i.code LIKE 'DEMO268-%';
            INSERT INTO pg_temp.review268
            SELECT i.id,i.code,i.is_active,i.revision,v.id,v.version_number,v.payload_hash,v.payload#>>'{state,workingHours}',
                   i.building_category_code,i.building_category_code,NULL
            FROM organization_library_items i JOIN organization_library_versions v ON v.item_id=i.id
            WHERE i.code NOT LIKE 'DEMO268-%';
            -- Independent reference keyed by business code, never derived from the proposed assignments.
            INSERT INTO pg_temp.approved268
            SELECT i.id,i.code,v.id,v.payload_hash,a.hours,a.category_code,a.family
            FROM (VALUES
              ('DEMO268-1','InHours','Apartment','CC-01'), ('DEMO268-2','OffHours','Apartment','CC-01'),
              ('DEMO268-3','InHours','Apartment','CC-02'), ('DEMO268-4','OffHours','Apartment','CC-02'),
              ('DEMO268-5','InHours','School','TH-01'), ('DEMO268-6','OffHours','School','TH-01'),
              ('DEMO268-7','InHours','School','TH-02'), ('DEMO268-8','OffHours','School','TH-02')
            ) a(code,hours,category_code,family)
            JOIN organization_library_items i ON i.code=a.code
            JOIN organization_library_versions v ON v.item_id=i.id AND v.version_number=1;
            """;
        async Task Cutover(string change="")
        {
            await using var connection=new NpgsqlConnection(testConnection);
            await connection.OpenAsync();
            await using var tx=await connection.BeginTransactionAsync();
            await using var cmd=new NpgsqlCommand(script+change+Operator268("apply"),connection,tx);
            await cmd.ExecuteNonQueryAsync();
            await tx.CommitAsync();
        }
        async Task Reject(string change,string reason)
        {
            var ex=await Assert.ThrowsAsync<PostgresException>(()=>Cutover(change));
            Assert.Contains(reason,ex.MessageText);
            Assert.Equal(0L,await ScalarAsync("SELECT count(*) FROM category_template_mode WHERE automatic"));
            Assert.Equal(extra ? 1L : 0L,await ScalarAsync("SELECT count(*) FROM organization_library_items WHERE building_category_code IS NOT NULL"));
        }
        await Reject("UPDATE review268 SET item_id=gen_random_uuid() WHERE code='DEMO268-1';","inventory changed");
        await Reject("UPDATE review268 SET family=NULL WHERE code='DEMO268-1';","eight reviewed");
        await Reject("UPDATE review268 SET payload_hash=repeat('b',64) WHERE active;","inventory changed");
        await Reject("""
            UPDATE review268 SET category_code=CASE code WHEN 'DEMO268-1' THEN 'School' ELSE 'Apartment' END,
                                 family=CASE code WHEN 'DEMO268-1' THEN 'TH-01' ELSE 'CC-01' END
            WHERE code IN ('DEMO268-1','DEMO268-5');
            ""","approval mismatch");
        await Reject("UPDATE approved268 SET item_id=gen_random_uuid() WHERE code='DEMO268-1';","approval mismatch");
        await Reject("DELETE FROM approved268 WHERE code='DEMO268-1';","approval mismatch");
        await Reject("UPDATE approved268 SET payload_hash=repeat('c',64) WHERE code='DEMO268-2';","approval mismatch");
        await Reject("""
            INSERT INTO building_category_template_links(category_code,hours,version_id)
            SELECT k,'InHours',version_id FROM review268 CROSS JOIN unnest(ARRAY['Apartment','School']) k
            WHERE code='DEMO268-1';
            ""","Unresolved");
        await Cutover();
        var rev=await ScalarAsync("SELECT sum(revision) FROM organization_library_items");
        await Cutover();
        Assert.Equal(rev,await ScalarAsync("SELECT sum(revision) FROM organization_library_items"));
        Assert.Equal(before,await ScalarAsync(history));
        Assert.Equal(12L,await ScalarAsync("SELECT count(*) FROM organization_library_items WHERE NOT is_active AND code LIKE 'DEMO268-%' AND building_category_code IS NULL"));
        Counts268(await Category265(admin,"School"),extra ? 3 : 2,2);
        Counts268(await Category265(admin,"Apartment"),2,2);
        Assert.Equal(8L,await ScalarAsync("SELECT count(*) FROM organization_library_items WHERE code LIKE 'DEMO268-%' AND is_active AND revision=2 AND building_category_code=CASE WHEN split_part(code,'-',2)::int<=4 THEN 'Apartment' ELSE 'School' END"));
        Assert.False((bool)(await ScalarAsync("SELECT has_function_privilege('fire3d_api','bc268_template_counts(text)','EXECUTE')"))!);
        Assert.False((bool)(await ScalarAsync("SELECT has_table_privilege('fire3d_api','category_template_mode','UPDATE')"))!);
    }
}
