using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Payments;

public class PayPalAddress
{
    public string? AddressLine1 { get; set; }
    public string? AddressLine2 { get; set; }
    public string? AdminArea1 { get; set; }
    public string? AdminArea2 { get; set; }
    public string? PostalCode { get; set; }
    public string CountryCode { get; set; } = "US";
}

public class PayPalCardDetails
{
    public string Number { get; set; } = string.Empty;
    public string Expiry { get; set; } = string.Empty;
    public string? SecurityCode { get; set; }
    public string Name { get; set; } = string.Empty;
    public PayPalAddress? BillingAddress { get; set; }
}

public class PayPalPaymentSource
{
    public string? VaultId { get; set; }
    public PayPalCardDetails? Card { get; set; }

    public bool IsVault => !string.IsNullOrWhiteSpace(VaultId);
}

public class PayPalOrderCreated
{
    public string OrderId { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
}

public class PayPalAuthorization
{
    public string Id { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public decimal Amount { get; set; }
    public string Currency { get; set; } = string.Empty;
    public DateTimeOffset? ExpirationTime { get; set; }
    public string? OrderId { get; set; }
    public string? CardBrand { get; set; }
    public string? CardLast4 { get; set; }
    public bool PayerActionRequired { get; set; }
    public string? PayerActionUrl { get; set; }
}

public class PayPalCapture
{
    public string Id { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public decimal Amount { get; set; }
    public string Currency { get; set; } = string.Empty;
    public decimal PayPalFee { get; set; }
    public decimal NetAmount { get; set; }
}

public class PayPalRefund
{
    public string Id { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public decimal Amount { get; set; }
    public string Currency { get; set; } = string.Empty;
    public decimal TotalRefundedAmount { get; set; }
}

public class PayPalPaymentToken
{
    public string VaultId { get; set; } = string.Empty;
    public string Brand { get; set; } = string.Empty;
    public string Last4 { get; set; } = string.Empty;
    public string Expiry { get; set; } = string.Empty;
    public string CardholderName { get; set; } = string.Empty;
}

public class PayPalTransaction
{
    public string TransactionId { get; set; } = string.Empty;
    public string? PayPalReferenceId { get; set; }
    public string? ReferenceIdType { get; set; }
    public string? EventCode { get; set; }
    public DateTimeOffset? InitiationDate { get; set; }
    public DateTimeOffset? UpdatedDate { get; set; }
    public string? Status { get; set; }
    public decimal? Amount { get; set; }
    public string? Currency { get; set; }
    public decimal? FeeAmount { get; set; }
    public string? FeeCurrency { get; set; }
    public string? InvoiceId { get; set; }
    public string? CustomField { get; set; }
    public string? InstrumentType { get; set; }
    public string? InstrumentSubType { get; set; }
    public string? Subject { get; set; }
    public string? Note { get; set; }
}
