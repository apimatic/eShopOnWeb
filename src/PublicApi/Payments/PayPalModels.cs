using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public sealed record PayPalBillingAddress(
    string? AddressLine1,
    string? AddressLine2,
    string? City,
    string? State,
    string? PostalCode,
    string? CountryCode);

public sealed record PayPalCardDetails(
    string Number,
    string Expiry,
    string SecurityCode,
    string? CardholderName,
    PayPalBillingAddress? BillingAddress);

public sealed record PayPalCardSource(PayPalCardDetails? Details, string? VaultId);

public sealed record PayPalOrderCreated(string PayPalOrderId, string? Status);

public sealed record PayPalAuthorizationInfo(
    string? AuthorizationId,
    string? AuthorizationStatus,
    DateTimeOffset? ExpiresAt,
    decimal? Amount,
    string? Currency);

public sealed record PayPalOrderInfo(
    string? PayPalOrderId,
    string? OrderStatus,
    string? AuthorizationId,
    string? AuthorizationStatus,
    DateTimeOffset? AuthorizationExpiresAt,
    string? CaptureId,
    string? CaptureStatus,
    decimal? CapturedAmount,
    decimal? PayPalFee,
    decimal? NetAmount,
    string? Currency);

public sealed record PayPalCaptureResult(
    string CaptureId,
    string? CaptureStatus,
    decimal CapturedAmount,
    decimal PayPalFee,
    decimal NetAmount,
    string Currency);

public sealed record PayPalRefundResult(
    string RefundId,
    string? RefundStatus,
    decimal Amount,
    string Currency);

public sealed record PayPalSavedCardResult(
    string TokenId,
    string? Brand,
    string? Last4,
    string? Expiry,
    string? CardholderName,
    string? Status);

public sealed record PayPalTransactionRecord(
    string? TransactionId,
    string? ReferenceId,
    string? ReferenceIdType,
    string? EventCode,
    string? Status,
    DateTimeOffset? InitiationDate,
    decimal? Amount,
    string? Currency,
    decimal? Fee,
    string? InvoiceId,
    string? CustomField,
    string? InstrumentType,
    string? InstrumentSubType);

public sealed record PayPalSearchPage(
    IReadOnlyList<PayPalTransactionRecord> Transactions,
    int? Page,
    int? TotalItems,
    int? TotalPages,
    string? StartDate,
    string? EndDate);
