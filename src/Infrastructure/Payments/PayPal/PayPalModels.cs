using System.Collections.Generic;

namespace Microsoft.eShopWeb.Infrastructure.Payments.PayPal;

public class PayPalTokenResponse
{
    public string AccessToken { get; set; } = string.Empty;
    public string TokenType { get; set; } = string.Empty;
    public int ExpiresIn { get; set; }
    public string AppId { get; set; } = string.Empty;
}

public class PayPalErrorResponse
{
    public string? Name { get; set; }
    public string? Message { get; set; }
    public string? DebugId { get; set; }
    public List<PayPalErrorDetail>? Details { get; set; }
    public List<PayPalLink>? Links { get; set; }
}

public class PayPalErrorDetail
{
    public string? Field { get; set; }
    public string? Value { get; set; }
    public string? Location { get; set; }
    public string? Issue { get; set; }
    public string? Description { get; set; }
}

public class PayPalLink
{
    public string? Href { get; set; }
    public string? Rel { get; set; }
    public string? Method { get; set; }
}

public class PayPalMoney
{
    public string CurrencyCode { get; set; } = string.Empty;
    public string Value { get; set; } = string.Empty;
}

public class PayPalCreateOrderRequest
{
    public string Intent { get; set; } = "AUTHORIZE";
    public List<PayPalPurchaseUnitRequest> PurchaseUnits { get; set; } = new();
    public PayPalPaymentSourceRequest? PaymentSource { get; set; }
}

public class PayPalPurchaseUnitRequest
{
    public string ReferenceId { get; set; } = string.Empty;
    public string InvoiceId { get; set; } = string.Empty;
    public string CustomId { get; set; } = string.Empty;
    public string? Description { get; set; }
    public PayPalMoney Amount { get; set; } = new();
}

public class PayPalPaymentSourceRequest
{
    public PayPalCardRequest? Card { get; set; }
}

public class PayPalCardRequest
{
    public string? Name { get; set; }
    public string? Number { get; set; }
    public string? Expiry { get; set; }
    public string? SecurityCode { get; set; }
    public string? VaultId { get; set; }
    public PayPalStoredCredential? StoredCredential { get; set; }
    public PayPalAddress? BillingAddress { get; set; }
}

public class PayPalStoredCredential
{
    public string PaymentInitiator { get; set; } = "CUSTOMER";
    public string PaymentType { get; set; } = "ONE_TIME";
    public string? Usage { get; set; }
}

public class PayPalAddress
{
    public string? AddressLine1 { get; set; }
    public string? AddressLine2 { get; set; }
    public string? AdminArea1 { get; set; }
    public string? AdminArea2 { get; set; }
    public string? PostalCode { get; set; }
    public string? CountryCode { get; set; }
}

public class PayPalOrderResponse
{
    public string Id { get; set; } = string.Empty;
    public string? Intent { get; set; }
    public string? Status { get; set; }
    public PayPalPaymentSourceResponse? PaymentSource { get; set; }
    public List<PayPalPurchaseUnit>? PurchaseUnits { get; set; }
    public string? CreateTime { get; set; }
    public string? UpdateTime { get; set; }
    public List<PayPalLink>? Links { get; set; }
}

public class PayPalPaymentSourceResponse
{
    public PayPalCardResponse? Card { get; set; }
}

public class PayPalCardResponse
{
    public string? Name { get; set; }
    public string? LastDigits { get; set; }
    public string? Brand { get; set; }
    public string? Expiry { get; set; }
    public string? Type { get; set; }
}

public class PayPalPurchaseUnit
{
    public string? ReferenceId { get; set; }
    public PayPalMoney? Amount { get; set; }
    public string? Description { get; set; }
    public string? CustomId { get; set; }
    public string? InvoiceId { get; set; }
    public PayPalPaymentCollection? Payments { get; set; }
}

public class PayPalPaymentCollection
{
    public List<PayPalAuthorization>? Authorizations { get; set; }
    public List<PayPalCapture>? Captures { get; set; }
    public List<PayPalRefundResponse>? Refunds { get; set; }
}

public class PayPalAuthorization
{
    public string Id { get; set; } = string.Empty;
    public string? Status { get; set; }
    public PayPalMoney? Amount { get; set; }
    public string? InvoiceId { get; set; }
    public string? CustomId { get; set; }
    public string? ExpirationTime { get; set; }
    public string? CreateTime { get; set; }
    public string? UpdateTime { get; set; }
    public List<PayPalLink>? Links { get; set; }
}

public class PayPalAuthorizeRequest
{
    public PayPalPaymentSourceRequest? PaymentSource { get; set; }
}

public class PayPalCaptureRequest
{
    public PayPalMoney? Amount { get; set; }
    public bool FinalCapture { get; set; } = true;
    public string? InvoiceId { get; set; }
    public string? CustomId { get; set; }
    public string? NoteToPayer { get; set; }
}

public class PayPalReauthorizeRequest
{
    public PayPalMoney? Amount { get; set; }
}

public class PayPalCapture
{
    public string Id { get; set; } = string.Empty;
    public string? Status { get; set; }
    public PayPalMoney? Amount { get; set; }
    public string? InvoiceId { get; set; }
    public string? CustomId { get; set; }
    public bool? FinalCapture { get; set; }
    public PayPalSellerReceivableBreakdown? SellerReceivableBreakdown { get; set; }
    public string? CreateTime { get; set; }
    public string? UpdateTime { get; set; }
    public List<PayPalLink>? Links { get; set; }
}

public class PayPalSellerReceivableBreakdown
{
    public PayPalMoney? GrossAmount { get; set; }
    public PayPalMoney? PaypalFee { get; set; }
    public PayPalMoney? NetAmount { get; set; }
}

public class PayPalRefundRequest
{
    public PayPalMoney? Amount { get; set; }
    public string? CustomId { get; set; }
    public string? InvoiceId { get; set; }
    public string? NoteToPayer { get; set; }
}

public class PayPalRefundResponse
{
    public string Id { get; set; } = string.Empty;
    public string? Status { get; set; }
    public PayPalMoney? Amount { get; set; }
    public string? InvoiceId { get; set; }
    public string? CustomId { get; set; }
    public string? NoteToPayer { get; set; }
    public PayPalSellerPayableBreakdown? SellerPayableBreakdown { get; set; }
    public string? CreateTime { get; set; }
    public string? UpdateTime { get; set; }
    public List<PayPalLink>? Links { get; set; }
}

public class PayPalSellerPayableBreakdown
{
    public PayPalMoney? GrossAmount { get; set; }
    public PayPalMoney? PaypalFee { get; set; }
    public PayPalMoney? NetAmount { get; set; }
    public PayPalMoney? TotalRefundedAmount { get; set; }
}

public class PayPalPaymentTokenRequest
{
    public PayPalCustomerRequest? Customer { get; set; }
    public PayPalVaultPaymentSource PaymentSource { get; set; } = new();
}

public class PayPalCustomerRequest
{
    public string? MerchantCustomerId { get; set; }
}

public class PayPalVaultPaymentSource
{
    public PayPalVaultCardRequest? Card { get; set; }
}

public class PayPalVaultCardRequest
{
    public string? Name { get; set; }
    public string? Number { get; set; }
    public string? Expiry { get; set; }
    public string? SecurityCode { get; set; }
    public PayPalAddress? BillingAddress { get; set; }
}

public class PayPalPaymentTokenResponse
{
    public string Id { get; set; } = string.Empty;
    public PayPalCustomerResponse? Customer { get; set; }
    public PayPalVaultPaymentSourceResponse? PaymentSource { get; set; }
    public List<PayPalLink>? Links { get; set; }
}

public class PayPalCustomerResponse
{
    public string? Id { get; set; }
    public string? MerchantCustomerId { get; set; }
}

public class PayPalVaultPaymentSourceResponse
{
    public PayPalVaultCardResponse? Card { get; set; }
}

public class PayPalVaultCardResponse
{
    public string? Name { get; set; }
    public string? LastDigits { get; set; }
    public string? Brand { get; set; }
    public string? Expiry { get; set; }
    public string? Type { get; set; }
    public PayPalAddress? BillingAddress { get; set; }
}

public class PayPalTransactionSearchResponse
{
    public List<PayPalTransactionDetail>? TransactionDetails { get; set; }
    public string? AccountNumber { get; set; }
    public string? StartDate { get; set; }
    public string? EndDate { get; set; }
    public string? LastRefreshedDatetime { get; set; }
    public int Page { get; set; }
    public int TotalItems { get; set; }
    public int TotalPages { get; set; }
    public List<PayPalLink>? Links { get; set; }
}

public class PayPalTransactionDetail
{
    public PayPalTransactionInfo? TransactionInfo { get; set; }
}

public class PayPalTransactionInfo
{
    public string? PaypalAccountId { get; set; }
    public string? TransactionId { get; set; }
    public string? PaypalReferenceId { get; set; }
    public string? PaypalReferenceIdType { get; set; }
    public string? TransactionEventCode { get; set; }
    public string? TransactionInitiationDate { get; set; }
    public string? TransactionUpdatedDate { get; set; }
    public PayPalMoney? TransactionAmount { get; set; }
    public PayPalMoney? FeeAmount { get; set; }
    public string? TransactionStatus { get; set; }
    public string? InvoiceId { get; set; }
    public string? CustomField { get; set; }
    public string? InstrumentType { get; set; }
    public string? InstrumentSubType { get; set; }
}
