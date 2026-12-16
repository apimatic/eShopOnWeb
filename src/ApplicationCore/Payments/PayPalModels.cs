using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Payments;

public sealed class PayPalAddress
{
    public string? AddressLine1 { get; set; }
    public string? AddressLine2 { get; set; }
    public string? AdminArea1 { get; set; }
    public string? AdminArea2 { get; set; }
    public string? AdminArea3 { get; set; }
    public string? PostalCode { get; set; }
    public string? CountryCode { get; set; }
}

public sealed class PayPalCardDetails
{
    public string Number { get; set; } = string.Empty;
    public string Expiry { get; set; } = string.Empty;
    public string SecurityCode { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public PayPalAddress? BillingAddress { get; set; }
}

public sealed class PayPalCardSource
{
    public PayPalCardDetails? Card { get; set; }
    public string? VaultId { get; set; }

    public static PayPalCardSource FromCard(PayPalCardDetails card) => new() { Card = card };
    public static PayPalCardSource FromVault(string vaultId) => new() { VaultId = vaultId };
}

public sealed record PayPalCreateOrderResult(string OrderId, string Status);

public sealed record PayPalAuthorizationResult(
    string OrderId,
    string? AuthorizationId,
    string OrderStatus,
    string? AuthorizationStatus,
    decimal Amount,
    string Currency,
    DateTimeOffset? CreateTime,
    DateTimeOffset? ExpirationTime);

public sealed record PayPalCaptureResult(
    string CaptureId,
    string Status,
    decimal Amount,
    string Currency,
    decimal? GrossAmount,
    decimal? FeeAmount,
    decimal? NetAmount,
    DateTimeOffset? CreateTime);

public sealed record PayPalRefundResult(
    string RefundId,
    string Status,
    decimal Amount,
    string Currency,
    decimal? TotalRefundedAmount,
    DateTimeOffset? CreateTime);

public sealed record PayPalVoidResult(string? Status);

public sealed record PayPalSavedCardResult(
    string PaymentTokenId,
    string? SetupTokenId,
    string? Last4,
    string? Brand,
    string? Expiry,
    string? CardholderName);

public sealed class PayPalTransaction
{
    public string? TransactionId { get; set; }
    public string? PayPalReferenceId { get; set; }
    public string? PayPalReferenceIdType { get; set; }
    public string? EventCode { get; set; }
    public string? InitiationDate { get; set; }
    public string? UpdatedDate { get; set; }
    public string? Status { get; set; }
    public decimal? Amount { get; set; }
    public string? Currency { get; set; }
    public decimal? FeeAmount { get; set; }
    public string? InvoiceId { get; set; }
    public string? CustomId { get; set; }
    public string? InstrumentType { get; set; }
    public string? InstrumentSubType { get; set; }
    public string? PayerEmail { get; set; }
    public string? TransactionNote { get; set; }
    public string? TransactionSubject { get; set; }
}

public sealed record PayPalTransactionSearchResult(
    IReadOnlyList<PayPalTransaction> Transactions,
    int Page,
    int TotalPages,
    int TotalItems,
    bool HasNextPage);
