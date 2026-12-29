using Fire3D.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Fire3D.Infrastructure.Migrations;

[DbContext(typeof(Fire3DDbContext))]
[Migration("20261229150000_AutomaticCategoryTemplates")]
public sealed class AutomaticCategoryTemplates : Migration
{
    protected override void Up(MigrationBuilder builder)
    {
        foreach (var part in new[] { "AutoSchema", "AutoLibrary", "AutoCounts", "AutoProtection", "AutoAdmin", "AutoGrants" })
        {
            using var stream = typeof(AutomaticCategoryTemplates).Assembly.GetManifestResourceStream(
                $"Fire3D.Infrastructure.Persistence.Sql.Categories.{part}.sql")!;
            using var reader = new StreamReader(stream);
            builder.Sql(reader.ReadToEnd());
        }
    }

    protected override void Down(MigrationBuilder builder) =>
        throw new NotSupportedException("Preserve template assignments. Use a reviewed forward migration.");
}
