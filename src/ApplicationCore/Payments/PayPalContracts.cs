using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Entities.BuyerAggregate;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;

namespace Microsoft.eShopWeb.ApplicationCore.Payments;

public sealed class PayPalLink
{
    public string? Href { get; set; }
    public string? Rel { get; set; }
    public string? Method { get; set; }
}

public sealed class PayPalAddress
{
    public string? AddressLine1 { get; set; }
    public string? AddressLine2 { get; set; }
    public string? AdminArea1 { get; set; }
    public string? AdminArea2 { get; set; }
    public string? PostalCode { get; set; }
    public string? CountryCode { get; set; }
}

public sealed class PayPalCardPaymentSource
{
    public string? VaultId { get; set; }
    public bool UseStoredCredential { get; set; }
    public string? Number { get; set; }
    public string? Expiry { get; set; }
    public string? SecurityCode { get; set; }
    public string? Name { get; set; }
    public PayPalAddress? BillingAddress { get; set; }
}

public sealed class PayPalCreateOrderRequest
{
    public string CurrencyCode { get; set; } = string.Empty;
    public decimal Amount { get; set; }
    public string ReferenceId { get; set; } = string.Empty;
    public string CustomId { get; set; } = string.Empty;
    public string InvoiceId { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public PayPalCardPaymentSource Card { get; set; } = new();
}

public sealed class PayPalOrderResult
{
    public string Id { get; set; } = string.Empty;
    public string? Intent { get; set; }
    public string? Status { get; set; }
    public List<PayPalLink> Links { get; set; } = new();
    public PayPalAuthorizationResult? Authorization { get; set; }
    public string? CardBrand { get; set; }
    public string? CardLast4 { get; set; }
    public bool RequiresPayerAction { get; set; }
}

public sealed class PayPalAuthorizationResult
{
    public string Id { get; set; } = string.Empty;
    public string? Status { get; set; }
    public string? CurrencyCode { get; set; }
    public decimal? Amount { get; set; }
    public DateTimeOffset? ExpirationTime { get; set; }
    public DateTimeOffset? CreateTime { get; set; }
    public DateTimeOffset? UpdateTime { get; set; }
    public string? StatusReason { get; set; }
}

public sealed class PayPalCaptureResult
{
    public string Id { get; set; } = string.Empty;
    public string? Status { get; set; }
    public string? CurrencyCode { get; set; }
    public decimal? Amount { get; set; }
    public decimal? GrossAmount { get; set; }
    public decimal? FeeAmount { get; set; }
    public decimal? NetAmount { get; set; }
    public bool? FinalCapture { get; set; }
    public DateTimeOffset? CreateTime { get; set; }
    public DateTimeOffset? UpdateTime { get; set; }
    public string? StatusReason { get; set; }
}

public sealed class PayPalRefundResult
{
    public string Id { get; set; } = string.Empty;
    public string? Status { get; set; }
    public string? CurrencyCode { get; set; }
    public decimal? Amount { get; set; }
    public string? NoteToPayer { get; set; }
    public decimal? TotalRefundedAmount { get; set; }
    public DateTimeOffset? CreateTime { get; set; }
    public DateTimeOffset? UpdateTime { get; set; }
}

public sealed class PayPalSetupTokenRequest
{
    public string CustomerId { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Number { get; set; } = string.Empty;
    public string Expiry { get; set; } = string.Empty;
    public string SecurityCode { get; set; } = string.Empty;
    public PayPalAddress BillingAddress { get; set; } = new();
}

public sealed class PayPalSetupTokenResult
{
    public string Id { get; set; } = string.Empty;
    public string? Status { get; set; }
    public string? CustomerId { get; set; }
    public string? CardBrand { get; set; }
    public string? CardLast4 { get; set; }
    public string? CardExpiry { get; set; }
    public List<PayPalLink> Links { get; set; } = new();
}

public sealed class PayPalPaymentTokenResult
{
    public string Id { get; set; } = string.Empty;
    public string? CustomerId { get; set; }
    public string? CardBrand { get; set; }
    public string? CardLast4 { get; set; }
    public string? CardExpiry { get; set; }
    public DateTimeOffset? CreateTime { get; set; }
}

public sealed class PayPalApiException : Exception
{
    public int StatusCode { get; }
    public string ErrorName { get; }
    public string? DebugId { get; }
    public IReadOnlyList<string> Issues { get; }

    public PayPalApiException(
        int statusCode,
        string errorName,
        string message,
        string? debugId,
        IReadOnlyList<string>? issues = null)
        : base(message)
    {
        StatusCode = statusCode;
        ErrorName = errorName;
        DebugId = debugId;
        Issues = issues ?? Array.Empty<string>();
    }
}

public interface IPayPalClient
{
    Task<PayPalOrderResult> CreateOrderAsync(PayPalCreateOrderRequest request, string requestId, CancellationToken cancellationToken);
    Task<PayPalAuthorizationResult> GetAuthorizationAsync(string authorizationId, CancellationToken cancellationToken);
    Task<PayPalAuthorizationResult> ReauthorizeAsync(string authorizationId, decimal amount, string currencyCode, string requestId, CancellationToken cancellationToken);
    Task<PayPalCaptureResult> CaptureAuthorizationAsync(string authorizationId, decimal amount, string currencyCode, string requestId, CancellationToken cancellationToken);
    Task<PayPalAuthorizationResult> VoidAuthorizationAsync(string authorizationId, string requestId, CancellationToken cancellationToken);
    Task<PayPalRefundResult> RefundCaptureAsync(string captureId, decimal? amount, string currencyCode, string? noteToPayer, string requestId, CancellationToken cancellationToken);
    Task<PayPalSetupTokenResult> CreateSetupTokenAsync(PayPalSetupTokenRequest request, string requestId, CancellationToken cancellationToken);
    Task<PayPalPaymentTokenResult> CreatePaymentTokenAsync(string setupTokenId, string customerId, string requestId, CancellationToken cancellationToken);
    Task DeletePaymentTokenAsync(string paymentTokenId, CancellationToken cancellationToken);
    Task<IReadOnlyList<PayPalTransactionRecord>> SearchTransactionsAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken);
}

public interface IPaymentService
{
    Task<Order> CreateOrderAsync(string buyerId, IReadOnlyList<OrderLineInput> lines, ShippingAddressInput? shippingAddress, CancellationToken cancellationToken = default);
    Task<OrderWithRefunds> PayOrderAsync(string buyerId, int orderId, PaymentCardInput? card, int? savedPaymentMethodId, CancellationToken cancellationToken = default);
    Task<OrderWithRefunds> FulfilOrderAsync(int orderId, CancellationToken cancellationToken = default);
    Task<OrderWithRefunds> CancelOrderAsync(int orderId, CancellationToken cancellationToken = default);
    Task<RefundOperationResult> RefundOrderAsync(string buyerId, int orderId, decimal? amount, string idempotencyKey, string? noteToPayer, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<OrderWithRefunds>> GetMyOrdersAsync(string buyerId, CancellationToken cancellationToken = default);
    Task<ReconciliationReport> ReconcileAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken = default);
    Task<PaymentMethod> SavePaymentMethodAsync(string ownerId, PaymentCardInput card, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<PaymentMethod>> GetPaymentMethodsAsync(string ownerId, CancellationToken cancellationToken = default);
    Task DeletePaymentMethodAsync(string ownerId, int paymentMethodId, CancellationToken cancellationToken = default);
}
