using Fire3D.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Fire3D.Infrastructure.Migrations;

[DbContext(typeof(Fire3DDbContext))]
[Migration("20261227110000_GeometryMapBackfill")]
public sealed class GeometryMapBackfill : Migration
{
    protected override void Up(MigrationBuilder builder)
    {
        using var stream = typeof(GeometryMapBackfill).Assembly.GetManifestResourceStream(
            "Fire3D.Infrastructure.Persistence.Sql.GeometryMapBackfill.sql")!;
        using var reader = new StreamReader(stream);
        builder.Sql(reader.ReadToEnd());
    }

    protected override void Down(MigrationBuilder builder) =>
        throw new NotSupportedException("Use a reviewed forward migration.");
}
