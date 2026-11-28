using Fire3D.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
namespace Fire3D.Infrastructure.Migrations;
/// <summary>Audit fix: PayOS paid_at is when the signed webhook was received, not when the worker processed it.</summary>
[DbContext(typeof(Fire3DDbContext))]
[Migration("20261128210100_PayosPaidAtReceived")]
public sealed class PayosPaidAtReceived : Migration
{
    protected override void Up(MigrationBuilder builder)
    {
        using var stream=typeof(PayosPaidAtReceived).Assembly.GetManifestResourceStream("Fire3D.Infrastructure.Billing.PayosPaidAtReceived.sql")!;
        builder.Sql(new StreamReader(stream).ReadToEnd());
    }
    protected override void Down(MigrationBuilder builder)=>throw new NotSupportedException("Use a reviewed forward migration.");
}
