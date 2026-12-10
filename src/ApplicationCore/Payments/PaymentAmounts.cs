using System;

namespace Microsoft.eShopWeb.ApplicationCore.Payments;

public static class PaymentAmounts
{
    /// <summary>Amounts are charged with two decimal places (catalog prices are stored as decimal(18,2)).</summary>
    public const int DecimalPlaces = 2;

    public static bool HasValidPrecision(decimal amount) => decimal.Round(amount, DecimalPlaces) == amount;

    public static PaymentAmount Create(decimal amount, string currency)
    {
        if (amount <= 0m)
        {
            throw PaymentException.Invalid("The amount must be greater than zero.");
        }

        if (!HasValidPrecision(amount))
        {
            throw PaymentException.Invalid($"The amount must have at most {DecimalPlaces} decimal places.");
        }

        return new PaymentAmount(amount, currency);
    }

    public static bool SameAmount(decimal? a, decimal b) => a is not null && decimal.Round(a.Value, DecimalPlaces) == decimal.Round(b, DecimalPlaces);

    internal static string NewKey() => Guid.NewGuid().ToString("N");
}
