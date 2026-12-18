using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using ProfitDjinn.App.Controls;
using ProfitDjinn.App.Infrastructure;
using ProfitDjinn.App.Shell;
using ProfitDjinn.Core.Model;
using ProfitDjinn.Core.Rules;
using ProfitDjinn.Core.Services;

namespace ProfitDjinn.App.Pages;

/// <summary>The invoice list: All / Unpaid / Paid tabs, search, totals (1.x invoices/list.html).</summary>
public sealed class InvoicesPage : AppPage
{
    private readonly InvoiceFilter _filter;
    private readonly string _search;

    public override string NavKey => "invoices";
    public override IReadOnlyList<Crumb> Crumbs => new[] { new Crumb("Invoices") };

    public InvoicesPage(MainWindow shell, InvoiceFilter filter, string search, int pageNumber = 1) : base(shell)
    {
        _filter = filter;
        _search = search;
        var invoices = Store.Invoices.List(filter, search);
        var slice = Paging.Slice(invoices, pageNumber);
        var (unpaidCount, unpaidTotal) = Store.Invoices.UnpaidSummary();

        var lead = new WrapPanel();
        lead.Children.Add(Ui.Text($"{invoices.Count:N0} invoice{(invoices.Count != 1 ? "s" : "")} shown", "Lead"));
        if (unpaidCount > 0)
        {
            lead.Children.Add(Ui.Text("  ·  ", "Lead"));
            lead.Children.Add(Ui.Text($"{unpaidCount} with balance ({Ui.Money(unpaidTotal)})", "Strong", 14).WithResource(TextBlock.ForegroundProperty, "DangerText"));
        }
        var headerActions = new List<UIElement>
        {
            Ui.Button("Recurring", "Btn.OutlineSecondary", "arrow-repeat", () => Shell.Navigate(Routes.RecurringInvoices(Shell))),
            Ui.Button("New Invoice", "Btn.Primary", "plus-lg", () => Shell.Navigate(Routes.NewInvoice(Shell))),
        };
        // 2.10: payments made online arrive when ProfitDjinn asks Stripe (also at start and every 15 minutes).
        if (Store.Stripe.Enabled)
        {
            Button sync = null!;
            sync = Ui.Button("Sync with Stripe", "Btn.OutlineSecondary", "arrow-down-up", async () =>
            {
                sync.IsEnabled = false;
                await StripeUi.SyncAsync(Shell, byUser: true, reloadPage: true, offerPush: true);
                sync.IsEnabled = true;
            });
            headerActions.Insert(0, sync);
        }
        var header = (DockPanel)Ui.PageHeader("Invoices", " ", null, headerActions.ToArray());
        // Swap the plain lead line for the one with the red "with balance" part.
        var left = (StackPanel)header.Children[1];
        left.Children.RemoveAt(1);
        left.Children.Add(lead.Margin(0, 4, 0, 0));

        // status tabs (Bootstrap btn-group) + search
        // Same 8px gap as the search row and the header buttons (the outline buttons touched).
        var tabs = Ui.Row(8);
        tabs.Children.Add(Tab("All", null, "Btn.OutlineSecondary", InvoiceFilter.All, null));
        tabs.Children.Add(Tab("Unpaid / Partial", "exclamation-circle", "Btn.OutlineWarning", InvoiceFilter.Unpaid,
            unpaidCount > 0 ? Ui.Badge(unpaidCount.ToString(), "warningdark").Margin(6, 0, 0, 0) : null));
        tabs.Children.Add(Tab("Paid", "check-circle", "Btn.OutlineSuccess", InvoiceFilter.Paid, null));

        var box = Ui.TextBox(search, "Search invoice # or customer…", 260).Also(t => { t.Style = Ui.Style("Input.Small"); Input.SetPrefixGlyph(t, "search"); });
        box.KeyDown += (_, e) => { if (e.Key == Key.Enter) Run(_filter, box.Text); };
        var searchRow = Ui.Row(8, box);
        if (search.Length > 0) searchRow.Children.Add(Ui.Button(null, "Btn.OutlineSecondary", "x-lg", () => Run(_filter, ""), small: true).Margin(-8, 0, 0, 0));
        searchRow.Children.Add(Ui.Button("Search", "Btn.Secondary", null, () => Run(_filter, box.Text), small: true));
        var bar = Ui.Row(16, tabs, searchRow);

        var page = new StackPanel();
        page.Children.Add(header);
        if (PendingCard() is { } pending) page.Children.Add(pending.Margin(0, 0, 0, 24));
        var upcoming = UpcomingCard();
        if (upcoming is not null) page.Children.Add(upcoming.Margin(0, 0, 0, 24));
        page.Children.Add(Ui.Card(bar, bodyPadding: new Thickness(16)).Margin(0, 0, 0, 24));

        var columns = new List<Column<Invoice>>
        {
            new("Invoice #", Ui.Auto, i => Ui.Link(i.InvoiceNumber, () => Shell.Navigate(Routes.Invoice(Shell, i.Id)), mono: true)),
            new("Customer", Ui.Star(), i => Ui.Link(i.Customer?.Name ?? "", () => Shell.Navigate(Routes.Customer(Shell, i.CustomerId)), bold: false)),
            new("Date", Ui.Auto, i => Ui.Muted(Ui.Date(i.Date), 13.6)),
            new("Amount", Ui.Auto, i => Ui.Text(Ui.Money(i.Total), "Money"), HorizontalAlignment.Right),
            new("Balance", Ui.Auto, i => i.BalanceDue > 0
                ? Ui.Text(Ui.Money(i.BalanceDue), "Strong").WithResource(TextBlock.ForegroundProperty, "DangerText")
                : Ui.Muted("—"), HorizontalAlignment.Right),
            new("Status", Ui.Auto, i => Ui.Badge(i.StatusLabel, DashboardPage.InvoiceBadge(i)), HorizontalAlignment.Center),
            new("", Ui.Auto, i =>
            {
                var actions = Ui.Row(4,
                    Ui.IconButton("eye", "Btn.OutlineSecondary", "View", () => Shell.Navigate(Routes.Invoice(Shell, i.Id))),
                    Ui.IconButton("pencil", "Btn.OutlinePrimary", "Edit", () => Shell.Navigate(Routes.EditInvoice(Shell, i.Id))));
                if (i.BalanceDue > 0) actions.Children.Add(Ui.IconButton("cash-coin", "Btn.OutlineSuccess", "Record Payment", () => PaymentDialog.Open(Shell, i)).Margin(4, 0, 0, 0));
                return actions;
            }, HorizontalAlignment.Right),
        };

        FrameworkElement body;
        if (invoices.Count == 0)
            body = Ui.Stack(0, Table.Build(columns, Array.Empty<Invoice>()), Ui.Empty("receipt", "No invoices found.", "Create one now.", () => Shell.Navigate(Routes.NewInvoice(Shell))));
        else
        {
            // The totals cover every invoice the filter matches, not just this page.
            double balance = PyMath.Sum(invoices, i => i.BalanceDue);
            var footer = new List<UIElement?[]>
            {
                new UIElement?[]
                {
                    Ui.Bold(slice.PageCount > 1 ? $"Total, all {invoices.Count:N0}" : "Total shown"), null, null,
                    Ui.Text(Ui.Money(PyMath.Sum(invoices, i => i.Total)), "Money").Also(t => t.FontWeight = FontWeights.Bold),
                    balance > 0 ? Ui.Text("-" + Ui.Money(balance), "Money").Also(t => t.FontWeight = FontWeights.Bold).WithResource(TextBlock.ForegroundProperty, "DangerText") : null,
                    null, null,
                },
            };
            body = Table.Build(columns, slice.Items, footer: footer);
            if (Pager.Build(slice, "invoices", p => Shell.Navigate(Routes.Invoices(Shell, _filter, _search, p))) is { } pager)
                body = Ui.Stack(0, body, pager);
        }
        // With an Upcoming section above it, this one gets a title so the two read as sections.
        page.Children.Add(upcoming is null
            ? Ui.Card(body, bodyPadding: new Thickness(0))
            : Ui.Card(body, "All Invoices", "receipt", bodyPadding: new Thickness(0)));
        Content = page;
    }

    /// <summary>
    /// 2.4. The next invoice of every active recurring invoice, soonest first. Shown only once a
    /// recurring invoice exists, so someone who never uses them sees the page as before.
    /// </summary>
    private FrameworkElement? UpcomingCard()
    {
        if (Store.RecurringInvoices.List().Count == 0) return null;
        var upcoming = Store.RecurringInvoices.Upcoming();
        var today = DateOnly.FromDateTime(DateTime.Today);
        var columns = new List<Column<UpcomingInvoice>>
        {
            new("Date", Ui.Auto, u =>
            {
                int days = u.Date.DayNumber - today.DayNumber;
                return Ui.Stack(0, Ui.Text(Ui.Date(u.Date), "Body", 14.4),
                    Ui.Muted(days <= 0 ? "Due today" : days == 1 ? "Tomorrow" : $"In {days} days", 12.8));
            }),
            new("Customer", Ui.Star(), u => Ui.Link(u.Schedule.Customer?.Name ?? "", () => Shell.Navigate(Routes.Customer(Shell, u.Schedule.CustomerId)), bold: false)),
            new("Invoice", Ui.Star(1.3), u => Ui.Text(u.Schedule.Lines.FirstOrDefault() is { } l ? PeriodText.Fill(l.Description, u.Date) : "", "Body", 14.4)
                .Also(t => t.TextTrimming = TextTrimming.CharacterEllipsis)),
            new("Repeats", Ui.Auto, u => Ui.Muted(u.Schedule.ScheduleLabel, 13.6)),
            new("Amount", Ui.Auto, u => Ui.Text(Ui.Money(u.Total), "Money"), HorizontalAlignment.Right),
            new("", Ui.Auto, u => Ui.Row(4,
                Ui.IconButton("eye", "Btn.OutlineSecondary", "View", () => Shell.Navigate(Routes.Upcoming(Shell, u.Schedule.Id, u.Date))),
                u.Schedule.RequireApproval
                    ? Ui.IconButton("hourglass-split", "Btn.OutlineSuccess", "Create for review", () => CreateForReview(u))
                    : Ui.IconButton("send", "Btn.OutlineSuccess", "Issue now", () => IssueNow(u)),
                Ui.IconButton("skip-forward", "Btn.OutlineWarning", "Skip this one", () => Skip(u))), HorizontalAlignment.Right),
        };
        FrameworkElement body = upcoming.Count == 0
            ? Ui.Stack(0, Table.Build(columns, Array.Empty<UpcomingInvoice>()),
                Ui.Empty("calendar-event", "Nothing upcoming: every recurring invoice is paused or has ended.", "Manage recurring invoices.", () => Shell.Navigate(Routes.RecurringInvoices(Shell))))
            : Table.Build(columns, upcoming, onRowClick: u => Shell.Navigate(Routes.Upcoming(Shell, u.Schedule.Id, u.Date)));
        return Ui.Card(body, "Upcoming", "calendar-event", "Info", headerRight: Ui.Badge(upcoming.Count.ToString(), "info"), bodyPadding: new Thickness(0));
    }

    /// <summary>
    /// 2.13. Recurring invoices waiting for approval: the first five, and a button to the full list.
    /// Shown only while one is waiting.
    /// </summary>
    private FrameworkElement? PendingCard()
    {
        var pending = Store.RecurringInvoices.ListPending();
        if (pending.Count == 0) return null;
        var columns = new List<Column<PendingInvoice>>
        {
            new("Date", Ui.Auto, p => Ui.Text(Ui.Date(p.InvoiceDate), "Body", 14.4)),
            new("Customer", Ui.Star(), p => Ui.Link(PendingUi.Who(p), () => Shell.Navigate(Routes.Customer(Shell, p.CustomerId)), bold: false)),
            new("Invoice", Ui.Star(1.3), p => Ui.Text(p.Lines.FirstOrDefault()?.Description ?? "", "Body", 14.4)
                .Also(t => t.TextTrimming = TextTrimming.CharacterEllipsis)),
            new("Amount", Ui.Auto, p => Ui.Text(Ui.Money(p.Total), "Money"), HorizontalAlignment.Right),
            new("Status", Ui.Auto, PendingUi.Status, HorizontalAlignment.Center),
            new("", Ui.Auto, p => PendingInvoicesPage.Actions(Shell, p), HorizontalAlignment.Right),
        };
        FrameworkElement body = Table.Build(columns, pending.Take(5), onRowClick: p => Shell.Navigate(Routes.PendingInvoice(Shell, p.Id)));
        var right = Ui.Row(8, Ui.Badge(pending.Count.ToString(System.Globalization.CultureInfo.InvariantCulture), "warningdark"),
            Ui.Button(pending.Count > 5 ? $"Review All {pending.Count}" : "Review All", "Btn.OutlineSecondary", "list-check", () => Shell.Navigate(Routes.PendingInvoices(Shell)), small: true));
        return Ui.Card(body, "Pending Approval", "hourglass-split", "Warning", headerRight: right, bodyPadding: new Thickness(0));
    }

    private async void CreateForReview(UpcomingInvoice u)
    {
        if (!await Shell.Confirm($"Create the {Ui.Date(u.Date)} invoice for {u.Schedule.Customer?.Name} for review now? It goes to Pending Approval, keeps its date, and the schedule moves on. Nothing is created as an invoice until you approve it.",
                "Create for Review", title: "Create this invoice for review?"))
            return;
        Try(() =>
        {
            var made = Store.RecurringInvoices.CreateForReview(u.Schedule.Id, u.Date);
            Shell.Navigate(Routes.PendingInvoice(Shell, made.PendingId), Notice.Success($"The {Ui.Date(made.Date)} invoice for {made.CustomerName} is waiting for approval."));
        });
    }

    private async void IssueNow(UpcomingInvoice u)
    {
        if (!await Shell.Confirm($"Issue the {Ui.Date(u.Date)} invoice for {u.Schedule.Customer?.Name} now? It is created today with the next invoice number, keeps its date, and the schedule moves on.",
                "Issue Invoice", title: "Issue this invoice now?"))
            return;
        Try(() =>
        {
            var issued = Store.RecurringInvoices.Issue(u.Schedule.Id, u.Date);
            Shell.Navigate(Routes.Invoice(Shell, issued.InvoiceId), Notice.Success($"Invoice {issued.InvoiceNumber} created from the recurring invoice, dated {Ui.Date(issued.Date)}."));
        });
    }

    private async void Skip(UpcomingInvoice u)
    {
        if (!await Shell.Confirm($"Skip the {Ui.Date(u.Date)} invoice for {u.Schedule.Customer?.Name}? It will not be created.", "Skip It", title: "Skip this invoice?")) return;
        Try(() => Shell.Reload(Store.RecurringInvoices.Skip(u.Schedule.Id, u.Date)));
    }

    private Button Tab(string text, string? glyph, string style, InvoiceFilter filter, UIElement? badge)
    {
        var content = Ui.Row(0, Ui.Text(text, "Body", 12.8).Also(t => t.SetBinding(TextBlock.ForegroundProperty, new System.Windows.Data.Binding("Foreground") { RelativeSource = new System.Windows.Data.RelativeSource(System.Windows.Data.RelativeSourceMode.FindAncestor, typeof(Button), 1) })));
        if (badge is not null) content.Children.Add(badge);
        var b = new Button { Content = content, Style = Ui.Style(style) };
        Btn.SetSmall(b, true);
        if (glyph is not null) Btn.SetIcon(b, glyph);
        if (filter == _filter)
        {
            // Bootstrap .active: the outline button shown filled.
            b.SetResourceReference(Button.BackgroundProperty, style switch
            {
                "Btn.OutlineWarning" => "Warning",
                "Btn.OutlineSuccess" => "Success",
                _ => "Secondary",
            });
            b.Foreground = style == "Btn.OutlineWarning" ? System.Windows.Media.Brushes.Black : System.Windows.Media.Brushes.White;
        }
        b.Click += (_, _) => Run(filter, _search);
        return b;
    }

    private void Run(InvoiceFilter filter, string search) => Shell.Navigate(Routes.Invoices(Shell, filter, search.Trim()));
}
