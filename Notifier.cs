using System.Net;
using System.Text;
using System.Text.Json;

// ---------------------------------------------------------------------
//  Notification layer.
//  Channel is behind INotifier, so swapping Telegram for ntfy.sh / email /
//  a Discord webhook later is a single new class + one line in BuildNotifier.
// ---------------------------------------------------------------------

interface INotifier
{
    /// Sends one notification per listing (used for incremental "new" alerts).
    /// Returns the URLs that were actually delivered, so the caller only marks
    /// those as "notified" (a failed send is retried on the next run).
    Task<IReadOnlyList<string>> SendBatchAsync(IReadOnlyList<Listing> deals, CancellationToken ct = default);

    /// Sends the whole list as a compact digest (one or a few messages) — used
    /// by the on-demand "all" mode so a 50+ item dump isn't 50 separate pings.
    Task<bool> SendDigestAsync(IReadOnlyList<Listing> listings, string header, CancellationToken ct = default);
}

// Prints to stdout. Used when Telegram env vars are absent — good for testing.
sealed class ConsoleNotifier : INotifier
{
    public Task<IReadOnlyList<string>> SendBatchAsync(IReadOnlyList<Listing> deals, CancellationToken ct = default)
    {
        foreach (var d in deals)
            Console.WriteLine($"[notify] {Plain(d)}");
        return Task.FromResult<IReadOnlyList<string>>(deals.Select(d => d.Url).ToList());
    }

    public Task<bool> SendDigestAsync(IReadOnlyList<Listing> listings, string header, CancellationToken ct = default)
    {
        Console.WriteLine($"[digest] {header}");
        foreach (var d in listings)
            Console.WriteLine($"  {Plain(d)}");
        return Task.FromResult(true);
    }

    private static string Plain(Listing d)
    {
        var deal  = d.IsDeal ? "DEAL " : "";
        var rooms = d.Rooms is { } r ? $"{r} rm | " : "";
        var pct   = d.IsDeal && d.PctBelowMedian is { } p ? $" ({p:0}% below median)" : "";
        var ppm   = d.PricePerM2 is { } v ? $"{v:0} EUR/m2" : "? EUR/m2";
        var plot  = d.PlotAres is { } pl ? $" | {pl:0.#} a" : "";
        return $"{deal}{d.PriceEur:0} EUR | {rooms}{d.AreaM2:0} m2 | {ppm}{plot}{pct} | {d.Address} | {d.Url}";
    }
}

// Pushes each deal to a Telegram chat via the Bot API.
sealed class TelegramNotifier : INotifier
{
    private static readonly TimeSpan MinGap = TimeSpan.FromMilliseconds(1100); // ~1 msg/sec, under Telegram's limit

    private readonly HttpClient _http;
    private readonly string _token;
    private readonly string _chatId;

    public TelegramNotifier(HttpClient http, string token, string chatId)
    {
        _http   = http;
        _token  = token;
        _chatId = chatId;
    }

    public async Task<IReadOnlyList<string>> SendBatchAsync(IReadOnlyList<Listing> deals, CancellationToken ct = default)
    {
        // One message per deal keeps each listing link individually tappable
        // with its own preview. House deals are low-volume, so this is fine;
        // for a huge burst you'd group into a digest instead.
        var sent = new List<string>();
        for (int i = 0; i < deals.Count; i++)
        {
            if (await TrySendAsync(deals[i], ct))
                sent.Add(deals[i].Url);

            if (i < deals.Count - 1)
                await Task.Delay(MinGap, ct);
        }
        return sent;
    }

    public async Task<bool> SendDigestAsync(IReadOnlyList<Listing> listings, string header, CancellationToken ct = default)
    {
        var head = $"🏠 <b>{WebUtility.HtmlEncode(header)}</b>";
        if (listings.Count == 0)
            return await TrySendTextAsync($"{head}\nNo matches right now.", disablePreview: true, ct);

        // Pack listings into chunks under Telegram's 4096-char message limit.
        var chunks = new List<string>();
        var sb = new StringBuilder(head);
        foreach (var d in listings)
        {
            var line = DigestLine(d);
            if (sb.Length + line.Length + 2 > 3500) { chunks.Add(sb.ToString()); sb.Clear(); }
            sb.Append("\n\n").Append(line);
        }
        if (sb.Length > 0) chunks.Add(sb.ToString());

        var ok = true;
        for (int i = 0; i < chunks.Count; i++)
        {
            ok &= await TrySendTextAsync(chunks[i], disablePreview: true, ct);
            if (i < chunks.Count - 1) await Task.Delay(MinGap, ct);
        }
        return ok;
    }

    private Task<bool> TrySendAsync(Listing d, CancellationToken ct) =>
        TrySendTextAsync(BuildHtml(d), disablePreview: false, ct);

    private async Task<bool> TrySendTextAsync(string html, bool disablePreview, CancellationToken ct)
    {
        try
        {
            var url = $"https://api.telegram.org/bot{_token}/sendMessage";
            var payload = new
            {
                chat_id                  = _chatId,
                text                     = html,
                parse_mode               = "HTML",
                disable_web_page_preview = disablePreview
            };

            using var content = new StringContent(
                JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
            using var resp = await _http.PostAsync(url, content, ct);

            if (resp.IsSuccessStatusCode) return true;

            var body = await resp.Content.ReadAsStringAsync(ct);
            Console.WriteLine($"[telegram] send failed {(int)resp.StatusCode}: {body}");
            return false;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[telegram] send error: {ex.Message}");
            return false;
        }
    }

    // Compact one-listing-per-2-lines form for digests (preview disabled).
    private static string DigestLine(Listing d)
    {
        var icon  = d.IsDeal ? "🔥" : "•";
        var rooms = d.Rooms is { } r ? $"{r} rm · " : "";
        var ppm   = d.PricePerM2 is { } v ? $"{v:0} €/m²" : "? €/m²";
        var addr  = WebUtility.HtmlEncode(d.Address);
        var link  = WebUtility.HtmlEncode(d.Url);
        return $"{icon} <b>{d.PriceEur:0} €</b> · {rooms}{d.AreaM2:0} m² · {ppm} — {addr}\n{link}";
    }

    // HTML parse_mode: escape dynamic values so '&' in URLs / odd address chars
    // don't break the message. The <b> tags are ours and stay literal.
    private static string BuildHtml(Listing d)
    {
        var icon  = d.IsDeal ? "🔥" : "🏠";
        var pct   = d.IsDeal && d.PctBelowMedian is { } p ? $" · <b>{p:0}% below median</b>" : "";
        var rooms = d.Rooms is { } r ? $"{r} rooms · " : "";
        var ppm   = d.PricePerM2 is { } v ? $"{v:0} €/m²" : "? €/m²";
        var plot  = d.PlotAres is { } pl ? $" · {pl:0.#} a plot" : "";
        var addr  = WebUtility.HtmlEncode(d.Address);
        var link  = WebUtility.HtmlEncode(d.Url);

        return $"{icon} <b>{d.PriceEur:0} €</b> · {rooms}{d.AreaM2:0} m² · {ppm}{plot}{pct}\n{addr}\n{link}";
    }
}

// Remembers which listing URLs have already been notified, in ./state/notified.json.
sealed class NotifiedStore
{
    private readonly string _path;
    private readonly HashSet<string> _urls;

    /// True if the state file already existed when we loaded it.
    /// Used to detect the very first run (so we can seed silently).
    public bool ExistedAtStartup { get; }

    private NotifiedStore(string path, HashSet<string> urls, bool existed)
    {
        _path            = path;
        _urls            = urls;
        ExistedAtStartup = existed;
    }

    public static NotifiedStore Load(string path)
    {
        var existed = File.Exists(path);
        var urls    = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (existed)
        {
            try
            {
                var arr = JsonSerializer.Deserialize<string[]>(File.ReadAllText(path));
                if (arr is not null)
                    foreach (var u in arr) urls.Add(u);
            }
            catch
            {
                // Corrupt file: treat as empty but still "existed" so we don't
                // re-flood. Worst case you miss a few notifications once.
            }
        }

        return new NotifiedStore(path, urls, existed);
    }

    public int Count => _urls.Count;

    public bool Contains(string url) => _urls.Contains(url);

    public void AddRange(IEnumerable<string> urls)
    {
        foreach (var u in urls) _urls.Add(u);
    }

    public void Save()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        File.WriteAllText(_path,
            JsonSerializer.Serialize(_urls.OrderBy(u => u).ToArray(),
                new JsonSerializerOptions { WriteIndented = true }));
    }
}
