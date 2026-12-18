<#
  2.10. Stripe pay-online links end to end, against a pretend Stripe, driven through UI
  Automation on a throwaway data folder.

    .\tools\Smoke\Smoke-Stripe.ps1 -Exe <ProfitDjinn.exe> [-DataDir <empty folder>]

  No network and no Stripe account: PROFITDJINN_STRIPE_FAKE=1 (honoured only with
  PROFITDJINN_DATA_DIR) makes the app talk to a pretend Stripe kept in stripe-fake.json in the
  data folder. The script seeds that file with a Stripe customer "Smoke Plumbing, LLC", then:
  turns Expenses and Stripe on, saves a test key, creates an invoice for a new local customer
  typed with a typo ("Smoke Plumbng"), sends it with Stripe, and must be offered the existing
  Stripe customer instead of creating a duplicate. It links that one, sends, pays the invoice in
  the pretend Stripe, presses Sync with Stripe, and checks the Match Customers page. Then it
  closes the app and checks the database and the pretend Stripe with Python. Off-screen, never
  takes focus. Exits 1 on the first step that does not happen.
#>
param(
  [Parameter(Mandatory)] [string] $Exe,
  [string] $DataDir = (Join-Path $env:TEMP ("profitdjinn-stripe-" + [guid]::NewGuid().ToString("N")))
)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes

$real = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'ProfitDjinn'
$DataDir = [System.IO.Path]::GetFullPath($DataDir)
if ($DataDir.TrimEnd('\') -ieq $real) { throw "Refusing to run against the real data folder." }
New-Item -ItemType Directory -Force $DataDir | Out-Null
if (Test-Path (Join-Path $DataDir 'app.db')) { throw "$DataDir already has an app.db. Give an empty folder." }
$fake = Join-Path $DataDir 'stripe-fake.json'

# Windows PowerShell mangles quotes in a `python -c` argument, so each snippet runs from a file.
function Run-Python([string] $code, [string] $file) {
  $path = Join-Path $DataDir $file
  Set-Content -Path $path -Value $code -Encoding ascii
  & python -I $path @args
}

# The pretend Stripe account already has the customer, under a slightly different name.
$seed = @"
import json, sys
state = {"Livemode": False, "Next": 100, "Idempotency": {}, "Invoices": [], "Calls": [], "Offline": False,
         "Customers": [
           {"Id": "cus_seedplumb", "Name": "Smoke Plumbing, LLC", "Email": "office@smokeplumbing.example", "Phone": "", "Created": "2026-01-05T00:00:00Z", "Tag": None},
           {"Id": "cus_seedbakery", "Name": "Zed Bakery", "Email": "zed@bakery.example", "Phone": "", "Created": "2026-01-06T00:00:00Z", "Tag": None}]}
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
function Pick([string] $combo, [string] $item) {
  $c = Wait-For $combo -type ([System.Windows.Automation.ControlType]::ComboBox)
  try { $c.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).SetValue($item) }
  catch { throw "No '$item' in '$combo'." }
  Start-Sleep -Milliseconds 300
}
function Step([string] $what, [scriptblock] $do) {
  Write-Host -NoNewline "  $what ... "
  & $do
  Write-Host "ok"
}

try {
  Write-Host "Smoke test on $DataDir"
  Step "turn Expenses and Stripe on" {
    Wait-For "Track expenses" -type ([System.Windows.Automation.ControlType]::CheckBox) | Out-Null
    Toggle "Track expenses"
    Click "Online Payments settings"
    Toggle "Stripe pay-online links"
    Click "Save Changes"
    Wait-Like "Settings saved.*" | Out-Null
  }
  Step "a publishable key is refused, a test key is saved" {
    Click "Online Payments settings"
    Type-Into $keyField "pk_test_NotASecretKey000000000000"
    Click "Save Key"
    Wait-Like "*publishable*" | Out-Null
    Type-Into $keyField "rk_test_51SmokeTestKeyNotReal0000000000000000"
    Click "Save Key"
    Wait-Like "Stripe test key saved and working*" | Out-Null
    Wait-Like "Key saved on this computer:*test mode*" | Out-Null
  }
  Step "invoice for a new customer whose name has a typo" {
    Click "Invoices"
    Wait-For "Sync with Stripe" -type ([System.Windows.Automation.ControlType]::Button) | Out-Null
    Click "New Invoice"
    Wait-For "Save Invoice" -type ([System.Windows.Automation.ControlType]::Button) | Out-Null
    Start-Sleep -Milliseconds 500
    Type-Into "Customer" "Smoke Plumbng"
    Click "Add Customer"
    Wait-For "Company / Name" -type ([System.Windows.Automation.ControlType]::Edit) | Out-Null
    Click "Add Customer"          # the dialog's button (the last one found)
    Wait-For "Customer 'Smoke Plumbng' created." | Out-Null
    Click "Add Line"
    Type-Into "Description" "Water heater flush"
    Type-Into "0.00" "120"
    Click "Save Invoice"
    $script:number = ((Wait-Like "Invoice * created.").Current.Name -split ' ')[1]
  }
  Step "Match Customers to Stripe suggests the existing customer" {
    Click "Settings"
    Click "Online Payments settings"
    Click "Match Customers to Stripe"
    Wait-For "Smoke Plumbing, LLC" -seconds 15 | Out-Null
    Wait-For "Likely match" | Out-Null
    Wait-For "Link" -type ([System.Windows.Automation.ControlType]::Button) | Out-Null
    if ((Find-All "Zed Bakery").Count -ne 0) { throw "An unrelated Stripe customer was suggested." }
    Click "Invoices"
    Invoke-Link $script:number
  }
  Step "Create & Send with Stripe offers the existing Stripe customer, not a new one" {
    Click "Create & Send with Stripe"
    Wait-For "Use Selected" -type ([System.Windows.Automation.ControlType]::Button) | Out-Null
    Wait-For "Create a new Stripe customer" -type ([System.Windows.Automation.ControlType]::RadioButton) | Out-Null
    Choose-Radio "Use Stripe customer Smoke Plumbing, LLC office@smokeplumbing.example"
    if ((Find-All "Use Stripe customer Zed Bakery zed@bakery.example").Count -ne 0) { throw "An unrelated Stripe customer was offered." }
    Click "Use Selected"
    Wait-Like "Smoke Plumbng is now linked to Stripe customer*" | Out-Null
  }
  Step "the send dialog names who Stripe bills, then sends" {
    Wait-For "BILLING IN STRIPE" | Out-Null
    Wait-For "Smoke Plumbing, LLC" | Out-Null
    Click "Create & Send"
    Wait-Like "Invoice * sent with Stripe for `$120.00*" | Out-Null
    Wait-For "Waiting in Stripe" | Out-Null
    Wait-For "Copy Link" -type ([System.Windows.Automation.ControlType]::Button) | Out-Null
  }
  Step "the PDF preview opens with the pay link on it" {
    Click "Preview"
    Wait-For "Save PDF" -type ([System.Windows.Automation.ControlType]::Button) | Out-Null
    Click "Close"
  }
  Step "the customer pays online; Sync with Stripe records it" {
    $pay = @"
import json, sys
p = sys.argv[1]; s = json.load(open(p))
inv = [i for i in s["Invoices"] if i["Status"] == "open"]
assert len(inv) == 1, inv
i = inv[0]
total = sum(l["AmountCents"] for l in i["Lines"])
i["Payments"].append({"Id": "inpay_smoke1", "Amount": total, "PaidAt": "2026-12-04T15:00:00Z", "PaymentIntent": "pi_smoke1", "Fee": 378})
i["Status"] = "paid"
open(p, "w").write(json.dumps(s, indent=2))
"@
    Run-Python $pay 'pay.py' $fake
    if ($LASTEXITCODE -ne 0) { throw "Could not pay in the pretend Stripe." }
    Click "Invoices"
    Click "Sync with Stripe"
    Wait-Like "1 Stripe payment recorded:*Smoke Plumbng*1 Stripe fee recorded as an expense.*" -seconds 15 | Out-Null
  }
  Step "a second sync finds nothing new" {
    Click "Sync with Stripe"
    Wait-For "Stripe is up to date: no new payments or changes." -seconds 15 | Out-Null
  }
  Step "a recurring schedule set to send with Stripe sends its first invoice" {
    $today = (Get-Date).Date
    Click "Customers"
    Invoke-Link "Smoke Plumbng"
    Click "Recurring Invoice"
    Wait-For "Save Recurring Invoice" -type ([System.Windows.Automation.ControlType]::Button) | Out-Null
    Start-Sleep -Milliseconds 500
    Type-Into "First Invoice" $today.ToString('yyyy-MM-dd')
    Type-Into "On Day" ([string]$today.Day)
    Type-Into "Description" "Monthly service - {month} {year}"
    Type-Into "0.00" "60"
    Toggle "Send each invoice with Stripe automatically"
    Click "Save Recurring Invoice"
    Wait-For "Create invoices now?" | Out-Null
    Click "Create 1 Invoice"
    Wait-Like "1 recurring invoice sent with Stripe:*" -seconds 15 | Out-Null
  }
  Step "an invoice edited in the Stripe Dashboard comes back on Sync with Stripe (2.12)" {
    # As Stripe does on "Edit invoice": a new invoice with the edited lines, the original voided.
    $revise = @"
import json, sys
p = sys.argv[1]; s = json.load(open(p))
old = [i for i in s["Invoices"] if i["Status"] == "open"]
assert len(old) == 1, old
old = old[0]
rev = dict(old, Id="in_smokerev", Number=old["Number"] + "-R", Payments=[], LatestRevision=None, Adjustment=0,
           Lines=[dict(old["Lines"][0], AmountCents=7500, UnitCents=7500)])
s["Invoices"].append(rev)
old["Status"] = "void"; old["LatestRevision"] = "in_smokerev"
open(p, "w").write(json.dumps(s, indent=2))
"@
    Run-Python $revise 'revise.py' $fake
    if ($LASTEXITCODE -ne 0) { throw "Could not revise in the pretend Stripe." }
    Click "Invoices"
    Click "Sync with Stripe"
    Wait-Like "*was edited in Stripe: its lines were copied here (now `$75.00*" -seconds 15 | Out-Null
  }
  Step "a line changed here is sent to Stripe from the invoice card, after a confirm (2.12)" {
    Click "Customers"
    Invoke-Link "Smoke Plumbng"
    Invoke-Link "INV1002"
    Click "Edit"
    Wait-For "Save Invoice" -type ([System.Windows.Automation.ControlType]::Button) | Out-Null
    Start-Sleep -Milliseconds 500
    Type-Into "0.00" "90"
    Click "Save Invoice"
    Wait-Like "Invoice INV1002 updated. Stripe still asks for the old amount*" | Out-Null
    Wait-For "Changed here" | Out-Null
    Click "Sync with Stripe"      # the Online Payment card's Sync (accessible name)
    Wait-Like "Voids the Stripe invoice and sends a new one; Stripe emails the customer a new link.*" -seconds 15 | Out-Null
    Click "Void and Send"
    Wait-Like "The old Stripe copy (*) was voided. Invoice INV1002 sent with Stripe for `$90.00*" -seconds 15 | Out-Null
    Wait-For "Waiting in Stripe" | Out-Null
  }
  Step "the invoice card's Sync records a payment on the new Stripe invoice (2.12)" {
    $pay = @"
import json, sys
p = sys.argv[1]; s = json.load(open(p))
i = [i for i in s["Invoices"] if i["Status"] == "open"]
assert len(i) == 1, i
i = i[0]
i["Payments"].append({"Id": "inpay_smoke2", "Amount": 9000, "PaidAt": "2026-12-05T15:00:00Z", "PaymentIntent": "pi_smoke2", "Fee": 248})
i["Status"] = "paid"
open(p, "w").write(json.dumps(s, indent=2))
"@
    Run-Python $pay 'pay2.py' $fake
    if ($LASTEXITCODE -ne 0) { throw "Could not pay in the pretend Stripe." }
    Click "Customers"
    Invoke-Link "Smoke Plumbng"
    Invoke-Link "INV1002"
    Click "Sync with Stripe"      # the Online Payment card's Sync (accessible name)
    Wait-Like "1 Stripe payment recorded:*" -seconds 15 | Out-Null
    Wait-For "Paid in Stripe" | Out-Null
  }
  Step "the customer card's Sync reads Stripe's details again (2.12)" {
    $email = @"
import json, sys
p = sys.argv[1]; s = json.load(open(p))
[c for c in s["Customers"] if c["Id"] == "cus_seedplumb"][0]["Email"] = "billing@smokeplumbing.example"
open(p, "w").write(json.dumps(s, indent=2))
"@
    Run-Python $email 'email.py' $fake
    if ($LASTEXITCODE -ne 0) { throw "Could not change the email in the pretend Stripe." }
    Click "Customers"
    Invoke-Link "Smoke Plumbng"
    Click "Sync with Stripe"      # the Stripe card's Sync (accessible name)
    Wait-For "Stripe is up to date for Smoke Plumbng: details read again, no new payments or changes." -seconds 15 | Out-Null
    Wait-For "billing@smokeplumbing.example" | Out-Null
  }
  Step "New Customer with Add Customer to Stripe creates them in Stripe (2.12)" {
    Click "Customers"
    Click "New Customer"
    Type-Into "Company / Name" "Smoke Electric Co"
    Type-Into "Email" "billing@smokeelectric.example"
    $box = Wait-For "Add Customer to Stripe" -type ([System.Windows.Automation.ControlType]::CheckBox)
    if ($box.GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern).Current.ToggleState -ne 'On') { throw "Add Customer to Stripe should start ticked." }
    Click "Save Customer"
    Wait-Like "Stripe customer Smoke Electric Co*created and linked to Smoke Electric Co.*" -seconds 15 | Out-Null
    Wait-For "Linked" | Out-Null
  }
  Step "a name Stripe already has opens the Link dialog, not a duplicate (2.12)" {
    Click "Customers"
    Click "New Customer"
    Type-Into "Company / Name" "Zed Bakery Inc"
    Type-Into "Email" "zed@bakery.example"
    Click "Save Customer"
    Wait-For "Use Selected" -seconds 15 -type ([System.Windows.Automation.ControlType]::Button) | Out-Null
    Choose-Radio "Use Stripe customer Zed Bakery zed@bakery.example"
    Click "Use Selected"
    Wait-Like "Zed Bakery Inc is now linked to Stripe customer*" -seconds 15 | Out-Null
    Wait-For "Linked" | Out-Null
  }
  Step "Match Customers to Stripe has nobody left to link" {
    Click "Settings"
    Click "Online Payments settings"
    Click "Match Customers to Stripe"
    Wait-For "Every active customer is linked to Stripe." -seconds 15 | Out-Null
  }
  Step "an ACH invoice is created in Stripe without email, opened, then sent (2.15)" {
    Click "Invoices"
    Click "New Invoice"
    Wait-For "Save Invoice" -type ([System.Windows.Automation.ControlType]::Button) | Out-Null
    Start-Sleep -Milliseconds 500
    Type-Into "Customer" "Smoke Plumbng"
    Pick "Payment Method" "ACH"
    Click "Add Line"
    Type-Into "Description" "Annual inspection"
    Type-Into "0.00" "200"
    Click "Save Invoice"
    $script:achNumber = ((Wait-Like "Invoice * created.").Current.Name -split ' ')[1]
    Wait-For "Payment Method" | Out-Null     # the saved invoice opens on its own
    Click "Create in Stripe"
    Wait-Like "*not emailed*" | Out-Null
    Click "Create"
    Wait-Like "Invoice $($script:achNumber) created in Stripe for `$200.00 (ACH only), not sent*" | Out-Null
    Wait-For "Created in Stripe" | Out-Null
    Click "Open in Stripe"
    Wait-Like "Would open: https://dashboard.stripe.com/test/invoices/in_*" | Out-Null
    Click "Open Invoice"
    Wait-Like "Would open: https://*" | Out-Null
    Click "Send with Stripe"
    Wait-Like "*already sent it from the Stripe Dashboard*" | Out-Null
    Click "Send"
    Wait-Like "Invoice $($script:achNumber) sent with Stripe: Stripe emailed it to *" | Out-Null
    Wait-For "Waiting in Stripe" | Out-Null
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

Write-Host -NoNewline "  check the database and the pretend Stripe ... "
$check = @"
import json, sqlite3, sys
c = sqlite3.connect(sys.argv[1])
s = json.load(open(sys.argv[2]))
problems = []
pays = c.execute("select amount, method from payments").fetchall()
if pays != [(120.0, "stripe"), (90.0, "stripe")]: problems.append(f"payments: {pays}")
paid = c.execute("select paid from invoices order by id").fetchall()
if paid != [(1,), (1,), (0,)]: problems.append(f"invoices paid: {paid}")
# 2.15: the ACH invoice: its method saved beside it, created without email, then one separate send.
method = c.execute("select method from invoice_payment_method where invoice_id = 3").fetchall()
if method != [("ach",)]: problems.append(f"invoice 3 method: {method}")
ach = s["Invoices"][4] if len(s["Invoices"]) > 4 else {}
if (ach.get("Status"), ach.get("PaymentMethodTypes"), ach.get("Emailed"), ach.get("AutoAdvance")) != ("open", ["us_bank_account"], True, False): problems.append(f"ACH Stripe invoice: {ach}")
if s["Calls"].count("send-invoice") != 1: problems.append(f"send-invoice calls: {s['Calls'].count('send-invoice')}")
auto = c.execute("select count(*) from stripe_auto_send").fetchone()[0]
if auto != 1: problems.append(f"auto-send rows: {auto}")
fee = c.execute("select e.amount, v.name from expenses e join vendors v on v.id = e.vendor_id order by e.id").fetchall()
if fee != [(3.78, "Stripe"), (2.48, "Stripe")]: problems.append(f"fee expense: {fee}")
fee_paid = c.execute("select round(sum(amount), 2) from expense_payments").fetchone()[0]
if fee_paid != 6.26: problems.append(f"fee expense paid: {fee_paid}")
links = sorted(c.execute("select entity, external_id from external_links where local_id is not null").fetchall())
if [e for e, _ in links] != ["customer", "customer", "customer", "invoice", "invoice", "invoice", "payment", "payment"]: problems.append(f"links: {links}")
if ("customer", "cus_seedplumb") not in links: problems.append(f"customer linked to {links}")
if ("customer", "cus_seedbakery") not in links: problems.append(f"Zed Bakery Inc not linked to the existing Stripe customer: {links}")
# 2.12: exactly one Stripe customer created, from New Customer; the similar one was linked, not duplicated.
if [x["Name"] for x in s["Customers"]] != ["Smoke Plumbing, LLC", "Zed Bakery", "Smoke Electric Co"]: problems.append(f"Stripe customers: {[x['Name'] for x in s['Customers']]}")
if s["Calls"].count("create-customer") != 1: problems.append(f"create-customer calls: {s['Calls'].count('create-customer')}")
if [i["Status"] for i in s["Invoices"]] != ["paid", "void", "void", "paid", "open"]: problems.append(f"Stripe invoices: {[i['Status'] for i in s['Invoices']]}")
# 2.12: the recurring invoice followed its Dashboard revision ($75), was changed here to $90 and sent
# again: the revision voided by ProfitDjinn (the only void), the new copy linked and paid.
rev = c.execute("select l.external_id, (select sum(amount) from invoice_lines where invoice_id = l.local_id) from external_links l where l.entity = 'invoice' and l.local_id = 2").fetchall()
if rev != [(s["Invoices"][3]["Id"], 90.0)]: problems.append(f"invoice 2's link: {rev}")
if s["Invoices"][2]["Id"] != "in_smokerev": problems.append(f"Stripe invoices: {[i['Id'] for i in s['Invoices']]}")
if s["Calls"].count("void") != 1 or s["Calls"].count("create-invoice") != 4: problems.append(f"voids / creates: {s['Calls']}")
if any(k in open(sys.argv[1], "rb").read().decode("latin-1") for k in ["rk_test_51Smoke"]): problems.append("the key is in the database")
print("; ".join(problems) if problems else "OK")
sys.exit(1 if problems else 0)
"@
Run-Python $check 'check.py' (Join-Path $DataDir 'app.db') $fake
if ($LASTEXITCODE -ne 0) { Write-Host "FAILED" -ForegroundColor Red; exit 1 }
Write-Host "Smoke test passed." -ForegroundColor Green
