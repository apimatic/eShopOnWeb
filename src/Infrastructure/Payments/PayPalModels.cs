using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.Infrastructure.Payments;

public sealed class PayPalTokenResponse
{
    public string AccessToken { get; set; } = string.Empty;
    public string TokenType { get; set; } = string.Empty;
    public int ExpiresIn { get; set; }
    public string? Scope { get; set; }
    public string? AppId { get; set; }
}

public sealed class PayPalOrderRequest
{
    public string Intent { get; set; } = "AUTHORIZE";
    public List<PayPalPurchaseUnitRequest> PurchaseUnits { get; set; } = new();
    public PayPalOrderPaymentSource? PaymentSource { get; set; }
}

public sealed class PayPalPurchaseUnitRequest
{
    public string? ReferenceId { get; set; }
    public PayPalMoney Amount { get; set; } = new();
    public string? Description { get; set; }
    public string? CustomId { get; set; }
    public string? InvoiceId { get; set; }
}

public sealed class PayPalMoney
{
    public string CurrencyCode { get; set; } = string.Empty;
    public string Value { get; set; } = string.Empty;
}

public sealed class PayPalOrderAuthorizeRequest
{
    public PayPalOrderPaymentSource? PaymentSource { get; set; }
}

public sealed class PayPalOrderPaymentSource
{
    public PayPalCardRequest? Card { get; set; }
}

public sealed class PayPalCardRequest
{
    public string? Name { get; set; }
    public string? Number { get; set; }
    public string? Expiry { get; set; }
    public string? SecurityCode { get; set; }
    public PayPalBillingAddress? BillingAddress { get; set; }
    public string? VaultId { get; set; }
    public PayPalStoredCredential? StoredCredential { get; set; }
}

public sealed class PayPalBillingAddress
{
    public string? AddressLine1 { get; set; }
    public string? AddressLine2 { get; set; }
    public string? AdminArea1 { get; set; }
    public string? AdminArea2 { get; set; }
    public string? PostalCode { get; set; }
    public string? CountryCode { get; set; }
}

public sealed class PayPalStoredCredential
{
    public string PaymentInitiator { get; set; } = "CUSTOMER";
    public string PaymentType { get; set; } = "ONE_TIME";
    public string? Usage { get; set; }
}

public sealed class PayPalCaptureRequest
{
    public PayPalMoney? Amount { get; set; }
    public bool FinalCapture { get; set; } = true;
    public string? InvoiceId { get; set; }
}

public sealed class PayPalReauthorizeRequest
{
    public PayPalMoney Amount { get; set; } = new();
}

public sealed class PayPalRefundRequest
{
    public PayPalMoney? Amount { get; set; }
    public string? CustomId { get; set; }
    public string? InvoiceId { get; set; }
    public string? NoteToPayer { get; set; }
}

public sealed class PayPalVaultPaymentTokenRequest
{
    public PayPalCustomerRequest? Customer { get; set; }
    public PayPalVaultPaymentSource PaymentSource { get; set; } = new();
}

public sealed class PayPalCustomerRequest
{
    public string? Id { get; set; }
    public string? MerchantCustomerId { get; set; }
}

public sealed class PayPalVaultPaymentSource
{
    public PayPalVaultCardRequest? Card { get; set; }
}

public sealed class PayPalVaultCardRequest
{
    public string Name { get; set; } = string.Empty;
    public string Number { get; set; } = string.Empty;
    public string Expiry { get; set; } = string.Empty;
    public string SecurityCode { get; set; } = string.Empty;
    public PayPalBillingAddress? BillingAddress { get; set; }
}

public sealed class PayPalOrderResponse
{
    public string Id { get; set; } = string.Empty;
    public string? Status { get; set; }
    public string? Intent { get; set; }
    public PayPalPaymentSourceResponse? PaymentSource { get; set; }
    public List<PayPalPurchaseUnitResponse>? PurchaseUnits { get; set; }
    public List<PayPalLink>? Links { get; set; }
    public DateTimeOffset? CreateTime { get; set; }
    public DateTimeOffset? UpdateTime { get; set; }
}

public sealed class PayPalPaymentSourceResponse
{
    public PayPalCardResponse? Card { get; set; }
}

public sealed class PayPalPurchaseUnitResponse
{
    public string? ReferenceId { get; set; }
    public PayPalMoney? Amount { get; set; }
    public PayPalPaymentCollection? Payments { get; set; }
}

public sealed class PayPalPaymentCollection
{
    public List<PayPalAuthorizationResponse>? Authorizations { get; set; }
    public List<PayPalCaptureResponse>? Captures { get; set; }
    public List<PayPalRefundResponse>? Refunds { get; set; }
}

public sealed class PayPalAuthorizationResponse
{
    public string Id { get; set; } = string.Empty;
    public string? Status { get; set; }
    public PayPalMoney? Amount { get; set; }
    public string? InvoiceId { get; set; }
    public string? CustomId { get; set; }
    public DateTimeOffset? ExpirationTime { get; set; }
    public DateTimeOffset? CreateTime { get; set; }
    public DateTimeOffset? UpdateTime { get; set; }
}

public sealed class PayPalCaptureResponse
{
    public string Id { get; set; } = string.Empty;
    public string? Status { get; set; }
    public PayPalMoney? Amount { get; set; }
    public string? InvoiceId { get; set; }
    public string? CustomId { get; set; }
    public bool? FinalCapture { get; set; }
    public PayPalSellerReceivableBreakdown? SellerReceivableBreakdown { get; set; }
    public DateTimeOffset? CreateTime { get; set; }
    public DateTimeOffset? UpdateTime { get; set; }
}

public sealed class PayPalSellerReceivableBreakdown
{
    public PayPalMoney? GrossAmount { get; set; }
    public PayPalMoney? PaypalFee { get; set; }
    public PayPalMoney? NetAmount { get; set; }
}

public sealed class PayPalRefundResponse
{
    public string Id { get; set; } = string.Empty;
    public string? Status { get; set; }
    public PayPalMoney? Amount { get; set; }
    public string? InvoiceId { get; set; }
    public string? CustomId { get; set; }
    public PayPalSellerPayableBreakdown? SellerPayableBreakdown { get; set; }
    public DateTimeOffset? CreateTime { get; set; }
    public DateTimeOffset? UpdateTime { get; set; }
}

public sealed class PayPalSellerPayableBreakdown
{
    public PayPalMoney? GrossAmount { get; set; }
    public PayPalMoney? PaypalFee { get; set; }
    public PayPalMoney? NetAmount { get; set; }
    public PayPalMoney? TotalRefundedAmount { get; set; }
}

public sealed class PayPalPaymentTokenResponse
{
    public string Id { get; set; } = string.Empty;
    public PayPalCustomerResponse? Customer { get; set; }
    public PayPalPaymentSourceResponse? PaymentSource { get; set; }
    public DateTimeOffset? CreateTime { get; set; }
    public DateTimeOffset? UpdateTime { get; set; }
}

public sealed class PayPalCustomerResponse
{
    public string? Id { get; set; }
    public string? MerchantCustomerId { get; set; }
}

public sealed class PayPalCardResponse
{
    public string? Name { get; set; }
    public string? LastDigits { get; set; }
    public string? Brand { get; set; }
    public string? Expiry { get; set; }
    public PayPalBillingAddress? BillingAddress { get; set; }
}

public sealed class PayPalErrorResponse
{
    public string? Name { get; set; }
    public string? Message { get; set; }
    public string? DebugId { get; set; }
    public List<PayPalErrorDetail>? Details { get; set; }
}

public sealed class PayPalErrorDetail
{
    public string? Field { get; set; }
    public string? Value { get; set; }
    public string? Location { get; set; }
    public string? Issue { get; set; }
    public string? Description { get; set; }
}

public sealed class PayPalTransactionSearchResponse
{
    public List<PayPalTransactionDetail>? TransactionDetails { get; set; }
    public string? AccountNumber { get; set; }
    public string? StartDate { get; set; }
    public string? EndDate { get; set; }
    public string? LastRefreshedDatetime { get; set; }
    public int? Page { get; set; }
    public int? TotalItems { get; set; }
    public int? TotalPages { get; set; }
}

public sealed class PayPalTransactionDetail
{
    public PayPalTransactionInfo? TransactionInfo { get; set; }
}

public sealed class PayPalTransactionInfo
{
    public string? PaypalAccountId { get; set; }
    public string? TransactionId { get; set; }
    public string? PaypalReferenceId { get; set; }
    public string? PaypalReferenceIdType { get; set; }
    public string? TransactionEventCode { get; set; }
    public DateTimeOffset? TransactionInitiationDate { get; set; }
    public DateTimeOffset? TransactionUpdatedDate { get; set; }
    public PayPalMoney? TransactionAmount { get; set; }
    public PayPalMoney? FeeAmount { get; set; }
    public string? TransactionStatus { get; set; }
    public string? InvoiceId { get; set; }
    public string? CustomField { get; set; }
    public string? InstrumentType { get; set; }
    public string? InstrumentSubType { get; set; }
}

public sealed class PayPalLink
{
    public string Href { get; set; } = string.Empty;
    public string Rel { get; set; } = string.Empty;
    public string? Method { get; set; }
}
