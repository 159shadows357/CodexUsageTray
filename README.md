# Codex Usage Tray

Windows 11 system tray application that reads Codex usage from the local `codex app-server` over stdio JSONL.

Created by **Pongsathon.T** · [MIT License](LICENSE) · [ภาษาไทย](README_TH.md)

This personal project is unofficial and is not affiliated with OpenAI.

## Features

- Runs as a `WinExe` without a console window.
- Tray icon styles: `Ring`, `Solid bar`, `Segmented bar`, and `Number only`.
- Usage popup styles: `Classic`, `macOS style`, `Paper style`, `Cadra Light`, and `Cadra Dark`.
- Keeps popup content and keyboard focus visible during quota, service-status and forecast refreshes.
- Dark Windows 11-style right-click menu.
- Displays every rate-limit bucket returned by the server.
- Uses `Frontier only` (`limitId=codex`) for the tray by default; `Tray quota source` also offers `Lowest remaining bucket`. Every server bucket remains available in the popup.
- Supports Weekly-only accounts, `rateLimitsByLimitId`, fallback `rateLimits`, `primary`, and `secondary`.
- Displays reset-credit counts, exact local expiry times, and token activity when the installed Codex version provides them.
- Provides opt-in reset-credit expiry notification or automatic use with a configurable lead time (6 hours by default).
- Displays local token totals and an estimated Standard API-equivalent cost by project.
- Provides `Usage details` for the last 7 days, last 30 days, all time, daily activity, and every local project.
- Uses an incremental local index so unchanged Codex session files are not parsed again.
- Refreshes adaptively every 1, 2, or 5 minutes, with manual, notification, and resume refresh.
- Shows aggregate Codex and ChatGPT service status as segmented health graphs from the public OpenAI Status API.
- Checks public GitHub Releases manually, in notify-only mode, or with opt-in automatic installation.
- Verifies the GitHub asset SHA-256, ZIP paths, size limits, and internal `SHA256SUMS.txt`.
- Shows `Data stale` when cached usage is older than 10 minutes.
- Uses a single instance and closes its child `codex app-server` process on exit.
- Supports Start with Windows through `HKCU\Software\Microsoft\Windows\CurrentVersion\Run`.

## Requirements

- Windows 11 x64
- Codex Desktop or Codex CLI, signed in
- .NET 10 SDK only when building from source

The published package is self-contained. Target machines do not need a separate .NET runtime or Administrator permission.

## Install

Download the latest `CodexUsageTray-year.month.day.patch-win-x64.zip` from [GitHub Releases](https://github.com/159shadows357/CodexUsageTray/releases), extract every file, and run:

```powershell
.\CodexUsageTray-Setup.exe
```

Setup installs the application under:

```text
%LOCALAPPDATA%\Programs\CodexUsageTray
```

It enables Start with Windows and launches the tray app by default.

Install without startup:

```powershell
.\CodexUsageTray-Setup.exe --no-startup
```

Uninstall:

```powershell
.\CodexUsageTray-Setup.exe --uninstall
```

Uninstall preserves settings, cache, and logs under `%LOCALAPPDATA%\CodexUsageTray`.

## Build and test

```powershell
pwsh -File .\scripts\build.ps1
pwsh -File .\scripts\test.ps1
dotnet format .\CodexUsageTray.slnx --verify-no-changes --no-restore
```

The test project uses a package-free runner. The current suite contains 183 tests.

Run from source:

```powershell
dotnet run --project .\src\CodexUsageTray\CodexUsageTray.csproj -c Release
```

Publish the application:

```powershell
pwsh -File .\scripts\publish.ps1 -Version 2026.12.26.2
```

Create the installer ZIP:

```powershell
pwsh -File .\scripts\package-release.ps1 -Version 2026.12.26.2
```

Output:

```text
artifacts\publish\win-x64\CodexUsageTray.exe
artifacts\release\CodexUsageTray-2026.12.26.2-win-x64.zip
artifacts\release\CodexUsageTray-2026.12.26.2-win-x64.zip.sha256
```

The ZIP contains `CodexUsageTray-Setup.exe`, `CodexUsageTray.exe`, `README.txt`, `LICENSE.txt`, and `SHA256SUMS.txt`.

## Authenticode

The EXE and Setup metadata identifies the publisher as `Pongsathon.T`. A public release is Authenticode-signed only when a valid code-signing certificate with an accessible private key is supplied:

```powershell
$thumbprint = Get-ChildItem Cert:\CurrentUser\My -CodeSigningCert |
  Where-Object HasPrivateKey |
  Select-Object -First 1 -ExpandProperty Thumbprint
pwsh -File .\scripts\package-release.ps1 `
  -Version 2026.12.26.2 `
  -CodeSigningThumbprint $thumbprint
```

Do not use a self-signed certificate for a public release. Target machines will not trust it and Windows SmartScreen can still warn.

## Tray icon styles

Open `Tray icon style` from the right-click menu:

- `Ring`: default quota ring without a number.
- `Solid bar`: continuous fill gauge.
- `Segmented bar`: four-segment gauge.
- `Number only`: remaining percentage for the selected source without the `%` character, label, frame, or card.

Every tray style follows `Tray quota source`: `Frontier only` is the default and requires the exact `limitId=codex` bucket and shows unavailable if it is missing, without substituting Spark. The tooltip and first popup quota card identify the selected source and its exact percentage and reset time.

## Popup styles

Open `Popup style` from the right-click menu:

- `Classic`: compact dark layout.
- `macOS style`: blue dark background, rounded cards, progress bars, account, and token activity.
- `Paper style`: light paper background, offset shadow, monospace values, and dark progress bars.
- `Cadra Light` / `Cadra Dark`: native WinForms cards using neutral surfaces and an Ocean accent, guided by the local derived Cadra UI reference. Existing styles remain selectable. When many quota buckets exceed the available desktop space, Previous/Next controls show every bucket across pages without a scrollbar. Forecast freshness is checked every second while the popup is visible.

The popup displays only the buckets and optional data returned by the server. It does not invent a 5-hour bucket or reset-credit details.
Every popup style includes `Refresh` and `Close`. You can also close it with `Esc`, an outside click, or a second left-click on the tray icon.

## Tibo reset forecast

The popup shows the independent community forecast displayed on Tibo Reset for a global Codex reset within 24 and 48 hours, the last reported reset, and data age. This is separate from your account's exact quota reset and your reset-credit expiry. A community report does not prove that your account received a reset.

The tray reads the public [Tibo UI JSON feed](https://tiboreset.com/wp-content/uploads/tiboreset/v1/notify.json), the same file that the [Tibo forecast page](https://tiboreset.com/forecast) uses for live percentages. It copies `prob_24` and `prob_48` directly and does not scrape HTML or convert another score into a website percentage. It sends a project User-Agent, no account identifier or Authorization header, and shows **Data: codex-reset.com** plus a **Tibo UI** source link. Forecast checks run every minute while the popup is visible and normally every five minutes while hidden. Manual refresh and concurrent requests share a minimum one-minute interval, with Retry-After and backoff on failures. The menu can disable the forecast.

The website's promise status appears only with fresh live data and a validated public source post. Cached, delayed or stale data cannot assert a current promise. `Tibo fresh` describes feed freshness; `Calculated` uses `forecast_updated_at`, not the fetch time. Its displayed age advances while the popup is open without an extra request. The codex-reset.com API can publish different model and Watch figures; those figures never replace the website percentages. Legacy cached API figures remain labelled until the first website refresh succeeds.

On failure, the last good forecast remains marked stale; missing probabilities remain unavailable. Data older than 15 minutes is stale; a provider publication expiry can mark it stale sooner. Forecast data never changes your quota icon or redeems a reset credit.

## ChatGPT Plus and date versions

Plus, Pro, and other signed-in ChatGPT plans use the rate-limit buckets actually returned by the local app-server. Plus can return a five-hour window and a weekly window; the app does not manufacture either window, a reset credit, or a fixed message allowance. A missing optional token-activity endpoint does not prevent quota updates. The tray checks for a changed Codex runtime every five minutes and after resume, respecting explicit CLI overrides and restarting only its own app-server child.

Releases use **year.month.day.patch**, for example `2026.12.26.2` (the second release that day). All four parts are preserved in metadata, tags and canonical asset names. For migration from legacy `0.6.x` updaters, each release also includes an identical three-part-named compatibility ZIP. Both names contain the same verified binaries; use the four-part ZIP for manual installation.

## Reset credits

Open `Reset credits` from the right-click menu:

- `Off`: no notification or automatic use. This is the default.
- `Notify before expiry`: show one notification when the earliest available credit enters the selected expiry window.
- `Use before expiry`: attempt to use the earliest available credit when it enters the selected expiry window.
- `Timing: ... before expiry`: set the window from 5 minutes through 7 days using hours and minutes. The default is 6 hours, and changes apply immediately without a restart.

`Use before expiry` requires an explicit confirmation. If there is nothing eligible to reset at the selected-time attempt, the app retries at the 1-hour, 15-minute, and 5-minute marks that occur later than the selected time. For example, a 30-minute setting has 15-minute and 5-minute fallback attempts. A transport failure retries with the same idempotency key. A completed `nothingToReset` attempt uses a new key at the next time stage.

The app acts only on live server detail rows with status `available`, type `codexRateLimits`, a credit ID, and a future expiry timestamp. It never uses cached data for this action. The saved automation state contains a SHA-256 credit key and idempotency UUID, not the raw credit ID. Resume triggers an immediate refresh.

## API-equivalent estimate

`API Equivalent` is an estimate of what local Codex session tokens might cost at Standard API rates. It is not a ChatGPT or Codex plan charge.

```text
uncached input = input - cached input - cache-write input

estimated USD =
  uncached input × input rate
  + cached input × cached-input rate
  + cache-write input × cache-write rate
  + output × output rate
```

`gpt-5.3-codex-spark` uses the published `gpt-5.3-codex` rate as a proxy while Spark has no separate public price. Unknown models stay `unpriced` and are not added to the estimate.

The [Standard API rates](https://developers.openai.com/api/docs/pricing) checked on 2026-12-26 include GPT-6.3 Astra, GPT-6.2 Astra and Sol, GPT-6.1 Terra and the updated GPT-5.6 Sol price. The app recalculates local history at these rates on the first refresh after a pricing change. Requests above 272,000 input tokens including cached input use long-context rates where available. Cache writes assume 30-minute retention because local counters omit retention. A 12-hour write can cost more.

All three date ranges include local JSONL files in both `%USERPROFILE%\.codex\sessions` and `%USERPROFILE%\.codex\archived_sessions`. Moving a session to the archive keeps its project usage in the totals. The tray counts the final UUID in each rollout filename once, so child sessions stay separate. An active copy with token usage takes priority over an archived copy. Files without a recognized session ID are tracked by path.

The tray reads these files in read-only mode and uses only `cwd`, model, timestamp, and token counters from the records. It does not store prompts or responses or read `auth.json`.

## Refresh behavior

- Usage changed or popup/details visible: 1 minute.
- Normal state: the configured base interval, default 2 minutes.
- Three unchanged refreshes or battery power: at least 5 minutes.
- App-server notification, manual refresh, and resume: immediate refresh.
- Connection failures: backoff of 2, 5, 10, 30, and 60 seconds.

## OpenAI service status

The popup shows separate segmented current-health graphs for Codex and ChatGPT, while the `OpenAI status` tray submenu shows the exact state text from [`status.openai.com`](https://status.openai.com/). The application reads the public `components.json` endpoint every 5 minutes and on manual status refresh. Requests contain no account token or `Authorization` header.

The ChatGPT check includes Compliance API and Plugins. It uses the ChatGPT Login component ID because the API group also has a component named Login.

The tray notification appears when a previously operational service changes to maintenance, degraded performance, partial outage, or major outage, and when that service recovers. A request error or missing component is shown as `Unavailable`; it does not change the local Codex usage connection state.

OpenAI reports these values at an aggregate level. An operational value does not rule out a problem limited to one account, plan, model, feature, or region.

## Public updates

Open `Updates` from the right-click menu:

- `Check now`: check the latest public release immediately.
- `Off`: disable background checks; this is the default.
- `Notify only`: check 30 seconds after startup and every 24 hours.
- `Install automatically`: download, verify, and start Setup without another prompt.

Update and download requests do not send an `Authorization` header. Target machines do not need a GitHub token.

Before installation, the updater verifies:

1. Exact asset name `CodexUsageTray-year.month.day.patch-win-x64.zip`.
2. GitHub `asset.digest` SHA-256.
3. Download and extracted size limits.
4. Normalized ZIP paths to prevent path traversal.
5. `CodexUsageTray-Setup.exe` and `CodexUsageTray.exe` against `SHA256SUMS.txt`.

Automatic installation is opt-in while public executables are not Authenticode-signed.

## Codex CLI troubleshooting

Check the login:

```powershell
codex login status
```

If the PATH entry under `C:\Program Files\WindowsApps` returns `Access is denied`, locate the per-user executable created by Codex Desktop:

```powershell
$codex = Get-ChildItem "$env:LOCALAPPDATA\OpenAI\Codex\bin\*\codex.exe" -File |
  Sort-Object LastWriteTime -Descending |
  Select-Object -First 1 -ExpandProperty FullName
& $codex login status
```

The application checks `CODEX_CLI_PATH`, Codex configuration, the per-user Codex Desktop binary, usable PATH entries, and then VS Code extension binaries.

## Runtime data and privacy

Runtime files are stored under `%LOCALAPPDATA%\CodexUsageTray`:

```text
settings.json
usage-cache.json
local-usage-index.json
notification-state.json
reset-credit-automation-state.json
updates\
logs\codex-usage-tray-yyyyMMdd.log
```

`local-usage-index.json` stores hashed session/project keys and aggregate counters. It does not store full paths, prompts, or responses.

Logs are retained for up to 7 days. Diagnostics exclude email, access tokens, refresh tokens, GitHub tokens, API keys, authorization headers, credentials, raw authentication responses, and environment dumps.

## Support the project

If this program helps your workflow, you can support its development and testing costs at [Ko-fi.com/PongsathonTan](https://ko-fi.com/PongsathonTan).

The Widget's `Buy me a coffee...` action opens Ko-fi directly.

## License

MIT License · Copyright © 2026 Pongsathon.T
