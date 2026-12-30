using System.Net;
using System.Net.Http.Json;
using Fire3D.Application.Ai;
using Fire3D.Application.Billing;
using Fire3D.Infrastructure.Billing;
using Xunit;
using static Fire3D.AuthTests.BillingDatabase;

namespace Fire3D.AuthTests;

public sealed class AiSubsidyRevenueTests
{
    private static async Task<HttpResponseMessage> Verify(HttpClient user, Guid item, string key,
        long revision, long service, long refund = 0, string classification = "Real")
    {
        using var message = new HttpRequestMessage(HttpMethod.Post, $"/api/admin/ai/revenue/{item}")
        {
            Content = JsonContent.Create(new VerifyAiRevenueRequest(revision, classification, service, refund, "settlement-" + key))
        };
        message.Headers.Add("Idempotency-Key", key);
        return await user.SendAsync(message);
    }

    [BillingPostgresFact]
    public async Task Revenue_respects_Vietnam_boundaries_leap_days_and_whole_dong()
    {
        await using var db = await BillingDatabase.Create(migrationHistory: true);
        // Half of leap February, all of March and half of April. The last month gets the odd dong.
        Assert.Equal("100,200,101", await db.Scalar("""
            SELECT string_agg(net_vnd::text,',' ORDER BY month_start)
            FROM ai_service_months('2028-02-15 12:00:00+07','2028-04-16 00:00:00+07',401)
            """));
        Assert.Equal(1L, await db.Scalar("""
            SELECT count(*) FROM ai_service_months('2028-01-31 17:00:00Z','2028-02-29 17:00:00Z',9)
            WHERE month_start='2028-02-01' AND net_vnd=9
            """));
        Assert.Equal(60_000_019L, await db.Scalar("""
            SELECT sum(net_vnd)::bigint FROM ai_service_months('2028-01-31 16:59:59.999999Z','2029-02-28 17:00:00Z',60000019)
            """));
        Assert.Equal(false, await db.Scalar("""
            SELECT has_table_privilege('fire3d_api','ai_revenue_months','SELECT,INSERT,DELETE')
                OR has_table_privilege('fire3d_api','ai_revenue_revisions','SELECT,INSERT,UPDATE,DELETE')
                OR has_function_privilege('fire3d_api','ai_subsidy_limit(uuid,date)','EXECUTE')
                OR has_function_privilege('fire3d_api','ai_paid_service(uuid)','EXECUTE')
                OR has_function_privilege('anon','ai_revenue_gate(uuid,uuid,uuid,jsonb,text)','EXECUTE')
            """));
        Assert.Equal("FORBIDDEN", await db.Scalar($$"""
            SET LOCAL ROLE fire3d_api;
            SELECT ai_revenue_gate('{{Owner}}','{{Owner}}',gen_random_uuid(),
              '{"expectedRevision":0,"classification":"Real","serviceVnd":1,"refundedVnd":0,"evidenceReference":"ref"}',
              'denied')->>'code'
            """));
    }

    [BillingPostgresFact]
    public async Task Revenue_uses_verified_line_after_discount_and_refunds_excluding_tax_topups_and_test_payments()
    {
        await using var db = await BillingDatabase.Create(migrationHistory: true);
        await db.CreatePayosTestLogins();
        // Isolate scenario readiness as in the basic billing fixture. Keep all real ledger and AI gates.
        await db.Sql("""
            CREATE OR REPLACE FUNCTION public.building_has_approved_scenario(p_building uuid)
            RETURNS boolean LANGUAGE sql STABLE AS $$ SELECT true $$;
            """);
        using var factory = new BillingApiTests.Factory(db, new FakePayos());
        using var admin = factory.As(Admin);
        using var owner = factory.As(Owner);
        await using var context = db.Context();
        var service = new BillingService(context);
        var start = new DateTimeOffset(DateTime.UtcNow.Year + 1, 2, 1, 0, 0, 0, TimeSpan.FromHours(7));
        var expiry = DateTimeOffset.UtcNow.AddHours(1);
        Task<object?> Limit(int month, Guid org) =>
            db.Scalar($"SELECT ai_subsidy_limit('{org}','{start.AddMonths(month):yyyy-MM-dd}')");

        async Task<QuotationResponse> Accept(QuotationResponse draft, IssueQuotationRequest terms)
        {
            var issued = await service.IssueQuotation(Admin, Admin, draft.Id, terms,
                BillingETag.Format(draft.Id, draft.Revision), default);
            return await service.AcceptQuotation(Owner, Owner, issued.Id, BillingETag.Format(issued.Id, issued.Revision), default);
        }
        async Task Pay(Guid quoteId, string key)
        {
            await PayosProvisioningTests.Paid(factory, quoteId, key);
            await PayosWebhookTests.Recover(factory, db);
        }

        var package = await service.SavePackage(Admin, Admin, null,
            new("BASE", "Building", 11_000_000, 6, true, null, 20, 0), null, default);
        await service.SaveDiscount(Admin, Admin, null, new("SAVE", "Fixed", 6_000_000, 1,
            DateTimeOffset.UtcNow.AddDays(-1), ServicePackageId: package.Id), null, default);
        var draft = await service.CreateQuotation(Owner, Owner, new([new(Building, package.Id, "New")]), "base", default);
        var item = draft.Items[0].Id;
        var paid = await Accept(draft, new(6_000_000, "Service", expiry, [new(item, start)]));
        Assert.Equal(66_000_000m, paid.TotalAmount);
        Assert.Equal(HttpStatusCode.Forbidden, (await Verify(owner, item, "denied", 0, 60_000_000)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await Verify(admin, item, "unpaid", 0, 60_000_000)).StatusCode);
        await Pay(paid.Id, "base-payment");
        Assert.Equal(0L, await Limit(0, Org));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await Verify(admin, item, "tax", 0, 60_000_001)).StatusCode);
        var replies = await Task.WhenAll(Verify(admin, item, "confirm", 0, 60_000_000),
            Verify(admin, item, "confirm", 0, 60_000_000));
        foreach (var response in replies)
            Assert.Equal(1L, (await PayosCheckoutTests.Json(response)).GetProperty("revision").GetInt64());
        Assert.Equal(HttpStatusCode.Conflict, (await Verify(admin, item, "confirm", 0, 59_000_000)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await Verify(admin, item, "stale", 0, 60_000_000)).StatusCode);
        Assert.Equal(1L, await db.Scalar("SELECT count(*) FROM ai_revenue_revisions"));
        for (var i = 0; i < 6; i++) Assert.Equal(500_000L, await Limit(i, Org));
        Assert.Equal(0L, await Limit(6, Org));
        Assert.Equal(0L, await Limit(0, OtherOrg));
        await PayosCheckoutTests.Json(await Verify(admin, item, "refund", 1, 60_000_000, 6_000_000));
        Assert.Equal(450_000L, await Limit(0, Org));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await Verify(admin, item, "excess", 2, 100, 101)).StatusCode);

        var policy = await service.CreateQuotaPolicy(Admin, Admin, new("tokens", DateTimeOffset.UtcNow.AddDays(-1)), default);
        var entitlement = (Guid)(await db.Scalar("SELECT id FROM service_entitlements"))!;
        var bigger = await service.SavePackage(Admin, Admin, null, new("UP", "Upgrade", 3000, 6, true, null, 40, 0), null, default);
        var upgrade = await service.CreateQuotation(Owner, Owner, new([new(Building, bigger.Id, "Upgrade", entitlement)]), "up", default);
        var upgradeItem = upgrade.Items[0].Id;
        await Accept(upgrade, new(0, "Upgrade", expiry, [new(upgradeItem, start.AddMonths(3), 40, 100, policy.Id, 600_000)]));
        await Pay(upgrade.Id, "upgrade");
        await PayosCheckoutTests.Json(await Verify(admin, upgradeItem, "service-share", 0, 300_000));
        Assert.Equal(450_000L, await Limit(2, Org));
        Assert.Equal(455_000L, await Limit(3, Org));
        Assert.Equal(0L, await Limit(6, Org));
        // Two remainders of 10 VND contribute one more dong only when flooring after the organization sum.
        await PayosCheckoutTests.Json(await Verify(admin, item, "refund-adjustment", 2, 60_000_000, 5_999_940));
        await PayosCheckoutTests.Json(await Verify(admin, upgradeItem, "service-adjustment", 1, 300_030));
        Assert.Equal(455_001L, await Limit(3, Org));
        await PayosCheckoutTests.Json(await Verify(admin, item, "confirm", 0, 60_000_000));
        Assert.Equal(455_001L, await Limit(3, Org));

        var renewalId = await PayosCheckoutTests.Accepted(db, "Renewal");
        await Pay(renewalId, "renew");
        var renewalItem = (Guid)(await db.Scalar($"SELECT id FROM quotation_building_items WHERE quotation_id='{renewalId}'"))!;
        await PayosCheckoutTests.Json(await Verify(admin, renewalItem, "renewal", 0, 12_000));
        Assert.Equal(100L, await Limit(6, Org));
        await PayosCheckoutTests.Json(await Verify(admin, renewalItem, "exclude-test", 1, 0, 0, "Test"));
        Assert.Equal(0L, await Limit(6, Org));
        Assert.Equal(HttpStatusCode.Conflict, (await Verify(admin, renewalItem, "restore", 2, 12_000)).StatusCode);

        var topUp = await service.CreateQuotation(Owner, Owner, new(null, "AIQuotaTopUp", new(100)), "top", default);
        var issuedTopUp = await Accept(topUp, new(0, "Top-up", expiry, null, new(policy.Id, 100, 12000, start, start.AddDays(30))));
        await Pay(topUp.Id, "topup");
        Assert.Equal(HttpStatusCode.Conflict, (await Verify(admin, issuedTopUp.TopUp!.Id, "topup", 0, 12_000)).StatusCode);
        Assert.Equal(450_000L, await Limit(0, Org));
    }
}
