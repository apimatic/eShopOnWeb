using System.Globalization;
using System.Linq;
using Microsoft.eShopWeb.ApplicationCore.Payments;

namespace Microsoft.eShopWeb.PublicApi.PaymentMethodEndpoints;

/// <summary>
/// Card details as a caller sends them. Accepted only to pass straight to PayPal: never stored, never logged
/// (<see cref="ToString"/> is redacted).
/// </summary>
public class CardInput
{
    /// <summary>Card number; spaces and dashes are ignored.</summary>
    public string? Number { get; set; }

    /// <summary>Expiry as <c>YYYY-MM</c> (also accepted: <c>MM/YY</c>, <c>MM/YYYY</c>).</summary>
    public string? Expiry { get; set; }

    /// <summary>CVV/CVC.</summary>
    public string? SecurityCode { get; set; }

    public string? Name { get; set; }

    public BillingAddressInput? BillingAddress { get; set; }

    public override string ToString() => "CardInput { redacted }";

    public CardDetails ToCardDetails()
    {
        var number = new string((Number ?? "").Where(c => c != ' ' && c != '-').ToArray());
        return new CardDetails(number, NormalizeExpiry(Expiry), (SecurityCode ?? "").Trim(),
            string.IsNullOrWhiteSpace(Name) ? null : Name.Trim(),
            BillingAddress?.ToAddress());
    }

    private static string NormalizeExpiry(string? expiry)
    {
        var value = (expiry ?? "").Trim();
        var parts = value.Split('/');
        if (parts.Length == 2 && int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var month) &&
            int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var year))
        {
            if (parts[1].Length == 2) year += 2000;
            return $"{year:0000}-{month:00}";
        }
        return value;
    }
}

public class BillingAddressInput
{
    public string? AddressLine1 { get; set; }
    public string? AddressLine2 { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }

    /// <summary>Two-letter ISO country code.</summary>
    public string? CountryCode { get; set; }

    public CardBillingAddress ToAddress() =>
        new(AddressLine1, AddressLine2, City, State, PostalCode, (CountryCode ?? "").Trim());
}
