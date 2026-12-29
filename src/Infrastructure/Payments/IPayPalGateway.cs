using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.Infrastructure.Payments;

/// <summary>Card details exist only in memory for the duration of one call. Never stored, never logged.</summary>
public sealed class CardDetails
{
    public string Number { get; init; } = string.Empty;
    public int ExpiryMonth { get; init; }
    public int ExpiryYear { get; init; }
    public string SecurityCode { get; init; } = string.Empty;
    public string? NameOnCard { get; init; }
    public BillingAddress? Billing { get; init; }
    public override string ToString() => "CardDetails(redacted)";
}

public sealed class BillingAddress
{
    public string? AddressLine1 { get; init; }
    public string? City { get; init; }
    public string? State { get; init; }
    public string? PostalCode { get; init; }
    public string CountryCode { get; init; } = "US";
}

public record PayPalAuthorization(string Id, string Status, decimal? Amount, DateTimeOffset? CreatedAt, DateTimeOffset? ExpiresAt);
public record PayPalCapture(string Id, string Status, decimal? Amount, decimal? Fee, decimal? Net, string? CustomId);
public record PayPalRefundInfo(string Id, string Status, decimal? Amount, string? CustomId);
public record PayPalOrderSnapshot(string Id, string Status,
    IReadOnlyList<PayPalAuthorization> Authorizations, IReadOnlyList<PayPalCapture> Captures, IReadOnlyList<PayPalRefundInfo> Refunds);
public record AuthorizeOutcome(string OrderStatus, bool ChallengeRequired, PayPalAuthorization? Authorization, string? CardBrand, string? CardLastDigits);
public record VaultedCard(string TokenId, string? Brand, string? LastDigits, string? Expiry, bool VerificationFailed);
public record TransactionRow(string? TransactionId, string? ReferenceId, string? ReferenceType, string? EventCode, string? Status,
    decimal? Amount, string? Currency, decimal? Fee, DateTimeOffset? InitiatedAt, string? CustomField, string? InvoiceId);
public record TransactionPage(IReadOnlyList<TransactionRow> Rows, int Page, int TotalPages, int TotalItems);

/// <summary>The one boundary that talks to PayPal. Writes go out once; reads keep SDK retries.</summary>
public interface IPayPalGateway
{
    Task<string> CreateOrderAsync(decimal amount, string currency, string customId, string requestId);
    Task<AuthorizeOutcome> AuthorizeOrderAsync(string payPalOrderId, CardDetails? card, string? vaultId, string requestId);
    Task<PayPalOrderSnapshot> GetOrderAsync(string payPalOrderId, CancellationToken ct = default);
    Task<PayPalAuthorization> GetAuthorizationAsync(string authorizationId, CancellationToken ct = default);
    Task<PayPalCapture> CaptureAsync(string authorizationId, decimal amount, string currency, string requestId, CancellationToken budget = default);
    Task<PayPalCapture> GetCaptureAsync(string captureId, CancellationToken ct = default);
    Task<PayPalAuthorization> ReauthorizeAsync(string authorizationId, decimal amount, string currency, string requestId, CancellationToken budget = default);
    Task VoidAsync(string authorizationId, string requestId);
    Task<PayPalRefundInfo> RefundAsync(string captureId, decimal amount, string currency, string requestId, string customId);
    Task<PayPalRefundInfo> GetRefundAsync(string refundId, CancellationToken ct = default);
    Task<VaultedCard> CreateVaultTokenAsync(CardDetails card, string merchantCustomerId);
    Task DeleteVaultTokenAsync(string tokenId);
    Task<TransactionPage> SearchTransactionsAsync(DateTimeOffset start, DateTimeOffset end, int page, int pageSize, CancellationToken ct = default);
}
