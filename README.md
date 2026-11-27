# AntigravityQuotaTray

A lightweight, native Windows system tray application (**.NET 8 WPF + System Tray**) for monitoring **Multi-Provider AI quotas** (**Antigravity** & **OpenAI Codex**), prepaid AI credits, live session telemetry, Prompt Cache TTL, and floating **Fire & Ice** 3D HUD notifications in real time.

<p align="center">
  <img src="docs/screenshot.png" alt="AntigravityQuotaTray multi-provider popup preview" width="420" />
  <img src="docs/session-popup.png" alt="Session Monitor analytics popup preview" width="420" />
</p>

<p align="center">
  <img src="docs/hud-fire-ice.png" alt="Floating Fire & Ice 3D HUD notification" width="396" />
</p>

<p align="center">
  <img src="docs/tray.png" alt="System tray icons" />
  &nbsp;
  <img src="docs/tray-number.png" alt="Quota tray icon (5h number + weekly bar)" />
</p>

## Features

- **Multi-Provider Quota Monitoring (Antigravity & OpenAI Codex)**
  - Auto-detects installed providers (`AutoDetect`, `Enabled`, or `Disabled` per provider in Settings) and supports choosing the primary tray icon quota source (`Auto`, `Antigravity Gemini`, `Antigravity Claude & GPT`, or `OpenAI Codex`).
  - **Antigravity:** polls official `agy.exe` (`/usage` and `/credits`), defaults to **5-minute** polling with a **90-second** hover cooldown, and optionally pauses automatic polling when the Antigravity IDE is closed (manual refresh always bypasses the pause).
  - **OpenAI Codex:** reads local `~/.codex/sessions/**/*.jsonl` rollout logs passively with zero CLI overhead to track 5h/weekly quotas and active models.
  - **Dual-Section Dark Popup (`PopupWindow`):** independent collapsible sections for Antigravity and OpenAI Codex, each with its own progress bars, local reset countdowns, vector usage history chart (`6h` / `24h` / `7d`), model breakdown overlay, and conditional Prepaid Credits burn-down chart.
- **Animated Session Monitor Tray Icon ("Fire & Ice")**
  - Optional second system tray icon with 3 selectable styles: **Fire & Ice ring**, **Context number + cache bar**, and **Recent turn cost bars**.
  - Animates smoothly when an agent is thinking or running tools (`⚡`), shifts from warm amber fire (`🔥`) to icy blue (`❄️`) as the 5-minute Prompt Cache cools down, and stays completely static in idle (0% CPU).
  - Shared `TrayPopupCoordinator` ensures hover/click popups never overlap unpinned windows while respecting pinned windows.
- **Session Analytics Popup (`SessionPopupWindow`)**
  - **Starting Pool Calibrator (`QuotaCapacityCalibrator`):** translates raw token usage into intuitive `% of 5h / Weekly quota` calibrated from real quota drops.
  - **Interactive Donut Waste Breakdown (`WasteBreakdownChartControl`):** switchable `[24h] | [7d] | [21d]` ranges and views (*Effective Work vs Waste*, *Models*, *Session Weight*, and *Provider Split*).
  - **Smart Accordion:** auto-expands the active/latest session with a 5-min Fire & Ice TTL bar, 4 KPI tiles (tokens + `%` quota), vector **Turn Timeline & Context Growth** chart (`SessionTimelineChartControl`), per-prompt **UserPromptReceipt** receipts, and actionable **Cost Coach** advice.
- **Floating 3D Fire & Ice HUD (`LiveHudToastWindow`)**
  - Non-intrusive, click-through-focus (`Topmost`, `ShowActivated="False"`) notifications with 6 dark-frosted-glass 3D icons (`Assets/Hud/`), an `82×82 px` Fire & Ice TTL countdown ring, prominent `%` quota headline, and Cost Coach tip.
  - **State-Driven Dismissal:** no blind short timer — alerts stay visible if you step away and dismiss automatically the moment a new prompt starts, cache warms back up, you click the card (jumping straight to that session in `SessionPopupWindow`), or open the Session Monitor.
  - Configurable in Settings (`Floating Fire & Ice HUD notifications` and `Show 5-min cache TTL countdown on HUD`).
- **Localization, Configuration & Autostart**
  - Built-in language switcher: **English** *(default)* and **Polish**.
  - Windows startup integration via `HKCU\Software\Microsoft\Windows\CurrentVersion\Run`.

## Requirements

- Windows 10 / 11 (x64)
- **.NET 8 Desktop Runtime** (or .NET 8+ SDK to build from source)
- Official **`agy.exe`** CLI (for Antigravity) and/or **OpenAI Codex CLI** session logs in `%USERPROFILE%\.codex\sessions`

## Building, Testing, and Publishing

```powershell
# Run unit tests
dotnet test AntigravityQuotaTray.sln --verbosity minimal

# Publish single-file Release executable to publish\
dotnet publish AntigravityQuotaTray\AntigravityQuotaTray.csproj -c Release -r win-x64 -o publish --verbosity minimal
```

The compiled executable is written to `publish\AntigravityQuotaTray.exe`.

> **Note after moving the executable:** launch `publish\AntigravityQuotaTray.exe` from its new location. On startup, the app automatically updates the Windows autostart registry entry (`HKCU\Software\Microsoft\Windows\CurrentVersion\Run\AntigravityQuotaTray`) to point to the current `.exe` path.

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
│   │   ├── SessionTrayManager.cs       # Animated Fire & Ice session monitor tray icon
│   │   ├── SessionTrayIconRenderer.cs  # 3 animated tray icon styles
│   │   ├── TrayPopupController.cs      # Shared hover/pin coordinator across both popups
│   │   └── PopupPlacementHelper.cs     # Per-monitor DPI-aware popup positioning
│   └── UI/
│       ├── PopupWindow.xaml / .cs      # Dual-section Multi-Provider quota popup & settings
│       ├── SessionPopupWindow.xaml/.cs # Session analytics popup with Smart Accordion & receipts
│       ├── WasteBreakdownChartControl.cs # Vector interactive Donut chart
│       ├── SessionTimelineChartControl.cs # Vector turn cost & context growth chart
│       ├── LiveHudToastWindow.xaml/.cs # Floating 3D Fire & Ice HUD toast window
│       ├── HistoryChartControl.cs      # Vector quota usage history chart
│       └── CreditsChartControl.cs      # Prepaid credits burn-down chart
├── AntigravityQuotaTray.Tests/         # xUnit test suite (100+ tests)
└── publish/                            # Git-ignored single-file publish output
```

## App Data & Windows Registry

- **Configuration**: `%LocalAppData%\AntigravityQuotaTray\settings.json`
- **Reading history**: `%LocalAppData%\AntigravityQuotaTray\history.jsonl` (30-day retention)
- **Diagnostic logs**: `%LocalAppData%\AntigravityQuotaTray\app.log` (2 MB rotation)
- **Windows autostart**: `HKCU\Software\Microsoft\Windows\CurrentVersion\Run` → `AntigravityQuotaTray`
