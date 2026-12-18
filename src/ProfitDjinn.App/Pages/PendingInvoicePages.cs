using System.Windows;
using System.Windows.Controls;
using ProfitDjinn.App.Controls;
using ProfitDjinn.App.Infrastructure;
using ProfitDjinn.App.Shell;
using ProfitDjinn.Core;
using ProfitDjinn.Core.Model;
using ProfitDjinn.Core.Rules;
using ProfitDjinn.Core.Services;

namespace ProfitDjinn.App.Pages;

/// <summary>
/// 2.13. What the approval pages share: the action handlers (so the list, the card on Invoices and
/// the detail page behave the same) and the in-memory invoice used for the preview.
/// </summary>
public static class PendingUi
{
    /// <summary>The invoice as it will be, for the preview. "DRAFT" where the number goes: it has none yet.</summary>
    public static Invoice AsInvoice(PendingInvoice p) => new()
    {
        InvoiceNumber = "DRAFT",
        CustomerId = p.CustomerId,
        Customer = p.Customer,
        Date = p.InvoiceDate,
        Notes = p.Notes ?? "",
        Term1 = p.Term1 ?? "",
        Term2 = p.Term2 ?? "",
        // 2.14: as it will be approved, so a metered line at $0 is left off.
        Lines = p.Lines.Where(l => !(l.IsMetered && l.Amount == 0)).Select(Line).ToList(),
    };

    public static InvoiceLine Line(PendingInvoiceLine l) => new()
    {
        Description = l.Description, Quantity = l.Quantity, Amount = l.Amount, ServiceStart = l.ServiceStart, ServiceEnd = l.ServiceEnd,
    };

    /// <summary>2.14. The note under a metered line: its meter and month, and whether it still follows the meter.</summary>
    public static string? MeterNote(PendingInvoiceLine l)
    {
        if (!l.IsMetered || l.MeterPeriod is null) return null;
        string what = $"Metered: {l.MeterName ?? "meter"}, {MeterMonth.Label(l.MeterPeriod)}";
        if (l.Edited) return $"{what}. Changed here, so it no longer follows the meter.";
        return l.Amount == 0
            ? $"{what}. $0 for now: left off if it is still $0 when approved."
            : $"{what}. Follows the meter until approved.";
    }

    public static string Who(PendingInvoice p) => p.Customer?.Name ?? "a deleted customer";

    /// <summary>Approve: the invoice is created with the next number and opened. Nothing is sent.</summary>
    public static async Task ApproveAsync(MainWindow shell, PendingInvoice p)
    {
        if (!await shell.Confirm(
                $"Approve the {Ui.Date(p.InvoiceDate)} invoice for {Who(p)} ({Ui.Money(p.Total)})? It is created with the next invoice number. Nothing is sent to the customer.",
                "Approve", title: "Approve this invoice?"))
            return;
        Run(shell, () =>
        {
            var issued = shell.Store.RecurringInvoices.Approve(p.Id);
            shell.Navigate(Routes.Invoice(shell, issued.InvoiceId),
                Notice.Success($"Invoice {issued.InvoiceNumber} approved and created, dated {Ui.Date(issued.Date)}. It has not been sent."));
        });
    }

    /// <summary>
    /// Approve &amp; Send: links the customer to Stripe first if needed (always the user's choice),
    /// says who Stripe will email, approves, then sends. The approval is saved before Stripe is
    /// called, so a send refusal leaves an approved invoice and says why.
    /// </summary>
    public static async Task ApproveAndSendAsync(MainWindow shell, PendingInvoice p)
    {
        var store = shell.Store;
        if (store.Stripe.LinkedCustomer(p.CustomerId) is null && !await StripeUi.ChooseCustomerAsync(shell, p.CustomerId)) return;
        var link = store.Stripe.LinkedCustomer(p.CustomerId);
        if (link is null) return;
        string to = link.Data.Email.Length > 0
            ? $"Stripe emails it with a payment link to {link.Data.Email}."
            : "Stripe has no email for this customer and needs one to send. It is approved either way; add the email in Stripe, then use Create & Send with Stripe on the invoice.";
        if (!await shell.Confirm(
                $"Approve the {Ui.Date(p.InvoiceDate)} invoice for {Who(p)} ({Ui.Money(p.Total)}) and send it with Stripe? It is created with the next invoice number. {to}",
                "Approve & Send", title: "Approve and send this invoice?"))
            return;
        IssuedInvoice issued;
        try { issued = store.RecurringInvoices.Approve(p.Id); }
        catch (UserFacingException ex) { shell.ShowError(ex.Message); return; }
        shell.Navigate(Routes.Invoice(shell, issued.InvoiceId), Notice.Info($"Invoice {issued.InvoiceNumber} approved. Sending it with Stripe..."));
        var notice = await StripeUi.Run(shell, () => store.Stripe.SendApproved(new[] { issued })!);
        if (notice is not null) shell.Reload(notice);
    }

    public static void Hold(MainWindow shell, PendingInvoice p) =>
        Run(shell, () => shell.Reload(p.IsHeld ? shell.Store.RecurringInvoices.Release(p.Id) : shell.Store.RecurringInvoices.Hold(p.Id)));

    /// <summary>Cancel: no invoice for that date, ever. Asks first.</summary>
    public static async Task CancelAsync(MainWindow shell, PendingInvoice p, bool backToList)
    {
        if (!await shell.Confirm(
                $"Cancel the {Ui.Date(p.Date)} invoice for {Who(p)}? No invoice is created for that date, and the schedule will not make it again.",
                "Cancel Invoice", danger: true, title: "Cancel this invoice?"))
            return;
        Run(shell, () =>
        {
            var notice = shell.Store.RecurringInvoices.Cancel(p.Id);
            if (backToList) shell.Navigate(Routes.PendingInvoices(shell), notice);
            else shell.Reload(notice);
        });
    }

    public static void Preview(MainWindow shell, PendingInvoice p) => Run(shell, () =>
        PdfPreviewWindow.Show(shell, Core.Pdf.InvoicePdf.Render(AsInvoice(p), shell.Store.Settings.Company()),
            $"Pending invoice for {Who(p)}, {Ui.Date(p.InvoiceDate)}", save: null, print: null));

    /// <summary>The badge for a row: waiting, or on hold.</summary>
    public static UIElement Status(PendingInvoice p) => p.IsHeld ? Ui.Badge("On Hold", "secondary") : Ui.Badge("Pending", "warningdark");

    public static void Run(MainWindow shell, Action action)
    {
        try { action(); }
        catch (UserFacingException ex) { shell.ShowError(ex.Message); }
    }
}

/// <summary>
/// 2.13. Every recurring invoice waiting for approval, paged. Tick rows to approve several at once;
/// held ones cannot be ticked.
/// </summary>
public sealed class PendingInvoicesPage : AppPage
{
    private readonly HashSet<long> _ticked = new();
    private readonly List<PendingInvoice> _all;
    private readonly Button _approveSelected;
    private readonly Button? _sendSelected;

    public override string NavKey => "invoices";
    public override IReadOnlyList<Crumb> Crumbs => new[] { new Crumb("Invoices", () => Shell.Navigate(Routes.Invoices(Shell))), new Crumb("Pending Approval") };

    public PendingInvoicesPage(MainWindow shell, int pageNumber = 1) : base(shell)
    {
        _all = Store.RecurringInvoices.ListPending().ToList();
        var slice = Paging.Slice(_all, pageNumber);
        int held = _all.Count(p => p.IsHeld);

        _approveSelected = Ui.Button("Approve Selected", "Btn.Success", "check2-all", () => ApproveSelected(send: false));
        _approveSelected.IsEnabled = false;
        if (Store.Stripe.Enabled)
        {
            _sendSelected = Ui.Button("Approve & Send Selected", "Btn.OutlineSuccess", "send", () => ApproveSelected(send: true));
            _sendSelected.IsEnabled = false;
        }
        string lead = _all.Count == 0 ? "Nothing is waiting."
            : $"{_all.Count} waiting{(held > 0 ? $", {held} on hold" : "")}. Approving creates the invoice with the next number; nothing is sent.";
        var page = new StackPanel();
        page.Children.Add(Ui.PageHeaderWithGlyph("hourglass-split", "Pending Approval", lead, null,
            _sendSelected is null ? new UIElement[] { _approveSelected } : new UIElement[] { _sendSelected, _approveSelected }));

        var columns = new List<Column<PendingInvoice>>
        {
            new("", Ui.Px(44), p =>
            {
                var box = new CheckBox { IsChecked = _ticked.Contains(p.Id), IsEnabled = !p.IsHeld, VerticalAlignment = VerticalAlignment.Center,
                    ToolTip = p.IsHeld ? "On hold: release it to approve it with the others." : null };
                System.Windows.Automation.AutomationProperties.SetName(box, $"Select {PendingUi.Who(p)} {Ui.Date(p.Date)}");
                box.Checked += (_, _) => { _ticked.Add(p.Id); Update(); };
                box.Unchecked += (_, _) => { _ticked.Remove(p.Id); Update(); };
                return box;
            }),
            new("Date", Ui.Auto, p => Ui.Text(Ui.Date(p.InvoiceDate), "Body", 14.4)),
            new("Customer", Ui.Star(), p => Ui.Link(PendingUi.Who(p), () => Shell.Navigate(Routes.Customer(Shell, p.CustomerId)), bold: false)),
            new("Invoice", Ui.Star(1.3), p => Ui.Text(p.Lines.FirstOrDefault()?.Description ?? "", "Body", 14.4)
                .Also(t => t.TextTrimming = TextTrimming.CharacterEllipsis)),
            new("Amount", Ui.Auto, p => Ui.Text(Ui.Money(p.Total), "Money"), HorizontalAlignment.Right),
            new("Status", Ui.Auto, PendingUi.Status, HorizontalAlignment.Center),
            new("", Ui.Auto, p => Actions(Shell, p), HorizontalAlignment.Right),
        };
        FrameworkElement body = _all.Count == 0
            ? Ui.Stack(0, Table.Build(columns, Array.Empty<PendingInvoice>()),
                Ui.Empty("check2-circle", "Nothing is waiting for approval.", "Back to Invoices.", () => Shell.Navigate(Routes.Invoices(Shell))))
            : Table.Build(columns, slice.Items, onRowClick: p => Shell.Navigate(Routes.PendingInvoice(Shell, p.Id)));
        if (Pager.Build(slice, "pending invoices", n => Shell.Navigate(Routes.PendingInvoices(Shell, n))) is { } pager)
            body = Ui.Stack(0, body, pager);
        page.Children.Add(Ui.Card(body, bodyPadding: new Thickness(0)));
        Content = page;
    }

    /// <summary>The row buttons, shared with the card on the Invoices page.</summary>
    public static FrameworkElement Actions(MainWindow shell, PendingInvoice p) => Ui.Row(4,
        Ui.IconButton("eye", "Btn.OutlineSecondary", "View", () => shell.Navigate(Routes.PendingInvoice(shell, p.Id))),
        Ui.IconButton("check-lg", "Btn.OutlineSuccess", "Approve", () => _ = PendingUi.ApproveAsync(shell, p)),
        Ui.IconButton("pencil", "Btn.OutlinePrimary", "Edit", () => shell.Navigate(Routes.EditPendingInvoice(shell, p.Id))),
        Ui.IconButton(p.IsHeld ? "play-circle" : "pause-circle", "Btn.OutlineSecondary", p.IsHeld ? "Release" : "Hold", () => PendingUi.Hold(shell, p)),
        Ui.IconButton("x-lg", "Btn.OutlineDanger", "Cancel this invoice", () => _ = PendingUi.CancelAsync(shell, p, backToList: false)));

    private void Update()
    {
        _approveSelected.IsEnabled = _ticked.Count > 0;
        _approveSelected.Content = _ticked.Count > 0 ? $"Approve Selected ({_ticked.Count})" : "Approve Selected";
        if (_sendSelected is not null)
        {
            _sendSelected.IsEnabled = _ticked.Count > 0;
            _sendSelected.Content = _ticked.Count > 0 ? $"Approve & Send Selected ({_ticked.Count})" : "Approve & Send Selected";
        }
    }

    /// <summary>
    /// Approves the ticked invoices; with <paramref name="send"/>, then sends each with Stripe.
    /// A customer not linked to Stripe is approved and reported as not sent (linking is done one
    /// customer at a time, from the customer's page).
    /// </summary>
    private async void ApproveSelected(bool send)
    {
        var chosen = _all.Where(p => _ticked.Contains(p.Id) && !p.IsHeld).ToList();
        if (chosen.Count == 0) return;
        string n = chosen.Count == 1 ? "invoice" : "invoices";
        string what = send
            ? $"Approve {chosen.Count} {n} ({Ui.Money(PyMath.Sum(chosen, p => p.Total))}) and send each with Stripe? Each is created with the next invoice number, then Stripe emails it with a payment link. One that cannot be sent is still approved, and the notice says why."
            : $"Approve {chosen.Count} {n} ({Ui.Money(PyMath.Sum(chosen, p => p.Total))})? Each is created with the next invoice number. Nothing is sent.";
        if (!await Shell.Confirm(what, send ? "Approve & Send" : "Approve", title: send ? "Approve and send these invoices?" : "Approve these invoices?"))
            return;
        List<IssuedInvoice> approved;
        List<string> problems;
        try { (approved, problems) = Store.RecurringInvoices.ApproveMany(chosen.Select(p => p.Id)); }
        catch (UserFacingException ex) { Shell.ShowError(ex.Message); return; }
        var parts = new List<string>();
        bool warn = problems.Count > 0;
        if (send && approved.Count > 0)
        {
            _approveSelected.IsEnabled = false;
            if (_sendSelected is not null) _sendSelected.IsEnabled = false;
            var sent = await StripeUi.Run(Shell, () => Store.Stripe.SendApproved(approved)!);
            if (sent is not null) { parts.Add(sent.Message); warn |= sent.Kind == NoticeKind.Warning; }
        }
        else if (approved.Count > 0)
            parts.Add($"{approved.Count} {(approved.Count == 1 ? "invoice" : "invoices")} approved: {string.Join(", ", approved.Select(i => i.InvoiceNumber))}. Nothing was sent.");
        parts.AddRange(problems);
        if (parts.Count == 0) { Shell.Reload(); return; }
        Shell.Reload(warn ? Notice.Warning(string.Join(" ", parts)) : Notice.Success(string.Join(" ", parts)));
    }
}

/// <summary>2.13. One invoice waiting for approval, shown the way an invoice is, with what can be done to it.</summary>
public sealed class PendingInvoicePage : AppPage
{
    private readonly PendingInvoice _p;

    public override string NavKey => "invoices";
    public override IReadOnlyList<Crumb> Crumbs => new[]
    {
        new Crumb("Invoices", () => Shell.Navigate(Routes.Invoices(Shell))),
        new Crumb("Pending Approval", () => Shell.Navigate(Routes.PendingInvoices(Shell))),
        new Crumb(PendingUi.Who(_p)),
    };

    public PendingInvoicePage(MainWindow shell, long id) : base(shell)
    {
        _p = Store.RecurringInvoices.GetPending(id);
        var p = _p;
        var c = p.Customer ?? new Customer();
        RecurringInvoice? schedule = null;
        try { schedule = Store.RecurringInvoices.Get(p.RecurringId); } catch (UserFacingException) { }

        // ---- header
        var lead = new WrapPanel();
        lead.Children.Add(Ui.Link(c.Name, () => Shell.Navigate(Routes.Customer(Shell, p.CustomerId)), bold: false).Also(l => l.FontSize = 14));
        lead.Children.Add(Ui.Text($"  ·  {Ui.LongDate(p.InvoiceDate)}", "Lead"));
        var actions = new List<UIElement>
        {
            Ui.Button("Preview", "Btn.OutlineSecondary", "eye", () => PendingUi.Preview(Shell, p)),
            Ui.Button("Edit", "Btn.OutlinePrimary", "pencil", () => Shell.Navigate(Routes.EditPendingInvoice(Shell, p.Id))),
            Ui.Button(p.IsHeld ? "Release" : "Hold", "Btn.OutlineSecondary", p.IsHeld ? "play-circle" : "pause-circle", () => PendingUi.Hold(Shell, p)),
            Ui.Button("Cancel Invoice", "Btn.OutlineDanger", "x-lg", () => _ = PendingUi.CancelAsync(Shell, p, backToList: true)),
            Ui.Button("Approve", "Btn.Success", "check-lg", () => _ = PendingUi.ApproveAsync(Shell, p)),
        };
        // Only Approve & Send reaches Stripe; plain Approve never sends, whatever the schedule's auto-send.
        if (Store.Stripe.Enabled)
            actions.Add(Ui.Button("Approve & Send", "Btn.Success", "send", () => _ = PendingUi.ApproveAndSendAsync(Shell, p)));
        var header = (DockPanel)Ui.PageHeader("Pending Invoice", " ",
            p.IsHeld ? Ui.Badge("On Hold", "secondary", big: true) : Ui.Badge("Pending Approval", "warningdark", big: true), actions.ToArray());
        var left = (StackPanel)header.Children[1];
        left.Children.RemoveAt(1);
        left.Children.Add(lead.Margin(0, 4, 0, 0));

        // ---- what happens next
        var explain = Ui.Text(
            "This invoice is waiting for approval. It is not an invoice yet: it has no number, is in no total or report, and is not sent. " +
            "Approve creates it with the next invoice number and the date shown. Cancel drops it; the schedule will not make it again." +
            (p.IsHeld ? " It is on hold, so Approve Selected leaves it out until you release it." : ""),
            "Body", 13.6, wrap: true).WithResource(TextBlock.ForegroundProperty, "Alert.Warning.Fg");
        var note = new Border
        {
            Padding = new Thickness(14, 10, 14, 10), BorderThickness = new Thickness(1), Margin = new Thickness(0, 0, 0, 24),
            Child = explain,
        }.WithResource(Border.BackgroundProperty, "Alert.Warning.Bg").WithResource(Border.BorderBrushProperty, "Alert.Warning.Border").WithResource(Border.CornerRadiusProperty, "Radius");

        // ---- line items
        var inv = PendingUi.AsInvoice(p);
        // 2.14: every line, including a metered one at $0 (left off on approval), with its meter note.
        var shown = p.Lines.Select(l => (Line: PendingUi.Line(l), Pending: l)).ToList();
        var pairs = shown.ToDictionary(x => x.Line, x => x.Pending);
        var lineCols = new List<Column<InvoiceLine>>
        {
            new("Description", Ui.Star(), l => PendingUi.MeterNote(pairs[l]) is { } note
                ? Ui.Stack(2, InvoiceDetailPage.DescriptionCell(l), Ui.Muted(note, 12.8).Also(t => t.TextWrapping = TextWrapping.Wrap))
                : InvoiceDetailPage.DescriptionCell(l)),
            new("Qty", Ui.Auto, l => Ui.Muted(InvoiceDetailPage.QtyText(l.Quantity)), HorizontalAlignment.Center),
            new("Unit Price", Ui.Auto, l => Ui.Muted(Ui.Money(l.UnitPrice)), HorizontalAlignment.Right),
            new("Amount", Ui.Auto, l => Ui.Text(Ui.Money(l.Amount), "Body"), HorizontalAlignment.Right),
        };
        TextBlock Right(string text) => Ui.Text(text, "Body").Also(t => t.HorizontalAlignment = HorizontalAlignment.Right);
        var footer = new List<UIElement?[]>
        {
            new UIElement?[] { null, null, Right("TOTAL").Also(t => t.FontWeight = FontWeights.Bold), Right(Ui.Money(inv.Total)).Also(t => { t.FontWeight = FontWeights.Bold; t.FontSize = 20; }) },
        };
        var cards = new List<UIElement>
        {
            Ui.Card(Table.Build(lineCols, shown.Select(x => x.Line).ToList(), footer: footer, footerShaded: _ => true), "Line Items", "list-ul", bodyPadding: new Thickness(0)),
        };
        if (!string.IsNullOrEmpty(inv.Notes) || !string.IsNullOrEmpty(inv.Term1) || !string.IsNullOrEmpty(inv.Term2))
        {
            var t = new StackPanel();
            if (!string.IsNullOrEmpty(inv.Notes))
            {
                var n = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 15, Margin = new Thickness(0, 0, 0, 8) }.WithResource(TextBlock.ForegroundProperty, "Text");
                n.Inlines.Add(new System.Windows.Documents.Bold(new System.Windows.Documents.Run("Notes: ")));
                n.Inlines.Add(new System.Windows.Documents.Run(inv.Notes));
                t.Children.Add(n);
            }
            if (!string.IsNullOrEmpty(inv.Term1) || !string.IsNullOrEmpty(inv.Term2))
            {
                t.Children.Add(new Border { Style = Ui.Style("Rule"), Margin = new Thickness(0, 8, 0, 8) });
                t.Children.Add(Ui.Muted(inv.Term1, 13.6).Also(x => x.TextWrapping = TextWrapping.Wrap));
                t.Children.Add(Ui.Muted(inv.Term2, 13.6).Also(x => x.TextWrapping = TextWrapping.Wrap).Margin(0, 4, 0, 0));
            }
            cards.Add(Ui.Card(t));
        }
        // The note carries its own bottom margin; the cards below it are 24 apart, as on the invoice page.
        var mainCol = new StackPanel();
        mainCol.Children.Add(note);
        mainCol.Children.Add(Ui.Stack(24, cards.ToArray()));

        // ---- details
        var details = new Grid();
        details.ColumnDefinitions.Add(new ColumnDefinition());
        details.ColumnDefinitions.Add(new ColumnDefinition());
        void Row(string label, UIElement value)
        {
            int r = details.RowDefinitions.Count;
            details.RowDefinitions.Add(new RowDefinition());
            var l = Ui.Muted(label, 14.4).Margin(0, 0, 8, 8);
            Grid.SetRow(l, r);
            if (value is FrameworkElement fe) { fe.Margin = new Thickness(0, 0, 0, 8); fe.HorizontalAlignment = HorizontalAlignment.Left; }
            Grid.SetRow(value, r);
            Grid.SetColumn(value, 1);
            details.Children.Add(l);
            details.Children.Add(value);
        }
        Row("Invoice #", Ui.Muted("Assigned on approval", 14.4));
        Row("Date", Ui.Text(Ui.Date(p.InvoiceDate), "Body", 14.4));
        if (p.InvoiceDate != p.Date) Row("Scheduled For", Ui.Text(Ui.Date(p.Date), "Body", 14.4));
        Row("Invoice Total", Ui.Text(Ui.Money(p.Total), "Strong", 14.4));
        if (schedule is not null)
            Row("Schedule", Ui.Link(schedule.ScheduleLabel, () => Shell.Navigate(Routes.EditRecurringInvoice(Shell, schedule.Id)), bold: false)
                .Also(l => l.ToolTip = "Edit the recurring invoice this came from"));
        Row("Status", PendingUi.Status(p));

        var bill = new StackPanel();
        bill.Children.Add(Ui.Text(c.Name, "Strong", 14.4));
        if (!string.IsNullOrEmpty(c.Attn)) bill.Children.Add(Ui.Muted($"Attn: {c.Attn}", 14.4));
        if (!string.IsNullOrEmpty(c.Address)) bill.Children.Add(Ui.Text(c.Address, "Body", 14.4));
        if (!string.IsNullOrEmpty(c.City) || !string.IsNullOrEmpty(c.State))
            bill.Children.Add(Ui.Text(string.Join(", ", new[] { c.City, c.State, c.ZipCode }.Where(x => !string.IsNullOrEmpty(x))), "Body", 14.4));
        if (!string.IsNullOrEmpty(c.Email)) bill.Children.Add(Ui.Text(c.Email, "Body", 14.4));

        var side = Ui.Stack(16, Ui.Card(bill, "Bill To", "person-vcard"), Ui.Card(details, "Details", "info-circle"));

        var page = new StackPanel();
        page.Children.Add(header);
        page.Children.Add(Ui.Columns(24, (Ui.Star(2), mainCol), (Ui.Star(1), side)));
        Content = page;
    }
}

/// <summary>2.13. Edit a pending invoice before approving it: date, lines (with service dates), notes, terms.</summary>
public sealed class PendingInvoiceFormPage : AppPage
{
    private readonly long _id;
    private readonly DateBox _date;
    private readonly Field _dateField;
    private readonly TextBox _notes, _term1, _term2;
    private readonly LineBuilder _lines;
    private readonly TextBlock _summaryTotal = new() { FontSize = 24, FontWeight = FontWeights.Bold };
    private readonly string _who;

    public override string NavKey => "invoices";
    public override IReadOnlyList<Crumb> Crumbs => new[]
    {
        new Crumb("Invoices", () => Shell.Navigate(Routes.Invoices(Shell))),
        new Crumb("Pending Approval", () => Shell.Navigate(Routes.PendingInvoices(Shell))),
        new Crumb("Edit"),
    };

    public PendingInvoiceFormPage(MainWindow shell, long id) : base(shell)
    {
        _id = id;
        var p = Store.RecurringInvoices.GetPending(id);
        _who = PendingUi.Who(p);
        _date = Ui.DateBox(p.InvoiceDate);
        _dateField = Ui.Field("Invoice Date", _date, required: true).Also(f => f.Hint = $"Scheduled for {Ui.Date(p.Date)}.");
        _notes = Ui.TextArea(p.Notes ?? "", 56);
        _term1 = Ui.TextBox(p.Term1 ?? "").Also(t => t.Style = Ui.Style("Input.Small"));
        _term2 = Ui.TextBox(p.Term2 ?? "").Also(t => t.Style = Ui.Style("Input.Small"));

        var details = Ui.Columns(16, (Ui.Star(2), Ui.Field("Customer", Ui.Text(_who, "Body", 14.4).Margin(0, 6, 0, 0))), (Ui.Star(1), _dateField));

        _lines = new LineBuilder("No line items yet. Click Add Line to get started.", LineDates.Dates);
        _lines.Changed += () => _summaryTotal.Text = Ui.MoneyGrouped(_lines.Total);
        // 2.14: metered lines keep their meter and month; they can be changed here (then they stop following the meter).
        _lines.Metered = (mid, period) => (p.Lines.FirstOrDefault(l => l.MeterId == mid && l.MeterPeriod == period) is { } ml
            ? PendingUi.MeterNote(ml) ?? "Metered line" : "Metered line", false);
        _lines.SetRows(p.Lines.Select(l => new InvoiceRowInput(l.Description, InvoiceDetailPage.QtyText(l.Quantity),
            l.IsMetered ? MeterUi.PriceText(l.UnitPrice) : PyMath.JsToFixedText(l.UnitPrice, 2), l.ServiceStart, l.ServiceEnd,
            MeterId: l.MeterId, MeterPeriod: l.MeterPeriod)));
        _lines.Anchor = () => _date.Date;
        var headerTools = Ui.Row(8);
        if (QuickAdd.OfferItems(_lines, Store) is { } picker) headerTools.Children.Add(picker);
        headerTools.Children.Add(Ui.Button("Add Line", "Btn.OutlinePrimary", "plus-lg", () => _lines.AddRow("", "1", "", focus: true), small: true));

        var terms = Ui.Stack(0,
            Ui.Field("Notes", _notes),
            Ui.Columns(16, (Ui.Star(), Ui.Field("Payment Terms", _term1).Margin(0, 0, 0, 0)), (Ui.Star(), Ui.Field("Additional Terms", _term2).Margin(0, 0, 0, 0))));

        var left = Ui.Stack(24,
            Ui.Card(details, "Invoice Details"),
            Ui.Card(_lines, "Line Items", "list-ul", headerRight: headerTools, bodyPadding: new Thickness(0)),
            Ui.Card(terms));

        var summary = new StackPanel();
        var totalRow = new DockPanel { Margin = new Thickness(0, 0, 0, 16) };
        DockPanel.SetDock(_summaryTotal, Dock.Right);
        _summaryTotal.SetResourceReference(TextBlock.ForegroundProperty, "Text");
        totalRow.Children.Add(_summaryTotal);
        totalRow.Children.Add(Ui.Muted("Invoice Total", 15).Also(t => t.VerticalAlignment = VerticalAlignment.Center));
        summary.Children.Add(totalRow);
        summary.Children.Add(Ui.Muted("Saving keeps it waiting for approval. Nothing is created or sent until you approve it.", 13.6).Also(t => t.TextWrapping = TextWrapping.Wrap).Margin(0, 0, 0, 16));
        summary.Children.Add(new Border { Style = Ui.Style("Rule"), Margin = new Thickness(0, 0, 0, 16) });
        summary.Children.Add(Ui.Button("Save Changes", "Btn.Primary", "check-lg", Save).Also(b => { b.HorizontalAlignment = HorizontalAlignment.Stretch; b.Padding = new Thickness(16, 9, 16, 9); b.FontSize = 17.6; }));
        summary.Children.Add(Ui.Button("Cancel", "Btn.OutlineSecondary", null, () => Shell.Navigate(Routes.PendingInvoice(Shell, _id)))
            .Also(b => b.HorizontalAlignment = HorizontalAlignment.Stretch).Margin(0, 8, 0, 0));
        _summaryTotal.Text = Ui.MoneyGrouped(_lines.Total);

        var page = new StackPanel();
        page.Children.Add(Ui.PageHeader($"Edit Pending Invoice for {_who}"));
        page.Children.Add(Ui.Columns(24, (Ui.Star(2), left), (Ui.Star(1), Ui.Card(summary, "Summary"))));
        Content = page;
    }

    private void Save()
    {
        _dateField.Error = null;
        _date.Invalid = false;
        if (_lines.Count == 0) { Shell.ShowError("Please add at least one line item before saving."); return; }
        if (!_date.IsBlank && _date.Date is null) { _dateField.Error = "Not a valid date value."; _date.Invalid = true; return; }
        var draft = new PendingInvoiceDraft(_date.Date, _notes.Text, _term1.Text, _term2.Text, _lines.Rows.Select(InvoiceRows.ToDraft).ToList());
        Try(() => Shell.Navigate(Routes.PendingInvoice(Shell, _id), Store.RecurringInvoices.UpdatePending(_id, draft)));
    }

    protected override void ShowFieldErrors(IReadOnlyDictionary<string, string> errors)
    {
        if (errors.TryGetValue("date", out var d)) { _dateField.Error = d; _date.Invalid = true; }
    }
}
