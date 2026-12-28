using System;
using System.Linq;
using System.Net;
using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>
/// Card details as received over the wire. Held only for the duration of one request; never persisted or logged
/// (ToString is overridden so an accidental log call cannot print it).
/// </summary>
public class CardInput
{
    public string? Number { get; set; }
    public string? Expiry { get; set; }
    public int? ExpiryMonth { get; set; }
    public int? ExpiryYear { get; set; }
    public string? SecurityCode { get; set; }
    public string? Name { get; set; }

    // Accepted aliases for the same fields.
    [JsonPropertyName("cardNumber")] public string? CardNumber { set => Number ??= value; }
    [JsonPropertyName("cvv")] public string? Cvv { set => SecurityCode ??= value; }
    [JsonPropertyName("cvc")] public string? Cvc { set => SecurityCode ??= value; }
    [JsonPropertyName("cardholderName")] public string? CardholderName { set => Name ??= value; }

    public bool HasAny => !string.IsNullOrWhiteSpace(Number) || !string.IsNullOrWhiteSpace(Expiry) || ExpiryMonth is not null || !string.IsNullOrWhiteSpace(SecurityCode);

    /// <summary>Validates shape and returns (digits-only number, YYYY-MM expiry). Error messages never echo card values.</summary>
    public (string Number, string Expiry) Normalize()
    {
        var number = new string((Number ?? "").Where(char.IsDigit).ToArray());
        if (number.Length is < 12 or > 19) throw Bad("card number is missing or malformed");
        if (string.IsNullOrWhiteSpace(SecurityCode) || SecurityCode!.Length is < 3 or > 4 || !SecurityCode.All(char.IsDigit))
            throw Bad("security code is missing or malformed");

        int month, year;
        if (ExpiryMonth is not null && ExpiryYear is not null) { month = ExpiryMonth.Value; year = ExpiryYear.Value; }
        else
        {
            var e = (Expiry ?? "").Trim();
            var parts = e.Split('-', '/');
            if (parts.Length != 2 || !int.TryParse(parts[0], out var a) || !int.TryParse(parts[1], out var b))
                throw Bad("expiry must be YYYY-MM or MM/YY");
            if (parts[0].Length == 4) { year = a; month = b; } else { month = a; year = b; }
        }
        if (year < 100) year += 2000;
        if (month is < 1 or > 12 || year < 2000 || year > 2200) throw Bad("expiry is invalid");
        var today = DateTime.UtcNow;
        if (year < today.Year || (year == today.Year && month < today.Month)) throw Bad("card has expired");
        return (number, $"{year:D4}-{month:D2}");
    }

    private static PaymentException Bad(string what) => new(HttpStatusCode.BadRequest, "Invalid card: " + what + ".");

    public override string ToString() => "CardInput(redacted)";
}
