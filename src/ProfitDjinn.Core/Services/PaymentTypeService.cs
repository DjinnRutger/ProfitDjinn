using System.Text.RegularExpressions;
using Dapper;
using Microsoft.Data.Sqlite;
using ProfitDjinn.Core.Data;
using ProfitDjinn.Core.Model;

namespace ProfitDjinn.Core.Services;

/// <summary>2.15. One payment type (payment_types).</summary>
public sealed class PaymentType
{
    public long Id { get; set; }
    /// <summary>What payments.method stores. Made from the first label; never changes.</summary>
    public string Code { get; set; } = "";
    public string Label { get; set; } = "";
    public long Position { get; set; }
    public bool IsActive { get; set; } = true;

    /// <summary>The six 1.x values, and any type a payment, expense, preference or invoice uses, can only be hidden.</summary>
    public bool IsStarter => PaymentMethods.All.Any(m => m.Value == Code);
}

/// <summary>
/// 2.15 (review round 2, requests 1 and 2). The editable list of payment types (Settings > Payment
/// Types), a customer's preferred type, and an invoice's payment method.
///
/// payments.method (a 1.x column) keeps storing the type's code, so renaming a type relabels every
/// payment made with it and nothing stored changes. Behaviour hangs on codes, not labels: "check"
/// asks for a check number, "ach" and "credit_card" limit what Stripe offers
/// (<see cref="Rules.StripeMethods"/>). 1.x keeps its own six labels and shows any other code the way
/// Python's str.title() does, which is why a new code is the lowercased label with its spaces.
/// </summary>
public sealed class PaymentTypeService
{
    private readonly Database _db;

    public PaymentTypeService(Database db) => _db = db;

    /// <summary>Codes that mean something else: never a user's payment type.</summary>
    private static readonly string[] Reserved = { PaymentMethods.Stripe, PaymentMethods.AccountCredit, "account credit" };

    public IReadOnlyList<PaymentType> List(bool includeHidden = true) => _db.Run(db => List(db, null, includeHidden));

    public IReadOnlyList<PaymentType> Active() => List(includeHidden: false);

    internal static List<PaymentType> List(SqliteConnection db, SqliteTransaction? tx, bool includeHidden) =>
        db.Query<PaymentType>(
            $"SELECT * FROM payment_types {(includeHidden ? "" : "WHERE is_active = 1")} ORDER BY position, id", transaction: tx).ToList();

    /// <summary>Code to label for every type, hidden ones included.</summary>
    public IReadOnlyDictionary<string, string> Labels() => _db.Run(db => LabelMap(db, null));

    internal static Dictionary<string, string> LabelMap(SqliteConnection db, SqliteTransaction? tx) =>
        db.Query<(string Code, string Label)>("SELECT code, label FROM payment_types", transaction: tx)
          .ToDictionary(r => r.Code, r => r.Label);

    /// <summary>The label for a stored method: the type's label, else the 1.x rule.</summary>
    public string Label(string? code) =>
        code is not null && Labels().TryGetValue(code, out var l) ? l : PaymentMethods.Label(code ?? "");

    /// <summary>A code the list knows, hidden or not.</summary>
    public bool IsKnown(string? code) => code is not null && Labels().ContainsKey(code);

    internal static bool IsKnown(SqliteConnection db, SqliteTransaction? tx, string? code) =>
        code is not null && db.ExecuteScalar<bool>("SELECT EXISTS (SELECT 1 FROM payment_types WHERE code = @code)", new { code }, tx);

    public Created Create(string label)
    {
        string clean = CleanLabel(label);
        string code = CodeFor(clean);
        return _db.InTransaction((db, tx) =>
        {
            Clash(db, tx, clean, code, exceptId: null);
            long position = db.ExecuteScalar<long>("SELECT COALESCE(MAX(position), -1) + 1 FROM payment_types", transaction: tx);
            long id = db.ExecuteScalar<long>(
                "INSERT INTO payment_types (code, label, position, is_active) VALUES (@code, @clean, @position, 1); SELECT last_insert_rowid();",
                new { code, clean, position }, tx);
            return new Created(id, Notice.Success($"Payment type '{clean}' added."));
        });
    }

    /// <summary>Renames the label only. Payments already made with it show the new name; the code stays.</summary>
    public Notice Rename(long id, string label)
    {
        string clean = CleanLabel(label);
        return _db.InTransaction((db, tx) =>
        {
            var t = Get(db, tx, id);
            Clash(db, tx, clean, code: null, exceptId: id);
            db.Execute("UPDATE payment_types SET label = @clean WHERE id = @id", new { clean, id }, tx);
            return Notice.Success($"Payment type '{t.Label}' renamed to '{clean}'.");
        });
    }

    /// <summary>Moves a type one place up (-1) or down (+1) in the list.</summary>
    public Notice Move(long id, int direction) => _db.InTransaction((db, tx) =>
    {
        var all = List(db, tx, includeHidden: true);
        int i = all.FindIndex(t => t.Id == id);
        if (i < 0) throw NotFound();
        int j = i + Math.Sign(direction);
        if (j >= 0 && j < all.Count) (all[i], all[j]) = (all[j], all[i]);
        for (int k = 0; k < all.Count; k++)
            db.Execute("UPDATE payment_types SET position = @pos WHERE id = @id", new { pos = (long)k, id = all[k].Id }, tx);
        return Notice.Info($"Payment type '{all[j >= 0 && j < all.Count ? j : i].Label}' moved.");
    });

    /// <summary>Hides a type from the choices, or shows it again. The last shown type cannot be hidden.</summary>
    public Notice ToggleActive(long id) => _db.InTransaction((db, tx) =>
    {
        var t = Get(db, tx, id);
        if (t.IsActive && db.ExecuteScalar<long>("SELECT COUNT(*) FROM payment_types WHERE is_active = 1", transaction: tx) <= 1)
            throw new UserFacingException("At least one payment type has to stay shown.");
        db.Execute("UPDATE payment_types SET is_active = @a WHERE id = @id", new { a = !t.IsActive, id }, tx);
        return Notice.Info($"Payment type '{t.Label}' {(t.IsActive ? "hidden" : "shown again")}.");
    });

    /// <summary>Deletes a type no record uses. The six starters and any type in use can only be hidden.</summary>
    public Notice Delete(long id) => _db.InTransaction((db, tx) =>
    {
        var t = Get(db, tx, id);
        if (t.IsStarter) throw new UserFacingException($"'{t.Label}' is one of the built-in types. Hide it instead.");
        if (InUse(db, tx, t.Code)) throw new UserFacingException($"'{t.Label}' is used by a payment, expense, customer or invoice. Hide it instead.");
        if (t.IsActive && db.ExecuteScalar<long>("SELECT COUNT(*) FROM payment_types WHERE is_active = 1", transaction: tx) <= 1)
            throw new UserFacingException("At least one payment type has to stay shown.");
        db.Execute("DELETE FROM payment_types WHERE id = @id", new { id }, tx);
        return Notice.Warning($"Payment type '{t.Label}' deleted.");
    });

    public bool IsInUse(string code) => _db.Run(db => InUse(db, null, code));

    private static bool InUse(SqliteConnection db, SqliteTransaction? tx, string code) =>
        db.ExecuteScalar<bool>("""
            SELECT EXISTS (SELECT 1 FROM payments WHERE method = @code)
                OR EXISTS (SELECT 1 FROM expense_payments WHERE method = @code)
                OR EXISTS (SELECT 1 FROM recurring_expenses WHERE method = @code)
                OR EXISTS (SELECT 1 FROM customer_payment_pref WHERE method = @code)
                OR EXISTS (SELECT 1 FROM invoice_payment_method WHERE method = @code)
            """, new { code }, tx);

    // ------------------------------------------------------------------ customer and invoice methods

    /// <summary>The customer's preferred payment type, or null for none.</summary>
    public string? CustomerPreferred(long customerId) => _db.Run(db => CustomerPreferred(db, null, customerId));

    internal static string? CustomerPreferred(SqliteConnection db, SqliteTransaction? tx, long customerId) =>
        db.QuerySingleOrDefault<string?>("""
            SELECT p.method FROM customer_payment_pref p JOIN customers c ON c.id = p.customer_id AND c.created_at IS p.created_at
            WHERE p.customer_id = @customerId
            """, new { customerId }, tx);

    /// <summary>The invoice's payment method, or null when none was set (pre-2.15 and 1.x invoices).</summary>
    public string? InvoiceMethod(long invoiceId) => _db.Run(db => InvoiceMethod(db, null, invoiceId));

    internal static string? InvoiceMethod(SqliteConnection db, SqliteTransaction? tx, long invoiceId) =>
        db.QuerySingleOrDefault<string?>("""
            SELECT m.method FROM invoice_payment_method m JOIN invoices i ON i.id = m.invoice_id AND i.created_at IS m.created_at
            WHERE m.invoice_id = @invoiceId
            """, new { invoiceId }, tx);

    /// <summary>
    /// The choice Record Payment starts on: the invoice's method (set from the customer and maybe
    /// changed on purpose), then the customer's preferred type, then the first shown type. A hidden
    /// type is skipped, since the dialog does not offer it.
    /// </summary>
    public string DefaultFor(long? invoiceId, long? customerId) => _db.Run(db =>
    {
        var active = List(db, null, includeHidden: false);
        string? inv = invoiceId is { } i ? InvoiceMethod(db, null, i) : null;
        string? cust = customerId is { } c ? CustomerPreferred(db, null, c) : null;
        foreach (var code in new[] { inv, cust })
            if (code is not null && active.Any(t => t.Code == code)) return code;
        return active.FirstOrDefault()?.Code ?? "cash";
    });

    /// <summary>Writes (or with null / "" removes) a customer's preferred type. The customer row must exist.</summary>
    internal static void SetCustomerPreferred(SqliteConnection db, SqliteTransaction tx, long customerId, string? method)
    {
        db.Execute("DELETE FROM customer_payment_pref WHERE customer_id = @customerId", new { customerId }, tx);
        if (string.IsNullOrEmpty(method)) return;
        RequireKnown(db, tx, method);
        db.Execute("""
            INSERT INTO customer_payment_pref (customer_id, method, created_at)
            SELECT id, @method, created_at FROM customers WHERE id = @customerId
            """, new { customerId, method }, tx);
    }

    /// <summary>Writes (or with null / "" removes) an invoice's payment method. The invoice row must exist.</summary>
    internal static void SetInvoiceMethod(SqliteConnection db, SqliteTransaction tx, long invoiceId, string? method)
    {
        db.Execute("DELETE FROM invoice_payment_method WHERE invoice_id = @invoiceId", new { invoiceId }, tx);
        if (string.IsNullOrEmpty(method)) return;
        RequireKnown(db, tx, method);
        db.Execute("""
            INSERT INTO invoice_payment_method (invoice_id, method, created_at)
            SELECT id, @method, created_at FROM invoices WHERE id = @invoiceId
            """, new { invoiceId, method }, tx);
    }

    /// <summary>Every path that deletes a customer or invoice calls these (foreign keys are off).</summary>
    internal static void ForgetCustomer(SqliteConnection db, SqliteTransaction tx, long customerId) =>
        db.Execute("DELETE FROM customer_payment_pref WHERE customer_id = @customerId", new { customerId }, tx);

    internal static void ForgetInvoices(SqliteConnection db, SqliteTransaction tx, IEnumerable<long> invoiceIds) =>
        db.Execute("DELETE FROM invoice_payment_method WHERE invoice_id IN @ids", new { ids = invoiceIds.ToList() }, tx);

    private static void RequireKnown(SqliteConnection db, SqliteTransaction tx, string method)
    {
        if (!db.ExecuteScalar<bool>("SELECT EXISTS (SELECT 1 FROM payment_types WHERE code = @method)", new { method }, tx))
            throw new ValidationException(new Dictionary<string, string> { ["payment_method"] = "Choose a payment type from the list." });
    }

    // ------------------------------------------------------------------ helpers

    private static string CleanLabel(string label)
    {
        string clean = Regex.Replace((label ?? "").Trim(), @"\s+", " ");
        var checks = new Checks();
        checks.RequireText("label", clean, 50);
        checks.ThrowIfAny();
        return clean;
    }

    /// <summary>The code for a new type: the label lowercased, spaces kept (1.x shows it title-cased), 30 characters at most.</summary>
    internal static string CodeFor(string label)
    {
        string code = label.ToLowerInvariant();
        return code.Length > 30 ? code[..30].TrimEnd() : code;
    }

    private static void Clash(SqliteConnection db, SqliteTransaction tx, string label, string? code, long? exceptId)
    {
        string lower = label.ToLowerInvariant();
        if (Reserved.Contains(lower) || (code is not null && Reserved.Contains(code)))
            throw new ValidationException(new Dictionary<string, string> { ["label"] = $"'{label}' is used by ProfitDjinn itself. Choose another name." });
        var all = List(db, tx, includeHidden: true);
        if (all.Any(t => t.Id != exceptId && (t.Label.ToLowerInvariant() == lower || (code is not null && t.Code == code))))
            throw new ValidationException(new Dictionary<string, string> { ["label"] = $"There is already a payment type called '{label}' (it may be hidden)." });
    }

    private static PaymentType Get(SqliteConnection db, SqliteTransaction tx, long id) =>
        db.QuerySingleOrDefault<PaymentType>("SELECT * FROM payment_types WHERE id = @id", new { id }, tx) ?? throw NotFound();

    private static UserFacingException NotFound() => new("That payment type no longer exists.");
}
