using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Payments;

public class BillingAddressDto
{
    public string? AddressLine1 { get; set; }
    public string? AddressLine2 { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    public string CountryCode { get; set; } = "US";
}

public class CardPaymentRequest
{
    public string CardNumber { get; set; } = string.Empty;
    public string? Number { get; set; }
    public string Expiry { get; set; } = string.Empty;
    public string SecurityCode { get; set; } = string.Empty;
    public string? Cvv { get; set; }
    public string CardholderName { get; set; } = string.Empty;
    public string? Name { get; set; }
    public BillingAddressDto? BillingAddress { get; set; }
}

public class OrderItemRequest
{
    public int CatalogItemId { get; set; }
    public int Quantity { get; set; }
}

public class ShippingAddressDto
{
    public string? Street { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? Country { get; set; }
    public string? ZipCode { get; set; }
}

public class CreateOrderCommand
{
    public List<OrderItemRequest> Items { get; set; } = new();
    public ShippingAddressDto? ShippingAddress { get; set; }
}

public class PayOrderCommand
{
    public CardPaymentRequest? Card { get; set; }
    public int? PaymentMethodId { get; set; }
}

public class RefundCommand
{
    public string IdempotencyKey { get; set; } = string.Empty;
    public decimal? Amount { get; set; }
}

public class SaveCardCommand
{
    public CardPaymentRequest Card { get; set; } = new();
}

public class PayPalCardDetails
{
    public string CardholderName { get; init; } = string.Empty;
    public string CardNumber { get; init; } = string.Empty;
    public string Expiry { get; init; } = string.Empty;
    public string SecurityCode { get; init; } = string.Empty;
    public BillingAddressDto? BillingAddress { get; init; }
}

public class PayPalAuthorizationResult
{
    public string PayPalOrderId { get; init; } = string.Empty;
    public string AuthorizationId { get; init; } = string.Empty;
    public string? AuthorizationStatus { get; init; }
    public string? AuthorizationExpirationTime { get; init; }
    public string? OrderStatus { get; init; }
    public string? CardBrand { get; init; }
    public string? CardLast4 { get; init; }
    public bool RequiresPayerAction { get; init; }
    public string? PayerActionUrl { get; init; }
}

public class PayPalReauthorizeResult
{
    public string AuthorizationId { get; init; } = string.Empty;
    public string? Status { get; init; }
    public string? ExpirationTime { get; init; }
}

public class PayPalCaptureResult
{
    public string CaptureId { get; init; } = string.Empty;
    public string? Status { get; init; }
    public decimal CapturedAmount { get; init; }
    public decimal? PayPalFee { get; init; }
    public decimal? NetAmount { get; init; }
    public string Currency { get; init; } = string.Empty;
}

public class PayPalRefundResult
{
    public string RefundId { get; init; } = string.Empty;
    public string? Status { get; init; }
    public decimal Amount { get; init; }
    public string Currency { get; init; } = string.Empty;
}

public class PayPalVaultResult
{
    public string TokenId { get; init; } = string.Empty;
    public string? Brand { get; init; }
    public string? Last4 { get; init; }
    public string? Expiry { get; init; }
    public string? CardholderName { get; init; }
}

public class PayPalTransactionDto
{
    public string? TransactionId { get; init; }
    public string? ReferenceId { get; init; }
    public string? ReferenceIdType { get; init; }
    public string? EventCode { get; init; }
    public string? Status { get; init; }
    public decimal? Amount { get; init; }
    public string? Currency { get; init; }
    public decimal? FeeAmount { get; init; }
    public string? InvoiceId { get; init; }
    public string? CustomField { get; init; }
    public string? InitiationDate { get; init; }
}

public class PayPalReconciliationResult
{
    public List<PayPalTransactionDto> Transactions { get; init; } = new();
    public bool IsComplete { get; init; }
    public int PagesFetched { get; init; }
    public int? TotalPages { get; init; }
    public int? TotalItems { get; init; }
}

public class PayPalSearchResult
{
    public IReadOnlyList<PayPalTransactionDto> Transactions { get; init; } = Array.Empty<PayPalTransactionDto>();
    public bool IsComplete { get; init; }
    public int PagesFetched { get; init; }
    public int? TotalPages { get; init; }
    public int? TotalItems { get; init; }
}
