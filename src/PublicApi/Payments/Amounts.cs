using System;
using System.Collections.Generic;
using System.Globalization;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public static class Amounts
{
    // Currencies PayPal handles without minor units.
    private static readonly HashSet<string> ZeroDecimal = new(StringComparer.OrdinalIgnoreCase) { "JPY", "HUF", "TWD" };

    public static int Decimals(string currency) => ZeroDecimal.Contains(currency) ? 0 : 2;

    public static decimal Round(decimal amount, string currency) =>
        Math.Round(amount, Decimals(currency), MidpointRounding.AwayFromZero);

    public static string Format(decimal amount, string currency) =>
        Round(amount, currency).ToString("F" + Decimals(currency), CultureInfo.InvariantCulture);

    public static decimal? Parse(string? value) =>
        decimal.TryParse(value, NumberStyles.Number, CultureInfo.InvariantCulture, out var d) ? d : null;
}
