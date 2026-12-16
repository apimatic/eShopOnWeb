using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Payments;

public sealed record PayPalAddress(
    string CountryCode,
    string? AddressLine1 = null,
    string? AddressLine2 = null,
    string? City = null,
    string? State = null,
    string? PostalCode = null);

public sealed record CardDetails(
    string Number,
    string Expiry,
    string? SecurityCode,
    string? CardholderName,
    PayPalAddress BillingAddress);

public sealed record PayPalAuthorizationResult(
    string PayPalOrderId,
    string? AuthorizationId,
    string? AuthorizationStatus,
    DateTimeOffset? ExpirationTime,
    string? OrderStatus,
    string? CardBrand,
    string? CardLast4,
    bool RequiresPayerAction);

public sealed record PayPalAuthorizationDetails(
    string Id,
    string Status,
    DateTimeOffset? ExpirationTime,
    string? AmountValue,
    string? CurrencyCode);

public sealed record PayPalCaptureResult(
    string Id,
    string Status,
    decimal Amount,
    string Currency,
    decimal GrossAmount,
    decimal Fee,
    decimal NetAmount);

public sealed record PayPalRefundResult(
    string Id,
    string Status,
    decimal Amount,
    string Currency,
    decimal Fee,
    decimal NetAmount,
    decimal? TotalRefundedAmount);

public sealed record PayPalTokenResult(
    string Id,
    string Status,
    string? Brand,
    string? LastDigits,
    string? Expiry,
    string? CardholderName,
    bool RequiresPayerAction);

public sealed record PayPalTransaction(
    string TransactionId,
    string? PayPalReferenceId,
    string? PayPalReferenceIdType,
    string? TransactionEventCode,
    DateTimeOffset? InitiationDate,
    string? Status,
    decimal Amount,
    string Currency,
    decimal Fee,
    string? InvoiceId,
    string? CustomField,
    string? Subject);

public sealed record PayPalTransactionSearchResult(
    IReadOnlyList<PayPalTransaction> Transactions,
    int ReportedTotalItems);

public class PayPalApiException : Exception
{
    public PayPalApiException(int statusCode, string? errorName, string message, string? debugId, string? details, string? rawBody)
        : base(message)
    {
        StatusCode = statusCode;
        ErrorName = errorName;
        DebugId = debugId;
        Details = details;
        RawBody = rawBody;
    }

    public int StatusCode { get; }
    public string? ErrorName { get; }
    public string? DebugId { get; }
    public string? Details { get; }
    public string? RawBody { get; }
}
