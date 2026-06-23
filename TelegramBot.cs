using System.Globalization;
using System.Text;
using System.Text.Json;

// ---------------------------------------------------------------------
//  Interactive Telegram bot: long-polls getUpdates and answers commands
//  from the owner's chat, AND pushes new listings on a schedule — all in
//  one always-running process (replaces the systemd *timer*).
//
//  Commands:  /deals  /all  /new  /status  /help
// ---------------------------------------------------------------------
sealed class TelegramBot
{
    private readonly HttpClient _http;
    private readonly string _token;
    private readonly string _chatId;
    private readonly HouseFinderEngine _engine;
    private readonly INotifier _notifier;
    private readonly NotifiedStore _store;
    private readonly TimeSpan _scanInterval;
    private readonly bool _scheduledDealsOnly;

    private readonly string _offsetPath;
    private readonly string _lastScanPath;
    private readonly string _settingsPath;
    private bool _firstScan = true;

    public TelegramBot(HttpClient http, string token, string chatId, HouseFinderEngine engine,
                       INotifier notifier, NotifiedStore store, string stateDir,
                       TimeSpan scanInterval, bool scheduledDealsOnly)
    {
        _http               = http;
        _token              = token;
        _chatId             = chatId;
        _engine             = engine;
        _notifier           = notifier;
        _store              = store;
        _scanInterval       = scanInterval;
        _scheduledDealsOnly = scheduledDealsOnly;
        _offsetPath         = Path.Combine(stateDir, "bot_offset.txt");
        _lastScanPath       = Path.Combine(stateDir, "bot_lastscan.txt");
        _settingsPath       = Path.Combine(stateDir, "settings.json");
    }

    public async Task RunAsync(CancellationToken ct)
    {
        Console.WriteLine($"[bot] online. Scheduled scan every {_scanInterval.TotalHours:0.#}h" +
                          $"{(_scheduledDealsOnly ? " (deals only)" : "")}.");
        await SendTextAsync("🤖 <b>HouseFinder online.</b> Send /help for commands.", ct);

        long offset   = LoadOffset();
        var  lastScan = LoadLastScan();

        while (!ct.IsCancellationRequested)
        {
            // 1) periodic scheduled push
            if (DateTime.UtcNow - lastScan >= _scanInterval)
            {
                try { await RunScheduledPushAsync(ct); }
                catch (Exception ex) { Console.WriteLine($"[bot] scheduled scan error: {ex.Message}"); }
                lastScan = DateTime.UtcNow;
                SaveLastScan(lastScan);
            }

            // 2) poll for commands (long poll)
            try
            {
                foreach (var (updId, chatId, text) in await GetUpdatesAsync(offset, 20, ct))
                {
                    offset = updId + 1;
                    SaveOffset(offset);
                    if (chatId == _chatId && !string.IsNullOrWhiteSpace(text))
                        await HandleCommandAsync(text, ct);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                Console.WriteLine($"[bot] poll error: {ex.Message}");
                await DelayQuiet(3000, ct);
            }
        }
        Console.WriteLine("[bot] stopping.");
    }

    private async Task HandleCommandAsync(string text, CancellationToken ct)
    {
        var cmd = text.Trim().Split(' ', 2)[0].TrimStart('/').Split('@')[0].ToLowerInvariant();
        Console.WriteLine($"[bot] command: /{cmd}");
        switch (cmd)
        {
            case "deals": await ReplyListingsAsync(dealsOnly: true,  ct); break;
            case "all":   await ReplyListingsAsync(dealsOnly: false, ct); break;
            case "new":   await RunScheduledPushAsync(ct, manual: true); break;
            case "set":   await HandleSetAsync(text, ct); break;
            case "status": await SendTextAsync(StatusText(), ct); break;
            default:      await SendTextAsync(HelpText(), ct); break;   // /help, /start, anything
        }
    }

    private async Task ReplyListingsAsync(bool dealsOnly, CancellationToken ct)
    {
        await SendTextAsync("🔎 Scanning kampas.lt…", ct);
        var ordered = await _engine.ScanAsync(verbose: false);
        var sel = dealsOnly ? ordered.Where(l => l.IsDeal).ToList() : ordered;
        var s = _engine.Spec;
        var header = $"{sel.Count} {(dealsOnly ? "deal" : "match")}(es) · houses · Kaunas + Kauno r. · ≤{s.MaxPriceEur:0} € · ≥{s.MinRooms} rooms";
        await _notifier.SendDigestAsync(sel, header, ct);
    }

    // Scrape, push listings new since last time, mark them seen. Used by the
    // schedule and by /new (manual=true adds a short reply).
    private async Task RunScheduledPushAsync(CancellationToken ct, bool manual = false)
    {
        var ordered = await _engine.ScanAsync(verbose: !manual);

        // Fresh install (no prior state): seed silently so we don't push the
        // whole current backlog at once.
        if (_firstScan && !_store.ExistedAtStartup)
        {
            _firstScan = false;
            _store.AddRange(ordered.Select(o => o.Url));
            _store.Save();
            Console.WriteLine($"[bot] first run: seeded {ordered.Count} (no push).");
            if (manual) await SendTextAsync($"Seeded {ordered.Count} current listings — future new ones will be pushed. /all to view now.", ct);
            return;
        }
        _firstScan = false;

        var fresh   = ordered.Where(l => !_store.Contains(l.Url)).ToList();
        var toSend  = _scheduledDealsOnly ? fresh.Where(l => l.IsDeal).ToList() : fresh;

        if (toSend.Count > 0)
        {
            var sent = await _notifier.SendBatchAsync(toSend, ct);
            _store.AddRange(sent);
        }
        _store.AddRange(fresh.Select(f => f.Url)); // mark every fresh one seen
        _store.Save();

        Console.WriteLine($"[bot] scan: {fresh.Count} new, pushed {toSend.Count}.");
        if (manual)
            await SendTextAsync(fresh.Count == 0
                ? "No new listings since the last check."
                : $"Pushed {toSend.Count} new listing(s).", ct);
    }

    // Change a filter at runtime: /set price 300000 · /set rooms 2 · /set minprice 50000
    private async Task HandleSetAsync(string text, CancellationToken ct)
    {
        var parts = text.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 3 || !Settings.TryParseNumber(parts[2], out var val) || val < 0)
        {
            await SendTextAsync("Usage:\n/set price 300000  (max price)\n/set rooms 2  (min rooms)\n/set minprice 50000  (0 = none)", ct);
            return;
        }

        var spec = _engine.Spec;
        switch (parts[1].ToLowerInvariant())
        {
            case "price": case "maxprice": spec.MaxPriceEur = val; break;
            case "rooms": case "minrooms": spec.MinRooms = (int)val; break;
            case "minprice": spec.MinPriceEur = val <= 0 ? null : val; break;
            default:
                await SendTextAsync("Unknown setting. Try: price, rooms, minprice.", ct);
                return;
        }

        Settings.Save(spec, _settingsPath);

        // Re-baseline so widening the filter doesn't dump the whole backlog at once.
        await SendTextAsync("✅ Updated — re-scanning…", ct);
        var ordered = await _engine.ScanAsync(verbose: false);
        _store.AddRange(ordered.Select(o => o.Url));
        _store.Save();
        await SendTextAsync($"{StatusText()}\n\n{ordered.Count} current matches — /all to view. I'll alert new ones from here.", ct);
    }

    // ----------------------------- Telegram I/O -----------------------------

    private async Task<List<(long updId, string chatId, string text)>> GetUpdatesAsync(
        long offset, int timeoutSec, CancellationToken ct)
    {
        var url = $"https://api.telegram.org/bot{_token}/getUpdates" +
                  $"?timeout={timeoutSec}&offset={offset}&allowed_updates=%5B%22message%22%5D";

        var list = new List<(long, string, string)>();
        using var resp = await _http.GetAsync(url, ct);
        if (!resp.IsSuccessStatusCode)
        {
            Console.WriteLine($"[bot] getUpdates {(int)resp.StatusCode}: {await resp.Content.ReadAsStringAsync(ct)}");
            await DelayQuiet(3000, ct);
            return list;
        }

        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
        if (!doc.RootElement.TryGetProperty("result", out var result)) return list;

        foreach (var u in result.EnumerateArray())
        {
            long id = u.GetProperty("update_id").GetInt64();
            string chatId = "", text = "";
            if (u.TryGetProperty("message", out var m))
            {
                if (m.TryGetProperty("chat", out var chat) && chat.TryGetProperty("id", out var cid))
                    chatId = cid.ValueKind == JsonValueKind.Number ? cid.GetInt64().ToString() : (cid.GetString() ?? "");
                if (m.TryGetProperty("text", out var t)) text = t.GetString() ?? "";
            }
            list.Add((id, chatId, text));
        }
        return list;
    }

    private async Task SendTextAsync(string html, CancellationToken ct)
    {
        try
        {
            var url = $"https://api.telegram.org/bot{_token}/sendMessage";
            var payload = new { chat_id = _chatId, text = html, parse_mode = "HTML", disable_web_page_preview = true };
            using var content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
            using var resp = await _http.PostAsync(url, content, ct);
            if (!resp.IsSuccessStatusCode)
                Console.WriteLine($"[bot] reply {(int)resp.StatusCode}: {await resp.Content.ReadAsStringAsync(ct)}");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Console.WriteLine($"[bot] reply error: {ex.Message}");
        }
    }

    private string HelpText()
    {
        var s = _engine.Spec;
        return "🏠 <b>HouseFinder</b> — houses, Kaunas + Kauno r.\n" +
               $"Filter: ≤{s.MaxPriceEur:0} € · ≥{s.MinRooms} rooms · for sale\n\n" +
               "/deals — all current 🔥 below-median deals\n" +
               "/all — all current matches\n" +
               "/new — check for new listings right now\n" +
               "/set — change filter, e.g. <code>/set price 300000</code> or <code>/set rooms 2</code>\n" +
               "/status — current settings\n" +
               $"\nI also auto-alert new listings every {_scanInterval.TotalHours:0.#}h.";
    }

    private string StatusText()
    {
        var s = _engine.Spec;
        return "⚙️ <b>Settings</b>\n" +
               $"Max price: {s.MaxPriceEur:0} €\n" +
               $"Min rooms: {s.MinRooms}\n" +
               $"Areas: Kaunas + Kauno r.\n" +
               $"Auto-scan: every {_scanInterval.TotalHours:0.#}h{(_scheduledDealsOnly ? ", deals only" : "")}\n" +
               $"Tracked listings: {_store.Count}";
    }

    // -------------------------------- state ---------------------------------

    private long LoadOffset() =>
        long.TryParse(SafeRead(_offsetPath), out var v) ? v : 0;
    private void SaveOffset(long offset) => SafeWrite(_offsetPath, offset.ToString());

    private DateTime LoadLastScan() =>
        DateTime.TryParse(SafeRead(_lastScanPath), null, System.Globalization.DateTimeStyles.RoundtripKind, out var v)
            ? v : DateTime.MinValue;
    private void SaveLastScan(DateTime t) => SafeWrite(_lastScanPath, t.ToString("O"));

    private static string? SafeRead(string p) { try { return File.Exists(p) ? File.ReadAllText(p).Trim() : null; } catch { return null; } }
    private static void SafeWrite(string p, string s) { try { File.WriteAllText(p, s); } catch { } }

    private static async Task DelayQuiet(int ms, CancellationToken ct)
    {
        try { await Task.Delay(ms, ct); } catch (OperationCanceledException) { }
    }
}
