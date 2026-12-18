<#
  2.16. The idle lock, driven through UI Automation on a throwaway data folder.

    .\tools\Smoke\Smoke-Lock216.ps1 -Exe <ProfitDjinn.exe> [-DataDir <empty folder>]

  Sets a PIN in Settings > Security, checks "Lock after" appears at 15 minutes, saves 5, leaves an
  unsaved change on the page and waits: with PROFITDJINN_IDLE_SECONDS=1 (honoured only with
  PROFITDJINN_DATA_DIR) the minutes count as seconds, so the app locks within a few seconds.
  Unlocks with the PIN and checks the unsaved change is still on the page, then sets Never and
  checks it stays unlocked. Checks the database with Python. Off-screen, never takes focus.

  -Keys also types with real keystrokes after the lock fires (Tab, letters, Enter) and checks they
  reach only the PIN box, never the form beneath. The window is then on screen and takes focus for
  a few seconds; run it before a release, after telling Jon.
#>
param(
  [Parameter(Mandatory)] [string] $Exe,
  [switch] $Keys,
  [string] $DataDir = (Join-Path $env:TEMP ("profitdjinn-lock216-" + [guid]::NewGuid().ToString("N")))
)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes

$real = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'ProfitDjinn'
$DataDir = [System.IO.Path]::GetFullPath($DataDir)
if ($DataDir.TrimEnd('\') -ieq $real) { throw "Refusing to run against the real data folder." }
New-Item -ItemType Directory -Force $DataDir | Out-Null
if (Test-Path (Join-Path $DataDir 'app.db')) { throw "$DataDir already has an app.db. Give an empty folder." }

function Run-Python([string] $code, [string] $file) {
  $path = Join-Path $DataDir $file
  Set-Content -Path $path -Value $code -Encoding ascii
  & python -I $path @args
}



$psi = New-Object System.Diagnostics.ProcessStartInfo $Exe
$psi.Arguments = "--page settings"
$psi.EnvironmentVariables["PROFITDJINN_IDLE_SECONDS"] = "1"   # test runs only: idle minutes count as seconds
$psi.UseShellExecute = $false
$psi.EnvironmentVariables["PROFITDJINN_DATA_DIR"] = $DataDir
if (-not $Keys) { $psi.EnvironmentVariables["PROFITDJINN_OFFSCREEN"] = "1" }
$proc = [System.Diagnostics.Process]::Start($psi)
for ($i = 0; $i -lt 80 -and $proc.MainWindowHandle -eq 0; $i++) { Start-Sleep -Milliseconds 250; $proc.Refresh() }
if ($proc.MainWindowHandle -eq 0) { throw "No window." }
if ($proc.MainWindowTitle -notlike '*test data*') { $proc.Kill(); throw "App ignored PROFITDJINN_DATA_DIR." }
$root = [System.Windows.Automation.AutomationElement]::FromHandle($proc.MainWindowHandle)

function Find-All([string] $name, $type = $null) {
  $cond = New-Object System.Windows.Automation.PropertyCondition ([System.Windows.Automation.AutomationElement]::NameProperty), $name
  if ($type) {
    $typeCond = New-Object System.Windows.Automation.PropertyCondition ([System.Windows.Automation.AutomationElement]::ControlTypeProperty), $type
    $cond = New-Object System.Windows.Automation.AndCondition $cond, $typeCond
  }
  return $root.FindAll([System.Windows.Automation.TreeScope]::Descendants, $cond)
}
function Wait-For([string] $name, [int] $seconds = 10, $type = $null) {
  for ($i = 0; $i -lt $seconds * 4; $i++) {
    $found = Find-All $name $type
    if ($found.Count -gt 0) { return $found[$found.Count - 1] }
    Start-Sleep -Milliseconds 250
  }
  throw "Timed out waiting for '$name'."
}
function Wait-Like([string] $pattern, [int] $seconds = 10) {
  for ($i = 0; $i -lt $seconds * 4; $i++) {
    foreach ($e in $root.FindAll([System.Windows.Automation.TreeScope]::Descendants, [System.Windows.Automation.Condition]::TrueCondition)) {
      if ($e.Current.Name -like $pattern) { return $e }
    }
    Start-Sleep -Milliseconds 250
  }
  throw "Timed out waiting for text like '$pattern'."
}
function Click([string] $name) {
  $e = Wait-For $name -type ([System.Windows.Automation.ControlType]::Button)
  $e.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
  Start-Sleep -Milliseconds 400
}
function Type-Into([string] $name, [string] $text) {
  $e = Wait-For $name -type ([System.Windows.Automation.ControlType]::Edit)
  $e.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).SetValue($text)
}
function Toggle([string] $name) {
  (Wait-For $name -type ([System.Windows.Automation.ControlType]::CheckBox)).GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern).Toggle()
  Start-Sleep -Milliseconds 300
}
function Invoke-Link([string] $name) {
  $e = Wait-For $name -type ([System.Windows.Automation.ControlType]::Hyperlink)
  $e.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
  Start-Sleep -Milliseconds 400
}
function Choose-Radio([string] $name) {
  $e = Wait-For $name -type ([System.Windows.Automation.ControlType]::RadioButton)
  $e.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select()
  Start-Sleep -Milliseconds 300
}
function Pick([string] $combo, [string] $item) {
  $c = Wait-For $combo -type ([System.Windows.Automation.ControlType]::ComboBox)
  try { $c.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).SetValue($item) }
  catch { throw "No '$item' in '$combo'." }
  Start-Sleep -Milliseconds 300
}
function Choice-Of([string] $combo) {
  (Wait-For $combo -type ([System.Windows.Automation.ControlType]::ComboBox)).GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).Current.Value
}
function Value-Of([string] $name) {
  (Wait-For $name -type ([System.Windows.Automation.ControlType]::Edit)).GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).Current.Value
}
function Step([string] $what, [scriptblock] $do) {
  Write-Host -NoNewline "  $what ... "
  & $do
  Write-Host "ok"
}


Add-Type -AssemblyName System.Windows.Forms
Add-Type @"
using System;
using System.Runtime.InteropServices;
public static class SmokeWin216 {
  [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr hwnd);
}
"@
function Is-Locked { (Find-All "Unlock" ([System.Windows.Automation.ControlType]::Button)).Count -gt 0 }

try {
  Write-Host "Smoke test on $DataDir"
  Step "set a PIN in Settings > Security" {
    Wait-For "Security & Lock Screen settings" -type ([System.Windows.Automation.ControlType]::Button) | Out-Null
    Click "Security & Lock Screen settings"
    if ((Find-All "Lock after" ([System.Windows.Automation.ControlType]::ComboBox)).Count -gt 0) { throw "Lock after shows with no password set." }
    Type-Into "Password or PIN" "4821"
    Type-Into "Confirm" "4821"
    Click "Set Password"
    Wait-Like "App PIN saved*" | Out-Null
  }
  Step "Lock after shows 15 minutes; save 5" {
    $v = Choice-Of "Lock after"
    if ($v -ne "15 minutes") { throw "Lock after is '$v'." }
    Pick "Lock after" "5 minutes"
    Click "Save Changes"
    Start-Sleep -Milliseconds 500
  }
  Step "an unsaved change, then idle: the app locks itself" {
    Pick "Lock after" "30 minutes"            # left unsaved on purpose
    for ($i = 0; $i -lt 40 -and -not (Is-Locked); $i++) { Start-Sleep -Milliseconds 250 }
    if (-not (Is-Locked)) { throw "Not locked after 10 s idle (5 test seconds)." }
  }
  Step "unlock with the PIN: the page kept the unsaved change" {
    Type-Into "Password or PIN" "4821"
    Click "Unlock"
    Start-Sleep -Milliseconds 300
    if (Is-Locked) { throw "Still locked." }
    $v = Choice-Of "Lock after"
    if ($v -ne "30 minutes") { throw "The page was rebuilt: Lock after is '$v'." }
  }
  if ($Keys) { Step "real keys after the lock reach only the PIN box" {
    Click "Business settings"
    Type-Into "Business name" "Keep Me"
    [SmokeWin216]::SetForegroundWindow($proc.MainWindowHandle) | Out-Null
    (Wait-For "Business name" -type ([System.Windows.Automation.ControlType]::Edit)).SetFocus()
    [System.Windows.Forms.SendKeys]::SendWait("{END}")
    for ($i = 0; $i -lt 60 -and -not (Is-Locked); $i++) { Start-Sleep -Milliseconds 250 }
    if (-not (Is-Locked)) { throw "Not locked." }
    [SmokeWin216]::SetForegroundWindow($proc.MainWindowHandle) | Out-Null
    [System.Windows.Forms.SendKeys]::SendWait("ZZ{TAB}{TAB}{TAB}QQ{TAB}%{LEFT}{F5}{ENTER}")
    Wait-Like "That password or PIN is not right*" | Out-Null
    Type-Into "Password or PIN" "4821"
    Click "Unlock"
    Start-Sleep -Milliseconds 300
    $v = Value-Of "Business name"
    if ($v -ne "Keep Me") { throw "The form beneath changed: Business name is '$v'." }
  } }
  Step "Never: stays unlocked" {
    Click "Security & Lock Screen settings"
    Pick "Lock after" "Never"
    Click "Save Changes"
    Start-Sleep -Seconds 8
    if (Is-Locked) { throw "Locked with Never." }
  }
} catch {
  Write-Host ""
  Write-Host "FAILED: $($_.Exception.Message)" -ForegroundColor Red
  if (-not $proc.HasExited) { $proc.Kill() }
  exit 1
}
if (-not $proc.HasExited) { $proc.CloseMainWindow() | Out-Null; if (-not $proc.WaitForExit(10000)) { $proc.Kill() } }
Start-Sleep -Milliseconds 500

$check = @"
import sqlite3, sys
c = sqlite3.connect(sys.argv[1])
v = c.execute("select value from settings where key = 'lock_idle_minutes'").fetchall()
h = c.execute("select value from settings where key = 'app_password_hash'").fetchone()[0]
problems = []
if v != [("0",)]: problems.append(f"lock_idle_minutes {v}")
if not h.startswith("pbkdf2_sha256$"): problems.append("no PIN hash")
print("; ".join(problems) if problems else "OK")
"@
$result = Run-Python $check 'check.py' (Join-Path $DataDir 'app.db')
if ($result -ne "OK") { Write-Host "FAILED: $result" -ForegroundColor Red; exit 1 }
Write-Host "Smoke test passed." -ForegroundColor Green
