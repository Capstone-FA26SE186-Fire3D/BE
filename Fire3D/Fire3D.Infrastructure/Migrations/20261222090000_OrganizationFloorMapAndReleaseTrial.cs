using Fire3D.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
namespace Fire3D.Infrastructure.Migrations;
/// <summary>BE#259: organization 2D floor map read gate and 3D trial on the QA-passed ReleasePackage (additive pin column).</summary>
[DbContext(typeof(Fire3DDbContext))]
[Migration("20261222090000_OrganizationFloorMapAndReleaseTrial")]
public sealed class OrganizationFloorMapAndReleaseTrial : Migration
{
    protected override void Up(MigrationBuilder builder)
    {
        using var stream=typeof(OrganizationFloorMapAndReleaseTrial).Assembly.GetManifestResourceStream("Fire3D.Infrastructure.Persistence.Sql.OrganizationFloorMapAndReleaseTrial.sql")!;
        builder.Sql(new StreamReader(stream).ReadToEnd());
    }
    protected override void Down(MigrationBuilder builder)=>throw new NotSupportedException("Use a reviewed forward migration.");
}
