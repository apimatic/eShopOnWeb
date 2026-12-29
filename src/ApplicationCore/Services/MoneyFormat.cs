using System;
using System.Globalization;

namespace Microsoft.eShopWeb.ApplicationCore.Services;

/// <summary>Currency-aware amounts: compares and formats to the currency's smallest unit.</summary>
public static class MoneyFormat
{
    private static readonly string[] ZeroDecimal = { "JPY", "HUF", "TWD" };

    public static int Decimals(string currency) =>
        Array.IndexOf(ZeroDecimal, (currency ?? string.Empty).ToUpperInvariant()) >= 0 ? 0 : 2;

    public static decimal Round(decimal value, string currency) =>
        Math.Round(value, Decimals(currency), MidpointRounding.AwayFromZero);

    public static long Minor(decimal value, string currency) =>
        (long)Math.Round(value * (decimal)Math.Pow(10, Decimals(currency)), MidpointRounding.AwayFromZero);

    public static string Format(decimal value, string currency) =>
        Round(value, currency).ToString("F" + Decimals(currency), CultureInfo.InvariantCulture);
}
