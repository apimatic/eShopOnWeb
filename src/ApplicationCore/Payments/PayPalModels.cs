using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Payments;

public class PayPalApiException : Exception
{
    public PayPalApiException(int statusCode, string name, string message, string? debugId, IReadOnlyList<string> issues)
        : base(BuildMessage(statusCode, name, message, debugId, issues))
    {
        StatusCode = statusCode;
        Name = name;
        DebugId = debugId;
        Issues = issues;
    }

    public int StatusCode { get; }
    public string Name { get; }
    public string? DebugId { get; }
    public IReadOnlyList<string> Issues { get; }

    private static string BuildMessage(int statusCode, string name, string message, string? debugId, IReadOnlyList<string> issues)
    {
        var detail = issues.Count > 0 ? $" [{string.Join(", ", issues)}]" : string.Empty;
        var debug = string.IsNullOrWhiteSpace(debugId) ? string.Empty : $" (PayPal debug_id: {debugId})";
        return $"PayPal API error {statusCode} {name}: {message}{detail}{debug}";
    }
}

public class PayPalChallengeException : Exception
{
    public PayPalChallengeException(string message) : base(message) { }
}

public record PayPalOrderResult(string Id, string Status);

public record PayPalAuthorizationResult(string Id, string Status, DateTimeOffset? ExpirationTime);

public record PayPalCaptureResult(string Id, string Status, decimal Amount, string Currency, decimal PayPalFee, decimal NetAmount);

public record PayPalRefundResult(string Id, string Status, decimal Amount, string Currency);

public record PayPalSetupTokenResult(string Id, string Status, string? Brand, string? Last4, string? Expiry, string? CardholderName);

public record PayPalPaymentTokenResult(string Id, string? Brand, string? Last4, string? Expiry, string? CardholderName);

public record PayPalTransactionInfo(
    string TransactionId,
    string? ReferenceId,
    string? ReferenceIdType,
    string? EventCode,
    string? Status,
    decimal Amount,
    string Currency,
    decimal? FeeAmount,
    DateTimeOffset? InitiationDate,
    string? InvoiceId,
    string? CustomField,
    string? InstrumentType);

public record PayPalAddressInput(
    string? Line1,
    string? Line2,
    string? City,
    string? State,
    string? PostalCode,
    string? CountryCode);

public record PayPalCardInput(
    string Name,
    string Number,
    string Expiry,
    string SecurityCode,
    PayPalAddressInput? BillingAddress);

public record PayPalSavedCardInput(
    string VaultId,
    string? CardholderName);
