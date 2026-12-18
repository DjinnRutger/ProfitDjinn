using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using ProfitDjinn.App.Controls;
using ProfitDjinn.App.Infrastructure;
using ProfitDjinn.App.Shell;
using ProfitDjinn.Core;
using ProfitDjinn.Core.Model;
using ProfitDjinn.Core.Rules;
using ProfitDjinn.Core.Services;

namespace ProfitDjinn.App.Pages;

/// <summary>2.14. Pieces shared by the Meters page, a meter's page and the customer page.</summary>
public static class MeterUi
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    public static string Qty(double q) => InvoiceDetailPage.QtyText(q);

    /// <summary>A unit price: to the cent, or up to 4 decimals for a rate like $0.035 that cents would round.</summary>
    public static string Price(double p) => "$" + PriceText(p);

    /// <summary>The same without the dollar sign, for a text box.</summary>
    public static string PriceText(double p)
    {
        if (PyMath.Round(p, 2) == PyMath.Round(p, 4)) return PyMath.JsToFixedText(p, 2);
        return PyMath.JsToFixedText(p, 4).TrimEnd('0');
    }

    /// <summary>"Default", "This month", "Waiting", "Billed", or "Off".</summary>
    public static FrameworkElement Status(MeterValue v) =>
        !v.Meter.IsActive && !v.Billed ? Ui.Badge("Off", "secondary")
        : v.Billed ? Ui.Badge("Billed", "success75")
        : v.Waiting ? Ui.Badge("Waiting", "warning")
        : v.Changed ? Ui.Badge("This month", "info75")
        : Ui.Badge("Default", "secondary50");

    /// <summary>The invoice a month was billed on (a link), or what is happening to it.</summary>
    public static FrameworkElement BilledOn(MainWindow shell, MeterValue v) =>
        v.InvoiceId is { } inv
            ? Ui.Link(v.InvoiceNumber ?? "Invoice", () => shell.Navigate(Routes.Invoice(shell, inv)), mono: true)
            : v.Waiting ? Ui.Link("Pending approval", () => shell.Navigate(Routes.PendingInvoice(shell, v.PendingId!.Value)), bold: false)
            : Ui.Muted("—");

    /// <summary>"Bills the previous month" under a meter's name, for arrears meters.</summary>
    public static FrameworkElement Name(MeterValue v)
    {
        var name = Ui.Text(v.Meter.Description, "Body", 14.4).Also(t => t.TextWrapping = TextWrapping.Wrap);
        if (!v.Meter.IsActive) { name.Opacity = 0.6; name.TextDecorations = TextDecorations.Strikethrough; }
        if (v.Meter.Bills != MeterBills.Previous) return name;
        return Ui.Stack(0, name, Ui.Muted("Bills the previous month", 12.8));
    }

    /// <summary>The row buttons. Billed months can't change, so they get none of the month buttons.</summary>
    public static FrameworkElement Actions(MainWindow shell, MeterValue v, bool showMeterButtons = true)
    {
        var row = Ui.Row(4);
        string who = $"{v.Meter.Description}, {v.Meter.Customer?.Name}";
        if (!v.Billed)
        {
            var set = Ui.IconButton("pencil-square", "Btn.OutlinePrimary", $"Set {MeterMonth.Label(v.Period)}", () => _ = SetMonthAsync(shell, v));
            System.Windows.Automation.AutomationProperties.SetName(set, $"Set {who} {MeterMonth.Label(v.Period)}");
            row.Children.Add(set);
            if (v.Changed)
            {
                var reset = Ui.IconButton("arrow-counterclockwise", "Btn.OutlineSecondary", "Back to the default", () => Run(shell, () => shell.Store.Meters.ResetMonth(v.Meter.Id, v.Period)));
                System.Windows.Automation.AutomationProperties.SetName(reset, $"Reset {who} {MeterMonth.Label(v.Period)}");
                row.Children.Add(reset);
            }
        }
        if (showMeterButtons)
        {
            var history = Ui.IconButton("clock-history", "Btn.OutlineSecondary", "History and details", () => shell.Navigate(Routes.Meter(shell, v.Meter.Id)));
            System.Windows.Automation.AutomationProperties.SetName(history, $"History of {who}");
            row.Children.Add(history);
            row.Children.Add(Ui.IconButton(v.Meter.IsActive ? "toggle-on" : "toggle-off", "Btn.OutlineSecondary", v.Meter.IsActive ? "Turn off" : "Turn on",
                () => Run(shell, () => shell.Store.Meters.ToggleActive(v.Meter.Id))));
        }
        return row;
    }

    /// <summary>
    /// The month's values: quantity, unit price, or a set total. An empty box means the default,
    /// shown as its placeholder, so the dialog never copies a default into the month.
    /// </summary>
    public static async Task SetMonthAsync(MainWindow shell, MeterValue v)
    {
        var m = v.Meter;
        var qty = Ui.TextBox(v.SetQuantity is { } q ? Qty(q) : null, Qty(m.DefaultQuantity));
        var price = Ui.TextBox(v.SetUnitPrice is { } p ? PriceText(p) : null, PriceText(m.DefaultUnitPrice));
        Input.SetPrefix(price, "$");
        var total = Ui.TextBox(v.SetTotal is { } t ? t.ToString("0.00", Inv) : null, "quantity x price");
        Input.SetPrefix(total, "$");
        var qtyField = Ui.Field("Quantity", qty);
        var priceField = Ui.Field("Unit Price", price);
        var totalField = Ui.Field("Set Total", total, hint: "Optional: bills this amount instead of quantity x price.");
        var intro = Ui.Muted($"{m.Description} for {m.Customer?.Name}, {MeterMonth.LongLabel(v.Period)}. An empty box uses the meter's default. Other months are not changed.", 14)
            .Also(x => x.TextWrapping = TextWrapping.Wrap).Margin(0, 0, 0, 16);
        var body = Ui.Stack(0, intro, Ui.Columns(16, (Ui.Star(), qtyField), (Ui.Star(), priceField)), totalField);
        if (v.Waiting)
            body.Children.Add(Ui.Muted("An invoice waiting for approval bills this month. It shows the new values until you approve it.", 12.8)
                .Also(x => x.TextWrapping = TextWrapping.Wrap));

        await shell.OpenDialog($"{MeterMonth.LongLabel(v.Period)}", "activity", body, "Save", () =>
        {
            qtyField.Error = priceField.Error = totalField.Error = null;
            double? Num(TextBox box, Field field)
            {
                string s = box.Text.Trim().TrimStart('$').Replace(",", "");
                if (s.Length == 0) return null;
                if (double.TryParse(s, NumberStyles.Float, Inv, out double n) && double.IsFinite(n)) return n;
                field.Error = "Enter a number, or leave it empty for the default.";
                return double.NaN;
            }
            double? a = Num(qty, qtyField), b = Num(price, priceField), c = Num(total, totalField);
            if (a is double.NaN || b is double.NaN || c is double.NaN) return false;
            try
            {
                shell.Reload(shell.Store.Meters.SetMonth(m.Id, v.Period, new MeterMonthDraft(a, b, c)));
                return true;
            }
            catch (ValidationException e)
            {
                if (e.Fields.TryGetValue("quantity", out var x)) qtyField.Error = x;
                if (e.Fields.TryGetValue("unit_price", out var y)) priceField.Error = y;
                if (e.Fields.TryGetValue("total", out var z)) totalField.Error = z;
                return false;
            }
            catch (UserFacingException e) { totalField.Error = e.Message; return false; }
        }, primaryGlyph: "check-lg", maxWidth: 520);
    }

    /// <summary>
    /// The customer page's Meters card: this month for each of the customer's meters. Shown while
    /// Meters is on, or when the customer has meters.
    /// </summary>
    public static FrameworkElement? CustomerCard(MainWindow shell, Customer c)
    {
        var meters = shell.Store.Meters;
        string month = meters.ThisMonth;
        var values = meters.Month(month, c.Id);
        if (!meters.Enabled && values.Count == 0) return null;
        var columns = new List<Column<MeterValue>>
        {
            new("Meter", Ui.Star(), Name),
            new("Amount", Ui.Auto, v => Ui.Text(Ui.Money(v.Amount), "Money"), HorizontalAlignment.Right),
            new("Status", Ui.Auto, Status, HorizontalAlignment.Center),
            new("", Ui.Auto, v => Actions(shell, v, showMeterButtons: true), HorizontalAlignment.Right),
        };
        FrameworkElement body = values.Count == 0
            ? Ui.Stack(0, Table.Build(columns, Array.Empty<MeterValue>()),
                Ui.Empty("activity", "No meters yet.", "Add one for usage you bill each month.", () => shell.Navigate(Routes.NewMeter(shell, c.Id))))
            : Table.Build(columns, values);
        var add = meters.Enabled
            ? Ui.Button("Add Meter", "Btn.OutlinePrimary", "plus-lg", () => shell.Navigate(Routes.NewMeter(shell, c.Id)), small: true)
            : null;
        return Ui.Card(body, $"Meters, {MeterMonth.LongLabel(month)}", "activity", headerRight: add, bodyPadding: new Thickness(0));
    }

    private static void Run(MainWindow shell, Func<Notice> act)
    {
        try { shell.Reload(act()); }
        catch (UserFacingException e) { shell.ShowError(e.Message); }
    }
}

/// <summary>2.14. Every meter's values for one month, with Previous and Next month.</summary>
public sealed class MetersPage : AppPage
{
    public override string NavKey => "meters";
    public override IReadOnlyList<Crumb> Crumbs => new[] { new Crumb("Meters") };

    public MetersPage(MainWindow shell, string? period, int pageNumber = 1) : base(shell)
    {
        string month = period is { } p && MeterMonth.IsValid(p) ? p : Store.Meters.ThisMonth;
        string thisMonth = Store.Meters.ThisMonth;
        var all = Store.Meters.Month(month);
        var slice = Paging.Slice(all, pageNumber);

        var page = new StackPanel();
        page.Children.Add(Ui.PageHeaderWithGlyph("activity", "Meters",
            "Usage billed each month by metered lines on recurring invoices. Every month starts at the meter's defaults; setting a month changes only that month.", null,
            Ui.Button("New Meter", "Btn.Primary", "plus-lg", () => Shell.Navigate(Routes.NewMeter(Shell, null)))));

        var monthText = Ui.Text(MeterMonth.LongLabel(month), "Strong", 16).Also(t => { t.VerticalAlignment = VerticalAlignment.Center; t.MinWidth = 150; t.TextAlignment = TextAlignment.Center; });
        var nav = Ui.Row(8,
            Ui.IconButton("chevron-left", "Btn.OutlineSecondary", "Previous month", () => Shell.Navigate(Routes.Meters(Shell, MeterMonth.Shift(month, -1)))),
            monthText,
            Ui.IconButton("chevron-right", "Btn.OutlineSecondary", "Next month", () => Shell.Navigate(Routes.Meters(Shell, MeterMonth.Shift(month, 1)))));
        if (month != thisMonth)
            nav.Children.Add(Ui.Button("This Month", "Btn.OutlineSecondary", null, () => Shell.Navigate(Routes.Meters(Shell, null)), small: true));

        var columns = new List<Column<MeterValue>>
        {
            new("Customer", Ui.Star(), v => Ui.Link(v.Meter.Customer?.Name ?? "Deleted customer", () => Shell.Navigate(Routes.Customer(Shell, v.Meter.CustomerId)), bold: false)),
            new("Meter", Ui.Star(1.2), MeterUi.Name),
            new("Qty", Ui.Auto, v => Ui.Text(MeterUi.Qty(v.Quantity), "Mono"), HorizontalAlignment.Right),
            new("Unit Price", Ui.Auto, v => Ui.Text(MeterUi.Price(v.UnitPrice), "Mono"), HorizontalAlignment.Right),
            new("Amount", Ui.Auto, v => Ui.Text(Ui.Money(v.Amount), "Money"), HorizontalAlignment.Right),
            new("Status", Ui.Auto, MeterUi.Status, HorizontalAlignment.Center),
            new("Billed On", Ui.Auto, v => MeterUi.BilledOn(Shell, v)),
            new("", Ui.Auto, v => MeterUi.Actions(Shell, v), HorizontalAlignment.Right),
        };
        FrameworkElement body = all.Count == 0
            ? Ui.Stack(0, Table.Build(columns, Array.Empty<MeterValue>()),
                Ui.Empty("activity", "No meters yet.", "Add the first one.", () => Shell.Navigate(Routes.NewMeter(Shell, null))))
            : Table.Build(columns, slice.Items);
        if (Pager.Build(slice, "meters", n => Shell.Navigate(Routes.Meters(Shell, month, n))) is { } pager)
            body = Ui.Stack(0, body, pager);
        double billable = PyMath.Sum(all.Where(v => v.Meter.IsActive || v.Billed), v => v.Amount);
        page.Children.Add(Ui.Card(body, "Month", "calendar3",
            headerRight: Ui.Row(16, Ui.Muted($"Total {Ui.MoneyGrouped(billable)}", 14).Also(t => t.VerticalAlignment = VerticalAlignment.Center), nav),
            bodyPadding: new Thickness(0)));
        Content = page;
    }
}

/// <summary>2.14. One meter: its defaults, the recurring invoice that bills it, and every month recorded.</summary>
public sealed class MeterPage : AppPage
{
    private readonly CustomerMeter _m;

    public override string NavKey => "meters";
    public override IReadOnlyList<Crumb> Crumbs => new[] { new Crumb("Meters", () => Shell.Navigate(Routes.Meters(Shell, null))), new Crumb(_m.Description) };

    public MeterPage(MainWindow shell, long id, int pageNumber = 1) : base(shell)
    {
        _m = Store.Meters.Get(id);
        var m = _m;
        var thisMonth = Store.Meters.Value(id, Store.Meters.ThisMonth);
        var history = Store.Meters.History(id);
        var slice = Paging.Slice(history, pageNumber);

        var page = new StackPanel();
        var actions = new List<UIElement>();
        if (!thisMonth.Billed) actions.Add(Ui.Button("Set This Month", "Btn.OutlinePrimary", "pencil-square", () => _ = MeterUi.SetMonthAsync(Shell, thisMonth)));
        actions.Add(Ui.Button("Edit Meter", "Btn.Primary", "pencil", () => Shell.Navigate(Routes.EditMeter(Shell, id))));
        page.Children.Add(Ui.PageHeader(m.Description, m.Customer?.Name, m.IsActive ? null : Ui.Badge("Off", "secondary", big: true), actions.ToArray()));

        var info = new Grid();
        info.ColumnDefinitions.Add(new ColumnDefinition { Width = Ui.Star(1) });
        info.ColumnDefinitions.Add(new ColumnDefinition { Width = Ui.Star(2) });
        void Pair(string label, UIElement value)
        {
            int row = info.RowDefinitions.Count;
            info.RowDefinitions.Add(new RowDefinition());
            var l = Ui.Muted(label, 14.4).Margin(0, 0, 8, 8);
            Grid.SetRow(l, row);
            if (value is FrameworkElement fe) fe.Margin = new Thickness(0, 0, 0, 8);
            Grid.SetRow(value, row);
            Grid.SetColumn(value, 1);
            info.Children.Add(l);
            info.Children.Add(value);
        }
        Pair("Customer", Ui.Link(m.Customer?.Name ?? "Deleted customer", () => Shell.Navigate(Routes.Customer(Shell, m.CustomerId)), bold: false).Also(l => l.FontSize = 14.4));
        Pair("Default", Ui.Text($"{MeterUi.Qty(m.DefaultQuantity)} x {MeterUi.Price(m.DefaultUnitPrice)} = {Ui.Money(m.DefaultAmount)}", "Body", 14.4));
        Pair("Bills", Ui.Text(m.Bills == MeterBills.Previous ? "The previous month (in arrears)" : "The invoice's own month (in advance)", "Body", 14.4, wrap: true));
        Pair(MeterMonth.Label(thisMonth.Period), Ui.Text($"{Ui.Money(thisMonth.Amount)}", "Strong", 14.4));
        Pair("Status", m.IsActive ? Ui.Badge("On", "success75") : Ui.Badge("Off", "secondary"));
        if (Store.Meters.ScheduleId(id) is { } sid)
            Pair("Billed By", Ui.Link("Recurring invoice", () => Shell.Navigate(Routes.EditRecurringInvoice(Shell, sid)), bold: false).Also(l => l.FontSize = 14.4));
        else
            Pair("Billed By", Ui.Muted("No recurring invoice yet. Add it as a metered line on one.", 14.4).Also(t => t.TextWrapping = TextWrapping.Wrap));

        var columns = new List<Column<MeterValue>>
        {
            new("Month", Ui.Star(), v => Ui.Text(MeterMonth.Label(v.Period), "Body", 14.4)),
            new("Qty", Ui.Auto, v => Ui.Text(MeterUi.Qty(v.Quantity), "Mono"), HorizontalAlignment.Right),
            new("Unit Price", Ui.Auto, v => Ui.Text(MeterUi.Price(v.UnitPrice), "Mono"), HorizontalAlignment.Right),
            new("Amount", Ui.Auto, v => Ui.Text(Ui.Money(v.Amount), "Money"), HorizontalAlignment.Right),
            new("Status", Ui.Auto, MeterUi.Status, HorizontalAlignment.Center),
            new("Billed On", Ui.Auto, v => MeterUi.BilledOn(Shell, v)),
            new("", Ui.Auto, v => MeterUi.Actions(Shell, v, showMeterButtons: false), HorizontalAlignment.Right),
        };
        FrameworkElement table = history.Count == 0
            ? Ui.Stack(0, Table.Build(columns, Array.Empty<MeterValue>()),
                Ui.Empty("clock-history", "Nothing recorded yet. Months at the default are not listed until they are billed."))
            : Table.Build(columns, slice.Items);
        if (Pager.Build(slice, "months", n => Shell.Navigate(Routes.Meter(Shell, id, n))) is { } pager)
            table = Ui.Stack(0, table, pager);

        page.Children.Add(Ui.Columns(24,
            (Ui.Star(1), Ui.Card(info, "Details", "info-circle")),
            (Ui.Star(2), Ui.Card(table, "History", "clock-history", bodyPadding: new Thickness(0)))));
        Content = page;
    }
}

/// <summary>2.14. New Meter and Edit Meter. A service item fills in the description and price.</summary>
public sealed class MeterFormPage : AppPage
{
    private sealed record ItemChoice(ServiceItem? Item, string Label) { public override string ToString() => Label; }
    private sealed record BillsChoice(string Value, string Label) { public override string ToString() => Label; }

    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    private readonly long? _id;
    private readonly long? _fromCustomer;
    private readonly RecordPicker _customer;
    private readonly Dropdown _item;
    private readonly TextBox _desc, _qty, _price;
    private readonly Dropdown _bills;
    private readonly CheckBox _active;
    private readonly Dictionary<string, Field> _fields = new();

    public override string NavKey => "meters";
    public override IReadOnlyList<Crumb> Crumbs => new[] { new Crumb("Meters", () => Shell.Navigate(Routes.Meters(Shell, null))), new Crumb(_id is null ? "New Meter" : "Edit Meter") };

    public MeterFormPage(MainWindow shell, long? id, long? customerId) : base(shell)
    {
        _id = id;
        _fromCustomer = customerId;
        var m = id is { } mid ? Store.Meters.Get(mid) : new CustomerMeter { CustomerId = customerId ?? 0 };
        _customer = QuickAdd.CustomerPicker(Shell, id is null ? customerId : m.CustomerId, m.Customer);

        var items = Store.Items.List(includeInactive: true).Where(i => i.IsActive || i.Id == m.ServiceItemId).ToList();
        var choices = new List<ItemChoice> { new(null, "None: type it in") };
        choices.AddRange(items.Select(i => new ItemChoice(i, $"{i.Description} — {Ui.Money(i.Price)}")));
        _item = new Dropdown { ItemsSource = choices, SelectedIndex = Math.Max(0, choices.FindIndex(c => c.Item?.Id == m.ServiceItemId && m.ServiceItemId is not null)) };
        _desc = Ui.TextBox(m.Description, "e.g. AI usage");
        _qty = Ui.TextBox(id is null ? "0" : MeterUi.Qty(m.DefaultQuantity)).Also(t => { t.Width = 140; t.HorizontalAlignment = HorizontalAlignment.Left; });
        _price = Ui.TextBox(id is null ? "" : MeterUi.PriceText(m.DefaultUnitPrice), "0.00")
            .Also(t => { t.Width = 180; t.HorizontalAlignment = HorizontalAlignment.Left; });
        Input.SetPrefix(_price, "$");
        var bills = new List<BillsChoice>
        {
            new(MeterBills.Current, "The invoice's own month (in advance)"),
            new(MeterBills.Previous, "The previous month (usage in arrears)"),
        };
        _bills = new Dropdown { ItemsSource = bills, SelectedIndex = m.Bills == MeterBills.Previous ? 1 : 0 };
        _active = new CheckBox { Content = "On", IsChecked = m.IsActive };

        string? lastFilled = m.Description;
        _item.SelectionChanged += (_, _) =>
        {
            if ((_item.SelectedItem as ItemChoice)?.Item is not { } item) return;
            // Fill in from the item, but never over a description typed by hand.
            if (_desc.Text.Trim().Length == 0 || _desc.Text == lastFilled) _desc.Text = item.Description;
            lastFilled = item.Description;
            _price.Text = PyMath.JsToFixedText(item.Price, 2);
        };

        var form = Ui.Stack(0,
            F("customer", "Customer", _customer, required: true),
            F("item", "Service Item", _item).Also(f => f.Hint = items.Count == 0 ? "No service items yet: add them on the Items page, or type the meter in." : "Fills in the description and price. Optional."),
            F("description", "Description", _desc, required: true).Also(f => f.Hint = "Printed on the invoice line unless the recurring invoice gives the line its own text."),
            Ui.Columns(16,
                (Ui.Star(), F("default_quantity", "Default Quantity", _qty).Also(f => f.Hint = "Often 0: enter each month's usage on the Meters page.")),
                (Ui.Star(), F("default_unit_price", "Default Unit Price", _price))),
            F("bills", "Bills", _bills).Also(f => f.Hint = "On an invoice dated in December, the invoice's own month bills December; the previous month bills November."),
            Ui.Stack(0, _active, Ui.Text("A meter that is off is left off recurring invoices. Months already billed are kept.", "HintText")).Margin(0, 0, 0, 24),
            Buttons());

        var holder = new Grid();
        holder.ColumnDefinitions.Add(new ColumnDefinition { Width = Ui.Star(1) });
        holder.ColumnDefinitions.Add(new ColumnDefinition { Width = Ui.Star(2) });
        holder.ColumnDefinitions.Add(new ColumnDefinition { Width = Ui.Star(1) });
        var card = Ui.Card(form);
        Grid.SetColumn(card, 1);
        holder.Children.Add(card);

        var page = new StackPanel();
        page.Children.Add(Ui.PageHeader(id is null ? "New Meter" : "Edit Meter", m.Customer?.Name));
        page.Children.Add(holder);
        Content = page;
        foreach (var box in new[] { _desc, _qty, _price }) box.KeyDown += (_, e) => { if (e.Key == Key.Enter) Save(); };
    }

    public override void OnShown()
    {
        if (_customer.SelectedId is null) _customer.FocusBox();
        else _desc.Focus();
    }

    private FrameworkElement Buttons()
    {
        var buttons = new DockPanel();
        if (_id is not null)
        {
            var del = Ui.Button("Delete", "Btn.OutlineDanger", "trash", Delete);
            DockPanel.SetDock(del, Dock.Right);
            buttons.Children.Add(del);
        }
        buttons.Children.Add(Ui.Row(8,
            Ui.Button("Save Meter", "Btn.Primary", "check-lg", Save),
            Ui.Button("Cancel", "Btn.OutlineSecondary", null, () => Shell.Navigate(Back()))));
        return buttons;
    }

    private Func<AppPage> Back() =>
        _id is { } id ? Routes.Meter(Shell, id) : _fromCustomer is { } cid ? Routes.Customer(Shell, cid) : Routes.Meters(Shell, null);

    private Field F(string key, string label, UIElement input, bool required = false) => _fields[key] = Ui.Field(label, input, required);

    private void Save()
    {
        foreach (var f in _fields.Values) { f.Error = null; if (f.Content is TextBox tb) Input.SetInvalid(tb, false); }
        _customer.Invalid = false;
        var bad = new Dictionary<string, string>();
        if (_customer.HasUnmatchedText) bad["customer"] = QuickAdd.CustomerProblem;
        double? Num(TextBox box, string key)
        {
            string s = box.Text.Trim().TrimStart('$').Replace(",", "");
            if (s.Length == 0) return null;
            if (double.TryParse(s, NumberStyles.Float, Inv, out double n) && double.IsFinite(n)) return n;
            bad[key] = "Enter a number.";
            return null;
        }
        double? qty = Num(_qty, "default_quantity"), price = Num(_price, "default_unit_price");
        if (bad.Count > 0) { ShowFieldErrors(bad); Shell.ShowError(string.Join(" ", bad.Values.Distinct())); return; }
        var draft = new MeterDraft(_customer.SelectedId, (_item.SelectedItem as ItemChoice)?.Item?.Id, _desc.Text, qty, price,
            ((BillsChoice)_bills.SelectedItem).Value, _active.IsChecked == true);
        Try(() =>
        {
            if (_id is { } id) Shell.Navigate(Routes.Meter(Shell, id), Store.Meters.Update(id, draft));
            else
            {
                var made = Store.Meters.Create(draft);
                Shell.Navigate(_fromCustomer is { } cid ? Routes.Customer(Shell, cid) : Routes.Meters(Shell, null), made.Notice);
            }
        });
    }

    protected override void ShowFieldErrors(IReadOnlyDictionary<string, string> errors)
    {
        foreach (var (key, message) in errors)
        {
            if (key == "customer") { _customer.Invalid = true; }
            if (!_fields.TryGetValue(key, out var f)) continue;
            f.Error = message;
            if (f.Content is TextBox tb) Input.SetInvalid(tb, true);
        }
    }

    private async void Delete()
    {
        if (!await Shell.Confirm("Delete this meter? A meter that has been billed, or is on a recurring invoice, can only be turned off.", "Delete", danger: true)) return;
        Try(() => Shell.Navigate(Routes.Meters(Shell, null), Store.Meters.Delete(_id!.Value)));
    }
}
