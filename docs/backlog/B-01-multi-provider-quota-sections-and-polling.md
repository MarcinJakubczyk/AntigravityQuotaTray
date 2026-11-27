# B-01 — Higiena pollingu, równorzędny odczyt limitów Multi-Provider (Antigravity & Codex) i dwusekcyjny widok główny

- **Status:** `Zrobione` (`2026-11-27`)
- **Obszar:** `Models/`, `Services/`, `Tray/`, `UI/PopupWindow.*`, `UI/HistoryChartControl.cs`, `AntigravityQuotaTray.Tests/`
- **Data utworzenia:** `2026-11-27`

---

## 1. Cel zadania

Uporządkowanie higieny odpytywania CLI według wniosków z audytu oraz rozbudowa głównego okna limitów (`PopupWindow`) i warstwy historii o **równorzędną obsługę dwóch dostawców: Antigravity oraz OpenAI Codex** — prezentowanych jako **dwie logicznie oddzielone, kompletne sekcje z osobnymi wykresami** (gdy użytkownik korzysta z obu narzędzi) lub jako pojedyncza czysta sekcja (gdy korzysta wyłącznie z Antigravity albo wyłącznie z Codexa).

---

## 2. Kontekst techniczny i stan obecny

- Obecnie [App.xaml.cs](../../AntigravityQuotaTray/App.xaml.cs), [AgyQuotaFetcher.cs](../../AntigravityQuotaTray/Services/AgyQuotaFetcher.cs) oraz [SettingsStore.cs](../../AntigravityQuotaTray/Services/SettingsStore.cs) mają domyślny interwał `PollIntervalMinutes = 1` (zalecane `5 min`), `AutoRefreshCooldown = 15 s` (zalecane `90 s`), brak wstrzymywania pollingu przy zamkniętym Antigravity oraz brak wspólnego `CancellationTokenSource` dla równoległych zadań `usageTask` i `creditsTask`.
- [HistoryStore.cs](../../AntigravityQuotaTray/Services/HistoryStore.cs) odrzuca zapisy, gdy `Gemini5h is null && GeminiWeekly is null`, co uniemożliwia prowadzenie historii u użytkownika korzystającego wyłącznie z OpenAI Codex.
- [PopupWindow.xaml](../../AntigravityQuotaTray/UI/PopupWindow.xaml) posiada już przewijany `ScrollViewer` (`BodyScrollViewer`) z kartami Gemini, Claude & GPT, AI Credits oraz pojedynczym `HistoryChartControl`.
- Oficjalny `codex` CLI zapisuje lokalnie w `%USERPROFILE%\.codex\sessions\YYYY\MM\DD\rollout-*.jsonl` zdarzenia `token_count` zawierające aktualny stan obu okien subskrypcji (`rate_limits.primary.used_percent` + `resets_at` dla 5h oraz `rate_limits.secondary.used_percent` + `resets_at` dla tygodnia) oraz użyty model — bez wykonywania żadnych dodatkowych zapytań sieciowych.

---

## 3. Zakres zmian / Plan wdrożenia

1. **Higiena pollingu i ustawienia dostawców (`QuotaModels.cs`, `SettingsStore.cs`, `AgyQuotaFetcher.cs`, `App.xaml.cs`):**
   - Zmiana domyślnego `PollIntervalMinutes = 5` oraz podniesienie `AutoRefreshCooldown` do `90 s`.
   - Dodanie `PausePollingWhenIdeClosed { get; set; } = true` (pomija automatyczne odpytywanie `agy.exe` w tle, gdy proces Antigravity nie działa; ręczny przycisk `[↻]` działa zawsze).
   - Spięcie `usageTask` i `creditsTask` w `AgyQuotaFetcher.cs` wspólnym `CancellationTokenSource`.
   - Dodanie symetrycznych trybów `ProviderDetectionMode` (`AutoDetect`, `Enabled`, `Disabled`):
     - `AntigravityProviderMode` (w `AutoDetect` aktywny, gdy istnieje `~/.gemini/antigravity` lub `agy.exe`),
     - `CodexProviderMode` (w `AutoDetect` aktywny, gdy istnieje `~/.codex`),
     - `PrimaryQuotaSource` (`Auto`, `AntigravityGemini`, `AntigravityClaude`, `OpenAiCodex`) — decyduje, który pasek reprezentuje główną ikonę limitów w trayu.
   - Brak błędu `agy CLI not found`, gdy użytkownik korzysta wyłącznie z OpenAI Codex (`Antigravity` nieaktywne w `AutoDetect`).

2. **Lokalny czytnik limitów i aktywności modeli OpenAI Codex (`Services/CodexQuotaFetcher.cs`):**
   - Szybki odczyt najnowszego zdarzenia `rate_limits` z plików `%USERPROFILE%\.codex\sessions\YYYY\MM\DD\rollout-*.jsonl` (przeliczenie `100 - used_percent` na `RemainingPercent` dla okna 5h oraz tygodniowego + czasy `ResetAtUtc`).
   - Wyciąganie aktywności modeli Codex z ostatnich 7 dni w formacie spójnym z [ModelActivityTracker.cs](../../AntigravityQuotaTray/Services/ModelActivityTracker.cs), aby drugi wykres posiadał własny dolny pasek aktywności modeli Codex.

3. **Rozszerzenie `HistoryStore.cs` i `TrayIconRenderer.cs`:**
   - Rozszerzenie `HistoryPoint` o opcjonalne pola `Codex5hPercent`, `CodexWeeklyPercent` oraz `CodexActiveModels` (z pełną kompatybilnością wsteczną dla dotychczasowych linii w `history.jsonl`).
   - Aktualizacja `HistoryStore.Append`, aby zapisywał punkt, gdy **którykolwiek** aktywny dostawca posiada dane, oraz dodanie filtrowania serii osobno dla wykresu Antigravity i osobno dla wykresu Codex.
   - Obsługa `PrimaryQuotaSource` w `TrayIconRenderer.cs` i tooltipie `TrayManager.cs` (w trybie *Codex-only* ikona automatycznie prezentuje limity Codex 5h/Weekly).

4. **Dwusekcyjny układ głównego okna `PopupWindow.xaml` / `.xaml.cs` (dwa niezależne wykresy):**
   - Podział wnętrza `BodyScrollViewer` na **dwie wyraźnie wyodrębnione wizualnie sekcje dostawców** (z możliwością zwinięcia/rozwinięcia nagłówka sekcji kliknięciem, gdy obie są widoczne):
     1. **Sekcja `Antigravity`** (`AntigravitySection`, widoczna gdy Antigravity jest aktywne):
        - czytelny nagłówek sekcji (widoczny przy dwóch aktywnych dostawcach),
        - karta `Gemini Models` (5h + Weekly + `ResetProgressPill`),
        - karta `Claude & GPT Models` (5h + Weekly + `ResetProgressPill`),
        - karta `AI Credits` (prepaid),
        - **Wykres 1 (`AntigravityHistoryChart` — `HistoryChartControl`):** historia Gemini + opcjonalnie Claude (`[6h | 24h | 7d]`) z paskiem aktywności modeli Antigravity.
     2. **Sekcja `OpenAI Codex`** (`CodexSection`, widoczna pod sekcją Antigravity gdy Codex jest aktywny):
        - czytelny nagłówek sekcji / separator oddzielający ją od Antigravity,
        - karta `OpenAI Codex` (`Limit 5h` + `Limit tygodniowy` + `ResetProgressPill` + odznaka `Ikona traya`, gdy wybrano Codex jako główne źródło),
        - **Wykres 2 (`CodexHistoryChart` — drugi egzemplarz `HistoryChartControl`):** osobny wykres historii `Codex 5h` oraz `Codex Weekly` (`[6h | 24h | 7d]`) z paskiem aktywności modeli Codex.
   - Gdy użytkownik używa wyłącznie jednego dostawcy, druga sekcja ma `Visibility="Collapsed"` — okno zachowuje kompaktową wysokość bez pustych miejsc i zbędnych nagłówków.
   - Dodanie kontrolek wyboru dostawców, głównego źródła ikony i wstrzymywania pollingu w Ustawieniach + lokalizacja PL/EN w `AppStrings.cs`.

---

## 4. Kryteria akceptacji i weryfikacja

- [x] Domyślny interwał wynosi `5 min`, cooldown hovera `90 s`, `AgyQuotaFetcher` współdzieli `CancellationTokenSource`, a automatyczny polling pomija wywołanie przy zamkniętym procesie Antigravity (gdy opcja jest włączona).
- [x] W trybie dwóch dostawców `PopupWindow` wyświetla najpierw kompletną sekcję **Antigravity** (paski + kredyty + wykres Antigravity), a pod nią wyraźnie oddzieloną kompletną sekcję **OpenAI Codex** (paski + osobny wykres Codex).
- [x] W trybie *tylko Antigravity* lub *tylko Codex* wyświetla się wyłącznie jedna właściwa sekcja (bez fałszywego błędu o braku `agy.exe` w trybie *Codex-only*).
- [x] `HistoryStore` poprawnie zapisuje i odczytuje historię dla obu dostawców bez psucia dotychczasowego pliku `history.jsonl`.
- [x] Testy jednostkowe w `AntigravityQuotaTray.Tests` dla `CodexQuotaFetcher`, `HistoryStore` (Antigravity-only / Codex-only / Both) i walidacji ustawień przechodzą (`dotnet test AntigravityQuotaTray.sln --verbosity minimal`), a aplikacja buduje się i publikuje do `publish\`.
