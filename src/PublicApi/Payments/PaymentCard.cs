using System;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>
/// Card details as received on a request. They live only for the duration of the request: they are never persisted,
/// never logged, and <see cref="ToString"/> deliberately reveals nothing.
/// </summary>
public class PaymentCard
{
    public string? CardholderName { get; set; }
    public string? Number { get; set; }
    public int ExpiryMonth { get; set; }
    public int ExpiryYear { get; set; }
    public string? SecurityCode { get; set; }

    public override string ToString() => "PaymentCard(redacted)";

    public string NormalizedNumber => new string((Number ?? string.Empty).Where(char.IsDigit).ToArray());
    public string Last4 => NormalizedNumber.Length >= 4 ? NormalizedNumber[^4..] : string.Empty;
    public string Expiry => $"{ExpiryYear:0000}-{ExpiryMonth:00}";

    /// <summary>Validates shape only (PayPal decides everything else). Messages never echo the input.</summary>
    public void Validate(bool requireSecurityCode = true)
    {
        var raw = Number ?? string.Empty;
        if (raw.Any(c => !char.IsDigit(c) && c != ' ' && c != '-'))
            throw PaymentException.Invalid("Card number must contain digits only.");
        var n = NormalizedNumber;
        if (n.Length is < 12 or > 19 || !Luhn(n))
            throw PaymentException.Invalid("Card number is not valid.");
        if (ExpiryMonth is < 1 or > 12 || ExpiryYear < 2000 || ExpiryYear > 2100)
            throw PaymentException.Invalid("Card expiry month/year is not valid.");
        var lastDay = new DateTime(ExpiryYear, ExpiryMonth, DateTime.DaysInMonth(ExpiryYear, ExpiryMonth), 23, 59, 59, DateTimeKind.Utc);
        if (lastDay < DateTime.UtcNow)
            throw PaymentException.Invalid("Card has expired.");
        var cvv = SecurityCode ?? string.Empty;
        if (requireSecurityCode && (cvv.Length is < 3 or > 4 || !cvv.All(char.IsDigit)))
            throw PaymentException.Invalid("Card security code is not valid.");
    }

    /// <summary>Keyed, truncated fingerprint of number+expiry used only inside idempotency keys. Never stored.</summary>
    public string Fingerprint(string secret)
    {
        using var h = new HMACSHA256(Encoding.UTF8.GetBytes(secret));
        var mac = h.ComputeHash(Encoding.UTF8.GetBytes(NormalizedNumber + "|" + Expiry));
        return Convert.ToHexString(mac)[..20].ToLowerInvariant();
    }

    private static bool Luhn(string digits)
    {
        var sum = 0;
        var alt = false;
        for (var i = digits.Length - 1; i >= 0; i--)
        {
            var d = digits[i] - '0';
            if (alt) { d *= 2; if (d > 9) d -= 9; }
            sum += d;
            alt = !alt;
        }
        return sum % 10 == 0;
    }
}

internal static class PaymentFormat
{
    public static string Amount(decimal value) => value.ToString("F2", CultureInfo.InvariantCulture);

    public static decimal? ParseAmount(string? value) =>
        decimal.TryParse(value, NumberStyles.Number, CultureInfo.InvariantCulture, out var d) ? d : null;

    public static DateTimeOffset? ParseTime(string? value) =>
        DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var t) ? t : null;

    public static string Hash(string value, int length = 24)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(value));
        return Convert.ToHexString(bytes)[..length].ToLowerInvariant();
    }

    /// <summary>Keeps a PayPalRequestId within the provider's 108 character limit.</summary>
    public static string RequestId(string value) => value.Length <= 108 ? value : value[..60] + "-" + Hash(value, 32);

    public static string Describe(string? brand, string? last4, string? expiry) =>
        $"{(string.IsNullOrWhiteSpace(brand) ? "Card" : brand)} ending {last4}{(string.IsNullOrWhiteSpace(expiry) ? "" : $" (exp {expiry})")}";
}
