using Fire3D.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
namespace Fire3D.Infrastructure.Migrations;
[DbContext(typeof(Fire3DDbContext))]
[Migration("20261230100000_AddAiTokenPolicyCreation")]
public sealed class AddAiTokenPolicyCreation : Migration
{
    protected override void Up(MigrationBuilder builder)
    {
        using var stream=typeof(AddAiTokenPolicyCreation).Assembly.GetManifestResourceStream("Fire3D.Infrastructure.Persistence.Sql.AiTokenPolicyCreation.sql")!;
        builder.Sql(new StreamReader(stream).ReadToEnd());
    }
    protected override void Down(MigrationBuilder builder)=>throw new NotSupportedException("Use a reviewed forward migration.");
}
