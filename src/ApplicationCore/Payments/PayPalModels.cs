using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.ApplicationCore.Payments;

public class PayPalCardDetails
{
    public string Name { get; set; } = string.Empty;
    public string Number { get; set; } = string.Empty;
    public string Expiry { get; set; } = string.Empty;
    public string SecurityCode { get; set; } = string.Empty;
    public string? AddressLine1 { get; set; }
    public string? AddressLine2 { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    public string? CountryCode { get; set; }
}

public class PayPalAuthorizationResult
{
    public string PayPalOrderId { get; set; } = string.Empty;
    public string AuthorizationId { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public DateTimeOffset? ExpirationTime { get; set; }
    public DateTimeOffset? CreateTime { get; set; }
    public decimal Amount { get; set; }
    public string Currency { get; set; } = string.Empty;
    public string? CardLast4 { get; set; }
    public string? CardBrand { get; set; }
    public bool PayerActionRequired { get; set; }
}

public class PayPalCaptureResult
{
    public string CaptureId { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public decimal CapturedAmount { get; set; }
    public decimal PayPalFee { get; set; }
    public decimal NetAmount { get; set; }
    public string Currency { get; set; } = string.Empty;
}

public class PayPalRefundResult
{
    public string RefundId { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public decimal Amount { get; set; }
    public string Currency { get; set; } = string.Empty;
    public decimal? TotalRefundedAmount { get; set; }
}

public class PayPalSetupTokenResult
{
    public string SetupTokenId { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public string? PayPalCustomerId { get; set; }
    public string? Last4 { get; set; }
    public string? Brand { get; set; }
    public string? Expiry { get; set; }
    public string? CardholderName { get; set; }
    public bool PayerActionRequired { get; set; }
}

public class PayPalPaymentTokenResult
{
    public string TokenId { get; set; } = string.Empty;
    public string? PayPalCustomerId { get; set; }
    public string? Last4 { get; set; }
    public string? Brand { get; set; }
    public string? Expiry { get; set; }
    public string? CardholderName { get; set; }
}

public class PayPalTransaction
{
    public string TransactionId { get; set; } = string.Empty;
    public string? PayPalReferenceId { get; set; }
    public string? ReferenceIdType { get; set; }
    public string? EventCode { get; set; }
    public string? Status { get; set; }
    public decimal Amount { get; set; }
    public decimal? FeeAmount { get; set; }
    public string Currency { get; set; } = string.Empty;
    public DateTimeOffset? InitiationDate { get; set; }
    public string? InvoiceId { get; set; }
    public string? CustomField { get; set; }
    public string? Subject { get; set; }
    public string? InstrumentType { get; set; }
}

public class PayPalTransactionPage
{
    public List<PayPalTransaction> Transactions { get; set; } = new();
    public int? TotalPages { get; set; }
    public int? TotalItems { get; set; }
}

public interface IPayPalClient
{
    Task<PayPalAuthorizationResult> AuthorizeWithCardAsync(
        PayPalCardDetails card,
        decimal amount,
        string currency,
        string customId,
        string invoiceId,
        string requestId,
        CancellationToken cancellationToken);

    Task<PayPalAuthorizationResult> AuthorizeWithVaultAsync(
        string vaultId,
        decimal amount,
        string currency,
        string customId,
        string invoiceId,
        string requestId,
        CancellationToken cancellationToken);

    Task<PayPalCaptureResult> CaptureAuthorizationAsync(
        string authorizationId,
        decimal amount,
        string currency,
        string? invoiceId,
        string requestId,
        CancellationToken cancellationToken);

    Task<PayPalAuthorizationResult> ReauthorizeAsync(
        string authorizationId,
        decimal amount,
        string currency,
        string requestId,
        CancellationToken cancellationToken);

    Task VoidAuthorizationAsync(
        string authorizationId,
        string requestId,
        CancellationToken cancellationToken);

    Task<PayPalRefundResult> RefundCaptureAsync(
        string captureId,
        decimal? amount,
        string currency,
        string? invoiceId,
        string? customId,
        string? note,
        string requestId,
        CancellationToken cancellationToken);

    Task<PayPalSetupTokenResult> CreateSetupTokenAsync(
        PayPalCardDetails card,
        string customerId,
        string requestId,
        CancellationToken cancellationToken);

    Task<PayPalPaymentTokenResult> CreatePaymentTokenAsync(
        string setupTokenId,
        string customerId,
        string requestId,
        CancellationToken cancellationToken);

    Task DeletePaymentTokenAsync(string tokenId, CancellationToken cancellationToken);

    Task<PayPalTransactionPage> SearchTransactionsAsync(
        DateTimeOffset from,
        DateTimeOffset to,
        int page,
        int pageSize,
        CancellationToken cancellationToken);
}
