<#
  2.13. The approval queue end to end, against a pretend Stripe, driven through UI Automation on
  a throwaway data folder.

    .\tools\Smoke\Smoke-Approval.ps1 -Exe <ProfitDjinn.exe> [-DataDir <empty folder>]

  Turns Stripe on (pretend Stripe, PROFITDJINN_STRIPE_FAKE=1, test key), adds a customer (linked
  to Stripe by New Customer), and sets up a recurring invoice that requires approval, starting
  last month: its two dates go to Pending Approval, not to invoices. Then: the card on Invoices,
  Approve Selected on the older one (nothing sent), Hold and Release, Edit to $175, Approve & Send
  (sent once), Create for Review on the next date and Cancel it. Then it closes the app and checks
  the database and the pretend Stripe with Python: two invoices, one sent, nothing pending, the
  cancelled date kept as used. Off-screen, never takes focus. Exits 1 on the first step that does
  not happen.
#>
param(
  [Parameter(Mandatory)] [string] $Exe,
  [string] $DataDir = (Join-Path $env:TEMP ("profitdjinn-approval-" + [guid]::NewGuid().ToString("N")))
)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes

$real = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'ProfitDjinn'
$DataDir = [System.IO.Path]::GetFullPath($DataDir)
if ($DataDir.TrimEnd('\') -ieq $real) { throw "Refusing to run against the real data folder." }
New-Item -ItemType Directory -Force $DataDir | Out-Null
if (Test-Path (Join-Path $DataDir 'app.db')) { throw "$DataDir already has an app.db. Give an empty folder." }
$fake = Join-Path $DataDir 'stripe-fake.json'

function Run-Python([string] $code, [string] $file) {
  $path = Join-Path $DataDir $file
  Set-Content -Path $path -Value $code -Encoding ascii
  & python -I $path @args
}

$seed = @"
import json, sys
state = {"Livemode": False, "Next": 100, "Idempotency": {}, "Invoices": [], "Calls": [], "Offline": False, "Customers": []}
open(sys.argv[1], "w").write(json.dumps(state, indent=2))
"@
Run-Python $seed 'seed.py' $fake
if ($LASTEXITCODE -ne 0) { throw "Could not seed the pretend Stripe." }

$psi = New-Object System.Diagnostics.ProcessStartInfo $Exe
$psi.Arguments = "--page settings:features"
$psi.UseShellExecute = $false
$psi.EnvironmentVariables["PROFITDJINN_DATA_DIR"] = $DataDir
$psi.EnvironmentVariables["PROFITDJINN_OFFSCREEN"] = "1"
$psi.EnvironmentVariables["PROFITDJINN_STRIPE_FAKE"] = "1"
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
$keyField = "Paste a restricted key (rk_...) or secret key (sk_...)"   # Field names the box after its label
function Step([string] $what, [scriptblock] $do) {
  Write-Host -NoNewline "  $what ... "
  & $do
  Write-Host "ok"
}

$today = (Get-Date).Date
$first = (New-Object DateTime $today.Year, $today.Month, 1).AddMonths(-1)   # 1st of last month
$second = $first.AddMonths(1)
$next = $second.AddMonths(1)
function Day([DateTime] $d) { $d.ToString('MMM dd, yyyy', [System.Globalization.CultureInfo]::InvariantCulture) }

try {
  Write-Host "Smoke test on $DataDir"
  Step "turn Stripe on with a test key" {
    Wait-For "Online Payments settings" -type ([System.Windows.Automation.ControlType]::Button) | Out-Null
    Click "Online Payments settings"
    Toggle "Stripe pay-online links"
    Click "Save Changes"
    Wait-Like "Settings saved.*" | Out-Null
    Click "Online Payments settings"
    Type-Into $keyField "rk_test_51SmokeTestKeyNotReal0000000000000000"
    Click "Save Key"
    Wait-Like "Stripe test key saved and working*" | Out-Null
  }
  Step "a customer, added to Stripe" {
    Click "Customers"
    Click "New Customer"
    Wait-For "Save Customer" -type ([System.Windows.Automation.ControlType]::Button) | Out-Null
    Start-Sleep -Milliseconds 500
    Type-Into "Company / Name" "Approval Lawn Co"
    Type-Into "Email" "billing@approval-lawn.example"
    Click "Save Customer"
    Wait-Like "Stripe customer Approval Lawn Co*created and linked to Approval Lawn Co.*" -seconds 15 | Out-Null
    Wait-For "Linked" | Out-Null
  }
  Step "a recurring invoice that needs approval, from $($first.ToString('yyyy-MM-dd'))" {
    Click "Recurring Invoice"
    Wait-For "Save Recurring Invoice" -type ([System.Windows.Automation.ControlType]::Button) | Out-Null
    Start-Sleep -Milliseconds 500
    Type-Into "First Invoice" $first.ToString('yyyy-MM-dd')
    Type-Into "On Day" "1"
    Type-Into "Description" "Lawn care - {month} {year}"
    Type-Into "0.00" "150"
    Toggle "Require approval before each invoice is created"
    Click "Save Recurring Invoice"
    Wait-For "Queue invoices for approval?" | Out-Null
    Click "Save"
    Wait-Like "Recurring invoice for Approval Lawn Co saved. 2 recurring invoices waiting for approval: Approval Lawn Co*" | Out-Null
  }
  Step "Invoices shows them under Pending Approval, and no invoice" {
    Click "Invoices"
    Wait-For "Review All" -type ([System.Windows.Automation.ControlType]::Button) | Out-Null
    Wait-For "0 invoices shown" | Out-Null
    Wait-For "Create for review" -type ([System.Windows.Automation.ControlType]::Button) | Out-Null
    if ((Find-All "Issue now").Count -ne 0) { throw "An approval schedule offered Issue now." }
  }
  Step "Approve Selected on the older one; nothing is sent" {
    Click "Review All"
    Toggle "Select Approval Lawn Co $(Day $first)"
    Click "Approve Selected (1)"
    Wait-For "Approve these invoices?" | Out-Null
    Click "Approve"
    Wait-Like "1 invoice approved: * Nothing was sent." | Out-Null
  }
  Step "Hold and Release the other one" {
    Click "View"
    Wait-For "Pending Invoice" | Out-Null
    Click "Hold"
    Wait-Like "The * invoice for Approval Lawn Co is on hold*" | Out-Null
    Click "Release"
    Wait-Like "The * invoice for Approval Lawn Co was released*" | Out-Null
  }
  Step "Edit it to 175" {
    Click "Edit"
    Wait-For "Save Changes" -type ([System.Windows.Automation.ControlType]::Button) | Out-Null
    Start-Sleep -Milliseconds 300
    Type-Into "0.00" "175"
    Click "Save Changes"
    Wait-Like "Pending invoice for Approval Lawn Co saved*" | Out-Null
    Wait-For "`$175.00" | Out-Null
  }
  Step "Preview shows the draft with no Save PDF or Print" {
    Click "Preview"
    Wait-For "Close" -type ([System.Windows.Automation.ControlType]::Button) | Out-Null
    if ((Find-All "Save PDF").Count -ne 0 -or (Find-All "Print" ([System.Windows.Automation.ControlType]::Button)).Count -ne 0) { throw "A pending invoice can be saved or printed." }
    Click "Close"
  }
  Step "Approve & Send sends it with Stripe" {
    Click "Approve & Send"
    Wait-For "Approve and send this invoice?" | Out-Null
    Click "Approve & Send"        # the dialog's button (the last one found)
    Wait-Like "1 invoice approved and sent with Stripe: *" -seconds 15 | Out-Null
  }
  Step "Create for Review on the next date, then Cancel it" {
    Click "Invoices"
    Click "Create for review"
    Wait-For "Create this invoice for review?" | Out-Null
    Click "Create for Review"
    Wait-Like "The * invoice for Approval Lawn Co is waiting for approval." | Out-Null
    Click "Cancel Invoice"
    Wait-For "Cancel this invoice?" | Out-Null
    Click "Cancel Invoice"        # the dialog's button
    Wait-Like "The $((Day $next) -replace ' 0', ' ') invoice for Approval Lawn Co was cancelled*" | Out-Null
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

Write-Host -NoNewline "  check the database and the pretend Stripe ... "
$check = @"
import json, sqlite3, sys
c = sqlite3.connect(sys.argv[1])
s = json.load(open(sys.argv[2]))
problems = []
totals = c.execute("select (select sum(amount) from invoice_lines l where l.invoice_id = i.id) from invoices i order by date").fetchall()
if totals != [(150.0,), (175.0,)]: problems.append(f"invoice totals: {totals}")
if c.execute("select count(*) from pending_invoices").fetchone()[0] != 0: problems.append("something is still pending")
if c.execute("select count(*) from pending_invoice_lines").fetchone()[0] != 0: problems.append("pending lines left behind")
runs = c.execute("select invoice_id is not null from recurring_invoice_runs order by date").fetchall()
if runs != [(1,), (1,), (0,)]: problems.append(f"runs (approved, approved, cancelled): {runs}")
if c.execute("select require_approval from recurring_invoices").fetchall() != [(1,)]: problems.append("require_approval not saved")
sent = c.execute("select l.local_id from external_links l where l.entity = 'invoice' and l.local_id is not null").fetchall()
second = c.execute("select id from invoices order by date desc limit 1").fetchone()
if sent != [second]: problems.append(f"invoices linked to Stripe: {sent}, expected {second}")
if s["Calls"].count("create-invoice") != 1: problems.append(f"create-invoice calls: {s['Calls'].count('create-invoice')}")
print("; ".join(problems) if problems else "OK")
sys.exit(1 if problems else 0)
"@
Run-Python $check 'check.py' (Join-Path $DataDir 'app.db') $fake
if ($LASTEXITCODE -ne 0) { Write-Host "FAILED" -ForegroundColor Red; exit 1 }
Write-Host "Smoke test passed." -ForegroundColor Green
