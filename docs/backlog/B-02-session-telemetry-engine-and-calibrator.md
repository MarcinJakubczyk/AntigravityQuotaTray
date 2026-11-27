# B-02 — Silnik telemetrii sesji na żywo, Kalibrator Puli Startowej (%) i Cost Coach (Antigravity & Codex)

- **Status:** `Zrobione` (`2026-11-27`)
- **Obszar:** `Models/SessionTelemetryModels.cs`, `Services/Session*`, `Services/QuotaCapacityCalibrator.cs`, `Services/WasteBreakdownCalculator.cs`, `AntigravityQuotaTray.Tests/`
- **Data utworzenia:** `2026-11-27`

---

## 1. Cel zadania

Zbudowanie i pełne przetestowanie jednostkowe w 100% lokalnej warstwy domenowej analizy sesji (dla **Antigravity** oraz **OpenAI Codex** na równych prawach): inkrementalnych czytników logów na żywo, detekcji stanu `W toku` oraz 5-minutowego zegara TTL Prompt Cache, automatycznego kalibratora pojemności `100%` limitu w tokenach (`%` 5h i Tyg.), kalkulatora strat budżetu oraz silnika porad optymalizacyjnych `Cost Coach`.

---

## 2. Kontekst techniczny i stan obecny

- Zadanie opiera się na modelach dostawców (`AiProvider`: `Antigravity`, `Codex`) oraz danych `HistoryStore` z zadania **B-01**.
- Lokalne pliki sesji Antigravity:
  - `%USERPROFILE%\.gemini\antigravity\brain\<id>\.system_generated\logs\transcript.jsonl` (`USER_INPUT`, `PLANNER_RESPONSE` z `input_tokens`, `cache_read_tokens`, `output_tokens`, `thinking`, `tool_calls`, `GENERIC`),
  - `%USERPROFILE%\.gemini\antigravity\brain\<id>\.system_generated\logs\chunks\transcript_full` (strumieniowanie w toku),
  - `%USERPROFILE%\.gemini\antigravity\annotations\<id>.pbtxt` (tytuły sesji UTF-8 `title:"..."`),
  - pliki stanu (`antigravity_state.pbtxt` / `config.json`).
- Lokalne pliki sesji OpenAI Codex:
  - `%USERPROFILE%\.codex\sessions\YYYY\MM\DD\rollout-*.jsonl` (`input_tokens`, `cached_input_tokens`, `output_tokens`, `reasoning_output_tokens`, `rate_limits`).
- Ponieważ API nie podaje wprost pojemności startowej `100%` limitu w tokenach, kalibracja musi korelować zaobserwowane spadki `%` z zużytymi tokenami ważonymi osobno dla każdego dostawcy.

---

## 3. Zakres zmian / Plan wdrożenia

1. **Modele telemetrii sesji (`Models/SessionTelemetryModels.cs`):**
   - `SessionRunState`: `Idle`, `Thinking` (po `USER_INPUT` lub `GENERIC`), `RunningTools` (po `PLANNER_RESPONSE` z niepustym `tool_calls`).
   - `CacheWarmthState`: `Hot` (`0..4 min` od ostatniej tury), `Cooling` (`4..5,5 min` — ostatnia minuta TTL), `Cold` (`> 5,5 min` lub po zmianie modelu).
   - `QuotaCapacityEstimate` (osobno per `AiProvider`): `Estimated5hPoolWeightedTokens` (baza startowa + dynamiczna kalibracja), `EstimatedWeeklyPoolWeightedTokens`, `FiveHourWindowsPerWeek`, metody `Estimate5hPercent(...)` i `EstimateWeeklyPercent(...)` uwzględniające wagi rodzin modeli.
   - `SessionTurn`, `UserPromptReceipt` (rachunek za pojedyncze pytanie użytkownika od `USER_INPUT` do końca odpowiedzi: treść pytania, liczba kroków, tokeny `Fresh / Cache / Out`, zaobserwowany lub skalibrowany spadek `% 5h` i `% Tyg.`, udział w koszcie sesji, odznaki `PromptCostTag`, neutralne powiązania `LinkedDelegationSummary`), `ConversationSession`, `SessionAdvice`.

2. **Inkrementalne czytniki i `SessionMonitorService.cs`:**
   - Wspólny interfejs `ISessionTelemetrySource` z dwiema równorzędnymi implementacjami:
     - `AntigravityTranscriptReader.cs` (odczyt po offsetach bajtowych `LastByteOffset` `< 1 ms`, parser `annotations/*.pbtxt` z obsługą UTF-8 i escape protobuf-text + fallback do oczyszczonego pierwszego `USER_INPUT`),
     - `CodexRolloutReader.cs` (inkrementalny odczyt tur, narzędzi, tytułów i zmian `rate_limits` z `rollout-*.jsonl`).
   - `SessionMonitorService.cs`: `FileSystemWatcher` z debouncingiem `250 ms`, wygaszanie nieaktywnego stanu `IsRunning` po `3 min` (`staleness guard`), odliczanie zegara `CacheTtl` dla sesji `>= 25k` kontekstu, symetryczne wykrywanie delegacji CLI między sesjami oraz filtrowanie okien `30m / 2h / 24h` (z automatycznym fallbackiem do 3 ostatnich sesji, gdy okno `30m` jest puste).

3. **Kalibrator Puli Startowej (`QuotaCapacityCalibrator.cs`):**
   - Niezależne wyliczanie pojemności `100%` limitu 5h oraz tygodniowego dla Antigravity (korelacja spadków z `history.jsonl` z pominięciem skoków resetowych) oraz dla Codexa (bezpośrednia korelacja `used_percent` z `token_count`), wraz z wagami rodzin modeli i czytelnym podsumowaniem punktu odniesienia.

4. **Kalkulator strat (`WasteBreakdownCalculator.cs`) i Doradca Kosztów (`SessionCostAdvisor.cs`):**
   - `WasteBreakdownCalculator`: rozbicie zużycia w oknach `24h / 7d / 21d` na: brak `/compact` (`>80k`), zmiany modeli (`Model-Switch Cache Bust`), zimny cache po przerwach (`>5m`), długie pętle narzędziowe / narzut `xHigh` (`>15` kroków) oraz optymalną pracę — a także przekroje wg modeli, wagi sesji (`<50k`, `50–100k`, `100–250k`, `>250k`) oraz dostawców.
   - `SessionCostAdvisor`: generowanie porad i zdarzeń z podaniem zarówno tokenów, jak i **`%` limitu 5h/Tyg.** (fazy 5-min TTL `Hot → Cooling → Cold`, zmiana modelu bez cache, pętla narzędziowa w toku przy progach `20 / 40 / 75` kroków, rachunek po ciężkim zapytaniu `>= 2,5%` 5h, ciężki kontekst `>= 100k`, wzorowy `Cache Hit >= 80%`).

---

## 4. Kryteria akceptacji i weryfikacja

- [x] Wszystkie serwisy działają w 100% na lokalnych plikach bez wywołań sieciowych i bez blokowania plików zapisywanych przez Antigravity lub Codex (`FileShare.ReadWrite | FileShare.Delete`).
- [x] Inkrementalne dopisanie linii do `transcript.jsonl` / `rollout-*.jsonl` aktualizuje stan `SessionRunState`, rachunki `UserPromptReceipt` oraz zegar `CacheWarmthState` bez ponownego parsowania całego pliku.
- [x] Kompleksowy zestaw testów jednostkowych `xUnit` w `AntigravityQuotaTray.Tests` weryfikuje: `AntigravityTranscriptReader` (w tym `.pbtxt` z polskimi znakami i `3 min` staleness timeout), `CodexRolloutReader`, `QuotaCapacityCalibrator`, `WasteBreakdownCalculator` oraz wszystkie reguły `SessionCostAdvisor` (`dotnet test AntigravityQuotaTray.sln --verbosity minimal`).
