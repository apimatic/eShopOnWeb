using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.Infrastructure.Services.PayPal;

public class PayPalApiException : Exception
{
    public PayPalApiException(
        int statusCode,
        string errorName,
        string message,
        IReadOnlyList<string>? issues = null,
        string? debugId = null)
        : base(message)
    {
        StatusCode = statusCode;
        ErrorName = errorName;
        Issues = issues ?? Array.Empty<string>();
        DebugId = debugId;
    }

    public int StatusCode { get; }
    public string ErrorName { get; }
    public IReadOnlyList<string> Issues { get; }
    public string? DebugId { get; }
}

public class PayPalCardBillingAddress
{
    public string? AddressLine1 { get; set; }
    public string? AddressLine2 { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    public string? CountryCode { get; set; }
}

public class PayPalCardDetails
{
    public string Number { get; set; } = string.Empty;
    public string Expiry { get; set; } = string.Empty;
    public string? SecurityCode { get; set; }
    public string? CardholderName { get; set; }
    public PayPalCardBillingAddress? BillingAddress { get; set; }
}

public class PayPalCreateOrderResult
{
    public string OrderId { get; set; } = string.Empty;
    public string? Status { get; set; }
    public PayPalAuthorizationResult? Authorization { get; set; }
}

public class PayPalAuthorizationResult
{
    public string AuthorizationId { get; set; } = string.Empty;
    public string? Status { get; set; }
    public DateTimeOffset? ExpiresAt { get; set; }
    public decimal? Amount { get; set; }
    public string? Currency { get; set; }
    public string? OrderStatus { get; set; }
    public string? CardLast4 { get; set; }
    public string? CardBrand { get; set; }
}

public class PayPalCaptureResult
{
    public string CaptureId { get; set; } = string.Empty;
    public string? Status { get; set; }
    public decimal? CapturedAmount { get; set; }
    public string? Currency { get; set; }
    public decimal? GrossAmount { get; set; }
    public decimal? PayPalFee { get; set; }
    public decimal? NetAmount { get; set; }
}

public class PayPalRefundResult
{
    public string RefundId { get; set; } = string.Empty;
    public string? Status { get; set; }
    public decimal? Amount { get; set; }
    public string? Currency { get; set; }
    public decimal? TotalRefundedAmount { get; set; }
}

public class PayPalPaymentTokenResult
{
    public string TokenId { get; set; } = string.Empty;
    public string? Last4 { get; set; }
    public string? Brand { get; set; }
    public string? Expiry { get; set; }
    public string? CardholderName { get; set; }
    public string? CustomerId { get; set; }
}

public class PayPalTransactionResult
{
    public string TransactionId { get; set; } = string.Empty;
    public string? Status { get; set; }
    public string? EventCode { get; set; }
    public string? ReferenceId { get; set; }
    public string? ReferenceType { get; set; }
    public decimal Amount { get; set; }
    public string? Currency { get; set; }
    public decimal? Fee { get; set; }
    public decimal? Net { get; set; }
    public DateTimeOffset? TransactionDate { get; set; }
    public string? InvoiceId { get; set; }
    public string? CustomId { get; set; }
    public string? Subject { get; set; }
    public string? PayerEmail { get; set; }
}

public interface IPayPalClient
{
    Task<PayPalCreateOrderResult> CreateOrderAsync(
        string referenceId,
        decimal amount,
        string currency,
        string invoiceId,
        string customId,
        string idempotencyKey,
        PayPalCardDetails? card,
        string? vaultId,
        CancellationToken cancellationToken = default);

    Task<PayPalAuthorizationResult> AuthorizeOrderAsync(
        string payPalOrderId,
        PayPalCardDetails? card,
        string? vaultId,
        string idempotencyKey,
        CancellationToken cancellationToken = default);

    Task<PayPalAuthorizationResult> ReauthorizeAuthorizationAsync(
        string authorizationId,
        decimal amount,
        string currency,
        string idempotencyKey,
        CancellationToken cancellationToken = default);

    Task<PayPalCaptureResult> CaptureAuthorizationAsync(
        string authorizationId,
        decimal amount,
        string currency,
        string idempotencyKey,
        CancellationToken cancellationToken = default);

    Task VoidAuthorizationAsync(
        string authorizationId,
        string idempotencyKey,
        CancellationToken cancellationToken = default);

    Task<PayPalRefundResult> RefundCaptureAsync(
        string captureId,
        decimal amount,
        string currency,
        string idempotencyKey,
        CancellationToken cancellationToken = default);

    Task<PayPalPaymentTokenResult> CreatePaymentTokenAsync(
        PayPalCardDetails card,
        CancellationToken cancellationToken = default);

    Task DeletePaymentTokenAsync(
        string tokenId,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<PayPalTransactionResult>> ListTransactionsAsync(
        DateTimeOffset from,
        DateTimeOffset to,
        CancellationToken cancellationToken = default);
}
