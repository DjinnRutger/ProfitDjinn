using System.Globalization;
using Dapper;
using Microsoft.Data.Sqlite;
using ProfitDjinn.Core.Data;
using ProfitDjinn.Core.Model;
using ProfitDjinn.Core.Rules;

namespace ProfitDjinn.Core.Services;

/// <summary>What the recurring invoice form submits.</summary>
public sealed record RecurringInvoiceDraft(
    long? CustomerId,
    string Interval,
    DateOnly? StartDate,
    int? DayOfMonth,
    DateOnly? EndDate,
    string Notes,
    string Term1,
    string Term2,
    bool IsActive,
    IReadOnlyList<InvoiceLineDraft> Lines,
    bool RequireApproval = false);

/// <summary>2.13. A pending invoice made by a run, for the start-up notice.</summary>
public sealed record PendingCreated(long PendingId, long RecurringId, string CustomerName, DateOnly Date, double Total)
{
    /// <summary>2.14. Metered lines left off (their month was already billed).</summary>
    public IReadOnlyList<string> Remarks { get; init; } = Array.Empty<string>();
}

/// <summary>2.13. What the Pending Approval edit form submits.</summary>
public sealed record PendingInvoiceDraft(DateOnly? InvoiceDate, string Notes, string Term1, string Term2, IReadOnlyList<InvoiceLineDraft> Lines);

/// <summary>One invoice created from a schedule.</summary>
public sealed record IssuedInvoice(long InvoiceId, long RecurringId, string InvoiceNumber, string CustomerName, DateOnly Date, double Total)
{
    /// <summary>2.14. Metered lines left off (their month was already billed).</summary>
    public IReadOnlyList<string> Remarks { get; init; } = Array.Empty<string>();
}

/// <summary>The next invoice a schedule will create.</summary>
public sealed record UpcomingInvoice(RecurringInvoice Schedule, DateOnly Date)
{
    /// <summary>What it will bill. 2.14: metered lines at that month's meter values, $0 ones left out.</summary>
    public double Total { get; init; } = Schedule.Total;
}

/// <summary>
/// 2.6. Recurring revenue from the active schedules: what they bill per month on average
/// (a yearly invoice counts a twelfth), the same per year, and how many clients they cover.
/// </summary>
public sealed record RecurringRevenue(double Monthly, double Yearly, int ActiveClients, int Schedules);

/// <summary>What a generation run did: the invoices made, and schedules held back with the reason.
/// 2.13: <see cref="Pending"/> lists the ones put in the approval queue instead; they are not
/// invoices, so nothing that acts on <see cref="Created"/> (sending with Stripe) ever sees them.</summary>
public sealed record RecurringInvoiceRun(IReadOnlyList<IssuedInvoice> Created, IReadOnlyList<string> Problems)
{
    public IReadOnlyList<PendingCreated> Pending { get; init; } = Array.Empty<PendingCreated>();

    /// <summary>2.14. Not problems, but worth saying: a date with nothing to bill, a metered line left off.</summary>
    public IReadOnlyList<string> Remarks { get; init; } = Array.Empty<string>();
}

/// <summary>
/// 2.4. Recurring invoices: a schedule per customer that creates the same invoice every month
/// or year, on its own date, with the next invoice number.
///
/// The rules that keep it from ever invoicing a date twice, the same as recurring expenses:
/// - <c>generated_through</c> is the last date handled. Nothing on or before it is created again,
///   so deleting a generated invoice does not bring it back, and editing never back-fills.
/// - <c>recurring_invoice_runs</c> has one row per schedule and date (unique index), kept even
///   when the invoice is deleted.
/// - Turning a paused schedule back on skips the dates it was paused for.
///
/// <see cref="Issue"/> is the only place a schedule becomes a real invoice. A future billing
/// provider (Stripe) hooks in there, keyed on <see cref="RecurringInvoice.CollectionMethod"/>.
///
/// 2.13: a schedule with <see cref="RecurringInvoice.RequireApproval"/> makes a pending invoice
/// for each date instead (<see cref="DraftIn"/>): the date is used up the same way (run row,
/// generated_through), and <see cref="Approve"/> turns it into the real invoice through the same
/// writer as <see cref="Issue"/>.
/// </summary>
public sealed class RecurringInvoiceService
{
    private readonly Database _db;
    private readonly SettingsService _settings;
    private readonly InvoiceService _invoices;
    private readonly Func<DateOnly> _today;

    public RecurringInvoiceService(Database db, SettingsService settings, InvoiceService invoices, Func<DateOnly> today)
    {
        _db = db;
        _settings = settings;
        _invoices = invoices;
        _today = today;
    }

    // ------------------------------------------------------------------ reading

    public IReadOnlyList<RecurringInvoice> List(long? customerId = null) => _db.Run(db => Load(db, null, customerId));

    public RecurringInvoice Get(long id) => _db.Run(db => Load(db, null, null, id).SingleOrDefault()) ?? throw NotFound();

    /// <summary>
    /// A new schedule's starting values: monthly on the 1st, starting next month, the default
    /// terms. Not today: a first date of today would create an invoice the moment it is saved.
    /// </summary>
    public RecurringInvoiceDraft NewDraft(long? customerId = null)
    {
        var today = _today();
        var first = new DateOnly(today.Year, today.Month, 1).AddMonths(1);
        return new(customerId, BillingInterval.Month, first, 1, null, "",
            _settings.Get(SettingKeys.InvoiceTerm1, "Payment Terms: Due within 30 days"),
            _settings.Get(SettingKeys.InvoiceTerm2),
            true, Array.Empty<InvoiceLineDraft>(), RequireApproval: false);
    }

    /// <summary>
    /// The next invoice of every active schedule, soonest first. With <paramref name="through"/>,
    /// only those on or before it.
    /// </summary>
    public IReadOnlyList<UpcomingInvoice> Upcoming(DateOnly? through = null) => _db.Run(db => Load(db, null, null)
        .Where(t => t.IsActive && t.NextDate is { } d && (through is null || d <= through))
        .Select(t => new UpcomingInvoice(t, t.NextDate!.Value)
        {
            Total = t.Lines.Any(l => l.IsMetered)
                ? PyMath.Sum(Build(t, t.NextDate!.Value, Meters(db, null)).Where(Bills), b => b.Line.Amount)
                : t.Total,
        })
        .OrderBy(u => u.Date).ThenBy(u => u.Schedule.Customer?.Name, StringComparer.OrdinalIgnoreCase)
        .ToList());

    /// <summary>
    /// For the dashboard: every invoice the active schedules will create from now through
    /// <paramref name="days"/> days ahead (a schedule can fall twice), and their total.
    /// </summary>
    public (int Count, double Total) DueWithin(int days = 30)
    {
        var through = _today().AddDays(days);
        var amounts = new List<double>();
        foreach (var t in List().Where(t => t.IsActive))
        {
            DateOnly from = t.GeneratedThrough is { } g ? g.AddDays(1) : t.StartDate;
            foreach (var _ in t.Schedule.Occurrences(from, through)) amounts.Add(t.Total);
        }
        return (amounts.Count, PyMath.Sum(amounts, a => a));
    }

    /// <summary>
    /// 2.6. Monthly and yearly recurring revenue (MRR, ARR) from schedules that are on and still
    /// have invoices to come. Read only: nothing here creates or changes an invoice. One-time
    /// invoices are never counted.
    /// </summary>
    public RecurringRevenue Revenue()
    {
        var live = List().Where(t => t.IsActive && t.NextDate is not null).ToList();
        double monthly = PyMath.Sum(live, t => t.Total / ((t.Interval == BillingInterval.Year ? 12 : 1) * Math.Max(1, t.IntervalCount)));
        double mrr = PyMath.Round(monthly, 2);
        return new RecurringRevenue(mrr, PyMath.Round(monthly * 12, 2), live.Select(t => t.CustomerId).Distinct().Count(), live.Count);
    }

    /// <summary>
    /// How many past invoices saving this draft would create now. A new schedule counts every
    /// date from the start through today; an edited one only dates after what it already made.
    /// </summary>
    public int PreviewCount(RecurringInvoiceDraft draft, long? id = null)
    {
        var current = id is { } i ? Get(i) : null;
        var c = Validate(draft, current);
        if (!c.IsActive) return 0;
        var t = ToSchedule(c);
        DateOnly from = current?.GeneratedThrough is { } g ? g.AddDays(1) : t.StartDate;
        return t.Schedule.Occurrences(from, _today()).Count();
    }

    /// <summary>
    /// The invoice the schedule will create on <paramref name="date"/>, built in memory and not
    /// saved: placeholders filled, and the number it would get if it were created now.
    /// </summary>
    public Invoice Preview(long id, DateOnly date) => _db.Run(db =>
    {
        var t = Load(db, null, null, id).SingleOrDefault() ?? throw NotFound();
        RequireNext(t, date);
        var invoice = ToInvoice(t, date, _invoices.NextNumber(db, null), Build(t, date, Meters(db, null)).Where(Bills).Select(b => b.Line));
        invoice.Customer = Loader.Customer(db, t.CustomerId);
        return invoice;
    });

    // ------------------------------------------------------------------ writing

    public Created Create(RecurringInvoiceDraft draft)
    {
        var c = Validate(draft, current: null);
        long id = _db.InTransaction((db, tx) =>
        {
            long newId = db.ExecuteScalar<long>("""
                INSERT INTO recurring_invoices (customer_id, interval, interval_count, start_date, day_of_month, end_date,
                    notes, term1, term2, collection_method, is_active, generated_through, created_at, require_approval)
                VALUES (@CustomerId, @Interval, 1, @StartDate, @DayOfMonth, @EndDate,
                    @Notes, @Term1, @Term2, @method, @IsActive, NULL, @now, @RequireApproval);
                SELECT last_insert_rowid();
                """, new { c.CustomerId, c.Interval, c.StartDate, c.DayOfMonth, c.EndDate, c.Notes, c.Term1, c.Term2,
                    method = CollectionMethod.SendInvoice, c.IsActive, now = SqlFormat.NowUtc(), c.RequireApproval }, tx);
            SaveLines(db, tx, newId, c.Lines);
            return newId;
        });
        return new Created(id, Notice.Success($"Recurring invoice for {CustomerName(c.CustomerId!.Value)} saved."));
    }

    public Notice Update(long id, RecurringInvoiceDraft draft)
    {
        var current = Get(id);
        var c = Validate(draft, current);
        // Turning it back on here skips the paused dates, as ToggleActive does.
        DateOnly? generated = !current.IsActive && c.IsActive ? Resume(current.GeneratedThrough) : current.GeneratedThrough;
        _db.InTransaction((db, tx) =>
        {
            db.Execute("""
                UPDATE recurring_invoices SET customer_id = @CustomerId, interval = @Interval, start_date = @StartDate,
                    day_of_month = @DayOfMonth, end_date = @EndDate, notes = @Notes, term1 = @Term1, term2 = @Term2,
                    is_active = @IsActive, generated_through = @generated, require_approval = @RequireApproval
                WHERE id = @id
                """, new { c.CustomerId, c.Interval, c.StartDate, c.DayOfMonth, c.EndDate, c.Notes, c.Term1, c.Term2, c.IsActive, generated, c.RequireApproval, id }, tx);
            db.Execute("DELETE FROM recurring_invoice_lines WHERE recurring_id = @id", new { id }, tx);
            SaveLines(db, tx, id, c.Lines);
        });
        return Notice.Success($"Recurring invoice for {CustomerName(c.CustomerId!.Value)} updated.");
    }

    public Notice ToggleActive(long id)
    {
        var t = Get(id);
        DateOnly? generated = t.IsActive ? t.GeneratedThrough : Resume(t.GeneratedThrough);
        _db.Run(db => db.Execute("UPDATE recurring_invoices SET is_active = @active, generated_through = @generated WHERE id = @id",
            new { active = !t.IsActive, generated, id }));
        string who = t.Customer?.Name ?? "this customer";
        return Notice.Info(t.IsActive
            ? $"Recurring invoice for {who} paused. It creates nothing until you turn it back on."
            : $"Recurring invoice for {who} turned back on. Dates while it was paused are skipped.");
    }

    /// <summary>Deletes the schedule. Invoices it already created stay.</summary>
    public Notice Delete(long id) => _db.InTransaction((db, tx) =>
    {
        long customerId = db.ExecuteScalar<long?>("SELECT customer_id FROM recurring_invoices WHERE id = @id", new { id }, tx) ?? throw NotFound();
        int kept = db.ExecuteScalar<int>("SELECT COUNT(*) FROM recurring_invoice_runs WHERE recurring_id = @id AND invoice_id IS NOT NULL", new { id }, tx);
        int waiting = db.ExecuteScalar<int>("SELECT COUNT(*) FROM pending_invoices WHERE recurring_id = @id", new { id }, tx);
        DeleteSchedules(db, tx, "id = @id", new { id });
        string who = db.ExecuteScalar<string?>("SELECT name FROM customers WHERE id = @customerId", new { customerId }, tx) ?? "a deleted customer";
        string text = kept == 0
            ? $"Recurring invoice for {who} deleted."
            : $"Recurring invoice for {who} deleted. {(kept == 1 ? "The invoice it already created is" : $"The {kept} invoices it already created are")} kept.";
        if (waiting > 0) text += $" {(waiting == 1 ? "The invoice" : $"The {waiting} invoices")} waiting for approval {(waiting == 1 ? "was" : "were")} discarded.";
        return Notice.Warning(text);
    });

    /// <summary>
    /// Creates the invoice for <paramref name="date"/>, which must be the schedule's next date.
    /// Used on the date (by <see cref="GenerateDue"/>) and early, when the user issues or prints
    /// an upcoming invoice before its date: it keeps its scheduled date either way, and the
    /// schedule moves on so that date is never created again.
    /// </summary>
    public IssuedInvoice Issue(long id, DateOnly date) => _db.InTransaction((db, tx) =>
    {
        var t = Load(db, tx, null, id).SingleOrDefault() ?? throw NotFound();
        RequireNext(t, date);
        if (t.RequireApproval)
            throw new UserFacingException($"The recurring invoice for {t.Customer?.Name ?? "this customer"} needs approval, so it can't be issued directly. Use Create for Review: it goes to Pending Approval, where you approve it.");
        var remarks = new List<string>();
        var issued = IssueIn(db, tx, t, date, remarks)
            ?? throw new UserFacingException($"Nothing to bill on {Day(date)}: every line is metered, and each comes to $0 or its meter is off. Enter the meter values first, or skip this date.");
        return issued with { Remarks = remarks };
    });

    /// <summary>
    /// 2.13. For a schedule that requires approval: makes the pending invoice for its next date now,
    /// before the date (the early counterpart of <see cref="Issue"/>). It keeps its scheduled date.
    /// </summary>
    public PendingCreated CreateForReview(long id, DateOnly date) => _db.InTransaction((db, tx) =>
    {
        var t = Load(db, tx, null, id).SingleOrDefault() ?? throw NotFound();
        RequireNext(t, date);
        if (!t.RequireApproval)
            throw new UserFacingException("This recurring invoice does not need approval. Issue it instead.");
        var remarks = new List<string>();
        var made = DraftIn(db, tx, t, date, remarks)
            ?? throw new UserFacingException($"Nothing to review for {Day(date)}: every line is metered and its meter is off or already billed.");
        return made with { Remarks = remarks };
    });

    /// <summary>Passes on the schedule's next date without creating an invoice for it.</summary>
    public Notice Skip(long id, DateOnly date) => _db.InTransaction((db, tx) =>
    {
        var t = Load(db, tx, null, id).SingleOrDefault() ?? throw NotFound();
        RequireNext(t, date);
        db.Execute("UPDATE recurring_invoices SET generated_through = @date WHERE id = @id", new { date, id }, tx);
        string next = t.Schedule.FirstFrom(date.AddDays(1)) is { } n ? $" The next one is {Day(n)}." : " That was the last one.";
        return Notice.Info($"Skipped the {Day(date)} invoice for {t.Customer?.Name ?? "this customer"}.{next}");
    });

    /// <summary>
    /// Creates every invoice that has come due, up to today, for each active schedule. Safe to
    /// run any number of times. A schedule whose customer is inactive is held back, and named.
    /// </summary>
    public RecurringInvoiceRun GenerateDue()
    {
        DateOnly today = _today();
        var created = new List<IssuedInvoice>();
        var pending = new List<PendingCreated>();
        var problems = new List<string>();
        var remarks = new List<string>();
        foreach (var t in List().Where(t => t.IsActive))
        {
            DateOnly from = t.GeneratedThrough is { } g ? g.AddDays(1) : t.StartDate;
            DateOnly to = t.EndDate is { } end && end < today ? end : today;
            if (from > to) continue;
            var dates = t.Schedule.Occurrences(from, to).ToList();
            if (dates.Count == 0) continue;
            if (t.Customer is not { IsActive: true })
            {
                problems.Add($"{t.Customer?.Name ?? "A deleted customer"} is inactive, so its recurring invoice was not created. Make the customer active, or pause the schedule.");
                continue;
            }
            // Collected per schedule and kept only if its transaction commits.
            var made = new List<IssuedInvoice>();
            var drafts = new List<PendingCreated>();
            var said = new List<string>();
            try
            {
                _db.InTransaction((db, tx) =>
                {
                    foreach (var d in dates)
                    {
                        if (db.ExecuteScalar<bool>("SELECT EXISTS (SELECT 1 FROM recurring_invoice_runs WHERE recurring_id = @Id AND date = @d)", new { t.Id, d }, tx))
                            continue;
                        if (t.RequireApproval) { if (DraftIn(db, tx, t, d, said) is { } p) drafts.Add(p); }
                        else if (IssueIn(db, tx, t, d, said) is { } i) made.Add(i);
                    }
                });
                created.AddRange(made);
                pending.AddRange(drafts);
                remarks.AddRange(said);
            }
            catch (Exception e) when (e is SqliteException or UserFacingException)
            {
                problems.Add($"The recurring invoice for {t.Customer.Name} could not be created: {e.Message}");
            }
        }
        return new RecurringInvoiceRun(created, problems) { Pending = pending, Remarks = remarks };
    }

    /// <summary>"2 recurring invoices created: INV1043 Maple Street HOA (Nov 01), ..." for the notice at start.</summary>
    public static Notice? Summarize(RecurringInvoiceRun run)
    {
        var parts = new List<string>();
        if (run.Created.Count > 0)
        {
            var names = run.Created.Take(3).Select(i => $"{i.InvoiceNumber} {i.CustomerName} ({i.Date.ToString("MMM dd", CultureInfo.InvariantCulture)})");
            string more = run.Created.Count > 3 ? $", and {run.Created.Count - 3} more" : "";
            parts.Add($"{run.Created.Count} recurring {Fmt.Plural(run.Created.Count, "invoice")} created: {string.Join(", ", names)}{more}.");
        }
        if (run.Pending.Count > 0)
        {
            var names = run.Pending.Take(3).Select(p => $"{p.CustomerName} ({p.Date.ToString("MMM dd", CultureInfo.InvariantCulture)})");
            string more = run.Pending.Count > 3 ? $", and {run.Pending.Count - 3} more" : "";
            parts.Add($"{run.Pending.Count} recurring {Fmt.Plural(run.Pending.Count, "invoice")} waiting for approval: {string.Join(", ", names)}{more}. See Pending Approval on Invoices.");
        }
        parts.AddRange(run.Remarks);
        parts.AddRange(run.Problems);
        if (parts.Count == 0) return null;
        string text = string.Join(" ", parts);
        return run.Problems.Count > 0 ? Notice.Warning(text) : Notice.Info(text);
    }

    // ------------------------------------------------------------------ 2.13: the approval queue

    /// <summary>Every invoice waiting for approval, oldest date first; held ones included.</summary>
    public IReadOnlyList<PendingInvoice> ListPending() => _db.Run(db => LoadPending(db, null, null));

    public PendingInvoice GetPending(long id) =>
        _db.Run(db => LoadPending(db, null, id).SingleOrDefault()) ?? throw PendingNotFound();

    /// <summary>How many are waiting, and how many of those are held.</summary>
    public (int Waiting, int Held) PendingCount() => _db.Run(db => (
        db.ExecuteScalar<int>("SELECT COUNT(*) FROM pending_invoices"),
        db.ExecuteScalar<int>("SELECT COUNT(*) FROM pending_invoices WHERE status = @Held", new { PendingStatus.Held })));

    /// <summary>
    /// Approves one: it becomes a real invoice with the next number, the date and lines shown in
    /// the queue, and the schedule's run row points at it. Nothing is sent: sending with Stripe is
    /// a separate step the caller takes (Approve &amp; Send), even for a schedule set to send
    /// automatically. A held invoice can be approved on its own (not by <see cref="ApproveMany"/>).
    /// </summary>
    public IssuedInvoice Approve(long pendingId) => _db.InTransaction((db, tx) =>
    {
        var p = LoadPending(db, tx, pendingId).SingleOrDefault() ?? throw PendingNotFound();
        bool active = db.ExecuteScalar<bool?>("SELECT is_active FROM customers WHERE id = @CustomerId", new { p.CustomerId }, tx) ?? false;
        if (!active) throw new UserFacingException($"{p.Customer?.Name ?? "This customer"} is inactive or deleted. Make the customer active before approving the invoice.");
        if (p.Lines.Count == 0) throw new UserFacingException("This invoice has no lines. Edit it and add one, or cancel it.");
        // 2.14: a metered line that comes to $0 is left off; its month is let go with the draft below.
        var kept = p.Lines.Where(l => !(l.IsMetered && l.Amount == 0)).ToList();
        if (kept.Count == 0)
            throw new UserFacingException("Every line on this invoice is metered and comes to $0, so there is nothing to bill. Enter the meter values on the Meters page, or cancel it.");
        var invoice = new Invoice
        {
            InvoiceNumber = _invoices.NextNumber(db, tx),
            CustomerId = p.CustomerId,
            Date = p.InvoiceDate,
            Notes = p.Notes ?? "",
            Term1 = p.Term1 ?? "",
            Term2 = p.Term2 ?? "",
            Lines = kept.Select(l => new InvoiceLine { Description = l.Description, Quantity = l.Quantity, Amount = l.Amount, ServiceStart = l.ServiceStart, ServiceEnd = l.ServiceEnd }).ToList(),
        };
        long invoiceId = WriteInvoice(db, tx, invoice);
        // The months billed are recorded with the values billed, so later meter edits never change this invoice.
        foreach (var l in kept.Where(l => l.IsMetered && l.MeterPeriod is not null))
            if (!MeterService.ClaimForInvoice(db, tx, l.MeterId!.Value, l.MeterPeriod!, invoiceId, l.Quantity, l.Amount, p.Id))
                throw new UserFacingException($"{l.Description} for {MeterMonth.Label(l.MeterPeriod!)} was already billed on another invoice. Remove that line here, then approve.");
        // The run row was written when the pending invoice was made; it now points at the invoice.
        int linked = db.Execute("UPDATE recurring_invoice_runs SET invoice_id = @invoiceId WHERE recurring_id = @RecurringId AND date = @Date",
            new { invoiceId, p.RecurringId, p.Date }, tx);
        if (linked == 0)
            db.Execute("INSERT INTO recurring_invoice_runs (recurring_id, date, invoice_id, created_at) VALUES (@RecurringId, @Date, @invoiceId, @now)",
                new { p.RecurringId, p.Date, invoiceId, now = SqlFormat.NowUtc() }, tx);
        DeletePending(db, tx, "id = @pendingId", new { pendingId });
        return new IssuedInvoice(invoiceId, p.RecurringId, invoice.InvoiceNumber, p.Customer?.Name ?? "", p.InvoiceDate, PyMath.Sum(invoice.Lines, l => l.Amount));
    });

    /// <summary>
    /// Approves several, one transaction each, so one refusal (an inactive customer) does not stop
    /// the rest. Held invoices are skipped: hold means "not with the others".
    /// </summary>
    public (List<IssuedInvoice> Approved, List<string> Problems) ApproveMany(IEnumerable<long> pendingIds)
    {
        var approved = new List<IssuedInvoice>();
        var problems = new List<string>();
        foreach (long id in pendingIds)
        {
            PendingInvoice p;
            try { p = GetPending(id); }
            catch (UserFacingException) { continue; }   // approved or cancelled meanwhile
            if (p.IsHeld) continue;
            try { approved.Add(Approve(id)); }
            catch (UserFacingException e) { problems.Add($"{p.Customer?.Name ?? "An invoice"} ({Day(p.Date)}) was not approved: {e.Message}"); }
        }
        return (approved, problems);
    }

    /// <summary>Keeps it in the queue but out of Approve Selected until released.</summary>
    public Notice Hold(long pendingId) => SetStatus(pendingId, PendingStatus.Held, "is on hold. It stays here, and Approve Selected leaves it out until you release it.");

    public Notice Release(long pendingId) => SetStatus(pendingId, PendingStatus.Pending, "was released and is waiting for approval again.");

    /// <summary>
    /// Cancels it: no invoice is made for that date. The date stays used up (its run row is kept,
    /// as when an invoice is deleted), so it is not made again.
    /// </summary>
    public Notice Cancel(long pendingId) => _db.InTransaction((db, tx) =>
    {
        var p = LoadPending(db, tx, pendingId).SingleOrDefault() ?? throw PendingNotFound();
        DeletePending(db, tx, "id = @pendingId", new { pendingId });
        return Notice.Warning($"The {Day(p.Date)} invoice for {p.Customer?.Name ?? "this customer"} was cancelled. No invoice was created, and that date will not be invoiced again.");
    });

    /// <summary>Changes a pending invoice before it is approved: date, notes, terms and lines.</summary>
    public Notice UpdatePending(long pendingId, PendingInvoiceDraft draft)
    {
        var checks = new Checks();
        if (draft.InvoiceDate is null) checks.Add("date", Checks.Required);
        checks.MaxLength("term1", draft.Term1, 300);
        checks.MaxLength("term2", draft.Term2, 300);
        var lines = (draft.Lines ?? Array.Empty<InvoiceLineDraft>())
            .Select(l => l with { Description = (l.Description ?? "").Trim() })
            .Where(l => l.Description.Length > 0 || l.Amount != 0 || l.MeterId is not null)
            .ToList();
        if (lines.Any(l => l.Description.Length > 500)) checks.Add("lines", "A line description cannot be longer than 500 characters.");
        if (lines.Any(l => l.Description.Length == 0)) checks.Add("lines", "Every line needs a description.");
        InvoiceService.CheckServiceDates(checks, lines);
        checks.ThrowIfAny();
        if (lines.Count == 0) throw new UserFacingException("At least one line item is required.");
        return _db.InTransaction((db, tx) =>
        {
            var p = LoadPending(db, tx, pendingId).SingleOrDefault() ?? throw PendingNotFound();
            db.Execute("UPDATE pending_invoices SET invoice_date = @date, notes = @Notes, term1 = @Term1, term2 = @Term2 WHERE id = @pendingId",
                new { date = draft.InvoiceDate, Notes = draft.Notes ?? "", Term1 = draft.Term1 ?? "", Term2 = draft.Term2 ?? "", pendingId }, tx);
            // 2.14: a metered line keeps its meter and month through the edit. It goes on following the
            // meter unless it was changed here (then it keeps what was typed). A metered line removed
            // here lets go of its month. Lines typed here are plain lines (Edited, no meter).
            var metered = p.Lines.Where(l => l.IsMetered && l.MeterPeriod is not null).ToList();
            var saved = new List<PendingInvoiceLine>();
            foreach (var l in lines)
            {
                var o = l.MeterId is { } mid ? metered.FirstOrDefault(x => x.MeterId == mid && x.MeterPeriod == l.MeterPeriod) : null;
                if (o is not null) metered.Remove(o);
                saved.Add(new PendingInvoiceLine
                {
                    Description = l.Description, Quantity = l.Quantity, Amount = PyMath.Round(l.Amount, 2),
                    ServiceStart = l.ServiceStart, ServiceEnd = l.ServiceEnd,
                    MeterId = o?.MeterId, MeterPeriod = o?.MeterPeriod,
                    Edited = o is null || o.Edited || !SameAsShown(o, l),
                });
            }
            foreach (var gone in metered) MeterService.ReleaseMonth(db, tx, gone.MeterId!.Value, gone.MeterPeriod!, pendingId);
            db.Execute("DELETE FROM pending_invoice_lines WHERE pending_id = @pendingId", new { pendingId }, tx);
            SavePendingLines(db, tx, pendingId, saved);
            return Notice.Success($"Pending invoice for {p.Customer?.Name ?? "this customer"} saved. It is still waiting for approval.");
        });
    }

    private Notice SetStatus(long pendingId, string status, string said) => _db.InTransaction((db, tx) =>
    {
        var p = LoadPending(db, tx, pendingId).SingleOrDefault() ?? throw PendingNotFound();
        db.Execute("UPDATE pending_invoices SET status = @status WHERE id = @pendingId", new { status, pendingId }, tx);
        return Notice.Info($"The {Day(p.Date)} invoice for {p.Customer?.Name ?? "this customer"} {said}");
    });

    // ------------------------------------------------------------------ cascades (foreign keys are off)

    /// <summary>Removes schedules, their lines and their runs. The invoices they made are not touched.</summary>
    internal static void DeleteSchedules(SqliteConnection db, SqliteTransaction tx, string where, object args)
    {
        StripePay.StripeLinks.ForgetSchedules(db, tx, where, args);
        DeletePending(db, tx, $"recurring_id IN (SELECT id FROM recurring_invoices WHERE {where})", args);
        db.Execute($"DELETE FROM recurring_invoice_lines WHERE recurring_id IN (SELECT id FROM recurring_invoices WHERE {where})", args, tx);
        db.Execute($"DELETE FROM recurring_invoice_runs WHERE recurring_id IN (SELECT id FROM recurring_invoices WHERE {where})", args, tx);
        db.Execute($"DELETE FROM recurring_invoices WHERE {where}", args, tx);
    }

    /// <summary>An invoice was deleted: its run row stays, so the date is not invoiced again, but loses the link.</summary>
    internal static void ForgetInvoices(SqliteConnection db, SqliteTransaction tx, string invoiceWhere, object args) =>
        db.Execute($"UPDATE recurring_invoice_runs SET invoice_id = NULL WHERE invoice_id IN (SELECT id FROM invoices WHERE {invoiceWhere})", args, tx);

    // ------------------------------------------------------------------ helpers

    /// <summary>
    /// Creates the invoice for one date and uses the date up. 2.14: metered lines take that month's
    /// meter values and record the month as billed; $0 ones are left off. Null when nothing was left
    /// to bill: no invoice, but the date is still used up (and said in <paramref name="remarks"/>).
    /// </summary>
    private IssuedInvoice? IssueIn(SqliteConnection db, SqliteTransaction tx, RecurringInvoice t, DateOnly d, List<string> remarks)
    {
        if (db.ExecuteScalar<bool>("SELECT EXISTS (SELECT 1 FROM recurring_invoice_runs WHERE recurring_id = @Id AND date = @d)", new { t.Id, d }, tx))
            throw new UserFacingException($"The {Day(d)} invoice for this schedule was already created.");
        bool active = db.ExecuteScalar<bool?>("SELECT is_active FROM customers WHERE id = @CustomerId", new { t.CustomerId }, tx) ?? false;
        if (!active) throw new UserFacingException($"{t.Customer?.Name ?? "This customer"} is inactive or deleted. Make the customer active before creating the invoice.");

        // Stripe hook (docs/stripe-readiness.md): a schedule whose collection_method is handled
        // by a provider would hand off here. Today every schedule is send_invoice.
        var built = Build(t, d, Meters(db, tx));
        var said = LeftOff(built);
        var keep = built.Where(Bills).ToList();
        if (keep.Count == 0)
        {
            UseUp(db, tx, t, d, invoiceId: null);
            remarks.Add($"Nothing to bill for {t.Customer?.Name ?? "a customer"} on {Day(d)}: every line is metered, and each came to $0 or its meter is off, so no invoice was made.");
            return null;
        }
        var invoice = ToInvoice(t, d, _invoices.NextNumber(db, tx), keep.Select(b => b.Line));
        long invoiceId = WriteInvoice(db, tx, invoice);
        foreach (var b in keep.Where(b => b.MeterId is not null))
            if (!MeterService.ClaimForInvoice(db, tx, b.MeterId!.Value, b.Period!, invoiceId, b.Line.Quantity, b.Line.Amount))
                throw new UserFacingException($"{b.Line.Description} for {MeterMonth.Label(b.Period!)} was billed elsewhere at the same time. Try again.");
        UseUp(db, tx, t, d, invoiceId);
        remarks.AddRange(said);
        return new IssuedInvoice(invoiceId, t.Id, invoice.InvoiceNumber, t.Customer?.Name ?? "", d, PyMath.Sum(invoice.Lines, l => l.Amount));
    }

    /// <summary>The run row and generated_through: the date is never made again.</summary>
    private static void UseUp(SqliteConnection db, SqliteTransaction tx, RecurringInvoice t, DateOnly d, long? invoiceId)
    {
        db.Execute("INSERT INTO recurring_invoice_runs (recurring_id, date, invoice_id, created_at) VALUES (@Id, @d, @invoiceId, @now)",
            new { t.Id, d, invoiceId, now = SqlFormat.NowUtc() }, tx);
        db.Execute("UPDATE recurring_invoices SET generated_through = @d WHERE id = @Id AND (generated_through IS NULL OR generated_through < @d)",
            new { d, t.Id }, tx);
        t.GeneratedThrough = t.GeneratedThrough is { } g && g > d ? g : d;
    }

    /// <summary>The one writer of a recurring (or approved) invoice: the invoice row and its lines.</summary>
    private static long WriteInvoice(SqliteConnection db, SqliteTransaction tx, Invoice invoice)
    {
        long invoiceId = db.ExecuteScalar<long>("""
            INSERT INTO invoices (invoice_number, customer_id, date, notes, term1, term2, paid, paid_date, credit_applied, created_at)
            VALUES (@InvoiceNumber, @CustomerId, @Date, @Notes, @Term1, @Term2, 0, NULL, 0, @now);
            SELECT last_insert_rowid();
            """, new { invoice.InvoiceNumber, invoice.CustomerId, invoice.Date, invoice.Notes, invoice.Term1, invoice.Term2, now = SqlFormat.NowUtc() }, tx);
        InvoiceService.InsertLines(db, tx, invoiceId,
            invoice.Lines.Select(l => new InvoiceLineDraft(l.Description, l.Quantity, l.Amount, l.ServiceStart, l.ServiceEnd)), skipBlank: false, roundAmounts: true);
        // 2.15: the customer's preferred type at issue time; a Stripe send then limits the payment page to it.
        InvoiceService.StampMethod(db, tx, invoiceId, PaymentTypeService.CustomerPreferred(db, tx, invoice.CustomerId));
        return invoiceId;
    }

    /// <summary>
    /// 2.13. The pending counterpart of <see cref="IssueIn"/>: the same invoice, built the same way
    /// but with no number, kept in the queue. The date is used up exactly as when an invoice is made
    /// (run row with no invoice yet, generated_through), so it is never made twice.
    /// 2.14: metered lines are kept even at $0 (they follow the meter until approval, which leaves
    /// $0 ones off) and hold their month. Null when every line's meter is off or already billed.
    /// </summary>
    private PendingCreated? DraftIn(SqliteConnection db, SqliteTransaction tx, RecurringInvoice t, DateOnly d, List<string> remarks)
    {
        if (db.ExecuteScalar<bool>("SELECT EXISTS (SELECT 1 FROM recurring_invoice_runs WHERE recurring_id = @Id AND date = @d)", new { t.Id, d }, tx))
            throw new UserFacingException($"The {Day(d)} invoice for this schedule was already created.");
        bool active = db.ExecuteScalar<bool?>("SELECT is_active FROM customers WHERE id = @CustomerId", new { t.CustomerId }, tx) ?? false;
        if (!active) throw new UserFacingException($"{t.Customer?.Name ?? "This customer"} is inactive or deleted. Make the customer active before creating the invoice.");

        var built = Build(t, d, Meters(db, tx));
        var said = LeftOff(built);
        var keep = built.Where(b => b.Skip is null).ToList();
        if (keep.Count == 0)
        {
            UseUp(db, tx, t, d, invoiceId: null);
            remarks.Add($"Nothing to review for {t.Customer?.Name ?? "a customer"} on {Day(d)}: every line is metered and its meter is off or already billed.");
            return null;
        }
        var invoice = ToInvoice(t, d, "", keep.Select(b => b.Line));
        long pendingId = db.ExecuteScalar<long>("""
            INSERT INTO pending_invoices (recurring_id, date, invoice_date, customer_id, notes, term1, term2, status, created_at)
            VALUES (@Id, @d, @d, @CustomerId, @Notes, @Term1, @Term2, @status, @now);
            SELECT last_insert_rowid();
            """, new { t.Id, d, t.CustomerId, invoice.Notes, invoice.Term1, invoice.Term2, status = PendingStatus.Pending, now = SqlFormat.NowUtc() }, tx);
        SavePendingLines(db, tx, pendingId, keep.Select(b => new PendingInvoiceLine
        {
            Description = b.Line.Description, Quantity = b.Line.Quantity, Amount = b.Line.Amount, ServiceStart = b.Line.ServiceStart, ServiceEnd = b.Line.ServiceEnd,
            MeterId = b.MeterId, MeterPeriod = b.Period,
        }).ToList());
        foreach (var b in keep.Where(b => b.MeterId is not null))
            if (!MeterService.ClaimForPending(db, tx, b.MeterId!.Value, b.Period!, pendingId))
                throw new UserFacingException($"{b.Line.Description} for {MeterMonth.Label(b.Period!)} was billed elsewhere at the same time. Try again.");
        UseUp(db, tx, t, d, invoiceId: null);
        remarks.AddRange(said);
        return new PendingCreated(pendingId, t.Id, t.Customer?.Name ?? "", d, PyMath.Sum(invoice.Lines, l => l.Amount));
    }

    private static void SavePendingLines(SqliteConnection db, SqliteTransaction tx, long pendingId, IReadOnlyList<PendingInvoiceLine> lines)
    {
        for (int i = 0; i < lines.Count; i++)
            db.Execute("""
                INSERT INTO pending_invoice_lines (pending_id, position, description, quantity, amount, service_start, service_end, meter_id, meter_period, edited)
                VALUES (@pendingId, @i, @Description, @Quantity, @Amount, @ServiceStart, @ServiceEnd, @MeterId, @MeterPeriod, @Edited)
                """, new { pendingId, i, lines[i].Description, lines[i].Quantity, lines[i].Amount, lines[i].ServiceStart, lines[i].ServiceEnd,
                    lines[i].MeterId, lines[i].MeterPeriod, lines[i].Edited }, tx);
    }

    /// <summary>For other services' cascades (customer delete): drafts matching <paramref name="where"/> on pending_invoices.</summary>
    internal static void DeletePendingFor(SqliteConnection db, SqliteTransaction tx, string where, object args) => DeletePending(db, tx, where, args);

    private static void DeletePending(SqliteConnection db, SqliteTransaction tx, string where, object args)
    {
        MeterService.ReleasePending(db, tx, where, args);
        db.Execute($"DELETE FROM pending_invoice_lines WHERE pending_id IN (SELECT id FROM pending_invoices WHERE {where})", args, tx);
        db.Execute($"DELETE FROM pending_invoices WHERE {where}", args, tx);
    }

    private static List<PendingInvoice> LoadPending(SqliteConnection db, SqliteTransaction? tx, long? id)
    {
        var all = db.Query<PendingInvoice>($"SELECT * FROM pending_invoices WHERE {(id is null ? "1=1" : "id = @id")} ORDER BY date, id", new { id }, tx).ToList();
        if (all.Count == 0) return all;
        var ids = all.Select(p => p.Id).ToList();
        var lines = db.Query<PendingInvoiceLine>("SELECT * FROM pending_invoice_lines WHERE pending_id IN @ids ORDER BY position, id", new { ids }, tx)
            .ToLookup(l => l.PendingId);
        var customerIds = all.Select(p => p.CustomerId).Distinct().ToList();
        var customers = db.Query<Customer>("SELECT * FROM customers WHERE id IN @customerIds", new { customerIds }, tx).ToDictionary(c => c.Id);
        foreach (var p in all)
        {
            p.Lines = lines[p.Id].ToList();
            p.Customer = customers.GetValueOrDefault(p.CustomerId);
            // 2.14: a metered line not changed in the queue shows its meter's current values for its month.
            // Everything that reads a pending invoice (lists, preview, Approve) comes through here.
            foreach (var l in p.Lines.Where(l => l.IsMetered && l.MeterPeriod is not null))
            {
                if (MeterService.ValueIn(db, tx, l.MeterId!.Value, l.MeterPeriod!) is not { } v) continue;
                l.MeterName = v.Meter.Description;
                l.MeterUnitPrice = v.UnitPrice;
                if (l.Edited) continue;
                l.Quantity = v.Quantity;
                l.Amount = v.Amount;
            }
        }
        return all;
    }

    /// <summary>
    /// 2.14. A metered line came back from the edit form as it was shown. The form prints a metered
    /// unit price to 4 decimal places (MeterUi.PriceText), so the amount it sends back can be off by
    /// half of 0.0001 per unit plus the cent rounding; any real price edit (0.0001 or more) is larger.
    /// </summary>
    private static bool SameAsShown(PendingInvoiceLine shown, InvoiceLineDraft back) =>
        shown.Description == back.Description
        && shown.ServiceStart == back.ServiceStart && shown.ServiceEnd == back.ServiceEnd
        && shown.Quantity == back.Quantity
        && Math.Abs(PyMath.Round(back.Amount, 2) - shown.Amount) <= Math.Abs(shown.Quantity) * 0.00005 + 0.005 + 1e-9;

    private static UserFacingException PendingNotFound() =>
        new("That pending invoice is no longer waiting. It may have been approved or cancelled.");

    /// <summary>
    /// 2.14. One line a schedule makes for a date. A metered line carries its meter and month, and
    /// <see cref="Skip"/> says why it must be left off: "off" (meter turned off), "billed" (the month
    /// is on another invoice), "waiting" (held by an invoice waiting for approval), "missing".
    /// </summary>
    private sealed record BuiltLine(InvoiceLine Line, long? MeterId, string? Period, string? Skip, string? Where = null);

    /// <summary>A line that goes on a real invoice: not skipped, and not a metered line at $0.</summary>
    private static bool Bills(BuiltLine b) => b.Skip is null && !(b.MeterId is not null && b.Line.Amount == 0);

    private static Func<long, string, MeterValue?> Meters(SqliteConnection db, SqliteTransaction? tx) =>
        (id, period) => MeterService.ValueIn(db, tx, id, period);

    /// <summary>
    /// The lines a schedule makes on a date, read only. Amounts are rounded to cents as saved.
    /// 2.14: a metered line takes its meter's values for the month it bills (the schedule date's
    /// month, or the one before), and its {month}/{year} and service dates are that month's.
    /// </summary>
    private static List<BuiltLine> Build(RecurringInvoice t, DateOnly d, Func<long, string, MeterValue?> meter)
    {
        var (from, through) = t.PeriodOf(d);
        var result = new List<BuiltLine>();
        foreach (var l in t.Lines.OrderBy(l => l.Position))
        {
            if (l.MeterId is not { } meterId)
            {
                result.Add(new BuiltLine(new InvoiceLine
                {
                    Description = PeriodText.Fill(l.Description, d),
                    Quantity = l.Quantity,
                    Amount = PyMath.Round(l.Amount, 2),
                    ServiceStart = l.BillPeriod ? from : null,
                    ServiceEnd = l.BillPeriod ? through : null,
                }, null, null, null));
                continue;
            }
            string period = MeterMonth.For(d, l.Meter?.Bills == MeterBills.Previous);
            var v = meter(meterId, period);
            DateOnly first = MeterMonth.First(period);
            string? skip = v is null ? "missing" : !v.Meter.IsActive ? "off" : v.Billed ? "billed" : v.Waiting ? "waiting" : null;
            result.Add(new BuiltLine(new InvoiceLine
            {
                Description = PeriodText.Fill(l.Description, first),
                Quantity = v?.Quantity ?? 0,
                Amount = PyMath.Round(v?.Amount ?? 0, 2),
                ServiceStart = l.BillPeriod ? first : null,
                ServiceEnd = l.BillPeriod ? MeterMonth.Last(period) : null,
            }, meterId, period, skip, v?.InvoiceNumber));
        }
        return result;
    }

    /// <summary>Metered lines left off because their month is already taken, said once each.</summary>
    private static List<string> LeftOff(IEnumerable<BuiltLine> built) => built
        .Where(b => b.Skip is "billed" or "waiting")
        .Select(b => $"{b.Line.Description} for {MeterMonth.Label(b.Period!)} was left off: " + (b.Skip == "billed"
            ? $"that month was already billed{(b.Where is { } n ? " on " + n : "")}."
            : "that month is on an invoice waiting for approval."))
        .ToList();

    private static Invoice ToInvoice(RecurringInvoice t, DateOnly d, string number, IEnumerable<InvoiceLine> lines) => new()
    {
        InvoiceNumber = number,
        CustomerId = t.CustomerId,
        Date = d,
        Notes = PeriodText.Fill(t.Notes, d),
        Term1 = t.Term1 ?? "",
        Term2 = t.Term2 ?? "",
        Customer = t.Customer,
        Lines = lines.ToList(),
    };

    private static void RequireNext(RecurringInvoice t, DateOnly date)
    {
        if (t.NextDate != date)
            throw new UserFacingException(t.NextDate is { } n
                ? $"That date is no longer upcoming for this schedule. Its next invoice is {Day(n)}."
                : "This schedule has no more invoices to create.");
    }

    private static List<RecurringInvoice> Load(SqliteConnection db, SqliteTransaction? tx, long? customerId, long? id = null)
    {
        string where = id is not null ? "id = @id" : customerId is not null ? "customer_id = @customerId" : "1=1";
        var all = db.Query<RecurringInvoice>($"SELECT * FROM recurring_invoices WHERE {where} ORDER BY id", new { id, customerId }, tx).ToList();
        if (all.Count == 0) return all;
        var ids = all.Select(t => t.Id).ToList();
        var lines = db.Query<RecurringInvoiceLine>("SELECT * FROM recurring_invoice_lines WHERE recurring_id IN @ids ORDER BY position, id", new { ids }, tx)
            .ToLookup(l => l.RecurringId);
        var customerIds = all.Select(t => t.CustomerId).Distinct().ToList();
        var customers = db.Query<Customer>("SELECT * FROM customers WHERE id IN @customerIds", new { customerIds }, tx).ToDictionary(c => c.Id);
        foreach (var t in all)
        {
            t.Lines = lines[t.Id].ToList();
            t.Customer = customers.GetValueOrDefault(t.CustomerId);
        }
        // 2.14: a metered line stands at its meter's defaults (0 while the meter is off), so the
        // schedule's total, MRR and the edit form follow the meter, not what was saved on the line.
        var meterIds = all.SelectMany(t => t.Lines).Where(l => l.MeterId is not null).Select(l => l.MeterId!.Value).Distinct().ToList();
        if (meterIds.Count > 0)
        {
            var meters = MeterService.LoadMeters(db, tx, "id IN @meterIds", new { meterIds }).ToDictionary(m => m.Id);
            foreach (var l in all.SelectMany(t => t.Lines).Where(l => l.MeterId is not null))
            {
                l.Meter = meters.GetValueOrDefault(l.MeterId!.Value);
                l.Quantity = l.Meter?.DefaultQuantity ?? 0;
                l.Amount = l.Meter is { IsActive: true } m ? m.DefaultAmount : 0;
            }
        }
        return all
            .OrderBy(t => t.Customer?.Name ?? "", StringComparer.OrdinalIgnoreCase)
            .ThenBy(t => t.Id)
            .ToList();
    }

    private static void SaveLines(SqliteConnection db, SqliteTransaction tx, long id, IReadOnlyList<InvoiceLineDraft> lines)
    {
        for (int i = 0; i < lines.Count; i++)
            db.Execute("INSERT INTO recurring_invoice_lines (recurring_id, position, description, quantity, amount, bill_period, meter_id) VALUES (@id, @i, @Description, @Quantity, @Amount, @BillPeriod, @MeterId)",
                new { id, i, lines[i].Description, lines[i].Quantity, lines[i].Amount, lines[i].BillPeriod, lines[i].MeterId }, tx);
    }

    /// <summary>On resuming, dates before today are treated as already handled.</summary>
    private DateOnly? Resume(DateOnly? generated)
    {
        DateOnly yesterday = _today().AddDays(-1);
        return generated is { } g && g > yesterday ? g : yesterday;
    }

    private static RecurringInvoice ToSchedule(RecurringInvoiceDraft c) => new()
    {
        CustomerId = c.CustomerId!.Value, Interval = c.Interval, StartDate = c.StartDate!.Value,
        DayOfMonth = c.DayOfMonth!.Value, EndDate = c.EndDate, IsActive = c.IsActive,
    };

    private RecurringInvoiceDraft Validate(RecurringInvoiceDraft d, RecurringInvoice? current)
    {
        var checks = new Checks();
        if (d.CustomerId is not { } cid) checks.Add("customer", Checks.Required);
        else
        {
            bool? active = _db.Run(db => db.ExecuteScalar<bool?>("SELECT is_active FROM customers WHERE id = @cid", new { cid }));
            if (active is null) checks.Add("customer", "That customer no longer exists. Choose another.");
            else if (active == false && current?.CustomerId != cid) checks.Add("customer", "That customer is inactive. Make them active again, or choose another.");
        }
        if (!BillingInterval.IsValid(d.Interval)) checks.Add("interval", "Choose monthly or yearly.");
        if (d.StartDate is null) checks.Add("start_date", Checks.Required);
        if (d.DayOfMonth is not { } day) checks.Add("day_of_month", Checks.Required);
        else if (day is < 1 or > 31) checks.Add("day_of_month", "Enter a day from 1 to 31.");
        if (d.EndDate is { } end && d.StartDate is { } start && end < start) checks.Add("end_date", "The end date cannot be before the start date.");
        checks.MaxLength("term1", d.Term1, 300);
        checks.MaxLength("term2", d.Term2, 300);

        // A row with no description and no amount is an empty row left in the line builder.
        var lines = (d.Lines ?? Array.Empty<InvoiceLineDraft>())
            .Select(l => l with { Description = (l.Description ?? "").Trim() })
            .Where(l => l.Description.Length > 0 || l.Amount != 0 || l.MeterId is not null)
            .ToList();
        lines = CheckMetered(checks, d, current, lines);
        if (lines.Any(l => l.Description.Length > 500)) checks.Add("lines", "A line description cannot be longer than 500 characters.");
        checks.ThrowIfAny();
        if (lines.Count == 0) throw new UserFacingException("At least one line item is required.");
        return d with { Notes = d.Notes ?? "", Term1 = d.Term1 ?? "", Term2 = d.Term2 ?? "", Lines = lines };
    }

    /// <summary>
    /// 2.14. Metered lines: monthly schedules only, each meter once, the schedule's own customer's
    /// meters, and a meter on one schedule only (so no month can be claimed by two). A metered line
    /// left without a description takes the meter's.
    /// </summary>
    private List<InvoiceLineDraft> CheckMetered(Checks checks, RecurringInvoiceDraft d, RecurringInvoice? current, List<InvoiceLineDraft> lines)
    {
        if (!lines.Any(l => l.MeterId is not null)) return lines;
        if (d.Interval != BillingInterval.Month) checks.Add("lines", "Metered lines need a monthly schedule. Remove them, or bill monthly.");
        if (lines.Where(l => l.MeterId is not null).GroupBy(l => l.MeterId).Any(g => g.Count() > 1)) checks.Add("lines", "Each meter can be on only one line.");
        var ids = lines.Where(l => l.MeterId is not null).Select(l => l.MeterId!.Value).Distinct().ToList();
        long currentId = current?.Id ?? 0;
        var (meters, elsewhere) = _db.Run(db => (
            MeterService.LoadMeters(db, null, "id IN @ids", new { ids }).ToDictionary(m => m.Id),
            db.Query<long>("SELECT DISTINCT meter_id FROM recurring_invoice_lines WHERE meter_id IN @ids AND recurring_id <> @currentId", new { ids, currentId }).ToHashSet()));
        foreach (long id in ids)
        {
            if (!meters.TryGetValue(id, out var m)) checks.Add("lines", "A metered line's meter no longer exists. Remove that line.");
            else if (d.CustomerId is { } cid && m.CustomerId != cid)
                checks.Add("lines", $"'{m.Description}' is a meter of {m.Customer?.Name ?? "another customer"}. Metered lines must use this customer's meters.");
            else if (elsewhere.Contains(id))
                checks.Add("lines", $"'{m.Description}' is already on another recurring invoice. A meter can be on one recurring invoice only.");
        }
        return lines.Select(l => l.MeterId is { } mid && l.Description.Length == 0 && meters.TryGetValue(mid, out var m)
            ? l with { Description = m.Description } : l).ToList();
    }

    private string CustomerName(long id) =>
        _db.Run(db => db.ExecuteScalar<string?>("SELECT name FROM customers WHERE id = @id", new { id })) ?? "this customer";

    private static string Day(DateOnly d) => d.ToString("MMM d, yyyy", CultureInfo.InvariantCulture);

    private static UserFacingException NotFound() => new("That recurring invoice no longer exists. It may have been deleted.");
}
