using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>Card details held only in memory for the duration of one request. Never persisted or logged.</summary>
public sealed class CardInput
{
    public string? Name { get; set; }
    public string? Number { get; set; }
    /// <summary>YYYY-MM</summary>
    public string? Expiry { get; set; }
    public string? SecurityCode { get; set; }
    public BillingAddressInput? BillingAddress { get; set; }
}

public sealed class BillingAddressInput
{
    public string? AddressLine1 { get; set; }
    public string? AddressLine2 { get; set; }
    public string? AdminArea2 { get; set; }   // city
    public string? AdminArea1 { get; set; }   // state
    public string? PostalCode { get; set; }
    public string? CountryCode { get; set; }
}

public sealed record AuthorizeResult(
    string? OrderStatus,
    bool PayerActionRequired,
    string? AuthorizationId,
    string? AuthorizationStatus,
    DateTimeOffset? CreatedAt,
    DateTimeOffset? ExpiresAt,
    decimal? Amount,
    string? CardBrand,
    string? CardLast4);

public sealed record AuthorizationInfo(string? Id, string? Status, DateTimeOffset? CreatedAt, DateTimeOffset? ExpiresAt, decimal? Amount);

public sealed record CaptureInfo(string? Id, string? Status, decimal? Amount, decimal? Fee, decimal? Net);

public sealed record RefundInfo(string? Id, string? Status, decimal? Amount);

public sealed record VaultedCard(string Id, string? CustomerId, string? Brand, string? Last4, string? Expiry, string? VerificationStatus);

public sealed record OrderPaymentsSnapshot(
    IReadOnlyList<AuthorizationInfo> Authorizations,
    IReadOnlyList<CaptureInfo> Captures,
    IReadOnlyList<RefundInfo> Refunds);

public sealed record PayPalTransaction(
    string? TransactionId,
    string? ReferenceId,
    string? EventCode,
    string? Status,
    decimal? Amount,
    string? Currency,
    decimal? Fee,
    string? InvoiceId,
    DateTimeOffset? InitiatedAt);

public sealed record TransactionPage(IReadOnlyList<PayPalTransaction> Items, int TotalPages, string? LastRefreshed);

/// <summary>
/// Thrown for any PayPal failure. <see cref="OutcomeUnknown"/> means the write may have landed and could not be settled.
/// The message is safe to show to callers (no card data, no SDK internals).
/// </summary>
public sealed class PayPalException : Exception
{
    public PayPalException(string message, int? httpStatus, bool outcomeUnknown, string? issue = null, Exception? inner = null)
        : base(message, inner)
    {
        HttpStatus = httpStatus;
        OutcomeUnknown = outcomeUnknown;
        Issue = issue;
    }

    public int? HttpStatus { get; }
    public bool OutcomeUnknown { get; }

    /// <summary>PayPal answered with a 5xx (after one replay with the same request id). PayPal may remember that failure against the request id, so callers use a fresh id next time.</summary>
    public bool ServerError { get; init; }
    public string? Issue { get; }
}

/// <summary>The only place that talks to PayPal; wraps the paypal-server-sdk client.</summary>
public interface IPayPalGateway
{
    Task<string> CreateOrderAsync(string requestId, string invoiceId, string customId, decimal total, CancellationToken ct);

    Task<AuthorizeResult> AuthorizeAsync(string requestId, string payPalOrderId, CardInput? card, string? vaultId, CancellationToken ct);

    Task<AuthorizationInfo> GetAuthorizationAsync(string authorizationId, CancellationToken ct);

    Task<AuthorizationInfo> ReauthorizeAsync(string requestId, string authorizationId, decimal amount, CancellationToken ct);

    Task<CaptureInfo> CaptureAsync(string requestId, string authorizationId, decimal amount, CancellationToken ct);

    Task<CaptureInfo> GetCaptureAsync(string captureId, CancellationToken ct);

    Task<AuthorizationInfo> VoidAsync(string requestId, string authorizationId, CancellationToken ct);

    Task<RefundInfo> RefundAsync(string requestId, string captureId, decimal amount, CancellationToken ct);

    Task<OrderPaymentsSnapshot> GetOrderPaymentsAsync(string payPalOrderId, CancellationToken ct);

    Task<VaultedCard> CreateVaultedCardAsync(string requestId, string? customerId, string merchantCustomerId, CardInput card, CancellationToken ct);

    Task DeleteVaultedCardAsync(string tokenId, CancellationToken ct);

    Task<TransactionPage> SearchTransactionsPageAsync(DateTimeOffset start, DateTimeOffset end, int page, CancellationToken ct);
}
