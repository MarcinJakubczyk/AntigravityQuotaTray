# B-01 — Monitor Sesji, Kalibrator Limitów (%) i HUD „Ogień i Lód” (Multi-Provider: Antigravity + Codex)

- **Status:** `Do zrobienia`
- **Obszar:** `Models/`, `Services/`, `Tray/`, `UI/`, `Assets/Hud/`, `AntigravityQuotaTray.Tests/`, `docs/`
- **Data utworzenia:** `2026-11-27`

---

## 1. Cel zadania

Rozbudowa aplikacji `AntigravityQuotaTray` (w ramach **tego samego procesu `.exe`**) o kompletny, w **100% lokalny** (zero ukrytej inferencji, zero dodatkowych zapytań sieciowych w monitorze sesji, zero pobierania tokenów OAuth) system monitorowania sesji i optymalizacji kosztów zapytań:
- drugą, animowaną ikonę w System Tray oraz drugie ciemne okno `SessionPopupWindow` (otwierane na hover i klik, z przypinaniem i przeciąganiem),
- automatyczną kalibrację pojemności `100%` limitu 5h i tygodniowego w tokenach ważonych oraz przeliczanie wszystkich wartości na **`%` limitu**,
- przekrojowy wykres pierścieniowy strat (`Donut Chart`), wykres przebiegu tur w sesji, rachunki za pojedyncze zapytania (`Post-Factum Query Receipts`) oraz silnik porad na żywo (`Cost Coach`),
- pływający HUD powiadomień **„Ogień i Lód”** z wygenerowanymi szklanymi grafikami 3D, odliczaniem 5-minutowego TTL Prompt Cache oraz auto-znikaniem sterowanym aktualnością stanu,
- architekturę **Multi-Provider (`Antigravity` + `OpenAI Codex`)** śledzącą oba źródła oraz oszczędności z delegacji `Antigravity → Codex`,
- poprawki higieny pollingu `agy.exe` wykryte podczas audytu bezpieczeństwa.

---

## 2. Kontekst techniczny i stan obecny

- Obecna aplikacja ([App.xaml.cs](../../AntigravityQuotaTray/App.xaml.cs), [TrayManager.cs](../../AntigravityQuotaTray/Tray/TrayManager.cs), [PopupWindow.xaml](../../AntigravityQuotaTray/UI/PopupWindow.xaml)) obsługuje pojedynczą ikonę zasobnika i okno limitów odpytujące `agy.exe -p "/usage"` i `"/credits"` ([AgyQuotaFetcher.cs](../../AntigravityQuotaTray/Services/AgyQuotaFetcher.cs)) oraz lekki licznik aktywności modeli z `transcript.jsonl` ([ModelActivityTracker.cs](../../AntigravityQuotaTray/Services/ModelActivityTracker.cs)).
- **Źródła danych lokalnych Antigravity (potwierdzone na żywo):**
  - `%USERPROFILE%\.gemini\antigravity\brain\<id>\.system_generated\logs\transcript.jsonl` — kroki `USER_INPUT`, `PLANNER_RESPONSE` (`model`, `input_tokens`, `cache_read_tokens`, `output_tokens`, `thinking`, `tool_calls`), `GENERIC`.
  - `%USERPROFILE%\.gemini\antigravity\brain\<id>\.system_generated\logs\chunks\transcript_full` — aktualizacje strumieniowe w trakcie generowania.
  - `%USERPROFILE%\.gemini\antigravity\annotations\<id>.pbtxt` — lekkie (~100 B) pliki z czytelnymi tytułami rozmów UTF-8 (`title:"..."`); dla zupełnie nowych sesji fallbackiem jest oczyszczona pierwsza linia `USER_INPUT` (bez tagów `<USER_REQUEST>`).
  - Pliki stanu Antigravity (`antigravity_state.pbtxt` / `config.json`) — wykrywanie zmiany wybranego modelu przy otwartej ciężkiej sesji.
  - `%LOCALAPPDATA%\AntigravityQuotaTray\history.jsonl` — historia ułamków `%` limitów z `HistoryStore`.
- **Źródła danych lokalnych OpenAI Codex:**
  - `%USERPROFILE%\.codex\sessions\YYYY\MM\DD\rollout-*.jsonl` — zdarzenia `token_count` zawierające tokeny tury (`input_tokens`, `cached_input_tokens`, `output_tokens`, `reasoning_output_tokens`) oraz stan obu okien subskrypcji (`rate_limits.primary.used_percent` + `resets_at` dla 5h oraz `rate_limits.secondary.used_percent` + `resets_at` dla tygodnia).
- **Wykryte luki w higienie pollingu (`AgyQuotaFetcher` / `App` / `SettingsStore`):**
  - Domyślny interwał `PollIntervalMinutes` wynosi `1 min` (zamiast zalecanych `5 min`), `AutoRefreshCooldown` na otwarciu popupa wynosi tylko `15 s` (zamiast `90 s`), polling nie wstrzymuje się przy zamkniętym Antigravity, a równoległe zadania `usageTask` i `creditsTask` w `AgyQuotaFetcher.cs` nie współdzielą jednego `CancellationTokenSource`.
- **Bezpieczeństwo GDI w animacji Tray:**
  - Każda wygenerowana ikona z `Bitmap.GetHicon()` wymaga `NativeMethods.DestroyIcon(hIcon)` po sklonowaniu `Icon`, a animacja (~8.3 FPS / `120 ms`) może działać wyłącznie w stanie `IsRunning == true` na pre-renderowanym buforze 12 klatek (`0% CPU` i `0` alokacji GDI w spoczynku).

---

## 3. Zakres zmian / Plan wdrożenia

Zadanie zostało podzielone na **5 logicznych etapów**, które można realizować i weryfikować przyrostowo:

### Etap 1: Higiena pollingu z audytu i rozszerzenie `AppSettings`
1. **[MODIFY] `AntigravityQuotaTray/Models/QuotaModels.cs` oraz `Services/SettingsStore.cs`:**
   - Zmiana domyślnego `PollIntervalMinutes = 5` (z zachowaniem walidacji zakresu).
   - Dodanie ustawień:
     - `PausePollingWhenAntigravityClosed { get; set; } = true`,
     - `ShowSessionMonitorIcon { get; set; } = true`,
     - `SessionIconStyle { get; set; } = SessionIconStyle.ContextFireIceRing`,
     - `SessionWindowMinutes { get; set; } = 30` (`30`, `120`, `1440`),
     - `EnableLiveHudNotifications { get; set; } = true`,
     - `ShowCacheTtlHudCountdown { get; set; } = true`,
     - `CacheTtlSeconds { get; set; } = 300`,
     - `CodexIntegrationMode { get; set; } = CodexIntegrationMode.AutoDetect` (`AutoDetect`, `AlwaysOn`, `Off`).
2. **[MODIFY] `AntigravityQuotaTray/Services/AgyQuotaFetcher.cs` oraz `App.xaml.cs`:**
   - Spięcie równoległych wywołań `usageTask` i `creditsTask` wspólnym `CancellationTokenSource`.
   - Zwiększenie `AutoRefreshCooldown` do `90 s`.
   - Pomijanie automatycznego odpytywania `agy.exe` w tle, gdy `PausePollingWhenAntigravityClosed == true` i nie działa proces Antigravity (ręczny przycisk `[↻]` działa zawsze).

### Etap 2: Modele telemetrii, Kalibrator Puli Startowej (%), Multi-Provider Codex i Cost Coach
1. **[NEW] `AntigravityQuotaTray/Models/SessionTelemetryModels.cs`:**
   - `AiProvider`: `Antigravity`, `Codex`.
   - `SessionRunState`: `Idle`, `Thinking` (po `USER_INPUT` lub `GENERIC`), `RunningTools` (po `PLANNER_RESPONSE` z niepustym `tool_calls`).
   - `CacheWarmthState`: `Hot` (`0..4 min`), `Cooling` (`4..5,5 min`), `Cold` (`> 5,5 min` lub po zmianie modelu).
   - `QuotaCapacityEstimate`:
     - `Estimated5hPoolWeightedTokens` (inicjalizacja bazą `11.4M`, kalibracja z `history.jsonl`),
     - `EstimatedWeeklyPoolWeightedTokens` (baza `43.3M`, wyliczanie `FiveHourWindowsPerWeek`, np. `~3,8×` okna 5h),
     - metody `Estimate5hPercent(double weightedTokens, string familyKey)` oraz `EstimateWeeklyPercent(...)` uwzględniające mnożnik kosztu rodziny modelu (`Carbon` / `Hydrogen xHigh/High` / `Opus` vs `Neon` / `Argon` / `Flash`).
   - `SessionTurn`: `StepIndex`, `TimestampUtc`, `Provider`, `RawModel`, `FamilyKey`, `ModelDisplayName`, `InputTokens`, `CacheReadTokens`, `OutputTokens`, `ThinkingChars`, `ContextTokens`, `WeightedCost`, `Estimated5hPercent`, `CacheHitRatio`, `IsModelSwitchCacheBust`, `IsIdleCacheBust`, `IdleGapMinutes`, `ToolNames`.
   - `UserPromptReceipt` (rachunek pojedynczego zapytania): `PromptIndex`, `Provider`, `StartUtc`, `EndUtc`, `PromptPreview`, `StepCount`, `ToolCallCount`, `ModelsUsed`, `FreshInputTokens`, `CacheReadTokens`, `OutputTokens`, `WeightedCost`, `Quota5hDeltaPercent` (zaobserwowany spadek z `history.jsonl` w oknie `[StartUtc, EndUtc + 65s]` lub skalibrowany szacunek ułamkowy), `QuotaWeeklyDeltaPercent`, `ShareOfSessionPercent`, powiązane statystyki delegacji `Codex` oraz `CostDrivers` (`ColdCacheAfterIdle`, `ModelSwitchCacheBust`, `HeavyContextOver100k`, `LongToolLoop`, `HighThinkingOutput`, `WarmCacheOptimal`, `CodexDelegationSaved`).
   - `ConversationSession`: pełne metadane (`ConversationId`, `Provider`, `Title`, `IsTitleFromAnnotation`, `StartUtc`, `LastActivityUtc`, `RunState`, `ActiveToolSummary`), stan cache (`CacheState`, `CacheRemainingTtl`, `NextTurnReloadTokensIfCold`, `NextTurnColdPenalty5hPercent`), zagregowane tokeny i `%` (`TotalEstimated5hPercent`, `TotalEstimatedWeeklyPercent`, `OverallCacheHitRatio`, `EstimatedSaved5hPercentByCache`), kolekcje `Turns`, `Prompts`, `Advices`.
   - `SessionIconStyle`: `ContextFireIceRing` *(domyślny)*, `ContextNumberWithCacheBar`, `TokenSparkBars`.
2. **[NEW] `AntigravityQuotaTray/Services/QuotaCapacityCalibrator.cs`:**
   - Korelacja historycznych spadków `Gemini 5h` i `Gemini Weekly` z `history.jsonl` (z pominięciem skoków w górę przy resetach) względem sumy tokenów ważonych z `transcript.jsonl` z ostatnich 7–30 dni.
   - Wyliczanie wag dla ciężkich i lekkich rodzin modeli oraz generowanie czytelnego opisu punktu odniesienia (*„Ile mam na starcie limitu?”*).
3. **[NEW] `AntigravityQuotaTray/Services/CodexRolloutParser.cs` oraz `Services/SessionMonitorService.cs`:**
   - Inkrementalny czytnik po offsetach bajtowych (`LastByteOffset`, `LastWriteTimeUtc`, `< 1 ms` przy dopisaniu linii) dla `transcript.jsonl` oraz `rollout-*.jsonl`.
   - Parser `annotations\<id>.pbtxt` (obsługa UTF-8 i escape protobuf-text) + fallback do pierwszego `USER_INPUT`.
   - `FileSystemWatcher` z debouncingiem `250 ms` na `transcript.jsonl`, `chunks\transcript_full`, `antigravity_state.pbtxt` oraz `~/.codex/sessions`, ze strażnikiem wygaszania aktywności po `3 min` braku zmian.
   - Śledzenie zegara `CacheTtl` na żywo dla sesji z `ContextTokens >= 25_000` oraz wiązanie delegacji `Antigravity → Codex` (gdy `run_command` wywołuje `codex`).
   - Filtrowanie sesji wg okna `30m / 2h / 24h` (najpierw `W toku`, potem wg `LastActivityUtc`) z automatycznym fallbackiem do 3 ostatnich sesji i adnotacją informacyjną, gdy wybrane okno `30m` jest puste.
4. **[NEW] `AntigravityQuotaTray/Services/WasteBreakdownCalculator.cs` oraz `Services/SessionCostAdvisor.cs`:**
   - Kalkulator strat dla zakresów `24h / 7d / 21d` (rozbicie budżetu na: brak `/compact >80k`, zmiany modeli, zimny cache `>5m`, długie pętle / `xHigh >15 kroków`, optymalną pracę; przekrój wg modeli; przekrój wg wagi sesji `<50k / 50–100k / 100–250k / >250k`; podział `Antigravity vs Codex`).
   - Deterministyczny silnik reguł `SessionCostAdvisor` generujący porady i zdarzenia HUD (zawsze z tokenami **oraz `%` limitu 5h/Tyg.**): odliczanie 5-min TTL (`Hot → Cooling → Cold`), `CacheBustOnModelSwitch`, `HeavyToolLoop` (progi `20 / 40 / 75` kroków w toku oraz podsumowanie `>= 6` kroków na drogim modelu), ciężki rachunek po zapytaniu (`>= 2,5%` limitu 5h), `HeavyContext` (`>= 90k–100k`), `HighOutputSpike`, `OptimalCacheFlow`.

### Etap 3: Druga animowana ikona w System Tray i współdzielone pozycjonowanie okien
1. **[NEW / REFACTOR] `AntigravityQuotaTray/Tray/PopupPlacementHelper.cs` (oraz aktualizacja `TrayManager.cs`):**
   - Wydzielenie wspólnej logiki pozycjonowania przy kursorze/pasku zadań z obsługą DPI i wielu monitorów oraz wspólnego `DarkMenuRenderer`.
   - Wzajemne wykluczanie nieprzypiętych okien (otwarcie nieprzypiętego `SessionPopupWindow` chowa nieprzypięte `PopupWindow` i odwrotnie).
2. **[NEW] `AntigravityQuotaTray/Tray/SessionTrayIconRenderer.cs` oraz `Tray/SessionTrayManager.cs`:**
   - Renderowanie `32×32` (`Format32bppArgb`, pełny anti-aliasing, bezpieczne `DestroyIcon`) dla 3 stylów:
     1. `ContextFireIceRing` (pierścień Ognia/Lodu wokół rozmiaru kontekstu `48k`/`166k`; w toku płynna kometa ~8.3 FPS w kolorze aktywnego modelu/dostawcy skalowana przepływem tokenów; w spoczynku topnienie z ognistego bursztynu w lodowy błękit z kryształowym akcentem po zamarznięciu cache),
     2. `ContextNumberWithCacheBar` (rozmiar kontekstu u góry + dwukolorowy pasek `Cache Hit %` na dole + animowana obwódka w toku),
     3. `TokenSparkBars` (5 mikro-słupków ostatnich 5 tur z pulsowaniem w trakcie zapytania).
   - Bufor 12 pre-renderowanych klatek `Icon` aktywny wyłącznie w trakcie zapytania (`DispatcherTimer` `120 ms`), zatrzymywany i zwalniany natychmiast po przejściu w `Idle`.
   - Menu kontekstowe prawokliku: *Odśwież sesje*, *Pokaż / Ukryj okno sesji*, *Otwórz okno Quoty*, *Ukryj tę ikonę w trayu*, *Zamknij aplikację*.

### Etap 4: Okno `SessionPopupWindow`, wykresy wektorowe i integracja Multi-Provider w UI
1. **[NEW] `AntigravityQuotaTray/UI/WasteBreakdownChartControl.cs` oraz `UI/SessionTimelineChartControl.cs`:**
   - Lekkie wektorowe kontrolki `FrameworkElement` (`DrawingContext`, zamrożone `Pen`/`Brush`):
     - `WasteBreakdownChartControl`: interaktywny wykres pierścieniowy Donut z wskaźnikiem centralnym (np. `% do uratowania`), legendą w `% udziału` i `% limitu 5h/Tyg.`, dymkiem hover oraz przełączaniem przekrojów (`Efektywna praca vs Straty`, `Modele`, `Waga sesji`, `Antigravity vs Codex`).
     - `SessionTimelineChartControl`: wykres kroków sesji przełączany kliknięciem między *Trybem 1: Koszt kolejnych tur w `% limitu 5h` i tokenach (`Cache Read` vs `Świeży Input` + znaczniki `💥` reloadu + linia `Output` + pasek koloru modelu)* a *Trybem 2: Schodkowy wzrost kontekstu z linią progu `/compact` (`100k`)*, z interaktywnym kursorem i szczegółowym dymkiem kroku.
2. **[NEW] `AntigravityQuotaTray/UI/SessionPopupWindow.xaml` i `.xaml.cs`:**
   - Ciemna stylistyka spójna z `PopupWindow.xaml` (`#18181B` / `#202026`, `Width="436"`):
     - przeciągany nagłówek ze statusem na żywo, `[↻]` i `[📌]`,
     - belka Puli Startowej (*„100% limitu 5h ≈ ... · 100% Tydzień ≈ ...”*) z tooltipem przeliczników per model,
     - karta `WasteBreakdownChartControl` (`[24h] | [7d] | [21d]`),
     - przełącznik dostawcy `[Wszystkie | Antigravity | Codex]` (widoczny automatycznie, gdy Codex jest aktywny) oraz zakres sesji `[30m | 2h | 24h]`,
     - lista **Smart Accordion** (pierwsza aktywna/najnowsza sesja domyślnie rozwinięta; nagłówki ze statusem `⚡ / 🔥 / ❄️`, tytułem, modelem, kontekstem i kosztem w `% 5h`; wnętrze z paskiem 5-min TTL Ogień/Lód, 4 kafelkami KPI, wykresem `SessionTimelineChartControl`, listą rachunków `UserPromptReceipt` oraz kartami `Cost Coach`).
3. **[MODIFY] `AntigravityQuotaTray/UI/PopupWindow.xaml`, `.xaml.cs` oraz `Services/AppStrings.cs`:**
   - Opcjonalna karta limitów **`OpenAI Codex`** (5h + Tygodniowy + odliczanie resetu) wyświetlana w głównym oknie Quoty, gdy Codex jest aktywny (zero pustych zakładek przy braku `~/.codex` w trybie `AutoDetect`).
   - Kontrolki Ustawień dla drugiej ikony, stylu ikony, powiadomień HUD, odliczania 5-min TTL, wstrzymywania pollingu oraz trybu Codex + pełna lokalizacja PL/EN w `AppStrings.cs`.

### Etap 5: Pływający HUD 3D „Ogień i Lód”, testy, publikacja i dokumentacja
1. **[NEW] Grafiki 3D w `AntigravityQuotaTray/Assets/Hud/` (wygenerowane przez subagenta `image-generator`):**
   - Spójna seria *dark frosted glass + volumetric glow*:
     1. `hud-cache-fire.png` (gorący cache 0–4 min),
     2. `hud-cache-transition.png` (przejście pół-ogień / pół-szron — ostatnia minuta TTL),
     3. `hud-cache-frost.png` (zamarznięty cache — lodowy kryształ/śnieżynka),
     4. `hud-cache-bust.png` (pękający szklany pryzmat — zmiana modelu / reload bez cache),
     5. `hud-loop-vortex.png` (świetlny wir — długa pętla narzędziowa w toku),
     6. `hud-query-receipt.png` (szklana kapsuła energii — rachunek po ciężkim zapytaniu).
2. **[NEW] `AntigravityQuotaTray/UI/LiveHudToastWindow.xaml`, `.xaml.cs` oraz `Services/LiveHudStateController.cs`:**
   - Bezramkowe okno `Topmost="True"`, `ShowActivated="False"` nad zasobnikiem systemowym (z zachowaniem odstępu od otwartych popupów).
   - Po lewej duży moduł wizualny (`76×76`–`84×84 px`) z grafiką 3D i wektorowym pierścieniem postępu `Fire & Ice Ring` + zegarem TTL; po prawej nagłówek z **`%` limitu na pierwszym planie**, 1-zdaniowe wyjaśnienie i wyróżniona krótka **Rada**.
   - **Auto-znikanie stanowe (`State-Driven Dismissal`):** brak ślepego timera sekundowego; płynne wygaszenie (`180 ms`) następuje przy zmianie stanu sesji (wysłanie nowego promptu, ponowne rozgrzanie cache, zastąpienie nowszym zdarzeniem, przełączenie aktywnej rozmowy) lub po interakcji użytkownika (klik w HUD otwiera sesję, klik w `×` lub otwarcie okna sesji z traya zamyka dymek).
3. **[MODIFY] `AntigravityQuotaTray/App.xaml.cs`:**
   - Pełne spięcie cyklu życia wszystkich serwisów, drugiej ikony, `SessionPopupWindow` oraz `LiveHudToastWindow` z dynamicznym włączaniem/wyłączaniem opcji z Ustawień bez restartu procesu.

---

## 4. Kryteria akceptacji i weryfikacja

- [ ] **Zero ukrytej inferencji i zero wycieków zasobów:** monitor sesji, kalibrator `%`, obsługa Codexa i HUD korzystają wyłącznie z lokalnych plików na dysku; timer animacji traya zatrzymuje się całkowicie w stanie `Idle` i zwalnia uchwyty GDI (`DestroyIcon`).
- [ ] **Poprawki higieny pollingu:** domyślny interwał wynosi `5 min`, cooldown hovera `90 s`, `AgyQuotaFetcher` współdzieli `CancellationTokenSource`, a automatyczny polling wstrzymuje się przy zamkniętym Antigravity (gdy opcja jest aktywna).
- [ ] **Kalibracja `%` i analityka sesji:** w oknie `SessionPopupWindow` widoczna jest belka Puli Startowej (`100%` 5h i Tyg.), wykres pierścieniowy strat (`WasteBreakdownChartControl`), lista sesji Smart Accordion (z fallbackiem przy pustym oknie `30m`), wektorowy wykres tur (`SessionTimelineChartControl`), rachunki `UserPromptReceipt` oraz porady `Cost Coach` zawierające zarówno tokeny, jak i `%` limitu.
- [ ] **Pływający HUD 3D „Ogień i Lód”:** wyświetla dedykowane szklane grafiki 3D z pierścieniem 5-min TTL bez kradzieży fokusu (`ShowActivated="False"`) i znika zgodnie z logiką stanową (`LiveHudStateController`).
- [ ] **Architektura Multi-Provider (`Antigravity` + `Codex`):** przy braku `~/.codex` w trybie `AutoDetect` interfejs nie pokazuje pustych sekcji; dla danych testowych / aktywnego `~/.codex` poprawnie parsuje `rollout-*.jsonl` (`token_count` + `rate_limits`) oraz linkuje delegacje `Antigravity → Codex`.
- [ ] **Testy jednostkowe (`xUnit` w `AntigravityQuotaTray.Tests/QuotaAppTests.cs`):** przechodzą testy dla `QuotaCapacityCalibrator`, `WasteBreakdownCalculator`, `UserPromptReceipt`, maszyny stanów `SessionRunState` + `CacheWarmthState`, `LiveHudStateController`, parsera `annotations/*.pbtxt`, `CodexRolloutParser`, `SessionCostAdvisor` oraz `SessionTrayIconRenderer` (`dotnet test AntigravityQuotaTray.sln --verbosity minimal`).
- [ ] **Publikacja i dokumentacja (zgodnie z regułami repozytorium):** opublikowany build Release w `publish\AntigravityQuotaTray.exe`, zrestartowany proces w tle oraz zaktualizowane zrzuty ekranu w `docs/` i opis w `README.md`.
