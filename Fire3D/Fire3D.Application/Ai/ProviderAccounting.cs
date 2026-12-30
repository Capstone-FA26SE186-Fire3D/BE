using System.Text.Json.Nodes;

namespace Fire3D.Application.Ai;

/// <summary>Only used for opt-in calls with a pinned cost contract. Cached tokens are a subset of input.</summary>
public sealed record ProviderCall(string Id, string Model, int Input, int Cached, int Output, bool Retry, decimal ExternalVnd);
public sealed record ProviderAccounting(IReadOnlyCollection<ProviderCall> Calls, long InputTokens, long OutputTokens, long BillableTokens)
{
    public static ProviderAccounting? Parse(JsonNode? report)
    {
        if (report is not JsonArray { Count: > 0 and <= 128 } list) return null;
        var calls = new Dictionary<string,ProviderCall>(StringComparer.Ordinal);
        foreach (var row in list)
        {
            if (row is not JsonObject c ||
                Text(c["call_id"]) is not { } id || Text(c["model"]) is not { } model ||
                Number(c["input_tokens"]) is not int input ||
                Number(c["cached_input_tokens"]) is not int cached || cached > input ||
                Number(c["output_tokens"]) is not int output ||
                c["system_retry"] is not JsonValue flag || !flag.TryGetValue<bool>(out var retry) ||
                c["external_vnd"] is not JsonValue cost || cost.GetValueKind() != System.Text.Json.JsonValueKind.Number ||
                !decimal.TryParse(cost.ToJsonString(),System.Globalization.NumberStyles.AllowDecimalPoint,
                    System.Globalization.CultureInfo.InvariantCulture,out var external) || external is < 0 or > 1_000_000_000 ||
                decimal.Round(external,6) != external) return null;
            var item = new ProviderCall(id,model,input,cached,output,retry,external);
            if (!calls.TryAdd(id,item) && calls[id]!=item) return null;
        }
        return new(calls.Values, calls.Values.Sum(c=>(long)c.Input), calls.Values.Sum(c=>(long)c.Output),
            calls.Values.Where(c=>!c.Retry).Sum(c=>(long)c.Input+c.Output));
    }

    private static string? Text(JsonNode? node) =>
        node is JsonValue v && v.TryGetValue<string>(out var s) && s.Length is > 0 and <= 120 &&
        !s.Any(char.IsControl) && !string.IsNullOrWhiteSpace(s) ? s : null;
    private static int? Number(JsonNode? node) =>
        node is JsonValue v && v.TryGetValue<int>(out var n) && n is >= 0 and <= 100_000_000 ? n : null;
}
