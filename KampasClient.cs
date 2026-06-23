using System.Text.Json;

// ---------------------------------------------------------------------
//  Data source: kampas.lt's own JSON search API.
//
//  Why this and not Aruodas: Aruodas/Skelbiu/Domoplius sit behind
//  DataDome/Cloudflare anti-bot that blocks even a headless browser.
//  kampas.lt serves a clean, unprotected JSON API that the site itself
//  uses — structured fields (price, rooms, area), no scraping, no browser.
//
//  Endpoint (GET):
//    https://www.kampas.lt/api/classifieds/search-new?query=<URL-encoded JSON>
//  Query keys we use (reverse-engineered from the site bundle):
//    type        "house"  -> only houses (apartments are type "flat")
//    municipality <int>   -> 15 = Kaunas city, 16 = Kauno r. (one id per call)
//    priceTo      <int>   -> max price in EUR
//    roomsFrom    <int>   -> minimum number of rooms
//    page         <int>   -> 1-based; 18 results per page
//  Response: { count, hits:[ {objectprice,totalrooms,objectarea,
//              objectpriceperm,title,classifiedslug,taxonomyslug,...}, ... ] }
//  We keep only taxonomyslug == "sale" (the API also returns rentals).
// ---------------------------------------------------------------------
sealed class KampasClient
{
    private const string ApiBase  = "https://www.kampas.lt/api/classifieds/search-new?query=";
    private const string AdBase   = "https://www.kampas.lt/skelbimai/";
    private const int    PageSize = 18;

    private readonly HttpClient _http;
    private readonly int _delayMs;

    public KampasClient(HttpClient http, int politeDelayMs = 1200)
    {
        _http    = http;
        _delayMs = politeDelayMs;
    }

    /// Pages through all "for sale" houses for one municipality that match the
    /// price/rooms caps (applied server-side), and maps them to Listing.
    public async Task<List<Listing>> SearchHousesAsync(
        int municipalityId, string areaName, double? maxPrice, int? minRooms, int maxPages)
    {
        var results = new List<Listing>();
        int page = 1, totalPages = 1;

        do
        {
            var query = BuildQuery(municipalityId, maxPrice, minRooms, page);
            var url   = ApiBase + Uri.EscapeDataString(query);

            using var resp = await _http.GetAsync(url);
            resp.EnsureSuccessStatusCode();

            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
            var root = doc.RootElement;

            if (page == 1)
            {
                int count = root.TryGetProperty("count", out var c) && c.ValueKind == JsonValueKind.Number
                    ? c.GetInt32() : 0;
                totalPages = Math.Min(maxPages, (int)Math.Ceiling(count / (double)PageSize));
            }

            if (root.TryGetProperty("hits", out var hits) && hits.ValueKind == JsonValueKind.Array)
                foreach (var h in hits.EnumerateArray())
                {
                    var listing = MapHit(h, areaName);
                    if (listing is not null) results.Add(listing);
                }

            page++;
            if (page <= totalPages && _delayMs > 0)
                await Task.Delay(_delayMs);   // be polite even to an open API
        }
        while (page <= totalPages);

        return results;
    }

    private static string BuildQuery(int municipalityId, double? maxPrice, int? minRooms, int page)
    {
        var q = new Dictionary<string, object>
        {
            ["type"]         = "house",
            ["municipality"] = municipalityId,
            ["page"]         = page,
        };
        if (maxPrice is { } mp) q["priceTo"]   = (int)mp;
        if (minRooms is { } mr) q["roomsFrom"] = mr;
        return JsonSerializer.Serialize(q);
    }

    // Returns null for rentals and malformed rows.
    private static Listing? MapHit(JsonElement h, string areaName)
    {
        if (Str(h, "taxonomyslug") != "sale") return null;          // skip rentals
        var slug = Str(h, "classifiedslug");
        if (string.IsNullOrWhiteSpace(slug)) return null;

        var price = Num(h, "objectprice") ?? 0;
        var area  = Num(h, "objectarea") ?? Num(h, "totalarea") ?? 0;
        var ppm   = Num(h, "objectpriceperm")
                    ?? (price > 0 && area > 0 ? price / area : (double?)null);
        // groundarea is the land plot in m²; 1 aras (a) = 100 m².
        var plotM2 = Num(h, "groundarea");

        return new Listing
        {
            Source     = areaName,
            Url        = AdBase + slug,
            Address    = Str(h, "title") ?? "",
            PriceEur   = price,
            AreaM2     = area,
            Rooms      = Int(h, "totalrooms"),
            PlotAres   = plotM2 is > 0 ? Math.Round(plotM2.Value / 100.0, 1) : null,
            PricePerM2 = ppm is { } v ? Math.Round(v) : null,
        };
    }

    // ---- JsonElement readers (null-safe for missing / null fields) ----
    private static double? Num(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : null;

    private static int? Int(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt32() : null;

    private static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}
