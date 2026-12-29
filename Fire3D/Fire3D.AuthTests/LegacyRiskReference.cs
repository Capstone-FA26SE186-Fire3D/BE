namespace Fire3D.AuthTests;

// Independent oracle for the two imported Review 3 rules. Never used by the API.
internal static class LegacyRiskReference
{
    private const string Group1 = "Group1", Group2 = "Group2", BelowThreshold = "BelowThreshold";
    public static string? Compute(string? buildingType, int totalFloors, decimal? floorAreaSquareMeters) => buildingType switch
    {
        "Apartment" => totalFloors >= 7 || floorAreaSquareMeters >= 3000m ? Group1
            : floorAreaSquareMeters is null ? null : totalFloors >= 5 || floorAreaSquareMeters >= 1000m ? Group2 : BelowThreshold,
        "School" => totalFloors >= 5 || floorAreaSquareMeters >= 3000m ? Group1
            : floorAreaSquareMeters is null ? null : totalFloors >= 3 || floorAreaSquareMeters >= 1500m ? Group2 : BelowThreshold,
        _ => null
    };
}
