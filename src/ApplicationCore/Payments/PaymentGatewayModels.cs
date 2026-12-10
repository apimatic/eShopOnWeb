using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Payments;

/// <summary>
/// Raw card details for a one-off payment or for vaulting. Held in memory for one request only:
/// never persisted and never logged (ToString is redacted).
/// </summary>
public sealed record CardDetails(string Number, string Expiry, string SecurityCode, string Name, BillingAddress BillingAddress)
{
    public string LastDigits => Number.Length >= 4 ? Number[^4..] : Number;
    public override string ToString() => $"CardDetails(**** {LastDigits}, {Expiry})";
}

public sealed record BillingAddress(string Line1, string? Line2, string City, string? State, string PostalCode, string CountryCode);

public sealed record AuthorizePaymentCommand(
    string RequestId,
    decimal Amount,
    string Currency,
    string InvoiceId,
    string CustomId,
    string Description,
    CardDetails? Card,
    string? VaultTokenId)
{
    public override string ToString() => $"AuthorizePaymentCommand({RequestId}, {Amount} {Currency}, {(Card is null ? "vaulted card" : Card.ToString())})";
}

public enum AuthorizationOutcome
{
    /// <summary>The money is held.</summary>
    Authorized,
    /// <summary>The provider accepted the authorization but the hold is not confirmed yet.</summary>
    Pending,
    /// <summary>The card/provider refused.</summary>
    Declined,
    /// <summary>The provider wants the shopper to approve in a browser (e.g. 3-D Secure).</summary>
    PayerActionRequired,
    /// <summary>The request may have taken effect but its result could not be read.</summary>
    Unknown
}

public sealed record AuthorizationResult(
    AuthorizationOutcome Outcome,
    string? ProviderOrderId,
    string? AuthorizationId,
    string? AuthorizationStatus,
    decimal? Amount,
    string? Currency,
    DateTimeOffset? CreatedAt,
    DateTimeOffset? ExpiresAt,
    string? CardBrand,
    string? CardLastDigits,
    string? Detail);

public sealed record AuthorizationSnapshot(
    string AuthorizationId,
    string? Status,
    decimal? Amount,
    DateTimeOffset? CreatedAt,
    DateTimeOffset? ExpiresAt)
{
    /// <summary>The hold can still be captured (possibly after renewal).</summary>
    public bool IsUsableHold => Status is "CREATED" or "PENDING" or "PARTIALLY_CAPTURED";
}

public sealed record CaptureResult(
    string CaptureId,
    string? Status,
    decimal? Amount,
    string? Currency,
    decimal? ProviderFee,
    decimal? NetAmount)
{
    public bool IsCompleted => Status == "COMPLETED";
    public bool IsPending => Status == "PENDING";
}

public sealed record RefundResult(string RefundId, string? Status, decimal? Amount)
{
    public bool IsCompleted => Status == "COMPLETED";
    public bool IsPending => Status == "PENDING";
}

public sealed record VaultedCard(string TokenId, string? CustomerId, string? Brand, string? LastDigits, string? Expiry);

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

public sealed record TransactionSearchResult(
    IReadOnlyList<ProviderTransaction> Transactions,
    bool Complete,
    string? IncompleteReason,
    int PagesRead,
    string? LastRefreshed);
