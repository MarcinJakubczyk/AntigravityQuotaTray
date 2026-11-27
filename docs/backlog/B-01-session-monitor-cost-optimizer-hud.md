# B-01 — Monitor Sesji, Kalibrator Limitów (%) i HUD „Ogień i Lód” (Równorzędny Multi-Provider: Antigravity & Codex)

- **Status:** `Do zrobienia`
- **Obszar:** `Models/`, `Services/`, `Tray/`, `UI/`, `Assets/Hud/`, `AntigravityQuotaTray.Tests/`, `docs/`
- **Data utworzenia:** `2026-11-27`

---

## 1. Cel zadania

Rozbudowa aplikacji w ramach **jednego wspólnego procesu `.exe` i jednego repozytorium** o uniwersalny, w **100% lokalny** (zero ukrytej inferencji, zero dodatkowych zapytań sieciowych w monitorze sesji, zero wyciągania tokenów OAuth) system monitorowania limitów, sesji i kosztów zapytań dla użytkowników **Antigravity**, **OpenAI Codex** lub **obu narzędzi równocześnie**:
- **Pełna równorzędność dostawców (`Peer Multi-Provider`):** aplikacja działa równie dobrze w trybie *tylko Antigravity*, *tylko OpenAI Codex* (bez wymogu posiadania `agy.exe`), *oba narzędzia niezależnie obok siebie*, jak i w scenariuszach delegacji krzyżowej między narzędziami CLI,
- druga, animowana ikona w System Tray oraz drugie ciemne okno `SessionPopupWindow` (otwierane na hover i klik, z przypinaniem i przeciąganiem),
- niezależna kalibracja pojemności `100%` limitu 5h i tygodniowego w tokenach ważonych dla każdego aktywnego dostawcy oraz przeliczanie wszystkich wartości na **`%` limitu**,
- przekrojowy wykres pierścieniowy strat (`Donut Chart`), wykres przebiegu tur w sesji, rachunki za pojedyncze zapytania (`Post-Factum Query Receipts`) oraz silnik porad na żywo (`Cost Coach`),
- pływający HUD powiadomień **„Ogień i Lód”** ze szklanymi grafikami 3D, odliczaniem TTL Prompt Cache oraz auto-znikaniem sterowanym aktualnością stanu,
- poprawki higieny pollingu CLI wykryte podczas audytu bezpieczeństwa.

---

## 2. Kontekst techniczny i stan obecny

- Obecny kod ([App.xaml.cs](../../AntigravityQuotaTray/App.xaml.cs), [HistoryStore.cs](../../AntigravityQuotaTray/Services/HistoryStore.cs), [TrayManager.cs](../../AntigravityQuotaTray/Tray/TrayManager.cs), [PopupWindow.xaml](../../AntigravityQuotaTray/UI/PopupWindow.xaml)) zakłada wyłącznie obecność Antigravity (`agy.exe`):
  - `HistoryStore.Append` odrzuca punkty historii, gdy `Gemini5h is null && GeminiWeekly is null` — w trybie *tylko Codex* historia w ogóle by się nie zapisywała,
  - brak `agy.exe` jest traktowany jako globalny błąd aplikacji, co zablokowałoby użytkowników korzystających wyłącznie z OpenAI Codex.
- **Źródła danych lokalnych — Antigravity:**
  - `%USERPROFILE%\.gemini\antigravity\brain\<id>\.system_generated\logs\transcript.jsonl` — kroki `USER_INPUT`, `PLANNER_RESPONSE` (`model`, `input_tokens`, `cache_read_tokens`, `output_tokens`, `thinking`, `tool_calls`), `GENERIC`.
  - `%USERPROFILE%\.gemini\antigravity\brain\<id>\.system_generated\logs\chunks\transcript_full` — aktualizacje strumieniowe w trakcie generowania.
  - `%USERPROFILE%\.gemini\antigravity\annotations\<id>.pbtxt` — lekkie (~100 B) pliki z tytułami rozmów UTF-8 (`title:"..."`); fallback do oczyszczonej pierwszej linii `USER_INPUT` (bez `<USER_REQUEST>`).
  - Pliki stanu Antigravity (`antigravity_state.pbtxt` / `config.json`) — wykrywanie zmiany wybranego modelu przy otwartej ciężkiej sesji.
- **Źródła danych lokalnych — OpenAI Codex:**
  - `%USERPROFILE%\.codex\sessions\YYYY\MM\DD\rollout-*.jsonl` — zdarzenia sesji oraz `token_count` zawierające tokeny tury (`input_tokens`, `cached_input_tokens`, `output_tokens`, `reasoning_output_tokens`) i aktualny stan obu okien subskrypcji (`rate_limits.primary.used_percent` + `resets_at` dla 5h oraz `rate_limits.secondary.used_percent` + `resets_at` dla tygodnia); tytuł sesji wyznaczany z pierwszego komunikatu użytkownika w pliku sesji.
- **Higiena pollingu i GDI:**
  - Domyślny interwał `PollIntervalMinutes` wymaga podniesienia z `1 min` do `5 min`, `AutoRefreshCooldown` z `15 s` do `90 s`, a wywołania w `AgyQuotaFetcher.cs` wspólnego `CancellationTokenSource`.
  - Każda ikona z `Bitmap.GetHicon()` wymaga `NativeMethods.DestroyIcon(hIcon)`, a animacja traya (~8.3 FPS / `120 ms`) działa wyłącznie przy aktywnej sesji na pre-renderowanym buforze 12 klatek (`0% CPU` w spoczynku).

---

## 3. Zakres zmian / Plan wdrożenia

Zadanie jest podzielone na **5 modularnych etapów**:

### Etap 1: Symetryczna konfiguracja dostawców i higiena pollingu
1. **[MODIFY] `AntigravityQuotaTray/Models/QuotaModels.cs`, `Services/SettingsStore.cs` oraz `Services/HistoryStore.cs`:**
   - Wprowadzenie symetrycznych trybów dostawców `ProviderDetectionMode` (`AutoDetect`, `Enabled`, `Disabled`):
     - `AntigravityProviderMode { get; set; } = ProviderDetectionMode.AutoDetect` (aktywny, gdy wykryto `agy.exe` lub `~/.gemini/antigravity`),
     - `CodexProviderMode { get; set; } = ProviderDetectionMode.AutoDetect` (aktywny, gdy wykryto `~/.codex` lub CLI `codex`),
     - `PrimaryQuotaSource { get; set; } = PrimaryQuotaSource.Auto` (`Auto`, `AntigravityGemini`, `AntigravityClaude`, `OpenAiCodex`, `DualActiveProviders` — określa, co pokazuje główna ikona limitów w trayu).
   - Rozszerzenie `QuotaSnapshot` oraz `HistoryPoint` o `Codex5h` / `CodexWeekly` (`Codex5hPercent`, `CodexWeeklyPercent`) i aktualizacja warunku zapisu w `HistoryStore.Append`, aby zapisywał punkty, gdy **którykolwiek** aktywny dostawca zwrócił poprawne dane.
   - Zmiana domyślnego `PollIntervalMinutes = 5` oraz dodanie ustawień:
     - `PausePollingWhenIdeClosed { get; set; } = true`,
     - `ShowSessionMonitorIcon { get; set; } = true`,
     - `SessionIconStyle { get; set; } = SessionIconStyle.ContextFireIceRing`,
     - `SessionWindowMinutes { get; set; } = 30` (`30`, `120`, `1440`),
     - `EnableLiveHudNotifications { get; set; } = true`,
     - `ShowCacheTtlHudCountdown { get; set; } = true`,
     - `CacheTtlSeconds { get; set; } = 300`.
2. **[MODIFY] `AntigravityQuotaTray/Services/AgyQuotaFetcher.cs` oraz `App.xaml.cs`:**
   - Spięcie `usageTask` i `creditsTask` wspólnym `CancellationTokenSource`.
   - `AutoRefreshCooldown = TimeSpan.FromSeconds(90)`.
   - Odpytywanie `agy.exe` uruchamiane wyłącznie wtedy, gdy dostawca `Antigravity` jest aktywny (brak fałszywego błędu `agy CLI not found` u użytkownika korzystającego wyłącznie z OpenAI Codex) i z opcjonalnym wstrzymaniem przy zamkniętym procesie Antigravity.

### Etap 2: Równorzędny silnik sesji, Kalibrator Puli Startowej (%) i Cost Coach
1. **[NEW] `AntigravityQuotaTray/Models/SessionTelemetryModels.cs`:**
   - `AiProvider`: `Antigravity`, `Codex` (architektura otwarta na dodanie kolejnych dostawców w przyszłości).
   - `SessionRunState`: `Idle`, `Thinking`, `RunningTools`.
   - `CacheWarmthState`: `Hot` (`0..4 min`), `Cooling` (`4..5,5 min`), `Cold` (`> 5,5 min` lub po zmianie modelu).
   - `QuotaCapacityEstimate` (**osobna instancja kalibracji per `AiProvider`**):
     - `Provider`, `Estimated5hPoolWeightedTokens`, `EstimatedWeeklyPoolWeightedTokens`, `FiveHourWindowsPerWeek`,
     - metody `Estimate5hPercent(double weightedTokens, string familyKey)` oraz `EstimateWeeklyPercent(...)` skalowane pod konkretnego dostawcę i rodzinę modelu (`Gemini Carbon/Hydrogen/Neon/Flash`, `Claude Opus/Sonnet`, `OpenAI GPT-5/Codex/o-series`).
   - `SessionTurn`: `StepIndex`, `TimestampUtc`, `Provider`, `RawModel`, `FamilyKey`, `ModelDisplayName`, `InputTokens`, `CacheReadTokens`, `OutputTokens`, `ReasoningTokensOrChars`, `ContextTokens`, `WeightedCost`, `Estimated5hPercent`, `CacheHitRatio`, `IsModelSwitchCacheBust`, `IsIdleCacheBust`, `IdleGapMinutes`, `ToolNames`.
   - `LinkedDelegationSummary` (opcjonalne, w pełni **symetryczne i neutralne** powiązanie delegacji między sesjami dowolnych dostawców, np. `Antigravity → Codex` albo `Codex → inne narzędzie CLI`, bez zakładania stałej hierarchii host/podwładny): `ChildSessionId`, `ChildProvider`, `ChildTokens`, `ChildQuota5hDeltaPercent`.
   - `UserPromptReceipt`: `PromptIndex`, `Provider`, `StartUtc`, `EndUtc`, `PromptPreview`, `StepCount`, `ToolCallCount`, `ModelsUsed`, `FreshInputTokens`, `CacheReadTokens`, `OutputTokens`, `WeightedCost`, `Quota5hDeltaPercent` (zaobserwowany spadek danego dostawcy z `history.jsonl` / `rate_limits` lub skalibrowany ułamek `%`), `QuotaWeeklyDeltaPercent`, `ShareOfSessionPercent`, `LinkedDelegations`, `CostDrivers` (`ColdCacheAfterIdle`, `ModelSwitchCacheBust`, `HeavyContextOver100k`, `LongToolLoop`, `HighThinkingOutput`, `WarmCacheOptimal`, `CrossProviderDelegation`).
   - `ConversationSession`: pełne metadane z `Provider`, stanem `CacheState` / `CacheRemainingTtl`, sumami tokenów i `%` limitu właściwego dostawcy, kolekcjami `Turns`, `Prompts`, `Advices`.
   - `SessionIconStyle`: `ContextFireIceRing` *(domyślny)*, `ContextNumberWithCacheBar`, `TokenSparkBars`.
2. **[NEW] `AntigravityQuotaTray/Services/QuotaCapacityCalibrator.cs`:**
   - Niezależna kalibracja puli `100%` (5h oraz Weekly) osobno dla każdego aktywnego dostawcy:
     - dla `Antigravity`: korelacja spadków `Gemini 5h/Weekly` (oraz `Claude 5h/Weekly`) z `history.jsonl` względem tokenów z `transcript.jsonl`,
     - dla `Codex`: bezpośrednia korelacja zmian `rate_limits.primary.used_percent` (5h) i `rate_limits.secondary.used_percent` (Weekly) ze zdarzeniami `token_count` z `rollout-*.jsonl`.
3. **[NEW] `AntigravityQuotaTray/Services/AntigravityTranscriptReader.cs`, `Services/CodexRolloutReader.cs` oraz `Services/SessionMonitorService.cs`:**
   - Wspólny interfejs źródła sesji (`ISessionTelemetrySource`) implementowany równorzędnie przez czytnik Antigravity (`transcript.jsonl` + `annotations/*.pbtxt` + `chunks/transcript_full`) oraz czytnik OpenAI Codex (`~/.codex/sessions/YYYY/MM/DD/rollout-*.jsonl` — zarówno dla sesji, jak i najnowszych odczytów `QuotaWindow` Codexa).
   - Inkrementalny odczyt po offsetach bajtowych (`< 1 ms`), `FileSystemWatcher` z debouncingiem `250 ms` i `3 min` staleness timeout.
   - Opcjonalny detektor delegacji krzyżowej w obu kierunkach (gdy komenda powłoki w jednej sesji uruchamia CLI drugiego narzędzia w pokrywającym się oknie czasu).
   - Filtrowanie sesji wg dostawcy (`Wszystkie` / wybrany dostawca) oraz okna `30m / 2h / 24h` z automatycznym fallbackiem do 3 ostatnich sesji, gdy okno `30m` jest puste.
4. **[NEW] `AntigravityQuotaTray/Services/WasteBreakdownCalculator.cs` oraz `Services/SessionCostAdvisor.cs`:**
   - Kalkulator strat `24h / 7d / 21d` działający dla pojedynczego dostawcy lub łącznie (`Efektywna praca vs Straty`, `Modele`, `Waga sesji`, a przy >=2 aktywnych dostawcach także `Podział między dostawców`).
   - Uniwersalny silnik porad `SessionCostAdvisor` (dopasowujący wskazówki do danego dostawcy, np. `/compact` lub nowy wątek, 5-min TTL cache, unikanie żonglowania modelami w długiej sesji, ostrzeżenia o pętli `20 / 40 / 75` kroków i rachunki `>= 2,5%` limitu 5h).

### Etap 3: Druga animowana ikona w System Tray i współdzielone pozycjonowanie okien
1. **[NEW / REFACTOR] `AntigravityQuotaTray/Tray/PopupPlacementHelper.cs` (oraz aktualizacja `TrayManager.cs` i `TrayIconRenderer.cs`):**
   - Wspólne pozycjonowanie DPI/multi-monitor oraz wspólny `DarkMenuRenderer`; wzajemne chowanie nieprzypiętych popupów.
   - Rozszerzenie `TrayIconRenderer` głównej ikony limitów o obsługę `PrimaryQuotaSource` (w tym trybu *tylko Codex* oraz trybu dwóch aktywnych dostawców).
2. **[NEW] `AntigravityQuotaTray/Tray/SessionTrayIconRenderer.cs` oraz `Tray/SessionTrayManager.cs`:**
   - Renderowanie `32×32` dla 3 stylów (`ContextFireIceRing`, `ContextNumberWithCacheBar`, `TokenSparkBars`) z kolorowaniem komety wg aktywnego modelu/dostawcy oraz buforem 12 klatek animacji (`120 ms`) aktywnym wyłącznie w trakcie trwania zapytania (`0% CPU` w spoczynku).

### Etap 4: Okno `SessionPopupWindow`, wykresy wektorowe i symetryczny widok w `PopupWindow`
1. **[NEW] `AntigravityQuotaTray/UI/WasteBreakdownChartControl.cs` oraz `UI/SessionTimelineChartControl.cs`:**
   - Wektorowy wykres pierścieniowy Donut (`WasteBreakdownChartControl`) oraz dwutrybowy wykres przebiegu tur i wzrostu kontekstu (`SessionTimelineChartControl`).
2. **[NEW] `AntigravityQuotaTray/UI/SessionPopupWindow.xaml` i `.xaml.cs`:**
   - Nagłówek z `[↻]` i `[📌]`, belka Puli Startowej aktywnego dostawcy (lub obu dostawców), przełącznik `[Wszystkie | Antigravity | Codex]` (pokazywany automatycznie tylko wtedy, gdy aktywne są >=2 źródła — przy jednym dostawcy UI jest w 100% czyste bez zbędnych zakładek), karta `WasteBreakdownChartControl`, filtr `[30m | 2h | 24h]` oraz lista **Smart Accordion** z paskiem TTL Ogień/Lód, 4 KPI, wykresem tur, rachunkami `UserPromptReceipt` i poradami `Cost Coach`.
3. **[MODIFY] `AntigravityQuotaTray/UI/PopupWindow.xaml`, `.xaml.cs`, `UI/HistoryChartControl.cs` oraz `Services/AppStrings.cs`:**
   - Dynamiczne karty dostawców w głównym oknie Quoty: karty `Gemini` / `Claude & GPT` widoczne, gdy aktywne jest Antigravity; równorzędna karta `OpenAI Codex` (5h + Weekly + reset) widoczna, gdy aktywny jest Codex; analogiczne serie na wykresie historii `HistoryChartControl`.
   - Rozbudowa panelu Ustawień i pełna lokalizacja PL/EN w `AppStrings.cs`.

### Etap 5: Pływający HUD 3D „Ogień i Lód”, testy, publikacja i dokumentacja
1. **[NEW] Grafiki 3D w `AntigravityQuotaTray/Assets/Hud/` (wygenerowane przez `image-generator`):**
   - 6 neutralnych, ciemno-szklanych grafik 3D (`hud-cache-fire.png`, `hud-cache-transition.png`, `hud-cache-frost.png`, `hud-cache-bust.png`, `hud-loop-vortex.png`, `hud-query-receipt.png`) pasujących wizualnie do każdego dostawcy.
2. **[NEW] `AntigravityQuotaTray/UI/LiveHudToastWindow.xaml`, `.xaml.cs` oraz `Services/LiveHudStateController.cs`:**
   - Bezramkowy HUD `Topmost="True"`, `ShowActivated="False"` z dużym modułem wizualnym (`76×76`–`84×84 px`), pierścieniem `Fire & Ice Ring`, `%` limitu na pierwszym planie oraz auto-znikaniem sterowanym aktualnością stanu (`State-Driven Dismissal`).
3. **[MODIFY] `AntigravityQuotaTray/App.xaml.cs`:**
   - Spięcie pełnego cyklu życia dostawców, obu ikon, okien i HUD-u z natychmiastową reakcją na zmiany Ustawień.

---

## 4. Kryteria akceptacji i weryfikacja

- [ ] **Pełna równorzędność dostawców (`Antigravity-only`, `Codex-only`, `Both`):** aplikacja działa czysto bez `agy.exe`, gdy użytkownik korzysta wyłącznie z OpenAI Codex (główna ikona, `PopupWindow`, `HistoryStore`, `SessionPopupWindow` i `LiveHudToastWindow` obsługują Codex jako pierwszoplanowe źródło), równie czysto dla samego Antigravity (bez pustych kart Codexa), oraz łączy oba światy, gdy użytkownik używa obu narzędzi.
- [ ] **Zero ukrytej inferencji i zero wycieków GDI:** 100% odczytu sesji i limitów Codex z lokalnych plików; timer animacji traya zatrzymuje się w `Idle` i zwalnia uchwyty `DestroyIcon`.
- [ ] **Higiena pollingu:** domyślny interwał `5 min`, cooldown hovera `90 s`, wspólny `CancellationTokenSource` w `AgyQuotaFetcher`, opcjonalne wstrzymanie pollingu przy zamkniętym IDE.
- [ ] **Kalibracja `%`, wykresy i rachunki:** niezależna kalibracja puli `100%` (5h i Tyg.) per dostawca, wykres pierścieniowy Donut (`WasteBreakdownChartControl`), wykres tur (`SessionTimelineChartControl`), rachunki `UserPromptReceipt` i porady `Cost Coach` z wartościami w tokenach i `%` limitu.
- [ ] **HUD 3D „Ogień i Lód”:** szklane grafiki 3D, pierścień TTL, brak kradzieży fokusu (`ShowActivated="False"`) i auto-znikanie stanowe (`LiveHudStateController`).
- [ ] **Testy jednostkowe (`xUnit`):** testy dla trybów `Antigravity-only` / `Codex-only` / `Both`, `HistoryStore` z danymi Codex, `QuotaCapacityCalibrator`, `WasteBreakdownCalculator`, `UserPromptReceipt`, `SessionRunState` + `CacheWarmthState`, `LiveHudStateController`, parserów `AntigravityTranscriptReader` i `CodexRolloutReader`, `SessionCostAdvisor` oraz `SessionTrayIconRenderer` (`dotnet test AntigravityQuotaTray.sln --verbosity minimal`).
- [ ] **Publikacja i dokumentacja:** build Release w `publish\`, restart aplikacji w tle, aktualizacja zrzutów ekranu w `docs/` oraz opisu w `README.md`.
