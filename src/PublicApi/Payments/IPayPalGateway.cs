using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public sealed record BillingAddress(string CountryCode, string? Line1, string? Line2, string? City, string? State, string? PostalCode);

/// <summary>Card details in transit. Never persisted or logged: ToString is deliberately redacted.</summary>
public sealed record CardDetails(string? Name, string Number, string Expiry, string SecurityCode, BillingAddress? Billing)
{
    public override string ToString() => "CardDetails { redacted }";
}

public sealed record AuthInfo(string Id, string Status, decimal? Amount, string? Currency,
    DateTimeOffset? CreatedAt, DateTimeOffset? ExpiresAt, string? Reason);

public sealed record CaptureInfo(string Id, string Status, decimal? Amount, decimal? Fee, decimal? Net);

public sealed record RefundInfo(string Id, string Status, decimal? Amount);

public sealed record AuthorizeCardRequest(decimal Amount, string Currency, string RequestKey, string InvoiceId,
    string CustomId, CardDetails? Card, string? VaultId);

public sealed record AuthorizeOutcome(string PayPalOrderId, string OrderStatus, AuthInfo? Authorization, bool PayerActionRequired);

public sealed record SaveCardOutcome(bool PayerActionRequired, VaultedCard? Card);

public sealed record VaultedCard(string TokenId, string CustomerId, string? Brand, string? LastDigits, string? Expiry);

public sealed record TransactionRow(string? TransactionId, string? ReferenceId, string? InvoiceId, string? CustomField,
    string? EventCode, string? Status, decimal? Amount, string? Currency, decimal? Fee, DateTimeOffset? Date);

public sealed record TransactionPageResult(IReadOnlyList<TransactionRow> Rows, int Page, int TotalPages);

public enum PayPalFailureKind
{
    /// <summary>PayPal answered with a definite refusal (4xx/5xx status); nothing was done.</summary>
    Refused,
    /// <summary>No usable answer: the write may or may not have taken effect.</summary>
    Unknown,
    /// <summary>Our own credentials or configuration were rejected.</summary>
    Unavailable
}

public class PayPalGatewayException : Exception
{
    public PayPalFailureKind Kind { get; }
    public int? HttpStatus { get; }
    public string? DebugId { get; }
    public IReadOnlyList<string> Issues { get; }

    public PayPalGatewayException(PayPalFailureKind kind, int? httpStatus, string message, string? debugId,
        IReadOnlyList<string>? issues, Exception? inner = null) : base(message, inner)
    {
        Kind = kind;
        HttpStatus = httpStatus;
        DebugId = debugId;
        Issues = issues ?? Array.Empty<string>();
    }

    public bool IsNotFound => Kind == PayPalFailureKind.Refused && HttpStatus == 404;
    public bool HasIssue(string issue) => Issues.Contains(issue, StringComparer.OrdinalIgnoreCase);
}

/// <summary>Everything the app asks of PayPal. One implementation talks to PayPal through the PayPal Server SDK.</summary>
public interface IPayPalGateway
{
    Task<AuthorizeOutcome> AuthorizeAsync(AuthorizeCardRequest request, CancellationToken ct);
    Task<AuthInfo> GetAuthorizationAsync(string authorizationId, CancellationToken ct);
    Task<AuthInfo> ReauthorizeAsync(string authorizationId, string requestKey, decimal amount, string currency, CancellationToken ct);
    Task<CaptureInfo> CaptureAsync(string authorizationId, string requestKey, decimal amount, string currency, CancellationToken ct);
    Task<CaptureInfo> GetCaptureAsync(string captureId, CancellationToken ct);
    Task<AuthInfo> VoidAsync(string authorizationId, string requestKey, CancellationToken ct);
    Task<RefundInfo> RefundAsync(string captureId, string requestKey, decimal amount, string currency, string reference, CancellationToken ct);
    Task<RefundInfo> GetRefundAsync(string refundId, CancellationToken ct);

    Task<SaveCardOutcome> SaveCardAsync(CardDetails card, string? existingCustomerId, CancellationToken ct);
    Task<IReadOnlyList<VaultedCard>> ListCardsAsync(string customerId, CancellationToken ct);
    Task DeleteCardAsync(string paymentTokenId, CancellationToken ct);
    /// <summary>The vaulted card, or null when PayPal does not hold it (any more).</summary>
    Task<VaultedCard?> GetCardAsync(string paymentTokenId, CancellationToken ct);

    Task<TransactionPageResult> SearchTransactionsAsync(DateTimeOffset start, DateTimeOffset end, int page, CancellationToken ct);
}
