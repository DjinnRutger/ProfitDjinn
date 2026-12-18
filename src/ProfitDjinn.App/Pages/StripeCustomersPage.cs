using System.Windows;
using System.Windows.Controls;
using ProfitDjinn.App.Controls;
using ProfitDjinn.App.Infrastructure;
using ProfitDjinn.App.Shell;
using ProfitDjinn.Core.Model;
using ProfitDjinn.Core.Rules;

namespace ProfitDjinn.App.Pages;

/// <summary>
/// 2.10. First-time setup: every active customer not yet linked to Stripe, beside the Stripe
/// customer they most look like. Nothing is linked or created until a button on that row is
/// clicked; Choose opens the full comparison for that customer.
/// </summary>
public sealed class StripeCustomersPage : AppPage
{
    private readonly ContentControl _body = new() { Focusable = false };

    public override string NavKey => "settings";
    public override IReadOnlyList<Crumb> Crumbs => new[]
    {
        new Crumb("Settings", () => Shell.Navigate(Routes.Settings(Shell, "payments"))),
        new Crumb("Match Customers to Stripe"),
    };

    public StripeCustomersPage(MainWindow shell) : base(shell)
    {
        var page = new StackPanel();
        page.Children.Add(Ui.PageHeaderWithGlyph("people", "Match Customers to Stripe",
            "Link each customer to the Stripe customer who should get their invoices, so nobody is billed twice or created twice. Linked customers are not listed."));
        _body.Content = Ui.Card(Ui.Muted("Reading your Stripe customers…", 14).Margin(0, 8, 0, 8));
        page.Children.Add(_body);
        Content = page;
        bool filled = false;
        Loaded += async (_, _) =>
        {
            if (filled) return;
            filled = true;
            await Fill();
        };
    }

    private async Task Fill()
    {
        var rows = await StripeUi.Run(Shell, () => Store.Stripe.MatchAll(refresh: true).ToList());
        if (rows is null)
        {
            _body.Content = Ui.Card(Ui.Empty("exclamation-triangle", "Stripe could not be read. Check the key in Settings > Online Payments."));
            return;
        }
        if (rows.Count == 0)
        {
            _body.Content = Ui.Card(Ui.Empty("check-circle", "Every active customer is linked to Stripe."));
            return;
        }

        var cols = new List<Column<(Customer Customer, MatchCandidate? Best)>>
        {
            new("Customer", Ui.Star(2), r => Ui.Stack(2,
                Ui.Text(r.Customer.Name, "Strong", 14.4),
                Ui.Muted(string.Join("  ·  ", new[] { r.Customer.Email, r.Customer.Phone }.Where(x => !string.IsNullOrEmpty(x))), 12.8))),
            new("Best guess in Stripe", Ui.Star(3), r => r.Best is not { } m
                ? Ui.Muted("Nothing similar in Stripe.", 13.6)
                : Ui.Stack(2,
                    Ui.Row(8, Ui.Text(m.Customer.Name, "Body", 14.4), Ui.Badge(StripeUi.StrengthText(m.Strength), StripeUi.StrengthKind(m.Strength))),
                    Ui.Muted(string.Join("  ·  ", new[] { m.Customer.Email, m.Customer.Id }.Where(x => x.Length > 0)), 12.8),
                    Ui.Muted(string.Join(", ", m.Reasons), 12.8).Also(t => t.TextWrapping = TextWrapping.Wrap))),
            new("", Ui.Auto, r => Actions(r.Customer, r.Best), HorizontalAlignment.Right),
        };
        _body.Content = Ui.Card(Table.Build(cols, rows), $"{rows.Count} not linked", "link-45deg", bodyPadding: new Thickness(0));
    }

    private FrameworkElement Actions(Customer c, MatchCandidate? best)
    {
        var row = Ui.Row(6);
        if (best is { Strength: >= MatchStrength.Likely })
            row.Children.Add(Ui.Button("Link", "Btn.Success", "link-45deg", async () =>
            {
                var notice = await StripeUi.Run(Shell, () => Store.Stripe.LinkCustomer(c.Id, best.Customer.Id));
                if (notice is not null) Shell.Reload(notice);
            }, small: true, tooltip: $"Link {c.Name} to Stripe customer {best.Customer.Name}"));
        row.Children.Add(Ui.Button("Choose…", "Btn.OutlinePrimary", "list-check", async () =>
        {
            if (await StripeUi.ChooseCustomerNoticeAsync(Shell, c.Id) is { } done) Shell.Reload(done);
        }, small: true, tooltip: $"Compare {c.Name} with every similar Stripe customer"));
        return row;
    }
}
