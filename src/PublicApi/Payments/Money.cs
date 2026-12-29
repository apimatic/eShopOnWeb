using System;
using System.Globalization;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public static class MoneyFormat
{
    // Currencies PayPal accepts without a fractional part.
    private static readonly string[] ZeroDecimal = { "JPY", "HUF", "TWD" };

    public static int Decimals(string currency) => Array.IndexOf(ZeroDecimal, currency.ToUpperInvariant()) >= 0 ? 0 : 2;

    public static decimal Round(decimal amount, string currency) =>
        Math.Round(amount, Decimals(currency), MidpointRounding.AwayFromZero);

    public static string ToWire(decimal amount, string currency) =>
        Round(amount, currency).ToString("F" + Decimals(currency), CultureInfo.InvariantCulture);

    public static decimal? FromWire(string? value) =>
        decimal.TryParse(value, NumberStyles.Number, CultureInfo.InvariantCulture, out var d) ? d : null;
}
