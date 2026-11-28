using Fire3D.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
namespace Fire3D.Infrastructure.Migrations;
/// <summary>BE#247: PlatformAdmin reads one thẩm định item (detail, 3D preview) and filters the list by organization.</summary>
[DbContext(typeof(Fire3DDbContext))]
[Migration("20261128200000_AdminReviewDetail")]
public sealed class AdminReviewDetail : Migration
{
    protected override void Up(MigrationBuilder builder)
    {
        using var stream=typeof(AdminReviewDetail).Assembly.GetManifestResourceStream("Fire3D.Infrastructure.Persistence.Sql.AdminReviewDetail.sql")!;
        builder.Sql(new StreamReader(stream).ReadToEnd());
    }
    protected override void Down(MigrationBuilder builder)=>throw new NotSupportedException("Use a reviewed forward migration.");
}
