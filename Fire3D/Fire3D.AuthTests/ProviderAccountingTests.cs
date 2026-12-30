using System.Text.Json.Nodes;
using Fire3D.Application.Ai;
using Xunit;

namespace Fire3D.AuthTests;

public class ProviderAccountingTests
{
    private static JsonObject Call(string id, bool retry=false) => new()
    {
        ["call_id"]=id, ["model"]="fixture", ["input_tokens"]=3000, ["cached_input_tokens"]=500,
        ["output_tokens"]=400, ["system_retry"]=retry, ["external_vnd"]=0
    };

    [Fact]
    public void Duplicate_reports_and_retries_do_not_inflate_customer_usage()
    {
        var calls = new JsonArray(Call("a"), Call("a"), Call("b",true));
        var result=ProviderAccounting.Parse(calls);
        Assert.NotNull(result);
        Assert.Equal(3400,result.BillableTokens);
        Assert.Equal(6000,result.InputTokens);
        Assert.Equal(800,result.OutputTokens);
        Assert.Equal(2,result.Calls.Count);
        Assert.Equal(6800,ProviderAccounting.Parse(new JsonArray(Call("a"),Call("b")))!.BillableTokens);
    }

    [Fact]
    public void Conflicting_or_invalid_reports_must_be_reconciled()
    {
        Assert.Null(ProviderAccounting.Parse(new JsonArray(Call("a"),Call("a",true))));
        var bad=Call("a"); bad["cached_input_tokens"]=3001;
        Assert.Null(ProviderAccounting.Parse(new JsonArray(bad)));
        Assert.Null(ProviderAccounting.Parse(null));
        Assert.Null(ProviderAccounting.Parse(new JsonArray()));
    }
}
