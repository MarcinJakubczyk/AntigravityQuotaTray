# B-04 — Okno analityki sesji `SessionPopupWindow` z wykresem kołowym strat (Donut), wykresem tur i rachunkami zapytań

- **Status:** `Zrobione` (`2026-11-27`)
- **Obszar:** `UI/SessionPopupWindow.*`, `UI/WasteBreakdownChartControl.cs`, `UI/SessionTimelineChartControl.cs`, `Services/AppStrings.cs`, `App.xaml.cs`
- **Data utworzenia:** `2026-11-27`

---

## 1. Cel zadania

Stworzenie drugiego ciemnego okna popup (`SessionPopupWindow`, otwieranego na hover i klik z drugiej ikony traya, z przypinaniem i przeciąganiem), prezentującego kompletną analitykę sesji dla **Antigravity** i **OpenAI Codex**: belkę Puli Startowej (`100%` limitu), interaktywny wykres pierścieniowy strat (`Donut Chart`), zwijaną listę sesji **Smart Accordion**, wektorowy wykres przebiegu tur, rachunki za pojedyncze pytania oraz porady `Cost Coach`.

---

## 2. Kontekst techniczny i stan obecny

- Okno korzysta z gotowych danych `SessionMonitorService`, `QuotaCapacityCalibrator`, `WasteBreakdownCalculator` i `SessionCostAdvisor` (z **B-02**) oraz z `SessionTrayManager` i `PopupPlacementHelper` (z **B-03**).
- Stylistyka wizualna i zachowanie hover (`220 ms` otwarcie, `350 ms` zamknięcie), przypinanie `📌` oraz customowe paski przewijania muszą być w 100% spójne z [PopupWindow.xaml](../../AntigravityQuotaTray/UI/PopupWindow.xaml) i wektorowym podejściem [HistoryChartControl.cs](../../AntigravityQuotaTray/UI/HistoryChartControl.cs).

---

## 3. Zakres zmian / Plan wdrożenia

1. **Wektorowy wykres pierścieniowy „Na co schodzi Twój limit?” (`UI/WasteBreakdownChartControl.cs`):**
   - Lekka kontrolka `FrameworkElement` (`OnRender` / `DrawingContext`, zamrożone `Pen` i `Brush`) obsługująca zakresy `[24h] | [7d] | [21d]` oraz przełączane kliknięciem przekroje:
     - **Przekrój A (Domyślny): „Efektywna praca vs Straty”** — wycinki: *Brak `/compact` (`>80k`)*, *Żonglowanie modelami*, *Zimny cache po przerwach (`>5m`)*, *Długie pętle / `xHigh` (`>15` kroków)*, *Optymalna praca (`<=80k` + ciepły cache)*; w centrum wskaźnik główny (np. `% do uratowania`), obok czytelna legenda z `% udziału` oraz równowartością w `% limitu 5h / Tyg.`, a po najechaniu na wycinek dymek ze szczegółami i radą.
     - **Przekrój B: „Które modele zjadają najwięcej?”** (podział wg rodzin modeli i effortu).
     - **Przekrój C: „Waga sesji”** (`<50k`, `50–100k`, `100–250k`, `>250k`).
     - **Przekrój D (widoczny przy >=2 aktywnych dostawcach): „Podział wykorzystania wg dostawców”** (`Antigravity` vs `OpenAI Codex`).

2. **Wektorowy wykres przebiegu sesji (`UI/SessionTimelineChartControl.cs`, wys. ~`138 px`):**
   - Kliknięcie wykresu przełącza 2 tryby:
     - **Tryb 1 (Domyślny): „Koszt kolejnych tur (`#1..#N`)”** — słupki warstwowe dla każdego kroku modelu (szmaragdowy `Cache Read` na dole + bursztynowy `Świeży Input` u góry + znaczniki `💥` przeładowania bez cache + linia `Output` + pasek koloru modelu na osi X).
     - **Tryb 2: „Wzrost kontekstu w czasie”** — wykres schodkowy rozmiaru kontekstu (`Input + Cache`) z linią ostrzegawczą `100k` (*„Rozważ `/compact`”*).
   - Interaktywny kursor (crosshair + dymek) pokazujący dla kroku: godzinę, model, tokeny `In / Cache / Out`, `% limitu 5h`, listę wywołanych narzędzi oraz diagnozę kroku.

3. **Okno `UI/SessionPopupWindow.xaml` i `.xaml.cs` (`Width="436"`):**
   - **Nagłówek** (przeciągany z auto-przypięciem): kropka stanu + tytuł i podtytuł na żywo + `[↻]` i `[📌]`.
   - **Belka Puli Startowej (`Twoje limity na starcie`):** zwięzła informacja o skalibrowanej pojemności `100%` okna 5h oraz tygodniowego (dla wybranego/aktywnego dostawcy) z tooltipem przeliczników per model.
   - **Zwijana karta analityczna `WasteBreakdownChartControl`**.
   - **Pasek filtrów listy sesji:** przełącznik dostawcy `[Wszystkie | Antigravity | Codex]` (widoczny automatycznie tylko wtedy, gdy aktywne są oba dostawcy; ukryty przy jednym dostawcy) + zakres okna czasu `[30m] | [2h] | [24h]` + suma zużycia `%` i tokenów w oknie.
   - **Zwijana lista sesji — „Smart Accordion”:**
     - pierwsza (aktywna / najnowsza) sesja domyślnie rozwinięta, pozostałe zwinięte do jednowierszowych nagłówków (`⚡ / 🔥 3:20 / ❄️` + tytuł rozmowy + odznaka dostawcy przy widoku łączonym + model + pastylka kontekstu `166k` + koszt sesji `~14,2% 5h`),
     - po rozwinięciu sesji: wizualny pasek 5-min TTL **„Ogień i Lód”** (z kosztem wznowienia po wystygnięciu w `%`), **4 kafelki KPI** (zawsze tokeny + `%` limitu), wykres `SessionTimelineChartControl`, kompaktowa lista **„Twoje zapytania w tej sesji” (`UserPromptReceipt`)** z początkiem pytania, liczbą kroków, `-X,X% 5h` i odznakami przyczyn kosztu, oraz karty porad **`Cost Coach`**.
   - Pełna lokalizacja PL i EN w `AppStrings.cs` oraz podpięcie pod `SessionTrayManager` w `App.xaml.cs`.

---

## 4. Kryteria akceptacji i weryfikacja

- [x] Najechanie i kliknięcie drugiej ikony w trayu płynnie otwiera/przypina `SessionPopupWindow` bez nachodzenia na nieprzypięte `PopupWindow`.
- [x] Wykresy `WasteBreakdownChartControl` (Donut) oraz `SessionTimelineChartControl` poprawnie przełączają tryby po kliknięciu i wyświetlają dymki szczegółów pod kursorem.
- [x] Lista Smart Accordion rozwija wybraną sesję, prezentując pasek TTL Ogień/Lód, 4 KPI w tokenach i `%`, rachunki `UserPromptReceipt` i porady `Cost Coach` (zarówno dla sesji Antigravity, jak i OpenAI Codex).
- [x] Wszystkie testy jednostkowe przechodzą (`dotnet test AntigravityQuotaTray.sln --verbosity minimal`), a wersja Release buduje się i publikuje do `publish\`.
