# B-03 — Druga animowana ikona Monitora Sesji w System Tray („Ogień i Lód”) i współdzielone pozycjonowanie okien

- **Status:** `Zrobione` (`2026-11-27`)
- **Obszar:** `Tray/PopupPlacementHelper.cs`, `Tray/TrayManager.cs`, `Tray/SessionTrayIconRenderer.cs`, `Tray/SessionTrayManager.cs`, `UI/PopupWindow.*`, `App.xaml.cs`
- **Data utworzenia:** `2026-11-27`

---

## 1. Cel zadania

Dodanie w ramach tego samego procesu `.exe` drugiej, opcjonalnej (domyślnie włączonej) ikony w zasobniku systemowym dedykowanej dla Monitora Sesji — z płynną animacją podczas trwania zapytania (w Antigravity lub Codex), wizualizacją rozmiaru kontekstu i temperatury Prompt Cache (**„Ogień i Lód”**) oraz wydzieleniem wspólnego pozycjonowania obu okien popup.

---

## 2. Kontekst techniczny i stan obecny

- Obecnie logika wyliczania pozycji okna przy kursorze/pasku zadań (obsługa DPI i wielu monitorów) oraz `DarkMenuRenderer` znajdują się bezpośrednio w [TrayManager.cs](../../AntigravityQuotaTray/Tray/TrayManager.cs).
- [TrayIconRenderer.cs](../../AntigravityQuotaTray/Tray/TrayIconRenderer.cs) tworzy ikony `32×32` przez `Bitmap.GetHicon()` i zwalnia uchwyt natywny przez `NativeMethods.DestroyIcon(hIcon)`.
- Druga ikona korzysta ze strumienia zdarzeń `SessionMonitorService` z zadania **B-02** i nie może generować obciążenia CPU ani wycieków uchwytów GDI w spoczynku.

---

## 3. Zakres zmian / Plan wdrożenia

1. **Współdzielone pozycjonowanie i menu kontekstowe (`Tray/PopupPlacementHelper.cs`, refaktor `TrayManager.cs`):**
   - Wydzielenie pomocnika pozycjonowania popupów przy kursorze / pasku zadań z obsługą DPI per-monitor oraz wspólnej klasy `DarkMenuRenderer`.
   - Wzajemna koordynacja obu okien: otwarcie nieprzypiętego okna jednej ikony na hoverze automatycznie chowa nieprzypięte okno drugiej ikony, aby nigdy na siebie nie nachodziły (okna przypięte `📌` pozostają na ekranie).

2. **Renderer drugiej ikony (`Tray/SessionTrayIconRenderer.cs`):**
   - Renderowanie `32×32` (`Format32bppArgb`, pełny anti-aliasing, obowiązkowe `DestroyIcon(hIcon)`) w 3 stylach wybieranych w Ustawieniach (`SessionIconStyle`):
     1. **`ContextFireIceRing` (Domyślny):** Wektorowy pierścień *Ognia i Lodu* wokół skrótu rozmiaru kontekstu (`48k`, `166k`):
        - **Zapytanie w toku (`Thinking` / `RunningTools`):** wokół krawędzi krąży świetlna kometa (~8.3 FPS) w kolorze pracującego modelu/dostawcy, której prędkość skaluje się z przepływem tokenów,
        - **Po zakończeniu tury (5-min TTL):** pierścień przechodzi kolorystycznie od ognistego bursztynu/złota (`Hot`), przez chłodny fiolet (`Cooling`), do lodowego błękitu z kryształowym akcentem u góry po wygaśnięciu cache (`Cold`).
     2. **`ContextNumberWithCacheBar`:** Liczba kontekstu na górze (zielona `<80k` / bursztynowa `80–130k` / czerwona `>130k`) + dwukolorowy pasek `Cache Hit %` na dole + animowana obwódka podczas pracy.
     3. **`TokenSparkBars`:** 5 pionowych mikro-słupków pokazujących koszt ostatnich 5 tur aktywnej sesji (z pulsowaniem podczas trwającego zapytania).

3. **Zarządca drugiej ikony bez alokacji w pętli (`Tray/SessionTrayManager.cs`, `App.xaml.cs`, `PopupWindow.*`):**
   - Bufor cykliczny **12 pre-renderowanych klatek `Icon`** generowany dla bieżącego klucza stanu; `DispatcherTimer` (`120 ms`) działa wyłącznie wtedy, gdy w którejkolwiek sesji `RunState != Idle`, a po przejściu w `Idle` natychmiast się zatrzymuje (`0% CPU`) i zwalnia bufor (`Dispose()`).
   - Dynamiczny tooltip ikony (np. `⚡ W toku (Carbon Hi) · 108k ctx · Cache 82%` lub `🔥 Gorący cache (3:40) · 108k ctx · ~14,2% 5h`).
   - Ciemne menu prawokliku: *Odśwież sesje*, *Pokaż / Ukryj okno sesji*, *Otwórz okno Limitów*, *Ukryj tę ikonę w trayu*, *Zamknij aplikację*.
   - Dodanie w Ustawieniach `PopupWindow` checkboxa *„Pokaż drugą ikonę monitora sesji w trayu”* (`ShowSessionMonitorIcon = true`) oraz wyboru stylu `SessionIconStyle` z natychmiastowym zastosowaniem bez restartu aplikacji.

---

## 4. Kryteria akceptacji i weryfikacja

- [x] Druga ikona pojawia się i znika na żywo po przełączeniu opcji w Ustawieniach lub z menu prawokliku.
- [x] W trakcie aktywnego zapytania ikona płynnie animuje się (~8 FPS), a po zakończeniu zapytania timer animacji zatrzymuje się i odzwierciedla fazy TTL cache (*Ogień → Szron → Lód*).
- [x] Testy jednostkowe `xUnit` potwierdzają bezbłędne renderowanie `32×32` dla wszystkich 3 stylów `SessionIconStyle`, wszystkich faz `CacheWarmthState` i klatek animacji (`dotnet test AntigravityQuotaTray.sln --verbosity minimal`), a build Release publikuje się do `publish\`.
