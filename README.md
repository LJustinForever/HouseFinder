# HouseFinder

A small, self-contained **Telegram bot** that finds the best **house deals in Kaunas &
Kauno rajonas** (Lithuania) and alerts you about new ones — built on
[kampas.lt](https://www.kampas.lt)'s public JSON API. No browser, no scraping, no
external dependencies.

- 🏠 Filters: **houses** (not apartments), **≤ max price**, **≥ min rooms**, for sale, in
  Kaunas city + Kauno rajonas.
- 🔥 Flags listings that are well **below the median €/m²** as deals.
- 🔔 Auto-alerts **only new** listings on a schedule (default every 5 h).
- 💬 Interactive: change filters and pull results on demand from the chat.
- 🐳 Runs anywhere — Docker (recommended for a VPS) or plain .NET.

## Why kampas.lt only?

The bigger portals are walled off: **Aruodas** (and mobile Aruodas) sit behind
**DataDome**, **Skelbiu** and **Domoplius** behind **Cloudflare** — all of which block
scrapers and even headless browsers. **kampas.lt** exposes a clean, unprotected JSON API,
so HouseFinder uses that. (PRs adding other open sources are welcome.)

## Bot commands

| Command | Does |
|---|---|
| `/deals` | all current 🔥 below-median deals |
| `/all` | all current matches |
| `/new` | check for new listings right now |
| `/set price 300000` | change **max price** (persists) |
| `/set rooms 2` | change **min rooms** (persists) |
| `/set minprice 50000` | set a price floor (`0` = none) |
| `/status` | current settings |
| `/help` | command list |

## Quick start

### 1. Create a Telegram bot

1. Message **@BotFather** → `/newbot` → copy the **token**.
2. Message your new bot once, then get your **chat id**:
   ```bash
   curl -s "https://api.telegram.org/bot<TOKEN>/getUpdates" | grep -o '"id":[0-9]*'
   ```
   (or message **@userinfobot**).
3. Put both into an env file:
   ```bash
   cp housefinder.env.example housefinder.env
   # edit housefinder.env -> TELEGRAM_BOT_TOKEN=...  TELEGRAM_CHAT_ID=...
   ```

### 2. Run with Docker (recommended)

```bash
docker compose up -d --build
docker compose logs -f          # watch it come online
```

That's it — the bot starts, sends you "online", and begins alerting. State (which
listings you've seen, your `/set` filters) persists in a Docker volume.

### 2b. Or run with .NET (no Docker)

Requires the [.NET 10 SDK](https://dotnet.microsoft.com/download).

```bash
dotnet publish -c Release -o ./out
set -a; . ./housefinder.env; set +a      # load secrets (bash/zsh)
dotnet ./out/HouseFinder.dll bot
```

One-shot modes (no long-running bot) are handy for testing:

```bash
dotnet ./out/HouseFinder.dll all deals   # print/send all current deals once
dotnet ./out/HouseFinder.dll             # alert only new-since-last-run
```

## Deploy on a VPS (always-on)

So you don't need your own PC running. On any Linux VPS with Docker:

```bash
git clone https://github.com/LJustinForever/HouseFinder.git
cd HouseFinder
cp housefinder.env.example housefinder.env && nano housefinder.env   # paste token + chat id
docker compose up -d --build
```

`restart: unless-stopped` keeps it running across reboots. Update later with
`git pull && docker compose up -d --build`.

No Docker? Use the included **systemd** unit instead: publish the app, drop
`housefinder-bot.service` into `~/.config/systemd/user/`, point `EnvironmentFile` at your
env file, and `systemctl --user enable --now housefinder-bot.service` (run
`loginctl enable-linger $USER` so it survives logout).

## Configuration

- **Filters at runtime:** `/set price …`, `/set rooms …`, `/set minprice …` (saved to
  `state/settings.json`).
- **Scan cadence:** env var `HOUSEFINDER_SCAN_HOURS` (default `5`).
- **Telegram:** `TELEGRAM_BOT_TOKEN`, `TELEGRAM_CHAT_ID`.
- **Areas / defaults:** edit `areas` (kampas municipality ids; `15` = Kaunas city,
  `16` = Kauno r.) and `spec` at the top of `Program.cs`.

## How it's built

| File | Role |
|---|---|
| `Program.cs` | entry point, modes (`bot` / `all` / `deals` / default), CLI output |
| `KampasClient.cs` | kampas.lt JSON API client |
| `Engine.cs` | fetch → filter → score (median €/m²) |
| `TelegramBot.cs` | long-poll command loop + scheduled alerts |
| `Notifier.cs` | Telegram / console delivery, per-listing & digest |
| `Settings.cs` | persisted user filters |

## Responsible use

For **personal use**. Be polite to the source (low request volume; the defaults are
already gentle) and respect kampas.lt's Terms of Service. Don't redistribute scraped data.

## License

[MIT](LICENSE)
