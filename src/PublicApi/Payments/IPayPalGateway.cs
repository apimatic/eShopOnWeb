using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public record CardInput(string Number, string Expiry, string SecurityCode, string? Name, BillingAddressInput? BillingAddress);
public record BillingAddressInput(string? AddressLine1, string? AddressLine2, string? City, string? State, string? PostalCode, string CountryCode);

public record PayPalOrderInfo(string Id, string Status);
public record AuthorizationInfo(string Id, string Status, decimal? Amount, DateTimeOffset? CreatedAt, DateTimeOffset? ExpiresAt);
/// <summary>Result of authorizing a PayPal order: the hold, or the reason it needs a human (3DS challenge).</summary>
public record AuthorizeResult(string OrderStatus, AuthorizationInfo? Authorization, bool ChallengeRequired);
public record CaptureInfo(string Id, string Status, decimal? Amount, decimal? Fee, decimal? Net);
public record RefundInfo(string Id, string Status, decimal? Amount, string? CustomId);
public record VaultedCard(string TokenId, string Brand, string LastDigits, string? Expiry);
public record PayPalTransaction(string? TransactionId, string? ReferenceId, string? InvoiceId, string? EventCode, string? Status,
    decimal? Amount, string? Currency, decimal? Fee, DateTimeOffset? InitiatedAt);
public record TransactionPage(IReadOnlyList<PayPalTransaction> Transactions, int Page, int TotalPages, int TotalItems);

/// <summary>Everything this application asks of PayPal. One implementation over the PayPal Server SDK.</summary>
public interface IPayPalGateway
{
    Task<PayPalOrderInfo> CreateOrderAsync(string requestId, string invoiceId, decimal amount, CancellationToken ct);
    /// <summary>Authorize with a one-off card (card) or a vaulted card (vaultId).</summary>
    Task<AuthorizeResult> AuthorizeOrderAsync(string requestId, string payPalOrderId, CardInput? card, string? vaultId, CancellationToken ct);
    Task<AuthorizationInfo?> GetAuthorizationAsync(string authorizationId, CancellationToken ct);
    Task<AuthorizationInfo> ReauthorizeAsync(string requestId, string authorizationId, decimal amount, CancellationToken ct);
    Task<CaptureInfo> CaptureAsync(string requestId, string authorizationId, string invoiceId, decimal amount, CancellationToken ct);
    /// <summary>The capture PayPal holds for an order, if any (used to settle a capture whose answer was lost).</summary>
    Task<CaptureInfo?> FindCaptureForOrderAsync(string payPalOrderId, string invoiceId, CancellationToken ct);
    /// <summary>The authorization PayPal holds for an order, if any (settles an authorize whose answer was lost).</summary>
    Task<AuthorizationInfo?> FindAuthorizationForOrderAsync(string payPalOrderId, CancellationToken ct);
    /// <summary>The refund PayPal holds under our custom id, if any (settles a refund whose answer was lost).</summary>
    Task<RefundInfo?> FindRefundByCustomIdAsync(string payPalOrderId, string customId, CancellationToken ct);
    Task<CaptureInfo?> GetCaptureAsync(string captureId, CancellationToken ct);
    Task<AuthorizationInfo> VoidAsync(string requestId, string authorizationId, CancellationToken ct);
    Task<RefundInfo> RefundAsync(string requestId, string captureId, decimal? amount, string customId, CancellationToken ct);
    Task<VaultedCard> VaultCardAsync(string requestId, string merchantCustomerId, CardInput card, CancellationToken ct);
    Task DeleteVaultedCardAsync(string tokenId, CancellationToken ct);
    Task<TransactionPage> SearchTransactionsAsync(DateTimeOffset from, DateTimeOffset to, int page, int pageSize, CancellationToken ct);
}
