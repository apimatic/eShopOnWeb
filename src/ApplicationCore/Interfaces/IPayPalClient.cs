using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

public class PayPalAddress
{
    public string? AddressLine1 { get; set; }
    public string? AddressLine2 { get; set; }
    public string? AdminArea1 { get; set; }
    public string? AdminArea2 { get; set; }
    public string? PostalCode { get; set; }
    public string? CountryCode { get; set; }
}

public class PayPalCardDetails
{
    public string? Number { get; set; }
    public string? Expiry { get; set; }
    public string? SecurityCode { get; set; }
    public string? Name { get; set; }
    public string? VaultId { get; set; }
    public PayPalAddress? BillingAddress { get; set; }
}

public class PayPalAuthorizeRequest
{
    public decimal Amount { get; set; }
    public string Currency { get; set; } = string.Empty;
    public string? InvoiceId { get; set; }
    public string? CustomId { get; set; }
    public string? ReferenceId { get; set; }
    public PayPalCardDetails Card { get; set; } = new();
}

public class PayPalAuthorizationResult
{
    public string PayPalOrderId { get; set; } = string.Empty;
    public string OrderStatus { get; set; } = string.Empty;
    public string AuthorizationId { get; set; } = string.Empty;
    public string AuthorizationStatus { get; set; } = string.Empty;
    public decimal Amount { get; set; }
    public string Currency { get; set; } = string.Empty;
    public DateTimeOffset? CreatedAt { get; set; }
    public DateTimeOffset? ExpiresAt { get; set; }
}

public class PayPalCaptureResult
{
    public string CaptureId { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public decimal Amount { get; set; }
    public string Currency { get; set; } = string.Empty;
    public decimal PayPalFee { get; set; }
    public decimal NetAmount { get; set; }
    public DateTimeOffset? CapturedAt { get; set; }
}

public class PayPalRefundResult
{
    public string RefundId { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public decimal Amount { get; set; }
    public string Currency { get; set; } = string.Empty;
    public decimal? TotalRefundedAmount { get; set; }
    public DateTimeOffset? CreatedAt { get; set; }
}

public class PayPalPaymentTokenResult
{
    public string TokenId { get; set; } = string.Empty;
    public string? CustomerId { get; set; }
    public string? Brand { get; set; }
    public string? Last4 { get; set; }
    public string? Expiry { get; set; }
    public string? CardholderName { get; set; }
}

public class PayPalTransaction
{
    public string? TransactionId { get; set; }
    public string? ReferenceId { get; set; }
    public string? ReferenceIdType { get; set; }
    public string? EventCode { get; set; }
    public string? Status { get; set; }
    public decimal Amount { get; set; }
    public string? Currency { get; set; }
    public decimal? FeeAmount { get; set; }
    public string? FeeCurrency { get; set; }
    public DateTimeOffset? InitiatedAt { get; set; }
    public DateTimeOffset? UpdatedAt { get; set; }
    public string? InvoiceId { get; set; }
    public string? CustomField { get; set; }
    public string? InstrumentType { get; set; }
    public string? InstrumentSubType { get; set; }
    public string? PayerEmail { get; set; }
    public string? PayerName { get; set; }
}

public interface IPayPalClient
{
    Task<PayPalAuthorizationResult> AuthorizeOrderAsync(PayPalAuthorizeRequest request, string idempotencyKey, CancellationToken cancellationToken = default);
    Task<PayPalCaptureResult> CaptureAuthorizationAsync(string authorizationId, decimal amount, string currency, string idempotencyKey, CancellationToken cancellationToken = default);
    Task<PayPalCaptureResult> GetCaptureAsync(string captureId, CancellationToken cancellationToken = default);
    Task<PayPalAuthorizationResult> ReauthorizeAsync(string authorizationId, decimal amount, string currency, string idempotencyKey, CancellationToken cancellationToken = default);
    Task VoidAuthorizationAsync(string authorizationId, string idempotencyKey, CancellationToken cancellationToken = default);
    Task<PayPalRefundResult> RefundCaptureAsync(string captureId, decimal amount, string currency, string idempotencyKey, string? customId, string? note, CancellationToken cancellationToken = default);
    Task<PayPalPaymentTokenResult> CreatePaymentTokenAsync(PayPalCardDetails card, string idempotencyKey, CancellationToken cancellationToken = default);
    Task DeletePaymentTokenAsync(string tokenId, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<PayPalTransaction>> SearchTransactionsAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken = default);
}

