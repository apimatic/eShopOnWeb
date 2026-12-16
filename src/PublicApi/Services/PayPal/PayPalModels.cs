using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Services.PayPal;

public class PayPalBillingAddress
{
    public string AddressLine1 { get; init; } = string.Empty;
    public string? AddressLine2 { get; init; }
    public string City { get; init; } = string.Empty;
    public string State { get; init; } = string.Empty;
    public string PostalCode { get; init; } = string.Empty;
    public string CountryCode { get; init; } = "US";
}

public class PayPalCardPayment
{
    public string? VaultId { get; init; }
    public string? Name { get; init; }
    public string? Number { get; init; }
    public string? Expiry { get; init; }
    public string? SecurityCode { get; init; }
    public PayPalBillingAddress? BillingAddress { get; init; }
}

public class PayPalCardToVault
{
    public string Name { get; init; } = string.Empty;
    public string Number { get; init; } = string.Empty;
    public string Expiry { get; init; } = string.Empty;
    public string SecurityCode { get; init; } = string.Empty;
    public PayPalBillingAddress BillingAddress { get; init; } = new();
}

public record PayPalOrderResult(string Id, string Status);

public class PayPalAuthorizationResult
{
    public string Id { get; init; } = string.Empty;
    public string Status { get; init; } = string.Empty;
    public decimal Amount { get; init; }
    public string Currency { get; init; } = string.Empty;
    public DateTimeOffset? ExpirationTime { get; init; }
}

public class PayPalCaptureResult
{
    public string Id { get; init; } = string.Empty;
    public string Status { get; init; } = string.Empty;
    public decimal CapturedAmount { get; init; }
    public decimal Fee { get; init; }
    public decimal NetAmount { get; init; }
    public string Currency { get; init; } = string.Empty;
}

public class PayPalRefundResult
{
    public string Id { get; init; } = string.Empty;
    public string Status { get; init; } = string.Empty;
    public decimal Amount { get; init; }
    public string Currency { get; init; } = string.Empty;
}

public class PayPalVaultCardResult
{
    public string TokenId { get; init; } = string.Empty;
    public string? CustomerId { get; init; }
    public string? Brand { get; init; }
    public string? Last4 { get; init; }
    public string? Expiry { get; init; }
    public string? Name { get; init; }
}

public class PayPalTransaction
{
    public string TransactionId { get; init; } = string.Empty;
    public string? PayPalReferenceId { get; init; }
    public string? ReferenceIdType { get; init; }
    public string? EventCode { get; init; }
    public string? Status { get; init; }
    public decimal Amount { get; init; }
    public decimal? Fee { get; init; }
    public string Currency { get; init; } = string.Empty;
    public DateTimeOffset? InitiationDate { get; init; }
    public string? InvoiceId { get; init; }
    public string? CustomField { get; init; }
    public string? Subject { get; init; }
    public string? Note { get; init; }
}

public interface IPayPalClient
{
    Task<PayPalOrderResult> CreateOrderAsync(long eshopOrderId, string invoiceId, decimal amount, string currency, string requestId, CancellationToken cancellationToken);

    Task<PayPalAuthorizationResult> AuthorizeOrderAsync(string payPalOrderId, PayPalCardPayment card, string requestId, CancellationToken cancellationToken);

    Task<PayPalAuthorizationResult> GetAuthorizationAsync(string authorizationId, CancellationToken cancellationToken);

    Task<PayPalAuthorizationResult> ReauthorizeAsync(string authorizationId, decimal amount, string currency, string requestId, CancellationToken cancellationToken);

    Task<PayPalCaptureResult> CaptureAuthorizationAsync(
        string authorizationId,
        decimal amount,
        string currency,
        string invoiceId,
        string customId,
        string requestId,
        CancellationToken cancellationToken);

    Task<PayPalAuthorizationResult> VoidAuthorizationAsync(string authorizationId, string requestId, CancellationToken cancellationToken);

    Task<PayPalRefundResult> RefundCaptureAsync(
        string captureId,
        decimal amount,
        string currency,
        string invoiceId,
        string customId,
        string? noteToPayer,
        string requestId,
        CancellationToken cancellationToken);

    Task<PayPalVaultCardResult> VaultCardAsync(string customerKey, PayPalCardToVault card, string requestId, CancellationToken cancellationToken);

    Task DeletePaymentTokenAsync(string tokenId, CancellationToken cancellationToken);

    Task<IReadOnlyList<PayPalTransaction>> SearchTransactionsAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken);
}
