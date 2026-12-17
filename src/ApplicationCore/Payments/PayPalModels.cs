using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Payments;

public record PayPalBillingAddress(
    string AddressLine1,
    string? AddressLine2,
    string? AdminArea1,
    string? AdminArea2,
    string? PostalCode,
    string CountryCode);

public record PayPalCardDetails(
    string Number,
    string Expiry,
    string SecurityCode,
    string Name,
    PayPalBillingAddress BillingAddress);

public record PayPalAuthorizationResult(
    string PayPalOrderId,
    string AuthorizationId,
    string? AuthorizationStatus,
    DateTimeOffset? AuthorizationCreatedAt,
    DateTimeOffset? AuthorizationExpiresAt,
    string? CardBrand,
    string? CardLast4,
    decimal Amount,
    string Currency);

public record PayPalAuthorizationInfo(
    string AuthorizationId,
    string? Status,
    DateTimeOffset? CreatedAt,
    DateTimeOffset? ExpiresAt,
    decimal? Amount,
    string? Currency);

public record PayPalCaptureResult(
    string CaptureId,
    string? Status,
    decimal CapturedAmount,
    decimal PayPalFee,
    decimal NetAmount,
    string Currency);

public record PayPalRefundResult(
    string RefundId,
    string? Status,
    decimal Amount,
    string Currency,
    decimal? TotalRefundedAmount);

public record PayPalVaultSetupResult(
    string SetupTokenId,
    string? CustomerId,
    string? CardLast4,
    string? CardBrand,
    string? Expiry,
    string? CardholderName);

public record PayPalVaultTokenResult(
    string PaymentTokenId,
    string? CustomerId,
    string? CardLast4,
    string? CardBrand,
    string? Expiry,
    string? CardholderName);

public record PayPalTransactionInfo(
    string? TransactionId,
    string? PayPalReferenceId,
    string? PayPalReferenceIdType,
    string? TransactionEventCode,
    DateTimeOffset? InitiationDate,
    DateTimeOffset? UpdatedDate,
    decimal? TransactionAmount,
    string? TransactionCurrency,
    decimal? FeeAmount,
    string? FeeCurrency,
    string? TransactionStatus,
    string? InvoiceId,
    string? CustomField,
    string? Subject,
    string? InstrumentType,
    string? InstrumentSubType);
