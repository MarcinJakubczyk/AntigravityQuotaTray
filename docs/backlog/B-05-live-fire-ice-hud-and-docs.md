# B-05 — Pływający HUD 3D „Ogień i Lód” (`LiveHudToastWindow`), zrzuty ekranu i dokumentacja

- **Status:** `Zrobione` (`2026-11-27`)
- **Obszar:** `Assets/Hud/`, `Services/LiveHudStateController.cs`, `UI/LiveHudToastWindow.*`, `UI/PopupWindow.*`, `docs/`, `README.md`
- **Data utworzenia:** `2026-11-27`

---

## 1. Cel zadania

Domknięcie ekosystemu Monitora Sesji o nieinwazyjny, pływający HUD powiadomień **„Ogień i Lód”** (`LiveHudToastWindow`) z wygenerowanymi ciemno-szklanymi grafikami 3D, dużym pierścieniem odliczającym 5-minutowy TTL Prompt Cache oraz auto-znikaniem sterowanym aktualnością stanu — wraz z aktualizacją zrzutów ekranu i dokumentacji projektu.

---

## 2. Kontekst techniczny i stan obecny

- HUD korzysta z gotowych sygnałów `SessionMonitorService` i `SessionCostAdvisor` (**B-02**) oraz pozwala kliknięciem przejść bezpośrednio do szczegółów danej sesji w `SessionPopupWindow` (**B-04**).
- Kluczowe wymagania UX:
  1. **Czytelność kątem oka:** moduł wizualny (grafika 3D + pierścień TTL) musi być duży (`76×76`–`84×84 px`, ok. 5–6× większy od tekstu), a procent limitu wyeksponowany na pierwszym planie.
  2. **Zero kradzieży fokusu:** `Topmost="True"`, `ShowActivated="False"` — dymek nigdy nie przerywa pisania w IDE lub terminalu.
  3. **Brak ślepego timera sekundowego:** jeśli użytkownik odszedł od komputera, informacja (np. rachunek za ukończone ciężkie zapytanie lub zamarznięcie cache) czeka na niego i znika automatycznie dopiero wtedy, gdy przestaje być aktualna albo po interakcji.
- Reguła repozytorium `.agents/rules/update-docs-and-screenshots.md` wymaga po zmianach UI odświeżenia zrzutów ekranu w `docs/` oraz dokumentacji w `README.md`.

---

## 3. Zakres zmian / Plan wdrożenia

1. **Wygenerowanie 6 grafik 3D do `AntigravityQuotaTray/Assets/Hud/` (subagent `image-generator`):**
   - Spójna estetyka *dark frosted glass + volumetric glow* pasująca zarówno do Antigravity, jak i OpenAI Codex:
     1. `hud-cache-fire.png` — szklana sfera/pierścień 3D z ciepłym bursztynowym płomieniem (gorący cache `0–4 min`),
     2. `hud-cache-transition.png` — pół-ogień, pół-szron w ciemnym szkle 3D (ostatnia minuta TTL cache),
     3. `hud-cache-frost.png` — lodowy błękitny kryształ/śnieżynka 3D (cache wygasł),
     4. `hud-cache-bust.png` — pękający szklany pryzmat z pomarańczowo-fioletową iskrą 3D (zmiana modelu / kosztowny reload bez cache),
     5. `hud-loop-vortex.png` — świetlny wir 3D (długa wielokrokowa pętla narzędziowa w toku),
     6. `hud-query-receipt.png` — ciemno-szklana kapsuła energii 3D ze złotym akcentem (rachunek po ciężkim zapytaniu).

2. **Kontroler cyklu życia HUD (`Services/LiveHudStateController.cs`):**
   - Czysta, testowalna maszyna stanów zarządzająca priorytetem komunikatów i **auto-znikaniem stanowym (`State-Driven Dismissal`)**:
     - wygasza aktywny komunikat (`fade-out 180 ms`), gdy:
       1. ruszy nowe zapytanie w sesji (stary rachunek lub ostrzeżenie o zimnym cache traci ważność),
       2. odliczany cache ponownie się rozgrzeje albo pojawi się ważniejsze zdarzenie z tej lub innej aktywnej sesji,
       3. użytkownik kliknie w okienko HUD (otwiera `SessionPopupWindow` na właściwej sesji i zamyka dymek), kliknie `×` lub otworzy `SessionPopupWindow` z ikony w trayu.

3. **Okno HUD (`UI/LiveHudToastWindow.xaml` i `.xaml.cs`) oraz Ustawienia:**
   - Bezramkowe okno `ShowActivated="False"` pozycjonowane nad zasobnikiem systemowym z zachowaniem odstępu od otwartych okien popup.
   - Po lewej duży moduł `76×76`–`84×84 px` z grafiką 3D i wektorowym pierścieniem postępu `Fire & Ice Ring` (`#F97316` → `#38BDF8`) oraz licznikiem czasu TTL (`4:12` → `❄️ 0:00`).
   - Po prawej nagłówek z **`%` limitu na pierwszym planie** (np. `-5,0% limitu 5h` / `Oszczędź ~4,8% 5h`), 1 zdanie wyjaśnienia i krótka wyróżniona **Rada** + delikatne tło tematyczne o niskiej przezroczystości.
   - Przełączniki `EnableLiveHudNotifications` oraz `ShowCacheTtlHudCountdown` w Ustawieniach `PopupWindow` + pełna lokalizacja PL/EN.

4. **Zrzuty ekranu i aktualizacja `README.md`:**
   - Wygenerowanie/zaktualizowanie zrzutów ekranu w `docs/` (dwusekcyjne okno limitów, okno analityki sesji z wykresem Donut i turami, ikony w trayu oraz HUD „Ogień i Lód”) i opisanie nowych funkcji Multi-Provider (Antigravity & OpenAI Codex) w `README.md`.

---

## 4. Kryteria akceptacji i weryfikacja

- [x] Wszystkie 6 zasobów graficznych w `Assets/Hud/` ładuje się poprawnie w pojedynczym pliku opublikowanym (`SingleFile` / `Resource` WPF).
- [x] `LiveHudToastWindow` wyświetla powiadomienia i pierścień TTL bez przejmowania fokusu klawiatury i znika natychmiast przy zmianie stanu sesji lub po kliknięciu.
- [x] Testy jednostkowe `xUnit` dla `LiveHudStateController` (priorytety zdarzeń, przejścia TTL, reguły auto-znikania) przechodzą (`dotnet test AntigravityQuotaTray.sln --verbosity minimal`).
- [x] Zbudowana i opublikowana aplikacja działa w `publish\`, a `docs/` oraz `README.md` odzwierciedlają aktualny wygląd i możliwości aplikacji.
