using System.Globalization;
using System.Text.Json;

// ---------------------------------------------------------------------
//  User-tunable filter values, persisted to state/settings.json so they
//  survive restarts and are shared by the CLI and the bot. The bot's
//  /set command writes this file; both modes read it at startup.
// ---------------------------------------------------------------------
static class Settings
{
    /// Overlays any saved values onto `spec` (missing keys keep code defaults).
    public static void Apply(SearchSpec spec, string path)
    {
        try
        {
            if (!File.Exists(path)) return;
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            var r = doc.RootElement;
            if (r.TryGetProperty("maxPrice", out var mp) && mp.ValueKind == JsonValueKind.Number) spec.MaxPriceEur = mp.GetDouble();
            if (r.TryGetProperty("minPrice", out var np) && np.ValueKind == JsonValueKind.Number) spec.MinPriceEur = np.GetDouble();
            if (r.TryGetProperty("minRooms", out var mr) && mr.ValueKind == JsonValueKind.Number) spec.MinRooms   = mr.GetInt32();
        }
        catch { /* bad file → keep code defaults */ }
    }

    public static void Save(SearchSpec spec, string path)
    {
        var o = new Dictionary<string, object?>
        {
            ["maxPrice"] = spec.MaxPriceEur,
            ["minPrice"] = spec.MinPriceEur,
            ["minRooms"] = spec.MinRooms,
        };
        try { File.WriteAllText(path, JsonSerializer.Serialize(o, new JsonSerializerOptions { WriteIndented = true })); }
        catch { }
    }

    public static bool TryParseNumber(string s, out double v) =>
        double.TryParse(s, NumberStyles.Any, CultureInfo.InvariantCulture, out v);
}
