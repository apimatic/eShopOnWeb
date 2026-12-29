using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>Card details exactly as received from the shopper. Never persisted, never logged.</summary>
public sealed record CardInput(string Number, string Expiry, string? SecurityCode, string? Name,
    string? BillingCountryCode, string? BillingStreet, string? BillingCity, string? BillingState, string? BillingPostalCode)
{
    public override string ToString() => "CardInput { ... }"; // keep card data out of any accidental log
}

public sealed record VaultedCard(string PaymentMethodId, string? Brand, string? Last4, string? Expiry);

public sealed record GatewayAuthorization(string Id, string Status, decimal Amount, string Currency,
    DateTimeOffset? CreatedAt, DateTimeOffset? UpdatedAt, DateTimeOffset? ExpiresAt);

public sealed record GatewayCapture(string Id, string Status, decimal Amount, string Currency, decimal? Fee, decimal? Net,
    DateTimeOffset? CreatedAt, string? CustomId);

public sealed record GatewayRefund(string Id, string Status, decimal Amount, string Currency, string? CustomId,
    DateTimeOffset? CreatedAt);

public sealed record GatewayOrder(string Id, string Status, bool RequiresPayerAction, decimal Amount, string Currency,
    IReadOnlyList<GatewayAuthorization> Authorizations, IReadOnlyList<GatewayCapture> Captures,
    IReadOnlyList<GatewayRefund> Refunds);

public sealed record CreateGatewayOrder(decimal Amount, string Currency, string CustomId, string RequestId,
    CardInput? Card, string? VaultId);

public sealed record GatewayTransaction(string? TransactionId, string? ReferenceId, string? EventCode,
    DateTimeOffset? Date, decimal? Amount, string? Currency, string? Status, string? InvoiceId, string? CustomField);

public sealed record GatewaySearchPage(IReadOnlyList<GatewayTransaction> Transactions, int Page, int TotalPages,
    DateTimeOffset? LastRefreshed);

public enum GatewayFailureKind
{
    /// <summary>PayPal refused the request (4xx the caller can act on).</summary>
    Rejected,
    /// <summary>PayPal said the thing does not exist.</summary>
    NotFound,
    /// <summary>Our credentials/quota or PayPal itself failed: nothing the caller did wrong.</summary>
    Unavailable,
    /// <summary>No usable answer (timeout, dropped connection): a write may or may not have taken effect.</summary>
    OutcomeUnknown
}

public sealed class PaymentGatewayException : Exception
{
    public GatewayFailureKind Kind { get; }
    public int? PayPalStatus { get; }
    public string? DebugId { get; }
    /// <summary>PayPal issue codes (e.g. INSTRUMENT_DECLINED); contain no card data.</summary>
    public IReadOnlyList<string> Issues { get; }

    public PaymentGatewayException(GatewayFailureKind kind, string message, int? status = null, string? debugId = null,
        IReadOnlyList<string>? issues = null, Exception? inner = null) : base(message, inner)
    {
        Kind = kind;
        PayPalStatus = status;
        DebugId = debugId;
        Issues = issues ?? Array.Empty<string>();
    }
}

/// <summary>The payment processor (PayPal). Every method throws <see cref="PaymentGatewayException"/> on failure.</summary>
public interface IPaymentGateway
{
    string Currency { get; }

    // Orders
    Task<GatewayOrder> CreateOrderAsync(CreateGatewayOrder command, CancellationToken ct);
    Task<GatewayOrder> AuthorizeOrderAsync(string payPalOrderId, string requestId, CancellationToken ct);
    Task<GatewayOrder> GetOrderAsync(string payPalOrderId, CancellationToken ct);

    // Authorizations / captures / refunds
    Task<GatewayAuthorization> GetAuthorizationAsync(string authorizationId, CancellationToken ct);
    Task<GatewayAuthorization> ReauthorizeAsync(string authorizationId, decimal amount, string requestId, CancellationToken ct);
    Task<GatewayAuthorization> VoidAsync(string authorizationId, string requestId, CancellationToken ct);
    Task<GatewayCapture> CaptureAsync(string authorizationId, decimal amount, string requestId, CancellationToken ct);
    Task<GatewayCapture> GetCaptureAsync(string captureId, CancellationToken ct);
    Task<GatewayRefund> RefundAsync(string captureId, decimal? amount, string customId, string requestId, CancellationToken ct);

    // Vault
    Task<VaultedCard> VaultCardAsync(string customerId, CardInput card, string requestId, CancellationToken ct);
    Task<VaultedCard?> GetVaultedCardAsync(string paymentMethodId, CancellationToken ct);
    Task DeleteVaultedCardAsync(string paymentMethodId, CancellationToken ct);
    Task<IReadOnlyList<VaultedCard>> ListVaultedCardsAsync(string customerId, CancellationToken ct);

    // Reporting (one window of at most 31 days, one page)
    Task<GatewaySearchPage> SearchTransactionsAsync(DateTimeOffset start, DateTimeOffset end, int page, int pageSize, CancellationToken ct);
}
