# AIQuota

[简体中文](README.zh-CN.md)

AIQuota shows remaining Codex and Google Antigravity quotas, local reset times and countdowns in a floating panel on Windows x64. It keeps checking while the panel is hidden.

AIQuota loads [AIHOT reset events](https://aihot.news/codex-reset) at startup and checks the revision every ten minutes. The countdown uses the earlier of the next personal reset and the estimated global reset start. Once the start passes, the estimated end takes its place. A confirmed time replaces both estimates. When AIHOT observes a reset, the panel shows the observed time or range for one hour after verification, even without an earlier announcement. That round leaves the countdown. Your own account may reset at a different time. Hover to see the URL or click to open AIHOT. Expired notices show their original time for one hour after the deadline. Expiry does not confirm a reset. Notices normally last up to 24 hours. A window that starts within that period can stay visible until one hour after it ends. A failed update preserves the last valid snapshot. New public reports of reset credit distribution appear for up to one hour. Personal reset alerts still depend on local quota checks.

## Get started

1. [Download AIQuota for Windows x64](https://github.com/madwind/AIQuota/releases/latest/download/AIQuota-win-x64.zip). Extract the executable and all DLLs together into a writable folder.
2. Sign in to each CLI you use. Make sure Windows can find `codex` or `agy` on your PATH.
3. Run `AIQuota.exe`. The interface starts in English. Right-click the tray icon and choose **Language → 简体中文** to switch immediately. Choose **语言 → English** to switch back. AIQuota remembers your choice.

## Use the panel

- **Check for Updates…** in the tray icon’s right-click menu queries GitHub Releases only when selected. Choose **Update and Restart** to download and verify the release, replace the application files and restart AIQuota.
- **Show or hide** the panel by clicking the tray icon. Right-click for **Refresh Now**, **Theme**, **Run at Startup**, notification options and **Exit**.
- **Move the panel** by holding the pointer still over its location for 0.8 seconds. The panel hides so clicks pass through, then stays opaque and interactive until the pointer leaves. It returns to its usual translucency on exit and restarts the timer on re-entry. It snaps to screen edges and remembers its position.
- **Read the quota** as a percentage remaining. Hover over a reset date for seconds and the time zone, or a provider name for the next check. When the reset time moves forward with each check, the panel shows the latest reset time and holds the remaining duration steady between checks. If a check fails, the panel marks previous readings as stale and hides their timers.
- **Control alerts** with **Quota Reset Notifications** and **Notification Sound** independently. If pop-ups are missing, check Windows notification settings and Do Not Disturb.

### Local Codex tokens

Click a **Local tokens** value to open its period or choose **Codex Usage history…** from the tray menu. Switch between 5-hour windows, 7-day windows, days and months. The chart covers up to 12 recent periods. Scroll through the table for older records. F5 refreshes the data and Esc closes the window.

AIQuota imports existing session statistics into `AIQuota.db` on first launch. Later launches check file metadata and read changes. Opening usage history queries the database. Imported statistics survive deletion of the original sessions.

**Rebuild…** recalculates token totals, session snapshots and inferred windows from available files after confirmation. This drops usage from deleted sessions. Preferences, warm-ups, CLI observations and tracked windows are preserved. If no usable records are found, existing data is retained. Use **Refresh (F5)** for routine updates.

AIQuota tracks 5-hour and weekly windows separately for each account using CLI readings. Usage percentages reflect the last observation. Early reset times are estimates. A sliding deadline at full quota does not open a new window. Gaps are filled from local snapshots and marked as inferred or possible early resets. Daily and monthly totals use local dates.

Each active Codex window shows local token usage. The overlay abbreviates counts with K, M and B. Click **Local tokens** to see exact counts in the table. AIQuota subtracts the window duration from the reset time and sums changes in each session's cumulative counter by event time.

The counter reads `sessions` and `archived_sessions` under `CODEX_HOME` (default `~/.codex`) without uploading logs or saving conversations. Counts combine all accounts and exclude other devices, ephemeral sessions and files deleted before import. Windows can overlap. Avoid adding the counts together or converting them directly to quota percentages.

## Warm-up recommendations and automatic requests

Antigravity and Codex have separate automatic warm-up switches, both off by default. When a window qualifies, AIQuota recommends a warm-up if the switch is off and sends a request if it is on. If several windows for the same provider qualify at once, AIQuota sends just one request.

Both providers check each window for a moving reset time. Two consecutive readings at least 10 seconds apart must both show 100% remaining. The reset time must move forward by the interval between readings, within 5 seconds. A fixed reset time means the countdown is already running. AIQuota skips windows with missing reset times.

For example, if two readings 10 seconds apart both show 4 hours until reset, the reset time has moved forward by 10 seconds. This passes the timing check even for a 5-hour Codex window. The 5-hour and weekly quotas can trigger warm-ups independently.

Manual warm-ups skip these timing checks. Both manual and automatic warm-ups require fresh quota data. Codex also verifies the current account. If any quota runs out, both modes pause for that provider.

## Warm up Antigravity

Click **Local tokens** to see weekly, daily and monthly Antigravity totals. AIQuota reads only step metadata from local `~/.gemini/antigravity-cli/conversations/*.db` files and estimates weeks from the latest weekly reset. Counts span local accounts and include cache reads in input and reasoning in output. Deleted sessions and unrecognized CLI storage formats can leave gaps.

Choose **Warm Up** beside Antigravity or **Antigravity Warm-Up…** in the tray to open its own window. Select a model and reasoning effort, then click **Warm Up Now** to send one request. Each request consumes quota. Both providers use the same storage format for warm-up settings and history. Each has its own model selection and automatic switch.

**Automatic (low token usage)** prefers Gemini Helium Low. The temporary agent sets `excludeDefaultComponents: true` to omit default prompt sections and built-in tools, and `inheritCustomizations: false` to exclude inherited customizations. Recent activity shows the total tokens reported by AGY when available. Actual usage varies.

## Warm up Codex

Choose **Warm Up** on the panel or **Codex Warm-Up…** in the tray. Leave **Automatic (lightweight)** selected to let AIQuota choose both the model and reasoning effort. You can also set both manually. Changes save immediately.

**Warm Up Now** sends one request. **Each request consumes quota** and may start a new quota window. Check **Recent activity** for the latest 20 attempts for the current account and workspace. The panel becomes interactive when a warm-up is needed or running. Amber means recommended or pending. Green means automatic warm-up is enabled with no pending request.

AIQuota verifies the account and saves a reservation before sending to prevent duplicate automatic requests across restarts. An `OK` reply confirms only that the request succeeded. AIQuota checks quota again about ten seconds later to see whether a new window started.

### Isolated warm-up and token usage

Both manual and automatic warm-ups use Codex app-server to create an isolated ephemeral thread (`isolatedDynamicTools`). AIQuota leaves the base and developer instructions empty, loads no tools or execution environment, and sends only `Reply OK`. This requires a Codex CLI version that supports the experimental interface.

Automatic selection looks for Luna first, then Nano, then a Mini model that supports `low` or lower reasoning effort. If none is available, AIQuota uses the last available model in the CLI list. It selects the lowest effort the chosen model supports. The CLI does not report prices, so this cannot guarantee the lowest cost.

With `gpt-6-luna` at `low` reasoning effort, one warm-up used **13 tokens** (8 input and 5 output).

## How quota checks work

AIQuota checks at startup and when a reset is due. Use **Refresh Now** for an immediate check.

- **Live Codex readings** use the local `sessions` directory. AIQuota batches changes once per second and reads completed `token_count` events incrementally. Recent snapshots matching the active windows can update the displayed percentages. Hover over a changed percentage to see its source. A new deadline or an increase in remaining quota prompts an earlier CLI check. Warm-up and personal reset notifications rely on CLI readings.
- **Background checks** normally run once a minute for both services. When a window first shows 100% remaining with a valid reset time, AIQuota checks again once after about 10 seconds. Staying at 100% triggers no further fast checks, even if the result is inconclusive. Warm-ups still get a separate follow-up check. With multiple known accounts, only local token totals update live.

- **Codex** reads `account/rateLimits/read` from the local CLI app server. At 100%, the timer stops ticking if consecutive checks confirm a sliding reset time.
- **Antigravity** runs `agy usage --json` and converts each bucket’s `remaining_fraction` to a percentage.
- **Global reset alerts** share the personal alert settings. The first successful AIHOT check after startup is silent. New announcements, time changes or confirmations, expired notices, observed resets and public credit rollouts trigger alerts even when the panel is hidden.
- **Personal reset alerts** require an expired deadline followed by a new future deadline from the service. AIQuota groups resets from the same check and saves notification history before alerting.

## Preferences and diagnostics

The unencrypted `AIQuota.db` beside the executable stores preferences, reset notification state, the latest 20 warm-ups for each Codex account and for the local Antigravity installation, usage, hashed account identifiers, session paths and read positions. Keep it private. Exit before updating or moving the app and preserve this database. If moving the folder, disable **Run at Startup** first and enable it again at the new location. On upgrade, AIQuota renames `usage.db` to `AIQuota.db` if the new file does not exist.

On upgrade, AIQuota imports legacy `settings.json` and recoverable warm-up activity from the old log once. It keeps `settings.json.bak` after migration. Subsequent launches read settings and warm-up history from the database. `AIQuota.log` is for diagnostics only and retains recent entries when it reaches 5 MiB.
