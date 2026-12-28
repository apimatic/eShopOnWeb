using System;
using System.Linq;
using System.Text.RegularExpressions;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public class BillingAddressDto
{
    public string? AddressLine1 { get; set; }
    public string? AddressLine2 { get; set; }
    public string? AdminArea1 { get; set; }
    public string? AdminArea2 { get; set; }
    public string? PostalCode { get; set; }
    public string? CountryCode { get; set; }

    internal PayPalServerSdk.Models.Address? ToSdk() =>
        string.IsNullOrWhiteSpace(CountryCode) ? null : new PayPalServerSdk.Models.Address
        {
            AddressLine1 = AddressLine1, AddressLine2 = AddressLine2, AdminArea1 = AdminArea1,
            AdminArea2 = AdminArea2, PostalCode = PostalCode, CountryCode = CountryCode!.Trim().ToUpperInvariant()
        };
}

/// <summary>
/// Card details of one request. Lives in memory only: passed to PayPal and dropped. Never stored or logged;
/// <see cref="ToString"/> is deliberately blank so an accidental log line cannot print it.
/// </summary>
public class CardDetails
{
    public string? Name { get; set; }
    public string? Number { get; set; }
    /// <summary>YYYY-MM, MM/YY or MM/YYYY.</summary>
    public string? Expiry { get; set; }
    public string? SecurityCode { get; set; }
    public BillingAddressDto? BillingAddress { get; set; }

    // Accepted aliases, so either common spelling of a card payload works.
    public string? CardNumber { set => Number ??= value; }
    public string? CardholderName { set => Name ??= value; }
    public string? Cvv { set => SecurityCode ??= value; }
    public string? Cvc { set => SecurityCode ??= value; }
    public string? ExpiryMonth { get; set; }
    public string? ExpiryYear { get; set; }

    public override string ToString() => "[card details redacted]";

    internal bool Present => !string.IsNullOrWhiteSpace(Number);

    internal string NormalizedNumber => new string((Number ?? "").Where(char.IsDigit).ToArray());

    /// <summary>Validates shape only (the message never echoes a value) and returns the expiry as YYYY-MM.</summary>
    internal string Validate(bool requireSecurityCode)
    {
        var n = NormalizedNumber;
        if (n.Length is < 12 or > 19) throw PaymentException.Invalid("card.number must be 12-19 digits.");
        var e = (Expiry ?? "").Trim();
        if (e.Length == 0 && int.TryParse(ExpiryMonth, out var em) && int.TryParse(ExpiryYear, out var ey))
            e = $"{(ey < 100 ? 2000 + ey : ey):D4}-{em:D2}";
        string norm;
        var m = Regex.Match(e, @"^(\d{4})-(\d{2})$");
        if (m.Success) norm = e;
        else if ((m = Regex.Match(e, @"^(\d{2})/(\d{2}|\d{4})$")).Success)
            norm = (m.Groups[2].Length == 2 ? "20" + m.Groups[2].Value : m.Groups[2].Value) + "-" + m.Groups[1].Value;
        else throw PaymentException.Invalid("card.expiry must be YYYY-MM, MM/YY or MM/YYYY.");
        var month = int.Parse(norm.Substring(5, 2));
        if (month is < 1 or > 12) throw PaymentException.Invalid("card.expiry has an invalid month.");
        if (requireSecurityCode && !Regex.IsMatch(SecurityCode ?? "", @"^\d{3,4}$"))
            throw PaymentException.Invalid("card.securityCode must be 3-4 digits.");
        return norm;
    }
}
