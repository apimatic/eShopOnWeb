using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>What the caller of the application is told when a payment operation cannot be completed.</summary>
public class PaymentException : Exception
{
    public PaymentException(int statusCode, string code, string message, PaymentOutcome outcome = PaymentOutcome.Refused,
        string? debugId = null, Exception? inner = null) : base(message, inner)
    {
        StatusCode = statusCode;
        Code = code;
        Outcome = outcome;
        DebugId = debugId;
    }

    public int StatusCode { get; }
    /// <summary>HTTP status PayPal answered with, when it answered.</summary>
    public int? ProviderStatus { get; init; }
    public string Code { get; }
    public string? DebugId { get; }
    public PaymentOutcome Outcome { get; }
}

public enum PaymentOutcome
{
    /// <summary>PayPal definitively refused (or the call never left): nothing happened.</summary>
    Refused,
    /// <summary>The write may or may not have landed at PayPal.</summary>
    Unknown,
}

/// <summary>Card details held only in memory for the duration of one call. Never persisted, never logged.</summary>
public sealed class CardInput
{
    public string Number { get; init; } = string.Empty;
    /// <summary>YYYY-MM</summary>
    public string Expiry { get; init; } = string.Empty;
    public string SecurityCode { get; init; } = string.Empty;
    public string? Name { get; init; }
    public string BillingCountryCode { get; init; } = "US";
    public string? BillingPostalCode { get; init; }
    public string? BillingAddressLine1 { get; init; }
    public string? BillingCity { get; init; }
    public string? BillingState { get; init; }

    public override string ToString() => "CardInput(redacted)";
}

public record AuthorizationInfo(string Id, string Status, decimal? Amount, string? Currency, DateTimeOffset? CreatedAt, DateTimeOffset? ExpiresAt);

public record AuthorizeResult(string PayPalOrderStatus, bool PayerActionRequired, AuthorizationInfo? Authorization);

public record CaptureInfo(string Id, string Status, decimal? Gross, decimal? Fee, decimal? Net, string? Currency, DateTimeOffset? CreatedAt);

public record RefundInfo(string Id, string Status, decimal? Amount);

public record VaultedCard(string VaultId, string Brand, string Last4, string? Expiry);

public record SearchedTransaction(string TransactionId, string? EventCode, string? Status, decimal? Amount, string? Currency,
    decimal? Fee, DateTimeOffset? InitiatedAt, string? ReferenceId, string? InvoiceId, string? CustomField);

public record SearchPage(int Page, int TotalPages, IReadOnlyList<SearchedTransaction> Items);

/// <summary>The single door to PayPal. Every method already translates SDK failures into <see cref="PaymentException"/>.</summary>
public interface IPayPalGateway
{
    string Currency { get; }
    Task<string> CreateOrderAsync(string reference, decimal amount, string requestId, CancellationToken ct);
    Task<AuthorizeResult> AuthorizeOrderAsync(string payPalOrderId, string requestId, CardInput? card, string? vaultId, CancellationToken ct);
    /// <summary>Settles an unknown authorize: the authorization PayPal holds for that order, if any.</summary>
    Task<AuthorizationInfo?> FindOrderAuthorizationAsync(string payPalOrderId, CancellationToken ct);
    Task<AuthorizationInfo> GetAuthorizationAsync(string authorizationId, CancellationToken ct);
    Task<AuthorizationInfo> ReauthorizeAsync(string authorizationId, string requestId, CancellationToken ct);
    Task<CaptureInfo> CaptureAsync(string authorizationId, decimal amount, string requestId, CancellationToken ct);
    Task<CaptureInfo> GetCaptureAsync(string captureId, CancellationToken ct);
    /// <summary>Settles an unknown capture: the capture PayPal holds for that order, if any.</summary>
    Task<CaptureInfo?> FindOrderCaptureAsync(string payPalOrderId, CancellationToken ct);
    Task<AuthorizationInfo> VoidAsync(string authorizationId, string requestId, CancellationToken ct);
    Task<RefundInfo> RefundAsync(string captureId, decimal? amount, string requestId, CancellationToken ct);
    Task<VaultedCard> VaultCardAsync(CardInput card, string merchantCustomerId, string requestId, CancellationToken ct);
    Task DeleteVaultedCardAsync(string vaultId, CancellationToken ct);
    Task<bool> VaultedCardExistsAsync(string vaultId, CancellationToken ct);
    Task<SearchPage> SearchTransactionsAsync(DateTimeOffset from, DateTimeOffset to, int page, int pageSize, CancellationToken ct);
}
