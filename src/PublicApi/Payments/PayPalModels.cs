using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public sealed record BillingAddressInput
{
    public string? AddressLine1 { get; init; }
    public string? AddressLine2 { get; init; }
    /// <summary>City.</summary>
    public string? AdminArea2 { get; init; }
    /// <summary>State / province.</summary>
    public string? AdminArea1 { get; init; }
    public string? PostalCode { get; init; }
    /// <summary>ISO 3166-1 alpha-2 country code.</summary>
    public string? CountryCode { get; init; }
}

/// <summary>Raw card details as received from the shopper. Held in memory only for the duration of one PayPal call.</summary>
public sealed record CardInput
{
    public string? Number { get; init; }
    /// <summary>YYYY-MM.</summary>
    public string? Expiry { get; init; }
    public string? SecurityCode { get; init; }
    public string? Name { get; init; }
    public BillingAddressInput? BillingAddress { get; init; }

    // Never let a record's generated ToString/Equals expose card data in logs or exception text.
    public override string ToString() => nameof(CardInput);
}

public sealed record VaultedCard(string VaultId, string? CustomerId, string Brand, string Last4, string? Expiry);

public sealed record AuthorizationInfo(string Id, string Status, decimal? Amount, DateTimeOffset? CreatedAt, DateTimeOffset? ExpiresAt);

public sealed record AuthorizeResult(string PayPalOrderStatus, AuthorizationInfo? Authorization, string? Brand, string? Last4, bool PayerActionRequired);

public sealed record CaptureInfo(string Id, string Status, decimal? Gross, decimal? Fee, decimal? Net);

public sealed record RefundInfo(string Id, string Status, decimal? Amount, string? CustomId);

public sealed record PayPalOrderSnapshot(
    string Id,
    string Status,
    IReadOnlyList<AuthorizationInfo> Authorizations,
    IReadOnlyList<CaptureInfo> Captures,
    IReadOnlyList<RefundInfo> Refunds);

public sealed record PayPalTransaction(
    string? TransactionId,
    string? ReferenceId,
    string? ReferenceIdType,
    string? EventCode,
    string? Status,
    string? Date,
    decimal? Amount,
    string? Currency,
    decimal? Fee,
    string? InvoiceId,
    string? CustomField);

public sealed record TransactionPage(IReadOnlyList<PayPalTransaction> Transactions, int Page, int TotalPages, string? LastRefreshed);
