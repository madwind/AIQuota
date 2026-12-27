# AIQuota

Track Codex and Google Antigravity quotas, reset times and notifications from the Windows system tray. AIQuota uses .NET 11, Avalonia and Native AOT.

## Install on Windows x64

1. Download [AIQuota-win-x64.zip](https://github.com/madwind/AIQuota/releases/latest/download/AIQuota-win-x64.zip) and extract all three files together in a writable folder.
2. Sign in to the official CLIs you use and put them on PATH. AIQuota supports native codex.exe and the Windows x64 npm package layout.
3. Run `AIQuota.exe`. Keep both DLLs alongside the executable.

AIQuota saves preferences, warm-up activity and notification history in `settings.json` beside `AIQuota.exe`. Keep this file when updating or moving the app. To upgrade from v0.1.0, exit AIQuota and move `%LOCALAPPDATA%\AIQuota\settings.json` next to the executable before starting the new version.

## Using the overlay

AIQuota starts at the bottom right or at the last saved position. The overlay is normally 60% opaque and lets clicks pass through. Move the pointer over it to hide it. Keep the pointer inside its bounds for three seconds to reveal a fully opaque, interactive panel. Drag the panel to move it. It snaps within 12 logical pixels of a screen edge. Moving outside restores 60% opacity and restarts the delay on the next entry. Click the tray icon to hide or show the overlay. Right-click for settings, manual refresh, warm-up and exit. Background checks continue while hidden.

The date beside each quota is its local reset time. Both the date and countdown show — until a reset time is available and the timer is running. Hover over a date for seconds and the time zone, or over a provider name for its next scheduled check.

## Codex warm-up

The **Warm Up** button turns amber when warm-up is recommended or pending. Otherwise it is green when automatic warm-up is on and neutral when off. Hover for details or click to review settings. A reported empty primary or weekly quota blocks both manual and automatic requests.

Open **Warm Up** beside Codex or **Codex Warm-Up…** in the tray. Manual and automatic requests share one model and reasoning effort selection.

**Warm Up Now** sends one request with the current selection and leaves saved preferences unchanged. Each request uses quota. After success, AIQuota checks quota again in about 10 seconds.

Changes to the automatic switch, model and effort save immediately. Automatic warm-up takes effect at the next quota check.

**Latest activity** keeps separate automatic and manual records across restarts. Each shows local time, the model and effort passed to the CLI when available, and the result. Unconfirmed means completion could not be verified. The last available model is resolved again at execution time.

Choose **Last available model** to follow the list or select a specific model. The initial effort is low when supported. If a saved selection becomes unavailable, the request is skipped. It is off by default. It requires 100% remaining in the primary window and a reset time within five seconds of a full window from now. Missing timing data or zero weekly quota prevents automatic warm-up. A full weekly window alone does not trigger it. AIQuota saves the reset time before sending to avoid automatic retries after failures or restarts. Manual requests bypass this limit.

Warm-up runs `codex exec` in an empty temporary directory with a read-only sandbox, an ephemeral session and explicit model and effort flags. It ignores user configuration and requests a reply of OK. Costs depend on your account. A new quota window is not guaranteed.

## Quota and notifications

- Codex uses App Server over stdio and reads `account/rateLimits/read`, preferring `rateLimitsByLimitId`. Precision depends on the percentages returned by the service.
- Codex windows below 100% show the reset time and countdown as soon as a reset time is available. At 100%, both fields initially show —. AIQuota checks again after about 10 seconds and starts counting down once the remaining time decreases beyond a small timing tolerance. Unused windows keep both placeholders.
- Antigravity uses `agy usage --json` and reads `remaining_fraction` from `command.data.groups[].buckets[]`.
- AIQuota checks at startup, every minute and sooner if a reset is due. Each successful Codex check also evaluates automatic warm-up when enabled. A reset requires an expired previous timestamp and a new future timestamp. Resets in one query share a notification. AIQuota skips the notification if the history cannot be saved.
- Failed queries show stale data from the current session when available. Switching CLI accounts may affect reset detection.
- Optional startup uses the current user's Run registry key. Disable it before moving the app and re-enable it at the new location. The first toast registers AIQuota.Desktop under the user's AppUserModelId. Windows notification settings and Do Not Disturb may suppress toasts.

## Build and checks

Pull requests and pushes to main run the offline checks on Windows. Push a version tag such as `v0.1.0` to run checks, build the Windows x64 ZIP and publish it to GitHub Releases. Dependabot checks NuGet packages and GitHub Actions weekly.

Install the .NET 11 SDK, Visual Studio C++ x64 tools and Windows SDK. You can substitute `.sdk\dotnet.exe` for dotnet if the local SDK is present.

```powershell
dotnet build -r win-x64
dotnet bin/Debug/net11.0-windows10.0.19041.0/win-x64/AIQuota.dll --check
dotnet bin/Debug/net11.0-windows10.0.19041.0/win-x64/AIQuota.dll --check --live
.\publish.ps1
```

Debug checks cover quota parsing, reset detection, persistence, migration and simulated warm-up requests. Add `--overlay` to check warm-up button colors without sending requests. Add `--live` to query both signed-in CLIs. The release package is unsigned. Defender has previously blocked startup with event 1121. Follow your device security policy.
