using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.ApplicationCore.Payments;

public record PayPalBillingAddress(
    string AddressLine1,
    string? AddressLine2,
    string? City,
    string? State,
    string PostalCode,
    string CountryCode);

public record PayPalCardDetails(
    string Name,
    string Number,
    string Expiry,
    string SecurityCode,
    PayPalBillingAddress BillingAddress);

public class PayPalOrderRequest
{
    public decimal Amount { get; init; }
    public string Currency { get; init; } = string.Empty;
    public string CustomId { get; init; } = string.Empty;
    public string InvoiceId { get; init; } = string.Empty;
    public string? Description { get; init; }
    public PayPalCardDetails? Card { get; init; }
    public string? VaultId { get; init; }
}

public record PayPalAuthorizationResult(
    string PayPalOrderId,
    string? OrderStatus,
    string AuthorizationId,
    string AuthorizationStatus,
    decimal Amount,
    string Currency,
    DateTimeOffset? CreateTime,
    DateTimeOffset? ExpirationTime,
    string? CardLast4,
    string? CardBrand);

public record PayPalCaptureResult(
    string CaptureId,
    string Status,
    decimal Amount,
    string Currency,
    decimal? GrossAmount,
    decimal? PayPalFee,
    decimal? NetAmount,
    DateTimeOffset? CreateTime,
    string? CustomId);

public record PayPalReauthorizeResult(
    string AuthorizationId,
    string Status,
    decimal? Amount,
    string? Currency,
    DateTimeOffset? CreateTime,
    DateTimeOffset? ExpirationTime);

public record PayPalVoidResult(string AuthorizationId, string Status);

public record PayPalRefundResult(
    string RefundId,
    string Status,
    decimal Amount,
    string Currency,
    decimal? GrossAmount,
    decimal? PayPalFee,
    decimal? NetAmount,
    decimal? TotalRefundedAmount,
    DateTimeOffset? CreateTime);

public record PayPalPaymentTokenResult(
    string TokenId,
    string? CustomerId,
    string? Last4,
    string? Brand,
    string? Expiry,
    string? CardholderName,
    string? CardType);

public record PayPalTransactionInfo(
    string TransactionId,
    string? ReferenceId,
    string? ReferenceIdType,
    string? EventCode,
    string? Status,
    decimal? Amount,
    string? Currency,
    decimal? FeeAmount,
    DateTimeOffset? InitiationDate,
    string? InvoiceId,
    string? CustomField,
    string? Subject,
    string? InstrumentType);

public record PayPalTransactionSearchPage(
    IReadOnlyList<PayPalTransactionInfo> Transactions,
    int TotalItems,
    int TotalPages,
    int Page);

public interface IPayPalClient
{
    Task<PayPalAuthorizationResult> CreateOrderAndAuthorizeAsync(
        PayPalOrderRequest request,
        string requestId,
        CancellationToken cancellationToken = default);

    Task<PayPalCaptureResult> CaptureAuthorizationAsync(
        string authorizationId,
        decimal amount,
        string currency,
        string invoiceId,
        string requestId,
        CancellationToken cancellationToken = default);

    Task<PayPalReauthorizeResult> ReauthorizeAsync(
        string authorizationId,
        decimal amount,
        string currency,
        string requestId,
        CancellationToken cancellationToken = default);

    Task<PayPalVoidResult> VoidAuthorizationAsync(
        string authorizationId,
        string requestId,
        CancellationToken cancellationToken = default);

    Task<PayPalRefundResult> RefundCaptureAsync(
        string captureId,
        decimal amount,
        string currency,
        string customId,
        string? noteToPayer,
        string requestId,
        CancellationToken cancellationToken = default);

    Task<PayPalPaymentTokenResult> CreatePaymentTokenAsync(
        PayPalCardDetails card,
        string requestId,
        CancellationToken cancellationToken = default);

    Task DeletePaymentTokenAsync(
        string tokenId,
        CancellationToken cancellationToken = default);

    Task<PayPalTransactionSearchPage> SearchTransactionsAsync(
        DateTimeOffset startDate,
        DateTimeOffset endDate,
        int page,
        int pageSize,
        CancellationToken cancellationToken = default);
}
