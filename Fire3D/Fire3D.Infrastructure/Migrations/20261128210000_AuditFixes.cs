using Fire3D.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
namespace Fire3D.Infrastructure.Migrations;
/// <summary>Audit fixes: finished worker attempts are not live, concurrent learner retries replay, the IFC candidate lease grows with the file.</summary>
[DbContext(typeof(Fire3DDbContext))]
[Migration("20261128210000_AuditFixes")]
public sealed class AuditFixes : Migration
{
    protected override void Up(MigrationBuilder builder)
    {
        using var stream=typeof(AuditFixes).Assembly.GetManifestResourceStream("Fire3D.Infrastructure.Persistence.Sql.AuditFixes.sql")!;
        builder.Sql(new StreamReader(stream).ReadToEnd());
    }
    protected override void Down(MigrationBuilder builder)=>throw new NotSupportedException("Use a reviewed forward migration.");
}
