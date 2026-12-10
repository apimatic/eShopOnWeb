using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Payments;

/// <summary>
/// Raw card details supplied by a shopper. They are passed straight through to the payment provider and are never
/// persisted or logged by the application; <see cref="ToString"/> is redacted so an accidental log line cannot leak
/// them.
/// </summary>
public sealed class CardDetails
{
    public CardDetails(string number, string expiry, string securityCode, string? name, CardBillingAddress? billingAddress)
    {
        Number = number;
        Expiry = expiry;
        SecurityCode = securityCode;
        Name = name;
        BillingAddress = billingAddress;
    }

    /// <summary>Primary account number, digits only.</summary>
    public string Number { get; }

    /// <summary>Expiry as <c>YYYY-MM</c>.</summary>
    public string Expiry { get; }

    public string SecurityCode { get; }

    public string? Name { get; }

    public CardBillingAddress? BillingAddress { get; }

    public string LastDigits => Number.Length >= 4 ? Number[^4..] : string.Empty;

    public override string ToString() => $"CardDetails {{ ****{LastDigits} }}";
}

public sealed record CardBillingAddress(
    string? AddressLine1,
    string? AddressLine2,
    string? City,
    string? State,
    string? PostalCode,
    string CountryCode);

/// <summary>Hold the order total on a card (one-off card details, or a saved card's provider token).</summary>
public sealed record AuthorizePaymentCommand(
    string RequestId,
    int OrderId,
    string InvoiceId,
    decimal Amount,
    string Currency,
    string Description,
    CardDetails? Card,
    string? SavedCardToken);

public sealed record AuthorizationResult(
    string ProviderOrderId,
    string AuthorizationId,
    string AuthorizationStatus,
    decimal Amount,
    string Currency,
    DateTimeOffset? CreatedAt,
    DateTimeOffset? ExpiresAt,
    string? CardBrand,
    string? CardLastDigits);

public sealed record AuthorizationState(
    string AuthorizationId,
    string Status,
    decimal? Amount,
    string? Currency,
    DateTimeOffset? CreatedAt,
    DateTimeOffset? ExpiresAt);

public sealed record CaptureResult(
    string CaptureId,
    string Status,
    decimal Amount,
    string Currency,
    decimal? ProviderFee,
    decimal? NetAmount,
    string? StatusReason,
    DateTimeOffset? CreatedAt);

public sealed record RefundResult(
    string RefundId,
    string Status,
    decimal Amount,
    string Currency,
    string? StatusReason,
    DateTimeOffset? CreatedAt);

public sealed record SavedCardResult(
    string TokenId,
    string? CustomerId,
    string? Brand,
    string? LastDigits,
    string? Expiry);

/// <summary>One row of the provider's own transaction record.</summary>
public sealed record ProviderTransaction(
    string TransactionId,
    string? EventCode,
    string? Status,
    DateTimeOffset? InitiatedAt,
    decimal? Amount,
    string? Currency,
    decimal? Fee,
    string? InvoiceId,
    string? CustomField,
    string? ReferenceId);

public sealed record ProviderTransactionPage(
    IReadOnlyList<ProviderTransaction> Transactions,
    int Page,
    int TotalPages,
    DateTimeOffset? LastRefreshed);
