using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.ApplicationCore.Payments;

public interface IPayPalClient
{
    Task<PayPalOrderResult> CreateOrderAsync(string amount, string currency, int orderId, string invoiceId, string requestId, CancellationToken cancellationToken = default);
    Task<PayPalAuthorizationResult> AuthorizeOrderAsync(string payPalOrderId, IDictionary<string, object?> paymentSource, string requestId, CancellationToken cancellationToken = default);
    Task<PayPalCaptureResult> CaptureAuthorizationAsync(string authorizationId, string amount, string currency, string invoiceId, string requestId, CancellationToken cancellationToken = default);
    Task<PayPalAuthorizationResult> ReauthorizeAuthorizationAsync(string authorizationId, string amount, string currency, string requestId, CancellationToken cancellationToken = default);
    Task<string?> VoidAuthorizationAsync(string authorizationId, string requestId, CancellationToken cancellationToken = default);
    Task<PayPalRefundResult> RefundCaptureAsync(string captureId, string? amount, string currency, string requestId, CancellationToken cancellationToken = default);
    Task<PayPalSetupTokenResult> CreateSetupTokenAsync(CardDetailsInput card, string customerId, string requestId, CancellationToken cancellationToken = default);
    Task<PayPalPaymentTokenResult> CreatePaymentTokenAsync(string setupTokenId, string customerId, string requestId, CancellationToken cancellationToken = default);
    Task DeletePaymentTokenAsync(string paymentTokenId, CancellationToken cancellationToken = default);
    Task<PayPalTransactionPage> SearchTransactionsAsync(DateTimeOffset start, DateTimeOffset end, int page, int pageSize, CancellationToken cancellationToken = default);
}

public class PayPalOrderResult
{
    public string Id { get; set; } = string.Empty;
    public string? Status { get; set; }
}

public class PayPalAuthorizationResult
{
    public string? PayPalOrderId { get; set; }
    public string? OrderStatus { get; set; }
    public string? AuthorizationId { get; set; }
    public string? AuthorizationStatus { get; set; }
    public DateTimeOffset? ExpirationTime { get; set; }
    public bool PayerActionRequired { get; set; }
    public string? PayerActionUrl { get; set; }
}

public class PayPalCaptureResult
{
    public string Id { get; set; } = string.Empty;
    public string? Status { get; set; }
    public decimal? CapturedAmount { get; set; }
    public string? Currency { get; set; }
    public decimal? PaypalFee { get; set; }
    public decimal? NetAmount { get; set; }
}

public class PayPalRefundResult
{
    public string Id { get; set; } = string.Empty;
    public string? Status { get; set; }
    public decimal? Amount { get; set; }
    public string? Currency { get; set; }
    public decimal? PaypalFee { get; set; }
    public decimal? NetAmount { get; set; }
    public decimal? TotalRefundedAmount { get; set; }
}

public class PayPalSetupTokenResult
{
    public string Id { get; set; } = string.Empty;
    public string? Status { get; set; }
}

public class PayPalPaymentTokenResult
{
    public string Id { get; set; } = string.Empty;
    public string? Brand { get; set; }
    public string? LastDigits { get; set; }
    public string? Expiry { get; set; }
    public string? CardholderName { get; set; }
}

public class PayPalTransactionPage
{
    public List<PayPalTransactionInfo> Transactions { get; set; } = new();
    public int TotalPages { get; set; }
    public int TotalItems { get; set; }
    public int Page { get; set; }
}
