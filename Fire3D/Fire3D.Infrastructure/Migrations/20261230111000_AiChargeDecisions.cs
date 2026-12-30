using Fire3D.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Fire3D.Infrastructure.Migrations;

[DbContext(typeof(Fire3DDbContext))]
[Migration("20261230111000_AiChargeDecisions")]
public sealed class AiChargeDecisions : Migration
{
    protected override void Up(MigrationBuilder builder)
    {
        using var stream = typeof(AiChargeDecisions).Assembly.GetManifestResourceStream(
            "Fire3D.Infrastructure.Persistence.Sql.AiChargeDecisions.sql")!;
        builder.Sql(new StreamReader(stream).ReadToEnd());
    }

    protected override void Down(MigrationBuilder builder) =>
        throw new NotSupportedException("Use a reviewed forward migration to preserve accounting history.");
}
