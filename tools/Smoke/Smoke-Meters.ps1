<#
  2.14. Meters end to end, driven through UI Automation on a throwaway data folder.

    .\tools\Smoke\Smoke-Meters.ps1 -Exe <ProfitDjinn.exe> [-DataDir <empty folder>]

  Turns Meters on (Settings > Features), adds a customer and a meter that bills the previous
  month at $0.02 with a default quantity of 0, sets last month's usage to 1000 on the Meters
  page, and adds a recurring invoice from the 1st of last month with one fixed line and the
  metered line. That makes two invoices: last month's bills the month before (still $0, so the
  metered line is left off) and this month's bills last month ($20.00). Then the Meters page
  shows last month as Billed. It closes the app and checks the database with Python. Off-screen,
  never takes focus. Exits 1 on the first step that does not happen.
#>
param(
  [Parameter(Mandatory)] [string] $Exe,
  [string] $DataDir = (Join-Path $env:TEMP ("profitdjinn-meters-" + [guid]::NewGuid().ToString("N")))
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
$psi.Arguments = "--page settings:features"
$psi.UseShellExecute = $false
$psi.EnvironmentVariables["PROFITDJINN_DATA_DIR"] = $DataDir
$psi.EnvironmentVariables["PROFITDJINN_OFFSCREEN"] = "1"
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
  # Set the choice by its label without opening the list (Dropdown supports it).
  try { $c.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).SetValue($item) }
  catch { throw "No '$item' in '$combo'." }
  Start-Sleep -Milliseconds 300
}
function Step([string] $what, [scriptblock] $do) {
  Write-Host -NoNewline "  $what ... "
  & $do
  Write-Host "ok"
}

$inv = [System.Globalization.CultureInfo]::InvariantCulture
$today = (Get-Date).Date
$first = (New-Object DateTime $today.Year, $today.Month, 1).AddMonths(-1)   # 1st of last month
$lastMonth = $first.ToString('MMM yyyy', $inv)                                # the month this month's invoice bills
$lastPeriod = $first.ToString('yyyy-MM')
$olderPeriod = $first.AddMonths(-1).ToString('yyyy-MM')                       # what last month's invoice bills

try {
  Write-Host "Smoke test on $DataDir"
  Step "turn Meters on" {
    Wait-For "Features settings" -type ([System.Windows.Automation.ControlType]::Button) | Out-Null
    Click "Features settings"
    Toggle "Meters"
    Click "Save Changes"
    Wait-Like "Settings saved.*" | Out-Null
    Wait-For "Meters" -type ([System.Windows.Automation.ControlType]::Button) | Out-Null
  }
  Step "a customer" {
    Click "Customers"
    Click "New Customer"
    Wait-For "Save Customer" -type ([System.Windows.Automation.ControlType]::Button) | Out-Null
    Start-Sleep -Milliseconds 500
    Type-Into "Company / Name" "Meter Smoke Co"
    Click "Save Customer"
    Wait-For "Add Meter" -type ([System.Windows.Automation.ControlType]::Button) | Out-Null
  }
  Step "a meter from the customer page, billing the previous month" {
    Click "Add Meter"
    Wait-For "Save Meter" -type ([System.Windows.Automation.ControlType]::Button) | Out-Null
    Start-Sleep -Milliseconds 500
    Type-Into "Description" "AI usage"
    Type-Into "Default Quantity" "0"
    Type-Into "Default Unit Price" "0.02"
    Pick "Bills" "The previous month (usage in arrears)"
    Click "Save Meter"
    Wait-Like "Meter 'AI usage' added for Meter Smoke Co.*" | Out-Null
  }
  Step "set $lastMonth to 1000 on the Meters page" {
    Click "Meters"
    Wait-For "New Meter" -type ([System.Windows.Automation.ControlType]::Button) | Out-Null
    Click "Previous month"
    Click "Set AI usage, Meter Smoke Co $lastMonth"
    Wait-For "Set Total" | Out-Null
    Type-Into "Quantity" "1000"
    Click "Save"
    Wait-Like "AI usage for $lastMonth set to `$20.00.*" | Out-Null
  }
  Step "a recurring invoice from $($first.ToString('yyyy-MM-dd')) with a fixed and a metered line" {
    Click "Customers"
    Invoke-Link "Meter Smoke Co"
    Click "Recurring Invoice"
    Wait-For "Save Recurring Invoice" -type ([System.Windows.Automation.ControlType]::Button) | Out-Null
    Start-Sleep -Milliseconds 500
    Type-Into "First Invoice" $first.ToString('yyyy-MM-dd')
    Type-Into "On Day" "1"
    Type-Into "Description" "Hosting - {month} {year}"
    Type-Into "0.00" "50"
    Click "Add Metered Line"
    Wait-For "Meter" -type ([System.Windows.Automation.ControlType]::ComboBox) | Out-Null
    Click "Add Line"            # the dialog's button (the last one found)
    Wait-Like "Metered: AI usage*" | Out-Null
    Click "Save Recurring Invoice"
    Wait-For "Create invoices now?" | Out-Null
    Click "Create 2 Invoices"
    Wait-Like "Recurring invoice for Meter Smoke Co saved. 2 recurring invoices created: INV1001 Meter Smoke Co*" | Out-Null
  }
  Step "the Meters page shows $lastMonth billed, with no Set button" {
    Click "Meters"
    Wait-For "New Meter" -type ([System.Windows.Automation.ControlType]::Button) | Out-Null
    Click "Previous month"
    Wait-For "Billed" | Out-Null
    Start-Sleep -Milliseconds 300
    if ((Find-All "Set AI usage, Meter Smoke Co $lastMonth").Count -ne 0) { throw "A billed month can still be set." }
  }
}
catch {
  Write-Host ""
  Write-Host "FAILED: $($_.Exception.Message)" -ForegroundColor Red
  try {
    $names = foreach ($e in $root.FindAll([System.Windows.Automation.TreeScope]::Descendants, [System.Windows.Automation.Condition]::TrueCondition)) { $e.Current.Name }
    Write-Host ("On screen: " + (($names | Where-Object { $_ } | Select-Object -Unique) -join ' | '))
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
last, older = sys.argv[2], sys.argv[3]
problems = []
inv = c.execute("select id from invoices order by date").fetchall()
if len(inv) != 2: problems.append(f"invoices: {len(inv)}")
else:
    a = c.execute("select description, amount from invoice_lines where invoice_id = ? order by id", inv[0]).fetchall()
    b = c.execute("select description, amount from invoice_lines where invoice_id = ? order by id", inv[1]).fetchall()
    if [x[1] for x in a] != [50.0]: problems.append(f"first invoice lines: {a}")
    if [x[1] for x in b] != [50.0, 20.0] or b[1][0] != "AI usage": problems.append(f"second invoice lines: {b}")
    row = c.execute("select billed_quantity, billed_amount, invoice_id from meter_periods where period = ?", (last,)).fetchone()
    if row != (1000.0, 20.0, inv[1][0]): problems.append(f"{last} meter row: {row}")
    if c.execute("select count(*) from meter_periods where period = ? and invoice_id is not null", (older,)).fetchone()[0]:
        problems.append(f"{older} was marked billed though it came to 0")
if c.execute("select count(*) from recurring_invoice_lines where meter_id is not null").fetchone()[0] != 1: problems.append("metered line not saved")
if c.execute("select count(*) from recurring_invoice_runs where invoice_id is not null").fetchone()[0] != 2: problems.append("runs")
if c.execute("select value from settings where key = 'meters_enabled'").fetchone() != ("true",): problems.append("meters_enabled not saved")
print("; ".join(problems) if problems else "OK")
sys.exit(1 if problems else 0)
"@
Run-Python $check 'check.py' (Join-Path $DataDir 'app.db') $lastPeriod $olderPeriod
if ($LASTEXITCODE -ne 0) { Write-Host "FAILED" -ForegroundColor Red; exit 1 }
Write-Host "Smoke test passed." -ForegroundColor Green
