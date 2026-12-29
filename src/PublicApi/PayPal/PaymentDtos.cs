using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.PayPal;

public class RefundDto
{
    public string RefundId { get; set; } = "";
    public string Status { get; set; } = "";
    public decimal Amount { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

public class PaymentDto
{
    public int OrderId { get; set; }
    public string OrderStatus { get; set; } = "";
    public string Currency { get; set; } = "";
    public decimal Amount { get; set; }
    public string? AuthorizationId { get; set; }
    public string? AuthorizationStatus { get; set; }
    public DateTimeOffset? AuthorizationExpiresAt { get; set; }
    public string? CaptureId { get; set; }
    public string? CaptureStatus { get; set; }
    public decimal? CapturedAmount { get; set; }
    public decimal? PayPalFee { get; set; }
    public decimal? NetAmount { get; set; }
    public bool FeePending { get; set; }
    public decimal RefundedAmount { get; set; }
    public List<RefundDto> Refunds { get; set; } = new();
}

public class OrderLineDto
{
    public int CatalogItemId { get; set; }
    public string ProductName { get; set; } = "";
    public decimal UnitPrice { get; set; }
    public int Units { get; set; }
}

public class OrderDto
{
    public int OrderId { get; set; }
    public string Status { get; set; } = "";
    public DateTimeOffset OrderDate { get; set; }
    public decimal Total { get; set; }
    public string? Currency { get; set; }
    public List<OrderLineDto> Items { get; set; } = new();
    public PaymentDto? Payment { get; set; }
}

public class CardInput
{
    public string? Name { get; set; }
    public string? Number { get; set; }
    /// <summary>YYYY-MM</summary>
    public string? Expiry { get; set; }
    public string? SecurityCode { get; set; }
    public string? BillingCountryCode { get; set; }
    public string? BillingPostalCode { get; set; }
    public string? BillingAddressLine1 { get; set; }
    public string? BillingCity { get; set; }
    public string? BillingState { get; set; }

    public bool IsComplete => !string.IsNullOrWhiteSpace(Number) && !string.IsNullOrWhiteSpace(Expiry)
                              && !string.IsNullOrWhiteSpace(SecurityCode);
}

public class OrderLineInput
{
    public int CatalogItemId { get; set; }
    public int Quantity { get; set; }
}

public class PaymentMethodDto
{
    public int PaymentMethodId { get; set; }
    public string? Brand { get; set; }
    public string? LastDigits { get; set; }
    public string? Expiry { get; set; }
    public string Description { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }
}
