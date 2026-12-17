using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Models.Payments;

namespace Microsoft.eShopWeb.Infrastructure.Payments;

public record PayPalOrderResult(
    string? Id,
    string? Status,
    bool PayerActionRequired,
    string? AuthorizationId,
    string? AuthorizationStatus,
    string? AuthorizationExpiresAt,
    string? Currency,
    string? CaptureId = null,
    string? CaptureStatus = null,
    string? CaptureCurrency = null,
    string? CaptureAmount = null,
    string? CaptureFeeAmount = null,
    string? CaptureNetAmount = null);

public record PayPalAuthorizationResult(
    string? Id,
    string? Status,
    string? ExpirationTime,
    string? Currency,
    string? Amount);

public record PayPalCaptureResult(
    string? Id,
    string? Status,
    string? Currency,
    string? CapturedAmount,
    string? FeeAmount,
    string? NetAmount);

public record PayPalRefundResult(
    string? Id,
    string? Status,
    string? Currency,
    string? Amount);

public record PayPalPaymentTokenResult(
    string? Id,
    string? Brand,
    string? Last4,
    string? Expiry,
    string? CardholderName);

public record PayPalTransactionSearchItem(
    string? TransactionId,
    string? PayPalReferenceId,
    string? ReferenceIdType,
    string? EventCode,
    string? Status,
    string? InitiationDate,
    string? Amount,
    string? Currency,
    string? FeeAmount,
    string? InvoiceId,
    string? CustomField,
    string? InstrumentType,
    string? InstrumentSubType);

public record PayPalTransactionSearchPage(
    IReadOnlyList<PayPalTransactionSearchItem> Items,
    int Page,
    int? TotalItems,
    int? TotalPages);

public interface IPaymentGateway
{
    Task<PayPalOrderResult> CreateOrderAsync(
        int localOrderId,
        decimal amount,
        string currency,
        string? vaultId,
        CardDetailsInput? card,
        string requestId,
        CancellationToken cancellationToken);

    Task<PayPalOrderResult> AuthorizeOrderAsync(
        string payPalOrderId,
        string requestId,
        CancellationToken cancellationToken);

    Task<PayPalOrderResult> GetOrderAsync(string payPalOrderId, CancellationToken cancellationToken);

    Task<PayPalAuthorizationResult> GetAuthorizationAsync(string authorizationId, CancellationToken cancellationToken);

    Task<PayPalAuthorizationResult> ReauthorizeAsync(
        string authorizationId,
        decimal amount,
        string currency,
        string requestId,
        CancellationToken cancellationToken);

    Task<PayPalCaptureResult> CaptureAuthorizationAsync(
        string authorizationId,
        decimal amount,
        string currency,
        string requestId,
        CancellationToken cancellationToken);

    Task<PayPalCaptureResult> GetCaptureAsync(string captureId, CancellationToken cancellationToken);

    Task<PayPalAuthorizationResult> VoidAuthorizationAsync(
        string authorizationId,
        string requestId,
        CancellationToken cancellationToken);

    Task<PayPalRefundResult> RefundCaptureAsync(
        string captureId,
        decimal amount,
        string currency,
        string requestId,
        string customId,
        CancellationToken cancellationToken);

    Task<PayPalRefundResult> GetRefundAsync(string refundId, CancellationToken cancellationToken);

    Task<PayPalPaymentTokenResult> CreateCardTokenAsync(
        CardDetailsInput card,
        string merchantCustomerId,
        string requestId,
        CancellationToken cancellationToken);

    Task DeleteCardTokenAsync(string tokenId, CancellationToken cancellationToken);

    Task<PayPalTransactionSearchPage> SearchTransactionsAsync(
        string startDate,
        string endDate,
        int page,
        int pageSize,
        CancellationToken cancellationToken);
}
