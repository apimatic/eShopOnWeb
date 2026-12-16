using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public sealed record PayPalCardDetails(
    string Name,
    string Number,
    string Expiry,
    string SecurityCode,
    PayPalAddress? BillingAddress);

public sealed record PayPalAddress(
    string? AddressLine1,
    string? AddressLine2,
    string? AdminArea1,
    string? AdminArea2,
    string? PostalCode,
    string CountryCode);

public sealed record PayPalOrderCreatedResult(string PayPalOrderId, string Status, bool RequiresBrowserApproval);

public sealed record PayPalAuthorizationResult(
    string? PayPalOrderId,
    string AuthorizationId,
    string Status,
    DateTimeOffset? ExpiresAt,
    decimal? Amount,
    string? Currency,
    bool RequiresBrowserApproval);

public sealed record PayPalCaptureResult(
    string CaptureId,
    string Status,
    decimal Amount,
    string Currency,
    decimal? PayPalFee,
    decimal? NetAmount);

public sealed record PayPalRefundResult(
    string RefundId,
    string Status,
    decimal Amount,
    string Currency,
    decimal? PayPalFee,
    decimal? NetAmount,
    decimal? TotalRefundedAmount);

public sealed record PayPalPaymentTokenResult(
    string TokenId,
    string? Last4,
    string? Brand,
    string? Expiry,
    string? CardholderName);

public sealed record PayPalAuthorizationSnapshot(
    string AuthorizationId,
    string Status,
    DateTimeOffset? ExpiresAt,
    decimal? Amount,
    string? Currency);

public sealed record PayPalCaptureSnapshot(
    string CaptureId,
    string Status,
    decimal Amount,
    string Currency,
    decimal? PayPalFee,
    decimal? NetAmount,
    string? CustomId,
    string? InvoiceId);

public sealed record PayPalRefundSnapshot(
    string RefundId,
    string Status,
    decimal Amount,
    string Currency,
    string? CustomId,
    string? InvoiceId);

public sealed record PayPalOrderSnapshot(
    string PayPalOrderId,
    string? Status,
    IReadOnlyList<PayPalAuthorizationSnapshot> Authorizations,
    IReadOnlyList<PayPalCaptureSnapshot> Captures,
    IReadOnlyList<PayPalRefundSnapshot> Refunds);

public sealed record PayPalTransaction(
    string? TransactionId,
    string? PayPalReferenceId,
    string? ReferenceIdType,
    string? EventCode,
    string? Status,
    DateTimeOffset? InitiationDate,
    decimal? Amount,
    string? Currency,
    decimal? FeeAmount,
    string? InvoiceId,
    string? CustomField);

public sealed record PayPalTransactionSearchResult(
    IReadOnlyList<PayPalTransaction> Transactions,
    int TotalItems,
    int TotalPages,
    int PagesFetched,
    bool Truncated,
    string? TruncationReason);
