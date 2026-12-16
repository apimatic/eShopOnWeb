using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.Infrastructure.Payments;

public class PayPalBillingAddress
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
    public string Name { get; set; } = string.Empty;
    public string Number { get; set; } = string.Empty;
    public string Expiry { get; set; } = string.Empty;
    public string SecurityCode { get; set; } = string.Empty;
    public PayPalBillingAddress BillingAddress { get; set; } = new();
}

public class PayPalCreateOrderResult
{
    public string Id { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public bool PayerActionRequired { get; set; }
}

public class PayPalAuthorizationResult
{
    public string OrderId { get; set; } = string.Empty;
    public string AuthorizationId { get; set; } = string.Empty;
    public string AuthorizationStatus { get; set; } = string.Empty;
    public string OrderStatus { get; set; } = string.Empty;
    public DateTimeOffset? ExpirationTime { get; set; }
    public decimal Amount { get; set; }
    public string Currency { get; set; } = string.Empty;
    public string? CardBrand { get; set; }
    public string? CardLast4 { get; set; }
    public bool PayerActionRequired { get; set; }
}

public class PayPalReauthorizeResult
{
    public string AuthorizationId { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public DateTimeOffset? ExpirationTime { get; set; }
    public decimal? Amount { get; set; }
    public string Currency { get; set; } = string.Empty;
}

public class PayPalCaptureResult
{
    public string Id { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public decimal Amount { get; set; }
    public string Currency { get; set; } = string.Empty;
    public decimal? Fee { get; set; }
    public decimal? Net { get; set; }
    public DateTimeOffset? CreateTime { get; set; }
}

public class PayPalRefundResult
{
    public string Id { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public decimal Amount { get; set; }
    public string Currency { get; set; } = string.Empty;
    public decimal? TotalRefunded { get; set; }
    public DateTimeOffset? CreateTime { get; set; }
}

public class PayPalVaultTokenResult
{
    public string Id { get; set; } = string.Empty;
    public string Brand { get; set; } = string.Empty;
    public string Last4 { get; set; } = string.Empty;
    public string Expiry { get; set; } = string.Empty;
    public string? CardholderName { get; set; }
}

public class PayPalVoidResult
{
    public string? AuthorizationId { get; set; }
    public string? Status { get; set; }
}

public class PayPalTransaction
{
    public string TransactionId { get; set; } = string.Empty;
    public string? ReferenceId { get; set; }
    public string? ReferenceIdType { get; set; }
    public string? EventCode { get; set; }
    public string? Status { get; set; }
    public decimal Amount { get; set; }
    public string Currency { get; set; } = string.Empty;
    public decimal? Fee { get; set; }
    public DateTimeOffset? InitiationDate { get; set; }
    public string? InvoiceId { get; set; }
    public string? CustomField { get; set; }
    public string? TransactionNote { get; set; }
    public string? InstrumentType { get; set; }
    public string? InstrumentSubType { get; set; }
}

public class PayPalTransactionSearchResult
{
    public List<PayPalTransaction> Transactions { get; set; } = new();
    public int? TotalItems { get; set; }
    public int? TotalPages { get; set; }
}
