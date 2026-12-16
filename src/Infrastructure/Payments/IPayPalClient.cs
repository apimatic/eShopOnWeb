using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Models.Payments;

namespace Microsoft.eShopWeb.Infrastructure.Payments;

public class PayPalPaymentTokenResult
{
    public string Id { get; set; } = string.Empty;
    public string? Brand { get; set; }
    public string? Last4 { get; set; }
    public string? Expiry { get; set; }
    public string? CardholderName { get; set; }
    public string? CustomerId { get; set; }
}

public class PayPalAuthorizationResult
{
    public string PayPalOrderId { get; set; } = string.Empty;
    public string OrderStatus { get; set; } = string.Empty;
    public string AuthorizationId { get; set; } = string.Empty;
    public string AuthorizationStatus { get; set; } = string.Empty;
    public DateTimeOffset? ExpirationTime { get; set; }
    public decimal? Amount { get; set; }
    public string? Currency { get; set; }
}

public class PayPalCaptureResult
{
    public string Id { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public decimal CapturedAmount { get; set; }
    public decimal Fee { get; set; }
    public decimal NetAmount { get; set; }
    public string Currency { get; set; } = string.Empty;
    public DateTimeOffset? CapturedAt { get; set; }
}

public class PayPalRefundResult
{
    public string Id { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public decimal Amount { get; set; }
    public string Currency { get; set; } = string.Empty;
}

public interface IPayPalClient
{
    Task<PayPalPaymentTokenResult> CreatePaymentTokenAsync(CardInput card, string merchantCustomerId, CancellationToken cancellationToken = default);
    Task DeletePaymentTokenAsync(string tokenId, CancellationToken cancellationToken = default);
    Task<PayPalAuthorizationResult> CreateAuthorizedOrderAsync(string? vaultId, CardInput? card, decimal amount, string currency, int orderId, CancellationToken cancellationToken = default);
    Task<PayPalAuthorizationResult> ReauthorizeAsync(string authorizationId, decimal amount, string currency, CancellationToken cancellationToken = default);
    Task<PayPalCaptureResult> CaptureAuthorizationAsync(string authorizationId, decimal amount, string currency, int orderId, CancellationToken cancellationToken = default);
    Task VoidAuthorizationAsync(string authorizationId, int orderId, CancellationToken cancellationToken = default);
    Task<PayPalRefundResult> RefundCaptureAsync(string captureId, decimal amount, string currency, int orderId, string idempotencyKey, string? reason, CancellationToken cancellationToken = default);
    Task<List<PayPalTransactionRecord>> SearchTransactionsAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken = default);
}
