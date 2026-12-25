using System;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization;
using MaxioAdvancedBilling.Core.Extensions;
using MaxioAdvancedBilling.Core.Models;

namespace MaxioAdvancedBilling.Models.AnyOf;

[JsonConverter(typeof(PricePointConverter))]
public record PricePoint
{
    private readonly Optional<CreatePrepaidUsageComponentPricePoint> _createPrepaidUsageComponentPricePointValue;

    private readonly Optional<CreateComponentPricePoint> _createComponentPricePointValue;

    private readonly Optional<UnknownArm> _unknownValue;

    private PricePoint(Optional<CreatePrepaidUsageComponentPricePoint> createPrepaidUsageComponentPricePointValue,
        Optional<CreateComponentPricePoint> createComponentPricePointValue,
        Optional<UnknownArm> unknownValue)
    {
        _createPrepaidUsageComponentPricePointValue = createPrepaidUsageComponentPricePointValue;
        _createComponentPricePointValue = createComponentPricePointValue;
        _unknownValue = unknownValue;
    }

    public static PricePoint CreatePrepaidUsageComponentPricePoint(CreatePrepaidUsageComponentPricePoint value) =>
        new(Optional<CreatePrepaidUsageComponentPricePoint>.Some(value), default, default);

    public static PricePoint CreateComponentPricePoint(CreateComponentPricePoint value) =>
        new(default, Optional<CreateComponentPricePoint>.Some(value), default);

    internal static PricePoint Unknown(JsonElement value) =>
        new(default, default, Optional<UnknownArm>.Some(new UnknownArm(value)));

    public bool TryGetCreatePrepaidUsageComponentPricePoint([NotNullWhen(true)] out CreatePrepaidUsageComponentPricePoint? value) =>
        _createPrepaidUsageComponentPricePointValue.TryGetValue(out value);

    public bool TryGetCreateComponentPricePoint([NotNullWhen(true)] out CreateComponentPricePoint? value) =>
        _createComponentPricePointValue.TryGetValue(out value);

    public bool TryGetUnknown(out JsonElement value) => _unknownValue.TryGetValue(out value);

    public static implicit operator PricePoint(CreatePrepaidUsageComponentPricePoint value) =>
        CreatePrepaidUsageComponentPricePoint(value);

    public static implicit operator PricePoint(CreateComponentPricePoint value) => CreateComponentPricePoint(value);

    public TResult Match<TResult>(Func<CreatePrepaidUsageComponentPricePoint, TResult> onCreatePrepaidUsageComponentPricePoint,
        Func<CreateComponentPricePoint, TResult> onCreateComponentPricePoint,
        Func<JsonElement, TResult> otherwise) =>
        this switch
        {
            _ when TryGetCreatePrepaidUsageComponentPricePoint(
                out var createPrepaidUsageComponentPricePointValue) => onCreatePrepaidUsageComponentPricePoint(
                createPrepaidUsageComponentPricePointValue),
            _ when TryGetCreateComponentPricePoint(
                out var createComponentPricePointValue) => onCreateComponentPricePoint(createComponentPricePointValue),
            _ when TryGetUnknown(out var unknownValue) => otherwise(unknownValue),
            _ => throw new InvalidOperationException($"{nameof(PricePoint)} holds no value.")
        };

    public void Match(Action<CreatePrepaidUsageComponentPricePoint> onCreatePrepaidUsageComponentPricePoint,
        Action<CreateComponentPricePoint> onCreateComponentPricePoint,
        Action<JsonElement> otherwise)
    {
        if (TryGetCreatePrepaidUsageComponentPricePoint(
            out var createPrepaidUsageComponentPricePointValue)) onCreatePrepaidUsageComponentPricePoint(
            createPrepaidUsageComponentPricePointValue);
        else if (TryGetCreateComponentPricePoint(out var createComponentPricePointValue)) onCreateComponentPricePoint(
            createComponentPricePointValue);
        else if (TryGetUnknown(out var unknownValue)) otherwise(unknownValue);
        else throw new InvalidOperationException($"{nameof(PricePoint)} holds no value.");
    }

    public virtual bool Equals(PricePoint? other)
    {
        if (ReferenceEquals(this, other))
            return true;

        if (other is null || EqualityContract != other.EqualityContract)
            return false;

        return this switch
        {
            _ when TryGetCreatePrepaidUsageComponentPricePoint(
                out var value) => other.TryGetCreatePrepaidUsageComponentPricePoint(out var otherValue)
                && value.ValueEquals(otherValue),
            _ when TryGetCreateComponentPricePoint(out var value) => other.TryGetCreateComponentPricePoint(
                    out var otherValue)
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

        if (TryGetCreatePrepaidUsageComponentPricePoint(out var createPrepaidUsageComponentPricePointValue))
        {
            hash.Add(0);
            hash.AddValue(createPrepaidUsageComponentPricePointValue);
        }
        else if (TryGetCreateComponentPricePoint(out var createComponentPricePointValue))
        {
            hash.Add(1);
            hash.AddValue(createComponentPricePointValue);
        }
        else if (TryGetUnknown(out var unknownValue))
        {
            hash.Add(2);
            hash.AddValue(unknownValue);
        }

        return hash.ToHashCode();
    }
}

file sealed class PricePointConverter : JsonConverter<PricePoint>
{
    public override PricePoint Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        using var doc = JsonDocument.ParseValue(ref reader);
        var root = doc.RootElement;
        if (JsonSerializer.TryDeserialize<CreatePrepaidUsageComponentPricePoint>(
            root,
            options,
            out var createPrepaidUsageComponentPricePointValue))
        {
            return PricePoint.CreatePrepaidUsageComponentPricePoint(createPrepaidUsageComponentPricePointValue);
        }
        if (JsonSerializer.TryDeserialize<CreateComponentPricePoint>(
            root,
            options,
            out var createComponentPricePointValue))
        {
            return PricePoint.CreateComponentPricePoint(createComponentPricePointValue);
        }
        return PricePoint.Unknown(root);
    }

    public override void Write(Utf8JsonWriter writer, PricePoint value, JsonSerializerOptions options)
    {
        if (value.TryGetCreatePrepaidUsageComponentPricePoint(out var createPrepaidUsageComponentPricePointValue))
        {
            JsonSerializer.Serialize(writer, createPrepaidUsageComponentPricePointValue, options);
        }
        else if (value.TryGetCreateComponentPricePoint(out var createComponentPricePointValue))
        {
            JsonSerializer.Serialize(writer, createComponentPricePointValue, options);
        }
        else if (value.TryGetUnknown(out var unknownValue))
        {
            unknownValue.WriteTo(writer);
        }
        else
        {
            throw new JsonException($"{nameof(PricePoint)} contains no valid value to serialize.");
        }
    }
}
