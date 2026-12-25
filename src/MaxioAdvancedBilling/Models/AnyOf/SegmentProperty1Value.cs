using System;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization;
using MaxioAdvancedBilling.Core.Extensions;
using MaxioAdvancedBilling.Core.Models;

namespace MaxioAdvancedBilling.Models.AnyOf;

/// <summary>
/// A value that will occur in your events that you want to bill upon. The type of the value depends on the property type in the related event based billing metric.
/// </summary>
[JsonConverter(typeof(SegmentProperty1ValueConverter))]
public record SegmentProperty1Value
{
    private readonly Optional<string> _stringValue;

    private readonly Optional<int> _intValue;

    private readonly Optional<double> _doubleValue;

    private readonly Optional<bool> _boolValue;

    private readonly Optional<UnknownArm> _unknownValue;

    private SegmentProperty1Value(Optional<string> stringValue,
        Optional<int> intValue,
        Optional<double> doubleValue,
        Optional<bool> boolValue,
        Optional<UnknownArm> unknownValue)
    {
        _stringValue = stringValue;
        _intValue = intValue;
        _doubleValue = doubleValue;
        _boolValue = boolValue;
        _unknownValue = unknownValue;
    }

    public static SegmentProperty1Value String(string value) =>
        new(Optional<string>.Some(value), default, default, default, default);

    public static SegmentProperty1Value Int(int value) =>
        new(default, Optional<int>.Some(value), default, default, default);

    public static SegmentProperty1Value Double(double value) =>
        new(default, default, Optional<double>.Some(value), default, default);

    public static SegmentProperty1Value Bool(bool value) =>
        new(default, default, default, Optional<bool>.Some(value), default);

    internal static SegmentProperty1Value Unknown(JsonElement value) =>
        new(default, default, default, default, Optional<UnknownArm>.Some(new UnknownArm(value)));

    public bool TryGetString([NotNullWhen(true)] out string? value) => _stringValue.TryGetValue(out value);

    public bool TryGetInt(out int value) => _intValue.TryGetValue(out value);

    public bool TryGetDouble(out double value) => _doubleValue.TryGetValue(out value);

    public bool TryGetBool(out bool value) => _boolValue.TryGetValue(out value);

    public bool TryGetUnknown(out JsonElement value) => _unknownValue.TryGetValue(out value);

    public static implicit operator SegmentProperty1Value(string value) => String(value);

    public static implicit operator SegmentProperty1Value(int value) => Int(value);

    public static implicit operator SegmentProperty1Value(double value) => Double(value);

    public static implicit operator SegmentProperty1Value(bool value) => Bool(value);

    public TResult Match<TResult>(Func<string, TResult> onString,
        Func<int, TResult> onInt,
        Func<double, TResult> onDouble,
        Func<bool, TResult> onBool,
        Func<JsonElement, TResult> otherwise) =>
        this switch
        {
            _ when TryGetString(out var stringValue) => onString(stringValue),
            _ when TryGetInt(out var intValue) => onInt(intValue),
            _ when TryGetDouble(out var doubleValue) => onDouble(doubleValue),
            _ when TryGetBool(out var boolValue) => onBool(boolValue),
            _ when TryGetUnknown(out var unknownValue) => otherwise(unknownValue),
            _ => throw new InvalidOperationException($"{nameof(SegmentProperty1Value)} holds no value.")
        };

    public void Match(Action<string> onString,
        Action<int> onInt,
        Action<double> onDouble,
        Action<bool> onBool,
        Action<JsonElement> otherwise)
    {
        if (TryGetString(out var stringValue)) onString(stringValue);
        else if (TryGetInt(out var intValue)) onInt(intValue);
        else if (TryGetDouble(out var doubleValue)) onDouble(doubleValue);
        else if (TryGetBool(out var boolValue)) onBool(boolValue);
        else if (TryGetUnknown(out var unknownValue)) otherwise(unknownValue);
        else throw new InvalidOperationException($"{nameof(SegmentProperty1Value)} holds no value.");
    }

    public virtual bool Equals(SegmentProperty1Value? other)
    {
        if (ReferenceEquals(this, other))
            return true;

        if (other is null || EqualityContract != other.EqualityContract)
            return false;

        return this switch
        {
            _ when TryGetString(out var value) => other.TryGetString(out var otherValue)
                && value.ValueEquals(otherValue),
            _ when TryGetInt(out var value) => other.TryGetInt(out var otherValue)
                && value.ValueEquals(otherValue),
            _ when TryGetDouble(out var value) => other.TryGetDouble(out var otherValue)
                && value.ValueEquals(otherValue),
            _ when TryGetBool(out var value) => other.TryGetBool(out var otherValue)
                && value.ValueEquals(otherValue),
            _ when TryGetUnknown(out var value) => other.TryGetUnknown(out var otherValue)
                && value.ValueEquals(otherValue),
            _ => false
        };
    }

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(EqualityContract);

        if (TryGetString(out var stringValue))
        {
            hash.Add(0);
            hash.AddValue(stringValue);
        }
        else if (TryGetInt(out var intValue))
        {
            hash.Add(1);
            hash.AddValue(intValue);
        }
        else if (TryGetDouble(out var doubleValue))
        {
            hash.Add(2);
            hash.AddValue(doubleValue);
        }
        else if (TryGetBool(out var boolValue))
        {
            hash.Add(3);
            hash.AddValue(boolValue);
        }
        else if (TryGetUnknown(out var unknownValue))
        {
            hash.Add(4);
            hash.AddValue(unknownValue);
        }

        return hash.ToHashCode();
    }
}

file sealed class SegmentProperty1ValueConverter : JsonConverter<SegmentProperty1Value>
{
    public override SegmentProperty1Value Read(ref Utf8JsonReader reader,
        Type typeToConvert,
        JsonSerializerOptions options)
    {
        using var doc = JsonDocument.ParseValue(ref reader);
        var root = doc.RootElement;
        if (root.ValueKind == JsonValueKind.String)
        {
            var value = root.GetString()!;
            return SegmentProperty1Value.String(value);
        }
        if (root.ValueKind == JsonValueKind.Number)
        {
            if (root.TryGetInt32(out var intValue))
            {
                return SegmentProperty1Value.Int(intValue);
            }
        }
        if (JsonSerializer.TryDeserialize<double>(root, options, out var doubleValue))
        {
            return SegmentProperty1Value.Double(doubleValue);
        }
        if (JsonSerializer.TryDeserialize<bool>(root, options, out var boolValue))
        {
            return SegmentProperty1Value.Bool(boolValue);
        }
        return SegmentProperty1Value.Unknown(root);
    }

    public override void Write(Utf8JsonWriter writer, SegmentProperty1Value value, JsonSerializerOptions options)
    {
        if (value.TryGetString(out var stringValue))
        {
            JsonSerializer.Serialize(writer, stringValue, options);
        }
        else if (value.TryGetInt(out var intValue))
        {
            JsonSerializer.Serialize(writer, intValue, options);
        }
        else if (value.TryGetDouble(out var doubleValue))
        {
            JsonSerializer.Serialize(writer, doubleValue, options);
        }
        else if (value.TryGetBool(out var boolValue))
        {
            JsonSerializer.Serialize(writer, boolValue, options);
        }
        else if (value.TryGetUnknown(out var unknownValue))
        {
            unknownValue.WriteTo(writer);
        }
        else
        {
            throw new JsonException($"{nameof(SegmentProperty1Value)} contains no valid value to serialize.");
        }
    }
}
