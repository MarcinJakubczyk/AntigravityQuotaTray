# Zrobione zadania (Archiwum) — AntigravityQuotaTray

> Archiwum ukończonych zadań przeniesionych z [BACKLOG.md](BACKLOG.md). Najnowsze wpisy znajdują się na górze listy.

## Zrobione

- **B-03** (`2026-11-27`) Druga animowana ikona Monitora Sesji w System Tray (`SessionTrayManager`, `SessionTrayIconRenderer`, `SessionTrayState` — 3 style „Ogień i Lód”), współdzielone pozycjonowanie okien (`PopupPlacementHelper`, `TrayPopupController`, `DarkMenuRenderer`) oraz `app.manifest` + testy jednostkowe (`SessionTrayTests.cs`) — [specyfikacja](backlog/B-03-animated-session-tray-icon.md)
- **B-02** (`2026-11-27`) Silnik telemetrii sesji na żywo (`SessionMonitorService`, `AntigravityTranscriptReader`, `CodexRolloutReader`, `SessionDelegationMatcher`), Kalibrator Puli Startowej (`QuotaCapacityCalibrator`), kalkulator strat (`WasteBreakdownCalculator`), rachunki zapytań i Cost Coach (`SessionCostAdvisor`) + testy jednostkowe — [specyfikacja](backlog/B-02-session-telemetry-engine-and-calibrator.md)
- **B-01** (`2026-11-27`) Higiena pollingu (5 min, 90s hover cooldown, pauza gdy IDE zamknięte), lokalny odczyt limitów i aktywności OpenAI Codex (`CodexQuotaFetcher.cs`), kompatybilna historia Multi-Provider oraz niezależne sekcje dostawców z osobnymi wykresami w `PopupWindow` i ustawieniach traya — [specyfikacja](backlog/B-01-multi-provider-quota-sections-and-polling.md)
