using System;
using System.Globalization;

namespace Microsoft.eShopWeb.ApplicationCore.Common;

public static class Money
{
    public static int DecimalPlaces(string? currency)
    {
        return (currency ?? string.Empty).Trim().ToUpperInvariant() switch
        {
            "BIF" or "CLP" or "DJF" or "GNF" or "JPY" or "KMF" or "KRW" or "MGA" or "PYG" or "RWF" or "UGX" or "VND" or "VUV" or "XAF" or "XOF" or "XPF" => 0,
            "BHD" or "IQD" or "JOD" or "KWD" or "LYD" or "OMR" or "TND" => 3,
            _ => 2
        };
    }

    public static decimal Round(decimal amount, string? currency)
    {
        return decimal.Round(amount, DecimalPlaces(currency), MidpointRounding.AwayFromZero);
    }

    public static string Format(decimal amount, string? currency)
    {
        var decimals = DecimalPlaces(currency);
        return decimal.Round(amount, decimals, MidpointRounding.AwayFromZero)
            .ToString("F" + decimals.ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);
    }

    public static decimal Parse(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return 0m;
        }

        return decimal.TryParse(value, NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : 0m;
    }
}
