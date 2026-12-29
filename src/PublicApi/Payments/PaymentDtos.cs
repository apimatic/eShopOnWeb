using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public class BillingAddressInput
{
    public string? AddressLine1 { get; set; }
    public string? AddressLine2 { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    /// <summary>ISO 3166-1 alpha-2, e.g. US.</summary>
    public string? CountryCode { get; set; }
}

/// <summary>Raw card details. Held in memory for the duration of one request only - never stored or logged.</summary>
public class CardInput
{
    public string? Name { get; set; }
    public string? Number { get; set; }
    /// <summary>YYYY-MM (MM/YY and MM/YYYY are accepted too).</summary>
    public string? Expiry { get; set; }
    public string? SecurityCode { get; set; }
    public BillingAddressInput? BillingAddress { get; set; }

    public bool HasAnyCardData => !string.IsNullOrWhiteSpace(Number) || !string.IsNullOrWhiteSpace(Expiry)
                                  || !string.IsNullOrWhiteSpace(SecurityCode);

    /// <summary>Validates shape only (never echoes values) and returns the digits-only number and YYYY-MM expiry.</summary>
    public (string Number, string Expiry, string? Cvc) Validated()
    {
        var number = Regex.Replace(Number ?? "", @"[\s-]", "");
        if (!Regex.IsMatch(number, @"^\d{13,19}$"))
            throw new PaymentException(400, "invalid_card", "Card number must be 13-19 digits.");
        var expiry = NormalizeExpiry(Expiry);
        var cvc = string.IsNullOrWhiteSpace(SecurityCode) ? null : SecurityCode.Trim();
        if (cvc is not null && !Regex.IsMatch(cvc, @"^\d{3,4}$"))
            throw new PaymentException(400, "invalid_card", "Security code must be 3 or 4 digits.");
        if (BillingAddress is not null && string.IsNullOrWhiteSpace(BillingAddress.CountryCode))
            throw new PaymentException(400, "invalid_card", "billingAddress.countryCode is required when a billing address is given.");
        return (number, expiry, cvc);
    }

    private static string NormalizeExpiry(string? raw)
    {
        var e = (raw ?? "").Trim();
        var m = Regex.Match(e, @"^(\d{4})-(\d{2})$");
        if (!m.Success) m = Regex.Match(e, @"^(?<m>\d{1,2})/(?<y>\d{2}|\d{4})$");
        string year, month;
        if (Regex.IsMatch(e, @"^\d{4}-\d{2}$")) { year = e[..4]; month = e[5..]; }
        else if (m.Success && m.Groups["m"].Success)
        {
            month = m.Groups["m"].Value.PadLeft(2, '0');
            year = m.Groups["y"].Value.Length == 2 ? "20" + m.Groups["y"].Value : m.Groups["y"].Value;
        }
        else throw new PaymentException(400, "invalid_card", "Expiry must be YYYY-MM.");
        if (!int.TryParse(month, out var mm) || mm is < 1 or > 12)
            throw new PaymentException(400, "invalid_card", "Expiry month must be 01-12.");
        return $"{year}-{month}";
    }
}

public class SaveCardRequest : CardInput
{
    /// <summary>Alternative: card details nested under "card".</summary>
    public CardInput? Card { get; set; }
    public CardInput Effective => Card is { HasAnyCardData: true } ? Card : this;
}

public class PayRequest : SaveCardRequest
{
    /// <summary>Pay with one of the shopper's saved cards instead of card details.</summary>
    public string? PaymentMethodId { get; set; }
}

public class OrderLineInput
{
    public int CatalogItemId { get; set; }
    public int Quantity { get; set; } = 1;
}

public class ShipToInput
{
    public string? Street { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? Country { get; set; }
    public string? ZipCode { get; set; }
}

public class CreateOrderInput
{
    public List<OrderLineInput>? Items { get; set; }
    public ShipToInput? ShipTo { get; set; }
}

public class RefundInput
{
    /// <summary>Amount to refund; omit to refund everything still refundable.</summary>
    public decimal? Amount { get; set; }
    /// <summary>Caller-supplied idempotency key (the Idempotency-Key header works too).</summary>
    public string? IdempotencyKey { get; set; }
    public string? Reason { get; set; }
}
