using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.Infrastructure.Payments.PayPal;

public interface IPayPalClient
{
    Task<PayPalOrderResponse> CreateOrderAsync(
        PayPalCreateOrderRequest request,
        string? requestId,
        CancellationToken cancellationToken = default);

    Task<PayPalOrderResponse> GetOrderAsync(string orderId, CancellationToken cancellationToken = default);

    Task<PayPalOrderResponse> AuthorizeOrderAsync(
        string orderId,
        PayPalOrderAuthorizeRequest request,
        string? requestId,
        CancellationToken cancellationToken = default);

    Task<PayPalAuthorization> ReauthorizePaymentAsync(
        string authorizationId,
        PayPalReauthorizeRequest request,
        string? requestId,
        CancellationToken cancellationToken = default);

    Task<PayPalCapture> CaptureAuthorizationAsync(
        string authorizationId,
        PayPalCaptureRequest request,
        string? requestId,
        CancellationToken cancellationToken = default);

    Task<PayPalAuthorization?> VoidAuthorizationAsync(
        string authorizationId,
        string? requestId,
        CancellationToken cancellationToken = default);

    Task<PayPalRefund> RefundCaptureAsync(
        string captureId,
        PayPalRefundRequest request,
        string? requestId,
        CancellationToken cancellationToken = default);

    Task<PayPalPaymentTokenResponse> CreatePaymentTokenAsync(
        PayPalCreatePaymentTokenRequest request,
        string? requestId,
        CancellationToken cancellationToken = default);

    Task DeletePaymentTokenAsync(string tokenId, CancellationToken cancellationToken = default);

    Task<List<PayPalTransactionDetail>> SearchTransactionsAsync(
        DateTimeOffset from,
        DateTimeOffset to,
        CancellationToken cancellationToken = default);
}

public class PayPalApiException : Exception
{
    public PayPalApiException(
        int statusCode,
        string message,
        string? errorName = null,
        string? debugId = null,
        IReadOnlyList<PayPalErrorDetail>? details = null)
        : base(message)
    {
        StatusCode = statusCode;
        ErrorName = errorName;
        DebugId = debugId;
        Details = details ?? Array.Empty<PayPalErrorDetail>();
    }

    public int StatusCode { get; }
    public string? ErrorName { get; }
    public string? DebugId { get; }
    public IReadOnlyList<PayPalErrorDetail> Details { get; }

    public bool HasIssueContaining(string value)
    {
        return Details.Any(d =>
            (!string.IsNullOrEmpty(d.Issue) && d.Issue.Contains(value, StringComparison.OrdinalIgnoreCase)) ||
            (!string.IsNullOrEmpty(d.Description) && d.Description.Contains(value, StringComparison.OrdinalIgnoreCase)));
    }

    public string ToOperatorMessage()
    {
        var detailText = string.Join("; ", Details
            .Where(d => !string.IsNullOrWhiteSpace(d.Issue) || !string.IsNullOrWhiteSpace(d.Description))
            .Select(d => string.IsNullOrWhiteSpace(d.Description) ? d.Issue : $"{d.Issue}: {d.Description}"));
        var name = string.IsNullOrWhiteSpace(ErrorName) ? $"HTTP {StatusCode}" : ErrorName;
        var message = string.IsNullOrWhiteSpace(Message) ? "PayPal request failed" : Message;
        return string.IsNullOrWhiteSpace(detailText)
            ? $"{name}: {message} (debug_id: {DebugId})"
            : $"{name}: {message} ({detailText}; debug_id: {DebugId})";
    }
}
