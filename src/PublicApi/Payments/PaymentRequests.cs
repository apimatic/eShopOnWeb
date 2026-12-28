using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public class OrderItemRequest
{
    public int CatalogItemId { get; set; }
    public int Quantity { get; set; }
}

public class ShipToRequest
{
    public string? Street { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? Country { get; set; }
    public string? ZipCode { get; set; }
}

public class PlaceOrderRequest
{
    public List<OrderItemRequest>? Items { get; set; }
    public ShipToRequest? ShipTo { get; set; }
}

/// <summary>Card details as sent by the shopper. Never stored, never logged (ToString is redacted).</summary>
public class CardDto
{
    public string? Name { get; set; }
    public string? Number { get; set; }
    /// <summary>YYYY-MM, MM/YY or MM/YYYY.</summary>
    public string? Expiry { get; set; }
    public string? SecurityCode { get; set; }
    public string? CountryCode { get; set; }
    public string? PostalCode { get; set; }
    public string? AddressLine1 { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }

    public override string ToString() => "CardDto { redacted }";

    public CardInput ToInput()
    {
        var number = new string((Number ?? "").Where(char.IsDigit).ToArray());
        if (number.Length is < 13 or > 19) throw new PaymentException(400, "Card number must have 13-19 digits.");
        var expiry = NormalizeExpiry(Expiry);
        if (!string.IsNullOrWhiteSpace(SecurityCode) && !(SecurityCode.Length is 3 or 4 && SecurityCode.All(char.IsDigit)))
            throw new PaymentException(400, "Security code must be 3-4 digits.");
        var country = string.IsNullOrWhiteSpace(CountryCode) ? "US" : CountryCode.Trim().ToUpperInvariant();
        if (country.Length != 2) throw new PaymentException(400, "countryCode must be a 2-letter ISO country code.");
        return new CardInput(Name, number, expiry, string.IsNullOrWhiteSpace(SecurityCode) ? null : SecurityCode,
            country, PostalCode, AddressLine1, City, State);
    }

    private static string NormalizeExpiry(string? e)
    {
        e = e?.Trim() ?? "";
        int year, month;
        try
        {
            if (e.Length == 7 && e[4] == '-') { year = int.Parse(e[..4], CultureInfo.InvariantCulture); month = int.Parse(e[5..], CultureInfo.InvariantCulture); }
            else if (e.Contains('/'))
            {
                var p = e.Split('/');
                month = int.Parse(p[0], CultureInfo.InvariantCulture); year = int.Parse(p[1], CultureInfo.InvariantCulture);
                if (year < 100) year += 2000;
            }
            else throw new FormatException();
        }
        catch (Exception ex) when (ex is FormatException or IndexOutOfRangeException or OverflowException)
        {
            throw new PaymentException(400, "Expiry must be YYYY-MM, MM/YY or MM/YYYY.");
        }
        if (month is < 1 or > 12) throw new PaymentException(400, "Expiry month must be 1-12.");
        var lastDay = new DateTime(year, month, 1).AddMonths(1);
        if (lastDay <= DateTime.UtcNow) throw new PaymentException(400, "The card has expired.");
        return $"{year:0000}-{month:00}";
    }
}

public class PayRequest
{
    public CardDto? Card { get; set; }
    public string? PaymentMethodId { get; set; }
}

public class RefundRequestBody
{
    public string? IdempotencyKey { get; set; }
    /// <summary>Optional; omitted = refund everything still refundable.</summary>
    public decimal? Amount { get; set; }
}
