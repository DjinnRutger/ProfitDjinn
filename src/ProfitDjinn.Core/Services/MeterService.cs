using Dapper;
using Microsoft.Data.Sqlite;
using ProfitDjinn.Core.Data;
using ProfitDjinn.Core.Model;
using ProfitDjinn.Core.Rules;

namespace ProfitDjinn.Core.Services;

/// <summary>2.14. What the meter form submits. Description and price may come from a service item.</summary>
public sealed record MeterDraft(
    long? CustomerId,
    long? ServiceItemId,
    string Description,
    double? DefaultQuantity,
    double? DefaultUnitPrice,
    string Bills,
    bool IsActive);

/// <summary>2.14. One month's values for a meter. A null field means "use the default". A total overrides quantity x price.</summary>
public sealed record MeterMonthDraft(double? Quantity, double? UnitPrice, double? Total);

/// <summary>
/// 2.14. Meters: usage-based charges per customer, billed by metered lines on recurring invoices.
///
/// The rules:
/// - A month with no row in meter_periods uses the meter's defaults, so every new month starts
///   at the defaults without anyone resetting it. Overrides are kept for that month only.
/// - When a month is billed its values are copied onto its row with the invoice
///   (<see cref="ClaimForInvoice"/>), so changing the meter later never changes an invoice. A
///   billed month cannot be edited. The row is unique per meter and month: never billed twice.
/// - An invoice waiting for approval holds its months (<c>pending_id</c>); they can still be edited,
///   and the waiting invoice follows the edits until it is approved.
/// - Deleting the invoice, or cancelling the waiting one, frees the month again (nothing re-bills
///   it on its own: the schedule's date stays used, as for any deleted invoice).
/// </summary>
public sealed class MeterService
{
    private readonly Database _db;
    private readonly SettingsService? _settings;
    private readonly Func<DateOnly> _today;

    public MeterService(Database db, SettingsService? settings, Func<DateOnly> today)
    {
        _db = db;
        _settings = settings;
        _today = today;
    }

    /// <summary>Settings > Features. Off hides the Meters page; metered lines already on schedules keep billing.</summary>
    public bool Enabled => _settings?.GetBool(SettingKeys.MetersEnabled) ?? false;

    public string ThisMonth => MeterMonth.Of(_today());

    // ------------------------------------------------------------------ reading

    /// <summary>Meters, by customer name then description. Inactive ones included unless asked not to.</summary>
    public IReadOnlyList<CustomerMeter> List(long? customerId = null, bool includeInactive = true) => _db.Run(db =>
        LoadMeters(db, null, customerId is null ? "1=1" : "customer_id = @customerId", new { customerId })
            .Where(m => includeInactive || m.IsActive).ToList());

    public CustomerMeter Get(long id) =>
        _db.Run(db => LoadMeters(db, null, "id = @id", new { id }).SingleOrDefault()) ?? throw NotFound();

    /// <summary>Every meter's values for one month (the Meters page), optionally for one customer.</summary>
    public IReadOnlyList<MeterValue> Month(string period, long? customerId = null)
    {
        RequirePeriod(period);
        return _db.Run(db =>
        {
            var meters = LoadMeters(db, null, customerId is null ? "1=1" : "customer_id = @customerId", new { customerId });
            if (meters.Count == 0) return new List<MeterValue>();
            var ids = meters.Select(m => m.Id).ToList();
            var rows = db.Query<MeterPeriodRow>("SELECT * FROM meter_periods WHERE period = @period AND meter_id IN @ids", new { period, ids })
                .ToDictionary(r => r.MeterId);
            var numbers = Numbers(db, null, rows.Values);
            return meters.Select(m => ValueOf(m, period, rows.GetValueOrDefault(m.Id), numbers)).ToList();
        });
    }

    public MeterValue Value(long meterId, string period)
    {
        RequirePeriod(period);
        return _db.Run(db => ValueIn(db, null, meterId, period)) ?? throw NotFound();
    }

    /// <summary>The months that have something recorded (values typed, waiting or billed), newest first.</summary>
    public IReadOnlyList<MeterValue> History(long meterId) => _db.Run(db =>
    {
        var m = LoadMeters(db, null, "id = @meterId", new { meterId }).SingleOrDefault() ?? throw NotFound();
        var rows = db.Query<MeterPeriodRow>("SELECT * FROM meter_periods WHERE meter_id = @meterId ORDER BY period DESC", new { meterId }).ToList();
        var numbers = Numbers(db, null, rows);
        return rows.Select(r => ValueOf(m, r.Period, r, numbers)).ToList();
    });

    /// <summary>The recurring invoice that bills this meter, if one does.</summary>
    public long? ScheduleId(long meterId) => _db.Run(db =>
        db.ExecuteScalar<long?>("SELECT recurring_id FROM recurring_invoice_lines WHERE meter_id = @meterId ORDER BY recurring_id LIMIT 1", new { meterId }));

    // ------------------------------------------------------------------ writing

    public Created Create(MeterDraft draft)
    {
        var d = Validate(draft, current: null);
        long id = _db.Run(db => db.ExecuteScalar<long>("""
            INSERT INTO customer_meters (customer_id, service_item_id, description, default_quantity, default_unit_price, bills, is_active, created_at)
            VALUES (@CustomerId, @ServiceItemId, @Description, @DefaultQuantity, @DefaultUnitPrice, @Bills, @IsActive, @now);
            SELECT last_insert_rowid();
            """, new { d.CustomerId, d.ServiceItemId, d.Description, d.DefaultQuantity, d.DefaultUnitPrice, d.Bills, d.IsActive, now = SqlFormat.NowUtc() }));
        return new Created(id, Notice.Success($"Meter '{d.Description}' added for {CustomerName(d.CustomerId!.Value)}."));
    }

    /// <summary>Changes the meter. New defaults apply to every month not yet billed that has no value of its own.</summary>
    public Notice Update(long id, MeterDraft draft)
    {
        var current = Get(id);
        var d = Validate(draft, current);
        _db.Run(db => db.Execute("""
            UPDATE customer_meters SET customer_id = @CustomerId, service_item_id = @ServiceItemId, description = @Description,
                default_quantity = @DefaultQuantity, default_unit_price = @DefaultUnitPrice, bills = @Bills, is_active = @IsActive
            WHERE id = @id
            """, new { d.CustomerId, d.ServiceItemId, d.Description, d.DefaultQuantity, d.DefaultUnitPrice, d.Bills, d.IsActive, id }));
        return Notice.Success($"Meter '{d.Description}' saved.");
    }

    public Notice ToggleActive(long id)
    {
        var m = Get(id);
        _db.Run(db => db.Execute("UPDATE customer_meters SET is_active = @on WHERE id = @id", new { on = !m.IsActive, id }));
        return Notice.Info(m.IsActive
            ? $"Meter '{m.Description}' turned off. Recurring invoices leave it out until you turn it back on."
            : $"Meter '{m.Description}' turned back on.");
    }

    /// <summary>Deletes a meter that has never been billed and is on no recurring invoice. Otherwise turn it off instead.</summary>
    public Notice Delete(long id) => _db.InTransaction((db, tx) =>
    {
        var m = LoadMeters(db, tx, "id = @id", new { id }).SingleOrDefault() ?? throw NotFound();
        if (db.ExecuteScalar<bool>("SELECT EXISTS (SELECT 1 FROM recurring_invoice_lines WHERE meter_id = @id)", new { id }, tx))
            throw new UserFacingException($"'{m.Description}' is on a recurring invoice. Remove that line from the recurring invoice first, or turn the meter off.");
        if (db.ExecuteScalar<bool>("SELECT EXISTS (SELECT 1 FROM meter_periods WHERE meter_id = @id AND (invoice_id IS NOT NULL OR pending_id IS NOT NULL))", new { id }, tx))
            throw new UserFacingException($"'{m.Description}' has been billed, so its history is kept. Turn the meter off instead.");
        if (db.ExecuteScalar<bool>("SELECT EXISTS (SELECT 1 FROM pending_invoice_lines WHERE meter_id = @id)", new { id }, tx))
            throw new UserFacingException($"'{m.Description}' is on an invoice waiting for approval. Approve or cancel it first, or turn the meter off.");
        db.Execute("DELETE FROM meter_periods WHERE meter_id = @id", new { id }, tx);
        db.Execute("DELETE FROM customer_meters WHERE id = @id", new { id }, tx);
        return Notice.Warning($"Meter '{m.Description}' deleted.");
    });

    /// <summary>
    /// Sets one month's values without touching the defaults. Refused once the month is billed.
    /// While an invoice waiting for approval holds the month, it follows the new values.
    /// </summary>
    public Notice SetMonth(long meterId, string period, MeterMonthDraft values)
    {
        RequirePeriod(period);
        var checks = new Checks();
        if (values.Quantity is < 0) checks.Add("quantity", "Enter 0 or more.");
        if (values.UnitPrice is < 0) checks.Add("unit_price", "Enter 0 or more.");
        else if (values.UnitPrice is { } up && !FourPlaces(up)) checks.Add("unit_price", TooFine);
        if (values.Total is < 0) checks.Add("total", "Enter 0 or more.");
        checks.ThrowIfAny();
        return _db.InTransaction((db, tx) =>
        {
            var v = ValueIn(db, tx, meterId, period) ?? throw NotFound();
            RequireNotBilled(v);
            double? total = values.Total is { } t ? PyMath.Round(t, 2) : null;
            if (values.Quantity is null && values.UnitPrice is null && total is null)
            {
                ClearOverrides(db, tx, meterId, period);
                return Notice.Info($"{v.Meter.Description} for {MeterMonth.Label(period)} is back to its default.");
            }
            EnsureRow(db, tx, meterId, period);
            db.Execute("UPDATE meter_periods SET quantity = @Quantity, unit_price = @UnitPrice, total = @total WHERE meter_id = @meterId AND period = @period",
                new { values.Quantity, values.UnitPrice, total, meterId, period }, tx);
            var after = ValueIn(db, tx, meterId, period)!;
            string waiting = after.Waiting ? " The invoice waiting for approval now shows it." : "";
            return Notice.Success($"{v.Meter.Description} for {MeterMonth.Label(period)} set to ${Fmt.F2(after.Amount)}.{waiting}");
        });
    }

    /// <summary>Puts a month back to the meter's defaults.</summary>
    public Notice ResetMonth(long meterId, string period)
    {
        RequirePeriod(period);
        return _db.InTransaction((db, tx) =>
        {
            var v = ValueIn(db, tx, meterId, period) ?? throw NotFound();
            RequireNotBilled(v);
            ClearOverrides(db, tx, meterId, period);
            return Notice.Info($"{v.Meter.Description} for {MeterMonth.Label(period)} is back to its default.");
        });
    }

    // ------------------------------------------------------------------ used by recurring invoices (in their transaction)

    /// <summary>A meter's values for a month, or null when the meter no longer exists.</summary>
    internal static MeterValue? ValueIn(SqliteConnection db, SqliteTransaction? tx, long meterId, string period)
    {
        var m = LoadMeters(db, tx, "id = @meterId", new { meterId }).SingleOrDefault();
        if (m is null) return null;
        var row = db.QuerySingleOrDefault<MeterPeriodRow>("SELECT * FROM meter_periods WHERE meter_id = @meterId AND period = @period", new { meterId, period }, tx);
        return ValueOf(m, period, row, Numbers(db, tx, row is null ? Array.Empty<MeterPeriodRow>() : new[] { row }));
    }

    /// <summary>An invoice waiting for approval takes the month. False when it is already billed or held by another.</summary>
    internal static bool ClaimForPending(SqliteConnection db, SqliteTransaction tx, long meterId, string period, long pendingId)
    {
        EnsureRow(db, tx, meterId, period);
        return db.Execute("""
            UPDATE meter_periods SET pending_id = @pendingId
            WHERE meter_id = @meterId AND period = @period AND invoice_id IS NULL AND (pending_id IS NULL OR pending_id = @pendingId)
            """, new { pendingId, meterId, period }, tx) == 1;
    }

    /// <summary>
    /// Records the month as billed on the invoice, with the values billed. False when it is already
    /// billed, or held by a waiting invoice other than <paramref name="pendingId"/>.
    /// </summary>
    internal static bool ClaimForInvoice(SqliteConnection db, SqliteTransaction tx, long meterId, string period, long invoiceId,
        double quantity, double amount, long? pendingId = null)
    {
        EnsureRow(db, tx, meterId, period);
        return db.Execute("""
            UPDATE meter_periods SET invoice_id = @invoiceId, pending_id = NULL, billed_quantity = @quantity, billed_amount = @amount, billed_at = @now
            WHERE meter_id = @meterId AND period = @period AND invoice_id IS NULL AND (pending_id IS NULL OR pending_id = @pendingId)
            """, new { invoiceId, quantity, amount = PyMath.Round(amount, 2), now = SqlFormat.NowUtc(), meterId, period, pendingId }, tx) == 1;
    }

    /// <summary>Waiting invoices matching <paramref name="pendingWhere"/> (on pending_invoices) let go of their months.</summary>
    internal static void ReleasePending(SqliteConnection db, SqliteTransaction tx, string pendingWhere, object args) =>
        db.Execute($"UPDATE meter_periods SET pending_id = NULL WHERE pending_id IN (SELECT id FROM pending_invoices WHERE {pendingWhere})", args, tx);

    /// <summary>One waiting invoice lets go of one month (its line was removed in the queue).</summary>
    internal static void ReleaseMonth(SqliteConnection db, SqliteTransaction tx, long meterId, string period, long pendingId) =>
        db.Execute("UPDATE meter_periods SET pending_id = NULL WHERE meter_id = @meterId AND period = @period AND pending_id = @pendingId",
            new { meterId, period, pendingId }, tx);

    /// <summary>Invoices being deleted free the months they billed. Ids are reused by SQLite, so the link must go.</summary>
    internal static void ForgetInvoices(SqliteConnection db, SqliteTransaction tx, string invoiceWhere, object args) =>
        db.Execute($"""
            UPDATE meter_periods SET invoice_id = NULL, billed_quantity = NULL, billed_amount = NULL, billed_at = NULL
            WHERE invoice_id IN (SELECT id FROM invoices WHERE {invoiceWhere})
            """, args, tx);

    /// <summary>A deleted customer's meters and their months go with them.</summary>
    internal static void DeleteForCustomer(SqliteConnection db, SqliteTransaction tx, long customerId)
    {
        db.Execute("DELETE FROM meter_periods WHERE meter_id IN (SELECT id FROM customer_meters WHERE customer_id = @customerId)", new { customerId }, tx);
        db.Execute("DELETE FROM customer_meters WHERE customer_id = @customerId", new { customerId }, tx);
    }

    /// <summary>A deleted service item: meters made from it keep their own description and price.</summary>
    internal static void ForgetItem(SqliteConnection db, long itemId) =>
        db.Execute("UPDATE customer_meters SET service_item_id = NULL WHERE service_item_id = @itemId", new { itemId });

    internal static List<CustomerMeter> LoadMeters(SqliteConnection db, SqliteTransaction? tx, string where, object args)
    {
        var all = db.Query<CustomerMeter>($"SELECT * FROM customer_meters WHERE {where}", args, tx).ToList();
        if (all.Count == 0) return all;
        var customerIds = all.Select(m => m.CustomerId).Distinct().ToList();
        var customers = db.Query<Customer>("SELECT * FROM customers WHERE id IN @customerIds", new { customerIds }, tx).ToDictionary(c => c.Id);
        foreach (var m in all) m.Customer = customers.GetValueOrDefault(m.CustomerId);
        return all
            .OrderBy(m => m.Customer?.Name ?? "", StringComparer.OrdinalIgnoreCase)
            .ThenBy(m => m.Description, StringComparer.OrdinalIgnoreCase)
            .ThenBy(m => m.Id)
            .ToList();
    }

    // ------------------------------------------------------------------ helpers

    /// <summary>
    /// Meter prices are kept to 4 decimal places: the forms print them that way (MeterUi.PriceText),
    /// so a finer price would be rounded the next time the form is saved.
    /// </summary>
    private static bool FourPlaces(double p) => Math.Abs(p - PyMath.Round(p, 4)) < 1e-9;
    private const string TooFine = "Use at most 4 decimal places, e.g. 0.0035.";

    private static MeterValue ValueOf(CustomerMeter m, string period, MeterPeriodRow? row, IReadOnlyDictionary<long, string> numbers)
    {
        string? number = row?.InvoiceId is { } inv ? numbers.GetValueOrDefault(inv) : null;
        if (row is { InvoiceId: not null, BilledAmount: { } billed })
        {
            double bq = row.BilledQuantity ?? 0;
            return new MeterValue(m, period, bq, billed, Changed: false, row.InvoiceId, number, null)
            {
                UnitPrice = bq != 0 ? billed / bq : row.UnitPrice ?? m.DefaultUnitPrice,
            };
        }
        double qty = row?.Quantity ?? m.DefaultQuantity;
        double price = row?.UnitPrice ?? m.DefaultUnitPrice;
        double amount = row?.Total ?? PyMath.Round(qty * price, 2);
        // A set total with no quantity bills as 1 x the total: an invoice line of quantity 0 would
        // come back from any line form as $0.
        if (row?.Total is not null && qty == 0) qty = 1;
        bool changed = row is not null && (row.Quantity is not null || row.UnitPrice is not null || row.Total is not null);
        return new MeterValue(m, period, qty, amount, changed, row?.InvoiceId, number, row?.PendingId)
        {
            SetQuantity = row?.Quantity, SetUnitPrice = row?.UnitPrice, SetTotal = row?.Total,
            // The price itself, not amount / quantity: a month at quantity 0 still shows its rate.
            UnitPrice = row?.Total is { } total && qty != 0 ? total / qty : price,
        };
    }

    private static Dictionary<long, string> Numbers(SqliteConnection db, SqliteTransaction? tx, IEnumerable<MeterPeriodRow> rows)
    {
        var ids = rows.Where(r => r.InvoiceId is not null).Select(r => r.InvoiceId!.Value).Distinct().ToList();
        if (ids.Count == 0) return new Dictionary<long, string>();
        return db.Query<(long Id, string Number)>("SELECT id, invoice_number FROM invoices WHERE id IN @ids", new { ids }, tx)
            .ToDictionary(r => r.Id, r => r.Number);
    }

    private static void EnsureRow(SqliteConnection db, SqliteTransaction tx, long meterId, string period) =>
        db.Execute("""
            INSERT INTO meter_periods (meter_id, period)
            SELECT @meterId, @period WHERE NOT EXISTS (SELECT 1 FROM meter_periods WHERE meter_id = @meterId AND period = @period)
            """, new { meterId, period }, tx);

    /// <summary>Drops the month's overrides; the row stays only while something still points at it.</summary>
    private static void ClearOverrides(SqliteConnection db, SqliteTransaction tx, long meterId, string period)
    {
        db.Execute("UPDATE meter_periods SET quantity = NULL, unit_price = NULL, total = NULL WHERE meter_id = @meterId AND period = @period", new { meterId, period }, tx);
        db.Execute("DELETE FROM meter_periods WHERE meter_id = @meterId AND period = @period AND invoice_id IS NULL AND pending_id IS NULL", new { meterId, period }, tx);
    }

    private static void RequireNotBilled(MeterValue v)
    {
        if (v.Billed)
            throw new UserFacingException($"{v.Meter.Description} for {MeterMonth.Label(v.Period)} was billed on {(v.InvoiceNumber is { } n ? "invoice " + n : "an invoice")}, so it can't change. Edit that invoice instead.");
    }

    private static void RequirePeriod(string period)
    {
        if (!MeterMonth.IsValid(period)) throw new UserFacingException("That month is not valid.");
    }

    private MeterDraft Validate(MeterDraft d, CustomerMeter? current)
    {
        var checks = new Checks();
        string description = (d.Description ?? "").Trim();
        if (d.CustomerId is not { } cid) checks.Add("customer", Checks.Required);
        else
        {
            bool? active = _db.Run(db => db.ExecuteScalar<bool?>("SELECT is_active FROM customers WHERE id = @cid", new { cid }));
            if (active is null) checks.Add("customer", "That customer no longer exists. Choose another.");
            else if (active == false && current?.CustomerId != cid) checks.Add("customer", "That customer is inactive. Make them active again, or choose another.");
            else if (current is not null && current.CustomerId != cid && _db.Run(db => db.ExecuteScalar<bool>("""
                SELECT EXISTS (SELECT 1 FROM meter_periods WHERE meter_id = @Id AND (invoice_id IS NOT NULL OR pending_id IS NOT NULL))
                    OR EXISTS (SELECT 1 FROM recurring_invoice_lines WHERE meter_id = @Id)
                """, new { current.Id })))
                checks.Add("customer", "This meter has been billed or is on a recurring invoice, so it stays with its customer. Add a new meter for the other customer.");
        }
        checks.RequireText("description", description, 500);
        if (d.DefaultQuantity is < 0) checks.Add("default_quantity", "Enter 0 or more.");
        if (d.DefaultUnitPrice is < 0) checks.Add("default_unit_price", "Enter 0 or more.");
        else if (d.DefaultUnitPrice is { } up && !FourPlaces(up)) checks.Add("default_unit_price", TooFine);
        if (!MeterBills.IsValid(d.Bills)) checks.Add("bills", "Choose the current month or the previous month.");
        if (d.ServiceItemId is { } item && !_db.Run(db => db.ExecuteScalar<bool>("SELECT EXISTS (SELECT 1 FROM service_items WHERE id = @item)", new { item })))
            checks.Add("item", "That service item no longer exists. Choose another.");
        checks.ThrowIfAny();
        return d with { Description = description, DefaultQuantity = d.DefaultQuantity ?? 0, DefaultUnitPrice = d.DefaultUnitPrice ?? 0 };
    }

    private string CustomerName(long id) =>
        _db.Run(db => db.ExecuteScalar<string?>("SELECT name FROM customers WHERE id = @id", new { id })) ?? "this customer";

    private static UserFacingException NotFound() => new("That meter no longer exists. It may have been deleted.");
}
