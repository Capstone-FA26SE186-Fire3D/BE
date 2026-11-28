using Fire3D.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
namespace Fire3D.Infrastructure.Migrations;
/// <summary>Fire infrastructure items lose IFC-class labels ("IfcBuildingElementProxy") in new versions, scenario snapshots and open drafts.</summary>
[DbContext(typeof(Fire3DDbContext))]
[Migration("20261129090000_InfrastructureIfcLabels")]
public sealed class InfrastructureIfcLabels : Migration
{
    protected override void Up(MigrationBuilder builder)
    {
        using var stream=typeof(InfrastructureIfcLabels).Assembly.GetManifestResourceStream("Fire3D.Infrastructure.Persistence.Sql.InfrastructureIfcLabels.sql")!;
        builder.Sql(new StreamReader(stream).ReadToEnd());
    }
    protected override void Down(MigrationBuilder builder)=>throw new NotSupportedException("Use a reviewed forward migration.");
}
