namespace ProfitDjinn.Core.Rules;

/// <summary>
/// 2.14. How a meter's unit price is written in a form: to the cent, or up to 4 decimal places for a
/// rate such as 0.035 that cents would round. Meter prices are refused beyond 4 places, so this text
/// always reads back as the same price.
/// </summary>
public static class MeterPrice
{
    public static string Text(double p)
    {
        if (PyMath.Round(p, 2) == PyMath.Round(p, 4)) return PyMath.JsToFixedText(p, 2);
        return PyMath.JsToFixedText(p, 4).TrimEnd('0');
    }
}
