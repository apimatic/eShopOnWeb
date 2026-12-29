using System.Threading;
using System.Threading.Tasks;
using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public sealed class BillingAddress
{
    public string? AddressLine1 { get; set; }
    public string? AddressLine2 { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    public string? CountryCode { get; set; }
}

/// <summary>Raw card details exactly as the shopper typed them. Transient: forwarded to PayPal, never persisted or logged.</summary>
public sealed class CardInput
{
    public string? Number { get; set; }
    /// <summary>"YYYY-MM" (also accepts "MM/YY" and "MM/YYYY").</summary>
    public string? Expiry { get; set; }
    public string? SecurityCode { get; set; }
    public string? Name { get; set; }
    public BillingAddress? BillingAddress { get; set; }

    public override string ToString() => "CardInput(***)";
}

public sealed record AuthorizationInfo(string Id, string? Status, decimal? Amount, DateTimeOffset? ExpiresAt, DateTimeOffset? CreatedAt);

public sealed record GatewayOrderResult(string OrderId, string? Status, AuthorizationInfo? Authorization, bool PayerActionRequired);

public sealed record CaptureInfo(string Id, string? Status, decimal? Gross, decimal? Fee, decimal? Net);

public sealed record RefundInfo(string Id, string? Status, decimal? Amount);

public sealed record VaultedCard(string VaultId, string? CustomerId, string Brand, string LastDigits, string? Expiry);

public sealed record PayPalTransaction(string? TransactionId, string? ReferenceId, string? EventCode, DateTimeOffset? InitiatedAt,
    decimal? Amount, string? Currency, decimal? Fee, string? Status, string? InvoiceId, string? CustomField);

public sealed record TransactionPage(IReadOnlyList<PayPalTransaction> Transactions, int Page, int TotalPages, string? LastRefreshed);

/// <summary>Everything the app needs from PayPal, in the app's own terms.</summary>
public interface IPayPalGateway
{
    Task<GatewayOrderResult> CreateAuthorizedOrderAsync(string requestId, string customId, decimal amount, string currency,
        CardInput? card, string? vaultId, CancellationToken ct);
    Task<GatewayOrderResult> AuthorizeOrderAsync(string requestId, string payPalOrderId, CardInput? card, string? vaultId, CancellationToken ct);
    Task<GatewayOrderResult> GetOrderAsync(string payPalOrderId, CancellationToken ct);
    Task<AuthorizationInfo> GetAuthorizationAsync(string authorizationId, CancellationToken ct);
    Task<AuthorizationInfo> ReauthorizeAsync(string requestId, string authorizationId, decimal amount, string currency, CancellationToken ct);
    Task<CaptureInfo> CaptureAsync(string requestId, string authorizationId, decimal amount, string currency, string customId, CancellationToken ct);
    Task<CaptureInfo> GetCaptureAsync(string captureId, CancellationToken ct);
    Task VoidAsync(string requestId, string authorizationId, CancellationToken ct);
    Task<RefundInfo> RefundAsync(string requestId, string captureId, decimal? amount, string currency, CancellationToken ct);
    Task<RefundInfo> GetRefundAsync(string refundId, CancellationToken ct);
    Task<VaultedCard> SaveCardAsync(string merchantCustomerId, string? payPalCustomerId, CardInput card, CancellationToken ct);
    Task DeleteSavedCardAsync(string vaultId, CancellationToken ct);
    Task<TransactionPage> SearchTransactionsAsync(DateTimeOffset from, DateTimeOffset to, int page, CancellationToken ct);
}
