using System;
using System.Text.RegularExpressions;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public class BillingAddressInput
{
    public string? AddressLine1 { get; set; }
    public string? AddressLine2 { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    public string? CountryCode { get; set; }

    public PayPalServerSdk.Models.Address ToSdk() => new()
    {
        AddressLine1 = AddressLine1,
        AddressLine2 = AddressLine2,
        AdminArea2 = City,
        AdminArea1 = State,
        PostalCode = PostalCode,
        CountryCode = string.IsNullOrWhiteSpace(CountryCode) ? "US" : CountryCode!.Trim().ToUpperInvariant()
    };
}

/// <summary>Card details as received from the caller. Held in memory only for the duration of one request; never persisted or logged.</summary>
public class CardDetails
{
    public string? Name { get; set; }
    public string? Number { get; set; }
    public string? Expiry { get; set; }
    public string? SecurityCode { get; set; }
    public BillingAddressInput? BillingAddress { get; set; }

    // Never let a card end up in a log line or exception message via ToString().
    public override string ToString() => "[card details redacted]";

    public string CleanNumber => Regex.Replace(Number ?? "", @"[\s-]", "");

    /// <summary>Accepts YYYY-MM, MM/YY, MM/YYYY.</summary>
    public string? NormalizedExpiry()
    {
        var e = (Expiry ?? "").Trim();
        var m = Regex.Match(e, @"^(\d{4})-(\d{2})$");
        if (m.Success) return e;
        m = Regex.Match(e, @"^(\d{2})\s*/\s*(\d{2}|\d{4})$");
        if (m.Success)
        {
            var yy = m.Groups[2].Value.Length == 2 ? "20" + m.Groups[2].Value : m.Groups[2].Value;
            return $"{yy}-{m.Groups[1].Value}";
        }
        return null;
    }

    public void Validate()
    {
        if (!Regex.IsMatch(CleanNumber, @"^\d{13,19}$")) throw new PaymentException(400, "Card number is invalid.");
        if (NormalizedExpiry() is not { } ex || !Regex.IsMatch(ex, @"^\d{4}-(0[1-9]|1[0-2])$")) throw new PaymentException(400, "Card expiry must be YYYY-MM or MM/YY.");
        if (!Regex.IsMatch(SecurityCode ?? "", @"^\d{3,4}$")) throw new PaymentException(400, "Card security code is invalid.");
        if (string.IsNullOrWhiteSpace(Name)) throw new PaymentException(400, "Cardholder name is required.");
    }
}
