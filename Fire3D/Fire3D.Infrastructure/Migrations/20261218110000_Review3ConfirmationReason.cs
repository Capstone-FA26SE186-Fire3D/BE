using Fire3D.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Fire3D.Infrastructure.Migrations;

[DbContext(typeof(Fire3DDbContext))]
[Migration("20261218110000_Review3ConfirmationReason")]
public sealed class Review3ConfirmationReason : Migration
{
    protected override void Up(MigrationBuilder builder)
    {
        using var stream = typeof(Review3ConfirmationReason).Assembly.GetManifestResourceStream("Fire3D.Infrastructure.Persistence.Sql.Review3ConfirmationReason.sql")!;
        builder.Sql(new StreamReader(stream).ReadToEnd());
    }

    protected override void Down(MigrationBuilder builder) => throw new NotSupportedException("Use a reviewed forward migration.");
}
