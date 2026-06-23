// ---------------------------------------------------------------------
//  Core scan logic, shared by the one-shot CLI and the interactive bot:
//  fetch all areas → dedup → filter by spec → score deals (median €/m²).
// ---------------------------------------------------------------------
sealed class HouseFinderEngine
{
    private readonly KampasClient _client;
    private readonly SearchSpec _spec;
    private readonly (int Id, string Name)[] _areas;
    private readonly int _maxPages;

    public HouseFinderEngine(KampasClient client, SearchSpec spec, (int Id, string Name)[] areas, int maxPages)
    {
        _client   = client;
        _spec     = spec;
        _areas    = areas;
        _maxPages = maxPages;
    }

    public SearchSpec Spec => _spec;

    /// Returns matching listings, deals-first then cheapest €/m². IsDeal /
    /// PctBelowMedian are filled in relative to the median of this result set.
    public async Task<List<Listing>> ScanAsync(bool verbose = true)
    {
        var all = new Dictionary<string, Listing>(StringComparer.OrdinalIgnoreCase);
        foreach (var (id, name) in _areas)
        {
            List<Listing> rows;
            try
            {
                rows = await _client.SearchHousesAsync(id, name, _spec.MaxPriceEur, _spec.MinRooms, _maxPages);
            }
            catch (Exception ex)
            {
                if (verbose) Console.WriteLine($"  {name}: fetch failed ({ex.Message})");
                continue;
            }

            int added = 0;
            foreach (var l in rows)
                if (!string.IsNullOrWhiteSpace(l.Url) && all.TryAdd(l.Url, l)) added++;
            if (verbose) Console.WriteLine($"  {name}: {rows.Count} listings, {added} new");
        }

        var matched = all.Values.Where(_spec.Matches).ToList();

        var ppm    = matched.Where(l => l.PricePerM2 is > 0).Select(l => l.PricePerM2!.Value).ToList();
        var median = Median(ppm);
        foreach (var l in matched)
        {
            if (median > 0 && l.PricePerM2 is > 0)
                l.PctBelowMedian = (1 - l.PricePerM2.Value / median) * 100;
            l.IsDeal = l.PctBelowMedian is { } pct && pct >= _spec.DealDiscountPct;
        }

        return matched
            .OrderByDescending(l => l.IsDeal)
            .ThenBy(l => l.PricePerM2 ?? double.MaxValue)
            .ToList();
    }

    public static double Median(List<double> xs)
    {
        if (xs.Count == 0) return 0;
        var a = xs.OrderBy(x => x).ToArray();
        int m = a.Length / 2;
        return a.Length % 2 == 1 ? a[m] : (a[m - 1] + a[m]) / 2.0;
    }
}
