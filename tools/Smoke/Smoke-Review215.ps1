<#
  2.15 (review round 2). Payment types, a customer's preferred type, an item's default service
  dates and the This Month button, driven through UI Automation on a throwaway data folder.

    .\tools\Smoke\Smoke-Review215.ps1 -Exe <ProfitDjinn.exe> [-DataDir <empty folder>]

  Adds a payment type "Zelle", a customer who pays by it, a service item billed for last month.
  A new invoice for that customer starts on Zelle; typing the item's exact name fills its price
  and last month's dates; a second line gets This Month. Record Payment starts on Zelle. Then it
  closes the app and checks the database with Python. Off-screen, never takes focus. Exits 1 on
  the first step that does not happen.

  -Keys types the item's name with real keystrokes and picks it from the suggestion list with Enter
  (the list opens only while the box has keyboard focus). The window is then on screen and takes
  focus for a few seconds; run it before a release, after telling Jon.
#>
param(
  [Parameter(Mandatory)] [string] $Exe,
  [switch] $Keys,
  [string] $DataDir = (Join-Path $env:TEMP ("profitdjinn-r215-" + [guid]::NewGuid().ToString("N")))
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
Add-Type @"
using System;
using System.Runtime.InteropServices;
public static class SmokeWin215 {
  [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr hwnd);
}
"@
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

$today = (Get-Date).Date
$thisMonth = New-Object DateTime $today.Year, $today.Month, 1
$lastMonth = $thisMonth.AddMonths(-1)

try {
  Write-Host "Smoke test on $DataDir"
  Step "add the payment type Zelle in Settings" {
    Wait-For "Payment Types settings" -type ([System.Windows.Automation.ControlType]::Button) | Out-Null
    Click "Payment Types settings"
    Wait-For "Card" | Out-Null
    Type-Into "New payment type" "Zelle"
    Click "Add Type"
    Wait-For "Payment type 'Zelle' added." | Out-Null
  }
  Step "a customer who pays by Zelle" {
    Click "Customers"
    Click "New Customer"
    Wait-For "Save Customer" -type ([System.Windows.Automation.ControlType]::Button) | Out-Null
    Start-Sleep -Milliseconds 500
    Type-Into "Company / Name" "Smoke Zelle Co"
    Pick "Preferred Payment Method" "Zelle"
    Click "Save Customer"
    Wait-For "Customer 'Smoke Zelle Co' created." | Out-Null
    Wait-For "Pays By" | Out-Null
  }
  Step "a service item billed for last month" {
    Click "Items"
    Click "New Item"
    Wait-For "Save Item" -type ([System.Windows.Automation.ControlType]::Button) | Out-Null
    Type-Into "Description" "Monthly hosting"
    Type-Into "Default Price ($)" "50"
    Pick "Default Service Dates" "Last month (in arrears)"
    Click "Save Item"
    Wait-For "Item 'Monthly hosting' created." | Out-Null
    Wait-For "Last month (in arrears)" | Out-Null
  }
  Step "a new invoice starts on the customer's Zelle" {
    Click "Invoices"
    Click "New Invoice"
    Wait-For "Save Invoice" -type ([System.Windows.Automation.ControlType]::Button) | Out-Null
    Start-Sleep -Milliseconds 500
    Type-Into "Customer" "Smoke Zelle Co"
    Start-Sleep -Milliseconds 300
    $m = Choice-Of "Payment Method"
    if ($m -ne "Zelle") { throw "Payment Method is '$m', not Zelle." }
  }
  Step "typing the item's name fills its price and last month's dates" {
    Click "Add Line"
    if ($Keys) {
      [SmokeWin215]::SetForegroundWindow($proc.MainWindowHandle) | Out-Null
      (Wait-For "Description" -type ([System.Windows.Automation.ControlType]::Edit)).SetFocus()
      Start-Sleep -Milliseconds 300
      Add-Type -AssemblyName System.Windows.Forms
      [System.Windows.Forms.SendKeys]::SendWait("host")
      Wait-For "Matching items" | Out-Null
      [System.Windows.Forms.SendKeys]::SendWait("{DOWN}{ENTER}")   # nothing is preselected: Enter alone picks nothing
      Start-Sleep -Milliseconds 500
      if ((Value-Of "Description") -ne "Monthly hosting") { throw "Picking from the list gave '$(Value-Of "Description")'." }
    }
    else { Type-Into "Description" "Monthly hosting" }   # the exact name fills it in too
    Start-Sleep -Milliseconds 300
    $p = Value-Of "0.00"
    if ($p -notin "50.00", "50") { throw "The price is '$p', not 50." }
    $from = Value-Of "Service from"
    if ($from -ne $lastMonth.ToString('yyyy-MM-dd')) { throw "Service from is '$from', not $($lastMonth.ToString('yyyy-MM-dd'))." }
  }
  # Only an exact-name fill is taken back; a line picked from the list (-Keys) is the user's choice.
  if (-not $Keys) { Step "the fill is taken back when the name is shortened, and kept when it is added to" {
    Type-Into "Description" "Monthly host"
    Start-Sleep -Milliseconds 300
    if ((Value-Of "0.00") -ne "" -or (Value-Of "Service from") -ne "") { throw "The fill was not taken back (price '$(Value-Of "0.00")', from '$(Value-Of "Service from")')." }
    Type-Into "Description" "Monthly hosting"
    Start-Sleep -Milliseconds 300
    Type-Into "Description" "Monthly hosting - extra"
    Start-Sleep -Milliseconds 300
    if ((Value-Of "0.00") -notin "50.00", "50" -or (Value-Of "Service from") -ne $lastMonth.ToString('yyyy-MM-dd')) { throw "Adding to the name dropped the fill." }
    Type-Into "Description" "Monthly hosting"
    Start-Sleep -Milliseconds 300
    if ((Value-Of "0.00") -notin "50.00", "50") { throw "The price changed going back to the name." }
  } }
  Step "a second line gets This Month" {
    Click "Add Line"
    Type-Into "Description" "Site visit"
    Type-Into "0.00" "80"
    Click "Service dates"
    Click "This Month"
    Click "Save Invoice"
    Wait-Like "Invoice * created." | Out-Null
  }
  Step "Record Payment starts on Zelle" {
    Click "Record Payment"
    Wait-For "Payment Method" | Out-Null
    $m = Choice-Of "Payment Method"
    if ($m -ne "Zelle") { throw "Record Payment starts on '$m', not Zelle." }
    Click "Record Payment"       # the dialog's button (the last one found)
    Wait-Like "Payment of `$130.00 recorded.*" | Out-Null
    Wait-For "Zelle" | Out-Null
  }
}
catch {
  Write-Host ""
  Write-Host "FAILED: $($_.Exception.Message)" -ForegroundColor Red
  try {
    $names = foreach ($e in $root.FindAll([System.Windows.Automation.TreeScope]::Descendants, [System.Windows.Automation.Condition]::TrueCondition)) { $e.Current.Name }
    $names | Where-Object { $_ } | Select-Object -Unique | Set-Content (Join-Path $DataDir 'failure-names.txt')
    Write-Host "Visible text: $(Join-Path $DataDir 'failure-names.txt')"
  } catch { }
  if (-not $proc.HasExited) { $proc.Kill() }
  exit 1
}
finally {
  if (-not $proc.HasExited) { $proc.CloseMainWindow() | Out-Null; Start-Sleep -Seconds 2; if (-not $proc.HasExited) { $proc.Kill() } }
}

Write-Host -NoNewline "  check the database ... "
$check = @"
import sqlite3, sys
c = sqlite3.connect(sys.argv[1])
this, last_from, last_to = sys.argv[2], sys.argv[3], sys.argv[4]
problems = []
types = [r[0] for r in c.execute("select code from payment_types order by position, id")]
if types != ["cash", "check", "venmo", "ach", "credit_card", "other", "zelle"]: problems.append(f"payment types {types}")
pref = c.execute("select method from customer_payment_pref").fetchall()
if pref != [("zelle",)]: problems.append(f"preferred {pref}")
method = c.execute("select method from invoice_payment_method").fetchall()
if method != [("zelle",)]: problems.append(f"invoice method {method}")
item = c.execute("select d.service_dates from service_item_dates d join service_items i on i.id = d.item_id").fetchall()
if item != [("previous",)]: problems.append(f"item dates {item}")
lines = c.execute("select l.description, l.amount, s.service_start, s.service_end from invoice_lines l left join invoice_line_service s on s.line_id = l.id order by l.id").fetchall()
if lines != [("Monthly hosting", 50.0, last_from, last_to), ("Site visit", 80.0, this, sys.argv[5])]: problems.append(f"lines {lines}")
pays = c.execute("select amount, method from payments").fetchall()
if pays != [(130.0, "zelle")]: problems.append(f"payments {pays}")
print("; ".join(problems) if problems else "OK")
"@
$thisEnd = $thisMonth.AddMonths(1).AddDays(-1).ToString('yyyy-MM-dd')
$lastEnd = $thisMonth.AddDays(-1).ToString('yyyy-MM-dd')
$result = Run-Python $check 'check.py' (Join-Path $DataDir 'app.db') $thisMonth.ToString('yyyy-MM-dd') $lastMonth.ToString('yyyy-MM-dd') $lastEnd $thisEnd
if ($result -ne "OK") { Write-Host "FAILED: $result" -ForegroundColor Red; exit 1 }
Write-Host "ok"
Write-Host "Smoke test passed." -ForegroundColor Green
