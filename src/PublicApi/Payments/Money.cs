using System;
using System.Globalization;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>Amount helpers. PayPal money values are decimal strings; comparisons are done in minor units.</summary>
public static class Money
{
    private static int Exponent(string currency) => currency.ToUpperInvariant() switch
    {
        "JPY" or "HUF" or "TWD" => 0,
        _ => 2
    };

    public static decimal Round(decimal value, string currency) =>
        Math.Round(value, Exponent(currency), MidpointRounding.AwayFromZero);

    public static string ToWire(decimal value, string currency) =>
        Round(value, currency).ToString("F" + Exponent(currency), CultureInfo.InvariantCulture);

    public static long ToMinor(decimal value, string currency) =>
        (long)Math.Round(value * (decimal)Math.Pow(10, Exponent(currency)), 0, MidpointRounding.AwayFromZero);

    public static bool TryParse(string? wire, out decimal value) =>
        decimal.TryParse(wire, NumberStyles.Number, CultureInfo.InvariantCulture, out value);

    public static decimal? ParseOrNull(string? wire) => TryParse(wire, out var v) ? v : null;
}
