using System;
using System.Globalization;

namespace Microsoft.eShopWeb.PublicApi.PayPal;

public static class MoneyFormatting
{
    public static string Format(decimal amount, string currency)
    {
        var decimals = ZeroDecimalCurrencies.Contains(currency.ToUpperInvariant()) ? 0 : 2;
        return Math.Round(amount, decimals, MidpointRounding.AwayFromZero).ToString("F" + decimals, CultureInfo.InvariantCulture);
    }

    public static decimal Parse(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return 0m;
        return decimal.TryParse(value, NumberStyles.Number, CultureInfo.InvariantCulture, out var amount) ? amount : 0m;
    }

    private static readonly System.Collections.Generic.HashSet<string> ZeroDecimalCurrencies = new(StringComparer.OrdinalIgnoreCase)
    {
        "BIF", "CLP", "DJF", "GNF", "JPY", "KMF", "KRW", "MGA", "PYG", "RWF", "UGX", "VND", "VUV", "XAF", "XOF", "XPF"
    };
}
