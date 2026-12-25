using System;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization;
using MaxioAdvancedBilling.Core.Extensions;
using MaxioAdvancedBilling.Core.Models;

namespace MaxioAdvancedBilling.Models.AnyOf;

[JsonConverter(typeof(CancelSubscriptionErrorResponseConverter))]
public record CancelSubscriptionErrorResponse
{
    private readonly Optional<ErrorListResponseModel> _errorListResponseModelValue;

    private readonly Optional<SingleErrorResponseModel> _singleErrorResponseModelValue;

    private readonly Optional<UnknownArm> _unknownValue;

    private CancelSubscriptionErrorResponse(Optional<ErrorListResponseModel> errorListResponseModelValue,
        Optional<SingleErrorResponseModel> singleErrorResponseModelValue,
        Optional<UnknownArm> unknownValue)
    {
        _errorListResponseModelValue = errorListResponseModelValue;
        _singleErrorResponseModelValue = singleErrorResponseModelValue;
        _unknownValue = unknownValue;
    }

    public static CancelSubscriptionErrorResponse ErrorListResponseModel(ErrorListResponseModel value) =>
        new(Optional<ErrorListResponseModel>.Some(value), default, default);

    public static CancelSubscriptionErrorResponse SingleErrorResponseModel(SingleErrorResponseModel value) =>
        new(default, Optional<SingleErrorResponseModel>.Some(value), default);

    internal static CancelSubscriptionErrorResponse Unknown(JsonElement value) =>
        new(default, default, Optional<UnknownArm>.Some(new UnknownArm(value)));

    public bool TryGetErrorListResponseModel([NotNullWhen(true)] out ErrorListResponseModel? value) =>
        _errorListResponseModelValue.TryGetValue(out value);

    public bool TryGetSingleErrorResponseModel([NotNullWhen(true)] out SingleErrorResponseModel? value) =>
        _singleErrorResponseModelValue.TryGetValue(out value);

    public bool TryGetUnknown(out JsonElement value) => _unknownValue.TryGetValue(out value);

    public static implicit operator CancelSubscriptionErrorResponse(ErrorListResponseModel value) =>
        ErrorListResponseModel(value);

    public static implicit operator CancelSubscriptionErrorResponse(SingleErrorResponseModel value) =>
        SingleErrorResponseModel(value);

    public TResult Match<TResult>(Func<ErrorListResponseModel, TResult> onErrorListResponseModel,
        Func<SingleErrorResponseModel, TResult> onSingleErrorResponseModel,
        Func<JsonElement, TResult> otherwise) =>
        this switch
        {
            _ when TryGetErrorListResponseModel(out var errorListResponseModelValue) => onErrorListResponseModel(
                errorListResponseModelValue),
            _ when TryGetSingleErrorResponseModel(out var singleErrorResponseModelValue) => onSingleErrorResponseModel(
                singleErrorResponseModelValue),
            _ when TryGetUnknown(out var unknownValue) => otherwise(unknownValue),
            _ => throw new InvalidOperationException($"{nameof(CancelSubscriptionErrorResponse)} holds no value.")
        };

    public void Match(Action<ErrorListResponseModel> onErrorListResponseModel,
        Action<SingleErrorResponseModel> onSingleErrorResponseModel,
        Action<JsonElement> otherwise)
    {
        if (TryGetErrorListResponseModel(out var errorListResponseModelValue)) onErrorListResponseModel(
            errorListResponseModelValue);
        else if (TryGetSingleErrorResponseModel(out var singleErrorResponseModelValue)) onSingleErrorResponseModel(
            singleErrorResponseModelValue);
        else if (TryGetUnknown(out var unknownValue)) otherwise(unknownValue);
        else throw new InvalidOperationException($"{nameof(CancelSubscriptionErrorResponse)} holds no value.");
    }

    public virtual bool Equals(CancelSubscriptionErrorResponse? other)
    {
        if (ReferenceEquals(this, other))
            return true;

        if (other is null || EqualityContract != other.EqualityContract)
            return false;

        return this switch
        {
            _ when TryGetErrorListResponseModel(out var value) => other.TryGetErrorListResponseModel(out var otherValue)
                && value.ValueEquals(otherValue),
            _ when TryGetSingleErrorResponseModel(out var value) => other.TryGetSingleErrorResponseModel(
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

        if (TryGetErrorListResponseModel(out var errorListResponseModelValue))
        {
            hash.Add(0);
            hash.AddValue(errorListResponseModelValue);
        }
        else if (TryGetSingleErrorResponseModel(out var singleErrorResponseModelValue))
        {
            hash.Add(1);
            hash.AddValue(singleErrorResponseModelValue);
        }
        else if (TryGetUnknown(out var unknownValue))
        {
            hash.Add(2);
            hash.AddValue(unknownValue);
        }

        return hash.ToHashCode();
    }
}

file sealed class CancelSubscriptionErrorResponseConverter : JsonConverter<CancelSubscriptionErrorResponse>
{
    public override CancelSubscriptionErrorResponse Read(ref Utf8JsonReader reader,
        Type typeToConvert,
        JsonSerializerOptions options)
    {
        using var doc = JsonDocument.ParseValue(ref reader);
        var root = doc.RootElement;
        if (JsonSerializer.TryDeserialize<ErrorListResponseModel>(root, options, out var errorListResponseModelValue))
        {
            return CancelSubscriptionErrorResponse.ErrorListResponseModel(errorListResponseModelValue);
        }
        if (JsonSerializer.TryDeserialize<SingleErrorResponseModel>(
            root,
            options,
            out var singleErrorResponseModelValue))
        {
            return CancelSubscriptionErrorResponse.SingleErrorResponseModel(singleErrorResponseModelValue);
        }
        return CancelSubscriptionErrorResponse.Unknown(root);
    }

    public override void Write(Utf8JsonWriter writer,
        CancelSubscriptionErrorResponse value,
        JsonSerializerOptions options)
    {
        if (value.TryGetErrorListResponseModel(out var errorListResponseModelValue))
        {
            JsonSerializer.Serialize(writer, errorListResponseModelValue, options);
        }
        else if (value.TryGetSingleErrorResponseModel(out var singleErrorResponseModelValue))
        {
            JsonSerializer.Serialize(writer, singleErrorResponseModelValue, options);
        }
        else if (value.TryGetUnknown(out var unknownValue))
        {
            unknownValue.WriteTo(writer);
        }
        else
        {
            throw new JsonException($"{nameof(CancelSubscriptionErrorResponse)} contains no valid value to serialize.");
        }
    }
}
