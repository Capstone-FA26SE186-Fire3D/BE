using Fire3D.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Fire3D.Infrastructure.Migrations;

[DbContext(typeof(Fire3DDbContext))]
[Migration("20261228130000_ReviewedBuildingCategories")]
public sealed class ReviewedBuildingCategories : Migration
{
    protected override void Up(MigrationBuilder builder)
    {
        foreach (var part in new[] { "Schema", "Rules", "Admin", "Expert", "Templates", "Confirm", "Grants" })
        {
            using var stream = typeof(ReviewedBuildingCategories).Assembly.GetManifestResourceStream(
                $"Fire3D.Infrastructure.Persistence.Sql.Categories.{part}.sql")!;
            using var reader = new StreamReader(stream);
            builder.Sql(reader.ReadToEnd());
        }
    }

    protected override void Down(MigrationBuilder builder) =>
        throw new NotSupportedException("Use a reviewed forward migration.");
}
