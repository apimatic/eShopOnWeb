using System;
using System.Globalization;
using PayPalServerSdk.Models;

namespace Microsoft.eShopWeb.Infrastructure.Payments;

public static class PayPalMoney
{
    private static readonly string[] ZeroDecimal = { "JPY", "HUF", "TWD" };

    public static int Exponent(string currency) => Array.IndexOf(ZeroDecimal, currency.ToUpperInvariant()) >= 0 ? 0 : 2;

    public static decimal Round(decimal value, string currency) =>
        Math.Round(value, Exponent(currency), MidpointRounding.AwayFromZero);

    public static string Format(decimal value, string currency) =>
        Round(value, currency).ToString("F" + Exponent(currency), CultureInfo.InvariantCulture);

    public static Money ToMoney(decimal value, string currency) =>
        new() { CurrencyCode = currency.ToUpperInvariant(), Value = Format(value, currency) };

    public static decimal? Parse(string? value) =>
        decimal.TryParse(value, NumberStyles.Number, CultureInfo.InvariantCulture, out var d) ? d : null;

    public static decimal? Parse(Money? money) => Parse(money?.Value);

    public static bool SameAmount(Money? money, decimal expected, string currency) =>
        money is not null
        && string.Equals(money.CurrencyCode, currency, StringComparison.OrdinalIgnoreCase)
        && Parse(money) is { } v && Round(v, currency) == Round(expected, currency);
}
