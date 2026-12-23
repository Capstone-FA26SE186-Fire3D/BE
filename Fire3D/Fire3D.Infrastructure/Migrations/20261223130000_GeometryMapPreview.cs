using Fire3D.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Fire3D.Infrastructure.Migrations;

[DbContext(typeof(Fire3DDbContext))]
[Migration("20261223130000_GeometryMapPreview")]
public sealed class GeometryMapPreview : Migration
{
    protected override void Up(MigrationBuilder builder)
    {
        using var stream = typeof(GeometryMapPreview).Assembly.GetManifestResourceStream(
            "Fire3D.Infrastructure.Persistence.Sql.GeometryMapPreview.sql")!;
        using var reader = new StreamReader(stream);
        builder.Sql(reader.ReadToEnd());
    }

    protected override void Down(MigrationBuilder builder) =>
        throw new NotSupportedException("Use a reviewed forward migration.");
}
