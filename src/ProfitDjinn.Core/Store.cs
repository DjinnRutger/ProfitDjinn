using ProfitDjinn.Core.Data;
using ProfitDjinn.Core.Services;
using ProfitDjinn.Core.StripePay;

namespace ProfitDjinn.Core;

/// <summary>
/// The open database and every service that works on it. Opening it creates the file if
/// needed and brings an older one up to date, the same steps 1.x ran at every start.
/// </summary>
public sealed class Store
{
    public AppPaths Paths { get; }
    public Database Database { get; }
    public SettingsService Settings { get; }
    public CustomerService Customers { get; }
    public InvoiceService Invoices { get; }
    public ItemService Items { get; }
    public WorkOrderService WorkOrders { get; }
    public BillingService Billing { get; }
    public ReportService Reports { get; }
    public BackupService Backups { get; }
    public AppPassword Password { get; }
    public BackupReminder BackupReminder { get; }
    public VendorService Vendors { get; }
    public ExpenseCategoryService Categories { get; }
    public ExpenseService Expenses { get; }
    public ReceiptStore Receipts { get; }
    public RecurringService Recurring { get; }
    public RecurringInvoiceService RecurringInvoices { get; }
    public BankService Banking { get; }
    public ProfitService Profit { get; }
    public PurchaseOrderService PurchaseOrders { get; }
    public MeterService Meters { get; }
    public UpdateService Updates { get; }
    public StripeService Stripe { get; }
    public PaymentTypeService PaymentTypes { get; }

    /// <param name="today">The clock. Tests pass a fixed date; the app passes the local date.</param>
    /// <param name="appVersion">The running version. Tests pass one to simulate an upgrade.</param>
    /// <param name="stripe">Makes the Stripe connection from a key. Tests and smoke runs pass a
    /// <see cref="FakeStripeGateway"/>; the default is the real Stripe.</param>
    public Store(AppPaths paths, Func<DateOnly>? today = null, string? appVersion = null, Func<string, IStripeGateway>? stripe = null)
    {
        DapperSetup.Ensure();
        today ??= () => DateOnly.FromDateTime(DateTime.Now);
        Paths = paths;
        paths.EnsureExists();
        Database = new Database(paths.DatabasePath);
        appVersion ??= AppInfo.Version;
        // Before anything writes to an existing file: a new version keeps a copy of it first.
        UpgradeBackup.SaveIfVersionChanged(Database, paths, appVersion, DateTime.Now);
        Schema.Ensure(Database);

        Settings = new SettingsService(Database, paths);
        Settings.Set(SettingKeys.DatabaseAppVersion, appVersion);
        Customers = new CustomerService(Database);
        PaymentTypes = new PaymentTypeService(Database);
        Invoices = new InvoiceService(Database, Settings, today);
        Items = new ItemService(Database, Settings);
        WorkOrders = new WorkOrderService(Database, Settings, today);
        Billing = new BillingService(Database, Settings, Invoices, today);
        Reports = new ReportService(Database, today, Settings);
        Backups = new BackupService(Database);
        Password = new AppPassword(Settings);
        BackupReminder = new BackupReminder(Settings, today);
        Vendors = new VendorService(Database, Settings);
        Categories = new ExpenseCategoryService(Database);
        Receipts = new ReceiptStore(Settings, paths);
        Expenses = new ExpenseService(Database, Settings, Receipts, today);
        // Recurring expenses are created by the app at start (RecurringService.GenerateDue), not here.
        Recurring = new RecurringService(Database, Settings, today);
        // Recurring invoices too: the app calls RecurringInvoiceService.GenerateDue at start.
        RecurringInvoices = new RecurringInvoiceService(Database, Settings, Invoices, today);
        Banking = new BankService(Database, Settings, today);
        Profit = new ProfitService(Database, today);
        PurchaseOrders = new PurchaseOrderService(Database, Settings, today);
        Meters = new MeterService(Database, Settings, today);
        Updates = new UpdateService(Settings, today, appVersion);
        // Payments arrive by Sync (at start, on a button, on a timer), never here.
        Stripe = new StripeService(Database, Settings, Invoices, new StripeKeyStore(paths.StripeKeyPath), today,
            stripe ?? (key => new StripeGateway(key)));
    }
}
