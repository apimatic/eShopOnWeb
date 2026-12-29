using System;
using System.Globalization;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>PayPal money values are strings; amounts must match the order total to the cent.</summary>
public static class MoneyFormat
{
    // Currencies PayPal handles without minor units.
    private static readonly string[] ZeroDecimal = { "JPY", "HUF", "TWD" };

    public static int Digits(string currency) => Array.IndexOf(ZeroDecimal, currency.ToUpperInvariant()) >= 0 ? 0 : 2;

    public static string Format(decimal amount, string currency)
    {
        var digits = Digits(currency);
        if (decimal.Round(amount, digits) != amount)
            throw new PaymentException(422, "amount_precision", $"The amount has more decimal places than {currency} allows.");
        return amount.ToString("F" + digits, CultureInfo.InvariantCulture);
    }

    public static decimal? Parse(string? value) =>
        decimal.TryParse(value, NumberStyles.Number, CultureInfo.InvariantCulture, out var d) ? d : null;
}
