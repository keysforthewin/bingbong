# CLAUDE.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

## Project Overview

BingBong is a webhook-triggered audio player system. An HTTP request hits the server, which broadcasts a WebSocket message to connected Windows desktop clients that play a sound on a selected audio device. Primary use case: play alert sounds when e-commerce orders come in.

## Architecture

Two independent components:

- **Server** (`server/`): Node.js Express HTTP server + `ws` WebSocket server. Single file (`server.js`). PINs live in SQLite (`data/pins.db`, built-in `node:sqlite`, Node >= 22.13) with `created_at`/`last_used_at`; the `.env` PIN is seeded first and is the default. Each PIN is a channel: a socket connects with `?pin=` (401 if unknown) and only gets triggers for its PIN. `GET|POST /bingbong/:sound[/:pin]` (or `?pin=`) sends `"Play <sound>"` to that PIN's sockets, the default PIN when none is given. `POST /bingbong/new-pin` returns a new 8-char Crockford base32 PIN (40 bits), rate-limited per `CF-Connecting-IP`. No PINs at all = open mode.
- **Client** (`client/`): C# .NET 8 WPF Windows desktop app. Connects to the server via WebSocket, receives sound trigger messages, plays audio files via NAudio WASAPI on a user-selected audio device. Minimizes to system tray.

Message flow: `HTTP request → Express server → WebSocket broadcast → WPF client → NAudio playback`

### Client Components

- `MainWindow.xaml/.cs` — Sidebar UI with six pages toggled by visibility in code-behind: Sounds (list, add via dialog or drag-drop, or Generate sound: typed words → Windows TTS → .wav; each row has Edit: rename, swap the file, or replace it with new speech), Output (device + master volume), Connection (URL, PIN, launch at startup), Integrate (Generate PIN, copy-paste trigger snippets ending in the PIN, and an nginx vhost generated from config; the derived trigger URL has no port, since a real host sits behind nginx), Activity (log), Updates (this version, latest release, last check time, Update now, auto-update toggle). Tray behaviour lives here too.
- `SpeechGenerator.cs` — Windows SAPI text-to-speech (`System.Speech` package) into a temp .wav, which is then added like any other sound.
- `WebSocketClient.cs` — WebSocket connection with auto-reconnect (exponential backoff 3s–30s)
- `AudioPlayer.cs` — WASAPI device enumeration and audio playback (WAV/MP3/AIFF). The output device is stored and resolved **by friendly name** (`FindDeviceByName`: exact match, then shrinking prefix, then Windows default) at every play, because endpoint IDs change across reboots/re-plugs. Raises `DevicesChanged` (debounced) from an `IMMNotificationClient`.
- `ConfigManager.cs` — JSON config persistence to `%APPDATA%\bingbong\config.json` (`SelectedAudioDeviceName`, `TriggerBaseUrl`, `Volume`, `Volumes`, `Pin`). Legacy `SelectedAudioDeviceId` is migrated to a name on load.
- `UpdateService.cs` — Auto-update from GitHub Releases (`keysforthewin/bingbong`): polls `releases/latest` every 6 h, compares the tag to the assembly version, downloads the `bingbong.exe` asset next to the running exe, renames the running exe to `.old`, swaps, starts the new one and exits. Skips self-replace when running from `bin\Debug`/`bin\Release` or under a debugger. Falls back to the github.com `releases/latest` redirect when the API call fails (60/h rate limit). Raises `Checked` after every look; the last check time, tag and error persist in config (`LastUpdateCheck`, `LatestReleaseTag`, `LastUpdateError`). Toggle: `AppConfig.AutoUpdate` (default true), UI on the Updates page.
- `App.xaml.cs` — Startup: single instance (a second launch signals the first to show its window via a named event, then exits), shows the window unless started with `--minimized` (used by the Run key) or `--after-update`, a 20 s startup watchdog that reports the stuck step (`App.StartupStep`), and global exception handlers that show a dialog and append to `%APPDATA%\bingbong\error.log`.
- `App.xaml` — Dark theme: colour/brush resources, icon geometries, and templated styles (`NavButton`, `PlayButton`, `DarkComboBox`, `DarkCheckBox`, `DarkSlider`, `CodeBlock`).

### Message Formats (client accepts three)

1. `"Play <name>"` prefix (recommended, what the server sends)
2. Direct name match (e.g. `"bing bong"`)
3. JSON: `{"sound": "name"}`, `{"name": "name"}`, or `{"play": "name"}`

## Common Commands

### Server

```bash
cd server
npm install
npm start                    # or: node server.js
docker-compose up --build -d # run via Docker
```

Environment: `server/.env` (HTTP_PORT=3260, WS_PORT=3261, PIN=1234)

### Client

```bash
cd client
dotnet restore
dotnet build
dotnet run

# Standalone executable
dotnet publish -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -o ./publish
```

### Testing a sound trigger

```bash
curl http://localhost:3260/bingbong/bing_bong
```

## Key Dependencies

| Component | Key Packages |
|-----------|-------------|
| Server | express 4.18, ws 8.0, dotenv 16.0 |
| Client | NAudio 2.2.1, Newtonsoft.Json 13.0.3, Hardcodet.NotifyIcon.Wpf 1.1.0, System.Speech 8.0.0 |

## Releases

Push a tag `vX.Y.Z` and `.github/workflows/release.yml` publishes a single self-contained `bingbong.exe` (version taken from the tag) to a GitHub Release. The asset must stay named `bingbong.exe` for the auto-updater. `docs/` holds the README screenshot and the 15 s promo video/GIF (regenerate with `python docs/promo/make_promo.py`; needs Pillow, numpy, ffmpeg).

## Notes

- No test suites or linting configured in either component
- Server runs on Node 22-alpine in Docker
- Client targets .NET 8.0 Windows (WPF)
- Dark theme UI with purple accent (#7C3AED) defined in `App.xaml`
