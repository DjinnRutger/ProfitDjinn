using PdfSharp.Drawing;
using PdfSharp.Pdf;
using ProfitDjinn.Core.Model;
using ProfitDjinn.Core.Rules;
using ProfitDjinn.Core.Services;

namespace ProfitDjinn.Core.Pdf;

/// <summary>
/// The invoice PDF. A coordinate-for-coordinate port of 1.x app/utils/pdf_generator.py
/// (fpdf2), so a 2.0 PDF looks like a 1.x one. Units below are millimetres, as in fpdf2.
///
/// fpdf2's cell rules are in <see cref="PdfWriter"/>; content starts at y = 15 (measured
/// against a 1.x PDF of the same invoice).
/// Helvetica is drawn with Arial, its metric twin. Unlike fpdf2's core fonts, Arial covers
/// all of Unicode that the invoice needs, so 1.x's ASCII clean-up is not needed.
/// </summary>
public static class InvoicePdf
{
    private const double PageW = 210, PageH = 297, Margin = 15, CellMargin = PdfWriter.CellMargin;
    private const double LineH = 5.5, RowPad = 1.5, RowMinH = 7.0, FooterReserve = 30.0, ServiceH = 4.5;
    private static readonly XColor Navy = XColor.FromArgb(28, 52, 88);
    private static readonly XColor Green = XColor.FromArgb(25, 135, 84);

    /// <summary>One row of the totals block: a right-aligned label and an amount.</summary>
    public sealed record TotalRow(string Label, string Amount, bool Bold = false, bool Paid = false);

    /// <summary>
    /// 2.11. The totals block. An invoice with no payments and not marked paid gets exactly the
    /// rows it always had. Once money has come in it lists each payment (date, method, check
    /// number) and ends with the balance due; a paid invoice also gets a "Paid in full" line.
    /// Public so the rows can be tested without reading text back out of the PDF.
    /// </summary>
    public static List<TotalRow> TotalRows(Invoice invoice)
    {
        var rows = new List<TotalRow>();
        bool money = invoice.Payments.Count > 0 || invoice.Paid;
        if (invoice.CreditApplied > 0)
        {
            rows.Add(new("Subtotal:", PyMath.Dollars(invoice.Total)));
            rows.Add(new("Credit:", "-" + PyMath.Dollars(invoice.CreditApplied)));
            rows.Add(money ? new("Invoice Total:", PyMath.Dollars(invoice.NetTotal))
                           : new("Amount Due:", PyMath.Dollars(invoice.NetTotal), Bold: true));
        }
        else
        {
            rows.Add(money ? new("Invoice Total:", PyMath.Dollars(invoice.Total))
                           : new("Total:", PyMath.Dollars(invoice.Total), Bold: true));
        }
        if (!money) return rows;

        foreach (var p in invoice.Payments)
            rows.Add(new($"{PaymentText(p)}:", "-" + PyMath.Dollars(p.Amount), Paid: true));
        if (invoice.Payments.Count == 0)
        {
            // Marked paid with no payment records (invoices from before payment tracking).
            string when = invoice.PaidDate is { } d ? $" {d:yyyy-MM-dd}" : "";
            rows.Add(new($"Paid{when}:", "-" + PyMath.Dollars(invoice.NetTotal), Paid: true));
        }
        if (invoice.CreditAmount > 0.005)
            rows.Add(new("Overpaid, credited to account:", PyMath.Dollars(invoice.CreditAmount)));
        rows.Add(new("Balance Due:", PyMath.Dollars(invoice.BalanceDue), Bold: true));
        return rows;
    }

    /// <summary>"Payment 2026-12-01, Check #1042". Notes are left off: they may be private.</summary>
    public static string PaymentText(Payment p)
    {
        string method = p.MethodLabel;
        if (p.Method == PaymentMethods.Check && !string.IsNullOrWhiteSpace(p.CheckNumber))
            method += $" #{p.CheckNumber!.Trim()}";
        return $"Payment {p.Date:yyyy-MM-dd}, {method}";
    }

    /// <summary>The Stripe "Pay online" block is printed only while something is still owed.</summary>
    public static bool ShowsPayOnline(Invoice invoice, string? payUrl) => !string.IsNullOrEmpty(payUrl) && invoice.BalanceDue > 0;

    /// <summary>The line under the totals of a paid invoice, or null while anything is owed.</summary>
    public static string? PaidInFullText(Invoice invoice)
    {
        if (!invoice.Paid) return null;
        string text = "Paid in full";
        if (invoice.PaidDate is { } d) text += $" on {d:yyyy-MM-dd}";
        if (invoice.Payments.Count > 0) text += $" by {invoice.PaidVia}";
        return text + ". Thank you.";
    }

    /// <param name="payUrl">2.10. Stripe's payment page for this invoice, printed under the terms
    /// as "Pay online". Null (the default) prints the invoice exactly as before.</param>
    public static byte[] Render(Invoice invoice, CompanyInfo company, string? payUrl = null)
    {
        var doc = new PdfDocument();
        doc.Info.Title = $"Invoice {invoice.InvoiceNumber}";
        doc.Info.Creator = $"ProfitDjinn {AppInfo.Version}";
        var w = new PdfWriter(doc, PageW, PageH);

        double effW = PageW - 2 * Margin;
        double half = effW * 0.55;
        double rightX = Margin + half;

        // ---- two-column header ----
        double top = Margin;
        w.Cell(rightX, top, effW - half, 10, "INVOICE", 20, bold: true, align: Align.Right);
        double leftY;
        if (company.HasLetterhead)
        {
            // 2.9: logo, contact line and services, as on the purchase order. The right column
            // ("INVOICE", number, date) needs about 45 mm.
            leftY = Letterhead.Draw(w, company, Margin, top, effW - 45);
        }
        else
        {
            w.Cell(Margin, top, half, 10, company.Name, 18, bold: true);
            var addr = new List<string>();
            if (company.Address.Length > 0) addr.Add(company.Address);
            string cityState = $"{company.City}, {company.State} {company.Zip}".Trim(',', ' ').Trim();
            if (cityState.Length > 0) addr.Add(cityState);
            if (company.Email.Length > 0) addr.Add(company.Email);
            if (company.Phone.Length > 0) addr.Add(company.Phone);

            leftY = top + 11;
            foreach (string line in addr.Where(l => l.Trim().Length > 0))
            {
                w.Cell(Margin, leftY, half, 5, line, 10);
                leftY += 5;
            }
        }
        w.Cell(rightX, top + 12, effW - half, 6, $"Invoice #: {invoice.InvoiceNumber}", 10, align: Align.Right);
        w.Cell(rightX, top + 18, effW - half, 6, $"Date: {invoice.Date:yyyy-MM-dd}", 10, align: Align.Right);
        // 2.11: a paid invoice says so at the top, under the date.
        if (invoice.Paid)
            w.Cell(rightX, top + 25, effW - half, 8, "PAID", 16, bold: true, align: Align.Right, color: Green);

        double y = Math.Max(leftY + 3, invoice.Paid ? top + 35 : top + 28);
        w.Line(Margin, y, Margin + effW, y, XColor.FromArgb(180, 180, 180));
        y += 5;

        // ---- Bill To ----
        w.Cell(Margin, y, effW, 6, "Bill To:", 10, bold: true);
        y += 6 + 1;
        var c = invoice.Customer ?? new Customer();
        var bill = new List<string> { c.Name };
        if (!string.IsNullOrEmpty(c.Attn)) bill.Add($"Attn: {c.Attn}");
        if (!string.IsNullOrEmpty(c.Address)) bill.Add(c.Address);
        string cityLine = string.Join(", ", new[] { c.City, c.State, c.ZipCode }.Where(p => !string.IsNullOrEmpty(p)));
        if (cityLine.Length > 0) bill.Add(cityLine);
        foreach (string line in bill)
        {
            w.Cell(Margin, y, effW, 5.5, line, 10);
            y += 5.5;
        }
        y += 7;

        // ---- line items ----
        double colNum = effW * 0.08, colDesc = effW * 0.44, colQty = effW * 0.11, colUp = effW * 0.18;
        double colTot = effW - colNum - colDesc - colQty - colUp;

        double Header(double hy)
        {
            w.Fill(Margin, hy, effW, 7.5, Navy);
            var white = XColors.White;
            double x = Margin;
            w.Cell(x, hy, colNum, 7.5, "Line #", 9, bold: true, align: Align.Center, color: white); x += colNum;
            w.Cell(x, hy, colDesc, 7.5, "Description", 9, bold: true, color: white); x += colDesc;
            w.Cell(x, hy, colQty, 7.5, "Qty", 9, bold: true, align: Align.Center, color: white); x += colQty;
            w.Cell(x, hy, colUp, 7.5, "Unit Price", 9, bold: true, align: Align.Right, color: white); x += colUp;
            w.Cell(x, hy, colTot, 7.5, "Total", 9, bold: true, align: Align.Right, color: white);
            return hy + 7.5;
        }
        y = Header(y);

        int n = 0;
        foreach (var item in invoice.Lines)
        {
            n++;
            var wrapped = w.Wrap(item.Description ?? "", colDesc - 2 * CellMargin, 10, bold: false);
            if (wrapped.Count == 0) wrapped.Add("");
            // 2.5: service dates as a smaller grey line under the description.
            string? service = item.ServiceText;
            double rowH = Math.Max(RowMinH, wrapped.Count * LineH + (service is null ? 0 : ServiceH) + RowPad);
            if (y + rowH > PageH - FooterReserve)
            {
                w.NewPage();
                y = Header(Margin);
            }

            w.Fill(Margin, y, effW, rowH, n % 2 == 0 ? XColor.FromArgb(249, 250, 251) : XColors.White);
            w.Line(Margin, y + rowH, Margin + effW, y + rowH, XColor.FromArgb(220, 220, 220));

            double ty = y + RowPad / 2, x0 = Margin;
            w.Cell(x0, ty, colNum, LineH, n.ToString(), 10, align: Align.Center);
            for (int i = 0; i < wrapped.Count; i++)
                w.Cell(x0 + colNum, ty + i * LineH, colDesc, LineH, wrapped[i], 10);
            if (service is not null)
                w.Cell(x0 + colNum, ty + wrapped.Count * LineH, colDesc, ServiceH, service, 8.5, color: XColor.FromArgb(100, 100, 100));
            double xq = x0 + colNum + colDesc;
            w.Cell(xq, ty, colQty, LineH, PyMath.G(item.Quantity), 10, align: Align.Center);
            w.Cell(xq + colQty, ty, colUp, LineH, PyMath.Dollars(item.UnitPrice), 10, align: Align.Right);
            w.Cell(xq + colQty + colUp, ty, colTot, LineH, PyMath.Dollars(item.Amount), 10, align: Align.Right);
            y += rowH;
        }
        y += 5;

        // ---- totals ----
        // Labels are right-aligned to the Unit Price column's right edge, so a long payment
        // label grows to the left; the short labels sit exactly where 1.x put them.
        double labelRight = Margin + effW - colTot, valueX = labelRight;
        var totals = TotalRows(invoice);
        string? paidInFull = PaidInFullText(invoice);
        double totalsH = totals.Sum(r => r.Bold ? 7.0 : 6.0) + (paidInFull is null ? 0 : 8);
        if (y + totalsH > PageH - FooterReserve) { w.NewPage(); y = Margin; }
        foreach (var row in totals)
        {
            double h = row.Bold ? 7 : 6, size = row.Bold ? 11 : 10;
            if (y + h > PageH - FooterReserve) { w.NewPage(); y = Margin; }   // more payments than a page holds
            var color = row.Paid ? Green : (XColor?)null;
            w.Cell(Margin, y, labelRight - Margin, h, row.Label, size, bold: row.Bold, align: Align.Right, color: color);
            w.Cell(valueX, y, colTot, h, row.Amount, size, bold: row.Bold, align: Align.Right, color: color);
            y += h;
        }
        if (paidInFull is not null)
        {
            if (y + 8 > PageH - FooterReserve) { w.NewPage(); y = Margin; }
            y += 2;
            w.Cell(Margin, y, effW, 6, paidInFull, 10, bold: true, align: Align.Right, color: Green);
            y += 6;
        }
        y += 8;

        // ---- notes and terms ----
        if (!string.IsNullOrEmpty(invoice.Notes))
        {
            var noteLines = w.Wrap(invoice.Notes, effW - 2 * CellMargin, 9, bold: false);
            if (noteLines.Count == 0) noteLines.Add("");
            if (y + 5 + noteLines.Count * 5 + 3 > PageH - FooterReserve) { w.NewPage(); y = Margin; }
            w.Cell(Margin, y, effW, 5, "Notes:", 9, bold: true);
            y += 5;
            foreach (string line in noteLines)
            {
                w.Cell(Margin, y, effW, 5, line, 9);
                y += 5;
            }
            y += 3;
        }

        var gray = XColor.FromArgb(80, 80, 80);
        if (!string.IsNullOrEmpty(invoice.Term1) || !string.IsNullOrEmpty(invoice.Term2))
            if (y + 10 > PageH - FooterReserve) { w.NewPage(); y = Margin; }
        if (!string.IsNullOrEmpty(invoice.Term1)) { w.Cell(Margin, y, effW, 5, invoice.Term1, 9, color: gray); y += 5; }
        if (!string.IsNullOrEmpty(invoice.Term2)) { w.Cell(Margin, y, effW, 5, invoice.Term2, 9, color: gray); y += 5; }

        // ---- 2.10: pay online (Stripe) ----
        if (ShowsPayOnline(invoice, payUrl))
        {
            var urlLines = w.Wrap(payUrl, effW - 2 * CellMargin, 9, bold: false);
            if (y + 6 + 5 + urlLines.Count * 5 > PageH - FooterReserve) { w.NewPage(); y = Margin; }
            y += 6;
            w.Cell(Margin, y, effW, 5, $"Pay online by card or bank: {PyMath.Dollars(invoice.BalanceDue)} due", 10, bold: true, color: Navy);
            y += 5;
            foreach (string line in urlLines)
            {
                w.Cell(Margin, y, effW, 5, line, 9, color: Navy);
                y += 5;
            }
        }

        // ---- footer, last page only ----
        w.Cell(Margin, PageH - 20, effW, 10, "Thank You for Your Business!", 11, bold: true, align: Align.Center);

        w.Finish();
        using var ms = new MemoryStream();
        doc.Save(ms, closeStream: false);
        return ms.ToArray();
    }
}
