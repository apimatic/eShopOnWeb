using System;
using System.Globalization;

namespace MaxioAdvancedBilling.Core.Extensions;

internal static class DateTimeOffsetExtensions
{
    // Use the "r" standard format specifier (RFC1123 pattern).
    // DateTimeStyles.AssumeUniversal | AdjustToUniversal ensures parsed times are treated as UTC.
    private const string Rfc1123Format = "r";
    private const string Iso8601Format = "yyyy-MM-ddTHH:mm:ss.fff'Z'";
    private const string DateFormat = "yyyy-MM-dd";
    private const DateTimeStyles Styles = DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal;

    private const long MinUnixSeconds = -62135596800;
    private const long MaxUnixSeconds = 253402300799;

    extension(DateTimeOffset)
    {
        public static DateTimeOffset FromRfc1123(string dateString) =>
            DateTimeOffset.ParseExact(dateString, Rfc1123Format, CultureInfo.InvariantCulture, Styles);

        // Permissive RFC 3339 / ISO 8601 parse — accepts any precision and any UTC offset.
        public static DateTimeOffset FromIso8601(string dateString) =>
            DateTimeOffset.Parse(dateString, CultureInfo.InvariantCulture, Styles);

        public static DateTimeOffset FromUnixTimestamp(string dateString) =>
            DateTimeOffset.FromUnixTimeSeconds(
                long.Parse(dateString, NumberStyles.Integer, CultureInfo.InvariantCulture));

        public static DateTimeOffset FromDate(string dateString) =>
            DateTimeOffset.ParseExact(dateString, DateFormat, CultureInfo.InvariantCulture, Styles);

        public static bool TryFromRfc1123(string dateString, out DateTimeOffset value) =>
            DateTimeOffset.TryParseExact(dateString, Rfc1123Format, CultureInfo.InvariantCulture, Styles, out value);

        public static bool TryFromIso8601(string dateString, out DateTimeOffset value) =>
            DateTimeOffset.TryParse(dateString, CultureInfo.InvariantCulture, Styles, out value);

        public static bool TryFromDate(string dateString, out DateTimeOffset value) =>
            DateTimeOffset.TryParseExact(dateString, DateFormat, CultureInfo.InvariantCulture, Styles, out value);

        public static bool TryFromUnixTimeSeconds(long seconds, out DateTimeOffset value)
        {
            if (seconds < MinUnixSeconds || seconds > MaxUnixSeconds)
            {
                value = default;
                return false;
            }

            value = DateTimeOffset.FromUnixTimeSeconds(seconds);
            return true;
        }
    }

    extension(DateTimeOffset dateTimeOffset)
    {
        public string ToRfc1123() =>
            dateTimeOffset.ToUniversalTime().ToString(Rfc1123Format, CultureInfo.InvariantCulture);

        public string ToIso8601() =>
            dateTimeOffset.ToUniversalTime().ToString(Iso8601Format, CultureInfo.InvariantCulture);

        public string ToDate() =>
            dateTimeOffset.ToString(DateFormat, CultureInfo.InvariantCulture);
    }
}
