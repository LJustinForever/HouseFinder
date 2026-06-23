using System.Globalization;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

// =====================================================================
//  HouseFinder — personal deal finder for houses in Kaunas + Kauno r.
//
//  Source: kampas.lt's JSON API (see KampasClient.cs). The big portals
//  (Aruodas/Skelbiu/Domoplius) are behind DataDome/Cloudflare anti-bot
//  that blocks scrapers and even headless browsers; kampas.lt exposes a
//  clean, unprotected API, so no browser/scraping is needed.
//
//  Your spec: houses (not apartments), <= 250 000 €, >= 3 rooms,
//  in Kaunas city and Kauno rajonas. Edit `spec`/`areas` below.
//
//  MODES (optional args):
//    (none)      alert only listings NEW since last run     [systemd timer]
//    deals       restrict to 🔥 below-median deals
//    all         dump every current match now, as a digest  [on-demand]
//    all deals   dump every current deal now
//    bot         run the interactive Telegram bot (long-running service):
//                answers /deals /all /new /status /help AND auto-pushes new
//                listings every HOUSEFINDER_SCAN_HOURS (default 5).
// =====================================================================

// ----------------------- 1. YOUR SEARCH SPEC -----------------------
var spec = new SearchSpec
{
    MaxPriceEur     = 250_000,
    MinRooms        = 3,
    ExcludeKeywords = Array.Empty<string>(),
    DealDiscountPct = 12
};

// kampas.lt municipality ids: 15 = Kaunas city, 16 = Kauno rajonas.
var areas = new (int Id, string Name)[] { (15, "Kaunas"), (16, "Kauno r.") };

// ----------------------------- MODES -------------------------------
var flags      = new HashSet<string>(args.Select(a => a.Trim('-').ToLowerInvariant()));
bool modeBot   = flags.Contains("bot");
bool modeAll   = flags.Contains("all");
bool dealsOnly = flags.Contains("deals");

// --------------------------- 2. KNOBS ------------------------------
const int    MaxPagesPerArea = 15;
const int    PoliteDelayMs   = 1200;
const string UserAgent       = "Mozilla/5.0 (X11; Linux x86_64; rv:128.0) Gecko/20100101 Firefox/128.0";
var scanHours = double.TryParse(Environment.GetEnvironmentVariable("HOUSEFINDER_SCAN_HOURS"),
                                NumberStyles.Any, CultureInfo.InvariantCulture, out var h) && h > 0 ? h : 5.0;

var outDir   = Path.Combine(AppContext.BaseDirectory, "output");
var stateDir = Path.Combine(AppContext.BaseDirectory, "state");
Directory.CreateDirectory(outDir);
Directory.CreateDirectory(stateDir);

// Overlay any saved /set values (price, rooms) onto the defaults above.
Settings.Apply(spec, Path.Combine(stateDir, "settings.json"));

var handler = new HttpClientHandler { AutomaticDecompression = DecompressionMethods.All };
using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(35) };
http.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgent);
http.DefaultRequestHeaders.Accept.ParseAdd("application/json");
http.DefaultRequestHeaders.AcceptLanguage.ParseAdd("lt,en;q=0.8");

var engine = new HouseFinderEngine(new KampasClient(http, PoliteDelayMs), spec, areas, MaxPagesPerArea);

// ======================= INTERACTIVE BOT MODE ======================
if (modeBot)
{
    var token  = Environment.GetEnvironmentVariable("TELEGRAM_BOT_TOKEN");
    var chatId = Environment.GetEnvironmentVariable("TELEGRAM_CHAT_ID");
    if (string.IsNullOrWhiteSpace(token) || string.IsNullOrWhiteSpace(chatId))
    {
        Console.WriteLine("bot mode needs TELEGRAM_BOT_TOKEN and TELEGRAM_CHAT_ID (see SETUP.md).");
        Environment.Exit(1);
    }

    var store    = NotifiedStore.Load(Path.Combine(stateDir, "notified.json"));
    var notifier = new TelegramNotifier(http, token!, chatId!);
    var bot      = new TelegramBot(http, token!, chatId!, engine, notifier, store, stateDir,
                                   TimeSpan.FromHours(scanHours), dealsOnly);

    using var cts = new CancellationTokenSource();
    using var _si = PosixSignalRegistration.Create(PosixSignal.SIGINT,  c => { c.Cancel = true; cts.Cancel(); });
    using var _st = PosixSignalRegistration.Create(PosixSignal.SIGTERM, c => { c.Cancel = true; cts.Cancel(); });
    await bot.RunAsync(cts.Token);
    return;
}

// ====================== ONE-SHOT (CLI) MODE ========================
Console.WriteLine($"HouseFinder — mode: {(modeAll ? "ALL (full dump)" : "notify-new")}{(dealsOnly ? " · deals-only" : "")}");

var ordered = await engine.ScanAsync();
if (ordered.Count == 0)
{
    Console.WriteLine("\nNo listings matched your spec.");
    return;
}

var ppm    = ordered.Where(l => l.PricePerM2 is > 0).Select(l => l.PricePerM2!.Value).ToList();
var median = HouseFinderEngine.Median(ppm);
Console.WriteLine($"\nMedian €/m² across {ppm.Count} matches: {median:0} €/m²");
Console.WriteLine($"Matches: {ordered.Count}   Deals (>= {spec.DealDiscountPct}% below median): {ordered.Count(l => l.IsDeal)}\n");

foreach (var l in ordered.Take(40))
{
    var tag    = l.IsDeal ? "🔥 DEAL " : "        ";
    var ppmStr = l.PricePerM2 is { } p ? $"{p,6:0}" : "     ?";
    var rmStr  = l.Rooms is { } r ? $"{r,2:0}" : " ?";
    Console.WriteLine($"{tag}{l.PriceEur,9:0} EUR  {rmStr} rm  {l.AreaM2,6:0} m2  {ppmStr} EUR/m2  {Trim(l.Address, 30),-30}  {l.Url}");
}

var stamp    = DateTime.Now.ToString("yyyyMMdd_HHmm");
var csvPath  = Path.Combine(outDir, $"listings_{stamp}.csv");
var jsonPath = Path.Combine(outDir, $"listings_{stamp}.json");
await File.WriteAllTextAsync(csvPath, ToCsv(ordered), Encoding.UTF8);
await File.WriteAllTextAsync(jsonPath, JsonSerializer.Serialize(ordered, new JsonSerializerOptions { WriteIndented = true }));
Console.WriteLine($"\nSaved {ordered.Count} matches:\n  {csvPath}\n  {jsonPath}");

// --------------------------- deliver -------------------------------
INotifier notifier2 = BuildNotifier(http);
var selected = dealsOnly ? ordered.Where(l => l.IsDeal).ToList() : ordered;

if (modeAll)
{
    // On-demand dump as a digest. Does NOT touch notified-state.
    var header = $"{selected.Count} {(dealsOnly ? "deal" : "match")}(es) · houses · Kaunas + Kauno r. · ≤{spec.MaxPriceEur:0} € · ≥{spec.MinRooms} rooms";
    Console.WriteLine($"\n[all] sending digest of {selected.Count} listing(s) via {notifier2.GetType().Name} …");
    var ok = await notifier2.SendDigestAsync(selected, header);
    Console.WriteLine(ok ? "Digest sent." : "Digest send had failures (see above).");
    return;
}

// Default (scheduled): alert only listings new since the last run.
var statePath = Path.Combine(stateDir, "notified.json");
var store2    = NotifiedStore.Load(statePath);

if (!store2.ExistedAtStartup)
{
    store2.AddRange(ordered.Select(d => d.Url));
    store2.Save();
    Console.WriteLine($"\nFirst run: seeded {ordered.Count} current match(es) into {statePath} (no messages sent).");
}
else
{
    var fresh  = ordered.Where(d => !store2.Contains(d.Url)).ToList();
    var toSend = dealsOnly ? fresh.Where(l => l.IsDeal).ToList() : fresh;

    if (fresh.Count == 0)
    {
        Console.WriteLine("\nNo new listings since last run.");
    }
    else
    {
        Console.WriteLine($"\n{fresh.Count} new; sending {toSend.Count} {(dealsOnly ? "deal" : "match")}(es) via {notifier2.GetType().Name} …");
        var sent = await notifier2.SendBatchAsync(toSend);
        store2.AddRange(sent);
        store2.AddRange(fresh.Where(f => toSend.All(t => t.Url != f.Url)).Select(f => f.Url));
        store2.Save();
        Console.WriteLine($"Delivered {sent.Count}/{toSend.Count}.");
    }
}

// ============================ helpers ==============================

static INotifier BuildNotifier(HttpClient http)
{
    var token  = Environment.GetEnvironmentVariable("TELEGRAM_BOT_TOKEN");
    var chatId = Environment.GetEnvironmentVariable("TELEGRAM_CHAT_ID");
    if (!string.IsNullOrWhiteSpace(token) && !string.IsNullOrWhiteSpace(chatId))
        return new TelegramNotifier(http, token, chatId);

    Console.WriteLine("[notify] TELEGRAM_BOT_TOKEN / TELEGRAM_CHAT_ID not set — using console notifier.");
    return new ConsoleNotifier();
}

static string Trim(string s, int n) => s.Length <= n ? s : s[..(n - 1)] + "…";

static string ToCsv(IEnumerable<Listing> rows)
{
    var sb = new StringBuilder();
    sb.AppendLine("source,price_eur,rooms,area_m2,plot_ares,price_per_m2,is_deal,address,url");
    foreach (var l in rows)
        sb.AppendLine(string.Join(',',
            Cell(l.Source),
            l.PriceEur.ToString("0", CultureInfo.InvariantCulture),
            l.Rooms?.ToString(CultureInfo.InvariantCulture) ?? "",
            l.AreaM2.ToString("0.0", CultureInfo.InvariantCulture),
            l.PlotAres?.ToString("0.0", CultureInfo.InvariantCulture) ?? "",
            l.PricePerM2?.ToString("0", CultureInfo.InvariantCulture) ?? "",
            l.IsDeal ? "1" : "0",
            Cell(l.Address),
            Cell(l.Url)));
    return sb.ToString();

    static string Cell(string s) => "\"" + s.Replace("\"", "\"\"") + "\"";
}

// ============================= types ===============================

class SearchSpec
{
    public double? MinPriceEur { get; set; }
    public double? MaxPriceEur { get; set; }
    public int?    MinRooms { get; set; }
    public double? MinAreaM2 { get; set; }
    public double? MaxAreaM2 { get; set; }
    public double? MinPlotAres { get; set; }
    public double? MaxPricePerM2 { get; set; }
    public string[] ExcludeKeywords { get; set; } = Array.Empty<string>();
    public double DealDiscountPct { get; set; } = 10;

    public bool Matches(Listing l)
    {
        if (MinPriceEur   is { } a && l.PriceEur < a) return false;
        if (MaxPriceEur   is { } b && l.PriceEur > b) return false;
        if (MinRooms      is { } r && l.Rooms is { } rooms && rooms < r) return false;
        if (MinAreaM2     is { } c && l.AreaM2 < c) return false;
        if (MaxAreaM2     is { } d && l.AreaM2 > d) return false;
        if (MinPlotAres   is { } e && (l.PlotAres ?? 0) < e) return false;
        if (MaxPricePerM2 is { } f && (l.PricePerM2 ?? double.MaxValue) > f) return false;

        var hay = (l.Address + " " + l.Url).ToLowerInvariant();
        if (ExcludeKeywords.Any(k => hay.Contains(k.ToLowerInvariant()))) return false;

        return true;
    }
}

class Listing
{
    public string Source { get; set; } = "";
    public string Url { get; set; } = "";
    public string Address { get; set; } = "";
    public double PriceEur { get; set; }
    public double AreaM2 { get; set; }
    public int? Rooms { get; set; }
    public double? PlotAres { get; set; }
    public double? PricePerM2 { get; set; }
    public double? PctBelowMedian { get; set; }
    public bool IsDeal { get; set; }
}
