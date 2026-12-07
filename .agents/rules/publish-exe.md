---
trigger: always_on
---

# Publish Executable After Task

Whenever you finish a coding task that modifies the `AntigravityQuotaTray` application:
1. Run `dotnet test AntigravityQuotaTray.sln --verbosity minimal` and ensure all tests pass.
2. Stop any running `AntigravityQuotaTray` process so the binary is not locked.
3. Publish the Release build to the `publish` folder in the repository root:
   `dotnet publish AntigravityQuotaTray\AntigravityQuotaTray.csproj -c Release -r win-x64 -o publish --verbosity minimal`
4. **Launching after publish — distinguish Antigravity vs. Codex:**
   - **When running in Antigravity:** **DO NOT** launch `publish\AntigravityQuotaTray.exe` (neither via `Start-Process` nor via `explorer.exe`). Antigravity's shell executes on a hidden/non-interactive Windows desktop, so any GUI process started from it becomes an invisible instance that holds the single-instance `Mutex` and prevents the user from launching the app from their shortcut. Leave the process stopped after step 3 and tell the user to start it via their shortcut.
   - **When running in OpenAI Codex:** **Always** launch `publish\AntigravityQuotaTray.exe` as a detached GUI process in the user session after publishing (unconditionally, regardless of whether it was running before), using an absolute path and `publish` as the working directory:
     ```powershell
     $publishDir = (Resolve-Path "publish").Path
     $exePath = Join-Path $publishDir "AntigravityQuotaTray.exe"
     Start-Process -FilePath $exePath -WorkingDirectory $publishDir
     Start-Sleep -Seconds 1
     Get-Process -Name "AntigravityQuotaTray" -ErrorAction SilentlyContinue | Select-Object Id, ProcessName, Path
     ```
5. **Codex only:** Verify in a **separate shell command** (after the launch command exits) that `AntigravityQuotaTray` survived shell termination and that its `Path` matches `publish\AntigravityQuotaTray.exe` (confirming it stayed alive without being killed by the shell's job object, a `Mutex` conflict, or a missing dependency):
   ```powershell
   Get-Process -Name "AntigravityQuotaTray" -ErrorAction SilentlyContinue | Select-Object Id, ProcessName, Path
   ```
   If the process did not survive `Start-Process`, launch it via Windows Explorer (`explorer.exe`) so it detaches into the user's desktop session, then re-verify with `Get-Process` in a separate command:
   ```powershell
   $exePath = (Resolve-Path "publish\AntigravityQuotaTray.exe").Path
   Start-Process -FilePath "explorer.exe" -ArgumentList "`"$exePath`""
   Start-Sleep -Seconds 1
   Get-Process -Name "AntigravityQuotaTray" -ErrorAction SilentlyContinue | Select-Object Id, ProcessName, Path
   ```
