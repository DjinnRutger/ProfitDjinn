# ProfitDjinn

Invoicing and customer management for a one-person business, as a Windows desktop app.
Track customers, log work on a rolling work order as you do it, turn finished work into
invoices, record payments and account credit, and print or save invoice PDFs.

**Download:** get `ProfitDjinn.exe` from the [Releases](https://github.com/DjinnRutger/ProfitDjinn/releases)
page and run it. It is one file with nothing to install: .NET is built in. Windows 10 or 11.
Windows SmartScreen may warn because the file is not code-signed; choose More info > Run anyway.

## Using it

- **First start** opens the dashboard on an empty database. Put your business name, address
  and payment terms on your invoices under **Settings > Invoices**, and your hourly rate under
  **Settings > Work Orders**.
- **Customers**: contact details, notes, and totals (invoiced, paid, outstanding, credit).
- **Work Orders**: each customer has one rolling tab. Add to-dos, log work (hours x rate, or
  parts and services), mark lines no-charge, then **Bill** them onto an invoice as one line,
  grouped by type, or line by line. Anything not billed stays on the tab.
- **Customer and vendor boxes**: type part of a name and it fills in the rest; a new name
  gets an **Add Customer** / **Add Vendor** button that adds it without leaving the form.
- **Invoices**: line items, optional service dates per line ("Service: 09/01/26 -
  09/30/26", or **This Month** / **Last Month** for the whole month of the invoice date or the
  one before), partial payments, overpayments that become account credit, applying credit to
  another invoice, Preview (see the PDF without saving it), Print and PDF. Typing in a line's
  description lists matching service items; pick one (or type its full name) to fill in its
  price and its default service dates.
- **Payment types** (2.15, **Settings > Payment Types**): Cash, Check, Venmo, ACH, Card and
  Other to start; add your own (Zelle, Wire...), rename, reorder or hide them. A customer can
  have a **Preferred Payment Method**: their invoices start on it and **Record Payment** opens
  on it. Each invoice has its own Payment Method; with Stripe, ACH lets the customer pay only by
  bank and Card only by card.
- **Service items** can have **Default Service Dates**: the current month, or last month (in
  arrears), counted from the invoice's date.
- **Recurring invoices**: on a customer, **Recurring Invoice** sets up an invoice that repeats
  every month or year: its lines, the first date and the day of the month. ProfitDjinn creates
  each one on its date (the next time it opens), with the next invoice number. Write `{month}`
  and `{year}` in a line to show the billing period ("Lawn care - November 2026"). The
  **Invoices** page lists what is **Upcoming**; open one to see it like a normal invoice,
  and Print, PDF or **Issue Now** to send it early (it keeps its scheduled date). **Skip**
  passes on one date. A line can print the period it bills as its service dates. The
  Dashboard counts the invoices due in the next 30 days.
- **Approval before invoicing** (2.13): tick **Require approval** on a recurring invoice and each
  one waits under **Pending Approval** on the Invoices page instead of being created. Check it,
  change its date, lines or notes, then **Approve** (it gets its number then; nothing is sent),
  **Approve & Send** (with Stripe on), **Hold** it out of **Approve Selected**, or **Cancel** that
  date. A waiting invoice counts in no total or report.
- **Meters** (2.14, Settings > Features, off by default): usage billed per customer, such as AI
  tokens, SMS or storage. Each meter has a default quantity and price and bills the current or
  the previous month; set one month's values on the **Meters** page without changing the
  defaults. Put a meter on a monthly recurring invoice with **Add Metered Line**: each invoice
  takes that month's values, a month at $0 is left off, and a month is never billed twice. The
  meter page shows which invoice billed each month.
- **Revenue**: collected revenue by month or year, by customer, and your top ten customers
  over the last 12 months.
- **Items**: a price list for quick-adding common lines.
- **Expenses** (optional, off until you turn it on in **Settings > Expenses**): vendors, bills
  and purchases with partial payments, due dates and overdue flags, receipts (PDFs or photos)
  attached to each expense, and recurring expenses (rent, subscriptions, insurance) that add
  themselves every month or year, either already paid or as a bill to pay. Categories start
  from a common small-business tax list and can be renamed, added or hidden. Turning
  Expenses off hides it again; nothing is deleted.
- **Profit & Loss** (with Expenses on): income, expenses, net profit and margin for any year,
  month by month, with expenses by category (the totals you need for a tax return) and by
  vendor. **Cash** basis (money received and paid, on the day it moved; how most small
  businesses file) or **Accrual** (invoice and expense dates, paid or not). Export the P&L or
  every expense as CSV for a spreadsheet or your accountant, or save a one-page PDF. The
  Dashboard shows this year's net profit. Click any figure (a tile, a month, a category, a
  vendor, a bar or a slice) to see every payment, invoice or expense behind it and how it was
  worked out; each one opens its record.
- **Settings > Security** sets an optional app password or PIN, asked for at start (and by **Lock**
  in the sidebar). While one is set, ProfitDjinn also locks itself after 15 minutes with no typing
  or mouse use in it (2.16; **Lock after** beside the password: 5 minutes to 1 hour, or Never).
  It keeps casual eyes out on a shared PC; it does not encrypt the data.
- **Themes**: Light, Dark and Terminal, from the button at the top right or **Settings >
  Appearance**.
- **Settings > Features** turns Work Orders, the Revenue report, Service Items, Vendors,
  Expenses, Purchase Orders and Bank Accounts on or off; off hides them and keeps the data.
  Expenses and Purchase Orders both need Vendors, so Vendors stays on while either is on.
- **Purchase Orders** (optional): order from a vendor with as many lines as you need, numbered
  like invoices (prefix and starting number in **Settings > Purchase Orders**), printed as a
  classic PO form on your letterhead, and marked Received or Cancelled. A vendor's page lists
  the orders sent to them.
- **Letterhead**: in **Settings > Business**, add your logo (PNG or JPEG, any size), a contact
  line ("Jane Smith, Owner") and the services you offer. They print at the top of purchase
  orders, and of invoices once you set any of them.
- **Expenses extras**: mark categories as cost of revenue (the P&L then shows gross profit),
  say who paid (business, your own money to be paid back, or no cash), and log mileage
  (miles x your rate).
- **Bank accounts** (optional): checking, card and payment-processor accounts, owner
  contributions and draws, transfers and payouts, pending versus cleared, and reconciling to
  your statement. Payments can say which account the money went to. Never changes invoices.
- **Recurring revenue**: the Recurring Invoices page shows monthly and yearly recurring
  revenue and active clients.
- **Online payments with Stripe** (optional, off until you turn it on in **Settings > Online
  Payments** and paste a key from your own Stripe account). **Create & Send with Stripe** on an
  invoice creates the same invoice in Stripe, which emails it with a pay-online link (card or
  bank) and hosts the payment page; the link also prints on the invoice PDF. **Create in Stripe**
  (2.15) creates it without emailing it, so you can check it with **Open in Stripe** (your Stripe
  Dashboard) or **Open Invoice** (the customer's payment page) first, then **Send with Stripe**.
  It can be paid by its link as soon as it is created. Recurring invoices can be
  sent this way automatically. When the customer pays, ProfitDjinn records the payment and marks
  the invoice paid the next time it syncs (at start, every 15 minutes while open, or **Sync with
  Stripe** on the Invoices page; a desktop app cannot be notified by Stripe, so it asks), and
  records Stripe's fee as an expense when Expenses is on.
  - **No duplicate customers.** The first time a customer is sent an invoice, ProfitDjinn shows
    the Stripe customers that look like the same person (same email or phone, the same name
    written differently, or a typo) and you pick one, or confirm creating a new one. **Match
    Customers to Stripe** in Settings does this for everyone at once. A linked customer's page
    shows who Stripe bills and any difference in name or email.
  - **Email required.** Stripe will only send a pay-online invoice to a customer with an email
    address, so add it to the customer in your Stripe Dashboard before sending.
  - **Key:** a restricted key (Stripe Dashboard > Developers > API keys) is safer than the
    secret key. Give it **Write** on Customers, Invoices and Invoice items, and **Read** on
    Payment intents, Charges and Balance transactions (taken from Stripe's API reference; the
    beta was tested with a full test-mode secret key, not yet with a restricted one). A test key (`rk_test_...`) works with
    Stripe's test mode and moves no real money.
  - **Changing a sent invoice.** A Stripe invoice cannot change once sent. You can still change
    its lines here: the invoice page then shows "Changed here", and **Sync with Stripe** (on the
    invoice, its customer or the Invoices list) asks before it voids the Stripe copy and sends the
    new version, so Stripe emails the customer a new link. If the customer already paid the old
    one, that payment is recorded and nothing is sent again; **Send Again** asks for what is
    left. The automatic syncs never void or send anything. Its customer, deleting it, and a
    partial payment or credit still wait until you **Void in Stripe**. Paying it in full by cash
    or check here tells Stripe it was paid, so the customer is not chased.
  - **Edited in the Stripe Dashboard.** Stripe replaces an edited invoice with a new one. Sync
    follows it, collects its payments, and copies its lines here when they add up to what Stripe
    asks for (not if Stripe added tax or a discount: then the notice says so).
  - **Sync buttons.** The invoice page's Online Payment card and the customer page's Stripe card
    each have a Sync button for just that invoice or customer.
- **Settings** is grouped into sections (Business, Features, Invoices, Payment Types, Purchase Orders, Work Orders, Expenses,
  Online Payments, Appearance, Security, Backup, Updates). Changes are saved with the **Save Changes** bar that
  appears at the bottom when you change something.
- **Updates**: at start and then every hour (2.16) ProfitDjinn checks GitHub for a newer version and, if there is one,
  shows an "Update available" badge at the bottom of the window that opens the release page.
  Nothing about you or your data is sent. Turn it off in **Settings > Updates & About**.

## Your data

Everything is in one SQLite file, `%LOCALAPPDATA%\ProfitDjinn\app.db`. Replacing or deleting
`ProfitDjinn.exe` never touches it.

- **Backup & Restore** (sidebar) saves a complete copy and restores one. A restore checks
  the file first, needs a confirm, and keeps a safety copy of your current data next to it
  (`app.db.pre_restore_<date>`), put back automatically if the restore fails.
- **Backup reminder** (on by default, every 7 days): when ProfitDjinn opens, it asks you to
  save a backup. "Back Up Now" or "Not Now", it then waits the full interval again; making a
  backup from Backup & Restore also restarts the count. A new install waits the interval
  before the first reminder. Turn it off or change the days in Settings > Backup.
- **Updating:** close ProfitDjinn, replace `ProfitDjinn.exe`, start it. The new version
  upgrades the database itself. Before it changes anything, it saves a copy to
  `%LOCALAPPDATA%\ProfitDjinn\backups\pre-upgrade_<date>_from-<old>_to-<new>.db`; the newest
  five are kept. To go back, restore one of those from Backup & Restore.
- To move to a new PC: back up, install the exe there, restore.
- Custom logo and sidebar icon: `%LOCALAPPDATA%\ProfitDjinn\branding\`.
- **Stripe key**: `%LOCALAPPDATA%\ProfitDjinn\stripe.key`, encrypted for your Windows account
  only. It is never in the database or a backup: on a new PC, paste the key again.

## Coming from 1.x

2.0 opens the 1.x database where it already is, unchanged; the first start only adds two
settings. 1.x can still open the file afterwards, so going back is safe. Users and roles are
gone: one optional app password replaces sign-in. The bugs 2.0 fixes on the way are listed
in `docs/port-spec.md` under "Fixed in 2.0".

## Building from source

Needs the .NET 8 SDK (or later).

```
.\build.ps1                          # runs the tests, then publishes the single exe
dotnet test tests\ProfitDjinn.Tests  # 65 tests
dotnet run --project src\ProfitDjinn.App
```

Output goes to `artifacts\publish\ProfitDjinn.exe`, or wherever a `Directory.Build.local.props`
sets `DevRoot`. To try a build without touching your real data, set
`PROFITDJINN_DATA_DIR` to an empty folder first; the window title then says `[test data]`.

| Folder | What it is |
| --- | --- |
| `src/ProfitDjinn.Core` | data, business rules, services, invoice PDF |
| `src/ProfitDjinn.App` | the WPF app: shell, themes, controls, screens |
| `tests/ProfitDjinn.Tests` | unit and parity tests |
| `tools/` | parity harness against 1.x, icon converter, smoke tests |
| `docs/` | behaviour and design specs for the port |
| `legacy/` | the 1.x Flask app, kept for reference and as the rollback path |

## License

MIT. See `LICENSE`. Bundled: Bootstrap Icons (MIT), Inter and VT323 fonts (SIL OFL), PDFsharp
(MIT), PDFium (BSD-3/Apache-2.0) via bblanchon.PDFium, Dapper (Apache-2.0),
Microsoft.Data.Sqlite (MIT).
