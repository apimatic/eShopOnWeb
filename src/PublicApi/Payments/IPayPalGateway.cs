using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public sealed record CardBillingAddress(string? AddressLine1, string? AddressLine2, string? City, string? State, string? PostalCode, string CountryCode);

/// <summary>Raw card details. Lives only for the duration of one request; never persisted or logged.</summary>
public sealed record CardInput(string Number, string Expiry, string SecurityCode, string? Name, CardBillingAddress? BillingAddress)
{
    public override string ToString() => "CardInput(redacted)";
}

public sealed record AuthInfo(string Id, string? Status, decimal? Amount, DateTimeOffset? CreatedAt, DateTimeOffset? ExpiresAt);
public sealed record CaptureInfo(string Id, string? Status, decimal? Amount, decimal? Fee, decimal? Net);
public sealed record RefundInfo(string Id, string? Status, decimal? Amount);
public sealed record VaultedCard(string VaultId, string? Brand, string? LastDigits, string? Expiry);
public sealed record TransactionInfo(string TransactionId, string? ReferenceId, string? EventCode, string? Status, string? InvoiceId,
    decimal? Amount, string? Currency, decimal? Fee, DateTimeOffset? InitiatedAt);
public sealed record TransactionPage(IReadOnlyList<TransactionInfo> Items, int Page, int TotalPages);

/// <summary>Every PayPal interaction of the application, expressed in the application's own types.</summary>
public interface IPayPalGateway
{
    Task<string> CreateOrderAsync(string requestId, string referenceId, string invoiceId, string amount, string currency, CancellationToken ct);
    Task<AuthInfo> AuthorizeAsync(string paypalOrderId, string requestId, CardInput? card, string? vaultId, CancellationToken ct);
    Task<AuthInfo?> FindAuthorizationAsync(string paypalOrderId, CancellationToken ct);
    Task<AuthInfo> GetAuthorizationAsync(string authorizationId, CancellationToken ct);
    Task<AuthInfo> ReauthorizeAsync(string authorizationId, string requestId, string amount, string currency, CancellationToken ct);
    Task<CaptureInfo> CaptureAsync(string authorizationId, string requestId, CancellationToken ct);
    Task<CaptureInfo?> FindCaptureAsync(string paypalOrderId, CancellationToken ct);
    Task<CaptureInfo> GetCaptureAsync(string captureId, CancellationToken ct);
    Task<AuthInfo> VoidAsync(string authorizationId, string requestId, CancellationToken ct);
    Task<RefundInfo> RefundAsync(string captureId, string requestId, string invoiceId, string amount, string currency, CancellationToken ct);
    Task<RefundInfo?> FindRefundAsync(string paypalOrderId, string invoiceId, CancellationToken ct);
    Task<VaultedCard> VaultCardAsync(string customerId, string requestId, CardInput card, CancellationToken ct);
    /// <summary>Deletes the vaulted card; an already-deleted token counts as success.</summary>
    Task DeleteVaultedCardAsync(string vaultId, CancellationToken ct);
    Task<TransactionPage> SearchTransactionsAsync(DateTimeOffset start, DateTimeOffset end, int page, CancellationToken ct);
}
