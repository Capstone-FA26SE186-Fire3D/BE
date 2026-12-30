using Fire3D.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Fire3D.Infrastructure.Migrations;

[DbContext(typeof(Fire3DDbContext))]
[Migration("20261230110000_AiChargeAccounting")]
public sealed class AiChargeAccounting : Migration
{
    protected override void Up(MigrationBuilder builder)
    {
        using var stream = typeof(AiChargeAccounting).Assembly.GetManifestResourceStream(
            "Fire3D.Infrastructure.Persistence.Sql.AiChargeAccounting.sql")!;
        builder.Sql(new StreamReader(stream).ReadToEnd());
    }

    protected override void Down(MigrationBuilder builder) =>
        throw new NotSupportedException("Use a reviewed forward migration to preserve accounting history.");
}
