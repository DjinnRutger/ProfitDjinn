using Dapper;
using ProfitDjinn.Core.Data;
using Microsoft.Data.Sqlite;
using ProfitDjinn.Core.Model;
using ProfitDjinn.Core.Rules;

namespace ProfitDjinn.Core.Services;

/// <summary>The service-item price list. A port of 1.x app/blueprints/items.py.</summary>
public sealed class ItemService
{
    private readonly Database _db;
    private readonly SettingsService? _settings;

    public ItemService(Database db, SettingsService? settings = null)
    {
        _db = db;
        _settings = settings;
    }

    /// <summary>
    /// 2.7. Settings > Features. Off hides Items and the invoice quick-add; nothing is deleted.
    /// 2.14: meters are made from service items, so Items stays on while Meters is on.
    /// </summary>
    public bool Enabled => _settings is null || _settings.GetBool(SettingKeys.ItemsEnabled) || _settings.GetBool(SettingKeys.MetersEnabled);

    // 2.15: the default service dates come from the side table, matched on id and description.
    private const string Select = """
        SELECT i.*, COALESCE(d.service_dates, '') AS service_dates FROM service_items i
        LEFT JOIN service_item_dates d ON d.item_id = i.id AND d.description = i.description
        """;

    public IReadOnlyList<ServiceItem> List(bool includeInactive) => _db.Run(db => db.Query<ServiceItem>(
        includeInactive
            ? $"{Select} ORDER BY i.description"
            : $"{Select} WHERE i.is_active = 1 ORDER BY i.description").ToList());

    public IReadOnlyList<ServiceItem> Active() => List(includeInactive: false);

    public ServiceItem Get(long id) =>
        _db.Run(db => db.QuerySingleOrDefault<ServiceItem>($"{Select} WHERE i.id = @id", new { id })) ?? throw NotFound();

    public Created Create(string description, double? price, bool isActive, string serviceDates = ServiceMonth.None)
    {
        string desc = Validate(description, price, serviceDates);
        long id = _db.InTransaction((db, tx) =>
        {
            long newId = db.ExecuteScalar<long>(
                "INSERT INTO service_items (description, price, is_active) VALUES (@desc, @price, @isActive); SELECT last_insert_rowid();",
                new { desc, price, isActive }, tx);
            WriteDates(db, tx, newId, desc, serviceDates);
            return newId;
        });
        return new Created(id, Notice.Success($"Item '{desc}' created."));
    }

    public Notice Update(long id, string description, double? price, bool isActive, string serviceDates = ServiceMonth.None)
    {
        string desc = Validate(description, price, serviceDates);
        int n = _db.InTransaction((db, tx) =>
        {
            int changed = db.Execute(
                "UPDATE service_items SET description = @desc, price = @price, is_active = @isActive WHERE id = @id",
                new { desc, price, isActive, id }, tx);
            if (changed > 0) WriteDates(db, tx, id, desc, serviceDates);
            return changed;
        });
        if (n == 0) throw NotFound();
        return Notice.Success($"Item '{desc}' updated.");
    }

    /// <summary>2.15. One side row per item with a default; none for "no default".</summary>
    private static void WriteDates(SqliteConnection db, SqliteTransaction tx, long id, string desc, string serviceDates)
    {
        db.Execute("DELETE FROM service_item_dates WHERE item_id = @id", new { id }, tx);
        if (serviceDates != ServiceMonth.None)
            db.Execute("INSERT INTO service_item_dates (item_id, description, service_dates) VALUES (@id, @desc, @serviceDates)",
                new { id, desc, serviceDates }, tx);
    }

    public Notice ToggleActive(long id)
    {
        var item = Get(id);
        _db.Run(db => db.Execute("UPDATE service_items SET is_active = @active WHERE id = @id", new { active = !item.IsActive, id }));
        return Notice.Info($"Item '{item.Description}' {(item.IsActive ? "deactivated" : "activated")}.");
    }

    public Notice Delete(long id)
    {
        var item = Get(id);
        _db.Run(db =>
        {
            MeterService.ForgetItem(db, id);
            db.Execute("DELETE FROM service_item_dates WHERE item_id = @id", new { id });
            db.Execute("DELETE FROM service_items WHERE id = @id", new { id });
        });
        return Notice.Warning($"Item '{item.Description}' deleted.");
    }

    /// <summary>
    /// Description required (500 max), price 0 or more. Fixed in 2.0: a $0 price is allowed;
    /// 1.x rejected it because its "required" check treated 0 as empty.
    /// </summary>
    private static string Validate(string description, double? price, string serviceDates = ServiceMonth.None)
    {
        var checks = new Checks();
        if (!ServiceMonth.IsValid(serviceDates)) checks.Add("service_dates", "Choose a default from the list.");
        checks.RequireText("description", description, 500);
        if (price is null || double.IsNaN(price.Value)) checks.Add("price", Checks.Required);
        else if (price < 0) checks.Add("price", "Number must be at least 0.");
        checks.ThrowIfAny();
        return description.Trim();
    }

    private static UserFacingException NotFound() => new("That item no longer exists. It may have been deleted.");
}
