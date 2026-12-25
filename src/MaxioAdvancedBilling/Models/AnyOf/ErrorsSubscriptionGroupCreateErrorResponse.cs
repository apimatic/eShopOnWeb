using System;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization;
using MaxioAdvancedBilling.Core.Extensions;
using MaxioAdvancedBilling.Core.Models;

namespace MaxioAdvancedBilling.Models.AnyOf;

[JsonConverter(typeof(ErrorsSubscriptionGroupCreateErrorResponseConverter))]
public record ErrorsSubscriptionGroupCreateErrorResponse
{
    private readonly Optional<SubscriptionGroupMembersArrayError> _subscriptionGroupMembersArrayErrorValue;

    private readonly Optional<SubscriptionGroupSingleError> _subscriptionGroupSingleErrorValue;

    private readonly Optional<string> _stringValue;

    private readonly Optional<UnknownArm> _unknownValue;

    private ErrorsSubscriptionGroupCreateErrorResponse(Optional<SubscriptionGroupMembersArrayError> subscriptionGroupMembersArrayErrorValue,
        Optional<SubscriptionGroupSingleError> subscriptionGroupSingleErrorValue,
        Optional<string> stringValue,
        Optional<UnknownArm> unknownValue)
    {
        _subscriptionGroupMembersArrayErrorValue = subscriptionGroupMembersArrayErrorValue;
        _subscriptionGroupSingleErrorValue = subscriptionGroupSingleErrorValue;
        _stringValue = stringValue;
        _unknownValue = unknownValue;
    }

    public static ErrorsSubscriptionGroupCreateErrorResponse SubscriptionGroupMembersArrayError(SubscriptionGroupMembersArrayError value) =>
        new(Optional<SubscriptionGroupMembersArrayError>.Some(value), default, default, default);

    public static ErrorsSubscriptionGroupCreateErrorResponse SubscriptionGroupSingleError(SubscriptionGroupSingleError value) =>
        new(default, Optional<SubscriptionGroupSingleError>.Some(value), default, default);

    public static ErrorsSubscriptionGroupCreateErrorResponse String(string value) =>
        new(default, default, Optional<string>.Some(value), default);

    internal static ErrorsSubscriptionGroupCreateErrorResponse Unknown(JsonElement value) =>
        new(default, default, default, Optional<UnknownArm>.Some(new UnknownArm(value)));

    public bool TryGetSubscriptionGroupMembersArrayError([NotNullWhen(true)] out SubscriptionGroupMembersArrayError? value) =>
        _subscriptionGroupMembersArrayErrorValue.TryGetValue(out value);

    public bool TryGetSubscriptionGroupSingleError([NotNullWhen(true)] out SubscriptionGroupSingleError? value) =>
        _subscriptionGroupSingleErrorValue.TryGetValue(out value);

    public bool TryGetString([NotNullWhen(true)] out string? value) => _stringValue.TryGetValue(out value);

    public bool TryGetUnknown(out JsonElement value) => _unknownValue.TryGetValue(out value);

    public static implicit operator ErrorsSubscriptionGroupCreateErrorResponse(SubscriptionGroupMembersArrayError value) =>
        SubscriptionGroupMembersArrayError(value);

    public static implicit operator ErrorsSubscriptionGroupCreateErrorResponse(SubscriptionGroupSingleError value) =>
        SubscriptionGroupSingleError(value);

    public static implicit operator ErrorsSubscriptionGroupCreateErrorResponse(string value) => String(value);

    public TResult Match<TResult>(Func<SubscriptionGroupMembersArrayError, TResult> onSubscriptionGroupMembersArrayError,
        Func<SubscriptionGroupSingleError, TResult> onSubscriptionGroupSingleError,
        Func<string, TResult> onString,
        Func<JsonElement, TResult> otherwise) =>
        this switch
        {
            _ when TryGetSubscriptionGroupMembersArrayError(
                out var subscriptionGroupMembersArrayErrorValue) => onSubscriptionGroupMembersArrayError(
                subscriptionGroupMembersArrayErrorValue),
            _ when TryGetSubscriptionGroupSingleError(
                out var subscriptionGroupSingleErrorValue) => onSubscriptionGroupSingleError(
                subscriptionGroupSingleErrorValue),
            _ when TryGetString(out var stringValue) => onString(stringValue),
            _ when TryGetUnknown(out var unknownValue) => otherwise(unknownValue),
            _ => throw new InvalidOperationException(
                $"{nameof(ErrorsSubscriptionGroupCreateErrorResponse)} holds no value.")
        };

    public void Match(Action<SubscriptionGroupMembersArrayError> onSubscriptionGroupMembersArrayError,
        Action<SubscriptionGroupSingleError> onSubscriptionGroupSingleError,
        Action<string> onString,
        Action<JsonElement> otherwise)
    {
        if (TryGetSubscriptionGroupMembersArrayError(
            out var subscriptionGroupMembersArrayErrorValue)) onSubscriptionGroupMembersArrayError(
            subscriptionGroupMembersArrayErrorValue);
        else if (TryGetSubscriptionGroupSingleError(
            out var subscriptionGroupSingleErrorValue)) onSubscriptionGroupSingleError(
            subscriptionGroupSingleErrorValue);
        else if (TryGetString(out var stringValue)) onString(stringValue);
        else if (TryGetUnknown(out var unknownValue)) otherwise(unknownValue);
        else throw new InvalidOperationException(
            $"{nameof(ErrorsSubscriptionGroupCreateErrorResponse)} holds no value.");
    }

    public virtual bool Equals(ErrorsSubscriptionGroupCreateErrorResponse? other)
    {
        if (ReferenceEquals(this, other))
            return true;

        if (other is null || EqualityContract != other.EqualityContract)
            return false;

        return this switch
        {
            _ when TryGetSubscriptionGroupMembersArrayError(
                out var value) => other.TryGetSubscriptionGroupMembersArrayError(out var otherValue)
                && value.ValueEquals(otherValue),
            _ when TryGetSubscriptionGroupSingleError(out var value) => other.TryGetSubscriptionGroupSingleError(
                    out var otherValue)
                && value.ValueEquals(otherValue),
            _ when TryGetString(out var value) => other.TryGetString(out var otherValue)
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

        if (TryGetSubscriptionGroupMembersArrayError(out var subscriptionGroupMembersArrayErrorValue))
        {
            hash.Add(0);
            hash.AddValue(subscriptionGroupMembersArrayErrorValue);
        }
        else if (TryGetSubscriptionGroupSingleError(out var subscriptionGroupSingleErrorValue))
        {
            hash.Add(1);
            hash.AddValue(subscriptionGroupSingleErrorValue);
        }
        else if (TryGetString(out var stringValue))
        {
            hash.Add(2);
            hash.AddValue(stringValue);
        }
        else if (TryGetUnknown(out var unknownValue))
        {
            hash.Add(3);
            hash.AddValue(unknownValue);
        }

        return hash.ToHashCode();
    }
}

file sealed class ErrorsSubscriptionGroupCreateErrorResponseConverter : JsonConverter<ErrorsSubscriptionGroupCreateErrorResponse>
{
    public override ErrorsSubscriptionGroupCreateErrorResponse Read(ref Utf8JsonReader reader,
        Type typeToConvert,
        JsonSerializerOptions options)
    {
        using var doc = JsonDocument.ParseValue(ref reader);
        var root = doc.RootElement;
        if (JsonSerializer.TryDeserialize<SubscriptionGroupMembersArrayError>(
            root,
            options,
            out var subscriptionGroupMembersArrayErrorValue))
        {
            return ErrorsSubscriptionGroupCreateErrorResponse.SubscriptionGroupMembersArrayError(
                subscriptionGroupMembersArrayErrorValue);
        }
        if (JsonSerializer.TryDeserialize<SubscriptionGroupSingleError>(
            root,
            options,
            out var subscriptionGroupSingleErrorValue))
        {
            return ErrorsSubscriptionGroupCreateErrorResponse.SubscriptionGroupSingleError(
                subscriptionGroupSingleErrorValue);
        }
        if (root.ValueKind == JsonValueKind.String)
        {
            var value = root.GetString()!;
            return ErrorsSubscriptionGroupCreateErrorResponse.String(value);
        }
        return ErrorsSubscriptionGroupCreateErrorResponse.Unknown(root);
    }

    public override void Write(Utf8JsonWriter writer,
        ErrorsSubscriptionGroupCreateErrorResponse value,
        JsonSerializerOptions options)
    {
        if (value.TryGetSubscriptionGroupMembersArrayError(out var subscriptionGroupMembersArrayErrorValue))
        {
            JsonSerializer.Serialize(writer, subscriptionGroupMembersArrayErrorValue, options);
        }
        else if (value.TryGetSubscriptionGroupSingleError(out var subscriptionGroupSingleErrorValue))
        {
            JsonSerializer.Serialize(writer, subscriptionGroupSingleErrorValue, options);
        }
        else if (value.TryGetString(out var stringValue))
        {
            JsonSerializer.Serialize(writer, stringValue, options);
        }
        else if (value.TryGetUnknown(out var unknownValue))
        {
            unknownValue.WriteTo(writer);
        }
        else
        {
            throw new JsonException(
                $"{nameof(ErrorsSubscriptionGroupCreateErrorResponse)} contains no valid value to serialize.");
        }
    }
}
