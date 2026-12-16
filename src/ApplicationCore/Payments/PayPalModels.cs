using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Payments;

public class PaymentAddress
{
    public string? Street { get; set; }
    public string? AddressLine1 { get; set; }
    public string? AddressLine2 { get; set; }
    public string? City { get; set; }
    public string? AdminArea2 { get; set; }
    public string? State { get; set; }
    public string? AdminArea1 { get; set; }
    public string? Country { get; set; }
    public string? CountryCode { get; set; }
    public string? ZipCode { get; set; }
    public string? PostalCode { get; set; }

    public string? address_line_1 { get => AddressLine1; set => AddressLine1 = value; }
    public string? address_line_2 { get => AddressLine2; set => AddressLine2 = value; }
    public string? admin_area_1 { get => AdminArea1; set => AdminArea1 = value; }
    public string? admin_area_2 { get => AdminArea2; set => AdminArea2 = value; }
    public string? postal_code { get => PostalCode; set => PostalCode = value; }
    public string? country_code { get => CountryCode; set => CountryCode = value; }
}

public class PaymentCardDetails
{
    public string? Number { get; set; }
    public string? CardNumber { get; set; }
    public string? Expiry { get; set; }
    public string? Expiration { get; set; }
    public string? SecurityCode { get; set; }
    public string? Cvv { get; set; }
    public string? Cvc { get; set; }
    public string? Name { get; set; }
    public string? CardholderName { get; set; }
    public PaymentAddress? BillingAddress { get; set; }

    public string? card_number { get => CardNumber; set => CardNumber = value; }
    public string? security_code { get => SecurityCode; set => SecurityCode = value; }
    public string? cardholder_name { get => CardholderName; set => CardholderName = value; }
    public PaymentAddress? billing_address { get => BillingAddress; set => BillingAddress = value; }
}

public class CreateOrderLine
{
    public int CatalogItemId { get; set; }
    public int Quantity { get; set; }
}

public class PayPalCreateOrderRequest
{
    public decimal Amount { get; set; }
    public string Currency { get; set; } = string.Empty;
    public string CustomId { get; set; } = string.Empty;
    public string? InvoiceId { get; set; }
    public string? Description { get; set; }
    public string? VaultId { get; set; }
    public string? CardNumber { get; set; }
    public string? CardExpiry { get; set; }
    public string? CardSecurityCode { get; set; }
    public string? CardholderName { get; set; }
    public PayPalBillingAddress? BillingAddress { get; set; }
}

public class PayPalBillingAddress
{
    public string? AddressLine1 { get; set; }
    public string? AddressLine2 { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? ZipCode { get; set; }
    public string? CountryCode { get; set; }
}

public class PayPalOrderResult
{
    public string OrderId { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public bool PayerActionRequired { get; set; }
    public string? CardLast4 { get; set; }
    public string? CardBrand { get; set; }
    public List<PayPalAuthorizationResult> Authorizations { get; set; } = new();
    public List<PayPalCaptureResult> Captures { get; set; } = new();
}

public class PayPalAuthorizationResult
{
    public string Id { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public decimal? Amount { get; set; }
    public string? Currency { get; set; }
    public DateTimeOffset? ExpiresAt { get; set; }
}

public class PayPalCaptureResult
{
    public string Id { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public decimal? Amount { get; set; }
    public string? Currency { get; set; }
    public decimal? GrossAmount { get; set; }
    public decimal? PayPalFee { get; set; }
    public decimal? NetAmount { get; set; }
}

public class PayPalRefundResult
{
    public string Id { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public decimal? Amount { get; set; }
    public string? Currency { get; set; }
    public decimal? PayPalFee { get; set; }
    public decimal? NetAmount { get; set; }
    public decimal? TotalRefundedAmount { get; set; }
}

public class PayPalCreatePaymentTokenRequest
{
    public string? MerchantCustomerId { get; set; }
    public string CardNumber { get; set; } = string.Empty;
    public string CardExpiry { get; set; } = string.Empty;
    public string CardSecurityCode { get; set; } = string.Empty;
    public string CardholderName { get; set; } = string.Empty;
    public PayPalBillingAddress? BillingAddress { get; set; }
}

public class PayPalPaymentTokenResult
{
    public string Id { get; set; } = string.Empty;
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
    public string Currency { get; set; } = string.Empty;
    public decimal? FeeAmount { get; set; }
    public string? FeeCurrency { get; set; }
    public string? CustomId { get; set; }
    public string? InvoiceId { get; set; }
    public DateTimeOffset? InitiationDate { get; set; }
}
