using System.Windows;
using System.Windows.Controls;
using ProfitDjinn.App.Infrastructure;
using ProfitDjinn.Core.Rules;

namespace ProfitDjinn.App.Controls;

/// <summary>
/// The editable invoice-lines table of 1.x's invoice form and bill screen: description,
/// quantity, unit price and a remove button per row, a Total footer, and an empty message.
/// Rows keep the text as typed; <see cref="InvoiceRows"/> turns it into numbers exactly as
/// 1.x's JavaScript did.
/// </summary>
/// <summary>2.5. What the per-line calendar button offers.</summary>
public enum LineDates
{
    /// <summary>No service dates.</summary>
    None,
    /// <summary>Optional From / To service dates (invoice form, bill screen).</summary>
    Dates,
    /// <summary>A "bill the period" tick (recurring invoices): each invoice fills in the period it covers.</summary>
    Period,
}

/// <summary>2.15. A service item as the line builder offers it: price text as the form writes it, and
/// its default service dates (<see cref="ServiceMonth"/>).</summary>
public sealed record LineItemChoice(string Description, string Price, string ServiceDates);

public sealed class LineBuilder : StackPanel
{
    private sealed class Row
    {
        public required Border Host;
        public required TextBox Description, Quantity, UnitPrice;
        public DateBox? From, To;
        public CheckBox? Period;
        /// <summary>2.14. A metered row carries its meter (and, on a pending invoice, its month) through unchanged.</summary>
        public long? MeterId;
        public string? MeterPeriod;
        /// <summary>2.15. What the exact-name fill wrote, so it can be taken back when the description
        /// moves on (typing "Hosting" passes through "Host"). Null when nothing was auto-filled.</summary>
        public (string Description, string Price, DateOnly? Start, DateOnly? End)? Auto;
        public InvoiceRowInput Input => new(Description.Text, Quantity.Text, UnitPrice.Text, From?.Date, To?.Date, Period?.IsChecked == true, MeterId, MeterPeriod);
    }

    private readonly List<Row> _rows = new();
    private readonly StackPanel _body = new();
    private readonly TextBlock _total = new() { FontWeight = FontWeights.Bold, FontSize = 15, HorizontalAlignment = HorizontalAlignment.Right };
    private readonly FrameworkElement _empty;
    private bool _suppress;
    private readonly LineDates _dates;

    /// <summary>Raised after any row is added, removed or edited.</summary>
    public event Action? Changed;

    /// <summary>
    /// 2.14. Only forms that show metered lines set this: for a row with a meter, the caption under
    /// it and whether its quantity and price are locked (a schedule's come from the meter). Rows
    /// with no meter, and every row of the other forms, are unchanged.
    /// </summary>
    public Func<long, string?, (string Note, bool Locked)>? Metered { get; set; }

    /// <summary>
    /// 2.15 (review round 2, requests 3 and 5). The date the month buttons and an item's default
    /// service dates count from: the form's invoice date. Unset, or a blank date box: today.
    /// </summary>
    public Func<DateOnly?>? Anchor { get; set; }

    /// <summary>
    /// 2.15 (request 3). Service items offered while typing a description, and filled in when a
    /// description is exactly an item's name. Null (the PO form, Items off): plain text boxes.
    /// </summary>
    public IReadOnlyList<LineItemChoice>? Items { get; set; }

    private DateOnly AnchorDate => Anchor?.Invoke() ?? DateOnly.FromDateTime(DateTime.Today);
    /// <summary>True once the user has typed in, added or removed a row since the last <see cref="SetRows"/>.</summary>
    public bool IsDirty { get; private set; }

    public LineBuilder(string emptyText, LineDates dates = LineDates.None)
    {
        _dates = dates;
        Grid.SetIsSharedSizeScope(this, true);
        var header = RowGrid(
            Head("Description"), Head("Qty", HorizontalAlignment.Center), Head("Unit Price ($)", HorizontalAlignment.Right), new TextBlock());
        Children.Add(new Border { Child = header, BorderThickness = new Thickness(0, 0, 0, 1) }
            .WithResource(Border.BackgroundProperty, "CardHeaderBg").WithResource(Border.BorderBrushProperty, "Border"));
        Children.Add(_body);
        var footer = RowGrid(new TextBlock(), Ui.Text("Total", "Strong").Also(t => t.HorizontalAlignment = HorizontalAlignment.Right), _total, new TextBlock(), totalSpansQty: true);
        Children.Add(new Border { Child = footer, BorderThickness = new Thickness(0, 0, 0, 1) }
            .WithResource(Border.BackgroundProperty, "TotalsRow").WithResource(Border.BorderBrushProperty, "Border"));
        _empty = new TextBlock { Text = emptyText, TextAlignment = TextAlignment.Center, Margin = new Thickness(16), FontSize = 14.4, TextWrapping = TextWrapping.Wrap }
            .WithResource(TextBlock.ForegroundProperty, "TextMuted");
        Children.Add(_empty);
        Refresh();
    }

    public IReadOnlyList<InvoiceRowInput> Rows => _rows.Select(r => r.Input).ToList();

    public int Count => _rows.Count;

    /// <summary>Live total: sum of qty * price, plain addition, as the JavaScript added it.</summary>
    public double Total => InvoiceRows.Total(Rows);

    public void AddRow(string description, string quantity, string unitPrice, bool focus = false, bool byUser = true,
        DateOnly? serviceStart = null, DateOnly? serviceEnd = null, bool billPeriod = false, long? meterId = null, string? meterPeriod = null)
    {
        var desc = Ui.TextBox(description, "Description").Also(t => t.Style = Ui.Style("Input.Small"));
        var qty = Ui.TextBox(quantity).Also(t => { t.Style = Ui.Style("Input.Small"); t.HorizontalContentAlignment = HorizontalAlignment.Center; t.Width = 72; });
        // 2.9: a name for screen readers and the smoke tests (the box has no placeholder to go by).
        System.Windows.Automation.AutomationProperties.SetName(qty, "Qty");
        var unit = Ui.TextBox(unitPrice, "0.00").Also(t => { t.Style = Ui.Style("Input.Small"); t.HorizontalContentAlignment = HorizontalAlignment.Right; t.Width = 110; });
        var remove = new Button { Style = Ui.Style("Btn.Bare"), ToolTip = "Remove", Padding = new Thickness(6, 4, 6, 4) }.WithResource(Button.ForegroundProperty, "DangerText");
        Btn.SetIcon(remove, "trash3");
        Btn.SetSmall(remove, true);

        var row = new Row { Host = null!, Description = desc, Quantity = qty, UnitPrice = unit, MeterId = meterId, MeterPeriod = meterPeriod };
        FrameworkElement? meterLine = null;
        if (meterId is { } mid)
        {
            var (note, locked) = Metered?.Invoke(mid, meterPeriod) ?? ("Metered line", false);
            meterLine = Ui.Muted(note, 12.8).Also(t => { t.TextWrapping = TextWrapping.Wrap; t.Margin = new Thickness(16, 0, 12, 10); });
            if (locked)
                foreach (var box in new[] { qty, unit })
                {
                    box.IsReadOnly = true;
                    box.IsTabStop = false;
                    box.ToolTip = "Comes from the meter each month. Change it on the Meters page.";
                }
        }
        UIElement actions = remove;
        FrameworkElement? extra = null;
        if (_dates != LineDates.None)
        {
            // 2.5: a calendar button opens a second line under the row for the service dates.
            var calendar = new Button { Style = Ui.Style("Btn.Bare"), Padding = new Thickness(6, 4, 6, 4),
                ToolTip = _dates == LineDates.Dates ? "Service dates" : "Bill the period" }.WithResource(Button.ForegroundProperty, "TextMuted");
            Btn.SetIcon(calendar, "calendar3");
            Btn.SetSmall(calendar, true);
            System.Windows.Automation.AutomationProperties.SetName(calendar, (string)calendar.ToolTip);
            extra = DatesLine(row, serviceStart, serviceEnd, billPeriod);
            bool has = serviceStart is not null || serviceEnd is not null || billPeriod;
            extra.Visibility = has ? Visibility.Visible : Visibility.Collapsed;
            var shownExtra = extra;
            calendar.Click += (_, _) =>
            {
                shownExtra.Visibility = shownExtra.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
                if (shownExtra.Visibility == Visibility.Visible) (row.From?.TextBox as UIElement ?? row.Period)?.Focus();
            };
            actions = new StackPanel { Orientation = Orientation.Horizontal, Children = { calendar, remove } };
        }

        var grid = RowGrid(desc, qty, unit, actions);
        var content = new StackPanel { Children = { grid } };
        if (meterLine is not null) content.Children.Add(meterLine);
        if (extra is not null) content.Children.Add(extra);
        var host = new Border { Child = content, BorderThickness = new Thickness(0, 0, 0, 1) }.WithResource(Border.BorderBrushProperty, "Border");
        row.Host = host;
        remove.Click += (_, _) =>
        {
            _rows.Remove(row);
            _body.Children.Remove(host);
            IsDirty = true;
            Refresh();
        };
        foreach (var box in new[] { desc, qty, unit })
            box.TextChanged += (_, _) => { if (_suppress) return; IsDirty = true; Refresh(); };
        if (meterId is null) WireItems(row, extra);

        _rows.Add(row);
        _body.Children.Add(host);
        if (byUser) IsDirty = true;
        Refresh();
        if (focus) Dispatcher.BeginInvoke(() => desc.Focus(), System.Windows.Threading.DispatcherPriority.Input);
    }

    /// <summary>
    /// 2.15. Adds a service item as a new row (the Quick-add list): its price, and its default service
    /// dates counted from the invoice date. On a schedule (<see cref="LineDates.Period"/>) "current"
    /// ticks bill-the-period; "previous" has no schedule equivalent and adds no dates.
    /// </summary>
    public void AddItem(LineItemChoice item)
    {
        var range = _dates == LineDates.Dates ? ServiceMonth.Range(item.ServiceDates, AnchorDate) : null;
        AddRow(item.Description, "1", item.Price, serviceStart: range?.Start, serviceEnd: range?.End,
            billPeriod: _dates == LineDates.Period && item.ServiceDates == ServiceMonth.Current);
    }

    /// <summary>Replaces every row (a roll-up rebuild, or the saved lines on edit). Clears the dirty flag.</summary>
    public void SetRows(IEnumerable<InvoiceRowInput> rows)
    {
        _suppress = true;
        _rows.Clear();
        _body.Children.Clear();
        foreach (var r in rows) AddRow(r.Description, r.Quantity, r.UnitPrice, byUser: false,
            serviceStart: r.ServiceStart, serviceEnd: r.ServiceEnd, billPeriod: r.BillPeriod, meterId: r.MeterId, meterPeriod: r.MeterPeriod);
        _suppress = false;
        IsDirty = false;
        Refresh();
    }

    private void Refresh()
    {
        _total.Text = Ui.MoneyGrouped(Total);
        _empty.Visibility = _rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (!_suppress) Changed?.Invoke();
    }

    /// <summary>The second line of a row: "Service [from] to [to]", or the bill-the-period tick.</summary>
    private FrameworkElement DatesLine(Row row, DateOnly? start, DateOnly? end, bool period)
    {
        var line = new WrapPanel { Margin = new Thickness(16, 0, 12, 10) };
        if (_dates == LineDates.Period)
        {
            row.Period = new CheckBox
            {
                IsChecked = period, VerticalAlignment = VerticalAlignment.Center,
                Content = Ui.Muted("Show the period each invoice covers as service dates (e.g. Service: 11/01/26 - 11/30/26)", 13),
            };
            System.Windows.Automation.AutomationProperties.SetName(row.Period, "Show the period as service dates");
            row.Period.Checked += (_, _) => Touched();
            row.Period.Unchecked += (_, _) => Touched();
            line.Children.Add(row.Period);
            return line;
        }
        row.From = Ui.DateBox(start).Also(d => { d.Width = 150; });
        row.To = Ui.DateBox(end).Also(d => { d.Width = 150; });
        System.Windows.Automation.AutomationProperties.SetName(row.From.TextBox, "Service from");
        System.Windows.Automation.AutomationProperties.SetName(row.To.TextBox, "Service to");
        row.From.Changed += Touched;
        row.To.Changed += Touched;
        var clear = Ui.Link("Clear", () => { row.From.Date = null; row.To.Date = null; }, bold: false).Also(l => { l.FontSize = 13; l.VerticalAlignment = VerticalAlignment.Center; });
        line.Children.Add(Ui.Muted("Service dates", 13).Also(t => { t.VerticalAlignment = VerticalAlignment.Center; t.Margin = new Thickness(0, 0, 10, 0); }));
        line.Children.Add(row.From);
        line.Children.Add(Ui.Muted("to", 13).Also(t => { t.VerticalAlignment = VerticalAlignment.Center; t.Margin = new Thickness(8, 0, 8, 0); }));
        line.Children.Add(row.To);
        // 2.15 (review round 2, request 5): the whole of the invoice date's month, or the month before.
        line.Children.Add(MonthButton("This Month", row, 0).Margin(12, 0, 0, 0));
        line.Children.Add(MonthButton("Last Month", row, 1).Margin(8, 0, 0, 0));
        line.Children.Add(clear.Also(l => l.Margin = new Thickness(12, 0, 0, 0)));
        return line;
    }

    private Button MonthButton(string text, Row row, int monthsBack)
    {
        var b = Ui.Button(text, "Btn.OutlineSecondary", null, () =>
        {
            var (start, end) = ServiceMonth.Month(AnchorDate, monthsBack);
            row.From!.Date = start;
            row.To!.Date = end;
        }, small: true, tooltip: monthsBack == 0 ? "The whole month of the invoice date" : "The whole month before the invoice date");
        b.VerticalAlignment = VerticalAlignment.Center;
        System.Windows.Automation.AutomationProperties.SetName(b, text);
        return b;
    }

    // ------------------------------------------------------------------ 2.15: service items by typing

    /// <summary>
    /// Type-to-pick on a row's description: a list of matching items opens under the box while the
    /// user types (Down / Enter / click picks, Esc closes), and a description that is exactly an
    /// item's name fills in the price (only when blank or 0) and the item's dates (only when none).
    /// That fill is taken back if the description then changes and the values were not touched.
    /// </summary>
    private void WireItems(Row row, FrameworkElement? datesLine)
    {
        var desc = row.Description;
        var list = new ListBox { MaxHeight = 260, MinWidth = 320, FontSize = 13.6, Focusable = false, BorderThickness = new Thickness(0) };
        var popup = new System.Windows.Controls.Primitives.Popup
        {
            PlacementTarget = desc, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom, StaysOpen = false,
            AllowsTransparency = true,
            Child = new Border { Child = list, BorderThickness = new Thickness(1), Padding = new Thickness(4) }
                .WithResource(Border.BackgroundProperty, "Surface").WithResource(Border.BorderBrushProperty, "Border")
                .WithResource(Border.CornerRadiusProperty, "RadiusSmall"),
        };
        // No theme style covers ListBox: without these the list is white in Dark and Terminal (as RecordPicker).
        list.SetResourceReference(Control.BackgroundProperty, "Surface");
        list.SetResourceReference(Control.ForegroundProperty, "Text");
        System.Windows.Automation.AutomationProperties.SetName(list, "Matching items");
        List<LineItemChoice> shown = new();
        bool picking = false;

        void Pick(LineItemChoice c)
        {
            popup.IsOpen = false;
            picking = true;
            row.Auto = null;
            desc.Text = c.Description;
            // A price already on the line stays (Fable review): picking only fills what is blank.
            bool priceBlank = row.UnitPrice.Text.Trim() is "" || (double.TryParse(row.UnitPrice.Text, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var v) && v == 0);
            if (priceBlank) row.UnitPrice.Text = c.Price;
            if (row.From?.Date is null && row.To?.Date is null) FillDates(row, c, datesLine);
            picking = false;
            desc.CaretIndex = desc.Text.Length;
            Touched();
        }

        list.PreviewMouseLeftButtonDown += (_, e) =>
        {
            if ((e.OriginalSource as DependencyObject) is { } src && ItemsControl.ContainerFromElement(list, src) is ListBoxItem li
                && list.ItemContainerGenerator.IndexFromContainer(li) is var i and >= 0 && i < shown.Count)
            {
                e.Handled = true;
                Pick(shown[i]);
            }
        };
        desc.PreviewKeyDown += (_, e) =>
        {
            if (!popup.IsOpen) return;
            switch (e.Key)
            {
                case System.Windows.Input.Key.Down:
                    list.SelectedIndex = Math.Min(shown.Count - 1, list.SelectedIndex + 1); list.ScrollIntoView(list.SelectedItem); e.Handled = true; break;
                case System.Windows.Input.Key.Up:
                    list.SelectedIndex = Math.Max(0, list.SelectedIndex - 1); list.ScrollIntoView(list.SelectedItem); e.Handled = true; break;
                case System.Windows.Input.Key.Enter or System.Windows.Input.Key.Tab when list.SelectedIndex >= 0:
                    Pick(shown[list.SelectedIndex]); e.Handled = e.Key == System.Windows.Input.Key.Enter; break;
                case System.Windows.Input.Key.Escape:
                    popup.IsOpen = false; e.Handled = true; break;
            }
        };
        desc.LostKeyboardFocus += (_, _) => { if (!popup.IsKeyboardFocusWithin) popup.IsOpen = false; };

        desc.TextChanged += (_, _) =>
        {
            if (_suppress || picking || Items is not { Count: > 0 } items) return;
            string text = desc.Text.Trim();
            // Typing on past the item's name ("Hosting - January") keeps the fill as the user's own.
            if (row.Auto is { } kept && text.Length > kept.Description.Length && text.StartsWith(kept.Description, StringComparison.OrdinalIgnoreCase))
                row.Auto = null;
            // Take back an earlier exact-name fill once the description has moved on (edited or shortened).
            if (row.Auto is { } auto && !string.Equals(text, auto.Description, StringComparison.OrdinalIgnoreCase))
            {
                if (row.UnitPrice.Text == auto.Price) row.UnitPrice.Text = "";
                if (row.From is not null && row.To is not null && row.From.Date == auto.Start && row.To.Date == auto.End && auto.Start is not null)
                { row.From.Date = null; row.To.Date = null; }
                row.Auto = null;
            }
            if (row.Auto is null && items.FirstOrDefault(i => string.Equals(i.Description.Trim(), text, StringComparison.OrdinalIgnoreCase)) is { } exact)
            {
                bool priceBlank = row.UnitPrice.Text.Trim() is "" || (double.TryParse(row.UnitPrice.Text, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var v) && v == 0);
                bool datesBlank = row.From?.Date is null && row.To?.Date is null;
                string price = priceBlank ? exact.Price : row.UnitPrice.Text;
                if (priceBlank) row.UnitPrice.Text = exact.Price;
                var filled = datesBlank ? FillDates(row, exact, datesLine) : null;
                if (priceBlank || filled is not null)
                    row.Auto = (text, priceBlank ? exact.Price : "\0", filled?.Start, filled?.End);
            }
            // The list: only while the user is typing in this box.
            if (!desc.IsKeyboardFocusWithin || text.Length == 0) { popup.IsOpen = false; return; }
            shown = items.Where(i => i.Description.Contains(text, StringComparison.OrdinalIgnoreCase))
                .OrderBy(i => i.Description.StartsWith(text, StringComparison.OrdinalIgnoreCase) ? 0 : 1)
                .ThenBy(i => i.Description, StringComparer.OrdinalIgnoreCase)
                .Take(8).ToList();
            if (shown.Count == 0 || (shown.Count == 1 && string.Equals(shown[0].Description, text, StringComparison.OrdinalIgnoreCase)))
            { popup.IsOpen = false; return; }
            list.ItemsSource = shown.Select(i => $"{i.Description} \u2014 ${i.Price}").ToList();
            // Nothing is preselected (Fable review): Tab and Enter pick only after Down / Up or a click,
            // so tabbing out of a retyped description never swaps it for an item.
            list.SelectedIndex = -1;
            popup.MinWidth = desc.ActualWidth;
            popup.IsOpen = true;
        };
    }

    /// <summary>Sets an item's default dates on a row that has none; returns them, or null if nothing was set.</summary>
    private (DateOnly Start, DateOnly End)? FillDates(Row row, LineItemChoice item, FrameworkElement? datesLine)
    {
        if (_dates == LineDates.Period)
        {
            if (row.Period is { IsChecked: false } && item.ServiceDates == ServiceMonth.Current)
            {
                row.Period.IsChecked = true;
                if (datesLine is not null) datesLine.Visibility = Visibility.Visible;
            }
            return null;
        }
        if (row.From is null || row.To is null || row.From.Date is not null || row.To.Date is not null) return null;
        if (ServiceMonth.Range(item.ServiceDates, AnchorDate) is not { } r) return null;
        row.From.Date = r.Start;
        row.To.Date = r.End;
        if (datesLine is not null) datesLine.Visibility = Visibility.Visible;
        return r;
    }

    private void Touched()
    {
        if (_suppress) return;
        IsDirty = true;
        Refresh();
    }

    private static TextBlock Head(string text, HorizontalAlignment align = HorizontalAlignment.Left) =>
        new() { Text = text.ToUpperInvariant(), Style = Ui.Style("TableHeaderText"), HorizontalAlignment = align };

    private Grid RowGrid(UIElement desc, UIElement qty, UIElement unit, UIElement action, bool totalSpansQty = false)
    {
        var g = new Grid();
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star), MinWidth = 260 });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(104) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(142) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(_dates == LineDates.None ? 56 : 92) });
        var cells = new[] { desc, qty, unit, action };
        for (int i = 0; i < 4; i++)
        {
            var b = new Border { Padding = new Thickness(i == 0 ? 16 : 8, 8, i == 3 ? 12 : 8, 8), Child = cells[i] };
            if (cells[i] is FrameworkElement fe) fe.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(b, i);
            g.Children.Add(b);
        }
        return g;
    }
}
