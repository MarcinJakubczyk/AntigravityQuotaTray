# AntigravityQuotaTray 2.0

Monitor **Antigravity and OpenAI Codex** quotas, prepaid credits, and active chats from the Windows system tray. The Session Monitor shows context usage and cache lifetime. Optional Fire & Ice notifications highlight long-running requests and estimated costs.

<p align="center">
  <img src="docs/screenshot.png" alt="AntigravityQuotaTray multi-provider popup preview" width="420" />
  <img src="docs/session-popup.png" alt="Session Monitor analytics popup preview" width="420" />
</p>

<p align="center">
  <img src="docs/hud-fire-ice.png" alt="Floating Fire & Ice 3D HUD notification" width="396" />
</p>

<p align="center">
  <img src="docs/tray.png" alt="Antigravity and Codex quota icons in the system tray" />
  &nbsp;
  <img src="docs/tray-rings.png" alt="Antigravity above Codex with low weekly quota, low 5h quota, both warnings, a full reset and a single weekly limit" />
  <img src="docs/tray-number.png" alt="Quota tray icon (5h number + weekly bar)" />
</p>

<p align="center">
  <img src="docs/session-cache-ring.png" alt="Hot, warm, cooling and frozen Session Monitor rings" />
</p>

## Usage statistics

Open **Session Monitor**, expand the **⋮** menu, and select the bar chart. **Esc** or the back arrow returns to the monitor. The full-screen ranking and area map share the same top five chats and expandable remainder. Select a day to filter the week, select it again to clear the filter, or use the arrows to browse recorded reset windows. Select a chat for its activity and linked conversations.

![Weekly ranking with example data](docs/usage-ranking.png)
![Cost map and delegation with example data](docs/usage-map.png)

- **Usage** is the portion of the selected pool consumed at the last reading. A day uses the previous reading as its baseline. Hover for the timestamp. ◌ indicates incomplete coverage, including gaps over 30 minutes. Reset times come from provider snapshots and local history. Five-hour periods appear when available.
- **≈** denotes estimated shares of the entire pool. **Δ** is the provider reading minus the chat estimate. **Top 3** is the share of attributed usage. Estimates can diverge substantially from readings. The daily bars use the weekly denominator. Prepaid credits are excluded.
- Prompt costs are apportioned across timestamped events using weighted tokens. Antigravity uses a pool-specific rate when at least three matched drops totaling 5% are available in that period. Events without an Antigravity model are omitted. Work time merges overlapping prompt intervals and clips them to the selected range. Missing durations show a dash.
- The timeline compares whole chats within the selected time range. Yellow markers indicate handoffs. Independent pools are never added together. Only available local logs and quota history can be reconstructed.
- A delegation wrapper can atomically write one UTF-8 JSON file per invocation under `%LOCALAPPDATA%\AntigravityQuotaTray\links` with `Source` (Antigravity conversation ID), `Target` (Codex thread ID), `Invocation` (unique GUID) and `Time` (UTC ISO 8601). No prompt text is required. The optional local `invoke_codex.ps1` integration accepts `-SourceConversationId`. Legacy commands can match by explicit target ID or a unique initial prompt within two minutes. Prompt matches are marked probable.


## Features

- **Multi-Provider Quota Monitoring (Antigravity & OpenAI Codex)**
  - Auto-detects installed providers (`AutoDetect`, `Enabled`, or `Disabled` per provider in Settings) and supports choosing the primary tray icon quota source (`Auto`, `Antigravity Gemini`, `Antigravity Claude & GPT`, or `OpenAI Codex`).
  - **Antigravity:** polls official `agy.exe` (`/usage` and `/credits`) every **minute** by default, including when the IDE is closed. Background quota checks disable the CLI updater for that invocation to prevent it from opening Windows Terminal.
  - **Nano Banana image cooldown:** scans recent local Antigravity transcripts (modified within the last 6 hours) every 30 seconds for `image generation quota exceeded` (HTTP 429) errors. The **Nano Banana (images)** countdown row appears inside the Gemini card only while a cooldown is active and hides automatically once the reset time passes.
  - **OpenAI Codex:** reads local session logs to track active models and the quota windows reported by the current plan, including plans with a weekly limit only. New quota values become available when Codex records them in a session.
  - **Quota Popup:** independent collapsible sections for Antigravity Gemini and OpenAI Codex, with reset countdowns and usage history over `6h`, `24h`, or `7d`. Each quota line carries the last known reading into the selected range until a new reading is available. Hover over the carried line to see when that reading was taken. Each section remembers its expanded state across restarts. Click a history chart to toggle its model activity strip and legend. Hover over the miniature in the Gemini, Codex or prepaid credits header to open an interactive chart. Move onto the chart to inspect readings or change its independently saved range. When credits are spent, a [yellow deduction beside the balance](docs/prepaid-spending.png) shows the credits used over the selected range and their estimated cost. For example, the English interface shows 42 credits as approximately **$0.42**. Top-ups do not offset spending. The credits preview also shows whether AI credits are enabled.
  - The Gemini and Codex header miniatures always use a 0–100% scale for remaining quota. The prepaid credits miniature uses a zero-based scale from 0 to the peak credit balance in the selected range. Hover for the detailed history and exact readings.
  - Detailed quota charts carry the last measured value across gaps longer than 30 minutes, or longer than the configured Antigravity refresh interval plus 30 seconds if that is greater. The next reading appears as a vertical step in either direction. [View an example](docs/quota-history-gaps.png).
  - Gemini and Codex miniatures show quota resets as vertical jumps at the recorded reset time. When the reset time is unavailable, large jumps back near full quota appear at the first higher reading.
  - Hover over an Antigravity or Codex tray icon to bring its quota section into view. Each icon follows the provider it displays. The tray icons for Antigravity, Codex, and Session Monitor show no text tooltips.
  - Use the vertical ellipsis in the quota header to reveal settings, refresh, and pinning. In either popup, click outside the menu or switch away from the window to close it.
  - **Quota settings (⚙):** set the refresh interval, providers, quota tray icons, language, hover behavior, and autostart. The settings header shows the app version. [View quota settings](docs/quota-settings.png).
  - **Reading status:** opening the quota popup requests a refresh if the last poll started at least 15 seconds ago for Antigravity or 3 seconds ago for Codex. The header shows when a refresh is running. Its dot shows the primary tray source's reading status: green for current, amber for stale, red for an Antigravity read error, and gray while waiting for data. Codex readings are considered stale after 15 minutes or after a locally inferred reset. Antigravity readings are considered stale after the configured poll interval plus 30 seconds or if a reported reset has passed.
  - **Quota rings** identify Antigravity with a green circle and Codex with a blue-violet diamond. The thicker outer ring shows the week and the inner ring shows 5h. A single reported window always uses the outer ring.
  - The bright arc shows the remaining quota. Each ring uses the provider color at 40% or more, amber at 20–39% and vivid red at 1–19%. Below 40%, the gray track picks up a faint tint matching the warning. At 0%, only the red-tinted track remains. A weekly warning dims a healthy 5h arc. When Gemini exhausts its weekly quota, the 5h arc stays hidden until the weekly reset. Missing readings leave a neutral gray track.
- **Animated Session Monitor Tray Icon**
  - Optional system tray icon with 3 selectable styles: **Context fill ring**, **Context number + cache bar**, and **Recent turn cost bars**.
  - Only a uniquely matched foreground chat supplies context and cache data. On the desktop, in a new chat or without a unique match, all styles show a palm when idle and a rotating radar with an empty center during background work. Hover to inspect sessions when hover previews are enabled. [View both unfocused states at 100% scaling](docs/session-tray-idle.png).
  - With a matched chat, the center shows the running session count when another session is working. In the **Context fill ring** style, switching to an idle chat with cache time left replaces the radar with the countdown. The radar returns when the countdown ends or you leave the chat if background work continues. [See the transition](docs/session-tray-countdown.png).
  - The context fill and context number use the same colors as the session list: blue below 80,000 tokens, amber from 80,000, and rose from 100,000. Fill height tracks the latest input (including cached tokens) as a share of the session's reported context window. Only a confirmed limit can fill the ring completely. [See the same 258,400-token window at 50k, 85k, 100k, 190k and capacity](docs/session-context-ring.png). The rim animates while an agent is thinking or running tools.
  - When the foreground chat is idle, the **Context fill ring** counts down to the next estimated cache threshold. The arc restarts at each phase. Orange means hot, green means warm, a white ❆ with a countdown means cooling, and a blue ❄ without a countdown means frozen. The background activity count takes priority over the snowflake.
  - **Cache estimates** appear for contexts of at least 25,000 tokens. Open **⋮ → ⓘ** for the [phase legend and per-model thresholds](docs/session-cache.png). The table shows elapsed time from the last recorded call, grouped by provider. The three thresholds estimate when the chance of reusing at least 80% of the previous input falls below 95%, 50% and 10%. Actual reuse is reported with the next call.
  - **Local calibration** uses same-model calls 30 seconds to 4 hours apart over the last 21 days. Sample weight halves every week. The monitor also checks for sudden changes within each idle-time interval. After at least 12 prior observations, three consecutive misses within 72 hours trigger faster shortening if historical reuse was at least 90%. Extension requires six consecutive hits within 72 hours where reuse was at most 10%. A confirmed change reduces the influence of older conflicting observations across affected intervals. The sample count still includes the full history in the window. The monitor pools sparse intervals and fits a non-increasing reuse curve. With fewer than 20 samples the initial thresholds are 3:00, 4:00 and 5:30. A tilde marks thresholds with insufficient coverage, including estimates beyond the last supported interval. These times are estimates, and a frozen indicator can still be followed by a cache hit.
- **Popup controls**
  - Both popups stay within the monitor's working area as their content changes. They follow the tray anchor until dragged. If resizing moves an unpinned popup away from the pointer, it stays open briefly so the pointer can catch up.
  - Drag either popup by its header or by empty space in the window, including below the list.
  - Drag either popup past the edge of the screen and it snaps back with a small margin. If the other popup is pinned at that edge, the dragged popup stacks above it and matches its width. When there is too little space above, it looks for room beside or below the pinned popup.
  - Drag an edge or corner to resize either popup. When the windows are stacked, resizing the width of either one updates both. Each window keeps its own height. Hiding and reopening a popup restores the link when the windows are still aligned in the stacked position.
  - Left-click either tray icon to hide both stacked popups. The pin button still controls its own popup.
  - Right-click the background of either popup to unpin and hide that popup immediately.
  - Hold **Ctrl** while scrolling over either popup to zoom its text, icons, and charts. In the focused popup, **Ctrl+Plus** and **Ctrl+Minus** also zoom, and **Ctrl+0** resets the current mode to 100%. Each popup saves separate zoom levels for windowed and full-screen modes across restarts. Both the main keyboard and the numeric keypad work. [View both popups at 130%](docs/popup-zoom.png).
  - Press Esc in the focused compact quota popup to unpin and hide it.
  - The app remembers which popups are open and pinned as you use them. It restores them at startup with their saved positions, sizes, and stacking order, including after a forced restart. Hover previews open by the tray icon, clicking the icon returns the popup to its saved position, and dragging a preview pins it where you drop it.
- **Session Analytics Popup (`SessionPopupWindow`)**
  - Use the vertical ellipsis in the header to reveal settings, filters, usage details, refresh, and pinning.
  - **Starting Pool Calibrator (`QuotaCapacityCalibrator`):** translates raw token usage into a share of each available quota window using observed drops and token-weighted estimates. Codex chat and request percentages cover the active plan and quota window through the latest reading. Estimated shares across chats stay within the usage reported by Codex. Hover over a percentage for its scope and source.
  - **Model calibration** uses local quota drops over the last 21 days. At least three intervals with one known model version are required. Multiple chats using that version can contribute. Recent and larger drops carry more weight. Mixed intervals can inform the fallback pool estimate but cannot teach model rates. Evidence halves every three days and each reading contributes at most two percentage points toward the five needed for full weight. The monitor retains directly observed prompt costs. Unlogged activity and delayed updates can affect estimates.
  - **Usage details (ⓘ)** includes calibration, period totals, session token counts, and advice. The interactive chart follows the provider filter and covers 24 hours, 7 days, or 21 days. Switch between *Effective Work vs Waste*, *Models*, *Session Weight*, and *Provider Split*. The monitor excludes non-interactive `codex exec` runs from suggestions to use `/compact`.
  - **Session filters:** click the funnel to choose a provider and a time range of 5, 10, 15, or 30 minutes, 2 hours, or 24 hours. Drag an edge or corner to resize the monitor. Its manual size is saved across app restarts.
  - A beach illustration fills the empty session view. The header shows cache and model status only when the list contains a session. Select a longer time range in the filters to see older sessions. [View the empty session list](docs/session-empty.png).
  - **Archived chats:** archiving a chat in Antigravity removes it from the session list automatically. Its usage still counts toward quota history. Restoring the chat makes it eligible for the list again.
  - **Active chat:** a blue outline marks the session that matches the chat open in the foreground Antigravity or Codex app on Windows. If the chat is older than the selected time range, it temporarily appears at the top. With session details open, switching to another visible session in the monitor or changing the active chat carries over the selected Requests, Activity or Chat tab and scrolls the new session title and chart into view. It drops out when you leave it and comes back into the regular list when it has new activity. The outline stays when you move focus to the monitor through the system tray. Matching requires a unique chat title within a provider allowed by the current filter. [View the highlighted row](docs/session-foreground.png).
  - **Session Monitor settings (⚙):** open a panel alongside the session list to choose the tray icon visibility and style, configure HUD notifications, and see the app version. The quota icon's right-click menu also opens these settings, including when the Session Monitor icon is hidden. [View Session Monitor settings](docs/session-settings.png).
  - **Session list:** opens with chats collapsed. Each row shows the provider icon before the title, along with status, context size and quota share. An activity ring spins while a chat is thinking or running tools. Idle chats show the cache countdown or a snowflake once the cache has cooled. Codex forks and subagents appear as indented rows with a branch or robot icon. Recent child activity can bring an older parent into the selected time window. When the parent is archived or missing, idle forks disappear unless opened in the foreground. Running forks stay visible until they finish. Click anywhere on the row to expand or collapse per-turn fresh input, cached input and output, the 100k context marker, and individual requests.
  - **Turn charts** — Hover over the chart for a floating panel with turn details, including the reasoning effort recorded for that turn. Moving away closes it without shifting the list. [View turn details](docs/session-chart-effort.png). Click the chart (or press Enter or Space while focused) to cycle through [tokens, cost, and context with cost](docs/session-timeline.png). Each position represents one turn in chronological order. Gold bars in the cost views show estimated quota usage (weekly when available, otherwise five-hour). Blue bars show estimated prepaid spending (USD in English). Right-click either cost chart (or press Shift+Enter) to switch both between per-turn bars and cumulative lines. Hover to see the turn cost and running totals. Only available readings count toward each total. The green line always shows input context for the individual turn. Each series starts at zero and scales to its own maximum in the legend. Hover for values and time. Request costs are split by weighted token usage across eligible turns. Gray ticks below the baseline mark unavailable readings, including Codex turns outside the reported window.
  - **Quota share precision:** the session list shows up to three decimal places below 0.1%, two from 0.1% to below 1%, and one from 1% upward. Positive usage below 0.001% appears as `<0.001%`.
  - **Antigravity billing:** chats and requests that used both the subscription quota and prepaid credits show the quota share and estimated credit cost together. The chat row puts the percentage first when quota is available again. Turns attributed to prepaid credits are excluded from the estimated subscription usage.
  - **Session age:** running sessions stay fully visible. Idle rows stay fully visible for 6½ minutes after the latest session or valid cache activity, then gradually fade to 30% opacity at 30 minutes. Hover, keyboard focus, or expansion restores full opacity while you inspect a row.
  - **Opening a Codex chat:** the settings and context markers Codex can write when opening a chat or creating a side conversation do not register as work. The monitor can read the initial model and reasoning effort from the settings before the first turn.
  - **[Requests](docs/session-requests.png)** Expand a request to see the models and effort settings recorded for its steps, including switches within a request. Missing model data is marked as unknown.
  - **[Chat](docs/session-chat.png)** Read your prompts, public progress updates and answers as multiline text. Chat and Activity show newest entries first. Use **Show older** to load earlier entries in groups of 60. The available history depends on local logs. For shortened Antigravity messages the monitor checks the matching step, timestamp and author in `transcript_full.jsonl`. Chat text may contain private information. Attachments and rendered widgets are excluded.
  - **[Activity stream](docs/session-activity.png)** Follow the conversation alongside reasoning markers, tool calls, token counts and completion. Antigravity also shows recorded focus updates, task plans and tool summaries. Codex shows elapsed time for matching tool calls and results. A result means a reply arrived, regardless of success. Expand a call or result marked with a chevron for a local command preview (up to 900 characters). Program labels such as PowerShell and ADB are inferred from recorded command text. Some wrappers only expose the tool name. Common secret markers suppress the preview, but commands may still contain private data. Expand a reasoning marker to see the timestamp, available model and effort settings, and the interval to the next recorded event. That interval is not a measurement of reasoning time. Tool output and private reasoning are excluded.
  - **Session refresh** keeps the last reading for up to 15 seconds when an individual log or the entire list is temporarily unavailable. The monitor retries automatically. Filters and explicit archive flags still take effect immediately.
  - **Request times and tooltips:** each request shows its local start time. The tooltip shows the date and time, a preview of up to 200 characters, and quota usage details. [View a request tooltip](docs/session-request-tooltip.png).
  - **Request costs and badges:** quota shares are shown in amber. Without quota attribution, the row shows an abbreviated total token count in gray, with the exact total and the reason in its tooltip. The Tool loop badge explains which conditions triggered it on hover.
  - **Session context:** the context chip turns amber at 80k and rose at the 100k compaction suggestion threshold. Hover over the row or focus it with the keyboard to see input tokens, window size and percentage. If the session does not report its window, the monitor labels the reading as an estimate and caps it at 99%. Codex uses the effective window from the local model catalog when available, otherwise 258,400 tokens. Antigravity uses a provisional 524,288 tokens when its transcript omits the limit.
- **Floating 3D Fire & Ice HUD (`LiveHudToastWindow`)**
  - Every notification shows a chat bubble next to the bold session title. Hover over the title to read it in full.
  - Non-intrusive, click-through-focus (`Topmost`, `ShowActivated="False"`) notifications with 6 dark-frosted-glass 3D icons (`Assets/Hud/`), a Fire & Ice TTL countdown ring, prominent `%` quota headline, and Cost Coach tip.
  - Codex HUD notifications use weekly quota when it is available. Cost notifications show the usage for the prompt or cache reload and a separate session total when usage has been attributed.
  - Cache reminders, model-switch alerts, and long-running tool alerts are shown for interactive chats. The tool alert requires an unfinished prompt with recorded tool use. For a subagent or other non-interactive run, the HUD shows a cost receipt when a completed request uses at least 2% of the displayed quota window. The Session Monitor still shows the background run and its telemetry.
  - **Placement:** with either popup open, the HUD matches the Session Monitor width or the quota popup width when it is the only window open. It uses available space below or above the open windows, with a smaller illustration and tighter spacing when space is limited. [View the HUD above the stacked popups](docs/hud-stacked.png).
  - **State-driven dismissal:** alerts stay visible if you step away and dismiss automatically when a new prompt starts, the cache warms back up, or you click the card to jump straight to that session.
  - Cache reminders require the current prompt to have ended. If a Codex call is still waiting for a result when activity goes quiet, the session list shows **Waiting** in place of its cache timer.
  - Turn on Fire & Ice in Session Monitor settings to choose individual HUD messages. The optional Prompt finished alert reports when work on an interactive prompt ends. Warm-cache countdown, cooling cache, and likely frozen cache are separate choices, as are heavy prompt receipts, background task costs, long tool loops, and reloads without cache. The countdown on cost receipts has its own switch.
  - Turn on Heavy prompt receipt to set the minimum percentage of the displayed quota window used by one prompt. It defaults to 2%. Hover over a notification's close control and choose **Turn off this type** to save that preference immediately. [View notification actions](docs/hud-notification-actions.png).
- **Localization, Configuration & Autostart**
  - Choose **English** (default) or **Polish** in settings. The examples in this guide use the English interface and show estimated costs in USD.
  - Windows startup integration via `HKCU\Software\Microsoft\Windows\CurrentVersion\Run`.

### Full-screen monitor

![Quota and Session Monitor sharing one display with example data](docs/full-screen.png)

Each row shows a model symbol and reasoning-effort bars. Hover over them for the full model and effort reported by the session. The model background defaults to 30% opacity. In Session Monitor settings, adjust its opacity or turn it off to keep just the icons. Both choices persist across restarts. The bundled artwork is original and AI-generated. The built-in provider symbols are neutral C and A marks labeled Codex and Antigravity. The quota headers use the same provider icons.

### Session navigation

Middle-click a session row to open its Codex thread or bring the Antigravity app to the foreground.

Each session uses one line in full screen, including subagents and forks.

Session rows slide and fade in or out as the list changes, and glide into place when reordered. Expanding or collapsing a session smoothly moves the surrounding rows. The list follows the Windows animation setting in both windowed and full-screen modes.

### Display controls

Drag either popup onto the target display, then double-click any non-interactive area, including the space below the session list. You can also press F11 while the popup has focus. Drag the second popup onto that display to split it vertically, with quota on the left and sessions on the right. Hide either popup from its tray icon to give the other the entire display. Double-click the background again or press F11 or Esc to return to a compact window. Hover over a header miniature to inspect its history in full screen.

With a full-screen popup focused, press **Win+Shift+Left** or **Win+Shift+Right** to move it to another monitor. It fits the destination display and shares it with the other popup if that popup is already full-screen there.

The app remembers each pinned popup's display. While the saved display is disconnected, it opens a compact popup on the primary display and resumes full screen when the display returns. Tray toggles restore the saved placement.

Full screen shifts the content by a few pixels once per minute. After five minutes without panel interaction or session activity, the app slowly dims to 20%. Session activity or input in either panel restores brightness. This affects the app display only.

### Custom icons

In Session Monitor settings, choose **Custom icon folder**. The path is saved locally in `%LocalAppData%\AntigravityQuotaTray\settings.json`. The selected folder takes priority. With no folder selected, the app checks `ModelOverrides` beside the EXE. Reset the folder to return to this location. Missing or unreadable PNGs fall back directly to the built-in symbol. Changes are picked up while the windows are visible. Hover over a session icon to check its source.

- Providers — `codex.png`, `antigravity.png`.
- Models — `hydrogen.png`, `carbon.png`, `neon.png`, `argon.png`, `astra.png`, `sol.png`, `terra.png`, `luna.png`, `opus.png`, `sonnet.png`, `haiku.png`, `flash.png`, `pro.png`. Square PNGs work best. Models without built-in artwork use initials.

Choose the provider and **Import icon from EXE**, then select the executable and, if prompted, a folder. For Codex installations with a launcher that has no icon, select `ChatGPT.exe`. Windows extracts the first icon resource without launching the program. Confirm replacement if the PNG already exists. The new icon appears immediately.

## Requirements

- Windows 10 / 11 (x64)
- **.NET 8 Desktop Runtime** (or .NET 8+ SDK to build from source)
- One or both providers. Antigravity quota requires the official **`agy.exe`** CLI on `PATH` or in `%USERPROFILE%\.gemini\bin`, using the account configured in that CLI. Codex quota and session monitoring use local rollout logs under `CODEX_HOME` (defaults to `%USERPROFILE%\.codex`).

## Building, Testing, and Publishing

```powershell
# Run unit tests
dotnet test AntigravityQuotaTray.sln --verbosity minimal

# Publish single-file Release executable to publish\
dotnet publish AntigravityQuotaTray\AntigravityQuotaTray.csproj -c Release -r win-x64 -o publish --verbosity minimal
```

The compiled executable is written to `publish\AntigravityQuotaTray.exe`.

> **Note after moving the executable:** launch `publish\AntigravityQuotaTray.exe` from its new location. On startup, the app automatically updates the Windows autostart registry entry (`HKCU\Software\Microsoft\Windows\CurrentVersion\Run\AntigravityQuotaTray`) to point to the current `.exe` path.

### Project icon

After updating `AntigravityQuotaTray/Assets/app.ico`, run the exporter from the repository root and commit `assets/project-icon.png` alongside the ICO. The exporter uses the largest frame in the Windows icon and preserves transparency.

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File scripts/Export-ProjectIcon.ps1
```

## Project Structure

```text
AntigravityQuotaTray/
├── AntigravityQuotaTray.sln
├── AntigravityQuotaTray/
│   ├── AntigravityQuotaTray.csproj
│   ├── Assets/
│   │   ├── app.ico                     # Multi-resolution application icon
│   │   └── Hud/                        # 6 dark-glass 3D PNG assets embedded as WPF Resources
│   ├── App.xaml / App.xaml.cs          # Single-instance Mutex, lifecycle, polling & HUD coordination
│   ├── Models/
│   │   ├── QuotaModels.cs              # Multi-provider quota, history, and AppSettings models
│   │   ├── ModelActivityModels.cs      # Active model detection & formatting
│   │   └── SessionTelemetryModels.cs   # Session turns, receipts, cache warmth, and Cost Coach models
│   ├── Services/
│   │   ├── AgyQuotaFetcher.cs          # Official agy.exe runner and JSON parser
│   │   ├── CodexQuotaFetcher.cs        # Local ~/.codex/sessions JSONL quota & model reader
│   │   ├── SessionMonitorService.cs    # Live Antigravity + Codex session telemetry watcher
│   │   ├── QuotaCapacityCalibrator.cs  # Calibrates 100% 5h & weekly token pools from quota drops
│   │   ├── WasteBreakdownCalculator.cs # Computes waste categories & provider/model splits
│   │   ├── SessionCostAdvisor.cs       # Generates actionable Cost Coach advice
│   │   ├── LiveHudStateController.cs   # Priority & State-Driven Dismissal state machine for HUD
│   │   ├── HistoryStore.cs             # history.jsonl persistence with 30-day retention
│   │   ├── SettingsStore.cs            # settings.json persistence
│   │   ├── AppStrings.cs               # English and Polish localization
│   │   ├── AppLogger.cs                # Rotating file logger (app.log, 2 MB cap)
│   │   └── AutostartManager.cs         # HKCU\...\Run registry manager
│   ├── Tray/
│   │   ├── TrayManager.cs              # Quota tray icon, hover/click controller, dark menu
│   │   ├── SessionTrayManager.cs       # Animated session monitor tray icon
│   │   ├── SessionTrayIconRenderer.cs  # 3 animated tray icon styles
│   │   ├── TrayPopupController.cs      # Shared hover/pin coordinator across both popups
│   │   └── PopupPlacementHelper.cs     # Per-monitor DPI-aware popup positioning
│   └── UI/
│       ├── PopupWindow.xaml / .cs      # Dual-section Multi-Provider quota popup & settings
│       ├── SessionPopupWindow.xaml/.cs # Session analytics popup with Smart Accordion & receipts
│       ├── WasteBreakdownChartControl.cs # Vector interactive Donut chart
│       ├── SessionTimelineChartControl.cs # Turn tokens, cost and combined chart
│       ├── LiveHudToastWindow.xaml/.cs # Floating 3D Fire & Ice HUD toast window
│       ├── HistoryChartControl.cs      # Vector quota usage history chart
│       └── CreditsChartControl.cs      # Prepaid credits burn-down chart
├── AntigravityQuotaTray.Tests/         # xUnit test suite (100+ tests)
└── publish/                            # Git-ignored single-file publish output
```

## App Data & Windows Registry

The tray app reads the provider data on the local machine and stores its own settings, history, and diagnostics in the current Windows user's profile. Antigravity quota queries use the provider's CLI. Codex quota reads use local logs.

- **Configuration**: `%LocalAppData%\AntigravityQuotaTray\settings.json`
- **Reading history**: `%LocalAppData%\AntigravityQuotaTray\history.jsonl` (30-day retention)
- **Diagnostic logs**: `%LocalAppData%\AntigravityQuotaTray\app.log` (2 MB rotation)
- **Windows autostart**: `HKCU\Software\Microsoft\Windows\CurrentVersion\Run` → `AntigravityQuotaTray`
