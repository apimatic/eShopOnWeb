using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Payments;

/// <summary>
/// Card details for a one-off payment or for saving a card. Held in memory for the duration of the call
/// only — never persisted, never logged (<see cref="ToString"/> is redacted on purpose).
/// </summary>
public sealed class CardDetails
{
    public required string Number { get; init; }
    /// <summary>Expiry as YYYY-MM.</summary>
    public required string Expiry { get; init; }
    public required string SecurityCode { get; init; }
    public string? Name { get; init; }
    public BillingAddress? BillingAddress { get; init; }

    public string LastDigits => Number.Length >= 4 ? Number[^4..] : string.Empty;

    public override string ToString() => "CardDetails { redacted }";
}

public sealed record BillingAddress(
    string? AddressLine1,
    string? AddressLine2,
    string? City,
    string? State,
    string? PostalCode,
    string CountryCode);

/// <param name="RequestIdPrefix">Deterministic prefix for this attempt's PayPal-Request-Ids (create / authorize).</param>
/// <param name="ExistingPayPalOrderId">Set when the PayPal order of this attempt already exists (settling an unknown outcome).</param>
public sealed record GatewayAuthorizeRequest(
    string RequestIdPrefix,
    decimal Amount,
    string Currency,
    string InvoiceId,
    string CustomId,
    CardDetails? Card,
    string? VaultId,
    string? ExistingPayPalOrderId);

public enum GatewayAuthorizationOutcome
{
    Authorized,
    PendingReview,
    Declined,
    PayerActionRequired
}

/// <param name="Status">PayPal's authorization status wire value (CREATED, PENDING, DENIED, VOIDED, CAPTURED, ...).</param>
public sealed record GatewayAuthorization(
    string Id,
    string Status,
    decimal? Amount,
    string? Currency,
    DateTimeOffset? CreatedAt,
    DateTimeOffset? ExpiresAt)
{
    public bool IsCapturable => Status is "CREATED" or "PARTIALLY_CAPTURED";
    public bool IsPending => Status == "PENDING";
    public bool IsVoided => Status == "VOIDED";
    public bool IsDenied => Status == "DENIED";
    public bool IsCaptured => Status == "CAPTURED";
}

public sealed record GatewayAuthorizeResult(
    string PayPalOrderId,
    string? PayPalOrderStatus,
    GatewayAuthorizationOutcome Outcome,
    GatewayAuthorization? Authorization,
    string? CardBrand,
    string? CardLastDigits,
    string? Detail);

/// <param name="Status">PayPal's capture status wire value (COMPLETED, PENDING, DECLINED, FAILED, ...).</param>
public sealed record GatewayCapture(
    string Id,
    string Status,
    decimal Amount,
    string Currency,
    decimal? PayPalFee,
    decimal? NetAmount,
    DateTimeOffset? CreatedAt)
{
    public bool IsCompleted => Status is "COMPLETED" or "PARTIALLY_REFUNDED" or "REFUNDED";
    public bool IsPending => Status == "PENDING";
    public bool IsFailed => Status is "DECLINED" or "FAILED";
}

/// <param name="Status">PayPal's refund status wire value (COMPLETED, PENDING, FAILED, CANCELLED).</param>
public sealed record GatewayRefund(string Id, string Status, decimal? Amount)
{
    public bool IsCompleted => Status == "COMPLETED";
    public bool IsPending => Status == "PENDING";
    public bool IsFailed => Status is "FAILED" or "CANCELLED";
}

public sealed record GatewayVaultedCard(
    string VaultId,
    string? PayPalCustomerId,
    string? Brand,
    string? LastDigits,
    string? Expiry);

public sealed record GatewayTransaction(
    string? TransactionId,
    string? PayPalReferenceId,
    string? PayPalReferenceIdType,
    string? EventCode,
    string? Status,
    DateTimeOffset? InitiatedAt,
    decimal? Amount,
    string? Currency,
    decimal? Fee,
    string? InvoiceId,
    string? CustomField);

public sealed record GatewayTransactionPage(
    IReadOnlyList<GatewayTransaction> Transactions,
    int Page,
    int? TotalPages,
    int? TotalItems,
    DateTimeOffset? LastRefreshedAt);
