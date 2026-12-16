using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

public class PayPalAddress
{
    public string? AddressLine1 { get; set; }
    public string? AddressLine2 { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    public string CountryCode { get; set; } = string.Empty;
}

public class PayPalCardSource
{
    public string? Name { get; set; }
    public string? Number { get; set; }
    public string? Expiry { get; set; }
    public string? SecurityCode { get; set; }
    public PayPalAddress? BillingAddress { get; set; }
    public string? VaultId { get; set; }
    public string? StoredCredentialUsage { get; set; }
}

public class PayPalCreateOrderRequest
{
    public decimal Amount { get; set; }
    public string Currency { get; set; } = string.Empty;
    public string CustomId { get; set; } = string.Empty;
    public string InvoiceId { get; set; } = string.Empty;
    public string? Description { get; set; }
}

public class PayPalAuthorizationResult
{
    public string PayPalOrderId { get; set; } = string.Empty;
    public string AuthorizationId { get; set; } = string.Empty;
    public string AuthorizationStatus { get; set; } = string.Empty;
    public string OrderStatus { get; set; } = string.Empty;
    public decimal Amount { get; set; }
    public string Currency { get; set; } = string.Empty;
    public DateTimeOffset? AuthorizationCreatedAt { get; set; }
    public DateTimeOffset? AuthorizationExpiresAt { get; set; }
    public string? CardLast4 { get; set; }
    public string? CardBrand { get; set; }
    public bool RequiresPayerAction { get; set; }
}

public class PayPalCaptureResult
{
    public string CaptureId { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public decimal Amount { get; set; }
    public string Currency { get; set; } = string.Empty;
    public decimal? GrossAmount { get; set; }
    public decimal? PayPalFee { get; set; }
    public decimal? NetAmount { get; set; }
    public DateTimeOffset? CreatedAt { get; set; }
    public DateTimeOffset? UpdatedAt { get; set; }
}

public class PayPalRefundResult
{
    public string RefundId { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public decimal Amount { get; set; }
    public string Currency { get; set; } = string.Empty;
    public decimal? TotalRefundedAmount { get; set; }
    public decimal? PayPalFee { get; set; }
    public decimal? NetAmount { get; set; }
    public DateTimeOffset? CreatedAt { get; set; }
}

public class PayPalVaultCardRequest
{
    public string Name { get; set; } = string.Empty;
    public string Number { get; set; } = string.Empty;
    public string Expiry { get; set; } = string.Empty;
    public string SecurityCode { get; set; } = string.Empty;
    public PayPalAddress? BillingAddress { get; set; }
}

public class PayPalVaultResult
{
    public string TokenId { get; set; } = string.Empty;
    public string? Status { get; set; }
    public string? Last4 { get; set; }
    public string? Brand { get; set; }
    public string? Expiry { get; set; }
    public string? CardholderName { get; set; }
    public string? CustomerId { get; set; }
    public bool RequiresPayerAction { get; set; }
}

public class PayPalTransaction
{
    public string? TransactionId { get; set; }
    public string? PayPalReferenceId { get; set; }
    public string? ReferenceIdType { get; set; }
    public string? EventCode { get; set; }
    public string? Status { get; set; }
    public decimal? Amount { get; set; }
    public string? Currency { get; set; }
    public decimal? FeeAmount { get; set; }
    public string? FeeCurrency { get; set; }
    public DateTimeOffset? InitiationDate { get; set; }
    public DateTimeOffset? UpdatedDate { get; set; }
    public string? InvoiceId { get; set; }
    public string? CustomId { get; set; }
    public string? InstrumentType { get; set; }
    public string? InstrumentSubType { get; set; }
}

public class PayPalTransactionSearchPage
{
    public IReadOnlyList<PayPalTransaction> Transactions { get; set; } = Array.Empty<PayPalTransaction>();
    public int TotalItems { get; set; }
    public int TotalPages { get; set; }
    public int Page { get; set; }
}

public class PayPalOrderCreationResult
{
    public string PayPalOrderId { get; set; } = string.Empty;
    public string OrderStatus { get; set; } = string.Empty;
    public bool RequiresPayerAction { get; set; }
}

public interface IPayPalClient
{
    Task<PayPalOrderCreationResult> CreateOrderAsync(
        PayPalCreateOrderRequest request,
        string createRequestId,
        CancellationToken cancellationToken = default);

    Task<PayPalAuthorizationResult> AuthorizeOrderAsync(
        string payPalOrderId,
        PayPalCardSource cardSource,
        decimal amount,
        string currency,
        string authorizeRequestId,
        CancellationToken cancellationToken = default);

    Task<PayPalCaptureResult> CaptureAuthorizationAsync(
        string authorizationId,
        decimal amount,
        string currency,
        string invoiceId,
        string requestId,
        CancellationToken cancellationToken = default);

    Task<PayPalAuthorizationResult> ReauthorizeAuthorizationAsync(
        string authorizationId,
        decimal amount,
        string currency,
        string requestId,
        CancellationToken cancellationToken = default);

    Task<PayPalAuthorizationResult> VoidAuthorizationAsync(
        string authorizationId,
        string requestId,
        CancellationToken cancellationToken = default);

    Task<PayPalRefundResult> RefundCaptureAsync(
        string captureId,
        decimal? amount,
        string currency,
        string? invoiceId,
        string? customId,
        string? noteToPayer,
        string requestId,
        CancellationToken cancellationToken = default);

    Task<PayPalVaultResult> CreatePaymentTokenAsync(
        PayPalVaultCardRequest card,
        string merchantCustomerId,
        string requestId,
        CancellationToken cancellationToken = default);

    Task DeletePaymentTokenAsync(string tokenId, CancellationToken cancellationToken = default);

    Task<PayPalTransactionSearchPage> SearchTransactionsAsync(
        DateTimeOffset startDate,
        DateTimeOffset endDate,
        int page,
        int pageSize,
        CancellationToken cancellationToken = default);
}
