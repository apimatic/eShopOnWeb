using System;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization;
using MaxioAdvancedBilling.Core.Extensions;
using MaxioAdvancedBilling.Core.Models;

namespace MaxioAdvancedBilling.Models.AnyOf;

[JsonConverter(typeof(RefundPrepaymentErrorResponseConverter))]
public record RefundPrepaymentErrorResponse
{
    private readonly Optional<RefundPrepaymentAggregatedErrorsResponse> _refundPrepaymentAggregatedErrorsResponseValue;

    private readonly Optional<ErrorStringMapResponseModel> _errorStringMapResponseModelValue;

    private readonly Optional<UnknownArm> _unknownValue;

    private RefundPrepaymentErrorResponse(Optional<RefundPrepaymentAggregatedErrorsResponse> refundPrepaymentAggregatedErrorsResponseValue,
        Optional<ErrorStringMapResponseModel> errorStringMapResponseModelValue,
        Optional<UnknownArm> unknownValue)
    {
        _refundPrepaymentAggregatedErrorsResponseValue = refundPrepaymentAggregatedErrorsResponseValue;
        _errorStringMapResponseModelValue = errorStringMapResponseModelValue;
        _unknownValue = unknownValue;
    }

    public static RefundPrepaymentErrorResponse RefundPrepaymentAggregatedErrorsResponse(RefundPrepaymentAggregatedErrorsResponse value) =>
        new(Optional<RefundPrepaymentAggregatedErrorsResponse>.Some(value), default, default);

    public static RefundPrepaymentErrorResponse ErrorStringMapResponseModel(ErrorStringMapResponseModel value) =>
        new(default, Optional<ErrorStringMapResponseModel>.Some(value), default);

    internal static RefundPrepaymentErrorResponse Unknown(JsonElement value) =>
        new(default, default, Optional<UnknownArm>.Some(new UnknownArm(value)));

    public bool TryGetRefundPrepaymentAggregatedErrorsResponse([NotNullWhen(true)] out RefundPrepaymentAggregatedErrorsResponse? value) =>
        _refundPrepaymentAggregatedErrorsResponseValue.TryGetValue(out value);

    public bool TryGetErrorStringMapResponseModel([NotNullWhen(true)] out ErrorStringMapResponseModel? value) =>
        _errorStringMapResponseModelValue.TryGetValue(out value);

    public bool TryGetUnknown(out JsonElement value) => _unknownValue.TryGetValue(out value);

    public static implicit operator RefundPrepaymentErrorResponse(RefundPrepaymentAggregatedErrorsResponse value) =>
        RefundPrepaymentAggregatedErrorsResponse(value);

    public static implicit operator RefundPrepaymentErrorResponse(ErrorStringMapResponseModel value) =>
        ErrorStringMapResponseModel(value);

    public TResult Match<TResult>(Func<RefundPrepaymentAggregatedErrorsResponse, TResult> onRefundPrepaymentAggregatedErrorsResponse,
        Func<ErrorStringMapResponseModel, TResult> onErrorStringMapResponseModel,
        Func<JsonElement, TResult> otherwise) =>
        this switch
        {
            _ when TryGetRefundPrepaymentAggregatedErrorsResponse(
                out var refundPrepaymentAggregatedErrorsResponseValue) => onRefundPrepaymentAggregatedErrorsResponse(
                refundPrepaymentAggregatedErrorsResponseValue),
            _ when TryGetErrorStringMapResponseModel(
                out var errorStringMapResponseModelValue) => onErrorStringMapResponseModel(
                errorStringMapResponseModelValue),
            _ when TryGetUnknown(out var unknownValue) => otherwise(unknownValue),
            _ => throw new InvalidOperationException($"{nameof(RefundPrepaymentErrorResponse)} holds no value.")
        };

    public void Match(Action<RefundPrepaymentAggregatedErrorsResponse> onRefundPrepaymentAggregatedErrorsResponse,
        Action<ErrorStringMapResponseModel> onErrorStringMapResponseModel,
        Action<JsonElement> otherwise)
    {
        if (TryGetRefundPrepaymentAggregatedErrorsResponse(
            out var refundPrepaymentAggregatedErrorsResponseValue)) onRefundPrepaymentAggregatedErrorsResponse(
            refundPrepaymentAggregatedErrorsResponseValue);
        else if (TryGetErrorStringMapResponseModel(
            out var errorStringMapResponseModelValue)) onErrorStringMapResponseModel(errorStringMapResponseModelValue);
        else if (TryGetUnknown(out var unknownValue)) otherwise(unknownValue);
        else throw new InvalidOperationException($"{nameof(RefundPrepaymentErrorResponse)} holds no value.");
    }

    public virtual bool Equals(RefundPrepaymentErrorResponse? other)
    {
        if (ReferenceEquals(this, other))
            return true;

        if (other is null || EqualityContract != other.EqualityContract)
            return false;

        return this switch
        {
            _ when TryGetRefundPrepaymentAggregatedErrorsResponse(
                out var value) => other.TryGetRefundPrepaymentAggregatedErrorsResponse(out var otherValue)
                && value.ValueEquals(otherValue),
            _ when TryGetErrorStringMapResponseModel(out var value) => other.TryGetErrorStringMapResponseModel(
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

        if (TryGetRefundPrepaymentAggregatedErrorsResponse(out var refundPrepaymentAggregatedErrorsResponseValue))
        {
            hash.Add(0);
            hash.AddValue(refundPrepaymentAggregatedErrorsResponseValue);
        }
        else if (TryGetErrorStringMapResponseModel(out var errorStringMapResponseModelValue))
        {
            hash.Add(1);
            hash.AddValue(errorStringMapResponseModelValue);
        }
        else if (TryGetUnknown(out var unknownValue))
        {
            hash.Add(2);
            hash.AddValue(unknownValue);
        }

        return hash.ToHashCode();
    }
}

file sealed class RefundPrepaymentErrorResponseConverter : JsonConverter<RefundPrepaymentErrorResponse>
{
    public override RefundPrepaymentErrorResponse Read(ref Utf8JsonReader reader,
        Type typeToConvert,
        JsonSerializerOptions options)
    {
        using var doc = JsonDocument.ParseValue(ref reader);
        var root = doc.RootElement;
        if (JsonSerializer.TryDeserialize<RefundPrepaymentAggregatedErrorsResponse>(
            root,
            options,
            out var refundPrepaymentAggregatedErrorsResponseValue))
        {
            return RefundPrepaymentErrorResponse.RefundPrepaymentAggregatedErrorsResponse(
                refundPrepaymentAggregatedErrorsResponseValue);
        }
        if (JsonSerializer.TryDeserialize<ErrorStringMapResponseModel>(
            root,
            options,
            out var errorStringMapResponseModelValue))
        {
            return RefundPrepaymentErrorResponse.ErrorStringMapResponseModel(errorStringMapResponseModelValue);
        }
        return RefundPrepaymentErrorResponse.Unknown(root);
    }

    public override void Write(Utf8JsonWriter writer,
        RefundPrepaymentErrorResponse value,
        JsonSerializerOptions options)
    {
        if (value.TryGetRefundPrepaymentAggregatedErrorsResponse(out var refundPrepaymentAggregatedErrorsResponseValue))
        {
            JsonSerializer.Serialize(writer, refundPrepaymentAggregatedErrorsResponseValue, options);
        }
        else if (value.TryGetErrorStringMapResponseModel(out var errorStringMapResponseModelValue))
        {
            JsonSerializer.Serialize(writer, errorStringMapResponseModelValue, options);
        }
        else if (value.TryGetUnknown(out var unknownValue))
        {
            unknownValue.WriteTo(writer);
        }
        else
        {
            throw new JsonException($"{nameof(RefundPrepaymentErrorResponse)} contains no valid value to serialize.");
        }
    }
}
