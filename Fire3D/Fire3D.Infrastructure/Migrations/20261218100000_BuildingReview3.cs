using Fire3D.Application.Buildings;
using Fire3D.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Fire3D.Infrastructure.Migrations;

[DbContext(typeof(Fire3DDbContext))]
[Migration("20261218100000_BuildingReview3")]
public sealed class BuildingReview3 : Migration
{
    protected override void Up(MigrationBuilder builder)
    {
        using var stream = typeof(BuildingReview3).Assembly.GetManifestResourceStream("Fire3D.Infrastructure.Persistence.Sql.BuildingReview3.sql")!;
        builder.Sql(new StreamReader(stream).ReadToEnd());
        // Official NSO response frozen on 2026-12-18. No network request during migration or normal API execution.
        var snapshot = AddressCatalog.Snapshot.GetRawText().Replace("'", "''");
        builder.Sql($"""
            INSERT INTO address_provinces(code,name) SELECT code,name FROM jsonb_to_recordset('{snapshot}'::jsonb->'provinces') AS p(code text,name text);
            INSERT INTO address_wards(code,name,province_code) SELECT code,name,"provinceCode" FROM jsonb_to_recordset('{snapshot}'::jsonb->'wards') AS w(code text,name text,"provinceCode" text);
            INSERT INTO address_catalog_source(source,version,as_of) SELECT '{snapshot}'::jsonb->>'source','{snapshot}'::jsonb->>'version',('{snapshot}'::jsonb->>'asOf')::date;
            """);
        using var projection = typeof(BuildingReview3).Assembly.GetManifestResourceStream("Fire3D.Infrastructure.Persistence.Sql.Review3WorkerEvidence.sql")!;
        builder.Sql(new StreamReader(projection).ReadToEnd());
    }

    protected override void Down(MigrationBuilder builder) => throw new NotSupportedException("Use a reviewed forward migration.");
}
