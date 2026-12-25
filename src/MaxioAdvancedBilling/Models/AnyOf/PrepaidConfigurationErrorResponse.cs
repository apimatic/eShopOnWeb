using System;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization;
using MaxioAdvancedBilling.Core.Extensions;
using MaxioAdvancedBilling.Core.Models;

namespace MaxioAdvancedBilling.Models.AnyOf;

[JsonConverter(typeof(PrepaidConfigurationErrorResponseConverter))]
public record PrepaidConfigurationErrorResponse
{
    private readonly Optional<ErrorListResponseModel> _errorListResponseModelValue;

    private readonly Optional<ErrorStringMapResponseModel> _errorStringMapResponseModelValue;

    private readonly Optional<UnknownArm> _unknownValue;

    private PrepaidConfigurationErrorResponse(Optional<ErrorListResponseModel> errorListResponseModelValue,
        Optional<ErrorStringMapResponseModel> errorStringMapResponseModelValue,
        Optional<UnknownArm> unknownValue)
    {
        _errorListResponseModelValue = errorListResponseModelValue;
        _errorStringMapResponseModelValue = errorStringMapResponseModelValue;
        _unknownValue = unknownValue;
    }

    public static PrepaidConfigurationErrorResponse ErrorListResponseModel(ErrorListResponseModel value) =>
        new(Optional<ErrorListResponseModel>.Some(value), default, default);

    public static PrepaidConfigurationErrorResponse ErrorStringMapResponseModel(ErrorStringMapResponseModel value) =>
        new(default, Optional<ErrorStringMapResponseModel>.Some(value), default);

    internal static PrepaidConfigurationErrorResponse Unknown(JsonElement value) =>
        new(default, default, Optional<UnknownArm>.Some(new UnknownArm(value)));

    public bool TryGetErrorListResponseModel([NotNullWhen(true)] out ErrorListResponseModel? value) =>
        _errorListResponseModelValue.TryGetValue(out value);

    public bool TryGetErrorStringMapResponseModel([NotNullWhen(true)] out ErrorStringMapResponseModel? value) =>
        _errorStringMapResponseModelValue.TryGetValue(out value);

    public bool TryGetUnknown(out JsonElement value) => _unknownValue.TryGetValue(out value);

    public static implicit operator PrepaidConfigurationErrorResponse(ErrorListResponseModel value) =>
        ErrorListResponseModel(value);

    public static implicit operator PrepaidConfigurationErrorResponse(ErrorStringMapResponseModel value) =>
        ErrorStringMapResponseModel(value);

    public TResult Match<TResult>(Func<ErrorListResponseModel, TResult> onErrorListResponseModel,
        Func<ErrorStringMapResponseModel, TResult> onErrorStringMapResponseModel,
        Func<JsonElement, TResult> otherwise) =>
        this switch
        {
            _ when TryGetErrorListResponseModel(out var errorListResponseModelValue) => onErrorListResponseModel(
                errorListResponseModelValue),
            _ when TryGetErrorStringMapResponseModel(
                out var errorStringMapResponseModelValue) => onErrorStringMapResponseModel(
                errorStringMapResponseModelValue),
            _ when TryGetUnknown(out var unknownValue) => otherwise(unknownValue),
            _ => throw new InvalidOperationException($"{nameof(PrepaidConfigurationErrorResponse)} holds no value.")
        };

    public void Match(Action<ErrorListResponseModel> onErrorListResponseModel,
        Action<ErrorStringMapResponseModel> onErrorStringMapResponseModel,
        Action<JsonElement> otherwise)
    {
        if (TryGetErrorListResponseModel(out var errorListResponseModelValue)) onErrorListResponseModel(
            errorListResponseModelValue);
        else if (TryGetErrorStringMapResponseModel(
            out var errorStringMapResponseModelValue)) onErrorStringMapResponseModel(errorStringMapResponseModelValue);
        else if (TryGetUnknown(out var unknownValue)) otherwise(unknownValue);
        else throw new InvalidOperationException($"{nameof(PrepaidConfigurationErrorResponse)} holds no value.");
    }

    public virtual bool Equals(PrepaidConfigurationErrorResponse? other)
    {
        if (ReferenceEquals(this, other))
            return true;

        if (other is null || EqualityContract != other.EqualityContract)
            return false;

        return this switch
        {
            _ when TryGetErrorListResponseModel(out var value) => other.TryGetErrorListResponseModel(out var otherValue)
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

        if (TryGetErrorListResponseModel(out var errorListResponseModelValue))
        {
            hash.Add(0);
            hash.AddValue(errorListResponseModelValue);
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

file sealed class PrepaidConfigurationErrorResponseConverter : JsonConverter<PrepaidConfigurationErrorResponse>
{
    public override PrepaidConfigurationErrorResponse Read(ref Utf8JsonReader reader,
        Type typeToConvert,
        JsonSerializerOptions options)
    {
        using var doc = JsonDocument.ParseValue(ref reader);
        var root = doc.RootElement;
        if (JsonSerializer.TryDeserialize<ErrorListResponseModel>(root, options, out var errorListResponseModelValue))
        {
            return PrepaidConfigurationErrorResponse.ErrorListResponseModel(errorListResponseModelValue);
        }
        if (JsonSerializer.TryDeserialize<ErrorStringMapResponseModel>(
            root,
            options,
            out var errorStringMapResponseModelValue))
        {
            return PrepaidConfigurationErrorResponse.ErrorStringMapResponseModel(errorStringMapResponseModelValue);
        }
        return PrepaidConfigurationErrorResponse.Unknown(root);
    }

    public override void Write(Utf8JsonWriter writer,
        PrepaidConfigurationErrorResponse value,
        JsonSerializerOptions options)
    {
        if (value.TryGetErrorListResponseModel(out var errorListResponseModelValue))
        {
            JsonSerializer.Serialize(writer, errorListResponseModelValue, options);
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
            throw new JsonException(
                $"{nameof(PrepaidConfigurationErrorResponse)} contains no valid value to serialize.");
        }
    }
}
