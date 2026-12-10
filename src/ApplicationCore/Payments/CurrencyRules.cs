using System;
using System.Collections.Generic;
using System.Globalization;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;

namespace Microsoft.eShopWeb.ApplicationCore.Payments;

/// <summary>
/// Minor-unit rules for the configured currency, so the amount the provider holds is the order total to the cent.
/// </summary>
public static class CurrencyRules
{
    // Currencies the provider does not treat as fractional.
    private static readonly HashSet<string> ZeroDecimal = new(StringComparer.OrdinalIgnoreCase) { "HUF", "JPY", "TWD" };

    public static int DecimalPlaces(string currency) => ZeroDecimal.Contains(currency) ? 0 : 2;

    /// <summary>Wire format of an amount (invariant culture, fixed number of decimals).</summary>
    public static string Format(decimal amount, string currency) =>
        amount.ToString(DecimalPlaces(currency) == 0 ? "0" : "0.00", CultureInfo.InvariantCulture);

    public static decimal Parse(string? value) =>
        decimal.TryParse(value, NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed) ? parsed : 0m;

    public static decimal? TryParse(string? value) =>
        decimal.TryParse(value, NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed) ? parsed : null;

    /// <summary>Rejects amounts that are not positive or carry more precision than the currency allows.</summary>
    public static void EnsureValidAmount(decimal amount, string currency, string what)
    {
        if (amount <= 0)
        {
            throw new PaymentValidationException($"{what} must be greater than zero.");
        }
        if (decimal.Round(amount, DecimalPlaces(currency)) != amount)
        {
            throw new PaymentValidationException($"{what} {amount} has more decimal places than {currency} allows ({DecimalPlaces(currency)}).");
        }
    }
}
