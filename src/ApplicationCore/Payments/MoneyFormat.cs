using System;
using System.Globalization;

namespace Microsoft.eShopWeb.ApplicationCore.Payments;

/// <summary>ISO-4217 minor-unit handling for amounts sent to the payment processor.</summary>
public static class MoneyFormat
{
    private static readonly string[] ZeroDecimalCurrencies =
        { "BIF", "CLP", "DJF", "GNF", "ISK", "JPY", "KMF", "KRW", "PYG", "RWF", "UGX", "VND", "VUV", "XAF", "XOF", "XPF" };
    private static readonly string[] ThreeDecimalCurrencies = { "BHD", "IQD", "JOD", "KWD", "LYD", "OMR", "TND" };

    public static int MinorUnits(string currency)
    {
        var code = currency.ToUpperInvariant();
        if (Array.IndexOf(ZeroDecimalCurrencies, code) >= 0) return 0;
        if (Array.IndexOf(ThreeDecimalCurrencies, code) >= 0) return 3;
        return 2;
    }

    /// <summary>True when the amount has no more decimals than the currency allows (nothing would be rounded away).</summary>
    public static bool IsRepresentable(decimal amount, string currency) =>
        decimal.Round(amount, MinorUnits(currency)) == amount;

    public static string Format(decimal amount, string currency)
    {
        var units = MinorUnits(currency);
        var format = units == 0 ? "0" : "0." + new string('0', units);
        return decimal.Round(amount, units).ToString(format, CultureInfo.InvariantCulture);
    }

    public static decimal? Parse(string? value) =>
        decimal.TryParse(value, NumberStyles.Number, CultureInfo.InvariantCulture, out var d) ? d : null;
}
