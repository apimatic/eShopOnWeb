using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization;
using MaxioAdvancedBilling.Core.Extensions;
using MaxioAdvancedBilling.Core.Models;

namespace MaxioAdvancedBilling.Models.AnyOf;

[JsonConverter(typeof(ErrorsCustomerErrorResponseConverter))]
public record ErrorsCustomerErrorResponse
{
    private readonly Optional<CustomerError> _customerErrorValue;

    private readonly Optional<IReadOnlyList<string>> _listOfStringValue;

    private readonly Optional<UnknownArm> _unknownValue;

    private ErrorsCustomerErrorResponse(Optional<CustomerError> customerErrorValue,
        Optional<IReadOnlyList<string>> listOfStringValue,
        Optional<UnknownArm> unknownValue)
    {
        _customerErrorValue = customerErrorValue;
        _listOfStringValue = listOfStringValue;
        _unknownValue = unknownValue;
    }

    public static ErrorsCustomerErrorResponse CustomerError(CustomerError value) =>
        new(Optional<CustomerError>.Some(value), default, default);

    public static ErrorsCustomerErrorResponse ListOfString(IReadOnlyList<string> value) =>
        new(default, Optional<IReadOnlyList<string>>.Some(value), default);

    internal static ErrorsCustomerErrorResponse Unknown(JsonElement value) =>
        new(default, default, Optional<UnknownArm>.Some(new UnknownArm(value)));

    public bool TryGetCustomerError([NotNullWhen(true)] out CustomerError? value) =>
        _customerErrorValue.TryGetValue(out value);

    public bool TryGetListOfString([NotNullWhen(true)] out IReadOnlyList<string>? value) =>
        _listOfStringValue.TryGetValue(out value);

    public bool TryGetUnknown(out JsonElement value) => _unknownValue.TryGetValue(out value);

    public static implicit operator ErrorsCustomerErrorResponse(CustomerError value) => CustomerError(value);

    public TResult Match<TResult>(Func<CustomerError, TResult> onCustomerError,
        Func<IReadOnlyList<string>, TResult> onListOfString,
        Func<JsonElement, TResult> otherwise) =>
        this switch
        {
            _ when TryGetCustomerError(out var customerErrorValue) => onCustomerError(customerErrorValue),
            _ when TryGetListOfString(out var listOfStringValue) => onListOfString(listOfStringValue),
            _ when TryGetUnknown(out var unknownValue) => otherwise(unknownValue),
            _ => throw new InvalidOperationException($"{nameof(ErrorsCustomerErrorResponse)} holds no value.")
        };

    public void Match(Action<CustomerError> onCustomerError,
        Action<IReadOnlyList<string>> onListOfString,
        Action<JsonElement> otherwise)
    {
        if (TryGetCustomerError(out var customerErrorValue)) onCustomerError(customerErrorValue);
        else if (TryGetListOfString(out var listOfStringValue)) onListOfString(listOfStringValue);
        else if (TryGetUnknown(out var unknownValue)) otherwise(unknownValue);
        else throw new InvalidOperationException($"{nameof(ErrorsCustomerErrorResponse)} holds no value.");
    }

    public virtual bool Equals(ErrorsCustomerErrorResponse? other)
    {
        if (ReferenceEquals(this, other))
            return true;

        if (other is null || EqualityContract != other.EqualityContract)
            return false;

        return this switch
        {
            _ when TryGetCustomerError(out var value) => other.TryGetCustomerError(out var otherValue)
                && value.ValueEquals(otherValue),
            _ when TryGetListOfString(out var value) => other.TryGetListOfString(out var otherValue)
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

        if (TryGetCustomerError(out var customerErrorValue))
        {
            hash.Add(0);
            hash.AddValue(customerErrorValue);
        }
        else if (TryGetListOfString(out var listOfStringValue))
        {
            hash.Add(1);
            hash.AddValue(listOfStringValue);
        }
        else if (TryGetUnknown(out var unknownValue))
        {
            hash.Add(2);
            hash.AddValue(unknownValue);
        }

        return hash.ToHashCode();
    }
}

file sealed class ErrorsCustomerErrorResponseConverter : JsonConverter<ErrorsCustomerErrorResponse>
{
    public override ErrorsCustomerErrorResponse Read(ref Utf8JsonReader reader,
        Type typeToConvert,
        JsonSerializerOptions options)
    {
        using var doc = JsonDocument.ParseValue(ref reader);
        var root = doc.RootElement;
        if (JsonSerializer.TryDeserialize<CustomerError>(root, options, out var customerErrorValue))
        {
            return ErrorsCustomerErrorResponse.CustomerError(customerErrorValue);
        }
        if (JsonSerializer.TryDeserialize<IReadOnlyList<string>>(root, options, out var listOfStringValue))
        {
            return ErrorsCustomerErrorResponse.ListOfString(listOfStringValue);
        }
        return ErrorsCustomerErrorResponse.Unknown(root);
    }

    public override void Write(Utf8JsonWriter writer, ErrorsCustomerErrorResponse value, JsonSerializerOptions options)
    {
        if (value.TryGetCustomerError(out var customerErrorValue))
        {
            JsonSerializer.Serialize(writer, customerErrorValue, options);
        }
        else if (value.TryGetListOfString(out var listOfStringValue))
        {
            JsonSerializer.Serialize(writer, listOfStringValue, options);
        }
        else if (value.TryGetUnknown(out var unknownValue))
        {
            unknownValue.WriteTo(writer);
        }
        else
        {
            throw new JsonException($"{nameof(ErrorsCustomerErrorResponse)} contains no valid value to serialize.");
        }
    }
}
