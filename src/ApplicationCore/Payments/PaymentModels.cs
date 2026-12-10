using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Payments;

/// <summary>
/// Raw card details for one request. Held in memory only for the duration of the provider call: never
/// persisted, and <see cref="ToString"/> is redacted so the card never reaches a log or exception message.
/// </summary>
public sealed class CardDetails
{
    public CardDetails(string number, string expiry, string? securityCode, string? nameOnCard, CardBillingAddress? billingAddress)
    {
        Number = number;
        Expiry = expiry;
        SecurityCode = securityCode;
        NameOnCard = nameOnCard;
        BillingAddress = billingAddress;
    }

    public string Number { get; }

    /// <summary>YYYY-MM.</summary>
    public string Expiry { get; }
    public string? SecurityCode { get; }
    public string? NameOnCard { get; }
    public CardBillingAddress? BillingAddress { get; }

    public override string ToString() => "CardDetails { [redacted] }";
}

public sealed record CardBillingAddress(
    string? AddressLine1,
    string? AddressLine2,
    string? City,
    string? State,
    string? PostalCode,
    string CountryCode);

public sealed record PaymentAmount(decimal Value, string Currency);

/// <summary>Pay an order: create the provider order for <paramref name="Amount"/> and authorize (hold) it.</summary>
/// <remarks>Exactly one of <c>Card</c> or <c>VaultId</c> is set.</remarks>
public sealed record AuthorizePaymentCommand(
    int OrderId,
    PaymentAmount Amount,
    string InvoiceId,
    string Description,
    CardDetails? Card,
    string? VaultId,
    string CreateRequestId,
    string AuthorizeRequestId);

public sealed record AuthorizationSnapshot(
    string Id,
    string Status,
    decimal? Amount,
    string? Currency,
    DateTimeOffset? CreatedAt,
    DateTimeOffset? ExpiresAt,
    string? StatusReason);

public sealed record AuthorizationResult(
    string ProviderOrderId,
    AuthorizationSnapshot Authorization,
    string? CardBrand,
    string? CardLastDigits);

public sealed record CaptureResult(
    string Id,
    string Status,
    decimal GrossAmount,
    decimal? ProviderFee,
    decimal? NetAmount,
    string Currency,
    DateTimeOffset? CreatedAt,
    string? StatusReason);

public sealed record RefundResult(
    string Id,
    string Status,
    decimal Amount,
    string Currency,
    DateTimeOffset? CreatedAt);

public sealed record VaultedCard(
    string VaultId,
    string CustomerId,
    string? Brand,
    string? LastDigits,
    string? Expiry);

/// <summary>One transaction from the provider's own transaction report.</summary>
public sealed record ProviderTransaction(
    string TransactionId,
    string? EventCode,
    string? Status,
    decimal? Amount,
    string? Currency,
    decimal? Fee,
    string? InvoiceId,
    string? CustomField,
    string? ProviderReferenceId,
    DateTimeOffset? InitiatedAt);

public sealed record TransactionWindow(DateTimeOffset From, DateTimeOffset To);

/// <summary>
/// The provider's transactions for a range. <see cref="Complete"/> is false when a page cap cut the
/// listing short; <see cref="TruncatedWindows"/> names the date windows that were not read in full.
/// </summary>
public sealed record TransactionSearchResult(
    IReadOnlyList<ProviderTransaction> Transactions,
    bool Complete,
    IReadOnlyList<TransactionWindow> TruncatedWindows,
    DateTimeOffset? LastRefreshedAt);
