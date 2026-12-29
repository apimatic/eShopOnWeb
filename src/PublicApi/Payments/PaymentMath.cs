using System;
using System.Globalization;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public static class PaymentMath
{
    /// <summary>Money amount as PayPal expects it: invariant culture, exactly two decimals.</summary>
    public static string Format(decimal amount) =>
        Math.Round(amount, 2, MidpointRounding.AwayFromZero).ToString("F2", CultureInfo.InvariantCulture);

    public static decimal? Parse(string? value) =>
        decimal.TryParse(value, NumberStyles.Number, CultureInfo.InvariantCulture, out var d) ? d : null;

    public static decimal Round(decimal amount) => Math.Round(amount, 2, MidpointRounding.AwayFromZero);

    public static DateTimeOffset? ParseTime(string? value) =>
        DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var t) ? t : null;

    /// <summary>Card expiry as PayPal expects it (YYYY-MM). Accepts YYYY-MM, MM/YY and MM/YYYY.</summary>
    public static string? NormalizeExpiry(string? expiry)
    {
        if (string.IsNullOrWhiteSpace(expiry)) return null;
        var e = expiry.Trim();
        if (e.Length == 7 && e[4] == '-' && int.TryParse(e[..4], out _) && int.TryParse(e[5..], out var m0) && m0 is >= 1 and <= 12)
            return e;
        var parts = e.Split('/');
        if (parts.Length == 2 && int.TryParse(parts[0], out var mm) && int.TryParse(parts[1], out var yy) && mm is >= 1 and <= 12)
        {
            if (yy < 100) yy += 2000;
            return $"{yy:0000}-{mm:00}";
        }
        return null;
    }

    /// <summary>What is still refundable: captured less every refund that is pending or completed.</summary>
    public static decimal RemainingRefundable(decimal captured, decimal alreadyRefunded) =>
        Math.Max(0m, Round(captured) - Round(alreadyRefunded));
}
