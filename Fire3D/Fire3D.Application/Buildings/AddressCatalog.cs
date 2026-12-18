using System.Text.Json;
namespace Fire3D.Application.Buildings;
/// <summary>Frozen official NSO administrative catalogue. Updates require a reviewed dataset and migration.</summary>
public static class AddressCatalog
{
    public static JsonElement Snapshot { get; } = Load();
    private static JsonElement Load()
    {
        using var stream = typeof(AddressCatalog).Assembly.GetManifestResourceStream("Fire3D.Application.Buildings.address-catalog.json")!;
        using var doc = JsonDocument.Parse(stream);
        return doc.RootElement.Clone();
    }
    public static bool ProvinceExists(string code) => Snapshot.GetProperty("provinces").EnumerateArray().Any(x => x.GetProperty("code").GetString() == code);
    public static bool WardBelongsTo(string ward, string? province) => Snapshot.GetProperty("wards").EnumerateArray().Any(x => x.GetProperty("code").GetString() == ward && x.GetProperty("provinceCode").GetString() == province);
}
