using System;
using System.Buffers.Text;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
#if !NET
using System.Globalization;
using System.Linq;
using System.Numerics;
#endif
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MaxioAdvancedBilling.Core.Extensions;

internal static class JsonSerializerExtensions
{
#if NET
    private static readonly JsonSerializerOptions WebWriteOptions = JsonSerializerOptions.Web;
#else
    private static readonly JsonSerializerOptions WebWriteOptions =
        RuntimeEnvironment.Runtime.StartsWith(".NET Framework", StringComparison.Ordinal)
            ? new(JsonSerializerDefaults.Web)
            {
                Converters = { new RoundTripDoubleConverter(), new RoundTripSingleConverter() },
            }
            : JsonSerializerOptions.Web;
#endif

    private static readonly ConcurrentDictionary<Type, JsonSerializerOptions> WebOptionsCache = new();

    private static readonly JsonSerializerOptions WebReadOptions =
        new(JsonSerializerDefaults.Web) { RespectNullableAnnotations = true };

    private static readonly ConcurrentDictionary<Type, JsonSerializerOptions> WebReadOptionsCache = new();

    extension(JsonConverter? converter)
    {
        public JsonSerializerOptions ToWebOptions() =>
            converter is null
                ? WebWriteOptions
                : WebOptionsCache.GetOrAdd(converter.GetType(),
                    _ => new JsonSerializerOptions(WebWriteOptions) { Converters = { converter } });

        public JsonSerializerOptions ToWebReadOptions() =>
            converter is null
                ? WebReadOptions
                : WebReadOptionsCache.GetOrAdd(converter.GetType(),
                    _ => new JsonSerializerOptions(JsonSerializerDefaults.Web)
                    {
                        RespectNullableAnnotations = true,
                        Converters = { converter },
                    });
    }

    extension(JsonSerializerOptions)
    {
        public static JsonSerializerOptions WebRead => WebReadOptions;

        public static JsonSerializerOptions WebWrite => WebWriteOptions;
    }

    extension(JsonSerializer)
    {
        public static bool TryDeserialize<T>(JsonElement element, JsonSerializerOptions options,
            [NotNullWhen(true)] out T? result)
        {
            try
            {
                var deserialized = element.Deserialize<T>(options);
                if (deserialized is null)
                {
                    result = default;
                    return false;
                }

                result = deserialized;
                return true;
            }
            catch (Exception ex) when (ex is JsonException or NotSupportedException or ArgumentNullException)
            {
                result = default;
                return false;
            }
        }
    }

    extension(JsonElement element)
    {
        public T DeserializeNonNull<T>(JsonSerializerOptions options) =>
            element.Deserialize<T>(options)
            ?? throw new JsonException($"{typeof(T).Name} cannot be read from a JSON null.");

        public int GetDeepHashCode()
        {
            var hash = new HashCode();
            hash.Add((int)element.ValueKind);

            switch (element.ValueKind)
            {
                case JsonValueKind.Number:
                    hash.Add(NumberHashCode(JsonMarshal.GetRawUtf8Value(element)));
                    break;

                case JsonValueKind.String:
                    hash.Add(element.GetString());
                    break;

                case JsonValueKind.Array:
                    foreach (var item in element.EnumerateArray())
                        hash.Add(item.GetDeepHashCode());
                    break;

                case JsonValueKind.Object:
                    var properties = 0;
                    foreach (var property in element.EnumerateObject())
                        properties = unchecked(properties + HashCode.Combine(property.Name, property.Value.GetDeepHashCode()));

                    hash.Add(properties);
                    break;
            }

            return hash.ToHashCode();
        }
    }

    private static int NumberHashCode(ReadOnlySpan<byte> number)
    {
        var exponentStart = number.IndexOfAny((byte)'e', (byte)'E');
        var mantissa = exponentStart < 0 ? number : number.Slice(0, exponentStart);
        var exponent = exponentStart >= 0 && Utf8Parser.TryParse(number.Slice(exponentStart + 1), out int parsed, out _)
            ? parsed
            : 0;

        var hash = new HashCode();
        var hasSignificantDigit = false;
        var pendingZeros = 0;
        var afterPoint = false;

        foreach (var character in mantissa)
        {
            if (character == (byte)'-')
                continue;

            if (character == (byte)'.')
            {
                afterPoint = true;
                continue;
            }

            if (afterPoint)
                exponent--;

            if (character == (byte)'0')
            {
                if (hasSignificantDigit)
                    pendingZeros++;

                continue;
            }

            for (; pendingZeros > 0; pendingZeros--)
                hash.Add((byte)'0');

            hash.Add(character);
            hasSignificantDigit = true;
        }

        if (!hasSignificantDigit)
            return 0;

        hash.Add(exponent + pendingZeros);
        hash.Add(number[0] == (byte)'-');
        return hash.ToHashCode();
    }

    extension(Utf8JsonWriter writer)
    {
        public void WriteUnwritten(JsonElement value, ISet<string> written)
        {
            foreach (var property in value.EnumerateObject())
            {
                if (written.Add(property.Name))
                    property.WriteTo(writer);
            }
        }

        public void WriteUnwritten(IEnumerable<KeyValuePair<string, JsonElement>> extras, ISet<string> written)
        {
            foreach (var pair in extras)
            {
                if (!written.Add(pair.Key))
                    continue;

                writer.WritePropertyName(pair.Key);
                pair.Value.WriteTo(writer);
            }
        }
    }
}

#if !NET
file sealed class RoundTripDoubleConverter : JsonConverter<double>
{
    public override double Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        reader.GetDouble();

    public override void Write(Utf8JsonWriter writer, double value, JsonSerializerOptions options)
    {
        if (double.IsNaN(value) || double.IsInfinity(value))
            writer.WriteNumberValue(value);
        else
            writer.WriteRawValue(RoundTripNumber.Text(value), skipInputValidation: true);
    }

    public override double ReadAsPropertyName(ref Utf8JsonReader reader, Type typeToConvert,
        JsonSerializerOptions options) =>
        reader.GetString() is { } name
        && double.TryParse(name, NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
            ? value
            : throw new JsonException("Expected a property name that is a number.");

    public override void WriteAsPropertyName(Utf8JsonWriter writer, double value, JsonSerializerOptions options) =>
        writer.WritePropertyName(RoundTripNumber.Text(value));
}

file sealed class RoundTripSingleConverter : JsonConverter<float>
{
    public override float Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        reader.GetSingle();

    public override void Write(Utf8JsonWriter writer, float value, JsonSerializerOptions options)
    {
        if (float.IsNaN(value) || float.IsInfinity(value))
            writer.WriteNumberValue(value);
        else
            writer.WriteRawValue(RoundTripNumber.Text(value), skipInputValidation: true);
    }

    public override float ReadAsPropertyName(ref Utf8JsonReader reader, Type typeToConvert,
        JsonSerializerOptions options) =>
        reader.GetString() is { } name
        && float.TryParse(name, NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
            ? value
            : throw new JsonException("Expected a property name that is a number.");

    public override void WriteAsPropertyName(Utf8JsonWriter writer, float value, JsonSerializerOptions options) =>
        writer.WritePropertyName(RoundTripNumber.Text(value));
}

file static class RoundTripNumber
{
    private static readonly string[] ShorterDoubleFormats = ["G15", "G16"];
    private static readonly string[] ShorterSingleFormats = ["G6", "G7", "G8"];

    public static string Text(double value)
    {
        var bits = BitConverter.DoubleToInt64Bits(value);
        var biasedExponent = (int)((bits >> 52) & 0x7FF);
        var fraction = bits & 0xFFFFFFFFFFFFF;
        if (biasedExponent == 0 && fraction == 0)
            return bits < 0 ? "-0" : "0";

        var mantissa = biasedExponent == 0 ? fraction : fraction | (1L << 52);
        var exponent = Math.Max(biasedExponent, 1) - 1075;
        var lowerGapIsHalf = fraction == 0 && biasedExponent > 1;

        return ShorterDoubleFormats
                   .Select(format => value.ToString(format, CultureInfo.InvariantCulture))
                   .FirstOrDefault(text => ReadsBackAs(text, mantissa, exponent, lowerGapIsHalf))
               ?? value.ToString("G17", CultureInfo.InvariantCulture);
    }

    public static string Text(float value)
    {
        var bits = BitConverter.ToInt32(BitConverter.GetBytes(value), 0);
        var biasedExponent = (bits >> 23) & 0xFF;
        var fraction = bits & 0x7FFFFF;
        if (biasedExponent == 0 && fraction == 0)
            return bits < 0 ? "-0" : "0";

        var mantissa = biasedExponent == 0 ? fraction : fraction | (1 << 23);
        var exponent = Math.Max(biasedExponent, 1) - 150;
        var lowerGapIsHalf = fraction == 0 && biasedExponent > 1;

        return ShorterSingleFormats
                   .Select(format => value.ToString(format, CultureInfo.InvariantCulture))
                   .FirstOrDefault(text => ReadsBackAs(text, mantissa, exponent, lowerGapIsHalf))
               ?? value.ToString("G9", CultureInfo.InvariantCulture);
    }

    private static bool ReadsBackAs(string text, long mantissa, int exponent, bool lowerGapIsHalf)
    {
        var exponentAt = text.IndexOf('E');
        var significand = exponentAt < 0 ? text : text.Substring(0, exponentAt);
        var pointAt = significand.IndexOf('.');
        var digits = BigInteger.Parse(significand.Replace(".", string.Empty).TrimStart('-'), CultureInfo.InvariantCulture);
        var scale = (exponentAt < 0
                        ? 0
                        : int.Parse(text.Substring(exponentAt + 1), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture))
                    - (pointAt < 0 ? 0 : significand.Length - pointAt - 1);

        var shift = 2 - exponent;
        var numerator = digits * BigInteger.Pow(10, Math.Max(scale, 0)) * BigInteger.Pow(2, Math.Max(shift, 0));
        var denominator = BigInteger.Pow(10, Math.Max(-scale, 0)) * BigInteger.Pow(2, Math.Max(-shift, 0));
        var upper = (4 * (BigInteger)mantissa + 2) * denominator;
        var lower = (4 * (BigInteger)mantissa - (lowerGapIsHalf ? 1 : 2)) * denominator;

        return (mantissa & 1) == 0
            ? numerator >= lower && numerator <= upper
            : numerator > lower && numerator < upper;
    }
}
#endif
