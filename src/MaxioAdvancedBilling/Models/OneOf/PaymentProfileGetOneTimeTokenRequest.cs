using System;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization;
using MaxioAdvancedBilling.Core.Extensions;
using MaxioAdvancedBilling.Core.Models;

namespace MaxioAdvancedBilling.Models.OneOf;

[JsonConverter(typeof(PaymentProfileGetOneTimeTokenRequestConverter))]
public record PaymentProfileGetOneTimeTokenRequest
{
    private readonly Optional<GetOneTimeTokenPaymentProfile> _getOneTimeTokenPaymentProfileValue;

    private readonly Optional<GetOneTimeTokenBankAccountPaymentProfile> _getOneTimeTokenBankAccountPaymentProfileValue;

    private readonly Optional<UnknownArm> _unknownValue;

    private PaymentProfileGetOneTimeTokenRequest(Optional<GetOneTimeTokenPaymentProfile> getOneTimeTokenPaymentProfileValue,
        Optional<GetOneTimeTokenBankAccountPaymentProfile> getOneTimeTokenBankAccountPaymentProfileValue,
        Optional<UnknownArm> unknownValue)
    {
        _getOneTimeTokenPaymentProfileValue = getOneTimeTokenPaymentProfileValue;
        _getOneTimeTokenBankAccountPaymentProfileValue = getOneTimeTokenBankAccountPaymentProfileValue;
        _unknownValue = unknownValue;
    }

    public static PaymentProfileGetOneTimeTokenRequest GetOneTimeTokenPaymentProfile(GetOneTimeTokenPaymentProfile value) =>
        new(Optional<GetOneTimeTokenPaymentProfile>.Some(value), default, default);

    public static PaymentProfileGetOneTimeTokenRequest GetOneTimeTokenBankAccountPaymentProfile(GetOneTimeTokenBankAccountPaymentProfile value) =>
        new(default, Optional<GetOneTimeTokenBankAccountPaymentProfile>.Some(value), default);

    internal static PaymentProfileGetOneTimeTokenRequest Unknown(JsonElement value) =>
        new(default, default, Optional<UnknownArm>.Some(new UnknownArm(value)));

    public bool TryGetGetOneTimeTokenPaymentProfile([NotNullWhen(true)] out GetOneTimeTokenPaymentProfile? value) =>
        _getOneTimeTokenPaymentProfileValue.TryGetValue(out value);

    public bool TryGetGetOneTimeTokenBankAccountPaymentProfile([NotNullWhen(true)] out GetOneTimeTokenBankAccountPaymentProfile? value) =>
        _getOneTimeTokenBankAccountPaymentProfileValue.TryGetValue(out value);

    public bool TryGetUnknown(out JsonElement value) => _unknownValue.TryGetValue(out value);

    public static implicit operator PaymentProfileGetOneTimeTokenRequest(GetOneTimeTokenPaymentProfile value) =>
        GetOneTimeTokenPaymentProfile(value);

    public static implicit operator PaymentProfileGetOneTimeTokenRequest(GetOneTimeTokenBankAccountPaymentProfile value) =>
        GetOneTimeTokenBankAccountPaymentProfile(value);

    public TResult Match<TResult>(Func<GetOneTimeTokenPaymentProfile, TResult> onGetOneTimeTokenPaymentProfile,
        Func<GetOneTimeTokenBankAccountPaymentProfile, TResult> onGetOneTimeTokenBankAccountPaymentProfile,
        Func<JsonElement, TResult> otherwise) =>
        this switch
        {
            _ when TryGetGetOneTimeTokenPaymentProfile(
                out var getOneTimeTokenPaymentProfileValue) => onGetOneTimeTokenPaymentProfile(
                getOneTimeTokenPaymentProfileValue),
            _ when TryGetGetOneTimeTokenBankAccountPaymentProfile(
                out var getOneTimeTokenBankAccountPaymentProfileValue) => onGetOneTimeTokenBankAccountPaymentProfile(
                getOneTimeTokenBankAccountPaymentProfileValue),
            _ when TryGetUnknown(out var unknownValue) => otherwise(unknownValue),
            _ => throw new InvalidOperationException($"{nameof(PaymentProfileGetOneTimeTokenRequest)} holds no value.")
        };

    public void Match(Action<GetOneTimeTokenPaymentProfile> onGetOneTimeTokenPaymentProfile,
        Action<GetOneTimeTokenBankAccountPaymentProfile> onGetOneTimeTokenBankAccountPaymentProfile,
        Action<JsonElement> otherwise)
    {
        if (TryGetGetOneTimeTokenPaymentProfile(
            out var getOneTimeTokenPaymentProfileValue)) onGetOneTimeTokenPaymentProfile(
            getOneTimeTokenPaymentProfileValue);
        else if (TryGetGetOneTimeTokenBankAccountPaymentProfile(
            out var getOneTimeTokenBankAccountPaymentProfileValue)) onGetOneTimeTokenBankAccountPaymentProfile(
            getOneTimeTokenBankAccountPaymentProfileValue);
        else if (TryGetUnknown(out var unknownValue)) otherwise(unknownValue);
        else throw new InvalidOperationException($"{nameof(PaymentProfileGetOneTimeTokenRequest)} holds no value.");
    }

    public virtual bool Equals(PaymentProfileGetOneTimeTokenRequest? other)
    {
        if (ReferenceEquals(this, other))
            return true;

        if (other is null || EqualityContract != other.EqualityContract)
            return false;

        return this switch
        {
            _ when TryGetGetOneTimeTokenPaymentProfile(out var value) => other.TryGetGetOneTimeTokenPaymentProfile(
                    out var otherValue)
                && value.ValueEquals(otherValue),
            _ when TryGetGetOneTimeTokenBankAccountPaymentProfile(
                out var value) => other.TryGetGetOneTimeTokenBankAccountPaymentProfile(out var otherValue)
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

        if (TryGetGetOneTimeTokenPaymentProfile(out var getOneTimeTokenPaymentProfileValue))
        {
            hash.Add(0);
            hash.AddValue(getOneTimeTokenPaymentProfileValue);
        }
        else if (TryGetGetOneTimeTokenBankAccountPaymentProfile(out var getOneTimeTokenBankAccountPaymentProfileValue))
        {
            hash.Add(1);
            hash.AddValue(getOneTimeTokenBankAccountPaymentProfileValue);
        }
        else if (TryGetUnknown(out var unknownValue))
        {
            hash.Add(2);
            hash.AddValue(unknownValue);
        }

        return hash.ToHashCode();
    }
}

file sealed class PaymentProfileGetOneTimeTokenRequestConverter : JsonConverter<PaymentProfileGetOneTimeTokenRequest>
{
    public override PaymentProfileGetOneTimeTokenRequest Read(ref Utf8JsonReader reader,
        Type typeToConvert,
        JsonSerializerOptions options)
    {
        using var doc = JsonDocument.ParseValue(ref reader);
        var root = doc.RootElement;
        if (!root.TryGetProperty("payment_type", out var typeProperty) ||
            typeProperty.ValueKind != JsonValueKind.String)
        {
            throw new JsonException("Missing or non-string 'payment_type' discriminator field");
        }
        return typeProperty.GetString() switch
        {
            "credit_card" => PaymentProfileGetOneTimeTokenRequest.GetOneTimeTokenPaymentProfile(
                root.Deserialize<GetOneTimeTokenPaymentProfile>(options)!),
            "bank_account" => PaymentProfileGetOneTimeTokenRequest.GetOneTimeTokenBankAccountPaymentProfile(
                root.Deserialize<GetOneTimeTokenBankAccountPaymentProfile>(options)!),
            _ => PaymentProfileGetOneTimeTokenRequest.Unknown(root)
        };
    }

    public override void Write(Utf8JsonWriter writer,
        PaymentProfileGetOneTimeTokenRequest value,
        JsonSerializerOptions options)
    {
        if (value.TryGetGetOneTimeTokenPaymentProfile(out var getOneTimeTokenPaymentProfileValue))
        {
            JsonSerializer.Serialize(writer, getOneTimeTokenPaymentProfileValue, options);
        }
        else if (value.TryGetGetOneTimeTokenBankAccountPaymentProfile(
            out var getOneTimeTokenBankAccountPaymentProfileValue))
        {
            JsonSerializer.Serialize(writer, getOneTimeTokenBankAccountPaymentProfileValue, options);
        }
        else if (value.TryGetUnknown(out var unknownValue))
        {
            unknownValue.WriteTo(writer);
        }
        else
        {
            throw new JsonException(
                $"{nameof(PaymentProfileGetOneTimeTokenRequest)} contains no valid value to serialize.");
        }
    }
}
