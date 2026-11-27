# B-02 — Zmiana nazwy projektu, aplikacji i publicznego repozytorium GitHub na uniwersalną (Multi-Provider)

- **Status:** `Do doprecyzowania`
- **Obszar:** `.sln`, `.csproj`, `Namespace`, `Services/` (migracja `%LOCALAPPDATA%` i Autostartu), `.agents/rules/`, `README.md`, repozytorium GitHub
- **Data utworzenia:** `2026-11-27`

---

## 1. Cel zadania

Zastąpienie obecnej, zawężonej nazwy `AntigravityQuotaTray` nową, uniwersalną i chwytliwą nazwą pasującą do publicznego projektu open-source na GitHubie, który na równorzędnych prawach obsługuje wiele narzędzi i subskrypcji AI (**Antigravity**, **OpenAI Codex**, a potencjalnie w przyszłości również np. **Claude Code** / inne lokalne agenty CLI) — wraz z bezstratną migracją lokalnych ustawień, historii oraz wpisu autostartu u dotychczasowych użytkowników.

---

## 2. Kontekst techniczny i stan obecny (miejsca powiązane z obecną nazwą)

Analiza kodu wykazała konkretne punkty, w których zaszyta jest obecna nazwa `AntigravityQuotaTray` i które wymagają bezpiecznej migracji zamiast prostego „znajdź i zamień”:

1. **Dane użytkownika na dysku (`%LOCALAPPDATA%\AntigravityQuotaTray`):**
   - [SettingsStore.cs](../../AntigravityQuotaTray/Services/SettingsStore.cs), [HistoryStore.cs](../../AntigravityQuotaTray/Services/HistoryStore.cs) oraz `AppLogger.cs` zapisują `settings.json`, `history.jsonl` i logi w `%LOCALAPPDATA%\AntigravityQuotaTray`.
   - **Wymagana migracja:** przy starcie pod nową nazwą aplikacja powinna sprawdzić, czy istnieje nowy katalog `%LOCALAPPDATA%\<NowaNazwa>`; jeśli nie istnieje, a istnieje stary `%LOCALAPPDATA%\AntigravityQuotaTray`, automatycznie skopiować/przenieść `settings.json` i `history.jsonl`, aby użytkownicy nie stracili zgromadzonej historii wykresów i kalibracji.
2. **Autostart w Rejestrze Windows (`HKCU\Software\Microsoft\Windows\CurrentVersion\Run`):**
   - [AutostartManager.cs](../../AntigravityQuotaTray/Services/AutostartManager.cs) zapisuje klucz `"AntigravityQuotaTray"`.
   - **Wymagane czyszczenie:** po zmianie nazwy `.exe` `AutostartManager` musi zapisać nową ścieżkę pod kluczem `"<NowaNazwa>"` **oraz usunąć stary wpis `"AntigravityQuotaTray"`**, żeby Windows przy logowaniu nie próbował uruchamiać nieistniejącego starego pliku `.exe` ani dwóch instancji naraz.
3. **Blokada pojedynczej instancji (`Mutex`) i proces przy publikacji:**
   - [App.xaml.cs](../../AntigravityQuotaTray/App.xaml.cs) używa `Local\AntigravityQuotaTray_SingleInstance`.
   - Reguła [.agents/rules/publish-exe.md](../../.agents/rules/publish-exe.md) zatrzymuje proces i publikuje plik wykonywalny — podczas przejścia należy zatrzymać zarówno stary proces `AntigravityQuotaTray`, jak i docelowy `<NowaNazwa>`.
4. **Struktura rozwiązania .NET i UI:**
   - `AntigravityQuotaTray.sln`, katalog i projekt `AntigravityQuotaTray/AntigravityQuotaTray.csproj`, projekt testowy `AntigravityQuotaTray.Tests/AntigravityQuotaTray.Tests.csproj`, przestrzenie nazw `namespace`, `AssemblyName` / `RootNamespace`, tytuły w nagłówkach okien (`PopupWindow`, `SessionPopupWindow`), tooltipy w trayu oraz `README.md`.
5. **Repozytorium GitHub i lokalna ścieżka:**
   - Zmiana nazwy repozytorium na GitHubie (`gh repo rename <NowaNazwa>` — GitHub automatycznie utrzymuje przekierowania HTTP i `git clone` ze starego adresu URL), aktualizacja `git remote set-url origin`, linków i odznak w `README.md` oraz lokalnej nazwy folderu w `c:\Users\magic\Documents\Marcin\Repos\`.

---

## 3. Warianty nazwy i pytania do decyzji

### Proponowane warianty nowej nazwy (czytelne na GitHubie, krótkie jako `.exe`):

| Wariant | Nazwa repo / `.exe` | Nazwa w nagłówku UI | Charakterystyka (Plusy / Minusy) |
| :--- | :--- | :--- | :--- |
| **A (Rekomendowany)** | **`AgentQuotaTray`** | `Agent Quota` / `Agent Sessions` | **Najbardziej trafna merytorycznie:** od razu komunikuje, że chodzi o *agenty kodujące* (Antigravity, Codex, ew. Claude Code) i aplikację w *System Tray*. Krótka, profesjonalna, świetnie pozycjonuje się w wyszukiwarce GitHuba. |
| **B** | **`AiQuotaTray`** | `AI Quota` / `AI Sessions` | Maksymalnie prosta, szeroka i natychmiast zrozumiała dla każdego użytkownika Windowsa, także poza stricte agentami CLI. |
| **C** | **`QuotaPulseTray`** *(lub `TokenPulse`)* | `QuotaPulse` | Bardziej „produktowa / brandowa” nazwa nawiązująca zarówno do limitów (*Quota*), jak i żywego monitora przepływu tokenów oraz HUD-u (*Pulse*). |
| **D** | **`DevQuotaTray`** | `DevQuota` | Podkreśla narzędzie dla programistów monitorujące subskrypcje deweloperskie AI. |

### Pytania do rozstrzygnięcia przed realizacją:
1. **Wybór nazwy docelowej:** Którą nazwę wybierasz (np. `AgentQuotaTray`, `AiQuotaTray`, `QuotaPulseTray` czy własną propozycję)?
2. **Moment zmiany nazwy lokalnego folderu repozytorium:** Ponieważ zmiana nazwy aktywnego katalogu roboczego `c:\Users\magic\Documents\Marcin\Repos\AntigravityQuotaTray` w trakcie otwartego workspace'u w IDE wymaga ponownego otwarcia folderu pod nową ścieżką, czy zadanie ma od razu zmienić również nazwę repo na GitHubie (`gh repo rename`) i na końcu podać komendę przepięcia folderu lokalnego, czy robimy pełny rename na raz?

---

## 4. Kryteria akceptacji i weryfikacja (po wyborze nazwy)

- [ ] Rozwiązanie `.sln`, projekty `.csproj`, przestrzenie nazw, nazwa `.exe` oraz reguła `.agents/rules/publish-exe.md` używają nowej nazwy i kompilują się bez ostrzeżeń.
- [ ] Wszystkie testy jednostkowe (w tym test migracji katalogu danych ze starego `AntigravityQuotaTray` i czyszczenia starego klucza autostartu) przechodzą (`dotnet test --verbosity minimal`).
- [ ] Pierwsze uruchomienie nowej wersji `.exe` automatycznie przenosi `settings.json` i `history.jsonl` z `%LOCALAPPDATA%\AntigravityQuotaTray` do `%LOCALAPPDATA%\<NowaNazwa>` oraz podmienia wpis w `HKCU\...\Run`.
- [ ] `README.md`, teksty UI (`AppStrings.cs`) oraz repozytorium GitHub używają nowej, uniwersalnej nazwy opisującej równorzędne wsparcie dla **Antigravity** i **OpenAI Codex**.
