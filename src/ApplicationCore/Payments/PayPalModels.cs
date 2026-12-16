using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Payments;

public sealed class PayPalAddress
{
    public string? AddressLine1 { get; set; }
    public string? AddressLine2 { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    public string CountryCode { get; set; } = string.Empty;
}

public sealed class PayPalCardDetails
{
    public string Name { get; set; } = string.Empty;
    public string Number { get; set; } = string.Empty;
    public string Expiry { get; set; } = string.Empty;
    public string SecurityCode { get; set; } = string.Empty;
    public PayPalAddress? BillingAddress { get; set; }
}

public sealed class PayPalAuthorizeRequest
{
    public decimal Amount { get; set; }
    public string Currency { get; set; } = string.Empty;
    public string ReferenceId { get; set; } = string.Empty;
    public string CustomId { get; set; } = string.Empty;
    public string InvoiceId { get; set; } = string.Empty;
    public PayPalCardDetails? Card { get; set; }
    public string? VaultId { get; set; }
}

public sealed record PayPalAuthorizationResult(
    string PayPalOrderId,
    string OrderStatus,
    string AuthorizationId,
    string AuthorizationStatus,
    decimal AuthorizedAmount,
    string Currency,
    DateTimeOffset? ExpiresAt);

public sealed record PayPalAuthorizationDetails(
    string Id,
    string Status,
    decimal Amount,
    string Currency,
    DateTimeOffset? ExpiresAt);

public sealed record PayPalCaptureResult(
    string CaptureId,
    string Status,
    decimal CapturedAmount,
    decimal PayPalFee,
    decimal NetAmount,
    string Currency,
    DateTimeOffset? CapturedAt);

public sealed record PayPalRefundResult(
    string RefundId,
    string Status,
    decimal Amount,
    decimal TotalRefunded,
    string Currency);

public sealed record PayPalPaymentTokenResult(
    string TokenId,
    string Brand,
    string Last4,
    string Expiry,
    string? CardholderName);

public sealed class PayPalTransaction
{
    public string TransactionId { get; set; } = string.Empty;
    public string? PayPalReferenceId { get; set; }
    public string? PayPalReferenceIdType { get; set; }
    public string? EventCode { get; set; }
    public string? Status { get; set; }
    public decimal Amount { get; set; }
    public decimal FeeAmount { get; set; }
    public string Currency { get; set; } = string.Empty;
    public DateTimeOffset? InitiationDate { get; set; }
    public DateTimeOffset? UpdatedDate { get; set; }
    public string? InvoiceId { get; set; }
    public string? CustomField { get; set; }
    public string? Subject { get; set; }
    public string? Note { get; set; }
    public string? PayerEmail { get; set; }
}
