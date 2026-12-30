namespace Fire3D.Application.Ai;

/// <summary>Applies only to new operation and commercial policies. Existing entitlements keep their unit.</summary>
public static class AiPolicyCreation
{
    public const string UnsupportedUnit = "AI_QUOTA_UNIT_UNSUPPORTED";
    public const string UnitMessage = "New AI policies require quotaUnit 'tokens'.";
    public static bool SupportsUnit(string? unit) => unit == "tokens";
}
