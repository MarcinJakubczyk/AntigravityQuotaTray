# B-06 — Zmiana nazwy projektu, aplikacji i publicznego repozytorium GitHub na uniwersalną (Multi-Provider)

- **Status:** `Do doprecyzowania`
- **Obszar:** `.sln`, `.csproj`, `Namespace`, `Services/` (migracja `%LOCALAPPDATA%` i Autostartu), `.agents/rules/`, `README.md`, repozytorium GitHub
- **Data utworzenia:** `2026-11-27`

---

## 1. Cel zadania

Zastąpienie obecnej, zawężonej nazwy `AntigravityQuotaTray` nową, uniwersalną nazwą pasującą do publicznego projektu open-source na GitHubie obsługującego równorzędnie wielu dostawców (**Antigravity**, **OpenAI Codex**, a w przyszłości potencjalnie kolejne lokalne agenty CLI) — wraz z automatyczną, bezstratną migracją lokalnych ustawień, historii i wpisu autostartu u dotychczasowych użytkowników.

---

## 2. Kontekst techniczny i stan obecny (miejsca powiązane z obecną nazwą)

1. **Dane użytkownika na dysku (`%LOCALAPPDATA%\AntigravityQuotaTray`):**
   - [SettingsStore.cs](../../AntigravityQuotaTray/Services/SettingsStore.cs), [HistoryStore.cs](../../AntigravityQuotaTray/Services/HistoryStore.cs) oraz `AppLogger.cs` zapisują `settings.json`, `history.jsonl` i logi w `%LOCALAPPDATA%\AntigravityQuotaTray`.
   - **Wymagana migracja:** przy starcie pod nową nazwą aplikacja sprawdza, czy istnieje `%LOCALAPPDATA%\<NowaNazwa>`; jeśli nie istnieje, a istnieje stary katalog `%LOCALAPPDATA%\AntigravityQuotaTray`, automatycznie kopiuje `settings.json` i `history.jsonl`, zachowując ciągłość wykresów i kalibracji.
2. **Autostart w Rejestrze Windows (`HKCU\Software\Microsoft\Windows\CurrentVersion\Run`):**
   - [AutostartManager.cs](../../AntigravityQuotaTray/Services/AutostartManager.cs) zapisuje klucz `"AntigravityQuotaTray"`.
   - **Wymagane czyszczenie:** zapisanie nowej ścieżki pod kluczem `"<NowaNazwa>"` **oraz usunięcie starego wpisu `"AntigravityQuotaTray"`**, aby Windows przy logowaniu nie próbował uruchamiać nieistniejącego starego pliku `.exe`.
3. **Blokada pojedynczej instancji (`Mutex`) i publikacja:**
   - [App.xaml.cs](../../AntigravityQuotaTray/App.xaml.cs) używa `Local\AntigravityQuotaTray_SingleInstance`.
   - Reguła [.agents/rules/publish-exe.md](../../.agents/rules/publish-exe.md) musi zostać zaktualizowana do nowej nazwy projektu i pliku `.exe` (z jednorazowym zatrzymaniem starego procesu `AntigravityQuotaTray` podczas przejścia).
4. **Struktura rozwiązania .NET, UI i repozytorium GitHub:**
   - `AntigravityQuotaTray.sln`, projekty `.csproj`, przestrzenie nazw, tytuły okien (`PopupWindow`, `SessionPopupWindow`), tooltipy w trayu, `README.md` oraz `gh repo rename <NowaNazwa>` na GitHubie (z automatycznymi przekierowaniami starych URL-i).

---

## 3. Warianty nazwy i pytania do decyzji

| Wariant | Nazwa repo / `.exe` | Nazwa w nagłówku UI | Charakterystyka |
| :--- | :--- | :--- | :--- |
| **A (Rekomendowany)** | **`AgentQuotaTray`** | `Agent Quota` / `Agent Sessions` | Od razu komunikuje wsparcie dla agentów kodujących (Antigravity, Codex, ew. Claude Code) i zasobnika systemowego. Świetnie pozycjonuje się na GitHubie. |
| **B** | **`AiQuotaTray`** | `AI Quota` / `AI Sessions` | Maksymalnie prosta, szeroka i natychmiast zrozumiała nazwa ogólna. |
| **C** | **`QuotaPulseTray`** *(lub `TokenPulse`)* | `QuotaPulse` | Bardziej produktowa nazwa łącząca limity (*Quota*) z żywym monitorem przepływu tokenów i HUD-em (*Pulse*). |
| **D** | **`DevQuotaTray`** | `DevQuota` | Podkreśla narzędzie deweloperskie monitorujące subskrypcje AI. |

### Pytania do rozstrzygnięcia:
1. **Wybór nazwy docelowej:** Którą nazwę wybierasz (`AgentQuotaTray`, `AiQuotaTray`, `QuotaPulseTray`, `DevQuotaTray` lub własną)?
2. **Moment przepięcia lokalnego folderu i GitHuba:** Czy zadanie ma od razu wykonać `gh repo rename` na GitHubie i podać komendę zmiany nazwy lokalnego katalogu roboczego po zamknięciu sesji w IDE?

---

## 4. Kryteria akceptacji i weryfikacja (po wyborze nazwy)

- [ ] Rozwiązanie `.sln`, projekty `.csproj`, przestrzenie nazw, nazwa `.exe` oraz `.agents/rules/publish-exe.md` używają nowej nazwy i kompilują się czysto.
- [ ] Testy jednostkowe (w tym migracja `%LOCALAPPDATA%` i czyszczenie starego wpisu autostartu) przechodzą (`dotnet test --verbosity minimal`).
- [ ] Pierwsze uruchomienie nowego `.exe` bezstratnie migruje `settings.json` i `history.jsonl` oraz aktualizuje klucz autostartu.
- [ ] `README.md`, teksty UI i repozytorium GitHub posługują się nową nazwą.
