using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization;
using MaxioAdvancedBilling.Core.Extensions;
using MaxioAdvancedBilling.Core.Models;

namespace MaxioAdvancedBilling.Models.AnyOf;

[JsonConverter(typeof(MetafieldsUpdateMetafieldsRequestConverter))]
public record MetafieldsUpdateMetafieldsRequest
{
    private readonly Optional<UpdateMetafield> _updateMetafieldValue;

    private readonly Optional<IReadOnlyList<UpdateMetafield>> _listOfUpdateMetafieldValue;

    private readonly Optional<UnknownArm> _unknownValue;

    private MetafieldsUpdateMetafieldsRequest(Optional<UpdateMetafield> updateMetafieldValue,
        Optional<IReadOnlyList<UpdateMetafield>> listOfUpdateMetafieldValue,
        Optional<UnknownArm> unknownValue)
    {
        _updateMetafieldValue = updateMetafieldValue;
        _listOfUpdateMetafieldValue = listOfUpdateMetafieldValue;
        _unknownValue = unknownValue;
    }

    public static MetafieldsUpdateMetafieldsRequest UpdateMetafield(UpdateMetafield value) =>
        new(Optional<UpdateMetafield>.Some(value), default, default);

    public static MetafieldsUpdateMetafieldsRequest ListOfUpdateMetafield(IReadOnlyList<UpdateMetafield> value) =>
        new(default, Optional<IReadOnlyList<UpdateMetafield>>.Some(value), default);

    internal static MetafieldsUpdateMetafieldsRequest Unknown(JsonElement value) =>
        new(default, default, Optional<UnknownArm>.Some(new UnknownArm(value)));

    public bool TryGetUpdateMetafield([NotNullWhen(true)] out UpdateMetafield? value) =>
        _updateMetafieldValue.TryGetValue(out value);

    public bool TryGetListOfUpdateMetafield([NotNullWhen(true)] out IReadOnlyList<UpdateMetafield>? value) =>
        _listOfUpdateMetafieldValue.TryGetValue(out value);

    public bool TryGetUnknown(out JsonElement value) => _unknownValue.TryGetValue(out value);

    public static implicit operator MetafieldsUpdateMetafieldsRequest(UpdateMetafield value) => UpdateMetafield(value);

    public TResult Match<TResult>(Func<UpdateMetafield, TResult> onUpdateMetafield,
        Func<IReadOnlyList<UpdateMetafield>, TResult> onListOfUpdateMetafield,
        Func<JsonElement, TResult> otherwise) =>
        this switch
        {
            _ when TryGetUpdateMetafield(out var updateMetafieldValue) => onUpdateMetafield(updateMetafieldValue),
            _ when TryGetListOfUpdateMetafield(out var listOfUpdateMetafieldValue) => onListOfUpdateMetafield(
                listOfUpdateMetafieldValue),
            _ when TryGetUnknown(out var unknownValue) => otherwise(unknownValue),
            _ => throw new InvalidOperationException($"{nameof(MetafieldsUpdateMetafieldsRequest)} holds no value.")
        };

    public void Match(Action<UpdateMetafield> onUpdateMetafield,
        Action<IReadOnlyList<UpdateMetafield>> onListOfUpdateMetafield,
        Action<JsonElement> otherwise)
    {
        if (TryGetUpdateMetafield(out var updateMetafieldValue)) onUpdateMetafield(updateMetafieldValue);
        else if (TryGetListOfUpdateMetafield(out var listOfUpdateMetafieldValue)) onListOfUpdateMetafield(
            listOfUpdateMetafieldValue);
        else if (TryGetUnknown(out var unknownValue)) otherwise(unknownValue);
        else throw new InvalidOperationException($"{nameof(MetafieldsUpdateMetafieldsRequest)} holds no value.");
    }

    public virtual bool Equals(MetafieldsUpdateMetafieldsRequest? other)
    {
        if (ReferenceEquals(this, other))
            return true;

        if (other is null || EqualityContract != other.EqualityContract)
            return false;

        return this switch
        {
            _ when TryGetUpdateMetafield(out var value) => other.TryGetUpdateMetafield(out var otherValue)
                && value.ValueEquals(otherValue),
            _ when TryGetListOfUpdateMetafield(out var value) => other.TryGetListOfUpdateMetafield(out var otherValue)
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

        if (TryGetUpdateMetafield(out var updateMetafieldValue))
        {
            hash.Add(0);
            hash.AddValue(updateMetafieldValue);
        }
        else if (TryGetListOfUpdateMetafield(out var listOfUpdateMetafieldValue))
        {
            hash.Add(1);
            hash.AddValue(listOfUpdateMetafieldValue);
        }
        else if (TryGetUnknown(out var unknownValue))
        {
            hash.Add(2);
            hash.AddValue(unknownValue);
        }

        return hash.ToHashCode();
    }
}

file sealed class MetafieldsUpdateMetafieldsRequestConverter : JsonConverter<MetafieldsUpdateMetafieldsRequest>
{
    public override MetafieldsUpdateMetafieldsRequest Read(ref Utf8JsonReader reader,
        Type typeToConvert,
        JsonSerializerOptions options)
    {
        using var doc = JsonDocument.ParseValue(ref reader);
        var root = doc.RootElement;
        if (JsonSerializer.TryDeserialize<UpdateMetafield>(root, options, out var updateMetafieldValue))
        {
            return MetafieldsUpdateMetafieldsRequest.UpdateMetafield(updateMetafieldValue);
        }
        if (JsonSerializer.TryDeserialize<IReadOnlyList<UpdateMetafield>>(
            root,
            options,
            out var listOfUpdateMetafieldValue))
        {
            return MetafieldsUpdateMetafieldsRequest.ListOfUpdateMetafield(listOfUpdateMetafieldValue);
        }
        return MetafieldsUpdateMetafieldsRequest.Unknown(root);
    }

    public override void Write(Utf8JsonWriter writer,
        MetafieldsUpdateMetafieldsRequest value,
        JsonSerializerOptions options)
    {
        if (value.TryGetUpdateMetafield(out var updateMetafieldValue))
        {
            JsonSerializer.Serialize(writer, updateMetafieldValue, options);
        }
        else if (value.TryGetListOfUpdateMetafield(out var listOfUpdateMetafieldValue))
        {
            JsonSerializer.Serialize(writer, listOfUpdateMetafieldValue, options);
        }
        else if (value.TryGetUnknown(out var unknownValue))
        {
            unknownValue.WriteTo(writer);
        }
        else
        {
            throw new JsonException(
                $"{nameof(MetafieldsUpdateMetafieldsRequest)} contains no valid value to serialize.");
        }
    }
}
