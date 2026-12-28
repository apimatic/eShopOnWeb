using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>Card details exist only in request memory. ToString is redacted so they can never reach a log by accident.</summary>
public sealed record CardInput(
    string? Name, string Number, string Expiry, string? SecurityCode,
    string CountryCode, string? PostalCode, string? AddressLine1, string? City, string? State)
{
    public override string ToString() => "CardInput { redacted }";
    public string Last4 => Number.Length >= 4 ? Number[^4..] : string.Empty;
}

public sealed record AuthorizationInfo(
    string? Id, string? Status, decimal? Amount, string? Currency, DateTimeOffset? ExpiresAt);

public sealed record CardInfo(string? Brand, string? LastDigits, string? Expiry);

public sealed record AuthorizeOutcome(
    string? OrderStatus, bool PayerActionRequired, AuthorizationInfo? Authorization, CardInfo? Card);

public sealed record CaptureInfo(
    string? Id, string? Status, decimal? Amount, decimal? Fee, decimal? Net, string? CustomId, string? InvoiceId);

public sealed record RefundInfo(string? Id, string? Status, decimal? Amount, string? CustomId);

public sealed record ProviderOrder(
    string? Id, string? Status, bool PayerActionRequired,
    IReadOnlyList<AuthorizationInfo> Authorizations,
    IReadOnlyList<CaptureInfo> Captures,
    IReadOnlyList<RefundInfo> Refunds);

public sealed record VaultedCard(string? TokenId, string? PayPalCustomerId, CardInfo? Card, string? Status);

public sealed record TransactionLine(
    string? TransactionId, string? ReferenceId, string? EventCode, string? Status,
    decimal? Amount, string? Currency, decimal? Fee, string? InitiatedAt, string? InvoiceId, string? CustomField);

public sealed record TransactionPage(IReadOnlyList<TransactionLine> Lines, int Page, int TotalPages, string? LastRefreshed);
