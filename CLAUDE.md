# ProfitDjinn

Jon's invoicing and customer management app. **2.0** is a native Windows app (.NET 8 WPF),
shipped as one self-contained `ProfitDjinn.exe`. **1.x** was Flask + SQLAlchemy in an Edge
WebView2 window; it now lives in `legacy/` and stays runnable as the rollback path. Both
open the same database, `%LOCALAPPDATA%\ProfitDjinn\app.db`.

Private notes (repo history, personal setup) are in the gitignored `CLAUDE.local.md`.
This file is public: technical project facts only.

**Name check:** folder `ProfitDjinn`, repo `DjinnRutger/ProfitDjinn`, exe and window
`ProfitDjinn` (the `app_name` setting), README `ProfitDjinn`. All agree. It grew out of a
scaffold called **LocalVibe**; that name survives only in the brand-default migration
(`Seed.ApplyBrandDefaults`, and 1.x `_apply_brand_defaults()`), which moves old LocalVibe
setting values forward. Keep it: existing databases depend on it.

## 2.0 layout

- `src/ProfitDjinn.Core`: data, business rules, services, invoice PDF. No WPF, all tested.
  - `Data/`: `Database` (connection per call, pooling off, **foreign keys off**), `Schema`
    (the SQLAlchemy DDL, byte for byte, plus 1.x's two hand migrations), `Seed`, `Loader`.
  - `Model/`: entities with the 1.x computed properties (`Invoice.Total`, `BalanceDue`...).
  - `Rules/`: `PyMath` (Python/JavaScript number semantics), `Numbering`, `InvoiceRows`
    (the line builder's text-to-number rules), `Rollup` (bill-screen roll-ups).
  - `Services/`: one per area (Customers, Invoices, Items, WorkOrders, Billing, Reports,
    Backup, Settings, AppPassword). Refusals throw `UserFacingException` (or
    `ValidationException` with field names); successes return a `Notice` to show.
  - `Pdf/InvoicePdf.cs`: PDFsharp port of 1.x's fpdf2 layout, coordinate for coordinate.
- `src/ProfitDjinn.App`: the WPF app.
  - `Shell/MainWindow`: sidebar, top bar, breadcrumb, notices, dialogs, Back/Forward history,
    lock screen. `Routes.cs` lists every screen; pages never construct each other.
  - `Pages/`: one class per screen, built in code from `Infrastructure/Ui.cs` helpers.
  - `Controls/`: `Icon` (Bootstrap Icons as path data), `Badge`, `Card`, `StatTile`, `Field`,
    `Table` (Bootstrap table look), `LineBuilder`, `SuggestBox`, `BarChart`, `DoughnutChart`.
  - `Themes/`: `Theme.Light/Dark/Terminal.xaml` (same keys each) and `Controls.xaml`.
    `ThemeManager` swaps them and derives the brand brushes from `primary_color`.
- `tests/ProfitDjinn.Tests`: xUnit, 319 tests including the parity tests (2.16).
- `docs/port-spec.md` (behaviour) and `docs/design-spec.md` (look). "Fixed in 2.0" in the
  port spec lists every 1.x bug deliberately not copied. Read them before changing a screen.

## Build, test, run

```
.\build.ps1                       # tests, then publish <DevRoot>\publish\ProfitDjinn.exe
dotnet test tests\ProfitDjinn.Tests
dotnet run --project src\ProfitDjinn.App
```

`DevRoot` is `artifacts\` unless the gitignored `Directory.Build.local.props` moves it
(`C:\Dev\ProfitDjinn\dotnet\` on Jon's machines). Version: `<Version>` in
`Directory.Build.props`, shown in the footer.

**Never point a test run at the real database.** `PROFITDJINN_DATA_DIR` sends the app to
another data folder and puts `[test data: ...]` in the window title. .NET ignores a changed
`LOCALAPPDATA` (it asks Windows for the known folder), so that variable is no protection:
that is how a screenshot run once opened the real file (2026-10-02; it only added two empty
settings rows). `--page <name>` or `--page name:id` opens a screen at start.

Tools (`tools/Smoke/`), all on throwaway data folders:
- `Smoke-Flow.ps1 -Exe <exe>`: UI Automation run through create customer, log work, bill,
  record payment, a recurring invoice that back-fills three and one issued early, editing it,
  service dates, the PDF preview and switching work orders off, then checks the database. Inputs are found by their field label
  (`Field` sets the accessible name) or placeholder.
- `Capture.ps1` / `Shoot-Themes.ps1`: screenshots of a page in each theme on fixture copies.

**Test runs must not take over the desktop** (Jon, 2026-10-05). The smoke scripts and
`Capture.ps1` set `PROFITDJINN_OFFSCREEN=1` (honoured only with `PROFITDJINN_DATA_DIR`): the
window opens off-screen with `ShowActivated=false`, and whenever UI Automation brings it to the
front anyway, `App.GiveBackForeground` hands the foreground straight back to the user's window.
A run takes focus for well under a second in total. Consequences:
- Drive the app through UI Automation only: no SendKeys, no mouse, no `SetFocus`. Dropdowns are
  `Controls/Dropdown` (a ComboBox whose ValuePattern sets the choice by label; an opened list
  closes as soon as the window loses focus); table rows that open something are invokable
  `DataItem`s (`Invoke-Row`). Use `new Dropdown`, never `new ComboBox`, in new screens.
- The real-keystroke picker fill-in checks run only with `-Keys` (window on screen, takes focus
  for a few seconds); run them before a release, after telling Jon.
- Windows does not draw an off-screen window: `Capture.ps1` has the app draw itself to a PNG
  (`PROFITDJINN_SNAPSHOT`), and failure screenshots move the window on screen behind everything.

## Parity with 1.x is tested, not assumed

- `tools/Parity/make_fixture.py` runs `Fixtures/parity_ops.json` through the real 1.x routes
  (`legacy/`); `ParityTests` replays the same ops through 2.0 and compares every row and every
  computed figure bit for bit. `KnownFixes` in that test pins each deliberate difference.
- `tools/Parity/rollup_reference.mjs` runs 1.x's own bill-screen JavaScript (lifted out of
  `legacy/app/templates/work_orders/bill.html`) for `RollupTests`.
- `tools/Parity/dump_figures.py` does the figure comparison on a copy of a real database
  (see `CLAUDE.local.md`). Regenerate fixtures after changing a 1.x rule or adding a case.
- **The number rules matter.** Python 3.12+ `sum()` is Neumaier-compensated, so totals use
  `PyMath.Sum`, never LINQ `Sum`. `round()` is half-to-even on the exact binary value
  (`PyMath.Round`); JavaScript `toFixed` is half-up (`PyMath.JsToFixed`). The line builders
  use plain JavaScript addition (`PyMath.JsSum`). 1.x templates printed money with `%.2f`,
  no thousands separator (`Ui.Money`); the line builders and the PDF group thousands.
- **Database compatibility.** 2.0 keeps foreign keys off, writes dates as `YYYY-MM-DD` text,
  and only adds settings rows (`app_password_hash`, `theme`). 1.x must keep opening the
  file: tested both ways. Cascades are done in code (customer delete, invoice delete
  returning work lines to the tab).
- SQLite tables use INTEGER PRIMARY KEY without AUTOINCREMENT, so deleting the highest row
  frees its id. Fixture ops that reference ids must account for it.

## 2.0 gotchas

- Compiled WPF XAML does not support `x:Boolean`, and a named transform inside a template is not
  a trigger target. Inside `MainWindow`, `Icon` means the window's icon property: write
  `Controls.Icon`.
- `TextBox` applies `Padding` to its content host itself; the template must not add it again.
- `Table` treats a fixed column width as a minimum, like HTML; columns under 60px get 8px
  side padding so checkboxes and icons are not clipped.
- Shadows sit on a separate layer behind cards so the card text keeps ClearType.
- A page whose constructor throws `UserFacingException` (nothing to bill, deleted record)
  is not added to history; the shell shows the message instead.
- `Store` saves an upgrade backup (`Services/UpgradeBackup.cs`) before `Schema.Ensure` whenever
  `db_app_version` differs from the running version. Keep it ahead of every write. A new column
  still needs its own guarded `ALTER TABLE` in `Schema.RunMigrations`; `create table if not
  exists` will not add it.
- Uploaded logo and sidebar icon live in `%LOCALAPPDATA%\ProfitDjinn\branding\`. A
  non-empty `login_logo` / `app_icon_img` setting with no file shows the built-in genie.

## Expenses (2.2, optional)

Off by default (`expenses_enabled`). No 1.x equivalent and no 1.x table touched: six new
tables (`vendors`, `expense_categories`, `expenses`, `expense_payments`, `expense_receipts`,
`recurring_expenses`) that 1.x ignores. Phase 2 added the Profit & Loss page (below).

- **Gating:** `MainWindow.ExpenseNav` items hide in `RefreshChrome`; every expense route in
  `Routes.cs` is wrapped in `Exp(...)`, which opens the Dashboard while it is off. New expense
  screens must go through `Exp` too.
- **Status comes from payments only.** No paid flag, so a report can count by expense date
  (accrual) or payment date (cash). Payments cannot exceed the balance; no vendor credit.
- **Categories** are seeded once, when `expense_categories` is first created (checked in
  `Schema.Ensure` before the DDL), so deleted starters never come back. In-use ones can only
  be hidden.
- **Recurring** (`RecurringService`): dates come from the start month (day 31 -> last day of
  short months). `generated_through` means nothing on or before it is created again, so a
  deleted occurrence stays deleted and edits never back-fill; resuming skips the paused gap.
  `GenerateDue` runs once per start in the app (`MainWindow.RunRecurringOnce`), after saving
  a template, and when Expenses is switched on; never in the `Store` constructor.
- **Receipts** (`ReceiptStore`): copied to `<folder>\yyyy\E{id}-{name}`; rows keep the path
  relative to the folder plus the folder used at save time. `Resolve` tries the current
  folder, then that saved one, so "Leave Them" after a folder change still works. Not in the
  .db backup; the Backup page says so.
- **Profit & Loss** (`ProfitService`, `Pages/ProfitLossPage.cs`, `Pdf/ProfitPdf.cs`): every
  figure is a sum of dated entries from `ProfitService.Entries(basis)`, so months, years, CSV
  and PDF always agree. Cash = payments received and made on their dates; an invoice marked
  paid with no payment rows (older data has these) counts its net total on `paid_date`.
  Accrual = invoice total and expense amount on their own dates. Applied account credit is
  never income twice. This is not the Revenue page's figure, which counts AmountPaid by
  invoice date (the 1.x rule, kept for parity). The dashboard's Net Profit tile is cash basis
  and, with Expenses on, the tiles go to two rows of three.
- `tools/Smoke/Smoke-Expenses.ps1` drives the whole feature through UI Automation.

## Settings and updates (2.3)

- **Settings page** (`Pages/SettingsPage.cs`): sections listed on the left, one shown at a
  time, plain labels instead of setting keys. Every editable value registers a reader in
  `_readers`; the snapshot `_initial` decides `Dirty`. A new setting must be placed in a
  section (or it appears under "Advanced" by key) and its widget must call `Changed()`.
  Switches use Checked/Unchecked, never Click: UI Automation and the keyboard do not raise
  Click. Uploads and the app password still act at once.
- **Pinned bar:** `AppPage.PinnedBar` is shown by the shell above the footer, outside the
  scroll area. Settings uses it for "unsaved changes"; `CanLeaveAsync` asks before leaving.
- **`Ui.Stack` overwrites each child's top margin with the gap.** Put spacing in a wrapper's
  padding, not in the child's margin, or it disappears. It spaces only the children passed to it:
  a child `Children.Add`ed later gets no gap (the Backup cards and the invoice page's Online
  Payment card touched for that reason until 2.12). Build the list first, or use `Ui.Row`.
- **Update check** (`Services/UpdateService.cs`): GitHub API `releases/latest` for the public
  repo, at start and every hour after (`UpdateService.Interval`, 2.16), only while `update_check_enabled` is on. The answer is stored in
  settings; `MainWindow.ShowUpdateBadge` draws the footer badge from it, and only github.com
  links are opened. "Latest" skips pre-releases, so **publish new versions as full releases**
  with the asset named `ProfitDjinn.exe`, or the badge and the README download link never
  move on.

## Recurring invoices (2.4)

No on/off switch: nothing shows until a schedule exists, except the dashboard's first tile
(Upcoming in 30 days, which replaced the Customers count). Three new tables
(`recurring_invoices`, `recurring_invoice_lines`, `recurring_invoice_runs`); no 1.x table touched.

- **`RecurringInvoiceService.Issue`/`IssueIn` is the only place a schedule becomes an
  invoice.** Generation at start, Issue Now, early Print/PDF all use it. Keep it that way: it
  is the Stripe hook (`docs/stripe-readiness.md`).
- **Never twice:** `generated_through` (as in recurring expenses) plus the runs table's unique
  `(recurring_id, date)`. A deleted invoice keeps its run row (link cleared in
  `InvoiceService.Delete`), so its date is not recreated. Issuing early keeps the scheduled
  date and only the next date can be issued or skipped (`RequireNext`).
- **Dates** come from `Rules/Schedule.cs`, shared with `RecurringService`; change the rule
  there and both features follow (the expense recurring tests guard it).
- `{month}`/`{year}` are filled by `Rules/PeriodText` at issue time (lines and notes); the
  schedule stores them raw. Lists show them filled for the next date.
- Generation runs in `MainWindow.RunRecurringOnce` (invoices, then expenses; one reload, then
  both notices) and after saving a schedule. Never in the `Store` constructor.
- `NewDraft` starts on the 1st of next month on purpose: a first date of today would create an
  invoice the moment the form is saved.
- Customer delete removes its schedules (`RecurringInvoiceService.DeleteSchedules`).
- `Ui.IconButton` sets the accessible name to its tooltip and `Link` is a UI Automation
  hyperlink: `Smoke-Flow.ps1` clicks both ("Smoke Test Co", "View the next invoice").

## 2.5: features, service dates, PDF preview

- **Settings > Features** holds the on/off switches (`workorders_enabled`, `expenses_enabled`).
  Work order routes go through `Routes.Wo(...)` like expense routes go through `Exp(...)`;
  anything new that shows work orders must check `Store.WorkOrders.Enabled`.
- **Business settings default to empty** and show hints; `Seed.ClearOldSamples` clears the old
  sample values at start. Never seed sample text into a real setting again: use a placeholder.
- **Service dates** live in `invoice_line_service`, never on `invoice_lines` (a 1.x table;
  `ParityTests` checks its columns). Every path that deletes invoice lines must use
  `InvoiceService.DeleteLines`. `InvoiceLineDraft`/`InvoiceRowInput` carry the dates;
  `LineBuilder(..., LineDates.Dates | Period)` edits them.
- **PDF preview:** `PdfPreviewWindow.Show(owner, bytes, title, save, print)`. `InvoiceOutput`
  has byte-level `SavePdf`/`Print` for any PDF.
- **Layout helpers:** `Ui.Row` spaces children added later too (`GapRow`); `Ui.Empty` returns
  a padded Border (do not cast it to StackPanel); `Grid.EqualHeight()` makes side-by-side cards
  match. Don't write `existing?.X ?? draft!.X` in a form: it reaches the null draft whenever a
  saved value is null (that crashed Edit Recurring Invoice in 2.4.0).

## 2.6: type-to-pick customers and vendors

- `Controls/RecordPicker.cs` replaces the customer and vendor ComboBoxes (invoice, recurring
  invoice, expense, recurring expense forms): type to filter, the rest of the best name fills
  in (selected; Tab/Enter accept), an exact name picks the record, and unknown text shows an
  "Add Customer"/"Add Vendor" button. `SelectedId`, `HasUnmatchedText`, `SelectionChanged`.
- `Pages/QuickAdd.cs` builds the pickers and the add dialogs (`shell.OpenDialog`). It must never
  `Reload`: that rebuilds the form from the database and loses what was typed.
- The suggestion list is a Popup window, so a process's `MainWindowHandle` can briefly be the
  popup (no title) when a picker has focus at start; wait for the titled window.
- Smoke tests type into pickers with `Type-Into` (exact names) and use real keystrokes
  (`SendKeys`, window brought to the front) for the fill-in.

## 2.6: bookkeeping feedback (expenses, banking)

Jon's rule for these: never disturb invoicing, keep it simple. Everything is either inside
Expenses or behind **Bank accounts** (Settings > Features, `banking_enabled`, off by default).

- **Cost of revenue:** `expense_categories.cost_of_revenue` (Categories page "Counts As").
  `ProfitReport.ShowGross` is true only once a category is flagged; only then do the P&L page,
  PDF and CSV show cost of revenue, gross profit and operating expenses.
- **MRR/ARR:** `RecurringInvoiceService.Revenue()` (read only), tiles on Recurring Invoices.
- **Who paid:** `expense_payments.paid_from` (business / owner / noncash), `account_id`,
  `reimbursed_on`. `ExpenseService.InsertPayment` is the only writer; owner payments never
  carry an account. Mark Paid Back can record the payback from an account.
- **Mileage:** `expense_mileage` (miles, rate at the time); amount = miles x rate, paid with a
  no-cash payment. `ExpenseDraft.Miles`. The rate is the `mileage_rate` setting.
- **Banking:** `BankService`, tables `bank_accounts`, `bank_transactions`, `payment_accounts`.
  - The P&L never reads bank tables, so contributions, draws and transfers are never revenue.
  - A payment recorded with an account creates one linked row (invoice payments through the
    `payment_accounts` side table: `payments` is a 1.x table). Every path that deletes payments
    calls `BankService.UnlinkInvoicePayments` / `UnlinkExpensePayments` **before** the delete.
  - `InvoiceService.RecordPayment(..., depositedTo: null)` writes exactly what 2.5 wrote
    (BankTests checks it); the dialog only shows "Deposited To" with Bank Accounts on.
  - Transfers are two rows sharing `transfer_id`; a processor payout is a transfer.
    `Bridge` shows what a payout pays out; differences are shown, never fixed.
  - Reconcile finishes only at a zero difference; reconciled rows are locked.
  - SQLite returns an integer 0 for an empty or all-integer SUM: cast to REAL when Dapper maps it
    to a double (that crashed the account list once).
- Smoke: `tools/Smoke/Smoke-Banking.ps1`; Smoke-Expenses covers mileage, owner-paid, COGS.

## 2.7: Revenue/Items switches, P&L drill-down

- `revenue_enabled` / `items_enabled` (on by default) join Settings > Features. Routes go
  through `Routes.Rev(...)` / `Itm(...)`; `ReportService.RevenueEnabled`, `ItemService.Enabled`.
  The dashboard Revenue tile stays (not clickable while off); the invoice quick-add checks
  `Store.Items.Enabled`.
- `ProfitService.Detail(basis, part, scope)` backs `ProfitDetailPage`. **The headline figure is
  read from `Report()`** (tile field, `ProfitMonth`, category/vendor/year row), never re-summed:
  Operating, Gross and Net are rounded differences there. The entry lists are the breakdown;
  `ProfitDetailTests` checks every figure matches the page and the lists reconcile to it.
  `Entry` carries `InvoiceId`/`ExpenseId` (trailing defaulted parameters).
- Month names open that month's Net detail. Detail pages show Income / Expenses / Net tiles (for
  Gross and Net) and By Customer / By Category / By Vendor breakdowns; a line narrows the same
  scope (`ProfitScope.Customer`, `Categories`, `Vendor`) and its page shows the line's own sum.
  Cost of revenue and operating stay that way when narrowed. Only a year-level category or vendor
  row reads its figure from the report; other narrowed figures are the entries' sum.
- **Back restores the scroll position** for every page (`MainWindow._scrolled`, parallel to the
  history); the detail page's Back button is a real `Shell.Back()`.
- `Ui.DrillText` is a `Link` in the table's own colour (`Link.SetBrushes`): underline on hover,
  a UI Automation hyperlink. `PairBarChart.Clicked` / `DoughnutChart.Clicked` give the index.
- Smoke: Smoke-Flow switches Revenue and Items off; Smoke-Expenses drills into the net total.
  PowerShell 5.1 reads the .ps1 files as ANSI: match text containing "·" with `Wait-Like`.

## 2.8: long lists are paged

- A WPF table row costs about 15 ms to build (cells, links, badges, the action buttons are about half
  of it; shared size groups are not the cost, measured), and `Table` builds every row it is given. At
  1,600 invoices the Invoices list took ~28 s to open and Customers (~850) ~12 s; loading the data is
  ~0.2 s. So those two lists show 50 rows a page: `Rules/Paging` (`Slice`, `Buttons`, tested in
  `PagingTests`) and `Controls/Pager` (Previous / numbers / Next, hidden when one page is enough).
- The page number is part of the route (`Routes.Invoices(..., page)`, `Routes.Customers(..., page)`),
  so Back returns to the same page and scroll position. The Invoices footer totals still cover every
  invoice the filter matches ("Total, all N" when paged).
- Any other list that can grow into the hundreds needs the same (customer invoice history, P&L detail,
  expenses, bank register are not paged yet). Never hand `Table.Build` an unbounded list.
- Smoke: `tools/Smoke/Smoke-Paging.ps1` seeds 850 customers and 1,600 invoices of made-up data and
  fails if either list takes over 15 s to open or the pager does not move.

## 2.9: purchase orders, Vendors switch, letterhead, Revenue top ten

- **Vendors is its own feature** (`vendors_enabled`), but `VendorService.Enabled` is also true while
  Expenses or Purchase orders is on: both are kept per vendor. Settings > Features shows the Vendors
  switch On and locked while either is on, but saves only the user's own Vendors choice, so turning
  Expenses on and off again leaves Vendors as it was (Smoke-Expenses checks it). Vendor routes go through `Routes.Vnd(...)`; the vendor
  list, page and form show expense parts only with Expenses on and PO parts only with POs on.
  A pre-2.9 database with Expenses on keeps its Vendors with no migration.
- **Purchase orders** (`purchase_orders_enabled`, off by default; routes through `Routes.Po(...)`):
  `PurchaseOrderService`, tables `purchase_orders` and `purchase_order_lines`, pages in
  `Pages/PurchaseOrderPages.cs`. Numbering is the invoice rule (`Numbering.Next`) with `po_prefix`
  / `po_next_number`. Status is set by hand: open, received (dated today), cancelled; Reopen clears
  it. A vendor with POs cannot be deleted. The form reuses `LineBuilder`; a line with no
  description and no amount is dropped, a priced line needs a description.
- **Inventory later:** PO lines keep `quantity` and `unit_price` apart (invoice lines keep only the
  amount) so a future inventory module can receive a line into stock at its cost, and Mark Received
  is where that would hook in. Nothing posts to expenses or stock today.
- **PO PDF** (`Pdf/PurchaseOrderPdf.cs`) is drawn like a printed PO pad on US Letter: letterhead,
  "PURCHASE ORDER" between two rules with the number under it, a rounded box with the vendor on
  ruled lines and a ruled QUAN./DESCRIPTION/PRICE/AMOUNT table to the bottom of the box, the total
  in the last row of the last page, "Thank You" in Segoe Script. A long description carries on in
  the next rows; notes follow the lines; every page repeats the header ("Page n of m").
- **Letterhead** (`Pdf/Letterhead.cs`): logo, contact line (`company_contact_line`), phone • email,
  address, and services as bullets (`company_services`, one per line). Used by the PO, and by the
  invoice whenever any of logo / contact line / services is set (`CompanyInfo.HasLetterhead`);
  otherwise the invoice header is unchanged. `CompanyInfo` gained trailing optional members.
- **Logo** (`document_logo` setting, file `AppPaths.DocumentLogoPath`): uploaded in Settings >
  Business as any PNG or JPEG up to 50 MB; `Infrastructure/LogoImage` decodes it straight to at
  most 1,600 px and saves an RGB PNG (print logos can be huge CMYK JPEGs PDFsharp cannot embed).
  Not in the .db backup, like the other branding images.
- **Fonts:** `Pdf/PdfFonts` is PDFsharp's font resolver for every PDF (Arial, Arial Black, Segoe
  Script read from the Windows fonts folder, anything else drawn as Arial); PDFsharp's own Windows
  lookup has no Arial Black or Segoe Script. The PDF writer moved out of `InvoicePdf` into
  `Pdf/PdfWriter.cs` unchanged, plus images and rounded rectangles.
- **Revenue:** the Top Customers table is the ten who paid the most on invoices dated in the 12
  months up to today (`ReportService.TopCustomers`), whatever year is selected. The doughnut still
  follows the selected period.
- Smoke: `tools/Smoke/Smoke-PurchaseOrders.ps1`. `ParityTests` counts the settings rows a 1.x
  database gains (24 since 2.9, 25 since 2.14, 26 since 2.16).

## 2.10: Stripe pay-online links

Off by default (`stripe_enabled`, Settings > Online Payments); `StripeService.Enabled` needs the
switch on **and** a key saved. Code in `src/ProfitDjinn.Core/StripePay/` (namespace `StripePay`,
not `Stripe`, which clashes with Stripe.net; the gateway aliases the SDK as `SN`), matching in
`Rules/CustomerMatch`, line mapping in `Rules/StripeLines`, screens in `Pages/StripeUi.cs` and
`Pages/StripeCustomersPage.cs`. No 1.x table touched: `external_links` and `stripe_auto_send`.

- **No webhooks: polling.** `StripeService.Sync` runs at start (after recurring generation and
  sending), every 15 minutes (`MainWindow.StartStripeSync`), and from Sync with Stripe / Sync Now.
  It works from the local side: every unsettled linked invoice is fetched and its paid
  `invoice_payments` listed. Only payments with a PaymentIntent are money in; out-of-band ones
  are ours. `stripe_last_sync` is display only.
- **Never a silent create.** A Stripe customer is created only from the Link dialog's "Create a
  new Stripe customer" choice, and `CreateCustomer` refuses while a Likely-or-better match exists
  unless `despiteSimilar` (set only after the "Possible duplicate" confirm). Linking is always the
  user's choice. A Stripe customer linked to one local customer cannot be linked to another.
- **Network calls never run inside a SQLite transaction.** Read, commit, call Stripe, then write
  the link. A sync writes the payment (`InvoiceService.RecordPaymentIn`), its `payment` link and
  the fee expense in one transaction, so a crash cannot record it twice.
- **Idempotency keys** are `pd-{install}-{kind}-{id}-{hash(created_at+number)}-{attempt}`: SQLite
  reuses a freed row id, so the id alone could replay an old invoice's create.
- **A finalized Stripe invoice cannot change.** While one is open, `StripeLinks.RequireNotOpen`
  refuses: customer edits, invoice delete, customer delete, a partial payment or credit. Line
  edits are allowed since 2.12 and mark the link `ChangedHere` (see 2.12).
  A full hand payment is allowed and the next sync marks the Stripe invoice `paid_out_of_band`.
  Void in Stripe clears the way (the voided link's `local_id` goes NULL so Send Again works).
- **Every path that deletes invoices, payments, customers or schedules cleans its links**
  (`StripeLinks.ForgetInvoices/ForgetPayments/ForgetCustomer/ForgetSchedules`), like the
  `BankService.Unlink*` rule. A forgotten payment link keeps its row with `local_id` NULL so the
  next sync does not import the payment again. New delete paths must do the same.
- **Lines carry quantity and unit price** (2.11.1: `quantity_decimal` / `unit_amount_decimal`, so
  1.5 x $40, not 1 x $60). Only a line with a quantity of 0 or less goes as its flat total. Stripe
  does the multiplying, so the gateway compares each returned amount and adds a "Rounding" item
  for any difference: the total must equal the balance due.
- **Service dates go as the item's `period`** (2.11.1), not in the description; an end date with no
  start stays in the description. Stripe prints a period only when start and end differ, so a single
  date is sent as 12:00 to 13:00 UTC that day (midday keeps the day right in US time zones).
- **Fees**: payment intent -> latest charge -> balance transaction fee. An unsettled fee is retried
  on later syncs; fees wait (kept in the link's data) while Expenses is off. Vendor "Stripe",
  category `stripe_fee_category_id` or "Interest & Bank Fees". With Banking on and
  `stripe_deposit_account_id` set, the payment is deposited there and the fee posted beside it
  (`BankService.LabelAsFee`).
- **Test vs live**: mode comes from the key prefix; every link stores `Livemode`; sync skips
  links from the other mode and sending refuses a customer linked in the other mode.
- **Key**: DPAPI (current user, with entropy) in `stripe.key` next to the database, never in the
  database or a backup. `pk_` keys are refused.
- `PaymentMethods.Stripe` is not in `PaymentMethods.All`: nobody records a Stripe payment by hand
  (`RecordPayment` refuses it). 1.x shows it as "Stripe": `Payment.method_label` falls back to
  `method.title()` for a value not in its label list.
- **Tests and smoke never reach Stripe.** `FakeStripeGateway` (in memory, or a JSON file).
  `PROFITDJINN_STRIPE_FAKE=1` with `PROFITDJINN_DATA_DIR` makes the app use
  `<data>\stripe-fake.json`. `tools/Smoke/Smoke-Stripe.ps1` seeds it, links a typo'd customer to
  the existing Stripe one, sends, pays in the file, syncs, and checks the database.
- **Verified against real Stripe test mode** (2026-12-04) by `StripeLiveTests`: set
  `PROFITDJINN_STRIPE_TEST_KEY` to a test key and run `dotnet test --filter StripeLiveTests`
  (skipped without it). Run it after any gateway change. It used a full `sk_test_` key: the
  restricted-key permission list (README, Settings help) is still from the API reference only.
- **Stripe refuses a `send_invoice` invoice for a customer with no email** (the first live run
  found it; the fake now enforces it). `SendInvoice` re-reads a no-email Stripe customer (the
  email may have been added in the Dashboard) and refuses before creating anything if still none.
- Background syncs (start-up, timer) only show a notice, never `Reload`: a reload rebuilds the
  page and loses a half-typed form. The same background problem is shown once, not every tick.

## 2.11: payments on the invoice PDF

- `InvoicePdf.TotalRows` builds the totals block. An invoice with no payments and not marked paid
  prints exactly the rows it always did. Once money is in: "Invoice Total", one green row per
  payment (date, method, check number; notes are left off as they may be private), an overpayment
  row if any, then "Balance Due". Marked paid with no payment rows prints one "Paid <date>" row.
- A paid invoice gets a green "PAID" under the date and a "Paid in full on <date> by <methods>"
  line. The Stripe "Pay online" block prints only while a balance is due (`ShowsPayOnline`).
- Long payment lists page-break row by row. Tests: `InvoicePdfPaymentTests`.

## 2.12: review batch (settings, PIN, Stripe sync both ways)

- **Settings** hides the Work Orders and Purchase Orders sections while those features are off
  (the NavItem is still built: `ShowSection` reads its `Tag`). A `settings:<hidden>` route falls
  back to the first section.
- **App PIN:** `AppPassword.Problem` accepts 8+ characters or 4 to 8 ASCII digits (`IsPin`); same
  PBKDF2 hash and setting, no new settings row. The lock screen waits 5 s from the third wrong
  entry in a row, +5 s each, up to 30 s (`LockScreen.WaitSeconds`), and says so.
- **New Customer > Add Customer to Stripe** (shown only while Stripe is on; ticked by default):
  saved first, then `StripeUi.AddNewCustomerAsync` creates the Stripe customer, or opens the Link
  dialog on a Likely+ match. Never on Edit. `ChooseCustomerNoticeAsync` returns its notice so
  callers can `Reload(notice)`: `MainWindow.Show` clears notices shown before a reload.
- **Pull (Dashboard edits):** editing a sent invoice in the Stripe Dashboard voids it and issues
  a revision (`latest_revision`). `SyncInvoice` follows it (up to 10 hops) in `FollowRevision`:
  the link moves to the revision (old row `local_id` NULL), payments come from it, and its lines
  are copied through `InvoiceService.ReplaceLinesIn` only when they add up to Stripe's total and
  the invoice was not also changed here. `StripeLines.FromStripe` drops our credit/payments items
  and every trailing "Rounding" item, keeps a local line whose item `StripeLines.Same` as sent
  (Stripe reads every item back with quantity and unit price; totals of quantity items are not
  compared), and keeps zero-amount lines. Pre-2.12 void links are checked once
  (`RevisionChecked`). Never in a sync: create, void or send (only `MarkPaidOutOfBand` as before).
- **Push (local edits):** `InvoiceService.Update` sets `ChangedHere` on an open link when lines
  change (`SameLines` includes service dates). `PayUrl`/`PaymentUrl` return null while it is set.
  `StripeService.PushChanges` is the only thing that voids for a change; it runs only from
  `StripeUi.OfferPushAsync`, after the confirm, from the Sync buttons on Invoices, the invoice card
  and the customer card (not Settings' Sync Now, not start-up or the timer). It syncs the invoice
  first, stops if paid or revised, runs `PrepareSend` (every send refusal) before the void, then
  calls `SendInvoice`. **Keep every send going through `PrepareSend` + `SendInvoice`:** that is
  where an approval step (review request 10) can sit.
- `Sync(only)` and `SyncCustomer(id)` scope a sync; `StripeSyncResult.WasBusy` when another
  runs; `Revised` (news, shown by background syncs too) and `ChangedHere` (ids and both amounts).
  An invoice edited on both sides is left out of `ChangedHere` for that run.
- The pretend Stripe reads flat items back as 1 x total like Stripe, and `Revise(...)` acts like a
  Dashboard edit. `StripeLiveTests` makes a real revision (`from_invoice` + finalize).
- Card buttons are one wrapping row (`StripeUi.ButtonRow`); shortened labels (Copy, Sync, Void)
  carry the full name as tooltip and accessible name (`Named`), which the smoke tests click.

## 2.13: approval queue (review request 10, part 1)

A recurring invoice with **Require approval** (`recurring_invoices.require_approval`, guarded
`ALTER`) makes a pending invoice for each date instead of an invoice. Meters and metered lines
(the rest of request 10) come later; nothing here depends on them.

- **Pending invoices are not invoices.** Tables `pending_invoices` (unique `(recurring_id, date)`)
  and `pending_invoice_lines`; never in 1.x's `invoices`, because 1.x sums every invoice into
  receivables. So no figure, list, PDF or Stripe sync sees a draft, and no number is used until
  approval. `pending_invoice_lines.meter_id/meter_period/edited` are reserved for metered lines.
- **The date is used up when the draft is made** (`DraftIn`): run row with `invoice_id` NULL and
  `generated_through`, exactly as `IssueIn` does for an invoice. `Approve` fills in the run's
  `invoice_id`; `Cancel` deletes the draft and keeps the run row, so the date is never made again.
  A NULL `invoice_id` run row now means deleted invoice, cancelled draft, or a draft still waiting:
  check `pending_invoices` before reading it as "deleted".
- `Approve` writes through `WriteInvoice`, the same writer as `IssueIn`: next number, the queue's
  date (scheduled date unless edited) and lines. `ApproveMany` skips held drafts and reports
  inactive customers without stopping. `UpdatePending` marks every line `Edited` and drops meter
  links: the metered-lines work must change that (comment in the code).
- **Approve never sends.** `RecurringInvoiceRun.Pending` is separate from `Created`, so
  `SendIssued` (auto-send) never sees a draft. Only Approve & Send reaches Stripe, through
  `StripeService.SendApproved`, which sends every invoice given (no auto-send filter) after the
  approval is committed; a refusal leaves the invoice approved and is reported.
- `Issue` refuses an approval schedule; `CreateForReview` is its early counterpart. The Upcoming row
  and page show Create for Review and hide Print / PDF (the preview prints "DRAFT" for the number).
- Screens: `Pages/PendingInvoicePages.cs` (`PendingUi` actions shared by the list, the Invoices
  card and the detail page; `PendingInvoicesPage` paged with tick boxes; `PendingInvoicePage`;
  `PendingInvoiceFormPage`). Routes `pendinginvoices`, `pendinginvoice:id`, `editpendinginvoice:id`.
- Start-up names drafts made in that run (`Summarize`, wording unchanged for normal schedules) and,
  separately, drafts still waiting from earlier days. No settings row added (ParityTests stays 24).
- Smoke: `tools/Smoke/Smoke-Approval.ps1`. Card titles are not UI Automation names: wait on a
  button or a TextBlock instead.

## 2.14: meters and metered recurring lines (review request 10, part 2)

`meters_enabled` (Settings > Features, off by default; routes through `Routes.Mtr(...)`). Tables
`customer_meters` and `meter_periods` (unique `(meter_id, period)`), plus the guarded column
`recurring_invoice_lines.meter_id` (NULL = a fixed line). No 1.x table touched. Code:
`Services/MeterService.cs`, `Model/Meter.cs`, `Rules/MeterMonth.cs`, `Pages/MeterPages.cs`.

- **A period is a calendar month** (`yyyy-MM`). A meter bills `current` (the invoice's own month)
  or `previous` (`MeterMonth.For`). No `meter_periods` row, or a row with NULL overrides, means the
  defaults: that is how every month starts at the defaults with nothing to reset.
- **Billed values are a snapshot.** `ClaimForInvoice` writes `billed_quantity`/`billed_amount` and
  `invoice_id`; from then on `ValueOf` returns the snapshot and `SetMonth` refuses, so a meter edit
  never changes an issued invoice. The claim only takes a row with no `invoice_id` (and no other
  draft's `pending_id`): a month is never billed twice.
- **Building an invoice** (`RecurringInvoiceService.Build`): a metered line takes the month's values
  and its `{month}`/service dates follow the meter's month, not the invoice date. Left off: $0,
  meter off, month already billed or waiting on a draft (`LeftOff` says why, except for $0). If every
  line is left off, no invoice is made but the date is used up (`UseUp`, run row `invoice_id` NULL).
  So a NULL run row can also mean "nothing to bill".
- **Pending drafts** keep $0 metered lines and follow meter edits (`LoadPending` resolves through
  `ValueIn`) until approved, unless edited in the queue (`Edited`, decided by `SameAsShown`, which
  allows the form's 2-decimal price rounding). `Approve` leaves $0 metered lines off and claims with
  `pendingId`. Cancel and line removal release the month (`ReleasePending`, `ReleaseMonth`).
- **Totals** (MRR/ARR, Each Invoice, Upcoming) count a metered line at the meter's defaults; Upcoming
  resolves the actual month.
- **Rules** (`CheckMetered`): monthly schedules only; each meter on one line and on one schedule;
  only the schedule customer's own meters. Meters off while metered lines exist: they keep billing.
- **Cleanup:** invoice delete and customer delete call `MeterService.ForgetInvoices` (clears the
  claim and snapshot, so the month can be billed again); customer delete removes meters; item
  delete clears `service_item_id`. New delete paths must do the same.
- Items is held on while Meters is on (`ItemService.Enabled`, the Vendors pattern in Settings).
- `LineBuilder.Metered` opts a form into metered rows (caption; locked on the schedule form,
  unlocked in the pending form). Other forms never set it. Meter prices are kept to 4 decimals
  (refused beyond) and written with `Rules/MeterPrice.Text`, so $0.035 is not rounded in a form and
  saved back changed; `SameAsShown` allows only that rounding (qty x 0.00005 + 0.005).
- A month's unit price is the rate itself (`MeterValue.UnitPrice`, `PendingInvoiceLine.MeterUnitPrice`),
  never amount / quantity, so a month at quantity 0 shows $0.02. A set total with quantity 0 bills as
  1 x the total.
- Smoke: `tools/Smoke/Smoke-Meters.ps1`. `MeterTests` covers the billing rules.

## 2.15: review round 2 (payment types, Create in Stripe, item dates)

No 1.x table touched and no settings row added (ParityTests stays 25). Four new tables:
`payment_types`, `customer_payment_pref`, `invoice_payment_method`, `service_item_dates`.

- **Payment types** (`Services/PaymentTypeService.cs`, Settings > Payment Types): `code` is what
  `payments.method` / `expense_payments.method` store and never changes; `label` is editable.
  Starters keep the 1.x codes (`cash`, `check`, `venmo`, `ach`, `credit_card` shown as "Card",
  `other`), seeded once when the table is created, so a deleted or hidden one never comes back. A
  new type's code is its label lowercased (1.x shows unknown codes with `str.title()`). Starters
  and types in use can only be hidden; one must stay shown. `Loader.PaymentLabels` puts the label
  on payments (`TypeLabel`). `stripe` and `account_credit` are reserved names, never types.
- **Side rows for 1.x tables** (`customer_payment_pref`, `invoice_payment_method`,
  `service_item_dates`) carry the parent's `created_at` (items: its description) and are read with
  an `IS` match, and `Schema.Ensure` sweeps orphans, so a row id reused after a 1.x delete never
  inherits them. Deletes clear them (`PaymentTypeService.ForgetCustomer/ForgetInvoices`,
  `ItemService.Delete`): new delete paths must too.
- **Defaults:** an invoice takes the customer's preferred type when created (form, Bill, recurring
  `WriteInvoice`); the invoice form follows the customer until the user changes it. Record Payment
  starts on `PaymentTypes.DefaultFor(invoice, customer)`: invoice method, then preferred, then the
  first shown type. Existing databases start everyone on Cash (Jon).
- **Stripe methods** (`Rules/StripeMethods`): `ach` -> `us_bank_account` only, `credit_card` ->
  `card` only, anything else -> Stripe's default. Sent as `payment_settings.payment_method_types`
  and stored in the link (`MethodTypes`); part of the idempotency stamp. Changing an open invoice's
  method marks it `ChangedHere`. Stripe refuses a type the account has not turned on; the fake
  does the same (`EnabledMethodTypes`), before anything is saved.
- **Create in Stripe** = `SendInvoice(id, email: false)`: created and finalized, `auto_advance`
  off, not emailed, payable by link (card badge "Created in Stripe"). `SendInvoice(id)` on such an
  open link is the later send (`SendCreated`): under the sync lock it syncs that invoice first
  (paid, voided or revised meanwhile: nothing is sent), runs `PrepareSend`, checks Stripe still
  asks the balance, then `gateway.SendInvoice` (key from the Stripe id: one email). The card's Send
  calls `SendCreatedInvoice`, which refuses unless that copy is still open and un-emailed, so a stale
  page never creates a new one. `PushChanges` recreates a never-emailed copy without emailing, and
  refuses (voiding nothing) when the method would add an ACH-only or Card-only limit the copy lacks:
  that is done by hand, Void then Create. Whether a copy is emailed is part of the idempotency stamp.
  Auto-send and Approve & Send still email.
- **Changed here, for methods** compares the new method's limit with the open copy's `MethodTypes`,
  not with the previous side row; the edit form sends a method only when it was changed, so editing
  an older invoice (no method row) never marks it changed.
- **Stripe lists invoice lines newest first** (seen live 2026-12-18); `StripeGateway.InvoiceLines`
  reverses them, and `StripeLines.FromStripe` drops our Rounding item (qty 1, under $1) wherever it
  is, because a Dashboard-added item comes after it. Before 2.15 a Dashboard edit of a part-cent
  invoice could not be copied; one is still reported, not copied, when the half cent rounds the
  other way (a real one-cent conflict).
- **Dashboard links** (`StripePay/StripeUrls`): Open in Stripe, Open Invoice (hosted page). Off-screen
  test runs show "Would open: <url>" instead of starting a browser (`MainWindow.OpenLink`).
- **Item dates** (`Rules/ServiceMonth`): `current` / `previous`, counted from the invoice date
  (`LineBuilder.Anchor`). `LineBuilder.Items` lists matches while typing (popup, only with keyboard
  focus). Nothing is preselected: Tab / Enter pick only after Down / Up or a click, and a pick never
  replaces a price already on the line. An exact name fills a blank price and empty dates, and takes
  them back if the name is then edited or shortened with the values untouched (`Row.Auto`); typing on
  past the full name keeps them. The list sets `Surface` / `Text` itself (no theme style covers ListBox). **This Month / Last Month** buttons sit on every service-dates row.
- **Filter tabs** are `Ui.FilterTab` (text and badge centred, 8px apart in `Ui.Row(8)`): Invoices,
  Expenses, Purchase Orders, Work Orders.
- Smoke: `tools/Smoke/Smoke-Review215.ps1` (`-Keys` picks from the item list with real keys);
  Smoke-Stripe creates an ACH invoice in Stripe, opens it, then sends it. `StripeLiveTests` has a
  2.15 test (create without email, `invoice.sent` only after Send, ACH and Card limits).

## 2.16: hourly update check, idle lock

- The update check runs at start and then every hour from a `DispatcherTimer` in `MainWindow`
  (`StartUpdateChecks`); `DueToday` is gone. `update_last_check` still holds a date only.
- **Idle lock:** `lock_idle_minutes` (seeded `15`, ParityTests now counts 26 settings rows), shown as
  **Lock after** beside the password in Settings > Security only while a password or PIN is set
  (`AppPassword.IdleChoices` 5/10/15/30/60/Never=0; an odd value reads as 15). `MainWindow` tracks
  input in ProfitDjinn through `InputManager.PreProcessInput` (keys, buttons, wheel, and mouse moves
  that really move: WPF raises MouseMove for layout changes under a still mouse); input in other
  programs does not count. `AppPassword.IdleLockDue` is the rule.
- **Unlock no longer reloads the page** except for the start-up lock, so a form left half-typed when
  the idle lock (or the Lock button) fired is still there. So the page must be unreachable while
  locked: `ShowLock` disables every `Root` child but `LockLayer` (re-enabled on unlock), the lock
  screen cycles Tab, and `OnPreviewKeyDown` / `OnMouseNav` do nothing (no Back, Forward, F5).
  Locking closes the PDF preview (modal, `ShowDialog`: hiding it would end the dialog anyway) and
  an open dialog, as Lock always did. While a Windows dialog (file picker, message box) has the
  window disabled, the idle lock waits for it to close.
- Test runs (`PROFITDJINN_DATA_DIR`) can set `PROFITDJINN_IDLE_SECONDS=1` so idle minutes count as
  seconds. Smoke: `tools/Smoke/Smoke-Lock216.ps1`.

## 1.x reference (Flask, in legacy/)

Everything below describes the 1.x code in `legacy/`. It stays accurate for that code.

### What it does

- **Customers** — contact record, address, notes, and derived totals (invoiced,
  outstanding, paid, account credit).
- **Work orders** — one open work order per customer. Lines are logged as work happens
  (labor with hours x rate, or flat-rate items), grouped by `project_label`, and marked
  pending / completed. Completed lines get pulled onto an invoice and stamped billed.
- **Invoices** — line items, partial payments, and account credit applied against the
  balance. PDF output via `fpdf2`.
- **Service items** — a reusable price list for common line descriptions.
- **Admin** — users, roles, permissions, dynamic settings, audit log, database
  backup/restore.

### Run it

Venv lives outside the project so OneDrive never syncs it. Once per machine:

```
python -m venv C:\Dev\venvs\ProfitDjinn
C:\Dev\venvs\ProfitDjinn\Scripts\pip install -r requirements-dev.txt
```

From `legacy/` (`pip install -r legacy\requirements-dev.txt` the first time):

```
cd legacy
C:\Dev\venvs\ProfitDjinn\Scripts\python run_gui.py    # desktop window
C:\Dev\venvs\ProfitDjinn\Scripts\python run.py        # dev server, http://localhost:5000
C:\Dev\venvs\ProfitDjinn\Scripts\python -m pytest     # 33 tests, must be green before pushing
```

### Where the data lives — read before touching paths

`paths.py` at the project root is the single source of truth. Two modes:

| | Frozen EXE | From source |
| --- | --- | --- |
| data dir | `%LOCALAPPDATA%\ProfitDjinn` | `<project>\instance` |
| holds | `app.db`, `.secret_key`, `webview\`, backups | same |

**`paths.py` is deliberately at the project root, not in `app/`.** `run_gui.py` must know
these paths *before* it imports the app package, because `app/config.py` reads
`SECRET_KEY` and `DATABASE_URI` out of `os.environ` while its class bodies are being
evaluated at import time. Importing `app.paths` would trigger `app/__init__.py` and lose
that race. Keep `paths.py` free of app imports, and keep the environment assignments at
the top of `run_gui.py` above the `from app import create_app` line.

`.secret_key` must stay stable. Flask-Login signs the "remember me" cookie with it, so
regenerating it silently signs Jon out of every session.

### The desktop shell

`run_gui.py` uses **pywebview**, which hosts the Flask app in an Edge WebView2 window.
There is no Chrome process and no browser chrome. WebView2 ships with Windows 10/11, so
there is nothing for a user to install.

Two settings carry the whole "stay signed in" feature; do not change them casually:

- `webview.start(private_mode=False, storage_path=...)` in `run_gui.py`. `private_mode`
  **defaults to `True`**, which discards cookies when the window closes.
- `REMEMBER_COOKIE_DURATION` on `GUIConfig` in `app/config.py`, set to 3650 days.
  `SESSION_COOKIE_SECURE` and `REMEMBER_COOKIE_SECURE` must stay `False` there — the
  window talks plain HTTP to `127.0.0.1`, so a Secure cookie would never come back.

#### The bug this replaced

The old shell was `flaskwebgui`, which launched Chrome with
`--user-data-dir=<temp>/flaskwebgui<random-uuid>` and `rmtree`d it on exit. The remember
cookie was written correctly every time and then deleted, so sign-in never persisted and
Chrome's password manager started empty on every launch. `tests/test_stays_signed_in.py`
guards the server half of the fix. The browser half can only be verified by hand.

### Accounts and first start

No user is seeded. `_seed_database()` creates permissions, roles and settings (guarded
on `Role`, not `User`, so a fresh install with no account yet is not re-seeded on the
next start). `auth.require_setup_and_safe_password` (a `before_app_request` hook) sends
every request to `/auth/setup` until a user exists, then caches that in
`app.config["SETUP_COMPLETE"]`. Setup creates one `is_admin` user on the Administrator
role and signs them in; it redirects to login once any user exists.

Builds before 1.0.0-beta seeded `admin` / `LEGACY_DEFAULT_PASSWORD` (in
`app/blueprints/auth.py`, public in git history). Signing in with that password sets
`session["must_change_password"]` and the same hook pins the user to `/profile` until
either password-change path (profile form or `/api/change-password`) clears it. Both
paths refuse new == current. `tests/test_first_start.py` covers all of this, each test
on its own database via `create_app(config, overrides)`.

Version: `app/version.py`, injected as `app_version`, shown in the footer and on the
login and setup pages. Bump it per release; tag `v<version>`.

### Architecture

Application factory in `app/__init__.py`, four config classes in `app/config.py`
(`development` / `production` / `testing` / `gui`), extensions in `app/extensions.py`.

Blueprints: `auth`, `main`, `admin`, `database_mgr`, `customers`, `invoices`, `items`,
`work_orders`. Every route is login-gated; most are permission-gated with
`@permission_required('...')` from `app/utils/decorators.py`.

`work_orders_bp` is exempted from Flask-Limiter — rapid line entry blows past the
global 50/hour default. It is still login- and permission-gated. That default
(`["200 per day", "50 per hour"]` in `app/extensions.py`) applies to **every** route, not
just auth; exempt any future rapid-entry feature the same way.

**SQLite foreign keys are not enforced.** Nothing sets `PRAGMA foreign_keys=ON`, so
`ondelete="SET NULL"` on a column is documentation only. The SQLAlchemy relationship is
the only thing that touches a child row on parent delete; any other cross-table cleanup
has to be written in the route.

#### Invoices and credit

- `_next_invoice_number()` takes the highest existing `invoice_number` with the prefix
  and adds one. The `invoice_next_number` setting is only a seed for an empty table and
  is never written back.
- Account credit is applied from the record-payment dialog with method
  `account_credit`. It raises `Invoice.credit_applied` (capped at available credit and
  balance due) rather than creating a `Payment`, so `Customer.account_credit` draws
  down. `net_total` = total minus `credit_applied`, and every paid/balance figure uses it.
- `mark_unpaid` deletes **all** payment records on the invoice.

#### Work orders: why, and what must not regress

Built 2026-07-24 for one reason Jon stated: he stops at a customer several times over
weeks and forgets to bill the work. Every choice serves "never lose billable work."

- One rolling tab per customer that never closes (`work_orders.customer_id` UNIQUE,
  auto-created on first view). The optional per-line `project_label` keeps it
  navigable; unlabeled lines group under "General", sorted last.
- `pending -> completed -> billed` in one list; pending lines are the punch list.
- Billing is a preview screen Jon drives: pick lines, pick a roll-up (one line / by type
  / every line), hand-edit the invoice lines. The roll-up is computed client-side; the
  server consumes the final `line_items_json` and re-validates the selected line ids.
  Unchecked work stays on the tab.
- `WorkOrderLine.amount` is always recomputed server-side as `quantity * rate`; a posted
  amount is never trusted. Billed lines reject edit and delete.
- He asked for a no-charge flag and a private internal note per line, and **declined**
  priority flags and due dates. Don't add them back uninvited.
- `default_hourly_rate` ships as `0.00` on purpose: a guessed rate would silently produce
  wrong invoices.
- **Load-bearing:** `invoices.delete()` resets that invoice's work order lines to
  `completed` instead of orphaning them. `WorkOrderLine.effective_status` is the second
  net for lines whose invoice vanished any other way.

#### Settings, not constants

Anything a user might want to change lives in the `settings` table and is read with
`get_setting()` (`app/utils/settings.py`), which is injected into every template.
Company name and address on invoices, invoice/work-order number prefixes and next
number, theme, font scale, login layout, hourly rate default — all settings. Don't
hardcode any of them. The desktop window title comes from `app_name` for the same reason.

Three bootstrap functions run inside the app context on every start and are all
idempotent: `_ensure_invoice_settings()`, `_ensure_permissions()`,
`_apply_brand_defaults()`. Add new settings and permissions there so existing
databases pick them up.

#### Migrations — read this before changing a model

`migrations/` is **empty**. Flask-Migrate is installed but `flask db init` was never run.
Schema changes are handled two ways instead:

1. `db.create_all()` on startup creates any missing table.
2. `_run_migrations()` in `app/__init__.py` hand-writes `ALTER TABLE` for new columns
   on existing tables, guarded by an inspector check.

`create_all()` will not add a column to a table that already exists. If you add a
column to a model, you must also add a guarded `ALTER TABLE` to `_run_migrations()`
or it will silently fail against the live database.

#### The login page is duplicated

`app/templates/auth/login.html` contains the form twice — once for the `left` layout and
once for `top`, chosen by the `login_logo_layout` setting. Both copies share the same
element ids because only one renders at a time. **Any change to the login form has to be
made in both blocks.**

### Building the EXE

```
build.bat
```

Output goes to `C:\Dev\ProfitDjinn\dist\ProfitDjinn\`, outside OneDrive, because it is
50+ MB of regenerable files. The EXE is standalone — the database is in
`%LOCALAPPDATA%`, so the build folder can be deleted and rebuilt at will.

`profitdjinn.spec` notes:

- `hiddenimports` lists every blueprint, model, and form module by name. **A new one
  must be added there** or the frozen EXE breaks while the dev server works. The Items
  feature shipped without this and was backfilled 2026-07-24.

- pywebview reaches WebView2 through .NET, so `webview`, `webview.platforms.winforms`,
  `webview.platforms.edgechromium`, `clr`, `clr_loader`, and `pythonnet` are all explicit
  hidden imports. PyInstaller finds none of them on its own: the platform backend is
  chosen at runtime.
- `collect_data_files("webview")` is required for `webview/js/` and the WebView2 interop
  DLLs in `webview/lib/`. Without it the window opens blank.
- **UPX is off on purpose.** It can corrupt .NET assemblies, and the failure shows up
  when the window opens rather than when the build runs.

### Known gaps

- `migrations/` empty (above).
- The invoice PDF has only been checked by eye, not asserted against a fixture.
- `scripts/import_old_data.py` reads `Old-Database-TV2/`, which is gitignored, so the
  importer is not runnable from a fresh clone.
- No EXE file-version resource; the version is visible in the UI only.
