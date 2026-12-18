using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using ProfitDjinn.App.Infrastructure;
using ProfitDjinn.App.Shell;
using ProfitDjinn.Core;
using ProfitDjinn.Core.Model;
using ProfitDjinn.Core.Rules;
using ProfitDjinn.Core.Services;
using ProfitDjinn.Core.StripePay;

namespace ProfitDjinn.App.Pages;

/// <summary>
/// 2.10. The Stripe pieces shared by several screens: choosing which Stripe customer a customer
/// is (never a silent create), sending an invoice, and the cards on the invoice and customer
/// pages. Every Stripe call runs off the UI thread; a refusal is shown as a red notice.
/// </summary>
public static class StripeUi
{
    /// <summary>Runs a Stripe call in the background. Null (and the error shown) when it was refused.</summary>
    public static async Task<T?> Run<T>(MainWindow shell, Func<T> work) where T : class
    {
        try
        {
            return await Task.Run(work);
        }
        catch (UserFacingException ex)
        {
            shell.ShowError(ex.Message);
            return null;
        }
    }

    public static string StrengthKind(MatchStrength s) => s switch
    {
        MatchStrength.Strong => "success",
        MatchStrength.Likely => "warning",
        _ => "secondary",
    };

    public static string StrengthText(MatchStrength s) => s switch
    {
        MatchStrength.Strong => "Strong match",
        MatchStrength.Likely => "Likely match",
        _ => "Possible",
    };

    /// <summary>The Stripe Dashboard page for a customer (test-mode pages live under /test).</summary>
    public static string DashboardUrl(string stripeCustomerId, bool live) => StripeUrls.Customer(stripeCustomerId, live);

    /// <summary>2.15 (review round 2, request 6): the invoice's own page in the Stripe Dashboard.</summary>
    private static Button OpenInStripe(MainWindow shell, StripeInvoiceLink link) =>
        Named(Ui.Button("Open in Stripe", "Btn.OutlineSecondary", "box-arrow-up-right", () => shell.OpenLink(StripeUrls.Invoice(link.StripeId, link.Data.Livemode)), small: true),
            "Open in Stripe", "Open this invoice in your Stripe Dashboard.");

    /// <summary>2.15: the hosted payment page, as the customer sees it.</summary>
    private static Button OpenInvoice(MainWindow shell, string url) =>
        Named(Ui.Button("Open Invoice", "Btn.OutlineSecondary", "box-arrow-up-right", () => shell.OpenLink(url), small: true),
            "Open Invoice", "Open the payment page your customer sees.");

    // ------------------------------------------------------------------ choosing the Stripe customer

    /// <summary>
    /// Shows the customer's details beside the Stripe customers that may be the same person,
    /// and links the one the user picks, or creates a new one (asking again when a likely match
    /// exists). Returns true once the customer is linked.
    /// </summary>
    public static async Task<bool> ChooseCustomerAsync(MainWindow shell, long customerId)
    {
        var done = await ChooseCustomerNoticeAsync(shell, customerId);
        if (done is null) return false;
        shell.ShowNotice(done);
        return true;
    }

    /// <summary>As <see cref="ChooseCustomerAsync"/>, but returns the notice instead of showing it, so a
    /// caller that reloads the page can pass it on (a reload clears the notices shown).</summary>
    public static async Task<Notice?> ChooseCustomerNoticeAsync(MainWindow shell, long customerId, IReadOnlyList<MatchCandidate>? found = null)
    {
        var store = shell.Store;
        var customer = store.Customers.Get(customerId);
        var candidates = found ?? await Run(shell, () => store.Stripe.Candidates(customerId, refresh: true));
        if (candidates is null) return null;

        string? chosen = null;   // a Stripe customer id, or "" for create new
        var list = new StackPanel();
        foreach (var m in candidates)
        {
            var s = m.Customer;
            string details = string.Join("  ·  ", new[] { s.Email, s.Phone, s.Id, $"since {s.Created:MMM yyyy}" }.Where(x => x.Length > 0));
            var body = Ui.Stack(2,
                Ui.Row(8, Ui.Text(s.Name.Length > 0 ? s.Name : "(no name)", "Strong", 14.4), Ui.Badge(StrengthText(m.Strength), StrengthKind(m.Strength))),
                Ui.Muted(details, 12.8).Also(t => t.TextWrapping = TextWrapping.Wrap),
                Ui.Muted(string.Join(", ", m.Reasons), 12.8).Also(t => t.TextWrapping = TextWrapping.Wrap));
            if (m.LinkedToLocalId is { } other)
                body.Children.Add(Ui.Text($"Already linked to {store.Customers.Get(other).Name}", "Muted", 12.8).WithResource(TextBlock.ForegroundProperty, "DangerText"));
            var radio = new RadioButton { GroupName = "stripe-customer", Content = body, Margin = new Thickness(0, 0, 0, 12), IsEnabled = m.LinkedToLocalId is null };
            System.Windows.Automation.AutomationProperties.SetName(radio, $"Use Stripe customer {s.Name} {s.Email}".Trim());
            radio.Checked += (_, _) => chosen = s.Id;
            list.Children.Add(radio);
        }
        var create = new RadioButton
        {
            GroupName = "stripe-customer",
            Content = Ui.Stack(2, Ui.Text("Create a new Stripe customer", "Strong", 14.4),
                Ui.Muted("From the details on the left. Choose this only if none of the above is this customer.", 12.8).Also(t => t.TextWrapping = TextWrapping.Wrap)),
        };
        System.Windows.Automation.AutomationProperties.SetName(create, "Create a new Stripe customer");
        create.Checked += (_, _) => chosen = "";
        list.Children.Add(create);
        // Preselect only a strong, available match; anything weaker the user picks themselves.
        if (candidates.FirstOrDefault() is { Strength: MatchStrength.Strong, LinkedToLocalId: null })
            ((RadioButton)list.Children[0]).IsChecked = true;

        string ours = string.Join("\n", new[] { customer.Email, customer.Phone, customer.Address,
            string.Join(", ", new[] { customer.City, customer.State, customer.ZipCode }.Where(x => !string.IsNullOrEmpty(x))) }
            .Where(x => !string.IsNullOrEmpty(x)));
        var left = Ui.Stack(6,
            Ui.Text("IN PROFITDJINN", "TableHeaderText", 12),
            Ui.Text(customer.Name, "Strong", 15),
            Ui.Muted(ours.Length > 0 ? ours : "No email, phone or address.", 13.6).Also(t => t.TextWrapping = TextWrapping.Wrap));
        var right = Ui.Stack(6,
            Ui.Text(candidates.Count > 0 ? "IN STRIPE: MAY BE THE SAME" : "IN STRIPE: NOTHING SIMILAR FOUND", "TableHeaderText", 12),
            new ScrollViewer { Content = list, MaxHeight = 360, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        var body2 = Ui.Stack(12,
            Ui.Muted("Pick the Stripe customer who should receive this customer's invoices. Linking changes nothing in Stripe except a ProfitDjinn label on the customer.", 13.6)
                .Also(t => t.TextWrapping = TextWrapping.Wrap),
            Ui.Columns(24, (Ui.Star(2), left), (Ui.Star(3), right)));

        TextBlock? error = null;
        bool ok = await shell.OpenDialog("Link to Stripe Customer", "link-45deg", body2, "Use Selected", () =>
        {
            if (chosen is not null) return true;
            if (error is null)
            {
                error = Ui.Text("Choose a Stripe customer, or Create a new Stripe customer.", "Body", 13.6).WithResource(TextBlock.ForegroundProperty, "DangerText");
                body2.Children.Add(error);
            }
            return false;
        }, primaryGlyph: "link-45deg", maxWidth: 820);
        if (!ok || chosen is null) return null;

        Notice? done;
        if (chosen.Length == 0)
        {
            var close = candidates.FirstOrDefault(c => c.Strength >= MatchStrength.Likely);
            bool despite = false;
            if (close is not null)
            {
                string who = close.Customer.Email.Length > 0 ? $"{close.Customer.Name} ({close.Customer.Email})" : close.Customer.Name;
                if (!await shell.Confirm($"Stripe already has {who}, which looks like the same customer ({string.Join(", ", close.Reasons).ToLowerInvariant()}). Create a separate new Stripe customer anyway?",
                        "Create New Anyway", danger: true, title: "Possible duplicate")) return null;
                despite = true;
            }
            done = await Run(shell, () => store.Stripe.CreateCustomer(customerId, despite));
        }
        else
        {
            string id = chosen;
            done = await Run(shell, () => store.Stripe.LinkCustomer(customerId, id));
        }
        return done;
    }

    /// <summary>
    /// 2.12, New Customer's "Add Customer to Stripe": runs once the customer is saved. With no
    /// similar Stripe customer it creates one; with a likely or strong match it opens the Link
    /// dialog instead (never a silent duplicate). A Stripe problem leaves the customer saved and
    /// says how to link them later.
    /// </summary>
    public static async Task AddNewCustomerAsync(MainWindow shell, long customerId)
    {
        var store = shell.Store;
        string name = store.Customers.Get(customerId).Name;
        string later = $"{name} is saved in ProfitDjinn but not in Stripe. Use Link to Stripe Customer on their page to add them.";
        Notice? done;
        try
        {
            var candidates = await Task.Run(() => store.Stripe.Candidates(customerId, refresh: true));
            done = candidates.Any(c => c.Strength >= MatchStrength.Likely)
                ? await ChooseCustomerNoticeAsync(shell, customerId, candidates)
                : await Task.Run(() => store.Stripe.CreateCustomer(customerId, despiteSimilar: false));
        }
        catch (UserFacingException ex)
        {
            shell.ShowNotice(Notice.Warning($"{later} Stripe: {ex.Message}"));
            return;
        }
        if (done is null)
        {
            shell.ShowNotice(Notice.Info(later));
            return;
        }
        // Show the linked card, but only if their page is still the one open (a reload rebuilds
        // the page, which would throw away a half-typed form anywhere else).
        if (shell.CurrentPage is CustomerDetailPage p && p.CustomerId == customerId) shell.Reload(done);
        else shell.ShowNotice(done);
    }

    // ------------------------------------------------------------------ sending

    /// <summary>2.15 (review round 2, request 4): what a send button does.</summary>
    public enum SendMode
    {
        /// <summary>"Create in Stripe": created and payable by link, not emailed, to check in the Dashboard first.</summary>
        Create,
        /// <summary>"Create &amp; Send with Stripe" (and Send Again): created and emailed.</summary>
        CreateAndSend,
        /// <summary>"Send with Stripe" on an invoice created earlier and not emailed yet.</summary>
        SendCreated,
    }

    /// <summary>Links the customer first if needed, shows exactly who Stripe will bill, then creates and/or sends.</summary>
    public static async Task SendAsync(MainWindow shell, long invoiceId, SendMode mode = SendMode.CreateAndSend)
    {
        var store = shell.Store;
        var inv = store.Invoices.Get(invoiceId);
        if (store.Stripe.LinkedCustomer(inv.CustomerId) is null && !await ChooseCustomerAsync(shell, inv.CustomerId)) return;
        var link = store.Stripe.LinkedCustomer(inv.CustomerId);
        if (link is null) return;

        string to = link.Data.Email.Length > 0
            ? mode == SendMode.Create
                ? $"It is not emailed. Check it with Open in Stripe, then use Send with Stripe here to email it to {link.Data.Email}. It can be paid by its link from now on."
                : $"Stripe will email the invoice and a payment link to {link.Data.Email}."
            : "Stripe has no email for this customer, and it needs one for a pay-online invoice. If you have added it in your Stripe Dashboard since linking, this reads it from there; otherwise add it there first.";
        string? only = StripeMethods.Describe(StripeMethods.For(store.PaymentTypes.InvoiceMethod(invoiceId)));
        string question = mode switch
        {
            SendMode.Create => $"Create invoice {inv.InvoiceNumber} in Stripe for {Ui.Money(inv.BalanceDue)}?",
            SendMode.SendCreated => $"Email invoice {inv.InvoiceNumber} ({store.Stripe.InvoiceLink(invoiceId)?.Data.Number}) to the customer with Stripe?",
            _ => $"Send invoice {inv.InvoiceNumber} with Stripe for {Ui.Money(inv.BalanceDue)}?",
        };
        var body = Ui.Stack(10,
            Ui.Text(question, "Body", 15, wrap: true),
            Ui.Card(Ui.Stack(2,
                Ui.Text("BILLING IN STRIPE", "TableHeaderText", 12),
                Ui.Text(link.Data.Name.Length > 0 ? link.Data.Name : "(no name)", "Strong", 14.4),
                Ui.Muted(string.Join("  ·  ", new[] { link.Data.Email, link.StripeId }.Where(x => x.Length > 0)), 12.8))),
            Ui.Muted(to, 13.6).Also(t => t.TextWrapping = TextWrapping.Wrap));
        if (only is not null && mode != SendMode.SendCreated)
            body.Children.Add(Ui.Muted($"Payment method: {store.PaymentTypes.Label(store.PaymentTypes.InvoiceMethod(invoiceId))}, so Stripe's payment page offers {(only == "ACH only" ? "bank (ACH) payment only" : "card payment only")}.", 13.6)
                .Also(t => t.TextWrapping = TextWrapping.Wrap));
        body.Children.Add(Ui.Muted(mode == SendMode.SendCreated
                ? "If you already sent it from the Stripe Dashboard, cancel: sending here emails the customer again."
                : "If you change its lines afterwards, Sync with Stripe on the invoice replaces the Stripe copy with the new version. Payments made online come in with Sync with Stripe.", 13.6)
            .Also(t => t.TextWrapping = TextWrapping.Wrap));
        var (title, button, glyph) = mode switch
        {
            SendMode.Create => ("Create in Stripe", "Create", "cloud-upload"),
            SendMode.SendCreated => ("Send with Stripe", "Send", "send"),
            _ => ("Create & Send with Stripe", "Create & Send", "send"),
        };
        if (!await shell.OpenDialog(title, glyph, body, button, () => true, primaryGlyph: glyph, maxWidth: 520)) return;

        var notice = await Run(shell, () => mode == SendMode.SendCreated
            ? store.Stripe.SendCreatedInvoice(invoiceId)
            : store.Stripe.SendInvoice(invoiceId, email: mode != SendMode.Create));
        if (notice is not null) shell.Reload(notice);
    }

    public static async Task VoidAsync(MainWindow shell, long invoiceId)
    {
        var inv = shell.Store.Invoices.Get(invoiceId);
        if (!await shell.Confirm($"Void invoice {inv.InvoiceNumber} in Stripe? The customer will no longer be able to pay it online. Nothing changes in ProfitDjinn, and you can send it again afterwards.",
                "Void in Stripe", danger: true, title: "Void in Stripe")) return;
        var notice = await Run(shell, () => shell.Store.Stripe.VoidInvoice(invoiceId));
        if (notice is not null) shell.Reload(notice);
    }

    // ------------------------------------------------------------------ sync

    /// <summary>Runs a sync in the background and shows what it did. Quiet when nothing happened, unless asked.</summary>
    /// <summary>The last problem a background sync showed, so an offline laptop is told once, not every 15 minutes.</summary>
    private static string? _lastBackgroundProblem;

    /// <summary>
    /// Syncs with Stripe. <paramref name="byUser"/>: a button was pressed, so say "up to date" and
    /// show every problem; otherwise (start-up, the 15-minute timer) stay quiet unless money came in,
    /// and show the same problem only once. <paramref name="reloadPage"/> rebuilds the current page
    /// to show new payments: only the Invoices list asks for it, because a background reload would
    /// throw away whatever is being typed on a form.
    /// </summary>
    /// <param name="offerPush">2.12: invoices changed here are offered for sending again (after a
    /// confirm). Only the Sync with Stripe buttons on Invoices, an invoice and a customer do this.</param>
    public static async Task SyncAsync(MainWindow shell, bool byUser, bool reloadPage = false, bool offerPush = false)
    {
        if (!shell.Store.Stripe.Enabled) return;
        StripeSyncResult result;
        try
        {
            result = await Task.Run(() => shell.Store.Stripe.Sync());
        }
        catch (UserFacingException ex)
        {
            if (byUser) shell.ShowError(ex.Message);
            else if (ex.Message != _lastBackgroundProblem) shell.ShowNotice(Notice.Warning("Stripe sync: " + ex.Message));
            _lastBackgroundProblem = ex.Message;
            return;
        }
        if (result.WasBusy)
        {
            if (byUser) shell.ShowNotice(result.Summary()!);
            return;
        }
        var notice = result.Summary();
        // 2.12: an invoice edited in the Stripe Dashboard and copied here is news too, like money in.
        bool moneyIn = result.Payments.Count > 0 || result.FeesRecorded > 0 || result.MarkedPaidInStripe > 0 || result.Revised.Count > 0;
        if (!byUser && !moneyIn)
        {
            // Only problems are left to say; repeat them only when they change.
            if (notice is not null && notice.Message != _lastBackgroundProblem) shell.ShowNotice(notice);
            _lastBackgroundProblem = notice?.Message;
            return;
        }
        _lastBackgroundProblem = null;
        if (offerPush && await OfferPushAsync(shell, result) is { } pushed)
        {
            notice = Combine(result with { ChangedHere = Array.Empty<ChangedInvoice>() }, pushed);
            if (reloadPage) shell.Reload(notice); else shell.ShowNotice(notice);
            return;
        }
        if (notice is null)
        {
            shell.ShowNotice(Notice.Info("Stripe is up to date: no new payments or changes."));
            return;
        }
        if (moneyIn && reloadPage) shell.Reload(notice);
        else shell.ShowNotice(notice);
    }

    /// <summary>
    /// 2.12. After a sync started by a button: invoices changed here since they were sent are named,
    /// with what Stripe asks and what they are now, and sent again only if the user agrees. Null when
    /// there were none or the user said no.
    /// </summary>
    private static async Task<Notice?> OfferPushAsync(MainWindow shell, StripeSyncResult result)
    {
        if (result.ChangedHere.Count == 0) return null;
        string which = string.Join("\n", result.ChangedHere.Select(c => $"  {c.Number}: Stripe asks {Ui.Money(c.StripeAmount)}, now {Ui.Money(c.Due)}"));
        string these = result.ChangedHere.Count == 1 ? "This invoice was" : "These invoices were";
        // 2.15: a copy created but never emailed is replaced without emailing.
        bool anyEmailed = result.ChangedHere.Any(c => c.Emailed);
        string verb = anyEmailed ? "Send" : "Create Again";
        if (!await shell.Confirm(
                (anyEmailed
                    ? "Voids the Stripe invoice and sends a new one; Stripe emails the customer a new link." + (result.ChangedHere.Any(c => !c.Emailed) ? " (One never emailed is created again without emailing.)" : "")
                    : "Voids the Stripe invoice and creates a new one, still not emailed.")
                + $"\n\n{these} changed here after going to Stripe:\n{which}",
                result.ChangedHere.Count == 1 ? $"Void and {verb}" : $"Void and {verb} {result.ChangedHere.Count}", title: "Update in Stripe")) return null;
        var said = new List<Notice>();
        foreach (var c in result.ChangedHere)
        {
            try { said.Add(await Task.Run(() => shell.Store.Stripe.PushChanges(c.Id))); }
            catch (UserFacingException ex) { said.Add(Notice.Warning($"Invoice {c.Number}: {ex.Message}")); }
        }
        return new Notice(string.Join(" ", said.Select(n => n.Message)),
            said.Any(n => n.Kind == NoticeKind.Warning) ? NoticeKind.Warning : NoticeKind.Success);
    }

    /// <summary>The sync's own summary followed by what sending again did.</summary>
    private static Notice Combine(StripeSyncResult result, Notice pushed)
    {
        if (result.Summary() is not { } first) return pushed;
        var kind = first.Kind == NoticeKind.Warning || pushed.Kind == NoticeKind.Warning ? NoticeKind.Warning : NoticeKind.Success;
        return new Notice(first.Message + " " + pushed.Message, kind);
    }

    /// <summary>After a recurring run: sends the new invoices of schedules set to send with Stripe.</summary>
    public static async Task SendIssuedAsync(MainWindow shell, IReadOnlyList<IssuedInvoice> issued)
    {
        if (issued.Count == 0 || !shell.Store.Stripe.Enabled) return;
        var notice = await Run(shell, () => shell.Store.Stripe.SendIssued(issued) ?? Notice.Info(""));
        if (notice is { Message.Length: > 0 }) shell.ShowNotice(notice);
    }

    // ------------------------------------------------------------------ cards

    /// <summary>The invoice page's Online Payment card. Null while Stripe is off.</summary>
    public static FrameworkElement? InvoiceCard(MainWindow shell, Invoice inv)
    {
        var store = shell.Store;
        if (!store.Stripe.Enabled) return null;
        var link = store.Stripe.InvoiceLink(inv.Id);
        var body = new StackPanel();
        object? badge = null;
        bool canSend = !inv.Paid && inv.BalanceDue >= 0.50;

        if (link is { IsOpen: true, Data.ChangedHere: true })
        {
            // 2.12: changed here after sending. The old link is not offered: it asks for the old amount.
            badge = Ui.Badge("Changed here", "warning");
            body.Children.Add(Ui.Muted($"Changed here, Stripe has the old lines: Stripe invoice {link.Data.Number ?? link.StripeId} asks for {Ui.Money(link.Data.AmountCents / 100.0)}, this invoice now {Ui.Money(inv.BalanceDue)}.", 13.6)
                .Also(t => t.TextWrapping = TextWrapping.Wrap));
            body.Children.Add(Ui.Muted("Sync sends this version: the Stripe copy is voided and a new one sent, and Stripe emails the customer a new link.", 13.6)
                .Also(t => t.TextWrapping = TextWrapping.Wrap).Margin(0, 8, 0, 10));
            body.Children.Add(ButtonRow(new[]
            {
                OpenInStripe(shell, link),
                Named(Ui.Button("Sync", "Btn.OutlinePrimary", "arrow-repeat", () => _ = SyncInvoiceAsync(shell, inv.Id), small: true), "Sync with Stripe",
                    "Read this invoice's payments from Stripe, then offer to send this version."),
                Named(Ui.Button("Void", "Btn.OutlineDanger", "x-octagon", () => _ = VoidAsync(shell, inv.Id), small: true), "Void in Stripe",
                    "Void the Stripe copy so the customer can no longer pay it online."),
            }));
        }
        else if (link is { IsOpen: true })
        {
            // 2.15: created in Stripe and not emailed yet ("Create in Stripe"), or sent.
            bool created = !link.Data.Emailed;
            string only = StripeMethods.Describe(link.Data.MethodTypes) is { } d ? $" {d}." : "";
            badge = created ? Ui.Badge("Created in Stripe", "secondary") : Ui.Badge("Waiting in Stripe", "info");
            body.Children.Add(Ui.Muted($"Stripe invoice {link.Data.Number ?? link.StripeId} for {Ui.Money(link.Data.AmountCents / 100.0)}" +
                (created ? ", not sent to the customer yet." : ", emailed by Stripe.") + only, 13.6).Also(t => t.TextWrapping = TextWrapping.Wrap));
            var buttons = new List<Button>();
            if (created)
                buttons.Add(Named(Ui.Button("Send", "Btn.Primary", "send", () => _ = SendAsync(shell, inv.Id, SendMode.SendCreated), small: true), "Send with Stripe",
                    "Have Stripe email this invoice and its payment link to the customer."));
            if (link.Data.Url is { } url)
            {
                body.Children.Add(Ui.Text(url, "Body", 12).Also(t => { t.TextTrimming = TextTrimming.CharacterEllipsis; t.ToolTip = url; t.SetResourceReference(TextBlock.FontFamilyProperty, "MonoFont"); }).Margin(0, 8, 0, 8));
                buttons.Add(OpenInStripe(shell, link));
                buttons.Add(OpenInvoice(shell, url));
                buttons.Add(Named(Ui.Button("Copy", "Btn.OutlinePrimary", "clipboard", () => { Clipboard.SetText(url); shell.ShowNotice(Notice.Info("Payment link copied.")); }, small: true), "Copy Link",
                    "Copy the payment link to paste into an email or text."));
            }
            // 2.12 (review request 7): one row. The card is too narrow for the long labels, so the
            // short ones show and the full name is the tooltip and accessible name.
            buttons.Add(Named(Ui.Button("Sync", "Btn.OutlineSecondary", "arrow-repeat", () => _ = SyncInvoiceAsync(shell, inv.Id), small: true), "Sync with Stripe",
                "Read this invoice's payments and any edit made in the Stripe Dashboard."));
            buttons.Add(Named(Ui.Button("Void", "Btn.OutlineDanger", "x-octagon", () => _ = VoidAsync(shell, inv.Id), small: true), "Void in Stripe",
                "Void the Stripe copy so the customer can no longer pay it online."));
            body.Children.Add(ButtonRow(buttons));
        }
        else if (link is { Data.Status: "paid" })
        {
            badge = Ui.Badge(link.Data.PaidOutOfBand ? "Marked paid in Stripe" : "Paid in Stripe", "success");
            body.Children.Add(Ui.Muted(link.Data.PaidOutOfBand
                ? "Paid here, so ProfitDjinn told Stripe to stop asking for it."
                : $"Paid online. Stripe invoice {link.Data.Number ?? link.StripeId}.", 13.6).Also(t => t.TextWrapping = TextWrapping.Wrap));
            body.Children.Add(ButtonRow(new[] { OpenInStripe(shell, link) }).Margin(0, 8, 0, -8));
            // 2.12: Stripe was paid less than is due here (it was asking for an older amount).
            if (canSend)
            {
                body.Children.Add(Ui.Muted($"{Ui.Money(inv.BalanceDue)} is still due here. Send Again asks Stripe for it.", 13.6)
                    .Also(t => t.TextWrapping = TextWrapping.Wrap).Margin(0, 8, 0, 10));
                body.Children.Add(CreateButtons(shell, inv.Id, again: true));
            }
        }
        else
        {
            if (link is not null)
            {
                badge = Ui.Badge(link.Data.Status == "void" ? "Voided in Stripe" : link.Data.Status, "secondary");
                body.Children.Add(Ui.Muted("The Stripe copy was voided. You can send it again for the current balance.", 13.6).Also(t => t.TextWrapping = TextWrapping.Wrap).Margin(0, 0, 0, 10));
                body.Children.Add(ButtonRow(new[] { OpenInStripe(shell, link) }).Margin(0, 0, 0, 2));
            }
            if (canSend)
            {
                if (link is null)
                    body.Children.Add(Ui.Muted("Let the customer pay by card or bank online. Stripe hosts the payment page; payments come back here when you sync.", 13.6)
                        .Also(t => t.TextWrapping = TextWrapping.Wrap).Margin(0, 0, 0, 10));
                body.Children.Add(CreateButtons(shell, inv.Id, again: link is not null));
            }
            else if (link is null)
                body.Children.Add(Ui.Muted(inv.Paid ? "Paid; nothing to collect online." : "Less than $0.50 is due, which Stripe can't collect.", 13.6).Also(t => t.TextWrapping = TextWrapping.Wrap));
        }
        return Ui.Card(body, "Online Payment", "credit-card", headerRight: badge);
    }

    /// <summary>
    /// 2.15 (review round 2, request 4): "Create in Stripe" (to check it in the Dashboard before it
    /// goes to the customer), then "Create &amp; Send with Stripe". After a void or a part payment in
    /// Stripe the labels say "Again".
    /// </summary>
    private static FrameworkElement CreateButtons(MainWindow shell, long invoiceId, bool again) => ButtonRow(new[]
    {
        Named(Ui.Button(again ? "Create Again" : "Create in Stripe", "Btn.OutlinePrimary", "cloud-upload", () => _ = SendAsync(shell, invoiceId, SendMode.Create), small: true),
            again ? "Create in Stripe Again" : "Create in Stripe", "Create the invoice in Stripe without emailing it, to check it in your Stripe Dashboard first."),
        Named(Ui.Button(again ? "Create & Send Again" : "Create & Send with Stripe", "Btn.Primary", "send", () => _ = SendAsync(shell, invoiceId, SendMode.CreateAndSend), small: true),
            again ? "Send Again" : "Create & Send with Stripe", "Create the invoice in Stripe and have Stripe email it to the customer."),
    });

    /// <summary>
    /// 2.12. Buttons in one row, 8px apart like the other button rows. On a narrow window or a large
    /// text size they wrap to a second row rather than being cut off.
    /// </summary>
    private static FrameworkElement ButtonRow(IEnumerable<Button> buttons)
    {
        var row = new WrapPanel { Margin = new Thickness(0, 0, 0, -8) };
        foreach (var b in buttons) row.Children.Add(b.Margin(0, 0, 8, 8));
        return row;
    }

    /// <summary>A button whose label is shortened: the full name is its tooltip and accessible name.</summary>
    private static Button Named(Button b, string name, string help)
    {
        b.ToolTip = $"{name}: {help}";
        AutomationProperties.SetName(b, name);
        return b;
    }

    /// <summary>2.12 (review request 7): syncs one invoice from its Online Payment card.</summary>
    public static async Task SyncInvoiceAsync(MainWindow shell, long invoiceId)
    {
        var store = shell.Store;
        string number = store.Invoices.Get(invoiceId).InvoiceNumber;
        var result = await Run(shell, () => store.Stripe.Sync(new[] { invoiceId }));
        if (result is null) return;
        if (result.WasBusy) { shell.ShowNotice(result.Summary()!); return; }
        if (await OfferPushAsync(shell, result) is { } pushed) { shell.Reload(Combine(result with { ChangedHere = Array.Empty<ChangedInvoice>() }, pushed)); return; }
        shell.Reload(result.Summary() ?? Notice.Info($"Stripe is up to date for invoice {number}: no new payments or changes."));
    }

    /// <summary>2.12 (review request 4): syncs one customer from their Stripe card.</summary>
    public static async Task SyncCustomerAsync(MainWindow shell, long customerId)
    {
        var store = shell.Store;
        string name = store.Customers.Get(customerId).Name;
        var result = await Run(shell, () => store.Stripe.SyncCustomer(customerId));
        if (result is null) return;
        if (result.WasBusy) { shell.ShowNotice(result.Summary()!); return; }
        if (await OfferPushAsync(shell, result) is { } pushed) { shell.Reload(Combine(result with { ChangedHere = Array.Empty<ChangedInvoice>() }, pushed)); return; }
        shell.Reload(result.Summary() ?? Notice.Info($"Stripe is up to date for {name}: details read again, no new payments or changes."));
    }

    /// <summary>The payment page to print on the invoice: the stored link while it is open in Stripe.</summary>
    public static string? PayUrl(MainWindow shell, long invoiceId) =>
        // 2.12: not while changed here: that page asks for the old amount.
        shell.Store.Stripe.Enabled && shell.Store.Stripe.InvoiceLink(invoiceId) is { IsOpen: true, Data.ChangedHere: false } l ? l.Data.Url : null;

    /// <summary>The customer page's Stripe card. Null while Stripe is off.</summary>
    public static FrameworkElement? CustomerCard(MainWindow shell, Customer c)
    {
        var store = shell.Store;
        if (!store.Stripe.Enabled) return null;
        var link = store.Stripe.LinkedCustomer(c.Id);
        var body = new StackPanel();
        if (link is null)
        {
            body.Children.Add(Ui.Muted("Not linked yet. Link this customer to the Stripe customer who should get their invoices; you'll see any Stripe customers that look like them first.", 13.6)
                .Also(t => t.TextWrapping = TextWrapping.Wrap).Margin(0, 0, 0, 10));
            body.Children.Add(Ui.Button("Link to Stripe Customer", "Btn.OutlinePrimary", "link-45deg", async () =>
            {
                if (await ChooseCustomerNoticeAsync(shell, c.Id) is { } done) shell.Reload(done);
            }, small: true).Also(b => b.HorizontalAlignment = HorizontalAlignment.Stretch));
            return Ui.Card(body, "Stripe", "credit-card");
        }

        body.Children.Add(Ui.Text(link.Data.Name.Length > 0 ? link.Data.Name : "(no name)", "Strong", 14.4));
        if (link.Data.Email.Length > 0) body.Children.Add(Ui.Muted(link.Data.Email, 13.6));
        body.Children.Add(Ui.Muted(link.StripeId, 12.8).WithResource(TextBlock.FontFamilyProperty, "MonoFont"));
        var differs = new List<string>();
        if (!string.Equals((c.Email ?? "").Trim(), link.Data.Email.Trim(), StringComparison.OrdinalIgnoreCase))
            differs.Add(link.Data.Email.Length > 0 ? $"Stripe's email is {link.Data.Email}" : "Stripe has no email for them");
        if (!string.Equals(CustomerMatch.NormalizeName(c.Name), CustomerMatch.NormalizeName(link.Data.Name), StringComparison.Ordinal))
            differs.Add($"Stripe's name is {link.Data.Name}");
        if (differs.Count > 0)
            body.Children.Add(Ui.Text(string.Join("; ", differs) + ". Stripe bills what Stripe has; change it in the Stripe Dashboard if needed.", "Muted", 12.8)
                .Also(t => t.TextWrapping = TextWrapping.Wrap).WithResource(TextBlock.ForegroundProperty, "Warning").Margin(0, 8, 0, 0));
        body.Children.Add(ButtonRow(new[]
        {
            Ui.Button("Open in Stripe", "Btn.OutlineSecondary", "box-arrow-up-right", () => shell.OpenLink(DashboardUrl(link.StripeId, link.Data.Livemode)), small: true),
            // 2.12 (review request 4): their Stripe details, invoices, line edits and payments.
            Named(Ui.Button("Sync", "Btn.OutlineSecondary", "arrow-repeat", () => _ = SyncCustomerAsync(shell, c.Id), small: true), "Sync with Stripe",
                "Read this customer's details from Stripe, and their invoices' payments and any edits made in the Stripe Dashboard."),
            Ui.Button("Unlink", "Btn.OutlineDanger", "x-lg", async () =>
            {
                if (!await shell.Confirm($"Unlink {c.Name} from Stripe customer {link.Data.Name}? Nothing changes in Stripe.", "Unlink", danger: true)) return;
                try { shell.Reload(store.Stripe.UnlinkCustomer(c.Id)); }
                catch (UserFacingException ex) { shell.ShowError(ex.Message); }
            }, small: true),
        }).Margin(0, 12, 0, -8));   // -8: the row's own last-line spacing
        return Ui.Card(body, "Stripe", "credit-card", headerRight: Ui.Badge("Linked", "success"));
    }
}
